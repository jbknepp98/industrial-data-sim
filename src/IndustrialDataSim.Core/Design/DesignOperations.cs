using System.Globalization;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

// Operations: what assets do with material.
//
// An operation runs while its asset is in one of its runsIn states.
//
// Batch and discrete (a batch without phases, timed by cycle):
//   start   when the asset is in a run state, not out of service, no batch is in
//           progress and every buffered input holds its quantity (quantities are
//           evaluated at each attempt; their random draws are keyed by the batch
//           number, so a retry draws the same values). The inputs are taken then,
//           first in, first out by lot; then the duration (or cycle) and phases are
//           evaluated, so they can read op.consumed(...).
//   pause   when the asset leaves its run states (a failure, preventive work, a
//           transition): processing time stops and resumes when it returns.
//   end     after the full processing time: outputs are evaluated and put into their
//           buffers when they fit; otherwise the batch holds them and the asset waits
//           blocked until they fit. Then the asset's conditions are checked (op.done is
//           true now) and, unless a transition moves it, the next batch starts at once.
//   Phases split the batch duration in proportion to their own durations, so the
//   duration formula is the authority and phases give its shape.
//
// Continuous: while the asset is in a run state the operation moves material at
//   rate (per hour) times each flow's quantity (per unit of rate). The rate and flow
//   quantities are evaluated when a run starts and again at every check of the asset
//   (checkEvery), with random draws keyed by the run, so the rate changes only when
//   what it reads changes. Between events every flow is exactly linear: Settle (at the
//   start of every event) moves the material of the time since the last event. A run
//   stops when its asset leaves its run states or a buffer empties or fills (DesignBuffers.cs).
//
// Records: each finished batch, cycle and continuous run is a DesignOperationRecord, with
// its phases' actual spans; operation.started and
// operation.finished occurrences carry the event fields rules read.
internal sealed partial class DesignSimulation
{
    private readonly Dictionary<string, OperationRuntime> operations = new(StringComparer.Ordinal);
    private readonly List<DesignOperationRecord> operationRecords = [];
    /// <summary>The instant every continuous flow has been moved up to.</summary>
    private DateTimeOffset settledAt;
    /// <summary>The operation whose formula is being evaluated (op.* reads it), or null.</summary>
    private OperationRuntime? evaluatingOperation;
    private const double FallbackBatchMinutes = 60;

    /// <summary>Builds the operation runtimes and connects them to their buffers and assets.</summary>
    private void BuildProcess()
    {
        foreach (var buffer in design.Buffers)
            buffers[buffer.Id] = new BufferRuntime(buffer)
            {
                // The initial stock is untracked material at the front of the lot queue (it is used first).
                State = new BufferState
                {
                    Id = buffer.Id, Level = buffer.Initial, SegmentStart = design.StartUtc, SegmentFrom = buffer.Initial,
                    Lots = buffer.Initial > 0 ? [new LotPortion { Lot = null, Quantity = buffer.Initial }] : []
                }
            };
        foreach (var definition in design.Operations)
        {
            var operation = new OperationRuntime(definition, assets[definition.Asset],
                definition.Consumes.Select(f => f.Buffer is { } id ? buffers[id] : null).ToArray(),
                definition.Produces.Select(f => f.Buffer is { } id ? buffers[id] : null).ToArray());
            operation.State.Id = definition.Id;
            operation.State.ConsumeRates = definition.Consumes.Select(_ => 0.0).ToList();
            operation.State.ProduceRates = definition.Produces.Select(_ => 0.0).ToList();
            operations[definition.Id] = operation;
            operation.Asset.Operations.Add(operation);
            for (int i = 0; i < operation.ConsumeBuffers.Length; i++) operation.ConsumeBuffers[i]?.Consumers.Add((operation, i));
            for (int i = 0; i < operation.ProduceBuffers.Length; i++) operation.ProduceBuffers[i]?.Producers.Add((operation, i));
        }
    }

    // ---------------- reacting to asset states ----------------

