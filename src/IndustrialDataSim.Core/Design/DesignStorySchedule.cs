using System.Runtime.CompilerServices;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// One occurrence of a recurring story: its number (1, 2, ...), when it starts and ends
/// (start plus the story's span), the start its interval drew before a window or another
/// story moved it, and its events with every range parameter drawn for this occurrence.
/// An event of the occurrence happens at <see cref="StartUtc"/> plus its <c>at</c>.
/// </summary>
public sealed record DesignStoryOccurrence(string Story, int Number, DateTimeOffset StartUtc, DateTimeOffset EndUtc, DateTimeOffset DrawnUtc,
    IReadOnlyList<DesignStoryEvent> Events)
{
    /// <summary>A window (hours, days) or the spacing to another story moved the start later than drawn.</summary>
    public bool Moved => StartUtc != DrawnUtc;

    /// <summary>When the occurrence's event <paramref name="index"/> is planted.</summary>
    public DateTimeOffset EventUtc(int index) => StartUtc + Events[index].At;
}

/// <summary>
/// A recurring story that may have no occurrence in a plant's history (<see cref="DesignStorySchedule.BackfillGaps"/>).
/// <paramref name="FirstStartUtc"/> is its first occurrence's start when that is at or after the
/// anchor (none in the history now); null when it is inside the history but <c>first</c>'s upper
/// bound (<paramref name="FirstHigh"/>) is not below <paramref name="Backfill"/>.
/// </summary>
public sealed record DesignStoryBackfillGap(int Index, string Story, DateTimeOffset? FirstStartUtc, TimeSpan FirstHigh, TimeSpan Backfill);

/// <summary>
/// Where the occurrences of a design's recurring stories fall: a pure, deterministic
/// function of the design (seed, stories, site time zone) and its start. Occurrences are
/// placed in time order across all recurring stories (ties by declaration order), kept,
/// and extended on demand, so any instant can be looked up without an endless list.
///
/// Placing occurrence n of a story:
///   1. Draw: occurrence 1 starts <c>first</c> after the plant start, occurrence n+1
///      <c>every</c> after occurrence n's (actual) start. Each occurrence has its own
///      stream (seed, "story:&lt;id&gt;:&lt;n&gt;"): first the interval (whole minutes,
///      uniform in the range), then each range parameter of its events in event order and
///      parameter name order. So changing one story never changes another's draws.
///   2. Window: if the start is outside the local <c>hours</c> / <c>days</c> (site time
///      zone; the start's local day counts), it moves to the next local minute inside.
///      Stepping through UTC minutes and reading the local time keeps daylight saving
///      changes simple: a skipped local time never matches, a repeated one matches twice.
///   3. Spacing: if the occurrence would come within <c>spacing</c> (the larger of the two
///      stories') of an occurrence of another story that shares an asset, it moves to
///      after that occurrence's end plus the spacing; then steps 2 and 3 repeat until the
///      start stays put. One-time stories that share an asset count too, as the fixed
///      stretch from their first event to their last event's end.
/// A story whose next start moved is only placed when it is again the earliest
/// candidate, so occurrences are always placed in time order and each is checked against
/// every occurrence placed before it.
///
/// One instance per design object (<see cref="For"/>); thread-safe.
/// </summary>
public sealed class DesignStorySchedule
{
    private static readonly ConditionalWeakTable<PlantDesign, DesignStorySchedule> Cache = [];

    /// <summary>How far past the plant start occurrences are placed at most (a guard against an absurd look-up).</summary>
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(366 * 30);

    /// <summary>Longest time a window search steps through (more than a week, so any allowed day is reached).</summary>
    private static readonly TimeSpan WindowSearch = TimeSpan.FromDays(8);

    private readonly PlantDesign design;
    private readonly TimeZoneInfo zone;
    private readonly object sync = new();
    private readonly List<StoryState> recurring = [];
    private readonly Dictionary<string, StoryState> byId = new(StringComparer.Ordinal);
    private readonly List<(HashSet<string> Assets, DateTimeOffset Start, DateTimeOffset End)> oneTime = [];
    private readonly List<DesignStoryOccurrence> placed = [];

