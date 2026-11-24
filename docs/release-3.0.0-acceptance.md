# Version 3.0.0 acceptance matrix

Read with the [release specification](release-3.0.0-specification.md). State as of
November 23, 2026, with 3.0.0-rc.1 prepared on `feature/v3-any-plant` (version commit
below; not pushed, not tagged).

States: **Passed** means the evidence below was recorded on the 3.0 code (the rc.1
version commit, or the phase commits it was cut from, where noted). **Partial** means part
of the gate is evidenced and the rest is named. **Open** means no evidence yet. Unit tests
alone never make a live gate Passed. The 2.0 gates in
[release-2.0.0-acceptance.md](release-2.0.0-acceptance.md) still apply to 2.0 plants; A6
and A7 show they are unaffected.

| ID | Gate / pass condition | Evidence | State |
| --- | --- | --- | --- |
| A1 | Design format and loader: every rule of [plant-design-format.md](plant-design-format.md) enforced, every error with a `design.*` code, JSON path and a fix | `DesignLoaderTests` (15, including the 40+ negative cases), `DesignPartialLoadTests` (7), `ActionableErrorTests`; Phase 1 check: the steel fixture corrupted five ways reports each code and path in one run; the format reference read against the loader | Passed |
| A2 | Formulas are safe and deterministic: typed, unit-checked, budgeted (4096 nodes, depth 16), no I/O; same inputs give the same values | `FormulaTests` (39), `FormulaFuzzTests` (fuzzed input never throws or hangs); Phase 2 check: five broken fixture formulas each report code, path and column; documentation examples compile in a test | Passed |
| A3 | Engine determinism and snapshot equality: same design, seed and anchor give byte-identical changes and tags; a resume from any snapshot equals a straight run; the snapshot stays bounded | `DesignEngineCoreTests`, `DesignRecordsSignalsTests` (fingerprint of two runs; resume at three instants per fixture: rows, rule writes, quality, story moments, every tag), `DesignRuntimeTests` (host backfill in 6-hour slices equals one run; Postgres resume test of ~180k points); Phase 11: snapshot version 4 (`DesignSnapshotBoundTests`): 90-day steel snapshot 3.69 MB (was 6.55 MB at version 3), exact resume from 12- and 45-day snapshots, a version 3 snapshot still resumes exactly, other versions refused | Passed |
| A4 | Cascade: upstream downtime starves downstream in order and recovers in order; mass balance holds; buffers stay within capacity | `DesignProcessTests.PlantedEafOutageCascadesDownstreamInOrderAndRecoversInOrder` (EAF outage → ladle queue drains → caster starves → slab yard drains → hot mill starves); Phase 4 CSV check by eye; 22-26 heats a day | Passed |
| A5 | Records and signals agree: every row and tag of the three proving designs in range and consistent with the event log over 30 days | `DesignFixtureTests`, `DesignRecordsSignalsTests`, `DesignStoryTests` (moments at their planted times; red herring and hidden cause visible); Phase 5 spot checks (20 rows per domain table per fixture), no beverage words in the three previews | Passed |
| A6 | 2.0 golden outputs identical | `PlantGoldenOutputTests` and the `PlantSnapshotTests` golden hashes pass unchanged in every phase's full suite and on the rc.1 version commit (see the run below); Gallo's Summary, guide and briefs byte-identical apart from time lines (Phase 10, live) | Passed |
| A7 | Runtime: a 3.0 design admits, applies exactly once, resumes and is removed (its recorded tables only) beside 2.0 plants on one database | `DesignRuntimeTests` (Postgres-gated: admit, apply with gap checks, resume, remove only recorded tables, a 2.0 plant untouched, registry upgrade on an old schema); live Phase 9: PlanTestDC resumed after a SIGINT stop and 3 minutes down with no gap or duplicate (Historian), removal dropped exactly its 21 tables and its Dataset; live Phase 10: three fixture plants survived two SIGINT restarts (`plant.snapshot_resumed` x3 each), removal dropped 18 + 15 + 17 tables; Gallo and BluebirdBev unchanged throughout | Passed |
| A8 | Design storage and reuse: every stage, repair, amendment and review stored; designs listed and viewable; a new plant can start from a saved one | `DesignStoreTests` (in memory and Postgres), `DesignPipelineTests` (stored rows on every path), `DesignWebTests` (start from a saved design); live Phase 9: Designs view listed v1-v3, View and Start from this opened an interview with v3 as base; live Phase 10: three saved designs started from and approved | Passed |
| A9 | Staged design and realism review on three live briefs (steel, data center, biologics) from + New plant, each with an uploaded document: designs load, preview, get reviewed; time and tokens recorded | See "Live run, 3.0.0-rc.1 dev image" below | Open |
| A10 | Page flow end to end for each: interview → design progress → review findings → Review plan → Approve → Backfilling → Live; a failed design is resumed only after the user agrees | See below | Open |
| A11 | Views, guide and briefs per industry: Summary, Tables, Time series, demo guide and Gage briefs of each live plant are in its industry's words, with no words from other industries | Phase 10 (fixtures, live); see below for the three AI designs | Open |
| A12 | Realism rubric score of at least 4 of 5 on each of the three live designs, scored by the owner with the review's findings beside it. Rubric: (1) equipment and process sequence, (2) magnitudes and units, (3) rhythms and correlations, (4) table and column vocabulary, (5) stories discoverable in the data | Reviewer findings per plant below; owner scores pending | Open (owner) |
| A13 | CI passes every job on the exact candidate commit (offline x3 OS, packages x4 RIDs with audits, web image x2 architectures) | — (needs the owner's approval to push) | Open |
| A14 | Full .NET suite and the 2.0 golden guard pass on the version commit | See below | Open |

## Live run, 3.0.0-rc.1 dev image

To be filled from the live run.

## Evidence records

Phase evidence is recorded in each phase plan's implementation note under
[11232026_any-plant-design-engine/](11232026_any-plant-design-engine/) and in
[plant-simulation.md](plant-simulation.md) ("Measured cost and time", "Snapshot size",
"The insight"). A live check records the image, the Dataset, the simulation name
(`PlanTest…`), what was compared and the result.

## Completion rule

3.0.0-rc.1 is tagged when the owner has scored A12 and approved the push, and A13 passes
on the version commit. 3.0.0 is released when every row is Passed, or Partial or Open
with the owner's recorded acceptance in the release notes. A behavior-changing fix after a
row passed invalidates that row's evidence; repeat it on the new candidate.
