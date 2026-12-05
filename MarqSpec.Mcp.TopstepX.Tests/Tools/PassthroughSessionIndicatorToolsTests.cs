using FluentAssertions;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.Data;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Telemetry;
using MarqSpec.Mcp.TopstepX.Tests.MarketData;
using MarqSpec.Mcp.TopstepX.Tools;
using MarqSpec.Mcp.TopstepX.Venue;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;

namespace MarqSpec.Mcp.TopstepX.Tests.Tools;

/// <summary>
/// <c>get_session_indicators</c> and <c>get_session_indicator_at</c> in passthrough (gh#1056): every call
/// derives the sessions it needs, including a look-back of max(20, 3 warm-ups) sessions, computes in memory
/// and keeps nothing.
/// </summary>
public sealed class PassthroughSessionIndicatorToolsTests
{
    private const string Contract = "CON.F.US.EP.U26";
    private const int RthBuckets = 13;
    private const int EmaPeriod = 5;

    private static readonly DateOnly _firstDay = new(2026, 7, 13);
    private static readonly DateOnly _monday = new(2026, 8, 17);
    private static readonly DateOnly _wednesday = new(2026, 8, 19);
    private static readonly DateOnly _thursday = new(2026, 8, 20);

    private readonly HostTelemetry _telemetry = new();
    private readonly IOptions<MarketDataOptions> _options = Options.Create(new MarketDataOptions
    {
        Instruments = "ES,NQ",
        MaxRows = 5_000,
        SessionCloseCentral = "16:00",
    });

    private readonly BarSessionCalendar _calendar = BarSessionCalendar.Parse("16:00", []);

    // Thursday noon: Thursday's rth has not closed, every weekday from 13 July to Wednesday has.
    private readonly FakeTimeProvider _clock =
        new(MarketClock.FromMarket(_thursday, new TimeOnly(12, 0)).ToUniversalTime());

    [Theory]
    [InlineData(3, 20)]
    [InlineData(7, 21)]
    [InlineData(10, 30)]
    public void TheLookBack_IsThreeWarmups_WithAFloorOf20Sessions(int emaPeriod, int expected)
    {
        // Literal numbers: this is the rule the operator chose on gh#1056 and the descriptions promise.
        IIndicator ema = Catalog(emaPeriod).Resolve("ema", null);

        PassthroughSessionIndicatorTools.LookbackSessions(ema).Should().Be(expected);
    }

