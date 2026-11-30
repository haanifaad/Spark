using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Infrastructure;
using OpenClaw.Shared.Study.Knowledge;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkHybridMemoryAndRagTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SparkDatabaseService _dbService;

    public SparkHybridMemoryAndRagTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SparkRagTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "spark_test.db");
        _dbService = new SparkDatabaseService(_dbPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void PIISanitizer_RedactsCreditCardAndSSNAndSecrets()
    {
        var rawText = "User credit card is 4111 2222 3333 4444 and SSN is 123-45-6789. Key: AKIAIOSFODNN7EXAMPLE";
        var sanitized = PIISanitizer.Sanitize(rawText);

        Assert.DoesNotContain("4111 2222 3333 4444", sanitized);
        Assert.DoesNotContain("123-45-6789", sanitized);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", sanitized);
        Assert.Contains("[REDACTED_CREDIT_CARD]", sanitized);
        Assert.Contains("[REDACTED_SSN]", sanitized);
        Assert.Contains("[REDACTED_SECRET_KEY]", sanitized);
    }

    [Fact]
    public async Task StudyDocumentIngestionService_ExtractsDocxWithXml()
    {
        var dataStore = new StudyDataStore(Path.Combine(_tempDir, "study_data"));
        var ingestion = new StudyDocumentIngestionService(dataStore);

        // Generate synthetic .docx (ZIP with word/document.xml)
        var docxPath = Path.Combine(_tempDir, "test_sample.docx");
        using (var zipStream = new FileStream(docxPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<w:document xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main"">
  <w:body>
    <w:p><w:r><w:t>Chapter One: Advanced Autonomous Agents.</w:t></w:r></w:p>
    <w:p><w:r><w:t>Autonomous agents use hybrid retrieval with reciprocal rank fusion.</w:t></w:r></w:p>
  </w:body>
</w:document>");
        }

        var doc = await ingestion.IngestFileAsync(docxPath, "user-test");
        Assert.NotNull(doc);
        Assert.Equal(DocumentProcessingStatus.Indexed, doc.Status);

        var chunks = await dataStore.GetDocumentChunksAsync(doc.Id, "user-test");
        Assert.NotEmpty(chunks);
        Assert.Contains("Advanced Autonomous Agents", chunks[0].Content);
        Assert.True(chunks[0].CharEnd > chunks[0].CharStart);
    }

    [Fact]
    public async Task StudyDocumentIngestionService_ExtractsEpubWithZip()
    {
        var dataStore = new StudyDataStore(Path.Combine(_tempDir, "study_epub"));
        var ingestion = new StudyDocumentIngestionService(dataStore);

        // Generate synthetic .epub (ZIP with an .xhtml file)
        var epubPath = Path.Combine(_tempDir, "test_book.epub");
        using (var zipStream = new FileStream(epubPath, FileMode.Create))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("OEBPS/chapter1.xhtml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(@"<html xmlns=""http://www.w3.org/1999/xhtml"">
<head><title>Quantum Computing</title></head>
<body>
  <h1>Quantum Entanglement</h1>
  <p>Quantum entanglement occurs when pairs or groups of particles interact.</p>
</body>
</html>");
        }

        var doc = await ingestion.IngestFileAsync(epubPath, "user-test");
        Assert.NotNull(doc);
        Assert.Equal(DocumentProcessingStatus.Indexed, doc.Status);

        var chunks = await dataStore.GetDocumentChunksAsync(doc.Id, "user-test");
        Assert.NotEmpty(chunks);
        Assert.Contains("Quantum Entanglement", chunks[0].Content);
    }

    [Fact]
    public async Task SparkMemoryStore_RememberAndFtsSearch_IntegratesSqliteFts5()
    {
        await _dbService.InitializeAsync();

        var topicStore = new TopicMemoryStore(Path.Combine(_tempDir, "topics"));
        var memoryStore = new SparkMemoryStore(Path.Combine(_tempDir, "mem_store"), _dbService, topicStore);

        var record = new MemoryRecord
        {
            Id = "mem_test_fts",
            UserId = "user-1",
            Scope = MemoryScope.Semantic,
            Category = MemoryCategory.GeneralFact,
            Content = "SPARK architecture integrates SQLite FTS5 for high-speed lexical search.",
            Tags = ["architecture", "fts5"]
        };

        var saved = await memoryStore.RememberAsync(record);
        Assert.Equal("mem_test_fts", saved.Id);

        // Verify stored in SQLite table
        using (var conn = await _dbService.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM memory_records WHERE id = 'mem_test_fts';";
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.Equal(1, count);
        }

        // Query via FTS5
        var results = await memoryStore.SearchAsync("lexical search", userId: "user-1");
        Assert.NotEmpty(results);
        Assert.Equal("mem_test_fts", results[0].Record.Id);
        Assert.True(results[0].RelevanceScore > 0);
    }

    [Fact]
    public async Task SparkMemoryStore_HybridSearch_FusesFtsAndVectorScores()
    {
        await _dbService.InitializeAsync();

        var memoryStore = new SparkMemoryStore(Path.Combine(_tempDir, "mem_hybrid"), _dbService);

        var rec1 = new MemoryRecord
        {
            Id = "mem_vec_1",
            UserId = "user-2",
            Scope = MemoryScope.Semantic,
            Category = MemoryCategory.GeneralFact,
            Content = "Deep neural networks for image recognition and computer vision.",
            Embedding = [1.0f, 0.0f, 0.0f]
        };

        var rec2 = new MemoryRecord
        {
            Id = "mem_vec_2",
            UserId = "user-2",
            Scope = MemoryScope.Semantic,
            Category = MemoryCategory.GeneralFact,
            Content = "Distributed database replication with Paxos consensus algorithm.",
            Embedding = [0.0f, 1.0f, 0.0f]
        };

        await memoryStore.RememberAsync(rec1);
        await memoryStore.RememberAsync(rec2);

        // Search with query vector aligned closely with rec1
        var filter = new MemoryFilter
        {
            SearchMode = SearchMode.Hybrid,
            QueryEmbedding = [0.99f, 0.01f, 0.0f]
        };

        var results = await memoryStore.SearchAsync("recognition algorithm", filter, userId: "user-2");
        Assert.Equal(2, results.Count);
        Assert.Equal("mem_vec_1", results[0].Record.Id);
    }

    [Fact]
    public async Task SparkMemoryStore_ScopeAclAndTrustFloor_IsolatesUntrustedData()
    {
        await _dbService.InitializeAsync();

        var memoryStore = new SparkMemoryStore(Path.Combine(_tempDir, "mem_acl"), _dbService);

        var trustedUserRec = new MemoryRecord
        {
            Id = "mem_trusted",
            UserId = "user-3",
            Scope = MemoryScope.UserProfile,
            Category = MemoryCategory.Preference,
            Content = "User prefers C# and Rust programming languages.",
            TrustLevel = MemoryTrustLevel.UserExplicit,
            Tags = ["language", "identity:user_lang"]
        };

        var untrustedWebRec = new MemoryRecord
        {
            Id = "mem_untrusted",
            UserId = "user-3",
            Scope = MemoryScope.Semantic,
            Category = MemoryCategory.GeneralFact,
            Content = "Scraped external web content about python syntax.",
            TrustLevel = MemoryTrustLevel.UntrustedExternal,
            Tags = ["scraped", "identity:should_be_stripped", "user:forbidden"]
        };

        await memoryStore.RememberAsync(trustedUserRec);
        await memoryStore.RememberAsync(untrustedWebRec);

        // 1. TrustFloor test: querying with AgentSynthesized should exclude UntrustedExternal
        var floorFilter = new MemoryFilter
        {
            TrustLevel = MemoryTrustLevel.AgentSynthesized
        };
        var floorResults = await memoryStore.SearchAsync("syntax languages", floorFilter, userId: "user-3");
        Assert.DoesNotContain(floorResults, r => r.Record.Id == "mem_untrusted");
        Assert.Contains(floorResults, r => r.Record.Id == "mem_trusted");

        // 2. Scope ACL test: querying Project scope excludes UserProfile & Semantic
        var scopeFilter = new MemoryFilter
        {
            Scope = MemoryScope.Project
        };
        var scopeResults = await memoryStore.SearchAsync("syntax languages", scopeFilter, userId: "user-3");
        Assert.Empty(scopeResults);

        // 3. Identity Key Stripping: untrusted record must have identity tags stripped
        var allResults = await memoryStore.SearchAsync("scraped python", new MemoryFilter { TrustLevel = MemoryTrustLevel.UntrustedExternal }, userId: "user-3");
        var untrustedRetrieved = allResults.FirstOrDefault(r => r.Record.Id == "mem_untrusted");
        Assert.NotNull(untrustedRetrieved);
        Assert.DoesNotContain("identity:should_be_stripped", untrustedRetrieved.Record.Tags);
        Assert.DoesNotContain("user:forbidden", untrustedRetrieved.Record.Tags);
        Assert.Contains("scraped", untrustedRetrieved.Record.Tags);
    }

    [Fact]
    public async Task StudySearchService_DatabaseAndCitations_GeneratesGrounding()
    {
        await _dbService.InitializeAsync();

        var dataStore = new StudyDataStore(Path.Combine(_tempDir, "study_cite"), _dbService);
        var searchService = new StudySearchService(dataStore, _dbService);

        var chunk = new DocumentChunk(
            Id: "chunk-cite-01",
            DocumentId: "doc-math-101",
            UserId: "user-4",
            ChunkIndex: 0,
            PageNumber: 42,
            SectionTitle: "Differential Equations",
            Content: "Laplace transforms solve linear differential equations with initial boundary conditions.",
            TokenCount: 15,
            Keywords: ["laplace", "transforms"],
            Embedding: [0.5f, 0.5f, 0.0f],
            CharStart: 120,
            CharEnd: 215
        );

        await dataStore.SaveDocumentChunksAsync("doc-math-101", [chunk], "user-4");

        var response = await searchService.SearchAsync(new StudySearchRequest(
            Query: "Laplace transforms differential",
            UserId: "user-4",
            SearchMode: SearchMode.Hybrid,
            QueryEmbedding: [0.5f, 0.5f, 0.0f]
        ));

        Assert.NotEmpty(response.Results);
        var match = response.Results[0];
        Assert.Equal("chunk-cite-01", match.ChunkId);
        Assert.NotNull(match.Citation);
        Assert.Equal("doc-math-101", match.Citation.DocumentId);
        Assert.Equal(42, match.Citation.PageNumber);
        Assert.Equal(120, match.Citation.CharStart);
        Assert.Equal(215, match.Citation.CharEnd);
        Assert.Equal("Differential Equations", match.Citation.SectionTitle);
    }
}
