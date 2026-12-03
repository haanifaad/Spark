using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;

namespace OpenClaw.Shared.Coding.CyberSecurity;

/// <summary>
/// Compatibility facade over <see cref="CleanRoomSecurityAuditEngine"/> preserving existing event and call signatures.
/// </summary>
public sealed class ShannonAuditEngine
{
    private readonly CleanRoomSecurityAuditEngine _inner;

    public CleanRoomSecurityAuditEngine InnerEngine => _inner;
    public SecurityAuditSession? ActiveSession => _inner.ActiveSession;

    public event EventHandler<AuditPhase>? PhaseChanged
    {
        add => _inner.PhaseChanged += value;
        remove => _inner.PhaseChanged -= value;
    }

    public event EventHandler<SecurityAgentState>? AgentStatusChanged
    {
        add => _inner.AgentStatusChanged += value;
        remove => _inner.AgentStatusChanged -= value;
    }

    public event EventHandler<SecurityFinding>? FindingDiscovered
    {
        add => _inner.FindingDiscovered += value;
        remove => _inner.FindingDiscovered -= value;
    }

    public event EventHandler<SecurityAuditLogEntry>? LogAppended
    {
        add => _inner.LogAppended += value;
        remove => _inner.LogAppended -= value;
    }

    public event EventHandler<SecurityAuditSession>? AuditCompleted
    {
        add => _inner.AuditCompleted += value;
        remove => _inner.AuditCompleted -= value;
    }

    public ShannonAuditEngine(HttpClient? httpClient = null, ISparkBrowserWorker? browserWorker = null)
    {
        _inner = new CleanRoomSecurityAuditEngine(httpClient, browserWorker);
    }

    public Task<SecurityAuditSession> StartAuditAsync(
        SecurityAuditOptions options,
        Func<string, Task<string>>? modelGenerator = null,
        CancellationToken ct = default) =>
        _inner.StartAuditAsync(options, modelGenerator, ct);
}
