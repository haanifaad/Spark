using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Knowledge;

public sealed record GroundedAnswerResult(
    string Answer,
    bool IsGroundedInSources,
    IReadOnlyList<StudySearchResultItem> CitedSources,
    long SearchDurationMs,
    IReadOnlyList<StudyChunkCitation>? VerifiedCitations = null,
    string? ModelUsed = null,
    long InferenceDurationMs = 0,
    int InputTokens = 0,
    int OutputTokens = 0,
    string? LimitationNotice = null
);

public sealed record GroundedAnswerStreamChunk(
    string? TextDelta,
    bool IsCompleted,
    GroundedAnswerResult? FinalResult = null);

public sealed record StudyCitationVerificationResult(
    bool AllCitationsValid,
    IReadOnlyList<StudyChunkCitation> ValidCitations,
    IReadOnlyList<string> RejectedHallucinatedIds,
    string SanitizedMarkdown);

/// <summary>
/// Orchestrates Retrieval-Augmented Generation (RAG), synthesizing educational answers grounded
/// in the learner's indexed documents with explicit source badges, verbatim passage citations,
/// and Malayalam/English adaptation.
/// </summary>
public sealed class StudyGroundedAnswerSynthesizer
{
    private readonly IStudySearchService _searchService;
    private readonly ISparkInferenceEngine? _inferenceEngine;
    private readonly IStudyDataStore? _dataStore;

    public StudyGroundedAnswerSynthesizer(
        IStudySearchService searchService,
        ISparkInferenceEngine? inferenceEngine = null,
        IStudyDataStore? dataStore = null)
    {
        _searchService = searchService ?? throw new ArgumentNullException(nameof(searchService));
        _inferenceEngine = inferenceEngine;
        _dataStore = dataStore;
    }

    public async Task<GroundedAnswerResult> GenerateGroundedAnswerAsync(
        string query,
        string userId = "default",
        string? collectionId = null,
        string? documentId = null,
        TeachingMode mode = TeachingMode.Standard,
        LearningLanguage language = LearningLanguage.English,
        CancellationToken ct = default)
    {
        return await GenerateNotebookGroundedAnswerAsync(
            query: query,
            notebookId: null,
            activeSourceIds: documentId != null ? [documentId] : null,
            collectionId: collectionId,
            userId: userId,
            mode: mode,
            language: language,
            strictGroundedOnly: false,
            ct: ct);
    }

    public async Task<GroundedAnswerResult> GenerateNotebookGroundedAnswerAsync(
        string query,
        string? notebookId = null,
        IReadOnlyList<string>? activeSourceIds = null,
        string? collectionId = null,
        string userId = "default",
        TeachingMode mode = TeachingMode.Standard,
        LearningLanguage language = LearningLanguage.English,
        bool strictGroundedOnly = true,
        CancellationToken ct = default)
    {
        return await GenerateNotebookGroundedAnswerCoreAsync(
            query, notebookId, activeSourceIds, collectionId, userId, mode, language, strictGroundedOnly, null, null, ct).ConfigureAwait(false);
    }

