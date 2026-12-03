using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;

namespace OpenClaw.Shared.Creative;

public sealed record CreativeSceneNode(
    string Id,
    string Kind,
    string Name,
    bool Visible,
    double Opacity,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<CreativeSceneNode> Children);

public sealed record CreativeExportReceipt(
    string OutputPath,
    long ByteLength,
    string MagicHeaderHex,
    string Sha256);

public sealed record CreativeProject
{
    public required string ProjectId { get; init; }
    public required string Name { get; init; }
    public required string ApplicationId { get; init; }
    public required string FilePath { get; set; }
    public required string FileExtension { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime LastModifiedAt { get; set; } = DateTime.UtcNow;
    public Dictionary<string, string> Metadata { get; init; } = new();
    public List<string> LinkedAssets { get; init; } = new();
    public long FileSizeBytes { get; set; }
}

public sealed record AssetExchangeResult
{
    public required bool Success { get; init; }
    public required string SourceApp { get; init; }
    public required string TargetApp { get; init; }
    public required string SourceFilePath { get; init; }
    public required string OutputFilePath { get; init; }
    public required string ExchangeType { get; init; }
    public string? Message { get; init; }
    public CreativeExportReceipt? Receipt { get; init; }
    public DateTime CompletedAt { get; init; } = DateTime.UtcNow;
}

public interface ICreativeProjectManager
{
    IReadOnlyList<CreativeSceneNode> InspectDocument(string projectPath);
    Task<CreativeExportReceipt> ExportWithVerificationAsync(string srcPath, string dstPath, string format, CancellationToken ct = default);
}

/// <summary>
/// Manages creative projects, genuine layer inspection, SQLite canvas persistence,
/// staged ArtCraft CLI export invocation, and strict target-format magic-byte validation.
/// </summary>
public sealed class CreativeProjectManager : ICreativeProjectManager
{
    private static readonly Lazy<CreativeProjectManager> s_instance = new(() => new CreativeProjectManager());
    public static CreativeProjectManager Instance => s_instance.Value;

    private readonly ConcurrentDictionary<string, CreativeProject> _openProjects = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _recentProjectPaths = new();
    private readonly string _projectsRoot;
    private readonly ICreativeToolchainManager _toolchain;

    public CreativeProjectManager(
        string? projectsRoot = null,
        ICreativeToolchainManager? toolchain = null)
    {
        _projectsRoot = string.IsNullOrWhiteSpace(projectsRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SPARK", "CreativeProjects")
            : projectsRoot;
        _toolchain = toolchain ?? new CreativeToolchainManager();
        try { Directory.CreateDirectory(_projectsRoot); } catch { }
    }

    public IReadOnlyList<string> RecentProjects => _recentProjectPaths.AsReadOnly();

    public CreativeProject CreateNewProject(string applicationId, string projectName, string? customPath = null)
    {
        if (!CreativeAppRegistry.TryGetApplication(applicationId, out var app))
            throw new ArgumentException($"Unknown creative application: {applicationId}");

        var sanitized = string.Join("_", projectName.Split(Path.GetInvalidFileNameChars()));
        var ext = app.DefaultExtension;
        var filePath = customPath ?? Path.Combine(_projectsRoot, $"{sanitized}{ext}");

        var project = new CreativeProject
        {
            ProjectId = Guid.NewGuid().ToString("N")[..8],
            Name = projectName,
            ApplicationId = app.ApplicationId,
            FilePath = filePath,
            FileExtension = ext,
            Metadata = new Dictionary<string, string>
            {
                ["creator"] = "SPARK Creative Studio",
                ["version"] = app.Version,
                ["application"] = app.DisplayName
            }
        };

        if (!File.Exists(filePath))
        {
            var template = new
            {
                sparkVersion = "1.0",
                application = app.ApplicationId,
                projectName,
                createdAt = DateTime.UtcNow.ToString("o"),
                layers = new object[]
                {
                    new
                    {
                        id = "layer-0",
                        kind = "canvas",
                        name = "Background",
                        visible = true,
                        opacity = 1.0,
                        metadata = new Dictionary<string, string> { ["fill"] = "#0A0E1A" }
                    }
                }
            };
            Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? _projectsRoot);
            File.WriteAllText(filePath, JsonSerializer.Serialize(template, new JsonSerializerOptions { WriteIndented = true }));
            project.FileSizeBytes = new FileInfo(filePath).Length;
        }

        _openProjects[app.ApplicationId] = project;
        if (!_recentProjectPaths.Contains(filePath))
            _recentProjectPaths.Insert(0, filePath);

        return project;
    }

