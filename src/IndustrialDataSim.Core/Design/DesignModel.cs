namespace IndustrialDataSim.Core.Design;

// The typed plant design (format kind "plant-design", schemaVersion 1). A design
// is written by the AI in the interview (or by hand) and run by the 3.0 engine.
// The format is industry-neutral: products, cases and SKUs are only one kind of
// material, and a plant may have no materials at all (a data center hall).
// Reference: docs/plant-design-format.md. Records are immutable; the loader
// builds them only after every check has passed.

/// <summary>
/// A formula as written in the design. The loader compiles it (see
/// <see cref="PlantDesign.Formulas"/>); <see cref="Path"/> is the JSON path the text
/// came from, so a compile error can point at the exact field.
/// </summary>
public sealed record FormulaText(string Text, string Path);

/// <summary>A loaded, fully validated plant design.</summary>
/// <param name="Simulation">PascalCase plant name; it names the tag root and the Historian Dataset.</param>
/// <param name="TablePrefix">Lower-case simulation plus "_"; every table of the plant starts with it.</param>
/// <param name="Seed">Seed for every random stream; the same design, seed and anchor give the same history.</param>
/// <param name="Backfill">How far before the anchor the plant's history starts.</param>
/// <param name="StartUtc">Anchor minus backfill, rounded down to the whole minute.</param>
/// <param name="AnchorUtc">"Now" as supplied to the loader; story times are relative to it.</param>
public sealed record PlantDesign(
    string Simulation,
    string TablePrefix,
    ulong Seed,
    TimeSpan Backfill,
    DateTimeOffset StartUtc,
    DateTimeOffset AnchorUtc,
    DesignSite Site,
    IReadOnlyList<DesignUnit> Units,
    IReadOnlyList<DesignMaterial> Materials,
    IReadOnlyList<DesignArea> Areas,
    IReadOnlyList<DesignAsset> Assets,
    IReadOnlyList<DesignBuffer> Buffers,
    IReadOnlyList<DesignOperation> Operations,
    IReadOnlyList<DesignDemand> Demand,
    DesignPeople People,
    IReadOnlyList<DesignFailure> Failures,
    DesignTables Tables,
    IReadOnlyList<DesignRule> Rules,
    IReadOnlyList<DesignSignal> Signals,
    IReadOnlyList<DesignQuality> Quality,
    IReadOnlyList<DesignStory> Stories,
    IReadOnlyList<DesignKpi> Kpis)
{
    /// <summary>
    /// Every formula of the design, compiled by the loader (Phase 2). Not serialized:
    /// it is derived from the formula texts above.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DesignFormulaSet? Formulas { get; init; }

    /// <summary>Preventive work on a calendar (the optional <c>maintenance</c> section); empty when the design has none.</summary>
    public DesignMaintenance Maintenance { get; init; } = DesignMaintenance.None;
}

/// <summary>The one site the plant represents. <paramref name="TimeZone"/> is an IANA id used for shift-local display.</summary>
public sealed record DesignSite(string Name, string Industry, string Description, string TimeZone);

/// <summary>Physical dimension of a unit; the engine only adds quantities of the same dimension.</summary>
public enum UnitDimension { Mass, Volume, Count, Length, Area, Energy, Power, Time, Temperature, Pressure, Flow, Ratio, Other }

/// <summary>A unit of measure. Built-in units (see <see cref="DesignUnits.BuiltIn"/>) need not be declared.</summary>
public sealed record DesignUnit(string Id, string Name, UnitDimension Dimension);

/// <summary>Anything that moves between assets: raw materials, intermediates, products. Quantities are in <paramref name="Unit"/>.</summary>
public sealed record DesignMaterial(string Id, string Name, string Unit);

/// <summary>How an area works; the browser and guide describe it, the engine does not depend on it.</summary>
public enum AreaProcess { Batch, Continuous, Discrete, Service }

