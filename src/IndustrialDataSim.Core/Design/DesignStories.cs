using System.Globalization;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

/// <summary>A row to look at for a story moment.</summary>
public sealed record DesignMomentRow(string Table, string Key);

/// <summary>
/// What a story event left in the data: when it was planted and when it actually showed
/// (a failure waits for an asset that is out of service; a forced hold waits for the next
/// check), the tags and rows to look at, and what it reveals. The preview and the demo
/// guide list these.
/// </summary>
public sealed record DesignStoryMoment(string Story, string Event, StoryEventKind Kind, string Target, DateTimeOffset PlannedUtc, DateTimeOffset? HappenedUtc,
    IReadOnlyList<string> Tags, IReadOnlyList<DesignMomentRow> Rows, string Description)
{
    /// <summary>The occurrence of a recurring story (1, 2, ...); 0 for a one-time story.</summary>
    public int Occurrence { get; init; }
}

// Stories: planted events at times relative to the anchor (one-time stories), or relative
// to the start of each occurrence of a recurring story (DesignStorySchedule.cs places the
// occurrences; occurrence n of a story is written "story #n" below).
//
// Every story event is queued at its time and emits story:<story>.<event> for rules
// (event.story, event.event, event.occurrence), whatever its kind. What each kind does:
//   fail         the target failure mode (or the asset's first) fails then. If the asset
//                is already failed or under preventive work, the engine tries again every
//                10 minutes for up to 12 hours. Its repair takes `repairMinutes` when given.
//                The mode's own clock is left as it is.
//   degrade      the failure's warning ramp (failure.warning, and so its symptoms) rises
//                from 0 at the event to 1 when it fails: at the story's next `fail` event
//                of the same failure (in the same occurrence), else `hours` later (default
//                24), where the engine plants the failure.
//   shift, hidden_cause, red_herring
//                on a tag: its value moves (DesignSignals.cs, StoryEffect). On any other
//                target they are markers: formulas read story("id").active and .progress,
//                and rules listening to the story event write the rows that show them.
//   hold         arms a forced quality failure for the target (DesignQuality.cs).
//   note         only the moment.
// story("id").active is true from the story's first event through its last (of the
// occurrence in progress, for a recurring story); .progress runs 0 to 1 across them.
// Both are pure functions of time.
//
// Queueing: a one-time story's events are all queued when the run starts. A recurring
// story has only its next occurrence's start in the queue (a StoryOccurrence event); when
// it comes, that occurrence's events and the following occurrence's start are queued.
// Ramps, tag effects and status of recurring stories are looked up by time from the
// schedule, so they stay pure functions of time without an endless list.
//
// Numbering: a recurring story's occurrences are numbered 1, 2, ...; queue events,
// failure records, quality results and moments of a one-time story carry 0, and its
// event.occurrence reads 1.
internal sealed partial class DesignSimulation
{
    private const int StoryFailureRetries = 72;
    private static readonly TimeSpan StoryFailureRetry = TimeSpan.FromMinutes(10);
    private const double DefaultDegradeHours = 24;

    /// <summary>Story events that fired in this run (story, event index, occurrence or 0, instant).</summary>
    private readonly List<(string Story, int Event, int Occurrence, DateTimeOffset At)> storyFired = [];
    /// <summary>Warning ramps planted by degrade events of one-time stories, by failure id: [start, failure).</summary>
    private readonly Dictionary<string, List<(DateTimeOffset Start, DateTimeOffset End)>> storyRamps = new(StringComparer.Ordinal);
    /// <summary>Degrade events of recurring stories, by failure id: (story, event index); their ramps are looked up per occurrence.</summary>
    private readonly Dictionary<string, List<(DesignStory Story, int Event)>> recurringRamps = new(StringComparer.Ordinal);

    private DesignStorySchedule StorySchedule => DesignStorySchedule.For(design);

    /// <summary>Precomputes the degrade ramps of one-time stories and indexes the degrade events of recurring ones.</summary>
    private void BuildStories()
    {
        foreach (var story in design.Stories)
            for (int i = 0; i < story.Events.Count; i++)
            {
                var storyEvent = story.Events[i];
                if (storyEvent.Kind != StoryEventKind.Degrade || StoryFailureMode(storyEvent.Target) is not { } failure) continue;
                if (story.Recur is not null)
                    ListOf(recurringRamps, failure.Definition.Id).Add((story, i));
                else
                    ListOf(storyRamps, failure.Definition.Id).Add((design.AnchorUtc + storyEvent.At, DegradeEnd(story, i, failure.Definition.Id, 0)));
            }
    }

