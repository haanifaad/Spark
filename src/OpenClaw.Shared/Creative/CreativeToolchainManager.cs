using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Creative;

public enum CreativeAppAvailability
{
    NotInstalled,
    CliReady,
    FullStudioReady,
    CorruptHash
}

public sealed record CreativeAppProbeResult(
    string SparkAppId,
    string CrateName,
    CreativeAppAvailability Availability,
    string? CliExePath,
    string? StudioExePath,
    string? WebWasmDir,
    string? Sha256,
    bool SupportsControlTcp,
    bool SupportsWebWasm);

public sealed record CreativeStageProgress(
    string SparkAppId,
    bool Success,
    CreativeAppAvailability Availability,
    string Message,
    string? StagedDirectory = null);

public sealed class CreativeToolchainMissingException : InvalidOperationException
{
    public string SparkAppId { get; }

    public CreativeToolchainMissingException(string sparkAppId, string message)
        : base(message)
    {
        SparkAppId = sparkAppId;
    }
}

public interface ICreativeToolchainManager
{
    Task<IReadOnlyList<CreativeAppProbeResult>> ProbeAllAsync(CancellationToken ct = default);
    Task<CreativeAppProbeResult> ProbeAppAsync(string sparkAppId, CancellationToken ct = default);
    Task<CreativeStageProgress> StageModuleAsync(string sparkAppId, bool includeDesktopAndWeb, IProgress<double>? progress = null, CancellationToken ct = default);
}

/// <summary>
/// Honest disk &amp; SHA-256 probe and clean-brand staging coordinator for the 16 SPARK ArtCraft modules
/// stored under <c>%LocalAppData%\SPARK\creative-tools\&lt;crate&gt;\</c>.
/// </summary>
public sealed class CreativeToolchainManager : ICreativeToolchainManager
{
    private readonly string _stagingRoot;
    private readonly IReadOnlyDictionary<string, string>? _expectedSha256ByBinaryName;

    public string StagingRoot => _stagingRoot;

    public CreativeToolchainManager(
        string? stagingRoot = null,
        IReadOnlyDictionary<string, string>? expectedSha256ByBinaryName = null)
    {
        _stagingRoot = string.IsNullOrWhiteSpace(stagingRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SPARK",
                "creative-tools")
            : stagingRoot;
        _expectedSha256ByBinaryName = expectedSha256ByBinaryName;
    }

