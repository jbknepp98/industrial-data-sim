# industrial-data-sim 3.0.0-rc.2: release candidate (prepared, not yet deployed, pushed or tagged)

Candidate, not a release. Prepared December 18, 2026 on `feature/v3-design-files` in the Mac
Mini's repository (`~/dev/plantsim`), on top of 3.0.0-rc.1 (which was never pushed or tagged; its
notes follow below and still describe what rc.2 carries). The version commit is local: deploying
the image to the Mini's `~/plant-simulator`, pushing, CI and the tag `v3.0.0-rc.2` each wait for
the owner's approval. Scope and gates: [release-3.0.0-specification.md](release-3.0.0-specification.md)
and [release-3.0.0-acceptance.md](release-3.0.0-acceptance.md); plan
[12172026_design-files-mcp-evergreen-stories](12172026_design-files-mcp-evergreen-stories/plan.md).

**Scope change (owner, December 17, 2026).** Plants are now designed as design files in a Claude
session and handed to PlantSim through its MCP server. The rc.1 AI interview and design pipeline
are still in the page, unchanged and dormant; their realism gates (rc.1 acceptance A9-A12) are no
longer part of 3.0.0.

## Design files and the MCP server

- **Design files without the interview.** A plant design written in a Claude session can be
  validated, previewed, built, updated in place and removed directly: `POST
  /api/design-files/validate`, `/preview`, `/integration-spec`, `POST /api/design-files`,
  `PUT /api/design-files/{name}` (with `confirm: true`), `GET /api/design-files[/{name}]`,
  `GET /api/design-files/{name}/stories` and `/integration-spec`; up to 2 MiB per file. A built
  file gets its own Dataset and tables and is a page plant like any other: listed on **Plants**,
  browsed, stopped, started and removed there. The build goes through the same steps as the
  page's **Approve plan**.
