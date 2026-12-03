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
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.CliIntelligence;

/// <summary>
/// Parsed command metadata extracted from a CLI-Anything SKILL.md manifest or --describe schema.
/// </summary>
public sealed record CliSkillCommandSpec(
    string AppName,
    string CommandName,
    string Description,
    string EntryPoint,
    string HarnessDirectory,
    string InputSchemaJson,
    SparkToolRiskLevel RiskLevel = SparkToolRiskLevel.Medium);

/// <summary>
/// Scans %LocalAppData%\SPARK\cli-harnesses\*\SKILL.md manifests, parses YAML frontmatter
/// + command JSON schemas, and registers approved cli.<app>.<cmd> tools dynamically into
/// ISparkToolRegistry so Chat, Work, and Code agents invoke them uniformly.
/// </summary>
public sealed class CliSkillLoader
{
    private readonly string _harnessRoot;
    private readonly ISparkToolRegistry _toolRegistry;

    public CliSkillLoader(ISparkToolRegistry toolRegistry, string? customHarnessRoot = null)
    {
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _harnessRoot = customHarnessRoot ?? CliCatalogProber.DefaultHarnessesRoot;
    }

    public async Task<IReadOnlyList<SparkToolMetadata>> ScanAndRegisterAllAsync(CancellationToken ct = default)
    {
        var registered = new List<SparkToolMetadata>();
        if (!Directory.Exists(_harnessRoot))
            return registered;

        foreach (var dir in Directory.EnumerateDirectories(_harnessRoot))
        {
            ct.ThrowIfCancellationRequested();
            var skillPath = Path.Combine(dir, "SKILL.md");
            if (!File.Exists(skillPath))
                continue;

            var commands = await ParseSkillManifestAsync(dir, skillPath, ct).ConfigureAwait(false);
            foreach (var cmd in commands)
            {
                var tool = new CliDynamicSkillTool(cmd);
                _toolRegistry.RegisterTool(tool);
                registered.Add(tool.Metadata);
            }
        }

        return registered;
    }

