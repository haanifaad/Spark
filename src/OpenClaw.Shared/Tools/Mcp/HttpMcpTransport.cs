using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

public sealed class HttpMcpTransport : IMcpClientTransport
{
    private readonly McpServerDefinition _definition;
    private readonly string? _bearerToken;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _isConnected;
    private bool _disposed;

    public bool IsConnected => _isConnected && !_disposed;

    public event EventHandler<string>? Disconnected;

    public HttpMcpTransport(McpServerDefinition definition, string? bearerToken = null, HttpClient? httpClient = null)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _bearerToken = bearerToken;
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            _ownsHttpClient = true;
        }
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        var initParams = new
        {
            protocolVersion = "2024-11-05",
            capabilities = new
            {
                tools = new { },
                resources = new { },
                prompts = new { },
                skills = new { }
            },
            clientInfo = new
            {
                name = "SPARK",
                version = "1.0.0"
            }
        };

        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initCts.CancelAfter(TimeSpan.FromSeconds(30));

        var response = await SendRequestAsync("initialize", initParams, initCts.Token).ConfigureAwait(false);
        _isConnected = true;

        await SendNotificationAsync("notifications/initialized", new { }, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var payload = new
        {
            jsonrpc = "2.0",
            id = requestId,
            method,
            @params
        };

        var json = JsonSerializer.Serialize(payload);
        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, _definition.CommandOrUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        try
        {
            using var resp = await _httpClient.SendAsync(reqMsg, ct).ConfigureAwait(false);
            var respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                throw new McpRpcException($"MCP server returned HTTP {(int)resp.StatusCode}: {respBody}", (int)resp.StatusCode, respBody);
            }

            using var doc = JsonDocument.Parse(respBody);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errorElem))
            {
                var msg = errorElem.TryGetProperty("message", out var m) ? m.GetString() : errorElem.GetRawText();
                var code = errorElem.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : (int?)null;
                throw new McpRpcException(msg ?? "MCP server returned error", code, errorElem.GetRawText());
            }

            if (root.TryGetProperty("result", out var resultElem))
            {
                return resultElem.Clone();
            }

            return root.Clone();
        }
        catch (Exception ex) when (ex is not McpRpcException && ex is not OperationCanceledException)
        {
            _isConnected = false;
            Disconnected?.Invoke(this, ex.Message);
            throw new McpRpcException($"HTTP MCP transport failed: {ex.Message}", null, ex.ToString());
        }
    }

    public async Task SendNotificationAsync(string method, object? @params, CancellationToken ct = default)
    {
        var payload = new
        {
            jsonrpc = "2.0",
            method,
            @params
        };

        var json = JsonSerializer.Serialize(payload);
        using var reqMsg = new HttpRequestMessage(HttpMethod.Post, _definition.CommandOrUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(_bearerToken))
        {
            reqMsg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
        }

        try
        {
            using var resp = await _httpClient.SendAsync(reqMsg, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isConnected = false;

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
