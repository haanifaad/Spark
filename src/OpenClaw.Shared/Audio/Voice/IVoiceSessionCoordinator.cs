using System;
using System.Threading;
using System.Threading.Tasks;

namespace OpenClaw.Shared.Audio.Voice;

/// <summary>
/// Single unified voice session coordinator contract governing microphone mute/AEC state,
/// Silero VAD barge-in (&lt;200ms abort), Whisper hallucination filtering, personal vocabulary
/// normalization, LLM turn dispatch, &lt;think&gt; sanitization, and TTS playback.
/// </summary>
public interface IVoiceSessionCoordinator : IDisposable
{
    VoiceAssistantState State { get; }
    bool IsMicMuted { get; }
    bool EchoCancellationEnabled { get; }
    bool EnableBargeIn { get; set; }
    double LastBargeInLatencyMs { get; }

    void Start();
    void Stop();
    void SetMicMuted(bool muted);
    void SetEchoCancellation(bool enabled);

    /// <summary>
    /// Handles a VAD speech onset/offset transition. During AssistantSpeaking,
    /// triggers synchronous &lt;200ms playback stop if EnableBargeIn is enabled.
    /// </summary>
    void NotifyVadSpeechState(bool isSpeaking, float probability = 1.0f);

    /// <summary>
    /// Runs an end-to-end turn: hallucination filter -> vocabulary normalization ->
    /// LLM/Division execution -> &lt;think&gt; strip -> TTS synthesis/playback.
    /// </summary>
    Task<string> ProcessUtteranceAsync(string rawUtterance, CancellationToken ct = default);

    event Action<VoiceAssistantState>? StateChanged;
    event Action<double>? BargeInTriggered;
    event Action<string>? UtteranceFilteredOrNormalized;
    event Action<string>? SpeechReadyForTts;
    event Action<Exception>? Faulted;
}
