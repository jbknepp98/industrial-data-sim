using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Formula;

/// <summary>What an asset's operation is doing now, for <c>op.*</c>.</summary>
/// <param name="Operation">The operation id, or empty when none is running.</param>
/// <param name="Active">An operation is running.</param>
/// <param name="Done">The last batch or cycle has finished and no new one has started.</param>
/// <param name="Elapsed">Time since the current batch, run or cycle started.</param>
/// <param name="Progress">0..1 through the current batch or cycle (0 for continuous runs).</param>
/// <param name="Phase">Current phase id, or empty.</param>
/// <param name="PhaseElapsed">Time since the current phase started.</param>
/// <param name="PhaseProgress">0..1 through the current phase.</param>
/// <param name="Material">The material the operation makes (its first produced, else first consumed).</param>
/// <param name="Lot">The output lot id, or empty.</param>
/// <param name="Consumed">Amount consumed so far in this batch or cycle, by material, in the material's unit.</param>
/// <param name="Produced">Amount produced so far, by material, in the material's unit.</param>
public sealed record FormulaOperationStatus(string Operation, bool Active, bool Done, TimeSpan Elapsed, double Progress, string Phase,
    TimeSpan PhaseElapsed, double PhaseProgress, string Material, string Lot, IReadOnlyDictionary<string, double> Consumed, IReadOnlyDictionary<string, double> Produced)
{
    /// <summary>No operation running.</summary>
    public static FormulaOperationStatus Idle { get; } = new("", false, false, TimeSpan.Zero, 0, "", TimeSpan.Zero, 0, "", "",
        new Dictionary<string, double>(), new Dictionary<string, double>());
}

/// <summary>An asset's failure state for <c>failure.*</c>: an active (unrepaired) failure, its id, and the warning fraction 0..1.</summary>
public sealed record FormulaFailureStatus(bool Active, string Id, double Warning);

/// <summary>The asset's corrective work order for <c>workOrder.*</c>: open, repair started, repair completed.</summary>
public sealed record FormulaWorkOrderStatus(bool Open, bool Started, bool Completed);

/// <summary>A story's state for <c>story("id").*</c>: active between its first and last event; progress 0..1 across them.</summary>
public sealed record FormulaStoryStatus(bool Active, double Progress);

/// <summary>History aggregates for KPI formulas.</summary>
public enum FormulaAggregate
{
    /// <summary>Rows inserted into a table in the window (a count).</summary>
    Rows,
    /// <summary>Time an asset spent in a state or state category in the window (seconds).</summary>
    TimeIn,
    /// <summary>Amount of a material produced in the window (material unit).</summary>
    Produced,
    /// <summary>Amount of a material consumed in the window (material unit).</summary>
    Consumed,
    /// <summary>Mean repair time of an asset's failures repaired in the window (seconds); null when none.</summary>
    MeanRepair,
}

/// <summary>
/// The engine state a formula reads while it is evaluated. The engine (Phases 3-5)
/// implements it; tests use fakes. Conventions: numbers are in the declared unit of
/// what they describe (a signal's unit, a material's unit, a column's unit); durations
/// are <see cref="FormulaValue.Seconds"/>; a context must not throw. Formulas never
/// change the context except through <see cref="State"/> (previous, sumLast) and
/// <see cref="NextId"/>.
/// </summary>
public interface IFormulaContext
{
    /// <summary>The design's seed.</summary>
    ulong Seed { get; }
    /// <summary>The simulated instant of this evaluation (UTC).</summary>
    DateTimeOffset Now { get; }
    /// <summary>When the plant's history starts (anchor minus backfill).</summary>
    DateTimeOffset Start { get; }
    /// <summary>
    /// The time bucket random draws are keyed by, for example the sample time in ticks.
    /// The same seed, formula, call, instance and bucket always give the same draw,
    /// whatever else was evaluated before.
    /// </summary>
    long RandomBucket { get; }
    /// <summary>Distinguishes evaluations of the same formula at the same bucket (for example a lot id); usually empty.</summary>
    string Instance { get; }
    /// <summary>Memory of stateful calls (previous, sumLast); the engine snapshots it.</summary>
    FormulaStateStore State { get; }

