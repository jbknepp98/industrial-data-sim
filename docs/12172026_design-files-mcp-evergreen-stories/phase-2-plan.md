<plan title="Phase 2: Design-file service">

<overview>
Phase 2 of `plan.md`. HTTP endpoints in the web container that take a design file directly
(no interview): validate, preview, build, update, remove, report story moments (past and
upcoming) and the integration spec. Phase 3's MCP tools call the same services in process.
</overview>

<context>
Assumes Phase 1. Web: `src/IndustrialDataSim.Web/WebApp.cs`. The interview's approval of a 3.0
design (`ApproveDesign`, ~line 515) already creates the plant's Dataset, loads through
`DesignLoader.Load(json, anchor)`, admits tables, registers and hosts, with rollback; rebuild in
place (~line 660, `replaceExisting`), remove (`MapDelete("/api/plants/{name}")`, ~811, with
`confirm` and `deleteDataset`, refusing Datasets the page did not create). Design storage:
`services.Designs` (`flowsim_designs`, statuses ready/approved/superseded). Preview:
`DesignPreview` + `DesignSanity` + `DesignPreviewReport` (duplicates, ranges, KPI bands,
nameplates). Integration spec: `DesignConnectSpec` (connect spec + Atlas starter;
`/api/plants/{name}/connect-spec`, `/atlas-starter`). Request guard `Refusal` (~line 110):
allowed hosts, same-origin for state changes, JSON only; **requests are limited to 64 KiB** and
the data-center fixture is 94 KB.
</context>

<changes-required>

<change component="Plant service">
**File**: `Web/DesignFileService.cs` (new). Extract the 3.0 build steps from `ApproveDesign` into
a service both paths use (the interview path must behave exactly as before):
- `Validate(json)` → issues (code, path, message) at anchor now.
- `Preview(json, hours 1-720, default 72)` → `DesignPreviewReport` with sanity findings, tags out
  of range, KPI values against bands, duplicates, row counts per table, story moments and the
  recurring schedule in the window. No database or Historian writes.
- `Build(json, backfillDays?)` → Dataset (named after the simulation; refuse one that exists),
  admit, register, host; stores the design (`source: file`, status approved). Refuses a name an
  existing plant uses (`design_file.plant_exists`: use update).
- `Update(name, json, confirm)` → rebuild in place, same warning semantics as the page
  (tables dropped and recreated, Dataset emptied and reused, names kept); older design superseded.
  Refuses an unchanged design (`design_file.unchanged`).
- `Remove(name, confirm, deleteDataset)` → existing remove.
- `Stories(name, pastDays=7, aheadDays=3)` → moments that happened (from the hosted run's
  results) and upcoming occurrences (from the schedule), each with tags, rows and time window.
- `IntegrationSpec(name | json)` → connect spec and Atlas starter (`DesignConnectSpec`).
- `Status(name?)` / `List()` → hosting state, lag, failures, rows, points.
Only 3.0 (`kind: plant-design`) files; a 2.0 model is refused with a clear message.
</change>

