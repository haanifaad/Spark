using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Divisions;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Security.Approvals;
using OpenClaw.Shared.Security.Audit;

namespace OpenClaw.Shared.CrossMode;

/// <summary>
/// Typed cross-mode orchestration bus enforcing:
/// - Depth limit (<see cref="MaxCrossModeDepth"/> = 4)
/// - Intersection permission scoping (no privilege escalation)
/// - Single-use mode+run bound HMAC / approval validation for external side-effects
/// - Correlated lineage persistence and hierarchical cancellation propagation
/// - Yielding 500-char acknowledgment text for Voice delegations
/// </summary>
public sealed class SparkCrossModeBus : ISparkCrossModeBus, IDisposable
{
    public const int MaxCrossModeDepth = 4;
    public const int MaxVoiceYieldingAckChars = 500;

    private readonly IArtifactEnvelopeStore _artifactStore;
    private readonly ExecutionLineageTracker _lineageTracker;
    private readonly HmacApprovalGuard? _hmacGuard;
    private readonly ISparkApprovalManager? _approvalManager;
    private readonly ConcurrentDictionary<SparkDivision, ICrossModeExecutionHandler> _handlers = new();
    private readonly ConcurrentDictionary<string, RunRuntimeState> _runs = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<CrossModeStatusEventArgs>? RunStatusChanged;

    public SparkCrossModeBus(
        IArtifactEnvelopeStore artifactStore,
        ExecutionLineageTracker? lineageTracker = null,
        HmacApprovalGuard? hmacGuard = null,
        ISparkApprovalManager? approvalManager = null,
        IEnumerable<ICrossModeExecutionHandler>? handlers = null)
    {
        _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        _lineageTracker = lineageTracker ?? new ExecutionLineageTracker();
        _hmacGuard = hmacGuard;
        _approvalManager = approvalManager;

        if (handlers != null)
        {
            foreach (var handler in handlers)
            {
                RegisterHandler(handler);
            }
        }
    }

    public void RegisterHandler(ICrossModeExecutionHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handlers[handler.TargetMode] = handler;
    }

    public async Task<CrossModeDispatchReceipt> DispatchAsync(
        CrossModeDispatchRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Intent);

        int nextDepth = request.CurrentDepth + 1;
        RunRuntimeState? parentState = null;
        var rootSessionId = string.IsNullOrWhiteSpace(request.RootSessionId)
            ? Guid.NewGuid().ToString("N")
            : request.RootSessionId;

        if (!string.IsNullOrWhiteSpace(request.ParentRunId))
        {
            if (_runs.TryGetValue(request.ParentRunId, out parentState))
            {
                nextDepth = Math.Max(nextDepth, parentState.Record.Depth + 1);
                rootSessionId = parentState.Record.RootSessionId;
            }
            else
            {
                var persistedParent = await _lineageTracker.GetLineageAsync(request.ParentRunId, ct).ConfigureAwait(false);
                if (persistedParent != null)
                {
                    nextDepth = Math.Max(nextDepth, persistedParent.Depth + 1);
                    rootSessionId = persistedParent.RootSessionId;
                }
            }
        }

        if (nextDepth > MaxCrossModeDepth)
        {
            throw new DelegationDepthExceededException(nextDepth, MaxCrossModeDepth);
        }

        // Security check: single-use HMAC ticket or physical approval for external side effects
        await AuthorizeExternalSideEffectIfNeededAsync(request, ct).ConfigureAwait(false);

        if (!_handlers.TryGetValue(request.TargetMode, out var handler))
        {
            throw new InvalidOperationException($"No cross-mode execution handler is registered for target mode '{request.TargetMode}'.");
        }

        // Compute EffectivePermissions = Intersect(ParentScope, TargetModePolicy) — never escalates silently
        var effectivePermissions = ComputeIntersectionPermissions(request, handler);
        if (effectivePermissions.Count == 0)
        {
            throw new CrossModePermissionDeniedException(
                request.SourceMode,
                request.TargetMode,
                $"Permission intersection between {request.SourceMode} and {request.TargetMode} for '{request.Intent}' produced empty scope.");
        }

