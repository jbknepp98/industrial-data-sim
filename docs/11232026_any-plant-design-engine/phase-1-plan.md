<plan title="Phase 1: Plant-design format and loader">

<overview>
Phase 1 of "PlantSim 3.0: AI-designed plants for any industry" (`plan.md`). Defines the
plant-design format that the AI will write and the 3.0 engine will run, the typed model, and a
loader that collects every error with a machine-readable code and a JSON path. Formulas stay as
text in this phase (Phase 2 compiles them). Proves the format with a hand-written steel design.
</overview>

<context>
Branch `feature/v3-any-plant` from `main` (772c376 or later). Nothing of 2.0 changes in this
phase. Read first: `AGENTS.md`, `src/IndustrialDataSim.Core/Plant/PlantModelLoader.cs`
(typed readers `:753-848`, unknown-field check `:43`, all-errors pattern `:112-119`),
`src/IndustrialDataSim.Core/Validation/ValidationError.cs` and `ValidationErrors.cs`.

Owner decisions that shape the format (Nov 23, 2026): shared core tables plus AI-designed
domain tables; text formulas; stories written by the AI; any industry (manufacturing, life
sciences, food and beverage, energy, data centers). No beverage concept may be built into the
format: products, cases and SKUs are just one kind of material.
</context>

<format-specification>
Top level (every field required unless marked optional; unknown fields are errors):

```jsonc
{
  "kind": "plant-design",
  "schemaVersion": 1,
  "simulation": "SteelWorks",            // PascalCase, 3-40 chars; table prefix = lowercase + "_"
  "seed": 42,
  "backfill": "30d",                      // 1h-60d
  "site": { "name": "Corpus Christi Works", "industry": "steel",
            "description": "Melt shop, slab caster and hot strip mill", "timeZone": "America/Chicago" },
  "units":     [ { "id": "t", "name": "metric ton", "dimension": "mass" } ],   // plus a built-in catalog
  "materials": [ { "id": "liquid_steel", "name": "Liquid steel", "unit": "t" } ],
  "areas":     [ { "id": "melt", "name": "Melt Shop", "process": "batch" } ],  // batch|continuous|discrete|service
  "assets":    [ /* see Assets */ ],
  "buffers":   [ { "id": "ladle_queue", "material": "liquid_steel", "capacity": 600, "initial": 300,
                   "from": ["EAF1"], "to": ["CC1"] } ],
  "operations":[ /* see Operations */ ],
  "demand":    [ /* see Demand */ ],
  "people":    { "shifts": [...], "roles": [...], "people": [...], "skills": [...] },
  "failures":  [ /* see Failures */ ],
  "tables":    { "core": { "rename": {} }, "domain": [ /* see Tables */ ] },
  "rules":     [ /* see Rules: events -> rows */ ],
  "signals":   [ /* see Signals */ ],
  "quality":   [ /* see Quality */ ],
  "stories":   [ /* see Stories */ ],
  "kpis":      [ { "id": "caster_utilization", "name": "Caster utilization", "unit": "%", "formula": "..." } ]
}
```

**Assets.** `{ id, area, name, type (free text, e.g. "electric_arc_furnace"), parent? (asset id),
states: [ { id, category } ], initialState, transitions: [ { from, to, when?, after?, priority? } ],
attributes?: { name: number|string } }`. `category` is one of
`running | idle | starved | blocked | setup | down | maintenance | standby | offline` and is what
the engine and the browser use for utilization and downtime. `when` and `after` are formula text
(Phase 2); at least one is required. Asset ids are unique, `[A-Z][A-Za-z0-9_-]{0,31}`.

**Operations** (what an asset does with material).
`{ id, asset, mode: batch|continuous|discrete, runsIn: [state ids], consumes: [{ material, buffer?, quantity }],
produces: [{ material, buffer?, quantity }], duration? (batch, formula), rate? (continuous, formula per hour),
cycle? (discrete, formula), phases?: [ { id, name, duration } ], lotPrefix?, recipeFrom? (domain table) }`.
Quantities are formulas.

**Demand.** `{ id, kind: orders|dispatch|profile|calendar, table (domain or core), every (duration),
quantity (formula), material?, due? (formula), fields: { column: formula } }`.
Data centers use `profile` (an IT load curve), plants use `orders`, utilities use `dispatch`.

