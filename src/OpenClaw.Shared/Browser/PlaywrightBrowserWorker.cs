using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Browser;

/// <summary>
/// Hardened async multi-context Playwright browser worker backed by Windows Job Objects,
/// DNS-pinned SSRF protection, Accessibility @eN element targeting with DomSnapshotEpoch,
/// SparkCredentialVault secret isolation, and image history pruning.
/// </summary>
public sealed class PlaywrightBrowserWorker : ISparkBrowserWorker, IDisposable
{
    private const int PruneImagesAt = 20;
    private const int KeepImageResults = 2;
    private const string DefaultContextId = "default";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SparkBrowserSessionSnapshot _snapshot = new();
    private readonly List<SparkBrowserActionRecord> _actionHistory = [];
    private readonly ConcurrentDictionary<string, BrowserContextOptions> _contextOptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _workerScriptPath;
    private readonly SparkCredentialVault _vault;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _customDnsResolver;
    private readonly bool _allowLoopbackTestExemption;

    private WindowsJobObject? _jobObject;
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private bool _disposed;

    public bool Headless { get; set; } = true;
    public string? LastTextPreview { get; private set; }

    public PlaywrightBrowserWorker(
        string? workerScriptPath = null,
        SparkCredentialVault? vault = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? customDnsResolver = null,
        bool allowLoopbackTestExemption = false)
    {
        _workerScriptPath = workerScriptPath ?? ResolveWorkerScriptPath();
        _vault = vault ?? SparkCredentialVault.Default;
        _customDnsResolver = customDnsResolver;
        _allowLoopbackTestExemption = allowLoopbackTestExemption;
    }

