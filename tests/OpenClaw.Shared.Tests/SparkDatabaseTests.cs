using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkDatabaseTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly SparkDatabaseService _dbService;

    public SparkDatabaseTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"spark_test_{Guid.NewGuid():N}.db");
        _dbService = new SparkDatabaseService(_testDbPath);
    }

    [Fact]
    public async Task InitializeAsync_CreatesDatabaseAndAppliesAll11Migrations()
    {
        await _dbService.InitializeAsync();

        Assert.Equal(11, _dbService.CurrentSchemaVersion);
        Assert.True(File.Exists(_testDbPath));

        using var conn = await _dbService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM _schema_migrations;";
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        Assert.Equal(11, count);
    }

    [Fact]
    public async Task WalModeAndForeignKeys_AreConfiguredProperly()
    {
        await _dbService.InitializeAsync();

        using var conn = await _dbService.OpenConnectionAsync();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode;";
            var mode = (string?)await cmd.ExecuteScalarAsync();
            Assert.Equal("wal", mode?.ToLowerInvariant());
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA foreign_keys;";
            var foreignKeys = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.Equal(1, foreignKeys);
        }
    }

    [Fact]
    public async Task InitializeAsync_IsIdempotent()
    {
        await _dbService.InitializeAsync();
        Assert.Equal(11, _dbService.CurrentSchemaVersion);

        // Re-run on already migrated database
        await _dbService.InitializeAsync();
        Assert.Equal(11, _dbService.CurrentSchemaVersion);

        using var conn = await _dbService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM _schema_migrations;";
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        Assert.Equal(11, count);
    }

    [Fact]
    public async Task Crud_SessionsAndMessages_WithCascadeDelete()
    {
        await _dbService.InitializeAsync();

        var sessionId = Guid.NewGuid().ToString("N");
        var messageId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToString("O");

        using (var conn = await _dbService.OpenConnectionAsync())
        {
            // Insert session
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO sessions (id, title, division, created_at, updated_at)
                    VALUES ($id, $title, $division, $now, $now);
                ";
                cmd.Parameters.AddWithValue("$id", sessionId);
                cmd.Parameters.AddWithValue("$title", "Test Session");
                cmd.Parameters.AddWithValue("$division", "Chat");
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync();
            }

            // Insert message referencing session
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO messages (id, session_id, role, content, created_at)
                    VALUES ($id, $sessionId, $role, $content, $now);
                ";
                cmd.Parameters.AddWithValue("$id", messageId);
                cmd.Parameters.AddWithValue("$sessionId", sessionId);
                cmd.Parameters.AddWithValue("$role", "user");
                cmd.Parameters.AddWithValue("$content", "Hello SPARK");
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync();
            }

            // Verify message exists
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $sessionId;";
                cmd.Parameters.AddWithValue("$sessionId", sessionId);
                var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                Assert.Equal(1, count);
            }

            // Delete session -> cascade delete message
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM sessions WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", sessionId);
                await cmd.ExecuteNonQueryAsync();
            }

            // Verify message was deleted via cascade
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $sessionId;";
                cmd.Parameters.AddWithValue("$sessionId", sessionId);
                var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                Assert.Equal(0, count);
            }
        }
    }

    [Fact]
    public async Task Crud_ToolExecutionsAndSentinelEvents_StoreAndRetrieveProperly()
    {
        await _dbService.InitializeAsync();

        var execId = Guid.NewGuid().ToString("N");
        var eventId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToString("O");

        using var conn = await _dbService.OpenConnectionAsync();

        // 1. Tool execution record
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO tool_executions (id, tool_name, division, arguments_json, result_json, is_error, duration_ms, risk_level, approval_status, created_at)
                VALUES ($id, $tool, $div, $args, $res, 0, 14.5, 'Low', 'Approved', $now);
            ";
            cmd.Parameters.AddWithValue("$id", execId);
            cmd.Parameters.AddWithValue("$tool", "file_read");
            cmd.Parameters.AddWithValue("$div", "Work");
            cmd.Parameters.AddWithValue("$args", "{\"path\":\"sample.txt\"}");
            cmd.Parameters.AddWithValue("$res", "{\"content\":\"ok\"}");
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Sentinel security event
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO sentinel_events (id, tool_name, risk_level, decision, reasoning, source_division, requires_human_approval, created_at)
                VALUES ($id, $tool, 'Low', 'Approved', 'Safe read operation verified', 'Work', 0, $now);
            ";
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.Parameters.AddWithValue("$tool", "file_read");
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        // Verify retrieval
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT tool_name, risk_level FROM tool_executions WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", execId);
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("file_read", reader.GetString(0));
            Assert.Equal("Low", reader.GetString(1));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT decision, reasoning FROM sentinel_events WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", eventId);
            using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("Approved", reader.GetString(0));
            Assert.Contains("Safe read", reader.GetString(1));
        }
    }

    [Fact]
    public async Task Crud_AgentMemory_EnforcesCategoryAndKeyUniqueness()
    {
        await _dbService.InitializeAsync();

        var memId1 = Guid.NewGuid().ToString("N");
        var memId2 = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToString("O");

        using var conn = await _dbService.OpenConnectionAsync();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO agent_memories (id, category, key, content, created_at, updated_at)
                VALUES ($id, 'user_pref', 'preferred_language', 'C#', $now, $now);
            ";
            cmd.Parameters.AddWithValue("$id", memId1);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync();
        }

        // Inserting duplicate category+key should fail on unique constraint
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO agent_memories (id, category, key, content, created_at, updated_at)
                VALUES ($id, 'user_pref', 'preferred_language', 'Rust', $now, $now);
            ";
            cmd.Parameters.AddWithValue("$id", memId2);
            cmd.Parameters.AddWithValue("$now", now);
            await Assert.ThrowsAsync<SqliteException>(async () => await cmd.ExecuteNonQueryAsync());
        }
    }

    public void Dispose()
    {
        _dbService.Dispose();
        try
        {
            if (File.Exists(_testDbPath)) File.Delete(_testDbPath);
            var shm = _testDbPath + "-shm";
            var wal = _testDbPath + "-wal";
            if (File.Exists(shm)) File.Delete(shm);
            if (File.Exists(wal)) File.Delete(wal);
        }
        catch { }
    }
}
