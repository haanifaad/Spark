using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Study.Domain;

/// <summary>
/// First-class Notebook container grouping sources, active grounding scope, conversations, and studio artifacts.
/// Inspired by Google NotebookLM's persistent notebook model.
/// </summary>
public sealed record StudyNotebook
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? CourseId { get; set; }
    public List<string> SourceDocumentIds { get; init; } = [];
    public List<string> ActiveSourceIds { get; init; } = [];
    public List<string> NoteIds { get; init; } = [];
    public List<string> StudioArtifactIds { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, string> Metadata { get; init; } = [];
}

/// <summary>
/// User note or pinned excerpt stored within a notebook.
/// </summary>
public sealed record StudyNotebookNote
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Content { get; set; } = string.Empty;
    public List<StudyChunkCitation> PinnedCitations { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Studio artifact representation (Audio overview, Video overview, Mind map, Study guide, Quiz deck, Flashcard deck).
/// </summary>
public enum StudioArtifactKind
{
    AudioOverview = 0,
    VideoOverview = 1,
    MindMap = 2,
    StudyGuide = 3,
    FlashcardDeck = 4,
    QuizDeck = 5,
    FaqDocument = 6,
    ReportDocument = 7,
    CustomDocument = 8
}

public sealed record StudioArtifact
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required StudioArtifactKind Kind { get; init; }
    public required string Title { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string ContentJsonOrMarkdown { get; set; } = string.Empty;
    public List<string> SourceDocumentIds { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public Dictionary<string, string> Metadata { get; init; } = [];
}
