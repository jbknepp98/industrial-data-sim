using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

// Buffers: material between assets, starvation and blocking.
//
// A buffer's level changes in two ways: in steps (a batch or cycle takes its inputs at
// its start and puts its outputs at its end) and linearly (continuous operations move
// material at a rate that is constant between events). The engine settles every
// continuous flow at the start of each event (DesignOperations.cs, Settle), so between
// events the level is exactly linear and its history is a list of linear segments.
//
// Limits are exact, not checked on a clock:
//   - When continuous consumers would empty a buffer, a watch event is queued at the
//     last whole second before it empties; there the consumers stop and their assets
//     move to their starved state. A little material (under one second of flow) stays
//     in the buffer, so a level never goes below 0. Producers filling a buffer stop the
//     same way, one second short of capacity, and their assets move to their blocked state.
//   - A batch or cycle starts only when every buffered input holds its quantity, and
//     puts its outputs only when they fit; otherwise its asset waits starved or blocked.
//   - A waiting asset restarts when the material it waits for is back: a continuous
//     consumer when the level reaches the buffer's low mark, a continuous producer when
//     it falls to the high mark, a batch consumer when its quantity is there, a batch
//     holding its outputs when they fit. Restarts that depend on a continuous flow are
//     watch events at the first whole second the level is reached; restarts after a step
//     happen at the instant of the step.
// A starved or blocked asset returns to the run state it was in. An asset without a
// state of that category stays in its run state with the operation stopped.
//
// Lots move through buffers first in, first out: each buffer keeps the quantities of
// the lots in it, oldest first (DesignLots.cs).
internal sealed partial class DesignSimulation
{
    /// <summary>Restarts a waiting continuous operation needs at least this much flow time in its input (seconds), so it cannot stop again at once.</summary>
    private const double MinimumRestartSeconds = 10;
    /// <summary>Waiting assets restarting each other in one instant more often than this means a design loop; the engine stops resolving it and reports it.</summary>
    private const int MaximumResumeRounds = 10_000;
    private const double RateEpsilon = 1e-12;
    private const double OneSecondInHours = 1.0 / 3600;

    private readonly Dictionary<string, BufferRuntime> buffers = new(StringComparer.Ordinal);
    private readonly List<BufferRuntime> changedBuffers = [];
    private readonly List<BufferRuntime> resumeQueue = [];
    private readonly List<DesignBufferSegment> bufferSegments = [];

    /// <summary>Level tolerance of a buffer: float rounding of flows, never a real quantity.</summary>
    private static double Tolerance(BufferRuntime buffer) => 1e-9 * Math.Max(1, buffer.Definition.Capacity);

    /// <summary>
    /// Something about the buffer changes in this instant (its level, its net rate or who
    /// waits on it). Call it before a level step: it remembers the level before the
    /// instant's first change for the level history, and queues a check of the assets
    /// waiting on it.
    /// </summary>
    private void MarkChanged(BufferRuntime buffer)
    {
        if (!buffer.Changed)
        {
            buffer.Changed = true;
            buffer.LevelBeforeChange = buffer.State.Level;
            changedBuffers.Add(buffer);
        }
        if (!buffer.QueuedForResume)
        {
            buffer.QueuedForResume = true;
            resumeQueue.Add(buffer);
        }
    }

    /// <summary>Recomputes a buffer's net continuous rate (active producers minus active consumers) from scratch.</summary>
    private void RecomputeNetRate(BufferRuntime buffer)
    {
        double rate = 0;
        foreach (var (operation, flow) in buffer.Producers)
            if (operation.IsContinuous && operation.State.InProgress) rate += operation.State.ProduceRates[flow];
        foreach (var (operation, flow) in buffer.Consumers)
            if (operation.IsContinuous && operation.State.InProgress) rate -= operation.State.ConsumeRates[flow];
        if (rate != buffer.State.NetRate)
        {
            buffer.State.NetRate = rate;
            MarkChanged(buffer);
        }
    }

    /// <summary>
    /// Ends an event's changes: restarts waiting assets whose material is back (which may
    /// change more buffers, so it repeats until nothing is left), then closes the level
    /// segments of changed buffers and queues their next watch.
    /// </summary>
    private void FlushBuffers()
    {
        int rounds = 0;
        while (resumeQueue.Count > 0)
        {
            if (++rounds > MaximumResumeRounds)
            {
                ReportOnce("design.engine.resume_loop", "$.buffers",
                    "Assets waiting on buffers kept restarting and stopping each other within one instant. The engine stopped resolving it; check the buffers' low and high marks and the operations' quantities.");
                foreach (var queued in resumeQueue) queued.QueuedForResume = false;
                resumeQueue.Clear();
                break;
            }
            var buffer = resumeQueue[0];
            resumeQueue.RemoveAt(0);
            buffer.QueuedForResume = false;
            ResumeWaiters(buffer);
        }
        foreach (var buffer in changedBuffers)
        {
            FinishSegment(buffer);
            ScheduleWatch(buffer);
            buffer.Changed = false;
        }
        changedBuffers.Clear();
    }

