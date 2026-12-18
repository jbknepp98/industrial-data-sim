# Version 3.0.0 acceptance matrix

Read with the [release specification](release-3.0.0-specification.md). State as of
December 18, 2026, with **3.0.0-rc.2** prepared on `feature/v3-design-files` in the Mini's
repository (not pushed, not tagged, not deployed). rc.1's state of November 24, 2026 is kept
below where it still applies.

States: **Passed** means the evidence below was recorded on the 3.0 code (the rc.2 version
commit, or the phase commits it was cut from, where noted). **Partial** means part of the gate
is evidenced and the rest is named. **Open** means no evidence yet. **Out of scope** means the
owner removed the gate from 3.0.0. Unit tests alone never make a live gate Passed. The 2.0 gates
in [release-2.0.0-acceptance.md](release-2.0.0-acceptance.md) still apply to 2.0 plants; A6
shows they are unaffected.

Phase evidence for rc.2 is in the implementation notes of
[12172026_design-files-mcp-evergreen-stories/](12172026_design-files-mcp-evergreen-stories/plan.md)
(phases 1-4, and the 2026-12-18 end-to-end note in phase 3).

## Engine and format (carried from rc.1, re-run on rc.2)

| ID | Gate / pass condition | Evidence | State |
| --- | --- | --- | --- |
| A1 | Design format and loader: every rule of [plant-design-format.md](plant-design-format.md) enforced, every error with a `design.*` code, JSON path and a fix | rc.1: `DesignLoaderTests`, `DesignPartialLoadTests`, `ActionableErrorTests`, the Phase 1 corruption check. rc.2: the five `recur` codes with path and fix in `DesignRecurringStoryTests`; all pass in the rc.2 suite (A14) | Passed |
| A2 | Formulas are safe and deterministic: typed, unit-checked, budgeted (4096 nodes, depth 16), no I/O; same inputs give the same values | rc.1: `FormulaTests`, `FormulaFuzzTests`. rc.2: `event.occurrence` binds in rules; `signal()` first-sample rule (`DesignAnchorTests`) | Passed |
| A3 | Engine determinism and snapshot equality: same design, seed and anchor give byte-identical changes and tags; a resume from any snapshot equals a straight run; the snapshot stays bounded | rc.1: `DesignEngineCoreTests`, `DesignRecordsSignalsTests`, `DesignRuntimeTests`, `DesignSnapshotBoundTests` (90-day steel 3.69 MB). rc.2: resume equality with recurring stories, and a data-hall snapshot with the new optional fields stripped resumes exactly as version 3 and 4 (`DesignRecurringStoryTests`, Phase 1 note) | Passed |
| A4 | Cascade: upstream downtime starves downstream in order and recovers in order; mass balance holds; buffers stay within capacity | rc.1: `DesignProcessTests.PlantedEafOutageCascadesDownstreamInOrderAndRecoversInOrder`; passes in the rc.2 suite | Passed |
| A5 | Records and signals agree for the proving designs | rc.1: `DesignFixtureTests`, `DesignRecordsSignalsTests`, `DesignStoryTests`; rc.2 adds the recurring fixture `recurring-stories-demo.json` (30-day preview: 8 occurrences, 28 moments, 0 of 62 tags out of range, no duplicates; Phase 1 note) | Passed |
| A6 | 2.0 golden outputs identical | `PlantGoldenOutputTests` and the `PlantSnapshotTests` golden hashes pass unchanged in every rc.2 phase's full suite and on the version commit (A14). rc.2 changed one 2.0 output on purpose and outside the engine: the Connect spec's password line and the demo guide template's password sentence (no deployment path), covered by `ReaderSecretHintTests` | Passed |
| A7 | Runtime: a 3.0 design admits, applies exactly once, resumes and is removed (its recorded tables only) beside 2.0 plants on one database | rc.1 evidence (Postgres-gated `DesignRuntimeTests`, live Phases 9-10). rc.2: `DesignRuntimeTests` and `DesignFileServiceTests.AFileIsBuiltHostedUpdatedInPlaceReportedAndRemoved` pass with `FLOWSIM_TEST_PG` against the Mini's `plant-simulator-pg` (A14) | Passed |
| A8 | Design storage: every design version stored; a file build is owned and listed like a page plant | rc.1: `DesignStoreTests`, `DesignPipelineTests`, `DesignWebTests`. rc.2: a file build stores a file interview and an approved design version; an update supersedes it (`DesignFileServiceTests`, Postgres-gated) | Passed |

