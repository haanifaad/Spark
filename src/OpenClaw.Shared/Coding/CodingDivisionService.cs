using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Agents;
using OpenClaw.Shared.Coding.BuildAnything;
using OpenClaw.Shared.Coding.CliIntelligence;
using OpenClaw.Shared.Coding.CyberSecurity;
using OpenClaw.Shared.Coding.Diagnostics;
using OpenClaw.Shared.Coding.Git;
using OpenClaw.Shared.Coding.Memory;
using OpenClaw.Shared.Coding.Models;
using OpenClaw.Shared.Coding.Orchestrator;
using OpenClaw.Shared.Coding.Permissions;
using OpenClaw.Shared.Coding.ReverseEngineering;
using OpenClaw.Shared.Coding.Sessions;
using OpenClaw.Shared.Coding.Terminal;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Security.Approvals;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Mcp;
using OpenClaw.Shared.Tools.Reversal;
using OpenClaw.Shared.Browser;

namespace OpenClaw.Shared.Coding;

/// <summary>
/// Singleton/scoped service managing the active Coding Division orchestrator,
/// SQLite recent workspaces, inference wiring, reversal backups, and LSP diagnostics.
/// </summary>
public sealed class CodingDivisionService : ICodingDivisionService
{
    private readonly ISparkMemoryStore? _memoryStore;
    private readonly CodingSessionManager _sessionManager;
    private readonly CodingPermissionManager _permissionManager;
    private readonly ISparkInferenceEngine? _inferenceEngine;
    private readonly ISparkApprovalManager? _approvalManager;
    private readonly ISparkReversalManager _reversalManager;
    private readonly ILspDiagnosticsProvider _lspProvider;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly ISparkToolRegistry? _toolRegistry;
    private CodingAgentOrchestrator? _orchestrator;
    private RepositoryAnalysis? _analysis;
    private CliAnythingEngine _cliEngine;

    public string? CurrentWorkspaceRoot => _orchestrator?.WorkspaceRoot;
    public RepositoryAnalysis? CurrentAnalysis => _analysis;
    public CodingSession? CurrentSession => _orchestrator?.ActiveSession;
    public CodingAgentOrchestrator? CurrentOrchestrator => _orchestrator;
    public CodingPermissionManager PermissionManager => _permissionManager;
    public CodingTerminalEngine? Terminal => _orchestrator?.Terminal;

    public ShannonAuditEngine AuditEngine { get; }
    public CraftEngine CraftEngine { get; }
    public CliAnythingEngine CliEngine => _cliEngine;
    public ReaEngine ReverseEngine { get; }
    public CodingDivisionWorkspaceContext Context => CodingDivisionWorkspaceContext.Instance;

    public event EventHandler<CodingAgentActivity>? ActivityChanged;
    public event EventHandler<CodingPlan>? PlanUpdated;
    public event EventHandler<FileChangeRecord>? FileChanged;
    public event EventHandler<CodingMessage>? MessageAppended;

    public CodingDivisionService(
        ISparkMemoryStore? memoryStore = null,
        CodingPermissionManager? permissionManager = null,
        CodingSessionManager? sessionManager = null,
        ISparkInferenceEngine? inferenceEngine = null,
        ISparkApprovalManager? approvalManager = null,
        ISparkReversalManager? reversalManager = null,
        ILspDiagnosticsProvider? lspProvider = null,
        ISparkDatabaseService? databaseService = null,
        ISparkToolRegistry? toolRegistry = null,
        ISparkMcpManager? mcpManager = null,
        ISparkBrowserWorker? browserWorker = null)
    {
        _memoryStore = memoryStore;
        _permissionManager = permissionManager ?? new CodingPermissionManager();
        _sessionManager = sessionManager ?? new CodingSessionManager();
        _inferenceEngine = inferenceEngine;
        _approvalManager = approvalManager;
        _reversalManager = reversalManager ?? new SparkReversalManager();
        _lspProvider = lspProvider ?? new LspDiagnosticsProvider();
        _databaseService = databaseService;
        _toolRegistry = toolRegistry;
        AuditEngine = new ShannonAuditEngine(browserWorker: browserWorker);
        CraftEngine = new CraftEngine(_inferenceEngine);
        ReverseEngine = new ReaEngine(mcpManager);
        _cliEngine = new CliAnythingEngine(Environment.CurrentDirectory, _permissionManager, _toolRegistry, _inferenceEngine);
    }

