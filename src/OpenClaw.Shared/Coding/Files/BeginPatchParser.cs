using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenClaw.Shared.Coding.Files;

public enum PatchOperationKind
{
    AddFile,
    UpdateFile,
    DeleteFile,
    MoveFile
}

public sealed record CodingPatchHunk(
    string? ContextAnchor,
    IReadOnlyList<string> Lines);

public sealed record CodingPatchOperation(
    PatchOperationKind Kind,
    string FilePath,
    string? MoveToPath = null,
    IReadOnlyList<CodingPatchHunk>? Hunks = null,
    string? NewFileContent = null);

/// <summary>
/// Parses OpenCode / Codex "*** Begin Patch" multi-file envelopes supporting:
/// "*** Add File:", "*** Update File:", "*** Delete File:", "*** Move to:", and "@@" context hunks.
/// </summary>
public static class BeginPatchParser
{
    public const string BeginMarker = "*** Begin Patch";
    public const string EndMarker = "*** End Patch";

    public static IReadOnlyList<CodingPatchOperation> Parse(string patchText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patchText);

        var rawLines = patchText.Replace("\r\n", "\n").Split('\n');
        int startIdx = -1;
        int endIdx = rawLines.Length;

        for (int i = 0; i < rawLines.Length; i++)
        {
            if (rawLines[i].Trim().Equals(BeginMarker, StringComparison.Ordinal))
            {
                startIdx = i + 1;
                break;
            }
        }

        if (startIdx < 0)
            throw new FormatException("Patch text must start with '*** Begin Patch'.");

        for (int i = startIdx; i < rawLines.Length; i++)
        {
            if (rawLines[i].Trim().Equals(EndMarker, StringComparison.Ordinal))
            {
                endIdx = i;
                break;
            }
        }

        if (endIdx >= rawLines.Length)
            throw new FormatException("Patch text must terminate with '*** End Patch'.");

        var ops = new List<CodingPatchOperation>();
        int idx = startIdx;

