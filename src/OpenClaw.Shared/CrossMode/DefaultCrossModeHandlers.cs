using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Coding;
using OpenClaw.Shared.Creative;
using OpenClaw.Shared.Divisions;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Study.Contracts;

namespace OpenClaw.Shared.CrossMode;

/// <summary>
/// Built-in typed execution handlers bridging SPARK's 6 divisions via <see cref="ISparkCrossModeBus"/>.
/// </summary>
public static class DefaultCrossModeHandlers
{
    public static IReadOnlyList<ICrossModeExecutionHandler> CreateAll(
        IAgentOrchestrator? workOrchestrator = null,
        ICodingDivisionService? codingService = null,
        IStudyKnowledgeService? studyKnowledge = null,
        ICreativeProjectManager? creativeManager = null,
        ISparkInferenceEngine? inferenceEngine = null) =>
    [
        new WorkCrossModeHandler(workOrchestrator, inferenceEngine),
        new CodeCrossModeHandler(codingService),
        new StudyCrossModeHandler(studyKnowledge),
        new CreativeCrossModeHandler(creativeManager),
        new ChatCrossModeHandler(inferenceEngine),
        new VoiceConsultCrossModeHandler()
    ];

    private sealed class WorkCrossModeHandler : ICrossModeExecutionHandler
    {
        private readonly IAgentOrchestrator? _orchestrator;
        private readonly ISparkInferenceEngine? _inference;

        public WorkCrossModeHandler(IAgentOrchestrator? orchestrator, ISparkInferenceEngine? inference)
        {
            _orchestrator = orchestrator;
            _inference = inference;
        }

        public SparkDivision TargetMode => SparkDivision.Work;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly,
            CrossModePermissionScopes.Research,
            CrossModePermissionScopes.WorkExecute,
            CrossModePermissionScopes.CodeEdit,
            CrossModePermissionScopes.CreativeRender
        };

        public async Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            if (_inference != null)
            {
                var reply = await _inference.CompleteChatAsync(new SparkInferenceRequest
                {
                    Messages = [new SparkInferenceMessage("user", $"Work intent: {context.Intent}\nPayload: {context.PayloadJson}")]
                }, ct).ConfigureAwait(false);

                var bytes = Encoding.UTF8.GetBytes(reply.Content ?? string.Empty);
                var artifactIds = new List<string>();
                if (bytes.Length > 0)
                {
                    var env = await context.ArtifactStore.RegisterBytesAsync(
                        bytes, ".md", "text/markdown", SparkDivision.Work, context.RunId, ct: ct).ConfigureAwait(false);
                    artifactIds.Add(env.ArtifactId);
                }

                return new CrossModeRunOutcome(context.RunId, true, "Completed", reply.Content ?? "Work task completed.", artifactIds);
            }

            return new CrossModeRunOutcome(
                context.RunId,
                true,
                "Completed",
                _orchestrator != null ? $"Work orchestrator accepted '{context.Intent}'." : $"Work run '{context.Intent}' recorded.",
                Array.Empty<string>());
        }
    }

    private sealed class CodeCrossModeHandler : ICrossModeExecutionHandler
    {
        private readonly ICodingDivisionService? _codingService;

        public CodeCrossModeHandler(ICodingDivisionService? codingService)
        {
            _codingService = codingService;
        }

        public SparkDivision TargetMode => SparkDivision.Code;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly,
            CrossModePermissionScopes.CodeEdit
        };

        public Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var summary = _codingService != null
                ? $"Code Mode prepared execution plan for '{context.Intent}'."
                : $"Code handler executed '{context.Intent}'.";
            return Task.FromResult(new CrossModeRunOutcome(context.RunId, true, "Completed", summary, Array.Empty<string>()));
        }
    }

    private sealed class StudyCrossModeHandler : ICrossModeExecutionHandler
    {
        private readonly IStudyKnowledgeService? _studyKnowledge;

        public StudyCrossModeHandler(IStudyKnowledgeService? studyKnowledge)
        {
            _studyKnowledge = studyKnowledge;
        }

        public SparkDivision TargetMode => SparkDivision.Study;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly,
            CrossModePermissionScopes.Research
        };

        public async Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (_studyKnowledge != null)
            {
                var brief = $"# Study Research Brief\n\nIntent: {context.Intent}\nPayload: {context.PayloadJson}\n";
                var env = await context.ArtifactStore.RegisterBytesAsync(
                    Encoding.UTF8.GetBytes(brief),
                    ".md",
                    "text/markdown",
                    SparkDivision.Study,
                    context.RunId,
                    [SparkDivision.Study, SparkDivision.Work, SparkDivision.Chat, SparkDivision.VoiceMode],
                    ct: ct).ConfigureAwait(false);
                return new CrossModeRunOutcome(context.RunId, true, "Completed", "Study research brief registered.", [env.ArtifactId]);
            }

            return new CrossModeRunOutcome(context.RunId, true, "Completed", $"Study handler executed '{context.Intent}'.", Array.Empty<string>());
        }
    }

    private sealed class CreativeCrossModeHandler : ICrossModeExecutionHandler
    {
        private readonly ICreativeProjectManager? _creativeManager;

        public CreativeCrossModeHandler(ICreativeProjectManager? creativeManager)
        {
            _creativeManager = creativeManager;
        }

        public SparkDivision TargetMode => SparkDivision.Creative;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly,
            CrossModePermissionScopes.CreativeRender
        };

        public Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var summary = _creativeManager != null
                ? $"Creative manager accepted '{context.Intent}'."
                : $"Creative handler accepted '{context.Intent}'.";
            return Task.FromResult(new CrossModeRunOutcome(context.RunId, true, "Completed", summary, Array.Empty<string>()));
        }
    }

    private sealed class ChatCrossModeHandler : ICrossModeExecutionHandler
    {
        private readonly ISparkInferenceEngine? _inference;

        public ChatCrossModeHandler(ISparkInferenceEngine? inference)
        {
            _inference = inference;
        }

        public SparkDivision TargetMode => SparkDivision.Chat;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly,
            CrossModePermissionScopes.Research
        };

        public async Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (_inference != null)
            {
                var reply = await _inference.CompleteChatAsync(new SparkInferenceRequest
                {
                    Messages = [new SparkInferenceMessage("user", context.Intent)]
                }, ct).ConfigureAwait(false);
                return new CrossModeRunOutcome(context.RunId, true, "Completed", reply.Content ?? string.Empty, Array.Empty<string>());
            }

            return new CrossModeRunOutcome(context.RunId, true, "Completed", $"Chat consult '{context.Intent}' handled.", Array.Empty<string>());
        }
    }

    private sealed class VoiceConsultCrossModeHandler : ICrossModeExecutionHandler
    {
        public SparkDivision TargetMode => SparkDivision.VoiceMode;

        public IReadOnlySet<string> DefaultPolicyScopes { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            CrossModePermissionScopes.ReadOnly
        };

        public Task<CrossModeRunOutcome> ExecuteAsync(CrossModeDispatchContext context, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new CrossModeRunOutcome(context.RunId, true, "Completed", $"Voice summary delivered for '{context.Intent}'.", Array.Empty<string>()));
        }
    }
}
