using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Creative;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using Xunit;

namespace OpenClaw.Shared.Tests.Creative;

public sealed class SparkCreativityProductionTests : IDisposable
{
    private readonly string _tempDir;

    public SparkCreativityProductionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp20_21_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void CreativeAppRegistry_Has16CleanApps_AndExcludesCraftAnything()
    {
        Assert.Equal(16, CreativeAppRegistry.AllApplications.Count);
        Assert.False(CreativeAppRegistry.TryGetApplication("craft-anything", out _));

        foreach (var app in CreativeAppRegistry.AllApplications)
        {
            Assert.DoesNotContain("-main", app.RelativeSourcePath);
        }

        Assert.Equal("anicraft-cli.exe", CreativeAppRegistry.GetApplication("anispark").CliExecutableName);
        Assert.Equal(".lcpreset", CreativeAppRegistry.GetApplication("lightspark").DefaultExtension);
        Assert.Equal(".vectorcraft", CreativeAppRegistry.GetApplication("vectorspark").DefaultExtension);
        Assert.Equal(".anicraft", CreativeAppRegistry.GetApplication("anispark").DefaultExtension);
        Assert.Equal(".ecproj", CreativeAppRegistry.GetApplication("effectspark").DefaultExtension);
        Assert.Equal(".fcproj", CreativeAppRegistry.GetApplication("filmspark").DefaultExtension);
    }

    [Fact]
    public async Task CreativeToolchainManager_ProbesEmptyAndStagedDirectoriesHonestly()
    {
        var manager = new CreativeToolchainManager(_tempDir);
        var probes = await manager.ProbeAllAsync();

        Assert.Equal(16, probes.Count);
        Assert.All(probes, p => Assert.Equal(CreativeAppAvailability.NotInstalled, p.Availability));

        // Stage dummy photocraft-cli.exe -> CliReady
        var photoDir = Path.Combine(_tempDir, "photocraft");
        Directory.CreateDirectory(photoDir);
        var cliExe = Path.Combine(photoDir, "photocraft-cli.exe");
        await File.WriteAllBytesAsync(cliExe, [0x4D, 0x5A, 0x90, 0x00]);

        var photoProbe = await manager.ProbeAppAsync("photospark");
        Assert.Equal(CreativeAppAvailability.CliReady, photoProbe.Availability);
        Assert.Equal(cliExe, photoProbe.CliExePath);
        Assert.NotNull(photoProbe.Sha256);

        // Corrupt checksum mismatch -> CorruptHash
        await File.WriteAllTextAsync(cliExe + ".sha256", "0000000000000000000000000000000000000000000000000000000000000000");
        var corruptProbe = await manager.ProbeAppAsync("photospark");
        Assert.Equal(CreativeAppAvailability.CorruptHash, corruptProbe.Availability);
    }

    [Fact]
    public void CreativeProjectManager_MagicByteGuard_RejectsFakePngOrPdfRenaming()
    {
        var fakePng = Path.Combine(_tempDir, "disguised.png");
        File.WriteAllText(fakePng, "{\"fake\":\"json_not_png\"}");

        Assert.Throws<InvalidDataException>(() =>
            CreativeProjectManager.ValidateOutputAndBuildReceipt(fakePng, ".png"));

        var fakePdf = Path.Combine(_tempDir, "disguised.pdf");
        File.WriteAllText(fakePdf, "{\"fake\":\"json_not_pdf\"}");

        Assert.Throws<InvalidDataException>(() =>
            CreativeProjectManager.ValidateOutputAndBuildReceipt(fakePdf, ".pdf"));
    }

    [Fact]
    public async Task CreativeProjectManager_ExchangeToSvgSynthesizesValidSvg_AndFailsMissingBinaryCli()
    {
        var toolchain = new CreativeToolchainManager(_tempDir);
        var manager = new CreativeProjectManager(_tempDir, toolchain);

        var proj = manager.CreateNewProject("photospark", "PosterDesign");
        manager.AddOrUpdateLayer("photospark", new CreativeSceneNode(
            "layer-1", "vector", "Hero Headline", true, 0.9,
            new Dictionary<string, string>(), Array.Empty<CreativeSceneNode>()));

        // Verified SVG synthesis includes real <svg> header and layer name
        var svgRes = await manager.ExchangeAssetAsync("photospark", "vectorspark", proj.FilePath);
        Assert.True(svgRes.Success);
        Assert.NotNull(svgRes.Receipt);
        var svgText = await File.ReadAllTextAsync(svgRes.OutputFilePath);
        Assert.Contains("<svg", svgText);
        Assert.Contains("Hero Headline", svgText);

        // Exporting to PNG without staged binary CLI must fail honestly (zero File.Copy fake!)
        var pngRes = await manager.ExchangeAssetAsync("photospark", "filmspark", proj.FilePath);
        Assert.False(pngRes.Success);
        Assert.Contains("not staged", pngRes.Message);
    }

