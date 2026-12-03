using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.ComputerUse.Actions;
using OpenClaw.Shared.ComputerUse.Engine;
using OpenClaw.Shared.ComputerUse.Events;
using OpenClaw.Shared.ComputerUse.Operators;
using OpenClaw.Shared.ComputerUse.Perception;
using OpenClaw.Shared.ComputerUse.Providers;
using OpenClaw.Shared.ComputerUse.Safety;
using OpenClaw.Shared.ComputerUse.Sessions;
using OpenClaw.Shared.ComputerUse.Types;
using OpenClaw.Shared.ComputerUse.Verification;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkComputerUseTests
{
    [Theory]
    [InlineData(1920, 1080, 100)]
    [InlineData(2400, 1350, 125)]
    [InlineData(2880, 1620, 150)]
    [InlineData(3840, 2160, 200)]
    public void SmartResize_AndMixedDpiCoordinates_MapWithinOnePixel(int physW, int physH, int dpiPercent)
    {
        var (resizedW, resizedH) = DesktopOperator.SmartResize(physW, physH, factor: 28, maxPixels: 1568 * 882);
        Assert.Equal(0, resizedW % 28);
        Assert.Equal(0, resizedH % 28);
        Assert.True(resizedW * resizedH <= 1568 * 882);

        // Monitor at secondary virtual desktop offset (-physW, 0) at scale dpiPercent%
        var secondaryMonitor = new Rectangle(-physW, 0, physW, physH);
        var centerPhys = DesktopOperator.NormalizedToPhysical(500.0, 500.0, secondaryMonitor);
        double expectedCenterX = -physW + (physW - 1) * 0.5;
        double expectedCenterY = (physH - 1) * 0.5;
        Assert.True(Math.Abs(centerPhys.X - expectedCenterX) <= 1.0, $"DPI {dpiPercent}% X off: {centerPhys.X} vs {expectedCenterX}");
        Assert.True(Math.Abs(centerPhys.Y - expectedCenterY) <= 1.0, $"DPI {dpiPercent}% Y off: {centerPhys.Y} vs {expectedCenterY}");

        // Virtual desktop SendInput [0..65535] spanning secondary (-physW) + primary (1920)
        var virtualBounds = new Rectangle(-physW, 0, physW + 1920, Math.Max(physH, 1080));
        var absLeftEdge = DesktopOperator.PhysicalToVirtualDesktopAbsolute(-physW, 0, virtualBounds);
        Assert.Equal(0, absLeftEdge.X);
        Assert.Equal(0, absLeftEdge.Y);
    }

    [Fact]
    public void StripImagesAtIntervals_RetainsLastThreeScreenshots_PreservesTextHistory()
    {
        var steps = Enumerable.Range(1, 6).Select(i => new ComputerUseStep
        {
            StepIndex = i,
            Thought = $"Thought {i}",
            ScreenshotBeforeBase64 = $"IMG_BEFORE_{i}",
            ScreenshotAfterBase64 = $"IMG_AFTER_{i}"
        }).ToList();

        var pruned = ComputerUseModelProvider.StripImagesAtIntervals(steps, minImagesToKeep: 3);

        Assert.Equal(6, pruned.Count);
        for (int i = 0; i < 3; i++)
        {
            Assert.Null(pruned[i].ScreenshotBeforeBase64);
            Assert.Null(pruned[i].ScreenshotAfterBase64);
            Assert.Equal($"Thought {i + 1}", pruned[i].Thought);
        }
        for (int i = 3; i < 6; i++)
        {
            Assert.Equal($"IMG_BEFORE_{i + 1}", pruned[i].ScreenshotBeforeBase64);
            Assert.Equal($"IMG_AFTER_{i + 1}", pruned[i].ScreenshotAfterBase64);
        }
    }

    [Fact]
    public async Task ModelProvider_RoutesThroughISparkInferenceEngine_WithoutEnvKeyBypass()
    {
        var mockEngine = new StubInferenceEngine();
        using var provider = new ComputerUseModelProvider(inferenceEngine: mockEngine);

        var resp = await provider.GenerateActionAsync(new ComputerUseModelRequest
        {
            Goal = "Open Calculator",
            CurrentScreenshotBase64 = Convert.ToBase64String([1, 2, 3, 4]),
            PreferredModelId = "qwen2.5-vl"
        });

        Assert.True(resp.Success, resp.ErrorMessage);
        Assert.Contains("click(start_box=", resp.RawPrediction);
        Assert.True(mockEngine.WasCalled);
    }

    [Fact]
    public async Task SafetyGuard_RequiresConfirmationOnPasswordControl_AndEngineFailsFastMidTurn()
    {
        var safety = new ComputerUseSafetyGuard(permitDesktopControl: true);
        var perceptionWithPassword = new PerceptionSnapshot
        {
            Width = 1920,
            Height = 1080,
            Elements =
            [
                new PerceptionElement
                {
                    Role = "Edit",
                    Name = "[PASSWORD_FIELD]",
                    IsFocused = true,
                    IsPassword = true,
                    Bounds = new Rectangle(100, 100, 200, 30)
                }
            ]
        };

        var eval = await safety.EvaluateActionAsync(
            new ComputerUseAction { ActionType = ComputerUseActionType.TypeText, TextContent = "abc" },
            perceptionWithPassword);
        Assert.True(eval.RequiresUserConfirmation);
        Assert.Equal("PasswordControl", eval.SensitiveCategory);

        // Fail-fast turn contract + modifier cleanup
        var mockOp = new StubComputerOperator(failFirstCall: true);
        var engine = new ComputerUseEngine(
            mockOp,
            new PerceptionEngine(mockOp),
            new ComputerUseActionParser(),
            new ComputerUseModelProvider(inferenceEngine: new StubInferenceEngine()),
            new ActionVerifier(),
            safety,
            new ComputerUseSessionManager(),
            new ComputerUseEventHub());

        var batchResults = await engine.ExecuteTurnActionsFailFastAsync(
            [
                new ComputerUseAction { ActionType = ComputerUseActionType.Click, StartBox = new BoundingBox(100, 100, 120, 120) },
                new ComputerUseAction { ActionType = ComputerUseActionType.TypeText, TextContent = "hello" },
                new ComputerUseAction { ActionType = ComputerUseActionType.Hotkey, Key = "enter" }
            ],
            1920, 1080, 1.0);

        Assert.Equal(3, batchResults.Count);
        Assert.False(batchResults[0].Success);
        Assert.False(batchResults[1].Success);
        Assert.Contains("Not executed: an earlier computer action in this turn failed.", batchResults[1].Message);
        Assert.Contains("Not executed: an earlier computer action in this turn failed.", batchResults[2].Message);
        Assert.True(mockOp.ReleasedModifiersCount > 0);
    }

    private sealed class StubInferenceEngine : ISparkInferenceEngine
    {
        public bool WasCalled { get; private set; }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SparkModelDescriptor>>(Array.Empty<SparkModelDescriptor>());

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(SparkInferenceRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default)
        {
            WasCalled = true;
            return Task.FromResult(new SparkInferenceCompletionResult
            {
                Success = true,
                Content = "Thought: Click Start.\nAction: click(start_box='[50,950,60,960]')",
                ModelUsed = request.ModelId ?? "qwen2.5-vl",
                Provider = SparkModelProvider.Ollama,
                InputTokens = 10,
                OutputTokens = 10
            });
        }
    }

    private sealed class StubComputerOperator(bool failFirstCall) : IComputerUseOperator
    {
        public int ReleasedModifiersCount { get; private set; }

        public Task<ScreenCaptureResult> CaptureScreenshotAsync(int monitorIndex = 0, int maxWidth = 1920, int quality = 85, CancellationToken ct = default) =>
            Task.FromResult(new ScreenCaptureResult { Base64 = string.Empty, Width = 1920, Height = 1080, Format = "png" });

        public Task<ActionExecutionOutput> ExecuteAsync(ComputerUseAction action, int screenWidth, int screenHeight, double scaleFactor = 1, CancellationToken ct = default) =>
            Task.FromResult(failFirstCall ? ActionExecutionOutput.Fail("Simulated target failure") : ActionExecutionOutput.Ok("OK"));

        public void ReleaseAllModifierKeys() => ReleasedModifiersCount++;

        public Task MoveMouseAsync(int x, int y, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClickAsync(int x, int y, ComputerUseActionType clickType = ComputerUseActionType.Click, CancellationToken ct = default) => Task.CompletedTask;
        public Task DragAsync(int startX, int startY, int endX, int endY, CancellationToken ct = default) => Task.CompletedTask;
        public Task ScrollAsync(int x, int y, ScrollDirection direction, int amount = 500, CancellationToken ct = default) => Task.CompletedTask;
        public Task TypeTextAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
        public Task HotkeyAsync(string keyCombination, CancellationToken ct = default) => Task.CompletedTask;
        public Task KeyPressAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
        public Task KeyReleaseAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
        public string? GetActiveWindowTitle() => "TestWindow";
        public Rectangle GetScreenBounds(int monitorIndex = 0) => new(0, 0, 1920, 1080);
    }
}
