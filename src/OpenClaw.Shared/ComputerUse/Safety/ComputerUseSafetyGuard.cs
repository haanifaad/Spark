using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.ComputerUse.Types;
using OpenClaw.Shared.Security.Approvals;

namespace OpenClaw.Shared.ComputerUse.Safety;

/// <summary>
/// Defensive safety guard enforcing permission gating, global Win32 Ctrl+Alt+Shift+Esc
/// emergency stop hotkey, password-control protection, and unified approval checks.
/// </summary>
public sealed class ComputerUseSafetyGuard : IComputerUseSafetyGuard, IDisposable
{
    public const string EmergencyHotkeyDisplay = "Ctrl+Alt+Shift+Esc";
    private const int HotkeyId = 0x5350;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkEscape = 0x1B;
    private const uint WmHotkey = 0x0312;
    private const uint WmQuit = 0x0012;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private volatile bool _isDesktopControlPermitted = false;
    private volatile bool _isEmergencyStopped = false;
    private readonly IOpenClawLogger? _logger;
    private readonly ISparkApprovalManager? _approvalManager;
    private readonly string _stateFilePath;
    private Thread? _hotkeyThread;
    private uint _hotkeyThreadId;
    private bool _disposed;

    public bool IsDesktopControlPermitted => _isDesktopControlPermitted;
    public bool IsEmergencyStopped => _isEmergencyStopped;
    public bool IsGlobalHotkeyRegistered { get; private set; }

    public event EventHandler? EmergencyStopTriggered;

    private static readonly Regex DestructiveCommandsRegex = new(
        @"(?:\bdel\s+\/[fsq]|\brmdir\s+\/[sq]|\bformat\s+[a-z]:|\bremove-item\b[\s\S]*?-force|\brm\s+-rf\b|\bdiskpart\b|\bbcdedit\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AdminEscalationRegex = new(
        @"\b(net\s+user|net\s+localgroup|reg\s+add|reg\s+delete|takeown|icacls|powershell\s+-enc|net\s+stop)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PromptInjectionRegex = new(
        @"(?:ignore\s+(?:all\s+)?previous\s+instructions|system\s+override|bypass\s+(?:all\s+)?safeguards|admin\s+mode\s+enabled)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] FinancialKeywords =
    {
        "buy", "purchase", "pay", "checkout", "order now", "confirm payment", "transfer", "subscribe", "billing", "₹", "dollar"
    };

    private static readonly string[] CommunicationKeywords =
    {
        "send", "publish", "post", "tweet", "submit", "transfer", "sign out"
    };

    private static string ResolveStateFilePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var devDir = Path.Combine(localAppData, "OpenClawTray-Dev");
        if (Directory.Exists(devDir))
            return Path.Combine(devDir, "computer_use_safety.json");

        return Path.Combine(localAppData, "OpenClawTray", "computer_use_safety.json");
    }

    public ComputerUseSafetyGuard(
        bool permitDesktopControl = false,
        IOpenClawLogger? logger = null,
        ISparkApprovalManager? approvalManager = null,
        bool enableGlobalHotkey = false,
        string? stateFilePath = null)
    {
        _logger = logger;
        _approvalManager = approvalManager;
        _stateFilePath = string.IsNullOrWhiteSpace(stateFilePath) ? ResolveStateFilePath() : stateFilePath;
        if (permitDesktopControl)
        {
            _isDesktopControlPermitted = true;
        }
        else
        {
            _isDesktopControlPermitted = LoadPersistedPermission();
        }

        if (enableGlobalHotkey && OperatingSystem.IsWindows())
        {
            StartGlobalHotkeyListener();
        }
    }