- **An MCP server in the web container** at `/mcp` (Streamable HTTP; official MCP C# SDK 2.4.0).
  16 tools: read the format reference and the example designs, validate, preview, build, update,
  remove, start, stop, list and status, story moments, the integration spec, and bounded reads of
  a plant's rows and tags. Connect Claude Code with
  `claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp`. Guide:
  [plantsim-mcp.md](plantsim-mcp.md).
- **No login, LAN only**, like the page: `/mcp` answers only on `FLOWSIM_WEB_ALLOWED_HOSTS`,
  refuses any request from a web page (`Origin` other than its own) and limits requests to
  2 MiB + 64 KiB. `update_plant` and `remove_plant` do nothing without `confirm: true`.
- **Story moments for demo preparation.** `story_moments` (and `GET …/stories`) lists the story
  occurrences of the last days with the rows they wrote, the tags to trend and a trend window,
  and the occurrences coming next.
- **Integration spec.** `get_integration_spec` gives the exact Connect mapping spec and the Atlas
  starter for a built plant or a file not built yet. PlantSim does not build Connect or Atlas
  itself.

## Evergreen stories

- **Stories can recur.** A story with `recur` (`every`, optional `first`, a local `hours` and
  `days` window, `spacing`) repeats for as long as the plant runs, at seeded random intervals,
  with its events relative to each occurrence and ranged parameters drawn per occurrence. Every
  story keeps getting recent examples, so a demo plant never needs re-anchoring. Up to 12
  stories per design when any recurs. Stories that share an asset keep apart.
- Deterministic like everything else: the same design and plant start give the same
  occurrences, through restarts and resumes. The preview lists the occurrences and reports
  `design.story.recur_stale` if a window or shared assets keep pushing a story too far.
- One-time stories behave exactly as before. Existing 3.0 snapshots (version 3 and 4) still
  resume; the engine version is unchanged.

## Fixes

- **A plant started at any time previews and runs cleanly.** A tag formula reading a slower tag
  with `signal()` failed with "has no sample yet" for up to one period after a start that was not
  on that tag's sample grid; it now reads that tag's first sample. Outputs at aligned anchors are
  unchanged.
- **Table names without the prefix.** `get_table_rows` and the browser's rows route accept a
  table's name in the design (`change_requests`) as well as its physical name
  (`myplant_change_requests`).
- **The reader password location is configurable.** Connect specs no longer name
  `~/flow-data-simulator/config/postgres.env`, which is not where every deployment keeps it. Set
  `FLOWSIM_READER_SECRET_HINT` (for example to `` `~/plant-simulator/config/postgres.env`
  (FLOWSIM_READER_PASSWORD) `` on the Mini); without it the specs say "the deployment's private
  Postgres env file (FLOWSIM_READER_PASSWORD)". The password itself is never in a spec.
- **Backfill warning.** The design-file preview reports a minor
  `design.story.no_occurrence_in_backfill` finding when a recurring story may have no occurrence
  in the plant's history when it is built (its `first` can fall after the anchor), so you can
  lower `first` or lengthen the backfill before the demo.

## Upgrading from 2.0 or 3.0.0-rc.1

No database change beyond rc.1's additive registry and interview columns, which a 3.0 container
adds on first start (see "Upgrading" under rc.1 below). Existing 2.0 plants keep the 2.0 engine
and run unchanged (the 2.0 golden outputs are byte-identical); existing 3.0 plants resume from
their snapshots. Back up the `flow_data_sim` database before switching the image, and stop the
old container with SIGINT (`docker compose stop`).

## Known limits

- No authentication on the page, the API or `/mcp`: keep port 8480 on a trusted network.
- PlantSim writes only its own Postgres and its own Datasets; it never builds Atlas or Connect.
- The AI interview is unchanged from rc.1 and is not part of the release gates.
- Not yet shown live on the rc.2 image: a plant staying current for several days (the pilot,
  after deployment) and the upgrade of the Mini's deployment.

# industrial-data-sim 3.0.0-rc.1: release candidate (prepared, never tagged; superseded by rc.2)

Candidate, not a release. Prepared November 23, 2026 on `feature/v3-any-plant`: the
version commit is local until the owner scores the three live AI-designed plants
([acceptance A12](release-3.0.0-acceptance.md)) and approves the push; then CI, the tag
`v3.0.0-rc.1` on the version commit, and the switch of the 8480 container and the Mini.
Scope and gates: [release-3.0.0-specification.md](release-3.0.0-specification.md) and
[release-3.0.0-acceptance.md](release-3.0.0-acceptance.md). 2.0.0-rc.4 is not released
separately: its changes (listed at the end of this section) are part of this candidate.

## 3.0 plants: designed by the AI for any industry

- **+ New plant now designs the plant.** Describe the site and who will watch, attach
  documents (an equipment list, a P&ID-style description), and the interviewer confirms
  the plan in plain words, then designs the plant in five checked stages (outline; assets
  and flows; tables and lifecycles; signals and quality; stories). Each stage is checked
  by the engine and repaired by the model (up to twice), then a separate **realism
  review** by the same Gage model judges the whole design against a rubric (equipment
  and sequence, magnitudes and units, rhythms, table and column vocabulary, stories that
  can be found in the data), with the engine's preview numbers and checks beside it, and
  can send blocking findings back to the stage that owns them (at most two rounds). You
  see the design (areas and flow, equipment with states, tables and columns, tags by
  equipment, stories), the findings and a preview, and approve. Steel mills, data center
  halls and biologics suites are the proving cases; nothing is copied from a fixed base
  plant.
- **A second engine runs 3.0 plants.** A plant design is a structured description:
  areas, assets with state machines, materials and buffers, batch, continuous and
  discrete operations, demand, people and skills, failure modes with detection and
  symptoms, maintenance, the plant's own domain tables and the rules that write them,
  tags as text formulas, quality checks and holds, KPIs and stories. Formulas are a safe,
  unit-checked language with no I/O; no AI runs while a plant runs and the AI writes no
  code. The same design and seed give the same rows and tags byte for byte, from the
  start or resumed from a snapshot. Every 3.0 plant has a shared core (assets, people
  and skills, asset states, downtime, work orders and their status history, lots and
  genealogy, quality holds) plus tables named in its own industry's words.
- **Designs are kept.** Every stage, repair, amendment and review is stored
  (`flowsim_designs`, `flowsim_design_stages`, `flowsim_design_reviews`). **Designs** in
  the left menu lists them; **View** shows stages, reviews and the plan; **Start from
  this** opens a new interview with that design as the base.
- **Views from the design.** A 3.0 plant's Summary (a paragraph in its own words, KPIs
  with their expected bands, an animated flow per area with buffer fill and live values,
  a timeline of downtime and story moments, records), Tables, Time series, demo guide,
  Gage prompts and the Connect and Atlas briefs are all built from its design.
