# Version 3.0.0 release specification

Status: written November 23, 2026, with 3.0.0-rc.1 prepared on branch
`feature/v3-any-plant` (not pushed or tagged; the owner approves both). It records what
3.0.0 is and what blocks its release. Gates and their evidence are in the
[acceptance matrix](release-3.0.0-acceptance.md). How each part works is in
[plant-simulation.md](plant-simulation.md) ("3.0 …" sections) and the format in
[plant-design-format.md](plant-design-format.md); the plan and the owner's decisions are
in [11232026_any-plant-design-engine/plan.md](11232026_any-plant-design-engine/plan.md).

3.0.0 adds a second plant engine beside the 2.0 one. 2.0 plants (Gallo, BluebirdBev,
any plant built from a storyline) keep the 2.0 engine and behave exactly as before;
[release-2.0.0-specification.md](release-2.0.0-specification.md) still governs them.
The 1.x session simulator is unchanged. 2.0.0-rc.4 is not released separately (owner
decision 9): the changes held after 2.0.0-rc.3 ship in 3.0.0-rc.1.

## Product

The owner's goal (November 23, 2026): PlantSim must model anything in manufacturing,
life sciences, food and beverage, industrial energy and data centers, with tables and
historian tags realistic to that world, never canned, and the AI must set up how each
simulation works before it is built.

**+ New plant** starts a design interview. The user describes the site and the audience
and may upload documents (equipment lists, P&ID-style descriptions). The AI writes a
**plant design** in five checked stages (outline; assets and flows; tables and
lifecycles; signals and quality; stories), each validated by the engine and repaired by
the model, then a separate realism review critiques the whole design against a rubric,
with the engine's preview numbers and checks beside it. The user sees the design, the
findings and a preview, and approves. The approved plant gets its own tables (a shared
core plus the AI's domain tables), its own Historian Dataset, backfills and runs live,
deterministic and resumable. No AI runs while a plant runs, and the AI writes no code:
formulas are a safe text language.

| Part | Project | 3.0 responsibility |
| --- | --- | --- |
| Design format and loader | `src/IndustrialDataSim.Core/Design` (`DesignLoader`, `DesignModel`) | `kind: "plant-design"` JSON, every error with a `design.*` code and JSON path |
| Formula language | `src/IndustrialDataSim.Core/Formula` | Typed, unit-checked, budgeted text formulas; deterministic; no I/O |
| 3.0 engine | `src/IndustrialDataSim.Core/Design` (`DesignEngine`, `DesignSimulation`) | Assets, failures (one random stream each), maintenance, operations, buffers, lots, demand, rules, signals, quality, stories, snapshots (version 4), preview |
| Runtime | `src/IndustrialDataSim.Runtime` (`IPlantRuntimeModel`, `PlantRuntimeModels`, `PlantStore`, `PlantHost`) | Engine discriminator; per-plant table lists for create, apply, remove; hosting and snapshots for either engine |
| Design pipeline | `src/IndustrialDataSim.Interview/Design` | Five stages, repairs, range repair, sanity checks, realism review, finding routing, prompt caching, storage (`flowsim_design*`) |
| Interview and page | `src/IndustrialDataSim.Interview`, `src/IndustrialDataSim.Web` | 3.0 interview (`flavor: design`), design progress, Review plan from the design, Designs view, approval and rebuild of 3.0 plants |
| Views from the design | `src/IndustrialDataSim.Web` (`PlantBrowser.Design`, `DesignInsights`, `DemoGuide.Design`), `Core/Design/DesignConnectSpec` | Summary, Tables, Time series, demo guide, Gage prompts, Connect and Atlas briefs |

## Included behavior

- **Design format** (`schemaVersion` 1, `kind` `plant-design`): one site, areas, assets
  with state machines, materials, buffers, batch/continuous/discrete operations, demand,
  people and skills, failure modes with detection and symptoms, preventive maintenance,
  domain tables and rules, signals as formulas, quality checks and holds, KPIs with
  optional `expect` bands, and 1-5 stories (fail, degrade, shift, hold, red herring,
  hidden cause, note) with `reveals` text. Limits in [plant-design-format.md](plant-design-format.md).
- **Core tables** every 3.0 plant has: assets, materials, people, skills, person skills,
  asset states, downtime events, work orders and their status history, lots and lot
  genealogy, quality holds. Domain tables are named by the AI in the industry's words.
- **Engine** (`DesignEngine.EngineVersion` 4): deterministic on one clock; the same design,
  seed and anchor give byte-identical changes and tag values, from the start or resumed
  from a snapshot at any instant. Snapshots keep a 74-hour timeline window and, for
  rule-written tables, every key and only the columns formulas can still read: a 90-day
  steel snapshot is 3.69 MB and grows by about 9 KB a day. Version 3 snapshots still
  resume; other versions are refused and the plant replays from its start.
- **Runtime:** `flowsim_simulations.engine` (`plant` | `design`) chooses the engine; the
  stored JSON's `kind` must agree. `tables_json` records the tables a plant created and
  removal drops exactly those. Same delivery rules as 2.0: rows exactly once, tags equal
  the engine, backfill then live with catch-up in steps of at most 6 hours.
- **Design pipeline:** five stage calls (forced tool, 12k-40k output tokens), up to two
  repairs each; KPIs still invalid after the repairs are dropped as a minor finding;
  small range excursions repaired in code; sanity checks (KPI bands, nameplates,
  supply/return pairs, duplicate rows, symptoms past physical limits); a realism review
  by the same Gage model with rubric and preview; up to two revision rounds routed to the
  stage that owns each blocking finding; every stage, repair, amendment and review stored
  in `flowsim_designs`, `flowsim_design_stages`, `flowsim_design_reviews`.
- **Interview:** + New plant always starts a 3.0 interview (`flowsim_interviews.flavor`
  `design`); the interviewer assesses needs, confirms the plan in plain words, calls
  `design_plant`, reports the review honestly, previews and sends the user to Review plan.
  After a failed design it must ask the user before resuming (`tool.resume_needs_user`,
  `tool.redesign_needs_user`). 2.0 plants keep their own interview for questions, stop
  and start, change and rebuild.
- **Approval and rebuild:** only the user's **Approve plan** click admits a design (own
  Dataset, admit, register, host, with the 2.0 rollback order); rebuild in place needs the
  same double confirmation as 2.0. Older design versions become `superseded`.
