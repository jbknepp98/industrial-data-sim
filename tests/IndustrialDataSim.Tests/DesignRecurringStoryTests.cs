using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Web;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Recurring stories (design files, Phase 1). The loader checks <c>recur</c>, occurrence
/// times and parameter ranges; the schedule places occurrences deterministically inside
/// their windows and apart from stories that share an asset, and keeps every story fresh
/// for as long as the plant runs; the engine replays them identically from the start or
/// from any snapshot; their effects end between occurrences and their rows are keyed per
/// occurrence. The fixture is examples/designs/recurring-stories-demo.json, a copy of the
/// data hall whose three stories recur.
/// </summary>
[Collection("Recurring stories")]
public class DesignRecurringStoryTests(RecurringStoryFixture fixture, ITestOutputHelper output)
{
    private const string Name = "recurring-stories-demo";

    // ---------------- loader ----------------

    [Fact]
    public void TheFixtureLoadsWithThreeRecurringStoriesAndRanges()
    {
        var design = fixture.Design;
        Assert.All(design.Stories, s => Assert.NotNull(s.Recur));
        var crah = design.Stories.Single(s => s.Id == "crah3_fan").Recur!;
        Assert.Equal(new DesignDurationRange(TimeSpan.FromDays(10), TimeSpan.FromDays(15)), crah.Every);
        Assert.Equal(new TimeSpan(8, 0, 0), crah.WindowFrom);
        Assert.Equal(5, crah.Days.Count);
        Assert.Equal(TimeSpan.FromHours(12), crah.Spacing);
        var warm = design.Stories.Single(s => s.Id == "row_c_warm");
        Assert.Equal(new DesignDurationRange(TimeSpan.Zero, TimeSpan.FromDays(4)), warm.Recur!.First);
        Assert.Equal(new DesignNumberRange(1.2, 1.8), warm.Events[0].Parameters["offset"]);
        Assert.Equal(TimeSpan.FromHours(8), warm.Events[1].At);
        // Defaults: spacing 12h, first [0h, every's upper bound].
        var json = DesignFixtures.Json(Name);
        json["stories"]![2]!["recur"] = new JsonObject { ["every"] = "9d" };
        var plain = DesignFixtures.Load(json).Stories[2].Recur!;
        Assert.Equal(TimeSpan.FromHours(12), plain.Spacing);
        Assert.Equal(new DesignDurationRange(TimeSpan.Zero, TimeSpan.FromDays(9)), plain.First);
        Assert.Null(plain.WindowFrom);
        Assert.Empty(plain.Days);
    }

