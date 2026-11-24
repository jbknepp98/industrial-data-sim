# Version 3.0.0 acceptance matrix

Read with the [release specification](release-3.0.0-specification.md). State as of
November 24, 2026 (UTC), with 3.0.0-rc.1 prepared on `feature/v3-any-plant` (version-only
commit `2d9f646`; not pushed, not tagged).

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
| A9 | Staged design and realism review on three live briefs (steel, data center, biologics) from + New plant, each with an uploaded document: designs load, preview, get reviewed; time and tokens recorded | Live run below: data center and biologics designed, previewed and reviewed (final verdict `revise` for both, with findings shown); steel failed twice in the assets stage (unit and operation errors the repairs did not fix) and was stopped at the 2-attempt cap | Partial: steel not designed |
| A10 | Page flow end to end for each: interview → design progress → review findings → Review plan → Approve → Backfilling → Live; a failed design is resumed only after the user agrees | Live run below: PlanTestDC and PlanTestBio through the whole flow in Chrome (approved 05:43 and 05:30, Live about 3 and 2 minutes later); all three first designs failed and **each time the interviewer stopped and asked before resuming** (the guard), answered yes once per plant; a SIGINT swap of the test container resumed both plants from their version 4 snapshots | Partial: steel not approved |
| A11 | Views, guide and briefs per industry: Summary, Tables, Time series, demo guide and Gage briefs of each live plant are in its industry's words, with no words from other industries | Live run below: DC and Bio Summary (paragraph, KPIs with bands, flow per area, timeline, stories), demo guides and both Gage briefs downloaded; no beverage or steel words (the only hit, "filler", is the bio fill station's asset type); every table in each Connect brief exists in Postgres (19 of 19 each); the briefs only tell the user to type the password themselves. Found and fixed: an insight computed early in a backfill was reused for up to 5 minutes after Live (`0968c28`) | Partial: steel not built (Phase 10 covered the steel fixture) |
| A12 | Realism rubric score of at least 4 of 5 on each of the three live designs, scored by the owner with the review's findings beside it. Rubric: (1) equipment and process sequence, (2) magnitudes and units, (3) rhythms and correlations, (4) table and column vocabulary, (5) stories discoverable in the data | Reviewer findings and observations per plant below; PlanTestDC and PlanTestBio running on 127.0.0.1:8481 for scoring | Open (owner); steel has no live design to score |
| A13 | CI passes every job on the exact candidate commit (offline x3 OS, packages x4 RIDs with audits, web image x2 architectures) | — (needs the owner's approval to push) | Open |
| A14 | Full .NET suite and the 2.0 golden guard pass on the version commit | `2d9f646` (version commit after the insight fix `0968c28`): 1,700 passed, 0 failed (Release, without `FLOWSIM_TEST_PG`; the Postgres-gated tests skip their database part); `PlantGoldenOutputTests` included. Python script tests: the package version tests pass; `test_rc_acceptance` errors on the Mac's Python (`fromisoformat` with 7 fraction digits), unrelated to this change | Passed |

## Live run, 3.0.0-rc.1 dev image

November 24, 2026, 04:39-05:55 UTC. Test container `flow-data-simulator-web-test` on
127.0.0.1:8481 (`docker run` with the 8480 env file, certs and network, against
`flow-data-sim-pg`), first on `flow-data-simulator-web:3.0.0-rc.1-dev-c295e46`, then after
the insight fix on `flow-data-simulator-web:3.0.0-rc.1-dev-2d9f646` (label 3.0.0-rc.1;
local builds, not the CI image). Gage through the owner's Pulse (`anthropic/claude`). The
three interviews ran in parallel, one Chrome tab each, briefs written as a demo presenter
would, each with one uploaded document (steel: an equipment list CSV; data center: an
as-built electrical and mechanical summary; biologics: an equipment list and process
description). Cap: two design attempts per plant.

| Plant | Design attempts | Final verdict | Findings (final review) | Range fixes / KPI drops | Design time | Calls (stage / review) | Tokens: uncached + cache read + cache write = input-equivalent; output | Approved → Live |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| PlanTestSteel | v1 failed at assets (TCM-1 transition reads `op` with no operation, after two repairs); v2 failed at assets (`operations[10].rate` unit `mm^2*t*min/m3/h` for t/h after two repairs). Stopped at the cap | — | — | — | 20.0 min | 8 / 0 | 174 + 150,543 + 101,624 = 0.14 M; 92 k out | not built |
| PlanTestDC | v1 failed at tables (Gage HTTP 502 on the third tables call); v2 (resume) ready | `revise` after 2 reviews (the second revision failed at assets, so the design as last reviewed was kept) | 10 blocking: PUE 1.16 below its declared [1.2, 2]; UPS-A/B aggregate kW tags (3.1 MW) checked against a 750 kW module nameplate (4 tags); CRAH-07 fan power 153 % of 15 kW; two rule `when` formulas reading an empty `failure_id` (each by engine and reviewer). 3 minor: CRAH-07 vibration high from day 1, GEN-A1 run_state never 1, the three change-window events at one instant | 20 tags repaired by range repair (7 + 13: UPS module kW clamped, CRAH-07 vibration widened); no KPI drop | 57.3 min (incl. the 502) | 24 / 2 | 129,418 + 816,626 + 701,130 = 1.09 M; 324 k out | 05:43 → Live 05:46 (30 days, 156 tags) |
| PlanTestBio | v1 failed at tables (`culture_duration_days`, `days_open`: dimensionless for a `d` column, after two repairs); v2 (resume) ready | `revise` after 3 reviews (blocking 14 → 10 → 2) | 2 blocking, both the same: SUB-2000 utilization KPI 20 % below its declared [30, 95]. 7 minor: open-deviation tag hard-coded 0; story begin 7 days before the seeded VI step; a CHR-1 cycle ending before it starts; VI hold KPI reads 0 (mean over idle time); VI IPC rows all 0; pH red herring offset not visible; FILL-1 density 1.05 kg/L | none; no KPI drop | 43.8 min | 27 / 3 | 120,408 + 568,477 + 560,479 = 0.88 M; 198 k out | 05:30 → Live 05:32 (30 days, 44 tags) |

Input-equivalent = uncached + 0.1 x cache reads + 1.25 x cache writes. Times are from the
first stage call to the last review, including failed attempts.

**Guard (A10).** Every first design failed, and each time the interviewer explained the
failing stage in plain words and asked before resuming; it resumed only after "yes". When
told to stop (steel, at the cap), it stopped and named the saved design.

**What the owner will see when scoring (observations beside the review):**

- **PlanTestDC** (Building B Data Hall 2): 59 assets (UTIL-A/B, GEN-A1..B3, ATS-A/B, UPS-A/B
  modules M1-M4, PDU-A1..B4, CH-1..3, CHWP-1..3, CT-1..3, CRAH-01..12, ROW-01..12), 156 tags
  named from the as-built document (`Mech.CRAH-07.vibration_mms`, `ElecB.PDU-B2.breaker_state`,
  `IT.ROW-07.inlet_temp_degC`); tables incidents, change_requests, alarms, cmms_work_orders,
  daily_capacity, ups_battery_tests, generator_test_log, chiller_rotation_log. Stories: CRAH-07
  bearing degradation and trip with CRAH-06/08 compensating; change CHG000001 (UPS-B bypass) with
  the P1 PDU-B2 trip INC000003 pointing at it; a generator load-test red herring. Watch-outs: the
  UPS aggregate tags read about 3.06 MW against a 750 kW module rating; CRAH-07 failed four times
  (random failures besides the story), and its vibration read 11 mm/s after the last repair; the
  P1 incident and the change window open and close at the same instant; `daily_capacity`
  dates are "Day 30" text and its PUE (1.42) differs from the PUE KPI (1.16); IT load KPI 95 %.
- **PlanTestBio** (Building 3 mAb DS suite): MP-1, SB-50, SUB-500, SUB-2000, HC-1, CHR-1, VI-1,
  CHR-2, VF-1, UFDF-1, FILL-1 and the EBR system; 44 tags (`Upstream.SUB2000.pH`,
  `Downstream.VI1.HoldTimer`); tables batch, ebr_step, ipc_sample, raw_material_lot, deviation,
  equipment_log, batch_disposition, chr_cycle. Stories: titer drift traced to media lot MP-LOT-004
  with a pH-probe recalibration red herring; a 54-minute VI hold giving major deviation DEV-001
  and BDS-002 on hold. Watch-outs: the story batches BDS-001/002 and most EBR, IPC and cycle rows
  are written by story rules at fixed times (BDS-001 started before the history), while the
  engine's own batch BDS000001 uses another id format and lists a feed lot as its media lot; the
  downstream skids never run (0 % utilization, empty downstream buffers); one engine batch in 30
  days; `asset_states` has about 19,000 rows (states flapping); lot genealogy (core) is empty.
- **PlanTestSteel:** not built. The two failures were modelling errors in the assets stage that
  two repairs each did not fix (an unhelpful unit hint for a derived rate; a state transition
  reading an operation the asset does not have). The outline stage of all three designs also
  redeclared built-in units (`design.unit.builtin_redeclared`) and needed a repair each time.

**Gallo and BluebirdBev.** Baseline before (04:39) and after (05:55): Gallo Live on 8480 with 0
failures, tables gallo 23, bluebirdbev 23, flowsim 9; the run added only plantestdc (19) and
plantestbio (19) tables and the Datasets PlanTestDC and PlanTestBio (365-day purge age); every
other Dataset unchanged. **The local Historian container restarted once at 05:45:48** (during
PlanTestDC's backfill, about 2.6 M points in 3 minutes; not OOM-killed; cause not confirmed).
Gallo logged three `hosting.unexpected` retries at 05:45-05:46 and recovered on its own; the
`bluebirdbev-plant` process exited on the connection reset (unhandled exception) and Docker's
`unless-stopped` policy restarted it at 05:46:17; it resent its in-flight batch and resumed from
its 05:00 snapshot (its 8th such restart in its history; not touched by this run). Gallo also
logged one `plant.database_unavailable` at 04:57:39, recovered. Atlas restarts on its own
throughout (68 restarts), unrelated.

**Bounds seen live.** Snapshots written by the hosted plants: version 4, PlanTestBio 1.15 MB,
PlanTestDC 0.10 MB at 30 days.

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
