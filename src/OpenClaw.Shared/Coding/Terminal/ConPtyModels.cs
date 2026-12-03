using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Coding.Terminal;

/// <summary>
/// Execution lifecycle state of a persistent ConPTY session.
/// </summary>
public enum PtySessionState
{
    Starting,
    Running,
    Exited,
    Killed,
    Faulted
}

/// <summary>
/// Metadata handle describing an active or terminated persistent ConPTY session.
/// </summary>
public sealed record PtySessionHandle(
    string SessionId,
    int Pid,
    string Shell,
    string Cwd,
    PtySessionState State,
    DateTimeOffset StartedAt,
    int? ExitCode = null);

/// <summary>
/// Result of awaiting a discrete command submitted to a persistent ConPTY session.
/// </summary>
public sealed record PtyCommandResult
{
    public required string SessionId { get; init; }
    public required string Command { get; init; }
    public required string WorkingDirectory { get; init; }
    public int ExitCode { get; init; }
    public string Output { get; init; } = string.Empty;
    public string AnsiOutput { get; init; } = string.Empty;
    public double WallTimeSeconds { get; init; }
    public bool TimedOut { get; init; }
    public bool Cancelled { get; init; }
    public bool Truncated { get; init; }
    public string? TruncatedOutputPath { get; init; }
}

/// <summary>
/// Manages persistent pseudo-terminal (Win32 ConPTY) sessions with Job Object
/// process-tree ownership, 8 KiB / 1 ms coalesced streaming, bounded ring-buffer logs,
/// and safety-gated non-interactive command execution.
/// </summary>
public interface IConPtySessionManager : IAsyncDisposable
{
    Task<PtySessionHandle> CreateSessionAsync(
        string cwd,
        string? shellExe = null,
        int cols = 120,
        int rows = 30,
        CancellationToken ct = default);

    Task WriteInputAsync(string sessionId, string data, CancellationToken ct = default);

    Task ResizeAsync(string sessionId, int cols, int rows, CancellationToken ct = default);

    Task<PtyCommandResult> RunCommandAwaitAsync(
        string sessionId,
        string command,
        TimeSpan timeout,
        CancellationToken ct = default);

    Task KillSessionAsync(string sessionId);

    string GetRecentOutput(string sessionId, int maxLines = 200, bool stripAnsi = true);

    PtySessionHandle? GetSession(string sessionId);

    IReadOnlyList<PtySessionHandle> ListSessions();

    event Action<string, string>? OutputReceived; // sessionId, ansiText
}