    /// <summary>A recurring story with its placed occurrences and its next candidate.</summary>
    private sealed class StoryState(int index, DesignStory story, DesignStoryRecur recur, TimeSpan span, HashSet<string> assets)
    {
        public readonly int Index = index;
        public readonly DesignStory Story = story;
        public readonly DesignStoryRecur Recur = recur;
        public readonly TimeSpan Span = span;
        public readonly HashSet<string> Assets = assets;
        public readonly List<DesignStoryOccurrence> Placed = [];
        public int NextNumber = 1;
        public DateTimeOffset Drawn;
        public DateTimeOffset Candidate;
        public IReadOnlyList<DesignStoryEvent> NextEvents = [];
    }

    /// <summary>The schedule of a design (made once per design object and kept with it).</summary>
    public static DesignStorySchedule For(PlantDesign design) => Cache.GetValue(design, d => new DesignStorySchedule(d));

    private DesignStorySchedule(PlantDesign design)
    {
        this.design = design;
        zone = TimeZoneInfo.TryFindSystemTimeZoneById(design.Site.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
        for (int i = 0; i < design.Stories.Count; i++)
        {
            var story = design.Stories[i];
            var assets = AssetsOf(story);
            if (story.Recur is { } recur)
            {
                var state = new StoryState(i, story, recur, SpanOf(story, design.Failures, IsSignal), assets);
                recurring.Add(state);
                byId[story.Id] = state;
                Draw(state, design.StartUtc);
            }
            else if (story.Events.Count > 0 && assets.Count > 0)
            {
                var start = design.AnchorUtc + story.Events.Min(e => e.At);
                // A one-time story's events are relative to the anchor, so its "span" is where its last event ends.
                oneTime.Add((assets, start, design.AnchorUtc + SpanOf(story, design.Failures, IsSignal)));
            }
        }
    }

    private bool IsSignal(string tag) => design.Signals.Any(s => s.Tag == tag);

    /// <summary>The design has at least one recurring story.</summary>
    public bool HasRecurring => recurring.Count > 0;

    /// <summary>Every occurrence that starts in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>), in time order.</summary>
    public IReadOnlyList<DesignStoryOccurrence> Between(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        lock (sync)
        {
            PlaceThrough(toUtc);
            return placed.Where(o => o.StartUtc >= fromUtc && o.StartUtc < toUtc).ToList();
        }
    }

    /// <summary>The story's latest occurrence that starts at or before <paramref name="utc"/>; null before its first, or for a one-time story.</summary>
    public DesignStoryOccurrence? Latest(string story, DateTimeOffset utc)
    {
        if (!byId.TryGetValue(story, out var state)) return null;
        lock (sync)
        {
            PlaceThrough(utc);
            var list = state.Placed;
            int low = 0, high = list.Count - 1, found = -1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                if (list[middle].StartUtc <= utc) { found = middle; low = middle + 1; }
                else high = middle - 1;
            }
            return found < 0 ? null : list[found];
        }
    }

    /// <summary>Occurrence <paramref name="number"/> (1, 2, ...) of a recurring story.</summary>
    /// <exception cref="ArgumentException">The story is not a recurring story of the design, or the number is below 1.</exception>
    public DesignStoryOccurrence Occurrence(string story, int number)
    {
        if (!byId.TryGetValue(story, out var state) || number < 1)
            throw new ArgumentException($"Story '{story}' has no occurrence {number}: ask for occurrence 1 or later of a story with recur.", nameof(story));
        lock (sync)
        {
            while (state.Placed.Count < number && PlaceNext()) { }
            return state.Placed[number - 1];
        }
    }

    /// <summary>
    /// The longest a story should ever go without a new occurrence: its <c>every</c> upper
    /// bound and span, plus the longest local stretch its window allows no start, plus the
    /// longest one conflicting occurrence of a story sharing an asset can push it (that
    /// story's span plus the spacing). A larger gap means windows and conflicts keep
    /// pushing it; the preview reports it as design.story.recur_stale.
    /// </summary>
    public TimeSpan StaleLimit(string story)
    {
        var state = byId[story];
        var push = TimeSpan.Zero;
        foreach (var other in recurring.Where(o => o != state && o.Assets.Overlaps(state.Assets)))
            push = Max(push, other.Span + Max(state.Recur.Spacing, other.Recur.Spacing));
        foreach (var (assets, start, end) in oneTime.Where(o => o.Assets.Overlaps(state.Assets)))
            push = Max(push, end - start + state.Recur.Spacing);
        return state.Recur.Every.High + state.Span + LongestClosedStretch(state.Recur) + push;
    }

