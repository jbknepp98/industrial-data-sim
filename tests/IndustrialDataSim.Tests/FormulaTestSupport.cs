using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Tests;

/// <summary>
/// A small hand-written catalog with names from the three proving cases (steel, a data
/// center hall, a biologics suite) and a fake engine context, so formulas can be
/// compiled and evaluated without an engine (Phases 3-5 supply the real one).
/// </summary>
internal static class FormulaTestSupport
{
    private static FormulaAssetInfo Asset(string id, (string State, string Category)[] states, string[] operations, params (string Name, object Value)[] attributes) =>
        new(id, states.ToDictionary(s => s.State, s => s.Category), attributes.ToDictionary(a => a.Name, a => a.Value), operations);

    private static FormulaTableInfo Table(string name, string key, params (string Name, ColumnType Type, string? Unit)[] columns) =>
        new(name, key, columns.ToDictionary(c => c.Name, c => new FormulaColumnInfo(c.Type, c.Unit)));

    public static FormulaCatalog Catalog()
    {
        var catalog = new FormulaCatalog
        {
            Assets =
            {
                ["EAF1"] = Asset("EAF1", [("idle", "idle"), ("melting", "running"), ("down", "down"), ("repair", "maintenance")], ["eaf_heat"], ("tapWeightT", 150d), ("maker", "Danieli")),
                ["LF1"] = Asset("LF1", [("treating", "running"), ("waiting", "starved"), ("down", "down")], []),
                ["CC1"] = Asset("CC1", [("casting", "running"), ("waiting_ladle", "starved"), ("down", "down")], ["cc_cast"], ("strands", 2d)),
                ["CRAH1"] = Asset("CRAH1", [("cooling", "running"), ("standby", "standby"), ("down", "down")], []),
                ["PDU1"] = Asset("PDU1", [("energized", "running"), ("down", "down")], []),
                ["BR1"] = Asset("BR1", [("culture", "running"), ("idle", "idle"), ("down", "down")], ["br_culture"]),
            },
            Operations =
            {
                ["eaf_heat"] = new("eaf_heat", "EAF1", ["charge", "bore_in", "meltdown", "refine", "tap"], ["scrap", "oxygen"], ["liquid_steel"]),
                ["cc_cast"] = new("cc_cast", "CC1", [], ["liquid_steel"], ["slab"]),
                ["br_culture"] = new("br_culture", "BR1", ["inoculation", "growth", "harvest"], ["media"], ["harvest"]),
            },
            Signals =
            {
                ["Melt.EAF1.PowerMW"] = new("Melt.EAF1.PowerMW", SignalType.Number, "MW"),
                ["Melt.EAF1.TapTempC"] = new("Melt.EAF1.TapTempC", SignalType.Number, "degC"),
                ["Melt.EAF1.ElectrodeCurrentKA"] = new("Melt.EAF1.ElectrodeCurrentKA", SignalType.Number, "kA"),
                ["Melt.EAF1.State"] = new("Melt.EAF1.State", SignalType.Text, ""),
                ["Melt.EAF1.DoorOpen"] = new("Melt.EAF1.DoorOpen", SignalType.Boolean, ""),
                ["Melt.EAF1.HeatCount"] = new("Melt.EAF1.HeatCount", SignalType.Integer, ""),
                ["Cast.CC1.CastSpeedMpm"] = new("Cast.CC1.CastSpeedMpm", SignalType.Number, "m/min"),
                ["Cast.CC1.MoldWaterDeltaC"] = new("Cast.CC1.MoldWaterDeltaC", SignalType.Number, "degC"),
                ["Hall.IT.LoadKW"] = new("Hall.IT.LoadKW", SignalType.Number, "kW"),
                ["Hall.CRAH1.SupplyTempC"] = new("Hall.CRAH1.SupplyTempC", SignalType.Number, "degC"),
                ["Hall.PDU1.LoadKW"] = new("Hall.PDU1.LoadKW", SignalType.Number, "kW"),
                ["Suite.BR1.VCD"] = new("Suite.BR1.VCD", SignalType.Number, "cells/mL"),
                ["Suite.BR1.DOPct"] = new("Suite.BR1.DOPct", SignalType.Number, "%"),
                ["Suite.BR1.pH"] = new("Suite.BR1.pH", SignalType.Number, "pH"),
            },
            Buffers =
            {
                ["ladle_queue"] = new("ladle_queue", "liquid_steel", "t", 450),
                ["tap_ladles"] = new("tap_ladles", "liquid_steel", "t", 300),
            },
            Materials = { ["scrap"] = "t", ["oxygen"] = "Nm3", ["liquid_steel"] = "t", ["slab"] = "t", ["coil"] = "t", ["media"] = "L", ["harvest"] = "L" },
            DeclaredUnits = { "Nm3" },
            Tables =
            {
                ["heats"] = Table("heats", "heat_id", ("heat_id", ColumnType.Text, null), ("energy_mwh", ColumnType.Number, "MWh"), ("power_on_minutes", ColumnType.Number, "min"),
                    ("tap_temp_c", ColumnType.Number, "degC"), ("tapped_utc", ColumnType.Timestamp, null), ("grade", ColumnType.Text, null), ("strand", ColumnType.Integer, null)),
                ["rolling_schedule"] = Table("rolling_schedule", "round_id", ("round_id", ColumnType.Text, null), ("width_mm", ColumnType.Number, "mm"), ("gauge_mm", ColumnType.Number, "mm"), ("grade", ColumnType.Text, null)),
                ["customer_orders"] = Table("customer_orders", "order_id", ("order_id", ColumnType.Text, null), ("status", ColumnType.Text, null), ("due_utc", ColumnType.Timestamp, null),
                    ("rolled_t", ColumnType.Number, "t"), ("quantity_t", ColumnType.Number, "t")),
                ["change_tickets"] = Table("change_tickets", "ticket_id", ("ticket_id", ColumnType.Text, null), ("summary", ColumnType.Text, null), ("scheduled_utc", ColumnType.Timestamp, null)),
                ["batch_records"] = Table("batch_records", "batch_id", ("batch_id", ColumnType.Text, null), ("titer_g_l", ColumnType.Number, "g/L"), ("harvest_volume_l", ColumnType.Number, "L")),
                ["deviations"] = Table("deviations", "deviation_id", ("deviation_id", ColumnType.Text, null), ("description", ColumnType.Text, null)),
                ["batches_by_number"] = Table("batches_by_number", "batch_no", ("batch_no", ColumnType.Integer, null), ("grade", ColumnType.Text, null)),
            },
            Stories = { "f3_bearing" },
            Failures = { ["eaf_arm_hydraulics"] = "EAF1", ["crah1_fan"] = "CRAH1" },
            Quality = { ["br_ph"] = new("br_ph", new Dictionary<string, string> { ["pH"] = "pH" }, "BR1") },
            Demand = { ["customer_orders"] = new("customer_orders", "t", true) },
        };
        foreach (var unit in new[] { "MW", "degC", "kA", "m/min", "kW", "cells/mL", "%", "pH", "MWh", "min", "mm", "t", "g/L", "L", "heats", "Nm3" })
            catalog.UsedUnitTexts.Add(unit);
        return catalog;
    }

