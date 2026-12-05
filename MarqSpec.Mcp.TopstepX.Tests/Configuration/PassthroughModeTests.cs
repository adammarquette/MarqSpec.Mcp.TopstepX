using FluentAssertions;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.Data;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace MarqSpec.Mcp.TopstepX.Tests.Configuration;

/// <summary>
/// <c>Store__Mode=Passthrough</c> at the composition root (gh#1053): what the container holds, which tools a
/// client is shown, and which switches are refused beside it.
/// </summary>
public sealed class PassthroughModeTests
{
    /// <summary>The tools a passthrough process publishes, and no others.</summary>
    private static readonly string[] _passthroughTools =
    [
        "list_instruments", "search_contracts", "get_market_session",
        "list_accounts", "get_positions", "get_orders", "get_trades",
        "get_bars", "get_latest_bars",
        "get_indicators", "get_indicator_at",
        "get_key_levels", "get_market_snapshot",
        "get_session_bars", "get_latest_session_bars",
        "get_session_indicators", "get_session_indicator_at",
    ];

    private static readonly Dictionary<string, string?> _passthrough = new()
    {
        ["Store:Mode"] = "Passthrough",
    };

    [Theory]
    [InlineData(null, StoreMode.Persistent)]
    [InlineData("", StoreMode.Persistent)]
    [InlineData("  ", StoreMode.Persistent)]
    [InlineData("Persistent", StoreMode.Persistent)]
    [InlineData("Passthrough", StoreMode.Passthrough)]
    [InlineData("passthrough", StoreMode.Passthrough)]
    [InlineData(" PASSTHROUGH ", StoreMode.Passthrough)]
    public void ReadMode_ParsesTheSwitch_AndDefaultsToPersistent(string? configured, StoreMode expected)
    {
        StoreOptions.ReadMode(Configuration(configured)).Should().Be(expected);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("ThinClient")]
    public void ReadMode_RefusesAnUnknownValue_NamingTheKey(string configured)
    {
        Action read = () => StoreOptions.ReadMode(Configuration(configured));

        read.Should().Throw<InvalidOperationException>()
            .WithMessage("*Store__Mode*")
            .WithMessage("*" + configured + "*");
    }

    [Fact]
    public void ThePassthroughContainer_BuildsWithNoDbContext()
    {
        // ValidateOnBuild is the proof that matters: every registration is walked, so a service left in the
        // passthrough list that takes the DbContext fails here by name rather than at its first call.
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured(_passthrough);

        provider.GetService<TopstepXDbContext>().Should().BeNull();
        provider.GetService<DbContextOptions<TopstepXDbContext>>().Should().BeNull();

        using IServiceScope scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<BarCacheService>().IsPassthrough.Should().BeTrue();
        scope.ServiceProvider.GetRequiredService<PassthroughBarTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<PassthroughIndicatorTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<PassthroughKeyLevelTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<PassthroughSnapshotTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<PassthroughSessionBarTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<PassthroughSessionIndicatorTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<ReferenceTools>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<AccountTools>().Should().NotBeNull();
    }

