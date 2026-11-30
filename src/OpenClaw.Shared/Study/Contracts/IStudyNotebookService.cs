using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

public interface IStudyNotebookService
{
    Task<StudyNotebook> CreateNotebookAsync(
        string title,
        string? description = null,
        string? courseId = null,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebook?> GetNotebookAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default);

    Task<IReadOnlyList<StudyNotebook>> ListNotebooksAsync(
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebook> UpdateNotebookAsync(
        StudyNotebook notebook,
        string userId = "default",
        CancellationToken ct = default);

    Task<bool> DeleteNotebookAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebook> AddSourceAsync(
        string notebookId,
        string documentId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebook> RemoveSourceAsync(
        string notebookId,
        string documentId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebook> SetActiveSourcesAsync(
        string notebookId,
        IEnumerable<string> activeSourceIds,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyNotebookNote> CreateNoteAsync(
        string notebookId,
        string title,
        string content,
        List<StudyChunkCitation>? citations = null,
        string userId = "default",
        CancellationToken ct = default);

    Task<IReadOnlyList<StudyNotebookNote>> ListNotesAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default);

    Task<bool> DeleteNoteAsync(
        string noteId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudioArtifact> SaveStudioArtifactAsync(
        StudioArtifact artifact,
        string userId = "default",
        CancellationToken ct = default);

    Task<IReadOnlyList<StudioArtifact>> ListStudioArtifactsAsync(
        string notebookId,
        StudioArtifactKind? filterKind = null,
        string userId = "default",
        CancellationToken ct = default);

    Task<bool> DeleteStudioArtifactAsync(
        string artifactId,
        string userId = "default",
        CancellationToken ct = default);
}
