using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Rules, signals and quality (Phase 5): rules write domain rows and report duplicate
/// and missing keys; tags are a pure function of the run (any order, any instant, and the
/// same after a snapshot), sampled on their grid and clamped to their range; rules read
/// tags exactly as the published samples; quality checks open and release holds; runs are
/// deterministic and resume exactly from snapshots, rows, tags, quality and stories included.
/// </summary>
[Collection("Design fixtures")]
public class DesignRecordsSignalsTests(DesignFixtures fixtures)
{
    public static IEnumerable<object[]> Names => DesignFixtures.Names.Select(n => new object[] { n });

    private static JsonObject Steel() => DesignFixtures.Json("steel-melt-cast-roll");

    [Fact]
    public void DuplicateKeysAndMissingRowsAreReportedOncePerRuleWithItsPath()
    {
        var json = Steel();
        var rules = json["rules"]!.AsArray();
        // A second insert of every heat, and an update of rows that never exist.
        rules.Add(new JsonObject { ["id"] = "heat_again", ["on"] = "operation.finished:eaf_heat", ["table"] = "heats", ["action"] = "insert", ["key"] = "event.lot", ["set"] = new JsonObject { ["furnace_id"] = "'EAF1'" } });
        rules.Add(new JsonObject { ["id"] = "no_such_slab", ["on"] = "lot.created:coil", ["table"] = "slabs", ["action"] = "update", ["key"] = "'S-none'", ["set"] = new JsonObject { ["status"] = "'on_hold'" } });
        var design = DesignFixtures.Load(json);
        var run = DesignEngine.Run(design, design.StartUtc.AddDays(2));
        var duplicate = Assert.Single(run.Issues, i => i.Code == "design.rule.duplicate_key");
        Assert.Equal($"$.rules[{rules.Count - 2}]", duplicate.Path);
        Assert.Contains("heats", duplicate.Message);
        var missing = Assert.Single(run.Issues, i => i.Code == "design.rule.missing_row");
        Assert.Equal($"$.rules[{rules.Count - 1}]", missing.Path);
        Assert.DoesNotContain("S-none", missing.Message);
        // The first insert of each heat stands; the duplicate wrote nothing.
        Assert.Equal(run.OperationRecords.Count(r => r.Operation == "eaf_heat"), run.Changes.Count(c => c.Table == "heats" && c.Operation == "insert"));
        Assert.DoesNotContain(run.RuleWrites, w => w.Rule is "heat_again" or "no_such_slab");
    }

