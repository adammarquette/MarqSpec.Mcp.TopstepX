using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.MarketData;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarqSpec.Mcp.TopstepX.Tests.Configuration;

/// <summary>
/// What a passthrough process does at startup, past the container (gh#1053): the store verbs are refused,
/// no migration runs, and <c>GET /health/recorder</c> is not mapped.
/// </summary>
public sealed class PassthroughStartupTests
{
    private const string Token = "sentinel-bearer-token-passthrough-4c1e";

    /// <summary>Nothing listens here, so a migration that ran could only fail.</summary>
    private const string ClosedPort =
        "Host=127.0.0.1;Port=1;Database=topstepx_mcp;Username=topstepx;Password=changeme-local;Timeout=2";

    /// <summary>
    /// Each verb works on the store, so a passthrough process exits with its own code instead of running it.
    /// Without the refusal, <c>rebuild-indicators</c> asks the container for a rebuilder passthrough never
    /// registers and throws.
    /// </summary>
    /// <param name="verb">The store verb.</param>
    [Theory]
    [InlineData("rebuild-indicators")]
    [InlineData("reselect-bars")]
    [InlineData("export-tape")]
    [InlineData("import-tape")]
    public async Task Main_RefusesEachStoreVerb_InPassthrough(string verb)
    {
        int exitCode = await Program.Main(
        [
            verb,
            "--Store:Mode=Passthrough",
            "--Mcp:Transport=Stdio",
            "--ConnectionStrings:Default=" + ClosedPort,
            "--Logging:LogLevel:Default=None",
        ]);

        exitCode.Should().Be(Program.PassthroughVerbExitCode);
        Program.PassthroughVerbExitCode.Should().Be(1, "the exit code is part of the operator contract");
    }

    /// <summary>
    /// The passthrough container has no <c>DbContext</c>, so a migration that ran would throw resolving it,
    /// and an embedding probe would have no store to ask.
    /// </summary>
    [Fact]
    public async Task PrepareStoreAsync_InPassthrough_OpensNoConnection()
    {
        await using WebApplication app = Build(McpTransport.Stdio, passthrough: true);

        Func<Task> prepare = () => Program.PrepareStoreAsync(app);

        await prepare.Should().NotThrowAsync();

        // Nothing was probed, so a holder a passthrough tool might read keeps its default.
        if (app.Services.GetService(typeof(StoreAvailabilityHolder)) is StoreAvailabilityHolder holder)
        {
            holder.Value.IsAvailable.Should().BeTrue();
        }
    }

    /// <summary>
    /// The converse, so the test above cannot pass by accident: the persistent path does reach for the store,
    /// and with nothing listening it reports the store unavailable.
    /// </summary>
    [Fact]
    public async Task PrepareStoreAsync_InPersistentMode_ReachesForTheStore()
    {
        await using WebApplication app = Build(McpTransport.Stdio, passthrough: false);

        await Program.PrepareStoreAsync(app);

        app.Services.GetService(typeof(StoreAvailabilityHolder)).Should().BeOfType<StoreAvailabilityHolder>()
            .Which.Value.IsAvailable.Should().BeFalse();
    }

    /// <summary>
    /// The recorder report reads the store. In passthrough the route does not exist, so an authenticated
    /// caller gets 404 rather than a report that cannot be built.
    /// </summary>
    [Fact]
    public async Task MapHttpTransport_InPassthrough_DoesNotMapTheRecorderReport()
    {
        await using WebApplication app = Build(McpTransport.Http, passthrough: true);
        Program.MapHttpTransport(app, new McpOptions { Transport = McpTransport.Http, HttpBearerToken = Token });
        await app.StartAsync();

        try
        {
            using HttpClient client = new() { BaseAddress = new Uri(app.Urls.First()) };
            using HttpRequestMessage request = new(HttpMethod.Get, RecorderHealthEndpoint.Path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

            using HttpResponseMessage response = await client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static WebApplication Build(McpTransport transport, bool passthrough)
    {
        WebApplicationBuilder builder = CompositionRootTestHost.CreateIsolatedBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.None);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        Dictionary<string, string?> settings = new(CompositionRootTestHost.BaseSettings)
        {
            ["ConnectionStrings:Default"] = ClosedPort,
            ["Store:StartupWaitSeconds"] = "0",
            ["Mcp:Transport"] = transport.ToString(),
            ["Mcp:HttpBearerToken"] = Token,
        };

        if (passthrough)
        {
            settings["Store:Mode"] = "Passthrough";
        }

        builder.Configuration.AddInMemoryCollection(settings);

        McpOptions mcp = builder.Configuration.GetSection(McpOptions.SectionName).Get<McpOptions>()!;
        Program.ConfigureServices(builder, mcp);
        return builder.Build();
    }
}
