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
}
