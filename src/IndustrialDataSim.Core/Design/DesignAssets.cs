namespace IndustrialDataSim.Core.Design;

// Asset state machines.
//
// A transition fires when its trigger holds while the asset is in its "from" state:
//   - "when" only: the condition is true at a check;
//   - "after" only: the delay, drawn when the state is entered, has elapsed;
//   - both: the delay has elapsed and, from then on, the condition is true at a check.
// Conditions are checked every asset.CheckEvery (default 1 minute, aligned to the plant
// start) and on every event that touches the asset (its failure, the failure's
// detection, a work order starting or finishing on it, an after delay elapsing). When
// several transitions fire at once, the highest priority wins, then the first declared.
// Entering a state never re-checks at the same instant: a new state holds at least until
// the next check or event, so a chain of conditions cannot loop within one instant.
//
// While an asset is out of service (an unrepaired failure, or preventive work in
// progress) no transition may move it into a running-category state: a broken or opened
// machine cannot run, whatever the design's conditions say.
internal sealed partial class DesignSimulation
{
    private static string CategoryText(StateCategory category) => category.ToString().ToLowerInvariant();

    private void EnterInitialState(AssetRuntime asset)
    {
        asset.StateReason = "initial state";
        asset.StateRowId = ids.Next("AS");
        InsertStateRow(asset);
        OnStateEntered(asset);
        // A continuous operation's rate is re-evaluated at the same checks, so an asset with one is checked even without when conditions.
        if (asset.Definition.Transitions.Any(t => t.When is not null) || asset.Operations.Any(o => o.IsContinuous))
            At(now + asset.Definition.CheckEvery, new DesignEvent(DesignEventKind.Timer, Asset: asset.Definition.Id));
        UpdateHold(asset, asset.State);
        foreach (var operation in asset.Operations)
            if (operation.Definition.RunsIn.Contains(asset.State.Id)) StartOperation(operation);
    }

    /// <summary>The periodic check: conditions first (a transition may stop or start operations), then continuous rates; queues the next check.</summary>
    private void Check(AssetRuntime asset)
    {
        EvaluateTransitions(asset, "transition");
        foreach (var operation in asset.Operations) ReevaluateRate(operation);
        At(now + asset.Definition.CheckEvery, new DesignEvent(DesignEventKind.Timer, Asset: asset.Definition.Id));
    }

    /// <summary>An after delay has elapsed (ignored when the asset has left the state since).</summary>
    private void AfterElapsed(AssetRuntime asset, int transition, int version)
    {
        if (version != asset.Version) return;
        asset.ElapsedAfter.Add(transition);
        EvaluateTransitions(asset, "transition");
    }

    /// <summary>Takes the winning transition out of the current state, if any fires now. Returns true when the state changed.</summary>
    private bool EvaluateTransitions(AssetRuntime asset, string reason)
    {
        bool outOfService = asset.ActiveFailure is not null || asset.PreventiveInProgress;
        var transitions = asset.Definition.Transitions;
        DesignTransition? chosen = null;
        for (int i = 0; i < transitions.Count; i++)
        {
            var transition = transitions[i];
            if (transition.From != asset.State.Id) continue;
            if (outOfService && StateOf(asset, transition.To).Category == StateCategory.Running) continue;
            if (transition.After is not null && !asset.ElapsedAfter.Contains(i)) continue;
            if (transition.When is { } when && !EvaluateCondition(when, now.UtcTicks, "")) continue;
            if (chosen is null || transition.Priority > chosen.Priority) chosen = transition;
        }
        if (chosen is null) return false;
        SetState(asset, chosen.To, reason);
        return true;
    }

    private static DesignState StateOf(AssetRuntime asset, string state) => asset.Definition.States.First(s => s.Id == state);

    /// <summary>The asset's first state of a category, or null.</summary>
    private static DesignState? FirstStateOf(AssetRuntime asset, StateCategory category) =>
        asset.Definition.States.FirstOrDefault(s => s.Category == category);

    /// <summary>
    /// Moves the asset into a state: closes the current asset_states row and segment,
    /// pauses or restarts its failure clocks, opens the new row, draws the new state's
    /// after delays and records the asset.state occurrence; then its waiting status follows
    /// the new state and its operations stop, pause, start or resume (DesignOperations.cs).
    /// A move to the current state does nothing.
    /// </summary>
    private void SetState(AssetRuntime asset, string state, string reason)
    {
        var next = StateOf(asset, state);
        if (next.Id == asset.State.Id) return;
        CloseWarnings(asset);
        var previous = asset.State;
        var previousDuration = now - asset.StateStart;
        Record("asset_states", asset.StateRowId, "update", new()
        {
            ["end_utc"] = now, ["duration_minutes"] = Math.Round(previousDuration.TotalMinutes, 1)
        });
        if (now > asset.StateStart)
            segments.Add(new(asset.Definition.Id, asset.StateStart, now, previous.Id, previous.Category, asset.StateReason));
        if (asset.IsRunning) PauseFailureClocks(asset);

        asset.Version++;
        asset.ElapsedAfter.Clear();
        asset.State = next;
        asset.StateStart = now;
        asset.StateReason = reason;
        asset.StateRowId = ids.Next("AS");
        InsertStateRow(asset);
        OnStateEntered(asset);
        Emit("asset.state", asset.Definition.Id, next.Id, new()
        {
            ["asset"] = asset.Definition.Id, ["state"] = next.Id, ["category"] = CategoryText(next.Category),
            ["previousState"] = previous.Id, ["previousDuration"] = previousDuration
        });
        UpdateHold(asset, previous);
        OperationsAfterStateChange(asset, previous);
    }

