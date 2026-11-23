<plan title="Phase 6: Runtime integration">

<overview>
Phase 6 of "PlantSim 3.0" (`plan.md`). Runs 3.0 plants in the real runtime beside 2.0 plants:
an engine discriminator on every registered plant, one runtime interface with a 2.0 adapter and
a 3.0 implementation, per-plant table lists for create, apply and remove, hosting, Historian
publishing and snapshots, and `plant design validate|preview|build` in the CLI.
</overview>

<context>
Assumes Phase 5: the 3.0 engine runs the three fixtures with exact snapshots.
Integration points found in research:
- Registry `flowsim_simulations` has no engine column (`deployment/postgres/01_bootstrap.sql:29-47`); `PlantRegistration` (`Runtime/PlantStore.cs:9`).
- `PlantStore.Admit` creates tables from `PlantSchema.TablesFor` (`:51-97`); `Apply` takes column types from static `PlantSchema.Table` (`:150-179`); `Remove` iterates `PlantSchema.AllTables` (`:381-405`).
- `PlantHost` calls `PlantEngine.Run` and `PlantSignals` directly (`Runtime/PlantHost.cs:100,115`) and computes look-ahead from `model.Maintenance.FailureModes` (`:59`).
- `PlantHostingService.LoadRegistered` always loads a 2.0 model (`Web/PlantHostingService.cs:278-286`); CLI `LoadRegistered`, `sync`, `build` (`Cli/PlantCommands.cs:182-290`).
- Snapshots keyed by `engine_version` (`PlantStore.cs:226-289`).
- Web registry migrates by ALTER (`Web/WebPlantRegistry.cs:59-81`).
Live checks need the owner's confirmation of the run first (CLAUDE.md).
</context>

<changes-required>

<change component="Registry">
**File**: `deployment/postgres/01_bootstrap.sql`, `src/IndustrialDataSim.Runtime/PlantStore.cs`
**Changes**: Add `engine text NOT NULL DEFAULT 'plant'` and `tables_json text` to
`flowsim_simulations` (bootstrap for new databases; `ALTER TABLE ... ADD COLUMN IF NOT EXISTS`
on start for existing ones, run by the writer role only if it owns the table, otherwise a clear
`plant.registry_upgrade_needed` error naming the SQL to run). Existing rows read as `plant`.
`tables_json` records the physical tables created, so `Remove` drops exactly those.
</change>

<change component="Runtime interface">
**File**: `src/IndustrialDataSim.Runtime/IPlantRuntimeModel.cs` (new), `PlantRuntimeModels.cs` (new)
**Changes**:
```csharp
public interface IPlantRuntimeModel {
    string Engine { get; }                       // "plant" | "design"
    string Simulation { get; } string TablePrefix { get; } string ModelJson { get; } string ModelSha256 { get; }
    IReadOnlyList<PlantTable> Tables { get; }
    TimeSpan LookAhead { get; }
    int SnapshotVersion { get; }
    RuntimeRun Run(DateTimeOffset end, RuntimeSnapshot? from, DateTimeOffset? snapshotAt);
}
public sealed record RuntimeRun(IReadOnlyList<PlantRecordChange> Changes, ISignalSource Signals, RuntimeSnapshot? Snapshot, RuntimeTotals Totals);
```
`LegacyPlantModel` wraps `PlantModel` + `PlantEngine` + `PlantSignals` with no behavior change.
`DesignRuntimeModel` wraps `PlantDesign` + `DesignEngine`. `PlantRuntimeModels.Load(engine, json, anchor)`
chooses by the registry's `engine` (and the JSON `kind` must agree).
</change>

<change component="Store, host, hosting, CLI">
**File**: `PlantStore.cs`, `PlantHost.cs`, `Web/PlantHostingService.cs`, `Cli/PlantCommands.cs`
**Changes**: `Admit/Apply/Remove` take the model's table list (types from it, not from
`PlantSchema`); `PlantHost` uses `IPlantRuntimeModel`; hosting and the CLI load through
`PlantRuntimeModels.Load`. CLI adds `plant design validate <file>`, `plant design preview <file> --hours N`,
`plant design build <file>` (same admission rules as `plant build`). `plant remove` drops the
recorded tables.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignRuntimeTests.cs` (new; Postgres part gated by `FLOWSIM_TEST_PG`)
**Changes**: Admit steel design → tables created with prefix and standard columns; apply exactly
once with gap checks; host backfill in 6 h slices equals one straight run; resume from snapshot;
remove drops every recorded table and nothing else; a 2.0 plant on the same database is
untouched; existing 2.0 store and web tests pass unchanged; registry upgrade on an old schema.
</change>

<change component="Docs">
**File**: `deployment/web/README.md`, `docs/plant-simulation.md`, `docs/compatibility.md` (registry columns, engine choice, CLI)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; full suite; `FLOWSIM_TEST_PG=...` Postgres tests pass (writer role, test database)
</automated-verification>
<end-to-end-verification>
Ask the owner to confirm the live run before starting.
- [ ] Build a dev web image; run it as a test container on 127.0.0.1:8481 against `flow-data-sim-pg`
- [ ] `plant design build examples/designs/steel-melt-cast-roll.json` with simulation renamed `PlanTestSteel`, its own Dataset; backfill completes; tags appear in Historian; rows in `plantteststeel_*` tables
- [ ] Stop with SIGINT and restart: resumes from snapshot without gaps or duplicates
- [ ] Remove `PlanTestSteel` (tables and its Dataset); confirm only its tables are gone
- [ ] Gallo on 8480 stays Live with no failures throughout; BluebirdBev untouched

**Verification Agent Team** runs the items above and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 6: runtime integration"), then Phase 8 (Phase 7 may already be done).
</post-verification>

</plan>

<implementation-note date="2026-11-23">
Code and automated tests done in 82ac442 (full suite 1615 with `FLOWSIM_TEST_PG`, including the
Postgres host resume test of ~180k points against the real database with PlanTest names). The
registry columns `engine` and `tables_json` now exist on the real `flowsim_simulations` (writer
owns it; additive); Gallo on 8480 stayed Live with no failures afterwards. **The live container
items above move to Phase 9**, where approving a PlanTest design on a test container creates its
Dataset and hosts it through `PlantHostingService` — the same runtime path, without hand-inserting
web-registry rows. Known risk: the steel snapshot grows ~44 KB/day (3.97 MB at 30 d, 5.28 MB at
60 d) from rule-updated rows kept for `row.*`/`lookup()`; documented in `docs/plant-simulation.md`,
to be bounded before 3.0 release (Phase 11 check).
</implementation-note>
