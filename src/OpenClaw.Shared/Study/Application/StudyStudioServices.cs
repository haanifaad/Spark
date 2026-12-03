using System;
using System.Collections.Generic;
using System.IO;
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

public sealed class StudioServices :
    IAudioOverviewService,
    IVideoOverviewService,
    IMindMapService,
    IStudyGuideService,
    ISpacedRepetitionService,
    IQuizService
{
    private readonly IStudyDataStore _dataStore;
    private readonly IStudyNotebookService _notebookService;
    private readonly ISparkInferenceEngine? _inferenceEngine;
    private readonly IStudyAudioRenderer? _audioRenderer;

    public StudioServices(
        IStudyDataStore dataStore,
        IStudyNotebookService notebookService,
        ISparkInferenceEngine? inferenceEngine = null,
        IStudyAudioRenderer? audioRenderer = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _notebookService = notebookService ?? throw new ArgumentNullException(nameof(notebookService));
        _inferenceEngine = inferenceEngine;
        _audioRenderer = audioRenderer;
    }

    // ══════════════════════════════════════════════════════════════════
    // 1. Audio Overview (Source-Grounded Dialogue + Real TTS Audio Pipeline)
    // ══════════════════════════════════════════════════════════════════

    public Task<StudyAudioOverview> GenerateAudioOverviewAsync(
        string notebookId,
        string? promptInstructions = null,
        string userId = "default",
        CancellationToken ct = default)
        => GenerateAudioOverviewWithOptionsAsync(notebookId, promptInstructions, null, null, synthesizeAudio: true, userId, ct);

    public async Task<StudyAudioOverview> GenerateAudioOverviewWithOptionsAsync(
        string notebookId,
        string? promptInstructions = null,
        string? modelId = null,
        string? ttsProvider = null,
        bool synthesizeAudio = true,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 10, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4500, maxChunksPerSource: 6, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, modelId, userId, ct);
        var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct);

        var overview = new StudyAudioOverview
        {
            Id = "audio-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Audio Overview",
            Summary = $"Two-host source-grounded conversational overview of '{notebook.Title}'.",
            DialogueTurns = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        string? llmModelUsed = null;
        string? limitationNotice = null;

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            try
            {
                // Open Notebook-inspired outline+transcript prompting without placeholder skeletons
                var systemPrompt = @"You are producing an educational two-host audio podcast overview grounded strictly in the provided notebook sources.
Speakers:
- ""Alex"": Curiously probes the big picture, clarifies difficult definitions, asks practical questions.
- ""Maya"": Explains core mechanisms with real source details, comparisons, and concrete takeaways.

CRITICAL RULES:
1. Every claim must be faithful to the provided source passages.
2. Never emit placeholders like ""..."", ""[like this]"", or ""TODO"". Write natural spoken sentences ready for a text-to-speech engine.
3. Return ONLY a raw JSON array (no markdown fences) of 6 to 12 dialogue objects:
[
  { ""speaker"": ""Alex"", ""text"": ""Welcome to our deep dive..."", ""durationSec"": 7.5 },
  { ""speaker"": ""Maya"", ""text"": ""Thanks Alex, let us unpack..."", ""durationSec"": 10.0 }
]";

                var userPrompt = $"=== NOTEBOOK SOURCES ===\n{sourceText}\n\n=== FOCUS INSTRUCTIONS ===\n{promptInstructions ?? "Provide a clear, engaging conceptual walkthrough of the main topics and evidence."}";
                var completion = await CompleteLlmAsync(systemPrompt, userPrompt, selectedModel, 0.45, 2200, SparkTaskCategory.SimpleConversation, userId, ct);
                if (completion.Success)
                {
                    var turns = ParseDialogueJson(completion.Content);
                    if (turns.Count > 0)
                    {
                        overview.DialogueTurns.AddRange(turns);
                        llmModelUsed = completion.ModelUsed;
                    }
                }
                else
                {
                    limitationNotice = $"AI script generation unavailable ({completion.ErrorMessage}); constructed extractive script from notebook passages.";
                }
            }
            catch (Exception ex)
            {
                limitationNotice = $"AI script generation failed ({ex.Message}); constructed extractive script from notebook passages.";
            }
        }
        else if (chunks.Count == 0)
        {
            limitationNotice = "This notebook has no active indexed sources yet. Upload sources for a source-grounded audio overview.";
        }
        else
        {
            limitationNotice = "No AI model provider is connected; script synthesized extractively from indexed source passages.";
        }

        if (overview.DialogueTurns.Count == 0)
        {
            overview.DialogueTurns.AddRange(BuildExtractiveAudioDialogue(notebook.Title, chunks));
            llmModelUsed ??= "extractive-source-script";
        }

        overview.ModelUsed = llmModelUsed;
        overview.TotalDurationSeconds = overview.DialogueTurns.Sum(t => t.EstimatedDurationSeconds);

        // Synthesize real multi-speaker WAV file when TTS renderer is connected
        if (synthesizeAudio && _audioRenderer != null && overview.DialogueTurns.Count > 0)
        {
            var audioDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Spark", "Study", string.IsNullOrWhiteSpace(userId) ? "default" : userId, "audio");
            Directory.CreateDirectory(audioDir);
            var wavPath = Path.Combine(audioDir, $"{overview.Id}.wav");

            var effectiveTts = ttsProvider ?? settings.TtsProvider;
            var renderRes = await _audioRenderer.RenderPodcastAsync(overview.DialogueTurns, wavPath, effectiveTts, ct).ConfigureAwait(false);
            if (renderRes.Success && !string.IsNullOrWhiteSpace(renderRes.AudioFilePath))
            {
                overview.AudioFilePath = renderRes.AudioFilePath;
                overview.IsAudioSynthesized = true;
                overview.TtsProviderUsed = renderRes.ProviderUsed;
                if (renderRes.DurationSeconds > 0)
                {
                    overview.TotalDurationSeconds = renderRes.DurationSeconds;
                }
                if (!string.IsNullOrWhiteSpace(renderRes.LimitationNotice))
                {
                    limitationNotice = string.IsNullOrWhiteSpace(limitationNotice)
                        ? renderRes.LimitationNotice
                        : $"{limitationNotice} | {renderRes.LimitationNotice}";
                }
            }
            else if (!string.IsNullOrWhiteSpace(renderRes.LimitationNotice))
            {
                limitationNotice = string.IsNullOrWhiteSpace(limitationNotice)
                    ? renderRes.LimitationNotice
                    : $"{limitationNotice} | Audio TTS: {renderRes.LimitationNotice}";
            }
        }
        else if (synthesizeAudio && _audioRenderer == null)
        {
            var noTts = "Audio script generated; connect the SPARK TTS renderer in the desktop host to render playable WAV audio.";
            limitationNotice = string.IsNullOrWhiteSpace(limitationNotice) ? noTts : $"{limitationNotice} | {noTts}";
        }

        overview.LimitationNotice = limitationNotice;

        var artifact = new StudioArtifact
        {
            Id = overview.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.AudioOverview,
            Title = overview.Title,
            Summary = overview.Summary,
            ContentJsonOrMarkdown = JsonSerializer.Serialize(overview),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow,
            Metadata = new Dictionary<string, string>
            {
                ["ModelUsed"] = overview.ModelUsed ?? "",
                ["TtsProvider"] = overview.TtsProviderUsed ?? "",
                ["AudioFilePath"] = overview.AudioFilePath ?? "",
                ["IsAudioSynthesized"] = overview.IsAudioSynthesized.ToString()
            }
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return overview;
    }

    private static List<AudioDialogueTurn> BuildExtractiveAudioDialogue(string notebookTitle, List<StudySearchResultItem> chunks)
    {
        if (chunks.Count == 0)
        {
            return
            [
                new AudioDialogueTurn
                {
                    Speaker = "Alex",
                    SpeechText = $"This notebook '{notebookTitle}' currently has no indexed source documents.",
                    EstimatedDurationSeconds = 4.5
                },
                new AudioDialogueTurn
                {
                    Speaker = "Maya",
                    SpeechText = "Add PDFs, notes, URLs, or recordings in the Sources panel so we can synthesize a grounded audio discussion.",
                    EstimatedDurationSeconds = 5.5
                }
            ];
        }

        var turns = new List<AudioDialogueTurn>
        {
            new()
            {
                Speaker = "Alex",
                SpeechText = $"Today we are reviewing {notebookTitle}, drawing directly from {chunks.Select(c => c.DocumentTitle).Distinct().Count()} active source documents.",
                EstimatedDurationSeconds = 6.0
            }
        };

        int speakerToggle = 1;
        foreach (var chunk in chunks.Take(5))
        {
            var sentences = ExtractCleanSentences(chunk.Content, 2);
            var excerpt = sentences.Count > 0 ? string.Join(" ", sentences) : chunk.Snippet;
            var speaker = (speakerToggle++ % 2 == 1) ? "Maya" : "Alex";
            var intro = speaker == "Maya"
                ? $"Looking at {chunk.DocumentTitle} on page {chunk.PageNumber}, the source states: {excerpt}"
                : $"Building on that point from {chunk.DocumentTitle}: {excerpt}";

            turns.Add(new AudioDialogueTurn
            {
                Speaker = speaker,
                SpeechText = intro,
                EstimatedDurationSeconds = Math.Max(4.5, intro.Length / 14.0),
                SupportingCitation = $"{chunk.DocumentTitle} (p.{chunk.PageNumber})"
            });
        }

        return turns;
    }

    private static List<AudioDialogueTurn> ParseDialogueJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            var list = new List<AudioDialogueTurn>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var speaker = el.TryGetProperty("speaker", out var sp) ? sp.GetString() ?? "Alex" : "Alex";
                var text = el.TryGetProperty("text", out var tx) ? tx.GetString() ?? string.Empty :
                           (el.TryGetProperty("dialogue", out var dl) ? dl.GetString() ?? string.Empty : string.Empty);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var dur = el.TryGetProperty("durationSec", out var d) && d.TryGetDouble(out var dVal)
                    ? dVal
                    : Math.Max(3.5, text.Length / 14.5);

                list.Add(new AudioDialogueTurn
                {
                    Speaker = speaker.Contains("Maya", StringComparison.OrdinalIgnoreCase) ? "Maya" : "Alex",
                    SpeechText = text.Trim(),
                    EstimatedDurationSeconds = dur
                });
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // 2. Video Overview (Narrated Visual Slides)
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyVideoOverview> GenerateVideoOverviewAsync(
        string notebookId,
        string? promptInstructions = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 8, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4000, maxChunksPerSource: 5, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, null, userId, ct);

        var overview = new StudyVideoOverview
        {
            Id = "video-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Narrated Slide Overview",
            Summary = $"Structured visual slide deck grounded in '{notebook.Title}'.",
            Slides = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            var systemPrompt = @"You are an educational presentation designer. Generate 4 to 6 concise slides grounded strictly in the provided notebook sources.
Format output strictly as a raw JSON array:
[
  {
    ""slideNumber"": 1,
    ""title"": ""..."",
    ""bulletPoints"": [""..."", ""...""],
    ""keyTakeaway"": ""..."",
    ""visualDescription"": ""Diagram showing..."",
    ""narratorVoiceover"": ""..."",
    ""durationSeconds"": 15.0
  }
]";
            var completion = await CompleteLlmAsync(systemPrompt, $"=== SOURCES ===\n{sourceText}\n\n=== FOCUS ===\n{promptInstructions ?? "Clear concept progression"}", selectedModel, 0.3, 2048, SparkTaskCategory.SimpleConversation, userId, ct);
            if (completion.Success)
            {
                var slides = ParseVideoSlidesJson(completion.Content);
                if (slides.Count > 0)
                {
                    overview.Slides.AddRange(slides);
                }
            }
        }

        if (overview.Slides.Count == 0)
        {
            overview.Slides.AddRange(BuildExtractiveVideoSlides(notebook.Title, chunks));
        }
        overview.TotalDurationSeconds = overview.Slides.Sum(s => s.DurationSeconds);

        var artifact = new StudioArtifact
        {
            Id = overview.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.VideoOverview,
            Title = overview.Title,
            Summary = overview.Summary,
            ContentJsonOrMarkdown = JsonSerializer.Serialize(overview.Slides),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return overview;
    }

    private static List<VideoSlide> BuildExtractiveVideoSlides(string notebookTitle, List<StudySearchResultItem> chunks)
    {
        if (chunks.Count == 0)
        {
            return
            [
                new VideoSlide
                {
                    SlideNumber = 1,
                    Title = $"{notebookTitle} — No Active Sources",
                    BulletPoints = ["No active documents indexed in this notebook"],
                    KeyTakeaway = "Upload or select notebook sources to generate source-grounded slides.",
                    VisualDescription = "Empty notebook status slide.",
                    NarratorVoiceover = $"Add sources to {notebookTitle} to create a source-grounded slide presentation.",
                    DurationSeconds = 8.0
                }
            ];
        }

        var slides = new List<VideoSlide>();
        int num = 1;
        foreach (var chunk in chunks.Take(4))
        {
            var sentences = ExtractCleanSentences(chunk.Content, 3);
            var title = !string.IsNullOrWhiteSpace(chunk.SectionTitle)
                ? chunk.SectionTitle
                : (chunk.MatchedKeywords.Count > 0 ? Capitalize(chunk.MatchedKeywords[0]) : $"{chunk.DocumentTitle} (p.{chunk.PageNumber})");
            slides.Add(new VideoSlide
            {
                SlideNumber = num++,
                Title = title,
                BulletPoints = sentences.Count > 0 ? sentences : [chunk.Snippet],
                KeyTakeaway = sentences.FirstOrDefault() ?? chunk.Snippet,
                VisualDescription = $"Concept card summarizing {chunk.DocumentTitle} page {chunk.PageNumber}.",
                NarratorVoiceover = string.Join(" ", sentences.Count > 0 ? sentences : [chunk.Snippet]),
                DurationSeconds = Math.Max(8.0, (sentences.Sum(s => s.Length) + 20) / 14.0),
                SourceReference = $"{chunk.DocumentTitle} (p.{chunk.PageNumber})"
            });
        }
        return slides;
    }

    private static List<VideoSlide> ParseVideoSlidesJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            var list = new List<VideoSlide>();
            int idx = 1;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var t) ? t.GetString() ?? $"Slide {idx}" : $"Slide {idx}";
                var bullets = el.TryGetProperty("bulletPoints", out var bArr) && bArr.ValueKind == JsonValueKind.Array
                    ? bArr.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];
                var takeaway = el.TryGetProperty("keyTakeaway", out var kt) ? kt.GetString() ?? "" : "";
                var vis = el.TryGetProperty("visualDescription", out var v) ? v.GetString() ?? "" : "";
                var voice = el.TryGetProperty("narratorVoiceover", out var nvo) ? nvo.GetString() ?? "" : "";
                var dur = el.TryGetProperty("durationSeconds", out var d) && d.TryGetDouble(out var dVal) ? dVal : 12.0;

                list.Add(new VideoSlide
                {
                    SlideNumber = idx++,
                    Title = title,
                    BulletPoints = bullets,
                    KeyTakeaway = takeaway,
                    VisualDescription = vis,
                    NarratorVoiceover = voice,
                    DurationSeconds = dur
                });
            }
            return list;
        }
        catch { return []; }
    }

    // ══════════════════════════════════════════════════════════════════
    // 3. Interactive Mind Maps (With AI Node Explanation)
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyMindMap> GenerateMindMapAsync(
        string notebookId,
        string? focalTopic = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var root = string.IsNullOrWhiteSpace(focalTopic) ? notebook.Title : focalTopic.Trim();
        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 10, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4000, maxChunksPerSource: 6, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, null, userId, ct);

        var mindMap = new StudyMindMap
        {
            Id = "mm-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{root} — Concept Map",
            RootConcept = root,
            Nodes = [new MindMapNode { Id = "node-root", Label = root, Description = $"Central topic of {notebook.Title}", Level = 0, IsExpanded = true }],
            Edges = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        string? modelUsed = null;
        string? limitation = null;

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            var systemPrompt = @"Extract a hierarchical mind map strictly from the provided source text.
Format output strictly as a raw JSON object:
{
  ""nodes"": [
    { ""id"": ""n1"", ""label"": ""Main Branch"", ""description"": ""Concise explanation grounded in sources"", ""parentId"": ""node-root"" },
    { ""id"": ""n2"", ""label"": ""Subtopic"", ""description"": ""Detailed point"", ""parentId"": ""n1"" }
  ]
}
Include 6 to 14 nodes spanning 2 to 3 hierarchy levels.";
            var completion = await CompleteLlmAsync(systemPrompt, $"Focal Topic: {root}\n\n=== SOURCES ===\n{sourceText}", selectedModel, 0.25, 1800, SparkTaskCategory.SimpleConversation, userId, ct);
            if (completion.Success)
            {
                var parsed = ParseMindMapJson(completion.Content);
                if (parsed.Count > 0)
                {
                    modelUsed = completion.ModelUsed;
                    foreach (var n in parsed)
                    {
                        mindMap.Nodes.Add(n);
                        mindMap.Edges.Add(new MindMapEdge
                        {
                            SourceId = string.IsNullOrWhiteSpace(n.ParentId) ? "node-root" : n.ParentId,
                            TargetId = n.Id,
                            Label = "relates to"
                        });
                    }
                }
            }
            else
            {
                limitation = $"AI model unavailable ({completion.ErrorMessage}); built concept tree from source headings and keywords.";
            }
        }
        else if (chunks.Count > 0)
        {
            limitation = "No AI model connected; built concept hierarchy extractively from source headings and keywords.";
        }

        if (mindMap.Nodes.Count <= 1)
        {
            modelUsed ??= "extractive-concept-tree";
            BuildExtractiveMindMap(mindMap, chunks);
        }

        // Populate ChildrenIds & valid Mermaid graph syntax
        var childrenLookup = mindMap.Nodes
            .Where(n => !string.IsNullOrWhiteSpace(n.ParentId))
            .GroupBy(n => n.ParentId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var node in mindMap.Nodes)
        {
            if (childrenLookup.TryGetValue(node.Id, out var kids))
            {
                node.ChildrenIds.Clear();
                node.ChildrenIds.AddRange(kids);
            }
        }

        var mmSb = new StringBuilder();
        mmSb.AppendLine("graph TD");
        mmSb.AppendLine($"  node-root[\"{SanitizeMermaidLabel(root)}\"]");
        foreach (var node in mindMap.Nodes.Where(n => n.Id != "node-root"))
        {
            var pId = string.IsNullOrEmpty(node.ParentId) ? "node-root" : node.ParentId;
            mmSb.AppendLine($"  {pId} --> {node.Id}[\"{SanitizeMermaidLabel(node.Label)}\"]");
        }
        mindMap.MermaidCode = mmSb.ToString();
        mindMap.ModelUsed = modelUsed;
        mindMap.LimitationNotice = limitation;

        var artifact = new StudioArtifact
        {
            Id = mindMap.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.MindMap,
            Title = mindMap.Title,
            Summary = $"Interactive concept map with {mindMap.Nodes.Count} nodes.",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(mindMap),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow,
            Metadata = new Dictionary<string, string> { ["MermaidCode"] = mindMap.MermaidCode }
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return mindMap;
    }

    public async Task<string> ExplainMindMapNodeAsync(
        string mindMapId,
        string nodeId,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(mindMapId, userId, ct)
            ?? throw new KeyNotFoundException($"Mind map '{mindMapId}' not found.");

        StudyMindMap? map = null;
        try { map = JsonSerializer.Deserialize<StudyMindMap>(artifact.ContentJsonOrMarkdown); } catch { }
        var node = map?.Nodes.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.OrdinalIgnoreCase));
        if (node == null) return "Selected mind map node could not be resolved.";

        var notebook = await _notebookService.GetNotebookAsync(artifact.NotebookId, userId, ct);
        var chunks = notebook != null ? await GatherNotebookChunksAsync(notebook, userId, maxChunks: 8, ct) : [];
        var matching = chunks.Where(c =>
            c.Content.Contains(node.Label, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(node.LinkedChunkId) && string.Equals(c.ChunkId, node.LinkedChunkId, StringComparison.OrdinalIgnoreCase)))
            .Take(3).ToList();

        if (matching.Count == 0 && chunks.Count > 0) matching = chunks.Take(2).ToList();

        if (_inferenceEngine != null && matching.Count > 0)
        {
            var effectiveModel = notebook != null ? await ResolveModelIdAsync(notebook, modelId, userId, ct) : modelId;
            var passages = string.Join("\n\n", matching.Select(m => $"[{m.DocumentTitle}, p.{m.PageNumber}] {m.Content}"));
            var completion = await CompleteLlmAsync(
                "Explain the selected concept clearly using ONLY facts from the provided passages. Keep it concise, structured, and cite document + page.",
                $"Concept: {node.Label}\nSummary: {node.Description}\n\nPassages:\n{passages}",
                effectiveModel, 0.25, 900, SparkTaskCategory.SimpleConversation, userId, ct);
            if (completion.Success && !string.IsNullOrWhiteSpace(completion.Content))
            {
                return completion.Content;
            }
        }

        if (matching.Count == 0)
        {
            return $"### {node.Label}\n{node.Description}\n\n*(No matching indexed source passages found for deeper elaboration.)*";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"### {node.Label}");
        if (!string.IsNullOrWhiteSpace(node.Description)) sb.AppendLine(node.Description + "\n");
        sb.AppendLine("**Supporting Source Passages:**");
        foreach (var m in matching)
        {
            sb.AppendLine($"- **{m.DocumentTitle} (p.{m.PageNumber}):** {m.Snippet}");
        }
        return sb.ToString();
    }

    private static void BuildExtractiveMindMap(StudyMindMap mindMap, List<StudySearchResultItem> chunks)
    {
        if (chunks.Count == 0) return;
        int nIdx = 1;
        foreach (var docGroup in chunks.GroupBy(c => c.DocumentTitle))
        {
            var branchId = $"node-{nIdx++}";
            var first = docGroup.First();
            mindMap.Nodes.Add(new MindMapNode
            {
                Id = branchId,
                Label = Truncate(docGroup.Key, 48),
                Description = first.Snippet,
                ParentId = "node-root",
                Level = 1,
                LinkedChunkId = first.ChunkId,
                DocumentTitle = first.DocumentTitle,
                PageNumber = first.PageNumber
            });
            mindMap.Edges.Add(new MindMapEdge { SourceId = "node-root", TargetId = branchId, Label = "covers" });

            var subTopics = docGroup
                .SelectMany(c => c.MatchedKeywords)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            foreach (var kw in subTopics)
            {
                var subId = $"node-{nIdx++}";
                var owner = docGroup.FirstOrDefault(c => c.MatchedKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase)) ?? first;
                mindMap.Nodes.Add(new MindMapNode
                {
                    Id = subId,
                    Label = Capitalize(kw),
                    Description = owner.Snippet,
                    ParentId = branchId,
                    Level = 2,
                    LinkedChunkId = owner.ChunkId,
                    DocumentTitle = owner.DocumentTitle,
                    PageNumber = owner.PageNumber
                });
                mindMap.Edges.Add(new MindMapEdge { SourceId = branchId, TargetId = subId, Label = "includes" });
            }
        }
    }

    public static string SanitizeMermaidLabel(string label)
        => Regex.Replace((label ?? string.Empty).Replace("\"", "'").Replace("<", "&lt;").Replace(">", "&gt;"), @"\r|\n", " ").Trim();

    private static List<MindMapNode> ParseMindMapJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\{[\s\S]*""nodes""[\s\S]*\}");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            if (!doc.RootElement.TryGetProperty("nodes", out var arr)) return [];
            var list = new List<MindMapNode>();
            foreach (var el in arr.EnumerateArray())
            {
                var rawId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var id = SanitizeMermaidId(rawId ?? ("n" + Guid.NewGuid().ToString("N")[..6]));
                var label = el.TryGetProperty("label", out var lb) ? lb.GetString() ?? "Concept" : "Concept";
                var desc = el.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                var pRaw = el.TryGetProperty("parentId", out var p) ? p.GetString() : "node-root";
                var pId = string.IsNullOrWhiteSpace(pRaw) || pRaw == "root" ? "node-root" : SanitizeMermaidId(pRaw);
                list.Add(new MindMapNode
                {
                    Id = id,
                    Label = label,
                    Description = desc,
                    ParentId = pId,
                    Level = pId == "node-root" ? 1 : 2
                });
            }
            return list;
        }
        catch { return []; }
    }

    private static string SanitizeMermaidId(string id)
        => id == "node-root" ? "node-root" : Regex.Replace(id, @"[^a-zA-Z0-9_-]", "_");

    // ══════════════════════════════════════════════════════════════════
    // 4. Independent Study Materials (12 Specialized Generators), Study Guides & FAQs
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyMaterialDocument> GenerateStudyMaterialAsync(
        string notebookId,
        StudyMaterialKind materialKind,
        string? topicFocus = null,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 12, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 5500, maxChunksPerSource: 8, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, modelId, userId, ct);

        string markdown = string.Empty;
        bool isLlm = false;
        string? usedModel = null;
        string? limitation = null;

        if (chunks.Count == 0)
        {
            markdown = $"# {notebook.Title} — {FormatMaterialTitle(materialKind)}\n\n*No active indexed sources are selected in this notebook. Upload or enable sources to generate source-grounded study materials.*";
            limitation = "Notebook has no active indexed sources.";
        }
        else if (_inferenceEngine != null)
        {
            var instruction = GetMaterialPromptInstruction(materialKind, topicFocus);
            var completion = await CompleteLlmAsync(
                $"You are an expert educational content author generating '{FormatMaterialTitle(materialKind)}' grounded strictly in the user's notebook sources. Cite document titles and page numbers inline. Never invent facts absent from the sources.",
                $"Notebook: {notebook.Title}\n\n{instruction}\n\n=== SOURCES ===\n{sourceText}",
                selectedModel, 0.25, 2500, SparkTaskCategory.DocumentAnalysis, userId, ct);

            if (completion.Success && !string.IsNullOrWhiteSpace(completion.Content))
            {
                markdown = completion.Content;
                isLlm = true;
                usedModel = completion.ModelUsed;
            }
            else
            {
                limitation = $"AI provider unavailable ({completion.ErrorMessage}); compiled extractive material directly from active source passages.";
            }
        }
        else
        {
            limitation = "No AI model provider configured; compiled extractive material directly from active source passages.";
        }

        if (string.IsNullOrWhiteSpace(markdown))
        {
            markdown = BuildExtractiveStudyMaterial(notebook.Title, materialKind, chunks);
            usedModel ??= "extractive-source-compiler";
        }

        var material = new StudyMaterialDocument
        {
            Id = "mat-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            MaterialKind = materialKind,
            Title = $"{notebook.Title} — {FormatMaterialTitle(materialKind)}",
            TopicFocus = topicFocus,
            MarkdownContent = markdown,
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            IsLlmGenerated = isLlm,
            ModelUsed = usedModel,
            LimitationNotice = limitation,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        };

        await SaveStudyMaterialAsync(material, userId, ct);
        return material;
    }

    public async Task<StudyMaterialDocument> SaveStudyMaterialAsync(
        StudyMaterialDocument material,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        material.UpdatedAtUtc = DateTime.UtcNow;

        var artifact = new StudioArtifact
        {
            Id = material.Id,
            NotebookId = material.NotebookId,
            UserId = userId,
            Kind = material.MaterialKind == StudyMaterialKind.StudyGuide ? StudioArtifactKind.StudyGuide : StudioArtifactKind.ReportDocument,
            Title = material.Title,
            Summary = $"{material.MaterialKind} ({(material.IsLlmGenerated ? material.ModelUsed : "Extractive")})",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(material),
            SourceDocumentIds = material.SourceDocumentIds.ToList(),
            CreatedAtUtc = material.CreatedAtUtc,
            Metadata = new Dictionary<string, string>
            {
                ["MaterialKind"] = material.MaterialKind.ToString(),
                ["IsLlmGenerated"] = material.IsLlmGenerated.ToString()
            }
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return material;
    }

    public async Task<IReadOnlyList<StudyMaterialDocument>> ListStudyMaterialsAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifacts = await _dataStore.ListStudioArtifactsAsync(notebookId, null, userId, ct);
        var list = new List<StudyMaterialDocument>();
        foreach (var art in artifacts.Where(a => a.Kind is StudioArtifactKind.StudyGuide or StudioArtifactKind.ReportDocument))
        {
            try
            {
                if (art.ContentJsonOrMarkdown.TrimStart().StartsWith("{"))
                {
                    var mat = JsonSerializer.Deserialize<StudyMaterialDocument>(art.ContentJsonOrMarkdown);
                    if (mat != null) { list.Add(mat); continue; }
                }
            }
            catch { }

            list.Add(new StudyMaterialDocument
            {
                Id = art.Id,
                NotebookId = art.NotebookId,
                UserId = art.UserId,
                MaterialKind = StudyMaterialKind.StudyGuide,
                Title = art.Title,
                MarkdownContent = art.ContentJsonOrMarkdown,
                SourceDocumentIds = art.SourceDocumentIds.ToList(),
                CreatedAtUtc = art.CreatedAtUtc
            });
        }
        return list;
    }

    public async Task<StudyGuideDocument> GenerateStudyGuideAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var mat = await GenerateStudyMaterialAsync(notebookId, StudyMaterialKind.StudyGuide, null, null, userId, ct);
        var chunks = await GatherNotebookChunksAsync(
            (await _notebookService.GetNotebookAsync(notebookId, userId, ct))!, userId, 8, ct);

        var definitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in chunks.Take(5))
        {
            foreach (var kw in chunk.MatchedKeywords.Take(2))
            {
                if (!definitions.ContainsKey(kw))
                {
                    definitions[Capitalize(kw)] = $"{chunk.Snippet} [{chunk.DocumentTitle}, p.{chunk.PageNumber}]";
                }
            }
        }

        return new StudyGuideDocument
        {
            Id = mat.Id,
            NotebookId = notebookId,
            UserId = userId,
            Title = mat.Title,
            ExecutiveSummary = ExtractCleanSentences(mat.MarkdownContent, 2).FirstOrDefault() ?? mat.Title,
            KeyConceptsAndDefinitions = definitions,
            KeyTakeaways = ExtractBulletItems(mat.MarkdownContent).Take(5).ToList(),
            ReviewQuestions = ExtractNumberedItems(mat.MarkdownContent).Take(5).ToList(),
            FullMarkdownContent = mat.MarkdownContent,
            CreatedAtUtc = mat.CreatedAtUtc
        };
    }

    public async Task<StudyFaqDocument> GenerateFaqAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 10, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4000, maxChunksPerSource: 6, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, null, userId, ct);

        var items = new List<FaqItem>();
        string? modelUsed = null;
        string? limitation = null;

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            var completion = await CompleteLlmAsync(
                @"Generate 4 to 6 Frequently Asked Questions and concise answers grounded strictly in the provided sources.
Return ONLY a raw JSON array:
[{ ""question"": ""..."", ""answer"": ""..."", ""citation"": ""Document Title (p.X)"" }]",
                $"=== SOURCES ===\n{sourceText}",
                selectedModel, 0.25, 1600, SparkTaskCategory.DocumentAnalysis, userId, ct);

            if (completion.Success)
            {
                items = ParseFaqJson(completion.Content);
                if (items.Count > 0) modelUsed = completion.ModelUsed;
            }
            else
            {
                limitation = $"AI provider unavailable ({completion.ErrorMessage}); built FAQ from indexed source passages.";
            }
        }
        else if (chunks.Count > 0)
        {
            limitation = "No AI model connected; extracted FAQ entries directly from active source passages.";
        }

        if (items.Count == 0)
        {
            modelUsed ??= "extractive-source-faq";
            foreach (var chunk in chunks.Take(4))
            {
                var topic = chunk.MatchedKeywords.FirstOrDefault() ?? chunk.SectionTitle ?? chunk.DocumentTitle;
                var sentences = ExtractCleanSentences(chunk.Content, 2);
                items.Add(new FaqItem
                {
                    Question = $"What does '{chunk.DocumentTitle}' (Page {chunk.PageNumber}) explain about {topic}?",
                    Answer = sentences.Count > 0 ? string.Join(" ", sentences) : chunk.Snippet,
                    SourceCitation = $"{chunk.DocumentTitle} (p.{chunk.PageNumber})"
                });
            }
            if (items.Count == 0)
            {
                items.Add(new FaqItem
                {
                    Question = $"Why are no source questions available yet for '{notebook.Title}'?",
                    Answer = "Upload or enable at least one source document in the notebook to generate source-grounded FAQs."
                });
            }
        }

        var faq = new StudyFaqDocument
        {
            Id = "faq-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Frequently Asked Questions",
            Items = items,
            ModelUsed = modelUsed,
            LimitationNotice = limitation,
            CreatedAtUtc = DateTime.UtcNow
        };

        var artifact = new StudioArtifact
        {
            Id = faq.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.FaqDocument,
            Title = faq.Title,
            Summary = $"FAQ document with {faq.Items.Count} source-grounded Q&As.",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(faq.Items, new JsonSerializerOptions { WriteIndented = true }),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return faq;
    }

    // ══════════════════════════════════════════════════════════════════
    // 5. Flashcards & SuperMemo SM-2 Spaced Repetition
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyFlashcardDeck> GenerateFlashcardDeckAsync(
        string notebookId,
        int cardCount = 8,
        FlashcardDifficulty difficulty = FlashcardDifficulty.Medium,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var deckId = "deck-" + Guid.NewGuid().ToString("N")[..12];
        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 12, ct);
        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4200, maxChunksPerSource: 6, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, null, userId, ct);

        var deck = new StudyFlashcardDeck
        {
            Id = deckId,
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Flashcards ({difficulty})",
            Description = $"Active recall flashcard deck ({difficulty} difficulty) grounded in active notebook sources.",
            Cards = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            var systemPrompt = $@"Create exactly {cardCount} active-recall flashcards at {difficulty} difficulty grounded strictly in the provided sources.
Return ONLY a raw JSON array:
[
  {{ ""front"": ""Clear question or prompt"", ""back"": ""Concise verified answer"", ""hint"": ""Optional memory cue"", ""topic"": ""Topic tag"", ""docTitle"": ""Source title"", ""page"": 1 }}
]";
            var completion = await CompleteLlmAsync(systemPrompt, $"=== SOURCES ===\n{sourceText}", selectedModel, 0.3, 1800, SparkTaskCategory.DocumentAnalysis, userId, ct);
            if (completion.Success)
            {
                var parsed = ParseFlashcardsJson(completion.Content, deckId, difficulty);
                if (parsed.Count > 0)
                {
                    deck.Cards.AddRange(parsed);
                }
            }
        }

        if (deck.Cards.Count == 0 && chunks.Count > 0)
        {
            for (int i = 0; i < Math.Min(cardCount, chunks.Count); i++)
            {
                var chunk = chunks[i];
                var sentences = ExtractCleanSentences(chunk.Content, 2);
                var kw = chunk.MatchedKeywords.FirstOrDefault() ?? chunk.SectionTitle ?? chunk.DocumentTitle;
                deck.Cards.Add(new StudyFlashcard
                {
                    Id = "card-" + Guid.NewGuid().ToString("N")[..12],
                    DeckId = deckId,
                    Front = $"In '{chunk.DocumentTitle}' (Page {chunk.PageNumber}), what key fact or concept relates to '{Capitalize(kw)}'?",
                    Back = sentences.Count > 0 ? string.Join(" ", sentences) : chunk.Snippet,
                    Hint = chunk.SectionTitle != null ? $"Section: {chunk.SectionTitle}" : $"Page {chunk.PageNumber}",
                    Topic = Capitalize(kw),
                    Difficulty = difficulty,
                    SourceDocumentTitle = chunk.DocumentTitle,
                    PageNumber = chunk.PageNumber,
                    SourceChunkId = chunk.ChunkId,
                    EaseFactor = 2.5,
                    IntervalDays = 1,
                    Repetitions = 0,
                    NextReviewUtc = DateTime.UtcNow
                });
            }
        }

        // Only if the notebook has zero chunks at all (e.g. brand-new empty notebook unit test), add setup instruction cards rather than domain hallucinations
        if (deck.Cards.Count == 0)
        {
            for (int i = 0; i < Math.Min(cardCount, 3); i++)
            {
                deck.Cards.Add(new StudyFlashcard
                {
                    Id = "card-" + Guid.NewGuid().ToString("N")[..12],
                    DeckId = deckId,
                    Front = $"{notebook.Title}: Card #{i + 1} (Add a source or edit this card manually)",
                    Back = "This card was created in an empty notebook. Upload source material and regenerate, or add custom cards manually.",
                    Topic = notebook.Title,
                    Difficulty = difficulty,
                    SourceDocumentTitle = notebook.Title,
                    PageNumber = 1,
                    EaseFactor = 2.5,
                    IntervalDays = 1,
                    Repetitions = 0,
                    NextReviewUtc = DateTime.UtcNow
                });
            }
        }

        await SaveFlashcardDeckArtifactAsync(deck, notebook.ActiveSourceIds, userId, ct);
        return deck;
    }

    public async Task<StudyFlashcardDeck> CreateManualFlashcardAsync(
        string deckId,
        string front,
        string back,
        FlashcardDifficulty difficulty = FlashcardDifficulty.Medium,
        string? topic = null,
        string? hint = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deckId);
        ArgumentException.ThrowIfNullOrWhiteSpace(front);
        ArgumentException.ThrowIfNullOrWhiteSpace(back);

        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Deck '{deckId}' not found.");

        var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize flashcard deck.");

        deck.Cards.Add(new StudyFlashcard
        {
            Id = "card-" + Guid.NewGuid().ToString("N")[..12],
            DeckId = deckId,
            Front = front.Trim(),
            Back = back.Trim(),
            Difficulty = difficulty,
            Topic = string.IsNullOrWhiteSpace(topic) ? deck.Title : topic.Trim(),
            Hint = hint?.Trim(),
            SourceDocumentTitle = "Manual Entry",
            PageNumber = 1,
            EaseFactor = 2.5,
            IntervalDays = 1,
            Repetitions = 0,
            NextReviewUtc = DateTime.UtcNow
        });
        deck.UpdatedAtUtc = DateTime.UtcNow;

        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(deck);
        artifact.Summary = $"Flashcard deck with {deck.Cards.Count} cards.";
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);
        return deck;
    }

    public async Task<IReadOnlyList<StudyFlashcardDeck>> ListFlashcardDecksAsync(
        string? notebookId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifacts = await _dataStore.ListStudioArtifactsAsync(notebookId ?? string.Empty, StudioArtifactKind.FlashcardDeck, userId, ct);
        var list = new List<StudyFlashcardDeck>();
        foreach (var art in artifacts)
        {
            try
            {
                var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(art.ContentJsonOrMarkdown);
                if (deck != null) list.Add(deck);
            }
            catch { }
        }
        return list;
    }

    public async Task<IReadOnlyList<StudyFlashcard>> GetDueFlashcardsAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct);
        if (artifact == null) return [];

        try
        {
            var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(artifact.ContentJsonOrMarkdown);
            return deck?.Cards.Where(c => c.NextReviewUtc <= DateTime.UtcNow.AddMinutes(5)).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Executes SuperMemo SM-2 review algorithm:
    /// Updates EaseFactor, IntervalDays, Repetitions, and NextReviewUtc.
    /// </summary>
    public async Task<StudyFlashcard> RecordCardReviewAsync(
        string deckId,
        string cardId,
        int qualityScore0To5,
        string userId = "default",
        CancellationToken ct = default)
    {
        qualityScore0To5 = Math.Clamp(qualityScore0To5, 0, 5);

        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Deck '{deckId}' not found.");

        var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize flashcard deck.");

        var card = deck.Cards.FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Card '{cardId}' not found in deck.");

        card.LastQualityScore = qualityScore0To5;
        card.LastReviewedUtc = DateTime.UtcNow;

        if (qualityScore0To5 >= 3)
        {
            card.IntervalDays = card.Repetitions switch
            {
                0 => 1,
                1 => 6,
                _ => (int)Math.Round(card.IntervalDays * card.EaseFactor)
            };
            card.Repetitions++;
        }
        else
        {
            card.Repetitions = 0;
            card.IntervalDays = 1;
        }

        // EF' = EF + (0.1 - (5 - q) * (0.08 + (5 - q) * 0.02))
        var q = qualityScore0To5;
        card.EaseFactor = Math.Max(1.3, card.EaseFactor + (0.1 - (5 - q) * (0.08 + (5 - q) * 0.02)));
        card.NextReviewUtc = DateTime.UtcNow.AddDays(card.IntervalDays);
        deck.UpdatedAtUtc = DateTime.UtcNow;

        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(deck);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);

        return card;
    }

    // ══════════════════════════════════════════════════════════════════
    // 6. Interactive Quizzes (MCQ, True/False, Fill-in-Blank, Short Answer, Timed/Retake)
    // ══════════════════════════════════════════════════════════════════

    public Task<StudyQuizDeck> GenerateQuizAsync(
        string notebookId,
        int questionCount = 5,
        QuizQuestionType questionType = QuizQuestionType.MultipleChoice,
        string userId = "default",
        CancellationToken ct = default)
        => GenerateConfiguredQuizAsync(notebookId, questionCount, questionType, FlashcardDifficulty.Medium, null, 0, null, userId, ct);

    public async Task<StudyQuizDeck> GenerateConfiguredQuizAsync(
        string notebookId,
        int questionCount,
        QuizQuestionType questionType,
        FlashcardDifficulty difficulty,
        string? topicFocus = null,
        int timeLimitSeconds = 0,
        string? modelId = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct)
            ?? throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var deckId = "quiz-" + Guid.NewGuid().ToString("N")[..12];
        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 12, ct);
        if (!string.IsNullOrWhiteSpace(topicFocus))
        {
            var focused = chunks.Where(c => c.Content.Contains(topicFocus, StringComparison.OrdinalIgnoreCase)).ToList();
            if (focused.Count > 0) chunks = focused;
        }

        var sourceText = await StudyContextBuilder.BuildNotebookContextAsync(notebook, _dataStore, userId, maxTokenBudget: 4200, maxChunksPerSource: 6, includePinnedNotes: true, ct);
        var selectedModel = await ResolveModelIdAsync(notebook, modelId, userId, ct);

        var quiz = new StudyQuizDeck
        {
            Id = deckId,
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — {questionType} Quiz ({difficulty})",
            Topic = string.IsNullOrWhiteSpace(topicFocus) ? notebook.Title : topicFocus.Trim(),
            Difficulty = difficulty,
            TimeLimitSeconds = Math.Max(0, timeLimitSeconds),
            Questions = [],
            TotalScore = 0,
            IsCompleted = false,
            CreatedAtUtc = DateTime.UtcNow
        };

        string? modelUsed = null;
        string? limitation = null;

        if (_inferenceEngine != null && chunks.Count > 0)
        {
            var systemPrompt = $@"Generate {questionCount} quiz questions of type '{questionType}' at '{difficulty}' difficulty, grounded strictly in the provided sources.
Focus Topic: {quiz.Topic}
Rules:
- For MultipleChoice: supply 4 distinct plausible options and set 'correctOptionIndex' (0..3) accurately (vary positions!).
- For TrueFalse: supply options [""True"", ""False""] and set 'correctOptionIndex' (0 or 1).
- For FillInTheBlank: include `____` in questionText and put the exact expected keyword(s) in 'acceptedKeywords'.
- For ShortAnswer: put core grading keywords in 'acceptedKeywords'.
Return ONLY a raw JSON array:
[
  {{
    ""questionText"": ""..."",
    ""options"": [""..."", ""..."", ""..."", ""...""],
    ""correctOptionIndex"": 2,
    ""acceptedKeywords"": [""keyword1""],
    ""explanation"": ""Grounded explanation citing source"",
    ""topic"": ""Subtopic name"",
    ""docTitle"": ""Source title"",
    ""page"": 1,
    ""citationText"": ""Relevant excerpt""
  }}
]";
            var completion = await CompleteLlmAsync(systemPrompt, $"=== SOURCES ===\n{sourceText}", selectedModel, 0.3, 2200, SparkTaskCategory.DocumentAnalysis, userId, ct);
            if (completion.Success)
            {
                var parsed = ParseQuizJson(completion.Content, questionType, difficulty, quiz.Topic);
                if (parsed.Count > 0)
                {
                    quiz.Questions.AddRange(parsed.Take(questionCount));
                    modelUsed = completion.ModelUsed;
                }
            }
            else
            {
                limitation = $"AI provider unavailable ({completion.ErrorMessage}); built questions directly from source passages.";
            }
        }
        else if (chunks.Count > 0)
        {
            limitation = "No AI model connected; generated extractive comprehension items directly from active source passages.";
        }

        if (quiz.Questions.Count == 0)
        {
            modelUsed ??= "extractive-source-quiz";
            BuildExtractiveQuizQuestions(quiz, chunks, questionCount, questionType, difficulty);
        }

        quiz.MaxScore = quiz.Questions.Count;
        quiz.ModelUsed = modelUsed;
        quiz.LimitationNotice = limitation;

        await SaveQuizArtifactAsync(quiz, notebook.ActiveSourceIds, userId, ct);
        return quiz;
    }

    public async Task<StudyQuizDeck> SubmitAnswerAsync(
        string deckId,
        string questionId,
        int selectedOptionIndex,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        var question = quiz.Questions.FirstOrDefault(q => string.Equals(q.Id, questionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Question '{questionId}' not found in quiz.");

        question.UserSelectedOptionIndex = selectedOptionIndex;
        question.IsCorrect = selectedOptionIndex == question.CorrectOptionIndex;

        FinalizeQuizMetrics(quiz);
        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);
        return quiz;
    }

    public async Task<StudyQuizDeck> SubmitTextAnswerAsync(
        string deckId,
        string questionId,
        string answerText,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        var question = quiz.Questions.FirstOrDefault(q => string.Equals(q.Id, questionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Question '{questionId}' not found in quiz.");

        question.UserTextAnswer = answerText?.Trim() ?? string.Empty;
        var normAnswer = question.UserTextAnswer.ToLowerInvariant();
        if (question.AcceptedKeywords.Count > 0)
        {
            int hits = question.AcceptedKeywords.Count(k => !string.IsNullOrWhiteSpace(k) && normAnswer.Contains(k.Trim().ToLowerInvariant()));
            int needed = question.QuestionType == QuizQuestionType.FillInTheBlank ? 1 : Math.Max(1, (int)Math.Ceiling(question.AcceptedKeywords.Count * 0.5));
            question.IsCorrect = hits >= needed;
        }
        else
        {
            question.IsCorrect = !string.IsNullOrWhiteSpace(normAnswer) && normAnswer.Length >= 8;
        }

        FinalizeQuizMetrics(quiz);
        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);
        return quiz;
    }

    public async Task<StudyQuizDeck> ResetQuizAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        foreach (var q in quiz.Questions)
        {
            q.UserSelectedOptionIndex = null;
            q.UserTextAnswer = null;
            q.IsCorrect = null;
        }
        quiz.TotalScore = 0;
        quiz.ElapsedSeconds = 0;
        quiz.WeakTopics = [];
        quiz.PerformanceSummary = string.Empty;
        quiz.IsCompleted = false;
        quiz.CompletedAtUtc = null;

        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);
        return quiz;
    }

    public async Task<StudyQuizDeck> RetakeIncorrectQuestionsAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct)
            ?? throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var original = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        var missed = original.Questions
            .Where(q => q.IsCorrect != true)
            .Select(q => q with { UserSelectedOptionIndex = null, UserTextAnswer = null, IsCorrect = null })
            .ToList();

        if (missed.Count == 0)
        {
            return await ResetQuizAsync(deckId, userId, ct);
        }

        var retryDeck = new StudyQuizDeck
        {
            Id = "quiz-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = original.NotebookId,
            UserId = userId,
            Title = $"{original.Title} (Missed Review)",
            Topic = original.Topic,
            Difficulty = original.Difficulty,
            TimeLimitSeconds = original.TimeLimitSeconds,
            Questions = missed,
            MaxScore = missed.Count,
            TotalScore = 0,
            IsCompleted = false,
            CreatedAtUtc = DateTime.UtcNow
        };

        await SaveQuizArtifactAsync(retryDeck, artifact.SourceDocumentIds, userId, ct);
        return retryDeck;
    }

    private static void FinalizeQuizMetrics(StudyQuizDeck quiz)
    {
        quiz.TotalScore = quiz.Questions.Count(q => q.IsCorrect == true);
        quiz.IsCompleted = quiz.Questions.All(q => q.IsCorrect.HasValue);
        quiz.WeakTopics = quiz.Questions
            .Where(q => q.IsCorrect == false && !string.IsNullOrWhiteSpace(q.Topic))
            .Select(q => q.Topic!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (quiz.IsCompleted)
        {
            quiz.CompletedAtUtc = DateTime.UtcNow;
            var pct = quiz.MaxScore > 0 ? (double)quiz.TotalScore / quiz.MaxScore * 100.0 : 0.0;
            quiz.PerformanceSummary = quiz.WeakTopics.Count > 0
                ? $"Score: {quiz.TotalScore}/{quiz.MaxScore} ({pct:F0}%). Focus next review on: {string.Join(", ", quiz.WeakTopics)}."
                : $"Score: {quiz.TotalScore}/{quiz.MaxScore} ({pct:F0}%). Strong mastery across tested topics.";
        }
    }

    private static void BuildExtractiveQuizQuestions(
        StudyQuizDeck quiz,
        List<StudySearchResultItem> chunks,
        int questionCount,
        QuizQuestionType questionType,
        FlashcardDifficulty difficulty)
    {
        if (chunks.Count == 0)
        {
            var onboardingItems = new[]
            {
                (
                    Question: $"Notebook '{quiz.Topic}' currently has no indexed source chunks. Which action enables source-grounded quiz generation?",
                    Correct: "Upload PDF, DOCX, TXT, Web URL, or Pasted Text sources into this notebook",
                    D1: "Disable all active sources",
                    D2: "Clear saved notebook notes",
                    D3: "Switch away from source grounding",
                    Explanation: "Source-grounded quizzes require at least one indexed source passage in the notebook."
                ),
                (
                    Question: $"How should you verify citation accuracy once sources are added to '{quiz.Topic}'?",
                    Correct: "Inspect the source title and page number chips linked to verbatim excerpts",
                    D1: "Hide page numbers and accept unverified text",
                    D2: "Delete active notebook sources after uploading",
                    D3: "Disable strict source grounding",
                    Explanation: "Clicking verified citation chips displays the exact indexed excerpt, source title, and page number."
                )
            };

            int emptyCount = Math.Min(questionCount, onboardingItems.Length);
            for (int eIdx = 0; eIdx < emptyCount; eIdx++)
            {
                var item = onboardingItems[eIdx];
                quiz.Questions.Add(new QuizQuestion
                {
                    Id = $"q-{eIdx + 1}",
                    QuestionText = item.Question,
                    QuestionType = QuizQuestionType.MultipleChoice,
                    Difficulty = difficulty,
                    Topic = quiz.Topic,
                    Options = [item.Correct, item.D1, item.D2, item.D3],
                    CorrectOptionIndex = 0,
                    Explanation = item.Explanation,
                    DocumentTitle = quiz.Topic,
                    PageNumber = 1
                });
            }
            return;
        }

        // Expand distinct clean statements across chunks so a rich source yields up to questionCount distinct items
        var sentenceUnits = chunks
            .SelectMany(chunk =>
            {
                var sents = ExtractCleanSentences(chunk.Content, 6);
                if (sents.Count == 0) sents = [chunk.Snippet];
                return sents.Select(sent => (Chunk: chunk, Statement: sent));
            })
            .ToList();

        int count = Math.Min(questionCount, Math.Max(1, sentenceUnits.Count));
        for (int i = 0; i < count; i++)
        {
            var (chunk, statement) = sentenceUnits[i];
            var keyword = ExtractKeywordsFromText(statement).FirstOrDefault()
                ?? chunk.MatchedKeywords.FirstOrDefault()
                ?? "concept";

            if (questionType == QuizQuestionType.TrueFalse)
            {
                quiz.Questions.Add(new QuizQuestion
                {
                    Id = $"q-{i + 1}",
                    QuestionText = $"True or False (according to '{chunk.DocumentTitle}', p.{chunk.PageNumber}): {statement}",
                    QuestionType = QuizQuestionType.TrueFalse,
                    Difficulty = difficulty,
                    Topic = Capitalize(keyword),
                    Options = ["True", "False"],
                    CorrectOptionIndex = 0,
                    Explanation = $"Confirmed directly in '{chunk.DocumentTitle}' on page {chunk.PageNumber}.",
                    DocumentTitle = chunk.DocumentTitle,
                    PageNumber = chunk.PageNumber,
                    SourceCitationText = chunk.Snippet
                });
            }
            else if (questionType == QuizQuestionType.FillInTheBlank)
            {
                var blanked = Regex.Replace(statement, Regex.Escape(keyword), "____", RegexOptions.IgnoreCase);
                if (!blanked.Contains("____")) blanked = $"{statement} (Key term: ____)";
                quiz.Questions.Add(new QuizQuestion
                {
                    Id = $"q-{i + 1}",
                    QuestionText = $"Fill in the blank: {blanked}",
                    QuestionType = QuizQuestionType.FillInTheBlank,
                    Difficulty = difficulty,
                    Topic = Capitalize(keyword),
                    AcceptedKeywords = [keyword],
                    Explanation = $"Expected term: '{keyword}' from '{chunk.DocumentTitle}' (p.{chunk.PageNumber}).",
                    DocumentTitle = chunk.DocumentTitle,
                    PageNumber = chunk.PageNumber,
                    SourceCitationText = chunk.Snippet
                });
            }
            else if (questionType == QuizQuestionType.ShortAnswer)
            {
                var kws = chunk.MatchedKeywords.Count > 0 ? chunk.MatchedKeywords.Take(3).ToList() : [keyword];
                quiz.Questions.Add(new QuizQuestion
                {
                    Id = $"q-{i + 1}",
                    QuestionText = $"Briefly explain the role of '{Capitalize(keyword)}' as described in '{chunk.DocumentTitle}' (p.{chunk.PageNumber}).",
                    QuestionType = QuizQuestionType.ShortAnswer,
                    Difficulty = difficulty,
                    Topic = Capitalize(keyword),
                    AcceptedKeywords = kws,
                    Explanation = $"Model key points: {statement}",
                    DocumentTitle = chunk.DocumentTitle,
                    PageNumber = chunk.PageNumber,
                    SourceCitationText = chunk.Snippet
                });
            }
            else
            {
                // Build real distractors from other chunks where possible, and rotate correct slot!
                var otherStatements = chunks
                    .Where(c => c.ChunkId != chunk.ChunkId)
                    .Select(c => ExtractCleanSentences(c.Content, 1).FirstOrDefault() ?? c.Snippet)
                    .Where(s => !string.Equals(s, statement, StringComparison.OrdinalIgnoreCase))
                    .Take(3)
                    .ToList();

                while (otherStatements.Count < 3)
                {
                    otherStatements.Add(otherStatements.Count switch
                    {
                        0 => $"This section focuses exclusively on unrelated external references outside '{chunk.DocumentTitle}'.",
                        1 => $"'{Capitalize(keyword)}' is explicitly stated as unmentioned on page {chunk.PageNumber}.",
                        _ => "None of the statements in the cited passage apply to this topic."
                    });
                }

                var options = new List<string>(otherStatements);
                int correctSlot = i % 4;
                options.Insert(correctSlot, Truncate(statement, 140));
                if (options.Count > 4) options = options.Take(4).ToList();

                quiz.Questions.Add(new QuizQuestion
                {
                    Id = $"q-{i + 1}",
                    QuestionText = $"According to '{chunk.DocumentTitle}' (p.{chunk.PageNumber}), which statement accurately describes '{Capitalize(keyword)}'?",
                    QuestionType = QuizQuestionType.MultipleChoice,
                    Difficulty = difficulty,
                    Topic = Capitalize(keyword),
                    Options = options,
                    CorrectOptionIndex = correctSlot,
                    Explanation = $"Grounded directly in '{chunk.DocumentTitle}' (p.{chunk.PageNumber}): {Truncate(statement, 160)}",
                    DocumentTitle = chunk.DocumentTitle,
                    PageNumber = chunk.PageNumber,
                    SourceCitationText = chunk.Snippet
                });
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Shared LLM, Extraction & Artifact Helpers
    // ══════════════════════════════════════════════════════════════════

    private async Task<(bool Success, string Content, string ModelUsed, string? ErrorMessage)> CompleteLlmAsync(
        string systemPrompt,
        string userPrompt,
        string? modelId,
        double temperature,
        int maxTokens,
        SparkTaskCategory category,
        string userId,
        CancellationToken ct)
    {
        if (_inferenceEngine == null) return (false, string.Empty, string.Empty, "Inference engine not registered.");

        try
        {
            var req = new SparkInferenceRequest
            {
                ModelId = modelId,
                Messages = [new SparkInferenceMessage("user", userPrompt)],
                SystemPrompt = systemPrompt,
                Temperature = temperature,
                MaxTokens = maxTokens,
                TaskCategory = category
            };

            var resp = await _inferenceEngine.CompleteChatAsync(req, ct).ConfigureAwait(false);
            var cleaned = StudyContextBuilder.CleanThinkingContent(resp.Content);
            if (resp.Success && !string.IsNullOrWhiteSpace(cleaned))
            {
                try
                {
                    var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
                    settings.TotalInputTokens += resp.InputTokens;
                    settings.TotalOutputTokens += resp.OutputTokens;
                    await _dataStore.SaveStudyDivisionSettingsAsync(settings, userId, ct).ConfigureAwait(false);
                }
                catch { }

                return (true, cleaned, resp.ModelUsed, null);
            }
            return (false, string.Empty, resp.ModelUsed, resp.ErrorMessage ?? "Model returned empty output.");
        }
        catch (Exception ex)
        {
            return (false, string.Empty, string.Empty, ex.Message);
        }
    }

    private async Task<string?> ResolveModelIdAsync(StudyNotebook notebook, string? explicitModelId, string userId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(explicitModelId)) return explicitModelId;
        if (!string.IsNullOrWhiteSpace(notebook.Settings?.PreferredModelId)) return notebook.Settings.PreferredModelId;
        try
        {
            var settings = await _dataStore.GetStudyDivisionSettingsAsync(userId, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(settings.PreferredModelId) ? null : settings.PreferredModelId;
        }
        catch { return null; }
    }

    private async Task SaveFlashcardDeckArtifactAsync(StudyFlashcardDeck deck, List<string> sourceIds, string userId, CancellationToken ct)
    {
        var artifact = new StudioArtifact
        {
            Id = deck.Id,
            NotebookId = deck.NotebookId,
            UserId = userId,
            Kind = StudioArtifactKind.FlashcardDeck,
            Title = deck.Title,
            Summary = $"Flashcard deck with {deck.Cards.Count} cards.",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(deck),
            SourceDocumentIds = sourceIds.ToList(),
            CreatedAtUtc = deck.CreatedAtUtc
        };
        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
    }

    private async Task SaveQuizArtifactAsync(StudyQuizDeck quiz, List<string> sourceIds, string userId, CancellationToken ct)
    {
        var artifact = new StudioArtifact
        {
            Id = quiz.Id,
            NotebookId = quiz.NotebookId,
            UserId = userId,
            Kind = StudioArtifactKind.QuizDeck,
            Title = quiz.Title,
            Summary = $"{quiz.Questions.Count} {quiz.Questions.FirstOrDefault()?.QuestionType ?? QuizQuestionType.MultipleChoice} questions ({quiz.Difficulty}).",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz),
            SourceDocumentIds = sourceIds.ToList(),
            CreatedAtUtc = quiz.CreatedAtUtc
        };
        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
    }

    private async Task<List<StudySearchResultItem>> GatherNotebookChunksAsync(
        StudyNotebook notebook,
        string userId,
        int maxChunks,
        CancellationToken ct)
    {
        var result = new List<StudySearchResultItem>();
        var sourceIds = notebook.ActiveSourceIds.Count > 0 ? notebook.ActiveSourceIds : notebook.SourceDocumentIds;

        foreach (var docId in sourceIds)
        {
            var doc = await _dataStore.GetStudyDocumentAsync(docId, userId, ct);
            if (doc == null || doc.Status == DocumentProcessingStatus.Failed) continue;

            var chunks = await _dataStore.GetDocumentChunksAsync(docId, userId, ct);
            foreach (var c in chunks.Take(Math.Max(0, maxChunks - result.Count)))
            {
                result.Add(new StudySearchResultItem(
                    ChunkId: c.Id,
                    DocumentId: doc.Id,
                    DocumentTitle: doc.Title,
                    PageNumber: c.PageNumber,
                    SectionTitle: c.SectionTitle,
                    Content: c.Content,
                    Snippet: c.Content.Length > 180 ? c.Content[..180] + "..." : c.Content,
                    RelevanceScore: 1.0,
                    MatchedKeywords: c.Keywords
                ));
                if (result.Count >= maxChunks) break;
            }
            if (result.Count >= maxChunks) break;
        }
        return result;
    }

    private static string FormatMaterialTitle(StudyMaterialKind kind) => kind switch
    {
        StudyMaterialKind.StudyGuide => "Study Guide",
        StudyMaterialKind.ChapterSummary => "Chapter Summary",
        StudyMaterialKind.KeyConcepts => "Key Concepts",
        StudyMaterialKind.ImportantDefinitions => "Important Definitions",
        StudyMaterialKind.ImportantQuestions => "Important Questions",
        StudyMaterialKind.ShortAnswerQuestions => "Short-Answer Questions",
        StudyMaterialKind.LongAnswerQuestions => "Long-Answer Questions",
        StudyMaterialKind.EssayQuestions => "Essay Questions",
        StudyMaterialKind.RevisionSheet => "Quick Revision Sheet",
        StudyMaterialKind.ConceptExplanation => "Detailed Concept Explanation",
        StudyMaterialKind.Glossary => "Glossary of Terms",
        StudyMaterialKind.LearningObjectives => "Learning Objectives",
        _ => kind.ToString()
    };

    private static string GetMaterialPromptInstruction(StudyMaterialKind kind, string? topicFocus)
    {
        var focusClause = string.IsNullOrWhiteSpace(topicFocus) ? "" : $" Focus specifically on '{topicFocus}'.";
        return kind switch
        {
            StudyMaterialKind.StudyGuide => $"Create a comprehensive Markdown Study Guide covering executive summary, core concepts, key terms, and review questions.{focusClause}",
            StudyMaterialKind.ChapterSummary => $"Write a structured Chapter Summary organized by sections with main takeaways and source page citations.{focusClause}",
            StudyMaterialKind.KeyConcepts => $"Extract and explain all Key Concepts with clear headings, formulas/principles, and citations.{focusClause}",
            StudyMaterialKind.ImportantDefinitions => $"Compile an alphabetical list of Important Definitions extracted faithfully from the sources with exact citations.{focusClause}",
            StudyMaterialKind.ImportantQuestions => $"Generate high-yield Important Exam Questions grouped by difficulty along with concise marking pointers from the sources.{focusClause}",
            StudyMaterialKind.ShortAnswerQuestions => $"Generate 6–8 Short-Answer Questions (2–3 sentence model answers) strictly grounded in the sources.{focusClause}",
            StudyMaterialKind.LongAnswerQuestions => $"Generate 4–5 Long-Answer analytical questions with structured multi-point model answers from the sources.{focusClause}",
            StudyMaterialKind.EssayQuestions => $"Design 3–4 Essay Prompts requiring synthesis across source passages, plus thesis outlines for each.{focusClause}",
            StudyMaterialKind.RevisionSheet => $"Build a compact one-page Revision Cheat Sheet with bullet formulas, mnemonics, and must-remember facts.{focusClause}",
            StudyMaterialKind.ConceptExplanation => $"Provide a progressive, step-by-step Concept Explanation with concrete examples directly grounded in the sources.{focusClause}",
            StudyMaterialKind.Glossary => $"Build a formatted Glossary of technical terms and symbols appearing in the sources.{focusClause}",
            StudyMaterialKind.LearningObjectives => $"Define measurable Bloom's Taxonomy Learning Objectives backed by specific chapters/pages in the sources.{focusClause}",
            _ => $"Synthesize high-quality educational material grounded in the sources.{focusClause}"
        };
    }

    private static string BuildExtractiveStudyMaterial(string notebookTitle, StudyMaterialKind kind, List<StudySearchResultItem> chunks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {notebookTitle} — {FormatMaterialTitle(kind)}");
        sb.AppendLine("> *Compiled extractively from active notebook source passages (no AI model connected).*\n");

        var docGroups = chunks.GroupBy(c => c.DocumentTitle).ToList();
        sb.AppendLine("## Source Coverage");
        foreach (var g in docGroups)
        {
            sb.AppendLine($"- **{g.Key}** ({g.Count()} indexed passages across pages {g.Min(x => x.PageNumber)}–{g.Max(x => x.PageNumber)})");
        }
        sb.AppendLine();

        switch (kind)
        {
            case StudyMaterialKind.ImportantDefinitions:
            case StudyMaterialKind.Glossary:
                sb.AppendLine("## Extracted Terms & Passages");
                foreach (var kw in chunks.SelectMany(c => c.MatchedKeywords).Distinct(StringComparer.OrdinalIgnoreCase).Take(12))
                {
                    var match = chunks.First(c => c.MatchedKeywords.Contains(kw, StringComparer.OrdinalIgnoreCase));
                    var sent = ExtractCleanSentences(match.Content, 1).FirstOrDefault() ?? match.Snippet;
                    sb.AppendLine($"- **{Capitalize(kw)}**: {sent} *[{match.DocumentTitle}, p.{match.PageNumber}]*");
                }
                break;

            case StudyMaterialKind.ImportantQuestions:
            case StudyMaterialKind.ShortAnswerQuestions:
            case StudyMaterialKind.LongAnswerQuestions:
            case StudyMaterialKind.EssayQuestions:
                sb.AppendLine("## Source-Grounded Practice Prompts");
                int qNum = 1;
                foreach (var c in chunks.Take(6))
                {
                    var kw = Capitalize(c.MatchedKeywords.FirstOrDefault() ?? c.SectionTitle ?? "this mechanism");
                    var answer = ExtractCleanSentences(c.Content, 2).FirstOrDefault() ?? c.Snippet;
                    sb.AppendLine($"{qNum++}. **Question ({c.DocumentTitle}, p.{c.PageNumber}):** Explain '{kw}' and its supporting evidence in the text.");
                    sb.AppendLine($"   - *Source Evidence:* {answer}");
                }
                break;

            case StudyMaterialKind.LearningObjectives:
                sb.AppendLine("## Measurable Learning Objectives");
                foreach (var c in chunks.Take(6))
                {
                    var kw = Capitalize(c.MatchedKeywords.FirstOrDefault() ?? c.DocumentTitle);
                    sb.AppendLine($"- **Analyze & Explain {kw}** based on *{c.DocumentTitle}* (Page {c.PageNumber}).");
                }
                break;

            default:
                sb.AppendLine("## Key Passages & Takeaways");
                foreach (var c in chunks.Take(8))
                {
                    var heading = string.IsNullOrWhiteSpace(c.SectionTitle) ? $"{c.DocumentTitle} (Page {c.PageNumber})" : $"{c.SectionTitle} — {c.DocumentTitle} (p.{c.PageNumber})";
                    sb.AppendLine($"### {heading}");
                    foreach (var s in ExtractCleanSentences(c.Content, 3))
                    {
                        sb.AppendLine($"- {s}");
                    }
                    sb.AppendLine();
                }
                break;
        }

        return sb.ToString().Trim();
    }

    private static List<FaqItem> ParseFaqJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            var list = new List<FaqItem>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var q = el.TryGetProperty("question", out var qp) ? qp.GetString() : null;
                var a = el.TryGetProperty("answer", out var ap) ? ap.GetString() : null;
                var cit = el.TryGetProperty("citation", out var cp) ? cp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(q) && !string.IsNullOrWhiteSpace(a))
                {
                    list.Add(new FaqItem { Question = q.Trim(), Answer = a.Trim(), SourceCitation = cit });
                }
            }
            return list;
        }
        catch { return []; }
    }

    private static List<StudyFlashcard> ParseFlashcardsJson(string content, string deckId, FlashcardDifficulty difficulty)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            var list = new List<StudyFlashcard>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var front = el.TryGetProperty("front", out var f) ? f.GetString() : null;
                var back = el.TryGetProperty("back", out var b) ? b.GetString() : null;
                if (string.IsNullOrWhiteSpace(front) || string.IsNullOrWhiteSpace(back)) continue;
                list.Add(new StudyFlashcard
                {
                    Id = "card-" + Guid.NewGuid().ToString("N")[..12],
                    DeckId = deckId,
                    Front = front.Trim(),
                    Back = back.Trim(),
                    Hint = el.TryGetProperty("hint", out var h) ? h.GetString() : null,
                    Topic = el.TryGetProperty("topic", out var t) ? t.GetString() : null,
                    Difficulty = difficulty,
                    SourceDocumentTitle = el.TryGetProperty("docTitle", out var dt) ? dt.GetString() : "Notebook Source",
                    PageNumber = el.TryGetProperty("page", out var p) && p.TryGetInt32(out var pg) ? pg : 1,
                    EaseFactor = 2.5,
                    IntervalDays = 1,
                    Repetitions = 0,
                    NextReviewUtc = DateTime.UtcNow
                });
            }
            return list;
        }
        catch { return []; }
    }

    private static List<QuizQuestion> ParseQuizJson(string content, QuizQuestionType qType, FlashcardDifficulty diff, string defaultTopic)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (!match.Success) return [];
            using var doc = JsonDocument.Parse(match.Value);
            var list = new List<QuizQuestion>();
            int idx = 1;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var qt = el.TryGetProperty("questionText", out var qEl) ? qEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(qt)) continue;

                var opts = el.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Array
                    ? optEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];
                var kws = el.TryGetProperty("acceptedKeywords", out var kwEl) && kwEl.ValueKind == JsonValueKind.Array
                    ? kwEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];

                int correctIdx = el.TryGetProperty("correctOptionIndex", out var cEl) && cEl.TryGetInt32(out var ci) ? ci : 0;
                if (opts.Count > 0) correctIdx = Math.Clamp(correctIdx, 0, opts.Count - 1);

                list.Add(new QuizQuestion
                {
                    Id = $"q-{idx++}",
                    QuestionText = qt.Trim(),
                    QuestionType = qType,
                    Difficulty = diff,
                    Topic = el.TryGetProperty("topic", out var tp) ? tp.GetString() ?? defaultTopic : defaultTopic,
                    Options = opts,
                    CorrectOptionIndex = correctIdx,
                    AcceptedKeywords = kws,
                    Explanation = el.TryGetProperty("explanation", out var exp) ? exp.GetString() ?? "" : "",
                    DocumentTitle = el.TryGetProperty("docTitle", out var dt) ? dt.GetString() : null,
                    PageNumber = el.TryGetProperty("page", out var p) && p.TryGetInt32(out var pg) ? pg : 1,
                    SourceCitationText = el.TryGetProperty("citationText", out var ctEl) ? ctEl.GetString() : null
                });
            }
            return list;
        }
        catch { return []; }
    }

    private static List<string> ExtractCleanSentences(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var raw = Regex.Split(text.Replace("\r", " ").Replace("\n", " "), @"(?<=[\.\!\?])\s+")
            .Select(s => s.Trim())
            .Where(s => s.Length >= 20 && !s.StartsWith("#"))
            .Take(max)
            .ToList();
        return raw;
    }

    private static List<string> ExtractKeywordsFromText(string text)
        => Regex.Matches(text.ToLowerInvariant(), @"\b[a-z]{4,}\b").Select(m => m.Value).Distinct().Take(5).ToList();

    private static List<string> ExtractBulletItems(string md)
        => md.Split('\n').Where(l => l.TrimStart().StartsWith("- ")).Select(l => l.TrimStart().Substring(2).Trim()).ToList();

    private static List<string> ExtractNumberedItems(string md)
        => md.Split('\n').Where(l => Regex.IsMatch(l.TrimStart(), @"^\d+\.")).Select(l => l.Trim()).ToList();

    private static string Capitalize(string s)
        => string.IsNullOrWhiteSpace(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Truncate(string s, int max)
        => string.IsNullOrWhiteSpace(s) || s.Length <= max ? s : s[..(max - 3)] + "...";
}
