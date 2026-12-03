using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Cron.Autonomous;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Routines;
using OpenClaw.Shared.Watchdog;

namespace OpenClaw.Shared.Background;

/// <summary>
/// Persistent background daemon running scheduled routines (with deterministic check-script pre-gating),
/// queued DAG task execution, crash/sleep recovery, and TurnWatchdogMonitor stall alerting.
/// </summary>
public sealed class SparkBackgroundWorker : ISparkBackgroundWorker, IDisposable
{
    private readonly ITaskStateManager _stateManager;
    private readonly IAgentOrchestrator _orchestrator;
    private readonly ISparkAutonomousScheduler _scheduler;
    private readonly AutonomousRoutineScheduler? _routineScheduler;
    private readonly TurnWatchdogMonitor? _watchdog;
    private readonly Func<AutonomousRoutine, CancellationToken, Task<bool>>? _routineHandler;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private SparkBackgroundWorkerConfig _config = new();
    private readonly SparkBackgroundWorkerStatus _status = new();
    private CancellationTokenSource? _workerCts;
    private Task? _backgroundLoopTask;
    private bool _disposed;

    public event EventHandler<BackgroundJobAlertEventArgs>? AlertRaised;

    public SparkBackgroundWorker(
        ITaskStateManager stateManager,
        IAgentOrchestrator orchestrator,
        ISparkAutonomousScheduler scheduler,
        AutonomousRoutineScheduler? routineScheduler = null,
        TurnWatchdogMonitor? watchdog = null,
        Func<AutonomousRoutine, CancellationToken, Task<bool>>? routineHandler = null)
    {
        _stateManager = stateManager ?? throw new ArgumentNullException(nameof(stateManager));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _routineScheduler = routineScheduler;
        _watchdog = watchdog;
        _routineHandler = routineHandler;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_status.IsRunning)
                return;

            if (_routineScheduler != null)
                await _routineScheduler.LoadPersistedRoutinesAsync(ct).ConfigureAwait(false);

            var recovered = await _stateManager.RecoverInterruptedTasksAsync(ct: ct).ConfigureAwait(false);
            if (recovered > 0)
            {
                var alert = $"Recovered {recovered} interrupted task(s) on worker startup.";
                _status.RecentAlerts.Add(alert);
                RaiseAlert("Warning", "Crash Recovery", alert);
            }

