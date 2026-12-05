using System.ComponentModel;
using MarqSpec.Mcp.TopstepX.Data;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_indicators</c> and <c>get_indicator_at</c> when <c>Store__Mode</c> is <c>Passthrough</c> (gh#1053):
/// the bars are read from the venue for this call and the values are computed in memory, then dropped.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, for the reason <see cref="PassthroughBarTools"/>
/// states: <c>Program.ConfigureServices</c> adds it by name, only in passthrough, so its descriptions can say
/// what this mode does rather than what the cache does.
/// </para>
/// <para>
/// <b>The same computation the projector runs</b> (<see cref="IndicatorProjector"/>): one run per contract,
/// each indicator seeded from its run's first bar, a null left as cannot-measure, and every value rounded to
/// the stored scale with <see cref="MidpointRounding.AwayFromZero"/>. What differs is where the run starts.
/// The projector replays every bar the store holds; this replays a look-back of
/// <see cref="LookbackBars"/> before the window. A smoothed indicator (EMA, RSI, ADX) carries a residue of
/// its seed for ever, so its late decimals can differ from a persistent server's. A simple one (SMA, ATR's
/// true range, session VWAP) does not, because the look-back covers its whole period and at least the
/// session's open.
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="bars">The read-through bar reader, built by <see cref="BarCacheService.Passthrough"/>.</param>
/// <param name="catalog">The configured indicators.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
public sealed class PassthroughIndicatorTools(
    InstrumentResolver resolver,
    BarCacheService bars,
    IndicatorCatalog catalog,
    ToolGuards guards)
{
    /// <summary>The fewest bars read before the window, whatever the indicator's own warm-up.</summary>
    public const int MinimumLookbackBars = 200;

    /// <summary>How many warm-ups the look-back covers, so a smoothed value has settled by the window.</summary>
    public const int LookbackWarmups = 3;

    private const string PeriodText =
        "Which configured period to read, e.g. 200. Omit for the indicator's primary configured period. Only "
        + "periods the operator configured are readable: any other is an error listing the configured ones, "
        + "never an empty series. Not accepted for vwap, which is anchored to the session. For macd, "
        + "macd-signal and macd-histogram this is the SLOW length.";

    private readonly InstrumentResolver _resolver = resolver;
    private readonly BarCacheService _bars = bars;
    private readonly IndicatorCatalog _catalog = catalog;
    private readonly ToolGuards _guards = guards;

    /// <summary>How many bars to read before the window for this indicator.</summary>
    /// <param name="indicator">The indicator.</param>
    /// <returns>The larger of <see cref="MinimumLookbackBars"/> and <see cref="LookbackWarmups"/> warm-ups.</returns>
    public static int LookbackBars(IIndicator indicator)
    {
        ArgumentNullException.ThrowIfNull(indicator);
        return Math.Max(MinimumLookbackBars, LookbackWarmups * indicator.WarmupBars);
    }

    /// <summary>Computes an indicator series for a window.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="indicator">The indicator name.</param>
    /// <param name="fromUtc">The window start, inclusive.</param>
    /// <param name="toUtc">The window end, exclusive.</param>
    /// <param name="period">Which configured period, or <see langword="null"/> for the primary one.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The values.</returns>
    [McpServerTool(Name = "get_indicators", ReadOnly = true, Idempotent = true, Title = "Get indicators")]
    [Description(
        "Computes an indicator series for a window. This server keeps no store: every call reads the bars "
        + "from the vendor (the window plus a look-back before it, at least 200 bars or three warm-ups), "
        + "computes the values in memory, and keeps nothing. Each contract run is computed on its own, so a "
        + "value never smooths across a roll. A smoothed indicator (ema, rsi, adx) is seeded from the start of "
        + "the look-back rather than from all history, so its late decimals can differ from a server that "
        + "keeps a store; when exact values matter, read the bars with get_bars and compute the indicator "
        + "yourself. A bucket the indicator cannot measure yet is absent from `values`, never zero. "
        + "`contracts` describes the bars in the window, as get_bars does; values from different contracts "
        + "are not comparable.")]
    public async Task<ToolPayloads.IndicatorSeries> GetIndicators(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description("The bar size in minutes.")] int resolutionMinutes,
        [Description("The indicator name, e.g. rsi.")] string indicator,
        [Description("Window start, ISO-8601 UTC, inclusive.")] DateTimeOffset fromUtc,
        [Description("Window end, ISO-8601 UTC, exclusive.")] DateTimeOffset toUtc,
        [Description(PeriodText)] int? period = null,
        CancellationToken cancellationToken = default)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        BarRange window = _guards.ValidateWindow(fromUtc, toUtc, resolutionMinutes);

        // Refused before the venue is asked, so a mistyped name costs no history request.
        IIndicator resolved = ResolveIndicator(indicator, period);

        // Measured again once the look-back is added: a window just inside the detection cap is past it with
        // the look-back in front, and the detector would fault one layer down as a raw exception (gh#96).
        BarRange read = ToolGuards.ValidateBucketSpan(
            new BarRange(
                ToolGuards.LookbackWindow(window.Start, resolutionMinutes, LookbackBars(resolved)).Start,
                window.End),
            resolutionMinutes,
            "That window plus the indicator's look-back",
            "Narrow the window, or use a coarser resolution.");

        BarReadResult result = await ReadAsync(instrument, resolutionMinutes, read, cancellationToken)
            .ConfigureAwait(false);

        List<ToolPayloads.IndicatorPoint> values = [];
        List<Bar> inWindow = [];

        foreach ((Bar bar, decimal? value) in Compute(resolved, result.Bars))
        {
            if (bar.OpenTime < window.Start || bar.OpenTime >= window.End)
            {
                continue;
            }

            inWindow.Add(bar);

            if (value is { } measured)
            {
                values.Add(new ToolPayloads.IndicatorPoint(bar.OpenTime, measured));
            }
        }

        return new ToolPayloads.IndicatorSeries(
            instrument.Symbol,
            resolutionMinutes,
            resolved.Name,
            resolved.Period,
            values,
            ToolPayloads.ToCoverage(inWindow));
    }

    /// <summary>Computes one indicator value as of a moment.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="indicator">The indicator name.</param>
    /// <param name="asOfUtc">The moment.</param>
    /// <param name="period">Which configured period, or <see langword="null"/> for the primary one.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The reading, or an empty one when the indicator cannot measure.</returns>
    [McpServerTool(Name = "get_indicator_at", ReadOnly = true, Idempotent = true, Title = "Get indicator as of")]
    [Description(
        "Computes one indicator value as of a moment, on the same terms as get_indicators: the bars are read "
        + "from the vendor for this call and nothing is kept. Returns the value at or BEFORE that moment, never "
        + "after — a later value is information the market did not have. Cannot-measure DROPS the `value` KEY "
        + "instead of sending null, so the whole reading arrives as `{}`: test whether the key is THERE, never "
        + "whether it equals null. An ABSENT value means CANNOT MEASURE, not zero and not neutral — refuse to "
        + "conclude rather than substitute. `contractId` names the contract the value belongs to when it is "
        + "known; two readings from different contracts are not comparable.")]
    public async Task<ToolPayloads.IndicatorReading> GetIndicatorAt(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description("The bar size in minutes.")] int resolutionMinutes,
        [Description("The indicator name, e.g. atr.")] string indicator,
        [Description("The moment, ISO-8601 UTC.")] DateTimeOffset asOfUtc,
        [Description(PeriodText)] int? period = null,
        CancellationToken cancellationToken = default)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        ToolGuards.ValidateResolution(resolutionMinutes);
        IIndicator resolved = ResolveIndicator(indicator, period);

        DateTimeOffset asOf = asOfUtc.ToUniversalTime();
        TimeSpan barSize = TimeSpan.FromMinutes(resolutionMinutes);

        // Through the bucket that holds asOf, so the bar that opened at or before it is in the read. Only closed
        // bars come back, so a bucket still forming is never measured.
        DateTimeOffset end = BarGapDetector.AlignDown(asOf, barSize) + barSize;
        BarRange read = ToolGuards.LookbackWindow(end, resolutionMinutes, LookbackBars(resolved));

        BarReadResult result = await ReadAsync(instrument, resolutionMinutes, read, cancellationToken)
            .ConfigureAwait(false);

        ToolPayloads.IndicatorReading reading = new(null, null);

        foreach ((Bar bar, decimal? value) in Compute(resolved, result.Bars))
        {
            if (bar.OpenTime > asOf)
            {
                break;
            }

            if (value is { } measured)
            {
                reading = new ToolPayloads.IndicatorReading(measured, bar.OpenTime, bar.ContractId);
            }
        }

        return reading;
    }

    /// <summary>
    /// Every bar with its value, ascending, computed one contract run at a time and rounded the way the store
    /// rounds.
    /// </summary>
    /// <param name="indicator">The indicator.</param>
    /// <param name="bars">The bars, ascending.</param>
    /// <returns>One pair per bar; a null value is cannot-measure.</returns>
    internal static IEnumerable<(Bar Bar, decimal? Value)> Compute(IIndicator indicator, IReadOnlyList<Bar> bars)
    {
        ArgumentNullException.ThrowIfNull(indicator);
        ArgumentNullException.ThrowIfNull(bars);

        List<Bar> all = [.. bars];

        foreach (ContractSegment segment in ContractRollDetector.Segment(all))
        {
            List<Bar> run = all.GetRange(segment.StartIndex, segment.BarCount);
            IReadOnlyList<decimal?> values = indicator.Compute(run);

            for (int i = 0; i < run.Count; i++)
            {
                decimal? value = values[i] is { } computed
                    ? Math.Round(computed, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero)
                    : null;

                yield return (run[i], value);
            }
        }
    }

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
            // In this type, not borrowed from PassthroughBarTools: VenueFailureReportingTests walks each tool
            // type's own route to the venue, and a catch in another type does not cover this one.
            throw new McpException("The venue could not answer: " + ex.Message);
        }
    }

    private IIndicator ResolveIndicator(string name, int? period) =>
        ExceptionTranslation.Try(
            () => _catalog.Resolve(name, period), static ex => ex is KeyNotFoundException);
}