/// <summary>A part of the site (melt shop, data hall, cell culture suite).</summary>
public sealed record DesignArea(string Id, string Name, AreaProcess Process);

/// <summary>
/// What a state means to the engine and the browser: utilization counts Running,
/// downtime counts Down and Maintenance, starvation and blocking come from buffers.
/// </summary>
public enum StateCategory { Running, Idle, Starved, Blocked, Setup, Down, Maintenance, Standby, Offline }

/// <summary>One state of an asset's state machine.</summary>
public sealed record DesignState(string Id, StateCategory Category);

/// <summary>
/// A state change. The engine takes it when <see cref="When"/> becomes true or
/// <see cref="After"/> has elapsed in <see cref="From"/> (at least one is set).
/// Higher <see cref="Priority"/> wins when several fire at the same instant.
/// </summary>
public sealed record DesignTransition(string From, string To, FormulaText? When, FormulaText? After, int Priority);

/// <summary>
/// An asset: a piece of equipment or a system with its own state machine.
/// <see cref="Type"/> is free text (for example "electric_arc_furnace") for people and the AI;
/// the engine never branches on it.
/// </summary>
public sealed record DesignAsset(
    string Id,
    string Area,
    string Name,
    string Type,
    string? Parent,
    IReadOnlyList<DesignState> States,
    string InitialState,
    IReadOnlyList<DesignTransition> Transitions,
    IReadOnlyDictionary<string, object> Attributes)
{
    /// <summary>Shortest allowed <see cref="CheckEvery"/>.</summary>
    public static readonly TimeSpan MinimumCheckEvery = TimeSpan.FromSeconds(10);
    /// <summary>Longest allowed <see cref="CheckEvery"/>.</summary>
    public static readonly TimeSpan MaximumCheckEvery = TimeSpan.FromMinutes(15);
    /// <summary>The check interval when the design gives none.</summary>
    public static readonly TimeSpan DefaultCheckEvery = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often the engine evaluates this asset's <c>when</c> conditions (optional field
    /// <c>checkEvery</c>, 10s-15m, default 1m). Conditions are also evaluated on every
    /// event that touches the asset (a failure, its detection, a work order starting or
    /// finishing), so a condition can never be missed for longer than this interval.
    /// </summary>
    public TimeSpan CheckEvery { get; init; } = DefaultCheckEvery;
}

/// <summary>
/// A store of one material between assets. Upstream assets (<see cref="From"/>) fill it,
/// downstream assets (<see cref="To"/>) draw from it; an empty buffer starves, a full one blocks.
/// </summary>
public sealed record DesignBuffer(string Id, string Material, double Capacity, double Initial, IReadOnlyList<string> From, IReadOnlyList<string> To)
{
    /// <summary>
    /// The low mark (optional field <c>low</c>, default 10% of capacity, above 0): a
    /// continuous consumer the engine starved restarts when the level is back at or above it.
    /// </summary>
    public double Low { get; init; }

    /// <summary>
    /// The high mark (optional field <c>high</c>, default 90% of capacity, below capacity):
    /// a continuous producer the engine blocked restarts when the level is back at or below it.
    /// </summary>
    public double High { get; init; }
}

/// <summary>How an operation turns inputs into outputs over time.</summary>
public enum OperationMode { Batch, Continuous, Discrete }

/// <summary>A material input or output of an operation. <see cref="Quantity"/> is per batch, per hour or per cycle by mode.</summary>
public sealed record DesignFlow(string Material, string? Buffer, FormulaText Quantity);

/// <summary>A named step of a batch operation (charge, melt, refine, tap).</summary>
public sealed record DesignPhase(string Id, string Name, FormulaText Duration);

