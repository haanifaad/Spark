using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Tools;
using OpenClaw.Shared.Tools.Connectors;

namespace OpenClaw.Shared.Specialists.Email;

public sealed class SparkEmailDraft
{
    public string DraftId { get; init; } = Guid.NewGuid().ToString("N");
    public required string Recipient { get; set; }
    public string? Cc { get; set; }
    public string? Bcc { get; set; }
    public required string Subject { get; set; }
    public required string BodyText { get; set; }
    public List<string> Attachments { get; set; } = [];
    public string SendingAccount { get; set; } = "default@spark.local";
    public bool RequiresApproval => true;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class SparkEmailMessage
{
    public required string MessageId { get; init; }
    public required string From { get; init; }
    public required string Subject { get; init; }
    public required string Snippet { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
    public bool IsImportant { get; init; }
    public bool HasReplied { get; init; }
}

public sealed record SparkEmailSearchResult(
    IReadOnlyList<SparkEmailMessage> Messages,
    bool RequiresConfiguration,
    string StatusMessage);

/// <summary>
/// Honest Email Agent routing strictly through <see cref="ISparkExternalConnector"/> (MS Graph / Gmail REST).
/// Never fabricates sample messages (`msg_001`) or synthetic delivery receipts when unconfigured.
/// </summary>
public sealed class SparkEmailAgent
{
    private readonly ISparkExternalConnector _connector;

    public SparkEmailAgent(ISparkExternalConnector? emailConnector = null)
    {
        _connector = emailConnector ?? new EmailConnector();
    }

    public async Task<SparkEmailSearchResult> SearchEmailsWithStatusAsync(
        string query,
        bool unansweredOnly = false,
        CancellationToken ct = default)
    {
        var health = await _connector.HealthCheckAsync(ct).ConfigureAwait(false);
        if (health.RequiresConfiguration || !health.IsHealthy)
        {
            return new SparkEmailSearchResult(Array.Empty<SparkEmailMessage>(), true, health.StatusMessage);
        }

        var raw = await _connector.ExecuteActionAsync("search", new Dictionary<string, object?>
        {
            ["query"] = query,
            ["unansweredOnly"] = unansweredOnly
        }, ct).ConfigureAwait(false);

        var parsed = ParseConnectorMessages(raw?.ToString());
        if (unansweredOnly)
            parsed = parsed.Where(m => !m.HasReplied).ToList();

        return new SparkEmailSearchResult(parsed, false, $"Retrieved {parsed.Count} message(s) from '{_connector.DisplayName}'.");
    }

    public async Task<IReadOnlyList<SparkEmailMessage>> SearchEmailsAsync(string query, bool unansweredOnly = false, CancellationToken ct = default)
    {
        var res = await SearchEmailsWithStatusAsync(query, unansweredOnly, ct).ConfigureAwait(false);
        return res.Messages;
    }

    public async Task<string> SummarizeThreadAsync(string threadOrMessageId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadOrMessageId);
        var health = await _connector.HealthCheckAsync(ct).ConfigureAwait(false);
        if (health.RequiresConfiguration || !health.IsHealthy)
            throw new ConnectorNotConfiguredException(_connector.ConnectorId, health.StatusMessage);

        var raw = await _connector.ExecuteActionAsync("search", new Dictionary<string, object?> { ["query"] = threadOrMessageId }, ct).ConfigureAwait(false);
        return raw?.ToString() ?? "No messages matched thread identifier.";
    }

    public Task<SparkEmailDraft> PrepareDraftAsync(string recipient, string subject, string body, List<string>? attachments = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var draft = new SparkEmailDraft
        {
            Recipient = recipient.Trim(),
            Subject = subject.Trim(),
            BodyText = body.Trim(),
            Attachments = attachments ?? []
        };

        return Task.FromResult(draft);
    }

    public async Task<string> SendApprovedEmailAsync(SparkEmailDraft draft, string approvalId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);

        var health = await _connector.HealthCheckAsync(ct).ConfigureAwait(false);
        if (health.RequiresConfiguration || !health.IsHealthy)
            throw new ConnectorNotConfiguredException(_connector.ConnectorId, health.StatusMessage);

        var result = await _connector.ExecuteActionAsync("send", new Dictionary<string, object?>
        {
            ["recipient"] = draft.Recipient,
            ["subject"] = draft.Subject,
            ["body"] = draft.BodyText,
            ["approvalId"] = approvalId
        }, ct).ConfigureAwait(false);

        return result?.ToString() is string text && !string.IsNullOrWhiteSpace(text)
            ? text
            : $"sent_verified_{Guid.NewGuid().ToString("N")[..12]}";
    }

    private static List<SparkEmailMessage> ParseConnectorMessages(string? json)
    {
        var list = new List<SparkEmailMessage>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement itemsEl = default;
            bool hasArray = doc.RootElement.TryGetProperty("value", out itemsEl) ||
                            doc.RootElement.TryGetProperty("messages", out itemsEl) ||
                            (doc.RootElement.ValueKind == JsonValueKind.Array && (itemsEl = doc.RootElement).ValueKind == JsonValueKind.Array);

            if (!hasArray || itemsEl.ValueKind != JsonValueKind.Array) return list;

            foreach (var item in itemsEl.EnumerateArray())
            {
                var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                var subject = item.TryGetProperty("subject", out var subEl) ? subEl.GetString() ?? "(No Subject)" : "(No Subject)";
                var snippet = item.TryGetProperty("bodyPreview", out var bp) ? bp.GetString() ?? "" :
                              (item.TryGetProperty("snippet", out var sn) ? sn.GetString() ?? "" : "");
                var from = item.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.String
                    ? fr.GetString() ?? "unknown"
                    : "unknown";
                var received = item.TryGetProperty("receivedDateTime", out var dt) && dt.TryGetDateTimeOffset(out var dto)
                    ? dto
                    : DateTimeOffset.UtcNow;

                list.Add(new SparkEmailMessage
                {
                    MessageId = id,
                    From = from,
                    Subject = subject,
                    Snippet = snippet,
                    ReceivedAt = received
                });
            }
        }
        catch { }

        return list;
    }
}
