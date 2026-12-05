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
/// <c>get_key_levels</c> and <c>get_market_snapshot</c> in passthrough (gh#1056): every call reads the venue,
/// nothing is kept, and the payload is the persistent tool's.
/// </summary>
public sealed class PassthroughLevelAndSnapshotToolsTests
{
    private const string Contract = "CON.F.US.EP.Z26";
    private const int SessionBars = 60;

    private readonly HostTelemetry _telemetry = new();
    private readonly IOptions<MarketDataOptions> _options = Options.Create(new MarketDataOptions
    {
        Instruments = "ES,NQ",
        MaxRows = 5_000,
        SessionCloseCentral = "16:00",
    });

    private readonly BarSessionCalendar _calendar = BarSessionCalendar.Parse("16:00", []);
    private readonly FakeTimeProvider _clock = new(Bucket(SessionBars).AddMinutes(30));

    private static DateTimeOffset SessionStart =>
        MarketClock.FromMarket(new DateOnly(2026, 8, 18), new TimeOnly(9, 0)).ToUniversalTime();

    [Fact]
    public async Task GetKeyLevels_ReadsTheVenueOnEveryCall()
    {
        CountingGateway gateway = Gateway();
        PassthroughKeyLevelTools tools = KeyLevels(gateway);

        ToolPayloads.LevelSet first = await tools.GetKeyLevels("ES", 5, cancellationToken: CancellationToken.None);
        int afterFirst = gateway.BarRequests;
        ToolPayloads.LevelSet second = await tools.GetKeyLevels("ES", 5, cancellationToken: CancellationToken.None);

        afterFirst.Should().BeGreaterThan(0);
        gateway.BarRequests.Should().BeGreaterThan(afterFirst, "a second identical call asks the venue again");
        second.Should().BeEquivalentTo(first);
        first.Contracts.Span.Should().Be(ToolPayloads.ContractSpan.SingleContract);
    }

    [Fact]
    public async Task GetKeyLevels_DetectsOverTheNewestLookbackBars_Only()
    {
        PassthroughKeyLevelTools tools = KeyLevels(Gateway());

        ToolPayloads.LevelSet thirty = await tools.GetKeyLevels(
            "ES", 5, lookbackBars: 30, cancellationToken: CancellationToken.None);
        ToolPayloads.LevelSet all = await tools.GetKeyLevels(
            "ES", 5, lookbackBars: 500, cancellationToken: CancellationToken.None);

        // The read reaches well past 30 bars, so the tail is what keeps detection to the bars asked for.
        thirty.DetectedOverBars.Should().Be(30);
        all.DetectedOverBars.Should().Be(SessionBars, "500 asked, and the venue holds 60 closed bars");
    }

    [Fact]
    public async Task GetKeyLevels_LeavesTheBarInProgressOut()
    {
        // The clock sits half-way through bucket 66 with bars 0..59 served. Serve one more, in progress at
        // the clock, and it must not be detected over.
        List<Bar> withOpen = [.. Bars(), Bar(66)];
        _clock.SetUtcNow(Bucket(66).AddMinutes(2));
        PassthroughKeyLevelTools tools = KeyLevels(Gateway(withOpen));

        ToolPayloads.LevelSet levels = await tools.GetKeyLevels(
            "ES", 5, lookbackBars: 500, cancellationToken: CancellationToken.None);

        levels.DetectedOverBars.Should().Be(SessionBars);
    }

    [Fact]
    public async Task GetKeyLevels_VolumeMethods_AreAbsent_BecauseNoTapeIsKept()
    {
        PassthroughKeyLevelTools tools = KeyLevels(Gateway());

        ToolPayloads.LevelSet levels = await tools.GetKeyLevels(
            "ES",
            5,
            methods: "swing,volume-poc,volume-vah,volume-val,volume-traded",
            cancellationToken: CancellationToken.None);

        levels.Methods.Should().NotBeNull();
        levels.Methods!.Where(m => m.Name.StartsWith("volume-", StringComparison.Ordinal))
            .Should().HaveCount(4)
            .And.OnlyContain(m => m.AbsentReason == PassthroughKeyLevelTools.NoTapeReason && m.Levels.Count == 0);
        levels.Methods!.Single(m => m.Name == "swing").AbsentReason
            .Should().NotBe(PassthroughKeyLevelTools.NoTapeReason, "swing runs on bars, which this call read");
        PassthroughKeyLevelTools.NoTapeReason.Should().Be("no tape in passthrough");
    }

