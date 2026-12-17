using System.Globalization;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// One quality result: the check, its sequence number, when, the lot and asset of the
/// triggering event, each parameter's value, whether all were within limits, the hold row
/// it opened (if it failed and the check has onFail) and the story event that forced it to fail.
/// </summary>
public sealed record DesignQualityResult(string Check, long Sequence, DateTimeOffset Utc, string Lot, string Asset, bool Passed,
    IReadOnlyDictionary<string, double> Values, string? HoldKey, string? Story)
{
    /// <summary>The occurrence of the recurring story whose hold forced this result (1, 2, ...); 0 otherwise.</summary>
    public int StoryOccurrence { get; init; }
}

// Quality checks.
//
// A check listens to an event pattern like a rule and samples every sampleEvery-th
// event (the n-th, 2n-th ...). Each parameter's value formula is evaluated with event.*
// of the triggering event (random draws keyed by the check's own result number); the
// result passes when every value is within [low, high]. A story `hold` event arms a
// forced failure: the next result of a check triggered by the story's target (an
// operation, the material of a lot, or an asset) gets the named parameter (default the
// first) at the given value (default a quarter of the limit span above high).
//
// A failed result with onFail opens a hold: a row in the hold table (see HoldColumns for
// the columns the engine fills when the table has them), the lot's core `lots` row goes
// on_hold, and after the release formula's duration the hold is released with the
// check's disposition. Then the result is emitted as quality.result:<check> for rules
// (event.check, lot, asset, passed and result("parameter")).
internal sealed partial class DesignSimulation
{
    private readonly Dictionary<string, QualityState> qualityStates = new(StringComparer.Ordinal);
    private readonly List<DesignQualityResult> qualityResults = [];
    /// <summary>Forced failures armed by story hold events, in arming order.</summary>
    private List<PendingHold> pendingHolds = [];
    /// <summary>Holds not yet released, by hold key.</summary>
    private Dictionary<string, OpenHold> openHolds = new(StringComparer.Ordinal);

    /// <summary>Hold-table columns the engine fills when the table has them (lower case names), in the order looked for.</summary>
    internal static readonly string[] HoldLotColumns = ["lot_id", "lot", "batch_id", "heat_id"],
        HoldCheckColumns = ["check_id", "check_name"], HoldParameterColumns = ["parameter"], HoldReasonColumns = ["reason", "description"],
        HoldValueColumns = ["result_value", "measured_value"], HoldOpenedColumns = ["held_utc", "opened_utc", "created_utc", "detected_utc"],
        HoldClosedColumns = ["released_utc", "closed_utc"], HoldAssetColumns = ["asset_id"], HoldStatusColumns = ["status"],
        HoldDispositionColumns = ["disposition"];

    /// <summary>Every column name the engine can fill in a hold table, for the loader's check.</summary>
    internal static IEnumerable<string> HoldColumns => HoldLotColumns.Concat(HoldCheckColumns).Concat(HoldParameterColumns).Concat(HoldReasonColumns)
        .Concat(HoldValueColumns).Concat(HoldOpenedColumns).Concat(HoldClosedColumns).Concat(HoldAssetColumns).Concat(HoldStatusColumns).Concat(HoldDispositionColumns);

    private QualityState QualityStateOf(string check)
    {
        if (!qualityStates.TryGetValue(check, out var state)) qualityStates[check] = state = new QualityState { Check = check };
        return state;
    }

    /// <summary>Runs every check that listens to an occurrence, in declaration order.</summary>
    private void RunQuality(string kind, string target, string? detail, Dictionary<string, object?> fields)
    {
        for (int i = 0; i < design.Quality.Count; i++)
        {
            var check = design.Quality[i];
            if (!Matches(check.On, kind, target, detail)) continue;
            var state = QualityStateOf(check.Id);
            state.Seen++;
            if (state.Seen % check.SampleEvery != 0) continue;
            TakeSample(check, state, fields);
        }
    }

