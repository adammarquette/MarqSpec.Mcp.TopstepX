using System.Net;
using System.Reflection;
using FluentAssertions;
using MarqSpec.Client.ProjectX.DependencyInjection;

namespace MarqSpec.Mcp.TopstepX.Tests.Venue;

/// <summary>Probes the pinned ProjectX client retry predicate (gh#710, gh#734, gh#1080).</summary>
/// <remarks>
/// The host write guard sends every execution write once whatever the client decides
/// (<c>ProjectXVenueHttpTransportRetryCompositionTests</c>). These facts pin what the client decides on its own,
/// so a bump that changes it fails here and the guard's reason is re-read.
/// </remarks>
public sealed class ProjectXClientRetryProbeTests
{
    private static readonly MethodInfo _shouldRetryOutcome = typeof(ServiceCollectionExtensions)
        .GetMethod("ShouldRetryOutcome", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

    [Theory]
    [InlineData("/api/Order/modify")]
    [InlineData("/api/Position/closeContract")]
    public void PinnedClient_StillRetriesNonIdempotentWrites_OnTransientFaults(string path)
    {
        ShouldRetryOnServiceUnavailable(path).Should().BeTrue(
            "the pinned 3.0.1 client exempts only /api/Order/place and /api/Position/partialCloseContract from retries");
    }

    [Theory]
    [InlineData("/api/Order/place")]
    [InlineData("/api/Position/partialCloseContract")]
    public void PinnedClient_DoesNotRetryPlaceOrPartialClose_OnTransientFaults(string path)
    {
        ShouldRetryOnServiceUnavailable(path).Should().BeFalse(
            "3.0.1 exempts a sized partial close from retries as 3.0.0 already exempted a placement (Client#98)");
    }

    private static bool ShouldRetryOnServiceUnavailable(string path)
    {
        _shouldRetryOutcome.Should().NotBeNull();

        using HttpRequestMessage request = new(HttpMethod.Post, "https://gateway.example" + path);
        using HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);

        return (bool)_shouldRetryOutcome.Invoke(null, [request, null, response])!;
    }
}
