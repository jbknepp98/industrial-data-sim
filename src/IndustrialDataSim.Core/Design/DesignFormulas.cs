using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Validation;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// Every formula of a loaded design, compiled, by JSON path. Signals are also listed in
/// an evaluation order where each signal comes after the signals it reads at the same
/// instant (the loader rejects cycles, so the order always exists).
/// </summary>
public sealed class DesignFormulaSet
{
    internal DesignFormulaSet(IReadOnlyDictionary<string, CompiledFormula> byPath, IReadOnlyList<string> signalOrder)
    {
        ByPath = byPath;
        SignalOrder = signalOrder;
    }

    /// <summary>Compiled formulas by the JSON path of their field (<see cref="FormulaText.Path"/>).</summary>
    public IReadOnlyDictionary<string, CompiledFormula> ByPath { get; }

    /// <summary>Signal tags, each after the tags its formula reads at the same instant.</summary>
    public IReadOnlyList<string> SignalOrder { get; }

    /// <summary>The compiled form of a formula field.</summary>
    public CompiledFormula Get(FormulaText formula) => ByPath[formula.Path];
}

/// <summary>
/// The loader hook (Phase 2): after the structural checks pass, compiles every formula
/// of the design with the scope of its field (what it may reference, the kind and unit
/// it must produce) and reports <c>design.formula.*</c> errors at the field's JSON path
/// with the column inside the formula. Then checks that signals do not read each other
/// in a cycle at the same instant.
/// </summary>
internal static class DesignFormulas
{
    private const int MaximumCycleReports = 10;