    /// <summary>
    /// Closes the buffer's open level segment at the level it had before this instant's
    /// changes and opens a new one, when the level or the net rate changed.
    /// </summary>
    private void FinishSegment(BufferRuntime buffer)
    {
        var state = buffer.State;
        if (state.Level == buffer.LevelBeforeChange && state.NetRate == state.SegmentRate) return;
        if (now > state.SegmentStart)
            RecordBufferSegment(new DesignBufferSegment(buffer.Definition.Id, state.SegmentStart, now, state.SegmentFrom, buffer.LevelBeforeChange));
        state.SegmentStart = now;
        state.SegmentFrom = state.Level;
        state.SegmentRate = state.NetRate;
    }

    /// <summary>
    /// Queues the buffer's next watch: the last whole second before continuous flows
    /// empty or fill it, or the first whole second a waiting asset's restart level is
    /// reached. Only an earlier time than the watch already queued is queued; a watch
    /// that finds nothing to do simply queues the next one. Never depends on the run's
    /// end, so a run resumed from a snapshot queues exactly what a straight run queued.
    /// </summary>
    private void ScheduleWatch(BufferRuntime buffer)
    {
        var state = buffer.State;
        double level = state.Level, rate = state.NetRate, capacity = buffer.Definition.Capacity, tolerance = Tolerance(buffer);
        long best = long.MaxValue;
        void Candidate(double hours, bool floor)
        {
            if (hours < 0) hours = 0;
            if (hours > 1e6) return; // over a century away: nothing to watch
            long ticks = now.UtcTicks + (long)(hours * TimeSpan.TicksPerHour);
            ticks = floor ? ticks - ticks % TimeSpan.TicksPerSecond : EventKey.WholeSecondTicks(new DateTimeOffset(ticks, TimeSpan.Zero));
            best = Math.Min(best, Math.Max(ticks, now.UtcTicks));
        }
        if (rate < -RateEpsilon) Candidate(level / -rate, floor: true);
        if (rate > RateEpsilon) Candidate((capacity - level) / rate, floor: true);
        foreach (var (asset, operation, flow, starved) in Waiters(buffer))
        {
            double threshold = RestartLevel(buffer, operation, flow, starved);
            bool reached = starved ? level >= threshold - tolerance : level <= threshold + tolerance;
            if (reached)
            {
                // Only a continuous restart deferred because it stopped in this very instant waits for the next second.
                if (asset.Hold!.SinceTicks == now.UtcTicks) best = Math.Min(best, now.UtcTicks + TimeSpan.TicksPerSecond);
            }
            else if (starved && rate > RateEpsilon) Candidate((threshold - level) / rate, floor: false);
            else if (!starved && rate < -RateEpsilon) Candidate((level - threshold) / -rate, floor: false);
        }
        if (best == long.MaxValue) return;
        if (best < state.WatchTicks || state.WatchTicks < now.UtcTicks)
        {
            state.WatchTicks = best;
            events.Enqueue(new DesignEvent(DesignEventKind.BufferWatch, Target: buffer.Definition.Id),
                new EventKey(best, DesignEventOrder.PriorityOf(DesignEventKind.BufferWatch), eventOrder++));
        }
    }

    /// <summary>
    /// A buffer watch: continuous consumers stop when the buffer would empty within a
    /// second, continuous producers when it would fill; then the flush restarts any
    /// waiting asset whose level is reached and queues the next watch.
    /// </summary>
    private void Watch(BufferRuntime buffer)
    {
        var state = buffer.State;
        if (state.WatchTicks == now.UtcTicks) state.WatchTicks = long.MaxValue;
        double tolerance = Tolerance(buffer);
        if (state.NetRate < -RateEpsilon && state.Level <= -state.NetRate * OneSecondInHours + tolerance)
            foreach (var (operation, flow) in buffer.Consumers.ToList())
                if (operation.IsContinuous && operation.State.InProgress && operation.State.ConsumeRates[flow] > 0)
                    HoldAsset(operation, StateCategory.Starved, buffer);
        if (state.NetRate > RateEpsilon && buffer.Definition.Capacity - state.Level <= state.NetRate * OneSecondInHours + tolerance)
            foreach (var (operation, flow) in buffer.Producers.ToList())
                if (operation.IsContinuous && operation.State.InProgress && operation.State.ProduceRates[flow] > 0)
                    HoldAsset(operation, StateCategory.Blocked, buffer);
        MarkChanged(buffer);
    }