    /// <summary>A story event as it happens: for a recurring story, with the occurrence's drawn parameters.</summary>
    private DesignStoryEvent EventOf(DesignStory story, int index, int occurrence) =>
        occurrence == 0 ? story.Events[index] : StorySchedule.Occurrence(story.Id, occurrence).Events[index];

    /// <summary>When a story event is planted: the anchor plus its at, or its occurrence's start plus its at.</summary>
    private DateTimeOffset PlannedUtc(DesignStory story, int index, int occurrence) =>
        occurrence == 0 ? design.AnchorUtc + story.Events[index].At : StorySchedule.Occurrence(story.Id, occurrence).EventUtc(index);

    /// <summary>When a degrade event's failure happens: the story's next fail event of the same failure, else the event plus `hours`.</summary>
    private DateTimeOffset DegradeEnd(DesignStory story, int index, string failure, int occurrence)
    {
        var storyEvent = EventOf(story, index, occurrence);
        var start = PlannedUtc(story, index, occurrence);
        int next = -1;
        for (int i = 0; i < story.Events.Count; i++)
        {
            var candidate = story.Events[i];
            if (candidate.Kind == StoryEventKind.Fail && candidate.At > storyEvent.At && StoryFailureMode(candidate.Target)?.Definition.Id == failure &&
                (next < 0 || candidate.At < story.Events[next].At))
                next = i;
        }
        return next >= 0 ? PlannedUtc(story, next, occurrence) : start + TimeSpan.FromHours(Math.Max(0.1, StoryEffect.Number(storyEvent, "hours", DefaultDegradeHours)));
    }

    /// <summary>The failure mode a story event acts on: a failure id, or an asset's first failure mode.</summary>
    private FailureRuntime? StoryFailureMode(string target) =>
        failureModes.TryGetValue(target, out var mode) ? mode
            : assets.TryGetValue(target, out var asset) && asset.Failures.Count > 0 ? asset.Failures[0] : null;

    /// <summary>A failure's story warning (0 to 1) at an instant: rising across each degrade ramp, 0 outside them.</summary>
    internal double StoryWarning(string failure, DateTimeOffset utc)
    {
        double warning = 0;
        if (storyRamps.TryGetValue(failure, out var ramps))
            foreach (var (start, end) in ramps)
                if (utc >= start && utc < end) warning = Math.Max(warning, (utc - start) / (end - start));
        if (recurringRamps.TryGetValue(failure, out var degrades))
            foreach (var (story, index) in degrades)
            {
                // An occurrence ends before the next starts (its span is below every), so only the latest one can be ramping.
                if (StorySchedule.Latest(story.Id, utc) is not { } occurrence) continue;
                var start = occurrence.EventUtc(index);
                if (utc < start) continue;
                var end = DegradeEnd(story, index, failure, occurrence.Number);
                if (utc < end) warning = Math.Max(warning, (utc - start) / (end - start));
            }
        return warning;
    }

    /// <summary>story("id").active and .progress at an instant.</summary>
    internal static FormulaStoryStatus StoryStatus(PlantDesign design, string storyId, DateTimeOffset utc)
    {
        var story = design.Stories.FirstOrDefault(s => s.Id == storyId);
        if (story is null || story.Events.Count == 0) return new(false, 0);
        var firstAt = story.Events.Min(e => e.At);
        var lastAt = story.Events.Max(e => e.At);
        DateTimeOffset origin;
        if (story.Recur is null) origin = design.AnchorUtc;
        else if (DesignStorySchedule.For(design).Latest(storyId, utc - firstAt) is { } occurrence) origin = occurrence.StartUtc;
        else return new(false, 0); // before the first occurrence
        var first = origin + firstAt;
        var last = origin + lastAt;
        if (utc < first) return new(false, 0);
        if (utc > last) return new(false, 1);
        return new(true, last > first ? (utc - first) / (last - first) : 1);
    }

    FormulaStoryStatus IFormulaContext.Story(string story) => StoryStatus(design, story, now);

