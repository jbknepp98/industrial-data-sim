using System.Collections.Concurrent;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Web;

/// <summary>A buffer's level at the end of the insight run.</summary>
public sealed record DesignBufferLevel(string Buffer, string Material, string Unit, double Capacity, double Level);

/// <summary>An asset's state at the end of the insight run.</summary>
public sealed record DesignAssetNow(string Asset, string State, StateCategory Category, DateTimeOffset SinceUtc);

/// <summary>
/// What a 3.0 plant has done so far, worked out by running its design offline from the
/// plant start to <see cref="ThroughUtc"/> (the stored anchor reproduces exactly the
/// history the live plant wrote): KPI values, buffer levels, each area's utilization and
/// downtime, and the story moments with the time each actually showed. The plant browser's
/// Summary and the demo guide read it; Postgres and Historian stay the source for rows
/// and tag values.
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
    /// <summary>Runs the design to <paramref name="throughUtc"/> and reads the insight off the run.</summary>
    public static DesignInsight Compute(PlantDesign design, DateTimeOffset throughUtc, DateTimeOffset nowUtc)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var end = throughUtc > design.StartUtc.AddMinutes(1) ? throughUtc : design.StartUtc.AddMinutes(1);
        var run = DesignEngine.Run(design, end);
        return FromRun(run, nowUtc, watch.Elapsed);
    }

    /// <summary>The insight of a finished run (from the plant start to its end).</summary>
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
        return new DesignInsight(run.EndUtc, nowUtc, runTime, kpis, buffers, assets, DesignPreview.Areas(run), run.StoryMoments, run.Failures.Count);
    }
}

/// <summary>
/// One <see cref="DesignInsight"/> per 3.0 plant, kept for <see cref="MaxAge"/>. Computing
/// it runs the plant's whole history again (about 3 s for 30 days of the steel example,
/// and growing with the plant's age), so the Summary's 15-second refresh must not repeat
/// it: concurrent readers of one plant wait for a single computation and share it. The
/// key includes the stored model's hash and anchor, so a rebuilt plant never reads the
/// insight of the plant it replaced.
/// </summary>
public sealed class DesignInsights(Func<DateTimeOffset> clock)
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    private sealed class Entry
    {
        public readonly object Gate = new();
        public DesignInsight? Value;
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
            if (entry.Value is { } cached && now - cached.ComputedUtc < MaxAge && cached.ThroughUtc <= throughUtc) return cached;
            entry.Value = DesignInsight.Compute(design, throughUtc, now);
            return entry.Value;
        }
    }
}