/// <summary>
/// What an asset does with material while in one of <see cref="RunsIn"/>. Batch uses
/// <see cref="Duration"/>, continuous <see cref="Rate"/> (per hour), discrete <see cref="Cycle"/>.
/// </summary>
public sealed record DesignOperation(
    string Id,
    string Asset,
    OperationMode Mode,
    IReadOnlyList<string> RunsIn,
    IReadOnlyList<DesignFlow> Consumes,
    IReadOnlyList<DesignFlow> Produces,
    FormulaText? Duration,
    FormulaText? Rate,
    FormulaText? Cycle,
    IReadOnlyList<DesignPhase> Phases,
    string? LotPrefix,
    string? RecipeFrom)
{
    /// <summary>
    /// Continuous operations only (optional field <c>lotSize</c>): the quantity of the
    /// first produced material per lot; a new lot starts each time it is reached. Without
    /// it a continuous operation makes one lot per run (start to stop).
    /// </summary>
    public FormulaText? LotSize { get; init; }

    /// <summary>The orders the operation works (optional field <c>orders</c>); null when it makes to stock.</summary>
    public DesignOrderIntake? Orders { get; init; }
}

/// <summary>
/// An operation works the orders of an <c>orders</c> demand generator, earliest due
/// first, crediting what it makes of the ordered material to the current order.
/// </summary>
/// <param name="Demand">The demand generator (kind orders) whose orders it works.</param>
/// <param name="Changeover">Setup between orders that differ, or null for none.</param>
public sealed record DesignOrderIntake(string Demand, DesignChangeover? Changeover);

/// <summary>
/// Setup before an order whose <see cref="On"/> field (a key of the demand's fields, such
/// as a grade; the ordered material when null) differs from the previous order's: the
/// asset is held in <see cref="State"/> for <see cref="Duration"/>, then returns to work.
/// </summary>
public sealed record DesignChangeover(string? On, string State, FormulaText Duration);

/// <summary>Kind of demand generator: customer orders, dispatch calls, a load profile, or calendar entries.</summary>
public enum DemandKind { Orders, Dispatch, Profile, Calendar }

/// <summary>A generator that writes a row to <see cref="Table"/> every <see cref="Every"/>.</summary>
public sealed record DesignDemand(
    string Id,
    DemandKind Kind,
    string Table,
    TimeSpan Every,
    FormulaText Quantity,
    string? Material,
    FormulaText? Due,
    IReadOnlyDictionary<string, FormulaText> Fields);

/// <summary>A shift; shifts tile the 24 UTC hours exactly once.</summary>
public sealed record DesignShift(string Id, string Name, int StartHour, int Hours);

/// <summary>A job role (operator, maintenance technician, QA reviewer).</summary>
public sealed record DesignRole(string Id, string Name);

/// <summary>A skill work needs; a failure is repaired only by someone with its skill.</summary>
public sealed record DesignSkill(string Id, string Name);

/// <summary>A person on a shift with skills.</summary>
public sealed record DesignPerson(string Id, string Name, string Role, string Shift, IReadOnlyList<string> Skills);

/// <summary>Shifts, roles, skills and people.</summary>
public sealed record DesignPeople(IReadOnlyList<DesignShift> Shifts, IReadOnlyList<DesignRole> Roles, IReadOnlyList<DesignPerson> People, IReadOnlyList<DesignSkill> Skills);

/// <summary>
/// A signal change that precedes a failure: <see cref="Change"/> is a formula over the
/// warning fraction (0 at <see cref="LeadHours"/> before the failure, 1 at the failure).
/// </summary>
public sealed record DesignSymptom(string Signal, FormulaText Change, double LeadHours);

/// <summary>
/// A failure mode of an asset. Time to failure is drawn per mode from its own random
/// stream (mean <see cref="MtbfHours"/> running hours); detection takes
/// <see cref="DetectionMinutes"/>; repair takes <see cref="Mttr"/> minutes by someone with <see cref="Skill"/>.
/// </summary>
public sealed record DesignFailure(
    string Id,
    string Asset,
    string Name,
    double MtbfHours,
    FormulaText Mttr,
    string Skill,
    int DetectionMinutes,
    IReadOnlyList<DesignSymptom> Symptoms,
    string Category);

