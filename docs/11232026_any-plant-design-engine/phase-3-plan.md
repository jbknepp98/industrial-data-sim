<plan title="Phase 3: Engine core — assets, failures, maintenance, core tables, snapshots">

<overview>
Phase 3 of "PlantSim 3.0" (`plan.md`). The 3.0 engine's skeleton: clock and event loop, asset
state machines, failure modes (each with its own random stream), detection, work orders and
technician assignment, people and skills, the shared core tables, the change log and
snapshots. No materials or domain tables yet.
</overview>

<context>
Assumes Phases 1-2: designs load and formulas compile. 2.0 engine reference:
`src/IndustrialDataSim.Core/Plant/PlantEngine.cs` — event queue `:259`, priorities `:65-67`,
calendar ordering `:74-77`, rounding `:583-589`, `Record`/`NextId` `:591-601`, ticket flow
`:1542-1672` (mostly domain-free), snapshot `Capture/Restore/Load` `:342-456` with `StateDto`
`:219-246`. Hard rule: 2.0 output stays byte-identical. Extract shared code only where the
extraction is a pure move proven by 2.0 golden tests.
</context>

<changes-required>

<change component="Golden guard for 2.0">
**File**: `tests/IndustrialDataSim.Tests/PlantGoldenOutputTests.cs` (new, first commit of the phase)
**Changes**: Hash the full change log and a tag sample grid of `examples/plants/bluebird-bev.json`
and each storyline-composed base over 7 days; store the hashes in the test. Every later commit in
3.0 must keep them.
</change>

<change component="Shared plumbing">
**File**: `src/IndustrialDataSim.Core/Plant/Shared/EventKey.cs`, `ChangeLog.cs`, `IdAllocator.cs` (new, moved)
**Changes**: Extract the (ticks, priority, order) key, whole-second rounding, `PlantRecordChange`
accumulation and prefixed id allocation. 2.0 calls them; golden tests unchanged.
</change>

<change component="Engine skeleton">
**File**: `src/IndustrialDataSim.Core/Design/DesignEngine.cs`, `DesignEvents.cs`, `DesignState.cs` (new)
**Changes**: `DesignEngine.Run(design, endUtc, from?: DesignSnapshot, snapshotAt?) -> DesignRun`
(changes, state segments per asset, failure records, snapshot). Event kinds (data-only records):
`Transition`, `FailureDue`, `FailureDetected`, `WorkOrderAssign`, `WorkOrderStart`,
`WorkOrderComplete`, `ShiftStart`, `PreventiveDue`, `Timer`. Same-time order: completion <
failure < transition < plan < assignment, then insertion order. Calendar days queued lazily.
</change>

<change component="Assets and transitions">
**File**: `src/IndustrialDataSim.Core/Design/DesignAssets.cs` (new)
**Changes**: Each asset runs its state machine. `after` transitions schedule a timer when the
state is entered; `when` transitions are evaluated at a fixed check interval per asset (default
1 min, set by the design within 10 s-15 min) and on any event touching the asset. Writes
`asset_states` rows and keeps segments (start, end, state, category) for signals.
</change>

<change component="Failures and maintenance">
**File**: `src/IndustrialDataSim.Core/Design/DesignMaintenance.cs` (new)
**Changes**: Per failure mode a stream `failure:<id>`; time to failure drawn in running hours,
consumed only while the asset's category is `running`. On failure: asset to its `down` state,
`downtime_events` insert, after `detection` minutes a `work_orders` insert and status rows;
assignment by skill and shift (port of 2.0 `TryAssign` logic); repair time from the `mttr`
formula; completion returns the asset to its prior non-down state. Preventive work from
`people`/`maintenance` calendars. Warning ramps (`failure.warning`) recorded for signals.
</change>

<change component="Core tables and reference rows">
**File**: `src/IndustrialDataSim.Core/Design/DesignCoreRows.cs` (new)
**Changes**: At start, insert `assets`, `materials`, `people`, `skills`, `person_skills`
reference rows. Ids readable (`DT-000001`, `WO-000001`).
</change>

<change component="Snapshots">
**File**: `src/IndustrialDataSim.Core/Design/DesignSnapshot.cs` (new)
**Changes**: Versioned DTO (`DesignEngine.EngineVersion = 1`, separate from 2.0's) with pending
events, every random stream position, counters, formula state and open segments.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignEngineCoreTests.cs` (new)
**Changes**: Steel run for 30 days: failures occur near their MTBF, every downtime has a work
order, every work order completes, no asset is in two states, technicians are never double
booked; adding a failure mode does not move another mode's failure times; same seed gives
byte-identical changes; snapshot at 10 random instants and resume equals the straight run;
2.0 golden tests pass.
</change>

<change component="Docs">
**File**: `docs/plant-simulation.md` ("3.0 engine" part: event order, state machines, failures, maintenance, snapshots)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; `--filter "FullyQualifiedName~DesignEngineCore|PlantGoldenOutput"`; full suite
</automated-verification>
<end-to-end-verification>
- [x] Dump the steel run's downtime and work orders for one week to CSV and check by eye: plausible counts, repair times and technicians by shift
- [x] Time a 30-day steel run: under 10 s on the Mac
- [x] Regression: 2.0 golden hashes unchanged

**Verification Agent Team** runs the items above and reports per item.

Done (November 23, 2026): golden guard first (13 cases, its own commit), then the
pure-move extraction (`Core/Plant/Shared`: `EventKey`, `ChangeLog`, `IdAllocator`) with
the hashes unchanged. `DesignEngineCoreTests` (18) and the full suite (1552) pass. One
week of downtime and work orders dumped with `FLOWSIM_DESIGN_DUMP=<dir>` (test
`DumpSteelWeekToCsvWhenAsked`): 10 downtimes in the first week (3 unplanned), repairs
38-241 minutes, night instrumentation trips waiting for the day crew, preventive work
queuing behind one busy mechanic. A 30-day steel run takes about 0.4 s.
Deviations, with reasons: the format gains an optional asset `checkEvery` (the plan's
"set by the design" interval had no field) and an optional `maintenance.preventive`
section (the plan's preventive work had no source in the format); runtime classes live
in `DesignEngineState.cs` (`DesignState` is already the model's state record); the
`Timer` event kind is the periodic condition check; formula identities of transitions,
mttr, symptoms and preventive durations are built from ids instead of JSON paths so
adding a failure mode cannot move another's draws; `FormulaFuzzTests` runs in a
non-parallel collection (its 50 ms limit tripped under the extra CPU load).
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 3: engine core"), then Phase 4.
</post-verification>

</plan>
