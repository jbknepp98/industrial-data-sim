using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Core.Formula;

/// <summary>
/// The context-dependent references a formula field may use. Global references
/// (<c>signal()</c>, <c>asset()</c>, <c>buffer()</c>, <c>story()</c>, <c>time.*</c>,
/// <c>lookup()</c>, <c>latest()</c> and the pure functions) are always available.
/// </summary>
[Flags]
public enum FormulaReferences
{
    /// <summary>Only global references.</summary>
    None = 0,
    /// <summary><c>self.*</c>, <c>minutesInState()</c>, <c>ramp()</c> and <c>step()</c> timed from the asset's state: the formula belongs to an asset.</summary>
    Self = 1,
    /// <summary><c>op.*</c>: the asset's current (or this) operation.</summary>
    Operation = 2,
    /// <summary><c>failure.active</c>, <c>failure.id</c>, <c>failure.warning</c> for the asset.</summary>
    Failure = 4,
    /// <summary><c>workOrder.*</c>: the asset's open corrective work order.</summary>
    WorkOrder = 8,
    /// <summary><c>event.*</c>: the event that triggered a rule, quality check or demand.</summary>
    Event = 16,
    /// <summary><c>row.*</c>: the row a rule is writing.</summary>
    Row = 32,
    /// <summary><c>id(prefix)</c>: allocate a new key (rules and demand only).</summary>
    Ids = 64,
    /// <summary><c>mean()</c> and <c>integral()</c> over a signal's recent history.</summary>
    SignalHistory = 128,
    /// <summary>KPI aggregates: <c>rows()</c>, <c>timeIn()</c>, <c>produced()</c>, <c>consumed()</c>, <c>meanRepair()</c>.</summary>
    Kpi = 256,
}

/// <summary>
/// What one formula field may reference, supplied to the binder. The design loader
/// builds one per field (a signal, a rule column, a transition...); tests build them
/// by hand over a small <see cref="FormulaCatalog"/>.
/// </summary>
public interface IFormulaScope
{
    /// <summary>The design's names: assets, signals, buffers, materials, tables, stories, operations, quality checks, units.</summary>
    FormulaCatalog Catalog { get; }

    /// <summary>Plain-language name of the field for messages, for example "a signal formula".</summary>
    string Description { get; }

    /// <summary>Context-dependent references the field may use.</summary>
    FormulaReferences Allowed { get; }

    /// <summary>The asset <c>self</c> refers to, when <see cref="FormulaReferences.Self"/> is allowed.</summary>
    string? SelfAsset { get; }

    /// <summary>The operation <c>op</c> refers to when known (an operation's own fields); otherwise the asset's current operation.</summary>
    string? Operation { get; }

    /// <summary>The failure whose warning fraction <c>failure.warning</c> is (a symptom); otherwise the asset's highest.</summary>
    string? Failure { get; }

    /// <summary>The triggering event pattern for <c>event.*</c>.</summary>
    DesignEventPattern? Event { get; }

    /// <summary>The domain table <c>row.*</c> reads.</summary>
    string? RowTable { get; }
}

/// <summary>A plain implementation of <see cref="IFormulaScope"/>.</summary>
public sealed record FormulaScope(FormulaCatalog Catalog, string Description) : IFormulaScope
{
    /// <inheritdoc/>
    public FormulaReferences Allowed { get; init; }
    /// <inheritdoc/>
    public string? SelfAsset { get; init; }
    /// <inheritdoc/>
    public string? Operation { get; init; }
    /// <inheritdoc/>
    public string? Failure { get; init; }
    /// <inheritdoc/>
    public DesignEventPattern? Event { get; init; }
    /// <inheritdoc/>
    public string? RowTable { get; init; }
}

/// <summary>An asset as formulas see it: state ids with their categories, attributes and operations.</summary>
public sealed record FormulaAssetInfo(string Id, IReadOnlyDictionary<string, string> States, IReadOnlyDictionary<string, object> Attributes, IReadOnlyList<string> Operations);

/// <summary>A tag as formulas see it.</summary>
public sealed record FormulaSignalInfo(string Tag, SignalType Type, string Unit);

/// <summary>A buffer, the unit of its material and its capacity in that unit.</summary>
public sealed record FormulaBufferInfo(string Id, string Material, string Unit, double Capacity);

