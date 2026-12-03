using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;

namespace OpenClaw.Shared.Capabilities;

/// <summary>
/// Isolated browser capability delegating strictly to real Playwright (<see cref="ISparkBrowserWorker"/>)
/// with DNS-pinned SSRF egress defense and per-capability browser context isolation.
/// Zero in-memory HTML/DOM simulation.
/// </summary>
public sealed class IsolatedBrowserCapability : NodeCapabilityBase, IAsyncDisposable
{
    public const string NavigateCommand = "browser.navigate";
    public const string ClickCommand = "browser.click";
    public const string TypeCommand = "browser.type";
    public const string ExtractCommand = "browser.extract";
    public const string ScreenshotCommand = "browser.screenshot";

    private static readonly string[] SupportedCommands =
    [
        NavigateCommand,
        ClickCommand,
        TypeCommand,
        ExtractCommand,
        ScreenshotCommand
    ];

    private readonly string _profileDirectory;
    private readonly ISparkBrowserWorker _worker;
    private readonly bool _ownsWorker;
    private readonly bool _allowLoopbackTestExemption;
    private string? _contextId;

    public override string Category => "browser";
    public override IReadOnlyList<string> Commands => SupportedCommands;

    public IsolatedBrowserCapability(
        IOpenClawLogger logger,
        string? profileDirectory = null,
        ISparkBrowserWorker? browserWorker = null,
        bool allowLoopbackTestExemption = false)
        : base(logger)
    {
        _profileDirectory = profileDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SPARK",
            "BrowserProfiles",
            "AgentProfile");

