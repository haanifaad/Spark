using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared.Inference;
using OpenClaw.Shared.Inference.Routing;
using OpenClaw.Shared.Study.Application;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Knowledge;
using OpenClawTray.Presentation;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace OpenClawTray.Pages;

public sealed partial class StudyPage : Page, INavigationAware
{
    private readonly IStudyDivisionService _studyService;
    private readonly ISparkInferenceEngine? _inferenceEngine;

    private CancellationTokenSource? _activeCts;
    private bool _isInitializingControls = true;
    private bool _workspaceInitialized;
    private bool _isSeekingAudio;

    // Notebook & Model State
    private StudyNotebook? _activeNotebook;
    private IReadOnlyList<StudyNotebook> _notebooks = [];
    private IReadOnlyList<SparkModelDescriptor> _availableModels = [];
    private StudyDivisionSettings _settings = new();
    private string? _pendingSelectedFilePath;
    private readonly Dictionary<string, StudyChunkCitation> _citationLookup = new(StringComparer.OrdinalIgnoreCase);

    // Active Material / Flashcard / Quiz / MindMap / Audio / Guided State
    private StudyMaterialDocument? _activeMaterial;
    private StudyFlashcardDeck? _activeFlashcardDeck;
    private List<StudyFlashcard> _shuffledFlashcards = [];
    private int _currentCardIndex;
    private bool _showingCardBack;

    private StudyQuizDeck? _activeQuizDeck;
    private DispatcherTimer? _quizCountdownTimer;
    private int _quizRemainingSeconds;

    private StudyMindMap? _activeMindMap;
    private readonly Dictionary<string, bool> _mindMapExpanded = new(StringComparer.OrdinalIgnoreCase);

    private StudyAudioOverview? _activeAudioOverview;
    private MediaPlayer? _mediaPlayer;
    private DispatcherTimer? _audioProgressTimer;
    private bool _isAudioPlaying;

    private GuidedLearningSession? _activeGuidedSession;

