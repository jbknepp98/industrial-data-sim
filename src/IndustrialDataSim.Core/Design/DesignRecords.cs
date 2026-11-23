using System.Globalization;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// One row a rule wrote: when, which rule, the table and key, insert or update, and the
/// event that triggered it (its family, the id it is about and the detail).
/// </summary>
public sealed record DesignRuleWrite(DateTimeOffset Utc, string Rule, string Table, string Key, string Operation, string EventKind, string EventTarget, string? EventDetail);

// Rules: how events become rows of the plant's own (domain) tables.
//
// Every occurrence the engine emits (operation.started|finished, asset.state,
// failure.detected|repaired, lot.created, demand, quality.result, story, timer) is
// matched against the rules in declaration order, at the instant it happens; then the
// quality checks that listen to it run (DesignQuality.cs). A rule:
//   insert  evaluates `when` (if any), then the key; a key that already exists is the
//           design error design.rule.duplicate_key (reported once per rule, the row is
//           not written); otherwise every column starts empty, the key column gets the
//           key and each `set` formula its column.
//   update  evaluates the key and finds the row; `when` and `set` read the row's values
//           before the change as row.*. A key that names no row is design.rule.missing_row
//           (unless `when` is false). A key formula that itself reads row.* makes the
//           rule visit every row of the table, in the order rows were first written,
//           updating those for which `when` holds (late orders, for example).
// Only columns whose formula succeeded are written; rows go to the change log like every
// engine row, so the store applies them unchanged. Random draws of a rule are keyed by
// the rule's own firing count (and the row for a visiting update), never by order.
// Timers (timer:<period>) fire at the plant start plus whole multiples of the period.
internal sealed partial class DesignSimulation
{
    /// <summary>How many times each rule fired (keys its random draws; saved in snapshots).</summary>
    private readonly Dictionary<string, long> ruleFired = new(StringComparer.Ordinal);
    private readonly List<DesignRuleWrite> ruleWrites = [];
    /// <summary>The row a rule's formulas read as row.* (its values before the change), or null.</summary>
    private Dictionary<string, object?>? currentRow;

    /// <summary>Queues the first firing of every distinct timer period used by rules and quality checks.</summary>
    private void ScheduleTimers()
    {
        foreach (var every in TimerPeriods())
            At(design.StartUtc + every, new DesignEvent(DesignEventKind.PatternTimer, Target: every.Ticks.ToString(CultureInfo.InvariantCulture)));
    }

    private IEnumerable<TimeSpan> TimerPeriods() =>
        design.Rules.Select(r => r.On).Concat(design.Quality.Select(q => q.On))
            .Where(p => p.Kind == "timer" && p.Every is not null).Select(p => p.Every!.Value).Distinct().Order();

    /// <summary>A timer period elapsed: emit it and queue the next one.</summary>
    private void TimerDue(string period)
    {
        var every = TimeSpan.FromTicks(long.Parse(period, CultureInfo.InvariantCulture));
        Emit("timer", period, null, []);
        At(now + every, new DesignEvent(DesignEventKind.PatternTimer, Target: period));
    }

    /// <summary>True when an occurrence fits a rule's or check's pattern.</summary>
    private static bool Matches(DesignEventPattern pattern, string kind, string target, string? detail)
    {
        if (pattern.Kind != kind) return false;
        if (kind == "timer") return pattern.Every is { } every && every.Ticks.ToString(CultureInfo.InvariantCulture) == target;
        return pattern.Target == target && (pattern.Detail is null || pattern.Detail == detail);
    }

    /// <summary>Runs every rule that listens to an occurrence, in declaration order.</summary>
    private void DispatchRules(string kind, string target, string? detail, Dictionary<string, object?> fields)
    {
        for (int i = 0; i < design.Rules.Count; i++)
        {
            var rule = design.Rules[i];
            if (Matches(rule.On, kind, target, detail)) ApplyRule(i, rule, fields, kind, target, detail);
        }
    }

