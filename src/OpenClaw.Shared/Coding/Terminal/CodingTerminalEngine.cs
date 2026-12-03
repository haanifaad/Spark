using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Models;
using OpenClaw.Shared.ExecApprovals;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.Coding.Terminal;

/// <summary>
/// Persistent ConPTY-backed terminal execution engine for SPARK Coding Division.
/// Replaces blocking cmd.exe /c per-call spawning with persistent Win32 ConPTY + Job Objects,
/// WindowsSafetyFloor / ExecApprovals / HMAC pre-exec gating, 4 MiB VT ring buffer,
/// and secret redaction.
/// </summary>
public sealed class CodingTerminalEngine : IAsyncDisposable
{
    private readonly string _workspaceRoot;
    private readonly IConPtySessionManager _conPtyManager;
    private readonly bool _ownsConPtyManager;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    private string _currentWorkingDirectory;
    private string? _defaultSessionId;
    private CancellationTokenSource? _activeRunCts;
    private bool _disposed;

    public const int DefaultTimeoutSeconds = 120;
    public const int MaxOutputLength = 30000;

    public string WorkspaceRoot => _workspaceRoot;
    public string WorkingDirectory => _currentWorkingDirectory;
    public string CurrentWorkingDirectory => _currentWorkingDirectory;
    public IConPtySessionManager ConPty => _conPtyManager;
    public string? ActiveSessionId => _defaultSessionId;

    public bool IsProcessRunning
    {
        get
        {
            if (_activeRunCts is { IsCancellationRequested: false })
                return true;
            if (_defaultSessionId != null)
            {
                var s = _conPtyManager.GetSession(_defaultSessionId);
                return s is { State: PtySessionState.Running };
            }
            return false;
        }
    }

    public event Action<string, bool>? OutputLineReceived;

    public CodingTerminalEngine(
        string workspaceRoot,
        IConPtySessionManager? conPtyManager = null,
        HmacApprovalGuard? hmacGuard = null,
        IExecApprovalV2Handler? execApprovals = null,
        Func<string, string, CancellationToken, Task<ConPtyPreExecDecision>>? preExecPolicyEvaluator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _currentWorkingDirectory = _workspaceRoot;

        if (conPtyManager != null)
        {
            _conPtyManager = conPtyManager;
            _ownsConPtyManager = false;
        }
        else
        {
            _conPtyManager = new Win32ConPtySessionManager(hmacGuard, execApprovals, preExecPolicyEvaluator);
            _ownsConPtyManager = true;
        }

        _conPtyManager.OutputReceived += OnConPtyOutputReceived;
    }

    private void OnConPtyOutputReceived(string sessionId, string ansiText)
    {
        if (_defaultSessionId == null || string.Equals(sessionId, _defaultSessionId, StringComparison.Ordinal))
        {
            var clean = RedactSecrets(VtOutputRingBuffer.StripAnsi(ansiText));
            if (!string.IsNullOrEmpty(clean))
            {
                OutputLineReceived?.Invoke(clean, false);
            }
        }
    }

    /// <summary>
    /// Ensures a persistent ConPTY session is active for this terminal engine.
    /// </summary>
    public async Task<PtySessionHandle> EnsureSessionAsync(
        string? shellExe = null,
        int cols = 120,
        int rows = 30,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_defaultSessionId != null)
            {
                var existing = _conPtyManager.GetSession(_defaultSessionId);
                if (existing is { State: PtySessionState.Running })
                {
                    return existing;
                }
            }

            var created = await _conPtyManager.CreateSessionAsync(
                _currentWorkingDirectory,
                shellExe,
                cols,
                rows,
                ct).ConfigureAwait(false);
            _defaultSessionId = created.SessionId;
            return created;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task WriteRawInputAsync(string data, CancellationToken ct = default)
    {
        var handle = await EnsureSessionAsync(ct: ct).ConfigureAwait(false);
        await _conPtyManager.WriteInputAsync(handle.SessionId, data, ct).ConfigureAwait(false);
    }

    public async Task ResizeAsync(int cols, int rows, CancellationToken ct = default)
    {
        if (_defaultSessionId != null)
        {
            await _conPtyManager.ResizeAsync(_defaultSessionId, cols, rows, ct).ConfigureAwait(false);
        }
    }

    public string GetRecentOutput(int maxLines = 200, bool stripAnsi = true)
    {
        if (_defaultSessionId == null) return string.Empty;
        return RedactSecrets(_conPtyManager.GetRecentOutput(_defaultSessionId, maxLines, stripAnsi));
    }

    public void CancelRunningProcess()
    {
        try
        {
            _activeRunCts?.Cancel();
        }
        catch { }

        if (_defaultSessionId != null)
        {
            _ = _conPtyManager.WriteInputAsync(_defaultSessionId, "\x03", CancellationToken.None);
        }
    }

