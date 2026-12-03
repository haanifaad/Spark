using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Browser;

/// <summary>
/// Hardened multi-context browser automation contract with Accessibility @eN element targeting,
/// DNS-pinned SSRF protection, vault secret isolation, and live user takeover coordination.
/// </summary>
public interface ISparkBrowserWorker : IAsyncDisposable
{
    Task<string> CreateContextAsync(BrowserContextOptions options, CancellationToken ct = default);
    Task<BrowserAxSnapshot> NavigateAndSnapshotAsync(string contextId, string url, CancellationToken ct = default);
    Task<BrowserAxSnapshot> ExecuteRefActionAsync(string contextId, BrowserRefAction action, CancellationToken ct = default);
    Task FillSecretRefAsync(string contextId, string refId, int epoch, string vaultKeyId, CancellationToken ct = default);
    Task<BrowserTakeoverResult> RequestUserTakeoverAsync(string contextId, string reason, CancellationToken ct = default);
    Task CloseContextAsync(string contextId, CancellationToken ct = default);

    // Single-context UI observation & legacy specialist helpers
    Task<SparkBrowserSessionSnapshot> NavigateAsync(string url, CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> FillFieldAsync(string fieldDescription, string value, bool isSensitive = false, CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> CaptureLiveSnapshotAsync(CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> InitiateUserTakeoverAsync(CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> ReleaseUserTakeoverAsync(CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> PauseAsync(CancellationToken ct = default);
    Task<SparkBrowserSessionSnapshot> ResumeAsync(CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);
    IReadOnlyList<SparkBrowserActionRecord> GetActionHistory();
}
