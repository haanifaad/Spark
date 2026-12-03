using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Knowledge;

namespace OpenClaw.Shared.Study.Application;

/// <summary>
/// Interactive stateful Guided Learning service implementing progressive teaching:
/// Diagnostic Assessment -> Progressive Concept Explanation with Examples/Analogies ->
/// Comprehension Check -> Misconception Remediation -> Mastery & Revision Roadmap.
/// </summary>
public sealed class StudyGuidedLearningService : IGuidedLearningService
{
    private readonly IStudyDataStore _dataStore;
    private readonly IStudyNotebookService _notebookService;
    private readonly ISparkInferenceEngine? _inferenceEngine;

    public StudyGuidedLearningService(
        IStudyDataStore dataStore,
        IStudyNotebookService notebookService,
        ISparkInferenceEngine? inferenceEngine = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _notebookService = notebookService ?? throw new ArgumentNullException(nameof(notebookService));
        _inferenceEngine = inferenceEngine;
    }

    public async Task<GuidedLearningSession> StartSessionAsync(
        string? notebookId,
        string topic,
        EducationLevel level = EducationLevel.University,
        LearningLanguage language = LearningLanguage.English,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);

        var context = await LoadTopicContextAsync(notebookId, topic, userId, ct).ConfigureAwait(false);
        var session = new GuidedLearningSession
        {
            Id = "guide-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Topic = topic.Trim(),
            CurrentStage = GuidedLearningStage.DiagnosticAssessment,
            Level = level,
            Language = language,
            UnderstandingScore = 20
        };

        GuidedLearningTurn openingTurn;
        if (_inferenceEngine != null)
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            var effectiveModel = !string.IsNullOrWhiteSpace(modelId) ? modelId : settings.PreferredModelId;
            var langNote = language == LearningLanguage.Malayalam
                ? "Respond in natural Malayalam while keeping technical terms in English."
                : "Respond in clear English.";

            var sysPrompt = $@"You are an interactive Guided Learning Coach. Do NOT dump the final answer all at once.
Stage 1: Diagnostic Assessment & Hook.
1. Briefly frame why '{topic}' matters for a {level} learner (2–3 sentences grounded in sources if provided).
2. Give a concrete real-world analogy.
3. Ask ONE calibrated diagnostic question to assess the learner's prior understanding.
{langNote}
Return JSON ONLY:
{{ ""explanation"": ""..."", ""analogy"": ""..."", ""question"": ""..."" }}";

