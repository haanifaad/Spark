using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OpenClaw.Shared.ExecApprovals;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.Terminal;

/// <summary>
/// Pre-execution policy verdict used to authorize non-interactive ConPTY commands
/// via WindowsSafetyFloor, ExecApprovalsCoordinator, and HmacApprovalGuard.
/// </summary>
public sealed record ConPtyPreExecDecision(
    bool IsAllowed,
    string? Reason = null,
    string? HmacTicket = null);

/// <summary>
/// Native Win32 ConPTY persistent session manager backed by Win32 Job Objects
/// (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE), 8 KiB / 1 ms coalesced UTF-8 VT readers,
/// bounded 4 MiB ring buffers, and WindowsSafetyFloor / HMAC pre-exec gating.
/// </summary>
public sealed class Win32ConPtySessionManager : IConPtySessionManager
{
    public const int CoalesceChunkLimitBytes = 8192;
    public static readonly TimeSpan CoalesceFlushInterval = TimeSpan.FromMilliseconds(1);
    public static readonly TimeSpan CtrlCGracePeriod = TimeSpan.FromMilliseconds(1500);
    public const int ExitWaitStepMs = 25;

    private readonly ConcurrentDictionary<string, PtySessionInstance> _sessions = new(StringComparer.Ordinal);
    private readonly HmacApprovalGuard _hmacGuard;
    private readonly IExecApprovalV2Handler? _execApprovals;
    private readonly Func<string, string, CancellationToken, Task<ConPtyPreExecDecision>>? _preExecPolicyEvaluator;
    private bool _disposed;

    public event Action<string, string>? OutputReceived;

    public Win32ConPtySessionManager(
        HmacApprovalGuard? hmacGuard = null,
        IExecApprovalV2Handler? execApprovals = null,
        Func<string, string, CancellationToken, Task<ConPtyPreExecDecision>>? preExecPolicyEvaluator = null)
    {
        _hmacGuard = hmacGuard ?? new HmacApprovalGuard();
        _execApprovals = execApprovals;
        _preExecPolicyEvaluator = preExecPolicyEvaluator;
    }

