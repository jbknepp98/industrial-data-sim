using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Stories (Phase 5): every planted event shows at its time; the red herring and the
/// hidden cause of each proving design are visible in their named tags or tables; story
/// kinds fail, degrade, hold, shift and the story status behave as documented; story
/// targets and parameters are checked by the loader.
/// </summary>
[Collection("Design fixtures")]
public class DesignStoryTests(DesignFixtures fixtures)
{
    public static IEnumerable<object[]> Names => DesignFixtures.Names.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryStoryEventInTheHistoryHasAMomentAtItsPlantedTime(string name)
    {
        var fixture = fixtures[name];
        var planted = fixture.Design.Stories.SelectMany(s => s.Events.Select(e => (Story: s.Id, Event: e)))
            .Where(p => fixture.Design.AnchorUtc + p.Event.At < fixture.Run.EndUtc).ToList();
        Assert.Equal(planted.Count, fixture.Run.StoryMoments.Count);
        foreach (var (story, storyEvent) in planted)
        {
            var moment = Assert.Single(fixture.Run.StoryMoments, m => m.Story == story && m.Event == storyEvent.Id);
            Assert.Equal(fixture.Design.AnchorUtc + storyEvent.At, moment.PlannedUtc);
            Assert.NotNull(moment.HappenedUtc);
            // A failure may wait for its asset to come back into service; the fixtures plant them clear of that.
            Assert.InRange(moment.HappenedUtc!.Value, moment.PlannedUtc, moment.PlannedUtc.AddMinutes(1));
            Assert.NotEmpty(moment.Tags);
            Assert.False(string.IsNullOrWhiteSpace(moment.Description));
            foreach (var row in moment.Rows) Assert.True(DesignFixtures.Rows(fixture.Run, row.Table).ContainsKey(row.Key), $"{row.Table} {row.Key} is not a row.");
            if (storyEvent.Kind == StoryEventKind.Fail)
            {
                var failure = Assert.Single(fixture.Run.Failures, f => f.Story == story + "." + storyEvent.Id);
                Assert.Equal(moment.HappenedUtc, failure.FailedUtc);
                Assert.Contains(moment.Rows, r => r.Table == "downtime_events" && r.Key == failure.DowntimeId);
                Assert.False(failure.Planted);
            }
        }
    }

    [Fact]
    public void SteelHiddenCauseDriftsTheLubePressureAndTheRedHerringSwingsTheMoldLevel()
    {
        var run = fixtures["steel-melt-cast-roll"].Run;
        var anchor = run.Design.AnchorUtc;
        double Mean(string tag, DateTimeOffset from, TimeSpan span) => run.Signals.Window(tag, span, from + span, integral: false)!.Value;
        // Hidden cause: 4.2 bar before the pump seal change, 1.4 bar lower twelve days later.
        Assert.InRange(Mean("Roll.FM1.ChockLubePressureBar", anchor.AddDays(-23), TimeSpan.FromDays(1)), 4.1, 4.3);
        Assert.InRange(Mean("Roll.FM1.ChockLubePressureBar", anchor.AddDays(-5), TimeSpan.FromDays(1)), 2.7, 2.9);
        // Red herring: the mold level swings by about 6 mm only in its ten-hour window (while casting).
        double Spread(DateTimeOffset from, TimeSpan span)
        {
            var tag = run.Signals.Tag("Cast.CC1.MoldLevelMm")!;
            var values = new List<double>();
            for (var t = from; t < from + span; t = t.AddMinutes(1))
                if (run.Signals.ValueAt(tag, t) is double v && v > 50) values.Add(v);
            return values.Count == 0 ? 0 : values.Max() - values.Min();
        }
        double before = Spread(anchor.AddDays(-13), TimeSpan.FromHours(10));
        double during = Spread(anchor.AddDays(-12).AddHours(1), TimeSpan.FromHours(8));
        Assert.True(during > before + 6, $"Mold level spread {during:F1} mm during the red herring, {before:F1} mm the day before.");
        // The degradation ramps F3 vibration up before the third failure.
        var third = run.Failures.Single(f => f.Story == "f3_bearing.third_failure");
        double early = Mean("Roll.FM1.F3BearingVibMmS", anchor.AddDays(-3).AddHours(-12), TimeSpan.FromHours(6));
        double late = Mean("Roll.FM1.F3BearingVibMmS", third.FailedUtc.AddHours(-6), TimeSpan.FromHours(5));
        Assert.True(late > early + 2, $"F3 vibration {late:F2} mm/s before the failure, {early:F2} mm/s before the degradation.");
    }

