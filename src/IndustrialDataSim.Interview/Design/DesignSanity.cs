using System.Globalization;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Interview.Design;

/// <summary>
/// Deterministic sanity checks on a preview, run before the realism review (hardening
/// pass 2). Each is a blocking engine finding with the stage that can fix it in
/// <see cref="DesignFinding.OwnerStage"/>. The checks are generic (no industry branches)
/// and deliberately narrow: a false positive sends a good design back to a stage, so
/// each rule only fires on numbers that cannot be right.
/// <list type="bullet">
/// <item><b>KPI band.</b> A KPI's preview value outside its band: the design's own
/// <c>expect: [low, high]</c>, else a built-in band for a few well-known KPIs
/// (<see cref="BuiltInBand"/>). The live data hall that reported a PUE of 5.33 had an
/// IT-load tag summing 3 PDUs of a 6 MW hall.</item>
/// <item><b>Nameplate.</b> An asset attribute that states its capacity in a unit
/// (<c>ratedKW</c>, <c>capacityTph</c>; a power rating only as rated or nameplate, see
/// <see cref="Nameplate"/>) against the
/// asset's own tags in the same dimension: a peak above 110 % of the rating, or, for an
/// asset that ran at least half the preview, a peak below 40 % of it.</item>
/// <item><b>Supply and return.</b> A tag pair on one asset named <c>…Supply…</c> and
/// <c>…Return…</c> (same unit) whose means differ by less than 1 % of the wider span,
/// on an asset that ran at least 80 % of the preview: a running exchanger always has a
/// difference. A standby or idle asset is not checked: with no flow, supply and return
/// reading the same loop temperature is correct.</item>
/// </list>
/// Not built: "a standby asset whose tags behave as if running". Tag formulas often
/// read another asset's state or a site value on purpose, so without per-state samples
/// in the preview a rule would flag correct designs.
/// </summary>
public static partial class DesignSanity
{
    /// <summary>A nameplate is exceeded when a tag's peak is above this share of it.</summary>
    public const double NameplateHighShare = 1.10;
    /// <summary>A nameplate is implausibly large when a tag's peak stays below this share of it.</summary>
    public const double NameplateLowShare = 0.40;
    /// <summary>The low nameplate check applies only to assets running at least this share of the preview.</summary>
    public const double NameplateLowMinRunningPercent = 50;
    /// <summary>The supply/return check applies only to assets running at least this share of the preview.</summary>
    public const double SupplyReturnMinRunningPercent = 80;
    /// <summary>Supply and return means closer than this share of the wider range span read as no exchange.</summary>
    public const double SupplyReturnMinShareOfSpan = 0.01;
    private const int MaxFindingsPerCheck = 8;

    public static List<DesignFinding> Findings(PlantDesign design, DesignPreviewReport preview) =>
        [.. KpiFindings(design, preview), .. NameplateFindings(design, preview), .. SupplyReturnFindings(design, preview)];

    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // ---------------- KPI bands ----------------

    /// <summary>
    /// The built-in band of a well-known KPI, matched on its id or name as whole words:
    /// PUE (any unit) 1.05-2.5, the best and worst a working data hall reports; OEE,
    /// yield, availability and utilization 0-100 when the unit is <c>%</c>. Other KPIs
    /// have no built-in band.
    /// </summary>
    public static (double Low, double High, string Source)? BuiltInBand(DesignKpi kpi)
    {
        string words = (kpi.Id + " " + kpi.Name).Replace('_', ' ');
        if (PueWords().IsMatch(words)) return (1.05, 2.5, "the built-in band for a PUE");
        if (kpi.Unit.Trim() == "%" && PercentWords().IsMatch(words)) return (0, 100, "the built-in band for a percentage");
        return null;
    }

