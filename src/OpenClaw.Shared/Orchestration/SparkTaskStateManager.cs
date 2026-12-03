using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;

namespace OpenClaw.Shared.Orchestration;

/// <summary>
/// Thread-safe, atomic-write + SQLite-checkpointed storage manager for SPARK autonomous DAG tasks.
/// Supports durable step checkpoints (with SHA-256 delta hashing), owner-token turn fencing
/// (`uq_turn_one_running`), idempotent external effects, and safe crash recovery.
/// </summary>
public sealed class SparkTaskStateManager : ITaskStateManager
{
    public const int DeltaSnapshotIntervalSteps = 100;

    private readonly string _baseStorageDir;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public SparkTaskStateManager(
        string? customStorageDir = null,
        ISparkDatabaseService? databaseService = null)
    {
        _baseStorageDir = customStorageDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Spark", "AutonomousTasks");
        _databaseService = databaseService;
        Directory.CreateDirectory(_baseStorageDir);
    }

    private string GetUserDirectory(string userId)
    {
        var clean = Regex.Replace(userId, @"[^a-zA-Z0-9_\-]", "_");
        var dir = Path.Combine(_baseStorageDir, clean);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string GetTaskFilePath(string userId, string taskId) =>
        Path.Combine(GetUserDirectory(userId), $"{taskId}.json");

    public async Task<SparkTask> CreateTaskAsync(
        string instruction,
        string? title = null,
        SparkTaskPriority priority = SparkTaskPriority.Normal,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);

        var detectedLang = DetectLanguage(instruction);
        var autoTitle = title ?? GenerateTitle(instruction);

        var task = new SparkTask
        {
            TaskId = Guid.NewGuid().ToString("N"),
            UserId = userId,
            Title = autoTitle,
            UserInstruction = instruction.Trim(),
            DetectedLanguage = detectedLang,
            Priority = priority,
            Status = SparkTaskState.Received,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        await SaveTaskInternalAsync(task, ct).ConfigureAwait(false);
        return task;
    }

    public async Task<SparkTask?> GetTaskAsync(string taskId, string userId = "default", CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_databaseService != null)
            {
                var dbTask = await LoadTaskFromSqliteAsync(taskId, userId, ct).ConfigureAwait(false);
                if (dbTask != null) return dbTask;
            }

            var path = GetTaskFilePath(userId, taskId);
            if (!File.Exists(path)) return null;

            var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize<SparkTask>(json, JsonOpts);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SparkTask>> GetAllTasksAsync(string userId = "default", CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var results = new Dictionary<string, SparkTask>(StringComparer.OrdinalIgnoreCase);

            if (_databaseService != null)
            {
                var dbTasks = await LoadAllTasksFromSqliteAsync(userId, ct).ConfigureAwait(false);
                foreach (var t in dbTasks)
                    results[t.TaskId] = t;
            }

            var dir = GetUserDirectory(userId);
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
                    var item = JsonSerializer.Deserialize<SparkTask>(json, JsonOpts);
                    if (item != null && !results.ContainsKey(item.TaskId))
                        results[item.TaskId] = item;
                }
                catch { }
            }

