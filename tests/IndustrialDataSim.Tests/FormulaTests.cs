using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Formula;
using static IndustrialDataSim.Tests.FormulaTestSupport;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 3.0 formula language (Phase 2): grammar and precedence, every function, units,
/// type and reference errors, cycles, budgets, determinism and state, and the loader
/// hook that compiles every formula of a design.
/// </summary>
public class FormulaTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-23T18:00:00Z");
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..");
    private static readonly string SteelPath = Path.Combine(Root, "examples", "designs", "steel-melt-cast-roll.json");

    private static FormulaExpectation Number(string? unit = null) => FormulaExpectation.NumberIn(unit, "the test field");

    private static double Evaluate(string text, FakeFormulaContext? context = null, IFormulaScope? scope = null, FormulaExpectation? expected = null)
    {
        var result = Compiled(text, scope, expected).Evaluate(context ?? new FakeFormulaContext());
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(FormulaValueKind.Number, result.Value.Kind);
        return result.Value.Number;
    }

    private static FormulaValue Value(string text, FakeFormulaContext? context = null, IFormulaScope? scope = null, FormulaExpectation? expected = null)
    {
        var result = Compiled(text, scope, expected).Evaluate(context ?? new FakeFormulaContext());
        Assert.True(result.Succeeded, result.ErrorMessage);
        return result.Value;
    }

    // ------------------------------------------------------------------ grammar

    [Theory]
    [InlineData("1 + 2 * 3", 7)]
    [InlineData("(1 + 2) * 3", 9)]
    [InlineData("-2 * 3", -6)]
    [InlineData("- -2", 2)]
    [InlineData("10 - 4 - 3", 3)]
    [InlineData("12 / 4 / 3", 1)]
    [InlineData("10 % 4", 2)]
    [InlineData("-7 % 3", 2)]
    [InlineData("1.5e3", 1500)]
    [InlineData("1E-05 * 1e5", 1)]
    [InlineData("2 > 1 ? 10 : 20", 10)]
    [InlineData("1 > 2 ? 10 : 2 > 1 ? 20 : 30", 20)]
    [InlineData("if(true, 1, 2) + if(false, 1, 2)", 3)]
    [InlineData("1 + 1 else 5", 2)]
    [InlineData("1 / 0 else 5", 5)]
    public void ArithmeticAndPrecedence(string text, double expected) => Assert.Equal(expected, Evaluate(text, expected: Number()), 9);

    [Theory]
    [InlineData("true or false and false", true)]
    [InlineData("(true or false) and false", false)]
    [InlineData("not 1 > 2", true)]
    [InlineData("not true or true", true)]
    [InlineData("1 < 2 and 2 <= 2 and 3 > 2 and 3 >= 3 and 1 == 1 and 1 != 2", true)]
    [InlineData("'a' == \"a\"", true)]
    [InlineData("'it\\'s' == \"it's\"", true)]
    [InlineData("'H' + '1' == 'H1'", true)]
    [InlineData("false and 1 / 0 > 1", true == false)]
    [InlineData("true or 1 / 0 > 1", true)]
    public void LogicAndText(string text, bool expected) => Assert.Equal(expected, Value(text, expected: FormulaExpectation.Condition("a test")).Boolean);

    [Theory]
    [InlineData("55m", 55)]
    [InlineData("5m30s", 5.5)]
    [InlineData("1d12h", 2160)]
    [InlineData("1.5h", 90)]
    [InlineData("90", 90)]
    [InlineData("2 [h] + 30m", 150)]
    [InlineData("3600 [s]", 60)]
    public void DurationsBecomeMinutesInDurationFields(string text, double minutes) =>
        Assert.Equal(minutes, Evaluate(text, expected: FormulaExpectation.DurationOf("a test duration")), 9);

    [Theory]
    [InlineData("1 +", "design.formula.syntax", 4)]
    [InlineData("(1 + 2", "design.formula.syntax", 7)]
    [InlineData("1 = 2", "design.formula.syntax", 3)]
    [InlineData("2mm", "design.formula.syntax", 3)]
    [InlineData("1 < 2 < 3", "design.formula.syntax", 7)]
    [InlineData("'abc", "design.formula.syntax", 1)]
    [InlineData("1 2", "design.formula.syntax", 3)]
    [InlineData("max(1,)", "design.formula.syntax", 7)]
    [InlineData("1 ^ 2", "design.formula.syntax", 3)]
    [InlineData("a && b", "design.formula.syntax", 3)]
    [InlineData("1 + 2)", "design.formula.syntax", 6)]
    [InlineData("[degC]", "design.formula.syntax", 1)]
    [InlineData("55m [min]", "design.formula.syntax", 5)]
    [InlineData("5m30", "design.formula.syntax", 5)]
    [InlineData("1e999", "design.formula.syntax", 1)]
    [InlineData("1 [degC", "design.formula.syntax", 3)]
    [InlineData("self.", "design.formula.syntax", 6)]
    [InlineData("", "design.formula.syntax", 1)]
    public void SyntaxErrorsHaveCodeAndColumn(string text, string code, int column)
    {
        var error = Failure(text, expected: Number());
        Assert.Equal(code, error.Code);
        Assert.Equal(column, error.Column);
        Assert.Equal("$.test", error.Path);
        Assert.StartsWith(FormattableString.Invariant($"Column {column}: "), error.ToValidationError().Message);
        Assert.Equal(column, error.ToValidationError().Column);
    }

    [Theory]
    [InlineData("(1 else 2) + 3", 4)]
    [InlineData("max(1 else 2, 3)", 7)]
    [InlineData("1 else 2 else 3", 10)]
    public void ElseInsideAFormulaSaysItGoesOnceAtTheEnd(string text, int column)
    {
        // Live design runs wrote a fallback per term; the message must say exactly where else goes.
        var error = Failure(text, expected: Number());
        Assert.Equal(("design.formula.syntax", column), (error.Code, error.Column));
        Assert.Contains("only once, at the very end of the whole formula", error.ToValidationError().Message);
        Assert.Equal(3, Evaluate("1 + 2 else 9", expected: Number()), 9); // a final else is fine
    }

    // ------------------------------------------------------------------ functions

    [Theory]
    [InlineData("min(3, 1, 2)", 1)]
    [InlineData("max(3, 1, 2)", 3)]
    [InlineData("clamp(5, 1, 3)", 3)]
    [InlineData("clamp(-5, 1, 3)", 1)]
    [InlineData("abs(-2.5)", 2.5)]
    [InlineData("round(2.5)", 3)]
    [InlineData("round(-2.5)", -3)]
    [InlineData("round(1234.5678, 2)", 1234.57)]
    [InlineData("round(1234, -2)", 1200)]
    [InlineData("floor(2.7)", 2)]
    [InlineData("ceil(2.1)", 3)]
    [InlineData("sqrt(16)", 4)]
    [InlineData("exp(0)", 1)]
    [InlineData("ln(1)", 0)]
    [InlineData("pow(2, 10)", 1024)]
    [InlineData("lerp(10, 20, 0.25)", 12.5)]
    [InlineData("smoothstep(0, 10, 5)", 0.5)]
    [InlineData("smoothstep(0, 10, -1)", 0)]
    [InlineData("smoothstep(0, 10, 11)", 1)]
    [InlineData("between(5, 1, 10) ? 1 : 0", 1)]
    [InlineData("oneOf(3, 1, 2, 3) ? 1 : 0", 1)]
    [InlineData("oneOf('b', 'a', 'c') ? 1 : 0", 0)]
    [InlineData("ramp(0, 100, 20m)", 50)]          // the fake asset has been in its state 10 minutes
    [InlineData("ramp(0, 100, 5m)", 100)]
    [InlineData("step(5m)", 1)]
    [InlineData("step(15m)", 0)]
    [InlineData("minutesInState('melting') / 1 [min]", 10)]
    [InlineData("minutesInState('idle') / 1 [min]", 0)]
    [InlineData("time.minutesInState / 1 [min]", 10)]
    [InlineData("drift(2)", 60)]                   // 30 days since the start
    [InlineData("time.sinceStart / 1 [d]", 30)]
    [InlineData("time.hourOfDay", 12)]
    [InlineData("time.dayOfWeek", 1)]              // November 23, 2026 is a Monday
    [InlineData("cycle(1d, 'sine')", 0)]           // noon UTC is half a day: sin(pi)
    [InlineData("cycle(1d, 'square')", -1)]
    [InlineData("cycle(1d, 'triangle')", 0)]
    [InlineData("cycle(4h, 'triangle')", 0)]       // noon is a whole number of 4h periods
    public void PureFunctions(string text, double expected) => Assert.Equal(expected, Evaluate(text, expected: Number()), 6);

    [Fact]
    public void RandomFunctionsStayInRangeAndAreSeededByBucket()
    {
        var uniform = Compiled("uniform(163, 168)", expected: Number("t"));
        var normal = Compiled("normal(1625, 12)", expected: Number("degC"));
        var lognormal = Compiled("lognormal(95m, 30m)", expected: FormulaExpectation.DurationOf("a repair time"));
        var noise = Compiled("noise(4)", expected: Number("MW"));
        var choice = Compiled("choice('A36', 'SAE 1010', 'X52')", expected: FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text });
        var weighted = Compiled("weighted('minor', 8, 'major', 2, 'critical', 0)", expected: FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text });
        var picks = new HashSet<string>();
        var severities = new Dictionary<string, int>();
        double sum = 0;
        for (int i = 0; i < 2000; i++)
        {
            var context = new FakeFormulaContext { Bucket = i };
            Assert.InRange(uniform.Evaluate(context).Value.Number, 163, 168);
            double tap = normal.Evaluate(context).Value.Number;
            Assert.InRange(tap, 1625 - 12 * 3.47, 1625 + 12 * 3.47);
            sum += tap;
            Assert.True(lognormal.Evaluate(context).Value.Number > 0);
            Assert.InRange(noise.Evaluate(context).Value.Number, -4 * 3.47, 4 * 3.47);
            picks.Add(choice.Evaluate(context).Value.Text!);
            string severity = weighted.Evaluate(context).Value.Text!;
            severities[severity] = severities.GetValueOrDefault(severity) + 1;
        }
        Assert.InRange(sum / 2000, 1623, 1627);
        Assert.Equal(3, picks.Count);
        Assert.False(severities.ContainsKey("critical"));
        Assert.InRange(severities["minor"], 1450, 1750);
        // Same bucket, same draw; another bucket, another draw.
        Assert.Equal(normal.Evaluate(new FakeFormulaContext { Bucket = 7 }).Value, normal.Evaluate(new FakeFormulaContext { Bucket = 7 }).Value);
        Assert.NotEqual(normal.Evaluate(new FakeFormulaContext { Bucket = 7 }).Value, normal.Evaluate(new FakeFormulaContext { Bucket = 8 }).Value);
        // Another seed or instance, another stream.
        Assert.NotEqual(normal.Evaluate(new FakeFormulaContext { Bucket = 7 }).Value, normal.Evaluate(new FakeFormulaContext { Bucket = 7, Seed = 43 }).Value);
        Assert.NotEqual(normal.Evaluate(new FakeFormulaContext { Bucket = 7 }).Value, normal.Evaluate(new FakeFormulaContext { Bucket = 7, Instance = "H000002" }).Value);
    }

    [Fact]
    public void TwoRandomCallsInOneFormulaUseDifferentStreams()
    {
        var formula = Compiled("uniform(0, 1) - uniform(0, 1)", expected: Number());
        Assert.NotEqual(0, formula.Evaluate(new FakeFormulaContext()).Value.Number);
    }

    [Fact]
    public void PreviousReturnsTheValueAtThePreviousEvaluationAndIsStableWithinAnInstant()
    {
        var formula = Compiled("previous(self.state, 'none')", expected: FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text });
        var context = new FakeFormulaContext();
        Assert.Equal("none", formula.Evaluate(context).Value.Text);
        Assert.Equal("none", formula.Evaluate(context).Value.Text); // same instant: same answer
        context.Now = context.Now.AddMinutes(1);
        context.States["EAF1"] = "down";
        Assert.Equal("melting", formula.Evaluate(context).Value.Text);
        context.Now = context.Now.AddMinutes(1);
        Assert.Equal("down", formula.Evaluate(context).Value.Text);
    }

    [Fact]
    public void PreviousOfASignalReadsItsLastPublishedSample()
    {
        var formula = Compiled("previous(signal('Melt.EAF1.TapTempC'), 1620)", expected: Number("degC"));
        Assert.Empty(formula.Signals); // not a same-instant dependency
        var context = new FakeFormulaContext();
        Assert.Equal(1620, formula.Evaluate(context).Value.Number);
        context.PreviousSignals["Melt.EAF1.TapTempC"] = FormulaValue.Of(1633);
        Assert.Equal(1633, formula.Evaluate(context).Value.Number);
    }

    [Fact]
    public void SumLastSumsAFixedWindowAndForgetsOldSamples()
    {
        var formula = Compiled("sumLast(signal('Hall.IT.LoadKW') * 1 [min], 3m)", SiteScope, Number("kWh"));
        var context = new FakeFormulaContext();
        var results = new List<double>();
        for (int minute = 0; minute < 6; minute++)
        {
            context.Now = context.Now.AddMinutes(1);
            context.Signals["Hall.IT.LoadKW"] = FormulaValue.Of(600);
            results.Add(formula.Evaluate(context).Value.Number);
        }
        // 600 kW for one minute is 10 kWh; the 3-minute window holds at most 3 samples.
        Assert.Equal([10, 20, 30, 30, 30, 30], results.Select(r => Math.Round(r, 9)));
    }

    [Fact]
    public void FormatIdAndTextFunctions()
    {
        var scope = EventScope("timer:1d", "change_tickets");
        var text = FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text };
        Assert.Equal("H000123", Value("format('H{0:000000}', 123)", expected: text).Text);
        Assert.Equal("1,234.5 t", Value("format('{0:#,##0.0} {1}', 1234.46, 't')", expected: text).Text);
        Assert.Equal("{x} 2", Value("format('{{x}} {0}', 2)", expected: text).Text);
        var context = new FakeFormulaContext();
        var id = Compiled("id('CHG')", scope, text);
        Assert.Equal("CHG000001", id.Evaluate(context).Value.Text);
        Assert.Equal("CHG000002", id.Evaluate(context).Value.Text);
    }

    [Theory]
    [InlineData("format('{0:D5}', 1)")]
    [InlineData("format('{0,1000000}', 1)")]
    [InlineData("format('{1}', 1)")]
    [InlineData("format('{', 1)")]
    [InlineData("format(self.state, 1)")]
    public void UnsafeFormatPatternsAreRejected(string text) =>
        Assert.Equal("design.formula.type", Failure(text, expected: FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text }).Code);

    [Fact]
    public void ReferencesReadTheContext()
    {
        var context = new FakeFormulaContext();
        context.Operations["EAF1"] = FakeFormulaContext.Running("eaf_heat", "meltdown", 0.4, TimeSpan.FromMinutes(22), 0.5, TimeSpan.FromMinutes(13),
            consumed: new Dictionary<string, double> { ["scrap"] = 165 });
        context.Failures["EAF1"] = new(true, "eaf_arm_hydraulics", 0.75);
        context.WorkOrders["EAF1"] = new(true, true, false);
        context.Stories["f3_bearing"] = new(true, 0.5);
        Assert.Equal(1, Evaluate("op.phase == 'meltdown' and op.active and not op.done ? 1 : 0", context, expected: Number()));
        Assert.Equal(22, Evaluate("op.elapsed", context, expected: FormulaExpectation.DurationOf("x")), 9);
        Assert.Equal(13, Evaluate("op.phaseElapsed", context, expected: FormulaExpectation.DurationOf("x")), 9);
        Assert.Equal(0.9, Evaluate("op.progress + op.phaseProgress", context, expected: Number()), 9);
        Assert.Equal(165, Evaluate("op.consumed('scrap')", context, expected: Number("t")));
        Assert.Equal(0.75, Evaluate("failure.active and failure.id == 'eaf_arm_hydraulics' ? failure.warning : 0", context, expected: Number()));
        Assert.Equal(1, Evaluate("workOrder.open and workOrder.started and not workOrder.completed ? 1 : 0", context, expected: Number()));
        Assert.Equal(0.5, Evaluate("story('f3_bearing').active ? story('f3_bearing').progress : 0", context, expected: Number()));
        Assert.Equal(300, Evaluate("self.tapWeightT * 2", context, expected: Number("t")));
        Assert.Equal(2, Evaluate("asset('CC1').attr('strands')", context, expected: Number()));
        Assert.Equal("Danieli", Value("self.attr('maker')", context, expected: FormulaExpectation.Condition("x") with { Kind = FormulaKind.Text }).Text);
        Assert.Equal(1, Evaluate("self.category == 'running' and asset('LF1').state == 'treating' and self.id == 'EAF1' ? 1 : 0", context, expected: Number()));
        Assert.Equal(225, Evaluate("buffer('ladle_queue').free", context, expected: Number("t")));
        Assert.Equal(0.5, Evaluate("buffer('ladle_queue').fraction", context, expected: Number()));
        Assert.Equal(450, Evaluate("buffer('ladle_queue').capacity", context, expected: Number("t")));
        Assert.Equal(225, Evaluate("buffer('ladle_queue').level", context, expected: Number("t")));
        Assert.Equal(context.Now.AddHours(2), Value("time.now + 2h", context, expected: FormulaExpectation.Column(ColumnType.Timestamp, null, "x")).Timestamp);
        Assert.Equal(120, Evaluate("(time.now + 2h) - time.now", context, expected: FormulaExpectation.DurationOf("x")), 9);
    }

    [Fact]
    public void TablesEventsRowsAndHistory()
    {
        var context = new FakeFormulaContext();
        var rule = EventScope("operation.finished:eaf_heat", "heats");
        context.Event["lot"] = FormulaValue.Of("H000042");
        context.Event["duration"] = FormulaValue.Seconds(TimeSpan.FromMinutes(55));
        context.Event["phaseTime(meltdown)"] = FormulaValue.Seconds(TimeSpan.FromMinutes(26));
        context.Event["consumed(scrap)"] = FormulaValue.Of(165);
        context.Integrals["Melt.EAF1.PowerMW"] = 80; // 80 MW mean
        context.Means["Melt.EAF1.PowerMW"] = 80;
        context.RowValues["strand"] = FormulaValue.Of(1);
        context.LatestValues[("rolling_schedule", "width_mm")] = FormulaValue.Of(1500);
        context.Rows[("customer_orders", "CO000001", "status")] = FormulaValue.Of("open");
        Assert.Equal("H000042", Value("event.lot", context, rule, FormulaExpectation.Column(ColumnType.Text, null, "key")).Text);
        Assert.Equal(55, Evaluate("event.duration", context, rule, FormulaExpectation.Column(ColumnType.Number, "min", "x")), 9);
        Assert.Equal(26, Evaluate("event.phaseTime('meltdown')", context, rule, FormulaExpectation.Column(ColumnType.Number, "min", "x")), 9);
        Assert.Equal(165, Evaluate("event.consumed('scrap')", context, rule, Number("t")));
        Assert.Equal(80 * 55 / 60.0, Evaluate("integral('Melt.EAF1.PowerMW', event.duration)", context, rule, Number("MWh")), 9);
        Assert.Equal(80, Evaluate("mean('Melt.EAF1.PowerMW', 1h)", context, rule, Number("MW")));
        Assert.Equal(2, Evaluate("row.strand + 1", context, rule, FormulaExpectation.Column(ColumnType.Integer, null, "x")));
        Assert.Equal(1.5, Evaluate("latest('rolling_schedule', 'width_mm')", context, rule, Number("m")), 9);
        Assert.Equal(1250, Evaluate("latest('rolling_schedule', 'gauge_mm', 1250)", context, rule, Number("mm")));
        Assert.Equal("open", Value("lookup('customer_orders', 'CO000001', 'status')", context, rule, FormulaExpectation.Column(ColumnType.Text, null, "x")).Text);
        Assert.Equal("none", Value("lookup('customer_orders', 'CO999', 'status', 'none')", context, rule, FormulaExpectation.Column(ColumnType.Text, null, "x")).Text);
        var missing = Compiled("lookup('customer_orders', 'CO999', 'status')", rule, FormulaExpectation.Column(ColumnType.Text, null, "x")).Evaluate(context);
        Assert.Equal(FormulaResult.RuntimeCode, missing.ErrorCode);
        // KPI aggregates (durations come from the context in seconds).
        context.Aggregates[(FormulaAggregate.TimeIn, "CC1")] = TimeSpan.FromHours(18).TotalSeconds;
        context.Aggregates[(FormulaAggregate.Rows, "heats")] = 24;
        context.Aggregates[(FormulaAggregate.Produced, "coil")] = 9300;
        context.Aggregates[(FormulaAggregate.Consumed, "scrap")] = 10000;
        context.Aggregates[(FormulaAggregate.MeanRepair, "EAF1")] = TimeSpan.FromMinutes(95).TotalSeconds;
        Assert.Equal(75, Evaluate("100 * timeIn('CC1', 'running', 24h) / 24h", context, KpiScope, Number("%")), 9);
        Assert.Equal(24, Evaluate("rows('heats', 24h)", context, KpiScope, Number("heats")));
        Assert.Equal(93, Evaluate("100 * produced('coil', 7d) / consumed('scrap', 7d)", context, KpiScope, Number("%")), 9);
        Assert.Equal(95, Evaluate("meanRepair('EAF1', 30d)", context, KpiScope, Number("min")), 9);
        Assert.Equal(-1, Evaluate("meanRepair('CC1', 30d) else -1 [min]", context, KpiScope, Number("min")));
    }

    // ------------------------------------------------------------------ units

    [Theory]
    [InlineData("1 [km] + 500 [m]", "km", 1.5)]
    [InlineData("1620 [degC]", "degF", 2948)]
    [InlineData("212 [degF]", "degC", 100)]
    [InlineData("0 [degC]", "K", 273.15)]
    [InlineData("2 [degC*min/m] * 1.5 [m/min]", "degC", 3)]
    [InlineData("1 [MW] * 2 [h]", "MWh", 2)]
    [InlineData("1 [MW] * 2 [h]", "kWh", 2000)]
    [InlineData("100 [kPa]", "bar", 1)]
    [InlineData("14.503773773 [psi]", "bar", 1)]
    [InlineData("60 [rpm]", "Hz", 1)]
    [InlineData("1 [m3/h]", "L/min", 1000.0 / 60)]
    [InlineData("1 [gpm]", "gal/min", 1)]
    [InlineData("2 [g/L]", "mg/mL", 2)]
    [InlineData("3e6 [cells/mL]", "cells/L", 3e9)]
    [InlineData("50 [%] * 10 [t]", "t", 5)]
    [InlineData("20 [t] / 10 [t]", "%", 2)]
    [InlineData("100 * 12h / 24h", "%", 50)]
    [InlineData("1 [kg] / 1 [t]", "%", 0.001)]
    [InlineData("165", "bar", 165)]
    [InlineData("10 [Nm3] / 2 [h]", "Nm3/min", 5.0 / 60)]
    [InlineData("12 [heats]", "heats", 12)]
    [InlineData("sqrt(16 [m2])", "m", 4)]
    [InlineData("sqrt(100 [ft2])", "ft", 10)]
    [InlineData("sqrt(4 [m^2])", "m", 2)]
    [InlineData("pow(2 [m], 2)", "m2", 4)]
    [InlineData("max(1 [t], 500 [kg], 2)", "t", 2)]
    [InlineData("0.5 * signal('Melt.EAF1.PowerMW')", "kW", 50000)]
    public void UnitsConvertWithinADimension(string text, string unit, double expected)
    {
        var context = new FakeFormulaContext();
        context.Signals["Melt.EAF1.PowerMW"] = FormulaValue.Of(100);
        Assert.Equal(expected, Evaluate(text, context, expected: Number(unit)), 6);
    }

    [Theory]
    [InlineData("1620 [degC] + 5 [bar]", "", 1, 13)]
    [InlineData("signal('Melt.EAF1.PowerMW') * 0.62", "kA", 1, 1)]
    [InlineData("20 [t] / 10 [t]", "MW", 1, 1)]
    [InlineData("1 [stone]", "", 1, 3)]
    [InlineData("op.elapsed > 20", "", 0, 14)]
    [InlineData("5 [t]", "", 2, 1)]
    [InlineData("exp(2 [bar])", "", 1, 5)]
    [InlineData("sqrt(2 [m])", "", 1, 6)]
    [InlineData("sqrt(2 [m3])", "", 1, 6)]
    [InlineData("pow(2 [m], 1.5)", "", 1, 12)]
    [InlineData("signal('Melt.EAF1.PowerMW') > 5 [bar]", "", 0, 29)]
    public void UnitMismatchesAreErrors(string text, string unit, int expectation, int column)
    {
        var expected = expectation switch
        {
            0 => FormulaExpectation.Condition("a test condition"),
            2 => FormulaExpectation.DurationOf("a test duration"),
            _ => Number(unit)
        };
        var error = Failure(text, AssetScope("EAF1"), expected);
        Assert.Equal("design.formula.unit", error.Code);
        Assert.Equal(column, error.Column);
    }

    [Fact]
    public void UnitMessagesNameBothQuantities()
    {
        var error = Failure("1620 [degC] + 5 [bar]", expected: Number());
        Assert.Contains("temperature (degC)", error.Message);
        Assert.Contains("pressure (bar)", error.Message);
        var duration = Failure("op.elapsed > 20", expected: FormulaExpectation.Condition("x"));
        Assert.Contains("20m", duration.Message);
    }

    // ------------------------------------------------------------------ types

    [Theory]
    [InlineData("'a' + 1", 0)]
    [InlineData("1 and true", 0)]
    [InlineData("self.state > 'idle'", 0)]
    [InlineData("1.5", 1)]
    [InlineData("uniform(1, 3)", 1)]
    [InlineData("12", 2)]
    [InlineData("'x'", 3)]
    [InlineData("if(1, 2, 3)", 3)]
    [InlineData("true ? 1 : 'a'", 3)]
    [InlineData("max(1)", 3)]
    [InlineData("time.now + 2", 3)]
    [InlineData("not 1", 3)]
    [InlineData("-'a'", 3)]
    [InlineData("signal(self.state)", 3)]
    [InlineData("round(1.5, 0.5)", 3)]
    [InlineData("cycle(1d, 'saw')", 3)]
    [InlineData("sumLast(1, 2d)", 3)]
    [InlineData("event.lot", 3)]
    public void TypeErrors(string text, int expectation)
    {
        var expected = expectation switch
        {
            1 => FormulaExpectation.Column(ColumnType.Integer, null, "an integer column"),
            2 => FormulaExpectation.Column(ColumnType.Text, null, "a text column"),
            3 => Number(),
            _ => FormulaExpectation.Condition("a test condition")
        };
        var result = Compile(text, AssetScope("EAF1"), expected);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors[0].Code, new[] { "design.formula.type", "design.formula.unknown_reference" });
    }

    [Fact]
    public void IntegerFieldsAcceptIntegerArithmetic()
    {
        var integer = FormulaExpectation.Column(ColumnType.Integer, null, "strand");
        var rule = EventScope("lot.created:slab", "heats");
        Assert.True(Compile("1 + event.sequence % 2", rule, integer).Succeeded);
        Assert.True(Compile("round(uniform(1, 3))", rule, integer).Succeeded);
        Assert.False(Compile("event.sequence / 2", rule, integer).Succeeded);
    }

    // ------------------------------------------------------------------ references

    [Theory]
    [InlineData("signal('Melt.EAF1.PowerMV')", "Melt.EAF1.PowerMW", 8)]
    [InlineData("self.stat == 'idle'", "state", 6)]
    [InlineData("nomral(1, 2)", "normal", 1)]
    [InlineData("now", "time.now", 1)]
    [InlineData("phase == 'tap'", "op.phase", 1)]
    [InlineData("self.state == 'runing'", "\"melting\"", 15)]
    [InlineData("op.phase == 'meltdwon'", "\"meltdown\"", 13)]
    [InlineData("asset('EAF2').state == 'idle'", "EAF1", 7)]
    [InlineData("buffer('ladle_que').level", "ladle_queue", 8)]
    [InlineData("story('f3_baring').active", "f3_bearing", 7)]
    [InlineData("latest('rolling_schedule', 'widht_mm')", "width_mm", 28)]
    [InlineData("lookup('rolling_shedule', 'R1', 'grade')", "rolling_schedule", 8)]
    [InlineData("minutesInState('hold') > 0", "melting", 16)]
    [InlineData("op.consumed('lime')", "scrap", 13)]
    [InlineData("time.hourofday", "hourOfDay", 6)]
    [InlineData("pick(1, 2)", "choice", 1)]
    public void UnknownReferencesSuggestTheClosestName(string text, string suggestion, int column)
    {
        var error = Failure(text, AssetScope("EAF1"), Number());
        Assert.Equal("design.formula.unknown_reference", error.Code);
        Assert.Equal(column, error.Column);
        Assert.Contains(suggestion, error.Message);
    }

    [Theory]
    [InlineData("event.lot", "a site signal formula")]
    [InlineData("row.status", "a site signal formula")]
    [InlineData("self.state", "a site signal formula")]
    [InlineData("op.phase", "a site signal formula")]
    [InlineData("id('X')", "a site signal formula")]
    [InlineData("mean('Hall.IT.LoadKW', 1h)", "a site signal formula")]
    [InlineData("rows('heats', 1d)", "a site signal formula")]
    public void ContextReferencesAreOnlyAvailableWhereTheyMeanSomething(string text, string where)
    {
        var error = Failure(text, SiteScope, FormulaExpectation.NumberIn(null, "x") with { Kind = null });
        Assert.Equal("design.formula.unknown_reference", error.Code);
        Assert.Contains(where, error.Message);
    }

    [Fact]
    public void EventFieldsDependOnTheEventFamily()
    {
        Assert.True(Compile("event.sequence + 1", EventScope("lot.created:slab", "heats"), Number()).Succeeded);
        var error = Failure("event.sequence", EventScope("operation.finished:eaf_heat", "heats"), Number());
        Assert.Contains("inputLot", error.Message);
        Assert.Equal("design.formula.unknown_reference", Failure("event.consumed('slab')", EventScope("operation.finished:eaf_heat", "heats"), Number()).Code);
        Assert.Equal("design.formula.unknown_reference", Failure("event.result('Mn')", EventScope("quality.result:br_ph"), Number("pH")).Code);
        Assert.True(Compile("event.result('pH')", EventScope("quality.result:br_ph"), Number("pH")).Succeeded);
        Assert.Equal("design.formula.type", Failure("lookup('batches_by_number', 'B1', 'grade')", EventScope("quality.result:br_ph"), FormulaExpectation.Column(ColumnType.Text, null, "x")).Code);
    }

    [Fact]
    public void ManyErrorsInOneFormulaAreReportedTogetherButBounded()
    {
        var result = Compile(string.Join(" + ", Enumerable.Range(0, 12).Select(i => $"signal('Nope{i}.Tag')")), AssetScope("EAF1"), Number());
        Assert.Equal(FormulaBinder_MaximumDiagnostics, result.Errors.Count);
        Assert.All(result.Errors, e => Assert.Equal("design.formula.unknown_reference", e.Code));
    }

    private const int FormulaBinder_MaximumDiagnostics = 8;

    [Fact]
    public void MessagesNeverEchoTheMisspelledInput()
    {
        var error = Failure("signal('Secret.Token.Value99')", AssetScope("EAF1"), Number());
        Assert.DoesNotContain("Secret", error.Message);
        var name = Failure("password123 + 1", AssetScope("EAF1"), Number());
        Assert.DoesNotContain("password", name.Message);
    }

    // ------------------------------------------------------------------ budgets

    [Fact]
    public void BudgetsAreEnforced()
    {
        // 600 parts in 1201 characters: too many nodes.
        Assert.Equal("design.formula.budget", Failure("1" + string.Concat(Enumerable.Repeat("+1", 600)), expected: Number()).Code);
        // 30 additions: within the node budget but 30 levels deep.
        Assert.Equal("design.formula.budget", Failure("1" + string.Concat(Enumerable.Repeat("+1", 30)), expected: Number()).Code);
        Assert.Equal("design.formula.budget", Failure(new string('1', 2001), expected: Number()).Code);
        Assert.Equal("design.formula.budget", Failure(new string('(', 30) + "1" + new string(')', 30), expected: Number()).Code);
        Assert.Equal("design.formula.budget", Failure(string.Join(" + ", Enumerable.Repeat("abs(1)", 65)), expected: Number()).Code);
        Assert.Equal("design.formula.budget", Failure(string.Concat(Enumerable.Repeat("-", 40)) + "1", expected: Number()).Code);
        Assert.Equal("design.formula.budget", Failure(string.Concat(Enumerable.Repeat("not ", 40)) + "true", expected: FormulaExpectation.Condition("x")).Code);
        // Inside the limits: 20 levels and 60 calls are fine.
        Assert.True(Compile(new string('(', 20) + "1" + new string(')', 20), expected: Number()).Succeeded);
        Assert.True(Compile("max(" + string.Join(", ", Enumerable.Repeat("abs(1)", 15)) + ")", expected: Number()).Succeeded);
    }

    // ------------------------------------------------------------------ run time

    [Fact]
    public void RuntimeErrorsAreValuesWithACodeAndTheFallbackIsUsed()
    {
        var context = new FakeFormulaContext();
        context.Signals["Hall.IT.LoadKW"] = FormulaValue.Of(0);
        var divide = Compiled("100 [kW] / signal('Hall.IT.LoadKW')", SiteScope, Number());
        var result = divide.Evaluate(context);
        Assert.False(result.Succeeded);
        Assert.Equal("design.formula.runtime", result.ErrorCode);
        Assert.Contains("division by zero", result.ErrorMessage);
        Assert.StartsWith("$.test", result.ErrorMessage);
        Assert.Equal(7, Compiled("100 [kW] / signal('Hall.IT.LoadKW') else 7", SiteScope, Number()).Evaluate(context).Value.Number);
        // A guarded division never fails: the branch not chosen is discarded.
        Assert.Equal(0, Compiled("signal('Hall.IT.LoadKW') > 0 [kW] ? 100 [kW] / signal('Hall.IT.LoadKW') : 0", SiteScope, Number()).Evaluate(context).Value.Number);
        Assert.False(Compiled("ln(0)", SiteScope, Number()).Evaluate(context).Succeeded);
        Assert.False(Compiled("sqrt(-1)", SiteScope, Number()).Evaluate(context).Succeeded);
        Assert.False(Compiled("pow(10, 400)", SiteScope, Number()).Evaluate(context).Succeeded);
        Assert.False(Compiled("uniform(2, 1)", SiteScope, Number()).Evaluate(context).Succeeded);
        Assert.False(Compiled("5 % 0", SiteScope, Number()).Evaluate(context).Succeeded);
        Assert.False(Compiled("weighted('a', 0, 'b', 0) == 'a'", SiteScope, FormulaExpectation.Condition("x")).Evaluate(context).Succeeded);
        Assert.False(Compiled("time.now + 4000000d > time.now", SiteScope, FormulaExpectation.Condition("x")).Evaluate(context).Succeeded);
    }

    [Fact]
    public void WrongKindFromTheContextIsARuntimeErrorNotAnException()
    {
        var context = new FakeFormulaContext();
        context.Signals["Melt.EAF1.PowerMW"] = FormulaValue.Of("ninety");
        var result = Compiled("signal('Melt.EAF1.PowerMW') + 1", expected: Number("MW")).Evaluate(context);
        Assert.Equal("design.formula.runtime", result.ErrorCode);
    }

    // ------------------------------------------------------------------ determinism

    [Fact]
    public void SameInputsGiveTheSameValuesInAnyEvaluationOrder()
    {
        string[] formulas =
        [
            "normal(1625, 12)", "noise(4) + 98", "uniform(163, 168)", "choice(1, 2, 3)", "previous(uniform(0, 1), 0)",
            "sumLast(uniform(0, 10), 10m)", "lognormal(95, 30)", "weighted(1, 3, 2, 1)",
        ];
        var compiled = formulas.Select((f, i) => FormulaCompiler.Compile(f, $"$.f[{i}]", $"f{i}", AssetScope("EAF1"), Number()).Formula!).ToList();
        List<double> Run(IEnumerable<int> order)
        {
            var context = new FakeFormulaContext();
            var values = new double[compiled.Count];
            for (int minute = 0; minute < 30; minute++)
            {
                context.Now = context.Now.AddMinutes(1);
                foreach (int i in order) values[i] += compiled[i].Evaluate(context).Value.Number;
            }
            return values.ToList();
        }
        var forward = Run(Enumerable.Range(0, formulas.Length));
        var backward = Run(Enumerable.Range(0, formulas.Length).Reverse());
        var shuffled = Run([3, 7, 0, 5, 1, 6, 2, 4]);
        Assert.Equal(forward, backward);
        Assert.Equal(forward, shuffled);
    }

    [Fact]
    public void StateSnapshotAndRestoreContinueExactly()
    {
        var formula = Compiled("sumLast(uniform(0, 10), 10m) + previous(uniform(0, 1), 0)", expected: Number());
        var straight = new FakeFormulaContext();
        var values = new List<double>();
        for (int minute = 0; minute < 40; minute++)
        {
            straight.Now = straight.Now.AddMinutes(1);
            values.Add(formula.Evaluate(straight).Value.Number);
        }
        var first = new FakeFormulaContext();
        var resumed = new List<double>();
        for (int minute = 0; minute < 20; minute++)
        {
            first.Now = first.Now.AddMinutes(1);
            resumed.Add(formula.Evaluate(first).Value.Number);
        }
        // Save through JSON, as an engine snapshot would, and continue in a new context.
        string snapshot = JsonSerializer.Serialize(first.State.Snapshot());
        var second = new FakeFormulaContext { Now = first.Now };
        second.State.Restore(JsonSerializer.Deserialize<List<FormulaStateEntry>>(snapshot)!);
        for (int minute = 20; minute < 40; minute++)
        {
            second.Now = second.Now.AddMinutes(1);
            resumed.Add(formula.Evaluate(second).Value.Number);
        }
        Assert.Equal(values, resumed);
        Assert.Equal(2, second.State.Count);
    }

    // ------------------------------------------------------------------ the loader hook

    private static JsonObject Steel() => JsonNode.Parse(File.ReadAllText(SteelPath))!.AsObject();

    private static DesignLoadResult Load(JsonObject design) => DesignLoader.Load(design.ToJsonString(), Anchor);

    private static int CountFormulaFields(PlantDesign design) =>
        design.Assets.Sum(a => a.Transitions.Sum(t => (t.When is null ? 0 : 1) + (t.After is null ? 0 : 1)))
        + design.Operations.Sum(o => o.Consumes.Count + o.Produces.Count + o.Phases.Count + 1 + (o.LotSize is null ? 0 : 1) + (o.Orders?.Changeover is null ? 0 : 1))
        + design.Demand.Sum(d => 1 + (d.Due is null ? 0 : 1) + d.Fields.Count)
        + design.Failures.Sum(f => 1 + f.Symptoms.Count)
        + design.Rules.Sum(r => 1 + r.Set.Count + (r.When is null ? 0 : 1))
        + design.Signals.Count
        + design.Quality.Sum(q => q.Parameters.Count + (q.OnFail is null ? 0 : 1))
        + design.Kpis.Count
        + design.Maintenance.Preventive.Count;

    [Fact]
    public void SteelFixtureCompilesEveryFormulaWithNoErrors()
    {
        var result = Load(Steel());
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        var design = result.Design!;
        Assert.NotNull(design.Formulas);
        Assert.Equal(CountFormulaFields(design), design.Formulas!.ByPath.Count);
        Assert.Equal(design.Signals.Count, design.Formulas.SignalOrder.Count);
        // Dependencies come first: the electrode current reads the power.
        var order = design.Formulas.SignalOrder.ToList();
        Assert.True(order.IndexOf("Melt.EAF1.PowerMW") < order.IndexOf("Melt.EAF1.ElectrodeCurrentKA"));
        Assert.True(order.IndexOf("Roll.RHF1.Zone5TempC") < order.IndexOf("Roll.RHF1.DischargeTempC"));
        Assert.Equal("signal:Melt.EAF1.TapTempC", design.Formulas.Get(design.Signals.Single(s => s.Tag == "Melt.EAF1.TapTempC").Formula).Identity);
    }

    /// <summary>One broken formula of the fixture, the expected code, path and column.</summary>
    public static TheoryData<string, string, string, string, int> BrokenFixtureFormulas => new()
    {
        // label, signal tag (or JSON pointer), new formula, code, column
        { "syntax", "Roll.FM1.SpeedMps", "self.category == 'running' ? 9.5 : (0", "design.formula.syntax", 38 },
        { "unit", "Roll.RHF1.Zone5TempC", "1265 [degC] + 2 [bar]", "design.formula.unit", 13 },
        { "unknown signal", "Roll.RHF1.DischargeTempC", "signal('Roll.RHF1.Zone6TempC') - 25", "design.formula.unknown_reference", 8 },
        { "budget", "Roll.FM1.FinishTempC", new string('(', 30) + "870" + new string(')', 30), "design.formula.budget", 25 },
        { "type", "Roll.FM1.State", "42", "design.formula.type", 1 },
    };

    [Theory]
    [MemberData(nameof(BrokenFixtureFormulas))]
    public void BrokenFixtureFormulasReportCodePathAndColumn(string label, string tag, string formula, string code, int column)
    {
        var design = Steel();
        var signals = design["signals"]!.AsArray();
        int index = signals.Select((s, i) => (s, i)).Single(x => (string?)x.s!["tag"] == tag).i;
        signals[index]!["formula"] = formula;
        var errors = Load(design).Errors;
        var error = Assert.Single(errors);
        Assert.True(error.Code == code, $"{label}: {error.Code} {error.Message}");
        Assert.Equal($"$.signals[{index}].formula", error.Path);
        Assert.Equal(column, error.Column);
        Assert.StartsWith(FormattableString.Invariant($"Column {column}: "), error.Message);
    }

    /// <summary>
    /// The plan's end-to-end check: five fixture formulas broken in one design (syntax,
    /// degC + bar, unknown signal, a cycle, a budget) each report code, path and column.
    /// </summary>
    [Fact]
    public void FiveBrokenFixtureFormulasAreAllReportedInOneLoad()
    {
        var design = Steel();
        var signals = design["signals"]!.AsArray();
        int Index(string tag) => signals.Select((s, i) => (s, i)).Single(x => (string?)x.s!["tag"] == tag).i;
        signals[Index("Roll.FM1.SpeedMps")]!["formula"] = "self.category == 'running' ? 9.5 : (0";
        signals[Index("Roll.RHF1.GasFlowNm3h")]!["formula"] = "11500 + signal('Roll.RHF1.Zone5TempC') + 2 [bar]";
        signals[Index("Roll.DC1.CoilingTempC")]!["formula"] = "signal('Roll.DC1.CoilTempC')";
        signals[Index("Roll.RHF1.Zone5TempC")]!["formula"] = "signal('Roll.RHF1.DischargeTempC') + 25";
        signals[Index("Roll.FM1.FinishTempC")]!["formula"] = new string('(', 30) + "870" + new string(')', 30);
        var errors = Load(design).Errors;
        foreach (var error in errors) output.WriteLine($"{error.Code} {error.Path} column {error.Column}: {error.Message}");
        var expected = new (string Tag, string Code, int Column)[]
        {
            ("Roll.FM1.SpeedMps", "design.formula.syntax", 38),
            ("Roll.RHF1.GasFlowNm3h", "design.formula.unit", 40),
            ("Roll.DC1.CoilingTempC", "design.formula.unknown_reference", 8),
            ("Roll.RHF1.DischargeTempC", "design.formula.cycle", 8),
            ("Roll.FM1.FinishTempC", "design.formula.budget", 25),
        };
        Assert.Equal(expected.Length, errors.Count);
        foreach (var (tag, code, column) in expected)
        {
            var error = errors.Single(e => e.Path == $"$.signals[{Index(tag)}].formula");
            Assert.Equal((code, column), (error.Code, error.Column));
        }
    }

    [Fact]
    public void SignalCyclesAreReportedWithTheWholePath()
    {
        var design = Steel();
        var signals = design["signals"]!.AsArray();
        int Index(string tag) => signals.Select((s, i) => (s, i)).Single(x => (string?)x.s!["tag"] == tag).i;
        // Zone 5 -> discharge -> zone 5, and the electrode current reading itself.
        signals[Index("Roll.RHF1.Zone5TempC")]!["formula"] = "signal('Roll.RHF1.DischargeTempC') + 25";
        signals[Index("Melt.EAF1.ElectrodeCurrentKA")]!["formula"] = "signal('Melt.EAF1.ElectrodeCurrentKA') + 1";
        var errors = Load(design).Errors;
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal("design.formula.cycle", e.Code));
        var furnace = errors.Single(e => e.Message.Contains("Zone5TempC"));
        Assert.Contains("Roll.RHF1.Zone5TempC -> Roll.RHF1.DischargeTempC -> Roll.RHF1.Zone5TempC", furnace.Message);
        Assert.Equal(8, furnace.Column);
        Assert.Contains("previous(signal(", furnace.Message);
        var self = errors.Single(e => e.Message.Contains("ElectrodeCurrentKA"));
        Assert.Equal($"$.signals[{Index("Melt.EAF1.ElectrodeCurrentKA")}].formula", self.Path);
        // previous() breaks the cycle.
        signals[Index("Roll.RHF1.Zone5TempC")]!["formula"] = "previous(signal('Roll.RHF1.DischargeTempC'), 1240) + 25";
        signals[Index("Melt.EAF1.ElectrodeCurrentKA")]!["formula"] = "previous(signal('Melt.EAF1.ElectrodeCurrentKA'), 0) + 1";
        Assert.True(Load(design).IsValid);
    }

    [Fact]
    public void FormulaErrorsAreOnlyCheckedOnceTheStructureIsValid()
    {
        var design = Steel();
        design["signals"]![0]!["formula"] = "self.nonsense";
        design["assets"]![0]!["area"] = "nowhere";
        var errors = Load(design).Errors;
        Assert.Equal("design.asset.unknown_area", Assert.Single(errors).Code);
    }

    [Fact]
    public void FormulasInEveryKindOfFieldAreCheckedWithTheirScope()
    {
        // A field of each kind, broken in the way its scope forbids.
        var cases = new (Action<JsonObject> Break, string Path, string Code)[]
        {
            (d => d["assets"]![0]!["transitions"]![0]!["when"] = "1", "$.assets[0].transitions[0].when", "design.formula.type"),
            (d => d["assets"]![2]!["transitions"]![1]!["after"] = "20", "$.assets[2].transitions[1].after", ""),
            (d => d["operations"]![0]!["consumes"]![0]!["quantity"] = "uniform(163, 168) [MW]", "$.operations[0].consumes[0].quantity", "design.formula.syntax"),
            (d => d["operations"]![0]!["duration"] = "55 [t]", "$.operations[0].duration", "design.formula.unit"),
            (d => d["demand"]![0]!["quantity"] = "event.quantity", "$.demand[0].quantity", "design.formula.unknown_reference"),
            (d => d["failures"]![0]!["mttr"] = "row.status", "$.failures[0].mttr", "design.formula.unknown_reference"),
            (d => d["failures"]![0]!["symptoms"]![0]!["change"] = "-18 [degC] * failure.warning", "$.failures[0].symptoms[0].change", "design.formula.unit"),
            (d => d["rules"]![0]!["set"]!["tap_temp_c"] = "'hot'", "$.rules[0].set.tap_temp_c", "design.formula.type"),
            (d => d["rules"]![0]!["key"] = "rows('heats', 1d)", "$.rules[0].key", "design.formula.unknown_reference"),
            (d => d["quality"]![0]!["parameters"]![0]!["value"] = "normal(0.18, 0.012) [degC]", "$.quality[0].parameters[0].value", "design.formula.syntax"),
            (d => d["quality"]![0]!["onFail"]!["release"] = "uniform(2, 8)", "$.quality[0].onFail.release", ""),
            (d => d["kpis"]![0]!["formula"] = "self.state", "$.kpis[0].formula", "design.formula.unknown_reference"),
        };
        foreach (var (breakIt, path, code) in cases)
        {
            var design = Steel();
            breakIt(design);
            var result = Load(design);
            if (code.Length == 0)
            {
                // A plain number is minutes in a duration field: valid.
                Assert.True(result.IsValid, path + ": " + JsonSerializer.Serialize(result.Errors));
                continue;
            }
            var error = Assert.Single(result.Errors);
            Assert.True(error.Path == path && error.Code == code, $"{path}: got {error.Code} at {error.Path}: {error.Message}");
        }
    }

    // ------------------------------------------------------------------ documentation

    [Fact]
    public void DocumentationExamplesCompile()
    {
        string doc = File.ReadAllText(Path.Combine(Root, "docs", "plant-design-format.md"));
        int start = doc.IndexOf("<!-- formula-examples:start -->", StringComparison.Ordinal);
        int end = doc.IndexOf("<!-- formula-examples:end -->", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start, "The docs must keep the formula-examples markers.");
        var rows = doc[start..end].Split('\n').Where(l => l.StartsWith("| ", StringComparison.Ordinal) && l.Contains('`')).ToList();
        Assert.True(rows.Count >= 25, "Expected the examples table.");
        var industries = new HashSet<string>();
        foreach (var row in rows)
        {
            var cells = row.Trim('|', ' ').Split(" | ");
            industries.Add(cells[0]);
            var field = Regex.Match(cells[1], @"\((?<need>[^;]+); (?<context>[^)]+)\)$");
            Assert.True(field.Success, "Field must read 'name (needs; context)': " + cells[1]);
            string formula = cells[2].Trim().Trim('`');
            var (scope, expected) = (ExampleScope(field.Groups["context"].Value), ExampleNeed(field.Groups["need"].Value));
            var result = FormulaCompiler.Compile(formula, "$.doc", "doc", scope, expected);
            Assert.True(result.Succeeded, $"{cells[1]}: {string.Join("; ", result.Errors.Select(e => $"{e.Code} col {e.Column}: {e.Message}"))}");
        }
        Assert.Equal(new HashSet<string> { "steel", "data center", "biologics" }, industries);
    }

    private static FormulaExpectation ExampleNeed(string need) => need switch
    {
        "condition" => FormulaExpectation.Condition("an example"),
        "duration" => FormulaExpectation.DurationOf("an example"),
        "text" => FormulaExpectation.Column(ColumnType.Text, null, "an example"),
        "timestamp" => FormulaExpectation.Column(ColumnType.Timestamp, null, "an example"),
        _ when need.StartsWith("number ", StringComparison.Ordinal) => FormulaExpectation.NumberIn(need["number ".Length..], "an example"),
        _ => throw new InvalidOperationException("Unknown need in the docs examples: " + need)
    };

    private static IFormulaScope ExampleScope(string context)
    {
        if (context == "site") return SiteScope;
        if (context == "kpi") return KpiScope;
        if (context.StartsWith("asset ", StringComparison.Ordinal)) return AssetScope(context["asset ".Length..]);
        if (context.StartsWith("event ", StringComparison.Ordinal)) return EventScope(context["event ".Length..]);
        var rule = Regex.Match(context, @"^rule (?<table>\w+) on (?<event>\S+)$");
        if (rule.Success) return EventScope(rule.Groups["event"].Value, rule.Groups["table"].Value);
        throw new InvalidOperationException("Unknown context in the docs examples: " + context);
    }

    // ------------------------------------------------------------------ end to end

    /// <summary>
    /// Ten steel signal formulas from the fixture over a fake plant for 24 hours at
    /// one-minute samples: the EAF runs 55-minute heats through its phases, the
    /// caster's ladle queue rises and falls, the hot mill runs. Every value stays in its
    /// declared range and in physical ranges (tap 1580-1680 degC, cast speed 0.75-1.8 m/min).
    /// </summary>
    [Fact]
    public void SteelSignalsStayPhysicalOverADay()
    {
        var design = Load(Steel()).Design!;
        string[] tags =
        [
            "Melt.EAF1.PowerMW", "Melt.EAF1.ElectrodeCurrentKA", "Melt.EAF1.TapTempC", "Melt.EAF1.OffgasCOPct", "Melt.LF1.SteelTempC",
            "Cast.CC1.CastSpeedMpm", "Cast.CC1.MoldWaterDeltaC", "Roll.RHF1.Zone5TempC", "Roll.RHF1.DischargeTempC", "Site.Utility.PlantLoadMW",
        ];
        var order = design.Formulas!.SignalOrder.Where(t => tags.Contains(t) || t == "Roll.RHF1.Zone5TempC").ToList();
        var context = new FakeFormulaContext { Seed = design.Seed, Start = design.StartUtc, Now = Anchor.AddDays(-1) };
        var phases = new (string Id, double Minutes)[] { ("charge", 6), ("bore_in", 5), ("meltdown", 26), ("refine", 10), ("tap", 4) };
        var taps = new List<double>();
        var speeds = new List<double>();
        var history = tags.ToDictionary(t => t, _ => new List<double>());
        List<double> Samples(string tag) => history[tag];
        for (int minute = 0; minute < 24 * 60; minute++)
        {
            context.Now = Anchor.AddDays(-1).AddMinutes(minute);
            context.Bucket = context.Now.UtcTicks;
            // EAF: 55-minute heats walking through the five phases.
            double inHeat = minute % 55, at = 0;
            var phase = phases.First(p => (at += p.Minutes) > inHeat || p.Id == "tap");
            context.Operations["EAF1"] = FakeFormulaContext.Running("eaf_heat", phase.Id, inHeat / 55);
            context.Operations["LF1"] = FakeFormulaContext.Running("lf_treat", minute % 40 < 20 ? "heat" : "trim", minute % 40 / 40.0);
            // Caster: down for one hour at 10:00, otherwise casting from a queue that swings 0-450 t.
            context.States["CC1"] = minute / 60 == 10 ? "down" : "casting";
            context.Buffers["ladle_queue"] = 225 + 225 * Math.Sin(minute / 90.0);
            context.States["RHF1"] = "heating";
            context.States["LF1"] = "treating";
            foreach (string tag in order)
            {
                var signal = design.Signals.Single(s => s.Tag == tag);
                var result = design.Formulas.Get(signal.Formula).Evaluate(context);
                Assert.True(result.Succeeded, $"{tag} at minute {minute}: {result.ErrorMessage}");
                double value = result.Value.Number;
                Assert.InRange(value, signal.Minimum, signal.Maximum);
                context.Signals[tag] = result.Value;
                history.GetValueOrDefault(tag)?.Add(value);
                if (tag == "Melt.EAF1.TapTempC") taps.Add(value);
                if (tag == "Cast.CC1.CastSpeedMpm" && context.States["CC1"] == "casting") speeds.Add(value);
            }
            foreach (var (tag, value) in context.Signals) context.PreviousSignals[tag] = value;
        }
        foreach (string tag in tags)
        {
            var values = design.Formulas.SignalOrder.Contains(tag) ? Samples(tag) : [];
            output.WriteLine(FormattableString.Invariant($"{tag}: {values.Min():0.###} to {values.Max():0.###} {design.Signals.Single(s => s.Tag == tag).Unit}"));
        }
        output.WriteLine(FormattableString.Invariant($"Tap temperatures: {taps.Distinct().Count()} distinct, {taps.Min():0.0} to {taps.Max():0.0} degC; cast speed while casting {speeds.Min():0.000} to {speeds.Max():0.000} m/min"));
        Assert.All(taps, t => Assert.InRange(t, 1580, 1680));
        Assert.All(speeds, s => Assert.InRange(s, 0.7, 1.8));
        Assert.True(taps.Distinct().Count() > 10, "Each heat draws its own tap temperature.");
        Assert.True(speeds.Max() - speeds.Min() > 0.3, "Cast speed follows the ladle queue.");
    }

    [Fact]
    public void CompiledFormulasExposeTheirTypeAndSignals()
    {
        var formula = Compiled("signal('Melt.EAF1.PowerMW') * 0.62 [kA/MW]", expected: Number("kA"));
        Assert.Equal("kA", formula.Type.Unit!.Symbol);
        Assert.Equal(["Melt.EAF1.PowerMW"], formula.Signals.Select(s => s.Tag));
        Assert.Equal(8, formula.Signals[0].Column);
        Assert.Equal(string.Format(CultureInfo.InvariantCulture, "{0}", "test"), formula.Identity);
    }
}