    internal static List<DesignFinding> KpiFindings(PlantDesign design, DesignPreviewReport preview)
    {
        var findings = new List<DesignFinding>();
        var kpis = design.Kpis.ToList();
        foreach (var value in preview.Kpis)
        {
            int index = kpis.FindIndex(k => k.Id == value.Id);
            if (index < 0 || value.Value is not { } number) continue;
            var kpi = kpis[index];
            var band = kpi.Expect is { } expect ? (expect.Low, expect.High, "the band the design declares (expect)") : BuiltInBand(kpi);
            if (band is not { } b || (number >= b.Low && number <= b.High)) continue;
            findings.Add(new DesignFinding(DesignFinding.Blocking, "kpis", $"$.kpis[{index}]",
                $"KPI {kpi.Name} is {N(number)} {kpi.Unit} at the end of the preview, outside {b.Source} [{N(b.Low)}, {N(b.High)}].",
                "Check what the formula reads: a total that misses equipment (every asset of that kind must be in the sum), a unit factor, or tag levels far from the capacity the brief states. Correct the tags or the formula so the value lands in the band; change the band only if the brief states another figure.",
                "engine") { OwnerStage = DesignStages.Signals.Id });
            if (findings.Count >= MaxFindingsPerCheck) break;
        }
        return findings;
    }

    // ---------------- nameplates ----------------

    /// <summary>The dimension of a nameplate or tag unit and the factor to its base unit (kW, kVA, t/h, L/min).</summary>
    private static readonly Dictionary<string, (string Dimension, double Factor)> Units = new(StringComparer.Ordinal)
    {
        ["w"] = ("power", 0.001), ["kw"] = ("power", 1), ["mw"] = ("power", 1000),
        ["kva"] = ("apparent power", 1), ["mva"] = ("apparent power", 1000),
        ["th"] = ("mass flow", 1), ["tph"] = ("mass flow", 1),
        ["lmin"] = ("volume flow", 1), ["lpm"] = ("volume flow", 1), ["ls"] = ("volume flow", 60), ["lps"] = ("volume flow", 60),
        ["m3h"] = ("volume flow", 1000.0 / 60)
    };

    private static (string Dimension, double Factor)? UnitOf(string unit) =>
        Units.TryGetValue(unit.Trim().ToLowerInvariant().Replace("/", "").Replace("_", "").Replace(" ", ""), out var found) ? found : null;

    /// <summary>
    /// An attribute that states the asset's capacity: named <c>rated</c>, <c>capacity</c> or
    /// <c>nameplate</c> followed directly by a unit this check knows (W, kW, MW, kVA, MVA,
    /// t/h as Tph or TH, L/min as Lpm, L/s as Lps, m3/h as M3h), with a positive number.
    /// A qualified name (<c>coolingCapacityKW</c>, <c>transformerMVA</c>) is not matched:
    /// it may rate another quantity than the asset's tags in that unit (a chiller's cooling
    /// kW against its compressor's electrical kW). For the same reason <c>capacity</c> is
    /// not read in power units: a capacity in kW is usually a thermal duty (the data hall
    /// fixture's chiller, <c>capacityKW: 1580</c>, draws about 240 kW of electricity); a
    /// power nameplate must be <c>rated</c> or <c>nameplate</c>.
    /// </summary>
    internal static (string Attribute, double Rating, string Unit, string Dimension, double Factor)? Nameplate(DesignAsset asset)
    {
        foreach (var (name, value) in asset.Attributes)
        {
            var match = NameplateName().Match(name);
            if (!match.Success || UnitOf(match.Groups["unit"].Value) is not { } unit) continue;
            bool capacity = match.Groups["kind"].Value.Equals("capacity", StringComparison.OrdinalIgnoreCase);
            if (capacity && unit.Dimension is "power" or "apparent power") continue;
            double rating = value switch { double d => d, long l => l, int i => i, decimal m => (double)m, _ => double.NaN };
            if (double.IsFinite(rating) && rating > 0) return (name, rating, match.Groups["unit"].Value, unit.Dimension, unit.Factor);
        }
        return null;
    }

