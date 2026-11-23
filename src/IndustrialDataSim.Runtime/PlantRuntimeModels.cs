using System.Text.Json;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Runtime;

/// <summary>
/// Loads the runtime model of a registered plant from its stored JSON and anchor, by
/// the registry's engine column. The JSON's own kind must agree with the engine
/// ("plant" for the 2.0 engine, "plant-design" for the 3.0 engine), so a stored model
/// is never run by the wrong engine.
/// </summary>
public static class PlantRuntimeModels
{
    /// <summary>The model of a registered plant. <paramref name="rebuildAdvice"/> ends the message when the stored model no longer validates.</summary>
    public static IPlantRuntimeModel Load(PlantRegistration registration, string rebuildAdvice = "Use the version that admitted it, or remove the plant and build it again.") =>
        Load(registration.Engine, registration.ModelJson, registration.AnchorUtc, rebuildAdvice);

    /// <summary>The model for an engine, JSON and anchor (the stored anchor reproduces exactly the history already written).</summary>
    public static IPlantRuntimeModel Load(string engine, string modelJson, DateTimeOffset anchorUtc,
        string rebuildAdvice = "Use the version that admitted it, or remove the plant and build it again.")
    {
        string expectedKind = engine switch
        {
            PlantEngines.Plant => "plant",
            PlantEngines.Design => "plant-design",
            _ => throw new RuntimeFailure("plant.unknown_engine", $"The registry names an engine this version does not know. Known engines: {PlantEngines.Plant}, {PlantEngines.Design}. Use a newer version of the simulator, or remove the plant.")
        };
        if (KindOf(modelJson) != expectedKind)
            throw new RuntimeFailure("plant.engine_mismatch", $"The registry says this plant runs on the {engine} engine, but its stored model is not of kind \"{expectedKind}\". The registry row was edited by hand or damaged; remove the plant and build it again.");
        if (engine == PlantEngines.Plant)
        {
            var loaded = PlantModelLoader.Load(modelJson, anchorUtc);
            if (!loaded.IsValid) throw StoredModelInvalid(rebuildAdvice);
            return new LegacyPlantModel(loaded.Model!);
        }
        var design = DesignLoader.Load(modelJson, anchorUtc);
        if (!design.IsValid) throw StoredModelInvalid(rebuildAdvice);
        return new DesignRuntimeModel(design.Design!);
    }

    /// <summary>The engine version a snapshot of this engine must carry; 0 for an unknown engine (never matches).</summary>
    public static int SnapshotVersionOf(string engine) => engine switch
    {
        PlantEngines.Plant => PlantEngine.EngineVersion,
        PlantEngines.Design => DesignEngine.EngineVersion,
        _ => 0
    };

    private static RuntimeFailure StoredModelInvalid(string advice) =>
        new("plant.stored_model_invalid", "The stored model no longer validates with this version of the simulator. " + advice);

