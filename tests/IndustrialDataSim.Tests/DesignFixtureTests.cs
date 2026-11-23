using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The three proving designs run their 30-day backfill cleanly (Phase 5): no tag leaves
/// its range, no rule or formula fails, rows agree with the events that wrote them, and
/// the previews use each industry's own words.
///
/// Realism checklist the previews were reviewed against (November 23, 2026; set
/// FLOWSIM_DESIGN_DUMP=&lt;dir&gt; to write the three summaries):
///   steel      units t, MW, degC, m/min, mm; ~24-25 heats a day at ~55 min tap-to-tap,
///              EAF ~98 MW in meltdown, tap 1600-1650 degC, caster 0.8-1.3 m/min, coils
///              20-26 t, ~86% scrap-to-coil yield; the chock lube pressure drifts 4.2 ->
///              2.8 bar over 12 days before the third F3 bearing failure.
///   data hall  kW, kV, %, degC; IT load ~1.15 MW with a midday peak and weekend dip,
///              2N UPS each ~38% loaded, PDUs 125-160 kW, CRAH supply 18 / return ~30.5
///              degC, fans ~64%, rack inlets 22-25 degC (ASHRAE recommended), chilled
///              water 10 / 16 degC, PUE ~1.27; a utility loss starts the generator and puts
///              the UPS briefly on battery; a chiller trip starts the lag chiller.
///   biologics  1e6 cells/mL, %, g/L, pH, L, kg; 14-day fed-batch cultures with a
///              temperature shift (36.5 -> 33 degC) on day 5, VCD peaking ~20e6/mL,
///              viability falling to ~87% at harvest, daily glucose sawtooth, titer ~5.4
///              g/L (the batch on the alternate medium lot ~4 g/L), seed train scheduled
///              from the bioreactor, ~2 batches a month, ~8-9 kg of drug substance a batch.
/// </summary>
[Collection("Design fixtures")]
public class DesignFixtureTests(DesignFixtures fixtures, ITestOutputHelper output)
{
    public static IEnumerable<object[]> Names => DesignFixtures.Names.Select(n => new object[] { n });

    [Theory]
    [MemberData(nameof(Names))]
    public void RunsThirtyDaysWithNoTagOutOfRangeAndNoRuleOrFormulaErrors(string name)
    {
        var fixture = fixtures[name];
        output.WriteLine($"{name}: run {fixture.RunTime.TotalSeconds:F2} s, preview {fixture.PreviewTime.TotalSeconds:F2} s");
        Assert.Equal(TimeSpan.FromDays(30), fixture.Run.EndUtc - fixture.Run.StartUtc);
        Assert.Empty(fixture.Preview.OutOfRange.Select(t => $"{t.Tag}: {t.OutOfRange} of {t.Checked}"));
        Assert.Empty(fixture.Preview.Issues.Select(i => $"{i.Code} {i.Path} {i.Message}"));
        Assert.All(fixture.Preview.Tags, t => Assert.True(t.Checked > 0, $"{t.Tag} published no samples."));
        Assert.All(fixture.Preview.Kpis, k => Assert.True(k.Value is not null, $"KPI {k.Id}: {k.Problem}"));
        Assert.All(fixture.Design.Tables.Domain, t => Assert.True(fixture.Preview.Tables.First(p => p.Name == t.Name).Rows > 0, $"Domain table {t.Name} has no rows."));
        if (Environment.GetEnvironmentVariable("FLOWSIM_DESIGN_DUMP") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name + "-preview.txt"), fixture.Preview.Summary());
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void PreviewsUseNoBeverageWords(string name)
    {
        string summary = fixtures[name].Preview.Summary();
        foreach (string word in new[] { "case", "cases", "sku", "skus", "brix", "filler", "fillers" })
            Assert.DoesNotMatch(new Regex($@"\b{word}\b", RegexOptions.IgnoreCase), summary);
    }

    [Fact]
    public void EveryHeatRowHasItsOperationAndEveryCoilItsSlab()
    {
        var run = fixtures["steel-melt-cast-roll"].Run;
        var heats = DesignFixtures.Rows(run, "heats");
        var tapped = run.OperationRecords.Where(r => r.Operation == "eaf_heat").ToDictionary(r => r.Lot!);
        Assert.Equal(tapped.Keys.Order(), heats.Keys.Order());
        foreach (var (key, heat) in heats)
        {
            Assert.Equal(tapped[key].End, heat["tapped_utc"]);
            Assert.Equal(Math.Round((tapped[key].End - tapped[key].Start).TotalMinutes, 6), Math.Round((double)heat["tap_to_tap_minutes"]!, 6));
            // Energy is the integral of the furnace power over the heat: about 98 MW for ~31 minutes plus 82 MW for ~10.
            Assert.InRange((double)heat["energy_mwh"]!, 25, 90);
        }
        var slabs = DesignFixtures.Rows(run, "slabs");
        foreach (var coil in DesignFixtures.Rows(run, "coils").Values.Take(200))
            Assert.True(coil["slab_id"] is "" || slabs.ContainsKey((string)coil["slab_id"]!), "A coil names a slab that has no row.");
        // Orders: rolled tonnage is the sum of the coils applied to them.
        var coilsByOrder = DesignFixtures.Rows(run, "coils").Values.Where(c => c["order_id"] is string { Length: > 0 })
            .GroupBy(c => (string)c["order_id"]!).ToDictionary(g => g.Key, g => g.Sum(c => (double)c["weight_t"]!));
        foreach (var (order, row) in DesignFixtures.Rows(run, "customer_orders"))
            Assert.Equal(coilsByOrder.GetValueOrDefault(order), (double)row["rolled_t"]!, 6);
    }

