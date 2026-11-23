# Plant design format (PlantSim 3.0)

A **plant design** describes one plant of any industry (manufacturing, life sciences,
food and beverage, industrial energy, data centers) so the 3.0 engine can run it on one
clock: its areas, assets and their state machines, material flows, people, failures,
tables, record rules, tags, quality checks, stories and KPIs. The AI writes designs in
the interview; people can write them by hand. 2.0 plant models (`kind: "plant"`,
[plant-simulation.md](plant-simulation.md)) are a different format and keep the 2.0
engine.

Status: Phase 1 of [the 3.0 plan](11232026_any-plant-design-engine/plan.md). The format
and its loader (`IndustrialDataSim.Core.Design.DesignLoader`) exist. Formulas are kept as
text and only checked for presence and length; Phase 2 compiles them. Nothing runs a
design yet.

Example: [examples/designs/steel-melt-cast-roll.json](../examples/designs/steel-melt-cast-roll.json)
(explained at the end).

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
  number is accepted as a constant formula (`"quantity": 1`). The formula language is
  defined in Phase 2; the steel example uses its draft notation (`normal(55m, 4m)`,
  `buffer.ladle_queue.free >= 150`, `signal('Cast.CC1.CastSpeedMpm')`, `if(a, b, c)`),
  which Phase 2 may still adjust.

## Top level

| Field | Meaning | Errors |
|---|---|---|
| `kind` | Always `"plant-design"`. | `design.invalid_kind` |
| `schemaVersion` | Always `1` (integer). | `design.unsupported_version` |
| `simulation` | PascalCase name, 3–40 letters or digits, for example `SteelWorks`. Tag root and Dataset name; lower case plus `_` prefixes every table (`steelworks_heats`). | `design.invalid_simulation` |
| `seed` | Non-negative integer. Same design, seed and anchor give the same history. | `design.invalid_seed` |
| `backfill` | History before the anchor, `1h`–`60d`. The plant starts at anchor minus backfill, rounded down to the minute. | `design.invalid_backfill` |
| `site` | `{ name, industry, description, timeZone }`. `timeZone` is an IANA id (`America/Chicago`) for local display; the engine runs in UTC. | `design.site.required`, `design.site.invalid_time_zone` |
| `units` | *optional*, 0–30 `{ id, name, dimension }`. `dimension`: `mass`, `volume`, `count`, `length`, `area`, `energy`, `power`, `time`, `temperature`, `pressure`, `flow`, `ratio`, `other`. Built-in units need no declaration: `kg`, `t`, `g`, `lb`, `L`, `mL`, `m3`, `gal`, `each`, `m`, `m2`, `kWh`, `MWh`. | `design.unit.invalid_dimension`, `design.unit.builtin_redeclared` |
| `materials` | *optional*, 0–40 `{ id, name, unit }`. Anything that moves: scrap, liquid steel, chilled water, cell-culture harvest, finished goods. A plant may have none (a data center hall). | `design.material.unknown_unit` |
| `areas` | 1–12 `{ id, name, process }`, `process`: `batch`, `continuous`, `discrete`, `service`. Every area needs at least one asset. | `design.area.invalid_process`, `design.area.no_assets` |
| `assets` | 1–60, see Assets. | |
| `buffers` | *optional*, 0–40, see Buffers. | |
| `operations` | *optional*, 0–100, see Operations. | |
| `demand` | *optional*, 0–20, see Demand. | |
| `people` | `{ shifts, roles, skills, people }`, see People. | `design.people.required` |
| `failures` | *optional*, 0–60, see Failures. | |
| `tables` | `{ core?, domain? }`, see Tables. | `design.tables.required` |
| `rules` | *optional*, 0–200, see Rules. | |
| `signals` | 1–600, see Signals. | |
| `quality` | *optional*, 0–30, see Quality. | |
| `stories` | 1–5, see Stories. | |
| `kpis` | *optional*, 0–20 `{ id, name, unit, formula }`. | |

## Assets

`{ id, area, name, type, parent?, states, initialState, transitions, attributes? }`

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
  wins when several fire at once.
- `attributes` *optional*: up to 20 name-to-value entries, names 1–40 letters, digits or
  `_`; values finite numbers or text up to 200 (`design.asset.invalid_attribute`).