            try
            {
                var resp = await _inferenceEngine.CompleteChatAsync(new SparkInferenceRequest
                {
                    ModelId = effectiveModel,
                    SystemPrompt = sysPrompt,
                    Messages = [new SparkInferenceMessage("user", $"Topic: {topic}\n\n{context}")],
                    Temperature = 0.35,
                    MaxTokens = 1000,
                    TaskCategory = SparkTaskCategory.SimpleConversation
                }, ct).ConfigureAwait(false);

                var cleaned = StudyContextBuilder.CleanThinkingContent(resp.Content);
                if (resp.Success && TryParseCoachTurn(cleaned, out var exp, out var analogy, out var q, out _, out _, out _))
                {
                    openingTurn = new GuidedLearningTurn
                    {
                        Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
                        Role = "Tutor",
                        Stage = GuidedLearningStage.DiagnosticAssessment,
                        Content = exp,
                        AnalogyOrExample = analogy,
                        ComprehensionQuestion = q,
                        ModelUsed = resp.ModelUsed
                    };
                    session.Turns.Add(openingTurn);
                    return await _dataStore.SaveGuidedLearningSessionAsync(session, userId, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }

        openingTurn = BuildDeterministicOpeningTurn(topic, level, language, context);
        session.Turns.Add(openingTurn);
        return await _dataStore.SaveGuidedLearningSessionAsync(session, userId, ct).ConfigureAwait(false);
    }

    public async Task<GuidedLearningSession> SubmitLearnerResponseAsync(
        string sessionId,
        string learnerResponse,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(learnerResponse);

        var session = await _dataStore.GetGuidedLearningSessionAsync(sessionId, userId, ct)
            ?? throw new KeyNotFoundException($"Guided learning session '{sessionId}' not found.");

        session.Turns.Add(new GuidedLearningTurn
        {
            Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
            Role = "Learner",
            Stage = session.CurrentStage,
            Content = learnerResponse.Trim()
        });

        var context = await LoadTopicContextAsync(session.NotebookId, session.Topic, userId, ct).ConfigureAwait(false);
        var nextStage = AdvanceStage(session.CurrentStage, learnerResponse);
        GuidedLearningTurn tutorTurn;

        if (_inferenceEngine != null)
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            var effectiveModel = !string.IsNullOrWhiteSpace(modelId) ? modelId : settings.PreferredModelId;
            var dialogueSoFar = string.Join("\n", session.Turns.TakeLast(6).Select(t => $"{t.Role}: {t.Content}"));
            var langNote = session.Language == LearningLanguage.Malayalam
                ? "Explain in natural Malayalam while keeping technical terminology in English."
                : "Explain in clear English.";

            var sysPrompt = $@"You are an adaptive Guided Learning Tutor teaching '{session.Topic}' ({session.Level}).
Evaluate the learner's latest answer honestly:
- Praise accurate reasoning, gently identify specific misconceptions if present.
- Build the next progressive explanation step with a concrete example/analogy grounded in the source context.
- Ask one targeted comprehension question (unless learner has mastered the topic).
{langNote}
Return JSON ONLY:
{{
  ""feedback"": ""..."",
  ""misconceptions"": [""...""],
  ""explanation"": ""..."",
  ""analogy"": ""..."",
  ""question"": ""..."",
  ""scoreDelta"": 15,
  ""masteredObjective"": ""Optional mastered objective name""
}}";

            try
            {
                var resp = await _inferenceEngine.CompleteChatAsync(new SparkInferenceRequest
                {
                    ModelId = effectiveModel,
                    SystemPrompt = sysPrompt,
                    Messages = [new SparkInferenceMessage("user", $"Dialogue:\n{dialogueSoFar}\n\nSource Context:\n{context}")],
                    Temperature = 0.3,
                    MaxTokens = 1200,
                    TaskCategory = SparkTaskCategory.ComplexReasoning
                }, ct).ConfigureAwait(false);

                var cleaned = StudyContextBuilder.CleanThinkingContent(resp.Content);
                if (resp.Success && TryParseCoachTurn(cleaned, out var exp, out var analogy, out var q, out var feedback, out var misconceptions, out var masteredObj, out var delta))
                {
                    session.UnderstandingScore = Math.Clamp(session.UnderstandingScore + delta, 10, 100);
                    if (misconceptions.Count > 0)
                    {
                        nextStage = GuidedLearningStage.MisconceptionRemediation;
                        foreach (var m in misconceptions)
                        {
                            if (!session.IdentifiedMisconceptions.Contains(m, StringComparer.OrdinalIgnoreCase))
                                session.IdentifiedMisconceptions.Add(m);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(masteredObj) &&
                        !session.MasteredObjectives.Contains(masteredObj, StringComparer.OrdinalIgnoreCase))
                    {
                        session.MasteredObjectives.Add(masteredObj);
                    }
                    if (session.UnderstandingScore >= 85 && session.Turns.Count >= 4)
                    {
                        nextStage = GuidedLearningStage.MasteryComplete;
                        session.RevisionRecommendations.Add($"Review flashcards and attempt a timed quiz on '{session.Topic}' in 24h.");
                    }

                    session.CurrentStage = nextStage;
                    tutorTurn = new GuidedLearningTurn
                    {
                        Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
                        Role = "Tutor",
                        Stage = nextStage,
                        Content = exp,
                        AnalogyOrExample = analogy,
                        ComprehensionQuestion = q,
                        EvaluationFeedback = feedback,
                        DetectedMisconceptions = misconceptions,
                        ModelUsed = resp.ModelUsed
                    };
                    session.Turns.Add(tutorTurn);
                    return await _dataStore.SaveGuidedLearningSessionAsync(session, userId, ct).ConfigureAwait(false);
                }
            }
            catch { }
        }

        // Honest deterministic pedagogical adaptation when offline
        tutorTurn = BuildDeterministicAdaptiveTurn(session, learnerResponse, context, nextStage);
        session.CurrentStage = nextStage;
        session.Turns.Add(tutorTurn);
        return await _dataStore.SaveGuidedLearningSessionAsync(session, userId, ct).ConfigureAwait(false);
    }

    public Task<GuidedLearningSession?> GetSessionAsync(string sessionId, string userId = "default", CancellationToken ct = default)
        => _dataStore.GetGuidedLearningSessionAsync(sessionId, userId, ct);

    public Task<IReadOnlyList<GuidedLearningSession>> ListSessionsAsync(string userId = "default", CancellationToken ct = default)
        => _dataStore.ListGuidedLearningSessionsAsync(userId, ct);

    private async Task<string> LoadTopicContextAsync(string? notebookId, string topic, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(notebookId)) return $"[No notebook bound; using general curriculum scaffold for '{topic}'.]";
        var nb = await _notebookService.GetNotebookAsync(notebookId, userId, ct).ConfigureAwait(false);
        if (nb == null) return string.Empty;
        return await StudyContextBuilder.BuildNotebookContextAsync(nb, _dataStore, userId, maxTokenBudget: 2500, maxChunksPerSource: 4, includePinnedNotes: true, ct).ConfigureAwait(false);
    }

