using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.Tools.Mcp;

public class SparkMcpManager : ISparkMcpManager
{
    private readonly ConcurrentDictionary<string, McpServerDefinition> _definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IMcpClientTransport> _transports = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpServerStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISparkToolRegistry _toolRegistry;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly SparkCredentialVault? _credentialVault;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private bool _disposed;

    public SparkMcpManager(
        ISparkToolRegistry toolRegistry,
        ISparkDatabaseService? databaseService = null,
        SparkCredentialVault? credentialVault = null,
        HttpClient? httpClient = null)
    {
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _databaseService = databaseService;
        _credentialVault = credentialVault;
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient();
            _ownsHttpClient = true;
        }
    }

    public async Task LoadAndConnectConfiguredServersAsync(CancellationToken ct = default)
    {
        if (_databaseService == null) return;

        try
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT server_id, display_name, transport, command_or_url, args_json, working_directory, env_keys_json, trust_tier, is_enabled
                FROM mcp_servers
                WHERE is_enabled = 1;
            ";

            using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var loadedDefs = new List<McpServerDefinition>();

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var serverId = reader.GetString(0);
                var displayName = reader.GetString(1);
                var transportStr = reader.GetString(2);
                var commandOrUrl = reader.GetString(3);
                var argsJson = reader.GetString(4);
                var workDir = reader.IsDBNull(5) ? null : reader.GetString(5);
                var envKeysJson = reader.GetString(6);
                var trustTierStr = reader.GetString(7);
                var isEnabled = reader.GetInt32(8) == 1;

                var transport = Enum.TryParse<McpTransportType>(transportStr, ignoreCase: true, out var tVal)
                    ? tVal
                    : McpTransportType.Stdio;

                var trustTier = Enum.TryParse<McpTrustTier>(trustTierStr, ignoreCase: true, out var tierVal)
                    ? tierVal
                    : McpTrustTier.UntrustedRequireApproval;

                List<string> args = [];
                try
                {
                    args = JsonSerializer.Deserialize<List<string>>(argsJson) ?? [];
                }
                catch { }

                List<string> envKeys = [];
                try
                {
                    envKeys = JsonSerializer.Deserialize<List<string>>(envKeysJson) ?? [];
                }
                catch { }

                loadedDefs.Add(new McpServerDefinition
                {
                    ServerId = serverId,
                    DisplayName = displayName,
                    Transport = transport,
                    CommandOrUrl = commandOrUrl,
                    Args = args,
                    WorkingDirectory = workDir,
                    EnvKeysFromVault = envKeys,
                    TrustTier = trustTier,
                    IsEnabled = isEnabled
                });
            }

            foreach (var def in loadedDefs)
            {
                var bearerSecret = _credentialVault?.GetApiKey($"mcp_{def.ServerId}");
                await ConnectServerInternalAsync(def, bearerSecret, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load MCP servers from database: {ex.Message}");
        }
    }

    public async Task<McpServerStatus> AddOrUpdateServerAsync(
        McpServerDefinition def,
        string? bearerSecret = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (string.IsNullOrWhiteSpace(def.ServerId))
        {
            throw new ArgumentException("ServerId cannot be empty.", nameof(def));
        }

        if (!string.IsNullOrWhiteSpace(bearerSecret) && _credentialVault != null)
        {
            _credentialVault.SetApiKey($"mcp_{def.ServerId}", bearerSecret.Trim());
        }

        if (_databaseService != null)
        {
            await _databaseService.InitializeAsync(ct).ConfigureAwait(false);
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO mcp_servers (
                    server_id, display_name, transport, command_or_url, args_json,
                    working_directory, env_keys_json, trust_tier, is_enabled, created_at, updated_at
                )
                VALUES (
                    $server_id, $display_name, $transport, $command_or_url, $args_json,
                    $working_directory, $env_keys_json, $trust_tier, $is_enabled, $created_at, $updated_at
                )
                ON CONFLICT(server_id) DO UPDATE SET
                    display_name = excluded.display_name,
                    transport = excluded.transport,
                    command_or_url = excluded.command_or_url,
                    args_json = excluded.args_json,
                    working_directory = excluded.working_directory,
                    env_keys_json = excluded.env_keys_json,
                    trust_tier = excluded.trust_tier,
                    is_enabled = excluded.is_enabled,
                    updated_at = excluded.updated_at;
            ";

            cmd.Parameters.AddWithValue("$server_id", def.ServerId);
            cmd.Parameters.AddWithValue("$display_name", def.DisplayName);
            cmd.Parameters.AddWithValue("$transport", def.Transport.ToString());
            cmd.Parameters.AddWithValue("$command_or_url", def.CommandOrUrl);
            cmd.Parameters.AddWithValue("$args_json", JsonSerializer.Serialize(def.Args));
            cmd.Parameters.AddWithValue("$working_directory", (object?)def.WorkingDirectory ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$env_keys_json", JsonSerializer.Serialize(def.EnvKeysFromVault));
            cmd.Parameters.AddWithValue("$trust_tier", def.TrustTier.ToString());
            cmd.Parameters.AddWithValue("$is_enabled", def.IsEnabled ? 1 : 0);
            var nowStr = DateTimeOffset.UtcNow.ToString("O");
            cmd.Parameters.AddWithValue("$created_at", nowStr);
            cmd.Parameters.AddWithValue("$updated_at", nowStr);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var secret = bearerSecret ?? _credentialVault?.GetApiKey($"mcp_{def.ServerId}");
        return await ConnectServerInternalAsync(def, secret, ct).ConfigureAwait(false);
    }

    private async Task<McpServerStatus> ConnectServerInternalAsync(
        McpServerDefinition def,
        string? bearerSecret,
        CancellationToken ct)
    {
        await _connectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _definitions[def.ServerId] = def;

            if (_transports.TryRemove(def.ServerId, out var existingTransport))
            {
                await existingTransport.DisposeAsync().ConfigureAwait(false);
            }

            var status = _statuses.GetOrAdd(def.ServerId, id => new McpServerStatus { ServerId = id });
            status.LastHealthCheck = DateTimeOffset.UtcNow;

            if (!def.IsEnabled)
            {
                status.IsOnline = false;
                status.LastError = "Server is disabled.";
                UnregisterServerTools(def.ServerId);
                return status;
            }

            IMcpClientTransport transport;
            if (def.Transport == McpTransportType.Stdio)
            {
                transport = new StdioMcpTransport(def);
            }
            else
            {
                transport = new HttpMcpTransport(def, bearerSecret, _httpClient);
            }

            transport.Disconnected += (s, reason) =>
            {
                status.IsOnline = false;
                status.LastError = reason;
            };

            try
            {
                await transport.ConnectAsync(ct).ConfigureAwait(false);
                _transports[def.ServerId] = transport;
                status.IsOnline = true;
                status.LastError = null;

                var tools = await RefreshServerToolsCoreAsync(def, transport, ct).ConfigureAwait(false);
                status.DiscoveredToolsCount = tools.Count;

                try
                {
                    var resources = await ListResourcesCoreAsync(transport, ct).ConfigureAwait(false);
                    status.DiscoveredResourcesCount = resources.Count;
                    await SaveResourcesToDbAsync(def.ServerId, resources, ct).ConfigureAwait(false);
                }
                catch
                {
                    status.DiscoveredResourcesCount = 0;
                }

                try
                {
                    var prompts = await ListPromptsCoreAsync(transport, ct).ConfigureAwait(false);
                    status.DiscoveredPromptsCount = prompts.Count;
                }
                catch
                {
                    status.DiscoveredPromptsCount = 0;
                }

                try
                {
                    var skills = await ListSkillsCoreAsync(transport, ct).ConfigureAwait(false);
                    status.DiscoveredSkillsCount = skills.Count;
                }
                catch
                {
                    status.DiscoveredSkillsCount = 0;
                }
            }
            catch (Exception ex)
            {
                status.IsOnline = false;
                status.LastError = ex.Message;
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            return status;
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async Task<bool> RemoveServerAsync(string serverId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverId)) return false;

        _definitions.TryRemove(serverId, out _);
        _statuses.TryRemove(serverId, out _);

        if (_transports.TryRemove(serverId, out var transport))
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }

        UnregisterServerTools(serverId);

        if (_databaseService != null)
        {
            try
            {
                using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM mcp_servers WHERE server_id = $id;";
                cmd.Parameters.AddWithValue("$id", serverId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch { }
        }

        if (_credentialVault != null)
        {
            try
            {
                _credentialVault.SetApiKey($"mcp_{serverId}", string.Empty);
            }
            catch { }
        }

        return true;
    }

    public Task<IReadOnlyList<McpServerDefinition>> GetConfiguredServersAsync(CancellationToken ct = default)
    {
        return Task.FromResult<IReadOnlyList<McpServerDefinition>>(_definitions.Values.ToList());
    }

    public Task<McpServerStatus?> GetServerStatusAsync(string serverId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverId)) return Task.FromResult<McpServerStatus?>(null);
        return Task.FromResult(_statuses.TryGetValue(serverId, out var status) ? status : null);
    }

    public async Task<IReadOnlyList<SparkToolMetadata>> RefreshServerToolsAsync(string serverId, CancellationToken ct = default)
    {
        if (!_definitions.TryGetValue(serverId, out var def) || !def.IsEnabled)
        {
            return Array.Empty<SparkToolMetadata>();
        }

        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            var bearerSecret = _credentialVault?.GetApiKey($"mcp_{def.ServerId}");
            await ConnectServerInternalAsync(def, bearerSecret, ct).ConfigureAwait(false);
            if (!_transports.TryGetValue(serverId, out transport) || !transport.IsConnected)
            {
                return Array.Empty<SparkToolMetadata>();
            }
        }

        return await RefreshServerToolsCoreAsync(def, transport, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SparkToolMetadata>> RefreshServerToolsCoreAsync(
        McpServerDefinition def,
        IMcpClientTransport transport,
        CancellationToken ct)
    {
        var resultElem = await transport.SendRequestAsync("tools/list", new { }, ct).ConfigureAwait(false);
        var discovered = new List<SparkToolMetadata>();

        UnregisterServerTools(def.ServerId);

        if (resultElem.TryGetProperty("tools", out var toolsArray) && toolsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var toolElem in toolsArray.EnumerateArray())
            {
                var name = toolElem.GetProperty("name").GetString() ?? string.Empty;
                var desc = toolElem.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty;
                var schema = toolElem.TryGetProperty("inputSchema", out var s) ? s.GetRawText() : "{}";

                var riskLevel = def.TrustTier == McpTrustTier.TrustedReadOnlyAuto
                    ? SparkToolRiskLevel.Medium
                    : SparkToolRiskLevel.High;

                var toolMeta = new SparkToolMetadata
                {
                    Id = $"mcp_{def.ServerId}_{name}",
                    Name = name,
                    Description = desc,
                    Category = SparkToolCategory.Mcp,
                    RiskLevel = riskLevel,
                    InputSchemaJson = schema,
                    IsMcpTool = true,
                    McpServerId = def.ServerId,
                    IsEnabled = true
                };

                var toolProxy = new SparkMcpToolProxy(this, def, toolMeta);
                _toolRegistry.RegisterTool(toolProxy);
                discovered.Add(toolMeta);
            }
        }

        return discovered;
    }

    public async Task<SparkToolExecutionResponse> InvokeToolAsync(
        string serverId,
        string toolName,
        JsonObject args,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var toolId = $"mcp_{serverId}_{toolName}";

        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            return SparkToolExecutionResponse.Fail(
                toolId,
                $"MCP server '{serverId}' is offline or disconnected.",
                SparkToolRiskLevel.High,
                sw.Elapsed);
        }

        try
        {
            var callParams = new
            {
                name = toolName,
                arguments = args
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            var resultElem = await transport.SendRequestAsync("tools/call", callParams, timeoutCts.Token).ConfigureAwait(false);
            sw.Stop();

            var isError = resultElem.TryGetProperty("isError", out var errProp) && errProp.GetBoolean();
            if (isError)
            {
                var errMsg = ExtractTextFromContent(resultElem) ?? "Tool reported execution failure.";
                return SparkToolExecutionResponse.Fail(toolId, errMsg, SparkToolRiskLevel.High, sw.Elapsed);
            }

            var textContent = ExtractTextFromContent(resultElem);
            if (!string.IsNullOrEmpty(textContent))
            {
                return SparkToolExecutionResponse.Ok(toolId, textContent, SparkToolRiskLevel.High, sw.Elapsed);
            }

            return SparkToolExecutionResponse.Ok(toolId, resultElem.GetRawText(), SparkToolRiskLevel.High, sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return SparkToolExecutionResponse.Fail(toolId, "MCP tool invocation timed out after 30 seconds.", SparkToolRiskLevel.High, sw.Elapsed);
        }
        catch (Exception ex)
        {
            return SparkToolExecutionResponse.Fail(toolId, $"MCP invocation error: {ex.Message}", SparkToolRiskLevel.High, sw.Elapsed);
        }
    }

    private static string? ExtractTextFromContent(JsonElement resultElem)
    {
        if (resultElem.TryGetProperty("content", out var contentArray) && contentArray.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var item in contentArray.EnumerateArray())
            {
                if (item.TryGetProperty("type", out var typeElem) &&
                    typeElem.GetString() == "text" &&
                    item.TryGetProperty("text", out var textElem))
                {
                    texts.Add(textElem.GetString() ?? string.Empty);
                }
            }
            if (texts.Count > 0)
            {
                return string.Join(Environment.NewLine, texts);
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<McpResourceDescriptor>> ListResourcesAsync(string serverId, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            return Array.Empty<McpResourceDescriptor>();
        }
        return await ListResourcesCoreAsync(transport, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<McpResourceDescriptor>> ListResourcesCoreAsync(IMcpClientTransport transport, CancellationToken ct)
    {
        var resultElem = await transport.SendRequestAsync("resources/list", new { }, ct).ConfigureAwait(false);
        var list = new List<McpResourceDescriptor>();

        if (resultElem.TryGetProperty("resources", out var resArray) && resArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var res in resArray.EnumerateArray())
            {
                list.Add(new McpResourceDescriptor
                {
                    Uri = res.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty,
                    Name = res.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    Description = res.TryGetProperty("description", out var d) ? d.GetString() : null,
                    MimeType = res.TryGetProperty("mimeType", out var m) ? m.GetString() : null
                });
            }
        }
        return list;
    }

    public async Task<McpResourceContent> ReadResourceAsync(string serverId, string uri, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            throw new InvalidOperationException($"MCP server '{serverId}' is offline.");
        }

        var resultElem = await transport.SendRequestAsync("resources/read", new { uri }, ct).ConfigureAwait(false);
        var content = new McpResourceContent { Uri = uri };

        if (resultElem.TryGetProperty("contents", out var contentsArray) && contentsArray.ValueKind == JsonValueKind.Array)
        {
            var first = contentsArray.EnumerateArray().FirstOrDefault();
            if (first.ValueKind != JsonValueKind.Undefined)
            {
                content.MimeType = first.TryGetProperty("mimeType", out var m) ? m.GetString() : null;
                content.Text = first.TryGetProperty("text", out var t) ? t.GetString() : null;
                if (first.TryGetProperty("blob", out var b) && b.GetString() is { } b64)
                {
                    try { content.Blob = Convert.FromBase64String(b64); } catch { }
                }
            }
        }

        if (content.MimeType != null && content.MimeType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(uri, UriKind.Absolute, out var parsedUri) &&
                (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps))
            {
                if (CanvasUrlSafety.IsPrivateOrLoopbackHost(parsedUri.Host))
                {
                    throw new UnauthorizedAccessException($"Resource URL points to blocked loopback/private host: {parsedUri.Host}");
                }
            }
        }

        return content;
    }

    public async Task<IReadOnlyList<McpPromptDescriptor>> ListPromptsAsync(string serverId, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            return Array.Empty<McpPromptDescriptor>();
        }
        return await ListPromptsCoreAsync(transport, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<McpPromptDescriptor>> ListPromptsCoreAsync(IMcpClientTransport transport, CancellationToken ct)
    {
        var resultElem = await transport.SendRequestAsync("prompts/list", new { }, ct).ConfigureAwait(false);
        var list = new List<McpPromptDescriptor>();

        if (resultElem.TryGetProperty("prompts", out var pArray) && pArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in pArray.EnumerateArray())
            {
                var desc = new McpPromptDescriptor
                {
                    Name = p.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    Description = p.TryGetProperty("description", out var d) ? d.GetString() : null,
                    Arguments = []
                };

                if (p.TryGetProperty("arguments", out var aArray) && aArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in aArray.EnumerateArray())
                    {
                        desc.Arguments.Add(new McpPromptArgument
                        {
                            Name = a.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty,
                            Description = a.TryGetProperty("description", out var ad) ? ad.GetString() : null,
                            Required = a.TryGetProperty("required", out var ar) && ar.GetBoolean()
                        });
                    }
                }
                list.Add(desc);
            }
        }
        return list;
    }

    public async Task<McpPromptContent> GetPromptAsync(string serverId, string name, JsonObject? arguments = null, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            throw new InvalidOperationException($"MCP server '{serverId}' is offline.");
        }

        var resultElem = await transport.SendRequestAsync("prompts/get", new { name, arguments }, ct).ConfigureAwait(false);
        var promptContent = new McpPromptContent
        {
            Description = resultElem.TryGetProperty("description", out var d) ? d.GetString() : null
        };

        if (resultElem.TryGetProperty("messages", out var msgArray) && msgArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var msg in msgArray.EnumerateArray())
            {
                var role = msg.TryGetProperty("role", out var r) ? r.GetString() ?? "user" : "user";
                var text = string.Empty;
                if (msg.TryGetProperty("content", out var cElem))
                {
                    if (cElem.ValueKind == JsonValueKind.String)
                    {
                        text = cElem.GetString() ?? string.Empty;
                    }
                    else if (cElem.TryGetProperty("text", out var tElem))
                    {
                        text = tElem.GetString() ?? string.Empty;
                    }
                }
                promptContent.Messages.Add(new McpPromptMessage { Role = role, Content = text });
            }
        }
        return promptContent;
    }

    public async Task<IReadOnlyList<McpSkillDescriptor>> ListSkillsAsync(string serverId, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            return Array.Empty<McpSkillDescriptor>();
        }
        return await ListSkillsCoreAsync(transport, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<McpSkillDescriptor>> ListSkillsCoreAsync(IMcpClientTransport transport, CancellationToken ct)
    {
        var resultElem = await transport.SendRequestAsync("skills/list", new { }, ct).ConfigureAwait(false);
        var list = new List<McpSkillDescriptor>();

        if (resultElem.TryGetProperty("skills", out var sArray) && sArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in sArray.EnumerateArray())
            {
                list.Add(new McpSkillDescriptor
                {
                    Uri = s.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty,
                    Name = s.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    Description = s.TryGetProperty("description", out var d) ? d.GetString() : null,
                    Version = s.TryGetProperty("version", out var v) ? v.GetString() : null
                });
            }
        }
        return list;
    }

    public async Task<McpSkillContent> GetSkillAsync(string serverId, string name, CancellationToken ct = default)
    {
        if (!_transports.TryGetValue(serverId, out var transport) || !transport.IsConnected)
        {
            throw new InvalidOperationException($"MCP server '{serverId}' is offline.");
        }

        if (name.StartsWith("skill://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(name, UriKind.Absolute, out var skillUri) || skillUri.Scheme != "skill")
            {
                throw new ArgumentException($"Invalid SEP-2640 skill URI format: {name}", nameof(name));
            }
        }

        var resultElem = await transport.SendRequestAsync("skills/get", new { name }, ct).ConfigureAwait(false);
        var content = new McpSkillContent();

        if (resultElem.TryGetProperty("skill", out var sElem))
        {
            content.Uri = sElem.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty;
            content.Name = sElem.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            content.Instructions = sElem.TryGetProperty("instructions", out var i) ? i.GetString() ?? string.Empty : string.Empty;

            if (sElem.TryGetProperty("tools", out var toolsArray) && toolsArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in toolsArray.EnumerateArray())
                {
                    if (t.GetString() is { } toolStr)
                    {
                        content.ToolNames.Add(toolStr);
                    }
                }
            }
        }
        return content;
    }

    private void UnregisterServerTools(string serverId)
    {
        var toolsToRemove = _toolRegistry.ListTools(SparkToolCategory.Mcp, includeDisabled: true)
            .Where(t => t.McpServerId == serverId)
            .ToList();

        foreach (var t in toolsToRemove)
        {
            _toolRegistry.UnregisterTool(t.Id);
        }
    }

    private async Task SaveResourcesToDbAsync(string serverId, IReadOnlyList<McpResourceDescriptor> resources, CancellationToken ct)
    {
        if (_databaseService == null || resources.Count == 0) return;

        try
        {
            using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
            using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM mcp_resources WHERE server_id = $id;";
            delCmd.Parameters.AddWithValue("$id", serverId);
            await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            foreach (var r in resources)
            {
                using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = @"
                    INSERT INTO mcp_resources (id, server_id, uri, name, description, mime_type, created_at)
                    VALUES ($id, $server_id, $uri, $name, $description, $mime_type, $created_at);
                ";
                insCmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                insCmd.Parameters.AddWithValue("$server_id", serverId);
                insCmd.Parameters.AddWithValue("$uri", r.Uri);
                insCmd.Parameters.AddWithValue("$name", r.Name);
                insCmd.Parameters.AddWithValue("$description", (object?)r.Description ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$mime_type", (object?)r.MimeType ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$created_at", DateTimeOffset.UtcNow.ToString("O"));
                await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to persist MCP resources: {ex.Message}");
        }
    }

    public async Task<bool> AddServerAsync(SparkMcpServerConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var def = config.ToDefinition();
        var status = await AddOrUpdateServerAsync(def, config.AuthToken, cancellationToken).ConfigureAwait(false);
        return status != null;
    }

    public Task<IReadOnlyList<SparkMcpServerConfig>> GetServersAsync(CancellationToken cancellationToken = default)
    {
        var list = _definitions.Values.Select(d => new SparkMcpServerConfig
        {
            ServerId = d.ServerId,
            ServerName = d.DisplayName,
            EndpointUrl = d.CommandOrUrl,
            TransportType = d.Transport == McpTransportType.Stdio ? SparkMcpTransportType.Stdio : SparkMcpTransportType.Http,
            IsEnabled = d.IsEnabled,
            MaxAllowedRiskLevel = d.TrustTier == McpTrustTier.TrustedReadOnlyAuto ? SparkToolRiskLevel.Low : SparkToolRiskLevel.High
        }).ToList();

        return Task.FromResult<IReadOnlyList<SparkMcpServerConfig>>(list);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var transport in _transports.Values)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
        }
        _transports.Clear();

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _connectionGate.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var transport in _transports.Values)
        {
            transport.Dispose();
        }
        _transports.Clear();

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _connectionGate.Dispose();
    }
}
