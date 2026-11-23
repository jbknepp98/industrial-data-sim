using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

/// <summary>What an asset was doing over [Start, End): its state, the state's category and why it entered it.</summary>
/// <param name="Reason">"initial state", "transition", a failure id or a work order id.</param>
public sealed record DesignStateSegment(string Asset, DateTimeOffset Start, DateTimeOffset End, string State, StateCategory Category, string Reason);

/// <summary>
/// One failure: it happened at <see cref="FailedUtc"/> after <see cref="RunHoursToFailure"/>
/// running hours (drawn from the mode's own stream), was detected and repaired.
/// <see cref="LeadHours"/> is the length of its warning ramp (the longest symptom lead; 0 without symptoms).
/// </summary>
public sealed record DesignFailureRecord(long Number, string Failure, string Asset, double RunHoursToFailure, DateTimeOffset FailedUtc,
    DateTimeOffset? DetectedUtc, DateTimeOffset? RepairedUtc, string DowntimeId, string? WorkOrderId, double LeadHours);

/// <summary>
/// The warning fraction (<c>failure.warning</c>) of one failure mode over [Start, End),
/// moving linearly from <see cref="From"/> to <see cref="To"/>. It is 1 - remaining
/// running hours / lead hours, clamped to 0..1, so it rises only while the asset runs,
/// holds while it does not, and is 1 from the failure until the repair. Only segments
/// where the fraction is above zero are recorded. Signals (Phase 5) read it through
/// <see cref="DesignRun.WarningAt"/>.
/// </summary>
public sealed record DesignWarningSegment(string Failure, string Asset, DateTimeOffset Start, DateTimeOffset End, double From, double To)
{
    /// <summary>The fraction at an instant inside the segment.</summary>
    public double At(DateTimeOffset utc) =>
        End <= Start ? To : From + (To - From) * Math.Clamp((utc - Start).TotalSeconds / (End - Start).TotalSeconds, 0, 1);
}

/// <summary>
/// Something that happened in the plant that rules can react to (Phase 5): its event
/// pattern family (<see cref="Kind"/>: <c>asset.state</c>, <c>failure.detected</c>,
/// <c>failure.repaired</c>), the id it is about, the detail (the state for asset.state)
/// and the event fields formulas read as <c>event.*</c> (durations as TimeSpan).
/// </summary>
public sealed record DesignOccurrence(DateTimeOffset Utc, string Kind, string Target, string? Detail, IReadOnlyDictionary<string, object?> Fields);

/// <summary>A run-time problem the engine recorded (once per formula), for example <c>design.formula.runtime</c>.</summary>
public sealed record DesignRuntimeIssue(string Code, string Path, DateTimeOffset Utc, string Message);

/// <summary>
/// The complete 3.0 engine state at <see cref="AtUtc"/>: every event at or after it is
/// still pending, every earlier one has run. Resuming from it gives exactly the changes,
/// segments and failures a straight run gives after <see cref="AtUtc"/>. <see cref="State"/>
/// is versioned JSON; a snapshot of another <see cref="EngineVersion"/> is refused, never interpreted.
/// </summary>
public sealed record DesignSnapshot(int EngineVersion, DateTimeOffset AtUtc, long ChangeSequence, string State);

/// <summary>
/// The result of running a design over [StartUtc, EndUtc). A run resumed from a snapshot
/// starts at the snapshot time and holds only what happened from then on: changes after
/// the snapshot, segments still open at it or later (an open segment keeps its true
/// start), failures not yet repaired at it, and warning segments ending after it.
/// </summary>
public sealed record DesignRun(
    PlantDesign Design,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    IReadOnlyList<PlantRecordChange> Changes,
    IReadOnlyList<DesignStateSegment> Segments,
    IReadOnlyList<DesignFailureRecord> Failures,
    IReadOnlyList<DesignWarningSegment> Warnings,
    IReadOnlyList<DesignOccurrence> Occurrences,
    IReadOnlyList<DesignRuntimeIssue> Issues,
    DesignSnapshot? Snapshot)
{
    /// <summary>
    /// A failure mode's warning fraction (0..1) at an instant, from <see cref="Warnings"/>:
    /// 0 where no segment covers the instant.
    /// </summary>
    public double WarningAt(string failure, DateTimeOffset utc)
    {
        foreach (var segment in Warnings)
            if (segment.Failure == failure && segment.Start <= utc && utc < segment.End) return segment.At(utc);
        return 0;
    }
}

