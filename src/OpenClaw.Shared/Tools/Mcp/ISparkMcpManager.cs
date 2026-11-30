using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

public interface ISparkMcpManager : IAsyncDisposable, IDisposable
{
    Task LoadAndConnectConfiguredServersAsync(CancellationToken ct = default);
    Task<McpServerStatus> AddOrUpdateServerAsync(McpServerDefinition def, string? bearerSecret = null, CancellationToken ct = default);
    Task<bool> RemoveServerAsync(string serverId, CancellationToken ct = default);
    Task<IReadOnlyList<McpServerDefinition>> GetConfiguredServersAsync(CancellationToken ct = default);
    Task<McpServerStatus?> GetServerStatusAsync(string serverId, CancellationToken ct = default);
    Task<IReadOnlyList<McpResourceDescriptor>> ListResourcesAsync(string serverId, CancellationToken ct = default);
    Task<McpResourceContent> ReadResourceAsync(string serverId, string uri, CancellationToken ct = default);
    Task<IReadOnlyList<McpPromptDescriptor>> ListPromptsAsync(string serverId, CancellationToken ct = default);
    Task<McpPromptContent> GetPromptAsync(string serverId, string name, JsonObject? arguments = null, CancellationToken ct = default);
    Task<IReadOnlyList<McpSkillDescriptor>> ListSkillsAsync(string serverId, CancellationToken ct = default);
    Task<McpSkillContent> GetSkillAsync(string serverId, string name, CancellationToken ct = default);
    Task<SparkToolExecutionResponse> InvokeToolAsync(string serverId, string toolName, JsonObject args, CancellationToken ct = default);
    Task<IReadOnlyList<SparkToolMetadata>> RefreshServerToolsAsync(string serverId, CancellationToken ct = default);

    // Backward compatibility methods
    Task<bool> AddServerAsync(SparkMcpServerConfig config, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SparkMcpServerConfig>> GetServersAsync(CancellationToken cancellationToken = default);
}