            return results.Values.OrderByDescending(t => t.CreatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkTask> UpdateTaskStateAsync(
        string taskId,
        SparkTaskState newState,
        string? statusReason = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var task = await ReadTaskUnlockedAsync(taskId, userId, ct).ConfigureAwait(false)
                       ?? throw new KeyNotFoundException($"Task '{taskId}' was not found for user '{userId}'.");

            ValidateStateTransition(task.Status, newState);

            task.Status = newState;
            task.UpdatedAt = DateTimeOffset.UtcNow;

            if (newState == SparkTaskState.Executing && task.StartedAt == null)
            {
                task.StartedAt = DateTimeOffset.UtcNow;
            }
            else if (newState is SparkTaskState.Completed or SparkTaskState.Failed or SparkTaskState.Cancelled)
            {
                task.CompletedAt = DateTimeOffset.UtcNow;
                if (!string.IsNullOrWhiteSpace(statusReason))
                {
                    if (newState == SparkTaskState.Completed)
                        task.FinalSummary = statusReason;
                    else
                        task.ErrorMessage = statusReason;
                }
            }
            else if (!string.IsNullOrWhiteSpace(statusReason) &&
                     newState is SparkTaskState.InterruptedRequiresReview or SparkTaskState.RequiresUserIntervention)
            {
                task.ErrorMessage = statusReason;
            }

            await PersistTaskUnlockedAsync(task, ct).ConfigureAwait(false);
            return task;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkTask> SaveTaskAsync(SparkTask task, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        await SaveTaskInternalAsync(task, ct).ConfigureAwait(false);
        return task;
    }

    public async Task<SparkTask> UpdateTaskStepAsync(
        string taskId,
        SparkTaskStep step,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var task = await ReadTaskUnlockedAsync(taskId, userId, ct).ConfigureAwait(false)
                       ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

            if (step.Status == SparkStepState.Completed && string.IsNullOrEmpty(step.CheckpointHash))
            {
                step.CheckpointHash = ComputeCheckpointHash(step);
            }

            var existingIndex = task.Steps.FindIndex(s => s.StepId == step.StepId || s.Index == step.Index);
            if (existingIndex >= 0)
                task.Steps[existingIndex] = step;
            else
                task.Steps.Add(step);

            task.UpdatedAt = DateTimeOffset.UtcNow;
            await PersistStepCheckpointSqliteAsync(task.TaskId, step, ct).ConfigureAwait(false);

            // Delta snapshot cadence or significant boundary persistence
            bool shouldSnapshotFullTask = task.Steps.Count < DeltaSnapshotIntervalSteps ||
                                          (step.Index + 1) % DeltaSnapshotIntervalSteps == 0 ||
                                          step.Status is SparkStepState.Completed or SparkStepState.Failed or SparkStepState.WaitingForApproval or SparkStepState.InterruptedRequiresReview;
            if (shouldSnapshotFullTask)
            {
                await PersistTaskUnlockedAsync(task, ct).ConfigureAwait(false);
            }

            return task;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkTask> ModifyTaskInstructionAsync(
        string taskId,
        string newInstruction,
        string reason = "User edit",
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newInstruction);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var task = await ReadTaskUnlockedAsync(taskId, userId, ct).ConfigureAwait(false)
                       ?? throw new KeyNotFoundException($"Task '{taskId}' was not found.");

            task.ModificationHistory.Add(new SparkTaskModificationRecord
            {
                PreviousInstruction = task.UserInstruction,
                NewInstruction = newInstruction.Trim(),
                Reason = reason,
                Timestamp = DateTimeOffset.UtcNow
            });

            task.UserInstruction = newInstruction.Trim();
            task.DetectedLanguage = DetectLanguage(task.UserInstruction);
            task.UpdatedAt = DateTimeOffset.UtcNow;

            if (task.Status is SparkTaskState.Executing
                            or SparkTaskState.Ready
                            or SparkTaskState.WaitingForApproval
                            or SparkTaskState.PausedAwaitingApproval
                            or SparkTaskState.Received
                            or SparkTaskState.Interpreting)
            {
                task.Status = SparkTaskState.Planning;
            }

            await PersistTaskUnlockedAsync(task, ct).ConfigureAwait(false);
            return task;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> RecoverInterruptedTasksAsync(string userId = "default", CancellationToken ct = default)
    {
        var all = await GetAllTasksAsync(userId, ct).ConfigureAwait(false);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var recoveredCount = 0;
            foreach (var task in all)
            {
                if (task.Status is SparkTaskState.Executing
                                or SparkTaskState.Planning
                                or SparkTaskState.Interpreting
                                or SparkTaskState.Reviewing
                                or SparkTaskState.Verifying)
                {
                    bool hadMutatingInFlight = false;
                    foreach (var step in task.Steps)
                    {
                        if (step.Status == SparkStepState.Executing)
                        {
                            if (step.IsMutating)
                            {
                                step.Status = SparkStepState.InterruptedRequiresReview;
                                step.ErrorInfo = "Interrupted mid-execution while performing a mutating operation; requires review before replay.";
                                hadMutatingInFlight = true;
                            }
                            else
                            {
                                step.Status = SparkStepState.Ready;
                            }
                            await PersistStepCheckpointSqliteAsync(task.TaskId, step, ct).ConfigureAwait(false);
                        }
                        else if (step.Status == SparkStepState.InterruptedRequiresReview)
                        {
                            hadMutatingInFlight = true;
                        }
                    }

                    task.Status = hadMutatingInFlight
                        ? SparkTaskState.InterruptedRequiresReview
                        : SparkTaskState.RequiresUserIntervention;
                    task.ErrorMessage = hadMutatingInFlight
                        ? "Task was interrupted mid-execution on a mutating step and requires human review before replay."
                        : "Task was interrupted by unexpected application restart or shutdown.";
                    task.UpdatedAt = DateTimeOffset.UtcNow;

                    await PersistTaskUnlockedAsync(task, ct).ConfigureAwait(false);
                    recoveredCount++;
                }
            }

            return recoveredCount;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteTaskAsync(string taskId, string userId = "default", CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool deleted = false;
            var path = GetTaskFilePath(userId, taskId);
            if (File.Exists(path))
            {
                File.Delete(path);
                deleted = true;
            }

            if (_databaseService != null)
            {
                try
                {
                    await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
                    using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "DELETE FROM work_tasks WHERE task_id = $id;";
                    cmd.Parameters.AddWithValue("$id", taskId);
                    if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0)
                        deleted = true;
                }
                catch { }
            }

            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> AcquireTurnLockAsync(string taskId, string turnId, string ownerToken, string enginePhase = "preparing", CancellationToken ct = default)
    {
        if (_databaseService == null) return true;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO work_task_turns (turn_id, task_id, owner_token, engine_phase, status, updated_at)
                VALUES ($turnId, $taskId, $owner, $phase, 'Executing', $ts);";
            cmd.Parameters.AddWithValue("$turnId", turnId);
            cmd.Parameters.AddWithValue("$taskId", taskId);
            cmd.Parameters.AddWithValue("$owner", ownerToken);
            cmd.Parameters.AddWithValue("$phase", enginePhase);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return false; // uq_turn_one_running conflict
        }
        catch
        {
            return true;
        }
    }

    public async Task UpdateTurnPhaseAndReleaseAsync(string turnId, string ownerToken, string enginePhase, string finalStatus, CancellationToken ct = default)
    {
        if (_databaseService == null) return;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE work_task_turns
                SET engine_phase = $phase, status = $status, updated_at = $ts
                WHERE turn_id = $turnId AND owner_token = $owner;";
            cmd.Parameters.AddWithValue("$turnId", turnId);
            cmd.Parameters.AddWithValue("$owner", ownerToken);
            cmd.Parameters.AddWithValue("$phase", enginePhase);
            cmd.Parameters.AddWithValue("$status", finalStatus);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task UpsertExternalEffectAsync(ExternalEffectRecord effect, CancellationToken ct = default)
    {
        if (_databaseService == null) return;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            var now = DateTimeOffset.UtcNow.ToString("O");
            cmd.CommandText = @"
                INSERT INTO external_effects (effect_key, task_id, step_id, state, payload_json, result_json, created_at, updated_at)
                VALUES ($key, $taskId, $stepId, $state, $payload, $result, $now, $now)
                ON CONFLICT(effect_key) DO UPDATE SET
                    state = excluded.state,
                    result_json = COALESCE(excluded.result_json, external_effects.result_json),
                    updated_at = excluded.updated_at;";
            cmd.Parameters.AddWithValue("$key", effect.EffectKey);
            cmd.Parameters.AddWithValue("$taskId", effect.TaskId);
            cmd.Parameters.AddWithValue("$stepId", effect.StepId);
            cmd.Parameters.AddWithValue("$state", effect.State.ToString());
            cmd.Parameters.AddWithValue("$payload", (object?)effect.PayloadJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$result", (object?)effect.ResultJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<ExternalEffectRecord?> GetExternalEffectAsync(string effectKey, CancellationToken ct = default)
    {
        if (_databaseService == null) return null;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT effect_key, task_id, step_id, state, payload_json, result_json FROM external_effects WHERE effect_key = $key LIMIT 1;";
            cmd.Parameters.AddWithValue("$key", effectKey);
            using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
            var state = Enum.TryParse<ExternalEffectState>(reader.GetString(3), out var st) ? st : ExternalEffectState.Uncertain;
            return new ExternalEffectRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                state,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
        }
        catch
        {
            return null;
        }
    }

    private async Task<SparkTask?> ReadTaskUnlockedAsync(string taskId, string userId, CancellationToken ct)
    {
        if (_databaseService != null)
        {
            var dbTask = await LoadTaskFromSqliteAsync(taskId, userId, ct).ConfigureAwait(false);
            if (dbTask != null) return dbTask;
        }

        var path = GetTaskFilePath(userId, taskId);
        if (!File.Exists(path)) return null;

        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<SparkTask>(json, JsonOpts);
    }

    private async Task SaveTaskInternalAsync(SparkTask task, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            task.UpdatedAt = DateTimeOffset.UtcNow;
            await PersistTaskUnlockedAsync(task, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task PersistTaskUnlockedAsync(SparkTask task, CancellationToken ct)
    {
        var path = GetTaskFilePath(task.UserId, task.TaskId);
        await AtomicWriteAsync(path, task, ct).ConfigureAwait(false);

        if (_databaseService != null)
        {
            try
            {
                await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
                using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO work_tasks (task_id, user_id, status, engine_phase, task_json, updated_at)
                    VALUES ($id, $userId, $status, 'sent', $json, $ts)
                    ON CONFLICT(task_id) DO UPDATE SET
                        status = excluded.status,
                        task_json = excluded.task_json,
                        updated_at = excluded.updated_at;";
                cmd.Parameters.AddWithValue("$id", task.TaskId);
                cmd.Parameters.AddWithValue("$userId", task.UserId);
                cmd.Parameters.AddWithValue("$status", task.Status.ToString());
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(task, JsonOpts));
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                foreach (var s in task.Steps)
                {
                    await PersistStepCheckpointSqliteAsync(task.TaskId, s, ct, conn).ConfigureAwait(false);
                }
            }
            catch { }
        }
    }

    private async Task PersistStepCheckpointSqliteAsync(
        string taskId,
        SparkTaskStep step,
        CancellationToken ct,
        SqliteConnection? existingConn = null)
    {
        if (_databaseService == null) return;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            var ownConn = existingConn == null;
            var conn = existingConn ?? await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO work_step_checkpoints
                        (task_id, step_id, step_index, status, is_mutating, checkpoint_hash, depends_on_json, artifact_ids_json, step_json, updated_at)
                    VALUES
                        ($taskId, $stepId, $idx, $status, $mut, $hash, $deps, $arts, $json, $ts)
                    ON CONFLICT(task_id, step_id) DO UPDATE SET
                        status = excluded.status,
                        is_mutating = excluded.is_mutating,
                        checkpoint_hash = excluded.checkpoint_hash,
                        depends_on_json = excluded.depends_on_json,
                        artifact_ids_json = excluded.artifact_ids_json,
                        step_json = excluded.step_json,
                        updated_at = excluded.updated_at;";
                cmd.Parameters.AddWithValue("$taskId", taskId);
                cmd.Parameters.AddWithValue("$stepId", step.StepId);
                cmd.Parameters.AddWithValue("$idx", step.Index);
                cmd.Parameters.AddWithValue("$status", step.Status.ToString());
                cmd.Parameters.AddWithValue("$mut", step.IsMutating ? 1 : 0);
                cmd.Parameters.AddWithValue("$hash", (object?)step.CheckpointHash ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$deps", JsonSerializer.Serialize(step.DependsOnStepIds));
                cmd.Parameters.AddWithValue("$arts", JsonSerializer.Serialize(step.ArtifactIds));
                cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(step, JsonOpts));
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                if (ownConn) conn.Dispose();
            }
        }
        catch { }
    }

    private async Task<SparkTask?> LoadTaskFromSqliteAsync(string taskId, string userId, CancellationToken ct)
    {
        if (_databaseService == null) return null;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT task_json FROM work_tasks WHERE task_id = $id AND user_id = $userId LIMIT 1;";
            cmd.Parameters.AddWithValue("$id", taskId);
            cmd.Parameters.AddWithValue("$userId", userId);
            var json = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (string.IsNullOrEmpty(json)) return null;

            var task = JsonSerializer.Deserialize<SparkTask>(json, JsonOpts);
            if (task != null)
                await OverlayStepCheckpointsAsync(conn, task, ct).ConfigureAwait(false);
            return task;
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<SparkTask>> LoadAllTasksFromSqliteAsync(string userId, CancellationToken ct)
    {
        var list = new List<SparkTask>();
        if (_databaseService == null) return list;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT task_json FROM work_tasks WHERE user_id = $userId;";
            cmd.Parameters.AddWithValue("$userId", userId);
            using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    var t = JsonSerializer.Deserialize<SparkTask>(reader.GetString(0), JsonOpts);
                    if (t != null) list.Add(t);
                }
                catch { }
            }

            foreach (var t in list)
                await OverlayStepCheckpointsAsync(conn, t, ct).ConfigureAwait(false);
        }
        catch { }
        return list;
    }

    private static async Task OverlayStepCheckpointsAsync(SqliteConnection conn, SparkTask task, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT step_json FROM work_step_checkpoints WHERE task_id = $id ORDER BY step_index ASC;";
        cmd.Parameters.AddWithValue("$id", task.TaskId);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var map = new Dictionary<string, SparkTaskStep>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            try
            {
                var step = JsonSerializer.Deserialize<SparkTaskStep>(reader.GetString(0), JsonOpts);
                if (step != null) map[step.StepId] = step;
            }
            catch { }
        }
        if (map.Count > 0)
        {
            for (int i = 0; i < task.Steps.Count; i++)
            {
                if (map.TryGetValue(task.Steps[i].StepId, out var ckpt))
                    task.Steps[i] = ckpt;
            }
        }
    }

    private static string ComputeCheckpointHash(SparkTaskStep step)
    {
        var raw = $"{step.StepId}|{step.ToolName}|{step.Status}|{step.OutputResult}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes);
    }

    private static async Task AtomicWriteAsync(string targetPath, SparkTask task, CancellationToken ct)
    {
        var tempPath = targetPath + ".tmp";
        var json = JsonSerializer.Serialize(task, JsonOpts);
        await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static void ValidateStateTransition(SparkTaskState from, SparkTaskState to)
    {
        if (from == to) return;

        if (from is SparkTaskState.Completed or SparkTaskState.Failed or SparkTaskState.Cancelled)
        {
            throw new InvalidOperationException($"Cannot transition task from terminal state '{from}' to '{to}'.");
        }

        if (to is SparkTaskState.Cancelled or SparkTaskState.Failed or SparkTaskState.RequiresUserIntervention or SparkTaskState.InterruptedRequiresReview)
            return;

        var isValid = from switch
        {
            SparkTaskState.Received => to is SparkTaskState.Interpreting or SparkTaskState.Planning,
            SparkTaskState.Interpreting => to is SparkTaskState.Planning,
            SparkTaskState.Planning => to is SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval or SparkTaskState.Ready or SparkTaskState.WaitingForExternalInput,
            SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval => to is SparkTaskState.Ready or SparkTaskState.Planning or SparkTaskState.Paused or SparkTaskState.Executing,
            SparkTaskState.Ready => to is SparkTaskState.Executing or SparkTaskState.Paused or SparkTaskState.Planning or SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval,
            SparkTaskState.Executing => to is SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval or SparkTaskState.WaitingForExternalInput or SparkTaskState.Paused or SparkTaskState.Reviewing or SparkTaskState.Verifying or SparkTaskState.Completed,
            SparkTaskState.WaitingForExternalInput => to is SparkTaskState.Executing or SparkTaskState.Planning or SparkTaskState.Paused,
            SparkTaskState.Paused => to is SparkTaskState.Executing or SparkTaskState.Ready or SparkTaskState.Planning,
            SparkTaskState.Reviewing => to is SparkTaskState.Verifying or SparkTaskState.Completed or SparkTaskState.Executing,
            SparkTaskState.Verifying => to is SparkTaskState.Completed or SparkTaskState.Reviewing or SparkTaskState.Executing,
            SparkTaskState.RequiresUserIntervention or SparkTaskState.InterruptedRequiresReview => to is SparkTaskState.Planning or SparkTaskState.Ready or SparkTaskState.Executing,
            _ => false
        };

        if (!isValid)
        {
            throw new InvalidOperationException($"Invalid state transition from '{from}' to '{to}'.");
        }
    }

    private static string DetectLanguage(string text)
    {
        var hasMalayalam = Regex.IsMatch(text, @"[\u0D00-\u0D7F]");
        var hasLatin = Regex.IsMatch(text, @"[a-zA-Z]");
        if (hasMalayalam && hasLatin) return "Mixed";
        if (hasMalayalam) return "Malayalam";
        return "English";
    }

    private static string GenerateTitle(string instruction)
    {
        var trimmed = instruction.Trim().Replace("\r", " ").Replace("\n", " ");
        return trimmed.Length <= 40 ? trimmed : trimmed.Substring(0, 37) + "...";
    }
}