    [Fact]
    public void DataHallHiddenCauseFreezesTheCrah3ValveAndTheRedHerringMovesPduLoad()
    {
        var run = fixtures["datacenter-hall"].Run;
        var anchor = run.Design.AnchorUtc;
        var valve = run.Signals.Tag("Hall3.CRAH3.ChwValvePct")!;
        var other = run.Signals.Tag("Hall3.CRAH1.ChwValvePct")!;
        List<double> Values(DesignTag tag, DateTimeOffset from, TimeSpan span)
        {
            var values = new List<double>();
            for (var t = from; t < from + span; t = t.AddMinutes(5)) if (run.Signals.ValueAt(tag, t) is double v) values.Add(v);
            return values;
        }
        // Hidden cause: before it the valve modulates like the others; after it, flat at 35% while CRAH-1 keeps modulating.
        Assert.True(Values(valve, anchor.AddDays(-12), TimeSpan.FromDays(1)).Distinct().Count() > 100);
        Assert.All(Values(valve, anchor.AddDays(-8), TimeSpan.FromDays(2)), v => Assert.True(v is 35 or 0));
        Assert.True(Values(other, anchor.AddDays(-8), TimeSpan.FromDays(2)).Distinct().Count() > 100);
        Assert.True(DesignFixtures.Value(run, "Hall3.CRAH3.SupplyAirC", anchor.AddDays(-7)) > DesignFixtures.Value(run, "Hall3.CRAH1.SupplyAirC", anchor.AddDays(-7)) + 1.5);
        // Red herring: PDU A3 sheds about 120 kW to B3 for the two-hour change window, with its change ticket.
        var change = anchor.AddDays(-1).AddHours(-22);
        Assert.True(DesignFixtures.Value(run, "Hall3.PDUA3.LoadKW", change.AddHours(1)) < DesignFixtures.Value(run, "Hall3.PDUA3.LoadKW", change.AddHours(-1)) - 90);
        Assert.True(DesignFixtures.Value(run, "Hall3.PDUB3.LoadKW", change.AddHours(1)) > DesignFixtures.Value(run, "Hall3.PDUB3.LoadKW", change.AddHours(-1)) + 90);
        Assert.Contains(DesignFixtures.Rows(run, "change_requests").Values, r => r["asset_id"] is "PDUA3" && r["planned_start_utc"] is DateTimeOffset s && s == change);
        // The real failure: CRAH-3's fan, with a rising vibration ramp before it.
        var failure = run.Failures.Single(f => f.Story == "crah3_fan.fan_fails");
        Assert.True(DesignFixtures.Value(run, "Hall3.CRAH3.FanVibMmS", failure.FailedUtc.AddMinutes(-10)) > DesignFixtures.Value(run, "Hall3.CRAH3.FanVibMmS", anchor.AddDays(-6)) + 3);
    }

