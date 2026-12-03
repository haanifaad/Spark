using System;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared.Audio.Voice;

/// <summary>
/// Sanitizes model replies before TTS synthesis: strips closed and trailing unclosed
/// &lt;think&gt; reasoning blocks and flattens markdown formatting so SPARK never reads
/// internal chain-of-thought or raw punctuation aloud.
/// </summary>
public static partial class SparkVoiceTextSanitizer
{
    [GeneratedRegex(@"<think\b[^>]*>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ClosedThinkRegex();

    [GeneratedRegex(@"<think\b[^>]*>[\s\S]*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnclosedThinkRegex();

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.Multiline)]
    private static partial Regex FencedCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"[*_#`~>|]+")]
    private static partial Regex MarkdownSymbolsRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    public static string StripThinkingBlocks(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var stripped = ClosedThinkRegex().Replace(text, " ");
        stripped = UnclosedThinkRegex().Replace(stripped, " ");
        return stripped.Trim();
    }

    public static string StripForSpeech(string? text)
    {
        var withoutThink = StripThinkingBlocks(text);
        if (string.IsNullOrWhiteSpace(withoutThink))
            return string.Empty;

        var s = FencedCodeRegex().Replace(withoutThink, " code snippet ");
        s = MarkdownLinkRegex().Replace(s, "$1");
        s = MarkdownSymbolsRegex().Replace(s, " ");
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        return s;
    }
}