    public static readonly FormulaCatalog Shared = Catalog();

    public static FormulaScope AssetScope(string asset, string? operation = null) => new(Shared, "a test asset field")
    {
        Allowed = FormulaReferences.Self | FormulaReferences.Operation | FormulaReferences.Failure | FormulaReferences.WorkOrder,
        SelfAsset = asset,
        Operation = operation
    };

    public static FormulaScope SiteScope { get; } = new(Shared, "a site signal formula");

    public static FormulaScope KpiScope { get; } = new(Shared, "a KPI") { Allowed = FormulaReferences.Kpi | FormulaReferences.SignalHistory };

    public static DesignEventPattern Pattern(string text)
    {
        int colon = text.IndexOf(':');
        string kind = text[..colon], rest = text[(colon + 1)..];
        if (kind == "timer") return new(text, kind, null, null, TimeSpan.FromHours(1));
        if (kind == "asset.state") { var parts = rest.Split(':'); return new(text, kind, parts[0], parts[1], null); }
        if (kind == "story") { var parts = rest.Split('.'); return new(text, kind, parts[0], parts[1], null); }
        return new(text, kind, rest, null, null);
    }

    /// <summary>A rule or quality scope: event always, the event's asset when the pattern names an operation or quality check.</summary>
    public static FormulaScope EventScope(string pattern, string? rowTable = null)
    {
        var parsed = Pattern(pattern);
        string? asset = parsed.Kind switch
        {
            "operation.started" or "operation.finished" => Shared.Operations[parsed.Target!].Asset,
            "quality.result" => Shared.Quality[parsed.Target!].Asset,
            _ => null
        };
        var allowed = FormulaReferences.Event | FormulaReferences.SignalHistory | (rowTable is null ? 0 : FormulaReferences.Row | FormulaReferences.Ids);
        if (asset is not null) allowed |= FormulaReferences.Self | FormulaReferences.Operation | FormulaReferences.Failure | FormulaReferences.WorkOrder;
        return new FormulaScope(Shared, rowTable is null ? "a quality check" : "a rule") { Allowed = allowed, SelfAsset = asset, Event = parsed, RowTable = rowTable };
    }

    public static FormulaCompileResult Compile(string text, IFormulaScope? scope = null, FormulaExpectation? expected = null) =>
        FormulaCompiler.Compile(text, "$.test", "test", scope ?? AssetScope("EAF1", null), expected ?? new FormulaExpectation(null, null, false, false, "the test field"));

    public static CompiledFormula Compiled(string text, IFormulaScope? scope = null, FormulaExpectation? expected = null)
    {
        var result = Compile(text, scope, expected);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => $"{e.Code} col {e.Column}: {e.Message}")));
        return result.Formula!;
    }

    public static FormulaDiagnostic Failure(string text, IFormulaScope? scope = null, FormulaExpectation? expected = null)
    {
        var result = Compile(text, scope, expected);
        Assert.False(result.Succeeded, "The formula compiled but should not have.");
        Assert.NotEmpty(result.Errors);
        return result.Errors[0];
    }
}

