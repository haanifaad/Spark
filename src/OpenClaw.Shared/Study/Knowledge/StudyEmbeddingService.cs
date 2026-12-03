using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Study.Contracts;

namespace OpenClaw.Shared.Study.Knowledge;

/// <summary>
/// Multi-provider semantic embedding service supporting local Ollama (/api/embed),
/// Google Gemini (embedContent), and OpenAI (embeddings) with Open Notebook-inspired
/// L2 mean pooling and transparent deterministic hash fallback when offline.
/// </summary>
public sealed class StudyEmbeddingService : IStudyEmbeddingProvider
{
    private readonly SparkCredentialVault _vault;
    private readonly HttpClient _httpClient;
    private readonly Uri _ollamaEndpoint;
    private static readonly string[] PreferredOllamaEmbedModels =
    [
        "nomic-embed-text",
        "mxbai-embed-large",
        "all-minilm",
        "bge-m3",
        "snowflake-arctic-embed"
    ];

    public StudyEmbeddingService(
        SparkCredentialVault? vault = null,
        HttpClient? httpClient = null,
        Uri? ollamaEndpoint = null)
    {
        _vault = vault ?? SparkCredentialVault.Default;
        _ollamaEndpoint = ollamaEndpoint ?? OllamaInferenceBackend.DefaultEndpoint;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public async Task<StudyEmbeddingResult> EmbedTextAsync(
        string text,
        string? preferredProvider = null,
        string? preferredModel = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new StudyEmbeddingResult(ComputeDeterministicHashVector(string.Empty), "local-hash", "fnv64", false);
        }

        var results = await EmbedBatchAsync([text], preferredProvider, preferredModel, ct).ConfigureAwait(false);
        return results[0];
    }

