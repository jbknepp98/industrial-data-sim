using System.Diagnostics;
using System.Text;
using IndustrialDataSim.Core.Formula;
using static IndustrialDataSim.Tests.FormulaTestSupport;

namespace IndustrialDataSim.Tests;

/// <summary>
/// A seeded fuzz of 20,000 formula strings: random characters, random token soup and
/// mutations of valid formulas. Compiling must never throw, never take more than 50 ms
/// and never allocate without bound; whatever compiles must also evaluate without
/// throwing. The seed is fixed so a failure reproduces. It runs alone (not in parallel
/// with other test classes) so the 50 ms limit measures compiling, not CPU contention
/// from the engine tests running beside it.
/// </summary>
[Collection("Formula timing")]
public class FormulaFuzzTests
{
    private const int Cases = 20_000;
    private const long MaximumAllocationBytes = 16 * 1024 * 1024;

    /// <summary>The scope each seed formula compiles in; its mutations are compiled in the same scope.</summary>
    private static IFormulaScope SeedScope(int seed) => seed switch
    {
        3 => AssetScope("CC1"),
        4 => AssetScope("CC1", "cc_cast"),
        5 => SiteScope,
        10 => KpiScope,
        _ => AssetScope("EAF1")
    };

    private static readonly string[] Seeds =
    [
        "oneOf(op.phase, 'bore_in', 'meltdown') ? 98 : op.phase == 'refine' ? 82 : 0",
        "op.phase == 'tap' and previous(op.phase, '') != 'tap' ? normal(1625, 12) : previous(signal('Melt.EAF1.TapTempC'), 1620)",
        "signal('Melt.EAF1.PowerMW') * 0.62 [kA/MW]",
        "self.category == 'running' ? clamp(1.05 + 0.4 * buffer('ladle_queue').fraction, 1.0, 1.6) : 0",
        "self.strands * signal('Cast.CC1.CastSpeedMpm') * 150 [mm] * latest('rolling_schedule', 'width_mm', 1250) * 7.6 [t/m3]",
        "sumLast(signal('Hall.IT.LoadKW') * 1 [min], 1h) else 0",
        "format('H{0:000000}', round(uniform(1, 999)))",
        "weighted('minor', 8, 'major', 2) + '-' + choice('a', 'b')",
        "lognormal(95m, 30m) + 5m30s",
        "between(time.hourOfDay, 8, 18) and time.dayOfWeek <= 5 or failure.active",
        "100 * timeIn('CC1', 'running', 24h) / 24h",
        "ramp(25, 1548, 90m) + 2 [degC*min/m] * 1.3 [m/min] - drift(0.05) + cycle(1d, 'sine')",
    ];

    private static readonly string[] Tokens =
    [
        "1", "0", "2.5", "1e3", "1e999", "55m", "5m30s", "'a'", "\"b\"", "'", "\"", "[t]", "[degC]", "[kA/MW]", "[", "]", "[m^9]", "true", "false",
        "+", "-", "*", "/", "%", "<", "<=", ">", ">=", "==", "!=", "=", "?", ":", "(", ")", ",", ".", "and", "or", "not", "else",
        "self", "op", "event", "row", "time", "failure", "workOrder", "state", "phase", "level", "now", "signal", "asset", "buffer", "story",
        "min", "max", "previous", "sumLast", "format", "id", "noise", "normal", "choice", "weighted", "lookup", "latest", "mean", "integral",
        "'Melt.EAF1.PowerMW'", "'ladle_queue'", "'{0:000}'", "'{'", "if", "oneOf", "cycle", "'sine'", " ", "\\", "^", "&&", "😀", "\0",
    ];

    private static string RandomCharacters(Random random)
    {
        var builder = new StringBuilder();
        int length = random.Next(0, 120);
        for (int i = 0; i < length; i++)
            builder.Append(random.Next(10) switch
            {
                < 7 => (char)random.Next(32, 127),
                < 9 => "()[]'\"., "[random.Next(9)],
                _ => (char)random.Next(0, 0x3000)
            });
        return builder.ToString();
    }

    private static string RandomTokens(Random random)
    {
        var builder = new StringBuilder();
        int count = random.Next(1, 60);
        for (int i = 0; i < count; i++) builder.Append(Tokens[random.Next(Tokens.Length)]).Append(random.Next(3) == 0 ? "" : " ");
        return builder.ToString();
    }

    private static string Mutation(Random random, int seed)
    {
        var text = new StringBuilder(Seeds[seed]);
        // Most mutations break the formula; digit swaps and a few untouched seeds keep
        // enough valid formulas that evaluation is exercised as well.
        int edits = random.Next(0, 4);
        for (int i = 0; i < edits; i++)
        {
            int position = text.Length == 0 ? 0 : random.Next(text.Length);
            switch (random.Next(5))
            {
                case 0 when text.Length > 0: text.Remove(position, Math.Min(text.Length - position, random.Next(1, 6))); break;
                case 1: text.Insert(position, Tokens[random.Next(Tokens.Length)]); break;
                case 2 when text.Length > 0: text[position] = (char)random.Next(32, 127); break;
                case 3 when text.Length > 0 && char.IsAsciiDigit(text[position]): text[position] = (char)('0' + random.Next(10)); break;
                case 3: break;
                default: text.Insert(position, new string(random.Next(2) == 0 ? '(' : '-', random.Next(1, 40))); break;
            }
        }
        return text.ToString();
    }

