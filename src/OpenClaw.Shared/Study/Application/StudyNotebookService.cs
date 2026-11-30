using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Application;

public sealed class StudyNotebookService : IStudyNotebookService
{
    private readonly IStudyDataStore _dataStore;

    public StudyNotebookService(IStudyDataStore dataStore)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
    }

    public async Task<StudyNotebook> CreateNotebookAsync(
        string title,
        string? description = null,
        string? courseId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var notebook = new StudyNotebook
        {
            Id = "nb-" + Guid.NewGuid().ToString("N")[..12],
            UserId = userId,
            Title = title.Trim(),
            Description = description?.Trim() ?? string.Empty,
            CourseId = courseId,
            SourceDocumentIds = [],
            ActiveSourceIds = [],
            NoteIds = [],
            StudioArtifactIds = [],
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        return await _dataStore.SaveNotebookAsync(notebook, userId, ct);
    }

    public async Task<StudyNotebook?> GetNotebookAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        return await _dataStore.GetNotebookAsync(notebookId, userId, ct);
    }

    public async Task<IReadOnlyList<StudyNotebook>> ListNotebooksAsync(
        string userId = "default",
        CancellationToken ct = default)
    {
        return await _dataStore.ListNotebooksAsync(userId, ct);
    }

    public async Task<StudyNotebook> UpdateNotebookAsync(
        StudyNotebook notebook,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(notebook);
        return await _dataStore.SaveNotebookAsync(notebook, userId, ct);
    }

    public async Task<bool> DeleteNotebookAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        return await _dataStore.DeleteNotebookAsync(notebookId, userId, ct);
    }

    public async Task<StudyNotebook> AddSourceAsync(
        string notebookId,
        string documentId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        var notebook = await _dataStore.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null)
        {
            throw new KeyNotFoundException($"Notebook '{notebookId}' was not found.");
        }

        if (!notebook.SourceDocumentIds.Contains(documentId, StringComparer.OrdinalIgnoreCase))
        {
            notebook.SourceDocumentIds.Add(documentId);
        }

        // By default, newly added sources become active for grounding
        if (!notebook.ActiveSourceIds.Contains(documentId, StringComparer.OrdinalIgnoreCase))
        {
            notebook.ActiveSourceIds.Add(documentId);
        }

        return await _dataStore.SaveNotebookAsync(notebook, userId, ct);
    }

    public async Task<StudyNotebook> RemoveSourceAsync(
        string notebookId,
        string documentId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentId);

        var notebook = await _dataStore.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null)
        {
            throw new KeyNotFoundException($"Notebook '{notebookId}' was not found.");
        }

        notebook.SourceDocumentIds.RemoveAll(id => string.Equals(id, documentId, StringComparison.OrdinalIgnoreCase));
        notebook.ActiveSourceIds.RemoveAll(id => string.Equals(id, documentId, StringComparison.OrdinalIgnoreCase));

        return await _dataStore.SaveNotebookAsync(notebook, userId, ct);
    }

    public async Task<StudyNotebook> SetActiveSourcesAsync(
        string notebookId,
        IEnumerable<string> activeSourceIds,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        ArgumentNullException.ThrowIfNull(activeSourceIds);

        var notebook = await _dataStore.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null)
        {
            throw new KeyNotFoundException($"Notebook '{notebookId}' was not found.");
        }

        notebook.ActiveSourceIds.Clear();
        foreach (var id in activeSourceIds)
        {
            if (notebook.SourceDocumentIds.Contains(id, StringComparer.OrdinalIgnoreCase) &&
                !notebook.ActiveSourceIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                notebook.ActiveSourceIds.Add(id);
            }
        }

        return await _dataStore.SaveNotebookAsync(notebook, userId, ct);
    }

    public async Task<StudyNotebookNote> CreateNoteAsync(
        string notebookId,
        string title,
        string content,
        List<StudyChunkCitation>? citations = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notebookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        var note = new StudyNotebookNote
        {
            Id = "note-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = title.Trim(),
            Content = content ?? string.Empty,
            PinnedCitations = citations ?? [],
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        var saved = await _dataStore.SaveNotebookNoteAsync(note, userId, ct);

        // Link note to notebook
        var notebook = await _dataStore.GetNotebookAsync(notebookId, userId, ct);
        if (notebook != null && !notebook.NoteIds.Contains(saved.Id, StringComparer.OrdinalIgnoreCase))
        {
            notebook.NoteIds.Add(saved.Id);
            await _dataStore.SaveNotebookAsync(notebook, userId, ct);
        }

        return saved;
    }

    public async Task<IReadOnlyList<StudyNotebookNote>> ListNotesAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        return await _dataStore.ListNotebookNotesAsync(notebookId, userId, ct);
    }

    public async Task<bool> DeleteNoteAsync(
        string noteId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        var note = await _dataStore.GetNotebookNoteAsync(noteId, userId, ct);
        if (note != null)
        {
            var notebook = await _dataStore.GetNotebookAsync(note.NotebookId, userId, ct);
            if (notebook != null)
            {
                notebook.NoteIds.RemoveAll(id => string.Equals(id, noteId, StringComparison.OrdinalIgnoreCase));
                await _dataStore.SaveNotebookAsync(notebook, userId, ct);
            }
        }
        return await _dataStore.DeleteNotebookNoteAsync(noteId, userId, ct);
    }

    public async Task<StudioArtifact> SaveStudioArtifactAsync(
        StudioArtifact artifact,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var saved = await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);

        var notebook = await _dataStore.GetNotebookAsync(artifact.NotebookId, userId, ct);
        if (notebook != null && !notebook.StudioArtifactIds.Contains(saved.Id, StringComparer.OrdinalIgnoreCase))
        {
            notebook.StudioArtifactIds.Add(saved.Id);
            await _dataStore.SaveNotebookAsync(notebook, userId, ct);
        }

        return saved;
    }

    public async Task<IReadOnlyList<StudioArtifact>> ListStudioArtifactsAsync(
        string notebookId,
        StudioArtifactKind? filterKind = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        return await _dataStore.ListStudioArtifactsAsync(notebookId, filterKind, userId, ct);
    }

    public async Task<bool> DeleteStudioArtifactAsync(
        string artifactId,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactId);
        var artifact = await _dataStore.GetStudioArtifactAsync(artifactId, userId, ct);
        if (artifact != null)
        {
            var notebook = await _dataStore.GetNotebookAsync(artifact.NotebookId, userId, ct);
            if (notebook != null)
            {
                notebook.StudioArtifactIds.RemoveAll(id => string.Equals(id, artifactId, StringComparison.OrdinalIgnoreCase));
                await _dataStore.SaveNotebookAsync(notebook, userId, ct);
            }
        }
        return await _dataStore.DeleteStudioArtifactAsync(artifactId, userId, ct);
    }
}
