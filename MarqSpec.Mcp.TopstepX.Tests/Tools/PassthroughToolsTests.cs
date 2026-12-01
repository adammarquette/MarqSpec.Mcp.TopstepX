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
/// The passthrough bar and indicator tools against a fake venue and no store at all (gh#1053): every call
/// reads the venue, nothing is kept, and the values are the ones the bars justify.
/// </summary>
public sealed class PassthroughToolsTests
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
    public async Task GetBars_ReadsTheVenueOnEveryCall_AndKeepsNothing()
    {
        CountingGateway gateway = Gateway(Contract);
        PassthroughBarTools tools = BarTools(gateway);

        ToolPayloads.BarSeries first = await tools.GetBars(
            "ES", 5, Bucket(10), Bucket(22), CancellationToken.None);
        int afterFirst = gateway.BarRequests;

        ToolPayloads.BarSeries second = await tools.GetBars(
            "ES", 5, Bucket(10), Bucket(22), CancellationToken.None);

        first.Bars.Should().HaveCount(12);
        first.Bars.Select(b => b.T).Should().Equal(Enumerable.Range(10, 12).Select(Bucket));
        first.FetchedBuckets.Should().Be(0, "nothing is written, so nothing the store holds changed");
        first.VenueRequests.Should().BeGreaterThan(0);
        afterFirst.Should().BeGreaterThan(0);

        second.Bars.Should().BeEquivalentTo(first.Bars, o => o.WithStrictOrdering());
        gateway.BarRequests.Should().BeGreaterThan(afterFirst, "a second identical read asks the venue again");
    }

    [Fact]
    public async Task GetLatestBars_ReturnsTheLastClosedBars()
    {
        PassthroughBarTools tools = BarTools(Gateway(Contract));

        ToolPayloads.BarSeries latest = await tools.GetLatestBars("ES", 5, 5, CancellationToken.None);

        latest.Bars.Select(b => b.T).Should().Equal(Enumerable.Range(SessionBars - 5, 5).Select(Bucket));
    }

    [Fact]
    public async Task GetBars_ReportsAVenueFailure_AsTheVenue()
    {
        PassthroughBarTools tools = BarTools(new UnconfiguredMarketDataGateway());

        Func<Task> call = () => tools.GetBars("ES", 5, Bucket(10), Bucket(22), CancellationToken.None);

        (await call.Should().ThrowAsync<McpException>())
            .WithMessage("The venue could not answer*")
            .WithMessage("*credentials*");
    }

    [Fact]
    public async Task GetIndicators_ComputesFromTheBarsBeforeTheWindow_RoundedAsStored()
    {
        CountingGateway gateway = Gateway(Contract);
        IndicatorCatalog catalog = Catalog();
        PassthroughIndicatorTools tools = IndicatorTools(gateway, catalog);

        ToolPayloads.IndicatorSeries series = await tools.GetIndicators(
            "ES", 5, "atr", Bucket(20), Bucket(30), cancellationToken: CancellationToken.None);

        IIndicator atr = catalog.Resolve("atr", null);
        List<Bar> all = Bars(Contract);
        IReadOnlyList<decimal?> expected = atr.Compute(all);

        series.Values.Select(v => v.T).Should().Equal(Enumerable.Range(20, 10).Select(Bucket),
            "the look-back reaches the session's first bar, so every bucket in the window is measurable");
        series.Values.Select(v => v.V).Should().Equal(Enumerable.Range(20, 10)
            .Select(i => Math.Round(expected[i]!.Value, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero)));
        series.Contracts.Span.Should().Be(ToolPayloads.ContractSpan.SingleContract);
    }

    [Fact]
    public async Task GetIndicators_RefusesAnUnknownIndicator_BeforeAskingTheVenue()
    {
        CountingGateway gateway = Gateway(Contract);
        PassthroughIndicatorTools tools = IndicatorTools(gateway, Catalog());

        Func<Task> call = () => tools.GetIndicators(
            "ES", 5, "nope", Bucket(20), Bucket(30), cancellationToken: CancellationToken.None);

        await call.Should().ThrowAsync<McpException>();
        gateway.BarRequests.Should().Be(0);
        gateway.ContractRequests.Should().Be(0);
    }

    [Fact]
    public async Task GetIndicatorAt_ReturnsTheValueAtOrBeforeTheMoment_WithItsContract()
    {
        CountingGateway gateway = Gateway(Contract);
        IndicatorCatalog catalog = Catalog();
        PassthroughIndicatorTools tools = IndicatorTools(gateway, catalog);

        // Inside bucket 25, so bucket 25 is the latest that opened at or before it.
        ToolPayloads.IndicatorReading reading = await tools.GetIndicatorAt(
            "ES", 5, "atr", Bucket(25).AddMinutes(2), cancellationToken: CancellationToken.None);

        IReadOnlyList<decimal?> expected = catalog.Resolve("atr", null).Compute(Bars(Contract));

        reading.BucketStart.Should().Be(Bucket(25));
        reading.ContractId.Should().Be(Contract);
        reading.Value.Should().Be(
            Math.Round(expected[25]!.Value, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public async Task GetIndicatorAt_BeforeAnyMeasurableBar_CannotMeasure()
    {
        PassthroughIndicatorTools tools = IndicatorTools(Gateway(Contract), Catalog());

        ToolPayloads.IndicatorReading reading = await tools.GetIndicatorAt(
            "ES", 5, "atr", SessionStart.AddMinutes(-30), cancellationToken: CancellationToken.None);

        reading.Value.Should().BeNull();
        reading.BucketStart.Should().BeNull();
    }

    [Fact]
    public void Compute_SeedsEachContractRunOnItsOwn()
    {
        // A roll at bar 20: the second run's first values must not be smoothed from the first run's prices.
        IIndicator atr = Catalog().Resolve("atr", null);
        List<Bar> bars =
        [
            .. Bars("CON.F.US.EP.U26").Take(20),
            .. Bars(Contract).Skip(20).Select(b => b with { Open = b.Open + 50m, High = b.High + 50m, Low = b.Low + 50m, Close = b.Close + 50m }),
        ];

        List<(Bar Bar, decimal? Value)> computed = [.. PassthroughIndicatorTools.Compute(atr, bars)];
        IReadOnlyList<decimal?> secondRun = atr.Compute(bars.Skip(20).ToList());

        computed.Should().HaveCount(bars.Count);
        computed.Skip(20).Select(c => c.Value).Should().Equal(secondRun.Select(v => v is { } x
            ? Math.Round(x, TopstepXDbContext.PriceScale, MidpointRounding.AwayFromZero)
            : (decimal?)null));
    }

    [Fact]
    public void TheLookBack_IsAtLeastTheMinimum_AndCoversThreeWarmups()
    {
        IndicatorCatalog catalog = Catalog();

        PassthroughIndicatorTools.LookbackBars(catalog.Resolve("atr", null))
            .Should().Be(PassthroughIndicatorTools.MinimumLookbackBars);

        IIndicator ema = catalog.Resolve("ema", null);
        PassthroughIndicatorTools.LookbackBars(ema).Should().Be(
            Math.Max(PassthroughIndicatorTools.MinimumLookbackBars, 3 * ema.WarmupBars));
    }

    [Fact]
    public void ThePassthroughReader_HasNoStoreToReach()
    {
        BarCacheService cache = Cache(Gateway(Contract));

        cache.IsPassthrough.Should().BeTrue();
    }

    private static DateTimeOffset Bucket(int index) => SessionStart.AddMinutes(5 * index);

    private static List<Bar> Bars(string contract) =>
    [
        .. Enumerable.Range(0, SessionBars).Select(i =>
        {
            decimal mid = 5_000m + (i % 7) - (i % 3);
            return new Bar(Bucket(i), mid, mid + 2m + (i % 4), mid - 1m - (i % 5), mid + 0.25m, 1_000 + i, contract);
        }),
    ];

    private static CountingGateway Gateway(string contract) =>
        new(new Dictionary<string, IEnumerable<Bar>>(StringComparer.Ordinal) { [contract] = Bars(contract) },
            contract);

    private static IndicatorCatalog Catalog() =>
        new(Options.Create(new IndicatorOptions { AtrPeriod = 3, RsiPeriod = 3 }),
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

    private PassthroughBarTools BarTools(IMarketDataGateway gateway) =>
        new(Resolver(), Cache(gateway), new ToolGuards(_options), _clock);

    private PassthroughIndicatorTools IndicatorTools(IMarketDataGateway gateway, IndicatorCatalog catalog) =>
        new(Resolver(), Cache(gateway), catalog, new ToolGuards(_options));

    private InstrumentResolver Resolver() =>
        new(new InstrumentRegistry(_options), new StoreAvailabilityHolder());
}
