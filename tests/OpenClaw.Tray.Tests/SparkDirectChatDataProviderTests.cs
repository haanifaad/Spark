using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Tools;
using OpenClawTray.Chat;
using Xunit;

namespace OpenClaw.Tray.Tests;

public sealed class SparkDirectChatDataProviderTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _dbPath;
    private readonly SparkDatabaseService _databaseService;
    private readonly SparkToolRegistry _toolRegistry;
    private readonly TestInferenceEngine _inferenceEngine;
    private readonly TestMemoryStore _memoryStore;

    public SparkDirectChatDataProviderTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "spark_chat_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
        _dbPath = Path.Combine(_testDir, "test_spark.db");

        _databaseService = new SparkDatabaseService(_dbPath);
        _databaseService.InitializeAsync().GetAwaiter().GetResult();

        _toolRegistry = new SparkToolRegistry();
        _inferenceEngine = new TestInferenceEngine();
        _memoryStore = new TestMemoryStore();
    }

    public void Dispose()
    {
        _databaseService.Dispose();
        try
        {
            if (Directory.Exists(_testDir))
                Directory.Delete(_testDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task SparkDirectChat_LoadAsync_PopulatesSnapshotFromDatabase()
    {
        // Arrange: Seed database with a chat session and two messages
        using (var conn = await _databaseService.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO sessions (id, division, title, model_id, system_prompt, created_at, updated_at, metadata_json)
                VALUES ('session-1', 'chat', 'Initial Chat', 'test-model', '', datetime('now'), datetime('now'), '{\""thinkingLevel\"":\""medium\""}');

                INSERT INTO messages (id, session_id, role, content, created_at, metadata_json)
                VALUES ('msg-1', 'session-1', 'user', 'Hello AI', datetime('now', '-1 minute'), '{\""displayContent\"":\""Hello AI\""}');

                INSERT INTO messages (id, session_id, role, content, created_at, metadata_json)
                VALUES ('msg-2', 'session-1', 'assistant', 'Hello human!', datetime('now'), '{\""displayContent\"":\""Hello human!\"",\""modelUsed\"":\""test-model\""}');
            ";
            await cmd.ExecuteNonQueryAsync();
        }

        var provider = new SparkDirectChatDataProvider(
            _inferenceEngine,
            _toolRegistry,
            databaseService: _databaseService,
            memoryStore: _memoryStore,
            storageDirectory: Path.Combine(_testDir, "sessions"));

        // Act
        var snapshot = await provider.LoadAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(snapshot);
        Assert.NotEmpty(snapshot.Threads);
        var thread = snapshot.Threads.FirstOrDefault(t => t.Id == "session-1");
        Assert.NotNull(thread);
        Assert.Equal("Initial Chat", thread.Title);

        Assert.True(snapshot.Timelines.TryGetValue("session-1", out var timeline));
        Assert.NotNull(timeline);
        Assert.Equal(2, timeline.Entries.Count);
    }

    [Fact]
    public async Task SparkDirectChat_ForkConversation_CreatesIndependentBranch()
    {
        // Arrange
        var provider = new SparkDirectChatDataProvider(
            _inferenceEngine,
            _toolRegistry,
            databaseService: _databaseService,
            memoryStore: _memoryStore,
            storageDirectory: Path.Combine(_testDir, "sessions"));

        await provider.LoadAsync(CancellationToken.None);
        var sourceThreadId = provider.CreateNewConversation();

        // Send message in source thread
        await provider.SendMessageAsync(sourceThreadId, "Source question 1");

        // Act: Fork the conversation
        var forkedThreadId = provider.ForkConversation(sourceThreadId);

        // Assert: New branch created with distinct ID
        Assert.StartsWith("spark:chat:fork:", forkedThreadId);
        Assert.NotEqual(sourceThreadId, forkedThreadId);

        var snapshot = await provider.LoadAsync(CancellationToken.None);
        var forkedThread = snapshot.Threads.FirstOrDefault(t => t.Id == forkedThreadId);
        Assert.NotNull(forkedThread);

        // Forked thread has history duplicated
        Assert.True(snapshot.Timelines.TryGetValue(forkedThreadId, out var forkedTimeline));
        Assert.NotNull(forkedTimeline);
        Assert.NotEmpty(forkedTimeline.Entries);

        // Verify independent continuation on forked thread
        await provider.SendMessageAsync(forkedThreadId, "Forked specific question");
        var updatedSnapshot = await provider.LoadAsync(CancellationToken.None);
        var sourceItems = updatedSnapshot.Timelines[sourceThreadId].Entries;
        var forkedItems = updatedSnapshot.Timelines[forkedThreadId].Entries;

        // Forked has more items than source now
        Assert.True(forkedItems.Count > sourceItems.Count);
    }

    [Fact]
    public async Task SparkDirectChat_SendMessage_CompactsHistoryWhenExceedingBudget()
    {
        // Arrange: Seed 30 turns of long conversation history into the database first
        var threadId = "spark:chat:compaction-test";
        using (var conn = await _databaseService.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO sessions (id, division, title, model_id, system_prompt, created_at, updated_at)
                VALUES (@id, 'chat', 'Long Chat', 'test-model', '', datetime('now'), datetime('now'));";
            cmd.Parameters.AddWithValue("@id", threadId);
            await cmd.ExecuteNonQueryAsync();

            for (int i = 0; i < 30; i++)
            {
                using var msgCmd = conn.CreateCommand();
                msgCmd.CommandText = @"
                    INSERT INTO messages (id, session_id, role, content, created_at)
                    VALUES (@mid, @sid, @role, @content, datetime('now', '+' || @seq || ' seconds'));";
                msgCmd.Parameters.AddWithValue("@mid", $"msg-batch-{i}");
                msgCmd.Parameters.AddWithValue("@sid", threadId);
                msgCmd.Parameters.AddWithValue("@role", i % 2 == 0 ? "user" : "assistant");
                msgCmd.Parameters.AddWithValue("@content", $"Long content block turn {i}: " + new string('X', 3000));
                msgCmd.Parameters.AddWithValue("@seq", i);
                await msgCmd.ExecuteNonQueryAsync();
            }
        }

        var provider = new SparkDirectChatDataProvider(
            _inferenceEngine,
            _toolRegistry,
            databaseService: _databaseService,
            memoryStore: _memoryStore,
            storageDirectory: Path.Combine(_testDir, "sessions"));

        await provider.LoadAsync(CancellationToken.None);

        // Act: Send new message triggering compaction
        await provider.SendMessageAsync(threadId, "Trigger compaction turn");

        // Assert
        Assert.NotNull(_inferenceEngine.LastRequest);
        var messages = _inferenceEngine.LastRequest.Messages;

        // The first message sent to inference should be the system compaction summary
        var firstMsg = messages.FirstOrDefault();
        Assert.NotNull(firstMsg);
        Assert.Equal("system", firstMsg.Role);
        Assert.Contains(DeterministicContextCompactor.SummaryHeader, firstMsg.Content);

        // The total number of messages presented to the model should be compacted (less than original 31)
        Assert.True(messages.Count < 20, $"Expected compacted message count < 20, got {messages.Count}");
    }

    [Fact]
    public async Task SparkDirectChat_MemoryIntegration_RetrievesAndInjectsMemories()
    {
        // Arrange: Provide relevant memories in store
        _memoryStore.QueriedMemories.Add(new MemoryRecord
        {
            Id = "mem-1",
            Content = "User prefers concise C# 12 and .NET 10 code.",
            Category = MemoryCategory.Preference,
            Scope = MemoryScope.Semantic,
            Confidence = 0.95,
            TrustLevel = MemoryTrustLevel.UserExplicit
        });

        var provider = new SparkDirectChatDataProvider(
            _inferenceEngine,
            _toolRegistry,
            databaseService: _databaseService,
            memoryStore: _memoryStore,
            storageDirectory: Path.Combine(_testDir, "sessions"));

        await provider.LoadAsync(CancellationToken.None);
        var threadId = provider.CreateNewConversation();

        // Act
        await provider.SendMessageAsync(threadId, "How should I structure my modern C# service?");

        // Assert
        Assert.NotNull(_inferenceEngine.LastRequest);
        var systemPrompt = _inferenceEngine.LastRequest.SystemPrompt;
        Assert.NotNull(systemPrompt);
        Assert.Contains("[Relevant Context & Learned User Facts from Memory]", systemPrompt);
        Assert.Contains("User prefers concise C# 12 and .NET 10 code.", systemPrompt);
    }

    [Fact]
    public async Task SparkDirectChat_StopResponse_PreservesAbortedMessage()
    {
        // Arrange: Setup streaming that waits on a tcs until aborted
        var streamStartedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _inferenceEngine.CustomStreamFactory = (req, ct) => HangingStream(streamStartedTcs, ct);

        var provider = new SparkDirectChatDataProvider(
            _inferenceEngine,
            _toolRegistry,
            databaseService: _databaseService,
            memoryStore: _memoryStore,
            storageDirectory: Path.Combine(_testDir, "sessions"));

        await provider.LoadAsync(CancellationToken.None);
        var threadId = provider.CreateNewConversation();

        // Act: Start send message in background
        var sendTask = provider.SendMessageAsync(threadId, "Slow streaming question");
        await streamStartedTcs.Task;

        // Stop the response mid-flight
        await provider.StopResponseAsync(threadId);
        await sendTask;

        // Assert: Thread timeline and history record the aborted state
        var snapshot = await provider.LoadAsync(CancellationToken.None);
        var timeline = snapshot.Timelines[threadId];
        Assert.NotNull(timeline);

        // Verify aborted message persisted in database
        using var conn = await _databaseService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT content FROM messages WHERE session_id = @sid AND role = 'assistant' ORDER BY created_at DESC LIMIT 1;";
        cmd.Parameters.AddWithValue("@sid", threadId);
        var content = (string?)await cmd.ExecuteScalarAsync();
        Assert.NotNull(content);
        Assert.Contains("[aborted by user]", content);
    }

    private static async IAsyncEnumerable<SparkStreamEvent> HangingStream(
        TaskCompletionSource streamStartedTcs,
        [EnumeratorCancellation] CancellationToken ct)
    {
        streamStartedTcs.TrySetResult();
        yield return new SparkStreamEvent { TextDelta = "Partial " };

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        await tcs.Task;

        yield return new SparkStreamEvent { IsCompleted = true, ModelUsed = "test-model" };
    }

    private sealed class TestInferenceEngine : ISparkInferenceEngine
    {
        public List<SparkModelDescriptor> Models { get; } = new()
        {
            new SparkModelDescriptor
            {
                ModelId = "test-model",
                DisplayName = "Test Model",
                Provider = SparkModelProvider.Ollama,
                ContextWindowTokens = 32768
            }
        };

        public SparkInferenceRequest? LastRequest { get; private set; }
        public Func<SparkInferenceRequest, CancellationToken, IAsyncEnumerable<SparkStreamEvent>>? CustomStreamFactory { get; set; }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Models);

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastRequest = request;
            if (CustomStreamFactory != null)
            {
                await foreach (var evt in CustomStreamFactory(request, ct).WithCancellation(ct))
                {
                    yield return evt;
                }
                yield break;
            }

            yield return new SparkStreamEvent { TextDelta = "Hello " };
            yield return new SparkStreamEvent { TextDelta = "world!" };
            yield return new SparkStreamEvent { IsCompleted = true, ModelUsed = "test-model" };
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(new SparkInferenceCompletionResult
            {
                Success = true,
                Content = "Completed response",
                ModelUsed = "test-model",
                Provider = SparkModelProvider.Ollama
            });
        }
    }

    private sealed class TestMemoryStore : ISparkMemoryStore
    {
        public List<MemoryRecord> StoredMemories { get; } = new();
        public List<MemoryRecord> QueriedMemories { get; } = new();

        public Task<MemoryRecord> RememberAsync(MemoryRecord record, CancellationToken ct = default)
        {
            StoredMemories.Add(record);
            return Task.FromResult(record);
        }

        public Task<bool> ForgetAsync(string id, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult(StoredMemories.RemoveAll(m => m.Id == id) > 0);

        public Task<MemoryRecord?> GetAsync(string id, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult(StoredMemories.FirstOrDefault(m => m.Id == id));

        public Task<MemoryRecord> UpdateAsync(string id, string newContent, string reason, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult(new MemoryRecord { Id = id, Content = newContent });

        public Task<IReadOnlyList<MemoryRevision>> GetHistoryAsync(string id, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryRevision>>(Array.Empty<MemoryRevision>());

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string query,
            MemoryFilter? filter = null,
            int limit = 10,
            string userId = "default",
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemorySearchResult>>(Array.Empty<MemorySearchResult>());

        public Task<IReadOnlyList<MemoryRecord>> GetRelevantMemoriesAsync(
            string currentMessage,
            string? activeProjectId = null,
            int limit = 8,
            string userId = "default",
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryRecord>>(QueriedMemories);

        public Task<IReadOnlyList<MemoryRecord>> GetAllAsync(
            string userId = "default",
            MemoryFilter? filter = null,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MemoryRecord>>(StoredMemories);

        public Task<UserProfile> GetUserProfileAsync(string userId = "default", CancellationToken ct = default) =>
            Task.FromResult(new UserProfile());

        public Task SaveUserProfileAsync(UserProfile profile, CancellationToken ct = default) => Task.CompletedTask;

        public Task<ProjectMemory?> GetProjectMemoryAsync(string projectId, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult<ProjectMemory?>(null);

        public Task SaveProjectMemoryAsync(ProjectMemory project, string userId = "default", CancellationToken ct = default) => Task.CompletedTask;

        public Task<string> ExportBackupJsonAsync(string userId = "default", CancellationToken ct = default) =>
            Task.FromResult("{}");

        public Task<int> RestoreBackupJsonAsync(string json, bool overwrite = false, string userId = "default", CancellationToken ct = default) =>
            Task.FromResult(0);
    }
}