    /// <summary>
    /// Called after every state change of an asset: operations whose run states the asset
    /// left stop (continuous) or pause (batch); those whose run states it entered start or resume.
    /// </summary>
    private void OperationsAfterStateChange(AssetRuntime asset, DesignState previous)
    {
        foreach (var operation in asset.Operations)
        {
            bool was = operation.Definition.RunsIn.Contains(previous.Id), isIn = operation.Definition.RunsIn.Contains(asset.State.Id);
            ChangeoverAfterStateChange(operation, isIn);
            if (was && !isIn)
            {
                if (operation.IsContinuous) StopRun(operation, "left " + previous.Id);
                else PauseBatch(operation);
            }
            else if (!was && isIn)
            {
                StartOperation(operation);
            }
        }
    }

    /// <summary>Starts (or resumes) an operation whose asset is in one of its run states.</summary>
    private void StartOperation(OperationRuntime operation)
    {
        var asset = operation.Asset;
        if (!operation.Definition.RunsIn.Contains(asset.State.Id) || asset.ActiveFailure is not null || asset.PreventiveInProgress) return;
        if (operation.IsContinuous) StartRun(operation);
        else if (!operation.State.InProgress) TryStartBatch(operation);
        else if (!operation.State.Holding) ResumeBatch(operation);
        else PutHeldOutputs(operation);
    }

    /// <summary>
    /// A batch holding its outputs is back in a run state without the engine's restart
    /// (for example repaired after failing while blocked): put the outputs if they fit
    /// now and go on, else wait blocked again.
    /// </summary>
    private void PutHeldOutputs(OperationRuntime operation)
    {
        var state = operation.State;
        for (int i = 0; i < state.HeldOutputs.Count; i++)
            if (operation.ProduceBuffers[i] is { } buffer && buffer.State.Level + state.HeldOutputs[i] > buffer.Definition.Capacity + Tolerance(buffer))
            {
                HoldAsset(operation, StateCategory.Blocked, buffer);
                return;
            }
        FinishBatch(operation);
        if (operation.Asset.Hold is null) NextBatch(operation);
    }

    // ---------------- batch and discrete ----------------

    private void TryStartBatch(OperationRuntime operation)
    {
        var state = operation.State;
        var definition = operation.Definition;
        if (definition.Orders is not null && state.Order is null && SelectOrder(operation)) return; // a changeover runs first
        int number = state.Number + 1;
        var planned = new List<double>(definition.Consumes.Count);
        for (int i = 0; i < definition.Consumes.Count; i++)
            planned.Add(Math.Max(0, EvaluateNumber(operation, definition.Consumes[i].Quantity, number, 0)));
        state.PlannedInputs = planned;
        for (int i = 0; i < planned.Count; i++)
        {
            if (operation.ConsumeBuffers[i] is not { } buffer) continue;
            double tolerance = Tolerance(buffer);
            if (planned[i] <= tolerance || buffer.State.Level < planned[i] - tolerance)
            {
                HoldAsset(operation, StateCategory.Starved, buffer);
                return;
            }
        }

        state.Number = number;
        state.InProgress = true;
        state.Holding = false;
        state.Started = now;
        state.Consumed = new(StringComparer.Ordinal);
        state.Produced = new(StringComparer.Ordinal);
        state.MainInput = [];
        state.LotParents = [];
        state.HeldOutputs = [];
        state.InputLot = null;
        for (int i = 0; i < planned.Count; i++)
        {
            var flow = definition.Consumes[i];
            Count(state.Consumed, flow.Material, planned[i]);
            Count(state.TotalConsumed, flow.Material, planned[i]);
            if (operation.ConsumeBuffers[i] is not { } buffer) continue;
            MarkChanged(buffer); // before the step: the level history closes at the level before it
            var taken = TakeFromQueue(buffer.State.Lots, planned[i]);
            buffer.State.Level -= planned[i];
            buffer.State.TotalOut += planned[i];
            foreach (var portion in taken) if (portion.Lot is not null) AddToQueue(state.LotParents, portion.Lot, portion.Quantity);
            if (i == operation.MainInput) { state.MainInput = taken; state.InputLot = taken.FirstOrDefault(p => p.Lot is not null)?.Lot; }
        }
        state.Lot = definition.LotPrefix is { } prefix ? lotIds.Next(prefix) : null;
        state.LotStart = now;

        // Timing after the inputs, so a duration may read op.consumed("material").
        var timing = definition.Duration ?? definition.Cycle!;
        state.DurationMinutes = Math.Max(0, EvaluateMinutesOf(operation, timing, number, FallbackBatchMinutes));
        var raw = definition.Phases.Select(p => Math.Max(0, EvaluateMinutesOf(operation, p.Duration, number, 0))).ToList();
        double sum = raw.Sum();
        state.PhaseMinutes = raw.Select(r => sum > 0 ? r / sum * state.DurationMinutes : state.DurationMinutes / raw.Count).ToList();
        state.ProcessedMinutes = 0;
        state.Stretches = [];
        state.RunningSince = now;
        state.Version++;
        At(now + TimeSpan.FromMinutes(state.DurationMinutes), new DesignEvent(DesignEventKind.OperationEnd, Target: definition.Id, Version: state.Version));
        BeginEpisode(operation);
        Emit("operation.started", definition.Id, null, OperationFields(operation, TimeSpan.FromMinutes(state.DurationMinutes)));
    }

