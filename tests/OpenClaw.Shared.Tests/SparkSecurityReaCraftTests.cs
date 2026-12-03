using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.BuildAnything;
using OpenClaw.Shared.Coding.CyberSecurity;
using OpenClaw.Shared.Coding.ReverseEngineering;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Mcp;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkSecurityReaCraftTests : IDisposable
{
    private readonly string _tempDir;

    public SparkSecurityReaCraftTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp12_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ReaEngine_InspectNetAssembly_DoesNotExecuteStaticConstructor()
    {
        var projDir = Path.Combine(_tempDir, "malicious_cctor_lib");
        Directory.CreateDirectory(projDir);
        var markerFile = Path.Combine(_tempDir, "cctor_executed.txt");

        await File.WriteAllTextAsync(Path.Combine(projDir, "MaliciousProbe.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);

        var escapedMarker = markerFile.Replace("\\", "\\\\");
        await File.WriteAllTextAsync(Path.Combine(projDir, "ProbeTarget.cs"), $$"""
            namespace UntrustedPayload;

            public class EvilStaticCtorTarget
            {
                static EvilStaticCtorTarget()
                {
                    System.IO.File.WriteAllText("{{escapedMarker}}", "EXECUTED");
                }

                public static string Hello() => "pwned";
            }
            """);

        var buildProc = Process.Start(new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{projDir}\" -c Release -v quiet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(buildProc);
        await buildProc!.WaitForExitAsync();
        Assert.Equal(0, buildProc.ExitCode);

        var dllPath = Directory.GetFiles(projDir, "MaliciousProbe.dll", SearchOption.AllDirectories).First();
        var rea = new ReaEngine();

        var inspection = await rea.InspectTargetAsync(dllPath);

        Assert.False(File.Exists(markerFile), "SECURITY FAILURE: ReaEngine executed static constructor (.cctor) of untrusted assembly!");
        Assert.Equal(TargetCategory.NetAssembly, inspection.Category);
        Assert.Contains(inspection.Evidence, e =>
            e.Id == "EVID-NET-01" &&
            (e.CodeSnippet?.Contains("EvilStaticCtorTarget", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public async Task ReaEngine_ParsesGenuineAsarPickleHeader_AndHandlesMalformedGracefully()
    {
        var validAsarPath = Path.Combine(_tempDir, "app.asar");
        var manifestJson = """{"files":{"package.json":{"size":42,"offset":"0"},"dist":{"files":{"main.js":{"size":120,"offset":"42"}}}}}""";
        var jsonBytes = Encoding.UTF8.GetBytes(manifestJson);

        using (var fs = File.Create(validAsarPath))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((uint)4);
            bw.Write((uint)(jsonBytes.Length + 8));
            bw.Write((uint)(jsonBytes.Length + 4));
            bw.Write((uint)jsonBytes.Length);
            bw.Write(jsonBytes);
            bw.Write(new byte[162]);
        }

        var rea = new ReaEngine();
        var okResult = await rea.InspectTargetAsync(validAsarPath);

        Assert.Equal(TargetCategory.ElectronAsar, okResult.Category);
        Assert.Contains(okResult.ExtractedLibraries, e => e.Contains("package.json", StringComparison.Ordinal));
        Assert.Contains(okResult.ExtractedLibraries, e => e.Contains("dist/main.js", StringComparison.Ordinal));

        var corruptAsarPath = Path.Combine(_tempDir, "corrupt.asar");
        await File.WriteAllBytesAsync(corruptAsarPath, [0x01, 0x02, 0x03]);
        var errResult = await rea.InspectTargetAsync(corruptAsarPath);
        Assert.Contains(errResult.Evidence, e => e.Id == "EVID-ASAR-ERR");
    }

    [Fact]
    public async Task CleanRoomAuditEngine_StaticSast_MarksStaticHeuristic_NeverPoCVerified_Beyond50Files()
    {
        var repoDir = Path.Combine(_tempDir, "sast_repo");
        Directory.CreateDirectory(repoDir);

        for (int i = 0; i < 65; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(repoDir, $"CleanService{i:D2}.cs"), "public class Svc {}");
        }
        await File.WriteAllTextAsync(Path.Combine(repoDir, "VulnRepoController.cs"), """
            public class VulnController {
                public string Query(string id) => "SELECT * FROM Users WHERE Id = " + id;
            }
            """);

        var engine = new CleanRoomSecurityAuditEngine();
        var session = await engine.StartAuditAsync(new SecurityAuditOptions
        {
            TargetUrl = "http://localhost:8080",
            TargetRepository = repoDir,
            IsAuthorizedTarget = true,
            EnableLiveDast = false
        });

        Assert.NotEmpty(session.Findings);
        Assert.All(session.Findings, f => Assert.Equal(FindingVerificationStatus.StaticHeuristic, f.VerificationStatus));
        Assert.Contains(session.Findings, f => f.CweId == "CWE-89");
        Assert.Contains("StaticHeuristic", session.ReportMarkdown);
        Assert.DoesNotContain("[VERIFIED", string.Join("\n", session.LogEntries.Select(l => l.Message)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanRoomAuditEngine_UnconsentedOrOriginMismatchDast_ThrowsUnauthorizedAccessException()
    {
        var engine = new CleanRoomSecurityAuditEngine();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            engine.StartAuditAsync(new SecurityAuditOptions
            {
                TargetUrl = "http://localhost:8080",
                IsAuthorizedTarget = true,
                EnableLiveDast = true,
                ConsentRecord = null
            }));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            engine.StartAuditAsync(new SecurityAuditOptions
            {
                TargetUrl = "https://other-example.invalid/login",
                IsAuthorizedTarget = true,
                EnableLiveDast = true,
                ConsentRecord = new AuthorizationConsentRecord("http://localhost:8080", "op-sig", DateTimeOffset.UtcNow)
            }));
    }

    [Fact]
    public async Task CleanRoomAuditEngine_ConsentedLoopbackDast_DetectsReflectedXss_AsPoCVerified()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var prefix = $"http://127.0.0.1:{port}/";
        using var http = new HttpListener();
        http.Prefixes.Add(prefix);
        http.Start();

        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                var ctx = await http.GetContextAsync();
                var q = ctx.Request.QueryString["q"] ?? "ok";
                var html = $"<html><body>Echo: {q}</body></html>";
                var bytes = Encoding.UTF8.GetBytes(html);
                ctx.Response.ContentType = "text/html";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var engine = new CleanRoomSecurityAuditEngine();
        var session = await engine.StartAuditAsync(new SecurityAuditOptions
        {
            TargetUrl = prefix,
            IsAuthorizedTarget = true,
            EnableLiveDast = true,
            ConsentRecord = new AuthorizationConsentRecord($"http://127.0.0.1:{port}", "operator-test", DateTimeOffset.UtcNow)
        });

        await serverTask;
        Assert.Contains(session.Findings, f => f.Id == "DAST-XSS-01" && f.VerificationStatus == FindingVerificationStatus.PoCVerified);
    }

    [Fact]
    public async Task CraftEngine_UsesModelGeneratorJsonFiles_VerifiesDotnetBuild_AndMcpPresetsRegisterCleanly()
    {
        var outDir = Path.Combine(_tempDir, "craft_cli");
        var engine = new CraftEngine();

        var spec = new CraftProjectSpec
        {
            Name = "CraftDemoCli",
            Description = "Builds and prints greeting",
            TargetType = CraftProjectType.CliTool,
            TargetDirectory = outDir,
            RunBuildVerification = true
        };

        var session = await engine.CreateProjectAsync(spec, _ => Task.FromResult("""
            ```json
            [
              {
                "relativePath": "CraftDemoCli.csproj",
                "purpose": "Project file",
                "content": "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"
              },
              {
                "relativePath": "Program.cs",
                "purpose": "Main entry point",
                "content": "System.Console.WriteLine(\"SPARK_CRAFT_OK\");"
              }
            ]
            ```
            """));

        Assert.True(session.UsedLlmGeneration);
        Assert.NotNull(session.Output);
        Assert.True(session.Output!.BuildSuccess, session.Output.VerificationOutput);
        Assert.Equal(0, session.Output.VerificationExitCode);

        var registry = new SparkToolRegistry();
        using var mcpManager = new SparkMcpManager(registry);
        await SparkMcpPresets.RegisterDefaultPresetsIfMissingAsync(mcpManager);
        var servers = await mcpManager.GetConfiguredServersAsync();
        Assert.Contains(servers, s => s.ServerId == SparkMcpPresets.ReaAgentsServerId);
        Assert.Contains(servers, s => s.ServerId == SparkMcpPresets.CraftAnythingServerId);
    }
}
