using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.CliIntelligence;

/// <summary>
/// Asynchronous OS binary and isolated-venv prober for CLI Hub harnesses.
/// Checks PATH / where.exe, Windows App Paths registry, and %LocalAppData%\SPARK\cli-harnesses.
/// Never fakes installation status.
/// </summary>
public static class CliCatalogProber
{
    public static string DefaultHarnessesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SPARK",
        "cli-harnesses");

    public static async Task<IReadOnlyList<CliHarnessEntry>> ProbeAllAsync(
        IEnumerable<CliHarnessEntry> entries,
        string? customHarnessesRoot = null,
        bool queryVersion = false,
        CancellationToken ct = default)
    {
        var harnessRoot = customHarnessesRoot ?? DefaultHarnessesRoot;
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var probed = new List<CliHarnessEntry>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var clone = await ProbeSingleAsync(entry, pathDirs, harnessRoot, queryVersion, ct).ConfigureAwait(false);
            probed.Add(clone);
        }

        return probed;
    }

    public static async Task<CliHarnessEntry> ProbeSingleAsync(
        CliHarnessEntry entry,
        string[]? pathDirs = null,
        string? customHarnessesRoot = null,
        bool queryVersion = true,
        CancellationToken ct = default)
    {
        var harnessRoot = customHarnessesRoot ?? DefaultHarnessesRoot;
        pathDirs ??= (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        var clone = entry with { };
        if (!clone.IsSupportedOnCurrentOs)
        {
            clone.IsInstalled = false;
            clone.DetectedExecutablePath = null;
            clone.DetectedVersion = null;
            clone.TargetAppInstalled = false;
            return clone;
        }

        // 1. Check %LocalAppData%\SPARK\cli-harnesses\<app>\ (.venv/Scripts/<entry>.exe or run.py or SKILL.md)
        var detectedPath = FindInLocalHarnessRoot(harnessRoot, clone.Name, clone.EntryPoint);

        // 2. Check PATH / where.exe
        if (detectedPath == null && !string.IsNullOrWhiteSpace(clone.EntryPoint))
        {
            detectedPath = FindExecutableInPathDirs(pathDirs, clone.EntryPoint);
        }

        // 3. Check Windows App Paths Registry for target application / entrypoint
        if (detectedPath == null && OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(clone.EntryPoint))
        {
            detectedPath = FindInWindowsAppPaths(clone.EntryPoint);
        }

        // Probe whether underlying target binary (e.g. blender, git, obs64, inkscape, krita) exists on host
        clone.TargetAppInstalled = !string.IsNullOrWhiteSpace(clone.Name) &&
            (FindExecutableInPathDirs(pathDirs, clone.Name) != null ||
             (OperatingSystem.IsWindows() && FindInWindowsAppPaths(clone.Name) != null));

        if (!string.IsNullOrEmpty(detectedPath))
        {
            clone.IsInstalled = true;
            clone.DetectedExecutablePath = detectedPath;
            if (queryVersion)
            {
                clone.DetectedVersion = await TryReadVersionAsync(detectedPath, ct).ConfigureAwait(false);
            }
        }
        else
        {
            clone.IsInstalled = false;
            clone.DetectedExecutablePath = null;
            clone.DetectedVersion = null;
        }

        return clone;
    }

    private static string? FindInLocalHarnessRoot(string harnessRoot, string appName, string entryPoint)
    {
        if (string.IsNullOrWhiteSpace(harnessRoot) || !Directory.Exists(harnessRoot))
            return null;

        var appDir = Path.Combine(harnessRoot, appName);
        if (!Directory.Exists(appDir))
            return null;

        string[] candidates = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(appDir, ".venv", "Scripts", $"{entryPoint}.exe"),
                Path.Combine(appDir, ".venv", "Scripts", $"{entryPoint}.cmd"),
                Path.Combine(appDir, ".venv", "Scripts", "python.exe"),
                Path.Combine(appDir, $"{entryPoint}.cmd"),
                Path.Combine(appDir, "cli.py")
            }
            : new[]
            {
                Path.Combine(appDir, ".venv", "bin", entryPoint),
                Path.Combine(appDir, ".venv", "bin", "python"),
                Path.Combine(appDir, "cli.py")
            };

        foreach (var c in candidates)
        {
            if (File.Exists(c) && File.Exists(Path.Combine(appDir, "SKILL.md")))
                return c;
        }
        return null;
    }

    private static string? FindExecutableInPathDirs(string[] pathDirs, string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName)) return null;

        var exts = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };

        foreach (var dir in pathDirs)
        {
            var trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(trimmed, exeName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? exeName : exeName + ext);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? FindInWindowsAppPaths(string appName)
    {
        var exe = appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? appName : appName + ".exe";
        string subKey = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exe}";

        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                var val = key?.GetValue(null)?.ToString()?.Trim('"');
                if (!string.IsNullOrWhiteSpace(val) && File.Exists(val))
                    return val;
            }
            catch { }
        }
        return null;
    }

    private static async Task<string?> TryReadVersionAsync(string exePath, CancellationToken ct)
    {
        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) &&
            OperatingSystem.IsWindows())
        {
            return null;
        }

        using var job = new WindowsJobObject();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        try
        {
            if (!process.Start()) return null;
            job.AssignProcess(process);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var outText = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            if (process.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText) && outText.Length <= 48)
                return outText.Trim();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
        return null;
    }
}
