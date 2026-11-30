using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Browser;

/// <summary>
/// Real Playwright-backed browser automation worker communicating over JSON-line IPC.
/// Replaces simulated in-memory browser navigation with live Chromium rendering, DOM extraction,
/// form interaction, click/scroll actions, and real PNG screenshots.
/// </summary>
public sealed class PlaywrightBrowserWorker : ISparkBrowserWorker, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SparkBrowserSessionSnapshot _snapshot = new();
    private readonly List<SparkBrowserActionRecord> _actionHistory = [];
    private readonly string _workerScriptPath;
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;

    public bool Headless { get; set; } = true;
    public string? LastTextPreview { get; private set; }

    public PlaywrightBrowserWorker(string? workerScriptPath = null)
    {
        _workerScriptPath = workerScriptPath ?? ResolveWorkerScriptPath();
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

    public async Task<SparkBrowserSessionSnapshot> NavigateAsync(string url, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only HTTP and HTTPS URLs are permitted.", nameof(url));
        }

        var (allowed, ssrfReason) = BrowserSsrfGuard.CheckUrl(url);
        if (!allowed)
        {
            throw new UnauthorizedAccessException($"Navigation blocked by SSRF guard: {ssrfReason}");
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_snapshot.IsUserTakeoverActive)
                throw new InvalidOperationException("Automated navigation blocked: user takeover is currently active.");

            _snapshot.State = SparkBrowserActivityState.Navigating;
            _snapshot.CurrentActionDescription = $"Navigating to {uri.Host}...";

            var resp = await SendIpcCommandAsync("navigate", new Dictionary<string, object?>
            {
                ["url"] = url,
                ["headless"] = Headless,
                ["screenshot"] = true
            }, ct).ConfigureAwait(false);

            ApplySnapshotResponse(resp, "Navigate", url, uri.Host);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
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

            var resp = await SendIpcCommandAsync("fill", new Dictionary<string, object?>
            {
                ["field"] = fieldDescription,
                ["value"] = value
            }, ct).ConfigureAwait(false);

            var loggedDetails = isSensitive ? "[REDACTED_SECRET]" : value;
            ApplySnapshotResponse(resp, "FillField", _snapshot.ActiveUrl, $"{fieldDescription}: {loggedDetails}");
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

            var param = bySelector
                ? new Dictionary<string, object?> { ["selector"] = selectorOrText }
                : new Dictionary<string, object?> { ["text"] = selectorOrText };

            var resp = await SendIpcCommandAsync("click", param, ct).ConfigureAwait(false);
            ApplySnapshotResponse(resp, "Click", _snapshot.ActiveUrl, selectorOrText);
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

            var resp = await SendIpcCommandAsync("snapshot", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
            if (resp.RootElement.TryGetProperty("success", out var ok) && ok.GetBoolean())
            {
                ApplySnapshotFields(resp.RootElement);
            }
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SparkBrowserSessionSnapshot> InitiateUserTakeoverAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _snapshot.IsUserTakeoverActive = true;
            _snapshot.State = SparkBrowserActivityState.UserTakeover;
            _snapshot.CurrentActionDescription = "User takeover active: manual user interaction in progress.";
            _snapshot.LastActivityAt = DateTimeOffset.UtcNow;

            _actionHistory.Add(new SparkBrowserActionRecord
            {
                ActionType = "UserTakeoverInitiated",
                TargetUrl = _snapshot.ActiveUrl,
                SelectorOrDetails = "User assumed control of browser session",
                Success = true
            });
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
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
                    await SendIpcCommandAsync("close", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
                }
                catch { }
                try { _process.Kill(entireProcessTree: true); } catch { }
            }
            _process?.Dispose();
            _process = null;
            _stdin = null;
            _stdout = null;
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

        _process = new Process { StartInfo = psi };
        _process.Start();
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
            throw new InvalidOperationException("Browser worker returned empty response or exited unexpectedly.");

        return JsonDocument.Parse(respLine);
    }

    private void ApplySnapshotResponse(JsonDocument doc, string actionType, string targetUrl, string details)
    {
        using (doc)
        {
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("success", out var sProp) && sProp.GetBoolean();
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
                throw new InvalidOperationException(err);
            }

            ApplySnapshotFields(root);
            _actionHistory.Add(new SparkBrowserActionRecord
            {
                ActionType = actionType,
                TargetUrl = _snapshot.ActiveUrl,
                SelectorOrDetails = details,
                Success = true
            });
            _snapshot.State = SparkBrowserActivityState.Idle;
            _snapshot.CurrentActionDescription = $"Loaded {_snapshot.PageTitle} ({_snapshot.ActiveUrl})";
        }
    }

    private void ApplySnapshotFields(JsonElement root)
    {
        if (!root.TryGetProperty("snapshot", out var snap)) return;
        if (snap.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
        {
            var u = urlEl.GetString() ?? _snapshot.ActiveUrl;
            _snapshot.ActiveUrl = u;
            if (_snapshot.NavigationHistory.Count == 0 || !string.Equals(_snapshot.NavigationHistory[^1], u, StringComparison.Ordinal))
                _snapshot.NavigationHistory.Add(u);
        }
        if (snap.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
            _snapshot.PageTitle = titleEl.GetString() ?? _snapshot.PageTitle;
        if (snap.TryGetProperty("textPreview", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
            LastTextPreview = txtEl.GetString();
        if (snap.TryGetProperty("screenshotBase64", out var shotEl) && shotEl.ValueKind == JsonValueKind.String)
            _snapshot.LatestScreenshotBase64 = shotEl.GetString();
        _snapshot.LastActivityAt = DateTimeOffset.UtcNow;
    }

    public void Dispose()
    {
        try { CloseAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        _gate.Dispose();
    }
}
