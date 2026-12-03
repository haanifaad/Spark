using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Audio;
using OpenClaw.Shared.Audio.Voice;
using OpenClaw.Shared.Security;
using OpenClaw.Shared.VoiceMode;
using Xunit;

namespace OpenClaw.Shared.Tests.VoiceModeTests;

public sealed class UnifiedVoicePipelineTests : IDisposable
{
    private readonly string _tempDir;

    public UnifiedVoicePipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"spark_wp18_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void SpeechToTextService_HallucinationFilter_RejectsBlankAndRepetitionLoops()
    {
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination(""));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("   ... !!! "));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("[BLANK_AUDIO]"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("(blank audio)"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("[MUSIC]"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("Thanks for watching!"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("Subtitles by Amara.org"));
        Assert.True(SpeechToTextService.IsLikelyWhisperHallucination("you you you you you"));

        Assert.False(SpeechToTextService.IsLikelyWhisperHallucination("Check my inbox for messages"));

        var filtered = SpeechToTextService.FilterHallucinatedSegments(
        [
            new TranscriptionResult { Text = "[BLANK_AUDIO]" },
            new TranscriptionResult { Text = "Open SPARK terminal" },
            new TranscriptionResult { Text = "Thank you for watching." }
        ]);

        var single = Assert.Single(filtered);
        Assert.Equal("Open SPARK terminal", single.Text);
    }

    [Fact]
    public void SparkVoiceTextSanitizer_StripsThinkBlocksAndMarkdown_BeforeSpeech()
    {
        var raw = "<think>Let me analyze the user's request step by step.\nInternal trace.</think>\nHere is the **answer** with [a link](https://example.com).<think>unclosed trailing thought";
        var spoken = SparkVoiceTextSanitizer.StripForSpeech(raw);

        Assert.DoesNotContain("analyze the user", spoken);
        Assert.DoesNotContain("unclosed trailing thought", spoken);
        Assert.DoesNotContain("<think>", spoken);
        Assert.DoesNotContain("**", spoken);
        Assert.Contains("Here is the answer with a link.", spoken);
    }

    [Fact]
    public async Task UnifiedVoiceSessionCoordinator_VadSpeechDuringSpeaking_TriggersBargeInUnder200Ms()
    {
        int stopPlaybackCalls = 0;
        var startedSpeaking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        double? reportedLatencyMs = null;

        using var coordinator = new UnifiedVoiceSessionCoordinator(
            turnHandler: (_, _) => Task.FromResult("Sure, explaining the architecture now."),
            speakHandler: async (_, ct) =>
            {
                startedSpeaking.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            },
            stopPlaybackHandler: () => Interlocked.Increment(ref stopPlaybackCalls));

        coordinator.BargeInTriggered += ms => reportedLatencyMs = ms;
        coordinator.Start();

        var turnTask = coordinator.ProcessUtteranceAsync("Explain SPARK");
        await startedSpeaking.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(VoiceAssistantState.AssistantSpeaking, coordinator.State);

        coordinator.NotifyVadSpeechState(isSpeaking: true, probability: 0.92f);
        await turnTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(stopPlaybackCalls >= 1);
        Assert.NotNull(reportedLatencyMs);
        Assert.InRange(reportedLatencyMs!.Value, 0.0, 200.0);
        Assert.Equal(VoiceAssistantState.Listening, coordinator.State);
    }

    [Fact]
    public async Task UnifiedVoiceSessionCoordinator_FiltersHallucination_AndStripsThinkBeforeTts()
    {
        int llmCalls = 0;
        string? spokenSentToTts = null;

        using var coordinator = new UnifiedVoiceSessionCoordinator(
            turnHandler: (_, _) =>
            {
                llmCalls++;
                return Task.FromResult("<think>secret chain of thought</think>The **build** passed cleanly.");
            },
            speakHandler: (text, _) =>
            {
                spokenSentToTts = text;
                return Task.CompletedTask;
            },
            stopPlaybackHandler: () => { });

        coordinator.Start();

        var ignored = await coordinator.ProcessUtteranceAsync("[BLANK_AUDIO]");
        Assert.Equal(string.Empty, ignored);
        Assert.Equal(0, llmCalls);

        var spoken = await coordinator.ProcessUtteranceAsync("Status update");
        Assert.Equal(1, llmCalls);
        Assert.Equal("The build passed cleanly.", spoken);
        Assert.Equal("The build passed cleanly.", spokenSentToTts);
    }

    [Fact]
    public async Task VoiceModeCredentialStore_UsesDpapiSparkCredentialVault()
    {
        var vault = new SparkCredentialVault(_tempDir);
        var store = new VoiceModeCredentialStore(vault);

        await store.SetApiKeyAsync(VoiceCapabilityKind.Speaking, "sk-voice-speaking-secret");
        Assert.False(File.Exists(Path.Combine(_tempDir, ".master.key")));

        Assert.Equal("sk-voice-speaking-secret", await store.GetApiKeyAsync(VoiceCapabilityKind.Speaking));
        Assert.Equal("sk-voice-speaking-secret", vault.GetApiKey("voicemode:speaking"));
    }
}
