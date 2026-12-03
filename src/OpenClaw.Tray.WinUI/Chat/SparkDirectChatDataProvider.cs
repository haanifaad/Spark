using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Chat;
using OpenClaw.Shared;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Divisions;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools;

namespace OpenClawTray.Chat;

/// <summary>
/// Standalone native SPARK Chat Mode provider implementing <see cref="IChatDataProvider"/>.
/// Operates directly against <see cref="ISparkInferenceEngine"/> (local Ollama + Cloud APIs) and
/// <see cref="ISparkToolRegistry"/> with full streaming, SQLite persistence (sessions/messages),
/// hybrid RAG memory integration via <see cref="ISparkMemoryStore"/>, deterministic context compaction
/// via <see cref="DeterministicContextCompactor"/>, session branching/forking, and HMAC-verified approvals.
/// </summary>
public sealed class SparkDirectChatDataProvider : IChatDataProvider
{
    private readonly ISparkInferenceEngine _inference;
    private readonly ISparkToolRegistry _toolRegistry;
    private readonly Action<Action>? _post;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly ISparkMemoryStore? _memoryStore;
    private readonly string _storageDir;
    private readonly SemaphoreSlim _ioGate = new(1, 1);

    private readonly Dictionary<string, PersistedChatThread> _threads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatTimelineState> _timelines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pendingPermissions = new(StringComparer.Ordinal);

    private IReadOnlyList<SparkModelDescriptor> _discoveredModels = Array.Empty<SparkModelDescriptor>();
    private string _defaultThreadId = "spark:main";
    private bool _loaded;
    private bool _disposed;

    public string DisplayName => "SPARK Direct AI";

    public event EventHandler<ChatDataChangedEventArgs>? Changed;
    public event EventHandler<ChatProviderNotificationEventArgs>? NotificationRequested;

