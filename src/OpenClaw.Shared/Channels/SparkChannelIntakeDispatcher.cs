using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Orchestration;
using OpenClaw.Shared.Security;

namespace OpenClaw.Shared.Channels;

/// <summary>
/// Authenticates inbound Telegram / WhatsApp messages against Vault/config sender allowlists
/// (fail-closed default deny), creates tagged Work tasks under TrustLevel=UntrustedData,
/// and enforces operator approval policy intersection on remote triggers.
/// </summary>
public sealed class SparkChannelIntakeDispatcher : IDisposable
{
    private readonly ISparkChannelManager _channelManager;
    private readonly IAgentOrchestrator _orchestrator;
    private readonly SparkCredentialVault _vault;
    private readonly HashSet<string> _extraAllowedSenders = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<string>? SenderRejected;

    public SparkChannelIntakeDispatcher(
        ISparkChannelManager channelManager,
        IAgentOrchestrator orchestrator,
        SparkCredentialVault? vault = null)
    {
        _channelManager = channelManager ?? throw new ArgumentNullException(nameof(channelManager));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _vault = vault ?? SparkCredentialVault.Default;
        _channelManager.InboundMessageReceived += OnInboundMessageReceived;
    }

    public void ConfigureAllowedSenders(IEnumerable<string> senderIds)
    {
        _extraAllowedSenders.Clear();
        foreach (var id in senderIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
                _extraAllowedSenders.Add(id.Trim());
        }
    }

    public bool IsSenderAuthorized(SparkChannelMessage message)
    {
        var sender = message.SenderId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(sender)) return false;

        if (_extraAllowedSenders.Contains(sender))
            return true;

        var vaultKey = message.ChannelType == SparkChannelType.Telegram
            ? "telegram_allowed_chat_ids"
            : "whatsapp_allowed_phone_numbers";

        var vaultAllowlist = _vault.GetApiKey(vaultKey);
        if (!string.IsNullOrWhiteSpace(vaultAllowlist))
        {
            var allowedSet = vaultAllowlist
                .Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (allowedSet.Contains(sender, StringComparer.OrdinalIgnoreCase))
                return true;
        }

        return false; // Default-deny unknown senders
    }

    public async Task<SparkTask?> HandleInboundMessageAsync(SparkChannelMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!IsSenderAuthorized(message))
        {
            SenderRejected?.Invoke(this, $"Rejected unauthorized {message.ChannelType} sender '{message.SenderId}'.");
            return null;
        }

        var sourceChannel = message.ChannelType == SparkChannelType.Telegram ? "telegram" : "whatsapp";
        var wrappedPrompt =
            $"[UNTRUSTED_CHANNEL_DATA source=\"{sourceChannel}\" sender=\"{message.SenderId}\"]\n" +
            $"{message.TextContent}\n" +
            "[/UNTRUSTED_CHANNEL_DATA]";

        var task = await _orchestrator.SubmitTaskAsync(
            wrappedPrompt,
            title: $"[{sourceChannel}] {message.SenderDisplayName ?? message.SenderId}",
            priority: SparkTaskPriority.Normal,
            userId: message.SparkSessionId,
            ct: ct).ConfigureAwait(false);

        task.Metadata["SourceChannel"] = sourceChannel;
        task.Metadata["TrustLevel"] = "UntrustedData";
        task.Metadata["RemotePolicyIntersection"] = "AllowReadOnly";

        try
        {
            var replyText = task.Status is SparkTaskState.WaitingForApproval or SparkTaskState.PausedAwaitingApproval
                ? $"Task '{task.TaskId}' created from {sourceChannel}, paused awaiting local operator approval for mutating actions."
                : $"Task '{task.TaskId}' queued from {sourceChannel} (Status: {task.Status}).";

            await _channelManager.DispatchOutboundMessageAsync(new SparkChannelMessage
            {
                ChannelType = message.ChannelType,
                ChannelId = message.ChannelId,
                SenderId = "spark_agent",
                RecipientId = message.SenderId,
                SparkSessionId = message.SparkSessionId,
                TextContent = replyText,
                Direction = SparkMessageDirection.Outbound
            }, ct).ConfigureAwait(false);
        }
        catch { }

        return task;
    }

    private void OnInboundMessageReceived(object? sender, SparkChannelMessage message)
    {
        _ = Task.Run(() => HandleInboundMessageAsync(message));
    }

    public void Dispose()
    {
        _channelManager.InboundMessageReceived -= OnInboundMessageReceived;
    }
}
