using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Security;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkPlaywrightBrowserTests
{
    [Theory]
    [InlineData("http://localhost:8080/")]
    [InlineData("http://127.0.0.1:18789/gateway")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://168.63.129.16/machine")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[64:ff9b::127.0.0.1]/")]
    [InlineData("http://[2002:7f00:0001::1]/")]
    [InlineData("http://[2001:0::1]/")]
    [InlineData("http://100.64.0.5/")]
    [InlineData("http://[fc00::1]/")]
    [InlineData("file:///C:/Windows/System32/drivers/etc/hosts")]
    [InlineData("javascript:alert(1)")]
    public async Task BrowserSsrfGuard_BlocksLoopbackMetadataAndTransitionIps(string forbiddenUrl)
    {
        var pinned = await BrowserSsrfGuard.ValidateAndResolveAsync(forbiddenUrl);
        Assert.False(pinned.IsAllowed);
    }

    [Fact]
    public async Task BrowserSsrfGuard_BlocksDnsRebind_AndHttpRedirectToLoopback()
    {
        // Mock DNS returning RFC1918 private address for a public-looking hostname
        var rebindResult = await BrowserSsrfGuard.ValidateAndResolveAsync(
            "https://rebind-attacker.example.com/api",
            customDnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.42") }));

        Assert.False(rebindResult.IsAllowed);
        Assert.Contains("anti-rebinding", rebindResult.BlockReason, StringComparison.OrdinalIgnoreCase);

        // Verify SSRF-safe HttpClient rejects connecting to loopback when allowLoopback=false
        using var safeHttp = BrowserSsrfGuard.CreateSsrfSafeHttpClient(allowLoopbackTestExemption: false);
        var httpEx = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() =>
            safeHttp.GetAsync("http://127.0.0.1:65432/"));
        Assert.IsType<UnauthorizedAccessException>(httpEx.InnerException);
    }

    [Fact]
    public async Task PlaywrightWorker_MultiContextIsolation_AxRefs_EpochMismatch_AndSecretRedaction()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        var baseUrl = $"http://127.0.0.1:{port}";
        using var listener = new HttpListener();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    var path = ctx.Request.Url?.AbsolutePath ?? "/";
                    string body;
                    if (path == "/set-cookie")
                    {
                        var val = ctx.Request.QueryString["v"] ?? "none";
                        ctx.Response.Headers.Add("Set-Cookie", $"spark_session={val}; Path=/");
                        body = $"<html><title>Set {val}</title><body>Cookie set: {val}</body></html>";
                    }
                    else if (path == "/read-cookie")
                    {
                        var cookieVal = ctx.Request.Cookies["spark_session"]?.Value ?? "EMPTY";
                        body = $"<html><title>Cookie:{cookieVal}</title><body>COOKIE_IS={cookieVal}</body></html>";
                    }
                    else if (path == "/form")
                    {
                        body = """
                            <html>
                              <title>Form Page</title>
                              <body>
                                <input id="nameBox" placeholder="Full Name" type="text" />
                                <input id="secretBox" placeholder="API Token" type="password" />
                                <button id="goBtn" onclick="document.getElementById('status').textContent = 'SUBMITTED:' + document.getElementById('nameBox').value">Submit Form</button>
                                <div id="status">READY</div>
                              </body>
                            </html>
                            """;
                    }
                    else
                    {
                        body = "<html><body>OK</body></html>";
                    }

                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.ContentType = "text/html";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch { break; }
            }
        });

        var tempVaultDir = Path.Combine(System.IO.Path.GetTempPath(), $"spark_vault_{Guid.NewGuid():N}");
        try
        {
            var vault = new SparkCredentialVault(tempVaultDir);
            var secretLiteral = "sk-live-super-secret-9911";
            vault.SetApiKey("demo_token", secretLiteral);

            await using var pw = new PlaywrightBrowserWorker(vault: vault, allowLoopbackTestExemption: true);

            // 1. Multi-context cookie isolation
            var c1 = await pw.CreateContextAsync(new BrowserContextOptions("ctxA", AllowLoopbackTestExemption: true));
            var c2 = await pw.CreateContextAsync(new BrowserContextOptions("ctxB", AllowLoopbackTestExemption: true));

            await pw.NavigateAndSnapshotAsync(c1, $"{baseUrl}/set-cookie?v=ALPHA");
            await pw.NavigateAndSnapshotAsync(c2, $"{baseUrl}/set-cookie?v=BETA");

            var read1 = await pw.NavigateAndSnapshotAsync(c1, $"{baseUrl}/read-cookie");
            var read2 = await pw.NavigateAndSnapshotAsync(c2, $"{baseUrl}/read-cookie");

            Assert.Equal("Cookie:ALPHA", read1.Title);
            Assert.Equal("Cookie:BETA", read2.Title);

            // 2. AX @eN snapshot, stale-epoch detection, fill, click, and vault secret fill
            var cForm = await pw.CreateContextAsync(new BrowserContextOptions(
                "ctxForm",
                AllowedSecretDomain: "127.0.0.1",
                AllowLoopbackTestExemption: true));

            var snap = await pw.NavigateAndSnapshotAsync(cForm, $"{baseUrl}/form");
            var nameRef = snap.Refs.First(r => r.Name.Contains("Full Name", StringComparison.Ordinal));
            var passRef = snap.Refs.First(r => r.IsPassword);
            var btnRef = snap.Refs.First(r => r.Role == "button");

            // Stale epoch rejection returns LatestSnapshot cleanly
            var staleEx = await Assert.ThrowsAsync<StaleElementRefException>(() =>
                pw.ExecuteRefActionAsync(cForm, new BrowserRefAction("click", btnRef.RefId, snap.Epoch + 999)));
            Assert.NotNull(staleEx.LatestSnapshot);

            // Use updated epoch from latest snapshot
            var latestSnap = staleEx.LatestSnapshot!;
            var latestName = latestSnap.Refs.First(r => r.Name.Contains("Full Name", StringComparison.Ordinal));
            var afterFill = await pw.ExecuteRefActionAsync(cForm, new BrowserRefAction("fill", latestName.RefId, latestSnap.Epoch, "Ada"));

            var afterSecretPassRef = afterFill.Refs.First(r => r.IsPassword);
            await pw.FillSecretRefAsync(cForm, afterSecretPassRef.RefId, afterFill.Epoch, "demo_token");

            var refreshed = await pw.CaptureLiveSnapshotAsync();
            var latestBtn = refreshed.AxRefs.First(r => r.Role == "button");
            await pw.ExecuteRefActionAsync(cForm, new BrowserRefAction("click", latestBtn.RefId, refreshed.DomSnapshotEpoch));

            Assert.Contains("SUBMITTED:Ada", pw.LastTextPreview);

            // Secret value MUST NEVER appear in action history
            var auditBlob = string.Join("\n", pw.GetActionHistory().Select(h => $"{h.ActionType}:{h.SelectorOrDetails}"));
            Assert.DoesNotContain(secretLiteral, auditBlob, StringComparison.Ordinal);

            // Verify image ring pruning helper
            var imgs = Enumerable.Range(0, 20).Select(i => $"img_{i}").ToList();
            PlaywrightBrowserWorker.PruneScreenshotRing(imgs);
            Assert.Equal(2, imgs.Count);
            Assert.Equal("img_18", imgs[0]);
            Assert.Equal("img_19", imgs[1]);
        }
        finally
        {
            listener.Stop();
            await serverTask;
            try { if (System.IO.Directory.Exists(tempVaultDir)) System.IO.Directory.Delete(tempVaultDir, true); } catch { }
        }
    }
}