    internal static List<DesignFinding> NameplateFindings(PlantDesign design, DesignPreviewReport preview)
    {
        var findings = new List<DesignFinding>();
        var signals = design.Signals.ToList();
        foreach (var asset in design.Assets)
        {
            if (Nameplate(asset) is not { } plate) continue;
            double running = preview.Assets.FirstOrDefault(a => a.Asset == asset.Id)?.RunningPercent ?? 0;
            double rating = plate.Rating * plate.Factor;
            foreach (var tag in preview.Tags.Where(t => t.Asset == asset.Id && t.RawMaximum is not null))
            {
                if (UnitOf(tag.Unit) is not { } unit || unit.Dimension != plate.Dimension) continue;
                double peak = tag.RawMaximum!.Value * unit.Factor;
                double share = peak / rating;
                string? problem = share > NameplateHighShare
                    ? $"Tag {tag.Tag} peaks at {N(tag.RawMaximum.Value)} {tag.Unit}, {N(100 * share)} % of {asset.Id}'s nameplate ({plate.Attribute} = {N(plate.Rating)}); a real reading stays at or below about {N(100 * NameplateHighShare)} % of it."
                    : share < NameplateLowShare && running >= NameplateLowMinRunningPercent
                        ? $"Tag {tag.Tag} never goes above {N(tag.RawMaximum.Value)} {tag.Unit}, {N(100 * share)} % of {asset.Id}'s nameplate ({plate.Attribute} = {N(plate.Rating)}), although the asset ran {N(running)} % of the preview; typical load is {N(100 * NameplateLowShare)}-{N(100 * NameplateHighShare)} % of the rating."
                        : null;
                if (problem is null) continue;
                int index = signals.FindIndex(s => s.Tag == tag.Tag);
                findings.Add(new DesignFinding(DesignFinding.Blocking, "signals", index >= 0 ? $"$.signals[{index}]" : null, problem,
                    $"Make the tag's running level fit the rating (or, if the rating is wrong for this plant, say so: the assets stage owns {plate.Attribute}).", "engine")
                { OwnerStage = DesignStages.Signals.Id });
                if (findings.Count >= MaxFindingsPerCheck) return findings;
            }
        }
        return findings;
    }

    // ---------------- supply and return ----------------

    internal static List<DesignFinding> SupplyReturnFindings(PlantDesign design, DesignPreviewReport preview)
    {
        var findings = new List<DesignFinding>();
        var signals = design.Signals.ToList();
        foreach (var asset in preview.Assets.Where(a => a.RunningPercent >= SupplyReturnMinRunningPercent))
        {
            var tags = preview.Tags.Where(t => t.Asset == asset.Asset && t.Mean is not null).ToList();
            foreach (var supply in tags)
            {
                string last = supply.Tag[(supply.Tag.LastIndexOf('.') + 1)..];
                if (!SupplyWord().IsMatch(last)) continue;
                string returnName = supply.Tag[..(supply.Tag.LastIndexOf('.') + 1)] + SupplyWord().Replace(last, m => char.IsUpper(m.Value[0]) ? "Return" : "return", 1);
                var back = tags.FirstOrDefault(t => string.Equals(t.Tag, returnName, StringComparison.OrdinalIgnoreCase) && t.Unit == supply.Unit);
                if (back is null) continue;
                double span = Math.Max(supply.RangeMaximum - supply.RangeMinimum, back.RangeMaximum - back.RangeMinimum);
                double difference = Math.Abs(supply.Mean!.Value - back.Mean!.Value);
                if (difference >= SupplyReturnMinShareOfSpan * span) continue;
                int index = signals.FindIndex(s => s.Tag == back.Tag);
                findings.Add(new DesignFinding(DesignFinding.Blocking, "signals", index >= 0 ? $"$.signals[{index}]" : null,
                    $"{supply.Tag} and {back.Tag} have nearly the same mean ({N(supply.Mean.Value)} and {N(back.Mean.Value)} {supply.Unit}) although {asset.Asset} ran {N(asset.RunningPercent)} % of the preview; a running exchange always has a supply/return difference.",
                    "Give the running branch a realistic difference between supply and return (for example the design delta-T), and let them converge only when the asset is not running.", "engine")
                { OwnerStage = DesignStages.Signals.Id });
                if (findings.Count >= MaxFindingsPerCheck) return findings;
            }
        }
        return findings;
    }

    [GeneratedRegex(@"\b(pue|power usage effectiveness)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex PueWords();
    [GeneratedRegex(@"\b(oee|yield|availability|utili[sz]ation)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex PercentWords();
    [GeneratedRegex(@"^(?<kind>rated|capacity|nameplate)_?(?<unit>[A-Za-z0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex NameplateName();
    [GeneratedRegex(@"supply", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex SupplyWord();
}
