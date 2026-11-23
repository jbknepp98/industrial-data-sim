using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 3.0 engine process (Phase 4): buffers with starvation and blocking, batch,
/// discrete and continuous operations, lots and genealogy, demand and the order
/// dispatcher, proven on the steel fixture (its cascade and mass balance) and small
/// purpose-built designs.
/// </summary>
public class DesignProcessTests(ITestOutputHelper output)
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

    private static DesignRun RunSteel(JsonObject? json = null, DesignRunOptions? options = null)
    {
        var design = Load(json);
        return DesignEngine.Run(design, design.AnchorUtc, options: options);
    }

    /// <summary>The planted outage of the cascade test: a 16-hour electrode-arm hydraulics repair starting on day 10.</summary>
    private static readonly TimeSpan OutageStart = TimeSpan.FromDays(10) + TimeSpan.FromHours(3);
    private const double OutageRepairMinutes = 16 * 60;

    private static DesignRun RunSteelWithOutage(PlantDesign design) =>
        DesignEngine.Run(design, design.AnchorUtc, options: new DesignRunOptions
        {
            PlantedFailures = [new DesignPlantedFailure("eaf_arm_hydraulics", design.StartUtc + OutageStart, OutageRepairMinutes)]
        });

    /// <summary>The first segment of an asset in a state category starting at or after an instant.</summary>
    private static DesignStateSegment FirstAfter(DesignRun run, string asset, StateCategory category, DateTimeOffset after) =>
        run.Segments.Where(s => s.Asset == asset && s.Category == category && s.Start >= after).OrderBy(s => s.Start).First();

    [Fact]
    public void PlantedEafOutageCascadesDownstreamInOrderAndRecoversInOrder()
    {
        var design = Load();
        var run = RunSteelWithOutage(design);
        var failedAt = design.StartUtc + OutageStart;
        var failure = Assert.Single(run.Failures, f => f.Planted);
        Assert.Equal(failedAt, failure.FailedUtc);
        Assert.NotNull(failure.RepairedUtc);
        var repaired = failure.RepairedUtc!.Value;
        Assert.InRange((repaired - failedAt).TotalHours, 16, 17); // the planted repair plus detection and response

        // Before the outage the line was in its normal state.
        Assert.Contains(run.Segments, s => s.Asset == "CC1" && s.Category == StateCategory.Running && s.Start < failedAt && s.End > failedAt);
        Assert.Contains(run.Segments, s => s.Asset == "FM1" && s.Category != StateCategory.Starved && s.Start <= failedAt && s.End > failedAt);

        // The cascade: the ladle queue drains and the caster starves within a few hours (the
        // heat at the ladle furnace and the queue cover about 1-3 hours); the slab yard
        // then runs down and the reheat furnace starves, then the roughing and finishing mills.
        var caster = FirstAfter(run, "CC1", StateCategory.Starved, failedAt);
        Assert.Equal("starved:ladle_queue", caster.Reason);
        Assert.InRange((caster.Start - failedAt).TotalHours, 0.5, 4);
        Assert.InRange(run.BufferLevelAt("ladle_queue", caster.Start.AddSeconds(-1)), 0, 1);
        var furnace = FirstAfter(run, "RHF1", StateCategory.Starved, caster.Start);
        Assert.Equal("starved:slab_yard", furnace.Reason);
        Assert.True(furnace.Start < repaired, "The slab yard runs dry during the outage.");
        Assert.InRange(run.BufferLevelAt("slab_yard", furnace.Start.AddSeconds(-1)), 0, 1);
        var rougher = FirstAfter(run, "RM1", StateCategory.Starved, furnace.Start);
        var finisher = FirstAfter(run, "FM1", StateCategory.Starved, furnace.Start);
        Assert.Equal("starved:transfer_table", finisher.Reason);
        Assert.True(caster.Start < furnace.Start && furnace.Start < rougher.Start && rougher.Start < finisher.Start);
        Assert.InRange((finisher.Start - furnace.Start).TotalMinutes, 1, 90);

        // Recovery in the same order: melting restarts at the repair, then the caster casts
        // again, the slab yard refills to its low mark and the mill rolls again.
        var casterBack = FirstAfter(run, "CC1", StateCategory.Running, caster.Start);
        var furnaceBack = FirstAfter(run, "RHF1", StateCategory.Running, furnace.Start);
        var finisherBack = FirstAfter(run, "FM1", StateCategory.Running, finisher.Start);
        Assert.True(repaired < casterBack.Start && casterBack.Start < furnaceBack.Start && furnaceBack.Start < finisherBack.Start);
        Assert.Equal("resumed:slab_yard", furnaceBack.Reason);
        Assert.InRange(run.BufferLevelAt("slab_yard", furnaceBack.Start), 299, 320);

        output.WriteLine(FormattableString.Invariant(
            $"EAF1 fails {failedAt:MM-dd HH:mm}, repaired +{(repaired - failedAt).TotalHours:F1} h; CC1 starved +{(caster.Start - failedAt).TotalHours:F2} h; RHF1 starved +{(furnace.Start - failedAt).TotalHours:F2} h; RM1 +{(rougher.Start - failedAt).TotalHours:F2} h; FM1 +{(finisher.Start - failedAt).TotalHours:F2} h"));
        output.WriteLine(FormattableString.Invariant(
            $"Recovery: CC1 casting +{(casterBack.Start - failedAt).TotalHours:F2} h, RHF1 heating +{(furnaceBack.Start - failedAt).TotalHours:F2} h, FM1 rolling +{(finisherBack.Start - failedAt).TotalHours:F2} h"));

        // Without the planted outage the caster does not starve in the same window.
        var normal = RunSteel();
        Assert.DoesNotContain(normal.Segments, s => s.Asset == "CC1" && s.Category == StateCategory.Starved && s.Start >= failedAt && s.Start < failedAt.AddHours(8));
        if (Environment.GetEnvironmentVariable("FLOWSIM_DESIGN_DUMP") is { Length: > 0 } directory) DumpCascade(run, failedAt, directory);
    }

    /// <summary>Writes one row per minute for 30 hours from the outage: buffer levels and the three areas' categories.</summary>
    private static void DumpCascade(DesignRun run, DateTimeOffset from, string directory)
    {
        Directory.CreateDirectory(directory);
        var csv = new StringBuilder("utc,ladle_queue_t,slab_yard_t,eaf1,cc1,rhf1,fm1\n");
        string Category(string asset, DateTimeOffset t) =>
            run.Segments.First(s => s.Asset == asset && s.Start <= t && t < s.End).Category.ToString().ToLowerInvariant();
        for (var t = from.AddHours(-1); t < from.AddHours(30); t = t.AddMinutes(1))
            csv.AppendLine(FormattableString.Invariant(
                $"{t:yyyy-MM-ddTHH:mm:ssZ},{run.BufferLevelAt("ladle_queue", t):F1},{run.BufferLevelAt("slab_yard", t):F1},{Category("EAF1", t)},{Category("CC1", t)},{Category("RHF1", t)},{Category("FM1", t)}"));
        File.WriteAllText(Path.Combine(directory, "steel-cascade.csv"), csv.ToString());
    }

    [Fact]
    public void MaterialBalancesPerBufferOperationAndArea()
    {
        var run = RunSteel();
        // Every buffer: initial + in - out = final, exactly (to rounding).
        foreach (var total in run.BufferTotals)
            Assert.True(Math.Abs(total.Initial + total.In - total.Out - total.Final) < 1e-6 * Math.Max(1, total.In), $"{total.Buffer} does not balance.");
        double Consumed(string operation, string material) => run.MaterialTotals.Single(t => t.Operation == operation && t.Material == material).Consumed;
        double Produced(string operation, string material) => run.MaterialTotals.Single(t => t.Operation == operation && t.Material == material).Produced;
        double Change(string buffer) { var t = run.BufferTotals.Single(b => b.Buffer == buffer); return t.Final - t.Initial; }

        // Declared yields hold exactly per operation: ladle furnace 99.5%, caster 97.5%, reheat 99%, roughing 99.7%, finishing 99%, coiler 100%.
        void Yield(string operation, string input, string outputMaterial, double declared, double inProcess = 0) =>
            Assert.InRange(Produced(operation, outputMaterial) / (Consumed(operation, input) - inProcess), declared * (1 - 1e-6), declared * (1 + 1e-6));
        Yield("cc_cast", "liquid_steel", "slab", 0.975);
        Yield("rhf_heat", "slab", "heated_slab", 0.99);
        Yield("rm_rough", "heated_slab", "transfer_bar", 0.997);
        Yield("fm_finish", "transfer_bar", "strip", 0.99);
        // Batches in progress at the end have taken their inputs but not yet put their outputs.
        var lf = run.OperationRecords.Where(r => r.Operation == "lf_treat").ToList();
        Assert.All(lf, r => Assert.Equal(r.Consumed["liquid_steel"] * 0.995, r.Produced["liquid_steel"], 9));
        var dc = run.OperationRecords.Where(r => r.Operation == "dc_coil").ToList();
        Assert.All(dc, r => Assert.Equal(r.Consumed["strip"], r.Produced["coil"], 9));

        // Per area, within 0.5%: what the area makes equals what it takes times its declared
        // yields, less what it holds in its own buffers and in-process batches.
        double meltIn = Produced("eaf_heat", "liquid_steel"), meltOut = Produced("lf_treat", "liquid_steel");
        Assert.InRange(meltOut / ((meltIn - Change("tap_ladles")) * 0.995), 0.995, 1.005);
        double castIn = Consumed("cc_cast", "liquid_steel"), castOut = Produced("cc_cast", "slab");
        Assert.InRange(castOut / (castIn * 0.975), 0.995, 1.005);
        double rollIn = Consumed("rhf_heat", "slab"), rollOut = Produced("dc_coil", "coil");
        double expectedRoll = ((rollIn * 0.99 - Change("furnace_discharge")) * 0.997 - Change("transfer_table")) * 0.99 - Change("runout_table");
        Assert.InRange(rollOut / expectedRoll, 0.995, 1.005);
        // The melt shop's metallic yield (tapped steel from scrap) is the fixture's 88-93%.
        Assert.InRange(Produced("eaf_heat", "liquid_steel") / Consumed("eaf_heat", "scrap"), 0.88, 0.93);
    }

    [Fact]
    public void BuffersNeverGoBelowZeroOrAboveCapacity()
    {
        foreach (int seed in new[] { 42, 7 })
        {
            var json = Steel();
            json["seed"] = seed;
            var design = Load(json);
            foreach (var run in new[] { DesignEngine.Run(design, design.AnchorUtc), RunSteelWithOutage(design) })
                foreach (var buffer in design.Buffers)
                {
                    var segments = run.BufferSegments.Where(s => s.Buffer == buffer.Id).ToList();
                    Assert.NotEmpty(segments);
                    Assert.All(segments, s =>
                    {
                        Assert.InRange(s.From, -1e-6, buffer.Capacity + 1e-6);
                        Assert.InRange(s.To, -1e-6, buffer.Capacity + 1e-6);
                    });
                    // The history is continuous: each segment starts where the previous ended.
                    for (int i = 1; i < segments.Count; i++) Assert.Equal(segments[i - 1].End, segments[i].Start);
                }
            // Only batches touch the tap ladles: the level moves in steps and is flat between them.
            Assert.All(DesignEngine.Run(design, design.AnchorUtc).BufferSegments.Where(s => s.Buffer == "tap_ladles"), s => Assert.Equal(s.From, s.To, 9));
        }
    }

    [Fact]
    public void HeatsPerDayCoilTonsAndTapToTapAreRealistic()
    {
        var run = RunSteel();
        double days = (run.EndUtc - run.StartUtc).TotalDays;
        var heats = run.OperationRecords.Where(r => r.Operation == "eaf_heat").ToList();
        double heatsPerDay = heats.Count / days;
        Assert.InRange(heatsPerDay, 22, 26);
        // Heats not interrupted by a failure or preventive work last about 55 minutes.
        var clean = heats.Where(h => h.Phases.Count == 5 && h.Phases[0].Start == h.Start && h.Phases[^1].End == h.End && (h.End - h.Start).TotalMinutes < 75).ToList();
        Assert.InRange(clean.Average(h => (h.End - h.Start).TotalMinutes), 53, 57);
        Assert.InRange(heats.Average(h => h.Produced["liquid_steel"]), 148, 152);
        // Phases are contiguous and in order.
        Assert.All(clean, h => { for (int i = 1; i < 5; i++) Assert.Equal(h.Phases[i - 1].End, h.Phases[i].Start); });
        // Coil tons per day follow from heat tons and the declared yields (99.5% x 97.5% x 97.7%).
        double coilTons = run.MaterialTotals.Single(t => t.Operation == "dc_coil" && t.Material == "coil").Produced;
        double expected = heats.Sum(h => h.Produced["liquid_steel"]) * 0.995 * 0.975 * 0.99 * 0.997 * 0.99;
        Assert.InRange(coilTons / expected, 0.97, 1.03);
        var coils = run.Lots.Where(l => l.Material == "coil").ToList();
        Assert.InRange(coils.Average(l => l.Quantity), 21, 25);
        output.WriteLine(FormattableString.Invariant($"Heats per day {heatsPerDay:F1}; clean tap-to-tap {clean.Average(h => (h.End - h.Start).TotalMinutes):F1} min; coil {coilTons / days:F0} t/day from {heats.Sum(h => h.Produced["liquid_steel"]) / days:F0} t/day tapped; {coils.Count / days:F0} coils/day"));
    }

    [Fact]
    public void LotsAndGenealogyLinkCoilsToSlabsToHeats()
    {
        var run = RunSteel();
        var lots = run.Lots.ToDictionary(l => l.Lot);
        Assert.All(run.Lots.Where(l => l.Material == "liquid_steel"), l => Assert.Matches("^H[0-9]{6}$", l.Lot));
        Assert.All(run.Lots.Where(l => l.Material == "slab"), l => Assert.Matches("^S[0-9]{6}$", l.Lot));
        Assert.All(run.Lots.Where(l => l.Material == "coil"), l => Assert.Matches("^C[0-9]{6}$", l.Lot));
        // After the first day (when the untracked initial stock is used up) every coil comes
        // from slabs and every slab from heats, with the quantities taken from each.
        var settled = run.StartUtc.AddDays(1);
        var coils = run.Lots.Where(l => l.Material == "coil" && l.Start > settled).ToList();
        var slabs = run.Lots.Where(l => l.Material == "slab" && l.Start > settled).ToList();
        Assert.True(coils.Count > 3000);
        Assert.All(coils, coil =>
        {
            Assert.NotEmpty(coil.Parents);
            Assert.All(coil.Parents, p => Assert.Equal("slab", lots[p.Lot].Material));
            Assert.Equal(coil.Quantity, coil.Parents.Sum(p => p.Quantity), 6);
        });
        Assert.All(slabs, slab =>
        {
            Assert.All(slab.Parents, p => Assert.Equal("liquid_steel", lots[p.Lot].Material));
            Assert.Equal(slab.Quantity / 0.975, slab.Parents.Sum(p => p.Quantity), 6);
            Assert.InRange(slab.Quantity, 0.01, 25.1);
        });
        // A full chain: some coil -> slab -> heat.
        var chain = coils.First();
        var heat = lots[lots[chain.Parents[0].Lot].Parents[0].Lot];
        Assert.Equal("eaf_heat", heat.Operation);
        // Core rows agree with the records.
        var lotRows = run.Changes.Where(c => c.Table == "lots" && c.Operation == "insert").ToList();
        Assert.Equal(run.Lots.Select(l => l.Lot), lotRows.Select(r => r.Key));
        var genealogy = run.Changes.Where(c => c.Table == "lot_genealogy").ToList();
        Assert.Equal(run.Lots.Sum(l => l.Parents.Count), genealogy.Count);
        Assert.All(genealogy, g => Assert.Equal((string)g.Columns["parent_lot_id"]! + ">" + (string)g.Columns["child_lot_id"]!, g.Key));
        // lot.created occurrences carry the parent with the largest share.
        var created = run.Occurrences.Where(o => o.Kind == "lot.created" && o.Target == "coil").Take(200).ToList();
        Assert.All(created, o => Assert.Equal(lots[(string)o.Fields["lot"]!].Parents.MaxBy(p => p.Quantity)?.Lot ?? "", o.Fields["parentLot"]));
    }

    [Fact]
    public void OperationEventsCarryTheirFields()
    {
        var run = RunSteel();
        var finished = run.Occurrences.Where(o => o.Kind == "operation.finished" && o.Target == "eaf_heat").Skip(3).First();
        Assert.Matches("^H[0-9]{6}$", (string)finished.Fields["lot"]!);
        var consumed = (IReadOnlyDictionary<string, double>)finished.Fields["consumed"]!;
        Assert.InRange(consumed["scrap"], 163, 168);
        var phases = (IReadOnlyDictionary<string, TimeSpan>)finished.Fields["phaseTime"]!;
        Assert.Equal(["charge", "bore_in", "meltdown", "refine", "tap"], phases.Keys);
        Assert.Equal(run.Occurrences.Count(o => o.Kind == "operation.finished" && o.Target == "eaf_heat"), run.OperationRecords.Count(r => r.Operation == "eaf_heat"));
        // The ladle furnace treats the heat the furnace tapped: its input lot is that heat.
        var treat = run.OperationRecords.Where(r => r.Operation == "lf_treat").Skip(5).First();
        Assert.Matches("^H[0-9]{6}$", treat.InputLot!);
        Assert.Contains(run.OperationRecords, r => r.Operation == "eaf_heat" && r.Lot == treat.InputLot && r.End <= treat.Start);
        // Demand occurrences and rows.
        Assert.Equal(run.DemandRecords.Count, run.Occurrences.Count(o => o.Kind == "demand"));
    }

    [Fact]
    public void DemandGeneratorsFireOnTheirOwnStreamsAndWriteRows()
    {
        var run = RunSteel();
        double days = (run.EndUtc - run.StartUtc).TotalDays;
        // Calendar: every 4 h from the plant start.
        var rounds = run.DemandRecords.Where(d => d.Demand == "rolling_rounds").ToList();
        Assert.Equal((int)Math.Ceiling(days * 6), rounds.Count);
        Assert.All(rounds, r => Assert.Equal(0, (r.Utc - run.StartUtc).Ticks % TimeSpan.FromHours(4).Ticks));
        Assert.Equal(rounds.Count, run.Changes.Count(c => c.Table == "rolling_schedule" && c.Operation == "insert"));
        // Orders: random arrivals, about one per 4.5 h.
        var orders = run.DemandRecords.Where(d => d.Demand == "customer_orders").ToList();
        Assert.InRange(orders.Count, days * 24 / 4.5 * 0.7, days * 24 / 4.5 * 1.3);
        var rows = run.Changes.Where(c => c.Table == "customer_orders" && c.Operation == "insert").ToList();
        Assert.Equal(orders.Select(o => o.Key), rows.Select(r => r.Key));
        Assert.All(rows, r => Assert.Matches("^CO[0-9]{6}$", r.Key));
        Assert.All(rows.Zip(orders), p => Assert.Equal(p.Second.Quantity, (double)p.First.Columns["quantity_t"]!));
        Assert.All(rows.Zip(orders), p => Assert.Equal(p.Second.Due, (DateTimeOffset)p.First.Columns["due_utc"]!));
        // latest() reads the rows the engine wrote: the schedule copies the latest order's grade.
        var schedule = run.Changes.Where(c => c.Table == "rolling_schedule").Skip(10).First();
        var lastOrder = rows.Last(r => r.Utc <= schedule.Utc);
        Assert.Equal(lastOrder.Columns["grade"], schedule.Columns["grade"]);

        // Removing the calendar generator does not move a single order arrival.
        var json = Steel();
        var demand = json["demand"]!.AsArray();
        demand.RemoveAt(1);
        var without = RunSteel(json);
        Assert.Equal(orders.Select(o => o.Utc), without.DemandRecords.Where(d => d.Demand == "customer_orders").Select(d => d.Utc));
    }

    [Fact]
    public void OrdersAreWorkedEarliestDueFirst()
    {
        var run = RunSteel();
        var orders = run.Orders.Where(o => o.Started is not null).OrderBy(o => o.Started).ThenBy(o => o.Completed ?? DateTimeOffset.MaxValue).ToList();
        Assert.True(orders.Count > 100);
        foreach (var order in orders)
        {
            // No order that had arrived and was not yet started was due earlier.
            var waiting = run.Orders.Where(o => o.Arrived <= order.Started && (o.Started is null || o.Started > order.Started) && o.Order != order.Order);
            Assert.All(waiting, o => Assert.True(o.Due >= order.Due, $"{o.Order} (due {o.Due:O}) waited while {order.Order} (due {order.Due:O}) started."));
        }
        Assert.All(run.Orders.Where(o => o.Completed is not null), o => Assert.True(o.Produced >= o.Quantity - 1e-6));
        // Coils made for an order name it.
        var coil = run.Lots.First(l => l.Material == "coil" && l.Order is not null);
        Assert.Contains(run.Orders, o => o.Order == coil.Order);
    }

    [Fact]
    public void SameSeedGivesIdenticalProcessHistory()
    {
        string Fingerprint(DesignRun run) => JsonSerializer.Serialize(new { run.Changes, run.BufferSegments, run.OperationRecords, run.Lots, run.Orders, run.DemandRecords, run.MaterialTotals });
        Assert.Equal(Fingerprint(RunSteel()), Fingerprint(RunSteel()));
        var json = Steel();
        json["seed"] = 43;
        Assert.NotEqual(Fingerprint(RunSteel()), Fingerprint(RunSteel(json)));
    }

    [Fact]
    public void SnapshotsResumeTheProcessExactly()
    {
        var design = Load();
        var straight = RunSteelWithOutage(design);
        var random = new Random(4242);
        var instants = Enumerable.Range(0, 8).Select(_ => design.StartUtc + TimeSpan.FromSeconds(1 + random.NextDouble() * (design.AnchorUtc - design.StartUtc).TotalSeconds * 0.98)).ToList();
        // Also mid-outage, while buffers drain.
        // (Not a whole second: the filters below compare what ends strictly after the snapshot.)
        instants.Add(design.StartUtc + OutageStart + TimeSpan.FromHours(5.3) + TimeSpan.FromMilliseconds(500));
        foreach (var at in instants)
        {
            var captured = DesignEngine.Run(design, at.AddMinutes(1), snapshotAtUtc: at, options: new DesignRunOptions
            {
                PlantedFailures = [new DesignPlantedFailure("eaf_arm_hydraulics", design.StartUtc + OutageStart, OutageRepairMinutes)]
            }).Snapshot!;
            var state = JsonNode.Parse(captured.State)!.AsObject();
            foreach (string field in new[] { "Buffers", "Operations", "Demand", "LatestRows", "LotIds", "SettledAt", "PlantedRepairs" })
                Assert.True(state.ContainsKey(field), $"The snapshot lacks {field}.");
            var resumed = DesignEngine.Run(design, design.AnchorUtc, captured);
            void Same<T>(IEnumerable<T> expected, IEnumerable<T> actual, string what) =>
                Assert.True(JsonSerializer.Serialize(expected) == JsonSerializer.Serialize(actual), $"{what} differ after resuming at {at:O}.");
            Same(straight.Changes.Where(c => c.Sequence > captured.ChangeSequence), resumed.Changes, "Changes");
            Same(straight.Segments.Where(s => s.End > at), resumed.Segments, "Segments");
            Same(straight.BufferSegments.Where(s => s.End > at), resumed.BufferSegments, "Buffer segments");
            Same(straight.OperationRecords.Where(r => r.End >= at), resumed.OperationRecords, "Operation records");
            Same(straight.Lots.Where(l => l.End >= at), resumed.Lots, "Lots");
            Same(straight.DemandRecords.Where(d => d.Utc >= at), resumed.DemandRecords, "Demand records");
            Same(straight.Orders.Where(o => o.Completed is null || o.Completed >= at), resumed.Orders, "Orders");
            Same(straight.Occurrences.Where(o => o.Utc >= at), resumed.Occurrences, "Occurrences");
            Same(straight.MaterialTotals, resumed.MaterialTotals, "Material totals");
            Same(straight.BufferTotals, resumed.BufferTotals, "Buffer totals");
            Same(straight.Failures.Where(f => f.RepairedUtc is null || f.RepairedUtc >= at), resumed.Failures, "Failures");
        }
    }

    [Fact]
    public void ABlockedFurnaceThatFailsPutsItsHeatAfterTheRepair()
    {
        // The ladle furnace is out for 10 hours: the tap ladles fill and the EAF holds its
        // tapped heat, blocked. Then the EAF itself fails; repaired back into melting, it
        // still holds the heat and waits blocked until the ladle furnace makes room.
        var design = Load();
        var at = design.StartUtc + TimeSpan.FromDays(4) + TimeSpan.FromHours(1);
        var run = DesignEngine.Run(design, design.AnchorUtc, options: new DesignRunOptions
        {
            PlantedFailures = [new DesignPlantedFailure("lf_roof_water", at, 600), new DesignPlantedFailure("eaf_electrode_break", at.AddHours(4), 30)]
        });
        Assert.Contains(run.Segments, s => s.Asset == "EAF1" && s.Category == StateCategory.Blocked && s.Start <= at.AddHours(4) && s.End == at.AddHours(4));
        var eafFailure = run.Failures.Single(f => f.Planted && f.Failure == "eaf_electrode_break");
        Assert.Contains(run.Segments, s => s.Asset == "EAF1" && s.Category == StateCategory.Blocked && s.Start >= eafFailure.RepairedUtc);
        // Heats go on after the ladle furnace is back, and the held heat is tapped (a heat ends after the repair).
        var lfBack = run.Failures.Single(f => f.Planted && f.Failure == "lf_roof_water").RepairedUtc!.Value;
        Assert.Contains(run.OperationRecords, r => r.Operation == "eaf_heat" && r.End >= lfBack && r.Start < eafFailure.FailedUtc);
        Assert.True(run.OperationRecords.Count(r => r.Operation == "eaf_heat" && r.Start > lfBack && r.End < lfBack.AddHours(12)) >= 10);
    }

    [Fact]
    public void PlantedFailuresAreCheckedAndCannotBeGivenWithASnapshot()
    {
        var design = Load();
        var unknown = Assert.Throws<ArgumentException>(() => DesignEngine.Run(design, design.AnchorUtc, options: new DesignRunOptions
        {
            PlantedFailures = [new DesignPlantedFailure("no_such_mode", design.StartUtc.AddDays(1))]
        }));
        Assert.Contains("eaf_arm_hydraulics", unknown.Message);
        var snapshot = DesignEngine.Run(design, design.StartUtc.AddDays(2), snapshotAtUtc: design.StartUtc.AddDays(1)).Snapshot!;
        Assert.Throws<ArgumentException>(() => DesignEngine.Run(design, design.AnchorUtc, snapshot, options: new DesignRunOptions
        {
            PlantedFailures = [new DesignPlantedFailure("eaf_arm_hydraulics", design.StartUtc.AddDays(3))]
        }));
        // Planting on a mode already failed is skipped and reported.
        var twice = DesignEngine.Run(design, design.StartUtc.AddDays(3), options: new DesignRunOptions
        {
            PlantedFailures = [new DesignPlantedFailure("eaf_arm_hydraulics", design.StartUtc.AddDays(1), 600), new DesignPlantedFailure("eaf_arm_hydraulics", design.StartUtc.AddDays(1).AddHours(1))]
        });
        Assert.Single(twice.Failures, f => f.Planted);
        Assert.Contains(twice.Issues, i => i.Code == "design.engine.planted_failure_skipped");
    }

    // ---------------- a small packing line and generator: changeovers and dispatch ----------------

    private static JsonObject PackLine() => JsonNode.Parse("""
    {
      "kind": "plant-design", "schemaVersion": 1, "simulation": "PackLine", "seed": 3, "backfill": "5d",
      "site": { "name": "Test Works", "industry": "consumer goods", "description": "A case packer working orders and a generator following dispatch", "timeZone": "UTC" },
      "materials": [ { "id": "cases", "name": "Cases", "unit": "each" }, { "id": "power", "name": "Exported energy", "unit": "MWh" } ],
      "areas": [ { "id": "pack", "name": "Packing", "process": "discrete" }, { "id": "gen", "name": "Generation", "process": "continuous" } ],
      "assets": [
        { "id": "LINE1", "area": "pack", "name": "Case packer 1", "type": "case_packer",
          "states": [ { "id": "packing", "category": "running" }, { "id": "setup", "category": "setup" }, { "id": "down", "category": "down" } ],
          "initialState": "packing", "transitions": [ { "from": "down", "to": "packing", "when": "workOrder.completed" } ] },
        { "id": "GEN1", "area": "gen", "name": "Gas turbine 1", "type": "gas_turbine",
          "states": [ { "id": "generating", "category": "running" }, { "id": "down", "category": "down" } ],
          "initialState": "generating", "transitions": [ { "from": "down", "to": "generating", "when": "workOrder.completed" } ] }
      ],
      "operations": [
        { "id": "pack_cases", "asset": "LINE1", "mode": "discrete", "runsIn": ["packing"], "produces": [ { "material": "cases", "quantity": 1 } ],
          "cycle": "30s", "orders": { "demand": "case_orders", "changeover": { "on": "sku", "state": "setup", "duration": "20m" } } },
        { "id": "generate", "asset": "GEN1", "mode": "continuous", "runsIn": ["generating"], "produces": [ { "material": "power", "quantity": 1 } ],
          "rate": "latest('dispatch_calls', 'target_mw', 0)" }
      ],
      "demand": [
        { "id": "case_orders", "kind": "orders", "table": "case_orders", "every": "2h", "quantity": "round(uniform(100, 300))", "material": "cases", "due": "uniform(4h, 24h)",
          "fields": { "order_id": "id('PO')", "sku": "choice('A', 'B', 'C')", "quantity_cases": "event.quantity", "due_utc": "time.now + event.due" } },
        { "id": "grid_dispatch", "kind": "dispatch", "table": "dispatch_calls", "every": "1h", "quantity": "round(uniform(20, 80))",
          "fields": { "call_id": "id('DC')", "target_mw": "event.quantity" } }
      ],
      "people": { "shifts": [ { "id": "all", "name": "All day", "startHour": 0, "hours": 24 } ], "roles": [ { "id": "op", "name": "Operator" } ],
        "skills": [ { "id": "mech", "name": "Mechanical" } ], "people": [ { "id": "p1", "name": "Pat Doe", "role": "op", "shift": "all", "skills": ["mech"] } ] },
      "tables": { "domain": [
        { "name": "case_orders", "description": "Orders", "key": "order_id", "columns": [
          { "name": "order_id", "type": "text", "description": "Order" }, { "name": "sku", "type": "text", "description": "SKU" },
          { "name": "quantity_cases", "type": "number", "unit": "each", "description": "Cases" }, { "name": "due_utc", "type": "timestamp", "description": "Due" } ] },
        { "name": "dispatch_calls", "description": "Dispatch", "key": "call_id", "columns": [
          { "name": "call_id", "type": "text", "description": "Call" }, { "name": "target_mw", "type": "number", "unit": "MW", "description": "Target" } ] } ] },
      "signals": [ { "tag": "Pack.LINE1.State", "asset": "LINE1", "name": "Line state", "type": "text", "sample": "1m", "formula": "self.state" } ],
      "stories": [ { "id": "changeovers", "title": "Changeovers", "pitch": "SKU changes cost setup time.", "audienceLink": "Planners see setup losses.",
        "events": [ { "id": "note", "at": "-1h", "kind": "note", "target": "LINE1", "reveals": "Setup time adds up." } ] } ]
    }
    """)!.AsObject();

    [Fact]
    public void ChangeoversRunBetweenOrdersOfDifferentSkus()
    {
        var design = Load(PackLine());
        var run = DesignEngine.Run(design, design.AnchorUtc);
        Assert.Empty(run.Issues);
        var started = run.Orders.Where(o => o.Started is not null).OrderBy(o => o.Started).ToList();
        Assert.True(started.Count > 30);
        var sku = run.Changes.Where(c => c.Table == "case_orders" && c.Operation == "insert").ToDictionary(c => c.Key, c => (string)c.Columns["sku"]!);
        int changes = started.Zip(started.Skip(1)).Count(p => sku[p.First.Order] != sku[p.Second.Order]);
        var setups = run.Segments.Where(s => s.Asset == "LINE1" && s.State == "setup").ToList();
        Assert.Equal(changes, setups.Count); // (a setup still running at the end counts too)
        Assert.All(setups.Where(s => s.End < run.EndUtc), s =>
        {
            Assert.StartsWith("changeover:PO", s.Reason);
            Assert.Equal(20, (s.End - s.Start).TotalMinutes);
            // The setup is for an order whose SKU differs from the one before it.
            var order = s.Reason["changeover:".Length..];
            int index = started.FindIndex(o => o.Order == order);
            Assert.True(index > 0);
            Assert.NotEqual(sku[started[index - 1].Order], sku[order]);
        });
        // Cases made for completed orders cover them; the line packs 120 cases an hour when packing.
        Assert.All(run.Orders.Where(o => o.Completed is not null), o => Assert.InRange(o.Produced, o.Quantity, o.Quantity + 1e-9));
        double packingHours = run.Segments.Where(s => s.Asset == "LINE1" && s.State == "packing").Sum(s => (s.End - s.Start).TotalHours);
        double cases = run.MaterialTotals.Single(t => t.Material == "cases").Produced;
        Assert.InRange(cases / packingHours, 119, 121);
    }

    [Fact]
    public void ADispatchedOperationFollowsItsTargetThroughLatest()
    {
        var design = Load(PackLine());
        var run = DesignEngine.Run(design, design.AnchorUtc);
        var calls = run.DemandRecords.Where(d => d.Demand == "grid_dispatch").ToList();
        Assert.Equal((int)((run.EndUtc - run.StartUtc).TotalHours), calls.Count);
        // Each call holds for an hour; the rate follows it at the next one-minute check.
        double expected = calls.Sum(c => c.Quantity * 1.0);
        double produced = run.MaterialTotals.Single(t => t.Material == "power").Produced;
        Assert.InRange(produced / expected, 0.98, 1.02);
    }

    [Fact]
    public void LoaderChecksTheProcessFields()
    {
        void Expect(Action<JsonObject> corrupt, string code, string path, JsonObject? baseDesign = null)
        {
            var json = baseDesign ?? Steel();
            corrupt(json);
            var result = DesignLoader.Load(json.ToJsonString(), Anchor);
            Assert.False(result.IsValid);
            Assert.True(result.Errors.Any(e => e.Code == code && e.Path == path), $"Expected {code} at {path}; got {JsonSerializer.Serialize(result.Errors)}");
            Assert.All(result.Errors, e => Assert.False(string.IsNullOrWhiteSpace(e.Message)));
        }
        JsonNode Op(JsonObject d, string id) => d["operations"]!.AsArray().First(o => o!["id"]!.GetValue<string>() == id)!;
        Expect(d => d["buffers"]![0]!["low"] = 0, "design.buffer.invalid_mark", "$.buffers[0].low");
        Expect(d => d["buffers"]![0]!["low"] = 301, "design.buffer.invalid_mark", "$.buffers[0].low");
        Expect(d => d["buffers"]![0]!["high"] = 300, "design.buffer.invalid_mark", "$.buffers[0].high");
        Expect(d => Op(d, "eaf_heat")["lotSize"] = "20", "design.operation.field_not_for_mode", "$.operations[0].lotSize");
        Expect(d => Op(d, "dc_coil")["orders"] = new JsonObject { ["demand"] = "nope" }, "design.operation.unknown_demand", "$.operations[6].orders.demand");
        Expect(d => Op(d, "dc_coil")["orders"] = new JsonObject { ["demand"] = "rolling_rounds" }, "design.operation.demand_not_orders", "$.operations[6].orders.demand");
        Expect(d => Op(d, "fm_finish")["orders"] = new JsonObject { ["demand"] = "customer_orders" }, "design.operation.order_material_not_produced", "$.operations[5].orders.demand");
        Expect(d => Op(d, "dc_coil")["orders"] = "customer_orders", "design.operation.invalid_orders", "$.operations[6].orders");
        Expect(d => Op(d, "dc_coil")["orders"] = JsonNode.Parse("""{ "demand": "customer_orders", "changeover": { "on": "colour", "state": "down", "duration": "10m" } }"""),
            "design.operation.unknown_changeover_field", "$.operations[6].orders.changeover.on");
        Expect(d => Op(d, "dc_coil")["orders"] = JsonNode.Parse("""{ "demand": "customer_orders", "changeover": { "state": "coiling", "duration": "10m" } }"""),
            "design.operation.changeover_state_runs_in", "$.operations[6].orders.changeover.state");
        Expect(d => Op(d, "dc_coil")["orders"] = JsonNode.Parse("""{ "demand": "customer_orders", "changeover": { "state": "nowhere", "duration": "10m" } }"""),
            "design.operation.unknown_state", "$.operations[6].orders.changeover.state");
        Expect(d => Op(d, "lf_treat")["consumes"]![0]!["quantity"] = "buffer('tap_ladles').nextLots", "design.formula.unknown_reference", "$.operations[1].consumes[0].quantity");
    }

    [Fact]
    public void ThirtyDaySteelRunIsFast()
    {
        var design = Load();
        DesignEngine.Run(design, design.StartUtc.AddDays(1)); // warm up
        var watch = Stopwatch.StartNew();
        var run = DesignEngine.Run(design, design.AnchorUtc);
        watch.Stop();
        output.WriteLine($"30-day steel run: {watch.ElapsedMilliseconds} ms, {run.Changes.Count} changes, {run.BufferSegments.Count} buffer segments");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"The 30-day run took {watch.Elapsed.TotalSeconds:F1} s.");
    }
}