    /// <summary>
    /// The engine stops an operation for want of material (starved) or room (blocked):
    /// its asset moves to its first state of that category and remembers the run state
    /// to return to. Without such a state the asset keeps its state and the operation
    /// waits stopped (a continuous run ends; a batch simply does not start or holds its outputs).
    /// </summary>
    private void HoldAsset(OperationRuntime operation, StateCategory kind, BufferRuntime buffer)
    {
        var asset = operation.Asset;
        string reason = (kind == StateCategory.Starved ? "starved:" : "blocked:") + buffer.Definition.Id;
        var state = FirstStateOf(asset, kind);
        string? heldFrom = null;
        if (state is not null && asset.State.Category != kind)
        {
            heldFrom = asset.State.Id;
            SetState(asset, state.Id, reason);
        }
        else if (state is not null)
        {
            heldFrom = asset.Hold?.HeldFrom ?? operation.Definition.RunsIn[0];
        }
        else if (operation.IsContinuous)
        {
            StopRun(operation, reason);
        }
        asset.Hold = new AssetHold(kind, operation.Definition.Id, heldFrom, buffer.Definition.Id, now.UtcTicks);
        MarkChanged(buffer);
    }

    /// <summary>
    /// Keeps <see cref="AssetRuntime.Hold"/> in step with the asset's state: entering a
    /// starved or blocked state (by a design transition, a return from repair, or the
    /// engine) means waiting for the operation whose run state the asset came from (else
    /// its first operation); any other state ends the wait. The engine's own holds are
    /// refined by <see cref="HoldAsset"/> right after.
    /// </summary>
    private void UpdateHold(AssetRuntime asset, DesignState previous)
    {
        if (asset.State.Category is not (StateCategory.Starved or StateCategory.Blocked) || asset.Operations.Count == 0)
        {
            // Waiting in place (no starved or blocked state) also ends: entering a run state starts the operation afresh.
            asset.Hold = null;
            return;
        }
        var operation = asset.Operations.FirstOrDefault(o => o.Definition.RunsIn.Contains(previous.Id)) ?? asset.Operations[0];
        string heldFrom = operation.Definition.RunsIn.Contains(previous.Id) ? previous.Id
            : asset.Hold is { HeldFrom: { } earlier } ? earlier : operation.Definition.RunsIn[0];
        asset.Hold = new AssetHold(asset.State.Category, operation.Definition.Id, heldFrom, null, now.UtcTicks);
        foreach (var buffer in asset.State.Category == StateCategory.Starved ? operation.ConsumeBuffers : operation.ProduceBuffers)
            if (buffer is not null) MarkChanged(buffer);
    }

    /// <summary>The assets waiting on a buffer: consumers starved on it and producers blocked on it, with the flow concerned.</summary>
    private IEnumerable<(AssetRuntime Asset, OperationRuntime Operation, int Flow, bool Starved)> Waiters(BufferRuntime buffer)
    {
        foreach (var (operation, flow) in buffer.Consumers)
            if (operation.Asset.Hold is { Kind: StateCategory.Starved } hold && hold.Operation == operation.Definition.Id)
                yield return (operation.Asset, operation, flow, true);
        foreach (var (operation, flow) in buffer.Producers)
            if (operation.Asset.Hold is { Kind: StateCategory.Blocked } hold && hold.Operation == operation.Definition.Id)
                yield return (operation.Asset, operation, flow, false);
    }

    /// <summary>
    /// The level at which a waiting operation can restart on this flow: for a starved
    /// consumer the level must reach it, for a blocked producer fall to it.
    /// </summary>
    private static double RestartLevel(BufferRuntime buffer, OperationRuntime operation, int flow, bool starved)
    {
        var definition = buffer.Definition;
        var state = operation.State;
        if (starved)
        {
            if (operation.IsContinuous) return Math.Max(definition.Low, state.ConsumeRates[flow] * MinimumRestartSeconds * OneSecondInHours);
            double planned = flow < state.PlannedInputs.Count ? state.PlannedInputs[flow] : 0;
            return planned > Tolerance(buffer) ? planned : definition.Low;
        }
        if (!operation.IsContinuous && state.Holding && flow < state.HeldOutputs.Count) return definition.Capacity - state.HeldOutputs[flow];
        return definition.High;
    }

    /// <summary>Checks every asset waiting on the buffer and restarts those whose material or room is back.</summary>
    private void ResumeWaiters(BufferRuntime buffer)
    {
        foreach (var (asset, _, _, _) in Waiters(buffer).ToList())
            if (asset.Hold is not null) TryResume(asset);
    }

