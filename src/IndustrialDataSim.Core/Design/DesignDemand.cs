using System.Globalization;
using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

// Demand generators and the order dispatcher.
//
// Every generator writes a row to its table each time it fires (fields by formula, with
// event.quantity, event.due and event.sequence) and emits a demand:<id> occurrence:
//   orders     arrive at random, on average once per `every` (a Poisson process). The
//              arrival times of each UTC day come from the generator's own stream
//              demand:<id>:<yyyy-MM-dd>, so adding a generator or a day never moves
//              another's arrivals and a resumed run needs no stream position.
//   dispatch,  fire at fixed times: the plant start plus whole multiples of `every`.
//   profile,   A dispatch or profile row is a target or load level; an operation's rate
//   calendar   or a signal follows it with latest("table", "column", default).
// Orders queue for the operations that take them (an operation's `orders`). An operation
// works one order at a time, earliest due first (then earliest arrival); what it makes of
// the ordered material counts toward the order until the ordered quantity is made. Before
// an order whose changeover field (or material) differs from the previous order's, the
// asset goes to the changeover state for the changeover duration, then back to work.
// Without open orders an operation keeps making to stock.
internal sealed partial class DesignSimulation
{
    private readonly Dictionary<string, DemandRuntime> demands = new(StringComparer.Ordinal);
    private readonly List<DesignDemandRecord> demandRecords = [];
    private readonly List<DesignOrderRecord> orderRecords = [];
    /// <summary>The most recently inserted row of each table, as now (latest() reads it).</summary>
    private readonly Dictionary<string, LatestRow> latestRows = new(StringComparer.Ordinal);
    /// <summary>The fields of the event whose formulas are being evaluated (event.* reads them), or null.</summary>
    private Dictionary<string, object?>? currentEvent;

    /// <summary>Most arrivals one generator may have in one UTC day (calendar order positions).</summary>
    private const int MaximumArrivalsPerDay = 1 << 15;

    private void BuildDemand()
    {
        foreach (var definition in design.Demand)
            demands[definition.Id] = new DemandRuntime(definition) { State = new DemandState { Id = definition.Id } };
    }

    /// <summary>Queues one UTC day of every generator's firings at fixed calendar orders.</summary>
    private void ScheduleDemandDay(DateTimeOffset dayStart, long dayIndex)
    {
        var dayEnd = dayStart.AddDays(1);
        for (int g = 0; g < design.Demand.Count; g++)
        {
            var definition = design.Demand[g];
            int k = 0;
            void Queue(DateTimeOffset when)
            {
                if (k >= MaximumArrivalsPerDay) return;
                Calendar(when, EventKey.CalendarOrder(DesignEventOrder.DemandGroup, dayIndex, ((long)g << 15) + k++),
                    new DesignEvent(DesignEventKind.DemandDue, Target: definition.Id));
            }
            if (definition.Kind == DemandKind.Orders)
            {
                var random = new PlantRandom(design.Seed, $"demand:{definition.Id}:{dayStart.UtcDateTime:yyyy-MM-dd}");
                double hours = 0;
                while (true)
                {
                    hours += random.Exponential(definition.Every.TotalHours);
                    var when = dayStart + TimeSpan.FromHours(hours);
                    if (when >= dayEnd) break;
                    if (when > design.StartUtc) Queue(when);
                }
            }
            else
            {
                var from = dayStart > design.StartUtc ? dayStart : design.StartUtc;
                long n = (long)Math.Ceiling((from - design.StartUtc).Ticks / (double)definition.Every.Ticks);
                for (var when = design.StartUtc + definition.Every * n; when < dayEnd; when += definition.Every) Queue(when);
            }
        }
    }

    /// <summary>A generator fires: evaluate quantity, due and fields, write the row, emit demand:&lt;id&gt; and queue an order.</summary>
    private void DemandDue(DemandRuntime demand)
    {
        var definition = demand.Definition;
        long sequence = ++demand.State.Sequence;
        string instance = sequence.ToString(CultureInfo.InvariantCulture);
        double quantity = Evaluate(definition.Quantity, now.UtcTicks, instance) is { Kind: FormulaValueKind.Number } q && double.IsFinite(q.Number) ? q.Number : 0;
        TimeSpan? due = null;
        if (definition.Due is { } dueField)
        {
            double minutes = EvaluateMinutes(dueField, now.UtcTicks, instance, double.NaN);
            // Whole seconds, so a row's due time (time.now + event.due) equals the record's exactly.
            if (double.IsFinite(minutes)) due = TimeSpan.FromSeconds(Math.Round(Math.Max(0, minutes) * 60));
        }
        var fields = new Dictionary<string, object?> { ["demand"] = definition.Id, ["sequence"] = sequence, ["quantity"] = quantity };
        if (due is { } span) fields["due"] = span;

        var (keyColumn, columns) = TableColumns(definition.Table);
        var row = columns.ToDictionary(c => c.Name, _ => (object?)null, StringComparer.Ordinal);
        var text = new Dictionary<string, string>(StringComparer.Ordinal);
        currentEvent = fields;
        try
        {
            foreach (var (column, formula) in definition.Fields)
            {
                var value = Evaluate(formula, now.UtcTicks, instance);
                row[column] = ColumnValue(value, columns.First(c => c.Name == column).Type);
                text[column] = row[column] is { } v ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";
            }
        }
        finally { currentEvent = null; }
        if (row[keyColumn] is null) row[keyColumn] = ids.Next("DM");
        string key = Convert.ToString(row[keyColumn], CultureInfo.InvariantCulture)!;
        Record(definition.Table, key, "insert", row);
        Emit("demand", definition.Id, null, fields);
        demandRecords.Add(new DesignDemandRecord(definition.Id, now, sequence, quantity, due is { } d ? now + d : null, key));
        if (definition.Kind != DemandKind.Orders) return;
        demand.State.Open.Add(new OrderState
        {
            Key = key, Demand = definition.Id, Material = definition.Material!, Quantity = quantity, Due = due is { } d2 ? now + d2 : null,
            Arrived = now, Sequence = sequence, Fields = text
        });
        // A continuous operation working to stock takes the new order at once.
        foreach (var operation in operations.Values)
            if (operation.Definition.Orders?.Demand == definition.Id && operation.IsContinuous && operation.State.InProgress && operation.State.Order is null)
                if (!SelectOrder(operation)) ScheduleBoundary(operation);
    }

