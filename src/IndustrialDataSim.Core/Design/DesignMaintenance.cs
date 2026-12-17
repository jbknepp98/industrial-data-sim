using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Design;

// Failures and maintenance.
//
// failure (running hours used up) -> the asset goes down, downtime row
//   -> detection minutes later: corrective work order (created)
//   -> a free technician on shift with the skill is assigned (assigned)
//   -> 5-20 minutes later they arrive (in_progress)
//   -> mttr minutes later the repair is done (completed): downtime closed, asset back.
// Preventive plans raise a work order when due; when its technician arrives the asset is
// taken out of service into the plan's maintenance state for the work's duration.
//
// Randomness never depends on the order work happens in: each failure mode has its own
// stream for times to failure, and the n-th repair of a mode (or the n-th run of a plan)
// draws its response and work times from streams keyed by that mode or plan and n, so
// adding a failure mode never moves another mode's draws.
internal sealed partial class DesignSimulation
{
    private const double MinimumResponseMinutes = 5, MaximumResponseMinutes = 20;
    private const double FallbackWorkMinutes = 60;

    private WorkOrderRuntime OpenWorkOrder(string id) => openWorkOrders.First(w => w.Id == id);

    /// <summary>A failure mode's running hours are used up (unless its clock was paused or restarted since).</summary>
    private void FailureDue(AssetRuntime asset, FailureRuntime failure, int version)
    {
        if (version != failure.Version || !asset.IsRunning) return;
        StartFailure(asset, failure, planted: false, repairMinutes: 0);
    }

    /// <summary>
    /// A failure the caller planted: it happens now whatever the mode's running hours say
    /// (its clock is left as it is), unless the mode is already failed or the asset is out
    /// of service, which is reported once and skipped.
    /// </summary>
    private void PlantedFailure(AssetRuntime asset, FailureRuntime failure, double repairMinutes)
    {
        if (failure.Active || asset.ActiveFailure is not null || asset.PreventiveInProgress)
        {
            issues.Add(new DesignRuntimeIssue("design.engine.planted_failure_skipped", "$.failures", now,
                $"The planted failure {failure.Definition.Id} was skipped: {asset.Definition.Id} was already failed or under preventive work at that instant. Plant it at another time."));
            return;
        }
        StartFailure(asset, failure, planted: true, repairMinutes);
    }

    /// <summary>The asset fails: downtime row, down state, detection queued; a natural failure redraws the mode's clock.</summary>
    private void StartFailure(AssetRuntime asset, FailureRuntime failure, bool planted, double repairMinutes, string? story = null, int storyOccurrence = 0)
    {
        failure.Active = true;
        failure.Occurrences++;
        asset.ActiveFailure = failure.Definition.Id;
        asset.LastCompletedWorkOrder = null; // a new out-of-service episode begins
        asset.ReturnState = asset.State.Id;
        string downtime = ids.Next("DT");
        long number = ++failureCount;
        // A story failure is planted like a caller's (the mode's clock is kept) but marked with its story event instead.
        failures.Add(new DesignFailureRecord(number, failure.Definition.Id, asset.Definition.Id, planted ? 0 : failure.Drawn, now, null, null, downtime, null,
            failure.LeadHours, planted && story is null) { Story = story, StoryOccurrence = storyOccurrence });
        FailureSpanStarted(asset, failure.Definition.Id);
        if (planted && repairMinutes > 0) plantedRepairs[number] = repairMinutes;
        Record("downtime_events", downtime, "insert", new()
        {
            ["downtime_id"] = downtime, ["asset_id"] = asset.Definition.Id, ["area_id"] = asset.Area.Id, ["category"] = "unplanned",
            ["reason"] = failure.Definition.Name, ["failure_id"] = failure.Definition.Id, ["start_utc"] = now, ["detected_utc"] = null,
            ["end_utc"] = null, ["duration_minutes"] = null
        });
        // The design's own transition (for example "melting -> down when failure.active")
        // decides the down state; when none fires, the engine uses the first down state.
        EvaluateTransitions(asset, failure.Definition.Id);
        if (asset.State.Category is not (StateCategory.Down or StateCategory.Maintenance))
            SetState(asset, FirstStateOf(asset, StateCategory.Down)!.Id, failure.Definition.Id);
        // The next time to failure counts from the repair (the clock is paused while down).
        // A planted failure leaves the clock (and the mode's stream) as it was.
        if (!planted) failure.Remaining = failure.Drawn = failure.Random.Exponential(failure.Definition.MtbfHours);
        At(now + TimeSpan.FromMinutes(failure.Definition.DetectionMinutes),
            new DesignEvent(DesignEventKind.FailureDetected, Asset: asset.Definition.Id, Target: failure.Definition.Id, Index: (int)number));
    }