        var childRunId = $"cmr_{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        var lineageRecord = new ExecutionLineageRecord
        {
            RunId = childRunId,
            ParentRunId = request.ParentRunId,
            RootSessionId = rootSessionId,
            Depth = nextDepth,
            SourceMode = request.SourceMode,
            TargetMode = request.TargetMode,
            Intent = request.Intent,
            Status = "Running",
            EffectivePermissions = effectivePermissions,
            CreatedUtc = now
        };

        await _lineageTracker.RecordDispatchAsync(lineageRecord, ct).ConfigureAwait(false);

        var linkedCts = parentState != null
            ? CancellationTokenSource.CreateLinkedTokenSource(parentState.CancellationSource.Token, ct)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);

        var runtimeState = new RunRuntimeState(lineageRecord, linkedCts);
        _runs[childRunId] = runtimeState;
        parentState?.AddChild(childRunId);

        RaiseStatusChanged(childRunId, request.ParentRunId, request.SourceMode, request.TargetMode, request.Intent, "Running", null, Array.Empty<string>());

        var context = new CrossModeDispatchContext(
            childRunId,
            request.ParentRunId,
            rootSessionId,
            nextDepth,
            request.SourceMode,
            request.TargetMode,
            request.Intent,
            string.IsNullOrWhiteSpace(request.PayloadJson) ? "{}" : request.PayloadJson,
            effectivePermissions,
            _artifactStore);

        runtimeState.ExecutionTask = ExecuteChildAsync(handler, context, runtimeState);

        var ackText = BuildYieldingAckText(request.SourceMode, request.TargetMode, request.Intent, childRunId);

        return new CrossModeDispatchReceipt(
            ChildRunId: childRunId,
            ParentRunId: request.ParentRunId,
            RootSessionId: rootSessionId,
            Depth: nextDepth,
            SourceMode: request.SourceMode,
            TargetMode: request.TargetMode,
            Intent: request.Intent,
            EffectivePermissions: effectivePermissions,
            YieldingAckText: ackText,
            DispatchedUtc: now);
    }

    public async Task<CrossModeRunOutcome> AwaitOutcomeAsync(string childRunId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childRunId);

        if (_runs.TryGetValue(childRunId, out var state) && state.ExecutionTask != null)
        {
            return await state.ExecutionTask.WaitAsync(ct).ConfigureAwait(false);
        }

        var record = await _lineageTracker.GetLineageAsync(childRunId, ct).ConfigureAwait(false);
        if (record == null)
        {
            throw new KeyNotFoundException($"Cross-mode run '{childRunId}' was not found.");
        }

        return new CrossModeRunOutcome(
            record.RunId,
            string.Equals(record.Status, "Completed", StringComparison.OrdinalIgnoreCase),
            record.Status,
            record.Summary ?? string.Empty,
            Array.Empty<string>(),
            record.ErrorMessage != null ? "PersistedError" : null,
            record.ErrorMessage,
            record.CompletedUtc);
    }

    public Task<ArtifactEnvelope?> TryGetArtifactAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default)
    {
        return _artifactStore.TryGetArtifactAsync(artifactId, requestingMode, ct);
    }

    public async Task<bool> CancelRunAsync(string runId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return false;
        }

        if (!_runs.TryGetValue(runId, out var state))
        {
            return false;
        }

        state.CancelHierarchy(_runs);
        await _lineageTracker.UpdateOutcomeAsync(runId, "Cancelled", "Cancelled by parent or user.", "OperationCanceled", ct).ConfigureAwait(false);
        RaiseStatusChanged(
            state.Record.RunId,
            state.Record.ParentRunId,
            state.Record.SourceMode,
            state.Record.TargetMode,
            state.Record.Intent,
            "Cancelled",
            "Cancelled cleanly.",
            Array.Empty<string>());

        return true;
    }

    /// <summary>
    /// Creates a single-use HMAC ticket strictly bound to <paramref name="targetMode"/>, <paramref name="intent"/>, and <paramref name="boundRunId"/>.
    /// Replaying this ticket against another mode or run ID fails verification.
    /// </summary>
    public static string BuildApprovalToolKey(SparkDivision targetMode, string intent) =>
        $"crossmode:{targetMode}:{intent.Trim()}";

    public static string BuildCanonicalApprovalPayload(SparkDivision targetMode, string intent, string? boundRunId) =>
        JsonSerializer.Serialize(new
        {
            targetMode = targetMode.ToString(),
            intent = intent.Trim(),
            boundRunId = boundRunId ?? "root"
        });

    private async Task<CrossModeRunOutcome> ExecuteChildAsync(
        ICrossModeExecutionHandler handler,
        CrossModeDispatchContext context,
        RunRuntimeState state)
    {
        try
        {
            var outcome = await handler.ExecuteAsync(context, state.CancellationSource.Token).ConfigureAwait(false);
            var normalized = outcome with
            {
                ChildRunId = context.RunId,
                CompletedUtc = outcome.CompletedUtc ?? DateTimeOffset.UtcNow
            };

            if (!normalized.Success)
            {
                var errCode = string.IsNullOrWhiteSpace(normalized.ErrorCode) ? "ChildModeExecutionFailed" : normalized.ErrorCode;
                var errMsg = string.IsNullOrWhiteSpace(normalized.ErrorMessage) ? normalized.Summary : normalized.ErrorMessage;
                await _lineageTracker.UpdateOutcomeAsync(context.RunId, "Failed", normalized.Summary, errMsg, CancellationToken.None).ConfigureAwait(false);
                RaiseStatusChanged(context.RunId, context.ParentRunId, context.SourceMode, context.TargetMode, context.Intent, "Failed", normalized.Summary, normalized.ProducedArtifactIds);
                throw new ChildModeExecutionFailedException(context.RunId, context.TargetMode, errCode, errMsg);
            }

            await _lineageTracker.UpdateOutcomeAsync(context.RunId, normalized.Status, normalized.Summary, null, CancellationToken.None).ConfigureAwait(false);
            RaiseStatusChanged(context.RunId, context.ParentRunId, context.SourceMode, context.TargetMode, context.Intent, normalized.Status, normalized.Summary, normalized.ProducedArtifactIds);
            return normalized;
        }
        catch (OperationCanceledException)
        {
            await _lineageTracker.UpdateOutcomeAsync(context.RunId, "Cancelled", "Cancelled", "OperationCanceled", CancellationToken.None).ConfigureAwait(false);
            RaiseStatusChanged(context.RunId, context.ParentRunId, context.SourceMode, context.TargetMode, context.Intent, "Cancelled", "Cancelled", Array.Empty<string>());
            throw;
        }
        catch (ChildModeExecutionFailedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _lineageTracker.UpdateOutcomeAsync(context.RunId, "Failed", null, ex.Message, CancellationToken.None).ConfigureAwait(false);
            RaiseStatusChanged(context.RunId, context.ParentRunId, context.SourceMode, context.TargetMode, context.Intent, "Failed", ex.Message, Array.Empty<string>());
            throw new ChildModeExecutionFailedException(context.RunId, context.TargetMode, "ChildModeExecutionFailed", ex.Message, ex);
        }
    }

    private async Task AuthorizeExternalSideEffectIfNeededAsync(CrossModeDispatchRequest request, CancellationToken ct)
    {
        if (!request.IsExternalSideEffect)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.ApprovalHmacTicket) && _hmacGuard != null)
        {
            var toolKey = BuildApprovalToolKey(request.TargetMode, request.Intent);
            var payload = BuildCanonicalApprovalPayload(request.TargetMode, request.Intent, request.ParentRunId);
            if (_hmacGuard.ValidateTicket(request.ApprovalHmacTicket, toolKey, payload))
            {
                return;
            }

            throw new CrossModePermissionDeniedException(
                request.SourceMode,
                request.TargetMode,
                $"HMAC approval ticket rejected or replayed for '{toolKey}'.");
        }

        if (!string.IsNullOrWhiteSpace(request.ApprovalId) && _approvalManager != null)
        {
            var details = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["targetMode"] = request.TargetMode.ToString(),
                ["intent"] = request.Intent,
                ["parentRunId"] = request.ParentRunId ?? "root"
            };

            if (await _approvalManager.VerifyAuthorizedAsync(
                request.ApprovalId,
                SparkHighImpactOperationType.SendExternalMessage,
                details,
                ct).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new CrossModePermissionDeniedException(
            request.SourceMode,
            request.TargetMode,
            $"External side-effect delegation '{request.Intent}' from {request.SourceMode} to {request.TargetMode} requires explicit physical UI confirmation or valid single-use HMAC ticket.");
    }

    private static IReadOnlyList<string> ComputeIntersectionPermissions(
        CrossModeDispatchRequest request,
        ICrossModeExecutionHandler handler)
    {
        var parentScopes = request.ParentScopes is { Count: > 0 }
            ? new HashSet<string>(request.ParentScopes, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(GetDefaultParentScopes(request.SourceMode), StringComparer.OrdinalIgnoreCase);

        var targetPolicy = request.TargetModePolicy is { Count: > 0 }
            ? new HashSet<string>(request.TargetModePolicy, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(handler.DefaultPolicyScopes, StringComparer.OrdinalIgnoreCase);

        var intersected = parentScopes.Intersect(targetPolicy, StringComparer.OrdinalIgnoreCase).ToList();
        return intersected;
    }

    private static IEnumerable<string> GetDefaultParentScopes(SparkDivision sourceMode) => sourceMode switch
    {
        SparkDivision.VoiceMode => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.Research, CrossModePermissionScopes.WorkExecute, CrossModePermissionScopes.CodeEdit, CrossModePermissionScopes.CreativeRender],
        SparkDivision.Work => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.Research, CrossModePermissionScopes.WorkExecute, CrossModePermissionScopes.CodeEdit, CrossModePermissionScopes.CreativeRender],
        SparkDivision.Code => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.CodeEdit, CrossModePermissionScopes.WorkExecute],
        SparkDivision.Study => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.Research],
        SparkDivision.Creative => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.CreativeRender],
        _ => [CrossModePermissionScopes.ReadOnly, CrossModePermissionScopes.Research, CrossModePermissionScopes.WorkExecute]
    };

    private static string BuildYieldingAckText(SparkDivision sourceMode, SparkDivision targetMode, string intent, string childRunId)
    {
        var raw = sourceMode == SparkDivision.VoiceMode
            ? $"Working on {targetMode} task '{intent}' in the background (run {childRunId[..Math.Min(10, childRunId.Length)]}). I'll let you know as soon as it's done."
            : $"Dispatched '{intent}' to {targetMode} (run {childRunId}).";

        if (raw.Length <= MaxVoiceYieldingAckChars)
        {
            return raw;
        }

        return raw[..(MaxVoiceYieldingAckChars - 3)] + "...";
    }

    private void RaiseStatusChanged(
        string runId,
        string? parentRunId,
        SparkDivision sourceMode,
        SparkDivision targetMode,
        string intent,
        string status,
        string? summary,
        IReadOnlyList<string> artifactIds)
    {
        RunStatusChanged?.Invoke(this, new CrossModeStatusEventArgs
        {
            RunId = runId,
            ParentRunId = parentRunId,
            SourceMode = sourceMode,
            TargetMode = targetMode,
            Intent = intent,
            Status = status,
            Summary = summary,
            ArtifactIds = artifactIds
        });
    }

    public void Dispose()
    {
        foreach (var state in _runs.Values)
        {
            try
            {
                state.CancellationSource.Cancel();
                state.CancellationSource.Dispose();
            }
            catch
            {
            }
        }
        _runs.Clear();
    }

    private sealed class RunRuntimeState
    {
        private readonly List<string> _childRunIds = new();
        private readonly object _lock = new();

        public ExecutionLineageRecord Record { get; }
        public CancellationTokenSource CancellationSource { get; }
        public Task<CrossModeRunOutcome>? ExecutionTask { get; set; }

        public RunRuntimeState(ExecutionLineageRecord record, CancellationTokenSource cts)
        {
            Record = record;
            CancellationSource = cts;
        }

        public void AddChild(string childRunId)
        {
            lock (_lock)
            {
                _childRunIds.Add(childRunId);
            }
        }

        public void CancelHierarchy(ConcurrentDictionary<string, RunRuntimeState> allRuns)
        {
            try
            {
                if (!CancellationSource.IsCancellationRequested)
                {
                    CancellationSource.Cancel();
                }
            }
            catch
            {
            }

            List<string> snapshot;
            lock (_lock)
            {
                snapshot = _childRunIds.ToList();
            }

            foreach (var childId in snapshot)
            {
                if (allRuns.TryGetValue(childId, out var child))
                {
                    child.CancelHierarchy(allRuns);
                }
            }
        }
    }
}
