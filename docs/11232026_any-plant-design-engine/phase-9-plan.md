<plan title="Phase 9: The 3.0 interview and page">

<overview>
Phase 9 of "PlantSim 3.0" (`plan.md`). **+ New plant always starts a 3.0 interview** (owner
decision): needs assessment, uploads, the staged AI design with progress, a plan view built from
the design, the review notes, preview, approval, rebuild in place, viewing saved designs and
starting a new plant from one. 2.0 plants keep their own interview for questions, stop/start,
change and rebuild.
</overview>

<context>
Assumes Phases 6 (runtime) and 8 (pipeline). Page: `src/IndustrialDataSim.Web/wwwroot/`
(plain JS, Timebase tokens, two-step interview with the approve band, plant tabs). Approval and
rebuild: `Web/WebApp.cs:416-490, 639-702`; view model `InterviewView.cs:112-137`; prompt
`InterviewPrompt.cs:29-77`. Keep the draft-hash and stale-preview rules and the double
confirmation for rebuild.
</context>

<changes-required>

<change component="Interview flavor">
**File**: `InterviewStore.cs`, `InterviewSession.cs`, `InterviewPrompt.cs`
**Changes**: Interviews get `flavor` (`plant` 2.0 | `design` 3.0; new interviews `design`).
3.0 prompt: assess needs (audience, pains, systems, history, stories wanted, documents), confirm
the plan in plain words, then call `design_plant`; summarize the review findings honestly;
offer `preview_plant`; send the user to Review plan. Tools on the 3.0 path: `record_audience`
(industry becomes free text plus a suggested category), `design_plant`, `preview_plant`,
`list_saved_designs`, plant tools. Change mode on a 3.0 plant re-runs only the stages the change
touches (passed as `based_on_design` + change notes).
</change>

<change component="Approval and rebuild">
**File**: `Web/WebApp.cs`
**Changes**: Approve a design draft: load through `PlantRuntimeModels` with engine `design`,
create the plant's Dataset, admit, register, host (same order and rollback as 2.0); mark the
design `approved`, older versions `superseded`. Rebuild in place for 3.0 plants with the same
warning and double confirmation.
</change>

<change component="Endpoints">
**File**: `Web/WebApp.cs`, `Web/InterviewView.cs`
**Changes**: `GET /api/designs` (list: simulation, version, status, created, industry),
`GET /api/designs/{id}` (design, stages, reviews), `POST /api/interviews` with `{ basedOn }` to
start from a saved design. Interview view adds `design { id, stages: [{stage, status, attempts}], review { verdict, findings } }`.
</change>

<change component="Page">
**File**: `wwwroot/index.html`, `app.js`, `styles.css`
**Changes**: Design progress in the chat (five stage chips with status, then "Reviewing for
realism"). Review plan page for a design: areas and process flow (from areas, assets, buffers),
assets with states, tables with columns, tags grouped by asset with units and ranges, stories
with their moments, review findings (severity chips), preview numbers and KPIs. A **Designs**
view (left menu under Plants) listing saved designs with "View" and "Start from this". Timebase
look and dark/light as today.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/WebTests.cs` (extend), `DesignWebTests.cs` (new)
**Changes**: Scripted model: new interview is `design`; design → preview → approve → hosted with
the design engine; rebuild with double confirmation; start from saved design; 2.0 interview and
Gallo-like 2.0 plant flows unchanged; title and fonts tests unchanged.
</change>

<change component="Docs">
**File**: `docs/plant-simulation.md` (the 3.0 page), `deployment/web/README.md`, skill `skills/flow-data-simulator/SKILL.md` (3.0 path; keep the installed copy in sync)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [ ] Build; full suite
</automated-verification>
<end-to-end-verification>
Owner confirms the live run first. Test container on 127.0.0.1:8481 with a dev image.
- [ ] In Chrome: + New plant → interview for a `PlanTestDC` data center with an uploaded one-page equipment list → staged progress shows → review findings shown → Review plan shows areas, tables, tags, stories → Approve → Plants shows Backfilling then Live
- [ ] Designs view lists the design; Start from this opens an interview with it as the base
- [ ] Rebuild requires the double confirmation
- [ ] Phone width and dark mode readable
- [ ] Remove `PlanTestDC` with its Dataset; Gallo and BluebirdBev untouched
- [ ] (from Phase 6) The PlanTest plant resumes after a SIGINT stop and restart of the test container without gaps or duplicates; removing it drops only its recorded tables and its Dataset

**Verification Agent Team** runs the items above (Bash + browser) and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 9: 3.0 interview and page"), then Phase 10.
</post-verification>

</plan>