    /// <param name="pending">
    /// Sections a staged design has not written yet (partial validation): references
    /// into them are reported as <c>design.formula.pending_reference</c>, and formulas whose
    /// expected unit comes from a missing table or signal are not compiled yet.
    /// </param>
    public static DesignFormulaSet Compile(PlantDesign design, ValidationErrors errors, FormulaPendingSections pending = FormulaPendingSections.None)
    {
        var catalog = FormulaCatalog.FromDesign(design, pending);
        var compiled = new Dictionary<string, CompiledFormula>(StringComparer.Ordinal);

        void Add(FormulaText formula, IFormulaScope scope, FormulaExpectation expected, string? identity = null)
        {
            var result = FormulaCompiler.Compile(formula.Text, formula.Path, identity ?? formula.Path, scope, expected);
            if (result.Formula is { } ok) compiled[formula.Path] = ok;
            foreach (var diagnostic in result.Errors) errors.Add(diagnostic.ToValidationError());
        }

        // An asset's own fields may read self, op (its operation), failure and workOrder.
        FormulaScope AssetScope(string asset, string description) => new(catalog, description)
        {
            Allowed = FormulaReferences.Self | FormulaReferences.Operation | FormulaReferences.Failure | FormulaReferences.WorkOrder,
            SelfAsset = asset
        };

        // Identities (the key of random draws and formula state) are built from ids
        // (asset:, operation:, demand:, failure:, preventive:, rule:, signal:, quality:,
        // kpi:), so adding an asset, failure mode, rule or check before another one never
        // changes the other's draws.
        foreach (var asset in design.Assets)
            for (int i = 0; i < asset.Transitions.Count; i++)
            {
                var transition = asset.Transitions[i];
                var scope = AssetScope(asset.Id, "a transition");
                string identity = $"asset:{asset.Id}.transitions[{i}]";
                if (transition.When is { } when) Add(when, scope, FormulaExpectation.Condition("a transition condition (when)"), identity + ".when");
                if (transition.After is { } after) Add(after, scope, FormulaExpectation.DurationOf("a transition delay (after)"), identity + ".after");
            }

        foreach (var operation in design.Operations)
        {
            var scope = AssetScope(operation.Asset, "an operation") with { Operation = operation.Id };
            string Unit(string material) => catalog.Materials.GetValueOrDefault(material, "");
            string identity = "operation:" + operation.Id;
            // A continuous rate is in its first consumed (else produced) material per hour;
            // each flow is then an amount per unit of that rate (a yield such as 0.985).
            string rateUnit = Unit(operation.Consumes.Concat(operation.Produces).First().Material);
            foreach (var (flows, name) in new[] { (operation.Consumes, "consumes"), (operation.Produces, "produces") })
                for (int i = 0; i < flows.Count; i++)
                {
                    var flow = flows[i];
                    string unit = operation.Mode == OperationMode.Continuous ? $"{Unit(flow.Material)}/{rateUnit}" : Unit(flow.Material);
                    Add(flow.Quantity, scope, FormulaExpectation.NumberIn(unit, operation.Mode == OperationMode.Continuous ? "a flow per unit of rate" : "a flow quantity"),
                        $"{identity}.{name}[{i}].quantity");
                }
            if (operation.Duration is { } duration) Add(duration, scope, FormulaExpectation.DurationOf("a batch duration"), identity + ".duration");
            if (operation.Cycle is { } cycle) Add(cycle, scope, FormulaExpectation.DurationOf("a cycle time"), identity + ".cycle");
            if (operation.Rate is { } rate)
                Add(rate, scope, FormulaExpectation.NumberIn(rateUnit.Length == 0 ? "1/h" : rateUnit + "/h", "a continuous rate (per hour)"), identity + ".rate");
            foreach (var phase in operation.Phases) Add(phase.Duration, scope, FormulaExpectation.DurationOf("a phase duration"), $"{identity}.phases.{phase.Id}.duration");
            if (operation.LotSize is { } lotSize && operation.Produces.Count > 0)
                Add(lotSize, scope, FormulaExpectation.NumberIn(Unit(operation.Produces[0].Material), "a lot size"), identity + ".lotSize");
            if (operation.Orders?.Changeover is { } changeover)
                Add(changeover.Duration, scope, FormulaExpectation.DurationOf("a changeover duration"), identity + ".orders.changeover.duration");
        }

        foreach (var demand in design.Demand)
        {
            var pattern = new DesignEventPattern("demand:" + demand.Id, "demand", demand.Id, null, null);
            var plain = new FormulaScope(catalog, "a demand generator") { Allowed = FormulaReferences.SignalHistory };
            string? unit = demand.Material is { } material ? catalog.Materials.GetValueOrDefault(material) : null;
            string identity = "demand:" + demand.Id;
            Add(demand.Quantity, plain, FormulaExpectation.NumberIn(unit, "a demand quantity"), identity + ".quantity");
            if (demand.Due is { } due) Add(due, plain, FormulaExpectation.DurationOf("a due time (from when the row is written)"), identity + ".due");
            var fields = plain with { Description = "a demand field", Allowed = FormulaReferences.SignalHistory | FormulaReferences.Event | FormulaReferences.Ids, Event = pattern };
            // The table can be missing only in partial validation (the structural check defers it).
            if (!catalog.Tables.TryGetValue(demand.Table, out var table)) continue;
            foreach (var (column, formula) in demand.Fields)
                Add(formula, fields, ColumnExpectation(table, column), $"{identity}.fields.{column}");
        }

        foreach (var failure in design.Failures)
        {
            Add(failure.Mttr, AssetScope(failure.Asset, "a repair time"), FormulaExpectation.DurationOf("a repair time (mttr)"), $"failure:{failure.Id}.mttr");
            foreach (var (symptom, index) in failure.Symptoms.Select((s, n) => (s, n)))
            {
                // The tag can be missing only in partial validation, before the signals stage.
                if (!catalog.Signals.TryGetValue(symptom.Signal, out var signal)) continue;
                Add(symptom.Change, AssetScope(failure.Asset, "a symptom") with { Failure = failure.Id },
                    FormulaExpectation.NumberIn(signal.Unit, "a symptom change (added to the signal)"), $"failure:{failure.Id}.symptoms[{index}].change");
            }
        }

        foreach (var plan in design.Maintenance.Preventive)
            Add(plan.Duration, AssetScope(plan.Asset, "a preventive work duration"), FormulaExpectation.DurationOf("a preventive work duration"), $"preventive:{plan.Id}.duration");

        foreach (var rule in design.Rules)
        {
            var eventScope = EventScope(design, catalog, rule.On, "a rule");
            var scope = eventScope with { RowTable = rule.Table, Allowed = eventScope.Allowed | FormulaReferences.Row | FormulaReferences.Ids };
            if (!catalog.Tables.TryGetValue(rule.Table, out var table)) continue;
            string identity = "rule:" + rule.Id;
            Add(rule.Key, scope, ColumnExpectation(table, table.Key) with { Description = "the rule's key" }, identity + ".key");
            foreach (var (column, formula) in rule.Set) Add(formula, scope, ColumnExpectation(table, column), $"{identity}.set.{column}");
            if (rule.When is { } when) Add(when, scope, FormulaExpectation.Condition("a rule condition (when)"), identity + ".when");
        }

        foreach (var signal in design.Signals)
        {
            var scope = signal.Asset is { } asset ? AssetScope(asset, "a signal formula") : new FormulaScope(catalog, "a site signal formula");
            Add(signal.Formula, scope, FormulaExpectation.Signal(signal.Type, signal.Unit, "the signal"), "signal:" + signal.Tag);
        }

        foreach (var check in design.Quality)
        {
            var scope = EventScope(design, catalog, check.On, "a quality check");
            string identity = "quality:" + check.Id;
            foreach (var parameter in check.Parameters)
                Add(parameter.Value, scope, FormulaExpectation.NumberIn(parameter.Unit, "a quality result"), $"{identity}.parameters.{parameter.Name}");
            if (check.OnFail is { } fail) Add(fail.Release, scope, FormulaExpectation.DurationOf("a hold release time"), identity + ".onFail.release");
        }

        var kpiScope = new FormulaScope(catalog, "a KPI") { Allowed = FormulaReferences.Kpi | FormulaReferences.SignalHistory };
        foreach (var kpi in design.Kpis) Add(kpi.Formula, kpiScope, FormulaExpectation.NumberIn(kpi.Unit, "the KPI"), "kpi:" + kpi.Id);

        var order = CheckSignalCycles(design, compiled, errors);
        return new DesignFormulaSet(compiled, order);
    }

