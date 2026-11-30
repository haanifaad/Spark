using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Tools;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkAgentLoopTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly SparkDatabaseService _dbService;

    public SparkAgentLoopTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"spark_loop_test_{Guid.NewGuid():N}.db");
        _dbService = new SparkDatabaseService(_testDbPath);
    }

    [Fact]
    public async Task SingleTurn_CompletesWithoutTools_TransitionsPhasesProperly()
    {
        await _dbService.InitializeAsync();

        var phases = new List<AgentLoopPhase>();
        var mockInference = new MockInferenceEngine(new[]
        {
            new SparkStreamEvent { TextDelta = "Hello from SPARK", IsCompleted = true, ModelUsed = "mock-model" }
        });
        var registry = new SparkToolRegistry();

        var loop = new SparkAgentLoop(mockInference, registry, _dbService);
        var conversation = new List<SparkInferenceMessage>
        {
            new("user", "Hello")
        };

        var callbacks = new SparkAgentLoopCallbacks
        {
            OnPhaseChanged = p => phases.Add(p)
        };

        var result = await loop.RunAsync(conversation, "You are SPARK", callbacks: callbacks);

        Assert.True(result.Success);
        Assert.Equal("Hello from SPARK", result.FinalText);
        Assert.Equal("mock-model", result.ModelUsed);
        Assert.Equal(1, result.StepsExecuted);
        Assert.Equal(AgentStopReason.Completed, result.StopReason);
        Assert.Contains(AgentLoopPhase.InputValidation, phases);
        Assert.Contains(AgentLoopPhase.ContextAssembly, phases);
        Assert.Contains(AgentLoopPhase.Reasoning, phases);
        Assert.Contains(AgentLoopPhase.Completed, phases);
    }

    [Fact]
    public async Task MultiStep_ExecutesToolCallsAndTerminates()
    {
        await _dbService.InitializeAsync();

        var toolCallArgs = new JsonObject { ["query"] = "status" };
        var step1Events = new[]
        {
            new SparkStreamEvent
            {
                TextDelta = "Checking system status...",
                ToolCall = new SparkToolCallRequest("call_1", "mock_tool", toolCallArgs)
            }
        };

        var step2Events = new[]
        {
            new SparkStreamEvent
            {
                TextDelta = "System status is 100% operational.",
                IsCompleted = true
            }
        };

        var mockInference = new MultiStepMockInferenceEngine(new[] { step1Events, step2Events });
        var registry = new SparkToolRegistry();
        registry.RegisterTool(new MockSimpleTool("mock_tool", SparkToolRiskLevel.Low));

        var loop = new SparkAgentLoop(mockInference, registry, _dbService);
        var conversation = new List<SparkInferenceMessage>
        {
            new("user", "What is the system status?")
        };

        var toolCompletedCount = 0;
        var callbacks = new SparkAgentLoopCallbacks
        {
            OnToolCallCompleted = (_, _) => toolCompletedCount++
        };

        var result = await loop.RunAsync(conversation, "You are SPARK", callbacks: callbacks);

        Assert.True(result.Success);
        Assert.Contains("operational", result.FinalText);
        Assert.Equal(2, result.StepsExecuted);
        Assert.Single(result.ToolsInvoked);
        Assert.Equal("mock_tool", result.ToolsInvoked[0]);
        Assert.Equal(1, toolCompletedCount);
        Assert.Equal(AgentStopReason.Completed, result.StopReason);

        // Verify tool response was recorded in conversation
        Assert.Contains(conversation, m => m.Role == "tool" && m.ToolName == "mock_tool");

        // Verify checkpoint was written to DB
        using var conn = await _dbService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM tool_executions;";
        var execCount = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        Assert.Equal(1, execCount);
    }

    [Fact]
    public async Task ActuationBarrier_BlocksHighRiskTool_WhenRejected()
    {
        var toolCallArgs = new JsonObject { ["command"] = "delete_all" };
        var step1Events = new[]
        {
            new SparkStreamEvent
            {
                ToolCall = new SparkToolCallRequest("call_priv_1", "privileged_tool", toolCallArgs)
            }
        };
        var step2Events = new[]
        {
            new SparkStreamEvent
            {
                TextDelta = "Understood, operation was cancelled.",
                IsCompleted = true
            }
        };

        var mockInference = new MultiStepMockInferenceEngine(new[] { step1Events, step2Events });
        var registry = new SparkToolRegistry();
        registry.RegisterTool(new MockSimpleTool("privileged_tool", SparkToolRiskLevel.Critical));

        var loop = new SparkAgentLoop(mockInference, registry);
        var conversation = new List<SparkInferenceMessage>
        {
            new("user", "Purge database")
        };

        var approvalChecked = false;
        var callbacks = new SparkAgentLoopCallbacks
        {
            OnApprovalRequired = (callId, tool, args) =>
            {
                approvalChecked = true;
                return Task.FromResult(false); // Operator rejects execution
            }
        };

        var result = await loop.RunAsync(conversation, "You are SPARK", callbacks: callbacks);

        Assert.True(approvalChecked);
        Assert.True(result.Success);
        Assert.Single(result.ExecutionHistory);
        Assert.False(result.ExecutionHistory[0].Success);
        Assert.Contains("rejected by operator policy", result.ExecutionHistory[0].Error);
    }

    [Fact]
    public async Task MaxSteps_EnforcesLoopTermination()
    {
        var toolCallArgs = new JsonObject { ["repeat"] = true };
        // Endless tool calls
        var mockInference = new InfiniteToolMockInferenceEngine("looping_tool", toolCallArgs);
        var registry = new SparkToolRegistry();
        registry.RegisterTool(new MockSimpleTool("looping_tool", SparkToolRiskLevel.Low));

        var loop = new SparkAgentLoop(mockInference, registry) { MaxSteps = 3 };
        var conversation = new List<SparkInferenceMessage> { new("user", "Loop forever") };

        var result = await loop.RunAsync(conversation, "System");

        Assert.True(result.Success);
        Assert.Equal(3, result.StepsExecuted);
        Assert.Equal(AgentStopReason.MaxStepsReached, result.StopReason);
    }

    [Fact]
    public async Task CancellationToken_AbortsExecutionGracefully()
    {
        var cts = new CancellationTokenSource();
        cts.Cancel(); // Pre-cancelled token

        var mockInference = new MockInferenceEngine(Array.Empty<SparkStreamEvent>());
        var registry = new SparkToolRegistry();
        var loop = new SparkAgentLoop(mockInference, registry);
        var conversation = new List<SparkInferenceMessage> { new("user", "Hello") };

        var result = await loop.RunAsync(conversation, "System", ct: cts.Token);

        Assert.False(result.Success);
        Assert.Equal(AgentStopReason.UserCancelled, result.StopReason);
        Assert.Equal(AgentLoopPhase.Aborted, loop.CurrentPhase);
    }

    public void Dispose()
    {
        _dbService.Dispose();
        try
        {
            if (File.Exists(_testDbPath)) File.Delete(_testDbPath);
        }
        catch { }
    }

    #region Mock Classes
    private sealed class MockSimpleTool : ISparkTool
    {
        public SparkToolMetadata Metadata { get; }

        public MockSimpleTool(string id, SparkToolRiskLevel riskLevel)
        {
            Metadata = new SparkToolMetadata
            {
                Id = id,
                Name = id,
                Description = $"Mock {id}",
                RiskLevel = riskLevel
            };
        }

        public Task<SparkToolExecutionResponse> ExecuteAsync(SparkToolExecutionRequest request, CancellationToken ct = default)
        {
            return Task.FromResult(new SparkToolExecutionResponse
            {
                Success = true,
                Result = new { status = "ok", executed = Metadata.Id }
            });
        }
    }

    private sealed class MockInferenceEngine : ISparkInferenceEngine
    {
        private readonly IReadOnlyList<SparkStreamEvent> _events;

        public MockInferenceEngine(IReadOnlyList<SparkStreamEvent> events)
        {
            _events = events;
        }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Array.Empty<SparkModelDescriptor>());
        }

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            foreach (var ev in _events)
            {
                yield return ev;
            }
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }
    }

    private sealed class MultiStepMockInferenceEngine : ISparkInferenceEngine
    {
        private readonly IReadOnlyList<IReadOnlyList<SparkStreamEvent>> _stepEvents;
        private int _stepIndex;

        public MultiStepMockInferenceEngine(IReadOnlyList<IReadOnlyList<SparkStreamEvent>> stepEvents)
        {
            _stepEvents = stepEvents;
        }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Array.Empty<SparkModelDescriptor>());
        }

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            int current = _stepIndex++;
            var events = current < _stepEvents.Count ? _stepEvents[current] : Array.Empty<SparkStreamEvent>();
            foreach (var ev in events)
            {
                yield return ev;
            }
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }
    }

    private sealed class InfiniteToolMockInferenceEngine : ISparkInferenceEngine
    {
        private readonly string _toolName;
        private readonly JsonObject _args;

        public InfiniteToolMockInferenceEngine(string toolName, JsonObject args)
        {
            _toolName = toolName;
            _args = args;
        }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Array.Empty<SparkModelDescriptor>());
        }

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield return new SparkStreamEvent
            {
                ToolCall = new SparkToolCallRequest(Guid.NewGuid().ToString("N"), _toolName, _args)
            };
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            throw new NotImplementedException();
        }
    }
    #endregion
}
