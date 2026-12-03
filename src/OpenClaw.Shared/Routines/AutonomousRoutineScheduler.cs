using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Routines;

public enum RoutineStatus
{
    Active,
    PausedErrors,
    CompletedCeiling,
    Disabled,
    PausedCircuitBreaker = PausedErrors
}

public sealed record AutonomousRoutine
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Prompt { get; init; }
    public string CronExpression { get; init; } = "0 * * * *";
    public string? CheckScriptPath { get; init; }
    public string PolicyTier { get; init; } = "ReadOnlySafe";
    public bool AllowAutoReplayOnWake { get; set; }
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(1);
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public bool IsEnabled { get; set; } = true;
    public RoutineStatus Status { get; set; } = RoutineStatus.Active;

    public int MaxConsecutiveErrors { get; init; } = 3;
    public int MaxIterations { get; init; } = 15;
    public int CurrentConsecutiveErrors { get; set; }
    public int TotalIterations { get; set; }
    public string? PauseReason { get; set; }
}

public sealed record RoutineRunResult
{
    public required string RoutineId { get; init; }
    public required bool Success { get; init; }
    public bool SkippedByCheckScript { get; init; }
    public int? CheckScriptExitCode { get; init; }
    public string? Summary { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset ExecutedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Persistent, SQLite-backed Autonomous Routine Scheduler featuring zero-LLM deterministic
/// check-script pre-gating, sleep/wake catch-up coalescing, and 3-failure circuit breaker safety.
/// </summary>
public sealed class AutonomousRoutineScheduler
{
    private const int CheckScriptTimeoutMs = 10_000;

    private readonly ConcurrentDictionary<string, AutonomousRoutine> _routines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISparkDatabaseService? _databaseService;
    private readonly Func<string, CancellationToken, Task<int>>? _customCheckScriptRunner;

    public AutonomousRoutineScheduler(
        ISparkDatabaseService? databaseService = null,
        Func<string, CancellationToken, Task<int>>? customCheckScriptRunner = null)
    {
        _databaseService = databaseService;
        _customCheckScriptRunner = customCheckScriptRunner;
    }

    public async Task LoadPersistedRoutinesAsync(CancellationToken ct = default)
    {
        if (_databaseService == null) return;
        await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
        using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT routine_id, name, cron_expression, check_script_path, goal_prompt, policy_tier,
                   enabled, consecutive_failures, total_iterations, max_iterations, max_consecutive_errors,
                   allow_auto_replay_on_wake, status, pause_reason, last_run_utc, next_run_utc
            FROM routines;";

        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetString(0);
            var status = Enum.TryParse<RoutineStatus>(reader.GetString(12), out var st) ? st : RoutineStatus.Active;
            DateTimeOffset? lastRun = !reader.IsDBNull(14) && DateTimeOffset.TryParse(reader.GetString(14), out var lr) ? lr : null;
            DateTimeOffset nextRun = DateTimeOffset.TryParse(reader.GetString(15), out var nr) ? nr : DateTimeOffset.UtcNow.AddHours(1);

            var routine = new AutonomousRoutine
            {
                Id = id,
                Title = reader.GetString(1),
                CronExpression = reader.GetString(2),
                CheckScriptPath = reader.IsDBNull(3) ? null : reader.GetString(3),
                Prompt = reader.GetString(4),
                PolicyTier = reader.GetString(5),
                IsEnabled = reader.GetInt32(6) == 1,
                CurrentConsecutiveErrors = reader.GetInt32(7),
                TotalIterations = reader.GetInt32(8),
                MaxIterations = reader.GetInt32(9),
                MaxConsecutiveErrors = reader.GetInt32(10),
                AllowAutoReplayOnWake = reader.GetInt32(11) == 1,
                Status = status,
                PauseReason = reader.IsDBNull(13) ? null : reader.GetString(13),
                LastRunAt = lastRun,
                NextRunAt = nextRun
            };

            _routines[id] = routine;
        }
    }

    public void RegisterRoutine(AutonomousRoutine routine)
    {
        ArgumentNullException.ThrowIfNull(routine);
        routine.NextRunAt ??= DateTimeOffset.UtcNow.Add(routine.Interval);
        _routines[routine.Id] = routine;
        PersistRoutineSync(routine);
    }

    public async Task SaveRoutineAsync(AutonomousRoutine routine, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        routine.NextRunAt ??= DateTimeOffset.UtcNow.Add(routine.Interval);
        _routines[routine.Id] = routine;
        await PersistRoutineAsync(routine, ct).ConfigureAwait(false);
    }

    public bool RemoveRoutine(string routineId)
    {
        var removed = _routines.TryRemove(routineId, out _);
        if (_databaseService != null)
        {
            try
            {
                _databaseService.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
                using var conn = _databaseService.OpenConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM routines WHERE routine_id = $id;";
                cmd.Parameters.AddWithValue("$id", routineId);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
        return removed;
    }

    public AutonomousRoutine? GetRoutine(string routineId) =>
        _routines.TryGetValue(routineId, out var r) ? r : null;

    public IReadOnlyList<AutonomousRoutine> GetAllRoutines() => _routines.Values.ToList();

    /// <summary>
    /// Returns due routines while coalescing missed intervals after system sleep/restart so
    /// zero catch-up storm occurs (at most 1 immediate firing per overdue routine, and mutating
    /// routines without AllowAutoReplayOnWake skip stale ticks unless explicitly cleared).
    /// </summary>
    public IReadOnlyList<AutonomousRoutine> GetDueRoutines(DateTimeOffset now)
    {
        var due = new List<AutonomousRoutine>();
        foreach (var r in _routines.Values)
        {
            if (!r.IsEnabled || r.Status != RoutineStatus.Active || r.NextRunAt == null || r.NextRunAt > now)
                continue;

            var missedSpan = now - r.NextRunAt.Value;
            bool wasMissedAcrossSleep = r.Interval > TimeSpan.Zero && missedSpan > r.Interval;

            // Advance next schedule beyond `now` immediately to coalesce any missed cron intervals
            if (r.Interval > TimeSpan.Zero)
            {
                long intervalsPassed = Math.Max(1, (long)(missedSpan.Ticks / r.Interval.Ticks) + 1);
                r.NextRunAt = r.NextRunAt.Value.AddTicks(r.Interval.Ticks * intervalsPassed);
            }

            if (wasMissedAcrossSleep && !r.AllowAutoReplayOnWake &&
                !r.PolicyTier.Equals("ReadOnlySafe", StringComparison.OrdinalIgnoreCase))
            {
                PersistRoutineSync(r);
                continue;
            }

            due.Add(r);
            PersistRoutineSync(r);
        }

        return due;
    }

    /// <summary>
    /// Deterministic pre-check gate: runs optional script path cleanly before waking the LLM.
    /// Exit code 0 -> wake LLM; non-zero -> skip LLM cleanly.
    /// </summary>
    public async Task<(bool ShouldWakeLlm, int ExitCode)> EvaluateCheckScriptGateAsync(
        AutonomousRoutine routine,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routine);
        if (string.IsNullOrWhiteSpace(routine.CheckScriptPath))
            return (true, 0);

        if (_customCheckScriptRunner != null)
        {
            var code = await _customCheckScriptRunner(routine.CheckScriptPath, ct).ConfigureAwait(false);
            return (code == 0, code);
        }

        if (!File.Exists(routine.CheckScriptPath))
            return (false, -1);

        var safety = WindowsSafetyFloor.Evaluate(routine.CheckScriptPath);
        if (!safety.IsAllowed)
            return (false, -2);

        var ext = Path.GetExtension(routine.CheckScriptPath).ToLowerInvariant();
        string exe, args;
        if (ext == ".ps1")
        {
            exe = "powershell";
            args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{routine.CheckScriptPath}\"";
        }
        else if (ext == ".py")
        {
            exe = "python";
            args = $"\"{routine.CheckScriptPath}\"";
        }
        else
        {
            exe = "cmd.exe";
            args = $"/c \"{routine.CheckScriptPath}\"";
        }

        using var job = new WindowsJobObject();
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(routine.CheckScriptPath) ?? Environment.CurrentDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!proc.Start()) return (false, -1);
            job.AssignProcess(proc);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CheckScriptTimeoutMs);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (proc.ExitCode == 0, proc.ExitCode);
        }
        catch
        {
            return (false, -1);
        }
    }

    public void RecordExecutionOutcome(string routineId, bool success, string? message = null)
    {
        if (!_routines.TryGetValue(routineId, out var routine))
            return;

        var now = DateTimeOffset.UtcNow;
        routine.LastRunAt = now;
        routine.TotalIterations++;

        if (success)
        {
            routine.CurrentConsecutiveErrors = 0;
        }
        else
        {
            routine.CurrentConsecutiveErrors++;
        }

        if (routine.CurrentConsecutiveErrors >= routine.MaxConsecutiveErrors)
        {
            routine.IsEnabled = false;
            routine.Status = RoutineStatus.PausedErrors;
            routine.PauseReason = $"Circuit breaker tripped after {routine.CurrentConsecutiveErrors} consecutive failures: {message ?? "execution error"}";
            PersistRoutineSync(routine);
            return;
        }

        if (routine.TotalIterations >= routine.MaxIterations)
        {
            routine.IsEnabled = false;
            routine.Status = RoutineStatus.CompletedCeiling;
            routine.PauseReason = $"Reached unattended execution ceiling of {routine.MaxIterations} iterations.";
            PersistRoutineSync(routine);
            return;
        }

        routine.NextRunAt = now.Add(routine.Interval);
        PersistRoutineSync(routine);
    }

    private void PersistRoutineSync(AutonomousRoutine r)
    {
        if (_databaseService == null) return;
        try { PersistRoutineAsync(r, CancellationToken.None).GetAwaiter().GetResult(); } catch { }
    }

    private async Task PersistRoutineAsync(AutonomousRoutine r, CancellationToken ct)
    {
        if (_databaseService == null) return;
        await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
        using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO routines (
                routine_id, name, cron_expression, check_script_path, goal_prompt, policy_tier,
                enabled, consecutive_failures, total_iterations, max_iterations, max_consecutive_errors,
                allow_auto_replay_on_wake, status, pause_reason, last_run_utc, next_run_utc
            )
            VALUES (
                $id, $name, $cron, $script, $prompt, $tier,
                $enabled, $fails, $iters, $maxIters, $maxErrs,
                $replay, $status, $reason, $lastRun, $nextRun
            )
            ON CONFLICT(routine_id) DO UPDATE SET
                name = excluded.name,
                cron_expression = excluded.cron_expression,
                check_script_path = excluded.check_script_path,
                goal_prompt = excluded.goal_prompt,
                policy_tier = excluded.policy_tier,
                enabled = excluded.enabled,
                consecutive_failures = excluded.consecutive_failures,
                total_iterations = excluded.total_iterations,
                max_iterations = excluded.max_iterations,
                max_consecutive_errors = excluded.max_consecutive_errors,
                allow_auto_replay_on_wake = excluded.allow_auto_replay_on_wake,
                status = excluded.status,
                pause_reason = excluded.pause_reason,
                last_run_utc = excluded.last_run_utc,
                next_run_utc = excluded.next_run_utc;";
        cmd.Parameters.AddWithValue("$id", r.Id);
        cmd.Parameters.AddWithValue("$name", r.Title);
        cmd.Parameters.AddWithValue("$cron", r.CronExpression);
        cmd.Parameters.AddWithValue("$script", (object?)r.CheckScriptPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$prompt", r.Prompt);
        cmd.Parameters.AddWithValue("$tier", r.PolicyTier);
        cmd.Parameters.AddWithValue("$enabled", r.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$fails", r.CurrentConsecutiveErrors);
        cmd.Parameters.AddWithValue("$iters", r.TotalIterations);
        cmd.Parameters.AddWithValue("$maxIters", r.MaxIterations);
        cmd.Parameters.AddWithValue("$maxErrs", r.MaxConsecutiveErrors);
        cmd.Parameters.AddWithValue("$replay", r.AllowAutoReplayOnWake ? 1 : 0);
        cmd.Parameters.AddWithValue("$status", r.Status.ToString());
        cmd.Parameters.AddWithValue("$reason", (object?)r.PauseReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lastRun", (object?)r.LastRunAt?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$nextRun", (r.NextRunAt ?? DateTimeOffset.UtcNow).ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