    [Fact]
    public void LoaderReportsEachRecurrenceProblemAtItsPath()
    {
        static JsonObject Story(JsonObject d, int index) => d["stories"]![index]!.AsObject();
        static JsonObject Recur(JsonObject d, int index) => Story(d, index)["recur"]!.AsObject();
        static JsonObject Event(JsonObject d, int story, int index) => Story(d, story)["events"]![index]!.AsObject();
        var cases = new (Action<JsonObject> Change, string Code, string Path)[]
        {
            (d => Recur(d, 0).Remove("every"), "design.story.recur_invalid", "$.stories[0].recur.every"),
            (d => Recur(d, 0)["every"] = new JsonArray("9d", "5d"), "design.story.recur_invalid", "$.stories[0].recur.every"),
            (d => Recur(d, 0)["every"] = "30m", "design.story.recur_invalid", "$.stories[0].recur.every"),
            (d => Recur(d, 0)["first"] = new JsonArray("-1d", "2d"), "design.story.recur_invalid", "$.stories[0].recur.first"),
            (d => Recur(d, 0)["hours"] = new JsonArray("08:00", "08:00"), "design.story.recur_invalid", "$.stories[0].recur.hours"),
            (d => Recur(d, 0)["hours"] = new JsonArray("8am", "18:00"), "design.story.recur_invalid", "$.stories[0].recur.hours"),
            (d => Recur(d, 0)["days"] = new JsonArray("mon", "funday"), "design.story.recur_invalid", "$.stories[0].recur.days"),
            (d => Recur(d, 0)["days"] = new JsonArray("mon", "mon"), "design.story.recur_invalid", "$.stories[0].recur.days"),
            (d => Recur(d, 0)["spacing"] = "40d", "design.story.recur_invalid", "$.stories[0].recur.spacing"),
            (d => Story(d, 0)["recur"] = "weekly", "design.story.recur_invalid", "$.stories[0].recur"),
            (d => Event(d, 0, 1)["at"] = "-2d", "design.story.recur_negative_time", "$.stories[0].events[1].at"),
            (d => Event(d, 0, 1)["at"] = "soon", "design.story.invalid_time", "$.stories[0].events[1].at"),
            // The crah3 story lasts 5 days (its last note), so every may not start below that.
            (d => Recur(d, 0)["every"] = new JsonArray("4d", "9d"), "design.story.recur_span_too_long", "$.stories[0].recur.every"),
            // A red herring of 7 days outlasts every's lower bound of 6 days.
            (d => Event(d, 1, 1)["parameters"]!["hours"] = new JsonArray(2, 160), "design.story.recur_span_too_long", "$.stories[1].recur.every"),
            (d => Event(d, 1, 0)["parameters"]!.AsObject().Remove("hours"), "design.story.recur_needs_end", "$.stories[1].events[0].parameters"),
            (d => Event(d, 1, 0)["parameters"]!["offset"] = new JsonArray(1.8, 1.2), "design.story.invalid_range", "$.stories[1].events[0].parameters"),
            (d => Event(d, 1, 0)["parameters"]!["offset"] = new JsonArray(1, 2, 3), "design.story.invalid_range", "$.stories[1].events[0].parameters"),
            (d => Event(d, 1, 0)["parameters"]!["rampHours"] = new JsonArray(-1, 2), "design.story.invalid_parameter", "$.stories[1].events[0].parameters"),
            (d => Event(d, 2, 0)["parameters"]!["parameter"] = new JsonArray(1, 2), "design.story.invalid_parameter", "$.stories[2].events[0].parameters"),
        };
        foreach (var (change, code, path) in cases)
        {
            var json = DesignFixtures.Json(Name);
            change(json);
            var result = DesignLoader.Load(json.ToJsonString(), DesignFixtures.Anchor);
            Assert.False(result.IsValid, $"{code} at {path} was not reported");
            var error = Assert.Single(result.Errors, e => e.Code == code && e.Path == path);
            Assert.DoesNotContain("funday", error.Message);
            Assert.DoesNotContain("8am", error.Message);
        }
    }

    [Fact]
    public void RangesAreOnlyForRecurringStoriesAndOneTimeStoriesAreUnchanged()
    {
        // A one-time story keeps its anchor-relative times and refuses a range.
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        var redHerring = steel["stories"]![0]!["events"]!.AsArray().Select(e => e!.AsObject()).First(e => (string?)e["kind"] == "red_herring");
        redHerring["parameters"]!["amplitude"] = new JsonArray(4, 8);
        var result = DesignLoader.Load(steel.ToJsonString(), DesignFixtures.Anchor);
        var error = Assert.Single(result.Errors, e => e.Code == "design.story.invalid_range");
        Assert.Contains("add recur", error.Message);
        var design = DesignFixtures.Load(DesignFixtures.Json("steel-melt-cast-roll"));
        Assert.All(design.Stories, s => Assert.Null(s.Recur));
        Assert.False(DesignStorySchedule.For(design).HasRecurring);
        // Six stories need a recurring one among them; with one, up to twelve load.
        var catalog = DesignFixtures.Json(Name);
        var stories = catalog["stories"]!.AsArray();
        for (int i = 0; i < 9; i++)
        {
            var copy = stories[2]!.DeepClone().AsObject();
            copy["id"] = $"gen_start_{i}";
            stories.Add(copy);
        }
        Assert.Equal(12, DesignFixtures.Load(catalog).Stories.Count);
        var oneTime = DesignFixtures.Json("steel-melt-cast-roll");
        for (int i = 0; i < 5; i++)
        {
            var copy = oneTime["stories"]![0]!.DeepClone().AsObject();
            copy["id"] = $"copy_{i}";
            oneTime["stories"]!.AsArray().Add(copy);
        }
        var tooMany = DesignLoader.Load(oneTime.ToJsonString(), DesignFixtures.Anchor);
        Assert.Contains(tooMany.Errors, e => e.Code == "design.invalid_count" && e.Path == "$.stories");
    }

