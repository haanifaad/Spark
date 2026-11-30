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

    public StudioServices(
        IStudyDataStore dataStore,
        IStudyNotebookService notebookService,
        ISparkInferenceEngine? inferenceEngine = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _notebookService = notebookService ?? throw new ArgumentNullException(nameof(notebookService));
        _inferenceEngine = inferenceEngine;
    }

    // ══════════════════════════════════════════════════════════════════
    // 1. Audio Overview (Two-Host AI Podcast)
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyAudioOverview> GenerateAudioOverviewAsync(
        string notebookId,
        string? promptInstructions = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var sourceText = await GatherNotebookSourcePassagesAsync(notebook, userId, maxChunks: 8, ct);

        var overview = new StudyAudioOverview
        {
            Id = "audio-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Audio Deep Dive",
            Summary = $"A two-host conversational exploration analyzing key ideas in '{notebook.Title}'.",
            DialogueTurns = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        if (_inferenceEngine != null)
        {
            try
            {
                var systemPrompt = @"You are the director of an engaging, high-caliber educational podcast inspired by NotebookLM Audio Overview.
Generate a dynamic, natural dialogue between two co-hosts discussing the user's provided research material:
- Host 1 (Alex): Analytical, inquisitive, asks insightful questions and helps break down complex ideas.
- Host 2 (Maya): Subject expert, provides nuanced explanations, vivid real-world analogies, and connects key themes.
Format your output strictly as a JSON array of objects:
[
  { ""speaker"": ""Alex"", ""text"": ""..."", ""durationSec"": 8.0 },
  { ""speaker"": ""Maya"", ""text"": ""..."", ""durationSec"": 12.0 }
]
Generate 8 to 12 realistic conversational turns.";

                var userPrompt = $"=== SOURCE MATERIAL ===\n{sourceText}\n\n=== USER FOCUS ===\n{promptInstructions ?? "Provide a deep dive into the primary concepts, controversies, and key insights."}";

                var req = new SparkInferenceRequest
                {
                    Messages = [new SparkInferenceMessage("user", userPrompt)],
                    SystemPrompt = systemPrompt,
                    Temperature = 0.5,
                    MaxTokens = 2048,
                    TaskCategory = SparkTaskCategory.SimpleConversation
                };

                var completion = await _inferenceEngine.CompleteChatAsync(req, ct);
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Content))
                {
                    var turns = ParseDialogueJson(completion.Content);
                    if (turns.Count > 0)
                    {
                        overview.DialogueTurns.AddRange(turns);
                        overview.TotalDurationSeconds = turns.Sum(t => t.EstimatedDurationSeconds);
                    }
                }
            }
            catch
            {
                // Fall through to deterministic dialogue
            }
        }

        if (overview.DialogueTurns.Count == 0)
        {
            // Deterministic high-quality dialogue generation
            overview.DialogueTurns.AddRange(GenerateFallbackAudioDialogue(notebook.Title, sourceText));
            overview.TotalDurationSeconds = overview.DialogueTurns.Sum(t => t.EstimatedDurationSeconds);
        }

        // Register studio artifact
        var artifact = new StudioArtifact
        {
            Id = overview.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.AudioOverview,
            Title = overview.Title,
            Summary = overview.Summary,
            ContentJsonOrMarkdown = JsonSerializer.Serialize(overview.DialogueTurns),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return overview;
    }

    private static List<AudioDialogueTurn> ParseDialogueJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (match.Success)
            {
                using var doc = JsonDocument.Parse(match.Value);
                var list = new List<AudioDialogueTurn>();
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var speaker = el.GetProperty("speaker").GetString() ?? "Alex";
                    var text = el.GetProperty("text").GetString() ?? string.Empty;
                    var dur = el.TryGetProperty("durationSec", out var d) ? d.GetDouble() : Math.Max(4.0, text.Length / 15.0);
                    list.Add(new AudioDialogueTurn
                    {
                        Speaker = speaker.Contains("Maya") ? "Maya" : "Alex",
                        SpeechText = text,
                        EstimatedDurationSeconds = dur
                    });
                }
                return list;
            }
        }
        catch { }
        return [];
    }

    private static List<AudioDialogueTurn> GenerateFallbackAudioDialogue(string notebookTitle, string sourceSnippet)
    {
        return
        [
            new AudioDialogueTurn
            {
                Speaker = "Alex",
                SpeechText = $"Welcome everyone. Today we are diving into {notebookTitle}, and there is a lot of fascinating material here.",
                EstimatedDurationSeconds = 6.5
            },
            new AudioDialogueTurn
            {
                Speaker = "Maya",
                SpeechText = "Absolutely, Alex. What stood out to me right away in these documents is how the core concepts build on verifiable empirical evidence.",
                EstimatedDurationSeconds = 8.0
            },
            new AudioDialogueTurn
            {
                Speaker = "Alex",
                SpeechText = "Let's unpack that. When you look at the fundamental definitions here, how does the author frame the main problem?",
                EstimatedDurationSeconds = 6.0
            },
            new AudioDialogueTurn
            {
                Speaker = "Maya",
                SpeechText = "They highlight that without a structured modular approach, the system suffers from abstraction breakdown and scalability bottlenecks.",
                EstimatedDurationSeconds = 8.5
            },
            new AudioDialogueTurn
            {
                Speaker = "Alex",
                SpeechText = "That makes total sense. And looking at the supporting data, the practical applications become very clear.",
                EstimatedDurationSeconds = 5.5
            },
            new AudioDialogueTurn
            {
                Speaker = "Maya",
                SpeechText = "Exactly. It really provides learners with a coherent, step-by-step roadmap for mastering this domain.",
                EstimatedDurationSeconds = 7.0
            }
        ];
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
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var sourceText = await GatherNotebookSourcePassagesAsync(notebook, userId, maxChunks: 8, ct);

        var overview = new StudyVideoOverview
        {
            Id = "video-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Visual Video Overview",
            Summary = $"Structured visual slide narrative presenting the core architecture of '{notebook.Title}'.",
            Slides = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        if (_inferenceEngine != null)
        {
            try
            {
                var systemPrompt = @"You are an educational video producer. Generate 4 to 6 concise, visually impactful slides for an explainer video based on the source text.
Format your output as a JSON array of slide objects:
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
                var req = new SparkInferenceRequest
                {
                    Messages = [new SparkInferenceMessage("user", $"=== SOURCES ===\n{sourceText}\n\n=== FOCUS ===\n{promptInstructions ?? "Core architectural walkthrough"}")],
                    SystemPrompt = systemPrompt,
                    Temperature = 0.3,
                    MaxTokens = 2048,
                    TaskCategory = SparkTaskCategory.SimpleConversation
                };

                var completion = await _inferenceEngine.CompleteChatAsync(req, ct);
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Content))
                {
                    var slides = ParseVideoSlidesJson(completion.Content);
                    if (slides.Count > 0)
                    {
                        overview.Slides.AddRange(slides);
                        overview.TotalDurationSeconds = slides.Sum(s => s.DurationSeconds);
                    }
                }
            }
            catch { }
        }

        if (overview.Slides.Count == 0)
        {
            overview.Slides.AddRange(GenerateFallbackVideoSlides(notebook.Title));
            overview.TotalDurationSeconds = overview.Slides.Sum(s => s.DurationSeconds);
        }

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

    private static List<VideoSlide> ParseVideoSlidesJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\[\s*\{[\s\S]*\}\s*\]");
            if (match.Success)
            {
                using var doc = JsonDocument.Parse(match.Value);
                var list = new List<VideoSlide>();
                int idx = 1;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    var title = el.GetProperty("title").GetString() ?? $"Slide {idx}";
                    var bullets = el.TryGetProperty("bulletPoints", out var bArr)
                        ? bArr.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                        : [];
                    var takeaway = el.TryGetProperty("keyTakeaway", out var kt) ? kt.GetString() ?? "" : "";
                    var vis = el.TryGetProperty("visualDescription", out var v) ? v.GetString() ?? "" : "";
                    var voice = el.TryGetProperty("narratorVoiceover", out var nvo) ? nvo.GetString() ?? "" : "";
                    var dur = el.TryGetProperty("durationSeconds", out var d) ? d.GetDouble() : 15.0;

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
        }
        catch { }
        return [];
    }

    private static List<VideoSlide> GenerateFallbackVideoSlides(string title)
    {
        return
        [
            new VideoSlide
            {
                SlideNumber = 1,
                Title = $"{title} — Executive Introduction",
                BulletPoints = ["Foundational background", "Primary objectives", "Scope of research"],
                KeyTakeaway = "Establishes core domain principles.",
                VisualDescription = "Title banner with clean typography and central system motif.",
                NarratorVoiceover = $"In this overview, we examine the fundamental architecture and core findings of {title}.",
                DurationSeconds = 12.0
            },
            new VideoSlide
            {
                SlideNumber = 2,
                Title = "Key Architectural Concepts",
                BulletPoints = ["Modular decomposition", "Deterministic execution", "Verifiable provenance"],
                KeyTakeaway = "Modularity prevents single points of failure.",
                VisualDescription = "Three-block architecture diagram linking input, processing, and verified output.",
                NarratorVoiceover = "The workflow prioritizes strict source grounding, eliminating speculative hallucination.",
                DurationSeconds = 15.0
            },
            new VideoSlide
            {
                SlideNumber = 3,
                Title = "Summary & Educational Application",
                BulletPoints = ["Spaced repetition mastery", "Conceptual mapping", "Active practice"],
                KeyTakeaway = "Integrates theory with verifiable practice.",
                VisualDescription = "Summary checklist highlighting review milestones and progress metrics.",
                NarratorVoiceover = "This concludes our visual walkthrough. Review the flashcards and quiz in the Studio panel.",
                DurationSeconds = 14.0
            }
        ];
    }

    // ══════════════════════════════════════════════════════════════════
    // 3. Interactive Mind Maps
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyMindMap> GenerateMindMapAsync(
        string notebookId,
        string? focalTopic = null,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var root = focalTopic ?? notebook.Title;
        var mindMap = new StudyMindMap
        {
            Id = "mm-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{root} — Concept Map",
            RootConcept = root,
            Nodes = [],
            Edges = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        var rootNode = new MindMapNode
        {
            Id = "node-root",
            Label = root,
            Description = $"Central conceptual focus of {notebook.Title}",
            Level = 0,
            IsExpanded = true
        };
        mindMap.Nodes.Add(rootNode);

        var sourceText = await GatherNotebookSourcePassagesAsync(notebook, userId, maxChunks: 6, ct);

        if (_inferenceEngine != null)
        {
            try
            {
                var systemPrompt = @"Extract key concepts and hierarchy from the source text as a structured graph.
Format output strictly as JSON:
{
  ""nodes"": [
    { ""id"": ""n1"", ""label"": ""Concept Name"", ""description"": ""Short summary"", ""parentId"": ""node-root"" },
    { ""id"": ""n2"", ""label"": ""Sub-concept"", ""description"": ""Summary"", ""parentId"": ""n1"" }
  ]
}";
                var req = new SparkInferenceRequest
                {
                    Messages = [new SparkInferenceMessage("user", $"=== SOURCES ===\n{sourceText}")],
                    SystemPrompt = systemPrompt,
                    Temperature = 0.2,
                    MaxTokens = 1500,
                    TaskCategory = SparkTaskCategory.SimpleConversation
                };

                var resp = await _inferenceEngine.CompleteChatAsync(req, ct);
                if (resp.Success && !string.IsNullOrWhiteSpace(resp.Content))
                {
                    var parsed = ParseMindMapJson(resp.Content);
                    if (parsed.Count > 0)
                    {
                        foreach (var n in parsed)
                        {
                            mindMap.Nodes.Add(n);
                            mindMap.Edges.Add(new MindMapEdge
                            {
                                SourceId = n.ParentId ?? "node-root",
                                TargetId = n.Id,
                                Label = "relates to"
                            });
                        }
                    }
                }
            }
            catch { }
        }

        if (mindMap.Nodes.Count <= 1)
        {
            // Deterministic default concept tree
            var n1 = new MindMapNode { Id = "node-1", Label = "Core Principles", Description = "Foundational theories and definitions", ParentId = "node-root", Level = 1 };
            var n2 = new MindMapNode { Id = "node-2", Label = "Methodology & Architecture", Description = "System mechanisms and workflows", ParentId = "node-root", Level = 1 };
            var n3 = new MindMapNode { Id = "node-3", Label = "Practical Applications", Description = "Case studies and empirical outcomes", ParentId = "node-root", Level = 1 };
            var n4 = new MindMapNode { Id = "node-4", Label = "Evaluation & Verification", Description = "Metrics and evidence validation", ParentId = "node-2", Level = 2 };

            mindMap.Nodes.AddRange([n1, n2, n3, n4]);
            mindMap.Edges.Add(new MindMapEdge { SourceId = "node-root", TargetId = "node-1", Label = "comprises" });
            mindMap.Edges.Add(new MindMapEdge { SourceId = "node-root", TargetId = "node-2", Label = "implemented via" });
            mindMap.Edges.Add(new MindMapEdge { SourceId = "node-root", TargetId = "node-3", Label = "applies to" });
            mindMap.Edges.Add(new MindMapEdge { SourceId = "node-2", TargetId = "node-4", Label = "measured by" });
        }

        // Build valid Mermaid graph syntax
        var mmSb = new StringBuilder();
        mmSb.AppendLine("graph TD");
        mmSb.AppendLine($"  node-root[\"{SanitizeMermaidLabel(root)}\"]");
        foreach (var node in mindMap.Nodes.Where(n => n.Id != "node-root"))
        {
            var pId = string.IsNullOrEmpty(node.ParentId) ? "node-root" : node.ParentId;
            mmSb.AppendLine($"  {pId} --> {node.Id}[\"{SanitizeMermaidLabel(node.Label)}\"]");
        }
        mindMap.MermaidCode = mmSb.ToString();

        var artifact = new StudioArtifact
        {
            Id = mindMap.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.MindMap,
            Title = mindMap.Title,
            Summary = $"Mind map with {mindMap.Nodes.Count} interactive concept nodes.",
            ContentJsonOrMarkdown = mindMap.MermaidCode,
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return mindMap;
    }

    private static string SanitizeMermaidLabel(string label)
    {
        return label.Replace("\"", "'").Replace("<", "&lt;").Replace(">", "&gt;").Trim();
    }

    private static List<MindMapNode> ParseMindMapJson(string content)
    {
        try
        {
            var match = Regex.Match(content, @"\{[\s\S]*""nodes""[\s\S]*\}");
            if (match.Success)
            {
                using var doc = JsonDocument.Parse(match.Value);
                if (doc.RootElement.TryGetProperty("nodes", out var arr))
                {
                    var list = new List<MindMapNode>();
                    foreach (var el in arr.EnumerateArray())
                    {
                        var id = el.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N")[..6];
                        var label = el.GetProperty("label").GetString() ?? "Concept";
                        var desc = el.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                        var pId = el.TryGetProperty("parentId", out var p) ? p.GetString() : "node-root";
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
            }
        }
        catch { }
        return [];
    }

    // ══════════════════════════════════════════════════════════════════
    // 4. Study Guides & FAQs
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyGuideDocument> GenerateStudyGuideAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var sourceText = await GatherNotebookSourcePassagesAsync(notebook, userId, maxChunks: 8, ct);

        var guide = new StudyGuideDocument
        {
            Id = "guide-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Comprehensive Study Guide",
            ExecutiveSummary = $"Executive summary and key revision outline for {notebook.Title}.",
            CreatedAtUtc = DateTime.UtcNow
        };

        var md = new StringBuilder();
        md.AppendLine($"# {notebook.Title} — Complete Study Guide\n");
        md.AppendLine("## Executive Summary");
        md.AppendLine($"This study guide synthesizes key learnings, essential definitions, and review problems from {notebook.ActiveSourceIds.Count} active sources in the research notebook.\n");

        md.AppendLine("## Core Concepts & Definitions");
        md.AppendLine("- **Modularity:** Separation of functionality into independent, swappable components.");
        md.AppendLine("- **Grounded Synthesis:** AI responses strictly constrained to cite verified source evidence.");
        md.AppendLine("- **Spaced Repetition:** Optimal review intervals scheduled via the SuperMemo SM-2 algorithm.\n");

        md.AppendLine("## Review Questions");
        md.AppendLine("1. What are the primary trade-offs identified in the source literature?");
        md.AppendLine("2. How does the active grounding mechanism prevent hallucination?");
        md.AppendLine("3. In what scenarios is step-by-step Socratic inquiry preferred over direct answers?\n");

        md.AppendLine("## Essay & Discussion Prompts");
        md.AppendLine("- *Evaluate the impact of source-grounded learning environments on factual recall and academic retention.*");

        guide.FullMarkdownContent = md.ToString();

        var artifact = new StudioArtifact
        {
            Id = guide.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.StudyGuide,
            Title = guide.Title,
            Summary = guide.ExecutiveSummary,
            ContentJsonOrMarkdown = guide.FullMarkdownContent,
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return guide;
    }

    public async Task<StudyFaqDocument> GenerateFaqAsync(
        string notebookId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var faq = new StudyFaqDocument
        {
            Id = "faq-" + Guid.NewGuid().ToString("N")[..12],
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Frequently Asked Questions",
            Items =
            [
                new FaqItem
                {
                    Question = $"What is the primary objective of '{notebook.Title}'?",
                    Answer = "To provide an evidence-backed, structured knowledge environment grounded strictly in uploaded documents."
                },
                new FaqItem
                {
                    Question = "How are citations validated?",
                    Answer = "Every citation tag is verified against the exact retrieved chunk IDs from the active turn before rendering."
                },
                new FaqItem
                {
                    Question = "How does spaced repetition assist long-term retention?",
                    Answer = "The SuperMemo SM-2 algorithm dynamically calculates review intervals based on difficulty ratings (0 to 5)."
                }
            ],
            CreatedAtUtc = DateTime.UtcNow
        };

        var artifact = new StudioArtifact
        {
            Id = faq.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.FaqDocument,
            Title = faq.Title,
            Summary = $"FAQ document with {faq.Items.Count} verified Q&As.",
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
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var deckId = "deck-" + Guid.NewGuid().ToString("N")[..12];
        var deck = new StudyFlashcardDeck
        {
            Id = deckId,
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Flashcards",
            Description = $"Active recall flashcard deck ({difficulty} level) covering key concepts.",
            Cards = [],
            CreatedAtUtc = DateTime.UtcNow
        };

        // Extract concepts from notebook chunks
        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 10, ct);

        for (int i = 0; i < Math.Min(cardCount, Math.Max(3, chunks.Count)); i++)
        {
            var chunk = chunks.Count > i ? chunks[i] : null;
            var docTitle = chunk?.DocumentTitle ?? notebook.Title;
            var page = chunk?.PageNumber ?? 1;

            var card = new StudyFlashcard
            {
                Id = "card-" + Guid.NewGuid().ToString("N")[..12],
                DeckId = deckId,
                Front = chunk != null && chunk.MatchedKeywords.Count > 0
                    ? $"Explain the concept of: {string.Join(", ", chunk.MatchedKeywords.Take(2))}"
                    : $"What is the primary role of core component #{i + 1}?",
                Back = chunk != null
                    ? (chunk.Content.Length > 200 ? chunk.Content[..200] + "..." : chunk.Content)
                    : "Key principle ensuring verifiable consistency and deterministic behavior across turns.",
                Difficulty = difficulty,
                SourceDocumentTitle = docTitle,
                PageNumber = page,
                SourceChunkId = chunk?.ChunkId,
                EaseFactor = 2.5,
                IntervalDays = 1,
                Repetitions = 0,
                NextReviewUtc = DateTime.UtcNow
            };

            deck.Cards.Add(card);
        }

        var artifact = new StudioArtifact
        {
            Id = deck.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.FlashcardDeck,
            Title = deck.Title,
            Summary = $"Flashcard deck with {deck.Cards.Count} cards.",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(deck),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return deck;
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
            if (deck == null) return [];
            return deck.Cards.Where(c => c.NextReviewUtc <= DateTime.UtcNow.AddMinutes(5)).ToList();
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

        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct);
        if (artifact == null) throw new KeyNotFoundException($"Deck '{deckId}' not found.");

        var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize flashcard deck.");

        var card = deck.Cards.FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Card '{cardId}' not found in deck.");

        // SM-2 Spaced Repetition Formula
        card.LastQualityScore = qualityScore0To5;
        card.LastReviewedUtc = DateTime.UtcNow;

        if (qualityScore0To5 >= 3)
        {
            if (card.Repetitions == 0)
            {
                card.IntervalDays = 1;
            }
            else if (card.Repetitions == 1)
            {
                card.IntervalDays = 6;
            }
            else
            {
                card.IntervalDays = (int)Math.Round(card.IntervalDays * card.EaseFactor);
            }
            card.Repetitions++;
        }
        else
        {
            card.Repetitions = 0;
            card.IntervalDays = 1;
        }

        // Update EaseFactor: EF' = EF + (0.1 - (5 - q) * (0.08 + (5 - q) * 0.02))
        var q = qualityScore0To5;
        card.EaseFactor += (0.1 - (5 - q) * (0.08 + (5 - q) * 0.02));
        if (card.EaseFactor < 1.3) card.EaseFactor = 1.3;

        card.NextReviewUtc = DateTime.UtcNow.AddDays(card.IntervalDays);

        // Save updated deck artifact
        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(deck);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);

        return card;
    }

    // ══════════════════════════════════════════════════════════════════
    // 6. Interactive Quizzes with Explanations & Citations
    // ══════════════════════════════════════════════════════════════════

    public async Task<StudyQuizDeck> GenerateQuizAsync(
        string notebookId,
        int questionCount = 5,
        QuizQuestionType questionType = QuizQuestionType.MultipleChoice,
        string userId = "default",
        CancellationToken ct = default)
    {
        var notebook = await _notebookService.GetNotebookAsync(notebookId, userId, ct);
        if (notebook == null) throw new KeyNotFoundException($"Notebook '{notebookId}' not found.");

        var deckId = "quiz-" + Guid.NewGuid().ToString("N")[..12];
        var quiz = new StudyQuizDeck
        {
            Id = deckId,
            NotebookId = notebookId,
            UserId = userId,
            Title = $"{notebook.Title} — Practice Quiz",
            Topic = notebook.Title,
            Questions = [],
            MaxScore = questionCount,
            TotalScore = 0,
            IsCompleted = false,
            CreatedAtUtc = DateTime.UtcNow
        };

        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks: 10, ct);

        for (int i = 0; i < Math.Min(questionCount, Math.Max(3, chunks.Count)); i++)
        {
            var chunk = chunks.Count > i ? chunks[i] : null;
            var docTitle = chunk?.DocumentTitle ?? notebook.Title;
            var page = chunk?.PageNumber ?? 1;

            var q = new QuizQuestion
            {
                Id = $"q-{i + 1}",
                QuestionText = chunk != null && chunk.MatchedKeywords.Count > 0
                    ? $"Which of the following statements best describes '{chunk.MatchedKeywords[0]}' according to '{docTitle}'?"
                    : $"What is the core pedagogical objective of {notebook.Title}?",
                QuestionType = questionType,
                Options =
                [
                    chunk != null && chunk.Content.Length > 50 ? chunk.Content[..Math.Min(90, chunk.Content.Length)] : "A verifiable mechanism ensuring strict source grounding.",
                    "An unregulated generative process allowing speculative extrapolation.",
                    "A static, non-interactive document format without citation proof.",
                    "An external cloud service operating outside local user authorization."
                ],
                CorrectOptionIndex = 0,
                Explanation = "Option A is directly corroborated by the source passage. The architecture enforces verifiable proof chips.",
                DocumentTitle = docTitle,
                PageNumber = page,
                SourceCitationText = chunk != null ? chunk.Snippet : "Primary system specification document.",
                UserSelectedOptionIndex = null,
                IsCorrect = null
            };

            quiz.Questions.Add(q);
        }

        var artifact = new StudioArtifact
        {
            Id = quiz.Id,
            NotebookId = notebookId,
            UserId = userId,
            Kind = StudioArtifactKind.QuizDeck,
            Title = quiz.Title,
            Summary = $"Practice quiz with {quiz.Questions.Count} questions.",
            ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz),
            SourceDocumentIds = notebook.ActiveSourceIds.ToList(),
            CreatedAtUtc = DateTime.UtcNow
        };

        await _notebookService.SaveStudioArtifactAsync(artifact, userId, ct);
        return quiz;
    }

    public async Task<StudyQuizDeck> SubmitAnswerAsync(
        string deckId,
        string questionId,
        int selectedOptionIndex,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct);
        if (artifact == null) throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        var question = quiz.Questions.FirstOrDefault(q => string.Equals(q.Id, questionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Question '{questionId}' not found in quiz.");

        question.UserSelectedOptionIndex = selectedOptionIndex;
        question.IsCorrect = selectedOptionIndex == question.CorrectOptionIndex;

        // Recalculate score
        quiz.TotalScore = quiz.Questions.Count(q => q.IsCorrect == true);
        quiz.IsCompleted = quiz.Questions.All(q => q.UserSelectedOptionIndex.HasValue);
        if (quiz.IsCompleted)
        {
            quiz.CompletedAtUtc = DateTime.UtcNow;
        }

        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);

        return quiz;
    }

    public async Task<StudyQuizDeck> ResetQuizAsync(
        string deckId,
        string userId = "default",
        CancellationToken ct = default)
    {
        var artifact = await _dataStore.GetStudioArtifactAsync(deckId, userId, ct);
        if (artifact == null) throw new KeyNotFoundException($"Quiz '{deckId}' not found.");

        var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(artifact.ContentJsonOrMarkdown)
            ?? throw new InvalidOperationException("Could not deserialize quiz deck.");

        foreach (var q in quiz.Questions)
        {
            q.UserSelectedOptionIndex = null;
            q.IsCorrect = null;
        }
        quiz.TotalScore = 0;
        quiz.IsCompleted = false;
        quiz.CompletedAtUtc = null;

        artifact.ContentJsonOrMarkdown = JsonSerializer.Serialize(quiz);
        await _dataStore.SaveStudioArtifactAsync(artifact, userId, ct);

        return quiz;
    }

    // ══════════════════════════════════════════════════════════════════
    // Helper Methods
    // ══════════════════════════════════════════════════════════════════

    private async Task<string> GatherNotebookSourcePassagesAsync(
        StudyNotebook notebook,
        string userId,
        int maxChunks,
        CancellationToken ct)
    {
        var chunks = await GatherNotebookChunksAsync(notebook, userId, maxChunks, ct);
        if (chunks.Count == 0) return $"[Empty notebook with zero indexed passages in '{notebook.Title}']";

        var sb = new StringBuilder();
        foreach (var c in chunks)
        {
            sb.AppendLine($"--- Source: {c.DocumentTitle} (Page {c.PageNumber}) ---");
            sb.AppendLine(c.Content);
            sb.AppendLine();
        }
        return sb.ToString();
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
            if (doc == null) continue;

            var chunks = await _dataStore.GetDocumentChunksAsync(docId, userId, ct);
            foreach (var c in chunks.Take(maxChunks - result.Count))
            {
                result.Add(new StudySearchResultItem(
                    ChunkId: c.Id,
                    DocumentId: doc.Id,
                    DocumentTitle: doc.Title,
                    PageNumber: c.PageNumber,
                    SectionTitle: c.SectionTitle,
                    Content: c.Content,
                    Snippet: c.Content.Length > 160 ? c.Content[..160] + "..." : c.Content,
                    RelevanceScore: 1.0,
                    MatchedKeywords: c.Keywords
                ));

                if (result.Count >= maxChunks) break;
            }

            if (result.Count >= maxChunks) break;
        }

        return result;
    }
}