    /// <summary>Starts the failure clocks of a running state, draws its after delays and opens warning segments.</summary>
    private void OnStateEntered(AssetRuntime asset)
    {
        MarkState(asset);
        if (asset.IsRunning) ResumeFailureClocks(asset);
        var transitions = asset.Definition.Transitions;
        for (int i = 0; i < transitions.Count; i++)
        {
            var transition = transitions[i];
            if (transition.From != asset.State.Id || transition.After is not { } after) continue;
            // Drawn once per entry: the instance is the asset's own state-change count, so
            // re-entering the state draws anew, and other assets' changes never shift the draw.
            double minutes = EvaluateMinutes(after, now.UtcTicks, asset.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), double.NaN);
            if (double.IsNaN(minutes)) continue; // the delay failed: this transition cannot fire by time in this visit
            At(now + TimeSpan.FromMinutes(Math.Max(0, minutes)),
                new DesignEvent(DesignEventKind.Transition, Asset: asset.Definition.Id, Index: i, Version: asset.Version));
        }
        OpenWarnings(asset);
    }

    private void InsertStateRow(AssetRuntime asset) =>
        Record("asset_states", asset.StateRowId, "insert", new()
        {
            ["state_change_id"] = asset.StateRowId, ["asset_id"] = asset.Definition.Id, ["state_id"] = asset.State.Id,
            ["category"] = CategoryText(asset.State.Category), ["start_utc"] = now, ["end_utc"] = null,
            ["duration_minutes"] = null, ["reason"] = asset.StateReason
        });

    // ---------------- failure clocks (running hours) ----------------

    /// <summary>The asset entered a running state: each failure mode's remaining running hours start counting down.</summary>
    private void ResumeFailureClocks(AssetRuntime asset)
    {
        asset.RunningSince = now;
        foreach (var failure in asset.Failures)
        {
            failure.Version++;
            At(now + TimeSpan.FromHours(Math.Max(0, failure.Remaining)),
                new DesignEvent(DesignEventKind.FailureDue, Asset: asset.Definition.Id, Target: failure.Definition.Id, Version: failure.Version));
        }
    }

    /// <summary>The asset left running: the running hours since it started are used up and the pending failure events are void.</summary>
    private void PauseFailureClocks(AssetRuntime asset)
    {
        double hours = (now - asset.RunningSince!.Value).TotalHours;
        foreach (var failure in asset.Failures)
        {
            failure.Remaining -= hours;
            failure.Version++;
        }
        asset.RunningSince = null;
    }

    // ---------------- warning ramps ----------------

    /// <summary>
    /// A failure mode's warning fraction now: 1 while the failure is unrepaired, otherwise
    /// 1 - remaining running hours / lead hours, clamped to 0..1 (0 for a mode without symptoms).
    /// </summary>
    private double WarningNow(AssetRuntime asset, FailureRuntime failure)
    {
        if (failure.Active) return 1;
        if (failure.LeadHours <= 0) return 0;
        double remaining = failure.Remaining - (asset.RunningSince is { } since ? (now - since).TotalHours : 0);
        return Math.Clamp(1 - remaining / failure.LeadHours, 0, 1);
    }

    /// <summary>
    /// Ends each open warning segment of the asset now. The fraction moves only while
    /// the asset runs, so a segment that was not running ends at the value it started with.
    /// While running it is the mode's clock (1 - remaining running hours / lead hours),
    /// which is 0 until the lead time before the failure and then rises in a straight
    /// line: a segment that started at 0 is recorded from the instant the rise began, so
    /// a symptom never creeps up over the days before its lead time. The segment that ends
    /// at a failure ends at the clock's value; a planted (or story) failure that comes
    /// before its clock's due time therefore shows no ramp, only the step to 1.
    /// </summary>
    private void CloseWarnings(AssetRuntime asset)
    {
        foreach (var failure in asset.Failures)
        {
            if (failure.LeadHours <= 0) continue;
            double to = asset.IsRunning && asset.RunningSince is { } since
                ? Math.Clamp(1 - (failure.Remaining - (now - since).TotalHours) / failure.LeadHours, 0, 1)
                : failure.WarningFrom;
            var start = failure.WarningSince;
            if (asset.IsRunning && failure.WarningFrom <= 0 && to > 0)
            {
                // The rise began to * lead hours of running before now.
                var rise = now - TimeSpan.FromHours(to * failure.LeadHours);
                if (rise > start) start = rise;
            }
            if (now > start && (failure.WarningFrom > 0 || to > 0))
                RecordWarning(new(failure.Definition.Id, asset.Definition.Id, start, now, failure.WarningFrom, to));
            failure.WarningSince = now;
        }
    }

    /// <summary>Starts new warning segments from now at the current fractions.</summary>
    private void OpenWarnings(AssetRuntime asset)
    {
        foreach (var failure in asset.Failures)
        {
            failure.WarningSince = now;
            failure.WarningFrom = WarningNow(asset, failure);
        }
    }
}
