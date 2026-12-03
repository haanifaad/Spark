using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Study.Domain;

// ══════════════════════════════════════════════════════════════════════
// Flashcard & SM-2 Spaced Repetition Models
// ══════════════════════════════════════════════════════════════════════

public enum FlashcardDifficulty
{
    Easy = 1,
    Medium = 2,
    Hard = 3
}

public sealed record StudyFlashcard
{
    public required string Id { get; init; }
    public required string DeckId { get; init; }
    public required string Front { get; set; }
    public required string Back { get; set; }
    public FlashcardDifficulty Difficulty { get; set; } = FlashcardDifficulty.Medium;
    public string? SourceDocumentTitle { get; set; }
    public int PageNumber { get; set; } = 1;
    public string? SourceChunkId { get; set; }
    public string? Hint { get; set; }
    public string? Topic { get; set; }

    // SuperMemo SM-2 Spaced Repetition State
    public double EaseFactor { get; set; } = 2.5;
    public int IntervalDays { get; set; } = 1;
    public int Repetitions { get; set; } = 0;
    public DateTime NextReviewUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastReviewedUtc { get; set; }
    public int LastQualityScore { get; set; } = -1; // 0 to 5
}

public sealed record StudyFlashcardDeck
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Description { get; set; } = string.Empty;
    public List<StudyFlashcard> Cards { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

// ══════════════════════════════════════════════════════════════════════
// Interactive Quiz Models
// ══════════════════════════════════════════════════════════════════════

public enum QuizQuestionType
{
    MultipleChoice = 0,
    TrueFalse = 1,
    ShortAnswer = 2,
    FillInTheBlank = 3
}

public sealed record QuizQuestion
{
    public required string Id { get; init; }
    public required string QuestionText { get; init; }
    public QuizQuestionType QuestionType { get; init; } = QuizQuestionType.MultipleChoice;
    public FlashcardDifficulty Difficulty { get; init; } = FlashcardDifficulty.Medium;
    public string? Topic { get; init; }
    public List<string> Options { get; init; } = [];
    public int CorrectOptionIndex { get; init; } = 0;
    public List<string> AcceptedKeywords { get; init; } = [];
    public string Explanation { get; init; } = string.Empty;
    public string? DocumentTitle { get; init; }
    public int PageNumber { get; init; } = 1;
    public string? SourceCitationText { get; init; }
    public int? UserSelectedOptionIndex { get; set; }
    public string? UserTextAnswer { get; set; }
    public bool? IsCorrect { get; set; }
}

public sealed record StudyQuizDeck
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Topic { get; set; } = string.Empty;
    public FlashcardDifficulty Difficulty { get; init; } = FlashcardDifficulty.Medium;
    public int TimeLimitSeconds { get; init; } = 0; // 0 = untimed
    public int ElapsedSeconds { get; set; } = 0;
    public List<QuizQuestion> Questions { get; init; } = [];
    public List<string> WeakTopics { get; set; } = [];
    public string PerformanceSummary { get; set; } = string.Empty;
    public string? ModelUsed { get; set; }
    public string? LimitationNotice { get; set; }
    public int TotalScore { get; set; } = 0;
    public int MaxScore { get; set; } = 0;
    public bool IsCompleted { get; set; } = false;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
}

// ══════════════════════════════════════════════════════════════════════
// Interactive Mind Map Models
// ══════════════════════════════════════════════════════════════════════