    public async Task<IReadOnlyList<CreativeAppProbeResult>> ProbeAllAsync(CancellationToken ct = default)
    {
        var results = new List<CreativeAppProbeResult>(CreativeAppRegistry.AllApplications.Count);
        foreach (var app in CreativeAppRegistry.AllApplications)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(await ProbeAppAsync(app.ApplicationId, ct).ConfigureAwait(false));
        }
        return results;
    }

    public Task<CreativeAppProbeResult> ProbeAppAsync(string sparkAppId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var app = CreativeAppRegistry.GetApplication(sparkAppId);
        var crateName = app.RelativeSourcePath;
        var adapter = ArtCraftMcpAdapterMap.GetAdapter(app.ApplicationId);

        string[] rootsToScan =
        [
            Path.Combine(_stagingRoot, crateName),
            Path.Combine(_stagingRoot, app.ApplicationId),
            Path.Combine(CreativeAppRegistry.ExtractedRoot, crateName, "target", "release")
        ];

        string? cliPath = FindFirstFile(rootsToScan, app.CliExecutableName);
        string? studioPath = !string.Equals(app.BinaryExecutableName, app.CliExecutableName, StringComparison.OrdinalIgnoreCase)
            ? FindFirstFile(rootsToScan, app.BinaryExecutableName)
            : null;

        string? webDir = null;
        foreach (var r in rootsToScan)
        {
            var candidate = Path.Combine(r, $"{crateName}-web");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "index.html")))
            {
                webDir = candidate;
                break;
            }
        }

        string? primaryExe = cliPath ?? studioPath;
        string? actualHash = primaryExe != null && File.Exists(primaryExe) ? ComputeSha256Hex(primaryExe) : null;

        var availability = CreativeAppAvailability.NotInstalled;
        if (primaryExe != null && actualHash != null)
        {
            if (IsChecksumMismatched(primaryExe, actualHash))
            {
                availability = CreativeAppAvailability.CorruptHash;
            }
            else if (studioPath != null)
            {
                availability = CreativeAppAvailability.FullStudioReady;
            }
            else
            {
                availability = CreativeAppAvailability.CliReady;
            }
        }

        return Task.FromResult(new CreativeAppProbeResult(
            SparkAppId: app.ApplicationId,
            CrateName: crateName,
            Availability: availability,
            CliExePath: cliPath,
            StudioExePath: studioPath,
            WebWasmDir: webDir,
            Sha256: actualHash,
            SupportsControlTcp: adapter.SupportsControlTcp,
            SupportsWebWasm: adapter.SupportsWebWasm));
    }

    public async Task<CreativeStageProgress> StageModuleAsync(
        string sparkAppId,
        bool includeDesktopAndWeb,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var probe = await ProbeAppAsync(sparkAppId, ct).ConfigureAwait(false);
        if (probe.Availability is CreativeAppAvailability.CliReady or CreativeAppAvailability.FullStudioReady)
        {
            progress?.Report(1.0);
            return new CreativeStageProgress(sparkAppId, true, probe.Availability,
                $"Module '{probe.CrateName}' is already staged ({probe.Availability}).",
                Path.GetDirectoryName(probe.CliExePath ?? probe.StudioExePath));
        }

        var targetDir = Path.Combine(_stagingRoot, probe.CrateName);
        Directory.CreateDirectory(targetDir);
        progress?.Report(0.25);

        // Locate Stage-ArtCraftToolchain.ps1 in repo scripts folder
        var scriptPath = ResolveStagingScriptPath();
        if (scriptPath == null)
        {
            return new CreativeStageProgress(sparkAppId, false, probe.Availability,
                $"Toolchain for '{probe.CrateName}' is not installed in '{targetDir}', and Stage-ArtCraftToolchain.ps1 was not found.");
        }

        var sourceDir = Path.Combine(CreativeAppRegistry.CraftArchivesRoot, probe.CrateName);
        if (!Directory.Exists(sourceDir))
        {
            return new CreativeStageProgress(sparkAppId, false, probe.Availability,
                $"Source repository folder '{sourceDir}' is missing. Please stage clean ArtCraft toolchain externally into '{targetDir}'.");
        }

        return new CreativeStageProgress(
            sparkAppId,
            false,
            CreativeAppAvailability.NotInstalled,
            $"Run '{scriptPath} -Crate {probe.CrateName} -StagingRoot \"{_stagingRoot}\"{(includeDesktopAndWeb ? " -IncludeWeb" : "")}' with Rust toolchain to compile and stage '{probe.CrateName}'.",
            targetDir);
    }

    private static string? FindFirstFile(string[] roots, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string[] candidates =
            [
                Path.Combine(root, fileName),
                Path.Combine(root, "bin", fileName),
                Path.Combine(root, "target", "release", fileName)
            ];
            foreach (var c in candidates)
            {
                if (File.Exists(c)) return c;
            }
        }
        return null;
    }

    private bool IsChecksumMismatched(string filePath, string actualHash)
    {
        var fileName = Path.GetFileName(filePath);
        if (_expectedSha256ByBinaryName != null &&
            _expectedSha256ByBinaryName.TryGetValue(fileName, out var expected) &&
            !string.Equals(expected, actualHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var sidecar = filePath + ".sha256";
        if (File.Exists(sidecar))
        {
            var sidecarExpected = File.ReadAllText(sidecar).Trim().Split(' ', '\t', '\r', '\n')[0];
            if (!string.IsNullOrWhiteSpace(sidecarExpected) &&
                !string.Equals(sidecarExpected, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string? ResolveStagingScriptPath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "scripts", "Stage-ArtCraftToolchain.ps1"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "..", "scripts", "Stage-ArtCraftToolchain.ps1")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "scripts", "Stage-ArtCraftToolchain.ps1")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "scripts", "Stage-ArtCraftToolchain.ps1"))
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}