    public async Task<IReadOnlyList<StudyEmbeddingResult>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        string? preferredProvider = null,
        string? preferredModel = null,
        CancellationToken ct = default)
    {
        if (texts == null || texts.Count == 0)
        {
            return [];
        }

        var mode = (preferredProvider ?? "Auto").Trim().ToLowerInvariant();
        if (mode is "localhash" or "local-hash" or "none" or "offline")
        {
            return texts.Select(t => new StudyEmbeddingResult(ComputeDeterministicHashVector(t), "local-hash", "fnv64", false)).ToList();
        }

        // Order providers cleanly according to user preference
        if (mode == "gemini" || mode == "google")
        {
            var gem = await TryEmbedGeminiAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (gem != null) return gem;
        }
        else if (mode == "openai")
        {
            var oai = await TryEmbedOpenAiAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (oai != null) return oai;
        }
        else if (mode == "ollama")
        {
            var oll = await TryEmbedOllamaAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (oll != null) return oll;
        }
        else
        {
            // Auto: prefer fast local Ollama embedding model if available, then Gemini, then OpenAI
            var oll = await TryEmbedOllamaAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (oll != null) return oll;

            var gem = await TryEmbedGeminiAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (gem != null) return gem;

            var oai = await TryEmbedOpenAiAsync(texts, preferredModel, ct).ConfigureAwait(false);
            if (oai != null) return oai;
        }

        return texts.Select(t => new StudyEmbeddingResult(ComputeDeterministicHashVector(t), "local-hash", "fnv64", false)).ToList();
    }

    private async Task<IReadOnlyList<StudyEmbeddingResult>?> TryEmbedOllamaAsync(
        IReadOnlyList<string> texts,
        string? preferredModel,
        CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var tagsResp = await _httpClient.GetAsync(new Uri(_ollamaEndpoint, "api/tags"), probeCts.Token).ConfigureAwait(false);
            if (!tagsResp.IsSuccessStatusCode) return null;

            var tagsJson = await tagsResp.Content.ReadAsStringAsync(probeCts.Token).ConfigureAwait(false);
            using var tagsDoc = JsonDocument.Parse(tagsJson);
            if (!tagsDoc.RootElement.TryGetProperty("models", out var modelsArr)) return null;

            var installed = new List<string>();
            foreach (var m in modelsArr.EnumerateArray())
            {
                if (m.TryGetProperty("name", out var n) && n.GetString() is { } s)
                {
                    installed.Add(s);
                }
            }

            string? chosenModel = null;
            if (!string.IsNullOrWhiteSpace(preferredModel))
            {
                chosenModel = installed.FirstOrDefault(m =>
                    string.Equals(m, preferredModel, StringComparison.OrdinalIgnoreCase) ||
                    m.StartsWith(preferredModel + ":", StringComparison.OrdinalIgnoreCase));
            }
            chosenModel ??= PreferredOllamaEmbedModels
                .Select(pref => installed.FirstOrDefault(m => m.StartsWith(pref, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(m => m != null);

            if (string.IsNullOrWhiteSpace(chosenModel))
            {
                return null;
            }

            var payload = new JsonObject
            {
                ["model"] = chosenModel,
                ["input"] = new JsonArray(texts.Select(t => JsonValue.Create(t.Length > 4000 ? t[..4000] : t)).ToArray())
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_ollamaEndpoint, "api/embed"))
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("embeddings", out var embs)) return null;

            var results = new List<StudyEmbeddingResult>();
            foreach (var vecEl in embs.EnumerateArray())
            {
                var vec = vecEl.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
                NormalizeInPlace(vec);
                results.Add(new StudyEmbeddingResult(vec, "ollama", chosenModel, true));
            }

            return results.Count == texts.Count ? results : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<StudyEmbeddingResult>?> TryEmbedGeminiAsync(
        IReadOnlyList<string> texts,
        string? preferredModel,
        CancellationToken ct)
    {
        if (!_vault.HasApiKey("google")) return null;
        var apiKey = _vault.GetApiKey("google");
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var model = string.IsNullOrWhiteSpace(preferredModel) || !preferredModel.Contains("embed", StringComparison.OrdinalIgnoreCase)
            ? "text-embedding-004"
            : preferredModel.Replace("models/", "", StringComparison.OrdinalIgnoreCase);

        try
        {
            var results = new List<StudyEmbeddingResult>(texts.Count);
            foreach (var text in texts)
            {
                var truncated = text.Length > 8000 ? text[..8000] : text;
                var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:embedContent?key={Uri.EscapeDataString(apiKey)}";
                var payload = new JsonObject
                {
                    ["content"] = new JsonObject
                    {
                        ["parts"] = new JsonArray { new JsonObject { ["text"] = truncated } }
                    }
                };

                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
                };
                using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;

                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("embedding", out var emb) ||
                    !emb.TryGetProperty("values", out var values))
                {
                    return null;
                }

                var vec = values.EnumerateArray().Select(v => (float)v.GetDouble()).ToArray();
                NormalizeInPlace(vec);
                results.Add(new StudyEmbeddingResult(vec, "google", model, true));
            }

            return results;
        }
        catch
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<StudyEmbeddingResult>?> TryEmbedOpenAiAsync(
        IReadOnlyList<string> texts,
        string? preferredModel,
        CancellationToken ct)
    {
        if (!_vault.HasApiKey("openai")) return null;
        var apiKey = _vault.GetApiKey("openai");
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var model = string.IsNullOrWhiteSpace(preferredModel) || !preferredModel.Contains("embedding", StringComparison.OrdinalIgnoreCase)
            ? "text-embedding-3-small"
            : preferredModel;

        try
        {
            var payload = new JsonObject
            {
                ["model"] = model,
                ["input"] = new JsonArray(texts.Select(t => JsonValue.Create(t.Length > 8000 ? t[..8000] : t)).ToArray())
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/embeddings")
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var dataArr)) return null;

            var results = new List<StudyEmbeddingResult>();
            foreach (var item in dataArr.EnumerateArray())
            {
                var vec = item.GetProperty("embedding").EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
                NormalizeInPlace(vec);
                results.Add(new StudyEmbeddingResult(vec, "openai", model, true));
            }

            return results.Count == texts.Count ? results : null;
        }
        catch
        {
            return null;
        }
    }

    public static float[] ComputeDeterministicHashVector(string text)
    {
        const int dims = 64;
        var vec = new float[dims];
        var words = Regex.Matches((text ?? string.Empty).ToLowerInvariant(), @"\b[a-z0-9_-]{2,}\b");

        foreach (Match m in words)
        {
            var word = m.Value;
            uint h = 2166136261;
            foreach (var c in word)
            {
                h = (h ^ c) * 16777619;
            }
            vec[(int)(h % dims)] += 1.0f;
            vec[(int)((h >> 8) % dims)] += 0.5f;
        }

        NormalizeInPlace(vec);
        return vec;
    }

    public static float[] MeanPoolAndNormalize(IReadOnlyList<float[]> vectors)
    {
        if (vectors == null || vectors.Count == 0) return [];
        int dims = vectors[0].Length;
        if (dims == 0) return [];

        var mean = new float[dims];
        int validCount = 0;
        foreach (var v in vectors)
        {
            if (v.Length != dims) continue;
            validCount++;
            for (int i = 0; i < dims; i++)
            {
                mean[i] += v[i];
            }
        }

        if (validCount > 0)
        {
            for (int i = 0; i < dims; i++)
            {
                mean[i] /= validCount;
            }
        }

        NormalizeInPlace(mean);
        return mean;
    }

    private static void NormalizeInPlace(float[] vec)
    {
        double sumSq = 0;
        for (int i = 0; i < vec.Length; i++) sumSq += vec[i] * vec[i];
        if (sumSq > 0)
        {
            float norm = (float)Math.Sqrt(sumSq);
            for (int i = 0; i < vec.Length; i++) vec[i] /= norm;
        }
    }
}
