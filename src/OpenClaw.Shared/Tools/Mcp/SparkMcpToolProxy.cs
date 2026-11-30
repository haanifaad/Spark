using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

public class SparkMcpToolProxy : ISparkTool
{
    private readonly ISparkMcpManager? _mcpManager;
    private readonly McpServerDefinition _serverDefinition;

    public SparkToolMetadata Metadata { get; }

    public SparkMcpToolProxy(
        SparkMcpServerConfig config,
        SparkToolMetadata metadata)
        : this(null, config?.ToDefinition() ?? throw new ArgumentNullException(nameof(config)), metadata)
    {
    }

    public SparkMcpToolProxy(
        McpServerDefinition serverDefinition,
        SparkToolMetadata metadata)
        : this(null, serverDefinition, metadata)
    {
    }

    public SparkMcpToolProxy(
        ISparkMcpManager? mcpManager,
        McpServerDefinition serverDefinition,
        SparkToolMetadata metadata)
    {
        _mcpManager = mcpManager;
        _serverDefinition = serverDefinition ?? throw new ArgumentNullException(nameof(serverDefinition));
        Metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
    }

    public async Task<SparkToolExecutionResponse> ExecuteAsync(
        SparkToolExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_mcpManager == null)
        {
            return SparkToolExecutionResponse.Fail(
                Metadata.Id,
                "MCP manager is not configured for this proxy instance.",
                Metadata.RiskLevel,
                TimeSpan.Zero);
        }

        var jsonArgs = new JsonObject();
        if (request.Arguments != null)
        {
            foreach (var kvp in request.Arguments)
            {
                jsonArgs[kvp.Key] = kvp.Value != null ? System.Text.Json.JsonSerializer.SerializeToNode(kvp.Value) : null;
            }
        }

        return await _mcpManager.InvokeToolAsync(
            _serverDefinition.ServerId,
            Metadata.Name,
            jsonArgs,
            cancellationToken).ConfigureAwait(false);
    }
}