    private void TakeSample(DesignQuality check, QualityState state, Dictionary<string, object?> fields)
    {
        long sequence = ++state.Results;
        string instance = sequence.ToString(CultureInfo.InvariantCulture);
        string Text(string name) => fields.TryGetValue(name, out var value) && value is string text ? text : "";
        string lot = Text("lot").Length > 0 ? Text("lot") : Text("inputLot");
        string asset = Text("asset");
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        var savedEvent = currentEvent;
        var savedRow = currentRow;
        currentEvent = fields;
        currentRow = null;
        try
        {
            foreach (var parameter in check.Parameters)
                values[parameter.Name] = Evaluate(parameter.Value, now.UtcTicks, instance) is { Kind: FormulaValueKind.Number } value && double.IsFinite(value.Number)
                    ? value.Number : parameter.Target;
        }
        finally
        {
            currentEvent = savedEvent;
            currentRow = savedRow;
        }

        string? forcedBy = null;
        int forcedOccurrence = 0;
        int armed = pendingHolds.FindIndex(h => h.Fits(fields));
        if (armed >= 0)
        {
            var hold = pendingHolds[armed];
            pendingHolds.RemoveAt(armed);
            var parameter = check.Parameters.FirstOrDefault(p => p.Name == hold.Parameter) ?? check.Parameters[0];
            values[parameter.Name] = hold.Value ?? parameter.High + 0.25 * (parameter.High - parameter.Low);
            forcedBy = hold.Story + "." + hold.Event;
            forcedOccurrence = hold.Occurrence;
        }
        var failing = check.Parameters.Where(p => values[p.Name] < p.Low || values[p.Name] > p.High).ToList();
        bool passed = failing.Count == 0;
        string? holdKey = !passed && check.OnFail is { } fail ? OpenHold(check, fail, failing[0], values[failing[0].Name], lot, asset, instance) : null;
        qualityResults.Add(new DesignQualityResult(check.Id, sequence, now, lot, asset, passed, values, holdKey, forcedBy) { StoryOccurrence = forcedOccurrence });
        Emit("quality.result", check.Id, null, new()
        {
            ["check"] = check.Id, ["lot"] = lot, ["asset"] = asset, ["passed"] = passed,
            ["result"] = (IReadOnlyDictionary<string, double>)new Dictionary<string, double>(values, StringComparer.Ordinal)
        });
    }

    /// <summary>Writes the hold row, puts the lot on hold and queues the release. Returns the hold key.</summary>
    private string OpenHold(DesignQuality check, DesignQualityFail fail, DesignQualityParameter parameter, double value, string lot, string asset, string instance)
    {
        var table = design.Tables.Domain.First(t => t.Name == fail.HoldTable);
        var keyColumn = table.Columns.First(c => c.Name == table.Key);
        // Hold keys share id()'s counters, so rules that also write this table with id("DEV") never collide: deviations -> DEV000001, quality_holds -> QH000001.
        string prefix = HoldPrefix(table.Name);
        string key = formulaIds.Next(prefix);
        object keyValue = keyColumn.Type == ColumnType.Integer ? (object)(long)formulaIds.Counters[prefix] : key;
        if (keyColumn.Type == ColumnType.Integer) key = ((long)keyValue).ToString(CultureInfo.InvariantCulture);
        var row = table.Columns.ToDictionary(c => c.Name, _ => (object?)null, StringComparer.Ordinal);
        row[table.Key] = keyValue;
        void Fill(string[] names, ColumnType type, object? fillValue)
        {
            if (table.Columns.FirstOrDefault(c => names.Contains(c.Name) && c.Name != table.Key && c.Type == type) is { } column && row[column.Name] is null)
                row[column.Name] = fillValue;
        }
        Fill(HoldLotColumns, ColumnType.Text, lot);
        Fill(HoldCheckColumns, ColumnType.Text, check.Id);
        Fill(HoldParameterColumns, ColumnType.Text, parameter.Name);
        Fill(HoldReasonColumns, ColumnType.Text, FormattableString.Invariant(
            $"{check.Name}: {parameter.Name} {value:0.####} {parameter.Unit} outside {parameter.Low:0.####} to {parameter.High:0.####}").Replace("  ", " "));
        Fill(HoldValueColumns, ColumnType.Number, Math.Round(value, 6));
        Fill(HoldOpenedColumns, ColumnType.Timestamp, now);
        Fill(HoldAssetColumns, ColumnType.Text, asset);
        Fill(HoldStatusColumns, ColumnType.Text, "on_hold");
        Record(table.Name, key, "insert", row);
        if (lot.Length > 0 && CurrentRow("lots", lot) is not null) Record("lots", lot, "update", new() { ["status"] = "on_hold" });
        double minutes = Math.Max(1, EvaluateMinutes(fail.Release, now.UtcTicks, instance, 240));
        openHolds[key] = new OpenHold { Key = key, Table = table.Name, Lot = lot, Disposition = fail.Disposition };
        At(now + TimeSpan.FromMinutes(minutes), new DesignEvent(DesignEventKind.HoldRelease, Target: key));
        return key;
    }