/// <summary>A stored snapshot that this engine cannot resume from; the caller replays from the plant start instead.</summary>
public sealed class DesignSnapshotException(string message) : Exception(message);

/// <summary>
/// The 3.0 engine: runs a <see cref="PlantDesign"/> on one clock, deterministically.
///
/// Phase 3 (this code): asset state machines (<c>when</c> conditions checked every
/// <see cref="DesignAsset.CheckEvery"/> and on every event touching the asset, <c>after</c>
/// delays as timers), failure modes with one random stream each (time to failure in
/// running hours), detection, corrective and preventive work orders, technician
/// assignment by skill and shift, the core tables and snapshots.
/// Phases 4-5 add operations, buffers, demand, rules, signals, quality and stories; until
/// then buffer levels hold their initial values, <c>op.*</c> reads as no operation and
/// signals, events and tables are not available to engine-time formulas.
///
/// Reference: docs/plant-simulation.md, "3.0 engine".
/// </summary>
public static class DesignEngine
{
    /// <summary>
    /// Bump whenever the engine's behavior or snapshot layout changes; a stored snapshot
    /// of another version is refused and the plant replays from its start. Separate from
    /// the 2.0 engine's <see cref="PlantEngine.EngineVersion"/>.
    /// </summary>
    public const int EngineVersion = 1;

    /// <summary>
    /// Runs the design from its start, or from <paramref name="from"/>, to
    /// <paramref name="endUtc"/>. With <paramref name="snapshotAtUtc"/> (strictly between
    /// the run's start and end) also captures the engine state at that instant.
    /// </summary>
    /// <exception cref="ArgumentException">The design was not loaded by <see cref="DesignLoader"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The end or snapshot time is outside the run.</exception>
    /// <exception cref="DesignSnapshotException">The snapshot is from another engine version or another design.</exception>
    public static DesignRun Run(PlantDesign design, DateTimeOffset endUtc, DesignSnapshot? from = null, DateTimeOffset? snapshotAtUtc = null)
    {
        if (design.Formulas is null)
            throw new ArgumentException("The design has no compiled formulas. Load it with DesignLoader.Load; the engine runs only validated designs.", nameof(design));
        var start = from?.AtUtc ?? design.StartUtc;
        if (endUtc <= design.StartUtc) throw new ArgumentOutOfRangeException(nameof(endUtc), "End the run after the plant start (anchor minus backfill).");
        if (endUtc <= start) throw new ArgumentOutOfRangeException(nameof(endUtc), "End the run after the snapshot time.");
        if (snapshotAtUtc is { } at && (at <= start || at >= endUtc))
            throw new ArgumentOutOfRangeException(nameof(snapshotAtUtc), "Capture a snapshot strictly between the run's start and end.");
        var simulation = from is null ? new DesignSimulation(design, endUtc) : DesignSimulation.Restore(design, endUtc, from);
        return simulation.Execute(snapshotAtUtc);
    }
}

/// <summary>
/// One run of a design. Split over several files by concern: this file has the clock,
/// the event loop and the formula context; DesignAssets.cs the state machines;
/// DesignMaintenance.cs failures and work orders; DesignCoreRows.cs the core-table rows;
/// DesignSnapshot.cs capture and restore.
/// </summary>
internal sealed partial class DesignSimulation : IFormulaContext
{
    private readonly PlantDesign design;
    private readonly DesignFormulaSet formulas;
    private readonly DateTimeOffset end;
    private readonly DateTimeOffset runStart;
    private readonly bool fresh;
    private readonly PriorityQueue<DesignEvent, EventKey> events = new();
    private long eventOrder;
    private DateTimeOffset now;
    private DateTimeOffset calendarUntil;       // calendar days before this instant are queued
    private long assignQueuedTicks = long.MinValue; // an assignment event is already queued at this instant

    private readonly ChangeLog changeLog = new();
    private readonly IdAllocator ids = new();            // engine keys: WO-000001, DT-000001, AS-000001
    private readonly IdAllocator formulaIds = new("");   // id() in formulas: CO000001
    private readonly FormulaStateStore formulaState = new();
    private readonly HashSet<string> reportedFormulas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> lastGood = new(StringComparer.Ordinal);

    private readonly Dictionary<string, AssetRuntime> assets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FailureRuntime> failureModes = new(StringComparer.Ordinal);
    private readonly List<TechnicianRuntime> technicians;
    private readonly Dictionary<string, PreventiveRuntime> preventive = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> bufferLevels = new(StringComparer.Ordinal);
    private List<WorkOrderRuntime> openWorkOrders = [];
    private long failureCount;

