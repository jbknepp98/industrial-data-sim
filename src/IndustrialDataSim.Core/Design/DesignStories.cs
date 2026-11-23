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
    IReadOnlyList<string> Tags, IReadOnlyList<DesignMomentRow> Rows, string Description);

// Stories: planted events at times relative to the anchor.
//
// Every story event is queued at its time and emits story:<story>.<event> for rules
// (event.story, event.event), whatever its kind. What each kind does:
//   fail         the target failure mode (or the asset's first) fails then. If the asset
//                is already failed or under preventive work, the engine tries again every
//                10 minutes for up to 12 hours. Its repair takes `repairMinutes` when given.
//                The mode's own clock is left as it is.
//   degrade      the failure's warning ramp (failure.warning, and so its symptoms) rises
//                from 0 at the event to 1 when it fails: at the story's next `fail` event
//                of the same failure, else `hours` later (default 24), where the engine
//                plants the failure.
//   shift, hidden_cause, red_herring
//                on a tag: its value moves (DesignSignals.cs, StoryEffect). On any other
//                target they are markers: formulas read story("id").active and .progress,
//                and rules listening to the story event write the rows that show them.
//   hold         arms a forced quality failure for the target (DesignQuality.cs).
//   note         only the moment.
// story("id").active is true from the story's first event through its last;
// .progress runs 0 to 1 across them. Both are pure functions of time.
internal sealed partial class DesignSimulation
{
    private const int StoryFailureRetries = 72;
    private static readonly TimeSpan StoryFailureRetry = TimeSpan.FromMinutes(10);
    private const double DefaultDegradeHours = 24;

    /// <summary>Story events that fired in this run (story, event index, instant).</summary>
    private readonly List<(string Story, int Event, DateTimeOffset At)> storyFired = [];
    /// <summary>Warning ramps planted by degrade events, by failure id: [start, failure).</summary>
    private readonly Dictionary<string, List<(DateTimeOffset Start, DateTimeOffset End)>> storyRamps = new(StringComparer.Ordinal);

    /// <summary>Precomputes the degrade ramps (pure functions of the design).</summary>
    private void BuildStories()
    {
        foreach (var story in design.Stories)
            for (int i = 0; i < story.Events.Count; i++)
            {
                var storyEvent = story.Events[i];
                if (storyEvent.Kind != StoryEventKind.Degrade || StoryFailureMode(storyEvent.Target) is not { } failure) continue;
                var start = design.AnchorUtc + storyEvent.At;
                ListOf(storyRamps, failure.Definition.Id).Add((start, DegradeEnd(story, i, failure.Definition.Id)));
            }
    }

    /// <summary>When a degrade event's failure happens: the story's next fail event of the same failure, else the event plus `hours`.</summary>
    private DateTimeOffset DegradeEnd(DesignStory story, int index, string failure)
    {
        var storyEvent = story.Events[index];
        var start = design.AnchorUtc + storyEvent.At;
        var next = story.Events.Where(e => e.Kind == StoryEventKind.Fail && StoryFailureMode(e.Target)?.Definition.Id == failure && e.At > storyEvent.At)
            .OrderBy(e => e.At).FirstOrDefault();
        return next is not null ? design.AnchorUtc + next.At : start + TimeSpan.FromHours(Math.Max(0.1, StoryEffect.Number(storyEvent, "hours", DefaultDegradeHours)));
    }

    /// <summary>The failure mode a story event acts on: a failure id, or an asset's first failure mode.</summary>
    private FailureRuntime? StoryFailureMode(string target) =>
        failureModes.TryGetValue(target, out var mode) ? mode
            : assets.TryGetValue(target, out var asset) && asset.Failures.Count > 0 ? asset.Failures[0] : null;

    /// <summary>A failure's story warning (0 to 1) at an instant: rising across each degrade ramp, 0 outside them.</summary>
    internal double StoryWarning(string failure, DateTimeOffset utc)
    {
        if (!storyRamps.TryGetValue(failure, out var ramps)) return 0;
        double warning = 0;
        foreach (var (start, end) in ramps)
            if (utc >= start && utc < end) warning = Math.Max(warning, (utc - start) / (end - start));
        return warning;
    }

    /// <summary>story("id").active and .progress at an instant.</summary>
    internal static FormulaStoryStatus StoryStatus(PlantDesign design, string storyId, DateTimeOffset utc)
    {
        var story = design.Stories.FirstOrDefault(s => s.Id == storyId);
        if (story is null || story.Events.Count == 0) return new(false, 0);
        var first = design.AnchorUtc + story.Events.Min(e => e.At);
        var last = design.AnchorUtc + story.Events.Max(e => e.At);
        if (utc < first) return new(false, 0);
        if (utc > last) return new(false, 1);
        return new(true, last > first ? (utc - first) / (last - first) : 1);
    }

    FormulaStoryStatus IFormulaContext.Story(string story) => StoryStatus(design, story, now);

