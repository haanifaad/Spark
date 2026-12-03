using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.Git;

/// <summary>
/// Sidecar Git workspace snapshot service (OpenCode Snapshot.Service pattern).
/// Maintains an isolated GIT_DIR outside the target repository so pre-edit / pre-task
/// snapshots can diff and rollback cleanly without polluting the repository's own .git state.
/// Enforces a 2 MiB cap on untracked files.
/// </summary>
public sealed class SnapshotService
{
    public const long MaxUntrackedFileBytes = 2 * 1024 * 1024; // 2 MiB cap

    private readonly string _workspaceRoot;
    private readonly string _sidecarGitDir;

    public string SidecarGitDir => _sidecarGitDir;

    public SnapshotService(string workspaceRoot, string? customSnapshotRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        _workspaceRoot = Path.GetFullPath(workspaceRoot);

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(_workspaceRoot.ToLowerInvariant()));
        var hashHex = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();
        var root = customSnapshotRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SPARK",
            "git_snapshots");

        _sidecarGitDir = Path.Combine(root, hashHex);
    }

    public async Task<bool> EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (File.Exists(Path.Combine(_sidecarGitDir, "HEAD")))
            return true;

        Directory.CreateDirectory(_sidecarGitDir);

        // Initialize bare sidecar repo WITHOUT --work-tree so target workspace is never polluted with .git
        var (code, _, _) = await RunBareGitInitAsync(ct).ConfigureAwait(false);
        if (code != 0) return false;

        await RunSidecarGitAsync("config user.name \"SPARK Snapshot\"", ct).ConfigureAwait(false);
        await RunSidecarGitAsync("config user.email \"snapshot@spark.local\"", ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunBareGitInitAsync(CancellationToken ct)
    {
        using var job = new WindowsJobObject();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = $"init --bare \"{_sidecarGitDir}\"",
                WorkingDirectory = _sidecarGitDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        try
        {
            if (!process.Start()) return (-1, string.Empty, "Failed to start git");
            job.AssignProcess(process);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var o = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var e = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (process.ExitCode, await o.ConfigureAwait(false), await e.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// Captures a sidecar Git tree snapshot of the workspace while capping untracked files at 2 MiB.
    /// Returns the tree hash, or null if git is unavailable.
    /// </summary>
    public async Task<string?> TakeSnapshotAsync(string label = "snapshot", CancellationToken ct = default)
    {
        if (!Directory.Exists(_workspaceRoot)) return null;
        if (!await EnsureInitializedAsync(ct).ConfigureAwait(false)) return null;

        // Collect eligible files under workspace respecting .git/bin/obj/node_modules exclusions & 2 MiB cap
        var eligibleRelativePaths = new List<string>();
        var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "bin", "obj", "node_modules", ".vs"
        };

        try
        {
            var stack = new Stack<string>();
            stack.Push(_workspaceRoot);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (ignoredDirs.Contains(name)) continue;
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push(sub);
                }

                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var info = new FileInfo(file);
                    if (info.Length > MaxUntrackedFileBytes) continue;
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var rel = Path.GetRelativePath(_workspaceRoot, file).Replace('\\', '/');
                    eligibleRelativePaths.Add(rel);
                }
            }
        }
        catch
        {
            return null;
        }

        // Clear sidecar index and stage eligible files safely in chunks
        await RunSidecarGitAsync("read-tree --empty", ct).ConfigureAwait(false);

        const int chunkSize = 40;
        for (int i = 0; i < eligibleRelativePaths.Count; i += chunkSize)
        {
            var chunk = eligibleRelativePaths.Skip(i).Take(chunkSize).Select(p => $"\"{p}\"");
            var args = $"update-index --add -- {string.Join(" ", chunk)}";
            await RunSidecarGitAsync(args, ct).ConfigureAwait(false);
        }

        var (treeCode, treeOut, _) = await RunSidecarGitAsync("write-tree", ct).ConfigureAwait(false);
        if (treeCode != 0) return null;

        var treeHash = treeOut.Trim();
        return string.IsNullOrWhiteSpace(treeHash) ? null : treeHash;
    }

    public async Task<string> DiffFromSnapshotAsync(string treeHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(treeHash)) return string.Empty;
        if (!await EnsureInitializedAsync(ct).ConfigureAwait(false)) return string.Empty;

        var (code, stdout, _) = await RunSidecarGitAsync($"diff \"{treeHash}\"", ct).ConfigureAwait(false);
        return code == 0 ? stdout : string.Empty;
    }

    public async Task<bool> RestoreSnapshotAsync(string treeHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(treeHash)) return false;
        if (!await EnsureInitializedAsync(ct).ConfigureAwait(false)) return false;

        var (readCode, _, _) = await RunSidecarGitAsync($"read-tree \"{treeHash}\"", ct).ConfigureAwait(false);
        if (readCode != 0) return false;

        var (checkoutCode, _, _) = await RunSidecarGitAsync("checkout-index -a -f", ct).ConfigureAwait(false);
        return checkoutCode == 0;
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunSidecarGitAsync(string gitSubcommand, CancellationToken ct)
    {
        using var job = new WindowsJobObject();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                Arguments = $"--git-dir=\"{_sidecarGitDir}\" --work-tree=\"{_workspaceRoot}\" {gitSubcommand}",
                WorkingDirectory = _workspaceRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        try
        {
            if (!process.Start()) return (-1, string.Empty, "Failed to start git");
            job.AssignProcess(process);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            var outTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (process.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            return (-1, string.Empty, ex.Message);
        }
    }
}