    private void PauseBatch(OperationRuntime operation)
    {
        var state = operation.State;
        if (!state.InProgress || state.Holding || state.RunningSince is not { } since) return;
        state.ProcessedMinutes += (now - since).TotalMinutes;
        if (now > since) state.Stretches.Add(new BatchStretch { Start = since, End = now });
        state.RunningSince = null;
        EpisodePaused(operation);
        state.Version++; // the pending end is void; resuming queues a new one
    }

    private void ResumeBatch(OperationRuntime operation)
    {
        var state = operation.State;
        if (state.RunningSince is not null) return;
        state.RunningSince = now;
        state.Version++;
        EpisodeResumed(operation);
        double remaining = Math.Max(0, state.DurationMinutes - state.ProcessedMinutes);
        At(now + TimeSpan.FromMinutes(remaining), new DesignEvent(DesignEventKind.OperationEnd, Target: operation.Definition.Id, Version: state.Version));
    }

    /// <summary>A batch or cycle has had its full processing time: put the outputs, or hold them until they fit.</summary>
    private void BatchEnd(OperationRuntime operation, int version)
    {
        var state = operation.State;
        if (version != state.Version || !state.InProgress || state.Holding) return;
        if (state.RunningSince is { } since && now > since) state.Stretches.Add(new BatchStretch { Start = since, End = now });
        state.RunningSince = null;
        state.ProcessedMinutes = state.DurationMinutes;
        EpisodePaused(operation);
        var outputs = operation.Definition.Produces.Select(f => Math.Max(0, EvaluateNumber(operation, f.Quantity, state.Number, 0))).ToList();
        state.HeldOutputs = outputs;
        for (int i = 0; i < outputs.Count; i++)
        {
            if (operation.ProduceBuffers[i] is not { } buffer) continue;
            if (buffer.State.Level + outputs[i] > buffer.Definition.Capacity + Tolerance(buffer))
            {
                state.Holding = true;
                EpisodeHolding(operation);
                HoldAsset(operation, StateCategory.Blocked, buffer);
                return;
            }
        }
        FinishBatch(operation);
        if (operation.Asset.Hold is null) NextBatch(operation);
    }

    /// <summary>
    /// Puts a batch's outputs (in <see cref="OperationState.HeldOutputs"/>) into their
    /// buffers, completes its lot and records it. The first output is the lot (a lot
    /// prefix) or carries the lots of the main input through in proportion (no prefix).
    /// </summary>
    private void FinishBatch(OperationRuntime operation)
    {
        var state = operation.State;
        var definition = operation.Definition;
        var outputs = state.HeldOutputs;
        for (int i = 0; i < outputs.Count; i++)
        {
            var flow = definition.Produces[i];
            Count(state.Produced, flow.Material, outputs[i]);
            Count(state.TotalProduced, flow.Material, outputs[i]);
            CreditOrder(operation, flow.Material, outputs[i]);
            if (operation.ProduceBuffers[i] is not { } buffer) continue;
            MarkChanged(buffer); // before the step, as above
            foreach (var portion in OutputPortions(operation, i, outputs[i])) AddToQueue(buffer.State.Lots, portion.Lot, portion.Quantity);
            buffer.State.Level += outputs[i];
            buffer.State.TotalIn += outputs[i];
        }
        state.InProgress = false;
        state.Holding = false;
        state.HeldOutputs = [];
        state.LastFinished = now;
        EndEpisode(operation);
        var record = new DesignOperationRecord(definition.Id, operation.Asset.Definition.Id, state.Number, state.Lot, state.InputLot, state.Order, state.Started, now,
            new Dictionary<string, double>(state.Consumed, StringComparer.Ordinal), new Dictionary<string, double>(state.Produced, StringComparer.Ordinal), PhaseSpans(operation));
        operationRecords.Add(record);
        Emit("operation.finished", definition.Id, null, OperationFields(operation, now - state.Started));
        if (state.Lot is not null && outputs.Count > 0) CompleteLot(operation, state.Lot, outputs[0], state.LotStart ?? state.Started);
        state.Lot = null;
        CheckOrderComplete(operation);
    }