    private static GuidedLearningStage AdvanceStage(GuidedLearningStage current, string response)
    {
        if (response.Length < 12 || response.Contains("don't know", StringComparison.OrdinalIgnoreCase) || response.Contains("not sure", StringComparison.OrdinalIgnoreCase))
        {
            return GuidedLearningStage.ProgressiveExplanation;
        }
        return current switch
        {
            GuidedLearningStage.DiagnosticAssessment => GuidedLearningStage.ProgressiveExplanation,
            GuidedLearningStage.ProgressiveExplanation => GuidedLearningStage.ComprehensionCheck,
            GuidedLearningStage.MisconceptionRemediation => GuidedLearningStage.ComprehensionCheck,
            GuidedLearningStage.ComprehensionCheck => GuidedLearningStage.MasteryComplete,
            _ => GuidedLearningStage.MasteryComplete
        };
    }

    private static GuidedLearningTurn BuildDeterministicOpeningTurn(string topic, EducationLevel level, LearningLanguage language, string sourceContext)
    {
        var hasSources = !sourceContext.Contains("[No notebook bound") && !sourceContext.Contains("no indexed source content");
        var firstSourceLine = hasSources
            ? sourceContext.Split('\n').FirstOrDefault(l => !l.StartsWith('#') && !l.StartsWith("-") && l.Trim().Length > 30) ?? string.Empty
            : string.Empty;

        if (language == LearningLanguage.Malayalam)
        {
            return new GuidedLearningTurn
            {
                Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
                Role = "Tutor",
                Stage = GuidedLearningStage.DiagnosticAssessment,
                Content = $"**{topic}** ({level}) ഘട്ടം ഘട്ടമായി നമുക്ക് പഠിക്കാം." + (string.IsNullOrWhiteSpace(firstSourceLine) ? "" : $"\n\nസ്രോതസ്സിൽ നിന്ന്: {firstSourceLine}"),
                AnalogyOrExample = $"ദൈനംദിന ജീവിതത്തിലെ ഒരു ഉദാഹരണമായി '{topic}' എങ്ങനെ പ്രവർത്തിക്കുന്നു എന്ന് ചിന്തിക്കൂ.",
                ComprehensionQuestion = $"ഇതിനെക്കുറിച്ച് (definition അല്ലെങ്കിൽ core mechanism) നിങ്ങൾക്ക് നിലവിൽ എന്തെല്ലാം അറിയാം?",
                ModelUsed = "offline-pedagogy-coach"
            };
        }

        return new GuidedLearningTurn
        {
            Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
            Role = "Tutor",
            Stage = GuidedLearningStage.DiagnosticAssessment,
            Content = $"Let's build mastery in **{topic}** at a **{level}** level step by step." + (string.IsNullOrWhiteSpace(firstSourceLine) ? "" : $"\n\nFrom your active sources: {firstSourceLine}"),
            AnalogyOrExample = $"Think of {topic} as a cause-and-effect system: before solving problems, we trace the governing rule and boundary conditions.",
            ComprehensionQuestion = $"Before I explain step 1, how would you describe '{topic}' in your own words or give one example of where it applies?",
            ModelUsed = "offline-pedagogy-coach"
        };
    }

