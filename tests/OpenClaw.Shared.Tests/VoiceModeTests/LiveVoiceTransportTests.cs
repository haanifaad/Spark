using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Audio.Live;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Session;
using Xunit;

namespace OpenClaw.Shared.Tests.VoiceModeTests;

public sealed class LiveVoiceTransportTests : IDisposable
{
    private readonly string _tempDir;

    public LiveVoiceTransportTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp19_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    private static int AllocatePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    [Fact]
    public async Task OpenAIRealtimeTransport_StreamsAudioAndReceivesTurnCompletion()
    {
        int port = AllocatePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        string? capturedBeta = null;
        string? capturedAuth = null;
        var receivedFrames = new List<string>();
        var serverReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            capturedBeta = ctx.Request.Headers["OpenAI-Beta"];
            capturedAuth = ctx.Request.Headers["Authorization"];
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            var ws = wsCtx.WebSocket;

            var buf = new byte[16 * 1024];
            // Read audio append frame
            var r1 = await ws.ReceiveAsync(buf, CancellationToken.None);
            receivedFrames.Add(Encoding.UTF8.GetString(buf, 0, r1.Count));

            // Push back transcript delta, audio delta, and turn_complete
            var deltaTxt = Encoding.UTF8.GetBytes("{\"type\":\"response.audio_transcript.delta\",\"delta\":\"Hello Spark\"}");
            await ws.SendAsync(deltaTxt, WebSocketMessageType.Text, true, CancellationToken.None);

            var audioB64 = Convert.ToBase64String(new byte[] { 10, 20, 30, 40 });
            var deltaAud = Encoding.UTF8.GetBytes($"{{\"type\":\"response.audio.delta\",\"delta\":\"{audioB64}\"}}");
            await ws.SendAsync(deltaAud, WebSocketMessageType.Text, true, CancellationToken.None);

            var done = Encoding.UTF8.GetBytes("{\"type\":\"response.done\"}");
            await ws.SendAsync(done, WebSocketMessageType.Text, true, CancellationToken.None);

            // Read cancel / interrupt frame
            var r2 = await ws.ReceiveAsync(buf, CancellationToken.None);
            receivedFrames.Add(Encoding.UTF8.GetString(buf, 0, r2.Count));
            serverReady.TrySetResult();

            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        });

        await using var transport = new OpenAIRealtimeTransport(model: "gpt-4o-realtime-preview", explicitApiKey: "sk-test-oai-123");
        await using var session = new SparkLiveSession(new SparkLiveSessionOptions { EnableBargeIn = true }, transport);

        var audioReceived = new List<byte>();
        var completedTcs = new TaskCompletionSource<SparkLiveTurn>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AssistantAudioReceived += chunk => audioReceived.AddRange(chunk.ToArray());
        session.TurnCompleted += turn =>
        {
            if (turn.Role == "assistant") completedTcs.TrySetResult(turn);
        };

        await session.ConnectAsync($"ws://127.0.0.1:{port}/");
        await session.PushInputAudioAsync(new byte[] { 1, 2, 3, 4 });

        var turn = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await transport.SendControlMessageAsync("interrupt", "{}", CancellationToken.None);
        await serverReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await serverTask;

        Assert.Equal("realtime=v1", capturedBeta);
        Assert.Equal("Bearer sk-test-oai-123", capturedAuth);
        Assert.Equal("Hello Spark", turn.Text);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, audioReceived.ToArray());
        Assert.Contains("\"input_audio_buffer.append\"", receivedFrames[0]);
        Assert.Contains("\"response.cancel\"", receivedFrames[1]);
    }

    [Fact]
    public async Task GeminiLiveTransport_SendsSetupAndHandlesAudioPlusBargeIn()
    {
        int port = AllocatePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var receivedFrames = new List<string>();
        var serverDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            var ws = wsCtx.WebSocket;
            var buf = new byte[16 * 1024];

            // 1. Setup frame
            var r1 = await ws.ReceiveAsync(buf, CancellationToken.None);
            receivedFrames.Add(Encoding.UTF8.GetString(buf, 0, r1.Count));

            // 2. Audio chunk frame
            var r2 = await ws.ReceiveAsync(buf, CancellationToken.None);
            receivedFrames.Add(Encoding.UTF8.GetString(buf, 0, r2.Count));

            var audioB64 = Convert.ToBase64String(new byte[] { 77, 88, 99 });
            var serverMsg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                serverContent = new
                {
                    modelTurn = new
                    {
                        parts = new object[]
                        {
                            new { text = "Gemini Live reply" },
                            new { inlineData = new { mimeType = "audio/pcm", data = audioB64 } }
                        }
                    },
                    turnComplete = true
                }
            }));
            await ws.SendAsync(serverMsg, WebSocketMessageType.Text, true, CancellationToken.None);

            serverDone.TrySetResult();
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);
        });

        await using var transport = new GeminiLiveTransport("gemini-2.5-flash-native-audio", explicitApiKey: "gem-key-xyz");
        await using var session = new SparkLiveSession(new SparkLiveSessionOptions(), transport);

        var completedTcs = new TaskCompletionSource<SparkLiveTurn>(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioBytes = new List<byte>();
        session.AssistantAudioReceived += chunk => audioBytes.AddRange(chunk.ToArray());
        session.TurnCompleted += t =>
        {
            if (t.Role == "assistant") completedTcs.TrySetResult(t);
        };

        await session.ConnectAsync($"ws://127.0.0.1:{port}/");
        await session.PushInputAudioAsync(new byte[] { 9, 8, 7 });

        var turn = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await serverDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await serverTask;

        Assert.Contains("\"setup\"", receivedFrames[0]);
        Assert.Contains("\"realtimeInput\"", receivedFrames[1]);
        Assert.Equal("Gemini Live reply", turn.Text);
        Assert.Equal(new byte[] { 77, 88, 99 }, audioBytes.ToArray());
    }

    [Fact]
    public async Task SqliteConversationTurnSyncTarget_PersistsVoiceAndSessionTurns()
    {
        var dbPath = Path.Combine(_tempDir, "spark_live_test.db");
        using var db = new SparkDatabaseService(dbPath);
        await db.InitializeAsync();

        var syncTarget = new SqliteConversationTurnSyncTarget(db);
        await syncTarget.SyncTurnAsync("conv-live-1", "user", "What is on my schedule?", DateTime.UtcNow, isInterrupted: false);
        await syncTarget.SyncTurnAsync("conv-live-1", "assistant", "You have an architecture review.", DateTime.UtcNow, isInterrupted: true);

        await using var conn = await db.OpenConnectionAsync();
        await using var cmd1 = conn.CreateCommand();
        cmd1.CommandText = "SELECT COUNT(*) FROM voice_turns WHERE voice_session_id = $id;";
        cmd1.Parameters.AddWithValue("$id", "conv-live-1");
        long voiceCount = Convert.ToInt64(await cmd1.ExecuteScalarAsync());

        await using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $id;";
        cmd2.Parameters.AddWithValue("$id", "conv-live-1");
        long msgCount = Convert.ToInt64(await cmd2.ExecuteScalarAsync());

        Assert.Equal(2L, voiceCount);
        Assert.Equal(2L, msgCount);
    }
}
