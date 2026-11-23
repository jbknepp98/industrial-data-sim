using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 3.0 engine core (Phase 3): asset state machines, failures with one random stream
/// per mode, detection, work orders, technician assignment, preventive work, core rows
/// and snapshots, proven on the steel fixture over its 30-day backfill.
/// </summary>
public class DesignEngineCoreTests
{
    private static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-23T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly string SteelPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "designs", "steel-melt-cast-roll.json");

    private static JsonObject Steel() => JsonNode.Parse(File.ReadAllText(SteelPath))!.AsObject();

    private static PlantDesign Load(JsonObject? json = null)
    {
        var result = DesignLoader.Load((json ?? Steel()).ToJsonString(), Anchor);
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        return result.Design!;
    }

    private static DesignRun RunSteel(JsonObject? json = null) { var design = Load(json); return DesignEngine.Run(design, design.AnchorUtc); }

    private static IEnumerable<PlantRecordChange> Inserts(DesignRun run, string table) => run.Changes.Where(c => c.Table == table && c.Operation == "insert");

    /// <summary>A row's final column values: the insert plus every later update.</summary>
    private static Dictionary<string, Dictionary<string, object?>> Rows(DesignRun run, string table)
    {
        var rows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var change in run.Changes.Where(c => c.Table == table))
        {
            if (change.Operation == "insert") rows[change.Key] = new(change.Columns);
            else foreach (var (column, value) in change.Columns) rows[change.Key][column] = value;
        }
        return rows;
    }

    private static string Fingerprint(DesignRun run) => JsonSerializer.Serialize(new { run.Changes, run.Segments, run.Failures, run.Warnings });

    [Fact]
    public void ThirtyDaySteelRunFailsNearEachModesMtbf()
    {
        // Over four seeds, the failures of every mode together come within 30% of the
        // count the running hours predict (running hours / mtbf per mode).
        double expected = 0, observed = 0;
        foreach (int seed in new[] { 42, 7, 1234, 99 })
        {
            var json = Steel();
            json["seed"] = seed;
            var run = RunSteel(json);
            foreach (var failure in run.Design.Failures)
            {
                double runningHours = run.Segments.Where(s => s.Asset == failure.Asset && s.Category == StateCategory.Running).Sum(s => (s.End - s.Start).TotalHours);
                expected += runningHours / failure.MtbfHours;
                observed += run.Failures.Count(f => f.Failure == failure.Id && f.Story is null); // story failures are planted, not drawn
            }
        }
        Assert.True(expected > 40, $"Too few expected failures ({expected:F1}) for a meaningful check.");
        Assert.InRange(observed, expected * 0.7, expected * 1.3);
    }

    [Fact]
    public void EveryFailureRaisesDowntimeAndAWorkOrderAndIsRepaired()
    {
        var run = RunSteel();
        Assert.True(run.Failures.Count >= 10, $"Only {run.Failures.Count} failures in 30 days.");
        var downtime = Rows(run, "downtime_events");
        var orders = Rows(run, "work_orders");
        foreach (var failure in run.Failures)
        {
            var row = downtime[failure.DowntimeId];
            Assert.Equal("unplanned", row["category"]);
            Assert.Equal(failure.Failure, row["failure_id"]);
            Assert.Equal(failure.FailedUtc, row["start_utc"]);
            // Every failure older than a day (detection plus waiting for a shift with the skill) is repaired.
            if (failure.FailedUtc > run.EndUtc.AddDays(-1)) continue;
            Assert.NotNull(failure.WorkOrderId);
            Assert.Equal(failure.FailedUtc.AddMinutes(run.Design.Failures.First(f => f.Id == failure.Failure).DetectionMinutes), failure.DetectedUtc);
            Assert.NotNull(failure.RepairedUtc);
            var order = orders[failure.WorkOrderId!];
            Assert.Equal("corrective", order["kind"]);
            Assert.Equal("completed", order["status"]);
            Assert.Equal(failure.DowntimeId, order["downtime_id"]);
            Assert.Equal(failure.RepairedUtc, order["completed_utc"]);
            Assert.Equal(failure.RepairedUtc, row["end_utc"]);
        }
        // Every unplanned downtime belongs to a failure, every work order older than a day completed.
        Assert.All(downtime.Values.Where(d => (string?)d["category"] == "unplanned"), d => Assert.Contains(run.Failures, f => f.DowntimeId == (string)d["downtime_id"]!));
        Assert.All(orders.Values.Where(o => (DateTimeOffset)o["created_utc"]! < run.EndUtc.AddDays(-1)), o => Assert.Equal("completed", o["status"]));
    }

    [Fact]
    public void AnAssetIsInExactlyOneStateAtEveryInstantAndRowsAgreeWithSegments()
    {
        var run = RunSteel();
        foreach (var asset in run.Design.Assets)
        {
            var list = run.Segments.Where(s => s.Asset == asset.Id).OrderBy(s => s.Start).ToList();
            Assert.Equal(run.StartUtc, list[0].Start);
            Assert.Equal(run.EndUtc, list[^1].End);
            for (int i = 1; i < list.Count; i++) Assert.Equal(list[i - 1].End, list[i].Start);
            Assert.All(list, s => Assert.True(s.End > s.Start));
        }
        // asset_states rows: one open row per asset at the end, closed rows match the segments' durations.
        var rows = Rows(run, "asset_states").Values.ToList();
        Assert.Equal(run.Design.Assets.Count, rows.Count(r => r["end_utc"] is null));
        foreach (var row in rows.Where(r => r["end_utc"] is not null))
        {
            var start = (DateTimeOffset)row["start_utc"]!;
            var endUtc = (DateTimeOffset)row["end_utc"]!;
            Assert.True(endUtc >= start);
            if (endUtc > start) Assert.Contains(run.Segments, s => s.Asset == (string)row["asset_id"]! && s.Start == start && s.End == endUtc && s.State == (string)row["state_id"]!);
        }
    }

    [Fact]
    public void TechniciansAreNeverDoubleBookedAndOnlyTakeWorkOnShiftWithTheSkill()
    {
        var run = RunSteel();
        var design = run.Design;
        var orders = Rows(run, "work_orders");
        // Each status row with a technician opens (assigned) or closes (completed, waiting) a booking.
        var bookings = new List<(string Person, DateTimeOffset From, DateTimeOffset To)>();
        foreach (var history in Inserts(run, "work_order_status").GroupBy(s => (string)s.Columns["work_order_id"]!))
        {
            DateTimeOffset? from = null;
            string? person = null;
            foreach (var status in history.OrderBy(s => s.Sequence))
            {
                string state = (string)status.Columns["status"]!;
                if (state == "assigned")
                {
                    person = (string)status.Columns["changed_by"]!;
                    from = status.Utc;
                    var who = design.People.People.First(p => p.Id == person);
                    var order = orders[history.Key];
                    string skill = order["kind"] as string == "corrective"
                        ? design.Failures.First(f => f.Id == (string)order["failure_id"]!).Skill
                        : design.Maintenance.Preventive.First(p => p.Name == (string)order["description"]!).Skill;
                    Assert.Contains(skill, who.Skills);
                    var shift = design.People.Shifts.First(s => s.Id == who.Shift);
                    Assert.True((status.Utc.UtcDateTime.Hour - shift.StartHour + 24) % 24 < shift.Hours, $"{person} was assigned off shift.");
                }
                else if (state is "completed" or "waiting" && from is not null)
                {
                    bookings.Add((person!, from.Value, status.Utc));
                    from = null;
                }
            }
            if (from is not null) bookings.Add((person!, from.Value, run.EndUtc));
        }
        Assert.NotEmpty(bookings);
        foreach (var person in bookings.GroupBy(b => b.Person))
        {
            var list = person.OrderBy(b => b.From).ToList();
            for (int i = 1; i < list.Count; i++)
                Assert.True(list[i].From >= list[i - 1].To, $"{person.Key} was booked twice at {list[i].From:O}.");
        }
    }

    [Fact]
    public void AddingAFailureModeDoesNotMoveAnotherModesFailures()
    {
        var before = RunSteel();
        var json = Steel();
        // A new mode repaired by a new person with a new skill, so no technician is shared.
        // It goes on the tundish, which moves no material: since Phase 4 a failure of an
        // asset in the material flow starves or blocks its neighbours and so moves their
        // running hours (their failure times), though never their draws.
        json["people"]!["skills"]!.AsArray().Add(new JsonObject { ["id"] = "lubrication", ["name"] = "Lubrication" });
        json["people"]!["people"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "ogreen", ["name"] = "Omar Green", ["role"] = "maintenance_tech", ["shift"] = "a_crew", ["skills"] = new JsonArray("lubrication")
        });
        json["failures"]!.AsArray().Insert(0, new JsonObject
        {
            ["id"] = "rm1_lube_pump", ["asset"] = "TUN1", ["name"] = "Tundish car hydraulic trip", ["mtbf"] = 60, ["mttr"] = "normal(40m, 5m)",
            ["skill"] = "lubrication", ["detection"] = 2, ["category"] = "unplanned"
        });
        var after = RunSteel(json);
        Assert.True(after.Failures.Count(f => f.Failure == "rm1_lube_pump") >= 5);
        // Modes of other assets fail exactly where they did.
        string Others(DesignRun run) => JsonSerializer.Serialize(run.Failures.Where(f => f.Asset != "TUN1")
            .Select(f => new { f.Failure, f.RunHoursToFailure, f.FailedUtc, f.DetectedUtc, f.RepairedUtc }));
        Assert.Equal(Others(before), Others(after));
        // The tundish's own mode keeps its draws (its running hours, and so its times, change).
        var clogBefore = before.Failures.Where(f => f.Failure == "tundish_nozzle_clog").Select(f => f.RunHoursToFailure).ToList();
        var clogAfter = after.Failures.Where(f => f.Failure == "tundish_nozzle_clog").Select(f => f.RunHoursToFailure).ToList();
        int common = Math.Min(clogBefore.Count, clogAfter.Count);
        Assert.True(common >= 2);
        Assert.Equal(clogBefore.Take(common), clogAfter.Take(common));
    }

    [Fact]
    public void SameSeedGivesByteIdenticalChangesAndAnotherSeedDiffers()
    {
        Assert.Equal(Fingerprint(RunSteel()), Fingerprint(RunSteel()));
        var other = Steel();
        other["seed"] = 43;
        Assert.NotEqual(Fingerprint(RunSteel()), Fingerprint(RunSteel(other)));
    }

    [Fact]
    public void SnapshotAtTenInstantsThenResumeEqualsTheStraightRun()
    {
        var design = Load();
        var straight = DesignEngine.Run(design, design.AnchorUtc);
        var random = new Random(20261123);
        for (int i = 0; i < 10; i++)
        {
            // Random instants, whole seconds and not, including mid-repair and mid-transition.
            var at = design.StartUtc + TimeSpan.FromSeconds(1 + random.NextDouble() * (design.AnchorUtc - design.StartUtc).TotalSeconds * 0.98);
            var captured = DesignEngine.Run(design, at.AddMinutes(1), snapshotAtUtc: at).Snapshot!;
            Assert.Equal(at, captured.AtUtc);
            var resumed = DesignEngine.Run(design, design.AnchorUtc, captured);
            Assert.Equal(at, resumed.StartUtc);
            Assert.Equal(
                JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > captured.ChangeSequence)),
                JsonSerializer.Serialize(resumed.Changes));
            Assert.Equal(
                JsonSerializer.Serialize(straight.Segments.Where(s => s.End > at)),
                JsonSerializer.Serialize(resumed.Segments));
            Assert.Equal(
                JsonSerializer.Serialize(straight.Failures.Where(f => f.RepairedUtc is null || f.RepairedUtc >= at)),
                JsonSerializer.Serialize(resumed.Failures));
            Assert.Equal(
                JsonSerializer.Serialize(straight.Warnings.Where(w => w.End > at)),
                JsonSerializer.Serialize(resumed.Warnings));
            Assert.Equal(
                JsonSerializer.Serialize(straight.Occurrences.Where(o => o.Utc >= at)),
                JsonSerializer.Serialize(resumed.Occurrences));
        }
    }

    [Fact]
    public void SnapshotsOfAnotherVersionOrAnotherDesignAreRefused()
    {
        var design = Load();
        var at = design.StartUtc.AddDays(3);
        var snapshot = DesignEngine.Run(design, at.AddHours(1), snapshotAtUtc: at).Snapshot!;
        var wrongVersion = Assert.Throws<DesignSnapshotException>(() => DesignEngine.Run(design, design.AnchorUtc, snapshot with { EngineVersion = 99 }));
        Assert.Contains("Replay the plant from its start", wrongVersion.Message);
        Assert.Throws<DesignSnapshotException>(() => DesignEngine.Run(design, design.AnchorUtc, snapshot with { State = "{not json" }));
        var changed = Steel();
        changed["seed"] = 5;
        var other = Load(changed);
        var mismatch = Assert.Throws<DesignSnapshotException>(() => DesignEngine.Run(other, other.AnchorUtc, snapshot));
        Assert.Contains("another design", mismatch.Message);
    }

    [Fact]
    public void SnapshotHoldsEveryRandomStreamCounterAndFormulaState()
    {
        var design = Load();
        var snapshot = DesignEngine.Run(design, design.StartUtc.AddDays(10), snapshotAtUtc: design.StartUtc.AddDays(9)).Snapshot!;
        var state = JsonNode.Parse(snapshot.State)!.AsObject();
        Assert.Equal(DesignEngine.EngineVersion, snapshot.EngineVersion);
        Assert.Equal(design.Failures.Count, state["Failures"]!.AsArray().Count);
        Assert.All(state["Failures"]!.AsArray(), f => Assert.NotEqual(0UL, f!["Random"]!.GetValue<ulong>()));
        foreach (string field in new[] { "EventOrder", "ChangeSequence", "Ids", "FormulaIds", "FormulaState", "LastGood", "ReportedFormulas", "Events", "Assets", "WorkOrders", "Technicians", "Preventive" })
            Assert.True(state.ContainsKey(field), $"The snapshot lacks {field}.");
        Assert.True(state["Ids"]!["WO"]!.GetValue<int>() > 0);
        Assert.NotEmpty(state["Events"]!.AsArray());
    }

    [Fact]
    public void FormulaStateAndIdCountersSurviveASnapshot()
    {
        // A transition whose condition keeps state (previous) and allocates ids (id) on
        // every check: resuming must continue both exactly. The condition is never true.
        var json = Steel();
        var rm1 = json["assets"]!.AsArray().First(a => a!["id"]!.GetValue<string>() == "RM1")!;
        rm1["transitions"]!.AsArray().Add(new JsonObject
        {
            ["from"] = "rolling", ["to"] = "starved",
            ["when"] = "previous(time.hourOfDay, 0) > 30 and format('{0}', 1) == 'never'"
        });
        var design = Load(json);
        var at = design.StartUtc.AddDays(4).AddSeconds(17);
        var snapshot = DesignEngine.Run(design, at.AddMinutes(5), snapshotAtUtc: at).Snapshot!;
        var state = JsonNode.Parse(snapshot.State)!.AsObject();
        Assert.Contains(state["FormulaState"]!.AsArray(), e => e!["Key"]!.GetValue<string>().StartsWith("asset:RM1.transitions[3].when#", StringComparison.Ordinal));
        var straight = DesignEngine.Run(design, design.StartUtc.AddDays(6));
        var resumed = DesignEngine.Run(design, design.StartUtc.AddDays(6), snapshot);
        Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Sequence > snapshot.ChangeSequence)), JsonSerializer.Serialize(resumed.Changes));
    }

    [Fact]
    public void PreventiveWorkFollowsItsCalendarAndTakesTheAssetOutOfService()
    {
        var run = RunSteel();
        var orders = Rows(run, "work_orders").Values.Where(o => (string?)o["kind"] == "preventive").ToList();
        var downtime = Rows(run, "downtime_events");
        foreach (var plan in run.Design.Maintenance.Preventive)
        {
            var planned = orders.Where(o => (string)o["description"]! == plan.Name).OrderBy(o => (DateTimeOffset)o["created_utc"]!).ToList();
            int expectedCount = (int)Math.Ceiling((run.EndUtc - run.StartUtc - TimeSpan.FromHours(24)) / plan.Every);
            Assert.InRange(planned.Count, expectedCount, expectedCount + 2);
            foreach (var order in planned)
            {
                var created = (DateTimeOffset)order["created_utc"]!;
                Assert.Equal(plan.StartHour, created.UtcDateTime.Hour);
                if (order["status"] as string != "completed") continue;
                var row = downtime[(string)order["downtime_id"]!];
                Assert.Equal("planned", row["category"]);
                Assert.Equal(order["started_utc"], row["start_utc"]);
                Assert.Equal(order["completed_utc"], row["end_utc"]);
                // The asset was in the plan's hold state for the whole work.
                var start = (DateTimeOffset)order["started_utc"]!;
                var hold = plan.State ?? run.Design.Assets.First(a => a.Id == plan.Asset).States.First(s => s.Category == StateCategory.Maintenance).Id;
                Assert.Contains(run.Segments, s => s.Asset == plan.Asset && s.Start == start && s.State == hold && s.End == (DateTimeOffset)order["completed_utc"]!);
            }
        }
    }

    [Fact]
    public void AfterDelaysAndWhenConditionsDriveTheStateMachines()
    {
        var run = RunSteel();
        // FM1 changes work rolls about every 4 running hours (after) for about 25 minutes.
        var rollChanges = run.Segments.Where(s => s.Asset == "FM1" && s.State == "roll_change").ToList();
        Assert.InRange(rollChanges.Count, 120, 190);
        Assert.InRange(rollChanges.Average(s => (s.End - s.Start).TotalMinutes), 20, 30);
        // The tundish is changed about every 14 hours and preheats for 90 minutes.
        var preheats = run.Segments.Where(s => s.Asset == "TUN1" && s.State == "preheat" && s.Reason == "transition").ToList();
        Assert.NotEmpty(preheats);
        Assert.All(preheats.Where(s => s.End < run.EndUtc), s => Assert.Equal(90, (s.End - s.Start).TotalMinutes));
        // EAF1 goes down through its own "when failure.active" transition, then to repair when work starts.
        var eafFailure = run.Failures.First(f => f.Asset == "EAF1");
        Assert.Contains(run.Segments, s => s.Asset == "EAF1" && s.State == "down" && s.Start == eafFailure.FailedUtc && s.Reason == eafFailure.Failure);
        Assert.Contains(run.Segments, s => s.Asset == "EAF1" && s.State == "repair" && s.End == eafFailure.RepairedUtc);
        // Occurrences for rules (Phase 5): every state change, detection and repair.
        // (Counted from rows: a state the engine enters and leaves in one instant has a row but no segment.)
        Assert.Equal(Inserts(run, "asset_states").Count() - run.Design.Assets.Count, run.Occurrences.Count(o => o.Kind == "asset.state"));
        Assert.Equal(run.Failures.Count(f => f.DetectedUtc is not null), run.Occurrences.Count(o => o.Kind == "failure.detected"));
        Assert.Equal(run.Failures.Count(f => f.RepairedUtc is not null), run.Occurrences.Count(o => o.Kind == "failure.repaired"));
    }

    [Fact]
    public void WarningRampsRiseBeforeFailuresWithSymptoms()
    {
        var json = Steel();
        json["seed"] = 7;
        var run = RunSteel(json);
        // Story failures (Phase 5) are planted at their story's times, not by the mode's clock.
        var withSymptoms = run.Failures.Where(f => f.Story is null && f.LeadHours > 0 && f.FailedUtc > run.StartUtc.AddHours(f.LeadHours)).ToList();
        Assert.NotEmpty(withSymptoms);
        foreach (var failure in withSymptoms)
        {
            // From the previous repair of the mode (or 3 lead times back) the fraction only
            // rises, reaching 1 at the failure. Running hours never exceed wall time, so half
            // a lead time before the failure it is at least 0.5.
            var previousRepair = run.Failures.Where(f => f.Failure == failure.Failure && f.RepairedUtc < failure.FailedUtc).Select(f => f.RepairedUtc!.Value).DefaultIfEmpty(run.StartUtc).Max();
            if (run.Failures.Any(f => f.Story is not null && f.Failure == failure.Failure && f.FailedUtc < failure.FailedUtc && f.FailedUtc > failure.FailedUtc.AddHours(-3 * failure.LeadHours))) continue;
            var from = previousRepair > failure.FailedUtc.AddHours(-3 * failure.LeadHours) ? previousRepair.AddMinutes(1) : failure.FailedUtc.AddHours(-3 * failure.LeadHours);
            double last = -1;
            for (var t = from; t < failure.FailedUtc; t = t.AddMinutes(10))
            {
                double value = run.WarningAt(failure.Failure, t);
                Assert.True(value >= last - 1e-9, $"{failure.Failure} warning fell at {t:O}.");
                last = value;
            }
            Assert.True(run.WarningAt(failure.Failure, from) < 1);
            Assert.True(run.WarningAt(failure.Failure, failure.FailedUtc.AddHours(-failure.LeadHours / 2)) >= 0.5);
            Assert.Equal(1, run.WarningAt(failure.Failure, failure.FailedUtc));
        }
        Assert.All(run.Warnings, w => { Assert.InRange(w.From, 0, 1); Assert.InRange(w.To, 0, 1); });
    }

    [Fact]
    public void ReferenceRowsAndKeysAreReadable()
    {
        var run = RunSteel();
        var design = run.Design;
        Assert.Equal(design.Assets.Select(a => a.Id), Inserts(run, "assets").Select(c => c.Key));
        Assert.Equal(design.Materials.Count, Inserts(run, "materials").Count());
        Assert.Equal(design.People.People.Count, Inserts(run, "people").Count());
        Assert.Equal(design.People.Skills.Count, Inserts(run, "skills").Count());
        Assert.Equal(design.People.People.Sum(p => p.Skills.Count), Inserts(run, "person_skills").Count());
        Assert.Equal("melt", Inserts(run, "assets").First().Columns["area_id"]);
        Assert.Equal("CC1", Inserts(run, "assets").First(c => c.Key == "TUN1").Columns["parent_asset_id"]);
        Assert.All(Inserts(run, "work_orders"), c => Assert.Matches(new Regex("^WO-[0-9]{6}$"), c.Key));
        Assert.All(Inserts(run, "downtime_events"), c => Assert.Matches(new Regex("^DT-[0-9]{6}$"), c.Key));
        Assert.All(Inserts(run, "work_order_status"), c => Assert.Matches(new Regex("^WO-[0-9]{6}-[0-9]{2}$"), c.Key));
        // Every column written belongs to its table (core, or a domain table written by a demand generator).
        foreach (var change in run.Changes)
        {
            var columns = DesignCoreTables.All.FirstOrDefault(t => t.Name == change.Table)?.Columns.Select(c => c.Name)
                ?? design.Tables.Domain.First(t => t.Name == change.Table).Columns.Select(c => c.Name);
            Assert.All(change.Columns.Keys, column => Assert.Contains(column, columns));
        }
        // Sequence numbers are 1, 2, 3 ... in order.
        Assert.Equal(Enumerable.Range(1, run.Changes.Count).Select(i => (long)i), run.Changes.Select(c => c.Sequence));
    }

    [Fact]
    public void AFormulaThatFailsAtRunTimeIsReportedOnceAndNeverThrows()
    {
        var json = Steel();
        var rm1 = json["assets"]!.AsArray().First(a => a!["id"]!.GetValue<string>() == "RM1")!;
        // lookup() without a default fails at run time when no row has the key.
        rm1["transitions"]!.AsArray().Add(new JsonObject { ["from"] = "rolling", ["to"] = "starved", ["when"] = "lookup('heats', 'no such heat', 'tap_temp_c') > 100" });
        var run = RunSteel(json);
        var issue = Assert.Single(run.Issues);
        Assert.Equal("design.formula.runtime", issue.Code);
        Assert.Equal("$.assets[5].transitions[3].when", issue.Path);
        Assert.Contains("else fallback", issue.Message);
        // The failing condition never moved RM1 (it still starves when its input empties, by the engine).
        Assert.DoesNotContain(run.Segments, s => s.Asset == "RM1" && s.State == "starved" && s.Reason == "transition");
    }

    [Fact]
    public void RunRejectsUnloadedDesignsAndTimesOutsideTheRun()
    {
        var design = Load();
        var argument = Assert.Throws<ArgumentException>(() => DesignEngine.Run(design with { Formulas = null }, design.AnchorUtc));
        Assert.Contains("DesignLoader.Load", argument.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => DesignEngine.Run(design, design.StartUtc));
        Assert.Throws<ArgumentOutOfRangeException>(() => DesignEngine.Run(design, design.AnchorUtc, snapshotAtUtc: design.AnchorUtc));
    }

    [Fact]
    public void LoaderChecksCheckEveryAndPreventivePlans()
    {
        var json = Steel();
        json["assets"]![0]!["checkEvery"] = "5s";
        var plans = json["maintenance"]!["preventive"]!.AsArray();
        plans[0]!["asset"] = "NOPE";
        plans[1]!["skill"] = "welding";
        plans[2]!["state"] = "rolling";
        plans[3]!["every"] = "1h";
        var result = DesignLoader.Load(json.ToJsonString(), Anchor);
        Assert.False(result.IsValid);
        var codes = result.Errors.Select(e => (e.Code, e.Path)).ToList();
        Assert.Contains(("design.asset.invalid_check_every", "$.assets[0].checkEvery"), codes);
        Assert.Contains(("design.maintenance.unknown_asset", "$.maintenance.preventive[0].asset"), codes);
        Assert.Contains(("design.maintenance.unknown_skill", "$.maintenance.preventive[1].skill"), codes);
        Assert.Contains(("design.maintenance.invalid_state", "$.maintenance.preventive[2].state"), codes);
        Assert.Contains(("design.maintenance.invalid_every", "$.maintenance.preventive[3].every"), codes);

        var ok = Steel();
        ok["assets"]![0]!["checkEvery"] = "30s";
        Assert.Equal(TimeSpan.FromSeconds(30), Load(ok).Assets[0].CheckEvery);
        Assert.Equal(DesignAsset.DefaultCheckEvery, Load(ok).Assets[1].CheckEvery);
    }

    /// <summary>
    /// End-to-end aid (not an assertion): with FLOWSIM_DESIGN_DUMP set to a directory,
    /// writes one week of the steel run's downtime and work orders as CSV for review by eye.
    /// </summary>
    [Fact]
    public void DumpSteelWeekToCsvWhenAsked()
    {
        string? directory = Environment.GetEnvironmentVariable("FLOWSIM_DESIGN_DUMP");
        if (string.IsNullOrEmpty(directory)) return;
        var run = RunSteel();
        var weekEnd = run.StartUtc.AddDays(7);
        static string Cell(object? value) => value switch
        {
            null => "",
            DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => "\"" + value.ToString()!.Replace("\"", "\"\"") + "\""
        };
        foreach (var table in new[] { "downtime_events", "work_orders" })
        {
            var columns = DesignCoreTables.All.First(t => t.Name == table).Columns.Select(c => c.Name).ToList();
            var text = new StringBuilder(string.Join(",", columns)).Append('\n');
            foreach (var row in Rows(run, table).Values.Where(r => (DateTimeOffset)r[table == "work_orders" ? "created_utc" : "start_utc"]! < weekEnd))
                text.Append(string.Join(",", columns.Select(c => Cell(row.GetValueOrDefault(c))))).Append('\n');
            File.WriteAllText(Path.Combine(directory, $"steel-week-{table}.csv"), text.ToString());
        }
    }
}