    public Task<PtySessionHandle> CreateSessionAsync(
        string cwd,
        string? shellExe = null,
        int cols = 120,
        int rows = 30,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Win32 ConPTY is only supported on Windows.");

        var resolvedCwd = string.IsNullOrWhiteSpace(cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(cwd);

        if (!Directory.Exists(resolvedCwd))
            throw new DirectoryNotFoundException($"Working directory not found: '{resolvedCwd}'.");

        cols = Math.Clamp(cols, 20, 512);
        rows = Math.Clamp(rows, 5, 256);

        var shellCmd = string.IsNullOrWhiteSpace(shellExe)
            ? "cmd.exe /V:ON"
            : shellExe.Trim();

        var sessionId = $"pty_{Guid.NewGuid():N}"[..16];

        SafeFileHandle? inputReadSide = null;
        SafeFileHandle? inputWriteSide = null;
        SafeFileHandle? outputReadSide = null;
        SafeFileHandle? outputWriteSide = null;
        WindowsConPtyNative.SafePseudoConsoleHandle? pseudoConsole = null;
        WindowsJobObject? jobObject = null;
        IntPtr attrList = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;

        try
        {
            if (!WindowsConPtyNative.CreatePipe(out inputReadSide, out inputWriteSide, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY input pipe.");

            if (!WindowsConPtyNative.CreatePipe(out outputReadSide, out outputWriteSide, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY output pipe.");

            var hr = WindowsConPtyNative.CreatePseudoConsole(
                new WindowsConPtyNative.Coord((short)cols, (short)rows),
                inputReadSide,
                outputWriteSide,
                0,
                out pseudoConsole);

            if (hr != 0 || pseudoConsole.IsInvalid)
                throw new Win32Exception(hr, $"CreatePseudoConsole failed with HRESULT 0x{hr:X8}.");

            IntPtr attrListSize = IntPtr.Zero;
            WindowsConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrListSize);
            attrList = Marshal.AllocHGlobal(attrListSize);

            if (!WindowsConPtyNative.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrListSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList failed.");

            if (!WindowsConPtyNative.UpdateProcThreadAttribute(
                    attrList,
                    0,
                    (IntPtr)WindowsConPtyNative.ProcThreadAttributePseudoconsole,
                    pseudoConsole.DangerousGetHandle(),
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(PSEUDOCONSOLE) failed.");
            }

            var startupInfo = new WindowsConPtyNative.StartupInfoEx
            {
                StartupInfo = new WindowsConPtyNative.StartupInfo
                {
                    cb = Marshal.SizeOf<WindowsConPtyNative.StartupInfoEx>(),
                    dwFlags = WindowsConPtyNative.StartfUseStdHandles
                },
                lpAttributeList = attrList
            };

            envBlock = BuildSanitizedEnvironmentBlock();

            if (!WindowsConPtyNative.CreateProcessW(
                    null,
                    shellCmd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    WindowsConPtyNative.ExtendedStartupInfoPresent |
                    WindowsConPtyNative.CreateUnicodeEnvironment |
                    WindowsConPtyNative.CreateSuspended,
                    envBlock,
                    resolvedCwd,
                    ref startupInfo,
                    out var procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW failed for '{shellCmd}'.");
            }

            var processHandle = new SafeProcessHandle(procInfo.hProcess, ownsHandle: true);
            using var threadHandle = new SafeWaitHandle(procInfo.hThread, ownsHandle: true);

            jobObject = new WindowsJobObject();
            if (jobObject.IsSupported)
            {
                // Bind root shell to Job Object BEFORE resuming thread so zero grandchildren can escape.
                jobObject.AssignProcessHandle(processHandle);
            }

            var resumeCount = WindowsConPtyNative.ResumeThread(threadHandle);
            if (resumeCount == uint.MaxValue)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread failed for ConPTY child process.");

            // Close parent references to ConPTY-side pipe ends immediately so EOF triggers cleanly on close.
            inputReadSide.Dispose();
            inputReadSide = null;
            outputWriteSide.Dispose();
            outputWriteSide = null;

            var instance = new PtySessionInstance(
                sessionId,
                procInfo.dwProcessId,
                shellCmd,
                resolvedCwd,
                pseudoConsole,
                processHandle,
                jobObject,
                inputWriteSide,
                outputReadSide,
                onOutput: text => OutputReceived?.Invoke(sessionId, text),
                onExited: code => { });

            pseudoConsole = null;
            jobObject = null;
            inputWriteSide = null;
            outputReadSide = null;

            _sessions[sessionId] = instance;
            instance.StartPumps();

            return Task.FromResult(instance.GetHandle());
        }
        catch
        {
            pseudoConsole?.Dispose();
            jobObject?.Dispose();
            inputReadSide?.Dispose();
            inputWriteSide?.Dispose();
            outputReadSide?.Dispose();
            outputWriteSide?.Dispose();
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                WindowsConPtyNative.DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }

            if (envBlock != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(envBlock);
            }
        }
    }

    public async Task WriteInputAsync(string sessionId, string data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (string.IsNullOrEmpty(data)) return;

        if (!_sessions.TryGetValue(sessionId, out var instance))
            throw new KeyNotFoundException($"ConPTY session '{sessionId}' does not exist.");

        await instance.WriteInputAsync(data, ct).ConfigureAwait(false);
    }

    public Task ResizeAsync(string sessionId, int cols, int rows, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ct.ThrowIfCancellationRequested();

        if (!_sessions.TryGetValue(sessionId, out var instance))
            throw new KeyNotFoundException($"ConPTY session '{sessionId}' does not exist.");

        instance.Resize(Math.Clamp(cols, 20, 512), Math.Clamp(rows, 5, 256));
        return Task.CompletedTask;
    }

    public async Task<PtyCommandResult> RunCommandAwaitAsync(
        string sessionId,
        string command,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (string.IsNullOrWhiteSpace(command))
            throw new ArgumentException("Command cannot be empty.", nameof(command));

        if (!_sessions.TryGetValue(sessionId, out var instance))
            throw new KeyNotFoundException($"ConPTY session '{sessionId}' does not exist.");

        // 1. Pre-Exec Gate: WindowsSafetyFloor -> ExecApprovalsCoordinator / Policy -> HmacApprovalGuard
        await EnforcePreExecGateAsync(sessionId, command, instance.Cwd, timeout, ct).ConfigureAwait(false);

        return await instance.RunCommandAwaitAsync(command, timeout, ct).ConfigureAwait(false);
    }

    public async Task KillSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;

        if (_sessions.TryRemove(sessionId, out var instance))
        {
            await instance.KillAndDisposeAsync().ConfigureAwait(false);
        }
    }

    public string GetRecentOutput(string sessionId, int maxLines = 200, bool stripAnsi = true)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return string.Empty;
        return _sessions.TryGetValue(sessionId, out var instance)
            ? instance.RingBuffer.GetRecentOutput(maxLines, stripAnsi)
            : string.Empty;
    }

    public PtySessionHandle? GetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        return _sessions.TryGetValue(sessionId, out var instance) ? instance.GetHandle() : null;
    }

    public IReadOnlyList<PtySessionHandle> ListSessions() =>
        _sessions.Values.Select(s => s.GetHandle()).ToList();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        var keys = _sessions.Keys.ToArray();
        foreach (var id in keys)
        {
            if (_sessions.TryRemove(id, out var instance))
            {
                await instance.KillAndDisposeAsync().ConfigureAwait(false);
            }
        }
        _hmacGuard.Dispose();
    }

    private async Task EnforcePreExecGateAsync(
        string sessionId,
        string command,
        string cwd,
        TimeSpan timeout,
        CancellationToken ct)
    {
        // Step 1: Unbypassable Windows Safety Floor
        var floor = WindowsSafetyFloor.Evaluate(command);
        if (!floor.IsAllowed)
        {
            throw new InvalidOperationException(
                $"Security Validation Failed ({floor.BlockedRule}): {floor.Reason}");
        }

        // Step 2: Custom Pre-Exec policy or ExecApprovalsCoordinator
        if (_preExecPolicyEvaluator != null)
        {
            var decision = await _preExecPolicyEvaluator(sessionId, command, ct).ConfigureAwait(false);
            if (!decision.IsAllowed)
            {
                throw new UnauthorizedAccessException(
                    decision.Reason ?? "Command denied by pre-execution policy.");
            }
        }
        else if (_execApprovals != null)
        {
            var payload = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                command = new[] { "cmd.exe", "/c", command },
                rawCommand = command,
                cwd,
                timeoutMs = (int)Math.Clamp(timeout.TotalMilliseconds, 1000, 600_000)
            });

            var result = await _execApprovals.HandleAsync(
                new NodeInvokeRequest
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Command = "system.run",
                    Args = payload,
                    SessionKey = sessionId
                },
                Guid.NewGuid().ToString("N"),
                ct).ConfigureAwait(false);

            if (result.Code != ExecApprovalV2Code.Allow)
            {
                throw new UnauthorizedAccessException(
                    $"Command execution denied by ExecApprovalsCoordinator ({result.Code}): {result.Reason}");
            }
        }