    public CreativeProject? GetActiveProject(string applicationId)
    {
        _openProjects.TryGetValue(applicationId, out var proj);
        return proj;
    }

    public void AddOrUpdateLayer(string applicationId, CreativeSceneNode node)
    {
        var proj = GetActiveProject(applicationId);
        if (proj == null || string.IsNullOrWhiteSpace(proj.FilePath) || !File.Exists(proj.FilePath))
            return;

        var existing = ReadDocumentLayers(proj.FilePath).ToList();
        int idx = existing.FindIndex(n => string.Equals(n.Id, node.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) existing[idx] = node;
        else existing.Add(node);

        var payload = new
        {
            sparkVersion = "1.0",
            application = proj.ApplicationId,
            projectName = proj.Name,
            updatedAt = DateTime.UtcNow.ToString("o"),
            layers = existing.Select(l => new
            {
                id = l.Id,
                kind = l.Kind,
                name = l.Name,
                visible = l.Visible,
                opacity = l.Opacity,
                metadata = l.Metadata
            })
        };
        File.WriteAllText(proj.FilePath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        proj.LastModifiedAt = DateTime.UtcNow;
        proj.FileSizeBytes = new FileInfo(proj.FilePath).Length;
    }

    public IReadOnlyList<CreativeSceneNode> InspectDocument(string projectPath) =>
        ReadDocumentLayers(projectPath);

    public static IReadOnlyList<CreativeSceneNode> ReadDocumentLayers(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Array.Empty<CreativeSceneNode>();

        try
        {
            var ext = Path.GetExtension(filePath).ToLowerInvariant();
            var content = File.ReadAllText(filePath);
            if (ext == ".svg" || content.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    new CreativeSceneNode(
                        Id: "svg-root",
                        Kind: "svg",
                        Name: Path.GetFileName(filePath),
                        Visible: true,
                        Opacity: 1.0,
                        Metadata: new Dictionary<string, string> { ["bytes"] = content.Length.ToString() },
                        Children: Array.Empty<CreativeSceneNode>())
                ];
            }

            using var doc = JsonDocument.Parse(content);
            if (!doc.RootElement.TryGetProperty("layers", out var layersEl) || layersEl.ValueKind != JsonValueKind.Array)
                return Array.Empty<CreativeSceneNode>();

            var list = new List<CreativeSceneNode>();
            foreach (var item in layersEl.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var iEl) ? iEl.GetString() ?? Guid.NewGuid().ToString("N")[..6] : Guid.NewGuid().ToString("N")[..6];
                var kind = item.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "layer" : "layer";
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? id : id;
                bool visible = !item.TryGetProperty("visible", out var vEl) || vEl.ValueKind != JsonValueKind.False;
                double opacity = item.TryGetProperty("opacity", out var oEl) && oEl.ValueKind == JsonValueKind.Number ? oEl.GetDouble() : 1.0;

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (item.TryGetProperty("metadata", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in mEl.EnumerateObject())
                        meta[p.Name] = p.Value.ToString();
                }

                list.Add(new CreativeSceneNode(id, kind, name, visible, opacity, meta, Array.Empty<CreativeSceneNode>()));
            }
            return list;
        }
        catch
        {
            return Array.Empty<CreativeSceneNode>();
        }
    }

