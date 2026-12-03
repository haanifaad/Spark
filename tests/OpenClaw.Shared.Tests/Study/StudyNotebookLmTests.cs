using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Application;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Infrastructure;
using OpenClaw.Shared.Study.Knowledge;
using Xunit;

namespace OpenClaw.Shared.Tests.Study;

public sealed class StudyNotebookLmTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StudyDataStore _dataStore;
    private readonly StudyNotebookService _notebookService;
    private readonly StudyDocumentIngestionService _ingestionService;
    private readonly StudySearchService _searchService;
    private readonly StudyGroundedAnswerSynthesizer _synthesizer;
    private readonly StudioServices _studioServices;
    private readonly SparkLearningService _learningService;

    public StudyNotebookLmTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "spark_notebooklm_test_" + Guid.NewGuid().ToString("N"));
        _dataStore = new StudyDataStore(_tempDir);
        _notebookService = new StudyNotebookService(_dataStore);
        _searchService = new StudySearchService(_dataStore);
        _ingestionService = new StudyDocumentIngestionService(_dataStore);
        _synthesizer = new StudyGroundedAnswerSynthesizer(_searchService, null, _dataStore);
        _studioServices = new StudioServices(_dataStore, _notebookService, null);
        _learningService = new SparkLearningService(_dataStore, null);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task Notebook_Lifecycle_CreateRenameDeleteAndPersist()
    {
        var nb = await _notebookService.CreateNotebookAsync("Astrophysics Notes", "Study of stellar evolution", null, "astro_user");
        Assert.NotNull(nb);
        Assert.Equal("Astrophysics Notes", nb.Title);
        Assert.Equal("astro_user", nb.UserId);

        var list = await _notebookService.ListNotebooksAsync("astro_user");
        Assert.Single(list);
        Assert.Equal(nb.Id, list[0].Id);

        nb.Title = "Stellar Astrophysics";
        var renamed = await _notebookService.UpdateNotebookAsync(nb, "astro_user");
        Assert.Equal("Stellar Astrophysics", renamed.Title);

        var fetched = await _notebookService.GetNotebookAsync(nb.Id, "astro_user");
        Assert.NotNull(fetched);
        Assert.Equal("Stellar Astrophysics", fetched.Title);

        // Test persistence reload from fresh data store instance
        var freshDataStore = new StudyDataStore(_tempDir);
        var freshNotebookService = new StudyNotebookService(freshDataStore);
        var reloaded = await freshNotebookService.GetNotebookAsync(nb.Id, "astro_user");
        Assert.NotNull(reloaded);
        Assert.Equal("Stellar Astrophysics", reloaded.Title);

        var deleted = await _notebookService.DeleteNotebookAsync(nb.Id, "astro_user");
        Assert.True(deleted);

        var emptyList = await _notebookService.ListNotebooksAsync("astro_user");
        Assert.Empty(emptyList);
    }

    [Fact]
    public async Task Notebook_Sources_AddRemoveToggleScope()
    {
        var nb = await _notebookService.CreateNotebookAsync("Quantum Lab", "Quantum mechanics resources", null, "phys_user");

        // Ingest source documents
        var doc1 = await _ingestionService.IngestPastedTextAsync(
            "Schrodinger Principles",
            "The wave function psi evolves according to the time-dependent Schrodinger equation.",
            "phys_user");

        var doc2 = await _ingestionService.IngestPastedTextAsync(
            "Heisenberg Uncertainty",
            "The uncertainty principle delta_x * delta_p >= hbar/2 limits simultaneous precision.",
            "phys_user");

        // Add sources to notebook
        var updated1 = await _notebookService.AddSourceAsync(nb.Id, doc1.Id, "phys_user");
        var updated2 = await _notebookService.AddSourceAsync(nb.Id, doc2.Id, "phys_user");

        Assert.Equal(2, updated2.SourceDocumentIds.Count);
        Assert.Equal(2, updated2.ActiveSourceIds.Count);

        // Toggle active scope (uncheck doc2)
        var scoped = await _notebookService.SetActiveSourcesAsync(nb.Id, [doc1.Id], "phys_user");
        Assert.Contains(doc1.Id, scoped.ActiveSourceIds);
        Assert.DoesNotContain(doc2.Id, scoped.ActiveSourceIds);

        // Remove source
        var removed = await _notebookService.RemoveSourceAsync(nb.Id, doc1.Id, "phys_user");
        Assert.Single(removed.SourceDocumentIds);
        Assert.Equal(doc2.Id, removed.SourceDocumentIds[0]);
    }

    [Fact]
    public async Task Notebook_Notes_CreateUpdatePinDelete()
    {
        var nb = await _notebookService.CreateNotebookAsync("Organic Chemistry", "Reaction mechanisms", null, "chem_user");

        var note = await _notebookService.CreateNoteAsync(nb.Id, "SN1 vs SN2 Mechanisms", "SN1 involves a carbocation intermediate, while SN2 is concerted.", null, "chem_user");
        Assert.NotNull(note);
        Assert.Equal("SN1 vs SN2 Mechanisms", note.Title);

        var notes = await _notebookService.ListNotesAsync(nb.Id, "chem_user");
        Assert.Single(notes);
        Assert.Equal(note.Id, notes[0].Id);

        var deleted = await _notebookService.DeleteNoteAsync(note.Id, "chem_user");
        Assert.True(deleted);

        var emptyNotes = await _notebookService.ListNotesAsync(nb.Id, "chem_user");
        Assert.Empty(emptyNotes);
    }

    [Fact]
    public async Task DocumentIngestion_FlatePdf_ExtractsTextAndGeneratesEmbeddings()
    {
        // Build a mock PDF binary with compressed /FlateDecode stream
        var pdfPath = Path.Combine(_tempDir, "sample_compressed.pdf");
        var rawTextStream = "BT /F1 12 Tf 72 712 Td (Neural Networks and Deep Learning Architecture) Tj ET";
        var rawBytes = Encoding.Latin1.GetBytes(rawTextStream);

        using var compressedMs = new MemoryStream();
        using (var deflate = new DeflateStream(compressedMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(rawBytes, 0, rawBytes.Length);
        }
        var compressedBytes = compressedMs.ToArray();

        var pdfHeader = Encoding.Latin1.GetBytes("%PDF-1.4\n1 0 obj\n<< /Length " + compressedBytes.Length + " /Filter /FlateDecode >>\nstream\n");
        var pdfFooter = Encoding.Latin1.GetBytes("\nendstream\nendobj\ntrailer\n<< /Root 1 0 R >>\n%%EOF");

        using (var fs = File.Create(pdfPath))
        {
            fs.Write(pdfHeader);
            fs.Write(compressedBytes);
            fs.Write(pdfFooter);
        }

        var doc = await _ingestionService.IngestFileAsync(pdfPath, userId: "ai_researcher");
        Assert.NotNull(doc);
        Assert.Equal(".pdf", doc.Format);
        Assert.Equal(DocumentProcessingStatus.Indexed, doc.Status);

        var chunks = await _dataStore.GetDocumentChunksAsync(doc.Id, "ai_researcher");
        Assert.NotEmpty(chunks);
        Assert.Contains("Neural Networks", chunks[0].Content);
        Assert.NotNull(chunks[0].Embedding);
        Assert.Equal(64, chunks[0].Embedding!.Length);
    }

    [Fact]
    public async Task GroundedAI_StrictGrounding_IncludesVerifiedCitations()
    {
        var doc = await _ingestionService.IngestPastedTextAsync(
            "Thermodynamics Laws",
            "The first law of thermodynamics states that energy cannot be created or destroyed, only transformed from one form into another.",
            "thermo_user");

        var answer = await _synthesizer.GenerateNotebookGroundedAnswerAsync(
            query: "What does the first law of thermodynamics state?",
            userId: "thermo_user",
            mode: TeachingMode.Standard,
            language: LearningLanguage.English,
            activeSourceIds: [doc.Id]);

        Assert.NotNull(answer);
        Assert.True(answer.IsGroundedInSources);
        Assert.NotEmpty(answer.CitedSources);
        Assert.Contains("energy cannot be created or destroyed", answer.Answer);
        Assert.Contains(doc.Title, answer.Answer);
    }

    [Fact]
    public async Task GroundedAI_RefusesUngroundedQuestions()
    {
        var doc = await _ingestionService.IngestPastedTextAsync(
            "Botany Notes",
            "Photosynthesis converts sunlight, water, and carbon dioxide into glucose and oxygen.",
            "botany_user");

        var answer = await _synthesizer.GenerateNotebookGroundedAnswerAsync(
            query: "What is the capital of France and what is its GDP?",
            userId: "botany_user",
            mode: TeachingMode.Standard,
            language: LearningLanguage.English,
            activeSourceIds: [doc.Id],
            strictGroundedOnly: true);

        Assert.NotNull(answer);
        Assert.False(answer.IsGroundedInSources);
        Assert.Contains("found in your selected sources", answer.Answer);
    }

    [Fact]
    public async Task Studio_SpacedRepetition_SuperMemo2AlgorithmUpdatesCards()
    {
        var nb = await _notebookService.CreateNotebookAsync("French Vocabulary", "Vocab flashcards", null, "lang_user");

        var deck = await _studioServices.GenerateFlashcardDeckAsync(nb.Id, cardCount: 3, FlashcardDifficulty.Medium, "lang_user");
        Assert.NotNull(deck);
        Assert.NotEmpty(deck.Cards);

        var card = deck.Cards[0];
        Assert.Equal(0, card.Repetitions);
        Assert.Equal(2.5, card.EaseFactor);

        // Grade 5 (Perfect response)
        var reviewed1 = await _studioServices.RecordCardReviewAsync(deck.Id, card.Id, qualityScore0To5: 5, "lang_user");
        Assert.NotNull(reviewed1);
        Assert.Equal(1, reviewed1.Repetitions);
        Assert.Equal(1, reviewed1.IntervalDays);
        Assert.True(reviewed1.EaseFactor >= 2.5);

        // Grade 4 (Correct response after hesitation)
        var reviewed2 = await _studioServices.RecordCardReviewAsync(deck.Id, card.Id, qualityScore0To5: 4, "lang_user");
        Assert.NotNull(reviewed2);
        Assert.Equal(2, reviewed2.Repetitions);
        Assert.Equal(6, reviewed2.IntervalDays);

        // Grade 1 (Incorrect blackout response resets repetition)
        var reviewed3 = await _studioServices.RecordCardReviewAsync(deck.Id, card.Id, qualityScore0To5: 1, "lang_user");
        Assert.NotNull(reviewed3);
        Assert.Equal(0, reviewed3.Repetitions);
        Assert.Equal(1, reviewed3.IntervalDays);
    }

    [Fact]
    public async Task Studio_InteractiveQuiz_ScoresAndTracksRetries()
    {
        var nb = await _notebookService.CreateNotebookAsync("Cell Biology", "Cell division notes", null, "bio_user");

        var quiz = await _studioServices.GenerateQuizAsync(nb.Id, questionCount: 2, QuizQuestionType.MultipleChoice, "bio_user");
        Assert.NotNull(quiz);
        Assert.Equal(2, quiz.Questions.Count);

        var q1 = quiz.Questions[0];
        var q2 = quiz.Questions[1];

        // Submit answer for Q1 with correct option
        var deck1 = await _studioServices.SubmitAnswerAsync(quiz.Id, q1.Id, q1.CorrectOptionIndex, "bio_user");
        Assert.NotNull(deck1);
        var answeredQ1 = deck1.Questions.First(q => q.Id == q1.Id);
        Assert.True(answeredQ1.IsCorrect);

        // Submit answer for Q2 with incorrect option
        int wrongOption = (q2.CorrectOptionIndex + 1) % q2.Options.Count;
        var deck2 = await _studioServices.SubmitAnswerAsync(quiz.Id, q2.Id, wrongOption, "bio_user");
        Assert.NotNull(deck2);
        var answeredQ2 = deck2.Questions.First(q => q.Id == q2.Id);
        Assert.False(answeredQ2.IsCorrect);

        // Verify score: 1 out of 2
        Assert.Equal(1, deck2.TotalScore);
        Assert.Equal(2, deck2.MaxScore);

        // Reset/Retry the quiz
        var retriedQuiz = await _studioServices.ResetQuizAsync(quiz.Id, "bio_user");
        Assert.NotNull(retriedQuiz);
        Assert.Equal(0, retriedQuiz.TotalScore);
        Assert.True(retriedQuiz.Questions.All(q => q.UserSelectedOptionIndex == null));
    }

    [Fact]
    public async Task Studio_MindMap_GeneratesMermaidDiagram()
    {
        var nb = await _notebookService.CreateNotebookAsync("Data Structures", "Trees and graphs", null, "cs_user");

        var mindMap = await _studioServices.GenerateMindMapAsync(nb.Id, null, "cs_user");
        Assert.NotNull(mindMap);
        Assert.NotEmpty(mindMap.Nodes);
        Assert.Contains("graph TD", mindMap.MermaidCode);
        Assert.Contains("node-root", mindMap.MermaidCode);
    }

    [Fact]
    public async Task Studio_AudioOverview_GeneratesTwoHostScript()
    {
        var nb = await _notebookService.CreateNotebookAsync("History of Spaceflight", "Apollo program", null, "space_user");

        var overview = await _studioServices.GenerateAudioOverviewAsync(nb.Id, null, "space_user");
        Assert.NotNull(overview);
        Assert.NotEmpty(overview.DialogueTurns);
        Assert.Contains(overview.DialogueTurns, s => s.Speaker.Contains("Alex"));
        Assert.Contains(overview.DialogueTurns, s => s.Speaker.Contains("Maya"));
    }

    [Fact]
    public async Task Studio_VideoOverview_GeneratesNarratedSlides()
    {
        var nb = await _notebookService.CreateNotebookAsync("Genetics 101", "DNA transcription", null, "gen_user");

        var video = await _studioServices.GenerateVideoOverviewAsync(nb.Id, null, "gen_user");
        Assert.NotNull(video);
        Assert.NotEmpty(video.Slides);
        Assert.True(video.TotalDurationSeconds > 0);
        Assert.NotNull(video.Slides[0].NarratorVoiceover);
    }

    [Fact]
    public async Task SparkLearning_NCERT_CurriculumRegistryAndQuestionGenerator()
    {
        var curriculum = _learningService.GetCurriculum(NcertGradeLevel.Class10, NcertSubject.Physics);
        Assert.NotEmpty(curriculum);
        Assert.Contains(curriculum, t => t.ChapterTitle.Contains("Light") || t.Topics.Any(topic => topic.Contains("Mirrors")));

        var questions = await _learningService.GenerateBoardQuestionsAsync(
            NcertGradeLevel.Class10,
            NcertSubject.Physics,
            "Light — Reflection and Refraction",
            count: 2);

        Assert.NotNull(questions);
        Assert.Equal(2, questions.Count);
        Assert.NotEmpty(questions[0].QuestionText);
        Assert.NotEmpty(questions[0].MarkingSchemeAndSolution);
    }

    [Fact]
    public async Task SparkLearning_MalayalamBilingual_ProvidesMalayalamWithEnglishTerms()
    {
        var explanation = await _learningService.ExplainConceptBilingualAsync(
            topic: "Photoelectric Effect",
            grade: NcertGradeLevel.Class12,
            mode: TeachingMode.Standard,
            language: LearningLanguage.Malayalam);

        Assert.NotNull(explanation);
        Assert.Contains("Photoelectric Effect", explanation);
        Assert.Contains("പ്രധാന ആശയം", explanation);
        Assert.Contains("വിശദീകരണം", explanation);
    }

    [Fact]
    public async Task Notebook_RenameDuplicateSearchChatHistoryAndExport_PersistCleanly()
    {
        var nb = await _notebookService.CreateNotebookAsync("Quantum Optics", "Photon interference notes", null, "opt_user");
        var doc = await _ingestionService.IngestPastedTextAsync(
            "Interference Notes",
            "Constructive interference occurs when path difference is an integer multiple of wavelength. Destructive interference occurs at half-integer multiples.",
            "opt_user");
        await _notebookService.AddSourceAsync(nb.Id, doc.Id, "opt_user");

        var renamed = await _notebookService.RenameNotebookAsync(nb.Id, "Wave & Quantum Optics", "Updated description", "opt_user");
        Assert.Equal("Wave & Quantum Optics", renamed.Title);
        Assert.Equal("Updated description", renamed.Description);

        var hits = await _notebookService.SearchNotebooksAsync("Quantum", "opt_user");
        Assert.Single(hits);
        Assert.Equal(nb.Id, hits[0].Id);

        await _notebookService.AddNotebookMessageAsync(new StudyNotebookMessage
        {
            Id = "msg-1",
            NotebookId = nb.Id,
            UserId = "opt_user",
            Sender = StudyMessageSender.User,
            Content = "What causes constructive interference?"
        }, "opt_user");

        var messages = await _notebookService.ListNotebookMessagesAsync(nb.Id, "opt_user");
        Assert.Single(messages);

        var copy = await _notebookService.DuplicateNotebookAsync(nb.Id, null, "opt_user");
        Assert.Contains("Copy", copy.Title);
        Assert.Contains(doc.Id, copy.SourceDocumentIds);

        var md = await _notebookService.ExportNotebookMarkdownAsync(nb.Id, "opt_user");
        Assert.Contains("Wave & Quantum Optics", md);
        Assert.Contains("What causes constructive interference?", md);

        Assert.True(await _notebookService.ClearNotebookMessagesAsync(nb.Id, "opt_user"));
        Assert.Empty(await _notebookService.ListNotebookMessagesAsync(nb.Id, "opt_user"));
    }

    [Fact]
    public async Task Ingestion_CsvAndUnextractableMedia_BehaveHonestly()
    {
        var csvPath = Path.Combine(_tempDir, "experiment.csv");
        await File.WriteAllTextAsync(csvPath, "Trial,Voltage,Current\n1,5.0,0.25\n2,10.0,0.50\n");

        var csvDoc = await _ingestionService.IngestFileAsync(csvPath, "lab_user");
        Assert.Equal(DocumentProcessingStatus.Indexed, csvDoc.Status);
        var csvPreview = await _ingestionService.GetSourcePreviewAsync(csvDoc.Id, "lab_user");
        Assert.Contains("Voltage", csvPreview);
        Assert.Contains("0.50", csvPreview);

        // 1x1 PNG without Vision model configured must honestly mark Failed instead of faking OCR text
        var pngPath = Path.Combine(_tempDir, "scan.png");
        byte[] minimalPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(pngPath, minimalPng);

        var imgDoc = await _ingestionService.IngestFileAsync(pngPath, "lab_user");
        Assert.Equal(DocumentProcessingStatus.Failed, imgDoc.Status);
        Assert.False(string.IsNullOrWhiteSpace(imgDoc.ErrorMessage));

        // Audio without Whisper loaded must honestly fail rather than fabricating transcript prose
        var wavPath = Path.Combine(_tempDir, "lecture.wav");
        await File.WriteAllBytesAsync(wavPath, [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x41, 0x56, 0x45]);
        var audioDoc = await _ingestionService.IngestAudioFileAsync(wavPath, "lab_user");
        Assert.Equal(DocumentProcessingStatus.Failed, audioDoc.Status);
        Assert.Contains("Whisper", audioDoc.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Studio_All12Materials_ManualFlashcards_AndExtendedQuizFlow()
    {
        var nb = await _notebookService.CreateNotebookAsync("Thermodynamics", "Laws and entropy", null, "thermo_user");
        var doc = await _ingestionService.IngestPastedTextAsync(
            "Thermodynamics Primer",
            "The First Law of Thermodynamics states conservation of energy: internal energy change equals heat added minus work done. Entropy is a measure of disorder that never decreases in an isolated spontaneous process.",
            "thermo_user");
        await _notebookService.AddSourceAsync(nb.Id, doc.Id, "thermo_user");

        // Verify all 12 StudyMaterialKind generators produce grounded persisted output + allow manual editing
        foreach (StudyMaterialKind kind in Enum.GetValues<StudyMaterialKind>())
        {
            var mat = await _studioServices.GenerateStudyMaterialAsync(nb.Id, kind, "Entropy", null, "thermo_user");
            Assert.NotNull(mat);
            Assert.Equal(kind, mat.MaterialKind);
            Assert.False(string.IsNullOrWhiteSpace(mat.MarkdownContent));
        }

        var savedList = await _studioServices.ListStudyMaterialsAsync(nb.Id, "thermo_user");
        Assert.True(savedList.Count >= 12);

        var edited = savedList[0] with { MarkdownContent = savedList[0].MarkdownContent + "\n\n## Edited Note\nVerified!" };
        var reSaved = await _studioServices.SaveStudyMaterialAsync(edited, "thermo_user");
        Assert.Contains("Edited Note", reSaved.MarkdownContent);

        // Manual flashcard creation inside a deck
        var deck = await _studioServices.GenerateFlashcardDeckAsync(nb.Id, 2, FlashcardDifficulty.Medium, "thermo_user");
        var updatedDeck = await _studioServices.CreateManualFlashcardAsync(
            deck.Id,
            "State the Second Law.",
            "Total entropy of an isolated system can never decrease.",
            FlashcardDifficulty.Hard,
            "Entropy",
            "Think about arrow of time",
            "thermo_user");
        Assert.Contains(updatedDeck.Cards, c => c.Front.Contains("Second Law"));

        // Configurable FillInTheBlank quiz + text submission + RetakeIncorrectQuestionsAsync
        var quiz = await _studioServices.GenerateConfiguredQuizAsync(
            nb.Id, 2, QuizQuestionType.FillInTheBlank, FlashcardDifficulty.Medium, "Entropy", 120, null, "thermo_user");
        Assert.Equal(2, quiz.Questions.Count);
        Assert.Equal(120, quiz.TimeLimitSeconds);

        var q1 = quiz.Questions[0];
        var q2 = quiz.Questions[1];
        var rightKeyword = q1.AcceptedKeywords.FirstOrDefault() ?? "entropy";
        await _studioServices.SubmitTextAnswerAsync(quiz.Id, q1.Id, rightKeyword, "thermo_user");
        var graded = await _studioServices.SubmitTextAnswerAsync(quiz.Id, q2.Id, "completely_unrelated_wrong_token_xyz", "thermo_user");

        Assert.Equal(1, graded.TotalScore);
        Assert.NotEmpty(graded.WeakTopics);

        var retryMissed = await _studioServices.RetakeIncorrectQuestionsAsync(quiz.Id, "thermo_user");
        Assert.Single(retryMissed.Questions);
        Assert.Null(retryMissed.Questions[0].IsCorrect);
    }

    [Fact]
    public async Task Studio_MindMapExplain_GuidedLearning_And_ContextHelpers()
    {
        var nb = await _notebookService.CreateNotebookAsync("Neuroscience", "Synaptic plasticity", null, "neuro_user");
        var doc = await _ingestionService.IngestPastedTextAsync(
            "Synaptic Notes",
            "Long-term potentiation strengthens synapses based on recent patterns of activity using NMDA receptors and calcium influx.",
            "neuro_user");
        await _notebookService.AddSourceAsync(nb.Id, doc.Id, "neuro_user");

        var map = await _studioServices.GenerateMindMapAsync(nb.Id, "Synaptic Plasticity", "neuro_user");
        Assert.NotEmpty(map.Nodes);
        var explanation = await _studioServices.ExplainMindMapNodeAsync(map.Id, map.Nodes[0].Id, null, "neuro_user");
        Assert.False(string.IsNullOrWhiteSpace(explanation));

        var guidedService = new StudyGuidedLearningService(_dataStore, _notebookService, null);
        var session = await guidedService.StartSessionAsync(nb.Id, "Long-Term Potentiation", EducationLevel.University, LearningLanguage.English, null, "neuro_user");
        Assert.Equal(GuidedLearningStage.DiagnosticAssessment, session.CurrentStage);
        Assert.Single(session.Turns);

        var turn2 = await guidedService.SubmitLearnerResponseAsync(session.Id, "NMDA receptors allow calcium influx to strengthen synapses over time.", null, "neuro_user");
        Assert.True(turn2.UnderstandingScore > session.UnderstandingScore);
        Assert.True(turn2.Turns.Count >= 3);

        // Embedding service & think-block sanitizer
        var embedder = new StudyEmbeddingService();
        var emb = await embedder.EmbedTextAsync("synaptic plasticity NMDA receptors", "local-hash");
        Assert.NotEmpty(emb.Vector);
        double norm = Math.Sqrt(emb.Vector.Sum(x => (double)x * x));
        Assert.InRange(norm, 0.98, 1.02);

        var cleaned = StudyContextBuilder.CleanThinkingContent("<think>internal chain of thought</think>Final clean answer.");
        Assert.Equal("Final clean answer.", cleaned);
    }
}
