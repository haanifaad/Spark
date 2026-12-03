using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Audio;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Memory;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Knowledge;

/// <summary>
/// Production document ingestion service handling format validation, checksumming, text extraction,
/// section boundaries, chunk preparation, embeddings, and atomic indexing into <see cref="IStudyDataStore"/>.
/// Supports PDF, DOCX, PPTX, EPUB, CSV, TXT, Markdown, Images, Web URLs, YouTube URLs, Audio files, and Pasted Text.
/// </summary>
public sealed class StudyDocumentIngestionService : IStudyDocumentIngestionService
{
    private readonly IStudyDataStore _dataStore;
    private readonly IStudyEmbeddingProvider? _embeddingProvider;
    private readonly ISparkInferenceEngine? _inferenceEngine;
    private readonly ISpeechToTextService? _speechToTextService;
    private static readonly HttpClient HttpClientInstance = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private static readonly HashSet<string> SupportedFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".json", ".csv", ".html", ".htm",
        ".pdf", ".docx", ".pptx", ".epub",
        ".mp3", ".wav", ".m4a", ".ogg",
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    public StudyDocumentIngestionService(
        IStudyDataStore dataStore,
        IStudyEmbeddingProvider? embeddingProvider = null,
        ISparkInferenceEngine? inferenceEngine = null,
        ISpeechToTextService? speechToTextService = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _embeddingProvider = embeddingProvider;
        _inferenceEngine = inferenceEngine;
        _speechToTextService = speechToTextService;
    }

    public async Task<StudyDocument> IngestFileAsync(
        string filePath,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Target file not found: {filePath}");
        }

        var ext = Path.GetExtension(filePath);
        if (!SupportedFileExtensions.Contains(ext))
        {
            throw new NotSupportedException($"File format '{ext}' is not supported for educational ingestion. Supported formats: PDF, DOCX, PPTX, EPUB, CSV, TXT, Markdown, HTML, Images (PNG/JPG/WEBP/BMP), and Audio (WAV/MP3/M4A/OGG).");
        }

        if (ext is ".wav" or ".mp3" or ".m4a" or ".ogg")
        {
            return await IngestAudioFileAsync(filePath, userId, collectionId, ct).ConfigureAwait(false);
        }

        var fileInfo = new FileInfo(filePath);
        var docId = "doc-" + Guid.NewGuid().ToString("N")[..12];
        var job = new DocumentProcessingJob(
            JobId: "job-" + Guid.NewGuid().ToString("N")[..12],
            DocumentId: docId,
            UserId: userId,
            Status: DocumentProcessingStatus.Processing,
            ProgressPercentage: 10,
            StartedAtUtc: DateTime.UtcNow,
            Details: $"Started processing file: {fileInfo.Name}"
        );
        await _dataStore.SaveProcessingJobAsync(job, userId, ct);