    [Fact]
    public async Task GetSessionIndicators_ComputesFromTwentySessionsBeforeTheWindow()
    {
        IndicatorCatalog catalog = Catalog();
        PassthroughSessionIndicatorTools tools = Tools(Gateway(), catalog);

        ToolPayloads.SessionIndicatorSeries series = await tools.GetSessionIndicators(
            "ES", "rth", "ema", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        // The window holds Monday to Wednesday; the look-back is the 20 sessions before Monday, and nothing
        // earlier. EMA is seeded from the first session read, so the seed shows in the values.
        List<Bar> read = [.. SessionBarsAsBars().TakeLast(20 + 3)];
        IReadOnlyList<decimal?> expected = catalog.Resolve("ema", null).Compute(read);

        series.Indicator.Should().Be("ema");
        series.Period.Should().Be(EmaPeriod);
        series.Values.Select(v => v.TradeDate).Should().Equal(_monday, _monday.AddDays(1), _wednesday);
        series.Values.Select(v => v.T).Should().Equal(read.TakeLast(3).Select(b => b.OpenTime));
        series.Values.Select(v => v.V).Should().Equal(expected.TakeLast(3).Select(v => Rounded(v)!.Value));
        series.Contracts.Span.Should().Be(ToolPayloads.ContractSpan.SingleContract);
    }

    [Fact]
    public async Task GetSessionIndicators_ReadsTheVenueOnEveryCall()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionIndicatorTools tools = Tools(gateway, Catalog());

        ToolPayloads.SessionIndicatorSeries first = await tools.GetSessionIndicators(
            "ES", "rth", "atr", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);
        int afterFirst = gateway.BarRequests;
        ToolPayloads.SessionIndicatorSeries second = await tools.GetSessionIndicators(
            "ES", "rth", "atr", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        afterFirst.Should().BeGreaterThan(0);
        gateway.BarRequests.Should().BeGreaterThan(afterFirst, "a second identical call asks the venue again");
        second.Should().BeEquivalentTo(first);
    }

    [Fact]
    public async Task GetSessionIndicatorAt_AnswersFromTheLastClosedSession_WithItsLookBack()
    {
        IndicatorCatalog catalog = Catalog();
        PassthroughSessionIndicatorTools tools = Tools(Gateway(), catalog);

        // Thursday's session is still running at 11:00, so Wednesday's is the last one closed.
        ToolPayloads.SessionIndicatorReading reading = await tools.GetSessionIndicatorAt(
            "ES",
            "rth",
            "ema",
            MarketClock.FromMarket(_thursday, new TimeOnly(11, 0)).ToUniversalTime(),
            cancellationToken: CancellationToken.None);

        List<Bar> read = [.. SessionBarsAsBars().TakeLast(20 + 1)];
        IReadOnlyList<decimal?> expected = catalog.Resolve("ema", null).Compute(read);

        reading.TradeDate.Should().Be(_wednesday);
        reading.BucketStart.Should().Be(read[^1].OpenTime);
        reading.ContractId.Should().Be(Contract);
        reading.Value.Should().Be(Rounded(expected[^1]));
    }

    [Fact]
    public async Task GetSessionIndicatorAt_ReadsTheAnsweringSession_PlusTheWholeLookBack()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionIndicatorTools tools = Tools(gateway, Catalog());

        await tools.GetSessionIndicatorAt(
            "ES",
            "rth",
            "ema",
            MarketClock.FromMarket(_thursday, new TimeOnly(11, 0)).ToUniversalTime(),
            cancellationToken: CancellationToken.None);

        // Wednesday answers and the 20 sessions before it are the look-back: 21 sessions, so the read starts at
        // the open of the 21st-last trading day and not a session later or earlier.
        List<DateOnly> days = [.. TradingDays()];
        DateTimeOffset firstOpen = MarketClock.FromMarket(days[^21], new TimeOnly(8, 30)).ToUniversalTime();
        DateTimeOffset closeBefore = MarketClock.FromMarket(days[^22], new TimeOnly(15, 0)).ToUniversalTime();
        gateway.EarliestRequestedStart.Should().NotBeNull();
        gateway.EarliestRequestedStart!.Value.Should().BeOnOrBefore(firstOpen)
            .And.BeOnOrAfter(closeBefore, "the 22nd-last session is not part of the look-back");
    }

