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
/// <param name="Planted">The caller planted it (<see cref="DesignRunOptions.PlantedFailures"/>); its run hours are 0 and the mode's clock was not redrawn.</param>
public sealed record DesignFailureRecord(long Number, string Failure, string Asset, double RunHoursToFailure, DateTimeOffset FailedUtc,
    DateTimeOffset? DetectedUtc, DateTimeOffset? RepairedUtc, string DowntimeId, string? WorkOrderId, double LeadHours, bool Planted = false)
{
    /// <summary>The story event ("story.event") that caused this failure, or null for a natural or caller-planted one.</summary>
    public string? Story { get; init; }
    /// <summary>
    /// The occurrence of a recurring story that caused this failure (1, 2, ...); 0 for a
    /// one-time story's failure (and in snapshots written before recurring stories).
    /// </summary>
    public int StoryOccurrence { get; init; }
}

/// <summary>
/// The warning fraction (<c>failure.warning</c>) of one failure mode over [Start, End),
/// moving linearly from <see cref="From"/> to <see cref="To"/>. It is 1 - remaining
/// running hours / lead hours, clamped to 0..1, so it rises only while the asset runs,
/// holds while it does not, and is 1 from the failure until the repair. Only segments
/// where the fraction is above zero are recorded; a ramp that starts inside a running
/// stretch is recorded from where it starts. Signals read it (with story degrade ramps)
/// through the run's timeline.
/// </summary>
public sealed record DesignWarningSegment(string Failure, string Asset, DateTimeOffset Start, DateTimeOffset End, double From, double To)
{
    /// <summary>The fraction at an instant inside the segment.</summary>
    public double At(DateTimeOffset utc) =>
        End <= Start ? To : From + (To - From) * Math.Clamp((utc - Start).TotalSeconds / (End - Start).TotalSeconds, 0, 1);
}

/// <summary>
/// Something that happened in the plant that rules and quality checks react to: its event
/// pattern family (<see cref="Kind"/>: <c>operation.started</c>, <c>asset.state</c>,
/// <c>failure.detected</c>, <c>lot.created</c>, <c>demand</c>, <c>quality.result</c>,
/// <c>story</c>, <c>timer</c> ...), the id it is about, the detail (the state for
/// asset.state, the event for story) and the event fields formulas read as
/// <c>event.*</c> (durations as TimeSpan; every event has <c>time</c>).
/// </summary>
public sealed record DesignOccurrence(DateTimeOffset Utc, string Kind, string Target, string? Detail, IReadOnlyDictionary<string, object?> Fields);

/// <summary>
/// A buffer's level over [Start, End), moving linearly from <see cref="From"/> to
/// <see cref="To"/> (continuous flows are constant between events; batch steps start a
/// new segment). Signals read it through <see cref="DesignRun.BufferLevelAt"/>.
/// </summary>
public sealed record DesignBufferSegment(string Buffer, DateTimeOffset Start, DateTimeOffset End, double From, double To)
{
    /// <summary>The level at an instant inside the segment.</summary>
    public double At(DateTimeOffset utc) =>
        End <= Start ? To : From + (To - From) * Math.Clamp((utc - Start).TotalSeconds / (End - Start).TotalSeconds, 0, 1);
}

