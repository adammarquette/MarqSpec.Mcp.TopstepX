using FluentAssertions;
using MarqSpec.Mcp.TopstepX.Configuration;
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
/// <c>get_session_bars</c> and <c>get_latest_session_bars</c> in passthrough (gh#1056): every call reads the
/// base bars from the venue and derives the sessions, complete or absent with a reason, and keeps nothing.
/// </summary>
public sealed class PassthroughSessionBarToolsTests
{
    private const string Contract = "CON.F.US.EP.U26";
    private const int RthBuckets = 13; // 08:30-15:00 at 30 minutes.

    private static readonly DateOnly _monday = new(2026, 8, 17);
    private static readonly DateOnly _tuesday = new(2026, 8, 18);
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

    // Thursday noon: Thursday's rth has not closed, the three before it have.
    private readonly FakeTimeProvider _clock =
        new(MarketClock.FromMarket(_thursday, new TimeOnly(12, 0)).ToUniversalTime());

    [Fact]
    public async Task GetSessionBars_DerivesWholeSessions_AndNamesTheRest()
    {
        PassthroughSessionBarTools tools = Tools(Gateway());

        ToolPayloads.SessionBarSeries series = await tools.GetSessionBars(
            "ES", "rth", Midnight(_monday), Midnight(_thursday.AddDays(1)), CancellationToken.None);

        series.Session.Should().Be("rth");
        series.BaseResolutionMinutes.Should().Be(30);
        series.Bars.Select(b => b.TradeDate).Should().Equal(_monday, _wednesday);
        series.Absent.Should().BeEquivalentTo(
        [
            new ToolPayloads.SessionAbsence(_tuesday, SessionBarAbsence.Incomplete, RthBuckets, 1),
            new ToolPayloads.SessionAbsence(_thursday, SessionBarAbsence.NotClosed, 0, 0),
        ]);

        List<Bar> monday = Rth(_monday);
        ToolPayloads.SessionBarPoint bar = series.Bars[0];
        bar.T.Should().Be(monday[0].OpenTime);
        bar.CloseUtc.Should().Be(monday[^1].OpenTime.AddMinutes(30));
        bar.O.Should().Be(monday[0].Open);
        bar.H.Should().Be(monday.Max(b => b.High));
        bar.L.Should().Be(monday.Min(b => b.Low));
        bar.C.Should().Be(monday[^1].Close);
        bar.V.Should().Be(monday.Sum(b => b.Volume));
        series.Contracts.Span.Should().Be(ToolPayloads.ContractSpan.SingleContract);
    }

    [Fact]
    public async Task GetSessionBars_ReadsTheVenueOnEveryCall_AndKeepsNothing()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionBarTools tools = Tools(gateway);

        ToolPayloads.SessionBarSeries first = await tools.GetSessionBars(
            "ES", "rth", Midnight(_monday), Midnight(_thursday), CancellationToken.None);
        int afterFirst = gateway.BarRequests;
        ToolPayloads.SessionBarSeries second = await tools.GetSessionBars(
            "ES", "rth", Midnight(_monday), Midnight(_thursday), CancellationToken.None);