    [Fact]
    public async Task GetSessionIndicatorAt_RefusesALookBackThatRunsOutOfCalendar_BeforeAskingTheVenue()
    {
        // Every weekday from May to 12 August declared a holiday: 99 calendar days back from Thursday hold only
        // five rth sessions, fewer than the 21 the reading needs.
        List<string> holidays = [];
        for (DateOnly day = new(2026, 5, 1); day <= new DateOnly(2026, 8, 12); day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                holidays.Add(day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        CountingGateway gateway = Gateway();
        PassthroughSessionIndicatorTools tools = Tools(
            gateway, Catalog(), calendar: BarSessionCalendar.Parse("16:00", holidays));

        Func<Task> call = () => tools.GetSessionIndicatorAt(
            "ES",
            "rth",
            "ema",
            MarketClock.FromMarket(_thursday, new TimeOnly(11, 0)).ToUniversalTime(),
            cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The look-back of 21 rth sessions reaches past the 99 calendar days*Ask for a shorter period.");
        gateway.BarRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetSessionIndicators_RefusesALookBackPastTheBaseBucketCap_BeforeAskingTheVenue()
    {
        // A one-minute base: a 60-period EMA looks back 180 sessions, about 250 calendar days of one-minute
        // buckets, past the 250,000-bucket detection cap.
        IOptions<MarketDataOptions> options = Options.Create(new MarketDataOptions
        {
            Instruments = "ES,NQ",
            MaxRows = 5_000,
            SessionCloseCentral = "16:00",
            Sessions = new Dictionary<string, SessionOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["rth"] = new SessionOptions { Window = "08:30-15:00", BaseResolutionMinutes = 1 },
            },
        });
        CountingGateway gateway = Gateway();
        PassthroughSessionIndicatorTools tools = Tools(gateway, Catalog(60), options);

        Func<Task> call = () => tools.GetSessionIndicators(
            "ES", "rth", "ema", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("That window with its look-back needs * buckets*Ask for a shorter window or a shorter period.*");
        gateway.BarRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetSessionIndicatorAt_BeforeAnySessionWasRead_CannotMeasure()
    {
        PassthroughSessionIndicatorTools tools = Tools(Gateway(), Catalog());

        ToolPayloads.SessionIndicatorReading reading = await tools.GetSessionIndicatorAt(
            "ES", "rth", "ema", Midnight(_firstDay), cancellationToken: CancellationToken.None);

        reading.Should().Be(new ToolPayloads.SessionIndicatorReading(null, null, null, null));
    }

    [Fact]
    public async Task GetSessionIndicators_RefusesVwap_NamingVwapRolling_BeforeAskingTheVenue()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionIndicatorTools tools = Tools(gateway, Catalog());

        Func<Task> call = () => tools.GetSessionIndicators(
            "ES", "rth", "vwap", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>()).WithMessage("*vwap-rolling*");
        gateway.BarRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetSessionIndicators_RefusesAnUnknownSession()
    {
        Func<Task> call = () => Tools(Gateway(), Catalog()).GetSessionIndicators(
            "ES", "lunch", "atr", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>()).WithMessage("*rth*");
    }

    [Fact]
    public async Task GetSessionIndicators_ReportsAVenueFailure_AsTheVenue()
    {
        PassthroughSessionIndicatorTools tools = Tools(new UnconfiguredMarketDataGateway(), Catalog());

        Func<Task> call = () => tools.GetSessionIndicators(
            "ES", "rth", "atr", Midnight(_monday), Midnight(_thursday), cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The venue could not answer*")
            .WithMessage("*credentials*");
    }

    private static decimal? Rounded(decimal? value) =>
        value is { } v ? Math.Round(v, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero) : null;

    private static DateTimeOffset Midnight(DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static IEnumerable<DateOnly> TradingDays()
    {
        for (DateOnly day = _firstDay; day <= _wednesday; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                yield return day;
            }
        }
    }

    private static List<Bar> Rth(DateOnly day) =>
    [
        .. Enumerable.Range(0, RthBuckets).Select(i =>
        {
            DateTimeOffset open = MarketClock.FromMarket(day, new TimeOnly(8, 30)).ToUniversalTime().AddMinutes(30 * i);
            decimal mid = 5_000m + (day.DayNumber * 7 % 13) + (i % 5) - (i % 3);
            return new Bar(open, mid, mid + 3m + (i % 4), mid - 2m - (i % 3), mid + 0.5m, 500 + (10 * i), Contract);
        }),
    ];

    /// <summary>The session bars the base bars aggregate to, as bars, oldest first.</summary>
    private static List<Bar> SessionBarsAsBars() =>
    [
        .. TradingDays().Select(day =>
        {
            List<Bar> b = Rth(day);
            return new Bar(
                b[0].OpenTime, b[0].Open, b.Max(x => x.High), b.Min(x => x.Low), b[^1].Close, b.Sum(x => x.Volume), Contract);
        }),
    ];

    private static CountingGateway Gateway() =>
        new(new Dictionary<string, IEnumerable<Bar>>(StringComparer.Ordinal)
        {
            [Contract] = [.. TradingDays().SelectMany(Rth)],
        },
            Contract);

    private static IndicatorCatalog Catalog(int emaPeriod = EmaPeriod) =>
        new(Options.Create(new IndicatorOptions { AtrPeriod = 3, RsiPeriod = 3, EmaPeriod = emaPeriod }),
            BarSessionCalendar.Parse("16:00", []));

    private PassthroughSessionIndicatorTools Tools(
        IMarketDataGateway gateway,
        IndicatorCatalog catalog,
        IOptions<MarketDataOptions>? options = null,
        BarSessionCalendar? calendar = null)
    {
        options ??= _options;
        calendar ??= _calendar;
        return new(new InstrumentResolver(new InstrumentRegistry(options), new StoreAvailabilityHolder()),
            new PassthroughSessionBarReader(
                BarCacheService.Passthrough(
                    gateway,
                    calendar,
                    new InstrumentRegistry(options),
                    new ContractDirectory(_clock),
                    _clock,
                    NullLogger<BarCacheService>.Instance,
                    _telemetry),
                calendar,
                _clock),
            catalog,
            new SessionCatalog(options, calendar),
            calendar,
            gateway,
            new ToolGuards(options));
    }
}
