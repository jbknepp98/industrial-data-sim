using System.Collections.Concurrent;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Web;

/// <summary>A buffer's level at the end of the insight run.</summary>
public sealed record DesignBufferLevel(string Buffer, string Material, string Unit, double Capacity, double Level);

/// <summary>An asset's state at the end of the insight run.</summary>
public sealed record DesignAssetNow(string Asset, string State, StateCategory Category, DateTimeOffset SinceUtc);

/// <summary>
/// What a 3.0 plant has done, worked out by running its design offline up to
/// <see cref="ThroughUtc"/> (the stored anchor reproduces exactly the history the live plant
/// wrote): KPI values, buffer levels, each area's utilization and downtime over the run from
/// <see cref="FromUtc"/>, and the story moments with the time each actually showed. The plant
/// browser's Summary and the demo guide read it; Postgres and Historian stay the source for
/// rows and tag values.
/// </summary>
public sealed record DesignInsight(
    DateTimeOffset ThroughUtc,
    DateTimeOffset ComputedUtc,
    TimeSpan RunTime,
    IReadOnlyList<DesignPreviewKpi> Kpis,
    IReadOnlyList<DesignBufferLevel> Buffers,
    IReadOnlyList<DesignAssetNow> Assets,
    IReadOnlyList<DesignPreviewArea> Areas,
    IReadOnlyList<DesignStoryMoment> Moments,
    int Failures)
{
    /// <summary>
    /// Where the run behind the areas and failure count started: the plant start, or a
    /// checkpoint when the plant is older than <see cref="DesignInsights.Window"/>.
    /// </summary>
    public DateTimeOffset FromUtc { get; init; }

    /// <summary>
    /// Every story moment of the run behind this insight (from <see cref="FromUtc"/>), one per
    /// occurrence of a recurring story, unlike <see cref="Moments"/>, which keeps each story
    /// event's latest. The design-file service lists past occurrences from it.
    /// </summary>
    public IReadOnlyList<DesignStoryMoment> RunMoments { get; init; } = [];

    /// <summary>Runs the design from its start to <paramref name="throughUtc"/> and reads the insight off the run.</summary>
    public static DesignInsight Compute(PlantDesign design, DateTimeOffset throughUtc, DateTimeOffset nowUtc)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = DesignEngine.Run(design, EndOf(design, throughUtc));
        return FromRun(run, nowUtc, watch.Elapsed);
    }

    /// <summary>The end of an insight run: the delivery point, but at least a minute after the plant start.</summary>
    internal static DateTimeOffset EndOf(PlantDesign design, DateTimeOffset throughUtc) =>
        throughUtc > design.StartUtc.AddMinutes(1) ? throughUtc : design.StartUtc.AddMinutes(1);

    /// <summary>The insight of a finished run (from the plant start, or a snapshot, to its end).</summary>
    public static DesignInsight FromRun(DesignRun run, DateTimeOffset nowUtc, TimeSpan runTime)
    {
        var design = run.Design;
        var kpis = DesignPreview.Kpis(run);
        var buffers = design.Buffers.Select(b =>
        {
            var last = run.BufferSegments.Where(s => s.Buffer == b.Id).OrderBy(s => s.End).LastOrDefault();
            string unit = design.Materials.FirstOrDefault(m => m.Id == b.Material)?.Unit ?? "";
            return new DesignBufferLevel(b.Id, b.Material, unit, b.Capacity, Math.Round(last?.To ?? b.Initial, 3));
        }).ToList();
        var assets = run.Segments.GroupBy(s => s.Asset, StringComparer.Ordinal)
            .Select(g => g.OrderBy(s => s.Start).Last())
            .Select(s => new DesignAssetNow(s.Asset, s.State, s.Category, s.Start)).ToList();
        return new DesignInsight(run.EndUtc, nowUtc, runTime, kpis, buffers, assets, DesignPreview.Areas(run), run.StoryMoments, run.Failures.Count)
        {
            FromUtc = run.StartUtc, RunMoments = run.StoryMoments
        };
    }
}