    /// <summary>
    /// After a batch or cycle has put its outputs: the end of a batch touches the asset, so
    /// its conditions are checked first (a bioreactor's "culture -> turnaround when
    /// op.done" ends a run of batches); only when no transition moves it does the next
    /// batch start at once.
    /// </summary>
    private void NextBatch(OperationRuntime operation)
    {
        if (EvaluateTransitions(operation.Asset, "transition")) return;
        StartOperation(operation);
    }

    /// <summary>How a produced quantity of flow <paramref name="flow"/> splits into lots.</summary>
    private static List<LotPortion> OutputPortions(OperationRuntime operation, int flow, double quantity)
    {
        var state = operation.State;
        if (flow != 0) return [new LotPortion { Lot = null, Quantity = quantity }];
        if (state.Lot is not null) return [new LotPortion { Lot = state.Lot, Quantity = quantity }];
        double total = state.MainInput.Sum(p => p.Quantity);
        if (total <= 0) return [new LotPortion { Lot = null, Quantity = quantity }];
        return state.MainInput.Select(p => new LotPortion { Lot = p.Lot, Quantity = quantity * p.Quantity / total }).ToList();
    }

    /// <summary>The batch's phases laid onto the wall-clock stretches it actually ran in.</summary>
    private static List<DesignPhaseSpan> PhaseSpans(OperationRuntime operation)
    {
        var state = operation.State;
        var spans = new List<DesignPhaseSpan>();
        if (state.PhaseMinutes.Count == 0) return spans;
        double phaseStart = 0;
        for (int p = 0; p < state.PhaseMinutes.Count; p++)
        {
            double phaseEnd = phaseStart + state.PhaseMinutes[p];
            // The last phase ends with the batch (its end event rounds up to a whole second).
            var end = p == state.PhaseMinutes.Count - 1 && state.Stretches.Count > 0 ? state.Stretches[^1].End : WallTime(state, phaseEnd);
            spans.Add(new DesignPhaseSpan(operation.Definition.Phases[p].Id, WallTime(state, phaseStart), end));
            phaseStart = phaseEnd;
        }
        return spans;
    }

    /// <summary>The wall-clock instant a batch had processed <paramref name="minutes"/>.</summary>
    private static DateTimeOffset WallTime(OperationState state, double minutes)
    {
        double before = 0;
        foreach (var stretch in state.Stretches)
        {
            double length = (stretch.End - stretch.Start).TotalMinutes;
            if (minutes <= before + length) return stretch.Start + TimeSpan.FromMinutes(minutes - before);
            before += length;
        }
        return state.Stretches.Count > 0 ? state.Stretches[^1].End : state.Started;
    }

    // ---------------- continuous ----------------

    /// <summary>Starts a continuous run when its buffered inputs are not empty and its outputs not full.</summary>
    private void StartRun(OperationRuntime operation)
    {
        var state = operation.State;
        var definition = operation.Definition;
        if (state.InProgress) return;
        if (definition.Orders is not null && state.Order is null && SelectOrder(operation)) return;
        EvaluateRates(operation, now, state.Number + 1);
        for (int i = 0; i < operation.ConsumeBuffers.Length; i++)
            if (operation.ConsumeBuffers[i] is { } input && state.ConsumeRates[i] > 0 &&
                input.State.Level <= state.ConsumeRates[i] * OneSecondInHours + Tolerance(input))
            {
                HoldAsset(operation, StateCategory.Starved, input);
                return;
            }
        for (int i = 0; i < operation.ProduceBuffers.Length; i++)
            if (operation.ProduceBuffers[i] is { } output && state.ProduceRates[i] > 0 &&
                output.Definition.Capacity - output.State.Level <= state.ProduceRates[i] * OneSecondInHours + Tolerance(output))
            {
                HoldAsset(operation, StateCategory.Blocked, output);
                return;
            }
        state.Number++;
        state.InProgress = true;
        state.Started = now;
        state.Consumed = new(StringComparer.Ordinal);
        state.Produced = new(StringComparer.Ordinal);
        state.InputLot = operation.MainInput >= 0 ? operation.ConsumeBuffers[operation.MainInput]!.State.Lots.FirstOrDefault(p => p.Lot is not null)?.Lot : null;
        OpenLotWindow(operation);
        BeginEpisode(operation);
        foreach (var buffer in operation.ConsumeBuffers.Concat(operation.ProduceBuffers)) if (buffer is not null) RecomputeNetRate(buffer);
        Emit("operation.started", definition.Id, null, OperationFields(operation, TimeSpan.Zero));
        ScheduleBoundary(operation);
    }