    /// <summary>The failure is noticed: the downtime gets its detection time and a corrective work order is raised.</summary>
    private void Detect(AssetRuntime asset, FailureRuntime failure, long number)
    {
        int slot = failures.FindIndex(f => f.Number == number);
        var record = failures[slot];
        var order = new WorkOrderRuntime
        {
            Id = ids.Next("WO"), Asset = asset.Definition.Id, Kind = "corrective", Failure = failure.Definition.Id, FailureNumber = number,
            Skill = failure.Definition.Skill, Priority = "high", Description = failure.Definition.Name, Created = now,
            Occurrence = failure.Occurrences, DowntimeId = record.DowntimeId, DowntimeStart = record.FailedUtc,
            RepairMinutes = plantedRepairs.Remove(number, out double planted) ? planted : null
        };
        failures[slot] = record with { DetectedUtc = now, WorkOrderId = order.Id };
        Record("downtime_events", record.DowntimeId, "update", new() { ["detected_utc"] = now });
        CreateWorkOrder(order, "Failure detected: " + failure.Definition.Name);
        asset.ActiveWorkOrder = order.Id;
        WorkSpanActive(asset, order);
        Emit("failure.detected", failure.Definition.Id, null, new()
        {
            ["failure"] = failure.Definition.Id, ["asset"] = asset.Definition.Id, ["downtime"] = record.DowntimeId, ["workOrder"] = order.Id,
            ["downtimeDuration"] = now - record.FailedUtc
        });
        EvaluateTransitions(asset, order.Id);
    }

    /// <summary>A preventive plan is due: raise its work order unless the previous one is still open (plans never stack).</summary>
    /// <param name="dueIndex">Which due date of the plan this is (0, 1, 2 ...); keys the work's random draws.</param>
    private void PreventiveDue(PreventiveRuntime plan, int dueIndex)
    {
        if (plan.OpenWorkOrder is not null) return;
        var definition = plan.Definition;
        var order = new WorkOrderRuntime
        {
            Id = ids.Next("WO"), Asset = definition.Asset, Kind = "preventive", Plan = definition.Id, Skill = definition.Skill,
            Priority = "low", Description = definition.Name, Created = now, Occurrence = dueIndex
        };
        plan.OpenWorkOrder = order.Id;
        CreateWorkOrder(order, "Preventive work due");
    }

    private void CreateWorkOrder(WorkOrderRuntime order, string note)
    {
        openWorkOrders.Add(order);
        Record("work_orders", order.Id, "insert", new()
        {
            ["work_order_id"] = order.Id, ["asset_id"] = order.Asset, ["failure_id"] = order.Failure, ["kind"] = order.Kind,
            ["priority"] = order.Priority, ["status"] = "created", ["created_utc"] = now, ["assigned_to"] = null,
            ["started_utc"] = null, ["completed_utc"] = null, ["downtime_id"] = order.DowntimeId, ["description"] = order.Description
        });
        StatusChange(order, "created", note);
        QueueAssign();
    }

    /// <summary>Writes a work_order_status row (key: work order id plus a two-digit count).</summary>
    private void StatusChange(WorkOrderRuntime order, string status, string note)
    {
        order.Status = status;
        string key = FormattableString.Invariant($"{order.Id}-{++order.StatusCount:00}");
        Record("work_order_status", key, "insert", new()
        {
            ["status_id"] = key, ["work_order_id"] = order.Id, ["status"] = status, ["changed_utc"] = now,
            ["changed_by"] = order.Technician, ["note"] = note
        });
    }

