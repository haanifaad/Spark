using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Security.Approvals;
using OpenClaw.Shared.Security.Sentinel;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Verification;
using OpenClaw.Shared.Watchdog;

namespace OpenClaw.Shared.Orchestration;

/// <summary>
/// Production DAG-capable Autonomous Agent Orchestrator with SQLite step checkpointing,
/// `crossed()` cycle deadlock guard, MagenticOne progress ledger checks,
/// idempotent ExternalEffect state transitions, and result verification.
/// </summary>
public sealed class SparkAgentOrchestrator : IAgentOrchestrator
{
    private readonly ITaskStateManager _stateManager;
    private readonly ITaskPlanner _planner;
    private readonly ISparkToolRegistry _toolRegistry;
    private readonly ISparkApprovalManager _approvalManager;
    private readonly ISentinelReviewer? _sentinel;
    private readonly ISparkMemoryStore? _memoryStore;
    private readonly TurnWatchdogMonitor? _watchdog;
    private readonly IResultVerifier? _resultVerifier;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runningTasks = new();
    private readonly ConcurrentDictionary<string, Task<SparkTask>> _activeExecutionTasks = new();

    public SparkAgentOrchestrator(
        ITaskStateManager stateManager,
        ITaskPlanner planner,
        ISparkToolRegistry toolRegistry,
        ISparkApprovalManager approvalManager,
        ISentinelReviewer? sentinel = null,
        ISparkMemoryStore? memoryStore = null,
        TurnWatchdogMonitor? watchdog = null,
        IResultVerifier? resultVerifier = null)
    {
        _stateManager = stateManager ?? throw new ArgumentNullException(nameof(stateManager));
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _approvalManager = approvalManager ?? throw new ArgumentNullException(nameof(approvalManager));
        _sentinel = sentinel;
        _memoryStore = memoryStore;
        _watchdog = watchdog;
        _resultVerifier = resultVerifier;
    }

    public async Task<SparkTask> SubmitTaskAsync(
        string instruction,
        string? title = null,
        SparkTaskPriority priority = SparkTaskPriority.Normal,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);