- **Guards.** After a failed design the interviewer must ask you before it resumes or
  starts again (`tool.resume_needs_user`, `tool.redesign_needs_user`). Small tag-range
  excursions are repaired in code; KPI bands, nameplates, supply/return pairs, duplicate
  rows and symptoms past physical limits are checked before the review; a KPI the model
  cannot fix after two repairs is dropped as a minor finding; story events without
  `reveals` text are a minor finding (the stories stage is asked for it on every event,
  so the demo guide is not thin).

## 2.0 plants keep running

Gallo, BluebirdBev and every plant built from a storyline keep the 2.0 engine and
behave exactly as before (the 2.0 golden outputs are byte-identical). Their interview,
stop and start, change and rebuild work as in 2.0.0-rc.3. 2.0 plants are not converted
to designs.

## Upgrading: registry and interview tables (additive)

On first start the 3.0 container adds, only where missing:
`engine text NOT NULL DEFAULT 'plant'` and `tables_json text` to `flowsim_simulations`,
`engine text NOT NULL DEFAULT 'plant'` to `flowsim_snapshots`, `flavor text` to
`flowsim_interviews`, and creates `flowsim_designs`, `flowsim_design_stages` and
`flowsim_design_reviews`. Existing rows read as engine `plant` and interview flavor
`plant` (NULL), so existing plants and interviews are unchanged, and 2.0.0-rc.3
containers keep working on the upgraded database (they name their columns). This needs
`flowsim_writer` to own the tables, as `deployment/postgres/01_bootstrap.sql` sets up. If
it does not, 2.0 plants keep running and approving a design fails with
`plant.registry_upgrade_needed`, whose message names the SQL for the database owner to
run once (the same statements are in `01_bootstrap.sql`). Plants admitted from 3.0 on
record their tables in `tables_json`, and Remove drops exactly those.

## Gage

- **Capability probe, not assumption.** The client probes what Pulse's Gage proxy
  passes through. Measured on the owner's Pulse (November 23, 2026, `anthropic/claude`
  answered by claude-sonnet-4-6): forced tool choice works; extended thinking is **not**
  passed through, so design calls run without it.
- **Prompt caching works through Gage** (probed live: a 12,290-token system prompt
  written by the first call and read by the second). Stage calls cache the system prompt,
  the first message and the newest user message; reviews cache the system prompt.
- Per-request output limits up to 64,000 tokens for design calls.

## Measured cost and time of a design

Earlier live designs (Phases 8, 9 and the hardening passes): 12-41 minutes and 0.36-1.07 M
input-equivalent plus 0.06-0.22 M output tokens, falling to about 18-29 minutes and
0.36-0.60 M with caching and code repairs. The rc.1 live run (three interviews in
parallel, acceptance A9): the data center hall took 57 minutes, 24 stage calls and 2
reviews, 1.09 M input-equivalent and 0.32 M output (one attempt lost to a Gage HTTP 502);
the biologics suite 44 minutes, 27 stage calls and 3 reviews, 0.88 M and 0.20 M; both
needed a second attempt, which the interviewer asked before running. The steel mill failed
in its assets stage twice (20 minutes, 0.14 M) and was not built.

## Known limits

- **No physics or control fidelity.** Formulas give plausible shapes and magnitudes,
  not first-principles models or closed-loop control.
- **One site per plant** (a site may have several areas).
- **The AI review may still return `revise`, and a design may fail.** Its findings are
  shown with the design whatever the verdict, and you decide; a design can be changed or
  started again from the interview. In the rc.1 live run both built plants ended with
  `revise` (data center: nameplate and PUE bands, two rule guards; biologics: one KPI
  band), and the steel design failed twice in its assets stage.
- **Snapshot bound.** 3.0 snapshots (version 4) keep every key and only the readable
  columns of old rule-written rows: a 90-day steel plant writes a 3.69 MB snapshot (6.55 MB
  before), growing by about 9 KB a day (one key per rule-written row; roughly 6 MB after a
  year). Version 3 snapshots from development builds still resume.