    /// <summary>The key prefix of a hold table: the initials of a multi-word name (quality_holds: QH), else its first three letters (deviations: DEV).</summary>
    internal static string HoldPrefix(string table)
    {
        var words = table.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return (words.Length > 1 ? string.Concat(words.Select(w => w[0])) : table[..Math.Min(3, table.Length)]).ToUpperInvariant();
    }

    /// <summary>A hold's release time has come: close the row with the disposition and release the lot.</summary>
    private void ReleaseHold(string key)
    {
        if (!openHolds.Remove(key, out var hold)) return;
        var table = design.Tables.Domain.First(t => t.Name == hold.Table);
        var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
        void Set(string[] names, ColumnType type, object value)
        {
            if (table.Columns.FirstOrDefault(c => names.Contains(c.Name) && c.Name != table.Key && c.Type == type) is { } column) changes[column.Name] = value;
        }
        Set(HoldClosedColumns, ColumnType.Timestamp, now);
        Set(HoldDispositionColumns, ColumnType.Text, hold.Disposition);
        Set(HoldStatusColumns, ColumnType.Text, "released");
        if (changes.Count > 0) Record(table.Name, key, "update", changes);
        if (hold.Lot.Length > 0 && CurrentRow("lots", hold.Lot) is not null) Record("lots", hold.Lot, "update", new() { ["status"] = "released" });
    }
}

/// <summary>A check's counters: events seen and results taken (saved in snapshots).</summary>
internal sealed class QualityState
{
    public string Check { get; set; } = "";
    public long Seen { get; set; }
    public long Results { get; set; }
}

/// <summary>A forced failure armed by a story hold event (saved in snapshots).</summary>
internal sealed class PendingHold
{
    public string Story { get; set; } = "";
    public string Event { get; set; } = "";
    /// <summary>The occurrence of a recurring story that armed it; 0 for a one-time story (and in snapshots written before recurring stories).</summary>
    public int Occurrence { get; set; }
    /// <summary>An operation, material or asset id; the next result of an event about it fails.</summary>
    public string Target { get; set; } = "";
    public string? Parameter { get; set; }
    public double? Value { get; set; }

    public bool Fits(Dictionary<string, object?> fields) =>
        new[] { "operation", "material", "asset" }.Any(name => fields.TryGetValue(name, out var value) && value is string text && text == Target);
}

/// <summary>A hold waiting for its release (saved in snapshots).</summary>
internal sealed class OpenHold
{
    public string Key { get; set; } = "";
    public string Table { get; set; } = "";
    public string Lot { get; set; } = "";
    public string Disposition { get; set; } = "";
}
