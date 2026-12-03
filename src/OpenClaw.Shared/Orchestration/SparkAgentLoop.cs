using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Orchestration;

/// <summary>
/// Execution phases in the SPARK agent loop state machine.
/// </summary>
public enum AgentLoopPhase
{
    Idle,
    InputValidation,
    ContextAssembly,
    Reasoning,
    ActuationBarrier,
    Execution,
    Checkpointing,
    Completed,
    Failed,
    Aborted
}

/// <summary>
/// Final termination reason for an agent loop run.
/// </summary>
public enum AgentStopReason
{
    Completed,
    MaxStepsReached,
    UserCancelled,
    PolicyViolation,
    Error
}

/// <summary>
/// Granular observability callbacks for each stage of the agent execution lifecycle.
/// </summary>
public sealed record SparkAgentLoopCallbacks
{
    public Action<AgentLoopPhase>? OnPhaseChanged { get; init; }
    public Action<int, int>? OnStepStarted { get; init; }
    public Action<string>? OnTextDelta { get; init; }
    public Action<string>? OnReasoningDelta { get; init; }
    public Action<SparkToolCallRequest>? OnToolCallStarted { get; init; }
    public Action<SparkToolCallRequest, SparkToolRiskLevel>? OnToolCallProposed { get; init; }
    public Action<SparkToolCallRequest, SparkToolExecutionResponse>? OnToolCallCompleted { get; init; }
    public Func<string, string, JsonObject, Task<bool>>? OnApprovalRequired { get; init; }
    public Action<int, bool>? OnStepCompleted { get; init; }
}

/// <summary>
/// Final result summary of an agent loop execution.
/// </summary>
public sealed record SparkAgentLoopResult
{
    public required bool Success { get; init; }
    public required string FinalText { get; init; }
    public string? ModelUsed { get; init; }
    public int StepsExecuted { get; init; }
    public IReadOnlyList<string> ToolsInvoked { get; init; } = Array.Empty<string>();
    public AgentStopReason StopReason { get; init; } = AgentStopReason.Completed;
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<SparkToolExecutionResponse> ExecutionHistory { get; init; } = Array.Empty<SparkToolExecutionResponse>();
}

/// <summary>
/// Master multi-turn agentic execution loop powering autonomous goal completion across all SPARK modes.
/// Implements a hardened state machine with cryptographic HMAC actuation barriers, parallel read-only tool batching,
/// Rakazo 6/25 and Hermes period-4 cycle guards, openfuse textOnlyToolResult sanitization, and persist-before-execute checkpointing.
/// </summary>
public sealed class SparkAgentLoop
{
    private readonly ISparkInferenceEngine _inference;
    private readonly ISparkToolRegistry _toolRegistry;
    private readonly ISparkDatabaseService? _database;
    private readonly HmacApprovalGuard _hmacGuard;
    private readonly List<string> _recentToolSignatures = new();

    public int MaxSteps { get; set; } = 8;
    public string AgentId { get; set; } = "spark-autonomous-agent";
    public string? SessionId { get; set; }
    public AgentLoopPhase CurrentPhase { get; private set; } = AgentLoopPhase.Idle;

    public SparkAgentLoop(
        ISparkInferenceEngine inference,
        ISparkToolRegistry toolRegistry,
        ISparkDatabaseService? database = null,
        HmacApprovalGuard? hmacGuard = null)
    {
        _inference = inference ?? throw new ArgumentNullException(nameof(inference));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _database = database;
        _hmacGuard = hmacGuard ?? (toolRegistry as SparkToolRegistry)?.HmacGuard ?? new HmacApprovalGuard();
    }

