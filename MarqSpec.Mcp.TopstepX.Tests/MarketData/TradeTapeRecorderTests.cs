using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using MarqSpec.Client.ProjectX.Api.Models;
using MarqSpec.Client.ProjectX.Authentication;
using MarqSpec.Mcp.TopstepX.Configuration;
using MarqSpec.Mcp.TopstepX.Data;
using MarqSpec.Mcp.TopstepX.Data.Entities;
using MarqSpec.Mcp.TopstepX.Domain;
using MarqSpec.Mcp.TopstepX.Domain.MarketData;
using MarqSpec.Mcp.TopstepX.MarketData;
using MarqSpec.Mcp.TopstepX.Telemetry;
using MarqSpec.Mcp.TopstepX.Tools;
using MarqSpec.Mcp.TopstepX.Venue;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol;

namespace MarqSpec.Mcp.TopstepX.Tests.MarketData;

/// <summary>
/// The first first-party background service: prints land, once, attributed and UTC, and it
/// cannot start under stdio.
/// </summary>
public sealed class TradeTapeRecorderTests
{
    private static readonly DateTimeOffset _receipt =
        new(2026, 8, 28, 14, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// One meter for the whole suite, exactly as <c>ConcurrencyHarness.Telemetry</c> does it.
    /// <see cref="Build"/> has 56 call sites (5 already supply and dispose their own instance via a
    /// local <c>using</c>, so only 51 fell through to <c>telemetry ?? new HostTelemetry()</c>) and
    /// <see cref="Tools"/> has 11, unconditionally. A fresh <see cref="HostTelemetry"/> at each of
    /// those 62 sites leaked an undisposed process-global <see cref="System.Diagnostics.Metrics.Meter"/>
    /// per run. Neither default can be a <c>using</c> — <see cref="Build"/>'s constructs the recorder
    /// under test and <see cref="Tools"/>'s is captured by the returned <c>TapeTools</c>, so both must
    /// outlive the helper that builds them (gh#563).
    /// </summary>
    private static readonly HostTelemetry _telemetry = new();

    [Theory]
    [InlineData(McpTransport.Stdio, true)]
    [InlineData(McpTransport.Http, false)]
    [InlineData(McpTransport.Stdio, false)]
    public async Task TheRecorderDoesNotStart_WhenTheTransportIsStdioOrTheSwitchIsOff(
        McpTransport transport,
        bool recordTape)
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(transport, recordTape);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);

            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();
            database.Trades.Should().BeEmpty();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// An unavailable store is logged once and then left alone. No lease, no hub, no tape write, and
    /// the process is not failed from this loop (gh#843).
    /// </summary>
    [Fact]
    public async Task TheRecorderDoesNotClaimOrRecord_WhenTheStoreIsUnavailable()
    {
        StoreAvailabilityHolder store = new();
        store.Set(StoreAvailability.Unavailable(string.Empty));
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true, logger: logger, store: store);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();
            database.Trades.Should().BeEmpty();
            recorder.HoldsRecorderLease.Should().BeFalse();
            logger.Errors.Should().BeEmpty();
            logger.Warnings.Should().ContainSingle()
                .Which.Should().Contain("store is unavailable");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheRecorderWritesAnAttributedUtcPrint_WhenHttpAndRecordTapeAreOn()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(
                new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Unspecified),
                TradeLogType.Buy,
                price: 5000.25m));

            await WaitUntil(() => recorder.RecordedPrints == 1);

            TradeRecord row = database.Trades.Should().ContainSingle().Subject;
            row.Venue.Should().Be("test");
            row.Instrument.Should().Be("ES");
            row.ContractId.Should().Be("CON.F.US.TEST.Z26");
            row.TradeTimeUtc.Should().Be(new DateTimeOffset(2026, 8, 28, 13, 45, 0, TimeSpan.Zero));
            row.TradeTimeUtc.Offset.Should().Be(TimeSpan.Zero);
            row.RecordedAt.Should().Be(_receipt);
            row.Price.Should().Be(5000.25m);
            row.Size.Should().Be(3);
            row.Direction.Should().Be(TradeDirection.Buy);
            row.Sequence.Should().Be(1);

            hub.UserConnects.Should().Be(0, "the user hub is still out of scope (ADR-0016)");
            hub.PriceSubscriptions.Should().Be(0);
            hub.OrderBookSubscriptions.Should().Be(0);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public async Task APrintTimestamp_IsStoredUtc_ForEveryKindTheVenueSends(DateTimeKind kind)
    {
        // ProjectXMapping.ToUtc already pins each Kind. This proves the recorder uses that path
        // rather than new DateTimeOffset(timestamp) which would treat Local as the machine offset
        // and Unspecified as local-by-inference.
        DateTime utcInstant = new(2026, 8, 28, 18, 0, 0, DateTimeKind.Utc);
        DateTime stamped = kind switch
        {
            DateTimeKind.Utc => utcInstant,
            DateTimeKind.Local => DateTime.SpecifyKind(utcInstant.ToLocalTime(), DateTimeKind.Local),
            _ => DateTime.SpecifyKind(utcInstant, DateTimeKind.Unspecified),
        };

        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(stamped, TradeLogType.Sell, price: 4999m));
            await WaitUntil(() => recorder.RecordedPrints == 1);

            TradeRecord row = database.Trades.Should().ContainSingle().Subject;
            row.TradeTimeUtc.Offset.Should().Be(TimeSpan.Zero);
            row.TradeTimeUtc.UtcDateTime.Should().Be(utcInstant);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ANullTradeType_IsStoredAsUnknown_NotBuy()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(
                new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Utc),
                type: null,
                price: 5001m));

            await WaitUntil(() => recorder.RecordedPrints == 1);

            database.Trades.Single().Direction.Should().Be(TradeDirection.Unknown);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnUnrecognisedTradeType_IsStoredAsUnknown_NotBuy()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(
                new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Utc),
                (TradeLogType)99,
                price: 5002m));

            await WaitUntil(() => recorder.RecordedPrints == 1);

            database.Trades.Single().Direction.Should().Be(TradeDirection.Unknown);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFullChannel_RecordsTheDrop_RatherThanDiscardingSilently()
    {
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource persistStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                channelCapacity: 1,
                persistHold: hold,
                persistStarted: persistStarted);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(Utc(13, 45, 0), TradeLogType.Buy, price: 1m));
            await persistStarted.Task.WaitAsync(BackgroundServiceTestSupport.DefaultCompletionBudget);

            // First print is being persisted (held). Second fills the one-slot channel. Third drops.
            hub.Raise(Print(Utc(13, 45, 1), TradeLogType.Buy, price: 2m));
            hub.Raise(Print(Utc(13, 45, 2), TradeLogType.Buy, price: 3m));

            await WaitUntil(() => recorder.DroppedPrints == 1);

            recorder.DroppedPrints.Should().Be(1);
            recorder.RecordedPrints.Should().Be(0);

            hold.SetResult();
            await WaitUntil(() => recorder.RecordedPrints == 2);

            database.Trades.Select(t => t.Price).Should().BeEquivalentTo([1m, 2m]);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APrintOnTheFirstContract_IsStillRecorded_WhenALaterSubscribeThrows()
    {
        // Two instruments, ES then NQ. The connect-throws test never reaches subscribe, and the
        // rest of this suite configures ES alone, so a throw on instrument 1 used to leave the
        // ES subscription live with no drain: prints TryWrite into an unread channel, then
        // log as full-channel drops, and Trades stays empty while ExecuteTask looks clean.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "ES,NQ",
                gateway: new PerInstrumentGateway());

        hub.SubscribeThrowsAfterFirst =
            new InvalidOperationException("the venue refused the NQ trade subscribe");

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.SubscribeAttempts >= 2);

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            hub.Raise(Print(
                new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Utc),
                TradeLogType.Buy,
                price: 5000.25m,
                contractId: "CON.F.US.EP.Z26"));

            await WaitUntil(() => recorder.RecordedPrints == 1);

            TradeRecord row = database.Trades.Should().ContainSingle().Subject;
            row.Instrument.Should().Be("ES");
            row.ContractId.Should().Be("CON.F.US.EP.Z26");
            hub.TradeSubscriptions.Should().Equal("CON.F.US.EP.Z26");

            await recorder.StopAsync(CancellationToken.None);

            recorder.ExecuteTask.IsFaulted.Should().BeFalse();
        }
    }

    [Fact]
    public async Task GetFootprintAndGetVolumeProfile_ForNq_Refuse_WhenOnlyEsIsSubscribed()
    {
        // Two instruments, ES then NQ. ES subscribe succeeds; NQ is refused. Process-wide
        // Listening would let get_footprint("NQ") return stored cells while NQ's tape is silent.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "ES,NQ",
                gateway: new PerInstrumentGateway());

        hub.SubscribeThrowsAfterFirst =
            new InvalidOperationException("the venue refused the NQ trade subscribe");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await SeedNqCellsAsync(database);

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && hub.TradeSubscriptions.Contains("CON.F.US.EP.Z26"));

            hub.TradeSubscriptions.Should().Equal("CON.F.US.EP.Z26");
            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            TapeTools tools = Tools(database, tape);
            DateTimeOffset from = new(2026, 8, 18, 14, 0, 0, TimeSpan.Zero);
            DateTimeOffset to = new(2026, 8, 18, 16, 0, 0, TimeSpan.Zero);

            Func<Task> footprint = () => tools.GetFootprint("NQ", 5, from, to, CancellationToken.None);
            Func<Task> profile = () => tools.GetVolumeProfile("NQ", 5, from, to, CancellationToken.None);

            (await footprint.Should().ThrowAsync<ModelContextProtocol.McpException>())
                .WithMessage("*not restored*");
            (await profile.Should().ThrowAsync<ModelContextProtocol.McpException>())
                .WithMessage("*not restored*");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnInitialConnectThatThrows_SubscribesAfterTheProbeBackoff_AndKeepsRunning()
    {
        // The first handshake used to end the loop (gh#757). A later valid probe must connect,
        // and ExecuteTask must still be running. Automatic reconnect stays off.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);

            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            sockets.AutoReconnect.Should().BeFalse();
            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();
            probe.Calls.Should().Be(0);

            hub.ConnectThrows = null;
            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            probe.Calls.Should().BeGreaterThanOrEqualTo(1);
            hub.MarketConnects.Should().Be(1);
            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            recorder.ExecuteTask.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads, and would turn a stdio EOF into a crash");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AValidProbeWithTheHubDown_BacksOffToTheThirtySecondCap_AndStaysThere()
    {
        // REST validate can be healthy while the market hub stays down. The wait has to
        // double to the 30 second cap and stay there, or this loop hits the vendor every
        // second for as long as the hub is down (gh#869).
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            sockets.AutoReconnect.Should().BeFalse();
            hub.MarketConnects.Should().Be(0);
            int armed = clock.DelayCalls;
            int[] seconds = [1, 2, 4, 8, 16, 30, 30];
            foreach (int second in seconds)
            {
                int calls = probe.Calls;
                clock.Advance(TimeSpan.FromSeconds(second) - TimeSpan.FromMilliseconds(1));
                probe.Calls.Should().Be(
                    calls,
                    "the next validate must wait {0} seconds, not fire inside that wait",
                    second);
                hub.MarketConnects.Should().Be(0);
                clock.Advance(TimeSpan.FromMilliseconds(1));
                await WaitUntil(() => probe.Calls == calls + 1);
                await WaitUntil(() => clock.DelayCalls > armed);
                armed = clock.DelayCalls;
            }

            hub.TradeSubscriptions.Should().BeEmpty();
            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASuccessfulConnect_ResetsTheProbeBackoff_ToOneSecond()
    {
        // The wait grows while the hub stays down, then a connect that lands starts the
        // next outage at one second again. Resetting before that connect lands keeps the
        // loop at one second forever (gh#869).
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            int armed = clock.DelayCalls;
            foreach (int second in new[] { 1, 2 })
            {
                int calls = probe.Calls;
                clock.Advance(TimeSpan.FromSeconds(second) - TimeSpan.FromMilliseconds(1));
                probe.Calls.Should().Be(calls, "a failed connect must not collapse the next wait");
                clock.Advance(TimeSpan.FromMilliseconds(1));
                await WaitUntil(() => probe.Calls == calls + 1);
                await WaitUntil(() => clock.DelayCalls > armed);
                armed = clock.DelayCalls;
            }

            hub.ConnectThrows = null;
            int callsBeforeSuccess = probe.Calls;
            clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromMilliseconds(1));
            probe.Calls.Should().Be(
                callsBeforeSuccess,
                "the connect that lands is the four second wait, not an early one");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            hub.MarketConnects.Should().Be(1);
            sockets.AutoReconnect.Should().BeFalse();

            hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");
            int connects = hub.MarketConnects;
            int callsBeforeDrop = probe.Calls;
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                probe.Calls > callsBeforeDrop
                && clock.DelayCalls > armed
                && hub.MarketConnects == connects
                && !tape.For("ES").IsListening);

            int callsAfterTheThrow = probe.Calls;
            clock.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromMilliseconds(1));
            probe.Calls.Should().Be(
                callsAfterTheThrow,
                "the outage after a successful connect starts again at one second");
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await WaitUntil(() => probe.Calls > callsAfterTheThrow);

            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedFirstConnect_RetriesWhenStopOnSessionConflictIsOff()
    {
        // The switch off used to leave the process at Reconnecting with nothing queued.
        // The same one-second backoff must connect, and must not turn AutoReconnect on.
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = false,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false,
                webSocketOptions: sockets);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            sockets.AutoReconnect.Should().BeFalse();
            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();

            hub.ConnectThrows = null;
            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening
                && hub.MarketConnects == 1);

            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedFirstConnect_RetriesWhenNoSessionProbeIsRegistered()
    {
        // No probe used to return from the backoff before the delay, so the process
        // sat at Reconnecting. The connect itself is retried on that same backoff.
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                webSocketOptions: sockets);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            sockets.AutoReconnect.Should().BeFalse();
            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();

            hub.ConnectThrows = null;
            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening
                && hub.MarketConnects == 1);

            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedFirstConnect_StopsWhenTheHeldTokenExpiresDuringBackoff()
    {
        // The switch is on and there is no probe, so a failed handshake retries without
        // validate. The token is fresh at that failure and expires during the wait. The
        // retry has to stop instead of connecting, and it must not call loginKey.
        HeldSession held = new();
        LoginDouble inner = new();
        SessionLoginGate gate = new();
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                heldSession: held,
                loginGate: gate);
        held.Remember("held-token", clock);
        hub.Authentication = new GatedAuthenticationService(
            inner, held, gate, clock, _telemetry);
        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && held.TryReadFresh(clock, out _)
                && recorder.ExecuteTask is { IsCompleted: false });

            hub.MarketConnects.Should().Be(0);
            inner.GetCalls.Should().Be(0);

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            clock.Advance(HeldSession.CacheLifetime - HeldSession.RefreshBuffer);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Stopped
                && tape.For("ES").Explanation != null
                && tape.For("ES").Explanation!.Contains("will not call loginKey", StringComparison.Ordinal)
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed);

            hub.MarketConnects.Should().Be(0);
            hub.TradeSubscriptions.Should().BeEmpty();
            inner.GetCalls.Should().Be(0);
            tape.For("ES").Explanation.Should().Contain("will not reconnect the market hub");

            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();
            hub.MarketConnects.Should().Be(0);
            inner.GetCalls.Should().Be(0);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedFirstConnect_DoesNotCallLoginKeyWhenTheSwitchIsOffAndTheTokenExpires()
    {
        // The hub connect asks for a token. A token that is not fresh posts loginKey.
        // The switch-off retry must skip that connect and leave AutoReconnect as set.
        HeldSession held = new();
        LoginDouble inner = new();
        SessionLoginGate gate = new();
        CollectingLogger logger = new();
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromMinutes(1),
                stopOnSessionConflict: false,
                webSocketOptions: sockets,
                heldSession: held,
                loginGate: gate,
                logger: logger);
        held.Remember("held-token", clock);
        hub.Authentication = new GatedAuthenticationService(
            inner, held, gate, clock, _telemetry);
        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2
                && held.TryReadFresh(clock, out _)
                && sockets.AutoReconnect
                && recorder.ExecuteTask is { IsCompleted: false });

            clock.Advance(HeldSession.CacheLifetime - HeldSession.RefreshBuffer);
            await WaitUntil(() =>
                inner.GetCalls > 0
                || logger.Warnings.Any(warning =>
                    warning.Contains("will not call loginKey", StringComparison.Ordinal)));

            inner.GetCalls.Should().Be(0);
            hub.MarketConnects.Should().Be(0);
            sockets.AutoReconnect.Should().BeTrue();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedConnectRetry_LogsTheFirstFailureAsError_AndTheNextAsWarning()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                logger: logger);
        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2);

            // The first-connect error says "stays up and will try the handshake again".
            // The retry sentence has no comma between "again" and "and".
            static int RetryHandshake(IEnumerable<string> messages) =>
                messages.Count(message =>
                    message.Contains("handshake again and will not", StringComparison.Ordinal));

            RetryHandshake(logger.Errors.Select(error => error.Message)).Should().Be(0);

            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                RetryHandshake(logger.Errors.Select(error => error.Message)) == 1);

            clock.Advance(SessionReprobe.DelayForAttempt(1));
            await WaitUntil(() => RetryHandshake(logger.Warnings) >= 1);

            RetryHandshake(logger.Errors.Select(error => error.Message)).Should().Be(1);
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AForcedDisconnectAndReconnect_ResumesPrints_OnlyWhenSubscribeRunsAgain()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true, logger: logger);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            int subscribesBeforeOutage = hub.SubscribeAttempts;
            hub.TransitionsIntoConnected.Should().Be(1, "the first connect must be a real Connected transition");

            hub.Raise(Print(Utc(13, 45, 0), TradeLogType.Buy, price: 5000m));
            await WaitUntil(() => recorder.RecordedPrints == 1);

            hub.SimulateMarketDisconnect();
            hub.TradeSubscriptions.Should().BeEmpty();
            hub.Raise(Print(Utc(13, 45, 1), TradeLogType.Buy, price: 5001m));
            recorder.RecordedPrints.Should().Be(1, "a print during the outage must not land — the tape is silent");

            hub.SimulateMarketReconnect();
            hub.TransitionsIntoConnected.Should().Be(2, "the test must drive a second Connected, not inspect a path that never ran");
            await WaitUntil(() => hub.SubscribeAttempts > subscribesBeforeOutage
                && hub.TradeSubscriptions.Contains("CON.F.US.TEST.Z26"));

            hub.Raise(Print(Utc(13, 46, 0), TradeLogType.Buy, price: 5002m));
            hub.RaisedToListeners.Should().Be(2, "the post-reconnect print must reach listeners, or subscribe did not restore the set");

            await WaitUntil(
                () => recorder.RecordedPrints == 2,
                because: $"prints={recorder.RecordedPrints} dropped={recorder.DroppedPrints} "
                    + $"faulted={recorder.ExecuteTask?.IsFaulted} "
                    + $"errors={string.Join(" | ", logger.Errors.Select(e => e.Message))}");

            database.Trades.Select(t => t.Price).Should().BeEquivalentTo([5000m, 5002m]);
            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetFootprint_WhileListeningWithNoClosedRow_DoesNotTakeTheEmptyLedgerRefusal()
    {
        // First HTTP listen: subscribe is confirmed, TapeAvailability is Listening, and no
        // TapeCoverage row has been closed yet. A window that overlaps that listen is not "no tape"
        // (gh#365). A quiet market — zero Trades — must not look like a dead subscription.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            database.Trades.Should().BeEmpty("lifecycle writes the ledger; rows are not inferred from Trades");
            CoverageRows(database).Should().NotBeEmpty(
                "a confirmed subscribe must open a TapeCoverage row the tools can read");

            await SeedEsCellAsync(database, listenStart);

            TapeTools tools = Tools(database, tape);
            DateTimeOffset to = listenStart.AddHours(2);

            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, listenStart, to, CancellationToken.None);

            payload.Covered.Start.Should().Be(listenStart);
            payload.Cells.Should().NotBeEmpty();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AfterReconnect_GetFootprint_ConfinesToTheNewOpenRange_NotOnlyTheClosedOne()
    {
        // Disconnect closes A. Re-subscribe opens B. Confine of a window that spans both must
        // include B (the newest run), not stop at A (gh#365).
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            hub.SimulateMarketDisconnect();
            await WaitUntil(() => CoverageRows(database).Count == 1);

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset outageEnd = clock.GetUtcNow();

            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && tape.For("ES").IsListening);

            await SeedEsCellAsync(database, listenStart);

            TapeTools tools = Tools(database, tape);
            DateTimeOffset to = listenStart.AddHours(2);

            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, listenStart, to, CancellationToken.None);

            payload.Covered.Start.Should().Be(outageEnd, "the newest listening run is B, not the closed A");
            payload.Covered.End.Should().Be(to);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALeftoverStillListeningRow_IsDiscarded_WhenTheRecorderStarts()
    {
        DateTimeOffset leftoverStart = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            // A different contract than CountingGateway.DefaultContractId — the one the recorder is
            // about to subscribe — on purpose (gh#579). Seeded under the same key,
            // PersistOpenRangeAsync's own same-(Venue, Instrument, ContractId) retirement would
            // remove this row itself when it opens the fresh listen, satisfying both assertions
            // below whether or not DiscardAbandonedOpenRangesAsync ever ran. A different contract —
            // standing in for a leftover from before a roll — cannot be retired that way, so only
            // the discard (which is deliberately not keyed on ContractId; see its remarks) can
            // remove it, which is the behaviour this test exists to pin.
            database.TapeCoverage.Add(new TapeCoverageRecord
            {
                Venue = "test",
                Instrument = "ES",
                ContractId = "CON.F.US.TEST.Z25",
                RangeStart = leftoverStart,
                RangeEnd = TapeCoverageRecord.StillListeningEnd,
                RecordedAt = leftoverStart,
            });
            await database.SaveChangesAsync();

            await recorder.StartAsync(CancellationToken.None);

            // IsListening is set only after PersistOpenRangeAsync's SaveChanges lands
            // (TradeTapeRecorder.SubscribeOneAsync), strictly after TradeSubscriptions records the
            // subscribe call. Waiting on TradeSubscriptions alone raced that write: a subscription
            // confirmed by the fake before the coverage row is persisted could read the row set as
            // still holding only the leftover, or as empty, depending on which finished first
            // (gh#563). This is the same seam every other test past this one in the file already
            // waits on for the identical reason.
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            IReadOnlyList<TapeCoverageRecord> rows = CoverageRows(database);
            rows.Should().NotContain(row => row.RangeStart == leftoverStart);
            rows.Should().ContainSingle(row =>
                row.RangeStart == listenStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASecondRecordersStart_DoesNotDeleteTheOpenRowOfAnInstrumentItDoesNotRecord()
    {
        // Two HTTP recorders with RecordTape on, split by MarketData__Instruments, against one
        // store. A is listening on ES; B records only NQ. B's start must discard its own NQ
        // leftover and leave A's ES row alone — an unscoped discard deletes every open row in
        // the table, and A then takes the empty-ledger refusal gh#365 closed while it is still
        // writing prints (gh#382). The coverage range is not recoverable: there is no
        // market-tape backfill (ADR-0016).
        string sharedStore = Guid.NewGuid().ToString();
        DateTimeOffset nqLeftoverStart = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        (TradeTapeRecorder recorderA, FakeMarketHub hubA, TopstepXDbContext database, ServiceProvider servicesA, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "ES",
                gateway: new PerInstrumentGateway(),
                sharedDatabaseName: sharedStore);

        await using (servicesA)
        await using (database)
        {
            TapeAvailabilityHolder tapeA = servicesA.GetRequiredService<TapeAvailabilityHolder>();

            database.TapeCoverage.Add(new TapeCoverageRecord
            {
                Venue = "test",
                Instrument = "NQ",
                ContractId = "CON.F.US.ENQ.Z26",
                RangeStart = nqLeftoverStart,
                RangeEnd = TapeCoverageRecord.StillListeningEnd,
                RecordedAt = nqLeftoverStart,
            });
            await database.SaveChangesAsync();

            await recorderA.StartAsync(CancellationToken.None);
            await WaitUntil(() => hubA.TradeSubscriptions.Count > 0 && tapeA.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            CoverageRows(database).Should().ContainSingle(row =>
                row.Instrument == "ES"
                && row.RangeStart == listenStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, listenStart);

            (TradeTapeRecorder recorderB, FakeMarketHub hubB, _, ServiceProvider servicesB, _) =
                Build(
                    McpTransport.Http,
                    recordTape: true,
                    instruments: "NQ",
                    gateway: new PerInstrumentGateway(),
                    sharedDatabaseName: sharedStore);

            await using (servicesB)
            {
                TapeAvailabilityHolder tapeB = servicesB.GetRequiredService<TapeAvailabilityHolder>();

                await recorderB.StartAsync(CancellationToken.None);
                await WaitUntil(() => hubB.TradeSubscriptions.Count > 0 && tapeB.For("NQ").IsListening);

                IReadOnlyList<TapeCoverageRecord> rows = CoverageRows(database);

                rows.Should().ContainSingle(
                    row => row.Instrument == "ES"
                        && row.RangeStart == listenStart
                        && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                    "a recorder that does not record ES must not delete the ES recorder's open listen");

                rows.Should().NotContain(
                    row => row.Instrument == "NQ" && row.RangeStart == nqLeftoverStart,
                    "B's own leftover from a previous run is still a crash leftover it supersedes");

                rows.Should().ContainSingle(
                    row => row.Instrument == "NQ"
                        && row.RangeStart == listenStart
                        && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

                tapeA.For("ES").IsListening.Should().BeTrue();

                TapeTools tools = Tools(database, tapeA);
                ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                    "ES", 5, listenStart, listenStart.AddHours(2), CancellationToken.None);

                payload.Covered.Start.Should().Be(listenStart);
                payload.Cells.Should().NotBeEmpty();

                await recorderB.StopAsync(CancellationToken.None);
            }

            await recorderA.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALeftoverOnARolledAwayContract_IsStillDiscarded_ForAnInstrumentThisStartRecords()
    {
        // The discard is scoped by (Venue, Instrument), not by the front contract, and this is the
        // case that pins it: a crash before a roll leaves an open row on the contract that was in
        // front then. Keyed on ContractId too, that row survives every later start — and the
        // Listening guard is per instrument (VolumeProfileService.IsListening), so it would read
        // as coverage to 9999 on a contract nothing is subscribed to (gh#382).
        DateTimeOffset leftoverStart = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            database.TapeCoverage.Add(new TapeCoverageRecord
            {
                Venue = "test",
                Instrument = "ES",
                ContractId = "CON.F.US.TEST.U26",
                RangeStart = leftoverStart,
                RangeEnd = TapeCoverageRecord.StillListeningEnd,
                RecordedAt = leftoverStart,
            });
            await database.SaveChangesAsync();
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            // The fake hub records the subscription before the recorder persists the open range;
            // Listening is set only after that write lands, so wait for it before reading rows (gh#819).
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            IReadOnlyList<TapeCoverageRecord> rows = CoverageRows(database);

            rows.Should().NotContain(
                row => row.ContractId == "CON.F.US.TEST.U26",
                "a leftover written before a roll is still this process's own, and would otherwise "
                + "claim coverage to 9999 on a contract nothing is listening to");
            rows.Should().ContainSingle(row =>
                row.Instrument == "ES"
                && row.ContractId == "CON.F.US.TEST.Z26"
                && row.RangeStart == listenStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(McpTransport.Stdio, true)]
    [InlineData(McpTransport.Http, false)]
    public async Task ALeftoverStillListeningRow_IsNotDeleted_WhenTheStartDoesNotRecord(
        McpTransport transport,
        bool recordTape)
    {
        // A Cowork stdio child, or HTTP with the switch off, still serves tools against the
        // same store a live HTTP recorder may be writing. Discard must not run on a start
        // that will not record, or that child deletes the HTTP process's still-open row
        // (gh#378). IsListening is the confine guard: a leftover sentinel is not ordinary
        // coverage for this process's own reads.
        DateTimeOffset leftoverStart = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        (TradeTapeRecorder recorder, _, TopstepXDbContext database, ServiceProvider services, _) =
            Build(transport, recordTape);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await SeedStillListeningAsync(database, leftoverStart);

            await recorder.StartAsync(CancellationToken.None);
            // ExecuteTask completion is a real, awaitable signal here — no poll needed, and
            // bounded so a hang (the regression this test pins) still fails fast (gh#407).
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            CoverageRows(database).Should().ContainSingle(
                row => row.RangeStart == leftoverStart
                    && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "a start that will not record must not delete another process's still-open row");

            tape.Value.IsListening.Should().BeFalse();

            Func<Task> withoutHolder = () => new VolumeProfileService(database).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                leftoverStart.AddHours(1),
                leftoverStart.AddHours(3),
                CancellationToken.None);
            Func<Task> withHolder = () => new VolumeProfileService(database, tape).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                leftoverStart.AddHours(1),
                leftoverStart.AddHours(3),
                CancellationToken.None);

            await withoutHolder.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");
            await withHolder.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AStdioStart_DoesNotDeleteALiveHttpListensStillOpenRow()
    {
        // HTTP is Listening with a still-open TapeCoverage row. A Cowork stdio child against
        // the same store must not delete that row — HTTP get_footprint would then take the
        // empty-ledger refusal gh#365 closed (gh#378).
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder http, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider httpServices, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

        await using (httpServices)
        await using (database)
        {
            TapeAvailabilityHolder httpTape = httpServices.GetRequiredService<TapeAvailabilityHolder>();

            await http.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && httpTape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            CoverageRows(database).Should().ContainSingle(row =>
                row.RangeStart == listenStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, listenStart);

            (TradeTapeRecorder stdio, _, _, ServiceProvider stdioServices, _) =
                Build(McpTransport.Stdio, recordTape: true, sharedDatabaseName: sharedStore);

            await using (stdioServices)
            {
                await stdio.StartAsync(CancellationToken.None);
                await WaitUntil(() => stdio.ExecuteTask?.IsCompleted == true);

                CoverageRows(database).Should().ContainSingle(
                    row => row.RangeStart == listenStart
                        && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                    "a Cowork stdio child must not delete the HTTP process's still-open listen");

                httpTape.For("ES").IsListening.Should().BeTrue();

                TapeTools tools = Tools(database, httpTape);
                DateTimeOffset to = listenStart.AddHours(2);

                ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                    "ES", 5, listenStart, to, CancellationToken.None);

                payload.Covered.Start.Should().Be(listenStart);
                payload.Cells.Should().NotBeEmpty();

                await stdio.StopAsync(CancellationToken.None);
            }

            await http.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALeftoverStillListeningRow_IsNotDeleted_WhenRecordTapeIsOnButThereIsNoVenueClient()
    {
        DateTimeOffset leftoverStart = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        (TradeTapeRecorder recorder, _, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true, registerHub: false);

        await using (services)
        await using (database)
        {
            await SeedStillListeningAsync(database, leftoverStart);

            await recorder.StartAsync(CancellationToken.None);
            // ExecuteTask completion is a real, awaitable signal here — no poll needed, and
            // bounded so a hang (the regression this test pins) still fails fast (gh#407).
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            CoverageRows(database).Should().ContainSingle(
                row => row.RangeStart == leftoverStart
                    && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "a start that will not record must not delete a leftover still-open row");

            Func<Task> read = () => new VolumeProfileService(database).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                leftoverStart.AddHours(1),
                leftoverStart.AddHours(3),
                CancellationToken.None);

            await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AnUnreplacedStillOpenRange_DoesNotMergeTheNextListen_AcrossAnOutage()
    {
        // Disconnect at the subscribe instant skips the pending close (end == start) and
        // leaves [A.start, 9999). The next subscribe must not store a second sentinel that
        // MergeAdjacent collapses into one envelope (R-9.5).
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            hub.SimulateMarketDisconnect();
            await WaitUntil(() => !tape.For("ES").IsListening);

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset outageEnd = clock.GetUtcNow();

            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && tape.For("ES").IsListening);

            IReadOnlyList<TapeCoverageRecord> afterReconnect = CoverageRows(database);
            afterReconnect.Should().NotContain(
                row => row.RangeStart == listenStart && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "the unreplaced A sentinel must be retired so it cannot merge with B");
            afterReconnect.Should().ContainSingle(row =>
                row.RangeStart == outageEnd
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, listenStart);

            TapeTools tools = Tools(database, tape);
            DateTimeOffset to = listenStart.AddHours(2);

            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, listenStart, to, CancellationToken.None);

            payload.Covered.Start.Should().Be(outageEnd, "the outage is a hole, not taped by a merged sentinel");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedClosePersist_DoesNotLeaveAStillOpenRow_AsOrdinaryCoverageDuringTheOutage()
    {
        // Pending closes are taken before SaveChanges. A fault that is only logged must not
        // leave [A.start, 9999) for ConfineAsync: get_key_levels volume-* has no tape Require,
        // and Narrowed is false for that sentinel (gh#221).
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingClosedCoverageInterceptor());

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            await SeedEsCellAsync(database, listenStart);

            clock.Advance(TimeSpan.FromSeconds(1));
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && logger.Errors.Exists(entry =>
                    entry.Message.Contains("lifecycle", StringComparison.OrdinalIgnoreCase)));

            CoverageRows(database).Should().NotContain(
                row => row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "a failed close persist must retire the sentinel so it is not ordinary coverage");

            Func<Task> read = () => new VolumeProfileService(database).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                listenStart,
                listenStart.AddHours(2),
                CancellationToken.None);

            await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFailedRetirePersist_DoesNotLeaveAStillOpenRow_AsOrdinaryCoverageDuringTheOutage()
    {
        // The retire SaveChanges is the first persist of a close. A throw there leaves
        // [A.start, 9999) in the store. ConfineAsync must not treat that sentinel as a
        // taped window while Reconnecting — get_key_levels volume-* has no tape Require.
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingRetireCoverageInterceptor());

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            await SeedEsCellAsync(database, listenStart);

            clock.Advance(TimeSpan.FromSeconds(1));
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && logger.Errors.Exists(entry =>
                    entry.Message.Contains("lifecycle", StringComparison.OrdinalIgnoreCase)));

            CoverageRows(database).Should().Contain(
                row => row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "this path pins a retire that did not land; the row may still be stored");

            Func<Task> withoutHolder = () => new VolumeProfileService(database).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                listenStart,
                listenStart.AddHours(2),
                CancellationToken.None);
            Func<Task> whileReconnecting = () => new VolumeProfileService(database, tape).ReadAsync(
                "test",
                new InstrumentId("ES"),
                5,
                listenStart,
                listenStart.AddHours(2),
                CancellationToken.None);

            await withoutHolder.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");
            await whileReconnecting.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no tape*");

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALaterFlushAfterAFailedRetire_DoesNotDeleteTheRestoredListen()
    {
        // The retire throw requeues the close. Restore writes B and is Listening; a later
        // flush (NQ re-subscribe fail) must retire A by RangeStart, not whatever sentinel
        // is live. Deleting B is the empty-ledger refusal while Listening (gh#365).
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "ES,NQ",
                gateway: new PerInstrumentGateway(),
                logger: logger,
                extraInterceptor: new FailingFirstRetireCoverageInterceptor());

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").IsListening && tape.For("NQ").IsListening);

            DateTimeOffset listenA = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && logger.Errors.Exists(entry =>
                    entry.Message.Contains("lifecycle", StringComparison.OrdinalIgnoreCase)));

            hub.SubscribeThrowsFor = "CON.F.US.ENQ.Z26";
            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset listenB = clock.GetUtcNow();
            hub.SimulateMarketReconnect();
            await WaitUntil(() =>
                tape.For("ES").IsListening
                && tape.For("NQ").Reason == TapeUnavailableReason.ConnectedButNotSubscribed
                && CoverageRows(database).Exists(row =>
                    row.Instrument == "ES"
                    && row.RangeStart == listenA
                    && row.RangeEnd != TapeCoverageRecord.StillListeningEnd));

            CoverageRows(database).Should().Contain(row =>
                row.Instrument == "ES"
                && row.RangeStart == listenB
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, listenB);
            TapeTools tools = Tools(database, tape);
            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, listenB, listenB.AddHours(2), CancellationToken.None);

            payload.Covered.Start.Should().Be(listenB);
            payload.Cells.Should().NotBeEmpty();

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TapeCoverage_ClosesAcrossAnOutage_WithNoOverlapOrGapAgainstTheRangesEitherSide()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            DateTimeOffset listenStart = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset outageStart = clock.GetUtcNow();

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => CoverageRows(database).Count == 1);

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset outageEnd = clock.GetUtcNow();

            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2);

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset listenEnd = clock.GetUtcNow();

            await recorder.StopAsync(CancellationToken.None);
            await WaitUntil(() => CoverageRows(database).Count == 2);

            IReadOnlyList<TapeCoverageRecord> ranges = CoverageRows(database);
            ranges.Should().HaveCount(2);

            TapeCoverageRecord before = ranges[0];
            TapeCoverageRecord after = ranges[1];

            before.Venue.Should().Be("test");
            before.Instrument.Should().Be("ES");
            before.ContractId.Should().Be("CON.F.US.TEST.Z26");
            before.RangeStart.Should().Be(listenStart);
            before.RangeEnd.Should().Be(outageStart);

            after.Venue.Should().Be("test");
            after.Instrument.Should().Be("ES");
            after.ContractId.Should().Be("CON.F.US.TEST.Z26");
            after.RangeStart.Should().Be(outageEnd);
            after.RangeEnd.Should().Be(listenEnd);

            // Half-open [Start, End): the outage is exactly [before.End, after.Start).
            before.RangeEnd.Should().BeOnOrBefore(after.RangeStart);
            before.RangeEnd.Should().Be(outageStart, "the closed range must meet the outage with no slack");
            after.RangeStart.Should().Be(outageEnd, "the next range must meet the outage with no slack");
            (after.RangeStart - before.RangeEnd).Should().Be(TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task AFailedOpenPersist_AfterAConfirmedSubscribe_DropsTheVenueSubscription_AndDoesNotStorePrints()
    {
        // Subscribe confirmed, then PersistOpenRangeAsync throws. Treating that as a refused
        // subscribe leaves the hub live and Trades filling a hole TapeCoverage never opened
        // (gh#376 / R-5.7). The venue subscription must be dropped; tools must not see a
        // live tape with no ledger row.
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingOpenCoverageInterceptor());

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.SubscribeAttempts >= 1
                && logger.Errors.Exists(entry => entry.Exception is not null));

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            hub.TradeSubscriptions.Should().BeEmpty(
                "a store fault after a confirmed subscribe must drop the venue subscription");
            hub.UnsubscribeAttempts.Should().BeGreaterThan(0);

            tape.For("ES").IsListening.Should().BeFalse();
            CoverageRows(database).Should().NotContain(
                row => row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "a persist that never landed must not leave a still-open ledger row");

            hub.Raise(Print(Utc(13, 46, 0), TradeLogType.Buy, price: 1m));
            recorder.RecordedPrints.Should().Be(0, "prints must not land after the subscription is dropped");

            await SeedEsCellAsync(database, _receipt);
            TapeTools tools = Tools(database, tape);
            Func<Task> footprint = () => tools.GetFootprint(
                "ES", 5, _receipt, _receipt.AddHours(2), CancellationToken.None);

            (await footprint.Should().ThrowAsync<ModelContextProtocol.McpException>())
                .WithMessage("*not restored*");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALaterRestore_AfterAFailedOpenPersist_OpensANewRange_AndDoesNotCoverTheHole()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingFirstOpenCoverageInterceptor());

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.SubscribeAttempts >= 1
                && logger.Errors.Exists(entry => entry.Exception is not null));

            DateTimeOffset failedListen = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset restoreStart = clock.GetUtcNow();

            hub.SimulateMarketDisconnect();
            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && tape.For("ES").IsListening);

            CoverageRows(database).Should().NotContain(
                row => row.RangeStart == failedListen,
                "the listen that never reached the store is a hole, not a taped window");
            CoverageRows(database).Should().ContainSingle(row =>
                row.RangeStart == restoreStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, restoreStart);
            TapeTools tools = Tools(database, tape);
            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, failedListen, failedListen.AddHours(2), CancellationToken.None);

            payload.Covered.Start.Should().Be(restoreStart, "the later restore must not backdate over the hole");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APrintQueuedBeforeAFailedOpenPersist_IsNotStored_AndALaterFootprintDoesNotCoverItsVolume()
    {
        // PersistOpenRangeAsync holds _store. A print queued then is drained after the
        // throw releases that lock. Writing it leaves volume that ProjectAsync will fold
        // into the next listen's 5-minute bar (gh#376 review).
        CollectingLogger logger = new();
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingFirstHeldOpenCoverageInterceptor(hold, started));

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await started.Task.WaitAsync(BackgroundServiceTestSupport.DefaultCompletionBudget);

            hub.Raise(Print(Utc(14, 30, 0), TradeLogType.Buy, price: 5000.25m));
            hold.SetResult();
            await WaitUntil(() =>
                hub.UnsubscribeAttempts >= 1
                && logger.Errors.Exists(entry => entry.Exception is not null));

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset restoreStart = clock.GetUtcNow();
            hub.SimulateMarketDisconnect();
            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && tape.For("ES").IsListening);

            recorder.RecordedPrints.Should().Be(0, "a queued print must not land without a ledger row");
            database.ChangeTracker.Clear();
            database.Trades.Should().BeEmpty(
                "the uncovered print must still be absent after the later listen opens");

            CoverageRows(database).Should().ContainSingle(row =>
                row.RangeStart == restoreStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            TapeTools tools = Tools(database, tape);
            Func<Task<ToolPayloads.FootprintSeries>> footprint = () => tools.GetFootprint(
                "ES", 5, _receipt, _receipt.AddHours(2), CancellationToken.None);

            (await footprint.Should().ThrowAsync<ModelContextProtocol.McpException>())
                .WithMessage("*", "the uncovered print must not become a covered cell");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AHubDropDuringUnsubscribeAfterAFailedOpenPersist_DoesNotWriteAClosedRangeForThatListen()
    {
        // _openRanges assigned before PersistOpenRangeAsync, removed after unsubscribe
        // returns. A disconnect mid-await snapshots the never-stored listen into
        // _pendingCloses; PersistPendingClosesAsync writes [T_failed, disconnectEnd)
        // even when no still-open row exists (gh#376 review).
        CollectingLogger logger = new();
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingFirstOpenCoverageInterceptor());

        hub.UnsubscribeHold = hold;
        hub.UnsubscribeStarted = started;

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await started.Task.WaitAsync(BackgroundServiceTestSupport.DefaultCompletionBudget);

            DateTimeOffset failedListen = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset disconnectAt = clock.GetUtcNow();

            hub.SimulateMarketDisconnect();
            hold.SetResult();

            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset restoreStart = clock.GetUtcNow();
            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2 && tape.For("ES").IsListening);

            CoverageRows(database).Should().NotContain(
                row => row.RangeStart == failedListen,
                "a hub drop during the drop-subscribe must not close a listen that never reached the store");
            CoverageRows(database).Should().NotContain(
                row => row.RangeEnd == disconnectAt);
            CoverageRows(database).Should().ContainSingle(row =>
                row.RangeStart == restoreStart
                && row.RangeEnd == TapeCoverageRecord.StillListeningEnd);

            await SeedEsCellAsync(database, restoreStart);
            TapeTools tools = Tools(database, tape);
            ToolPayloads.FootprintSeries payload = await tools.GetFootprint(
                "ES", 5, failedListen, failedListen.AddHours(2), CancellationToken.None);

            payload.Covered.Start.Should().Be(restoreStart, "the phantom close must not tape the hole");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AHubDropWhileTheOpenPersistIsInFlight_ClosesThatListen_WhenThePersistThenLands()
    {
        // The open persist is a query plus SaveChanges. A drop while it runs must still be able
        // to snapshot the listen: lose that snapshot and the still-open row it then writes is
        // closed by the next shutdown, taping straight through the outage (gh#376 review).
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                extraInterceptor: new HeldFirstOpenCoverageInterceptor(hold, started));

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await started.Task.WaitAsync(BackgroundServiceTestSupport.DefaultCompletionBudget);

            DateTimeOffset listen = clock.GetUtcNow();
            clock.Advance(TimeSpan.FromSeconds(1));
            DateTimeOffset disconnectAt = clock.GetUtcNow();

            hub.SimulateMarketDisconnect();
            hold.SetResult();

            await WaitUntil(
                () => CoverageRows(database).Exists(row => row.RangeEnd == disconnectAt),
                "a listen that reached the store is closed at the drop that interrupted it");

            CoverageRows(database).Should().ContainSingle(row =>
                row.RangeStart == listen && row.RangeEnd == disconnectAt);
            CoverageRows(database).Should().NotContain(
                row => row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "a sentinel nobody closes is coverage across an outage");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APrintQueuedWhileTheSubscribeIsInFlight_IsNotStored_WhenTheOpenPersistThenFails()
    {
        // The venue can print as soon as it accepts the subscribe, so a print is queued before
        // the confirm the coverage range starts from. Letting it through because it predates
        // that confirm stores volume no ledger row ever covered (gh#376 review).
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new FailingOpenCoverageInterceptor());

        hub.WhileSubscribing = () =>
        {
            hub.Raise(Print(Utc(14, 30, 0), TradeLogType.Buy, price: 5000.25m));
            clock.Advance(TimeSpan.FromSeconds(1));
        };

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(
                () => logger.Warnings.Exists(message =>
                    message.Contains("without a persisted coverage open", StringComparison.Ordinal)),
                "a print queued during the subscribe is suppressed with the listen whose open failed");

            recorder.RecordedPrints.Should().Be(0);
            database.ChangeTracker.Clear();
            database.Trades.Should().BeEmpty("volume with no ledger row is a hole, not a taped print");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AResubscribeFailure_IsSurfaced_AndLeavesTheOpenRangeClosed()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true, logger: logger);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            clock.Advance(TimeSpan.FromSeconds(1));
            InvalidOperationException refused = new("the venue refused the trade re-subscribe");
            hub.SubscribeThrowsAfterFirst = refused;

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => CoverageRows(database).Count == 1);

            hub.SimulateMarketReconnect();

            // WAIT FOR THE LOG LINE, NOT THE ATTEMPT (gh#1070). The hub counts the attempt before it throws, and
            // the recorder logs only once its catch runs, so asserting the line straight after the attempt raced it.
            await WaitUntil(() => logger.Errors.Exists(entry =>
                entry.Exception == refused
                && entry.Message.Contains("re-subscribe", StringComparison.OrdinalIgnoreCase)));

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            CoverageRows(database).Should().ContainSingle(
                "a failed re-subscribe must not open a new range, and must leave the prior range closed");

            hub.Raise(Print(Utc(13, 46, 0), TradeLogType.Buy, price: 1m));
            recorder.RecordedPrints.Should().Be(0, "a failed restore is not listening");

            await recorder.StopAsync(CancellationToken.None);

            recorder.ExecuteTask.IsFaulted.Should().BeFalse();
            CoverageRows(database).Should().ContainSingle();
        }
    }

    [Fact]
    public async Task TapeHealth_ChangesWhenTheHubDropsAndRestores()
    {
        // Drive the hub. Reading a field the test just wrote is not a test.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.None);

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => !tape.For("ES").IsListening);

            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.Reconnecting);
            tape.For("ES").Explanation.Should().MatchRegex("(?i)reconnect|restore|restart");

            hub.SimulateMarketReconnect();
            await WaitUntil(() => tape.For("ES").IsListening);

            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.None);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ConnectedButNotSubscribed_IsNotReportedAsListening()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            hub.SubscribeThrowsAfterFirst =
                new InvalidOperationException("the venue refused the trade re-subscribe");

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => tape.For("ES").Reason == TapeUnavailableReason.Reconnecting);

            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.SubscribeAttempts >= 2);

            tape.For("ES").IsListening.Should().BeFalse(
                "Connected is not listening — a failed restore must not look healthy");
            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.ConnectedButNotSubscribed);
            tape.For("ES").Explanation.Should().MatchRegex("(?i)not restored|subscriptions");

            recorder.ExecuteTask.Should().NotBeNull();
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse(
                "a faulted ExecuteTask is what Program.AnyFaulted reads");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(McpTransport.Stdio, true)]
    [InlineData(McpTransport.Http, false)]
    public async Task TapeHealth_IsNeverStarted_WhenStdioOrTheSwitchIsOff(
        McpTransport transport,
        bool recordTape)
    {
        (TradeTapeRecorder recorder, _, TopstepXDbContext database, ServiceProvider services, _) =
            Build(transport, recordTape);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();

            await recorder.StartAsync(CancellationToken.None);
            // ExecuteTask completion is a real, awaitable signal here — no poll needed, and
            // bounded so a hang (the regression this test pins) still fails fast (gh#407).
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            tape.Value.IsListening.Should().BeFalse();
            tape.Value.Reason.Should().Be(TapeUnavailableReason.NeverStarted);
            tape.Value.Explanation.Should().MatchRegex("(?i)http|recordtape");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASecondRecorderOnTheSameInstrument_DoesNotSubscribe_AndNamesTheOtherHolder()
    {
        // The card. Two subscribers on one tape double every volume, and a doubled delta looks
        // like order flow rather than like a bug (ADR-0016). gh#382 made the collision survivable
        // by scoping the discard; it did not make it illegal. The claim does (gh#404).
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder first, FakeMarketHub firstHub, TopstepXDbContext database, ServiceProvider firstServices, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

        await using (firstServices)
        await using (database)
        {
            TapeAvailabilityHolder firstTape = firstServices.GetRequiredService<TapeAvailabilityHolder>();

            await first.StartAsync(CancellationToken.None);
            await WaitUntil(() => firstHub.TradeSubscriptions.Count > 0 && firstTape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();

            (TradeTapeRecorder second, FakeMarketHub secondHub, _, ServiceProvider secondServices, _) =
                Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

            await using (secondServices)
            {
                TapeAvailabilityHolder secondTape = secondServices.GetRequiredService<TapeAvailabilityHolder>();

                await second.StartAsync(CancellationToken.None);
                await WaitUntil(
                    () => secondTape.For("ES").Reason == TapeUnavailableReason.HeldByAnotherRecorder,
                    "a second recorder on a claimed instrument is refused");

                secondHub.TradeSubscriptions.Should().BeEmpty(
                    "the second recorder must not subscribe to a tape another process is recording");
                second.RecordedPrints.Should().Be(0);

                secondTape.For("ES").Explanation.Should().Contain("Another recorder");

                second.ExecuteTask!.IsFaulted.Should().BeFalse(
                    "Program.AnyFaulted reads a faulted ExecuteTask; a refusal must not take the host down (gh#76)");
                second.ExecuteTask!.IsCompleted.Should().BeFalse(
                    "it stays up to retry: quitting would leave nothing recording once the holder drains");

                // The first recorder is untouched: still listening, still covered.
                firstTape.For("ES").IsListening.Should().BeTrue();
                CoverageRows(database).Should().ContainSingle(row =>
                    row.Instrument == "ES"
                    && row.RangeStart == listenStart
                    && row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                    "the refused start never reached the discard, so it cannot supersede a live listen");

                await second.StopAsync(CancellationToken.None);
            }

            await first.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARefusedRecorder_TakesOverWhenTheHolderReleases_SoARollingRedeployKeepsRecording()
    {
        // The rolling redeploy, end to end and overlapping. The new container starts while the old
        // one is still draining and is refused; the old one then exits and tombstones its row. If the
        // refusal were final, *nothing* would be recording from that moment on — permanently, and
        // a tape gap has no backfill. That is a worse outcome than the double-recording this card
        // set out to prevent, so a refusal is re-attempted on the renewal cadence (gh#404).
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder draining, FakeMarketHub drainingHub, TopstepXDbContext database, ServiceProvider drainingServices, _) =
            Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

        await using (drainingServices)
        await using (database)
        {
            TapeAvailabilityHolder drainingTape = drainingServices.GetRequiredService<TapeAvailabilityHolder>();
            await draining.StartAsync(CancellationToken.None);
            await WaitUntil(() => drainingHub.TradeSubscriptions.Count > 0 && drainingTape.For("ES").IsListening);

            (TradeTapeRecorder arriving, FakeMarketHub arrivingHub, _, ServiceProvider arrivingServices, FakeTimeProvider arrivingClock) =
                Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

            await using (arrivingServices)
            {
                TapeAvailabilityHolder arrivingTape = arrivingServices.GetRequiredService<TapeAvailabilityHolder>();

                await arriving.StartAsync(CancellationToken.None);
                await WaitUntil(
                    () => arrivingTape.For("ES").Reason == TapeUnavailableReason.HeldByAnotherRecorder,
                    "the old container still holds the claim");
                arrivingHub.TradeSubscriptions.Should().BeEmpty();

                // The old container finishes draining and exits, releasing its claim.
                await draining.StopAsync(CancellationToken.None);
                await WaitUntil(() => LeaseRows(database).Any(row => row.StopReason != null));

                arrivingClock.Advance(TapeLease.DefaultTimeToLive / 3);

                await WaitUntil(
                    () => arrivingHub.TradeSubscriptions.Count > 0 && arrivingTape.For("ES").IsListening,
                    "the refused recorder re-attempts and takes the freed claim, rather than "
                    + "leaving the tape unrecorded forever");

                arrivingTape.For("ES").IsListening.Should().BeTrue(
                    "the recorded refusal is cleared once the claim is actually held");
                LeaseRows(database).Should().ContainSingle(row => row.Instrument == "ES");

                CoverageRows(database).Should().Contain(row =>
                    row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                    "the arriving recorder opens its own listen once it holds the claim");

                await arriving.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task TheSplitByInstrumentDeployment_StillStartsBothRecorders()
    {
        // The claim is per (Venue, Instrument), so the deployment gh#382 protects stays legal. A
        // whole-store claim would have outlawed it, which is why the granularity is written down.
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder es, FakeMarketHub esHub, TopstepXDbContext database, ServiceProvider esServices, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "ES",
                gateway: new PerInstrumentGateway(),
                sharedDatabaseName: sharedStore);

        await using (esServices)
        await using (database)
        {
            TapeAvailabilityHolder esTape = esServices.GetRequiredService<TapeAvailabilityHolder>();
            await es.StartAsync(CancellationToken.None);
            await WaitUntil(() => esHub.TradeSubscriptions.Count > 0 && esTape.For("ES").IsListening);

            (TradeTapeRecorder nq, FakeMarketHub nqHub, _, ServiceProvider nqServices, _) =
                Build(
                    McpTransport.Http,
                    recordTape: true,
                    instruments: "NQ",
                    gateway: new PerInstrumentGateway(),
                    sharedDatabaseName: sharedStore);

            await using (nqServices)
            {
                TapeAvailabilityHolder nqTape = nqServices.GetRequiredService<TapeAvailabilityHolder>();
                await nq.StartAsync(CancellationToken.None);
                await WaitUntil(
                    () => nqHub.TradeSubscriptions.Count > 0 && nqTape.For("NQ").IsListening,
                    "a recorder that records different instruments is not the collision being refused");

                esTape.For("ES").IsListening.Should().BeTrue();
                LeaseRows(database).Should().HaveCount(2);

                await nq.StopAsync(CancellationToken.None);
            }

            await es.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APartlyRefusedRecorder_RecordsWhatItHolds_AndPicksUpTheRestWhenItFrees()
    {
        // A refusal is per instrument, so a start that loses one keeps the others. The one it lost
        // is not abandoned either.
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder nqOnly, FakeMarketHub nqHub, TopstepXDbContext database, ServiceProvider nqServices, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                instruments: "NQ",
                gateway: new PerInstrumentGateway(),
                sharedDatabaseName: sharedStore);

        await using (nqServices)
        await using (database)
        {
            TapeAvailabilityHolder nqTape = nqServices.GetRequiredService<TapeAvailabilityHolder>();
            await nqOnly.StartAsync(CancellationToken.None);
            await WaitUntil(() => nqHub.TradeSubscriptions.Count > 0 && nqTape.For("NQ").IsListening);

            (TradeTapeRecorder both, FakeMarketHub bothHub, _, ServiceProvider bothServices, FakeTimeProvider bothClock) =
                Build(
                    McpTransport.Http,
                    recordTape: true,
                    instruments: "ES,NQ",
                    gateway: new PerInstrumentGateway(),
                    sharedDatabaseName: sharedStore);

            await using (bothServices)
            {
                TapeAvailabilityHolder bothTape = bothServices.GetRequiredService<TapeAvailabilityHolder>();
                await both.StartAsync(CancellationToken.None);

                await WaitUntil(
                    () => bothTape.For("ES").IsListening
                        && bothTape.For("NQ").Reason == TapeUnavailableReason.HeldByAnotherRecorder,
                    "ES was free and NQ was not, and one refusal does not refuse the other");

                bothHub.TradeSubscriptions.Should().ContainSingle()
                    .Which.Should().Be("CON.F.US.EP.Z26");

                await nqOnly.StopAsync(CancellationToken.None);
                bothClock.Advance(TapeLease.DefaultTimeToLive / 3);

                await WaitUntil(
                    () => bothTape.For("NQ").IsListening,
                    "the instrument it was refused is re-attempted, not written off");
                bothHub.TradeSubscriptions.Should().HaveCount(2);

                await both.StopAsync(CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task ACrashedHoldersClaim_RefusesARestartSecondsLater_ThenLapsesAndIsTakenOver()
    {
        // The realistic crash: the dead process left its row behind mid-term, because a crash
        // skips the release. A container coming back seconds later is therefore refused — and the
        // point of the retry tick is that this is a bounded gap of at most one term, not a
        // permanent stop. Both halves are asserted here; a fixture that seeds a claim which
        // expired an hour ago tests only the easy half.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true);

        await using (services)
        await using (database)
        {
            DateTimeOffset crashedAt = _receipt - TimeSpan.FromSeconds(5);
            database.TapeLeases.Add(new TapeLeaseRecord
            {
                Venue = "test",
                Instrument = "ES",
                OwnerId = "a-process-that-crashed",
                Generation = 7,
                AcquiredAt = crashedAt,
                HeartbeatAt = crashedAt,
                ExpiresAt = crashedAt + TapeLease.DefaultTimeToLive,
            });
            await database.SaveChangesAsync();

            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);

            await WaitUntil(
                () => tape.For("ES").Reason == TapeUnavailableReason.HeldByAnotherRecorder,
                "the crashed holder's term has not run out yet, and a quiet holder is still a holder");
            hub.TradeSubscriptions.Should().BeEmpty();
            LeaseRows(database).Should().ContainSingle(row => row.OwnerId == "a-process-that-crashed");

            // The term runs out with nobody renewing it.
            clock.Advance(TapeLease.DefaultTimeToLive);

            await WaitUntil(
                () => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening,
                "a lapsed claim is reclaimable on the retry tick, or one crash silences the tape "
                + "until an operator finds the row by hand");

            LeaseRows(database).Should().ContainSingle(row =>
                row.Instrument == "ES"
                && row.OwnerId != "a-process-that-crashed"
                && row.Generation == 8);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARecorderWhoseClaimIsTakenOver_ClosesItsRangeOnItsOwnClock_NotTheReplacements()
    {
        // A takeover is only reachable once the holder's term has run out, so the replacement
        // stamps AcquiredAt at or after that expiry — and if the two clocks disagree, arbitrarily
        // far past it. Closing the retiring range at that value lets another host's clock decide
        // how much coverage this process claims, and extends the range over a window in which this
        // process had already unsubscribed and stored nothing. A covered window with no prints
        // reads as "the market was quiet", which is the absence-versus-coverage confusion gh#365
        // and gh#376 exist to prevent.
        //
        // The close is therefore this process's own arithmetic: the last instant it was both
        // entitled to write — the same expiry the fence uses — and still listening.
        TimeSpan timeToLive = TapeLease.DefaultTimeToLive;
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true, leaseTimeToLive: timeToLive);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            DateTimeOffset term = listenStart + timeToLive;

            hub.Raise(Print(Utc(13, 45, 0), TradeLogType.Buy, price: 5000m));
            await WaitUntil(() => recorder.RecordedPrints == 1, "the recorder is genuinely recording");

            // A replacement on a clock running a term and a half ahead. TryAcquireAsync only takes
            // a lapsed row and stamps AcquiredAt from its own clock, so this is the shape a real
            // skewed taker writes: at or after this holder's expiry, never before it.
            DateTimeOffset foreignHandover = term + TimeSpan.FromSeconds(60);
            database.ChangeTracker.Clear();
            TapeLeaseRecord row = database.TapeLeases.Single();
            row.OwnerId = "the-process-that-took-over";
            row.Generation++;
            row.AcquiredAt = foreignHandover;
            row.ExpiresAt = foreignHandover + timeToLive;
            await database.SaveChangesAsync();

            // A print in the window this process still believes is its own.
            hub.Raise(Print(Utc(13, 45, 10), TradeLogType.Buy, price: 5001m));
            await WaitUntil(() => recorder.RecordedPrints == 2);

            DateTimeOffset noticed = listenStart + timeToLive / 3;
            clock.Advance(timeToLive / 3);

            await WaitUntil(
                () => tape.For("ES").Reason == TapeUnavailableReason.ClaimTakenOver,
                "a renewal that finds the row taken is a loss, and the loser stands down");

            hub.TradeSubscriptions.Should().BeEmpty(
                "the evicted recorder drops the venue subscription rather than doubling the tape");

            TapeCoverageRecord range = CoverageRows(database).Should().ContainSingle().Subject;
            range.RangeStart.Should().Be(listenStart);
            range.RangeEnd.Should().Be(noticed,
                "it stopped listening here, and that is earlier than its own expiry");
            range.RangeEnd.Should().NotBe(foreignHandover,
                "another host's clock must not decide how much coverage this process claims");
            range.RangeEnd.Should().BeOnOrBefore(term,
                "it was never entitled to write past its own expiry, so it cannot claim past it");

            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AFeedWriteThatLosesTheClaim_StandsDown_AndReattemptsIt()
    {
        // The same race a renewal treats as a loss. Dropping the claim from the local
        // set and not standing down leaves the subscription up and the coverage range open.
        FeedWriteTakeoverInterceptor race = new();
        (
            TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                extraInterceptor: race);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);

            await WaitUntil(
                () => tape.For("ES").Reason == TapeUnavailableReason.ClaimTakenOver
                    && hub.TradeSubscriptions.Count == 0,
                "a feed write that loses the generation stands down, the way a lost renewal does");

            race.Races.Should().Be(1, "the takeover has to be the write's race, not some other stop");
            recorder.HoldsRecorderLease.Should().BeFalse();
            CoverageRows(database).Should().NotContain(
                row => row.RangeEnd == TapeCoverageRecord.StillListeningEnd,
                "standing down retires the open range the silent drop would leave listening");

            // The refused save left the row ours. The renew tick re-attempts it, and the
            // second feed write is not raced, so the subscription comes back.
            clock.Advance(TapeLease.DefaultTimeToLive / 3);

            await WaitUntil(
                () => tape.For("ES").IsListening && hub.TradeSubscriptions.Count == 1,
                "the lost claim is re-attempted on the renew tick rather than dropped");
            race.Races.Should().BeGreaterThan(1);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ASkewedTakeover_LeavesItsOverlapPrintsInsideACoveredRange_TheKnownResidual()
    {
        // The residual, pinned so nobody re-reads it as fixed. A replacement whose clock runs more
        // than a term ahead can take the claim while this process still believes it is inside its
        // own term, so both write for a while. The fence cannot see that — it compares this
        // process's clock to an expiry this process wrote — and no close value moves those prints
        // out of the retiring range, because they were written inside the term the range covers.
        //
        // Nothing downstream saves it either: FootprintProjector reads every Trades row for the
        // instrument with no coverage join and no time predicate, so a duplicate is aggregated
        // into a cell whatever the ledger says. Sequence is per process, so the two copies take
        // different keys and do not collapse. The only mitigation is one clock.
        TimeSpan timeToLive = TapeLease.DefaultTimeToLive;
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(McpTransport.Http, recordTape: true, leaseTimeToLive: timeToLive);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            DateTimeOffset listenStart = clock.GetUtcNow();
            DateTimeOffset term = listenStart + timeToLive;

            database.ChangeTracker.Clear();
            TapeLeaseRecord row = database.TapeLeases.Single();
            row.OwnerId = "a-recorder-whose-clock-runs-ahead";
            row.Generation++;
            row.AcquiredAt = term + TimeSpan.FromSeconds(60);
            row.ExpiresAt = term + timeToLive;
            await database.SaveChangesAsync();

            // This process has been replaced already and cannot tell. It keeps recording.
            hub.Raise(Print(Utc(13, 45, 5), TradeLogType.Buy, price: 5002m));
            await WaitUntil(() => recorder.RecordedPrints == 1,
                "the fence reads this process's own term, which has not run out, so it stores");

            clock.Advance(timeToLive / 3);
            await WaitUntil(
                () => tape.For("ES").Reason == TapeUnavailableReason.ClaimTakenOver);

            TapeCoverageRecord range = CoverageRows(database).Should().ContainSingle().Subject;
            TradeRecord overlap = TradeRows(database).Should().ContainSingle().Subject;

            overlap.RecordedAt.Should().BeOnOrAfter(range.RangeStart);
            overlap.RecordedAt.Should().BeBefore(range.RangeEnd,
                "the overlap print sits INSIDE the retiring range — this is the residual, not a "
                + "safety property: a reader counts it, and if the replacement stored the same "
                + "print it is counted twice. Only a synchronised clock prevents it");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task APausedHolderPastItsTerm_StoresNoPrint_EvenBeforeItsRenewalHasReturned()
    {
        // The case the fence exists for, and the one the issue named: a holder that is merely
        // paused past its expiry — a stall, a store that has stopped answering — while another
        // start is already entitled to take over. Standing down at the next tick is not enough,
        // because the tick is exactly what is not happening. Here the renewal is held inside the
        // store, so the recorder is past its term and has been told nothing at all; a print
        // arriving now must still not be stored.
        //
        // It also pins the design point that makes that possible: the fence reads no lock, so it
        // answers while the renewal holds the lease gate.
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource renewalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CollectingLogger logger = new();
        TimeSpan timeToLive = TapeLease.DefaultTimeToLive;

        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, FakeTimeProvider clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new HoldingLeaseRenewalInterceptor(hold, renewalStarted),
                leaseTimeToLive: timeToLive);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            hub.Raise(Print(Utc(13, 45, 0), TradeLogType.Buy, price: 5000m));
            await WaitUntil(() => recorder.RecordedPrints == 1, "a print inside the term is stored");

            // The term runs out. The renewal tick fires and gets stuck in the store, which is what
            // a paused holder looks like from the outside.
            clock.Advance(timeToLive);
            await renewalStarted.Task.WaitAsync(BackgroundServiceTestSupport.DefaultCompletionBudget);

            hub.Raise(Print(Utc(13, 45, 10), TradeLogType.Buy, price: 5001m));

            await WaitUntil(
                () => logger.Warnings.Any(warning => warning.Contains(
                    "after this recorder\'s tape claim expired", StringComparison.Ordinal)),
                "the print is refused by the claim, not merely delayed");

            recorder.RecordedPrints.Should().Be(1,
                "the earliest instant another process may hold this claim is the latest instant "
                + "this one may write, so a print past the term is not stored at all");
            TradeRows(database).Should().ContainSingle();

            hold.TrySetResult();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AHolderThatCannotRenewBeforeItsTermRunsOut_ClosesAtItsExpiry_NotAtWhenItNoticed()
    {
        // Two things nothing else reaches.
        //
        // First the store-outage forfeit: the renewals fail, the term runs out, and the holder
        // gives the instrument up rather than recording without a claim it can show. Nothing else
        // in the suite makes a renewal throw.
        //
        // Second, and the reason this test exists: it is the only path where the notice lands
        // *after* the expiry, so it is the only one that discriminates the two halves of the
        // close. Everywhere else the holder notices while still inside its term and the close is
        // the notice, which a broken clamp would also produce. Here the range must stop at the
        // expiry — the same instant the fence stopped storing prints — because the window between
        // the expiry and the notice is one this recorder was already dropping prints in. Claiming
        // it would publish a covered window with nothing in it, which reads as a quiet market
        // rather than as an absence: the confusion gh#365 and gh#376 exist to prevent.
        TimeSpan timeToLive = TapeLease.DefaultTimeToLive;
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                extraInterceptor: new RefusingLeaseRenewalInterceptor(),
                leaseTimeToLive: timeToLive);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            // The renewal loop starts after listening does. Advancing before its timer exists
            // creates that timer at the new time, so the renewal never runs and the holder never
            // notices the lapse.
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0
                && tape.For("ES").IsListening
                && clock.ArmedDelays(timeToLive / 3) > 0);

            DateTimeOffset listenStart = clock.GetUtcNow();
            DateTimeOffset term = listenStart + timeToLive;

            // The store stops taking renewals and the term runs out before the loop next wakes,
            // so the notice is strictly later than the expiry.
            DateTimeOffset noticed = listenStart + timeToLive + TimeSpan.FromSeconds(10);
            clock.Advance(timeToLive + TimeSpan.FromSeconds(10));

            await WaitUntil(
                () => !tape.For("ES").IsListening,
                "a holder that cannot show it still holds the claim gives the instrument up");

            hub.TradeSubscriptions.Should().BeEmpty(
                "it stops listening rather than recording under a claim it cannot renew");

            TapeCoverageRecord range = CoverageRows(database).Should().ContainSingle().Subject;
            range.RangeStart.Should().Be(listenStart);
            range.RangeEnd.Should().Be(term,
                "the range stops where the fence stopped storing prints, not where the loop "
                + "happened to wake up");
            range.RangeEnd.Should().NotBe(noticed,
                "the window between the expiry and the notice held no stored print, so claiming "
                + "it would report an absence as a quiet market");

            tape.For("ES").Explanation.Should().Contain("renew",
                "nobody necessarily took this claim — it lapsed — and sending an operator to hunt "
                + "a second recorder that does not exist is the wrong instruction");

            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ACleanStop_ReleasesTheClaim_SoARedeployDoesNotWaitOutTheTimeToLive()
    {
        string sharedStore = Guid.NewGuid().ToString();
        (TradeTapeRecorder stopping, FakeMarketHub stoppingHub, TopstepXDbContext database, ServiceProvider stoppingServices, _) =
            Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

        await using (stoppingServices)
        await using (database)
        {
            TapeAvailabilityHolder tape = stoppingServices.GetRequiredService<TapeAvailabilityHolder>();
            await stopping.StartAsync(CancellationToken.None);
            await WaitUntil(() => stoppingHub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening);

            await stopping.StopAsync(CancellationToken.None);
            await WaitUntil(() => LeaseRows(database).Any(row => row.StopReason != null));
        }

        (TradeTapeRecorder next, FakeMarketHub nextHub, TopstepXDbContext nextDatabase, ServiceProvider nextServices, _) =
            Build(McpTransport.Http, recordTape: true, sharedDatabaseName: sharedStore);

        await using (nextServices)
        await using (nextDatabase)
        {
            TapeAvailabilityHolder tape = nextServices.GetRequiredService<TapeAvailabilityHolder>();
            await next.StartAsync(CancellationToken.None);
            await WaitUntil(
                () => nextHub.TradeSubscriptions.Count > 0 && tape.For("ES").IsListening,
                "a rolling redeploy must not have to wait out a claim nobody holds");

            await next.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(McpTransport.Stdio, true)]
    [InlineData(McpTransport.Http, false)]
    public async Task AStartThatWillNotRecord_ClaimsNothing_SoItCannotLockOutTheRecorder(
        McpTransport transport,
        bool recordTape)
    {
        // A Cowork stdio child and a switch-off HTTP instance both still serve tools against the
        // same store. Neither subscribes, so neither may take a claim the recording process needs
        // — the same reason they do not run the coverage discard (gh#378).
        (TradeTapeRecorder recorder, _, TopstepXDbContext database, ServiceProvider services, _) =
            Build(transport, recordTape);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            // ExecuteTask completion is a real, awaitable signal here — no poll needed, and
            // bounded so a hang (the regression this test pins) still fails fast (gh#407).
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            LeaseRows(database).Should().BeEmpty();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    private static List<TradeRecord> TradeRows(TopstepXDbContext database)
    {
        database.ChangeTracker.Clear();
        return [.. database.Trades.OrderBy(row => row.RecordedAt).ThenBy(row => row.Sequence)];
    }

    private static List<TapeLeaseRecord> LeaseRows(TopstepXDbContext database)
    {
        database.ChangeTracker.Clear();
        return [.. database.TapeLeases.OrderBy(row => row.Instrument)];
    }

    private static DateTime Utc(int hour, int minute, int second) =>
        new(2026, 8, 28, hour, minute, second, DateTimeKind.Utc);

    private static List<TapeCoverageRecord> CoverageRows(TopstepXDbContext database)
    {
        database.ChangeTracker.Clear();
        return [.. database.TapeCoverage.OrderBy(row => row.RangeStart)];
    }

    private static async Task SeedStillListeningAsync(TopstepXDbContext database, DateTimeOffset start)
    {
        database.TapeCoverage.Add(new TapeCoverageRecord
        {
            Venue = "test",
            Instrument = "ES",
            ContractId = "CON.F.US.TEST.Z26",
            RangeStart = start,
            RangeEnd = TapeCoverageRecord.StillListeningEnd,
            RecordedAt = start,
        });
        await database.SaveChangesAsync();
    }

    private static async Task SeedEsCellAsync(TopstepXDbContext database, DateTimeOffset bucket)
    {
        database.FootprintCells.Add(new FootprintCellRecord
        {
            Venue = "test",
            Instrument = "ES",
            ResolutionMinutes = 5,
            BucketStart = bucket,
            Price = 5000m,
            BuyVolume = 4,
            SellVolume = 1,
            RecordedAt = bucket,
        });
        await database.SaveChangesAsync();
    }

    private static async Task SeedNqCellsAsync(TopstepXDbContext database)
    {
        DateTimeOffset fourteen = new(2026, 8, 18, 14, 0, 0, TimeSpan.Zero);
        DateTimeOffset sixteen = new(2026, 8, 18, 16, 0, 0, TimeSpan.Zero);
        DateTimeOffset bucket = new(2026, 8, 18, 14, 30, 0, TimeSpan.Zero);

        database.TapeCoverage.Add(new TapeCoverageRecord
        {
            Venue = "test",
            Instrument = "NQ",
            ContractId = "CON.F.US.ENQ.Z26",
            RangeStart = fourteen,
            RangeEnd = sixteen,
            RecordedAt = sixteen,
        });
        database.FootprintCells.Add(new FootprintCellRecord
        {
            Venue = "test",
            Instrument = "NQ",
            ResolutionMinutes = 5,
            BucketStart = bucket,
            Price = 18000m,
            BuyVolume = 4,
            SellVolume = 1,
            RecordedAt = sixteen,
        });
        await database.SaveChangesAsync();
    }

    private static TapeTools Tools(TopstepXDbContext database, TapeAvailabilityHolder tape)
    {
        IOptions<MarketDataOptions> options = Options.Create(new MarketDataOptions
        {
            Instruments = "ES,NQ",
            MaxRows = 5_000,
            SessionCloseCentral = "16:00",
        });
        BarSessionCalendar calendar = BarSessionCalendar.Parse("16:00", []);
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 8, 18, 16, 0, 0, TimeSpan.Zero));
        CountingGateway gateway = new([]);

        return new TapeTools(
            new InstrumentResolver(new InstrumentRegistry(options), new StoreAvailabilityHolder()),
            database,
            gateway,
            new ToolGuards(options),
            tape,
            new VolumeProfileService(database, tape),
            new VolumeFrontReader(new TapeVolumeFrontService(database, gateway, calendar)),
            new FootprintCacheService(
                database,
                new FootprintProjector(database, NullLogger<FootprintProjector>.Instance),
                clock,
                NullLogger<FootprintCacheService>.Instance,
                _telemetry),
            _telemetry);
    }

    private static TradeUpdate Print(
        DateTime timestamp,
        TradeLogType? type,
        decimal price,
        string contractId = "CON.F.US.TEST.Z26") =>
        new()
        {
            ContractId = contractId,
            SymbolId = "F.US.EP",
            Price = price,
            Timestamp = timestamp,
            Type = type,
            Volume = 3m,
        };

    // ── What the hub is worth as numbers (gh#536) ────────────────────────────────────────────────────
    //
    // Nothing instruments SignalR. The vendor client's market-hub stream runs over
    // Microsoft.AspNetCore.SignalR.Client, which no instrumentation package covers, and
    // MarqSpec.Client.ProjectX 3.0.0 has no activity source of its own — so ticks, reconnects and claim
    // hand-offs exist as numbers only because the host counts them here. On Fargate a silently dead
    // subscription looks exactly like a quiet market, and these three are the difference.

    [Fact]
    public async Task EveryStoredPrintCountsATapeTick_TaggedWithTheInstrumentNotTheContract()
    {
        using HostTelemetry telemetry = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true, telemetry: telemetry);

        using MetricCollector<long> ticks = new(
            telemetry, HostTelemetry.Name, HostTelemetry.TapeTicksInstrument);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Utc), TradeLogType.Buy, 5000.25m));
            hub.Raise(Print(new DateTime(2026, 8, 28, 13, 45, 1, DateTimeKind.Utc), TradeLogType.Sell, 5000.50m));

            await WaitUntil(() => recorder.RecordedPrints == 2);
            await WaitUntil(() => ticks.GetMeasurementSnapshot().Count == 2);

            // Counted at the point the print LANDED, not at the point it arrived: a print the fence or the
            // coverage gate drops is not tape this server holds, and counting it would report a rate the
            // store cannot account for.
            ticks.GetMeasurementSnapshot().Sum(m => m.Value).Should().Be(2);
            ticks.LastMeasurement!.Tags[HostTelemetry.SymbolTag].Should().Be("ES");
            ticks.LastMeasurement.Tags.Values.Should().NotContain("CON.F.US.TEST.Z26");

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADroppedPrintIsNotCountedAsATick()
    {
        // The channel is full and the print never reaches the store. A tick counted here would make the
        // metric agree with the hub rather than with the tape, which is the one disagreement that matters:
        // DroppedPrints already says the channel overflowed, and mcp.tape.ticks must stay a statement about
        // what was RECORDED.
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HostTelemetry telemetry = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                channelCapacity: 1,
                persistHold: hold,
                persistStarted: started,
                telemetry: telemetry);

        using MetricCollector<long> ticks = new(
            telemetry, HostTelemetry.Name, HostTelemetry.TapeTicksInstrument);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.Raise(Print(new DateTime(2026, 8, 28, 13, 45, 0, DateTimeKind.Utc), TradeLogType.Buy, 5000.25m));
            await started.Task;

            hub.Raise(Print(new DateTime(2026, 8, 28, 13, 45, 1, DateTimeKind.Utc), TradeLogType.Buy, 5000.50m));
            hub.Raise(Print(new DateTime(2026, 8, 28, 13, 45, 2, DateTimeKind.Utc), TradeLogType.Buy, 5000.75m));

            await WaitUntil(() => recorder.DroppedPrints > 0);

            ticks.GetMeasurementSnapshot().Sum(m => m.Value)
                .Should().BeLessThan(3, "a print the channel refused was never stored");

            hold.TrySetResult();
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AHubDropAndTheReconnectAfterItAreEachCountedOnce()
    {
        // The number that tells a silently dead subscription from a quiet market. Both directions are
        // counted, because a drop with no matching reconnect is exactly the shape worth paging on, and a
        // single "reconnects" number cannot express it.
        using HostTelemetry telemetry = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(McpTransport.Http, recordTape: true, telemetry: telemetry);

        using MetricCollector<long> transitions = new(
            telemetry, HostTelemetry.Name, HostTelemetry.TapeReconnectsInstrument);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Count > 0);

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => Counted(transitions, TapeTransition.Disconnected) == 1);

            hub.SimulateMarketReconnect();
            await WaitUntil(() => Counted(transitions, TapeTransition.Connected) >= 1);

            Counted(transitions, TapeTransition.Disconnected).Should().Be(1);

            // Not tagged by symbol: ONE hub carries every instrument, so attributing a reconnect to each
            // subscribed symbol would multiply one incident by however many the deployment is configured for.
            transitions.GetMeasurementSnapshot()
                .Should().OnlyContain(m => !m.Tags.ContainsKey(HostTelemetry.SymbolTag));

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TakingAClaimCountsAnAcquire_AndBeingRefusedOneCountsARefusal()
    {
        // ADR-0016's hand-off, as a number. A refusal is not a failure — a split deployment is legal, and a
        // rolling redeploy produces one every time — but a refusal that never turns into an acquire is a
        // recorder that has stopped recording, and that is invisible without this.
        string sharedStore = Guid.NewGuid().ToString();

        using HostTelemetry holderTelemetry = new();
        (TradeTapeRecorder holder, FakeMarketHub holderHub, TopstepXDbContext database, ServiceProvider holderServices, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                sharedDatabaseName: sharedStore,
                telemetry: holderTelemetry);

        using MetricCollector<long> holderChanges = new(
            holderTelemetry, HostTelemetry.Name, HostTelemetry.TapeLeaseChangesInstrument);

        await using (holderServices)
        await using (database)
        {
            await holder.StartAsync(CancellationToken.None);
            await WaitUntil(() => holderHub.TradeSubscriptions.Count > 0);

            CollectedMeasurement<long> acquired = holderChanges.GetMeasurementSnapshot()
                .Should().ContainSingle().Subject;
            acquired.Tags[HostTelemetry.SymbolTag].Should().Be("ES");
            acquired.Tags[HostTelemetry.ChangeTag].Should().Be(TapeLeaseChange.Acquired);

            using HostTelemetry secondTelemetry = new();
            (TradeTapeRecorder second, _, TopstepXDbContext secondDatabase, ServiceProvider secondServices, _) =
                Build(
                    McpTransport.Http,
                    recordTape: true,
                    sharedDatabaseName: sharedStore,
                    telemetry: secondTelemetry);

            using MetricCollector<long> secondChanges = new(
                secondTelemetry, HostTelemetry.Name, HostTelemetry.TapeLeaseChangesInstrument);

            await using (secondServices)
            await using (secondDatabase)
            {
                await second.StartAsync(CancellationToken.None);
                await WaitUntil(() => Counted(secondChanges, TapeLeaseChange.Refused) == 1);

                CollectedMeasurement<long> refused = secondChanges.GetMeasurementSnapshot()
                    .Should().ContainSingle().Subject;
                refused.Tags[HostTelemetry.SymbolTag].Should().Be("ES");
                refused.Tags[HostTelemetry.ChangeTag].Should().Be(TapeLeaseChange.Refused);

                await second.StopAsync(CancellationToken.None);
            }

            await holder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_HubSessionConflict_StopsAndDoesNotResubscribe()
    {
        // A hub close that names another session is enough. A probe that would say the session is
        // still valid must not override it, and a reconnect that lands during the backoff must not
        // subscribe again — that login is what knocks the trading platform off.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        CollectingLogger logger = new();
        using HostTelemetry telemetry = new();
        using MetricCollector<long> conflicts = new(
            telemetry, HostTelemetry.Name, HostTelemetry.TapeSessionConflictsInstrument);
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);

        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: lease,
                telemetry: telemetry,
                sessionConflictBackoff: backoff,
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            hub.SimulateSessionConflict("invalid session");

            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.StoppedForSessionConflict
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed
                && conflicts.GetMeasurementSnapshot().Count == 1
                && logger.Warnings.Count > 0);

            tape.For("ES").Explanation.Should().Contain("trading platform");
            tape.For("ES").Explanation.Should().Contain("will not reconnect");
            tape.For("ES").Explanation.Should().Contain("MarketData__StopOnSessionConflict=false");
            logger.Warnings.Should().Contain(message =>
                message.Contains("will not reconnect", StringComparison.Ordinal)
                && message.Contains("trading platform", StringComparison.Ordinal)
                && message.Contains("(hub)", StringComparison.Ordinal)
                && message.Contains("loginKey", StringComparison.Ordinal)
                && !message.Contains("invalid session", StringComparison.Ordinal));
            hub.MarketDisconnects.Should().BeGreaterThanOrEqualTo(1);
            probe.Calls.Should().Be(0);
            sockets.AutoReconnect.Should().BeFalse();

            CollectedMeasurement<long> counted = conflicts.GetMeasurementSnapshot().Should().ContainSingle().Subject;
            counted.Value.Should().Be(1);
            counted.Tags[HostTelemetry.SourceTag].Should().Be(SessionConflictSource.Hub);
            counted.Tags.Should().NotContainKey(HostTelemetry.SymbolTag);

            int subscribes = hub.SubscribeAttempts;
            hub.SimulateMarketReconnect();
            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();
            hub.SubscribeAttempts.Should().Be(subscribes);
            hub.TradeSubscriptions.Should().NotContain(CountingGateway.DefaultContractId);
            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.StoppedForSessionConflict);
            sockets.AutoReconnect.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_HubSessionConflict_LogsTheReasonAndWaitsOutTheBackoff()
    {
        // The stop parks on the recorder's clock for the configured backoff. Finishing early would
        // release the claim while a reconnect was still in flight; ignoring the clock would hang
        // the host for a wall-clock wait this test does not give it.
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromSeconds(30));

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(TimeSpan.FromSeconds(30));
            hub.SimulateSessionConflict("session not found");
            await WaitUntil(() => clock.ArmedDelays(TimeSpan.FromSeconds(30)) > backoffAlreadyArmed);

            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            logger.Warnings.Should().Contain(message => message.Contains("trading platform", StringComparison.Ordinal));

            int fired = clock.Fired;
            clock.Advance(TimeSpan.FromSeconds(29));
            clock.Fired.Should().Be(fired);
            recorder.ExecuteTask.IsCompleted.Should().BeFalse();

            clock.Advance(TimeSpan.FromSeconds(1));
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask);
            recorder.ExecuteTask.IsFaulted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_HubSessionConflict_DisablesVenueAutoReconnect()
    {
        // The client's reconnect policy reads this flag on every attempt. Leaving it true is the
        // login that disconnects the trading platform.
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));
            sockets.AutoReconnect.Should().BeFalse();
            SessionLoginGate.FirstAutomaticRetryDelay(sockets).Should().BeNull();

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            hub.SimulateSessionConflict("invalidsession");
            await WaitUntil(() => clock.ArmedDelays(backoff) > backoffAlreadyArmed);

            sockets.AutoReconnect.Should().BeFalse();
            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);
            sockets.AutoReconnect.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_ApiInvalidSessionAfterDisconnect_StopsAndDoesNotResubscribe()
    {
        // A transport drop carries no sentence. InvalidSession on validate is the other way the
        // venue says this login was taken, and it stops the same way a hub phrase does.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Conflict };
        CollectingLogger logger = new();
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                sessionProbe: probe);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.StoppedForSessionConflict
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed
                && probe.Calls >= 1);

            logger.Warnings.Should().Contain(message =>
                message.Contains("(api)", StringComparison.Ordinal)
                && message.Contains("will not reconnect", StringComparison.Ordinal));

            int subscribes = hub.SubscribeAttempts;
            hub.SimulateMarketReconnect();
            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();
            hub.SubscribeAttempts.Should().Be(subscribes);
            hub.TradeSubscriptions.Should().NotContain(CountingGateway.DefaultContractId);
            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.StoppedForSessionConflict);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_TransportDisconnectWithAValidSession_StillResubscribes()
    {
        // A drop the probe cannot call a conflict is still a transport fault. The recorder itself
        // reconnects, and the client's automatic reconnect is turned back on.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                hub.MarketConnects >= 2
                && hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            probe.Calls.Should().BeGreaterThanOrEqualTo(1);
            sockets.AutoReconnect.Should().BeFalse();
            SessionLoginGate.FirstAutomaticRetryDelay(sockets).Should().BeNull();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
            sockets.AutoReconnect.Should().BeTrue();
        }
    }

    [Fact]
    public async Task AConnectThatThrowsAfterAValidProbe_SubscribesOnTheFollowingBackoff()
    {
        // The throw after a valid probe used to be the last attempt. The next backoff must
        // connect, and the subscriptions must come back. Automatic reconnect stays off.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening
                && recorder.PendingLifecycleCount == 0);

            hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");
            int delaysBefore = clock.DelayCalls;
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                probe.Calls >= 1
                && clock.DelayCalls > delaysBefore
                && hub.MarketConnects == 1);

            hub.TradeSubscriptions.Should().BeEmpty();
            sockets.AutoReconnect.Should().BeFalse();

            hub.ConnectThrows = null;
            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                hub.MarketConnects >= 2
                && hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            probe.Calls.Should().BeGreaterThanOrEqualTo(2);
            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("hub")]
    [InlineData("invalid-session")]
    [InlineData("unauthorized")]
    [InlineData("no-token")]
    public async Task AStandDownEndsTheLoop_AndALongClockAdvanceDoesNotConnectAgain(string path)
    {
        // InvalidSession and HTTP 401 both reach this loop as Conflict. The rows stay separate so
        // a later split that retries one of them is red. None of the four may keep connecting.
        bool noToken = path == "no-token";
        bool hub = path == "hub";
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        ScriptedSessionProbe probe = new()
        {
            Verdict = noToken ? SessionProbeVerdict.Inconclusive : SessionProbeVerdict.Conflict,
        };
        HeldSession? held = noToken ? new HeldSession() : null;
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder,
            FakeMarketHub hubClient,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                sessionProbe: probe,
                webSocketOptions: sockets,
                heldSession: held);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hubClient.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));
            sockets.AutoReconnect.Should().BeFalse();

            // The renewal timer (TTL / 3) can arm after subscribe and before this backoff. The hub
            // path also publishes the stop reason first. Either one used to satisfy "some delay
            // started", and advancing a minute then left the real backoff in the future (gh#923).
            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            if (hub)
            {
                hubClient.SimulateSessionConflict("invalid session");
            }
            else
            {
                hubClient.SimulateMarketDisconnect();
            }

            await WaitUntil(() =>
                clock.ArmedDelays(backoff) > backoffAlreadyArmed
                && (noToken
                    ? tape.For("ES").Reason == TapeUnavailableReason.Stopped
                    : tape.For("ES").Reason == TapeUnavailableReason.StoppedForSessionConflict));

            int connects = hubClient.MarketConnects;
            int subscribes = hubClient.SubscribeAttempts;
            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);

            recorder.ExecuteTask!.IsCompleted.Should().BeTrue();
            recorder.ExecuteTask.IsFaulted.Should().BeFalse();
            hubClient.FollowAutomaticResubscribe(sockets);
            clock.Advance(TimeSpan.FromHours(12));

            hubClient.MarketConnects.Should().Be(connects);
            hubClient.SubscribeAttempts.Should().Be(subscribes);
            hubClient.TradeSubscriptions.Should().NotContain(CountingGateway.DefaultContractId);
            sockets.AutoReconnect.Should().BeFalse();
            recorder.ExecuteTask.IsCompleted.Should().BeTrue();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AConnectAtFridayEveningCentral_StillSubscribes()
    {
        // Friday 20:40 CT is after the 16:00 close. The session calendar does not start or stop
        // the tape, so this instant still subscribes.
        DateTimeOffset fridayEvening = MarketClock
            .FromMarket(new DateOnly(2026, 8, 28), new TimeOnly(20, 40))
            .ToUniversalTime();
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(McpTransport.Http, recordTape: true, leaseTimeToLive: TimeSpan.FromHours(1));

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            clock.SetUtcNow(fridayEvening);

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            MarketClock.ToMarket(clock.GetUtcNow()).DayOfWeek.Should().Be(DayOfWeek.Friday);
            MarketClock.MarketTimeOfDay(clock.GetUtcNow()).Should().Be(new TimeOnly(20, 40));
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheTapeClaimIsRenewed_WhileAFailedConnectWaitsToProbeAgain()
    {
        // The renewal task starts with the retry, so a weekend of backoffs does not expire the
        // claim and invite a second writer.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        TimeSpan timeToLive = TimeSpan.FromSeconds(3);
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: timeToLive,
                sessionProbe: probe);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                LeaseRows(database).Count == 1
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            DateTimeOffset expiry = LeaseRows(database).Single().ExpiresAt;
            clock.Advance(timeToLive / 3);
            await WaitUntil(() => LeaseRows(database).Single().ExpiresAt > expiry);

            hub.MarketConnects.Should().Be(0);
            recorder.HoldsRecorderLease.Should().BeTrue();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheTapeClaimIsStillHeld_PastOneLeaseLifetime_AndASecondRecorderIsRefused()
    {
        // One renewal tick is not the guarantee. The claim has to survive a wait longer
        // than the 90 second term, and a second recorder on that clock must still be refused.
        string sharedStore = Guid.NewGuid().ToString();
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                sessionProbe: probe,
                sharedDatabaseName: sharedStore);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                LeaseRows(database).Count == 1
                && clock.DelayCalls >= 2
                && recorder.ExecuteTask is { IsCompleted: false });

            DateTimeOffset startedAt = clock.GetUtcNow();
            for (int tick = 0; tick < 4; tick++)
            {
                DateTimeOffset expiry = LeaseRows(database).Single().ExpiresAt;
                clock.Advance(TapeLease.DefaultTimeToLive / 3);
                await WaitUntil(() => LeaseRows(database).Single().ExpiresAt > expiry);
            }

            (clock.GetUtcNow() - startedAt).Should().BeGreaterThan(TapeLease.DefaultTimeToLive);
            LeaseRows(database).Single().ExpiresAt.Should().BeAfter(clock.GetUtcNow());
            hub.MarketConnects.Should().Be(0);
            recorder.HoldsRecorderLease.Should().BeTrue();
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            (TradeTapeRecorder second,
                FakeMarketHub secondHub,
                _,
                ServiceProvider secondServices,
                RecordingClock secondClock) =
                Build(
                    McpTransport.Http,
                    recordTape: true,
                    sharedDatabaseName: sharedStore);
            secondClock.SetUtcNow(clock.GetUtcNow());

            await using (secondServices)
            {
                TapeAvailabilityHolder secondTape =
                    secondServices.GetRequiredService<TapeAvailabilityHolder>();
                await second.StartAsync(CancellationToken.None);
                await WaitUntil(() =>
                    secondTape.For("ES").Reason == TapeUnavailableReason.HeldByAnotherRecorder);

                secondHub.TradeSubscriptions.Should().BeEmpty();
                recorder.HoldsRecorderLease.Should().BeTrue();
                await second.StopAsync(CancellationToken.None);
            }

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GetRecorderHealth_ReportsHubReconnects_AndOmitsLastTickAgeWhenThereIsNoPrint()
    {
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(McpTransport.Http, recordTape: true, leaseTimeToLive: TimeSpan.FromHours(1));

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            RecorderHealthReport.Report before = await HealthReport(database, tape, clock);

            before.HubReconnects.Should().Be(0);
            before.Feed.Should().Be(TapeUnavailableReason.NeverStarted);
            JsonElement beforeWire = HealthWire(before);
            beforeWire.GetProperty("hubReconnects").GetInt32().Should().Be(0);
            JsonElement beforeContract = beforeWire.GetProperty("contracts").EnumerateArray().Single();
            beforeContract.TryGetProperty("lastTickUtc", out _).Should().BeFalse();
            beforeContract.TryGetProperty("lastTickAgeSeconds", out _).Should().BeFalse();

            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            RecorderHealthReport.Report connected = await HealthReport(database, tape, clock);
            connected.HubReconnects.Should().Be(0);
            connected.Contracts.Should().ContainSingle().Which.LastTickAgeSeconds.Should().BeNull();

            DateTime stamped = DateTime.SpecifyKind(clock.GetUtcNow().UtcDateTime, DateTimeKind.Utc);
            hub.Raise(Print(stamped, TradeLogType.Buy, price: 5000m));
            await WaitUntil(() => recorder.RecordedPrints == 1);

            RecorderHealthReport.Report printed = await HealthReport(database, tape, clock);
            RecorderHealthReport.ContractStatus row = printed.Contracts.Should().ContainSingle().Subject;
            row.LastTickUtc.Should().Be(new DateTimeOffset(stamped, TimeSpan.Zero));
            row.LastTickAgeSeconds.Should().Be(0);
            HealthWire(printed).GetProperty("contracts").EnumerateArray().Single()
                .GetProperty("lastTickAgeSeconds").GetDouble().Should().Be(0);

            clock.Advance(TimeSpan.FromSeconds(20));
            RecorderHealthReport.Report aged = await HealthReport(database, tape, clock);
            aged.Contracts.Should().ContainSingle().Which.LastTickAgeSeconds.Should().Be(20);

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => tape.Value.Reason == TapeUnavailableReason.Reconnecting);
            (await HealthReport(database, tape, clock)).HubReconnects.Should().Be(0);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ACleanStart_ReportsHubReconnectsZero_AndARecoveryCountsOne()
    {
        // The first connect is not a reconnect. A later connect, after the hub dropped,
        // is one. Zero stays on the wire.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
        };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            RecorderHealthReport.Report started = await HealthReport(database, tape, clock);
            started.HubReconnects.Should().Be(0);
            HealthWire(started).GetProperty("hubReconnects").GetInt32().Should().Be(0);

            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                hub.MarketConnects >= 2
                && hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            RecorderHealthReport.Report recovered = await HealthReport(database, tape, clock);
            recovered.HubReconnects.Should().Be(1);
            HealthWire(recovered).GetProperty("hubReconnects").GetInt32().Should().Be(1);
            sockets.AutoReconnect.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AConnectThatFailsBeforeItSucceeds_CountsOneHubReconnect()
    {
        // A handshake that throws is a failed attempt. The connect that then lands is
        // a reconnect, so the count is one rather than the clean start's zero.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Valid };
        (TradeTapeRecorder recorder,
            FakeMarketHub hub,
            TopstepXDbContext database,
            ServiceProvider services,
            RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe);

        hub.ConnectThrows = new InvalidOperationException("the market hub refused the handshake");

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.Reconnecting
                && clock.DelayCalls >= 2);

            (await HealthReport(database, tape, clock)).HubReconnects.Should().Be(0);

            hub.ConnectThrows = null;
            clock.Advance(SessionReprobe.MinimumInterval);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            (await HealthReport(database, tape, clock)).HubReconnects.Should().Be(1);
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_InconclusiveSessionProbe_DoesNotReconnectOrLogIn()
    {
        // Expiry, an unknown code, a timeout, or a probe that could not land is not another session.
        // It is also not a reason to connect: connecting would read the token, and an aged token logs in.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromMinutes(1),
                sessionProbe: probe);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int connects = hub.MarketConnects;
            hub.SimulateMarketDisconnect();
            await WaitUntil(() => probe.Calls >= 1 || hub.MarketConnects > connects);

            hub.MarketConnects.Should().Be(connects);
            probe.Calls.Should().Be(1);
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();
            tape.For("ES").Reason.Should().NotBe(TapeUnavailableReason.StoppedForSessionConflict);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_StopOnSessionConflictBeforeConnect_GatesTheFirstSignalRRetry()
    {
        // The client's first NextRetryDelay is scheduled before Reconnecting fires. The flag has to
        // be off before Connect, or that retry still runs.
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new()
        {
            AutoReconnect = true,
            InitialReconnectDelaySeconds = 1,
            MaxReconnectDelaySeconds = 5,
        };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            sockets.AutoReconnect.Should().BeFalse();
            SessionLoginGate.FirstAutomaticRetryDelay(sockets).Should().BeNull();

            await recorder.StopAsync(CancellationToken.None);
            sockets.AutoReconnect.Should().BeTrue();
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_ProbeInFlight_HoldsAutoReconnectOff()
    {
        // Startup already turned the flag off. Turning it back on and then dropping the hub must
        // turn it off again for the whole probe, or the test is not looking at the probe path.
        ScriptedSessionProbe probe = new()
        {
            Gate = new TaskCompletionSource<SessionProbeVerdict>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));
            sockets.AutoReconnect = true;

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => probe.Calls >= 1);

            sockets.AutoReconnect.Should().BeFalse();
            hub.FollowAutomaticResubscribe(sockets);
            hub.AutoResubscribes.Should().Be(0);
            hub.MarketConnects.Should().Be(1);

            probe.Gate!.SetResult(SessionProbeVerdict.Inconclusive);
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_SecondDisconnectWhileAProbeIsInFlight_DoesNotStartAnotherProbe()
    {
        ScriptedSessionProbe probe = new()
        {
            Gate = new TaskCompletionSource<SessionProbeVerdict>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromMinutes(1),
                sessionProbe: probe);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => probe.Calls >= 1);
            hub.RaiseAnotherDisconnect();

            recorder.PendingLifecycleCount.Should().Be(1);
            probe.Calls.Should().Be(1);

            probe.Gate!.SetResult(SessionProbeVerdict.Valid);
            await WaitUntil(() => hub.MarketConnects >= 2 && recorder.PendingLifecycleCount == 0);
            probe.Calls.Should().Be(1);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_HubConflictDuringAValidProbe_StopWinsAndDoesNotReconnect()
    {
        ScriptedSessionProbe probe = new()
        {
            Verdict = SessionProbeVerdict.Valid,
            Gate = new TaskCompletionSource<SessionProbeVerdict>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromMinutes(1),
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            hub.SimulateMarketDisconnect();
            await WaitUntil(() => probe.Calls >= 1);
            int delaysBeforeStop = clock.DelayCalls;
            hub.SimulateSessionConflict("invalid session");
            probe.Gate!.SetResult(SessionProbeVerdict.Valid);

            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.StoppedForSessionConflict
                && clock.DelayCalls > delaysBeforeStop);

            hub.MarketConnects.Should().Be(1);
            sockets.AutoReconnect.Should().BeFalse();
            probe.Calls.Should().Be(1);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_HubConflictWhileReconnecting_DoesNotTearDownTheReconnect()
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.FromMinutes(1));

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int delaysBeforeStop = clock.DelayCalls;
            hub.SimulateReconnecting("invalid session");
            await WaitUntil(() => clock.DelayCalls > delaysBeforeStop);

            hub.MarketDisconnects.Should().Be(0);
            hub.MarketHubState.Should().Be(MarqSpec.Client.ProjectX.WebSocket.ConnectionState.Reconnecting);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_NoFreshHeldToken_StopsWithoutLogin()
    {
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        HeldSession held = new();
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                sessionProbe: probe,
                heldSession: held);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Explanation != null
                && tape.For("ES").Explanation!.Contains("loginKey", StringComparison.Ordinal)
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed);

            hub.MarketConnects.Should().Be(1);
            tape.For("ES").Reason.Should().Be(TapeUnavailableReason.Stopped);
            tape.For("ES").Explanation.Should().Contain("will not call loginKey");

            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);
            recorder.ExecuteTask!.IsFaulted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_NoFreshHeldToken_StopsWithoutClosingLogin()
    {
        // Standing down is not a conflict. The one-way latch must stay clear, or every REST tool
        // fails until the process restarts. A gated read with no fresh token then calls loginKey.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        HeldSession held = new();
        SessionLoginGate gate = new();
        LoginDouble inner = new();
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                sessionProbe: probe,
                webSocketOptions: sockets,
                heldSession: held,
                loginGate: gate);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                tape.For("ES").Explanation != null
                && tape.For("ES").Explanation!.Contains("REST tools", StringComparison.Ordinal)
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed);

            gate.StopLatched.Should().BeFalse();
            gate.LoginPermitted.Should().BeTrue();
            hub.MarketConnects.Should().Be(1);
            sockets.AutoReconnect.Should().BeFalse();

            using HostTelemetry loginTelemetry = new();
            GatedAuthenticationService gated = new(inner, held, gate, clock, loginTelemetry);
            string token = await gated.GetAccessTokenAsync(CancellationToken.None);
            token.Should().Be("from-login");
            inner.GetCalls.Should().Be(1);

            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);
            sockets.AutoReconnect.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("armed")]
    [InlineData("suspecting")]
    public async Task TradeTapeRecorder_RestoreGuard_OneFlagDoesNotPassTheGuard(string which)
    {
        // SubscribeOne has the same three checks. This counter is incremented after Restore's own
        // check, so removing one disjunct here goes red even while SubscribeOne still refuses.
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && recorder.PendingLifecycleCount == 0);

            ArmOneGuard(recorder, which);
            int past = recorder.RestoresPastTheGuard;
            await recorder.InvokeRestoreForTests(CancellationToken.None);

            recorder.RestoresPastTheGuard.Should().Be(past);
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("armed")]
    [InlineData("suspecting")]
    public async Task TradeTapeRecorder_SubscribeGuard_OneFlagDoesNotSubscribe(string which)
    {
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && recorder.PendingLifecycleCount == 0);

            ArmOneGuard(recorder, which);
            int subscribes = hub.SubscribeAttempts;
            bool subscribed = await recorder.InvokeSubscribeOneForTests(CancellationToken.None);

            subscribed.Should().BeFalse();
            hub.SubscribeAttempts.Should().Be(subscribes);
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_ConnectedWhileStopLatchedAndIdle_DoesNotRestoreAndDisconnects()
    {
        // The lifecycle loop is idle: a later guard inside Restore must not be what keeps
        // SubscribeAttempts still. The handler has to return before enqueueing restore, and the
        // Connected transition has to drop the hub the stop is no longer using.
        SessionLoginGate gate = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false,
                loginGate: gate);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && recorder.PendingLifecycleCount == 0);

            int restores = recorder.RestoreEntries;
            int subscribes = hub.SubscribeAttempts;
            gate.LatchStop();
            hub.SimulateMarketDisconnect();
            hub.SimulateMarketReconnect();
            await WaitUntil(() => hub.MarketDisconnects >= 1 && recorder.PendingLifecycleCount == 0);

            recorder.RestoreEntries.Should().Be(restores);
            hub.SubscribeAttempts.Should().Be(subscribes);
            hub.MarketDisconnects.Should().Be(1);
            hub.MarketHubState.Should().Be(MarqSpec.Client.ProjectX.WebSocket.ConnectionState.Disconnected);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_ConnectedWhileSuspectingAndIdle_DoesNotRestore()
    {
        // No probe is in flight. Removing the Suspecting check on Connected enqueues restore.
        SessionLoginGate gate = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false,
                loginGate: gate);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() =>
                hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && recorder.PendingLifecycleCount == 0);

            gate.BeginSuspecting();
            hub.SimulateMarketDisconnect();
            await WaitUntil(() => recorder.PendingLifecycleCount == 0);
            int restores = recorder.RestoreEntries;
            int subscribes = hub.SubscribeAttempts;
            hub.SimulateMarketReconnect();
            await WaitUntil(() => recorder.PendingLifecycleCount == 0);

            recorder.RestoreEntries.Should().Be(restores);
            hub.SubscribeAttempts.Should().Be(subscribes);
            recorder.PendingLifecycleCount.Should().Be(0);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_SuspectingBetweenProbes_DropsPrintsAndDoesNotRestore()
    {
        // BeginSuspecting is the only thing closed here: the probe has ended, so ProbeInFlight is
        // false. OnTrade, restore, and a Connected that arrives before the next probe must all notice.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        SessionLoginGate gate = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.Zero,
                sessionProbe: probe,
                loginGate: gate);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            long recorded = recorder.RecordedPrints;
            int delaysBefore = clock.DelayCalls;
            hub.SimulateMarketDisconnect();
            await WaitUntil(() =>
                probe.Calls >= 1 && !gate.ProbeInFlight && clock.DelayCalls > delaysBefore);
            gate.Suspecting.Should().BeTrue();
            recorder.PendingLifecycleCount.Should().Be(0);

            hub.RaiseUnfiltered(Print(Utc(13, 45, 0), TradeLogType.Buy, price: 5000m));
            DateTimeOffset until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(200);
            while (DateTimeOffset.UtcNow < until && recorder.RecordedPrints == recorded)
            {
                await Task.Delay(10);
            }

            recorder.RecordedPrints.Should().Be(recorded);

            int restores = recorder.RestoreEntries;
            int pending = recorder.PendingLifecycleCount;
            hub.SimulateMarketReconnect();
            until = DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(200);
            while (DateTimeOffset.UtcNow < until
                && recorder.RestoreEntries == restores
                && recorder.PendingLifecycleCount == pending)
            {
                await Task.Delay(10);
            }

            recorder.RestoreEntries.Should().Be(restores);
            recorder.PendingLifecycleCount.Should().Be(pending);
            probe.Calls.Should().Be(1);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_ZeroStopBackoff_ReprobesNoSoonerThanOneSecond()
    {
        // SessionConflictBackoff is the stop delay. Zero must not turn the inconclusive path into
        // a tight validate loop. The re-probe interval starts at one second and then doubles.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Inconclusive };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                sessionConflictBackoff: TimeSpan.Zero,
                sessionProbe: probe);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int delaysBefore = clock.DelayCalls;
            hub.SimulateMarketDisconnect();
            await WaitUntil(() => probe.Calls >= 1 && clock.DelayCalls > delaysBefore);
            probe.Calls.Should().Be(1);

            int delaysBeforeSecond = clock.DelayCalls;
            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitUntil(() => probe.Calls >= 2 && clock.DelayCalls > delaysBeforeSecond);

            int fired = clock.Fired;
            clock.Advance(TimeSpan.FromSeconds(1));
            clock.Fired.Should().Be(fired);
            probe.Calls.Should().Be(2);

            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitUntil(() => probe.Calls >= 3);

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_NoSharedLoginGate_LogsThePrivateFallback()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: TimeSpan.FromHours(1));

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            logger.Warnings.Should().Contain(message =>
                message.Contains("private session-login gate", StringComparison.Ordinal));

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_SharedLoginGate_DoesNotLogThePrivateFallback()
    {
        CollectingLogger logger = new();
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: TimeSpan.FromHours(1),
                loginGate: new SessionLoginGate());

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            logger.Warnings.Should().NotContain(message =>
                message.Contains("private session-login gate", StringComparison.Ordinal));

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_LatchedFromOutside_StopsAsAnApiConflict()
    {
        // The renewer latches without going through this recorder's probe. The recorder has to
        // notice and disconnect, once, with source api.
        CollectingLogger logger = new();
        SessionLoginGate gate = new();
        TimeSpan lease = TimeSpan.FromHours(1);
        TimeSpan backoff = TimeSpan.FromMinutes(1);
        backoff.Should().NotBe(lease / 3);
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, RecordingClock clock) =
            Build(
                McpTransport.Http,
                recordTape: true,
                logger: logger,
                leaseTimeToLive: lease,
                sessionConflictBackoff: backoff,
                loginGate: gate);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int backoffAlreadyArmed = clock.ArmedDelays(backoff);
            gate.LatchStop();
            await WaitUntil(() =>
                tape.For("ES").Reason == TapeUnavailableReason.StoppedForSessionConflict
                && clock.ArmedDelays(backoff) > backoffAlreadyArmed);

            logger.Warnings.Should().Contain(message => message.Contains("(api)", StringComparison.Ordinal));
            hub.MarketDisconnects.Should().BeGreaterThanOrEqualTo(1);
            gate.LoginPermitted.Should().BeFalse();

            clock.Advance(backoff);
            await BackgroundServiceTestSupport.AwaitCompletionAsync(recorder.ExecuteTask!);
            await recorder.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_OperatorAutoReconnectFalse_IsRestoredNotForcedTrue()
    {
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = false };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));
            sockets.AutoReconnect.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
            sockets.AutoReconnect.Should().BeFalse();
        }
    }

    [Fact]
    public async Task TradeTapeRecorder_StopOnSessionConflictDisabled_KeepsRecordingAfterAHubConflict()
    {
        // The switch is the operator's choice to keep the session and let the platform be the one
        // that drops. A hub phrase must not stop the recorder when that choice is off.
        ScriptedSessionProbe probe = new() { Verdict = SessionProbeVerdict.Conflict };
        MarqSpec.Client.ProjectX.Configuration.WebSocketOptions sockets = new() { AutoReconnect = true };
        (TradeTapeRecorder recorder, FakeMarketHub hub, TopstepXDbContext database, ServiceProvider services, _) =
            Build(
                McpTransport.Http,
                recordTape: true,
                leaseTimeToLive: TimeSpan.FromHours(1),
                stopOnSessionConflict: false,
                sessionProbe: probe,
                webSocketOptions: sockets);

        await using (services)
        await using (database)
        {
            TapeAvailabilityHolder tape = services.GetRequiredService<TapeAvailabilityHolder>();
            await recorder.StartAsync(CancellationToken.None);
            await WaitUntil(() => hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId));

            int subscribesBefore = hub.SubscribeAttempts;
            hub.SimulateSessionConflict("invalid session");
            hub.SimulateMarketReconnect();
            await WaitUntil(() =>
                hub.SubscribeAttempts > subscribesBefore
                && hub.TradeSubscriptions.Contains(CountingGateway.DefaultContractId)
                && tape.For("ES").IsListening);

            probe.Calls.Should().Be(0);
            sockets.AutoReconnect.Should().BeTrue();
            tape.For("ES").Reason.Should().NotBe(TapeUnavailableReason.StoppedForSessionConflict);
            recorder.ExecuteTask!.IsCompleted.Should().BeFalse();

            await recorder.StopAsync(CancellationToken.None);
        }
    }

    private static readonly JsonSerializerOptions _healthWire = McpJsonUtilities.DefaultOptions;

    private static Task<RecorderHealthReport.Report> HealthReport(
        TopstepXDbContext database,
        TapeAvailabilityHolder tape,
        TimeProvider clock)
    {
        IOptions<MarketDataOptions> options = Options.Create(new MarketDataOptions { Instruments = "ES" });
        RecorderHealthService service = new(
            new EfRecorderHealthStore(database),
            tape,
            new InstrumentRegistry(options),
            BarSessionCalendar.Parse("16:00", []),
            clock,
            _telemetry,
            new RecorderHealthMemo(),
            new BarBackfillStatus());
        return service.ReadAsync(CancellationToken.None);
    }

    private static JsonElement HealthWire(RecorderHealthReport.Report report) =>
        JsonDocument.Parse(JsonSerializer.Serialize(report, _healthWire)).RootElement;

    private static void ArmOneGuard(TradeTapeRecorder recorder, string which)
    {
        switch (which)
        {
            case "stop":
                recorder.LoginGateForTests.LatchStop();
                break;
            case "armed":
                recorder.MarkConflictArmedForTests();
                break;
            case "suspecting":
                recorder.LoginGateForTests.BeginSuspecting();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(which), which, "Unknown guard.");
        }
    }

    /// <summary>How many measurements carry a given <c>change</c> or <c>transition</c> value.</summary>
    private static long Counted(MetricCollector<long> collector, string value) =>
        collector.GetMeasurementSnapshot()
            .Where(m => m.Tags.Values.Contains(value))
            .Sum(m => m.Value);

    private static (
        TradeTapeRecorder Recorder,
        FakeMarketHub Hub,
        TopstepXDbContext Database,
        ServiceProvider Services,
        RecordingClock Clock)
        Build(
            McpTransport transport,
            bool recordTape,
            int channelCapacity = 16,
            TaskCompletionSource? persistHold = null,
            TaskCompletionSource? persistStarted = null,
            string instruments = "ES",
            IMarketDataGateway? gateway = null,
            ILogger<TradeTapeRecorder>? logger = null,
            bool registerHub = true,
            SaveChangesInterceptor? extraInterceptor = null,
            string? sharedDatabaseName = null,
            TimeSpan? leaseTimeToLive = null,
            HostTelemetry? telemetry = null,
            bool stopOnSessionConflict = true,
            TimeSpan? sessionConflictBackoff = null,
            ISessionConflictProbe? sessionProbe = null,
            MarqSpec.Client.ProjectX.Configuration.WebSocketOptions? webSocketOptions = null,
            HeldSession? heldSession = null,
            SessionLoginGate? loginGate = null,
            StoreAvailabilityHolder? store = null)
    {
        FakeMarketHub hub = new();
        RecordingClock clock = new(_receipt);
        string databaseName = sharedDatabaseName ?? Guid.NewGuid().ToString();
        DbContextOptionsBuilder<TopstepXDbContext> builder = new DbContextOptionsBuilder<TopstepXDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        if (persistHold is not null)
        {
            builder.AddInterceptors(new HoldingInterceptor(persistHold, persistStarted));
        }

        if (extraInterceptor is not null)
        {
            builder.AddInterceptors(extraInterceptor);
        }

        DbContextOptions<TopstepXDbContext> options = builder.Options;

        MarketDataOptions market = new()
        {
            Instruments = instruments,
            RecordTape = recordTape,
            StopOnSessionConflict = stopOnSessionConflict,
            SessionConflictBackoff = sessionConflictBackoff ?? MarketDataOptions.DefaultSessionConflictBackoff,
        };
        McpOptions mcp = new()
        {
            Transport = transport,
            HttpBearerToken = transport == McpTransport.Http ? "a-token" : string.Empty,
        };

        TapeAvailabilityHolder tape = new();
        ServiceCollection services = new();
        services.AddSingleton<IOptions<MarketDataOptions>>(Options.Create(market));
        services.AddSingleton<IOptions<McpOptions>>(Options.Create(mcp));
        services.AddSingleton(new InstrumentRegistry(Options.Create(market)));
        services.AddSingleton<TimeProvider>(clock);
        if (registerHub)
        {
            services.AddSingleton(hub);
            services.AddSingleton<MarqSpec.Client.ProjectX.WebSocket.IProjectXWebSocketClient>(hub);
        }

        if (sessionProbe is not null)
        {
            services.AddSingleton(sessionProbe);
        }

        if (webSocketOptions is not null)
        {
            services.AddSingleton<IOptions<MarqSpec.Client.ProjectX.Configuration.WebSocketOptions>>(
                Options.Create(webSocketOptions));
        }

        if (heldSession is not null)
        {
            services.AddSingleton(heldSession);
        }

        if (loginGate is not null)
        {
            services.AddSingleton(loginGate);
        }

        services.AddSingleton(tape);
        services.AddScoped<IMarketDataGateway>(_ => gateway ?? new CountingGateway([]));
        services.AddScoped(_ => new TopstepXDbContext(options));

        ServiceProvider provider = services.BuildServiceProvider();
        TopstepXDbContext database = new(options);

        TradeTapeRecorder recorder = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(market),
            Options.Create(mcp),
            provider.GetRequiredService<InstrumentRegistry>(),
            clock,
            logger ?? NullLogger<TradeTapeRecorder>.Instance,
            tape,
            telemetry ?? _telemetry,
            channelCapacity,
            leaseTimeToLive ?? TapeLease.DefaultTimeToLive,
            store ?? new StoreAvailabilityHolder());

        return (recorder, hub, database, provider, clock);
    }

    /// <summary>
    /// The suite clock. <see cref="DelayCalls"/> counts every timer, including the lease renewal.
    /// A stand-down test uses <see cref="ArmedDelays"/> for the backoff itself: the hub path
    /// publishes the stop reason before that timer exists, and the renewal (a third of the claim
    /// TTL) can be the delay that appears in between. Advancing on the renewal leaves the backoff
    /// scheduled after the clock has already moved (gh#923).
    /// </summary>
    private sealed class RecordingClock : FakeTimeProvider
    {
        private readonly Dictionary<long, int> _armedByDue = [];
        private int _delays;
        private int _fired;

        public RecordingClock(DateTimeOffset startDateTime)
            : base(startDateTime)
        {
        }

        public int DelayCalls => Volatile.Read(ref _delays);

        public int Fired => Volatile.Read(ref _fired);

        /// <summary>How many timers have been armed with this due time.</summary>
        /// <param name="dueTime">The delay passed to <see cref="TimeProvider.CreateTimer"/>.</param>
        /// <returns>The number armed so far. Zero when none have been.</returns>
        /// <remarks>
        /// Matching is the due time only. A lease whose third equals that due time arms the renewal
        /// on the same key, and <see cref="ITimer.Change"/> re-arms a timer without calling
        /// <see cref="CreateTimer"/>, so neither is counted here.
        /// </remarks>
        public int ArmedDelays(TimeSpan dueTime)
        {
            lock (_armedByDue)
            {
                return _armedByDue.TryGetValue(dueTime.Ticks, out int count) ? count : 0;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            TimerCallback counted = timerState =>
            {
                Interlocked.Increment(ref _fired);
                callback(timerState);
            };
            ITimer timer = base.CreateTimer(counted, state, dueTime, period);
            lock (_armedByDue)
            {
                _armedByDue.TryGetValue(dueTime.Ticks, out int count);
                _armedByDue[dueTime.Ticks] = count + 1;
            }

            Interlocked.Increment(ref _delays);
            return timer;
        }
    }

    private sealed class LoginDouble : IAuthenticationService
    {
        public int GetCalls { get; private set; }

        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
        {
            GetCalls++;
            return Task.FromResult("from-login");
        }

        public Task RefreshTokenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> ValidateSessionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>A session probe whose answer a test chooses.</summary>
    private sealed class ScriptedSessionProbe : ISessionConflictProbe
    {
        public SessionProbeVerdict Verdict { get; set; } = SessionProbeVerdict.Valid;

        public TaskCompletionSource<SessionProbeVerdict>? Gate { get; set; }

        public int Calls { get; private set; }

        public async Task<SessionProbeVerdict> ProbeAsync(CancellationToken cancellationToken)
        {
            Calls++;
            if (Gate is not null)
            {
                return await Gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return Verdict;
        }
    }

    /// <summary>
    /// Captures <see cref="LogLevel.Error"/> so a swallowed re-subscribe failure is visible, and
    /// <see cref="LogLevel.Warning"/> so a suppressed print is a signal a test can wait on.
    /// </summary>
    /// <remarks>
    /// <b>Each read is a snapshot taken under the lock</b> (gh#1070). The recorder logs from its own loop while a
    /// test polls these lists from <c>WaitUntil</c>, so a live <see cref="List{T}"/> handed to the test threw
    /// "Collection was modified" whenever a line landed mid-enumeration.
    /// </remarks>
    private sealed class CollectingLogger : ILogger<TradeTapeRecorder>
    {
        private readonly Lock _gate = new();
        private readonly List<(Exception? Exception, string Message)> _errors = [];
        private readonly List<string> _warnings = [];

        public List<(Exception? Exception, string Message)> Errors
        {
            get
            {
                lock (_gate)
                {
                    return [.. _errors];
                }
            }
        }

        public List<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return [.. _warnings];
                }
            }
        }

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error && logLevel != LogLevel.Warning)
            {
                return;
            }

            string message = formatter(state, exception);
            lock (_gate)
            {
                if (logLevel == LogLevel.Error)
                {
                    _errors.Add((exception, message));
                }
                else
                {
                    _warnings.Add(message);
                }
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    /// <summary>
    /// Bound for <see cref="WaitUntil"/>'s poll on a multi-source predicate that has no single
    /// completion to await.
    /// </summary>
    /// <remarks>
    /// 15s is not a tuned number — it is a large multiple of every delay this repro could produce
    /// deliberately (see PR body for gh#407), kept finite only so a genuine hang still fails inside
    /// a single CI job rather than timing the whole run out. It is a different quantity from
    /// <see cref="BackgroundServiceTestSupport.DefaultCompletionBudget"/>, which races a real
    /// completion signal rather than polling; the two happen to share a value today, not a meaning,
    /// and either may need to change without the other.
    /// </remarks>
    private static readonly TimeSpan _multiSourcePollBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Polls an arbitrary predicate built from hub/tape/database state that some background
    /// continuation of the recorder under test is expected to make true.
    /// </summary>
    /// <remarks>
    /// This budget used to be a real 2 seconds (gh#407). That was long enough for the recorder's
    /// own work — nothing in <c>TradeTapeRecorder</c> waits on real wall-clock time to react to a
    /// reconnect; both its channels post continuations off the calling thread by design
    /// (<c>AllowSynchronousContinuations = false</c>), which is correct for the product but means
    /// resuming them costs a ThreadPool hop. Under xUnit's full-suite parallel load that hop
    /// queues behind everything every other concurrently-running test collection is doing, and
    /// that queueing delay is not bounded by anything this test, or the recorder, controls — it
    /// flaked on three unrelated branches that never touched this file.
    /// <para>
    /// A completion-shaped condition (<c>ExecuteTask?.IsCompleted</c>) has a real signal and does
    /// not belong here — those call sites now use
    /// <see cref="BackgroundServiceTestSupport.AwaitCompletionAsync"/>, which awaits the real
    /// completion instead of polling but keeps a bound so a hang still fails with a message
    /// instead of taking the whole test host down (that is what an earlier, unbounded version of
    /// this same fix did — see PR body). What is left in this poll are the multi-source
    /// predicates — the two at
    /// gh#407's own repro (<c>SubscribeAttempts</c>, a logged error, and <c>IsListening</c>,
    /// mutated independently by the hub double, the logger double and the recorder's lifecycle
    /// channel) and others like it. For those there is no single completion to await: the only
    /// point where all of that state is known to have settled is inside the recorder's private
    /// <c>_lifecycle</c> channel, which exposes no test-observable event without a product change
    /// this card puts out of scope. A budget is what is left for that shape, not a universal
    /// property of every <c>WaitUntil</c> call in this file.
    /// </para>
    /// <para>
    /// It is the mutation, not the poll interval, that gh#387's slower relational provider will
    /// change, so widening this budget stays correct once that lands: gh#387 makes the recorder's
    /// own store round-trips slower, it does not make unrelated test collections contend harder
    /// for the ThreadPool.
    /// </para>
    /// </remarks>
    private static async Task WaitUntil(
        Func<bool> condition,
        string? because = null,
        [CallerArgumentExpression(nameof(condition))] string? conditionExpression = null)
    {
        using CancellationTokenSource timeout = new(_multiSourcePollBudget);
        try
        {
            while (!condition())
            {
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException exception) when (exception.CancellationToken == timeout.Token)
        {
            throw new InvalidOperationException(
                because is null
                    ? $"Timed out waiting for: {conditionExpression}"
                    : $"Timed out waiting: {because} ({conditionExpression})");
        }
    }

    /// <summary>Resolves a distinct front contract per symbol so two instruments are two subscriptions.</summary>
    private sealed class PerInstrumentGateway : IMarketDataGateway
    {
        public string VenueId => "test";

        public Task<IReadOnlyList<VenueContract>> ResolveContractsAsync(
            InstrumentId instrument,
            CancellationToken cancellationToken)
        {
            string contract = instrument.Symbol switch
            {
                "ES" => "CON.F.US.EP.Z26",
                "NQ" => "CON.F.US.ENQ.Z26",
                _ => "CON.F.US.TEST.Z26",
            };

            return Task.FromResult<IReadOnlyList<VenueContract>>(
                [new VenueContract(contract, instrument, true, 0.25m, 12.50m)]);
        }

        /// <summary>Lists nothing by id — this fill is about subscriptions, not historical contracts.</summary>
        public Task<VenueContract?> FindContractAsync(
            InstrumentId instrument,
            ContractExpiry expiry,
            CancellationToken cancellationToken) =>
            Task.FromResult<VenueContract?>(null);

        public Task<IReadOnlyList<Bar>> GetBarsAsync(
            string contractId,
            BarRange window,
            TimeSpan barSize,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Bar>>([]);

        public Task<IReadOnlyList<VenueAccount>> GetAccountsAsync(
            bool onlyActive,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VenueAccount>>([]);

        public Task<IReadOnlyList<VenuePosition>> GetOpenPositionsAsync(
            int accountId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VenuePosition>>([]);

        public Task<IReadOnlyList<VenueOrder>> GetOrdersAsync(
            int accountId,
            BarRange? window,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VenueOrder>>([]);

        public Task<IReadOnlyList<VenueTrade>> GetTradesAsync(
            int accountId,
            BarRange window,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VenueTrade>>([]);
    }

    /// <summary>Refuses every tape-claim renewal, so a holder's term runs out under it.</summary>
    private sealed class RefusingLeaseRenewalInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            // Only the renewal: an acquire adds the row and a release deletes it.
            bool renewing = eventData.Context?.ChangeTracker.Entries<TapeLeaseRecord>()
                .Any(entry => entry.State == EntityState.Modified) == true;
            if (renewing)
            {
                throw new InvalidOperationException("the store refused the claim renewal");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Holds a tape-claim renewal inside the store, so the recorder sits past its own term with
    /// nothing yet told to it — a paused holder, from the outside.
    /// </summary>
    private sealed class HoldingLeaseRenewalInterceptor(
        TaskCompletionSource hold,
        TaskCompletionSource started) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            // Only the renewal: an acquire adds the row and a release deletes it.
            bool renewing = eventData.Context?.ChangeTracker.Entries<TapeLeaseRecord>()
                .Any(entry => entry.State == EntityState.Modified) == true;
            if (renewing)
            {
                started.TrySetResult();
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Holds persist so the bounded channel can fill in a test.</summary>
    private sealed class HoldingInterceptor(TaskCompletionSource hold, TaskCompletionSource? started)
        : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool holdingTrades = eventData.Context?.ChangeTracker.Entries<TradeRecord>()
                .Any(entry => entry.State == EntityState.Added) == true;
            if (!holdingTrades)
            {
                return await base.SavingChangesAsync(eventData, result, cancellationToken)
                    .ConfigureAwait(false);
            }

            started?.TrySetResult();
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.SavingChangesAsync(eventData, result, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Refuses the first SaveChanges that retires a still-open TapeCoverage row.</summary>
    private sealed class FailingFirstRetireCoverageInterceptor : SaveChangesInterceptor
    {
        private int _refusals;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool retiringStillOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Deleted
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (retiringStillOpen && Interlocked.Increment(ref _refusals) == 1)
            {
                throw new InvalidOperationException("the store refused the coverage retire");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Refuses a SaveChanges that retires a still-open TapeCoverage row.</summary>
    private sealed class FailingRetireCoverageInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool retiringStillOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Deleted
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (retiringStillOpen)
            {
                throw new InvalidOperationException("the store refused the coverage retire");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Refuses a SaveChanges that writes a still-open TapeCoverage row.</summary>
    private sealed class FailingOpenCoverageInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool writingOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (writingOpen)
            {
                throw new InvalidOperationException("the store refused the coverage open");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Holds the first still-open TapeCoverage write so a print can queue, then refuses it.
    /// </summary>
    private sealed class FailingFirstHeldOpenCoverageInterceptor(
        TaskCompletionSource hold,
        TaskCompletionSource? started) : SaveChangesInterceptor
    {
        private int _refusals;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool writingOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (writingOpen && Interlocked.Increment(ref _refusals) == 1)
            {
                started?.TrySetResult();
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                throw new InvalidOperationException("the store refused the coverage open");
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Holds the first still-open TapeCoverage write so a hub drop can run mid-persist, then lets
    /// it land.
    /// </summary>
    private sealed class HeldFirstOpenCoverageInterceptor(
        TaskCompletionSource hold,
        TaskCompletionSource? started) : SaveChangesInterceptor
    {
        private int _holds;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool writingOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (writingOpen && Interlocked.Increment(ref _holds) == 1)
            {
                started?.TrySetResult();
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Refuses the first SaveChanges that writes a still-open TapeCoverage row.</summary>
    private sealed class FailingFirstOpenCoverageInterceptor : SaveChangesInterceptor
    {
        private int _refusals;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool writingOpen = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.RangeEnd == TapeCoverageRecord.StillListeningEnd) == true;
            if (writingOpen && Interlocked.Increment(ref _refusals) == 1)
            {
                throw new InvalidOperationException("the store refused the coverage open");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>Refuses a SaveChanges that writes a closed TapeCoverage row.</summary>
    private sealed class FailingClosedCoverageInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            bool writingClosed = eventData.Context?.ChangeTracker.Entries<TapeCoverageRecord>()
                .Any(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.RangeEnd != TapeCoverageRecord.StillListeningEnd) == true;
            if (writingClosed)
            {
                throw new InvalidOperationException("the store refused the coverage close");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Makes the first feed write's concurrency token stale, the way a takeover that
    /// committed a new generation does. The in-memory store then refuses the save.
    /// </summary>
    private sealed class FeedWriteTakeoverInterceptor : SaveChangesInterceptor
    {
        private int _races;

        public int Races => Volatile.Read(ref _races);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry<TapeLeaseRecord>? entry =
                eventData.Context?.ChangeTracker.Entries<TapeLeaseRecord>()
                    .FirstOrDefault(candidate =>
                        candidate.State == EntityState.Modified
                        && (candidate.Property(row => row.HubConnected).IsModified
                            || candidate.Property(row => row.Listening).IsModified));
            if (entry is not null && Interlocked.Increment(ref _races) == 1)
            {
                entry.Property(row => row.Generation).OriginalValue = -1L;
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
