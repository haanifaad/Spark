using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenClaw.Shared.Tools.Mcp;

public enum McpTransportType
{
    Stdio = 0,
    StreamableHttp = 1,
    Http = 1
}

public enum McpTrustTier
{
    UntrustedRequireApproval = 0,
    TrustedReadOnlyAuto = 1
}

public class McpServerDefinition
{
    [JsonPropertyName("serverId")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    [JsonPropertyName("transport")]
    public McpTransportType Transport { get; set; } = McpTransportType.Stdio;

    [JsonPropertyName("commandOrUrl")]
    public string CommandOrUrl { get; set; } = string.Empty;

    [JsonPropertyName("args")]
    public List<string> Args { get; set; } = [];

    [JsonPropertyName("workingDirectory")]
    public string? WorkingDirectory { get; set; }

    [JsonPropertyName("envKeysFromVault")]
    public List<string> EnvKeysFromVault { get; set; } = [];

    [JsonPropertyName("trustTier")]
    public McpTrustTier TrustTier { get; set; } = McpTrustTier.UntrustedRequireApproval;

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; } = true;
}

public class McpServerStatus
{
    [JsonPropertyName("serverId")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("isOnline")]
    public bool IsOnline { get; set; }

    [JsonPropertyName("discoveredToolsCount")]
    public int DiscoveredToolsCount { get; set; }

    [JsonPropertyName("discoveredResourcesCount")]
    public int DiscoveredResourcesCount { get; set; }

    [JsonPropertyName("discoveredPromptsCount")]
    public int DiscoveredPromptsCount { get; set; }

    [JsonPropertyName("discoveredSkillsCount")]
    public int DiscoveredSkillsCount { get; set; }

    [JsonPropertyName("lastHealthCheck")]
    public DateTimeOffset? LastHealthCheck { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }
}

public class McpResourceDescriptor
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }
}

public class McpResourceContent
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("blob")]
    public byte[]? Blob { get; set; }
}

public class McpPromptDescriptor
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("arguments")]
    public List<McpPromptArgument>? Arguments { get; set; }
}

public class McpPromptArgument
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("required")]
    public bool Required { get; set; }
}

public class McpPromptContent
{
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("messages")]
    public List<McpPromptMessage> Messages { get; set; } = [];
}

public class McpPromptMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public class McpSkillDescriptor
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("version")]
    public string? Version { get; set; }
}

public class McpSkillContent
{
    [JsonPropertyName("uri")]
    public string Uri { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;

    [JsonPropertyName("tools")]
    public List<string> ToolNames { get; set; } = [];
}

// Backward-compatible classes for existing callers
public enum SparkMcpTransportType
{
    Http = 0,
    Stdio = 1
}

public class SparkMcpServerConfig
{
    [JsonPropertyName("serverId")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("serverName")]
    public string ServerName { get; set; } = string.Empty;

    [JsonPropertyName("endpointUrl")]
    public string EndpointUrl { get; set; } = string.Empty;

    [JsonPropertyName("authToken")]
    public string? AuthToken { get; set; }

    [JsonPropertyName("transportType")]
    public SparkMcpTransportType TransportType { get; set; } = SparkMcpTransportType.Http;

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get; set; } = true;

    [JsonPropertyName("allowedRiskLevel")]
    public SparkToolRiskLevel MaxAllowedRiskLevel { get; set; } = SparkToolRiskLevel.High;

    public McpServerDefinition ToDefinition()
    {
        return new McpServerDefinition
        {
            ServerId = ServerId,
            DisplayName = ServerName,
            Transport = TransportType == SparkMcpTransportType.Stdio ? McpTransportType.Stdio : McpTransportType.StreamableHttp,
            CommandOrUrl = EndpointUrl,
            TrustTier = MaxAllowedRiskLevel == SparkToolRiskLevel.Low ? McpTrustTier.TrustedReadOnlyAuto : McpTrustTier.UntrustedRequireApproval,
            IsEnabled = IsEnabled
        };
    }
}

public class SparkMcpServerStatus
{
    [JsonPropertyName("serverId")]
    public string ServerId { get; set; } = string.Empty;

    [JsonPropertyName("isOnline")]
    public bool IsOnline { get; set; }

    [JsonPropertyName("discoveredToolsCount")]
    public int DiscoveredToolsCount { get; set; }

    [JsonPropertyName("lastHealthCheck")]
    public DateTimeOffset? LastHealthCheck { get; set; }

    [JsonPropertyName("lastError")]
    public string? LastError { get; set; }
}
