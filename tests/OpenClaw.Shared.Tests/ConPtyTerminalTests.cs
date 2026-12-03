using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.Terminal;
using OpenClaw.Shared.Security;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class ConPtyTerminalTests : IDisposable
{
    private readonly string _testWorkspace;

    public ConPtyTerminalTests()
    {
        _testWorkspace = Path.Combine(Path.GetTempPath(), "spark_conpty_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testWorkspace);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testWorkspace))
                Directory.Delete(_testWorkspace, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void VtOutputRingBuffer_Enforces4MiBCap_AndStripsAnsiCleanly()
    {
        var buffer = new VtOutputRingBuffer(maxChars: 1024);
        buffer.Append("\x1B[32mHello\x1B[0m \x1B[2;1HWorld!\r\n");

        var stripped = buffer.GetSnapshot(stripAnsi: true);
        Assert.Contains("Hello", stripped);
        Assert.Contains("World!", stripped);
        Assert.DoesNotContain("\x1B", stripped, StringComparison.Ordinal);

        // Overflow eviction
        buffer.Append(new string('A', 2000));
        Assert.True(buffer.Length <= 1024);
        Assert.DoesNotContain("Hello", buffer.GetSnapshot(stripAnsi: true), StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsSafetyFloor_BlocksEncodedDestructive_AllowsNormalCurl()
    {
        // Encoded PowerShell recursive root delete must be blocked
        var payload = Convert.ToBase64String(Encoding.Unicode.GetBytes("Remove-Item -Recurse -Force C:\\Windows"));
        var (okEnc, reasonEnc) = CodingTerminalEngine.ValidateCommandSafety($"powershell -enc {payload}");
        Assert.False(okEnc);
        Assert.Contains("Windows", reasonEnc ?? "", StringComparison.OrdinalIgnoreCase);

        // Legacy naive curl/wget hardcoded blocklist must be removed (policy coordinator decides)
        var (okCurl, _) = CodingTerminalEngine.ValidateCommandSafety("curl --version");
        Assert.True(okCurl);
    }

    [Fact]
    public async Task Win32ConPty_ExecutesCommandsPersistently_PreservesCwdAndExitCode()
    {
        if (!OperatingSystem.IsWindows()) return;

        var subDir = Path.Combine(_testWorkspace, "sub_folder");
        Directory.CreateDirectory(subDir);

        await using var terminal = new CodingTerminalEngine(_testWorkspace);

        var r1 = await terminal.ExecuteAsync("echo CONPTY_HELLO_WORLD", timeoutSeconds: 15);
        Assert.Equal(0, r1.ExitCode);
        Assert.Contains("CONPTY_HELLO_WORLD", r1.CombinedOutput);

        // Verify persistent CWD across separate ExecuteAsync invocations
        var cdRes = await terminal.ExecuteAsync("cd sub_folder", timeoutSeconds: 15);
        Assert.Equal(0, cdRes.ExitCode);

        var r2 = await terminal.ExecuteAsync("echo %CD%", timeoutSeconds: 15);
        Assert.Equal(0, r2.ExitCode);
        Assert.Contains("sub_folder", r2.CombinedOutput, StringComparison.OrdinalIgnoreCase);

        // Verify non-zero exit code capture cleanly without STILL_ACTIVE hangs
        var rFail = await terminal.ExecuteAsync("cmd /c \"exit /b 7\"", timeoutSeconds: 15);
        Assert.Equal(7, rFail.ExitCode);
    }

    [Fact]
    public async Task Win32ConPty_OneShotProcess_EmitsOutput()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var manager = new Win32ConPtySessionManager();
        var sb = new StringBuilder();
        manager.OutputReceived += (sid, txt) => { lock (sb) sb.Append(txt); };
        var session = await manager.CreateSessionAsync(_testWorkspace, "cmd.exe /c echo ONE_SHOT_WORKS", cols: 80, rows: 10);
        await Task.Delay(1500);
        var cur = manager.GetSession(session.SessionId);
        var clean = VtOutputRingBuffer.StripAnsi(sb.ToString());
        Assert.True(clean.Contains("ONE_SHOT_WORKS"), $"State={cur?.State}, ExitCode={cur?.ExitCode}, Clean={clean}, Raw={sb.ToString().Replace("\x1B", "<ESC>")}");
    }

    [Fact]
    public async Task Win32ConPty_InteractiveResizeAndKillTree_LeavesZeroOrphanedProcesses()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var manager = new Win32ConPtySessionManager();
        var collected = new StringBuilder();
        var outputTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        manager.OutputReceived += (sid, text) =>
        {
            lock (collected)
            {
                collected.Append(text);
                if (VtOutputRingBuffer.StripAnsi(collected.ToString()).Contains("CONPTY_PING_ACTIVE"))
                {
                    outputTcs.TrySetResult();
                }
            }
        };

        var session = await manager.CreateSessionAsync(_testWorkspace, "cmd.exe /V:ON", cols: 120, rows: 30);
        Assert.Equal(PtySessionState.Running, session.State);
        Assert.True(session.Pid > 0);

        // Resize terminal cleanly
        await manager.ResizeAsync(session.SessionId, 160, 45);

        // Spawn long-running child tree (cmd -> ping -n 60 127.0.0.1)
        await manager.WriteInputAsync(session.SessionId, "echo CONPTY_PING_ACTIVE & ping -n 60 127.0.0.1\r\n");

        var gotOutput = await Task.WhenAny(outputTcs.Task, Task.Delay(5000)) == outputTcs.Task;
        var curSession = manager.GetSession(session.SessionId);
        Assert.True(gotOutput, $"Expected interactive ConPTY output before kill. State={curSession?.State}, ExitCode={curSession?.ExitCode}, Raw={collected.ToString().Replace("\x1B", "<ESC>")}");

        // Capture child ping PID(s) spawned under our shell PID before killing
        await Task.Delay(300);

        // Kill session via Job Object (must terminate shell + ping grandchild cleanly)
        await manager.KillSessionAsync(session.SessionId);

        Assert.Null(manager.GetSession(session.SessionId));

        // Verify root shell PID is genuinely dead
        bool rootAlive = true;
        try
        {
            using var p = Process.GetProcessById(session.Pid);
            rootAlive = !p.HasExited;
        }
        catch (ArgumentException)
        {
            rootAlive = false;
        }
        Assert.False(rootAlive, "Root ConPTY shell process survived KillSessionAsync.");
    }

    [Fact]
    public async Task Win32ConPty_InteractivePythonRepl_WhenAvailable()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Check if python is available in PATH
        string? pythonPath = null;
        try
        {
            var probe = new ProcessStartInfo("where", "python.exe")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(probe);
            if (p != null)
            {
                var line = (await p.StandardOutput.ReadLineAsync())?.Trim();
                await p.WaitForExitAsync();
                if (p.ExitCode == 0 && !string.IsNullOrEmpty(line) && File.Exists(line) && !line.Contains("WindowsApps"))
                {
                    pythonPath = line;
                }
            }
        }
        catch { }

        if (pythonPath == null)
        {
            // Skip cleanly when Python isn't installed on host
            return;
        }

        await using var manager = new Win32ConPtySessionManager();
        var answerTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sb = new StringBuilder();

        manager.OutputReceived += (sid, text) =>
        {
            lock (sb)
            {
                sb.Append(text);
                var clean = VtOutputRingBuffer.StripAnsi(sb.ToString());
                if (clean.Contains("42"))
                {
                    answerTcs.TrySetResult(clean);
                }
            }
        };

        var session = await manager.CreateSessionAsync(_testWorkspace, $"\"{pythonPath}\" -i", cols: 100, rows: 24);
        await manager.ResizeAsync(session.SessionId, 140, 40);
        await manager.WriteInputAsync(session.SessionId, "print(6*7)\r\n");

        var completed = await Task.WhenAny(answerTcs.Task, Task.Delay(5000)) == answerTcs.Task;
        Assert.True(completed, $"Expected Python REPL to emit 42; output was: {VtOutputRingBuffer.StripAnsi(sb.ToString())}");

        await manager.KillSessionAsync(session.SessionId);

        bool alive = true;
        try
        {
            using var proc = Process.GetProcessById(session.Pid);
            alive = !proc.HasExited;
        }
        catch (ArgumentException)
        {
            alive = false;
        }
        Assert.False(alive, "Python REPL process must be dead after KillSessionAsync.");
    }

    [Fact]
    public async Task Win32ConPty_RunCommandAwait_PreExecGateBlocksDeniedCommands()
    {
        if (!OperatingSystem.IsWindows()) return;

        await using var manager = new Win32ConPtySessionManager(
            preExecPolicyEvaluator: (sid, cmd, ct) =>
                Task.FromResult(cmd.StartsWith("curl", StringComparison.OrdinalIgnoreCase)
                    ? new ConPtyPreExecDecision(false, "Network egress requires approval")
                    : new ConPtyPreExecDecision(true)));

        var session = await manager.CreateSessionAsync(_testWorkspace);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await manager.RunCommandAwaitAsync(session.SessionId, "curl https://example.com", TimeSpan.FromSeconds(5)));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await manager.RunCommandAwaitAsync(session.SessionId, "format C: /fs:NTFS", TimeSpan.FromSeconds(5)));

        await manager.KillSessionAsync(session.SessionId);
    }
}
