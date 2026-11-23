using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Design;

// Mutable run-time state of the 3.0 engine, one object per asset, failure mode, work
// order and person. Everything here is saved in a snapshot (DesignSnapshot.cs) except
// the references to the design itself, which are rebuilt from the design on resume.

/// <summary>An asset's state machine as it runs.</summary>
internal sealed class AssetRuntime(DesignAsset definition, DesignArea area)
{
    public readonly DesignAsset Definition = definition;
    public readonly DesignArea Area = area;
    public readonly List<FailureRuntime> Failures = [];

    public DesignState State = definition.States.First(s => s.Id == definition.InitialState);
    public DateTimeOffset StateStart;
    /// <summary>Bumps on every state change; pending after-timers of an earlier state are then ignored.</summary>
    public int Version;
    /// <summary>The asset_states row of the current state.</summary>
    public string StateRowId = "";
    /// <summary>Why the current state was entered (initial state, transition, a failure id or a work order id).</summary>
    public string StateReason = "";
    /// <summary>Indexes of transitions from the current state whose after delay has elapsed.</summary>
    public HashSet<int> ElapsedAfter = [];
    /// <summary>When the asset last entered a running-category state; null while not running.</summary>
    public DateTimeOffset? RunningSince;

    /// <summary>The unrepaired failure, if any.</summary>
    public string? ActiveFailure;
    /// <summary>The work order of the current out-of-service episode (corrective once detected, or preventive in progress).</summary>
    public string? ActiveWorkOrder;
    /// <summary>The last completed work order of the asset, cleared when a new episode begins.</summary>
    public string? LastCompletedWorkOrder;
    /// <summary>Preventive work is being done on the asset.</summary>
    public bool PreventiveInProgress;
    /// <summary>The state to return to when an episode ends and no transition has moved the asset out of its down or maintenance state.</summary>
    public string? ReturnState;

    /// <summary>The asset's operations, in design order (rebuilt from the design on resume).</summary>
    public readonly List<OperationRuntime> Operations = [];
    /// <summary>Why the asset waits for material or room, or null (see <see cref="AssetHold"/>).</summary>
    public AssetHold? Hold;

    public bool IsRunning => State.Category == StateCategory.Running;
}

/// <summary>
/// An asset waiting for material (<see cref="StateCategory.Starved"/>) or for room
/// (<see cref="StateCategory.Blocked"/>) on behalf of one operation. <see cref="HeldFrom"/>
/// is the run state to return to; null when the asset has no state of that category and
/// waits in its run state with the operation stopped. <see cref="Buffer"/> is the buffer
/// that stopped it (null when the design moved the asset into the state itself).
/// <see cref="SinceTicks"/> keeps a continuous operation from restarting in the same
/// instant it stopped, which could otherwise repeat forever within one instant.
/// </summary>
internal sealed record AssetHold(StateCategory Kind, string Operation, string? HeldFrom, string? Buffer, long SinceTicks);

/// <summary>
/// One failure mode's clock. <see cref="Remaining"/> counts running hours to the next
/// failure; it is drawn from the mode's own random stream and only decreases while
/// the asset's category is running.
/// </summary>
internal sealed class FailureRuntime(DesignFailure definition, PlantRandom random)
{
    public readonly DesignFailure Definition = definition;
    public readonly PlantRandom Random = random;
    /// <summary>Longest symptom lead of the mode in hours (0 when it has no symptoms): the length of its warning ramp.</summary>
    public readonly double LeadHours = definition.Symptoms.Count == 0 ? 0 : definition.Symptoms.Max(s => s.LeadHours);

    /// <summary>Running hours drawn for the current time to failure.</summary>
    public double Drawn;
    /// <summary>Running hours left as of the asset's last entry into running (or its last pause).</summary>
    public double Remaining;
    /// <summary>Bumps when the clock pauses or restarts; stale FailureDue events are ignored.</summary>
    public int Version;
    /// <summary>The failure happened and is not yet repaired.</summary>
    public bool Active;
    /// <summary>How many times this mode has failed (numbers each repair's own random draws).</summary>
    public int Occurrences;
    /// <summary>Start and starting value of the open warning segment (see <see cref="DesignWarningSegment"/>).</summary>
    public DateTimeOffset WarningSince;
    public double WarningFrom;
}

/// <summary>A work order as it moves through created, assigned, in_progress (or waiting) and completed.</summary>
internal sealed class WorkOrderRuntime
{
    public required string Id { get; init; }
    public required string Asset { get; init; }
    /// <summary>corrective or preventive.</summary>
    public required string Kind { get; init; }
    public string? Failure { get; init; }
    public long FailureNumber { get; init; }
    public string? Plan { get; init; }
    public required string Skill { get; init; }
    /// <summary>high (corrective) or low (preventive).</summary>
    public required string Priority { get; init; }
    public required string Description { get; init; }
    public required DateTimeOffset Created { get; init; }
    /// <summary>Which repair of the failure mode (or which run of the plan) this is; keys its random draws.</summary>
    public required int Occurrence { get; init; }
    /// <summary>The repair time a planted failure fixes (minutes), instead of drawing the mode's mttr; null otherwise.</summary>
    public double? RepairMinutes { get; init; }
    public string Status { get; set; } = "created";
    public string? Technician { get; set; }
    public DateTimeOffset? Started { get; set; }
    public string? DowntimeId { get; set; }
    public DateTimeOffset? DowntimeStart { get; set; }
    public double WorkMinutes { get; set; }
    public int StatusCount { get; set; }
}

/// <summary>A person who can take work orders needing one of their skills while on shift.</summary>
internal sealed class TechnicianRuntime(DesignPerson person)
{
    public readonly DesignPerson Person = person;
    public bool Busy;
    public int Completed;
}

/// <summary>A preventive plan's calendar position and its open work order (plans never stack).</summary>
internal sealed class PreventiveRuntime(DesignPreventive definition, DateTimeOffset firstDue)
{
    public readonly DesignPreventive Definition = definition;
    public DateTimeOffset NextDue = firstDue;
    public int DueIndex;
    public string? OpenWorkOrder;
}
