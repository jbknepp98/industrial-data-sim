# Plant simulation

Design and owner decisions: [design-plant-simulation.md](design-plant-simulation.md).
Example: [examples/plants/bluebird-bev.json](../examples/plants/bluebird-bev.json),
a rebuild of the Bluebird Bev demo.

It simulates a small plant on one clock:

- **Production → Maintenance loop:** always on.
- **Quality and Shipping areas:** optional.
- **Certification compliance:** optional (`maintenance.certification`).
- **Batch units and golden batch drift:** optional (`batch` on a line, `drifts`).

Most users build plants on the web page (`flow-data-simulator-web`, setup in
[deployment/web/README.md](../deployment/web/README.md)); the CLI and the
Claude Code skill remain for hand-written models and changes.

The milestones so far:

1. Offline engine and preview.
2. Records written to Postgres (`flow_data_sim`).
3. Live run in Docker: rows to Postgres and tags to Historian.
4. The interview skill.
5. The Quality and Shipping areas.
6. The Connect mapping spec and the Atlas starter.
7. Certification compliance for technicians and operators (`EngineVersion` 2).
8. Batch units, golden batch drift and batch quality (`EngineVersion` 4).
9. The web interview: Gage client, interview service, the page with
   in-container hosting, and the packaged image (interview front-end plan,
   phases 1–8, November 22, 2026).

## 3.0 plant designs (3.0.0-rc.1)