    [Fact]
    public async Task GetKeyLevels_VolumeMethods_SayNoTape_EvenWhenTheVenueReturnsNoBars()
    {
        PassthroughKeyLevelTools tools = KeyLevels(Gateway([]));

        ToolPayloads.LevelSet levels = await tools.GetKeyLevels(
            "ES",
            5,
            methods: "swing,volume-poc,volume-vah,volume-val,volume-traded",
            cancellationToken: CancellationToken.None);

        levels.DetectedOverBars.Should().Be(0);
        levels.Methods.Should().NotBeNull();
        levels.Methods!.Where(m => m.Name.StartsWith("volume-", StringComparison.Ordinal))
            .Should().HaveCount(4)
            .And.OnlyContain(m => m.AbsentReason == PassthroughKeyLevelTools.NoTapeReason && m.Levels.Count == 0,
                "passthrough never has a tape, so an empty read is not why the volume methods are absent");
        levels.Methods!.Single(m => m.Name == "swing").AbsentReason.Should().Be("no data");
    }

    [Fact]
    public async Task GetKeyLevels_RefusesAnUnknownMethod_BeforeAskingTheVenue()
    {
        CountingGateway gateway = Gateway();
        PassthroughKeyLevelTools tools = KeyLevels(gateway);

        Func<Task> call = () => tools.GetKeyLevels(
            "ES", 5, methods: "nope", cancellationToken: CancellationToken.None);

        await call.Should().ThrowAsync<McpException>();
        gateway.BarRequests.Should().Be(0);
        gateway.ContractRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetKeyLevels_ReportsAVenueFailure_AsTheVenue()
    {
        PassthroughKeyLevelTools tools = KeyLevels(new UnconfiguredMarketDataGateway());

        Func<Task> call = () => tools.GetKeyLevels("ES", 5, cancellationToken: CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The venue could not answer*")
            .WithMessage("*credentials*");
    }

    [Fact]
    public async Task GetMarketSnapshot_ReadsTheVenueOnEveryCall_InThePersistentShape()
    {
        CountingGateway gateway = Gateway();
        IndicatorCatalog catalog = Catalog();
        PassthroughSnapshotTools tools = Snapshot(gateway, catalog);

        ToolPayloads.MarketSnapshot first = await tools.GetMarketSnapshot(
            "ES", [5], 20, CancellationToken.None);
        int afterFirst = gateway.BarRequests;
        ToolPayloads.MarketSnapshot second = await tools.GetMarketSnapshot(
            "ES", [5], 20, CancellationToken.None);

        afterFirst.Should().BeGreaterThan(0);
        gateway.BarRequests.Should().BeGreaterThan(afterFirst);
        second.Should().BeEquivalentTo(first);

        ToolPayloads.ResolutionSnapshot slice = first.PerResolution.Should().ContainSingle().Subject;
        slice.ResolutionMinutes.Should().Be(5);
        slice.Bars.Select(b => b.T).Should().Equal(Enumerable.Range(SessionBars - 20, 20).Select(Bucket));
        slice.Contracts.Span.Should().Be(ToolPayloads.ContractSpan.SingleContract);
        slice.Indicators.Keys.Should().BeEquivalentTo(catalog.KnownNames, "every indicator has a key");
    }

    [Fact]
    public async Task GetMarketSnapshot_IndicatorsReadTheWholeRead_NotJustTheBarsShown()
    {
        IndicatorCatalog catalog = Catalog();
        PassthroughSnapshotTools tools = Snapshot(Gateway(), catalog);

        ToolPayloads.MarketSnapshot snapshot = await tools.GetMarketSnapshot("ES", [5], 5, CancellationToken.None);

        // ATR seeded over all 60 bars, not the 5 shown: the two differ because ATR smooths.
        IReadOnlyList<decimal?> overAll = catalog.Resolve("atr", null).Compute(Bars());
        ToolPayloads.IndicatorReading atr = snapshot.PerResolution[0].Indicators["atr"]!;

        atr.BucketStart.Should().Be(Bucket(SessionBars - 1));
        atr.ContractId.Should().Be(Contract);
        atr.Value.Should().Be(Math.Round(
            overAll[SessionBars - 1]!.Value, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public async Task GetMarketSnapshot_LevelsDetectOverAtLeast200Bars_NotTheBarCount()
    {
        PassthroughSnapshotTools tools = Snapshot(Gateway(), Catalog());

        ToolPayloads.MarketSnapshot snapshot = await tools.GetMarketSnapshot("ES", [5], 20, CancellationToken.None);

        snapshot.PerResolution[0].Levels.DetectedOverBars.Should().Be(
            SessionBars, "levels read max(barCount, 200) bars, and the venue holds 60");
    }

    [Theory]
    [InlineData(20, 200)]
    [InlineData(230, 230)]
    public async Task GetMarketSnapshot_LevelsDetectOverTheLargerOf200AndTheBarCount(int barCount, int expected)
    {
        // 250 five-minute bars inside one trading day (Sunday 17:00 to Monday 13:50 Central, the week after), so the venue holds
        // more than the 200-bar floor and the floor is what decides.
        DateTimeOffset open = MarketClock.FromMarket(new DateOnly(2026, 8, 23), new TimeOnly(17, 0)).ToUniversalTime();
        List<Bar> day = [.. Enumerable.Range(0, 250).Select(i => Bar(i) with { OpenTime = open.AddMinutes(5 * i) })];
        _clock.SetUtcNow(open.AddMinutes(5 * 250).AddMinutes(2));
        PassthroughSnapshotTools tools = Snapshot(Gateway(day), Catalog());

        ToolPayloads.MarketSnapshot snapshot = await tools.GetMarketSnapshot(
            "ES", [5], barCount, CancellationToken.None);

        snapshot.PerResolution[0].Levels.DetectedOverBars.Should().Be(expected);
    }

    [Fact]
    public async Task GetMarketSnapshot_CostsOneReadPerResolution()
    {
        CountingGateway gateway = Gateway();
        IndicatorCatalog catalog = Catalog();
        PassthroughSnapshotTools tools = Snapshot(gateway, catalog);

        await tools.GetMarketSnapshot("ES", [5], 20, CancellationToken.None);
        int snapshotRequests = gateway.BarRequests;

        // The same window, read once on its own.
        gateway.ResetCounters();
        int readBars = PassthroughSnapshotTools.ReadBars(20, catalog.Primaries);
        await Cache(gateway).GetBarsAsync(
            new InstrumentRegistry(_options).Resolve("ES"),
            5,
            ToolGuards.LookbackWindow(BarGapDetector.AlignDown(_clock.GetUtcNow(), TimeSpan.FromMinutes(5)), 5, readBars),
            CancellationToken.None);

        snapshotRequests.Should().Be(gateway.BarRequests, "bars, indicators and levels share one read");
    }

    [Theory]
    [InlineData(100, 200)]
    [InlineData(250, 250)]
    public void ReadBars_CoversTheLevelsAndTheBarsShown(int barCount, int expected)
    {
        // Catalog() keeps every primary's look-back at the 200-bar floor, so the floor and the count decide.
        PassthroughSnapshotTools.ReadBars(barCount, Catalog().Primaries).Should().Be(expected);
    }

    [Fact]
    public void ReadBars_CoversTheLongestIndicatorLookBack()
    {
        IndicatorCatalog catalog = Catalog(emaPeriod: 100);

        PassthroughSnapshotTools.ReadBars(100, catalog.Primaries).Should().Be(300, "an EMA of 100 reads three warm-ups");
    }

    [Fact]
    public async Task GetMarketSnapshot_ReportsAVenueFailure_AsTheVenue()
    {
        PassthroughSnapshotTools tools = Snapshot(new UnconfiguredMarketDataGateway(), Catalog());

        Func<Task> call = () => tools.GetMarketSnapshot("ES", [5], 20, CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The venue could not answer*")
            .WithMessage("*credentials*");
    }

    private static DateTimeOffset Bucket(int index) => SessionStart.AddMinutes(5 * index);

    private static Bar Bar(int i)
    {
        decimal mid = 5_000m + (i % 7) - (i % 3);
        return new Bar(Bucket(i), mid, mid + 2m + (i % 4), mid - 1m - (i % 5), mid + 0.25m, 1_000 + i, Contract);
    }

    private static List<Bar> Bars() => [.. Enumerable.Range(0, SessionBars).Select(Bar)];

    private static CountingGateway Gateway(IEnumerable<Bar>? bars = null) =>
        new(new Dictionary<string, IEnumerable<Bar>>(StringComparer.Ordinal) { [Contract] = bars ?? Bars() },
            Contract);

    private static IndicatorCatalog Catalog(int emaPeriod = 20) =>
        new(Options.Create(new IndicatorOptions { AtrPeriod = 3, RsiPeriod = 3, EmaPeriod = emaPeriod }),
            BarSessionCalendar.Parse("16:00", []));

    private BarCacheService Cache(IMarketDataGateway gateway) =>
        BarCacheService.Passthrough(
            gateway,
            _calendar,
            new InstrumentRegistry(_options),
            new ContractDirectory(_clock),
            _clock,
            NullLogger<BarCacheService>.Instance,
            _telemetry);

    private PassthroughKeyLevelTools KeyLevels(IMarketDataGateway gateway, IndicatorCatalog? catalog = null) =>
        new(Resolver(),
            Cache(gateway),
            catalog ?? Catalog(),
            new LevelMethodCatalog(_calendar),
            new ToolGuards(_options),
            Options.Create(new KeyLevelDetectionOptions()),
            _clock);

    private PassthroughSnapshotTools Snapshot(IMarketDataGateway gateway, IndicatorCatalog catalog) =>
        new(Resolver(),
            Cache(gateway),
            catalog,
            KeyLevels(gateway, catalog),
            new ReferenceTools(new InstrumentRegistry(_options), _calendar, gateway, _options, _clock),
            new ToolGuards(_options),
            _clock);

    private InstrumentResolver Resolver() =>
        new(new InstrumentRegistry(_options), new StoreAvailabilityHolder());
}