/// <summary>An operation: its asset, phases and the materials it consumes and produces.</summary>
public sealed record FormulaOperationInfo(string Id, string Asset, IReadOnlyList<string> Phases, IReadOnlyList<string> Consumes, IReadOnlyList<string> Produces);

/// <summary>A table column type and unit.</summary>
public sealed record FormulaColumnInfo(ColumnType Type, string? Unit);

/// <summary>A domain or core table: its key column and columns.</summary>
public sealed record FormulaTableInfo(string Name, string Key, IReadOnlyDictionary<string, FormulaColumnInfo> Columns);

/// <summary>A quality check: its parameters' units and the asset of its triggering event when known.</summary>
public sealed record FormulaQualityInfo(string Id, IReadOnlyDictionary<string, string> ParameterUnits, string? Asset);

/// <summary>A demand generator: its material's unit (null for none) and whether it has a due formula.</summary>
public sealed record FormulaDemandInfo(string Id, string? Unit, bool HasDue);

/// <summary>
/// Sections of a design that are not written yet (a staged AI design validates each
/// stage before the later sections exist). A reference into a pending section cannot be
/// checked, so the binder reports it as <c>design.formula.pending_reference</c> and the
/// design loader's partial mode defers it instead of failing the stage.
/// </summary>
[Flags]
public enum FormulaPendingSections
{
    /// <summary>Every section is present: unknown names are errors.</summary>
    None = 0,
    /// <summary><c>signals</c>: <c>signal()</c>, <c>mean()</c> and <c>integral()</c> of an unknown tag.</summary>
    Signals = 1,
    /// <summary><c>tables</c>: <c>lookup()</c>, <c>latest()</c> and <c>rows()</c> of an unknown table.</summary>
    Tables = 2,
    /// <summary><c>stories</c>: <c>story()</c> of an unknown story.</summary>
    Stories = 4,
    /// <summary><c>quality</c>: <c>event.result()</c> of a quality.result event whose check is unknown.</summary>
    Quality = 8,
}