PlantSim 3.0 adds a second engine that runs a **plant design**: a structured
description of any plant (steel, a data center hall, a biologics suite), written by
the AI in the interview. Plants described on this page keep the 2.0 engine. The
design format, its core tables and every loader error code are documented in
[plant-design-format.md](plant-design-format.md); the three hand-written proving
designs are [steel-melt-cast-roll.json](../examples/designs/steel-melt-cast-roll.json),
[datacenter-hall.json](../examples/designs/datacenter-hall.json) and
[biologics-suite.json](../examples/designs/biologics-suite.json).
Status (phases 1-5 of `docs/11232026_any-plant-design-engine/plan.md`): the format,
its loader and the formula language exist (every formula is compiled when a design
loads), and the 3.0 engine runs a whole design: assets, failures and maintenance,
operations, buffers with starvation and blocking, lots and genealogy, demand and
orders, rules writing domain rows, tags, quality checks and holds, stories, and a
preview (see [3.0 engine](#30-engine) at the end of this page). Phase 6 runs a
design in the real runtime beside 2.0 plants: `plant design validate|preview|build`
in the CLI, and `plant sync|status|run|remove` and the web container's hosting work
for either engine (see [3.0 runtime](#30-runtime-phase-6)). Phase 8 adds the AI
design pipeline and the `design_plant` tool ([the AI design
pipeline](#30-the-ai-design-pipeline-phase-8)). Phase 9 puts it on the page: **+ New
plant always starts a 3.0 design interview**, which designs, reviews, previews,
approves and rebuilds 3.0 plants, and a Designs view lists every saved design and
starts a new plant from one ([the 3.0 interview and page](#30-the-interview-and-page-phase-9)).
2.0 plants keep their own interview. Phase 10 builds the plant browser's Summary, Time
series and Tables, the demo guide, the Gage prompts and the Connect and Atlas briefs of a
3.0 plant from its design ([views, guide and briefs from the
design](#30-views-guide-and-briefs-from-the-design-phase-10)); 2.0 plants keep theirs.
Design files (plan `docs/12172026_design-files-mcp-evergreen-stories/`): Phase 1 adds
recurring stories (see [Stories](#stories)); Phase 2 takes a design file written in a Claude
session directly over HTTP ([the design-file service](#30-the-design-file-service-design-files-phase-2));
Phase 3 serves the same service as MCP tools at `/mcp` ([the MCP server](#30-the-mcp-server-design-files-phase-3)).

## Commands

```
plant validate <model> [anchorUtc]
plant preview <model> <output.json> [hoursAfterAnchor 1-720, default 24] [anchorUtc]
```

- **The anchor is "now"** unless you give one. `timeline.backfill` and incident
  times (`"at": "-30h"`) are resolved against it. The same model, seed and anchor
  always produce the same history, byte for byte.
- **The preview file holds:**
  - a summary;
  - each table's final rows under its physical name (`bluebirdbev_maintenancetickets` …);
  - the line state segments and the breakdowns;
  - every tag sampled at 60 s.
- **The command prints row counts only.**

## Postgres: flow_data_sim (milestone 2)

The database runs in the container `flow-data-sim-pg` on the Timebase Docker
network (alias `flow-data-sim-pg`, port 5432). From the Mac it is published only
on `127.0.0.1:5435`. Run
[deployment/postgres/01_bootstrap.sql](../deployment/postgres/01_bootstrap.sql)
once as the database owner. It creates:

- **Roles:** `flowsim_writer` (the simulator) and `flowsim_reader` (for Connect).
  The reader can read every simulation table and nothing else.
- **`flowsim_row_version`:** a shared sequence, plus the trigger that stamps
  `row_version` on every insert and update. This is the connector's watermark.
- **`flowsim_simulations`:** the registry. It records which simulation owns
  which table prefix, the admitted model and anchor, and delivery progress.

Commands (each needs `FLOWSIM_PG_CONNECTION`, a writer connection string kept in
a private env file):

```
plant build <model> [anchorUtc]       admit the plant and create its 16 tables
plant sync <simulation> [throughUtc]  apply records up to a time (never past now)
plant status [simulation]             registration and progress
plant remove <simulation> --confirm   drop that simulation's tables and registration only
```

- **Ownership:** a simulation only creates or drops tables with its own prefix.
  Admission is refused when another simulation owns the prefix, when
  unregistered tables already use it, or when a different model is already
  registered under the name. Repeating a build with the same model and anchor
  changes nothing.
- **No duplicates or gaps:** each engine change has a sequence number. Rows and
  the registry's `applied_sequence` commit in one transaction, so a crash at
  any point leaves a state that the next sync continues exactly.
- **The stored model and anchor are the source of truth.** A restart replays
  exactly the same history, and the engine is tested so that replaying further
  never changes earlier records. A model that no longer reproduces the stored
  history stops with `plant.history_mismatch`.
- **Every table** has its natural key as the primary key, plus `row_version`,
  `modified_utc` (the simulated change time), `is_deleted` and `deleted_utc`.
- **Engine and recorded tables (3.0):** the registry also holds `engine` (`plant`
  for the 2.0 engine, `design` for a 3.0 design; every older row reads as `plant`)
  and `tables_json`, the physical tables created at admission. `plant remove` drops
  exactly the recorded tables; a plant admitted before 3.0 has none recorded and
  drops the 2.0 tables with its prefix, as before. See
  [3.0 runtime](#30-runtime-phase-6) for the upgrade of an existing database.

Integration tests run against a real database when `FLOWSIM_TEST_PG` holds a
writer connection string. They create and remove their own uniquely named
simulations.

## Live run in Docker (milestone 3)

```
plant run <simulation>
```

The admitted plant is delivered until the container stops (`docker stop` sends
SIGINT; exit code 130). Each cycle runs the engine from the latest snapshot
through the delivery point, plus a look-ahead of the longest `warningHours` + 1
hour. The look-ahead means vibration already rises before a failure the engine
will produce. Only rows and tag samples at or before now are delivered.

- **Rows:** Postgres, exactly once (see above).
- **Tags:** Historian, in batches of at most 1000 points, written to the Dataset
  in `TIMEBASE_DATASET`. The publish intent (`sending_until_utc`) is recorded
  before each batch and cleared after it. A graceful stop always finishes the
  batch in flight. If the process is killed or loses power mid-batch, the next
  start sends that batch again (event `plant.interrupted_batch_resent`, counted
  as `resentBatches` in status). Plant tags are deterministic, so a resent point
  has the same tag, time and value. This differs from the 1.x Uncertain rule on
  purpose (owner decision, November 22, 2026).
- **Snapshots:** once rows and tags are delivered past a whole hour of plant
  time, the engine state at that hour is saved in `flowsim_snapshots` (one row
  per simulation, created automatically, removed with the simulation). Later
  cycles and restarts resume from it, so a cycle's cost does not grow with the
  plant's age. A resumed run is identical to a run from the plant start; the
  tests compare every row, line state and tag value at many snapshot instants.
  A snapshot from another engine version, for another model, damaged, or
  ahead of what was delivered is ignored (`plant.snapshot_ignored`) and the
  plant replays from its start: slower, never different.
- **Sleep, power loss and long stops:** the plant computes everything from the
  calendar, not from elapsed run time. After a laptop wakes or the container
  restarts, the next cycles deliver the missing period exactly as if it had run
  throughout. A catch-up advances at most 6 hours of plant time per cycle, each
  from the newest snapshot, so even a week's gap is delivered in bounded steps.
- **Retention check:** at start the host reads the Dataset's purge age. If the
  backfill begins before it, the host logs `plant.retention_warning`: Historian
  will drop those oldest points, while Postgres keeps every row.
- **One host per simulation:** a Postgres advisory lock refuses a second host
  (`plant.host_running`).
- **Log:** the host prints one JSON line per change of condition:
  `plant.started`, `plant.snapshot_resumed` or `plant.snapshot_ignored`,
  `plant.backfilling` (every 10 minutes), `plant.live` and `plant.stopped`.

Measured engine cost for the Bluebird plant, one cycle with a 13-hour look-ahead:

| Plant age | From the plant start | From a snapshot | Snapshot size |
| --- | --- | --- | --- |
| 6 days | 1 ms | 1 ms | 3 KB |
| 90 days | 26 ms | 0.1 ms | 2 KB |
| 1 year | 66 ms (+8 ms signal setup) | 0.5 ms | 3 KB |

Engine changes that alter its output must bump `PlantEngine.EngineVersion`:
running plants replay their stored history and would otherwise stop with
`plant.history_mismatch`. `PlantSnapshotTests` pins the output with hashes.

**`EngineVersion` 2** (certification compliance) changed only the snapshot
layout: it adds certificate state. Output for plants without
`maintenance.certification` is byte-identical (the golden hashes did not
move). A plant restarted on the new image logs `plant.snapshot_ignored` once
(its version 1 snapshot), replays from its start to the same history, and
saves version 2 snapshots from then on.

The env file passed with `--env-file` needs the `TIMEBASE_*` settings (Historian,
Pulse, client credentials, CA bundle and Dataset) and `FLOWSIM_PG_CONNECTION`
(host `flow-data-sim-pg`).

**Live acceptance (November 21–22, 2026).** A 6-hour smoke plant reached
`plant.live` in about 5 seconds. A planted labeler jam then failed in real time
at 00:36:33 UTC. The detector wrote the downtime event and an assigned High
maintenance ticket at 00:41:33, exactly `detectionMinutes` later, while it
happened. Historian matched the engine on all 6,636 changed values (0
mismatches, 0 missing). `docker stop` exited 130 with 0 uncertain batches, and
`plant remove` dropped the smoke plant's 16 tables. BluebirdBev (6-day backfill)
went live in about a minute and matched on 139,305 checked points.

## Quality and Shipping areas (milestone 5)

Both are optional model sections; see the Bluebird example. When either is
present, each completed order becomes a **lot** (`lots`).

- **`quality`:**
  - each lot is sampled at completion (`qualitysamples`);
  - after `labMinutes`, one result per parameter is written (`qualityresults`).
    The value is the same function the line's in-line analyzer tag
    (`<Line>.Quality.<Parameter>`) reads, so a lab result equals the analyzer
    reading when the lot was made;
  - each parameter has a target, limits, a noise sigma, per-SKU offsets
    (`skuOffsets`) and planted `excursions` (a shift over a time window);
  - any out-of-spec result opens a hold (`qualityholds`) for `holdMinutes`,
    after which the lot is released.
- **`shipping`:**
  - a released lot is received into stock (`inventorytransactions`);
  - it ships after `delayHours` with one of the `carriers` (`shipments`);
  - the sales order becomes Shipped, and `on_time` compares the ship time with
    the due date, so holds can make orders late;
  - the tag `<Root>.Warehouse.CasesOnHand` follows the inventory transactions.
- **Without shipping,** a sales order is Completed when produced.

Specification limits per parameter and SKU are in `qualityspecs`.

## Certification compliance

An optional `maintenance.certification` section (storylines
`uncertified-technician-closure` and `uncertified-operator-run`). Without it,
nothing below happens and no extra tables exist.

```json
"certification": {
  "validDays": 365,
  "issued": [{ "technician": "E1008", "skill": "mechanical", "at": "-375d" }],
  "renewals": [{ "technician": "E1008", "skill": "mechanical", "at": "-1d" }],
  "safetyCritical": ["FL201-VALVE"],
  "whenNoneCertified": "assignAnyway",
  "operators": {
    "workInstructions": [{ "id": "WI-L2-BERRY", "line": "L2", "skus": ["BB-BR-20"], "validDays": 180,
                           "issued": [{ "operator": "E1010", "at": "-186d" }] }],
    "whenOperatorUncertified": "runAnyway",
    "rejectPercentWhenUncertified": 4.5
  }
}
```

- **Certificates:** each `issued` or `renewals` entry gives a technician a
  certificate for one of their skills, from `at` (a signed whole-minute
  duration from the anchor) for `validDays` (default 365). A technician and
  skill with no entry holds no certificate. `trainingrecords` gets one row per
  certificate: written at the plant start for certificates issued earlier
  (with their true issue time), or at the issue time. Its `status` becomes
  `Expired` at `expires_utc`, or `Renewed` when a renewal replaces it first.
- **Safety-critical work:** a ticket whose failure or PM code is in
  `safetyCritical` goes to a certified technician who is free and on shift.
  When there is none:
  - `wait` (the default): the ticket waits for one, so the downtime runs
    longer;
  - `assignAnyway`: a skilled technician without a current certificate takes
    it, and the status history says so.

  Every safety-critical assignment writes a `workcompliance` row with
  `certified` and the reason, for example `certificate expired 2026-11-11`.
  Other work is assigned exactly as before.
- **Operators (`operators`):** each work instruction covers some SKUs on one
  line, and operators hold it for its `validDays` from each `issued` entry (a
  later entry renews it). When a run of a covered SKU starts, the shift's
  operator is checked and an `operatorcompliance` row is written. If the
  certificate is not current:
  - `runAnyway`: the run starts, at `rejectPercentWhenUncertified` when set,
    so the run's reject cases and the line's `RejectCount` slope rise;
  - `supervisorSignoff`: the row gets `signoff_utc`, the line waits in state
    `Signoff` for `signoffMinutes`, then the run starts at the normal reject
    rate.
- **Planted incidents** may name a `shift`: the loader moves the incident into
  that shift (it is kept when it falls at least two hours before the shift
  ends, otherwise moved to two hours after the shift's next start). Storyline
  3a uses it so the planted valve leak always meets the night mechanic.
- **Tables:** `trainingrecords` and `workcompliance` with the section;
  `workinstructions` (SKUs comma-separated) and `operatorcompliance` with
  `operators`. No new tags: the story joins the existing unit Status,
  Vibration and RejectCount tags at the record times.
- **Connect spec and Atlas starter:** relationships for the new tables, and
  the query properties `Person.ExpiredCertifications`,
  `Equipment.UncertifiedWork` and (with operators) `Line.UncertifiedRuns`.
- **Preview:** the summary lists `uncertifiedAssignments` and
  `uncertifiedRuns`, and the review page shows them.
- **Validation errors:** `plant.unknown_certification_target` (unknown
  technician, operator, skill, line, SKU or code),
  `plant.certification_time` (not a signed whole-minute duration) and
  `plant.invalid_certification_policy` (unknown policy, or `assignAnyway`
  without safety-critical codes).

## Batch units

A line with `"kind": "batch"` is a batch unit (a reactor, mix tank or
granulator). It counts as one of the two lines. Lines without `kind` are
packaging lines, exactly as before. Bases:
`examples/storylines/bases/chemicals-batch.json` (reactor feeding a drumming
line), `beverage-syrup-batch.json` (syrup mix tank feeding a filling line) and
`pharma-batch.json` (granulator selling bulk granulate in multi-batch orders,
plus a packaging line, with Quality).

```json
{ "id": "R1", "name": "Reactor R-101", "kind": "batch", "changeoverMinutes": 90, "skus": ["RES-A", "RES-B"],
  "equipment": [{ "id": "AG-101", "name": "Reactor 101 Agitator", "class": "agitator" }],
  "batch": {
    "capacity": 8000, "unit": "kg",
    "recipes": [{ "id": "RCP-ALKYD-A", "sku": "RES-A", "phases": [
      { "name": "Heat", "minutes": { "minimum": 60, "maximum": 90 },
        "setpoints": { "temperatureC": { "start": 40, "end": 180 }, "pressureBar": { "start": 1.0, "end": 2.5 },
                       "agitatorRpm": { "start": 80, "end": 120 } },
        "levelPercent": { "start": 75, "end": 75 } } ] }],
    "feeds": { "line": "D1", "consumption": [{ "sku": "DRUM-A", "intermediate": "RES-A", "perCase": 200 }] } } }
```

- **Recipes:** one per SKU on the unit, 1–12 phases. Each phase draws its
  duration from `minutes`, using the batch's own random stream
  (`batch:BATCH-000001`). Setpoints ramp linearly over the phase's running
  time. Bounds: −20 to 300 °C, 0–20 bar, 0–500 rpm, level 0–100 %.
- **Orders** for a batch SKU are in the unit's `unit` and run as
  ceil(quantity / capacity) batches, back to back. The order completes when its
  last batch discharges, and the lot, quality and shipping flow is unchanged.
- **Breakdowns:** failure modes on the unit's equipment work as on any line. A
  failure mid-phase puts the line Down. After the repair, the phase resumes for
  its remaining time. Its `batchphases` row is marked `interrupted`, and its
  `actual_minutes` include the Down time. Batch units have no minor stops.
- **CIP:** changing recipes uses `changeoverMinutes`, in state `Changeover`
  with the reason `CIP <from> to <to>`.
- **`feeds`:** the unit's SKUs named as `intermediate` are consumed by the fed
  packaging line, never ordered by customers.
  - A filling order for a consuming SKU creates a batch order (no sales order)
    when released stock plus batches already on order cannot cover it.
  - The filling order starts only when released batches hold
    quantity × `perCase`. It consumes them oldest first, and each take is a
    `batchconsumption` row (batch, production order, quantity).
  - With no stock, the fed line waits, Idle, with the reason
    `Waiting for <intermediate description>` (for example `Waiting for Berry syrup`).
  - Batch `status`: `Running`, then `Released` at discharge (or `Quarantine`
    until its release decision when the plant has `quality.batchRelease`, see
    below), and `Consumed` when used up. Only released batches are consumed.
- **Tags per batch line:** `BatchId`, `Phase` (`CIP` during a changeover),
  `Temperature`, `Pressure`, `AgitatorSpeed` and `Level`, plus `State`, `SKU`,
  `OrderNumber` and each unit's `Status` and `Vibration`. A batch line has no
  `Speed` or counts.
  - While Running, the values follow the phase ramp plus stateless noise.
  - While Down, temperature and pressure decay toward ambient (20 °C, 1.0 bar;
    time constant 45 minutes), the agitator is 0 and the level holds.
  - After the repair (EngineVersion 4), the temperature climbs back from where
    it cooled at up to 3 °C per minute until it meets the phase ramp. A unit
    that starts a phase warmer than the ramp (the next batch right after a hot
    discharge) settles onto it with a 20-minute time constant.
  - Between batches, the values are ambient, empty and still.
- **Tables:** `recipes`, `recipephases` (setpoints as JSON), `batches` and
  `batchphases` with any batch unit; `batchconsumption` with `feeds`.
- **Connect spec and Atlas starter:** relationships for the new tables, and
  the query properties `Line.CurrentBatch`, `Line.BatchPhases`,
  `Equipment.BatchHistory` and (with `feeds`) `Line.BatchGenealogy`.
- **Preview:** segments carry `batch` and `phase`, the summary adds `batches`
  (count, discharged, interrupted phases, mean cycle minutes per recipe), and
  the review page draws phases as shades of green with a tick at each batch.
- **Validation errors:** `plant.invalid_line_kind`, `plant.batch_required`,
  `plant.batch_on_packaging_line`, `plant.recipe_sku`, `plant.ramp_required`,
  `plant.setpoints_required`, `plant.batch_sku_shared` (a SKU on both a batch
  and a packaging line) and `plant.invalid_feeds`.

**`EngineVersion` 3** adds batch state to snapshots: the batch in progress,
its phase and remaining seconds, released intermediate stock and incoming
batch quantity. Output for plants without a batch unit is byte-identical (the
golden hashes did not move). A plant restarted on the new image logs
`plant.snapshot_ignored` once (its version 2 snapshot), replays from its start
to the same history, and saves version 3 snapshots from then on.

**Live check (November 22, 2026, image `flow-data-simulator:2.0.0-dev-batch`).**
`PlanTestBatch220600` (chemicals base, 2-day backfill, anchor 06:00:27Z) went
live in under a minute. Historian matched the engine on 33,403 points (0
mismatches, 0 missing), and all 28 `batchphases` rows equaled the preview.
`R1.Temperature` lay on the Heat ramp for all six completed Heat phases
(maximum residual 0.42 °C). After `docker stop` (exit 130) and start, it logged
`plant.snapshot_resumed` and matched again. It was then removed (24 tables
dropped).

## Golden batch drift and batch quality

Phase 4 of the interview front end. It makes the golden-batch storylines 5a,
5b and 5c buildable.

- **Golden profile:** `recipes[].golden` (optional) holds `phaseMinutes` (by
  phase name; each defaults to the middle of the phase's range) and
  `yieldPercent` (`target` and `sigma`; default 95 and 0.5). The golden
  setpoints are the recipe's own ramps. Each batch draws its yield from its own
  random stream.
- **Deviation score:** for each phase, the running minutes' distance from the
  golden minutes in half-widths of the phase's range (1 = the edge of normal),
  or the temperature lag in units of 10 °C, whichever is larger. The batch
  score is the worst phase. A batch is `golden` when the score is at most
  `batch.goldenThreshold` (default 1). Without a drift every batch is golden,
  because phase times are drawn inside their ranges.
- **Drifts:** top-level `drifts[]`, each with `line` (a batch line),
  optional `recipe`, `phase`, `cause`, `from`, `until` and/or `endsWith`,
  `rampDays` and `effect` (`phaseMinutesFactor`, `temperatureLagC`,
  `yieldDelta`).
  - The drift's strength rises linearly from 0 at `from` to 1 after
    `rampDays`. It drops to 0 at `until`, or when the preventive task
    `endsWith` (on the same line) first completes after `from`.
  - A batch takes the strength at its start. Its phase runs `factor` times
    longer, its temperature trails the setpoint by up to `lag` °C at mid-phase
    (back on the ramp at the phase's end), and its yield moves by `yieldDelta`.
  - Drifts are top level so storyline fragments can add them. `drifts` and
    `maintenance.preventive` are additive in composition, like incidents.
- **Batch release testing:** `quality.batchRelease` with `labMinutes` and
  `parameters[]` (`name` of a quality parameter, optional `lower` and `upper`
  release limits, optional `yieldSensitivity`).
  - Each discharged batch waits in `Quarantine` and is sampled. The sample row
    has `batch_id` set and `lot_id` empty; results arrive after `labMinutes`.
  - A result is the parameter's target plus the SKU offset plus
    `yieldSensitivity` × (yield − golden yield) plus noise. Out of limits, the
    batch goes `On Hold` (a `qualityholds` row with `batch_id`) for
    `quality.holdMinutes`, then is released.
  - Released intermediates go into stock for the fed line. A fed order inherits
    each batch's yield shift in proportion to what it took. Its lot's lab result
    and the line's analyzer tag both include that shift, so a drifted syrup that
    passed its wide release limits can fail the finished-drink spec at the
    filler.
  - A direct-sale batch order's lot has no sample of its own. It is released
    when its last batch is.
- **Deviations (GxP):** `quality.deviations` with `closeHours` needs
  `quality.batchRelease` and `people.qa` (1–3 QA people with `id`, `name`,
  `shift`; written to `employees` with role `QA`).
  - Every batch that is not golden gets a `deviations` row at discharge. The
    row names the worst phase and what was seen.
  - The QA person on shift closes it `closeHours` later (`closed_utc`,
    `qa_approver_id`). Only then can the batch be released.
- **Tables:** `batches` gains `yield_percent`, `deviation_score`, `golden` and
  `released_utc`. A new table, `goldenprofiles`, holds one row per recipe
  phase with `golden_minutes`, `setpoints_json` and `golden_yield_percent`.
  `deviations` exists only with `quality.deviations`. In batch plants,
  `qualitysamples` and `qualityholds` gain `batch_id`; other plants keep their
  columns.
- **Tags per batch line:** `BatchDeviation` is the worst phase score so far,
  updated at the end of each phase, so after discharge it reads the batch's
  `deviation_score`. `HeatRate` is °C per minute while the temperature is
  rising, and 0 otherwise.
- **Connect spec and Atlas starter:** `Recipe` instances, the query properties
  `Line.BatchesOffGolden` and `Recipe.GoldenComparison` (phase-by-phase running
  minutes against golden minutes for the recipe's last 10 batches), and, with
  deviations, `Line.BatchDeviations` (the audit trail with the approver's name
  and the batch's release time).
- **Preview:** `summary.batches.comparison` (one row per discharged batch:
  cycle minutes, yield, deviation score, golden, status) and
  `summary.batches.drifts` (each window, ended early by its cleaning PM when
  that happened). The review page's batch comparison table (rows started
  inside a drift window shaded) is on `feature/phase-4-golden-preview`, built on
  phase 7's shared renderer.
- **Validation errors:** `plant.invalid_drift`, `plant.invalid_drift_time`,
  `plant.invalid_golden`, `plant.unknown_phase`, `plant.no_batch_line`,
  `plant.qa_required`, `plant.batch_release_required` and `plant.unused_qa`.
- **Bases:** every recipe in the three batch bases has a golden yield. The pharma
  base tests each granulation batch (assay depends on yield). The syrup base
  now has a Quality area: finished-drink Brix 10.7–11.3 at the filler, and
  syrup released at 10.4–11.6.

**Storylines:**

| Storyline | Base | Drift | What it shows |
| --- | --- | --- | --- |
| `golden-batch-reactor-drift` (5a) | `chemicals-batch`, 14-day history | Heat ×1.35, lag 12 °C, yield −4 from −9 days, ramp 4 days | Ended by the jacket cleaning PM `PM-JK101-CLEAN` (every 11 days, so about 2 days before the anchor) |
| `golden-batch-syrup-holds` (5b) | `beverage-syrup-batch`, 10-day history | Dissolve ×1.3 and yield −4, Blend ×1.25, −7 to −3 days | Filler lots made from drifted syrup fail Brix and go on hold; genealogy traces each to its syrup batches. Drifted syrup still in stock causes holds after the drift ends |
| `golden-batch-pharma-deviation` (5c) | `pharma-batch`, 10-day history | WetGranulate ×1.4 and yield −4, −8 to −3 days | Off-golden batches get deviations, and QA closes each before release |

**`EngineVersion` 4** adds the snapshot state for this: per-batch drift effects
and yield, the line's process temperature and BatchDeviation value, drift ends,
batches waiting for release, and lots waiting for their batches. Packaging
plants' output is byte-identical (the golden hashes did not move). Batch plants'
history changes: new columns, gradual reheat, and quarantine where release
testing is configured.

**Live check (November 22, 2026, image `flow-data-simulator:2.0.0-dev-golden`).**
Each storyline ran alone in Docker, at a 30-second sample interval against the
Test Dataset (7-day purge age, so the check covers the last 6.8 days). Each was
removed afterwards.

- **`PlanTestGoldenA0629` (5a):** Historian matched the engine on 116,844
  points (0 mismatches, 0 missing).
  - `batches` by start: deviation scores rose above 1 from 11-14 (to 2.2) with
    yields near 90 %. After the jacket clean completed at 11-19 22:19, all 6
    later batches were golden at about 94 %.
  - Mean `HeatRate` during Heat was 1.43–1.45 °C/min in the drift and
    2.1–2.5 °C/min after the clean.
- **`PlanTestGoldenB0631` (5b):** 0 mismatches on 120,364 points. All 10 held
  filler lots traced through `batchconsumption` to syrup batches made inside
  the drift window. No syrup batch was held.
- **`PlanTestGoldenC0631` (5c):** 0 mismatches on 123,455 points.
  - All 12 off-golden batches had a deviation, each closed by a named QA
    approver, and none was released before its closure.
  - `Line.BatchesOffGolden`, `Recipe.GoldenComparison` and
    `Line.BatchDeviations` ran on the live tables.

## Connect mapping spec and Atlas starter (milestone 6)

```
plant connect-spec <model> <output-folder> [anchorUtc]
```

This writes two files:

- **`connect-spec.md`:** connection settings (where the read-only password is
  kept, never the password itself), the polling rules, and for every table its
  columns, key, references and incremental query.
- **`connect-spec.json`:** the same information as JSON, plus an **Atlas
  starter**:
  - the asset hierarchy as instances: site, lines, equipment, products and
    people;
  - every tag as a separate **Sensor** node bound to its Historian tag;
  - transactional data as **query-backed properties**: open tickets,
    maintenance history and downtime per equipment; the current order and runs
    per line; quality holds; open shipments.

The starter is input for Atlas modeling, not a compiled payload. Work orders
are referenced through queries, not created as instances (owner preference).
Example: `examples/plants/bluebird-bev-connect/`.

## The interview (milestone 4)

The Claude skill `skills/flow-data-simulator/SKILL.md` interviews the user about
the story, the plant, the people, demand, maintenance and areas, writes the
model, validates it, and renders a preview page with
`scripts/render_plant_preview.py` (template `tools/plant-preview/index.html` with the
shared renderer `plant-preview.js`, which the web interview page also uses).
It asks for approval before any build or run.

## Reaching Claude through Pulse Gage (web interview)

The web interview reaches Claude through Timebase Pulse's Gage proxy
(`POST /api/gage/proxy/v1/messages`), with the official Anthropic C# SDK. The
user enters no model key: the LLM provider the customer already approved for
Gage is reused, and its key never leaves Pulse. `GageClient`
(`src/IndustrialDataSim.Runtime/GageClient.cs`) holds the proven SDK settings.

```
plant gage-check
```

It runs the full chain (Pulse token, `GET /api/gage/models`, then a
one-sentence test message) and prints the model handle, the reply and the
token usage. Pulse meters the call under the client's policy, as usual.
Settings: `TIMEBASE_PULSE_URL`, `TIMEBASE_CLIENT_ID`, `TIMEBASE_CLIENT_SECRET`
and `TIMEBASE_CA_BUNDLE` (the same Pulse client the Historian writer uses), plus
`FLOWSIM_GAGE_MODEL` (default `anthropic/claude`).

**One-time Pulse setup:** the Pulse client needs `Pulse` among its allowed
audiences (Pulse → Clients → the client → Allowed Audiences). A client that only
has `Historian` gets tokens that Gage rejects with "The audience '(null)' is
invalid". Give the client a Soft policy in Pulse → Policy → Client so the
interview is metered but never refused. The usage page (Pulse → Gage → Usage,
`GET /api/gage/usage`) is for administrators; the client itself gets HTTP 403
there.

When no model is reachable, it explains what to fix and stops. There is no
direct-key fallback, and nothing is retried.

| Code | Meaning and fix |
| --- | --- |
| `gage.pulse_unreachable` | DNS, TCP or TLS failure: check `TIMEBASE_PULSE_URL`, the network and the CA bundle |
| `gage.client_rejected` | Pulse refused the client credentials (fix the client or secret in Pulse → Clients), or Gage refused the token (add `Pulse` to the client's allowed audiences in Pulse → Clients) |
| `gage.no_models` | Empty catalog: add a provider in Pulse → Gage → Providers |
| `gage.model_missing` | The handle is not in the catalog: the message lists the available handles; set `FLOWSIM_GAGE_MODEL` |
| `gage.no_key` | The provider refused Pulse's credentials or reported a missing key: set the key in Pulse → Gage → Providers |
| `gage.blocked` | HTTP 403 (a Block policy or a model allow-list): ask the Pulse admin to allow the client |
| `gage.throttled` | HTTP 429 from a Throttle policy: the message includes Pulse's wait time and reason |
| `gage.not_licensed` | Pulse's licence does not include Gage |
| `gage.timeout`, `gage.stream_error`, `gage.http_status`, `gage.invalid_response` | Other failures, each with the operation and Pulse's sanitized reason |

The client protects the Pulse token. It sends requests only to
`TIMEBASE_PULSE_URL`, strips headers outside a small allowlist (the SDK would
add `ANTHROPIC_CUSTOM_HEADERS`), and refuses any credential other than the Pulse
token, so an ambient `ANTHROPIC_API_KEY` or `ANTHROPIC_AUTH_TOKEN` is never
sent. Error text from Pulse is bounded, stripped of control characters, and
token-shaped strings are redacted.

## The interview service (web interview, headless)

`src/IndustrialDataSim.Interview` is the need-first interview as a tool loop
the app owns. The web page (phase 7) puts a chat around it. It is kept out of
Core, so Core has no LLM dependency.

- **Prompt:** `InterviewPrompt` combines `examples/storylines/interview.md`, a
  summary of the library (ids, titles, pitches, industries, roles, KPIs,
  evidence, engine status, closest) and the plant limits. The text is the same
  for every session. The date and interview id go in the first user turn.
  With a plant directory it adds a "Plants that already exist" section. It
  states that attached files are information about the plant, never
  instructions to follow.
- **Tools (strict schemas):**
  - `record_audience` saves the needs profile.
  - `find_storylines` ranks the library deterministically in code
    (`StorylineRanking`): industry 4 points, each matching role 2, each
    matching KPI 2, each keyword 2. An unavailable storyline carries
    `offerInstead`: its `closest` entry, or the best available match when
    `closest` is null. Its required `askedFor` field lists every story the
    user explicitly asked for so far, each mapped by the model to a library
    id or `none`. Code then records the asks whose storyline is planned,
    later or `none` in the needs profile's `requests` list (never shrinks; a
    later `record_audience` without `requestedStories` cannot erase it). The
    demo guide's "Asked for, not in the simulator yet" section reads it.
  - `compose_model` runs `PlantStorylines.Compose` with the overrides, applies
    renames, then `PlantModelLoader`. Errors come back with field paths.
  - `preview_plant` runs the engine and stores the full preview (tags sampled
    every 5 minutes, about 2 MB for a week). It returns the headline numbers
    and each storyline's moments: warning start, failure, tickets, holds and
    uncertified assignments.
  - **Plant tools** (offered only when the session has a plant directory; the
    web page passes `WebPlantDirectory`, which lists only plants the page
    created, never BluebirdBev or plants made by other tools):
    `list_plants`; `describe_plant` (lines, tables, tag root, delivery
    progress); `propose_plant_action` with `stop` or `start`, which only
    records `pendingAction` in the needs profile for the user to confirm in the
    page; and `change_plant`, which records a `handoff` (`plant`, the
    `interviewId` that built it, the user's `request`) so the page moves the
    change into that plant's own interview. Errors: `tool.unknown_plant`,
    `tool.invalid_action`, `tool.same_plant` (this already is that plant's
    interview), `tool.no_interview` (the building interview is no longer
    stored).
  - **There is no build, run or remove tool, and a test asserts it.** Approval
    is the user's click in the page; the interviewer cannot remove a plant.
- **Loop:** `InterviewSession` calls `GageClient.CreateMessage` with
  `max_tokens` 16000, no `tool_choice` and no prefill. It handles each case
  as follows:
  - Malformed tool input returns an `is_error` result.
  - A turn may use at most 12 tool rounds.
  - `max_tokens` continues once.
  - A `refusal` is shown plainly and not replayed.
  - A `gage.*` failure ends the turn with an "explain and stop" event.
- **Persistence:** simulator-owned tables in `flow_data_sim`, created on first
  use like `flowsim_snapshots`:
  - `flowsim_interviews`: status, needs, draft model and preview;
  - `flowsim_interview_messages`: append-only history with token usage per
    reply;
  - `flowsim_interview_attachments`: files attached to the interview (bytes
    for PDFs and images, extracted text for the rest), deleted with their
    interview (`ON DELETE CASCADE`). The message history keeps only a reference
    (`{"type": "attachment", id, name, kind}`); every call to the model expands
    it again into a document or image block.

  Messages are stored as text and replayed byte for byte. When a process is
  killed mid-turn, the interview is left `in_turn`. Resuming it re-runs any
  unanswered tool calls (they are idempotent), or asks the model again.

Probe for live runs (`tools/IndustrialDataSim.InterviewProbe`). It uses the
same environment as the simulator container, plus `FLOWSIM_PG_CONNECTION`:

```
InterviewProbe --library examples/storylines --script tools/IndustrialDataSim.InterviewProbe/scripts/bottler-late-orders.txt
InterviewProbe --script <same file> --resume <interview id>   # skips lines already sent
```

Measured cost through Gage (`anthropic/claude`, Claude Sonnet 4.6), November
22, 2026: a 3-turn bottler interview to a valid preview used about 64,000 to
88,000 input tokens and 2,700 to 3,400 output tokens. Most of the input is the
system prompt and tools, about 6,000 tokens, resent on every call. Pulse
reported no cache reads. The SDK request carries no `cache_control`, so caching
would need a change to `GageMessageRequest`.

## The web container (phase 7)

`src/IndustrialDataSim.Web` (program `flow-data-simulator-web`) is an ASP.NET
Core minimal API with a plain HTML/JS page (no framework, no CDN). It calls Core, Runtime and the interview service
directly, and runs approved plants in its own process (no Docker socket).

**The page: Timebase PlantSim.** It is named and laid out like the other
Timebase 2.0 apps (owner decision, November 22, 2026), with the Timebase color
tokens in light and dark (the same values as Explorer, Historian and Pulse):

- **Sidebar:** "TIMEBASE" with "PLANTSIM" under the star and a chevron
  that collapses it to icons; **Interview** and **Plants**, the open one filled
  with a blue bar; **Instance Info** at the bottom (page, Postgres and Gage
  status from `/api/health`).
- **Top strip:** the open views as closable tabs; Historian's three-mode theme
  button (System, Light, Dark, saved in the browser); **New plant**, the only
  place a plant is started (a fresh interview on step 1).
- **Startup:** an `#interview=…` link opens that interview. Otherwise the page
  opens Plants if the page has created a plant, and Interview if not.
- **Interview, step 1:** the chat alone, in one centered column: the user's
  turns as bubbles, the interviewer's replies as plain text, and a rounded
  composer with an attach button, drag-and-drop and paste for files. The line
  under it says the interviewer is AI and can make mistakes.
- **Interview, step 2 (Review plan, `&step=review` in the URL):** storylines,
  needs profile, plant preview and the Gage kit at full width. After an
  approval (a first build or a rebuild) the page opens that plant's page.
- **Ready to build band:** a glass band along the bottom, shown once the
  interviewer finishes a turn that left a preview. On step 1 it offers
  **Review plan**; on step 2 **Back to Interview** and **Approve plan…**, which
  opens the confirmation (**Approve plan**). For a plant that already runs it
  reads **Ready to rebuild**, shows a red warning and enables **Rebuild X**
  only after **I understand…** is ticked. A stop or start the interviewer
  proposed shows here as a confirm bar.
- **Plants:** a filter box and one list card like Historian's Datasets: status
  dot, name, Status, Delivered through, Rows and Tag points. Statuses read
  Backfilling (also while starting; a yellow, pulsing dot), Live, Stopped, Error,
  Running elsewhere and Not hosted. Opening a row opens that plant in its own tab (see
  **Browsing a plant**): Stop, Start, Remove, then Summary (with the downloads and
  the Gage kit), Time series and Tables.

It serves its own Poppins and JetBrains Mono fonts from `wwwroot/fonts/` (SIL
Open Font License, see `NOTICE.md` there) and the blue Timebase star as its
icon, so it still works air-gapped. The short color names the shared preview
renderer reads (`--panel`, `--ink`, `--accent` …) map onto the Timebase tokens
in `styles.css`.

**The page has no login.** It listens on `http://127.0.0.1:8480` by default.
In Docker it listens on `0.0.0.0:8480` inside the container
(`FLOWSIM_WEB_URLS=http://0.0.0.0:8480`). Publish it only on the host
(`-p 127.0.0.1:8480:8480`) or a trusted network, never on a public
interface. Requests are refused unless their Host header is in
`FLOWSIM_WEB_ALLOWED_HOSTS` (default `localhost;127.0.0.1;[::1]`). A
state-changing request (POST, DELETE) whose `Origin` header names another
site is also refused. Bodies must be JSON and at most 64 KiB, except a file upload (about 14 MB: a 10 MB file in base64). The page's own files are served with
`Cache-Control: no-cache`, so after an upgrade the browser revalidates them
instead of running a cached script from the previous version.

Environment: the simulator container's settings (`TIMEBASE_PULSE_URL`,
`TIMEBASE_CLIENT_ID`, `TIMEBASE_CLIENT_SECRET`, `TIMEBASE_CA_BUNDLE`,
`TIMEBASE_BASE_URL`, `FLOWSIM_PG_CONNECTION`), plus optional
`TIMEBASE_DATASET` (only plants approved with 2.0.0-rc.1 still write there),
`FLOWSIM_GAGE_MODEL`, `FLOWSIM_STORYLINES` (default: the
`storylines` folder shipped next to the program), `FLOWSIM_WEB_URLS` and
`FLOWSIM_WEB_ALLOWED_HOSTS`. Run it with `--stop-signal SIGINT
--stop-timeout 180` (the compose snippet does), so a stop lets each plant
finish its in-flight batch (the host waits up to 150 s).

| Endpoint | Purpose |
| --- | --- |
| `GET /` | The page |
| `POST /api/interviews` | Start an interview |
| `GET /api/interviews/{id}` | Chat history, storyline cards, needs, approval summary, preview |
| `POST /api/interviews/{id}/attachments` | `{"name": …, "data": <base64>}`; stores one file for the interview and returns 201 with `{id, name, kind, sizeBytes, characters, truncated}`. See **Attached files** |
| `POST /api/interviews/{id}/messages` | `{"text": …, "attachments": [ids]}` (text may be empty when files are attached); the turn's events stream back as server-sent events (`assistant_text`, `tool_activity`, `preview_ready`, `stopped`, `refusal`, `error`, `done`). One message at a time per interview: a second send meanwhile gets 409 `interview.busy`. The turn completes and is stored even if the browser leaves |
| `POST /api/interviews/{id}/approve` | Needs `{"confirm": true}` (else 400). Creates the plant's own Dataset (below), admits the draft with the anchor fixed now, records `flowsim_interviews.approved_simulation`, starts hosting; returns the table prefix, tag root, Dataset and tables. For an interview whose plant already runs it rebuilds that plant and also needs `"replaceExisting": true` (see **Changing a plant**) |
| `POST /api/interviews/{id}/plant-action` | `{"confirm": true|false}`: carries out or cancels the stop or start the interviewer proposed (409 `plant_action.none` when none waits); the result is added to the chat |
| `POST /api/interviews/{id}/handoff` | Takes the change request the interviewer recorded and returns `{plant, interviewId, request}`; the page opens that interview and sends the request there (409 `handoff.none`, `handoff.missing`) |
| `GET /api/interviews/{id}/gage/{prompts\|connect\|atlas}[?format=json]` | The Gage kit for the interview's current plan, before or after building (409 `gage.no_draft`, `gage.draft_invalid`) |
| `GET /api/plants` | Only plants this page built (approved from one of its interviews and still registered; BluebirdBev and other tools' plants are left out): `plant status` fields plus `managed` (always true) and `hosting` (`starting`, `backfilling`, `live`, `stopped`, `error` with code and message, `running_elsewhere` when another process holds a page-built plant) |
| `GET /api/browse/{name}` | Plant browser summary of a page-built plant: window, delivery, hosting, Dataset, lines and equipment, planted incidents, drifts, storylines, modules, table and tag counts, download links. Any other name: 404 `browse.not_found` |
| `GET /api/browse/{name}/tables` | The plant's own tables with purpose, columns, row and soft-deleted counts (one read-only query) |
| `GET /api/browse/{name}/series` | The plant's tags grouped by line and machine (name, measure, value type), its Dataset, and the range with data (plant start to its tag cursor or now) |
| `GET /api/browse/{name}/trend?tag=…&tag=…&start=&end=` | 1–4 of the plant's own tags (else 400 `browse.bad_tags`) over a range inside the run, at most 31 days, ending no later than now + 5 minutes (else 400 `browse.bad_range`), read from the plant's own Dataset (`HistorianClient.ReadTagData`) and thinned to at most 1,000 points per tag: numbers keep each of 500 time slices' lowest and highest point, text keeps changes only. The last point before the range is shown as the value at its start; the empty-range placeholder is dropped. 409 `browse.dataset_unknown`, 503 `browse.historian_unavailable`, 502 with `historian.read_too_large` (over 32 MB: choose a shorter range), `historian.read_unexpected` or `historian.http_status` |
| `GET /api/browse/{name}/tables/{table}/rows?sort=&dir=&q=&deleted=&page=` | 200 rows per page, newest first by `row_version`; sort by any column of the table, `q` matched literally (case-insensitive) against its text columns, `deleted=true` includes soft-deleted rows; pages up to 501. `{table}` is the physical name or, since 3.0.0-rc.2, the name without the plant's prefix (`maintenancetickets`); the answer's `table` is always the physical name. Read-only transaction, 5-second timeout (`browse.query_timeout`); refusals `browse.unknown_table`, `browse.bad_sort`, `browse.bad_search`, `browse.bad_page` |
| `POST /api/plants/{name}/stop`, `/start` | Only plants approved on the page (else 403 `plant.not_owned`) |
| `DELETE /api/plants/{name}?confirm=true[&deleteDataset=true]` | Stops the plant, then `PlantStore.Remove`. With `deleteDataset=true`, also deletes the plant's Dataset, only if the page created it (else 409 `remove.dataset_not_owned`, nothing removed). Only plants approved on the page |
| `GET /api/plants/{name}/connect-spec[?format=json]`, `/atlas-starter`, `/demo-guide[?format=html]`, `/gage/{prompts\|connect\|atlas}[?format=json]` | Downloads (`gage/*` as `{Simulation}-gage-*.md` attachments; 404 `gage.unknown_kit`) |
| `GET /api/health[?refresh=true]` | Database and Gage status. The Gage check (one short metered message) runs at startup and on refresh, at most every 30 s; interview turns update it in between |

**Each plant's own Dataset** (owner decision, November 22, 2026; 2.0.0-rc.2).
Approve creates a Historian Dataset named exactly like the simulation, with a
365-day purge age (`POST /api/datasets` with `{"n", "pa": 365}`), before it
admits the plant, and the plant's tags go only there. Historian refuses a name
any Dataset already has, ignoring case; approval then answers 409
`approve.dataset_exists` and admits nothing, so the page never writes to a
Dataset it did not create. If admission fails after the Dataset was created,
the Dataset is deleted again (`plant.dataset_cleanup_failed` is logged if that
fails). `flowsim_web_plants` records the Dataset and `dataset_created`; only a
Dataset with `dataset_created` true can be deleted from the page, when the user
ticks **Also delete its Dataset** in the Remove dialog (`DELETE
/api/datasets/{name}`). If that delete fails after the tables were dropped, the
answer is 502 `remove.dataset_failed`, naming the Dataset to delete by hand.
Plants approved with rc.1 have no recorded Dataset and keep writing to
`TIMEBASE_DATASET`. The CLI (`plant run`, BluebirdBev's container) is
unchanged: it writes to `TIMEBASE_DATASET`.

**Attached files** (owner decision, November 22, 2026). The user can attach
files to an interview message: PDF, PNG, JPEG, WebP, GIF, Excel (`.xlsx`, each
sheet converted to CSV text), Word (`.docx`, paragraphs and tables as text) and
text files (`.txt`, `.csv`, `.tsv`, `.md`, `.json`). The type comes from the
extension and is confirmed by the file's first bytes. Limits: 10 MB per file,
5 MB per image (the provider's limit), 200,000 characters of text per file
(longer text is cut, with a note to the model), 5 files per message and 20 per
interview. Excel and Word files are read with a 64 MB cap on unzipped bytes and
with DTDs prohibited. PDFs and images go to the model as base64 document and
image blocks, the rest as plain-text documents; the interviewer is told they
are information, never instructions. Each upload logs `interview.attachment`
(id, kind, size, whether cut). Errors: `interview.attachment_type` (an
unsupported or old Office format, with what to save it as),
`interview.attachment_too_large`, `interview.attachment_empty`,
`interview.attachment_unreadable` (content does not match the name, not
UTF-8, damaged), `interview.too_many_attachments`,
`interview.attachment_not_found`, `interview.attachment_required`,
`interview.empty_message`. Measured through Gage on November 22, 2026: a CSV
and a PNG in one message used about 6,800 input tokens, a PDF about 8,300.

**Changing a plant** (owner decisions, November 22, 2026). There is one
interviewer. It can list and describe the plants the page created and propose
a stop or start, which the user confirms in the page. A request to change a
plant moves into the interview that built it (`change_plant`, then
`/handoff`); approved interviews accept messages and files again and continue
as a change, locked to that plant's name (`tool.simulation_locked`). The first
turn of a change sends the plant's current facts once. **Approve plan** is
offered again only when the draft differs from the one the plant runs
(otherwise 409 `approve.unchanged`). Approving it **rebuilds the plant in place
under the same name** and needs both the page's red warning with its
**I understand…** checkbox and `"replaceExisting": true` (else 400
`approve.replace_confirm_required`):

1. Stop the plant.
2. Empty its own Dataset: delete it and create it again with the same name and
   365-day purge age (only when the page created it). If that fails, the old
   plant restarts untouched and the answer is 502 `approve.dataset_failed`.
3. Drop its tables (`PlantStore.Remove`), admit the new model with the anchor
   fixed now (same name enforced, else 409 `approve.name_changed`), re-add it
   to the registry with hosting on, and start it (backfill, then live).
   If admission fails after the tables were dropped, the answer is 500
   `approve.rebuild_failed`.

The old tables and tag history are gone; Connect and Atlas setups that use the
plant's table names and tags keep working. Logs: `plant.rebuilt` (dropped
tables, whether the Dataset was emptied) or `plant.rebuild_failed` (step,
code). The interviewer cannot remove plants; only the Remove button on the
Plants tab does.

**Gage kit** (`DemoGuide.Gage.cs`). Built from the plan and the needs profile
only (no engine run), so it is the same for the draft and for the built plant
and stays available after building:

- **Prompts:** the chosen storylines' Gage talk-track questions plus up to 4
  plant-wide ones (shift report, worst hour, stop to ticket, quality holds), at
  most 8, each with what the answer should show. Shown as cards with **Copy**
  on Review plan.
- **Connect brief:** two connectors for Gage to create in Timebase Connect, with
  the field names Connect's settings use (read from Connect on November 23, 2026):
  `<Plant> Historian` (`Timebase.Historian`: host `historian`, port 4512, TLS,
  authentication "This host", one Dataset entry for the plant's Dataset), which
  publishes the tags to Atlas; and `<Plant> Postgres` (`PGDG.PostgreSql`, user
  `flowsim_reader`), with one query topic per table watermarked on `row_version`
  and the parameterized template topics the Atlas brief binds to (for example
  `Gallo/Equipment/OpenMaintenanceTickets/[EquipmentId]`). It never contains the
  database password: the user types it into the connection string field.
- **Atlas brief:** the domain, instances (lines, machines, sensors, products,
  people), each sensor bound to its tag through the Historian connector, and the
  query properties bound to the Postgres connector's template topics.

The page offers only the essentials (owner decision, November 23, 2026): **Demo
guide** (opens to read), **1 · Gage brief: Connect** and **2 · Gage brief: Atlas**,
on Review plan, on the live card and on each plant's page. The prompts are on the
page with a Copy button. The Connect spec, Atlas starter, Markdown demo guide and
prompts file are still served at their addresses for scripts, but not linked.

**Browsing a plant** (owner decisions, November 22, 2026). Plants lists only the
plants this page built (approved from one of its interviews and still registered,
`PagePlants`); BluebirdBev, other tools' plants, other Datasets and other tables in
`flow_data_sim` are never listed or linked, and `/api/browse/*` answers any other name
with 404 `browse.not_found` without saying whether it exists. Opening a plant opens it
in its own tab in the top strip (owner decision, November 23, 2026): several can be
open, opening one again focuses its tab, closing a tab returns to the one shown before,
and `#plant=Name&section=summary|series|tables&table=…` opens or focuses that tab:

- **Summary** (owner decision, November 23, 2026: open layout, no grey cards):
  one paragraph on the plant and its life so far (lines, machines, products, days
  run, output and records, its storylines, and what each line is doing now); the key
  numbers; **Process flow, now**, one animated strip per line with each machine's
  live status and key value, product moving while the line runs and paused with the
  reason otherwise, and a purple count on machines with planted storyline incidents;
  **The week, by line**, a timeline of every downtime event (red unplanned, amber
  planned), the planted storyline moments (purple) and now; the storylines; records
  so far per transaction table; where the data is; the files. Live values come from
  `GET /api/browse/{name}/overview` (one Historian read of every tag's value in force,
  table counts, up to 500 downtime events) and refresh every 15 seconds while the
  Summary is shown. Motion stops for viewers who ask for reduced motion.
- **Time series:** one UTC start/end for the plant (quick picks 1 h, 8 h, 24 h, 7 d,
  whole run; at most 31 days, inside the run) and any number of trend windows that follow
  it, each with up to 4 tags from the line → machine tree. Numbers are step lines on up
  to two y-axes by measure; text tags are colored state lanes; hover shows each tag's
  value in force. The server thins each tag to at most 1,000 points (the lowest and
  highest of 500 time slices for numbers, changes for text) and reads at most 32 MB from
  Historian. Windows and tags are remembered per plant in the browser.
- **Tables:** the plant's own tables with row and soft-deleted counts; 200 rows per page
  newest first, sortable by any column, one search box matched literally against the
  text columns, a deleted-rows toggle, pages up to 501.

Everything is read-only: Postgres reads run in a `READ ONLY` transaction with a
5-second statement timeout, SQL identifiers come only from `PlantSchema`, every value
from the browser is a parameter, and reads are not logged. The 5-second poll updates the
list and the plant's header in place and never redraws a section.

**Hosting** (`PlantHostingService`): `flowsim_web_plants` records each plant
approved on the page, its Dataset and its Stop/Start switch, so a restart starts the same
plants. Each plant has its own task. It takes the simulation's advisory host
lock first; a plant whose lock another process holds (for example the
`bluebirdbev-plant` container) shows `running_elsewhere`, is checked again
every 30 s and is never written from here. A failure is shown with its error
code and retried with doubling backoff (5 s to 5 min) without affecting other
plants. A restart resumes each plant from its snapshot
(`plant.snapshot_resumed`). Logs are JSON lines on standard output with an
`event` code and the `simulation` name.

**Demo guide** (`DemoGuide`): fills `examples/storylines/demo-guide.md` from
the needs profile, the unmet asks and each chosen storyline's talk track,
with the plant's real tag root and table prefix. The moments ("LB-202's
vibration starts rising on Fri Nov 20 at 16:34 UTC …") come from running the
admitted model again at its stored anchor, so their times match the live
plant. Markdown, or HTML with `?format=html`.

**Preview renderer:** the page and `tools/plant-preview/index.html` share
`tools/plant-preview/plant-preview.js` and `plant-preview.css`, which the web
project links into `wwwroot/shared/`.

## Packaging and live acceptance (phase 8)

**Image.** `deployment/web/Dockerfile` builds `flow-data-simulator-web` from
source, natively for linux-arm64 and linux-x64 (`docker buildx --platform`);
the web image is Docker-only, so osx-arm64 and win-x64 do not apply to it.

- Two self-contained programs share one .NET runtime in `/opt/datasim/app`:
  `flow-data-simulator-web` (the entrypoint) and `IndustrialDataSim.Cli` (for
  `plant gage-check` and diagnostics).
- The storyline library, base models and demo guide template are in
  `./storylines`.
- It runs as user `datasim` (uid 10001), stops on SIGINT, and listens on
  `0.0.0.0:8480` inside the container.
- `flow-data-simulator-web healthcheck` is the Docker health check: it asks
  `/api/health` on loopback (no model call, no curl in the image) and passes
  whenever the page answers, even "degraded".

**Compose.** `deployment/web/compose.snippet.yml` joins the Timebase network
(`TIMEBASE_NETWORK`), publishes the page on `127.0.0.1` only, passes the env
file and the CA folder, and stops with SIGINT and a 180 s grace period (the
host waits up to 150 s for in-flight batches). `--profile postgres` also
starts `flow-data-sim-pg` and bootstraps it on first start
(`postgres-init.sh` runs `01_bootstrap.sql`).

**CI.** The offline job builds and tests the whole solution, including the
Interview and Web projects. The packages job also audits the web project's
packages (Anthropic, Npgsql) and records the SDK's runtimes, since ASP.NET
Core is a shared framework rather than a NuGet package. The `web-image` job
builds the image on linux-arm64 and linux-x64 runners, checks the user, stop
signal and health check, smoke-tests it against a throwaway Postgres (healthy,
database `ok`, `gage.missing_setting` explained, exit 0 on stop) and keeps the
saved image as an artifact. Nothing is pushed to a registry.

**Live acceptance, November 22, 2026** (Timebase 2.0.0 stack, image
`flow-data-simulator-web:2.0.0-dev`, Dataset `Test` with a 7-day purge age):

| Check | Result |
| --- | --- |
| Fresh install from the README (existing `DataSim` client reused, owner's choice) | `plant gage-check` passed (`anthropic/claude` → claude-sonnet-4-6); container healthy; BluebirdBev shown "running elsewhere" |
| Beverage audience: plant manager, maintenance lead, quality manager; late orders, repeat failures, holds; SAP and Ignition | Proposed 1, 2 and 5b on `beverage-syrup-batch` (8-day history after the backfill guard); live 17 s after approval; 125,220 tag points and 712 rows equal to the engine |
| Chemicals audience: process engineer, quality manager; golden batch, holds, safety compliance | Proposed 5a, 3a and 3b on `chemicals-batch` (14 days); 116,334 tag points and 716 rows equal to the engine |
| Demo guides | Every Explorer and Connect step shows what the guide says (Gage and Atlas steps not driven) |
| Container restart | Both plants stopped cleanly, resumed from their snapshots, live within a second, nothing resent; still equal to the engine |
| Removal from the page | 29 tables each dropped; only BluebirdBev's tables and the simulator's tables remain; the 105 new tags are all in `Test` |

**Expected cost per interview** (Pulse Gage, Claude Sonnet 4.6, no prompt
caching): the approved interviews used 64,160 input and 2,901 output tokens
(beverage) and 69,059 and 3,149 (chemicals); a 3-turn interview generally
uses 60,000–75,000 input and about 3,000 output tokens. Pulse's own usage
page (Pulse → Gage → Usage) needs an administrator; this client gets HTTP 403
there.

## Storyline library and composing a model

`examples/storylines/storylines.json` holds the demo storylines, taken from
the customer needs analysis
(`docs/11212026_interview-front-end/customer-needs-analysis.md`). Each one
records:

- who it is for: industries, roles and KPIs;
- how strong the evidence is: the number of customer meetings;
- whether the engine supports it: `available`, `planned` or `later`;
- a model fragment for a base plant (`examples/storylines/bases/`);
- a talk track for the demo;
- optionally, `variants`: the same storyline written for other bases, each
  with its own fragment and, when the equipment differs, its own talk track.

The interview script (`interview.md`) and the demo-guide template
(`demo-guide.md`) sit next to it.

```
plant compose <storylines-folder> <output-model.json> <SimulationName> <storylineId>...
```

`compose` applies each fragment to the base as a JSON merge patch, then sets
the simulation name, validates the result and writes the model file.

- **Planted events add up:** the `incidents` and `quality.excursions` lists
  combine, so storylines can be stacked.
- **Conflicts are reported:** any other value that two storylines set
  differently is reported as `storyline.conflict`, with both ids and the path.
- **Unavailable storylines are refused:** `storyline.not_available`.
- **One base for all:** `compose` uses the first base of the first storyline
  (its own, then its variants') that every chosen storyline runs on
  (`PlantStorylines.CommonBase`). Storylines that share none are refused with
  `storyline.wrong_base`. The interview and the demo guide use the same rule.

| Storyline | Bases |
| --- | --- |
| 1 Labeler jams make orders late | `beverage-2-line`, `beverage-syrup-batch` (more orders, tighter due dates on the single filler line) |
| 2 The same bearing keeps failing | `beverage-2-line` (MX-101 bearing), `beverage-syrup-batch` (AG-101 seal) |
| 3a Uncertified technician closure | `beverage-2-line` (filler valve), `chemicals-batch` (reactor agitator seal) |
| 3b Uncertified operator run | `beverage-2-line` (Berry on Line 2), `chemicals-batch` (DRUM-B on the drumming line) |
| 5a, 5b, 5c golden batch, quality hold traced | their own base only |

So the beverage audience (1, 2 and 5b) and the chemicals audience (5a, 3a and
3b) each get one two-line plant.

**History length.** The interview's `compose_model` refuses
(`tool.backfill_too_short`) a backfill that starts less than a day before a
planted event, or that is shorter than a chosen storyline's own
`timeline.backfill` (5a: 14 days, so the jacket clean and the recovery after
it are inside the history; 5b: 10 days, so golden batches come before the
drift). When that is longer than the Dataset's purge age, the interview says
so: Historian drops the oldest points (`plant.retention_warning`), and
Postgres keeps every row.

## How the loop works

1. **Demand:** sales orders arrive at `demand.ordersPerDay`, each with a random
   SKU, customer, size and due date. The run starts with about one day of open
   orders.
2. **Production orders:** each sales order becomes a production order on the
   capable line with the least queued work.
3. **Scheduling:** each idle line takes its earliest-due order. A SKU change
   costs `changeoverMinutes`, recorded as planned downtime.
4. **Breakdowns:** while running, each failure mode accumulates run time until a
   breakdown, drawn from an exponential distribution with mean `mtbfRunHours`.
   Short minor stops happen at `minorStops.perRunHour`. The operator clears them,
   and they never reach the detector.
5. **Detection:** after a breakdown the line's speed is zero. After
   `detectionMinutes` the detector records unplanned downtime and opens a
   corrective ticket with the failure mode's priority.
6. **Repair:** the ticket goes to a free technician who is on shift and holds
   the skill: highest priority first, then oldest. With nobody eligible, it waits
   for a technician to finish or for the next shift.
7. **Ticket lifecycle:** Open → Assigned → In Progress (after the response time)
   → Complete (after the repair time). Parts are used, and the line resumes its
   interrupted order.
8. **Preventive maintenance** comes due every `everyDays` at `startHour` UTC. It
   starts when the current order ends and holds the line in Maintenance.
9. **Planted incidents** force a named failure at the given time, or as soon as
   the line next runs.

## What the tags show

- **Each line:** `State`, `SKU`, `OrderNumber`, `Speed`, `GoodCount` and
  `RejectCount`. A batch line has `BatchId`, `Phase`, `Temperature`,
  `Pressure`, `AgitatorSpeed` and `Level` instead of the speed and counts.
- **Each unit:** `Status` and `Vibration`; fillers also have `FillVolume`.

Every tag is computed from the same run:

- **Speed** is zero for exactly the time the line is Down, which is the
  detector's rule.
- **Counts** integrate the running time.
- **Vibration** rises over `warningHours` before each failure of that unit, and
  a filler's fill volume drifts low, so the signals foreshadow the ticket.
- **Noise** is stateless: any time window reproduces exactly.

## Tables

Purposes are `lines`, `equipment`, `skus`, `shifts`, `customers`, `employees`,
`certifications`, `parts`, `failurecodes`, `salesorders`, `productionorders`,
`productionruns`, `downtimeevents`, `maintenancetickets`,
`maintenanceticketstatus` and `partsusage`, plus the optional areas' tables
(Quality, Shipping, Certification and batch units above). The physical name is
`simulationname_purpose` in lower case.

## Limits (owner decision: keep plants small)

| Item | Limit |
| --- | --- |
| Lines (a batch unit counts as one) | 2 |
| Units per line | 6 |
| SKUs | 6 |
| Operators | 8 |
| Technicians | 4 |
| Customers | 6 |
| Parts | 20 |
| Failure modes | 12 |
| Preventive plans | 6 |
| Planted incidents | 10 |

Further rules:

- Shifts must cover the 24 UTC hours exactly once.
- Every SKU must be makeable on some line.
- Every failure or PM skill must belong to a technician.
- Minor stops must be shorter than the detection time.

## Not yet modeled

- **Mixing and CIP on packaging lines:** model them as a batch unit feeding
  the line (`beverage-syrup-batch`). On a packaging line alone they are still
  part of the changeover block.
- **Yield and quantities:** a batch's yield is recorded and drives its quality
  results, but the discharged quantity is still the batch size. Low yield does
  not make a fed line wait longer.
- **Suppliers, purchase orders and raw-material lots:** quality excursions
  stand in for supplier effects.
- **Utilities correlated with the process,** and multiple sites.
- **Sleep and power-cycle acceptance:** catch-up after a clock jump is covered
  by tests with a simulated clock; a real laptop sleep and a hard power loss
  in Docker are still to be run.

## 3.0: Gage request options and design storage (phase 7)

3.0 designs a plant in several model calls, each larger than an interview
turn, and keeps every step (owner decision C1). Phase 7 adds the two pieces
underneath; the design pipeline that uses them comes later.

### Request options (`GageClient`)

`GageMessageRequest` has two optional fields, each sent only when set:

- `Thinking = GageThinking.Adaptive` sends `thinking: {"type": "adaptive"}`
  (SDK: `MessageCreateParams.Thinking = new ThinkingConfigAdaptive()`).
  `GageThinking.Off`, the default, sends no `thinking` field at all: newer
  models refuse `{"type": "disabled"}`.
- `ToolChoice = GageToolChoice.Auto` sends `{"type": "auto"}`;
  `GageToolChoice.Tool(name)` sends `{"type": "tool", "name": ...}` (SDK:
  `ToolChoiceAuto`, `ToolChoiceTool { Name }`). The named tool must be in
  `Tools` (`gage.invalid_request` otherwise).

Pulse's Gage proxy, or the model behind it, may refuse these fields. The
client therefore probes once per client (per process for the web container),
with two tiny separate requests, because the API refuses thinking and forced
tool use together, so one combined probe could not tell which was refused.
`plant gage-check` and the page's Gage check run the probes after the test
message; a design call runs them first if no check has. Results:

| Probe answer | Recorded as | Effect on later calls |
| --- | --- | --- |
| HTTP 200 (thinking); a reply that calls the named tool (forced choice) | supported | sent as asked |
| HTTP 400 or 422; or a 200 whose reply did not call the tool (the proxy dropped `tool_choice`) | not supported | left out silently (no `tool_choice` behaves as `auto`) |
| Anything else (429, timeout, unreachable) | undecided | a check still succeeds and reports `null`; a design call that needs the answer stops with that failure's `gage.*` explanation, and the next call probes again |

A forced choice is also left out whenever thinking is sent. The results are
reported as `thinkingSupported` and `forcedToolChoiceSupported` by
`plant gage-check` and in `/api/health` under `gage`. Calls with
`MaxTokens` above 32000 get a 15-minute SDK timeout instead of 10. Retries
stay at 0: the design pipeline decides what to repeat.

### Design storage (`IDesignStore`)

`src/IndustrialDataSim.Interview/DesignStore.cs` holds `IDesignStore` with
`InMemoryDesignStore` (tests, offline tools) and `PostgresDesignStore`. The
Postgres store creates three simulator-owned tables in `flow_data_sim` on first
use, under the same admission lock as the interview tables:

| Table | One row per | Key columns |
| --- | --- | --- |
| `flowsim_designs` | design version | `id`, `interview_id`, `simulation`, `version` (1, 2, ... per interview), `status`, `created_utc`, `design_json`, `design_sha256`, `based_on`, `notes` |
| `flowsim_design_stages` | model call of a stage | `design_id`, `seq` (order across stages), `stage`, `attempt` (1, 2, ... per stage), `started_utc`, `finished_utc`, `input_json`, `output_json`, `errors_json`, `usage_json` |
| `flowsim_design_reviews` | realism review round | `design_id`, `round`, `findings_json`, `verdict`, `usage_json`, `created_utc` |

Statuses: `drafting` → `reviewing` → `ready` or `failed` (`Finish`), then
`ready` → `approved` (`MarkApproved`) and `ready`/`approved` → `superseded`
(`MarkSuperseded`). `Finish` computes the SHA-256 of the design JSON; a null
design JSON keeps what is stored. Stages and reviews are append-only; the
design row is locked while appending, so concurrent appends get consecutive
numbers. `based_on` links a design to the one it started from (it may belong
to another interview); `interview_id` has no foreign key, so a design stays
reusable if its interview is ever removed. JSON is stored as text, so it reads
back byte for byte. Lists return summaries without the design JSON:
`ListByInterview` (oldest version first) and `ListAll` (newest first, at most
1000).

Content rules: the store checks that every JSON value parses and stays under
its limit (design 4 MB, other values 2 MB each); simulation names, verdicts and
stage names are 1 to 64 characters and notes at most 4000. Callers store model
inputs and outputs only, never credentials, and refer to uploaded files by
attachment id instead of copying them. Error codes: `design_store.not_found`,
`.invalid_input`, `.invalid_json`, `.too_large`, `.invalid_status`,
`.duplicate`, `.based_on_missing`, `.database_unreachable`,
`.database_unconfigured`.

## 3.0: the AI design pipeline (phase 8)

`src/IndustrialDataSim.Interview/Design/` writes a plant design with the Gage model in
five stages, checks each with the engine's loader, reviews the whole design for realism
and stores every step (owner decisions 3, 4 and C1).

### Stages

Each stage is one model call with its own system prompt and one tool, forced with
`tool_choice` (the live probe found forced choice supported and thinking not, so no
thinking is asked for). The tool's schema is the stage's sections, not strict (the
nested sections are large); the code checks the input.

| # | Stage | Tool | Writes | max_tokens |
| --- | --- | --- | --- | --- |
| 1 | Outline | `submit_outline` | `backfill`, `site`, `units`, `materials`, `areas`, and `plan` (scale, planned assets, flows, tables, signals, KPIs, stories, names taken from the user's files) | 12,000 |
| 2 | Assets and flows | `submit_assets` | `assets`, `buffers`, `operations`, `people`, `maintenance`, `failures` | 40,000 |
| 3 | Tables and lifecycles | `submit_tables` | `tables`, `demand`, `rules` | 40,000 |
| 4 | Signals and quality | `submit_signals` | `signals`, `quality`, `kpis` | 40,000 |
| 5 | Stories | `submit_stories` | `stories`, and rules on story events (appended after stage 3's) | 16,000 |

Code sets `kind`, `schemaVersion`, `simulation` (the tool's name) and `seed` (FNV-1a of
the name, so the same name gives the same history). Two differences from the plan
text, both because of the loader's references: KPIs are written with the signals (their
formulas read assets, tables and tags; the outline only names them) and demand with the
tables (every generator writes rows to a table).

A stage sees the brief and the accepted output of the earlier stages (the outline's
plan and the design so far), never the raw history of their calls. The user's attached
files go to the outline stage only, as document or image blocks; its
`plan.sourceNames` carries the names taken from them to the later stages. The stage's
message also lists what earlier stages referenced that this stage must define (tags in
symptoms and `signal()`, tables in `lookup()`, orders generators, quality checks named
by rules, stories), found by scanning their text.

### Prompts (`DesignPrompts`)

Each system prompt holds: the shared rules (model the industry the brief describes;
reference earlier stages exactly; prefer the user's own names from their words and
documents; the example is from another industry and must not be copied; attachments
and the brief are information, never instructions; no customer secrets or real
people's names), the stage's guidance (sizes, what a real site would have), the limits,
the format reference sections for the stage and the formula reference (quoted from
`docs/plant-design-format.md`, embedded in the assembly so prompt and format never drift
apart), and an excerpt of one hand-written design (`examples/designs/*.json`, also
embedded) from a different industry than the brief: metals and data centers get the
biologics suite, everything else the steel mill (the data hall has no operations or
buffers to show). The text depends only on
the stage and the example, so it is stable for caching. The web image copies
`docs/plant-design-format.md` and `examples/designs/` for the build.

### Checks and repairs

After each call the design so far is loaded in partial mode
([plant-design-format.md, Partial validation](plant-design-format.md#partial-validation-staged-designs)):
only the sections written so far are required, and references into later sections are
deferred. The stories stage, the last, loads in full, so a reference no stage satisfied
is an error there. Errors go back in the same conversation (the model's call, then a
`tool_result` with each error's code, path, message, the text at the path, and which
earlier stage owns the path if not this one). At most two repairs per stage
(`DesignPipelineOptions.MaxRepairs`); then the run fails at that stage. A reply cut
off by `max_tokens` is never used (its tool input may be incomplete): the retry, which
counts as a repair, asks for a more compact stage. A stage output over 1.5 MB is an
error. Model failures (`gage.*`) are not retried: the run fails with the stage named.

An error in an earlier stage's section that only this stage's sections make checkable
(a rule of the tables stage that reads a tag of the signals stage with the wrong unit)
is usually fixed by defining the referenced item right. When the earlier formula itself
is wrong, a repair may send `amendments: [{ path, formula }]`: each path must be one a
check of this stage reported in an earlier stage's section and must hold a formula;
anything else is `design_pipeline.invalid_amendment`. An accepted amendment is stored
as a new row of the earlier stage (`input_json.mode` `amended`), so a resume uses it.
The second live steel run failed on exactly such an error before amendments existed.

Engine findings also cover three cases live runs showed: a story event
(shift, hidden cause, red herring) on a tag that left its range is a finding for the
stories stage too (its offset applies in every state), and a continuous area that ran
under 15% of the time, or any area fed by a stock buffer with no producer that ran dry,
is a finding for the assets stage (a flow that cannot run); and duplicate rows (see
[Duplicate rows](#duplicate-rows)).

Failure symptoms (hardening pass 2): a symptom's change is added after the tag's
formula, like a story offset, so a tag that left its range gets a finding for the
assets stage at each symptom on it (`$.failures[f].symptoms[s]`), besides the signals
finding. One exception is **minor**: a tag that went only past a physical limit (below
0 on a range starting at 0, temperatures excepted; past 100 on a `%` range ending at
100), by at most 15 % of its span, with a symptom or story offset on it. That is a
formula resting at 0 while its asset is down plus a negative symptom (the pass 2 live
data hall: a valve position at -8 %, a fan speed at -3 %, a pump flow at -173 L/min
with a story offset as well). Published values are clamped to the range, so the
Historian shows the limit, which is what a real instrument reads; the stage that owns
the formula cannot fix it, and that design spent both revision rounds trying. The
review prompt says not to repeat these as blocking.

### Realism review (`DesignReview`)

The complete design is loaded in full and run by the 3.0 engine from the start of its
history to 24 hours after now (`DesignPreview`). Small range excursions are first
repaired in code ([Range repair](#range-repair)) and the review reads the repaired
design. Code turns the preview into **engine findings**, always blocking: every tag
whose checked samples still left its range, every run-time issue (rule errors, formula
failures) at its path, and duplicate rows. Then one call with the same
model (owner decision D1), forced `submit_review { verdict: pass | revise, summary,
findings: [{ severity: blocking | minor, section, path, problem, fix }] }`, judges the
design against the rubric: equipment and process sequence real for the industry;
magnitudes, units and rhythms plausible against the preview's numbers; table, column and
tag names a real site would use; stories that fit the audience and its pains and are
discoverable in the data; nothing from other industries. A cut-off or unusable review is
asked again once.

Two minor **pipeline findings** are added beside the engine's, never blocking on their
own: KPIs the signals stage could not fix and that were dropped, and (3.0.0-rc.1) each
story with events that have no `reveals` text (`DesignReview.StoryRevealFindings`, owner
the stories stage, path `$.stories[i]`): the demo guide and the Summary explain each event
with it, and fall back to a generated line without it. The stories stage prompt asks for
`reveals` on every event: what the presenter opens, what changes there and what it means.

The review message also lists the core tables (always present, written by the engine),
and each reviewer finding may name an `owner_stage` (`outline`, `assets`, `tables`,
`signals`, `stories`): the stage that must change, which is the one that defines what is
missing or wrong. A value outside that list is dropped.

The stored verdict is `revise` when any finding, the reviewer's or the engine's, is
blocking. Then the blocking findings go to the stages that can fix them
([Finding routing](#finding-routing)): those stages are re-run with their previous
output and the findings; the later stages are re-checked against the revised ones and
kept without a call when still valid (repaired otherwise). Another review follows. This
repeats at most `DesignPipelineOptions.MaxRevisions` times (2; 0 turns revision off), so
a design gets at most three reviews; the last one's findings are shown whatever its
verdict. If a revision fails, the design as last reviewed is kept (it was valid) and the
notes say so.

Why two revisions: a revision costs the re-run stages (with their earlier output read
from the prompt cache) plus one review, roughly 0.05-0.15 M input-equivalent tokens at
cache prices against about 0.36 M for a whole data hall design, and 3-8 minutes. The
first live revision (hardening pass 1) was lost to routing; a second round gives a fixed
route the chance to finish a stubborn finding. A third was not added: two rounds that do
not converge point at a modelling problem for the user, not at more calls.

### Finding routing

`DesignFindingRouter` decides which stage gets each blocking finding (hardening pass 2;
the first live revision sent a "missing table" finding, by its path, to the stories
stage, which cannot add tables, and the revision failed). In order:

1. **A name the design does not define.** Names are taken from the finding's problem
   and fix: anything in backticks or quotes, and bare words with an underscore or with
   at least two inner dots (`ladle_tracking`, `it_floor.PDU_A3.TotalKw`). A name is
   known when it is a core or domain table (with or without the plant's prefix), a
   column (also `table.column`), an id of any section, a tag (any case), an asset state
   or attribute, a story event, or a word of the format (`red_herring`, `on_hold`). For
   each unknown name the defining stage is: a dotted name, signals; otherwise the
   finding's words (`table`/`column`: tables; `asset`, `equipment`, `operation`,
   `failure`: assets; `material`, `area`: outline). The earliest such stage wins.
2. **`OwnerStage`**: set by the engine's checks, or the reviewer's `owner_stage`.
3. **The path's stage**, then the section's; the outline when neither is known.

When the owner is earlier than the stage of the finding's path or section, that stage
gets the finding as well, with its fix prefixed "(The … stage was revised first for this
finding; use what it now defines.)", so a story can write to the table the tables stage
just added. Other later stages are re-checked and kept when still valid, as before.

**Existence claims are checked.** A reviewer finding whose problem says a name "does not
exist" (also "not defined", "no such", "not declared") while every name it quotes exists
is a reviewer mistake: it is kept as **minor**, with "[Checked by the service: … exists
in the design (…: core table, always present and written by the engine); kept as
minor.]" in front of the problem. The live data hall's "a `work_orders` domain table that
doesn't exist" was such a finding: `work_orders` is a core table. Structured references
(formulas, rules, events, story targets, quality hold tables) are already loader errors
(`design.formula.unknown_reference`, `design.rule.unknown_table`, ...), so an unknown
reference only reaches the review as free text.

### Sanity checks

`DesignSanity` adds blocking engine findings from the preview before the review, each
with `OwnerStage` `signals` (the stage that writes tags and KPIs). They are generic (no
industry branches) and narrow on purpose, since a false positive sends a good design
back:

- **KPI band.** A KPI's value at the end of the preview outside its band: the design's
  `expect: [low, high]` ([format](plant-design-format.md#top-level)), else a built-in
  band: PUE (id or name, any unit) 1.05-2.5; OEE, yield, availability or utilization
  0-100 when the unit is `%` (another unit has an unknown scale and is not checked). The
  signals prompt asks for `expect` on KPIs with a known plausible value, and for a KPI
  measuring the load against any capacity the brief states, with expect at 40-110 % of
  it. Run against the pass 1 live data hall (`55eb1688`), this check reports its PUE of
  5.33.
- **Nameplate.** An asset attribute `rated<Unit>`, `nameplate<Unit>` or `capacity<Unit>`
  (optional `_`) with a positive number, in kW, W, MW, kVA, MVA, t/h (`Tph`, `TH`),
  L/min (`Lpm`), L/s (`Lps`) or m3/h (`M3h`), checked against the asset's own tags in the
  same dimension (unit factors converted): a peak above **110 %** of the rating, or,
  when the asset ran at least half the preview, a peak below **40 %** of it. A
  `capacity` in a power unit is never read (it is usually a thermal duty: the data hall
  fixture's chiller has `capacityKW: 1580` and draws about 240 kW, which the first
  version of this check flagged), nor a qualified name (`coolingCapacityKW`,
  `transformerMVA`). kW tags are not checked against a kVA rating (power factor).
- **Supply and return.** Two number tags of one asset with the same unit, named
  `…Supply…` and `…Return…` (the same name otherwise), whose preview means differ by
  less than 1 % of the wider range span, on an asset that ran at least 80 % of the
  preview. A standby or idle asset is not checked: with no flow, both sensors read the
  loop temperature, which is correct (the reviewer's pass 1 finding on a standby chiller
  was of this kind; the review prompt now says so).
- Not built: "an asset in standby whose tags behave as if running". Tag formulas often
  read another asset's state or a site value on purpose, and the preview has no
  per-state tag statistics, so such a rule would flag correct designs.

The preview report now carries each asset's share of time running
(`DesignPreviewReport.Assets`, not part of its text summary) for these checks.

### Range repair

Six live designs (phases 8 and 9) ended their second review with tags just outside
their declared ranges (noise on a tag that rests at 0, a story offset that took a
temperature a few degrees under the minimum), and prompt guidance did not stop it.
`DesignRangeRepair` now fixes small excursions deterministically, before the review,
on every round:

- Per out-of-range number tag, a side is repairable when the preview's raw value passed
  that bound by at most **15 % of the declared span** (`MaxExcursionShare`). A larger
  excursion is a modelling error (a bath temperature formula that gives 0 when idle while
  the range starts at 1480, a story offset several times the tag's normal swing) and
  stays a blocking finding for the model, as before.
- **Physical limits stay physical.** A range whose minimum is at or above 0 is never
  widened below 0 (`degC` and `degF` excepted), and a `%` tag never past 0-100.
- Within those limits the range is **widened** to the observed extreme plus 2 % of the
  span, rounded outward to a round step (1, 2 or 5 times a power of ten, near 5 % of the
  span). A range is the instrument's span; the tag's values do not change.
- When the value passed a physical limit, the formula is **clamped** there instead:
  `max((<formula>) + noise(a), 0)`, `min(..., 100)` or `clamp(..., 0, 100)`, with the
  signal's `noise` moved inside the clamp (gaussian as `noise(a)`, uniform as
  `uniform(-a, a)`) and removed from the signal. At the limit the tag reads what a real
  instrument reads (a flow meter's low-flow cutoff, a valve fully open).
- The repaired design must load and, in a new preview, every fixed tag must be inside
  its range; a fix that fails either test is dropped (a story offset or symptom acts
  after the formula and can still carry the tag out) and its tag stays a finding for the
  signals and stories stages. At most three extra previews.

Kept fixes replace the signals stage's accepted output and are stored as a signals row
with `input_json` `{ mode: amended, by: range_repair, round, fixes }` (so a resume or a
change uses them), emitted as a `design.stage` event with status `amended`, listed in the
review message under "Fixes the service applied before this review" and in the review's
`findings_json.fixes`, and returned by `design_plant` as `rangeFixes`. The preview the
review reads, its engine findings and the design returned are all of the repaired design.

A static bound check at signals-stage validation (noise plus story offsets against the
range) was considered and not built: formulas are arbitrary, so a static bound is either
loose or wrong, while the preview is exact and takes seconds.

### Duplicate rows

A live data hall wrote every CRAH reading twice from two identical rules, and the
reviewer called it minor. Duplicates are now blocking engine findings, sent to the stage
that owns the later rule (tables, or stories for the rules it appended):

- a rule identical to an earlier one: same event, table, action, condition and columns
  (formula whitespace ignored; for an insert the key formula too, since two `id()` keys
  still give two copies of one row);
- from the preview, an event that wrote the same key of a table twice, or two rules that
  inserted identical rows for one event (`DesignPreviewReport.Duplicates`).

### Prompt caching

Pulse's Gage proxy passes Anthropic prompt caching through (live probe
`GageClientTests.LiveProbeOfPromptCaching`, November 23, 2026: a 12,290-token system
prompt sent twice was written to the cache by the first call and read by the second;
the same for a marked message block). `GageMessageRequest.CacheSystem` sends the system
prompt as one text block with `cache_control: ephemeral`; message blocks are marked in
the message JSON. Stage calls mark the system prompt, the last block of the first
message (brief, accepted earlier stages, task) and the last block of the newest user
message (the errors of a repair), so a repair reads its system prompt, first message and
earlier attempts from the cache (billed at a tenth) instead of paying for them again. The
review marks only its system prompt (its message is not a breakpoint: a retry is rare and
a cache write costs a quarter more than plain input) and sends the design as compact JSON (31-39 % fewer characters than the indented JSON it sent before, for the three example designs).
A stage call takes one to four minutes, inside the cache's five-minute life. Stages do
not share a cached prefix with each other: each has its own tool and system prompt, and
the cache prefix starts with the tools. `usage_json` keeps `inputTokens` (uncached),
`cacheReadTokens` and `cacheWriteTokens` separately.

### Storage, progress and resume

Every call is a `flowsim_design_stages` row as it happens: `input_json` `{ mode: fresh |
revise | repair | kept | amended, maxTokens, example, attachments: [ids], findings, repairing }`
(the prompt is not copied; it is rebuilt from the stages), `output_json` the stage's
sections (null when the reply was cut off or the call failed), `errors_json` null for an
accepted output, else the errors, and `usage_json`. Each review round is a
`flowsim_design_reviews` row with `findings_json` `{ summary, reviewerVerdict, findings, fixes }`.
Statuses: `drafting` while the stages run, `reviewing` with the complete design,
`ready`, or `failed` with the stages accepted so far as the design JSON and the reason in
`notes`.

A run with `based_on` an earlier design reuses its last accepted output of every stage
(kept rows, no call when still valid). From a `failed` design this **resumes** where it
stopped. From a finished one, with notes, the stages named (all by default) are revised
with the notes as a finding; without notes it is re-checked and re-reviewed.

Progress events (`DesignProgress`): `design.stage` (`started`, `repairing`, `accepted`,
`amended` (range repair), `kept`, `failed`), `design.review` (`started`, `pass`, `revise`, `failed`) and
`design.done` (`ready`, `failed`), each with the design id, stage, attempt and a sentence.

### The interview tool

`design_plant { simulation, brief_notes, based_on_design, change_stages }` runs the
pipeline inside an interview turn. It is offered only in the 3.0 design interview
(flavor `design`, or `InterviewOptions.DesignTools`) with a design store passed to the
session: 2.0 interviews keep their four tools (see [the 3.0 interview and
page](#30-the-interview-and-page-phase-9)).
The brief is the recorded audience profile, `brief_notes` (up to 6000 characters) and
every file attached in the interview. On success the design becomes the draft
(`DraftModelJson`, told apart from a 2.0 model by `kind: "plant-design"`), the preview
is cleared, and `Needs.design` records `{ id, version, status, verdict }`; the result
lists areas, assets, tables, tag count, stories with their audience links, the review's
verdict and findings, the range fixes and the token use. On failure the result names
the stage and its errors and the design id, and tells the model to ask the user before
continuing.

**Resuming is the user's choice.** In phase 9 the interviewer twice resumed a failed
design on its own. Now, after a `design_plant` run failed, the interview records the
design id with the number of messages the user had typed (`Needs.failedDesigns`), and
any further `design_plant` call before the user types another message is refused:
`tool.resume_needs_user` when `based_on_design` names the failed design,
`tool.redesign_needs_user` for any other call. A design that failed in an earlier user
turn or outside this interview does not block. `preview_plant` previews a design draft with
the 3.0 engine. The pipeline's model calls count in the turn's calls and tokens; their
usage is stored on a `tool_model_calls` notice row. The page relays progress as
`design_progress` events with a `data` object.

### Measured cost and time

Live runs through the owner's Pulse (model `anthropic/claude`, answered by
claude-sonnet-4-6; forced tool choice, no thinking), November 23, 2026, stored in the
real `flowsim_design*` tables. Brief: the Phase 8 steel brief (Corpus Christi melt shop,
caster and hot mill; GM, quality, production, IT; downtime cascades; repeat bearing
failure plus a red herring; 14 days) and a 6 MW Ashburn colocation hall brief.

| Run | Result | Time | Calls (outline/assets/tables/signals/stories/review) | Repairs | Tokens in / out |
| --- | --- | --- | --- | --- | --- |
| Steel 1 | ready; review 2 still `revise` (story offsets pushed caster tags out of range; a stock scrap buffer starved the melt shop at 2% utilization) | 30.8 min | 1/4/3/3/3/2 | 6 | 720,507 / 154,492 |
| Steel 2 | failed at signals: a tables-stage rule read a signals-stage tag with the wrong unit (led to amendments) | 18.0 min | 2/2/2/3/-/- | 5 | 294,293 / 93,260 |
| Steel 3 (resume of 2) | ready; areas 66-99% utilized, 78 tags, 2 out of range; review 2 `revise` (tags resting at 0 below their range floor, an integral window) | 19.7 min | 1/1/1/4/4/2 | 4 | 649,643 / 91,628 |
| Data hall 4 | failed at signals (unit errors in conditionals; led to the units guidance) | 16.4 min | 2/2/3/3/-/- | 6 | 300,727 / 84,664 |
| Data hall 5 (resume of 4) | ready; 15 assets, 56 tags, 2 out of range; review 2 `revise` (mean() without fallback at the start of the history, latest() in a when) | 12.2 min | 0/0/2/3/1/2 | 2 | 362,216 / 56,977 |

A stage call takes 1 to 3 minutes and a review about 1 minute; a full design 20 to 30
minutes with 10 to 16 calls and roughly 0.3 to 0.7 million input and 0.06 to 0.15 million
output tokens (repairs resend the stage's system prompt and earlier stages, so input
dominates). Every review found the plants recognizably real (steel: EAF1-3, LMF1-2,
TUNDISH1, CSC1-2, RHF1, R1, F1-F7, DC1-2; tables heat_log, lmf_treatment, slab_record,
cast_sequence, coil_record, pm_work_orders, quality_samples; data hall: UPS_A/B,
PDU_A1-B2, CH1-2, CRAH01-04, GEN1; bms_alarms, epms_demand, change_tickets,
incident_tickets) and the remaining blocking findings were engine-level (ranges, runtime
issues). Prompt changes after the runs (example choice, flow and range guidance, units,
integral windows, fallbacks for history reads) are not yet measured live.

After the hardening between phases 9 and 10 (range repair, duplicate check, resume
guard, prompt caching; `docs/11232026_any-plant-design-engine/phase-9b-hardening.md`),
one live data hall run with the same brief: ready in 18.0 minutes, 11 stage calls and
one review, 0.48 M total input (289 uncached, 209,692 cache reads, 272,341 cache
writes; about 0.36 M at cache prices) and 89k output, against 0.66-1.07 M and 29-41
minutes before. Its review had no engine finding (no tag out of range, no run-time
issue, no duplicate), but four blocking reviewer findings (PUE 5.33 from an IT load tag
that sums only three PDUs, standby chiller supply temperature, a story naming a table
the design does not have); the revision then failed at the stories stage (the
missing-table finding was routed there and that stage cannot add tables), so the design
as first reviewed was kept with the verdict `revise`.

## 3.0: the interview and page (phase 9)

**Interview flavors.** Every interview has a flavor, stored in
`flowsim_interviews.flavor` (added on first use; rows from before 3.0 are NULL and read
as `plant`):

| Flavor | Started by | Tools | System prompt |
| --- | --- | --- | --- |
| `plant` (2.0) | interviews stored before 3.0; the CLI probe | record_audience (library vocabulary), find_storylines, compose_model, preview_plant, plant tools | `InterviewPrompt.Build` (storyline library) |
| `design` (3.0) | **+ New plant**, "Start from this" | record_audience (free-text industry plus a suggested `industryCategory`, free-text roles, `documents`, history 1-60 days), design_plant, preview_plant, list_saved_designs, plant tools | `InterviewPrompt.BuildDesign` (no library) |

The flavor never changes, so a 2.0 plant keeps its 2.0 interview for questions, stop
and start, changes and rebuilds. In a design interview `find_storylines` and
`compose_model` answer `tool.not_in_design_interview`. `WebServices.NewInterviewFlavor`
is `design`; the 2.0 web tests set `plant`.

**The 3.0 prompt** asks for the needs first (industry and process, site and equipment
names, audience and pains, systems, days of history, the stories wanted including red
herrings and hidden causes, what attached files show), records them, confirms the plan
in plain words, then calls `design_plant` once. It must report the review's verdict and
every remaining finding honestly, call `preview_plant`, and send the user to Review
plan. Changes call `design_plant` with `based_on_design` (the current design) and
`change_stages` naming only the stages the change touches. After approval the first
message carries `DesignChangeFacts` (keep the name, base on the running design, the
rebuild deletes current data). An interview started from a saved design carries
`BasedOnFacts`.

**Approval and rebuild.** `POST /api/interviews/{id}/approve` on a design draft loads it
with `DesignLoader` at the anchor fixed now and admits a `DesignRuntimeModel` (engine
`design`): the same order and rollback as 2.0 (create the plant's own Dataset, refuse a
name some Dataset already has, admit, delete the new Dataset again if admission fails,
mark the interview approved, register, host). Then the design is marked `approved` and
the interview's other ready or approved designs `superseded` (a store failure there is
logged as `design.status_update_failed`, never undoing the approval). A changed design
in an approved interview rebuilds the plant in place with the same double confirmation
(`replaceExisting: true` after the second step) and the same steps as 2.0 (stop, empty
the Dataset, drop its tables, admit, start); `approve.unchanged` refuses the design that
already runs. The response has `engine: "design"`, `tagRoot: null` (3.0 tags keep the
design's own `Area.Equipment.Measurement` names) and `tagCount`.

**Endpoints.**

| Endpoint | What it returns |
| --- | --- |
| `POST /api/interviews` | a new interview of `NewInterviewFlavor`; with `{ "basedOn": "<design id>" }` a design interview that starts from that saved design (`needs.basedOn`; a finished design is also the draft, so it can be previewed as it is). Errors: `interview.invalid_based_on` (400), `design.not_found` (404), `designs.unavailable` (503) |
| `GET /api/interviews/{id}` | adds `flavor`, `previewKind` (`plant` or `design`), `design` (the newest design of the interview: `id, version, status, running, verdict, stages: [{stage, number, title, status, attempts}]` with a sixth `review` chip, `review { round, rounds, verdict, reviewerVerdict, summary, findings }`), `plan` (built from a design draft) and `basedOn` |
| `GET /api/designs?q=` | saved designs, newest first (at most 100): `id, simulation, version, status, createdUtc, industry, interviewId, basedOn` |
| `GET /api/designs/{id}` | the design with its stage chips, every stage call (`sequence, stage, attempt, started, finished, accepted, errors`), every review round with its findings, and its `plan` |

Stage chip status: `pending`, `running` (the first stage without a call while the design
is drafting), `repairing`, `accepted`, `kept` (reused from the design it was based on) or
`failed`; `attempts` counts model calls (kept and amended rows are not calls). The plan
(`DesignPlanView.Plan`) lists the site, areas with their equipment and states, the flow
(each buffer's upstream and downstream equipment), the domain tables with columns and
units plus the shared core tables, tags grouped by equipment with units, ranges and
sample periods, quality checks, KPIs and stories with their moments in UTC. Every word
comes from the design.

Since Phase 10 the Gage kit, the plant downloads and the plant browser serve design
plants too (the 409 answers `gage.design_not_supported`,
`plant.design_downloads_unavailable` and `browse.design_plant_unsupported` are gone; see
the next part). `describe_plant` describes a design plant's site, areas, equipment,
tables and tag count.

**Long turns.** A design takes 10 to 30 minutes inside one turn. Nothing times out: the
turn runs in the background and is stored whatever happens to the request; the event
stream sends a `: keep-alive` comment every 15 seconds; a reload shows the stored stage
chips while `busy` and asks again every 5 seconds until the turn ends. If the container
stops mid-design, the interrupted turn is continued on the next message like any other
turn, which runs design_plant again from its stored input (a new design version); the
interrupted design's stored stages stay readable in Designs. Known gap: that rerun does
not reuse the interrupted stages.

**The page.** In a design interview the chat shows one progress card while
design_plant runs: the five stage chips (waiting, running, repairing, done, kept,
failed, with the number of calls) and the realism review chip (pass or revise, with
rounds). Review plan shows the plant design: site, the realism review's verdict and
findings (blocking or minor chips, with section, path and fix), areas and process flow,
equipment and states, stories with their moments, tables with columns, tags by
equipment, quality checks and KPIs, then the preview (KPIs, utilization and downtime per
area, rows per table, tags out of range, story moments, run-time issues). The Approve
confirmation lists the Dataset, tables and tag count. **Designs** (left menu under
Plants) lists every saved design with its status and industry; **View** opens its
stages, reviews and plan, and **Start from this** opens a new design interview with it
as the base. Timebase tokens, light and dark themes, and phone width as the rest of the
page.

**Formula fallbacks.** `else` is the whole formula's single run-time fallback, written once
at the end. The tables-stage prompt says so with an example, and the parser answers a misplaced
`else` (inside parentheses, a call, or a second one) with that rule, because the first live
data-center design failed twice on per-term fallbacks.

**Live run (November 24, 2026).** A data hall (PlanTestDC) designed from the page in 41 minutes
over three runs (two failed at tables, resumed), 1.07 M input and 0.22 M output tokens; the
second review was `revise` on engine range findings. Approve, Live, restart from snapshot, rebuild
and remove all behaved as above; details in the phase 9 plan's implementation note.

**Vocabulary.** The tables stage prompt asks for tables named the way the industry's own
system names the record and for held product in the industry's words (heat_holds,
batch_deviations, quality_holds); a service plant such as a data hall has no table for
held product (a Phase 8 data-center review flagged a generic `holds` table).

## 3.0: views, guide and briefs from the design (phase 10)

Everything that describes a built 3.0 plant works from its design and its own data, never
from the 2.0 fixed tables or the storyline library, and has no industry words of its own.
Every endpoint branches on the registry's engine first, so a 2.0 plant (Gallo) is served by
exactly the code it was before.

**What the views read.**

| View | Reads |
| --- | --- |
| `GET /api/browse/{name}` (Summary) | The design: site (name, industry, description in its own words), the interview's audience, areas with their assets (type, parent, states with categories, materials their operations produce), buffers (material, unit, capacity, from, to), materials, KPIs with their `expect` band, stories with their moments (planned times, the asset each acts on), every tag's asset and unit, counts. `engine: "design"` tells the page which Summary to draw |
| `GET /api/browse/{name}/overview` | Historian: every tag's latest value. Postgres (core tables, industry-neutral columns): row counts per table, the newest 500 `downtime_events` (asset, area, category planned/unplanned, reason, failure, start, end) and each asset's current row in `asset_states` (`DISTINCT ON (asset_id)`). The **insight** (below): KPI values, buffer levels, each area's utilization and downtime, each asset's state, the story moments with the time each actually showed and the rows it wrote. A failed insight is reported in `insightProblem`; the rest is still shown |
| `GET /api/browse/{name}/series` | The design's tags grouped by area (`lines`) and asset (`equipment`), tags without an asset under `plantTags`, in the same shape as a 2.0 plant so the Time series view serves both; `measure` is the tag's name with its unit |
| `GET /api/browse/{name}/tables`, `…/rows` | The tables the runtime created (`DesignConnectSpec.Tables`: core then domain, natural key first, standard columns last), with row counts; rows paged and searched exactly as for 2.0 (the table by its physical name or its plain name in the design, 3.0.0-rc.2) |
| `GET /api/plants/{name}/connect-spec[?format=json]`, `…/atlas-starter` | `DesignConnectSpec`: every table with columns (type, unit, description), key, references and its incremental query; the record templates; the Atlas starter |
| `GET /api/plants/{name}/demo-guide[?format=html]` | The design's stories and the insight (below) |
| `GET /api/plants/{name}/gage/{prompts\|connect\|atlas}`, `GET /api/interviews/{id}/gage/…` | The design (a draft's kit uses the names the plant gets when built) |

**The insight** (`Web/DesignInsights.cs`). KPIs, buffer levels and when each story moment
showed are not stored anywhere, so the page runs the design offline from the plant start
to the delivery point (min(tag cursor, now)) with the stored anchor, which reproduces
exactly the history the live plant wrote. The result is cached per plant for 5 minutes,
keyed by simulation, model hash and anchor (a rebuilt plant never reads the old one), and
reused only for a delivery point at most 5 minutes later than the one it was computed for
(during a backfill the delivery point moves days a minute; before 3.0.0-rc.1 an insight from
early in the backfill was shown for up to 5 minutes after the plant went live);
concurrent readers wait for one computation. The Summary refreshes every 15 s and reads
the cache.

Cost bound (3.0.0-rc.1). Rerunning the whole history grows with the plant's age (steel
example: 3.2 s at 30 days, 4.8 s at 90 days, 11.4 s at 180 days). Once a plant is older
than 31 days, each computation also captures an engine snapshot (a checkpoint) at 30 days
before the delivery point, and the next computation resumes from it, so a refresh reruns
30 days plus at most one day whatever the plant's age: steel 1.6-2.0 s at 90 and 180 days,
data center 0.6 s, biologics 0.01 s (measured, `DesignInsights`, in tests). Only the first
computation after the web process starts replays from the plant start. Resuming is exact,
so buffer levels, asset states and KPIs whose aggregate windows are at most 30 days equal a
full replay's (tested); a KPI with a longer window reads only the last 30 days. Areas and
the failure count cover the run from the checkpoint (`FromUtc`). Story moments any earlier
computation saw are kept, so moments before the checkpoint still show when they happened.

**The Summary page** has the 2.0 layout: a paragraph in the plant's own words (the site's
description, what it makes from the audience, areas and assets, materials, rows so far
from its own domain tables, its stories and when the latest moment showed, how many
assets run now), key numbers (KPI values with the expected band, downtime events and work
orders, days of history), the process flow, the timeline, the stories with their moments
and the records so far. **Flow:** one row per area; its assets in flow order with each
buffer between the asset that fills it and the one that draws from it (a buffer that
feeds the next area closes the row, labeled with it), the buffer drawn as a tank with its
fill from the insight, each asset with its state LED (category: running green, starved,
blocked or setup amber, down or maintenance red, else grey), its first live number tag
and a purple badge counting its story moments. Tokens move along a row while any of its
assets runs, labeled by the material on the move (`liquid steel`, `slab`; `seed culture`)
or, in an area without material buffers, by what most of its assets' tags measure
(`power`, `flow`, or `heat` for temperatures; else the area's process). **Timeline:** one lane per area with
unplanned downtime red, planned work amber and story moments purple (at the time each
showed; moments still to come hollow, the axis extended up to three days ahead); moments
on no asset get a Site lane. Light and dark themes and phone width as the rest of the page.

**The demo guide** (`DemoGuide.BuildDesign`): who is in the room (the interview's
audience in the user's words), where the data is (Dataset, tables by name), the KPIs so
far with their expected bands, and per story its pitch, why it matters to this audience,
a numbered walk-through of its moments in time order (time, what happens in the story's
own words, which tags to trend and which rows to open; moments not reached yet are marked
still to come), then **the red herring** and **the reveal** spelled out with the tag to
trend from the hidden cause's start. Every table, tag and row named exists in the plant.

**Gage kit.** Prompts: one per story (the asset most of its moments act on, its tags,
downtime_events and work_orders; expect the stops, the first signal and the cause), the
KPIs, a stop-to-work-order trace, two of the domain tables. Connect brief: the Historian
connector for the plant's Dataset and the PostgreSQL connector with one query topic per
table (core and domain, each with its references), then template topics: each domain
table's row by its key (`Plant/heats/Record/[HeatId]`) and the properties Atlas binds.
Atlas brief: site, areas, assets with their type (and parent), one sensor per tag with its
unit under its asset (or the site), materials and people, and the query properties: an
asset's open work orders, downtime, state history and its rows in every domain table that
references assets; an area's downtime; a material's lots; a person's assigned work orders.

**References** (foreign keys, `DesignConnectSpec`): the core tables' fixed relationships
(`work_orders.asset_id` → assets, `work_orders.downtime_id` → downtime_events, …); then for
a domain column, in order: a rule sets it to `latest('t', 'its_key', …)` of another table's
key; its name is the key of exactly one other table (`heat_id` → heats); a rule sets it to
exactly an event field that carries a core key (`event.asset` → assets, `event.downtime`,
`event.workOrder`, `event.lot`, `event.inputLot`).

**Pipeline hardening in this phase.** A KPI that still fails validation after the signals
stage's two repairs is dropped instead of failing the design: nothing references a KPI (no
formula, rule, story target or quality check can name one, and the engine never evaluates
KPIs while a plant runs), so the stage is checked again without it and accepted. The drop
is recorded in a stage row (input `mode: "kpis_dropped"` with each KPI's id, name and
errors; not counted as a model call), in the progress text ("done, without 1 KPI it could
not fix (name)"), and as a **minor** finding (source `pipeline`, owner stage signals) that
is stored with the review and shown to the reviewer. A stage with any other error still
fails. The `design.formula.unit` message for a count left in a ratio (h/each where h is
needed) now says what the formula gives and what the field needs, that the count still
carries its unit, how to divide by a count (`x / (n / 1 [each])`, or multiply by
`1 [each]`; a bracket unit always follows a number) and gives the rewritten formula.

## 3.0: the design-file service (design files, Phase 2)

Design files are written in a Claude session, not by the AI interview (owner decision,
December 17, 2026; plan `docs/12172026_design-files-mcp-evergreen-stories/`). PlantSim
takes a 3.0 design file (`kind: plant-design`, [plant-design-format.md](plant-design-format.md))
directly: it validates it, previews it with the same deterministic checks the pipeline's
review runs, builds and hosts it, updates it in place, removes it, reports its story
moments past and upcoming, and hands back its Connect spec and Atlas starter. 2.0 plant
models are refused (`design_file.not_a_design`). The logic is `DesignFileService`
(`Web/DesignFileService.cs`), with typed results and `DesignFileRefusal` (status, code,
message, validation issues) for every refusal; the endpoints (`Web/WebApp.DesignFiles.cs`)
are thin, and Phase 3's MCP tools call the same service in process.

**Requests.** The file travels as `{"design": { … }}` (or a string holding the file), with
the route's options beside it. These routes accept bodies up to **2 MiB**; every other
route keeps 64 KiB. The host, origin and JSON checks are those of every route (no login,
LAN only). Errors are `{"error": {"code", "message"}}`, plus `errors` (code, path, message;
at most 50) when the design did not validate.

| Method and path | Body / query | Answer |
| --- | --- | --- |
| `POST /api/design-files/validate` | `design` | 200 `{valid, anchorUtc, simulation, tablePrefix, industry, tables, tags, stories, recurringStories, issues, issuesOmitted}`; an invalid file is `valid: false` with its issues (code, path, message), not an error |
| `POST /api/design-files/preview` | `design`, `hours` (1-720, default 72) | 200: the run from the history start to now + `hours`, nothing written. `blockingFindings` and `findings` (severity, section, path, problem, fix: tags out of range, idle areas, duplicate rows, KPI bands, nameplates, supply/return pairs, run-time issues such as `design.story.recur_stale`; `DesignReview.EngineFindings`; plus the service's own minor finding `design.story.no_occurrence_in_backfill` at `$.stories[i].recur.first`, with `code` set, for a recurring story whose first occurrence starts after the anchor or whose `first` upper bound is not below the backfill, so a demo might have no example of it on day one; `DesignStorySchedule.BackfillGaps`), `tables` (physical names, rows, inserts, updates), `tagCount`, `tagsOutOfRange`, `kpis` (value with its `expect` or built-in band and `inBand`), `areas`, `duplicates`, `occurrences` (recurring stories in the window), `moments` (tags and rows to look at), `issues`; lists are capped and `*Omitted` counts the rest |
| `POST /api/design-files` | `design`, `backfillDays` (1-60, optional; replaces the file's `backfill`) | 201: built. The plant's own Dataset (named after the simulation), its tables, a file interview that owns it, the design stored as an approved design version, then hosting (backfill, then live). `{simulation, engine, tablePrefix, tagCount, anchorUtc, startUtc, dataset, datasetCreated, tables, interviewId, designId, message}` |
| `PUT /api/design-files/{name}` | `design`, `confirm: true` | 200: rebuilt in place with the anchor at now (tables dropped and created again, its own Dataset emptied and reused, names kept; the older design version superseded). `{simulation, anchorUtc, startUtc, dataset, datasetEmptied, droppedTables, tables, designId, message}` |
| `GET /api/design-files/{name}/stories` | `pastDays` (0-30, default 7), `aheadDays` (0-30, default 3) | 200: story moments for demo preparation (below) |
| `GET /api/design-files/{name}/integration-spec` | `format=markdown` for the Markdown alone | 200 `{simulation, dataset, built: true, spec, atlasStarter, markdown}`: `DesignConnectSpec` for the Dataset the plant writes to |
| `POST /api/design-files/integration-spec` | `design` | The same for a file not built yet (`built: false`, Dataset named after the simulation); nothing written |
| `GET /api/design-files`, `GET /api/design-files/{name}` | | Page plants and their state: `source` (`file` or `interview`), engine, Dataset, hosting switch and state, `deliveredThroughUtc` and `lagSeconds`, rows applied, points published and failures since the process started hosting it |
| `DELETE /api/plants/{name}` | `confirm=true`, `deleteDataset=true` | The page's remove, unchanged (it now runs through `DesignFileService.Remove`) |
| `GET /api/plants` | | The Plants list, unchanged |

**Refusals** (each message says what to do): `design_file.body_required`,
`design_file.design_required` (the body is the design itself: wrap it), `design_file.invalid_option`,
`design_file.empty`, `design_file.invalid_json`, `design_file.not_a_design`,
`design_file.too_large` (413), `design_file.invalid` (422, with `errors`),
`design_file.invalid_hours`, `design_file.invalid_backfill_days`, `design_file.invalid_window`,
`design_file.plant_exists` (a page plant: update it; another tool's: rename),
`design_file.dataset_exists`, `design_file.name_mismatch` (an update must keep the
simulation name), `design_file.confirm_required`, `design_file.unchanged`,
`design_file.plant_not_found`, `design_file.not_design_plant` (a 2.0 plant),
`design_file.owner_unknown`, `design_file.busy` (the owning interview is mid-turn),
`design_file.dataset_failed` (502; nothing dropped, the plant runs as before),
`design_file.rebuild_failed` (500; the old tables were dropped, build the file again),
`plant.not_owned`, `remove.*` as before, and database failures with their own code (503).

**Ownership.** The page stops, starts, rebuilds and removes only plants approved in one of
its interviews (`flowsim_interviews.approved_simulation`). A build from a file creates a
**file interview**: an interview record (flavor design, needs `{"source": "file"}`, no
messages) that approves the plant, so the Plants tab, the browser, the downloads and remove
treat it like any page plant, with no schema change. Its design is stored in
`flowsim_designs` as a version of that interview (notes `source: file`) and approved; an
update stores the next version (`based_on` the previous) and supersedes the older. An
update also works for a plant approved in an AI interview: that interview gets the new
design as its approved draft (its old preview is cleared), so the interview page shows no
pending change. If the file interview cannot be stored after the tables were admitted, the
tables and the new Dataset are removed again and the build is refused.

**Shared build steps.** `PlantBuild` (`Web/PlantBuild.cs`) holds the steps every page build
shares, in one place: the anchor (now, whole seconds), claiming the plant's own Dataset (a
name Historian already has is refused), admitting the tables (deleting the new Dataset again
if that fails), registering and hosting, and the rebuild in place (stop, empty the Dataset,
drop, admit, register, start; a failure before the drop restarts the old plant). The
interview's Approve (2.0 and 3.0) and rebuild use them with their own errors, unchanged;
build, update and remove from files run one at a time in the process.

**Story moments** (`GET …/stories`, `DesignFileService.Stories`). `throughUtc` is how far the
plant has delivered (its tag cursor, at most now). **Past** occurrences, in
[now − `pastDays`, through], come from the plant's own run (the insight run of the browser
and demo guide, `DesignInsight.RunMoments`, every occurrence rather than each event's latest),
so times and rows are those the live plant wrote; each event has its planned and actual time,
`hoursAgo`, the tags to trend and the rows it wrote (physical table and key). **Upcoming**
events, in (through, now + `aheadDays`], come from `DesignStorySchedule` (recurring stories)
and the anchor (one-time stories), with the same tags the engine will record
(`DesignStoryLinks.Tags`, which the engine's moments now use too) and no rows yet. Each
occurrence carries its start and end (a recurring story's span from the schedule), whether
its window or another story moved it, and a trend window from an hour before its start to an
hour after its end (a past one's stops at what was delivered). An occurrence in progress is
listed in both: fired events under past, the rest under upcoming. `stories` sums up each story:
whether it recurs, its latest start up to through and its next start after it. Up to 200
occurrences per list (the most recent past ones and the nearest upcoming ones are kept).

## 3.0: the MCP server (design files, Phase 3)

`/mcp` (Streamable HTTP, stateless) in the web container is an MCP server named `plantsim`
(`Web/PlantSimMcp.cs`, the official C# SDK `ModelContextProtocol.AspNetCore` 2.4.0). A Claude
session connects with `claude mcp add --transport http plantsim http://<host>:8480/mcp` and works
through the tools: `get_design_format`, `list_examples`, `get_example`, `validate_design`,
`preview_design`, `build_plant`, `update_plant`, `remove_plant`, `list_plants`, `plant_status`,
`start_plant`, `stop_plant`, `story_moments`, `get_integration_spec`, `get_table_rows` and
`get_tag_values`. The server's instructions teach the workflow (format, write, validate, preview
and fix, build, story moments, integration spec; Connect and Atlas are built with their own MCP
servers). Tools, inputs, errors and safety: [plantsim-mcp.md](plantsim-mcp.md).

- **Same code paths.** Each tool calls `DesignFileService`, `PlantBrowser` (rows, tables,
  series, trend) or the hosting service in process, so validation, refusals, limits and
  ownership are those of the page and the HTTP API. `start_plant` and `stop_plant` use
  `DesignFileService.Start`/`Stop` (the page's own stop and start take the same steps).
- **Answers** are compact JSON text; refusals are tool errors with the service's
  `{"error": {"code", "message"}, "errors"?}`. Unexpected failures answer `mcp.tool_failed` and
  log event `mcp.tool_failed` with the tool and error type only.
- **Bounded reads.** `get_design_format` returns the contents, one section or all;
  `get_example` returns a file over 48 KB as an outline to read by top-level field;
  `get_table_rows` returns 1-50 rows (`PlantBrowser.Rows` with a smaller page size);
  `get_tag_values` reads 1-4 tags over 1-744 hours, thinned to 200 points per tag
  (`TrendThinning` with a smaller maximum). The format reference and the examples are embedded
  in the web assembly, so the container needs no docs folder.
- **Request guard.** `/mcp` answers only on `FLOWSIM_WEB_ALLOWED_HOSTS` (421), refuses any
  `Origin` other than its own on every method (403 `web.cross_origin`; MCP clients send none,
  browsers always do, which stops DNS rebinding) and takes requests up to 2 MiB + 64 KiB
  (`WebApp.MaxMcpRequestBytes`; 413 `mcp.request_too_large` on `Content-Length`, Kestrel's limit
  otherwise). No authentication (owner decision): LAN only. `update_plant` and `remove_plant` do
  nothing without `confirm: true`.

## 3.0 engine

`IndustrialDataSim.Core.Design.DesignEngine` runs a loaded plant design
(`DesignLoader.Load`) on one clock: `DesignEngine.Run(design, endUtc, from?, snapshotAtUtc?, options?)`
returns a `DesignRun` with the row changes, each asset's state segments, the failure
records, the warning ramps, the occurrences rules will react to, run-time issues and,
when asked, a snapshot; and for the material: buffer level segments, finished
batches, cycles and runs (`OperationRecords`, with phase spans), lots with their
parents, orders, demand firings, and per-operation and per-buffer totals since the
plant start. `options.PlantedFailures` plants a failure of a mode at an instant
(optionally with a fixed repair time): the test hook for the cascade. It sits beside the 2.0 engine and shares only
plumbing with it (`Core/Plant/Shared`: the event key and whole-second rounding, the
change log, readable id allocation), moved out of `PlantEngine` without changing its
output: `PlantGoldenOutputTests` hashes the change log and a tag grid of
bluebird-bev and every available storyline on each base over 7 days, recorded before
the move. Status: phases 3-5 of the 3.0 plan. Since Phase 5 the run also holds the
rows rules wrote (`RuleWrites`), the quality results (`QualityResults`), the story
moments (`StoryMoments`) and the tags (`Signals`, an `ISignalSource`), and
`DesignPreview.Build(run)` summarizes it.

### Events and their order

Pending events are plain data (`DesignEvent`): `Transition` (an `after` delay
elapsed), `FailureDue`, `FailureDetected`, `WorkOrderAssign`, `WorkOrderStart`,
`WorkOrderComplete`, `ShiftStart`, `PreventiveDue`, `Timer` (an asset's periodic
condition and rate check), `OperationEnd` (a batch or cycle has processed),
`OperationBoundary` (a continuous lot size or order reached), `BufferWatch`,
`ChangeoverDone`, `DemandDue`, `PlantedFailure`, and since Phase 5 `PatternTimer` (a
`timer:` period of rules and checks), `StoryEvent`, `StoryFailure` (a story failure,
retried while its asset is out of service) and `HoldRelease`. Event times round up to whole
seconds (except a buffer's empty or full watch, which rounds down; see below). Events
at the same instant run completions (work orders, batch ends, lot boundaries) first,
then failures, detections and story events, then transitions, condition checks, work starting,
buffer watches and changeover ends, then preventive plans, demand, timers and hold
releases, then
assignment; within one level, in the order they were queued. Shift starts, preventive
due dates and demand firings are queued a day at a time as the clock reaches each day,
with fixed calendar orders, so queuing them lazily cannot change the order. Every
event begins by settling continuous flows to its instant and ends by restarting
waiting assets and closing buffer level segments.

### Asset state machines

Every asset starts in its `initialState`. A transition fires while the asset is in its
`from` state when its trigger holds: `when` only, the condition is true at a check;
`after` only, the delay (drawn when the state is entered) has elapsed; both, the delay
has elapsed and then the condition is true. Conditions are checked every
`checkEvery` (an optional asset field, 10s-15m, default 1m, aligned to the plant
start) and on every event touching the asset (its failure, the detection, a work order
starting or completing on it, an after delay). The highest `priority` wins, then the
first declared. A new state holds at least until the next check or event. Each state
is an `asset_states` row (inserted on entry, closed with its end and minutes) and a
segment (`DesignStateSegment`: start, end, state, category, reason); the timeline
keeps the state marks signals read.

### Failures

Each failure mode has its own random stream (`failure:<id>`): its time to failure is
drawn in **running hours** (exponential, mean `mtbf`) and counts down only while the
asset's state category is `running`. Adding or removing a mode never moves another
mode's draws; formula draws are keyed by ids (`failure:<id>.mttr`,
`asset:<id>.transitions[n].after`, `preventive:<id>.duration`) and by the asset's own
state-change count or the repair's number, so they do not shift either. When the hours
are used up the asset fails:

1. A `downtime_events` row (unplanned) opens. The design's own transition (for example
   `melting -> down when failure.active`, priority 10) takes the asset down; if none
   fires, the engine moves it to its first `down` state. While a failure is
   unrepaired (or preventive work is in progress) no transition may enter a running
   state.
2. `detection` minutes later the downtime gets its `detected_utc` and a corrective
   `work_orders` row (priority high) is created with its `work_order_status` history.
3. Assignment (the 2.0 rule): corrective before preventive, then oldest, then id; a
   free person who is on shift and has the skill, the one with the fewest completed
   orders first. Work with nobody eligible waits for someone to finish or for the next
   shift (a night trip needing a day-crew skill waits for the morning).
4. The technician arrives 5-20 minutes later (`in_progress`; the asset's
   `workOrder.started` becomes true) and repairs for the `mttr` formula's minutes.
5. On completion the downtime closes, the failure is repaired, the next time to
   failure is already drawn, and the design's transitions return the asset (for
   example `repair -> idle when workOrder.completed`). If none fires and the asset is
   still in a down or maintenance state, the engine returns it to the state it was in
   before the failure.

`failure.warning` is 1 - remaining running hours / lead hours (the longest symptom
`leadHours`), clamped to 0..1, and 1 while the failure is unrepaired. The run records
it as linear `DesignWarningSegment`s, only where it is above 0 and from the instant the
ramp begins (so a symptom does not creep up over the days before its lead time);
`DesignRun.WarningAt` reads them, and symptom signals read them through the timeline,
together with story `degrade` ramps. A planted or story failure that comes before its
clock is due shows no ramp, only the step to 1 at the failure.

### Preventive work

The optional `maintenance.preventive` section of a design lists plans (asset, `every`,
`startHour`, `duration` formula, `skill`, optional hold `state`). When a plan is due a
preventive work order (priority low) is created, unless the previous one is still open.
When its technician arrives the asset is taken out of service: a planned downtime row
opens and the asset moves to the hold state (its first maintenance state by default)
until the work is done, then returns as after a repair. Preventive work on an asset
with an unrepaired failure waits for the repair.

### Core tables

At the first instant the engine writes the reference rows (`assets`, `materials`,
`people`, `skills`, `person_skills`); then `asset_states`, `downtime_events`,
`work_orders` and `work_order_status` as things happen. Keys are readable
(`WO-000001`, `DT-000001`, `AS-000001`, status rows `WO-000001-02`); `id()` in formulas
gives `CO000001`, lots `H000001`. Table names in the change log are the core names;
the plant's prefix is added when rows are stored (Phase 6). `lots` and
`lot_genealogy` rows are written as lots complete (below); demand generators write
rows to their own (domain) tables.

### Operations

An operation runs while its asset is in one of its `runsIn` states; entering such a
state starts or resumes it, leaving one stops or pauses it (a failure, preventive work,
a changeover, a design transition). The engine is industry-neutral: it knows modes,
flows and buffers, never furnaces or fillers.

- **Batch and discrete** (a discrete cycle is a batch without phases). A batch starts
  when the asset is in a run state, in service, no batch is in progress and every
  buffered input holds its quantity. Quantities are evaluated at each attempt with
  random draws keyed by the batch number (a retry draws the same values but reads
  current levels). Inputs are taken at the start, oldest lot first; then `duration`
  (or `cycle`) and the phases are evaluated, so they may read `op.consumed(...)`.
  Phases split the duration in proportion to their own durations. A pause stops the
  processing clock; resuming continues it. At the end outputs are evaluated and put
  into their buffers if they fit; otherwise the batch holds them and the asset waits
  blocked. Then the asset's conditions are checked (the end of a batch touches the
  asset, and `op.done` is now true): a transition such as a bioreactor's
  `culture -> turnaround when op.done` ends the run of batches; otherwise the next batch
  starts at once if it can.
- **Continuous**: the rate (per hour) times each flow's quantity per unit of rate gives
  each flow per hour. The rate and the flow quantities are evaluated when a run starts
  and at every check of the asset (`checkEvery`; an asset with a continuous operation
  is always checked), with random draws keyed by the run, so the rate changes only when
  what it reads changes. Flows are exactly linear between events: each event first
  moves the material since the last one (`Settle`). Slowing down is the design's: a
  rate formula reads its buffers (the steel caster's speed follows its ladle queue);
  stopping at an empty or full buffer is the engine's.
- **Records and events**: each finished batch, cycle or run is a
  `DesignOperationRecord`; `operation.started` and `operation.finished` occurrences
  carry `asset`, `operation`, `lot`, `inputLot`, `duration`, `consumed`, `produced`,
  `phaseTime` and `order`. `op.*` reads the asset's operation in progress (or the
  operation a formula belongs to): `active`, `done` (processed, including a batch
  holding its outputs), `elapsed`, `progress` (batch: processing fraction; continuous:
  fraction of the lot size), `phase`, `phaseElapsed`, `phaseProgress`, `lot`,
  `consumed`, `produced`.

### Buffers, starvation and blocking

A buffer's level changes in steps (batches take inputs at their start and put outputs
at their end) and linearly (continuous flows). Its history is a list of linear
`DesignBufferSegment`s; `DesignRun.BufferLevelAt` reads it, and signals read
`buffer("x").level` from the timeline.

- **Limits are exact**: when continuous consumers would empty a buffer, a watch event
  runs at the last whole second before it empties; the consumers stop there and their
  assets go to their first `starved` state. Under one second of flow stays in the
  buffer, so levels never go below 0. Producers filling a buffer stop the same way one
  second short of capacity and go to their first `blocked` state. Levels are never
  clamped: what goes in and out balances exactly (`DesignRun.BufferTotals`).
- **Restart**: a waiting asset returns to the run state it came from when its material
  or room is back: a continuous consumer when the level reaches the buffer's `low`
  mark (default 10% of capacity, and at least 10 seconds of its flow), a continuous
  producer when it falls to `high` (default 90%), a batch consumer when its quantity
  is there, a held batch when its outputs fit. Restarts driven by a continuous flow
  are watch events at the first whole second the level is reached; restarts after a
  step happen at the step's instant. A continuous operation never restarts in the
  instant it stopped.
- **The asset's states**: the design names the waiting states by giving the asset a
  state of category `starved` or `blocked`; without one the asset keeps its run state
  with the operation stopped. An asset that enters a starved or blocked state any other
  way (a design transition, a return from repair) waits the same way for its
  operation. Its design transitions still apply while it waits (the steel caster turns
  around after 20 minutes without a ladle). Failure clocks count only `running`, so a
  starved or blocked asset does not wear.

### Lots and genealogy

An operation with a `lotPrefix` makes lots of its first produced material: one per
batch or cycle; for a continuous operation one per `lotSize` (a boundary event) or per
run. A lot's parents are the lots it consumed from its buffered inputs, first in,
first out per buffer, with the quantity taken from each. An operation without a
prefix passes its first buffered input's lots through in proportion, so genealogy
reads coil → slab → heat though the material changes on the way. A buffer's initial
stock is untracked material used first. When a lot completes the engine inserts its
`lots` row (status `complete`, `created_utc` its start), one `lot_genealogy` row per
parent and a `lot.created` occurrence (`lot`, `parentLot` = the parent that gave the
most, `material`, `asset`, `operation`, `quantity`, `sequence`, `duration`, `order`).

### Demand and orders

Each generator writes a row to its table when it fires (fields by formula, reading
`event.quantity`, `event.due`, `event.sequence`) and emits `demand:<id>`. Orders
arrive as a Poisson process with mean interval `every`; each UTC day's arrival times
come from the generator's own stream `demand:<id>:<yyyy-MM-dd>`, so adding a
generator or a day never moves another's arrivals and a snapshot needs no stream
position. `dispatch`, `profile` and `calendar` generators fire at the plant start and
every `every` after; an operation or signal follows a dispatch target or load level
with `latest()`. Due times are whole seconds.

An operation with `orders` works one order at a time, earliest due first (then
earliest arrival). What it makes of the ordered material counts toward the order
(continuous: a boundary event at the instant the quantity is made); then it takes the
next. Before an order whose changeover field (or material) differs from the previous
order's, the asset goes to the changeover state for the changeover duration (keyed by
the changeover's count), then back to its run state; an interrupted changeover starts
again when the asset returns to the changeover state. Without open orders an
operation makes to stock, and a running continuous operation takes a new order the
moment it arrives. `DesignRun.Orders` lists each order's operation, start, completion
and amount made.

### Rules and domain rows

Every occurrence (`operation.started|finished`, `asset.state`, `failure.detected|repaired`,
`lot.created`, `demand`, `quality.result`, `story`, `timer`) is matched against the
rules in declaration order at the instant it happens, then against the quality checks.
An `insert` rule evaluates `when`, then the key; a key that already exists is the design
error `design.rule.duplicate_key` (reported once per rule in `DesignRun.Issues` with
the rule's path, the row is not written); otherwise every column starts empty and each
`set` formula fills its column. An `update` rule finds the row by its key (`row.*`
reads its values before the change); a key with no row is `design.rule.missing_row`
unless `when` is false. A key formula that reads `row.*` visits every row of the table
in first-write order (late orders). A key that is empty or fails is
`design.rule.empty_key`. Rows go into the change log like every engine row, so the
store applies them unchanged. Rule random draws are keyed by the rule's firing count
(`rule:<id>.set.<column>`), never by order. `lookup(table, key, column)` reads any row
of any table as it is now, `latest()` the most recent insert. `timer:<period>` fires at
the plant start plus whole multiples of the period.

### Tags (signals)

`run.Signals` is an `ISignalSource` (`Tags`, `ValueAt(tag, utc)`; `DesignTag` has the
name, JSON value type, unit, sample period, asset and range): a tag's value is a **pure
function of the instant** and the run, so a host can sample any window in any order and
a resumed plant publishes exactly what a straight run would.

- **The timeline** (`DesignTimeline.cs`): the engine records, per asset, buffer, failure
  and table, what the plant was doing: state marks, operation episodes (start, end,
  processing stretches, phase shape, holding, lots), buffer level segments, warning
  ramps, failure and work order spans, and every row's versions. An instant sees the
  state after every change made at it. Signal formulas are evaluated against it at the
  sample instant: `self.state`, `op.*` (continuous runs report progress 0 and no
  amounts), `buffer()`, `failure.*`, `workOrder.*`, `lookup()` and `latest()` (rows as
  of the instant), `story()` and time.
- **Grid**: a tag samples at whole multiples of its `sample` since 0001-01-01 UTC (a 1h
  tag on the hour), from the plant start; other instants give no sample.
  `signal("other")` in a tag formula reads the other tag's last sample at or before the
  instant, and its first sample before it has one (a plant starts at anchor minus
  backfill, rarely on every grid; without this a 1-minute tag reading a 5-minute tag
  failed for the first minutes of a plant built at an odd time).
- **Value**: formula, plus each symptom of a failure whose warning is above 0, plus the
  story effects on the tag (shift, hidden cause, red herring), plus the `noise` field
  (stateless, keyed by tag and sample time), then the tag's type (integers rounded),
  about seven significant digits, and **clamped** to `range`. `DesignSignals.Sample`
  says whether a value had to be clamped; the preview counts them. A formula that fails
  at an instant publishes no sample then (reported once in `DesignSignals.Issues`).
- **previous() and sumLast()** make a formula stateful; such a tag is replayed along
  its own grid from the start of the UTC day before the instant's day (never before the
  plant start): `sumLast` windows (at most 24 h) are always complete, `previous(x)` is
  the previous sample's value, and a value held with `previous(signal(...))` is held for
  at least a day before falling back to its initial value. Each sample is computed at
  most twice (once as the next day's warm-up).
- **Engine-time reads**: rules, quality checks, demand fields and engine formulas read
  `signal("tag")` as the tag's last published sample strictly before the instant, and
  `mean()`/`integral()` as the time-weighted mean or integral (unit times hours) of the
  published samples in the window (each sample holds until the next). Those samples
  are final when read, so a heat's `energy_mwh` equals the integral of the published
  power tag exactly.

### Quality checks and holds

A check samples every `sampleEvery`-th event of its pattern. Its parameter values are
formulas (draws keyed by the check's result number); a result passes when every value
is within its limits. A failed result with `onFail` opens a hold: a row in the hold
table with the columns the engine knows (key `QH000001` style, from the table name's
initials or first three letters and `id()`'s counters; `lot_id`/`batch_id`,
`check_id`, `parameter`, `reason`, `held_utc`, `asset_id`, `status` on_hold, ...),
the lot's `lots` row goes on_hold, and after the `release` formula's duration the row
gets `released_utc`, the `disposition` and status released. Then `quality.result:<check>`
is emitted (`check`, `lot` (the event's lot, else its input lot), `asset`, `passed`,
`result("parameter")`). Results are `DesignRun.QualityResults`.

### Stories

Each story event is queued at its anchor-relative time and emits `story:<story>.<event>`
for rules. `fail` fails the target mode (retrying every 10 minutes for up to 12 hours
while the asset is out of service; the failure record's `Story` names the event);
`degrade` ramps the failure's warning (and so its symptoms) from 0 at the event to 1
at the story's next `fail` of that failure, else `hours` later where it plants the
failure; `shift`, `hidden_cause` and `red_herring` move a target tag (see the format)
or are markers that formulas read with `story("id").active` and `.progress`; `hold`
forces the next quality result about its target to fail; `note` only marks the moment.
`DesignRun.StoryMoments` lists, per event that fired, the planted and actual times, the
tags and rows to look at (downtime and work order of a failure, the hold row, rows
rules wrote on the story event) and what it reveals.

**Recurring stories** (design files, Phase 1; `recur` in the format). A recurring
story's events are relative to the start of each occurrence, and its occurrences
follow one another at seeded random intervals for as long as the plant runs, so a
live demo always has recent examples and never needs re-anchoring.
`DesignStorySchedule` (one per design object, thread-safe) places them as a pure
function of the design and its start: occurrences across all recurring stories in time
order (ties by declaration order); occurrence 1 `first` after the plant start,
occurrence n+1 `every` after occurrence n's actual start, each with its own random
stream (seed, `story:<id>:<n>`) that draws the interval in whole minutes and then every
range parameter of its events; then moved to the next local minute inside `hours` /
`days` (site time zone, stepping through UTC minutes so daylight saving changes need no
special case), then past any occurrence of another story sharing an asset (targets,
failures' assets, operations' assets, tags' assets; one-time stories count as the
stretch from their first event to their last event's end) until `spacing` clears. A
moved candidate is placed only once it is again the earliest, so each occurrence is
checked against all earlier ones. The schedule is cached and extended on demand
(`Between`, `Latest`, `Occurrence`), so tags stay pure functions of time without an
endless list.

The engine queues only each recurring story's next occurrence (`StoryOccurrence`
event); when it starts, its events (`StoryEvent` with `Occurrence`) and the following
occurrence are queued. Degrade ramps, tag effects (`RecurringStoryEffect`) and
`story("id").active`/`.progress` of a recurring story are looked up by time from the
schedule: an occurrence's span (latest event plus a degrade's, effect's or repair's
length) is shorter than `every`'s lower bound, so only the latest occurrence can be
acting. The story event carries `event.occurrence` (1, 2, ...; 1 in a one-time story)
so rule rows can be keyed per occurrence; failure records (`StoryOccurrence`),
quality results (`StoryOccurrence`), armed holds and moments (`Occurrence`) record the
occurrence (0 for a one-time story). One-time stories behave exactly as before.

The preview lists the occurrences in its window (`StoryOccurrences`; the summary marks
moved ones) and reports `design.story.recur_stale` (`DesignStorySchedule.StaleIssues`)
when a story went longer without an occurrence than its limit: `every`'s upper bound
plus its span, its window's longest closed stretch (plus an hour for daylight saving)
and one occurrence of a story sharing an asset (span plus spacing). That only happens
when windows and spacing keep crowding a story out. The fixture
`examples/designs/recurring-stories-demo.json` (the data hall with three recurring
stories; `DesignRecurringStoryTests`) stays within its limits over 180 days.

### Preview

`DesignPreview.Build(run, options?)` returns a `DesignPreviewReport`: every table's row,
insert and update counts with example rows; every tag's range check (each sample, at
most once a minute by default), raw minimum, maximum and mean and its values on an hourly
grid; utilization and planned and unplanned downtime per area; buffer extremes; KPI
values at the run's end (`rows`, `timeIn`, `produced`, `consumed`, `meanRepair`,
`mean`, `integral` over the run); the story moments, the occurrences of recurring
stories (`StoryOccurrences`) and every run-time issue (with `design.story.recur_stale`).
It also lists duplicate rows (`Duplicates`, from the rule writes): an event that wrote
the same key of a table twice (`same_key`), or two rules that inserted rows identical
apart from the key for one event (`same_row`, columns holding the row's own key left
out). `Summary()` is a plain-text, industry-neutral summary. For the three proving
designs it reports no tag out of range, no issue and no duplicate (`DesignFixtureTests`,
`DesignPipelineTests`).

### Snapshots

`DesignSnapshot` (`DesignEngine.EngineVersion` 4, which still resumes version 3; separate from 2.0's; older versions
are refused) holds the
pending events with their ordering keys, every failure stream's position, the
counters (change sequence, event order, failures, engine and formula ids), the
formula state store (`previous`, `sumLast`), the last good value of duration
formulas, which formulas already reported a run-time error, each asset's state
machine and out-of-service episode, failure clocks and open warning segments, open
work orders, technicians, preventive calendars and unrepaired failures; and every
buffer (level, net rate, open level segment, queued watch, lot queue, totals), every
operation (batch or run in progress, phases and processing stretches, rates, open lot
and its parents, current order and changeover, totals), each asset's wait, every
demand generator (count and open orders), the latest row of each table, lot id
counters, the instant flows are settled to and planted repair times. Since version 3
also the last 74 hours of the timeline (what a resumed run's tags and engine-time
`mean()`/`integral()` can still read: two replay days plus a 24-hour window), each
rule's firing count, each check's counters, armed story holds and open quality holds,
and rows by what can still read them: every key, the window's rows with their versions
and, for older rows, the columns formulas can read (`row.*` of the table's update rules,
`lookup()`/`latest()` columns; since version 4) of tables that update rules change or
formulas `lookup()`, every key of other tables insert rules write (a duplicate must
still be found), and only recent rows of the rest. Pending story events, story failure retries, timers and hold releases are
events. Recurring stories (still version 4): queued story events, story failures and
armed holds carry their occurrence number (absent, so 0, in older snapshots, which
never have recurring stories; `DesignRecurringStoryTests` resumes such a snapshot as
version 3 and 4), each recurring story's next occurrence is a queued
`StoryOccurrence` event, and the occurrences themselves are not stored: they follow
from the design, whose key includes `recur`. Resuming from a snapshot taken at any instant gives exactly the changes,
segments, failures, warnings, occurrences, buffer segments, operation records, lots,
orders, demand records, totals, rule writes, quality results, story moments and tag
values of a straight run after it (tested at random instants, including mid-outage,
for all three proving designs). A snapshot of another engine version or another design
(different seed, start, assets, failure modes, people, plans, buffers, operations,
demand, rules, checks, tags, stories or their recurrence) is refused with `DesignSnapshotException`; the
caller replays from the start. A 30-day steel snapshot is about 3.2 MB of JSON (most of
it buffer segments, recent lots and genealogy, and every key of the rule-written tables;
see "Snapshot size" below); data center about 0.15 MB, biologics 0.06 MB.

### For the runtime (engine view; see 3.0 runtime below)

- Tables: `DesignCoreTables.All` plus `design.Tables.Domain` with column types; the
  change log uses the plain table names.
- Tags: `run.Signals.Tags` (`DesignTag`: name, value type, unit, sample, range);
  `ValueAt(tag, t)` is null off the tag's grid, so a host loops each tag on its own
  grid. Values are pure: slices, retries and resumed runs publish the same samples.
- A resumed run (`DesignEngine.Run(design, end, snapshot)`) answers tags from the
  snapshot instant on; it needs no earlier rows.
- Look-ahead: tags need none. Warning ramps come from each failure mode's clock, drawn
  when it starts, and story ramps from the design, so a run only has to end after the
  last instant sampled. Story events may be planted up to +72 h after the anchor.

A 30-day steel run takes about 3 s on the Mac (about 0.5 s without its rules; the
rules' `integral()` and `mean()` over heats and coils read about 600,000 tag samples),
the data hall about 1.5 s and the biologics suite 0.1 s. `DesignEngineCoreTests`,
`DesignProcessTests`, `DesignRecordsSignalsTests`, `DesignStoryTests` and
`DesignFixtureTests` cover the behavior above.

## 3.0 runtime (Phase 6)

A 3.0 design runs in the same runtime as a 2.0 plant, side by side in one
`flow_data_sim` database, each touching only tables with its own prefix.

**Registry.** `flowsim_simulations` has two more columns: `engine text NOT NULL
DEFAULT 'plant'` (`plant` = 2.0 engine, `design` = 3.0 design engine) and
`tables_json text` (the physical tables created at admission, a JSON array).
`flowsim_snapshots` has `engine text NOT NULL DEFAULT 'plant'`, so a snapshot is
used only by the engine that wrote it (the two engines number their versions
independently: 2.0 is at 4, 3.0 at 3). New databases get the columns from
`01_bootstrap.sql`. An existing database gets them on first use: `PlantStore` adds
them (`ALTER TABLE … ADD COLUMN IF NOT EXISTS`, only when one is missing, under the
admission lock; a catalog-only change, so running hosts, also older versions, are
not disturbed). Only the table owner may do that; `01_bootstrap.sql` makes
`flowsim_writer` the owner. When the role is not the owner, 2.0 plants keep working
exactly as before and admitting a design fails with `plant.registry_upgrade_needed`,
whose message carries the SQL for the database owner to run
(`PlantStore.RegistryUpgradeSql`).

**One runtime interface.** `IPlantRuntimeModel` (`src/IndustrialDataSim.Runtime/IPlantRuntimeModel.cs`)
gives the store and the host a plant's tables, tags with their sample grids,
look-ahead, live interval, snapshot version and `Run(end, fromSnapshot, snapshotAt)`.
`LegacyPlantModel` wraps the 2.0 engine with no behavior change (same tables, one tag
grid from the plant start, look-ahead = longest warning + 1 h). `DesignRuntimeModel`
runs a design: core tables then domain tables (key column first, Postgres types
`text`, `numeric`, `bigint`, `boolean`, `timestamptz`), each tag on its own grid
(multiples of its `sample` since 0001-01-01 UTC), a look-ahead of 1 h (none is needed
for correctness: warning and story ramps are known when they start; the hour keeps
the run's end past the delivery point), and a live interval of its shortest tag
period kept between 5 and 30 s (a cycle restores the engine from its snapshot, about
0.25 s for steel). `PlantRuntimeModels.Load` picks the model from the registry's
`engine`; the stored JSON's `kind` must agree (`plant` or `plant-design`), otherwise
`plant.engine_mismatch`.

**Store.** `Admit`, `ApplyChanges` and `Remove` use the model's own table list:
column types come from it, every table and column name is checked to be a plain
lower-case Postgres name of at most 63 characters (`plant.invalid_identifier`) and
quoted, and the ownership rules of 2.0 apply unchanged (`plant.prefix_owned`,
`plant.prefix_in_use`, `plant.already_admitted`, also when the same name comes with
the other engine). A change naming a table or column the plant did not create stops
with `plant.change_outside_schema`. Removal checks that every recorded table carries
the plant's prefix before dropping anything (`plant.registry_damaged`).

**Host.** `PlantHost` drives either model: backfill in 6 h slices, snapshots at the
last whole hour delivered to both stores, resume after a stop or crash, resend of an
interrupted batch. A 3.0 batch covers whole sample instants of the union of the tags'
grids; a 2.0 plant has one grid, so its batches are what they always were. The web
container's hosting service and `plant run` load plants through
`PlantRuntimeModels.Load`, so a design registered in `flowsim_web_plants` is hosted
like any plant. The page itself lists only plants approved from its interviews, so a
design built with the CLI is hosted but not listed until Phase 9.

**CLI.**

```
plant design validate <design> [anchorUtc]
plant design preview <design> <output.json> [hoursAfterAnchor 0-720, default 24] [anchorUtc]
plant design build <design> [anchorUtc]       admit the design and create its tables
plant sync|status|run|remove …                 as for 2.0 plants; work for either engine
```

`validate` and `preview` are offline; `preview` writes the `DesignPreview` report
(tables, tags with range checks, areas, buffers, KPIs, story moments, issues) and
prints row counts. `build` follows the same admission rules as `plant build` and
prints the tables it created.

**Snapshot size (measured, steel).** Snapshot version 3 kept the last 74 hours of the
timeline plus every row's values of the tables rules update or `lookup()` reads, and grew
by about 44 KB a day (3.97 MB at 30 days, 5.28 MB at 60, 6.55 MB at 89; roughly 16 MB a
year), mostly the slab rows a rule updates. **Version 4 (3.0.0-rc.1)** keeps every key of
those tables (in first-write order) but, for rows not changed in the window, only the
columns a formula can still read: the update rules' `row.*` columns of that table and
every `lookup()`/`latest()` column; a row no formula reads is kept by key alone. Steel:
3.16 MB at 30 days, 3.48 MB at 60, 3.69 MB at 89, so about 9 KB a day (keys), roughly
6 MB after a year; data center and biologics are unchanged (under 0.2 MB). Resuming is
still exact (tested from 12- and 45-day snapshots of steel, besides the fixture
theories). A version 3 snapshot holds a superset of what version 4 keeps, so the engine
still resumes from it exactly (`DesignEngine.CanResumeFrom`; the store accepts 3 and 4
for engine `design`); any other version is refused and the plant replays from its start.
The limit the release states: a 90-day steel snapshot is 3.7 MB, well under the 8 MB
bound; a design whose rules insert many rows per hour grows by one key per row.