    public async Task KillProcessTreeAsync()
    {
        try
        {
            _activeRunCts?.Cancel();
        }
        catch { }

        var sid = Interlocked.Exchange(ref _defaultSessionId, null);
        if (sid != null)
        {
            await _conPtyManager.KillSessionAsync(sid).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Validates command safety exclusively through unbypassable WindowsSafetyFloor
    /// (replacing the legacy naive curl/wget string blocklist in favor of explicit policy rules).
    /// </summary>
    public static (bool IsAllowed, string? DisallowReason) ValidateCommandSafety(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return (false, "Command is empty.");
        }

        var verdict = WindowsSafetyFloor.Evaluate(commandLine);
        if (!verdict.IsAllowed)
        {
            return (false, verdict.Reason ?? $"Blocked by WindowsSafetyFloor rule '{verdict.BlockedRule}'.");
        }

        var trimmed = commandLine.Trim();
        if (trimmed.Contains("rm -rf /") || trimmed.Contains("rd /s /q \\") || trimmed.Contains("del /s /q C:\\"))
        {
            return (false, "Command attempts catastrophic system filesystem destruction.");
        }

        return (true, null);
    }

    /// <summary>
    /// Executes a command inside the persistent ConPTY session with workspace boundary enforcement,
    /// Pre-Exec gating (WindowsSafetyFloor + ExecApprovals + HMAC), and bounded output.
    /// </summary>
    public async Task<CommandExecutionResult> ExecuteAsync(
        string commandLine,
        string? relativeWorkDir = null,
        int timeoutSeconds = DefaultTimeoutSeconds,
        bool isBackground = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var (isAllowed, reason) = ValidateCommandSafety(commandLine);
        if (!isAllowed)
        {
            throw new InvalidOperationException($"Security Validation Failed: {reason}");
        }

        var trimmedCmd = commandLine.Trim();
        if (string.Equals(trimmedCmd, "pwd", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedCmd, "cd", StringComparison.OrdinalIgnoreCase))
        {
            OutputLineReceived?.Invoke(_currentWorkingDirectory, false);
            return new CommandExecutionResult
            {
                Command = commandLine,
                WorkingDirectory = _currentWorkingDirectory,
                ExitCode = 0,
                StandardOutput = _currentWorkingDirectory,
                CombinedOutput = _currentWorkingDirectory,
                WallTimeSeconds = 0
            };
        }

        if (trimmedCmd.StartsWith("cd ", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleChangeDirectoryAsync(commandLine, trimmedCmd, ct).ConfigureAwait(false);
        }

        var targetWorkDir = string.IsNullOrEmpty(relativeWorkDir)
            ? _currentWorkingDirectory
            : Path.GetFullPath(Path.Combine(_workspaceRoot, relativeWorkDir));

        if (!IsInsideWorkspace(targetWorkDir))
        {
            targetWorkDir = _workspaceRoot;
        }

        if (isBackground)
        {
            var bgHandle = await _conPtyManager.CreateSessionAsync(targetWorkDir, cols: 120, rows: 30, ct: ct).ConfigureAwait(false);
            await _conPtyManager.WriteInputAsync(bgHandle.SessionId, trimmedCmd + "\r\n", ct).ConfigureAwait(false);
            return new CommandExecutionResult
            {
                Command = commandLine,
                WorkingDirectory = targetWorkDir,
                ExitCode = 0,
                CombinedOutput = $"[Process started in persistent ConPTY '{bgHandle.SessionId}' PID {bgHandle.Pid}]",
                WallTimeSeconds = 0.05,
                IsBackground = true,
                ProcessId = bgHandle.Pid
            };
        }

        if (!OperatingSystem.IsWindows())
        {
            return await ExecuteFallbackProcessAsync(commandLine, targetWorkDir, timeoutSeconds, ct).ConfigureAwait(false);
        }

        var session = await EnsureSessionAsync(ct: ct).ConfigureAwait(false);
        var effectiveCommand = !string.Equals(targetWorkDir, _currentWorkingDirectory, StringComparison.OrdinalIgnoreCase)
            ? $"pushd \"{targetWorkDir}\" && ({commandLine}) & set __ec=!ERRORLEVEL! & popd & cmd /c \"exit /b !__ec!\""
            : commandLine;

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeRunCts = runCts;
        try
        {
            var res = await _conPtyManager.RunCommandAwaitAsync(
                session.SessionId,
                effectiveCommand,
                TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)),
                runCts.Token).ConfigureAwait(false);

            return new CommandExecutionResult
            {
                Command = commandLine,
                WorkingDirectory = targetWorkDir,
                ExitCode = res.ExitCode,
                StandardOutput = res.Output,
                StandardError = string.Empty,
                CombinedOutput = res.Output,
                WallTimeSeconds = res.WallTimeSeconds,
                TimedOut = res.TimedOut,
                Truncated = res.Truncated,
                TruncatedOutputPath = res.TruncatedOutputPath,
                ProcessId = session.Pid
            };
        }
        finally
        {
            if (ReferenceEquals(_activeRunCts, runCts))
                _activeRunCts = null;
        }
    }