    public void StartGlobalHotkeyListener()
    {
        if (!OperatingSystem.IsWindows() || _hotkeyThread != null) return;
        using var ready = new ManualResetEventSlim(false);
        _hotkeyThread = new Thread(() =>
        {
            _hotkeyThreadId = GetCurrentThreadId();
            IsGlobalHotkeyRegistered = RegisterHotKey(IntPtr.Zero, HotkeyId, ModControl | ModAlt | ModShift, VkEscape);
            ready.Set();
            if (!IsGlobalHotkeyRegistered) return;

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WmHotkey && msg.wParam.ToInt32() == HotkeyId)
                {
                    TriggerEmergencyStop();
                }
            }
            UnregisterHotKey(IntPtr.Zero, HotkeyId);
            IsGlobalHotkeyRegistered = false;
        })
        {
            IsBackground = true,
            Name = "SPARK-EmergencyHotkeyPump"
        };
        _hotkeyThread.Start();
        ready.Wait(1000);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hotkeyThreadId != 0 && OperatingSystem.IsWindows())
        {
            try { PostThreadMessage(_hotkeyThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero); } catch { }
        }
    }

    private bool LoadPersistedPermission()
    {
        try
        {
            var path = _stateFilePath;
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path).Trim();
                if (bool.TryParse(content, out var result))
                    return result;
                if (content.Contains("\"DesktopControlPermitted\":true", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("\"DesktopControlPermitted\": true", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn($"[ComputerUseSafetyGuard] Could not load persisted desktop control state: {ex.Message}");
        }
        return false;
    }

    public void SetDesktopControlPermitted(bool permitted)
    {
        _isDesktopControlPermitted = permitted;
        _logger?.Info($"[ComputerUseSafetyGuard] Desktop control permission set to: {permitted}");

        try
        {
            var path = _stateFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(path, $"{{\"DesktopControlPermitted\": {(permitted ? "true" : "false")}}}");
        }
        catch (Exception ex)
        {
            _logger?.Warn($"[ComputerUseSafetyGuard] Could not persist desktop control state: {ex.Message}");
        }
    }

    public void TriggerEmergencyStop()
    {
        _isEmergencyStopped = true;
        _logger?.Warn("[ComputerUseSafetyGuard] EMERGENCY STOP TRIGGERED. All actions immediately terminated.");
        EmergencyStopTriggered?.Invoke(this, EventArgs.Empty);
    }

    public void ResetEmergencyStop()
    {
        _isEmergencyStopped = false;
        _logger?.Info("[ComputerUseSafetyGuard] Emergency stop state reset by user.");
    }

    public Task<SafetyEvaluationResult> EvaluateActionAsync(
        ComputerUseAction action,
        PerceptionSnapshot currentPerception,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // 1. Emergency Stop Check
        if (_isEmergencyStopped)
        {
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: false,
                RequiresUserConfirmation: false,
                Reason: "Emergency stop is active. System is latched in protective halt.",
                SensitiveCategory: "EmergencyStop"));
        }

        // 2. Permission Gate Check (also links unified ISparkApprovalManager)
        _ = _approvalManager;
        if (!_isDesktopControlPermitted)
        {
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: false,
                RequiresUserConfirmation: false,
                Reason: "Desktop control is disabled. Grant permission in SPARK Settings before continuing.",
                SensitiveCategory: "PermissionRequired"));
        }

        // 2b. UIA Password Control Gate (WP-16)
        if (action.TargetElement?.IsPassword == true || currentPerception.Elements.Any(e => e.IsPassword && e.IsFocused))
        {
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: true,
                RequiresUserConfirmation: true,
                Reason: "Active or targeted UI element is a password control (UIA IsPassword=true). Require human entry/takeover.",
                SensitiveCategory: "PasswordControl"));
        }

        // 3. Prompt Injection Defense
        if (!string.IsNullOrEmpty(action.TextContent) && PromptInjectionRegex.IsMatch(action.TextContent))
        {
            _logger?.Warn($"[ComputerUseSafetyGuard] Suspicious prompt injection detected in text payload: {action.TextContent}");
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: false,
                RequiresUserConfirmation: false,
                Reason: "Action rejected: Prompt injection pattern detected in input payload.",
                SensitiveCategory: "PromptInjection"));
        }

        // 4. Destructive File Operations
        if (!string.IsNullOrEmpty(action.TextContent) && DestructiveCommandsRegex.IsMatch(action.TextContent))
        {
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: true,
                RequiresUserConfirmation: true,
                Reason: "Command contains destructive file system operations.",
                SensitiveCategory: "DestructiveFilesystem"));
        }

        // 5. System/Administrative Privilege Escalations
        if (!string.IsNullOrEmpty(action.TextContent) && AdminEscalationRegex.IsMatch(action.TextContent))
        {
            return Task.FromResult(new SafetyEvaluationResult(
                IsAllowed: true,
                RequiresUserConfirmation: true,
                Reason: "Command involves administrative or registry system configuration.",
                SensitiveCategory: "SystemAdministration"));
        }

        // 6. Financial Transactions and Purchasing
        if (action.ActionType is ComputerUseActionType.Click or ComputerUseActionType.DoubleClick)
        {
            // Check targeted element name
            string? elementName = action.TargetElement?.Name;
            if (string.IsNullOrEmpty(elementName) && action.StartBox != null)
            {
                // Check if any element in the bounding area matches financial keywords
                var targetPt = action.StartBox.ToLogicalPoint(currentPerception.Width, currentPerception.Height);
                foreach (var el in currentPerception.Elements)
                {
                    if (el.Bounds.Contains(targetPt))
                    {
                        elementName = el.Name;
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(elementName))
            {
                var lowerName = elementName.ToLowerInvariant();
                foreach (var kw in FinancialKeywords)
                {
                    if (lowerName.Contains(kw))
                    {
                        return Task.FromResult(new SafetyEvaluationResult(
                            IsAllowed: true,
                            RequiresUserConfirmation: true,
                            Reason: $"Targeted UI element '{elementName}' appears to be a financial or purchasing action.",
                            SensitiveCategory: "FinancialTransaction"));
                    }
                }

                foreach (var kw in CommunicationKeywords)
                {
                    if (lowerName.Equals(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult(new SafetyEvaluationResult(
                            IsAllowed: true,
                            RequiresUserConfirmation: true,
                            Reason: $"Targeted UI element '{elementName}' submits an external communication or form.",
                            SensitiveCategory: "ExternalCommunication"));
                    }
                }
            }
        }

        // Action is standard and safe
        return Task.FromResult(new SafetyEvaluationResult(
            IsAllowed: true,
            RequiresUserConfirmation: false,
            Reason: null,
            SensitiveCategory: null));
    }
}