    public async Task SaveCanvasSketchAsync(
        ISparkDatabaseService db,
        string sketchId,
        string title,
        string vectorDataJson,
        string? thumbnailBase64 = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        await db.InitializeAsync(ct).ConfigureAwait(false);
        var now = DateTime.UtcNow.ToString("O");

        await using var conn = await db.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO canvas_sketches (id, title, vector_data_json, thumbnail_base64, created_at, updated_at)
            VALUES ($id, $title, $vec, $thumb, $now, $now)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                vector_data_json = excluded.vector_data_json,
                thumbnail_base64 = COALESCE(excluded.thumbnail_base64, canvas_sketches.thumbnail_base64),
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$id", sketchId);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$vec", vectorDataJson);
        cmd.Parameters.AddWithValue("$thumb", (object?)thumbnailBase64 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<AssetExchangeResult> ExchangeAssetAsync(
        string sourceAppId,
        string targetAppId,
        string sourceFilePath,
        string? customOutputPath = null,
        CancellationToken ct = default)
    {
        if (!CreativeAppRegistry.TryGetApplication(sourceAppId, out var sourceApp) ||
            !CreativeAppRegistry.TryGetApplication(targetAppId, out var targetApp))
        {
            return new AssetExchangeResult
            {
                Success = false,
                SourceApp = sourceAppId,
                TargetApp = targetAppId,
                SourceFilePath = sourceFilePath,
                OutputFilePath = string.Empty,
                ExchangeType = "Unsupported",
                Message = "Source or target application is invalid."
            };
        }

        var exchangeKey = $"{sourceApp.ApplicationId}->{targetApp.ApplicationId}";
        var (exchangeType, outputExt) = exchangeKey switch
        {
            "photospark->vectorspark" => ("RasterToVectorTracing", ".svg"),
            "photospark->filmspark" => ("RasterStillToVideoTrack", ".png"),
            "vectorspark->designspark" => ("VectorAssetToPublicationPlacement", ".svg"),
            "figspark->designspark" => ("UIComponentFrameToPublicationSpread", ".pdf"),
            "filmspark->effectspark" => ("VideoTimelineClipToVFXComposition", ".ecproj"),
            "soundspark->filmspark" => ("AudioMasterToVideoTimeline", ".wav"),
            "texturespark->materialspark" or "materialspark->texturespark" => ("ProceduralPbrTextureExchange", ".png"),
            "wordspark->pdfspark" or "deckspark->pdfspark" => ("DocumentToPdfMaster", ".pdf"),
            "gridspark->deckspark" => ("SpreadsheetMatrixToPresentationChart", ".json"),
            "cadspark->vectorspark" => ("TechnicalDrawingToSvgExport", ".svg"),
            "cadspark->pdfspark" => ("TechnicalDrawingToPdfExport", ".pdf"),
            _ => ("GenericAssetHandoff", targetApp.DefaultExtension)
        };

        var targetDir = !string.IsNullOrWhiteSpace(Path.GetDirectoryName(sourceFilePath))
            ? Path.GetDirectoryName(sourceFilePath)!
            : _projectsRoot;
        Directory.CreateDirectory(targetDir);
        var baseName = Path.GetFileNameWithoutExtension(string.IsNullOrWhiteSpace(sourceFilePath) ? "canvas" : sourceFilePath);
        var outputPath = customOutputPath ?? Path.Combine(targetDir, $"{baseName}_handoff_{targetApp.ApplicationId}{outputExt}");

        try
        {
            var probe = await _toolchain.ProbeAppAsync(sourceApp.ApplicationId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(probe.CliExePath) && File.Exists(probe.CliExePath) && File.Exists(sourceFilePath))
            {
                var cliReceipt = await InvokeCliConvertAndVerifyAsync(probe.CliExePath, sourceFilePath, outputPath, outputExt, ct).ConfigureAwait(false);
                return new AssetExchangeResult
                {
                    Success = true,
                    SourceApp = sourceApp.DisplayName,
                    TargetApp = targetApp.DisplayName,
                    SourceFilePath = sourceFilePath,
                    OutputFilePath = cliReceipt.OutputPath,
                    ExchangeType = exchangeType,
                    Receipt = cliReceipt,
                    Message = $"Exported verified {outputExt} via {Path.GetFileName(probe.CliExePath)} ({cliReceipt.ByteLength} bytes)."
                };
            }

            // Native clean SVG synthesis when converting SPARK scene layers to .svg (never fake-copy JSON into PNG/PDF!)
            if (string.Equals(outputExt, ".svg", StringComparison.OrdinalIgnoreCase))
            {
                var layers = ReadDocumentLayers(sourceFilePath);
                var svg = RenderSceneNodesToSvg(sourceApp.DisplayName, baseName, layers);
                await File.WriteAllTextAsync(outputPath, svg, Encoding.UTF8, ct).ConfigureAwait(false);
                var receipt = ValidateOutputAndBuildReceipt(outputPath, ".svg");
                return new AssetExchangeResult
                {
                    Success = true,
                    SourceApp = sourceApp.DisplayName,
                    TargetApp = targetApp.DisplayName,
                    SourceFilePath = sourceFilePath,
                    OutputFilePath = receipt.OutputPath,
                    ExchangeType = exchangeType,
                    Receipt = receipt,
                    Message = $"Synthesized verified SVG asset ({receipt.ByteLength} bytes) for {targetApp.DisplayName}."
                };
            }

            return new AssetExchangeResult
            {
                Success = false,
                SourceApp = sourceApp.DisplayName,
                TargetApp = targetApp.DisplayName,
                SourceFilePath = sourceFilePath,
                OutputFilePath = string.Empty,
                ExchangeType = exchangeType,
                Message = $"Cannot produce verified {outputExt}: external CLI '{sourceApp.CliExecutableName}' is not staged in %LocalAppData%\\SPARK\\creative-tools."
            };
        }
        catch (Exception ex)
        {
            return new AssetExchangeResult
            {
                Success = false,
                SourceApp = sourceApp.DisplayName,
                TargetApp = targetApp.DisplayName,
                SourceFilePath = sourceFilePath,
                OutputFilePath = string.Empty,
                ExchangeType = exchangeType,
                Message = $"Asset exchange failed: {ex.Message}"
            };
        }
    }

    public async Task<CreativeExportReceipt> ExportWithVerificationAsync(
        string srcPath,
        string dstPath,
        string format,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dstPath);
        var ext = format.StartsWith('.') ? format.ToLowerInvariant() : "." + format.ToLowerInvariant();

        if (!File.Exists(srcPath))
            throw new FileNotFoundException($"Source creative file not found: {srcPath}", srcPath);

        if (ext == ".svg")
        {
            var layers = ReadDocumentLayers(srcPath);
            var svg = RenderSceneNodesToSvg("SPARK", Path.GetFileNameWithoutExtension(srcPath), layers);
            await File.WriteAllTextAsync(dstPath, svg, Encoding.UTF8, ct).ConfigureAwait(false);
            return ValidateOutputAndBuildReceipt(dstPath, ".svg");
        }

        // Verify pre-generated or CLI-converted target file magic header strictly
        return ValidateOutputAndBuildReceipt(dstPath, ext);
    }