public sealed record MindMapNode
{
    public required string Id { get; init; }
    public required string Label { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? ParentId { get; set; }
    public int Level { get; set; } = 0;
    public string? LinkedChunkId { get; set; }
    public string? DocumentTitle { get; set; }
    public int PageNumber { get; set; } = 1;
    public List<string> Tags { get; init; } = [];
    public List<string> ChildrenIds { get; init; } = [];
    public bool IsExpanded { get; set; } = true;
}

public sealed record MindMapEdge
{
    public required string SourceId { get; init; }
    public required string TargetId { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed record StudyMindMap
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public required string RootConcept { get; set; }
    public List<MindMapNode> Nodes { get; init; } = [];
    public List<MindMapEdge> Edges { get; init; } = [];
    public string MermaidCode { get; set; } = string.Empty;
    public string? ModelUsed { get; set; }
    public string? LimitationNotice { get; set; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

// ══════════════════════════════════════════════════════════════════════
// Audio Overview (AI Podcast) Models
// ══════════════════════════════════════════════════════════════════════

public sealed record AudioDialogueTurn
{
    public required string Speaker { get; init; } // e.g. "Host 1 (Alex)" or "Host 2 (Maya)"
    public required string SpeechText { get; init; }
    public double EstimatedDurationSeconds { get; init; } = 5.0;
    public string? SupportingCitation { get; init; }
}

public sealed record StudyAudioOverview
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<AudioDialogueTurn> DialogueTurns { get; init; } = [];
    public double TotalDurationSeconds { get; set; } = 0.0;
    public string AudioFormat { get; set; } = "wav";
    public string? AudioFilePath { get; set; }
    public bool IsAudioSynthesized { get; set; } = false;
    public string? TtsProviderUsed { get; set; }
    public string? ModelUsed { get; set; }
    public string? LimitationNotice { get; set; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

// ══════════════════════════════════════════════════════════════════════
// Video Overview (Narrated Visual Slides) Models
// ══════════════════════════════════════════════════════════════════════

public sealed record VideoSlide
{
    public int SlideNumber { get; init; }
    public required string Title { get; init; }
    public List<string> BulletPoints { get; init; } = [];
    public string KeyTakeaway { get; init; } = string.Empty;
    public string VisualDescription { get; init; } = string.Empty;
    public string NarratorVoiceover { get; init; } = string.Empty;
    public double DurationSeconds { get; init; } = 15.0;
    public string? SourceReference { get; init; }
}

public sealed record StudyVideoOverview
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string Summary { get; set; } = string.Empty;
    public List<VideoSlide> Slides { get; init; } = [];
    public double TotalDurationSeconds { get; set; } = 0.0;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

// ══════════════════════════════════════════════════════════════════════
// Study Guide & FAQ Document Models
// ══════════════════════════════════════════════════════════════════════

public sealed record StudyGuideDocument
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public string ExecutiveSummary { get; set; } = string.Empty;
    public Dictionary<string, string> KeyConceptsAndDefinitions { get; init; } = [];
    public List<string> KeyTakeaways { get; init; } = [];
    public List<string> ReviewQuestions { get; init; } = [];
    public List<string> EssayOrDiscussionPrompts { get; init; } = [];
    public string FullMarkdownContent { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record FaqItem
{
    public required string Question { get; init; }
    public required string Answer { get; init; }
    public string? SourceCitation { get; init; }
}

public sealed record StudyFaqDocument
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Title { get; set; }
    public List<FaqItem> Items { get; init; } = [];
    public string? ModelUsed { get; set; }
    public string? LimitationNotice { get; set; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

// ══════════════════════════════════════════════════════════════════════
// Independent Study Materials (12 Specialized Types)
// ══════════════════════════════════════════════════════════════════════

public enum StudyMaterialKind
{
    StudyGuide = 0,
    ChapterSummary = 1,
    KeyConcepts = 2,
    ImportantDefinitions = 3,
    ImportantQuestions = 4,
    ShortAnswerQuestions = 5,
    LongAnswerQuestions = 6,
    EssayQuestions = 7,
    RevisionSheet = 8,
    ConceptExplanation = 9,
    Glossary = 10,
    LearningObjectives = 11
}

public sealed record StudyMaterialDocument
{
    public required string Id { get; init; }
    public required string NotebookId { get; init; }
    public required string UserId { get; init; }
    public required StudyMaterialKind MaterialKind { get; init; }
    public required string Title { get; set; }
    public string? TopicFocus { get; set; }
    public string MarkdownContent { get; set; } = string.Empty;
    public List<string> SourceDocumentIds { get; init; } = [];
    public bool IsLlmGenerated { get; init; }
    public string? ModelUsed { get; init; }
    public string? LimitationNotice { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
