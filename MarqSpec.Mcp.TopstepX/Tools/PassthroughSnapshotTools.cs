using System.ComponentModel;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_market_snapshot</c> when <c>Store__Mode</c> is <c>Passthrough</c> (gh#1056): one venue read per
/// resolution, and the bars, every indicator's latest reading and the key levels are all computed from it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, for the reason <see cref="PassthroughBarTools"/>
/// states.
/// </para>
/// <para>
/// <b>One read per resolution, not three.</b> The persistent snapshot composes a bar read, a batched indicator
/// read and a level detection, each against the store. Composed the same way here, every slice would ask the
/// venue three times for overlapping history, against the 50-per-30-seconds history cap. So the slice reads
/// once, far enough back for the longest of the three (the bars shown, the 200 bars levels detect over, and
/// the look-back every primary indicator needs; <see cref="ReadBars"/>), and derives all three from it.
/// </para>
/// <para>
/// <b>Each indicator is computed exactly as <see cref="PassthroughIndicatorTools"/> computes it</b>: one run
/// per contract, rounded the way the store rounds, at its primary period. Its reading is the last measured
/// value at or before the slice's anchor, so just after a roll an indicator the new contract cannot satisfy yet
/// answers from the expiring contract, as the persistent snapshot does.
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="bars">The read-through bar reader, built by <see cref="BarCacheService.Passthrough"/>.</param>
/// <param name="catalog">The configured indicators, read at their primary periods.</param>
/// <param name="keyLevels">The level detection each slice closes with, run over the slice's own read.</param>
/// <param name="reference">The session and instrument reference the snapshot is framed by.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
/// <param name="clock">The clock each slice anchors on: the last closed bucket before now.</param>
public sealed class PassthroughSnapshotTools(
    InstrumentResolver resolver,
    BarCacheService bars,
    IndicatorCatalog catalog,
    PassthroughKeyLevelTools keyLevels,
    ReferenceTools reference,
    ToolGuards guards,
    TimeProvider clock)
{
    /// <summary>How many bars key levels detect over at the least, as the persistent snapshot asks.</summary>
    public const int MinimumLevelBars = 200;

    private readonly InstrumentResolver _resolver = resolver;
    private readonly BarCacheService _bars = bars;
    private readonly IndicatorCatalog _catalog = catalog;
    private readonly PassthroughKeyLevelTools _keyLevels = keyLevels;
    private readonly ReferenceTools _reference = reference;
    private readonly ToolGuards _guards = guards;
    private readonly TimeProvider _clock = clock;

    /// <summary>How many closed bars one slice reads: enough for the bars shown, the levels and every indicator.</summary>
    /// <param name="barCount">The bars the slice shows.</param>
    /// <param name="primaries">The indicators the slice reads, at their primary periods.</param>
    /// <returns>The largest of the three needs.</returns>
    public static int ReadBars(int barCount, IEnumerable<IIndicator> primaries)
    {
        ArgumentNullException.ThrowIfNull(primaries);

        int indicators = primaries.Select(PassthroughIndicatorTools.LookbackBars).DefaultIfEmpty(0).Max();
        return Math.Max(Math.Max(barCount, MinimumLevelBars), indicators);
    }

    /// <summary>Reads bars, indicators, levels and session state for one instrument.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The resolutions to cover; null or empty means 5 and 60.</param>
    /// <param name="barCount">How many recent bars per resolution.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The snapshot.</returns>
    [McpServerTool(Name = "get_market_snapshot", ReadOnly = true, Idempotent = true, Title = "Get market snapshot")]
    [Description(
        "Reads recent bars, the latest value of every indicator, detected key levels and the session state for "
        + "one instrument across one or more resolutions, in a single call. This is usually the right tool to "
        + "start with. This server keeps no store: each resolution costs ONE read from the vendor, far enough "
        + "back for the bars shown, the 200 bars the levels detect over and every indicator's look-back, and "
        + "the bars, indicators and levels are all computed from that one read; nothing is kept. Every "
        + "indicator has a KEY in the map; a NULL ENTRY there means CANNOT MEASURE, so read the entry rather "
        + "than testing whether the key is there. An entry that is not null is a READING, `{ value, "
        + "bucketStart, contractId }`, what get_indicator_at returns. READ `bucketStart`: it is the bucket the "
        + "value was computed at, at or before the slice's last bar, and it is NOT the same for every "
        + "indicator. Just after a roll, an indicator the new contract cannot satisfy yet answers from the "
        + "EXPIRING contract, so `contractId` can differ between entries. A smoothed indicator (ema, rsi, adx) "
        + "is seeded from the start of the read rather than from all history, so its late decimals can differ "
        + "from a server that keeps a store. CALL IT WITH JUST A SYMBOL: it defaults to 5-minute and 60-minute "
        + "bars, 100 of each, the setup and the bias. Each resolution carries `contracts` for the BARS shown, "
        + "and `levels.contracts` plus `levels.detectedOverBars` for the longer history behind the levels; the "
        + "two windows differ in length, so check both. The levels run swing only, at this server's configured "
        + "detection. A `span` of SpansRoll means that window crosses a quarterly contract roll.")]
    public async Task<ToolPayloads.MarketSnapshot> GetMarketSnapshot(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description(
            "The bar sizes in minutes to cover. Omit it, or pass an empty list, for [5, 60], the setup and the "
            + "bias. Anything you do pass replaces that set, and every resolution costs its own vendor read.")]
        int[]? resolutionMinutes = null,
        [Description("How many recent bars per resolution. Omit it for 100.")]
        int barCount = SnapshotTools.DefaultBarCount,
        CancellationToken cancellationToken = default)
    {
        // Judged whole before anything is read, as the persistent snapshot judges it (gh#69).
        IReadOnlyList<int> resolutions = SnapshotTools.ResolveResolutions(resolutionMinutes);
        ToolPayloads.SessionState session = _reference.GetMarketSession(symbol);
        InstrumentId instrument = _resolver.Resolve(symbol);
        int wanted = _guards.ValidateCount(barCount);

        IReadOnlyList<IIndicator> primaries = _catalog.Primaries;
        int readBars = ReadBars(wanted, primaries);
        int levelBars = Math.Max(wanted, MinimumLevelBars);

        List<ToolPayloads.ResolutionSnapshot> slices = [];

        foreach (int resolution in resolutions)
        {
            TimeSpan barSize = TimeSpan.FromMinutes(resolution);
            DateTimeOffset end = BarGapDetector.AlignDown(_clock.GetUtcNow(), barSize);
            BarRange read = ToolGuards.ValidateBucketSpan(
                ToolGuards.LookbackWindow(end, resolution, readBars),
                resolution,
                "That snapshot's read",
                "Ask for fewer bars, or use a coarser resolution.");

            IReadOnlyList<Bar> all = await ReadAsync(instrument, resolution, read, cancellationToken)
                .ConfigureAwait(false);

            IReadOnlyList<Bar> shown = all.Count <= wanted ? all : [.. all.Skip(all.Count - wanted)];
            IReadOnlyList<ToolPayloads.BarPoint> points = [.. shown.Select(ToolPayloads.ToPoint)];

            // Primaries is exactly one instance per known name, so every name gets a key, and a null entry is
            // an indicator this read cannot measure.
            Dictionary<string, ToolPayloads.IndicatorReading?> indicators = [];
            foreach (IIndicator indicator in primaries)
            {
                indicators[indicator.Name] = Latest(indicator, all);
            }

            (KeyLevelOptions options, IReadOnlyList<ILevelMethod> methods) = _keyLevels.Defaults(resolution);
            ToolPayloads.LevelSet levels = _keyLevels.Detect(all, levelBars, resolution, options, methods);

            slices.Add(new ToolPayloads.ResolutionSnapshot(
                resolution, points, indicators, levels, ToolPayloads.ToCoverage(shown)));
        }

        return new ToolPayloads.MarketSnapshot(session.Symbol, session, slices);
    }

    /// <summary>The last measured value of an indicator over a read, or null when it cannot measure.</summary>
    /// <param name="indicator">The indicator, at its primary period.</param>
    /// <param name="bars">The bars read, ascending.</param>
    /// <returns>The reading, or null.</returns>
    internal static ToolPayloads.IndicatorReading? Latest(IIndicator indicator, IReadOnlyList<Bar> bars)
    {
        ToolPayloads.IndicatorReading? reading = null;

        foreach ((Bar bar, decimal? value) in PassthroughIndicatorTools.Compute(indicator, bars))
        {
            if (value is { } measured)
            {
                reading = new ToolPayloads.IndicatorReading(measured, bar.OpenTime, bar.ContractId);
            }
        }

        return reading;
    }

    private async Task<IReadOnlyList<Bar>> ReadAsync(
        InstrumentId instrument,
        int resolutionMinutes,
        BarRange window,
        CancellationToken cancellationToken)
    {
        try
        {
            BarReadResult result = await _bars
                .GetBarsAsync(instrument, resolutionMinutes, window, cancellationToken)
                .ConfigureAwait(false);
            return result.Bars;
        }
        catch (VenueException ex)
        {
            throw new McpException("The venue could not answer: " + ex.Message);
        }
    }
}
