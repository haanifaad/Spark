using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Study.Domain;

namespace OpenClaw.Shared.Study.Contracts;

public sealed record StudyAudioRenderResult(
    bool Success,
    string? AudioFilePath,
    string ProviderUsed,
    double DurationSeconds,
    string? LimitationNotice = null);

/// <summary>
/// Converts multi-speaker Audio Overview transcripts into playable WAV audio files
/// using configured SPARK TTS engines (Kokoro, Piper, Windows Speech, ElevenLabs, MiniMax).
/// </summary>
public interface IStudyAudioRenderer
{
    Task<StudyAudioRenderResult> RenderPodcastAsync(
        IReadOnlyList<AudioDialogueTurn> turns,
        string outputWavPath,
        string? preferredTtsProvider = null,
        CancellationToken ct = default);
}
