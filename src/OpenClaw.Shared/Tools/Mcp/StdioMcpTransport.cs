using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Tools.Mcp;

public sealed class StdioMcpTransport : IMcpClientTransport
{
    private readonly McpServerDefinition _definition;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();

    private Process? _process;
    private WindowsJobObject? _jobObject;
    private StreamWriter? _stdinWriter;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private bool _disposed;
    private int _restartAttempts;
    private const int MaxRestartAttempts = 3;

    public bool IsConnected
    {
        get
        {
            lock (_stateLock)
            {
                return _process != null && !_process.HasExited && !_disposed;
            }
        }
    }

    public event EventHandler<string>? Disconnected;

    public StdioMcpTransport(McpServerDefinition definition)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (IsConnected) return;
            CleanupProcess_UnderLock();
        }

        await StartProcessAsync(ct).ConfigureAwait(false);
    }

    private async Task StartProcessAsync(CancellationToken ct)
    {
        var resolvedExecutable = ResolveExecutable(_definition.CommandOrUrl);
        var psi = new ProcessStartInfo
        {
            FileName = resolvedExecutable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        if (!string.IsNullOrWhiteSpace(_definition.WorkingDirectory) && Directory.Exists(_definition.WorkingDirectory))
        {
            psi.WorkingDirectory = _definition.WorkingDirectory;
        }

        if (_definition.Args != null)
        {
            foreach (var arg in _definition.Args)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        if (resolvedExecutable.EndsWith("node.exe", StringComparison.OrdinalIgnoreCase) ||
            resolvedExecutable.EndsWith("node", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.Exited += (s, e) => OnProcessExited();

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start MCP process: {_definition.CommandOrUrl}");
        }

        var job = new WindowsJobObject();
        job.AssignProcess(process);

        _stdinWriter = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = true
        };

        _readerCts = new CancellationTokenSource();
        _readerTask = Task.Run(() => ReadLoopAsync(process.StandardOutput, _readerCts.Token));

        lock (_stateLock)
        {
            _process = process;
            _jobObject = job;
            _restartAttempts = 0;
        }

        await PerformHandshakeAsync(ct).ConfigureAwait(false);
    }

    private async Task PerformHandshakeAsync(CancellationToken ct)
    {
        var initParams = new
        {
            protocolVersion = "2024-11-05",
            capabilities = new
            {
                tools = new { },
                resources = new { },
                prompts = new { },
                skills = new { }
            },
            clientInfo = new
            {
                name = "SPARK",
                version = "1.0.0"
            }
        };

        using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        initCts.CancelAfter(TimeSpan.FromSeconds(20));

        var response = await SendRequestAsync("initialize", initParams, initCts.Token).ConfigureAwait(false);
        await SendNotificationAsync("notifications/initialized", new { }, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> SendRequestAsync(string method, object? @params, CancellationToken ct = default)
    {
        if (!IsConnected)
        {
            await AttemptAutoReconnectAsync(ct).ConfigureAwait(false);
        }

        var requestId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[requestId] = tcs;

        var payload = new
        {
            jsonrpc = "2.0",
            id = requestId,
            method,
            @params
        };

        var json = JsonSerializer.Serialize(payload);

        using var reg = ct.Register(() =>
        {
            if (_pendingRequests.TryRemove(requestId, out var cancelledTcs))
            {
                cancelledTcs.TrySetCanceled(ct);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SendNotificationAsync("notifications/cancelled", new
                        {
                            requestId,
                            reason = "Client requested cancellation"
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                });
            }
        });

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stdinWriter == null)
            {
                throw new InvalidOperationException("MCP transport writer is not connected.");
            }

            await _stdinWriter.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task SendNotificationAsync(string method, object? @params, CancellationToken ct = default)
    {
        if (!IsConnected) return;

        var payload = new
        {
            jsonrpc = "2.0",
            method,
            @params
        };

        var json = JsonSerializer.Serialize(payload);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stdinWriter != null)
            {
                await _stdinWriter.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(StreamReader stdout, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var line = await stdout.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                ProcessIncomingLine(line);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Disconnected?.Invoke(this, $"Stdio read error: {ex.Message}");
                break;
            }
        }
    }

    private void ProcessIncomingLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("id", out var idElem))
            {
                var id = idElem.GetString() ?? idElem.GetRawText();
                if (!string.IsNullOrEmpty(id) && _pendingRequests.TryRemove(id, out var tcs))
                {
                    if (root.TryGetProperty("error", out var errorElem))
                    {
                        var msg = errorElem.TryGetProperty("message", out var m) ? m.GetString() : errorElem.GetRawText();
                        var code = errorElem.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : (int?)null;
                        tcs.TrySetException(new McpRpcException(msg ?? "Unknown MCP error", code, errorElem.GetRawText()));
                    }
                    else if (root.TryGetProperty("result", out var resultElem))
                    {
                        tcs.TrySetResult(resultElem.Clone());
                    }
                    else
                    {
                        tcs.TrySetResult(root.Clone());
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void OnProcessExited()
    {
        Disconnected?.Invoke(this, $"Process exited unexpectedly with code {_process?.ExitCode}.");
        foreach (var kvp in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
            {
                tcs.TrySetException(new IOException("MCP stdio process terminated abruptly."));
            }
        }
    }

    private async Task AttemptAutoReconnectAsync(CancellationToken ct)
    {
        if (_restartAttempts >= MaxRestartAttempts)
        {
            throw new InvalidOperationException($"MCP server exceeded max restart attempts ({MaxRestartAttempts}).");
        }

        _restartAttempts++;
        var delay = TimeSpan.FromMilliseconds(500 * Math.Pow(2, _restartAttempts - 1));
        await Task.Delay(delay, ct).ConfigureAwait(false);
        await ConnectAsync(ct).ConfigureAwait(false);
    }

    private void CleanupProcess_UnderLock()
    {
        try
        {
            _readerCts?.Cancel();
            _readerCts?.Dispose();
            _readerCts = null;

            _stdinWriter?.Dispose();
            _stdinWriter = null;

            if (_process != null && !_process.HasExited)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch { }
            }
            _process?.Dispose();
            _process = null;

            _jobObject?.Dispose();
            _jobObject = null;
        }
        catch { }
    }

    private static string ResolveExecutable(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return command;

        if (File.Exists(command)) return Path.GetFullPath(command);

        if (command.Equals("node", StringComparison.OrdinalIgnoreCase) ||
            command.Equals("node.exe", StringComparison.OrdinalIgnoreCase))
        {
            return FindRealNodeExecutable() ?? command;
        }

        if (command.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
            command.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) ||
            command.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase))
        {
            var nodePath = FindRealNodeExecutable() ?? "node";
            return nodePath;
        }

        return command;
    }

    private static string? FindRealNodeExecutable()
    {
        var commonPaths = new[]
        {
            @"C:\Program Files\nodejs\node.exe",
            @"C:\Program Files (x86)\nodejs\node.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "node.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node.exe")
        };

        foreach (var path in commonPaths)
        {
            if (File.Exists(path)) return path;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), "node.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_stateLock)
        {
            CleanupProcess_UnderLock();
        }

        _writeLock.Dispose();
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_stateLock)
        {
            CleanupProcess_UnderLock();
        }

        _writeLock.Dispose();
    }
}
