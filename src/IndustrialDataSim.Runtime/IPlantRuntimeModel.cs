using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Runtime;

/// <summary>
/// The engines a registered plant can run on, stored in flowsim_simulations.engine.
/// Every plant registered before 3.0 reads as <see cref="Plant"/>.
/// </summary>
public static class PlantEngines
{
    /// <summary>The 2.0 plant engine (model JSON kind "plant").</summary>
    public const string Plant = "plant";
    /// <summary>The 3.0 design engine (model JSON kind "plant-design").</summary>
    public const string Design = "design";
}

/// <summary>
/// A Historian tag as the host publishes it: its name and its sample grid. The tag is
/// sampled at <c>GridOrigin + k × Sample</c> for whole k, from the plant start on.
/// 2.0 tags share one grid that starts at the plant start; each 3.0 tag has its own
/// period on a grid that starts at 0001-01-01 UTC (so a 1 h tag samples on the hour).
/// </summary>
public sealed record RuntimeTag(string Name, TimeSpan Sample, DateTimeOffset GridOrigin);

/// <summary>Tag values of one engine run, as a pure function of the instant.</summary>
public interface IRuntimeSignals
{
    /// <summary>
    /// The tag's value at an instant (a double, bool or string), or null when there is
    /// no sample then (off the tag's grid, outside the run, or the formula failed).
    /// </summary>
    object? ValueAt(RuntimeTag tag, DateTimeOffset utc);
}

/// <summary>
/// Engine state at <see cref="AtUtc"/> as stored in flowsim_snapshots. The engine that
/// wrote it is the plant's registry engine; <see cref="EngineVersion"/> is that engine's
/// own version number (the 2.0 and 3.0 engines number independently).
/// </summary>
public sealed record RuntimeSnapshot(int EngineVersion, DateTimeOffset AtUtc, long ChangeSequence, string State);

/// <summary>One engine run: its row changes (sequence 1, 2, 3 … from the plant start), its tags, and the snapshot asked for.</summary>
public sealed record RuntimeRun(IReadOnlyList<PlantRecordChange> Changes, IRuntimeSignals Signals, RuntimeSnapshot? Snapshot);

/// <summary>The engine refused a stored snapshot (another engine version or design); the host replays from the plant start.</summary>
public sealed class RuntimeSnapshotRefusedException(string message) : Exception(message);

/// <summary>
/// What the runtime (PlantStore, PlantHost, the web hosting service and the CLI) needs
/// from a plant, whichever engine runs it. <see cref="LegacyPlantModel"/> wraps the 2.0
/// engine unchanged; <see cref="DesignRuntimeModel"/> runs a 3.0 plant design.
/// <see cref="PlantRuntimeModels.Load"/> picks one from the registry's engine column.
/// </summary>
public interface IPlantRuntimeModel
{
    /// <summary><see cref="PlantEngines.Plant"/> or <see cref="PlantEngines.Design"/>.</summary>
    string Engine { get; }
    string Simulation { get; }
    /// <summary>Lower-case simulation plus "_"; every physical table of the plant starts with it.</summary>
    string TablePrefix { get; }
    DateTimeOffset AnchorUtc { get; }
    DateTimeOffset StartUtc { get; }
    /// <summary>When the plant stops for good, or null for an open-ended plant (every 3.0 plant).</summary>
    DateTimeOffset? EndUtc { get; }

    /// <summary>
    /// The tables the plant creates, in creation order. <see cref="PlantTable.Purpose"/> is
    /// the name used in the change log; the physical name is <see cref="TablePrefix"/> plus it.
    /// The first column is the natural key. Column types are Postgres type names.
    /// </summary>
    IReadOnlyList<PlantTable> Tables { get; }

    /// <summary>The tags and their sample grids, in publishing order.</summary>
    IReadOnlyList<RuntimeTag> Tags { get; }

    /// <summary>How far past the delivery point each host cycle runs the engine (see each model).</summary>
    double LookaheadHours { get; }

    /// <summary>How long a caught-up host waits before its next cycle.</summary>
    TimeSpan LiveInterval { get; }

    /// <summary>The engine version a stored snapshot must carry to be used.</summary>
    int SnapshotVersion { get; }

    /// <summary>
    /// Runs the engine from the plant start, or from <paramref name="from"/>, to
    /// <paramref name="endUtc"/>; with <paramref name="snapshotAtUtc"/> also captures the
    /// state there. Throws <see cref="RuntimeSnapshotRefusedException"/> for a snapshot the
    /// engine cannot resume from.
    /// </summary>
    RuntimeRun Run(DateTimeOffset endUtc, RuntimeSnapshot? from, DateTimeOffset? snapshotAtUtc);
}