    /// <summary>The asset's current state id.</summary>
    string AssetState(string asset);
    /// <summary>How long the asset has been in its current state.</summary>
    TimeSpan TimeInState(string asset);
    /// <summary>A signal's value at this instant, in its declared unit and type.</summary>
    FormulaValue Signal(string tag);
    /// <summary>The signal's last published sample, or null before the first.</summary>
    FormulaValue? PreviousSignal(string tag);
    /// <summary>A buffer's level in its material's unit.</summary>
    double BufferLevel(string buffer);
    /// <summary>
    /// The quantity of the oldest lot in the buffer (the next one out, first in first
    /// out); the level when the buffer's material carries no lots. Engines without lots
    /// keep this default.
    /// </summary>
    double BufferNextLot(string buffer) => BufferLevel(buffer);
    /// <summary>The asset's current operation.</summary>
    FormulaOperationStatus Operation(string asset);
    /// <summary>The asset's failure state; <paramref name="failure"/> selects one failure's warning (a symptom), null the highest.</summary>
    FormulaFailureStatus Failure(string asset, string? failure);
    /// <summary>The asset's corrective work order.</summary>
    FormulaWorkOrderStatus WorkOrder(string asset);
    /// <summary>A story's state.</summary>
    FormulaStoryStatus Story(string story);
    /// <summary>A field of the triggering event (<c>event.lot</c>), with the argument of a call field (<c>event.result("C")</c>).</summary>
    FormulaValue EventField(string field, string? argument);
    /// <summary>A column of the row a rule is writing (its value before the rule).</summary>
    FormulaValue Row(string column);
    /// <summary>A column of the row of <paramref name="table"/> with this key, or null when there is none.</summary>
    FormulaValue? Lookup(string table, FormulaValue key, string column);
    /// <summary>A column of the most recently inserted row of <paramref name="table"/>, or null when it is empty.</summary>
    FormulaValue? Latest(string table, string column);
    /// <summary>Allocates the next key with this prefix (H000123). Each call allocates a new one.</summary>
    string NextId(string prefix);
    /// <summary>Time-weighted mean of a signal over the window ending now, or null without samples.</summary>
    double? SignalMean(string tag, TimeSpan window);
    /// <summary>Integral of a signal over the window ending now in unit·hours (MW over 1 h is MWh), or null without samples.</summary>
    double? SignalIntegral(string tag, TimeSpan window);
    /// <summary>A history aggregate for KPIs; null when there is nothing to aggregate (no repairs).</summary>
    double? Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window);
}

/// <summary>One sample kept by <c>sumLast</c>.</summary>
public readonly record struct FormulaSample(long Ticks, double Value);

/// <summary>The saved memory of one stateful call, for engine snapshots.</summary>
/// <param name="Key">Formula identity, call slot and instance.</param>
/// <param name="Ticks">When the call was last evaluated.</param>
/// <param name="Current">The value stored at <paramref name="Ticks"/> (previous).</param>
/// <param name="Before">The value stored before that instant (previous, when re-evaluated at the same instant).</param>
/// <param name="Window">The samples of a sumLast window, oldest first.</param>
public sealed record FormulaStateEntry(string Key, long Ticks, FormulaValue? Current, FormulaValue? Before, IReadOnlyList<FormulaSample> Window);

/// <summary>
/// Memory of stateful calls (<c>previous</c>, <c>sumLast</c>), keyed by formula identity,
/// call slot and context instance. Evaluating a formula twice at the same instant gives
/// the same result (the second evaluation replaces the first sample), so preview and
/// replay cannot drift. <see cref="Snapshot"/> and <see cref="Restore"/> let the engine
/// save and resume it with its other state.
/// </summary>
public sealed class FormulaStateStore
{
    private sealed class Slot
    {
        public long Ticks = long.MinValue;
        public FormulaValue? Current;
        public FormulaValue? Before;
        public readonly List<FormulaSample> Window = [];
    }

    private readonly Dictionary<string, Slot> slots = new(StringComparer.Ordinal);

    /// <summary>Number of stateful calls remembered.</summary>
    public int Count => slots.Count;

    /// <summary>
    /// Returns the value stored before this instant (or <paramref name="initial"/>) and
    /// stores <paramref name="now"/> for the next instant. An error value is not stored.
    /// </summary>
    internal FormulaValue Previous(string key, long ticks, FormulaValue now, FormulaValue initial)
    {
        var slot = SlotFor(key);
        FormulaValue result;
        if (slot.Ticks == ticks) result = slot.Before ?? initial;
        else
        {
            result = slot.Current ?? initial;
            slot.Before = slot.Current;
            slot.Ticks = ticks;
        }
        if (!now.IsError) slot.Current = now;
        return result;
    }

    /// <summary>Adds a sample, drops samples outside the window (and the oldest beyond the cap) and returns the sum.</summary>
    internal double SumLast(string key, long ticks, double value, long windowTicks, FormulaFrame frame)
    {
        var slot = SlotFor(key);
        var window = slot.Window;
        if (window.Count > 0 && window[^1].Ticks == ticks) window[^1] = new(ticks, value);
        else window.Add(new(ticks, value));
        int expired = 0;
        while (expired < window.Count && window[expired].Ticks <= ticks - windowTicks) expired++;
        if (window.Count - expired > FormulaLimits.MaximumWindowSamples) expired = window.Count - FormulaLimits.MaximumWindowSamples;
        if (expired > 0) window.RemoveRange(0, expired);
        frame.Spend(window.Count);
        double sum = 0;
        foreach (var sample in window) sum += sample.Value;
        return sum;
    }

