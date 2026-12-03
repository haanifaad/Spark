using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Coding;
using OpenClaw.Shared.Coding.Diagnostics;
using OpenClaw.Shared.Coding.Files;
using OpenClaw.Shared.Coding.Git;
using OpenClaw.Shared.Coding.Models;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using Xunit;

namespace OpenClaw.Shared.Tests;

public sealed class SparkCodeModeAgentTests : IDisposable
{
    private readonly string _tempRoot;

    public SparkCodeModeAgentTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "spark_wp09_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task CodingFileOperations_Enforces50Kb2000LinesAndSecretExclusions()
    {
        var ws = Path.Combine(_tempRoot, "sec_ws");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(Path.Combine(ws, ".git"));
        await File.WriteAllTextAsync(Path.Combine(ws, ".env"), "API_KEY=supersecret");
        await File.WriteAllTextAsync(Path.Combine(ws, "cert.pfx"), "pfxdata");
        await File.WriteAllTextAsync(Path.Combine(ws, "keys.dpapi.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(ws, ".git", "config"), "[core]");

        var largeLines = Enumerable.Range(1, 2500).Select(i => $"// Line {i}: " + new string('A', 60));
        var bigPath = Path.Combine(ws, "BigFile.cs");
        await File.WriteAllLinesAsync(bigPath, largeLines);

        var fileOps = new CodingFileOperationsEngine(ws, Path.Combine(_tempRoot, "backups"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileOps.ReadFileAsync(".env"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileOps.ReadFileAsync("cert.pfx"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileOps.ReadFileAsync("keys.dpapi.json"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileOps.ReadFileAsync(".git/config"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fileOps.ReadFileAsync("../outside.txt"));

        var (content, isBinary, totalLines, isTruncated) = await fileOps.ReadFileAsync("BigFile.cs");
        Assert.False(isBinary);
        Assert.Equal(2500, totalLines);
        Assert.True(isTruncated);
        Assert.True(Encoding.UTF8.GetByteCount(content) <= CodingFileOperationsEngine.MaxReadBytes + 512);
    }

    [Fact]
    public async Task BeginPatch_MultiFileTransactional_AppliesAndRollsBackAtomicallyOnMidBatchFailure()
    {
        var ws = Path.Combine(_tempRoot, "patch_ws");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "A.cs"), "public class A\n{\n    public int Value => 1;\n}\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "B.cs"), "public class B\n{\n    public string Name => \"old\";\n}\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "Old.cs"), "public class Old { }\n");

        var fileOps = new CodingFileOperationsEngine(ws, Path.Combine(_tempRoot, "patch_backups"));
        var editor = new CodeEditingEngine(fileOps);

        // 1. Successful 4-way patch (Add, Update, Move to, Delete)
        var okPatch = """
            *** Begin Patch
            *** Add File: Added.cs
            +public class Added { }
            *** Update File: A.cs
            @@ public class A
            -    public int Value => 1;
            +    public int Value => 42;
            *** Update File: B.cs
            *** Move to: BRenamed.cs
            @@ public class B
            -    public string Name => "old";
            +    public string Name => "new";
            *** Delete File: Old.cs
            *** End Patch
            """;

        var changes = await editor.ApplyBeginPatchAsync(okPatch);
        Assert.Equal(4, changes.Count);
        Assert.True(File.Exists(Path.Combine(ws, "Added.cs")));
        Assert.Contains("=> 42;", await File.ReadAllTextAsync(Path.Combine(ws, "A.cs")));
        Assert.False(File.Exists(Path.Combine(ws, "B.cs")));
        Assert.True(File.Exists(Path.Combine(ws, "BRenamed.cs")));
        Assert.False(File.Exists(Path.Combine(ws, "Old.cs")));

        // 2. Failing mid-batch patch (file 1 & 2 valid, file 3 fails -> must atomically roll back 1 & 2)
        var failingPatch = """
            *** Begin Patch
            *** Add File: PartialShouldRollback.cs
            +public class Temp { }
            *** Update File: A.cs
            @@ public class A
            -    public int Value => 42;
            +    public int Value => 999;
            *** Update File: NonExistentFile3.cs
            @@ missing
            -nope
            +never
            *** End Patch
            """;

        await Assert.ThrowsAnyAsync<Exception>(() => editor.ApplyBeginPatchAsync(failingPatch));
        Assert.Contains("=> 42;", await File.ReadAllTextAsync(Path.Combine(ws, "A.cs")));
        Assert.False(File.Exists(Path.Combine(ws, "PartialShouldRollback.cs")));
    }

    [Fact]
    public async Task SidecarSnapshotService_TakesDiffsAndRestoresWithoutPollutingRepoGit()
    {
        var ws = Path.Combine(_tempRoot, "snap_ws");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "Program.cs"), "Console.WriteLine(1);\n");
        // 3 MiB untracked binary exceeds 2 MiB cap and must be skipped
        await File.WriteAllBytesAsync(Path.Combine(ws, "huge.bin"), new byte[3 * 1024 * 1024]);

        var snap = new SnapshotService(ws, Path.Combine(_tempRoot, "sidecar_snaps"));
        var hash = await snap.TakeSnapshotAsync("initial");
        Assert.False(string.IsNullOrWhiteSpace(hash));
        Assert.False(Directory.Exists(Path.Combine(ws, ".git")));

        await File.WriteAllTextAsync(Path.Combine(ws, "Program.cs"), "Console.WriteLine(2);\n");
        var diff = await snap.DiffFromSnapshotAsync(hash!);
        Assert.Contains("-Console.WriteLine(1);", diff);
        Assert.Contains("+Console.WriteLine(2);", diff);

        var restored = await snap.RestoreSnapshotAsync(hash!);
        Assert.True(restored);
        Assert.Contains("Console.WriteLine(1);", await File.ReadAllTextAsync(Path.Combine(ws, "Program.cs")));
    }

    [Fact]
    public async Task CodeMode_FailFast_WhenZeroModelsConfigured()
    {
        var ws = Path.Combine(_tempRoot, "nomodel_ws");
        Directory.CreateDirectory(ws);
        await File.WriteAllTextAsync(Path.Combine(ws, "App.cs"), "class App {}");

        var dbPath = Path.Combine(_tempRoot, "nomodel.db");
        using var db = new SparkDatabaseService(dbPath);
        await db.InitializeAsync();

        var service = new CodingDivisionService(databaseService: db);
        await service.OpenWorkspaceAsync(ws);

        var emptyEngine = new ScriptedCodingInferenceEngine(models: Array.Empty<SparkModelDescriptor>());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SendAgenticPromptAsync("Fix bug", emptyEngine));
        Assert.Contains("Configure a coding model in Default Model / Local AI", ex.Message);

        // Verify SQLite persisted the recent workspace
        var recents = await service.GetRecentWorkspacesAsync(5);
        Assert.Contains(Path.GetFullPath(ws), recents, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CodeMode_EndToEnd_TempGitRepo_BeginPatch_ConPtyBuildTest_RepairLoop_ValidGitDiff()
    {
        if (!OperatingSystem.IsWindows()) return;

        var repo = Path.Combine(_tempRoot, "buggy_git_repo");
        Directory.CreateDirectory(repo);

        // Initialize real git repo with a C# project + deliberate compile/logic bug + test
        await RunGitAsync(repo, "init");
        await RunGitAsync(repo, "config user.email \"test@spark.local\"");
        await RunGitAsync(repo, "config user.name \"SPARK Test\"");

        await File.WriteAllTextAsync(Path.Combine(repo, "BuggyCalc.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <IsPackable>false</IsPackable>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.13.0" />
                <PackageReference Include="xunit" Version="2.9.3" />
                <PackageReference Include="xunit.runner.visualstudio" Version="3.0.2" />
              </ItemGroup>
            </Project>
            """);

        // Deliberate bug: Add subtracts instead of adding!
        await File.WriteAllTextAsync(Path.Combine(repo, "Calculator.cs"), """
            namespace BuggyCalc;

            public static class Calculator
            {
                public static int Add(int a, int b) => a - b;
            }
            """);

        await File.WriteAllTextAsync(Path.Combine(repo, "CalculatorTests.cs"), """
            using Xunit;
            namespace BuggyCalc;

            public class CalculatorTests
            {
                [Fact]
                public void Add_ReturnsSum()
                {
                    Assert.Equal(5, Calculator.Add(2, 3));
                }
            }
            """);

        await RunGitAsync(repo, "add .");
        await RunGitAsync(repo, "commit -m \"Initial buggy baseline\"");

        var dbPath = Path.Combine(_tempRoot, "code_e2e.db");
        using var db = new SparkDatabaseService(dbPath);
        await db.InitializeAsync();

        var stubLsp = new StubLspProvider();
        var service = new CodingDivisionService(lspProvider: stubLsp, databaseService: db);
        service.PermissionManager.UserPromptHandler = _ => Task.FromResult((true, true));
        await service.OpenWorkspaceAsync(repo);

        var model = new SparkModelDescriptor
        {
            ModelId = "qwen2.5-coder:7b",
            DisplayName = "Qwen Coder",
            Provider = SparkModelProvider.Ollama,
            ContextWindowTokens = 32768
        };

        int stepIdx = 0;
        var inference = new ScriptedCodingInferenceEngine(
            models: new[] { model },
            onRequest: req =>
            {
                stepIdx++;
                return stepIdx switch
                {
                    1 => ToolCallTurn("c1", "code_read", new JsonObject { ["path"] = "Calculator.cs" }),
                    2 => ToolCallTurn("c2", "code_apply_patch", new JsonObject
                    {
                        ["patch"] = "*** Begin Patch\n*** Update File: Calculator.cs\n@@ public static class Calculator\n-    public static int Add(int a, int b) => a - b;\n+    public static int Add(int a, int b) => a + b;\n*** End Patch"
                    }),
                    3 => ToolCallTurn("c3", "code_run_terminal", new JsonObject
                    {
                        ["command"] = "dotnet test BuggyCalc.csproj -v minimal"
                    }),
                    4 => ToolCallTurn("c4", "code_git_diff", new JsonObject()),
                    _ => new SparkStreamEvent[]
                    {
                        new() { TextDelta = "Fixed Calculator.Add using Begin Patch and verified dotnet test passes via ConPTY.", IsCompleted = true, ModelUsed = "qwen2.5-coder:7b" }
                    }
                };
            });

        var msg = await service.SendAgenticPromptAsync("Fix the Add bug and run tests", inference, "qwen2.5-coder:7b");

        Assert.NotNull(msg);
        Assert.True(msg.Content.Contains("code_apply_patch (OK)"), $"Unexpected msg.Content:\n{msg.Content}");
        Assert.Contains("Trace (4)", msg.Content);
        Assert.Contains("code_run_terminal (OK)", msg.Content);
        Assert.Contains("code_git_diff (OK)", msg.Content);

        // Verify LSP check ran automatically right after Begin Patch
        Assert.Contains("Calculator.cs", stubLsp.CheckedFiles);

        // Verify actual file & git diff on disk
        Assert.Contains("a + b;", await File.ReadAllTextAsync(Path.Combine(repo, "Calculator.cs")));
        var diff = await service.GetGitDiffAsync();
        Assert.Contains("-    public static int Add(int a, int b) => a - b;", diff);
        Assert.Contains("+    public static int Add(int a, int b) => a + b;", diff);

        // Verify ConPTY actually passed dotnet test inside the repo
        var testRes = await service.RunTestsAsync("dotnet test BuggyCalc.csproj --no-build -v normal");
        Assert.True(testRes.Success, $"Expected test suite to pass cleanly, output: {testRes.RawOutput}");
    }

    private static SparkStreamEvent[] ToolCallTurn(string id, string toolName, JsonObject args) => new[]
    {
        new SparkStreamEvent { ToolCall = new SparkToolCallRequest(id, toolName, args) },
        new SparkStreamEvent { IsCompleted = true, ModelUsed = "qwen2.5-coder:7b" }
    };

    private static async Task RunGitAsync(string cwd, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        await proc.WaitForExitAsync();
        if (proc.ExitCode != 0)
        {
            var err = await proc.StandardError.ReadToEndAsync();
            throw new InvalidOperationException($"git {args} failed: {err}");
        }
    }

    private sealed class StubLspProvider : ILspDiagnosticsProvider
    {
        public List<string> CheckedFiles { get; } = new();

        public Task<IReadOnlyList<LspDiagnostic>> CheckFilesAsync(
            string workspaceRoot,
            IReadOnlyList<string> relativeFilePaths,
            CancellationToken ct = default)
        {
            CheckedFiles.AddRange(relativeFilePaths);
            return Task.FromResult<IReadOnlyList<LspDiagnostic>>(Array.Empty<LspDiagnostic>());
        }
    }

    private sealed class ScriptedCodingInferenceEngine : ISparkInferenceEngine
    {
        private readonly IReadOnlyList<SparkModelDescriptor> _models;
        private readonly Func<SparkInferenceRequest, IEnumerable<SparkStreamEvent>>? _onRequest;

        public ScriptedCodingInferenceEngine(
            IReadOnlyList<SparkModelDescriptor> models,
            Func<SparkInferenceRequest, IEnumerable<SparkStreamEvent>>? onRequest = null)
        {
            _models = models;
            _onRequest = onRequest;
        }

        public Task<IReadOnlyList<SparkModelDescriptor>> DiscoverAvailableModelsAsync(CancellationToken ct = default) =>
            Task.FromResult(_models);

        public async IAsyncEnumerable<SparkStreamEvent> StreamChatAsync(
            SparkInferenceRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (_onRequest != null)
            {
                foreach (var evt in _onRequest(request))
                {
                    yield return evt;
                }
            }
            await Task.CompletedTask;
        }

        public Task<SparkInferenceCompletionResult> CompleteChatAsync(SparkInferenceRequest request, CancellationToken ct = default) =>
            Task.FromResult(new SparkInferenceCompletionResult
            {
                Success = true,
                Content = "OK",
                ModelUsed = _models.FirstOrDefault()?.ModelId ?? "none"
            });
    }
}
