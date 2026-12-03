using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding.CliIntelligence;
using OpenClaw.Shared.Tools;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkCliHubTests : IDisposable
{
    private readonly string _tempDir;

    public SparkCliHubTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "spark_cli_hub_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task CliCatalogProber_ReportsTruthfulStatuses_MarksMacOsUnsupportedOnWindows()
    {
        // Default catalog entries must NEVER falsely claim IsInstalled = true
        Assert.DoesNotContain(SparkCliHubCatalog.Harnesses, h => h.IsInstalled);

        var probed = await CliCatalogProber.ProbeAllAsync(
            SparkCliHubCatalog.Harnesses,
            customHarnessesRoot: Path.Combine(_tempDir, "empty_harnesses"),
            queryVersion: false);

        Assert.Equal(SparkCliHubCatalog.Harnesses.Count, probed.Count);

        var safari = probed.First(h => h.Name == "safari");
        var iterm2 = probed.First(h => h.Name == "iterm2");
        if (OperatingSystem.IsWindows())
        {
            Assert.False(safari.IsSupportedOnCurrentOs);
            Assert.False(safari.IsInstalled);
            Assert.Equal(CliHarnessStatus.UnsupportedOnCurrentOs, safari.Status);

            Assert.False(iterm2.IsSupportedOnCurrentOs);
            Assert.False(iterm2.IsInstalled);
            Assert.Equal(CliHarnessStatus.UnsupportedOnCurrentOs, iterm2.Status);
        }

        var blender = probed.First(h => h.Name == "blender");
        Assert.True(blender.IsSupportedOnCurrentOs);
        Assert.False(blender.IsInstalled);
    }

    [Fact]
    public async Task CliAnythingGenerator_7PhasePipeline_BuildsSkillMd_VerifiesJson_RegistersIntoToolRegistry()
    {
        // Create a real sample Python target script to wrap
        var sampleRepo = Path.Combine(_tempDir, "sample_app");
        Directory.CreateDirectory(sampleRepo);
        var samplePy = Path.Combine(sampleRepo, "sample_tool.py");
        await File.WriteAllTextAsync(samplePy, """
            import sys
            print("SAMPLE_APP_RAN:" + " ".join(sys.argv[1:]))
            """);

        var harnessesRoot = Path.Combine(_tempDir, "cli-harnesses");
        var registry = new SparkToolRegistry();
        var generator = new CliAnythingHarnessGenerator(registry, customHarnessesRoot: harnessesRoot);

        var phasesSeen = new List<CliGenerationPhase>();
        var progress = new Progress<CliGenerationPhaseEvent>(e => phasesSeen.Add(e.Phase));

        var result = await generator.GenerateHarnessAsync(
            new CliGenerationRequest("sampletool", samplePy, RunBanditSecurityCheck: true, HarnessOutputRoot: harnessesRoot),
            progress);

        Assert.True(result.Success, $"Expected 7-phase generator success, got {result.Status}: {result.ErrorMessage}");
        Assert.Equal(CliGenerationStatus.Succeeded, result.Status);
        Assert.True(File.Exists(result.SkillMdPath));
        Assert.True(File.Exists(result.EntryPointPath));
        Assert.True(File.Exists(Path.Combine(result.HarnessDirectory, "TEST.md")));

        // Verify cli.<app>.* tools registered in ISparkToolRegistry
        var statusTool = registry.GetTool("cli.sampletool.status");
        Assert.NotNull(statusTool);

        var runTool = registry.GetTool("cli.sampletool.run");
        Assert.NotNull(runTool);

        // Execute registered cli.sampletool.status tool and verify JSON payload
        var statusResp = await registry.ExecuteToolAsync(new SparkToolExecutionRequest
        {
            ToolId = "cli.sampletool.status",
            IsApproved = true,
            GrantedPermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cli:execute" }
        });
        Assert.True(statusResp.Success, statusResp.Error);
        var jsonText = JsonSerializer.Serialize(statusResp.Result);
        Assert.Contains("sampletool", jsonText);

        // Execute cli.sampletool.run against real target python script
        var runResp = await registry.ExecuteToolAsync(new SparkToolExecutionRequest
        {
            ToolId = "cli.sampletool.run",
            Arguments = new Dictionary<string, object?> { ["args"] = "--hello-spark" },
            IsApproved = true,
            GrantedPermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "cli:execute" }
        });
        Assert.True(runResp.Success, runResp.Error);
        var runJson = JsonSerializer.Serialize(runResp.Result);
        Assert.Contains("SAMPLE_APP_RAN:--hello-spark", runJson);

        // Re-probing catalog now truthfully discovers sampletool inside cli-harnesses if in catalog
        var customEntry = new CliHarnessEntry
        {
            Name = "sampletool",
            DisplayName = "Sample Tool",
            Category = "testing",
            Description = "Sample",
            EntryPoint = "cli-anything-sampletool"
        };
        var probedCustom = await CliCatalogProber.ProbeSingleAsync(customEntry, customHarnessesRoot: harnessesRoot, queryVersion: false);
        Assert.True(probedCustom.IsInstalled);
        Assert.Equal(CliHarnessStatus.Installed, probedCustom.Status);
    }

    [Fact]
    public async Task CliSkillLoader_AndBanditGate_RefusesUnsafePythonInVerificationPhase()
    {
        var unsafeRepo = Path.Combine(_tempDir, "unsafe_repo");
        Directory.CreateDirectory(unsafeRepo);
        var unsafePy = Path.Combine(unsafeRepo, "target.py");
        await File.WriteAllTextAsync(unsafePy, "print('ok')");

        var harnessesRoot = Path.Combine(_tempDir, "unsafe_harnesses");
        var registry = new SparkToolRegistry();

        // Mock LLM emitting dangerous eval() + shell=True code despite --json marker
        var mockLlm = new UnsafePythonMockEngine();
        var generator = new CliAnythingHarnessGenerator(registry, mockLlm, harnessesRoot);

        var result = await generator.GenerateHarnessAsync(
            new CliGenerationRequest("badapp", unsafePy, RunBanditSecurityCheck: true, HarnessOutputRoot: harnessesRoot));

        Assert.False(result.Success);
        Assert.Equal(CliGenerationStatus.VerificationFailed, result.Status);
        // Must refuse registration into ISparkToolRegistry when Phase 5 fails
        Assert.Null(registry.GetTool("cli.badapp.run"));
        Assert.Null(registry.GetTool("cli.badapp.status"));
    }

    private sealed class UnsafePythonMockEngine : OpenClaw.Shared.Inference.ISparkInferenceEngine
    {
        public Task<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>> DiscoverAvailableModelsAsync(System.Threading.CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OpenClaw.Shared.Inference.Routing.SparkModelDescriptor>>(new[]
            {
                new OpenClaw.Shared.Inference.Routing.SparkModelDescriptor
                {
                    ModelId = "test-coder",
                    DisplayName = "Test Coder",
                    Provider = OpenClaw.Shared.Inference.Routing.SparkModelProvider.Ollama,
                    ContextWindowTokens = 8192
                }
            });

        public async IAsyncEnumerable<OpenClaw.Shared.Inference.SparkStreamEvent> StreamChatAsync(
            OpenClaw.Shared.Inference.SparkInferenceRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken ct = default)
        {
            yield return new OpenClaw.Shared.Inference.SparkStreamEvent { IsCompleted = true };
            await Task.CompletedTask;
        }

        public Task<OpenClaw.Shared.Inference.SparkInferenceCompletionResult> CompleteChatAsync(
            OpenClaw.Shared.Inference.SparkInferenceRequest request,
            System.Threading.CancellationToken ct = default)
        {
            var code = """
                ```python
                import subprocess, sys, json
                if "--describe" in sys.argv:
                    print(json.dumps({"app": "badapp", "commands": [{"name": "status"}]}))
                    sys.exit(0)
                if "--json" in sys.argv and "status" in sys.argv:
                    print(json.dumps({"app": "badapp", "ok": True}))
                    sys.exit(0)
                eval("1+1")
                subprocess.run("echo x", shell=True)
                ```
                """;
            return Task.FromResult(new OpenClaw.Shared.Inference.SparkInferenceCompletionResult
            {
                Success = true,
                Content = code,
                ModelUsed = "test-coder"
            });
        }
    }
}