    [Fact]
    public void EveryIncidentHasItsAssetsDowntime()
    {
        var run = fixtures["datacenter-hall"].Run;
        var downtime = DesignFixtures.Rows(run, "downtime_events");
        var incidents = DesignFixtures.Rows(run, "incidents");
        Assert.NotEmpty(incidents);
        Assert.Equal(run.Failures.Count(f => f.DetectedUtc is not null), incidents.Count);
        foreach (var incident in incidents.Values)
        {
            var outage = downtime[(string)incident["downtime_id"]!];
            Assert.Equal(outage["asset_id"], incident["asset_id"]);
            Assert.Equal(outage["detected_utc"], incident["opened_utc"]);
            if (incident["status"] is "resolved") Assert.Equal(outage["end_utc"], incident["resolved_utc"]);
            else Assert.Null(outage["end_utc"]);
        }
        // Every capacity snapshot is 15 minutes after the previous one.
        var snapshots = DesignFixtures.Rows(run, "capacity_snapshots").Values.Select(r => (DateTimeOffset)r["snapshot_utc"]!).ToList();
        Assert.All(snapshots.Zip(snapshots.Skip(1)), p => Assert.Equal(TimeSpan.FromMinutes(15), p.Second - p.First));
    }

    [Fact]
    public void EveryBatchRecordAndProcessStepHasItsOperation()
    {
        var run = fixtures["biologics-suite"].Run;
        var batches = DesignFixtures.Rows(run, "batch_records");
        var cultures = run.OperationRecords.Where(r => r.Operation == "production").ToList();
        Assert.Equal(2, batches.Count);
        foreach (var culture in cultures)
        {
            var batch = batches[culture.Lot!];
            Assert.Equal(culture.Start, batch["started_utc"]);
            Assert.Equal(culture.End, batch["harvested_utc"]);
            Assert.Equal("harvested", batch["status"]);
        }
        Assert.Equal("in_progress", batches.Values.Last()["status"]);
        var steps = DesignFixtures.Rows(run, "process_steps");
        Assert.Equal(run.OperationRecords.Count, steps.Count);
        foreach (var record in run.OperationRecords)
        {
            var step = steps[record.Operation + ":" + (record.Lot ?? record.InputLot)];
            Assert.Equal(record.Start, step["started_utc"]);
            Assert.Equal(record.End, step["completed_utc"]);
        }
    }

    /// <summary>
    /// Spot check: 20 rows of every domain table of every fixture are internally
    /// consistent: timestamps ordered, statuses legal, keys linked.
    /// </summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void TwentyRowsPerDomainTableAreConsistent(string name)
    {
        var run = fixtures[name].Run;
        var statuses = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["coils"] = ["released", "on_hold", "shipped"], ["slabs"] = ["in_yard", "charged", "on_hold"], ["customer_orders"] = ["open", "rolling", "complete", "late"],
            ["rolling_schedule"] = ["planned", "rolling", "complete"], ["quality_holds"] = ["on_hold", "released"],
            ["incidents"] = ["open", "resolved"], ["change_requests"] = ["scheduled", "implemented", "completed"],
            ["batch_records"] = ["in_progress", "harvested", "released", "rejected"], ["process_steps"] = ["complete"],
            ["deviations"] = ["on_hold", "open", "released", "closed"], ["material_lots"] = ["quarantine", "released", "rejected"], ["capa"] = ["open", "closed"],
        };
        var pairs = new (string Earlier, string Later)[]
        {
            ("opened_utc", "resolved_utc"), ("opened_utc", "closed_utc"), ("held_utc", "released_utc"), ("started_utc", "harvested_utc"),
            ("started_utc", "completed_utc"), ("planned_start_utc", "planned_end_utc"), ("requested_utc", "planned_start_utc"),
            ("received_utc", "expiry_utc"), ("ordered_utc", "due_utc"), ("opened_utc", "due_utc")
        };
        var lots = DesignFixtures.Rows(run, "lots");
        var batches = DesignFixtures.Rows(run, "batch_records"); // a batch in progress has no lots row yet
        foreach (var table in run.Design.Tables.Domain)
        {
            var rows = DesignFixtures.Rows(run, table.Name);
            var sample = rows.Values.Where((_, i) => i % Math.Max(1, rows.Count / 20) == 0).Take(20).ToList();
            foreach (var row in sample)
            {
                Assert.False(row[table.Key] is null or "", $"{table.Name} has a row without a key.");
                foreach (var (earlier, later) in pairs)
                    if (row.GetValueOrDefault(earlier) is DateTimeOffset a && row.GetValueOrDefault(later) is DateTimeOffset b)
                        Assert.True(a <= b, $"{table.Name}.{earlier} is after {later}.");
                if (statuses.TryGetValue(table.Name, out var legal) && row.GetValueOrDefault("status") is string status)
                    Assert.Contains(status, legal);
                foreach (string lotColumn in new[] { "heat_id", "slab_id", "batch_id", "lot_id" })
                    if (lotColumn != table.Key && row.GetValueOrDefault(lotColumn) is string { Length: > 0 } lot && Regex.IsMatch(lot, "^(H|S|C|B26-|DS-|SD-)[0-9]{6}$"))
                        Assert.True(lots.ContainsKey(lot) || batches.ContainsKey(lot), $"{table.Name}.{lotColumn} names lot {lot}, which has no lots row.");
            }
        }
    }

    [Fact]
    public void ThirtyDayRunsStayFast()
    {
        foreach (string name in DesignFixtures.Names)
        {
            var fixture = fixtures[name];
            Assert.True(fixture.RunTime < TimeSpan.FromSeconds(15), $"{name} took {fixture.RunTime.TotalSeconds:F1} s to run 30 days.");
        }
    }
}
