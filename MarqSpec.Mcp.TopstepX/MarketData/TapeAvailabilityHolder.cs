using System.Collections.Concurrent;
using MarqSpec.Mcp.TopstepX.Domain;

namespace MarqSpec.Mcp.TopstepX.MarketData;

/// <summary>
/// Carries the live tape-subscription state from the recorder to the tools.
/// </summary>
/// <remarks>
/// <para>
/// <b>Mutable, and read at the point of use.</b> A tape's health genuinely changes mid-session —
/// reconnects, a restore that did not finish, a recorder that stopped — and a consumer asking
/// whether they can trust a profile needs the answer <i>now</i>, not the answer from startup.
/// </para>
/// <para>
/// Health is about <b>this instrument's</b> tape, not "any subscribe succeeded". A process-wide
/// <see cref="TapeAvailability.Listening"/> after ES restored would let <c>get_footprint("NQ")</c>
/// return stored cells while NQ never subscribed.
/// </para>
/// <para>
/// This is the opposite of <see cref="StoreAvailabilityHolder"/>. That holder is set once at
/// startup and deliberately never re-probed: a database that appears later is a restart, not a
/// state change, and re-probing per call would make the same tool succeed and fail unpredictably
/// while an operator was trying to work out what was wrong. That once-at-startup
/// rule does not apply to the tape, and this holder's liveness does not apply to the store.
/// </para>
/// <para>
/// Defaults to <see cref="TapeAvailability.NeverStarted"/> — the conservative answer. Defaulting
/// to listening would let a tool succeed before the recorder had written anything.
/// </para>
/// </remarks>
public sealed class TapeAvailabilityHolder
{
    private volatile TapeAvailability _value = TapeAvailability.NeverStarted();
    private readonly ConcurrentDictionary<string, TapeAvailability> _byInstrument = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TapeAvailability> _unclaimed = new(StringComparer.Ordinal);
    private readonly Func<string, TapeAvailability>? _forProbe;
    private int _hubReconnects;
    private int _hubConnectionLost;

    /// <summary>The production holder. Nothing can replace <see cref="For"/> after this.</summary>
    public TapeAvailabilityHolder()
    {
    }

    /// <summary>
    /// Test seam. The probe is fixed here, so the production singleton cannot be flipped.
    /// The test assembly sees this through InternalsVisibleTo, which is why the type stays sealed.
    /// </summary>
    /// <param name="forProbe">The answer <see cref="For"/> returns, ignoring stored state.</param>
    internal TapeAvailabilityHolder(Func<string, TapeAvailability> forProbe)
    {
        ArgumentNullException.ThrowIfNull(forProbe);
        _forProbe = forProbe;
    }

    /// <summary>The process-wide state, when no per-instrument override applies.</summary>
    public TapeAvailability Value => _value;

    /// <summary>
    /// Successful market-hub connects, after a previous connection was lost or a connect attempt
    /// failed, counted in this process since it started.
    /// </summary>
    /// <remarks>
    /// A clean first connect leaves this at zero, and zero is a real count. The export counter is
    /// a different series and is not read back into the health report (gh#793).
    /// </remarks>
    public int HubReconnects => Volatile.Read(ref _hubReconnects);

    /// <summary>
    /// Records that a connection was lost or a connect attempt failed. The next successful connect
    /// then counts as one reconnect.
    /// </summary>
    public void NoteHubConnectionLost() => Interlocked.Exchange(ref _hubConnectionLost, 1);

    /// <summary>
    /// Counts one reconnect when <see cref="NoteHubConnectionLost"/> has been called since the
    /// previous successful connect. A clean first connect does not move the count.
    /// </summary>
    public void NoteHubReconnect()
    {
        if (Interlocked.Exchange(ref _hubConnectionLost, 0) == 1)
        {
            Interlocked.Increment(ref _hubReconnects);
        }
    }

    /// <summary>The current subscription state for one instrument.</summary>
    /// <param name="instrument">The instrument symbol.</param>
    /// <returns>That instrument's tape health.</returns>
    /// <remarks>
    /// A tool that calls this twice can disagree with itself. Callers read it once per call.
    /// </remarks>
    public TapeAvailability For(string instrument)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instrument);

        if (_forProbe is { } probe)
        {
            return probe(instrument);
        }

        string symbol = new InstrumentId(instrument).Symbol;

        // An instrument this process holds no claim on outranks every connection state: the hub
        // being up says nothing about a tape another recorder owns, and a process-wide write must
        // not clear that answer the way a transient override is cleared (gh#404).
        if (_unclaimed.TryGetValue(symbol, out TapeAvailability? unclaimed))
        {
            return unclaimed;
        }

        TapeAvailability process = _value;
        if (process.Reason is TapeUnavailableReason.NeverStarted
            or TapeUnavailableReason.Reconnecting
            or TapeUnavailableReason.Stopped
            or TapeUnavailableReason.StoppedForSessionConflict)
        {
            return process;
        }

        return _byInstrument.TryGetValue(symbol, out TapeAvailability? per)
            ? per
            : process;
    }

    /// <summary>Records a process-wide subscription state.</summary>
    /// <param name="value">What the recorder just observed.</param>
    /// <remarks>
    /// A non-listening process-wide write clears per-instrument overrides, so a reconnect
    /// cannot leave a stale <see cref="TapeAvailability.Listening"/> on a symbol that has
    /// not been restored yet.
    /// </remarks>
    public void Set(TapeAvailability value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _value = value;
        if (!value.IsListening)
        {
            _byInstrument.Clear();
        }
    }

    /// <summary>Records one instrument's subscription state.</summary>
    /// <param name="instrument">The instrument symbol.</param>
    /// <param name="value">What the recorder just observed for that instrument.</param>
    public void Set(string instrument, TapeAvailability value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instrument);
        ArgumentNullException.ThrowIfNull(value);
        _byInstrument[new InstrumentId(instrument).Symbol] = value;
    }

    /// <summary>
    /// Records that this process holds no tape claim on an instrument, so it is not recording it
    /// and no connection event can change that.
    /// </summary>
    /// <param name="instrument">The instrument symbol.</param>
    /// <param name="value">Why the claim is not this process's.</param>
    /// <remarks>
    /// Held apart from <see cref="Set(string, TapeAvailability)"/>, and read before it, because a
    /// non-listening process-wide write clears the transient overrides. A refusal cleared on the
    /// next reconnect would let a refused instrument inherit the process answer and then, on the
    /// restore after it, look like an ordinary not-yet-subscribed tape rather than one this
    /// process is deliberately not recording (gh#404).
    /// </remarks>
    public void SetUnclaimed(string instrument, TapeAvailability value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instrument);
        ArgumentNullException.ThrowIfNull(value);
        _unclaimed[new InstrumentId(instrument).Symbol] = value;
    }

    /// <summary>
    /// Forgets a recorded refusal, because this process has since taken that instrument's claim.
    /// </summary>
    /// <param name="instrument">The instrument now claimed.</param>
    /// <remarks>
    /// Without this the refusal outranks every later answer for the life of the process, and an
    /// instrument the recorder picked up on a retry would still read as another recorder's. A
    /// refusal is a fact with an expiry, not a permanent one (gh#404).
    /// </remarks>
    public void ClearUnclaimed(string instrument)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instrument);
        _unclaimed.TryRemove(new InstrumentId(instrument).Symbol, out _);
    }
}
