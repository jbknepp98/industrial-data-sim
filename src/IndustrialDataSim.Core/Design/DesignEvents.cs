using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// What a pending event of the 3.0 engine does. Events are plain data (no closures),
/// so the whole queue can be saved in a snapshot and resumed exactly.
/// Phases 4-5 add their kinds here (operation phases, buffer changes, demand, rule
/// timers, quality results, story moments) with a priority from <see cref="DesignEventOrder"/>.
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
    /// <summary>The periodic check of an asset's <c>when</c> conditions (Asset); it queues the next one.</summary>
    Timer,
}

/// <summary>A pending event as data. Which fields are used depends on <see cref="Kind"/>.</summary>
internal sealed record DesignEvent(DesignEventKind Kind, string? Asset = null, string? Target = null, int Index = 0, int Version = 0);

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

    /// <summary>Calendar groups, ordered: shift starts, then preventive plans.</summary>
    public const int ShiftGroup = 0, PreventiveGroup = 1;

    /// <summary>The priority each kind runs at.</summary>
    public static int PriorityOf(DesignEventKind kind) => kind switch
    {
        DesignEventKind.WorkOrderComplete => Completion,
        DesignEventKind.FailureDue or DesignEventKind.FailureDetected => Failure,
        DesignEventKind.Transition or DesignEventKind.Timer or DesignEventKind.WorkOrderStart => Transition,
        DesignEventKind.PreventiveDue => Plan,
        _ => Assignment // WorkOrderAssign, ShiftStart
    };
}