    [Fact]
    public void BiologicsHiddenCauseIsOnlyInTheMaterialLotsAndTheRedHerringIsAProbeDrift()
    {
        var run = fixtures["biologics-suite"].Run;
        var anchor = run.Design.AnchorUtc;
        var batches = DesignFixtures.Rows(run, "batch_records").Values.ToList();
        var lots = DesignFixtures.Rows(run, "material_lots");
        // Hidden cause: the second batch's medium lot is the alternate supplier's; the first batch's is not.
        Assert.Equal("Northfield Media (alternate supplier)", lots[(string)batches[1]["media_lot"]!]["supplier"]);
        Assert.NotEqual("Northfield Media (alternate supplier)", lots[(string)batches[0]["media_lot"]!]["supplier"]);
        // Its titer at the same culture day is about a quarter lower.
        var cultures = run.OperationRecords.Where(r => r.Operation == "production").Select(r => r.Start).Append((DateTimeOffset)batches[1]["started_utc"]!).Distinct().ToList();
        double first = DesignFixtures.Value(run, "Suite2.BR2000.TiterGL", cultures[0].AddDays(12));
        double second = DesignFixtures.Value(run, "Suite2.BR2000.TiterGL", cultures[1].AddDays(12));
        Assert.InRange(second / first, 0.65, 0.85);
        // Cells grow the same: VCD at day 7 within 10%.
        Assert.InRange(DesignFixtures.Value(run, "Suite2.BR2000.VCD", cultures[1].AddDays(7)) / DesignFixtures.Value(run, "Suite2.BR2000.VCD", cultures[0].AddDays(7)), 0.9, 1.1);
        // Red herring: probe 1 drifts about 9 points below probe 2 mid-window, with a minor deviation.
        var drift = anchor.AddDays(-7).AddHours(30);
        Assert.True(DesignFixtures.Value(run, "Suite2.BR2000.DO2Pct", drift) - DesignFixtures.Value(run, "Suite2.BR2000.DOPct", drift) > 5);
        Assert.Contains(DesignFixtures.Rows(run, "deviations").Values, d => d["classification"] is "minor" && d["opened_utc"] is DateTimeOffset o && o == anchor.AddDays(-7));
    }

    [Fact]
    public void StoryStatusIsActiveFromTheFirstEventThroughTheLast()
    {
        // story("f3_bearing").active and .progress read through a tag formula.
        var json = DesignFixtures.Json("steel-melt-cast-roll");
        json["signals"]!.AsArray().Add(new JsonObject
        {
            ["tag"] = "Test.Story.Progress", ["name"] = "story progress", ["type"] = "number", ["sample"] = "1s",
            ["formula"] = "story('f3_bearing').active ? 1000 + story('f3_bearing').progress : story('f3_bearing').progress", ["range"] = new JsonArray(0, 2000)
        });
        var design = DesignFixtures.Load(json);
        var run = DesignEngine.Run(design, design.AnchorUtc);
        var tag = run.Signals.Tag("Test.Story.Progress")!;
        double At(DateTimeOffset utc) => (double)run.Signals.ValueAt(tag, utc)!;
        var first = design.AnchorUtc.AddDays(-21);
        var last = design.AnchorUtc.AddHours(-2);
        Assert.Equal(0, At(first.AddSeconds(-1)));
        Assert.Equal(1000, At(first));
        Assert.Equal(1000.5, At(first + (last - first) / 2), 6);
        Assert.Equal(1001, At(last));
        Assert.Equal(1, At(last.AddSeconds(1)));
    }

    [Fact]
    public void AHoldEventForcesTheNextResultToFailAndOpensAHold()
    {
        var json = DesignFixtures.Json("steel-melt-cast-roll");
        var events = json["stories"]![0]!["events"]!.AsArray();
        events.Add(new JsonObject { ["id"] = "chemistry_miss", ["at"] = "-10d", ["kind"] = "hold", ["target"] = "lf_treat", ["parameters"] = new JsonObject { ["parameter"] = "S", ["value"] = 0.041 } });
        var design = DesignFixtures.Load(json);
        var run = DesignEngine.Run(design, design.AnchorUtc.AddDays(-9));
        var forced = Assert.Single(run.QualityResults, r => r.Story == "f3_bearing.chemistry_miss");
        Assert.False(forced.Passed);
        Assert.Equal(0.041, forced.Values["S"]);
        Assert.True(forced.Utc >= design.AnchorUtc.AddDays(-10) && forced.Utc < design.AnchorUtc.AddDays(-10).AddHours(2));
        var hold = DesignFixtures.Rows(run, "quality_holds")[forced.HoldKey!];
        Assert.Equal(forced.Lot, hold["lot_id"]);
        Assert.Equal("lf_final_chemistry", hold["check_id"]);
        Assert.NotNull(hold["released_utc"]);
        Assert.Equal("regrade", hold["disposition"]);
        var moment = Assert.Single(run.StoryMoments, m => m.Event == "chemistry_miss");
        Assert.Equal(forced.Utc, moment.HappenedUtc);
        Assert.Contains(moment.Rows, r => r.Table == "quality_holds" && r.Key == forced.HoldKey);
        Assert.Contains(moment.Rows, r => r.Table == "heat_chemistry");
    }

