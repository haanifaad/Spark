using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.Browser;

public sealed record PairedBrowserExtensionRecord(
    string ExtensionId,
    string BrowserName,
    string TokenHash,
    DateTimeOffset PairedAtUtc,
    bool Enabled,
    int? PermittedTabId = null);

public sealed class TabPermissionRevokedException : UnauthorizedAccessException
{
    public TabPermissionRevokedException(string message = "Tab permission was revoked or inactive.")
        : base(message) { }
}

/// <summary>
/// Loopback WebSocket bridge for the opt-in Edge/Chrome MV3 extension (`extensions/spark-browser-bridge`).
/// Enforces Host + Extension Origin pinning, constant-time Pairing Token validation,
/// explicit activeTab session tokens, and zero disk cookie-DB access.
/// </summary>
public sealed class ExtensionBridgeServer : IAsyncDisposable, IDisposable
{
    private readonly SparkCredentialVault _vault;
    private readonly HashSet<string> _allowedExtensionIds;
    private readonly string _pairingToken;
    private readonly string _tokenHashHex;
    private readonly ConcurrentDictionary<string, PairedBrowserExtensionRecord> _pairedRecords = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRpcs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private WebSocket? _activeSocket;
    private PairedBrowserExtensionRecord? _activeRecord;
    private string? _activeSessionToken;
    private int _activeTabId;
    private bool _disposed;

    public const string VaultTokenKey = "browser_extension_pairing_token";

    public int Port { get; private set; }
    public string Endpoint => $"ws://127.0.0.1:{Port}/";
    public string PairingToken => _pairingToken;
    public bool IsConnected => _activeSocket is { State: WebSocketState.Open } && _activeRecord is { Enabled: true };
    public PairedBrowserExtensionRecord? ActivePairedExtension => _activeRecord;

    public event EventHandler<PairedBrowserExtensionRecord>? ExtensionPaired;
    public event EventHandler<string>? AccessRevoked;

    public ExtensionBridgeServer(
        int port = 0,
        string? pairingToken = null,
        IEnumerable<string>? allowedExtensionIds = null,
        SparkCredentialVault? vault = null)
    {
        _vault = vault ?? SparkCredentialVault.Default;
        Port = port == 0 ? AllocateEphemeralLoopbackPort() : port;

        if (!string.IsNullOrWhiteSpace(pairingToken))
        {
            _pairingToken = pairingToken.Trim();
        }
        else
        {
            var existing = _vault.GetApiKey(VaultTokenKey);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                _pairingToken = existing;
            }
            else
            {
                _pairingToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                _vault.SetApiKey(VaultTokenKey, _pairingToken);
            }
        }

