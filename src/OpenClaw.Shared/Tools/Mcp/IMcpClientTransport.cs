using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

public class McpRpcException : Exception
{
    public int? Code { get; }
    public string? RawError { get; }

    public McpRpcException(string message, int? code = null, string? rawError = null)
        : base(message)
    {
        Code = code;
        RawError = rawError;
    }
}

public interface IMcpClientTransport : IAsyncDisposable, IDisposable
{
    bool IsConnected { get; }
    event EventHandler<string>? Disconnected;

    Task ConnectAsync(CancellationToken ct = default);
    Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct = default);
    Task SendNotificationAsync(string method, object? @params, CancellationToken ct = default);
}
