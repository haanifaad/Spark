using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.VoiceMode;

namespace OpenClaw.Shared.Audio.Live;

/// <summary>
/// Real full-duplex WebSocket transport for OpenAI Realtime Audio API (`wss://api.openai.com/v1/realtime`).
/// Supports bidirectional PCM audio streaming, transcript deltas, and server-side response cancellation.
/// </summary>
public sealed class OpenAIRealtimeTransport : ISparkLiveTransport
{
    private readonly Func<ClientWebSocket> _socketFactory;
    private readonly SparkCredentialVault _vault;
    private readonly IVoiceModeCredentialStore? _voiceCredentials;
    private readonly string? _explicitApiKey;
    private readonly string _model;
    private readonly SemaphoreSlim _sendGate = new(1, 1);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private bool _disposed;

    public bool IsConnected => _ws is { State: WebSocketState.Open };

    public event Action<ReadOnlyMemory<byte>>? AudioChunkReceived;
    public event Action<string, string>? ControlMessageReceived;
    public event Action<Exception>? TransportError;
    public event Action? Disconnected;

    public OpenAIRealtimeTransport(
        string model = "gpt-4o-realtime-preview",
        string? explicitApiKey = null,
        SparkCredentialVault? vault = null,
        IVoiceModeCredentialStore? voiceCredentials = null,
        Func<ClientWebSocket>? socketFactory = null)
    {
        _model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-realtime-preview" : model;
        _explicitApiKey = explicitApiKey;
        _vault = vault ?? SparkCredentialVault.Default;
        _voiceCredentials = voiceCredentials;
        _socketFactory = socketFactory ?? (() => new ClientWebSocket());
    }

    public static string BuildDefaultEndpoint(string model = "gpt-4o-realtime-preview") =>
        $"wss://api.openai.com/v1/realtime?model={Uri.EscapeDataString(model)}";

    public async Task ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var uriString = string.IsNullOrWhiteSpace(endpoint) ? BuildDefaultEndpoint(_model) : endpoint;
        var uri = new Uri(uriString);

        var apiKey = _explicitApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) && _voiceCredentials != null)
            apiKey = await _voiceCredentials.GetApiKeyAsync(VoiceCapabilityKind.Thinking, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey))
            apiKey = _vault.GetApiKey("openai");

        var ws = _socketFactory();
        if (!string.IsNullOrWhiteSpace(apiKey))
            ws.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
        ws.Options.SetRequestHeader("OpenAI-Beta", "realtime=v1");

        await ws.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        _ws = ws;
        _receiveCts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(ws, _receiveCts.Token));
    }

    public async Task SendAudioChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken)
    {
        if (chunk.IsEmpty) return;
        var b64 = Convert.ToBase64String(chunk.Span);
        var json = JsonSerializer.Serialize(new
        {
            type = "input_audio_buffer.append",
            audio = b64
        });
        await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendControlMessageAsync(string type, string payload, CancellationToken cancellationToken)
    {
        string json = type?.ToLowerInvariant() switch
        {
            "interrupt" or "response.cancel" => "{\"type\":\"response.cancel\"}",
            "commit" => "{\"type\":\"input_audio_buffer.commit\"}",
            "response.create" => "{\"type\":\"response.create\"}",
            _ => JsonSerializer.Serialize(new { type = type ?? "control", payload })
        };
        await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open })
            throw new InvalidOperationException("OpenAIRealtimeTransport is not connected.");

        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Disconnected?.Invoke();
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (ms.Length == 0) continue;
                var json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                ProcessInboundJson(json);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TransportError?.Invoke(ex);
        }
    }

    internal void ProcessInboundJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var msgType = typeEl.GetString() ?? string.Empty;

            if ((msgType == "response.audio.delta" || msgType == "response.output_audio.delta") &&
                root.TryGetProperty("delta", out var deltaEl) &&
                deltaEl.GetString() is string b64 &&
                !string.IsNullOrEmpty(b64))
            {
                var pcm = Convert.FromBase64String(b64);
                AudioChunkReceived?.Invoke(pcm);
            }
            else if ((msgType == "response.audio_transcript.delta" || msgType == "response.text.delta") &&
                     root.TryGetProperty("delta", out var txtEl) &&
                     txtEl.GetString() is string textDelta)
            {
                ControlMessageReceived?.Invoke("transcript_delta", textDelta);
            }
            else if (msgType == "input_audio_buffer.speech_started")
            {
                ControlMessageReceived?.Invoke("user_speech_started", "{}");
            }
            else if (msgType == "response.done" || msgType == "response.audio.done")
            {
                ControlMessageReceived?.Invoke("turn_complete", "{}");
            }
            else if (msgType == "error")
            {
                var msg = root.TryGetProperty("error", out var errObj) && errObj.TryGetProperty("message", out var mEl)
                    ? mEl.GetString()
                    : json;
                TransportError?.Invoke(new InvalidOperationException($"OpenAI Realtime error: {msg}"));
            }
        }
        catch (Exception ex)
        {
            TransportError?.Invoke(ex);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        _receiveCts?.Cancel();
        var ws = _ws;
        _ws = null;
        if (ws != null)
        {
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(500);
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnect", cts.Token).ConfigureAwait(false);
                }
                catch { ws.Abort(); }
            }
            ws.Dispose();
        }
        if (_receiveTask != null)
        {
            try { await _receiveTask.ConfigureAwait(false); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
        _receiveCts?.Dispose();
        _sendGate.Dispose();
    }
}
