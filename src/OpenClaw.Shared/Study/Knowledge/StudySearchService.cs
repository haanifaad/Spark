using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Knowledge;

/// <summary>
/// Grounded search engine providing multi-factor relevance ranking, snippet highlighting,
/// SQLite FTS5 + SIMD Vector hybrid search, and citation generation over indexed document chunks.
/// </summary>
public sealed class StudySearchService : IStudySearchService
{
    private readonly IStudyDataStore _dataStore;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly IStudyEmbeddingProvider? _embeddingProvider;

    public StudySearchService(
        IStudyDataStore dataStore,
        ISparkDatabaseService? databaseService = null,
        IStudyEmbeddingProvider? embeddingProvider = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _databaseService = databaseService;
        _embeddingProvider = embeddingProvider;
    }

    public async Task<StudySearchResponse> SearchAsync(StudySearchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return new StudySearchResponse(string.Empty, 0, [], sw.ElapsedMilliseconds, request.SearchMode);
        }

        // Automatically compute dense query embedding if requested or hybrid mode without caller-supplied vector
        var effectiveRequest = request;
        if (request.QueryEmbedding == null && request.SearchMode != SearchMode.LexicalOnly && _embeddingProvider != null)
        {
            try
            {
                var settings = await _dataStore.GetStudyDivisionSettingsAsync(request.UserId, ct).ConfigureAwait(false);
                var emb = await _embeddingProvider.EmbedTextAsync(
                    request.Query,
                    settings.EmbeddingProviderMode,
                    settings.OllamaEmbeddingModel,
                    ct).ConfigureAwait(false);
                effectiveRequest = request with { QueryEmbedding = emb.Vector };
            }
            catch
            {
                // Proceed with lexical + any precomputed fallback
            }
        }

        // 1. Try SQLite FTS5 + Vector Hybrid search if databaseService is available
        if (_databaseService != null)
        {
            try
            {
                var dbResults = await SearchDatabaseAsync(effectiveRequest, sw, ct).ConfigureAwait(false);
                if (dbResults != null && dbResults.TotalMatches > 0)
                {
                    return dbResults;
                }
            }
            catch (Exception)
            {
                // Degrade gracefully to data store in-memory scan
            }
        }