    public async Task<SparkAgentLoopResult> RunAsync(
        IList<SparkInferenceMessage> conversation,
        string systemPrompt,
        string? modelId = null,
        SparkTaskCategory category = SparkTaskCategory.ToolOrchestration,
        IReadOnlyCollection<string>? allowedToolIds = null,
        bool autoApproveHighRisk = false,
        SparkAgentLoopCallbacks? callbacks = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        // Phase 1: Input Validation
        SetPhase(AgentLoopPhase.InputValidation, callbacks);

        if (MaxSteps <= 0)
        {
            SetPhase(AgentLoopPhase.Failed, callbacks);
            return new SparkAgentLoopResult
            {
                Success = false,
                FinalText = string.Empty,
                StepsExecuted = 0,
                StopReason = AgentStopReason.Error,
                ErrorMessage = "MaxSteps must be greater than zero."
            };
        }

        var toolSpecs = BuildToolSpecs(allowedToolIds);
        var toolsInvoked = new List<string>();
        var executionHistory = new List<SparkToolExecutionResponse>();
        var fullReply = new StringBuilder();
        string? lastModel = modelId;

        for (int step = 1; step <= MaxSteps; step++)
        {
            if (ct.IsCancellationRequested)
            {
                SetPhase(AgentLoopPhase.Aborted, callbacks);
                return new SparkAgentLoopResult
                {
                    Success = false,
                    FinalText = fullReply.ToString().Trim(),
                    ModelUsed = lastModel,
                    StepsExecuted = step - 1,
                    ToolsInvoked = toolsInvoked,
                    StopReason = AgentStopReason.UserCancelled,
                    ErrorMessage = "Operation cancelled by user.",
                    ExecutionHistory = executionHistory
                };
            }

            callbacks?.OnStepStarted?.Invoke(step, MaxSteps);

            // Phase 2: Context Assembly
            SetPhase(AgentLoopPhase.ContextAssembly, callbacks);

            var req = new SparkInferenceRequest
            {
                Messages = conversation.ToList(),
                SystemPrompt = systemPrompt,
                ModelId = modelId,
                TaskCategory = category,
                Tools = toolSpecs.Count > 0 ? toolSpecs : null
            };

            // Phase 3: Reasoning
            SetPhase(AgentLoopPhase.Reasoning, callbacks);

            var stepText = new StringBuilder();
            var toolCalls = new List<SparkToolCallRequest>();
            string? stepError = null;

            try
            {
                await foreach (var ev in _inference.StreamChatAsync(req, ct).ConfigureAwait(false))
                {
                    if (!string.IsNullOrEmpty(ev.ModelUsed)) lastModel = ev.ModelUsed;

                    if (!string.IsNullOrEmpty(ev.ReasoningDelta))
                    {
                        callbacks?.OnReasoningDelta?.Invoke(ev.ReasoningDelta);
                    }

                    if (!string.IsNullOrEmpty(ev.TextDelta))
                    {
                        stepText.Append(ev.TextDelta);
                        callbacks?.OnTextDelta?.Invoke(ev.TextDelta);

                        // RepetitionGuard: detect 50%+ dominance in 60-char sliding window
                        if (CheckTextRepetition(stepText.ToString()))
                        {
                            SetPhase(AgentLoopPhase.Failed, callbacks);
                            return new SparkAgentLoopResult
                            {
                                Success = false,
                                FinalText = fullReply.ToString().Trim(),
                                ModelUsed = lastModel,
                                StepsExecuted = step,
                                ToolsInvoked = toolsInvoked,
                                StopReason = AgentStopReason.PolicyViolation,
                                ErrorMessage = "Repetition guard tripped: Model entered degenerative repetition loop.",
                                ExecutionHistory = executionHistory
                            };
                        }
                    }

                    if (ev.ToolCall != null)
                    {
                        toolCalls.Add(ev.ToolCall);
                    }

                    if (!string.IsNullOrEmpty(ev.ErrorMessage))
                    {
                        stepError = ev.ErrorMessage;
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                SetPhase(AgentLoopPhase.Aborted, callbacks);
                return new SparkAgentLoopResult
                {
                    Success = false,
                    FinalText = fullReply.ToString().Trim(),
                    ModelUsed = lastModel,
                    StepsExecuted = step - 1,
                    ToolsInvoked = toolsInvoked,
                    StopReason = AgentStopReason.UserCancelled,
                    ErrorMessage = "Inference streaming was cancelled.",
                    ExecutionHistory = executionHistory
                };
            }
            catch (Exception ex)
            {
                stepError = $"Inference error: {ex.Message}";
            }

            if (!string.IsNullOrEmpty(stepError))
            {
                SetPhase(AgentLoopPhase.Failed, callbacks);
                return new SparkAgentLoopResult
                {
                    Success = false,
                    FinalText = fullReply.Length > 0 ? fullReply.ToString().Trim() : stepError,
                    ModelUsed = lastModel,
                    StepsExecuted = step,
                    ToolsInvoked = toolsInvoked,
                    StopReason = AgentStopReason.Error,
                    ErrorMessage = stepError,
                    ExecutionHistory = executionHistory
                };
            }

            if (stepText.Length > 0)
            {
                if (fullReply.Length > 0) fullReply.AppendLine();
                fullReply.Append(stepText);
            }

            // Check if model decided to terminate without calling further tools
            if (toolCalls.Count == 0)
            {
                conversation.Add(new SparkInferenceMessage("assistant", stepText.ToString()));

                // Phase 6: Final Checkpointing
                SetPhase(AgentLoopPhase.Checkpointing, callbacks);
                await SaveCheckpointAsync(step, conversation, ct).ConfigureAwait(false);

                SetPhase(AgentLoopPhase.Completed, callbacks);
                callbacks?.OnStepCompleted?.Invoke(step, false);

                return new SparkAgentLoopResult
                {
                    Success = true,
                    FinalText = fullReply.ToString().Trim(),
                    ModelUsed = lastModel,
                    StepsExecuted = step,
                    ToolsInvoked = toolsInvoked,
                    StopReason = AgentStopReason.Completed,
                    ExecutionHistory = executionHistory
                };
            }

            // Assistant proposed tool call(s)
            conversation.Add(new SparkInferenceMessage("assistant", stepText.ToString(), ToolCalls: toolCalls));

            // Hermes Persist-Before-Execute: Save state to SQLite before any tool dispatch
            await SaveCheckpointAsync(step, conversation, ct).ConfigureAwait(false);

            // Phase 4 & 5: Actuation Barrier and Execution (with Parallel Read Batching)
            var executionBatches = PartitionToolCalls(toolCalls);

            foreach (var batch in executionBatches)
            {
                if (ct.IsCancellationRequested)
                {
                    SetPhase(AgentLoopPhase.Aborted, callbacks);
                    return new SparkAgentLoopResult
                    {
                        Success = false,
                        FinalText = fullReply.ToString().Trim(),
                        ModelUsed = lastModel,
                        StepsExecuted = step,
                        ToolsInvoked = toolsInvoked,
                        StopReason = AgentStopReason.UserCancelled,
                        ErrorMessage = "Execution cancelled before tool execution.",
                        ExecutionHistory = executionHistory
                    };
                }

                // If batch is read-only and has multiple calls, run in parallel up to concurrency 4
                bool isParallelBatch = batch.Count > 1 && IsReadOnlyBatch(batch);

                if (isParallelBatch)
                {
                    SetPhase(AgentLoopPhase.Execution, callbacks);
                    var throttler = new SemaphoreSlim(4, 4);
                    var tasks = batch.Select(async tc =>
                    {
                        await throttler.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            return await ExecuteSingleToolAsync(tc, step, autoApproveHighRisk, callbacks, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            throttler.Release();
                        }
                    }).ToList();

                    var results = await Task.WhenAll(tasks).ConfigureAwait(false);

                    foreach (var (tc, execResp) in results)
                    {
                        toolsInvoked.Add(tc.ToolName);
                        executionHistory.Add(execResp);
                        callbacks?.OnToolCallCompleted?.Invoke(tc, execResp);

                        var toolResultText = execResp.Success
                            ? JsonSerializer.Serialize(execResp.Result)
                            : $"Tool '{tc.ToolName}' failed: {execResp.Error}";

                        toolResultText = StripBase64Images(toolResultText);

                        if (toolResultText.Length > 12_000)
                        {
                            toolResultText = toolResultText[..12_000] + "\n... [truncated by SparkAgentLoop barrier]";
                        }

                        conversation.Add(new SparkInferenceMessage(
                            "tool",
                            toolResultText,
                            ToolCallId: tc.CallId,
                            ToolName: tc.ToolName));
                    }
                }
                else
                {
                    // Sequential execution with full Actuation Barrier
                    foreach (var tc in batch)
                    {
                        // Check Rakazo 6/25 identical call guard & Hermes period-4 cycle guard
                        var canonicalArgs = tc.Arguments.ToJsonString();
                        var toolSig = $"{tc.ToolName}:{canonicalArgs}";

                        int countInWindow = _recentToolSignatures.TakeLast(25).Count(s => s.Equals(toolSig, StringComparison.Ordinal));
                        if (countInWindow >= 5)
                        {
                            SetPhase(AgentLoopPhase.Failed, callbacks);
                            return new SparkAgentLoopResult
                            {
                                Success = false,
                                FinalText = fullReply.ToString().Trim(),
                                ModelUsed = lastModel,
                                StepsExecuted = step,
                                ToolsInvoked = toolsInvoked,
                                StopReason = AgentStopReason.PolicyViolation,
                                ErrorMessage = $"Rakazo loop guard tripped: Tool '{tc.ToolName}' invoked identically 6 times within the last 25 calls. Terminating runaway loop.",
                                ExecutionHistory = executionHistory
                            };
                        }
                        _recentToolSignatures.Add(toolSig);

                        if (DetectCycle(_recentToolSignatures, out var detectedPeriod))
                        {
                            SetPhase(AgentLoopPhase.Failed, callbacks);
                            return new SparkAgentLoopResult
                            {
                                Success = false,
                                FinalText = fullReply.ToString().Trim(),
                                ModelUsed = lastModel,
                                StepsExecuted = step,
                                ToolsInvoked = toolsInvoked,
                                StopReason = AgentStopReason.PolicyViolation,
                                ErrorMessage = $"Hermes cycle guard tripped: Detected period-{detectedPeriod} repeating tool execution loop.",
                                ExecutionHistory = executionHistory
                            };
                        }

                        var (_, execResp) = await ExecuteSingleToolAsync(tc, step, autoApproveHighRisk, callbacks, ct).ConfigureAwait(false);
                        toolsInvoked.Add(tc.ToolName);
                        executionHistory.Add(execResp);
                        callbacks?.OnToolCallCompleted?.Invoke(tc, execResp);

                        var toolResultText = execResp.Success
                            ? JsonSerializer.Serialize(execResp.Result)
                            : $"Tool '{tc.ToolName}' failed: {execResp.Error}";

                        toolResultText = StripBase64Images(toolResultText);

                        if (toolResultText.Length > 12_000)
                        {
                            toolResultText = toolResultText[..12_000] + "\n... [truncated by SparkAgentLoop barrier]";
                        }

                        conversation.Add(new SparkInferenceMessage(
                            "tool",
                            toolResultText,
                            ToolCallId: tc.CallId,
                            ToolName: tc.ToolName));
                    }
                }
            }

            // Phase 6: Checkpointing
            SetPhase(AgentLoopPhase.Checkpointing, callbacks);
            await SaveCheckpointAsync(step, conversation, ct).ConfigureAwait(false);
            callbacks?.OnStepCompleted?.Invoke(step, true);
        }

        // Exceeded configured MaxSteps
        SetPhase(AgentLoopPhase.Completed, callbacks);
        return new SparkAgentLoopResult
        {
            Success = true,
            FinalText = fullReply.ToString().Trim(),
            ModelUsed = lastModel,
            StepsExecuted = MaxSteps,
            ToolsInvoked = toolsInvoked,
            StopReason = AgentStopReason.MaxStepsReached,
            ExecutionHistory = executionHistory
        };
    }

    private async Task<(SparkToolCallRequest Call, SparkToolExecutionResponse Response)> ExecuteSingleToolAsync(
        SparkToolCallRequest tc,
        int step,
        bool autoApproveHighRisk,
        SparkAgentLoopCallbacks? callbacks,
        CancellationToken ct)
    {
        SetPhase(AgentLoopPhase.ActuationBarrier, callbacks);
        callbacks?.OnToolCallStarted?.Invoke(tc);

        var tool = _toolRegistry.GetTool(tc.ToolName);
        var riskLevel = tool?.Metadata.RiskLevel ?? SparkToolRiskLevel.Low;
        callbacks?.OnToolCallProposed?.Invoke(tc, riskLevel);

        // Actuation Barrier approval check
        bool approved = autoApproveHighRisk;
        if (!approved && tool != null && (riskLevel >= SparkToolRiskLevel.High || riskLevel == SparkToolRiskLevel.Critical))
        {
            if (callbacks?.OnApprovalRequired != null)
            {
                approved = await callbacks.OnApprovalRequired(tc.CallId, tc.ToolName, tc.Arguments).ConfigureAwait(false);
            }
            else
            {
                approved = false; // Block privileged execution if no approval handler wired
            }
        }
        else if (riskLevel < SparkToolRiskLevel.High)
        {
            approved = true;
        }

        // Phase 5: Execution
        SetPhase(AgentLoopPhase.Execution, callbacks);
        SparkToolExecutionResponse execResp;
        var sw = Stopwatch.StartNew();

        if (!approved)
        {
            sw.Stop();
            execResp = new SparkToolExecutionResponse
            {
                Success = false,
                Error = $"Tool '{tc.ToolName}' execution rejected by operator policy (Requires explicit approval).",
                Duration = sw.Elapsed
            };
        }
        else
        {
            var argsDict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in tc.Arguments)
            {
                argsDict[kv.Key] = ConvertJsonNode(kv.Value);
            }

            var canonicalArgs = JsonSerializer.Serialize(argsDict);
            string? ticket = null;
            if (approved && (riskLevel >= SparkToolRiskLevel.High || riskLevel == SparkToolRiskLevel.Critical))
            {
                ticket = _hmacGuard.CreateTicket(tc.ToolName, canonicalArgs);
            }

            var perms = tool != null
                ? new HashSet<string>(tool.Metadata.RequiredPermissions, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            execResp = await _toolRegistry.ExecuteToolAsync(new SparkToolExecutionRequest
            {
                ToolId = tc.ToolName,
                Arguments = argsDict,
                GrantedPermissions = perms,
                CallerIdentity = AgentId,
                IsApproved = approved,
                ApprovalId = ticket,
                SingleUseApprovalTicket = ticket,
                Lineage = new ExecutionLineage(
                    SessionId ?? "session_default",
                    tc.CallId,
                    null,
                    OpenClaw.Shared.Divisions.SparkDivision.Work,
                    step)
            }, ct).ConfigureAwait(false);
            sw.Stop();
        }

        await RecordToolAuditAsync(tc, execResp, riskLevel, approved, sw.Elapsed.TotalMilliseconds, ct).ConfigureAwait(false);
        return (tc, execResp);
    }

    private List<List<SparkToolCallRequest>> PartitionToolCalls(IReadOnlyList<SparkToolCallRequest> calls)
    {
        var batches = new List<List<SparkToolCallRequest>>();
        List<SparkToolCallRequest>? currentBatch = null;
        bool? currentIsReadOnly = null;

        foreach (var tc in calls)
        {
            var tool = _toolRegistry.GetTool(tc.ToolName);
            var risk = tool?.Metadata.RiskLevel ?? SparkToolRiskLevel.Low;
            bool isReadOnly = risk <= SparkToolRiskLevel.Medium &&
                              !tc.ToolName.Contains("write", StringComparison.OrdinalIgnoreCase) &&
                              !tc.ToolName.Contains("delete", StringComparison.OrdinalIgnoreCase) &&
                              !tc.ToolName.Contains("edit", StringComparison.OrdinalIgnoreCase);

            if (currentBatch == null || currentIsReadOnly != isReadOnly || !isReadOnly)
            {
                currentBatch = new List<SparkToolCallRequest>();
                batches.Add(currentBatch);
                currentIsReadOnly = isReadOnly;
            }
            currentBatch.Add(tc);
        }

        return batches;
    }

    private bool IsReadOnlyBatch(IReadOnlyList<SparkToolCallRequest> batch)
    {
        return batch.All(tc =>
        {
            var tool = _toolRegistry.GetTool(tc.ToolName);
            var risk = tool?.Metadata.RiskLevel ?? SparkToolRiskLevel.Low;
            return risk <= SparkToolRiskLevel.Medium &&
                   !tc.ToolName.Contains("write", StringComparison.OrdinalIgnoreCase) &&
                   !tc.ToolName.Contains("delete", StringComparison.OrdinalIgnoreCase) &&
                   !tc.ToolName.Contains("edit", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static bool DetectCycle(IReadOnlyList<string> signatures, out int cyclePeriod)
    {
        cyclePeriod = 0;
        int count = signatures.Count;
        for (int p = 2; p <= 4; p++)
        {
            int needed = p * 3;
            if (count < needed) continue;

            bool isCycle = true;
            for (int rep = 1; rep < 3; rep++)
            {
                for (int i = 0; i < p; i++)
                {
                    var baseItem = signatures[count - needed + i];
                    var compareItem = signatures[count - needed + (rep * p) + i];
                    if (!baseItem.Equals(compareItem, StringComparison.Ordinal))
                    {
                        isCycle = false;
                        break;
                    }
                }
                if (!isCycle) break;
            }

            if (isCycle)
            {
                cyclePeriod = p;
                return true;
            }
        }
        return false;
    }

    private static bool CheckTextRepetition(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 60) return false;
        var window = text[^60..];
        for (int len = 4; len <= 20; len++)
        {
            var pattern = window[^len..];
            int reps = 0;
            for (int i = window.Length - len; i >= 0; i -= len)
            {
                if (window.Substring(i, len).Equals(pattern, StringComparison.Ordinal))
                {
                    reps++;
                }
                else
                {
                    break;
                }
            }
            if (reps * len >= 30) // >= 50% dominance in 60-character sliding window
            {
                return true;
            }
        }
        return false;
    }

    private static string StripBase64Images(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("data:image", StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        try
        {
            return Regex.Replace(
                text,
                @"data:image\/[a-zA-Z0-9\+\-\.]+;base64,[a-zA-Z0-9\+\/=\s]{100,}",
                match => $"[Image payload omitted from history: {match.Length} bytes]",
                RegexOptions.Compiled,
                TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return text;
        }
    }

    private void SetPhase(AgentLoopPhase phase, SparkAgentLoopCallbacks? callbacks)
    {
        CurrentPhase = phase;
        callbacks?.OnPhaseChanged?.Invoke(phase);
    }

    private async Task SaveCheckpointAsync(int stepIndex, IList<SparkInferenceMessage> conversation, CancellationToken ct)
    {
        if (_database == null) return;

        try
        {
            var checkpointId = Guid.NewGuid().ToString("N");
            var stateJson = JsonSerializer.Serialize(new
            {
                stepIndex,
                agentId = AgentId,
                messageCount = conversation.Count,
                timestamp = DateTimeOffset.UtcNow
            });

            using var conn = await _database.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO agent_checkpoints (id, agent_id, session_id, step_index, state_json, created_at)
                VALUES ($id, $agentId, $sessionId, $step, $state, $now);
            ";
            cmd.Parameters.AddWithValue("$id", checkpointId);
            cmd.Parameters.AddWithValue("$agentId", AgentId);
            cmd.Parameters.AddWithValue("$sessionId", (object?)SessionId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$step", stepIndex);
            cmd.Parameters.AddWithValue("$state", stateJson);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Checkpointing should never crash active agent loop
        }
    }

    private async Task RecordToolAuditAsync(
        SparkToolCallRequest tc,
        SparkToolExecutionResponse response,
        SparkToolRiskLevel riskLevel,
        bool isApproved,
        double durationMs,
        CancellationToken ct)
    {
        if (_database == null) return;

        try
        {
            var execId = Guid.NewGuid().ToString("N");
            var auditId = Guid.NewGuid().ToString("N");
            var now = DateTimeOffset.UtcNow.ToString("O");
            var argsJson = tc.Arguments.ToJsonString();
            var resJson = response.Success
                ? JsonSerializer.Serialize(response.Result)
                : JsonSerializer.Serialize(new { error = response.Error });

            using var conn = await _database.OpenConnectionAsync(ct).ConfigureAwait(false);

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO tool_executions (id, session_id, tool_name, division, arguments_json, result_json, is_error, duration_ms, risk_level, approval_status, created_at)
                    VALUES ($id, $sessionId, $tool, 'AgentLoop', $args, $res, $err, $dur, $risk, $approval, $now);
                ";
                cmd.Parameters.AddWithValue("$id", execId);
                cmd.Parameters.AddWithValue("$sessionId", (object?)SessionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tool", tc.ToolName);
                cmd.Parameters.AddWithValue("$args", argsJson);
                cmd.Parameters.AddWithValue("$res", resJson);
                cmd.Parameters.AddWithValue("$err", response.Success ? 0 : 1);
                cmd.Parameters.AddWithValue("$dur", durationMs);
                cmd.Parameters.AddWithValue("$risk", riskLevel.ToString());
                cmd.Parameters.AddWithValue("$approval", isApproved ? "Approved" : "Rejected");
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO audit_logs (id, event_type, actor, target_resource, outcome, details_json, timestamp)
                    VALUES ($id, 'ToolExecution', $actor, $target, $outcome, $details, $now);
                ";
                cmd.Parameters.AddWithValue("$id", auditId);
                cmd.Parameters.AddWithValue("$actor", AgentId);
                cmd.Parameters.AddWithValue("$target", tc.ToolName);
                cmd.Parameters.AddWithValue("$outcome", response.Success ? "Success" : "Failure");
                cmd.Parameters.AddWithValue("$details", argsJson);
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Auditing telemetry failure must never abort tool loop
        }
    }

    private List<SparkInferenceToolSpec> BuildToolSpecs(IReadOnlyCollection<string>? allowedToolIds)
    {
        var specs = new List<SparkInferenceToolSpec>();
        var filter = allowedToolIds != null ? new HashSet<string>(allowedToolIds, StringComparer.OrdinalIgnoreCase) : null;

        foreach (var meta in _toolRegistry.ListTools())
        {
            if (filter != null && !filter.Contains(meta.Id)) continue;
            JsonObject schema;
            try
            {
                schema = JsonNode.Parse(meta.InputSchemaJson) as JsonObject
                    ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }
            catch
            {
                schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
            }
            specs.Add(new SparkInferenceToolSpec(meta.Id, meta.Description, schema));
        }

        return specs;
    }

    private static object? ConvertJsonNode(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out var s)) return s;
            if (val.TryGetValue<bool>(out var b)) return b;
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<double>(out var d)) return d;
            return val.ToJsonString();
        }
        return node.ToJsonString();
    }
}
