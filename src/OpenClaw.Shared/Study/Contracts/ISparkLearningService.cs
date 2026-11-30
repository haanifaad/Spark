using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

public interface ISparkLearningService
{
    IReadOnlyList<NcertCurriculumItem> GetCurriculum(NcertGradeLevel grade, NcertSubject? subject = null);

    Task<IReadOnlyList<BoardStyleQuestion>> GenerateBoardQuestionsAsync(
        NcertGradeLevel grade,
        NcertSubject subject,
        string chapterOrTopic,
        int count = 3,
        CancellationToken ct = default);

    Task<string> ExplainConceptBilingualAsync(
        string topic,
        NcertGradeLevel grade,
        TeachingMode mode = TeachingMode.StepByStep,
        LearningLanguage language = LearningLanguage.Malayalam,
        CancellationToken ct = default);

    Task<StudentLearningProgress> RecordTopicAttemptAsync(
        string userId,
        string topicTag,
        bool isSuccess,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetRecommendedRevisionTopicsAsync(
        string userId,
        CancellationToken ct = default);
}
