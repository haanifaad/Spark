using System;
using System.Collections.Concurrent;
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
using OpenClaw.Shared.Coding.Agents;
using OpenClaw.Shared.Coding.Files;
using OpenClaw.Shared.Coding.Models;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.Diagnostics;

/// <summary>
/// Structured diagnostic returned by an LSP language server or compiler check after code edits.
/// </summary>
public sealed record LspDiagnostic(
    string FilePath,
    int Line,
    int Column,
    CodingDiagnosticSeverity Severity,
    string? Code,
    string Message,
    string Source = "LSP");

/// <summary>
/// Direct Language Server Protocol (and compiler fallback) diagnostic provider.
/// </summary>
public interface ILspDiagnosticsProvider
{
    Task<IReadOnlyList<LspDiagnostic>> CheckFilesAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativeFilePaths,
        CancellationToken ct = default);
}

/// <summary>
/// Direct LSP client binding over stdio JSON-RPC (supporting omnisharp, csharp-ls, pyright-langserver,
/// typescript-language-server when installed on PATH) with safe WindowsJobObject lifecycle
/// and fast compiler diagnostic fallback when LSP binaries are absent.
/// </summary>
public sealed class LspDiagnosticsProvider : ILspDiagnosticsProvider
{
    private static readonly TimeSpan DefaultLspTimeout = TimeSpan.FromSeconds(6);
    private static readonly ConcurrentDictionary<string, string?> ExecutableCache = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<LspDiagnostic>> CheckFilesAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativeFilePaths,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return Array.Empty<LspDiagnostic>();

        var normalizedRoot = Path.GetFullPath(workspaceRoot);
        var targets = relativeFilePaths?
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();

        if (targets.Count == 0)
            return Array.Empty<LspDiagnostic>();

