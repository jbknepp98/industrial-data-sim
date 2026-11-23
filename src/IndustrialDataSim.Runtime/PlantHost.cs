using System.Text.Json;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Core.Simulation;

namespace IndustrialDataSim.Runtime;

/// <summary>Counters for one host cycle, reported to the caller and the log.</summary>
public sealed record PlantCycle(DateTimeOffset ThroughUtc, int RowsApplied, int PointsPublished, int Batches, bool CaughtUp);

/// <summary>
/// Runs an admitted plant live: backfill first, then real time, until stopped.
///
/// Each cycle runs the deterministic engine from the latest snapshot (or the
/// plant start) through the delivery point plus the model's look-ahead. For a
/// 2.0 plant the look-ahead covers every failure mode's warning period, so a
/// unit's vibration already rises before the failure that the engine will
/// produce, exactly as it does in the offline preview. Only rows and samples
/// at or before now are delivered: the future is never written.
///
/// Snapshots keep each cycle's cost independent of the plant's age. Once rows
/// and tags are delivered past a whole hour of plant time, the engine state at
/// that hour is saved in Postgres and later cycles start from it. A catch-up
/// after sleep, power loss or a long stop advances at most BackfillSliceHours
/// of plant time per cycle, so it is bounded too. A snapshot that cannot be
/// used (another engine version, damaged, ahead of delivery) is ignored and the
/// plant replays from its start: slower, never different.
///
/// The engine is behind IPlantRuntimeModel: a 2.0 plant (LegacyPlantModel) runs
/// exactly as before, with every tag on one grid from the plant start; a 3.0
/// design (DesignRuntimeModel) samples each tag on its own grid (see
/// FirstInstantAtOrAfter) and needs no warning look-ahead.
///
/// Rows go to Postgres through PlantStore (exactly-once effect). Tag samples go
/// to Historian in bounded batches. The publish intent is recorded before each
/// send and cleared after; if the host dies in between (power loss, kill), the
/// next start sends that batch again. Plant tags are deterministic, so a resent
/// point is the same tag, time and value.
/// </summary>
public sealed class PlantHost
{
    private const int MaximumPointsPerBatch = 1000;
    internal const double BackfillSliceHours = 6;
    private readonly PlantStore store;
    private readonly IPlantRuntimeModel model;
    private readonly HistorianClient? historian;
    private readonly string dataset;
    private readonly IReadOnlyList<TagGrid> grids;
    private RuntimeSnapshot? snapshot;
    private bool snapshotLoaded;

    /// <summary>Tags that share one sample grid (all 2.0 tags; 3.0 tags with the same period).</summary>
    private sealed record TagGrid(long StepTicks, long OriginTicks, IReadOnlyList<RuntimeTag> Tags)
    {
        /// <summary>The first instant of this grid at or after <paramref name="ticks"/> (which is never before the origin).</summary>
        public long FirstAtOrAfter(long ticks) => OriginTicks + (ticks - OriginTicks + StepTicks - 1) / StepTicks * StepTicks;

        public bool Contains(long ticks) => (ticks - OriginTicks) % StepTicks == 0;
    }

    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Receives (event, message) for snapshot conditions worth a log line.</summary>
    public Action<string, string>? Notice { get; set; }

    /// <summary>A 2.0 plant (see <see cref="LegacyPlantModel"/>).</summary>
    public PlantHost(PlantStore store, PlantModel model, HistorianClient? historian, string dataset)
        : this(store, new LegacyPlantModel(model), historian, dataset)
    {
    }

    public PlantHost(PlantStore store, IPlantRuntimeModel model, HistorianClient? historian, string dataset)
    {
        this.store = store;
        this.model = model;
        this.historian = historian;
        this.dataset = dataset;
        // Grouped in order of first appearance, so a 2.0 plant (one grid) publishes its tags in model order.
        grids = model.Tags.GroupBy(t => (t.Sample.Ticks, t.GridOrigin.UtcTicks))
            .Select(g => new TagGrid(g.Key.Item1, g.Key.Item2, g.ToList())).ToList();
    }

    /// <summary>Hours of engine look-ahead (see <see cref="IPlantRuntimeModel.LookaheadHours"/>).</summary>
    internal double LookaheadHours => model.LookaheadHours;

    /// <summary>The snapshot the next cycle starts from; null when it replays from the plant start.</summary>
    internal RuntimeSnapshot? Snapshot => snapshot;

    /// <summary>
    /// The first sample instant of any tag at or after <paramref name="utc"/> (never before
    /// the plant start), or <see cref="DateTimeOffset.MaxValue"/> when the plant has no tags.
    /// For a 2.0 plant this is the next step of its one grid from the plant start, as it
    /// always was.
    /// </summary>
    private DateTimeOffset FirstInstantAtOrAfter(DateTimeOffset utc)
    {
        long ticks = Math.Max(utc.UtcTicks, model.StartUtc.UtcTicks);
        long first = long.MaxValue;
        foreach (var grid in grids) first = Math.Min(first, grid.FirstAtOrAfter(ticks));
        return first == long.MaxValue || first > DateTimeOffset.MaxValue.UtcTicks ? DateTimeOffset.MaxValue : new DateTimeOffset(first, TimeSpan.Zero);
    }

