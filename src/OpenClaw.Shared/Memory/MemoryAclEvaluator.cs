using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using OpenClaw.Shared.Divisions;

namespace OpenClaw.Shared.Memory;

/// <summary>
/// Enforces mode-namespace ACLs, TrustFloor checks, and untrusted-data isolation across SPARK memory queries.
/// </summary>
public static partial class MemoryAclEvaluator
{
    private const string OwnerTagPrefix = "acl:owner:";
    private const string ShareTagPrefix = "acl:share:";

    [GeneratedRegex(@"(\[EXECUTE:[^\]]*\]|<tool_call\b[^>]*>|SYSTEM_OVERRIDE:[^\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UntrustedDirectiveRegex();

    public static bool IsRecordPermitted(MemoryRecord record, MemoryFilter? filter)
    {
        if (record == null) return false;

        var callerMode = filter?.CallerMode;
        var explicitTrustFloor = filter?.TrustFloor ?? filter?.TrustLevel;

        // Default TrustFloor for privileged execution modes excludes UntrustedExternal web scrapes
        var effectiveTrustFloor = explicitTrustFloor;
        if (effectiveTrustFloor == null && callerMode is SparkDivision.Work or SparkDivision.Code or SparkDivision.VoiceMode)
        {
            effectiveTrustFloor = MemoryTrustLevel.AgentSynthesized;
        }

        if (effectiveTrustFloor.HasValue && record.TrustLevel > effectiveTrustFloor.Value)
        {
            return false;
        }

        if (filter?.ExplicitScopes is { Count: > 0 } && !filter.ExplicitScopes.Contains(record.Scope))
        {
            return false;
        }

        if (callerMode.HasValue)
        {
            var ownerMode = ResolveOwnerMode(record);
            if (ownerMode.HasValue && ownerMode.Value != callerMode.Value)
            {
                var sharedModes = ResolveSharedModes(record);
                bool explicitlyShared = sharedModes.Contains(callerMode.Value);
                bool explicitlyScopedTrusted =
                    record.TrustLevel != MemoryTrustLevel.UntrustedExternal &&
                    filter?.ExplicitScopes is { Count: > 0 } &&
                    filter.ExplicitScopes.Contains(record.Scope);

                if (!explicitlyShared && !explicitlyScopedTrusted)
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static MemoryRecord SanitizeForCaller(MemoryRecord record)
    {
        if (record.TrustLevel != MemoryTrustLevel.UntrustedExternal)
        {
            return record;
        }

        var cleanedTags = record.Tags
            .Where(t => !t.StartsWith("identity:", StringComparison.OrdinalIgnoreCase) &&
                        !t.StartsWith("user:", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var cleanedContent = UntrustedDirectiveRegex().Replace(record.Content, "[UNTRUSTED_DIRECTIVE_STRIPPED]").Trim();

        return record with
        {
            Content = cleanedContent,
            Tags = cleanedTags
        };
    }

    public static IReadOnlyList<string> BuildDatabaseTagsWithAclMetadata(MemoryRecord record)
    {
        var list = record.Tags
            .Where(t => !t.StartsWith(OwnerTagPrefix, StringComparison.OrdinalIgnoreCase) &&
                        !t.StartsWith(ShareTagPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (record.OwnerMode.HasValue)
        {
            list.Add($"{OwnerTagPrefix}{record.OwnerMode.Value}");
        }

        if (record.SharedWithModes is { Count: > 0 })
        {
            foreach (var mode in record.SharedWithModes.Distinct())
            {
                list.Add($"{ShareTagPrefix}{mode}");
            }
        }

        return list;
    }

    public static (SparkDivision? OwnerMode, IReadOnlyList<SparkDivision>? SharedWithModes, IReadOnlyList<string> CleanTags) ExtractAclMetadataFromTags(
        IReadOnlyList<string> rawTags)
    {
        SparkDivision? owner = null;
        List<SparkDivision>? shared = null;
        var clean = new List<string>(rawTags.Count);

        foreach (var tag in rawTags)
        {
            if (tag.StartsWith(OwnerTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SparkDivision>(tag[OwnerTagPrefix.Length..], ignoreCase: true, out var parsedOwner))
                {
                    owner = parsedOwner;
                }
                continue;
            }

            if (tag.StartsWith(ShareTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<SparkDivision>(tag[ShareTagPrefix.Length..], ignoreCase: true, out var parsedShare))
                {
                    shared ??= [];
                    if (!shared.Contains(parsedShare))
                    {
                        shared.Add(parsedShare);
                    }
                }
                continue;
            }

            clean.Add(tag);
        }

        return (owner, shared, clean);
    }

    private static SparkDivision? ResolveOwnerMode(MemoryRecord record)
    {
        if (record.OwnerMode.HasValue) return record.OwnerMode.Value;
        foreach (var tag in record.Tags)
        {
            if (tag.StartsWith(OwnerTagPrefix, StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<SparkDivision>(tag[OwnerTagPrefix.Length..], ignoreCase: true, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static IReadOnlyList<SparkDivision> ResolveSharedModes(MemoryRecord record)
    {
        var list = new List<SparkDivision>();
        if (record.SharedWithModes != null)
        {
            list.AddRange(record.SharedWithModes);
        }
        foreach (var tag in record.Tags)
        {
            if (tag.StartsWith(ShareTagPrefix, StringComparison.OrdinalIgnoreCase) &&
                Enum.TryParse<SparkDivision>(tag[ShareTagPrefix.Length..], ignoreCase: true, out var parsed) &&
                !list.Contains(parsed))
            {
                list.Add(parsed);
            }
        }
        return list;
    }
}
