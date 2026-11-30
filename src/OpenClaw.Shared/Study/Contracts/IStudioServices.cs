using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

public interface IAudioOverviewService
{
    Task<StudyAudioOverview> GenerateAudioOverviewAsync(
        string notebookId,
        string? promptInstructions = null,
        string userId = "default",
        CancellationToken ct = default);
}

public interface IVideoOverviewService
{
    Task<StudyVideoOverview> GenerateVideoOverviewAsync(
        string notebookId,
        string? promptInstructions = null,
        string userId = "default",
        CancellationToken ct = default);
}

public interface IMindMapService
{
    Task<StudyMindMap> GenerateMindMapAsync(
        string notebookId,
        string? focalTopic = null,
        string userId = "default",
        CancellationToken ct = default);
}

public interface IStudyGuideService
{
    Task<StudyGuideDocument> GenerateStudyGuideAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyFaqDocument> GenerateFaqAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default);
}

public interface ISpacedRepetitionService
{
    Task<StudyFlashcardDeck> GenerateFlashcardDeckAsync(
        string notebookId,
        int cardCount = 8,
        FlashcardDifficulty difficulty = FlashcardDifficulty.Medium,
        string userId = "default",
        CancellationToken ct = default);

    Task<IReadOnlyList<StudyFlashcard>> GetDueFlashcardsAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyFlashcard> RecordCardReviewAsync(
        string deckId,
        string cardId,
        int qualityScore0To5,
        string userId = "default",
        CancellationToken ct = default);
}

public interface IQuizService
{
    Task<StudyQuizDeck> GenerateQuizAsync(
        string notebookId,
        int questionCount = 5,
        QuizQuestionType questionType = QuizQuestionType.MultipleChoice,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyQuizDeck> SubmitAnswerAsync(
        string deckId,
        string questionId,
        int selectedOptionIndex,
        string userId = "default",
        CancellationToken ct = default);

    Task<StudyQuizDeck> ResetQuizAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default);
}