/// <summary>
/// Preventive work on a calendar: first due on the plant's first day at
/// <see cref="StartHour"/> UTC (the first such time at or after the plant start), then
/// every <see cref="Every"/>. The work takes <see cref="Duration"/> minutes by someone
/// with <see cref="Skill"/>; meanwhile the asset is held in <see cref="State"/> (its first
/// maintenance-category state when null, else its first down state).
/// </summary>
public sealed record DesignPreventive(string Id, string Asset, string Name, TimeSpan Every, int StartHour, FormulaText Duration, string Skill, string? State);

/// <summary>The optional maintenance section: preventive plans.</summary>
public sealed record DesignMaintenance(IReadOnlyList<DesignPreventive> Preventive)
{
    /// <summary>No preventive work.</summary>
    public static DesignMaintenance None { get; } = new([]);
}

/// <summary>Column type of a domain table.</summary>
public enum ColumnType { Text, Number, Integer, Boolean, Timestamp }

/// <summary>A column of a domain table.</summary>
public sealed record DesignColumn(string Name, ColumnType Type, string? Unit, string Description);

/// <summary>An AI-designed table; the engine adds the standard columns.</summary>
public sealed record DesignTable(string Name, string Description, string Key, IReadOnlyList<DesignColumn> Columns);

/// <summary>Core table display names (by core table name) and the domain tables.</summary>
public sealed record DesignTables(IReadOnlyDictionary<string, string> CoreRename, IReadOnlyList<DesignTable> Domain);

/// <summary>What a rule does to its table.</summary>
public enum RuleAction { Insert, Update }

/// <summary>
/// A parsed event pattern. <see cref="Kind"/> is the event family (for example
/// "operation.finished", "asset.state", "timer"); <see cref="Target"/> the id it names
/// (an operation, asset, failure, material, demand, quality check or story);
/// <see cref="Detail"/> the second part (asset state or story event id); <see cref="Every"/> a timer period.
/// </summary>
public sealed record DesignEventPattern(string Text, string Kind, string? Target, string? Detail, TimeSpan? Every);

/// <summary>
/// How an event becomes a row: on <see cref="On"/>, insert or update the row of
/// <see cref="Table"/> with key <see cref="Key"/>, setting each column's formula (when <see cref="When"/> holds).
/// </summary>
public sealed record DesignRule(
    string Id,
    DesignEventPattern On,
    string Table,
    RuleAction Action,
    FormulaText Key,
    IReadOnlyDictionary<string, FormulaText> Set,
    FormulaText? When);

/// <summary>Value type of a tag.</summary>
public enum SignalType { Number, Integer, Boolean, Text }

/// <summary>Kind of measurement noise added to a tag.</summary>
public enum NoiseKind { Gaussian, Uniform }

/// <summary>Noise added after the formula: standard deviation (gaussian) or half-width (uniform).</summary>
public sealed record DesignNoise(NoiseKind Kind, double Amount);

/// <summary>
/// A Historian tag, sampled every <see cref="Sample"/> from <see cref="Formula"/>.
/// The engine reports any value outside [<see cref="Minimum"/>, <see cref="Maximum"/>].
/// </summary>
public sealed record DesignSignal(
    string Tag,
    string? Asset,
    string Name,
    string Unit,
    SignalType Type,
    TimeSpan Sample,
    FormulaText Formula,
    DesignNoise? Noise,
    double Minimum,
    double Maximum);

/// <summary>A measured quality parameter with its target and limits.</summary>
public sealed record DesignQualityParameter(string Name, string Unit, double Target, double Low, double High, FormulaText Value);

/// <summary>What happens when a check fails: a hold row in <see cref="HoldTable"/> released after <see cref="Release"/>.</summary>
public sealed record DesignQualityFail(string HoldTable, FormulaText Release, string Disposition);

