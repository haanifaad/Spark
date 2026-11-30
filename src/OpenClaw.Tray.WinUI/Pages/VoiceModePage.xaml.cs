using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OpenClaw.Shared.VoiceMode;
using OpenClawTray.Helpers;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClawTray.Pages;

public sealed partial class VoiceModePage : Page, INavigationAware
{
    private static App CurrentApp => (App)Microsoft.UI.Xaml.Application.Current!;
    private readonly IVoiceModeDivisionService _voiceService;
    private readonly TextToSpeechService _ttsService;
    private CancellationTokenSource? _speakingCts;
    private VoiceService? _nativeVoiceService;
    private bool _isMicActive = true;
    private bool _isReasoningActive = false;
    private bool _isInitializingControls = true;
    private bool _isWebViewReady = false;
    public bool IsReasoningActive => _isReasoningActive;

    public VoiceModePage()
    {
        _voiceService = CurrentApp.Services?.GetService(typeof(IVoiceModeDivisionService)) as IVoiceModeDivisionService
            ?? new VoiceModeDivisionService(CurrentApp.DivisionManager);
        _ttsService = new TextToSpeechService(new AppLogger(), CurrentApp.Settings);

        _voiceService.LogMessageAppended += (s, msg) => AppendLog(msg);
        _voiceService.OutputReceived += (s, msg) => HandleRuntimeOutput(msg);
        _voiceService.ErrorReceived += (s, msg) => AppendLog($"[STDERR] {msg}");

        InitializeComponent();

        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppendLog("[SPARK Voice Mode] Initializing division environment...");
        try
        {
            // Initialize embedded live 60 FPS visualizer
            try
            {
                await VisualizerWebView.EnsureCoreWebView2Async();
                _isWebViewReady = true;
                var initMode = !string.IsNullOrEmpty(_voiceService.CurrentVisualMode) ? _voiceService.CurrentVisualMode : "standard";
                VisualizerWebView.NavigateToString(SparkVisualizerHtml.GetHtml(initMode));
            }
            catch (Exception webEx)
            {
                AppendLog($"[Visualizer] Embedded engine notice: {webEx.Message}");
            }

            await _voiceService.EnsureRuntimeStartedAsync();
            AppendLog("[SPARK Voice Mode] Runtime connected. Division capability guard active.");

            // Initialize and wire real native microphone and Whisper STT pipeline
            try
            {
                _nativeVoiceService = CurrentApp.VoiceServiceInstance ?? new VoiceService(new AppLogger(), CurrentApp.Settings);
                _nativeVoiceService.AudioLevelChanged += level =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isMicActive)
                        {
                            VoiceLevelBar.Value = Math.Clamp(level * 100f, 0f, 100f);
                        }
                    });
                };
                _nativeVoiceService.TranscriptionReceived += text =>
                {
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        if (!string.IsNullOrWhiteSpace(text) && _isMicActive)
                        {
                            // Barge-in: interrupt any active playback immediately
                            _speakingCts?.Cancel();
                            _ttsService.StopSpeaking();

                            AppendLog($"[Real Microphone STT] \"{text}\"");
                            LiveStateTitleText.Text = "THINKING...";
                            LiveSubtitleText.Text = $"User: \"{text}\"";

                            if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
                            {
                                try { await VisualizerWebView.CoreWebView2.ExecuteScriptAsync("window.setVoiceState('THINKING');"); } catch { }
                            }

                            var res = await _voiceService.VoiceInteractAsync(text);
                            var reply = res.Result ?? (res.Success ? "Operational action completed." : "Could not complete operation.");
                            AppendLog($"[Response] {reply}");

                            _ = PlayVoiceResponseAsync(reply);
                        }
                    });
                };
                _nativeVoiceService.SpeakingChanged += isSpeaking =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (isSpeaking)
                        {
                            LiveStateTitleText.Text = "SPEAKING...";
                        }
                        else if (_isMicActive)
                        {
                            LiveStateTitleText.Text = "LISTENING...";
                            LiveSubtitleText.Text = "I'm listening, Sir...";
                        }
                    });
                };
                AppendLog("[Audio Pipeline] Native microphone capture & Whisper STT pipeline connected.");
            }
            catch (Exception ex)
            {
                AppendLog($"[Audio Pipeline Init Note] {ex.Message}");
            }

            // Initial visual mode from service
            SelectComboTag(VisualModeCombo, _voiceService.CurrentVisualMode);

            // Sync visual mode and model from runtime
            var stateRes = await _voiceService.GetStateAsync();
            if (stateRes.Success && !string.IsNullOrEmpty(stateRes.RawJson))
            {
                using var doc = JsonDocument.Parse(stateRes.RawJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("visual_mode", out var vmProp))
                {
                    var mode = vmProp.GetString();
                    if (!string.IsNullOrEmpty(mode))
                    {
                        SelectComboTag(VisualModeCombo, mode);
                    }
                }
                if (root.TryGetProperty("model", out var mProp))
                {
                    var mod = mProp.GetString();
                    if (!string.IsNullOrEmpty(mod))
                    {
                        SelectComboTag(ModelCombo, mod);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[SPARK Voice Mode] Runtime warning: {ex.Message}");
        }
        finally
        {
            _isInitializingControls = false;
        }
    }

    private void SelectComboTag(ComboBox? combo, string? tag)
    {
        if (combo == null || string.IsNullOrEmpty(tag)) return;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                break;
            }
        }
    }

    private void AppendLog(string message)
    {
        var dispatcher = DispatcherQueue;
        if (dispatcher == null) return;
        dispatcher.TryEnqueue(() =>
        {
            if (LogOutputTextBox == null) return;
            var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            if (string.IsNullOrEmpty(LogOutputTextBox.Text))
            {
                LogOutputTextBox.Text = line;
            }
            else
            {
                LogOutputTextBox.Text += Environment.NewLine + line;
            }
            LogScrollViewer?.ChangeView(null, LogScrollViewer.ScrollableHeight, null);
        });
    }

    private void HandleRuntimeOutput(string jsonLine)
    {
        AppendLog($"[STDOUT] {jsonLine}");
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (root.TryGetProperty("voice_state", out var vs))
            {
                var st = vs.GetString()?.ToUpperInvariant() ?? "LISTENING";
                DispatcherQueue.TryEnqueue(async () =>
                {
                    LiveStateTitleText.Text = $"{st}...";
                    if (st == "SPEAKING")
                    {
                        LiveSubtitleText.Text = "Audio response playing...";
                    }
                    else if (st == "THINKING")
                    {
                        LiveSubtitleText.Text = "Let me process that, Sir...";
                    }
                    else
                    {
                        LiveSubtitleText.Text = "I'm listening, Sir...";
                    }

                    if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
                    {
                        try
                        {
                            await VisualizerWebView.CoreWebView2.ExecuteScriptAsync($"window.setVoiceState('{st}');");
                        }
                        catch { }
                    }
                });
            }
        }
        catch { }
    }

    // ── View Switcher: Voice UI vs Reasoning UI ─────────────────────────────
    private void OnVoiceUiViewClicked(object sender, RoutedEventArgs e)
    {
        _isReasoningActive = false;
        VoiceUiContainer.Visibility = Visibility.Visible;
        ReasoningUiContainer.Visibility = Visibility.Collapsed;
        VoiceUiViewButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        ReasoningViewButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        AppendLog("[Navigation] Switched to Voice UI workspace.");
    }

    private void OnReasoningViewClicked(object sender, RoutedEventArgs e)
    {
        _isReasoningActive = true;
        VoiceUiContainer.Visibility = Visibility.Collapsed;
        ReasoningUiContainer.Visibility = Visibility.Visible;
        VoiceUiViewButton.Style = (Style)Application.Current.Resources["DefaultButtonStyle"];
        ReasoningViewButton.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        AppendLog("[Navigation] Switched to Reasoning Core operational view.");
    }

    // ── Visual Experience & Model Switcher ──────────────────────────────────
    private async void OnVisualModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls || _voiceService == null || VisualModeCombo == null) return;
        if (VisualModeCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            if (HoloModeBadge != null)
            {
                var label = tag.ToLowerInvariant() switch
                {
                    "face" => "MODE: 3D FACE",
                    "reactor" => "MODE: ARC REACTOR",
                    "standard" => "MODE: STANDARD",
                    _ => "MODE: HOLO ORB"
                };
                HoloModeBadge.Text = label;
            }

            if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
            {
                try
                {
                    await VisualizerWebView.CoreWebView2.ExecuteScriptAsync($"window.setVisualMode('{tag}');");
                }
                catch { }
            }

            AppendLog($"[Visual Experience] Switching to {item.Content} ({tag})...");
            var res = await _voiceService.SetVisualModeAsync(tag);
            AppendLog($"[Visual Experience] Active mode: {tag} (success={res.Success})");
        }
    }

    private async void OnModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls || _voiceService == null || ModelCombo == null) return;
        if (ModelCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            AppendLog($"[Model Switcher] Switching to model: {item.Content} ({tag})...");
            var res = await _voiceService.SetModelAsync(tag);
            AppendLog($"[Model Switcher] Model updated: {tag} (success={res.Success})");
        }
    }

    private void OnCycleVisualModeClicked(object sender, RoutedEventArgs e)
    {
        if (VisualModeCombo == null || VisualModeCombo.Items.Count == 0) return;
        var nextIndex = (VisualModeCombo.SelectedIndex + 1) % VisualModeCombo.Items.Count;
        VisualModeCombo.SelectedIndex = nextIndex;
    }

    private async void OnLaunchAdaptiveUiClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Action] Launching SPARK Voice Mode Desktop Hologram...");
        try
        {
            await _voiceService.LaunchVoiceModeUiAsync();
            AppendLog("[Action] Desktop Hologram window dispatched.");
        }
        catch (Exception ex)
        {
            AppendLog($"[Error] Failed to launch Desktop Hologram: {ex.Message}");
        }
    }

    private async void OnMicToggleClicked(object sender, RoutedEventArgs e)
    {
        _isMicActive = !_isMicActive;
        MicStatusText.Text = _isMicActive ? "Mic: Ready" : "Mic: Muted";
        MicIcon.Glyph = _isMicActive ? "\uE720" : "\uE74F";
        LiveStateTitleText.Text = _isMicActive ? "LISTENING..." : "MUTED";
        LiveSubtitleText.Text = _isMicActive ? "I'm listening, Sir..." : "Microphone input paused.";
        VoiceLevelBar.Value = 0;
        AppendLog($"[Audio] Microphone status: {(_isMicActive ? "Active" : "Muted")}");

        if (_nativeVoiceService != null)
        {
            try
            {
                if (_isMicActive)
                {
                    await _nativeVoiceService.StartVoiceChatAsync();
                    AppendLog("[Audio Pipeline] Live microphone listening started.");
                }
                else
                {
                    await _nativeVoiceService.StopAsync();
                    AppendLog("[Audio Pipeline] Microphone capture stopped.");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[Audio Pipeline Error] {ex.Message}");
            }
        }
    }

    // ── Group 1: Voice Intelligence ─────────────────────────────────────────
    private async void OnTestPingClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 1 - Voice] Sending ping to runtime...");
        var res = await _voiceService.SendCommandAsync("ping");
        AppendLog($"[Group 1 - Voice] Result: success={res.Success}, output={res.Result ?? res.Error}");
    }

    private async void OnInterruptVoiceClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Voice Engine] Requesting speech and processing cancellation...");
        _speakingCts?.Cancel();
        _ttsService.StopSpeaking();
        if (_nativeVoiceService != null)
        {
            try
            {
                await _nativeVoiceService.StopAsync();
            }
            catch { }
        }
        var res = await _voiceService.InterruptVoiceAsync();
        LiveStateTitleText.Text = _isMicActive ? "LISTENING..." : "READY";
        LiveSubtitleText.Text = _isMicActive ? "I'm listening, Sir..." : "SPARK Voice ready.";
        VoiceLevelBar.Value = 0;
        if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
        {
            try { await VisualizerWebView.CoreWebView2.ExecuteScriptAsync($"window.setVoiceState('{(_isMicActive ? "LISTENING" : "READY")}');"); } catch { }
        }
        AppendLog($"[Voice Engine] Interruption complete: success={res.Success}");
    }

    // ── Group 2: Visual Awareness ───────────────────────────────────────────
    private async void OnScreenCaptureClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 2 - Visual] Capturing screen context...");
        var res = await _voiceService.ScreenCaptureAsync();
        AppendLog($"[Group 2 - Visual] Screen capture: success={res.Success}, output={res.Result ?? res.RawJson ?? res.Error}");
    }

    private async void OnVisualQAClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 2 - Visual] Querying vision module...");
        var res = await _voiceService.VisualQuestionAnsweringAsync("What is currently visible on the screen?");
        AppendLog($"[Group 2 - Visual] VQA response: success={res.Success}, output={res.Result ?? res.Error}");
    }

    // ── Group 3: Computer Control ───────────────────────────────────────────
    private async void OnScreenshotClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 3 - Computer] Taking desktop screenshot...");
        var res = await _voiceService.ExecuteComputerSettingAsync("screenshot");
        AppendLog($"[Group 3 - Computer] Screenshot result: success={res.Success}, output={res.Result ?? res.Error}");
    }

    private async void OnBrowserOpenClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 3 - Computer] Automating browser navigation to https://google.com...");
        var res = await _voiceService.BrowserControlAsync("go_to", new() { ["url"] = "https://google.com" });
        AppendLog($"[Group 3 - Computer] Browser result: success={res.Success}, output={res.Result ?? res.Error}");
    }

    private async void OnBrowserCloseClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 3 - Computer] Closing automated browser...");
        var res = await _voiceService.BrowserControlAsync("close");
        AppendLog($"[Group 3 - Computer] Browser result: success={res.Success}, output={res.Result ?? res.Error}");
    }

    private async void OnLaunchAppClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 3 - Computer] Launching application 'calc'...");
        var res = await _voiceService.OpenApplicationAsync("calc");
        AppendLog($"[Group 3 - Computer] Open app result: success={res.Success}, output={res.Result ?? res.Error}");
    }

    // ── Group 4 & 5: Autonomous Tasks & Memory ──────────────────────────────
    private async void OnLoadMemoryClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 5 - Memory] Retrieving persistent memory stores...");
        var res = await _voiceService.LoadMemoryAsync();
        AppendLog($"[Group 5 - Memory] Memory store loaded: success={res.Success}, json={res.RawJson}");
    }

    private async void OnSubmitTaskClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Group 4 - Tasks] Submitting autonomous multi-step task...");
        var res = await _voiceService.SubmitAutonomousTaskAsync("Research current system status and report.");
        AppendLog($"[Group 4 - Tasks] Task submitted: success={res.Success}, output={res.RawJson ?? res.Error}");
    }

    // ── Group 6: File Intelligence ──────────────────────────────────────────
    private async void OnChooseFileClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var filePath = await Win32FilePickerHelper.PickSingleFileAsync(IntPtr.Zero, "Select a file to analyze");
            if (!string.IsNullOrEmpty(filePath))
            {
                AppendLog($"[Group 6 - Files] Selected: {filePath}");
                var res = await _voiceService.ProcessFileAsync(filePath, "summarize");
                AppendLog($"[Group 6 - Files] Analysis result: success={res.Success}, output={res.Result ?? res.Error}");
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[Group 6 - Files] File selector error: {ex.Message}");
        }
    }

    private void OnClearOutputClicked(object sender, RoutedEventArgs e)
    {
        LogOutputTextBox.Text = string.Empty;
    }

    private async void OnSendCommandClicked(object sender, RoutedEventArgs e)
    {
        var cmd = CommandInputTextBox.Text.Trim();
        if (string.IsNullOrEmpty(cmd)) return;

        CommandInputTextBox.Text = string.Empty;
        AppendLog($"[Prompt] {cmd}");

        // Barge-in: stop any prior speech
        _speakingCts?.Cancel();
        _ttsService.StopSpeaking();

        LiveStateTitleText.Text = "THINKING...";
        LiveSubtitleText.Text = "Let me process that, Sir...";

        if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
        {
            try { await VisualizerWebView.CoreWebView2.ExecuteScriptAsync("window.setVoiceState('THINKING');"); } catch { }
        }

        VoiceModeCommandResult res;
        var lower = cmd.ToLowerInvariant();

        // Check if intent is email drafting / management
        if (lower.StartsWith("draft an email") || lower.StartsWith("send an email") || lower.StartsWith("write an email") || lower.Contains("email to"))
        {
            AppendLog("[Email Assistant] Routing natural command to Email Specialist...");
            res = await _voiceService.EmailAssistantAsync("draft", new() { ["prompt"] = cmd });
        }
        // Check if intent is WhatsApp messaging
        else if (lower.Contains("whatsapp") || lower.StartsWith("message ") || lower.StartsWith("text "))
        {
            AppendLog("[WhatsApp Assistant] Preparing message via authorized connector...");
            res = await _voiceService.SendMessageAsync("Contact", cmd, "whatsapp", false, "prepare");
        }
        // Check if intent is scheduling / calendar / reminder
        else if (lower.StartsWith("schedule") || lower.Contains("meeting") || lower.Contains("appointment") || lower.Contains("study session") || lower.Contains("study plan"))
        {
            AppendLog("[Schedule & Planning] Routing to Calendar & Planning Engine...");
            res = await _voiceService.ScheduleAssistantAsync(lower.Contains("plan") ? "plan_day" : "add", new() { ["title"] = cmd, ["prompt"] = cmd });
        }
        else
        {
            res = await _voiceService.VoiceInteractAsync(cmd);
        }

        var reply = res.Result ?? (res.Success ? "Operational action completed." : "Could not complete operation.");
        AppendLog($"[Response] success={res.Success}, output={reply}");

        _ = PlayVoiceResponseAsync(reply);
    }

    private async Task PlayVoiceResponseAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        // Clean markdown formatting for clear spoken output
        var cleanText = System.Text.RegularExpressions.Regex.Replace(text, @"[*_#`\[\]]", " ").Trim();
        if (string.IsNullOrWhiteSpace(cleanText)) cleanText = text;

        _speakingCts?.Cancel();
        _speakingCts?.Dispose();
        _speakingCts = new CancellationTokenSource();
        var ct = _speakingCts.Token;

        try
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                LiveStateTitleText.Text = "SPEAKING...";
                LiveSubtitleText.Text = text;
            });

            if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
            {
                try { await VisualizerWebView.CoreWebView2.ExecuteScriptAsync("window.setVoiceState('SPEAKING');"); } catch { }
            }

            await _ttsService.SpeakAsync(new OpenClaw.Shared.Capabilities.TtsSpeakArgs
            {
                Text = cleanText,
                Interrupt = true
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendLog($"[TTS Playback Note] {ex.Message}");
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    LiveStateTitleText.Text = _isMicActive ? "LISTENING..." : "READY";
                    LiveSubtitleText.Text = _isMicActive ? "I'm listening, Sir..." : "SPARK Voice ready.";
                });

                if (_isWebViewReady && VisualizerWebView?.CoreWebView2 != null)
                {
                    try { await VisualizerWebView.CoreWebView2.ExecuteScriptAsync($"window.setVoiceState('{(_isMicActive ? "LISTENING" : "READY")}');"); } catch { }
                }
            }
        }
    }

    private void OnVoiceSettingsClicked(object sender, RoutedEventArgs e)
    {
        AppendLog("[Navigation] Opening dedicated Voice Mode Settings page...");
        Frame.Navigate(typeof(VoiceModeSettingsPage));
    }

    private void OnCommandInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Enter)
        {
            OnSendCommandClicked(sender, e);
            e.Handled = true;
        }
    }

    public void Activate(object? parameter)
    {
    }

    public void Deactivate()
    {
        _speakingCts?.Cancel();
        _ttsService.StopSpeaking();
        if (_nativeVoiceService != null && _isMicActive)
        {
            _ = _nativeVoiceService.StopVoiceChatAsync();
        }
    }
}
