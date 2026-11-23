namespace IndustrialDataSim.Core.Plant.Shared;

/// <summary>
/// The ordering key of a pending simulation event, shared by the 2.0 plant engine and
/// the 3.0 design engine: events run in time order; events at the same instant run in
/// priority order (lower first); events with the same time and priority run in
/// <see cref="Order"/> (insertion order for dynamic events, a fixed calendar position
/// for calendar events, see <see cref="CalendarOrder"/>). The comparison is
/// lexicographic, exactly like the (ticks, priority, order) tuple it replaces.
/// </summary>
/// <param name="Ticks">UTC ticks, always a whole second (see <see cref="WholeSecondTicks"/>).</param>
/// <param name="Priority">Same-instant rank; each engine names its own levels.</param>
/// <param name="Order">Tie breaker: insertion counter, or a negative calendar order.</param>
internal readonly record struct EventKey(long Ticks, int Priority, long Order) : IComparable<EventKey>
{
    /// <inheritdoc/>
    public int CompareTo(EventKey other)
    {
        int byTime = Ticks.CompareTo(other.Ticks);
        if (byTime != 0) return byTime;
        int byPriority = Priority.CompareTo(other.Priority);
        return byPriority != 0 ? byPriority : Order.CompareTo(other.Order);
    }

    /// <summary>
    /// Rounds an event time up to a whole second, so every record timestamp is a tidy
    /// second and never earlier than its cause.
    /// </summary>
    public static long WholeSecondTicks(DateTimeOffset when)
    {
        long ticks = when.UtcTicks;
        long remainder = ticks % TimeSpan.TicksPerSecond;
        if (remainder != 0) ticks += TimeSpan.TicksPerSecond - remainder;
        return ticks;
    }

    /// <summary>
    /// The order of a calendar event (one queued a day at a time, such as a shift start):
    /// below every dynamic event (whose order counts up from 0) and fixed by the event's
    /// group and position, never by when it was queued. So queuing a day's calendar
    /// lazily gives exactly the order queuing everything up front would.
    /// <paramref name="group"/> must be below 32, <paramref name="minor"/> below 2^20.
    /// </summary>
    public static long CalendarOrder(int group, long major, long minor) =>
        long.MinValue + ((long)group << 58) + (major << 20) + minor;
}
