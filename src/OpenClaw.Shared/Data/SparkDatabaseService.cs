using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace OpenClaw.Shared.Data;

/// <summary>
/// Production implementation of <see cref="ISparkDatabaseService"/>.
/// Manages SQLite connection lifecycle, WAL mode pragmas, and schema migrations v1-v9.
/// </summary>
public sealed class SparkDatabaseService : ISparkDatabaseService
{
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _migrationLock = new(1, 1);
    private bool _initialized;
    private bool _disposed;

    public string DatabasePath => _databasePath;
    public int CurrentSchemaVersion { get; private set; }

    public SparkDatabaseService(string? customDbPath = null)
    {
        _databasePath = customDbPath ?? ResolveDefaultDatabasePath();
        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 5
        }.ToString();
    }

    public static string ResolveDefaultDatabasePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "Spark", "spark.db");
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            return Path.Combine(appData, "Spark", "spark.db");
        }

        return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "spark.db");
    }

    public SqliteConnection CreateConnection()
    {
        return new SqliteConnection(_connectionString);
    }

    public async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = CreateConnection();
        await connection.OpenAsync(ct);
        await ConfigurePragmasAsync(connection, ct);
        return connection;
    }

    private static async Task ConfigurePragmasAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
        ";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;

        await _migrationLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;

            using var connection = await OpenConnectionAsync(ct);

            // 1. Ensure migrations tracking table exists
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS _schema_migrations (
                        version INTEGER PRIMARY KEY,
                        name TEXT NOT NULL,
                        applied_at TEXT NOT NULL
                    );
                ";
                await cmd.ExecuteNonQueryAsync(ct);
            }

            // 2. Fetch already applied versions
            var appliedVersions = new HashSet<int>();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT version FROM _schema_migrations ORDER BY version ASC;";
                using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    appliedVersions.Add(reader.GetInt32(0));
                }
            }

            // 3. Apply pending migrations v1-v9 in order
            foreach (var migration in GetMigrations())
            {
                if (appliedVersions.Contains(migration.Version))
                {
                    CurrentSchemaVersion = Math.Max(CurrentSchemaVersion, migration.Version);
                    continue;
                }

                using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
                try
                {
                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = migration.Sql;
                        await cmd.ExecuteNonQueryAsync(ct);
                    }

                    using (var cmd = connection.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
                            INSERT INTO _schema_migrations (version, name, applied_at)
                            VALUES ($v, $n, $t);
                        ";
                        cmd.Parameters.AddWithValue("$v", migration.Version);
                        cmd.Parameters.AddWithValue("$n", migration.Name);
                        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
                        await cmd.ExecuteNonQueryAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                    CurrentSchemaVersion = migration.Version;
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                    throw;
                }
            }

            _initialized = true;
        }
        finally
        {
            _migrationLock.Release();
        }
    }

    public async Task<int> ExecuteNonQueryAsync(string sql, CancellationToken ct = default)
    {
        using var connection = await OpenConnectionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<T?> ExecuteScalarAsync<T>(string sql, CancellationToken ct = default)
    {
        using var connection = await OpenConnectionAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result == null || result is DBNull) return default;
        return (T)Convert.ChangeType(result, typeof(T));
    }

    private static IReadOnlyList<(int Version, string Name, string Sql)> GetMigrations() =>
    [
        (1, "v1_sessions_and_messages", @"
            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                division TEXT NOT NULL,
                model_id TEXT,
                system_prompt TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                metadata_json TEXT
            );

            CREATE TABLE IF NOT EXISTS messages (
                id TEXT PRIMARY KEY NOT NULL,
                session_id TEXT NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
                role TEXT NOT NULL,
                content TEXT NOT NULL,
                token_count INTEGER DEFAULT 0,
                created_at TEXT NOT NULL,
                metadata_json TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_messages_session_id ON messages(session_id);
            CREATE INDEX IF NOT EXISTS idx_sessions_division ON sessions(division);
        "),

        (2, "v2_artifacts_and_attachments", @"
            CREATE TABLE IF NOT EXISTS artifacts (
                id TEXT PRIMARY KEY NOT NULL,
                session_id TEXT REFERENCES sessions(id) ON DELETE SET NULL,
                title TEXT NOT NULL,
                kind TEXT NOT NULL,
                file_path TEXT,
                content_text TEXT,
                size_bytes INTEGER DEFAULT 0,
                version INTEGER DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS attachments (
                id TEXT PRIMARY KEY NOT NULL,
                message_id TEXT REFERENCES messages(id) ON DELETE CASCADE,
                file_name TEXT NOT NULL,
                mime_type TEXT NOT NULL,
                byte_size INTEGER NOT NULL,
                local_path TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_artifacts_session_id ON artifacts(session_id);
            CREATE INDEX IF NOT EXISTS idx_attachments_message_id ON attachments(message_id);
        "),

        (3, "v3_tool_executions_and_audit", @"
            CREATE TABLE IF NOT EXISTS tool_executions (
                id TEXT PRIMARY KEY NOT NULL,
                session_id TEXT REFERENCES sessions(id) ON DELETE SET NULL,
                tool_name TEXT NOT NULL,
                division TEXT NOT NULL,
                arguments_json TEXT NOT NULL,
                result_json TEXT,
                is_error INTEGER NOT NULL DEFAULT 0,
                duration_ms REAL NOT NULL,
                risk_level TEXT NOT NULL,
                approval_status TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS audit_logs (
                id TEXT PRIMARY KEY NOT NULL,
                event_type TEXT NOT NULL,
                actor TEXT NOT NULL,
                target_resource TEXT NOT NULL,
                outcome TEXT NOT NULL,
                details_json TEXT,
                timestamp TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_tool_executions_session_id ON tool_executions(session_id);
            CREATE INDEX IF NOT EXISTS idx_audit_logs_timestamp ON audit_logs(timestamp);
        "),

        (4, "v4_agent_memory_and_checkpoints", @"
            CREATE TABLE IF NOT EXISTS agent_memories (
                id TEXT PRIMARY KEY NOT NULL,
                category TEXT NOT NULL,
                key TEXT NOT NULL,
                content TEXT NOT NULL,
                confidence REAL DEFAULT 1.0,
                source TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS agent_checkpoints (
                id TEXT PRIMARY KEY NOT NULL,
                agent_id TEXT NOT NULL,
                session_id TEXT REFERENCES sessions(id) ON DELETE CASCADE,
                step_index INTEGER NOT NULL,
                state_json TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS idx_memories_cat_key ON agent_memories(category, key);
            CREATE INDEX IF NOT EXISTS idx_checkpoints_session ON agent_checkpoints(session_id);
        "),

        (5, "v5_workspaces_and_projects", @"
            CREATE TABLE IF NOT EXISTS workspaces (
                id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                root_path TEXT NOT NULL UNIQUE,
                last_opened_at TEXT NOT NULL,
                settings_json TEXT
            );

            CREATE TABLE IF NOT EXISTS recent_projects (
                id TEXT PRIMARY KEY NOT NULL,
                workspace_id TEXT REFERENCES workspaces(id) ON DELETE CASCADE,
                project_name TEXT NOT NULL,
                project_path TEXT NOT NULL,
                last_accessed_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_recent_projects_workspace ON recent_projects(workspace_id);
        "),

        (6, "v6_coding_sessions_and_diffs", @"
            CREATE TABLE IF NOT EXISTS code_sessions (
                id TEXT PRIMARY KEY NOT NULL,
                workspace_path TEXT NOT NULL,
                current_branch TEXT,
                active_task_id TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS code_tasks (
                id TEXT PRIMARY KEY NOT NULL,
                code_session_id TEXT NOT NULL REFERENCES code_sessions(id) ON DELETE CASCADE,
                description TEXT NOT NULL,
                status TEXT NOT NULL,
                files_affected_json TEXT,
                created_at TEXT NOT NULL,
                completed_at TEXT
            );

            CREATE TABLE IF NOT EXISTS code_diffs (
                id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL REFERENCES code_tasks(id) ON DELETE CASCADE,
                file_path TEXT NOT NULL,
                diff_text TEXT NOT NULL,
                applied INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_code_tasks_session ON code_tasks(code_session_id);
            CREATE INDEX IF NOT EXISTS idx_code_diffs_task ON code_diffs(task_id);
        "),

        (7, "v7_study_notes_and_canvas", @"
            CREATE TABLE IF NOT EXISTS study_notes (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                subject TEXT,
                tags TEXT,
                markdown_content TEXT NOT NULL,
                summary TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS canvas_sketches (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                vector_data_json TEXT NOT NULL,
                thumbnail_base64 TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
        "),

        (8, "v8_voice_sessions_and_audio", @"
            CREATE TABLE IF NOT EXISTS voice_sessions (
                id TEXT PRIMARY KEY NOT NULL,
                started_at TEXT NOT NULL,
                ended_at TEXT,
                voice_model TEXT,
                sample_rate INTEGER DEFAULT 16000,
                channels INTEGER DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS voice_turns (
                id TEXT PRIMARY KEY NOT NULL,
                voice_session_id TEXT NOT NULL REFERENCES voice_sessions(id) ON DELETE CASCADE,
                speaker TEXT NOT NULL,
                transcript TEXT NOT NULL,
                audio_cache_id TEXT,
                duration_seconds REAL DEFAULT 0,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS voice_audio_cache (
                id TEXT PRIMARY KEY NOT NULL,
                cache_path TEXT NOT NULL,
                duration_ms INTEGER NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_voice_turns_session ON voice_turns(voice_session_id);
        "),

        (9, "v9_sentinel_and_quarantine", @"
            CREATE TABLE IF NOT EXISTS sentinel_events (
                id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT,
                tool_name TEXT NOT NULL,
                risk_level TEXT NOT NULL,
                decision TEXT NOT NULL,
                reasoning TEXT NOT NULL,
                source_division TEXT NOT NULL,
                requires_human_approval INTEGER NOT NULL DEFAULT 0,
                operator_decision TEXT,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS quarantine_items (
                id TEXT PRIMARY KEY NOT NULL,
                original_path TEXT NOT NULL,
                quarantine_path TEXT NOT NULL,
                detection_rule TEXT NOT NULL,
                severity TEXT NOT NULL,
                quarantined_at TEXT NOT NULL,
                cleared_at TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_sentinel_events_created ON sentinel_events(created_at);
            CREATE INDEX IF NOT EXISTS idx_quarantine_items_created ON quarantine_items(quarantined_at);
        "),

        (10, "v10_study_knowledge_and_fts", @"
            CREATE TABLE IF NOT EXISTS study_courses (
                id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL,
                title TEXT NOT NULL,
                description TEXT,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS study_documents (
                id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL,
                file_name TEXT NOT NULL,
                file_path TEXT NOT NULL,
                format TEXT NOT NULL,
                title TEXT NOT NULL,
                collection_id TEXT,
                page_count INTEGER DEFAULT 1,
                character_count INTEGER DEFAULT 0,
                sha256_checksum TEXT NOT NULL,
                status TEXT NOT NULL,
                created_at TEXT NOT NULL,
                metadata_json TEXT
            );

            CREATE TABLE IF NOT EXISTS study_chunks (
                id TEXT PRIMARY KEY NOT NULL,
                document_id TEXT NOT NULL REFERENCES study_documents(id) ON DELETE CASCADE,
                user_id TEXT NOT NULL,
                content TEXT NOT NULL,
                section_title TEXT,
                page_number INTEGER DEFAULT 1,
                token_count INTEGER DEFAULT 0,
                embedding BLOB,
                created_at TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS study_chunks_fts USING fts5(
                chunk_id UNINDEXED,
                document_id UNINDEXED,
                content,
                section_title
            );

            CREATE TABLE IF NOT EXISTS memory_records (
                id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL,
                scope TEXT NOT NULL,
                category TEXT,
                content TEXT NOT NULL,
                md5_hash TEXT NOT NULL,
                trust_level TEXT NOT NULL,
                entity_tags_json TEXT,
                embedding BLOB,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS memory_fts USING fts5(
                record_id UNINDEXED,
                content,
                scope UNINDEXED
            );

            CREATE TABLE IF NOT EXISTS study_cards_sm2 (
                id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL,
                front TEXT NOT NULL,
                back TEXT NOT NULL,
                interval_days INTEGER DEFAULT 1,
                repetition_count INTEGER DEFAULT 0,
                ease_factor REAL DEFAULT 2.5,
                next_review_at TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS study_concepts (
                id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                description TEXT NOT NULL,
                domain TEXT,
                related_concept_ids_json TEXT,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_study_chunks_doc ON study_chunks(document_id);
            CREATE INDEX IF NOT EXISTS idx_memory_records_user ON memory_records(user_id);
        "),

        (11, "v11_mcp_servers_and_resources", @"
            CREATE TABLE IF NOT EXISTS mcp_servers (
                server_id TEXT PRIMARY KEY NOT NULL,
                display_name TEXT NOT NULL,
                transport TEXT NOT NULL,
                command_or_url TEXT NOT NULL,
                args_json TEXT NOT NULL DEFAULT '[]',
                working_directory TEXT,
                env_keys_json TEXT NOT NULL DEFAULT '[]',
                trust_tier TEXT NOT NULL DEFAULT 'UntrustedRequireApproval',
                is_enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mcp_resources (
                id TEXT PRIMARY KEY NOT NULL,
                server_id TEXT NOT NULL REFERENCES mcp_servers(server_id) ON DELETE CASCADE,
                uri TEXT NOT NULL,
                name TEXT NOT NULL,
                description TEXT,
                mime_type TEXT,
                created_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_mcp_resources_server ON mcp_resources(server_id);
        "),

        (12, "v12_work_dag_checkpoints_and_team_rooms", @"
            CREATE TABLE IF NOT EXISTS work_tasks (
                task_id TEXT PRIMARY KEY NOT NULL,
                user_id TEXT NOT NULL,
                status TEXT NOT NULL,
                owner_token TEXT,
                engine_phase TEXT NOT NULL DEFAULT 'preparing',
                task_json TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS work_task_turns (
                turn_id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL,
                owner_token TEXT NOT NULL,
                engine_phase TEXT NOT NULL DEFAULT 'preparing',
                status TEXT NOT NULL DEFAULT 'Executing',
                updated_at TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS uq_turn_one_running
                ON work_task_turns(task_id)
                WHERE status = 'Executing';

            CREATE TABLE IF NOT EXISTS work_step_checkpoints (
                task_id TEXT NOT NULL,
                step_id TEXT NOT NULL,
                step_index INTEGER NOT NULL,
                status TEXT NOT NULL,
                is_mutating INTEGER NOT NULL DEFAULT 0,
                checkpoint_hash TEXT,
                depends_on_json TEXT NOT NULL DEFAULT '[]',
                artifact_ids_json TEXT NOT NULL DEFAULT '[]',
                step_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (task_id, step_id)
            );

            CREATE TABLE IF NOT EXISTS external_effects (
                effect_key TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL,
                step_id TEXT NOT NULL,
                state TEXT NOT NULL,
                payload_json TEXT,
                result_json TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS team_rooms (
                room_id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                topic TEXT NOT NULL DEFAULT '',
                members_json TEXT NOT NULL DEFAULT '[]',
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS team_room_messages (
                message_id TEXT PRIMARY KEY NOT NULL,
                room_id TEXT NOT NULL REFERENCES team_rooms(room_id) ON DELETE CASCADE,
                author_id TEXT NOT NULL,
                content TEXT NOT NULL,
                mentions_json TEXT NOT NULL DEFAULT '[]',
                chain_depth INTEGER NOT NULL DEFAULT 0,
                timestamp_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_work_tasks_user_status ON work_tasks(user_id, status);
            CREATE INDEX IF NOT EXISTS idx_team_room_messages_room ON team_room_messages(room_id, timestamp_utc);
        "),

        (13, "v13_background_routines", @"
            CREATE TABLE IF NOT EXISTS routines (
                routine_id TEXT PRIMARY KEY NOT NULL,
                name TEXT NOT NULL,
                cron_expression TEXT NOT NULL DEFAULT '0 * * * *',
                check_script_path TEXT NULL,
                goal_prompt TEXT NOT NULL,
                policy_tier TEXT NOT NULL DEFAULT 'ReadOnlySafe',
                enabled INTEGER NOT NULL DEFAULT 1,
                consecutive_failures INTEGER NOT NULL DEFAULT 0,
                total_iterations INTEGER NOT NULL DEFAULT 0,
                max_iterations INTEGER NOT NULL DEFAULT 15,
                max_consecutive_errors INTEGER NOT NULL DEFAULT 3,
                allow_auto_replay_on_wake INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT 'Active',
                pause_reason TEXT NULL,
                last_run_utc TEXT NULL,
                next_run_utc TEXT NOT NULL
            );
        "),

        (14, "v14_cross_mode_lineage_and_artifacts", @"
            CREATE TABLE IF NOT EXISTS execution_lineage (
                run_id TEXT PRIMARY KEY NOT NULL,
                parent_run_id TEXT NULL,
                root_session_id TEXT NOT NULL,
                depth INTEGER NOT NULL DEFAULT 0,
                source_mode TEXT NOT NULL,
                target_mode TEXT NOT NULL,
                intent TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'Queued',
                effective_permissions_json TEXT NOT NULL DEFAULT '[]',
                summary TEXT NULL,
                error_message TEXT NULL,
                created_utc TEXT NOT NULL,
                completed_utc TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_execution_lineage_parent ON execution_lineage(parent_run_id);
            CREATE INDEX IF NOT EXISTS idx_execution_lineage_session ON execution_lineage(root_session_id);

            CREATE TABLE IF NOT EXISTS artifact_envelopes (
                artifact_id TEXT PRIMARY KEY NOT NULL,
                sha256 TEXT NOT NULL,
                mime_type TEXT NOT NULL,
                size_bytes INTEGER NOT NULL,
                storage_path TEXT NOT NULL,
                producer_mode TEXT NOT NULL,
                producer_run_id TEXT NOT NULL,
                scope_acl_json TEXT NOT NULL DEFAULT '[]',
                expires_utc TEXT NULL,
                created_utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_artifact_envelopes_run ON artifact_envelopes(producer_run_id);
        ")
    ];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _migrationLock.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