## Buffers

`{ id, material, capacity, initial, from, to }`: a store of one material between
assets. Upstream assets in `from` fill it, downstream assets in `to` draw from it; an
empty buffer starves its consumers, a full one blocks its producers.

- `material`: a material id (`design.buffer.unknown_material`).
- `capacity` 0.001–1e9, `initial` 0–capacity (`design.buffer.initial_over_capacity`).
- `from`, `to`: 0–10 asset ids each (`design.buffer.unknown_asset`), not both empty
  (`design.buffer.unconnected`). An empty `from` is a stocked source (a scrap bay), an
  empty `to` a sink (a coil yard).
- Every asset in `from` must have an operation that produces the buffer's material, and
  every asset in `to` one that consumes it (`design.buffer.material_mismatch`, at the
  asset's position in `from` or `to`).

## Operations

`{ id, asset, mode, runsIn, consumes?, produces?, duration? | rate? | cycle?, phases?, lotPrefix?, recipeFrom? }`:
what an asset does with material while it is in one of the `runsIn` states.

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
    `phases` *optional* 0–12 `{ id, name, duration }` (batch only).
  - **continuous** `rate`: formula, rate units **per hour** (for example t/h of
    throughput); each flow quantity is the amount **per rate unit** (a yield ratio such
    as `0.985`).
  - **discrete** `cycle`: formula for one cycle; flow quantities are **per cycle**.
- `lotPrefix` *optional*: 1–8 upper-case letters, digits or `-` starting with a letter;
  the operation's outputs become lots `H000123` (`design.operation.invalid_lot_prefix`).
- `recipeFrom` *optional*: a domain table holding recipes (`design.operation.unknown_table`).

## Demand

`{ id, kind, table, every, quantity, material?, due?, fields? }`: a generator that writes
a row to `table` every `every`.

- `kind`: `orders` (customer orders; `material` required, `design.demand.material_required`),
  `dispatch` (utility dispatch calls), `profile` (a load curve such as IT load),
  `calendar` (scheduled entries) (`design.demand.invalid_kind`).
- `table`: a domain or core table (`design.demand.unknown_table`).
- `every`: `1m`–`30d` (`design.demand.invalid_every`).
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
  from demand or rules.
- `symptoms` *optional*: 0–6 `{ signal, change, leadHours 0.1–720 }`; `signal` is a tag
  (`design.failure.unknown_signal`); `change` is a formula over the warning fraction
  (0 at `leadHours` before the failure, 1 at the failure).
- Each failure mode will have its **own random stream** (Phase 3), so adding a mode does
  not shift the others.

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
| `lots` | `lot_id`, `material_id`, `operation_id`, `asset_id`, `quantity`, `unit`, `created_utc`, `completed_utc`, `status` |
| `lot_genealogy` | `genealogy_id`, `parent_lot_id`, `child_lot_id`, `quantity`, `linked_utc` (filled from Phase 4) |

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
  The engine reports values that leave it (Phase 5).

## Quality

`{ id, name, on, sampleEvery?, parameters, onFail? }`

- `on`: an event pattern; `sampleEvery` *optional* 1–1000 (every n-th event, default 1).
- `parameters`: 1–12 `{ name, unit, target, low, high, value }` with
  `low <= target <= high` and `low < high` (`design.quality.invalid_limits`); `value` is a formula.
- `onFail` *optional*: `{ holdTable, release, disposition }`; `holdTable` a domain table
  (`design.quality.unknown_table`), `release` a duration formula.

## Stories

1–5 `{ id, title, pitch, audienceLink, events }`; `audienceLink` says why this audience
cares. `events`: 1–12 `{ id, at, kind, target, parameters?, reveals? }`.

- `at`: signed duration relative to the anchor (`design.story.invalid_time`), from
  minus the backfill through `+72h` (the look-ahead window,
  `design.story.event_outside_window`).
- `kind`: `degrade`, `fail`, `shift`, `hold`, `red_herring`, `hidden_cause`, `note`
  (`design.story.invalid_kind`).
- `target`: an asset id, signal tag, failure id, operation id or material id
  (`design.story.unknown_target`).
- `parameters` *optional*: up to 12 entries of numbers, booleans or text up to 200
  (`design.story.invalid_parameter`).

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
transition_trigger_required, unknown_parent, parent_cycle, invalid_attribute);
`design.buffer.*` (unknown_material, initial_over_capacity, unknown_asset, unconnected,
material_mismatch); `design.operation.*` (unknown_asset, invalid_mode, unknown_state,
unknown_material, unknown_buffer, buffer_material_mismatch, buffer_not_connected,
no_material_flow, duration_required, rate_required, cycle_required, field_not_for_mode,
invalid_lot_prefix, unknown_table); `design.demand.*` (invalid_kind, unknown_table,
invalid_every, unknown_material, material_required, unknown_column); `design.people.*`
(required, shift_coverage); `design.person.*` (unknown_role, unknown_shift,
unknown_skill); `design.failure.*` (unknown_asset, unknown_skill, unstaffed_skill,
invalid_category, unknown_signal); `design.tables.required`; `design.table.*`
(unknown_core_table, invalid_name, reserved_name, core_name, name_too_long, unknown_key,
invalid_key_type); `design.column.*` (invalid_name, reserved_name, standard_column,
invalid_type); `design.rule.*` (unknown_table, core_table, invalid_action,
unknown_column); `design.event.*` (invalid_pattern, unknown_target); `design.signal.*`
(invalid_tag, duplicate_tag, unknown_asset, invalid_unit, invalid_type, invalid_sample,
invalid_noise, invalid_range); `design.quality.*` (invalid_limits, unknown_table);
`design.story.*` (invalid_time, event_outside_window, invalid_kind, unknown_target,
invalid_parameter); `design.formula.*` (required, invalid, too_long).

