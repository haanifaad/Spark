using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Tools.Mcp;

namespace OpenClaw.Shared.Coding.ReverseEngineering;

/// <summary>
/// Read-only Clean-Room Reverse Engineering Engine.
/// Uses System.Reflection.Metadata (<see cref="PEReader"/> / <see cref="MetadataReader"/>) and binary header parsers
/// — NEVER calls Assembly.LoadFrom — guaranteeing zero arbitrary code execution on untrusted binaries.
/// </summary>
public sealed class ReaEngine
{
    private const int MaxAsarHeaderBytes = 16 * 1024 * 1024;
    private readonly ISparkMcpManager? _mcpManager;

    public event EventHandler<ReaInspectionResult>? TargetInspected;

    public ReaEngine(ISparkMcpManager? mcpManager = null)
    {
        _mcpManager = mcpManager;
    }

    public Task<ReaInspectionResult> InspectTargetAsync(
        string targetPath,
        Func<string, Task<string>>? modelGenerator = null,
        CancellationToken ct = default) =>
        InspectTargetAsync(targetPath, ReaExternalBridgeMode.BuiltInReadOnly, modelGenerator, ct);

    public async Task<ReaInspectionResult> InspectTargetAsync(
        string targetPath,
        ReaExternalBridgeMode bridgeMode,
        Func<string, Task<string>>? modelGenerator = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));

        var fullPath = Path.GetFullPath(targetPath);
        var category = ClassifyTargetCategory(fullPath);

        var result = new ReaInspectionResult
        {
            TargetName = Path.GetFileName(fullPath),
            TargetPath = fullPath,
            Category = category,
            ExternalBridgeMode = bridgeMode
        };

        if (File.Exists(fullPath))
        {
            switch (category)
            {
                case TargetCategory.NetAssembly:
                    InspectPeOrNetAssemblyReadOnly(fullPath, result);
                    break;
                case TargetCategory.ElectronAsar:
                    InspectAsarArchiveReadOnly(fullPath, result);
                    break;
                case TargetCategory.AndroidApk:
                    InspectAndroidApkReadOnly(fullPath, result);
                    break;
                case TargetCategory.WebApplication:
                    await InspectJavaScriptBundleAsync(fullPath, result, ct).ConfigureAwait(false);
                    break;
                default:
                    InspectPeOrNetAssemblyReadOnly(fullPath, result);
                    break;
            }
        }
        else if (Directory.Exists(fullPath))
        {
            InspectDirectoryTree(fullPath, result);
        }

        if (bridgeMode != ReaExternalBridgeMode.BuiltInReadOnly)
        {
            await AttachExternalMcpBridgeEvidenceAsync(bridgeMode, fullPath, result, ct).ConfigureAwait(false);
        }

        if (modelGenerator != null && result.Evidence.Count > 0)
        {
            try
            {
                var summary = await modelGenerator(
                    $"Summarize architectural boundaries cleanly for '{result.TargetName}' ({result.Category}) based on {result.Evidence.Count} read-only metadata findings.")
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    result.Evidence.Add(new ReaEvidenceRecord
                    {
                        Id = "EVID-AI-SYNTH",
                        Target = result.TargetName,
                        Category = "Architecture Synthesis",
                        Confidence = "Medium",
                        Summary = summary.Trim()
                    });
                }
            }
            catch { }
        }

        result.CleanRoomSpecification = GenerateCleanRoomSpecification(result);
        TargetInspected?.Invoke(this, result);

        return result;
    }

    private static TargetCategory ClassifyTargetCategory(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".dll" => TargetCategory.NetAssembly,
            ".asar" => TargetCategory.ElectronAsar,
            ".apk" => TargetCategory.AndroidApk,
            ".js" or ".mjs" or ".ts" or ".html" => TargetCategory.WebApplication,
            _ => File.Exists(path) ? TargetCategory.NativeBinary : TargetCategory.WebApplication
        };
    }

    private static void InspectPeOrNetAssemblyReadOnly(string filePath, ReaInspectionResult result)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < 64)
            {
                result.Evidence.Add(new ReaEvidenceRecord
                {
                    Id = "EVID-PE-TRUNC",
                    Target = result.TargetName,
                    Category = "PE Header Analysis",
                    Confidence = "Low",
                    Summary = $"File truncated ({stream.Length} bytes); not a valid Portable Executable."
                });
                return;
            }

            using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = peReader.PEHeaders;
            if (headers?.CoffHeader == null)
            {
                InspectRawBinarySignature(stream, result);
                return;
            }

            var machine = headers.CoffHeader.Machine;
            result.Architecture = machine switch
            {
                Machine.Amd64 => "x64",
                Machine.I386 => "x86",
                Machine.Arm64 => "ARM64",
                _ => machine.ToString()
            };

            var sections = headers.SectionHeaders
                .Select(s => $"{s.Name} (VA=0x{s.VirtualAddress:X}, RawSize={s.SizeOfRawData})")
                .ToList();

            var peSummary = $"PE32{(headers.PEHeader?.Magic == PEMagic.PE32Plus ? "+" : "")} | Machine={machine} | Sections=[{string.Join(", ", sections.Take(8))}]";
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-PE-01",
                Target = result.TargetName,
                Category = "PE Header Analysis",
                Confidence = "High",
                Summary = peSummary,
                AssemblyDisassembly = string.Join("\n", sections),
                Limitations = "Static IMAGE_NT_HEADERS inspection via PEReader; binary was not mapped or executed."
            });

            if (peReader.HasMetadata)
            {
                var md = peReader.GetMetadataReader();
                var asmDef = md.GetAssemblyDefinition();
                var asmName = md.GetString(asmDef.Name);
                var refs = md.AssemblyReferences
                    .Select(h => md.GetAssemblyReference(h))
                    .Select(r => $"{md.GetString(r.Name)} v{r.Version}")
                    .Distinct()
                    .ToList();

                var publicTypes = new List<string>();
                foreach (var handle in md.TypeDefinitions)
                {
                    var td = md.GetTypeDefinition(handle);
                    var vis = td.Attributes & TypeAttributes.VisibilityMask;
                    if (vis is TypeAttributes.Public or TypeAttributes.NestedPublic)
                    {
                        var ns = md.GetString(td.Namespace);
                        var name = md.GetString(td.Name);
                        publicTypes.Add(string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}");
                    }
                }

                result.ExtractedLibraries = refs;
                result.Evidence.Add(new ReaEvidenceRecord
                {
                    Id = "EVID-NET-01",
                    Target = result.TargetName,
                    Category = "Assembly Metadata",
                    Confidence = "High",
                    Summary = $"Read-only MetadataReader inspected '{asmName}' v{asmDef.Version}: {publicTypes.Count} public type(s), {refs.Count} assembly reference(s).",
                    CodeSnippet = string.Join("\n", publicTypes.Take(20).Select(t => $"public type {t};")),
                    CallingXrefs = refs.Take(15).ToList(),
                    Limitations = "Parsed raw ECMA-335 metadata tables via PEReader/MetadataReader; static constructors (.cctor) never loaded or executed."
                });
            }
        }
        catch (BadImageFormatException ex)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-PE-ERR",
                Target = result.TargetName,
                Category = "Binary Header",
                Confidence = "Low",
                Summary = $"Invalid/non-PE image structure: {ex.Message}"
            });
        }
        catch (Exception ex)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-PE-ERR",
                Target = result.TargetName,
                Category = "Binary Header",
                Confidence = "Low",
                Summary = $"Read-only header inspection notice: {ex.Message}"
            });
        }
    }

    private static void InspectRawBinarySignature(FileStream stream, ReaInspectionResult result)
    {
        stream.Position = 0;
        var buf = new byte[Math.Min(16, (int)stream.Length)];
        _ = stream.Read(buf, 0, buf.Length);
        var hex = BitConverter.ToString(buf).Replace("-", " ");
        result.Evidence.Add(new ReaEvidenceRecord
        {
            Id = "EVID-BIN-01",
            Target = result.TargetName,
            Category = "Binary Signature",
            Confidence = "Medium",
            Summary = $"Non-PE raw binary file ({stream.Length} bytes).",
            AssemblyDisassembly = hex
        });
    }

    private static void InspectAsarArchiveReadOnly(string filePath, ReaInspectionResult result)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 16)
            {
                result.Evidence.Add(new ReaEvidenceRecord
                {
                    Id = "EVID-ASAR-ERR",
                    Target = result.TargetName,
                    Category = "Electron Bundle",
                    Confidence = "Low",
                    Summary = $"Corrupted ASAR header: file size ({fs.Length} bytes) is smaller than 16-byte Chromium Pickle header."
                });
                return;
            }

            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            var sizePickleSize = br.ReadUInt32();     // Expected 4
            var headerSize = br.ReadUInt32();         // Outer pickle payload length
            var headerInternalSize = br.ReadUInt32(); // Expected headerSize - 4
            var jsonByteLen = br.ReadUInt32();        // Length of UTF-8 JSON header string

            if (sizePickleSize != 4 ||
                jsonByteLen == 0 ||
                jsonByteLen > MaxAsarHeaderBytes ||
                headerSize > MaxAsarHeaderBytes ||
                16L + jsonByteLen > fs.Length)
            {
                result.Evidence.Add(new ReaEvidenceRecord
                {
                    Id = "EVID-ASAR-ERR",
                    Target = result.TargetName,
                    Category = "Electron Bundle",
                    Confidence = "Low",
                    Summary = $"Malformed ASAR Chromium Pickle header (pickleSize={sizePickleSize}, headerSize={headerSize}, inner={headerInternalSize}, jsonLen={jsonByteLen}, fileLen={fs.Length})."
                });
                return;
            }

            var jsonBytes = br.ReadBytes((int)jsonByteLen);
            var manifestJson = Encoding.UTF8.GetString(jsonBytes);
            var doc = JsonNode.Parse(manifestJson);
            var topEntries = new List<string>();
            int totalFiles = 0;

            void WalkAsarTree(JsonObject? node, string prefix)
            {
                if (node == null) return;
                if (node["files"] is JsonObject filesObj)
                {
                    foreach (var kv in filesObj)
                    {
                        var childPath = string.IsNullOrEmpty(prefix) ? kv.Key : $"{prefix}/{kv.Key}";
                        if (kv.Value is JsonObject childObj)
                        {
                            if (childObj["files"] != null)
                            {
                                WalkAsarTree(childObj, childPath);
                            }
                            else
                            {
                                totalFiles++;
                                if (topEntries.Count < 25)
                                {
                                    var size = childObj["size"]?.ToString() ?? "?";
                                    topEntries.Add($"{childPath} ({size} bytes)");
                                }
                            }
                        }
                    }
                }
            }

            WalkAsarTree(doc?.AsObject(), string.Empty);

            result.ExtractedLibraries = topEntries;
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-ASAR-01",
                Target = result.TargetName,
                Category = "Electron Bundle",
                Confidence = "High",
                Summary = $"Parsed genuine ASAR Chromium Pickle manifest ({jsonByteLen} byte header, {totalFiles} packaged file(s)).",
                CodeSnippet = manifestJson.Length > 600 ? manifestJson[..600] + "\n..." : manifestJson,
                CallingXrefs = topEntries,
                Limitations = "Header manifest read-only; packed file payloads were not extracted to disk."
            });
        }
        catch (Exception ex)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-ASAR-ERR",
                Target = result.TargetName,
                Category = "Electron Bundle",
                Confidence = "Low",
                Summary = $"ASAR read error: {ex.Message}"
            });
        }
    }

    private static void InspectAndroidApkReadOnly(string filePath, ReaInspectionResult result)
    {
        try
        {
            using var zip = ZipFile.OpenRead(filePath);
            var hasManifest = zip.GetEntry("AndroidManifest.xml") != null;
            var dexEntries = zip.Entries.Where(e => e.Name.EndsWith(".dex", StringComparison.OrdinalIgnoreCase)).ToList();

            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-APK-01",
                Target = result.TargetName,
                Category = "Android Package",
                Confidence = "High",
                Summary = $"Android APK archive inspected: AndroidManifest.xml={(hasManifest ? "Present" : "Missing")}, {dexEntries.Count} .dex file(s).",
                CallingXrefs = dexEntries.Select(d => d.FullName).ToList(),
                Limitations = "Binary AXML decoding and DEX bytecode lifting require JADX/APKTool bridge."
            });
        }
        catch (Exception ex)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-APK-ERR",
                Target = result.TargetName,
                Category = "Package Archive",
                Confidence = "Low",
                Summary = $"APK read notice: {ex.Message}"
            });
        }
    }

    private static async Task InspectJavaScriptBundleAsync(string filePath, ReaInspectionResult result, CancellationToken ct)
    {
        try
        {
            var content = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
            var apiMatches = Regex.Matches(content, @"(?:fetch|axios\.(?:get|post|put|delete))\(['""]([^'""]+)['""]");
            var endpoints = apiMatches.Select(m => m.Groups[1].Value).Distinct().Take(30).ToList();

            result.DiscoveredEndpoints = endpoints;
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-JS-01",
                Target = result.TargetName,
                Category = "API Surface",
                Confidence = "High",
                Summary = $"Extracted {endpoints.Count} static HTTP/fetch endpoint literals from JavaScript/Web bundle.",
                CodeSnippet = string.Join("\n", endpoints.Select(e => $"fetch(\"{e}\")")),
                Limitations = "Dynamically constructed URLs require runtime observation."
            });
        }
        catch (Exception ex)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-JS-ERR",
                Target = result.TargetName,
                Category = "Bundle Extraction",
                Confidence = "Low",
                Summary = $"JS bundle read notice: {ex.Message}"
            });
        }
    }

    private static void InspectDirectoryTree(string dirPath, ReaInspectionResult result)
    {
        var packageJson = Path.Combine(dirPath, "package.json");
        if (File.Exists(packageJson))
        {
            var content = File.ReadAllText(packageJson);
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-DIR-PKG",
                Target = result.TargetName,
                Category = "Project Manifest",
                Confidence = "High",
                Summary = "Discovered Node.js / Web package manifest.",
                CodeSnippet = content.Length > 400 ? content[..400] + "\n..." : content
            });
        }
    }

    private async Task AttachExternalMcpBridgeEvidenceAsync(
        ReaExternalBridgeMode mode,
        string targetPath,
        ReaInspectionResult result,
        CancellationToken ct)
    {
        var serverId = mode == ReaExternalBridgeMode.CraftAnythingMcp ? "craft-anything" : "rea-agents";
        if (_mcpManager == null)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-MCP-UNCONFIGURED",
                Target = result.TargetName,
                Category = "External MCP Bridge",
                Confidence = "Low",
                Summary = $"MCP bridge '{mode}' requested, but ISparkMcpManager is not attached."
            });
            return;
        }

        var status = await _mcpManager.GetServerStatusAsync(serverId, ct).ConfigureAwait(false);
        if (status == null || !status.IsOnline)
        {
            result.Evidence.Add(new ReaEvidenceRecord
            {
                Id = "EVID-MCP-OFFLINE",
                Target = result.TargetName,
                Category = "External MCP Bridge",
                Confidence = "Medium",
                Summary = $"MCP preset '{serverId}' is registered/available but currently offline ({status?.LastError ?? "not connected"}). Built-in PEReader metadata remains primary.",
                Limitations = $"Connect '{serverId}' via Settings -> MCP Servers for external deep lifting of {targetPath}."
            });
            return;
        }

        result.Evidence.Add(new ReaEvidenceRecord
        {
            Id = "EVID-MCP-ONLINE",
            Target = result.TargetName,
            Category = "External MCP Bridge",
            Confidence = "High",
            Summary = $"External MIT MCP bridge '{serverId}' is online with {status.DiscoveredToolsCount} tool(s) available."
        });
    }

    private static string GenerateCleanRoomSpecification(ReaInspectionResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Clean-Room Architectural Specification: {result.TargetName}");
        sb.AppendLine();
        sb.AppendLine("## Overview & Target Metadata");
        sb.AppendLine($"- **Target Path:** `{result.TargetPath}`");
        sb.AppendLine($"- **Category:** {result.Category}");
        sb.AppendLine($"- **Bridge Mode:** {result.ExternalBridgeMode}");
        sb.AppendLine($"- **Architecture:** {result.Architecture}");
        sb.AppendLine($"- **Evidence Items Verified:** {result.Evidence.Count}");
        sb.AppendLine();

        if (result.DiscoveredEndpoints.Count > 0)
        {
            sb.AppendLine("## Extracted API & Route Surface");
            foreach (var ep in result.DiscoveredEndpoints)
            {
                sb.AppendLine($"- `{ep}`");
            }
            sb.AppendLine();
        }

        if (result.ExtractedLibraries.Count > 0)
        {
            sb.AppendLine("## Dependencies, Referenced Assemblies & Packaged Files");
            foreach (var lib in result.ExtractedLibraries)
            {
                sb.AppendLine($"- {lib}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Read-Only Evidence Matrix");
        foreach (var ev in result.Evidence)
        {
            sb.AppendLine($"### [{ev.Id}] {ev.Category} ({ev.Confidence} Confidence)");
            sb.AppendLine(ev.Summary);
            if (!string.IsNullOrEmpty(ev.CodeSnippet))
            {
                sb.AppendLine("```text");
                sb.AppendLine(ev.CodeSnippet);
                sb.AppendLine("```");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Clean-Room Implementation Plan");
        sb.AppendLine("1. Decouple extracted API contracts into SPARK-native interfaces.");
        sb.AppendLine("2. Reimplement clean-room modules using PEReader/ASAR architectural contracts without copying binary code.");
        sb.AppendLine("3. Verify clean-room parity via unit tests.");

        return sb.ToString();
    }
}
