using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;

namespace OpenClaw.Shared.Memory;

/// <summary>
/// Unified thread-safe persistent memory store for the SPARK autonomous agent.
/// Supports multi-tier memory partitioning, versioned records, BM25-style relevance retrieval,
/// automatic conflict detection, user isolation, and atomic file persistence.
/// </summary>
public sealed class SparkMemoryStore : ISparkMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex TokenizerRegex = new(@"\w+", RegexOptions.Compiled);
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "in", "on", "at", "to", "for", "of", "with", "by", "from",
        "and", "or", "is", "are", "was", "were", "be", "been", "being", "have", "has",
        "had", "do", "does", "did", "i", "you", "he", "she", "it", "we", "they", "my",
        "your", "his", "her", "its", "our", "their", "this", "that", "these", "those"
    };

    private readonly string _baseStoragePath;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly TopicMemoryStore? _topicStore;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new(StringComparer.OrdinalIgnoreCase);

    public SparkMemoryStore(
        string? baseStoragePath = null,
        ISparkDatabaseService? databaseService = null,
        TopicMemoryStore? topicStore = null)
    {
        _databaseService = databaseService;
        _topicStore = topicStore;
        if (!string.IsNullOrWhiteSpace(baseStoragePath))
        {
            _baseStoragePath = baseStoragePath;
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            _baseStoragePath = Path.Combine(appData, "Spark", "Memory");
        }

        Directory.CreateDirectory(_baseStoragePath);
    }

    private SemaphoreSlim GetUserGate(string userId) =>
        _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));

    private string GetUserDirectory(string userId)
    {
        var cleanUserId = string.IsNullOrWhiteSpace(userId) ? "default" : userId.Trim();
        var safeName = string.Join("_", cleanUserId.Split(Path.GetInvalidFileNameChars()));
        var dir = Path.Combine(_baseStoragePath, safeName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string GetRecordsFilePath(string userId) =>
        Path.Combine(GetUserDirectory(userId), "records.json");

    private string GetProfileFilePath(string userId) =>
        Path.Combine(GetUserDirectory(userId), "profile.json");

    private string GetProjectsFilePath(string userId) =>
        Path.Combine(GetUserDirectory(userId), "projects.json");

    #region Internal File I/O with Atomic Write

    private async Task<List<MemoryRecord>> LoadRecordsInternalAsync(string userId, CancellationToken ct)
    {
        var file = GetRecordsFilePath(userId);
        if (!File.Exists(file)) return new List<MemoryRecord>();

        try
        {
            await using var stream = File.OpenRead(file);
            var records = await JsonSerializer.DeserializeAsync<List<MemoryRecord>>(stream, JsonOptions, ct).ConfigureAwait(false);
            return records ?? new List<MemoryRecord>();
        }
        catch (Exception)
        {
            // Attempt to restore from backup if present
            var backupFile = file + ".bak";
            if (File.Exists(backupFile))
            {
                try
                {
                    await using var stream = File.OpenRead(backupFile);
                    var records = await JsonSerializer.DeserializeAsync<List<MemoryRecord>>(stream, JsonOptions, ct).ConfigureAwait(false);
                    if (records != null) return records;
                }
                catch { /* ignore */ }
            }
            return new List<MemoryRecord>();
        }
    }

    private async Task SaveRecordsInternalAsync(string userId, List<MemoryRecord> records, CancellationToken ct)
    {
        var file = GetRecordsFilePath(userId);
        var tempFile = file + ".tmp";
        var backupFile = file + ".bak";

        var json = JsonSerializer.Serialize(records, JsonOptions);
        await File.WriteAllTextAsync(tempFile, json, ct).ConfigureAwait(false);

        if (File.Exists(file))
        {
            File.Copy(file, backupFile, overwrite: true);
        }

        File.Move(tempFile, file, overwrite: true);
    }

    private async Task<UserProfile> LoadProfileInternalAsync(string userId, CancellationToken ct)
    {
        var file = GetProfileFilePath(userId);
        if (!File.Exists(file)) return new UserProfile { UserId = userId };

        try
        {
            await using var stream = File.OpenRead(file);
            var profile = await JsonSerializer.DeserializeAsync<UserProfile>(stream, JsonOptions, ct).ConfigureAwait(false);
            return profile ?? new UserProfile { UserId = userId };
        }
        catch
        {
            return new UserProfile { UserId = userId };
        }
    }

    private async Task SaveProfileInternalAsync(string userId, UserProfile profile, CancellationToken ct)
    {
        var file = GetProfileFilePath(userId);
        var tempFile = file + ".tmp";
        var json = JsonSerializer.Serialize(profile, JsonOptions);
        await File.WriteAllTextAsync(tempFile, json, ct).ConfigureAwait(false);
        File.Move(tempFile, file, overwrite: true);
    }

    private async Task<Dictionary<string, ProjectMemory>> LoadProjectsInternalAsync(string userId, CancellationToken ct)
    {
        var file = GetProjectsFilePath(userId);
        if (!File.Exists(file)) return new Dictionary<string, ProjectMemory>(StringComparer.OrdinalIgnoreCase);

        try
        {
            await using var stream = File.OpenRead(file);
            var list = await JsonSerializer.DeserializeAsync<List<ProjectMemory>>(stream, JsonOptions, ct).ConfigureAwait(false);
            var dict = new Dictionary<string, ProjectMemory>(StringComparer.OrdinalIgnoreCase);
            if (list != null)
            {
                foreach (var p in list) dict[p.ProjectId] = p;
            }
            return dict;
        }
        catch
        {
            return new Dictionary<string, ProjectMemory>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveProjectsInternalAsync(string userId, Dictionary<string, ProjectMemory> projects, CancellationToken ct)
    {
        var file = GetProjectsFilePath(userId);
        var tempFile = file + ".tmp";
        var json = JsonSerializer.Serialize(projects.Values.ToList(), JsonOptions);
        await File.WriteAllTextAsync(tempFile, json, ct).ConfigureAwait(false);
        File.Move(tempFile, file, overwrite: true);
    }

    #endregion

    #region ISparkMemoryStore Implementation

    public async Task<MemoryRecord> RememberAsync(MemoryRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.Content))
            throw new ArgumentException("Memory content cannot be empty.", nameof(record));

        // Scrub PII before storing
        var sanitizedContent = PIISanitizer.Sanitize(record.Content);
        record = record with { Content = sanitizedContent };

        var userId = string.IsNullOrWhiteSpace(record.UserId) ? "default" : record.UserId.Trim();
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);

            // Check if record with same ID exists
            var existingIndex = records.FindIndex(r => string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                var existing = records[existingIndex];
                var updated = existing.WithUpdate(sanitizedContent, "Updated via RememberAsync", "User");
                records[existingIndex] = updated;
                await SaveRecordsInternalAsync(userId, records, ct).ConfigureAwait(false);
                await UpsertDatabaseRecordAsync(updated, ct).ConfigureAwait(false);
                await SyncToTopicStoreAsync(updated, ct).ConfigureAwait(false);
                return updated;
            }

            // Conflict detection & deduplication within same category and project
            var normalizedNewContent = NormalizeForComparison(sanitizedContent);
            var candidate = records.FirstOrDefault(r =>
                !r.IsArchived &&
                r.Scope == record.Scope &&
                r.Category == record.Category &&
                string.Equals(r.ProjectId, record.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                CalculateJaccardSimilarity(normalizedNewContent, NormalizeForComparison(r.Content)) > 0.70);

            if (candidate != null)
            {
                // Supersede / Update the existing memory rather than creating an ambiguous clone
                var updated = candidate.WithUpdate(
                    sanitizedContent,
                    $"Superseded by newer observation: {record.Provenance ?? "conversation"}",
                    "System");

                var candidateIdx = records.FindIndex(r => r.Id == candidate.Id);
                records[candidateIdx] = updated;
                await SaveRecordsInternalAsync(userId, records, ct).ConfigureAwait(false);
                await UpsertDatabaseRecordAsync(updated, ct).ConfigureAwait(false);
                await SyncToTopicStoreAsync(updated, ct).ConfigureAwait(false);
                return updated;
            }

            // Generate clean ID if none or default supplied
            var finalRecord = record with
            {
                Id = string.IsNullOrWhiteSpace(record.Id) ? $"mem_{Guid.NewGuid():N}"[..16] : record.Id,
                UserId = userId,
                Content = sanitizedContent,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            records.Add(finalRecord);
            await SaveRecordsInternalAsync(userId, records, ct).ConfigureAwait(false);
            await UpsertDatabaseRecordAsync(finalRecord, ct).ConfigureAwait(false);
            await SyncToTopicStoreAsync(finalRecord, ct).ConfigureAwait(false);
            return finalRecord;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> ForgetAsync(string id, string userId = "default", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            var countBefore = records.Count;
            records.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

            if (records.Count < countBefore)
            {
                await SaveRecordsInternalAsync(userId, records, ct).ConfigureAwait(false);
                await DeleteDatabaseRecordAsync(id, userId, ct).ConfigureAwait(false);
                return true;
            }
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MemoryRecord?> GetAsync(string id, string userId = "default", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            return records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<MemoryRecord> UpdateAsync(string id, string newContent, string reason, string userId = "default", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(newContent);

        var sanitized = PIISanitizer.Sanitize(newContent);

        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            var index = records.FindIndex(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new KeyNotFoundException($"Memory record '{id}' not found for user '{userId}'.");
            }

            var existing = records[index];
            var updated = existing.WithUpdate(sanitized, reason, "User");
            records[index] = updated;
            await SaveRecordsInternalAsync(userId, records, ct).ConfigureAwait(false);
            await UpsertDatabaseRecordAsync(updated, ct).ConfigureAwait(false);
            await SyncToTopicStoreAsync(updated, ct).ConfigureAwait(false);
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryRevision>> GetHistoryAsync(string id, string userId = "default", CancellationToken ct = default)
    {
        var record = await GetAsync(id, userId, ct).ConfigureAwait(false);
        return record?.Revisions ?? Array.Empty<MemoryRevision>();
    }

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string query,
        MemoryFilter? filter = null,
        int limit = 10,
        string userId = "default",
        CancellationToken ct = default)
    {
        if (limit <= 0) limit = 10;

        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            // 1. If database is available, try SQLite FTS5 + SIMD Vector Hybrid Search
            if (_databaseService != null)
            {
                try
                {
                    var dbResults = await SearchDatabaseAsync(query, filter, limit, userId, ct).ConfigureAwait(false);
                    if (dbResults != null && dbResults.Count > 0)
                    {
                        return dbResults;
                    }
                }
                catch (Exception)
                {
                    // Degrade gracefully to in-memory JSON search
                }
            }

            // 2. In-Memory JSON search fallback
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            var filtered = ApplyFilter(records, filter);

            if (string.IsNullOrWhiteSpace(query))
            {
                return filtered
                    .OrderByDescending(r => r.IsPinned)
                    .ThenByDescending(r => r.UpdatedAt)
                    .Take(limit)
                    .Select(r => new MemorySearchResult(r, 1.0, Array.Empty<string>()))
                    .ToList();
            }

            var queryTokens = ExtractTokens(query);
            if (queryTokens.Count == 0 && filter?.SearchMode != SearchMode.VectorOnly)
            {
                return filtered.Take(limit).Select(r => new MemorySearchResult(r, 1.0, Array.Empty<string>())).ToList();
            }

            var results = new List<MemorySearchResult>();
            foreach (var record in filtered)
            {
                var recordTokens = ExtractTokens(record.Content);
                var matched = queryTokens.Intersect(recordTokens, StringComparer.OrdinalIgnoreCase).ToList();

                double score = 0.0;
                if (queryTokens.Count > 0 && matched.Count > 0)
                {
                    score += (double)matched.Count / queryTokens.Count;
                }

                if (record.Content.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    score += 0.5;
                }

                if (record.IsPinned)
                {
                    score += 0.3;
                }

                // Recency boost (within last 7 days)
                var daysOld = (DateTimeOffset.UtcNow - record.UpdatedAt).TotalDays;
                if (daysOld <= 7)
                {
                    score += Math.Max(0.0, 0.2 * (1.0 - daysOld / 7.0));
                }

                // Vector similarity boost if requested
                if (filter?.SearchMode != SearchMode.LexicalOnly && filter?.QueryEmbedding != null && record.Embedding != null)
                {
                    var vecSim = ComputeCosineSimilarity(filter.QueryEmbedding, record.Embedding);
                    if (vecSim > 0.0)
                    {
                        score += vecSim * 1.5;
                    }
                }

                if (score > 0.0 || (filter?.SearchMode == SearchMode.VectorOnly && score > 0))
                {
                    results.Add(new MemorySearchResult(record, Math.Round(score, 4), matched));
                }
            }

            return results
                .OrderByDescending(r => r.RelevanceScore)
                .ThenByDescending(r => r.Record.UpdatedAt)
                .Take(limit)
                .ToList();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<MemoryRecord>> GetRelevantMemoriesAsync(
        string currentMessage,
        string? activeProjectId = null,
        int limit = 8,
        string userId = "default",
        CancellationToken ct = default)
    {
        if (limit <= 0) limit = 8;

        var searchResults = await SearchAsync(
            currentMessage,
            new MemoryFilter
            {
                IncludeArchived = false,
                ProjectId = activeProjectId
            },
            limit: limit,
            userId: userId,
            ct: ct).ConfigureAwait(false);

        return searchResults.Select(r => r.Record).ToList();
    }

    public async Task<IReadOnlyList<MemoryRecord>> GetAllAsync(
        string userId = "default",
        MemoryFilter? filter = null,
        CancellationToken ct = default)
    {
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            return ApplyFilter(records, filter);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<UserProfile> GetUserProfileAsync(string userId = "default", CancellationToken ct = default)
    {
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            return await LoadProfileInternalAsync(userId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveUserProfileAsync(UserProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var userId = string.IsNullOrWhiteSpace(profile.UserId) ? "default" : profile.UserId.Trim();
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var updated = profile with { LastUpdatedAt = DateTimeOffset.UtcNow };
            await SaveProfileInternalAsync(userId, updated, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ProjectMemory?> GetProjectMemoryAsync(string projectId, string userId = "default", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return null;

        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var projects = await LoadProjectsInternalAsync(userId, ct).ConfigureAwait(false);
            return projects.TryGetValue(projectId, out var project) ? project : null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveProjectMemoryAsync(ProjectMemory project, string userId = "default", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var projects = await LoadProjectsInternalAsync(userId, ct).ConfigureAwait(false);
            projects[project.ProjectId] = project with { LastUpdatedAt = DateTimeOffset.UtcNow };
            await SaveProjectsInternalAsync(userId, projects, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string> ExportBackupJsonAsync(string userId = "default", CancellationToken ct = default)
    {
        var gate = GetUserGate(userId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var records = await LoadRecordsInternalAsync(userId, ct).ConfigureAwait(false);
            var profile = await LoadProfileInternalAsync(userId, ct).ConfigureAwait(false);
            var projects = await LoadProjectsInternalAsync(userId, ct).ConfigureAwait(false);

            var backup = new MemoryBackupPackage
            {
                UserId = userId,
                ExportedAt = DateTimeOffset.UtcNow,
                Profile = profile,
                Projects = projects.Values.ToList(),
                Records = records
            };

            return JsonSerializer.Serialize(backup, JsonOptions);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<int> RestoreBackupJsonAsync(string json, bool overwrite = false, string userId = "default", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        var backup = JsonSerializer.Deserialize<MemoryBackupPackage>(json, JsonOptions)
            ?? throw new ArgumentException("Invalid backup package JSON.", nameof(json));

        var targetUserId = string.IsNullOrWhiteSpace(userId) ? (backup.UserId ?? "default") : userId;
        var gate = GetUserGate(targetUserId);
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var existingRecords = overwrite
                ? new List<MemoryRecord>()
                : await LoadRecordsInternalAsync(targetUserId, ct).ConfigureAwait(false);

            int restoredCount = 0;
            foreach (var rec in backup.Records)
            {
                var idx = existingRecords.FindIndex(r => r.Id == rec.Id);
                if (idx >= 0)
                {
                    if (overwrite)
                    {
                        existingRecords[idx] = rec;
                        restoredCount++;
                    }
                }
                else
                {
                    existingRecords.Add(rec with { UserId = targetUserId });
                    restoredCount++;
                }
            }

            await SaveRecordsInternalAsync(targetUserId, existingRecords, ct).ConfigureAwait(false);

            if (backup.Profile != null)
            {
                await SaveProfileInternalAsync(targetUserId, backup.Profile with { UserId = targetUserId }, ct).ConfigureAwait(false);
            }

            if (backup.Projects.Count > 0)
            {
                var existingProjects = overwrite
                    ? new Dictionary<string, ProjectMemory>(StringComparer.OrdinalIgnoreCase)
                    : await LoadProjectsInternalAsync(targetUserId, ct).ConfigureAwait(false);

                foreach (var p in backup.Projects)
                {
                    existingProjects[p.ProjectId] = p;
                }
                await SaveProjectsInternalAsync(targetUserId, existingProjects, ct).ConfigureAwait(false);
            }

            return restoredCount;
        }
        finally
        {
            gate.Release();
        }
    }

    #endregion

    #region Helper Methods

    private async Task UpsertDatabaseRecordAsync(MemoryRecord record, CancellationToken ct)
    {
        if (_databaseService == null) return;
        try
        {
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO memory_records (id, user_id, scope, category, content, md5_hash, trust_level, entity_tags_json, embedding, created_at, updated_at)
                VALUES (@id, @user_id, @scope, @category, @content, @md5_hash, @trust_level, @entity_tags_json, @embedding, @created_at, @updated_at)
                ON CONFLICT(id) DO UPDATE SET
                    content = excluded.content,
                    category = excluded.category,
                    md5_hash = excluded.md5_hash,
                    trust_level = excluded.trust_level,
                    entity_tags_json = excluded.entity_tags_json,
                    embedding = excluded.embedding,
                    updated_at = excluded.updated_at;

                DELETE FROM memory_fts WHERE record_id = @id;
                INSERT INTO memory_fts (record_id, content, scope) VALUES (@id, @content, @scope);
            ";
            var md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(record.Content))).ToLowerInvariant();

            cmd.Parameters.AddWithValue("@id", record.Id);
            cmd.Parameters.AddWithValue("@user_id", record.UserId);
            cmd.Parameters.AddWithValue("@scope", record.Scope.ToString());
            cmd.Parameters.AddWithValue("@category", (object?)record.Category.ToString() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@content", record.Content);
            cmd.Parameters.AddWithValue("@md5_hash", md5);
            cmd.Parameters.AddWithValue("@trust_level", record.TrustLevel.ToString());
            cmd.Parameters.AddWithValue("@entity_tags_json", JsonSerializer.Serialize(record.Tags, JsonOptions));

            byte[]? embBytes = null;
            if (record.Embedding is { Length: > 0 })
            {
                embBytes = new byte[record.Embedding.Length * sizeof(float)];
                Buffer.BlockCopy(record.Embedding, 0, embBytes, 0, embBytes.Length);
            }
            cmd.Parameters.AddWithValue("@embedding", (object?)embBytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@created_at", record.CreatedAt.ToString("o"));
            cmd.Parameters.AddWithValue("@updated_at", record.UpdatedAt.ToString("o"));

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Degrade gracefully
        }
    }

    private async Task DeleteDatabaseRecordAsync(string id, string userId, CancellationToken ct)
    {
        if (_databaseService == null) return;
        try
        {
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM memory_records WHERE id = @id AND user_id = @userId; DELETE FROM memory_fts WHERE record_id = @id;";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@userId", userId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Degrade gracefully
        }
    }

    private async Task SyncToTopicStoreAsync(MemoryRecord record, CancellationToken ct)
    {
        if (_topicStore == null) return;
        try
        {
            var topic = record.Scope switch
            {
                MemoryScope.UserProfile => "root",
                MemoryScope.Project => string.IsNullOrWhiteSpace(record.ProjectId) ? "projects" : record.ProjectId,
                _ => record.Category.ToString().ToLowerInvariant()
            };
            await _topicStore.AppendSectionAsync(topic, $"Memory [{record.Id}] ({record.Category})", record.Content, "System", ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Degrade gracefully
        }
    }

    private async Task<IReadOnlyList<MemorySearchResult>?> SearchDatabaseAsync(
        string query,
        MemoryFilter? filter,
        int limit,
        string userId,
        CancellationToken ct)
    {
        if (_databaseService == null) return null;

        var tokens = ExtractTokens(query);
        var ftsQuery = tokens.Count > 0
            ? string.Join(" OR ", tokens.Select(t => $"\"{t}\"*"))
            : string.Empty;

        using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Fetch FTS matches
        var ftsItems = new List<(string Id, double Bm25Score)>();
        if (!string.IsNullOrWhiteSpace(ftsQuery) && filter?.SearchMode != SearchMode.VectorOnly)
        {
            using var cmd = conn.CreateCommand();
            var sql = @"
                SELECT f.record_id, bm25(memory_fts) as rank
                FROM memory_fts f
                JOIN memory_records m ON f.record_id = m.id
                WHERE memory_fts MATCH @fts AND m.user_id = @userId";

            if (filter?.Scope != null)
            {
                sql += " AND m.scope = @scope";
                cmd.Parameters.AddWithValue("@scope", filter.Scope.Value.ToString());
            }

            sql += " ORDER BY rank LIMIT 100;";
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@fts", ftsQuery);
            cmd.Parameters.AddWithValue("@userId", userId);

            try
            {
                using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetString(0);
                    var rank = reader.IsDBNull(1) ? 0.0 : reader.GetDouble(1);
                    ftsItems.Add((id, rank));
                }
            }
            catch (SqliteException)
            {
                // Ignore syntax issues in FTS match
            }
        }

        // Fetch full memory records
        var candidateIds = ftsItems.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loadedRecords = new List<MemoryRecord>();

        using (var fetchCmd = conn.CreateCommand())
        {
            var fetchSql = @"
                SELECT id, user_id, scope, category, content, md5_hash, trust_level, entity_tags_json, embedding, created_at, updated_at
                FROM memory_records
                WHERE user_id = @userId";

            if (filter?.Scope != null)
            {
                fetchSql += " AND scope = @scope";
                fetchCmd.Parameters.AddWithValue("@scope", filter.Scope.Value.ToString());
            }

            if (filter?.SearchMode != SearchMode.VectorOnly && candidateIds.Count > 0)
            {
                var idParams = candidateIds.Select((id, i) => $"@id{i}").ToList();
                fetchSql += $" AND id IN ({string.Join(",", idParams)})";
                int idx = 0;
                foreach (var id in candidateIds)
                {
                    fetchCmd.Parameters.AddWithValue($"@id{idx++}", id);
                }
            }

            fetchCmd.CommandText = fetchSql;
            fetchCmd.Parameters.AddWithValue("@userId", userId);

            using var reader = await fetchCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var uId = reader.GetString(1);
                var scopeStr = reader.GetString(2);
                var catStr = reader.IsDBNull(3) ? null : reader.GetString(3);
                var content = reader.GetString(4);
                var trustStr = reader.GetString(6);
                var tagsJson = reader.IsDBNull(7) ? "[]" : reader.GetString(7);
                var tags = JsonSerializer.Deserialize<List<string>>(tagsJson, JsonOptions) ?? [];

                float[]? embedding = null;
                if (!reader.IsDBNull(8))
                {
                    var blob = (byte[])reader[8];
                    if (blob.Length > 0 && blob.Length % sizeof(float) == 0)
                    {
                        embedding = new float[blob.Length / sizeof(float)];
                        Buffer.BlockCopy(blob, 0, embedding, 0, blob.Length);
                    }
                }

                var created = DateTimeOffset.Parse(reader.GetString(9));
                var updated = DateTimeOffset.Parse(reader.GetString(10));

                var parsedScope = Enum.TryParse<MemoryScope>(scopeStr, out var s) ? s : MemoryScope.Semantic;
                var parsedCat = Enum.TryParse<MemoryCategory>(catStr, out var c) ? c : MemoryCategory.GeneralFact;
                var parsedTrust = Enum.TryParse<MemoryTrustLevel>(trustStr, out var tr) ? tr : MemoryTrustLevel.AgentSynthesized;

                // TrustFloor filtering
                if (filter?.TrustLevel != null && parsedTrust > filter.TrustLevel.Value)
                {
                    continue;
                }

                var rec = new MemoryRecord
                {
                    Id = id,
                    UserId = uId,
                    Scope = parsedScope,
                    Category = parsedCat,
                    Content = content,
                    TrustLevel = parsedTrust,
                    Tags = tags,
                    Embedding = embedding,
                    CreatedAt = created,
                    UpdatedAt = updated
                };

                loadedRecords.Add(StripIdentityKeysIfUntrusted(rec));
            }
        }

        if (loadedRecords.Count == 0) return null;

        var ftsRanks = ftsItems.Select((item, idx) => (item.Id, Rank: idx + 1)).ToDictionary(x => x.Id, x => x.Rank);
        var vectorScores = new List<(string Id, double Cosine)>();
        if (filter?.SearchMode != SearchMode.LexicalOnly && filter?.QueryEmbedding != null)
        {
            foreach (var rec in loadedRecords)
            {
                if (rec.Embedding != null && rec.Embedding.Length == filter.QueryEmbedding.Length)
                {
                    var sim = ComputeCosineSimilarity(filter.QueryEmbedding, rec.Embedding);
                    vectorScores.Add((rec.Id, sim));
                }
            }
        }
        var vectorRanks = vectorScores.OrderByDescending(x => x.Cosine)
                                      .Select((item, idx) => (item.Id, Rank: idx + 1, item.Cosine))
                                      .ToDictionary(x => x.Id, x => x);

        var results = new List<MemorySearchResult>();
        foreach (var record in loadedRecords)
        {
            double rrfScore = 0.0;
            if (ftsRanks.TryGetValue(record.Id, out int bmRank))
            {
                rrfScore += 1.0 / (60.0 + bmRank);
            }
            if (vectorRanks.TryGetValue(record.Id, out var vecInfo))
            {
                rrfScore += 1.0 / (60.0 + vecInfo.Rank) + (vecInfo.Cosine * 0.05);
            }
            if (rrfScore == 0.0 && filter?.SearchMode == SearchMode.VectorOnly && vectorRanks.TryGetValue(record.Id, out var vOnly))
            {
                rrfScore = vOnly.Cosine;
            }

            if (record.IsPinned) rrfScore += 0.3;
            if (filter?.RequiredTags != null && filter.RequiredTags.Any(t => record.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)))
            {
                rrfScore += 0.2;
            }

            var recordTokens = ExtractTokens(record.Content);
            var matched = tokens.Intersect(recordTokens, StringComparer.OrdinalIgnoreCase).ToList();

            results.Add(new MemorySearchResult(record, Math.Round(rrfScore, 4), matched));
        }

        return results.OrderByDescending(r => r.RelevanceScore)
                      .ThenByDescending(r => r.Record.UpdatedAt)
                      .Take(limit)
                      .ToList();
    }

    public static double ComputeCosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0.0;
        double dot = 0.0;
        double magA = 0.0;
        double magB = 0.0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            magA += a[i] * a[i];
            magB += b[i] * b[i];
        }
        double denom = Math.Sqrt(magA) * Math.Sqrt(magB);
        return denom == 0.0 ? 0.0 : dot / denom;
    }

    private static MemoryRecord StripIdentityKeysIfUntrusted(MemoryRecord record)
    {
        if (record.TrustLevel != MemoryTrustLevel.UntrustedExternal) return record;
        return record with
        {
            Tags = record.Tags.Where(t => !t.StartsWith("identity:", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("user:", StringComparison.OrdinalIgnoreCase)).ToList()
        };
    }

    private static List<MemoryRecord> ApplyFilter(List<MemoryRecord> records, MemoryFilter? filter)
    {
        if (filter == null)
            return records.Where(r => !r.IsArchived).Select(StripIdentityKeysIfUntrusted).ToList();

        var query = records.AsEnumerable();

        if (!filter.IncludeArchived)
            query = query.Where(r => !r.IsArchived);

        if (filter.Scope.HasValue)
            query = query.Where(r => r.Scope == filter.Scope.Value);

        if (filter.Category.HasValue)
            query = query.Where(r => r.Category == filter.Category.Value);

        if (filter.TrustLevel.HasValue)
            query = query.Where(r => r.TrustLevel <= filter.TrustLevel.Value);

        if (!string.IsNullOrWhiteSpace(filter.ProjectId))
            query = query.Where(r => string.Equals(r.ProjectId, filter.ProjectId, StringComparison.OrdinalIgnoreCase));

        if (filter.RequiredTags is { Count: > 0 })
            query = query.Where(r => filter.RequiredTags.All(t => r.Tags.Contains(t, StringComparer.OrdinalIgnoreCase)));

        if (filter.CreatedAfter.HasValue)
            query = query.Where(r => r.CreatedAt >= filter.CreatedAfter.Value);

        if (filter.CreatedBefore.HasValue)
            query = query.Where(r => r.CreatedAt <= filter.CreatedBefore.Value);

        if (filter.MinConfidence > 0)
            query = query.Where(r => r.Confidence >= filter.MinConfidence);

        return query.Select(StripIdentityKeysIfUntrusted).ToList();
    }

    private static HashSet<string> ExtractTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return tokens;

        var matches = TokenizerRegex.Matches(text);
        foreach (Match match in matches)
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length >= 2 && !StopWords.Contains(word))
            {
                tokens.Add(word);
            }
        }
        return tokens;
    }

    private static string NormalizeForComparison(string text) =>
        string.Join(" ", ExtractTokens(text).OrderBy(t => t));

    private static double CalculateJaccardSimilarity(string normA, string normB)
    {
        var setA = new HashSet<string>(normA.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var setB = new HashSet<string>(normB.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        if (setA.Count == 0 || setB.Count == 0) return 0.0;

        int intersection = setA.Intersect(setB).Count();
        int union = setA.Union(setB).Count();

        return union == 0 ? 0.0 : (double)intersection / union;
    }

    #endregion
}
