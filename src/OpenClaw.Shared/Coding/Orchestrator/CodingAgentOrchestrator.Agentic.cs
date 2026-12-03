using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Agents;
using OpenClaw.Shared.Coding.Diagnostics;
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
    /// with Explore -> Plan -> Iterative Patch/LSP/ConPTY Test/Debug (up to MaxDebugIterations=5)
    /// -> CodeReviewAgent Security Check -> Summary.
    /// Fails fast with an actionable configuration error when no coding model is available.
    /// </summary>
    public async Task<CodingMessage> ExecuteAgenticTaskAsync(
        string userPrompt,
        ISparkInferenceEngine inferenceEngine,
        string? preferredModelId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);
        ArgumentNullException.ThrowIfNull(inferenceEngine);

        // Pre-flight check: never pretend success when zero models are configured
        if (string.IsNullOrWhiteSpace(preferredModelId))
        {
            var available = await inferenceEngine.DiscoverAvailableModelsAsync(ct).ConfigureAwait(false);
            if (available.Count == 0)
            {
                const string errMsg = "Configure a coding model in Default Model / Local AI (no local Ollama or cloud models available).";
                var failMsg = new CodingMessage
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Role = "system",
                    Content = errMsg,
                    Timestamp = DateTimeOffset.UtcNow
                };
                _activeSession.History.Add(failMsg);
                MessageAppended?.Invoke(this, failMsg);
                PublishActivity(CodingAgentActivityType.Error, errMsg);
                throw new InvalidOperationException(errMsg);
            }
        }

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
            Description = "Analyzing workspace & capturing sidecar Git snapshot..."
        });

        _cachedAnalysis ??= await _analyzer.AnalyzeAsync(_workspaceRoot, ct).ConfigureAwait(false);
        var plan = _planner.CreatePlan(userPrompt, _cachedAnalysis);
        _activeSession = _activeSession with { ActivePlan = plan };
        PlanUpdated?.Invoke(this, plan);

        string? snapshotHash = null;
        try
        {
            snapshotHash = await _snapshotService.TakeSnapshotAsync("pre-agentic-turn", ct).ConfigureAwait(false);
        }
        catch { }

        string workspaceContext;
        try
        {
            workspaceContext = await _contextEngine.AssembleContextAsync(userPrompt, _cachedAnalysis, 3000, ct).ConfigureAwait(false);
        }
        catch
        {
            workspaceContext = $"Workspace: {_workspaceRoot}";
        }

        var initialModifiedCount = _activeSession.ModifiedFiles.Count;
        var scopedRegistry = BuildScopedCodingToolRegistry();
        var loop = new SparkAgentLoop(inferenceEngine, scopedRegistry) { MaxSteps = 16 };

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
            $"You are the SPARK Autonomous Coding Agent (OpenCode-grade software engineer) operating inside workspace '{_workspaceRoot}'.\n" +
            $"Detected Stack: {string.Join(", ", _cachedAnalysis.DetectedLanguages)} | Build: {_cachedAnalysis.BuildSystem ?? "Auto"} | Branch: {_cachedAnalysis.GitBranch ?? "N/A"}.\n\n" +
            $"Available workspace-scoped tools:\n" +
            $"- code_glob / code_list_files: locate source files matching glob patterns\n" +
            $"- code_read / code_read_file: read file lines with 2000-line / 50KB safety caps\n" +
            $"- code_grep: search code symbols and regex patterns across the repository\n" +
            $"- code_apply_patch: atomically apply OpenCode '*** Begin Patch' multi-file envelopes (with auto-rollback & immediate LSP/compiler diagnostics)\n" +
            $"- code_edit_file / code_write_file: targeted edits with automatic LSP/compiler diagnostic feedback\n" +
            $"- code_lsp_check: run direct LSP/compiler diagnostics on files\n" +
            $"- code_run_terminal: run builds, tests, or CLI tools inside persistent ConPTY terminal\n" +
            $"- code_git_status / code_git_diff: inspect working tree changes and diffs\n\n" +
            $"Workflow Rules:\n" +
            $"1. Explore relevant files with code_glob, code_grep, and code_read before editing.\n" +
            $"2. Apply multi-file edits atomically using code_apply_patch ('*** Begin Patch') or code_edit_file.\n" +
            $"3. Inspect returned LSP/compiler diagnostics after every edit and run build/tests via code_run_terminal.\n" +
            $"4. If compilation or tests fail, diagnose root cause and repair iteratively (max {CodingDebuggingAgent.MaxDebugIterations} repair cycles).\n" +
            $"5. Never fabricate file paths, symbol names, or test outcomes — cite only observed tool outputs.\n\n" +
            $"Repository Context Summary:\n{workspaceContext}";

        var toolTrace = new List<string>();
        var callbacks = new SparkAgentLoopCallbacks
        {
            OnToolCallStarted = tc =>
            {
                ActivityChanged?.Invoke(this, new CodingAgentActivity
                {
                    Type = tc.ToolName.Contains("patch") || tc.ToolName.Contains("edit") ? CodingAgentActivityType.EditingFile
                         : tc.ToolName.Contains("write") ? CodingAgentActivityType.WritingFile
                         : tc.ToolName.Contains("terminal") ? CodingAgentActivityType.ExecutingTerminal
                         : tc.ToolName.Contains("lsp") ? CodingAgentActivityType.Debugging
                         : CodingAgentActivityType.SearchingCodebase,
                    Description = $"Running coding tool: {tc.ToolName}"
                });
            },
            OnToolCallCompleted = (tc, resp) =>
            {
                var status = resp.Success ? "OK" : $"ERR: {resp.Error}";
                toolTrace.Add($"{tc.ToolName} ({status})");
            },
            OnApprovalRequired = async (_, toolName, args) =>
            {
                var level = toolName.Contains("terminal", StringComparison.OrdinalIgnoreCase)
                    ? CodingPermissionLevel.TerminalExecution
                    : CodingPermissionLevel.WorkspaceFileModification;
                return await _permissions.RequestPermissionAsync(level, toolName, _workspaceRoot, args.ToJsonString(), ct).ConfigureAwait(false);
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
                autoApproveHighRisk: false,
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
                FinalText = string.Empty,
                ErrorMessage = ex.Message
            };
        }

        if (!result.Success && string.IsNullOrWhiteSpace(result.FinalText))
        {
            var errText = result.ErrorMessage ?? "Configure a coding model in Default Model / Local AI.";
            PublishActivity(CodingAgentActivityType.Error, errText);
            throw new InvalidOperationException(errText);
        }

        var sessionChanges = _activeSession.ModifiedFiles.Skip(initialModifiedCount).ToList();
        CodeReviewReport? reviewReport = null;
        if (sessionChanges.Count > 0)
        {
            ActivityChanged?.Invoke(this, new CodingAgentActivity
            {
                Type = CodingAgentActivityType.ReviewingCode,
                Description = $"Running CodeReviewAgent check across {sessionChanges.Count} changed file(s)..."
            });
            reviewReport = _reviewer.ReviewChanges(sessionChanges);
        }

        var contentBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.FinalText))
        {
            contentBuilder.AppendLine(result.FinalText.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            contentBuilder.AppendLine($"Execution warning: {result.ErrorMessage}");
        }

        if (reviewReport != null && reviewReport.Findings.Count > 0)
        {
            contentBuilder.AppendLine();
            contentBuilder.AppendLine($"**Automated Code Review ({reviewReport.QualityScore:0}/100):** {reviewReport.Summary}");
        }

        if (toolTrace.Count > 0 || !string.IsNullOrEmpty(result.ModelUsed) || !string.IsNullOrEmpty(snapshotHash))
        {
            contentBuilder.AppendLine();
            contentBuilder.Append($"_Model: {result.ModelUsed ?? preferredModelId ?? "Unknown"}");
            if (toolTrace.Count > 0)
                contentBuilder.Append($" | Trace ({toolTrace.Count}): {string.Join(" -> ", toolTrace)}");
            if (!string.IsNullOrEmpty(snapshotHash))
                contentBuilder.Append($" | Snapshot: {snapshotHash[..8]}");
            contentBuilder.Append('_');
        }

        var agentMsg = new CodingMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Role = "agent",
            Content = contentBuilder.ToString().Trim(),
            FileChanges = sessionChanges.Count > 0 ? sessionChanges : null,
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
            Type = result.Success ? CodingAgentActivityType.Completed : CodingAgentActivityType.Error,
            Description = result.Success ? "Completed agentic coding turn." : (result.ErrorMessage ?? "Coding turn failed.")
        });

        return agentMsg;
    }

    private SparkToolRegistry BuildScopedCodingToolRegistry()
    {
        var registry = new SparkToolRegistry(reversalManager: _reversalManager);

        Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<object?>> globExecutor = async (args, ct) =>
        {
            var pattern = GetStringArg(args, "pattern") ?? "*";
            var subpath = GetStringArg(args, "subpath");
            var root = string.IsNullOrWhiteSpace(subpath)
                ? _workspaceRoot
                : _fileOps.ResolveSecurePath(subpath);
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException($"Directory not found: {subpath ?? "."}");

            var maxFiles = Math.Clamp(GetIntArg(args, "maxFiles", 200), 1, 500);
            var ignored = new[] { "\\.git\\", "/.git/", "\\bin\\", "/bin/", "\\obj\\", "/obj/", "\\node_modules\\", "/node_modules/" };
            var simplePattern = pattern.StartsWith("**/", StringComparison.Ordinal) ? pattern[3..] : pattern;

            var files = await Task.Run(() =>
                Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Where(f => !ignored.Any(ig => f.Contains(ig, StringComparison.OrdinalIgnoreCase)))
                    .Where(f =>
                    {
                        var rel = Path.GetRelativePath(_workspaceRoot, f).Replace('\\', '/');
                        return pattern == "*" ||
                               FileSystemName.MatchesSimpleExpression(simplePattern, Path.GetFileName(rel), ignoreCase: true) ||
                               FileSystemName.MatchesSimpleExpression(pattern, rel, ignoreCase: true);
                    })
                    .Take(maxFiles)
                    .Select(f => Path.GetRelativePath(_workspaceRoot, f).Replace('\\', '/'))
                    .ToList(), ct).ConfigureAwait(false);

            return new { workspaceRoot = _workspaceRoot, pattern, count = files.Count, files };
        };

        registry.RegisterTool(new CodingScopedTool(
            id: "code_glob",
            name: "Glob Workspace Files",
            description: "Finds workspace files matching a glob pattern (e.g. '*.cs', '**/*.ts').",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"pattern":{"type":"string"},"subpath":{"type":"string"},"maxFiles":{"type":"integer"}}}""",
            executor: globExecutor));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_list_files",
            name: "List Workspace Files",
            description: "Lists source and configuration files in the active repository.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"subpath":{"type":"string"},"maxFiles":{"type":"integer"}}}""",
            executor: globExecutor));

        Func<IReadOnlyDictionary<string, object?>, CancellationToken, Task<object?>> readExecutor = async (args, ct) =>
        {
            var path = GetRequiredStringArg(args, "path");
            int? offset = args.TryGetValue("lineOffset", out var o) && o != null ? Convert.ToInt32(o) : null;
            int? count = args.TryGetValue("lineCount", out var c) && c != null ? Convert.ToInt32(c) : 250;
            await _permissions.RequestPermissionAsync(CodingPermissionLevel.ReadOnly, "Read File", path, ct: ct).ConfigureAwait(false);
            var (content, isBinary, totalLines, isTruncated) = await _fileOps.ReadFileAsync(path, offset, count, ct).ConfigureAwait(false);
            return new { path, isBinary, totalLines, isTruncated, content };
        };

        registry.RegisterTool(new CodingScopedTool(
            id: "code_read",
            name: "Read File",
            description: "Reads a workspace file with 2000-line / 50KB cap and secret exclusion.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"lineOffset":{"type":"integer"},"lineCount":{"type":"integer"}},"required":["path"]}""",
            executor: readExecutor));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_read_file",
            name: "Read File",
            description: "Reads a file inside the workspace with optional 1-based lineOffset and lineCount.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"lineOffset":{"type":"integer"},"lineCount":{"type":"integer"}},"required":["path"]}""",
            executor: readExecutor));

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
            id: "code_apply_patch",
            name: "Apply Begin Patch",
            description: "Atomically applies an OpenCode '*** Begin Patch' multi-file envelope (Add File, Update File, Delete File, Move to) with automatic rollback on failure and immediate LSP/compiler diagnostics.",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"patch":{"type":"string","description":"Full *** Begin Patch ... *** End Patch envelope"}},"required":["patch"]}""",
            executor: async (args, ct) =>
            {
                var patchText = GetRequiredStringArg(args, "patch");
                var records = await ApplyBeginPatchAsync(patchText, ct).ConfigureAwait(false);
                var touchedPaths = records
                    .Where(r => r.ChangeType != FileChangeType.Deleted)
                    .Select(r => r.FilePath)
                    .ToList();
                var diagnostics = await CheckLspDiagnosticsSafeAsync(touchedPaths, ct).ConfigureAwait(false);
                return new
                {
                    appliedCount = records.Count,
                    files = records.Select(r => new { path = r.FilePath, change = r.ChangeType.ToString(), diff = r.Diff?.RawDiffText }).ToList(),
                    diagnostics
                };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_edit_file",
            name: "Edit File",
            description: "Replaces exact oldString with newString inside a workspace file and feeds back immediate LSP/compiler diagnostics.",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"oldString":{"type":"string"},"newString":{"type":"string"},"replaceAll":{"type":"boolean"}},"required":["path","oldString","newString"]}""",
            executor: async (args, ct) =>
            {
                var path = GetRequiredStringArg(args, "path");
                var oldStr = GetRequiredStringArg(args, "oldString");
                var newStr = GetStringArg(args, "newString") ?? string.Empty;
                var replaceAll = GetBoolArg(args, "replaceAll", false);
                var change = await EditFileAsync(path, oldStr, newStr, replaceAll, ct).ConfigureAwait(false);
                var diagnostics = await CheckLspDiagnosticsSafeAsync(new[] { change.FilePath }, ct).ConfigureAwait(false);
                return new { path = change.FilePath, status = change.Status.ToString(), diff = change.Diff?.RawDiffText, diagnostics };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_write_file",
            name: "Write File",
            description: "Creates or overwrites a file inside the workspace and runs immediate LSP/compiler diagnostics.",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""",
            executor: async (args, ct) =>
            {
                var path = GetRequiredStringArg(args, "path");
                var content = GetStringArg(args, "content") ?? string.Empty;
                var change = await WriteFileAsync(path, content, ct).ConfigureAwait(false);
                var diagnostics = await CheckLspDiagnosticsSafeAsync(new[] { change.FilePath }, ct).ConfigureAwait(false);
                return new { path = change.FilePath, changeType = change.ChangeType.ToString(), status = change.Status.ToString(), diagnostics };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_lsp_check",
            name: "Check LSP Diagnostics",
            description: "Runs direct LSP/compiler diagnostics on one or more workspace files.",
            risk: SparkToolRiskLevel.Low,
            schemaJson: """{"type":"object","properties":{"files":{"type":"array","items":{"type":"string"}}},"required":["files"]}""",
            executor: async (args, ct) =>
            {
                var files = ExtractStringList(args, "files");
                var diagnostics = await CheckLspDiagnosticsSafeAsync(files, ct).ConfigureAwait(false);
                return new { count = diagnostics.Count, diagnostics };
            }));

        registry.RegisterTool(new CodingScopedTool(
            id: "code_run_terminal",
            name: "Run Terminal Command",
            description: "Executes a command in the persistent ConPTY workspace terminal (build, test, git, CLI).",
            risk: SparkToolRiskLevel.High,
            schemaJson: """{"type":"object","properties":{"command":{"type":"string"},"workDir":{"type":"string"}},"required":["command"]}""",
            executor: async (args, ct) =>
            {
                var cmd = GetRequiredStringArg(args, "command");
                var workDir = GetStringArg(args, "workDir");
                var res = await ExecuteCommandAsync(cmd, workDir, ct: ct).ConfigureAwait(false);
                var errorAnalyses = res.ExitCode != 0
                    ? _debugger.ParseErrors(res.CombinedOutput).Take(8).ToList()
                    : new List<DebugDiagnosticAnalysis>();

                return new
                {
                    command = res.Command,
                    exitCode = res.ExitCode,
                    stdout = res.StandardOutput,
                    stderr = res.StandardError,
                    wallTimeSeconds = res.WallTimeSeconds,
                    parsedErrors = errorAnalyses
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

    private async Task<IReadOnlyList<LspDiagnostic>> CheckLspDiagnosticsSafeAsync(
        IReadOnlyList<string> relativePaths,
        CancellationToken ct)
    {
        if (relativePaths.Count == 0) return Array.Empty<LspDiagnostic>();
        try
        {
            return await _lspProvider.CheckFilesAsync(_workspaceRoot, relativePaths, ct).ConfigureAwait(false);
        }
        catch
        {
            return Array.Empty<LspDiagnostic>();
        }
    }

    private static IReadOnlyList<string> ExtractStringList(IReadOnlyDictionary<string, object?> args, string key)
    {
        if (!args.TryGetValue(key, out var val) || val == null) return Array.Empty<string>();
        if (val is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            return je.EnumerateArray()
                .Select(e => e.ToString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }
        if (val is IEnumerable<object?> enumerable && val is not string)
        {
            return enumerable.Select(o => o?.ToString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        return new[] { val.ToString() ?? "" }.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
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
