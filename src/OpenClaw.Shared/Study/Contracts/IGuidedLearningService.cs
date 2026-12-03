using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

/// <summary>
/// Interactive stateful Guided Learning workflow:
/// Diagnostic assessment -> Progressive explanation -> Comprehension checks -> Misconception remediation -> Revision plan.
/// </summary>
public interface IGuidedLearningService
{
    Task<GuidedLearningSession> StartSessionAsync(
        string? notebookId,
        string topic,
        EducationLevel level = EducationLevel.University,
        LearningLanguage language = LearningLanguage.English,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default);

    Task<GuidedLearningSession> SubmitLearnerResponseAsync(
        string sessionId,
        string learnerResponse,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default);

    Task<GuidedLearningSession?> GetSessionAsync(
        string sessionId,
        string userId = "default",
        CancellationToken ct = default);

    Task<IReadOnlyList<GuidedLearningSession>> ListSessionsAsync(
        string userId = "default",
        CancellationToken ct = default);
}