    // ---------------- schedule ----------------

    [Fact]
    public void TheScheduleIsTheSameForTheSameDesignAndMovesWithTheSeed()
    {
        var a = DesignStorySchedule.For(DesignFixtures.Load(DesignFixtures.Json(Name)));
        var b = DesignStorySchedule.For(DesignFixtures.Load(DesignFixtures.Json(Name)));
        var start = fixture.Design.StartUtc;
        // Asking in a different order (later window first) gives the same occurrences.
        var late = b.Between(start.AddDays(90), start.AddDays(180));
        Assert.Equal(JsonSerializer.Serialize(a.Between(start, start.AddDays(180))), JsonSerializer.Serialize(b.Between(start, start.AddDays(90)).Concat(late)));
        var reseeded = DesignFixtures.Json(Name);
        reseeded["seed"] = 7;
        var other = DesignStorySchedule.For(DesignFixtures.Load(reseeded)).Between(start, start.AddDays(60));
        Assert.NotEqual(JsonSerializer.Serialize(a.Between(start, start.AddDays(60)).Select(o => o.StartUtc)), JsonSerializer.Serialize(other.Select(o => o.StartUtc)));
    }

    [Fact]
    public void OverOneHundredEightyDaysEveryStoryStaysFreshAndIntervalsKeepTheirRange()
    {
        var design = fixture.Design;
        var schedule = DesignStorySchedule.For(design);
        var end = design.StartUtc.AddDays(180);
        foreach (var story in design.Stories)
        {
            var recur = story.Recur!;
            var occurrences = schedule.Between(design.StartUtc, end).Where(o => o.Story == story.Id).ToList();
            Assert.True(occurrences.Count >= 180 / recur.Every.High.TotalDays - 1, $"{story.Id} has only {occurrences.Count} occurrences in 180 days");
            Assert.Equal(Enumerable.Range(1, occurrences.Count), occurrences.Select(o => o.Number));
            // The first starts within first (then moved at most by its window and spacing).
            Assert.InRange(occurrences[0].DrawnUtc - design.StartUtc, recur.First.Low, recur.First.High);
            for (int i = 1; i < occurrences.Count; i++)
            {
                var drawn = occurrences[i].DrawnUtc - occurrences[i - 1].StartUtc;
                Assert.InRange(drawn, recur.Every.Low, recur.Every.High);
                var actual = occurrences[i].StartUtc - occurrences[i - 1].StartUtc;
                Assert.True(actual >= recur.Every.Low, $"{story.Id} #{i + 1} came {actual} after the previous");
                if (!occurrences[i].Moved) Assert.True(actual <= recur.Every.High, $"{story.Id} #{i + 1} came {actual} after the previous without being moved");
            }
            // Freshness: at every hour after the first occurrence, the latest started within the story's limit.
            var limit = schedule.StaleLimit(story.Id);
            Assert.True(limit < recur.Every.High * 2, $"{story.Id}'s limit {limit} is implausibly long");
            var oldest = TimeSpan.Zero;
            for (var t = occurrences[0].StartUtc; t < end; t = t.AddHours(1))
            {
                var age = t - schedule.Latest(story.Id, t)!.StartUtc;
                Assert.True(age <= limit, $"{story.Id} had no occurrence for {age} at {t:u} (limit {limit})");
                if (age > oldest) oldest = age;
            }
            output.WriteLine($"{story.Id}: {occurrences.Count} occurrences in 180 days, {occurrences.Count(o => o.Moved)} moved, " +
                $"longest without one {oldest} (every max + span {recur.Every.High + schedule.Span(story.Id)}, limit {limit})");
        }
    }

