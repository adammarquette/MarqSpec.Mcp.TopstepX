using System.ComponentModel;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_bars</c> and <c>get_latest_bars</c> when <c>Store__Mode</c> is <c>Passthrough</c> (gh#1053): every
/// call reads the venue, and nothing is kept.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, so the assembly scan never publishes it beside
/// <see cref="BarTools"/>. <c>Program.ConfigureServices</c> adds it by name, and only in passthrough — the
/// precedent is <see cref="QuoteTools"/>.
/// </para>
/// <para>
/// <b>A type of its own rather than a branch inside <see cref="BarTools"/></b>, because the descriptions are
/// what a model reads, and <see cref="BarTools"/>' describe a cache that this mode does not have. Same names,
/// same parameters and the same payload, so a client written against one reads the other unchanged.
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="bars">The read-through bar reader, built by <see cref="BarCacheService.Passthrough"/>.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
/// <param name="clock">The clock <c>get_latest_bars</c> anchors on.</param>
public sealed class PassthroughBarTools(
    InstrumentResolver resolver,
    BarCacheService bars,
    ToolGuards guards,
    TimeProvider clock)
{
    private const string Contracts =
        "The response carries `contracts`: bars are keyed by the symbol, so a window spanning a quarterly roll "
        + "contains TWO contracts. `contracts.span` is SingleContract, SpansRoll, or Unknown. Adjacent quarters "
        + "do not trade at the same price; do not read a series across a roll as one. `history.selection` says "
        + "whether the contracts these bars were chosen from were the ones the product's contract-month cycle "
        + "names: AsTheCycleNames is the ordinary answer; NarrowedByTheVenue, FellBackToTheFront and "
        + "AsTheFrontAlone each mean part or all of the window came from fewer contracts than the cycle names. "
        + "`available.earliest` and `available.latest` are the first and last bar returned, omitted when the "
        + "series is empty; a later earliest than the start you asked for means the vendor has no bars before it.";

    private readonly InstrumentResolver _resolver = resolver;
    private readonly BarCacheService _bars = bars;
    private readonly ToolGuards _guards = guards;
    private readonly TimeProvider _clock = clock;

    /// <summary>Reads OHLCV bars for a window, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="fromUtc">The window start, inclusive.</param>
    /// <param name="toUtc">The window end, exclusive.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The bars, and what the read cost.</returns>
    [McpServerTool(Name = "get_bars", ReadOnly = true, Idempotent = true, Title = "Get bars")]
    [Description(
        "Reads OHLCV bars for an instrument over a time window. This server keeps no store: EVERY call reads "
        + "the vendor, paced with every other history read, and nothing is cached between calls. Only "
        + "weekends, the daily maintenance window and holidays are skipped. `venueRequests` counts the history "
        + "requests this call made; `fetchedBuckets` is always 0 because nothing is written. Never returns a "
        + "truncated series: an over-cap window is refused with the real count. " + Contracts
        + " A window may span at most " + MarketDataOptions.DefaultMaxRowsText
        + " bars at any resolution, the shipped MaxRows default. Page with narrower start and end windows, or "
        + "a coarser unit.")]
    public async Task<ToolPayloads.BarSeries> GetBars(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description("The bar size in minutes, e.g. 1, 5, 15, 60.")]
        int resolutionMinutes,
        [Description("Window start, ISO-8601 UTC, inclusive.")]
        DateTimeOffset fromUtc,
        [Description("Window end, ISO-8601 UTC, exclusive.")]
        DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        BarRange window = _guards.ValidateWindow(fromUtc, toUtc, resolutionMinutes);

        BarReadResult result = await ReadAsync(instrument, resolutionMinutes, window, cancellationToken)
            .ConfigureAwait(false);

        return Series(instrument, resolutionMinutes, result, result.Bars);
    }

    /// <summary>Reads the most recent closed bars, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="count">How many bars.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The bars, ascending.</returns>
    [McpServerTool(Name = "get_latest_bars", ReadOnly = true, Idempotent = true, Title = "Get latest bars")]
    [Description(
        "Reads the most recent closed bars for an instrument. Anchored on the last CLOSED bucket, never a "
        + "forming one. This is usually the tool to reach for over get_bars, which needs explicit dates. This "
        + "server keeps no store, so every call reads the vendor. The response shape is get_bars', "
        + "`contracts`, `history` and `available` included, and those mean exactly what they mean there.")]
    public async Task<ToolPayloads.BarSeries> GetLatestBars(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description("The bar size in minutes.")] int resolutionMinutes,
        [Description("How many bars to return.")] int count,
        CancellationToken cancellationToken)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        ToolGuards.ValidateResolution(resolutionMinutes);
        int wanted = _guards.ValidateCount(count);

        TimeSpan barSize = TimeSpan.FromMinutes(resolutionMinutes);
        DateTimeOffset end = BarGapDetector.AlignDown(_clock.GetUtcNow(), barSize);
        BarRange window = ToolGuards.LookbackWindow(end, resolutionMinutes, wanted);

        BarReadResult result = await ReadAsync(instrument, resolutionMinutes, window, cancellationToken)
            .ConfigureAwait(false);

        IReadOnlyList<Bar> tail = result.Bars.Count <= wanted
            ? result.Bars
            : [.. result.Bars.Skip(result.Bars.Count - wanted)];

        return Series(instrument, resolutionMinutes, result, tail);
    }

    /// <summary>One venue read, with a venue failure told apart from a refusal by this server.</summary>
    /// <param name="instrument">The instrument.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="window">The window.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The read.</returns>
    private async Task<BarReadResult> ReadAsync(
        InstrumentId instrument,
        int resolutionMinutes,
        BarRange window,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _bars.GetBarsAsync(instrument, resolutionMinutes, window, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (VenueException ex)
        {
            // The same translation BarTools makes, for the same reason: the venue failing is a different fact
            // from this server refusing.
            throw new McpException("The venue could not answer: " + ex.Message);
        }
    }

    private static ToolPayloads.BarSeries Series(
        InstrumentId instrument,
        int resolutionMinutes,
        BarReadResult result,
        IReadOnlyList<Bar> bars)
    {
        IReadOnlyList<ToolPayloads.BarPoint> points = [.. bars.Select(ToolPayloads.ToPoint)];
        return new ToolPayloads.BarSeries(
            instrument.Symbol,
            resolutionMinutes,
            points,
            result.FetchedBuckets,
            result.VenueRequests,
            ToolPayloads.ToCoverage(bars),
            result.History,
            ToolPayloads.ToAvailableRange(points));
    }
}
