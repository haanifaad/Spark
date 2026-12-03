using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Divisions;
using OpenClaw.Shared.Security.Approvals;

namespace OpenClaw.Shared.VoiceMode;

public enum VoiceCrossModeIntent
{
    LocalVoiceAction = 0,
    ReadOnlyConsult = 1,
    SubmitBackgroundWork = 2,
    ExternalSideEffect = 3
}

/// <summary>
/// Mode-scoped capability guard for Voice Mode and cross-mode Voice delegations.
/// Replaces blanket cross-division blocks with scoped rules:
/// - Read-only consults and background Work delegation via <c>ISparkCrossModeBus</c> are permitted across divisions.
/// - Hardware-local Voice actions require Voice Mode or explicit consult scope.
/// - External/high-risk side effects fail closed unless explicitly approved via UI callback or <see cref="ISparkApprovalManager"/>.
/// </summary>
public sealed class VoiceModeCapabilityGuard
{
    private readonly IDivisionManager _divisionManager;
    private readonly ISparkApprovalManager? _approvalManager;
    private readonly ConcurrentDictionary<string, VoiceModeTaskRegistration> _activeTasks = new();
    private Func<string, IDictionary<string, string>, Task<bool>>? _approvalCallback;

    public VoiceModeCapabilityGuard(
        IDivisionManager divisionManager,
        ISparkApprovalManager? approvalManager = null)
    {
        _divisionManager = divisionManager ?? throw new ArgumentNullException(nameof(divisionManager));
        _approvalManager = approvalManager;
    }

    /// <summary>
    /// Configures callback for requesting user approval before destructive / sensitive operations.
    /// </summary>
    public void ConfigureApprovalHandler(Func<string, IDictionary<string, string>, Task<bool>> handler)
    {
        _approvalCallback = handler;
    }

    /// <summary>
    /// Checks whether Voice Mode is currently active in SPARK.
    /// </summary>
    public bool IsVoiceModeActive()
    {
        return _divisionManager.ActiveDivision == SparkDivision.VoiceMode;
    }

    /// <summary>
    /// Enforces that hardware-local Voice Mode actions run when Voice Mode is active.
    /// Cross-mode background Work or read-only consults should use <see cref="CanExecute(string, VoiceCrossModeIntent, out string?)"/>.
    /// </summary>
    public void AssertVoiceModeActive(string actionName)
    {
        if (!CanExecute(actionName, ClassifyIntent(actionName), out var reason))
        {
            throw new InvalidOperationException($"[VoiceModeCapabilityGuard] Security Violation: {reason}");
        }
    }

    /// <summary>
    /// Evaluates whether a Voice or cross-mode operation is permitted based on active division and intent.
    /// </summary>
    public bool CanExecute(string actionName, out string? rejectionReason)
    {
        return CanExecute(actionName, ClassifyIntent(actionName), out rejectionReason);
    }

    /// <summary>
    /// Evaluates mode-scoped authorization:
    /// allows <see cref="VoiceCrossModeIntent.ReadOnlyConsult"/> and <see cref="VoiceCrossModeIntent.SubmitBackgroundWork"/>
    /// even when switching divisions or dispatching to Work/Code/Study/Creativity via the bus.
    /// </summary>
    public bool CanExecute(string actionName, VoiceCrossModeIntent intent, out string? rejectionReason)
    {
        if (intent is VoiceCrossModeIntent.ReadOnlyConsult or VoiceCrossModeIntent.SubmitBackgroundWork)
        {
            rejectionReason = null;
            return true;
        }

        if (!IsVoiceModeActive())
        {
            rejectionReason = $"Operation '{actionName}' ({intent}) requires activeDivision === 'voice-mode'. Current: '{_divisionManager.ActiveDivision}'.";
            return false;
        }

        rejectionReason = null;
        return true;
    }

