using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Specialists.Finance;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Specialists.Shopping;

public sealed class SparkProductOffer
{
    public string OfferId { get; init; } = Guid.NewGuid().ToString("N");
    public required string ProductName { get; init; }
    public required string MerchantName { get; init; }
    public required decimal Price { get; init; }
    public string Currency { get; init; } = "INR";
    public string Rating { get; init; } = string.Empty;
    public string DeliveryTime { get; init; } = string.Empty;
    public string ReturnPolicy { get; init; } = string.Empty;
    public string ProductUrl { get; init; } = string.Empty;
}

public sealed class SparkShoppingCart
{
    public string CartId { get; init; } = Guid.NewGuid().ToString("N");
    public required string MerchantName { get; init; }
    public List<SparkProductOffer> Items { get; init; } = [];
    public decimal Subtotal => Items.Sum(i => i.Price);
    public decimal DeliveryFee { get; init; } = 0.0m;
    public decimal TotalAmount => Subtotal + DeliveryFee;
    public string Currency { get; init; } = "INR";
}

public sealed record SparkShoppingSearchResult(
    IReadOnlyList<SparkProductOffer> Offers,
    bool RequiresConfiguration,
    string StatusMessage);

/// <summary>
/// Honest Shopping Research Agent using <see cref="ISparkBrowserWorker"/> (Playwright v2)
/// and fail-closed <see cref="ISpendingLimitsEngine"/> checkout halts. Zero hardcoded sample listings.
/// </summary>
public sealed class SparkShoppingAgent
{
    private readonly ISpendingLimitsEngine _limitsEngine;
    private readonly ISparkBrowserWorker? _browserWorker;
    private readonly ISparkExternalConnector? _shoppingConnector;

    public SparkShoppingAgent(
        ISpendingLimitsEngine limitsEngine,
        ISparkBrowserWorker? browserWorker = null,
        ISparkExternalConnector? shoppingConnector = null)
    {
        _limitsEngine = limitsEngine ?? throw new ArgumentNullException(nameof(limitsEngine));
        _browserWorker = browserWorker;
        _shoppingConnector = shoppingConnector;
    }

    public async Task<SparkShoppingSearchResult> SearchAndCompareWithStatusAsync(
        string productName,
        CancellationToken ct = default)
    {
        if (_shoppingConnector != null)
        {
            var health = await _shoppingConnector.HealthCheckAsync(ct).ConfigureAwait(false);
            if (!health.RequiresConfiguration && health.IsHealthy)
            {
                var raw = await _shoppingConnector.ExecuteActionAsync("search_offers", new Dictionary<string, object?>
                {
                    ["query"] = productName
                }, ct).ConfigureAwait(false);

                if (raw is IReadOnlyList<SparkProductOffer> offers)
                    return new SparkShoppingSearchResult(offers, false, $"Found {offers.Count} merchant offer(s).");
            }
        }

        if (_browserWorker == null)
        {
            return new SparkShoppingSearchResult(
                Array.Empty<SparkProductOffer>(),
                true,
                $"Shopping price comparison for '{productName}' requires Playwright browser research or a configured merchant connector.");
        }

        var ctxId = await _browserWorker.CreateContextAsync(new BrowserContextOptions(Headless: true), ct).ConfigureAwait(false);
        try
        {
            var queryUrl = $"https://duckduckgo.com/?q={Uri.EscapeDataString(productName)}";
            var snap = await _browserWorker.NavigateAndSnapshotAsync(ctxId, queryUrl, ct).ConfigureAwait(false);
            return new SparkShoppingSearchResult(
                Array.Empty<SparkProductOffer>(),
                false,
                $"Playwright opened live product research ({snap.Title}); extract verified merchant links from AX refs.");
        }
        finally
        {
            await _browserWorker.CloseContextAsync(ctxId, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SparkProductOffer>> SearchAndCompareAsync(string productName, CancellationToken ct = default)
    {
        var res = await SearchAndCompareWithStatusAsync(productName, ct).ConfigureAwait(false);
        return res.Offers;
    }

    public Task<SparkShoppingCart> PrepareCartAsync(string merchantName, List<SparkProductOffer> items, decimal deliveryFee = 0.0m)
    {
        var cart = new SparkShoppingCart
        {
            MerchantName = merchantName,
            Items = items,
            DeliveryFee = deliveryFee
        };

        return Task.FromResult(cart);
    }

    public async Task<SparkFinancialTransactionRecord> PrepareCheckoutSessionAsync(
        string taskId,
        SparkShoppingCart cart,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cart);

        // Enforce fail-closed spending limits and halt in WaitingForUserAuthorization before any checkout action
        var transaction = await _limitsEngine.InitiateTransactionAsync(
            taskId,
            cart.MerchantName,
            "Shopping",
            cart.TotalAmount,
            cart.Currency,
            ct).ConfigureAwait(false);

        return transaction;
    }
}
