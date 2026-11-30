using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace OpenClaw.Shared.Data;

/// <summary>
/// Master SQLite database service providing transactional, WAL-mode database connections
/// and automated schema migration management for SPARK's six primary modes.
/// </summary>
public interface ISparkDatabaseService : IDisposable
{
    /// <summary>
    /// Absolute filesystem path to the primary spark.db file.
    /// </summary>
    string DatabasePath { get; }

    /// <summary>
    /// Highest schema version successfully applied.
    /// </summary>
    int CurrentSchemaVersion { get; }

    /// <summary>
    /// Initializes the database directory, applies connection pragmas,
    /// and executes pending v1-v9 migrations.
    /// </summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates a new SqliteConnection with WAL mode and foreign keys enabled.
    /// </summary>
    SqliteConnection CreateConnection();

    /// <summary>
    /// Opens and returns a configured SqliteConnection ready for commands.
    /// </summary>
    Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct = default);

    /// <summary>
    /// Executes a non-query SQL command across a temporary connection.
    /// </summary>
    Task<int> ExecuteNonQueryAsync(string sql, CancellationToken ct = default);

    /// <summary>
    /// Executes a scalar SQL query across a temporary connection.
    /// </summary>
    Task<T?> ExecuteScalarAsync<T>(string sql, CancellationToken ct = default);
}