    [Fact]
    public void OccurrencesStartInsideTheirWindowsAndStoriesSharingAnAssetKeepTheirSpacing()
    {
        var design = fixture.Design;
        var schedule = DesignStorySchedule.For(design);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(design.Site.TimeZone);
        var all = schedule.Between(design.StartUtc, design.StartUtc.AddDays(180));
        foreach (var occurrence in all)
        {
            var recur = design.Stories.Single(s => s.Id == occurrence.Story).Recur!;
            var local = TimeZoneInfo.ConvertTime(occurrence.StartUtc, zone);
            if (recur.Days.Count > 0) Assert.Contains(local.DayOfWeek, recur.Days);
            if (recur.WindowFrom is { } from && recur.WindowTo is { } to)
                Assert.True(local.TimeOfDay >= from && local.TimeOfDay < to, $"{occurrence.Story} #{occurrence.Number} starts at {local:HH:mm} local");
        }
        // crah3_fan and row_c_warm both act on CRAH-3: never within 12 hours of each other.
        var crah = all.Where(o => o.Story == "crah3_fan").ToList();
        var warm = all.Where(o => o.Story == "row_c_warm").ToList();
        Assert.NotEmpty(crah);
        Assert.NotEmpty(warm);
        foreach (var a in crah)
            foreach (var b in warm)
                Assert.True(a.EndUtc + TimeSpan.FromHours(12) <= b.StartUtc || b.EndUtc + TimeSpan.FromHours(12) <= a.StartUtc,
                    $"crah3_fan #{a.Number} ({a.StartUtc:u}-{a.EndUtc:u}) and row_c_warm #{b.Number} ({b.StartUtc:u}-{b.EndUtc:u}) are too close");
        Assert.Contains(all, o => o.Moved);
        // The generator story shares no asset with them, so it is only ever moved by its days.
        Assert.Equal(TimeSpan.FromDays(5), schedule.Span("crah3_fan"));
        Assert.Equal(TimeSpan.FromHours(30), schedule.Span("row_c_warm"));
    }

    [Fact]
    public void AWindowAcrossMidnightAndADaylightSavingChangeAreHonored()
    {
        // The data hall is in America/New_York; 2026-11-01 ends daylight saving time.
        var json = DesignFixtures.Json(Name);
        json["stories"]![2]!["recur"] = new JsonObject
        {
            ["every"] = new JsonArray("1d", "2d"), ["hours"] = new JsonArray("22:00", "02:00"), ["days"] = new JsonArray("sat", "sun")
        };
        var design = DesignFixtures.Load(json);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(design.Site.TimeZone);
        var occurrences = DesignStorySchedule.For(design).Between(design.StartUtc, design.StartUtc.AddDays(60)).Where(o => o.Story == "gen_start").ToList();
        Assert.True(occurrences.Count >= 8);
        foreach (var occurrence in occurrences)
        {
            var local = TimeZoneInfo.ConvertTime(occurrence.StartUtc, zone);
            Assert.Contains(local.DayOfWeek, new[] { DayOfWeek.Saturday, DayOfWeek.Sunday });
            Assert.True(local.TimeOfDay >= TimeSpan.FromHours(22) || local.TimeOfDay < TimeSpan.FromHours(2), $"#{occurrence.Number} at {local:ddd HH:mm}");
        }
    }

    // ---------------- engine ----------------