## AI interview realism (rc.1): out of scope

Owner decision of December 17, 2026: the AI interview and design pipeline stay in the code,
dormant; their realism gates leave the 3.0.0 scope. rc.1's evidence is kept for the record in
the [rc.1 live run](#live-run-300-rc1-dev-image) below.

| ID | Gate | rc.1 state | State |
| --- | --- | --- | --- |
| A9 | Staged design and realism review on three live briefs | Partial: steel not designed | Out of scope (owner, 2026-12-17) |
| A10 | Page flow end to end for each AI-designed plant | Partial: steel not approved | Out of scope (owner, 2026-12-17) |
| A11 | Views, guide and briefs per industry for the live AI-designed plants | Partial: steel not built | Out of scope (owner, 2026-12-17) |
| A12 | Realism rubric score of at least 4 of 5 on each live AI design, scored by the owner | Open | Out of scope (owner, 2026-12-17) |

## Design files, MCP and evergreen stories (rc.2)

| ID | Gate / pass condition | Evidence | State |
| --- | --- | --- | --- |
| A15 | Recurring stories: occurrences deterministic, resume equals a straight run, every story stays fresh (no gap above its stale limit) for 180 days, one-time stories unchanged | `DesignRecurringStoryTests` (15; Phase 1): determinism, resume at several instants, 180-day freshness checked every hour against the stale limit (crah3_fan 13, row_c_warm 20, gen_start 12 occurrences, no `recur_stale`), windows, spacing, parameter ranges, `event.occurrence` keys (`CHG-PDU-<n>`); every existing story, snapshot and fixture test unchanged | Passed |
| A16 | A plant previews cleanly whatever time it is built at | `DesignAnchorTests` (10; Phase 3): all four example designs at odd anchors and midnight, no run-time issue, no blocking finding; the root cause (`signal()` before a slower tag's first sample) fixed in the engine | Passed |
| A17 | Design-file service: validate, preview, build, update in place, remove, start, stop, status, story moments and integration spec, through the page's build steps, with every refusal coded and nothing changed on a refused call | `DesignFileServiceTests` (Phase 2, extended in 3 and 4a): request limits, validate issues by code and path, preview at a fixed odd clock writes nothing, refusals before any change (`confirm_required`, `name_mismatch`, `invalid_backfill_days`, `not_owned`), story report from the run and the schedule; the hosted round trip (build, Live, status, stories, spec, rows by both names, unchanged refused, update with confirm, remove with Dataset) ran with `FLOWSIM_TEST_PG` on the Mini (Phase 3 and A14) | Passed |
| A18 | MCP server: 16 tools over the service; errors carry the service's code; Origin refused on every method; size limit before the body is read; reads bounded | `PlantSimMcpTests` (7; Phase 3): the tool list with schemas and the workflow instructions; format and examples read from the build; a large design validated and previewed without writing; destructive tools do nothing without confirm; foreign hosts, foreign origins and oversized requests refused (`mcp.request_too_large` before the body); a design over the limit refused with what to do; and, with `FLOWSIM_TEST_PG`, a plant built, checked, stopped, updated and removed through the tools | Passed |
| A19 | End to end on the Mini over the LAN: a Claude-style client builds a design file through `/mcp`, the plant runs Live, story moments, integration spec, rows and tags read, update and remove with confirm | Phase 3 end-to-end note (2026-12-18): image `flow-data-simulator-web:3.0.0-rc.1-dev-40c4809` as test container on 8481 with `~/plant-simulator`'s env, driven from the MacBook at `http://jeffs-mac-mini.local:8481/mcp`: 16 tools listed; validate and preview (0 blocking); build → Dataset created, Live in about 5 s (1.47 M points, 956 rows); `story_moments` with trend windows and rows keyed `CHG-PDU-001`; spec; rows; tags; update with confirm; remove with `deleteDataset`; refusals without confirm. Container removed; 8480 untouched. Not repeated on the rc.2 image: its three findings are fixed in 4a and covered by tests (A22) | Partial: live run on the Phase 3 image, not on rc.2 |
| A20 | Evergreen live: a plant built from a design file through the MCP runs Live on the Mini, and every story in its catalog has an occurrence within its recurrence window at any time over several days, with no re-anchoring | — (the pilot, Phase 5, after deployment) | Open |
| A21 | Upgrade of an existing deployment with 2.0 and 3.0 plants: the registry upgrade is additive; existing 2.0 plants run unchanged; existing 3.0 plants resume from their snapshots; the page lists, stops, starts and removes them as before | Tests: registry upgrade on an old schema and a 2.0 plant untouched beside a 3.0 one (`DesignRuntimeTests`, Postgres-gated); version 3 and 4 snapshots resume (A3); rc.2 adds no schema change (compatibility record). Live: switching the Mini's `~/plant-simulator` (registry backup first) waits for the owner. Note: the Mini's 8480 page (`GET /api/plants`) lists no page plants today | Partial: live upgrade open (owner approval) |
| A22 | Fixes from the live run: plain table names accepted, reader password location configurable and never the secret, backfill warning for recurring stories | Commit "Design files 4a": `WebTests.RowsPageNewestFirstAndSortSearchDeletedAndRefusalsWork` (2.0, plain name) and the hosted design round trip (3.0, `change_requests`), both with `FLOWSIM_TEST_PG`; `ReaderSecretHintTests` (default, configured, too long, multi-line, `|`, contains the password; reasons never repeat the hint) and `TheIntegrationSpecSaysWhereTheReaderPasswordIsKeptAsConfigured`; `PreviewWarnsAboutARecurringStoryWithNoOccurrenceInTheBackfill` (fixture at 7 days: minor finding at `$.stories[2].recur.first` for gen_start only; none at 30 days) | Passed |
| A23 | The web image builds on the Mini from the version commit | `flow-data-simulator-web:3.0.0-rc.2-dev-0a33257` (image id `c8c50a90cd75`, 389 MB, linux/arm64, version label 3.0.0-rc.2) built on the Mini from `0a33257` with `docker build -f deployment/web/Dockerfile`; not run | Passed |

## Release gates

| ID | Gate / pass condition | Evidence | State |
| --- | --- | --- | --- |
| A13 | CI passes every job on the exact candidate commit (offline x3 OS, packages x4 RIDs with audits, web image x2 architectures) | — (needs the owner's approval to push) | Open |
| A14 | Full .NET suite and the 2.0 golden guard pass on the version commit, with and without `FLOWSIM_TEST_PG` | `0a33257` (version commit), Release on the Mini: 1,748 passed, 0 failed without a database; 1,748 passed, 0 failed with `FLOWSIM_TEST_PG` against `plant-simulator-pg` (127.0.0.1:5435); `PlantGoldenOutputTests` included. Python `test_package_release`: 5 passed | Passed |
| A24 | Deployed on the Mini: `~/plant-simulator` on the rc.2 image after a registry backup; existing plants resume; `/api/health` ok; `/mcp` answers on `jeffs-mac-mini.local:8480` | — (needs the owner's approval) | Open |

## Live run, 3.0.0-rc.1 dev image

Kept for the record (gates A9-A12 are out of scope since December 17, 2026). November 24, 2026,
04:39-05:55 UTC, on the MacBook's test container `flow-data-simulator-web-test` (127.0.0.1:8481)
against `flow-data-sim-pg`, image `flow-data-simulator-web:3.0.0-rc.1-dev-2d9f646`. Three AI
interviews in parallel, each with one uploaded document; cap of two design attempts per plant.

| Plant | Outcome | Design time | Input-equivalent / output tokens |
| --- | --- | --- | --- |
| PlanTestSteel | Failed twice in the assets stage (a transition reading an operation the asset does not have; a derived rate unit), stopped at the cap | 20.0 min | 0.14 M / 92 k |
| PlanTestDC | Built after a resumed attempt (Gage HTTP 502 on the first); final review `revise` with 10 blocking findings (PUE band, UPS aggregate against module nameplate, CRAH-07 fan power, two rule guards) | 57.3 min | 1.09 M / 324 k |
| PlanTestBio | Built after a resumed attempt; final review `revise` with 2 blocking findings (one KPI band) | 43.8 min | 0.88 M / 198 k |

The interviewer asked before every resume (the guard). The full observations, token breakdown
and side effects on the MacBook stack (a Historian restart during a backfill) are in rc.1's
acceptance record in git (`docs/release-3.0.0-acceptance.md` at `2d9f646` and the Phase 11 note
of [11232026_any-plant-design-engine/](11232026_any-plant-design-engine/plan.md)).

## Completion rule

3.0.0-rc.2 is tagged when the owner approves the push and A13 passes on the version commit;
it is deployed to the Mini when the owner approves A24. 3.0.0 is released when every row in
scope is Passed, or Partial or Open with the owner's recorded acceptance in the release notes.
A behavior-changing fix after a row passed invalidates that row's evidence; repeat it on the
new candidate.