    /// <summary>Ends a continuous run: its open lot completes, the run is recorded and its flows stop.</summary>
    private void StopRun(OperationRuntime operation, string reason)
    {
        var state = operation.State;
        if (!state.InProgress) return;
        state.InProgress = false;
        state.LastFinished = now;
        state.Version++; // void the pending boundary
        EndEpisode(operation);
        foreach (var buffer in operation.ConsumeBuffers.Concat(operation.ProduceBuffers)) if (buffer is not null) RecomputeNetRate(buffer);
        var definition = operation.Definition;
        operationRecords.Add(new DesignOperationRecord(definition.Id, operation.Asset.Definition.Id, state.Number, state.Lot, state.InputLot, state.Order, state.Started, now,
            new Dictionary<string, double>(state.Consumed, StringComparer.Ordinal), new Dictionary<string, double>(state.Produced, StringComparer.Ordinal), []));
        Emit("operation.finished", definition.Id, null, OperationFields(operation, now - state.Started));
        CloseLotWindow(operation);
        CheckOrderComplete(operation);
    }

    /// <summary>Re-evaluates a running continuous operation's rate (at each check of its asset); a change re-plans its buffers and boundary.</summary>
    private void ReevaluateRate(OperationRuntime operation)
    {
        var state = operation.State;
        if (!operation.IsContinuous || !state.InProgress) return;
        var consumes = state.ConsumeRates.ToList();
        var produces = state.ProduceRates.ToList();
        EvaluateRates(operation, state.Started, state.Number);
        if (consumes.SequenceEqual(state.ConsumeRates) && produces.SequenceEqual(state.ProduceRates)) return;
        foreach (var buffer in operation.ConsumeBuffers.Concat(operation.ProduceBuffers)) if (buffer is not null) RecomputeNetRate(buffer);
        ScheduleBoundary(operation);
    }

    /// <summary>
    /// Evaluates the rate and the per-unit flow quantities. Random draws are keyed by the
    /// run (its start and number), so re-evaluating within a run changes the rate only
    /// when what it reads (buffer levels, states, time) changes.
    /// </summary>
    private void EvaluateRates(OperationRuntime operation, DateTimeOffset runStart, int run)
    {
        var definition = operation.Definition;
        var state = operation.State;
        long bucket = runStart.UtcTicks;
        string instance = run.ToString(CultureInfo.InvariantCulture);
        double rate = Math.Max(0, EvaluateNumberAt(operation, definition.Rate!, bucket, instance, 0));
        for (int i = 0; i < definition.Consumes.Count; i++)
            state.ConsumeRates[i] = rate * Math.Max(0, EvaluateNumberAt(operation, definition.Consumes[i].Quantity, bucket, instance, 0));
        for (int i = 0; i < definition.Produces.Count; i++)
            state.ProduceRates[i] = rate * Math.Max(0, EvaluateNumberAt(operation, definition.Produces[i].Quantity, bucket, instance, 0));
        state.Rate = rate;
    }