    /// <summary>
    /// design.story.recur_stale, at most once per recurring story: between two of its
    /// occurrences in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>) (counting the one
    /// before the window), or from its latest to <paramref name="toUtc"/>, more time passed than
    /// its <see cref="StaleLimit"/>. Before its first occurrence the gap counts from <c>first</c>'s
    /// upper bound minus <c>every</c>'s, so a story that never gets a slot is reported as well. It should not happen; it means windows and stories sharing
    /// an asset keep pushing the story's occurrences later. The preview lists these with the run's issues.
    /// </summary>
    public IReadOnlyList<DesignRuntimeIssue> StaleIssues(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        var issues = new List<DesignRuntimeIssue>();
        foreach (var state in recurring)
        {
            var limit = StaleLimit(state.Story.Id);
            var starts = Between(fromUtc, toUtc).Where(o => o.Story == state.Story.Id).Select(o => o.StartUtc).ToList();
            // Before its first occurrence, count from where a previous one would have been for the
            // first to be due by first's upper bound; so a story crowded out from the start is reported too.
            starts.Insert(0, Latest(state.Story.Id, fromUtc.AddTicks(-1))?.StartUtc ?? design.StartUtc + state.Recur.First.High - state.Recur.Every.High);
            starts.Add(toUtc);
            for (int i = 1; i < starts.Count; i++)
            {
                if (starts[i] - starts[i - 1] <= limit) continue;
                static string Days(TimeSpan span) => span.Hours == 0 ? Invariant($"{span.Days}d") : Invariant($"{span.Days}d{span.Hours}h");
                issues.Add(new DesignRuntimeIssue("design.story.recur_stale", Invariant($"$.stories[{state.Index}].recur"), starts[i],
                    Invariant($"Story {state.Story.Id} went {Days(starts[i] - starts[i - 1])} without a new occurrence (from {starts[i - 1]:yyyy-MM-dd HH:mm} UTC), longer than its limit of {Days(limit)} ") +
                    "(every's upper bound, its span, its window's longest closed stretch and one occurrence of a story sharing an asset). " +
                    "Its window or stories sharing an asset keep pushing it later: widen recur.hours or recur.days, shorten recur.spacing, or give the stories that share the asset shorter or different every ranges."));
                break;
            }
        }
        return issues;
    }

    /// <summary>
    /// Recurring stories a plant built at the design's anchor may show no example of on day one:
    /// either its first occurrence starts at or after the anchor (<see cref="DesignStoryBackfillGap.FirstStartUtc"/>
    /// is set: no occurrence in the history at this anchor), or <c>first</c>'s upper bound is not
    /// below the backfill, so a different seed, or a window that moves the start, can put it after
    /// the anchor (found in the 2026-12-18 live run: <c>first</c> 2-10 days with a 7-day backfill).
    /// Not an error: the story still occurs live. The design-file preview reports these as minor.
    /// </summary>
    public IReadOnlyList<DesignStoryBackfillGap> BackfillGaps()
    {
        var gaps = new List<DesignStoryBackfillGap>();
        foreach (var state in recurring)
        {
            var first = Occurrence(state.Story.Id, 1);
            bool noneAtAnchor = first.StartUtc >= design.AnchorUtc;
            bool mayFallAfter = state.Recur.First.High >= design.Backfill;
            if (noneAtAnchor || mayFallAfter)
                gaps.Add(new DesignStoryBackfillGap(state.Index, state.Story.Id, noneAtAnchor ? first.StartUtc : null, state.Recur.First.High, design.Backfill));
        }
        return gaps;
    }

    private static string Invariant(FormattableString text) => FormattableString.Invariant(text);

    /// <summary>A story's span: how long one occurrence lasts (see <see cref="SpanOf"/>).</summary>
    public TimeSpan Span(string story) => byId[story].Span;

    /// <summary>
    /// How long one occurrence of a recurring story lasts, from its start: the latest
    /// event's <c>at</c> plus its length, taking a range's upper end. Lengths: a degrade
    /// lasts <c>hours</c> (default 24) unless a later fail event of the same failure ends it
    /// (that event counts instead); a fail lasts its <c>repairMinutes</c> when given; a shift,
    /// hidden_cause or red_herring on a tag lasts its <c>hours</c> (a red herring 6 by
    /// default); anything else is an instant.
    /// </summary>
    internal static TimeSpan SpanOf(DesignStory story, IReadOnlyList<DesignFailure> failures, Func<string, bool> isSignal) =>
        story.Events.Count == 0 ? TimeSpan.Zero : story.Events.Max(e => e.At + LengthOf(story, e, failures, isSignal));