    /// <summary>Pathological shapes: very deep nesting, very long chains, the maximum length.</summary>
    private static string Pathological(Random random) => random.Next(6) switch
    {
        0 => new string('(', random.Next(1, 3000)) + "1",
        1 => string.Concat(Enumerable.Repeat("-", random.Next(1, 3000))) + "1",
        2 => "1" + string.Concat(Enumerable.Repeat("+1", random.Next(1, 1000))),
        3 => string.Concat(Enumerable.Repeat("not ", random.Next(1, 600))) + "true",
        4 => "max(" + string.Join(",", Enumerable.Repeat("abs(1)", random.Next(1, 300))) + ")",
        _ => new string('9', random.Next(1, 2100)),
    };

    [Fact]
    public void TwentyThousandRandomFormulasNeverThrowHangOrAllocateWithoutBound()
    {
        var random = new Random(20261123);
        var scopes = new IFormulaScope[] { AssetScope("EAF1"), AssetScope("CC1", "cc_cast"), SiteScope, KpiScope, EventScope("operation.finished:eaf_heat", "heats") };
        var expectations = new[]
        {
            FormulaExpectation.NumberIn("MW", "fuzz"), FormulaExpectation.Condition("fuzz"), FormulaExpectation.DurationOf("fuzz"),
            FormulaExpectation.Column(IndustrialDataSim.Core.Design.ColumnType.Text, null, "fuzz"), FormulaExpectation.NumberIn(null, "fuzz"),
        };
        var context = new FakeFormulaContext();
        context.Signals["Melt.EAF1.PowerMW"] = FormulaValue.Of(90);
        context.Signals["Hall.IT.LoadKW"] = FormulaValue.Of(800);
        context.Signals["Cast.CC1.CastSpeedMpm"] = FormulaValue.Of(1.2);
        int compiled = 0, evaluated = 0;
        long slowest = 0;
        var stopwatch = new Stopwatch();
        for (int i = 0; i < Cases; i++)
        {
            int seed = random.Next(Seeds.Length);
            bool mutation = i % 4 >= 2 && i % 40 != 3;
            string text = (i % 4) switch
            {
                0 => RandomCharacters(random),
                1 => RandomTokens(random),
                _ => mutation ? Mutation(random, seed) : Pathological(random)
            };
            // A mutation is compiled in its seed's scope, accepting any result kind, so a
            // good share still compiles and evaluation is exercised; other cases use any scope.
            var scope = mutation ? SeedScope(seed) : scopes[random.Next(scopes.Length)];
            var expected = mutation ? new FormulaExpectation(null, null, false, false, "fuzz") : expectations[random.Next(expectations.Length)];
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            stopwatch.Restart();
            FormulaCompileResult result;
            try
            {
                result = FormulaCompiler.Compile(text, "$.fuzz", "fuzz", scope, expected);
            }
            catch (Exception error)
            {
                Assert.Fail($"Case {i} threw {error.GetType().Name} compiling a formula of {text.Length} characters: {error.Message}");
                return;
            }
            if (result.Succeeded)
            {
                compiled++;
                try
                {
                    context.Now = context.Now.AddSeconds(1);
                    var value = result.Formula!.Evaluate(context);
                    if (value.Succeeded) evaluated++;
                    else Assert.Equal(FormulaResult.RuntimeCode, value.ErrorCode);
                }
                catch (Exception error)
                {
                    Assert.Fail($"Case {i} threw {error.GetType().Name} evaluating a compiled formula: {error.Message}");
                }
            }
            else
            {
                Assert.All(result.Errors, e => Assert.StartsWith("design.formula.", e.Code));
                Assert.All(result.Errors, e => Assert.InRange(e.Column, 1, Math.Max(text.Length, FormulaLimits.MaximumLength) + 1));
                Assert.InRange(result.Errors.Count, 1, 8);
            }
            stopwatch.Stop();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            slowest = Math.Max(slowest, stopwatch.ElapsedMilliseconds);
            // The first cases warm up the JIT; time is checked once code is compiled.
            if (i > 200) Assert.True(stopwatch.ElapsedMilliseconds <= 50, $"Case {i} took {stopwatch.ElapsedMilliseconds} ms for {text.Length} characters.");
            Assert.True(allocated < MaximumAllocationBytes, $"Case {i} allocated {allocated} bytes for {text.Length} characters.");
        }
        // The mutations keep enough formulas valid that evaluation is exercised too.
        Assert.True(compiled > 1500, $"Only {compiled} cases compiled.");
        Assert.True(evaluated > 1000, $"Only {evaluated} cases evaluated ({compiled} compiled).");
    }
}

/// <summary>Runs <see cref="FormulaFuzzTests"/> after the parallel test classes, on its own.</summary>
[CollectionDefinition("Formula timing", DisableParallelization = true)]
public class FormulaTimingCollection;
