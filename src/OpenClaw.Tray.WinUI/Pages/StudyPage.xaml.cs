using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpenClaw.Shared.Study.Application;
using OpenClaw.Shared.Study.Contracts;
using OpenClaw.Shared.Study.Domain;
using OpenClaw.Shared.Study.Knowledge;
using OpenClawTray.Presentation;

namespace OpenClawTray.Pages;

public sealed partial class StudyPage : Page, INavigationAware
{
    private readonly IStudyDivisionService _studyService;
    private CancellationTokenSource? _activeCts;
    private bool _isInitializingControls = true;
    private bool _workspaceInitialized;

    // NotebookLM State
    private StudyNotebook? _activeNotebook;
    private IReadOnlyList<StudyNotebook> _notebooks = [];
    private string? _pendingSelectedFilePath;
    private readonly Dictionary<string, StudyChunkCitation> _citationLookup = new(StringComparer.OrdinalIgnoreCase);

    // Studio Active State
    private StudyFlashcardDeck? _activeFlashcardDeck;
    private int _currentCardIndex;
    private bool _showingCardBack;
    private StudyQuizDeck? _activeQuizDeck;
    private int _currentQuizIndex;

    public StudyPage()
    {
        _isInitializingControls = true;

        var currentApp = Microsoft.UI.Xaml.Application.Current as App;
        _studyService = (currentApp?.Services?.GetService(typeof(IStudyDivisionService)) as IStudyDivisionService)
            ?? new StudyDivisionService();

        _studyService.MessageReceived += OnMessageReceived;
        _studyService.ProgressUpdated += OnProgressUpdated;
        _studyService.ActiveCourseChanged += OnActiveCourseChanged;
        _studyService.ActiveSessionChanged += OnActiveSessionChanged;

        InitializeComponent();
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;

        Loaded += OnPageLoaded;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_workspaceInitialized) return;
        _workspaceInitialized = true;
        await InitializeWorkspaceAsync();
    }

    private async Task InitializeWorkspaceAsync()
    {
        try
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            StatusInfoBar.IsOpen = false;
            _isInitializingControls = true;

            await _studyService.InitializeAsync();

            // 1. Load or Initialize Persistent Notebooks
            _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
            if (_notebooks.Count == 0)
            {
                var defaultNb = await _studyService.Notebooks.CreateNotebookAsync(
                    title: "Quantum & AI Research",
                    description: "Interactive grounded research workspace inspired by NotebookLM.",
                    courseId: null,
                    userId: "default");

                _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
                _activeNotebook = defaultNb;
            }
            else
            {
                _activeNotebook = _notebooks[0];
            }

            await _studyService.SetActiveNotebookAsync(_activeNotebook.Id);
            RefreshNotebookSelector();
            await RefreshNotebookSourcesAsync();
            await RefreshNotebookNotesAsync();
            await RefreshSavedArtifactsAsync();

            ActiveTopicIndicator.Text = $"Active Notebook: {_activeNotebook.Title}";
            FooterActiveNotebookText.Text = $"Active: {_activeNotebook.Title}";
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Study Division Initialization Error";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            _isInitializingControls = false;
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // Notebook Lifecycle & Management
    // ══════════════════════════════════════════════════════════════════════

    private void RefreshNotebookSelector()
    {
        NotebookComboBox.ItemsSource = _notebooks;
        if (_activeNotebook != null)
        {
            NotebookComboBox.SelectedItem = _notebooks.FirstOrDefault(n => n.Id == _activeNotebook.Id) ?? _notebooks.FirstOrDefault();
            ActiveNotebookTitleText.Text = _activeNotebook.Title;
            ActiveNotebookScopeText.Text = string.IsNullOrWhiteSpace(_activeNotebook.Description)
                ? "Grounded research workspace. Answers are verified against active sources."
                : _activeNotebook.Description;
        }
    }

    private async void OnNotebookSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingControls) return;
        if (NotebookComboBox.SelectedItem is StudyNotebook selectedNb && selectedNb.Id != _activeNotebook?.Id)
        {
            _activeNotebook = selectedNb;
            await _studyService.SetActiveNotebookAsync(selectedNb.Id);
            ActiveNotebookTitleText.Text = selectedNb.Title;
            ActiveNotebookScopeText.Text = string.IsNullOrWhiteSpace(selectedNb.Description)
                ? "Grounded research workspace."
                : selectedNb.Description;

            FooterActiveNotebookText.Text = $"Active: {selectedNb.Title}";
            ActiveTopicIndicator.Text = $"Active Notebook: {selectedNb.Title}";

            await RefreshNotebookSourcesAsync();
            await RefreshNotebookNotesAsync();
            await RefreshSavedArtifactsAsync();
        }
    }

    private async void OnNewNotebookClicked(object sender, RoutedEventArgs e)
    {
        NewNotebookTitleTextBox.Text = string.Empty;
        NewNotebookDescTextBox.Text = string.Empty;
        NewNotebookDialog.XamlRoot = this.XamlRoot;

        var result = await NewNotebookDialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var title = NewNotebookTitleTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                title = "Untitled Research Notebook";
            }
            var desc = NewNotebookDescTextBox.Text?.Trim();

            var newNb = await _studyService.Notebooks.CreateNotebookAsync(title, desc, null, "default");
            _notebooks = await _studyService.Notebooks.ListNotebooksAsync();
            _activeNotebook = newNb;
            await _studyService.SetActiveNotebookAsync(newNb.Id);

            RefreshNotebookSelector();
            await RefreshNotebookSourcesAsync();
            await RefreshNotebookNotesAsync();
            await RefreshSavedArtifactsAsync();

            StatusInfoBar.Severity = InfoBarSeverity.Success;
            StatusInfoBar.Title = "Notebook Created";
            StatusInfoBar.Message = $"Created and opened workspace '{newNb.Title}'.";
            StatusInfoBar.IsOpen = true;
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // Source Ingestion & Grounding Scope Controls
    // ══════════════════════════════════════════════════════════════════════

    private async Task RefreshNotebookSourcesAsync()
    {
        if (_activeNotebook == null || NotebookSourcesPanel == null) return;

        NotebookSourcesPanel.Children.Clear();
        var allDocs = await _studyService.Knowledge.ListDocumentsAsync("default");
        var sourceSet = new HashSet<string>(_activeNotebook.SourceDocumentIds, StringComparer.OrdinalIgnoreCase);
        var activeSet = new HashSet<string>(_activeNotebook.ActiveSourceIds, StringComparer.OrdinalIgnoreCase);

        var notebookDocs = allDocs.Where(d => sourceSet.Contains(d.Id)).ToList();

        if (notebookDocs.Count == 0)
        {
            NoSourcesCard.Visibility = Visibility.Visible;
            SourceCountText.Text = "0 sources";
            ActiveSourcesBadge.Text = "0 Sources Active";
            SelectAllSourcesCheckBox.IsChecked = false;
            return;
        }

        NoSourcesCard.Visibility = Visibility.Collapsed;
        SourceCountText.Text = $"{notebookDocs.Count} sources";
        ActiveSourcesBadge.Text = $"{activeSet.Count} of {notebookDocs.Count} Active";
        SelectAllSourcesCheckBox.IsChecked = activeSet.Count == notebookDocs.Count;

        foreach (var doc in notebookDocs)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6)
            };

            var grid = new Grid { ColumnSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Checkbox for active grounding filter
            var cb = new CheckBox
            {
                IsChecked = activeSet.Contains(doc.Id),
                Tag = doc.Id,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 0)
            };
            cb.Click += async (s, args) =>
            {
                if (s is CheckBox box && box.Tag is string docId && _activeNotebook != null)
                {
                    var updatedActive = new HashSet<string>(_activeNotebook.ActiveSourceIds, StringComparer.OrdinalIgnoreCase);
                    if (box.IsChecked == true) updatedActive.Add(docId);
                    else updatedActive.Remove(docId);

                    _activeNotebook = await _studyService.Notebooks.SetActiveSourcesAsync(_activeNotebook.Id, updatedActive, "default");
                    ActiveSourcesBadge.Text = $"{_activeNotebook.ActiveSourceIds.Count} of {_activeNotebook.SourceDocumentIds.Count} Active";
                }
            };
            Grid.SetColumn(cb, 0);
            grid.Children.Add(cb);

            // Document info
            var sp = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

            // Format icon
            var iconGlyph = doc.Format.ToLowerInvariant() switch
            {
                ".pdf" => "\uEA90",
                ".docx" or ".pptx" => "\uE8A5",
                ".youtube" => "\uE714",
                ".web" or ".html" => "\uE774",
                ".mp3" or ".wav" => "\uE8D6",
                _ => "\uE8A5"
            };
            titleRow.Children.Add(new FontIcon { Glyph = iconGlyph, FontSize = 12, Foreground = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"] });
            titleRow.Children.Add(new TextBlock
            {
                Text = doc.Title,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 180
            });
            sp.Children.Add(titleRow);

            var metaText = $"{doc.PageCount} p. • {doc.Format.ToUpperInvariant().TrimStart('.')} • {doc.Status}";
            sp.Children.Add(new TextBlock
            {
                Text = metaText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                FontSize = 10
            });
            Grid.SetColumn(sp, 1);
            grid.Children.Add(sp);

            // Delete button
            var delBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
                Padding = new Thickness(4),
                Tag = doc.Id,
                VerticalAlignment = VerticalAlignment.Center
            };
            delBtn.Click += async (s, args) =>
            {
                if (s is Button b && b.Tag is string docId && _activeNotebook != null)
                {
                    _activeNotebook = await _studyService.Notebooks.RemoveSourceAsync(_activeNotebook.Id, docId, "default");
                    await RefreshNotebookSourcesAsync();
                }
            };
            Grid.SetColumn(delBtn, 2);
            grid.Children.Add(delBtn);

            card.Child = grid;
            NotebookSourcesPanel.Children.Add(card);
        }
    }

    private async void OnSelectAllSourcesClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        var checkAll = SelectAllSourcesCheckBox.IsChecked == true;
        var targetSet = checkAll ? _activeNotebook.SourceDocumentIds : [];

        _activeNotebook = await _studyService.Notebooks.SetActiveSourcesAsync(_activeNotebook.Id, targetSet, "default");
        await RefreshNotebookSourcesAsync();
    }

    private void OnSourceTypeSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (FileUploadPanel == null) return;
        FileUploadPanel.Visibility = Visibility.Collapsed;
        WebUrlPanel.Visibility = Visibility.Collapsed;
        YouTubePanel.Visibility = Visibility.Collapsed;
        PastedTextPanel.Visibility = Visibility.Collapsed;

        if (sender.SelectedItem is SelectorBarItem item && item.Tag is string tag)
        {
            switch (tag)
            {
                case "file": FileUploadPanel.Visibility = Visibility.Visible; break;
                case "web": WebUrlPanel.Visibility = Visibility.Visible; break;
                case "youtube": YouTubePanel.Visibility = Visibility.Visible; break;
                case "text": PastedTextPanel.Visibility = Visibility.Visible; break;
            }
        }
    }

    private async void OnBrowseFileClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new global::Windows.Storage.Pickers.FileOpenPicker();
            picker.SuggestedStartLocation = global::Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add(".pdf");
            picker.FileTypeFilter.Add(".docx");
            picker.FileTypeFilter.Add(".pptx");
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".md");
            picker.FileTypeFilter.Add(".mp3");
            picker.FileTypeFilter.Add(".wav");

            var window = ((App)Microsoft.UI.Xaml.Application.Current!).ActiveHubWindow;
            if (window != null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }

            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                _pendingSelectedFilePath = file.Path;
                SelectedFilePathText.Text = file.Name;
            }
        }
        catch (Exception ex)
        {
            SelectedFilePathText.Text = $"Error: {ex.Message}";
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

        AddSourceDialog.XamlRoot = this.XamlRoot;
        var result = await AddSourceDialog.ShowAsync();

        if (result == ContentDialogResult.Primary)
        {
            LoadingProgressBar.Visibility = Visibility.Visible;
            try
            {
                StudyDocument? ingestedDoc = null;
                var tag = (SourceTypeSelectorBar.SelectedItem as SelectorBarItem)?.Tag as string ?? "file";

                switch (tag)
                {
                    case "file":
                        if (!string.IsNullOrWhiteSpace(_pendingSelectedFilePath) && File.Exists(_pendingSelectedFilePath))
                        {
                            ingestedDoc = await _studyService.Ingestion.IngestFileAsync(_pendingSelectedFilePath, "default");
                        }
                        break;

                    case "web":
                        var url = WebUrlTextBox.Text?.Trim();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            var title = WebUrlTitleTextBox.Text?.Trim();
                            ingestedDoc = await _studyService.Ingestion.IngestWebUrlAsync(url, title, "default");
                        }
                        break;

                    case "youtube":
                        var ytUrl = YouTubeUrlTextBox.Text?.Trim();
                        if (!string.IsNullOrWhiteSpace(ytUrl))
                        {
                            ingestedDoc = await _studyService.Ingestion.IngestYouTubeUrlAsync(ytUrl, "default");
                        }
                        break;

                    case "text":
                        var pTitle = PastedTextTitleTextBox.Text?.Trim();
                        var pContent = PastedTextContentTextBox.Text?.Trim();
                        if (!string.IsNullOrWhiteSpace(pTitle) && !string.IsNullOrWhiteSpace(pContent))
                        {
                            ingestedDoc = await _studyService.Ingestion.IngestPastedTextAsync(pTitle, pContent, "default");
                        }
                        break;
                }

                if (ingestedDoc != null)
                {
                    _activeNotebook = await _studyService.Notebooks.AddSourceAsync(_activeNotebook.Id, ingestedDoc.Id, "default");
                    await RefreshNotebookSourcesAsync();

                    StatusInfoBar.Severity = InfoBarSeverity.Success;
                    StatusInfoBar.Title = "Source Ingested";
                    StatusInfoBar.Message = $"Added '{ingestedDoc.Title}' ({ingestedDoc.Format}) to notebook.";
                    StatusInfoBar.IsOpen = true;
                }
                else
                {
                    StatusInfoBar.Severity = InfoBarSeverity.Warning;
                    StatusInfoBar.Title = "No Source Ingested";
                    StatusInfoBar.Message = "Please select a valid file or provide valid URL/text content.";
                    StatusInfoBar.IsOpen = true;
                }
            }
            catch (Exception ex)
            {
                StatusInfoBar.Severity = InfoBarSeverity.Error;
                StatusInfoBar.Title = "Source Ingestion Failed";
                StatusInfoBar.Message = ex.Message;
                StatusInfoBar.IsOpen = true;
            }
            finally
            {
                LoadingProgressBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // Center Panel: Chat, Grounded Citations & Notes
    // ══════════════════════════════════════════════════════════════════════

    private void OnCenterViewSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (ChatViewContainer == null || NotesViewContainer == null) return;
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "chat";

        if (tag == "chat")
        {
            ChatViewContainer.Visibility = Visibility.Visible;
            NotesViewContainer.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChatViewContainer.Visibility = Visibility.Collapsed;
            NotesViewContainer.Visibility = Visibility.Visible;
            _ = RefreshNotebookNotesAsync();
        }
    }

    private async Task RefreshNotebookNotesAsync()
    {
        if (_activeNotebook == null || NotebookNotesListPanel == null) return;
        NotebookNotesListPanel.Children.Clear();

        var notes = await _studyService.Notebooks.ListNotesAsync(_activeNotebook.Id, "default");
        NotesCountText.Text = $"{notes.Count} notes saved";

        if (notes.Count == 0)
        {
            NotebookNotesListPanel.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(16),
                Child = new TextBlock
                {
                    Text = "No notes saved yet. Click 'Note' or 'Save to Notes' on any grounded response to pin excerpts here.",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    TextAlignment = TextAlignment.Center
                }
            });
            return;
        }

        foreach (var note in notes)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12)
            };

            var sp = new StackPanel { Spacing = 6 };
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleBlock = new TextBlock { Text = note.Title, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] };
            Grid.SetColumn(titleBlock, 0);
            headerGrid.Children.Add(titleBlock);

            var delBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
                Padding = new Thickness(4),
                Tag = note.Id
            };
            delBtn.Click += async (s, a) =>
            {
                if (s is Button b && b.Tag is string noteId && _activeNotebook != null)
                {
                    await _studyService.Notebooks.DeleteNoteAsync(noteId, "default");
                    await RefreshNotebookNotesAsync();
                }
            };
            Grid.SetColumn(delBtn, 1);
            headerGrid.Children.Add(delBtn);

            sp.Children.Add(headerGrid);
            sp.Children.Add(new TextBlock
            {
                Text = note.Content,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            });

            card.Child = sp;
            NotebookNotesListPanel.Children.Add(card);
        }
    }

    private async void OnCreateNoteClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        NoteTitleTextBox.Text = string.Empty;
        NoteContentTextBox.Text = string.Empty;

        NoteEditorDialog.XamlRoot = this.XamlRoot;
        var res = await NoteEditorDialog.ShowAsync();
        if (res == ContentDialogResult.Primary)
        {
            var title = NoteTitleTextBox.Text?.Trim();
            var content = NoteContentTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(title)) title = "Study Note";
            if (!string.IsNullOrWhiteSpace(content))
            {
                await _studyService.Notebooks.CreateNoteAsync(_activeNotebook.Id, title, content, null, "default");
                await RefreshNotebookNotesAsync();
            }
        }
    }

    private void OnQuickPromptClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string prompt)
        {
            PromptTextBox.Text = prompt;
            _ = SendCurrentPromptAsync();
        }
    }

    private async void OnSendClicked(object sender, RoutedEventArgs e)
    {
        await SendCurrentPromptAsync();
    }

    private async void OnPromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == global::Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await SendCurrentPromptAsync();
        }
    }

    private async Task SendCurrentPromptAsync()
    {
        var text = PromptTextBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        AutocompleteBorder.Visibility = Visibility.Collapsed;
        PromptTextBox.Text = string.Empty;
        SendButton.IsEnabled = false;
        LoadingProgressBar.Visibility = Visibility.Visible;

        try
        {
            _activeCts = new CancellationTokenSource();
            var mode = GetSelectedTeachingMode();
            var lang = GetSelectedLanguage();

            // 1. Slash Command Router
            if (text.StartsWith("/"))
            {
                var result = await _studyService.ExecutePipelineAsync(text, mode, lang, "default", _activeCts.Token);
                return;
            }

            // 2. Grounded NotebookLM Conversation Flow
            EmptyStateCard.Visibility = Visibility.Collapsed;
            MessagesScrollViewer.Visibility = Visibility.Visible;

            // Render User Bubble
            var userMsg = new StudySessionMessage(
                Id: Guid.NewGuid().ToString("N"),
                Sender: StudyMessageSender.User,
                Content: text,
                TimestampUtc: DateTime.UtcNow,
                Language: lang,
                TeachingMode: mode);
            RenderMessageBubble(userMsg);

            // Execute Grounded Synthesis
            var strict = StrictGroundingCheckBox.IsChecked == true;
            var groundedResult = await _studyService.GroundedAI.GenerateNotebookGroundedAnswerAsync(
                query: text,
                notebookId: _activeNotebook?.Id,
                activeSourceIds: _activeNotebook?.ActiveSourceIds,
                collectionId: null,
                userId: "default",
                mode: mode,
                language: lang,
                strictGroundedOnly: strict,
                ct: _activeCts.Token);

            // Store citations in lookup for click events
            if (groundedResult.VerifiedCitations != null)
            {
                foreach (var cite in groundedResult.VerifiedCitations)
                {
                    _citationLookup[cite.ChunkId] = cite;
                }
            }

            // Render Grounded Assistant Bubble
            RenderGroundedAssistantBubble(groundedResult, text, lang, mode);
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Message Processing Error";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            SendButton.IsEnabled = true;
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderGroundedAssistantBubble(
        GroundedAnswerResult result,
        string originalQuery,
        LearningLanguage language,
        TeachingMode mode)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 10),
            MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };

        var stack = new StackPanel { Spacing = 8 };

        // Header: Tutor Badge + Grounded Status Pill
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftHeader.Children.Add(new TextBlock
        {
            Text = "SPARK Grounded Tutor",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });

        var statusPillText = result.IsGroundedInSources
            ? $"🛡️ Grounded in {result.CitedSources.Count} verified sources"
            : "⚠️ General Knowledge Fallback";

        leftHeader.Children.Add(new Border
        {
            Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock
            {
                Text = statusPillText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                FontSize = 10,
                Foreground = (Brush)Application.Current.Resources[result.IsGroundedInSources ? "SparkStatusSuccessBrush" : "SparkStatusWarningBrush"]
            }
        });
        Grid.SetColumn(leftHeader, 0);
        header.Children.Add(leftHeader);

        // "Save to Notes" action button
        var saveNoteBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new FontIcon { Glyph = "\uE70B", FontSize = 11 },
                    new TextBlock { Text = "Save to Notes", FontSize = 11 }
                }
            },
            Padding = new Thickness(6, 2, 6, 2)
        };
        saveNoteBtn.Click += async (s, e) =>
        {
            if (_activeNotebook != null)
            {
                await _studyService.Notebooks.CreateNoteAsync(
                    _activeNotebook.Id,
                    $"Note: {originalQuery.Take(40).Aggregate("", (c, a) => c + a)}...",
                    result.Answer,
                    result.VerifiedCitations?.ToList() ?? [],
                    "default");

                await RefreshNotebookNotesAsync();
                StatusInfoBar.Severity = InfoBarSeverity.Success;
                StatusInfoBar.Title = "Note Pinned";
                StatusInfoBar.Message = "Saved synthesis and citations into your persistent notebook notes.";
                StatusInfoBar.IsOpen = true;
            }
        };
        Grid.SetColumn(saveNoteBtn, 1);
        header.Children.Add(saveNoteBtn);
        stack.Children.Add(header);

        // Body Content
        stack.Children.Add(new TextBlock
        {
            Text = result.Answer,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });

        // Clickable Citation Chips Bar
        if (result.VerifiedCitations != null && result.VerifiedCitations.Count > 0)
        {
            var citesPanel = new StackPanel { Spacing = 4 };
            citesPanel.Children.Add(new TextBlock
            {
                Text = "Verified Grounding Citations (Click to inspect source passage):",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                FontSize = 11
            });

            var chipsWrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemHeight = 28 };
            int citeIdx = 1;
            foreach (var cite in result.VerifiedCitations)
            {
                var chipBtn = new Button
                {
                    Content = $"[{citeIdx}] {cite.DocumentTitle} (p.{cite.PageNumber})",
                    Tag = cite.ChunkId,
                    Padding = new Thickness(8, 2, 8, 2),
                    Margin = new Thickness(0, 0, 6, 4),
                    FontSize = 11
                };
                chipBtn.Click += OnCitationChipClicked;
                chipsWrap.Children.Add(chipBtn);
                citeIdx++;
            }
            citesPanel.Children.Add(chipsWrap);
            stack.Children.Add(citesPanel);
        }

        border.Child = stack;
        MessagesPanel.Children.Add(border);
        MessagesScrollViewer.ChangeView(null, MessagesScrollViewer.ScrollableHeight + 400, null);
    }

    private async void OnCitationChipClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string chunkId && _citationLookup.TryGetValue(chunkId, out var citation))
        {
            CitationProofDocTitle.Text = $"Source: {citation.DocumentTitle}";
            CitationProofLocation.Text = $"Page {citation.PageNumber}{(string.IsNullOrWhiteSpace(citation.SectionTitle) ? "" : " § " + citation.SectionTitle)}";
            CitationProofSnippet.Text = string.IsNullOrWhiteSpace(citation.Snippet)
                ? "Full passage matched in RAG vector and keyword indexing store."
                : citation.Snippet;

            CitationProofDialog.XamlRoot = this.XamlRoot;
            await CitationProofDialog.ShowAsync();
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // Right Panel: Studio Tools & Interactive Artifact Generation
    // ══════════════════════════════════════════════════════════════════════

    private async Task RefreshSavedArtifactsAsync()
    {
        if (_activeNotebook == null || SavedArtifactsListPanel == null) return;
        SavedArtifactsListPanel.Children.Clear();

        var artifacts = await _studyService.Notebooks.ListStudioArtifactsAsync(_activeNotebook.Id, null, "default");
        if (artifacts.Count == 0)
        {
            SavedArtifactsListPanel.Children.Add(new TextBlock
            {
                Text = "No studio artifacts generated yet.",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                FontSize = 11
            });
            return;
        }

        foreach (var art in artifacts)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6),
                Tag = art
            };

            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = $"{art.Kind}: {art.Title}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            sp.Children.Add(new TextBlock { Text = art.CreatedAtUtc.ToLocalTime().ToString("g"), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"], FontSize = 10 });
            btn.Content = sp;

            SavedArtifactsListPanel.Children.Add(btn);
        }
    }

    private async void OnGenerateAudioOverviewClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var audio = await _studyService.AudioOverview.GenerateAudioOverviewAsync(_activeNotebook.Id, null, "default");
            StudioActiveOutputCard.Visibility = Visibility.Visible;
            StudioActiveOutputPanel.Children.Clear();

            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"🎙️ {audio.Title}", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"Two-Host Deep Dive Conversation • {audio.TotalDurationSeconds:F0}s estimated duration", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] });

            foreach (var turn in audio.DialogueTurns)
            {
                var bubble = new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8)
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = turn.Speaker, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 11, Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] });
                sp.Children.Add(new TextBlock { Text = turn.SpeechText, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
                bubble.Child = sp;
                StudioActiveOutputPanel.Children.Add(bubble);
            }

            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Audio Overview Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnGenerateVideoOverviewClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var video = await _studyService.VideoOverview.GenerateVideoOverviewAsync(_activeNotebook.Id, null, "default");
            StudioActiveOutputCard.Visibility = Visibility.Visible;
            StudioActiveOutputPanel.Children.Clear();

            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"🎬 {video.Title}", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"{video.Slides.Count} Narrated Slides • {video.TotalDurationSeconds:F0}s duration", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"] });

            foreach (var slide in video.Slides)
            {
                var card = new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10)
                };
                var sp = new StackPanel { Spacing = 4 };
                sp.Children.Add(new TextBlock { Text = $"Slide {slide.SlideNumber}: {slide.Title}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
                sp.Children.Add(new TextBlock { Text = $"Visual: {slide.VisualDescription}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
                sp.Children.Add(new TextBlock { Text = $"Voiceover: \"{slide.NarratorVoiceover}\"", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], FontStyle = global::Windows.UI.Text.FontStyle.Italic, TextWrapping = TextWrapping.Wrap });
                card.Child = sp;
                StudioActiveOutputPanel.Children.Add(card);
            }

            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Video Overview Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnGenerateMindMapClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var mindMap = await _studyService.MindMaps.GenerateMindMapAsync(_activeNotebook.Id, null, "default");
            StudioActiveOutputCard.Visibility = Visibility.Visible;
            StudioActiveOutputPanel.Children.Clear();

            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"🗺️ {mindMap.Title}", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"Root Concept: {mindMap.RootConcept} • {mindMap.Nodes.Count} Concept Nodes", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });

            var codeBox = new TextBox
            {
                Text = mindMap.MermaidCode,
                AcceptsReturn = true,
                IsReadOnly = true,
                MaxHeight = 160,
                FontFamily = new FontFamily("Consolas, Courier New"),
                FontSize = 11
            };
            StudioActiveOutputPanel.Children.Add(codeBox);

            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Mind Map Generation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnGenerateStudyGuideClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var guide = await _studyService.StudyGuides.GenerateStudyGuideAsync(_activeNotebook.Id, "default");
            StudioActiveOutputCard.Visibility = Visibility.Visible;
            StudioActiveOutputPanel.Children.Clear();

            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"📖 {guide.Title}", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = guide.ExecutiveSummary, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });

            foreach (var kvp in guide.KeyConceptsAndDefinitions.Take(4))
            {
                var card = new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6)
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = kvp.Key, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 11 });
                sp.Children.Add(new TextBlock { Text = kvp.Value, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
                card.Child = sp;
                StudioActiveOutputPanel.Children.Add(card);
            }

            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Study Guide Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnGenerateFaqClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var faq = await _studyService.StudyGuides.GenerateFaqAsync(_activeNotebook.Id, "default");
            StudioActiveOutputCard.Visibility = Visibility.Visible;
            StudioActiveOutputPanel.Children.Clear();

            StudioActiveOutputPanel.Children.Add(new TextBlock { Text = $"❓ {faq.Title}", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });

            foreach (var item in faq.Items)
            {
                var card = new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8)
                };
                var sp = new StackPanel { Spacing = 2 };
                sp.Children.Add(new TextBlock { Text = item.Question, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
                sp.Children.Add(new TextBlock { Text = item.Answer, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
                card.Child = sp;
                StudioActiveOutputPanel.Children.Add(card);
            }

            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "FAQ Generation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // Interactive Flashcards (SuperMemo SM-2 Runner)
    // ══════════════════════════════════════════════════════════════════════

    private async void OnGenerateFlashcardsClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            _activeFlashcardDeck = await _studyService.Flashcards.GenerateFlashcardDeckAsync(_activeNotebook.Id, 6, FlashcardDifficulty.Medium, "default");
            _currentCardIndex = 0;
            _showingCardBack = false;

            RenderActiveFlashcard();
            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Flashcard Generation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderActiveFlashcard()
    {
        if (_activeFlashcardDeck == null || _activeFlashcardDeck.Cards.Count == 0) return;
        StudioActiveOutputCard.Visibility = Visibility.Visible;
        StudioActiveOutputPanel.Children.Clear();

        var card = _activeFlashcardDeck.Cards[_currentCardIndex];

        StudioActiveOutputPanel.Children.Add(new TextBlock
        {
            Text = $"🗂️ Flashcard {_currentCardIndex + 1} of {_activeFlashcardDeck.Cards.Count} (SM-2 EF: {card.EaseFactor:F2})",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });

        // 3D Flip Card Container
        var flipBorder = new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            MinHeight = 110
        };

        var cardContent = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        cardContent.Children.Add(new TextBlock
        {
            Text = _showingCardBack ? "BACK / ANSWER:" : "FRONT / QUESTION:",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        cardContent.Children.Add(new TextBlock
        {
            Text = _showingCardBack ? card.Back : card.Front,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });
        flipBorder.Child = cardContent;
        StudioActiveOutputPanel.Children.Add(flipBorder);

        // Card Flip Toggle Button
        var flipBtn = new Button
        {
            Content = _showingCardBack ? "Flip to Front" : "Reveal Answer (Flip)",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        flipBtn.Click += (s, e) =>
        {
            _showingCardBack = !_showingCardBack;
            RenderActiveFlashcard();
        };
        StudioActiveOutputPanel.Children.Add(flipBtn);

        // SM-2 Spaced Repetition Rating Buttons
        if (_showingCardBack)
        {
            var ratingText = new TextBlock
            {
                Text = "Rate Recall Quality (SuperMemo SM-2):",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            };
            StudioActiveOutputPanel.Children.Add(ratingText);

            var ratingsGrid = new Grid { ColumnSpacing = 6 };
            ratingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ratingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ratingsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var btnAgain = new Button { Content = "0: Again", HorizontalAlignment = HorizontalAlignment.Stretch };
            btnAgain.Click += async (s, e) => await SubmitCardRatingAsync(card.Id, 0);
            Grid.SetColumn(btnAgain, 0);
            ratingsGrid.Children.Add(btnAgain);

            var btnPass = new Button { Content = "3: Pass", HorizontalAlignment = HorizontalAlignment.Stretch };
            btnPass.Click += async (s, e) => await SubmitCardRatingAsync(card.Id, 3);
            Grid.SetColumn(btnPass, 1);
            ratingsGrid.Children.Add(btnPass);

            var btnPerfect = new Button { Content = "5: Perfect", HorizontalAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
            btnPerfect.Click += async (s, e) => await SubmitCardRatingAsync(card.Id, 5);
            Grid.SetColumn(btnPerfect, 2);
            ratingsGrid.Children.Add(btnPerfect);

            StudioActiveOutputPanel.Children.Add(ratingsGrid);
        }
    }

    private async Task SubmitCardRatingAsync(string cardId, int rating)
    {
        if (_activeFlashcardDeck == null) return;
        await _studyService.Flashcards.RecordCardReviewAsync(_activeFlashcardDeck.Id, cardId, rating, "default");

        _currentCardIndex = (_currentCardIndex + 1) % _activeFlashcardDeck.Cards.Count;
        _showingCardBack = false;
        RenderActiveFlashcard();
    }

    // ══════════════════════════════════════════════════════════════════════
    // Interactive Quiz Runner with Real-Time Scoring & Retry
    // ══════════════════════════════════════════════════════════════════════

    private async void OnGenerateQuizClicked(object sender, RoutedEventArgs e)
    {
        if (_activeNotebook == null) return;
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            _activeQuizDeck = await _studyService.Quizzes.GenerateQuizAsync(_activeNotebook.Id, 4, QuizQuestionType.MultipleChoice, "default");
            _currentQuizIndex = 0;
            RenderActiveQuizQuestion();
            await RefreshSavedArtifactsAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Quiz Generation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderActiveQuizQuestion()
    {
        if (_activeQuizDeck == null || _activeQuizDeck.Questions.Count == 0) return;
        StudioActiveOutputCard.Visibility = Visibility.Visible;
        StudioActiveOutputPanel.Children.Clear();

        if (_currentQuizIndex >= _activeQuizDeck.Questions.Count)
        {
            // Quiz Completed View
            StudioActiveOutputPanel.Children.Add(new TextBlock
            {
                Text = $"🎉 Quiz Completed: {_activeQuizDeck.TotalScore} / {_activeQuizDeck.MaxScore} Correct",
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
            });

            var retryBtn = new Button
            {
                Content = "Retry Quiz",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            retryBtn.Click += async (s, e) =>
            {
                _activeQuizDeck = await _studyService.Quizzes.ResetQuizAsync(_activeQuizDeck.Id, "default");
                _currentQuizIndex = 0;
                RenderActiveQuizQuestion();
            };
            StudioActiveOutputPanel.Children.Add(retryBtn);
            return;
        }

        var q = _activeQuizDeck.Questions[_currentQuizIndex];
        StudioActiveOutputPanel.Children.Add(new TextBlock
        {
            Text = $"📝 Question {_currentQuizIndex + 1} of {_activeQuizDeck.Questions.Count}",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"]
        });

        StudioActiveOutputPanel.Children.Add(new TextBlock
        {
            Text = q.QuestionText,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        });

        int selectedOptionIndex = -1;
        var radioGroup = new StackPanel { Spacing = 6 };
        for (int i = 0; i < q.Options.Count; i++)
        {
            int optIdx = i;
            var rb = new RadioButton
            {
                Content = q.Options[i],
                GroupName = $"QuizQ_{q.Id}",
                IsChecked = q.UserSelectedOptionIndex == optIdx
            };
            rb.Checked += (s, e) => selectedOptionIndex = optIdx;
            radioGroup.Children.Add(rb);
        }
        StudioActiveOutputPanel.Children.Add(radioGroup);

        if (q.IsCorrect == null)
        {
            var submitBtn = new Button
            {
                Content = "Submit Answer",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            submitBtn.Click += async (s, e) =>
            {
                if (selectedOptionIndex < 0) return;
                _activeQuizDeck = await _studyService.Quizzes.SubmitAnswerAsync(_activeQuizDeck.Id, q.Id, selectedOptionIndex, "default");
                RenderActiveQuizQuestion();
            };
            StudioActiveOutputPanel.Children.Add(submitBtn);
        }
        else
        {
            var feedbackCard = new Border
            {
                Background = (Brush)Application.Current.Resources[q.IsCorrect == true ? "SparkStatusSuccessBackgroundBrush" : "SparkStatusCriticalBackgroundBrush"],
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8)
            };
            var fbStack = new StackPanel { Spacing = 4 };
            fbStack.Children.Add(new TextBlock
            {
                Text = q.IsCorrect == true ? "✓ Correct!" : $"✗ Incorrect. Correct was option {q.CorrectOptionIndex + 1}.",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = (Brush)Application.Current.Resources[q.IsCorrect == true ? "SparkStatusSuccessBrush" : "SparkStatusCriticalBrush"]
            });
            fbStack.Children.Add(new TextBlock
            {
                Text = q.Explanation,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap
            });
            feedbackCard.Child = fbStack;
            StudioActiveOutputPanel.Children.Add(feedbackCard);

            var nextBtn = new Button
            {
                Content = _currentQuizIndex < _activeQuizDeck.Questions.Count - 1 ? "Next Question →" : "View Results",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            nextBtn.Click += (s, e) =>
            {
                _currentQuizIndex++;
                RenderActiveQuizQuestion();
            };
            StudioActiveOutputPanel.Children.Add(nextBtn);
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    // SPARK Learning Hub (NCERT & Malayalam Bilingual)
    // ══════════════════════════════════════════════════════════════════════

    private void OnNcertSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
    }

    private async void OnGenerateBoardQuestionsClicked(object sender, RoutedEventArgs e)
    {
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var grade = GetSelectedNcertGrade();
            var subject = GetSelectedNcertSubject();
            var topic = _activeNotebook?.Title ?? "Light — Reflection and Refraction";

            var questions = await _studyService.LearningSystem.GenerateBoardQuestionsAsync(grade, subject, topic, 3);
            BoardQuestionsListPanel.Children.Clear();

            foreach (var q in questions)
            {
                var card = new Border
                {
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12)
                };

                var sp = new StackPanel { Spacing = 6 };
                sp.Children.Add(new TextBlock { Text = $"[{q.Marks} Marks] {q.QuestionType}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                sp.Children.Add(new TextBlock { Text = q.QuestionText, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
                sp.Children.Add(new TextBlock { Text = $"Marking Scheme & Solution:\n{q.MarkingSchemeAndSolution}", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });

                card.Child = sp;
                BoardQuestionsListPanel.Children.Add(card);
            }

            BoardQuestionDialog.XamlRoot = this.XamlRoot;
            await BoardQuestionDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Board Questions Generation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnMalayalamExplainClicked(object sender, RoutedEventArgs e)
    {
        LoadingProgressBar.Visibility = Visibility.Visible;
        try
        {
            var grade = GetSelectedNcertGrade();
            var topic = _activeNotebook?.Title ?? "Photoelectric Effect";

            var explanation = await _studyService.LearningSystem.ExplainConceptBilingualAsync(topic, grade, TeachingMode.Standard, LearningLanguage.Malayalam);

            EmptyStateCard.Visibility = Visibility.Collapsed;
            MessagesScrollViewer.Visibility = Visibility.Visible;

            var tutorMsg = new StudySessionMessage(
                Id: Guid.NewGuid().ToString("N"),
                Sender: StudyMessageSender.Tutor,
                Content: explanation,
                TimestampUtc: DateTime.UtcNow,
                Language: LearningLanguage.Malayalam,
                TeachingMode: TeachingMode.Standard);

            RenderMessageBubble(tutorMsg);
        }
        catch (Exception ex)
        {
            StatusInfoBar.Severity = InfoBarSeverity.Error;
            StatusInfoBar.Title = "Bilingual Explanation Failed";
            StatusInfoBar.Message = ex.Message;
            StatusInfoBar.IsOpen = true;
        }
        finally
        {
            LoadingProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    private NcertGradeLevel GetSelectedNcertGrade()
    {
        if (NcertGradeComboBox.SelectedItem is ComboBoxItem item && item.Content is string text)
        {
            if (text.Contains("9")) return NcertGradeLevel.Class9;
            if (text.Contains("10")) return NcertGradeLevel.Class10;
            if (text.Contains("11")) return NcertGradeLevel.Class11;
            if (text.Contains("12")) return NcertGradeLevel.Class12;
        }
        return NcertGradeLevel.Class10;
    }

    private NcertSubject GetSelectedNcertSubject()
    {
        if (NcertSubjectComboBox.SelectedItem is ComboBoxItem item && item.Content is string text)
        {
            if (text.Contains("Physics")) return NcertSubject.Physics;
            if (text.Contains("Chemistry")) return NcertSubject.Chemistry;
            if (text.Contains("Math")) return NcertSubject.Mathematics;
            if (text.Contains("Bio")) return NcertSubject.Biology;
            if (text.Contains("Computer")) return NcertSubject.ComputerScience;
        }
        return NcertSubject.Physics;
    }

    // ══════════════════════════════════════════════════════════════════════
    // Compatibility Handlers
    // ══════════════════════════════════════════════════════════════════════

    private async void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        await InitializeWorkspaceAsync();
    }

    private void OnLevelSelectionChanged(object sender, SelectionChangedEventArgs e) { }
    private void OnTeachingModeSelectionChanged(object sender, SelectionChangedEventArgs e) { }
    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private TeachingMode GetSelectedTeachingMode()
    {
        if (TeachingModeComboBox.SelectedItem is ComboBoxItem item && item.Content is string text)
        {
            if (Enum.TryParse<TeachingMode>(text, out var mode)) return mode;
        }
        return TeachingMode.Standard;
    }

    private LearningLanguage GetSelectedLanguage()
    {
        if (LanguageComboBox.SelectedItem is ComboBoxItem item && item.Content is string text && text.Contains("Malayalam"))
        {
            return LearningLanguage.Malayalam;
        }
        return LearningLanguage.English;
    }

    private void OnPromptTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializingControls || _studyService == null || AutocompleteSuggestionsPanel == null) return;
        var text = PromptTextBox?.Text?.TrimStart() ?? string.Empty;
        if (text.StartsWith("/"))
        {
            var suggestions = _studyService.CommandRegistry.GetAutocompleteSuggestions(text);
            AutocompleteSuggestionsPanel.Children.Clear();

            if (suggestions.Count > 0)
            {
                foreach (var sug in suggestions.Take(6))
                {
                    var btn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(10, 6, 10, 6),
                        Tag = sug.CommandName
                    };

                    var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                    sp.Children.Add(new TextBlock
                    {
                        Text = $"/{sug.CommandName}",
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"],
                        MinWidth = 100
                    });
                    sp.Children.Add(new TextBlock
                    {
                        Text = sug.Description,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    btn.Content = sp;
                    btn.Click += (s, args) =>
                    {
                        if (PromptTextBox != null && s is Button b && b.Tag is string cmd)
                        {
                            PromptTextBox.Text = $"/{cmd} ";
                            PromptTextBox.SelectionStart = PromptTextBox.Text.Length;
                            AutocompleteBorder.Visibility = Visibility.Collapsed;
                        }
                    };
                    AutocompleteSuggestionsPanel.Children.Add(btn);
                }
                AutocompleteBorder.Visibility = Visibility.Visible;
            }
            else
            {
                AutocompleteBorder.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            AutocompleteBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnActiveCourseChanged(object? sender, StudyCourse? course) { }
    private void OnActiveSessionChanged(object? sender, StudySession? session) { }
    private void OnProgressUpdated(object? sender, StudyProgress progress) { }

    private void OnMessageReceived(object? sender, StudySessionMessage message)
    {
        var dq = DispatcherQueue ?? Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        dq?.TryEnqueue(() =>
        {
            if (EmptyStateCard == null) return;
            EmptyStateCard.Visibility = Visibility.Collapsed;
            MessagesScrollViewer.Visibility = Visibility.Visible;
            RenderMessageBubble(message);
        });
    }

    private void RenderMessageBubble(StudySessionMessage message)
    {
        var isUser = message.Sender == StudyMessageSender.User;
        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            MaxWidth = 720,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = (Brush)Application.Current.Resources[isUser ? "AccentFillColorDefaultBrush" : "CardBackgroundFillColorSecondaryBrush"]
        };

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = isUser ? "You" : "SPARK AI Tutor",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources[isUser ? "TextOnAccentFillColorPrimaryBrush" : "AccentTextFillColorPrimaryBrush"],
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        stack.Children.Add(new TextBlock
        {
            Text = message.Content,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources[isUser ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"],
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true
        });

        border.Child = stack;
        MessagesPanel.Children.Add(border);
        MessagesScrollViewer.ChangeView(null, MessagesScrollViewer.ScrollableHeight + 200, null);
    }

    private async void OnSkillsExplorerClicked(object sender, RoutedEventArgs e)
    {
        if (_studyService == null || SkillsListDisplayPanel == null) return;
        SkillsListDisplayPanel.Children.Clear();
        var skills = await _studyService.SkillRegistry.ListSkillsAsync(includeDisabled: true);
        foreach (var s in skills)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8)
            };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = s.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = s.Description, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
            card.Child = sp;
            SkillsListDisplayPanel.Children.Add(card);
        }
        SkillsExplorerDialog.XamlRoot = this.XamlRoot;
        await SkillsExplorerDialog.ShowAsync();
    }

    private async void OnToolsExplorerClicked(object sender, RoutedEventArgs e)
    {
        if (_studyService == null || ToolsListDisplayPanel == null) return;
        ToolsListDisplayPanel.Children.Clear();
        var tools = _studyService.ToolRegistry.ListTools();
        foreach (var t in tools)
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8)
            };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = t.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = t.Description, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
            card.Child = sp;
            ToolsListDisplayPanel.Children.Add(card);
        }
        ToolsExplorerDialog.XamlRoot = this.XamlRoot;
        await ToolsExplorerDialog.ShowAsync();
    }

    private async void OnExecutionHistoryClicked(object sender, RoutedEventArgs e)
    {
        if (_studyService == null || HistoryListDisplayPanel == null) return;
        HistoryListDisplayPanel.Children.Clear();
        var history = await _studyService.DataStore.ListCommandExecutionsAsync(userId: "default");
        foreach (var h in history.Take(20))
        {
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6)
            };
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = $"{h.CommandName} — {(h.Success ? "Success" : "Failed")} ({h.DurationMs}ms)", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 11 });
            card.Child = sp;
            HistoryListDisplayPanel.Children.Add(card);
        }
        ExecutionHistoryDialog.XamlRoot = this.XamlRoot;
        await ExecutionHistoryDialog.ShowAsync();
    }

    public void Activate(object? parameter) { }
    public void Deactivate() { }
}
