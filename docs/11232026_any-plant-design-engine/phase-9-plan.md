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
- [x] Build; full suite
</automated-verification>
<end-to-end-verification>
Owner confirms the live run first. Test container on 127.0.0.1:8481 with a dev image.
- [x] In Chrome: + New plant → interview for a `PlanTestDC` data center with an uploaded one-page equipment list → staged progress shows → review findings shown → Review plan shows areas, tables, tags, stories → Approve → Plants shows Backfilling then Live
- [x] Designs view lists the design; Start from this opens an interview with it as the base
- [x] Rebuild requires the double confirmation
- [x] Phone width and dark mode readable
- [x] Remove `PlanTestDC` with its Dataset; Gallo and BluebirdBev untouched
- [x] (from Phase 6) The PlanTest plant resumes after a SIGINT stop and restart of the test container without gaps or duplicates; removing it drops only its recorded tables and its Dataset

**Verification Agent Team** runs the items above (Bash + browser) and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 9: 3.0 interview and page"), then Phase 10.
</post-verification>

</plan>

<implementation-note date="2026-11-24">
Commits `9ffcb8c` (code, docs, tests) and `9929640` (fixes found in the live run). Full suite
1649 passing (5 new `DesignWebTests`, a new 3-case formula theory). One full run right after the
live session showed 8 failures that did not reproduce in the next two full runs (not identified;
likely timing under load). Interview flavor `plant` | `design` is
stored in `flowsim_interviews.flavor` (NULL reads as plant); `WebServices.NewInterviewFlavor` is
design; the 3.0 prompt is `InterviewPrompt.BuildDesign`; approval, rebuild, endpoints and page as in
`docs/plant-simulation.md`, "3.0: the interview and page (phase 9)".

Live (test container `flow-data-simulator-web:3.0-dev-*` on 127.0.0.1:8481 against
flow-data-sim-pg, same env and certs as 8480; removed afterwards with its images):
+ New plant → PlanTestDC (Reston colocation hall, uploaded one-page equipment list) → the
interviewer confirmed the plan, design_plant ran with stage chips live and after a reload →
version 1 failed at tables, version 2 (resume) failed at tables, version 3 (resume) ready → second
review `revise` (engine: CRAH-04 valve position and CHW flow tags out of range from noise and story
offsets outside the clamp; reviewer: PUE 1.13, a hard-coded PUE in capacity_report, duplicate
change-request rules) → preview → Review plan (areas and flow, 33 assets with states, 10 domain
tables with columns, 66 tags by equipment, 3 stories with moments, findings) → Approve → Plants:
Backfilling, then Live in about 15 s (14 days, 1.23 M points). Designs view listed v1-v3 (and the
Phase 8 designs); View and Start from this opened a design interview with v3 as base and draft.
Phase 6 carry-over: SIGINT stop, 3 min down, start: `plant.snapshot_resumed`, tags every minute
through the gap with no duplicates (Historian), UPS readings unique; a second stop with a swap to
the fixed image also resumed. A stories-only change (v4, 10 min) then Rebuild: the button stayed
disabled until "I understand…" was ticked; v4 approved, v3 superseded, Dataset emptied and reused,
Live again. Remove with Dataset dropped exactly the 21 `plantestdc_*` tables and the PlanTestDC
Dataset; gallo (23) and bluebirdbev (23) tables and every other Dataset unchanged. Gallo stayed Live
on 8480 throughout (the test container showed it as running elsewhere and never touched it); no
errors in its log; bluebirdbev-plant not restarted. Phone width (375 px) and dark and light themes
checked.

Cost: initial design (v1-v3) 22 stage calls and 2 reviews, 1.07 M input and 0.22 M output tokens,
41 min wall clock (v3 alone 21 min, 0.70 M / 0.11 M); the change (v4) 7 calls and 2 reviews,
0.48 M / 0.05 M, 10 min. Phase 8's last prompt fixes are **not** confirmed: both second reviews
came back `revise` with engine range findings.

Deviations and findings:
- The existing `WebTests` harness sets `NewInterviewFlavor = plant` (one line): those tests drive the
  2.0 interview, which + New plant no longer starts. Their assertions are unchanged.
- The live tables stage failed twice on `(mean(...) else 168) + (...)`: `else` is only a whole-formula
  fallback, and the Phase 8 guidance ("give every mean() an else fallback") invited per-term use.
  Fixed in the stage prompt and with a parser message that says where `else` goes (commit 9929640;
  not yet measured live). Four design runs were used (three for the initial design, one for the
  rebuild change), one over the "about 3" guide, because the rebuild check needs a changed design.
- The interviewer resumed failed designs on its own without asking, against the prompt's "do not
  call design_plant twice in a row". Phase 10/11 should make it ask first (or cap resumes in code).
- Design defect seen live: two identical rules wrote a duplicate CRAH-04 reading every hour (24 a
  day from the start of history, unaffected by the restart); the reviewer flagged duplicate rules
  only as minor. A rule-level duplicate check in the engine findings would make it blocking.
- Not built in this phase (Phase 10): the plant browser's Summary, Time series and Tables, the demo
  guide and the Gage kit for 3.0 plants; they answer 409 with a plain explanation.
- A container stop mid-design reruns design_plant from its stored input on the next message (a new
  version); it does not reuse the interrupted stages.
- Hold tables: the tables-stage prompt now asks for held-product tables named in the industry's words
  and says a service plant has none; the live data hall had no holds table.
</implementation-note>

