# Version 3.0.0 release specification

Status: rewritten December 18, 2026, with **3.0.0-rc.2** prepared on branch
`feature/v3-design-files` in the Mini's repository (`~/dev/plantsim`; not pushed or tagged,
not deployed: the owner approves each). It records what 3.0.0 is and what blocks its release.
Gates and their evidence are in the [acceptance matrix](release-3.0.0-acceptance.md). How each
part works is in [plant-simulation.md](plant-simulation.md) ("3.0 …" sections), the format in
[plant-design-format.md](plant-design-format.md) and the MCP server in
[plantsim-mcp.md](plantsim-mcp.md). Plans and owner decisions:
[12172026_design-files-mcp-evergreen-stories/plan.md](12172026_design-files-mcp-evergreen-stories/plan.md)
(rc.2) and [11232026_any-plant-design-engine/plan.md](11232026_any-plant-design-engine/plan.md)
(rc.1).

3.0.0 adds a second plant engine beside the 2.0 one. 2.0 plants (Gallo and BluebirdBev on the
MacBook, any plant built from a storyline) keep the 2.0 engine and behave
exactly as before; [release-2.0.0-specification.md](release-2.0.0-specification.md) still
governs them. The 1.x session simulator is unchanged.

## Scope change for rc.2 (owner decisions, December 17, 2026)

The goal of rc.2 is that PlantSim is the one data source for customer demos on the Mac Mini:
tags and transaction rows from one engine and one clock, plants that stay current without
re-anchoring, designed in a Claude session and handed to PlantSim through an MCP server.

- **Design files replace the AI interview as the release path.** Plants are designed as
  design files together with the user in a Claude session; PlantSim checks, previews, builds
  and runs them. The 3.0 AI interview and design pipeline stay in the code and on the page,
  **dormant**: unchanged, not developed further and not gated. rc.1's realism gates **A9-A12
  are out of scope** for 3.0.0.
- **Handoff through an MCP server** in the PlantSim web container. **No authentication, LAN
  only** (the allowed-hosts check); destructive tools need an explicit `confirm`.
- **Evergreen stories:** a plant has a catalog of stories whose occurrence and recurrence are
  randomized (seeded), so every story keeps getting recent examples.
- **PlantSim keeps its own Postgres** (`plant-simulator-pg` on the Mini, `prefix_table` names,
  `row_version` watermark) and never writes to `flow-demo-db`.
- **PlantSim does not build Atlas models or Connect connectors.** It hands the session the
  exact Connect spec and Atlas starter; the session builds both with their own MCP servers.

## Product

A Claude session writes a **plant design** (`kind: "plant-design"`) with the user, reads the
format reference and examples from PlantSim's MCP server, validates and previews the file,
and builds it. The built plant gets its own tables (a shared core plus the design's domain
tables) in PlantSim's Postgres and its own Historian Dataset, backfills its history and runs
live, deterministic and resumable. Recurring stories keep planting failures, drifts, holds and
red herrings at seeded random times. `story_moments` tells the session which occurrences just
happened (rows, tags, trend windows) and which are coming, for demo preparation;
`get_integration_spec` gives the Connect spec and Atlas starter. No AI runs while a plant runs,
and no AI-written code runs: formulas are a safe text language.

| Part | Project | 3.0 responsibility |
| --- | --- | --- |
| Design format and loader | `src/IndustrialDataSim.Core/Design` (`DesignLoader`, `DesignModel`) | `kind: "plant-design"` JSON, every error with a `design.*` code and JSON path; `recur` on stories (rc.2) |
| Formula language | `src/IndustrialDataSim.Core/Formula` | Typed, unit-checked, budgeted text formulas; deterministic; no I/O |
| 3.0 engine | `src/IndustrialDataSim.Core/Design` (`DesignEngine`, `DesignSimulation`, `DesignStorySchedule`) | Assets, failures, maintenance, operations, buffers, lots, demand, rules, signals, quality, one-time and recurring stories, snapshots (version 4), preview |
| Runtime | `src/IndustrialDataSim.Runtime` (`IPlantRuntimeModel`, `PlantRuntimeModels`, `PlantStore`, `PlantHost`) | Engine discriminator; per-plant table lists for create, apply, remove; hosting and snapshots for either engine |
| Design-file service (rc.2) | `src/IndustrialDataSim.Web` (`DesignFileService`, `WebApp.DesignFiles`, `PlantBuild`) | Validate, preview, build, update, remove, start, stop, status, story moments, integration spec; the same build steps as the page's Approve |
| MCP server (rc.2) | `src/IndustrialDataSim.Web` (`PlantSimMcp`, `/mcp`) | 16 tools over the design-file service, the plant browser and hosting; official MCP C# SDK |
| Views from the design | `src/IndustrialDataSim.Web` (`PlantBrowser.Design`, `DesignInsights`, `DemoGuide.Design`), `Core/Design/DesignConnectSpec` | Summary, Tables, Time series, demo guide, Gage prompts, Connect spec and Atlas starter |
| AI interview and design pipeline (dormant) | `src/IndustrialDataSim.Interview`, `Interview/Design` | As in rc.1; unchanged and not gated |

