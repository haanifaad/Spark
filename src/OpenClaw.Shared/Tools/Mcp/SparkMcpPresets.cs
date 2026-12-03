using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

/// <summary>
/// Pre-configured clean-licensed MCP server definitions supported by SPARK Code Mode.
/// </summary>
public static class SparkMcpPresets
{
    public const string ReaAgentsServerId = "rea-agents";
    public const string CraftAnythingServerId = "craft-anything";

    public static McpServerDefinition CreateReaAgentsPreset() => new()
    {
        ServerId = ReaAgentsServerId,
        DisplayName = "REA Agents (morluto/rea · MIT)",
        Transport = McpTransportType.Stdio,
        CommandOrUrl = "uvx",
        Args = ["rea-mcp", "--read-only"],
        TrustTier = McpTrustTier.TrustedReadOnlyAuto,
        IsEnabled = false
    };

    public static McpServerDefinition CreateCraftAnythingPreset() => new()
    {
        ServerId = CraftAnythingServerId,
        DisplayName = "Craft Anything CLI MCP (MIT/Apache-2.0)",
        Transport = McpTransportType.Stdio,
        CommandOrUrl = "craft-anything-cli",
        Args = ["mcp", "--restricted"],
        TrustTier = McpTrustTier.UntrustedRequireApproval,
        IsEnabled = false
    };

    public static IReadOnlyList<McpServerDefinition> All =>
    [
        CreateReaAgentsPreset(),
        CreateCraftAnythingPreset()
    ];

    public static async Task RegisterDefaultPresetsIfMissingAsync(
        ISparkMcpManager mcpManager,
        CancellationToken ct = default)
    {
        var existing = await mcpManager.GetConfiguredServersAsync(ct).ConfigureAwait(false);
        var existingIds = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var item in existing) existingIds.Add(item.ServerId);

        foreach (var preset in All)
        {
            if (!existingIds.Contains(preset.ServerId))
            {
                await mcpManager.AddOrUpdateServerAsync(preset, null, ct).ConfigureAwait(false);
            }
        }
    }
}