    public async Task<RepositoryAnalysis> OpenWorkspaceAsync(string workspaceRoot, CancellationToken ct = default)
    {
        if (_orchestrator != null)
        {
            _orchestrator.ActivityChanged -= OnActivityChanged;
            _orchestrator.PlanUpdated -= OnPlanUpdated;
            _orchestrator.FileChanged -= OnFileChanged;
            _orchestrator.MessageAppended -= OnMessageAppended;
            try { await _orchestrator.Terminal.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        var memory = _memoryStore != null ? new CodingMemoryManager(_memoryStore, workspaceRoot) : null;
        _orchestrator = new CodingAgentOrchestrator(
            workspaceRoot,
            _permissionManager,
            memory,
            _sessionManager,
            _reversalManager,
            _approvalManager,
            _lspProvider);

        _orchestrator.ActivityChanged += OnActivityChanged;
        _orchestrator.PlanUpdated += OnPlanUpdated;
        _orchestrator.FileChanged += OnFileChanged;
        _orchestrator.MessageAppended += OnMessageAppended;

        _cliEngine = new CliAnythingEngine(workspaceRoot, _permissionManager, _toolRegistry, _inferenceEngine);
        _analysis = await _orchestrator.AnalyzeWorkspaceAsync(ct).ConfigureAwait(false);
        Context.SetWorkspace(workspaceRoot, _analysis);

        await RecordRecentWorkspaceAsync(workspaceRoot, _analysis.ProjectName, ct).ConfigureAwait(false);
        return _analysis;
    }

    public async Task<CodingMessage> SendPromptAsync(string prompt, Func<string, Task<string>>? modelGenerator = null, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        if (modelGenerator == null && _inferenceEngine != null)
        {
            return await _orchestrator!.ExecuteAgenticTaskAsync(prompt, _inferenceEngine, null, ct).ConfigureAwait(false);
        }
        return await _orchestrator!.ExecuteTaskAsync(prompt, modelGenerator, ct).ConfigureAwait(false);
    }

    public async Task<CodingMessage> SendAgenticPromptAsync(
        string prompt,
        ISparkInferenceEngine inferenceEngine,
        string? preferredModelId = null,
        CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        var engine = inferenceEngine ?? _inferenceEngine
            ?? throw new InvalidOperationException("Configure a coding model in Default Model / Local AI.");

        return await _orchestrator!.ExecuteAgenticTaskAsync(prompt, engine, preferredModelId, ct).ConfigureAwait(false);
    }

    public async Task<FileChangeRecord> EditFileAsync(string filePath, string oldString, string newString, bool replaceAll = false, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.EditFileAsync(filePath, oldString, newString, replaceAll, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<FileChangeRecord>> ApplyBeginPatchAsync(string patchText, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.ApplyBeginPatchAsync(patchText, ct).ConfigureAwait(false);
    }

    public async Task<CommandExecutionResult> ExecuteCommandAsync(string commandLine, string? workDir = null, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.ExecuteCommandAsync(commandLine, workDir, ct: ct).ConfigureAwait(false);
    }

    public async Task<TestRunSummary> RunTestsAsync(string? testCommand = null, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.Tester.RunTestsAsync(testCommand, _analysis, ct: ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<string> Modified, IReadOnlyList<string> Untracked, IReadOnlyList<string> Staged, string RawStatus)> GetGitStatusAsync(CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.Git.GetStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task<string> GetGitDiffAsync(bool stagedOnly = false, string? filePath = null, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.Git.GetDiffAsync(stagedOnly, filePath, ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Output)> CreateGitCommitAsync(string message, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        var allowed = await _permissionManager.RequestPermissionAsync(
            CodingPermissionLevel.GitModification,
            "Git Commit",
            _orchestrator!.WorkspaceRoot,
            message,
            ct).ConfigureAwait(false);
        if (!allowed) return (false, "Git commit denied by permission policy.");

        var (modified, untracked, _, _) = await _orchestrator.Git.GetStatusAsync(ct).ConfigureAwait(false);
        var toStage = new List<string>(modified);
        toStage.AddRange(untracked);
        if (toStage.Count > 0)
            await _orchestrator.Git.StageFilesAsync(toStage, ct).ConfigureAwait(false);

        return await _orchestrator.Git.CreateCommitAsync(message, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListGitWorktreesAsync(CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.Git.ListWorktreesAsync(ct).ConfigureAwait(false);
    }

    public async Task<(bool Success, string Output)> CreateGitWorktreeAsync(string branchName, string relativePath, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.Git.CreateWorktreeAsync(branchName, relativePath, createBranch: true, ct).ConfigureAwait(false);
    }

    public async Task<bool> RollbackChangeAsync(FileChangeRecord change, CancellationToken ct = default)
    {
        EnsureWorkspaceOpened();
        return await _orchestrator!.FileOps.RevertChangeAsync(change, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<CodingSession>> GetSavedSessionsAsync(CancellationToken ct = default)
    {
        return _sessionManager.ListSavedSessionsAsync(ct);
    }

    public async Task<IReadOnlyList<string>> GetRecentWorkspacesAsync(int limit = 10, CancellationToken ct = default)
    {
        var results = new List<string>();
        if (_databaseService == null) return results;

        try
        {
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT root_path FROM workspaces ORDER BY last_opened_at DESC LIMIT @limit;";
            cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 50));
            using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var p = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                {
                    results.Add(p);
                }
            }
        }
        catch { }

        return results;
    }

    private async Task RecordRecentWorkspaceAsync(string rootPath, string projectName, CancellationToken ct)
    {
        if (_databaseService == null) return;
        try
        {
            var normalized = Path.GetFullPath(rootPath);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO workspaces (id, name, root_path, last_opened_at)
                VALUES (@id, @name, @root, @ts)
                ON CONFLICT(root_path) DO UPDATE SET
                    name = excluded.name,
                    last_opened_at = excluded.last_opened_at;";
            cmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("@name", projectName);
            cmd.Parameters.AddWithValue("@root", normalized);
            cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch { }
    }

    private void EnsureWorkspaceOpened()
    {
        if (_orchestrator == null)
        {
            throw new InvalidOperationException("No workspace is currently open. Call OpenWorkspaceAsync first.");
        }
    }

    private void OnActivityChanged(object? sender, CodingAgentActivity e) => ActivityChanged?.Invoke(this, e);
    private void OnPlanUpdated(object? sender, CodingPlan e) => PlanUpdated?.Invoke(this, e);
    private void OnFileChanged(object? sender, FileChangeRecord e) => FileChanged?.Invoke(this, e);
    private void OnMessageAppended(object? sender, CodingMessage e) => MessageAppended?.Invoke(this, e);
}
