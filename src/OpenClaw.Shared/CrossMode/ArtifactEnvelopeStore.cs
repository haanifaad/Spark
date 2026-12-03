using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Data;
using OpenClaw.Shared.Divisions;

namespace OpenClaw.Shared.CrossMode;

/// <summary>
/// Immutable metadata envelope for a cross-mode artifact verified by SHA-256 and mode ACL.
/// </summary>
public sealed record ArtifactEnvelope
{
    public required string ArtifactId { get; init; }
    public required string Sha256 { get; init; }
    public required string MimeType { get; init; }
    public long SizeBytes { get; init; }
    public required string StoragePath { get; init; }
    public SparkDivision ProducerMode { get; init; }
    public required string ProducerRunId { get; init; }
    public IReadOnlyList<SparkDivision> AllowedModes { get; init; } = Array.Empty<SparkDivision>();
    public DateTimeOffset? ExpiresUtc { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

public interface IArtifactEnvelopeStore
{
    Task<ArtifactEnvelope> RegisterBytesAsync(
        byte[] content,
        string fileExtension,
        string mimeType,
        SparkDivision producerMode,
        string producerRunId,
        IReadOnlyList<SparkDivision>? allowedModes = null,
        DateTimeOffset? expiresUtc = null,
        CancellationToken ct = default);

    Task<ArtifactEnvelope> RegisterFileAsync(
        string sourceFilePath,
        string mimeType,
        SparkDivision producerMode,
        string producerRunId,
        IReadOnlyList<SparkDivision>? allowedModes = null,
        DateTimeOffset? expiresUtc = null,
        CancellationToken ct = default);

    Task<ArtifactEnvelope?> TryGetArtifactAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default);

    Task<byte[]?> TryReadArtifactBytesAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default);

    Task<bool> VerifyIntegrityAsync(string artifactId, CancellationToken ct = default);
}

/// <summary>
/// Immutable SHA-256 verified artifact store under <c>%LocalAppData%\SPARK\artifacts</c> (or test root),
/// backed by SQLite <c>artifacts</c> metadata when configured.
/// </summary>
public sealed class ArtifactEnvelopeStore : IArtifactEnvelopeStore
{
    private readonly string _artifactsRoot;
    private readonly ISparkDatabaseService? _databaseService;
    private readonly ConcurrentDictionary<string, ArtifactEnvelope> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ArtifactEnvelopeStore(string? artifactsRoot = null, ISparkDatabaseService? databaseService = null)
    {
        _databaseService = databaseService;
        _artifactsRoot = !string.IsNullOrWhiteSpace(artifactsRoot)
            ? artifactsRoot
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SPARK", "artifacts");

        Directory.CreateDirectory(_artifactsRoot);
    }

    public string ArtifactsRoot => _artifactsRoot;

    public async Task<ArtifactEnvelope> RegisterBytesAsync(
        byte[] content,
        string fileExtension,
        string mimeType,
        SparkDivision producerMode,
        string producerRunId,
        IReadOnlyList<SparkDivision>? allowedModes = null,
        DateTimeOffset? expiresUtc = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length == 0)
        {
            throw new ArgumentException("Artifact content cannot be empty.", nameof(content));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(mimeType);
        ArgumentException.ThrowIfNullOrWhiteSpace(producerRunId);

        var normalizedExt = NormalizeExtension(fileExtension);
        var artifactId = $"art_{Guid.NewGuid():N}";
        var storagePath = Path.Combine(_artifactsRoot, $"{artifactId}{normalizedExt}");

        await File.WriteAllBytesAsync(storagePath, content, ct).ConfigureAwait(false);
        var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var acl = BuildAcl(producerMode, allowedModes);

        var envelope = new ArtifactEnvelope
        {
            ArtifactId = artifactId,
            Sha256 = sha256,
            MimeType = mimeType.Trim(),
            SizeBytes = content.LongLength,
            StoragePath = storagePath,
            ProducerMode = producerMode,
            ProducerRunId = producerRunId,
            AllowedModes = acl,
            ExpiresUtc = expiresUtc,
            CreatedUtc = DateTimeOffset.UtcNow
        };

        await PersistEnvelopeAsync(envelope, ct).ConfigureAwait(false);
        _cache[artifactId] = envelope;
        return envelope;
    }

    public async Task<ArtifactEnvelope> RegisterFileAsync(
        string sourceFilePath,
        string mimeType,
        SparkDivision producerMode,
        string producerRunId,
        IReadOnlyList<SparkDivision>? allowedModes = null,
        DateTimeOffset? expiresUtc = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        if (!File.Exists(sourceFilePath))
        {
            throw new FileNotFoundException("Source artifact file does not exist.", sourceFilePath);
        }

        var bytes = await File.ReadAllBytesAsync(sourceFilePath, ct).ConfigureAwait(false);
        var ext = Path.GetExtension(sourceFilePath);
        return await RegisterBytesAsync(
            bytes,
            ext,
            mimeType,
            producerMode,
            producerRunId,
            allowedModes,
            expiresUtc,
            ct).ConfigureAwait(false);
    }

    public async Task<ArtifactEnvelope?> TryGetArtifactAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
        {
            return null;
        }

        var envelope = await LoadEnvelopeAsync(artifactId, ct).ConfigureAwait(false);
        if (envelope == null)
        {
            return null;
        }

        if (envelope.ExpiresUtc.HasValue && envelope.ExpiresUtc.Value < DateTimeOffset.UtcNow)
        {
            return null;
        }

        if (!IsModeAuthorized(envelope, requestingMode))
        {
            return null;
        }

        if (!await VerifyOnDiskIntegrityAsync(envelope, ct).ConfigureAwait(false))
        {
            return null;
        }

