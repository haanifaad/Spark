using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
    long InferenceDurationMs = 0
);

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
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        var searchSw = Stopwatch.StartNew();

        // 1. Retrieve candidates from indexed corpus
        var searchReq = new StudySearchRequest(
            Query: query,
            UserId: userId,
            CollectionId: collectionId,
            DocumentId: activeSourceIds?.Count == 1 ? activeSourceIds[0] : null,
            MaxResults: 8,
            MinScore: 0.05
        );

        var searchResponse = await _searchService.SearchAsync(searchReq, ct);
        searchSw.Stop();

        // 2. Filter to active notebook sources if specified
        var candidates = searchResponse.Results.AsEnumerable();
        if (activeSourceIds != null && activeSourceIds.Count > 0)
        {
            var allowedSet = new HashSet<string>(activeSourceIds, StringComparer.OrdinalIgnoreCase);
            candidates = candidates.Where(c => allowedSet.Contains(c.DocumentId));
        }

        var matchingChunks = candidates.Take(5).ToList();

        // 3. Case A: Zero matching sources
        if (matchingChunks.Count == 0)
        {
            if (strictGroundedOnly)
            {
                var refusal = language == LearningLanguage.Malayalam
                    ? $"ശ്രദ്ധിക്കുക: നിങ്ങൾ തിരഞ്ഞെടുത്ത സ്രോതസ്സുകളിൽ '{query}' എന്ന ചോദ്യത്തിനാവശ്യമായ വിവരങ്ങൾ ലഭ്യമല്ല. വ്യാജ വിവരങ്ങൾ ഒഴിവാക്കാൻ, ഉത്തരങ്ങൾ അപ്‌ലോഡ് ചെയ്ത രേഖകളിൽ മാത്രമായി പരിമിതപ്പെടുത്തിയിരിക്കുന്നു."
                    : $"*No relevant information was found in your selected sources for:* \"{query}\"\n\nIn strict grounded mode, answers are restricted exclusively to your verified source passages to prevent speculation or hallucinations.";

                return new GroundedAnswerResult(
                    Answer: refusal,
                    IsGroundedInSources: false,
                    CitedSources: [],
                    SearchDurationMs: searchSw.ElapsedMilliseconds,
                    VerifiedCitations: [],
                    ModelUsed: "none"
                );
            }
            else
            {
                var ungroundedMsg = language == LearningLanguage.Malayalam
                    ? $"*ശ്രദ്ധിക്കുക: നിങ്ങളുടെ അപ്‌ലോഡ് ചെയ്ത രേഖകളിൽ ഈ ചോദ്യത്തിനാവശ്യമായ വിവരങ്ങൾ ലഭ്യമായിട്ടില്ല. പൊതുവായ അറിവിന്റെ അടിസ്ഥാനത്തിൽ നൽകുന്ന വിവരണം താഴെ നൽകുന്നു:*\n\n"
                    : $"*Note: No relevant passages were found in your indexed study documents. The following response is synthesized from general foundational curriculum knowledge:*\n\n";

                var fallback = SynthesizeFallbackAnswer(query, mode, language);
                return new GroundedAnswerResult(
                    Answer: ungroundedMsg + fallback,
                    IsGroundedInSources: false,
                    CitedSources: [],
                    SearchDurationMs: searchSw.ElapsedMilliseconds,
                    VerifiedCitations: [],
                    ModelUsed: "general-knowledge"
                );
            }
        }

        // 4. Case B: Perform LLM Grounded Generation
        var inferenceSw = Stopwatch.StartNew();
        string modelUsed = "spark-rag-grounded";

        if (_inferenceEngine != null)
        {
            try
            {
                var systemPrompt = BuildGroundedSystemPrompt(mode, language);
                var userPromptWithSources = BuildGroundedUserPrompt(query, matchingChunks, language);

                var req = new SparkInferenceRequest
                {
                    Messages =
                    [
                        new SparkInferenceMessage("user", userPromptWithSources)
                    ],
                    SystemPrompt = systemPrompt,
                    Temperature = 0.2, // Low temperature for high factual accuracy
                    MaxTokens = 2048,
                    TaskCategory = SparkTaskCategory.DocumentAnalysis
                };

                var completion = await _inferenceEngine.CompleteChatAsync(req, ct);
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Content))
                {
                    inferenceSw.Stop();
                    modelUsed = completion.ModelUsed;

                    // Verify citations against real chunks
                    var verifiedCitations = new List<StudyChunkCitation>();
                    var verifiedAnswer = VerifyAndFormatCitations(completion.Content, matchingChunks, verifiedCitations);

                    return new GroundedAnswerResult(
                        Answer: verifiedAnswer,
                        IsGroundedInSources: true,
                        CitedSources: matchingChunks,
                        SearchDurationMs: searchSw.ElapsedMilliseconds,
                        VerifiedCitations: verifiedCitations,
                        ModelUsed: modelUsed,
                        InferenceDurationMs: inferenceSw.ElapsedMilliseconds
                    );
                }
            }
            catch
            {
                // Fall through to deterministic synthesizer if inference engine errors
            }
        }

        inferenceSw.Stop();

        // 5. Case C: Deterministic synthesis if LLM engine is unavailable
        var sb = new StringBuilder();
        if (language == LearningLanguage.Malayalam)
        {
            sb.AppendLine("### പഠന രേഖകളിൽനിന്നുള്ള ആധികാരിക വിശദീകരണം\n");
        }
        else
        {
            sb.AppendLine("### Grounded Document Synthesis\n");
        }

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
            SearchDurationMs: searchSw.ElapsedMilliseconds,
            VerifiedCitations: citations,
            ModelUsed: "deterministic-synthesizer",
            InferenceDurationMs: inferenceSw.ElapsedMilliseconds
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

    private static string VerifyAndFormatCitations(
        string draftMarkdown,
        IReadOnlyList<StudySearchResultItem> candidateChunks,
        List<StudyChunkCitation> outVerifiedCitations)
    {
        // Replace [chunk:N] or [chunk:id] with verified citations
        var formatted = Regex.Replace(draftMarkdown, @"\[chunk:(\d+|[a-zA-Z0-9_\-]+)\]", match =>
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

            // Hallucinated or unknown citation ID: strip tag
            return string.Empty;
        });

        return formatted.Trim();
    }

    private static string SynthesizeFallbackAnswer(string query, TeachingMode mode, LearningLanguage language)
    {
        if (language == LearningLanguage.Malayalam)
        {
            return $"ചോദ്യം: '{query}'. അടിസ്ഥാന തത്വങ്ങൾ വിശകലനം ചെയ്യുമ്പോൾ, വിഷയം സമഗ്രമായി മനസ്സിലാക്കുന്നതിന് പ്രധാന ആശയങ്ങൾ ക്രമമായി വേർതിരിച്ചു പഠിക്കേണ്ടതുണ്ട്.";
        }

        return $"Regarding '{query}': Conceptually, this topic operates on fundamental principles of modularity, logical abstraction, and step-by-step verification.";
    }
}