    public StudyPage()
    {
        _isInitializingControls = true;

        var currentApp = Microsoft.UI.Xaml.Application.Current as App;
        _studyService = (currentApp?.Services?.GetService(typeof(IStudyDivisionService)) as IStudyDivisionService)
            ?? new StudyDivisionService();
        _inferenceEngine = currentApp?.Services?.GetService(typeof(ISparkInferenceEngine)) as ISparkInferenceEngine;

        _studyService.MessageReceived += OnMessageReceived;
        _studyService.ProgressUpdated += OnProgressUpdated;
        _studyService.ActiveCourseChanged += OnActiveCourseChanged;
        _studyService.ActiveSessionChanged += OnActiveSessionChanged;

        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceInitialized) return;
        _workspaceInitialized = true;
        await InitializeWorkspaceAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        StopAudioPlayback();
        _quizCountdownTimer?.Stop();
    }

    private async Task InitializeWorkspaceAsync()
    {
        try
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = false;
            _isInitializingControls = true;

            await _studyService.InitializeAsync();
            _settings = await _studyService.GetSettingsAsync();

            await DiscoverModelsAsync();

            _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
            if (_notebooks.Count == 0)
            {
                _activeNotebook = await _studyService.Notebooks.CreateNotebookAsync(
                    title: "Research Notebook",
                    description: "Persistent source-grounded AI research and study workspace.",
                    courseId: null,
                    userId: "default");
                _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
            }
            else
            {
                _activeNotebook = _notebooks[0];
            }

            if (_activeNotebook != null)
            {
                await _studyService.SetActiveNotebookAsync(_activeNotebook.Id);
            }

            ApplySettingsToControls();
            RefreshNotebookSelector();
            await RefreshActiveNotebookAllPanelsAsync();
            ShowStatus("Study Workspace Ready", $"{_notebooks.Count} notebook(s) loaded with live AI model routing.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus("Initialization Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _isInitializingControls = false;
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task DiscoverModelsAsync()
    {
        try
        {
            if (_inferenceEngine != null)
            {
                _availableModels = await _inferenceEngine.DiscoverAvailableModelsAsync();
            }
        }
        catch
        {
            _availableModels = [];
        }

        PopulateModelComboBox(ActiveModelComboBox, _settings.PreferredModelId);
        PopulateModelComboBox(SettingsModelComboBox, _settings.PreferredModelId);

        var localCount = _availableModels.Count(m => m.IsLocal && m.IsAvailable);
        var cloudCount = _availableModels.Count(m => !m.IsLocal && m.IsAvailable);
        FooterProviderStatusText.Text = _availableModels.Count == 0
            ? "Providers: Extractive Fallback (configure Ollama or Gemini API)"
            : $"Providers: {localCount} local • {cloudCount} cloud ready";
    }

    private void PopulateModelComboBox(ComboBox box, string? preferredModelId)
    {
        if (box == null) return;
        box.Items.Clear();

        var autoItem = new ComboBoxItem { Content = "Auto (Best Available)", Tag = "" };
        box.Items.Add(autoItem);
        ComboBoxItem selected = autoItem;

        foreach (var model in _availableModels.Where(m => m.IsAvailable))
        {
            var label = $"{model.DisplayName} ({(model.IsLocal ? "Local" : model.Provider)})";
            var item = new ComboBoxItem { Content = label, Tag = model.ModelId };
            box.Items.Add(item);
            if (!string.IsNullOrWhiteSpace(preferredModelId)
                && string.Equals(model.ModelId, preferredModelId, StringComparison.OrdinalIgnoreCase))
            {
                selected = item;
            }
        }

        box.SelectedItem = selected;
    }

    private string? GetSelectedModelId()
    {
        if (ActiveModelComboBox?.SelectedItem is ComboBoxItem item && item.Tag is string tag && !string.IsNullOrWhiteSpace(tag))
        {
            return tag;
        }
        return _settings.PreferredModelId;
    }

    private void ApplySettingsToControls()
    {
        StrictGroundingCheckBox.IsChecked = _settings.StrictGroundedDefault;
        SettingsStrictGroundingCheckBox.IsChecked = _settings.StrictGroundedDefault;
        SettingsOllamaEmbedModelBox.Text = _settings.OllamaEmbeddingModel;
        SelectComboBoxByTag(SettingsEmbeddingComboBox, _settings.EmbeddingProviderMode);
        SelectComboBoxByTag(SettingsTtsComboBox, _settings.TtsProvider);
        SelectComboBoxByTag(AudioTtsProviderComboBox, _settings.TtsProvider);
        SettingsTokenUsageText.Text = $"Tracked Token Usage: {_settings.TotalInputTokens:N0} input / {_settings.TotalOutputTokens:N0} output tokens";
    }

    private static void SelectComboBoxByTag(ComboBox box, string? tag)
    {
        if (box == null || string.IsNullOrWhiteSpace(tag)) return;
        foreach (var obj in box.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
    }

    private async Task RefreshActiveNotebookAllPanelsAsync()
    {
        await RefreshNotebookSourcesAsync();
        await RefreshNotebookNotesAsync();
        await RefreshChatHistoryAsync();
        await RefreshSavedArtifactsAsync();
        await RefreshSourcesManagerAsync();
        await RefreshMaterialsPanelAsync();
        await RefreshFlashcardsPanelAsync();
        await RefreshQuizzesPanelAsync();
        await RefreshAudioHistoryPanelAsync();
        await RefreshGuidedSessionsPanelAsync();
        await RefreshHomeDashboardAsync();
        await RefreshProgressPanelAsync();
    }

    // ══════════════════════════════════════════════════════════════════
    // Top Header & Notebook Management (Create, Rename, Duplicate, Delete, Export)
    // ══════════════════════════════════════════════════════════════════

    private void RefreshNotebookSelector()
    {
        _isInitializingControls = true;
        NotebookComboBox.ItemsSource = null;
        NotebookComboBox.ItemsSource = _notebooks;

        if (_activeNotebook != null)
        {
            NotebookComboBox.SelectedItem = _notebooks.FirstOrDefault(n => n.Id == _activeNotebook.Id);
            ActiveNotebookTitleText.Text = _activeNotebook.Title;
            ActiveNotebookScopeText.Text = string.IsNullOrWhiteSpace(_activeNotebook.Description)
                ? "Answers cite verified passages in active sources."
                : _activeNotebook.Description;
            FooterActiveNotebookText.Text = $"Active: {_activeNotebook.Title}";
        }
        else
        {
            FooterActiveNotebookText.Text = "Active: None";
        }

        _isInitializingControls = false;
    }

    private async void OnNotebookSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        if (NotebookComboBox.SelectedItem is not StudyNotebook selected) return;
        await SwitchActiveNotebookAsync(selected.Id);
    }

    private async Task SwitchActiveNotebookAsync(string notebookId)
    {
        try
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            await _studyService.SetActiveNotebookAsync(notebookId);
            _activeNotebook = _studyService.ActiveNotebook;
            _activeFlashcardDeck = null;
            _activeQuizDeck = null;
            _activeMindMap = null;
            _activeMaterial = null;
            RefreshNotebookSelector();
            await RefreshActiveNotebookAllPanelsAsync();
        }
        catch (Exception ex)
        {
            ShowStatus("Notebook Load Failed", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnNewNotebookClicked(object sender, RoutedEventArgs e)
    {
        NewNotebookTitleTextBox.Text = string.Empty;
        NewNotebookDescTextBox.Text = string.Empty;
        NewNotebookDialog.XamlRoot = XamlRoot;

        if (await NewNotebookDialog.ShowAsync() != ContentDialogResult.Primary) return;

        var title = string.IsNullOrWhiteSpace(NewNotebookTitleTextBox.Text) ? "Untitled Notebook" : NewNotebookTitleTextBox.Text.Trim();
        var desc = NewNotebookDescTextBox.Text.Trim();

        var created = await _studyService.Notebooks.CreateNotebookAsync(title, desc);
        _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
        _activeNotebook = created;
        await SwitchActiveNotebookAsync(created.Id);
        ShowStatus("Notebook Created", $"Created '{created.Title}'.", InfoBarSeverity.Success);
    }

    private async void OnRenameNotebookClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        RenameNotebookTitleTextBox.Text = _activeNotebook.Title;
        RenameNotebookDescTextBox.Text = _activeNotebook.Description;
        RenameNotebookDialog.XamlRoot = XamlRoot;

        if (await RenameNotebookDialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(RenameNotebookTitleTextBox.Text)) return;

        _activeNotebook = await _studyService.Notebooks.RenameNotebookAsync(
            _activeNotebook.Id,
            RenameNotebookTitleTextBox.Text.Trim(),
            RenameNotebookDescTextBox.Text.Trim());
        _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
        RefreshNotebookSelector();
        await RefreshHomeDashboardAsync();
        ShowStatus("Notebook Renamed", $"Updated title to '{_activeNotebook.Title}'.", InfoBarSeverity.Success);
    }

    private async void OnDuplicateNotebookClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        var copy = await _studyService.Notebooks.DuplicateNotebookAsync(_activeNotebook.Id);
        _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
        await SwitchActiveNotebookAsync(copy.Id);
        ShowStatus("Notebook Duplicated", $"Created copy '{copy.Title}'.", InfoBarSeverity.Success);
    }

    private async void OnExportNotebookClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        try
        {
            var markdown = await _studyService.Notebooks.ExportNotebookMarkdownAsync(_activeNotebook.Id);
            var fileName = SanitizeFileName($"{_activeNotebook.Title}_export") + ".md";
            var savedPath = await SaveExportFileAsync(fileName, ".md", "Markdown Document", markdown);
            if (!string.IsNullOrWhiteSpace(savedPath))
            {
                ShowStatus("Notebook Exported", $"Saved Markdown export to {savedPath}.", InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            ShowStatus("Export Failed", ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void OnDeleteNotebookClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        ConfirmationDialogMessage.Text = $"Delete notebook '{_activeNotebook.Title}' and its studio artifacts?";
        ConfirmationDialog.XamlRoot = XamlRoot;
        if (await ConfirmationDialog.ShowAsync() != ContentDialogResult.Primary) return;

        var id = _activeNotebook.Id;
        await _studyService.Notebooks.DeleteNotebookAsync(id);
        _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
        if (_notebooks.Count == 0)
        {
            var fresh = await _studyService.Notebooks.CreateNotebookAsync("New Study Notebook");
            _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
            await SwitchActiveNotebookAsync(fresh.Id);
        }
        else
        {
            await SwitchActiveNotebookAsync(_notebooks[0].Id);
        }
        ShowStatus("Notebook Deleted", "Notebook removed cleanly.", InfoBarSeverity.Informational);
    }

    private async void OnActiveModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        if (ActiveModelComboBox.SelectedItem is ComboBoxItem item)
        {
            var tag = item.Tag?.ToString();
            _settings.PreferredModelId = string.IsNullOrWhiteSpace(tag) ? null : tag;
            await _studyService.SaveSettingsAsync(_settings);
            SelectComboBoxByTag(SettingsModelComboBox, tag ?? "");
        }
    }

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        await DiscoverModelsAsync();
        await RefreshActiveNotebookAllPanelsAsync();
        ShowStatus("Refreshed", "Reloaded sources, models, notes, and studio artifacts.", InfoBarSeverity.Informational);
    }

    // ══════════════════════════════════════════════════════════════════
    // Section Sub-Navigation
    // ══════════════════════════════════════════════════════════════════

    private void OnStudySectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_isInitializingControls || sender.SelectedItem is not SelectorBarItem selected) return;
        var tag = selected.Tag?.ToString() ?? "workspace";
        SwitchSectionByTag(tag);
    }

    private void SwitchSectionByTag(string tag)
    {
        HomeSectionPanel.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceSectionPanel.Visibility = tag == "workspace" ? Visibility.Visible : Visibility.Collapsed;
        SourcesSectionPanel.Visibility = tag == "sources" ? Visibility.Visible : Visibility.Collapsed;
        MaterialsSectionPanel.Visibility = tag == "materials" ? Visibility.Visible : Visibility.Collapsed;
        FlashcardsSectionPanel.Visibility = tag == "flashcards" ? Visibility.Visible : Visibility.Collapsed;
        QuizzesSectionPanel.Visibility = tag == "quizzes" ? Visibility.Visible : Visibility.Collapsed;
        MindMapsSectionPanel.Visibility = tag == "mindmaps" ? Visibility.Visible : Visibility.Collapsed;
        AudioSectionPanel.Visibility = tag == "audio" ? Visibility.Visible : Visibility.Collapsed;
        GuidedSectionPanel.Visibility = tag == "guided" ? Visibility.Visible : Visibility.Collapsed;
        ProgressSectionPanel.Visibility = tag == "progress" ? Visibility.Visible : Visibility.Collapsed;

        // Keep SelectorBar visually synchronized when triggered via shortcuts or Studio buttons
        var targetItem = StudySectionBar.Items
            .OfType<SelectorBarItem>()
            .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase));
        if (targetItem != null && !ReferenceEquals(StudySectionBar.SelectedItem, targetItem))
        {
            _isInitializingControls = true;
            StudySectionBar.SelectedItem = targetItem;
            _isInitializingControls = false;
        }
    }

    private void OnShortcutWorkspaceClicked(object sender, RoutedEventArgs e) => SwitchSectionByTag("workspace");
    private void OnShortcutFlashcardsClicked(object sender, RoutedEventArgs e) => SwitchSectionByTag("flashcards");
    private void OnShortcutQuizzesClicked(object sender, RoutedEventArgs e) => SwitchSectionByTag("quizzes");
    private void OnShortcutGuidedClicked(object sender, RoutedEventArgs e) => SwitchSectionByTag("guided");

    // ══════════════════════════════════════════════════════════════════
    // Home Dashboard
    // ══════════════════════════════════════════════════════════════════

    private async void OnHomeSearchChanged(object sender, TextChangedEventArgs e)
    {
        await RefreshHomeDashboardAsync(HomeNotebookSearchBox.Text);
    }

    private async Task RefreshHomeDashboardAsync(string? query = null)
    {
        if (HomeNotebooksListPanel == null || HomeRecentActivityPanel == null) return;
        HomeNotebooksListPanel.Children.Clear();
        HomeRecentActivityPanel.Children.Clear();

        var matches = string.IsNullOrWhiteSpace(query)
            ? _notebooks
            : await _studyService.Notebooks.SearchNotebooksAsync(query);

        if (matches.Count == 0)
        {
            HomeNotebooksListPanel.Children.Add(MakeCaptionText("No notebooks match that query."));
        }
        else
        {
            foreach (var nb in matches)
            {
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(10, 8, 10, 8)
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = nb.Title, FontWeight = FontWeights.SemiBold });
                sp.Children.Add(MakeCaptionText($"{nb.SourceDocumentIds.Count} sources ({nb.ActiveSourceIds.Count} active) • Updated {nb.UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}"));
                btn.Content = sp;
                btn.Click += async (_, _) =>
                {
                    await SwitchActiveNotebookAsync(nb.Id);
                    SwitchSectionByTag("workspace");
                };
                HomeNotebooksListPanel.Children.Add(btn);
            }
        }

        var docs = await _studyService.DataStore.ListStudyDocumentsAsync(userId: "default");
        var filteredDocs = string.IsNullOrWhiteSpace(query)
            ? docs.OrderByDescending(d => d.CreatedAtUtc).Take(8).ToList()
            : (await _studyService.Ingestion.SearchSourcesAsync(query)).Take(8).ToList();

        if (filteredDocs.Count == 0)
        {
            HomeRecentActivityPanel.Children.Add(MakeCaptionText("No sources uploaded yet. Add a PDF, URL, YouTube video, or note."));
        }
        else
        {
            foreach (var doc in filteredDocs)
            {
                var card = MakeCardContainer(8);
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = doc.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(MakeCaptionText($"{doc.Format.ToUpperInvariant()} • {doc.Status} • {doc.PageCount} pages"));
                card.Child = sp;
                HomeRecentActivityPanel.Children.Add(card);
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Sources Panel, Add Source & Dedicated Source Library/Preview
    // ══════════════════════════════════════════════════════════════════

    private void OnSourceTypeSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (FileUploadPanel == null) return;
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag?.ToString() ?? "file";
        FileUploadPanel.Visibility = tag == "file" ? Visibility.Visible : Visibility.Collapsed;
        WebUrlPanel.Visibility = tag == "web" ? Visibility.Visible : Visibility.Collapsed;
        YouTubePanel.Visibility = tag == "youtube" ? Visibility.Visible : Visibility.Collapsed;
        PastedTextPanel.Visibility = tag == "text" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnBrowseFileClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new global::Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
            };
            string[] exts = [".pdf", ".docx", ".pptx", ".epub", ".csv", ".txt", ".md", ".html", ".htm", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".mp3", ".wav", ".m4a"];
            foreach (var ext in exts) picker.FileTypeFilter.Add(ext);

            var window = ((App)Microsoft.UI.Xaml.Application.Current!).ActiveHubWindow;
            if (window != null)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
            }

            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                _pendingSelectedFilePath = file.Path;
                SelectedFilePathText.Text = file.Path;
            }
        }
        catch (Exception ex)
        {
            SelectedFilePathText.Text = $"Picker Error: {ex.Message}";
        }
    }

    private async void OnAddSourceClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;

        _pendingSelectedFilePath = null;
        SelectedFilePathText.Text = "No file chosen";
        WebUrlTextBox.Text = string.Empty;
        WebUrlTitleTextBox.Text = string.Empty;
        YouTubeUrlTextBox.Text = string.Empty;
        PastedTextTitleTextBox.Text = string.Empty;
        PastedTextContentTextBox.Text = string.Empty;

        AddSourceDialog.XamlRoot = XamlRoot;
        if (await AddSourceDialog.ShowAsync() != ContentDialogResult.Primary) return;

        var modeTag = (SourceTypeSelectorBar.SelectedItem as SelectorBarItem)?.Tag?.ToString() ?? "file";
        try
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            StudyDocument? ingested = null;

            if (modeTag == "file")
            {
                if (string.IsNullOrWhiteSpace(_pendingSelectedFilePath))
                {
                    ShowStatus("No File Chosen", "Select a file from disk before clicking Ingest Source.", InfoBarSeverity.Warning);
                    return;
                }
                var ext = Path.GetExtension(_pendingSelectedFilePath).ToLowerInvariant();
                ingested = ext is ".mp3" or ".wav" or ".m4a"
                    ? await _studyService.Ingestion.IngestAudioFileAsync(_pendingSelectedFilePath)
                    : await _studyService.Ingestion.IngestFileAsync(_pendingSelectedFilePath);
            }
            else if (modeTag == "web")
            {
                if (string.IsNullOrWhiteSpace(WebUrlTextBox.Text)) return;
                ingested = await _studyService.Ingestion.IngestWebUrlAsync(WebUrlTextBox.Text.Trim(), WebUrlTitleTextBox.Text.Trim());
            }
            else if (modeTag == "youtube")
            {
                if (string.IsNullOrWhiteSpace(YouTubeUrlTextBox.Text)) return;
                ingested = await _studyService.Ingestion.IngestYouTubeUrlAsync(YouTubeUrlTextBox.Text.Trim());
            }
            else if (modeTag == "text")
            {
                if (string.IsNullOrWhiteSpace(PastedTextContentTextBox.Text)) return;
                var title = string.IsNullOrWhiteSpace(PastedTextTitleTextBox.Text) ? "Pasted Study Notes" : PastedTextTitleTextBox.Text.Trim();
                ingested = await _studyService.Ingestion.IngestPastedTextAsync(title, PastedTextContentTextBox.Text);
            }

            if (ingested != null)
            {
                await _studyService.Notebooks.AddSourceAsync(_activeNotebook.Id, ingested.Id);
                _activeNotebook = await _studyService.Notebooks.GetNotebookAsync(_activeNotebook.Id);
                await RefreshNotebookSourcesAsync();
                await RefreshSourcesManagerAsync();
                await RefreshHomeDashboardAsync();

                if (ingested.Status == DocumentProcessingStatus.Failed)
                {
                    ShowStatus("Extraction Failed (Honest Error)", $"{ingested.Title}: {ingested.ErrorMessage}", InfoBarSeverity.Error);
                }
                else
                {
                    ShowStatus("Source Indexed", $"'{ingested.Title}' ready with {ingested.PageCount} page(s)/section(s).", InfoBarSeverity.Success);
                }
            }
        }
        catch (Exception ex)
        {
            ShowStatus("Source Ingestion Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshNotebookSourcesAsync()
    {
        if (_activeNotebook == null || NotebookSourcesPanel == null) return;
        NotebookSourcesPanel.Children.Clear();

        var docs = await _studyService.DataStore.ListStudyDocumentsAsync(userId: "default");
        var sourceDocs = _activeNotebook.SourceDocumentIds
            .Select(id => docs.FirstOrDefault(d => d.Id == id))
            .Where(d => d != null)
            .ToList();

        SourceCountText.Text = $"{sourceDocs.Count} source(s)";
        ActiveSourcesBadge.Text = $"{_activeNotebook.ActiveSourceIds.Count} Active";
        NoSourcesCard.Visibility = sourceDocs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        _isInitializingControls = true;
        SelectAllSourcesCheckBox.IsChecked = sourceDocs.Count > 0 && sourceDocs.All(d => _activeNotebook.ActiveSourceIds.Contains(d!.Id));
        _isInitializingControls = false;

        foreach (var doc in sourceDocs)
        {
            if (doc == null) continue;
            var isActive = _activeNotebook.ActiveSourceIds.Contains(doc.Id);
            var isFailed = doc.Status == DocumentProcessingStatus.Failed;

            var card = MakeCardContainer(8);
            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var check = new CheckBox { IsChecked = isActive, MinWidth = 24, VerticalAlignment = VerticalAlignment.Center };
            check.Click += async (_, _) =>
            {
                if (_activeNotebook == null) return;
                var nextIds = new HashSet<string>(_activeNotebook.ActiveSourceIds);
                if (check.IsChecked == true) nextIds.Add(doc.Id);
                else nextIds.Remove(doc.Id);
                _activeNotebook = await _studyService.Notebooks.SetActiveSourcesAsync(_activeNotebook.Id, nextIds);
                await RefreshNotebookSourcesAsync();
            };
            Grid.SetColumn(check, 0);

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = doc.Title, FontWeight = FontWeights.SemiBold, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
            var statusLabel = isFailed
                ? $"FAILED: {doc.ErrorMessage ?? "Unreadable"}"
                : $"{doc.Format.ToUpperInvariant()} • {doc.PageCount} pg";
            var sub = MakeCaptionText(statusLabel);
            if (isFailed) sub.Foreground = new SolidColorBrush(Colors.IndianRed);
            info.Children.Add(sub);
            Grid.SetColumn(info, 1);

            var removeBtn = new Button { Padding = new Thickness(4), Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 } };
            ToolTipService.SetToolTip(removeBtn, "Remove from notebook");
            removeBtn.Click += async (_, _) =>
            {
                if (_activeNotebook == null) return;
                _activeNotebook = await _studyService.Notebooks.RemoveSourceAsync(_activeNotebook.Id, doc.Id);
                await RefreshNotebookSourcesAsync();
                await RefreshSourcesManagerAsync();
            };
            Grid.SetColumn(removeBtn, 2);

            grid.Children.Add(check);
            grid.Children.Add(info);
            grid.Children.Add(removeBtn);
            card.Child = grid;
            NotebookSourcesPanel.Children.Add(card);
        }
    }

    private async void OnSelectAllSourcesClicked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingControls || _activeNotebook == null) return;
        var selectAll = SelectAllSourcesCheckBox.IsChecked == true;
        var target = selectAll ? _activeNotebook.SourceDocumentIds : Enumerable.Empty<string>();
        _activeNotebook = await _studyService.Notebooks.SetActiveSourcesAsync(_activeNotebook.Id, target);
        await RefreshNotebookSourcesAsync();
    }

    private async void OnSourcesSearchChanged(object sender, TextChangedEventArgs e)
    {
        await RefreshSourcesManagerAsync(SourcesSearchBox.Text);
    }

    private async Task RefreshSourcesManagerAsync(string? query = null)
    {
        if (SourcesManagerListPanel == null) return;
        SourcesManagerListPanel.Children.Clear();

        var docs = string.IsNullOrWhiteSpace(query)
            ? await _studyService.DataStore.ListStudyDocumentsAsync(userId: "default")
            : await _studyService.Ingestion.SearchSourcesAsync(query);

        if (docs.Count == 0)
        {
            SourcesManagerListPanel.Children.Add(MakeCaptionText("No indexed sources found."));
            return;
        }

        foreach (var doc in docs)
        {
            var card = MakeCardContainer(10);
            var sp = new StackPanel { Spacing = 4 };
            sp.Children.Add(new TextBlock { Text = doc.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(MakeCaptionText($"{doc.Format.ToUpperInvariant()} • {doc.Status} • {doc.PageCount} pages • {doc.FileSizeBytes:N0} bytes"));
            if (!string.IsNullOrWhiteSpace(doc.ErrorMessage))
            {
                var err = MakeCaptionText($"Error: {doc.ErrorMessage}");
                err.Foreground = new SolidColorBrush(Colors.IndianRed);
                sp.Children.Add(err);
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var previewBtn = new Button { Content = "Preview", Padding = new Thickness(8, 4, 8, 4) };
            previewBtn.Click += async (_, _) => await LoadSourcePreviewAsync(doc);
            actions.Children.Add(previewBtn);

            if (_activeNotebook != null && !_activeNotebook.SourceDocumentIds.Contains(doc.Id))
            {
                var attachBtn = new Button { Content = "+ Attach", Padding = new Thickness(8, 4, 8, 4) };
                attachBtn.Click += async (_, _) =>
                {
                    if (_activeNotebook == null) return;
                    _activeNotebook = await _studyService.Notebooks.AddSourceAsync(_activeNotebook.Id, doc.Id);
                    await RefreshNotebookSourcesAsync();
                    await RefreshSourcesManagerAsync(SourcesSearchBox.Text);
                };
                actions.Children.Add(attachBtn);
            }

            var reprocessBtn = new Button { Content = "Reprocess", Padding = new Thickness(8, 4, 8, 4) };
            reprocessBtn.Click += async (_, _) =>
            {
                await _studyService.Ingestion.ReprocessDocumentAsync(doc.Id);
                await RefreshNotebookSourcesAsync();
                await RefreshSourcesManagerAsync(SourcesSearchBox.Text);
                ShowStatus("Reprocessed", $"Updated chunks for '{doc.Title}'.", InfoBarSeverity.Success);
            };
            actions.Children.Add(reprocessBtn);

            sp.Children.Add(actions);
            card.Child = sp;
            SourcesManagerListPanel.Children.Add(card);
        }
    }

    private async Task LoadSourcePreviewAsync(StudyDocument doc)
    {
        SourcePreviewTitleText.Text = doc.Title;
        SourcePreviewMetaText.Text = $"Format: {doc.Format} | Status: {doc.Status} | Pages: {doc.PageCount} | SHA256: {doc.Sha256Checksum ?? "n/a"}";
        SourcePreviewContentBox.Text = await _studyService.Ingestion.GetSourcePreviewAsync(doc.Id);
    }

    // ══════════════════════════════════════════════════════════════════
    // Center Panel: Streaming Grounded Chat, Citations & Notes
    // ══════════════════════════════════════════════════════════════════

    private void OnCenterViewSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (ChatViewContainer == null || NotesViewContainer == null) return;
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag?.ToString() ?? "chat";
        ChatViewContainer.Visibility = tag == "chat" ? Visibility.Visible : Visibility.Collapsed;
        NotesViewContainer.Visibility = tag == "notes" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshChatHistoryAsync()
    {
        MessagesPanel.Children.Clear();
        _citationLookup.Clear();
        if (_activeNotebook == null) return;

        var history = await _studyService.Notebooks.ListNotebookMessagesAsync(_activeNotebook.Id);
        if (history.Count == 0)
        {
            EmptyStateCard.Visibility = Visibility.Visible;
            MessagesScrollViewer.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStateCard.Visibility = Visibility.Collapsed;
        MessagesScrollViewer.Visibility = Visibility.Visible;
        foreach (var msg in history)
        {
            RenderNotebookChatMessage(msg.Sender == StudyMessageSender.User, msg.Content, msg.VerifiedCitations, msg.ModelUsed, msg.IsGroundedInSources);
        }
    }

    private async void OnClearChatClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        await _studyService.Notebooks.ClearNotebookMessagesAsync(_activeNotebook.Id);
        await RefreshChatHistoryAsync();
        ShowStatus("Chat Cleared", "Notebook conversation history cleared.", InfoBarSeverity.Informational);
    }

    private async void OnQuickPromptClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string prompt)
        {
            PromptTextBox.Text = prompt;
            await SubmitPromptAsync(prompt);
        }
    }

    private async void OnPromptTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = PromptTextBox.Text ?? string.Empty;
        if (!text.StartsWith('/'))
        {
            AutocompleteBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var commands = _studyService.CommandRegistry.ListCommands();
        var filtered = commands
            .Where(c => ("/" + c.Name).Contains(text.Trim(), StringComparison.OrdinalIgnoreCase))
            .Take(6)
            .ToList();

        AutocompleteSuggestionsPanel.Children.Clear();
        if (filtered.Count == 0)
        {
            AutocompleteBorder.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var cmd in filtered)
        {
            var itemBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Content = $"/{cmd.Name} — {cmd.Description}",
                Padding = new Thickness(8, 4, 8, 4)
            };
            itemBtn.Click += (_, _) =>
            {
                PromptTextBox.Text = $"/{cmd.Name} ";
                AutocompleteBorder.Visibility = Visibility.Collapsed;
                PromptTextBox.Focus(FocusState.Programmatic);
            };
            AutocompleteSuggestionsPanel.Children.Add(itemBtn);
        }

        AutocompleteBorder.Visibility = Visibility.Visible;
    }

    private async void OnPromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            var query = PromptTextBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(query))
            {
                await SubmitPromptAsync(query);
            }
        }
    }

    private async void OnSendClicked(object sender, RoutedEventArgs e)
    {
        var query = PromptTextBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(query))
        {
            await SubmitPromptAsync(query);
        }
    }

    private async Task SubmitPromptAsync(string query)
    {
        if (_activeNotebook == null || string.IsNullOrWhiteSpace(query)) return;

        AutocompleteBorder.Visibility = Visibility.Collapsed;
        PromptTextBox.Text = string.Empty;
        EmptyStateCard.Visibility = Visibility.Collapsed;
        MessagesScrollViewer.Visibility = Visibility.Visible;

        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;

        RenderNotebookChatMessage(isUser: true, query, [], null, isGrounded: false);
        await _studyService.Notebooks.AddNotebookMessageAsync(new StudyNotebookMessage
        {
            Id = "msg-" + Guid.NewGuid().ToString("N")[..10],
            NotebookId = _activeNotebook.Id,
            UserId = "default",
            Sender = StudyMessageSender.User,
            Content = query
        }, ct: ct);

        if (query.StartsWith('/'))
        {
            var pipeResult = await _studyService.ExecutePipelineAsync(query, ct: ct);
            var replyText = string.IsNullOrWhiteSpace(pipeResult.FinalResponse) ? "Command executed." : pipeResult.FinalResponse;
            RenderNotebookChatMessage(isUser: false, replyText, [], "command-pipeline", isGrounded: false);
            await _studyService.Notebooks.AddNotebookMessageAsync(new StudyNotebookMessage
            {
                Id = "msg-" + Guid.NewGuid().ToString("N")[..10],
                NotebookId = _activeNotebook.Id,
                UserId = "default",
                Sender = StudyMessageSender.Tutor,
                Content = replyText,
                ModelUsed = "command-pipeline"
            }, ct: ct);
            return;
        }

        // Create live streaming assistant bubble
        var (liveTextBlock, liveMetaText, liveCitationsPanel, liveCard) = CreateStreamingAssistantBubble();
        LoadingProgressBar.Visibility = Visibility.Visible;

        try
        {
            var mode = ParseTeachingMode();
            var language = ParseLearningLanguage();
            var strict = StrictGroundingCheckBox.IsChecked == true;
            var modelId = GetSelectedModelId();
            var history = await _studyService.Notebooks.ListNotebookMessagesAsync(_activeNotebook.Id, ct: ct);
            var buffer = new StringBuilder();
            GroundedAnswerResult? finalResult = null;

            await foreach (var chunk in _studyService.GroundedAI.StreamNotebookGroundedAnswerAsync(
                query: query,
                notebookId: _activeNotebook.Id,
                activeSourceIds: _activeNotebook.ActiveSourceIds,
                userId: "default",
                mode: mode,
                language: language,
                strictGroundedOnly: strict,
                modelId: modelId,
                conversationHistory: history,
                ct: ct))
            {
                if (!string.IsNullOrEmpty(chunk.TextDelta))
                {
                    buffer.Append(chunk.TextDelta);
                    liveTextBlock.Text = StudyContextBuilder.CleanThinkingContent(buffer.ToString());
                    ScrollChatToBottom();
                }
                if (chunk.IsCompleted && chunk.FinalResult != null)
                {
                    finalResult = chunk.FinalResult;
                }
            }

            if (finalResult != null)
            {
                liveTextBlock.Text = finalResult.Answer;
                liveMetaText.Text = $"SPARK Grounded AI • {finalResult.ModelUsed ?? "extractive"} • {finalResult.VerifiedCitations?.Count ?? 0} citation(s)"
                    + (finalResult.LimitationNotice != null ? $" • Note: {finalResult.LimitationNotice}" : "");
                RenderCitationButtons(liveCitationsPanel, finalResult.VerifiedCitations);
                AttachSaveNoteButton(liveCard, query, finalResult.Answer, finalResult.VerifiedCitations);

                await _studyService.Notebooks.AddNotebookMessageAsync(new StudyNotebookMessage
                {
                    Id = "msg-" + Guid.NewGuid().ToString("N")[..10],
                    NotebookId = _activeNotebook.Id,
                    UserId = "default",
                    Sender = StudyMessageSender.Tutor,
                    Content = finalResult.Answer,
                    VerifiedCitations = finalResult.VerifiedCitations?.ToList() ?? [],
                    IsGroundedInSources = finalResult.IsGroundedInSources,
                    ModelUsed = finalResult.ModelUsed,
                    InputTokens = finalResult.InputTokens,
                    OutputTokens = finalResult.OutputTokens
                }, ct: ct);

                _settings = await _studyService.GetSettingsAsync(ct: ct);
                ApplySettingsToControls();
            }
        }
        catch (OperationCanceledException)
        {
            liveTextBlock.Text += "\n[Cancelled]";
        }
        catch (Exception ex)
        {
            liveTextBlock.Text = $"Error generating response: {ex.Message}";
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
            ScrollChatToBottom();
        }
    }

    private (TextBlock bodyText, TextBlock headerMeta, WrapPanelCompat citationsWrap, StackPanel innerStack) CreateStreamingAssistantBubble()
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        var stack = new StackPanel { Spacing = 6 };
        var meta = new TextBlock
        {
            Text = "SPARK Grounded AI • Generating...",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
            FontWeight = FontWeights.SemiBold
        };
        var body = new TextBlock
        {
            Text = "...",
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        };
        var citations = new WrapPanelCompat();
        stack.Children.Add(meta);
        stack.Children.Add(body);
        stack.Children.Add(citations.Host);
        border.Child = stack;
        MessagesPanel.Children.Add(border);
        ScrollChatToBottom();
        return (body, meta, citations, stack);
    }

    private void RenderNotebookChatMessage(
        bool isUser,
        string content,
        IReadOnlyList<StudyChunkCitation>? citations,
        string? modelUsed,
        bool isGrounded)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            MaxWidth = 760,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = (Brush)Application.Current.Resources[isUser ? "AccentFillColorDefaultBrush" : "CardBackgroundFillColorSecondaryBrush"]
        };
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(new TextBlock
        {
            Text = isUser ? "You" : $"SPARK Grounded AI{(string.IsNullOrWhiteSpace(modelUsed) ? "" : $" • {modelUsed}")}{(isGrounded ? " • Grounded" : "")}",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources[isUser ? "TextOnAccentFillColorPrimaryBrush" : "AccentTextFillColorPrimaryBrush"],
            FontWeight = FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = content,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources[isUser ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });

        if (!isUser && citations is { Count: > 0 })
        {
            var citationsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var cit in citations.Take(6))
            {
                _citationLookup[cit.ChunkId] = cit;
                var chip = new Button
                {
                    Content = $"[{cit.ChunkId}] {cit.DocumentTitle} (p.{cit.PageNumber})",
                    Padding = new Thickness(6, 2, 6, 2),
                    FontSize = 11
                };
                chip.Click += async (_, _) => await ShowCitationProofAsync(cit);
                citationsHost.Children.Add(chip);
            }
            stack.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = citationsHost });
        }

        border.Child = stack;
        MessagesPanel.Children.Add(border);
        ScrollChatToBottom();
    }

    private void RenderCitationButtons(WrapPanelCompat panel, IReadOnlyList<StudyChunkCitation>? citations)
    {
        panel.Clear();
        if (citations == null || citations.Count == 0) return;

        foreach (var cit in citations.Take(8))
        {
            _citationLookup[cit.ChunkId] = cit;
            var chip = new Button
            {
                Content = $"[{cit.ChunkId}] {cit.DocumentTitle} (p.{cit.PageNumber})",
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 11
            };
            chip.Click += async (_, _) => await ShowCitationProofAsync(cit);
            panel.Add(chip);
        }
    }

    private void AttachSaveNoteButton(StackPanel stack, string titleSeed, string content, IReadOnlyList<StudyChunkCitation>? citations)
    {
        if (_activeNotebook == null) return;
        var pinBtn = new Button { Content = "Pin to Notes", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
        pinBtn.Click += async (_, _) =>
        {
            if (_activeNotebook == null) return;
            var shortTitle = titleSeed.Length > 48 ? titleSeed[..48] + "..." : titleSeed;
            await _studyService.Notebooks.CreateNoteAsync(_activeNotebook.Id, $"Pin: {shortTitle}", content, citations?.ToList());
            await RefreshNotebookNotesAsync();
            ShowStatus("Note Pinned", "Saved answer into Notebook Notes.", InfoBarSeverity.Success);
        };
        stack.Children.Add(pinBtn);
    }

    private async Task ShowCitationProofAsync(StudyChunkCitation cit)
    {
        CitationProofDocTitle.Text = $"Source: {cit.DocumentTitle}";
        CitationProofLocation.Text = $"Page {cit.PageNumber} • Section: {cit.SectionTitle ?? "Main"} • Score: {cit.Score:F2}";
        CitationProofSnippet.Text = string.IsNullOrWhiteSpace(cit.Snippet) ? "Verbatim passage unavailable." : cit.Snippet;
        CitationProofDialog.XamlRoot = XamlRoot;
        await CitationProofDialog.ShowAsync();
    }

    private async void OnCreateNoteClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        NoteTitleTextBox.Text = string.Empty;
        NoteContentTextBox.Text = string.Empty;
        NoteEditorDialog.XamlRoot = XamlRoot;
        if (await NoteEditorDialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(NoteContentTextBox.Text)) return;

        var title = string.IsNullOrWhiteSpace(NoteTitleTextBox.Text) ? "Study Note" : NoteTitleTextBox.Text.Trim();
        await _studyService.Notebooks.CreateNoteAsync(_activeNotebook.Id, title, NoteContentTextBox.Text.Trim());
        await RefreshNotebookNotesAsync();
        ShowStatus("Note Saved", $"Saved '{title}'.", InfoBarSeverity.Success);
    }

    private async Task RefreshNotebookNotesAsync()
    {
        if (_activeNotebook == null || NotebookNotesListPanel == null) return;
        NotebookNotesListPanel.Children.Clear();
        var notes = await _studyService.Notebooks.ListNotesAsync(_activeNotebook.Id);
        NotesCountText.Text = $"{notes.Count} note(s) saved";

        if (notes.Count == 0)
        {
            NotebookNotesListPanel.Children.Add(MakeCaptionText("No notes yet. Pin any AI answer or click '+ Note' to create one."));
            return;
        }

        foreach (var note in notes)
        {
            var card = MakeCardContainer(10);
            var sp = new StackPanel { Spacing = 4 };
            sp.Children.Add(new TextBlock { Text = note.Title, FontWeight = FontWeights.SemiBold });
            sp.Children.Add(new TextBlock { Text = note.Content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });

            var delBtn = new Button { Content = "Delete", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
            delBtn.Click += async (_, _) =>
            {
                await _studyService.Notebooks.DeleteNoteAsync(note.Id);
                await RefreshNotebookNotesAsync();
            };
            sp.Children.Add(delBtn);
            card.Child = sp;
            NotebookNotesListPanel.Children.Add(card);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Right Studio Quick Generators & NCERT Prep
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateAudioOverviewClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Audio Overview", async () =>
        {
            var provider = GetComboTag(AudioTtsProviderComboBox) ?? _settings.TtsProvider;
            var episode = await _studyService.AudioOverview.GenerateAudioOverviewWithOptionsAsync(
                _activeNotebook!.Id, AudioFocusPromptBox.Text, GetSelectedModelId(), provider, synthesizeAudio: true);
            await RefreshAudioHistoryPanelAsync();
            await LoadAudioEpisodeAsync(episode);
            SwitchSectionByTag("audio");
        });
    }

    private async void OnGenerateVideoOverviewClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Video Slides", async () =>
        {
            var video = await _studyService.VideoOverview.GenerateVideoOverviewAsync(_activeNotebook!.Id);
            ShowStudioQuickOutput(video.Title, video.Slides.Select(s => $"Slide {s.SlideNumber}: {s.Title}\n• {string.Join("\n• ", s.BulletPoints)}\nVoiceover: {s.NarratorVoiceover}"));
        });
    }

    private async void OnGenerateMindMapClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Mind Map", async () =>
        {
            var map = await _studyService.MindMaps.GenerateMindMapAsync(_activeNotebook!.Id, MindMapFocalTopicBox.Text);
            LoadMindMapIntoView(map);
            SwitchSectionByTag("mindmaps");
        });
    }

    private async void OnGenerateStudyGuideClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Study Guide", async () =>
        {
            var mat = await _studyService.StudyGuides.GenerateStudyMaterialAsync(
                _activeNotebook!.Id, StudyMaterialKind.StudyGuide, null, GetSelectedModelId());
            await RefreshMaterialsPanelAsync();
            LoadMaterialIntoEditor(mat);
            SwitchSectionByTag("materials");
        });
    }

    private async void OnGenerateFlashcardsClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Flashcards", async () =>
        {
            var deck = await _studyService.Flashcards.GenerateFlashcardDeckAsync(_activeNotebook!.Id, 8, FlashcardDifficulty.Medium);
            await RefreshFlashcardsPanelAsync();
            LoadFlashcardDeck(deck);
            SwitchSectionByTag("flashcards");
        });
    }

    private async void OnGenerateQuizClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("Practice Quiz", async () =>
        {
            var quiz = await _studyService.Quizzes.GenerateConfiguredQuizAsync(
                _activeNotebook!.Id, 5, QuizQuestionType.MultipleChoice, FlashcardDifficulty.Medium, null, 0, GetSelectedModelId());
            await RefreshQuizzesPanelAsync();
            LoadQuizIntoStage(quiz);
            SwitchSectionByTag("quizzes");
        });
    }

    private async void OnGenerateFaqClicked(object sender, RoutedEventArgs e)
    {
        await RunStudioOperationAsync("FAQ Document", async () =>
        {
            var faq = await _studyService.StudyGuides.GenerateFaqAsync(_activeNotebook!.Id);
            var lines = faq.Items.Select((item, idx) => $"Q{idx + 1}. {item.Question}\nA: {item.Answer}{(string.IsNullOrWhiteSpace(item.SourceCitation) ? "" : $"\n[{item.SourceCitation}]")}");
            ShowStudioQuickOutput(faq.Title, lines);
        });
    }

    private void ShowStudioQuickOutput(string title, IEnumerable<string> sections)
    {
        StudioActiveOutputPanel.Children.Clear();
        StudioActiveOutputPanel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var sec in sections)
        {
            var card = MakeCardContainer(8);
            card.Child = new TextBlock { Text = sec, TextWrapping = TextWrapping.Wrap, FontSize = 12, IsTextSelectionEnabled = true };
            StudioActiveOutputPanel.Children.Add(card);
        }
        StudioActiveOutputCard.Visibility = Visibility.Visible;
    }

    private async Task RefreshSavedArtifactsAsync()
    {
        if (_activeNotebook == null || SavedArtifactsListPanel == null) return;
        SavedArtifactsListPanel.Children.Clear();
        var artifacts = await _studyService.Notebooks.ListStudioArtifactsAsync(_activeNotebook.Id);
        if (artifacts.Count == 0)
        {
            SavedArtifactsListPanel.Children.Add(MakeCaptionText("No artifacts generated for this notebook yet."));
            return;
        }

        foreach (var art in artifacts.Take(12))
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6)
            };
            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock { Text = art.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            sp.Children.Add(MakeCaptionText($"{art.Kind} • {art.CreatedAtUtc.ToLocalTime():MMM d, HH:mm}"));
            btn.Content = sp;
            btn.Click += (_, _) => OpenSavedArtifact(art);
            SavedArtifactsListPanel.Children.Add(btn);
        }
    }

    private void OpenSavedArtifact(StudioArtifact art)
    {
        try
        {
            switch (art.Kind)
            {
                case StudioArtifactKind.MindMap:
                    var map = JsonSerializer.Deserialize<StudyMindMap>(art.ContentJsonOrMarkdown);
                    if (map != null) { LoadMindMapIntoView(map); SwitchSectionByTag("mindmaps"); }
                    break;
                case StudioArtifactKind.AudioOverview:
                    var audio = JsonSerializer.Deserialize<StudyAudioOverview>(art.ContentJsonOrMarkdown);
                    if (audio != null) { _ = LoadAudioEpisodeAsync(audio); SwitchSectionByTag("audio"); }
                    break;
                case StudioArtifactKind.QuizDeck:
                    var quiz = JsonSerializer.Deserialize<StudyQuizDeck>(art.ContentJsonOrMarkdown);
                    if (quiz != null) { LoadQuizIntoStage(quiz); SwitchSectionByTag("quizzes"); }
                    break;
                case StudioArtifactKind.FlashcardDeck:
                    var deck = JsonSerializer.Deserialize<StudyFlashcardDeck>(art.ContentJsonOrMarkdown);
                    if (deck != null) { LoadFlashcardDeck(deck); SwitchSectionByTag("flashcards"); }
                    break;
                case StudioArtifactKind.ReportDocument:
                case StudioArtifactKind.StudyGuide:
                    if (art.ContentJsonOrMarkdown.TrimStart().StartsWith('{'))
                    {
                        var mat = JsonSerializer.Deserialize<StudyMaterialDocument>(art.ContentJsonOrMarkdown);
                        if (mat != null) { LoadMaterialIntoEditor(mat); SwitchSectionByTag("materials"); return; }
                    }
                    ShowStudioQuickOutput(art.Title, [art.ContentJsonOrMarkdown]);
                    break;
                default:
                    ShowStudioQuickOutput(art.Title, [art.Summary, art.ContentJsonOrMarkdown]);
                    break;
            }
        }
        catch
        {
            ShowStudioQuickOutput(art.Title, [art.ContentJsonOrMarkdown]);
        }
    }

    private void OnNcertSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Selection read directly on button click
    }

    private async void OnGenerateBoardQuestionsClicked(object sender, RoutedEventArgs e)
    {
        var grade = ParseNcertGrade();
        var subject = ParseNcertSubject();
        var qs = await _studyService.LearningSystem.GenerateBoardQuestionsAsync(grade, subject, $"{grade} {subject}", 4);
        BoardQuestionsListPanel.Children.Clear();
        foreach (var q in qs)
        {
            var card = MakeCardContainer(10);
            var sp = new StackPanel { Spacing = 4 };
            sp.Children.Add(new TextBlock { Text = $"[{q.Marks} Marks] {q.QuestionText}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(MakeCaptionText("Marking Scheme: " + q.MarkingSchemeAndSolution));
            card.Child = sp;
            BoardQuestionsListPanel.Children.Add(card);
        }
        BoardQuestionDialog.XamlRoot = XamlRoot;
        await BoardQuestionDialog.ShowAsync();
    }

    private async void OnMalayalamExplainClicked(object sender, RoutedEventArgs e)
    {
        var grade = ParseNcertGrade();
        var subject = ParseNcertSubject();
        var topic = _activeNotebook?.Title ?? $"{grade} {subject}";
        var explanation = await _studyService.LearningSystem.ExplainConceptBilingualAsync(topic, grade);
        ShowStudioQuickOutput($"മലയാളം വിശദീകരണം — {topic}", [explanation]);
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 4: AI Study Materials (12 Generators + Edit + Export)
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateMaterialClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        var kindName = GetComboTag(MaterialKindComboBox) ?? "StudyGuide";
        var kind = Enum.TryParse<StudyMaterialKind>(kindName, out var parsed) ? parsed : StudyMaterialKind.StudyGuide;
        await RunStudioOperationAsync(kind.ToString(), async () =>
        {
            var mat = await _studyService.StudyGuides.GenerateStudyMaterialAsync(
                _activeNotebook.Id, kind, MaterialTopicFocusTextBox.Text, GetSelectedModelId());
            await RefreshMaterialsPanelAsync();
            LoadMaterialIntoEditor(mat);
        });
    }

    private async Task RefreshMaterialsPanelAsync()
    {
        if (_activeNotebook == null || MaterialsSavedListPanel == null) return;
        MaterialsSavedListPanel.Children.Clear();
        var materials = await _studyService.StudyGuides.ListStudyMaterialsAsync(_activeNotebook.Id);
        if (materials.Count == 0)
        {
            MaterialsSavedListPanel.Children.Add(MakeCaptionText("No materials saved yet."));
            return;
        }

        foreach (var mat in materials)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6)
            };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = mat.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            sp.Children.Add(MakeCaptionText($"{mat.MaterialKind} • {(mat.ModelUsed ?? "extractive")}"));
            btn.Content = sp;
            btn.Click += (_, _) => LoadMaterialIntoEditor(mat);
            MaterialsSavedListPanel.Children.Add(btn);
        }
    }

    private void LoadMaterialIntoEditor(StudyMaterialDocument mat)
    {
        _activeMaterial = mat;
        MaterialEditorTitleText.Text = mat.Title;
        MaterialEditorStatusText.Text = $"{mat.MaterialKind} • Model: {mat.ModelUsed ?? "extractive"} • Updated {mat.UpdatedAtUtc.ToLocalTime():g}"
            + (mat.LimitationNotice != null ? $" • {mat.LimitationNotice}" : "");
        MaterialEditorTextBox.Text = mat.MarkdownContent;
    }

    private async void OnSaveEditedMaterialClicked(object sender, RoutedEventArgs e)
    {
        if (_activeMaterial == null) return;
        _activeMaterial = _activeMaterial with
        {
            MarkdownContent = MaterialEditorTextBox.Text,
            UpdatedAtUtc = DateTime.UtcNow
        };
        _activeMaterial = await _studyService.StudyGuides.SaveStudyMaterialAsync(_activeMaterial);
        await RefreshMaterialsPanelAsync();
        ShowStatus("Saved", $"Saved edits to '{_activeMaterial.Title}'.", InfoBarSeverity.Success);
    }

    private async void OnExportMaterialClicked(object sender, RoutedEventArgs e)
    {
        var content = MaterialEditorTextBox.Text;
        if (string.IsNullOrWhiteSpace(content)) return;
        var title = _activeMaterial?.Title ?? "StudyMaterial";
        var path = await SaveExportFileAsync(SanitizeFileName(title) + ".md", ".md", "Markdown Document", content);
        if (!string.IsNullOrWhiteSpace(path))
        {
            ShowStatus("Exported Material", $"Saved to {path}", InfoBarSeverity.Success);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 5: Flashcards (AI + Manual + Shuffle + SM-2 Grading)
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateDedicatedFlashcardsClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        var diffName = GetComboTag(FlashcardDifficultyComboBox) ?? "Medium";
        var diff = Enum.TryParse<FlashcardDifficulty>(diffName, out var d) ? d : FlashcardDifficulty.Medium;

        await RunStudioOperationAsync("Flashcard Deck", async () =>
        {
            var deck = await _studyService.Flashcards.GenerateFlashcardDeckAsync(_activeNotebook.Id, 10, diff);
            await RefreshFlashcardsPanelAsync();
            LoadFlashcardDeck(deck);
        });
    }

    private async void OnOpenManualFlashcardDialogClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        if (_activeFlashcardDeck == null)
        {
            var existingDecks = await _studyService.Flashcards.ListFlashcardDecksAsync(_activeNotebook.Id);
            _activeFlashcardDeck = existingDecks.FirstOrDefault()
                ?? await _studyService.Flashcards.GenerateFlashcardDeckAsync(_activeNotebook.Id, 3, FlashcardDifficulty.Medium);
        }

        ManualCardFrontTextBox.Text = string.Empty;
        ManualCardBackTextBox.Text = string.Empty;
        ManualCardTopicTextBox.Text = string.Empty;
        ManualCardHintTextBox.Text = string.Empty;

        ManualFlashcardDialog.XamlRoot = XamlRoot;
        if (await ManualFlashcardDialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(ManualCardFrontTextBox.Text) || string.IsNullOrWhiteSpace(ManualCardBackTextBox.Text)) return;

        var updated = await _studyService.Flashcards.CreateManualFlashcardAsync(
            _activeFlashcardDeck.Id,
            ManualCardFrontTextBox.Text.Trim(),
            ManualCardBackTextBox.Text.Trim(),
            FlashcardDifficulty.Medium,
            ManualCardTopicTextBox.Text.Trim(),
            ManualCardHintTextBox.Text.Trim());

        await RefreshFlashcardsPanelAsync();
        LoadFlashcardDeck(updated);
        ShowStatus("Flashcard Added", "Manual flashcard saved to deck.", InfoBarSeverity.Success);
    }

    private async Task RefreshFlashcardsPanelAsync()
    {
        if (_activeNotebook == null || FlashcardDecksListPanel == null) return;
        FlashcardDecksListPanel.Children.Clear();
        var decks = await _studyService.Flashcards.ListFlashcardDecksAsync(_activeNotebook.Id);
        if (decks.Count == 0)
        {
            FlashcardDecksListPanel.Children.Add(MakeCaptionText("No decks yet. Generate an AI deck or add a manual card."));
            RenderFlashcardStage();
            return;
        }

        _activeFlashcardDeck ??= decks[0];
        if (_shuffledFlashcards.Count == 0 && _activeFlashcardDeck != null)
        {
            _shuffledFlashcards = _activeFlashcardDeck.Cards.ToList();
        }

        foreach (var deck in decks)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6)
            };
            btn.Content = $"{deck.Title} ({deck.Cards.Count} cards)";
            btn.Click += (_, _) => LoadFlashcardDeck(deck);
            FlashcardDecksListPanel.Children.Add(btn);
        }
        RenderFlashcardStage();
    }

    private void LoadFlashcardDeck(StudyFlashcardDeck deck)
    {
        _activeFlashcardDeck = deck;
        _shuffledFlashcards = deck.Cards.ToList();
        _currentCardIndex = 0;
        _showingCardBack = false;
        RenderFlashcardStage();
    }

    private void RenderFlashcardStage()
    {
        DedicatedFlashcardStagePanel.Children.Clear();
        if (_activeFlashcardDeck == null || _shuffledFlashcards.Count == 0)
        {
            DedicatedFlashcardStagePanel.Children.Add(new TextBlock { Text = "Select or generate a Flashcard Deck to begin spaced repetition.", Style = (Style)Application.Current.Resources["BodyTextBlockStyle"] });
            return;
        }

        if (_currentCardIndex >= _shuffledFlashcards.Count) _currentCardIndex = 0;
        var card = _shuffledFlashcards[_currentCardIndex];

        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        topRow.Children.Add(new TextBlock
        {
            Text = $"{_activeFlashcardDeck.Title} • Card {_currentCardIndex + 1} of {_shuffledFlashcards.Count}",
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            VerticalAlignment = VerticalAlignment.Center
        });
        var shuffleBtn = new Button { Content = "Shuffle" };
        shuffleBtn.Click += (_, _) =>
        {
            _shuffledFlashcards = _shuffledFlashcards.OrderBy(_ => Random.Shared.Next()).ToList();
            _currentCardIndex = 0;
            _showingCardBack = false;
            RenderFlashcardStage();
        };
        topRow.Children.Add(shuffleBtn);
        DedicatedFlashcardStagePanel.Children.Add(topRow);

        var cardBorder = MakeCardContainer(24);
        cardBorder.MinWidth = 540;
        cardBorder.MinHeight = 200;
        var sp = new StackPanel { Spacing = 10 };
        sp.Children.Add(MakeCaptionText(_showingCardBack ? "ANSWER (BACK)" : $"PROMPT (FRONT) • Difficulty: {card.Difficulty}"));
        sp.Children.Add(new TextBlock
        {
            Text = _showingCardBack ? card.Back : card.Front,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });
        if (!string.IsNullOrWhiteSpace(card.SourceDocumentTitle))
        {
            sp.Children.Add(MakeCaptionText($"Source: {card.SourceDocumentTitle} (Page {card.PageNumber}) • SM-2 Interval: {card.IntervalDays} day(s)"));
        }
        cardBorder.Child = sp;
        DedicatedFlashcardStagePanel.Children.Add(cardBorder);

        var navRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var prevBtn = new Button { Content = "Previous", IsEnabled = _currentCardIndex > 0 };
        prevBtn.Click += (_, _) => { _currentCardIndex--; _showingCardBack = false; RenderFlashcardStage(); };
        var flipBtn = new Button { Content = _showingCardBack ? "Show Front" : "Flip / Reveal Answer", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        flipBtn.Click += (_, _) => { _showingCardBack = !_showingCardBack; RenderFlashcardStage(); };
        var nextBtn = new Button { Content = "Next", IsEnabled = _currentCardIndex < _shuffledFlashcards.Count - 1 };
        nextBtn.Click += (_, _) => { _currentCardIndex++; _showingCardBack = false; RenderFlashcardStage(); };
        navRow.Children.Add(prevBtn);
        navRow.Children.Add(flipBtn);
        navRow.Children.Add(nextBtn);
        DedicatedFlashcardStagePanel.Children.Add(navRow);

        if (_showingCardBack)
        {
            var ratingRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            void AddRateButton(string label, int quality)
            {
                var b = new Button { Content = label };
                b.Click += async (_, _) =>
                {
                    await _studyService.Flashcards.RecordCardReviewAsync(_activeFlashcardDeck.Id, card.Id, quality);
                    if (_currentCardIndex < _shuffledFlashcards.Count - 1) _currentCardIndex++;
                    _showingCardBack = false;
                    RenderFlashcardStage();
                };
                ratingRow.Children.Add(b);
            }
            AddRateButton("Again (1)", 1);
            AddRateButton("Hard (3)", 3);
            AddRateButton("Good (4)", 4);
            AddRateButton("Easy (5)", 5);
            DedicatedFlashcardStagePanel.Children.Add(ratingRow);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 6: Quizzes (MCQ, TF, FillInTheBlank, ShortAnswer, Timer, Retry Missed)
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateConfiguredQuizClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        var qTypeName = GetComboTag(QuizTypeComboBox) ?? "MultipleChoice";
        var qType = Enum.TryParse<QuizQuestionType>(qTypeName, out var qt) ? qt : QuizQuestionType.MultipleChoice;
        var diffName = GetComboTag(QuizDifficultyComboBox) ?? "Medium";
        var diff = Enum.TryParse<FlashcardDifficulty>(diffName, out var df) ? df : FlashcardDifficulty.Medium;
        var timeLimit = QuizTimedCheckBox.IsChecked == true ? 300 : 0;

        await RunStudioOperationAsync("Quiz", async () =>
        {
            var quiz = await _studyService.Quizzes.GenerateConfiguredQuizAsync(
                _activeNotebook.Id, 5, qType, diff, QuizTopicTextBox.Text, timeLimit, GetSelectedModelId());
            await RefreshQuizzesPanelAsync();
            LoadQuizIntoStage(quiz);
        });
    }

    private async Task RefreshQuizzesPanelAsync()
    {
        if (_activeNotebook == null || QuizHistoryListPanel == null) return;
        QuizHistoryListPanel.Children.Clear();
        var artifacts = await _studyService.Notebooks.ListStudioArtifactsAsync(_activeNotebook.Id, StudioArtifactKind.QuizDeck);
        foreach (var art in artifacts.Take(8))
        {
            var btn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5), Content = art.Title };
            btn.Click += (_, _) => OpenSavedArtifact(art);
            QuizHistoryListPanel.Children.Add(btn);
        }
    }

    private void LoadQuizIntoStage(StudyQuizDeck quiz)
    {
        _activeQuizDeck = quiz;

        _quizCountdownTimer?.Stop();
        if (quiz.TimeLimitSeconds > 0 && !quiz.IsCompleted)
        {
            _quizRemainingSeconds = quiz.TimeLimitSeconds;
            _quizCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _quizCountdownTimer.Tick += (_, _) =>
            {
                if (_quizRemainingSeconds > 0)
                {
                    _quizRemainingSeconds--;
                    QuizTimerText.Text = $"Time Remaining: {TimeSpan.FromSeconds(_quizRemainingSeconds):mm\\:ss}";
                }
                else
                {
                    _quizCountdownTimer.Stop();
                    QuizTimerText.Text = "Time Expired!";
                }
            };
            _quizCountdownTimer.Start();
            QuizTimerText.Text = $"Time Remaining: {TimeSpan.FromSeconds(_quizRemainingSeconds):mm\\:ss}";
        }
        else
        {
            QuizTimerText.Text = "Untimed Session";
        }

        RenderQuizStage();
    }

    private void RenderQuizStage()
    {
        DedicatedQuizStagePanel.Children.Clear();
        if (_activeQuizDeck == null || _activeQuizDeck.Questions.Count == 0)
        {
            DedicatedQuizStagePanel.Children.Add(new TextBlock { Text = "Configure and generate a quiz to test mastery against your sources." });
            return;
        }

        DedicatedQuizStagePanel.Children.Add(new TextBlock
        {
            Text = $"{_activeQuizDeck.Title} • Score: {_activeQuizDeck.TotalScore}/{_activeQuizDeck.MaxScore}",
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
        });

        if (_activeQuizDeck.WeakTopics.Count > 0 || _activeQuizDeck.IsCompleted)
        {
            var summaryText = _activeQuizDeck.PerformanceSummary;
            if (_activeQuizDeck.WeakTopics.Count > 0)
            {
                summaryText += $"\nWeak Topics: {string.Join(", ", _activeQuizDeck.WeakTopics)}";
            }
            var summaryCard = MakeCardContainer(10);
            summaryCard.Child = new TextBlock { Text = summaryText, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
            DedicatedQuizStagePanel.Children.Add(summaryCard);
        }

        var actionBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var retakeWrongBtn = new Button { Content = "Retry Incorrect Only" };
        retakeWrongBtn.Click += async (_, _) =>
        {
            try
            {
                var subset = await _studyService.Quizzes.RetakeIncorrectQuestionsAsync(_activeQuizDeck.Id);
                LoadQuizIntoStage(subset);
            }
            catch (Exception ex)
            {
                ShowStatus("Retry Incorrect", ex.Message, InfoBarSeverity.Informational);
            }
        };
        var resetBtn = new Button { Content = "Reset All" };
        resetBtn.Click += async (_, _) =>
        {
            var reset = await _studyService.Quizzes.ResetQuizAsync(_activeQuizDeck.Id);
            LoadQuizIntoStage(reset);
        };
        actionBar.Children.Add(retakeWrongBtn);
        actionBar.Children.Add(resetBtn);
        DedicatedQuizStagePanel.Children.Add(actionBar);

        for (int i = 0; i < _activeQuizDeck.Questions.Count; i++)
        {
            var q = _activeQuizDeck.Questions[i];
            var qCard = MakeCardContainer(12);
            var qStack = new StackPanel { Spacing = 8 };
            qStack.Children.Add(new TextBlock { Text = $"Q{i + 1}. [{q.QuestionType}] {q.QuestionText}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

            if (q.QuestionType == QuizQuestionType.MultipleChoice || q.QuestionType == QuizQuestionType.TrueFalse)
            {
                for (int optIdx = 0; optIdx < q.Options.Count; optIdx++)
                {
                    int captured = optIdx;
                    var isSelected = q.UserSelectedOptionIndex == optIdx;
                    var optBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Content = $"{(isSelected ? "● " : "○ ")}{q.Options[optIdx]}"
                    };
                    optBtn.Click += async (_, _) =>
                    {
                        _activeQuizDeck = await _studyService.Quizzes.SubmitAnswerAsync(_activeQuizDeck.Id, q.Id, captured);
                        RenderQuizStage();
                    };
                    qStack.Children.Add(optBtn);
                }
            }
            else
            {
                var answerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var answerBox = new TextBox { PlaceholderText = "Type your answer...", Width = 420, Text = q.UserTextAnswer ?? "" };
                var submitAnsBtn = new Button { Content = "Check Answer", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
                submitAnsBtn.Click += async (_, _) =>
                {
                    _activeQuizDeck = await _studyService.Quizzes.SubmitTextAnswerAsync(_activeQuizDeck.Id, q.Id, answerBox.Text);
                    RenderQuizStage();
                };
                answerRow.Children.Add(answerBox);
                answerRow.Children.Add(submitAnsBtn);
                qStack.Children.Add(answerRow);
            }

            if (q.IsCorrect.HasValue)
            {
                var verdict = new TextBlock
                {
                    Text = (q.IsCorrect.Value ? "✓ Correct! " : "✕ Needs review. ") + q.Explanation + (q.DocumentTitle != null ? $" [{q.DocumentTitle} p.{q.PageNumber}]" : ""),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(q.IsCorrect.Value ? Colors.SeaGreen : Colors.IndianRed)
                };
                qStack.Children.Add(verdict);
            }

            qCard.Child = qStack;
            DedicatedQuizStagePanel.Children.Add(qCard);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 7: Interactive Mind Maps
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateDedicatedMindMapClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        await RunStudioOperationAsync("Mind Map", async () =>
        {
            var map = await _studyService.MindMaps.GenerateMindMapAsync(_activeNotebook.Id, MindMapFocalTopicBox.Text);
            LoadMindMapIntoView(map);
        });
    }

    private void LoadMindMapIntoView(StudyMindMap map)
    {
        _activeMindMap = map;
        _mindMapExpanded.Clear();
        foreach (var n in map.Nodes) _mindMapExpanded[n.Id] = true;
        MindMapMermaidCodeBox.Text = map.MermaidCode;
        MindMapNodeExplainTitle.Text = map.Title;
        MindMapNodeExplanationBox.Text = $"Root Concept: {map.RootConcept}\nNodes: {map.Nodes.Count} • Model: {map.ModelUsed ?? "extractive"}";
        RenderMindMapTree();
    }

    private void RenderMindMapTree()
    {
        MindMapNodesTreePanel.Children.Clear();
        if (_activeMindMap == null) return;

        var roots = _activeMindMap.Nodes.Where(n => string.IsNullOrWhiteSpace(n.ParentId) || n.Level == 0).ToList();
        foreach (var root in roots)
        {
            RenderMindMapNodeRecursive(root, 0);
        }
    }

    private void RenderMindMapNodeRecursive(MindMapNode node, int depth)
    {
        if (_activeMindMap == null) return;
        var children = _activeMindMap.Nodes.Where(n => n.ParentId == node.Id).ToList();
        var expanded = _mindMapExpanded.GetValueOrDefault(node.Id, true);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(depth * 18, 2, 0, 2) };
        if (children.Count > 0)
        {
            var toggle = new Button { Content = expanded ? "▾" : "▸", Padding = new Thickness(6, 2, 6, 2) };
            toggle.Click += (_, _) =>
            {
                _mindMapExpanded[node.Id] = !expanded;
                RenderMindMapTree();
            };
            row.Children.Add(toggle);
        }

        var nodeBtn = new Button
        {
            Content = $"{node.Label}{(string.IsNullOrWhiteSpace(node.DocumentTitle) ? "" : $" [p.{node.PageNumber}]")}",
            Padding = new Thickness(8, 4, 8, 4)
        };
        nodeBtn.Click += async (_, _) =>
        {
            MindMapNodeExplainTitle.Text = node.Label;
            MindMapNodeExplanationBox.Text = "Loading grounded AI explanation...";
            var details = await _studyService.MindMaps.ExplainMindMapNodeAsync(_activeMindMap.Id, node.Id, GetSelectedModelId());
            MindMapNodeExplanationBox.Text = details;
        };
        row.Children.Add(nodeBtn);
        MindMapNodesTreePanel.Children.Add(row);

        if (expanded)
        {
            foreach (var child in children)
            {
                RenderMindMapNodeRecursive(child, depth + 1);
            }
        }
    }

    private async void OnExportMindMapClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(MindMapMermaidCodeBox.Text)) return;
        var title = _activeMindMap?.Title ?? "MindMap";
        var path = await SaveExportFileAsync(SanitizeFileName(title) + ".mmd", ".mmd", "Mermaid Diagram", MindMapMermaidCodeBox.Text);
        if (!string.IsNullOrWhiteSpace(path))
        {
            ShowStatus("Mind Map Exported", $"Saved Mermaid file to {path}", InfoBarSeverity.Success);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 8: Audio Studio (Real WAV Synthesis + WinUI MediaPlayer)
    // ══════════════════════════════════════════════════════════════════

    private async void OnGenerateAudioEpisodeClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        await RunStudioOperationAsync("Audio Overview Episode", async () =>
        {
            var provider = GetComboTag(AudioTtsProviderComboBox) ?? _settings.TtsProvider;
            var episode = await _studyService.AudioOverview.GenerateAudioOverviewWithOptionsAsync(
                _activeNotebook.Id, AudioFocusPromptBox.Text, GetSelectedModelId(), provider, synthesizeAudio: true);
            await RefreshAudioHistoryPanelAsync();
            await LoadAudioEpisodeAsync(episode);
        });
    }

    private async Task RefreshAudioHistoryPanelAsync()
    {
        if (_activeNotebook == null || AudioHistoryListPanel == null) return;
        AudioHistoryListPanel.Children.Clear();
        var artifacts = await _studyService.Notebooks.ListStudioArtifactsAsync(_activeNotebook.Id, StudioArtifactKind.AudioOverview);
        if (artifacts.Count == 0)
        {
            AudioHistoryListPanel.Children.Add(MakeCaptionText("No audio episodes recorded yet."));
            return;
        }
        foreach (var art in artifacts.Take(10))
        {
            var btn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5), Content = art.Title };
            btn.Click += (_, _) => OpenSavedArtifact(art);
            AudioHistoryListPanel.Children.Add(btn);
        }
    }

    private Task LoadAudioEpisodeAsync(StudyAudioOverview episode)
    {
        StopAudioPlayback();
        _activeAudioOverview = episode;

        AudioPlayerTitleText.Text = episode.Title;
        var hasAudioFile = episode.IsAudioSynthesized && !string.IsNullOrWhiteSpace(episode.AudioFilePath) && File.Exists(episode.AudioFilePath);
        AudioPlayerMetaText.Text = $"Duration: ~{episode.TotalDurationSeconds:F0}s • Script Model: {episode.ModelUsed ?? "extractive"} • TTS: {episode.TtsProviderUsed ?? "none"}"
            + (hasAudioFile ? $" • WAV Ready: {Path.GetFileName(episode.AudioFilePath)}" : $" • {(episode.LimitationNotice ?? "Audio WAV unavailable")}");

        AudioTranscriptTurnsPanel.Children.Clear();
        foreach (var turn in episode.DialogueTurns)
        {
            var card = MakeCardContainer(8);
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = $"{turn.Speaker} (~{turn.EstimatedDurationSeconds:F0}s)", FontWeight = FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = turn.SpeechText, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            card.Child = sp;
            AudioTranscriptTurnsPanel.Children.Add(card);
        }

        AudioPlayPauseButton.IsEnabled = hasAudioFile;
        AudioSeekSlider.IsEnabled = hasAudioFile;
        AudioExportButton.IsEnabled = hasAudioFile;
        AudioTimeText.Text = $"00:00 / {TimeSpan.FromSeconds(episode.TotalDurationSeconds):mm\\:ss}";

        if (hasAudioFile && episode.AudioFilePath != null)
        {
            _mediaPlayer = new MediaPlayer
            {
                Source = MediaSource.CreateFromUri(new Uri(episode.AudioFilePath))
            };
            _mediaPlayer.MediaEnded += (_, _) =>
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    _isAudioPlaying = false;
                    AudioPlayPauseIcon.Glyph = "\uE768";
                    AudioPlayPauseText.Text = "Play";
                    AudioSeekSlider.Value = 0;
                });
            };
            _audioProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _audioProgressTimer.Tick += (_, _) => UpdateAudioPlaybackProgress();
        }

        return Task.CompletedTask;
    }

    private void OnAudioPlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_mediaPlayer == null) return;
        if (_isAudioPlaying)
        {
            _mediaPlayer.Pause();
            _audioProgressTimer?.Stop();
            _isAudioPlaying = false;
            AudioPlayPauseIcon.Glyph = "\uE768";
            AudioPlayPauseText.Text = "Play";
        }
        else
        {
            ApplyAudioSpeed();
            _mediaPlayer.Play();
            _audioProgressTimer?.Start();
            _isAudioPlaying = true;
            AudioPlayPauseIcon.Glyph = "\uE769";
            AudioPlayPauseText.Text = "Pause";
        }
    }

    private void OnAudioSeekChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isSeekingAudio || _mediaPlayer == null) return;
        var duration = _mediaPlayer.PlaybackSession.NaturalDuration;
        if (duration.TotalSeconds > 0)
        {
            _mediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds((e.NewValue / 100.0) * duration.TotalSeconds);
        }
    }

    private void OnAudioSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        ApplyAudioSpeed();
    }

    private void ApplyAudioSpeed()
    {
        if (_mediaPlayer == null) return;
        var tag = GetComboTag(AudioSpeedComboBox);
        if (double.TryParse(tag, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var rate))
        {
            _mediaPlayer.PlaybackSession.PlaybackRate = rate;
        }
    }

    private void UpdateAudioPlaybackProgress()
    {
        if (_mediaPlayer == null) return;
        var pos = _mediaPlayer.PlaybackSession.Position;
        var dur = _mediaPlayer.PlaybackSession.NaturalDuration;
        if (dur.TotalSeconds > 0)
        {
            _isSeekingAudio = true;
            AudioSeekSlider.Value = Math.Clamp((pos.TotalSeconds / dur.TotalSeconds) * 100.0, 0, 100);
            _isSeekingAudio = false;
            AudioTimeText.Text = $"{pos:mm\\:ss} / {dur:mm\\:ss}";
        }
    }

    private void StopAudioPlayback()
    {
        _audioProgressTimer?.Stop();
        _isAudioPlaying = false;
        if (_mediaPlayer != null)
        {
            try { _mediaPlayer.Pause(); _mediaPlayer.Dispose(); } catch { }
            _mediaPlayer = null;
        }
        if (AudioPlayPauseIcon != null) AudioPlayPauseIcon.Glyph = "\uE768";
        if (AudioPlayPauseText != null) AudioPlayPauseText.Text = "Play";
    }

    private async void OnAudioExportClicked(object sender, RoutedEventArgs e)
    {
        if (_activeAudioOverview?.AudioFilePath == null || !File.Exists(_activeAudioOverview.AudioFilePath)) return;
        var bytes = await File.ReadAllBytesAsync(_activeAudioOverview.AudioFilePath);
        var path = await SaveExportBytesAsync(SanitizeFileName(_activeAudioOverview.Title) + ".wav", ".wav", "WAV Audio", bytes);
        if (!string.IsNullOrWhiteSpace(path))
        {
            ShowStatus("Audio Exported", $"Saved WAV audio to {path}", InfoBarSeverity.Success);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 9: Guided Learning Coach
    // ══════════════════════════════════════════════════════════════════

    private async void OnStartGuidedSessionClicked(object sender, RoutedEventArgs e)
    {
        var topic = string.IsNullOrWhiteSpace(GuidedTopicTextBox.Text)
            ? (_activeNotebook?.Title ?? "Core Concepts")
            : GuidedTopicTextBox.Text.Trim();

        await RunStudioOperationAsync("Guided Learning", async () =>
        {
            var session = await _studyService.GuidedLearning.StartSessionAsync(
                _activeNotebook?.Id, topic, ParseEducationLevel(), ParseLearningLanguage(), GetSelectedModelId());
            await RefreshGuidedSessionsPanelAsync();
            LoadGuidedSession(session);
        });
    }

    private async void OnSubmitGuidedResponseClicked(object sender, RoutedEventArgs e)
    {
        if (_activeGuidedSession == null || string.IsNullOrWhiteSpace(GuidedResponseTextBox.Text)) return;
        var reply = GuidedResponseTextBox.Text.Trim();
        GuidedResponseTextBox.Text = string.Empty;

        await RunStudioOperationAsync("Coach Evaluation", async () =>
        {
            var updated = await _studyService.GuidedLearning.SubmitLearnerResponseAsync(_activeGuidedSession.Id, reply, GetSelectedModelId());
            await RefreshGuidedSessionsPanelAsync();
            LoadGuidedSession(updated);
        });
    }

    private async Task RefreshGuidedSessionsPanelAsync()
    {
        if (GuidedSessionsListPanel == null) return;
        GuidedSessionsListPanel.Children.Clear();
        var sessions = await _studyService.GuidedLearning.ListSessionsAsync();
        foreach (var sess in sessions.Take(10))
        {
            var btn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5, 8, 5), Content = $"{sess.Topic} ({sess.UnderstandingScore}%)" };
            btn.Click += (_, _) => LoadGuidedSession(sess);
            GuidedSessionsListPanel.Children.Add(btn);
        }
    }

    private void LoadGuidedSession(GuidedLearningSession session)
    {
        _activeGuidedSession = session;
        GuidedUnderstandingProgressBar.Value = session.UnderstandingScore;
        GuidedStageText.Text = $"Stage: {session.CurrentStage} • Mastery: {session.UnderstandingScore}%";
        GuidedSubmitButton.IsEnabled = session.CurrentStage != GuidedLearningStage.MasteryComplete;

        GuidedConversationPanel.Children.Clear();
        foreach (var turn in session.Turns)
        {
            var card = MakeCardContainer(10);
            var sp = new StackPanel { Spacing = 4 };
            sp.Children.Add(new TextBlock { Text = $"{turn.Role} ({turn.Stage})", FontWeight = FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = turn.Content, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            if (!string.IsNullOrWhiteSpace(turn.ComprehensionQuestion))
            {
                sp.Children.Add(new TextBlock { Text = $"Check Question: {turn.ComprehensionQuestion}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            }
            card.Child = sp;
            GuidedConversationPanel.Children.Add(card);
        }
    }

    // ══════════════════════════════════════════════════════════════════
    // Section 10: Progress & Settings
    // ══════════════════════════════════════════════════════════════════

    private async Task RefreshProgressPanelAsync()
    {
        if (ProgressSummaryPanel == null) return;
        ProgressSummaryPanel.Children.Clear();

        var totalSources = (await _studyService.DataStore.ListStudyDocumentsAsync()).Count;
        var guided = await _studyService.GuidedLearning.ListSessionsAsync();
        var decks = _activeNotebook != null ? await _studyService.Flashcards.ListFlashcardDecksAsync(_activeNotebook.Id) : [];

        void AddStat(string title, string val)
        {
            var card = MakeCardContainer(10);
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(MakeCaptionText(title));
            sp.Children.Add(new TextBlock { Text = val, FontWeight = FontWeights.SemiBold, FontSize = 15 });
            card.Child = sp;
            ProgressSummaryPanel.Children.Add(card);
        }

        AddStat("Notebooks", $"{_notebooks.Count} saved notebook(s)");
        AddStat("Total Sources Indexed", $"{totalSources} document(s)");
        AddStat("Active Notebook Flashcards", $"{decks.Sum(d => d.Cards.Count)} card(s) across {decks.Count} deck(s)");
        AddStat("Guided Learning Sessions", $"{guided.Count} session(s) • Avg Mastery: {(guided.Count > 0 ? guided.Average(g => g.UnderstandingScore) : 0):F0}%");
        AddStat("Token Consumption", $"{_settings.TotalInputTokens:N0} input / {_settings.TotalOutputTokens:N0} output");
    }

    private async void OnRefreshAvailableModelsClicked(object sender, RoutedEventArgs e)
    {
        await DiscoverModelsAsync();
        ShowStatus("Models Refreshed", $"Discovered {_availableModels.Count(m => m.IsAvailable)} available model(s).", InfoBarSeverity.Success);
    }

    private async void OnSaveStudySettingsClicked(object sender, RoutedEventArgs e)
    {
        _settings.PreferredModelId = GetComboTag(SettingsModelComboBox);
        _settings.EmbeddingProviderMode = GetComboTag(SettingsEmbeddingComboBox) ?? "Auto";
        _settings.OllamaEmbeddingModel = string.IsNullOrWhiteSpace(SettingsOllamaEmbedModelBox.Text) ? "nomic-embed-text" : SettingsOllamaEmbedModelBox.Text.Trim();
        _settings.TtsProvider = GetComboTag(SettingsTtsComboBox) ?? "windows";
        _settings.StrictGroundedDefault = SettingsStrictGroundingCheckBox.IsChecked == true;
        await _studyService.SaveSettingsAsync(_settings);
        ApplySettingsToControls();
        PopulateModelComboBox(ActiveModelComboBox, _settings.PreferredModelId);
        ShowStatus("Settings Saved", "Study AI provider & grounding preferences saved cleanly.", InfoBarSeverity.Success);
    }

    // ══════════════════════════════════════════════════════════════════
    // Level / TeachingMode / Language & Dialog Explorers
    // ══════════════════════════════════════════════════════════════════

    private async void OnLevelSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        await _studyService.UpdateActiveSessionPreferencesAsync(null, null, ParseEducationLevel(), null);
    }

    private async void OnTeachingModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        await _studyService.UpdateActiveSessionPreferencesAsync(ParseTeachingMode(), null, null, null);
    }

    private async void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        await _studyService.UpdateActiveSessionPreferencesAsync(null, ParseLearningLanguage(), null, null);
    }

    private async void OnSkillsExplorerClicked(object sender, RoutedEventArgs e)
    {
        SkillsListDisplayPanel.Children.Clear();
        foreach (var s in await _studyService.SkillRegistry.ListSkillsAsync(includeDisabled: true))
        {
            var card = MakeCardContainer(8);
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(MakeCaptionText(s.Description));
            card.Child = sp;
            SkillsListDisplayPanel.Children.Add(card);
        }
        SkillsExplorerDialog.XamlRoot = XamlRoot;
        await SkillsExplorerDialog.ShowAsync();
    }

    private async void OnToolsExplorerClicked(object sender, RoutedEventArgs e)
    {
        ToolsListDisplayPanel.Children.Clear();
        foreach (var t in _studyService.ToolRegistry.ListTools())
        {
            var card = MakeCardContainer(8);
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = t.Name, FontWeight = FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(MakeCaptionText(t.Description));
            card.Child = sp;
            ToolsListDisplayPanel.Children.Add(card);
        }
        ToolsExplorerDialog.XamlRoot = XamlRoot;
        await ToolsExplorerDialog.ShowAsync();
    }

    private async void OnExecutionHistoryClicked(object sender, RoutedEventArgs e)
    {
        HistoryListDisplayPanel.Children.Clear();
        foreach (var h in (await _studyService.DataStore.ListCommandExecutionsAsync(userId: "default")).Take(20))
        {
            var card = MakeCardContainer(6);
            card.Child = new TextBlock { Text = $"{h.CommandName} — {(h.Success ? "Success" : "Failed")} ({h.DurationMs}ms)", FontSize = 11 };
            HistoryListDisplayPanel.Children.Add(card);
        }
        ExecutionHistoryDialog.XamlRoot = XamlRoot;
        await ExecutionHistoryDialog.ShowAsync();
    }

    private void OnMessageReceived(object? sender, StudySessionMessage message)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (ActiveTopicIndicator != null)
            {
                ActiveTopicIndicator.Text = $"Last Tutor Turn • {message.TimestampUtc.ToLocalTime():HH:mm}";
            }
        });
    }

    private void OnProgressUpdated(object? sender, StudyProgress progress)
    {
        DispatcherQueue?.TryEnqueue(() => { _ = RefreshProgressPanelAsync(); });
    }

    private void OnActiveCourseChanged(object? sender, StudyCourse? course) { }
    private void OnActiveSessionChanged(object? sender, StudySession? session) { }

    public void Activate(object? parameter) { }
    public void Deactivate() => StopAudioPlayback();

    // ══════════════════════════════════════════════════════════════════
    // Shared Helpers
    // ══════════════════════════════════════════════════════════════════

    private async Task RunStudioOperationAsync(string operationName, Func<Task> action)
    {
        if (_activeNotebook == null)
        {
            ShowStatus("No Active Notebook", "Create or select a notebook first.", InfoBarSeverity.Warning);
            return;
        }
        try
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            await action();
            await RefreshSavedArtifactsAsync();
            ShowStatus($"{operationName} Ready", $"Generated from '{_activeNotebook.Title}'.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowStatus($"{operationName} Error", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task<string?> SaveExportFileAsync(string defaultFileName, string ext, string fileTypeLabel, string textContent)
        => await SaveExportBytesAsync(defaultFileName, ext, fileTypeLabel, Encoding.UTF8.GetBytes(textContent));

    private async Task<string?> SaveExportBytesAsync(string defaultFileName, string ext, string fileTypeLabel, byte[] bytes)
    {
        try
        {
            var picker = new global::Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(defaultFileName)
            };
            picker.FileTypeChoices.Add(fileTypeLabel, new List<string> { ext });

            var window = ((App)Microsoft.UI.Xaml.Application.Current!).ActiveHubWindow;
            if (window != null)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                var picked = await picker.PickSaveFileAsync();
                if (picked != null)
                {
                    await File.WriteAllBytesAsync(picked.Path, bytes);
                    return picked.Path;
                }
                return null;
            }
        }
        catch
        {
            // Fallback below
        }

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SparkStudyExports");
        Directory.CreateDirectory(dir);
        var fallbackPath = Path.Combine(dir, defaultFileName);
        await File.WriteAllBytesAsync(fallbackPath, bytes);
        return fallbackPath;
    }

    private EducationLevel ParseEducationLevel()
    {
        var label = (LevelComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "University";
        return label switch
        {
            "Class 9-12" => EducationLevel.School,
            "College" => EducationLevel.College,
            "Research" => EducationLevel.Research,
            _ => EducationLevel.University
        };
    }

    private TeachingMode ParseTeachingMode()
    {
        var label = (TeachingModeComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Standard";
        return Enum.TryParse<TeachingMode>(label, true, out var mode) ? mode : TeachingMode.Standard;
    }

    private LearningLanguage ParseLearningLanguage()
    {
        var label = (LanguageComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "English";
        return label.Contains("Malayalam", StringComparison.OrdinalIgnoreCase) ? LearningLanguage.Malayalam : LearningLanguage.English;
    }

    private NcertGradeLevel ParseNcertGrade()
    {
        var text = (NcertGradeComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Class 10";
        return text switch
        {
            "Class 9" => NcertGradeLevel.Class9,
            "Class 11" => NcertGradeLevel.Class11,
            "Class 12" => NcertGradeLevel.Class12,
            _ => NcertGradeLevel.Class10
        };
    }

    private NcertSubject ParseNcertSubject()
    {
        var text = (NcertSubjectComboBox?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Physics";
        return text switch
        {
            "Chemistry" => NcertSubject.Chemistry,
            "Mathematics" => NcertSubject.Mathematics,
            "Biology" => NcertSubject.Biology,
            "Computer Science" => NcertSubject.ComputerScience,
            _ => NcertSubject.Physics
        };
    }

    private static string? GetComboTag(ComboBox box)
        => (box?.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    private void ScrollChatToBottom()
        => MessagesScrollViewer.ChangeView(null, MessagesScrollViewer.ScrollableHeight + 300, null);

    private void ShowStatus(string title, string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }

    private static string SanitizeFileName(string name)
        => Regex.Replace(name, @"[^a-zA-Z0-9_\-]+", "_").Trim('_');

    private static Border MakeCardContainer(double padding) => new()
    {
        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(padding)
    };

    private static TextBlock MakeCaptionText(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        TextWrapping = TextWrapping.Wrap
    };

    private sealed class WrapPanelCompat
    {
        public StackPanel Host { get; } = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
        public void Clear() => Host.Children.Clear();
        public void Add(UIElement child) => Host.Children.Add(child);
    }
}