    private static GuidedLearningTurn BuildDeterministicAdaptiveTurn(GuidedLearningSession session, string learnerResponse, string context, GuidedLearningStage nextStage)
    {
        bool unsure = learnerResponse.Length < 15 || learnerResponse.Contains("don't know", StringComparison.OrdinalIgnoreCase);
        session.UnderstandingScore = Math.Clamp(session.UnderstandingScore + (unsure ? 5 : 22), 10, 100);
        if (!unsure && !session.MasteredObjectives.Contains(session.Topic))
        {
            session.MasteredObjectives.Add($"{session.Topic}: Core Explanation");
        }
        if (nextStage == GuidedLearningStage.MasteryComplete)
        {
            session.RevisionRecommendations.Add($"Generate a Quiz and SM-2 Flashcard deck for '{session.Topic}' to lock in long-term recall.");
        }

        var excerpt = context.Split('\n').FirstOrDefault(l => !l.StartsWith('#') && !l.StartsWith('-') && l.Trim().Length > 35) ?? "";
        var content = nextStage == GuidedLearningStage.MasteryComplete
            ? $"Great progress on **{session.Topic}**! You have completed the core guided cycle (Understanding: {session.UnderstandingScore}%). Recommended next step: reinforce with flashcards or a short practice quiz."
            : $"Let's unpack the next piece of **{session.Topic}**. Focus on the relationship between the core variables and conditions." + (string.IsNullOrWhiteSpace(excerpt) ? "" : $"\n\nSource reference: \"{excerpt}\"");

        return new GuidedLearningTurn
        {
            Id = "gt-" + Guid.NewGuid().ToString("N")[..8],
            Role = "Tutor",
            Stage = nextStage,
            EvaluationFeedback = unsure
                ? "That's completely fine — starting from zero lets us build a clean mental model."
                : "Good engagement! You identified key intuition — let's refine precision and connect it to exam/research usage.",
            Content = content,
            ComprehensionQuestion = nextStage == GuidedLearningStage.MasteryComplete
                ? null
                : $"Can you apply that idea to explain why an edge case or opposing condition in '{session.Topic}' behaves differently?",
            ModelUsed = "offline-pedagogy-coach"
        };
    }

    private static bool TryParseCoachTurn(
        string json,
        out string explanation,
        out string? analogy,
        out string? question,
        out string? feedback,
        out List<string> misconceptions,
        out string? masteredObjective)
        => TryParseCoachTurn(json, out explanation, out analogy, out question, out feedback, out misconceptions, out masteredObjective, out _);

    private static bool TryParseCoachTurn(
        string json,
        out string explanation,
        out string? analogy,
        out string? question,
        out string? feedback,
        out List<string> misconceptions,
        out string? masteredObjective,
        out int scoreDelta)
    {
        explanation = string.Empty;
        analogy = null;
        question = null;
        feedback = null;
        misconceptions = [];
        masteredObjective = null;
        scoreDelta = 18;

        try
        {
            var match = Regex.Match(json, @"\{[\s\S]*\}");
            if (!match.Success) return false;
            using var doc = JsonDocument.Parse(match.Value);
            var root = doc.RootElement;
            explanation = root.TryGetProperty("explanation", out var e) ? e.GetString() ?? "" : "";
            analogy = root.TryGetProperty("analogy", out var a) ? a.GetString() : null;
            question = root.TryGetProperty("question", out var q) ? q.GetString() : null;
            feedback = root.TryGetProperty("feedback", out var f) ? f.GetString() : null;
            masteredObjective = root.TryGetProperty("masteredObjective", out var mo) ? mo.GetString() : null;
            if (root.TryGetProperty("scoreDelta", out var sd) && sd.TryGetInt32(out var dv)) scoreDelta = dv;
            if (root.TryGetProperty("misconceptions", out var ms) && ms.ValueKind == JsonValueKind.Array)
            {
                misconceptions = ms.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }
            return !string.IsNullOrWhiteSpace(explanation);
        }
        catch
        {
            return false;
        }
    }
}