    private static FormulaExpectation ColumnExpectation(FormulaTableInfo table, string column)
    {
        var info = table.Columns[column];
        return FormulaExpectation.Column(info.Type, info.Unit, $"column {column} of {table.Name}");
    }

    /// <summary>
    /// The scope of a formula triggered by an event: event.* always; the event's asset
    /// (self, op, failure, workOrder) when the pattern determines one; signal history.
    /// </summary>
    private static FormulaScope EventScope(PlantDesign design, FormulaCatalog catalog, DesignEventPattern pattern, string description)
    {
        string? asset = FormulaCatalog.EventAsset(design, pattern);
        var allowed = FormulaReferences.Event | FormulaReferences.SignalHistory;
        if (asset is not null) allowed |= FormulaReferences.Self | FormulaReferences.Operation | FormulaReferences.Failure | FormulaReferences.WorkOrder;
        return new FormulaScope(catalog, description) { Allowed = allowed, SelfAsset = asset, Event = pattern };
    }

    /// <summary>
    /// Signals that read each other at the same instant (A reads B, B reads A) could
    /// never be evaluated. Each cycle is reported once at the formula that closes it,
    /// with the column of the reference and the whole path. Returns the evaluation order.
    /// </summary>
    private static List<string> CheckSignalCycles(PlantDesign design, Dictionary<string, CompiledFormula> compiled, ValidationErrors errors)
    {
        var formulas = design.Signals.Where(s => compiled.ContainsKey(s.Formula.Path)).ToDictionary(s => s.Tag, s => compiled[s.Formula.Path], StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 visiting, 2 done
        var stack = new List<string>();
        var order = new List<string>();
        var reported = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string tag)
        {
            state[tag] = 1;
            stack.Add(tag);
            foreach (var reference in formulas[tag].Signals)
            {
                if (!formulas.ContainsKey(reference.Tag)) continue;
                int seen = state.GetValueOrDefault(reference.Tag);
                if (seen == 0) Visit(reference.Tag);
                else if (seen == 1)
                {
                    var cycle = stack.Skip(stack.IndexOf(reference.Tag)).Append(reference.Tag).ToList();
                    string key = string.Join("|", cycle.Skip(1).Order(StringComparer.Ordinal));
                    if (reported.Count < MaximumCycleReports && reported.Add(key))
                        errors.Add(new FormulaDiagnostic("design.formula.cycle", formulas[tag].Path, reference.Column,
                            $"Signals read each other at the same instant: {string.Join(" -> ", cycle)}. Break the cycle by reading one of them as its last sample, for example previous(signal(\"{reference.Tag}\"), 0).").ToValidationError());
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[tag] = 2;
            order.Add(tag);
        }

        foreach (var signal in design.Signals)
            if (formulas.ContainsKey(signal.Tag) && state.GetValueOrDefault(signal.Tag) == 0) Visit(signal.Tag);
        return order;
    }
}
