using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared.Coding.Terminal;

/// <summary>
/// Thread-safe bounded 4 MiB VT terminal transcript ring buffer with ANSI stripping.
/// </summary>
public sealed class VtOutputRingBuffer
{
    public const int DefaultMaxBytes = 4 * 1024 * 1024; // 4 MiB

    private static readonly Regex CursorPositionRegex = new(
        @"\x1B\[\d+(?:;\d+)?[HfEF]",
        RegexOptions.Compiled);

    private static readonly Regex CursorForwardRegex = new(
        @"\x1B\[(\d*)C",
        RegexOptions.Compiled);

    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B(?:\[[0-9;?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)?|[PX^_][^\x1B]*\x1B\\|[@-Z\\-_])",
        RegexOptions.Compiled);

    private readonly object _lock = new();
    private readonly StringBuilder _buffer = new();
    private readonly int _maxChars;

    public VtOutputRingBuffer(int maxChars = DefaultMaxBytes)
    {
        _maxChars = maxChars > 0 ? maxChars : DefaultMaxBytes;
    }

    public int Length
    {
        get
        {
            lock (_lock) return _buffer.Length;
        }
    }

    public void Append(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        lock (_lock)
        {
            if (text.Length >= _maxChars)
            {
                _buffer.Clear();
                _buffer.Append(text.AsSpan(text.Length - _maxChars));
                return;
            }

            _buffer.Append(text);
            if (_buffer.Length > _maxChars)
            {
                var overflow = _buffer.Length - _maxChars;
                _buffer.Remove(0, overflow);
            }
        }
    }

    public string GetSubstringFrom(int startOffset, bool stripAnsi = true)
    {
        string raw;
        lock (_lock)
        {
            if (startOffset <= 0)
            {
                raw = _buffer.ToString();
            }
            else if (startOffset >= _buffer.Length)
            {
                return string.Empty;
            }
            else
            {
                raw = _buffer.ToString(startOffset, _buffer.Length - startOffset);
            }
        }

        return stripAnsi ? StripAnsi(raw) : raw;
    }

    public string GetSnapshot(bool stripAnsi = false)
    {
        string raw;
        lock (_lock)
        {
            raw = _buffer.ToString();
        }

        return stripAnsi ? StripAnsi(raw) : raw;
    }

    public string GetRecentOutput(int maxLines = 200, bool stripAnsi = true)
    {
        var content = GetSnapshot(stripAnsi);
        if (string.IsNullOrEmpty(content)) return string.Empty;
        if (maxLines <= 0) return string.Empty;

        var lines = content.Split('\n');
        if (lines.Length <= maxLines)
        {
            return content;
        }

        return string.Join("\n", lines.AsSpan(lines.Length - maxLines, maxLines));
    }

    public void Clear()
    {
        lock (_lock) _buffer.Clear();
    }

    /// <summary>
    /// Strips VT/ANSI escape sequences (CSI, OSC, DCS, single ESC) and normalizes CRLF.
    /// Converts ConPTY cursor-move/clear escapes into newlines/spaces so virtual screen renders cleanly.
    /// </summary>
    public static string StripAnsi(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var normalized = CursorPositionRegex.Replace(input, "\n");
        normalized = CursorForwardRegex.Replace(normalized, m =>
        {
            if (int.TryParse(m.Groups[1].Value, out var n) && n > 0 && n <= 80)
                return new string(' ', n);
            return " ";
        });
        var stripped = AnsiEscapeRegex.Replace(normalized, string.Empty);
        stripped = stripped.Replace("\r\n", "\n").Replace('\r', '\n');
        return stripped;
    }
}