    [Fact]
    public void AFailEventWaitsForItsAssetToComeBackIntoService()
    {
        // A story failure planted while FM1 is still under a caller-planted repair fails it right after the repair.
        var json = DesignFixtures.Json("steel-melt-cast-roll");
        json["stories"]![0]!["events"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "during_repair", ["at"] = "-20d", ["kind"] = "fail", ["target"] = "FM1", ["parameters"] = new JsonObject { ["repairMinutes"] = 45 }
        });
        var design = DesignFixtures.Load(json);
        var outage = design.AnchorUtc.AddDays(-20).AddHours(-1);
        var run = DesignEngine.Run(design, design.AnchorUtc.AddDays(-19), options: new DesignRunOptions { PlantedFailures = [new DesignPlantedFailure("fm1_work_roll_bearing", outage, 240)] });
        var planted = run.Failures.Single(f => f.Planted);
        var story = run.Failures.Single(f => f.Story == "f3_bearing.during_repair");
        Assert.True(story.FailedUtc >= planted.RepairedUtc, "The story failure happened while the asset was still failed.");
        Assert.True(story.FailedUtc <= planted.RepairedUtc!.Value.AddMinutes(10));
        var order = DesignFixtures.Rows(run, "work_orders")[story.WorkOrderId!];
        Assert.Equal(45, ((DateTimeOffset)order["completed_utc"]! - (DateTimeOffset)order["started_utc"]!).TotalMinutes, 6);
        var moment = Assert.Single(run.StoryMoments, m => m.Event == "during_repair");
        Assert.Equal(story.FailedUtc, moment.HappenedUtc);
        Assert.True(moment.HappenedUtc > moment.PlannedUtc);
    }

    [Fact]
    public void LoaderChecksStoryTargetsAndParameters()
    {
        var cases = new (Action<JsonObject> Change, string Code, string Path)[]
        {
            (d => Event(d, 1)["target"] = "Roll.FM1.SpeedMps", "design.story.invalid_target", "$.stories[0].events[1].target"),
            (d => Event(d, 0)["parameters"] = new JsonObject { ["drop"] = 1.4 }, "design.story.unknown_parameter", "$.stories[0].events[0].parameters"),
            (d => Event(d, 0)["parameters"] = new JsonObject { ["rampHours"] = 12 }, "design.story.invalid_parameter", "$.stories[0].events[0].parameters"),
            (d => Event(d, 2)["parameters"] = new JsonObject { ["hours"] = -1, ["amplitude"] = 6 }, "design.story.invalid_parameter", "$.stories[0].events[2].parameters"),
            (d => { Event(d, 6)["kind"] = "hold"; Event(d, 6)["target"] = "Roll.FM1.SpeedMps"; }, "design.story.invalid_target", "$.stories[0].events[6].target"),
        };
        foreach (var (change, code, path) in cases)
        {
            var json = DesignFixtures.Json("steel-melt-cast-roll");
            change(json);
            var result = DesignLoader.Load(json.ToJsonString(), DesignFixtures.Anchor);
            Assert.False(result.IsValid);
            Assert.Contains(result.Errors, e => e.Code == code && e.Path == path);
            Assert.All(result.Errors, e => Assert.DoesNotContain("drop", e.Message));
        }
    }

    private static JsonObject Event(JsonObject design, int index) => design["stories"]![0]!["events"]![index]!.AsObject();
}