    [Fact]
    public void CreativeJsonRpc_InspectDocumentReadsRealProjectLayers()
    {
        var projPath = Path.Combine(_tempDir, "custom.vectorcraft");
        File.WriteAllText(projPath, JsonSerializer.Serialize(new
        {
            layers = new[]
            {
                new { id = "custom-99", kind = "path", name = "Real Bezier Layer", visible = true, opacity = 0.8 }
            }
        }));

        var res = CreativeJsonRpc.Execute(new CreativeJsonRequest
        {
            Application = "vectorspark",
            Operation = "document.inspect",
            Arguments = new Dictionary<string, object?> { ["filePath"] = projPath }
        });

        Assert.Equal("success", res.Status);
        var layers = Assert.IsAssignableFrom<IReadOnlyList<CreativeSceneNode>>(res.Result["layers"]);
        var layer = Assert.Single(layers);
        Assert.Equal("custom-99", layer.Id);
        Assert.Equal("Real Bezier Layer", layer.Name);
    }

    [Fact]
    public void ArtCraftMcpAdapterMap_CapturesProtocolQuirksAccurately()
    {
        var wordArgs = ArtCraftMcpAdapterMap.BuildMcpArguments("wordspark", _tempDir, controlPort: 9999);
        Assert.DoesNotContain("--connect", wordArgs);
        Assert.Contains("--automation-read-root", wordArgs);
        Assert.Contains("--automation-write-root", wordArgs);

        var filmArgs = ArtCraftMcpAdapterMap.BuildMcpArguments("filmspark", _tempDir, controlPort: 9876);
        Assert.DoesNotContain("--automation-read-root", filmArgs);
        Assert.Contains("--bridge", filmArgs);
        Assert.Contains("9876", filmArgs);

        var figArgs = ArtCraftMcpAdapterMap.BuildMcpArguments("figspark", _tempDir, controlPort: 7777);
        Assert.Contains("--attach", figArgs);

        Assert.True(ArtCraftMcpAdapterMap.GetAdapter("soundspark").RequiresOutOfProcessIsolation);
    }

    [Fact]
    public async Task CreativeLifecycleManager_FailsOrThrowsWhenMissing_AndSavesCanvasSketchToSqlite()
    {
        var lifecycle = new CreativeLifecycleManager(new CreativeToolchainManager(_tempDir));
        await Assert.ThrowsAsync<CreativeToolchainMissingException>(() =>
            lifecycle.LaunchApplicationOrThrowAsync("photospark"));

        var dbPath = Path.Combine(_tempDir, "spark_creative.db");
        using var db = new SparkDatabaseService(dbPath);
        await db.InitializeAsync();

        var mgr = new CreativeProjectManager(_tempDir, new CreativeToolchainManager(_tempDir));
        await mgr.SaveCanvasSketchAsync(db, "sketch-1", "Wireframe Sketch", "{\"strokes\":[[10,20]]}");

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT title FROM canvas_sketches WHERE id = 'sketch-1';";
        var savedTitle = (string?)await cmd.ExecuteScalarAsync();
        Assert.Equal("Wireframe Sketch", savedTitle);
    }

    [Fact]
    public async Task CreativeAgent_ExecutesViaInjectedInferenceEngine_AndSupportsApprovalResume()
    {
        var mock = new MockCreativeInference();
        var agent = new CreativeAgent(mock);

        var pending = await agent.ExecutePromptAsync("Delete all layers and export clean banner", "photospark");
        Assert.Equal(CreativeAgentExecutionState.WaitingForApproval, pending.State);
        Assert.True(pending.RequiresApproval);

        var completed = await agent.ApprovePendingTaskAsync(pending.TaskId);
        Assert.Equal(CreativeAgentExecutionState.Completed, completed.State);
        Assert.Contains("mock-creative-output", completed.ResponseText);
    }

    [Fact]
    public void StageArtCraftToolchainScript_CheckFlagsOnly_ReportsCleanVectorAndNoBrand()
    {
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "scripts", "Stage-ArtCraftToolchain.ps1"));
        Assert.True(File.Exists(script), $"Missing staging script at '{script}'");

        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("-CheckFlagsOnly");

        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(15_000);
        Assert.Equal(0, proc.ExitCode);
        Assert.Contains("bundled-fonts", output);
        Assert.Contains("docs/brand", output);
        Assert.Contains("heif", output);
    }

    private sealed class MockCreativeInference : ISparkInferenceEngine
    {
        public Task<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>>(Array.Empty<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>());

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SparkInferenceCompletionResult
            {
                Success = true,
                Content = "mock-creative-output",
                ModelUsed = "mock-model"
            });

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new SparkStreamEvent { TextDelta = "mock-creative-output", IsCompleted = true, ModelUsed = "mock-model" };
        }
    }
}
