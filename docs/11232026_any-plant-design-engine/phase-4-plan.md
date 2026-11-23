<plan title="Phase 4: Engine process — materials, operations, buffers, flows, demand">

<overview>
Phase 4 of "PlantSim 3.0" (`plan.md`). Gives the 3.0 engine material: batch, continuous and
discrete operations that consume and produce materials through buffers, so an upstream outage
starves the next area, which then starves the one after it (the cascade the steel audience asked
for). Adds demand generators (orders, dispatch, load profile, calendar), lots and genealogy.
</overview>

<context>
Assumes Phase 3: assets, failures, maintenance and core tables run deterministically, with
snapshots. 2.0 has batch feeds and genealogy (`PlantEngine.cs:799-863, 1042-1198`) as a reference
only; do not call it.
</context>

<changes-required>

<change component="Buffers">
**File**: `src/IndustrialDataSim.Core/Design/DesignBuffers.cs` (new)
**Changes**: Level per buffer (material quantity, plus discrete count where the material has
one), capacity, low and high marks. Producers block when full, consumers starve when empty:
the engine moves the asset to its `starved` or `blocked` category state (the design names
which state) and back when material returns. Level history kept as segments for signals
(`buffer("x").level`).
</change>

<change component="Operations">
**File**: `src/IndustrialDataSim.Core/Design/DesignOperations.cs` (new)
**Changes**:
- *Batch:* starts when the asset is in a `runsIn` state and inputs are available; reserves
  inputs, runs phases (durations by formula), produces outputs and a lot at the end.
- *Continuous:* moves material at `rate` per hour from input to output buffers while running;
  integrates exactly between events (no tick loop); slows or stops when starved or blocked.
- *Discrete:* produces one unit per `cycle`, counted in segments (prefix sums, as 2.0 counts).
- Emits `operation.started|finished`, `lot.created` events for rules (Phase 5).
</change>

<change component="Lots and genealogy">
**File**: `src/IndustrialDataSim.Core/Design/DesignLots.cs` (new)
**Changes**: Core `lots` rows (`lot_id, material_id, quantity, unit, produced_by_asset, operation_id, started_utc, finished_utc, status`)
and a core `lot_genealogy` table (`parent_lot_id, child_lot_id, quantity`) built from which lots
an operation consumed (FIFO per buffer). Add `lot_genealogy` to the core table list in Phase 1's
`DesignCoreTables` and the format doc.
</change>

<change component="Demand">
**File**: `src/IndustrialDataSim.Core/Design/DesignDemand.cs` (new)
**Changes**: Generators with their own stream `demand:<id>:<date>`: `orders` (arrivals, quantity
and due by formula, written to the named table), `dispatch` (a target rate over time for a
continuous area, e.g. MW for a generating unit), `profile` (a load curve signal, e.g. IT load for
a data center), `calendar` (fixed events). Orders feed operations through a simple dispatcher:
earliest due first per area, with the design's changeover (setup state + duration formula) when
the material or grade changes.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignProcessTests.cs` (new)
**Changes**: Steel: a forced EAF failure (test hook) drains `ladle_queue`, CC1 enters `starved`
within the expected time, the slab yard drains, then FM1 starves; recovery refills in order.
Mass balance per area within 0.5% (yield loss declared by formulas). Buffers never below 0 or
over capacity. Lots and genealogy link coils → slabs → heats. Determinism and snapshot-resume
still exact. 2.0 golden tests unchanged.
</change>

<change component="Docs">
**File**: `docs/plant-design-format.md`, `docs/plant-simulation.md` (process modes, buffers, starvation and blocking, demand, lots)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; `--filter "FullyQualifiedName~DesignProcess"`; full suite
</automated-verification>
<end-to-end-verification>
- [x] Plot (CSV) ladle_queue and slab_yard levels and the three areas' categories across a planted EAF outage: the cascade is visible in order with the right delays
- [x] Count heats per day (expect ~22-26 at ~55 min tap-to-tap) and coil tons per day consistent with heat tons and yield
- [x] 30-day steel run still under 15 s

**Verification Agent Team** runs the items above and reports per item.

Done (November 23, 2026): `DesignProcessTests` (16) and the full suite (1568) pass; 2.0
golden hashes unchanged. Cascade CSV (`FLOWSIM_DESIGN_DUMP=<dir>`, test
`PlantedEafOutageCascadesDownstreamInOrderAndRecoversInOrder`, file
`steel-cascade.csv`, one row a minute): with a planted 16-hour EAF hydraulics repair on
day 10, the ladle queue empties and CC1 starves at +2.5 h (turnaround at +2.8 h), the
slab yard runs dry and RHF1 starves at +12.1 h, RM1 at +12.3 h, FM1 at +12.8 h;
recovery: EAF back at +16.3 h, CC1 casting at +17.7 h, RHF1 at +19.9 h (slab yard back
at its 300 t low mark), FM1 at +20.1 h. Heats: 24.5 a day, clean tap-to-tap 55.1 min,
about 150 t each; coil 3,485 t a day from 3,680 t tapped (99.5% x 97.5% x 97.7%), 152
coils a day of 20-26 t. Mass balance: every buffer balances exactly; per-operation
yields exact; per area within 0.5%. A 30-day steel run takes about 0.4 s.
Deviations, with reasons: the format gains optional buffer `low`/`high` marks (the
plan's "low and high marks" had no fields), operation `lotSize` (continuous lots needed
a size) and `orders { demand, changeover { on?, state, duration } }` (the dispatcher's
changeover had no field), and `buffer("x").nextLot` (a ladle furnace must take one heat,
not a fixed tonnage); `dispatch` and `profile` generators write their target rows and
operations follow them through `latest()`, which now reads the rows the engine writes
(no engine special case); order arrivals are a Poisson process per UTC day from
`demand:<id>:<date>`, so no stream position is saved; lots are inserted when complete;
operations without a lot prefix pass their input lots through (genealogy coil -> slab
-> heat); the steel fixture was rebalanced (pacing rates read their input buffers,
scrap and coil are unlimited source and sink, caster yield 97.5%, smaller slab yard,
starved and blocked states added, buffer-level transitions removed because the engine
now starves and blocks exactly); `DesignRunOptions.PlantedFailures` is the test hook
and Phase 5's story mechanism; snapshot engine version 2.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 4: materials, operations, buffers, demand"), then Phase 5.
</post-verification>

</plan>
