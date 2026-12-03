using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.VoiceMode;

/// <summary>
/// Production credential store for Voice Mode capabilities backed by DPAPI
/// <see cref="SparkCredentialVault"/> with capability-scoped key isolation
/// (<c>voicemode:hearing</c>, <c>voicemode:thinking</c>, <c>voicemode:speaking</c>, etc.).
/// </summary>
public sealed class VoiceModeCredentialStore : IVoiceModeCredentialStore
{
    private readonly SparkCredentialVault _vault;
    private readonly string? _legacyStorageDirectory;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public VoiceModeCredentialStore(SparkCredentialVault vault)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
    }

    public VoiceModeCredentialStore(string? baseDirectory = null, SparkCredentialVault? vault = null)
    {
        if (vault != null)
        {
            _vault = vault;
        }
        else if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            Directory.CreateDirectory(baseDirectory);
            _vault = new SparkCredentialVault(baseDirectory);
            _legacyStorageDirectory = baseDirectory;
        }
        else
        {
            _vault = SparkCredentialVault.Default;
            _legacyStorageDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpenClaw",
                "security",
                "voicemode");
        }
    }

    private static string GetVaultKeyName(VoiceCapabilityKind capability) => capability switch
    {
        VoiceCapabilityKind.Hearing => "voicemode:hearing",
        VoiceCapabilityKind.Thinking => "voicemode:thinking",
        VoiceCapabilityKind.Speaking => "voicemode:speaking",
        VoiceCapabilityKind.Background => "voicemode:background",
        VoiceCapabilityKind.Coding => "voicemode:coding",
        _ => "voicemode:" + capability.ToString().ToLowerInvariant()
    };

    private static string GetLegacyKeyName(VoiceCapabilityKind capability) => capability switch
    {
        VoiceCapabilityKind.Hearing => "hearing_api_key",
        VoiceCapabilityKind.Thinking => "thinking_api_key",
        VoiceCapabilityKind.Speaking => "speaking_api_key",
        VoiceCapabilityKind.Background => "background_api_key",
        VoiceCapabilityKind.Coding => "coding_api_key",
        _ => capability.ToString().ToLowerInvariant() + "_api_key"
    };

    public async Task SetApiKeyAsync(VoiceCapabilityKind capability, string apiKey, CancellationToken ct = default)
    {
        var vaultKey = GetVaultKeyName(capability);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                _vault.SetApiKey(vaultKey, string.Empty);
            }
            else
            {
                _vault.SetApiKey(vaultKey, apiKey.Trim());
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string?> GetApiKeyAsync(VoiceCapabilityKind capability, CancellationToken ct = default)
    {
        var vaultKey = GetVaultKeyName(capability);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var value = _vault.GetApiKey(vaultKey);
            if (!string.IsNullOrWhiteSpace(value))
                return value;

            // One-time migration from legacy AES file if present
            var migrated = await TryReadLegacyKeyUnsafeAsync(capability, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(migrated))
            {
                _vault.SetApiKey(vaultKey, migrated);
                return migrated;
            }

            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task ClearApiKeyAsync(VoiceCapabilityKind capability, CancellationToken ct = default)
        => SetApiKeyAsync(capability, string.Empty, ct);

    public async Task<bool> HasApiKeyAsync(VoiceCapabilityKind capability, CancellationToken ct = default)
    {
        var key = await GetApiKeyAsync(capability, ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(key);
    }

    public string MaskKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return string.Empty;
        var trimmed = rawKey.Trim();
        if (trimmed.Length <= 8) return "••••••••";
        return $"{trimmed[..4]}...••••{trimmed[^4..]}";
    }

    private async Task<string?> TryReadLegacyKeyUnsafeAsync(VoiceCapabilityKind capability, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_legacyStorageDirectory))
            return null;

        var keyPath = Path.Combine(_legacyStorageDirectory, ".master.key");
        var vaultPath = Path.Combine(_legacyStorageDirectory, "credentials.vault");
        if (!File.Exists(keyPath) || !File.Exists(vaultPath))
            return null;

        try
        {
            var masterKey = await File.ReadAllBytesAsync(keyPath, ct).ConfigureAwait(false);
            var encryptedBytes = await File.ReadAllBytesAsync(vaultPath, ct).ConfigureAwait(false);
            if (masterKey.Length != 32 || encryptedBytes.Length < 28)
                return null;

            var nonce = encryptedBytes.AsSpan(0, 12);
            var tag = encryptedBytes.AsSpan(12, 16);
            var cipherText = encryptedBytes.AsSpan(28);
            var plainBytes = new byte[cipherText.Length];

            using var aesGcm = new AesGcm(masterKey, 16);
            aesGcm.Decrypt(nonce, cipherText, tag, plainBytes);
            var map = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, string>>(Encoding.UTF8.GetString(plainBytes));
            if (map != null && map.TryGetValue(GetLegacyKeyName(capability), out var val) && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }
        catch
        {
            // Ignore corrupt legacy vault
        }

        return null;
    }
}
