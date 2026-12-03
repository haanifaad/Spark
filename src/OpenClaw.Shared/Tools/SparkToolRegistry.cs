using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Security.Audit;
using OpenClaw.Shared.Security.Sentinel;
using OpenClaw.Shared.Tools.Browser;
using OpenClaw.Shared.Tools.Connectors;
using OpenClaw.Shared.Tools.Development;
using OpenClaw.Shared.Tools.Filesystem;
using OpenClaw.Shared.Tools.Reversal;

namespace OpenClaw.Shared.Tools;

/// <summary>
/// Thread-safe implementation of the unified tool registry.
/// Enforces permission requirements, execution timeouts, risk classifications, cryptographic HMAC approval
/// tickets, state reversal captures, and comprehensive audit events across SQLite and JSONL audit logs.
/// </summary>
public class SparkToolRegistry : ISparkToolRegistry
{
    private readonly ConcurrentDictionary<string, ISparkTool> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISentinelReviewer? _sentinel;
    private readonly ISparkReversalManager? _reversalManager;
    private readonly HmacApprovalGuard _hmacGuard;
    private readonly ISparkAuditLogger? _auditLogger;
    private readonly ISparkDatabaseService? _databaseService;

    /// <summary>
    /// When true, any tool with RiskLevel >= High strictly requires a cryptographically valid HMAC ticket,
    /// even if IsApproved flag is set. Defaults to false for backward compatibility, automatically active when tickets are passed.
    /// </summary>
    public bool EnforceHmacTickets { get; set; }

    public HmacApprovalGuard HmacGuard => _hmacGuard;

    public SparkToolRegistry(
        ISentinelReviewer? sentinel = null,
        ISparkReversalManager? reversalManager = null,
        HmacApprovalGuard? hmacGuard = null,
        ISparkAuditLogger? auditLogger = null,
        ISparkDatabaseService? databaseService = null)
    {
        _sentinel = sentinel;
        _reversalManager = reversalManager;
        _hmacGuard = hmacGuard ?? new HmacApprovalGuard();
        _auditLogger = auditLogger;
        _databaseService = databaseService;
    }

    public event EventHandler<SparkToolExecutionEventArgs>? ToolExecutionCompleted;

    public void RegisterTool(ISparkTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (string.IsNullOrWhiteSpace(tool.Metadata.Id))
        {
            throw new ArgumentException("Tool must provide a non-empty Id.", nameof(tool));
        }

        _tools[tool.Metadata.Id] = tool;
    }

    public void RegisterStandardTools(SparkFilesystemBoundary? filesystemBoundary = null) =>
        RegisterStandardTools(filesystemBoundary, browserWorker: null);