    [Fact]
    public void ThePassthroughContainer_RegistersNothingThatWritesOrReadsTheStore()
    {
        IServiceCollection services = Configure(_passthrough);

        Type[] storeBacked =
        [
            typeof(TopstepXDbContext),
            typeof(IndicatorProjector),
            typeof(IndicatorCacheService),
            typeof(TradeTapeRecorder),
            typeof(LatestQuoteWriter),
            typeof(BarBackfillWorker),
            typeof(IndicatorWarmup),
            typeof(TapeExportWorker),
            typeof(TapeRetentionWorker),
            typeof(BarTools),
            typeof(IndicatorTools),
            typeof(RecorderHealthTools),
            typeof(KeyLevelTools),
            typeof(SnapshotTools),
            typeof(SessionBarService),
            typeof(SessionBarTools),
            typeof(SessionIndicatorTools),
        ];

        services.Where(d => storeBacked.Contains(d.ServiceType) || storeBacked.Contains(d.ImplementationType))
            .Select(d => d.ServiceType.Name)
            .Should().BeEmpty("passthrough keeps no store, so nothing that needs one is registered");

        services.Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType)
            .Should().NotContain(storeBacked);
    }

    [Fact]
    public void ThePassthroughToolList_IsExactlyTheToolsThatNeedNoStore()
    {
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured(_passthrough);

        provider.GetServices<McpServerTool>()
            .Select(t => t.ProtocolTool.Name)
            .Should().BeEquivalentTo(
                _passthroughTools,
                "store-only tools are hidden in passthrough, not published to refuse");
    }

    [Fact]
    public void ThePassthroughTools_DescribeTheModeTheyRunIn()
    {
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured(_passthrough);

        Dictionary<string, string?> described = provider.GetServices<McpServerTool>()
            .ToDictionary(t => t.ProtocolTool.Name, t => t.ProtocolTool.Description);

        described["get_bars"].Should().Contain("keeps no store").And.NotContain("Served from a local cache");
        described["get_indicators"].Should().Contain("keeps no store").And.NotContain("VENDOR IS NEVER CALLED");
        described["get_key_levels"].Should().Contain("keeps no store");
        described["get_market_snapshot"].Should().Contain("keeps no store");
        described["get_session_bars"].Should().Contain("keeps no store").And.NotContain("cached finer bars");
        described["get_latest_session_bars"].Should().Contain("keeps no store").And.NotContain("cached finer bars");
        described["get_session_indicators"].Should().Contain("keeps no store").And.NotContain("VENDOR IS NEVER CALLED");
        described["get_session_indicator_at"].Should().Contain("keeps no store").And.NotContain("no vendor call");
    }

    [Fact]
    public void ThePersistentToolList_IsUnchanged()
    {
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured([]);

        List<McpServerTool> tools = [.. provider.GetServices<McpServerTool>()];
        string[] names = [.. tools.Select(t => t.ProtocolTool.Name)];

        names.Should().OnlyHaveUniqueItems("a passthrough type must never be published beside its persistent twin");
        names.Should().Contain(["get_footprint", "get_key_levels", "get_market_snapshot", "record_observation"]);
        tools.Single(t => t.ProtocolTool.Name == "get_bars").ProtocolTool.Description
            .Should().Contain("Served from a local cache");
    }

    [Fact]
    public void ThePersistentContainer_StillRegistersTheStore()
    {
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured([]);
        using IServiceScope scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<BarCacheService>().IsPassthrough.Should().BeFalse();
        scope.ServiceProvider.GetService<TopstepXDbContext>().Should().NotBeNull();
    }

    [Theory]
    [InlineData("Trading:Enabled", "Trading__Enabled")]
    [InlineData("Store:Required", "Store__Required")]
    [InlineData("MarketData:RecordTape", "MarketData__RecordTape")]
    [InlineData("MarketData:RecordLatestQuotes", "MarketData__RecordLatestQuotes")]
    [InlineData("MarketData:GetQuoteEnabled", "MarketData__GetQuoteEnabled")]
    [InlineData("MarketData:WarmIndicators", "MarketData__WarmIndicators")]
    [InlineData("TapeExport:Enabled", "TapeExport__Enabled")]
    [InlineData("Backfill:Enabled", "Backfill__Enabled")]
    public void Passthrough_RefusesToStart_BesideAStoreOnlySwitch(string key, string named)
    {
        Dictionary<string, string?> configured = new(_passthrough) { [key] = "true" };

        Action start = () =>
        {
            using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured(configured);
            _ = provider.GetRequiredService<IOptions<StoreOptions>>().Value;
        };

        start.Should().Throw<OptionsValidationException>()
            .WithMessage("*Store__Mode is Passthrough*")
            .WithMessage("*" + named + "*");
    }

    [Fact]
    public void Passthrough_NamesEverySwitchThatConflicts()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Store:Mode"] = "Passthrough",
                ["Trading:Enabled"] = "true",
                ["MarketData:RecordTape"] = "True",
                ["Backfill:Enabled"] = "false",
            })
            .Build();

        ValidateOptionsResult result = new StoreModeValidator(configuration)
            .Validate(null, new StoreOptions { Mode = StoreMode.Passthrough });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Trading__Enabled=true, MarketData__RecordTape=true are set")
            .And.NotContain("Backfill__Enabled");
    }

    [Fact]
    public void Persistent_IgnoresTheSwitchesPassthroughRefuses()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Trading:Enabled"] = "true" })
            .Build();

        new StoreModeValidator(configuration)
            .Validate(null, new StoreOptions { Mode = StoreMode.Persistent })
            .Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Passthrough_BindsTheModeIntoStoreOptions()
    {
        using ServiceProvider provider = CompositionRootTestHost.BuildVenueConfigured(_passthrough);

        provider.GetRequiredService<IOptions<StoreOptions>>().Value.Mode.Should().Be(StoreMode.Passthrough);
    }

    [Fact]
    public void EveryStoreVerb_IsListedForRefusal()
    {
        Program.StoreVerbs.Should().BeEquivalentTo(
            ["rebuild-indicators", "reselect-bars", TapeExportCommands.ExportVerb, TapeExportCommands.ImportVerb]);
    }

    private static IConfiguration Configuration(string? mode)
    {
        Dictionary<string, string?> settings = [];
        if (mode is not null)
        {
            settings["Store:Mode"] = mode;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static IServiceCollection Configure(Dictionary<string, string?> extra)
    {
        WebApplicationBuilder builder = CompositionRootTestHost.CreateIsolatedBuilder();
        builder.Configuration.AddInMemoryCollection(CompositionRootTestHost.BaseSettings.Concat(extra));
        Program.ConfigureServices(builder, new McpOptions { Transport = McpTransport.Stdio });
        return builder.Services;
    }
}
