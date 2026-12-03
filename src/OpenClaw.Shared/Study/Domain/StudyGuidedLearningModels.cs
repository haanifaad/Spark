using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Study.Domain;

public enum GuidedLearningStage
{
    DiagnosticAssessment = 0,
    ProgressiveExplanation = 1,
    ComprehensionCheck = 2,
    MisconceptionRemediation = 3,
    MasteryComplete = 4
}

public sealed record GuidedLearningTurn
{
    public required string Id { get; init; }
    public required string Role { get; init; } // "Tutor" or "Learner"
    public required GuidedLearningStage Stage { get; init; }
    public required string Content { get; init; }
    public string? AnalogyOrExample { get; init; }
    public string? ComprehensionQuestion { get; init; }
    public string? EvaluationFeedback { get; init; }
    public List<string> DetectedMisconceptions { get; init; } = [];
    public string? ModelUsed { get; init; }
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
}

public sealed record GuidedLearningSession
{
    public required string Id { get; init; }
    public string? NotebookId { get; init; }
    public required string UserId { get; init; }
    public required string Topic { get; init; }
    public GuidedLearningStage CurrentStage { get; set; } = GuidedLearningStage.DiagnosticAssessment;
    public EducationLevel Level { get; set; } = EducationLevel.University;
    public LearningLanguage Language { get; set; } = LearningLanguage.English;
    public int UnderstandingScore { get; set; } = 0; // 0 to 100
    public List<string> MasteredObjectives { get; init; } = [];
    public List<string> IdentifiedMisconceptions { get; init; } = [];
    public List<string> RevisionRecommendations { get; init; } = [];
    public List<GuidedLearningTurn> Turns { get; init; } = [];
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
