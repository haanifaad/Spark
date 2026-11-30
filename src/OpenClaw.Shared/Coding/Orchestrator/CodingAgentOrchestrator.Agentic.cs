using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Models;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Coding.Orchestrator;

public sealed partial class CodingAgentOrchestrator
{
    /// <summary>
    /// Executes an interactive coding request using a true multi-step SparkAgentLoop
    /// with scoped workspace file, grep, edit, terminal, and git tools.
    /// </summary>
    public async Task<CodingMessage> ExecuteAgenticTaskAsync(
        string userPrompt,
        ISparkInferenceEngine inferenceEngine,
        string? preferredModelId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);
        ArgumentNullException.ThrowIfNull(inferenceEngine);

        var userMsg = new CodingMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Role = "user",
            Content = userPrompt,
            Timestamp = DateTimeOffset.UtcNow
        };
        _activeSession.History.Add(userMsg);
        MessageAppended?.Invoke(this, userMsg);

        ActivityChanged?.Invoke(this, new CodingAgentActivity
        {
            Type = CodingAgentActivityType.AnalyzingRepository,
            Description = "Preparing workspace context & coding toolset..."
        });

        _cachedAnalysis ??= await _analyzer.AnalyzeAsync(_workspaceRoot, ct).ConfigureAwait(false);
        string workspaceContext;
        try
        {
            workspaceContext = await _contextEngine.AssembleContextAsync(userPrompt, _cachedAnalysis, 3000, ct).ConfigureAwait(false);
        }
        catch
        {
            workspaceContext = $"Workspace: {_workspaceRoot}";
        }

        var scopedRegistry = BuildScopedCodingToolRegistry();
        var loop = new SparkAgentLoop(inferenceEngine, scopedRegistry) { MaxSteps = 10 };

        var conversation = new List<SparkInferenceMessage>();
        foreach (var msg in _activeSession.History.TakeLast(12).SkipLast(1))
        {
            var role = msg.Role.Equals("agent", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : msg.Role.ToLowerInvariant();
            if (role is "user" or "assistant")
            {
                conversation.Add(new SparkInferenceMessage(role, msg.Content));
            }
        }
        conversation.Add(new SparkInferenceMessage("user", userPrompt));

        var systemPrompt =
            $"You are the SPARK Autonomous Coding Agent (OpenCode-class software engineer) operating inside workspace '{_workspaceRoot}'.\n" +
            $"Detected Stack: {string.Join(", ", _cachedAnalysis.DetectedLanguages)} | Build: {_cachedAnalysis.BuildSystem ?? "Auto"} | Branch: {_cachedAnalysis.GitBranch ?? "N/A"}.\n\n" +
            $"Available tools:\n" +
            $"- code_list_files: inspect workspace directory tree\n" +
            $"- code_read_file: read file lines with line numbers\n" +
            $"- code_grep: search code symbols and text across the repository\n" +
            $"- code_edit_file: apply targeted search/replace edits (requires exact oldString match)\n" +
            $"- code_write_file: create or overwrite a file cleanly\n" +
            $"- code_run_terminal: run build, test, compiler, or CLI commands in the workspace\n" +
            $"- code_git_status / code_git_diff: inspect git changes and diffs\n\n" +
            $"Rules:\n" +
            $"1. Read relevant files with tools before editing or making claims about code.\n" +
            $"2. Never fabricate file paths, symbol names, or test results — observe tool output first.\n" +
            $"3. Verify edits with code_run_terminal (build/tests) when applicable.\n\n" +
            $"Repository Context Summary:\n{workspaceContext}";

        var toolTrace = new List<string>();
        var callbacks = new SparkAgentLoopCallbacks
        {
            OnToolCallStarted = tc =>
            {
                ActivityChanged?.Invoke(this, new CodingAgentActivity
                {
                    Type = tc.ToolName.Contains("edit") ? CodingAgentActivityType.EditingFile
                         : tc.ToolName.Contains("write") ? CodingAgentActivityType.WritingFile
                         : tc.ToolName.Contains("terminal") ? CodingAgentActivityType.ExecutingTerminal
                         : CodingAgentActivityType.SearchingCodebase,
                    Description = $"Running coding tool: {tc.ToolName}"
                });
            },
            OnToolCallCompleted = (tc, resp) =>
            {
                var status = resp.Success ? "OK" : $"ERR: {resp.Error}";
                toolTrace.Add($"{tc.ToolName} ({status})");
            }
        };

        SparkAgentLoopResult result;
        try
        {
            ActivityChanged?.Invoke(this, new CodingAgentActivity
            {
                Type = CodingAgentActivityType.Thinking,
                Description = $"Reasoning with {preferredModelId ?? "auto-routed coding model"}..."
            });

            result = await loop.RunAsync(
                conversation,
                systemPrompt,
                modelId: string.IsNullOrWhiteSpace(preferredModelId) ? null : preferredModelId,
                category: SparkTaskCategory.Coding,
                autoApproveHighRisk: true,
                callbacks: callbacks,
                ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new SparkAgentLoopResult
            {
                Success = false,
                FinalText = $"Agentic execution failed: {ex.Message}",
                ErrorMessage = ex.Message
            };
        }

        var contentBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.FinalText))
        {
            contentBuilder.AppendLine(result.FinalText.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            contentBuilder.AppendLine($"Execution error: {result.ErrorMessage}");
        }

        if (toolTrace.Count > 0 || !string.IsNullOrEmpty(result.ModelUsed))
        {
            contentBuilder.AppendLine();
            contentBuilder.Append($"_Model: {result.ModelUsed ?? preferredModelId ?? "Unknown"}");
            if (toolTrace.Count > 0)
            {
                contentBuilder.Append($" | Tools ({toolTrace.Count}): {string.Join(", ", toolTrace)}");
            }
            contentBuilder.Append("_");
        }

        var agentMsg = new CodingMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Role = "agent",
            Content = contentBuilder.ToString().Trim(),
            Timestamp = DateTimeOffset.UtcNow
        };
        _activeSession.History.Add(agentMsg);
        MessageAppended?.Invoke(this, agentMsg);

        try
        {
            await _sessionManager.SaveSessionAsync(_activeSession, ct).ConfigureAwait(false);
        }
        catch { }

        ActivityChanged?.Invoke(this, new CodingAgentActivity
        {
            Type = CodingAgentActivityType.Thinking,
            Description = result.Success ? "Completed agentic coding turn." : "Coding turn finished with warnings."
        });

        return agentMsg;
    }

    private SparkToolRegistry BuildScopedCodingToolRegistry()
    {
        var registry = new SparkToolRegistry();

        registry.RegisterTool(new CodingScopedTool(
            id: "code_list_files",
            name: "List Workspace Files",
            description: "Lists source and configuration files in the active repository.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"subpath":{"type":"string","description":"Optional relative subdirectory"},"maxFiles":{"type":"integer","description":"Maximum files to return (default 150)"}}}""",
            executor: async (args, ct) =>
            {
                var subpath = GetStringArg(args, "subpath");
                var root = string.IsNullOrWhiteSpace(subpath)
                    ? _workspaceRoot
                    : _fileOps.ResolveSecurePath(subpath);
                if (!Directory.Exists(root))
                    throw new DirectoryNotFoundException($"Directory not found: {subpath ?? "."}");

                var maxFiles = Math.Clamp(GetIntArg(args, "maxFiles", 150), 1, 500);
                var ignored = new[] { "\\.git\\", "/.git/", "\\bin\\", "/bin/", "\\obj\\", "/obj/", "\\node_modules\\", "/node_modules/" };
                var files = await Task.Run(() =>
                    Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                        .Where(f => !ignored.Any(ig => f.Contains(ig, StringComparison.OrdinalIgnoreCase)))
                        .Take(maxFiles)
                        .Select(f => Path.GetRelativePath(_workspaceRoot, f).Replace('\\', '/'))
                        .ToList(), ct).ConfigureAwait(false);

                return new { workspaceRoot = _workspaceRoot, count = files.Count, files };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_read_file",
            name: "Read File",
            description: "Reads a file inside the workspace with optional 1-based lineOffset and lineCount.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string","description":"Relative or workspace-contained path"},"lineOffset":{"type":"integer"},"lineCount":{"type":"integer"}},"required":["path"]}""",
            executor: async (args, ct) =>
            {
                var path = GetRequiredStringArg(args, "path");
                int? offset = args.TryGetValue("lineOffset", out var o) && o != null ? Convert.ToInt32(o) : null;
                int? count = args.TryGetValue("lineCount", out var c) && c != null ? Convert.ToInt32(c) : 250;
                await _permissions.RequestPermissionAsync(CodingPermissionLevel.ReadOnly, "Read File", path, ct: ct).ConfigureAwait(false);
                var (content, isBinary, totalLines, isTruncated) = await _fileOps.ReadFileAsync(path, offset, count, ct).ConfigureAwait(false);
                return new { path, isBinary, totalLines, isTruncated, content };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_grep",
            name: "Grep Codebase",
            description: "Searches the workspace for text or regex patterns.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"query":{"type":"string"},"filePattern":{"type":"string"},"isRegex":{"type":"boolean"},"caseSensitive":{"type":"boolean"},"maxResults":{"type":"integer"}},"required":["query"]}""",
            executor: async (args, ct) =>
            {
                var query = GetRequiredStringArg(args, "query");
                var pattern = GetStringArg(args, "filePattern");
                var isRegex = GetBoolArg(args, "isRegex", false);
                var caseSensitive = GetBoolArg(args, "caseSensitive", false);
                var maxResults = Math.Clamp(GetIntArg(args, "maxResults", 40), 1, 150);
                var hits = await _contextEngine.GrepSearchAsync(query, pattern, isRegex, caseSensitive, maxResults, ct).ConfigureAwait(false);
                return new
                {
                    query,
                    count = hits.Count,
                    matches = hits.Select(h => new { file = h.FilePath, line = h.LineNumber, text = h.LineText }).ToList()
                };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_edit_file",
            name: "Edit File",
            description: "Replaces exact oldString with newString inside a workspace file.",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"oldString":{"type":"string"},"newString":{"type":"string"},"replaceAll":{"type":"boolean"}},"required":["path","oldString","newString"]}""",
            executor: async (args, ct) =>
            {
                var path = GetRequiredStringArg(args, "path");
                var oldStr = GetRequiredStringArg(args, "oldString");
                var newStr = GetStringArg(args, "newString") ?? string.Empty;
                var replaceAll = GetBoolArg(args, "replaceAll", false);
                var change = await EditFileAsync(path, oldStr, newStr, replaceAll, ct).ConfigureAwait(false);
                return new { path = change.FilePath, status = change.Status.ToString(), diff = change.Diff?.RawDiffText };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_write_file",
            name: "Write File",
            description: "Creates or overwrites a file inside the workspace.",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""",
            executor: async (args, ct) =>
            {
                var path = GetRequiredStringArg(args, "path");
                var content = GetStringArg(args, "content") ?? string.Empty;
                var change = await WriteFileAsync(path, content, ct).ConfigureAwait(false);
                return new { path = change.FilePath, changeType = change.ChangeType.ToString(), status = change.Status.ToString() };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_run_terminal",
            name: "Run Terminal Command",
            description: "Executes a command in the workspace terminal (build, test, git, CLI).",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"command":{"type":"string"},"workDir":{"type":"string"}},"required":["command"]}""",
            executor: async (args, ct) =>
            {
                var cmd = GetRequiredStringArg(args, "command");
                var workDir = GetStringArg(args, "workDir");
                var res = await ExecuteCommandAsync(cmd, workDir, ct: ct).ConfigureAwait(false);
                return new
                {
                    command = res.Command,
                    exitCode = res.ExitCode,
                    stdout = res.StandardOutput,
                    stderr = res.StandardError,
                    wallTimeSeconds = res.WallTimeSeconds
                };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_git_status",
            name: "Git Status",
            description: "Inspects current git branch and modified/untracked/staged files.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{}}""",
            executor: async (_, ct) =>
            {
                var branch = await _git.GetCurrentBranchAsync(ct).ConfigureAwait(false);
                var (modified, untracked, staged, raw) = await _git.GetStatusAsync(ct).ConfigureAwait(false);
                return new { branch, modified, untracked, staged, raw };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_git_diff",
            name: "Git Diff",
            description: "Retrieves uncommitted git diff (optionally stagedOnly or scoped to a filePath).",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"stagedOnly":{"type":"boolean"},"filePath":{"type":"string"}}}""",
            executor: async (args, ct) =>
            {
                var staged = GetBoolArg(args, "stagedOnly", false);
                var filePath = GetStringArg(args, "filePath");
                var diff = await _git.GetDiffAsync(staged, filePath, ct).ConfigureAwait(false);
                return new { stagedOnly = staged, filePath, diff };
            }));

        return registry;
    }

    private static string? GetStringArg(IReadOnlyDictionary<string, object?> args, string key)
        => args.TryGetValue(key, out var val) && val != null ? val.ToString() : null;

    private static string GetRequiredStringArg(IReadOnlyDictionary<string, object?> args, string key)
    {
        var val = GetStringArg(args, key);
        if (string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"Missing required argument '{key}'.");
        return val;
    }

    private static int GetIntArg(IReadOnlyDictionary<string, object?> args, string key, int fallback)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return fallback;
        return int.TryParse(val.ToString(), out var parsed) ? parsed : fallback;
    }

    private static bool GetBoolArg(IReadOnlyDictionary<string, object?> args, string key, bool fallback)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return fallback;
        return bool.TryParse(val.ToString(), out var parsed) ? parsed : fallback;
    }

    private sealed class CodingScopedTool : ISparkTool
    {
        private readonly Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<object?>> _executor;

        public CodingScopedTool(
            string id,
            string name,
            string description,
            SparkToolRiskLevel risk,
            string schemaJson,
            Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<object?>> executor)
        {
            _executor = executor;
            Metadata = new SparkToolMetadata
            {
                Id = id,
                Name = name,
                Description = description,
                Category = SparkToolCategory.Development,
                RiskLevel = risk,
                InputSchemaJson = schemaJson,
                DefaultTimeout = TimeSpan.FromSeconds(120)
            };
        }

        public SparkToolMetadata Metadata { get; }

        public async Task<SparkToolExecutionResponse> ExecuteAsync(
            SparkToolExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var result = await _executor(request.Arguments, cancellationToken).ConfigureAwait(false);
                return SparkToolExecutionResponse.Ok(Metadata.Id, result, Metadata.RiskLevel, sw.Elapsed);
            }
            catch (Exception ex)
            {
                return SparkToolExecutionResponse.Fail(Metadata.Id, ex.Message, Metadata.RiskLevel, sw.Elapsed);
            }
        }
    }
}
