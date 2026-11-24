using System.Globalization;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Interview.Design;

/// <summary>
/// One deterministic change the pipeline made to a tag after the preview showed it leaving
/// its declared range by a small margin (<see cref="DesignRangeRepair"/>).
/// </summary>
/// <param name="Kind"><c>widened</c> (the range moved to the observed values) or <c>clamped</c> (the formula now stops at a physical limit; the range may also have moved).</param>
/// <param name="Index">The tag's index in <c>signals</c> (the path is <c>$.signals[Index]</c>).</param>
/// <param name="FromFormula">The formula before a clamp, or null when only the range changed.</param>
public sealed record DesignRangeFix(string Tag, int Index, string Kind, double FromMinimum, double FromMaximum, double ToMinimum, double ToMaximum,
    double ObservedMinimum, double ObservedMaximum, string? FromFormula, string? ToFormula, string Reason)
{
    public const string Widened = "widened", Clamped = "clamped";
    public string Path => FormattableString.Invariant($"$.signals[{Index}]");

    public JsonObject ToJson() => new()
    {
        ["tag"] = Tag, ["path"] = Path, ["kind"] = Kind,
        ["fromRange"] = new JsonArray(FromMinimum, FromMaximum), ["toRange"] = new JsonArray(ToMinimum, ToMaximum),
        ["observed"] = new JsonArray(Math.Round(ObservedMinimum, 4), Math.Round(ObservedMaximum, 4)),
        ["fromFormula"] = FromFormula, ["toFormula"] = ToFormula, ["reason"] = Reason
    };
}

/// <summary>
/// Repairs small range excursions in code instead of sending them back to the model
/// (hardening between phases 9 and 10). Six live designs ended their second review with
/// tags just outside their ranges: noise on a tag that rests at 0, a story offset that
/// carries a temperature a few degrees under the declared minimum. Prompt guidance did not
/// stop it, and every revision round cost two to three stage calls and a review.
///
/// The rule, per tag the preview reports out of range (numbers only):
/// <list type="bullet">
/// <item>A side is repairable when the observed value passed that bound by at most
/// <see cref="MaxExcursionShare"/> of the declared span. A larger excursion is a real
/// modelling error (a formula that gives 0 while the range starts at 1480, a story offset
/// several times the tag's normal swing) and stays a blocking finding for the model.</item>
/// <item>Physical limits stay physical: a range whose minimum is at or above 0 is never
/// widened below 0 (no negative flow, current, speed or level; degC and degF are the
/// exception, they can be negative), and a <c>%</c> tag is never widened past 0-100.</item>
/// <item>Within those limits the range is widened to the observed extremes plus
/// <see cref="MarginShare"/> of the span, rounded outward to a round step: a range is the
/// instrument's span, and the tag's values do not change.</item>
/// <item>When the observed value passed a physical limit (noise around 0 at idle, a valve
/// at 100 % plus noise), the formula is clamped at that limit instead, with the signal's
/// noise moved inside the clamp so it cannot carry the value past it again. The published
/// value at the limit is what a real instrument reports (a flow meter's low-flow cutoff, a
/// valve fully open).</item>
/// </list>
/// The caller re-runs the preview on the repaired design and keeps a fix only when its tag
/// is then inside its range (a story offset or a symptom, which act after the formula, can
/// still carry it out: that stays a finding for the stories or signals stage). Every kept
/// fix is stored as an <c>amended</c> signals stage row and listed in the review input.
/// </summary>
public static class DesignRangeRepair
{
    /// <summary>Largest excursion past a bound, as a share of the declared span, that code repairs.</summary>
    public const double MaxExcursionShare = 0.15;
    /// <summary>Head-room added beyond the observed extreme when a range is widened, as a share of the declared span.</summary>
    public const double MarginShare = 0.02;

    /// <summary>The fixes for the preview's out-of-range tags that pass the rule above; the others are left to the findings.</summary>
    public static IReadOnlyList<DesignRangeFix> Plan(PlantDesign design, DesignPreviewReport preview, JsonArray signalsJson)
    {
        var fixes = new List<DesignRangeFix>();
        var signals = design.Signals.ToList();
        foreach (var tag in preview.OutOfRange)
        {
            int index = signals.FindIndex(s => s.Tag == tag.Tag);
            if (index < 0 || index >= signalsJson.Count || signalsJson[index] is not JsonObject json) continue;
            if (tag.RawMinimum is not { } low || tag.RawMaximum is not { } high || !double.IsFinite(low) || !double.IsFinite(high)) continue;
            if (Fix(signals[index], index, json, low, high) is { } fix) fixes.Add(fix);
        }
        return fixes;
    }