<change component="Endpoints">
**File**: `Web/WebApp.cs` (or `Web/WebApp.DesignFiles.cs`). Under `/api/design-files`:
`POST validate`, `POST preview`, `POST /` (build), `PUT /{name}` (update, `confirm`),
`GET /{name}/stories`, `GET /{name}/integration-spec`; reuse `DELETE /api/plants/{name}` and
`GET /api/plants`. Body limit for these routes 2 MiB (others stay 64 KiB). Same host and origin
guard. Errors in the existing `{code, message}` shape, each saying what to do.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignFileServiceTests.cs` (new), using the existing
web test harness and scripted stores: validate (good file, bad file with paths), preview (no
writes; findings; schedule), build → hosted with the design engine and Dataset created, update
with and without confirm, unchanged refused, remove, stories past/upcoming, integration spec,
body limit (2 MiB accepted on these routes, 64 KiB elsewhere), interview approval unchanged
(existing `DesignWebTests` pass). Postgres part gated by `FLOWSIM_TEST_PG`.
</change>

<change component="Docs">
`docs/plant-simulation.md` (design-file service section and endpoint table),
`deployment/web/README.md`.
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build and full suite on the Mini
</automated-verification>
<end-to-end-verification>
- [ ] On a test container on the Mini (port 8481, `PlanTest` names, only after the owner
      confirms the run): validate, preview, build the Phase 1 fixture as `PlanTestRecur`, see it
      Live, read stories and the integration spec, update, remove with its Dataset; SteelWorks on
      8480 untouched.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("Design files 2: design-file service"), push to the Mini, then Phase 3.
</post-verification>

</plan>

<implementation-note date="2026-12-17">
One commit, "Design files 2: design-file service". Full suite on the Mini: 1723 passing (1715 before;
8 new in `DesignFileServiceTests`: 7 run without a database, 1 needs `FLOWSIM_TEST_PG`), and
every existing web, interview and design test unchanged. Postgres-gated tests were not run (no
`FLOWSIM_TEST_PG` on the Mini): build, update, live stories, status and remove of a hosted plant
are covered by `AFileIsBuiltHostedUpdatedInPlaceReportedAndRemoved` but not yet executed. The
end-to-end item (test container on 8481) is not done: it needs the owner's go-ahead.

Built: `Web/DesignFileService.cs` (service, typed results, `DesignFileRefusal`),
`Web/WebApp.DesignFiles.cs` (endpoints, 2 MiB body limit on these routes), `Web/PlantBuild.cs`
(the shared build steps: anchor, claim Dataset, admit or release, register and host, rebuild in
place), `Core/Design/DesignStoryLinks.cs` (tags and description of a story event from the design;
the engine's `BuildMoments` now uses it, same output), `DesignInsight.RunMoments` (every moment of
the insight run, one per occurrence). The interview's Approve (2.0 and 3.0) and rebuild now call
`PlantBuild` with their own errors and answers, unchanged; `DELETE /api/plants/{name}` calls
`DesignFileService.Remove` with the same codes and answers. Docs: `docs/plant-simulation.md`
(design-file service section, endpoint table, refusals), `deployment/web/README.md`.

Deviations and decisions:
- **Ownership through a file interview.** Stop/start/remove/browse/downloads all key on
  `flowsim_interviews.approved_simulation`, and designs are stored per interview. Rather than a
  second ownership mechanism or a schema change, a file build creates an interview record (flavor
  design, needs `{"source": "file"}`, no messages) that approves the plant, and stores the design
  as its version (notes `source: file`). If that record cannot be written after admission, the
  tables and the new Dataset are removed again.
- **Update works for any page 3.0 plant**, including one approved in an AI interview: that
  interview gets the new design as its approved draft (its old preview cleared) and a new design
  version superseding the old. 2.0 plants are refused (`design_file.not_design_plant`).
  `confirm` is checked before any database read (so a missing confirm never touches anything); the
  name must match (`design_file.name_mismatch`). "Unchanged" compares compact JSON of the stored and
  new design (key order matters).
- **Preview returns a bounded summary**, not the raw `DesignPreviewReport` (its per-tag coarse
  samples and example rows would make MCP answers huge): findings from `DesignReview.EngineFindings`
  (which already includes `DesignSanity` and duplicates), tables, tags out of range, KPIs with their
  band, areas, duplicates, occurrences, moments and run-time issues, each list capped with an
  omitted count.
- **Body shape** `{"design": ...}` (object or string) with options beside it; a bare design is
  refused with how to wrap it. `backfillDays` rewrites the file's `backfill` and the stored design
  carries it.
- **Extra endpoints** for parity with the service (and Phase 3): `GET /api/design-files` and
  `GET /api/design-files/{name}` (status), `POST /api/design-files/integration-spec` (spec of a
  file not built yet). `DELETE` and `GET /api/plants` are reused as planned.
- **Stories**: past from the hosted plant's insight run (`RunMoments`, window at most 30 days,
  the insight's own window), upcoming from `DesignStorySchedule` and one-time anchors in
  (delivered-through, now + aheadDays]; an occurrence in progress appears in both lists. Each
  occurrence has a trend window (start − 1 h to end + 1 h, a past one capped at what was
  delivered), and each past event `hoursAgo`.
- Build, update and remove from this service run one at a time per process (a semaphore).

Found, not fixed (outside this phase): previewing `recurring-stories-demo.json` anchored at an
arbitrary current time (not the fixture's 12:00 anchor) reported one blocking run-time finding,
`design.formula.runtime` at `$.signals[56].formula` ("Signal Hall3.Site.OutdoorAirC has no sample
yet"), apparently an ordering edge at the run's first instant that depends on the anchor. The test
fixes the clock to the fixture's anchor; the data hall designs should get an `else` fallback (or
the engine a fix) before the pilot.
</implementation-note>
