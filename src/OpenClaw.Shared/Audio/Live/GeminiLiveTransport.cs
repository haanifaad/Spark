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
/// Real full-duplex WebSocket transport for Gemini Multimodal Live API
/// (<c>BidiGenerateContent</c>), supporting setup handshake, realtime PCM audio upload,
/// inline audio delta playback, text transcript streaming, and barge-in signals.
/// </summary>
public sealed class GeminiLiveTransport : ISparkLiveTransport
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

    public GeminiLiveTransport(
        string model = "models/gemini-2.5-flash-native-audio-preview-12-2025",
        string? explicitApiKey = null,
        SparkCredentialVault? vault = null,
        IVoiceModeCredentialStore? voiceCredentials = null,
        Func<ClientWebSocket>? socketFactory = null)
    {
        _model = string.IsNullOrWhiteSpace(model)
            ? "models/gemini-2.5-flash-native-audio-preview-12-2025"
            : model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model : $"models/{model}";
        _explicitApiKey = explicitApiKey;
        _vault = vault ?? SparkCredentialVault.Default;
        _voiceCredentials = voiceCredentials;
        _socketFactory = socketFactory ?? (() => new ClientWebSocket());
    }

    public static string BuildDefaultEndpoint(string apiKey) =>
        $"wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent?key={Uri.EscapeDataString(apiKey)}";

    public async Task ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var apiKey = _explicitApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) && _voiceCredentials != null)
            apiKey = await _voiceCredentials.GetApiKeyAsync(VoiceCapabilityKind.Thinking, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(apiKey))
            apiKey = _vault.GetApiKey("google") ?? _vault.GetApiKey("gemini");

        string uriString;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            uriString = endpoint;
        }
        else if (!string.IsNullOrWhiteSpace(apiKey))
        {
            uriString = BuildDefaultEndpoint(apiKey);
        }
        else
        {
            throw new InvalidOperationException("No Gemini API key configured in SparkCredentialVault for GeminiLiveTransport.");
        }

        var ws = _socketFactory();
        await ws.ConnectAsync(new Uri(uriString), cancellationToken).ConfigureAwait(false);
        _ws = ws;
        _receiveCts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(ws, _receiveCts.Token));

        var setupJson = JsonSerializer.Serialize(new
        {
            setup = new
            {
                model = _model,
                generationConfig = new
                {
                    responseModalities = new[] { "AUDIO" }
                }
            }
        });
        await SendTextAsync(setupJson, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendAudioChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellationToken)
    {
        if (chunk.IsEmpty) return;
        var b64 = Convert.ToBase64String(chunk.Span);
        var json = JsonSerializer.Serialize(new
        {
            realtimeInput = new
            {
                mediaChunks = new[]
                {
                    new
                    {
                        mimeType = "audio/pcm;rate=16000",
                        data = b64
                    }
                }
            }
        });
        await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendControlMessageAsync(string type, string payload, CancellationToken cancellationToken)
    {
        string json = type?.ToLowerInvariant() switch
        {
            "interrupt" => JsonSerializer.Serialize(new
            {
                clientContent = new
                {
                    turns = Array.Empty<object>(),
                    turnComplete = false
                }
            }),
            "text" => JsonSerializer.Serialize(new
            {
                clientContent = new
                {
                    turns = new[]
                    {
                        new
                        {
                            role = "user",
                            parts = new[] { new { text = payload } }
                        }
                    },
                    turnComplete = true
                }
            }),
            _ => JsonSerializer.Serialize(new { control = new { type = type ?? "control", payload } })
        };
        await SendTextAsync(json, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        var ws = _ws;
        if (ws is not { State: WebSocketState.Open })
            throw new InvalidOperationException("GeminiLiveTransport is not connected.");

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

            if (root.TryGetProperty("setupComplete", out _))
            {
                ControlMessageReceived?.Invoke("setup_complete", "{}");
                return;
            }

            if (root.TryGetProperty("serverContent", out var content))
            {
                if (content.TryGetProperty("interrupted", out var intr) && intr.ValueKind == JsonValueKind.True)
                {
                    ControlMessageReceived?.Invoke("interrupted", "{}");
                }

                if (content.TryGetProperty("modelTurn", out var modelTurn) &&
                    modelTurn.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("inlineData", out var inlineData) &&
                            inlineData.TryGetProperty("data", out var dataEl) &&
                            dataEl.GetString() is string b64 &&
                            !string.IsNullOrEmpty(b64))
                        {
                            AudioChunkReceived?.Invoke(Convert.FromBase64String(b64));
                        }
                        if (part.TryGetProperty("text", out var textEl) &&
                            textEl.GetString() is string text &&
                            !string.IsNullOrEmpty(text))
                        {
                            ControlMessageReceived?.Invoke("transcript_delta", text);
                        }
                    }
                }

                if (content.TryGetProperty("turnComplete", out var tc) && tc.ValueKind == JsonValueKind.True)
                {
                    ControlMessageReceived?.Invoke("turn_complete", "{}");
                }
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
