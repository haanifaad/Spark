using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Creative;

/// <summary>
/// Result of an application launch or inspection operation.
/// </summary>
public sealed record CreativeLaunchResult
{
    public required bool Success { get; init; }
    public required string ApplicationId { get; init; }
    public required string DisplayName { get; init; }
    public int? ProcessId { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? ExecutablePath { get; init; }
    public string? Message { get; init; }
    public bool IsManualEditingMode { get; init; }
    public bool IsIntegratedWorkspace { get; init; }
    public DateTime LaunchedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Manages the process and project lifecycles for all 16 applications in SPARK Creativity Mode.
/// </summary>
public sealed class CreativeLifecycleManager
{
    private static readonly Lazy<CreativeLifecycleManager> s_instance = new(() => new CreativeLifecycleManager());
    public static CreativeLifecycleManager Instance => s_instance.Value;

    private readonly ConcurrentDictionary<string, Process> _runningProcesses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, WindowsJobObject> _processJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _activeProjectStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly CreativeToolchainManager _toolchain;

    public CreativeLifecycleManager(CreativeToolchainManager? toolchain = null)
    {
        _toolchain = toolchain ?? new CreativeToolchainManager();
    }

    public event Action<string, int>? ProcessStarted;
    public event Action<string, int, int>? ProcessExited;

    public bool IsApplicationRunning(string applicationId)
    {
        if (_runningProcesses.TryGetValue(applicationId, out var proc))
        {
            try
            {
                if (!proc.HasExited) return true;
                _runningProcesses.TryRemove(applicationId, out _);
            }
            catch
            {
                _runningProcesses.TryRemove(applicationId, out _);
            }
        }
        return false;
    }

    public Process? GetRunningProcess(string applicationId)
    {
        if (_runningProcesses.TryGetValue(applicationId, out var proc) && !proc.HasExited)
        {
            return proc;
        }
        return null;
    }

    public string ResolveApplicationSourcePath(string applicationId)
    {
        if (CreativeAppRegistry.TryGetApplication(applicationId, out var app))
        {
            var baseDir = AppContext.BaseDirectory;
            string[] candidateBases =
            [
                Path.Combine(baseDir, "Creative", "Apps"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "src", "OpenClaw.Shared", "Creative")),
                Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "src", "OpenClaw.Shared", "Creative")),
                CreativeAppRegistry.ExtractedRoot,
                CreativeAppRegistry.CraftArchivesRoot
            ];

            string[] candidateSubDirs =
            [
                app.RelativeSourcePath,
                app.UpstreamName.ToLowerInvariant(),
                app.RelativeSourcePath.Replace("-main", string.Empty)
            ];

            foreach (var bDir in candidateBases)
            {
                if (!Directory.Exists(bDir)) continue;
                foreach (var sub in candidateSubDirs)
                {
                    var p = Path.Combine(bDir, sub);
                    if (Directory.Exists(p)) return p;
                }
            }
        }
        return string.Empty;
    }

    public string? ResolveExecutablePath(string applicationId, bool preferCli = false)
    {
        if (!CreativeAppRegistry.TryGetApplication(applicationId, out var app))
        {
            return null;
        }

        var probe = _toolchain.ProbeAppAsync(app.ApplicationId).GetAwaiter().GetResult();
        var stagedPath = preferCli ? probe.CliExePath : probe.StudioExePath;
        if (!string.IsNullOrEmpty(stagedPath) && File.Exists(stagedPath))
            return stagedPath;

        var sourceDir = ResolveApplicationSourcePath(applicationId);
        if (string.IsNullOrEmpty(sourceDir))
        {
            return null;
        }

        var exeName = preferCli ? app.CliExecutableName : app.BinaryExecutableName;

        // Check target/release or target/debug
        string[] candidates =
        [
            Path.Combine(sourceDir, "target", "release", exeName),
            Path.Combine(sourceDir, "target", "debug", exeName),
            Path.Combine(sourceDir, "bin", exeName),
            Path.Combine(sourceDir, exeName)
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path) && !string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        return null;
    }

    public async Task<CreativeLaunchResult> LaunchApplicationOrThrowAsync(
        string applicationId,
        string? projectPath = null,
        bool isManualEditing = true,
        CancellationToken cancellationToken = default)
    {
        var result = await LaunchApplicationAsync(applicationId, projectPath, isManualEditing, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new CreativeToolchainMissingException(applicationId, result.Message ?? $"Toolchain for '{applicationId}' is not installed.");
        }
        return result;
    }

    /// <summary>
    /// Launches an application in Manual Editing mode or integrated mode.
    /// Preserves current project state, opens the native window, and registers the process.
    /// </summary>
    public async Task<CreativeLaunchResult> LaunchApplicationAsync(
        string applicationId,
        string? projectPath = null,
        bool isManualEditing = true,
        CancellationToken cancellationToken = default)
    {
        if (!CreativeAppRegistry.TryGetApplication(applicationId, out var app))
        {
            return new CreativeLaunchResult
            {
                Success = false,
                ApplicationId = applicationId,
                DisplayName = applicationId,
                Message = $"Application '{applicationId}' is not registered in SPARK."
            };
        }

        // Avoid opening duplicate instances unnecessarily
        if (IsApplicationRunning(applicationId))
        {
            var running = _runningProcesses[applicationId];
            return new CreativeLaunchResult
            {
                Success = true,
                ApplicationId = applicationId,
                DisplayName = app.DisplayName,
                ProcessId = running.Id,
                IsManualEditingMode = isManualEditing,
                Message = $"Application '{app.DisplayName}' is already active (PID: {running.Id})."
            };
        }

        var sourcePath = ResolveApplicationSourcePath(applicationId);
        var exePath = ResolveExecutablePath(applicationId, preferCli: false);

        // Record active project state
        if (!string.IsNullOrEmpty(projectPath))
        {
            _activeProjectStates[applicationId] = projectPath;
        }

        try
        {
            if (!string.IsNullOrEmpty(exePath) &&
                File.Exists(exePath) &&
                !string.Equals(Path.GetFileName(exePath), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Directory.Exists(sourcePath) ? sourcePath : Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
                    UseShellExecute = false
                };

                if (!string.IsNullOrEmpty(projectPath))
                {
                    startInfo.ArgumentList.Add(projectPath);
                }

                var process = Process.Start(startInfo);
                if (process != null)
                {
                    var job = new WindowsJobObject();
                    try { job.AssignProcess(process); } catch { }
                    _processJobs[applicationId] = job;
                    _runningProcesses[applicationId] = process;
                    app.ActiveProcessId = process.Id;
                    app.RunningProcessName = process.ProcessName;

                    process.EnableRaisingEvents = true;
                    process.Exited += (s, e) =>
                    {
                        var exitCode = -1;
                        try { exitCode = process.ExitCode; } catch { }
                        _runningProcesses.TryRemove(applicationId, out _);
                        if (_processJobs.TryRemove(applicationId, out var doneJob))
                        {
                            try { doneJob.Dispose(); } catch { }
                        }
                        app.ActiveProcessId = null;
                        app.RunningProcessName = null;
                        ProcessExited?.Invoke(applicationId, process.Id, exitCode);
                    };

                    ProcessStarted?.Invoke(applicationId, process.Id);

                    return new CreativeLaunchResult
                    {
                        Success = true,
                        ApplicationId = applicationId,
                        DisplayName = app.DisplayName,
                        ProcessId = process.Id,
                        ExecutablePath = startInfo.FileName,
                        WorkingDirectory = startInfo.WorkingDirectory,
                        IsManualEditingMode = isManualEditing,
                        IsIntegratedWorkspace = false,
                        Message = $"Launched {app.DisplayName} native window successfully (PID: {process.Id})."
                    };
                }
            }

            // Fail honestly when compiled binary is missing rather than faking Success = true
            return new CreativeLaunchResult
            {
                Success = false,
                ApplicationId = applicationId,
                DisplayName = app.DisplayName,
                ProcessId = null,
                ExecutablePath = null,
                WorkingDirectory = Directory.Exists(sourcePath) ? sourcePath : AppContext.BaseDirectory,
                IsManualEditingMode = isManualEditing,
                IsIntegratedWorkspace = false,
                Message = $"{app.DisplayName} native studio binary ({app.BinaryExecutableName}) is not installed. Stage via Stage-ArtCraftToolchain.ps1 or edit layers directly in the SPARK canvas."
            };
        }
        catch (Exception ex)
        {
            return new CreativeLaunchResult
            {
                Success = false,
                ApplicationId = applicationId,
                DisplayName = app.DisplayName,
                Message = $"Failed to launch {app.DisplayName}: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Terminates an active creative application process.
    /// </summary>
    public bool TerminateApplication(string applicationId)
    {
        if (_processJobs.TryRemove(applicationId, out var job))
        {
            try { job.Dispose(); } catch { }
        }
        if (_runningProcesses.TryRemove(applicationId, out var proc))
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Performs an honest health check on the specified creative application.
    /// </summary>
    public Dictionary<string, object> PerformHealthCheck(string applicationId)
    {
        var result = new Dictionary<string, object>();
        if (!CreativeAppRegistry.TryGetApplication(applicationId, out var app))
        {
            result["status"] = "NotRegistered";
            return result;
        }

        var sourcePath = ResolveApplicationSourcePath(applicationId);
        var sourceExists = Directory.Exists(sourcePath);
        var binaryPath = ResolveExecutablePath(applicationId, preferCli: false);
        var binaryExists = File.Exists(binaryPath);
        var isRunning = IsApplicationRunning(applicationId);

        result["applicationId"] = app.ApplicationId;
        result["displayName"] = app.DisplayName;
        result["status"] = app.Status.ToString();
        result["sourceExists"] = sourceExists;
        result["sourcePath"] = sourcePath;
        result["binaryExists"] = binaryExists;
        result["binaryPath"] = binaryPath ?? "None";
        result["isRunning"] = isRunning;
        result["processId"] = isRunning ? _runningProcesses[applicationId].Id : 0;
        result["interfaces"] = app.SupportedInterfaces;

        return result;
    }
}
