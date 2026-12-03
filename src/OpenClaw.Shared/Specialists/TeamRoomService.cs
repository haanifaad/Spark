using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;

namespace OpenClaw.Shared.Specialists;

public sealed record TeamRoomMessage
{
    public required string MessageId { get; init; }
    public required string RoomId { get; init; }
    public required string AuthorId { get; init; }
    public required string Content { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<string> Mentions { get; init; } = Array.Empty<string>();
    public int ChainDepth { get; init; }
}

public sealed class TeamRoom
{
    public required string RoomId { get; init; }
    public required string Name { get; init; }
    public string Topic { get; set; } = "";
    public HashSet<string> Members { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<TeamRoomMessage> Messages { get; } = new();
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

/// <summary>
/// Persistent multi-agent team collaboration service backed by SQLite (`team_rooms` &amp; `team_room_messages`),
/// enforcing mention parsing and circular delegation depth bounds.
/// </summary>
public sealed class TeamRoomService
{
    public const int MaxDelegationChainDepth = 5;
    private static readonly Regex MentionRegex = new(@"@([a-zA-Z0-9_\-]+)", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, TeamRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISparkDatabaseService? _databaseService;

    public TeamRoomService(ISparkDatabaseService? databaseService = null)
    {
        _databaseService = databaseService;
    }

    public async Task LoadPersistedRoomsAsync(CancellationToken ct = default)
    {
        if (_databaseService == null) return;
        await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
        using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);

        using (var roomCmd = conn.CreateCommand())
        {
            roomCmd.CommandText = "SELECT room_id, name, topic, members_json FROM team_rooms ORDER BY created_at ASC;";
            using var reader = await roomCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var room = new TeamRoom
                {
                    RoomId = reader.GetString(0),
                    Name = reader.GetString(1),
                    Topic = reader.GetString(2)
                };
                try
                {
                    var members = JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? [];
                    foreach (var m in members) room.Members.Add(m);
                }
                catch { }
                _rooms[room.RoomId] = room;
            }
        }

        using (var msgCmd = conn.CreateCommand())
        {
            msgCmd.CommandText = "SELECT message_id, room_id, author_id, content, mentions_json, chain_depth, timestamp_utc FROM team_room_messages ORDER BY timestamp_utc ASC;";
            using var reader = await msgCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var rid = reader.GetString(1);
                if (!_rooms.TryGetValue(rid, out var room)) continue;
                IReadOnlyList<string> mentions = Array.Empty<string>();
                try { mentions = JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? []; } catch { }
                var ts = DateTimeOffset.TryParse(reader.GetString(6), out var parsedTs) ? parsedTs : DateTimeOffset.UtcNow;

                room.Messages.Add(new TeamRoomMessage
                {
                    MessageId = reader.GetString(0),
                    RoomId = rid,
                    AuthorId = reader.GetString(2),
                    Content = reader.GetString(3),
                    Mentions = mentions,
                    ChainDepth = reader.GetInt32(5),
                    Timestamp = ts
                });
            }
        }
    }

    public TeamRoom CreateRoom(string name, string topic, IEnumerable<string> initialMembers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var room = new TeamRoom
        {
            RoomId = $"room_{Guid.NewGuid():N}",
            Name = name.Trim(),
            Topic = topic ?? ""
        };

        if (initialMembers != null)
        {
            foreach (var member in initialMembers)
            {
                if (!string.IsNullOrWhiteSpace(member))
                    room.Members.Add(member.Trim());
            }
        }

        _rooms[room.RoomId] = room;
        PersistRoomSync(room);
        return room;
    }

    public TeamRoom? GetRoom(string roomId) =>
        _rooms.TryGetValue(roomId, out var room) ? room : null;

    public IReadOnlyList<TeamRoom> GetAllRooms() => _rooms.Values.ToList();

    public async Task<TeamRoomMessage> PostMessageAsync(
        string roomId,
        string authorId,
        string content,
        int currentDepth = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorId);
        content ??= "";

        if (!_rooms.TryGetValue(roomId, out var room))
            throw new KeyNotFoundException($"Team room '{roomId}' was not found.");

        if (currentDepth > MaxDelegationChainDepth)
        {
            throw new InvalidOperationException(
                $"Delegation depth limit of {MaxDelegationChainDepth} exceeded. Circular delegation terminated.");
        }

        var mentions = ParseMentions(content);

        TeamRoomMessage msg;
        await room.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            msg = new TeamRoomMessage
            {
                MessageId = $"msg_{Guid.NewGuid():N}",
                RoomId = roomId,
                AuthorId = authorId,
                Content = content,
                Mentions = mentions,
                ChainDepth = currentDepth,
                Timestamp = DateTimeOffset.UtcNow
            };

            room.Messages.Add(msg);
        }
        finally
        {
            room.Lock.Release();
        }

        await PersistMessageAsync(msg, cancellationToken).ConfigureAwait(false);
        return msg;
    }

    private void PersistRoomSync(TeamRoom room)
    {
        if (_databaseService == null) return;
        try
        {
            _databaseService.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
            using var conn = _databaseService.OpenConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO team_rooms (room_id, name, topic, members_json, created_at)
                VALUES ($id, $name, $topic, $members, $ts);";
            cmd.Parameters.AddWithValue("$id", room.RoomId);
            cmd.Parameters.AddWithValue("$name", room.Name);
            cmd.Parameters.AddWithValue("$topic", room.Topic);
            cmd.Parameters.AddWithValue("$members", JsonSerializer.Serialize(room.Members.ToArray()));
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private async Task PersistMessageAsync(TeamRoomMessage msg, CancellationToken ct)
    {
        if (_databaseService == null) return;
        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO team_room_messages (message_id, room_id, author_id, content, mentions_json, chain_depth, timestamp_utc)
                VALUES ($id, $rid, $author, $content, $mentions, $depth, $ts);";
            cmd.Parameters.AddWithValue("$id", msg.MessageId);
            cmd.Parameters.AddWithValue("$rid", msg.RoomId);
            cmd.Parameters.AddWithValue("$author", msg.AuthorId);
            cmd.Parameters.AddWithValue("$content", msg.Content);
            cmd.Parameters.AddWithValue("$mentions", JsonSerializer.Serialize(msg.Mentions));
            cmd.Parameters.AddWithValue("$depth", msg.ChainDepth);
            cmd.Parameters.AddWithValue("$ts", msg.Timestamp.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch { }
    }

    public static IReadOnlyList<string> ParseMentions(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return Array.Empty<string>();

        var matches = MentionRegex.Matches(content);
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in matches)
        {
            if (match.Success && match.Groups.Count > 1)
                list.Add(match.Groups[1].Value);
        }

        return list.ToList();
    }
}
