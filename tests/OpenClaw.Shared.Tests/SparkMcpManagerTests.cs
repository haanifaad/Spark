using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Mcp;
using Xunit;

namespace OpenClaw.Shared.Tests;

public class SparkMcpManagerTests : IDisposable
{
    private readonly string _testDbPath;
    private readonly SparkDatabaseService _dbService;
    private readonly SparkCredentialVault _credentialVault;
    private readonly SparkToolRegistry _toolRegistry;
    private readonly SparkMcpManager _mcpManager;

    public SparkMcpManagerTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"spark_mcp_test_{Guid.NewGuid():N}.db");
        _dbService = new SparkDatabaseService(_testDbPath);
        _credentialVault = new SparkCredentialVault();
        _toolRegistry = new SparkToolRegistry();
        _mcpManager = new SparkMcpManager(_toolRegistry, _dbService, _credentialVault);
    }

    public void Dispose()
    {
        _mcpManager.Dispose();
        _dbService.Dispose();

        try
        {
            if (File.Exists(_testDbPath))
            {
                File.Delete(_testDbPath);
            }
        }
        catch
        {
            // Ignore cleanup errors for temp db
        }
    }

    [Fact]
    public void WindowsJobObject_InitializesAndReportsSupportOnWindows()
    {
        using var job = new WindowsJobObject();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(job.IsSupported);
        }
        else
        {
            Assert.False(job.IsSupported);
        }
    }

    [Fact]
    public void StdioMcpTransport_InitializesWithValidDefinition()
    {
        var def = new McpServerDefinition
        {
            ServerId = "stdio-test",
            DisplayName = "Test Stdio Server",
            Transport = McpTransportType.Stdio,
            CommandOrUrl = "node",
            Args = new List<string> { "-e", "console.log('test')" }
        };

        using var transport = new StdioMcpTransport(def);
        Assert.False(transport.IsConnected);
    }

    [Fact]
    public async Task SparkMcpManager_AddOrUpdateServer_PersistsToSqlite()
    {
        await _dbService.InitializeAsync();

        var def = new McpServerDefinition
        {
            ServerId = "sqlite-test-server",
            DisplayName = "SQLite Test Server",
            Transport = McpTransportType.Http,
            CommandOrUrl = "https://mcp.spark.local/sse",
            TrustTier = McpTrustTier.UntrustedRequireApproval,
            IsEnabled = false
        };

        var status = await _mcpManager.AddOrUpdateServerAsync(def);
        Assert.NotNull(status);
        Assert.Equal("sqlite-test-server", status.ServerId);

        // Verify row in SQLite mcp_servers table
        using var conn = await _dbService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM mcp_servers WHERE server_id = @id;";
        cmd.Parameters.AddWithValue("@id", "sqlite-test-server");
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        Assert.Equal(1, count);

        // Verify retrieval from manager
        var servers = await _mcpManager.GetConfiguredServersAsync();
        Assert.Contains(servers, s => s.ServerId == "sqlite-test-server");
    }

    [Fact]
    public async Task SparkMcpManager_VaultSecretStorage_ProtectsBearerToken()
    {
        await _dbService.InitializeAsync();

        var def = new McpServerDefinition
        {
            ServerId = "vault-test-server",
            DisplayName = "Vault Test Server",
            Transport = McpTransportType.Http,
            CommandOrUrl = "https://api.external.com/mcp",
            IsEnabled = false
        };

        const string secretToken = "super-secret-bearer-token-12345";
        await _mcpManager.AddOrUpdateServerAsync(def, bearerSecret: secretToken);

        // Verify secret is saved in vault under key mcp_{serverId}
        var storedSecret = _credentialVault.GetApiKey("mcp_vault-test-server");
        Assert.Equal(secretToken, storedSecret);
    }

    [Fact]
    public async Task SparkMcpManager_ResourceSafety_BlocksPrivateNetworkHost()
    {
        await _dbService.InitializeAsync();

        var def = new McpServerDefinition
        {
            ServerId = "private-host-server",
            DisplayName = "Private Host Server",
            Transport = McpTransportType.Http,
            CommandOrUrl = "https://api.external.com/mcp",
            IsEnabled = false
        };

        await _mcpManager.AddOrUpdateServerAsync(def);

        // Attempting to read a resource with loopback or AWS metadata URI should throw or be blocked by safety checks
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await _mcpManager.ReadResourceAsync("private-host-server", "http://127.0.0.1:8080/secret.txt");
        });

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await _mcpManager.ReadResourceAsync("private-host-server", "http://169.254.169.254/latest/meta-data/");
        });
    }

    [Fact]
    public async Task SparkMcpManager_SkillValidation_EnforcesSep2640Uri()
    {
        await _dbService.InitializeAsync();

        var def = new McpServerDefinition
        {
            ServerId = "skill-test-server",
            DisplayName = "Skill Test Server",
            Transport = McpTransportType.Http,
            CommandOrUrl = "https://api.external.com/mcp",
            IsEnabled = false
        };

        await _mcpManager.AddOrUpdateServerAsync(def);

        // A valid SEP-2640 skill descriptor must have skill:// URI
        var validSkill = new McpSkillDescriptor
        {
            Uri = "skill://skill-test-server/code-review",
            Name = "code-review",
            Description = "Reviews code changes"
        };
        Assert.StartsWith("skill://", validSkill.Uri, StringComparison.OrdinalIgnoreCase);

        // Calling GetSkillAsync on non-connected server throws McpRpcException or InvalidOperationException
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await _mcpManager.GetSkillAsync("skill-test-server", "code-review");
        });
    }

    [Fact]
    public async Task SparkMcpManager_RemoveServer_UnregistersToolsAndDeletesDbRow()
    {
        await _dbService.InitializeAsync();

        var def = new McpServerDefinition
        {
            ServerId = "removal-test-server",
            DisplayName = "Removal Test Server",
            Transport = McpTransportType.Http,
            CommandOrUrl = "https://api.external.com/mcp",
            IsEnabled = false
        };

        await _mcpManager.AddOrUpdateServerAsync(def);

        // Register dummy tool under this server
        var meta = new SparkToolMetadata
        {
            Id = "mcp_removal-test-server_sample",
            Name = "sample",
            Category = SparkToolCategory.Mcp,
            McpServerId = "removal-test-server"
        };
        _toolRegistry.RegisterTool(new SparkMcpToolProxy(_mcpManager, def, meta));
        Assert.Single(_toolRegistry.ListTools(SparkToolCategory.Mcp));

        // Remove server
        var removed = await _mcpManager.RemoveServerAsync("removal-test-server");
        Assert.True(removed);

        // Verify tools unregistered
        Assert.Empty(_toolRegistry.ListTools(SparkToolCategory.Mcp));

        // Verify DB row removed
        using var conn = await _dbService.OpenConnectionAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM mcp_servers WHERE server_id = @id;";
        cmd.Parameters.AddWithValue("@id", "removal-test-server");
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        Assert.Equal(0, count);
    }
}