    /// <summary>The key column and columns of a domain or core table.</summary>
    private (string Key, IReadOnlyList<(string Name, ColumnType Type)> Columns) TableColumns(string table)
    {
        if (design.Tables.Domain.FirstOrDefault(t => t.Name == table) is { } domain)
            return (domain.Key, domain.Columns.Select(c => (c.Name, c.Type)).ToList());
        var core = DesignCoreTables.All.First(t => t.Name == table);
        return (core.Columns[0].Name, core.Columns.Select(c => (c.Name, c.Type)).ToList());
    }

    /// <summary>A formula value as a row value of the column's type (null on a run-time failure).</summary>
    private static object? ColumnValue(FormulaValue? value, ColumnType type) => value switch
    {
        null => null,
        { Kind: FormulaValueKind.Number } v when type == ColumnType.Integer => (long)Math.Round(v.Number, MidpointRounding.AwayFromZero),
        { Kind: FormulaValueKind.Number } v => v.Number,
        { Kind: FormulaValueKind.Text } v => v.Text,
        { Kind: FormulaValueKind.Boolean } v => v.Boolean,
        { Kind: FormulaValueKind.Timestamp } v => new DateTimeOffset(v.Ticks, TimeSpan.Zero),
        _ => null
    };

    // ---------------- dispatcher ----------------

    private OrderState? CurrentOrder(OperationRuntime operation) =>
        operation.State.Order is { } key && operation.Definition.Orders is { } intake
            ? demands[intake.Demand].State.Open.FirstOrDefault(o => o.Key == key) : null;

    /// <summary>
    /// Gives the operation the open order due first (then the earliest to arrive). Returns
    /// true when that order needs a changeover first: the asset is then in its changeover
    /// state and the caller must not start work now.
    /// </summary>
    private bool SelectOrder(OperationRuntime operation)
    {
        var intake = operation.Definition.Orders!;
        var next = demands[intake.Demand].State.Open.Where(o => o.Operation is null)
            .OrderBy(o => o.Due ?? DateTimeOffset.MaxValue).ThenBy(o => o.Arrived).ThenBy(o => o.Sequence).FirstOrDefault();
        if (next is null) return false;
        var state = operation.State;
        next.Operation = operation.Definition.Id;
        next.Started = now;
        state.Order = next.Key;
        if (intake.Changeover is not { } changeover) return false;
        string value = changeover.On is { } field ? next.Fields.GetValueOrDefault(field, "") : next.Material;
        string? previous = state.ChangeoverValue;
        state.ChangeoverValue = value;
        if (previous is null || previous == value) return false;
        var asset = operation.Asset;
        state.ChangeoverReturn = operation.Definition.RunsIn.Contains(asset.State.Id) ? asset.State.Id : operation.Definition.RunsIn[0];
        state.ChangeoverOwed = true;
        SetState(asset, changeover.State, "changeover:" + next.Key);
        return true;
    }

    /// <summary>
    /// Keeps a changeover's timer in step with the asset: entering the changeover state
    /// while a changeover is owed queues its end (again, if something interrupted it);
    /// entering a run state means the changeover is over.
    /// </summary>
    private void ChangeoverAfterStateChange(OperationRuntime operation, bool inRunState)
    {
        var state = operation.State;
        if (operation.Definition.Orders?.Changeover is not { } changeover) return;
        if (inRunState) { state.ChangeoverOwed = false; return; }
        if (!state.ChangeoverOwed || state.ChangeoverPending || operation.Asset.State.Id != changeover.State) return;
        state.ChangeoverPending = true;
        state.ChangeoverVersion++;
        // Keyed by the changeover's own count, so its draw never depends on when it happens.
        double minutes = Math.Max(0, EvaluateMinutesOf(operation, changeover.Duration, state.ChangeoverVersion, 0));
        At(now + TimeSpan.FromMinutes(minutes), new DesignEvent(DesignEventKind.ChangeoverDone, Target: operation.Definition.Id, Version: state.ChangeoverVersion));
    }