    private Slot SlotFor(string key)
    {
        if (!slots.TryGetValue(key, out var slot)) slots[key] = slot = new Slot();
        return slot;
    }

    /// <summary>All remembered state, ordered by key, for a snapshot.</summary>
    public IReadOnlyList<FormulaStateEntry> Snapshot() =>
        slots.OrderBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => new FormulaStateEntry(s.Key, s.Value.Ticks, s.Value.Current, s.Value.Before, s.Value.Window.ToList()))
            .ToList();

    /// <summary>Replaces the remembered state with a snapshot's.</summary>
    public void Restore(IEnumerable<FormulaStateEntry> entries)
    {
        slots.Clear();
        foreach (var entry in entries)
        {
            var slot = new Slot { Ticks = entry.Ticks, Current = entry.Current, Before = entry.Before };
            slot.Window.AddRange(entry.Window.TakeLast(FormulaLimits.MaximumWindowSamples));
            slots[entry.Key] = slot;
        }
    }
}

/// <summary>
/// One evaluation in progress: the context, the formula identity (for random streams
/// and state keys) and the step budget.
/// </summary>
internal sealed class FormulaFrame(IFormulaContext context, string identity)
{
    private int steps;

    public IFormulaContext Context { get; } = context;

    public bool Exhausted => steps > FormulaLimits.MaximumSteps;

    /// <summary>Counts work; returns false once the step budget is spent.</summary>
    public bool Spend(int amount)
    {
        steps += amount;
        return steps <= FormulaLimits.MaximumSteps;
    }

    /// <summary>
    /// The random stream of one call at this evaluation: keyed by seed, formula
    /// identity, call slot, instance and time bucket, never by evaluation order.
    /// </summary>
    public PlantRandom Random(int slot) => new(Context.Seed, $"formula:{identity}#{slot}:{Context.Instance}:{Context.RandomBucket}");

    /// <summary>The state key of one stateful call.</summary>
    public string StateKey(int slot) => $"{identity}#{slot}@{Context.Instance}";
}

/// <summary>
/// A node of a compiled formula. Every node has a static type; numbers are already in
/// the node's unit (the binder inserted conversions). Evaluation never throws: a
/// failure is an error value that propagates until a conditional discards it or it
/// reaches the top.
/// </summary>
internal abstract class FormulaNode(FormulaType type, int column)
{
    public FormulaType Type { get; } = type;

    public int Column { get; } = column;

    public FormulaValue Evaluate(FormulaFrame frame) =>
        frame.Spend(1) ? Compute(frame) : FormulaValue.Fail(FormattableString.Invariant($"The evaluation took more than {FormulaLimits.MaximumSteps} steps. Use shorter sumLast windows or a simpler formula."));

    protected abstract FormulaValue Compute(FormulaFrame frame);

    /// <summary>A finite number or an error that names the column.</summary>
    protected FormulaValue Finite(double value, string operation) =>
        double.IsFinite(value) ? FormulaValue.Of(value)
            : FormulaValue.Fail(FormattableString.Invariant($"Column {Column}: {operation} produced a number that is not finite. Keep operands smaller or guard the formula."));
}

/// <summary>Stands in for a sub-expression that failed to bind, so binding continues without cascading errors.</summary>
internal sealed class PoisonNode(int column) : FormulaNode(FormulaType.Plain, column)
{
    protected override FormulaValue Compute(FormulaFrame frame) => FormulaValue.Fail("The formula did not compile.");
}

/// <summary>A literal.</summary>
internal sealed class ConstantNode(FormulaType type, int column, FormulaValue value) : FormulaNode(type, column)
{
    public FormulaValue Value { get; } = value;

    protected override FormulaValue Compute(FormulaFrame frame) => Value;
}

/// <summary>Gives a node another static type without changing its value (a plain number taking a unit).</summary>
internal sealed class RetypeNode(FormulaType type, FormulaNode inner) : FormulaNode(type, inner.Column)
{
    public FormulaNode Inner { get; } = inner;

    protected override FormulaValue Compute(FormulaFrame frame) => Inner.Evaluate(frame);
}

/// <summary>A unit conversion: <c>value * scale + shift</c>.</summary>
internal sealed class ScaleNode(FormulaType type, FormulaNode inner, double scale, double shift) : FormulaNode(type, inner.Column)
{
    protected override FormulaValue Compute(FormulaFrame frame)
    {
        var value = inner.Evaluate(frame);
        return value.IsError ? value : Finite(value.Number * scale + shift, "A unit conversion");
    }
}