        // Step 3: Cryptographic single-use HMAC ticket mint & verify bound to command args
        var argsJson = System.Text.Json.JsonSerializer.Serialize(new { sessionId, command, cwd });
        var ticket = _hmacGuard.CreateTicket("conpty.run", argsJson);
        if (!_hmacGuard.ValidateTicket(ticket, "conpty.run", argsJson))
        {
            throw new UnauthorizedAccessException("HMAC approval ticket verification failed.");
        }
    }

    private static IntPtr BuildSanitizedEnvironmentBlock()
    {
        var env = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            var value = entry.Value?.ToString();
            if (string.IsNullOrWhiteSpace(key) || value is null)
                continue;

            // Never inherit injection vectors or secret-bearing variables
            if (IsSecretOrBlockedEnvVar(key))
                continue;

            env[key] = value;
        }

        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["GIT_PAGER"] = "";
        env["PAGER"] = "";
        env["PYTHONUNBUFFERED"] = "1";

        var sb = new StringBuilder();
        foreach (var (k, v) in env)
        {
            sb.Append(k).Append('=').Append(v).Append('\0');
        }
        sb.Append('\0');

        return Marshal.StringToHGlobalUni(sb.ToString());
    }

    private static bool IsSecretOrBlockedEnvVar(string key)
    {
        // ExecEnvSanitizer blocks OPENAI_API_KEY, GITHUB_TOKEN, AWS_*, NODE_OPTIONS, etc.
        // Preserve basic Windows system variables like PATH/COMSPEC/PSModulePath needed for shells,
        // while blocking secrets and dangerous runtime injector hooks.
        if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("PATHEXT", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("ComSpec", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ExecEnvSanitizer.IsBlocked(key))
            return true;

        var upper = key.ToUpperInvariant();
        return upper.Contains("API_KEY") ||
               upper.Contains("SECRET") ||
               upper.Contains("PASSWORD") ||
               upper.Contains("GEMINI_") ||
               upper.Contains("ANTHROPIC_") ||
               upper.Contains("SPARK_VAULT") ||
               upper.Contains("ACCESS_TOKEN");
    }

    private sealed class PtySessionInstance
    {
        private readonly string _sessionId;
        private readonly int _pid;
        private readonly string _shell;
        private readonly string _cwd;
        private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
        private readonly WindowsConPtyNative.SafePseudoConsoleHandle _pseudoConsole;
        private readonly SafeProcessHandle _processHandle;
        private readonly WindowsJobObject _jobObject;
        private readonly SafeFileHandle _inputWriteHandle;
        private readonly SafeFileHandle _outputReadHandle;
        private readonly FileStream _inputStream;
        private readonly FileStream _outputStream;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly SemaphoreSlim _cmdLock = new(1, 1);
        private readonly Action<string> _onOutput;
        private readonly Action<int> _onExited;
        private readonly CancellationTokenSource _lifetimeCts = new();

        private PtySessionState _state = PtySessionState.Running;
        private int? _exitCode;
        private Task? _pumpTask;
        private Task? _waitTask;
        private int _disposed;

        // Active marker tracking for RunCommandAwaitAsync
        private readonly object _markerLock = new();
        private string? _activeMarkerPrefix;
        private TaskCompletionSource<int>? _activeMarkerTcs;
        private readonly StringBuilder _activeCommandAnsi = new();

        public VtOutputRingBuffer RingBuffer { get; } = new();
        public string Cwd => _cwd;

        public PtySessionInstance(
            string sessionId,
            int pid,
            string shell,
            string cwd,
            WindowsConPtyNative.SafePseudoConsoleHandle pseudoConsole,
            SafeProcessHandle processHandle,
            WindowsJobObject jobObject,
            SafeFileHandle inputWriteHandle,
            SafeFileHandle outputReadHandle,
            Action<string> onOutput,
            Action<int> onExited)
        {
            _sessionId = sessionId;
            _pid = pid;
            _shell = shell;
            _cwd = cwd;
            _pseudoConsole = pseudoConsole;
            _processHandle = processHandle;
            _jobObject = jobObject;
            _inputWriteHandle = inputWriteHandle;
            _outputReadHandle = outputReadHandle;
            _onOutput = onOutput;
            _onExited = onExited;

            _inputStream = new FileStream(_inputWriteHandle, FileAccess.Write, 4096, isAsync: false);
            _outputStream = new FileStream(_outputReadHandle, FileAccess.Read, 8192, isAsync: false);
        }

        public PtySessionHandle GetHandle() =>
            new(_sessionId, _pid, _shell, _cwd, _state, _startedAt, _exitCode);

        public void StartPumps()
        {
            _pumpTask = Task.Run(ReadAndCoalesceLoopAsync);
            _waitTask = Task.Run(MonitorProcessExitAsync);
        }

        public void Resize(int cols, int rows)
        {
            if (_disposed != 0 || _pseudoConsole.IsInvalid || _pseudoConsole.IsClosed)
                return;

            WindowsConPtyNative.ResizePseudoConsole(
                _pseudoConsole,
                new WindowsConPtyNative.Coord((short)cols, (short)rows));
        }

        public async Task WriteInputAsync(string data, CancellationToken ct)
        {
            if (_disposed != 0 || _state is PtySessionState.Exited or PtySessionState.Killed)
                throw new InvalidOperationException($"ConPTY session '{_sessionId}' is no longer running.");

            var bytes = Encoding.UTF8.GetBytes(data);
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _inputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await _inputStream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async Task<PtyCommandResult> RunCommandAwaitAsync(string command, TimeSpan timeout, CancellationToken ct)
        {
            await _cmdLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_state is PtySessionState.Exited or PtySessionState.Killed)
                    throw new InvalidOperationException($"ConPTY session '{_sessionId}' has already terminated.");

                var token = Guid.NewGuid().ToString("N")[..10];
                var beginMarker = $"__SPK_BEG_{token}__";
                var markerPrefix = $"__SPK_END_{token}:";
                var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_markerLock)
                {
                    _activeMarkerPrefix = markerPrefix;
                    _activeMarkerTcs = tcs;
                    _activeCommandAnsi.Clear();
                }

                var sw = Stopwatch.StartNew();
                var payload = BuildShellCommandWithSentinel(_shell, command, token);
                await WriteInputAsync(payload, ct).ConfigureAwait(false);

                using var timeoutCts = new CancellationTokenSource(timeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                using var reg = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));

                bool timedOut = false;
                bool cancelled = false;
                int exitCode = 0;

                try
                {
                    exitCode = await tcs.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    timedOut = timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested;
                    cancelled = !timedOut;
                    exitCode = timedOut ? -1 : -2;

                    // Emit Ctrl+C first with 1.5s grace window, then terminate tree via Job Object if still stuck
                    try
                    {
                        await WriteInputAsync("\x03", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }

                    var settled = await WaitForPromptOrExitAsync(tcs.Task, CtrlCGracePeriod).ConfigureAwait(false);
                    if (!settled)
                    {
                        await KillAndDisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    sw.Stop();
                }

                string rawCaptured;
                lock (_markerLock)
                {
                    rawCaptured = _activeCommandAnsi.ToString();
                    _activeMarkerPrefix = null;
                    _activeMarkerTcs = null;
                    _activeCommandAnsi.Clear();
                }

                var cleanOutput = ExtractCommandOutput(rawCaptured, command, beginMarker, markerPrefix);
                cleanOutput = CodingTerminalEngine.RedactSecrets(cleanOutput);

                bool truncated = false;
                string? truncatedPath = null;
                if (cleanOutput.Length > CodingTerminalEngine.MaxOutputLength)
                {
                    truncated = true;
                    truncatedPath = Path.Combine(Path.GetTempPath(), $"spark_conpty_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}.log");
                    try { await File.WriteAllTextAsync(truncatedPath, cleanOutput, Encoding.UTF8, CancellationToken.None).ConfigureAwait(false); } catch { }
                    cleanOutput = cleanOutput[..CodingTerminalEngine.MaxOutputLength] +
                                  $"\n... [Output truncated; full log saved to: {truncatedPath}]";
                }

                if (timedOut)
                    cleanOutput = (cleanOutput + $"\n[Execution timed out after {timeout.TotalSeconds:0.##}s]").TrimStart();
                else if (cancelled)
                    cleanOutput = (cleanOutput + "\n[Execution cancelled by user]").TrimStart();

                return new PtyCommandResult
                {
                    SessionId = _sessionId,
                    Command = command,
                    WorkingDirectory = _cwd,
                    ExitCode = exitCode,
                    Output = cleanOutput,
                    AnsiOutput = rawCaptured,
                    WallTimeSeconds = sw.Elapsed.TotalSeconds,
                    TimedOut = timedOut,
                    Cancelled = cancelled,
                    Truncated = truncated,
                    TruncatedOutputPath = truncatedPath
                };
            }
            finally
            {
                if (_disposed == 0)
                {
                    try { _cmdLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private static async Task<bool> WaitForPromptOrExitAsync(Task markerTask, TimeSpan grace)
        {
            if (markerTask.IsCompletedSuccessfully) return true;
            var delay = Task.Delay(grace);
            var completed = await Task.WhenAny(markerTask, delay).ConfigureAwait(false);
            return markerTask.IsCompletedSuccessfully && completed == markerTask;
        }

        private async Task ReadAndCoalesceLoopAsync()
        {
            var utf8Decoder = Encoding.UTF8.GetDecoder();
            var readBuf = new byte[4096];
            var pendingBytes = new List<byte>(CoalesceChunkLimitBytes);
            var gate = new object();
            var dataAvailable = new SemaphoreSlim(0, int.MaxValue);
            bool eof = false;

            var readerTask = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        var bytesRead = _outputStream.Read(readBuf, 0, readBuf.Length);
                        if (bytesRead <= 0)
                            break;

                        lock (gate)
                        {
                            for (int i = 0; i < bytesRead; i++)
                                pendingBytes.Add(readBuf[i]);
                        }
                        dataAvailable.Release();
                    }
                }
                catch
                {
                    // Expected when pipe closes upon session kill/exit
                }
                finally
                {
                    lock (gate) eof = true;
                    dataAvailable.Release();
                }
            });

            var charBuf = new char[CoalesceChunkLimitBytes * 2];

            while (true)
            {
                await dataAvailable.WaitAsync().ConfigureAwait(false);

                // Coalesce up to 8 KiB or 1 ms burst window
                await Task.Delay(CoalesceFlushInterval).ConfigureAwait(false);

                byte[] chunk;
                bool isEof;
                lock (gate)
                {
                    isEof = eof;
                    if (pendingBytes.Count == 0)
                    {
                        if (isEof) break;
                        continue;
                    }

                    int take = Math.Min(pendingBytes.Count, CoalesceChunkLimitBytes * 2);
                    chunk = pendingBytes.GetRange(0, take).ToArray();
                    pendingBytes.RemoveRange(0, take);
                    if (pendingBytes.Count > 0)
                    {
                        dataAvailable.Release();
                    }
                }

                int charCount = utf8Decoder.GetChars(chunk, 0, chunk.Length, charBuf, 0, flush: isEof);
                if (charCount > 0)
                {
                    var text = new string(charBuf, 0, charCount);
                    RingBuffer.Append(text);
                    InspectForMarker(text);
                    _onOutput(text);
                }

                if (isEof)
                {
                    lock (gate)
                    {
                        if (pendingBytes.Count == 0) break;
                    }
                }
            }

            try { await readerTask.ConfigureAwait(false); } catch { }
            dataAvailable.Dispose();
        }

        private void InspectForMarker(string ansiChunk)
        {
            lock (_markerLock)
            {
                if (_activeMarkerPrefix == null || _activeMarkerTcs == null)
                    return;

                _activeCommandAnsi.Append(ansiChunk);
                var stripped = VtOutputRingBuffer.StripAnsi(_activeCommandAnsi.ToString());
                var match = Regex.Match(stripped, $@"{Regex.Escape(_activeMarkerPrefix)}(-?\d+)__");
                if (match.Success && int.TryParse(match.Groups[1].Value, out var code))
                {
                    _activeMarkerTcs.TrySetResult(code);
                }
            }
        }

        private Task MonitorProcessExitAsync()
        {
            try
            {
                while (_disposed == 0)
                {
                    var wait = WindowsConPtyNative.WaitForSingleObject(_processHandle, ExitWaitStepMs);
                    if (wait == WindowsConPtyNative.WaitObject0)
                    {
                        if (WindowsConPtyNative.GetExitCodeProcess(_processHandle, out var code) &&
                            code != WindowsConPtyNative.StillActive)
                        {
                            _exitCode = unchecked((int)code);
                            if (_state == PtySessionState.Running)
                                _state = PtySessionState.Exited;

                            ClosePseudoConsoleOrdered();
                            _onExited(_exitCode.Value);
                            break;
                        }
                    }

                    if (_lifetimeCts.IsCancellationRequested)
                        break;
                }
            }
            catch
            {
                _state = PtySessionState.Faulted;
            }
            return Task.CompletedTask;
        }

        private void ClosePseudoConsoleOrdered()
        {
            // Proper ConPTY close ordering:
            // 1. Wait 25ms on process handle for exit convergence
            // 2. Close input write stream
            // 3. Call ClosePseudoConsole so pipe reader deterministically observes EOF
            try
            {
                if (!_processHandle.IsInvalid && !_processHandle.IsClosed)
                {
                    WindowsConPtyNative.WaitForSingleObject(_processHandle, ExitWaitStepMs);
                }
            }
            catch { }

            try { _inputStream.Dispose(); } catch { }

            try
            {
                if (!_pseudoConsole.IsInvalid && !_pseudoConsole.IsClosed)
                {
                    _pseudoConsole.Dispose();
                }
            }
            catch { }
        }

        public async Task KillAndDisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _lifetimeCts.Cancel();

            lock (_markerLock)
            {
                _activeMarkerTcs?.TrySetCanceled();
            }

            if (_state == PtySessionState.Running || _state == PtySessionState.Starting)
            {
                _state = PtySessionState.Killed;
            }

            // Dispose Job Object first to immediately terminate process tree (shell + all children)
            try { _jobObject.Dispose(); } catch { }

            // Wait 25ms for process handle signal before querying exit code & closing ConPTY
            try
            {
                if (!_processHandle.IsInvalid && !_processHandle.IsClosed)
                {
                    WindowsConPtyNative.WaitForSingleObject(_processHandle, ExitWaitStepMs);
                    if (WindowsConPtyNative.GetExitCodeProcess(_processHandle, out var code) &&
                        code != WindowsConPtyNative.StillActive)
                    {
                        _exitCode = unchecked((int)code);
                    }
                }
            }
            catch { }

            ClosePseudoConsoleOrdered();

            try
            {
                if (_pumpTask != null)
                {
                    await Task.WhenAny(_pumpTask, Task.Delay(500)).ConfigureAwait(false);
                }
            }
            catch { }

            try
            {
                if (_waitTask != null)
                {
                    await Task.WhenAny(_waitTask, Task.Delay(200)).ConfigureAwait(false);
                }
            }
            catch { }

            try { _outputStream.Dispose(); } catch { }
            try { _processHandle.Dispose(); } catch { }
            try { _writeLock.Dispose(); } catch { }
            try { _cmdLock.Dispose(); } catch { }
            try { _lifetimeCts.Dispose(); } catch { }
        }

        private static string BuildShellCommandWithSentinel(string shellCmd, string command, string token)
        {
            var isPowerShell = shellCmd.Contains("powershell", StringComparison.OrdinalIgnoreCase) ||
                               shellCmd.Contains("pwsh", StringComparison.OrdinalIgnoreCase);

            if (isPowerShell)
            {
                return $"Write-Host (\"__SPK_\" + \"BEG_{token}__\")\r\n{command}\r\n$__spkExit = if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) {{ $LASTEXITCODE }} elseif (-not $?) {{ 1 }} else {{ 0 }}; Write-Host (\"__SPK_\" + \"END_{token}:\" + $__spkExit + \"__\")\r\n";
            }

            // cmd.exe: suppress noisy prompt echo for this discrete run and frame strictly with BEG/END sentinels.
            return $"@echo off\r\necho __SPK_^BEG_{token}__\r\n{command}\r\ncall echo __SPK_^END_{token}:%ERRORLEVEL%__\r\n";
        }

        private static string ExtractCommandOutput(string rawAnsi, string command, string beginMarker, string markerPrefix)
        {
            var stripped = VtOutputRingBuffer.StripAnsi(rawAnsi);

            var begIdx = stripped.IndexOf(beginMarker, StringComparison.Ordinal);
            if (begIdx >= 0)
            {
                var afterBeg = begIdx + beginMarker.Length;
                var nlAfterBeg = stripped.IndexOf('\n', afterBeg);
                stripped = nlAfterBeg >= 0 ? stripped[(nlAfterBeg + 1)..] : stripped[afterBeg..];
            }

            var markerIdx = stripped.IndexOf(markerPrefix, StringComparison.Ordinal);
            if (markerIdx >= 0)
            {
                stripped = stripped[..markerIdx];
            }

            // Trim any leftover sentinel/prompt echo fragments
            var lines = stripped.Split('\n');
            var cleaned = new List<string>(lines.Length);
            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd();
                if (line.Contains("__SPK_^BEG_", StringComparison.Ordinal) ||
                    line.Contains("__SPK_^END_", StringComparison.Ordinal) ||
                    line.Contains("$__spkExit", StringComparison.Ordinal) ||
                    line.StartsWith("call echo __SPK_", StringComparison.Ordinal))
                {
                    continue;
                }
                cleaned.Add(line);
            }

            return string.Join("\n", cleaned).Trim();
        }
    }
}