/// <summary>One phase of a batch over the wall-clock time it actually took (a pause stretches it).</summary>
public sealed record DesignPhaseSpan(string Phase, DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// One finished batch, cycle or continuous run: its number (1, 2, 3 ... per operation),
/// output lot (the last lot of a continuous run), main input lot, order, wall-clock span,
/// amounts by material and, for a batch with phases, the phases' spans.
/// </summary>
public sealed record DesignOperationRecord(string Operation, string Asset, int Number, string? Lot, string? InputLot, string? Order,
    DateTimeOffset Start, DateTimeOffset End, IReadOnlyDictionary<string, double> Consumed, IReadOnlyDictionary<string, double> Produced,
    IReadOnlyList<DesignPhaseSpan> Phases);

/// <summary>A lot a parent contributed to, with the quantity of the parent used.</summary>
public sealed record DesignLotParent(string Lot, double Quantity);

/// <summary>A complete lot: what made it, how much, when, from which parent lots and for which order.</summary>
public sealed record DesignLotRecord(string Lot, string Material, string Operation, string Asset, double Quantity,
    DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<DesignLotParent> Parents, string? Order);

/// <summary>An order of an orders generator: who worked it, when, and how much of it was made (Completed null while open).</summary>
public sealed record DesignOrderRecord(string Demand, string Order, string Material, double Quantity, DateTimeOffset Arrived, DateTimeOffset? Due,
    string? Operation, DateTimeOffset? Started, DateTimeOffset? Completed, double Produced);

/// <summary>One firing of a demand generator: its sequence, quantity, due time and the key of the row it wrote.</summary>
public sealed record DesignDemandRecord(string Demand, DateTimeOffset Utc, long Sequence, double Quantity, DateTimeOffset? Due, string Key);

/// <summary>What an operation consumed and produced of a material since the plant start.</summary>
public sealed record DesignMaterialTotal(string Operation, string Material, double Consumed, double Produced);

/// <summary>A buffer's mass balance since the plant start: initial + in - out = final.</summary>
public sealed record DesignBufferTotal(string Buffer, double Initial, double In, double Out, double Final);

/// <summary>
/// A failure the caller plants at an instant (a test hook, and the mechanism Phase 5
/// stories use): the mode fails then whatever its running hours say, unless it is already
/// failed or its asset is out of service (reported as design.engine.planted_failure_skipped).
/// <paramref name="RepairMinutes"/> fixes the repair time instead of drawing the mode's mttr.
/// </summary>
public sealed record DesignPlantedFailure(string Failure, DateTimeOffset AtUtc, double? RepairMinutes = null);

/// <summary>Optional inputs of a run.</summary>
public sealed record DesignRunOptions
{
    /// <summary>Failures to plant. A run from the plant start queues them; a run resumed from a snapshot already has them in its queue.</summary>
    public IReadOnlyList<DesignPlantedFailure> PlantedFailures { get; init; } = [];
}

/// <summary>A run-time problem the engine recorded (once per formula), for example <c>design.formula.runtime</c>.</summary>
public sealed record DesignRuntimeIssue(string Code, string Path, DateTimeOffset Utc, string Message);

/// <summary>
/// The complete 3.0 engine state at <see cref="AtUtc"/>: every event at or after it is
/// still pending, every earlier one has run. Resuming from it gives exactly the changes,
/// segments and failures a straight run gives after <see cref="AtUtc"/>. <see cref="State"/>
/// is versioned JSON; a snapshot of a version <see cref="DesignEngine.CanResumeFrom"/> does not accept is refused, never interpreted.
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
    /// <summary>Buffer level history (segments open at the run's end end with it).</summary>
    public IReadOnlyList<DesignBufferSegment> BufferSegments { get; init; } = [];
    /// <summary>Finished batches, cycles and continuous runs, in the order they finished.</summary>
    public IReadOnlyList<DesignOperationRecord> OperationRecords { get; init; } = [];
    /// <summary>Complete lots, in the order they completed.</summary>
    public IReadOnlyList<DesignLotRecord> Lots { get; init; } = [];
    /// <summary>Orders completed during the run (in completion order), then orders still open at its end.</summary>
    public IReadOnlyList<DesignOrderRecord> Orders { get; init; } = [];
    /// <summary>Every firing of a demand generator.</summary>
    public IReadOnlyList<DesignDemandRecord> DemandRecords { get; init; } = [];
    /// <summary>Each operation's consumed and produced amounts by material since the plant start, at the run's end.</summary>
    public IReadOnlyList<DesignMaterialTotal> MaterialTotals { get; init; } = [];
    /// <summary>Each buffer's in, out and final level since the plant start, at the run's end.</summary>
    public IReadOnlyList<DesignBufferTotal> BufferTotals { get; init; } = [];
    /// <summary>Every quality result, in the order taken.</summary>
    public IReadOnlyList<DesignQualityResult> QualityResults { get; init; } = [];
    /// <summary>Every row a rule wrote, in order (the rows themselves are in <see cref="Changes"/>).</summary>
    public IReadOnlyList<DesignRuleWrite> RuleWrites { get; init; } = [];
    /// <summary>The moments of the story events that fired during the run.</summary>
    public IReadOnlyList<DesignStoryMoment> StoryMoments { get; init; } = [];

    /// <summary>The engine's timeline of the run (what signals read); kept with the run so tags can be sampled after it.</summary>
    internal DesignSimulation? Timeline { get; init; }

    private DesignSignals? signals;

    /// <summary>The run's tags as a pure function of the instant (created on first use).</summary>
    public DesignSignals Signals => signals ??= new DesignSignals(this);

    /// <summary>A buffer's level at an instant from <see cref="BufferSegments"/>; NaN where no segment covers the instant.</summary>
    public double BufferLevelAt(string buffer, DateTimeOffset utc)
    {
        foreach (var segment in BufferSegments)
            if (segment.Buffer == buffer && segment.Start <= utc && utc < segment.End) return segment.At(utc);
        return double.NaN;
    }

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
/// Phase 3: asset state machines (<c>when</c> conditions checked every
/// <see cref="DesignAsset.CheckEvery"/> and on every event touching the asset, <c>after</c>
/// delays as timers), failure modes with one random stream each (time to failure in
/// running hours), detection, corrective and preventive work orders, technician
/// assignment by skill and shift, the core tables and snapshots.
/// Phase 4: batch, discrete and continuous operations moving material through buffers
/// (exact between events), starvation and blocking, lots and genealogy, demand generators
/// and the order dispatcher with changeovers, and latest() over the rows the engine writes.
/// Phase 5: rules writing domain rows (DesignRecords.cs), tags as a pure function of the
/// run (DesignTimeline.cs, DesignSignals.cs), quality checks and holds (DesignQuality.cs),
/// stories and their moments (DesignStories.cs); the preview is DesignPreview.cs.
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
    public const int EngineVersion = 4;

    /// <summary>
    /// The snapshot versions this engine resumes from. Version 4 changed only what a snapshot
    /// keeps of old rule-written rows (keys, and the columns formulas can read); a version 3
    /// snapshot holds a superset of that, so it still resumes exactly. Anything else is refused.
    /// </summary>
    public static bool CanResumeFrom(int snapshotVersion) => snapshotVersion is 3 or EngineVersion;

    /// <summary>
    /// Runs the design from its start, or from <paramref name="from"/>, to
    /// <paramref name="endUtc"/>. With <paramref name="snapshotAtUtc"/> (strictly between
    /// the run's start and end) also captures the engine state at that instant.
    /// </summary>
    /// <exception cref="ArgumentException">The design was not loaded by <see cref="DesignLoader"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The end or snapshot time is outside the run.</exception>
    /// <exception cref="DesignSnapshotException">The snapshot is from another engine version or another design.</exception>
    /// <exception cref="ArgumentException">A planted failure names no failure mode, or is given with a snapshot.</exception>
    public static DesignRun Run(PlantDesign design, DateTimeOffset endUtc, DesignSnapshot? from = null, DateTimeOffset? snapshotAtUtc = null,
        DesignRunOptions? options = null)
    {
        if (design.Formulas is null)
            throw new ArgumentException("The design has no compiled formulas. Load it with DesignLoader.Load; the engine runs only validated designs.", nameof(design));
        var start = from?.AtUtc ?? design.StartUtc;
        if (endUtc <= design.StartUtc) throw new ArgumentOutOfRangeException(nameof(endUtc), "End the run after the plant start (anchor minus backfill).");
        if (endUtc <= start) throw new ArgumentOutOfRangeException(nameof(endUtc), "End the run after the snapshot time.");
        if (snapshotAtUtc is { } at && (at <= start || at >= endUtc))
            throw new ArgumentOutOfRangeException(nameof(snapshotAtUtc), "Capture a snapshot strictly between the run's start and end.");
        var planted = options?.PlantedFailures ?? [];
        foreach (var failure in planted)
            if (design.Failures.All(f => f.Id != failure.Failure))
                throw new ArgumentException($"Planted failure '{failure.Failure}' is not a failure mode of the design. Plant one of: {string.Join(", ", design.Failures.Select(f => f.Id))}.", nameof(options));
        if (planted.Count > 0 && from is not null)
            throw new ArgumentException("Plant failures in the run from the plant start; a run resumed from a snapshot already has them queued.", nameof(options));
        var simulation = from is null ? new DesignSimulation(design, endUtc) { Planted = planted } : DesignSimulation.Restore(design, endUtc, from);
        return simulation.Execute(snapshotAtUtc);
    }
}

