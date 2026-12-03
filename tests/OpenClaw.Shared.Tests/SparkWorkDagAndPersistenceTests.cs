using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Security.Approvals;
using OpenClaw.Shared.Specialists;
using OpenClaw.Shared.Specialists.Email;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Connectors;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkWorkDagAndPersistenceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SparkDatabaseService _db;

    public SparkWorkDagAndPersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp13_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = new SparkDatabaseService(Path.Combine(_tempDir, "spark_state.db"));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task SqliteCrashRecovery_SkipsCompletedCheckpointedStep_FlagsMutatingStepInterruptedRequiresReview()
    {
        var tasksDir = Path.Combine(_tempDir, "Tasks");
        var mgr1 = new SparkTaskStateManager(tasksDir, _db);

        var task = await mgr1.CreateTaskAsync("Send quarterly email after summary");
        task = await mgr1.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Interpreting);
        task = await mgr1.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Planning);

        var step1 = new SparkTaskStep
        {
            StepId = "step_1",
            TaskId = task.TaskId,
            Index = 0,
            Description = "Summarize quarterly notes",
            ToolName = "agent_general_reasoning",
            Status = SparkStepState.Completed,
            OutputResult = "Summary Ready",
            IsMutating = false
        };
        var step2 = new SparkTaskStep
        {
            StepId = "step_2",
            TaskId = task.TaskId,
            Index = 1,
            Description = "Dispatch executive email",
            ToolName = "agent_general_reasoning",
            DependsOnStepIds = ["step_1"],
            Status = SparkStepState.Executing,
            IsMutating = true
        };
        task.Steps = [step1, step2];
        await mgr1.SaveTaskAsync(task);
        await mgr1.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Ready);
        await mgr1.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Executing);
        await mgr1.UpdateTaskStepAsync(task.TaskId, step1);
        await mgr1.UpdateTaskStepAsync(task.TaskId, step2);

        // Simulate restart with fresh StateManager connected to same SQLite DB
        var mgr2 = new SparkTaskStateManager(tasksDir, _db);
        var recovered = await mgr2.RecoverInterruptedTasksAsync();
        Assert.Equal(1, recovered);

        var reloaded = await mgr2.GetTaskAsync(task.TaskId);
        Assert.NotNull(reloaded);
        Assert.Equal(SparkTaskState.InterruptedRequiresReview, reloaded!.Status);
        Assert.Equal(SparkStepState.Completed, reloaded.Steps[0].Status);
        Assert.False(string.IsNullOrEmpty(reloaded.Steps[0].CheckpointHash));
        Assert.Equal(SparkStepState.InterruptedRequiresReview, reloaded.Steps[1].Status);

        // Orchestrator refuses auto-replay of interrupted mutating step
        var registry = new SparkToolRegistry();
        var approvals = new SparkApprovalManager(Path.Combine(_tempDir, "Approvals"));
        var orchestrator = new SparkAgentOrchestrator(mgr2, new SparkTaskPlanner(new SparkTaskDecomposer(), registry), registry, approvals);

        var postAttempt = await orchestrator.ExecuteTaskAsync(task.TaskId);
        Assert.Equal(SparkTaskState.InterruptedRequiresReview, postAttempt.Status);
    }

    [Fact]
    public async Task DagOrchestrator_ExecutesTopologicalDependencies_DetectsCycles_AndEnforcesTurnFence()
    {
        var registry = new SparkToolRegistry();
        registry.RegisterTool(new SparkGeneralReasoningTool(new FastTestReasoningEngine()));
        var mgr = new SparkTaskStateManager(Path.Combine(_tempDir, "DagTasks"), _db);
        var approvals = new SparkApprovalManager(Path.Combine(_tempDir, "DagApprovals"));
        var orchestrator = new SparkAgentOrchestrator(mgr, new SparkTaskPlanner(new SparkTaskDecomposer(), registry), registry, approvals);

        // uq_turn_one_running fence test
        Assert.True(await mgr.AcquireTurnLockAsync("t_fence", "turn_1", "owner_a"));
        Assert.False(await mgr.AcquireTurnLockAsync("t_fence", "turn_2", "owner_b"));
        await mgr.UpdateTurnPhaseAndReleaseAsync("turn_1", "owner_a", "sent", "Completed");

        // Cycle detector test
        var cyclicSteps = new List<SparkTaskStep>
        {
            new() { StepId = "a", Index = 0, Description = "A", ToolName = "agent_general_reasoning", DependsOnStepIds = ["b"] },
            new() { StepId = "b", Index = 1, Description = "B", ToolName = "agent_general_reasoning", DependsOnStepIds = ["a"] }
        };
        Assert.True(SparkAgentOrchestrator.HasDependencyCycle(cyclicSteps));

        // Topological DAG test: Index 0 depends on Step 1! Must execute step_1 first!
        var task = await mgr.CreateTaskAsync("Run DAG dependency order");
        task = await mgr.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Interpreting);
        task = await mgr.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Planning);
        task.Steps =
        [
            new() { StepId = "s_final", TaskId = task.TaskId, Index = 0, Description = "Final consumer", ToolName = "agent_general_reasoning", DependsOnStepIds = ["s_root"], InputArguments = new() { ["prompt"] = "final" } },
            new() { StepId = "s_root", TaskId = task.TaskId, Index = 1, Description = "Root producer", ToolName = "agent_general_reasoning", InputArguments = new() { ["prompt"] = "root" } }
        ];
        await mgr.SaveTaskAsync(task);
        await mgr.UpdateTaskStateAsync(task.TaskId, SparkTaskState.Ready);

        var finished = await orchestrator.ExecuteTaskAsync(task.TaskId);
        Assert.Equal(SparkTaskState.Completed, finished.Status);
        var rootStep = finished.Steps.First(s => s.StepId == "s_root");
        var finalStep = finished.Steps.First(s => s.StepId == "s_final");
        Assert.True(rootStep.CompletedAt <= finalStep.StartedAt || rootStep.StartedAt <= finalStep.StartedAt);
    }

    [Fact]
    public async Task TeamRooms_PersistAcrossSqliteRestarts()
    {
        var rooms1 = new TeamRoomService(_db);
        var room = rooms1.CreateRoom("Architecture War Room", "DAG + Agents", ["user", "coder_agent"]);
        await rooms1.PostMessageAsync(room.RoomId, "user", "Review @coder_agent DAG checkpoint");

        // Fresh instance simulates app restart
        var rooms2 = new TeamRoomService(_db);
        await rooms2.LoadPersistedRoomsAsync();
        var restored = rooms2.GetRoom(room.RoomId);

        Assert.NotNull(restored);
        Assert.Equal("Architecture War Room", restored!.Name);
        Assert.Single(restored.Messages);
        Assert.Contains("coder_agent", restored.Messages[0].Mentions);
    }

    [Fact]
    public async Task ConfiguredEmailConnector_ExecutesRealGraphApiCall_InsteadOfUnconfiguredThrow()
    {
        var vault = new SparkCredentialVault(Path.Combine(_tempDir, "Vault"));
        var handler = new MockEmailHttpHandler();
        var connector = new EmailConnector(vault, new HttpClient(handler));

        Assert.Equal(SparkConnectorStatus.RequiresConfiguration, connector.Status);

        var configured = await connector.ConfigureAsync(new Dictionary<string, string>
        {
            ["provider"] = "graph",
            ["accessToken"] = "tok_test_graph_123",
            ["accountAddress"] = "ada@company.local"
        });
        Assert.True(configured);
        Assert.Equal(SparkConnectorStatus.Configured, connector.Status);

        var emailAgent = new SparkEmailAgent(connector);
        var res = await emailAgent.SearchEmailsWithStatusAsync("Quarterly");
        Assert.False(res.RequiresConfiguration);
        var msg = Assert.Single(res.Messages);
        Assert.Equal("real_graph_42", msg.MessageId);
        Assert.Equal("Q4 Architecture Signoff", msg.Subject);
    }

    private sealed class MockEmailHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = """
                {
                  "value": [
                    {
                      "id": "real_graph_42",
                      "subject": "Q4 Architecture Signoff",
                      "bodyPreview": "Approved via MS Graph",
                      "from": "cto@company.local"
                    }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FastTestReasoningEngine : OpenClaw.Shared.Inference.ISparkInferenceEngine
    {
        public Task<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>>([]);

        public async IAsyncEnumerable<OpenClaw.Shared.Inference.SparkStreamEvent> StreamChatAsync(
            OpenClaw.Shared.Inference.SparkInferenceRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new OpenClaw.Shared.Inference.SparkStreamEvent { TextDelta = "DAG step executed.", IsCompleted = true, ModelUsed = "fast-test-model" };
        }

        public Task<OpenClaw.Shared.Inference.SparkInferenceCompletionResult> CompleteChatAsync(
            OpenClaw.Shared.Inference.SparkInferenceRequest request,
            CancellationToken ct = default)
            => Task.FromResult(new OpenClaw.Shared.Inference.SparkInferenceCompletionResult
            {
                Success = true,
                Content = "DAG step executed.",
                ModelUsed = "fast-test-model"
            });
    }
}
