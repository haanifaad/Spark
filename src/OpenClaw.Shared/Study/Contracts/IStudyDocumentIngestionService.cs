using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

/// <summary>
/// Service contract for document parsing, format detection, text extraction, and chunk indexing.
/// </summary>
public interface IStudyDocumentIngestionService
{
    /// <summary>
    /// Ingests a local document file from disk into the user's knowledge base.
    /// </summary>
    Task<StudyDocument> IngestFileAsync(string filePath, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Ingests in-memory text/markdown/json content as a registered document.
    /// </summary>
    Task<StudyDocument> IngestContentAsync(string fileName, string format, string content, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Ingests content from a live Web URL.
    /// </summary>
    Task<StudyDocument> IngestWebUrlAsync(string url, string? title = null, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Ingests transcript and metadata from a YouTube video URL.
    /// </summary>
    Task<StudyDocument> IngestYouTubeUrlAsync(string youtubeUrl, string? title = null, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Ingests raw copy-pasted text from the user.
    /// </summary>
    Task<StudyDocument> IngestPastedTextAsync(string title, string text, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Ingests an audio recording or lecture file with metadata.
    /// </summary>
    Task<StudyDocument> IngestAudioFileAsync(string filePath, string userId = "default", string? collectionId = null, CancellationToken ct = default);

    /// <summary>
    /// Reprocesses an existing document (e.g. after extraction failure or updated chunking rules).
    /// </summary>
    Task<StudyDocument> ReprocessDocumentAsync(string documentId, string userId = "default", CancellationToken ct = default);

    /// <summary>
    /// Retrieves status of an asynchronous processing job.
    /// </summary>
    Task<DocumentProcessingJob?> GetProcessingJobStatusAsync(string jobId, string userId = "default", CancellationToken ct = default);

    /// <summary>
    /// Retrieves reconstructed preview text and metadata for an ingested source document.
    /// </summary>
    Task<string> GetSourcePreviewAsync(string documentId, string userId = "default", CancellationToken ct = default);

    /// <summary>
    /// Searches user source documents by title, filename, format, or indexed chunk content.
    /// </summary>
    Task<IReadOnlyList<StudyDocument>> SearchSourcesAsync(string query, string userId = "default", CancellationToken ct = default);
}
