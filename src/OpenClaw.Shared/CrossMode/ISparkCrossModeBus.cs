using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Divisions;

namespace OpenClaw.Shared.CrossMode;

public static class CrossModePermissionScopes
{
    public const string ReadOnly = "read-only";
    public const string Research = "research";
    public const string CodeEdit = "code-edit";
    public const string CreativeRender = "creative-render";
    public const string WorkExecute = "work-execute";
    public const string ExternalSideEffect = "external-side-effect";
}

public sealed class DelegationDepthExceededException : InvalidOperationException
{
    public int AttemptedDepth { get; }
    public int MaxDepth { get; }

    public DelegationDepthExceededException(int attemptedDepth, int maxDepth)
        : base($"Cross-mode delegation depth {attemptedDepth} exceeds maximum allowed depth {maxDepth}.")
    {
        AttemptedDepth = attemptedDepth;
        MaxDepth = maxDepth;
    }
}

public sealed class CrossModePermissionDeniedException : UnauthorizedAccessException
{
    public SparkDivision SourceMode { get; }
    public SparkDivision TargetMode { get; }

    public CrossModePermissionDeniedException(SparkDivision sourceMode, SparkDivision targetMode, string message)
        : base(message)
    {
        SourceMode = sourceMode;
        TargetMode = targetMode;
    }
}

public sealed class ChildModeExecutionFailedException : Exception
{
    public string ChildRunId { get; }
    public SparkDivision TargetMode { get; }
    public string ErrorCode { get; }

    public ChildModeExecutionFailedException(
        string childRunId,
        SparkDivision targetMode,
        string errorCode,
        string message,
        Exception? inner = null)
        : base(message, inner)
    {
        ChildRunId = childRunId;
        TargetMode = targetMode;
        ErrorCode = errorCode;
    }
}

public sealed record CrossModeDispatchRequest
{
    public SparkDivision SourceMode { get; init; }
    public SparkDivision TargetMode { get; init; }
    public required string Intent { get; init; }
    public string PayloadJson { get; init; } = "{}";
    public string RootSessionId { get; init; } = Guid.NewGuid().ToString("N");
    public string? ParentRunId { get; init; }
    public int CurrentDepth { get; init; }
    public IReadOnlyList<string>? ParentScopes { get; init; }
    public IReadOnlyList<string>? TargetModePolicy { get; init; }
    public bool IsExternalSideEffect { get; init; }
    public string? ApprovalId { get; init; }
    public string? ApprovalHmacTicket { get; init; }
    public string RequestedBy { get; init; } = "system";
}

public sealed record CrossModeDispatchReceipt(
    string ChildRunId,
    string? ParentRunId,
    string RootSessionId,
    int Depth,
    SparkDivision SourceMode,
    SparkDivision TargetMode,
    string Intent,
    IReadOnlyList<string> EffectivePermissions,
    string YieldingAckText,
    DateTimeOffset DispatchedUtc);

public sealed record CrossModeRunOutcome(
    string ChildRunId,
    bool Success,
    string Status,
    string Summary,
    IReadOnlyList<string> ProducedArtifactIds,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    DateTimeOffset? CompletedUtc = null);

public sealed record CrossModeDispatchContext(
    string RunId,
    string? ParentRunId,
    string RootSessionId,
    int Depth,
    SparkDivision SourceMode,
    SparkDivision TargetMode,
    string Intent,
    string PayloadJson,
    IReadOnlyList<string> EffectivePermissions,
    IArtifactEnvelopeStore ArtifactStore);

public sealed class CrossModeStatusEventArgs : EventArgs
{
    public required string RunId { get; init; }
    public string? ParentRunId { get; init; }
    public SparkDivision SourceMode { get; init; }
    public SparkDivision TargetMode { get; init; }
    public required string Intent { get; init; }
    public required string Status { get; init; }
    public string? Summary { get; init; }
    public IReadOnlyList<string> ArtifactIds { get; init; } = Array.Empty<string>();
}

public interface ICrossModeExecutionHandler
{
    SparkDivision TargetMode { get; }
    IReadOnlySet<string> DefaultPolicyScopes { get; }
    Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default);
}

public interface ISparkCrossModeBus
{
    event EventHandler<CrossModeStatusEventArgs>? RunStatusChanged;

    Task<CrossModeDispatchReceipt> DispatchAsync(
        CrossModeDispatchRequest request,
        CancellationToken ct = default);

    Task<CrossModeRunOutcome> AwaitOutcomeAsync(
        string childRunId,
        CancellationToken ct = default);

    Task<ArtifactEnvelope?> TryGetArtifactAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default);

    Task<bool> CancelRunAsync(string runId, CancellationToken ct = default);

    void RegisterHandler(ICrossModeExecutionHandler handler);
}
