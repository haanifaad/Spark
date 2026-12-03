using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Coding.CliIntelligence;

/// <summary>
/// Safety classification tier for CLI command execution.
/// </summary>
public enum CliCommandSafetyTier
{
    Tier1_ReadOnly = 1,
    Tier2_SafeModification = 2,
    Tier3_DestructiveOperation = 3
}

/// <summary>
/// Real probed installation and OS-support status of a CLI Hub harness.
/// </summary>
public enum CliHarnessStatus
{
    NotInstalled,
    Installed,
    GenerateHarnessAvailable,
    UnsupportedOnCurrentOs
}

/// <summary>
/// Seven phases of the HKUDS/CLI-Anything harness generation methodology.
/// </summary>
public enum CliGenerationPhase
{
    Phase1_AnalyzeTarget = 1,
    Phase2_ArchitectureDesign = 2,
    Phase3_ImplementHarness = 3,
    Phase4_WriteTestPlan = 4,
    Phase5_VerifyTestsAndBandit = 5,
    Phase6_GenerateSkillMd = 6,
    Phase7_RegisterTools = 7
}

public enum CliGenerationStatus
{
    Succeeded,
    VerificationFailed,
    SecurityAuditFailed,
    Failed
}

/// <summary>
/// Definition of a software CLI harness in the SPARK CLI Anything hub.
/// Defaults to honest NotInstalled until verified on disk / PATH / Registry / venv.
/// </summary>
public sealed record CliHarnessEntry
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; } // e.g. "devops", "database", "3d", "media", "system"
    public required string Description { get; init; }
    public string Requires { get; init; } = "None";
    public string? InstallCmd { get; init; }
    public required string EntryPoint { get; init; }
    public string? SkillPath { get; init; }
    public string? Homepage { get; init; }
    public string Version { get; init; } = "1.0.0";
    public IReadOnlyList<string> MatrixTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SupportedPlatforms { get; init; } = new[] { "Windows", "macOS", "Linux" };

    public bool IsInstalled { get; set; }
    public string? DetectedVersion { get; set; }
    public string? DetectedExecutablePath { get; set; }
    public bool TargetAppInstalled { get; set; }

    public bool IsSupportedOnCurrentOs
    {
        get
        {
            if (SupportedPlatforms.Count == 0) return true;
            if (OperatingSystem.IsWindows())
                return ContainsIgnoreCase(SupportedPlatforms, "Windows");
            if (OperatingSystem.IsMacOS())
                return ContainsIgnoreCase(SupportedPlatforms, "macOS");
            if (OperatingSystem.IsLinux())
                return ContainsIgnoreCase(SupportedPlatforms, "Linux");
            return true;
        }
    }

    public CliHarnessStatus Status =>
        !IsSupportedOnCurrentOs ? CliHarnessStatus.UnsupportedOnCurrentOs :
        IsInstalled ? CliHarnessStatus.Installed :
        TargetAppInstalled ? CliHarnessStatus.GenerateHarnessAvailable :
        CliHarnessStatus.NotInstalled;

    public string StatusBadgeText => Status switch
    {
        CliHarnessStatus.Installed => string.IsNullOrWhiteSpace(DetectedVersion)
            ? "Installed"
            : $"Installed {DetectedVersion}",
        CliHarnessStatus.GenerateHarnessAvailable => "Generate Harness",
        CliHarnessStatus.UnsupportedOnCurrentOs => OperatingSystem.IsWindows()
            ? "Unsupported on Windows"
            : "Unsupported OS",
        _ => "Not Installed"
    };

    private static bool ContainsIgnoreCase(IReadOnlyList<string> list, string target)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], target, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Capability-based workflow matrix grouping multiple CLI harnesses.
/// </summary>
public sealed record CliMatrixEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Category { get; init; }
    public IReadOnlyList<string> Clis { get; init; } = Array.Empty<string>();
}

/// <summary>
/// An auditable record of an executed or proposed CLI command.
/// </summary>
public sealed record CliExecutionRecord
{
    public required string Id { get; init; }
    public required string Command { get; init; }
    public required string WorkingDirectory { get; init; }
    public CliCommandSafetyTier SafetyTier { get; init; } = CliCommandSafetyTier.Tier1_ReadOnly;
    public bool RequiresApproval => SafetyTier == CliCommandSafetyTier.Tier3_DestructiveOperation;
    public bool ApprovedByUser { get; set; } = true;
    public int ExitCode { get; set; }
    public string StandardOutput { get; set; } = string.Empty;
    public string StandardError { get; set; } = string.Empty;
    public double WallTimeSeconds { get; set; }
    public DateTimeOffset ExecutedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool IsSuccess => ExitCode == 0;
}

public sealed record CliGenerationRequest(
    string TargetAppName,
    string? TargetRepoOrBinaryPath = null,
    string? TargetOsPlatform = null,
    bool RunBanditSecurityCheck = true,
    string? HarnessOutputRoot = null,
    bool InstallIntoVenv = true);

public sealed record CliGenerationPhaseEvent(
    CliGenerationPhase Phase,
    string Message,
    double ProgressPercent);

public sealed record CliHarnessBuildResult(
    bool Success,
    string AppName,
    CliGenerationStatus Status,
    string HarnessDirectory,
    string? SkillMdPath = null,
    string? EntryPointPath = null,
    string? BanditReportJson = null,
    string? ErrorMessage = null,
    IReadOnlyList<SparkToolMetadata>? RegisteredTools = null);

public interface ICliHarnessGenerator
{
    Task<CliHarnessBuildResult> GenerateHarnessAsync(
        CliGenerationRequest req,
        IProgress<CliGenerationPhaseEvent>? progress = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<SparkToolMetadata>> RefreshInstalledHarnessToolsAsync(CancellationToken ct = default);
}
