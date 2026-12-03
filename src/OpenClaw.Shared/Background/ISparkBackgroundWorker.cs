using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Background;

public sealed record RoutineExecutionSummary(
    string RoutineId,
    bool Executed,
    bool SkippedByCheckScript,
    bool Success,
    string Message,
    DateTimeOffset Timestamp);

public sealed record ActiveBackgroundJobStatus(
    string JobId,
    string Name,
    string State,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt);

public sealed class BackgroundJobAlertEventArgs : EventArgs
{
    public required string AlertId { get; init; }
    public required string Severity { get; init; } // "Info" | "Warning" | "Critical"
    public required string Title { get; init; }
    public required string Message { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Contract for the persistent background daemon orchestrating routines, tasks, and watchdog checks.
/// </summary>
public interface ISparkBackgroundWorker : IAsyncDisposable
{
    Task StartAsync(CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
    SparkBackgroundWorkerStatus GetStatus();
    Task<int> PerformWorkerCycleAsync(CancellationToken ct = default);
    Task UpdateConfigAsync(SparkBackgroundWorkerConfig config, CancellationToken ct = default);
    Task<RoutineExecutionSummary> TriggerNowAsync(string routineId, CancellationToken ct = default);
    IReadOnlyList<ActiveBackgroundJobStatus> GetStatusSnapshot();
    event EventHandler<BackgroundJobAlertEventArgs>? AlertRaised;
}