        _tokenHashHex = ComputeSha256Hex(_pairingToken);
        _allowedExtensionIds = new HashSet<string>(
            allowedExtensionIds ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    public void Start()
    {
        if (_listener != null) return;
        _cts = new CancellationTokenSource();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Start();
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public bool IsOriginAuthorized(string? originHeader)
    {
        // Browser MV3 service workers/popups send `chrome-extension://<id>` or `extension://<id>`
        if (string.IsNullOrWhiteSpace(originHeader))
            return false;

        if (!Uri.TryCreate(originHeader.Trim(), UriKind.Absolute, out var originUri))
            return false;

        if (!originUri.Scheme.Equals("chrome-extension", StringComparison.OrdinalIgnoreCase) &&
            !originUri.Scheme.Equals("extension", StringComparison.OrdinalIgnoreCase))
        {
            return false; // Rejects http://, https:// web origins unconditionally!
        }

        if (_allowedExtensionIds.Count > 0 && !_allowedExtensionIds.Contains(originUri.Host))
            return false;

        return !string.IsNullOrWhiteSpace(originUri.Host);
    }

    public bool VerifyPairingToken(string? candidateToken)
    {
        if (string.IsNullOrEmpty(candidateToken)) return false;
        var candidateHash = Encoding.UTF8.GetBytes(ComputeSha256Hex(candidateToken.Trim()));
        var expectedHash = Encoding.UTF8.GetBytes(_tokenHashHex);
        return CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash);
    }

    public async Task<BrowserAxSnapshot> CaptureTabAxSnapshotAsync(CancellationToken ct = default)
    {
        var res = await SendRpcAsync("snapshot_ax", new Dictionary<string, object?>(), ct).ConfigureAwait(false);
        return ParseSnapshot(res);
    }

    public async Task<BrowserAxSnapshot> ExecuteTabRefActionAsync(BrowserRefAction action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var cmd = action.ActionType.Equals("fill", StringComparison.OrdinalIgnoreCase) ? "fill_ref" : "click_ref";
        var res = await SendRpcAsync(cmd, new Dictionary<string, object?>
        {
            ["refId"] = action.RefId,
            ["expectedEpoch"] = action.ExpectedEpoch,
            ["value"] = action.Value
        }, ct).ConfigureAwait(false);
        return ParseSnapshot(res);
    }

    public async Task RevokeTabAccessAsync(CancellationToken ct = default)
    {
        var sock = _activeSocket;
        if (_activeRecord != null)
            _activeRecord = _activeRecord with { Enabled = false };
        _activeSessionToken = null;
        _activeSocket = null;

        if (sock is { State: WebSocketState.Open or WebSocketState.CloseReceived })
        {
            try
            {
                using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                closeCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                await sock.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Access revoked by operator", closeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                try { sock.Abort(); } catch { }
            }
        }
        AccessRevoked?.Invoke(this, "Operator revoked extension tab access.");
    }

    private async Task<JsonElement> SendRpcAsync(string command, Dictionary<string, object?> @params, CancellationToken ct)
    {
        var sock = _activeSocket;
        if (sock is not { State: WebSocketState.Open } || _activeRecord is not { Enabled: true } || string.IsNullOrEmpty(_activeSessionToken))
            throw new TabPermissionRevokedException("No paired active browser extension tab is permitted.");

        var rpcId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[rpcId] = tcs;

        try
        {
            var frame = JsonSerializer.Serialize(new
            {
                type = "rpc",
                id = rpcId,
                tabId = _activeTabId,
                userActivatedSessionToken = _activeSessionToken,
                command,
                @params
            });
            var bytes = Encoding.UTF8.GetBytes(frame);

            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await sock.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var tReg = timeoutCts.Token.Register(() => tcs.TrySetException(new TimeoutException("Extension bridge RPC timed out.")));

            var respEl = await tcs.Task.ConfigureAwait(false);
            bool ok = respEl.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            if (!ok)
            {
                var errCode = respEl.TryGetProperty("errorCode", out var ecEl) ? ecEl.GetString() : null;
                var errMsg = respEl.TryGetProperty("error", out var emEl) ? emEl.GetString() : "Extension RPC failed.";
                if (string.Equals(errCode, "TabPermissionRevoked", StringComparison.OrdinalIgnoreCase))
                    throw new TabPermissionRevokedException(errMsg ?? "TabPermissionRevoked");
                if (string.Equals(errCode, "StaleElementRef", StringComparison.OrdinalIgnoreCase))
                    throw new StaleElementRefException(errMsg ?? "StaleElementRef", -1, -1);
                throw new InvalidOperationException(errMsg);
            }

            return respEl;
        }
        finally
        {
            _pendingRpcs.TryRemove(rpcId, out _);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleConnectionAsync(ctx, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            if (ctx.Request.RemoteEndPoint?.Address is not { } remote || !IPAddress.IsLoopback(remote))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            var origin = ctx.Request.Headers["Origin"];
            if (!IsOriginAuthorized(origin) || !ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.Close();
                return;
            }

            var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            var ws = wsCtx.WebSocket;
            await ReceiveExtensionMessagesAsync(ws, ct).ConfigureAwait(false);
        }
        catch
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task ReceiveExtensionMessagesAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[1024 * 256];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close)
            {
                if (_activeSocket == ws)
                {
                    _activeSocket = null;
                    _activeRecord = null;
                }
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct).ConfigureAwait(false);
                break;
            }

            var json = Encoding.UTF8.GetString(buffer, 0, res.Count);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var msgType = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;

            if (msgType == "pair_hello")
            {
                var token = root.TryGetProperty("pairingToken", out var ptEl) ? ptEl.GetString() : null;
                var extId = root.TryGetProperty("extensionId", out var eidEl) ? eidEl.GetString() ?? "unknown" : "unknown";
                var browser = root.TryGetProperty("browserName", out var bnEl) ? bnEl.GetString() ?? "Chromium" : "Chromium";
                var sessTok = root.TryGetProperty("userActivatedSessionToken", out var stEl) ? stEl.GetString() : null;
                int tabId = root.TryGetProperty("tabId", out var tidEl) && tidEl.ValueKind == JsonValueKind.Number ? tidEl.GetInt32() : 0;

                if (!VerifyPairingToken(token) || string.IsNullOrWhiteSpace(sessTok) ||
                    (_allowedExtensionIds.Count > 0 && !_allowedExtensionIds.Contains(extId)))
                {
                    var rej = Encoding.UTF8.GetBytes("{\"type\":\"pair_ack\",\"ok\":false,\"error\":\"Invalid pairing token or extension ID\"}");
                    await ws.SendAsync(rej, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Unauthorized", ct).ConfigureAwait(false); } catch { }
                    break;
                }

                var rec = new PairedBrowserExtensionRecord(extId, browser, _tokenHashHex, DateTimeOffset.UtcNow, true, tabId);
                _pairedRecords[extId] = rec;
                _activeRecord = rec;
                _activeSocket = ws;
                _activeSessionToken = sessTok;
                _activeTabId = tabId;

                var ack = Encoding.UTF8.GetBytes("{\"type\":\"pair_ack\",\"ok\":true}");
                await ws.SendAsync(ack, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                ExtensionPaired?.Invoke(this, rec);
                continue;
            }

            if (msgType == "rpc_result" &&
                root.TryGetProperty("id", out var idEl) &&
                idEl.GetString() is string rpcId &&
                _pendingRpcs.TryGetValue(rpcId, out var tcs))
            {
                tcs.TrySetResult(root.Clone());
            }
        }
    }

    private static BrowserAxSnapshot ParseSnapshot(JsonElement root)
    {
        if (!root.TryGetProperty("snapshot", out var snap))
            return new BrowserAxSnapshot("extension_tab", 0, "about:blank", "", Array.Empty<AxNodeRef>(), string.Empty);

        var ctx = snap.TryGetProperty("contextId", out var cEl) ? cEl.GetString() ?? "extension_tab" : "extension_tab";
        var epoch = snap.TryGetProperty("epoch", out var eEl) ? eEl.GetInt32() : 0;
        var url = snap.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
        var title = snap.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
        var md = snap.TryGetProperty("compactMarkdownTree", out var mEl) ? mEl.GetString() ?? "" : "";

        var refs = new List<AxNodeRef>();
        if (snap.TryGetProperty("refs", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in arr.EnumerateArray())
            {
                refs.Add(new AxNodeRef(
                    r.TryGetProperty("refId", out var rid) ? rid.GetString() ?? "" : "",
                    r.TryGetProperty("role", out var rl) ? rl.GetString() ?? "" : "",
                    r.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "",
                    IsPassword: r.TryGetProperty("isPassword", out var pw) && pw.ValueKind == JsonValueKind.True,
                    X: r.TryGetProperty("x", out var xv) ? xv.GetDouble() : 0,
                    Y: r.TryGetProperty("y", out var yv) ? yv.GetDouble() : 0,
                    Width: r.TryGetProperty("width", out var wv) ? wv.GetDouble() : 0,
                    Height: r.TryGetProperty("height", out var hv) ? hv.GetDouble() : 0));
            }
        }
        return new BrowserAxSnapshot(ctx, epoch, url, title, refs, md);
    }

    private static string ComputeSha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static int AllocateEphemeralLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await RevokeTabAccessAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _sendGate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        try { _listener?.Stop(); } catch { }
        _cts?.Dispose();
        _sendGate.Dispose();
    }
}