    /// <summary>
    /// One cycle: run the engine, apply due rows, publish due samples, save a
    /// snapshot when delivery passed a new hour. With maximumBatches set, stops
    /// after that many Historian batches so a long backfill yields regularly to
    /// cancellation and status.
    /// </summary>
    public async Task<PlantCycle> CycleAsync(int maximumBatches, CancellationToken stop)
    {
        var now = WholeSeconds(UtcNow());
        if (model.EndUtc is { } end && now > end) now = end;
        var registration = store.Registration(model.Simulation)
            ?? throw new RuntimeFailure("plant.not_admitted", "This simulation is not registered in flow_data_sim. Run plant build first.");
        // The last instant whose tags are in Historian (rows are always at least this far),
        // and the first instant still to publish. Before the first batch nothing is
        // delivered: the plant start minus one tick stands for "before every sample".
        bool publishing = historian is not null && grids.Count > 0;
        DateTimeOffset? tagsDelivered = publishing ? registration.TagCursorUtc ?? model.StartUtc.AddTicks(-1) : null;
        DateTimeOffset? firstUnsent = publishing
            ? registration.TagCursorUtc is { } sent ? FirstInstantAtOrAfter(sent.AddTicks(1)) : FirstInstantAtOrAfter(model.StartUtc)
            : null;
        if (!snapshotLoaded)
        {
            // A snapshot may lie at most at the first unsent instant: the resumed run answers tags from its own instant on.
            var (stored, ignored) = store.LoadSnapshot(registration, firstUnsent);
            snapshot = stored;
            snapshotLoaded = true;
            if (ignored is not null) Notice?.Invoke("plant.snapshot_ignored", $"The stored snapshot was not used because {ignored}. Replaying from the plant start instead; the history is the same.");
            else if (stored is not null) Notice?.Invoke("plant.snapshot_resumed", $"Resuming from the snapshot at {stored.AtUtc:yyyy-MM-ddTHH:mm:ssZ}.");
        }

        var from = snapshot?.AtUtc ?? model.StartUtc;
        // Deliver at most one slice of plant time per cycle, so catching up after
        // a long gap never builds one huge run.
        var through = Min(now, from.AddHours(BackfillSliceHours));
        var horizon = through.AddHours(model.LookaheadHours);
        if (model.EndUtc is { } stopAt && horizon > stopAt) horizon = stopAt;
        if (horizon <= from) horizon = from.AddSeconds(1);
        // Snapshot at the last whole hour already delivered in both stores.
        var candidate = FloorHour(Min(through, tagsDelivered ?? through));
        DateTimeOffset? capture = candidate > from && candidate < horizon ? candidate : null;

        RuntimeRun run;
        try { run = model.Run(horizon, snapshot, capture); }
        catch (RuntimeSnapshotRefusedException error)
        {
            Notice?.Invoke("plant.snapshot_ignored", $"The stored snapshot was not used because {error.Message} Replaying from the plant start instead; the history is the same.");
            snapshot = null;
            return await CycleAsync(maximumBatches, stop);
        }
        int rows = store.ApplyChanges(model, run.Changes, through);

        int published = 0, batches = 0;
        var next = through.AddTicks(1);
        if (publishing)
        {
            next = firstUnsent!.Value;
            int tagCount = model.Tags.Count;
            while (next <= through && batches < maximumBatches && !stop.IsCancellationRequested)
            {
                // Whole sample instants per batch, so every tag due at an instant advances together.
                var data = new Dictionary<string, List<TvqPoint>>(StringComparer.Ordinal);
                int points = 0;
                var last = next;
                for (var t = next; t <= through; t = FirstInstantAtOrAfter(t.AddTicks(1)))
                {
                    foreach (var grid in grids)
                    {
                        if (!grid.Contains(t.UtcTicks)) continue;
                        foreach (var tag in grid.Tags)
                        {
                            if (run.Signals.ValueAt(tag, t) is not { } value) continue;
                            if (!data.TryGetValue(tag.Name, out var list)) data[tag.Name] = list = [];
                            list.Add(new TvqPoint(t.UtcDateTime, JsonSerializer.SerializeToElement(value), 192));
                            points++;
                        }
                    }
                    last = t;
                    if (points >= MaximumPointsPerBatch - tagCount) break;
                }
                // Once the intent is recorded the batch is always finished: cancellation
                // only stops the next batch, so a graceful stop never leaves one open.
                store.BeginSending(model.Simulation, last);
                await historian!.Authenticate(CancellationToken.None);
                await historian.Publish(dataset, JsonSerializer.Serialize(data), CancellationToken.None);
                store.CompleteSending(model.Simulation, last);
                published += points;
                batches++;
                next = FirstInstantAtOrAfter(last.AddTicks(1));
            }
        }

        // Rows are applied through `through` and tags were delivered past the
        // capture instant before this cycle began, so the snapshot only
        // describes history that is already durable in both stores.
        if (run.Snapshot is { } captured)
        {
            store.SaveSnapshot(registration, captured);
            snapshot = captured;
        }
        return new(through, rows, published, batches, through >= now && next > through);
    }

    /// <summary>Runs cycles until cancelled. Returns after the cancellation's in-flight batch completes.</summary>
    public async Task RunAsync(Action<PlantCycle> report, CancellationToken stop)
    {
        if (store.ResendInterruptedBatch(model.Simulation))
            report(new(UtcNow(), 0, 0, -1, false)); // -1 batches: an interrupted batch will be sent again
        while (!stop.IsCancellationRequested)
        {
            var cycle = await CycleAsync(50, stop);
            report(cycle);
            if (model.EndUtc is { } end && cycle.ThroughUtc >= end && cycle.CaughtUp) return;
            if (cycle.CaughtUp)
            {
                try { await Task.Delay(model.LiveInterval, stop); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset FloorHour(DateTimeOffset utc) =>
        new(utc.UtcTicks - utc.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);

    private static DateTimeOffset WholeSeconds(DateTimeOffset utc) =>
        new(utc.UtcTicks - utc.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
}