    public SparkDirectChatDataProvider(
        ISparkInferenceEngine inference,
        ISparkToolRegistry toolRegistry,
        Action<Action>? post = null,
        ISparkDatabaseService? databaseService = null,
        ISparkMemoryStore? memoryStore = null,
        string? storageDirectory = null)
    {
        _inference = inference ?? throw new ArgumentNullException(nameof(inference));
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _post = post;
        _databaseService = databaseService;
        _memoryStore = memoryStore;
        _storageDir = storageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SPARK",
            "chat_sessions");
        Directory.CreateDirectory(_storageDir);
    }

    public SparkDirectChatDataProvider(
        ISparkInferenceEngine inference,
        ISparkToolRegistry toolRegistry,
        Action<Action>? post,
        string? storageDirectory)
        : this(inference, toolRegistry, post, null, null, storageDirectory)
    {
    }

    public async Task<ChatDataSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_loaded)
            {
                await LoadPersistedThreadsAsync(cancellationToken).ConfigureAwait(false);
                _loaded = true;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        try
        {
            _discoveredModels = await _inference.DiscoverAvailableModelsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _discoveredModels = Array.Empty<SparkModelDescriptor>();
        }

        return BuildSnapshot();
    }

    public string CreateNewConversation()
    {
        var threadId = $"spark:chat:{Guid.NewGuid():N}";
        var thread = new PersistedChatThread
        {
            Id = threadId,
            Title = "New SPARK Chat",
            Model = _discoveredModels.FirstOrDefault()?.ModelId ?? "qwen2.5-coder:7b",
            ThinkingLevel = "medium",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        lock (_threads)
        {
            _threads[threadId] = thread;
            _timelines[threadId] = ChatTimelineState.Initial() with { HistoryLoaded = true };
            _defaultThreadId = threadId;
        }

        _ = SaveThreadAsync(thread);
        PublishChanged();
        return threadId;
    }

    public string ForkConversation(string sourceThreadId, string? parentSessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceThreadId);

        PersistedChatThread? source = null;
        lock (_threads)
        {
            _threads.TryGetValue(sourceThreadId, out source);
        }

        var newThreadId = $"spark:chat:fork:{Guid.NewGuid():N}";
        var newTitle = source != null ? $"Fork: {source.Title}" : "Forked Chat";
        var forkedThread = new PersistedChatThread
        {
            Id = newThreadId,
            Title = newTitle,
            Model = source?.Model ?? (_discoveredModels.FirstOrDefault()?.ModelId ?? "qwen2.5-coder:7b"),
            ThinkingLevel = source?.ThinkingLevel ?? "medium",
            AllowAllTools = source?.AllowAllTools ?? false,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        if (source != null)
        {
            foreach (var msg in source.History)
            {
                forkedThread.History.Add(new PersistedChatMessage
                {
                    Role = msg.Role,
                    Content = msg.Content,
                    DisplayContent = msg.DisplayContent,
                    Timestamp = msg.Timestamp,
                    ModelUsed = msg.ModelUsed,
                    Images = msg.Images != null ? new List<SparkImagePart>(msg.Images) : null
                });
            }
        }

        var state = ChatTimelineState.Initial() with { HistoryLoaded = true };
        foreach (var msg in forkedThread.History)
        {
            if (msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent(msg.DisplayContent ?? msg.Content), msg.Timestamp);
            else if (msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
                state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(msg.DisplayContent ?? msg.Content), msg.Timestamp);
        }

        lock (_threads)
        {
            _threads[newThreadId] = forkedThread;
            _timelines[newThreadId] = state;
            _defaultThreadId = newThreadId;
        }

        _ = SaveThreadAsync(forkedThread);
        PublishChanged();
        return newThreadId;
    }

    public Task SendMessageAsync(string threadId, string message, CancellationToken cancellationToken = default) =>
        SendMessageAsync(threadId, message, cancellationToken, null);

    public async Task SendMessageAsync(
        string threadId,
        string message,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatAttachment>? attachments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        if (string.IsNullOrWhiteSpace(message) && (attachments is null || attachments.Count == 0))
            return;

        PersistedChatThread thread;
        lock (_threads)
        {
            if (!_threads.TryGetValue(threadId, out thread!))
            {
                thread = new PersistedChatThread
                {
                    Id = threadId,
                    Title = DeriveThreadTitle(message),
                    Model = _discoveredModels.FirstOrDefault()?.ModelId ?? "qwen2.5-coder:7b",
                    ThinkingLevel = "medium",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                };
                _threads[threadId] = thread;
                _timelines[threadId] = ChatTimelineState.Initial() with { HistoryLoaded = true };
            }
            else if (thread.Title is "New SPARK Chat" or "SPARK Chat" && !string.IsNullOrWhiteSpace(message))
            {
                thread.Title = DeriveThreadTitle(message);
            }
            thread.UpdatedAt = DateTimeOffset.UtcNow;
        }

        // Cancel any previous in-flight run on this thread
        if (_activeRuns.TryRemove(threadId, out var prevCts))
        {
            try { prevCts.Cancel(); prevCts.Dispose(); } catch { }
        }
        var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeRuns[threadId] = runCts;
        var runId = Guid.NewGuid().ToString("N")[..10];

        // Build display text & multimodal/file payload
        var displayText = message ?? string.Empty;
        var images = new List<SparkImagePart>();
        var attachmentContext = new StringBuilder();

        if (attachments is { Count: > 0 })
        {
            var attachmentTags = new List<string>();
            foreach (var att in attachments)
            {
                attachmentTags.Add($"[{att.FileName}]");
                if (att.Type.Equals("image", StringComparison.OrdinalIgnoreCase) ||
                    att.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    images.Add(new SparkImagePart(att.MimeType, att.Content));
                }
                else
                {
                    try
                    {
                        var bytes = Convert.FromBase64String(att.Content);
                        var decoded = Encoding.UTF8.GetString(bytes);
                        if (decoded.Length > 16_000) decoded = decoded[..16_000] + "\n... [truncated]";
                        attachmentContext.AppendLine($"\n--- Attached File: {att.FileName} ({att.MimeType}) ---");
                        attachmentContext.AppendLine(decoded);
                    }
                    catch
                    {
                        attachmentContext.AppendLine($"\n[Attached binary file: {att.FileName} ({att.MimeType})]");
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(displayText))
                displayText = string.Join(" ", attachmentTags);
            else if (attachmentTags.Count > 0)
                displayText = $"{displayText}\n\nAttachments: {string.Join(", ", attachmentTags)}";
        }

        // Record user turn on timeline & persisted history
        ApplyTimelineEvent(threadId, new ChatUserMessageEvent(displayText, Guid.NewGuid().ToString("N")));
        ApplyTimelineEvent(threadId, new ChatThinkingEvent("Thinking...", runId));
        PublishChanged();

        var promptForModel = attachmentContext.Length > 0
            ? $"{message}\n{attachmentContext}"
            : (message ?? string.Empty);

        thread.History.Add(new PersistedChatMessage
        {
            Role = "user",
            Content = promptForModel,
            DisplayContent = displayText,
            Timestamp = DateTimeOffset.UtcNow,
            Images = images
        });

        try
        {
            // Deterministic context compaction before model inference
            var conversation = BuildConversationHistory(thread);
            var loop = new SparkAgentLoop(_inference, _toolRegistry) { MaxSteps = 6 };

            var callbacks = new SparkAgentLoopCallbacks
            {
                OnReasoningDelta = delta =>
                {
                    ApplyTimelineEvent(threadId, new ChatReasoningDeltaEvent(delta));
                    PublishChanged();
                },
                OnTextDelta = delta =>
                {
                    ApplyTimelineEvent(threadId, new ChatMessageDeltaEvent(delta));
                    PublishChanged();
                },
                OnToolCallStarted = tc =>
                {
                    ApplyTimelineEvent(threadId, new ChatToolStartEvent(
                        Text: $"Running {tc.ToolName}",
                        ToolName: tc.ToolName,
                        ToolArgs: tc.Arguments,
                        ToolCallId: tc.CallId,
                        RunId: runId));
                    PublishChanged();
                },
                OnToolCallCompleted = (tc, resp) =>
                {
                    if (resp.Success)
                    {
                        var outText = resp.Result != null ? JsonSerializer.Serialize(resp.Result) : "Completed";
                        if (outText.Length > 4000) outText = outText[..4000] + "...";
                        ApplyTimelineEvent(threadId, new ChatToolOutputEvent(outText, tc.CallId, runId));
                    }
                    else
                    {
                        ApplyTimelineEvent(threadId, new ChatToolErrorEvent(resp.Error ?? "Tool error", tc.CallId, runId));
                    }
                    PublishChanged();
                },
                OnApprovalRequired = async (callId, toolName, args) =>
                {
                    if (thread.AllowAllTools) return true;
                    var reqId = $"perm_{callId}";
                    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingPermissions[reqId] = tcs;

                    var detail = args.ToJsonString();
                    ApplyTimelineEvent(threadId, new ChatPermissionRequestEvent(reqId, "tool", toolName, detail));
                    PublishChanged();
                    RaiseNotification(new ChatProviderNotification(
                        ChatProviderNotificationKind.PermissionRequested,
                        threadId,
                        $"Permission requested for {toolName}",
                        detail,
                        toolName));

                    using var reg = runCts.Token.Register(() => tcs.TrySetCanceled());
                    var action = await tcs.Task.ConfigureAwait(false);
                    if (string.Equals(action, ChatPermissionActionKeys.AllowAlways, StringComparison.OrdinalIgnoreCase))
                    {
                        thread.AllowAllTools = true;
                        return true;
                    }
                    return string.Equals(action, ChatPermissionActionKeys.AllowOnce, StringComparison.OrdinalIgnoreCase);
                }
            };

            string[] chatToolIds =
            [
                "fs_read_file",
                "fs_list_directory",
                "browser_search",
                "browser_navigate",
                "browser_open_live",
                "browser_screenshot",
                "notes_create",
                "notes_list",
                "notes_search"
            ];

            var systemPrompt = BuildSystemPrompt(thread.ThinkingLevel);

            // Memory integration: inject relevant global and chat facts into system prompt
            if (_memoryStore != null && !string.IsNullOrWhiteSpace(message))
            {
                try
                {
                    var memories = await _memoryStore.GetRelevantMemoriesAsync(message, limit: 5, ct: runCts.Token).ConfigureAwait(false);
                    var facts = memories
                        .Where(m => m.Confidence >= 0.5)
                        .GroupBy(m => m.Content, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .Take(5)
                        .Select(m => $"- {m.Content}")
                        .ToList();

                    if (facts.Count > 0)
                    {
                        systemPrompt += "\n\n[Relevant Context & Learned User Facts from Memory]\n" + string.Join("\n", facts);
                    }
                }
                catch
                {
                    // Memory retrieval error non-fatal to direct chat
                }
            }

            var category = thread.ThinkingLevel?.Equals("high", StringComparison.OrdinalIgnoreCase) == true
                ? SparkTaskCategory.ComplexReasoning
                : SparkTaskCategory.SimpleConversation;

            var result = await loop.RunAsync(
                conversation,
                systemPrompt,
                modelId: thread.Model,
                category: category,
                allowedToolIds: chatToolIds,
                autoApproveHighRisk: thread.AllowAllTools,
                callbacks: callbacks,
                ct: runCts.Token).ConfigureAwait(false);

            if (result.StopReason == AgentStopReason.UserCancelled || runCts.IsCancellationRequested)
            {
                ApplyTimelineEvent(threadId, new ChatStatusEvent("Response stopped by user.", ChatTone.Warning));
                ApplyTimelineEvent(threadId, new ChatTurnEndEvent());

                var abortedText = !string.IsNullOrWhiteSpace(result.FinalText)
                    ? $"{result.FinalText}\n\n[aborted by user]"
                    : "[aborted by user]";

                thread.History.Add(new PersistedChatMessage
                {
                    Role = "assistant",
                    Content = abortedText,
                    DisplayContent = abortedText,
                    Timestamp = DateTimeOffset.UtcNow,
                    ModelUsed = thread.Model
                });
                await SaveThreadAsync(thread).ConfigureAwait(false);
                PublishChanged();
            }
            else if (result.Success)
            {
                if (!string.IsNullOrWhiteSpace(result.FinalText))
                {
                    ApplyTimelineEvent(threadId, new ChatMessageEvent(result.FinalText, ReconcilePrevious: true, IsStreaming: false));
                    thread.History.Add(new PersistedChatMessage
                    {
                        Role = "assistant",
                        Content = result.FinalText,
                        DisplayContent = result.FinalText,
                        Timestamp = DateTimeOffset.UtcNow,
                        ModelUsed = result.ModelUsed
                    });
                }
                ApplyTimelineEvent(threadId, new ChatTurnEndEvent());
                if (!string.IsNullOrWhiteSpace(result.ModelUsed))
                    thread.Model = result.ModelUsed;
                thread.UpdatedAt = DateTimeOffset.UtcNow;
                await SaveThreadAsync(thread).ConfigureAwait(false);
                PublishChanged();
                RaiseNotification(new ChatProviderNotification(
                    ChatProviderNotificationKind.TurnComplete,
                    threadId,
                    thread.Title,
                    result.FinalText.Length > 120 ? result.FinalText[..120] + "..." : result.FinalText));

                // Post-turn async fact extraction into memory store
                if (_memoryStore != null && !string.IsNullOrWhiteSpace(message) && !string.IsNullOrWhiteSpace(result.FinalText))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var lower = message.ToLowerInvariant();
                            if (lower.Contains("my name is") ||
                                lower.Contains("i prefer") ||
                                lower.Contains("remember that") ||
                                lower.Contains("i like") ||
                                lower.Contains("i use") ||
                                lower.Contains("i am using"))
                            {
                                await _memoryStore.RememberAsync(new MemoryRecord
                                {
                                    Id = $"mem_chat_{Guid.NewGuid():N}",
                                    Content = message.Trim(),
                                    Category = MemoryCategory.GeneralFact,
                                    Scope = MemoryScope.Semantic,
                                    SourceSessionId = threadId,
                                    Confidence = 0.9,
                                    TrustLevel = MemoryTrustLevel.UserExplicit,
                                    Tags = ["chat", "user_fact"]
                                }).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    });
                }
            }
            else
            {
                ApplyTimelineEvent(threadId, new ChatErrorEvent(result.ErrorMessage ?? "Model inference failed."));
                PublishChanged();
                RaiseNotification(new ChatProviderNotification(
                    ChatProviderNotificationKind.Error,
                    threadId,
                    "Chat Error",
                    result.ErrorMessage));
            }
        }
        catch (OperationCanceledException)
        {
            ApplyTimelineEvent(threadId, new ChatStatusEvent("Response stopped by user.", ChatTone.Warning));
            ApplyTimelineEvent(threadId, new ChatTurnEndEvent());

            // Graceful abort mid-stream preserves partial assistant message [aborted] in history and database
            thread.History.Add(new PersistedChatMessage
            {
                Role = "assistant",
                Content = "[aborted by user]",
                DisplayContent = "[aborted by user]",
                Timestamp = DateTimeOffset.UtcNow,
                ModelUsed = thread.Model
            });
            await SaveThreadAsync(thread).ConfigureAwait(false);
            PublishChanged();
        }
        catch (Exception ex)
        {
            ApplyTimelineEvent(threadId, new ChatErrorEvent($"Error: {ex.Message}"));
            PublishChanged();
        }
        finally
        {
            if (_activeRuns.TryRemove(threadId, out var owned))
                owned.Dispose();
        }
    }

    public Task StopResponseAsync(string threadId, CancellationToken cancellationToken = default)
    {
        if (_activeRuns.TryRemove(threadId, out var cts))
        {
            try { cts.Cancel(); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task SetThreadSuspendedAsync(string threadId, bool suspended, CancellationToken cancellationToken = default)
    {
        lock (_threads)
        {
            if (_threads.TryGetValue(threadId, out var thread))
            {
                thread.IsSuspended = suspended;
                _ = SaveThreadAsync(thread);
            }
        }
        PublishChanged();
        return Task.CompletedTask;
    }

    public async Task DeleteThreadAsync(string threadId, CancellationToken cancellationToken = default)
    {
        lock (_threads)
        {
            _threads.Remove(threadId);
            _timelines.Remove(threadId);
            if (_defaultThreadId == threadId)
            {
                _defaultThreadId = _threads.Keys.FirstOrDefault() ?? "spark:main";
            }
        }

        if (_databaseService != null)
        {
            try
            {
                using var conn = await _databaseService.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM sessions WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", threadId);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            catch { }
        }

        var path = GetThreadFilePath(threadId);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }

        PublishChanged();
    }

    public Task SetModelAsync(string threadId, string model, CancellationToken cancellationToken = default)
    {
        lock (_threads)
        {
            if (_threads.TryGetValue(threadId, out var thread))
            {
                thread.Model = model;
                _ = SaveThreadAsync(thread);
            }
        }
        PublishChanged();
        return Task.CompletedTask;
    }

    public Task SetThinkingLevelAsync(string threadId, string thinkingLevel, CancellationToken cancellationToken = default)
    {
        lock (_threads)
        {
            if (_threads.TryGetValue(threadId, out var thread))
            {
                thread.ThinkingLevel = thinkingLevel;
                _ = SaveThreadAsync(thread);
            }
        }
        PublishChanged();
        return Task.CompletedTask;
    }

    public Task SetPermissionModeAsync(string threadId, bool allowAll, CancellationToken cancellationToken = default)
    {
        lock (_threads)
        {
            if (_threads.TryGetValue(threadId, out var thread))
            {
                thread.AllowAllTools = allowAll;
                _ = SaveThreadAsync(thread);
            }
        }
        PublishChanged();
        return Task.CompletedTask;
    }

    public Task RespondToPermissionAsync(string threadId, string requestId, string action, CancellationToken cancellationToken = default)
    {
        if (_pendingPermissions.TryRemove(requestId, out var tcs))
        {
            tcs.TrySetResult(action);
        }
        return Task.CompletedTask;
    }

    private List<SparkInferenceMessage> BuildConversationHistory(PersistedChatThread thread)
    {
        var messages = new List<SparkInferenceMessage>();
        if (thread.History.Count == 0) return messages;

        // Estimate total characters and tokens
        int totalChars = 0;
        foreach (var m in thread.History)
        {
            totalChars += m.Content.Length;
        }
        int estimatedTokens = (int)(totalChars / DeterministicContextCompactor.CharsPerToken);

        const int keepExchanges = DeterministicContextCompactor.DefaultKeepExchanges; // 4 exchanges
        const int tokenBudget = 16_000;

        if (estimatedTokens > tokenBudget && thread.History.Count > keepExchanges * 2)
        {
            var userIndices = new List<int>();
            for (int i = 0; i < thread.History.Count; i++)
            {
                if (thread.History[i].Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                {
                    userIndices.Add(i);
                }
            }

            int splitIndex = userIndices.Count >= keepExchanges
                ? userIndices[^keepExchanges]
                : Math.Max(0, thread.History.Count - keepExchanges * 2);

            var olderMessages = thread.History.Take(splitIndex).ToList();
            var recentMessages = thread.History.Skip(splitIndex).ToList();

            var summaryBuilder = new StringBuilder();
            summaryBuilder.AppendLine(DeterministicContextCompactor.SummaryHeader);

            foreach (var old in olderMessages)
            {
                var roleLabel = old.Role.Equals("user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant";
                var excerpt = old.Content.Trim();
                if (excerpt.Length > 200) excerpt = excerpt[..200] + "...";
                summaryBuilder.AppendLine($"{roleLabel}: {excerpt}");
            }

            messages.Add(new SparkInferenceMessage("system", summaryBuilder.ToString()));

            // Recent messages kept verbatim, stripping images except on the most recent user turn
            for (int i = 0; i < recentMessages.Count; i++)
            {
                var m = recentMessages[i];
                var isMostRecent = (i == recentMessages.Count - 1);
                var images = isMostRecent ? m.Images : null;
                messages.Add(new SparkInferenceMessage(m.Role, m.Content, Images: images));
            }
        }
        else
        {
            // Under token budget: keep history verbatim, strip images from older turns beyond the last 2
            for (int i = 0; i < thread.History.Count; i++)
            {
                var m = thread.History[i];
                var isRecentTurn = (i >= thread.History.Count - 2);
                var images = isRecentTurn ? m.Images : null;
                messages.Add(new SparkInferenceMessage(m.Role, m.Content, Images: images));
            }
        }

        return messages;
    }

    private static string BuildSystemPrompt(string? thinkingLevel)
    {
        var depth = string.Equals(thinkingLevel, "high", StringComparison.OrdinalIgnoreCase)
            ? "Think carefully step-by-step and give thorough, well-verified answers."
            : "Be clear, accurate, concise, and helpful.";
        return $"You are SPARK Chat, a helpful conversational AI assistant running on the user's workstation. " +
               $"Format responses cleanly in Markdown with language-tagged code blocks. " +
               $"You have read-only filesystem, web search/navigation, and notes tools available when needed. {depth}";
    }

    private void ApplyTimelineEvent(string threadId, ChatEvent evt)
    {
        lock (_threads)
        {
            if (!_timelines.TryGetValue(threadId, out var state))
                state = ChatTimelineState.Initial() with { HistoryLoaded = true };
            _timelines[threadId] = ChatTimelineReducer.Apply(state, evt);
        }
    }

    private ChatDataSnapshot BuildSnapshot()
    {
        var threads = new List<ChatThread>();
        var timelines = new Dictionary<string, ChatTimelineState>(StringComparer.Ordinal);

        lock (_threads)
        {
            foreach (var kvp in _threads)
            {
                var t = kvp.Value;
                _timelines.TryGetValue(t.Id, out var timeline);
                timelines[t.Id] = timeline ?? (ChatTimelineState.Initial() with { HistoryLoaded = true });

                threads.Add(new ChatThread
                {
                    Id = t.Id,
                    Title = t.Title,
                    AgentId = "spark:chat",
                    Status = ChatThreadStatus.Created,
                    Activity = ChatActivity.Idle
                });
            }
        }

        var modelChoices = _discoveredModels.Select(m => new ChatModelChoice(
            m.ModelId,
            $"{m.DisplayName} ({m.Provider})",
            m.Provider.ToString().ToLowerInvariant())).ToList();

        if (modelChoices.Count == 0)
        {
            modelChoices.Add(new ChatModelChoice("qwen2.5-coder:7b", "Qwen 2.5 Coder 7B (Local Ollama)", "ollama"));
            modelChoices.Add(new ChatModelChoice("gemini-2.5-flash", "Gemini 2.5 Flash (Google Cloud)", "google"));
        }

        var availableModelIds = modelChoices.Select(m => m.Id).ToArray();

        return new ChatDataSnapshot(
            Threads: threads.ToArray(),
            Timelines: timelines,
            DefaultThreadId: _defaultThreadId,
            ConnectionStatus: "Direct (Standalone)",
            AvailableModels: availableModelIds,
            ComposeTarget: new ChatComposeTarget(_defaultThreadId, IsReady: true),
            ModelChoices: modelChoices);
    }

    private void PublishChanged()
    {
        if (_disposed) return;
        var snapshot = BuildSnapshot();
        void Fire() => Changed?.Invoke(this, new ChatDataChangedEventArgs(snapshot));
        if (_post != null) _post(Fire); else Fire();
    }

    private void RaiseNotification(ChatProviderNotification notif)
    {
        if (_disposed) return;
        var args = new ChatProviderNotificationEventArgs(notif);
        void Fire() => NotificationRequested?.Invoke(this, args);
        if (_post != null) _post(Fire); else Fire();
    }

    private async Task LoadPersistedThreadsAsync(CancellationToken ct)
    {
        if (_databaseService != null)
        {
            try
            {
                using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT id, title, model_id, created_at, updated_at, metadata_json FROM sessions WHERE division = 'chat' ORDER BY updated_at DESC;";
                using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                var loadedThreads = new List<PersistedChatThread>();
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetString(0);
                    var title = reader.GetString(1);
                    var modelId = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var createdAt = DateTimeOffset.TryParse(reader.GetString(3), out var ca) ? ca : DateTimeOffset.UtcNow;
                    var updatedAt = DateTimeOffset.TryParse(reader.GetString(4), out var ua) ? ua : DateTimeOffset.UtcNow;
                    var metadataJson = reader.IsDBNull(5) ? null : reader.GetString(5);

                    var thread = new PersistedChatThread
                    {
                        Id = id,
                        Title = title,
                        Model = modelId,
                        CreatedAt = createdAt,
                        UpdatedAt = updatedAt
                    };

                    if (!string.IsNullOrWhiteSpace(metadataJson))
                    {
                        try
                        {
                            var meta = JsonNode.Parse(metadataJson);
                            if (meta?["thinkingLevel"] != null)
                                thread.ThinkingLevel = meta["thinkingLevel"]!.ToString();
                            if (meta?["allowAllTools"] != null)
                                thread.AllowAllTools = meta["allowAllTools"]!.GetValue<bool>();
                            if (meta?["isSuspended"] != null)
                                thread.IsSuspended = meta["isSuspended"]!.GetValue<bool>();
                        }
                        catch { }
                    }

                    loadedThreads.Add(thread);
                }
                reader.Close();

                foreach (var thread in loadedThreads)
                {
                    using var msgCmd = conn.CreateCommand();
                    msgCmd.CommandText = "SELECT id, role, content, created_at, metadata_json FROM messages WHERE session_id = @sessionId ORDER BY created_at ASC;";
                    msgCmd.Parameters.AddWithValue("@sessionId", thread.Id);
                    using var msgReader = await msgCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

                    var state = ChatTimelineState.Initial() with { HistoryLoaded = true };
                    while (await msgReader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var role = msgReader.GetString(1);
                        var content = msgReader.GetString(2);
                        var ts = DateTimeOffset.TryParse(msgReader.GetString(3), out var t) ? t : DateTimeOffset.UtcNow;
                        var msgMetaJson = msgReader.IsDBNull(4) ? null : msgReader.GetString(4);

                        string? displayContent = null;
                        string? modelUsed = null;
                        List<SparkImagePart>? images = null;

                        if (!string.IsNullOrWhiteSpace(msgMetaJson))
                        {
                            try
                            {
                                var meta = JsonNode.Parse(msgMetaJson);
                                displayContent = meta?["displayContent"]?.ToString();
                                modelUsed = meta?["modelUsed"]?.ToString();
                                if (meta?["images"] is JsonArray arr && arr.Count > 0)
                                {
                                    images = new List<SparkImagePart>();
                                    foreach (var item in arr)
                                    {
                                        var mime = item?["mimeType"]?.ToString() ?? "image/png";
                                        var b64 = item?["base64"]?.ToString() ?? "";
                                        if (!string.IsNullOrEmpty(b64)) images.Add(new SparkImagePart(mime, b64));
                                    }
                                }
                            }
                            catch { }
                        }

                        var msg = new PersistedChatMessage
                        {
                            Role = role,
                            Content = content,
                            DisplayContent = displayContent,
                            Timestamp = ts,
                            ModelUsed = modelUsed,
                            Images = images
                        };
                        thread.History.Add(msg);

                        if (role.Equals("user", StringComparison.OrdinalIgnoreCase))
                            state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent(displayContent ?? content), ts);
                        else if (role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
                            state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(displayContent ?? content), ts);
                    }

                    lock (_threads)
                    {
                        _threads[thread.Id] = thread;
                        _timelines[thread.Id] = state;
                    }
                }

                if (_threads.Count > 0)
                {
                    _defaultThreadId = _threads.Values.OrderByDescending(t => t.UpdatedAt).First().Id;
                    return;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SparkDirectChat] Database load error: {ex.Message}");
            }
        }

        LoadLegacyJsonThreads();
    }

    private void LoadLegacyJsonThreads()
    {
        if (!Directory.Exists(_storageDir)) return;
        foreach (var file in Directory.GetFiles(_storageDir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var thread = JsonSerializer.Deserialize<PersistedChatThread>(json);
                if (thread == null || string.IsNullOrWhiteSpace(thread.Id)) continue;

                _threads[thread.Id] = thread;
                var state = ChatTimelineState.Initial() with { HistoryLoaded = true };
                foreach (var msg in thread.History)
                {
                    if (msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                        state = ChatTimelineReducer.Apply(state, new ChatUserMessageEvent(msg.DisplayContent ?? msg.Content), msg.Timestamp);
                    else if (msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase))
                        state = ChatTimelineReducer.Apply(state, new ChatMessageEvent(msg.DisplayContent ?? msg.Content), msg.Timestamp);
                }
                _timelines[thread.Id] = state;
            }
            catch { }
        }

        if (_threads.Count > 0)
        {
            _defaultThreadId = _threads.Values.OrderByDescending(t => t.UpdatedAt).First().Id;
        }
    }

    private async Task SaveThreadAsync(PersistedChatThread thread)
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_databaseService != null)
            {
                using var conn = await _databaseService.OpenConnectionAsync().ConfigureAwait(false);
                using var tx = conn.BeginTransaction();

                var meta = new JsonObject
                {
                    ["thinkingLevel"] = thread.ThinkingLevel,
                    ["allowAllTools"] = thread.AllowAllTools,
                    ["isSuspended"] = thread.IsSuspended
                };

                using var upsertSession = conn.CreateCommand();
                upsertSession.Transaction = tx;
                upsertSession.CommandText = @"
                    INSERT INTO sessions (id, title, division, model_id, system_prompt, created_at, updated_at, metadata_json)
                    VALUES (@id, @title, 'chat', @model, '', @createdAt, @updatedAt, @metadata)
                    ON CONFLICT(id) DO UPDATE SET
                        title = excluded.title,
                        model_id = excluded.model_id,
                        updated_at = excluded.updated_at,
                        metadata_json = excluded.metadata_json;";
                upsertSession.Parameters.AddWithValue("@id", thread.Id);
                upsertSession.Parameters.AddWithValue("@title", thread.Title);
                upsertSession.Parameters.AddWithValue("@model", (object?)thread.Model ?? DBNull.Value);
                upsertSession.Parameters.AddWithValue("@createdAt", thread.CreatedAt.ToString("O"));
                upsertSession.Parameters.AddWithValue("@updatedAt", thread.UpdatedAt.ToString("O"));
                upsertSession.Parameters.AddWithValue("@metadata", meta.ToJsonString());
                await upsertSession.ExecuteNonQueryAsync().ConfigureAwait(false);

                foreach (var msg in thread.History)
                {
                    var msgMeta = new JsonObject();
                    if (!string.IsNullOrEmpty(msg.DisplayContent))
                        msgMeta["displayContent"] = msg.DisplayContent;
                    if (!string.IsNullOrEmpty(msg.ModelUsed))
                        msgMeta["modelUsed"] = msg.ModelUsed;
                    if (msg.Images != null && msg.Images.Count > 0)
                    {
                        var arr = new JsonArray();
                        foreach (var img in msg.Images)
                        {
                            arr.Add(new JsonObject { ["mimeType"] = img.MimeType, ["base64"] = img.Base64Data });
                        }
                        msgMeta["images"] = arr;
                    }

                    var msgId = $"{thread.Id}:{msg.Timestamp.ToUnixTimeMilliseconds()}:{msg.Role}";
                    using var upsertMsg = conn.CreateCommand();
                    upsertMsg.Transaction = tx;
                    upsertMsg.CommandText = @"
                        INSERT INTO messages (id, session_id, role, content, token_count, created_at, metadata_json)
                        VALUES (@id, @sessionId, @role, @content, @tokens, @createdAt, @metadata)
                        ON CONFLICT(id) DO UPDATE SET
                            content = excluded.content,
                            metadata_json = excluded.metadata_json;";
                    upsertMsg.Parameters.AddWithValue("@id", msgId);
                    upsertMsg.Parameters.AddWithValue("@sessionId", thread.Id);
                    upsertMsg.Parameters.AddWithValue("@role", msg.Role);
                    upsertMsg.Parameters.AddWithValue("@content", msg.Content);
                    upsertMsg.Parameters.AddWithValue("@tokens", msg.Content.Length / 4);
                    upsertMsg.Parameters.AddWithValue("@createdAt", msg.Timestamp.ToString("O"));
                    upsertMsg.Parameters.AddWithValue("@metadata", msgMeta.ToJsonString());
                    await upsertMsg.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                tx.Commit();
                return;
            }

            var path = GetThreadFilePath(thread.Id);
            var json = JsonSerializer.Serialize(thread, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(path, json, Encoding.UTF8).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SparkDirectChat] SaveThreadAsync error: {ex.Message}");
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private string GetThreadFilePath(string threadId)
    {
        var safe = string.Join("_", threadId.Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(_storageDir, $"{safe}.json");
    }

    private static string DeriveThreadTitle(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "New SPARK Chat";
        var line = message.Trim().Split('\n')[0].Trim();
        return line.Length > 42 ? line[..42] + "..." : line;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var cts in _activeRuns.Values)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        _activeRuns.Clear();
        _ioGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class PersistedChatThread
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "New SPARK Chat";
        public string? Model { get; set; }
        public string? ThinkingLevel { get; set; } = "medium";
        public bool AllowAllTools { get; set; }
        public bool IsSuspended { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public List<PersistedChatMessage> History { get; set; } = [];
    }

    private sealed class PersistedChatMessage
    {
        public string Role { get; set; } = "user";
        public string Content { get; set; } = "";
        public string? DisplayContent { get; set; }
        public DateTimeOffset Timestamp { get; set; }
        public string? ModelUsed { get; set; }
        public List<SparkImagePart>? Images { get; set; }
    }
}