    /// <summary>
    /// Moves the material of every running continuous operation from the last settle to
    /// now: inputs leave their buffers oldest lot first, outputs enter theirs as the
    /// operation's lot or carrying the main input's lots through, and what is made of an
    /// ordered material counts toward the current order. Called at the start of every
    /// event, so levels and amounts are exact at every instant the engine acts. Levels are
    /// never clamped (a clamp would lose material): within one settle a consumer may be
    /// moved before its producer, and the limits hold for the sum (DesignBuffers.cs).
    /// </summary>
    private void Settle()
    {
        double hours = (now - settledAt).TotalHours;
        settledAt = now;
        if (hours <= 0) return;
        foreach (var operation in operations.Values)
        {
            if (!operation.IsContinuous || !operation.State.InProgress) continue;
            var state = operation.State;
            var definition = operation.Definition;
            List<LotPortion> main = [];
            for (int i = 0; i < definition.Consumes.Count; i++)
            {
                double amount = state.ConsumeRates[i] * hours;
                if (amount <= 0) continue;
                Count(state.Consumed, definition.Consumes[i].Material, amount);
                Count(state.TotalConsumed, definition.Consumes[i].Material, amount);
                if (operation.ConsumeBuffers[i] is not { } buffer) continue;
                var taken = TakeFromQueue(buffer.State.Lots, amount);
                buffer.State.Level -= amount;
                buffer.State.TotalOut += amount;
                if (definition.LotPrefix is not null)
                    foreach (var portion in taken) if (portion.Lot is not null) AddToQueue(state.LotParents, portion.Lot, portion.Quantity);
                if (i == operation.MainInput) main = taken;
            }
            for (int i = 0; i < definition.Produces.Count; i++)
            {
                double amount = state.ProduceRates[i] * hours;
                if (amount <= 0) continue;
                var flow = definition.Produces[i];
                Count(state.Produced, flow.Material, amount);
                Count(state.TotalProduced, flow.Material, amount);
                CreditOrder(operation, flow.Material, amount);
                List<LotPortion> portions;
                if (i != 0) portions = [new LotPortion { Lot = null, Quantity = amount }];
                else if (definition.LotPrefix is { } prefix)
                {
                    if (state.Lot is null)
                    {
                        state.Lot = lotIds.Next(prefix);
                        EpisodeLot(operation);
                    }
                    state.LotQuantity += amount;
                    portions = [new LotPortion { Lot = state.Lot, Quantity = amount }];
                }
                else
                {
                    double total = main.Sum(p => p.Quantity);
                    portions = total > 0 ? main.Select(p => new LotPortion { Lot = p.Lot, Quantity = amount * p.Quantity / total }).ToList()
                        : [new LotPortion { Lot = null, Quantity = amount }];
                }
                if (operation.ProduceBuffers[i] is not { } buffer) continue;
                foreach (var portion in portions) AddToQueue(buffer.State.Lots, portion.Lot, portion.Quantity);
                buffer.State.Level += amount;
                buffer.State.TotalIn += amount;
            }
        }
    }

    /// <summary>
    /// Queues the instant a running continuous operation reaches its lot size or
    /// completes its current order (whichever is first), at its first produced flow's rate.
    /// </summary>
    private void ScheduleBoundary(OperationRuntime operation)
    {
        var state = operation.State;
        state.Version++;
        if (!state.InProgress || operation.Definition.Produces.Count == 0) return;
        double rate = state.ProduceRates[0];
        if (rate <= RateEpsilon) return;
        double remaining = double.PositiveInfinity;
        if (state.LotTarget is { } target) remaining = Math.Max(0, target - state.LotQuantity);
        if (CurrentOrder(operation) is { } order && order.Material == operation.Definition.Produces[0].Material)
            remaining = Math.Min(remaining, Math.Max(0, order.Quantity - order.Produced));
        if (double.IsInfinity(remaining) || remaining / rate > 1e6) return;
        At(now + TimeSpan.FromHours(remaining / rate), new DesignEvent(DesignEventKind.OperationBoundary, Target: operation.Definition.Id, Version: state.Version));
    }

    /// <summary>A continuous operation reached its lot size or completed its order.</summary>
    private void Boundary(OperationRuntime operation, int version)
    {
        var state = operation.State;
        if (version != state.Version || !state.InProgress) return;
        if (state.LotTarget is { } target && state.LotQuantity >= target - 1e-9 * Math.Max(1, target))
        {
            CloseLotWindow(operation);
            OpenLotWindow(operation);
        }
        if (CheckOrderComplete(operation) && operation.Definition.Orders is not null && SelectOrder(operation)) return; // changeover stopped the run
        ScheduleBoundary(operation);
    }

    // ---------------- formulas of operations ----------------