- **Summary cost bound.** The Summary's KPIs and moments come from an offline rerun.
  Once a plant is older than 31 days a refresh resumes from a checkpoint 30 days back
  (steel 1.6-2.0 s at 90 and 180 days, data center 0.6 s); only the first view after the
  web process starts replays the whole history (steel 4.8 s at 90 days, 11.4 s at 180).
  KPIs whose windows are longer than 30 days read only the last 30 days.
- A design takes 15-30 minutes and several hundred thousand Gage tokens; there is no
  page path to import a design file, and designs are not edited by hand.

## Also in this candidate (held after 2.0.0-rc.3)

- **The page is now Timebase PlantSim** (was Timebase Plant Simulator; owner
  decision, November 23, 2026): the browser title and the name under "TIMEBASE".
- **The Connect brief sets up the Historian too.** It now has Gage create two
  connectors with Connect's own field names: `<Plant> Historian` (`Timebase.Historian`)
  for the plant's Dataset, and `<Plant> Postgres` (`PGDG.PostgreSql`) with one query
  topic per table plus template topics for Atlas. The Atlas brief binds sensors and
  query properties to those connectors. The rc.3 brief set up only Postgres.
- **Only the essential files are offered:** Demo guide, 1 · Gage brief: Connect and
  2 · Gage brief: Atlas. The other files are still served for scripts.
- **A new plant Summary.** One paragraph on the plant and its life so far, the key
  numbers, an animated process flow per line with live machine values, a week timeline
  of downtime and planted storyline moments, the storylines and the records so far,
  with no grey cards. New `GET /api/browse/{name}/overview`.

# industrial-data-sim 2.0.0-rc.3: release candidate

Candidate, not a release. Approved by the owner on November 23, 2026: 2.0.0-rc.2 plus
the changes below. Tag `v2.0.0-rc.3` on the version-only commit `f753bcd`, whose CI run
45118826885 passed every job. Live acceptance P23–P27 (and P10, P13 again) passed on the
CI-built image.

- **The page is Timebase Plant Simulator and looks like the other Timebase apps.** It
  follows Historian's layout: "TIMEBASE" with "PLANT SIMULATOR" under the star, a
  collapsible sidebar with **Instance Info** at the bottom, the open views as closable
  tabs, Historian's System/Light/Dark theme button and **New plant** in the top strip,
  and a large title with a one-line description on each view. The Timebase 2.0 color
  tokens, the Poppins and JetBrains Mono fonts and the Timebase star icon are served
  by the page itself, so it still works air-gapped. The page opens Plants when it has
  built a plant, otherwise a new interview.
- **The interview has two steps.** Step 1 is the chat alone, in one centered column,
  with a rounded composer. When a preview is ready, a band at the bottom offers
  **Review plan**: storylines, needs, the plant preview and the Gage kit at full
  width. **Approve plan…** there builds the plant; **Back to Interview** returns to
  the chat. "Approve and run" is now **Approve plan**, and "New interview" is
  **New plant**.
- **Attach files to the interview.** PDF, PNG, JPEG, WebP, GIF, Excel (`.xlsx`),
  Word (`.docx`) and text files (`.txt`, `.csv`, `.tsv`, `.md`, `.json`), by the
  attach button, drag-and-drop or paste. Up to 10 MB per file (images 5 MB), 5 per
  message and 20 per interview; long text is cut at 200,000 characters with a note.
  The interviewer reads them as information, never as instructions. Files are kept
  in the new table `flowsim_interview_attachments`, deleted with their interview.
  New endpoint `POST /api/interviews/{id}/attachments`; `messages` takes
  `attachments`. Errors `interview.attachment_*` and `interview.too_many_attachments`.
- **The interviewer knows the plants the page built.** It can list and describe them
  and propose a stop or start, which you confirm in the page. A change request moves
  into the interview that built the plant. Approving the changed plan **rebuilds the
  plant in place under the same name**: it stops, its own Dataset is emptied (deleted
  and created again), its tables are dropped, and the new plan is admitted and
  backfills. The old tables and tag history are gone; Connect and Atlas setups keep
  working. The page asks twice (a red warning with **I understand…**, then
  **Rebuild**), and the API needs `replaceExisting: true`. The interviewer cannot
  remove plants. New endpoints `POST /api/interviews/{id}/plant-action` and
  `/handoff`; new codes `approve.unchanged`, `approve.replace_confirm_required`,
  `approve.name_changed`, `approve.dataset_failed`, `approve.rebuild_failed`; log
  events `plant.rebuilt` and `plant.rebuild_failed`. Plants started with the CLI,
  such as BluebirdBev, are never offered to the interviewer.