    private readonly List<DesignStateSegment> segments = [];
    private readonly List<DesignFailureRecord> failures = [];
    private readonly List<DesignWarningSegment> warnings = [];
    private readonly List<DesignOccurrence> occurrences = [];
    private readonly List<DesignRuntimeIssue> issues = [];

    // The evaluation in progress (see Evaluate): its random bucket and instance.
    private long evaluationBucket;
    private string evaluationInstance = "";

    public DesignSimulation(PlantDesign design, DateTimeOffset end) : this(design, end, design.StartUtc, fresh: true)
    {
    }

    private DesignSimulation(PlantDesign design, DateTimeOffset end, DateTimeOffset start, bool fresh)
    {
        this.design = design;
        formulas = design.Formulas!;
        this.end = end;
        this.fresh = fresh;
        now = runStart = start;
        calendarUntil = new DateTimeOffset(design.StartUtc.UtcDateTime.Date, TimeSpan.Zero);
        foreach (var asset in design.Assets)
            assets[asset.Id] = new AssetRuntime(asset, design.Areas.First(a => a.Id == asset.Area)) { StateStart = design.StartUtc };
        foreach (var failure in design.Failures)
        {
            // One stream per failure mode: adding or removing a mode never changes another mode's draws.
            var runtime = new FailureRuntime(failure, new PlantRandom(design.Seed, "failure:" + failure.Id)) { WarningSince = design.StartUtc };
            failureModes[failure.Id] = runtime;
            assets[failure.Asset].Failures.Add(runtime);
        }
        technicians = design.People.People.Select(p => new TechnicianRuntime(p)).ToList();
        foreach (var plan in design.Maintenance.Preventive)
        {
            // First due on the plant's first day at startHour, or the next day when that is before the start.
            var first = new DateTimeOffset(design.StartUtc.UtcDateTime.Date.AddHours(plan.StartHour), TimeSpan.Zero);
            while (first < design.StartUtc) first = first.AddDays(1);
            preventive[plan.Id] = new PreventiveRuntime(plan, first);
        }
        foreach (var buffer in design.Buffers) bufferLevels[buffer.Id] = buffer.Initial;
    }

    public DesignRun Execute(DateTimeOffset? snapshotAt)
    {
        if (fresh) Begin();
        DesignSnapshot? snapshot = null;
        while (true)
        {
            long next = NextTicks();
            // Queue the calendar of every day the clock is about to enter.
            while (calendarUntil.UtcTicks <= Math.Min(next, end.UtcTicks))
            {
                ScheduleCalendarDay(calendarUntil);
                calendarUntil = calendarUntil.AddDays(1);
                next = NextTicks();
            }
            if (snapshotAt is { } at && snapshot is null && next >= at.UtcTicks) snapshot = Capture(at);
            if (next >= end.UtcTicks) break;
            events.TryDequeue(out var pending, out var key);
            now = new DateTimeOffset(key.Ticks, TimeSpan.Zero);
            Handle(pending!);
        }
        now = end;
        // Open segments end with the run; no row changes (the rows stay open for the next run).
        foreach (var asset in assets.Values)
        {
            if (end > asset.StateStart) segments.Add(new(asset.Definition.Id, asset.StateStart, end, asset.State.Id, asset.State.Category, asset.StateReason));
            CloseWarnings(asset);
        }
        return new DesignRun(design, runStart, end, changeLog.Changes,
            segments.OrderBy(s => s.Start).ThenBy(s => s.Asset, StringComparer.Ordinal).ToList(),
            failures.ToList(), warnings.OrderBy(w => w.Start).ThenBy(w => w.Failure, StringComparer.Ordinal).ToList(),
            occurrences, issues, snapshot);
    }

    /// <summary>The first instant of a run from the plant start: reference rows, initial states, failure clocks and checks.</summary>
    private void Begin()
    {
        WriteReferenceRows();
        foreach (var failure in failureModes.Values)
            failure.Remaining = failure.Drawn = failure.Random.Exponential(failure.Definition.MtbfHours);
        foreach (var asset in assets.Values) EnterInitialState(asset);
    }

    private long NextTicks() => events.TryPeek(out _, out var key) ? key.Ticks : long.MaxValue;