    /// <summary>Evaluates a number of a batch (keyed by the batch number) with op reading this operation.</summary>
    private double EvaluateNumber(OperationRuntime operation, FormulaText field, int number, double fallback) =>
        EvaluateNumberAt(operation, field, number, "", fallback);

    private double EvaluateNumberAt(OperationRuntime operation, FormulaText field, long bucket, string instance, double fallback)
    {
        var previous = evaluatingOperation;
        evaluatingOperation = operation;
        try
        {
            if (Evaluate(field, bucket, instance) is { Kind: FormulaValueKind.Number } value && double.IsFinite(value.Number))
            {
                lastGood[field.Path] = value.Number;
                return value.Number;
            }
            return lastGood.TryGetValue(field.Path, out double held) ? held : fallback;
        }
        finally { evaluatingOperation = previous; }
    }

    private double EvaluateMinutesOf(OperationRuntime operation, FormulaText field, int number, double fallback)
    {
        var previous = evaluatingOperation;
        evaluatingOperation = operation;
        try { return EvaluateMinutes(field, number, "", fallback); }
        finally { evaluatingOperation = previous; }
    }

    private static void Count(Dictionary<string, double> totals, string material, double amount) =>
        totals[material] = totals.GetValueOrDefault(material) + amount;

    /// <summary>The event fields of operation.started and operation.finished (see the format's event table).</summary>
    private Dictionary<string, object?> OperationFields(OperationRuntime operation, TimeSpan duration)
    {
        var state = operation.State;
        var phases = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        for (int i = 0; i < operation.Definition.Phases.Count && i < state.PhaseMinutes.Count; i++)
            phases[operation.Definition.Phases[i].Id] = TimeSpan.FromMinutes(state.PhaseMinutes[i]);
        return new()
        {
            ["asset"] = operation.Asset.Definition.Id, ["operation"] = operation.Definition.Id, ["lot"] = state.Lot ?? "",
            ["inputLot"] = state.InputLot ?? "", ["duration"] = duration, ["order"] = state.Order ?? "",
            ["consumed"] = new Dictionary<string, double>(state.Consumed, StringComparer.Ordinal),
            ["produced"] = new Dictionary<string, double>(state.Produced, StringComparer.Ordinal),
            ["phaseTime"] = phases
        };
    }

    /// <summary>
    /// What op.* reads: the operation a formula of an operation belongs to, else the
    /// asset's operation in progress, else the one that finished last.
    /// </summary>
    FormulaOperationStatus IFormulaContext.Operation(string asset)
    {
        OperationRuntime? operation = evaluatingOperation is { } current && current.Asset.Definition.Id == asset ? current : null;
        if (operation is null && assets.TryGetValue(asset, out var runtime))
            operation = runtime.Operations.FirstOrDefault(o => o.State.InProgress)
                ?? runtime.Operations.Where(o => o.State.LastFinished is not null).MaxBy(o => o.State.LastFinished);
        return operation is null ? FormulaOperationStatus.Idle : Status(operation);
    }

    private FormulaOperationStatus Status(OperationRuntime operation)
    {
        var state = operation.State;
        var definition = operation.Definition;
        string material = definition.Produces.Count > 0 ? definition.Produces[0].Material : "";
        if (operation.IsContinuous)
        {
            double progress = state.InProgress && state.LotTarget is { } target && target > 0 ? Math.Clamp(state.LotQuantity / target, 0, 1) : 0;
            return new FormulaOperationStatus(definition.Id, state.InProgress, !state.InProgress && state.LastFinished is not null,
                state.InProgress ? now - state.Started : TimeSpan.Zero, progress, "", TimeSpan.Zero, 0, material, state.Lot ?? "", state.Consumed, state.Produced);
        }
        if (!state.InProgress)
            return new FormulaOperationStatus(definition.Id, false, state.LastFinished is not null, TimeSpan.Zero, 0, "", TimeSpan.Zero, 0, material, "",
                state.Consumed, state.Produced);
        double processed = state.ProcessedMinutes + (state.RunningSince is { } since ? (now - since).TotalMinutes : 0);
        double batchProgress = state.DurationMinutes > 0 ? Math.Clamp(processed / state.DurationMinutes, 0, 1) : 1;
        string phase = "";
        double phaseElapsed = 0, phaseProgress = 0, start = 0;
        if (!state.Holding)
            for (int i = 0; i < state.PhaseMinutes.Count; i++)
            {
                double end = start + state.PhaseMinutes[i];
                if (processed < end || i == state.PhaseMinutes.Count - 1)
                {
                    phase = definition.Phases[i].Id;
                    phaseElapsed = Math.Max(0, processed - start);
                    phaseProgress = state.PhaseMinutes[i] > 0 ? Math.Clamp(phaseElapsed / state.PhaseMinutes[i], 0, 1) : 1;
                    break;
                }
                start = end;
            }
        return new FormulaOperationStatus(definition.Id, !state.Holding && state.RunningSince is not null, state.Holding, now - state.Started,
            state.Holding ? 1 : batchProgress, phase, TimeSpan.FromMinutes(phaseElapsed), phaseProgress, material, state.Lot ?? "", state.Consumed, state.Produced);
    }
}

