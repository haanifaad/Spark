using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Audio.Vocabulary;
using OpenClaw.Shared.Audio.WakeWord;
using OpenClaw.Shared.VoiceMode;

namespace OpenClaw.Shared.Audio.Voice;

/// <summary>
/// Unified native C# voice coordinator bridging capture/VAD, Whisper hallucination filtering,
/// vocabulary normalization, LLM execution (<see cref="IVoiceModeDivisionService"/> or custom handler),
/// &lt;think&gt; block sanitization, and immediate &lt;200ms TTS barge-in.
/// </summary>
public sealed class UnifiedVoiceSessionCoordinator : IVoiceSessionCoordinator
{
    private readonly object _gate = new();
    private readonly SparkPersonalVocabulary _vocabulary;
    private readonly IWakeWordDetector _wakeWordDetector;
    private readonly Func<string, CancellationToken, Task<string>> _turnHandler;
    private readonly Func<string, CancellationToken, Task> _speakHandler;
    private readonly Action _stopPlaybackHandler;

    private VoiceAssistantState _state = VoiceAssistantState.Idle;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _speakingCts;
    private bool _isMicMuted;
    private bool _echoCancellationEnabled = true;
    private bool _enableBargeIn = true;
    private double _lastBargeInLatencyMs;
    private bool _disposed;

    public VoiceAssistantState State
    {
        get { lock (_gate) return _state; }
    }

    public bool IsMicMuted
    {
        get { lock (_gate) return _isMicMuted; }
    }

    public bool EchoCancellationEnabled
    {
        get { lock (_gate) return _echoCancellationEnabled; }
    }

    public bool EnableBargeIn
    {
        get { lock (_gate) return _enableBargeIn; }
        set { lock (_gate) _enableBargeIn = value; }
    }

    public double LastBargeInLatencyMs
    {
        get { lock (_gate) return _lastBargeInLatencyMs; }
    }

    public event Action<VoiceAssistantState>? StateChanged;
    public event Action<double>? BargeInTriggered;
    public event Action<string>? UtteranceFilteredOrNormalized;
    public event Action<string>? SpeechReadyForTts;
    public event Action<Exception>? Faulted;

    public UnifiedVoiceSessionCoordinator(
        IVoiceModeDivisionService voiceDivisionService,
        Func<string, CancellationToken, Task> speakHandler,
        Action stopPlaybackHandler,
        SparkPersonalVocabulary? vocabulary = null,
        IWakeWordDetector? wakeWordDetector = null)
        : this(
            async (text, ct) =>
            {
                var res = await voiceDivisionService.VoiceInteractAsync(text, ct).ConfigureAwait(false);
                return res.Result ?? (res.Success ? "Completed." : res.Error ?? "Could not complete request.");
            },
            speakHandler,
            stopPlaybackHandler,
            vocabulary,
            wakeWordDetector)
    {
        ArgumentNullException.ThrowIfNull(voiceDivisionService);
    }

