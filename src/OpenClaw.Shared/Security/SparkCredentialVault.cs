using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenClaw.Shared.Security;

/// <summary>
/// DPAPI-encrypted local credential vault for model provider API keys (Gemini, OpenAI, Anthropic, OpenRouter).
/// Never stores plaintext secrets on disk; falls back to environment variables cleanly.
/// </summary>
public sealed class SparkCredentialVault
{
    private readonly string _vaultPath;
    private readonly object _gate = new();

    public static SparkCredentialVault Default { get; } = new();

    public SparkCredentialVault(string? vaultDirectory = null)
    {
        var dir = vaultDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SPARK",
            "vault");
        Directory.CreateDirectory(dir);
        _vaultPath = Path.Combine(dir, "provider_keys.dpapi.json");
    }

    public string? GetApiKey(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;

        var normalized = providerId.Trim();

        // 1. Check DPAPI vault first (checking primary name + canonical provider aliases)
        var stored = ReadAllKeys();
        if (stored.TryGetValue(normalized, out var key) && !string.IsNullOrWhiteSpace(key))
        {
            return key.Trim();
        }

        foreach (var alias in GetProviderAliases(normalized))
        {
            if (stored.TryGetValue(alias, out var aliasKey) && !string.IsNullOrWhiteSpace(aliasKey))
            {
                return aliasKey.Trim();
            }
        }

        // 2. Fallback to standard environment variables
        return normalized.ToLowerInvariant() switch
        {
            "google" or "gemini" => FirstNonEmpty(
                Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
                Environment.GetEnvironmentVariable("GOOGLE_API_KEY")),
            "openai" => Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
            "anthropic" or "claude" => Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"),
            "openrouter" => Environment.GetEnvironmentVariable("OPENROUTER_API_KEY"),
            "groq" => Environment.GetEnvironmentVariable("GROQ_API_KEY"),
            _ => null
        };
    }

    private static IEnumerable<string> GetProviderAliases(string providerId) =>
        providerId.ToLowerInvariant() switch
        {
            "google" => ["gemini"],
            "gemini" => ["google"],
            "anthropic" => ["claude"],
            "claude" => ["anthropic"],
            _ => []
        };

    public void SetApiKey(string providerId, string apiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        lock (_gate)
        {
            var keys = ReadAllKeys();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                keys.Remove(providerId);
            }
            else
            {
                keys[providerId] = apiKey.Trim();
            }
            WriteAllKeys(keys);
        }
    }

    public bool HasApiKey(string providerId) => !string.IsNullOrWhiteSpace(GetApiKey(providerId));

    private Dictionary<string, string> ReadAllKeys()
    {
        lock (_gate)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(_vaultPath)) return result;

            try
            {
                var json = File.ReadAllText(_vaultPath, Encoding.UTF8);
                var encryptedMap = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (encryptedMap == null) return result;

                foreach (var kvp in encryptedMap)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Value)) continue;
                    var rawBytes = Convert.FromBase64String(kvp.Value);
                    var plainBytes = OperatingSystem.IsWindows()
                        ? ProtectedData.Unprotect(rawBytes, null, DataProtectionScope.CurrentUser)
                        : rawBytes;
                    result[kvp.Key] = Encoding.UTF8.GetString(plainBytes);
                }
            }
            catch
            {
                // Corrupt vault entry should not crash inference discovery
            }
            return result;
        }
    }

    private void WriteAllKeys(Dictionary<string, string> keys)
    {
        var encryptedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in keys)
        {
            var plainBytes = Encoding.UTF8.GetBytes(kvp.Value);
            var protectedBytes = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser)
                : plainBytes;
            encryptedMap[kvp.Key] = Convert.ToBase64String(protectedBytes);
        }

        var json = JsonSerializer.Serialize(encryptedMap, new JsonSerializerOptions { WriteIndented = true });
        var dir = Path.GetDirectoryName(_vaultPath) ?? ".";
        var tempPath = Path.Combine(dir, $"provider_keys.dpapi.json.tmp.{Guid.NewGuid():N}");
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, _vaultPath, overwrite: true);
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c)) return c.Trim();
        }
        return null;
    }
}