    private async Task<CommandExecutionResult> HandleChangeDirectoryAsync(string rawCommand, string trimmedCmd, CancellationToken ct)
    {
        var arg = trimmedCmd.Length <= 2 ? "~" : trimmedCmd[2..].Trim().Trim('"', '\'');
        try
        {
            var nextDir = arg is "~" or "/" or "\\"
                ? _workspaceRoot
                : Path.GetFullPath(Path.Combine(_currentWorkingDirectory, arg));

            if (!IsInsideWorkspace(nextDir))
            {
                var err = $"Access Denied: Cannot leave workspace boundary '{_workspaceRoot}'.";
                OutputLineReceived?.Invoke(err, true);
                return new CommandExecutionResult { Command = rawCommand, WorkingDirectory = _currentWorkingDirectory, ExitCode = 1, StandardError = err, CombinedOutput = err };
            }

            if (!Directory.Exists(nextDir))
            {
                var err = $"Directory not found: {nextDir}";
                OutputLineReceived?.Invoke(err, true);
                return new CommandExecutionResult { Command = rawCommand, WorkingDirectory = _currentWorkingDirectory, ExitCode = 1, StandardError = err, CombinedOutput = err };
            }

            _currentWorkingDirectory = nextDir;
            if (OperatingSystem.IsWindows() && _defaultSessionId != null)
            {
                var handle = _conPtyManager.GetSession(_defaultSessionId);
                if (handle is { State: PtySessionState.Running })
                {
                    await _conPtyManager.RunCommandAwaitAsync(_defaultSessionId, $"cd /d \"{nextDir}\"", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                }
            }

            OutputLineReceived?.Invoke(nextDir, false);
            return new CommandExecutionResult { Command = rawCommand, WorkingDirectory = _currentWorkingDirectory, ExitCode = 0, StandardOutput = nextDir, CombinedOutput = nextDir };
        }
        catch (Exception ex)
        {
            OutputLineReceived?.Invoke(ex.Message, true);
            return new CommandExecutionResult { Command = rawCommand, WorkingDirectory = _currentWorkingDirectory, ExitCode = 1, StandardError = ex.Message, CombinedOutput = ex.Message };
        }
    }

    private bool IsInsideWorkspace(string fullPath)
    {
        var root = _workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var norm = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return norm.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<CommandExecutionResult> ExecuteFallbackProcessAsync(
        string commandLine,
        string targetWorkDir,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/bash",
            Arguments = $"-c \"{commandLine.Replace("\"", "\\\"")}\"",
            WorkingDirectory = targetWorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var sw = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(RedactSecrets(e.Data)); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderr.AppendLine(RedactSecrets(e.Data)); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }
        sw.Stop();

        var combined = (stdout + "\n" + stderr).Trim();
        return new CommandExecutionResult
        {
            Command = commandLine,
            WorkingDirectory = targetWorkDir,
            ExitCode = process.HasExited ? process.ExitCode : -1,
            StandardOutput = stdout.ToString().TrimEnd(),
            StandardError = stderr.ToString().TrimEnd(),
            CombinedOutput = combined,
            WallTimeSeconds = sw.Elapsed.TotalSeconds
        };
    }

    /// <summary>
    /// Redacts bearer tokens, API keys, passwords, and sensitive headers from outputs.
    /// </summary>
    public static string RedactSecrets(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        var output = input;
        output = Regex.Replace(output, @"(bearer|token|apikey|api_key|password|secret)[\s:=]+([a-zA-Z0-9_\-\.]{8,})",
            "$1: [REDACTED]", RegexOptions.IgnoreCase);
        output = Regex.Replace(output, @"sk-[a-zA-Z0-9_\-]{20,}", "sk-[REDACTED]");
        output = Regex.Replace(output, @"ghp_[a-zA-Z0-9]{20,}", "ghp_[REDACTED]");

        return output;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _conPtyManager.OutputReceived -= OnConPtyOutputReceived;
        if (_ownsConPtyManager)
        {
            await _conPtyManager.DisposeAsync().ConfigureAwait(false);
        }
        else if (_defaultSessionId != null)
        {
            await _conPtyManager.KillSessionAsync(_defaultSessionId).ConfigureAwait(false);
        }
        _sessionGate.Dispose();
    }
}