## Included behavior

- **Design format** (`schemaVersion` 1, `kind` `plant-design`): one site, areas, assets with
  state machines, materials, buffers, batch/continuous/discrete operations, demand, people and
  skills, failure modes with detection and symptoms, preventive maintenance, domain tables and
  rules, signals as formulas, quality checks and holds, KPIs with optional `expect` bands, and
  stories (fail, degrade, shift, hold, red herring, hidden cause, note) with `reveals` text: 1-5
  stories, or up to 12 when any recurs. Limits in [plant-design-format.md](plant-design-format.md).
- **Recurring stories (rc.2).** A story with `recur` (`every`, optional `first`, local `hours`
  and `days` window, `spacing`) has events relative to each occurrence's start and recurs for
  as long as the plant runs. Occurrences are a pure function of the design (seed, stories,
  site time zone) and the plant start: each interval and each ranged event parameter is drawn
  from the occurrence's own seeded stream, moved into the window, then past occurrences of
  stories that share an asset. Effects, rows (`event.occurrence` in rules) and moments are per
  occurrence. One-time stories behave exactly as before. Loader codes
  `design.story.recur_invalid`, `recur_negative_time`, `recur_span_too_long`,
  `recur_needs_end`, `invalid_range`; the preview reports `design.story.recur_stale` when a
  story goes longer than its limit without an occurrence, and the design-file preview a minor
  `design.story.no_occurrence_in_backfill` when a story may have no occurrence in the history
  when the plant is built.
- **Core tables** every 3.0 plant has: assets, materials, people, skills, person skills, asset
  states, downtime events, work orders and their status history, lots and lot genealogy,
  quality holds. Domain tables are named by the design in the industry's words.
- **Engine** (`DesignEngine.EngineVersion` 4): deterministic on one clock; the same design,
  seed and anchor give byte-identical changes and tag values, from the start or resumed from a
  snapshot at any instant. `signal()` in a tag formula reads another tag's first sample until
  that tag has one (rc.2: a plant started off a tag's sample grid failed with "has no sample
  yet"). Snapshots keep a 74-hour timeline window and, for rule-written tables, every key and
  only the columns formulas can still read: a 90-day steel snapshot is 3.69 MB. Version 3 and 4
  snapshots resume (rc.2 added only optional fields); other versions are refused and the plant
  replays from its start.
- **Runtime:** `flowsim_simulations.engine` (`plant` | `design`) chooses the engine; the stored
  JSON's `kind` must agree. `tables_json` records the tables a plant created and removal drops
  exactly those. Same delivery rules as 2.0: rows exactly once, tags equal the engine, backfill
  then live with catch-up in steps of at most 6 hours.
- **Design-file service (rc.2):** `POST /api/design-files/validate`, `/preview`,
  `/integration-spec`, `POST /api/design-files` (build, optional `backfillDays` 1-60),
  `PUT /api/design-files/{name}` (update in place, `confirm: true`),
  `GET /api/design-files`, `GET /api/design-files/{name}`,
  `GET /api/design-files/{name}/stories`, `GET /api/design-files/{name}/integration-spec`, and
  the page's `DELETE /api/plants/{name}`. Bodies up to 2 MiB on these routes (64 KiB
  elsewhere). A build creates the plant's own Dataset (a name Historian already has is
  refused), its tables, a **file interview** that owns the plant (so the page lists, browses,
  stops, starts and removes it like any page plant) and the design as an approved design
  version. Build, update and remove run one at a time per process.
- **MCP server (rc.2):** `/mcp`, Streamable HTTP, stateless, official C# SDK
  `ModelContextProtocol.AspNetCore` 2.4.0 (Apache-2.0). Tools: `get_design_format`,
  `list_examples`, `get_example`, `validate_design`, `preview_design`, `build_plant`,
  `update_plant`, `remove_plant`, `list_plants`, `plant_status`, `start_plant`, `stop_plant`,
  `story_moments`, `get_integration_spec`, `get_table_rows` (a table by its physical or plain
  name), `get_tag_values`. Every refusal is a tool error with the service's code and message.
- **Integration spec:** `DesignConnectSpec` gives the Connect mapping spec (tables, columns,
  keys, references, incremental queries on `row_version`, query and template topics) and the
  Atlas starter (instances, query-backed properties). It never contains the reader password;
  it says where the deployment keeps it (`FLOWSIM_READER_SECRET_HINT`, default "the
  deployment's private Postgres env file (FLOWSIM_READER_PASSWORD)").
- **Views:** for a 3.0 plant the Summary, Tables, Time series, demo guide, Gage prompts and the
  Connect and Atlas briefs are built from the design; a recurring story is shown at its latest
  occurrence.
- **Carried from rc.1:** the AI interview (+ New plant, `flavor: design`), design pipeline,
  design storage (`flowsim_design*`), Designs view and "Start from this", the Gage client
  (forced tool choice, prompt caching) and the changes held after 2.0.0-rc.3. They ship
  unchanged and are not gated in 3.0.0.

## Invariants that block release if violated

All nine 2.0 invariants hold for 3.0 plants as well (rows exactly once, history never
changes, tags equal the engine, ownership, one writer per simulation, approval is human, no
model key in the simulator, no secrets in output, TLS verification on). In addition:

1. **2.0 output unchanged.** The 2.0 engine's golden outputs (`PlantGoldenOutputTests`,
   `PlantSnapshotTests` hashes) are byte-identical; existing 2.0 plants run as before.