    [Fact]
    public void UpdateRulesReadTheRowAndVisitingRulesUpdateEveryMatchingRow()
    {
        // Orders due within hours: late_orders (a timer rule whose key reads row.*) marks every open one late.
        var json = Steel();
        json["demand"]![0]!["due"] = "2h";
        var design = DesignFixtures.Load(json);
        var run = DesignEngine.Run(design, design.StartUtc.AddDays(3));
        var writes = run.RuleWrites.Where(w => w.Rule == "late_orders").ToList();
        Assert.NotEmpty(writes);
        Assert.All(writes, w => Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks((w.Utc - design.StartUtc).Ticks % TimeSpan.TicksPerHour)));
        var orders = DesignFixtures.Rows(run, "customer_orders");
        foreach (var write in writes)
        {
            // Only orders past due and not complete at that hour were visited.
            var change = run.Changes.Last(c => c.Table == "customer_orders" && c.Key == write.Key && c.Utc == write.Utc);
            Assert.Equal("late", change.Columns["status"]);
            Assert.True((DateTimeOffset)orders[write.Key]["due_utc"]! < write.Utc);
        }
        // order_progress adds each coil to row.rolled_t (checked in full by DesignFixtureTests).
        Assert.Contains(run.RuleWrites, w => w.Rule == "order_progress");
    }

    [Fact]
    public void TagValuesArePureFunctionsOfTheInstant()
    {
        var fixture = fixtures["steel-melt-cast-roll"];
        var run = fixture.Run;
        var random = new Random(5);
        var probes = new List<(DesignTag Tag, DateTimeOffset At)>();
        foreach (var tag in run.Signals.Tags)
            for (int i = 0; i < 12; i++)
                probes.Add((tag, DesignSignals.FirstSampleAtOrAfter(tag, run.StartUtc + TimeSpan.FromSeconds(random.NextDouble() * (run.EndUtc - run.StartUtc).TotalSeconds * 0.99))));
        // In order, in reverse, and from fresh sources: identical values (the stateful tap temperature included).
        var forward = probes.OrderBy(p => p.At).Select(p => (p.Tag.Name, p.At, Value: JsonSerializer.Serialize(new DesignSignals(run).ValueAt(p.Tag, p.At)))).ToHashSet();
        var shared = new DesignSignals(run);
        var backward = probes.OrderByDescending(p => p.At).Select(p => (p.Tag.Name, p.At, Value: JsonSerializer.Serialize(shared.ValueAt(p.Tag, p.At)))).ToHashSet();
        Assert.True(forward.SetEquals(backward));
        // Off the grid, before the start or after the end: no sample.
        var power = run.Signals.Tag("Melt.EAF1.PowerMW")!;
        Assert.Null(run.Signals.ValueAt(power, run.StartUtc.AddDays(3).AddSeconds(5)));
        Assert.Null(run.Signals.ValueAt(power, run.StartUtc.AddSeconds(-10)));
        Assert.Null(run.Signals.ValueAt(power, run.EndUtc));
        Assert.NotNull(run.Signals.ValueAt(power, run.StartUtc.AddDays(3).AddSeconds(10)));
        Assert.Equal(["number", "string"], run.Signals.Tags.Select(t => t.ValueType).Distinct().Order());
    }

    [Fact]
    public void RulesReadTagsExactlyAsTheyArePublished()
    {
        var run = fixtures["steel-melt-cast-roll"].Run;
        foreach (var heat in DesignFixtures.Rows(run, "heats").Values.Take(40))
        {
            var tapped = (DateTimeOffset)heat["tapped_utc"]!;
            var duration = TimeSpan.FromMinutes((double)heat["tap_to_tap_minutes"]!);
            // integral() over the heat, from the published samples strictly before the tap.
            Assert.Equal(run.Signals.Window("Melt.EAF1.PowerMW", duration, tapped, integral: true)!.Value, (double)heat["energy_mwh"]!, 9);
            // signal() is the last published sample before the instant.
            var tag = run.Signals.Tag("Melt.EAF1.TapTempC")!;
            var last = new DateTimeOffset((tapped.UtcTicks - 1) / tag.Sample.Ticks * tag.Sample.Ticks, TimeSpan.Zero);
            Assert.Equal((double)run.Signals.ValueAt(tag, last)!, (double)heat["tap_temp_c"]!);
            Assert.InRange((double)heat["tap_temp_c"]!, 1580, 1670);
        }
    }

    [Fact]
    public void ValuesOutsideTheRangeAreClampedAndCounted()
    {
        var json = Steel();
        var tag = json["signals"]!.AsArray().First(s => s!["tag"]!.GetValue<string>() == "Roll.FM1.FinishTempC")!;
        tag["range"] = new JsonArray(0, 860); // running at 870 degC
        var design = DesignFixtures.Load(json);
        var run = DesignEngine.Run(design, design.StartUtc.AddDays(1));
        var preview = DesignPreview.Build(run);
        var report = Assert.Single(preview.OutOfRange);
        Assert.Equal("Roll.FM1.FinishTempC", report.Tag);
        Assert.True(report.OutOfRange > report.Checked / 2);
        Assert.True(report.RawMaximum > 860);
        var published = run.Signals.Tag("Roll.FM1.FinishTempC")!;
        for (var t = DesignSignals.FirstSampleAtOrAfter(published, run.StartUtc); t < run.EndUtc; t = t.AddMinutes(7))
            Assert.InRange((double)run.Signals.ValueAt(published, t)!, 0, 860);
        Assert.Contains("1 left their range", preview.Summary());
    }

    [Fact]
    public void QualityChecksWriteResultsAndFailedOnesOpenAndReleaseHolds()
    {
        var run = fixtures["steel-melt-cast-roll"].Run;
        var chemistry = run.QualityResults.Where(r => r.Check == "lf_final_chemistry").ToList();
        Assert.Equal(run.OperationRecords.Count(r => r.Operation == "lf_treat"), chemistry.Count);
        Assert.Equal(chemistry.Count, run.Changes.Count(c => c.Table == "heat_chemistry"));
        var holds = DesignFixtures.Rows(run, "quality_holds");
        var failed = run.QualityResults.Where(r => !r.Passed).ToList();
        Assert.NotEmpty(failed);
        Assert.Equal(failed.Count, holds.Count);
        foreach (var result in failed)
        {
            var hold = holds[result.HoldKey!];
            Assert.Matches("^QH[0-9]{6}$", result.HoldKey);
            Assert.Equal(result.Lot, hold["lot_id"]);
            Assert.Equal(result.Utc, hold["held_utc"]);
            Assert.Contains("outside", (string)hold["reason"]!);
            if (hold["released_utc"] is DateTimeOffset released)
            {
                Assert.True(released > result.Utc);
                Assert.NotNull(hold["disposition"]);
            }
        }
        // Coils put on hold go on_hold in the lots table and are released afterwards.
        var coilHold = failed.FirstOrDefault(r => r.Check == "coil_gauge");
        if (coilHold is not null)
            Assert.Contains(run.Changes, c => c.Table == "lots" && c.Key == coilHold.Lot && c.Columns.GetValueOrDefault("status") is "on_hold");
    }

    [Fact]
    public void LoaderRejectsAHoldTableTheEngineCannotFill()
    {
        var json = Steel();
        var tables = json["tables"]!["domain"]!.AsArray();
        tables.Add(new JsonObject
        {
            ["name"] = "odd_holds", ["description"] = "A table with none of the hold columns", ["key"] = "odd_id",
            ["columns"] = new JsonArray(new JsonObject { ["name"] = "odd_id", ["type"] = "text", ["description"] = "id" }, new JsonObject { ["name"] = "note", ["type"] = "text", ["description"] = "note" })
        });
        json["quality"]![0]!["onFail"]!["holdTable"] = "odd_holds";
        var result = DesignLoader.Load(json.ToJsonString(), DesignFixtures.Anchor);
        var error = Assert.Single(result.Errors);
        Assert.Equal("design.quality.hold_table_columns", error.Code);
        Assert.Equal("$.quality[0].onFail.holdTable", error.Path);
        Assert.Contains("held_utc", error.Message);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void SameSeedGivesIdenticalRowsTagsQualityAndMoments(string name)
    {
        var design = DesignFixtures.Load(DesignFixtures.Json(name));
        var end = design.StartUtc.AddDays(6);
        string Fingerprint(DesignRun run)
        {
            var samples = run.Signals.Tags.SelectMany(t => Enumerable.Range(0, 50).Select(i => run.Signals.ValueAt(t, DesignSignals.FirstSampleAtOrAfter(t, run.StartUtc.AddMinutes(i * 157.3)))));
            return JsonSerializer.Serialize(new { run.Changes, run.QualityResults, run.StoryMoments, run.RuleWrites, Samples = samples });
        }
        Assert.Equal(Fingerprint(DesignEngine.Run(design, end)), Fingerprint(DesignEngine.Run(design, end)));
    }

    /// <summary>
    /// Snapshot at three instants (one with a story event pending, one inside a stateful
    /// tag's replay day) and resume: the changes, rule writes, quality results, story
    /// moments and every tag sample after the snapshot equal the straight run's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void SnapshotResumeIsExactForRowsTagsQualityAndStories(string name)
    {
        var straight = fixtures[name].Run;
        var design = straight.Design;
        foreach (var offset in new[] { TimeSpan.FromDays(3.37), TimeSpan.FromDays(16.012), TimeSpan.FromDays(28.6) })
        {
            var at = design.StartUtc + offset;
            var snapshot = DesignEngine.Run(design, at.AddMinutes(30), snapshotAtUtc: at).Snapshot!;
            var resumed = DesignEngine.Run(design, design.AnchorUtc, snapshot);
            Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > snapshot.ChangeSequence)), JsonSerializer.Serialize(resumed.Changes));
            Assert.Equal(JsonSerializer.Serialize(straight.RuleWrites.Where(w => w.Utc >= at)), JsonSerializer.Serialize(resumed.RuleWrites));
            Assert.Equal(JsonSerializer.Serialize(straight.QualityResults.Where(r => r.Utc >= at)), JsonSerializer.Serialize(resumed.QualityResults));
            Assert.Equal(JsonSerializer.Serialize(straight.StoryMoments.Where(m => m.PlannedUtc >= at)), JsonSerializer.Serialize(resumed.StoryMoments));
            foreach (var tag in straight.Signals.Tags)
            {
                var first = DesignSignals.FirstSampleAtOrAfter(tag, at);
                for (int i = 0; i < 40; i++)
                {
                    var t = first + tag.Sample * (i * i * 7);
                    if (t >= straight.EndUtc) break;
                    Assert.Equal(JsonSerializer.Serialize(straight.Signals.ValueAt(tag, t)), JsonSerializer.Serialize(resumed.Signals.ValueAt(tag, t)));
                }
            }
        }
    }

    [Fact]
    public void SnapshotKeepsTheTimelineRowsRulesQualityAndStoryState()
    {
        var design = DesignFixtures.Load(Steel());
        var snapshot = DesignEngine.Run(design, design.StartUtc.AddDays(10), snapshotAtUtc: design.StartUtc.AddDays(9)).Snapshot!;
        Assert.Equal(DesignEngine.EngineVersion, snapshot.EngineVersion);
        var state = JsonNode.Parse(snapshot.State)!.AsObject();
        foreach (string field in new[] { "Timeline", "RuleFired", "Quality", "PendingHolds", "OpenHolds" })
            Assert.True(state.ContainsKey(field), $"The snapshot lacks {field}.");
        var timeline = state["Timeline"]!.AsObject();
        Assert.True(timeline["Tables"]!.AsArray().Count > 10);
        // Every heat key so far is kept (an insert must still find a duplicate key); values only for the window's rows.
        var heats = timeline["Tables"]!.AsArray().First(t => t!["Table"]!.GetValue<string>() == "heats")!;
        Assert.True(heats["Keys"]!.AsArray().Count > 200);
        Assert.True(heats["Rows"]!.AsArray().Count < heats["Keys"]!.AsArray().Count);
        Assert.True(state["RuleFired"]!["heat_tapped"]!.GetValue<long>() > 200);
        Assert.Contains(state["Events"]!.AsArray(), e => e!["Event"]!["Kind"]!.GetValue<string>() == "StoryEvent");
        Assert.Contains(state["Events"]!.AsArray(), e => e!["Event"]!["Kind"]!.GetValue<string>() == "PatternTimer");
    }
}