/// <summary>A fake engine: every value a formula can read is a settable dictionary entry.</summary>
internal sealed class FakeFormulaContext : IFormulaContext
{
    public ulong Seed { get; set; } = 42;
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-11-23T12:00:00Z");
    public DateTimeOffset Start { get; set; } = DateTimeOffset.Parse("2026-10-24T12:00:00Z");
    public long? Bucket { get; set; }
    public long RandomBucket => Bucket ?? Now.UtcTicks;
    public string Instance { get; set; } = "";
    public FormulaStateStore State { get; set; } = new();

    public Dictionary<string, string> States { get; } = new() { ["EAF1"] = "melting", ["CC1"] = "casting", ["LF1"] = "treating", ["CRAH1"] = "cooling", ["PDU1"] = "energized", ["BR1"] = "culture" };
    public Dictionary<string, TimeSpan> InState { get; } = new();
    public Dictionary<string, FormulaValue> Signals { get; } = new();
    public Dictionary<string, FormulaValue> PreviousSignals { get; } = new();
    public Dictionary<string, double> Buffers { get; } = new() { ["ladle_queue"] = 225, ["tap_ladles"] = 150 };
    public Dictionary<string, FormulaOperationStatus> Operations { get; } = new();
    public Dictionary<string, FormulaFailureStatus> Failures { get; } = new();
    public Dictionary<string, FormulaWorkOrderStatus> WorkOrders { get; } = new();
    public Dictionary<string, FormulaStoryStatus> Stories { get; } = new();
    public Dictionary<string, FormulaValue> Event { get; } = new();
    public Dictionary<string, FormulaValue> RowValues { get; } = new();
    public Dictionary<(string Table, string Column), FormulaValue> LatestValues { get; } = new();
    public Dictionary<(string Table, string Key, string Column), FormulaValue> Rows { get; } = new();
    public Dictionary<string, double> Means { get; } = new();
    public Dictionary<string, double> Integrals { get; } = new();
    public Dictionary<(FormulaAggregate, string), double> Aggregates { get; } = new();
    private readonly Dictionary<string, int> ids = new();

    public string AssetState(string asset) => States.GetValueOrDefault(asset, "");
    public TimeSpan TimeInState(string asset) => InState.GetValueOrDefault(asset, TimeSpan.FromMinutes(10));
    public FormulaValue Signal(string tag) => Signals.TryGetValue(tag, out var value) ? value : FormulaValue.Fail("no value");
    public FormulaValue? PreviousSignal(string tag) => PreviousSignals.TryGetValue(tag, out var value) ? value : null;
    public double BufferLevel(string buffer) => Buffers.GetValueOrDefault(buffer);
    public FormulaOperationStatus Operation(string asset) => Operations.GetValueOrDefault(asset, FormulaOperationStatus.Idle);
    public FormulaFailureStatus Failure(string asset, string? failure) => Failures.GetValueOrDefault(asset, new FormulaFailureStatus(false, "", 0));
    public FormulaWorkOrderStatus WorkOrder(string asset) => WorkOrders.GetValueOrDefault(asset, new FormulaWorkOrderStatus(false, false, false));
    public FormulaStoryStatus Story(string story) => Stories.GetValueOrDefault(story, new FormulaStoryStatus(false, 0));
    public FormulaValue EventField(string field, string? argument) =>
        Event.TryGetValue(argument is null ? field : $"{field}({argument})", out var value) ? value : FormulaValue.Fail("no event field");
    public FormulaValue Row(string column) => RowValues.TryGetValue(column, out var value) ? value : FormulaValue.Fail("no row value");
    public FormulaValue? Lookup(string table, FormulaValue key, string column) => Rows.TryGetValue((table, key.ToString(), column), out var value) ? value : null;
    public FormulaValue? Latest(string table, string column) => LatestValues.TryGetValue((table, column), out var value) ? value : null;
    public string NextId(string prefix)
    {
        ids[prefix] = ids.GetValueOrDefault(prefix) + 1;
        return FormattableString.Invariant($"{prefix}{ids[prefix]:000000}");
    }
    public double? SignalMean(string tag, TimeSpan window) => Means.TryGetValue(tag, out var value) ? value : null;
    public double? SignalIntegral(string tag, TimeSpan window) => Integrals.TryGetValue(tag, out var value) ? value * window.TotalHours : null;
    public double? Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window) =>
        Aggregates.TryGetValue((aggregate, target), out var value) ? value : null;

    /// <summary>An operation status with only the fields a test cares about.</summary>
    public static FormulaOperationStatus Running(string operation, string phase = "", double progress = 0, TimeSpan? elapsed = null, double phaseProgress = 0,
        TimeSpan? phaseElapsed = null, bool done = false, IReadOnlyDictionary<string, double>? consumed = null) =>
        new(operation, true, done, elapsed ?? TimeSpan.Zero, progress, phase, phaseElapsed ?? TimeSpan.Zero, phaseProgress, "", "H000001",
            consumed ?? new Dictionary<string, double>(), new Dictionary<string, double>());
}