    /// <summary>The top-level "kind" of a model document, or null when there is none.</summary>
    private static string? KindOf(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
                ? kind.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// A 2.0 plant model behind the runtime interface, with no behavior change: the same
/// tables (<see cref="PlantSchema.TablesFor"/>), the same engine calls, the same tags on
/// one grid starting at the plant start, the same look-ahead and the same live interval.
/// </summary>
public sealed class LegacyPlantModel(PlantModel model) : IPlantRuntimeModel
{
    private IReadOnlyList<PlantTag>? plantTags;
    private IReadOnlyList<RuntimeTag>? tags;

    public PlantModel Model { get; } = model;
    public string Engine => PlantEngines.Plant;
    public string Simulation => Model.Simulation;
    public string TablePrefix => Model.TablePrefix;
    public DateTimeOffset AnchorUtc => Model.AnchorUtc;
    public DateTimeOffset StartUtc => Model.StartUtc;
    public DateTimeOffset? EndUtc => Model.EndUtc;
    public IReadOnlyList<PlantTable> Tables => PlantSchema.TablesFor(Model);

    /// <summary>The model's tags (they depend only on the model, so an empty run lists them).</summary>
    private IReadOnlyList<PlantTag> PlantTags => plantTags ??= new PlantSignals(new PlantRun(Model, Model.StartUtc, Model.StartUtc, [], [], [])).Tags;

    public IReadOnlyList<RuntimeTag> Tags => tags ??= PlantTags
        .Select(t => new RuntimeTag(t.Name, TimeSpan.FromMilliseconds(Model.SampleIntervalMs), Model.StartUtc)).ToList();

    /// <summary>
    /// The longest failure warning period plus an hour: a unit's vibration rises over its
    /// warning hours before a failure the engine produces later, so the engine must run
    /// that far ahead for the samples delivered now to show it.
    /// </summary>
    public double LookaheadHours => Model.Maintenance.FailureModes.Select(m => m.WarningHours).DefaultIfEmpty(0).Max() + 1;

    public TimeSpan LiveInterval => TimeSpan.FromMilliseconds(Math.Max(1000, Model.SampleIntervalMs));

    public int SnapshotVersion => PlantEngine.EngineVersion;

    public RuntimeRun Run(DateTimeOffset endUtc, RuntimeSnapshot? from, DateTimeOffset? snapshotAtUtc)
    {
        PlantRunResult result;
        try
        {
            result = PlantEngine.Run(Model, endUtc, from is null ? null : new PlantSnapshot(from.EngineVersion, from.AtUtc, from.ChangeSequence, from.State), snapshotAtUtc);
        }
        catch (PlantSnapshotException error) { throw new RuntimeSnapshotRefusedException(error.Message); }
        var captured = result.Snapshot is { } s ? new RuntimeSnapshot(s.EngineVersion, s.AtUtc, s.ChangeSequence, s.State) : null;
        return new RuntimeRun(result.Run.Changes, new Signals(new PlantSignals(result.Run), PlantTags, Tags), captured);
    }

    /// <summary>Maps runtime tags back to the 2.0 tags by position (both lists are in the model's tag order).</summary>
    private sealed class Signals(PlantSignals signals, IReadOnlyList<PlantTag> plantTags, IReadOnlyList<RuntimeTag> runtimeTags) : IRuntimeSignals
    {
        private readonly Dictionary<RuntimeTag, PlantTag> byTag = runtimeTags.Zip(plantTags).ToDictionary(p => p.First, p => p.Second);

        public object? ValueAt(RuntimeTag tag, DateTimeOffset utc) => signals.ValueAt(byTag[tag], utc);
    }
}

/// <summary>
/// A 3.0 plant design behind the runtime interface.
///
/// Tables: the shared core tables (<see cref="DesignCoreTables.All"/>) then the design's
/// domain tables, with the natural key first. The change log names tables without the
/// prefix, exactly like the 2.0 engine, so the store adds it.
///
/// Tags: each tag on its own grid (multiples of its sample period since 0001-01-01 UTC).
///
/// Look-ahead: none is needed for correctness. A 3.0 warning ramp comes from the failure
/// mode's clock, drawn when it starts, and story ramps come from the design (story events
/// lie at most +72 h after the anchor and are part of the design, not of the future), so
/// a run only has to end after the last instant sampled. One hour keeps the run's end
/// safely past the delivery point at a cost of about 4 ms for the steel design.
/// </summary>
public sealed class DesignRuntimeModel(PlantDesign design) : IPlantRuntimeModel
{
    /// <summary>Shortest and longest wait between live cycles (each cycle resumes from the latest snapshot).</summary>
    internal static readonly TimeSpan MinimumLiveInterval = TimeSpan.FromSeconds(5), MaximumLiveInterval = TimeSpan.FromSeconds(30);

    private IReadOnlyList<PlantTable>? tables;
    private IReadOnlyList<RuntimeTag>? tags;

    public PlantDesign Design { get; } = design;
    public string Engine => PlantEngines.Design;
    public string Simulation => Design.Simulation;
    public string TablePrefix => Design.TablePrefix;
    public DateTimeOffset AnchorUtc => Design.AnchorUtc;
    public DateTimeOffset StartUtc => Design.StartUtc;
    public DateTimeOffset? EndUtc => null;

    public IReadOnlyList<PlantTable> Tables => tables ??= BuildTables(Design);

    public IReadOnlyList<RuntimeTag> Tags => tags ??= Design.Signals
        .Select(s => new RuntimeTag(s.Tag, s.Sample, new DateTimeOffset(0, TimeSpan.Zero))).ToList();

    public double LookaheadHours => 1;

    /// <summary>
    /// The shortest tag period, kept between 5 and 30 seconds: a cycle restores the engine
    /// from its snapshot (about 0.25 s for steel), so cycling every second would cost a
    /// quarter of a core, while rows still appear within half a minute of their time.
    /// </summary>
    public TimeSpan LiveInterval
    {
        get
        {
            var shortest = Design.Signals.Count == 0 ? MaximumLiveInterval : Design.Signals.Min(s => s.Sample);
            return shortest < MinimumLiveInterval ? MinimumLiveInterval : shortest > MaximumLiveInterval ? MaximumLiveInterval : shortest;
        }
    }

    public int SnapshotVersion => DesignEngine.EngineVersion;

    public RuntimeRun Run(DateTimeOffset endUtc, RuntimeSnapshot? from, DateTimeOffset? snapshotAtUtc)
    {
        DesignRun run;
        try
        {
            run = DesignEngine.Run(Design, endUtc, from is null ? null : new DesignSnapshot(from.EngineVersion, from.AtUtc, from.ChangeSequence, from.State), snapshotAtUtc);
        }
        catch (DesignSnapshotException error) { throw new RuntimeSnapshotRefusedException(error.Message); }
        var captured = run.Snapshot is { } s ? new RuntimeSnapshot(s.EngineVersion, s.AtUtc, s.ChangeSequence, s.State) : null;
        // DesignSignals keeps caches and is not thread-safe; each run gets its own instance and one host uses it.
        return new RuntimeRun(run.Changes, new Signals(new DesignSignals(run)), captured);
    }

    /// <summary>The Postgres type of a design column type.</summary>
    public static string PostgresType(ColumnType type) => type switch
    {
        ColumnType.Text => "text",
        ColumnType.Number => "numeric",
        ColumnType.Integer => "bigint",
        ColumnType.Boolean => "boolean",
        ColumnType.Timestamp => "timestamptz",
        _ => throw new ArgumentOutOfRangeException(nameof(type), "Unknown column type.")
    };

    /// <summary>Core tables then domain tables, each with its natural key first (not nullable).</summary>
    private static IReadOnlyList<PlantTable> BuildTables(PlantDesign design)
    {
        var result = new List<PlantTable>();
        foreach (var core in DesignCoreTables.All)
            result.Add(new PlantTable(core.Name, core.Description, core.Columns
                .Select((c, i) => new PlantColumn(c.Name, PostgresType(c.Type), Nullable: i != 0)).ToList()));
        foreach (var domain in design.Tables.Domain)
        {
            var key = domain.Columns.First(c => c.Name == domain.Key);
            var columns = new List<PlantColumn> { new(key.Name, PostgresType(key.Type), Nullable: false) };
            columns.AddRange(domain.Columns.Where(c => c.Name != domain.Key).Select(c => new PlantColumn(c.Name, PostgresType(c.Type))));
            result.Add(new PlantTable(domain.Name, domain.Description, columns));
        }
        return result;
    }

    /// <summary>Maps runtime tags to the design's tags by name.</summary>
    private sealed class Signals(DesignSignals signals) : IRuntimeSignals
    {
        public object? ValueAt(RuntimeTag tag, DateTimeOffset utc) => signals.Tag(tag.Name) is { } designTag ? signals.ValueAt(designTag, utc) : null;
    }
}