        afterFirst.Should().BeGreaterThan(0);
        gateway.BarRequests.Should().BeGreaterThan(afterFirst, "a second identical call asks the venue again");
        first.FetchedBuckets.Should().Be(0, "nothing is written");
        first.VenueRequests.Should().BeGreaterThan(0);
        second.Bars.Should().BeEquivalentTo(first.Bars, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task GetSessionBars_OnlySessionsThatHaveNotClosed_DoNotReachTheVenue()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionBarTools tools = Tools(gateway);

        ToolPayloads.SessionBarSeries series = await tools.GetSessionBars(
            "ES", "rth", Midnight(_thursday), Midnight(_thursday.AddDays(1)), CancellationToken.None);

        series.Bars.Should().BeEmpty();
        series.Absent.Should().ContainSingle().Which.Reason.Should().Be(SessionBarAbsence.NotClosed);
        gateway.BarRequests.Should().Be(0);
        gateway.ContractRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetLatestSessionBars_ReturnsTheLastClosedSessions_NeverTheOneInProgress()
    {
        PassthroughSessionBarTools tools = Tools(Gateway());

        ToolPayloads.SessionBarSeries series = await tools.GetLatestSessionBars(
            "ES", "rth", 2, CancellationToken.None);

        series.Bars.Select(b => b.TradeDate).Should().Equal(_wednesday);
        series.Absent.Should().ContainSingle().Which.Should().Be(
            new ToolPayloads.SessionAbsence(_tuesday, SessionBarAbsence.Incomplete, RthBuckets, 1));
    }

    [Fact]
    public async Task GetSessionBars_RefusesAnUnknownSession_BeforeAskingTheVenue()
    {
        CountingGateway gateway = Gateway();
        PassthroughSessionBarTools tools = Tools(gateway);

        Func<Task> call = () => tools.GetSessionBars(
            "ES", "lunch", Midnight(_monday), Midnight(_thursday), CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>()).WithMessage("*rth*");
        gateway.BarRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetSessionBars_ReportsAVenueFailure_AsTheVenue()
    {
        PassthroughSessionBarTools tools = Tools(new UnconfiguredMarketDataGateway());

        Func<Task> call = () => tools.GetSessionBars(
            "ES", "rth", Midnight(_monday), Midnight(_thursday), CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The venue could not answer*")
            .WithMessage("*credentials*");
    }

    [Fact]
    public async Task TheReader_RefusesARepeatedTradeDate()
    {
        PassthroughSessionBarReader reader = Reader(Gateway());
        SessionDefinition rth = new SessionCatalog(_options, _calendar).Resolve("rth");

        Func<Task> call = () => reader.GetAsync(
            new InstrumentRegistry(_options).Resolve("ES"), rth, [_monday, _monday], CancellationToken.None);

        (await call.Should().ThrowAsync<ArgumentException>()).WithMessage("*2026-08-17*");
    }

    private static DateTimeOffset Midnight(DateOnly day) =>
        new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static List<Bar> Rth(DateOnly day) =>
    [
        .. Enumerable.Range(0, RthBuckets).Select(i =>
        {
            DateTimeOffset open = MarketClock.FromMarket(day, new TimeOnly(8, 30)).ToUniversalTime().AddMinutes(30 * i);
            decimal mid = 5_000m + day.Day + (i % 5) - (i % 3);
            return new Bar(open, mid, mid + 3m + (i % 4), mid - 2m - (i % 3), mid + 0.5m, 500 + (10 * i), Contract);
        }),
    ];

    /// <summary>Monday and Wednesday whole, Tuesday missing its 10:00 bucket, Thursday's still printing.</summary>
    private static List<Bar> BaseBars() =>
    [
        .. Rth(_monday),
        .. Rth(_tuesday).Where((_, i) => i != 3),
        .. Rth(_wednesday),
        .. Rth(_thursday).Take(7),
    ];

    private static CountingGateway Gateway() =>
        new(new Dictionary<string, IEnumerable<Bar>>(StringComparer.Ordinal) { [Contract] = BaseBars() }, Contract);

    private PassthroughSessionBarReader Reader(IMarketDataGateway gateway) =>
        new(BarCacheService.Passthrough(
                gateway,
                _calendar,
                new InstrumentRegistry(_options),
                new ContractDirectory(_clock),
                _clock,
                NullLogger<BarCacheService>.Instance,
                _telemetry),
            _calendar,
            _clock);

    private PassthroughSessionBarTools Tools(IMarketDataGateway gateway) =>
        new(new InstrumentResolver(new InstrumentRegistry(_options), new StoreAvailabilityHolder()),
            Reader(gateway),
            new SessionCatalog(_options, _calendar),
            _calendar,
            new ToolGuards(_options),
            _clock);
}