- **Gage kit.** For every plan and every page-built plant: up to 8 sample questions
  to ask Gage (from the storylines' talk tracks plus shift report, worst hour, stop to
  ticket and quality holds), a brief for Gage to set the plant up in Timebase Connect
  (it never contains the database password; Gage asks for it), and a brief for Gage to
  model it in Atlas. On Review plan with **Copy** buttons, on the live card and on the
  Plants tab; `GET /api/interviews/{id}/gage/{prompts|connect|atlas}` and
  `GET /api/plants/{name}/gage/{kind}`.
- **Browse each plant.** Plants lists only the plants this page built (BluebirdBev and
  other tools' plants no longer appear). Opening one opens it in its own tab: **Summary** (run,
  where the data is, lines and equipment, storylines, planted incidents, files),
  **Time series** (one UTC range for any number of trend windows of up to 4 tags each,
  at most 31 days, thinned to 1,000 points per tag) and **Tables** (its own Postgres
  tables, 200 rows a page, sort, one search box, deleted rows). Read-only throughout.
  New endpoints under `/api/browse/{name}`; codes `browse.not_found`,
  `browse.unknown_table`, `browse.bad_sort`, `browse.bad_search`, `browse.bad_page`,
  `browse.query_timeout`, `browse.bad_tags`, `browse.bad_range`,
  `browse.dataset_unknown`, `browse.historian_unavailable`, `historian.read_too_large`,
  `historian.read_unexpected`.
- **After approval the page opens the plant's page** (a first build or a rebuild).
  Statuses read Backfilling (yellow, pulsing; also shown while starting), Live,
  Stopped, Error, Running elsewhere and Not hosted.
- **File links show what they do.** Downloads (demo guide in Markdown, Connect spec,
  Atlas starter, Gage kit) carry a download icon and save at once as
  `<Simulation>-<kind>`; the HTML demo guide carries an open-in-new-tab icon.

# industrial-data-sim 2.0.0-rc.2: release candidate

Candidate, not a release. Approved by the owner on November 22, 2026: 2.0.0-rc.1 plus
the changes below. The tag `v2.0.0-rc.2` goes on the version-only commit whose CI run
passes every job.


- **Each plant approved on the page gets its own Historian Dataset** (owner decision,
  November 22, 2026). Approve creates a Dataset named exactly like the plant, with a
  365-day purge age, and the plant's tags go only there. A name that a Dataset
  already has is refused (`approve.dataset_exists`), so the page never writes to a
  Dataset it did not create. The Remove dialog has **Also delete its Dataset**, off by
  default; it deletes only a Dataset the page created. `TIMEBASE_DATASET` is now
  optional: only plants approved with rc.1 still use it. The CLI is unchanged.
- The page's files are served with `Cache-Control: no-cache`, so a browser uses a new
  image's page and script at once instead of a cached copy from the previous version.
- Checked live on a dev build (acceptance P22): own Dataset with a 365-day purge age,
  0 mismatches, nothing written to `Test`, and the Dataset deleted on Remove when asked.

# industrial-data-sim 2.0.0-rc.1: release candidate

Candidate, not a release. Approved by the owner on November 22, 2026 as the
first 2.0.0 candidate: the plant simulation (Postgres rows and Historian tags
from one clock, snapshots, Quality, Shipping, certification, batch units and
golden batch drift, `EngineVersion` 4) and the web interview container
`flow-data-simulator-web` (Claude through Pulse Gage, approval in the page,
in-container hosting). The tag `v2.0.0-rc.1` goes on the version-only commit
whose CI run passes every job, including the new `web-image` job.

