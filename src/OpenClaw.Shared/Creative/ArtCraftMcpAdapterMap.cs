using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace OpenClaw.Shared.Creative;

public enum ArtCraftControlTransport
{
    Bridge,
    Connect,
    Attach,
    HeadlessMcpOnly,
    CliRefusesConnect
}

public sealed record ArtCraftAppAdapterSpec(
    string SparkAppId,
    string CrateName,
    ArtCraftControlTransport Transport,
    int? DefaultControlPort,
    bool SupportsAutomationRootFlags,
    bool RequiresBothRootFlags,
    string? RequiredTokenEnvVar,
    bool RequiresOutOfProcessIsolation,
    bool SupportsControlTcp,
    bool SupportsWebWasm,
    string? SpecialNotes = null);

/// <summary>
/// Per-app ArtCraft CLI/MCP/Control adapter map verified directly against ArtCraft crate behaviors
/// (`--bridge` vs `--connect`, `--attach`, port allocation, token env/files, and root-flag support).
/// </summary>
public static class ArtCraftMcpAdapterMap
{
    private static readonly ImmutableDictionary<string, ArtCraftAppAdapterSpec> s_map;

    static ArtCraftMcpAdapterMap()
    {
        var entries = new[]
        {
            new ArtCraftAppAdapterSpec("photospark", "photocraft", ArtCraftControlTransport.Bridge, null, true, false, null, false, true, true, "HMAC-SHA256 auth.challenge + --control-token-file"),
            new ArtCraftAppAdapterSpec("materialspark", "materialcraft", ArtCraftControlTransport.Bridge, null, true, false, null, false, true, false, "Token/file auth on --bridge"),
            new ArtCraftAppAdapterSpec("texturespark", "texturecraft", ArtCraftControlTransport.Bridge, null, true, false, null, false, true, false, "Token/file auth on --bridge"),
            new ArtCraftAppAdapterSpec("anispark", "anicraft", ArtCraftControlTransport.Bridge, null, true, true, null, false, true, true, "Mandatory --automation-read-root & --automation-write-root; AniCraft/control.json token"),
            new ArtCraftAppAdapterSpec("effectspark", "effectcraft", ArtCraftControlTransport.Bridge, 9877, true, false, null, false, true, false, "Disables run_script/ui_* when automation roots are active"),
            new ArtCraftAppAdapterSpec("filmspark", "filmcraft", ArtCraftControlTransport.Bridge, 9876, false, false, "FILMCRAFT_CONTROL_TOKEN", false, true, false, "Requires 64-hex FILMCRAFT_CONTROL_TOKEN; zero --automation-*-root flags"),
            new ArtCraftAppAdapterSpec("lightspark", "lightcraft", ArtCraftControlTransport.Connect, 7980, false, false, null, false, true, true, "Connects on port 7980; no root flags"),
            new ArtCraftAppAdapterSpec("vectorspark", "vectorcraft", ArtCraftControlTransport.Connect, 7979, true, false, null, false, true, true, "Supports automation roots on --connect"),
            new ArtCraftAppAdapterSpec("designspark", "designcraft", ArtCraftControlTransport.Connect, null, false, false, null, false, true, false, "CSRF JSON guard; --automation-*-root conflicts with --connect"),
            new ArtCraftAppAdapterSpec("deckspark", "deckcraft", ArtCraftControlTransport.Connect, null, false, false, null, false, true, false, "--automation-*-root conflicts with --connect"),
            new ArtCraftAppAdapterSpec("gridspark", "gridcraft", ArtCraftControlTransport.Connect, null, false, false, null, false, true, false, "Lacks --automation-*-root; desktop uses auth line; use native CLI instead of Python sandbox on Windows"),
            new ArtCraftAppAdapterSpec("cadspark", "cadcraft", ArtCraftControlTransport.Connect, null, true, false, null, false, true, false, "Token file auth on --connect"),
            new ArtCraftAppAdapterSpec("soundspark", "soundcraft", ArtCraftControlTransport.Connect, 0, true, false, null, true, true, false, "Uses '--control 0 --no-audio' reading SOUNDCRAFT_CONTROL_PORT stderr; mandatory out-of-proc"),
            new ArtCraftAppAdapterSpec("figspark", "figcraft", ArtCraftControlTransport.Attach, null, true, false, null, false, true, false, "Uses --attach <port>"),
            new ArtCraftAppAdapterSpec("pdfspark", "pdfcraft", ArtCraftControlTransport.HeadlessMcpOnly, null, true, false, null, false, false, true, "mcp is strictly headless; UI automation via 'pdfcraft-cli ui --control <file>'"),
            new ArtCraftAppAdapterSpec("wordspark", "wordcraft", ArtCraftControlTransport.CliRefusesConnect, null, true, true, null, false, false, false, "wordcraft-cli mcp refuses --connect; requires both --automation-read-root & --automation-write-root")
        };

        var dict = new Dictionary<string, ArtCraftAppAdapterSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries) dict[e.SparkAppId] = e;
        s_map = dict.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public static IEnumerable<ArtCraftAppAdapterSpec> All => s_map.Values;

    public static ArtCraftAppAdapterSpec GetAdapter(string sparkAppId)
    {
        if (s_map.TryGetValue(sparkAppId, out var spec)) return spec;
        throw new KeyNotFoundException($"No ArtCraft MCP adapter mapped for '{sparkAppId}'.");
    }

    public static IReadOnlyList<string> BuildMcpArguments(
        string sparkAppId,
        string? workspaceDir,
        int? controlPort = null)
    {
        var spec = GetAdapter(sparkAppId);
        var args = new List<string> { "mcp" };

        if (spec.SupportsAutomationRootFlags && !string.IsNullOrWhiteSpace(workspaceDir))
        {
            args.Add("--automation-read-root");
            args.Add(workspaceDir);
            args.Add("--automation-write-root");
            args.Add(workspaceDir);
        }

        if (controlPort.HasValue && spec.Transport != ArtCraftControlTransport.HeadlessMcpOnly &&
            spec.Transport != ArtCraftControlTransport.CliRefusesConnect)
        {
            var flag = spec.Transport switch
            {
                ArtCraftControlTransport.Bridge => "--bridge",
                ArtCraftControlTransport.Attach => "--attach",
                _ => "--connect"
            };
            args.Add(flag);
            args.Add(controlPort.Value.ToString());
        }

        return args;
    }
}
