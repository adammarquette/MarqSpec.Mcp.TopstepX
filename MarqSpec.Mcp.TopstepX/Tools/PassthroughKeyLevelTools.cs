using System.ComponentModel;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_key_levels</c> when <c>Store__Mode</c> is <c>Passthrough</c> (gh#1056): the last
/// <c>lookbackBars</c> closed bars are read from the venue for this call, the levels are detected in memory, and
/// nothing is kept.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, for the reason <see cref="PassthroughBarTools"/>
/// states: <c>Program.ConfigureServices</c> adds it by name, only in passthrough.
/// </para>
/// <para>
/// <b>The detection is <see cref="KeyLevelTools"/>' own</b>, called through its shared helpers, so the two
/// modes resolve the same arguments, refuse the same requests and score the same zones. Only the read differs:
/// the persistent tool takes the newest stored bars, this one asks the venue for the newest closed ones.
/// </para>
/// <para>
/// <b>The volume-* family is absent here, with a reason.</b> It reads the tape-derived profile, and passthrough
/// records no tape. Each requested volume method is named among the absences rather than dropped, so a caller
/// can tell "no tape in this mode" from "no structure".
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="bars">The read-through bar reader, built by <see cref="BarCacheService.Passthrough"/>.</param>
/// <param name="catalog">Read for <c>atr</c>; levels are sized and scored in ATR multiples.</param>
/// <param name="levelMethods">The level-method vocabulary, and the session calendar behind it.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
/// <param name="detection">The operator's detection defaults.</param>
/// <param name="clock">The clock the read anchors on: the last closed bucket before now.</param>
public sealed class PassthroughKeyLevelTools(
    InstrumentResolver resolver,
    BarCacheService bars,
    IndicatorCatalog catalog,
    LevelMethodCatalog levelMethods,
    ToolGuards guards,
    IOptions<KeyLevelDetectionOptions> detection,
    TimeProvider clock)
{
    /// <summary>Why a volume-* method contributed nothing in passthrough.</summary>
    public const string NoTapeReason = "no tape in passthrough";

    private readonly InstrumentResolver _resolver = resolver;
    private readonly BarCacheService _bars = bars;
    private readonly IndicatorCatalog _catalog = catalog;
    private readonly LevelMethodCatalog _levelMethods = levelMethods;
    private readonly ToolGuards _guards = guards;
    private readonly KeyLevelDetectionOptions _detection = detection.Value;
    private readonly TimeProvider _clock = clock;

    /// <summary>Detects support and resistance zones over bars read from the venue for this call.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="resolutionMinutes">The timeframe in minutes.</param>
    /// <param name="lookbackBars">How many closed bars to detect over.</param>
    /// <param name="pivotSource">Which price on a bar a pivot is measured from, or null for the configured one.</param>
    /// <param name="pivotLookback">How many bars to its left a pivot must dominate, or null for the configured one.</param>
    /// <param name="pivotRightLookback">How many bars to its right a pivot must dominate, or null for the configured one.</param>
    /// <param name="methods">The level methods to run, comma-separated, or null for <c>swing</c>.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The levels, ordered by price, plus the confluence score over the requested methods.</returns>
    [McpServerTool(Name = "get_key_levels", ReadOnly = true, Idempotent = true, Title = "Get key levels")]
    [Description(
        "Detects support and resistance as ZONES rather than lines, sized in ATR multiples so a zone is "
        + "comparably wide across instruments. This server keeps no store: EVERY call reads the last "
        + "`lookbackBars` CLOSED bars from the vendor, detects in memory and keeps nothing. Significance is "
        + "prominence in ATR multiples. A zone's support/resistance label is relative to the CURRENT price, "
        + "not to how it formed. Detection is confined to the contract in front: if the lookback spans a "
        + "quarterly roll, `detectedOverBars` is smaller than the lookback asked for, and `contracts.span` reads "
        + "SpansRoll. Fewer bars behind a level is less weight for it. Overlapping zones MERGE whichever side of "
        + "price they formed on; `touchCount` is how many pivots went into one. `pivotSource`, `pivotLookback` "
        + "and `pivotRightLookback` tune one call; OMIT them for this server's configured defaults. Zone width, "
        + "the significance floor and the caps are operator settings only. Each method returns at most "
        + "`detection.maxLevels` levels; `capped` is true when any requested method stopped there. The response "
        + "reports the detection it ran under as `detection`, so an empty `levels` can be told from a market "
        + "with no structure; read it with `detectedOverBars`. `methods` selects the detectors: `swing`, "
        + "`session`, `pivot-classic`, `pivot-fibonacci`, `pivot-camarilla`, `pivot-woodie`, `pivot-demark`, "
        + "comma-separated; omit for swing. The volume methods (`volume-poc`, `volume-vah`, `volume-val`, "
        + "`volume-traded`) are accepted but always come back absent with the reason '" + NoTapeReason + "', "
        + "because they read the recorded tape and this server records none. Methods that share a family share "
        + "one budget, and a requested method that contributed nothing is named, with why.")]
    public async Task<ToolPayloads.LevelSet> GetKeyLevels(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description("The timeframe in minutes.")] int resolutionMinutes,
        [Description("How many closed bars to detect over. Omit for 500.")]
        int lookbackBars = KeyLevelTools.DefaultLookbackBars,
        [Description(
            "Which price on a bar a pivot is measured from: HeikinAshiBody, Body or HighLow. Omit to use this "
            + "server's configured source. On a continuous intraday series Body can find NO pivots at all, so an "
            + "empty level set there is a property of the source. An unknown name is an error listing the three.")]
        string? pivotSource = null,
        [Description(
            "How many bars to its LEFT a pivot must dominate; larger means fewer, more structural levels. Omit to "
            + "use this server's configured lookback. Detection needs this + `pivotRightLookback` + 1 bars of the "
            + "contract in front to find even one pivot; with fewer the answer is an EMPTY level set, not an "
            + "error, so compare `detection.pivotLookback` against `detectedOverBars`.")]
        int? pivotLookback = null,
        [Description(
            "How many bars to its RIGHT a pivot must dominate: the confirmation window, and the lag. Omit to use "
            + "this server's configured value. The last this-many bars can never produce a pivot. There is no zero.")]
        int? pivotRightLookback = null,
        [Description(
            "Which level methods to run, comma-separated: swing, session, pivot-classic, pivot-fibonacci, "
            + "pivot-camarilla, pivot-woodie, pivot-demark, volume-poc, volume-vah, volume-val, volume-traded. "
            + "Omit for swing. An unknown name is an error listing the known ones. Session and every pivot-* "
            + "method refuse when a bucket of this resolutionMinutes overhangs a session close. The volume-* "
            + "methods are always absent here: this server records no tape.")]
        string? methods = null,
        CancellationToken cancellationToken = default)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        ToolGuards.ValidateResolution(resolutionMinutes);
        int wanted = _guards.ValidateCount(lookbackBars);

        // Every refusal that is a fact about the request comes before the venue is asked, so a mistyped
        // method or source costs no history request.
        KeyLevelOptions options = KeyLevelTools.ResolveDetection(
                _detection, pivotSource, pivotLookback, pivotRightLookback)
            with
        {
            ResolutionMinutes = resolutionMinutes,
        };
        IReadOnlyList<ILevelMethod> requested = KeyLevelTools.ResolveMethods(_levelMethods, methods);

        TimeSpan barSize = TimeSpan.FromMinutes(resolutionMinutes);
        DateTimeOffset end = BarGapDetector.AlignDown(_clock.GetUtcNow(), barSize);

        // The look-back window is sized generously (ToolGuards.LookbackWindow), so it is measured against the
        // detection cap before the read: past it, the detector would fault one layer down as a raw exception.
        BarRange read = ToolGuards.ValidateBucketSpan(
            ToolGuards.LookbackWindow(end, resolutionMinutes, wanted),
            resolutionMinutes,
            "That lookbackBars",
            "Ask for fewer bars, or use a coarser resolution.");

        IReadOnlyList<Bar> fetched = await ReadAsync(instrument, resolutionMinutes, read, cancellationToken)
            .ConfigureAwait(false);

        return Detect(fetched, wanted, resolutionMinutes, options, requested);
    }

    /// <summary>Detects over the newest <paramref name="wanted"/> bars of an ascending series.</summary>
    /// <param name="ascending">The bars read, ascending.</param>
    /// <param name="wanted">How many of the newest to detect over.</param>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <param name="options">The detection the call runs under.</param>
    /// <param name="requested">The requested methods.</param>
    /// <returns>The level set.</returns>
    /// <remarks>
    /// Separate from the read so <see cref="PassthroughSnapshotTools"/> can detect over bars it already holds,
    /// rather than paying a second venue read for the same series.
    /// </remarks>
    internal ToolPayloads.LevelSet Detect(
        IReadOnlyList<Bar> ascending,
        int wanted,
        int resolutionMinutes,
        KeyLevelOptions options,
        IReadOnlyList<ILevelMethod> requested)
    {
        ArgumentNullException.ThrowIfNull(ascending);

        IReadOnlyList<Bar> tail = ascending.Count <= wanted
            ? ascending
            : [.. ascending.Skip(ascending.Count - wanted)];

        if (tail.Count == 0)
        {
            return KeyLevelTools.Empty(_detection, options, requested, NoTapeReason);
        }

        (ToolPayloads.ContractCoverage coverage, IReadOnlyList<Bar> detectable, IReadOnlyList<decimal?> scale,
            bool overhang) = KeyLevelTools.Prepare(tail, resolutionMinutes, _catalog, _levelMethods);

        return KeyLevelTools.AssembleLevelSet(
            _detection,
            detectable,
            coverage,
            detectable.Count,
            options,
            requested,
            overhang,
            scale,
            NoTapeReason);
    }

    /// <summary>The detection a snapshot slice runs under: this server's defaults, swing only.</summary>
    /// <param name="resolutionMinutes">The bar size in minutes.</param>
    /// <returns>The options and the methods, exactly as a call naming none of them resolves.</returns>
    internal (KeyLevelOptions Options, IReadOnlyList<ILevelMethod> Requested) Defaults(int resolutionMinutes) =>
        (KeyLevelTools.ResolveDetection(_detection, null, null, null) with { ResolutionMinutes = resolutionMinutes },
            KeyLevelTools.ResolveMethods(_levelMethods, null));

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
            // In this type, for the reason PassthroughIndicatorTools gives: VenueFailureReportingTests walks
            // each tool type's own route to the venue.
            throw new McpException("The venue could not answer: " + ex.Message);
        }
    }
}