    private static TimeSpan LengthOf(DesignStory story, DesignStoryEvent storyEvent, IReadOnlyList<DesignFailure> failures, Func<string, bool> isSignal)
    {
        double hours = storyEvent.Kind switch
        {
            StoryEventKind.Degrade when FailureOf(storyEvent.Target, failures) is { } failure &&
                story.Events.Any(e => e.Kind == StoryEventKind.Fail && e.At > storyEvent.At && FailureOf(e.Target, failures) == failure) => 0,
            StoryEventKind.Degrade => High(storyEvent, "hours", 24),
            StoryEventKind.Fail => High(storyEvent, "repairMinutes", 0) / 60,
            StoryEventKind.RedHerring when isSignal(storyEvent.Target) => High(storyEvent, "hours", 6),
            StoryEventKind.Shift or StoryEventKind.HiddenCause when isSignal(storyEvent.Target) => High(storyEvent, "hours", 0),
            _ => 0
        };
        return TimeSpan.FromHours(Math.Max(0, hours));
    }

    /// <summary>The failure mode a story event acts on, as the engine resolves it: a failure id, or an asset's first failure mode.</summary>
    private static DesignFailure? FailureOf(string target, IReadOnlyList<DesignFailure> failures) =>
        failures.FirstOrDefault(f => f.Id == target) ?? failures.FirstOrDefault(f => f.Asset == target);

    /// <summary>A number parameter, or the upper end of a range parameter.</summary>
    private static double High(DesignStoryEvent storyEvent, string name, double fallback) =>
        storyEvent.Parameters.GetValueOrDefault(name) switch { double number => number, DesignNumberRange range => range.High, _ => fallback };