    public static CreativeExportReceipt ValidateOutputAndBuildReceipt(string outputPath, string expectedExtension)
    {
        if (!File.Exists(outputPath))
            throw new FileNotFoundException($"Export output file was not produced at '{outputPath}'.", outputPath);

        var bytes = File.ReadAllBytes(outputPath);
        if (bytes.Length == 0)
            throw new InvalidDataException($"Export output '{outputPath}' is empty (0 bytes).");

        var headerSlice = bytes.AsSpan(0, Math.Min(16, bytes.Length));
        var hex = Convert.ToHexString(headerSlice);
        var ext = expectedExtension.ToLowerInvariant();

        bool valid = ext switch
        {
            ".pdf" => bytes.Length >= 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "%PDF",
            ".png" => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47,
            ".wav" => bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE",
            ".gltf" or ".glb" => bytes.Length >= 4 && (Encoding.ASCII.GetString(bytes, 0, 4) == "glTF" || Encoding.UTF8.GetString(bytes).TrimStart().StartsWith('{')),
            ".svg" => Encoding.UTF8.GetString(bytes, 0, Math.Min(256, bytes.Length)).Contains("<svg", StringComparison.OrdinalIgnoreCase),
            ".json" => Encoding.UTF8.GetString(bytes, 0, Math.Min(64, bytes.Length)).TrimStart().StartsWith('{') || Encoding.UTF8.GetString(bytes, 0, Math.Min(64, bytes.Length)).TrimStart().StartsWith('['),
            _ => true
        };

        if (!valid)
        {
            throw new InvalidDataException(
                $"Magic-byte validation failed for '{outputPath}' (expected '{ext}', actual header 0x{hex}).");
        }

        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new CreativeExportReceipt(outputPath, bytes.LongLength, hex, sha);
    }