    /// <summary>Queues one assignment pass at this instant, after every other change of the instant.</summary>
    private void QueueAssign()
    {
        if (assignQueuedTicks == now.UtcTicks) return;
        assignQueuedTicks = now.UtcTicks;
        At(now, new DesignEvent(DesignEventKind.WorkOrderAssign));
    }

    /// <summary>
    /// Gives waiting work orders to free technicians who are on shift and have the skill
    /// (the 2.0 rule): corrective before preventive, then oldest, then by id; among
    /// technicians, the one with the fewest completed orders, then by person id. Preventive
    /// work on an asset with an unrepaired failure waits for the repair. An order with no
    /// eligible technician waits for one to finish or for the next shift.
    /// </summary>
    private void TryAssign()
    {
        string shift = ShiftAt(now).Id;
        foreach (var order in openWorkOrders.Where(w => w.Technician is null && w.Status != "completed")
                     .OrderByDescending(w => w.Priority == "high" ? 1 : 0).ThenBy(w => w.Created).ThenBy(w => w.Id, StringComparer.Ordinal).ToList())
        {
            if (order.Kind == "preventive" && assets[order.Asset].ActiveFailure is not null) continue;
            var technician = technicians.Where(t => !t.Busy && t.Person.Shift == shift && t.Person.Skills.Contains(order.Skill))
                .OrderBy(t => t.Completed).ThenBy(t => t.Person.Id, StringComparer.Ordinal).FirstOrDefault();
            if (technician is null) continue;
            technician.Busy = true;
            order.Technician = technician.Person.Id;
            string drawKey = order.Kind == "corrective" ? $"repair:{order.Failure}:{order.Occurrence}" : $"preventive:{order.Plan}:{order.Occurrence}";
            var work = order.Kind == "corrective" ? failureModes[order.Failure!].Definition.Mttr : preventive[order.Plan!].Definition.Duration;
            order.WorkMinutes = order.RepairMinutes ?? Math.Max(1, EvaluateMinutes(work, 0, drawKey, FallbackWorkMinutes));
            double response = new PlantRandom(design.Seed, "response:" + drawKey).Uniform(MinimumResponseMinutes, MaximumResponseMinutes);
            Record("work_orders", order.Id, "update", new() { ["status"] = "assigned", ["assigned_to"] = order.Technician });
            StatusChange(order, "assigned", "Assigned to " + technician.Person.Name);
            At(now + TimeSpan.FromMinutes(response), new DesignEvent(DesignEventKind.WorkOrderStart, Target: order.Id));
        }
    }

    /// <summary>The technician arrives. Preventive work takes the asset out of service now (or waits when the asset has failed meanwhile).</summary>
    private void StartWork(WorkOrderRuntime order)
    {
        var asset = assets[order.Asset];
        if (order.Kind == "preventive")
        {
            if (asset.ActiveFailure is not null)
            {
                // The asset failed while the technician was on the way: release them; the work waits for the repair.
                var technician = technicians.First(t => t.Person.Id == order.Technician);
                technician.Busy = false;
                order.Technician = null;
                Record("work_orders", order.Id, "update", new() { ["status"] = "waiting", ["assigned_to"] = null });
                StatusChange(order, "waiting", "Asset is down for a failure; the preventive work waits for the repair");
                QueueAssign();
                return;
            }
            var plan = preventive[order.Plan!].Definition;
            asset.LastCompletedWorkOrder = null; // a new out-of-service episode begins
            asset.ReturnState = asset.State.Id;
            asset.PreventiveInProgress = true;
            asset.ActiveWorkOrder = order.Id;
            WorkSpanActive(asset, order);
            order.DowntimeId = ids.Next("DT");
            order.DowntimeStart = now;
            Record("downtime_events", order.DowntimeId, "insert", new()
            {
                ["downtime_id"] = order.DowntimeId, ["asset_id"] = asset.Definition.Id, ["area_id"] = asset.Area.Id, ["category"] = "planned",
                ["reason"] = plan.Name, ["failure_id"] = null, ["start_utc"] = now, ["detected_utc"] = now, ["end_utc"] = null, ["duration_minutes"] = null
            });
            var hold = plan.State is { } state ? StateOf(asset, state)
                : FirstStateOf(asset, StateCategory.Maintenance) ?? FirstStateOf(asset, StateCategory.Down)!;
            SetState(asset, hold.Id, order.Id);
        }
        order.Started = now;
        WorkSpanStarted(asset, order);
        var update = new Dictionary<string, object?> { ["status"] = "in_progress", ["started_utc"] = now };
        if (order.Kind == "preventive") update["downtime_id"] = order.DowntimeId;
        Record("work_orders", order.Id, "update", update);
        StatusChange(order, "in_progress", "Technician on site; work started");
        if (order.Kind == "corrective") EvaluateTransitions(asset, order.Id);
        At(now + TimeSpan.FromMinutes(order.WorkMinutes), new DesignEvent(DesignEventKind.WorkOrderComplete, Target: order.Id));
    }