    private void ApplyRule(int index, DesignRule rule, Dictionary<string, object?> fields, string kind, string target, string? detail)
    {
        long fired = ruleFired[rule.Id] = ruleFired.GetValueOrDefault(rule.Id) + 1;
        string instance = fired.ToString(CultureInfo.InvariantCulture);
        string path = FormattableString.Invariant($"$.rules[{index}]");
        var savedEvent = currentEvent;
        var savedRow = currentRow;
        currentEvent = fields;
        try
        {
            var (keyColumn, columns) = TableColumns(rule.Table);
            if (rule.Action == RuleAction.Insert)
            {
                currentRow = null;
                if (rule.When is { } when && !EvaluateCondition(when, now.UtcTicks, instance)) return;
                if (KeyText(Evaluate(rule.Key, now.UtcTicks, instance)) is not { Length: > 0 } key)
                {
                    ReportRule("design.rule.empty_key", path, "The rule's key formula gave no key (empty, or it failed). Make the key formula always give a value, or add a when condition that skips such events.");
                    return;
                }
                if (CurrentRow(rule.Table, key) is not null)
                {
                    ReportRule("design.rule.duplicate_key", path, $"The rule inserted a row into {rule.Table} with a key that already exists; the row was not written. Use a key that is unique per event (for example event.lot or id(\"X\")), or make the rule an update.");
                    return;
                }
                var row = columns.ToDictionary(c => c.Name, _ => (object?)null, StringComparer.Ordinal);
                row[keyColumn] = columns.First(c => c.Name == keyColumn).Type == ColumnType.Integer && long.TryParse(key, CultureInfo.InvariantCulture, out long number) ? number : key;
                foreach (var (column, formula) in rule.Set)
                    if (column != keyColumn || row[column] is null)
                        row[column] = ColumnValue(Evaluate(formula, now.UtcTicks, instance), columns.First(c => c.Name == column).Type);
                Record(rule.Table, key, "insert", row);
                ruleWrites.Add(new DesignRuleWrite(now, rule.Id, rule.Table, key, "insert", kind, target, detail));
                return;
            }
            if (formulas.Get(rule.Key).ReadsRow)
            {
                // The key reads the row: visit every row, updating those for which `when` holds.
                if (!tables.TryGetValue(rule.Table, out var history)) return;
                foreach (string key in history.Order.ToList())
                {
                    currentRow = CurrentRow(rule.Table, key);
                    string rowInstance = instance + ":" + key;
                    if (rule.When is { } when && !EvaluateCondition(when, now.UtcTicks, rowInstance)) continue;
                    UpdateRow(rule, key, columns, rowInstance, kind, target, detail);
                }
                return;
            }
            currentRow = null;
            string? updateKey = KeyText(Evaluate(rule.Key, now.UtcTicks, instance));
            currentRow = updateKey is null ? null : CurrentRow(rule.Table, updateKey);
            if (rule.When is { } condition && !EvaluateCondition(condition, now.UtcTicks, instance)) return;
            if (currentRow is null || updateKey is null)
            {
                ReportRule("design.rule.missing_row", path, $"The rule updated a row of {rule.Table} that does not exist (or its key formula failed); nothing was written. Make sure an insert rule writes the row first, or add a when condition that skips such events (for example event.inputLot != '').");
                return;
            }
            UpdateRow(rule, updateKey, columns, instance, kind, target, detail);
        }
        finally
        {
            currentEvent = savedEvent;
            currentRow = savedRow;
        }
    }

    private void UpdateRow(DesignRule rule, string key, IReadOnlyList<(string Name, ColumnType Type)> columns, string instance, string kind, string target, string? detail)
    {
        var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (column, formula) in rule.Set)
            if (Evaluate(formula, now.UtcTicks, instance) is { } value)
                changes[column] = ColumnValue(value, columns.First(c => c.Name == column).Type);
        if (changes.Count == 0) return;
        Record(rule.Table, key, "update", changes);
        ruleWrites.Add(new DesignRuleWrite(now, rule.Id, rule.Table, key, "update", kind, target, detail));
    }

    /// <summary>Records a rule's design error once per rule and code (the preview lists them).</summary>
    private void ReportRule(string code, string path, string message) => ReportOnce(code, path, message);

    FormulaValue IFormulaContext.Row(string column) =>
        currentRow is null ? FormulaValue.Fail("No table row in this context.")
            : ToFormulaValue(currentRow.GetValueOrDefault(column)) ?? FormulaValue.Fail($"The row's {column} is empty.");

    FormulaValue? IFormulaContext.Lookup(string table, FormulaValue key, string column) =>
        KeyText(key) is { } text && CurrentRow(table, text) is { } row ? ToFormulaValue(row.GetValueOrDefault(column)) : null;
}