            _status.IsRunning = true;
            _status.StartedAt = DateTimeOffset.UtcNow;
            _workerCts = new CancellationTokenSource();
            _backgroundLoopTask = Task.Run(() => WorkerLoopAsync(_workerCts.Token));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_status.IsRunning)
                return;

            _workerCts?.Cancel();
            if (_backgroundLoopTask != null)
            {
                try { await _backgroundLoopTask.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch { }
            }
            _status.IsRunning = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public SparkBackgroundWorkerStatus GetStatus()
    {
        _status.IsInQuietHours = IsCurrentlyQuietHours();
        return _status;
    }

    public Task UpdateConfigAsync(SparkBackgroundWorkerConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        return Task.CompletedTask;
    }

    public IReadOnlyList<ActiveBackgroundJobStatus> GetStatusSnapshot()
    {
        var list = new List<ActiveBackgroundJobStatus>();
        if (_routineScheduler != null)
        {
            foreach (var r in _routineScheduler.GetAllRoutines())
            {
                list.Add(new ActiveBackgroundJobStatus(r.Id, r.Title, r.Status.ToString(), r.NextRunAt, r.LastRunAt));
            }
        }
        return list;
    }

    public async Task<RoutineExecutionSummary> TriggerNowAsync(string routineId, CancellationToken ct = default)
    {
        var routine = _routineScheduler?.GetRoutine(routineId)
                      ?? throw new KeyNotFoundException($"Routine '{routineId}' not found.");

        return await ExecuteSingleRoutineAsync(routine, ct).ConfigureAwait(false);
    }

    public async Task<int> PerformWorkerCycleAsync(CancellationToken ct = default)
    {
        var processedCount = 0;

        _status.LastHeartbeatAt = DateTimeOffset.UtcNow;
        _status.ConsecutiveHeartbeats++;
        _status.IsInQuietHours = IsCurrentlyQuietHours();

        // 1. Tick legacy cron heartbeat
        try
        {
            var heartbeatReport = await _scheduler.PerformHeartbeatTickAsync(ct).ConfigureAwait(false);
            if (heartbeatReport.StalledTasksRecovered > 0)
            {
                var msg = $"Autonomous scheduler recovered {heartbeatReport.StalledTasksRecovered} stalled cron task(s).";
                _status.RecentAlerts.Add(msg);
                RaiseAlert("Warning", "Stalled Cron Recovered", msg);
            }
        }
        catch (Exception ex)
        {
            _status.RecentAlerts.Add($"Heartbeat tick failure: {ex.Message}");
        }

        // 2. Tick persistent script-gated routines
        if (_routineScheduler != null)
        {
            var dueRoutines = _routineScheduler.GetDueRoutines(DateTimeOffset.UtcNow);
            foreach (var routine in dueRoutines)
            {
                ct.ThrowIfCancellationRequested();
                var summary = await ExecuteSingleRoutineAsync(routine, ct).ConfigureAwait(false);
                if (summary.Executed) processedCount++;
            }
        }

        // 3. TurnWatchdogMonitor stall probe (180s threshold)
        if (_watchdog != null)
        {
            var stalls = _watchdog.CheckStalls(TimeSpan.FromSeconds(180));
            foreach (var stall in stalls)
            {
                _status.RecentAlerts.Add(stall.NoticeMessage);
                RaiseAlert("Warning", $"Watchdog ({stall.Reason})", stall.NoticeMessage);
            }
        }

        // 4. Execute pending Ready tasks (never replays InterruptedRequiresReview)
        var allTasks = await _stateManager.GetAllTasksAsync(ct: ct).ConfigureAwait(false);
        var readyTasks = allTasks.Where(t => t.Status == SparkTaskState.Ready).Take(_config.MaxConcurrentTasks).ToList();
        var waitingCount = allTasks.Count(t => t.Status is SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval or SparkTaskState.InterruptedRequiresReview);
        if (waitingCount > 0)
        {
            RaiseAlert("Info", "Approval Needed", $"{waitingCount} Work task(s) await operator review/approval.");
        }

        _status.ActiveTasksCount = readyTasks.Count;
        foreach (var task in readyTasks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _orchestrator.ExecuteTaskAsync(task.TaskId, task.UserId, ct).ConfigureAwait(false);
                processedCount++;
                _status.TotalTasksExecuted++;
            }
            catch (Exception ex)
            {
                _status.RecentAlerts.Add($"Task '{task.TaskId}' execution error in background: {ex.Message}");
            }
        }

        _status.ActiveTasksCount = 0;
        return processedCount;
    }

    private async Task<RoutineExecutionSummary> ExecuteSingleRoutineAsync(AutonomousRoutine routine, CancellationToken ct)
    {
        var (shouldWakeLlm, exitCode) = await _routineScheduler!.EvaluateCheckScriptGateAsync(routine, ct).ConfigureAwait(false);
        if (!shouldWakeLlm)
        {
            var skippedMsg = $"Check script exited {exitCode}; LLM execution skipped.";
            return new RoutineExecutionSummary(routine.Id, false, true, true, skippedMsg, DateTimeOffset.UtcNow);
        }

        try
        {
            bool ok;
            if (_routineHandler != null)
            {
                ok = await _routineHandler(routine, ct).ConfigureAwait(false);
            }
            else
            {
                var submitted = await _orchestrator.SubmitTaskAsync(
                    routine.Prompt,
                    $"[Routine] {routine.Title}",
                    SparkTaskPriority.Normal,
                    "default",
                    ct).ConfigureAwait(false);
                ok = submitted.Status != SparkTaskState.Failed;
            }

            _routineScheduler.RecordExecutionOutcome(routine.Id, ok, ok ? "Succeeded" : "Routine execution reported failure");
            if (routine.Status == RoutineStatus.PausedErrors)
            {
                _status.RecentAlerts.Add(routine.PauseReason ?? $"Routine '{routine.Title}' paused by circuit breaker.");
                RaiseAlert("Critical", "Routine Circuit Breaker", routine.PauseReason ?? routine.Title);
            }

            return new RoutineExecutionSummary(routine.Id, true, false, ok, ok ? "Executed" : "Failed", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            _routineScheduler.RecordExecutionOutcome(routine.Id, false, ex.Message);
            if (routine.Status == RoutineStatus.PausedErrors)
            {
                _status.RecentAlerts.Add(routine.PauseReason ?? ex.Message);
                RaiseAlert("Critical", "Routine Circuit Breaker", routine.PauseReason ?? ex.Message);
            }
            return new RoutineExecutionSummary(routine.Id, true, false, false, ex.Message, DateTimeOffset.UtcNow);
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PerformWorkerCycleAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _status.RecentAlerts.Add($"Worker loop unexpected error: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _config.HeartbeatIntervalSeconds)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RaiseAlert(string severity, string title, string message)
    {
        AlertRaised?.Invoke(this, new BackgroundJobAlertEventArgs
        {
            AlertId = Guid.NewGuid().ToString("N"),
            Severity = severity,
            Title = title,
            Message = message
        });
    }

    private bool IsCurrentlyQuietHours()
    {
        if (!_config.EnableQuietHours) return false;
        var now = DateTime.Now.TimeOfDay;
        return _config.QuietHoursStart > _config.QuietHoursEnd
            ? (now >= _config.QuietHoursStart || now <= _config.QuietHoursEnd)
            : (now >= _config.QuietHoursStart && now <= _config.QuietHoursEnd);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _workerCts?.Dispose();
        _gate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _workerCts?.Cancel();
        _workerCts?.Dispose();
        _gate.Dispose();
    }
}