    private void Handle(DesignEvent e)
    {
        switch (e.Kind)
        {
            case DesignEventKind.Timer: Check(assets[e.Asset!]); break;
            case DesignEventKind.Transition: AfterElapsed(assets[e.Asset!], e.Index, e.Version); break;
            case DesignEventKind.FailureDue: FailureDue(assets[e.Asset!], failureModes[e.Target!], e.Version); break;
            case DesignEventKind.FailureDetected: Detect(assets[e.Asset!], failureModes[e.Target!], e.Index); break;
            case DesignEventKind.WorkOrderAssign: TryAssign(); break;
            case DesignEventKind.ShiftStart: TryAssign(); break;
            case DesignEventKind.WorkOrderStart: StartWork(OpenWorkOrder(e.Target!)); break;
            case DesignEventKind.WorkOrderComplete: CompleteWork(OpenWorkOrder(e.Target!)); break;
            case DesignEventKind.PreventiveDue: PreventiveDue(preventive[e.Target!], e.Index); break;
            default: throw new InvalidOperationException("Unknown design engine event.");
        }
    }

    /// <summary>Queues an event; its time rounds up to a whole second.</summary>
    private void At(DateTimeOffset when, DesignEvent e) =>
        events.Enqueue(e, new EventKey(EventKey.WholeSecondTicks(when), DesignEventOrder.PriorityOf(e.Kind), eventOrder++));

    /// <summary>Queues a calendar event at a fixed calendar order (see <see cref="EventKey.CalendarOrder"/>).</summary>
    private void Calendar(DateTimeOffset when, long order, DesignEvent e) =>
        events.Enqueue(e, new EventKey(EventKey.WholeSecondTicks(when), DesignEventOrder.PriorityOf(e.Kind), order));

    /// <summary>
    /// Queues the shift starts and preventive plans due on one UTC day. Each has a fixed
    /// calendar order, so the day's events do not depend on when they are queued.
    /// </summary>
    private void ScheduleCalendarDay(DateTimeOffset dayStart)
    {
        var day = dayStart.UtcDateTime;
        long dayIndex = (long)(day - design.StartUtc.UtcDateTime.Date).TotalDays;
        var shifts = design.People.Shifts;
        for (int i = 0; i < shifts.Count; i++)
        {
            var when = new DateTimeOffset(day.AddHours(shifts[i].StartHour), TimeSpan.Zero);
            if (when > design.StartUtc)
                Calendar(when, EventKey.CalendarOrder(DesignEventOrder.ShiftGroup, dayIndex, i), new DesignEvent(DesignEventKind.ShiftStart));
        }
        var dayEnd = dayStart.AddDays(1);
        for (int planIndex = 0; planIndex < design.Maintenance.Preventive.Count; planIndex++)
        {
            var plan = preventive[design.Maintenance.Preventive[planIndex].Id];
            for (; plan.NextDue < dayEnd; plan.NextDue += plan.Definition.Every, plan.DueIndex++)
                Calendar(plan.NextDue, EventKey.CalendarOrder(DesignEventOrder.PreventiveGroup, ((long)planIndex << 24) + plan.DueIndex, 0),
                    new DesignEvent(DesignEventKind.PreventiveDue, Target: plan.Definition.Id, Index: plan.DueIndex));
        }
    }

    /// <summary>Writes a row change at the current instant.</summary>
    private void Record(string table, string key, string operation, Dictionary<string, object?> columns) =>
        changeLog.Add(now, table, key, operation, columns);

    /// <summary>
    /// Records something rules can react to. Phase 5 matches each occurrence against the
    /// design's rules at this point, at the instant it happens.
    /// </summary>
    private void Emit(string kind, string target, string? detail, Dictionary<string, object?> fields) =>
        occurrences.Add(new DesignOccurrence(now, kind, target, detail, fields));

    // ---------------- formulas ----------------

    /// <summary>
    /// Evaluates a formula field at the current instant. Random draws are keyed by the
    /// formula, <paramref name="bucket"/> and <paramref name="instance"/>, so they never
    /// depend on what else was evaluated. A run-time failure (no else fallback) is
    /// recorded once per formula as design.formula.runtime and gives null; the caller
    /// then uses its documented fallback.
    /// </summary>
    private FormulaValue? Evaluate(FormulaText field, long bucket, string instance)
    {
        evaluationBucket = bucket;
        evaluationInstance = instance;
        var result = formulas.Get(field).Evaluate(this);
        if (result.Succeeded) return result.Value;
        if (reportedFormulas.Add(field.Path))
            issues.Add(new DesignRuntimeIssue(FormulaResult.RuntimeCode, field.Path, now,
                $"{result.ErrorMessage} The engine used the field's fallback and reports this formula only once; add an else fallback or guard the formula."));
        return null;
    }

