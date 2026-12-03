using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.ComputerUse.Types;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;

namespace OpenClaw.Shared.ComputerUse.Providers;

/// <summary>
/// Unified Vision-Language Model provider for Computer Use routing ALL requests cleanly
/// through <see cref="ISparkInferenceEngine"/> and <see cref="OpenClaw.Shared.Security.SparkCredentialVault"/>
/// with zero raw environment-variable key bypasses and Anthropic-style screenshot cache pruning.
/// </summary>
public sealed class ComputerUseModelProvider : IComputerUseModelProvider, IDisposable
{
    public const int DefaultMinRecentImages = 3;
    public const int DefaultImagePruneInterval = 40;

    private readonly ISparkModelRouter? _modelRouter;
    private readonly ISparkInferenceEngine _inferenceEngine;
    private readonly IOpenClawLogger? _logger;
    private readonly bool _ownsInferenceEngine;

    public const string DefaultSystemPrompt =
@"You are a GUI agent. You are given a task and your action history, with screenshots. You need to perform the next action to complete the task.

## Output Format
```
Thought: ...
Action: ...
```

## Action Space
click(start_box='[x1, y1, x2, y2]')
left_double(start_box='[x1, y1, x2, y2]')
right_single(start_box='[x1, y1, x2, y2]')
middle_click(start_box='[x1, y1, x2, y2]')
drag(start_box='[x1, y1, x2, y2]', end_box='[x3, y3, x4, y4]')
mouse_move(start_box='[x1, y1, x2, y2]')
hotkey(key='')
type(content='') # If you want to submit your input, use \n at the end of content.
press(key='')
release(key='')
scroll(start_box='[x1, y1, x2, y2]', direction='down or up or right or left')
wait() # Sleep and check for UI changes.
finished() # Declare task completed.
call_user() # Ask user for assistance if unsolvable or requires human input.

## Note
- Coordinates [x1, y1, x2, y2] are normalized on a [0..1000] scale.
- Prefer visible UIA semantic controls when listed. Never enter credentials autonomously.";

    public ComputerUseModelProvider(
        ISparkModelRouter? modelRouter = null,
        ISparkInferenceEngine? inferenceEngine = null,
        IOpenClawLogger? logger = null)
    {
        _modelRouter = modelRouter;
        _logger = logger;
        if (inferenceEngine != null)
        {
            _inferenceEngine = inferenceEngine;
            _ownsInferenceEngine = false;
        }
        else
        {
            _inferenceEngine = new SparkInferenceEngine(_modelRouter ?? new SparkModelRouter());
            _ownsInferenceEngine = true;
        }
    }

    /// <summary>
    /// Prunes historical step screenshots beyond the N most recent images (default 3)
    /// while preserving text reasoning and action transcripts for high KV-cache stability.
    /// </summary>
    public static IReadOnlyList<ComputerUseStep> StripImagesAtIntervals(
        IReadOnlyList<ComputerUseStep> steps,
        int minImagesToKeep = DefaultMinRecentImages,
        int pruneInterval = DefaultImagePruneInterval)
    {
        if (steps == null || steps.Count == 0)
            return Array.Empty<ComputerUseStep>();

        var imageIndices = new List<int>();
        for (int i = 0; i < steps.Count; i++)
        {
            if (!string.IsNullOrEmpty(steps[i].ScreenshotBeforeBase64) ||
                !string.IsNullOrEmpty(steps[i].ScreenshotAfterBase64))
            {
                imageIndices.Add(i);
            }
        }

        if (imageIndices.Count <= minImagesToKeep)
            return steps;

        int cutoff = imageIndices.Count - minImagesToKeep;
        var indicesToStrip = new HashSet<int>();
        for (int k = 0; k < cutoff; k++)
        {
            if (imageIndices.Count >= pruneInterval || k < cutoff)
                indicesToStrip.Add(imageIndices[k]);
        }

        var result = new List<ComputerUseStep>(steps.Count);
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (indicesToStrip.Contains(i))
            {
                result.Add(new ComputerUseStep
                {
                    StepIndex = s.StepIndex,
                    Timestamp = s.Timestamp,
                    Thought = s.Thought,
                    Action = s.Action,
                    ExecutionOutput = s.ExecutionOutput,
                    Verification = s.Verification,
                    ScreenWidth = s.ScreenWidth,
                    ScreenHeight = s.ScreenHeight,
                    ScaleFactor = s.ScaleFactor,
                    StepDurationMs = s.StepDurationMs,
                    ScreenshotBeforeBase64 = null,
                    ScreenshotAfterBase64 = null
                });
            }
            else
            {
                result.Add(s);
            }
        }

