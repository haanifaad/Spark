using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpenClaw.Shared.Divisions;
using OpenClawTray.Pages;
using OpenClawTray.Presentation;
using OpenClawTray.Services;

namespace OpenClawTray.Controls;

/// <summary>
/// Workspace mode host control directly swapping active views for SPARK's six primary divisions:
/// Chat, Work, Code, Study, Creative, and VoiceMode.
/// Enforces synchronous Deactivate() on switch away and Activate() on mount.
/// </summary>
public sealed class WorkspaceModeHost : Grid, IModeWorkspaceHost, IDisposable
{
    private ChatPage? _chatPage;
    private SparkAutonomousAgentPage? _workPage;
    private CodingPage? _codePage;
    private StudyPage? _studyPage;
    private CreativePage? _creativePage;
    private VoiceModePage? _voiceModePage;

    private UIElement? _activeElement;
    private bool _isDisposed;

    public SparkDivision CurrentDivision { get; private set; } = SparkDivision.Chat;

    public WorkspaceModeHost()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
    }

    private static SparkAutonomousAgentPage CreateWorkPage()
    {
        var page = new SparkAutonomousAgentPage();
        if (Application.Current is App app &&
            app.Services?.GetService(typeof(SparkAutonomousAgentViewModel)) is SparkAutonomousAgentViewModel vm)
        {
            page.Initialize(vm);
        }
        return page;
    }

    /// <summary>
    /// Binds an existing ChatPage instance created by the parent WorkspaceWindow.
    /// </summary>
    public void SetChatPage(ChatPage chatPage)
    {
        _chatPage = chatPage;
    }

    public Task ActivateModeAsync(SparkDivision division, object? navigationParam, CancellationToken ct = default)
    {
        if (_isDisposed)
            throw new ObjectDisposedException(nameof(WorkspaceModeHost));

        // 1. Deactivate current active view if it implements INavigationAware
        if (_activeElement is INavigationAware prevAware)
        {
            try
            {
                prevAware.Deactivate();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[WorkspaceModeHost] Exception during Deactivate of previous view: {ex.Message}");
            }
        }

        // 2. Resolve or lazily construct target view
        UIElement targetElement = division switch
        {
            SparkDivision.Chat => _chatPage ??= new ChatPage(),
            SparkDivision.Work => _workPage ??= CreateWorkPage(),
            SparkDivision.Code => _codePage ??= new CodingPage(),
            SparkDivision.Study => _studyPage ??= new StudyPage(),
            SparkDivision.Creative => _creativePage ??= new CreativePage(),
            SparkDivision.VoiceMode => _voiceModePage ??= new VoiceModePage(),
            _ => _chatPage ??= new ChatPage()
        };

        // 3. Swap the active element in the visual tree
        if (!ReferenceEquals(_activeElement, targetElement) || Children.Count == 0 || !Children.Contains(targetElement))
        {
            Children.Clear();
            Children.Add(targetElement);
            _activeElement = targetElement;
        }

        CurrentDivision = division;

        // 4. Activate new view if it implements INavigationAware
        if (targetElement is INavigationAware nextAware)
        {
            try
            {
                nextAware.Activate(navigationParam);
            }
            catch (Exception ex)
            {
                Logger.Error($"[WorkspaceModeHost] Exception during Activate of target view: {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (_activeElement is INavigationAware aware)
        {
            try
            {
                aware.Deactivate();
            }
            catch { }
        }

        Children.Clear();
        _activeElement = null;
    }
}