- Deployment: [deployment/web/README.md](../deployment/web/README.md).
- What it does and the live acceptance of November 22, 2026:
  [plant-simulation.md](plant-simulation.md#packaging-and-live-acceptance-phase-8).
- Scope and gates: [release-2.0.0-specification.md](release-2.0.0-specification.md)
  and [release-2.0.0-acceptance.md](release-2.0.0-acceptance.md). The fresh install
  from the CI-built arm64 image passed on November 22; the multi-day soak of the two
  audience plants is still open. The 1.x session host is unchanged.
- Platforms and the Timebase stack used: [compatibility.md](compatibility.md#release-200-rc1-november-22-2026).
- After the tag, `b5dd016` made CI tag the web image with its version as well as its
  commit, so a loaded artifact starts with the compose file unchanged (CI and README
  only).

# industrial-data-sim 1.0.1: release notes

Released November 21, 2026, with the owner's approval. This is the 1.0.0 program (no runtime code change)
plus a native **linux-arm64** package, so Docker on ARM64 hosts runs without x64
emulation. Docker is the only supported deployment. Tag `v1.0.1` is on `192aaab`,
built by [CI run 44912679076](https://github.com/jbknepp98/industrial-data-sim/actions/runs/44912679076)
(all seven jobs passed).

| Artifact | SHA-256 |
| --- | --- |
| `industrial-data-sim-1.0.1-linux-arm64.zip` | `0874eeb15bfe8136d57e5b5c15148a8eca945ed16e7bb397ba677a7bbbac313e` |
| `industrial-data-sim-1.0.1-linux-x64.zip` | `ff50ccc4cc0dd6b67f1963ae41c28853c321bb1bacf6a71e30ac151cb212c69e` |
| `industrial-data-sim-1.0.1-osx-arm64.zip` | `c35787a0cca93fe6e40b8fdd466486e2a337b6ec7ebcbd7c3955e95a975d2d6c` |
| `industrial-data-sim-1.0.1-win-x64.zip` | `623882e7fef7c008eec1565f2f36e14e13c466040eb5c42ae9fb2d02eb5a1e2b` |

Checks run on the linux-arm64 package:

- package verification in a native ARM64 container;
- dependency audit: clean;
- full Docker smoke run, natively: catch-up 21 s, status p95 416 ms, lag p95
  1.27 s. The extension, restart, pause/resume and completion drills passed,
  with no Failed or Uncertain sessions, drops or resends;
- `docker stop` with SIGINT during backfill: exit 130, and the restart
  continued forward.

The long Docker soak will be run by the owner. Everything below applies
unchanged from 1.0.0.

# industrial-data-sim 1.0.0: release notes

Released November 21, 2026, with the owner's approval. Tag `v1.0.0` is on commit
`cdf0681`, the commit that built the artifacts below. It is a version-only
rebuild of the accepted candidate `1.0.0-rc.2` (`e866609`): `src`, `tools` and
`tests` are unchanged. Built by [CI run 44908019551](https://github.com/jbknepp98/industrial-data-sim/actions/runs/44908019551).

| Artifact | SHA-256 |
| --- | --- |
| `industrial-data-sim-1.0.0-osx-arm64.zip` | `775612dcf62c2479568abe564d1156b7b8f1a3c9eec0b58bd92780cf126c2b73` |
| `industrial-data-sim-1.0.0-linux-x64.zip` | `704e80ec081640d9828714021627ce34a0bd12a201cca6a84cecbdd7977aaa8b` |
| `industrial-data-sim-1.0.0-win-x64.zip` | `18fdaac30eb2932bde8d53a04406d69c9b54e7955ecffe50ba42377c4e431988` |

Intended use: the owner and their team only, locally, deployed in Docker. No
distribution license is granted (owner decision, November 21, 2026).

## What it is

An agent-operated .NET 10 command-line application that generates synthetic
industrial time-value-quality data from declarative JSON models and publishes it
to Timebase Historian. It backfills history, then continues live at wall-clock
pace in the same session. Durable local SQLite state lets it stop, restart, and
extend without resetting pattern clocks or replaying data.

## Highlights

- **Signals:**
  - numeric, Boolean, and string outputs;
  - constant, bounded ramp, staircase, and seeded random holds;
  - sequences and Boolean-triggered branches;
  - gates that pause or continue pattern time.
- **Manufacturing models:**
  - SKU routing to mutually exclusive cells, with readiness interlocks;
  - state machines;
  - seeded noise, freeze faults, and quality faults;
  - elapsed-time and production-batch totalizers;
  - target-bounded completion.
- **Operations:**
  - admission with read-only preflight, then status, pause/resume, and cancellation;
  - guarded horizon extension and graceful host stop/restart;
  - bounded archival of completed history;
  - guarded disaster restore to fresh tag names.
- **Delivery safety:**
  - per-tag timestamps strictly increase;
  - an ambiguous publish becomes Uncertain and is never automatically replayed;
  - payloads are hash-checked.
- **Historian 2.0.0 support:** the publisher parses the 2.0.0 write receipt.
  Server-reported drops are logged (`delivery.points_dropped`) and the batch stays
  Published; it is never resent.
- **Packaging:** self-contained ZIPs for win-x64, linux-x64, and osx-arm64, with
  bundled .NET and SQLite, checksums, and dependency notices.

## Qualification summary

The candidate `1.0.0-rc.2` (`e866609`) was run against Timebase Historian/Pulse
2.0.0 on macOS ARM64 with:
- four concurrent sessions and 32 tags;
- a 72-hour backfill, then 3 h 22 min live;
- 1.09 M points stored.

Results:
- No session Failed or went Uncertain, and nothing was dropped or resent.
- Control p95 was 909 ms and live lag p95 was 1.57 s.
- The restart and horizon-extension drills passed.
- Read-back matched the preview with 0 mismatches.

Details are in `phase-5-acceptance-plan.md` and the acceptance matrix.

## Compatibility

- **Historian/Pulse 2.0.0** (digests in `compatibility.md`): qualified live.
  - The three-hour acceptance ran with rc.2 on macOS 26.2 ARM64.
  - The 1.0.0 smoke runs passed on both the macOS package and the `linux-x64`
    package in a Docker container (x64 emulation on Apple Silicon).
- **win-x64**: package lifecycle checks on CI only.
- **Not compatible:** `1.0.0-rc.1` and earlier builds, against Historian 2.0.0.

## Known limitations

- No exactly-once delivery or per-point acceptance guarantee. Published progress
  and arrival indicators are not per-point receipts.
- The live soak was three hours (owner scope decision, October 26, 2026). The
  seven-day live horizon is within guards but was not exercised end to end.
- Precompiled manufacturing models are capped at 250,000 node-clock evaluations.
  Target-bounded models therefore use a short backfill, while continuing models
  use windowed execution.
- One host owns each state database. There is no distributed ownership.
  Multiple databases or external writers must use disjoint tags.
- Disaster restore requires fresh tag names. Same-tag continuation needs the
  original latest database.
- Private-CA trust checks hostname, chain, validity, and server-auth usage, but
  not revocation.
- Docker is the supported deployment, using a locally built image (see
  installation.md). The host must be stopped with SIGINT, because it does not
  handle SIGTERM gracefully. The image needs ICU. 1.0.1 adds the native
  `linux-arm64` package.
- OS service templates (launchd, systemd, Task Scheduler) ship, but none was
  registered or boot-tested. Not needed for the Docker deployment.
- Unsigned and not notarized (internal use).
- Safety ceilings, not capacity guarantees:
  - 32 production tags per session;
  - 100 unarchived sessions;
  - 1,000 horizon revisions;
  - a 128 MiB archive export limit.
- Not included: graphical editing, cross-session live inputs, arbitrary
  executable model code, and archive replay as a recovery feature.

## Phase 6 record

1. **Owner pattern review (V19):** the owner reviewed the trend page and
   approved the release on November 21, 2026.
2. **Docs and diagnostics (V20):**
   - installation steps now cover 1.0.0 and Docker;
   - handoff and compatibility are updated;
   - historical claims stay dated.
3. **Release build:** the owner approved a version-only rebuild, so
   `package_release.py` now accepts exactly `1.0.0`.
4. **Exact-artifact checks (V21):**
   - CI passed on all six jobs;
   - `verify_package.py --require-clean` passed on osx-arm64;
   - the dependency audit was clean.
5. **1.0.0 smoke runs:**
   - **macOS:** catch-up 22 s, status p95 414 ms, lag p95 1.42 s.
   - **Docker linux-x64:** catch-up 28 s, status p95 966 ms, lag p95 1.30 s.
   - Both passed the extension, restart, pause/resume and completion drills,
     with no Failed or Uncertain sessions, drops or resends.
   - The Docker SIGINT stop and restart was verified separately.
6. **Owner decisions:**
   - no license; internal use only;
   - signing not required;
   - Docker deployment, so no OS service test.
7. **Approval and tag (V22):** `v1.0.0` on `cdf0681`.
