using System.ComponentModel.DataAnnotations;

namespace MarqSpec.Mcp.TopstepX.Configuration;

/// <summary>
/// How startup treats a store that is not answering yet.
/// </summary>
/// <remarks>
/// <para>
/// <b>The default does not make the store required.</b> An absent database is still a supported state that
/// degrades to a refusal at the point of use rather than to a dead process (ADR-0007), and the documented
/// plain <c>dotnet run</c> HTTP recipe starts with no database at all by design.
/// <see cref="StartupWaitSeconds"/> only decides how long the server is willing to wait before calling the
/// store absent. <see cref="Required"/> is the one switch that narrows that rule: when it is true, an
/// unreachable store or a connection dropped during the migration exits the process instead (gh#843).
/// </para>
/// <para>
/// The wait's default is zero — one probe, no delay — which is exactly what every launch did before
/// gh#514. Waiting
/// is for a deployment with no cross-service ordering: compose gates the server on <c>pg_isready</c>, but ECS
/// does not, so a cold start or a Postgres task replacement can reach the migration first and degrade the
/// server for the life of the task, healthy and serving refusals.
/// </para>
/// </remarks>
public sealed class StoreOptions
{
    /// <summary>The configuration section this binds to.</summary>
    public const string SectionName = "Store";

    /// <summary>
    /// How long, in seconds, startup keeps retrying a store that does not answer before degrading. Zero — the
    /// default — probes once.
    /// </summary>
    /// <remarks>
    /// Capped at ten minutes, and a negative value is refused rather than clamped: reading <c>-1</c> as zero
    /// would leave an operator believing a wait is configured when none is. Past ten minutes the orchestrator's
    /// own start-up grace period is the better instrument, because a container that waits longer than that has
    /// stopped reporting the problem to anyone.
    /// </remarks>
    [Range(0, 600)]
    public int StartupWaitSeconds { get; init; }

    /// <summary>
    /// When <see langword="true"/>, startup exits if the store is unreachable or the migration connection
    /// drops. The default, <see langword="false"/>, keeps ADR-0007's degrade behaviour.
    /// </summary>
    /// <remarks>
    /// <para>
    /// False is what every local recipe and every stdio launch relies on: the process stays up, and the
    /// tools that need a store refuse. True is for an orchestrator that restarts a failed container.
    /// Railway sets it on the server and the recorder in production and staging. A schema defect — the
    /// database answered and the migration itself failed — still fails the process either way.
    /// A dropped connection includes a socket reset and Postgres <c>57P01</c> and <c>57P03</c>.
    /// </para>
    /// <para>
    /// It does not change <c>/health</c>, and it does not revisit
    /// <c>StoreAvailabilityHolder</c> after startup. A store that appears later is still a restart.
    /// </para>
    /// </remarks>
    public bool Required { get; init; }

    /// <summary>
    /// Whether this process keeps a store at all. <see cref="StoreMode.Persistent"/>, the default, is the
    /// cache-aside server every other document describes; <see cref="StoreMode.Passthrough"/> registers no
    /// database and answers from the venue on every call (gh#1053, ADR-0029).
    /// </summary>
    /// <remarks>
    /// Read once, at composition, from configuration rather than resolved from the container: it decides
    /// which services and tools exist, and the container cannot be asked that before it is built.
    /// </remarks>
    public StoreMode Mode { get; init; } = StoreMode.Persistent;

    /// <summary>Reads <see cref="Mode"/> straight from configuration, for the composition root.</summary>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>The configured mode, <see cref="StoreMode.Persistent"/> when unset.</returns>
    /// <exception cref="InvalidOperationException">The value names no mode.</exception>
    /// <remarks>
    /// <b>An unknown value is refused, not defaulted.</b> A typo that fell back to Persistent would quietly
    /// open a database connection an operator believed was switched off, and one that fell back to
    /// Passthrough would quietly hide every tool that reads the store.
    /// </remarks>
    public static StoreMode ReadMode(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string? raw = configuration[SectionName + ConfigurationPath.KeyDelimiter + nameof(Mode)];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return StoreMode.Persistent;
        }

        if (Enum.TryParse(raw.Trim(), ignoreCase: true, out StoreMode mode)
            && Enum.IsDefined(mode)
            && !int.TryParse(raw.Trim(), out _))
        {
            return mode;
        }

        throw new InvalidOperationException(
            SectionName + "__" + nameof(Mode) + " is '" + raw + "'. It must be "
            + nameof(StoreMode.Persistent) + " (the default) or " + nameof(StoreMode.Passthrough) + ".");
    }
}

/// <summary>Whether the server keeps a store (gh#1053).</summary>
public enum StoreMode
{
    /// <summary>The cache-aside server: bars, indicators, tape and observations live in Postgres.</summary>
    Persistent = 0,

    /// <summary>
    /// A thin client over the venue: no database, no migrations, nothing written. Tools that answer only from
    /// stored or recorded data are not registered.
    /// </summary>
    Passthrough = 1,
}