    /// <summary>Queues every story event at or after the plant start (a run from the start only; a snapshot holds the rest).</summary>
    private void ScheduleStories()
    {
        foreach (var story in design.Stories)
            for (int i = 0; i < story.Events.Count; i++)
            {
                var at = design.AnchorUtc + story.Events[i].At;
                if (at >= design.StartUtc) At(at, new DesignEvent(DesignEventKind.StoryEvent, Target: story.Id, Index: i));
            }
    }

    /// <summary>A story event's time has come: act by kind, then emit story:&lt;story&gt;.&lt;event&gt;.</summary>
    private void StoryEventDue(string storyId, int index)
    {
        var story = design.Stories.First(s => s.Id == storyId);
        var storyEvent = story.Events[index];
        storyFired.Add((storyId, index, now));
        switch (storyEvent.Kind)
        {
            case StoryEventKind.Fail:
                StoryFailure(storyId, index, 0);
                break;
            case StoryEventKind.Degrade when StoryFailureMode(storyEvent.Target) is { } failure:
                // Without a later fail event of the same failure, the degradation ends in a failure `hours` later.
                if (!story.Events.Any(e => e.Kind == StoryEventKind.Fail && e.At > storyEvent.At && StoryFailureMode(e.Target) == failure))
                    At(DegradeEnd(story, index, failure.Definition.Id), new DesignEvent(DesignEventKind.StoryFailure, Target: storyId, Index: index));
                break;
            case StoryEventKind.Hold:
                pendingHolds.Add(new PendingHold
                {
                    Story = storyId, Event = storyEvent.Id, Target = storyEvent.Target,
                    Parameter = storyEvent.Parameters.GetValueOrDefault("parameter") as string,
                    Value = storyEvent.Parameters.GetValueOrDefault("value") as double?
                });
                break;
        }
        Emit("story", storyId, storyEvent.Id, new() { ["story"] = storyId, ["event"] = storyEvent.Id });
    }

    /// <summary>A story failure: the mode fails now, or the engine tries again shortly when the asset is out of service.</summary>
    private void StoryFailure(string storyId, int index, int attempt)
    {
        var storyEvent = design.Stories.First(s => s.Id == storyId).Events[index];
        if (StoryFailureMode(storyEvent.Target) is not { } failure) return;
        var asset = assets[failure.Definition.Asset];
        if (failure.Active || asset.ActiveFailure is not null || asset.PreventiveInProgress)
        {
            if (attempt < StoryFailureRetries)
                At(now + StoryFailureRetry, new DesignEvent(DesignEventKind.StoryFailure, Target: storyId, Index: index, Version: attempt + 1));
            else
                ReportOnce("design.engine.planted_failure_skipped", $"$.stories[{design.Stories.ToList().FindIndex(s => s.Id == storyId)}].events[{index}]",
                    $"The story failure {storyEvent.Id} was skipped: {asset.Definition.Id} stayed failed or under preventive work for {StoryFailureRetries * StoryFailureRetry.TotalMinutes / 60:0} hours after its time. Plant it at another time.");
            return;
        }
        double repair = StoryEffect.Number(storyEvent, "repairMinutes", 0);
        StartFailure(asset, failure, planted: true, repair, story: storyId + "." + storyEvent.Id);
    }

    /// <summary>The moments of the story events that fired in this run, from what the engine recorded.</summary>
    private List<DesignStoryMoment> BuildMoments()
    {
        var moments = new List<DesignStoryMoment>();
        foreach (var (storyId, index, at) in storyFired)
        {
            var story = design.Stories.First(s => s.Id == storyId);
            var storyEvent = story.Events[index];
            string code = storyId + "." + storyEvent.Id;
            DateTimeOffset? happened = at;
            var rows = new List<DesignMomentRow>();
            var tags = new List<string>();
            var failure = StoryFailureMode(storyEvent.Target);
            switch (storyEvent.Kind)
            {
                case StoryEventKind.Fail:
                    var record = failures.FirstOrDefault(f => f.Story == code);
                    happened = record?.FailedUtc;
                    if (record is not null)
                    {
                        rows.Add(new("downtime_events", record.DowntimeId));
                        if (record.WorkOrderId is { } workOrder) rows.Add(new("work_orders", workOrder));
                    }
                    break;
                case StoryEventKind.Hold:
                    var result = qualityResults.FirstOrDefault(r => r.Story == code);
                    happened = result?.Utc;
                    if (result?.HoldKey is { } hold)
                        rows.Add(new(design.Quality.First(q => q.Id == result.Check).OnFail!.HoldTable, hold));
                    if (result is not null)
                        rows.AddRange(ruleWrites.Where(w => w.EventKind == "quality.result" && w.EventTarget == result.Check && w.Utc == result.Utc).Select(w => new DesignMomentRow(w.Table, w.Key)));
                    break;
            }
            rows.AddRange(ruleWrites.Where(w => w.EventKind == "story" && w.EventTarget == storyId && w.EventDetail == storyEvent.Id).Select(w => new DesignMomentRow(w.Table, w.Key)));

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
            moments.Add(new DesignStoryMoment(storyId, storyEvent.Id, storyEvent.Kind, storyEvent.Target, design.AnchorUtc + storyEvent.At, happened,
                tags.Distinct(StringComparer.Ordinal).Take(6).ToList(), rows.Distinct().ToList(), description));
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