    /// <summary>The assets a story touches: targeted assets, failures' assets, operations' assets and tags' assets.</summary>
    private HashSet<string> AssetsOf(DesignStory story)
    {
        var assets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var storyEvent in story.Events)
        {
            string target = storyEvent.Target;
            string? asset = design.Assets.Any(a => a.Id == target) ? target
                : design.Failures.FirstOrDefault(f => f.Id == target)?.Asset
                ?? design.Operations.FirstOrDefault(o => o.Id == target)?.Asset
                ?? design.Signals.FirstOrDefault(s => s.Tag == target)?.Asset;
            if (asset is not null) assets.Add(asset);
        }
        return assets;
    }

    // ---------------- placing ----------------

    /// <summary>Places occurrences until every one starting at or before <paramref name="utc"/> is placed.</summary>
    private void PlaceThrough(DateTimeOffset utc)
    {
        var limit = design.StartUtc + Horizon;
        if (utc > limit) utc = limit;
        while (recurring.Count > 0 && recurring.Min(s => s.Candidate) <= utc && PlaceNext()) { }
    }

    /// <summary>
    /// Takes the earliest candidate (ties: declaration order). If its window or spacing
    /// moves it, it goes back among the candidates; otherwise it is placed and the story's
    /// next occurrence is drawn. Returns false only when there are no recurring stories.
    /// </summary>
    private bool PlaceNext()
    {
        while (true)
        {
            if (recurring.Count == 0) return false;
            var next = recurring.OrderBy(s => s.Candidate).ThenBy(s => s.Index).First();
            var adjusted = Adjust(next, next.Candidate);
            if (adjusted != next.Candidate)
            {
                next.Candidate = adjusted;
                continue;
            }
            var occurrence = new DesignStoryOccurrence(next.Story.Id, next.NextNumber, next.Candidate, next.Candidate + next.Span, next.Drawn, next.NextEvents);
            next.Placed.Add(occurrence);
            placed.Add(occurrence);
            next.NextNumber++;
            Draw(next, occurrence.StartUtc);
            return true;
        }
    }

    /// <summary>Draws the story's next occurrence: its start after <paramref name="from"/> and its range parameters.</summary>
    private void Draw(StoryState state, DateTimeOffset from)
    {
        var random = new PlantRandom(design.Seed, $"story:{state.Story.Id}:{state.NextNumber}");
        var interval = state.NextNumber == 1 ? state.Recur.First : state.Recur.Every;
        // Whole minutes from the low end, never past the high end.
        double extraMinutes = Math.Floor(random.NextDouble() * (Math.Floor((interval.High - interval.Low).TotalMinutes) + 1));
        state.Drawn = state.Candidate = from + interval.Low + TimeSpan.FromMinutes(extraMinutes);
        state.NextEvents = state.Story.Events.Select(e => Resolve(e, random)).ToList();
    }

    /// <summary>The event with each range parameter drawn (parameter names in ordinal order); the event itself when it has none.</summary>
    private static DesignStoryEvent Resolve(DesignStoryEvent storyEvent, PlantRandom random)
    {
        if (!storyEvent.Parameters.Values.Any(v => v is DesignNumberRange)) return storyEvent;
        var parameters = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in storyEvent.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
            parameters[name] = value is DesignNumberRange range ? random.Uniform(range.Low, range.High) : value;
        return storyEvent with { Parameters = parameters };
    }

    /// <summary>Moves a candidate start into the story's window and clear of other stories' occurrences, until it stays put.</summary>
    private DateTimeOffset Adjust(StoryState state, DateTimeOffset start)
    {
        while (true)
        {
            var windowed = InWindow(state.Recur, start);
            var spaced = ClearOfOthers(state, windowed);
            if (spaced == windowed) return windowed;
            start = spaced;
        }
    }

    /// <summary>The first instant at or after <paramref name="utc"/> inside the window (whole local minutes when it has to move).</summary>
    private DateTimeOffset InWindow(DesignStoryRecur recur, DateTimeOffset utc)
    {
        if (Allowed(recur, utc)) return utc;
        var minute = new DateTimeOffset((utc.UtcTicks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, TimeSpan.Zero);
        for (var t = minute; t < utc + WindowSearch; t = t.AddMinutes(1))
            if (Allowed(recur, t)) return t;
        return utc; // Not reachable with a loaded design: days has 1-7 entries and hours spans at least a minute.
    }

    private bool Allowed(DesignStoryRecur recur, DateTimeOffset utc)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        return AllowedLocal(recur, local.DayOfWeek, local.TimeOfDay);
    }

    private static bool AllowedLocal(DesignStoryRecur recur, DayOfWeek day, TimeSpan time)
    {
        if (recur.Days.Count > 0 && !recur.Days.Contains(day)) return false;
        if (recur.WindowFrom is not { } from || recur.WindowTo is not { } to) return true;
        return from < to ? time >= from && time < to : time >= from || time < to;
    }

    /// <summary>
    /// Moves a start past every occurrence of another story that shares an asset and would
    /// come within the spacing of [start, start + span). Placed occurrences all start at or
    /// before the candidate, so only their ends matter; one-time stretches may lie either side.
    /// </summary>
    private DateTimeOffset ClearOfOthers(StoryState state, DateTimeOffset start)
    {
        bool moved = true;
        while (moved)
        {
            moved = false;
            foreach (var other in recurring)
            {
                if (other == state || !other.Assets.Overlaps(state.Assets)) continue;
                var gap = Max(state.Recur.Spacing, other.Recur.Spacing);
                // One story's occurrences never overlap each other, so their ends rise with their
                // starts: clearing the latest placed one clears them all.
                if (other.Placed.Count > 0 && other.Placed[^1].EndUtc + gap > start)
                {
                    start = other.Placed[^1].EndUtc + gap;
                    moved = true;
                }
            }
            foreach (var (assets, oneStart, oneEnd) in oneTime)
                if (assets.Overlaps(state.Assets) && start < oneEnd + state.Recur.Spacing && start + state.Span + state.Recur.Spacing > oneStart)
                {
                    start = oneEnd + state.Recur.Spacing;
                    moved = true;
                }
        }
        return start;
    }

    /// <summary>
    /// The longest local stretch in which the window allows no start, over a week, plus an
    /// hour for a daylight saving change; zero without a window.
    /// </summary>
    private static TimeSpan LongestClosedStretch(DesignStoryRecur recur)
    {
        if (recur.Days.Count == 0 && recur.WindowFrom is null) return TimeSpan.Zero;
        const int week = 7 * 24 * 60;
        int longest = 0, run = 0;
        // Two weeks of local minutes, so a closed stretch across the week's end is counted whole.
        for (int minute = 0; minute < 2 * week; minute++)
        {
            int ofWeek = minute % week;
            bool open = AllowedLocal(recur, (DayOfWeek)(ofWeek / (24 * 60)), TimeSpan.FromMinutes(ofWeek % (24 * 60)));
            run = open ? 0 : run + 1;
            longest = Math.Max(longest, run);
        }
        return TimeSpan.FromMinutes(Math.Min(longest, week)) + TimeSpan.FromHours(1);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
