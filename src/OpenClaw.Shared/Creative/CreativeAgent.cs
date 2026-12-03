using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Inference;

namespace OpenClaw.Shared.Creative;

/// <summary>
/// Execution state of a creative agent operation.
/// </summary>
public enum CreativeAgentExecutionState
{
    Planning,
    Executing,
    WaitingForApproval,
    Completed,
    PartiallyCompleted,
    Failed,
    Unsupported
}

/// <summary>
/// Operational permission tier (Section 16).
/// </summary>
public enum CreativePermissionTier
{
    Tier1_ReadOnly = 1,
    Tier2_Reversible = 2,
    Tier3_HighImpact = 3,
    Tier4_External = 4
}

/// <summary>
/// Record of an executed creative step in the agent audit history.
/// </summary>
public sealed record CreativeAuditRecord
{
    public required string StepId { get; init; }
    public required string ApplicationId { get; init; }
    public required string OperationName { get; init; }
    public required CreativePermissionTier Tier { get; init; }
    public required string Summary { get; init; }
    public required bool ApprovedByUser { get; init; }
    public required bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Result of an agent dispatch or task execution.
/// </summary>
public sealed record CreativeAgentResult
{
    public required string TaskId { get; init; }
    public required string TargetApplication { get; init; }
    public required string SelectedModel { get; init; }
    public required string MatchedSkillId { get; init; }
    public required CreativeAgentExecutionState State { get; set; }
    public required string ResponseText { get; set; }
    public List<string> OperationsExecuted { get; init; } = new();
    public bool RequiresApproval { get; set; }
    public string? ApprovalPrompt { get; set; }
    public List<CreativeAuditRecord> AuditHistory { get; init; } = new();
    public DateTime CompletedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Unified Creative Agent Orchestrator managing model routing, skill resolution, tool execution,
/// and permission tiers across the 16 SPARK creative applications.
/// </summary>
public sealed class CreativeAgent
{
    private static readonly Lazy<CreativeAgent> s_instance = new(() => new CreativeAgent());
    public static CreativeAgent Instance => s_instance.Value;

    private readonly ConcurrentBag<CreativeAuditRecord> _auditLog = new();
    private readonly ConcurrentDictionary<string, (string Prompt, string AppId, CreativeSkillEntry Skill, string Model)> _pendingApprovals = new(StringComparer.OrdinalIgnoreCase);
    private ISparkInferenceEngine? _inferenceEngine;
    private string _currentModel = "Auto (Smart Creative Router)";

    public CreativeAgent(ISparkInferenceEngine? inferenceEngine = null)
    {
        _inferenceEngine = inferenceEngine;
    }

    public void AttachInferenceEngine(ISparkInferenceEngine engine)
    {
        _inferenceEngine = engine ?? throw new ArgumentNullException(nameof(engine));
    }

    public string CurrentModel
    {
        get => _currentModel;
        set => _currentModel = value;
    }

    public IReadOnlyList<CreativeAuditRecord> AuditLog => _auditLog.ToList().AsReadOnly();

    /// <summary>
    /// Classifies user intent to identify the optimal target application.
    /// </summary>
    public string ClassifyIntent(string prompt)
    {
        var p = prompt.ToLowerInvariant();

        if (p.Contains("cad") || p.Contains("draft") || p.Contains("dxf") || p.Contains("dwg") || p.Contains("technical drawing") || p.Contains("dimension") || p.Contains("orthographic"))
            return "cadspark";
        if (p.Contains("vector") || p.Contains("svg") || p.Contains("logo") || p.Contains("bezier") || p.Contains("illustration"))
            return "vectorspark";
        if (p.Contains("video") || p.Contains("cut") || p.Contains("timeline") || p.Contains("clip") || p.Contains("footage"))
            return "filmspark";
        if (p.Contains("raw") || p.Contains("photograph") || p.Contains("camera") || p.Contains("darkroom") || p.Contains("aperture") || p.Contains("demosaic"))
            return "lightspark";
        if (p.Contains("pdf") || p.Contains("ocr") || p.Contains("acrobat") || p.Contains("form field"))
            return "pdfspark";
        if (p.Contains("vfx") || p.Contains("effect") || p.Contains("particle") || p.Contains("motion graphics") || p.Contains("composition"))
            return "effectspark";
        if (p.Contains("animation") || p.Contains("2d") || p.Contains("onion") || p.Contains("squash") || p.Contains("walk cycle"))
            return "anispark";
        if (p.Contains("ui") || p.Contains("ux") || p.Contains("figma") || p.Contains("wireframe") || p.Contains("prototype") || p.Contains("component") || p.Contains("auto layout"))
            return "figspark";
        if (p.Contains("sheet") || p.Contains("grid") || p.Contains("excel") || p.Contains("data") || p.Contains("formula") || p.Contains("table") || p.Contains("calc"))
            return "gridspark";
        if (p.Contains("layout") || p.Contains("publish") || p.Contains("magazine") || p.Contains("indesign") || p.Contains("spread ") || p.Contains("facing spread"))
            return "designspark";
        if (p.Contains("texture") || p.Contains("uv") || p.Contains("substance painter") || p.Contains("3d paint"))
            return "texturespark";
        if (p.Contains("material") || p.Contains("substance designer") || p.Contains("pbr") || p.Contains("procedural shader"))
            return "materialspark";
        if (p.Contains("audio") || p.Contains("sound") || p.Contains("music") || p.Contains("daw") || p.Contains("eq") || p.Contains("mix"))
            return "soundspark";
        if (p.Contains("document") || p.Contains("word") || p.Contains("write") || p.Contains("docx") || p.Contains("article"))
            return "wordspark";
        if (p.Contains("presentation") || p.Contains("deck") || p.Contains("slide") || p.Contains("powerpoint") || p.Contains("pitch"))
            return "deckspark";

        // Default to PhotoSpark for raster/image tasks
        return "photospark";
    }

