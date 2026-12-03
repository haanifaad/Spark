using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Study.Application;
using OpenClaw.Shared.Study.Commands;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Infrastructure;
using OpenClaw.Shared.Study.Knowledge;
using OpenClaw.Shared.Study.Orchestration;
using OpenClaw.Shared.Study.Skills;
using OpenClaw.Shared.Study.Tools;
using Xunit;

namespace OpenClaw.Shared.Tests.Study;

public sealed class StudyProductionHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StudyDataStore _dataStore;

    public StudyProductionHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp22_23_{Guid.NewGuid():N}");
        _dataStore = new StudyDataStore(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void VerifyCitations_RejectsFabricatedChunkId_AndKeepsVerifiedOnes()
    {
        var search = new StudySearchService(_dataStore);
        var synth = new StudyGroundedAnswerSynthesizer(search, new MockStudyInference("unused"), _dataStore);

        var chunks = new List<StudySearchResultItem>
        {
            new("chunk-real-1", "doc-1", "Physics.pdf", 14, "Kinematics", "F = m * a", "F = m * a", 0.95, ["force"])
        };

        var check = synth.VerifyCitations(
            "Newton's second law states F = ma [chunk:1]. Hallucinated claim [chunk:fake999].",
            chunks);

        Assert.False(check.AllCitationsValid);
        Assert.Single(check.ValidCitations);
        Assert.Equal("chunk-real-1", check.ValidCitations[0].ChunkId);
        Assert.Contains("fake999", check.RejectedHallucinatedIds);
        Assert.DoesNotContain("fake999", check.SanitizedMarkdown);
        Assert.Contains("Physics.pdf, p.14", check.SanitizedMarkdown);
    }

    [Fact]
    public async Task StudyExecutionPipeline_And_Orchestrator_UseMockInferenceEngine_AndRetainHistory()
    {
        var mockEngine = new MockStudyInference("Real LLM explanation of Bayes theorem.");
        var skills = new StudySkillRegistry(_dataStore);
        var perms = new StudyPermissionManager();
        var tools = new StudyToolRegistry(_dataStore, perms);
        var cmds = new StudyCommandRegistry(_dataStore);
        var tutor = new StudyTutorService(null, new StudyIntentRouter(), mockEngine);
        var pipeline = new StudyExecutionPipeline(skills, tools, cmds, permissionManager: perms, tutorService: tutor);

        var pipeRes = await pipeline.ProcessInputAsync(new PipelineExecutionRequest("Explain Bayes theorem"));
        Assert.True(pipeRes.Success);
        Assert.Contains("Real LLM explanation of Bayes theorem.", pipeRes.FinalResponse);
        Assert.True(mockEngine.Calls >= 1);

        var orchestrator = new StudyOrchestrator(
            new StudyIntentRouter(),
            new StudyContextProvider(_dataStore),
            inferenceEngine: mockEngine);
        var turn = await orchestrator.ProcessTurnAsync(new StudyInteractionRequest("Derive variance", "u1"));
        Assert.Equal("Real LLM explanation of Bayes theorem.", turn.ResponseText);
        Assert.Equal("mock-study-model", turn.ModelUsed);

        // Multi-turn history retention
        var session = new StudySession { Id = "s1", UserId = "u1" };
        session.Messages.Add(new StudySessionMessage("m1", StudyMessageSender.User, "First turn context: Markov Chains", DateTime.UtcNow));
        await tutor.GenerateTutorTurnAsync(session, "Explain transition matrix");
        Assert.Contains(mockEngine.LastMessages!, m => m.Content.Contains("Markov Chains"));
    }

    [Fact]
    public void ConceptMapMermaid_NeutralizesScriptXssPayload()
    {
        var safe = StudioServices.SanitizeMermaidLabel("<script>alert('xss')</script> Quantum \"Node\"\nLine2");
        Assert.DoesNotContain("<script>", safe);
        Assert.Contains("&lt;script&gt;", safe);
        Assert.DoesNotContain("\"", safe);
        Assert.DoesNotContain("\n", safe);
    }

    private sealed class MockStudyInference(string reply) : ISparkInferenceEngine
    {
        public int Calls { get; private set; }
        public IReadOnlyList<SparkInferenceMessage>? LastMessages { get; private set; }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Array.Empty<SparkModelDescriptor>());

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            Calls++;
            LastMessages = request.Messages;
            return Task.FromResult(new SparkInferenceCompletionResult
            {
                Success = true,
                Content = reply,
                ModelUsed = "mock-study-model"
            });
        }

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls++;
            LastMessages = request.Messages;
            await Task.CompletedTask;
            yield return new SparkStreamEvent { TextDelta = reply, IsCompleted = true, ModelUsed = "mock-study-model" };
        }
    }
}
