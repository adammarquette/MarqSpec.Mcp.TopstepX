using Microsoft.Extensions.Options;

namespace MarqSpec.Mcp.TopstepX.Configuration;

/// <summary>
/// Refuses a passthrough process that has also been told to do something only a store can do (gh#1053).
/// </summary>
/// <remarks>
/// <para>
/// <b>Refused, not ignored.</b> Every switch listed here either writes to the store or promises a guarantee the
/// store keeps — ADR-0024's idempotency rows and per-account writer lock, the recorder's tape, a required
/// database. Quietly dropping one would leave an operator believing a recorder is running, or a trade is
/// protected, when nothing is. Each refusal names its key, the way the other startup validations do.
/// </para>
/// <para>
/// Read from <see cref="IConfiguration"/> rather than from each section's bound options, so this one check
/// owns the whole list and a new store-only switch is one line here rather than a cross-reference from every
/// options type to this one.
/// </para>
/// </remarks>
public sealed class StoreModeValidator(IConfiguration configuration) : IValidateOptions<StoreOptions>
{
    /// <summary>
    /// The store-only switches other than trading's, which cannot be on while <c>Store__Mode</c> is
    /// <c>Passthrough</c>.
    /// </summary>
    /// <remarks>
    /// Configuration keys, in the order the refusal lists them. <b>Trading's master switch is not here</b>: it is
    /// read through <see cref="TradingExecutionOptionsConfiguration.Bind"/>, the one place that builds its key,
    /// so this type never spells that key itself (ADR-0024, gh#718).
    /// </remarks>
    public static readonly IReadOnlyList<string> StoreOnlySwitches =
    [
        StoreOptions.SectionName + ":" + nameof(StoreOptions.Required),
        MarketDataOptions.SectionName + ":" + nameof(MarketDataOptions.RecordTape),
        MarketDataOptions.SectionName + ":" + nameof(MarketDataOptions.RecordLatestQuotes),
        MarketDataOptions.SectionName + ":" + nameof(MarketDataOptions.GetQuoteEnabled),
        MarketDataOptions.SectionName + ":" + nameof(MarketDataOptions.WarmIndicators),
        TapeExportOptions.SectionName + ":" + nameof(TapeExportOptions.Enabled),
        BarBackfillOptions.SectionName + ":" + nameof(BarBackfillOptions.Enabled),
    ];

    /// <summary>How the refusal names trading's master switch. Prose, as TradingExecutionRefusal names it.</summary>
    private const string TradingOn = "Trading__Enabled=true";

    private readonly IConfiguration _configuration = configuration;

    /// <summary>The store-only switches that are on, each as <c>Section__Key=true</c>.</summary>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The switches that are on, trading first; empty when none are.</returns>
    public static IReadOnlyList<string> ConflictsIn(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        TradingExecutionOptions trading = new();
        TradingExecutionOptionsConfiguration.Bind(trading, configuration);

        IEnumerable<string> others = StoreOnlySwitches
            .Where(key => bool.TryParse(configuration[key]?.Trim(), out bool on) && on)
            .Select(static key => key.Replace(":", "__", StringComparison.Ordinal) + "=true");

        return [.. (trading.Enabled ? [TradingOn] : Array.Empty<string>()).Concat(others)];
    }

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.Mode != StoreMode.Passthrough)
        {
            return ValidateOptionsResult.Success;
        }

        IReadOnlyList<string> conflicts = ConflictsIn(_configuration);

        return conflicts.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                "Store__Mode is Passthrough, which keeps no database, but " + string.Join(", ", conflicts)
                + (conflicts.Count == 1 ? " is" : " are")
                + " set, and only a store can do that. Turn "
                + (conflicts.Count == 1 ? "it" : "them")
                + " off, or set Store__Mode to Persistent.");
    }
}