**People.** Shifts tile the day (same rule as 2.0), roles, people `{ id, name, role, shift, skills[] }`,
skills `{ id, name }`. 1-40 people.

**Failures.** `{ id, asset, name, mtbf (running hours), mttr (minutes, formula), skill,
detection (minutes), symptoms?: [ { signal, change (formula over warning fraction 0..1), leadHours } ],
category: "unplanned" }`. Each failure has its own random stream (Phase 3).

**Tables.** Core tables always exist with fixed shapes (documented in
`docs/plant-design-format.md`): `assets`, `asset_states`, `downtime_events`, `work_orders`,
`work_order_status`, `people`, `skills`, `person_skills`, `materials`, `lots`.
`core.rename` may give them display names only. Domain tables:
`{ name (snake_case, 2-40), description, key (column), columns: [ { name, type: text|number|integer|boolean|timestamp, unit?, description } ] }`.
Standard columns (`row_version`, `modified_utc`, `is_deleted`, `deleted_utc`) are added by the
engine and may not be declared. Up to 30 domain tables, 40 columns each.

**Rules** (how events become rows).
`{ id, on: event pattern, table, action: insert|update, key (formula), set: { column: formula }, when? (formula) }`.
Event patterns: `operation.started|finished:<op>`, `asset.state:<asset>:<state>`,
`failure.detected|repaired:<failure>`, `lot.created:<material>`, `demand:<demand>`,
`quality.result:<check>`, `story:<story>.<event>`, `timer:<duration>`.

**Signals.** `{ tag (dotted, e.g. "Melt.EAF1.PowerMW"), asset?, name, unit, type: number|integer|boolean|text,
sample (duration, 1s-1h), formula, noise? { kind: gaussian|uniform, amount }, range: [min, max] }`.
Range is checked by the engine (Phase 5) and reported when a value leaves it.

**Quality.** `{ id, name, on: event pattern, sampleEvery?, parameters: [ { name, unit, target, low, high, value (formula) } ],
onFail?: { holdTable, release (duration formula), disposition } }`.

**Stories.** `{ id, title, pitch, audienceLink (why this audience cares), events: [ { id, at (anchor-relative, e.g. "-6d4h"),
kind: degrade|fail|shift|hold|red_herring|hidden_cause|note, target (asset|signal|failure|operation|material),
parameters: { ... }, reveals? (text) } ] }`. 1-5 stories, 1-12 events each.

All durations use `30s`, `15m`, `4h`, `6d`. All times relative to the anchor use a sign.
</format-specification>

<changes-required>

<change component="Shared typed readers">
**File**: `src/IndustrialDataSim.Core/Validation/JsonReaders.cs` (new)
**Changes**: Move the typed readers out of `PlantModelLoader` into a shared helper
(`Text`, `Id`, `Integer`, `Number`, `Range`, `Duration`, `RelativeTime`, `List`, `Unique`,
`CheckProperties`). `PlantModelLoader` calls the helper with identical codes and messages; its
tests must pass unchanged (this is a pure move).
</change>

<change component="Design model">
**File**: `src/IndustrialDataSim.Core/Design/DesignModel.cs` (new)
**Changes**: Immutable records for every section above (`PlantDesign`, `DesignAsset`,
`DesignState`, `DesignTransition`, `DesignOperation`, `DesignBuffer`, `DesignDemand`,
`DesignFailure`, `DesignTable`, `DesignColumn`, `DesignRule`, `DesignSignal`, `DesignQuality`,
`DesignStory`, `DesignStoryEvent`, `DesignKpi`), formulas held as `FormulaText(string Text, string Path)`.
Enums for categories, modes, column types, event kinds. XML docs say what each field means
for the engine.
</change>

<change component="Core tables">
**File**: `src/IndustrialDataSim.Core/Design/DesignCoreTables.cs` (new)
**Changes**: The fixed core table definitions (columns and types) for the ten core tables,
with industry-neutral names (no `line`, `sku`, `cases`). Example `downtime_events`:
`downtime_id, asset_id, area_id, category, reason, failure_id, start_utc, detected_utc, end_utc, duration_minutes`.
`work_orders`: `work_order_id, asset_id, failure_id, kind (corrective|preventive|inspection), priority, status, created_utc, assigned_to, started_utc, completed_utc, downtime_id`.
</change>