        var task = await _stateManager.CreateTaskAsync(instruction, title, priority, userId, ct).ConfigureAwait(false);
        task = await _stateManager.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Interpreting, "Analyzing user intent", userId, ct).ConfigureAwait(false);
        task = await _stateManager.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Planning, "Formulating DAG execution plan", userId, ct).ConfigureAwait(false);

        var plan = await _planner.CreatePlanAsync(task, _memoryStore, ct).ConfigureAwait(false);
        await _stateManager.SaveTaskAsync(task, ct).ConfigureAwait(false);

        if (_sentinel != null)
        {
            var firstStep = plan.PlannedSteps.FirstOrDefault();
            var sentinelReq = new SentinelEvaluationRequest
            {
                TaskId = task.TaskId,
                ProposedToolName = firstStep?.ToolName ?? "agent_general_reasoning",
                TaskOriginalInstruction = task.UserInstruction,
                FinancialAmount = plan.EstimatedTotalCost > 0 ? plan.EstimatedTotalCost : null
            };

            var sentinelVerdict = await _sentinel.ReviewOperationAsync(sentinelReq, ct).ConfigureAwait(false);
            if (sentinelVerdict.Decision == SentinelDecisionKind.Rejected)
            {
                task.OverallRiskLevel = sentinelVerdict.RiskLevel;
                return await _stateManager.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Failed,
                    $"Rejected by Sentinel security review: {string.Join("; ", sentinelVerdict.Reasons)}", userId, ct).ConfigureAwait(false);
            }

            if (sentinelVerdict.Decision == SentinelDecisionKind.RequiresUserApproval)
            {
                plan.PlannedSteps.ForEach(s => s.RequiresApproval = true);
            }
        }

        var nextState = plan.HasApprovalGatedSteps ? SparkTaskState.WaitingForApproval : SparkTaskState.Ready;
        var reason = plan.HasApprovalGatedSteps
            ? "Task plan formulated; human approval required for high-risk operations."
            : "Task DAG plan formulated; ready for execution.";

        task = await _stateManager.UpdateTaskStateAsync(task.TaskId, nextState, reason, userId, ct).ConfigureAwait(false);

        if (nextState == SparkTaskState.Ready)
        {
            _ = ExecuteTaskAsync(task.TaskId, userId, CancellationToken.None);
        }

        return task;
    }

    public async Task<SparkTask> ExecuteTaskAsync(string taskId, string userId = "default", CancellationToken ct = default)
    {
        while (true)
        {
            if (_activeExecutionTasks.TryGetValue(taskId, out var existingTask))
            {
                if (!existingTask.IsCompleted)
                {
                    return await existingTask.WaitAsync(ct).ConfigureAwait(false);
                }
                _activeExecutionTasks.TryRemove(taskId, out _);
            }

            var tcs = new TaskCompletionSource<SparkTask>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_activeExecutionTasks.TryAdd(taskId, tcs.Task))
            {
                try
                {
                    var result = await ExecuteTaskCoreAsync(taskId, userId, ct).ConfigureAwait(false);
                    tcs.TrySetResult(result);
                    return result;
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                    throw;
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    throw;
                }
                finally
                {
                    _activeExecutionTasks.TryRemove(taskId, out _);
                    _runningTasks.TryRemove(taskId, out _);
                }
            }
        }
    }

    /// <summary>
    /// OpenMausBot `crossed()` DAG cycle detector: validates no dependency cycle exists among steps.
    /// </summary>
    public static bool HasDependencyCycle(IReadOnlyList<SparkTaskStep> steps)
    {
        var byId = steps.ToDictionary(s => s.StepId, StringComparer.OrdinalIgnoreCase);
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=unvisited, 1=visiting, 2=done

        bool Dfs(string id)
        {
            state.TryGetValue(id, out int st);
            if (st == 1) return true; // Cycle!
            if (st == 2) return false;
            state[id] = 1;

            if (byId.TryGetValue(id, out var step))
            {
                foreach (var depId in step.DependsOnStepIds)
                {
                    if (byId.ContainsKey(depId) && Dfs(depId))
                        return true;
                }
            }
            state[id] = 2;
            return false;
        }

        foreach (var step in steps)
        {
            if (Dfs(step.StepId)) return true;
        }
        return false;
    }

    private async Task<SparkTask> ExecuteTaskCoreAsync(string taskId, string userId, CancellationToken ct)
    {
        var task = await _stateManager.GetTaskAsync(taskId, userId, ct).ConfigureAwait(false)
                   ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

        if (task.Status == SparkTaskState.Completed)
            return task;

        if (task.Status is not (SparkTaskState.Ready
            or SparkTaskState.WaitingForApproval
            or SparkTaskState.PausedAwaitingApproval
            or SparkTaskState.Paused
            or SparkTaskState.Executing
            or SparkTaskState.InterruptedRequiresReview
            or SparkTaskState.RequiresUserIntervention))
        {
            throw new InvalidOperationException($"Cannot execute task in state '{task.Status}'.");
        }

        if (HasDependencyCycle(task.Steps))
        {
            return await _stateManager.UpdateTaskStateAsync(
                taskId, SparkTaskState.Failed,
                "DAG execution halted by crossed() cycle detector: circular step dependency detected.",
                userId, ct).ConfigureAwait(false);
        }

        var sqliteMgr = _stateManager as SparkTaskStateManager;
        var ownerToken = $"owner_{Guid.NewGuid():N}";
        var turnId = $"exec_{taskId}_{Guid.NewGuid().ToString("N")[..6]}";
        if (sqliteMgr != null)
        {
            var acquired = await sqliteMgr.AcquireTurnLockAsync(taskId, turnId, ownerToken, "preparing", ct).ConfigureAwait(false);
            if (!acquired)
                throw new InvalidOperationException($"Another active worker holds the running turn lock for task '{taskId}'.");
        }

        var cts = new CancellationTokenSource();
        _runningTasks[taskId] = cts;
        var combinedCt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, ct).Token;
        string finalTurnStatus = "Completed";

        try
        {
            task = await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Executing, "Executing DAG steps", userId, combinedCt).ConfigureAwait(false);

            // Fail-closed check: never auto-replay an interrupted mutating step without explicit approval/reset
            var haltedMutating = task.Steps.FirstOrDefault(s => s.Status == SparkStepState.InterruptedRequiresReview);
            if (haltedMutating != null)
            {
                finalTurnStatus = "Paused";
                return await _stateManager.UpdateTaskStateAsync(
                    taskId, SparkTaskState.InterruptedRequiresReview,
                    $"Step {haltedMutating.Index} ('{haltedMutating.Description}') was interrupted during mutation and requires human review.",
                    userId, combinedCt).ConfigureAwait(false);
            }

            // Topological DAG scheduler loop
            int stallCounter = 0;
            while (task.Steps.Any(s => s.Status is not SparkStepState.Completed and not SparkStepState.Skipped))
            {
                combinedCt.ThrowIfCancellationRequested();

                var completedIds = new HashSet<string>(
                    task.Steps.Where(s => s.Status == SparkStepState.Completed).Select(s => s.StepId),
                    StringComparer.OrdinalIgnoreCase);

                var runnableSteps = task.Steps
                    .Where(s => s.Status is SparkStepState.Pending or SparkStepState.Ready or SparkStepState.WaitingForApproval)
                    .Where(s => s.DependsOnStepIds.All(dep => completedIds.Contains(dep)))
                    .OrderBy(s => s.Index)
                    .ToList();

                if (runnableSteps.Count == 0)
                {
                    var blockedFailed = task.Steps.FirstOrDefault(s => s.Status == SparkStepState.Failed);
                    var reason = blockedFailed != null
                        ? $"DAG blocked by failed step {blockedFailed.Index}: {blockedFailed.ErrorInfo}"
                        : "DAG deadlock: no remaining pending steps have satisfied dependencies.";
                    finalTurnStatus = "Failed";
                    return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed, reason, userId, combinedCt).ConfigureAwait(false);
                }

                var step = runnableSteps[0];

                if (task.IsUserTakeoverActive)
                {
                    finalTurnStatus = "Paused";
                    return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Paused, "Automated execution paused due to active user takeover.", userId, combinedCt).ConfigureAwait(false);
                }

                if (_sentinel != null)
                {
                    var sentinelVerdict = await _sentinel.ReviewOperationAsync(new SentinelEvaluationRequest
                    {
                        TaskId = taskId,
                        StepId = step.StepId,
                        ProposedToolName = step.ToolName,
                        OperationArguments = step.InputArguments,
                        TaskOriginalInstruction = task.UserInstruction
                    }, combinedCt).ConfigureAwait(false);

                    if (sentinelVerdict.Decision == SentinelDecisionKind.Rejected)
                    {
                        step.Status = SparkStepState.Failed;
                        step.ErrorInfo = $"Blocked by Sentinel safety review: {string.Join("; ", sentinelVerdict.Reasons)}";
                        await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);
                        finalTurnStatus = "Failed";
                        return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed, step.ErrorInfo, userId, combinedCt).ConfigureAwait(false);
                    }

                    if (sentinelVerdict.Decision == SentinelDecisionKind.RequiresUserApproval)
                        step.RequiresApproval = true;
                }

                if (step.RequiresApproval && string.IsNullOrEmpty(step.ApprovalId))
                {
                    var details = step.InputArguments.ToDictionary(k => k.Key, v => v.Value?.ToString() ?? string.Empty);
                    var approvalReq = await _approvalManager.RequestApprovalAsync(
                        SparkHighImpactOperationType.ExecutePrivilegedCommand,
                        $"Execute step {step.Index}: {step.Description} using tool {step.ToolName}",
                        details,
                        requestedBy: task.ActiveAgentIdentity ?? "SPARK",
                        cancellationToken: combinedCt).ConfigureAwait(false);

                    step.ApprovalId = approvalReq.ApprovalId;
                    step.Status = SparkStepState.WaitingForApproval;
                    await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);

                    if (sqliteMgr != null && step.IsMutating)
                    {
                        await sqliteMgr.UpsertExternalEffectAsync(new ExternalEffectRecord(
                            $"{taskId}:{step.StepId}", taskId, step.StepId, ExternalEffectState.Intended,
                            JsonSerializer.Serialize(step.InputArguments)), combinedCt).ConfigureAwait(false);
                    }

                    finalTurnStatus = "Paused";
                    return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.WaitingForApproval,
                        $"Approval required for step {step.Index}: {step.Description}", userId, combinedCt).ConfigureAwait(false);
                }

                // Record idempotent ExternalEffect if mutating
                var effectKey = $"{taskId}:{step.StepId}";
                if (sqliteMgr != null && step.IsMutating)
                {
                    var existingEff = await sqliteMgr.GetExternalEffectAsync(effectKey, combinedCt).ConfigureAwait(false);
                    if (existingEff?.State == ExternalEffectState.Completed)
                    {
                        step.Status = SparkStepState.Completed;
                        step.OutputResult = existingEff.ResultJson ?? "Idempotent replay skipped (effect already completed).";
                        await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);
                        continue;
                    }

                    await sqliteMgr.UpsertExternalEffectAsync(new ExternalEffectRecord(
                        effectKey, taskId, step.StepId, ExternalEffectState.Executing,
                        JsonSerializer.Serialize(step.InputArguments)), combinedCt).ConfigureAwait(false);
                }

                var stepTurnId = $"turn_{taskId}_{step.StepId}";
                _watchdog?.RegisterTurn(new TurnWatchdogMonitor.WatchedTurn
                {
                    TurnId = stepTurnId,
                    SessionId = taskId,
                    ToolName = step.ToolName,
                    StartedAt = DateTimeOffset.UtcNow
                });

                step.StartedAt = DateTimeOffset.UtcNow;
                step.Status = SparkStepState.Executing;
                await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);

                SparkToolExecutionResponse toolResponse;
                try
                {
                    var tool = _toolRegistry.GetTool(step.ToolName);
                    var permissions = tool != null
                        ? new HashSet<string>(tool.Metadata.RequiredPermissions, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    toolResponse = await _toolRegistry.ExecuteToolAsync(new SparkToolExecutionRequest
                    {
                        ToolId = step.ToolName,
                        Arguments = step.InputArguments,
                        GrantedPermissions = permissions,
                        CallerIdentity = "SPARK-Orchestrator",
                        SessionId = taskId,
                        IsApproved = !string.IsNullOrEmpty(step.ApprovalId),
                        ApprovalId = step.ApprovalId
                    }, combinedCt).ConfigureAwait(false);
                }
                finally
                {
                    _watchdog?.EndTurn(stepTurnId);
                }

                step.CompletedAt = DateTimeOffset.UtcNow;
                if (toolResponse.Success)
                {
                    step.Status = SparkStepState.Completed;
                    step.OutputResult = toolResponse.Result?.ToString();
                    step.VerificationPassed = true;
                    step.VerificationDetails = "Tool executed cleanly.";
                    stallCounter = 0;

                    if (sqliteMgr != null && step.IsMutating)
                    {
                        await sqliteMgr.UpsertExternalEffectAsync(new ExternalEffectRecord(
                            effectKey, taskId, step.StepId, ExternalEffectState.Completed,
                            ResultJson: step.OutputResult), combinedCt).ConfigureAwait(false);
                    }
                }
                else
                {
                    step.RetryCount++;
                    stallCounter++;
                    if (sqliteMgr != null && step.IsMutating)
                    {
                        await sqliteMgr.UpsertExternalEffectAsync(new ExternalEffectRecord(
                            effectKey, taskId, step.StepId, ExternalEffectState.Uncertain,
                            ResultJson: toolResponse.Error), combinedCt).ConfigureAwait(false);
                    }

                    // Non-mutating reads can retry up to MaxRetries; mutating/stalled steps fail closed for review
                    if (!step.IsMutating && step.RetryCount < step.MaxRetries && stallCounter < 3)
                    {
                        step.Status = SparkStepState.Ready;
                        step.ErrorInfo = toolResponse.Error;
                        await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);
                        continue;
                    }

                    step.Status = SparkStepState.Failed;
                    step.ErrorInfo = toolResponse.Error;
                    step.VerificationPassed = false;
                    step.VerificationDetails = $"Execution failed: {toolResponse.Error}";
                    await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);
                    finalTurnStatus = "Failed";
                    return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed, $"Step {step.Index} failed: {toolResponse.Error}", userId, combinedCt).ConfigureAwait(false);
                }

                await _stateManager.UpdateTaskStepAsync(taskId, step, userId, combinedCt).ConfigureAwait(false);
            }

            task = await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Reviewing, "Reviewing DAG execution outputs", userId, combinedCt).ConfigureAwait(false);
            task = await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Verifying, "Verifying real-world artifacts", userId, combinedCt).ConfigureAwait(false);

            if (_resultVerifier != null)
            {
                foreach (var artPath in task.Steps.SelectMany(s => s.ArtifactIds).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(artPath))
                    {
                        var report = await _resultVerifier.VerifyFileCreationAsync(artPath, combinedCt).ConfigureAwait(false);
                        if (!report.IsVerifiedSuccessful)
                        {
                            finalTurnStatus = "Failed";
                            return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed,
                                $"Artifact verification failed for '{artPath}': {string.Join("; ", report.VerificationNotes)}", userId, combinedCt).ConfigureAwait(false);
                        }
                    }
                }
            }

            if (task.Steps.All(s => s.Status is SparkStepState.Completed or SparkStepState.Skipped))
            {
                return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Completed,
                    $"Completed DAG workflow ({task.Steps.Count} step(s)).", userId, combinedCt).ConfigureAwait(false);
            }

            finalTurnStatus = "Failed";
            return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed, "Not all DAG steps succeeded.", userId, combinedCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            finalTurnStatus = "Paused";
            return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Paused, "Execution paused or cancelled.", userId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            finalTurnStatus = "Failed";
            return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Failed, $"Unexpected error: {ex.Message}", userId, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (sqliteMgr != null)
                await sqliteMgr.UpdateTurnPhaseAndReleaseAsync(turnId, ownerToken, "sent", finalTurnStatus, CancellationToken.None).ConfigureAwait(false);
            _runningTasks.TryRemove(taskId, out _);
        }
    }

    public async Task<SparkTask> PauseTaskAsync(string taskId, string userId = "default", CancellationToken ct = default)
    {
        if (_runningTasks.TryRemove(taskId, out var cts)) cts.Cancel();
        return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Paused, "Task paused by user", userId, ct).ConfigureAwait(false);
    }

    public async Task<SparkTask> ResumeTaskAsync(string taskId, string userId = "default", CancellationToken ct = default)
    {
        var task = await _stateManager.GetTaskAsync(taskId, userId, ct).ConfigureAwait(false)
                   ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

        if (task.Status is not (SparkTaskState.Paused or SparkTaskState.InterruptedRequiresReview or SparkTaskState.RequiresUserIntervention))
            throw new InvalidOperationException($"Cannot resume task in state '{task.Status}'.");

        // On operator resume of an interrupted task, clear InterruptedRequiresReview on non-completed steps only when explicitly resumed
        foreach (var step in task.Steps)
        {
            if (step.Status == SparkStepState.InterruptedRequiresReview)
            {
                step.Status = SparkStepState.Ready;
                await _stateManager.UpdateTaskStepAsync(taskId, step, userId, ct).ConfigureAwait(false);
            }
        }

        task = await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Ready, "Resumed by operator", userId, ct).ConfigureAwait(false);
        _ = ExecuteTaskAsync(taskId, userId, CancellationToken.None);
        return task;
    }

    public async Task<SparkTask> CancelTaskAsync(string taskId, string reason = "User cancelled", string userId = "default", CancellationToken ct = default)
    {
        if (_runningTasks.TryRemove(taskId, out var cts)) cts.Cancel();
        return await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Cancelled, reason, userId, ct).ConfigureAwait(false);
    }

    public async Task<SparkTask> ModifyTaskAsync(string taskId, string newInstruction, string reason = "User edit", string userId = "default", CancellationToken ct = default)
    {
        if (_runningTasks.TryRemove(taskId, out var cts)) cts.Cancel();
        var task = await _stateManager.ModifyTaskInstructionAsync(taskId, newInstruction, reason, userId, ct).ConfigureAwait(false);
        var replan = await _planner.ReplanAsync(task, reason, _memoryStore, ct).ConfigureAwait(false);
        await _stateManager.SaveTaskAsync(task, ct).ConfigureAwait(false);

        var nextState = replan.HasApprovalGatedSteps ? SparkTaskState.WaitingForApproval : SparkTaskState.Ready;
        task = await _stateManager.UpdateTaskStateAsync(taskId, nextState, "Task replanned.", userId, ct).ConfigureAwait(false);
        if (nextState == SparkTaskState.Ready)
            _ = ExecuteTaskAsync(taskId, userId, CancellationToken.None);
        return task;
    }

    public async Task<SparkTask> SetUserTakeoverAsync(string taskId, bool isTakeoverActive, string userId = "default", CancellationToken ct = default)
    {
        var task = await _stateManager.GetTaskAsync(taskId, userId, ct).ConfigureAwait(false)
                   ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

        task.IsUserTakeoverActive = isTakeoverActive;
        if (isTakeoverActive)
        {
            if (_runningTasks.TryRemove(taskId, out var cts)) cts.Cancel();
            task.Status = SparkTaskState.Paused;
            task.Metadata["UserTakeoverActive"] = "True";
            task.Metadata["UserTakeoverStartedAt"] = DateTimeOffset.UtcNow.ToString("O");
        }
        else
        {
            task.Metadata["UserTakeoverActive"] = "False";
            task.Metadata["UserTakeoverEndedAt"] = DateTimeOffset.UtcNow.ToString("O");
            task.Status = SparkTaskState.Ready;
        }

        await _stateManager.SaveTaskAsync(task, ct).ConfigureAwait(false);
        if (!isTakeoverActive)
            _ = ExecuteTaskAsync(taskId, userId, CancellationToken.None);

        return task;
    }

    public async Task<SparkTask> ApproveStepAsync(string taskId, string stepId, string approverIdentity, string expectedBindingSignature, string userId = "default", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approverIdentity);

        var task = await _stateManager.GetTaskAsync(taskId, userId, ct).ConfigureAwait(false)
                   ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

        var step = task.Steps.FirstOrDefault(s => s.StepId == stepId)
                   ?? throw new KeyNotFoundException($"Step '{stepId}' was not found in task '{taskId}'.");

        if (string.IsNullOrEmpty(step.ApprovalId))
            throw new InvalidOperationException("Step does not have a pending approval request.");

        _ = await _approvalManager.ApproveAsync(step.ApprovalId, approverIdentity, expectedBindingSignature, cancellationToken: ct).ConfigureAwait(false);

        step.Status = SparkStepState.Ready;
        await _stateManager.UpdateTaskStepAsync(taskId, step, userId, ct).ConfigureAwait(false);

        if (_stateManager is SparkTaskStateManager sqliteMgr && step.IsMutating)
        {
            await sqliteMgr.UpsertExternalEffectAsync(new ExternalEffectRecord(
                $"{taskId}:{step.StepId}", taskId, step.StepId, ExternalEffectState.Approved), ct).ConfigureAwait(false);
        }

        if (task.Steps.All(s => s.Status != SparkStepState.WaitingForApproval))
        {
            task = await _stateManager.UpdateTaskStateAsync(taskId, SparkTaskState.Ready, "Step approved; resuming DAG execution.", userId, ct).ConfigureAwait(false);
            _ = ExecuteTaskAsync(taskId, userId, CancellationToken.None);
        }

        return task;
    }
}