    /// <summary>A duration field in minutes; on a run-time failure the last good value of the field, else <paramref name="fallbackMinutes"/>.</summary>
    private double EvaluateMinutes(FormulaText field, long bucket, string instance, double fallbackMinutes)
    {
        if (Evaluate(field, bucket, instance) is { Kind: FormulaValueKind.Number } value && double.IsFinite(value.Number))
        {
            lastGood[field.Path] = value.Number;
            return value.Number;
        }
        return lastGood.TryGetValue(field.Path, out double held) ? held : fallbackMinutes;
    }

    /// <summary>A condition field; false on a run-time failure.</summary>
    private bool EvaluateCondition(FormulaText field, long bucket, string instance) =>
        Evaluate(field, bucket, instance) is { Kind: FormulaValueKind.Boolean, Boolean: true };

    // IFormulaContext: what formulas read. Never throws.

    ulong IFormulaContext.Seed => design.Seed;
    DateTimeOffset IFormulaContext.Now => now;
    DateTimeOffset IFormulaContext.Start => design.StartUtc;
    long IFormulaContext.RandomBucket => evaluationBucket;
    string IFormulaContext.Instance => evaluationInstance;
    FormulaStateStore IFormulaContext.State => formulaState;

    string IFormulaContext.AssetState(string asset) => assets.TryGetValue(asset, out var a) ? a.State.Id : "";

    TimeSpan IFormulaContext.TimeInState(string asset) => assets.TryGetValue(asset, out var a) ? now - a.StateStart : TimeSpan.Zero;

    // Signals are computed from the run in Phase 5; until then a formula that reads one fails at run time.
    FormulaValue IFormulaContext.Signal(string tag) => FormulaValue.Fail("Signal values are not available to engine-time formulas yet (planned for Phase 5 of the 3.0 engine).");

    FormulaValue? IFormulaContext.PreviousSignal(string tag) => null;

    // Phase 4 replaces this with live buffer levels; until then every buffer holds its initial level.
    double IFormulaContext.BufferLevel(string buffer) => bufferLevels.GetValueOrDefault(buffer);

    // Phase 4 runs operations; until then no asset has one (op.active and op.done are false).
    FormulaOperationStatus IFormulaContext.Operation(string asset) => FormulaOperationStatus.Idle;

    FormulaFailureStatus IFormulaContext.Failure(string asset, string? failure)
    {
        if (!assets.TryGetValue(asset, out var a)) return new(false, "", 0);
        double warning = failure is not null
            ? failureModes.TryGetValue(failure, out var mode) ? WarningNow(a, mode) : 0
            : a.Failures.Count == 0 ? 0 : a.Failures.Max(f => WarningNow(a, f));
        return new(a.ActiveFailure is not null, a.ActiveFailure ?? "", warning);
    }

    FormulaWorkOrderStatus IFormulaContext.WorkOrder(string asset)
    {
        if (!assets.TryGetValue(asset, out var a)) return new(false, false, false);
        if (a.ActiveWorkOrder is { } active)
            return new(true, openWorkOrders.FirstOrDefault(w => w.Id == active)?.Started is not null, false);
        return a.LastCompletedWorkOrder is not null ? new(false, true, true) : new(false, false, false);
    }

    // Stories run in Phase 5.
    FormulaStoryStatus IFormulaContext.Story(string story) => new(false, 0);

    // Phase 5 supplies the triggering event and the row of a rule.
    FormulaValue IFormulaContext.EventField(string field, string? argument) => FormulaValue.Fail("No triggering event in this context.");
    FormulaValue IFormulaContext.Row(string column) => FormulaValue.Fail("No table row in this context.");
    FormulaValue? IFormulaContext.Lookup(string table, FormulaValue key, string column) => null;
    FormulaValue? IFormulaContext.Latest(string table, string column) => null;

    string IFormulaContext.NextId(string prefix) => formulaIds.Next(prefix);

    double? IFormulaContext.SignalMean(string tag, TimeSpan window) => null;
    double? IFormulaContext.SignalIntegral(string tag, TimeSpan window) => null;
    double? IFormulaContext.Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window) => null;
}