    private static string ResolveWorkerScriptPath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Browser", "runtime", "browser_worker.py"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "src", "OpenClaw.Shared", "Browser", "runtime", "browser_worker.py")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "src", "OpenClaw.Shared", "Browser", "runtime", "browser_worker.py")),
            @"C:\Users\PC\Documents\Spark\Spark-main\src\OpenClaw.Shared\Browser\runtime\browser_worker.py"
        ];
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public async Task<string> CreateContextAsync(BrowserContextOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var contextId = string.IsNullOrWhiteSpace(options.ContextId)
            ? $"ctx_{Guid.NewGuid().ToString("N")[..8]}"
            : options.ContextId;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var effectiveExemption = options.AllowLoopbackTestExemption || _allowLoopbackTestExemption;
            var normalized = options with { ContextId = contextId, AllowLoopbackTestExemption = effectiveExemption };

            var resp = await SendIpcCommandAsync("create_context", new Dictionary<string, object?>
            {
                ["contextId"] = contextId,
                ["headless"] = normalized.Headless,
                ["viewportWidth"] = normalized.ViewportWidth,
                ["viewportHeight"] = normalized.ViewportHeight,
                ["allowLoopbackTestExemption"] = normalized.AllowLoopbackTestExemption
            }, ct).ConfigureAwait(false);

            using (resp)
            {
                if (!resp.RootElement.TryGetProperty("success", out var ok) || !ok.GetBoolean())
                {
                    var err = resp.RootElement.TryGetProperty("error", out var errEl) ? errEl.GetString() : "Failed to create browser context.";
                    throw new InvalidOperationException(err);
                }
            }

            _contextOptions[contextId] = normalized;
            _snapshot.ActiveContextId = contextId;
            return contextId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserAxSnapshot> NavigateAndSnapshotAsync(string contextId, string url, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextId);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var opts = _contextOptions.GetValueOrDefault(contextId);
        var allowLoopback = (opts?.AllowLoopbackTestExemption ?? false) || _allowLoopbackTestExemption;

        var pinned = await BrowserSsrfGuard.ValidateAndResolveAsync(url, _customDnsResolver, allowLoopback, ct).ConfigureAwait(false);
        if (!pinned.IsAllowed)
        {
            throw new UnauthorizedAccessException($"Navigation blocked by DNS-pinned SSRF guard: {pinned.BlockReason}");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Automated navigation blocked: user takeover is currently active.");

            _snapshot.State = SparkBrowserActivityState.Navigating;
            _snapshot.CurrentActionDescription = $"Navigating context '{contextId}' to {pinned.PunycodeHost}...";

            var resp = await SendIpcCommandAsync("navigate", new Dictionary<string, object?>
            {
                ["contextId"] = contextId,
                ["url"] = url,
                ["headless"] = opts?.Headless ?? Headless,
                ["allowLoopbackTestExemption"] = allowLoopback,
                ["screenshot"] = true
            }, ct).ConfigureAwait(false);

            return ApplyAxResponse(resp, contextId, "Navigate", url, pinned.PunycodeHost);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserAxSnapshot> ExecuteRefActionAsync(string contextId, BrowserRefAction action, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextId);
        ArgumentNullException.ThrowIfNull(action);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Automated interaction blocked: user takeover is currently active.");

            _snapshot.State = SparkBrowserActivityState.InteractingWithForm;
            _snapshot.CurrentActionDescription = $"Executing {action.ActionType} on {action.RefId} (epoch {action.ExpectedEpoch})...";

            var resp = await SendIpcCommandAsync("ref_action", new Dictionary<string, object?>
            {
                ["contextId"] = contextId,
                ["actionType"] = action.ActionType,
                ["refId"] = action.RefId,
                ["expectedEpoch"] = action.ExpectedEpoch,
                ["value"] = action.Value
            }, ct).ConfigureAwait(false);

            return ApplyAxResponse(resp, contextId, $"Ref_{action.ActionType}", _snapshot.ActiveUrl, $"{action.RefId}@epoch{action.ExpectedEpoch}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task FillSecretRefAsync(string contextId, string refId, int epoch, string vaultKeyId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextId);
        ArgumentException.ThrowIfNullOrWhiteSpace(refId);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultKeyId);

        var opts = _contextOptions.GetValueOrDefault(contextId);
        if (!string.IsNullOrWhiteSpace(opts?.AllowedSecretDomain) &&
            !BrowserSsrfGuard.DomainMatches(_snapshot.ActiveUrl, opts.AllowedSecretDomain))
        {
            throw new UnauthorizedAccessException(
                $"Secret injection blocked: active URL '{_snapshot.ActiveUrl}' does not match allowed domain '{opts.AllowedSecretDomain}'.");
        }

        var secretValue = _vault.GetApiKey(vaultKeyId);
        if (string.IsNullOrEmpty(secretValue))
            throw new InvalidOperationException($"Vault key '{vaultKeyId}' was not found or is empty.");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Secret injection blocked: user takeover is active.");

            var resp = await SendIpcCommandAsync("fill_secret", new Dictionary<string, object?>
            {
                ["contextId"] = contextId,
                ["refId"] = refId,
                ["expectedEpoch"] = epoch,
                ["secretValue"] = secretValue
            }, ct).ConfigureAwait(false);

            // Never record secretValue in action history or audit logs
            ApplyAxResponse(resp, contextId, "FillSecret", _snapshot.ActiveUrl, $"{refId} <- [REDACTED_VAULT:{vaultKeyId}]");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BrowserTakeoverResult> RequestUserTakeoverAsync(string contextId, string reason, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _snapshot.IsUserTakeoverActive = true;
            _snapshot.State = SparkBrowserActivityState.UserTakeover;
            _snapshot.CurrentActionDescription = $"User takeover active ({reason})";
            _snapshot.LastActivityAt = DateTimeOffset.UtcNow;

            if (_process != null && !_process.HasExited)
            {
                using var resp = await SendIpcCommandAsync("takeover", new Dictionary<string, object?>
                {
                    ["contextId"] = contextId,
                    ["active"] = true
                }, ct).ConfigureAwait(false);
            }

            _actionHistory.Add(new SparkBrowserActionRecord
            {
                ActionType = "UserTakeoverRequested",
                TargetUrl = _snapshot.ActiveUrl,
                SelectorOrDetails = $"{contextId}: {reason}",
                Success = true
            });

            return new BrowserTakeoverResult(contextId, true, reason, _snapshot.ActiveUrl);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CloseContextAsync(string contextId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contextId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _contextOptions.TryRemove(contextId, out _);
            if (_process != null && !_process.HasExited)
            {
                using var resp = await SendIpcCommandAsync("close_context", new Dictionary<string, object?>
                {
                    ["contextId"] = contextId
                }, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    // ── Legacy / Single-Context Wrapper APIs ──

    public async Task<SparkBrowserSessionSnapshot> NavigateAsync(string url, CancellationToken ct = default)
    {
        if (!_contextOptions.ContainsKey(DefaultContextId))
            await CreateContextAsync(new BrowserContextOptions(DefaultContextId, Headless, AllowLoopbackTestExemption: _allowLoopbackTestExemption), ct).ConfigureAwait(false);

        await NavigateAndSnapshotAsync(DefaultContextId, url, ct).ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<SparkBrowserSessionSnapshot> FillFieldAsync(
        string fieldDescription,
        string value,
        bool isSensitive = false,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Automated form filling blocked: user takeover is currently active.");

            _snapshot.State = SparkBrowserActivityState.InteractingWithForm;
            _snapshot.CurrentActionDescription = $"Filling field '{fieldDescription}'...";

            var targetCtx = string.IsNullOrWhiteSpace(_snapshot.ActiveContextId) ? DefaultContextId : _snapshot.ActiveContextId;
            var isCssSelector = fieldDescription.StartsWith('#') || fieldDescription.StartsWith('.') || fieldDescription.StartsWith('[');
            var fillParams = new Dictionary<string, object?>
            {
                ["contextId"] = targetCtx,
                ["value"] = value
            };
            if (isCssSelector)
                fillParams["selector"] = fieldDescription;
            else
                fillParams["field"] = fieldDescription;

            var resp = await SendIpcCommandAsync("fill", fillParams, ct).ConfigureAwait(false);

            var loggedDetails = isSensitive ? "[REDACTED_SECRET]" : value;
            ApplyAxResponse(resp, targetCtx, "FillField", _snapshot.ActiveUrl, $"{fieldDescription}: {loggedDetails}");
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> ClickAsync(string selectorOrText, bool bySelector = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Automated click blocked: user takeover is currently active.");

            _snapshot.State = SparkBrowserActivityState.InteractingWithForm;
            _snapshot.CurrentActionDescription = $"Clicking '{selectorOrText}'...";

            var targetCtx = string.IsNullOrWhiteSpace(_snapshot.ActiveContextId) ? DefaultContextId : _snapshot.ActiveContextId;
            var param = bySelector
                ? new Dictionary<string, object?> { ["contextId"] = targetCtx, ["selector"] = selectorOrText }
                : new Dictionary<string, object?> { ["contextId"] = targetCtx, ["text"] = selectorOrText };

            var resp = await SendIpcCommandAsync("click", param, ct).ConfigureAwait(false);
            ApplyAxResponse(resp, targetCtx, "Click", _snapshot.ActiveUrl, selectorOrText);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> CaptureLiveSnapshotAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process == null || _process.HasExited)
                return _snapshot;

            var resp = await SendIpcCommandAsync("snapshot_ax", new Dictionary<string, object?>
            {
                ["contextId"] = _snapshot.ActiveContextId
            }, ct).ConfigureAwait(false);
            ApplyAxResponse(resp, _snapshot.ActiveContextId, "Snapshot", _snapshot.ActiveUrl, "AX snapshot", throwOnFailure: false);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> InitiateUserTakeoverAsync(CancellationToken ct = default)
    {
        await RequestUserTakeoverAsync(_snapshot.ActiveContextId, "Manual operator takeover", ct).ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<SparkBrowserSessionSnapshot> ReleaseUserTakeoverAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _snapshot.IsUserTakeoverActive = false;
            _snapshot.State = SparkBrowserActivityState.Idle;
            _snapshot.CurrentActionDescription = "User released takeover: agent automation resumed.";
            _snapshot.LastActivityAt = DateTimeOffset.UtcNow;

            if (_process != null && !_process.HasExited)
            {
                using var resp = await SendIpcCommandAsync("takeover", new Dictionary<string, object?>
                {
                    ["contextId"] = _snapshot.ActiveContextId,
                    ["active"] = false
                }, ct).ConfigureAwait(false);
            }

            _actionHistory.Add(new SparkBrowserActionRecord
            {
                ActionType = "UserTakeoverReleased",
                TargetUrl = _snapshot.ActiveUrl,
                SelectorOrDetails = "User returned control to autonomous agent",
                Success = true
            });
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> PauseAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _snapshot.State = SparkBrowserActivityState.Paused;
            _snapshot.CurrentActionDescription = "Browser execution paused.";
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> ResumeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _snapshot.State = SparkBrowserActivityState.Idle;
            _snapshot.CurrentActionDescription = "Browser execution resumed.";
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_process != null && !_process.HasExited)
            {
                try
                {
                    using var _ = await SendIpcCommandAsync("close", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
                }
                catch { }
                try { _process.Kill(entireProcessTree: true); } catch { }
            }
            _process?.Dispose();
            _process = null;
            _jobObject?.Dispose();
            _jobObject = null;
            _stdin = null;
            _stdout = null;
            _contextOptions.Clear();
            _snapshot.State = SparkBrowserActivityState.Closed;
            _snapshot.CurrentActionDescription = "Browser session closed.";
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<SparkBrowserActionRecord> GetActionHistory() => _actionHistory.ToList();

    private void EnsureWorkerStarted()
    {
        if (_process != null && !_process.HasExited && _stdin != null && _stdout != null)
            return;

        if (!File.Exists(_workerScriptPath))
            throw new FileNotFoundException($"Playwright browser worker script not found at '{_workerScriptPath}'.");

        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = $"-u \"{_workerScriptPath}\"",
            WorkingDirectory = Path.GetDirectoryName(_workerScriptPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        _jobObject ??= new WindowsJobObject();
        _process = new Process { StartInfo = psi };
        _process.Start();
        _jobObject.AssignProcess(_process);

        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
    }

    private async Task<JsonDocument> SendIpcCommandAsync(string command, Dictionary<string, object?> parameters, CancellationToken ct)
    {
        EnsureWorkerStarted();

        var line = JsonSerializer.Serialize(new { command, @params = parameters });
        await _stdin!.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await _stdin.FlushAsync(ct).ConfigureAwait(false);

        var respLine = await _stdout!.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(respLine))
            throw new InvalidOperationException("Playwright browser worker returned empty response or exited unexpectedly.");

        return JsonDocument.Parse(respLine);
    }

    private BrowserAxSnapshot ApplyAxResponse(
        JsonDocument doc,
        string contextId,
        string actionType,
        string targetUrl,
        string details,
        bool throwOnFailure = true)
    {
        using (doc)
        {
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("success", out var sProp) && sProp.GetBoolean();
            var parsedSnap = ParseAxSnapshotElement(root, contextId);

            if (!ok)
            {
                var err = root.TryGetProperty("error", out var eProp) ? eProp.GetString() : "Browser action failed.";
                _actionHistory.Add(new SparkBrowserActionRecord
                {
                    ActionType = actionType,
                    TargetUrl = targetUrl,
                    SelectorOrDetails = details,
                    Success = false
                });
                _snapshot.State = SparkBrowserActivityState.Idle;
                _snapshot.CurrentActionDescription = $"Error: {err}";

                if (root.TryGetProperty("stale", out var staleProp) && staleProp.GetBoolean())
                {
                    int exp = root.TryGetProperty("expectedEpoch", out var expEl) ? expEl.GetInt32() : -1;
                    int act = root.TryGetProperty("actualEpoch", out var actEl) ? actEl.GetInt32() : parsedSnap.Epoch;
                    if (parsedSnap.Epoch > 0) ApplyParsedSnapshotToSessionState(parsedSnap);
                    throw new StaleElementRefException(err ?? "Stale element ref.", exp, act, parsedSnap);
                }

                if (throwOnFailure)
                    throw new InvalidOperationException(err);
                return parsedSnap;
            }

            ApplyParsedSnapshotToSessionState(parsedSnap);
            if (root.TryGetProperty("snapshot", out var snapEl) &&
                snapEl.TryGetProperty("textPreview", out var txtEl) &&
                txtEl.ValueKind == JsonValueKind.String)
            {
                LastTextPreview = txtEl.GetString();
            }

            _actionHistory.Add(new SparkBrowserActionRecord
            {
                ActionType = actionType,
                TargetUrl = parsedSnap.Url,
                SelectorOrDetails = details,
                Success = true
            });

            _snapshot.State = SparkBrowserActivityState.Idle;
            _snapshot.CurrentActionDescription = $"Loaded {parsedSnap.Title} ({parsedSnap.Url})";
            return parsedSnap;
        }
    }

    private void ApplyParsedSnapshotToSessionState(BrowserAxSnapshot ax)
    {
        _snapshot.ActiveContextId = ax.ContextId;
        _snapshot.DomSnapshotEpoch = ax.Epoch;
        _snapshot.ActiveUrl = ax.Url;
        _snapshot.PageTitle = ax.Title;
        _snapshot.AxRefs = ax.Refs;
        _snapshot.CompactMarkdownTree = ax.CompactMarkdownTree;

        if (!string.IsNullOrWhiteSpace(ax.Url) &&
            (_snapshot.NavigationHistory.Count == 0 || !string.Equals(_snapshot.NavigationHistory[^1], ax.Url, StringComparison.Ordinal)))
        {
            _snapshot.NavigationHistory.Add(ax.Url);
        }

        if (ax.ThumbnailPng != null && ax.ThumbnailPng.Length > 0)
        {
            var b64 = Convert.ToBase64String(ax.ThumbnailPng);
            _snapshot.LatestScreenshotBase64 = b64;
            _snapshot.ScreenshotRing.Add(b64);
            PruneScreenshotRing(_snapshot.ScreenshotRing);
        }

        _snapshot.LastActivityAt = DateTimeOffset.UtcNow;
    }

    internal static void PruneScreenshotRing(List<string> images)
    {
        if (images.Count >= PruneImagesAt)
        {
            int removeCount = images.Count - KeepImageResults;
            if (removeCount > 0)
                images.RemoveRange(0, removeCount);
        }
    }

    private static BrowserAxSnapshot ParseAxSnapshotElement(JsonElement root, string fallbackContextId)
    {
        if (!root.TryGetProperty("snapshot", out var snap))
        {
            return new BrowserAxSnapshot(fallbackContextId, 0, "about:blank", "New Tab", Array.Empty<AxNodeRef>(), string.Empty);
        }

        var ctxId = snap.TryGetProperty("contextId", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() ?? fallbackContextId : fallbackContextId;
        var epoch = snap.TryGetProperty("epoch", out var eEl) && eEl.ValueKind == JsonValueKind.Number ? eEl.GetInt32() : 0;
        var url = snap.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "about:blank" : "about:blank";
        var title = snap.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
        var md = snap.TryGetProperty("compactMarkdownTree", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? "" : "";

        byte[]? pngBytes = null;
        if (snap.TryGetProperty("screenshotBase64", out var sEl) && sEl.ValueKind == JsonValueKind.String)
        {
            var b64 = sEl.GetString();
            if (!string.IsNullOrEmpty(b64))
            {
                try { pngBytes = Convert.FromBase64String(b64); } catch { }
            }
        }

        var refs = new List<AxNodeRef>();
        if (snap.TryGetProperty("axRefs", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rArr.EnumerateArray())
            {
                refs.Add(new AxNodeRef(
                    RefId: r.TryGetProperty("refId", out var rid) ? rid.GetString() ?? "" : "",
                    Role: r.TryGetProperty("role", out var rl) ? rl.GetString() ?? "" : "",
                    Name: r.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "",
                    Value: r.TryGetProperty("value", out var vl) && vl.ValueKind == JsonValueKind.String ? vl.GetString() : null,
                    SelectorHint: r.TryGetProperty("selectorHint", out var sh) && sh.ValueKind == JsonValueKind.String ? sh.GetString() : null,
                    IsPassword: r.TryGetProperty("isPassword", out var pw) && pw.ValueKind == JsonValueKind.True,
                    X: r.TryGetProperty("x", out var xv) && xv.ValueKind == JsonValueKind.Number ? xv.GetDouble() : 0,
                    Y: r.TryGetProperty("y", out var yv) && yv.ValueKind == JsonValueKind.Number ? yv.GetDouble() : 0,
                    Width: r.TryGetProperty("width", out var wv) && wv.ValueKind == JsonValueKind.Number ? wv.GetDouble() : 0,
                    Height: r.TryGetProperty("height", out var hv) && hv.ValueKind == JsonValueKind.Number ? hv.GetDouble() : 0));
            }
        }

        return new BrowserAxSnapshot(ctxId, epoch, url, title, refs, md, pngBytes);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseAsync(CancellationToken.None).ConfigureAwait(false);
        _gate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { CloseAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        _gate.Dispose();
    }
}