    /// <summary>
    /// Queues every one-time story event at or after the plant start, and the first
    /// occurrence of each recurring story (a run from the start only; a snapshot holds the rest).
    /// </summary>
    private void ScheduleStories()
    {
        foreach (var story in design.Stories)
        {
            if (story.Recur is not null)
            {
                At(StorySchedule.Occurrence(story.Id, 1).StartUtc, new DesignEvent(DesignEventKind.StoryOccurrence, Target: story.Id, Occurrence: 1));
                continue;
            }
            for (int i = 0; i < story.Events.Count; i++)
            {
                var at = design.AnchorUtc + story.Events[i].At;
                if (at >= design.StartUtc) At(at, new DesignEvent(DesignEventKind.StoryEvent, Target: story.Id, Index: i));
            }
        }
    }

    /// <summary>An occurrence of a recurring story starts: queue its events and the next occurrence.</summary>
    private void StoryOccurrenceDue(string storyId, int number)
    {
        var schedule = StorySchedule;
        var occurrence = schedule.Occurrence(storyId, number);
        for (int i = 0; i < occurrence.Events.Count; i++)
            At(occurrence.EventUtc(i), new DesignEvent(DesignEventKind.StoryEvent, Target: storyId, Index: i, Occurrence: number));
        At(schedule.Occurrence(storyId, number + 1).StartUtc, new DesignEvent(DesignEventKind.StoryOccurrence, Target: storyId, Occurrence: number + 1));
    }

    /// <summary>A story event's time has come: act by kind, then emit story:&lt;story&gt;.&lt;event&gt;.</summary>
    private void StoryEventDue(string storyId, int index, int occurrence)
    {
        var story = design.Stories.First(s => s.Id == storyId);
        var storyEvent = EventOf(story, index, occurrence);
        storyFired.Add((storyId, index, occurrence, now));
        switch (storyEvent.Kind)
        {
            case StoryEventKind.Fail:
                StoryFailure(storyId, index, 0, occurrence);
                break;
            case StoryEventKind.Degrade when StoryFailureMode(storyEvent.Target) is { } failure:
                // Without a later fail event of the same failure, the degradation ends in a failure `hours` later.
                if (!story.Events.Any(e => e.Kind == StoryEventKind.Fail && e.At > storyEvent.At && StoryFailureMode(e.Target) == failure))
                    At(DegradeEnd(story, index, failure.Definition.Id, occurrence),
                        new DesignEvent(DesignEventKind.StoryFailure, Target: storyId, Index: index, Occurrence: occurrence));
                break;
            case StoryEventKind.Hold:
                pendingHolds.Add(new PendingHold
                {
                    Story = storyId, Event = storyEvent.Id, Occurrence = occurrence, Target = storyEvent.Target,
                    Parameter = storyEvent.Parameters.GetValueOrDefault("parameter") as string,
                    Value = storyEvent.Parameters.GetValueOrDefault("value") as double?
                });
                break;
        }
        Emit("story", storyId, storyEvent.Id, new() { ["story"] = storyId, ["event"] = storyEvent.Id, ["occurrence"] = (long)Math.Max(1, occurrence) });
    }

    /// <summary>A story failure: the mode fails now, or the engine tries again shortly when the asset is out of service.</summary>
    private void StoryFailure(string storyId, int index, int attempt, int occurrence)
    {
        var story = design.Stories.First(s => s.Id == storyId);
        var storyEvent = EventOf(story, index, occurrence);
        if (StoryFailureMode(storyEvent.Target) is not { } failure) return;
        var asset = assets[failure.Definition.Asset];
        if (failure.Active || asset.ActiveFailure is not null || asset.PreventiveInProgress)
        {
            if (attempt < StoryFailureRetries)
                At(now + StoryFailureRetry, new DesignEvent(DesignEventKind.StoryFailure, Target: storyId, Index: index, Version: attempt + 1, Occurrence: occurrence));
            else
                ReportOnce("design.engine.planted_failure_skipped", $"$.stories[{design.Stories.ToList().FindIndex(s => s.Id == storyId)}].events[{index}]",
                    $"The story failure {storyEvent.Id}{(occurrence > 0 ? Invariant($" (occurrence {occurrence})") : "")} was skipped: {asset.Definition.Id} stayed failed or under preventive work for {StoryFailureRetries * StoryFailureRetry.TotalMinutes / 60:0} hours after its time. " +
                    (story.Recur is null ? "Plant it at another time." : "Its other occurrences are unaffected; to make this rarer, plant the story's events clear of the asset's preventive work or lengthen recur.spacing."));
            return;
        }
        double repair = StoryEffect.Number(storyEvent, "repairMinutes", 0);
        StartFailure(asset, failure, planted: true, repair, story: storyId + "." + storyEvent.Id, storyOccurrence: occurrence);
    }