/// <summary>
/// The names a formula may reference, gathered from a design (<see cref="FromDesign"/>)
/// or written by hand in tests. Lookups are case-sensitive, as in the design.
/// </summary>
public sealed class FormulaCatalog
{
    /// <summary>Assets by id.</summary>
    public Dictionary<string, FormulaAssetInfo> Assets { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Signals by tag.</summary>
    public Dictionary<string, FormulaSignalInfo> Signals { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Buffers by id.</summary>
    public Dictionary<string, FormulaBufferInfo> Buffers { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Material units by material id.</summary>
    public Dictionary<string, string> Materials { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Domain and core tables by name.</summary>
    public Dictionary<string, FormulaTableInfo> Tables { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Story ids.</summary>
    public HashSet<string> Stories { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Operations by id.</summary>
    public Dictionary<string, FormulaOperationInfo> Operations { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Quality checks by id.</summary>
    public Dictionary<string, FormulaQualityInfo> Quality { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Demand generators by id.</summary>
    public Dictionary<string, FormulaDemandInfo> Demand { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Failure ids with their asset.</summary>
    public Dictionary<string, string> Failures { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Units declared by the design (opaque: they convert only to themselves).</summary>
    public HashSet<string> DeclaredUnits { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Every unit text the design's fields use; an unknown one may still be written in brackets and is opaque.</summary>
    public HashSet<string> UsedUnitTexts { get; init; } = new(StringComparer.Ordinal);
    /// <summary>Sections not written yet (partial validation of a staged design); empty for a complete design.</summary>
    public FormulaPendingSections Pending { get; init; }

    /// <summary>
    /// The unit of a field (a signal, column, material, KPI or quality parameter). Empty
    /// means none. A text the catalog cannot parse becomes an opaque unit of its own,
    /// so an unusual unit such as "heats" never fails a design; it simply converts only to itself.
    /// </summary>
    public FormulaUnit? FieldUnit(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return FormulaUnits.Parse(text, DeclaredAtom, out _) ?? FormulaUnit.Of(FormulaUnits.Opaque(text));
    }

    /// <summary>
    /// The unit written in brackets in a formula. Built-in and declared units and
    /// compounds of them parse; a unit text the design itself uses elsewhere is accepted
    /// as opaque; anything else is an error with <paramref name="problem"/>.
    /// </summary>
    public FormulaUnit? BracketUnit(string text, out string? problem)
    {
        var unit = FormulaUnits.Parse(text, DeclaredAtom, out problem);
        if (unit is not null) return unit;
        if (UsedUnitTexts.Contains(text))
        {
            problem = null;
            return FormulaUnit.Of(FormulaUnits.Opaque(text));
        }
        return null;
    }

    private FormulaUnitAtom? DeclaredAtom(string symbol) => DeclaredUnits.Contains(symbol) ? FormulaUnits.Opaque(symbol) : null;

    /// <summary>Builds the catalog of a loaded design, including the core tables.</summary>
    public static FormulaCatalog FromDesign(PlantDesign design, FormulaPendingSections pending = FormulaPendingSections.None)
    {
        var catalog = new FormulaCatalog { Pending = pending };
        foreach (var unit in design.Units) catalog.DeclaredUnits.Add(unit.Id);
        foreach (var material in design.Materials) catalog.Materials[material.Id] = material.Unit;
        foreach (var operation in design.Operations)
            catalog.Operations[operation.Id] = new(operation.Id, operation.Asset, operation.Phases.Select(p => p.Id).ToList(),
                operation.Consumes.Select(c => c.Material).ToList(), operation.Produces.Select(p => p.Material).ToList());
        foreach (var asset in design.Assets)
            catalog.Assets[asset.Id] = new(asset.Id, asset.States.ToDictionary(s => s.Id, s => DesignReaders.SnakeCase(s.Category.ToString()), StringComparer.Ordinal),
                asset.Attributes, design.Operations.Where(o => o.Asset == asset.Id).Select(o => o.Id).ToList());
        foreach (var signal in design.Signals) catalog.Signals[signal.Tag] = new(signal.Tag, signal.Type, signal.Unit);
        foreach (var buffer in design.Buffers) catalog.Buffers[buffer.Id] = new(buffer.Id, buffer.Material, catalog.Materials.GetValueOrDefault(buffer.Material, ""), buffer.Capacity);
        foreach (var table in design.Tables.Domain)
            catalog.Tables[table.Name] = new(table.Name, table.Key, table.Columns.ToDictionary(c => c.Name, c => new FormulaColumnInfo(c.Type, c.Unit), StringComparer.Ordinal));
        foreach (var table in DesignCoreTables.All)
            catalog.Tables[table.Name] = new(table.Name, table.Key, table.Columns.ToDictionary(c => c.Name, c => new FormulaColumnInfo(c.Type, null), StringComparer.Ordinal));
        foreach (var story in design.Stories) catalog.Stories.Add(story.Id);
        foreach (var failure in design.Failures) catalog.Failures[failure.Id] = failure.Asset;
        foreach (var demand in design.Demand)
            catalog.Demand[demand.Id] = new(demand.Id, demand.Material is null ? null : catalog.Materials.GetValueOrDefault(demand.Material), demand.Due is not null);
        foreach (var check in design.Quality)
            catalog.Quality[check.Id] = new(check.Id, check.Parameters.ToDictionary(p => p.Name, p => p.Unit, StringComparer.Ordinal), EventAsset(design, check.On));
        foreach (var text in design.Signals.Select(s => s.Unit)
                     .Concat(design.Tables.Domain.SelectMany(t => t.Columns).Select(c => c.Unit ?? ""))
                     .Concat(design.Kpis.Select(k => k.Unit))
                     .Concat(design.Quality.SelectMany(q => q.Parameters).Select(p => p.Unit))
                     .Concat(design.Materials.Select(m => m.Unit)))
            if (!string.IsNullOrWhiteSpace(text)) catalog.UsedUnitTexts.Add(text);
        return catalog;
    }

    /// <summary>
    /// The asset an event belongs to when the pattern determines it: an operation's
    /// asset, the asset of asset.state, a failure's asset, or a quality check's asset.
    /// Lots, demand, stories and timers have no single asset.
    /// </summary>
    public static string? EventAsset(PlantDesign design, DesignEventPattern pattern) => pattern.Kind switch
    {
        "operation.started" or "operation.finished" => design.Operations.FirstOrDefault(o => o.Id == pattern.Target)?.Asset,
        "asset.state" => pattern.Target,
        "failure.detected" or "failure.repaired" => design.Failures.FirstOrDefault(f => f.Id == pattern.Target)?.Asset,
        "quality.result" => design.Quality.FirstOrDefault(q => q.Id == pattern.Target) is { } check && check.On.Kind != "quality.result" ? EventAsset(design, check.On) : null,
        _ => null
    };
}
