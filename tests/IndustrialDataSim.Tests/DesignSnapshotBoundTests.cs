using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Phase 11 bounds. The 3.0 snapshot (version 4) keeps old rule-written rows by key, or by
/// the columns formulas can read, so a 90-day steel snapshot stays well under 8 MB and grows
/// by keys only; resuming from it, and from a version 3 snapshot, is still exact. The
/// Summary's insight of a plant older than its window resumes from a checkpoint instead of
/// rerunning the whole history, and gives the same KPIs, buffer levels, states and moments.
/// </summary>
public class DesignSnapshotBoundTests
{
    private static PlantDesign Steel() => DesignFixtures.Load(DesignFixtures.Json("steel-melt-cast-roll"));

    private static JsonObject TableOf(JsonObject state, string table) =>
        state["Timeline"]!["Tables"]!.AsArray().Select(t => t!.AsObject()).First(t => t["Table"]!.GetValue<string>() == table);

    [Fact]
    public void ANinetyDaySteelSnapshotStaysUnderEightMegabytesAndKeepsOldSlabsByKeyOnly()
    {
        var design = Steel();
        var at = design.StartUtc.AddDays(90);
        var snapshot = DesignEngine.Run(design, at.AddMinutes(10), snapshotAtUtc: at).Snapshot!;
        Assert.Equal(4, snapshot.EngineVersion);
        // Measured 3.7 MB (version 3 kept every slab's values: 6.55 MB). The release limit is 8 MB.
        Assert.True(snapshot.State.Length < 8_000_000, $"The 90-day steel snapshot is {snapshot.State.Length:N0} characters.");
        var state = JsonNode.Parse(snapshot.State)!.AsObject();
        // Slabs: an update rule changes them by event.inputLot and no formula reads their columns,
        // so rows outside the window are kept by key only.
        var slabs = TableOf(state, "slabs");
        int keys = slabs["Keys"]!.AsArray().Count, rows = slabs["Rows"]!.AsArray().Count;
        Assert.True(keys > 10_000, $"slabs keeps {keys} keys");
        Assert.True(rows < keys / 10, $"slabs keeps {rows} rows with values of {keys}");
        // Customer orders: late_orders reads row.status and row.due_utc of every row, so old rows keep those columns (and no others).
        var orders = TableOf(state, "customer_orders");
        var columns = orders["Columns"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
        var old = orders["Rows"]!.AsArray().Select(r => r!["Versions"]!.AsArray()).First(v => v.Count == 1 && v[0]!["At"]!.GetValue<DateTimeOffset>() < at.AddHours(-80));
        var values = old[0]!["Values"]!.AsArray();
        Assert.NotNull(values[columns.IndexOf("status")]);
        Assert.NotNull(values[columns.IndexOf("due_utc")]);
        Assert.Null(values[columns.IndexOf("customer")]);
    }

    /// <summary>Resuming a 45-day steel plant from its version 4 snapshot gives the straight run's rows, rule writes and tags for two days.</summary>
    [Fact]
    public void ResumingFromATrimmedSnapshotIsExact()
    {
        var design = Steel();
        var at = design.StartUtc.AddDays(45.3);
        var end = at.AddDays(2);
        var straight = DesignEngine.Run(design, end);
        var snapshot = DesignEngine.Run(design, at.AddMinutes(30), snapshotAtUtc: at).Snapshot!;
        AssertResumesExactly(design, straight, snapshot, end);
    }

    /// <summary>
    /// A version 3 snapshot (every row of a rule-written table listed in Rows, rows kept by
    /// key with no versions, no Keys list) still resumes exactly; other versions are refused
    /// with the advice to replay.
    /// </summary>
    [Fact]
    public void AVersionThreeSnapshotStillResumesAndOtherVersionsAreRefused()
    {
        var design = Steel();
        var at = design.StartUtc.AddDays(12.4);
        var end = at.AddDays(1);
        var straight = DesignEngine.Run(design, end);
        var current = DesignEngine.Run(design, at.AddMinutes(30), snapshotAtUtc: at).Snapshot!;
        var older = current with { EngineVersion = 3, State = AsVersionThree(current.State) };
        AssertResumesExactly(design, straight, older, end);

        foreach (int version in new[] { 2, 5 })
        {
            var refused = Assert.Throws<DesignSnapshotException>(() => DesignEngine.Run(design, end, current with { EngineVersion = version }));
            Assert.Contains("Replay the plant from its start", refused.Message);
        }
        Assert.True(PlantRuntimeModels.CanResumeFrom(PlantEngines.Design, 3));
        Assert.True(PlantRuntimeModels.CanResumeFrom(PlantEngines.Design, DesignEngine.EngineVersion));
        Assert.False(PlantRuntimeModels.CanResumeFrom(PlantEngines.Design, 2));
        Assert.True(PlantRuntimeModels.CanResumeFrom(PlantEngines.Plant, PlantEngine.EngineVersion));
        Assert.False(PlantRuntimeModels.CanResumeFrom(PlantEngines.Plant, 3 + PlantEngine.EngineVersion));
    }

    /// <summary>Rewrites a version 4 state in the version 3 layout: every kept key as a row, key-only rows with no versions.</summary>
    private static string AsVersionThree(string state)
    {
        var root = JsonNode.Parse(state)!.AsObject();
        foreach (var table in root["Timeline"]!["Tables"]!.AsArray().Select(t => t!.AsObject()))
        {
            var withValues = table["Rows"]!.AsArray().ToDictionary(r => r!["Key"]!.GetValue<string>(), r => r!.DeepClone());
            var rows = new JsonArray();
            foreach (var key in table["Keys"]!.AsArray().Select(k => k!.GetValue<string>()))
                rows.Add(withValues.TryGetValue(key, out var row) ? row : new JsonObject { ["Key"] = key, ["Versions"] = new JsonArray() });
            table["Rows"] = rows;
            table.Remove("Keys");
        }
        return root.ToJsonString();
    }

    private static void AssertResumesExactly(PlantDesign design, DesignRun straight, DesignSnapshot snapshot, DateTimeOffset end)
    {
        var resumed = DesignEngine.Run(design, end, snapshot);
        Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > snapshot.ChangeSequence)), JsonSerializer.Serialize(resumed.Changes));
        Assert.Equal(JsonSerializer.Serialize(straight.RuleWrites.Where(w => w.Utc >= snapshot.AtUtc)), JsonSerializer.Serialize(resumed.RuleWrites));
        foreach (var tag in straight.Signals.Tags)
        {
            var first = DesignSignals.FirstSampleAtOrAfter(tag, snapshot.AtUtc);
            for (int i = 0; i < 30; i++)
            {
                var t = first + tag.Sample * (i * i * 11);
                if (t >= end) break;
                Assert.Equal(JsonSerializer.Serialize(straight.Signals.ValueAt(tag, t)), JsonSerializer.Serialize(resumed.Signals.ValueAt(tag, t)));
            }
        }
    }

    /// <summary>
    /// A 70-day data hall: the first insight replays from the start and leaves a checkpoint at
    /// the window's start; the next one resumes from it, and its KPIs, buffer levels, asset
    /// states and story moments equal a full replay's.
    /// </summary>
    [Fact]
    public void TheInsightOfAnOldPlantResumesFromACheckpointWithTheSameValues()
    {
        var design = DesignFixtures.Load(DesignFixtures.Json("datacenter-hall"));
        var now = design.StartUtc.AddDays(70);
        var cache = new DesignInsights(() => now);
        var first = cache.Get(design, "sha", now);
        Assert.Equal(design.StartUtc, first.FromUtc);

        now += DesignInsights.MaxAge;
        var second = cache.Get(design, "sha", now);
        Assert.Equal(first.ThroughUtc - DesignInsights.Window, second.FromUtc);
        var full = DesignInsight.Compute(design, now, now);
        Assert.Equal(design.StartUtc, full.FromUtc);
        Assert.Equal(JsonSerializer.Serialize(full.Kpis), JsonSerializer.Serialize(second.Kpis));
        Assert.Equal(JsonSerializer.Serialize(full.Buffers), JsonSerializer.Serialize(second.Buffers));
        Assert.Equal(JsonSerializer.Serialize(full.Assets.OrderBy(a => a.Asset)), JsonSerializer.Serialize(second.Assets.OrderBy(a => a.Asset)));
        static string Moments(DesignInsight insight) => JsonSerializer.Serialize(insight.Moments.OrderBy(m => m.Story).ThenBy(m => m.Event));
        Assert.Equal(Moments(full), Moments(second));
        Assert.NotEmpty(second.Moments);
    }
}
