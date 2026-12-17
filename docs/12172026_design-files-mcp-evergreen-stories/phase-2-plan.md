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
- [ ] Build and full suite on the Mini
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