        var diagnostics = new List<LspDiagnostic>();
        var csharpTargets = targets.Where(t => t.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
        var pyTargets = targets.Where(t => t.EndsWith(".py", StringComparison.OrdinalIgnoreCase)).ToList();
        var tsTargets = targets.Where(t =>
            t.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
            t.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) ||
            t.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            t.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase)).ToList();

        // 1. C# diagnostics (csharp-ls / omnisharp if on PATH, else fast dotnet build compiler diagnostics)
        if (csharpTargets.Count > 0)
        {
            var csharpServer = FindOnPath("csharp-ls") ?? FindOnPath("omnisharp");
            if (csharpServer != null)
            {
                var serverArgs = csharpServer.Contains("omnisharp", StringComparison.OrdinalIgnoreCase) ? "-lsp" : string.Empty;
                var lspRes = await QueryStdioLspAsync(csharpServer, serverArgs, normalizedRoot, csharpTargets, "csharp", ct).ConfigureAwait(false);
                diagnostics.AddRange(lspRes);
            }
            else if (Directory.EnumerateFiles(normalizedRoot, "*.csproj", SearchOption.AllDirectories).Any() ||
                     Directory.EnumerateFiles(normalizedRoot, "*.sln*", SearchOption.TopDirectoryOnly).Any())
            {
                var dotnetDiags = await RunDotnetCompilerCheckAsync(normalizedRoot, csharpTargets, ct).ConfigureAwait(false);
                diagnostics.AddRange(dotnetDiags);
            }
        }

        // 2. Python diagnostics (pyright-langserver if installed)
        if (pyTargets.Count > 0)
        {
            var pyServer = FindOnPath("pyright-langserver") ?? FindOnPath("pylsp");
            if (pyServer != null)
            {
                var args = pyServer.Contains("pyright", StringComparison.OrdinalIgnoreCase) ? "--stdio" : string.Empty;
                diagnostics.AddRange(await QueryStdioLspAsync(pyServer, args, normalizedRoot, pyTargets, "python", ct).ConfigureAwait(false));
            }
        }

        // 3. TypeScript/JS diagnostics (typescript-language-server if installed)
        if (tsTargets.Count > 0)
        {
            var tsServer = FindOnPath("typescript-language-server");
            if (tsServer != null)
            {
                var lang = tsTargets[0].EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                           tsTargets[0].EndsWith(".tsx", StringComparison.OrdinalIgnoreCase)
                    ? "typescript"
                    : "javascript";
                diagnostics.AddRange(await QueryStdioLspAsync(tsServer, "--stdio", normalizedRoot, tsTargets, lang, ct).ConfigureAwait(false));
            }
        }

        return diagnostics;
    }

    private static async Task<IReadOnlyList<LspDiagnostic>> QueryStdioLspAsync(
        string executable,
        string arguments,
        string workspaceRoot,
        IReadOnlyList<string> relativePaths,
        string languageId,
        CancellationToken ct)
    {
        var results = new List<LspDiagnostic>();
        using var job = new WindowsJobObject();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = arguments,
                WorkingDirectory = workspaceRoot,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start()) return results;
            job.AssignProcess(process);
        }
        catch
        {
            return results;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultLspTimeout);

            var rootUri = new Uri(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
            var initReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["processId"] = Environment.ProcessId,
                    ["rootUri"] = rootUri,
                    ["capabilities"] = new JsonObject()
                }
            };
            await WriteLspMessageAsync(process.StandardInput.BaseStream, initReq, timeoutCts.Token).ConfigureAwait(false);

            var initializedNotif = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "initialized",
                ["params"] = new JsonObject()
            };
            await WriteLspMessageAsync(process.StandardInput.BaseStream, initializedNotif, timeoutCts.Token).ConfigureAwait(false);

            foreach (var rel in relativePaths.Take(5))
            {
                var full = Path.GetFullPath(Path.Combine(workspaceRoot, rel));
                if (!File.Exists(full)) continue;
                var text = await File.ReadAllTextAsync(full, Encoding.UTF8, timeoutCts.Token).ConfigureAwait(false);
                var docUri = new Uri(full).AbsoluteUri;

                var didOpen = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "textDocument/didOpen",
                    ["params"] = new JsonObject
                    {
                        ["textDocument"] = new JsonObject
                        {
                            ["uri"] = docUri,
                            ["languageId"] = languageId,
                            ["version"] = 1,
                            ["text"] = text
                        }
                    }
                };
                await WriteLspMessageAsync(process.StandardInput.BaseStream, didOpen, timeoutCts.Token).ConfigureAwait(false);
            }

            // Read messages briefly for publishDiagnostics notifications
            var readUntil = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < readUntil && !timeoutCts.IsCancellationRequested)
            {
                var msg = await ReadLspMessageAsync(process.StandardOutput.BaseStream, timeoutCts.Token).ConfigureAwait(false);
                if (msg == null) break;

                if (string.Equals(msg["method"]?.ToString(), "textDocument/publishDiagnostics", StringComparison.Ordinal))
                {
                    var uriStr = msg["params"]?["uri"]?.ToString();
                    var diagsArr = msg["params"]?["diagnostics"] as JsonArray;
                    if (uriStr != null && diagsArr != null)
                    {
                        var filePath = Uri.TryCreate(uriStr, UriKind.Absolute, out var u) ? u.LocalPath : uriStr;
                        var relFile = Path.GetRelativePath(workspaceRoot, filePath).Replace('\\', '/');

                        foreach (var item in diagsArr)
                        {
                            if (item is not JsonObject dObj) continue;
                            var line = (dObj["range"]?["start"]?["line"]?.GetValue<int>() ?? 0) + 1;
                            var col = (dObj["range"]?["start"]?["character"]?.GetValue<int>() ?? 0) + 1;
                            var sevInt = dObj["severity"]?.GetValue<int>() ?? 1;
                            var severity = sevInt switch
                            {
                                1 => CodingDiagnosticSeverity.Error,
                                2 => CodingDiagnosticSeverity.Warning,
                                3 => CodingDiagnosticSeverity.Information,
                                _ => CodingDiagnosticSeverity.Hint
                            };
                            var code = dObj["code"]?.ToString();
                            var message = dObj["message"]?.ToString() ?? string.Empty;
                            results.Add(new LspDiagnostic(relFile, line, col, severity, code, message, Path.GetFileNameWithoutExtension(executable)));
                        }
                    }
                    if (results.Count > 0) break;
                }
            }

            // Graceful shutdown
            var shutdownReq = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "shutdown" };
            await WriteLspMessageAsync(process.StandardInput.BaseStream, shutdownReq, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Timed out or LSP server unavailable; return any diagnostics collected so far
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }

        return results;
    }

    private static async Task<IReadOnlyList<LspDiagnostic>> RunDotnetCompilerCheckAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativePaths,
        CancellationToken ct)
    {
        var results = new List<LspDiagnostic>();
        using var job = new WindowsJobObject();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = "build --no-restore --nologo -v quiet",
                WorkingDirectory = workspaceRoot,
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
            if (!process.Start()) return results;
            job.AssignProcess(process);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

            var outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            var combined = (await outTask.ConfigureAwait(false)) + "\n" + (await errTask.ConfigureAwait(false));
            if (process.ExitCode != 0 || combined.Contains("error ", StringComparison.OrdinalIgnoreCase))
            {
                var parser = new CodingDebuggingAgent(new CodingFileOperationsEngine(workspaceRoot));
                var parsed = parser.ParseErrors(combined);
                foreach (var diag in parsed)
                {
                    var rel = !string.IsNullOrWhiteSpace(diag.FilePath)
                        ? Path.GetRelativePath(workspaceRoot, diag.FilePath).Replace('\\', '/')
                        : (relativePaths.FirstOrDefault() ?? ".");

                    results.Add(new LspDiagnostic(
                        rel,
                        diag.LineNumber ?? 1,
                        diag.ColumnNumber ?? 1,
                        CodingDiagnosticSeverity.Error,
                        diag.ErrorCode,
                        diag.ErrorMessage,
                        "dotnet-compiler"));
                }
            }
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }

        return results;
    }

    private static async Task WriteLspMessageAsync(Stream stream, JsonObject payload, CancellationToken ct)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var headerBytes = Encoding.ASCII.GetBytes($"Content-Length: {jsonBytes.Length}\r\n\r\n");
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(jsonBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<JsonNode?> ReadLspMessageAsync(Stream stream, CancellationToken ct)
    {
        var headerSb = new StringBuilder();
        var oneByte = new byte[1];
        int contentLength = -1;

        while (!ct.IsCancellationRequested)
        {
            int n = await stream.ReadAsync(oneByte.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            headerSb.Append((char)oneByte[0]);
            var hStr = headerSb.ToString();
            if (hStr.EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                var m = Regex.Match(hStr, @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value, out contentLength))
                    break;
                headerSb.Clear();
            }
        }

        if (contentLength <= 0 || contentLength > 4 * 1024 * 1024)
            return null;

        var body = new byte[contentLength];
        int offset = 0;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            offset += n;
        }

        return JsonNode.Parse(Encoding.UTF8.GetString(body));
    }

    private static string? FindOnPath(string exeName)
    {
        return ExecutableCache.GetOrAdd(exeName, name =>
        {
            var candidates = OperatingSystem.IsWindows()
                ? new[] { $"{name}.exe", $"{name}.cmd", name }
                : new[] { name };

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var c in candidates)
                {
                    try
                    {
                        var full = Path.Combine(dir.Trim(), c);
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }
            return null;
        });
    }
}
