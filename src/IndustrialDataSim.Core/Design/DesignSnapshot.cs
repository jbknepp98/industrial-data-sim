using System.Text.Json;
using System.Text.Json.Serialization;
using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

// Snapshots of the 3.0 engine (DesignEngine.EngineVersion 4; version 3 snapshots still resume).
//
// A snapshot holds everything a resumed run needs to continue exactly as a straight run
// would: every pending event with its ordering key, every random stream position (one
// per failure mode; formula draws are keyed, not streamed, and need no position),
// counters (change sequence, event order, failure count, engine and formula ids), the
// formula state store (previous, sumLast), the last good value of each duration formula
// and which formulas already reported a run-time error, each asset's state machine
// (state, entry time, version, elapsed after-delays, running-since, episode), each
// failure clock and warning segment, open work orders, technicians, preventive
// calendars and unrepaired failure records; since version 2 also every buffer (level,
// net rate, open level segment, queued watch, lots in it, totals), every operation (its
// batch or run in progress, phases, rates, open lot and parents, order and changeover,
// totals), each asset's wait (hold), every demand generator (its count and open
// orders), the latest row of each table, lot id counters, the instant flows are settled
// to and the repair times of planted failures not yet detected. Demand arrival streams
// are per day and regenerated when a day is queued, so they need no position.
// Since version 3: the timeline's last HistoryRetention (DesignTimeline.cs: state marks,
// operation episodes, buffer and warning segments, failure and work spans) and every
// table row's current values with the versions of that window (rules' row.* and
// lookup() read any row; signals read rows as of their instant), each rule's firing
// count, each quality check's counters, armed story holds and open quality holds.
// Pending story events, story failure retries, timers and hold releases are events.
// Since version 4: rows outside the window keep only their key, or the columns formulas
// can read (DesignTimeline.CaptureTable), so the snapshot no longer grows with row values.
// Recurring stories (still version 4): a queued story event, story failure and armed hold
// carry the occurrence number (absent, so 0, in older snapshots, which never have
// recurring stories), and the next occurrence of each recurring story is a queued
// StoryOccurrence event. The occurrences themselves are not stored: they are a pure
// function of the design (DesignStorySchedule.cs), and the design key includes recur.
internal sealed partial class DesignSimulation
{
    private sealed record StateDto(
        string Design, long EventOrder, long ChangeSequence, long FailureCount, DateTimeOffset CalendarUntil, long AssignQueuedTicks,
        Dictionary<string, int> Ids, Dictionary<string, int> FormulaIds,
        List<AssetDto> Assets, List<FailureDto> Failures, List<WorkOrderRuntime> WorkOrders, List<TechnicianDto> Technicians,
        List<PreventiveDto> Preventive, List<DesignFailureRecord> OpenFailures,
        List<FormulaStateEntry> FormulaState, List<string> ReportedFormulas, Dictionary<string, double> LastGood,
        List<EventDto> Events,
        DateTimeOffset SettledAt, Dictionary<string, int> LotIds, List<BufferState> Buffers, List<OperationState> Operations,
        List<DemandState> Demand, List<LatestRowDto> LatestRows, Dictionary<long, double> PlantedRepairs,
        TimelineDto Timeline, Dictionary<string, long> RuleFired, List<QualityState> Quality, List<PendingHold> PendingHolds, List<OpenHold> OpenHolds);

    /// <summary>A table's latest row with typed values (row values are text, numbers, true/false or timestamps).</summary>
    private sealed record LatestRowDto(string Table, string Key, List<LatestValueDto> Columns);

    internal sealed record LatestValueDto(string Column, string Kind, string? Text, double Number, bool Flag, DateTimeOffset? Time);

