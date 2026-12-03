using System;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;

namespace OpenClaw.Shared.Session;

/// <summary>
/// Persists completed live voice turns cleanly into <c>spark_state.db</c> tables
/// (<c>voice_sessions</c>, <c>voice_turns</c>) AND unified <c>sessions</c> / <c>messages</c>
/// so Live Voice sessions share coherent history with Chat/Voice Mode.
/// </summary>
public sealed class SqliteConversationTurnSyncTarget : ISparkConversationTurnSyncTarget
{
    private readonly ISparkDatabaseService _db;

    public SqliteConversationTurnSyncTarget(ISparkDatabaseService db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task SyncTurnAsync(
        string conversationId,
        string role,
        string text,
        DateTime timestamp,
        bool isInterrupted,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(text))
            return;

        await _db.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var ts = timestamp.ToUniversalTime().ToString("O");

        await using var conn = await _db.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var cmd1 = conn.CreateCommand())
        {
            cmd1.CommandText = """
                INSERT INTO voice_sessions (id, started_at, voice_model, sample_rate, channels)
                VALUES ($id, $started, 'live-realtime', 16000, 1)
                ON CONFLICT(id) DO NOTHING;

                INSERT INTO sessions (id, title, division, created_at, updated_at)
                VALUES ($id, 'Voice Live Session', 'VoiceMode', $started, $started)
                ON CONFLICT(id) DO UPDATE SET updated_at = $started;
                """;
            cmd1.Parameters.AddWithValue("$id", conversationId);
            cmd1.Parameters.AddWithValue("$started", ts);
            await cmd1.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var turnId = Guid.NewGuid().ToString("N");
        var rendered = isInterrupted ? $"{text} [interrupted]" : text;

        await using (var cmd2 = conn.CreateCommand())
        {
            cmd2.CommandText = """
                INSERT INTO voice_turns (id, voice_session_id, speaker, transcript, created_at)
                VALUES ($tid, $cid, $role, $txt, $ts);

                INSERT INTO messages (id, session_id, role, content, created_at)
                VALUES ($tid, $cid, $role, $txt, $ts);
                """;
            cmd2.Parameters.AddWithValue("$tid", turnId);
            cmd2.Parameters.AddWithValue("$cid", conversationId);
            cmd2.Parameters.AddWithValue("$role", role);
            cmd2.Parameters.AddWithValue("$txt", rendered);
            cmd2.Parameters.AddWithValue("$ts", ts);
            await cmd2.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