    public async Task<GroundedAnswerResult> GenerateNotebookGroundedAnswerWithHistoryAsync(
        string query,
        string? notebookId = null,
        IReadOnlyList<string>? activeSourceIds = null,
        string? collectionId = null,
        string userId = "default",
        TeachingMode mode = TeachingMode.Standard,
        LearningLanguage language = LearningLanguage.English,
        bool strictGroundedOnly = true,
        string? modelId = null,
        IReadOnlyList<StudyNotebookMessage>? conversationHistory = null,
        CancellationToken ct = default)
    {
        return await GenerateNotebookGroundedAnswerCoreAsync(
            query, notebookId, activeSourceIds, collectionId, userId, mode, language, strictGroundedOnly, modelId, conversationHistory, ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<GroundedAnswerStreamChunk> StreamNotebookGroundedAnswerAsync(
        string query,
        string? notebookId = null,
        IReadOnlyList<string>? activeSourceIds = null,
        string? collectionId = null,
        string userId = "default",
        TeachingMode mode = TeachingMode.Standard,
        LearningLanguage language = LearningLanguage.English,
        bool strictGroundedOnly = true,
        string? modelId = null,
        IReadOnlyList<StudyNotebookMessage>? conversationHistory = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var (matchingChunks, searchMs) = await RetrieveNotebookChunksAsync(query, activeSourceIds, collectionId, userId, ct).ConfigureAwait(false);

        if (matchingChunks.Count == 0 || _inferenceEngine == null)
        {
            var single = await GenerateNotebookGroundedAnswerCoreAsync(
                query, notebookId, activeSourceIds, collectionId, userId, mode, language, strictGroundedOnly, modelId, conversationHistory, ct).ConfigureAwait(false);
            yield return new GroundedAnswerStreamChunk(single.Answer, true, single);
            yield break;
        }

        var effectiveModelId = await ResolvePreferredModelIdAsync(modelId, userId, ct).ConfigureAwait(false);
        var req = BuildInferenceRequest(query, matchingChunks, mode, language, effectiveModelId, conversationHistory);
        var inferenceSw = Stopwatch.StartNew();
        var raw = new StringBuilder();
        string actualModel = effectiveModelId ?? "spark-inference";
        int inTok = 0, outTok = 0;
        string? streamError = null;

        await foreach (var ev in _inferenceEngine.StreamChatAsync(req, ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(ev.ErrorMessage))
            {
                streamError = ev.ErrorMessage;
                break;
            }
            if (!string.IsNullOrEmpty(ev.ModelUsed)) actualModel = ev.ModelUsed;
            if (ev.InputTokens.HasValue) inTok = ev.InputTokens.Value;
            if (ev.OutputTokens.HasValue) outTok = ev.OutputTokens.Value;
            if (!string.IsNullOrEmpty(ev.TextDelta))
            {
                raw.Append(ev.TextDelta);
                yield return new GroundedAnswerStreamChunk(ev.TextDelta, false);
            }
        }

        inferenceSw.Stop();

        var cleaned = StudyContextBuilder.CleanThinkingContent(raw.ToString());
        if (!string.IsNullOrEmpty(streamError) || string.IsNullOrWhiteSpace(cleaned))
        {
            var fallbackResult = BuildDeterministicGroundedResult(
                matchingChunks, mode, language, searchMs, inferenceSw.ElapsedMilliseconds,
                $"AI provider unavailable ({streamError ?? "empty response"}); displaying verified source passages directly.");
            yield return new GroundedAnswerStreamChunk(null, true, fallbackResult);
            yield break;
        }

        var verifiedCitations = new List<StudyChunkCitation>();
        var verifiedAnswer = VerifyAndFormatCitations(cleaned, matchingChunks, verifiedCitations);
        await RecordTokenUsageAsync(userId, inTok, outTok, ct).ConfigureAwait(false);

        var final = new GroundedAnswerResult(
            Answer: verifiedAnswer,
            IsGroundedInSources: true,
            CitedSources: matchingChunks,
            SearchDurationMs: searchMs,
            VerifiedCitations: verifiedCitations,
            ModelUsed: actualModel,
            InferenceDurationMs: inferenceSw.ElapsedMilliseconds,
            InputTokens: inTok,
            OutputTokens: outTok);

        yield return new GroundedAnswerStreamChunk(null, true, final);
    }

    private async Task<(List<StudySearchResultItem> Chunks, long SearchMs)> RetrieveNotebookChunksAsync(
        string query,
        IReadOnlyList<string>? activeSourceIds,
        string? collectionId,
        string userId,
        CancellationToken ct)
    {
        var searchSw = Stopwatch.StartNew();
        var searchReq = new StudySearchRequest(
            Query: query,
            UserId: userId,
            CollectionId: collectionId,
            DocumentId: activeSourceIds?.Count == 1 ? activeSourceIds[0] : null,
            MaxResults: 10,
            MinScore: 0.05
        );

        var searchResponse = await _searchService.SearchAsync(searchReq, ct).ConfigureAwait(false);
        searchSw.Stop();

        var candidates = searchResponse.Results.AsEnumerable();
        if (activeSourceIds != null && activeSourceIds.Count > 0)
        {
            var allowedSet = new HashSet<string>(activeSourceIds, StringComparer.OrdinalIgnoreCase);
            candidates = candidates.Where(c => allowedSet.Contains(c.DocumentId));
        }

        // Also explicitly support empty ActiveSourceIds when user unchecked ALL sources in a notebook
        if (activeSourceIds != null && activeSourceIds.Count == 0)
        {
            candidates = Enumerable.Empty<StudySearchResultItem>();
        }

        return (candidates.Take(6).ToList(), searchSw.ElapsedMilliseconds);
    }

    private async Task<GroundedAnswerResult> GenerateNotebookGroundedAnswerCoreAsync(
        string query,
        string? notebookId,
        IReadOnlyList<string>? activeSourceIds,
        string? collectionId,
        string userId,
        TeachingMode mode,
        LearningLanguage language,
        bool strictGroundedOnly,
        string? modelId,
        IReadOnlyList<StudyNotebookMessage>? conversationHistory,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var (matchingChunks, searchMs) = await RetrieveNotebookChunksAsync(query, activeSourceIds, collectionId, userId, ct).ConfigureAwait(false);

        // Zero matching sources
        if (matchingChunks.Count == 0)
        {
            if (strictGroundedOnly)
            {
                var refusal = language == LearningLanguage.Malayalam
                    ? $"ശ്രദ്ധിക്കുക: നിങ്ങളുടെ അപ്‌ലോഡ് ചെയ്ത രേഖകളിൽ ഈ ചോദ്യത്തിനാവശ്യമായ വിവരങ്ങൾ ലഭ്യമായിട്ടില്ല. അടിസ്ഥാന തത്വങ്ങൾ വിശകലനം ചെയ്യാൻ '{query}' സംബന്ധിച്ച സ്രോതസ്സുകൾ നോട്ട്ബുക്കിലേക്ക് അപ്‌ലോഡ് ചെയ്യുക."
                    : $"*No relevant passages were found in your indexed study documents or found in your selected sources for:* \"{query}\"\n\nIn strict grounded mode, answers are restricted exclusively to your verified source passages to prevent speculation or hallucinations.";

                return new GroundedAnswerResult(
                    Answer: refusal,
                    IsGroundedInSources: false,
                    CitedSources: [],
                    SearchDurationMs: searchMs,
                    VerifiedCitations: [],
                    ModelUsed: "none"
                );
            }

            // General model knowledge mode: invoke real configured LLM if available (clearly labeled!)
            var effectiveModelId = await ResolvePreferredModelIdAsync(modelId, userId, ct).ConfigureAwait(false);
            if (_inferenceEngine != null)
            {
                try
                {
                    var genReq = new SparkInferenceRequest
                    {
                        ModelId = effectiveModelId,
                        SystemPrompt = language == LearningLanguage.Malayalam
                            ? "You are a helpful academic tutor. Answer clearly in natural Malayalam while keeping technical terminology in English. Be honest about uncertainty."
                            : "You are a helpful academic tutor. Answer accurately from general knowledge and explicitly clarify what is general background versus source-verified.",
                        Messages = BuildHistoryMessages(conversationHistory, query),
                        Temperature = 0.4,
                        MaxTokens = 1500,
                        TaskCategory = SparkTaskCategory.SimpleConversation
                    };
                    var genResp = await _inferenceEngine.CompleteChatAsync(genReq, ct).ConfigureAwait(false);
                    var cleanedGen = StudyContextBuilder.CleanThinkingContent(genResp.Content);
                    if (genResp.Success && !string.IsNullOrWhiteSpace(cleanedGen))
                    {
                        await RecordTokenUsageAsync(userId, genResp.InputTokens, genResp.OutputTokens, ct).ConfigureAwait(false);
                        var prefix = language == LearningLanguage.Malayalam
                            ? "> **General Model Knowledge (സ്രോതസ്സുകളിൽ ലഭ്യമല്ലാത്തതിനാൽ AI പൊതുവിജ്ഞാനം ഉപയോഗിക്കുന്നു):**\n\n"
                            : "> **General Model Knowledge (Not found in selected notebook sources):**\n\n";
                        return new GroundedAnswerResult(
                            Answer: prefix + cleanedGen,
                            IsGroundedInSources: false,
                            CitedSources: [],
                            SearchDurationMs: searchMs,
                            VerifiedCitations: [],
                            ModelUsed: genResp.ModelUsed,
                            InputTokens: genResp.InputTokens,
                            OutputTokens: genResp.OutputTokens,
                            LimitationNotice: "Answer drawn from general model knowledge because no matching passages were found in selected sources."
                        );
                    }
                }
                catch
                {
                    // Fall through to honest provider-unavailable response
                }
            }

            var noProviderNotice = language == LearningLanguage.Malayalam
                ? $"ശ്രദ്ധിക്കുക: നിങ്ങളുടെ അപ്‌ലോഡ് ചെയ്ത രേഖകളിൽ ഈ ചോദ്യത്തിനാവശ്യമായ വിവരങ്ങൾ ലഭ്യമായിട്ടില്ല. '{query}' വിഷയത്തിൽ അടിസ്ഥാന തത്വങ്ങൾ വിശകലനം ചെയ്യുന്നതിന് ഒരു AI Model Provider കണക്റ്റ് ചെയ്യുകയോ സ്രോതസ്സുകൾ ചേർക്കുകയോ ചെയ്യുക."
                : $"*No relevant passages were found in your indexed study documents or found in your selected sources for:* \"{query}\"\n\nNo AI model provider (Ollama, Gemini, OpenAI, or Anthropic) responded to provide a general knowledge answer. Configure a model in Study Settings or upload relevant sources.";

            return new GroundedAnswerResult(
                Answer: noProviderNotice,
                IsGroundedInSources: false,
                CitedSources: [],
                SearchDurationMs: searchMs,
                VerifiedCitations: [],
                ModelUsed: "none",
                LimitationNotice: "No matching sources and no connected AI provider."
            );
        }

        // Perform LLM Grounded Generation
        var inferenceSw = Stopwatch.StartNew();
        string? providerError = null;
        var selectedModel = await ResolvePreferredModelIdAsync(modelId, userId, ct).ConfigureAwait(false);

        if (_inferenceEngine != null)
        {
            try
            {
                var req = BuildInferenceRequest(query, matchingChunks, mode, language, selectedModel, conversationHistory);
                var completion = await _inferenceEngine.CompleteChatAsync(req, ct).ConfigureAwait(false);
                var cleanedContent = StudyContextBuilder.CleanThinkingContent(completion.Content);
                if (completion.Success && !string.IsNullOrWhiteSpace(cleanedContent))
                {
                    inferenceSw.Stop();
                    var verifiedCitations = new List<StudyChunkCitation>();
                    var verifiedAnswer = VerifyAndFormatCitations(cleanedContent, matchingChunks, verifiedCitations);
                    await RecordTokenUsageAsync(userId, completion.InputTokens, completion.OutputTokens, ct).ConfigureAwait(false);

                    return new GroundedAnswerResult(
                        Answer: verifiedAnswer,
                        IsGroundedInSources: true,
                        CitedSources: matchingChunks,
                        SearchDurationMs: searchMs,
                        VerifiedCitations: verifiedCitations,
                        ModelUsed: completion.ModelUsed,
                        InferenceDurationMs: inferenceSw.ElapsedMilliseconds,
                        InputTokens: completion.InputTokens,
                        OutputTokens: completion.OutputTokens
                    );
                }
                providerError = completion.ErrorMessage ?? "Model returned empty output.";
            }
            catch (Exception ex)
            {
                providerError = ex.Message;
            }
        }

        inferenceSw.Stop();
        var notice = _inferenceEngine == null
            ? "No AI provider configured; presenting verified extractive source passages."
            : $"AI provider could not complete generation ({providerError}); presenting verified extractive source passages.";

        return BuildDeterministicGroundedResult(matchingChunks, mode, language, searchMs, inferenceSw.ElapsedMilliseconds, notice);
    }

    private async Task<string?> ResolvePreferredModelIdAsync(string? requestedModelId, string userId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(requestedModelId)) return requestedModelId;
        if (_dataStore == null) return null;
        try
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(settings.PreferredModelId) ? null : settings.PreferredModelId;
        }
        catch
        {
            return null;
        }
    }