    public static async Task<IReadOnlyList<CliSkillCommandSpec>> ParseSkillManifestAsync(
        string harnessDir,
        string skillMdPath,
        CancellationToken ct = default)
    {
        var specs = new List<CliSkillCommandSpec>();
        var raw = await File.ReadAllTextAsync(skillMdPath, Encoding.UTF8, ct).ConfigureAwait(false);

        string appName = Path.GetFileName(harnessDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string entryPoint = ResolveHarnessRunner(harnessDir, appName);
        var defaultRisk = SparkToolRiskLevel.Medium;

        // Parse YAML frontmatter between --- delimiters
        var fmMatch = Regex.Match(raw, @"\A---\s*\r?\n([\s\S]*?)\r?\n---");
        if (fmMatch.Success)
        {
            var fm = fmMatch.Groups[1].Value;
            var nameM = Regex.Match(fm, @"^name:\s*(.+)$", RegexOptions.Multiline);
            if (nameM.Success) appName = NormalizeToken(nameM.Groups[1].Value);

            var entryM = Regex.Match(fm, @"^entryPoint:\s*(.+)$", RegexOptions.Multiline);
            if (entryM.Success)
            {
                var explicitEntry = entryM.Groups[1].Value.Trim().Trim('"', '\'');
                var resolved = ResolveHarnessRunner(harnessDir, explicitEntry);
                if (!string.IsNullOrEmpty(resolved))
                    entryPoint = resolved;
            }

            var riskM = Regex.Match(fm, @"^riskLevel:\s*(.+)$", RegexOptions.Multiline);
            if (riskM.Success && Enum.TryParse<SparkToolRiskLevel>(riskM.Groups[1].Value.Trim(), ignoreCase: true, out var r))
                defaultRisk = r;

            // Optional inline JSON commands schema block inside frontmatter or ```json commands block
            var commandsLine = Regex.Match(fm, @"^commands:\s*(\[.*\])$", RegexOptions.Multiline);
            if (commandsLine.Success)
            {
                TryAddCommandsFromJson(commandsLine.Groups[1].Value, appName, entryPoint, harnessDir, defaultRisk, specs);
            }
        }

        // Look for ```json cli-commands fenced block in markdown body
        var jsonBlock = Regex.Match(raw, @"```json\s*(?:cli-commands)?\s*\r?\n([\s\S]*?)\r?\n```", RegexOptions.IgnoreCase);
        if (jsonBlock.Success)
        {
            TryAddCommandsFromJson(jsonBlock.Groups[1].Value, appName, entryPoint, harnessDir, defaultRisk, specs);
        }

        // Live probe via `<entryPoint> --describe` if SKILL.md didn't inline command list
        if (specs.Count == 0 && !string.IsNullOrWhiteSpace(entryPoint))
        {
            var described = await TryDescribeViaCliAsync(harnessDir, entryPoint, appName, defaultRisk, ct).ConfigureAwait(false);
            specs.AddRange(described);
        }

        // Fallback default `info` command if harness exists but no subcommands declared
        if (specs.Count == 0)
        {
            specs.Add(new CliSkillCommandSpec(
                appName,
                "run",
                $"Executes '{appName}' CLI harness command with --json structured output.",
                entryPoint,
                harnessDir,
                """{"type":"object","properties":{"args":{"type":"string","description":"Subcommand and flags"}},"required":[]}""",
                defaultRisk));
        }

        return specs;
    }

    private static void TryAddCommandsFromJson(
        string json,
        string appName,
        string entryPoint,
        string harnessDir,
        SparkToolRiskLevel defaultRisk,
        List<CliSkillCommandSpec> specs)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonValue v)
                    {
                        var cmdName = NormalizeToken(v.ToString());
                        if (!string.IsNullOrEmpty(cmdName))
                        {
                            specs.Add(new CliSkillCommandSpec(
                                appName,
                                cmdName,
                                $"Executes '{appName} {cmdName}' via verified CLI-Anything harness.",
                                entryPoint,
                                harnessDir,
                                """{"type":"object","properties":{"args":{"type":"string","description":"Arguments passed to command"}}}""",
                                defaultRisk));
                        }
                    }
                    else if (item is JsonObject obj)
                    {
                        var cmdName = NormalizeToken(obj["name"]?.ToString() ?? string.Empty);
                        if (string.IsNullOrEmpty(cmdName)) continue;
                        var desc = obj["description"]?.ToString() ?? $"Executes '{appName} {cmdName}'.";
                        var schema = obj["schema"]?.ToJsonString()
                            ?? """{"type":"object","properties":{"args":{"type":"string"}}}""";
                        specs.Add(new CliSkillCommandSpec(appName, cmdName, desc, entryPoint, harnessDir, schema, defaultRisk));
                    }
                }
            }
        }
        catch { }
    }

    private static async Task<List<CliSkillCommandSpec>> TryDescribeViaCliAsync(
        string harnessDir,
        string entryPoint,
        string appName,
        SparkToolRiskLevel defaultRisk,
        CancellationToken ct)
    {
        var specs = new List<CliSkillCommandSpec>();
        var (exe, baseArgs) = BuildRunnerCommand(harnessDir, entryPoint, "--describe");
        if (string.IsNullOrEmpty(exe)) return specs;

        using var job = new WindowsJobObject();
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = baseArgs,
                WorkingDirectory = harnessDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            }
        };

        try
        {
            if (!proc.Start()) return specs;
            job.AssignProcess(proc);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var json = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(json))
            {
                var doc = JsonNode.Parse(json);
                if (doc?["commands"] is JsonArray arr)
                {
                    TryAddCommandsFromJson(arr.ToJsonString(), appName, entryPoint, harnessDir, defaultRisk, specs);
                }
            }
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
        return specs;
    }

    internal static string ResolveHarnessRunner(string harnessDir, string preferredEntry)
    {
        var venvPy = OperatingSystem.IsWindows()
            ? Path.Combine(harnessDir, ".venv", "Scripts", "python.exe")
            : Path.Combine(harnessDir, ".venv", "bin", "python");

        var venvEntry = OperatingSystem.IsWindows()
            ? Path.Combine(harnessDir, ".venv", "Scripts", $"{preferredEntry}.exe")
            : Path.Combine(harnessDir, ".venv", "bin", preferredEntry);

        if (File.Exists(venvEntry)) return venvEntry;

        var moduleCli = Path.Combine(harnessDir, "cli.py");
        if (File.Exists(venvPy) && File.Exists(moduleCli)) return venvPy;
        if (File.Exists(moduleCli)) return "python";
        return preferredEntry;
    }

    internal static (string Exe, string Args) BuildRunnerCommand(string harnessDir, string runner, string subArgs)
    {
        if (runner.EndsWith("python.exe", StringComparison.OrdinalIgnoreCase) ||
            runner.Equals("python", StringComparison.OrdinalIgnoreCase) ||
            runner.Equals("python3", StringComparison.OrdinalIgnoreCase))
        {
            var cliPy = Path.Combine(harnessDir, "cli.py");
            if (File.Exists(cliPy))
                return (runner, $"\"{cliPy}\" {subArgs}".Trim());
        }
        return (runner, subArgs);
    }

    private static string NormalizeToken(string raw) =>
        Regex.Replace(raw.Trim().Trim('"', '\'').ToLowerInvariant(), @"[^a-z0-9_\-]", "_");

    private sealed class CliDynamicSkillTool : ISparkTool
    {
        private readonly CliSkillCommandSpec _spec;

        public CliDynamicSkillTool(CliSkillCommandSpec spec)
        {
            _spec = spec;
            var toolId = $"cli.{spec.AppName}.{spec.CommandName}";
            Metadata = new SparkToolMetadata
            {
                Id = toolId,
                Name = $"CLI {spec.AppName}: {spec.CommandName}",
                Description = spec.Description,
                Category = SparkToolCategory.Development,
                RiskLevel = spec.RiskLevel,
                RequiredPermissions = new List<string> { "cli:execute" },
                DefaultTimeout = TimeSpan.FromSeconds(30),
                InputSchemaJson = spec.InputSchemaJson
            };
        }

        public SparkToolMetadata Metadata { get; }

        public async Task<SparkToolExecutionResponse> ExecuteAsync(
            SparkToolExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            var extraArgs = request.GetArgument<string>("args") ?? string.Empty;
            var cmdTail = $"--json {_spec.CommandName} {extraArgs}".Trim();

            var safety = WindowsSafetyFloor.Evaluate($"{_spec.EntryPoint} {cmdTail}");
            if (!safety.IsAllowed)
            {
                return SparkToolExecutionResponse.Fail(
                    Metadata.Id,
                    $"Blocked by WindowsSafetyFloor ({safety.BlockedRule}): {safety.Reason}",
                    Metadata.RiskLevel,
                    TimeSpan.Zero);
            }

            var (exe, fullArgs) = BuildRunnerCommand(_spec.HarnessDirectory, _spec.EntryPoint, cmdTail);
            var sw = Stopwatch.StartNew();

            using var job = new WindowsJobObject();
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = fullArgs,
                    WorkingDirectory = _spec.HarnessDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };

            try
            {
                if (!proc.Start())
                    return SparkToolExecutionResponse.Fail(Metadata.Id, $"Failed to launch CLI harness '{exe}'.", Metadata.RiskLevel, sw.Elapsed);
                job.AssignProcess(proc);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(Metadata.DefaultTimeout);

                var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                sw.Stop();

                var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
                var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

                if (proc.ExitCode != 0)
                {
                    return SparkToolExecutionResponse.Fail(
                        Metadata.Id,
                        string.IsNullOrWhiteSpace(stderr) ? $"Harness exited with code {proc.ExitCode}: {stdout}" : stderr,
                        Metadata.RiskLevel,
                        sw.Elapsed);
                }

                // Attempt JSON payload decode so downstream agents get structured data cleanly
                object payload = stdout;
                try
                {
                    if (stdout.StartsWith('{') || stdout.StartsWith('['))
                    {
                        payload = JsonSerializer.Deserialize<JsonElement>(stdout);
                    }
                }
                catch { }

                return SparkToolExecutionResponse.Ok(Metadata.Id, payload, Metadata.RiskLevel, sw.Elapsed);
            }
            catch (Exception ex)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return SparkToolExecutionResponse.Fail(Metadata.Id, ex.Message, Metadata.RiskLevel, sw.Elapsed);
            }
        }
    }
}