    /// <summary>
    /// Restarts a waiting asset when every buffered flow of its operation allows it and the
    /// asset is in service: a held batch puts its outputs, then the asset returns to its run
    /// state (which starts the operation again) or, waiting in place, the operation restarts.
    /// </summary>
    private void TryResume(AssetRuntime asset)
    {
        var hold = asset.Hold!;
        var operation = operations[hold.Operation];
        if (asset.ActiveFailure is not null || asset.PreventiveInProgress) return;
        if (hold.HeldFrom is not null && asset.State.Category != hold.Kind) return;
        if (operation.IsContinuous && hold.SinceTicks == now.UtcTicks) return;
        bool starved = hold.Kind == StateCategory.Starved;
        var list = starved ? operation.ConsumeBuffers : operation.ProduceBuffers;
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] is not { } buffer) continue;
            double threshold = RestartLevel(buffer, operation, i, starved), tolerance = Tolerance(buffer);
            if (starved ? buffer.State.Level < threshold - tolerance : buffer.State.Level > threshold + tolerance) return;
        }
        asset.Hold = null;
        string reason = "resumed:" + (hold.Buffer ?? operation.Definition.Id);
        if (!starved && operation.State.Holding) FinishBatch(operation);
        if (hold.HeldFrom is not null) SetState(asset, hold.HeldFrom, reason);
        else StartOperation(operation);
    }

    // ---------------- lots in buffers (first in, first out) ----------------

    /// <summary>Puts material of a lot (null: untracked material) at the back of the buffer's queue.</summary>
    private static void AddToQueue(List<LotPortion> queue, string? lot, double quantity)
    {
        if (quantity <= 0) return;
        if (queue.Count > 0 && queue[^1].Lot == lot) queue[^1].Quantity += quantity;
        else queue.Add(new LotPortion { Lot = lot, Quantity = quantity });
    }

    /// <summary>
    /// Takes a quantity from the front of a buffer's lot queue, oldest lot first, and
    /// returns what it took by lot. Rounding can leave the queue a hair short of the
    /// level; the shortfall is untracked material.
    /// </summary>
    private static List<LotPortion> TakeFromQueue(List<LotPortion> queue, double quantity)
    {
        var taken = new List<LotPortion>();
        while (quantity > 1e-12 && queue.Count > 0)
        {
            var head = queue[0];
            double part = Math.Min(head.Quantity, quantity);
            AddToQueue(taken, head.Lot, part);
            head.Quantity -= part;
            quantity -= part;
            if (head.Quantity <= 1e-12) queue.RemoveAt(0);
        }
        if (quantity > 1e-12) AddToQueue(taken, null, quantity);
        return taken;
    }

    // ---------------- formula reads ----------------

    double Formula.IFormulaContext.BufferLevel(string buffer) => buffers.TryGetValue(buffer, out var b) ? b.State.Level : 0;

    double Formula.IFormulaContext.BufferNextLot(string buffer)
    {
        if (!buffers.TryGetValue(buffer, out var b)) return 0;
        var lots = b.State.Lots;
        return lots.Count == 0 ? 0 : lots[0].Lot is null ? b.State.Level : Math.Min(lots[0].Quantity, b.State.Level);
    }
}

/// <summary>Material of one lot (or untracked material, Lot null) in a queue.</summary>
internal sealed class LotPortion
{
    public string? Lot { get; set; }
    public double Quantity { get; set; }
}

/// <summary>A buffer's saved state (snapshots serialize it as is).</summary>
internal sealed class BufferState
{
    public string Id { get; set; } = "";
    /// <summary>Level as of the last settle (the current instant during an event).</summary>
    public double Level { get; set; }
    /// <summary>Active continuous producers minus consumers, per hour.</summary>
    public double NetRate { get; set; }
    /// <summary>The open level segment: start, level at its start and the net rate along it.</summary>
    public DateTimeOffset SegmentStart { get; set; }
    public double SegmentFrom { get; set; }
    public double SegmentRate { get; set; }
    /// <summary>The earliest watch event queued for this buffer (long.MaxValue when none).</summary>
    public long WatchTicks { get; set; } = long.MaxValue;
    /// <summary>Lots in the buffer, oldest first.</summary>
    public List<LotPortion> Lots { get; set; } = [];
    /// <summary>Everything put in and taken out since the plant start.</summary>
    public double TotalIn { get; set; }
    public double TotalOut { get; set; }
}

/// <summary>A buffer as it runs: its definition, connections and saved state.</summary>
internal sealed class BufferRuntime(DesignBuffer definition)
{
    public readonly DesignBuffer Definition = definition;
    /// <summary>Operations (and their flow index) that put material in / take it out.</summary>
    public readonly List<(OperationRuntime Operation, int Flow)> Producers = [];
    public readonly List<(OperationRuntime Operation, int Flow)> Consumers = [];
    public BufferState State = new();
    // Per-instant bookkeeping (never saved: a snapshot is taken between events).
    public bool Changed;
    public bool QueuedForResume;
    public double LevelBeforeChange;
}