    private async Task RecordTokenUsageAsync(string userId, int inputTokens, int outputTokens, CancellationToken ct)
    {
        if (_dataStore == null || (inputTokens == 0 && outputTokens == 0)) return;
        try
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            settings.TotalInputTokens += Math.Max(0, inputTokens);
            settings.TotalOutputTokens += Math.Max(0, outputTokens);
            await _dataStore.SaveStudyDivisionSettingsAsync(settings, userId, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private static List<SparkInferenceMessage> BuildHistoryMessages(
        IReadOnlyList<StudyNotebookMessage>? history,
        string currentUserPrompt)
    {
        var messages = new List<SparkInferenceMessage>();
        if (history != null)
        {
            foreach (var h in history.TakeLast(6))
            {
                var role = h.Sender == StudyMessageSender.Tutor ? "assistant" : "user";
                messages.Add(new SparkInferenceMessage(role, h.Content));
            }
        }
        messages.Add(new SparkInferenceMessage("user", currentUserPrompt));
        return messages;
    }

    private static SparkInferenceRequest BuildInferenceRequest(
        string query,
        IReadOnlyList<StudySearchResultItem> matchingChunks,
        TeachingMode mode,
        LearningLanguage language,
        string? modelId,
        IReadOnlyList<StudyNotebookMessage>? history)
    {
        var systemPrompt = BuildGroundedSystemPrompt(mode, language);
        var userPromptWithSources = BuildGroundedUserPrompt(query, matchingChunks, language);
        return new SparkInferenceRequest
        {
            ModelId = modelId,
            Messages = BuildHistoryMessages(history, userPromptWithSources),
            SystemPrompt = systemPrompt,
            Temperature = 0.2,
            MaxTokens = 2048,
            TaskCategory = SparkTaskCategory.DocumentAnalysis
        };
    }

    private static GroundedAnswerResult BuildDeterministicGroundedResult(
        List<StudySearchResultItem> matchingChunks,
        TeachingMode mode,
        LearningLanguage language,
        long searchMs,
        long inferenceMs,
        string? limitationNotice)
    {
        var sb = new StringBuilder();
        sb.AppendLine(language == LearningLanguage.Malayalam
            ? "### പഠന രേഖകളിൽനിന്നുള്ള ആധികാരിക വിശദീകരണം\n"
            : "### Grounded Document Synthesis (Extractive Passage View)\n");

        var topChunk = matchingChunks[0];
        sb.AppendLine(topChunk.Content);
        sb.AppendLine();
        sb.AppendLine($"📌 *[Source: {topChunk.DocumentTitle}, Page {topChunk.PageNumber}{(string.IsNullOrEmpty(topChunk.SectionTitle) ? "" : " § " + topChunk.SectionTitle)}]*");
        sb.AppendLine();

        if (matchingChunks.Count > 1)
        {
            sb.AppendLine(language == LearningLanguage.Malayalam ? "**അനുബന്ധ തെളിവുകൾ:**" : "**Supporting Evidence & Details:**");
            for (int i = 1; i < matchingChunks.Count; i++)
            {
                var item = matchingChunks[i];
                sb.AppendLine($"- \"{item.Snippet}\" — *[{item.DocumentTitle}, Page {item.PageNumber}]*");
            }
            sb.AppendLine();
        }

        if (mode == TeachingMode.Socratic)
        {
            sb.AppendLine();
            sb.AppendLine("**Reflective Question:**");
            sb.AppendLine("Based on this source principle, how would this apply to a related scenario or boundary condition?");
        }

        var citations = matchingChunks.Select(c => new StudyChunkCitation(
            c.DocumentId,
            c.ChunkId,
            c.DocumentTitle,
            c.SectionTitle,
            c.PageNumber,
            c.Citation?.CharStart ?? 0,
            c.Citation?.CharEnd ?? 0,
            c.RelevanceScore,
            c.Snippet
        )).ToList();

        return new GroundedAnswerResult(
            Answer: sb.ToString().Trim(),
            IsGroundedInSources: true,
            CitedSources: matchingChunks,
            SearchDurationMs: searchMs,
            VerifiedCitations: citations,
            ModelUsed: "extractive-grounded-retrieval",
            InferenceDurationMs: inferenceMs,
            LimitationNotice: limitationNotice
        );
    }

    private static string BuildGroundedSystemPrompt(TeachingMode mode, LearningLanguage language)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the SPARK Study AI Research Assistant, an advanced academic research and learning copilot inspired by Google NotebookLM.");
        sb.AppendLine("Your answers MUST be strictly grounded in the provided source passages.");
        sb.AppendLine("RULES:");
        sb.AppendLine("1. State only facts directly supported by the provided source passages.");
        sb.AppendLine("2. Whenever making a factual statement supported by a source, include an inline citation tag: `[chunk:INDEX]` where INDEX is the integer number (1, 2, 3...) of the source passage.");
        sb.AppendLine("3. If the provided sources do not contain enough details to fully answer the inquiry, state what IS known from the sources and clearly state what is missing.");
        sb.AppendLine("4. Never invent chunk IDs or fabricate quotes.");

        if (language == LearningLanguage.Malayalam)
        {
            sb.AppendLine("5. MALAYALAM BILINGUAL PEDAGOGY: Explain concepts in natural, articulate Malayalam while keeping key technical terminology, programming keywords, formulas, and domain names in English (Latin script) for academic precision.");
        }

        if (mode == TeachingMode.Socratic)
        {
            sb.AppendLine("6. SOCRATIC MODE: Do not immediately give the final answer away. Guide the learner with a progressive hint, conceptual connection, and a reflective question.");
        }
        else if (mode == TeachingMode.StepByStep)
        {
            sb.AppendLine("6. STEP-BY-STEP: Break down the conceptual explanation into numbered, logical steps.");
        }

        return sb.ToString();
    }

    private static string BuildGroundedUserPrompt(string query, IReadOnlyList<StudySearchResultItem> chunks, LearningLanguage language)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== VERIFIED SOURCE PASSAGES ===");
        for (int i = 0; i < chunks.Count; i++)
        {
            var c = chunks[i];
            sb.AppendLine($"--- Passage [{i + 1}] (Document: '{c.DocumentTitle}', Page {c.PageNumber}, ChunkId: {c.ChunkId}) ---");
            sb.AppendLine(c.Content);
            sb.AppendLine();
        }

        sb.AppendLine("=== LEARNER INQUIRY ===");
        sb.AppendLine(query);
        sb.AppendLine();
        sb.AppendLine("Please synthesize a thorough, academically rigorous response citing the relevant passages using `[chunk:1]`, `[chunk:2]`, etc.");

        return sb.ToString();
    }