/// <summary>
/// One run of a design. Split over several files by concern: this file has the clock,
/// the event loop and the formula context; DesignAssets.cs the state machines;
/// DesignMaintenance.cs failures and work orders; DesignCoreRows.cs the core-table rows;
/// DesignBuffers.cs buffers, starvation and blocking; DesignOperations.cs batch, discrete
/// and continuous operations; DesignLots.cs lots and genealogy; DesignDemand.cs demand,
/// orders and changeovers; DesignRecords.cs rules; DesignQuality.cs quality checks and
/// holds; DesignStories.cs stories; DesignTimeline.cs the history signals read;
/// DesignSnapshot.cs capture and restore. After the run the object stays with the
/// DesignRun as its timeline (read-only from then on).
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
    private readonly Dictionary<long, double> plantedRepairs = new();
    private List<WorkOrderRuntime> openWorkOrders = [];
    private long failureCount;

    private readonly List<DesignStateSegment> segments = [];
    private readonly List<DesignFailureRecord> failures = [];
    private readonly List<DesignWarningSegment> warnings = [];
    private readonly List<DesignOccurrence> occurrences = [];
    private readonly List<DesignRuntimeIssue> issues = [];

    /// <summary>Failures planted by the caller (queued by <see cref="Begin"/> only).</summary>
    public IReadOnlyList<DesignPlantedFailure> Planted { get; init; } = [];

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
        BuildProcess();
        BuildDemand();
        BuildStories();
        settledAt = start;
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
            Settle();
            Handle(pending!);
            FlushBuffers();
        }
        now = end;
        Settle();
        foreach (var buffer in buffers.Values)
            if (end > buffer.State.SegmentStart)
                RecordBufferSegment(new(buffer.Definition.Id, buffer.State.SegmentStart, end, buffer.State.SegmentFrom, buffer.State.Level));
        // Open segments end with the run; no row changes (the rows stay open for the next run).
        foreach (var asset in assets.Values)
        {
            if (end > asset.StateStart) segments.Add(new(asset.Definition.Id, asset.StateStart, end, asset.State.Id, asset.State.Category, asset.StateReason));
            CloseWarnings(asset);
        }
        return new DesignRun(design, runStart, end, changeLog.Changes,
            segments.OrderBy(s => s.Start).ThenBy(s => s.Asset, StringComparer.Ordinal).ToList(),
            failures.ToList(), warnings.OrderBy(w => w.Start).ThenBy(w => w.Failure, StringComparer.Ordinal).ToList(),
            occurrences, issues, snapshot)
        {
            BufferSegments = bufferSegments.OrderBy(s => s.Start).ThenBy(s => s.Buffer, StringComparer.Ordinal).ToList(),
            OperationRecords = operationRecords,
            Lots = lotRecords,
            Orders = orderRecords.Concat(demands.Values.SelectMany(d => d.State.Open).Select(o => o.ToRecord(null))).ToList(),
            DemandRecords = demandRecords,
            MaterialTotals = operations.Values.SelectMany(o => o.State.TotalConsumed.Keys.Union(o.State.TotalProduced.Keys).Order(StringComparer.Ordinal)
                .Select(m => new DesignMaterialTotal(o.Definition.Id, m, o.State.TotalConsumed.GetValueOrDefault(m), o.State.TotalProduced.GetValueOrDefault(m)))).ToList(),
            BufferTotals = buffers.Values.Select(b => new DesignBufferTotal(b.Definition.Id, b.Definition.Initial, b.State.TotalIn, b.State.TotalOut, b.State.Level)).ToList(),
            QualityResults = qualityResults,
            RuleWrites = ruleWrites,
            StoryMoments = BuildMoments(),
            Timeline = this
        };
    }

    /// <summary>The first instant of a run from the plant start: reference rows, planted failures, initial states (which start operations), failure clocks and checks.</summary>
    private void Begin()
    {
        WriteReferenceRows();
        foreach (var failure in failureModes.Values)
            failure.Remaining = failure.Drawn = failure.Random.Exponential(failure.Definition.MtbfHours);
        foreach (var planted in Planted.Where(p => p.AtUtc >= design.StartUtc).OrderBy(p => p.AtUtc))
        {
            var failure = failureModes[planted.Failure];
            At(planted.AtUtc, new DesignEvent(DesignEventKind.PlantedFailure, Asset: failure.Definition.Asset, Target: failure.Definition.Id,
                Minutes: planted.RepairMinutes is { } minutes && minutes > 0 ? minutes : 0));
        }
        ScheduleStories();
        ScheduleTimers();
        foreach (var asset in assets.Values) EnterInitialState(asset);
        FlushBuffers();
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
            case DesignEventKind.OperationEnd: BatchEnd(operations[e.Target!], e.Version); break;
            case DesignEventKind.OperationBoundary: Boundary(operations[e.Target!], e.Version); break;
            case DesignEventKind.BufferWatch: Watch(buffers[e.Target!]); break;
            case DesignEventKind.ChangeoverDone: ChangeoverDone(operations[e.Target!], e.Version); break;
            case DesignEventKind.DemandDue: DemandDue(demands[e.Target!]); break;
            case DesignEventKind.PlantedFailure: PlantedFailure(assets[e.Asset!], failureModes[e.Target!], e.Minutes); break;
            case DesignEventKind.PatternTimer: TimerDue(e.Target!); break;
            case DesignEventKind.StoryEvent: StoryEventDue(e.Target!, e.Index, e.Occurrence); break;
            case DesignEventKind.StoryFailure: StoryFailure(e.Target!, e.Index, e.Version, e.Occurrence); break;
            case DesignEventKind.StoryOccurrence: StoryOccurrenceDue(e.Target!, e.Occurrence); break;
            case DesignEventKind.HoldRelease: ReleaseHold(e.Target!); break;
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
        ScheduleDemandDay(dayStart, dayIndex);
    }

    /// <summary>Writes a row change at the current instant (and keeps the table's latest row for latest()).</summary>
    private void Record(string table, string key, string operation, Dictionary<string, object?> columns)
    {
        changeLog.Add(now, table, key, operation, columns);
        TrackLatest(table, key, operation, columns);
        TrackRow(table, key, operation, columns);
    }

    /// <summary>Records an engine issue once per code and path.</summary>
    private void ReportOnce(string code, string path, string message)
    {
        if (reportedFormulas.Add(code + "|" + path)) issues.Add(new DesignRuntimeIssue(code, path, now, message));
    }

    /// <summary>
    /// Records something that happened and lets the design react at once, at this
    /// instant: the matching rules run in declaration order (DesignRecords.cs), then the
    /// matching quality checks (DesignQuality.cs), whose results are emitted in turn.
    /// Every event carries event.time.
    /// </summary>
    private void Emit(string kind, string target, string? detail, Dictionary<string, object?> fields)
    {
        fields["time"] = now;
        occurrences.Add(new DesignOccurrence(now, kind, target, detail, fields));
        if (++emitDepth > MaximumEmitDepth)
        {
            ReportOnce("design.engine.event_loop", "$.quality", "Quality checks kept triggering each other at one instant (a check listening to its own results). The engine stopped following the chain; make checks listen to other events.");
        }
        else
        {
            DispatchRules(kind, target, detail, fields);
            RunQuality(kind, target, detail, fields);
        }
        emitDepth--;
    }

    private int emitDepth;
    private const int MaximumEmitDepth = 16;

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

    private SignalEngine? signalEngine;

    /// <summary>
    /// Tags as engine-time formulas (rules, quality, transitions, rates) read them: from
    /// the timeline, at samples strictly before now, which no later change of this instant
    /// can alter. So signal("tag") is the tag's last published sample, exactly what a
    /// historian holds, and mean() and integral() cover the samples of the window.
    /// </summary>
    private SignalEngine Signals => signalEngine ??= new SignalEngine(this, design, (code, path, _, message) => ReportOnce(code, path, message));

    FormulaValue IFormulaContext.Signal(string tag) =>
        Signals.ReadBefore(tag, now.UtcTicks) ?? FormulaValue.Fail($"Signal {tag} has no sample before this instant yet.");

    FormulaValue? IFormulaContext.PreviousSignal(string tag) => Signals.ReadBefore(tag, now.UtcTicks);

    // BufferLevel and BufferNextLot: DesignBuffers.cs. Operation: DesignOperations.cs.

    FormulaFailureStatus IFormulaContext.Failure(string asset, string? failure)
    {
        if (!assets.TryGetValue(asset, out var a)) return new(false, "", 0);
        double warning = failure is not null
            ? failureModes.TryGetValue(failure, out var mode) ? Math.Max(WarningNow(a, mode), StoryWarning(failure, now)) : 0
            : a.Failures.Count == 0 ? 0 : a.Failures.Max(f => Math.Max(WarningNow(a, f), StoryWarning(f.Definition.Id, now)));
        return new(a.ActiveFailure is not null, a.ActiveFailure ?? "", warning);
    }

    FormulaWorkOrderStatus IFormulaContext.WorkOrder(string asset)
    {
        if (!assets.TryGetValue(asset, out var a)) return new(false, false, false);
        if (a.ActiveWorkOrder is { } active)
            return new(true, openWorkOrders.FirstOrDefault(w => w.Id == active)?.Started is not null, false);
        return a.LastCompletedWorkOrder is not null ? new(false, true, true) : new(false, false, false);
    }

    // Story: DesignStories.cs. EventField and Latest: DesignDemand.cs. Row and Lookup: DesignRecords.cs.

    string IFormulaContext.NextId(string prefix) => formulaIds.Next(prefix);

    double? IFormulaContext.SignalMean(string tag, TimeSpan window) => Signals.Window(tag, window, now.UtcTicks, integral: false);
    double? IFormulaContext.SignalIntegral(string tag, TimeSpan window) => Signals.Window(tag, window, now.UtcTicks, integral: true);
    // KPI aggregates are evaluated by the preview over a finished run (DesignPreview.cs).
    double? IFormulaContext.Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window) => null;
}