    private static DesignRangeFix? Fix(DesignSignal signal, int index, JsonObject json, double low, double high)
    {
        double min = signal.Minimum, max = signal.Maximum, span = max - min;
        if (!(span > 0)) return null;
        double below = Math.Max(0, min - low), above = Math.Max(0, high - max);
        if (below > MaxExcursionShare * span || above > MaxExcursionShare * span) return null;

        bool percent = IsPercent(signal.Unit);
        // A declared bound already outside the physical limits is the designer's choice: the limit moves with it.
        double floor = Math.Min(min, percent || (min >= 0 && !CanBeNegative(signal.Unit)) ? 0 : double.NegativeInfinity);
        double ceiling = Math.Max(max, percent ? 100 : double.PositiveInfinity);
        double step = RoundStep(span * 0.05);
        double margin = MarginShare * span;
        double toMin = below > 0 ? Math.Max(floor, Math.Floor((low - margin) / step) * step) : min;
        double toMax = above > 0 ? Math.Min(ceiling, Math.Ceiling((high + margin) / step) * step) : max;
        double? clampLow = low < floor ? floor : null;
        double? clampHigh = high > ceiling ? ceiling : null;

        string unit = signal.Unit.Length == 0 ? "" : " " + signal.Unit;
        string side = below > 0 && above > 0 ? "both bounds" : below > 0 ? "its minimum" : "its maximum";
        string observed = FormattableString.Invariant($"observed {N(low)} to {N(high)}{unit} against the declared range [{N(min)}, {N(max)}]");
        if (clampLow is null && clampHigh is null)
            return new DesignRangeFix(signal.Tag, index, DesignRangeFix.Widened, min, max, toMin, toMax, low, high, null, null,
                FormattableString.Invariant($"The preview {observed}: {side} was passed by at most {Share(Math.Max(below, above), span)} of the span. A range is the instrument's span, so it was widened to [{N(toMin)}, {N(toMax)}]; the tag's values are unchanged."));

        // Past a physical limit: clamp in the formula, with the noise inside the clamp.
        string formula = FormulaText(json["formula"]);
        if (formula.Length == 0) return null;
        string inner = $"({formula})";
        if (signal.Noise is { Amount: > 0 } noise)
            inner += noise.Kind == NoiseKind.Gaussian ? FormattableString.Invariant($" + noise({N(noise.Amount)})") : FormattableString.Invariant($" + uniform({N(-noise.Amount)}, {N(noise.Amount)})");
        string clamped = (clampLow, clampHigh) switch
        {
            ({ } lo, { } hi) => FormattableString.Invariant($"clamp({inner}, {N(lo)}, {N(hi)})"),
            ({ } lo, null) => FormattableString.Invariant($"max({inner}, {N(lo)})"),
            (null, { } hi) => FormattableString.Invariant($"min({inner}, {N(hi)})"),
            _ => inner
        };
        if (clamped.Length > DesignLoader.MaximumFormulaLength) return null;
        string limit = (clampLow, clampHigh) switch
        {
            ({ } lo, { } hi) => FormattableString.Invariant($"{N(lo)} and {N(hi)}"),
            ({ } lo, null) => N(lo),
            (_, { } hi) => N(hi),
            _ => ""
        };
        return new DesignRangeFix(signal.Tag, index, DesignRangeFix.Clamped, min, max, toMin, toMax, low, high, formula, clamped,
            FormattableString.Invariant($"The preview {observed}: the value passed the physical limit {limit}{unit} by at most {Share(Math.Max(below, above), span)} of the span (noise or a small offset at rest or at full scale). The formula now stops at that limit, with the signal's noise moved inside it, as a real instrument reads; the range is [{N(toMin)}, {N(toMax)}]."));
    }

    /// <summary>A copy of the signals stage output with the fixes applied (ranges, and for a clamp the formula without the separate noise).</summary>
    public static JsonObject Apply(JsonObject signalsStage, IEnumerable<DesignRangeFix> fixes)
    {
        var copy = signalsStage.DeepClone().AsObject();
        if (copy["signals"] is not JsonArray signals) return copy;
        foreach (var fix in fixes)
        {
            if (fix.Index >= signals.Count || signals[fix.Index] is not JsonObject signal) continue;
            signal["range"] = new JsonArray(fix.ToMinimum, fix.ToMaximum);
            if (fix.ToFormula is not null)
            {
                signal["formula"] = fix.ToFormula;
                signal.Remove("noise");
            }
        }
        return copy;
    }

    internal static bool IsPercent(string unit) => unit == "%" || unit.Equals("percent", StringComparison.OrdinalIgnoreCase);

    /// <summary>Units whose values are signed by nature even when the designer's range starts at or above 0.</summary>
    internal static bool CanBeNegative(string unit) => unit is "degC" or "degF" or "°C" or "°F";

    private static string FormulaText(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<string>(out var text) ? text.Trim()
        : value.TryGetValue<double>(out var number) ? N(number) : ""
        : "";

    /// <summary>1, 2 or 5 times a power of ten, at or near <paramref name="value"/>.</summary>
    internal static double RoundStep(double value)
    {
        if (!(value > 0) || !double.IsFinite(value)) return 1;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double ratio = value / magnitude;
        return magnitude * (ratio < 1.5 ? 1 : ratio < 3.5 ? 2 : ratio < 7.5 ? 5 : 10);
    }

    private static string Share(double excursion, double span) => (excursion / span).ToString("0.#%", CultureInfo.InvariantCulture);
    private static string N(double value) => Math.Round(value, 6).ToString("0.######", CultureInfo.InvariantCulture);
}