<change component="Loader">
**File**: `src/IndustrialDataSim.Core/Design/DesignLoader.cs` (new)
**Changes**: `DesignLoader.Load(string json, DateTimeOffset anchor) -> DesignLoadResult { Design?, Errors }`.
Collects all errors (cap from `ValidationErrors`). Checks: kind and version, every field's
type and bounds, unique ids per section, every reference (area, asset, material, unit, buffer,
table, column, failure, skill, person, shift, story target), states referenced by transitions and
operations exist, every asset has at least one `running` and one `down` category state,
buffers connect assets whose operations consume/produce that material, table and column names
(snake_case, not reserved words, not standard columns, not core table names, table prefix +
name ≤ 63 chars), rule columns exist in their table, tag names unique and dotted, story event
times inside the backfill + lookahead window, size limits (assets ≤ 60, signals ≤ 600,
domain tables ≤ 30). Formula fields only checked non-empty and ≤ 2000 chars here.
Error codes: `design.<area>.<problem>`, e.g. `design.asset.unknown_area`,
`design.buffer.material_mismatch`, `design.table.reserved_name`, `design.rule.unknown_column`.
Messages say how to fix, never echo long user values.
</change>

<change component="Steel fixture">
**File**: `examples/designs/steel-melt-cast-roll.json` (new)
**Changes**: A realistic hand-written design: areas Melt (batch: EAF1, LF1 ladle furnace),
Cast (continuous: CC1 two-strand slab caster, tundish), Roll (continuous: reheat furnace RHF1,
roughing mill RM1, finishing mill FM1, coiler DC1); materials scrap, liquid steel (t), slabs
(t, count), coils (t, count); buffers ladle queue, slab yard; domain tables `heats`,
`heat_chemistry`, `slabs`, `coils`, `rolling_schedule`, `customer_orders`; signals such as
`Melt.EAF1.PowerMW`, `Melt.EAF1.TapTempC`, `Cast.CC1.CastSpeedMpm`, `Cast.CC1.MoldLevelMm`,
`Roll.FM1.ExitGaugeMm`, `Roll.RHF1.ZoneTempC`; failures (EAF electrode arm hydraulics,
caster segment bearing, FM1 work-roll bearing); one story (bearing that keeps failing with a
mold-level red herring). Values researched to be plausible (tap-to-tap ~55 min, 150 t heats,
tap 1600-1650 °C, cast speed 1.0-1.6 m/min). Formulas are text, compiled in Phase 2.
</change>

<change component="Docs">
**File**: `docs/plant-design-format.md` (new); `docs/plant-simulation.md` (add a "3.0 plant designs (in progress)" pointer)
**Changes**: Field-by-field reference, the core tables, the error-code list, and the steel
example explained.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignLoaderTests.cs` (new)
**Changes**: Steel fixture loads with zero errors; one test per check above (at least 40),
each asserting code and path; many errors reported together; unknown field rejected; size
limits; `PlantModelLoader` tests untouched and passing after the reader move.
</change>

</changes-required>

<success-criteria>

<automated-verification>
- [x] Build: `../working-copy/.tools/dotnet/dotnet build -c Release` with no new warnings
- [x] New tests: `../working-copy/.tools/dotnet/dotnet test tests/IndustrialDataSim.Tests -c Release --filter "FullyQualifiedName~DesignLoader"`
- [x] Full suite passes, including all 2.0 loader tests unchanged
</automated-verification>

<end-to-end-verification>
- [x] Load the steel fixture through a tiny test harness and print the summary (areas, assets, tables, signals counts)
- [x] Corrupt the fixture five ways (unknown area, buffer material mismatch, reserved table name, duplicate tag, story event outside window): each reports the expected code and path, all in one run
- [x] Read `docs/plant-design-format.md` against the loader: every check in code is documented
- [x] Regression: `git diff main -- src/IndustrialDataSim.Core/Plant/PlantModelLoader.cs` shows only the reader move

**Verification Agent Team**: after automated verification, a verification team runs the items above (Bash) and reports pass or fail for each.
</end-to-end-verification>

</success-criteria>

<post-verification>
Commit ("3.0 phase 1: plant-design format and loader"), then Phase 2.
</post-verification>

</plan>