    public void RegisterStandardTools(
        SparkFilesystemBoundary? filesystemBoundary,
        OpenClaw.Shared.Browser.ISparkBrowserWorker? browserWorker,
        OpenClaw.Shared.Inference.ISparkInferenceEngine? inferenceEngine = null)
    {
        var boundary = filesystemBoundary ?? new SparkFilesystemBoundary();
        RegisterTool(new SparkReadFileTool(boundary));
        RegisterTool(new SparkWriteFileTool(boundary));
        RegisterTool(new SparkEditFileTool(boundary));
        RegisterTool(new SparkListDirectoryTool(boundary));
        RegisterTool(new SparkDeleteFileTool(boundary));
        RegisterTool(new SparkGitStatusTool());
        RegisterTool(new SparkGitDiffTool());
        RegisterTool(new SparkRunCommandTool());
        RegisterTool(new SparkBuildTestTool());
        RegisterTool(new SparkBrowserNavigateTool());
        RegisterTool(new SparkBrowserSearchTool());
        RegisterTool(new SparkBrowserDownloadTool(boundary));
        if (browserWorker != null)
        {
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "open"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "click"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "fill"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "screenshot"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "snapshot_ax"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "click_ref"));
            RegisterTool(new SparkBrowserInteractTool(browserWorker, "fill_secret"));
        }

        var notesConnector = new LocalProductivityNotesConnector();
        RegisterTool(new SparkNotesTool(notesConnector, "create"));
        RegisterTool(new SparkNotesTool(notesConnector, "list"));
        RegisterTool(new SparkNotesTool(notesConnector, "search"));
        RegisterTool(new SparkGeneralReasoningTool(inferenceEngine));
    }

    public bool UnregisterTool(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return false;
        return _tools.TryRemove(toolId, out _);
    }

    public ISparkTool? GetTool(string toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        return _tools.TryGetValue(toolId, out var tool) ? tool : null;
    }

    public IReadOnlyList<SparkToolMetadata> ListTools(
        SparkToolCategory? category = null,
        SparkToolRiskLevel? maxRiskLevel = null,
        bool includeDisabled = false)
    {
        var query = _tools.Values.Select(t => t.Metadata);

        if (!includeDisabled)
        {
            query = query.Where(m => m.IsEnabled);
        }

        if (category.HasValue)
        {
            query = query.Where(m => m.Category == category.Value);
        }

        if (maxRiskLevel.HasValue)
        {
            query = query.Where(m => m.RiskLevel <= maxRiskLevel.Value);
        }

        return query.OrderBy(m => m.Category).ThenBy(m => m.Name).ToList();
    }

    public async Task<SparkToolExecutionResponse> ExecuteToolAsync(
        SparkToolExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(request.ToolId))
        {
            sw.Stop();
            var resp = SparkToolExecutionResponse.Fail(
                string.Empty,
                "ToolId cannot be null or empty.",
                SparkToolRiskLevel.Low,
                sw.Elapsed);
            await RecordAuditAsync(request, resp, null, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }

        if (!_tools.TryGetValue(request.ToolId, out var tool))
        {
            if (request.ToolId.StartsWith("travel_", StringComparison.OrdinalIgnoreCase) ||
                request.ToolId.StartsWith("email_", StringComparison.OrdinalIgnoreCase) ||
                request.ToolId.StartsWith("shopping_", StringComparison.OrdinalIgnoreCase) ||
                request.ToolId.StartsWith("forms_", StringComparison.OrdinalIgnoreCase) ||
                request.ToolId.Equals("agent_general_reasoning", StringComparison.OrdinalIgnoreCase))
            {
                _tools.TryGetValue("agent_general_reasoning", out tool);
            }

            if (tool == null)
            {
                sw.Stop();
                var resp = SparkToolExecutionResponse.Fail(
                    request.ToolId,
                    $"Tool '{request.ToolId}' is not registered in the system tool catalog.",
                    SparkToolRiskLevel.Low,
                    sw.Elapsed);
                await RecordAuditAsync(request, resp, null, cancellationToken).ConfigureAwait(false);
                OnExecutionCompleted(request, resp);
                return resp;
            }
        }

        var meta = tool.Metadata;
        if (!meta.IsEnabled)
        {
            sw.Stop();
            var resp = SparkToolExecutionResponse.Fail(
                request.ToolId,
                $"Tool '{request.ToolId}' is currently disabled by administrative policy.",
                meta.RiskLevel,
                sw.Elapsed);
            await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }

        // 1. Permission verification
        if (meta.RequiredPermissions.Count > 0)
        {
            var missing = meta.RequiredPermissions
                .Where(p => !request.GrantedPermissions.Contains(p))
                .ToList();

            if (missing.Count > 0)
            {
                sw.Stop();
                var resp = SparkToolExecutionResponse.Fail(
                    request.ToolId,
                    $"Execution denied: Caller lacks required permissions [{string.Join(", ", missing)}].",
                    meta.RiskLevel,
                    sw.Elapsed);
                await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
                OnExecutionCompleted(request, resp);
                return resp;
            }
        }

        // 2. Sentinel safety check at execution boundary
        if (_sentinel != null)
        {
            var payload = request.Arguments.Count > 0
                ? string.Join(" ", request.Arguments.Select(kv => $"{kv.Key}={kv.Value}"))
                : string.Empty;

            var sentinelReq = new SentinelEvaluationRequest
            {
                TaskId = request.SessionId ?? request.Lineage?.SessionId ?? Guid.NewGuid().ToString("N"),
                ProposedToolName = meta.Id,
                OperationArguments = request.Arguments,
                TaskOriginalInstruction = request.CallerIdentity,
                DataPayloadText = payload
            };

            var verdict = await _sentinel.ReviewOperationAsync(sentinelReq, cancellationToken).ConfigureAwait(false);
            if (verdict.Decision == SentinelDecisionKind.Rejected)
            {
                sw.Stop();
                var resp = SparkToolExecutionResponse.Fail(
                    request.ToolId,
                    $"Execution rejected by Sentinel security review: {string.Join("; ", verdict.Reasons)}",
                    meta.RiskLevel,
                    sw.Elapsed);
                await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
                OnExecutionCompleted(request, resp);
                return resp;
            }

            if (verdict.Decision == SentinelDecisionKind.RequiresUserApproval && !request.IsApproved && string.IsNullOrWhiteSpace(request.ApprovalId))
            {
                sw.Stop();
                var resp = SparkToolExecutionResponse.Fail(
                    request.ToolId,
                    $"Execution denied: Sentinel policy requires explicit user approval before executing '{request.ToolId}'. {string.Join("; ", verdict.Reasons)}",
                    meta.RiskLevel,
                    sw.Elapsed);
                await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
                OnExecutionCompleted(request, resp);
                return resp;
            }
        }

        // 3. Dry run preview support
        if (request.DryRun)
        {
            sw.Stop();
            var dryRunResult = new
            {
                dryRun = true,
                message = $"Simulated dry-run for tool '{meta.Name}' ({meta.Id}). No state was altered.",
                riskLevel = meta.RiskLevel.ToString(),
                requiredPermissions = meta.RequiredPermissions
            };
            var resp = SparkToolExecutionResponse.Ok(meta.Id, dryRunResult, meta.RiskLevel, sw.Elapsed);
            await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }

        // 4. Actuation Barrier & Cryptographic HMAC Approval Verification
        if (meta.RiskLevel >= SparkToolRiskLevel.High)
        {
            var ticket = request.SingleUseApprovalTicket ?? request.ApprovalId;
            var canonicalArgsJson = JsonSerializer.Serialize(request.Arguments);

            if (!string.IsNullOrWhiteSpace(ticket))
            {
                bool isTicketValid = _hmacGuard.ValidateTicket(ticket, meta.Id, canonicalArgsJson);
                if (!isTicketValid)
                {
                    sw.Stop();
                    var resp = SparkToolExecutionResponse.Fail(
                        request.ToolId,
                        $"Execution denied: Unauthorized or invalid single-use HMAC approval ticket for '{request.ToolId}'.",
                        meta.RiskLevel,
                        sw.Elapsed);
                    await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
                    OnExecutionCompleted(request, resp);
                    return resp;
                }
            }
            else if (EnforceHmacTickets)
            {
                sw.Stop();
                var resp = SparkToolExecutionResponse.Fail(
                    request.ToolId,
                    $"Execution denied: High/Critical risk tool '{request.ToolId}' requires a valid single-use HMAC approval ticket.",
                    meta.RiskLevel,
                    sw.Elapsed);
                await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
                OnExecutionCompleted(request, resp);
                return resp;
            }
        }

        // 5. Pre-execution State Capture (Reversal Support)
        SparkReversalMetadata? reversalMeta = null;
        if (_reversalManager != null &&
            (meta.RiskLevel >= SparkToolRiskLevel.High ||
             meta.Id == "fs_write_file" || meta.Id == "fs_edit_file" || meta.Id == "fs_delete_file"))
        {
            try
            {
                reversalMeta = await _reversalManager.CapturePreExecutionStateAsync(
                    meta.Id,
                    request.Arguments,
                    SparkToolReversibility.Reversible,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Reversal capture error should not silently corrupt tool execution
            }
        }

        // 6. Bounded execution timeout wrapping
        var effectiveTimeout = meta.DefaultTimeout > TimeSpan.Zero
            ? meta.DefaultTimeout
            : TimeSpan.FromSeconds(30);

        using var timeoutCts = new CancellationTokenSource(effectiveTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var response = await tool.ExecuteAsync(request, linkedCts.Token).ConfigureAwait(false);
            sw.Stop();
            response.Duration = sw.Elapsed;
            response.RiskLevel = meta.RiskLevel;
            if (reversalMeta != null)
            {
                response.ReversalOperationId = reversalMeta.OperationId;
            }

            await RecordAuditAsync(request, response, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, response);
            return response;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            var resp = SparkToolExecutionResponse.Fail(
                meta.Id,
                $"Execution timed out after {effectiveTimeout.TotalSeconds:0.##}s bounded limit.",
                meta.RiskLevel,
                sw.Elapsed);
            await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            var resp = SparkToolExecutionResponse.Fail(
                meta.Id,
                "Tool execution was canceled by caller.",
                meta.RiskLevel,
                sw.Elapsed);
            await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }
        catch (Exception ex)
        {
            sw.Stop();
            var resp = SparkToolExecutionResponse.Fail(
                meta.Id,
                $"Tool execution error: {ex.Message}",
                meta.RiskLevel,
                sw.Elapsed);
            await RecordAuditAsync(request, resp, meta, cancellationToken).ConfigureAwait(false);
            OnExecutionCompleted(request, resp);
            return resp;
        }
    }

    public async Task<bool> UndoOperationAsync(string operationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(operationId) || _reversalManager == null)
        {
            return false;
        }

        return await _reversalManager.AttemptReversalAsync(operationId, this, ct).ConfigureAwait(false);
    }

    private async Task RecordAuditAsync(
        SparkToolExecutionRequest request,
        SparkToolExecutionResponse response,
        SparkToolMetadata? meta,
        CancellationToken ct)
    {
        var risk = meta?.RiskLevel ?? response.RiskLevel;
        var sessionId = request.SessionId ?? request.Lineage?.SessionId ?? "session_default";

        // 1. Append-only JSONL tamper-evident audit logger
        if (_auditLogger != null)
        {
            try
            {
                await _auditLogger.LogEventAsync(new SparkAuditRecord
                {
                    SessionId = sessionId,
                    UserId = request.UserId ?? "user_default",
                    Operation = $"tool_execution:{request.ToolId}",
                    ToolId = request.ToolId,
                    RiskLevel = risk,
                    Success = response.Success,
                    ResultSummary = response.Success ? "Tool execution completed successfully" : response.Error,
                    ErrorMessage = response.Error
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                // Logging failure must never break execution
            }
        }

        // 2. Master SQLite database persistence
        if (_databaseService != null)
        {
            try
            {
                var auditId = response.AuditId ?? Guid.NewGuid().ToString("N");
                var taskId = request.Lineage?.RunId ?? "task_default";
                var argsJson = JsonSerializer.Serialize(request.Arguments);
                var resultJson = response.Result != null ? JsonSerializer.Serialize(response.Result) : null;

                using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO tool_executions (id, session_id, tool_name, division, arguments_json, result_json, is_error, duration_ms, risk_level, approval_status, created_at)
                    VALUES ($id, $sessionId, $tool, 'Registry', $args, $res, $err, $dur, $risk, 'Executed', $now);
                ";
                cmd.Parameters.AddWithValue("$id", auditId);
                cmd.Parameters.AddWithValue("$sessionId", (object?)sessionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tool", request.ToolId);
                cmd.Parameters.AddWithValue("$args", argsJson);
                cmd.Parameters.AddWithValue("$res", (object?)resultJson ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$err", response.Success ? 0 : 1);
                cmd.Parameters.AddWithValue("$dur", response.Duration.TotalMilliseconds);
                cmd.Parameters.AddWithValue("$risk", risk.ToString());
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // DB logging failure should never crash caller
            }
        }
    }

    private void OnExecutionCompleted(SparkToolExecutionRequest req, SparkToolExecutionResponse res)
    {
        try
        {
            ToolExecutionCompleted?.Invoke(this, new SparkToolExecutionEventArgs(req, res));
        }
        catch
        {
            // Logging / event delivery should never crash registry execution
        }
    }
}
