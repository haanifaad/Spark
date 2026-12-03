using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Divisions;

namespace OpenClaw.Shared.Security.Audit;

/// <summary>
/// Correlated cross-mode execution record persisted for observability, cancellation, and audit replay.
/// </summary>
public sealed record ExecutionLineageRecord
{
    public required string RunId { get; init; }
    public string? ParentRunId { get; init; }
    public required string RootSessionId { get; init; }
    public int Depth { get; init; }
    public SparkDivision SourceMode { get; init; }
    public SparkDivision TargetMode { get; init; }
    public required string Intent { get; init; }
    public string Status { get; init; } = "Queued";
    public IReadOnlyList<string> EffectivePermissions { get; init; } = Array.Empty<string>();
    public string? Summary { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc { get; init; }
}

/// <summary>
/// Tracks cross-mode delegation lineage in SQLite (<c>execution_lineage</c>) with an in-memory fast lookup cache.
/// </summary>
public sealed class ExecutionLineageTracker
{
    private readonly ISparkDatabaseService? _databaseService;
    private readonly ConcurrentDictionary<string, ExecutionLineageRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    public ExecutionLineageTracker(ISparkDatabaseService? databaseService = null)
    {
        _databaseService = databaseService;
    }

    public async Task RecordDispatchAsync(ExecutionLineageRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        _records[record.RunId] = record;

        if (_databaseService == null)
        {
            return;
        }

        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO execution_lineage
                (run_id, parent_run_id, root_session_id, depth, source_mode, target_mode, intent, status, effective_permissions_json, summary, error_message, created_utc, completed_utc)
            VALUES
                (@run_id, @parent_run_id, @root_session_id, @depth, @source_mode, @target_mode, @intent, @status, @effective_permissions_json, @summary, @error_message, @created_utc, @completed_utc)
            ON CONFLICT(run_id) DO UPDATE SET
                status = excluded.status,
                summary = excluded.summary,
                error_message = excluded.error_message,
                completed_utc = excluded.completed_utc;
        ";
        cmd.Parameters.AddWithValue("@run_id", record.RunId);
        cmd.Parameters.AddWithValue("@parent_run_id", (object?)record.ParentRunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@root_session_id", record.RootSessionId);
        cmd.Parameters.AddWithValue("@depth", record.Depth);
        cmd.Parameters.AddWithValue("@source_mode", record.SourceMode.ToString());
        cmd.Parameters.AddWithValue("@target_mode", record.TargetMode.ToString());
        cmd.Parameters.AddWithValue("@intent", record.Intent);
        cmd.Parameters.AddWithValue("@status", record.Status);
        cmd.Parameters.AddWithValue("@effective_permissions_json", JsonSerializer.Serialize(record.EffectivePermissions));
        cmd.Parameters.AddWithValue("@summary", (object?)record.Summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@error_message", (object?)record.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created_utc", record.CreatedUtc.ToString("o"));
        cmd.Parameters.AddWithValue("@completed_utc", record.CompletedUtc.HasValue ? record.CompletedUtc.Value.ToString("o") : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateOutcomeAsync(
        string runId,
        string status,
        string? summary = null,
        string? errorMessage = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var now = DateTimeOffset.UtcNow;
        var isTerminal = status is "Completed" or "Failed" or "Cancelled";

        if (_records.TryGetValue(runId, out var existing))
        {
            _records[runId] = existing with
            {
                Status = status,
                Summary = summary ?? existing.Summary,
                ErrorMessage = errorMessage ?? existing.ErrorMessage,
                CompletedUtc = isTerminal ? now : existing.CompletedUtc
            };
        }

        if (_databaseService == null)
        {
            return;
        }

        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE execution_lineage
            SET status = @status,
                summary = COALESCE(@summary, summary),
                error_message = COALESCE(@error_message, error_message),
                completed_utc = COALESCE(@completed_utc, completed_utc)
            WHERE run_id = @run_id;
        ";
        cmd.Parameters.AddWithValue("@run_id", runId);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@summary", (object?)summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@error_message", (object?)errorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@completed_utc", isTerminal ? now.ToString("o") : DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<ExecutionLineageRecord?> GetLineageAsync(string runId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(runId)) return null;
        if (_records.TryGetValue(runId, out var cached))
        {
            return cached;
        }

        if (_databaseService == null)
        {
            return null;
        }

        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT run_id, parent_run_id, root_session_id, depth, source_mode, target_mode, intent, status, effective_permissions_json, summary, error_message, created_utc, completed_utc
            FROM execution_lineage
            WHERE run_id = @run_id
            LIMIT 1;
        ";
        cmd.Parameters.AddWithValue("@run_id", runId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var parsed = ReadRecord(reader);
        _records[parsed.RunId] = parsed;
        return parsed;
    }

    public async Task<IReadOnlyList<ExecutionLineageRecord>> GetChildRunsAsync(string parentRunId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(parentRunId)) return Array.Empty<ExecutionLineageRecord>();

        if (_databaseService == null)
        {
            return _records.Values
                .Where(r => string.Equals(r.ParentRunId, parentRunId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.CreatedUtc)
                .ToList();
        }

        var list = new List<ExecutionLineageRecord>();
        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT run_id, parent_run_id, root_session_id, depth, source_mode, target_mode, intent, status, effective_permissions_json, summary, error_message, created_utc, completed_utc
            FROM execution_lineage
            WHERE parent_run_id = @parent_run_id
            ORDER BY created_utc ASC;
        ";
        cmd.Parameters.AddWithValue("@parent_run_id", parentRunId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var rec = ReadRecord(reader);
            _records[rec.RunId] = rec;
            list.Add(rec);
        }

        return list;
    }

    public async Task<IReadOnlyList<ExecutionLineageRecord>> GetSessionTreeAsync(string rootSessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootSessionId)) return Array.Empty<ExecutionLineageRecord>();

        if (_databaseService == null)
        {
            return _records.Values
                .Where(r => string.Equals(r.RootSessionId, rootSessionId, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.Depth)
                .ThenBy(r => r.CreatedUtc)
                .ToList();
        }

        var list = new List<ExecutionLineageRecord>();
        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT run_id, parent_run_id, root_session_id, depth, source_mode, target_mode, intent, status, effective_permissions_json, summary, error_message, created_utc, completed_utc
            FROM execution_lineage
            WHERE root_session_id = @root_session_id
            ORDER BY depth ASC, created_utc ASC;
        ";
        cmd.Parameters.AddWithValue("@root_session_id", rootSessionId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var rec = ReadRecord(reader);
            _records[rec.RunId] = rec;
            list.Add(rec);
        }

        return list;
    }

    private static ExecutionLineageRecord ReadRecord(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var permsJson = reader.GetString(8);
        var perms = JsonSerializer.Deserialize<List<string>>(permsJson) ?? [];
        var sourceMode = Enum.TryParse<SparkDivision>(reader.GetString(4), out var sm) ? sm : SparkDivision.Work;
        var targetMode = Enum.TryParse<SparkDivision>(reader.GetString(5), out var tm) ? tm : SparkDivision.Work;
        var completed = reader.IsDBNull(12) ? (DateTimeOffset?)null : DateTimeOffset.Parse(reader.GetString(12));

        return new ExecutionLineageRecord
        {
            RunId = reader.GetString(0),
            ParentRunId = reader.IsDBNull(1) ? null : reader.GetString(1),
            RootSessionId = reader.GetString(2),
            Depth = reader.GetInt32(3),
            SourceMode = sourceMode,
            TargetMode = targetMode,
            Intent = reader.GetString(6),
            Status = reader.GetString(7),
            EffectivePermissions = perms,
            Summary = reader.IsDBNull(9) ? null : reader.GetString(9),
            ErrorMessage = reader.IsDBNull(10) ? null : reader.GetString(10),
            CreatedUtc = DateTimeOffset.Parse(reader.GetString(11)),
            CompletedUtc = completed
        };
    }
}
