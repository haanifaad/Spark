using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.Inference;

public sealed record SparkImagePart(string MimeType, string Base64Data);

public sealed record SparkToolCallRequest(string CallId, string ToolName, JsonObject Arguments);

public sealed record SparkInferenceMessage(
    string Role,
    string Content,
    IReadOnlyList<SparkImagePart>? Images = null,
    IReadOnlyList<SparkToolCallRequest>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record SparkInferenceToolSpec(
    string Name,
    string Description,
    JsonObject ParametersSchema);

public sealed record SparkInferenceRequest
{
    public required IReadOnlyList<SparkInferenceMessage> Messages { get; init; }
    public string? SystemPrompt { get; init; }
    public string? ModelId { get; init; }
    public SparkTaskCategory TaskCategory { get; init; } = SparkTaskCategory.SimpleConversation;
    public SparkModelPrivacyMode PrivacyMode { get; init; } = SparkModelPrivacyMode.PreferLocal;
    public bool ContainsSensitiveLocalData { get; init; }
    public double Temperature { get; init; } = 0.4;
    public int MaxTokens { get; init; } = 4096;
    public int TimeoutMs { get; init; } = 120_000;
    public IReadOnlyList<SparkInferenceToolSpec>? Tools { get; init; }
}

public sealed record SparkStreamEvent
{
    public string? TextDelta { get; init; }
    public string? ReasoningDelta { get; init; }
    public SparkToolCallRequest? ToolCall { get; init; }
    public bool IsCompleted { get; init; }
    public string? ModelUsed { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record SparkInferenceCompletionResult
{
    public required bool Success { get; init; }
    public required string Content { get; init; }
    public string? Reasoning { get; init; }
    public required string ModelUsed { get; init; }
    public SparkModelProvider Provider { get; init; }
    public IReadOnlyList<SparkToolCallRequest> ToolCalls { get; init; } = Array.Empty<SparkToolCallRequest>();
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public string? ErrorMessage { get; init; }
}

public interface ISparkInferenceEngine
{
    Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default);

    IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
        SparkInferenceRequest request,
        CancellationToken ct = default);

    Task<SparkInferenceCompletionResult> CompleteChatAsync(
        SparkInferenceRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Unified multi-provider inference engine for SPARK.
/// Executes real streaming and non-streaming requests across local Ollama, Google Gemini,
/// OpenAI, and Anthropic endpoints using ISparkModelRouter and DPAPI credentials.
/// </summary>
public sealed class SparkInferenceEngine : ISparkInferenceEngine, IDisposable
{
    private readonly ISparkModelRouter _router;
    private readonly SparkCredentialVault _vault;
    private readonly HttpClient _httpClient;
    private readonly Uri _ollamaEndpoint;
    private readonly bool _ownsHttpClient;

    public SparkInferenceEngine(
        ISparkModelRouter? router = null,
        SparkCredentialVault? vault = null,
        HttpClient? httpClient = null,
        Uri? ollamaEndpoint = null)
    {
        _router = router ?? new SparkModelRouter();
        _vault = vault ?? SparkCredentialVault.Default;
        _ollamaEndpoint = ollamaEndpoint ?? OllamaInferenceBackend.DefaultEndpoint;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default)
    {
        var results = new List<SparkModelDescriptor>();

        // 1. Discover live Ollama local models
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            using var ollama = new OllamaInferenceBackend();
            var localModels = await ollama.ListModelsAsync(timeoutCts.Token).ConfigureAwait(false);
            foreach (var m in localModels)
            {
                var caps = ModelCapability.General | ModelCapability.LocalInference | ModelCapability.FastResponse;
                if (m.Name.Contains("coder", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("code", StringComparison.OrdinalIgnoreCase))
                    caps |= ModelCapability.Coding | ModelCapability.ToolCalling;
                if (m.Name.Contains("llava", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("vl", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("vision", StringComparison.OrdinalIgnoreCase))
                    caps |= ModelCapability.Vision | ModelCapability.Multimodal;
                if (m.Name.Contains("r1", StringComparison.OrdinalIgnoreCase) || m.Name.Contains("qwen", StringComparison.OrdinalIgnoreCase))
                    caps |= ModelCapability.Reasoning | ModelCapability.ToolCalling;

                var desc = new SparkModelDescriptor
                {
                    ModelId = m.Name,
                    DisplayName = $"Ollama: {m.Name}",
                    Provider = SparkModelProvider.Ollama,
                    IsLocal = true,
                    IsAvailable = true,
                    ContextWindowTokens = 32_768,
                    Capabilities = caps,
                    CostPer1kTokens = 0.0m,
                    AverageLatencyMs = 200,
                    PriorityWeight = 1.25
                };
                _router.RegisterModel(desc);
                results.Add(desc);
            }
        }
        catch
        {
            // Ollama not running or unreachable; still return registered router models
        }

        // 2. Expose cloud models whose credentials exist (or from router)
        if (_vault.HasApiKey("google"))
        {
            results.Add(EnsureCloudRegistered("gemini-2.5-flash", "Gemini 2.5 Flash", SparkModelProvider.Google,
                ModelCapability.General | ModelCapability.Coding | ModelCapability.Vision | ModelCapability.Multimodal | ModelCapability.ToolCalling | ModelCapability.FastResponse | ModelCapability.LongContext, 1_000_000));
            results.Add(EnsureCloudRegistered("gemini-2.5-pro", "Gemini 2.5 Pro", SparkModelProvider.Google,
                ModelCapability.General | ModelCapability.Coding | ModelCapability.Reasoning | ModelCapability.Vision | ModelCapability.Multimodal | ModelCapability.ToolCalling | ModelCapability.LongContext, 1_000_000));
        }

        if (_vault.HasApiKey("openai"))
        {
            results.Add(EnsureCloudRegistered("gpt-4o", "OpenAI GPT-4o", SparkModelProvider.OpenAI,
                ModelCapability.General | ModelCapability.Coding | ModelCapability.Vision | ModelCapability.Multimodal | ModelCapability.ToolCalling | ModelCapability.LongContext, 128_000));
        }

        if (_vault.HasApiKey("anthropic"))
        {
            results.Add(EnsureCloudRegistered("claude-3-7-sonnet-latest", "Claude 3.7 Sonnet", SparkModelProvider.Anthropic,
                ModelCapability.General | ModelCapability.Coding | ModelCapability.Reasoning | ModelCapability.Vision | ModelCapability.ToolCalling | ModelCapability.LongContext, 200_000));
        }

        if (results.Count == 0)
        {
            results.AddRange(_router.ListModels(availableOnly: true));
        }

        return results
            .GroupBy(m => m.ModelId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private SparkModelDescriptor EnsureCloudRegistered(string id, string name, SparkModelProvider provider, ModelCapability caps, int ctx)
    {
        var desc = new SparkModelDescriptor
        {
            ModelId = id,
            DisplayName = name,
            Provider = provider,
            IsLocal = false,
            IsAvailable = true,
            ContextWindowTokens = ctx,
            Capabilities = caps,
            PriorityWeight = 1.1
        };
        _router.RegisterModel(desc);
        return desc;
    }

    public async Task<SparkInferenceCompletionResult> CompleteChatAsync(
        SparkInferenceRequest request,
        CancellationToken ct = default)
    {
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var toolCalls = new List<SparkToolCallRequest>();
        string modelUsed = request.ModelId ?? string.Empty;
        int inputTokens = 0;
        int outputTokens = 0;
        string? error = null;

        await foreach (var ev in StreamChatAsync(request, ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(ev.TextDelta)) text.Append(ev.TextDelta);
            if (!string.IsNullOrEmpty(ev.ReasoningDelta)) reasoning.Append(ev.ReasoningDelta);
            if (ev.ToolCall != null) toolCalls.Add(ev.ToolCall);
            if (!string.IsNullOrEmpty(ev.ModelUsed)) modelUsed = ev.ModelUsed;
            if (ev.InputTokens.HasValue) inputTokens = ev.InputTokens.Value;
            if (ev.OutputTokens.HasValue) outputTokens = ev.OutputTokens.Value;
            if (!string.IsNullOrEmpty(ev.ErrorMessage)) error = ev.ErrorMessage;
        }

        return new SparkInferenceCompletionResult
        {
            Success = string.IsNullOrEmpty(error),
            Content = text.ToString(),
            Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null,
            ModelUsed = modelUsed,
            Provider = ResolveProviderFromModelId(modelUsed),
            ToolCalls = toolCalls,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            ErrorMessage = error
        };
    }

    public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
        SparkInferenceRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var candidates = await ResolveCandidateModelsAsync(request, ct).ConfigureAwait(false);
        string? lastError = null;

        foreach (var candidate in candidates)
        {
            if (!candidate.IsLocal && !HasCredentialsForProvider(candidate.Provider))
            {
                lastError = $"No API key configured for {candidate.Provider} ({candidate.ModelId}).";
                continue;
            }

            bool emittedAnyContent = false;
            string? streamFailure = null;
            var events = new List<SparkStreamEvent>();

            IAsyncEnumerable<SparkStreamEvent> stream = candidate.Provider switch
            {
                SparkModelProvider.Ollama => StreamOllamaAsync(candidate.ModelId, request, ct),
                SparkModelProvider.Google => StreamGeminiAsync(candidate.ModelId, request, ct),
                SparkModelProvider.OpenAI => StreamOpenAiAsync(candidate.ModelId, request, ct),
                SparkModelProvider.Anthropic => StreamAnthropicAsync(candidate.ModelId, request, ct),
                _ => StreamOllamaAsync(candidate.ModelId, request, ct)
            };

            var enumerator = stream.GetAsyncEnumerator(ct);
            try
            {
                while (true)
                {
                    SparkStreamEvent current;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                            break;
                        current = enumerator.Current;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        streamFailure = ex.Message;
                        break;
                    }

                    if (!string.IsNullOrEmpty(current.ErrorMessage))
                    {
                        streamFailure = current.ErrorMessage;
                        break;
                    }

                    if (!string.IsNullOrEmpty(current.TextDelta) ||
                        !string.IsNullOrEmpty(current.ReasoningDelta) ||
                        current.ToolCall != null)
                    {
                        emittedAnyContent = true;
                    }

                    events.Add(current);
                    if (emittedAnyContent)
                    {
                        // Flush already-collected buffered events immediately once stream starts cleanly
                        foreach (var ev in events)
                            yield return ev;
                        events.Clear();
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var ev in events)
            {
                yield return ev;
            }

            if (streamFailure == null)
            {
                yield break;
            }

            lastError = $"{candidate.DisplayName}: {streamFailure}";
            if (emittedAnyContent)
            {
                // Already streamed partial tokens from this provider; report error rather than mixing two models mid-reply
                yield return new SparkStreamEvent { ErrorMessage = lastError, IsCompleted = true, ModelUsed = candidate.ModelId };
                yield break;
            }
        }

        yield return new SparkStreamEvent
        {
            ErrorMessage = lastError ?? "No available AI model could complete the request. Start Ollama or configure a cloud API key in Settings.",
            IsCompleted = true,
            ModelUsed = request.ModelId ?? "none"
        };
    }

    private static bool IsAutoOrLocalAlias(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return true;
        var m = modelId.Trim();
        return m.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
               m.StartsWith("auto ", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("spark-auto", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("spark-local-default", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("local/ollama", StringComparison.OrdinalIgnoreCase) ||
               m.Equals("local", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<SparkModelDescriptor>> ResolveCandidateModelsAsync(SparkInferenceRequest request, CancellationToken ct)
    {
        var list = new List<SparkModelDescriptor>();
        var isExplicitSpecificModel = !IsAutoOrLocalAlias(request.ModelId);

        if (isExplicitSpecificModel && !string.IsNullOrWhiteSpace(request.ModelId))
        {
            var normalizedId = request.ModelId.StartsWith("ollama/", StringComparison.OrdinalIgnoreCase)
                ? request.ModelId["ollama/".Length..]
                : request.ModelId;
            var exact = _router.GetModel(normalizedId) ?? _router.GetModel(request.ModelId);
            if (exact != null)
            {
                if (request.ContainsSensitiveLocalData && !exact.IsLocal)
                    throw new InvalidOperationException($"Privacy policy blocked cloud model '{exact.DisplayName}' for sensitive local data.");
                list.Add(exact);
            }
            else
            {
                var provider = ResolveProviderFromModelId(normalizedId);
                var isLocal = provider == SparkModelProvider.Ollama;
                if (request.ContainsSensitiveLocalData && !isLocal)
                    throw new InvalidOperationException($"Privacy policy blocked cloud model '{request.ModelId}' for sensitive local data.");
                list.Add(new SparkModelDescriptor
                {
                    ModelId = normalizedId,
                    DisplayName = normalizedId,
                    Provider = provider,
                    IsLocal = isLocal
                });
            }

            // Respect explicit manual model choice without silently cross-provider falling back on failure.
            return list;
        }

        try
        {
            var routingReq = new SparkRoutingRequest
            {
                TaskCategory = request.TaskCategory,
                PrivacyMode = request.PrivacyMode,
                ContainsSensitiveLocalData = request.ContainsSensitiveLocalData,
                UserManualModelOverride = null
            };
            var decision = _router.Route(routingReq);
            if (!list.Any(m => string.Equals(m.ModelId, decision.SelectedModel.ModelId, StringComparison.OrdinalIgnoreCase)))
                list.Add(decision.SelectedModel);
            foreach (var fb in decision.FallbackChain)
            {
                if (!list.Any(m => string.Equals(m.ModelId, fb.ModelId, StringComparison.OrdinalIgnoreCase)))
                    list.Add(fb);
            }
        }
        catch when (list.Count > 0)
        {
            // Manual model already resolved
        }

        // Ensure discovered Ollama models are included as fallback when local is allowed
        if (list.Count == 0 || list.All(m => m.IsLocal || !HasCredentialsForProvider(m.Provider)))
        {
            var discovered = await DiscoverAvailableModelsAsync(ct).ConfigureAwait(false);
            foreach (var d in discovered)
            {
                if (request.ContainsSensitiveLocalData && !d.IsLocal) continue;
                if (request.PrivacyMode == SparkModelPrivacyMode.StrictLocalOnly && !d.IsLocal) continue;
                if (!list.Any(m => string.Equals(m.ModelId, d.ModelId, StringComparison.OrdinalIgnoreCase)))
                    list.Add(d);
            }
        }

        return list;
    }

    private bool HasCredentialsForProvider(SparkModelProvider provider) => provider switch
    {
        SparkModelProvider.Ollama => true,
        SparkModelProvider.Google => _vault.HasApiKey("google"),
        SparkModelProvider.OpenAI => _vault.HasApiKey("openai"),
        SparkModelProvider.Anthropic => _vault.HasApiKey("anthropic"),
        _ => false
    };

    private static SparkModelProvider ResolveProviderFromModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return SparkModelProvider.Ollama;
        var m = modelId.ToLowerInvariant();
        if (m.Contains("gemini") || m == "spark-cloud-fast") return SparkModelProvider.Google;
        if (m.Contains("claude") || m == "spark-cloud-reasoning") return SparkModelProvider.Anthropic;
        if (m.Contains("gpt-") || m.StartsWith("o1") || m.StartsWith("o3") || m == "spark-cloud-vision") return SparkModelProvider.OpenAI;
        return SparkModelProvider.Ollama;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 1. OLLAMA STREAMING (/api/chat)
    // ════════════════════════════════════════════════════════════════════════
    private async IAsyncEnumerable<SparkStreamEvent> StreamOllamaAsync(
        string requestedModel,
        SparkInferenceRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var modelName = await ResolveOllamaModelNameAsync(requestedModel, ct).ConfigureAwait(false);
        var messages = new JsonArray();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt });
        }

        foreach (var msg in request.Messages)
        {
            var obj = new JsonObject
            {
                ["role"] = msg.Role,
                ["content"] = msg.Content
            };
            if (msg.Images is { Count: > 0 })
            {
                var imgs = new JsonArray();
                foreach (var img in msg.Images) imgs.Add(img.Base64Data);
                obj["images"] = imgs;
            }
            if (msg.ToolCalls is { Count: > 0 })
            {
                var tcs = new JsonArray();
                foreach (var tc in msg.ToolCalls)
                {
                    tcs.Add(new JsonObject
                    {
                        ["function"] = new JsonObject
                        {
                            ["name"] = tc.ToolName,
                            ["arguments"] = tc.Arguments.DeepClone()
                        }
                    });
                }
                obj["tool_calls"] = tcs;
            }
            messages.Add(obj);
        }

        var payload = new JsonObject
        {
            ["model"] = modelName,
            ["messages"] = messages,
            ["stream"] = true,
            ["options"] = new JsonObject
            {
                ["temperature"] = request.Temperature,
                ["num_predict"] = request.MaxTokens
            }
        };

        if (request.Tools is { Count: > 0 })
        {
            var toolsArr = new JsonArray();
            foreach (var t in request.Tools)
            {
                toolsArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = t.ParametersSchema.DeepClone()
                    }
                });
            }
            payload["tools"] = toolsArr;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(request.TimeoutMs);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, new Uri(_ollamaEndpoint, "api/chat"))
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };

        using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException($"Ollama HTTP {(int)resp.StatusCode}: {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
        {
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;

            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
                {
                    yield return new SparkStreamEvent { ErrorMessage = errProp.GetString(), IsCompleted = true, ModelUsed = modelName };
                    yield break;
                }

                if (root.TryGetProperty("message", out var msgElem) && msgElem.ValueKind == JsonValueKind.Object)
                {
                    if (msgElem.TryGetProperty("thinking", out var thinkProp) && thinkProp.ValueKind == JsonValueKind.String)
                    {
                        var rDelta = thinkProp.GetString();
                        if (!string.IsNullOrEmpty(rDelta))
                            yield return new SparkStreamEvent { ReasoningDelta = rDelta, ModelUsed = modelName };
                    }

                    if (msgElem.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                    {
                        var delta = contentProp.GetString();
                        if (!string.IsNullOrEmpty(delta))
                            yield return new SparkStreamEvent { TextDelta = delta, ModelUsed = modelName };
                    }

                    if (msgElem.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in tcProp.EnumerateArray())
                        {
                            if (tc.TryGetProperty("function", out var fn))
                            {
                                var fnName = fn.GetProperty("name").GetString() ?? "";
                                JsonObject argsObj = new();
                                if (fn.TryGetProperty("arguments", out var argsEl))
                                {
                                    argsObj = argsEl.ValueKind == JsonValueKind.Object
                                        ? JsonNode.Parse(argsEl.GetRawText()) as JsonObject ?? new JsonObject()
                                        : argsEl.ValueKind == JsonValueKind.String && JsonNode.Parse(argsEl.GetString()!) is JsonObject parsed
                                            ? parsed
                                            : new JsonObject();
                                }
                                yield return new SparkStreamEvent
                                {
                                    ToolCall = new SparkToolCallRequest(Guid.NewGuid().ToString("N")[..8], fnName, argsObj),
                                    ModelUsed = modelName
                                };
                            }
                        }
                    }
                }

                if (root.TryGetProperty("done", out var doneProp) && doneProp.ValueKind == JsonValueKind.True)
                {
                    int? inTok = root.TryGetProperty("prompt_eval_count", out var p) && p.TryGetInt32(out var pi) ? pi : null;
                    int? outTok = root.TryGetProperty("eval_count", out var e) && e.TryGetInt32(out var ei) ? ei : null;
                    yield return new SparkStreamEvent
                    {
                        IsCompleted = true,
                        ModelUsed = modelName,
                        InputTokens = inTok,
                        OutputTokens = outTok
                    };
                    yield break;
                }
            }
            finally
            {
                doc?.Dispose();
            }
        }
    }

    private async Task<string> ResolveOllamaModelNameAsync(string requestedModel, CancellationToken ct)
    {
        using var ollama = _ollamaEndpoint == OllamaInferenceBackend.DefaultEndpoint
            ? new OllamaInferenceBackend()
            : new OllamaInferenceBackend(
                new SocketsHttpHandler
                {
                    UseProxy = false,
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(3),
                },
                _ollamaEndpoint);
        var models = await ollama.ListModelsAsync(ct).ConfigureAwait(false);
        if (models.Count == 0)
            throw new InvalidOperationException("No local Ollama models found. Install one with 'ollama pull qwen2.5-coder:7b'.");

        var normalized = requestedModel.StartsWith("ollama/", StringComparison.OrdinalIgnoreCase)
            ? requestedModel["ollama/".Length..]
            : requestedModel;

        if (!IsAutoOrLocalAlias(normalized))
        {
            var exact = models.FirstOrDefault(m => string.Equals(m.Name, normalized, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact.Name;

            var prefix = models.FirstOrDefault(m => m.Name.StartsWith(normalized.Split(':')[0], StringComparison.OrdinalIgnoreCase));
            if (prefix != null) return prefix.Name;

            throw new InvalidOperationException(
                $"Requested local Ollama model '{normalized}' is not installed. Installed models: {string.Join(", ", models.Select(m => m.Name))}");
        }

        return models[0].Name;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 2. GOOGLE GEMINI STREAMING (streamGenerateContent?alt=sse)
    // ════════════════════════════════════════════════════════════════════════
    private async IAsyncEnumerable<SparkStreamEvent> StreamGeminiAsync(
        string requestedModel,
        SparkInferenceRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var apiKey = _vault.GetApiKey("google")
            ?? throw new InvalidOperationException("Google Gemini API key is not configured.");

        var strippedModel = requestedModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? requestedModel["models/".Length..]
            : requestedModel;
        var model = strippedModel switch
        {
            "spark-cloud-fast" => "gemini-2.5-flash",
            _ => strippedModel
        };

        var contents = new JsonArray();
        foreach (var msg in request.Messages)
        {
            if (msg.Role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                var fnResp = new JsonObject
                {
                    ["name"] = msg.ToolName ?? "tool",
                    ["response"] = new JsonObject { ["result"] = msg.Content }
                };
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray { new JsonObject { ["functionResponse"] = fnResp } }
                });
                continue;
            }

            var role = msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "model" : "user";
            var parts = new JsonArray();
            if (!string.IsNullOrEmpty(msg.Content))
                parts.Add(new JsonObject { ["text"] = msg.Content });
            if (msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    parts.Add(new JsonObject
                    {
                        ["functionCall"] = new JsonObject
                        {
                            ["name"] = tc.ToolName,
                            ["args"] = tc.Arguments.DeepClone()
                        }
                    });
                }
            }
            if (msg.Images != null)
            {
                foreach (var img in msg.Images)
                {
                    parts.Add(new JsonObject
                    {
                        ["inlineData"] = new JsonObject
                        {
                            ["mimeType"] = img.MimeType,
                            ["data"] = img.Base64Data
                        }
                    });
                }
            }
            if (parts.Count == 0)
                parts.Add(new JsonObject { ["text"] = string.Empty });
            contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }

        var payload = new JsonObject
        {
            ["contents"] = contents,
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = request.Temperature,
                ["maxOutputTokens"] = request.MaxTokens
            }
        };

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            payload["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = request.SystemPrompt } }
            };
        }

        if (request.Tools is { Count: > 0 })
        {
            var decls = new JsonArray();
            foreach (var t in request.Tools)
            {
                decls.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.ParametersSchema.DeepClone()
                });
            }
            payload["tools"] = new JsonArray { new JsonObject { ["functionDeclarations"] = decls } };
        }

        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(request.TimeoutMs);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        httpReq.Headers.Add("x-goog-api-key", apiKey);

        using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException($"Gemini HTTP {(int)resp.StatusCode}: {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        int lastIn = 0, lastOut = 0;
        while (await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
        {
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var jsonPart = line["data:".Length..].Trim();
            if (jsonPart == "[DONE]") break;

            using var doc = JsonDocument.Parse(jsonPart);
            var root = doc.RootElement;

            if (root.TryGetProperty("usageMetadata", out var usage))
            {
                if (usage.TryGetProperty("promptTokenCount", out var pt) && pt.TryGetInt32(out var pti)) lastIn = pti;
                if (usage.TryGetProperty("candidatesTokenCount", out var ctCount) && ctCount.TryGetInt32(out var cti)) lastOut = cti;
            }

            if (root.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
            {
                var first = cands[0];
                if (first.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
                {
                    foreach (var p in parts.EnumerateArray())
                    {
                        if (p.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String)
                        {
                            var txt = textEl.GetString();
                            if (!string.IsNullOrEmpty(txt))
                                yield return new SparkStreamEvent { TextDelta = txt, ModelUsed = model };
                        }
                        if (p.TryGetProperty("functionCall", out var fc))
                        {
                            var fnName = fc.GetProperty("name").GetString() ?? "";
                            var argsObj = fc.TryGetProperty("args", out var argsEl)
                                ? JsonNode.Parse(argsEl.GetRawText()) as JsonObject ?? new JsonObject()
                                : new JsonObject();
                            yield return new SparkStreamEvent
                            {
                                ToolCall = new SparkToolCallRequest(Guid.NewGuid().ToString("N")[..8], fnName, argsObj),
                                ModelUsed = model
                            };
                        }
                    }
                }
            }
        }

        yield return new SparkStreamEvent { IsCompleted = true, ModelUsed = model, InputTokens = lastIn, OutputTokens = lastOut };
    }

    // ════════════════════════════════════════════════════════════════════════
    // 3. OPENAI STREAMING (/v1/chat/completions)
    // ════════════════════════════════════════════════════════════════════════
    private async IAsyncEnumerable<SparkStreamEvent> StreamOpenAiAsync(
        string requestedModel,
        SparkInferenceRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var apiKey = _vault.GetApiKey("openai")
            ?? throw new InvalidOperationException("OpenAI API key is not configured.");

        var model = requestedModel.StartsWith("openai/", StringComparison.OrdinalIgnoreCase)
            ? requestedModel["openai/".Length..]
            : (requestedModel == "spark-cloud-vision" ? "gpt-4o" : requestedModel);
        var messages = new JsonArray();

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt });

        foreach (var msg in request.Messages)
        {
            if (msg.Images is { Count: > 0 })
            {
                var contentArr = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                    contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                foreach (var img in msg.Images)
                {
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = $"data:{img.MimeType};base64,{img.Base64Data}" }
                    });
                }
                messages.Add(new JsonObject { ["role"] = msg.Role, ["content"] = contentArr });
            }
            else
            {
                var obj = new JsonObject { ["role"] = msg.Role, ["content"] = msg.Content };
                if (!string.IsNullOrEmpty(msg.ToolCallId)) obj["tool_call_id"] = msg.ToolCallId;
                if (msg.ToolCalls is { Count: > 0 })
                {
                    var tcs = new JsonArray();
                    foreach (var tc in msg.ToolCalls)
                    {
                        tcs.Add(new JsonObject
                        {
                            ["id"] = tc.CallId,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = tc.ToolName,
                                ["arguments"] = tc.Arguments.ToJsonString()
                            }
                        });
                    }
                    obj["tool_calls"] = tcs;
                }
                messages.Add(obj);
            }
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["temperature"] = request.Temperature,
            ["max_tokens"] = request.MaxTokens,
            ["stream"] = true
        };

        if (request.Tools is { Count: > 0 })
        {
            var toolsArr = new JsonArray();
            foreach (var t in request.Tools)
            {
                toolsArr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = t.Name,
                        ["description"] = t.Description,
                        ["parameters"] = t.ParametersSchema.DeepClone()
                    }
                });
            }
            payload["tools"] = toolsArr;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(request.TimeoutMs);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException($"OpenAI HTTP {(int)resp.StatusCode}: {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var partialCalls = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();

        while (await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
        {
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var data = line["data:".Length..].Trim();
            if (data == "[DONE]") break;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;

            var delta = choices[0].GetProperty("delta");
            if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            {
                var txt = contentEl.GetString();
                if (!string.IsNullOrEmpty(txt))
                    yield return new SparkStreamEvent { TextDelta = txt, ModelUsed = model };
            }

            if (delta.TryGetProperty("tool_calls", out var tcsEl) && tcsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcsEl.EnumerateArray())
                {
                    var idx = tc.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : 0;
                    if (!partialCalls.TryGetValue(idx, out var acc))
                        acc = (tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8], "", new StringBuilder());
                    if (tc.TryGetProperty("function", out var fn))
                    {
                        if (fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            acc.Name += n.GetString();
                        if (fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String)
                            acc.Args.Append(a.GetString());
                    }
                    partialCalls[idx] = acc;
                }
            }
        }

        foreach (var (_, acc) in partialCalls.OrderBy(k => k.Key))
        {
            JsonObject argsObj = new();
            try
            {
                if (acc.Args.Length > 0 && JsonNode.Parse(acc.Args.ToString()) is JsonObject parsed)
                    argsObj = parsed;
            }
            catch { }
            yield return new SparkStreamEvent
            {
                ToolCall = new SparkToolCallRequest(acc.Id, acc.Name, argsObj),
                ModelUsed = model
            };
        }

        yield return new SparkStreamEvent { IsCompleted = true, ModelUsed = model };
    }

    // ════════════════════════════════════════════════════════════════════════
    // 4. ANTHROPIC STREAMING (/v1/messages)
    // ════════════════════════════════════════════════════════════════════════
    private async IAsyncEnumerable<SparkStreamEvent> StreamAnthropicAsync(
        string requestedModel,
        SparkInferenceRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var apiKey = _vault.GetApiKey("anthropic")
            ?? throw new InvalidOperationException("Anthropic API key is not configured.");

        var model = requestedModel.StartsWith("anthropic/", StringComparison.OrdinalIgnoreCase)
            ? requestedModel["anthropic/".Length..]
            : (requestedModel == "spark-cloud-reasoning" ? "claude-3-7-sonnet-latest" : requestedModel);
        var messages = new JsonArray();

        foreach (var msg in request.Messages)
        {
            if (msg.Role.Equals("tool", StringComparison.OrdinalIgnoreCase))
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = msg.ToolCallId ?? msg.ToolName ?? "tool_call",
                            ["content"] = msg.Content
                        }
                    }
                });
                continue;
            }

            var role = msg.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
            var contentArr = new JsonArray();
            if (msg.Images != null)
            {
                foreach (var img in msg.Images)
                {
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject
                        {
                            ["type"] = "base64",
                            ["media_type"] = img.MimeType,
                            ["data"] = img.Base64Data
                        }
                    });
                }
            }
            if (!string.IsNullOrEmpty(msg.Content) || msg.ToolCalls is not { Count: > 0 })
                contentArr.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
            if (msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    contentArr.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = tc.CallId,
                        ["name"] = tc.ToolName,
                        ["input"] = tc.Arguments.DeepClone()
                    });
                }
            }
            messages.Add(new JsonObject { ["role"] = role, ["content"] = contentArr });
        }

        var payload = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = request.MaxTokens,
            ["messages"] = messages,
            ["stream"] = true
        };
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            payload["system"] = request.SystemPrompt;
        if (request.Tools is { Count: > 0 })
        {
            var toolsArr = new JsonArray();
            foreach (var t in request.Tools)
            {
                toolsArr.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["input_schema"] = t.ParametersSchema.DeepClone()
                });
            }
            payload["tools"] = toolsArr;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(request.TimeoutMs);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        httpReq.Headers.Add("x-api-key", apiKey);
        httpReq.Headers.Add("anthropic-version", "2023-06-01");

        using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            throw new InvalidOperationException($"Anthropic HTTP {(int)resp.StatusCode}: {errBody}");
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var activeToolBlocks = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();

        while (await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
        {
            timeoutCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var data = line["data:".Length..].Trim();
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var evType = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

            if (evType == "content_block_start" &&
                root.TryGetProperty("index", out var startIdxProp) &&
                startIdxProp.TryGetInt32(out var startIdx) &&
                root.TryGetProperty("content_block", out var cb) &&
                cb.TryGetProperty("type", out var cbType) &&
                cbType.GetString() == "tool_use")
            {
                var id = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N")[..8] : Guid.NewGuid().ToString("N")[..8];
                var name = cb.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
                activeToolBlocks[startIdx] = (id, name, new StringBuilder());
            }
            else if (evType == "content_block_delta" && root.TryGetProperty("delta", out var delta))
            {
                var deltaType = delta.TryGetProperty("type", out var dtProp) ? dtProp.GetString() : null;
                if (deltaType == "input_json_delta" &&
                    root.TryGetProperty("index", out var dIdxProp) &&
                    dIdxProp.TryGetInt32(out var dIdx) &&
                    activeToolBlocks.TryGetValue(dIdx, out var acc) &&
                    delta.TryGetProperty("partial_json", out var pj) &&
                    pj.ValueKind == JsonValueKind.String)
                {
                    acc.Args.Append(pj.GetString());
                }
                else if (delta.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                {
                    var s = txt.GetString();
                    if (!string.IsNullOrEmpty(s))
                        yield return new SparkStreamEvent { TextDelta = s, ModelUsed = model };
                }
                else if (delta.TryGetProperty("thinking", out var th) && th.ValueKind == JsonValueKind.String)
                {
                    var s = th.GetString();
                    if (!string.IsNullOrEmpty(s))
                        yield return new SparkStreamEvent { ReasoningDelta = s, ModelUsed = model };
                }
            }
            else if (evType == "content_block_stop" &&
                     root.TryGetProperty("index", out var stopIdxProp) &&
                     stopIdxProp.TryGetInt32(out var stopIdx) &&
                     activeToolBlocks.Remove(stopIdx, out var finished))
            {
                JsonObject argsObj = new();
                try
                {
                    if (finished.Args.Length > 0 && JsonNode.Parse(finished.Args.ToString()) is JsonObject parsed)
                        argsObj = parsed;
                }
                catch { }
                yield return new SparkStreamEvent
                {
                    ToolCall = new SparkToolCallRequest(finished.Id, finished.Name, argsObj),
                    ModelUsed = model
                };
            }
            else if (evType == "message_stop")
            {
                break;
            }
        }

        yield return new SparkStreamEvent { IsCompleted = true, ModelUsed = model };
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