/// <summary>
/// One <see cref="DesignInsight"/> per 3.0 plant, kept for <see cref="MaxAge"/>, so the
/// Summary's 15-second refresh does not rerun the engine: concurrent readers of one plant
/// wait for a single computation and share it. The key includes the stored model's hash and
/// anchor, so a rebuilt plant never reads the insight of the plant it replaced.
///
/// Cost bound. Rerunning a plant's whole history grows with its age (steel: about 3 s at 30
/// days, 5.6 s at 90 days). So once a plant is older than <see cref="Window"/> plus a day,
/// each computation also captures an engine snapshot (a checkpoint) at the window's start,
/// and the next one resumes from it: a refresh runs about <see cref="Window"/> plus at most
/// <see cref="CheckpointStep"/> of history whatever the plant's age. Only the first
/// computation after the web process starts replays from the plant start. Resuming is exact
/// (the engine's snapshot guarantee), so values are those of a full run wherever they read
/// only the window: buffer levels and asset states at the end, and KPIs whose aggregate
/// windows are at most 30 days (KPI windows are written in the design; longer ones read only
/// the window). Areas and the failure count cover the run from <see cref="DesignInsight.FromUtc"/>.
/// Story moments seen by any earlier computation are kept, so moments before the checkpoint
/// still show with the time they happened.
/// </summary>
public sealed class DesignInsights(Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>How much history a refresh of an older plant reruns (the longest KPI window the examples use is 30 days).</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    /// <summary>How far the checkpoint may fall behind the window's start before a new one is captured.</summary>
    public static readonly TimeSpan CheckpointStep = TimeSpan.FromDays(1);

    private sealed class Entry
    {
        public readonly object Gate = new();
        public DesignInsight? Value;
        /// <summary>An engine snapshot at or before the window's start, from an earlier computation.</summary>
        public DesignSnapshot? Checkpoint;
        /// <summary>Every story moment seen so far, by story and event.</summary>
        public readonly Dictionary<(string Story, string Event), DesignStoryMoment> Moments = [];
    }

    private readonly ConcurrentDictionary<string, Entry> cache = new(StringComparer.Ordinal);

    /// <summary>The plant's insight through <paramref name="throughUtc"/>, from the cache when it is at most <see cref="MaxAge"/> old.</summary>
    public DesignInsight Get(PlantDesign design, string modelSha256, DateTimeOffset throughUtc)
    {
        string key = $"{design.Simulation}|{modelSha256}|{design.AnchorUtc.UtcTicks}";
        // Only the current model of a plant is kept.
        foreach (var stale in cache.Keys.Where(k => k.StartsWith(design.Simulation + "|", StringComparison.Ordinal) && k != key)) cache.TryRemove(stale, out _);
        var entry = cache.GetOrAdd(key, _ => new Entry());
        lock (entry.Gate)
        {
            var now = clock();
            // Reused only while it is recent in both clocks: computed at most MaxAge ago, and for a
            // delivery point at most MaxAge behind the one asked for. During a backfill the delivery
            // point races ahead of real time, so an insight from early in the backfill is never shown
            // for minutes after the plant went live (seen in the 3.0.0-rc.1 live run).
            if (entry.Value is { } cached && now - cached.ComputedUtc < MaxAge
                && cached.ThroughUtc <= throughUtc && throughUtc - cached.ThroughUtc <= MaxAge) return cached;
            entry.Value = Compute(entry, design, throughUtc, now);
            return entry.Value;
        }
    }

    /// <summary>Runs from the checkpoint when it is at or before the window's start, else from the plant start; moves the checkpoint forward.</summary>
    private static DesignInsight Compute(Entry entry, PlantDesign design, DateTimeOffset throughUtc, DateTimeOffset now)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var end = DesignInsight.EndOf(design, throughUtc);
        var windowStart = end - Window;
        // A checkpoint after the window's start (the delivery point moved back, which a rebuild would key apart anyway) is not used.
        var from = entry.Checkpoint is { } checkpoint && checkpoint.AtUtc <= windowStart ? checkpoint : null;
        var runStart = from?.AtUtc ?? design.StartUtc;
        DateTimeOffset? capture = windowStart > runStart + CheckpointStep ? windowStart : null;
        var run = DesignEngine.Run(design, end, from, capture);
        if (run.Snapshot is { } snapshot) entry.Checkpoint = snapshot;
        // The latest moment of each story event: a recurring story's later occurrence replaces the earlier one's.
        foreach (var moment in run.StoryMoments) entry.Moments[(moment.Story, moment.Event)] = moment;
        var insight = DesignInsight.FromRun(run, now, watch.Elapsed);
        var moments = entry.Moments.Values.OrderBy(m => m.PlannedUtc).ThenBy(m => m.Story, StringComparer.Ordinal).ThenBy(m => m.Event, StringComparer.Ordinal).ToList();
        return insight with { Moments = moments };
    }
}