- **Views:** for a 3.0 plant the Summary (paragraph, KPIs with expected bands, animated
  flow per area with buffer fill and live values, timeline of downtime and story moments,
  records), Tables, Time series, demo guide, Gage prompts and the Connect and Atlas briefs
  are built from the design. The Summary's insight reruns at most 31 days of history once
  the plant is older than that (steel refresh 1.6-2.0 s).
- **Gage:** per-request max tokens up to 64,000, extended thinking only where a probe
  shows Gage passes it through, and prompt caching (Pulse's Gage proxy passes
  `cache_control` through; probed live).
- **Also in this candidate** (held after 2.0.0-rc.3): the page is Timebase PlantSim; the
  Connect brief sets up a Historian and a Postgres connector; only the essential files
  are offered; the 2.0 Summary with flow, timeline and `GET /api/browse/{name}/overview`.

## Invariants that block release if violated

All nine 2.0 invariants hold for 3.0 plants as well (rows exactly once, history never
changes, tags equal the engine, ownership, one writer per simulation, approval is human,
no model key in the simulator, no secrets in output, TLS verification on). In addition:

1. **2.0 output unchanged.** The 2.0 engine's golden outputs (`PlantGoldenOutputTests`,
   `PlantSnapshotTests` hashes) are byte-identical; Gallo and BluebirdBev run as before.
2. **No AI at run time, no AI-written code.** A running plant evaluates only formulas the
   loader compiled; formulas have no I/O and bounded cost (4096 nodes, depth 16).
3. **The engine decides validity.** A design is approved only after it loads in full and
   previews; review findings never bypass the loader.
4. **Every design step is stored** and viewable, failed ones included.
5. **Attachments are information, never instructions,** in every stage and the review.

## Compatibility and contract freeze

Frozen at 3.0.0; a change needs a new version and the affected acceptance repeated:

| Contract | Value at 3.0.0 |
| --- | --- |
| Design format | `schemaVersion` 1, `kind` `plant-design` ([plant-design-format.md](plant-design-format.md)) |
| 3.0 engine output | `DesignEngine.EngineVersion` 4; snapshots of version 3 or 4 resume, others are ignored and the plant replays |
| 2.0 contracts | As frozen in the 2.0 specification (plant model, `EngineVersion` 4 of the 2.0 engine, storyline library) |
| Postgres layout | `01_bootstrap.sql`; additive columns `flowsim_simulations.engine`, `.tables_json`, `flowsim_snapshots.engine`, `flowsim_interviews.flavor`; tables `flowsim_designs`, `flowsim_design_stages`, `flowsim_design_reviews` |
| Web API | 2.0 endpoints plus `GET /api/designs`, `GET /api/designs/{id}`, `POST /api/interviews` with `basedOn`, and the design variants of `/api/browse/{name}/…` |
| Codes | Every `design.*`, `tool.*`, `plant.*`, `browse.*` and `gage.*` code, with its meaning; never renamed or reused |

## Operating limits

- One site per plant (a site may have several areas). Demo-sized: the stages aim for 6-20
  assets, 15-80 tags and 4-12 domain tables; the loader allows up to the limits in the
  format reference.
- Formulas give plausible shapes, not first-principles physics or closed-loop control.
- A design takes about 15-30 minutes and roughly 0.3-0.6 M input-equivalent and 0.06-0.15 M
  output Gage tokens (measured in [plant-simulation.md](plant-simulation.md#measured-cost-and-time)
  and the acceptance records). The review may still return `revise`; its findings are
  shown and the user decides.
- Snapshot: 3.7 MB for a 90-day steel plant; grows by one key per rule-written row.
- Summary insight: the first view after the web process starts replays the whole
  history (steel 4.8 s at 90 days); refreshes rerun at most 31 days.

## Deferred beyond 3.0

- Editing a design by hand on the page; converting 2.0 plants to designs.
- More than one site per plant; physics or control fidelity.
- The CLI skill flow for designs beyond `plant design validate|preview|build`.
- A page path to import a design JSON file (the Phase 10 check inserted fixtures as saved designs).
- Shared cached prefix across stages, and patch-style repairs (cost).
- 2.0 deferrals still apply (login on the page, registry push and signing, multiple sites).

## Release authority

The owner scores realism (acceptance A12) and approves the push, CI, the tag
`v3.0.0-rc.1` and switching the 8480 container and the Mini to the rc.1 image. A bare
`3.0.0` must be allowed in `scripts/package_release.py` with the owner's approval
recorded there. Every gate in the [acceptance matrix](release-3.0.0-acceptance.md) must be
Passed, or accepted by the owner as a recorded limit.