    /// <summary>The changeover time is over: back to the run state (which starts the work), unless something moved the asset meanwhile.</summary>
    private void ChangeoverDone(OperationRuntime operation, int version)
    {
        var state = operation.State;
        if (version != state.ChangeoverVersion) return;
        state.ChangeoverPending = false;
        var changeover = operation.Definition.Orders!.Changeover!;
        if (operation.Asset.State.Id != changeover.State || operation.Asset.ActiveFailure is not null || operation.Asset.PreventiveInProgress) return;
        state.ChangeoverOwed = false;
        SetState(operation.Asset, state.ChangeoverReturn ?? operation.Definition.RunsIn[0], "changeover done");
    }

    /// <summary>Counts what the operation made of the current order's material toward it.</summary>
    private void CreditOrder(OperationRuntime operation, string material, double amount)
    {
        if (CurrentOrder(operation) is { } order && order.Material == material) order.Produced += amount;
    }

    /// <summary>Completes the current order when its quantity is made (within rounding). Returns true when it did.</summary>
    private bool CheckOrderComplete(OperationRuntime operation)
    {
        if (CurrentOrder(operation) is not { } order || order.Produced < order.Quantity - 1e-9 * Math.Max(1, order.Quantity)) return false;
        demands[order.Demand].State.Open.Remove(order);
        orderRecords.Add(order.ToRecord(now));
        operation.State.Order = null;
        return true;
    }

    // ---------------- latest() ----------------

    /// <summary>Keeps each table's most recently inserted row current (updates of that row included).</summary>
    private void TrackLatest(string table, string key, string operation, Dictionary<string, object?> columns)
    {
        if (operation == "insert") latestRows[table] = new LatestRow { Key = key, Columns = new Dictionary<string, object?>(columns, StringComparer.Ordinal) };
        else if (latestRows.TryGetValue(table, out var row) && row.Key == key)
            foreach (var (column, value) in columns) row.Columns[column] = value;
    }

    FormulaValue? IFormulaContext.Latest(string table, string column)
    {
        if (!latestRows.TryGetValue(table, out var row) || !row.Columns.TryGetValue(column, out var value)) return null;
        return value switch
        {
            string text => FormulaValue.Of(text),
            bool flag => FormulaValue.Of(flag),
            DateTimeOffset time => FormulaValue.Of(time),
            double or float or int or long or decimal => FormulaValue.Of(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            _ => null
        };
    }

    FormulaValue IFormulaContext.EventField(string field, string? argument)
    {
        if (currentEvent is null || !currentEvent.TryGetValue(field, out var value))
            return FormulaValue.Fail("No triggering event in this context.");
        if (argument is not null)
            return value switch
            {
                IReadOnlyDictionary<string, double> amounts => FormulaValue.Of(amounts.GetValueOrDefault(argument)),
                IReadOnlyDictionary<string, TimeSpan> times => FormulaValue.Seconds(times.GetValueOrDefault(argument)),
                _ => FormulaValue.Fail($"event.{field} has no value for \"{argument}\".")
            };
        return value switch
        {
            string text => FormulaValue.Of(text),
            bool flag => FormulaValue.Of(flag),
            TimeSpan span => FormulaValue.Seconds(span),
            DateTimeOffset time => FormulaValue.Of(time),
            double or float or int or long => FormulaValue.Of(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            _ => FormulaValue.Fail($"event.{field} has no value.")
        };
    }
}

/// <summary>The most recently inserted row of a table, kept current.</summary>
internal sealed class LatestRow
{
    public string Key { get; set; } = "";
    public Dictionary<string, object?> Columns { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>An order from its arrival until it is made (snapshots serialize it as is).</summary>
internal sealed class OrderState
{
    public string Key { get; set; } = "";
    public string Demand { get; set; } = "";
    public string Material { get; set; } = "";
    public double Quantity { get; set; }
    public DateTimeOffset? Due { get; set; }
    public DateTimeOffset Arrived { get; set; }
    public long Sequence { get; set; }
    /// <summary>The order's fields as text (for changeover comparison).</summary>
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.Ordinal);
    public string? Operation { get; set; }
    public DateTimeOffset? Started { get; set; }
    public double Produced { get; set; }

    public DesignOrderRecord ToRecord(DateTimeOffset? completed) =>
        new(Demand, Key, Material, Quantity, Arrived, Due, Operation, Started, completed, Produced);
}

/// <summary>A generator's saved state: how often it fired and its open orders.</summary>
internal sealed class DemandState
{
    public string Id { get; set; } = "";
    public long Sequence { get; set; }
    public List<OrderState> Open { get; set; } = [];
}

/// <summary>A demand generator as it runs.</summary>
internal sealed class DemandRuntime(DesignDemand definition)
{
    public readonly DesignDemand Definition = definition;
    public DemandState State = new();
}
