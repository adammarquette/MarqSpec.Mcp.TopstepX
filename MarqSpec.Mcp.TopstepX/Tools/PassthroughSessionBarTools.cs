using System.ComponentModel;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Venue;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tools;

/// <summary>
/// <c>get_session_bars</c> and <c>get_latest_session_bars</c> when <c>Store__Mode</c> is <c>Passthrough</c>
/// (gh#1056): every call reads the base bars from the venue and derives the sessions from them, and nothing
/// is kept.
/// </summary>
/// <remarks>
/// <para>
/// <b>Not an <see cref="McpServerToolTypeAttribute"/></b>, so the assembly scan never publishes it beside
/// <see cref="SessionBarTools"/>; <c>Program.AddMcpServer</c> adds it by name, and only in passthrough.
/// </para>
/// <para>
/// <b>Same names, same parameters, same payload</b> as <see cref="SessionBarTools"/>, and the same refusals:
/// the window and count guards are shared, and the aggregation is the same code, so a session is still whole
/// or absent with a reason. What differs is the description, which here says the base bars are read from the
/// vendor on every call rather than from a cache.
/// </para>
/// </remarks>
/// <param name="resolver">Turns a caller's symbol into an instrument.</param>
/// <param name="sessions">The read-through session-bar reader.</param>
/// <param name="catalog">The closed vocabulary of session names.</param>
/// <param name="calendar">The session calendar every trade-date list is walked off.</param>
/// <param name="guards">The request-shape checks the whole tool surface shares.</param>
/// <param name="clock">The clock <c>get_latest_session_bars</c> anchors on.</param>
public sealed class PassthroughSessionBarTools(
    InstrumentResolver resolver,
    PassthroughSessionBarReader sessions,
    SessionCatalog catalog,
    BarSessionCalendar calendar,
    ToolGuards guards,
    TimeProvider clock)
{
    private const string Derived =
        "This server keeps no store: EVERY call reads the session's base bars from the vendor, paced with every "
        + "other history read, and derives the session bars from them; nothing is cached between calls. A "
        + "session bar exists ONLY when every base bucket the calendar expects inside the session came back and "
        + "all of them came from one contract. Otherwise the trade date is listed under `absent` with a reason "
        + "(Incomplete, SpansRoll or NotClosed) and never as a partial bar. Incomplete includes a session older "
        + "than the vendor's history reaches. `venueRequests` counts the history requests this call made; "
        + "`fetchedBuckets` is always 0 because nothing is written. `contracts.span` is SingleContract, "
        + "SpansRoll or Unknown; each session bar comes from exactly one contract, so a roll falls BETWEEN two "
        + "trade dates, and Unknown means no session bar could be built. `history.selection` says whether the "
        + "base bars were chosen from the contracts the product's cycle names, as on get_bars. "
        + "`available.earliest` and `available.latest` are the first and last session open returned, omitted "
        + "when none was built. The session name is a closed vocabulary: an unknown one is an error listing "
        + "the configured names.";

    private readonly InstrumentResolver _resolver = resolver;
    private readonly PassthroughSessionBarReader _sessions = sessions;
    private readonly SessionCatalog _catalog = catalog;
    private readonly BarSessionCalendar _calendar = calendar;
    private readonly ToolGuards _guards = guards;
    private readonly TimeProvider _clock = clock;

    /// <summary>Reads one session bar per whole session inside a window, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="session">The session name.</param>
    /// <param name="fromUtc">The window start, inclusive.</param>
    /// <param name="toUtc">The window end, exclusive.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The session bars, the absences, and what the read cost.</returns>
    [McpServerTool(Name = "get_session_bars", ReadOnly = true, Idempotent = true, Title = "Get session bars")]
    [Description(
        "Reads one OHLCV bar per whole trading session over a time window: the day, the overnight, or any "
        + "named slice of it. " + Derived + " Only sessions lying WHOLLY inside the window are returned; a "
        + "session the window clips is left out, and a trade date in neither list is not a trading day. The "
        + "window MUST contain at least one whole session, and a refusal names the nearest whole session's "
        + "bounds. Never returns a truncated series: a window over the row cap on trade dates or the cap on "
        + "base buckets underneath them is refused with the real count.")]
    public async Task<ToolPayloads.SessionBarSeries> GetSessionBars(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description(
            "The session name: full, rth, asia or europe as shipped, or any name the operator configured.")]
        string session,
        [Description("Window start, ISO-8601 UTC, inclusive.")] DateTimeOffset fromUtc,
        [Description("Window end, ISO-8601 UTC, exclusive.")] DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        SessionDefinition definition = Definition(session);
        SessionWindowPlan plan = _guards.ValidateSessionWindow(fromUtc, toUtc, definition, _calendar);

        SessionBarReadResult result = await ReadAsync(
            instrument, definition, plan.TradeDates, cancellationToken).ConfigureAwait(false);

        return Payload(instrument, definition, result);
    }

    /// <summary>Reads the most recent closed session bars, straight from the venue.</summary>
    /// <param name="symbol">The instrument symbol.</param>
    /// <param name="session">The session name.</param>
    /// <param name="count">How many closed sessions.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The session bars, the absences, and what the read cost.</returns>
    [McpServerTool(
        Name = "get_latest_session_bars", ReadOnly = true, Idempotent = true, Title = "Get latest session bars")]
    [Description(
        "Reads the most recent CLOSED session bars for an instrument, anchored on the last session whose close "
        + "is at or before now and NEVER the one in progress. This is usually the tool to reach for over "
        + "get_session_bars, which needs explicit dates. " + Derived + " NotClosed cannot appear here: only "
        + "closed sessions are asked about. Never returns a truncated series. A count over the row cap, one the "
        + "calendar holds too few closed sessions for, or one whose sessions span more base buckets than one "
        + "read will enumerate is refused naming it; ask for fewer sessions.")]
    public async Task<ToolPayloads.SessionBarSeries> GetLatestSessionBars(
        [Description("The instrument symbol, e.g. ES.")] string symbol,
        [Description(
            "The session name: full, rth, asia or europe as shipped, or any name the operator configured.")]
        string session,
        [Description("How many closed sessions to return, oldest first.")] int count,
        CancellationToken cancellationToken)
    {
        InstrumentId instrument = _resolver.Resolve(symbol);
        SessionDefinition definition = Definition(session);
        IReadOnlyList<DateOnly> tradeDates =
            _guards.ValidateSessionCount(count, definition, _calendar, _clock.GetUtcNow());

        SessionBarReadResult result = await ReadAsync(
            instrument, definition, tradeDates, cancellationToken).ConfigureAwait(false);

        return Payload(instrument, definition, result);
    }

    private SessionDefinition Definition(string session) =>
        ExceptionTranslation.Try(
            () => _catalog.Resolve(session),
            static ex => ex is KeyNotFoundException or ArgumentException);

    private static ToolPayloads.SessionBarSeries Payload(
        InstrumentId instrument,
        SessionDefinition definition,
        SessionBarReadResult result)
    {
        IReadOnlyList<ToolPayloads.SessionBarPoint> points = [.. result.Bars.Select(ToolPayloads.ToPoint)];
        return new(
            instrument.Symbol,
            definition.Name,
            definition.BaseResolutionMinutes,
            points,
            [.. result.Absent.Select(ToolPayloads.ToAbsence)],
            result.FetchedBuckets,
            result.VenueRequests,
            ToolPayloads.ToSessionCoverage(result.Bars),
            result.History,
            ToolPayloads.ToAvailableRange(points));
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
