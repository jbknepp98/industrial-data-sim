using System.Text.Json;
using System.Text.Json.Serialization;
using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

// Snapshots of the 3.0 engine (DesignEngine.EngineVersion 1).
//
// A snapshot holds everything a resumed run needs to continue exactly as a straight run
// would: every pending event with its ordering key, every random stream position (one
// per failure mode; formula draws are keyed, not streamed, and need no position),
// counters (change sequence, event order, failure count, engine and formula ids), the
// formula state store (previous, sumLast), the last good value of each duration formula
// and which formulas already reported a run-time error, each asset's state machine
// (state, entry time, version, elapsed after-delays, running-since, episode), each
// failure clock and warning segment, open work orders, technicians, preventive
// calendars and unrepaired failure records.
internal sealed partial class DesignSimulation
{
    private sealed record StateDto(
        string Design, long EventOrder, long ChangeSequence, long FailureCount, DateTimeOffset CalendarUntil, long AssignQueuedTicks,
        Dictionary<string, int> Ids, Dictionary<string, int> FormulaIds,
        List<AssetDto> Assets, List<FailureDto> Failures, List<WorkOrderRuntime> WorkOrders, List<TechnicianDto> Technicians,
        List<PreventiveDto> Preventive, List<DesignFailureRecord> OpenFailures,
        List<FormulaStateEntry> FormulaState, List<string> ReportedFormulas, Dictionary<string, double> LastGood,
        List<EventDto> Events);

    private sealed record AssetDto(string Id, string State, DateTimeOffset StateStart, int Version, string StateRowId, string StateReason,
        List<int> ElapsedAfter, DateTimeOffset? RunningSince, string? ActiveFailure, string? ActiveWorkOrder, string? LastCompletedWorkOrder,
        bool PreventiveInProgress, string? ReturnState);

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
        string.Join(",", design.People.People.Select(p => p.Id)), string.Join(",", design.Maintenance.Preventive.Select(p => p.Id)));

    private DesignSnapshot Capture(DateTimeOffset at)
    {
        var state = new StateDto(
            DesignKey(), eventOrder, changeLog.Sequence, failureCount, calendarUntil, assignQueuedTicks,
            new Dictionary<string, int>(ids.Counters, StringComparer.Ordinal), new Dictionary<string, int>(formulaIds.Counters, StringComparer.Ordinal),
            assets.Values.Select(a => new AssetDto(a.Definition.Id, a.State.Id, a.StateStart, a.Version, a.StateRowId, a.StateReason,
                a.ElapsedAfter.Order().ToList(), a.RunningSince, a.ActiveFailure, a.ActiveWorkOrder, a.LastCompletedWorkOrder,
                a.PreventiveInProgress, a.ReturnState)).ToList(),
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
                .OrderBy(e => e.Ticks).ThenBy(e => e.Priority).ThenBy(e => e.Order).ToList());
        return new DesignSnapshot(DesignEngine.EngineVersion, at, changeLog.Sequence, JsonSerializer.Serialize(state, SnapshotJson));
    }

    public static DesignSimulation Restore(PlantDesign design, DateTimeOffset end, DesignSnapshot snapshot)
    {
        if (snapshot.EngineVersion != DesignEngine.EngineVersion)
            throw new DesignSnapshotException($"The snapshot was written by 3.0 engine version {snapshot.EngineVersion}; this engine is version {DesignEngine.EngineVersion}. Replay the plant from its start.");
        StateDto state;
        try { state = JsonSerializer.Deserialize<StateDto>(snapshot.State, SnapshotJson) ?? throw new JsonException("empty"); }
        catch (JsonException) { throw new DesignSnapshotException("The snapshot state is not valid 3.0 snapshot JSON. Replay the plant from its start."); }
        var simulation = new DesignSimulation(design, end, snapshot.AtUtc, fresh: false);
        if (state.Design != simulation.DesignKey() || state.ChangeSequence != snapshot.ChangeSequence)
            throw new DesignSnapshotException("The snapshot belongs to another design or another version of this design (its assets, failures, people, preventive plans, seed or start differ). Replay the plant from its start.");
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
    }
}