    public StudyCitationVerificationResult VerifyCitations(
        string draftMarkdown,
        IReadOnlyList<StudySearchResultItem> turnContextChunks)
    {
        var validCitations = new List<StudyChunkCitation>();
        var rejected = new List<string>();
        var sanitized = VerifyAndFormatCitations(draftMarkdown, turnContextChunks, validCitations, rejected);
        return new StudyCitationVerificationResult(
            AllCitationsValid: rejected.Count == 0,
            ValidCitations: validCitations,
            RejectedHallucinatedIds: rejected,
            SanitizedMarkdown: sanitized);
    }

    private static string VerifyAndFormatCitations(
        string draftMarkdown,
        IReadOnlyList<StudySearchResultItem> candidateChunks,
        List<StudyChunkCitation> outVerifiedCitations,
        List<string>? outRejectedIds = null)
    {
        // Replace [chunk:N] or [chunk:id] with verified citations
        var formatted = Regex.Replace(draftMarkdown ?? string.Empty, @"\[chunk:(\d+|[a-zA-Z0-9_\-]+)\]", match =>
        {
            var rawKey = match.Groups[1].Value;

            StudySearchResultItem? matchedChunk = null;
            if (int.TryParse(rawKey, out var index) && index >= 1 && index <= candidateChunks.Count)
            {
                matchedChunk = candidateChunks[index - 1];
            }
            else
            {
                matchedChunk = candidateChunks.FirstOrDefault(c => string.Equals(c.ChunkId, rawKey, StringComparison.OrdinalIgnoreCase));
            }

            if (matchedChunk != null)
            {
                var citation = new StudyChunkCitation(
                    matchedChunk.DocumentId,
                    matchedChunk.ChunkId,
                    matchedChunk.DocumentTitle,
                    matchedChunk.SectionTitle,
                    matchedChunk.PageNumber,
                    matchedChunk.Citation?.CharStart ?? 0,
                    matchedChunk.Citation?.CharEnd ?? 0,
                    matchedChunk.RelevanceScore,
                    matchedChunk.Snippet
                );

                if (!outVerifiedCitations.Any(c => c.ChunkId == citation.ChunkId))
                {
                    outVerifiedCitations.Add(citation);
                }

                int citIdx = outVerifiedCitations.FindIndex(c => c.ChunkId == citation.ChunkId) + 1;
                return $" [{citIdx} 📄 {matchedChunk.DocumentTitle}, p.{matchedChunk.PageNumber}]";
            }

            // Hallucinated or unknown citation ID: record rejection & strip fabricated tag
            outRejectedIds?.Add(rawKey);
            return string.Empty;
        });

        return formatted.Trim();
    }
}