## The steel example

`examples/designs/steel-melt-cast-roll.json` is **SteelWorks**, a scrap-based mini-mill
("Corpus Christi Works"), 30 days of history:

- **Melt Shop** (batch): `EAF1`, a 150 t electric arc furnace, tap-to-tap about 55
  minutes in five phases (charge, bore-in, meltdown, refining, tap), tapping at
  1600–1650 °C, about 98 MW during meltdown; `LF1`, a ladle furnace (about 40 minutes
  per heat). Heats are lots `H…`.
- **Slab Caster** (continuous): `CC1`, a two-strand 150 mm slab caster at 1.0–1.6
  m/min, with its tundish `TUN1` as a child asset (sequence of about 14 hours, then a
  tundish change). Slabs are lots `S…`.
- **Hot Strip Mill** (continuous): walking-beam reheat furnace `RHF1` (soak zone about
  1265 °C), roughing mill `RM1`, six-stand finishing mill `FM1` (finishing about
  870 °C, exit gauge 2.0–9.5 mm), downcoiler `DC1` (coiling about 620 °C, coils of
  18–28 t, lots `C…`).
- **Cascade**: buffers `scrap_bay → EAF1 → tap_ladles → LF1 → ladle_queue → CC1 →
  slab_yard → RHF1 → furnace_discharge → RM1 → transfer_table → FM1 → runout_table →
  DC1 → coil_yard`. An EAF outage empties the ladle queue, the caster waits then turns
  around, the slab yard runs down and the hot mill starves.
- **Domain tables**: `heats`, `heat_chemistry`, `slabs`, `coils`, `rolling_schedule`,
  `customer_orders`, `quality_holds`, filled by seven rules (for example
  `operation.finished:eaf_heat` inserts a heat with tap weight, tap temperature,
  power-on minutes and energy).
- **Failures**: EAF electrode-arm hydraulics (with a falling-pressure symptom), electrode
  break, LF roof leak, caster segment-6 bearing (rising bearing temperature), nozzle
  clogging, reheat burner trip, F3 work-roll chock bearing (rising vibration), mandrel
  drive.
- **Story** "The bearing that keeps failing": F3's bearing fails three times in two
  weeks; a caster mold-level wobble at the same time is a red herring; the hidden cause
  is chock lubrication pressure drifting down since a pump seal change.

The design has no beverage concepts: products are materials with units, and orders
are rows of the plant's own `customer_orders` table.