        return result;
    }

    public async Task<ComputerUseModelResponse> GenerateActionAsync(
        ComputerUseModelRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sw = Stopwatch.StartNew();

        SparkModelDescriptor? targetModel = request.ModelDescriptor;
        if (targetModel == null && _modelRouter != null)
        {
            var routeDecision = _modelRouter.Route(new SparkRoutingRequest
            {
                TaskCategory = SparkTaskCategory.ImageUnderstanding,
                PrivacyMode = SparkModelPrivacyMode.PreferLocal,
                UserManualModelOverride = request.PreferredModelId
            });
            targetModel = routeDecision.SelectedModel;
        }

        string modelId = targetModel?.ModelId ?? request.PreferredModelId ?? "qwen2.5-vl";

        try
        {
            var prunedHistory = StripImagesAtIntervals(request.HistorySteps);
            var messages = new List<SparkInferenceMessage>();

            if (prunedHistory.Count > 0)
            {
                var historySb = new StringBuilder();
                historySb.AppendLine("Previous Actions Executed:");
                foreach (var step in prunedHistory)
                {
                    historySb.AppendLine($"Step {step.StepIndex}: Thought: {step.Thought} -> Action: {step.Action} (Result: {step.ExecutionOutput?.Message})");
                }
                messages.Add(new SparkInferenceMessage("user", historySb.ToString()));
            }

            var uiaSummary = request.VisibleElements.Count > 0
                ? "\nUIA Controls:\n" + string.Join("\n", request.VisibleElements.Take(25).Select(e =>
                    $"- [{e.Role}] \"{e.Name}\" ({e.Bounds.X},{e.Bounds.Y},{e.Bounds.Width}x{e.Bounds.Height}){(e.IsPassword ? " [PASSWORD]" : "")}"))
                : string.Empty;

            var images = new List<SparkImagePart>();
            if (!string.IsNullOrEmpty(request.CurrentScreenshotBase64))
            {
                images.Add(new SparkImagePart("image/png", request.CurrentScreenshotBase64));
            }

            messages.Add(new SparkInferenceMessage(
                Role: "user",
                Content: $"Task: {request.Goal}\nActive Window: {request.ActiveWindowTitle ?? "Unknown"}{uiaSummary}\nWhat is the next action?",
                Images: images.Count > 0 ? images : null));

            var result = await _inferenceEngine.CompleteChatAsync(new SparkInferenceRequest
            {
                ModelId = modelId,
                SystemPrompt = DefaultSystemPrompt,
                TaskCategory = SparkTaskCategory.ImageUnderstanding,
                PrivacyMode = SparkModelPrivacyMode.PreferLocal,
                Temperature = request.Temperature,
                MaxTokens = request.MaxTokens,
                Messages = messages
            }, ct).ConfigureAwait(false);

            sw.Stop();
            if (!result.Success)
                return ComputerUseModelResponse.Fail(result.ErrorMessage ?? "VLM inference returned unsuccessful status.", result.ModelUsed);

            return ComputerUseModelResponse.Ok(
                result.Content,
                result.ModelUsed,
                result.InputTokens + result.OutputTokens,
                sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return ComputerUseModelResponse.Fail("Model invocation timed out or was cancelled by user.", modelId);
        }
        catch (Exception ex)
        {
            _logger?.Error($"[ComputerUseModelProvider] Invocation failed: {ex.Message}", ex);
            return ComputerUseModelResponse.Fail($"VLM provider error: {ex.Message}", modelId);
        }
    }

    public void Dispose()
    {
        if (_ownsInferenceEngine && _inferenceEngine is IDisposable d)
        {
            d.Dispose();
        }
    }
}