    [Fact]
    public void TwoRunsToSixtyDaysAreEqual()
    {
        var straight = fixture.Straight;
        var again = fixture.Second;
        Assert.Equal(JsonSerializer.Serialize(straight.Changes), JsonSerializer.Serialize(again.Changes));
        Assert.Equal(JsonSerializer.Serialize(straight.StoryMoments), JsonSerializer.Serialize(again.StoryMoments));
        Assert.Equal(JsonSerializer.Serialize(straight.Failures), JsonSerializer.Serialize(again.Failures));
        AssertSameSamples(straight, again, straight.StartUtc, straight.EndUtc);
        // Every recurring story fired several occurrences in the 60 days.
        foreach (var story in fixture.Design.Stories)
            Assert.True(straight.StoryMoments.Where(m => m.Story == story.Id).Select(m => m.Occurrence).Distinct().Count() >= 3, $"{story.Id} fired fewer than 3 occurrences");
    }

    [Fact]
    public void ResumingFromSnapshotsAtSevenAndThirtyThreeDaysEqualsTheStraightRun()
    {
        var design = fixture.Design;
        foreach (var snapshot in new[] { fixture.Second.Snapshot!, fixture.Straight.Snapshot! })
        {
            Assert.Equal(DesignEngine.EngineVersion, snapshot.EngineVersion);
            var resumed = DesignEngine.Run(design, fixture.Straight.EndUtc, snapshot);
            var straight = fixture.Straight;
            Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > snapshot.ChangeSequence)), JsonSerializer.Serialize(resumed.Changes));
            Assert.Equal(JsonSerializer.Serialize(straight.RuleWrites.Where(w => w.Utc >= snapshot.AtUtc)), JsonSerializer.Serialize(resumed.RuleWrites));
            // The moments of the story events that fired after the snapshot (events fire at their planned whole second).
            Assert.Equal(JsonSerializer.Serialize(straight.StoryMoments.Where(m => m.PlannedUtc >= snapshot.AtUtc)), JsonSerializer.Serialize(resumed.StoryMoments));
            Assert.NotEmpty(resumed.StoryMoments);
            AssertSameSamples(straight, resumed, snapshot.AtUtc, straight.EndUtc);
        }
    }

    [Fact]
    public void ASnapshotWrittenBeforeRecurringStoriesStillResumesADesignWithout()
    {
        // The previous engine wrote no Occurrence on queued events or armed holds: strip them.
        var design = DesignFixtures.Load(DesignFixtures.Json("datacenter-hall"));
        var at = design.StartUtc.AddDays(20.2);
        var end = at.AddDays(2);
        var straight = DesignEngine.Run(design, end);
        var snapshot = DesignEngine.Run(design, at.AddMinutes(30), snapshotAtUtc: at).Snapshot!;
        var state = JsonNode.Parse(snapshot.State)!.AsObject();
        int stripped = 0;
        foreach (var pending in state["Events"]!.AsArray())
            if (pending!["Event"]!.AsObject().Remove("Occurrence")) stripped++;
        foreach (var hold in state["PendingHolds"]!.AsArray()) hold!.AsObject().Remove("Occurrence");
        foreach (var failure in state["OpenFailures"]!.AsArray()) failure!.AsObject().Remove("StoryOccurrence");
        Assert.True(stripped > 0);
        Assert.Contains(state["Events"]!.AsArray(), e => (string?)e!["Event"]!["Kind"] == "StoryEvent");
        foreach (int version in new[] { 3, 4 })
        {
            var older = snapshot with { EngineVersion = version, State = state.ToJsonString() };
            var resumed = DesignEngine.Run(design, end, older);
            Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > snapshot.ChangeSequence)), JsonSerializer.Serialize(resumed.Changes));
            Assert.Equal(JsonSerializer.Serialize(straight.StoryMoments.Where(m => m.PlannedUtc >= at)), JsonSerializer.Serialize(resumed.StoryMoments));
            AssertSameSamples(straight, resumed, at, end);
        }
    }

    [Fact]
    public void ASnapshotOfAnotherRecurrenceIsRefused()
    {
        var json = DesignFixtures.Json(Name);
        json["stories"]![2]!["recur"]!["every"] = new JsonArray("12d", "19d");
        var changed = DesignFixtures.Load(json);
        var refused = Assert.Throws<DesignSnapshotException>(() => DesignEngine.Run(changed, fixture.Straight.EndUtc, fixture.Straight.Snapshot));
        Assert.Contains("Replay the plant from its start", refused.Message);
    }

    [Fact]
    public void EachOccurrenceMovesItsTagsAndTheyReturnBetweenOccurrences()
    {
        var run = fixture.Straight;
        var schedule = DesignStorySchedule.For(fixture.Design);
        double Median(string tag, DateTimeOffset from, DateTimeOffset to)
        {
            var values = new List<double>();
            for (var t = from; t < to; t = t.AddMinutes(10)) values.Add(DesignFixtures.Value(run, tag, t));
            values.Sort();
            return values[values.Count / 2];
        }
        var warm = schedule.Between(run.StartUtc.AddDays(1), run.EndUtc.AddDays(-2)).Where(o => o.Story == "row_c_warm").Take(3).ToList();
        Assert.Equal(3, warm.Count);
        foreach (var occurrence in warm)
        {
            // Hidden cause: CRAH-3 supply air up by the drawn offset for 30 hours, then back.
            double offset = (double)occurrence.Events[0].Parameters["offset"];
            Assert.InRange(offset, 1.2, 1.8);
            var start = occurrence.StartUtc;
            double before = Median("Hall3.CRAH3.SupplyAirC", start.AddHours(-10), start);
            double during = Median("Hall3.CRAH3.SupplyAirC", start.AddHours(8), start.AddHours(28));
            double after = Median("Hall3.CRAH3.SupplyAirC", start.AddHours(31), start.AddHours(40));
            Assert.InRange(during - before, offset - 0.3, offset + 0.3);
            Assert.InRange(after - before, -0.3, 0.3);
            // Red herring: PDU A3 sheds the drawn load to B3 for two hours, then both return.
            var change = occurrence.EventUtc(1);
            double shed = -(double)occurrence.Events[1].Parameters["offset"];
            double a0 = DesignFixtures.Value(run, "Hall3.PDUA3.LoadKW", change.AddMinutes(-20));
            Assert.True(DesignFixtures.Value(run, "Hall3.PDUA3.LoadKW", change.AddHours(1)) < a0 - shed + 30);
            Assert.InRange(DesignFixtures.Value(run, "Hall3.PDUA3.LoadKW", change.AddHours(2).AddMinutes(20)) - a0, -30, 30);
            // Its change ticket is keyed by the occurrence and is one of the moment's rows.
            string key = $"CHG-PDU-{occurrence.Number:000}";
            var ticket = DesignFixtures.Rows(run, "change_requests")[key];
            Assert.Equal(change, ticket["planned_start_utc"]);
            var moment = Assert.Single(run.StoryMoments, m => m.Story == "row_c_warm" && m.Event == "pdu_change" && m.Occurrence == occurrence.Number);
            Assert.Contains(moment.Rows, r => r.Table == "change_requests" && r.Key == key);
            Assert.Equal(change, moment.PlannedUtc);
        }

        var crah = schedule.Between(run.StartUtc.AddDays(1), run.EndUtc.AddDays(-6)).Where(o => o.Story == "crah3_fan").Take(3).ToList();
        Assert.Equal(3, crah.Count);
        foreach (var occurrence in crah)
        {
            // Degrade then fail: the vibration ramps up before the fan fails, the failure is keyed to the occurrence, the repair is the drawn length.
            var failure = Assert.Single(run.Failures, f => f.Story == "crah3_fan.fan_fails" && f.StoryOccurrence == occurrence.Number);
            Assert.InRange(failure.FailedUtc, occurrence.EventUtc(2), occurrence.EventUtc(2).AddHours(12));
            Assert.True(DesignFixtures.Value(run, "Hall3.CRAH3.FanVibMmS", occurrence.EventUtc(2).AddMinutes(-10)) >
                DesignFixtures.Value(run, "Hall3.CRAH3.FanVibMmS", occurrence.EventUtc(1).AddMinutes(-10)) + 3);
            // Between occurrences (a day after the actuator is replaced) the valve modulates and the vibration is back to normal.
            var quiet = occurrence.EndUtc.AddDays(1);
            Assert.True(DesignFixtures.Value(run, "Hall3.CRAH3.FanVibMmS", quiet) < 3);
            Assert.False(DesignFixtures.Value(run, "Hall3.CRAH3.ChwValvePct", quiet) is 35);
            Assert.True(DesignFixtures.Rows(run, "change_requests").ContainsKey($"CHG-CRAH3-{occurrence.Number:000}"));
        }

        // Hold: each occurrence forces the next generator start test to fail and opens a hold, recorded with its occurrence.
        var forced = run.QualityResults.Where(r => r.Story == "gen_start.slow_start").ToList();
        Assert.True(forced.Count >= 3);
        Assert.Equal(forced.Select(r => r.StoryOccurrence).Distinct().Count(), forced.Count);
        foreach (var result in forced)
        {
            Assert.False(result.Passed);
            Assert.InRange(result.Values["start_seconds"], 11.5, 14);
            Assert.True(DesignFixtures.Rows(run, "generator_holds").ContainsKey(result.HoldKey!));
        }
        Assert.DoesNotContain(run.Issues, i => i.Code.StartsWith("design.rule.", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePreviewOfThirtyDaysListsTheOccurrencesWithNoRangeOrRuleProblems()
    {
        var preview = fixture.Preview;
        output.WriteLine(preview.Summary());
        Assert.NotEmpty(preview.StoryOccurrences);
        Assert.Equal(preview.StoryOccurrences.OrderBy(o => o.StartUtc).Select(o => o.StartUtc), preview.StoryOccurrences.Select(o => o.StartUtc));
        Assert.All(fixture.Design.Stories, s => Assert.Contains(preview.StoryOccurrences, o => o.Story == s.Id));
        Assert.Empty(preview.OutOfRange);
        Assert.Empty(preview.Duplicates);
        Assert.Empty(preview.Issues);
        Assert.Contains("Story occurrences:", preview.Summary());
    }

    [Fact]
    public void TheDemoGuideTellsEachRecurringStoryFromItsLatestOccurrence()
    {
        var design = fixture.Design;
        var insight = DesignInsight.FromRun(fixture.Thirty, design.AnchorUtc, TimeSpan.Zero);
        string guide = DemoGuide.BuildDesign(design, """{"audience":{"industry":"data center","roles":["operations manager"],"pains":["repeat failures"]}}""",
            insight, null, design.AnchorUtc).Markdown;
        output.WriteLine(guide);
        var schedule = DesignStorySchedule.For(design);
        foreach (var story in design.Stories)
        {
            Assert.Contains(story.Title, guide);
            // The walk-through's first step is the latest occurrence that has begun by the anchor.
            var latest = fixture.Thirty.StoryMoments.Where(m => m.Story == story.Id).Max(m => m.Occurrence);
            var moment = fixture.Thirty.StoryMoments.Single(m => m.Story == story.Id && m.Occurrence == latest && m.Event == story.Events[0].Id);
            Assert.Equal(schedule.Occurrence(story.Id, latest).EventUtc(0), moment.PlannedUtc);
            var shown = moment.HappenedUtc ?? moment.PlannedUtc;
            Assert.Contains(shown.UtcDateTime.ToString("ddd MMM d 'at' HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture), guide);
        }
    }

    [Fact]
    public void AStoryThatGoesStaleIsReported()
    {
        // With a 20-day spacing the two CRAH-3 stories keep pushing each other far past their
        // every: the one that recurs more often crowds the other out.
        var json = DesignFixtures.Json(Name);
        json["stories"]![0]!["recur"]!["spacing"] = "20d";
        var design = DesignFixtures.Load(json);
        var schedule = DesignStorySchedule.For(design);
        var stale = schedule.StaleIssues(design.StartUtc, design.StartUtc.AddDays(150));
        Assert.NotEmpty(stale);
        output.WriteLine(string.Join(Environment.NewLine, stale.Select(i => $"{i.Path}: {i.Message}")));
        Assert.All(stale, i =>
        {
            Assert.Equal("design.story.recur_stale", i.Code);
            Assert.Contains("recur.spacing", i.Message);
        });
        // The fixture as written never goes stale, over half a year.
        Assert.Empty(DesignStorySchedule.For(fixture.Design).StaleIssues(fixture.Design.StartUtc, fixture.Design.StartUtc.AddDays(180)));
    }

    private static void AssertSameSamples(DesignRun expected, DesignRun actual, DateTimeOffset from, DateTimeOffset end)
    {
        foreach (var tag in expected.Signals.Tags)
        {
            var first = DesignSignals.FirstSampleAtOrAfter(tag, from);
            for (int i = 0; i < 40; i++)
            {
                var t = first + tag.Sample * (i * i * 37);
                if (t >= end) break;
                Assert.Equal(JsonSerializer.Serialize(expected.Signals.ValueAt(tag, t)), JsonSerializer.Serialize(actual.Signals.ValueAt(tag, t)));
            }
        }
        // And around every story event, where the story effects act.
        foreach (var moment in expected.StoryMoments.Where(m => m.PlannedUtc >= from && m.PlannedUtc < end.AddHours(-3)))
            foreach (var name in moment.Tags)
            {
                var tag = expected.Signals.Tag(name)!;
                var t = DesignSignals.FirstSampleAtOrAfter(tag, moment.PlannedUtc.AddHours(1));
                Assert.Equal(JsonSerializer.Serialize(expected.Signals.ValueAt(tag, t)), JsonSerializer.Serialize(actual.Signals.ValueAt(tag, t)));
            }
    }
}

/// <summary>The recurring-story fixture with its runs, made once per test run: two 60-day runs (snapshots at 33 and 7 days) and a 30-day preview.</summary>
public sealed class RecurringStoryFixture
{
    private readonly Lazy<DesignRun> straight, second;
    private readonly Lazy<DesignPreviewReport> preview;

    public RecurringStoryFixture()
    {
        Design = DesignFixtures.Load(DesignFixtures.Json("recurring-stories-demo"));
        var end = Design.StartUtc.AddDays(60);
        straight = new(() => DesignEngine.Run(Design, end, snapshotAtUtc: Design.StartUtc.AddDays(33).AddMinutes(17)));
        // A second, separately loaded design object: a fresh schedule as well as a fresh engine.
        second = new(() =>
        {
            var design = DesignFixtures.Load(DesignFixtures.Json("recurring-stories-demo"));
            return DesignEngine.Run(design, end, snapshotAtUtc: design.StartUtc.AddDays(7).AddMinutes(3));
        });
        thirty = new(() => DesignEngine.Run(Design, Design.AnchorUtc));
        preview = new(() => DesignPreview.Build(Thirty));
    }

    private readonly Lazy<DesignRun> thirty;

    /// <summary>The plant's 30-day history, from its start to the anchor.</summary>
    public DesignRun Thirty => thirty.Value;

    public PlantDesign Design { get; }
    public DesignRun Straight => straight.Value;
    public DesignRun Second => second.Value;
    public DesignPreviewReport Preview => preview.Value;
}

[CollectionDefinition("Recurring stories")]
public sealed class RecurringStoryCollection : ICollectionFixture<RecurringStoryFixture>;