    /// <summary>
    /// The work is done: the technician is free, the downtime closes, the failure (if any)
    /// is repaired and the asset returns to service. The design's transitions decide where
    /// it goes (for example "repair -> idle when workOrder.completed"); if none fires and the
    /// asset is still in a down or maintenance state, it returns to the state it was in
    /// before the failure or the preventive work.
    /// </summary>
    private void CompleteWork(WorkOrderRuntime order)
    {
        var asset = assets[order.Asset];
        var technician = technicians.First(t => t.Person.Id == order.Technician);
        Record("work_orders", order.Id, "update", new() { ["status"] = "completed", ["completed_utc"] = now });
        StatusChange(order, "completed", order.Kind == "corrective" ? "Repaired; asset returned to service" : "Preventive work done");
        technician.Busy = false;
        technician.Completed++;
        openWorkOrders.Remove(order);
        WorkSpanCompleted(asset, order);
        var downtimeDuration = now - order.DowntimeStart!.Value;
        Record("downtime_events", order.DowntimeId!, "update", new()
        {
            ["end_utc"] = now, ["duration_minutes"] = Math.Round(downtimeDuration.TotalMinutes, 1)
        });
        if (order.Kind == "corrective")
        {
            var failure = failureModes[order.Failure!];
            failure.Active = false;
            asset.ActiveFailure = null;
            int slot = failures.FindIndex(f => f.Number == order.FailureNumber);
            failures[slot] = failures[slot] with { RepairedUtc = now };
            FailureSpanRepaired(asset, failure.Definition.Id);
            Emit("failure.repaired", failure.Definition.Id, null, new()
            {
                ["failure"] = failure.Definition.Id, ["asset"] = asset.Definition.Id, ["downtime"] = order.DowntimeId, ["workOrder"] = order.Id,
                ["downtimeDuration"] = downtimeDuration
            });
        }
        else
        {
            asset.PreventiveInProgress = false;
            preventive[order.Plan!].OpenWorkOrder = null;
        }
        asset.ActiveWorkOrder = null;
        asset.LastCompletedWorkOrder = order.Id;
        bool moved = EvaluateTransitions(asset, order.Id);
        if (asset.State.Category is StateCategory.Down or StateCategory.Maintenance)
            moved |= ReturnToService(asset, order.Id);
        // The warning fraction drops when a repair restarts the clock; close the segment
        // at the old value even when the asset stays in its state.
        if (!moved)
        {
            CloseWarnings(asset);
            OpenWarnings(asset);
        }
        QueueAssign();
    }

    private bool ReturnToService(AssetRuntime asset, string reason)
    {
        string target = asset.ReturnState ?? asset.Definition.InitialState;
        if (StateOf(asset, target).Category is StateCategory.Down or StateCategory.Maintenance) target = asset.Definition.InitialState;
        if (target == asset.State.Id) return false;
        SetState(asset, target, reason);
        return true;
    }

    /// <summary>The shift on duty at an instant (shifts tile the UTC day exactly once).</summary>
    private DesignShift ShiftAt(DateTimeOffset utc)
    {
        int hour = utc.UtcDateTime.Hour;
        return design.People.Shifts.First(s => (hour - s.StartHour + 24) % 24 < s.Hours);
    }
}
