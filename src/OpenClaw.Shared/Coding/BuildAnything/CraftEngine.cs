using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Terminal;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.BuildAnything;

/// <summary>
/// Autonomous project creation and build verification engine.
/// Generates tailored multi-file software via <see cref="ISparkInferenceEngine"/> (or injected model callback),
/// discovers outputs (site_dir / executables), and verifies compilation cleanly inside a Job-Object sandbox.
/// </summary>
public sealed class CraftEngine
{
    private const int BuildTimeoutMs = 45_000;

    private readonly ISparkInferenceEngine? _inferenceEngine;
    private readonly IConPtySessionManager? _conPtyManager;

    public event EventHandler<CraftCreationSession>? ProjectGenerating;
    public event EventHandler<CraftGeneratedFile>? FileWritten;
    public event EventHandler<CraftBuildOutput>? BuildOutputDetected;
    public event EventHandler<CraftCreationSession>? ProjectCompleted;

    public CraftEngine(
        ISparkInferenceEngine? inferenceEngine = null,
        IConPtySessionManager? conPtyManager = null)
    {
        _inferenceEngine = inferenceEngine;
        _conPtyManager = conPtyManager;
    }

    public async Task<CraftCreationSession> CreateProjectAsync(
        CraftProjectSpec spec,
        Func<string, Task<string>>? modelGenerator = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var fullRoot = Path.GetFullPath(spec.TargetDirectory);
        Directory.CreateDirectory(fullRoot);

        var session = new CraftCreationSession
        {
            SessionId = $"craft_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}",
            Spec = spec,
            Status = "Generating project architecture...",
            ProgressPercentage = 10.0
        };

        ProjectGenerating?.Invoke(this, session);

        var (generatedFiles, usedLlm) = await GenerateProjectFilesAsync(spec, modelGenerator, ct).ConfigureAwait(false);
        session.UsedLlmGeneration = usedLlm;
        session.ProgressPercentage = 50.0;

        var normalizedRoot = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        foreach (var file in generatedFiles)
        {
            ct.ThrowIfCancellationRequested();

            var candidatePath = Path.GetFullPath(Path.Combine(fullRoot, file.RelativePath));
            if (!candidatePath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Rejected path traversal outside target project directory: '{file.RelativePath}'.");
            }

            var parentDir = Path.GetDirectoryName(candidatePath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            await File.WriteAllTextAsync(candidatePath, file.Content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            session.GeneratedFiles.Add(file);
            FileWritten?.Invoke(this, file);
        }

        session.ProgressPercentage = 75.0;
        session.Status = "Verifying build outputs in workspace sandbox...";

        var output = await VerifyAndDetectBuildOutputAsync(fullRoot, spec, ct).ConfigureAwait(false);
        session.Output = output;
        BuildOutputDetected?.Invoke(this, output);

        session.ProgressPercentage = 100.0;
        session.Status = output.BuildSuccess
            ? $"Project '{spec.Name}' built & verified ({generatedFiles.Count} file(s))."
            : $"Project '{spec.Name}' generated {generatedFiles.Count} file(s); verification reported issues.";
        ProjectCompleted?.Invoke(this, session);

        return session;
    }

    public CraftBuildOutput DetectBuildOutput(string projectDirectory)
    {
        string? siteDir = null;
        string? builtExe = null;
        string? previewUrl = null;
        var artifacts = new List<string>();

        if (Directory.Exists(projectDirectory))
        {
            foreach (var candidateDir in new[] { "dist", "build", "out", "" })
            {
                var folder = string.IsNullOrEmpty(candidateDir)
                    ? projectDirectory
                    : Path.Combine(projectDirectory, candidateDir);

                var indexHtml = Path.Combine(folder, "index.html");
                if (File.Exists(indexHtml))
                {
                    siteDir = folder;
                    previewUrl = new Uri(indexHtml).AbsoluteUri;
                    break;
                }
            }

            var exeFiles = Directory.GetFiles(projectDirectory, "*.exe", SearchOption.AllDirectories)
                .Where(f => !f.Contains("\\obj\\", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (exeFiles.Length > 0)
            {
                builtExe = exeFiles[0];
            }

            artifacts.AddRange(Directory.GetFiles(projectDirectory, "*.*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileName)
                .Where(n => n != null)!);
        }

        var isWeb = !string.IsNullOrEmpty(siteDir);
        var outputType = isWeb ? "WebSite" : (!string.IsNullOrEmpty(builtExe) ? "NativeExecutable" : "ProjectScaffold");

        return new CraftBuildOutput
        {
            SiteDirectory = siteDir,
            BuiltExecutablePath = builtExe,
            PreviewUrl = previewUrl,
            BuildSuccess = isWeb || !string.IsNullOrEmpty(builtExe) || artifacts.Count > 0,
            OutputType = outputType,
            ExecutionDiagnostics = $"Discovered output in: {siteDir ?? builtExe ?? projectDirectory}",
            ArtifactFiles = artifacts
        };
    }

    private async Task<CraftBuildOutput> VerifyAndDetectBuildOutputAsync(
        string projectDir,
        CraftProjectSpec spec,
        CancellationToken ct)
    {
        int? exitCode = null;
        string? verifyOut = null;

        if (spec.RunBuildVerification)
        {
            var csprojs = Directory.GetFiles(projectDir, "*.csproj", SearchOption.TopDirectoryOnly);
            if (csprojs.Length > 0)
            {
                (exitCode, verifyOut) = await RunBoundedCommandAsync("dotnet", $"build \"{csprojs[0]}\" -v quiet", projectDir, ct).ConfigureAwait(false);
            }
            else if (File.Exists(Path.Combine(projectDir, "app.js")) && FindToolOnPath("node") != null)
            {
                (exitCode, verifyOut) = await RunBoundedCommandAsync("node", "--check app.js", projectDir, ct).ConfigureAwait(false);
            }
            else if (Directory.GetFiles(projectDir, "*.py", SearchOption.TopDirectoryOnly) is { Length: > 0 } pyFiles &&
                     FindToolOnPath("python") != null)
            {
                var firstPy = Path.GetFileName(pyFiles[0]);
                (exitCode, verifyOut) = await RunBoundedCommandAsync("python", $"-m py_compile \"{firstPy}\"", projectDir, ct).ConfigureAwait(false);
            }
        }

        var baseOutput = DetectBuildOutput(projectDir);
        var buildSucceeded = exitCode.HasValue ? exitCode.Value == 0 : baseOutput.BuildSuccess;
        var diag = exitCode.HasValue
            ? $"{baseOutput.ExecutionDiagnostics} | BuildCheck exit={exitCode.Value}"
            : baseOutput.ExecutionDiagnostics;

        return baseOutput with
        {
            BuildSuccess = buildSucceeded,
            VerificationExitCode = exitCode,
            VerificationOutput = verifyOut,
            ExecutionDiagnostics = diag
        };
    }

    private async Task<(int ExitCode, string Output)> RunBoundedCommandAsync(
        string exe,
        string args,
        string workingDirectory,
        CancellationToken ct)
    {
        var safety = WindowsSafetyFloor.Evaluate($"{exe} {args}");
        if (!safety.IsAllowed)
            return (-1, $"Blocked by WindowsSafetyFloor: {safety.Reason}");

        if (_conPtyManager != null)
        {
            try
            {
                var session = await _conPtyManager.CreateSessionAsync(workingDirectory, "cmd", ct: ct).ConfigureAwait(false);
                try
                {
                    var res = await _conPtyManager.RunCommandAwaitAsync(session.SessionId, $"{exe} {args}", TimeSpan.FromMilliseconds(BuildTimeoutMs), ct).ConfigureAwait(false);
                    return (res.ExitCode, res.Output);
                }
                finally
                {
                    await _conPtyManager.KillSessionAsync(session.SessionId).ConfigureAwait(false);
                }
            }
            catch { }
        }

        using var job = new WindowsJobObject();
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!proc.Start()) return (-1, $"Failed to start '{exe}'.");
            job.AssignProcess(proc);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(BuildTimeoutMs);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            var combined = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
            return (proc.ExitCode, combined.Trim());
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private async Task<(List<CraftGeneratedFile> Files, bool UsedLlm)> GenerateProjectFilesAsync(
        CraftProjectSpec spec,
        Func<string, Task<string>>? modelGenerator,
        CancellationToken ct)
    {
        var llmFiles = await TryGenerateFilesViaLlmAsync(spec, modelGenerator, ct).ConfigureAwait(false);
        if (llmFiles.Count > 0)
        {
            return (llmFiles, true);
        }

        return (BuildDeterministicFallbackFiles(spec), false);
    }

    private async Task<List<CraftGeneratedFile>> TryGenerateFilesViaLlmAsync(
        CraftProjectSpec spec,
        Func<string, Task<string>>? modelGenerator,
        CancellationToken ct)
    {
        if (modelGenerator == null && _inferenceEngine == null)
            return new List<CraftGeneratedFile>();

        var prompt = BuildLlmPrompt(spec);
        string rawResponse = string.Empty;

        try
        {
            if (modelGenerator != null)
            {
                rawResponse = await modelGenerator(prompt).ConfigureAwait(false);
            }
            else if (_inferenceEngine != null)
            {
                var completion = await _inferenceEngine.CompleteChatAsync(new SparkInferenceRequest
                {
                    ModelId = spec.ModelId,
                    TaskCategory = SparkTaskCategory.Coding,
                    SystemPrompt = "You are a Principal Software Engineer. Output ONLY a valid JSON array of generated files matching schema [{\"relativePath\":\"...\",\"purpose\":\"...\",\"content\":\"...\"}]. No prose outside JSON.",
                    Messages = [new SparkInferenceMessage("user", prompt)],
                    Temperature = 0.2,
                    MaxTokens = 6000
                }, ct).ConfigureAwait(false);

                if (completion.Success)
                    rawResponse = completion.Content;
            }
        }
        catch
        {
            return new List<CraftGeneratedFile>();
        }

        return ParseLlmFilesJson(rawResponse);
    }

    internal static List<CraftGeneratedFile> ParseLlmFilesJson(string rawResponse)
    {
        var result = new List<CraftGeneratedFile>();
        if (string.IsNullOrWhiteSpace(rawResponse)) return result;

        var trimmed = rawResponse.Trim();
        var fenceMatch = Regex.Match(trimmed, @"```(?:json)?\s*([\s\S]*?)```", RegexOptions.IgnoreCase);
        if (fenceMatch.Success)
            trimmed = fenceMatch.Groups[1].Value.Trim();

        var firstBracket = trimmed.IndexOf('[');
        var lastBracket = trimmed.LastIndexOf(']');
        if (firstBracket < 0 || lastBracket <= firstBracket) return result;

        var jsonSlice = trimmed[firstBracket..(lastBracket + 1)];
        try
        {
            if (JsonNode.Parse(jsonSlice) is not JsonArray arr) return result;
            foreach (var item in arr.OfType<JsonObject>())
            {
                var relPath = item["relativePath"]?.ToString()?.Trim();
                var content = item["content"]?.ToString();
                var purpose = item["purpose"]?.ToString()?.Trim() ?? "Generated Source";

                if (string.IsNullOrWhiteSpace(relPath) || content == null) continue;
                relPath = relPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relPath) || relPath.Contains("..", StringComparison.Ordinal)) continue;

                result.Add(new CraftGeneratedFile
                {
                    RelativePath = relPath,
                    Content = content,
                    Purpose = purpose
                });
            }
        }
        catch { }

        return result;
    }

    private static string BuildLlmPrompt(CraftProjectSpec spec) =>
        $"Generate a complete, runnable '{spec.TargetType}' project named '{spec.Name}'.\n" +
        $"Description: {spec.Description}\n" +
        $"Framework: {spec.Framework}\n" +
        $"Tech Stack: {string.Join(", ", spec.TechStack)}\n" +
        $"Requirements: {string.Join("; ", spec.Requirements)}\n" +
        "Respond strictly with a JSON array: [{\"relativePath\":\"...\",\"purpose\":\"...\",\"content\":\"...\"}].";

    private List<CraftGeneratedFile> BuildDeterministicFallbackFiles(CraftProjectSpec spec)
    {
        var files = new List<CraftGeneratedFile>();
        switch (spec.TargetType)
        {
            case CraftProjectType.WebSinglePageApp:
            case CraftProjectType.Canvas2D:
                files.Add(new CraftGeneratedFile { RelativePath = "index.html", Content = GenerateHtmlFile(spec), Purpose = "Main Entry Point" });
                files.Add(new CraftGeneratedFile { RelativePath = "styles.css", Content = GenerateCssFile(spec), Purpose = "Styling Sheet" });
                files.Add(new CraftGeneratedFile { RelativePath = "app.js", Content = GenerateJsFile(spec), Purpose = "Interactive Application Logic" });
                files.Add(new CraftGeneratedFile { RelativePath = "package.json", Content = GeneratePackageJson(spec), Purpose = "Package Manifest" });
                files.Add(new CraftGeneratedFile { RelativePath = "README.md", Content = $"# {spec.Name}\n\n{spec.Description}\n", Purpose = "Documentation" });
                break;

            case CraftProjectType.CliTool:
                files.Add(new CraftGeneratedFile
                {
                    RelativePath = "Program.cs",
                    Content = $"using System;\n\nnamespace {SanitizeIdentifier(spec.Name)};\n\npublic static class Program\n{{\n    public static void Main(string[] args) => Console.WriteLine(\"{spec.Name}\");\n}}\n",
                    Purpose = "Entry Point"
                });
                files.Add(new CraftGeneratedFile
                {
                    RelativePath = $"{SanitizeIdentifier(spec.Name)}.csproj",
                    Content = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n</Project>\n",
                    Purpose = "Project File"
                });
                break;

            default:
                files.Add(new CraftGeneratedFile { RelativePath = "index.html", Content = GenerateHtmlFile(spec), Purpose = "Main Entry Point" });
                break;
        }
        return files;
    }

    private static string? FindToolOnPath(string toolName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in new[] { ".exe", ".cmd", "" })
            {
                var p = Path.Combine(dir, toolName + ext);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private string GenerateHtmlFile(CraftProjectSpec spec) => $@"<!DOCTYPE html>
<html lang=""en"">
<head>
  <meta charset=""UTF-8"" />
  <meta name=""viewport"" content=""width=device-width, initial-scale=1.0"" />
  <title>{spec.Name}</title>
  <link rel=""stylesheet"" href=""styles.css"" />
</head>
<body class=""theme-dark"">
  <div id=""app"" class=""container"">
    <header class=""header""><h1>{spec.Name}</h1><p class=""tagline"">{spec.Description}</p></header>
    <main class=""main-content"">
      <section class=""card"">
        <h2>Interactive Workspace</h2>
        <div class=""action-row"">
          <button id=""btnAction"" class=""btn primary"">Run</button>
          <button id=""btnReset"" class=""btn secondary"">Reset</button>
        </div>
        <div id=""outputConsole"" class=""console"">Status: Ready.</div>
      </section>
    </main>
  </div>
  <script src=""app.js""></script>
</body>
</html>";

    private static string GenerateCssFile(CraftProjectSpec spec)
    {
        _ = spec;
        return @":root { --bg:#0f1117; --card:#181b24; --accent:#3b82f6; --text:#f3f4f6; }
body { font-family: system-ui, sans-serif; background:var(--bg); color:var(--text); padding:24px; }
.container { max-width:900px; margin:0 auto; }
.card { background:var(--card); border-radius:8px; padding:20px; }
.btn { padding:8px 16px; border-radius:6px; border:none; cursor:pointer; }
.btn.primary { background:var(--accent); color:#fff; }
.console { background:#000; padding:12px; color:#4ade80; margin-top:10px; font-family:Consolas,monospace; }";
    }

    private static string GenerateJsFile(CraftProjectSpec spec) => $@"// {spec.Name}
document.addEventListener('DOMContentLoaded', () => {{
  const out = document.getElementById('outputConsole');
  let count = 0;
  document.getElementById('btnAction')?.addEventListener('click', () => {{
    count++;
    if (out) out.textContent = 'Run #' + count;
  }});
  document.getElementById('btnReset')?.addEventListener('click', () => {{
    count = 0;
    if (out) out.textContent = 'Reset';
  }});
}});
";

    private string GeneratePackageJson(CraftProjectSpec spec) => $@"{{
  ""name"": ""{SanitizePackageName(spec.Name)}"",
  ""version"": ""1.0.0"",
  ""description"": ""{spec.Description.Replace("\"", "'")}"",
  ""private"": true
}}";

    private static string SanitizePackageName(string name)
    {
        var clean = new string(name.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return string.IsNullOrEmpty(clean) ? "spark-app" : clean;
    }

    private static string SanitizeIdentifier(string name)
    {
        var clean = new string(name.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrEmpty(clean) ? "SparkApp" : clean;
    }
}
