using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Capabilities;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using Windows.Media.SpeechSynthesis;

namespace OpenClawTray.Services;

/// <summary>
/// Renders Study Audio Overview multi-speaker transcripts into a single playable PCM WAV file
/// using SPARK's configured TTS pipeline (Kokoro, Piper, Windows SpeechSynthesizer) with distinct speaker voices.
/// </summary>
public sealed class StudyAudioRendererAdapter : IStudyAudioRenderer
{
    private readonly TextToSpeechService _tts;
    private const int TargetSampleRate = 22050;

    public StudyAudioRendererAdapter(TextToSpeechService tts)
    {
        _tts = tts ?? throw new ArgumentNullException(nameof(tts));
    }

    public async Task<StudyAudioRenderResult> RenderPodcastAsync(
        IReadOnlyList<AudioDialogueTurn> turns,
        string outputWavPath,
        string? preferredTtsProvider = null,
        CancellationToken ct = default)
    {
        if (turns == null || turns.Count == 0)
        {
            return new StudyAudioRenderResult(false, null, "none", 0, "Audio script contains no dialogue turns.");
        }

        var dir = Path.GetDirectoryName(outputWavPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var installedVoices = SpeechSynthesizer.AllVoices.ToList();
        string? alexVoice = installedVoices.FirstOrDefault()?.Id;
        string? mayaVoice = installedVoices.Count > 1 ? installedVoices[1].Id : alexVoice;

        var combinedSamples = new List<short>(TargetSampleRate * 30);
        int pauseSamples = (int)(TargetSampleRate * 0.30); // 300ms natural pause between hosts
        string effectiveProvider = preferredTtsProvider ?? TtsCapability.WindowsProvider;
        string? notice = null;

        try
        {
            foreach (var turn in turns)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(turn.SpeechText)) continue;

                var isMaya = turn.Speaker.Contains("Maya", StringComparison.OrdinalIgnoreCase);
                string? voiceHint = null;
                if (string.Equals(preferredTtsProvider, TtsCapability.WindowsProvider, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(preferredTtsProvider))
                {
                    voiceHint = isMaya ? mayaVoice : alexVoice;
                }

                var (wavBytes, providerUsed, turnNotice) = await _tts.SynthesizeWavBytesAsync(new TtsSpeakArgs
                {
                    Text = turn.SpeechText.Length > 4500 ? turn.SpeechText[..4500] : turn.SpeechText,
                    Provider = string.IsNullOrWhiteSpace(preferredTtsProvider) ? null : preferredTtsProvider,
                    VoiceId = voiceHint
                }, ct).ConfigureAwait(false);

                effectiveProvider = providerUsed;
                if (string.IsNullOrWhiteSpace(notice) && !string.IsNullOrWhiteSpace(turnNotice))
                {
                    notice = turnNotice;
                }

                var mono = ExtractAndResampleToMono22050(wavBytes);
                combinedSamples.AddRange(mono);
                for (int p = 0; p < pauseSamples; p++) combinedSamples.Add(0);
            }

            if (combinedSamples.Count == 0)
            {
                return new StudyAudioRenderResult(false, null, effectiveProvider, 0, "TTS engine produced zero audio samples.");
            }

            var finalWav = EncodePcm16MonoWav(combinedSamples.ToArray(), TargetSampleRate);
            var tmpPath = outputWavPath + ".tmp." + Guid.NewGuid().ToString("N");
            await File.WriteAllBytesAsync(tmpPath, finalWav, ct).ConfigureAwait(false);
            File.Move(tmpPath, outputWavPath, overwrite: true);

            double durationSec = (double)combinedSamples.Count / TargetSampleRate;
            return new StudyAudioRenderResult(true, outputWavPath, effectiveProvider, durationSec, notice);
        }
        catch (Exception ex)
        {
            return new StudyAudioRenderResult(false, null, effectiveProvider, 0, $"Audio synthesis failed: {ex.Message}");
        }
    }

    private static short[] ExtractAndResampleToMono22050(byte[] wavBytes)
    {
        if (wavBytes.Length < 44) return [];

        int channels = 1;
        int sampleRate = TargetSampleRate;
        int bitsPerSample = 16;
        int dataOffset = 0;
        int dataLength = 0;

        // Parse RIFF chunks cleanly (Windows SpeechSynthesizer often has extra chunks before 'data')
        int pos = 12;
        while (pos + 8 <= wavBytes.Length)
        {
            var chunkId = Encoding.ASCII.GetString(wavBytes, pos, 4);
            int chunkSize = BitConverter.ToInt32(wavBytes, pos + 4);
            int payloadPos = pos + 8;

            if (chunkId == "fmt " && payloadPos + 16 <= wavBytes.Length)
            {
                channels = BitConverter.ToInt16(wavBytes, payloadPos + 2);
                sampleRate = BitConverter.ToInt32(wavBytes, payloadPos + 4);
                bitsPerSample = BitConverter.ToInt16(wavBytes, payloadPos + 14);
            }
            else if (chunkId == "data")
            {
                dataOffset = payloadPos;
                dataLength = Math.Min(chunkSize, wavBytes.Length - payloadPos);
                break;
            }

            pos = payloadPos + Math.Max(0, chunkSize + (chunkSize & 1));
        }

        if (dataLength <= 0 || bitsPerSample != 16 || sampleRate <= 0 || channels <= 0) return [];

        int frameCount = dataLength / (channels * 2);
        var monoSource = new short[frameCount];
        for (int i = 0; i < frameCount; i++)
        {
            int sum = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                int byteIdx = dataOffset + (i * channels + ch) * 2;
                sum += BitConverter.ToInt16(wavBytes, byteIdx);
            }
            monoSource[i] = (short)(sum / channels);
        }

        if (sampleRate == TargetSampleRate) return monoSource;

        int targetCount = Math.Max(1, (int)((long)frameCount * TargetSampleRate / sampleRate));
        var resampled = new short[targetCount];
        double ratio = (double)(frameCount - 1) / Math.Max(1, targetCount - 1);
        for (int i = 0; i < targetCount; i++)
        {
            double srcPos = i * ratio;
            int idx = (int)srcPos;
            double frac = srcPos - idx;
            short s0 = monoSource[Math.Clamp(idx, 0, frameCount - 1)];
            short s1 = monoSource[Math.Clamp(idx + 1, 0, frameCount - 1)];
            resampled[i] = (short)(s0 + (s1 - s0) * frac);
        }
        return resampled;
    }

    private static byte[] EncodePcm16MonoWav(short[] samples, int sampleRate)
    {
        int dataSize = samples.Length * 2;
        using var ms = new MemoryStream(44 + dataSize);
        using var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataSize);
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(sampleRate);
        w.Write(sampleRate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataSize);
        foreach (var s in samples) w.Write(s);
        w.Flush();
        return ms.ToArray();
    }
}