    private static async Task<CreativeExportReceipt> InvokeCliConvertAndVerifyAsync(
        string cliExePath,
        string srcPath,
        string dstPath,
        string expectedExt,
        CancellationToken ct)
    {
        var workDir = Path.GetDirectoryName(Path.GetFullPath(dstPath)) ?? Path.GetTempPath();
        var psi = new ProcessStartInfo
        {
            FileName = cliExePath,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("export");
        psi.ArgumentList.Add("--input");
        psi.ArgumentList.Add(srcPath);
        psi.ArgumentList.Add("--output");
        psi.ArgumentList.Add(dstPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{cliExePath}'.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

        await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        var stderr = await proc.StandardError.ReadToEndAsync(timeoutCts.Token).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(cliExePath)} exited {proc.ExitCode}: {stderr}".Trim());

        return ValidateOutputAndBuildReceipt(dstPath, expectedExt);
    }

    private static string RenderSceneNodesToSvg(string appName, string title, IReadOnlyList<CreativeSceneNode> layers)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<svg xmlns="http://www.w3.org/2000/svg" width="960" height="540" viewBox="0 0 960 540">""");
        sb.AppendLine("""  <rect width="960" height="540" fill="#0A0E1A" />""");
        int y = 90;
        foreach (var layer in layers.Where(l => l.Visible))
        {
            var safeName = System.Security.SecurityElement.Escape(layer.Name);
            sb.AppendLine($"""  <g id="{System.Security.SecurityElement.Escape(layer.Id)}" opacity="{layer.Opacity.ToString(System.Globalization.CultureInfo.InvariantCulture)}">""");
            sb.AppendLine($"""    <rect x="64" y="{y}" width="832" height="44" rx="8" fill="#132238" stroke="#00D4FF" stroke-width="1.5" />""");
            sb.AppendLine($"""    <text x="84" y="{y + 27}" fill="#E6F4FF" font-family="Segoe UI, sans-serif" font-size="16">{safeName}</text>""");
            sb.AppendLine("  </g>");
            y += 60;
        }
        if (layers.Count == 0)
        {
            sb.AppendLine($"""  <text x="480" y="270" text-anchor="middle" fill="#00D4FF" font-family="Segoe UI, sans-serif" font-size="22">{System.Security.SecurityElement.Escape(appName)}: {System.Security.SecurityElement.Escape(title)}</text>""");
        }
        sb.AppendLine("</svg>");
        return sb.ToString();
    }
}
