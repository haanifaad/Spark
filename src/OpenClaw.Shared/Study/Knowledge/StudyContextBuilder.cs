using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Knowledge;

/// <summary>
/// Token-budgeted notebook context builder and response sanitizer inspired by
/// Open Notebook's context_builder.py and text_utils.py.
/// </summary>
public static class StudyContextBuilder
{
    public const string TruncationNotice = "\n\n[Source context truncated to fit model token budget.]";

    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        return Math.Max(1, (int)Math.Ceiling(text.Length / 3.8));
    }

    /// <summary>
    /// Strips &lt;think&gt;...&lt;/think&gt; reasoning blocks from extended-thinking LLMs before parsing JSON or rendering answers.
    /// </summary>
    public static string CleanThinkingContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        if (content.Length > 150_000) return content.Trim();

        var cleaned = Regex.Replace(content, @"<think>[\s\S]*?</think>", string.Empty, RegexOptions.IgnoreCase);
        // Handle malformed unclosed/missing opening <think> tag
        var closingIdx = cleaned.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (closingIdx >= 0 && !cleaned[..closingIdx].Contains("<think>", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned[(closingIdx + "</think>".Length)..];
        }
        return cleaned.Trim();
    }

    public static async Task<string> BuildNotebookContextAsync(
        StudyNotebook notebook,
        IStudyDataStore dataStore,
        string userId = "default",
        int maxTokenBudget = 6000,
        int maxChunksPerSource = 6,
        bool includePinnedNotes = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notebook);
        ArgumentNullException.ThrowIfNull(dataStore);

        var sourceIds = notebook.ActiveSourceIds.Count > 0
            ? notebook.ActiveSourceIds
            : notebook.SourceDocumentIds;

        var sb = new StringBuilder();
        int usedTokens = 0;

        foreach (var docId in sourceIds)
        {
            ct.ThrowIfCancellationRequested();
            var doc = await dataStore.GetStudyDocumentAsync(docId, userId, ct).ConfigureAwait(false);
            if (doc == null || doc.Status == DocumentProcessingStatus.Failed) continue;

            var chunks = await dataStore.GetDocumentChunksAsync(docId, userId, ct).ConfigureAwait(false);
            if (chunks.Count == 0) continue;

            var header = $"### Source: {doc.Title} (ID: {doc.Id}, Format: {doc.Format})\n";
            if (usedTokens + EstimateTokens(header) >= maxTokenBudget)
            {
                sb.AppendLine(TruncationNotice);
                break;
            }

            sb.Append(header);
            usedTokens += EstimateTokens(header);

            foreach (var chunk in chunks.Take(maxChunksPerSource))
            {
                var block = $"- [Chunk {chunk.Id} | Page {chunk.PageNumber}{(string.IsNullOrWhiteSpace(chunk.SectionTitle) ? "" : " | " + chunk.SectionTitle)}]\n{chunk.Content}\n";
                var blockTokens = EstimateTokens(block);
                if (usedTokens + blockTokens > maxTokenBudget)
                {
                    sb.AppendLine(TruncationNotice);
                    return sb.ToString().Trim();
                }
                sb.AppendLine(block);
                usedTokens += blockTokens;
            }
        }

        if (includePinnedNotes)
        {
            var notes = await dataStore.ListNotebookNotesAsync(notebook.Id, userId, ct).ConfigureAwait(false);
            foreach (var note in notes)
            {
                var noteBlock = $"### Note: {note.Title}\n{note.Content}\n";
                var tokens = EstimateTokens(noteBlock);
                if (usedTokens + tokens > maxTokenBudget)
                {
                    sb.AppendLine(TruncationNotice);
                    break;
                }
                sb.AppendLine(noteBlock);
                usedTokens += tokens;
            }
        }

        return sb.Length == 0
            ? $"[Notebook '{notebook.Title}' currently has no indexed source content.]"
            : sb.ToString().Trim();
    }
}