    /// <summary>
    /// Routes the task to the most effective AI model based on required modalities.
    /// </summary>
    public string RouteModel(string applicationId, string prompt)
    {
        if (_currentModel != "Auto (Smart Creative Router)" && !string.IsNullOrEmpty(_currentModel))
        {
            return _currentModel;
        }

        if (CreativeAppRegistry.TryGetApplication(applicationId, out var app))
        {
            return app.RecommendedModel;
        }

        return "Gemini 2.5 Pro Vision";
    }

    /// <summary>
    /// Resolves the best professional skill from the 240 skills library matching the request.
    /// </summary>
    public CreativeSkillEntry ResolveSkill(string applicationId, string prompt)
    {
        var matches = CreativeSkillRegistry.Instance.SearchSkills(prompt, applicationId: applicationId).ToList();
        if (matches.Count > 0)
        {
            return matches[0];
        }

        // Fallback to any skill in this app
        var appSkills = CreativeSkillRegistry.Instance.SearchSkills(applicationId: applicationId).ToList();
        if (appSkills.Count > 0)
        {
            return appSkills[0];
        }

        // Fallback to first skill
        return CreativeSkillRegistry.Instance.AllSkills[0];
    }

    /// <summary>
    /// Dispatches and processes an autonomous creative request through the 13-stage workflow.
    /// </summary>
    public async Task<CreativeAgentResult> ExecutePromptAsync(
        string prompt,
        string? targetApplicationId = null,
        CancellationToken cancellationToken = default)
    {
        var appId = targetApplicationId ?? ClassifyIntent(prompt);
        CreativeAppRegistry.TryGetApplication(appId, out var app);
        var appName = app?.DisplayName ?? appId;

        var selectedModel = RouteModel(appId, prompt);
        var matchedSkill = ResolveSkill(appId, prompt);
        matchedSkill.ExecutionCount++;

        var taskId = Guid.NewGuid().ToString("N")[..8];
        var result = new CreativeAgentResult
        {
            TaskId = taskId,
            TargetApplication = appName,
            SelectedModel = selectedModel,
            MatchedSkillId = matchedSkill.Id,
            State = CreativeAgentExecutionState.Planning,
            ResponseText = ""
        };

        // Determine required permission tier
        var p = prompt.ToLowerInvariant();
        bool isDestructive = p.Contains("delete") || p.Contains("overwrite") || p.Contains("replace all") || p.Contains("export over");
        bool isExternal = p.Contains("upload") || p.Contains("publish") || p.Contains("share");

        CreativePermissionTier tier = isExternal ? CreativePermissionTier.Tier4_External :
                                      isDestructive ? CreativePermissionTier.Tier3_HighImpact :
                                      p.Contains("inspect") || p.Contains("analyze") ? CreativePermissionTier.Tier1_ReadOnly :
                                      CreativePermissionTier.Tier2_Reversible;

        if (tier >= CreativePermissionTier.Tier3_HighImpact)
        {
            _pendingApprovals[taskId] = (prompt, appId, matchedSkill, selectedModel);
            result.State = CreativeAgentExecutionState.WaitingForApproval;
            result.RequiresApproval = true;
            result.ApprovalPrompt = $"High-impact operation detected: {prompt}. Do you authorize {appName} to execute this action?";
            result.ResponseText = $"I have formulated an execution plan for **{appName}** leveraging skill `{matchedSkill.Name}`.\n\n" +
                                  $"> [!WARNING]\n" +
                                  $"> This operation belongs to **{tier}** and requires your explicit approval before modifying files.\n\n" +
                                  $"**Proposed Steps:**\n" +
                                  $"1. Inspect active document state.\n" +
                                  $"2. Execute `{matchedSkill.SkillId}` workflow.\n" +
                                  $"3. Commit output changes to project.";
            return result;
        }

        // Execute workflow cleanly through ISparkInferenceEngine + CreativeMcpGateway
        result.State = CreativeAgentExecutionState.Executing;
        return await ExecuteApprovedPlanAsync(result, prompt, appId, app, matchedSkill, selectedModel, tier, approvedByUser: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CreativeAgentResult> ApprovePendingTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (!_pendingApprovals.TryRemove(taskId, out var pending))
            throw new KeyNotFoundException($"No pending approval task '{taskId}' found.");

        CreativeAppRegistry.TryGetApplication(pending.AppId, out var app);
        var result = new CreativeAgentResult
        {
            TaskId = taskId,
            TargetApplication = app?.DisplayName ?? pending.AppId,
            SelectedModel = pending.Model,
            MatchedSkillId = pending.Skill.Id,
            State = CreativeAgentExecutionState.Executing,
            ResponseText = string.Empty
        };

        return await ExecuteApprovedPlanAsync(result, pending.Prompt, pending.AppId, app, pending.Skill, pending.Model, CreativePermissionTier.Tier3_HighImpact, approvedByUser: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<CreativeAgentResult> ExecuteApprovedPlanAsync(
        CreativeAgentResult result,
        string prompt,
        string appId,
        CreativeAppDescriptor? app,
        CreativeSkillEntry matchedSkill,
        string selectedModel,
        CreativePermissionTier tier,
        bool approvedByUser,
        CancellationToken cancellationToken)
    {
        var appName = app?.DisplayName ?? appId;
        var opName = $"{appId}.{matchedSkill.SkillId}";
        result.OperationsExecuted.Add(opName);

        string generatedContent = string.Empty;
        string effectiveModel = selectedModel;
        bool succeeded = false;

        try
        {
            var mcpRes = await CreativeMcpGateway.Instance.InvokeToolAsync(
                $"{appId}_modify_element",
                new Dictionary<string, object?> { ["prompt"] = prompt, ["skill"] = matchedSkill.SkillId },
                cancellationToken).ConfigureAwait(false);

            var engine = _inferenceEngine ?? new SparkInferenceEngine();
            var requestedModel = !string.IsNullOrWhiteSpace(_currentModel) && !_currentModel.StartsWith("Auto", StringComparison.OrdinalIgnoreCase)
                ? _currentModel
                : null;

            var systemPrompt = $"You are SPARK {appName} AI specialized in {app?.PrimaryCapability ?? "creative design"}. " +
                               $"Execute creative skill '{matchedSkill.Name}' ({matchedSkill.CategoryTitle}). " +
                               $"Produce clean vector/SVG geometry or structured design edits directly fulfilling the prompt.";

            var response = await engine.CompleteChatAsync(new SparkInferenceRequest
            {
                ModelId = requestedModel,
                SystemPrompt = systemPrompt,
                Messages = [new SparkInferenceMessage("user", prompt)]
            }, cancellationToken).ConfigureAwait(false);

            if (response.Success && !string.IsNullOrWhiteSpace(response.Content))
            {
                generatedContent = response.Content.Trim();
                effectiveModel = !string.IsNullOrWhiteSpace(response.ModelUsed) ? response.ModelUsed : requestedModel ?? selectedModel;
                succeeded = true;
            }
            else
            {
                generatedContent = response.ErrorMessage ?? "Model returned empty output. Check configured model provider in Settings -> Default Model.";
            }
        }
        catch (Exception ex)
        {
            generatedContent = $"Creative inference unavailable ({ex.Message}). Configure a Cloud or Local AI provider in Settings.";
            succeeded = false;
        }

        var audit = new CreativeAuditRecord
        {
            StepId = Guid.NewGuid().ToString("N")[..6],
            ApplicationId = appId,
            OperationName = opName,
            Tier = tier,
            Summary = $"Applied skill '{matchedSkill.Name}' with prompt: \"{prompt}\"",
            ApprovedByUser = approvedByUser,
            Success = succeeded,
            ErrorMessage = succeeded ? null : generatedContent
        };
        _auditLog.Add(audit);
        result.AuditHistory.Add(audit);

        result.State = succeeded ? CreativeAgentExecutionState.Completed : CreativeAgentExecutionState.Failed;
        result.ResponseText = succeeded
            ? $"### Execution Complete: {appName}\n\n" +
              $"**Applied Skill**: `{matchedSkill.Name}` ({matchedSkill.CategoryTitle})\n" +
              $"**Model Engine**: `{effectiveModel}`\n" +
              $"**Safety Tier**: `{tier}` (Authorized)\n\n" +
              $"{generatedContent}"
            : $"### Execution Blocked / Model Unavailable: {appName}\n\n{generatedContent}";

        return result;
    }
}
