using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;

namespace MarqSpec.Mcp.TopstepX.MarketData;

/// <summary>
/// Derives session bars from base bars read for this call, and keeps nothing: the <c>Store__Mode=Passthrough</c>
/// counterpart of <see cref="SessionBarService"/> (gh#1056, ADR-0029).
/// </summary>
/// <remarks>
/// <para>
/// <b>The same judgements, without the store.</b> A session that has not closed is
/// <see cref="SessionBarAbsence.NotClosed"/>; the closed ones are served by ONE covering base read from the first
/// open to the last close, at the session's base resolution; and <see cref="SessionBarAggregator"/> decides,
/// unchanged, which are whole and which are absent with a reason. What <see cref="SessionBarService"/> adds on
/// top (the upsert, the reconcile, the provenance discard and the projection) is all about the store, and none
/// of it applies.
/// </para>
/// <para>
/// <b>Complete or absent, never partial</b>, exactly as in persistent mode: the aggregator is the one that
/// refuses, and it is the same code. A session the vendor's history no longer reaches is
/// <see cref="SessionBarAbsence.Incomplete"/>, not a short bar.
/// </para>
/// </remarks>
/// <param name="bars">The read-through bar reader, built by <see cref="BarCacheService.Passthrough"/>.</param>
/// <param name="calendar">The session calendar deciding which buckets a window expects.</param>
/// <param name="clock">The clock deciding which sessions have closed.</param>
public sealed class PassthroughSessionBarReader(
    BarCacheService bars,
    BarSessionCalendar calendar,
    TimeProvider clock)
{
    private readonly BarCacheService _bars = bars;
    private readonly BarSessionCalendar _calendar = calendar;
    private readonly TimeProvider _clock = clock;

    /// <summary>Derives one session bar per closed trade date, and says why the others have none.</summary>
    /// <param name="instrument">The instrument.</param>
    /// <param name="definition">The session being derived.</param>
    /// <param name="tradeDates">The trade dates to answer for, each once.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    /// <returns>The bars, the absences, and what the base read cost.</returns>
    /// <exception cref="ArgumentException"><paramref name="tradeDates"/> names a date more than once.</exception>
    /// <exception cref="Venue.VenueException">The base read could not resolve or reach the venue.</exception>
    public async Task<SessionBarReadResult> GetAsync(
        InstrumentId instrument,
        SessionDefinition definition,
        IReadOnlyList<DateOnly> tradeDates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(tradeDates);

        HashSet<DateOnly> asked = [];
        foreach (DateOnly repeated in tradeDates)
        {
            if (!asked.Add(repeated))
            {
                throw new ArgumentException(
                    "The trade date " + repeated.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                    + " was asked for more than once; ask for each date once.",
                    nameof(tradeDates));
            }
        }

        DateTimeOffset now = _clock.GetUtcNow();

        List<DateOnly> closed = [];
        Dictionary<DateOnly, BarRange> windows = [];
        Dictionary<DateOnly, SessionBarOutcome> absences = [];

        foreach (DateOnly tradeDate in tradeDates)
        {
            if (SessionWindows.WindowFor(_calendar, definition, tradeDate) is { } window && window.End <= now)
            {
                windows[tradeDate] = window;
                closed.Add(tradeDate);
                continue;
            }

            absences[tradeDate] = SessionBarOutcome.Absent(tradeDate, SessionBarAbsence.NotClosed, 0, 0);
        }

        // Nothing has closed: a read that can only answer "not yet" does not reach the venue.
        if (closed.Count == 0)
        {
            return SessionBarService.Verified(
                tradeDates,
                [],
                SessionBarService.InAskedOrder(tradeDates, absences),
                0,
                0,
                HistoryCandidates.NotDecidedHere);
        }

        DateOnly firstClosed = closed.Min();
        DateOnly lastClosed = closed.Max();

        BarReadResult read = await _bars.GetBarsAsync(
            instrument,
            definition.BaseResolutionMinutes,
            new BarRange(windows[firstClosed].Start.ToUniversalTime(), windows[lastClosed].End.ToUniversalTime()),
            cancellationToken).ConfigureAwait(false);

        List<SessionBar> derived = [];
        foreach (SessionBarOutcome outcome in SessionBarAggregator.Aggregate(read.Bars, _calendar, definition, closed))
        {
            if (outcome.Bar is { } bar)
            {
                derived.Add(bar);
            }
            else
            {
                absences[outcome.TradeDate] = outcome;
            }
        }

        derived.Sort(static (left, right) => left.TradeDate.CompareTo(right.TradeDate));

        return SessionBarService.Verified(
            tradeDates,
            derived,
            SessionBarService.InAskedOrder(tradeDates, absences),
            read.FetchedBuckets,
            read.VenueRequests,
            read.History);
    }
}
