using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// What a pending event of the 3.0 engine does. Events are plain data (no closures),
/// so the whole queue can be saved in a snapshot and resumed exactly.
/// Phase 4 added operations, buffers, changeovers, demand and planted failures; Phase 5
/// added timers of rules and checks, story events and story failures, and hold releases.
/// </summary>
internal enum DesignEventKind
{
    /// <summary>An <c>after</c> delay of a transition has elapsed (Asset, Index = transition, Version = asset version).</summary>
    Transition,
    /// <summary>A failure mode's running hours are used up (Asset, Target = failure id, Version = failure clock version).</summary>
    FailureDue,
    /// <summary>A failure is noticed <c>detection</c> minutes after it happened (Asset, Target = failure id, Index = failure number).</summary>
    FailureDetected,
    /// <summary>Try to give waiting work orders to free technicians (queued at most once per instant).</summary>
    WorkOrderAssign,
    /// <summary>The assigned technician arrives and work starts (Target = work order id).</summary>
    WorkOrderStart,
    /// <summary>The work is done (Target = work order id).</summary>
    WorkOrderComplete,
    /// <summary>A shift begins: newly on-shift technicians can take waiting work.</summary>
    ShiftStart,
    /// <summary>A preventive plan is due (Target = plan id).</summary>
    PreventiveDue,
    /// <summary>The periodic check of an asset's <c>when</c> conditions and continuous rates (Asset); it queues the next one.</summary>
    Timer,
    /// <summary>A batch or cycle has had its full processing time (Target = operation id, Version = operation version).</summary>
    OperationEnd,
    /// <summary>A continuous operation reaches its lot size or completes its order (Target = operation id, Version = boundary version).</summary>
    OperationBoundary,
    /// <summary>A buffer may have emptied, filled or reached a waiting asset's restart level (Target = buffer id).</summary>
    BufferWatch,
    /// <summary>A changeover's setup time is over (Target = operation id, Version = changeover version).</summary>
    ChangeoverDone,
    /// <summary>A demand generator fires (Target = demand id; calendar event).</summary>
    DemandDue,
    /// <summary>A failure planted by the caller happens (Asset, Target = failure id, Minutes = repair override or 0).</summary>
    PlantedFailure,
    /// <summary>A timer period of rules or quality checks elapsed (Target = the period in ticks); it queues the next one.</summary>
    PatternTimer,
    /// <summary>A story event's time has come (Target = story id, Index = event index, Occurrence = occurrence of a recurring story).</summary>
    StoryEvent,
    /// <summary>A story failure (Target = story id, Index = event index, Version = attempt, Occurrence; retried while the asset is out of service).</summary>
    StoryFailure,
    /// <summary>A quality hold's release time (Target = hold key).</summary>
    HoldRelease,
    /// <summary>
    /// An occurrence of a recurring story starts (Target = story id, Occurrence = its number):
    /// it queues the occurrence's events and the next occurrence's start, so the queue
    /// only ever holds the next occurrence of each story.
    /// </summary>
    StoryOccurrence,
}

/// <summary>
/// A pending event as data. Which fields are used depends on <see cref="Kind"/>.
/// <see cref="Occurrence"/> numbers a recurring story's occurrence (1, 2, ...); it is 0 for a
/// one-time story and for every other kind, which is also what a snapshot written before
/// recurring stories existed reads back.
/// </summary>
internal sealed record DesignEvent(DesignEventKind Kind, string? Asset = null, string? Target = null, int Index = 0, int Version = 0, double Minutes = 0, int Occurrence = 0);

/// <summary>
/// Same-instant order of the 3.0 engine: work completions first, then failures (and
/// their detection), then state transitions (and work starting), then planned work,
/// then assignment. So a repair that finishes at the instant a timer fires returns the
/// asset before the timer looks at it, and technicians are assigned only after every
/// other change of that instant is known. Within one priority, insertion order decides
/// (<see cref="EventKey"/>); calendar events (shift starts, preventive plans) use fixed
/// calendar orders so queuing them a day at a time cannot change the order.
/// </summary>
internal static class DesignEventOrder
{
    public const int Completion = 0, Failure = 1, Transition = 2, Plan = 3, Assignment = 4;

    /// <summary>Calendar groups, ordered: shift starts, then preventive plans, then demand generators.</summary>
    public const int ShiftGroup = 0, PreventiveGroup = 1, DemandGroup = 2;

    /// <summary>
    /// The priority each kind runs at. A batch ending or a continuous lot boundary is a
    /// completion (a heat finishing at the instant its furnace fails is still tapped);
    /// buffer watches and changeovers move assets between states like transitions;
    /// demand arrivals are planned work.
    /// </summary>
    public static int PriorityOf(DesignEventKind kind) => kind switch
    {
        DesignEventKind.WorkOrderComplete or DesignEventKind.OperationEnd or DesignEventKind.OperationBoundary => Completion,
        DesignEventKind.FailureDue or DesignEventKind.FailureDetected or DesignEventKind.PlantedFailure
            or DesignEventKind.StoryEvent or DesignEventKind.StoryFailure or DesignEventKind.StoryOccurrence => Failure,
        DesignEventKind.Transition or DesignEventKind.Timer or DesignEventKind.WorkOrderStart
            or DesignEventKind.BufferWatch or DesignEventKind.ChangeoverDone => Transition,
        DesignEventKind.PreventiveDue or DesignEventKind.DemandDue or DesignEventKind.PatternTimer or DesignEventKind.HoldRelease => Plan,
        _ => Assignment // WorkOrderAssign, ShiftStart
    };
}