        return envelope;
    }

    public async Task<byte[]?> TryReadArtifactBytesAsync(
        string artifactId,
        SparkDivision requestingMode,
        CancellationToken ct = default)
    {
        var envelope = await TryGetArtifactAsync(artifactId, requestingMode, ct).ConfigureAwait(false);
        if (envelope == null || !File.Exists(envelope.StoragePath))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(envelope.StoragePath, ct).ConfigureAwait(false);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, envelope.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return bytes;
    }

    public async Task<bool> VerifyIntegrityAsync(string artifactId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
        {
            return false;
        }

        var envelope = await LoadEnvelopeAsync(artifactId, ct).ConfigureAwait(false);
        if (envelope == null)
        {
            return false;
        }

        return await VerifyOnDiskIntegrityAsync(envelope, ct).ConfigureAwait(false);
    }

    private static bool IsModeAuthorized(ArtifactEnvelope envelope, SparkDivision requestingMode)
    {
        if (requestingMode == envelope.ProducerMode)
        {
            return true;
        }

        return envelope.AllowedModes.Contains(requestingMode);
    }

    private static IReadOnlyList<SparkDivision> BuildAcl(SparkDivision producerMode, IReadOnlyList<SparkDivision>? allowedModes)
    {
        var set = new HashSet<SparkDivision> { producerMode };
        if (allowedModes == null)
        {
            set.Add(SparkDivision.Work);
            set.Add(SparkDivision.Chat);
            set.Add(SparkDivision.VoiceMode);
        }
        else
        {
            foreach (var mode in allowedModes)
            {
                set.Add(mode);
            }
        }

        return set.ToList();
    }

    private static string NormalizeExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".bin";
        var cleaned = ext.Trim();
        if (!cleaned.StartsWith('.')) cleaned = "." + cleaned;
        foreach (var bad in Path.GetInvalidFileNameChars())
        {
            cleaned = cleaned.Replace(bad.ToString(), string.Empty, StringComparison.Ordinal);
        }
        return cleaned.Length <= 1 ? ".bin" : cleaned;
    }

    private static async Task<bool> VerifyOnDiskIntegrityAsync(ArtifactEnvelope envelope, CancellationToken ct)
    {
        if (!File.Exists(envelope.StoragePath))
        {
            return false;
        }

        await using var stream = File.OpenRead(envelope.StoragePath);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var actualHex = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actualHex, envelope.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private async Task PersistEnvelopeAsync(ArtifactEnvelope envelope, CancellationToken ct)
    {
        if (_databaseService == null)
        {
            return;
        }

        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO artifact_envelopes
                (artifact_id, sha256, mime_type, size_bytes, storage_path, producer_mode, producer_run_id, scope_acl_json, expires_utc, created_utc)
            VALUES
                (@artifact_id, @sha256, @mime_type, @size_bytes, @storage_path, @producer_mode, @producer_run_id, @scope_acl_json, @expires_utc, @created_utc);
        ";
        cmd.Parameters.AddWithValue("@artifact_id", envelope.ArtifactId);
        cmd.Parameters.AddWithValue("@sha256", envelope.Sha256);
        cmd.Parameters.AddWithValue("@mime_type", envelope.MimeType);
        cmd.Parameters.AddWithValue("@size_bytes", envelope.SizeBytes);
        cmd.Parameters.AddWithValue("@storage_path", envelope.StoragePath);
        cmd.Parameters.AddWithValue("@producer_mode", envelope.ProducerMode.ToString());
        cmd.Parameters.AddWithValue("@producer_run_id", envelope.ProducerRunId);
        cmd.Parameters.AddWithValue("@scope_acl_json", JsonSerializer.Serialize(envelope.AllowedModes.Select(m => m.ToString()).ToList()));
        cmd.Parameters.AddWithValue("@expires_utc", envelope.ExpiresUtc.HasValue ? envelope.ExpiresUtc.Value.ToString("o") : DBNull.Value);
        cmd.Parameters.AddWithValue("@created_utc", envelope.CreatedUtc.ToString("o"));

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<ArtifactEnvelope?> LoadEnvelopeAsync(string artifactId, CancellationToken ct)
    {
        if (_cache.TryGetValue(artifactId, out var cached))
        {
            return cached;
        }

        if (_databaseService == null)
        {
            return null;
        }

        await using var conn = await _databaseService.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT artifact_id, sha256, mime_type, size_bytes, storage_path, producer_mode, producer_run_id, scope_acl_json, expires_utc, created_utc
            FROM artifact_envelopes
            WHERE artifact_id = @artifact_id
            LIMIT 1;
        ";
        cmd.Parameters.AddWithValue("@artifact_id", artifactId);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var aclStrings = JsonSerializer.Deserialize<List<string>>(reader.GetString(7)) ?? [];
        var aclModes = aclStrings
            .Select(s => Enum.TryParse<SparkDivision>(s, out var m) ? (SparkDivision?)m : null)
            .Where(m => m.HasValue)
            .Select(m => m!.Value)
            .ToList();

        var producerMode = Enum.TryParse<SparkDivision>(reader.GetString(5), out var pm) ? pm : SparkDivision.Work;
        var envelope = new ArtifactEnvelope
        {
            ArtifactId = reader.GetString(0),
            Sha256 = reader.GetString(1),
            MimeType = reader.GetString(2),
            SizeBytes = reader.GetInt64(3),
            StoragePath = reader.GetString(4),
            ProducerMode = producerMode,
            ProducerRunId = reader.GetString(6),
            AllowedModes = aclModes,
            ExpiresUtc = reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)),
            CreatedUtc = DateTimeOffset.Parse(reader.GetString(9))
        };

        _cache[artifactId] = envelope;
        return envelope;
    }
}
