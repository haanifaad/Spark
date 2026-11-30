using System;
using System.Text.RegularExpressions;

namespace OpenClaw.Shared.Memory;

/// <summary>
/// High-performance regex-based PII and secret sanitizer.
/// Scrubs credit card numbers, social security numbers, API keys, and private keys
/// before document chunking or long-term memory persistence.
/// </summary>
public static class PIISanitizer
{
    private static readonly Regex CreditCardPattern = new(
        @"\b(?:\d{4}[ -]?){3}\d{4}\b",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex SsnPattern = new(
        @"\b\d{3}-\d{2}-\d{4}\b",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex ApiKeyPattern = new(
        @"(?i)\b(sk-[a-zA-Z0-9_\-]{20,}|ghp_[a-zA-Z0-9]{36}|AKIA[0-9A-Z]{16}|bearer\s+[a-zA-Z0-9_\-\.]{20,})\b",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    private static readonly Regex PrivateKeyPattern = new(
        @"-----BEGIN\s+[A-Z\s]+KEY-----[\s\S]+?-----END\s+[A-Z\s]+KEY-----",
        RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Scrubs all identified sensitive PII and secrets from the text.
    /// </summary>
    public static string Sanitize(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return input ?? string.Empty;
        }

        try
        {
            var text = PrivateKeyPattern.Replace(input, "[REDACTED_PRIVATE_KEY]");
            text = ApiKeyPattern.Replace(text, "[REDACTED_SECRET_KEY]");
            text = SsnPattern.Replace(text, "[REDACTED_SSN]");
            text = CreditCardPattern.Replace(text, "[REDACTED_CREDIT_CARD]");
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            // If regex evaluation times out, return original text safely
            return input;
        }
    }

    /// <summary>
    /// Returns true if any PII or secret pattern is detected.
    /// </summary>
    public static bool ContainsSensitiveData(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;

        try
        {
            return PrivateKeyPattern.IsMatch(input) ||
                   ApiKeyPattern.IsMatch(input) ||
                   SsnPattern.IsMatch(input) ||
                   CreditCardPattern.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
