using System.ComponentModel;
using System.Globalization;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_session_indicators</c> and <c>get_session_indicator_at</c> when <c>Store__Mode</c> is
/// <c>Passthrough</c> (gh#1056): every call derives the session bars it needs from the venue, computes the
/// indicator in memory and keeps nothing.
/// </summary>
/// <remarks>
/// <para>
/// <b>The look-back counts sessions, and it is three warm-ups with a floor of 20</b>, the operator's answer on
/// gh#1056. A 14-period RSI reads 45 sessions before the window. The bar indicators' floor of 200 would cost
/// ten months of base bars on every call, most of which the vendor no longer holds at the session's base
/// resolution; a period whose warm-up the vendor's history cannot cover simply cannot measure.
/// </para>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, so it is never published beside
/// <see cref="SessionIndicatorTools"/>. Same names, parameters and payloads; the descriptions say what this
/// mode does instead of a store.
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="sessions">The read-through session-bar reader.</param>
/// <param name="catalog">The indicator catalogue.</param>
/// <param name="sessionCatalog">The closed vocabulary of session names.</param>
/// <param name="calendar">The session calendar every trade-date list is walked off.</param>
/// <param name="gateway">Read for its venue id, the first part of a series key, and not kept.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
public sealed class PassthroughSessionIndicatorTools(
    InstrumentResolver resolver,
    PassthroughSessionBarReader sessions,
    IndicatorCatalog catalog,
    SessionCatalog sessionCatalog,
    BarSessionCalendar calendar,
    IMarketDataGateway gateway,
    ToolGuards guards)
{
    /// <summary>The fewest sessions read before the window, whatever the period.</summary>
    public const int MinimumLookbackSessions = 20;

    /// <summary>How many warm-ups the look-back covers.</summary>
    public const int LookbackWarmups = 3;

    private const string Computed =
        "This server keeps no store: EVERY call reads the base bars for the window's sessions and for a look-back "
        + "of max(20, 3 x the indicator's warm-up) sessions before it from the vendor, derives the session bars, "
        + "computes the indicator in memory and keeps nothing. period counts SESSIONS: an sma at 20 over rth is "
        + "twenty trading days. A session that could not be built whole is skipped, not filled, and a trade date "
        + "where the indicator cannot measure yet is ABSENT rather than zero. A period whose warm-up reaches "
        + "past the vendor's history cannot measure; a look-back too long for the calendar or for the base-bucket "
        + "cap is an error naming a shorter period. A smoothed indicator is seeded from the start of the "
        + "look-back, so its late decimals can differ from a server that keeps a store. Values are never "
        + "smoothed across a contract roll. Known indicators on a session series: atr, rsi, sma, ema, macd, "
        + "macd-signal, macd-histogram, bb-upper, bb-middle, bb-lower, vwap-rolling, adx, plus-di, minus-di. "
        + "`vwap` is NOT among them and asking for it is an error naming vwap-rolling. Any other unknown name is "
        + "an error listing these. The session name is a closed vocabulary: an unknown one is an error listing "
        + "the configured names.";

    private const string PeriodText =
        "Which configured period to read, e.g. 200. Omit for the indicator's primary configured period. Only "
        + "periods the operator configured are readable: any other is an error listing the configured ones. For "
        + "macd, macd-signal and macd-histogram this is the SLOW length.";

    private readonly InstrumentResolver _resolver = resolver;
    private readonly PassthroughSessionBarReader _sessions = sessions;
    private readonly IndicatorCatalog _catalog = catalog;
    private readonly SessionCatalog _sessionCatalog = sessionCatalog;
    private readonly BarSessionCalendar _calendar = calendar;
    private readonly string _venue = gateway.VenueId;
    private readonly ToolGuards _guards = guards;

    /// <summary>How many sessions are read before the first one asked about.</summary>
    /// <param name="indicator">The resolved indicator.</param>
    /// <returns><c>max(20, 3 × WarmupBars)</c>.</returns>
    public static int LookbackSessions(IIndicator indicator)
    {
        ArgumentNullException.ThrowIfNull(indicator);
        return Math.Max(MinimumLookbackSessions, LookbackWarmups * indicator.WarmupBars);
    }

    /// <summary>Computes a whole-session indicator series for a window, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="session">The session name.</param>
    /// <param name="indicator">The indicator name.</param>
    /// <param name="fromUtc">The window start, inclusive.</param>
    /// <param name="toUtc">The window end, exclusive.</param>
    /// <param name="period">The configured period to read, or null for the primary one.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>One value per trade date that has one, ascending.</returns>
    [McpServerTool(
        Name = "get_session_indicators", ReadOnly = true, Idempotent = true, Title = "Get session indicators")]
    [Description(
        "Computes an indicator series over WHOLE SESSIONS: one value per trade date, not per bar. " + Computed
        + " Only sessions lying wholly inside the window are answered for, and the window must contain at least "
        + "one whole session. `contracts.span` says whether the window's sessions contain a roll; Unknown means "
        + "no session bar inside the window could be built.")]
    public async Task<ToolPayloads.SessionIndicatorSeries> GetSessionIndicators(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description(
            "The session name: full, rth, asia or europe as shipped, or any name the operator configured.")]
        string session,
        [Description("The indicator name, e.g. rsi.")] string indicator,
        [Description("Window start, ISO-8601 UTC, inclusive.")] DateTimeOffset fromUtc,
        [Description("Window end, ISO-8601 UTC, exclusive.")] DateTimeOffset toUtc,
        [Description(PeriodText)] int? period = null,
        CancellationToken cancellationToken = default)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        SessionDefinition definition = Definition(session);
        SessionWindowPlan plan = _guards.ValidateSessionWindow(fromUtc, toUtc, definition, _calendar);
        IIndicator resolved = ResolveIndicator(instrument, definition, indicator, period);

        IReadOnlyList<DateOnly> asked = plan.TradeDates;
        BarRange firstWindow = SessionWindows.WindowFor(_calendar, definition, asked[0])
            ?? throw new InvalidOperationException("A planned trade date has no session window.");
        IReadOnlyList<DateOnly> lookback = Walk(definition, firstWindow.Start, LookbackSessions(resolved));

        List<DateOnly> dates = [.. lookback.Where(d => d < asked[0]), .. asked];
        CheckSpan(definition, dates);

        SessionBarReadResult read = await ReadAsync(instrument, definition, dates, cancellationToken)
            .ConfigureAwait(false);

        HashSet<DateOnly> inWindow = [.. asked];
        Dictionary<DateTimeOffset, DateOnly> tradeDateByOpen = read.Bars.ToDictionary(b => b.OpenUtc, b => b.TradeDate);

        List<ToolPayloads.SessionIndicatorPoint> values = [];
        foreach ((Bar bar, decimal? value) in PassthroughIndicatorTools.Compute(resolved, ToBars(read.Bars)))
        {
            DateOnly tradeDate = tradeDateByOpen[bar.OpenTime];
            if (value is { } measured && inWindow.Contains(tradeDate))
            {
                values.Add(new ToolPayloads.SessionIndicatorPoint(tradeDate, bar.OpenTime, measured));
            }
        }

        return new ToolPayloads.SessionIndicatorSeries(
            instrument.Symbol,
            definition.Name,
            resolved.Name,
            resolved.Period,
            values,
            ToolPayloads.ToSessionCoverage([.. read.Bars.Where(b => inWindow.Contains(b.TradeDate))]));
    }

    /// <summary>Computes one whole-session indicator value as of a moment, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="session">The session name.</param>
    /// <param name="indicator">The indicator name.</param>
    /// <param name="asOfUtc">The moment.</param>
    /// <param name="period">The configured period to read, or null for the primary one.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The reading, or an empty one when the indicator cannot measure.</returns>
    [McpServerTool(
        Name = "get_session_indicator_at", ReadOnly = true, Idempotent = true, Title = "Get session indicator as of")]
    [Description(
        "Computes one whole-session indicator value as of a moment, from the last session that had CLOSED at or "
        + "before it; a session still in progress is never answered from. " + Computed + " Cannot-measure "
        + "DROPS the `value` KEY instead of sending null, so the whole reading arrives as `{}`: test whether the "
        + "key is THERE. An absent value means CANNOT MEASURE, never zero and never neutral. `tradeDate` names "
        + "the session the value belongs to and `contractId` the contract behind it.")]
    public async Task<ToolPayloads.SessionIndicatorReading> GetSessionIndicatorAt(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description(
            "The session name: full, rth, asia or europe as shipped, or any name the operator configured.")]
        string session,
        [Description("The indicator name, e.g. atr.")] string indicator,
        [Description("The moment, ISO-8601 UTC.")] DateTimeOffset asOfUtc,
        [Description(PeriodText)] int? period = null,
        CancellationToken cancellationToken = default)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        SessionDefinition definition = Definition(session);
        IIndicator resolved = ResolveIndicator(instrument, definition, indicator, period);

        // The session the answer comes from, plus the look-back before it.
        IReadOnlyList<DateOnly> dates = Walk(definition, asOfUtc.ToUniversalTime(), LookbackSessions(resolved) + 1);
        CheckSpan(definition, dates);

        SessionBarReadResult read = await ReadAsync(instrument, definition, dates, cancellationToken)
            .ConfigureAwait(false);

        Dictionary<DateTimeOffset, DateOnly> tradeDateByOpen = read.Bars.ToDictionary(b => b.OpenUtc, b => b.TradeDate);

        ToolPayloads.SessionIndicatorReading reading = new(null, null, null, null);
        foreach ((Bar bar, decimal? value) in PassthroughIndicatorTools.Compute(resolved, ToBars(read.Bars)))
        {
            if (value is { } measured)
            {
                reading = new(measured, tradeDateByOpen[bar.OpenTime], bar.OpenTime, bar.ContractId);
            }
        }

        return reading;
    }

    private static List<Bar> ToBars(IReadOnlyList<SessionBar> bars) =>
        [.. bars.OrderBy(b => b.OpenUtc)
            .Select(b => new Bar(b.OpenUtc, b.Open, b.High, b.Low, b.Close, b.Volume, b.ContractId))];

    private SessionDefinition Definition(string session) =>
        ExceptionTranslation.Try(
            () => _sessionCatalog.Resolve(session),
            static ex => ex is KeyNotFoundException or ArgumentException);

    private IIndicator ResolveIndicator(InstrumentId instrument, SessionDefinition definition, string name, int? period) =>
        ExceptionTranslation.Try(
            () => _catalog.ResolveFor(new SeriesKey.Session(_venue, instrument.Symbol, definition.Name), name, period),
            static ex => ex is KeyNotFoundException or ArgumentException);

    /// <summary>The last <paramref name="count"/> sessions closed by a moment, or a refusal naming the look-back.</summary>
    private IReadOnlyList<DateOnly> Walk(SessionDefinition definition, DateTimeOffset closedBy, int count)
    {
        try
        {
            return SessionWindows.LastClosedTradeDates(_calendar, definition, closedBy, count);
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "count")
        {
            throw new McpException(
                "The look-back of " + count.ToString(CultureInfo.InvariantCulture) + " " + definition.Name
                + " sessions reaches past the " + SessionWindows.LastClosedWalkSpanDays(count)
                    .ToString(CultureInfo.InvariantCulture)
                + " calendar days this server walks back over. Ask for a shorter period.");
        }
    }

    /// <summary>Refuses a read whose base buckets are past the detection cap, before the venue is asked.</summary>
    private void CheckSpan(SessionDefinition definition, IReadOnlyList<DateOnly> dates)
    {
        BarRange first = SessionWindows.WindowFor(_calendar, definition, dates[0])
            ?? throw new InvalidOperationException("A walked trade date has no session window.");
        BarRange last = SessionWindows.WindowFor(_calendar, definition, dates[^1])
            ?? throw new InvalidOperationException("A walked trade date has no session window.");

        ToolGuards.ValidateBucketSpan(
            new BarRange(first.Start.ToUniversalTime(), last.End.ToUniversalTime()),
            definition.BaseResolutionMinutes,
            "That window with its look-back",
            "Ask for a shorter window or a shorter period.");
    }

    private async Task<SessionBarReadResult> ReadAsync(
        InstrumentId instrument,
        SessionDefinition definition,
        IReadOnlyList<DateOnly> tradeDates,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _sessions.GetAsync(instrument, definition, tradeDates, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (VenueException ex)
        {
            throw new McpException("The venue could not answer: " + ex.Message);
        }
    }
}