/// <summary>A quality check taken on an event (for example each heat's chemistry).</summary>
public sealed record DesignQuality(string Id, string Name, DesignEventPattern On, int SampleEvery, IReadOnlyList<DesignQualityParameter> Parameters, DesignQualityFail? OnFail);

/// <summary>What a story event does to the plant.</summary>
public enum StoryEventKind { Degrade, Fail, Shift, Hold, RedHerring, HiddenCause, Note }

/// <summary>
/// A planted moment of a story at <see cref="At"/> acting on <see cref="Target"/> (an
/// asset, signal tag, failure, operation or material id). In a one-time story
/// <see cref="At"/> is relative to the anchor; in a recurring story it is relative to the
/// start of each occurrence (never negative), and a numeric parameter may be a
/// <see cref="DesignNumberRange"/> drawn once per occurrence.
/// </summary>
public sealed record DesignStoryEvent(string Id, TimeSpan At, StoryEventKind Kind, string Target, IReadOnlyDictionary<string, object> Parameters, string? Reveals);

/// <summary>A numeric story parameter written as <c>[low, high]</c>: each occurrence of a recurring story draws its own value.</summary>
public sealed record DesignNumberRange(double Low, double High);

/// <summary>A duration written as one duration (<c>"7d"</c>) or as a range <c>["5d", "9d"]</c> drawn uniformly.</summary>
public sealed record DesignDurationRange(TimeSpan Low, TimeSpan High);

/// <summary>
/// How a story recurs (<c>recur</c>): the time between the starts of consecutive
/// occurrences (<see cref="Every"/>, drawn per occurrence), when the first starts after the
/// plant start (<see cref="First"/>), the local window an occurrence may start in
/// (<see cref="WindowFrom"/>..<see cref="WindowTo"/> and <see cref="Days"/>, in the site's
/// time zone; no window when null or empty) and the quiet gap kept to occurrences of other
/// stories that share an asset (<see cref="Spacing"/>). DesignStorySchedule.cs places the occurrences.
/// </summary>
public sealed record DesignStoryRecur(DesignDurationRange Every, DesignDurationRange First, TimeSpan? WindowFrom, TimeSpan? WindowTo,
    IReadOnlyList<DayOfWeek> Days, TimeSpan Spacing);

/// <summary>A story the plant tells: a sequence of planted events written for the audience.</summary>
public sealed record DesignStory(string Id, string Title, string Pitch, string AudienceLink, IReadOnlyList<DesignStoryEvent> Events)
{
    /// <summary>How the story recurs; null for a one-time story (events relative to the anchor, as before recurrence existed).</summary>
    public DesignStoryRecur? Recur { get; init; }
}

/// <summary>A key number shown in the browser and the demo guide.</summary>
public sealed record DesignKpi(string Id, string Name, string Unit, FormulaText Formula)
{
    /// <summary>
    /// Optional plausible band <c>expect: [low, high]</c> in the KPI's unit. The engine never
    /// uses it; the AI design pipeline's sanity check reports a preview value outside it
    /// (a PUE of 5, an IT load far below the stated capacity) before the realism review.
    /// </summary>
    public (double Low, double High)? Expect { get; init; }
}

/// <summary>
/// Units every design may use without declaring them: the atoms of the formula
/// language's unit catalog (<see cref="Formula.FormulaUnits.Atoms"/>), so materials,
/// signals and formulas share one list.
/// </summary>
public static class DesignUnits
{
    /// <summary>Built-in units by id (case-sensitive).</summary>
    public static IReadOnlyDictionary<string, DesignUnit> BuiltIn { get; } =
        Formula.FormulaUnits.Atoms.Values.ToDictionary(a => a.Symbol, a => new DesignUnit(a.Symbol, a.Name, a.Coarse), StringComparer.Ordinal);
}
