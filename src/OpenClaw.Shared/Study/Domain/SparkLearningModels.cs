using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Study.Domain;

public enum NcertGradeLevel
{
    Class9 = 9,
    Class10 = 10,
    Class11 = 11,
    Class12 = 12
}

public enum NcertSubject
{
    Mathematics = 0,
    Physics = 1,
    Chemistry = 2,
    Biology = 3,
    ComputerScience = 4,
    English = 5,
    SocialScience = 6
}

public enum BoardQuestionType
{
    VeryShortAnswer_1Mark = 1,
    ShortAnswer_2Mark = 2,
    LongAnswer_3Mark = 3,
    CaseStudy_4Mark = 4,
    Essay_5Mark = 5
}

public sealed record NcertCurriculumItem
{
    public required string Id { get; init; }
    public required NcertGradeLevel Grade { get; init; }
    public required NcertSubject Subject { get; init; }
    public required int ChapterNumber { get; init; }
    public required string ChapterTitle { get; init; }
    public List<string> Topics { get; init; } = [];
    public List<string> KeyFormulasOrConcepts { get; init; } = [];
}

public sealed record BoardStyleQuestion
{
    public required string Id { get; init; }
    public required NcertGradeLevel Grade { get; init; }
    public required NcertSubject Subject { get; init; }
    public required string ChapterTitle { get; init; }
    public required BoardQuestionType QuestionType { get; init; }
    public int Marks { get; init; } = 1;
    public required string QuestionText { get; init; }
    public required string MarkingSchemeAndSolution { get; init; }
    public string StepByStepGuide { get; init; } = string.Empty;
    public string CommonPitfallsToAvoid { get; init; } = string.Empty;
    public string MalayalamBilingualExplanation { get; init; } = string.Empty;
}

public sealed record StudentLearningProgress
{
    public required string UserId { get; init; }
    public NcertGradeLevel GradeLevel { get; set; } = NcertGradeLevel.Class10;
    public int ProblemsAttempted { get; set; } = 0;
    public int ProblemsSolvedCorrectly { get; set; } = 0;
    public Dictionary<string, int> WeakTopicScores { get; set; } = [];
    public Dictionary<string, int> MasteredTopicScores { get; set; } = [];
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
}
