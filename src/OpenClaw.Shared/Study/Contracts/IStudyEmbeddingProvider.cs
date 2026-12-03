using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Study.Contracts;

public sealed record StudyEmbeddingResult(
    float[] Vector,
    string ProviderUsed,
    string ModelUsed,
    bool IsSemanticEmbedding);

/// <summary>
/// Generates semantic dense vector embeddings using configured AI providers
/// (Ollama /api/embed or Gemini embedContent) with transparent deterministic fallback.
/// </summary>
public interface IStudyEmbeddingProvider
{
    Task<StudyEmbeddingResult> EmbedTextAsync(
        string text,
        string? preferredProvider = null,
        string? preferredModel = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<StudyEmbeddingResult>> EmbedBatchAsync(
        IReadOnlyList<string> texts,
        string? preferredProvider = null,
        string? preferredModel = null,
        CancellationToken ct = default);
}