        Directory.CreateDirectory(_profileDirectory);
        _allowLoopbackTestExemption = allowLoopbackTestExemption;
        if (browserWorker != null)
        {
            _worker = browserWorker;
            _ownsWorker = false;
        }
        else
        {
            _worker = new PlaywrightBrowserWorker(allowLoopbackTestExemption: allowLoopbackTestExemption);
            _ownsWorker = true;
        }
    }

    public override Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request)
        => ExecuteAsync(request, CancellationToken.None);

    public override async Task<NodeInvokeResponse> ExecuteAsync(NodeInvokeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return request.Command switch
        {
            NavigateCommand => await HandleNavigateAsync(request.Args, cancellationToken).ConfigureAwait(false),
            ClickCommand => await HandleClickAsync(request.Args, cancellationToken).ConfigureAwait(false),
            TypeCommand => await HandleTypeAsync(request.Args, cancellationToken).ConfigureAwait(false),
            ExtractCommand => await HandleExtractAsync(request.Args, cancellationToken).ConfigureAwait(false),
            ScreenshotCommand => await HandleScreenshotAsync(cancellationToken).ConfigureAwait(false),
            _ => Error($"Unknown browser command '{request.Command}'.")
        };
    }

    private async Task<string> EnsureContextAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_contextId))
            return _contextId;

        _contextId = await _worker.CreateContextAsync(new BrowserContextOptions(
            ContextId: $"cap_{Guid.NewGuid().ToString("N")[..8]}",
            Headless: true,
            EphemeralProfile: true,
            AllowLoopbackTestExemption: _allowLoopbackTestExemption), ct).ConfigureAwait(false);
        return _contextId;
    }

    private async Task<NodeInvokeResponse> HandleNavigateAsync(JsonElement args, CancellationToken ct)
    {
        var url = GetStringArg(args, "url");
        if (string.IsNullOrWhiteSpace(url))
            return Error("Missing required argument 'url'.");

        var pinned = await BrowserSsrfGuard.ValidateAndResolveAsync(
            url,
            allowLoopbackTestExemption: _allowLoopbackTestExemption,
            ct: ct).ConfigureAwait(false);

        if (!pinned.IsAllowed)
        {
            Logger.Warn($"Blocked SSRF browser navigation to '{url}': {pinned.BlockReason}");
            return new NodeInvokeResponse
            {
                Ok = false,
                Error = $"Navigation blocked by SSRF policy: {pinned.BlockReason}",
                ErrorCode = "SSRF_EGRESS_BLOCKED"
            };
        }

        try
        {
            var ctxId = await EnsureContextAsync(ct).ConfigureAwait(false);
            var axSnap = await _worker.NavigateAndSnapshotAsync(ctxId, url, ct).ConfigureAwait(false);

            return Success(new
            {
                url = axSnap.Url,
                title = axSnap.Title,
                epoch = axSnap.Epoch,
                axTree = axSnap.CompactMarkdownTree,
                refCount = axSnap.Refs.Count,
                profileDir = _profileDirectory,
                engine = "Playwright"
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            return new NodeInvokeResponse
            {
                Ok = false,
                Error = ex.Message,
                ErrorCode = "SSRF_EGRESS_BLOCKED"
            };
        }
        catch (Exception ex)
        {
            return Error($"Playwright navigation failed: {ex.Message}");
        }
    }

    private async Task<NodeInvokeResponse> HandleClickAsync(JsonElement args, CancellationToken ct)
    {
        var refId = GetStringArg(args, "refId");
        var selector = GetStringArg(args, "selector");
        int expectedEpoch = args.TryGetProperty("epoch", out var epEl) && epEl.ValueKind == JsonValueKind.Number
            ? epEl.GetInt32()
            : -1;

        try
        {
            var ctxId = await EnsureContextAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(refId))
            {
                if (expectedEpoch < 0)
                {
                    var live = await _worker.CaptureLiveSnapshotAsync(ct).ConfigureAwait(false);
                    expectedEpoch = live.DomSnapshotEpoch;
                }
                var snap = await _worker.ExecuteRefActionAsync(ctxId, new BrowserRefAction("click", refId, expectedEpoch), ct).ConfigureAwait(false);
                return Success(new { url = snap.Url, epoch = snap.Epoch, axTree = snap.CompactMarkdownTree });
            }

            if (!string.IsNullOrWhiteSpace(selector) && _worker is PlaywrightBrowserWorker pw)
            {
                var snap = await pw.ClickAsync(selector, bySelector: true, ct).ConfigureAwait(false);
                return Success(new { url = snap.ActiveUrl, epoch = snap.DomSnapshotEpoch, axTree = snap.CompactMarkdownTree });
            }

            return Error("Missing required argument 'refId' or 'selector'.");
        }
        catch (Exception ex)
        {
            return Error($"Click failed: {ex.Message}");
        }
    }

    private async Task<NodeInvokeResponse> HandleTypeAsync(JsonElement args, CancellationToken ct)
    {
        var refId = GetStringArg(args, "refId");
        var selector = GetStringArg(args, "selector");
        var text = GetStringArg(args, "text");
        int expectedEpoch = args.TryGetProperty("epoch", out var epEl) && epEl.ValueKind == JsonValueKind.Number
            ? epEl.GetInt32()
            : -1;

        if (string.IsNullOrEmpty(text))
            return Error("Missing required argument 'text'.");

        try
        {
            var ctxId = await EnsureContextAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(refId))
            {
                if (expectedEpoch < 0)
                {
                    var live = await _worker.CaptureLiveSnapshotAsync(ct).ConfigureAwait(false);
                    expectedEpoch = live.DomSnapshotEpoch;
                }
                var snap = await _worker.ExecuteRefActionAsync(ctxId, new BrowserRefAction("fill", refId, expectedEpoch, text), ct).ConfigureAwait(false);
                return Success(new { url = snap.Url, epoch = snap.Epoch, axTree = snap.CompactMarkdownTree });
            }

            if (!string.IsNullOrWhiteSpace(selector))
            {
                var snap = await _worker.FillFieldAsync(selector, text, isSensitive: false, ct).ConfigureAwait(false);
                return Success(new { url = snap.ActiveUrl, epoch = snap.DomSnapshotEpoch, axTree = snap.CompactMarkdownTree });
            }

            return Error("Missing required argument 'refId' or 'selector'.");
        }
        catch (Exception ex)
        {
            return Error($"Type failed: {ex.Message}");
        }
    }

    private async Task<NodeInvokeResponse> HandleExtractAsync(JsonElement args, CancellationToken ct)
    {
        try
        {
            var snap = await _worker.CaptureLiveSnapshotAsync(ct).ConfigureAwait(false);
            return Success(new
            {
                url = snap.ActiveUrl,
                title = snap.PageTitle,
                epoch = snap.DomSnapshotEpoch,
                axTree = snap.CompactMarkdownTree,
                refs = snap.AxRefs.Select(r => new { r.RefId, r.Role, r.Name }).ToArray()
            });
        }
        catch (Exception ex)
        {
            return Error($"Extract failed: {ex.Message}");
        }
    }

    private async Task<NodeInvokeResponse> HandleScreenshotAsync(CancellationToken ct)
    {
        try
        {
            var snap = await _worker.CaptureLiveSnapshotAsync(ct).ConfigureAwait(false);
            return Success(new
            {
                url = snap.ActiveUrl,
                epoch = snap.DomSnapshotEpoch,
                format = "png",
                hasScreenshot = !string.IsNullOrEmpty(snap.LatestScreenshotBase64),
                imageBase64 = snap.LatestScreenshotBase64
            });
        }
        catch (Exception ex)
        {
            return Error($"Screenshot failed: {ex.Message}");
        }
    }

    private static string? GetStringArg(JsonElement args, string propName)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        return args.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (!string.IsNullOrEmpty(_contextId))
        {
            try { await _worker.CloseContextAsync(_contextId).ConfigureAwait(false); } catch { }
        }
        if (_ownsWorker)
        {
            await _worker.DisposeAsync().ConfigureAwait(false);
        }
    }
}
