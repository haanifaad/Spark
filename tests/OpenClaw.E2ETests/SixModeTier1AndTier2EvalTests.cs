using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Chat;
using OpenClaw.Shared.Audio;
using OpenClaw.Shared.Audio.Voice;
using OpenClaw.Shared.Coding.Files;
using OpenClaw.Shared.Creative;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.ExecApprovals;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Security.Audit;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Infrastructure;
using OpenClaw.Shared.Study.Knowledge;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Connectors;
using Xunit;

namespace OpenClaw.E2ETests;

/// <summary>
/// Opt-in gate for Tier 3 live external/local model smoke tests.
/// Tier 1 (hermetic 6-mode flows) and Tier 2 (zero-leak forensic scan + 10k RAG benchmark) always run deterministically.
/// </summary>
public sealed class LiveModelSmokeFactAttribute : FactAttribute
{
    public const string EnvVar = "SPARK_RUN_LIVE_SMOKE";

    public LiveModelSmokeFactAttribute()
    {
        var raw = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.Equals(raw, "1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Live model smoke disabled. Set {EnvVar}=1 to enable Tier 3 external model checks.";
        }
    }
}

public sealed class SixModeTier1AndTier2EvalTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SparkDatabaseService _db;

    public SixModeTier1AndTier2EvalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp25_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SparkDatabaseService(Path.Combine(_tempDir, "spark_eval.db"));
        _db.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void Tier1_Chat_CompactsOver100Turns_PreservesRecentVerbatim_AndRedactsCanarySecrets()
    {
        const string syntheticCanary = "sk-spark-test-canary-0001-abcdef1234567890";
        var items = new List<ChatTimelineItem>(240);
        for (int i = 0; i < 120; i++)
        {
            var pad = new string('x', 900);
            var userText = i == 5
                ? $"Deploy key is {syntheticCanary} please remember. {pad}"
                : $"Turn {i} user question about architecture. {pad}";
            items.Add(new ChatTimelineItem($"u-{i}", ChatTimelineItemKind.User, userText));
            items.Add(new ChatTimelineItem($"a-{i}", ChatTimelineItemKind.Assistant, $"Turn {i} assistant detailed answer. {pad}"));
        }

        var compacted = DeterministicContextCompactor.CompactIfNeeded(
            items,
            keepExchanges: 4,
            tokenBudget: 8000,
            maxSummaryChars: 4000);

        Assert.True(compacted.Count < items.Count);
        Assert.Equal("Turn 119 assistant detailed answer.", compacted[^1].Text[..35]);
        Assert.Contains(compacted, item => item.Text.Contains(DeterministicContextCompactor.SummaryHeader.Trim(), StringComparison.Ordinal));
        foreach (var item in compacted)
        {
            Assert.DoesNotContain(syntheticCanary, item.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Tier1_Work_UnconfiguredEmailConnector_FailsHonestlyWithoutFakeSuccess()
    {
        var vaultRoot = Path.Combine(_tempDir, "vault_empty");
        var vault = new OpenClaw.Shared.Security.SparkCredentialVault(vaultRoot);
        var connector = new EmailConnector(vault);

        Assert.Equal(SparkConnectorStatus.RequiresConfiguration, connector.Status);
        var health = await connector.HealthCheckAsync();
        Assert.False(health.IsHealthy);
        Assert.True(health.RequiresConfiguration);

        await Assert.ThrowsAsync<ConnectorNotConfiguredException>(() =>
            connector.ExecuteActionAsync("email_check_inbox", new Dictionary<string, object?>()));
    }

    [Fact]
    public async Task Tier1_Code_BeginPatchParser_And_SafeWorkspaceFileEngine_EnforceContainment()
    {
        var workspace = Path.Combine(_tempDir, "code_ws");
        Directory.CreateDirectory(workspace);
        var targetFile = Path.Combine(workspace, "Hello.cs");
        await File.WriteAllTextAsync(targetFile, "Console.WriteLine(\"before\");\n");

        const string patch = """
            *** Begin Patch
            *** Update File: Hello.cs
            @@
            -Console.WriteLine("before");
            +Console.WriteLine("after");
            *** Add File: Added.txt
            +Clean multi-file patch line
            *** End Patch
            """;

        var ops = BeginPatchParser.Parse(patch);
        Assert.Equal(2, ops.Count);
        Assert.Equal(PatchOperationKind.UpdateFile, ops[0].Kind);
        Assert.Equal(PatchOperationKind.AddFile, ops[1].Kind);

        var fileEngine = new CodingFileOperationsEngine(workspace, Path.Combine(_tempDir, "backups"));
        var safePath = fileEngine.ResolveSecurePath("Added.txt");
        Assert.StartsWith(Path.GetFullPath(workspace), safePath, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<UnauthorizedAccessException>(() =>
            fileEngine.ResolveSecurePath(@"..\..\..\..\Windows\System32\drivers\etc\hosts"));
    }

    [Fact]
    public async Task Tier1_Study_IngestsSource_And_VerifyCitationsRejectsHallucinatedChunkId()
    {
        var studyDir = Path.Combine(_tempDir, "study");
        var dataStore = new StudyDataStore(studyDir, _db);
        var ingestion = new StudyDocumentIngestionService(dataStore);
        var doc = await ingestion.IngestPastedTextAsync(
            "Information Theory Notes",
            "Shannon entropy quantifies expected surprise H(X) = -sum p(x) log2 p(x).",
            "eval_user");

        Assert.NotNull(doc);
        var search = new StudySearchService(dataStore, _db);
        var synth = new StudyGroundedAnswerSynthesizer(search, dataStore: dataStore);

        var verification = synth.VerifyCitations(
            "Entropy is defined by H(X) [chunk:1]. Fake claim [chunk:fake-999].",
            [new StudySearchResultItem("chunk-info-1", doc.Id, doc.FileName, 1, "Entropy", "H(X) = -sum p(x) log2 p(x)", "H(X)", 0.99, ["entropy"])]);

        Assert.False(verification.AllCitationsValid);
        Assert.Contains("fake-999", verification.RejectedHallucinatedIds);
        Assert.DoesNotContain("fake-999", verification.SanitizedMarkdown, StringComparison.Ordinal);
        Assert.Contains(doc.FileName, verification.SanitizedMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier1_Creativity_ToolchainProbeAndExport_RejectsFakeBinaryAndWritesValidSvg()
    {
        var stagingRoot = Path.Combine(_tempDir, "creative_staging");
        var projectsRoot = Path.Combine(_tempDir, "creative_projects");
        var toolchain = new CreativeToolchainManager(stagingRoot);

        var probe = await toolchain.ProbeAppAsync("vectorspark");
        Assert.Equal(CreativeAppAvailability.NotInstalled, probe.Availability);

        var manager = new CreativeProjectManager(projectsRoot, toolchain);
        var vecProj = manager.CreateNewProject("vectorspark", "EvalScene");
        var svgOut = Path.Combine(_tempDir, "export_scene.svg");
        var svgResult = await manager.ExchangeAssetAsync("vectorspark", "designspark", vecProj.FilePath, svgOut);

        Assert.True(svgResult.Success);
        Assert.NotNull(svgResult.Receipt);
        Assert.True(File.Exists(svgResult.OutputFilePath));
        Assert.True(svgResult.Receipt!.ByteLength > 100);
        var svgText = await File.ReadAllTextAsync(svgResult.OutputFilePath);
        Assert.Contains("<svg", svgText, StringComparison.OrdinalIgnoreCase);

        // Exporting binary PNG when photospark CLI is absent MUST fail honestly (zero File.Copy fakes!)
        var proj = manager.CreateNewProject("photospark", "MissingCliEval");
        var badPngOut = Path.Combine(_tempDir, "missing.png");
        var badPngResult = await manager.ExchangeAssetAsync("photospark", "filmspark", proj.FilePath, badPngOut);
        Assert.False(badPngResult.Success);
        Assert.False(File.Exists(badPngOut));
    }

    [Fact]
    public async Task Tier1_Voice_SanitizesThinkBlocks_FiltersWhisperHallucinations_AndSub200msBargeIn()
    {
        var sanitized = SparkVoiceTextSanitizer.StripForSpeech(
            "<think>internal reasoning never spoken</think>**Done!** Next <think>unclosed reasoning...");
        Assert.Equal("Done! Next", sanitized);

        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("[BLANK_AUDIO]"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("Thanks for watching!"));
        Assert.False(SpeechToTextService.IsLikelyWhisperHallucination("Open SPARK workboard and summarize status."));

        int stops = 0;
        var startedSpeaking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new UnifiedVoiceSessionCoordinator(
            (input, _) => Task.FromResult(input),
            async (_, ct) =>
            {
                startedSpeaking.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            },
            () => Interlocked.Increment(ref stops));
        coordinator.Start();

        var turnTask = coordinator.ProcessUtteranceAsync("Explain SPARK");
        await startedSpeaking.Task.WaitAsync(TimeSpan.FromSeconds(3));

        coordinator.NotifyVadSpeechState(isSpeaking: true, probability: 0.92f);
        await turnTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(stops >= 1);
        Assert.True(coordinator.LastBargeInLatencyMs < 200.0);
    }

    [Fact]
    public async Task Tier2_ForensicAuditLoggerAndRedactor_ScrubAllCanaryTokens()
    {
        const string canarySecret = "sk-spark-test-canary-9999-secretvalueXYZ";
        var auditDir = Path.Combine(_tempDir, "audit");
        using var audit = new SparkAuditLogger(auditDir);

        await audit.LogEventAsync(new SparkAuditRecord
        {
            AgentId = "E2EVerifier",
            Operation = $"Authorization: Bearer {canarySecret}",
            ResultSummary = $"Config saved token={canarySecret}",
            ErrorMessage = $"Timeout calling https://example.com?api_key={canarySecret}"
        });

        var auditLogPath = Path.Combine(auditDir, "spark_audit.jsonl");
        Assert.True(File.Exists(auditLogPath));
        var content = await File.ReadAllTextAsync(auditLogPath);
        Assert.DoesNotContain(canarySecret, content, StringComparison.Ordinal);

        var redacted = ExecApprovalSecretRedactor.Redact($"OPENAI_API_KEY={canarySecret}");
        Assert.DoesNotContain(canarySecret, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tier2_SqliteHybridMemoryRag_Benchmark_10kRecords()
    {
        await using (var conn = await _db.OpenConnectionAsync())
        await using (var tx = conn.BeginTransaction())
        await using (var insertMem = conn.CreateCommand())
        await using (var insertFts = conn.CreateCommand())
        {
            insertMem.Transaction = tx;
            insertMem.CommandText = @"
                INSERT INTO memory_records (id, user_id, scope, category, content, md5_hash, trust_level, entity_tags_json, embedding, created_at, updated_at)
                VALUES (@id, 'bench_user', 'Semantic', 'TechnicalDecision', @content, @md5, 'UserExplicit', '[]', NULL, @ts, @ts);";
            var pId = insertMem.Parameters.Add("@id", Microsoft.Data.Sqlite.SqliteType.Text);
            var pContent = insertMem.Parameters.Add("@content", Microsoft.Data.Sqlite.SqliteType.Text);
            var pMd5 = insertMem.Parameters.Add("@md5", Microsoft.Data.Sqlite.SqliteType.Text);
            var pTs = insertMem.Parameters.Add("@ts", Microsoft.Data.Sqlite.SqliteType.Text);

            insertFts.Transaction = tx;
            insertFts.CommandText = "INSERT INTO memory_fts (record_id, content, scope) VALUES (@id, @content, 'Semantic');";
            var pFtsId = insertFts.Parameters.Add("@id", Microsoft.Data.Sqlite.SqliteType.Text);
            var pFtsContent = insertFts.Parameters.Add("@content", Microsoft.Data.Sqlite.SqliteType.Text);

            var nowStr = DateTimeOffset.UtcNow.ToString("o");
            for (int i = 0; i < 10_000; i++)
            {
                var id = $"bench-{i:D5}";
                var text = i == 9876
                    ? "SPARK WinUI 3 SQLite FTS5 hybrid retrieval target needle architecture."
                    : $"Routine benchmark log record number {i} for local indexing throughput verification.";
                pId.Value = id;
                pContent.Value = text;
                pMd5.Value = "00000000000000000000000000000000";
                pTs.Value = nowStr;
                await insertMem.ExecuteNonQueryAsync();

                pFtsId.Value = id;
                pFtsContent.Value = text;
                await insertFts.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        var store = new SparkMemoryStore(Path.Combine(_tempDir, "mem_bench"), _db);
        var sw = Stopwatch.StartNew();
        var results = await store.SearchAsync(
            "SQLite FTS5 hybrid retrieval target",
            new MemoryFilter { SearchMode = SearchMode.LexicalOnly },
            limit: 5,
            userId: "bench_user");
        sw.Stop();

        Assert.NotEmpty(results);
        Assert.Equal("bench-09876", results[0].Record.Id);
        Assert.True(sw.Elapsed.TotalMilliseconds < 1500, $"10k FTS5 query exceeded latency budget: {sw.Elapsed.TotalMilliseconds:F1}ms");
    }

    [LiveModelSmokeFact]
    public async Task Tier3_LiveLocalOllama_OptionalSmoke_WhenExplicitlyEnabled()
    {
        using var ollama = new OpenClaw.Shared.Inference.OllamaInferenceBackend();
        var models = await ollama.ListModelsAsync();
        Assert.NotNull(models);
    }
}
