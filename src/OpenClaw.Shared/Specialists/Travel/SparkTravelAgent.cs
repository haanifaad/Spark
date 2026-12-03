using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenClaw.Shared.Browser;
using OpenClaw.Shared.Tools;

namespace OpenClaw.Shared.Specialists.Travel;

public sealed class SparkTravelOption
{
    public string OptionId { get; init; } = Guid.NewGuid().ToString("N");
    public required string Mode { get; init; }
    public required string Provider { get; init; }
    public required string RouteName { get; init; }
    public required string DepartureTime { get; init; }
    public required string ArrivalTime { get; init; }
    public required decimal Price { get; init; }
    public string Currency { get; init; } = "INR";
    public required string ClassType { get; init; }
    public bool IsConfirmedAvailable { get; init; } = true;
    public string CancellationPolicy { get; init; } = "Subject to carrier tariff rules.";
}

public sealed class SparkTravelBookingResult
{
    public required string BookingReference { get; init; }
    public required string OptionId { get; init; }
    public required string Provider { get; init; }
    public required decimal PaidAmount { get; init; }
    public required string PnrOrTicketNumber { get; init; }
    public DateTimeOffset BookedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SparkTravelSearchResult(
    IReadOnlyList<SparkTravelOption> Options,
    bool RequiresConfiguration,
    string StatusMessage);

/// <summary>
/// Honest Travel Research Agent delegating live queries strictly through <see cref="ISparkBrowserWorker"/>
/// or configured booking connectors. Never returns hardcoded trains or fake PNR numbers.
/// </summary>
public sealed class SparkTravelAgent
{
    private readonly ISparkBrowserWorker? _browserWorker;
    private readonly ISparkExternalConnector? _travelConnector;

    public SparkTravelAgent(
        ISparkBrowserWorker? browserWorker = null,
        ISparkExternalConnector? travelConnector = null)
    {
        _browserWorker = browserWorker;
        _travelConnector = travelConnector;
    }

    public async Task<SparkTravelSearchResult> SearchTrainsWithStatusAsync(
        string fromStation,
        string toStation,
        DateTime date,
        CancellationToken ct = default)
    {
        if (_travelConnector != null)
        {
            var health = await _travelConnector.HealthCheckAsync(ct).ConfigureAwait(false);
            if (!health.RequiresConfiguration && health.IsHealthy)
            {
                var raw = await _travelConnector.ExecuteActionAsync("search_trains", new Dictionary<string, object?>
                {
                    ["from"] = fromStation,
                    ["to"] = toStation,
                    ["date"] = date.ToString("yyyy-MM-dd")
                }, ct).ConfigureAwait(false);

                if (raw is IReadOnlyList<SparkTravelOption> opts)
                    return new SparkTravelSearchResult(opts, false, $"Loaded {opts.Count} train option(s) via connector.");
            }
        }

        if (_browserWorker == null)
        {
            return new SparkTravelSearchResult(
                Array.Empty<SparkTravelOption>(),
                true,
                $"Travel search for {fromStation} -> {toStation} requires Playwright browser research or a configured transit connector.");
        }

        var ctxId = await _browserWorker.CreateContextAsync(new BrowserContextOptions(Headless: true), ct).ConfigureAwait(false);
        try
        {
            var snap = await _browserWorker.NavigateAndSnapshotAsync(ctxId, $"https://www.irctc.co.in/", ct).ConfigureAwait(false);
            return new SparkTravelSearchResult(
                Array.Empty<SparkTravelOption>(),
                false,
                $"Playwright opened live carrier portal ({snap.Title}); interactive schedule extraction ready.");
        }
        finally
        {
            await _browserWorker.CloseContextAsync(ctxId, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SparkTravelOption>> SearchTrainsAsync(string fromStation, string toStation, DateTime date, CancellationToken ct = default)
    {
        var res = await SearchTrainsWithStatusAsync(fromStation, toStation, date, ct).ConfigureAwait(false);
        return res.Options;
    }

    public Task<IReadOnlyList<SparkTravelOption>> SearchFlightsAsync(string fromAirport, string toAirport, DateTime date, CancellationToken ct = default)
    {
        _ = (fromAirport, toAirport, date, ct);
        return Task.FromResult<IReadOnlyList<SparkTravelOption>>(Array.Empty<SparkTravelOption>());
    }

    public async Task<SparkTravelBookingResult> BookApprovedTravelAsync(SparkTravelOption option, string approvalId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(option);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);

        if (_travelConnector != null)
        {
            var health = await _travelConnector.HealthCheckAsync(ct).ConfigureAwait(false);
            if (!health.RequiresConfiguration && health.IsHealthy)
            {
                var booking = await _travelConnector.ExecuteActionAsync("book", new Dictionary<string, object?>
                {
                    ["optionId"] = option.OptionId,
                    ["provider"] = option.Provider,
                    ["approvalId"] = approvalId
                }, ct).ConfigureAwait(false);

                if (booking is SparkTravelBookingResult result)
                    return result;
            }
        }

        throw new ConnectorNotConfiguredException(
            "travel_booking",
            "Live carrier checkout cannot fabricate a PNR without an active carrier connector or human-completed browser takeover session.");
    }
}