    /// <summary>The moments of the story events that fired in this run, from what the engine recorded.</summary>
    private List<DesignStoryMoment> BuildMoments()
    {
        var moments = new List<DesignStoryMoment>();
        foreach (var (storyId, index, occurrence, at) in storyFired)
        {
            var story = design.Stories.First(s => s.Id == storyId);
            var storyEvent = EventOf(story, index, occurrence);
            string code = storyId + "." + storyEvent.Id;
            DateTimeOffset? happened = at;
            var rows = new List<DesignMomentRow>();
            var tags = new List<string>();
            var failure = StoryFailureMode(storyEvent.Target);
            switch (storyEvent.Kind)
            {
                case StoryEventKind.Fail:
                    var record = failures.FirstOrDefault(f => f.Story == code && f.StoryOccurrence == occurrence);
                    happened = record?.FailedUtc;
                    if (record is not null)
                    {
                        rows.Add(new("downtime_events", record.DowntimeId));
                        if (record.WorkOrderId is { } workOrder) rows.Add(new("work_orders", workOrder));
                    }
                    break;
                case StoryEventKind.Hold:
                    var result = qualityResults.FirstOrDefault(r => r.Story == code && r.StoryOccurrence == occurrence);
                    happened = result?.Utc;
                    if (result?.HoldKey is { } hold)
                        rows.Add(new(design.Quality.First(q => q.Id == result.Check).OnFail!.HoldTable, hold));
                    if (result is not null)
                        rows.AddRange(ruleWrites.Where(w => w.EventKind == "quality.result" && w.EventTarget == result.Check && w.Utc == result.Utc).Select(w => new DesignMomentRow(w.Table, w.Key)));
                    break;
            }
            // The rows rules wrote on this story event: at the instant it fired (a recurring story's event fires once per occurrence).
            rows.AddRange(ruleWrites.Where(w => w.EventKind == "story" && w.EventTarget == storyId && w.EventDetail == storyEvent.Id && w.Utc == at)
                .Select(w => new DesignMomentRow(w.Table, w.Key)));

            if (design.Signals.Any(s => s.Tag == storyEvent.Target)) tags.Add(storyEvent.Target);
            if (failure is not null && storyEvent.Kind is StoryEventKind.Fail or StoryEventKind.Degrade)
                tags.AddRange(failure.Definition.Symptoms.Select(s => s.Signal));
            string? asset = assets.ContainsKey(storyEvent.Target) ? storyEvent.Target
                : failure is not null ? failure.Definition.Asset
                : design.Operations.FirstOrDefault(o => o.Id == storyEvent.Target)?.Asset
                ?? design.Signals.FirstOrDefault(s => s.Tag == storyEvent.Target)?.Asset;
            if (asset is not null) tags.AddRange(design.Signals.Where(s => s.Asset == asset).Select(s => s.Tag));
            if (design.Materials.Any(m => m.Id == storyEvent.Target))
            {
                var makers = design.Operations.Where(o => o.Produces.Concat(o.Consumes).Any(f => f.Material == storyEvent.Target)).Select(o => o.Asset).ToHashSet(StringComparer.Ordinal);
                tags.AddRange(design.Signals.Where(s => s.Asset is { } a && makers.Contains(a)).Select(s => s.Tag));
            }
            string description = storyEvent.Reveals ?? DescribeStoryEvent(storyEvent);
            moments.Add(new DesignStoryMoment(storyId, storyEvent.Id, storyEvent.Kind, storyEvent.Target, PlannedUtc(story, index, occurrence), happened,
                tags.Distinct(StringComparer.Ordinal).Take(6).ToList(), rows.Distinct().ToList(), description) { Occurrence = occurrence });
        }
        return moments;
    }

    private static string DescribeStoryEvent(DesignStoryEvent storyEvent) => storyEvent.Kind switch
    {
        StoryEventKind.Fail => $"{storyEvent.Target} fails.",
        StoryEventKind.Degrade => $"{storyEvent.Target} starts to degrade before it fails.",
        StoryEventKind.Shift => $"{storyEvent.Target} shifts.",
        StoryEventKind.Hold => $"A quality check on {storyEvent.Target} fails and opens a hold.",
        StoryEventKind.RedHerring => $"{storyEvent.Target} shows an anomaly that is not the cause.",
        StoryEventKind.HiddenCause => $"{storyEvent.Target} changes; this is the underlying cause.",
        _ => $"Note on {storyEvent.Target}."
    };

    internal static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