        while (idx < endIdx)
        {
            var line = rawLines[idx];

            if (line.StartsWith("*** Add File:", StringComparison.Ordinal))
            {
                var path = line["*** Add File:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(path))
                    throw new FormatException("Empty path after '*** Add File:'.");

                idx++;
                var addedLines = new List<string>();
                while (idx < endIdx && !IsFileDirective(rawLines[idx]))
                {
                    var bodyLine = rawLines[idx];
                    if (bodyLine.StartsWith('+'))
                        addedLines.Add(bodyLine[1..]);
                    else if (!string.IsNullOrEmpty(bodyLine))
                        addedLines.Add(bodyLine);
                    idx++;
                }
                ops.Add(new CodingPatchOperation(
                    PatchOperationKind.AddFile,
                    path,
                    NewFileContent: string.Join("\n", addedLines)));
                continue;
            }

            if (line.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                var path = line["*** Delete File:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(path))
                    throw new FormatException("Empty path after '*** Delete File:'.");
                ops.Add(new CodingPatchOperation(PatchOperationKind.DeleteFile, path));
                idx++;
                continue;
            }

            if (line.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                var path = line["*** Update File:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(path))
                    throw new FormatException("Empty path after '*** Update File:'.");

                idx++;
                string? moveTo = null;
                if (idx < endIdx && rawLines[idx].StartsWith("*** Move to:", StringComparison.Ordinal))
                {
                    moveTo = rawLines[idx]["*** Move to:".Length..].Trim();
                    idx++;
                }

                var hunks = new List<CodingPatchHunk>();
                string? currentAnchor = null;
                List<string>? currentHunkLines = null;

                while (idx < endIdx && !IsFileDirective(rawLines[idx]))
                {
                    var bodyLine = rawLines[idx];
                    if (bodyLine.StartsWith("@@", StringComparison.Ordinal))
                    {
                        if (currentHunkLines != null && currentHunkLines.Count > 0)
                        {
                            hunks.Add(new CodingPatchHunk(currentAnchor, currentHunkLines));
                        }
                        currentAnchor = bodyLine[2..].Trim();
                        currentHunkLines = new List<string>();
                    }
                    else if (bodyLine.StartsWith('+') || bodyLine.StartsWith('-') || bodyLine.StartsWith(' '))
                    {
                        currentHunkLines ??= new List<string>();
                        currentHunkLines.Add(bodyLine);
                    }
                    else if (bodyLine.Equals("*** End of File", StringComparison.Ordinal))
                    {
                        // EOF marker ignored cleanly
                    }
                    idx++;
                }

                if (currentHunkLines != null && currentHunkLines.Count > 0)
                {
                    hunks.Add(new CodingPatchHunk(currentAnchor, currentHunkLines));
                }

                var kind = !string.IsNullOrWhiteSpace(moveTo) && hunks.Count == 0
                    ? PatchOperationKind.MoveFile
                    : PatchOperationKind.UpdateFile;

                ops.Add(new CodingPatchOperation(kind, path, moveTo, hunks));
                continue;
            }

            idx++;
        }

        if (ops.Count == 0)
            throw new FormatException("Patch envelope contained no file operations.");

        return ops;
    }

    private static bool IsFileDirective(string line) =>
        line.StartsWith("*** Add File:", StringComparison.Ordinal) ||
        line.StartsWith("*** Update File:", StringComparison.Ordinal) ||
        line.StartsWith("*** Delete File:", StringComparison.Ordinal) ||
        line.Trim().Equals(EndMarker, StringComparison.Ordinal);

    /// <summary>
    /// Applies structured hunks cleanly against original text content.
    /// </summary>
    public static string ApplyHunks(string originalContent, IReadOnlyList<CodingPatchHunk> hunks)
    {
        if (hunks == null || hunks.Count == 0)
            return originalContent;

        var useCrlf = originalContent.Contains("\r\n");
        var lines = originalContent.Replace("\r\n", "\n").Split('\n').ToList();
        int searchStart = 0;

        foreach (var hunk in hunks)
        {
            var oldSeq = new List<string>();
            var newSeq = new List<string>();

            foreach (var raw in hunk.Lines)
            {
                if (raw.StartsWith('-'))
                {
                    oldSeq.Add(raw[1..]);
                }
                else if (raw.StartsWith('+'))
                {
                    newSeq.Add(raw[1..]);
                }
                else if (raw.StartsWith(' '))
                {
                    var ctx = raw[1..];
                    oldSeq.Add(ctx);
                    newSeq.Add(ctx);
                }
            }

            if (oldSeq.Count == 0)
            {
                // Pure insertion: seek anchor if specified, otherwise append
                int insertAt = lines.Count;
                if (!string.IsNullOrWhiteSpace(hunk.ContextAnchor))
                {
                    for (int i = searchStart; i < lines.Count; i++)
                    {
                        if (lines[i].Contains(hunk.ContextAnchor, StringComparison.Ordinal))
                        {
                            insertAt = i + 1;
                            break;
                        }
                    }
                }
                lines.InsertRange(insertAt, newSeq);
                searchStart = insertAt + newSeq.Count;
                continue;
            }

            int matchIdx = FindSequenceIndex(lines, oldSeq, searchStart, exact: true);
            if (matchIdx < 0)
            {
                // Fall back to trimmed whitespace tolerance
                matchIdx = FindSequenceIndex(lines, oldSeq, searchStart, exact: false);
            }
            if (matchIdx < 0 && searchStart > 0)
            {
                // Allow searching from start of file if hunk order differs slightly
                matchIdx = FindSequenceIndex(lines, oldSeq, 0, exact: true);
                if (matchIdx < 0)
                    matchIdx = FindSequenceIndex(lines, oldSeq, 0, exact: false);
            }

            if (matchIdx < 0)
            {
                throw new InvalidOperationException(
                    $"Failed to match patch hunk{(string.IsNullOrEmpty(hunk.ContextAnchor) ? "" : $" near '{hunk.ContextAnchor}'")}. Expected:\n{string.Join("\n", oldSeq.Take(6))}");
            }

            lines.RemoveRange(matchIdx, oldSeq.Count);
            lines.InsertRange(matchIdx, newSeq);
            searchStart = matchIdx + newSeq.Count;
        }

        var result = string.Join("\n", lines);
        return useCrlf ? result.Replace("\n", "\r\n") : result;
    }

    private static int FindSequenceIndex(List<string> haystack, List<string> needle, int startIdx, bool exact)
    {
        if (needle.Count == 0 || needle.Count > haystack.Count) return -1;
        for (int i = Math.Max(0, startIdx); i <= haystack.Count - needle.Count; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Count; j++)
            {
                var h = haystack[i + j];
                var n = needle[j];
                if (exact ? !string.Equals(h, n, StringComparison.Ordinal)
                          : !string.Equals(h.Trim(), n.Trim(), StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match) return i;
        }
        return -1;
    }
}