    /// <summary>
    /// Validates safety boundaries for destructive, external side-effect, or cross-mode delegated actions.
    /// External/high-risk actions ALWAYS fail closed without explicit user approval.
    /// </summary>
    public async Task<bool> VerifyActionSafetyAsync(
        string actionName,
        IDictionary<string, string> parameters,
        CancellationToken ct = default)
    {
        var intent = ClassifyIntent(actionName);
        if (!CanExecute(actionName, intent, out _))
        {
            return false;
        }

        bool isHighRisk = intent == VoiceCrossModeIntent.ExternalSideEffect || IsHighRiskActionName(actionName);
        if (!isHighRisk)
        {
            return true;
        }

        if (_approvalManager != null &&
            parameters.TryGetValue("approval_id", out var approvalId) &&
            !string.IsNullOrWhiteSpace(approvalId))
        {
            var approved = await _approvalManager.VerifyAuthorizedAsync(
                approvalId,
                SparkHighImpactOperationType.SendExternalMessage,
                parameters,
                ct).ConfigureAwait(false);
            if (approved)
            {
                return true;
            }
        }

        if (_approvalCallback != null)
        {
            return await _approvalCallback(actionName, parameters).ConfigureAwait(false);
        }

        // Fail closed for high-risk or external side effects without confirmation.
        return false;
    }

    public static VoiceCrossModeIntent ClassifyIntent(string actionName)
    {
        if (string.IsNullOrWhiteSpace(actionName))
        {
            return VoiceCrossModeIntent.LocalVoiceAction;
        }

        var lower = actionName.Trim().ToLowerInvariant();
        if (IsHighRiskActionName(lower) || lower.Contains("external", StringComparison.Ordinal))
        {
            return VoiceCrossModeIntent.ExternalSideEffect;
        }

        if (lower.StartsWith("work.", StringComparison.Ordinal) ||
            lower.Contains("enqueue_work", StringComparison.Ordinal) ||
            lower.Contains("submit_work", StringComparison.Ordinal) ||
            lower.Contains("dispatch_work", StringComparison.Ordinal) ||
            lower.Contains("delegate_work", StringComparison.Ordinal))
        {
            return VoiceCrossModeIntent.SubmitBackgroundWork;
        }

        if (lower.StartsWith("consult.", StringComparison.Ordinal) ||
            lower.Contains("read_only", StringComparison.Ordinal) ||
            lower.Contains("voice_consult", StringComparison.Ordinal) ||
            lower.Contains("search_memory", StringComparison.Ordinal) ||
            lower.Contains("query_", StringComparison.Ordinal))
        {
            return VoiceCrossModeIntent.ReadOnlyConsult;
        }

        return VoiceCrossModeIntent.LocalVoiceAction;
    }

    private static bool IsHighRiskActionName(string actionName) => actionName.Trim().ToLowerInvariant() switch
    {
        "delete_file" or "file_delete" or "remove_dir" or "format" => true,
        "shutdown_spark" or "system_shutdown" or "restart" => true,
        "send_message" or "send_email" => true,
        "cmd_control" or "terminal_exec" => true,
        _ => false
    };

    /// <summary>
    /// Registers an ongoing background task owned by Voice Mode or delegated cross-mode work.
    /// </summary>
    public void RegisterTask(string taskId, string description)
    {
        if (!CanExecute("RegisterTask", VoiceCrossModeIntent.SubmitBackgroundWork, out var reason))
        {
            throw new InvalidOperationException(reason);
        }

        _activeTasks[taskId] = new VoiceModeTaskRegistration(taskId, description, DateTimeOffset.UtcNow, _divisionManager.ActiveDivision);
    }

    /// <summary>
    /// Unregisters a completed task.
    /// </summary>
    public void CompleteTask(string taskId)
    {
        _activeTasks.TryRemove(taskId, out _);
    }

    /// <summary>
    /// Tracks safe division transitions without killing active background work delegations.
    /// </summary>
    public void HandleDivisionChanged(SparkDivision previousDivision, SparkDivision newDivision)
    {
        if (previousDivision == SparkDivision.VoiceMode && newDivision != SparkDivision.VoiceMode)
        {
            // Background work tasks continue via ISparkCrossModeBus; hardware audio hooks pause in UI layer.
        }
    }

    public sealed record VoiceModeTaskRegistration(
        string TaskId,
        string Description,
        DateTimeOffset StartedAt,
        SparkDivision OwnerDivision);
}
