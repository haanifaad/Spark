using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using OpenClaw.Shared.Creative;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Inference;
using OpenClawTray.Presentation;
using Path = System.IO.Path;

namespace OpenClawTray.Pages;

public sealed partial class CreativePage : Page, INavigationAware
{
    private static App CurrentApp => (App)Application.Current!;
    private readonly ObservableCollection<CreativeAppDescriptor> _applications = new();
    private readonly ICreativeToolchainManager _toolchain;
    private readonly ISparkDatabaseService? _database;
    private readonly List<Polyline> _sketchStrokes = new();
    private Polyline? _activeStroke;
    private CreativeAppDescriptor _activeApp;
    private string? _activeSketchId;

    public CreativePage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;

        _toolchain = CurrentApp.Services?.GetService(typeof(ICreativeToolchainManager)) as ICreativeToolchainManager
            ?? new CreativeToolchainManager();
        _database = CurrentApp.Services?.GetService(typeof(ISparkDatabaseService)) as ISparkDatabaseService;
        if (CurrentApp.Services?.GetService(typeof(ISparkInferenceEngine)) is ISparkInferenceEngine engine)
            CreativeAgent.Instance.AttachInferenceEngine(engine);

        _activeApp = CreativeAppRegistry.GetApplication("photospark");

        LoadApplications();
        PopulateSkillSelector();
        _ = PopulateModelSelectorAsync();
        RefreshLayersPanel();
        UpdateMemoryFooter();
        _ = RefreshProbeStatusAsync();
    }

    private void UpdateMemoryFooter()
    {
        if (MemoryUsageText == null) return;
        try
        {
            var mb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
            MemoryUsageText.Text = $"Process RAM: {mb} MB";
        }
        catch { }
    }

    private async Task PopulateModelSelectorAsync()
    {
        if (ModelSelectorCombo == null) return;
        if (CurrentApp.Services?.GetService(typeof(ISparkInferenceEngine)) is not ISparkInferenceEngine engine)
            return;

        try
        {
            var discovered = await engine.DiscoverAvailableModelsAsync();
            if (discovered.Count == 0) return;

            ModelSelectorCombo.Items.Clear();
            ModelSelectorCombo.Items.Add(new ComboBoxItem { Content = "Auto (Smart Creative Router)", Tag = "Auto" });
            foreach (var m in discovered)
            {
                ModelSelectorCombo.Items.Add(new ComboBoxItem
                {
                    Content = m.IsLocal ? $"{m.DisplayName} (Local)" : m.DisplayName,
                    Tag = m.ModelId
                });
            }
            ModelSelectorCombo.SelectedIndex = 0;
        }
        catch
        {
            // Keep default XAML items on probe failure
        }
    }

    private void LoadApplications(string? filter = null)
    {
        _applications.Clear();
        var apps = string.IsNullOrWhiteSpace(filter)
            ? CreativeAppRegistry.AllApplications
            : CreativeAppRegistry.SearchApplications(filter);

        foreach (var app in apps)
        {
            _applications.Add(app);
        }

        ApplicationsListView.ItemsSource = _applications;
        if (_applications.Count > 0)
        {
            ApplicationsListView.SelectedItem = _applications.FirstOrDefault(a => a.ApplicationId == _activeApp.ApplicationId) ?? _applications[0];
        }
    }

    private void PopulateSkillSelector()
    {
        var skills = CreativeSkillRegistry.Instance.SearchSkills().Take(50).ToList();
        foreach (var s in skills)
        {
            SkillSelectorCombo.Items.Add(new ComboBoxItem
            {
                Content = $"[{s.Application}] {s.Name}",
                Tag = s.Id
            });
        }
    }

    private void OnApplicationSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ApplicationsListView.SelectedItem is CreativeAppDescriptor app)
        {
            _activeApp = app;
            UpdateActiveAppView();
            _ = RefreshProbeStatusAsync();
        }
    }

    private void UpdateActiveAppView()
    {
        ActiveAppBadge.Text = $"Active: {_activeApp.DisplayName}";
        ActiveAppTitle.Text = $"{_activeApp.DisplayName} Workspace";
        ActiveAppAttribution.Text = $"Upstream: {_activeApp.UpstreamName} • License: {_activeApp.License}";
        ActiveAppStatusText.Text = _activeApp.ActiveProcessId is int pid && pid > 0
            ? $"Active (PID: {pid})"
            : "Integrated Canvas";

        var proj = CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId);
        ActiveDocumentName.Text = proj != null ? Path.GetFileName(proj.FilePath) : $"Untitled{_activeApp.DefaultExtension}";

        CanvasArtTitle.Text = $"{_activeApp.DisplayName.ToUpperInvariant()} CANVAS";
        CanvasArtSubtitle.Text = $"{_activeApp.PrimaryCapability} • {_activeApp.MascotMotif}";
        RefreshLayersPanel();

        try
        {
            if (!string.IsNullOrWhiteSpace(_activeApp.IconAssetPath))
            {
                var uri = new Uri(_activeApp.IconAssetPath);
                ActiveAppIcon.Source = new BitmapImage(uri);
                CanvasMascotPreview.Source = new BitmapImage(uri);
            }
        }
        catch
        {
            var fallback = new Uri("ms-appx:///Assets/Setup/SparkMascot.png");
            ActiveAppIcon.Source = new BitmapImage(fallback);
            CanvasMascotPreview.Source = new BitmapImage(fallback);
        }
    }

    private async Task RefreshProbeStatusAsync()
    {
        try
        {
            var probe = await _toolchain.ProbeAppAsync(_activeApp.ApplicationId);
            DispatcherQueue.TryEnqueue(() =>
            {
                ToolchainStatusBadge.Text = probe.Availability switch
                {
                    CreativeAppAvailability.FullStudioReady => $"Full Studio Ready ({probe.CrateName})",
                    CreativeAppAvailability.CliReady => $"CLI Ready ({probe.CrateName})",
                    CreativeAppAvailability.CorruptHash => $"Corrupt Checksum ({probe.CrateName})",
                    _ => $"Not Installed ({probe.CrateName})"
                };
                if (_activeApp.ActiveProcessId is not > 0)
                {
                    ActiveAppStatusText.Text = probe.Availability.ToString();
                }
            });
        }
        catch { }
    }

    private async void OnStageModuleClicked(object sender, RoutedEventArgs e)
    {
        var stage = await _toolchain.StageModuleAsync(_activeApp.ApplicationId, includeDesktopAndWeb: true);
        StatusInfoBar.Severity = stage.Success ? InfoBarSeverity.Success : InfoBarSeverity.Informational;
        StatusInfoBar.Title = stage.Success ? $"{_activeApp.DisplayName} Staged" : $"Stage {_activeApp.DisplayName} Toolchain";
        StatusInfoBar.Message = stage.Message;
        StatusInfoBar.IsOpen = true;
        await RefreshProbeStatusAsync();
    }

    private void OnCanvasPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(InteractiveSketchCanvas).Position;
        _activeStroke = new Polyline
        {
            Stroke = new SolidColorBrush(ColorHelper.FromArgb(255, 0, 212, 255)),
            StrokeThickness = 2.5,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        _activeStroke.Points.Add(pt);
        InteractiveSketchCanvas.Children.Add(_activeStroke);
        _sketchStrokes.Add(_activeStroke);
        InteractiveSketchCanvas.CapturePointer(e.Pointer);
        CanvasStatusIndicator.Text = $"Canvas: Interactive Sketch ({_sketchStrokes.Count} strokes)";
    }

    private void OnCanvasPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_activeStroke == null) return;
        var pt = e.GetCurrentPoint(InteractiveSketchCanvas).Position;
        _activeStroke.Points.Add(pt);
    }

    private void OnCanvasPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_activeStroke == null) return;
        InteractiveSketchCanvas.ReleasePointerCaptures();
        _activeStroke = null;
    }

    private void OnAddShapeLayerClicked(object sender, RoutedEventArgs e)
    {
        if (CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId) == null)
            CreativeProjectManager.Instance.CreateNewProject(_activeApp.ApplicationId, $"New_{_activeApp.DisplayName}_Project");

        int num = DynamicLayersPanel.Children.Count + 1;
        var node = new CreativeSceneNode(
            Id: $"layer-{num}",
            Kind: "vector-shape",
            Name: $"Vector Layer {num}",
            Visible: true,
            Opacity: 1.0,
            Metadata: new Dictionary<string, string> { ["app"] = _activeApp.ApplicationId },
            Children: Array.Empty<CreativeSceneNode>());
        CreativeProjectManager.Instance.AddOrUpdateLayer(_activeApp.ApplicationId, node);

        var rect = new Rectangle
        {
            Width = 140,
            Height = 80,
            RadiusX = 8,
            RadiusY = 8,
            Stroke = new SolidColorBrush(ColorHelper.FromArgb(255, 0, 212, 255)),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(ColorHelper.FromArgb(40, 0, 212, 255))
        };
        Canvas.SetLeft(rect, 40 + (num * 24) % 400);
        Canvas.SetTop(rect, 40 + (num * 18) % 240);
        InteractiveSketchCanvas.Children.Add(rect);

        RefreshLayersPanel();
    }

    private void OnClearCanvasClicked(object sender, RoutedEventArgs e)
    {
        InteractiveSketchCanvas.Children.Clear();
        _sketchStrokes.Clear();
        CanvasStatusIndicator.Text = "Canvas: Interactive Sketch (0 strokes)";
    }

    private void RefreshLayersPanel()
    {
        if (DynamicLayersPanel == null) return;
        DynamicLayersPanel.Children.Clear();

        var proj = CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId);
        var layers = proj != null
            ? CreativeProjectManager.ReadDocumentLayers(proj.FilePath)
            : Array.Empty<CreativeSceneNode>();

        if (layers.Count == 0)
        {
            DynamicLayersPanel.Children.Add(new TextBlock
            {
                Text = "No document layers yet. Click New (+) or '+ Shape Layer' to author.",
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            return;
        }

        foreach (var layer in layers)
        {
            var row = new Border
            {
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 6, 8, 6)
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(new FontIcon { Glyph = "\uE7B7", FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = $"{layer.Name} ({layer.Kind})", FontSize = 12 });
            row.Child = sp;
            DynamicLayersPanel.Children.Add(row);
        }
    }

    private void OnAppSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        LoadApplications(AppSearchBox.Text);
    }

    private async void OnManualEditingClicked(object sender, RoutedEventArgs e)
    {
        var result = await CreativeLifecycleManager.Instance.LaunchApplicationAsync(_activeApp.ApplicationId, isManualEditing: true);
        if (result.Success)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = $"{_activeApp.DisplayName} Native Window Running";
            StatusInfoBar.Message = result.Message;
            StatusInfoBar.IsOpen = true;

            ActiveAppTitle.Text = $"{_activeApp.DisplayName} Native Workspace";
            ActiveAppStatusText.Text = result.ProcessId is int pid && pid > 0 ? $"Active (PID: {pid})" : "Active (Running)";
            CanvasStatusIndicator.Text = $"Running native process: {result.ExecutablePath}";

            var pidDetail = result.ProcessId is int pidVal && pidVal > 0 ? $" (PID: {pidVal})" : string.Empty;
            AddAgentMessageBubble($"Launched native application **{_activeApp.DisplayName}**{pidDetail}. {result.Message}", "System", false);
        }
        else
        {
            StatusInfoBar.Severity = InfoBarSeverity.Warning;
            StatusInfoBar.Title = $"{_activeApp.DisplayName} Binary Not Installed";
            StatusInfoBar.Message = result.Message;
            StatusInfoBar.IsOpen = true;

            AddAgentMessageBubble($"Toolchain notice for **{_activeApp.DisplayName}**: {result.Message}", "System", false);
        }
    }

    public void Activate(object? parameter)
    {
        if (parameter is string appId && !string.IsNullOrWhiteSpace(appId))
        {
            var app = CreativeAppRegistry.GetApplication(appId);
            if (app != null)
            {
                _activeApp = app;
                UpdateActiveAppView();
                _ = RefreshProbeStatusAsync();
            }
        }
    }

    public void Deactivate()
    {
        _activeStroke = null;
    }

    private void OnNewProjectClicked(object sender, RoutedEventArgs e)
    {
        var proj = CreativeProjectManager.Instance.CreateNewProject(_activeApp.ApplicationId, $"New_{_activeApp.DisplayName}_Project");
        ActiveDocumentName.Text = Path.GetFileName(proj.FilePath);
        _activeSketchId = proj.ProjectId;
        RefreshLayersPanel();
        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = "New Project Created";
        StatusInfoBar.Message = $"Initialized new {_activeApp.DisplayName} project at: {proj.FilePath}";
        StatusInfoBar.IsOpen = true;
    }

    private async void OnSaveProjectClicked(object sender, RoutedEventArgs e)
    {
        var proj = CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId)
            ?? CreativeProjectManager.Instance.CreateNewProject(_activeApp.ApplicationId, Path.GetFileNameWithoutExtension(ActiveDocumentName.Text));
        ActiveDocumentName.Text = Path.GetFileName(proj.FilePath);
        _activeSketchId ??= proj.ProjectId;

        if (_database != null)
        {
            var vectorData = JsonSerializer.Serialize(new
            {
                application = _activeApp.ApplicationId,
                strokes = _sketchStrokes.Select(s => s.Points.Select(p => new { x = p.X, y = p.Y }).ToArray()).ToArray()
            });
            await CreativeProjectManager.Instance.SaveCanvasSketchAsync(_database, _activeSketchId, proj.Name, vectorData);
        }

        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.Title = "Project & Canvas Saved";
        StatusInfoBar.Message = $"Saved {Path.GetFileName(proj.FilePath)} and persisted canvas sketch ({_sketchStrokes.Count} strokes) to spark_state.db.";
        StatusInfoBar.IsOpen = true;
    }

    private void OnInspectDocumentClicked(object sender, RoutedEventArgs e)
    {
        var proj = CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId);
        var jsonReq = new CreativeJsonRequest
        {
            Application = _activeApp.ApplicationId,
            Operation = "document.inspect",
            Arguments = proj != null ? new() { ["filePath"] = proj.FilePath } : new()
        };
        var res = CreativeJsonRpc.Execute(jsonReq);
        RefreshLayersPanel();

        var layerCount = res.Result.GetValueOrDefault("layers") is System.Collections.ICollection col ? col.Count : 0;
        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.Title = "Document Inspection";
        StatusInfoBar.Message = $"Active File: {res.Result.GetValueOrDefault("activeProject")} | Layers: {layerCount} | Ext: {res.Result.GetValueOrDefault("extension")}";
        StatusInfoBar.IsOpen = true;
    }

    private async void OnAssetExchangeClicked(object sender, RoutedEventArgs e)
    {
        var proj = CreativeProjectManager.Instance.GetActiveProject(_activeApp.ApplicationId)
            ?? CreativeProjectManager.Instance.CreateNewProject(_activeApp.ApplicationId, Path.GetFileNameWithoutExtension(ActiveDocumentName.Text));
        var targetApp = _activeApp.ApplicationId == "vectorspark" ? "photospark" : "vectorspark";
        var res = await CreativeProjectManager.Instance.ExchangeAssetAsync(_activeApp.ApplicationId, targetApp, proj.FilePath);

        StatusInfoBar.Severity = res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusInfoBar.Title = "Asset Exchange";
        StatusInfoBar.Message = res.Message;
        StatusInfoBar.IsOpen = true;
    }

    private void OnModelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelSelectorCombo.SelectedItem is ComboBoxItem item)
        {
            var modelTag = item.Tag?.ToString();
            var label = item.Content?.ToString() ?? "Auto";
            CreativeAgent.Instance.CurrentModel = !string.IsNullOrWhiteSpace(modelTag) ? modelTag : label;
            if (ModelBadge != null)
                ModelBadge.Text = $"Model: {label}";
        }
    }

    private void OnSkillSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SkillSelectorCombo?.SelectedItem is ComboBoxItem item && item.Tag is string skillId && !string.IsNullOrWhiteSpace(skillId))
        {
            var skill = CreativeSkillRegistry.Instance.SearchSkills(skillId).FirstOrDefault();
            if (skill != null && AgentPromptBox != null && string.IsNullOrWhiteSpace(AgentPromptBox.Text))
            {
                AgentPromptBox.PlaceholderText = $"[{skill.Name}] Describe what to generate or modify...";
            }
        }
    }

    private void OnSlashCommandClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string cmd)
        {
            AgentPromptBox.Text = cmd + " ";
            AgentPromptBox.Focus(FocusState.Programmatic);
            AgentPromptBox.Select(AgentPromptBox.Text.Length, 0);
        }
    }

    private void OnAgentPromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            OnAgentSendClicked(this, new RoutedEventArgs());
        }
    }

    private async void OnAgentSendClicked(object sender, RoutedEventArgs e)
    {
        var prompt = AgentPromptBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(prompt)) return;

        AgentPromptBox.Text = string.Empty;
        AddUserMessageBubble(prompt);

        if (prompt.StartsWith("/"))
        {
            HandleSlashCommand(prompt);
            return;
        }

        try
        {
            AgentProgressBar.Visibility = Visibility.Visible;
            AgentSendButton.IsEnabled = false;

            var result = await CreativeAgent.Instance.ExecutePromptAsync(prompt, _activeApp.ApplicationId);
            AddAgentMessageBubble(result.ResponseText, result.SelectedModel, result.RequiresApproval, result.TaskId);
        }
        catch (Exception ex)
        {
            AddAgentMessageBubble($"Error: {ex.Message}", "System", false);
        }
        finally
        {
            AgentProgressBar.Visibility = Visibility.Collapsed;
            AgentSendButton.IsEnabled = true;
            ScrollToBottom();
        }
    }

    private void HandleSlashCommand(string cmd)
    {
        var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var command = parts[0].ToLowerInvariant();

        switch (command)
        {
            case "/apps":
                var appList = string.Join("\n", CreativeAppRegistry.AllApplications.Select(a => $"• **{a.DisplayName}** (`{a.ApplicationId}`): {a.PrimaryCapability}"));
                AddAgentMessageBubble($"### All 16 Creative Applications Registered in SPARK:\n{appList}", "System", false);
                break;

            case "/skills":
                var query = parts.Length > 1 ? parts[1] : null;
                var skills = CreativeSkillRegistry.Instance.SearchSkills(query).Take(15).ToList();
                var skillList = string.Join("\n", skills.Select(s => $"• `{s.SkillId}` ({s.Application}): {s.Name}"));
                AddAgentMessageBubble($"### Creative Skills ({CreativeSkillRegistry.Instance.TotalSkillsCount} Total Available):\n{skillList}\n\n*Use `/skills <search>` to filter.*", "System", false);
                break;

            case "/inspect":
                OnInspectDocumentClicked(this, new RoutedEventArgs());
                AddAgentMessageBubble($"Inspected active document for **{_activeApp.DisplayName}**.", "System", false);
                break;

            case "/manual":
                OnManualEditingClicked(this, new RoutedEventArgs());
                break;

            case "/export":
                OnAssetExchangeClicked(this, new RoutedEventArgs());
                AddAgentMessageBubble($"Initiated cross-application asset exchange from **{_activeApp.DisplayName}**.", "System", false);
                break;

            case "/help":
                AddAgentMessageBubble("### SPARK Creative Commands:\n" +
                                      "- `/apps` : List all 16 creative applications and statuses\n" +
                                      "- `/skills [query]` : Search the 240 professional skills\n" +
                                      "- `/inspect` : Inspect current project state & layers\n" +
                                      "- `/manual` : Launch the native application in a separate window\n" +
                                      "- `/export` : Run cross-application asset handoff\n" +
                                      "- Or type any creative instruction to let Creative Agent plan and execute it!", "System", false);
                break;

            default:
                AddAgentMessageBubble($"Unknown command '{command}'. Type `/help` for available commands.", "System", false);
                break;
        }

        ScrollToBottom();
    }

    private void AddUserMessageBubble(string text)
    {
        var border = new Border
        {
            Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
            MaxWidth = 320
        };
        border.Child = new TextBlock
        {
            Text = text,
            Foreground = (Brush)Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"],
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        AgentChatHistoryPanel.Children.Add(border);
    }

    private void AddAgentMessageBubble(string text, string model, bool requiresApproval, string? taskId = null)
    {
        var container = new Border
        {
            Background = (Brush)Application.Current.Resources["LayerFillColorDefaultBrush"],
            CornerRadius = new CornerRadius(6),
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            HorizontalAlignment = HorizontalAlignment.Left,
            MaxWidth = 340
        };

        var sp = new StackPanel { Spacing = 6 };
        sp.Children.Add(new TextBlock
        {
            Text = $"Creative Agent • {model}",
            FontSize = 10,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });
        sp.Children.Add(new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap });

        if (requiresApproval && !string.IsNullOrWhiteSpace(taskId))
        {
            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            var approveBtn = new Button { Content = "Approve Operation", Style = (Style)Application.Current.Resources["AccentButtonStyle"], FontSize = 11 };
            approveBtn.Click += async (s, e) =>
            {
                approveBtn.IsEnabled = false;
                try
                {
                    var approvedRes = await CreativeAgent.Instance.ApprovePendingTaskAsync(taskId);
                    AddAgentMessageBubble(approvedRes.ResponseText, approvedRes.SelectedModel, false);
                    StatusInfoBar.Severity = InfoBarSeverity.Success;
                    StatusInfoBar.Title = "Operation Approved & Executed";
                    StatusInfoBar.Message = $"Task {taskId} completed.";
                    StatusInfoBar.IsOpen = true;
                }
                catch (Exception ex)
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Error;
                    StatusInfoBar.Title = "Approval Execution Failed";
                    StatusInfoBar.Message = ex.Message;
                    StatusInfoBar.IsOpen = true;
                }
            };
            var rejectBtn = new Button { Content = "Cancel", FontSize = 11 };
            rejectBtn.Click += (s, e) => { btnPanel.Visibility = Visibility.Collapsed; };
            btnPanel.Children.Add(approveBtn);
            btnPanel.Children.Add(rejectBtn);
            sp.Children.Add(btnPanel);
        }

        container.Child = sp;
        AgentChatHistoryPanel.Children.Add(container);
    }

    private void ScrollToBottom()
    {
        AgentChatScrollViewer.ChangeView(null, AgentChatScrollViewer.ScrollableHeight, null);
    }
}
