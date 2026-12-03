using System;
using System.Collections.Generic;

namespace OpenClaw.Shared.Browser;

public enum SparkBrowserActivityState
{
    Idle = 0,
    Navigating = 1,
    ExtractingData = 2,
    InteractingWithForm = 3,
    PreparingCheckout = 4,
    Paused = 5,
    UserTakeover = 6,
    Closed = 7
}

public sealed class SparkBrowserSessionSnapshot
{
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public string ActiveContextId { get; set; } = "default";
    public int DomSnapshotEpoch { get; set; }
    public string ActiveUrl { get; set; } = "about:blank";
    public string PageTitle { get; set; } = "New Tab";
    public SparkBrowserActivityState State { get; set; } = SparkBrowserActivityState.Idle;
    public string CurrentActionDescription { get; set; } = "Idle";
    public bool IsUserTakeoverActive { get; set; }
    public List<string> NavigationHistory { get; init; } = [];
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    public string? LatestScreenshotBase64 { get; set; }
    public List<string> ScreenshotRing { get; } = [];
    public IReadOnlyList<AxNodeRef> AxRefs { get; set; } = Array.Empty<AxNodeRef>();
    public string CompactMarkdownTree { get; set; } = string.Empty;
}

public sealed class SparkBrowserActionRecord
{
    public string ActionId { get; init; } = Guid.NewGuid().ToString("N");
    public required string ActionType { get; init; }
    public required string TargetUrl { get; init; }
    public string? SelectorOrDetails { get; init; }
    public bool Success { get; set; } = true;
    public DateTimeOffset ExecutedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record BrowserContextOptions(
    string? ContextId = null,
    bool Headless = true,
    string? AllowedSecretDomain = null,
    bool EphemeralProfile = true,
    int ViewportWidth = 1280,
    int ViewportHeight = 800,
    bool AllowLoopbackTestExemption = false);

public sealed record AxNodeRef(
    string RefId,
    string Role,
    string Name,
    string? Value = null,
    string? SelectorHint = null,
    bool IsPassword = false,
    double X = 0,
    double Y = 0,
    double Width = 0,
    double Height = 0);

public sealed record BrowserAxSnapshot(
    string ContextId,
    int Epoch,
    string Url,
    string Title,
    IReadOnlyList<AxNodeRef> Refs,
    string CompactMarkdownTree,
    byte[]? ThumbnailPng = null);

public sealed record BrowserRefAction(
    string ActionType, // click | fill | hover | select
    string RefId,
    int ExpectedEpoch,
    string? Value = null);

public sealed record BrowserTakeoverResult(
    string ContextId,
    bool IsTakeoverActive,
    string Reason,
    string? CurrentUrl);

public sealed class StaleElementRefException : Exception
{
    public int ExpectedEpoch { get; }
    public int ActualEpoch { get; }
    public BrowserAxSnapshot? LatestSnapshot { get; }

    public StaleElementRefException(
        string message,
        int expectedEpoch,
        int actualEpoch,
        BrowserAxSnapshot? latestSnapshot = null)
        : base(message)
    {
        ExpectedEpoch = expectedEpoch;
        ActualEpoch = actualEpoch;
        LatestSnapshot = latestSnapshot;
    }
}