/// <summary>A stretch of wall-clock time a batch was processing.</summary>
internal sealed class BatchStretch
{
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset End { get; set; }
}

/// <summary>An operation's saved state (snapshots serialize it as is). Which fields are used depends on the mode.</summary>
internal sealed class OperationState
{
    public string Id { get; set; } = "";
    /// <summary>Batches, cycles or continuous runs started; keys their random draws.</summary>
    public int Number { get; set; }
    /// <summary>A batch or cycle is between its start and the end of its outputs; a continuous run is running.</summary>
    public bool InProgress { get; set; }
    /// <summary>A batch has processed but its outputs do not fit yet.</summary>
    public bool Holding { get; set; }
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? LastFinished { get; set; }
    /// <summary>Bumps to void a pending end or boundary event.</summary>
    public int Version { get; set; }

    // Batch and discrete.
    public double DurationMinutes { get; set; }
    public double ProcessedMinutes { get; set; }
    public DateTimeOffset? RunningSince { get; set; }
    public List<double> PhaseMinutes { get; set; } = [];
    public List<BatchStretch> Stretches { get; set; } = [];
    /// <summary>Input quantities of the batch being started (the waiting threshold while starved).</summary>
    public List<double> PlannedInputs { get; set; } = [];
    /// <summary>Output quantities evaluated at the batch's end (held while blocked).</summary>
    public List<double> HeldOutputs { get; set; } = [];

    // Continuous.
    public double Rate { get; set; }
    public List<double> ConsumeRates { get; set; } = [];
    public List<double> ProduceRates { get; set; } = [];

    // Amounts of the current (or last) batch or run, and since the plant start.
    public Dictionary<string, double> Consumed { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> Produced { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> TotalConsumed { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> TotalProduced { get; set; } = new(StringComparer.Ordinal);

    // Lots: the open output lot, where its material came from, and the main input's lots (for pass-through).
    public string? Lot { get; set; }
    public DateTimeOffset? LotStart { get; set; }
    public double LotQuantity { get; set; }
    public double? LotTarget { get; set; }
    public int LotCount { get; set; }
    public List<LotPortion> LotParents { get; set; } = [];
    public List<LotPortion> MainInput { get; set; } = [];
    public string? InputLot { get; set; }

    // Orders and changeovers.
    public string? Order { get; set; }
    public string? ChangeoverValue { get; set; }
    public string? ChangeoverReturn { get; set; }
    public bool ChangeoverOwed { get; set; }
    public bool ChangeoverPending { get; set; }
    public int ChangeoverVersion { get; set; }
}

/// <summary>An operation as it runs: its definition, asset, buffers per flow (null for an unlimited source or sink) and saved state.</summary>
internal sealed class OperationRuntime(DesignOperation definition, AssetRuntime asset, BufferRuntime?[] consumeBuffers, BufferRuntime?[] produceBuffers)
{
    public readonly DesignOperation Definition = definition;
    public readonly AssetRuntime Asset = asset;
    public readonly BufferRuntime?[] ConsumeBuffers = consumeBuffers;
    public readonly BufferRuntime?[] ProduceBuffers = produceBuffers;
    /// <summary>The first buffered input: its lots pass through an operation without a lot prefix. -1 when it has none.</summary>
    public readonly int MainInput = Array.FindIndex(consumeBuffers, b => b is not null);
    public bool IsContinuous => Definition.Mode == OperationMode.Continuous;
    public OperationState State = new();
}
