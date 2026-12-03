using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Security;
using Xunit;

namespace OpenClaw.Shared.Tests.Browser;

public sealed class ExtensionBridgeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SparkCredentialVault _vault;

    public ExtensionBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp17_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _vault = new SparkCredentialVault(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public async Task BridgeServer_RejectsWebOrigin_AndInvalidPairingToken()
    {
        const string extId = "abcdefghijklmnopabcdefghijklmnop";
        await using var bridge = new ExtensionBridgeServer(
            port: 0,
            pairingToken: "secret-pair-token-123",
            allowedExtensionIds: [extId],
            vault: _vault);
        bridge.Start();

        Assert.False(bridge.IsOriginAuthorized("https://evil.example.com"));
        Assert.False(bridge.IsOriginAuthorized("http://localhost:3000"));
        Assert.True(bridge.IsOriginAuthorized($"chrome-extension://{extId}"));

        // 1. Web origin WebSocket attempt must be rejected (HTTP 403 -> WebSocketException)
        using (var badOriginWs = new ClientWebSocket())
        {
            badOriginWs.Options.SetRequestHeader("Origin", "https://attacker.invalid");
            await Assert.ThrowsAnyAsync<Exception>(() =>
                badOriginWs.ConnectAsync(new Uri(bridge.Endpoint), CancellationToken.None));
        }

        // 2. Wrong pairing token completes WS upgrade from allowed extension origin, then fails pair_ack
        using (var wrongTokWs = new ClientWebSocket())
        {
            wrongTokWs.Options.SetRequestHeader("Origin", $"chrome-extension://{extId}");
            await wrongTokWs.ConnectAsync(new Uri(bridge.Endpoint), CancellationToken.None);

            var badHello = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "pair_hello",
                extensionId = extId,
                browserName = "Edge",
                pairingToken = "WRONG_TOKEN",
                userActivatedSessionToken = "sess-1",
                tabId = 101
            }));
            await wrongTokWs.SendAsync(badHello, WebSocketMessageType.Text, true, CancellationToken.None);

            var buf = new byte[4096];
            var res = await wrongTokWs.ReceiveAsync(buf, CancellationToken.None);
            var ackJson = Encoding.UTF8.GetString(buf, 0, res.Count);
            Assert.Contains("\"ok\":false", ackJson);
            Assert.False(bridge.IsConnected);
        }
    }

    [Fact]
    public async Task BridgeServer_ValidExtensionHandshake_RoundtripsAxSnapshot_AndRevokesCleanly()
    {
        const string extId = "sparkbridgeextensiontestid123456";
        await using var bridge = new ExtensionBridgeServer(
            port: 0,
            pairingToken: "valid-token-abc",
            allowedExtensionIds: [extId],
            vault: _vault);
        bridge.Start();

        using var client = new ClientWebSocket();
        client.Options.SetRequestHeader("Origin", $"chrome-extension://{extId}");
        await client.ConnectAsync(new Uri(bridge.Endpoint), CancellationToken.None);

        var hello = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "pair_hello",
            extensionId = extId,
            browserName = "Chrome",
            pairingToken = "valid-token-abc",
            userActivatedSessionToken = "tab-session-99",
            tabId = 55
        }));
        await client.SendAsync(hello, WebSocketMessageType.Text, true, CancellationToken.None);

        var buf = new byte[8192];
        var ackRes = await client.ReceiveAsync(buf, CancellationToken.None);
        Assert.Contains("\"ok\":true", Encoding.UTF8.GetString(buf, 0, ackRes.Count));
        Assert.True(bridge.IsConnected);
        Assert.NotNull(bridge.ActivePairedExtension);
        Assert.Equal(55, bridge.ActivePairedExtension!.PermittedTabId);

        // Background extension responder replying with @eN AX snapshot
        var responderTask = Task.Run(async () =>
        {
            var reqRes = await client.ReceiveAsync(buf, CancellationToken.None);
            var reqDoc = JsonDocument.Parse(Encoding.UTF8.GetString(buf, 0, reqRes.Count));
            var rpcId = reqDoc.RootElement.GetProperty("id").GetString();
            var reply = JsonSerializer.Serialize(new
            {
                type = "rpc_result",
                id = rpcId,
                ok = true,
                snapshot = new
                {
                    contextId = "tab_55",
                    epoch = 1,
                    url = "https://portal.internal.corp/dashboard",
                    title = "Corp Dashboard",
                    compactMarkdownTree = "@e1 [button] \"Approve Invoice\"",
                    refs = new[] { new { refId = "@e1", role = "button", name = "Approve Invoice", x = 100, y = 200, width = 80, height = 30 } }
                }
            });
            await client.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, CancellationToken.None);
        });

        var snap = await bridge.CaptureTabAxSnapshotAsync();
        await responderTask;

        Assert.Equal("tab_55", snap.ContextId);
        Assert.Equal("Corp Dashboard", snap.Title);
        var btn = Assert.Single(snap.Refs);
        Assert.Equal("@e1", btn.RefId);

        // Revoke kills bridge access cleanly
        await bridge.RevokeTabAccessAsync();
        Assert.False(bridge.IsConnected);
        await Assert.ThrowsAsync<TabPermissionRevokedException>(() => bridge.CaptureTabAxSnapshotAsync());
    }
}