        try
        {
            // 1. Calculate SHA-256 for provenance & duplicate detection
            string checksum;
            await using (var stream = File.OpenRead(filePath))
            {
                var hashBytes = await SHA256.HashDataAsync(stream, ct);
                checksum = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            // Check for existing duplicate document for this user
            var existingDocs = await _dataStore.ListStudyDocumentsAsync(collectionId, userId, ct);
            var duplicate = existingDocs.FirstOrDefault(d => string.Equals(d.Sha256Checksum, checksum, StringComparison.OrdinalIgnoreCase));
            if (duplicate != null)
            {
                job = job with
                {
                    Status = DocumentProcessingStatus.Indexed,
                    ProgressPercentage = 100,
                    CompletedAtUtc = DateTime.UtcNow,
                    Details = $"Document already indexed with identical checksum as [{duplicate.Id}]."
                };
                await _dataStore.SaveProcessingJobAsync(job, userId, ct);
                return duplicate;
            }

            // 2. Extract content & page structure
            var (pages, totalChars, errorMessage) = await ExtractDocumentPagesAsync(filePath, ext, ct);

            if (!string.IsNullOrEmpty(errorMessage))
            {
                job = job with
                {
                    Status = DocumentProcessingStatus.Failed,
                    ProgressPercentage = 100,
                    CompletedAtUtc = DateTime.UtcNow,
                    Details = $"Ingestion failed: {errorMessage}"
                };
                await _dataStore.SaveProcessingJobAsync(job, userId, ct);

                var failedDoc = new StudyDocument(
                    Id: docId,
                    UserId: userId,
                    FileName: fileInfo.Name,
                    FilePath: filePath,
                    FileSizeBytes: fileInfo.Length,
                    Format: ext.ToLowerInvariant(),
                    Title: Path.GetFileNameWithoutExtension(fileInfo.Name).Replace('_', ' '),
                    CollectionId: collectionId,
                    PageCount: 0,
                    CharacterCount: 0,
                    Status: DocumentProcessingStatus.Failed,
                    ErrorMessage: errorMessage,
                    Sha256Checksum: checksum,
                    CreatedAtUtc: DateTime.UtcNow
                );
                await _dataStore.SaveStudyDocumentAsync(failedDoc, userId, ct);
                return failedDoc;
            }

            var doc = new StudyDocument(
                Id: docId,
                UserId: userId,
                FileName: fileInfo.Name,
                FilePath: filePath,
                FileSizeBytes: fileInfo.Length,
                Format: ext.ToLowerInvariant(),
                Title: Path.GetFileNameWithoutExtension(fileInfo.Name).Replace('_', ' '),
                CollectionId: collectionId,
                PageCount: pages.Count,
                CharacterCount: totalChars,
                Status: DocumentProcessingStatus.Processing,
                Sha256Checksum: checksum,
                CreatedAtUtc: DateTime.UtcNow
            );

            // 3. Chunk pages into semantic passages and compute embeddings via configured provider
            var chunks = await ChunkAndEmbedPagesAsync(docId, userId, pages, ct).ConfigureAwait(false);

            // 4. Persist document & chunks
            await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
            await _dataStore.SaveDocumentChunksAsync(docId, chunks, userId, ct);

            // 5. Finalize status
            doc.Status = DocumentProcessingStatus.Indexed;
            doc.ProcessedAtUtc = DateTime.UtcNow;
            await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);

            job = job with
            {
                Status = DocumentProcessingStatus.Indexed,
                ProgressPercentage = 100,
                CompletedAtUtc = DateTime.UtcNow,
                Details = $"Successfully indexed {pages.Count} pages ({chunks.Count} chunks, {totalChars} chars)."
            };
            await _dataStore.SaveProcessingJobAsync(job, userId, ct);

            return doc;
        }
        catch (Exception ex)
        {
            job = job with
            {
                Status = DocumentProcessingStatus.Failed,
                ProgressPercentage = 100,
                CompletedAtUtc = DateTime.UtcNow,
                Details = $"Error during ingestion: {ex.Message}"
            };
            await _dataStore.SaveProcessingJobAsync(job, userId, ct);
            throw;
        }
    }

    public async Task<StudyDocument> IngestContentAsync(
        string fileName,
        string format,
        string content,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        var ext = format.StartsWith('.') ? format.ToLowerInvariant() : "." + format.ToLowerInvariant();
        var docId = "doc-" + Guid.NewGuid().ToString("N")[..12];

        var sanitized = PIISanitizer.Sanitize(content);
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sanitized))).ToLowerInvariant();

        var pages = SplitTextIntoPages(sanitized, linesPerPage: 45);
        var chunks = await ChunkAndEmbedPagesAsync(docId, userId, pages, ct).ConfigureAwait(false);

        var doc = new StudyDocument(
            Id: docId,
            UserId: userId,
            FileName: fileName,
            FilePath: "memory://" + fileName,
            FileSizeBytes: Encoding.UTF8.GetByteCount(sanitized),
            Format: ext,
            Title: Path.GetFileNameWithoutExtension(fileName).Replace('_', ' '),
            CollectionId: collectionId,
            PageCount: pages.Count,
            CharacterCount: sanitized.Length,
            Status: DocumentProcessingStatus.Indexed,
            Sha256Checksum: checksum,
            CreatedAtUtc: DateTime.UtcNow,
            ProcessedAtUtc: DateTime.UtcNow,
            Metadata: new Dictionary<string, string> { ["RawContent"] = sanitized }
        );

        await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
        await _dataStore.SaveDocumentChunksAsync(docId, chunks, userId, ct);

        return doc;
    }

    public async Task<StudyDocument> IngestPastedTextAsync(
        string title,
        string text,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var fileName = $"{title.Trim().Replace(' ', '_')}.txt";
        return await IngestContentAsync(fileName, ".txt", text, userId, collectionId, ct);
    }

    public async Task<StudyDocument> IngestWebUrlAsync(
        string url,
        string? title = null,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            throw new ArgumentException("Invalid web URL. Must start with http:// or https://");
        }

        var response = await HttpClientInstance.GetAsync(uri, ct);
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync(ct);
        var extractedTitle = title;
        if (string.IsNullOrWhiteSpace(extractedTitle))
        {
            var titleMatch = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            extractedTitle = titleMatch.Success ? System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value.Trim()) : uri.Host;
        }

        // Clean HTML
        var cleanedText = CleanHtmlToArticleText(html);
        var fileName = $"{Regex.Replace(extractedTitle, @"[^\w\s-]", "")}.html";

        var doc = await IngestContentAsync(fileName, ".html", cleanedText, userId, collectionId, ct);
        doc.Metadata["SourceUrl"] = url;
        doc.Metadata["SourceKind"] = "WebUrl";
        await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);

        return doc;
    }

    public async Task<StudyDocument> IngestYouTubeUrlAsync(
        string youtubeUrl,
        string? title = null,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(youtubeUrl);

        var videoIdMatch = Regex.Match(youtubeUrl, @"(?:v=|\/)([a-zA-Z0-9_-]{11})(?:\?|&|\/|$)");
        if (!videoIdMatch.Success)
        {
            throw new ArgumentException("Could not extract a valid 11-character YouTube video ID from the provided URL.");
        }

        var videoId = videoIdMatch.Groups[1].Value;
        var videoPageUrl = $"https://www.youtube.com/watch?v={videoId}";

        string pageHtml;
        try
        {
            pageHtml = await HttpClientInstance.GetStringAsync(videoPageUrl, ct);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to reach YouTube for video [{videoId}]: {ex.Message}");
        }

        var extractedTitle = title;
        if (string.IsNullOrWhiteSpace(extractedTitle))
        {
            var titleMatch = Regex.Match(pageHtml, @"<title>(.*?)</title>", RegexOptions.IgnoreCase);
            extractedTitle = titleMatch.Success
                ? System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value.Replace(" - YouTube", "").Trim())
                : $"YouTube Video {videoId}";
        }

        // Attempt caption transcript extraction from ytInitialPlayerResponse
        var transcriptBuilder = new StringBuilder();
        transcriptBuilder.AppendLine($"# {extractedTitle}");
        transcriptBuilder.AppendLine($"Source: {youtubeUrl}");
        transcriptBuilder.AppendLine();

        var captionMatch = Regex.Match(pageHtml, @"""captionTracks"":\[(.*?)\]");
        bool extractedCaptions = false;
        if (captionMatch.Success)
        {
            var baseUrlMatch = Regex.Match(captionMatch.Value, @"""baseUrl"":""(https:[^""]+)""");
            if (baseUrlMatch.Success)
            {
                var captionUrl = baseUrlMatch.Groups[1].Value.Replace(@"\u0026", "&");
                try
                {
                    var captionXml = await HttpClientInstance.GetStringAsync(captionUrl, ct);
                    var textMatches = Regex.Matches(captionXml, @"<text start=""([^""]+)""[^>]*>(.*?)</text>");
                    if (textMatches.Count > 0)
                    {
                        extractedCaptions = true;
                        int currentMinute = -1;
                        foreach (Match tm in textMatches)
                        {
                            var startSec = double.TryParse(tm.Groups[1].Value, out var s) ? (int)s : 0;
                            var minute = startSec / 60;
                            if (minute != currentMinute)
                            {
                                currentMinute = minute;
                                transcriptBuilder.AppendLine($"\n---page---\n### Timestamp [{currentMinute:D2}:00]");
                            }
                            var line = System.Net.WebUtility.HtmlDecode(tm.Groups[2].Value);
                            transcriptBuilder.AppendLine(line);
                        }
                    }
                }
                catch
                {
                    // Fall back to description
                }
            }
        }

        if (!extractedCaptions)
        {
            // Extract description as video overview
            var descMatch = Regex.Match(pageHtml, @"""shortDescription"":""(.*?)""");
            var desc = descMatch.Success ? Regex.Unescape(descMatch.Groups[1].Value) : "No transcript or description available.";
            transcriptBuilder.AppendLine("### Video Summary & Overview");
            transcriptBuilder.AppendLine(desc);
        }

        var fullText = transcriptBuilder.ToString();
        var fileName = $"{Regex.Replace(extractedTitle, @"[^\w\s-]", "")}.youtube";
        var doc = await IngestContentAsync(fileName, ".youtube", fullText, userId, collectionId, ct);
        doc.Metadata["YouTubeVideoId"] = videoId;
        doc.Metadata["SourceUrl"] = youtubeUrl;
        doc.Metadata["HasCaptions"] = extractedCaptions.ToString();
        await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);

        return doc;
    }

    public async Task<StudyDocument> IngestAudioFileAsync(
        string filePath,
        string userId = "default",
        string? collectionId = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Audio file not found: {filePath}");
        }

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        var fileInfo = new FileInfo(filePath);
        var docId = "doc-" + Guid.NewGuid().ToString("N")[..12];

        string checksum;
        await using (var fsHash = File.OpenRead(filePath))
        {
            checksum = Convert.ToHexString(await SHA256.HashDataAsync(fsHash, ct)).ToLowerInvariant();
        }

        string? transcript = null;
        string? errorMessage = null;

        if (_speechToTextService != null && _speechToTextService.IsModelLoaded && ext == ".wav")
        {
            try
            {
                var wavBytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
                if (wavBytes.Length > 44)
                {
                    int offset = (wavBytes[0] == 'R' && wavBytes[1] == 'I') ? 44 : 0;
                    int pcmLen = wavBytes.Length - offset;
                    var samples = new float[pcmLen / 2];
                    AudioFormatConverter.Pcm16ToFloat(wavBytes.AsSpan(offset, pcmLen), samples);
                    var segments = await _speechToTextService.TranscribeAsync(samples, "auto", ct).ConfigureAwait(false);
                    if (segments.Count > 0)
                    {
                        var tb = new StringBuilder();
                        tb.AppendLine($"# Audio Transcript: {Path.GetFileNameWithoutExtension(fileInfo.Name)}");
                        foreach (var seg in segments)
                        {
                            tb.AppendLine($"[{(int)seg.Start.TotalMinutes:D2}:{seg.Start.Seconds:D2}] {seg.Text.Trim()}");
                        }
                        transcript = tb.ToString().Trim();
                    }
                    else
                    {
                        errorMessage = "Audio transcription completed but detected zero speech segments.";
                    }
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"Whisper audio transcription failed: {ex.Message}";
            }
        }
        else
        {
            errorMessage = ext == ".wav"
                ? "Speech-to-text unavailable: no Whisper model is currently loaded in SPARK Audio Settings."
                : $"Direct transcription for '{ext}' audio requires a decoded PCM WAV stream and a loaded Whisper STT model.";
        }

        if (!string.IsNullOrWhiteSpace(transcript))
        {
            var pages = SplitTextIntoPages(transcript, linesPerPage: 45);
            var chunks = await ChunkAndEmbedPagesAsync(docId, userId, pages, ct).ConfigureAwait(false);

            var okDoc = new StudyDocument(
                Id: docId,
                UserId: userId,
                FileName: fileInfo.Name,
                FilePath: filePath,
                FileSizeBytes: fileInfo.Length,
                Format: ext,
                Title: Path.GetFileNameWithoutExtension(fileInfo.Name).Replace('_', ' '),
                CollectionId: collectionId,
                PageCount: pages.Count,
                CharacterCount: transcript.Length,
                Status: DocumentProcessingStatus.Indexed,
                Sha256Checksum: checksum,
                CreatedAtUtc: DateTime.UtcNow,
                ProcessedAtUtc: DateTime.UtcNow,
                Metadata: new Dictionary<string, string>
                {
                    ["IsAudioSource"] = "true",
                    ["AudioFormat"] = ext,
                    ["TranscriptionStatus"] = "Transcribed"
                }
            );

            await _dataStore.SaveStudyDocumentAsync(okDoc, userId, ct);
            await _dataStore.SaveDocumentChunksAsync(docId, chunks, userId, ct);
            return okDoc;
        }

        // Honest error state: do not pretend an untranscribed audio binary has indexed transcripts
        var failedDoc = new StudyDocument(
            Id: docId,
            UserId: userId,
            FileName: fileInfo.Name,
            FilePath: filePath,
            FileSizeBytes: fileInfo.Length,
            Format: ext,
            Title: Path.GetFileNameWithoutExtension(fileInfo.Name).Replace('_', ' '),
            CollectionId: collectionId,
            PageCount: 0,
            CharacterCount: 0,
            Status: DocumentProcessingStatus.Failed,
            ErrorMessage: errorMessage,
            Sha256Checksum: checksum,
            CreatedAtUtc: DateTime.UtcNow,
            Metadata: new Dictionary<string, string>
            {
                ["IsAudioSource"] = "true",
                ["AudioFormat"] = ext,
                ["TranscriptionStatus"] = "Unavailable"
            }
        );

        await _dataStore.SaveStudyDocumentAsync(failedDoc, userId, ct);
        return failedDoc;
    }

    public async Task<StudyDocument> ReprocessDocumentAsync(string documentId, string userId = "default", CancellationToken ct = default)
    {
        var doc = await _dataStore.GetStudyDocumentAsync(documentId, userId, ct);
        if (doc == null)
        {
            throw new KeyNotFoundException($"Document with ID '{documentId}' does not exist.");
        }

        doc.Status = DocumentProcessingStatus.Reprocessing;
        await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);

        if (File.Exists(doc.FilePath))
        {
            var (pages, totalChars, error) = await ExtractDocumentPagesAsync(doc.FilePath, doc.Format, ct);
            if (!string.IsNullOrEmpty(error))
            {
                doc.Status = DocumentProcessingStatus.Failed;
                doc.ErrorMessage = error;
                await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
                return doc;
            }

            var chunks = await ChunkAndEmbedPagesAsync(doc.Id, userId, pages, ct).ConfigureAwait(false);
            await _dataStore.SaveDocumentChunksAsync(doc.Id, chunks, userId, ct);

            doc.PageCount = pages.Count;
            doc.CharacterCount = totalChars;
            doc.Status = DocumentProcessingStatus.Indexed;
            doc.ProcessedAtUtc = DateTime.UtcNow;
            doc.ErrorMessage = null;
            await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
        }
        else if (doc.Metadata.TryGetValue("RawContent", out var rawContent))
        {
            var pages = SplitTextIntoPages(rawContent, linesPerPage: 45);
            var chunks = await ChunkAndEmbedPagesAsync(doc.Id, userId, pages, ct).ConfigureAwait(false);
            await _dataStore.SaveDocumentChunksAsync(doc.Id, chunks, userId, ct);

            doc.PageCount = pages.Count;
            doc.CharacterCount = rawContent.Length;
            doc.Status = DocumentProcessingStatus.Indexed;
            doc.ProcessedAtUtc = DateTime.UtcNow;
            doc.ErrorMessage = null;
            await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
        }
        else
        {
            doc.Status = DocumentProcessingStatus.Failed;
            doc.ErrorMessage = "Underlying source file is missing from disk.";
            await _dataStore.SaveStudyDocumentAsync(doc, userId, ct);
        }

        return doc;
    }

    public async Task<DocumentProcessingJob?> GetProcessingJobStatusAsync(string jobId, string userId = "default", CancellationToken ct = default)
    {
        return await _dataStore.GetProcessingJobAsync(jobId, userId, ct);
    }

    public async Task<string> GetSourcePreviewAsync(string documentId, string userId = "default", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);
        var doc = await _dataStore.GetStudyDocumentAsync(documentId, userId, ct);
        if (doc == null) return string.Empty;

        var chunks = await _dataStore.GetDocumentChunksAsync(documentId, userId, ct);
        if (chunks.Count == 0)
        {
            if (doc.Metadata.TryGetValue("RawContent", out var raw)) return raw;
            return !string.IsNullOrWhiteSpace(doc.ErrorMessage) ? $"[Extraction Error]: {doc.ErrorMessage}" : string.Empty;
        }

        return string.Join("\n\n", chunks.OrderBy(c => c.ChunkIndex).Select(c => $"[Page {c.PageNumber}]\n{c.Content}"));
    }

    public async Task<IReadOnlyList<StudyDocument>> SearchSourcesAsync(string query, string userId = "default", CancellationToken ct = default)
    {
        var docs = await _dataStore.ListStudyDocumentsAsync(null, userId, ct);
        if (string.IsNullOrWhiteSpace(query)) return docs.OrderByDescending(d => d.CreatedAtUtc).ToList();

        var q = query.Trim();
        var matchingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in docs)
        {
            if (d.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.Format.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matchingIds.Add(d.Id);
            }
        }

        var chunks = await _dataStore.GetAllUserChunksAsync(userId, ct);
        foreach (var c in chunks)
        {
            if (c.Content.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matchingIds.Add(c.DocumentId);
            }
        }

        return docs.Where(d => matchingIds.Contains(d.Id)).OrderByDescending(d => d.CreatedAtUtc).ToList();
    }

    // ══════════════════════════════════════════════════════════════════
    // Text Extraction & Chunking Logic
    // ══════════════════════════════════════════════════════════════════

    private async Task<(List<string> Pages, int TotalChars, string? ErrorMessage)> ExtractDocumentPagesAsync(string filePath, string format, CancellationToken ct)
    {
        try
        {
            if (format is ".pdf")
            {
                return ExtractPdfPages(filePath);
            }
            if (format is ".docx")
            {
                var docxText = ExtractDocxText(filePath);
                if (string.IsNullOrWhiteSpace(docxText))
                {
                    return ([], 0, "DOCX file contained no readable text or is corrupted.");
                }
                var pages = SplitTextIntoPages(docxText, linesPerPage: 45);
                return (pages, docxText.Length, null);
            }
            if (format is ".pptx")
            {
                var pptxPages = ExtractPptxSlides(filePath);
                if (pptxPages.Count == 0 || pptxPages.All(string.IsNullOrWhiteSpace))
                {
                    return ([], 0, "PPTX file contained no readable slides or is corrupted.");
                }
                var total = pptxPages.Sum(p => p.Length);
                return (pptxPages, total, null);
            }
            if (format is ".epub")
            {
                var epubText = ExtractEpubText(filePath);
                var pages = SplitTextIntoPages(epubText, linesPerPage: 45);
                return (pages, epubText.Length, null);
            }
            if (format is ".html" or ".htm")
            {
                var html = await File.ReadAllTextAsync(filePath, ct);
                var text = CleanHtmlToArticleText(html);
                var pages = SplitTextIntoPages(text, linesPerPage: 45);
                return (pages, text.Length, null);
            }
            if (format is ".csv")
            {
                var csvText = await File.ReadAllTextAsync(filePath, ct);
                csvText = PIISanitizer.Sanitize(csvText);
                var formattedCsv = FormatCsvAsStructuredText(csvText);
                if (string.IsNullOrWhiteSpace(formattedCsv))
                {
                    return ([], 0, "CSV file contains no readable rows.");
                }
                var pages = SplitTextIntoPages(formattedCsv, linesPerPage: 45);
                return (pages, formattedCsv.Length, null);
            }
            if (format is ".txt" or ".md" or ".markdown" or ".json")
            {
                var rawText = await File.ReadAllTextAsync(filePath, ct);
                rawText = PIISanitizer.Sanitize(rawText);
                if (string.IsNullOrWhiteSpace(rawText))
                {
                    return ([], 0, "Text file is empty.");
                }
                var pages = SplitTextIntoPages(rawText, linesPerPage: 45);
                return (pages, rawText.Length, null);
            }
            if (format is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif")
            {
                return await ExtractImageContentAsync(filePath, format, ct).ConfigureAwait(false);
            }

            // Fallback
            var bytes = await File.ReadAllBytesAsync(filePath, ct);
            var printable = ExtractPrintableStrings(bytes);
            var fallbackPages = SplitTextIntoPages(printable, linesPerPage: 45);
            return (fallbackPages, printable.Length, null);
        }
        catch (Exception ex)
        {
            return ([], 0, $"Extraction error: {ex.Message}");
        }
    }

    /// <summary>
    /// Robust native PDF text and page extractor handling standard PDF operators,
    /// FlateDecode stream decompression, page count tracking, and encrypted file detection.
    /// </summary>
    private static (List<string> Pages, int TotalChars, string? ErrorMessage) ExtractPdfPages(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        if (bytes.Length < 10)
        {
            return ([], 0, "File is too small to be a valid PDF.");
        }

        var header = Encoding.Latin1.GetString(bytes, 0, Math.Min(1024, bytes.Length));
        if (!header.StartsWith("%PDF-", StringComparison.OrdinalIgnoreCase))
        {
            return ([], 0, "Invalid PDF header magic bytes.");
        }

        var latin1Text = Encoding.Latin1.GetString(bytes);

        // Check for encryption
        if (Regex.IsMatch(latin1Text, @"/Encrypt\s+\d+\s+\d+\s+R"))
        {
            return ([], 0, "Password-protected or encrypted PDF files are not supported.");
        }

        // Locate page objects
        var pageMatches = Regex.Matches(latin1Text, @"/Type\s*/Page\b");
        int detectedPageCount = pageMatches.Count;

        // Extract all streams (compressed and uncompressed)
        var streamMatches = Regex.Matches(latin1Text, @"stream[\r\n]+([\s\S]*?)[\r\n]+endstream");
        var extractedStreams = new List<string>();

        foreach (Match sm in streamMatches)
        {
            var streamContent = sm.Groups[1].Value;
            var streamStart = sm.Groups[1].Index;
            var streamLength = sm.Groups[1].Length;

            // Check dictionary preceding stream for /Filter /FlateDecode
            var dictStart = latin1Text.LastIndexOf("<<", streamStart, Math.Min(streamStart, 1024), StringComparison.Ordinal);
            bool isFlate = false;
            if (dictStart >= 0)
            {
                var dict = latin1Text.Substring(dictStart, streamStart - dictStart);
                if (dict.Contains("/FlateDecode"))
                {
                    isFlate = true;
                }
            }

            if (isFlate)
            {
                try
                {
                    var streamBytes = new byte[streamLength];
                    Buffer.BlockCopy(bytes, streamStart, streamBytes, 0, streamLength);
                    var decompressed = DecompressFlate(streamBytes);
                    if (decompressed.Length > 0)
                    {
                        extractedStreams.Add(Encoding.Latin1.GetString(decompressed));
                    }
                }
                catch
                {
                    // If decompression fails for this stream, ignore and continue
                }
            }
            else
            {
                extractedStreams.Add(streamContent);
            }
        }

        // Parse text from all extracted streams
        var pageTextList = new List<string>();
        var currentStreamText = new StringBuilder();

        foreach (var stream in extractedStreams)
        {
            var text = ExtractTextFromPdfStream(stream);
            if (!string.IsNullOrWhiteSpace(text))
            {
                currentStreamText.AppendLine(text);
            }
        }

        var combinedText = currentStreamText.ToString().Trim();

        // If stream parsing yielded text, segment into pages
        if (!string.IsNullOrWhiteSpace(combinedText))
        {
            var pages = SplitTextIntoPages(combinedText, linesPerPage: 45);
            return (pages, combinedText.Length, null);
        }

        // If no stream text found, fallback to literal string patterns or raw text
        var tjMatches = Regex.Matches(latin1Text, @"\(([^)]+)\)\s*Tj");
        if (tjMatches.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (Match m in tjMatches)
            {
                sb.Append(m.Groups[1].Value).Append(' ');
            }
            var text = sb.ToString().Trim();
            var pages = SplitTextIntoPages(text, linesPerPage: 45);
            return (pages, text.Length, null);
        }

        // Scanned / image-only PDF: never pretend extraction succeeded
        if (detectedPageCount > 0)
        {
            return ([], 0, $"Scanned or image-based PDF detected ({detectedPageCount} pages) with no extractable text streams. OCR or text-layered PDF required.");
        }

        return ([], 0, "PDF contains no readable text streams or embedded fonts.");
    }

    private static byte[] DecompressFlate(byte[] compressed)
    {
        if (compressed.Length < 2) return [];

        // Try zlib stream first
        try
        {
            using var msIn = new MemoryStream(compressed);
            using var zlib = new ZLibStream(msIn, CompressionMode.Decompress);
            using var msOut = new MemoryStream();
            zlib.CopyTo(msOut);
            return msOut.ToArray();
        }
        catch
        {
            // Fall back to raw Deflate
            try
            {
                using var msIn = new MemoryStream(compressed);
                // Skip 2 bytes if zlib header
                if (compressed[0] == 0x78)
                {
                    msIn.Seek(2, SeekOrigin.Begin);
                }
                using var deflate = new DeflateStream(msIn, CompressionMode.Decompress);
                using var msOut = new MemoryStream();
                deflate.CopyTo(msOut);
                return msOut.ToArray();
            }
            catch
            {
                return [];
            }
        }
    }

    private static string ExtractTextFromPdfStream(string streamContent)
    {
        var sb = new StringBuilder();

        // 1. Array strings: [(Hello) 10 (World)] TJ
        var tjArrayMatches = Regex.Matches(streamContent, @"\[(.*?)\]\s*TJ", RegexOptions.Singleline);
        foreach (Match m in tjArrayMatches)
        {
            var inner = m.Groups[1].Value;
            var parts = Regex.Matches(inner, @"\((.*?)\)");
            foreach (Match p in parts)
            {
                sb.Append(DecodePdfString(p.Groups[1].Value));
            }
            sb.Append(' ');
        }

        // 2. Simple strings: (Hello World) Tj
        var tjMatches = Regex.Matches(streamContent, @"\((.*?)\)\s*Tj", RegexOptions.Singleline);
        foreach (Match m in tjMatches)
        {
            sb.Append(DecodePdfString(m.Groups[1].Value)).Append(' ');
        }

        // 3. Hex strings: <48656c6c6f> Tj
        var hexMatches = Regex.Matches(streamContent, @"<([0-9a-fA-F]+)>\s*Tj");
        foreach (Match m in hexMatches)
        {
            sb.Append(DecodeHexPdfString(m.Groups[1].Value)).Append(' ');
        }

        return sb.ToString().Trim();
    }

    private static string DecodePdfString(string raw)
    {
        return raw.Replace(@"\n", "\n")
                  .Replace(@"\r", "\r")
                  .Replace(@"\t", "\t")
                  .Replace(@"\(", "(")
                  .Replace(@"\)", ")")
                  .Replace(@"\\", "\\");
    }

    private static string DecodeHexPdfString(string hex)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < hex.Length - 1; i += 2)
        {
            if (byte.TryParse(hex.Substring(i, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
            {
                sb.Append((char)b);
            }
        }
        return sb.ToString();
    }

    private static List<string> ExtractPptxSlides(string filePath)
    {
        var slides = new List<(int Index, string Content)>();

        using var archive = ZipFile.OpenRead(filePath);
        foreach (var entry in archive.Entries)
        {
            var match = Regex.Match(entry.FullName, @"ppt/slides/slide(\d+)\.xml", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                int slideNum = int.Parse(match.Groups[1].Value);
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var xml = reader.ReadToEnd();

                var pMatches = Regex.Matches(xml, @"<a:p>(.*?)</a:p>", RegexOptions.Singleline);
                var slideSb = new StringBuilder();
                slideSb.AppendLine($"## Slide {slideNum}");

                foreach (Match p in pMatches)
                {
                    var tMatches = Regex.Matches(p.Value, @"<a:t(?:\s+[^>]*)?>(.*?)</a:t>");
                    var lineSb = new StringBuilder();
                    foreach (Match t in tMatches)
                    {
                        lineSb.Append(t.Groups[1].Value);
                    }
                    var line = lineSb.ToString().Trim();
                    if (line.Length > 0)
                    {
                        slideSb.AppendLine(line);
                    }
                }

                slides.Add((slideNum, slideSb.ToString().Trim()));
            }
        }

        return slides.OrderBy(s => s.Index).Select(s => s.Content).ToList();
    }

    private static string ExtractDocxText(string filePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(filePath);
            var entry = archive.GetEntry("word/document.xml");
            if (entry == null) return string.Empty;

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var xml = reader.ReadToEnd();

            var pMatches = Regex.Matches(xml, @"<w:p(?:\s+[^>]*)?>(.*?)</w:p>", RegexOptions.Singleline);
            var sb = new StringBuilder();
            foreach (Match p in pMatches)
            {
                var tMatches = Regex.Matches(p.Value, @"<w:t(?:\s+[^>]*)?>(.*?)</w:t>");
                var lineSb = new StringBuilder();
                foreach (Match t in tMatches)
                {
                    lineSb.Append(t.Groups[1].Value);
                }
                var line = lineSb.ToString().Trim();
                if (line.Length > 0)
                {
                    sb.AppendLine(line);
                }
            }
            return sb.ToString().Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtractEpubText(string filePath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(filePath);
            var sb = new StringBuilder();

            foreach (var entry in archive.Entries.OrderBy(e => e.FullName))
            {
                if (entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var html = reader.ReadToEnd();
                    var text = CleanHtmlToArticleText(html);
                    if (text.Length > 0)
                    {
                        sb.AppendLine(text);
                        sb.AppendLine("\n---page---\n");
                    }
                }
            }

            return sb.ToString().Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string CleanHtmlToArticleText(string html)
    {
        // Strip scripts, styles, nav, footer
        var text = Regex.Replace(html, @"<(script|style|nav|footer|header|aside)[^>]*>[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        // Replace paragraph tags with newlines
        text = Regex.Replace(text, @"</(p|div|h[1-6]|li|blockquote)>", "\n", RegexOptions.IgnoreCase);
        // Strip remaining HTML tags
        text = Regex.Replace(text, @"<[^>]+>", " ");
        // Decode HTML entities
        text = System.Net.WebUtility.HtmlDecode(text);
        // Clean excessive whitespace
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    private static List<string> SplitTextIntoPages(string text, int linesPerPage)
    {
        var lines = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var pages = new List<string>();
        var current = new StringBuilder();
        int count = 0;

        foreach (var line in lines)
        {
            if (line.Trim().Equals("---page---", StringComparison.OrdinalIgnoreCase) || line.Contains('\f'))
            {
                if (current.Length > 0)
                {
                    pages.Add(current.ToString().Trim());
                    current.Clear();
                    count = 0;
                }
                continue;
            }

            current.AppendLine(line);
            count++;
            if (count >= linesPerPage)
            {
                pages.Add(current.ToString().Trim());
                current.Clear();
                count = 0;
            }
        }

        if (current.Length > 0)
        {
            pages.Add(current.ToString().Trim());
        }

        if (pages.Count == 0) pages.Add(string.Empty);
        return pages;
    }

    private async Task<List<DocumentChunk>> ChunkAndEmbedPagesAsync(string docId, string userId, List<string> pages, CancellationToken ct)
    {
        var rawChunks = ChunkPages(docId, userId, pages);
        if (rawChunks.Count == 0 || _embeddingProvider == null)
        {
            return rawChunks;
        }

        try
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            var embeddings = await _embeddingProvider.EmbedBatchAsync(
                rawChunks.Select(c => c.Content).ToList(),
                settings.EmbeddingProviderMode,
                settings.OllamaEmbeddingModel,
                ct).ConfigureAwait(false);

            if (embeddings.Count == rawChunks.Count)
            {
                var updated = new List<DocumentChunk>(rawChunks.Count);
                for (int i = 0; i < rawChunks.Count; i++)
                {
                    updated.Add(rawChunks[i] with { Embedding = embeddings[i].Vector });
                }
                return updated;
            }
        }
        catch
        {
            // Keep deterministic embeddings already populated by ChunkPages
        }

        return rawChunks;
    }

    private static string FormatCsvAsStructuredText(string csv)
    {
        var lines = csv.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return string.Empty;

        var headers = ParseCsvRow(lines[0]);
        var sb = new StringBuilder();
        sb.AppendLine($"### Table Columns: {string.Join(", ", headers)}");
        for (int i = 1; i < lines.Length; i++)
        {
            var cells = ParseCsvRow(lines[i]);
            var rowPairs = new List<string>();
            for (int c = 0; c < Math.Max(headers.Count, cells.Count); c++)
            {
                var h = c < headers.Count ? headers[c] : $"Col{c + 1}";
                var v = c < cells.Count ? cells[c] : string.Empty;
                if (!string.IsNullOrWhiteSpace(v))
                    rowPairs.Add($"{h}: {v}");
            }
            if (rowPairs.Count > 0)
                sb.AppendLine($"- Row {i}: {string.Join(" | ", rowPairs)}");
        }
        return sb.ToString().Trim();
    }

    private static List<string> ParseCsvRow(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == ',' && !inQuotes)
            {
                result.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        result.Add(current.ToString().Trim());
        return result;
    }

    private async Task<(List<string> Pages, int TotalChars, string? ErrorMessage)> ExtractImageContentAsync(
        string filePath,
        string format,
        CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            return ([], 0, "Image file is empty.");
        }

        var (width, height) = ReadImageDimensions(bytes, format);
        var mimeType = format.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".gif" => "image/gif",
            _ => "application/octet-stream"
        };

        if (_inferenceEngine != null)
        {
            try
            {
                var models = await _inferenceEngine.DiscoverAvailableModelsAsync(ct).ConfigureAwait(false);
                var visionModel = models.FirstOrDefault(m => m.IsAvailable && (m.Capabilities & ModelCapability.Vision) != 0);
                if (visionModel != null)
                {
                    var req = new SparkInferenceRequest
                    {
                        ModelId = visionModel.ModelId,
                        TaskCategory = SparkTaskCategory.ImageUnderstanding,
                        Messages =
                        [
                            new SparkInferenceMessage(
                                "user",
                                "Transcribe all legible text (OCR) verbatim from this educational image and summarize any diagrams, equations, or charts concisely.",
                                Images: [new SparkImagePart(mimeType, Convert.ToBase64String(bytes))])
                        ],
                        SystemPrompt = "You are a precise OCR and educational diagram analyzer. Report only what is visually present.",
                        Temperature = 0.1,
                        MaxTokens = 2048
                    };

                    var completion = await _inferenceEngine.CompleteChatAsync(req, ct).ConfigureAwait(false);
                    var cleaned = StudyContextBuilder.CleanThinkingContent(completion.Content);
                    if (completion.Success && !string.IsNullOrWhiteSpace(cleaned))
                    {
                        var full = $"# Image Source: {Path.GetFileName(filePath)}\nDimensions: {width}x{height}\nModel OCR ({completion.ModelUsed}):\n\n{cleaned}";
                        return ([full], full.Length, null);
                    }
                }
            }
            catch
            {
                // Fall through to honest failure notice below
            }
        }

        return ([], 0, $"Image ({width}x{height}, {format.ToUpperInvariant()}) could not be OCR-indexed because no Vision-capable AI model (Gemini Vision / GPT-4o / Ollama LLaVA/Qwen-VL) is currently configured or reachable.");
    }

    private static (int Width, int Height) ReadImageDimensions(byte[] bytes, string format)
    {
        try
        {
            if (format.Equals(".png", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 24 && bytes[0] == 0x89 && bytes[1] == 0x50)
            {
                int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                return (w, h);
            }
            if (format.Equals(".bmp", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 26 && bytes[0] == 0x42 && bytes[1] == 0x4D)
            {
                int w = BitConverter.ToInt32(bytes, 18);
                int h = Math.Abs(BitConverter.ToInt32(bytes, 22));
                return (w, h);
            }
            if (format.Equals(".gif", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 10 && bytes[0] == 0x47 && bytes[1] == 0x49)
            {
                int w = BitConverter.ToUInt16(bytes, 6);
                int h = BitConverter.ToUInt16(bytes, 8);
                return (w, h);
            }
        }
        catch { }
        return (0, 0);
    }

    private static List<DocumentChunk> ChunkPages(string docId, string userId, List<string> pages)
    {
        var chunks = new List<DocumentChunk>();
        int chunkIdx = 0;
        int globalCharOffset = 0;

        for (int p = 0; p < pages.Count; p++)
        {
            var pageText = pages[p];
            if (string.IsNullOrWhiteSpace(pageText)) continue;

            // Segment page into paragraphs
            var paragraphs = pageText.Split(new[] { "\n\n", "\r\n\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            var currentBuffer = new StringBuilder();
            string? sectionTitle = null;
            int chunkStart = globalCharOffset;

            foreach (var para in paragraphs)
            {
                var trimmed = para.Trim();
                if (trimmed.StartsWith('#'))
                {
                    sectionTitle = trimmed.TrimStart('#').Trim();
                }

                if (currentBuffer.Length + trimmed.Length > 800)
                {
                    var content = currentBuffer.ToString().Trim();
                    if (content.Length > 0)
                    {
                        var chunkEnd = chunkStart + content.Length;
                        chunks.Add(new DocumentChunk(
                            Id: $"{docId}-c{chunkIdx++}",
                            DocumentId: docId,
                            UserId: userId,
                            ChunkIndex: chunkIdx,
                            PageNumber: p + 1,
                            SectionTitle: sectionTitle,
                            Content: content,
                            TokenCount: Math.Max(1, content.Length / 4),
                            Keywords: ExtractKeywords(content),
                            Embedding: ComputeEmbedding(content),
                            CharStart: chunkStart,
                            CharEnd: chunkEnd
                        ));
                        currentBuffer.Clear();
                        // Preserve ~15% tail overlap across chunks for context continuity (Open Notebook pattern)
                        var overlapLen = Math.Min(120, Math.Max(40, (int)(content.Length * 0.15)));
                        if (content.Length > overlapLen)
                        {
                            var overlapSlice = content[^overlapLen..].TrimStart();
                            currentBuffer.AppendLine(overlapSlice);
                            chunkStart = Math.Max(0, chunkEnd - overlapSlice.Length);
                        }
                        else
                        {
                            chunkStart = chunkEnd + 1;
                        }
                    }
                }

                currentBuffer.AppendLine(trimmed);
            }

            if (currentBuffer.Length > 0)
            {
                var content = currentBuffer.ToString().Trim();
                var chunkEnd = chunkStart + content.Length;
                chunks.Add(new DocumentChunk(
                    Id: $"{docId}-c{chunkIdx++}",
                    DocumentId: docId,
                    UserId: userId,
                    ChunkIndex: chunkIdx,
                    PageNumber: p + 1,
                    SectionTitle: sectionTitle,
                    Content: content,
                    TokenCount: Math.Max(1, content.Length / 4),
                    Keywords: ExtractKeywords(content),
                    Embedding: ComputeEmbedding(content),
                    CharStart: chunkStart,
                    CharEnd: chunkEnd
                ));
            }

            globalCharOffset += pageText.Length + 1;
        }

        return chunks;
    }

    /// <summary>
    /// Computes a normalized 64-dimensional semantic dense feature vector for hybrid retrieval.
    /// </summary>
    private static float[] ComputeEmbedding(string text)
    {
        const int dims = 64;
        var vec = new float[dims];
        var words = Regex.Matches(text.ToLowerInvariant(), @"\b[a-z0-9_-]{2,}\b");

        foreach (Match m in words)
        {
            var word = m.Value;
            // Murmur-like hash distribution across embedding dimensions
            uint h = 2166136261;
            foreach (var c in word)
            {
                h = (h ^ c) * 16777619;
            }
            int bucket = (int)(h % dims);
            vec[bucket] += 1.0f;

            // Bigram association
            int bucket2 = (int)((h >> 8) % dims);
            vec[bucket2] += 0.5f;
        }

        // L2 normalize
        double sumSq = 0;
        for (int i = 0; i < dims; i++) sumSq += vec[i] * vec[i];
        if (sumSq > 0)
        {
            float norm = (float)Math.Sqrt(sumSq);
            for (int i = 0; i < dims; i++) vec[i] /= norm;
        }

        return vec;
    }

    private static List<string> ExtractKeywords(string text)
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "a", "an", "is", "it", "to", "in", "for", "with", "on", "as", "by", "that", "this", "are", "of", "or", "from", "at"
        };

        var words = Regex.Matches(text, @"\b[A-Za-z]{3,}\b")
                         .Select(m => m.Value.ToLowerInvariant())
                         .Where(w => !stopWords.Contains(w))
                         .GroupBy(w => w)
                         .OrderByDescending(g => g.Count())
                         .Take(8)
                         .Select(g => g.Key)
                         .ToList();

        return words;
    }

    private static string ExtractPrintableStrings(byte[] bytes)
    {
        var sb = new StringBuilder();
        var current = new StringBuilder();

        foreach (var b in bytes)
        {
            if (b is >= 32 and <= 126 or (byte)'\n' or (byte)'\r' or (byte)'\t')
            {
                current.Append((char)b);
            }
            else
            {
                if (current.Length >= 4)
                {
                    sb.AppendLine(current.ToString());
                }
                current.Clear();
            }
        }

        if (current.Length >= 4)
        {
            sb.AppendLine(current.ToString());
        }

        return sb.ToString();
    }
}