    private static LatestValueDto ToDto(string column, object? value) => value switch
    {
        null => new(column, "null", null, 0, false, null),
        string text => new(column, "text", text, 0, false, null),
        bool flag => new(column, "bool", null, 0, flag, null),
        DateTimeOffset time => new(column, "time", null, 0, false, time),
        long or int => new(column, "integer", null, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), false, null),
        _ => new(column, "number", null, Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture), false, null)
    };

    private static object? FromDto(LatestValueDto value) => value.Kind switch
    {
        "text" => value.Text,
        "bool" => value.Flag,
        "time" => value.Time,
        "integer" => (long)value.Number,
        "number" => value.Number,
        _ => null
    };

    private sealed record AssetDto(string Id, string State, DateTimeOffset StateStart, int Version, string StateRowId, string StateReason,
        List<int> ElapsedAfter, DateTimeOffset? RunningSince, string? ActiveFailure, string? ActiveWorkOrder, string? LastCompletedWorkOrder,
        bool PreventiveInProgress, string? ReturnState, AssetHold? Hold);

    private sealed record FailureDto(string Id, ulong Random, double Drawn, double Remaining, int Version, bool Active, int Occurrences,
        DateTimeOffset WarningSince, double WarningFrom);

    private sealed record TechnicianDto(string Id, bool Busy, int Completed);

    private sealed record PreventiveDto(string Id, DateTimeOffset NextDue, int DueIndex, string? OpenWorkOrder);

    private sealed record EventDto(long Ticks, int Priority, long Order, DesignEvent Event);

    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// What a snapshot must match: the plant, seed, start and the ids of everything with
    /// run-time state. A snapshot of a changed design is refused rather than misapplied.
    /// </summary>
    private string DesignKey() => string.Join("|",
        design.Simulation, design.Seed, design.StartUtc.UtcTicks,
        string.Join(",", design.Assets.Select(a => a.Id)), string.Join(",", design.Failures.Select(f => f.Id)),
        string.Join(",", design.People.People.Select(p => p.Id)), string.Join(",", design.Maintenance.Preventive.Select(p => p.Id)),
        string.Join(",", design.Buffers.Select(b => b.Id)), string.Join(",", design.Operations.Select(o => o.Id)), string.Join(",", design.Demand.Select(d => d.Id)),
        string.Join(",", design.Rules.Select(r => r.Id)), string.Join(",", design.Quality.Select(q => q.Id)), string.Join(",", design.Signals.Select(s => s.Tag)),
        string.Join(",", design.Stories.Select(s => s.Id + ":" + string.Join("/", s.Events.Select(e => e.Id + "@" + e.At.Ticks)) + RecurKey(s.Recur))));

    /// <summary>
    /// A recurring story's schedule inputs, so a snapshot of a design whose recurrence changed
    /// is refused (its queued occurrences would no longer match). Empty for a one-time story,
    /// so snapshots of designs without recurring stories keep their key.
    /// </summary>
    private static string RecurKey(DesignStoryRecur? recur) => recur is null ? "" : Invariant(
        $"~{recur.Every.Low.Ticks}-{recur.Every.High.Ticks};{recur.First.Low.Ticks}-{recur.First.High.Ticks};{recur.WindowFrom?.Ticks}-{recur.WindowTo?.Ticks};{string.Join("", recur.Days.Select(d => (int)d))};{recur.Spacing.Ticks}");

    private DesignSnapshot Capture(DateTimeOffset at)
    {
        var state = new StateDto(
            DesignKey(), eventOrder, changeLog.Sequence, failureCount, calendarUntil, assignQueuedTicks,
            new Dictionary<string, int>(ids.Counters, StringComparer.Ordinal), new Dictionary<string, int>(formulaIds.Counters, StringComparer.Ordinal),
            assets.Values.Select(a => new AssetDto(a.Definition.Id, a.State.Id, a.StateStart, a.Version, a.StateRowId, a.StateReason,
                a.ElapsedAfter.Order().ToList(), a.RunningSince, a.ActiveFailure, a.ActiveWorkOrder, a.LastCompletedWorkOrder,
                a.PreventiveInProgress, a.ReturnState, a.Hold)).ToList(),
            failureModes.Values.Select(f => new FailureDto(f.Definition.Id, f.Random.State, f.Drawn, f.Remaining, f.Version, f.Active,
                f.Occurrences, f.WarningSince, f.WarningFrom)).ToList(),
            openWorkOrders,
            technicians.Select(t => new TechnicianDto(t.Person.Id, t.Busy, t.Completed)).ToList(),
            preventive.Values.Select(p => new PreventiveDto(p.Definition.Id, p.NextDue, p.DueIndex, p.OpenWorkOrder)).ToList(),
            // Failures repaired before the snapshot affect nothing at or after it.
            failures.Where(f => f.RepairedUtc is null || f.RepairedUtc >= at).ToList(),
            formulaState.Snapshot().ToList(), reportedFormulas.Order(StringComparer.Ordinal).ToList(),
            new Dictionary<string, double>(lastGood, StringComparer.Ordinal),
            events.UnorderedItems.Select(e => new EventDto(e.Priority.Ticks, e.Priority.Priority, e.Priority.Order, e.Element))
                .OrderBy(e => e.Ticks).ThenBy(e => e.Priority).ThenBy(e => e.Order).ToList(),
            settledAt, new Dictionary<string, int>(lotIds.Counters, StringComparer.Ordinal),
            buffers.Values.Select(b => b.State).ToList(), operations.Values.Select(o => o.State).ToList(), demands.Values.Select(d => d.State).ToList(),
            latestRows.Select(r => new LatestRowDto(r.Key, r.Value.Key, r.Value.Columns.Select(c => ToDto(c.Key, c.Value)).ToList())).ToList(),
            new Dictionary<long, double>(plantedRepairs),
            CaptureTimeline(at), new Dictionary<string, long>(ruleFired, StringComparer.Ordinal), qualityStates.Values.ToList(), pendingHolds.ToList(), openHolds.Values.ToList());
        return new DesignSnapshot(DesignEngine.EngineVersion, at, changeLog.Sequence, JsonSerializer.Serialize(state, SnapshotJson));
    }

    public static DesignSimulation Restore(PlantDesign design, DateTimeOffset end, DesignSnapshot snapshot)
    {
        if (!DesignEngine.CanResumeFrom(snapshot.EngineVersion))
            throw new DesignSnapshotException($"The snapshot was written by 3.0 engine version {snapshot.EngineVersion}; this engine is version {DesignEngine.EngineVersion} and resumes from versions 3 and {DesignEngine.EngineVersion} only. Replay the plant from its start.");
        StateDto state;
        try { state = JsonSerializer.Deserialize<StateDto>(snapshot.State, SnapshotJson) ?? throw new JsonException("empty"); }
        catch (JsonException) { throw new DesignSnapshotException("The snapshot state is not valid 3.0 snapshot JSON. Replay the plant from its start."); }
        var simulation = new DesignSimulation(design, end, snapshot.AtUtc, fresh: false);
        if (state.Design != simulation.DesignKey() || state.ChangeSequence != snapshot.ChangeSequence)
            throw new DesignSnapshotException("The snapshot belongs to another design or another version of this design (its assets, failures, people, preventive plans, buffers, operations, demand, rules, quality checks, signals, stories, seed or start differ). Replay the plant from its start.");
        simulation.Load(state);
        return simulation;
    }

    private void Load(StateDto state)
    {
        eventOrder = state.EventOrder;
        changeLog.Sequence = state.ChangeSequence;
        failureCount = state.FailureCount;
        calendarUntil = state.CalendarUntil;
        assignQueuedTicks = state.AssignQueuedTicks;
        ids.Counters = state.Ids;
        formulaIds.Counters = state.FormulaIds;
        foreach (var dto in state.Assets)
        {
            var asset = assets[dto.Id];
            asset.State = StateOf(asset, dto.State);
            asset.StateStart = dto.StateStart;
            asset.Version = dto.Version;
            asset.StateRowId = dto.StateRowId;
            asset.StateReason = dto.StateReason;
            asset.ElapsedAfter = [.. dto.ElapsedAfter];
            asset.RunningSince = dto.RunningSince;
            asset.ActiveFailure = dto.ActiveFailure;
            asset.ActiveWorkOrder = dto.ActiveWorkOrder;
            asset.LastCompletedWorkOrder = dto.LastCompletedWorkOrder;
            asset.PreventiveInProgress = dto.PreventiveInProgress;
            asset.ReturnState = dto.ReturnState;
            asset.Hold = dto.Hold;
        }
        foreach (var dto in state.Failures)
        {
            var failure = failureModes[dto.Id];
            failure.Random.State = dto.Random;
            failure.Drawn = dto.Drawn;
            failure.Remaining = dto.Remaining;
            failure.Version = dto.Version;
            failure.Active = dto.Active;
            failure.Occurrences = dto.Occurrences;
            failure.WarningSince = dto.WarningSince;
            failure.WarningFrom = dto.WarningFrom;
        }
        openWorkOrders = state.WorkOrders;
        foreach (var dto in state.Technicians)
        {
            var technician = technicians.First(t => t.Person.Id == dto.Id);
            technician.Busy = dto.Busy;
            technician.Completed = dto.Completed;
        }
        foreach (var dto in state.Preventive)
        {
            var plan = preventive[dto.Id];
            plan.NextDue = dto.NextDue;
            plan.DueIndex = dto.DueIndex;
            plan.OpenWorkOrder = dto.OpenWorkOrder;
        }
        failures.AddRange(state.OpenFailures);
        formulaState.Restore(state.FormulaState);
        reportedFormulas.UnionWith(state.ReportedFormulas);
        foreach (var (path, value) in state.LastGood) lastGood[path] = value;
        foreach (var pending in state.Events) events.Enqueue(pending.Event, new EventKey(pending.Ticks, pending.Priority, pending.Order));
        settledAt = state.SettledAt;
        lotIds.Counters = state.LotIds;
        foreach (var buffer in state.Buffers) buffers[buffer.Id].State = buffer;
        foreach (var operation in state.Operations) operations[operation.Id].State = operation;
        foreach (var demand in state.Demand) demands[demand.Id].State = demand;
        foreach (var row in state.LatestRows)
            latestRows[row.Table] = new LatestRow { Key = row.Key, Columns = row.Columns.ToDictionary(c => c.Column, FromDto, StringComparer.Ordinal) };
        foreach (var (number, minutes) in state.PlantedRepairs) plantedRepairs[number] = minutes;
        LoadTimeline(state.Timeline);
        foreach (var (rule, fired) in state.RuleFired) ruleFired[rule] = fired;
        foreach (var quality in state.Quality) qualityStates[quality.Check] = quality;
        pendingHolds = state.PendingHolds;
        openHolds = state.OpenHolds.ToDictionary(h => h.Key, StringComparer.Ordinal);
    }
}
