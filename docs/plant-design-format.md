# Plant design format (PlantSim 3.0)

A **plant design** describes one plant of any industry (manufacturing, life sciences,
food and beverage, industrial energy, data centers) so the 3.0 engine can run it on one
clock: its areas, assets and their state machines, material flows, people, failures,
tables, record rules, tags, quality checks, stories and KPIs. The AI writes designs in
the interview; people can write them by hand. 2.0 plant models (`kind: "plant"`,
[plant-simulation.md](plant-simulation.md)) are a different format and keep the 2.0
engine.

Status: Phases 1-5 of [the 3.0 plan](11232026_any-plant-design-engine/plan.md). The
format, its loader (`IndustrialDataSim.Core.Design.DesignLoader`) and the formula
language (`IndustrialDataSim.Core.Formula`, see [Formulas](#formulas)) exist: every
formula of a design is compiled when it loads. The 3.0 engine runs every section
([plant-simulation.md, "3.0 engine"](plant-simulation.md#30-engine)) and
`DesignPreview` summarizes a run ([Preview](#preview)). Hosting a design is Phase 6.

Examples, explained at the end: [steel-melt-cast-roll.json](../examples/designs/steel-melt-cast-roll.json)
(a mini-mill), [datacenter-hall.json](../examples/designs/datacenter-hall.json) (a data
hall, no products) and [biologics-suite.json](../examples/designs/biologics-suite.json)
(a monoclonal antibody suite).

## Rules for the whole file

- JSON, no comments or trailing commas, nesting at most 32 levels.
- Every field is required unless marked *optional*. **Unknown fields are errors**
  (`design.unknown_property`, reported on the containing object; the message lists the
  allowed fields and never repeats the unknown name). A field may occur once
  (`design.duplicate_property`).
- **All errors are reported in one run**, each with a stable code and a JSON path such
  as `$.assets[2].transitions[0].to`. At most 100 are shown; then
  `validation.errors_truncated` says more were omitted: fix the reported ones and load
  again. Messages say how to fix the field and never echo the value.
- **Text**: names and ids 1–200 characters; descriptions, pitches, `audienceLink` and
  `reveals` 1–1000 (`design.invalid_text`). A text field given as another JSON type is
  `design.string_required`; a missing one `design.required`.
- **Ids** (areas, materials, units, buffers, operations, phases, demand, shifts, roles,
  skills, people, failures, quality checks, stories, story events, KPIs): 1–40 letters,
  digits, `_` or `-`, starting with a letter (`design.invalid_id`). **Asset ids** start
  with an upper-case letter and have at most 32 characters, for example `EAF1`
  (`design.asset.invalid_id`); they become tag path segments. Ids are unique within
  their list, case-insensitively (`design.duplicate_id`, reported at the list).
- **Lists** have the limits given below (`design.invalid_count`; a required list that is
  missing is `design.required`). An array item that is not an object is
  `design.object_required`.
- **Numbers** outside their limits are `design.invalid_number`, integers
  `design.invalid_integer`.
- **Durations** are whole numbers with units in the order `d`, `h`, `m`, `s`, each at
  most once: `30s`, `15m`, `4h`, `6d`, `1d12h`, `5m30s`. Times relative to the anchor
  ("now") carry a sign: `-6d4h`, `+2h`.
- **Formulas** are text, at most 2000 characters (`design.formula.required`,
  `design.formula.invalid` for empty or non-text, `design.formula.too_long`). A JSON
  number is accepted as a constant formula (`"quantity": 1`). Once the rest of the
  design is valid, every formula is compiled; see [Formulas](#formulas) for the
  language and its `design.formula.*` errors.

## Top level

| Field | Meaning | Errors |
|---|---|---|
| `kind` | Always `"plant-design"`. | `design.invalid_kind` |
| `schemaVersion` | Always `1` (integer). | `design.unsupported_version` |
| `simulation` | PascalCase name, 3–40 letters or digits, for example `SteelWorks`. Tag root and Dataset name; lower case plus `_` prefixes every table (`steelworks_heats`). | `design.invalid_simulation` |
| `seed` | Non-negative integer. Same design, seed and anchor give the same history. | `design.invalid_seed` |
| `backfill` | History before the anchor, `1h`–`60d`. The plant starts at anchor minus backfill, rounded down to the minute. | `design.invalid_backfill` |
| `site` | `{ name, industry, description, timeZone }`. `timeZone` is an IANA id (`America/Chicago`) for local display; the engine runs in UTC. | `design.site.required`, `design.site.invalid_time_zone` |
| `units` | *optional*, 0–30 `{ id, name, dimension }`. `dimension`: `mass`, `volume`, `count`, `length`, `area`, `energy`, `power`, `time`, `temperature`, `pressure`, `flow`, `ratio`, `other`. Built-in units need no declaration: the unit catalog under [Formulas](#types-and-units) (`kg`, `t`, `L`, `m3`, `each`, `kWh`, `degC`, `bar`, `MW`, ...). | `design.unit.invalid_dimension`, `design.unit.builtin_redeclared` |
| `materials` | *optional*, 0–40 `{ id, name, unit }`. Anything that moves: scrap, liquid steel, chilled water, cell-culture harvest, finished goods. A plant may have none (a data center hall). | `design.material.unknown_unit` |
| `areas` | 1–12 `{ id, name, process }`, `process`: `batch`, `continuous`, `discrete`, `service`. Every area needs at least one asset. | `design.area.invalid_process`, `design.area.no_assets` |
| `assets` | 1–60, see Assets. | |
| `buffers` | *optional*, 0–40, see Buffers. | |
| `operations` | *optional*, 0–100, see Operations. | |
| `demand` | *optional*, 0–20, see Demand. | |
| `people` | `{ shifts, roles, skills, people }`, see People. | `design.people.required` |
| `maintenance` | *optional* `{ preventive }`, see Maintenance. | |
| `failures` | *optional*, 0–60, see Failures. | |
| `tables` | `{ core?, domain? }`, see Tables. | `design.tables.required` |
| `rules` | *optional*, 0–200, see Rules. | |
| `signals` | 1–600, see Signals. | |
| `quality` | *optional*, 0–30, see Quality. | |
| `stories` | 1–5 (1–12 when any story recurs), see Stories. | |
| `kpis` | *optional*, 0–20 `{ id, name, unit, formula, expect? }`. `expect` *optional*: `[low, high]`, the plausible band in the KPI's unit (two finite numbers, low below high). The engine ignores it; the AI design pipeline reports a preview value outside it before the realism review (PUE `[1.2, 1.8]`; an IT load at 40–110 % of the hall's stated capacity). | `design.kpi.invalid_expect` |

## Assets

`{ id, area, name, type, parent?, states, initialState, transitions, attributes?, checkEvery? }`

- `area`: an area id (`design.asset.unknown_area`).
- `type`: free text such as `electric_arc_furnace`, `crah_unit`, `bioreactor`. People and
  the AI read it; the engine never branches on it.
- `parent` *optional*: another asset id (a tundish under its caster). Parents form a
  tree (`design.asset.unknown_parent`, `design.asset.parent_cycle`).
- `states`: 2–20 `{ id, category }`. `category` is one of `running`, `idle`, `starved`,
  `blocked`, `setup`, `down`, `maintenance`, `standby`, `offline`
  (`design.asset.invalid_category`). It is what the engine and browser use for
  utilization and downtime. Every asset needs at least one `running` and one `down`
  state (`design.asset.no_running_state`, `design.asset.no_down_state`).
- `initialState`: one of its state ids (`design.asset.unknown_initial_state`).
- `transitions`: 1–60 `{ from, to, when?, after?, priority? }`. `from` and `to` are its
  state ids (`design.asset.unknown_state`) and differ (`design.asset.self_transition`).
  `when` is a condition formula, `after` a duration formula; at least one is required
  (`design.asset.transition_trigger_required`). `priority` 0–100 (default 0): the higher
  wins when several fire at once, then the first declared. With both `when` and
  `after`, the transition fires once the delay has elapsed and then the condition holds.
- `checkEvery` *optional*: how often the engine checks the asset's `when` conditions,
  `10s`–`15m`, default `1m` (`design.asset.invalid_check_every`). Conditions are also
  checked on every event that touches the asset (its failure, the failure's
  detection, a work order starting or completing on it).
- `attributes` *optional*: up to 20 name-to-value entries, names 1–40 letters, digits or
  `_`; values finite numbers or text up to 200 (`design.asset.invalid_attribute`).

## Buffers

`{ id, material, capacity, initial, from, to, low?, high? }`: a store of one material
between assets. Upstream assets in `from` fill it, downstream assets in `to` draw from
it; an empty buffer starves its consumers, a full one blocks its producers (how the
engine does it: [plant-simulation.md, Buffers, starvation and blocking](plant-simulation.md#buffers-starvation-and-blocking)).

- `material`: a material id (`design.buffer.unknown_material`).
- `capacity` 0.001–1e9, `initial` 0–capacity (`design.buffer.initial_over_capacity`).
- `from`, `to`: 0–10 asset ids each (`design.buffer.unknown_asset`), not both empty
  (`design.buffer.unconnected`). An empty `from` is a stocked source (a scrap bay), an
  empty `to` a sink (a coil yard).
- Every asset in `from` must have an operation that produces the buffer's material, and
  every asset in `to` one that consumes it (`design.buffer.material_mismatch`, at the
  asset's position in `from` or `to`).
- `low` *optional* (default 10% of capacity): a continuous consumer the engine starved
  restarts when the level is back at `low`; above 0 and at most the capacity. `high`
  *optional* (default 90% of capacity): a continuous producer the engine blocked
  restarts when the level is back at `high`; below the capacity
  (`design.buffer.invalid_mark` for either).
- The `initial` stock is untracked material (no lot) at the front of the buffer's lot
  queue, used first.
- A buffer with no producer runs out and one with no consumer fills up and then blocks
  its producers for good; model a delivery or shipping step as an operation, or leave
  the flow's `buffer` out for an unlimited source or sink.

## Operations

`{ id, asset, mode, runsIn, consumes?, produces?, duration? | rate? | cycle?, phases?, lotPrefix?, lotSize?, orders?, recipeFrom? }`:
what an asset does with material while it is in one of the `runsIn` states (how the
engine runs it: [plant-simulation.md, Operations](plant-simulation.md#operations)).

- `asset` (`design.operation.unknown_asset`), `mode`: `batch`, `continuous` or
  `discrete` (`design.operation.invalid_mode`), `runsIn`: 1–10 of the asset's state ids
  (`design.operation.unknown_state`).
- `consumes`, `produces`: 0–10 flows `{ material, buffer?, quantity }`; at least one
  flow in all (`design.operation.no_material_flow`; model an asset that moves no
  material with states and signals only). `material` must exist
  (`design.operation.unknown_material`). `buffer` *optional* (leave it out for an
  unlimited source or sink) must exist (`design.operation.unknown_buffer`), hold the same
  material (`design.operation.buffer_material_mismatch`) and list the operation's asset
  under `to` for a consumed flow or `from` for a produced one
  (`design.operation.buffer_not_connected`).
- Timing, exactly the field of the mode (`design.operation.duration_required`,
  `design.operation.rate_required`, `design.operation.cycle_required`; a field of another
  mode is `design.operation.field_not_for_mode`):
  - **batch** `duration`: formula for one batch; flow quantities are **per batch**.
    `phases` *optional* 0–12 `{ id, name, duration }` (batch only): they split the
    batch's duration in proportion to their own durations (the duration is the
    authority, the phases its shape). Inputs are taken when the batch starts, so
    `duration` may read `op.consumed("material")`; outputs are evaluated at its end.
  - **continuous** `rate`: formula, rate units **per hour** (for example t/h of
    throughput); each flow quantity is the amount **per rate unit** (a yield ratio such
    as `0.985`).
  - **discrete** `cycle`: formula for one cycle; flow quantities are **per cycle**
    (taken at the cycle's start, so `cycle` may read `op.consumed(...)`).
- `lotPrefix` *optional*: 1–8 upper-case letters, digits or `-` starting with a letter;
  the operation's first produced material becomes lots `H000123`, one per batch or
  cycle (`design.operation.invalid_lot_prefix`). Without a prefix the operation passes
  its first buffered input's lots through: its output carries their ids in proportion.
- `lotSize` *optional*, continuous only (`design.operation.field_not_for_mode`; needs a
  produced flow, `design.operation.lot_size_without_output`): a formula in the first
  produced material's unit; a new lot starts each time it is reached. Without it a
  continuous operation makes one lot per run (start to stop); a run that stops closes
  its lot early.
- `orders` *optional*: `{ demand, changeover? }`, the operation works the orders of an
  `orders` generator, earliest due first. `demand` must be an orders generator
  (`design.operation.unknown_demand`, `design.operation.demand_not_orders`) of a
  material the operation produces (`design.operation.order_material_not_produced`).
  `changeover` *optional* `{ on?, state, duration }`: before an order whose `on` field (a
  key of the generator's `fields`, `design.operation.unknown_changeover_field`; the
  ordered material when left out) differs from the previous order's, the asset is held
  in `state` (a state of the asset, `design.operation.unknown_state`, not one of
  `runsIn`, `design.operation.changeover_state_runs_in`) for `duration`. Not an object:
  `design.operation.invalid_orders`.
- `recipeFrom` *optional*: a domain table holding recipes (`design.operation.unknown_table`).

## Demand

`{ id, kind, table, every, quantity, material?, due?, fields? }`: a generator that writes
a row to `table` each time it fires and emits a `demand:<id>` event (how the engine
runs it: [plant-simulation.md, Demand and orders](plant-simulation.md#demand-and-orders)).

- `kind`: `orders` (customer orders; `material` required, `design.demand.material_required`),
  `dispatch` (utility dispatch calls), `profile` (a load curve such as IT load),
  `calendar` (scheduled entries) (`design.demand.invalid_kind`).
- `table`: a domain or core table (`design.demand.unknown_table`).
- `every`: `1m`–`30d` (`design.demand.invalid_every`). Orders arrive at random, on
  average once per `every`; the other kinds fire at the plant start and every `every`
  after it.
- A `dispatch` or `profile` row is a target or a load level: an operation's `rate` or a
  signal follows it with `latest("table", "column", default)`. Orders feed operations
  that name the generator under `orders`.
- The row's key is its key column's value from `fields` (usually `id("CO")`); without
  it the engine allocates `DM-000001`. Columns not in `fields` are null.
- `material` *optional* (`design.demand.unknown_material`); `quantity` and `due` are formulas.
- `fields` *optional*: up to 40 column-to-formula entries; every key must be a column of
  `table` (`design.demand.unknown_column`).

## People

- `shifts`: 1–4 `{ id, name, startHour 0–23, hours 1–24 }` covering the 24 UTC hours
  exactly once (`design.people.shift_coverage`).
- `roles`: 1–12 `{ id, name }`; `skills`: 1–30 `{ id, name }`.
- `people`: 1–40 `{ id, name, role, shift, skills }` with 0–10 skills; references must
  exist (`design.person.unknown_role`, `design.person.unknown_shift`,
  `design.person.unknown_skill`).

## Failures

`{ id, asset, name, mtbf, mttr, skill, detection, symptoms?, category }`

- `asset` (`design.failure.unknown_asset`); `mtbf`: mean running hours between failures,
  0.5–100000; `mttr`: repair minutes, a formula; `detection`: minutes from failure to
  detection, 0–1440.
- `skill`: a skill id (`design.failure.unknown_skill`) that at least one person has
  (`design.failure.unstaffed_skill`).
- `category`: `"unplanned"` (`design.failure.invalid_category`); planned work comes
  from `maintenance.preventive`, demand or rules.
- `symptoms` *optional*: 0–6 `{ signal, change, leadHours 0.1–720 }`; `signal` is a tag
  (`design.failure.unknown_signal`); `change` is a formula over the warning fraction
  (0 at `leadHours` before the failure, 1 at the failure).
- Each failure mode has its **own random stream**, so adding a mode does not shift the
  others. Time to failure is counted in **running hours**: it only runs down while
  the asset's state category is `running`.
- When a failure happens the asset's own transitions decide its down state (write
  `<running state> -> <down state> when failure.active` with a high priority); when
  none fires the engine uses the asset's first `down` state. While the failure is
  unrepaired no transition may enter a `running` state. When the repair completes the
  asset's transitions return it (`repair -> idle when workOrder.completed`); if none
  fires the engine returns it to the state it was in before the failure.

## Maintenance

*optional* `{ preventive }`: planned work on a calendar. `preventive`: 0–60
`{ id, asset, name, every, startHour, duration, skill, state? }`.

- `asset` (`design.maintenance.unknown_asset`); `skill` a skill id
  (`design.maintenance.unknown_skill`) that someone has (`design.maintenance.unstaffed_skill`).
- `every` `4h`–`90d` (`design.maintenance.invalid_every`); `startHour` 0–23 UTC: first
  due on the plant's first day at that hour (the next day when that is before the
  start), then every `every`.
- `duration`: the work's duration, a formula (plain numbers are minutes).
- `state` *optional*: the state the asset is held in during the work, with category
  `maintenance` or `down` (`design.maintenance.unknown_state`,
  `design.maintenance.invalid_state`); default its first `maintenance` state, else its
  first `down` state.

A due plan creates a preventive work order unless the previous one is still open.
When its technician arrives the asset leaves service (a planned downtime) until the
work is done; work on an asset with an unrepaired failure waits for the repair.

## Tables

### Core tables

Every 3.0 plant has these tables, with fixed shapes, written only by the engine. The
physical name is the plant's prefix plus the name (`steelworks_work_orders`). The first
column is the natural key. `tables.core.rename` *optional* maps core table names to
display names only (`design.table.unknown_core_table`).

| Table | Columns |
|---|---|
| `assets` | `asset_id`, `area_id`, `area_name`, `name`, `asset_type`, `parent_asset_id` |
| `asset_states` | `state_change_id`, `asset_id`, `state_id`, `category`, `start_utc`, `end_utc`, `duration_minutes`, `reason` |
| `downtime_events` | `downtime_id`, `asset_id`, `area_id`, `category`, `reason`, `failure_id`, `start_utc`, `detected_utc`, `end_utc`, `duration_minutes` |
| `work_orders` | `work_order_id`, `asset_id`, `failure_id`, `kind` (corrective, preventive, inspection), `priority`, `status`, `created_utc`, `assigned_to`, `started_utc`, `completed_utc`, `downtime_id`, `description` |
| `work_order_status` | `status_id`, `work_order_id`, `status`, `changed_utc`, `changed_by`, `note` |
| `people` | `person_id`, `name`, `role`, `shift` |
| `skills` | `skill_id`, `name` |
| `person_skills` | `person_skill_id`, `person_id`, `skill_id` |
| `materials` | `material_id`, `name`, `unit` |
| `lots` | `lot_id`, `material_id`, `operation_id`, `asset_id`, `quantity`, `unit`, `created_utc`, `completed_utc`, `status` (inserted when the lot is complete) |
| `lot_genealogy` | `genealogy_id`, `parent_lot_id`, `child_lot_id`, `quantity`, `linked_utc`: one row per lot a lot consumed (first in, first out per buffer), with the quantity used |

Column types and descriptions: `DesignCoreTables.cs`. The engine adds the **standard
columns** to every core and domain table: `row_version` (watermark set by trigger),
`modified_utc`, `is_deleted`, `deleted_utc`.

### Domain tables

`tables.domain`: 0–30 `{ name, description, key, columns }`, the plant's own tables.

- `name`: 2–40 lower-case letters, digits or `_` starting with a letter
  (`design.table.invalid_name`), not a SQL reserved word (`design.table.reserved_name`),
  not a core table name (`design.table.core_name`), and the prefix plus the name at most
  63 characters (`design.table.name_too_long`).
- `columns`: 1–40 `{ name, type, unit?, description }`. Names follow the same pattern
  (`design.column.invalid_name`, `design.column.reserved_name`) and may not be a standard
  column (`design.column.standard_column`). `type`: `text`, `number`, `integer`,
  `boolean`, `timestamp` (`design.column.invalid_type`).
- `key`: one of its columns (`design.table.unknown_key`), of type text or integer
  (`design.table.invalid_key_type`).

Reserved words are the Postgres and SQL-standard reserved words listed in
`DesignCoreTables.ReservedWords` (for example `order`, `user`, `table`, `group`, `end`).

## Rules

`{ id, on, table, action, key, set, when? }`: how an event becomes a row.

- `on`: an event pattern (below).
- `table`: a **domain** table (`design.rule.unknown_table`); core tables are written by
  the engine (`design.rule.core_table`).
- `action`: `insert` or `update` (`design.rule.invalid_action`); `key` a formula giving
  the row's key; `when` *optional* condition formula.
- `set`: 1–40 column-to-formula entries; every key a column of the table
  (`design.rule.unknown_column`, reported at `set`).

How rules run: every event is matched against the rules **in declaration order**, at
the instant it happens (then against the quality checks). An `insert` evaluates `when`
(if any), then `key`, and writes a row whose columns start empty, the key column set to
the key and each `set` column to its formula. An `update` finds the row by `key`;
`when` and `set` read the row's values before the change as `row.*`, and only columns
whose formula succeeded are written. A `key` formula that reads `row.*` (for example
`row.order_id`) makes the update visit **every row** of the table, in the order rows
were first written, changing those for which `when` holds (late orders every hour).
Rule rows go to the change log like the engine's own. Run-time design errors, reported
once per rule in the run's issues and the preview with the rule's path
(`$.rules[3]`): `design.rule.duplicate_key` (an insert's key already exists; the row is
not written: use a key unique per event such as `event.lot` or `id("X")`),
`design.rule.missing_row` (an update's key names no row and `when` did not rule it out:
guard it, for example `"when": "event.inputLot != ''"`), `design.rule.empty_key` (the
key formula gave nothing).

### Event patterns

Used by `rules[].on` and `quality[].on`, at most 120 characters:

| Pattern | Fires when |
|---|---|
| `operation.started:<operation>`, `operation.finished:<operation>` | a batch, run or cycle starts or ends |
| `asset.state:<asset>:<state>` | the asset enters the state |
| `failure.detected:<failure>`, `failure.repaired:<failure>` | a failure is detected or repaired |
| `lot.created:<material>` | a lot of the material is made |
| `demand:<demand>` | a demand generator fires |
| `quality.result:<check>` | a quality check has a result |
| `story:<story>.<event>` | a story event happens |
| `timer:<duration>` | every `1m`–`30d` |

A pattern that fits none of these is `design.event.invalid_pattern`; one naming an id,
asset state or story event that does not exist is `design.event.unknown_target`.

## Signals

`{ tag, asset?, name, unit?, type, sample, formula, noise?, range }`: a Historian tag.

- `tag`: dotted, 2–8 segments of letters, digits, `_` or `-` each starting with a
  letter, at most 128 characters, for example `Melt.EAF1.PowerMW`
  (`design.signal.invalid_tag`); unique case-insensitively (`design.signal.duplicate_tag`,
  at the later signal's `tag`).
- `asset` *optional* (`design.signal.unknown_asset`); leave it out for a site signal.
- `unit` *optional*, at most 32 characters (`design.signal.invalid_unit`).
- `type`: `number`, `integer`, `boolean`, `text` (`design.signal.invalid_type`).
- `sample`: `1s`–`1h` (`design.signal.invalid_sample`).
- `noise` *optional*: `{ kind: gaussian | uniform, amount ≥ 0 }`
  (`design.signal.invalid_noise`); standard deviation or half-width.
- `range`: `[minimum, maximum]`, finite, minimum below maximum
  (`design.signal.invalid_range`). *Optional* for text and boolean tags (then `[0, 1]`).
  Number values are **clamped** to it when published; the preview reports every tag
  whose values had to be clamped, a realism check (a tag that rests at 0 with noise
  dips below 0: put the noise inside the running branch, `self.category == 'running' ?
  90 + noise(1.2) : 0`).

How a tag is computed: it is sampled at whole multiples of `sample` (counted from
0001-01-01 UTC, so a 1h tag samples on the hour) from the plant start. Each sample is
the formula evaluated at that instant against the plant as it was then (states,
operations and phases, buffer levels, failures and warning ramps, work orders, rows),
plus the `change` of every symptom whose failure's warning is above 0, plus the story
effects on the tag ([Stories](#stories)), plus `noise` (stateless, by tag and sample
time), then converted to the type (integer tags rounded) and clamped. A formula that
fails at an instant publishes no sample then. The value is a **pure function of the
instant**: the same run gives the same value whatever was sampled before, so slices,
retries and resumed plants agree. `previous()` and `sumLast()` in a tag formula are
evaluated along the tag's own grid, replayed from the start of the UTC day before the
instant's day: a `sumLast` window is always complete, `previous(x)` is x at the
previous sample, and a value held with `previous(signal(...))` holds for at least a
day (then falls back to its initial value; a steel tap temperature is redrawn every
heat). `signal("other")` in a tag formula reads the other tag's last sample at or
before the instant; before the other tag's first sample (the first minutes of a plant
whose start is not on that tag's grid) it reads that first sample, so a design runs the
same way whatever time it is built at. In `op.*`, a continuous run reports progress 0 and no amounts.

## Quality

`{ id, name, on, sampleEvery?, parameters, onFail? }`

- `on`: an event pattern; `sampleEvery` *optional* 1–1000 (every n-th event, default 1).
- `parameters`: 1–12 `{ name, unit, target, low, high, value }` with
  `low <= target <= high` and `low < high` (`design.quality.invalid_limits`); `value` is a formula.
- `onFail` *optional*: `{ holdTable, release, disposition }`; `holdTable` a domain table
  (`design.quality.unknown_table`), `release` a duration formula. The engine fills the
  hold table's columns it knows (it needs at least one besides the key,
  `design.quality.hold_table_columns`): `lot_id`, `lot`, `batch_id` or `heat_id` (the
  lot), `check_id` or `check_name`, `parameter` (the first failing one), `reason` or
  `description` (check, value and limits), `result_value` or `measured_value`,
  `held_utc`, `opened_utc`, `created_utc` or `detected_utc` (when held), `asset_id`,
  `status` (`on_hold`, then `released`), and at release `released_utc` or `closed_utc`
  and `disposition`.

How checks run: a check takes every `sampleEvery`-th event of its pattern. Each value is
evaluated with the triggering `event.*` (draws keyed by the check's result number); a
result passes when every value is within `[low, high]`. A failed result with `onFail`
opens a hold: a row keyed like `id()` from the table name (`quality_holds` gives
`QH000001`, `deviations` `DEV000001`, sharing `id()`'s counters), the lot's core `lots`
row goes `on_hold`, and after `release` the hold is released with the disposition (the
lot's row becomes `released`). Then the result is emitted as `quality.result:<check>`:
`event.lot` is the triggering event's lot, else its input lot (a pass-through operation
such as a ladle furnace).

## Stories

1–5 `{ id, title, pitch, audienceLink, events, recur? }` (1–12 when any story has
`recur`); `audienceLink` says why this audience cares. `events`: 1–12
`{ id, at, kind, target, parameters?, reveals? }`. A story is **one-time** (its events
happen once, at times relative to the anchor) or **recurring** (with `recur`: its events
happen again in every occurrence, at times relative to the occurrence's start; see
[Recurring stories](#recurring-stories)).

- `at`: in a one-time story a signed duration relative to the anchor
  (`design.story.invalid_time`), from minus the backfill through `+72h` (the look-ahead
  window, `design.story.event_outside_window`). In a recurring story a duration from
  the occurrence's start, `0h` or later (`"0h"`, `"6h"`, `"+1d12h"`;
  `design.story.recur_negative_time` for a negative one).
- `kind`: `degrade`, `fail`, `shift`, `hold`, `red_herring`, `hidden_cause`, `note`
  (`design.story.invalid_kind`).
- `target`: an asset id, signal tag, failure id, operation id or material id
  (`design.story.unknown_target`); it must suit the kind (`design.story.invalid_target`,
  below).
- `parameters` *optional*: up to 12 entries of numbers, booleans or text up to 200
  (`design.story.invalid_parameter`), each one of the kind's own
  (`design.story.unknown_parameter` lists them). In a recurring story a number may be a
  range `[low, high]` (two finite numbers, low not above high), drawn once per
  occurrence (`design.story.invalid_range` for a malformed range, or a range in a
  one-time story).

| Kind | Target | Parameters | What the engine does |
|---|---|---|---|
| `fail` | a failure id, or an asset (its first failure mode) | `repairMinutes` | The mode fails at the time (if the asset is already failed or under preventive work, every 10 minutes after for up to 12 hours). The repair takes `repairMinutes` when given, else the mode's mttr. The mode's own clock is left as it is. |
| `degrade` | as `fail` | `hours` (default 24) | The failure's warning (`failure.warning`, so its symptoms) ramps from 0 at the time to 1 at the story's next `fail` of the same failure, else `hours` later, where the engine fails it. |
| `shift` | a tag; or any target as a marker | `offset` (required on a tag, in its unit), `rampHours`, `hours` | Adds `offset`, reached over `rampHours`, for `hours` (default to the end). |
| `hidden_cause` | as `shift` | `offset` (required on a tag), `rampHours` or `rampDays`, `hours` | Adds `offset`, reached over the ramp, from then on (for `hours` when given). |
| `red_herring` | as `shift` | `amplitude` or `offset` (one required on a tag), `periodMinutes` (default 30), `hours` (default 6) | Adds `offset` and a swing of `amplitude` with that period for `hours`, easing in and out over a tenth of it. |
| `hold` | an operation, material or asset | `parameter` (text, default the check's first), `value` (default a quarter of the limit span above `high`) | The next quality result of a check triggered by an event about the target gets that value, fails and opens its hold. |
| `note` | anything | none | Nothing but the moment. |

Every story event, whatever its kind, emits `story:<story>.<event>` for rules, so a
marker becomes rows (a change ticket on a PDU, a new medium lot from another supplier,
an alarm). Its fields are `event.story`, `event.event` and `event.occurrence` (1, 2,
... for the occurrences of a recurring story; 1 in a one-time story): key rows written
on a recurring story's event by it, for example `format('CHG-PDU-{0:000}',
event.occurrence)`, or with `id("CHG")`, never by a fixed text (the second occurrence
would be `design.rule.duplicate_key`). Formulas read a story with `story("id").active`
(from its first event through its last, in the occurrence in progress for a recurring
story) and `.progress` (0 to 1 across them). A hidden cause that should
follow the data rather than the clock is best written through rows: the biologics
titer reads its batch's medium lot (`lookup('material_lots', lookup('batch_records',
op.lot, 'media_lot', ''), 'supplier', '')`), so only batches made with the alternate
supplier's lot are low.

Each event that fires is a **moment** (`DesignRun.StoryMoments`): planted and actual
time, the occurrence (`Occurrence`, 0 for a one-time story), the tags and rows to look
at (a failure's downtime and work order, a hold's row, rows rules wrote on the story
event) and what it reveals (`reveals`, else a generated sentence). The preview and the
demo guide list them (the guide tells a recurring story from its latest occurrence).

### Recurring stories

A demo plant that runs for weeks needs its stories to keep happening. A story with
`recur` is a **catalog entry**: its events repeat in every occurrence, and occurrences
follow one another at seeded random times for as long as the plant runs, so the last
week or two always holds an example and nobody re-anchors the plant.

```json
"recur": {
  "every": ["5d", "9d"],
  "first": ["6h", "3d"],
  "hours": ["06:00", "18:00"],
  "days": ["mon", "tue", "wed", "thu", "fri"],
  "spacing": "12h"
}
```

| Field | Meaning |
|---|---|
| `every` | Time between the starts of consecutive occurrences: one duration (`"7d"`) or a range `["5d", "9d"]` drawn per occurrence, from `1h` through `365d`. Its lower bound must be longer than the story's span (below). |
| `first` | *optional*: when the first occurrence starts after the plant start (anchor minus backfill), a duration or range from `0h` through `365d`; default `["0h", <every's upper bound>]`, so backfilled history has occurrences too. |
| `hours` | *optional*: `["HH:MM", "HH:MM"]`, the local times (site `timeZone`) an occurrence may start between; `["22:00", "06:00"]` spans midnight. |
| `days` | *optional*: 1–7 different local weekdays (`sun` … `sat`) an occurrence may start on (the start's local day counts). |
| `spacing` | *optional*: quiet gap kept between this story's occurrences and those of any other story that shares an asset, `0h` through `30d`; default `12h`. |

All `recur` problems are `design.story.recur_invalid` at the field, with how to write it.

**Span.** One occurrence lasts from its start to its latest event's `at` plus that
event's length (a range counts its upper end): a `degrade` lasts `hours` (default 24)
unless a later `fail` of the same failure ends it; a `fail` lasts its `repairMinutes`
when given; a `shift`, `hidden_cause` or `red_herring` on a tag lasts its `hours` (a red
herring 6 by default); anything else is an instant. The span must be shorter than
`every`'s lower bound (`design.story.recur_span_too_long`, at `recur.every`), so an
occurrence always ends before the next begins. For the same reason a `shift` or
`hidden_cause` on a tag in a recurring story needs `hours` (`design.story.recur_needs_end`).

**How occurrences are placed** (the same design, seed and anchor always give the same
occurrences). Each occurrence has its own random stream, from the seed, the story id
and the occurrence number: first its interval (`first` for occurrence 1, `every` after
the previous occurrence's actual start; whole minutes), then each range parameter of its
events, in event order and parameter name order. Changing one story never changes
another's draws. A start outside `hours`/`days` moves to the next local minute inside
(daylight saving changes are handled: a skipped local time never matches). A start that
would come within `spacing` (the larger of the two stories') of an occurrence of another
story sharing an asset (a targeted asset, a failure's, an operation's or a tag's asset;
one-time stories count as the stretch from their first event to their last event's end)
moves to after that occurrence's end plus the spacing; window and spacing repeat until
the start stays put. Occurrences of stories that share an asset therefore never overlap.

**Staleness.** The preview lists the occurrences in its window and reports
`design.story.recur_stale` (a run-time issue at `$.stories[i].recur`) when a story went
longer without a new occurrence than its limit: `every`'s upper bound plus its span,
its window's longest closed stretch (plus an hour) and one occurrence of a story sharing
an asset (that story's span plus the spacing). It means windows and stories sharing an
asset keep crowding the story out: widen `hours`/`days`, shorten `spacing`, or give the
stories that share the asset shorter or different `every` ranges.

`examples/designs/recurring-stories-demo.json` is a copy of the data hall (below) whose
three stories recur: CRAH-3's stuck valve, wearing bearing and fan failure (degrade then
fail, repair `[180, 360]` minutes, weekdays 08:00–18:00), a warm Row C blamed on a PDU
change (a red herring and a coil-fouling hidden cause on the CRAH-3 supply air that ends
after 30 hours; its change ticket is keyed `CHG-PDU-<occurrence>`), and a failed
generator start test that opens a hold. The first two share CRAH-3 and keep 12 hours apart.

## Preview

`DesignPreview.Build(run)` (`DesignPreviewReport`, `Summary()` for text) shows what a
design does before anyone approves it: every core and domain table with its row,
insert and update counts and example rows; every tag on an hourly grid with its raw
minimum, maximum and mean and how many checked samples (every sample, at most once a
minute) left the range; utilization and planned and unplanned downtime per area;
buffer extremes; each KPI at the run's end; the story moments; run-time issues
(rule errors, formulas that failed); and duplicate rows (`Duplicates`): an event that
wrote the same key of a table twice (`same_key`), or different rules that inserted rows
identical apart from the key for one event (`same_row`). Its words come from the design
only.

## Formulas

Formulas let a design describe behavior (a furnace's power by phase, a caster's speed
from its ladle queue, a data hall's IT load curve, a bioreactor's cell growth) without
code. They are expressions only: no statements, assignment, loops or user functions.
The loader compiles every formula once the rest of the design is valid
(`IndustrialDataSim.Core.Formula.FormulaCompiler`); the compiled forms are on
`PlantDesign.Formulas`, and the engine evaluates them deterministically.

### Where formulas appear

| Field | Needs | Context (what it may reference besides the globals) |
|---|---|---|
| `assets[].transitions[].when` | true or false | the asset: `self`, `op`, `failure`, `workOrder` |
| `assets[].transitions[].after` | a duration | the asset |
| `operations[].consumes[]/produces[].quantity` | an amount in the material's unit; for continuous operations an amount per unit of the rate (`t/t` is dimensionless, such as `0.985`) | the asset; `op` is this operation |
| `operations[].duration`, `.cycle`, `.phases[].duration` | a duration | the asset; `op` is this operation |
| `operations[].rate` | the first consumed (else produced) material's unit per hour, for example `t/h` | the asset; `op` is this operation |
| `demand[].quantity` | the material's unit (no unit without a material) | globals |
| `demand[].due` | a duration after the row is written | globals |
| `demand[].fields` | the column's type and unit | `event` (a `demand` event), `id()` |
| `failures[].mttr` | a duration | the asset |
| `maintenance.preventive[].duration` | a duration | the asset |
| `failures[].symptoms[].change` | the symptom signal's unit (added to it) | the asset; `failure.warning` is this failure's |
| `rules[].key` | the table key's type | `event`, `row`, `id()`; the event's asset when the pattern names one |
| `rules[].set` | the column's type and unit | as `key` |
| `rules[].when` | true or false | as `key` |
| `signals[].formula` | the signal's type and unit | the signal's asset (none for a site signal) |
| `quality[].parameters[].value` | the parameter's unit | `event` (the check's trigger); its asset when known |
| `quality[].onFail.release` | a duration | as `value` |
| `kpis[].formula` | the KPI's unit | KPI aggregates |

**Globals**, available everywhere: `signal("tag")`, `asset("id").*`, `buffer("id").*`,
`story("id").*`, `time.*`, `lookup()`, `latest()` and the functions below. Signal history
(`mean()`, `integral()`) is available in rules, quality checks, demand and KPIs.
A reference that is not available in a field is `design.formula.unknown_reference`,
with the reason.

The event's asset is known for `operation.*` (the operation's asset), `asset.state`,
`failure.*` (the failure's asset) and `quality.result` of a check triggered by one of
those. Lots, demand, stories and timers have no single asset.

### Syntax

- **Numbers**: `12`, `1.5`, `1.5e3`. A number without a decimal point or exponent is an
  integer.
- **Quantities**: a number and a unit in brackets, `1620 [degC]`, `7.6 [t/m3]`,
  `0.62 [kA/MW]`, `2 [degC*min/m]`.
- **Durations**: a number followed directly by `d`, `h`, `m`, `s` in that order, each at
  most once: `55m`, `5m30s`, `1d12h`, `1.5h`. `m` is always minutes; meters are `2 [m]`.
- **Text**: `'single'` or `"double"` quotes, with `\'`, `\"` and `\\` escapes. Single
  quotes need no escaping inside JSON.
- **True and false**: `true`, `false`.
- **Operators**, lowest precedence first:

  | Operators | Meaning |
  |---|---|
  | `c ? a : b` | conditional (right-associative); `if(c, a, b)` is the same |
  | `or` | either is true |
  | `and` | both are true |
  | `not` | negation |
  | `<` `<=` `>` `>=` `==` `!=` | comparison (not chained: use `between` or `and`) |
  | `+` `-` | add, subtract; `+` also joins text with text |
  | `*` `/` `%` | multiply, divide, remainder (the sign of the divisor) |
  | `-x` | negative |
  | `a.b`, `f(x)`, `a.f(x)` | member, call, method |

- **Fallback**: `formula else fallback`. When the formula fails at run time (division
  by zero, a lookup that finds no row), the fallback's value is used:
  `signal("Melt.EAF1.PowerMW") / signal("Site.Utility.PlantLoadMW") else 0`.
- **Evaluation**: every part of a formula is evaluated every time, including both
  branches of a conditional and both sides of `and`/`or`, so stateful functions see
  every instant. A run-time error in a branch that is not chosen is discarded, and a
  definite answer (`false and x`, `true or x`) wins over an error on the other side.
  An error that reaches the top uses the `else` fallback; without one the engine
  records `design.formula.runtime` once per formula and holds the last good value.

### Types and units

Values are numbers, integers, true or false, text, durations (numbers whose unit is a
time) and timestamps. Nothing is converted implicitly between kinds: `'H' + 1` is an
error (use `format`), and comparisons need two values of the same kind.

- **A plain number takes the unit of what it is combined with**: in `buffer("q").level
  >= 150`, 150 is tonnes when the buffer holds tonnes, and a whole formula that is a
  plain number (`"formula": "165"`) is in the field's unit.
- **Except durations**: inside a formula a plain number never stands for a duration;
  write `op.elapsed > 20m`, not `> 20` (a literal `0` is allowed). A whole duration
  field that is a plain number is **minutes** (`"mttr": 90`).
- `+`, `-`, `%`, comparisons, conditionals, `min`, `max`, `clamp` and similar need the same
  dimension and convert to the left unit (`1 [km] + 500 [m]` is 1.5 km). `*` and `/`
  combine units (`MW * h` is energy and converts to `MWh`).
- Units of the same symbol cancel (`2 [degC*min/m] * 1.3 [m/min]` is `degC`). When units
  cancel completely the result is **dimensionless**: it is accepted as-is by a `%`,
  `ratio`, count or unknown-unit field and is an error elsewhere. So a percentage is
  written `100 * timeIn("CC1", "running", 24h) / 24h`.
- Temperatures (`degC`, `degF`, `K`) convert as absolute temperatures when they stand
  alone; inside a compound unit a degree is a temperature difference.
- A field's unit converts from the formula's unit: `normal(55m, 4m)` in a duration
  field becomes minutes; `1 [MW] * 2 [h]` in an `MWh` column is 2.
- Units a design declares under `units` (such as `Nm3`) are their own dimension and
  convert only to themselves (the design gives no factor). A field unit the catalog
  does not know (such as `heats`) is accepted and is also its own dimension; it may be
  written in brackets too.
- Text with known values is checked: comparing `self.state`, `op.phase`, `self.category`,
  `failure.id` or `event.state` with a literal the asset or operation does not have is
  `design.formula.unknown_reference` listing the values.

Built-in units (also the built-in units of materials). Compound units combine them with
`*`, `/` and `^` (`m3/h`, `kg/m3`, `cells/mL`, `m^2`, `1/h`); a trailing digit is an
exponent when the symbol is not itself a unit (`cm3`).

| Dimension | Units |
|---|---|
| mass | `kg`, `g`, `mg`, `t`, `lb` |
| length, area | `m`, `mm`, `cm`, `um`, `km`, `in`, `ft`; `m2`, `ft2` |
| volume | `m3`, `L`, `mL`, `uL`, `gal`, `ft3`, `bbl` |
| duration | `s`, `ms`, `min`, `h`, `d` |
| temperature | `K`, `degC`, `degF` |
| electrical | `A`, `mA`, `kA`, `V`, `kV`, `Hz`, `rpm` |
| power | `W`, `kW`, `MW`, `hp`, `VA`, `kVA`, `MVA` |
| energy | `J`, `kJ`, `MJ`, `Wh`, `kWh`, `MWh`, `BTU` |
| pressure, force | `Pa`, `kPa`, `MPa`, `bar`, `mbar`, `psi`, `inH2O`; `N`, `kN` |
| volume flow | `gpm`, `cfm` (and compounds such as `m3/h`, `L/min`) |
| count | `each`, `cells` |
| dimensionless | `%`, `ppm`, `ratio`; `pH` is its own dimension |

### References

| Reference | Value |
|---|---|
| `self.state`, `self.category`, `self.id` | the asset's state id, its category (`running`, `idle`, `starved`, `blocked`, `setup`, `down`, `maintenance`, `standby`, `offline`), its id |
| `self.<attribute>`, `self.attr("name")` | an attribute of the asset (a plain number or text) |
| `asset("CC1").state`, `.category`, `.id`, `.attr("strands")` | another asset |
| `signal("Melt.EAF1.TapTempC")` | in a tag formula, the other tag's last sample at or before the instant; in rules, quality checks, demand and engine formulas, the tag's last published sample strictly before the instant; in the tag's unit. Signals may not read each other in a cycle (`design.formula.cycle`); `previous(signal("tag"), initial)` reads the sample before and breaks a cycle |
| `buffer("ladle_queue").level`, `.free`, `.capacity`, `.fraction`, `.nextLot` | level, free space and capacity in the material's unit; fraction full (0 to 1); the quantity of the oldest lot in it (the next out; the level when it holds untracked material) |
| `op.active`, `op.done` | an operation is running; the last batch or cycle has finished and no new one has started |
| `op.elapsed`, `op.progress` | time since the batch, run or cycle started; 0 to 1 through it |
| `op.phase`, `op.phaseElapsed`, `op.phaseProgress` | the current phase id (empty when none), time in it, 0 to 1 through it |
| `op.operation`, `op.material`, `op.lot` | the operation id, the material it makes, the output lot id |
| `op.consumed("m")`, `op.produced("m")` | amount of a material consumed or produced so far in this batch or cycle |
| `failure.active`, `failure.id`, `failure.warning` | the asset has an unrepaired failure; its id; 0 to 1 over a failure's lead time (in a symptom, this failure's) |
| `workOrder.open`, `.started`, `.completed` | the work order of the asset's current out-of-service episode (the corrective order once the failure is detected, or preventive work in progress) exists, its work has started; after it completes, `.completed` (and `.started`) stay true until the next failure or preventive work begins |
| `story("f3_bearing").active`, `.progress` | between the story's first and last event; 0 to 1 across them |
| `time.now` | the instant (a timestamp) |
| `time.hourOfDay`, `time.dayOfWeek` | UTC hour with fraction (13.5), ISO day Monday 1 to Sunday 7 (UTC, like shifts) |
| `time.minutesInState`, `time.sinceStart` | time in the asset's current state; time since the plant's history started (durations) |
| `row.<column>` | in a rule, the row being written, before the rule changes it. An update rule whose key reads `row` applies to every row for which `when` holds |
| `event.<field>` | the triggering event (below) |
| `lookup("table", key, "column", default?)` | a column of the row with this key, of any core or domain table (in a tag formula, as the row was at the sample instant); without a default, no row is a run-time error |
| `latest("table", "column", default?)` | a column of the most recently inserted row (as it is now, updates included; in a tag formula, as of the instant); without a default, an empty table is a run-time error |

Event fields (every event also has `event.time`):

| Event | Fields |
|---|---|
| `operation.started`, `operation.finished` | `asset`, `operation`, `lot`, `inputLot`, `duration`, `consumed("material")`, `produced("material")`, `phaseTime("phase")`, `order` |
| `asset.state` | `asset`, `state`, `category`, `previousState`, `previousDuration` |
| `failure.detected`, `failure.repaired` | `failure`, `asset`, `downtime`, `workOrder`, `downtimeDuration` |
| `lot.created` | `lot`, `parentLot` (the parent that gave the most), `material`, `asset`, `operation`, `quantity` (material's unit), `sequence` (integer), `duration`, `order` |
| `demand` | `demand`, `sequence`, `quantity`, `due` (when the demand has one) |
| `quality.result` | `check`, `lot`, `asset`, `passed`, `result("parameter")` (parameter's unit) |
| `story` | `story`, `event` (emitted for every story event, whatever its kind) |
| `timer` | `time` only (fires at the plant start plus whole multiples of the period) |

### Functions

All functions are deterministic. Arguments marked "text" must be written in quotes
(names are checked when the design loads).

| Function | Result | Example |
|---|---|---|
| `min(a, b, ...)`, `max(a, b, ...)` | smallest or largest of 2 to 16 values | `min(buffer("tap_ladles").level, 152)` |
| `clamp(x, low, high)` | x limited to the range | `clamp(1.05 + 0.4 * buffer("ladle_queue").fraction, 1.0, 1.6)` |
| `abs(x)`, `floor(x)`, `ceil(x)` | absolute value, round down, round up (integers) | `floor(event.sequence / 2)` |
| `round(x)`, `round(x, digits)` | rounded half away from zero; digits -6 to 6 (negative rounds to tens, hundreds) | `round(uniform(200, 1200), -1)` |
| `sqrt(x)`, `exp(x)`, `ln(x)`, `pow(x, n)` | math; `exp` and `ln` take plain numbers; a number with a unit takes a whole power -4 to 4 | `exp(0.025 * op.phaseElapsed / 1 [h])` |
| `lerp(a, b, t)` | a + (b - a) * t | `lerp(1585, 1600, op.progress)` |
| `smoothstep(e0, e1, x)` | 0 to 1 S-curve as x goes from e0 to e1 | `smoothstep(20, 80, signal("Hall.IT.LoadKW") / 10 [kW])` |
| `ramp(from, to, duration)` | from, moving to `to` over the first `duration` of the asset's current state (since the start without an asset) | `ramp(25, 1548, 90m)` |
| `step(duration)` | 0 until the asset has been in its state for `duration`, then 1 | `600 * step(10m)` |
| `between(x, low, high)` | low <= x <= high | `between(time.hourOfDay, 8, 18)` |
| `cycle(period, "sine" \| "triangle" \| "square")` | wave from -1 to 1 aligned to UTC (a `1d` cycle peaks at the same hour daily) | `850 [kW] + 120 [kW] * cycle(1d, "sine")` |
| `drift(amount)` | amount per day since the plant started | `4.2 - drift(0.05)` |
| `noise(amount)` | Gaussian noise with standard deviation `amount` | `signal("Hall.IT.LoadKW") / 4 + noise(3)` |
| `uniform(low, high)` | uniform random | `uniform(163, 168)` |
| `normal(mean, sd)` | normal random (stays within about 3.5 sd) | `normal(55m, 4m)` |
| `lognormal(mean, sd)` | positive, right-skewed random with this mean and sd (repair times) | `lognormal(95m, 30m)` |
| `choice(a, b, ...)` | one of 1 to 32 values, equally likely | `choice("ASTM A36", "SAE 1010", "HSLA Gr50")` |
| `weighted(a, wa, b, wb, ...)` | one value, by weight | `weighted("minor", 8, "major", 2, "critical", 1)` |
| `if(c, a, b)` | same as `c ? a : b` | `if(failure.active, 0, 98)` |
| `oneOf(x, a, b, ...)` | x equals one of the candidates | `oneOf(op.phase, "bore_in", "meltdown")` |
| `minutesInState("state")` | time the asset has been in this state now; 0 when in another | `minutesInState("down") > 30m` |
| `previous(x, initial)` | x at this formula's previous evaluation (initial the first time) | `previous(signal("Melt.EAF1.TapTempC"), 1620)` |
| `sumLast(x, window)` | sum of x over this formula's evaluations within a written window of at most 24h | `sumLast(signal("Hall.IT.LoadKW") * 1 [min], 1h)` |
| `format("pattern", x, ...)` | text from a pattern with `{0}` to `{7}`, optionally `{0:000000}`, `{0:0.0}`, `{0:#,##0}`, `F0`-`F6`, `N0`-`N6` | `format("Firmware update on {0}", self.id)` |
| `id("prefix")` | a new key (rules and demand only); each evaluation allocates one | `id("CHG")` |
| `mean("tag", window)`, `integral("tag", window)` | time-weighted mean, or integral in unit times hours, of the tag's published samples in a window of at most 24h ending now, each sample holding until the next (rules, quality, demand, KPIs) | `integral("Melt.EAF1.PowerMW", event.duration)` |
| `rows("table", window)` | rows inserted in the window (KPIs) | `rows("heats", 24h)` |
| `timeIn("asset", "state or category", window)` | time in it during the window (KPIs) | `timeIn("CC1", "running", 24h)` |
| `produced("material", window)`, `consumed("material", window)` | amount in the window (KPIs) | `produced("coil", 7d)` |
| `meanRepair("asset", window)` | mean repair time of failures repaired in the window (KPIs) | `meanRepair("FM1", 30d)` |

### Determinism and state

- **Randomness** never depends on evaluation order. Each random call draws from its own
  stream keyed by the design seed, the formula's identity, the call's position in the
  formula, the context's instance and the time bucket the engine supplies (for a
  signal, its sample time). The identity is built from ids where the owner has one
  (`signal:<tag>`, `asset:<id>.transitions[n].when` and `.after`, `failure:<id>.mttr`,
  `failure:<id>.symptoms[n].change`, `preventive:<id>.duration`,
  `operation:<id>.duration`, `.rate`, `.cycle`, `.lotSize`, `.phases.<phase>.duration`,
  `.consumes[n].quantity`, `.produces[n].quantity`, `.orders.changeover.duration`,
  `demand:<id>.quantity`, `.due`, `.fields.<column>`, `rule:<id>.key`, `.when`,
  `.set.<column>`, `quality:<id>.parameters.<name>`, `.onFail.release`, `kpi:<id>`), so
  adding an asset, failure mode, rule or check before another does not change its draws.
  A rule's draws are also keyed by its firing count, a check's by its result number.
  The engine draws a transition's delay with the asset's own state-change count as
  instance, and a repair's time with the failure mode and the repair's number. The
  same design, seed and anchor give the same values on every run.
- **State**: `previous` and `sumLast` keep their memory in the engine's formula state
  store, keyed the same way, which the engine saves in snapshots so a resumed plant
  continues exactly. Evaluating a formula twice at the same instant gives the same result.
  `minutesInState`, `ramp` and `step` read the asset's time in state from the engine.
- `id()` allocates a new key each time it is evaluated (the engine keeps the counters).

### Limits

At most 2000 characters, 512 parts (syntax nodes), 24 levels of nesting and 64 function
calls (references such as `signal()` count) per formula (`design.formula.budget`); a
`sumLast` window of at most 24h and 4096 samples; `mean` and `integral` windows of at
most 24h; text results of at most 1000 characters; and at most 200,000 evaluation steps
per evaluation (then a run-time error).

### Formula errors

Each error is reported at the field's JSON path; the message starts with the column
inside the formula (`Column 23: ...`) and the error also carries it as `column`. At
most 8 errors are reported per formula.

| Code | Meaning |
|---|---|
| `design.formula.syntax` | the text is not a formula (unclosed parenthesis, `=` for `==`, `2mm` for `2 [mm]`) |
| `design.formula.unknown_reference` | a name, tag, id, column, event field or text value the design does not have, or a reference not available in this field; suggests the closest declared name |
| `design.formula.type` | wrong kind (text where a number is needed, an integer column given a fraction) or wrong arguments |
| `design.formula.unit` | incompatible units (`degC + bar`), an unknown bracket unit, a plain number used as a duration. When the only difference is a count unit (`h/each` where `h` is needed: a count in the denominator that still carries `each`), the message names both units, says how to divide by a count (`x / (n / 1 [each])`, or multiply by `1 [each]`; a bracket unit always follows a number) and gives the rewritten formula |
| `design.formula.cycle` | signals read each other at the same instant; the message lists the whole cycle |
| `design.formula.budget` | a size limit above was exceeded |
| `design.formula.runtime` | (engine, at run time) the formula failed without an `else` fallback |

### Differences from the Phase 2 plan

- `sum_last` is written `sumLast`, so every multi-word name uses one style.
- `minutesInState("state")` and `time.minutesInState` are durations: compare them with
  `30m`, not `30` (a plain number never stands for a duration inside a formula).
- Added because the proving designs need them: `normal`, `lognormal`, `oneOf`, `if`,
  `lookup`, `latest`, `mean`, `integral`, the KPI aggregates, `op.done`/`op.active`,
  `failure.active`/`failure.id`, `workOrder.*`, and `else` as the run-time fallback.
- The Phase 1 draft notation in the steel example was rewritten: `buffer.x.free` is
  `buffer('x').free`, `phase` is `op.phase`, `asset.category` is `self.category`,
  `lot.*` is `event.*`, `order.current.*` reads the plant's own tables with `latest()`,
  and `pick` is `choice`.

### Examples

The examples below are compiled by the test suite (`FormulaTests.DocumentationExamplesCompile`)
against a small catalog with these names; "needs" and "context" follow the tables above.

<!-- formula-examples:start -->
| Industry | Field (needs; context) | Formula |
|---|---|---|
| steel | EAF1 power (number MW; asset EAF1) | `oneOf(op.phase, 'bore_in', 'meltdown') ? 98 : op.phase == 'refine' ? 82 : 0` |
| steel | EAF1 tap temperature (number degC; asset EAF1) | `op.phase == 'tap' and previous(op.phase, '') != 'tap' ? normal(1625, 12) : previous(signal('Melt.EAF1.TapTempC'), 1620)` |
| steel | EAF1 electrode current (number kA; asset EAF1) | `signal('Melt.EAF1.PowerMW') * 0.62 [kA/MW]` |
| steel | CC1 cast speed (number m/min; asset CC1) | `self.category == 'running' ? clamp(1.05 + 0.4 * buffer('ladle_queue').fraction, 1.0, 1.6) : 0` |
| steel | CC1 mold water rise (number degC; asset CC1) | `self.category == 'running' ? 6 + 2 [degC*min/m] * signal('Cast.CC1.CastSpeedMpm') : 1` |
| steel | CC1 cast rate (number t/h; asset CC1) | `self.strands * signal('Cast.CC1.CastSpeedMpm') * 150 [mm] * latest('rolling_schedule', 'width_mm', 1250) * 7.6 [t/m3]` |
| steel | CC1 transition (condition; asset CC1) | `buffer('ladle_queue').level < 1` |
| steel | CC1 turnaround (duration; asset CC1) | `normal(75m, 10m)` |
| steel | EAF1 repair time (duration; asset EAF1) | `lognormal(95m, 30m)` |
| steel | heat energy (number MWh; rule heats on operation.finished:eaf_heat) | `integral('Melt.EAF1.PowerMW', event.duration)` |
| steel | power-on time (number min; rule heats on operation.finished:eaf_heat) | `event.phaseTime('bore_in') + event.phaseTime('meltdown') + event.phaseTime('refine')` |
| steel | heat key (text; rule heats on operation.finished:eaf_heat) | `event.lot` |
| steel | late orders (condition; rule customer_orders on timer:1h) | `row.status != 'complete' and time.now > row.due_utc` |
| steel | caster utilization (number %; kpi) | `100 * timeIn('CC1', 'running', 24h) / 24h` |
| data center | IT load profile (number kW; site) | `850 [kW] + 120 [kW] * cycle(1d, 'sine') + drift(2)` |
| data center | CRAH supply temperature (number degC; asset CRAH1) | `self.category == 'running' ? 18.5 + 0.002 [degC/kW] * signal('Hall.IT.LoadKW') : 24` |
| data center | PDU load (number kW; asset PDU1) | `signal('Hall.IT.LoadKW') / 4 + noise(3)` |
| data center | CRAH standby start (condition; asset CRAH1) | `signal('Hall.CRAH1.SupplyTempC') > 24 [degC] or failure.active` |
| data center | change window (condition; asset PDU1) | `between(time.hourOfDay, 8, 18) and time.dayOfWeek <= 5` |
| data center | change ticket key (text; rule change_tickets on timer:1d) | `id('CHG')` |
| data center | change summary (text; rule change_tickets on timer:1d) | `format('Firmware update on PDU {0}', choice(1, 2, 3, 4))` |
| data center | change start (timestamp; rule change_tickets on timer:1d) | `time.now + uniform(2h, 48h)` |
| data center | cooling availability (number %; kpi) | `100 * timeIn('CRAH1', 'running', 7d) / 7d` |
| biologics | viable cell density (number cells/mL; asset BR1) | `op.phase == 'growth' ? 0.3e6 * exp(0.025 * op.phaseElapsed / 1 [h]) : 0` |
| biologics | dissolved oxygen (number %; asset BR1) | `clamp(40 + 5 * cycle(6h, 'triangle') - 10 * op.phaseProgress, 20, 60)` |
| biologics | culture pH (number pH; asset BR1) | `7.0 - 0.2 * op.progress + noise(0.02)` |
| biologics | batch titer (number g/L; rule batch_records on operation.finished:br_culture) | `normal(3.2, 0.3)` |
| biologics | harvest volume (number L; rule batch_records on operation.finished:br_culture) | `event.produced('harvest')` |
| biologics | pH result (number pH; event operation.finished:br_culture) | `normal(7.0, 0.05)` |
| biologics | deviation text (text; rule deviations on quality.result:br_ph) | `event.passed ? 'none' : 'Batch ' + event.lot + ' pH out of limits'` |
| biologics | hold release (duration; event quality.result:br_ph) | `weighted(4h, 3, 24h, 1)` |
<!-- formula-examples:end -->

## What the views read (phase 10)

The plant browser, the demo guide, the Gage prompts and the Connect and Atlas briefs of a
built plant are built from its design; nothing in them is fixed by industry. What each
field feeds:

| Field | Shown as |
| --- | --- |
| `site.name`, `site.industry`, `site.description` | The Summary's opening paragraph and the guide's first lines, in the design's own words |
| `areas`, `assets` (`type`, `parent`, `states[].category`) | Flow rows and timeline lanes per area; each asset's LED from its current state's category; the Atlas brief's areas and assets by type |
| `buffers`, `materials`, `operations[].produces` | The tanks between assets with their fill, and the labels of the moving tokens (the buffer's material, else what the area's assets produce) |
| `tables.domain` (`key`, column names), `rules` | The Tables view, the Connect brief's topics and record templates (`[HeatId]` from `heat_id`), and the references: a column named like another table's key, or set by a rule to `latest('t', 'key', …)` or to `event.asset`, `event.downtime`, `event.workOrder`, `event.lot`, `event.inputLot` |
| `signals` (`tag`, `asset`, `name`, `unit`) | Time series groups (area, asset), the flow's live value per asset, the Atlas brief's sensors |
| `kpis` (`name`, `unit`, `expect`) | Key numbers (value from an offline run, the `expect` band beside it) and a Gage prompt |
| `stories` (`title`, `pitch`, `audienceLink`, `events[].kind`, `target`, `reveals`) | The guide's walk-through (each event's time, the `reveals` text, its tags and rows), the red herring and the reveal, the timeline's purple markers, one Gage prompt per story. Write `reveals` for every event the presenter should explain |

Core tables are read only through their industry-neutral columns (`downtime_events`:
asset, area, category, reason, failure, start, end; `asset_states`: asset, state,
category, start).

## Partial validation (staged designs)

The AI writes a design in five stages (see [plant-simulation.md, the AI design
pipeline](plant-simulation.md#30-the-ai-design-pipeline-phase-8)) and checks each stage
before the later sections exist: `DesignLoader.Load(json, anchor, new DesignLoadOptions { Partial = true })`.
In partial mode only the top-level sections present in the JSON are required, and a
problem is set aside (counted in `DesignLoadResult.DeferredCount`, not reported) when it
only says that a section still to come is missing:

- a required section that is absent (`design.required`, `design.people.required`,
  `design.tables.required` at `$.<section>`);
- a reference check whose target section is absent: `design.demand.unknown_table`,
  `design.demand.unknown_column`, `design.operation.unknown_table`,
  `design.quality.unknown_table` (no `tables` yet), `design.failure.unknown_signal` (no
  `signals`), `design.operation.unknown_demand` (no `demand`), `design.area.no_assets`
  and `design.signal.unknown_asset` (no `assets`);
- `design.event.unknown_target` of a rule or check whose pattern names an absent section
  (`quality.result:` before `quality`, `story:` before `stories`, ...);
- a formula reference into an absent section: the compiler reports
  `design.formula.pending_reference` instead of `design.formula.unknown_reference` for
  `signal()`, `mean()`, `integral()` of an unknown tag without `signals`, `lookup()`,
  `latest()`, `rows()` of an unknown table without `tables`, `story()` without `stories`,
  and `event.result()` of an unknown check without `quality`.

Everything in a present section is checked as strictly as in a full load, formulas
included, and a reference into a present section that does not exist is an error. A
partial result is never run: the complete design is loaded without the option first.

## Error code list

General: `design.invalid_json`, `design.object_required`, `design.unknown_property`,
`design.duplicate_property`, `design.required`, `design.string_required`,
`design.invalid_text`, `design.invalid_id`, `design.invalid_integer`,
`design.invalid_number`, `design.invalid_count`, `design.duplicate_id`,
`design.unsupported_version`, `design.invalid_kind`, `design.invalid_simulation`,
`design.invalid_seed`, `design.invalid_backfill`, `validation.errors_truncated`.

Sections: `design.site.*` (required, invalid_time_zone); `design.unit.*`
(invalid_dimension, builtin_redeclared); `design.material.unknown_unit`; `design.area.*`
(invalid_process, no_assets); `design.asset.*` (invalid_id, unknown_area, invalid_category,
no_running_state, no_down_state, unknown_initial_state, unknown_state, self_transition,
transition_trigger_required, unknown_parent, parent_cycle, invalid_attribute,
invalid_check_every);
`design.buffer.*` (unknown_material, initial_over_capacity, unknown_asset, unconnected,
material_mismatch, invalid_mark); `design.operation.*` (unknown_asset, invalid_mode, unknown_state,
unknown_material, unknown_buffer, buffer_material_mismatch, buffer_not_connected,
no_material_flow, duration_required, rate_required, cycle_required, field_not_for_mode,
invalid_lot_prefix, unknown_table, lot_size_without_output, invalid_orders,
changeover_state_runs_in, unknown_demand, demand_not_orders,
order_material_not_produced, unknown_changeover_field); `design.demand.*` (invalid_kind, unknown_table,
invalid_every, unknown_material, material_required, unknown_column); `design.people.*`
(required, shift_coverage); `design.person.*` (unknown_role, unknown_shift,
unknown_skill); `design.maintenance.*` (unknown_asset, unknown_skill, unstaffed_skill,
invalid_every, unknown_state, invalid_state); `design.failure.*` (unknown_asset, unknown_skill, unstaffed_skill,
invalid_category, unknown_signal); `design.tables.required`; `design.table.*`
(unknown_core_table, invalid_name, reserved_name, core_name, name_too_long, unknown_key,
invalid_key_type); `design.column.*` (invalid_name, reserved_name, standard_column,
invalid_type); `design.rule.*` (unknown_table, core_table, invalid_action,
unknown_column); `design.event.*` (invalid_pattern, unknown_target); `design.signal.*`
(invalid_tag, duplicate_tag, unknown_asset, invalid_unit, invalid_type, invalid_sample,
invalid_noise, invalid_range); `design.quality.*` (invalid_limits, unknown_table,
hold_table_columns); `design.story.*` (invalid_time, event_outside_window, invalid_kind,
unknown_target, invalid_target, invalid_parameter, unknown_parameter, recur_invalid,
recur_negative_time, recur_span_too_long, recur_needs_end, invalid_range); `design.kpi.invalid_expect`; `design.formula.*` (required, invalid, too_long, and from compiling: syntax,
unknown_reference, type, unit, cycle, budget; pending_reference only in partial validation, where it is deferred; runtime at run time). Run-time engine
issues (in `DesignRun.Issues`, never thrown): `design.formula.runtime`,
`design.engine.planted_failure_skipped` (also a story failure whose asset stayed out of
service for 12 hours), `design.story.recur_stale` (preview only: a recurring story went
longer than its limit without an occurrence), `design.engine.resume_loop`, `design.engine.event_loop` (quality
checks triggering each other endlessly at one instant), `design.rule.duplicate_key`,
`design.rule.missing_row`, `design.rule.empty_key`.

## The steel example

`examples/designs/steel-melt-cast-roll.json` is **SteelWorks**, a scrap-based mini-mill
("Corpus Christi Works"), 30 days of history:

- **Melt Shop** (batch): `EAF1`, a 150 t electric arc furnace charging about 165 t of
  scrap per heat (about 91% metallic yield), tap-to-tap about 55 minutes in five
  phases (charge, bore-in, meltdown, refining, tap), tapping at 1600–1650 °C, about
  98 MW during meltdown: about 24-25 heats a day. `LF1`, a ladle furnace, treats each
  heat (`buffer("tap_ladles").nextLot`, about 40 minutes, 99.5% yield). Heats are
  lots `H…`.
- **Slab Caster** (continuous): `CC1`, a two-strand 150 x 1250 mm slab caster whose
  speed (0.75–1.4 m/min) follows the ladle queue, so its throughput matches the melt
  shop's on average (about 150-165 t/h) and the queue absorbs the heat-by-heat
  steps; 97.5% yield; slabs of 20-25 t are lots `S…`. Its tundish `TUN1` is a child
  asset (sequence of about 14 hours, then a tundish change).
- **Hot Strip Mill** (continuous): walking-beam reheat furnace `RHF1` (soak zone about
  1265 °C; its charging pace follows the slab yard), roughing mill `RM1`, six-stand
  finishing mill `FM1` (finishing about 870 °C, exit gauge 2.0–9.5 mm, a work-roll
  change about every 4 rolling hours), downcoiler `DC1` (coiling about 620 °C, coils of
  20–26 t, lots `C…`, working `customer_orders` earliest due first). Each stage paces
  itself from its input buffer; mill yield about 97.7%. About 3,500 t of coil a day.
- **Cascade**: `EAF1 → tap_ladles → LF1 → ladle_queue → CC1 → slab_yard → RHF1 →
  furnace_discharge → RM1 → transfer_table → FM1 → runout_table → DC1`; scrap and
  oxygen come from unlimited sources and coils go to an unlimited coil yard. Flows
  balance in normal running, so the cascade comes only from outages: a long EAF outage
  empties the ladle queue in about 2.5 hours and the caster starves (then turns
  around after 20 minutes), the slab yard (about 1,300 t) runs dry about 12 hours in
  and the reheat furnace, roughing mill and finishing mill starve in turn; recovery
  runs in the same order. Wide hot-mill outages fill the slab yard instead.
- **Domain tables**: `heats`, `heat_chemistry`, `slabs`, `coils`, `rolling_schedule`,
  `customer_orders`, `quality_holds`, filled by seven rules (for example
  `operation.finished:eaf_heat` inserts a heat with tap weight, tap temperature,
  power-on minutes and energy).
- **Preventive work**: a weekly EAF shutdown (about 6 hours), a caster segment check
  every 4 days, an F1-F6 chock bearing inspection every 3 days and burner tuning on
  the reheat furnace every 14 days.
- **Failures**: EAF electrode-arm hydraulics (with a falling-pressure symptom), electrode
  break, LF roof leak, caster segment-6 bearing (rising bearing temperature), nozzle
  clogging, reheat burner trip, F3 work-roll chock bearing (rising vibration), mandrel
  drive.
- **Story** "The bearing that keeps failing": F3's bearing fails three times in two
  weeks (`fail`); a caster mold-level swing at the same time is a red herring (6 mm,
  10 hours); the hidden cause is chock lubrication pressure drifting down 1.4 bar over
  12 days since a pump seal change (`hidden_cause` on the tag); before the third
  failure a `degrade` ramps the F3 vibration for two days.

The design has no beverage concepts: products are materials with units, and orders
are rows of the plant's own `customer_orders` table.

## The data center example

`examples/designs/datacenter-hall.json` is **CedarRidgeHall3**, a 1.5 MW colocation data
hall in northern Virginia, 30 days of history, with **no materials or operations**:

- **Electrical**: two 13.2 kV utility feeds, 2N UPS A and B (1,500 kW each, about 38%
  loaded), a 2.5 MW standby generator (weekly no-load exercise; it starts when a feed
  is lost while the UPS rides on battery for a few seconds), eight 300 kVA PDUs feeding
  rows A-D from both sides (a PDU carries its whole row when its partner trips).
- **Mechanical**: six chilled-water CRAH units (supply 18 degC, return about 30.5, EC fans
  about 64%, fan power by the cube law; when a unit is out the others take its load) and
  two chillers in lead/lag (the lag chiller starts when the lead trips). Chiller power
  follows the cooling load and the outdoor temperature; PUE about 1.27.
- **IT load**: a `profile` generator writes a capacity snapshot every 15 minutes (IT
  load around 1.15 MW with a midday peak, a weekend dip and growth as racks are
  installed); the IT load tag follows it with `latest()`.
- **Tables**: `incidents` (one per detected failure, resolved at the repair),
  `change_requests` (a calendar generator; a timer rule completes them after their
  window), `alarms` (EPMS and BMS alarms from state changes and a 15-minute rack inlet
  check above 27 degC), `capacity_snapshots`.
- **Story** "The CRAH that wore itself out": CRAH-3's chilled water valve actuator
  sticks at 35% (`hidden_cause` marker; the valve trend goes flat while the other units
  modulate and supply air runs 2 degC warm), the fan runs near full speed and its
  bearing degrades for five days, then fails; two hours earlier a PDU A3 firmware
  change moves Row C's load to the B side (`red_herring` on both PDU tags, with its
  change ticket and an alarm).
- **KPI bands**: the PUE KPI declares `expect: [1.2, 1.8]` and the IT load KPI
  `expect: [600, 1650]` kW (40–110 % of the hall's 1.5 MW).

## The biologics example

`examples/designs/biologics-suite.json` is **RiverbendBio**, a single-use monoclonal
antibody drug substance suite, 30 days of history:

- **Upstream**: a seed train (vial thaw, shake flasks, 50 L rocker, 500 L N-1; 11 days)
  scheduled from the bioreactor (it starts four days into each culture) feeds a 2000 L
  fed-batch production bioreactor: 14-day cultures in four phases with a temperature
  shift from 36.5 to 33 degC on day 5, VCD peaking near 20e6 cells/mL, viability falling
  to about 87%, a daily glucose feed sawtooth, titer about 5.4 g/L at harvest, then a
  36-hour turnaround (`culture -> turnaround when op.done`).
- **Downstream**: each harvest is clarified (disc-stack centrifuge and depth filters),
  captured on Protein A (UV, conductivity and pH by phase) and concentrated and
  diafiltered on a UF/DF skid into a drug substance lot (`DS-`), about 8-9 kg a batch.
- **Tables**: `batch_records`, `process_steps` (one per unit operation),
  `deviations` (holds from failed release or EM results, equipment failures, QA
  events), `samples` (daily in-process, environmental monitoring, release results),
  `material_lots` (basal medium receipts; a batch takes the newest), `capa`.
- **Story** "The batch that came in light": a basal medium lot from an alternate
  supplier is received (`hidden_cause` marker writing the `material_lots` row); the
  batch inoculated on it runs about 26% below normal titer, which shows only by
  joining its batch record to the lot; a DO probe drifts 9 points low for 2.5 days
  (`red_herring` on the probe's tag, with a minor deviation) while the redundant probe
  holds 40%; MSAT opens an investigation and a CAPA.