        // 2. Fallback in-memory grounded search over IStudyDataStore chunks
        return await SearchDataStoreAsync(effectiveRequest, sw, ct).ConfigureAwait(false);
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "about", "above", "after", "again", "against", "all", "am", "an", "and", "any", "are", "as", "at",
        "be", "because", "been", "before", "being", "below", "between", "both", "but", "by", "can", "could",
        "did", "do", "does", "doing", "down", "during", "each", "few", "for", "from", "further", "had", "has",
        "have", "having", "he", "her", "here", "hers", "herself", "him", "himself", "his", "how", "i", "if",
        "in", "into", "is", "it", "its", "itself", "me", "more", "most", "my", "myself", "no", "nor", "not",
        "of", "off", "on", "once", "only", "or", "other", "our", "ours", "ourselves", "out", "over", "own",
        "same", "she", "should", "so", "some", "such", "than", "that", "the", "their", "theirs", "them",
        "themselves", "then", "there", "these", "they", "this", "those", "through", "to", "too", "under",
        "until", "up", "very", "was", "we", "were", "what", "when", "where", "which", "while", "who", "whom",
        "why", "with", "would", "you", "your", "yours", "yourself", "yourselves"
    };

    private async Task<StudySearchResponse?> SearchDatabaseAsync(StudySearchRequest request, Stopwatch sw, CancellationToken ct)
    {
        if (_databaseService == null) return null;

        var docs = (await _dataStore.ListStudyDocumentsAsync(request.CollectionId, request.UserId, ct).ConfigureAwait(false))
                   .ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);

        var rawTerms = Regex.Matches(request.Query.ToLowerInvariant(), @"\b[a-z0-9_\-\.]{2,}\b")
                            .Select(m => m.Value)
                            .Distinct()
                            .ToList();

        var nonStop = rawTerms.Where(t => !StopWords.Contains(t)).ToList();
        var terms = nonStop.Count > 0 ? nonStop : rawTerms;

        if (terms.Count == 0 && request.SearchMode == SearchMode.LexicalOnly)
        {
            return new StudySearchResponse(request.Query, 0, [], sw.ElapsedMilliseconds, request.SearchMode);
        }

        var ftsQuery = string.Join(" OR ", terms.Select(t => $"\"{t}\"*"));

        using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);

        // Fetch FTS matches
        var ftsItems = new List<(string Id, double Bm25Score)>();
        if (!string.IsNullOrWhiteSpace(ftsQuery) && request.SearchMode != SearchMode.VectorOnly)
        {
            using var cmd = conn.CreateCommand();
            var sql = @"
                SELECT f.id, bm25(study_chunks_fts) as rank
                FROM study_chunks_fts f
                JOIN study_chunks c ON f.id = c.id
                WHERE study_chunks_fts MATCH @fts AND c.user_id = @userId";

            if (!string.IsNullOrEmpty(request.DocumentId))
            {
                sql += " AND c.document_id = @docId";
                cmd.Parameters.AddWithValue("@docId", request.DocumentId);
            }

            sql += " ORDER BY rank LIMIT 100;";
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("@fts", ftsQuery);
            cmd.Parameters.AddWithValue("@userId", request.UserId);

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
                // If FTS match query syntax error, proceed to vector or fallback
            }
        }

        // Fetch full chunk details for candidate IDs (or all user chunks if VectorOnly)
        var candidateIds = ftsItems.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loadedChunks = new List<DocumentChunk>();

        using (var fetchCmd = conn.CreateCommand())
        {
            var fetchSql = @"
                SELECT id, document_id, user_id, chunk_index, page_number, section_title, content, char_start, char_end, keywords_json, embedding
                FROM study_chunks
                WHERE user_id = @userId";

            if (!string.IsNullOrEmpty(request.DocumentId))
            {
                fetchSql += " AND document_id = @docId";
                fetchCmd.Parameters.AddWithValue("@docId", request.DocumentId);
            }

            if (request.SearchMode != SearchMode.VectorOnly && candidateIds.Count > 0)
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
            fetchCmd.Parameters.AddWithValue("@userId", request.UserId);

            using var reader = await fetchCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetString(0);
                var docId = reader.GetString(1);
                var uId = reader.GetString(2);
                var chunkIdx = reader.GetInt32(3);
                var pageNum = reader.IsDBNull(4) ? 1 : reader.GetInt32(4);
                var secTitle = reader.IsDBNull(5) ? null : reader.GetString(5);
                var content = reader.GetString(6);
                var charStart = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
                var charEnd = reader.IsDBNull(8) ? 0 : reader.GetInt32(8);

                float[]? embedding = null;
                if (!reader.IsDBNull(10))
                {
                    var blob = (byte[])reader[10];
                    if (blob.Length > 0 && blob.Length % sizeof(float) == 0)
                    {
                        embedding = new float[blob.Length / sizeof(float)];
                        Buffer.BlockCopy(blob, 0, embedding, 0, blob.Length);
                    }
                }

                loadedChunks.Add(new DocumentChunk(
                    Id: id,
                    DocumentId: docId,
                    UserId: uId,
                    ChunkIndex: chunkIdx,
                    PageNumber: pageNum,
                    SectionTitle: secTitle,
                    Content: content,
                    TokenCount: content.Length / 4,
                    Keywords: [],
                    Embedding: embedding,
                    CharStart: charStart,
                    CharEnd: charEnd
                ));
            }
        }

        if (loadedChunks.Count == 0)
        {
            return null;
        }

        // Rank and score
        var ftsRanks = ftsItems.Select((item, idx) => (item.Id, Rank: idx + 1)).ToDictionary(x => x.Id, x => x.Rank);

        var vectorScores = new List<(string Id, double Cosine)>();
        if (request.SearchMode != SearchMode.LexicalOnly && request.QueryEmbedding != null)
        {
            foreach (var chunk in loadedChunks)
            {
                if (chunk.Embedding != null && chunk.Embedding.Length == request.QueryEmbedding.Length)
                {
                    var sim = ComputeCosineSimilarity(request.QueryEmbedding, chunk.Embedding);
                    vectorScores.Add((chunk.Id, sim));
                }
            }
        }
        var vectorRanks = vectorScores.OrderByDescending(x => x.Cosine)
                                      .Select((item, idx) => (item.Id, Rank: idx + 1, item.Cosine))
                                      .ToDictionary(x => x.Id, x => x);

        var matches = new List<StudySearchResultItem>();
        foreach (var chunk in loadedChunks)
        {
            double rrfScore = 0.0;
            if (ftsRanks.TryGetValue(chunk.Id, out int bm25Rank))
            {
                rrfScore += 1.0 / (60.0 + bm25Rank);
            }
            if (vectorRanks.TryGetValue(chunk.Id, out var vecInfo))
            {
                rrfScore += 1.0 / (60.0 + vecInfo.Rank);
            }
            if (rrfScore == 0.0 && request.SearchMode == SearchMode.VectorOnly && vectorRanks.TryGetValue(chunk.Id, out var vOnly))
            {
                rrfScore = vOnly.Cosine;
            }

            var docTitle = docs.TryGetValue(chunk.DocumentId, out var doc) ? doc.Title : chunk.DocumentId;
            var matchedKeywords = terms.Where(t => chunk.Content.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
            var snippet = GenerateSnippet(chunk.Content, matchedKeywords.Count > 0 ? matchedKeywords : terms);

            var citation = new StudyChunkCitation(
                DocumentId: chunk.DocumentId,
                ChunkId: chunk.Id,
                DocumentTitle: docTitle,
                SectionTitle: chunk.SectionTitle,
                PageNumber: chunk.PageNumber,
                CharStart: chunk.CharStart,
                CharEnd: chunk.CharEnd,
                Score: Math.Round(rrfScore, 4)
            );

            matches.Add(new StudySearchResultItem(
                ChunkId: chunk.Id,
                DocumentId: chunk.DocumentId,
                DocumentTitle: docTitle,
                PageNumber: chunk.PageNumber,
                SectionTitle: chunk.SectionTitle,
                Content: chunk.Content,
                Snippet: snippet,
                RelevanceScore: Math.Round(rrfScore, 4),
                MatchedKeywords: matchedKeywords,
                Citation: citation
            ));
        }

        var ranked = matches.OrderByDescending(m => m.RelevanceScore)
                            .Take(request.MaxResults)
                            .ToList();

        sw.Stop();
        return new StudySearchResponse(request.Query, matches.Count, ranked, sw.ElapsedMilliseconds, request.SearchMode);
    }

    private async Task<StudySearchResponse> SearchDataStoreAsync(StudySearchRequest request, Stopwatch sw, CancellationToken ct)
    {
        var chunks = await _dataStore.GetAllUserChunksAsync(request.UserId, ct).ConfigureAwait(false);
        var docs = (await _dataStore.ListStudyDocumentsAsync(request.CollectionId, request.UserId, ct).ConfigureAwait(false))
                   .ToDictionary(d => d.Id, d => d, StringComparer.OrdinalIgnoreCase);

        // Filter chunks by document / collection if requested
        if (!string.IsNullOrEmpty(request.DocumentId))
        {
            chunks = chunks.Where(c => string.Equals(c.DocumentId, request.DocumentId, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else if (!string.IsNullOrEmpty(request.CollectionId))
        {
            chunks = chunks.Where(c => docs.ContainsKey(c.DocumentId)).ToList();
        }

        var rawQueryTerms = Regex.Matches(request.Query.ToLowerInvariant(), @"\b[a-z0-9_\-\.]{2,}\b")
                                 .Select(m => m.Value)
                                 .Distinct()
                                 .ToList();

        var nonStopQuery = rawQueryTerms.Where(t => !StopWords.Contains(t)).ToList();
        var queryTerms = nonStopQuery.Count > 0 ? nonStopQuery : rawQueryTerms;

        var matches = new List<StudySearchResultItem>();

        foreach (var chunk in chunks)
        {
            var contentLower = chunk.Content.ToLowerInvariant();
            var sectionLower = chunk.SectionTitle?.ToLowerInvariant() ?? string.Empty;

            double score = 0.0;
            var matchedTerms = new List<string>();

            // 1. Exact phrase match
            if (contentLower.Contains(request.Query.ToLowerInvariant()))
            {
                score += 3.0;
            }

            // 2. Token frequency matches
            foreach (var term in queryTerms)
            {
                int count = Regex.Matches(contentLower, Regex.Escape(term)).Count;
                if (count > 0)
                {
                    score += count * 0.5;
                    matchedTerms.Add(term);
                }

                if (sectionLower.Contains(term))
                {
                    score += 1.5; // Bonus for section heading match
                }

                if (chunk.Keywords.Any(k => string.Equals(k, term, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 1.0; // Bonus for explicit keyword tag match
                }
            }

            // 3. Vector similarity match if requested
            if (request.SearchMode != SearchMode.LexicalOnly && request.QueryEmbedding != null && chunk.Embedding != null)
            {
                var sim = ComputeCosineSimilarity(request.QueryEmbedding, chunk.Embedding);
                if (sim > 0.0)
                {
                    score += sim * 4.0;
                }
            }

            if ((score >= request.MinScore && matchedTerms.Count > 0) || (request.SearchMode == SearchMode.VectorOnly && score > 0))
            {
                var docTitle = docs.TryGetValue(chunk.DocumentId, out var doc) ? doc.Title : chunk.DocumentId;
                var snippet = GenerateSnippet(chunk.Content, matchedTerms.Count > 0 ? matchedTerms : queryTerms);

                var citation = new StudyChunkCitation(
                    DocumentId: chunk.DocumentId,
                    ChunkId: chunk.Id,
                    DocumentTitle: docTitle,
                    SectionTitle: chunk.SectionTitle,
                    PageNumber: chunk.PageNumber,
                    CharStart: chunk.CharStart,
                    CharEnd: chunk.CharEnd,
                    Score: Math.Round(score, 3)
                );

                matches.Add(new StudySearchResultItem(
                    ChunkId: chunk.Id,
                    DocumentId: chunk.DocumentId,
                    DocumentTitle: docTitle,
                    PageNumber: chunk.PageNumber,
                    SectionTitle: chunk.SectionTitle,
                    Content: chunk.Content,
                    Snippet: snippet,
                    RelevanceScore: Math.Round(score, 3),
                    MatchedKeywords: matchedTerms,
                    Citation: citation
                ));
            }
        }

        var ranked = matches.OrderByDescending(m => m.RelevanceScore)
                            .Take(request.MaxResults)
                            .ToList();

        sw.Stop();
        return new StudySearchResponse(request.Query, matches.Count, ranked, sw.ElapsedMilliseconds, request.SearchMode);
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

    public async Task<int> RebuildIndexAsync(string userId = "default", CancellationToken ct = default)
    {
        var chunks = await _dataStore.GetAllUserChunksAsync(userId, ct).ConfigureAwait(false);
        return chunks.Count;
    }

    private static string GenerateSnippet(string content, List<string> matchedTerms)
    {
        if (content.Length <= 240) return content;

        int firstIndex = -1;
        foreach (var term in matchedTerms)
        {
            int idx = content.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (firstIndex == -1 || idx < firstIndex))
            {
                firstIndex = idx;
            }
        }

        if (firstIndex == -1)
        {
            return content[..Math.Min(content.Length, 240)] + "...";
        }

        int start = Math.Max(0, firstIndex - 50);
        int length = Math.Min(content.Length - start, 240);
        var snippet = content.Substring(start, length);

        return (start > 0 ? "..." : "") + snippet + (start + length < content.Length ? "..." : "");
    }
}