    public UnifiedVoiceSessionCoordinator(
        Func<string, CancellationToken, Task<string>> turnHandler,
        Func<string, CancellationToken, Task> speakHandler,
        Action stopPlaybackHandler,
        SparkPersonalVocabulary? vocabulary = null,
        IWakeWordDetector? wakeWordDetector = null)
    {
        _turnHandler = turnHandler ?? throw new ArgumentNullException(nameof(turnHandler));
        _speakHandler = speakHandler ?? throw new ArgumentNullException(nameof(speakHandler));
        _stopPlaybackHandler = stopPlaybackHandler ?? throw new ArgumentNullException(nameof(stopPlaybackHandler));
        _vocabulary = vocabulary ?? new SparkPersonalVocabulary();
        _wakeWordDetector = wakeWordDetector ?? new SparkWakeWordDetector();
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != VoiceAssistantState.Idle) return;
            _sessionCts = new CancellationTokenSource();
            _wakeWordDetector.Reset();
            TransitionTo(VoiceAssistantState.Listening);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed || _state == VoiceAssistantState.Idle) return;
            CancelSpeakingLocked();
            try { _sessionCts?.Cancel(); _sessionCts?.Dispose(); } catch { }
            _sessionCts = null;
            _stopPlaybackHandler();
            TransitionTo(VoiceAssistantState.Idle);
        }
    }

    public void SetMicMuted(bool muted)
    {
        lock (_gate)
        {
            _isMicMuted = muted;
        }
    }

    public void SetEchoCancellation(bool enabled)
    {
        lock (_gate)
        {
            _echoCancellationEnabled = enabled;
        }
    }

    public void NotifyVadSpeechState(bool isSpeaking, float probability = 1.0f)
    {
        if (!isSpeaking) return;

        bool triggered = false;
        double latencyMs = 0;

        lock (_gate)
        {
            if (_disposed || _isMicMuted) return;

            if (_state == VoiceAssistantState.AssistantSpeaking && _enableBargeIn)
            {
                var sw = Stopwatch.StartNew();
                CancelSpeakingLocked();
                _stopPlaybackHandler();
                sw.Stop();
                latencyMs = sw.Elapsed.TotalMilliseconds;
                _lastBargeInLatencyMs = latencyMs;
                TransitionTo(VoiceAssistantState.Interrupted);
                TransitionTo(VoiceAssistantState.Listening);
                triggered = true;
            }
        }

        if (triggered)
        {
            BargeInTriggered?.Invoke(latencyMs);
        }
    }

    public async Task<string> ProcessUtteranceAsync(string rawUtterance, CancellationToken ct = default)
    {
        if (SpeechToTextService.IsLikelyWhisperHallucination(rawUtterance))
            return string.Empty;

        var normalized = _vocabulary.NormalizeTranscript(rawUtterance.Trim());
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;

        UtteranceFilteredOrNormalized?.Invoke(normalized);

        CancellationToken sessionToken;
        lock (_gate)
        {
            if (_disposed) return string.Empty;
            if (_state == VoiceAssistantState.Idle)
            {
                _sessionCts ??= new CancellationTokenSource();
            }
            sessionToken = _sessionCts?.Token ?? CancellationToken.None;
            TransitionTo(VoiceAssistantState.ProcessingTurn);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
        try
        {
            var rawReply = await _turnHandler(normalized, linked.Token).ConfigureAwait(false);
            var spokenReply = SparkVoiceTextSanitizer.StripForSpeech(rawReply);

            if (string.IsNullOrWhiteSpace(spokenReply))
            {
                lock (_gate)
                {
                    if (_state == VoiceAssistantState.ProcessingTurn)
                        TransitionTo(VoiceAssistantState.Listening);
                }
                return string.Empty;
            }

            CancellationToken speakToken;
            lock (_gate)
            {
                if (_disposed || linked.IsCancellationRequested) return spokenReply;
                CancelSpeakingLocked();
                _speakingCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                speakToken = _speakingCts.Token;
                TransitionTo(VoiceAssistantState.AssistantSpeaking);
            }

            SpeechReadyForTts?.Invoke(spokenReply);

            try
            {
                await _speakHandler(spokenReply, speakToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return spokenReply;
            }

            lock (_gate)
            {
                if (_state == VoiceAssistantState.AssistantSpeaking)
                    TransitionTo(VoiceAssistantState.Listening);
            }

            return spokenReply;
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_state == VoiceAssistantState.ProcessingTurn)
                    TransitionTo(VoiceAssistantState.Listening);
            }
            return string.Empty;
        }
        catch (Exception ex)
        {
            lock (_gate) { TransitionTo(VoiceAssistantState.Faulted); }
            Faulted?.Invoke(ex);
            throw;
        }
    }

    private void CancelSpeakingLocked()
    {
        if (_speakingCts != null)
        {
            try { _speakingCts.Cancel(); _speakingCts.Dispose(); } catch { }
            _speakingCts = null;
        }
    }

    private void TransitionTo(VoiceAssistantState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(next);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CancelSpeakingLocked();
            try { _sessionCts?.Cancel(); _sessionCts?.Dispose(); } catch { }
            _sessionCts = null;
            _stopPlaybackHandler();
            _state = VoiceAssistantState.Idle;
        }
    }
}