/// <summary>A value read from the context. The read is checked to be of the expected kind.</summary>
internal sealed class ReferenceNode(FormulaType type, int column, Func<FormulaFrame, FormulaValue> read) : FormulaNode(type, column)
{
    protected override FormulaValue Compute(FormulaFrame frame)
    {
        var value = read(frame);
        if (value.IsError) return value;
        var expected = Type.Kind switch
        {
            FormulaKind.Boolean => FormulaValueKind.Boolean,
            FormulaKind.Text => FormulaValueKind.Text,
            FormulaKind.Timestamp => FormulaValueKind.Timestamp,
            _ => FormulaValueKind.Number
        };
        if (value.Kind != expected)
            return FormulaValue.Fail(FormattableString.Invariant($"Column {Column}: the engine supplied a value of the wrong kind for this reference. This is an engine fault; report it."));
        return value.Kind == FormulaValueKind.Number ? Finite(value.Number, "This reference") : value;
    }
}

/// <summary>A function or operator over evaluated arguments. Any error argument is returned unless the body handles errors itself.</summary>
internal sealed class CallNode(FormulaType type, int column, IReadOnlyList<FormulaNode> arguments, Func<FormulaFrame, FormulaValue[], FormulaValue> body, bool handlesErrors = false)
    : FormulaNode(type, column)
{
    public IReadOnlyList<FormulaNode> Arguments { get; } = arguments;

    protected override FormulaValue Compute(FormulaFrame frame)
    {
        // Every argument is evaluated, in order, even when an earlier one failed or a
        // branch will not be chosen, so stateful calls (previous, sumLast) see every
        // instant and nothing depends on short-circuit order.
        var values = new FormulaValue[Arguments.Count];
        for (int i = 0; i < values.Length; i++) values[i] = Arguments[i].Evaluate(frame);
        if (!handlesErrors)
            foreach (var value in values)
                if (value.IsError) return value;
        var result = body(frame, values);
        return result.Kind == FormulaValueKind.Number ? Finite(result.Number, "This calculation") : result;
    }
}

/// <summary>
/// A compiled formula: typed, size-limited and safe to evaluate any number of times.
/// <see cref="Evaluate"/> returns the value in the field's unit, or a
/// <c>design.formula.runtime</c> failure (after trying the <c>else</c> fallback).
/// </summary>
public sealed class CompiledFormula
{
    internal CompiledFormula(string text, string path, string identity, FormulaType type, FormulaNode body, FormulaNode? fallback, IReadOnlyList<FormulaSignalReference> signals)
    {
        Text = text;
        Path = path;
        Identity = identity;
        Type = type;
        Body = body;
        Fallback = fallback;
        Signals = signals;
    }

    /// <summary>The formula text.</summary>
    public string Text { get; }
    /// <summary>JSON path of the field.</summary>
    public string Path { get; }
    /// <summary>Stable identity used for random streams and state keys (a signal's is "signal:" plus its tag).</summary>
    public string Identity { get; }
    /// <summary>The result type, in the field's unit.</summary>
    public FormulaType Type { get; }
    /// <summary>Signals read at the same instant (dependencies for ordering and cycle checks); reads inside previous() are not listed.</summary>
    public IReadOnlyList<FormulaSignalReference> Signals { get; }
    /// <summary>The formula uses previous() or sumLast(), so its value depends on its earlier evaluations.</summary>
    public bool IsStateful { get; init; }
    /// <summary>The formula reads row.* (the row a rule is writing).</summary>
    public bool ReadsRow { get; init; }
    /// <summary>Tables the formula reads with lookup().</summary>
    public IReadOnlyList<string> LookupTables { get; init; } = [];
    /// <summary>Columns the formula reads as row.* (of the table its rule writes).</summary>
    public IReadOnlyList<string> RowColumns { get; init; } = [];
    /// <summary>Table columns the formula reads with lookup() or latest().</summary>
    public IReadOnlyList<FormulaColumnRead> TableColumnReads { get; init; } = [];

    internal FormulaNode Body { get; }
    internal FormulaNode? Fallback { get; }

    /// <summary>Evaluates the formula. Never throws (provided the context does not).</summary>
    public FormulaResult Evaluate(IFormulaContext context)
    {
        var frame = new FormulaFrame(context, Identity);
        var value = Body.Evaluate(frame);
        if (value.IsError && Fallback is not null)
        {
            var fallback = Fallback.Evaluate(frame);
            if (!fallback.IsError) return new(fallback, null, null);
        }
        return value.IsError
            ? new(value, FormulaResult.RuntimeCode, $"{Path}: {value.Text}")
            : new(value, null, null);
    }
}

/// <summary>A <c>signal("tag")</c> read and its column, for dependency ordering and cycle messages.</summary>
public sealed record FormulaSignalReference(string Tag, int Column);

/// <summary>A table column a formula reads with lookup() or latest().</summary>
public sealed record FormulaColumnRead(string Table, string Column);