2. **No AI at run time, no AI-written code.** A running plant evaluates only formulas the
   loader compiled; formulas have no I/O and bounded cost (4096 nodes, depth 16).
3. **The engine decides validity.** A design file is built only after it loads in full; the
   preview's findings are reported, never hidden.
4. **Evergreen and deterministic.** Recurring occurrences are a pure function of the design and
   plant start: a restart or resume replays the same history, and every recurring story has an
   occurrence within its stale limit at any time.
5. **Destructive calls need `confirm: true`** (update, remove; HTTP and MCP), checked before any
   change. A Dataset PlantSim did not create is never deleted.
6. **No web page can drive the MCP server:** `/mcp` refuses any `Origin` other than its own on
   every method, and answers only on `FLOWSIM_WEB_ALLOWED_HOSTS`.
7. **PlantSim writes only its own Postgres and the Datasets it created;** never `flow-demo-db`,
   Atlas or Connect.

## Compatibility and contract freeze

Frozen at 3.0.0; a change needs a new version and the affected acceptance repeated:

| Contract | Value at 3.0.0 |
| --- | --- |
| Design format | `schemaVersion` 1, `kind` `plant-design`, with `recur` on stories ([plant-design-format.md](plant-design-format.md)) |
| 3.0 engine output | `DesignEngine.EngineVersion` 4; snapshots of version 3 or 4 resume, others are ignored and the plant replays |
| 2.0 contracts | As frozen in the 2.0 specification (plant model, `EngineVersion` 4 of the 2.0 engine, storyline library) |
| Postgres layout | `01_bootstrap.sql`; additive columns `flowsim_simulations.engine`, `.tables_json`, `flowsim_snapshots.engine`, `flowsim_interviews.flavor`; tables `flowsim_designs`, `flowsim_design_stages`, `flowsim_design_reviews`. rc.2 adds nothing |
| Web API | 2.0 endpoints, rc.1's `GET /api/designs…` and design variants of `/api/browse/{name}/…`, and rc.2's `/api/design-files…` routes ([plant-simulation.md](plant-simulation.md#30-the-design-file-service-design-files-phase-2)) |
| MCP | `/mcp`, the 16 tool names and inputs in [plantsim-mcp.md](plantsim-mcp.md), the JSON error shape `{"error": {"code", "message"}, "errors"?}` |
| Environment | rc.1's variables plus `FLOWSIM_READER_SECRET_HINT` (optional) |
| Codes | Every `design.*`, `design_file.*`, `mcp.*`, `tool.*`, `plant.*`, `browse.*`, `web.*` and `gage.*` code, with its meaning; never renamed or reused |

## Operating limits

- One site per plant (a site may have several areas). Demo-sized: the loader's limits are in
  the format reference; up to 12 stories when any recurs.
- Formulas give plausible shapes, not first-principles physics or closed-loop control.
- Design files up to 2 MiB; MCP requests up to 2 MiB + 64 KiB. Preview 1-720 hours ahead;
  story moments 0-30 days back and ahead; `get_table_rows` 1-50 rows; `get_tag_values` 1-4
  tags over 1-744 hours, 200 points per tag.
- No login on the page, the HTTP API or `/mcp`: keep port 8480 on a trusted LAN.
- Snapshot: 3.7 MB for a 90-day steel plant; grows by one key per rule-written row.
- Summary insight: the first view after the web process starts replays the whole history (steel
  4.8 s at 90 days); refreshes rerun at most 31 days.

## Deferred beyond 3.0

- rc.1's realism gates for AI-designed plants (A9-A12) and further work on the AI interview.
- Authentication for the page, the API and `/mcp`.
- Building Atlas models or Connect connectors from PlantSim; writing to `flow-demo-db`.
- Editing a design by hand on the page; converting 2.0 plants to designs.
- More than one site per plant; physics or control fidelity.
- Collector, OPC UA and MQTT delivery paths.
- 2.0 deferrals still apply (registry push and signing, multiple sites).

## Release authority

The owner approves, separately: deploying the rc.2 image to the Mini's `~/plant-simulator`
(registry backup first; every plant registered there must resume from its snapshot), pushing the branch, CI on
the version commit and the tag `v3.0.0-rc.2`. A bare `3.0.0` must be allowed in
`scripts/package_release.py` with the owner's approval recorded there. Every gate in the
[acceptance matrix](release-3.0.0-acceptance.md) must be Passed, or accepted by the owner as a
recorded limit.
