<plan title="Phase 2: Formula language">

<overview>
Phase 2 of "PlantSim 3.0" (`plan.md`). Text formulas, compiled to a safe, typed, size-limited
tree with units and references, evaluated deterministically. This is what lets the AI describe
behavior instead of picking from coded equipment types. The loader compiles every formula in a
design and reports errors at their JSON path.
</overview>

<context>
Assumes Phase 1 is complete: `DesignLoader` loads the steel fixture with formulas as text.
Reuse ideas and, where it fits, code from the 1.x evaluator
(`src/IndustrialDataSim.Core/Configuration/ManufacturingDefinitionLoader.cs:339-465`,
`ManufacturingProcessStepper.cs`): typed nodes, budget 4096 nodes and depth 16, no implicit
coercion, division by zero and non-finite results are errors, `and`/`or` evaluate all operands,
SHA-256 seeded randomness. Do not change 1.x behavior; share by copying small pure helpers or by
extracting them with its tests passing unchanged.
</context>

<language-specification>
**Syntax** (expressions only, no statements, no assignment, no loops, no user functions):
literals `12`, `1.5e3`, `"text"`, `true`; quantities with units `1620 [degC]`, `55 [min]`;
operators `+ - * / %`, comparisons `< <= > >= == !=`, `and or not`, `cond ? a : b`; parentheses;
dotted references; function calls.

**References** (resolved against the design, unknown names are errors with a suggestion):
- `self.<attribute>`, `self.state`, `self.category`: the asset the formula belongs to
- `asset("CC1").state`, `asset("CC1").attr("strands")`
- `signal("Melt.EAF1.TapTempC")` (value at the same instant; cycles are errors, `previous(signal(...))` breaks them)
- `buffer("ladle_queue").level`, `.fraction`
- `op.elapsed`, `op.progress` (0..1), `op.phase`, `op.material`, `op.lot`
- `row.<column>` inside a rule (the row being written), `event.<field>` (the triggering event)
- `failure.warning` (0..1 ramp before a failure), `story("s1").active`, `story("s1").progress`
- `time.hourOfDay`, `time.dayOfWeek`, `time.minutesInState`, `time.sinceStart`

**Functions** (pure; all deterministic): `min max clamp abs round floor ceil sqrt exp ln pow`,
`lerp(a,b,t) smoothstep(e0,e1,x) ramp(from,to,duration) step(t)`, `between(x,lo,hi)`,
`noise(amount)` (Gaussian, seeded by tag and time bucket), `uniform(lo,hi)`, `choice("a","b",...)`,
`weighted("a",3,"b",1)`, `drift(rate_per_day)`, `cycle(period, shape)` with shapes
`sine|triangle|square`, `minutesInState("Hold")`, `previous(x, initial)`, `sum_last(x, window)`
(bounded windows only), `format("H{0:000}", n)` and `id(prefix)` for keys.

**Types and units:** number, integer, boolean, text, duration, timestamp. Units from Phase 1's
catalog (SI and common industrial units: degC, degF, K, bar, psi, kPa, m3/h, gpm, t, kg, lb, MW,
kW, kWh, A, V, Hz, mm, m, m/min, rpm, %, pH, g/L, cells/mL, ...) with conversions inside one
dimension; `+`/`-` require the same dimension, `*`/`/` combine them; a signal's declared unit
must match its formula's unit (dimensionless allowed only for `%`, counts, ratios).

**Safety:** at most 2000 characters, 512 nodes per formula, depth 24, 64 function calls;
every evaluation has a step budget; errors are values-with-code at compile time, never
exceptions at run time (a run-time numeric error such as divide by zero yields the declared
fallback `else` value if given, otherwise the engine records `design.formula.runtime` once per
signal and holds the last good value).
</language-specification>

<changes-required>

<change component="Lexer and parser">
**File**: `src/IndustrialDataSim.Core/Formula/FormulaLexer.cs`, `FormulaParser.cs` (new)
**Changes**: Hand-written recursive-descent parser (no dependency), positions for error
messages ("column 23: expected ')'").
</change>

<change component="Binder and type checker">
**File**: `src/IndustrialDataSim.Core/Formula/FormulaBinder.cs`, `FormulaUnits.cs` (new)
**Changes**: Resolves references against a `IFormulaScope` supplied by the context (signal,
rule, transition, operation...), checks types and units, rejects cycles across signals with the
cycle path in the message, enforces the budgets.
</change>

<change component="Functions and evaluator">
**File**: `src/IndustrialDataSim.Core/Formula/FormulaFunctions.cs`, `FormulaEvaluator.cs` (new)
**Changes**: Compiled tree evaluated against an `IFormulaContext`. Randomness comes from a
supplied `PlantRandom`-compatible stream keyed by (design seed, formula path, time bucket) so
values never depend on evaluation order. Stateful functions (`previous`, `sum_last`,
`minutesInState`) keep state in the context, which the engine snapshots.
</change>

<change component="Loader hook">
**File**: `src/IndustrialDataSim.Core/Design/DesignLoader.cs`
**Changes**: After structural checks pass, compile every formula with the scope of its field
and add `design.formula.*` errors (`syntax`, `unknown_reference`, `type`, `unit`, `cycle`,
`budget`) at the field's JSON path, with the column. The compiled forms are attached to the
design model.
</change>

<change component="Docs">
**File**: `docs/plant-design-format.md`
**Changes**: A "Formulas" section: grammar, references per context, function list with
examples drawn from steel, data center and biologics, units table, limits.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/FormulaTests.cs`, `FormulaFuzzTests.cs` (new)
**Changes**: Grammar and precedence; every function; unit arithmetic and conversion; type
errors; unknown reference with suggestion; signal cycles; budgets; determinism (same inputs,
any evaluation order, same values); a seeded fuzz of 20k random strings that must never throw,
hang (> 50 ms) or allocate unboundedly. Steel fixture compiles with zero errors.
</change>

</changes-required>

<success-criteria>

<automated-verification>
- [x] Build with no new warnings
- [x] `--filter "FullyQualifiedName~Formula"` passes; full suite passes (1.x expression tests unchanged)
</automated-verification>

<end-to-end-verification>
- [x] Evaluate ten steel formulas over a fake context across 24 h and check the ranges are physical (tap temperature 1580-1680 °C, cast speed 0.8-1.8 m/min)
- [x] Break five fixture formulas (syntax, unit mismatch `degC + bar`, unknown signal, cycle, budget): each error has code, path and column
- [x] Docs examples are copied into a test and compile

**Verification Agent Team** runs the items above and reports per item.

Done (November 23, 2026): `FormulaTests.SteelSignalsStayPhysicalOverADay` (tap 1600.7-1650.7 °C,
cast speed 1.05-1.45 m/min while casting), `FormulaTests.FiveBrokenFixtureFormulasAreAllReportedInOneLoad`
(syntax, unit `degC + bar`, unknown signal, cycle, budget; each with code, path and column) and
`FormulaTests.DocumentationExamplesCompile` (the examples table in docs/plant-design-format.md).
Deviations from the specification above, with reasons, are listed in the Formulas section of
docs/plant-design-format.md: `sum_last` is `sumLast` (one camelCase style), `minutesInState` and
`time.minutesInState` are durations (compare with `30m`), and the library adds `normal`,
`lognormal`, `oneOf`, `if`, `lookup`, `latest`, `mean`, `integral` and KPI aggregates the
steel fixture needs.
</end-to-end-verification>

</success-criteria>

<post-verification>
Commit ("3.0 phase 2: formula language"), then Phase 3.
</post-verification>

</plan>
