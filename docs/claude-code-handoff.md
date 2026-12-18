# Claude Code project handoff

Updated December 18, 2026, for 3.0.0-rc.2 (rc.1 parts from November 23, 2.0 parts from November 22). Owner: Jeff Knepper. Repository:
https://github.com/jbknepp98/industrial-data-sim.git

The repository holds two products. The **plant simulator** (2.0, a release
candidate) is where current work happens; this first part is about it. The
**1.x session simulator** (released as 1.0.1) is unchanged, and the original
1.0 handoff below still governs it.

This document transfers engineering context, not credentials. Never copy secrets
from chat transcripts, env files or logs into code, prompts, logs or documents.

## 3.0.0-rc.2 status (December 18, 2026)

- **Prepared, not deployed, pushed or tagged:** 3.0.0-rc.2 on branch `feature/v3-design-files`
  in the Mini's repository `~/dev/plantsim` (edited from the MacBook mirror `~/dev/plantsim-edit`,
  remote `mini`). Plants are design files written with the user in a Claude session and handed
  to PlantSim through the MCP server (`/mcp`, 16 tools, [plantsim-mcp.md](plantsim-mcp.md)) or
  the design-file HTTP service; stories can recur so demos stay current. The AI interview is
  kept, dormant (owner, December 17, 2026). Scope and gates:
  [release-3.0.0-specification.md](release-3.0.0-specification.md),
  [release-3.0.0-acceptance.md](release-3.0.0-acceptance.md). Plan and per-phase notes:
  [12172026_design-files-mcp-evergreen-stories/](12172026_design-files-mcp-evergreen-stories/plan.md)
  (phases 1-4; the notes record every test run and the 2026-12-18 end-to-end run on the Mini).
- **Commits on the branch** (after rc.1's `afdf6fe`): plan; "Design files 1: recurring
  stories"; "Design files 2: design-file service"; the `signal()` first-sample engine fix;
  "Design files 3: MCP server"; the end-to-end note; "Design files 4a: fixes from the live
  run"; "Design files 4: release notes, specification and acceptance"; the version-only commit
  "3.0.0-rc.2"; the Phase 4 note with the test counts and the image tag.
- **Image:** `flow-data-simulator-web:3.0.0-rc.2-dev-<sha>` is built on the Mini (tag and size
  in the Phase 4 note). It has not been run.
- **Next, each with the owner's approval:**
  1. Deploy on the Mini (phase-4-plan.md, "Image and deployment"): `pg_dump` of
     `flow_data_sim` to `~/plant-simulator/backups/`, change the image in
     `~/plant-simulator/compose.yml`, add `FLOWSIM_READER_SECRET_HINT` to `config/web.env`
     (for example `` `~/plant-simulator/config/postgres.env` (FLOWSIM_READER_PASSWORD) ``),
     recreate `plant-simulator-web` (SIGINT stop), check `/api/health`, the registry upgrade
     and that `/mcp` answers on `jeffs-mac-mini.local:8480`; log it in the Mini project's
     `CHANGELOG.md`. The 8480 page listed no page plants on December 18 (`GET /api/plants`);
     confirm with the owner which plants (SteelWorks?) are expected to resume.
  2. Push the branch, CI on the version commit, tag `v3.0.0-rc.2` (acceptance A13).
  3. **Pilot (Phase 5):** design a new demo with the owner in a session, build it through the
     MCP, build its Connect and Atlas side with their own MCP servers, and watch it stay current
     for several days (acceptance A20). No existing ACME demo is touched.
- **Open from the live run, not blocking:** none beyond the above; its three findings are fixed
  in 4a (plain table names, reader password hint, backfill warning).

## Moved to the Mac Mini (December 16, 2026)

Development moved to the Mac Mini: repository `~/dev/plantsim`, .NET SDK `~/.dotnet`, full
suite 1700 passing there, and the rc.1 web image builds there
(`flow-data-simulator-web:3.0.0-rc.1-dev-a30c13c`). Future live tests run on the Mini against
its own Timebase stack and the `~/plant-simulator` Postgres, so the PlanTest plants of the
MacBook run (still on the MacBook's 8481, not migrated) need to be designed again on the Mini
for the owner's scoring. Gallo and BluebirdBev stay on the MacBook and were not exported.
See `CLAUDE.md` for paths and the Docker Hub keychain workaround.

## 3.0.0-rc.1 status (November 23, 2026; superseded by rc.2 above)

- **Prepared, not pushed or tagged:** 3.0.0-rc.1 on branch `feature/v3-any-plant`
  (worktree `wt-timebase-look`). + New plant has the AI design any plant in five checked
  stages plus a realism review, run by a second engine; 2.0 plants keep the 2.0 engine.
  Scope and gates: [release-3.0.0-specification.md](release-3.0.0-specification.md),
  [release-3.0.0-acceptance.md](release-3.0.0-acceptance.md). Plan and per-phase notes:
  [11232026_any-plant-design-engine/](11232026_any-plant-design-engine/plan.md) (phases
  1-11; the implementation notes record every live run).
- **Waiting for the owner:** realism scores for the live AI-designed plants `PlanTestDC`
  and `PlanTestBio` (left running on the test container `flow-data-simulator-web-test` on
  127.0.0.1:8481; acceptance A12). `PlanTestSteel` failed twice in its assets stage in the
  rc.1 live run and was not built: decide whether to retry it (or fix the findings in the
  phase 11 note first). Then approval to push, CI on the version commit `2d9f646`, the tag
  `v3.0.0-rc.1`, and switching 8480 and the Mini to the rc.1 image. After that, remove the
  PlanTest plants with their Datasets and the test container.
- **Read first for 3.0:** `plan.md` and `phase-11-plan.md` in the plan folder,
  [plant-design-format.md](plant-design-format.md), and the "3.0 …" sections of
  [plant-simulation.md](plant-simulation.md) (engine, runtime, design pipeline, the
  interview and page, views from the design).
- **Architecture (3.0 additions):** `Core/Formula` (formula language), `Core/Design`
  (format, loader, engine, preview, Connect spec), `Runtime/IPlantRuntimeModel` and
  `PlantRuntimeModels` (engine choice by `flowsim_simulations.engine`),
  `Interview/Design` (stages, prompts, pipeline, review, routing, sanity checks, range
  repair), `Interview/DesignStore` (`flowsim_design*`), `Web/PlantBrowser.Design`,
  `Web/DesignInsights`, `Web/DemoGuide.Design`.
- **Contracts added by 3.0:** 2.0 golden outputs byte-identical (`PlantGoldenOutputTests`);
  `DesignEngine.EngineVersion` (4) bumps for any 3.0 output or snapshot layout change and
  `CanResumeFrom` says which older snapshots still resume; no AI at run time and no
  AI-written code; every design step stored.
- **Bounds (Phase 11):** a 90-day steel snapshot is 3.69 MB (version 4); the Summary's
  insight reruns at most 31 days once a plant is older than that.
- **Tests:** see the acceptance matrix (A14) for the count on the version commit;
  Postgres-gated tests need `FLOWSIM_TEST_PG`, live Gage tests `FLOWSIM_TEST_GAGE=1`.
- **Next work after rc.1:** the open rows of the 3.0 acceptance matrix; a page path to
  import a design file; cost (one cached prefix across stages, patch-style repairs).

## 2.0 status (November 23, 2026)

- **Released:** 1.0.1 (tag `v1.0.1` on `192aaab`), the session simulator.
- **Candidate:** 2.0.0-rc.3 (tag `v2.0.0-rc.3` on `f753bcd`, CI run 45118826885):
  rc.2 plus the Timebase Plant Simulator page (Historian layout, two-step
  interview), file uploads, changing a plant by rebuild in place, the Gage kit and
  the plant browser (each plant in its own tab: Summary, Time series, Tables).
  Gates P23–P27 passed on the CI image. rc.2 (tag `v2.0.0-rc.2`) gave each plant
  approved on the page its own 365-day Historian Dataset (see release-notes.md). rc.1
  is tagged `v2.0.0-rc.1` on `a7bceef`
  ([CI run 44999977188](https://github.com/jbknepp98/industrial-data-sim/actions/runs/44999977188)). Release gates and their state:
  [release-2.0.0-acceptance.md](release-2.0.0-acceptance.md).
- **What 2.0 is:** a small simulated plant on one clock, with records in
  Postgres and tags in Historian, built from an interview on a web page in the
  customer's Timebase stack. Claude is reached through Pulse Gage, and only the
  user's **Approve plan** click starts a plant. See
  [release-2.0.0-specification.md](release-2.0.0-specification.md).
- **Tests:** 1,164 .NET tests, all passing, in Release with `FLOWSIM_TEST_PG`
  set. Without it, the Postgres integration tests are skipped.
- **Running on the owner's Mac** (Docker Desktop, Timebase 2.0.0 stack on the
  network `timebase-2-0-beta_default`):
  - `flow-data-sim-pg` (Postgres 16, database `flow_data_sim`, published on
    `127.0.0.1:5435`);
  - `bluebirdbev-plant`, image `flow-data-simulator:2.0.0-dev` (a local build,
    not a release), running the BluebirdBev plant into the `Test` Dataset
    (7-day purge age);
  - `flow-data-simulator-web` on `127.0.0.1:8480`, image
    `flow-data-simulator-web:2.0.0-rc.3` (the CI-built image), hosting the
    page-built plant Gallo (real: never remove or rebuild it). BluebirdBev is
    not listed on the page and is never touched.

## Suggested first message to Claude Code (2.0)

> Read CLAUDE.md, AGENTS.md and docs/claude-code-handoff.md, then the 2.0
> release specification and acceptance matrix. Check the repository status, the
> running containers (read-only) and the latest CI run before changing anything.
> Summarize the open acceptance gates and propose the next one. Do not touch
> `bluebirdbev-plant` or another simulation's tables, do not change Pulse
> settings, and use simulation names starting with `PlanTest` for live checks.
> Work incrementally, test your changes, keep errors useful, and update the
> documentation as you go.

## Read in this order (2.0)

1. AGENTS.md and this handoff.
2. [release-2.0.0-specification.md](release-2.0.0-specification.md) and
   [release-2.0.0-acceptance.md](release-2.0.0-acceptance.md): scope,
   invariants and gates.
3. [plant-simulation.md](plant-simulation.md): how every part works, with the
   live checks recorded where they were made.
   [design-plant-simulation.md](design-plant-simulation.md): the owner's
   decisions (four rounds) and their reasons.
4. [deployment/web/README.md](../deployment/web/README.md) (install),
   [compatibility.md](compatibility.md) and [release-notes.md](release-notes.md).
5. `docs/kb/README.md`, on the owner's machine only (git ignores `docs/kb`):
   the customer-facing articles for the Timebase docs and the rules they follow.
   Never commit or push them.
6. [11212026_interview-front-end/plan.md](11212026_interview-front-end/plan.md):
   the eight-phase plan that built the web interview, all phases done. History
   of how 2.0 was built, not current instructions.
7. The 1.x documents in the reading list further down, only when working on the
   session simulator.

## Architecture (2.0)

| Area | Starting points | Responsibility |
| --- | --- | --- |
| Plant engine | `src/IndustrialDataSim.Core/Plant` (`PlantEngine`, `PlantModelLoader`, `PlantStorylines`) | Deterministic plant, validation, storyline composition. No I/O, no LLM |
| Plant runtime | `src/IndustrialDataSim.Runtime` (`PlantStore`, `PlantHost`, `HistorianClient`, `GageClient`) | Postgres registry, rows and snapshots; delivery cycles; Historian writes; Pulse Gage proxy |
| Interview | `src/IndustrialDataSim.Interview` (`InterviewSession`, `InterviewTools`, `PostgresInterviewStore`) | Tool loop over Gage, stored in Postgres |
| Web | `src/IndustrialDataSim.Web` (`WebApp`, `PlantHostingService`, `DemoGuide`, `wwwroot`) | Page, API, approval, in-container hosting, downloads |
| CLI | `src/IndustrialDataSim.Cli/PlantCommands.cs` | `plant …` commands |
| Library | `examples/storylines` (`storylines.json`, `bases/`, `interview.md`, `demo-guide.md`) | Storylines, base plants, interview script, demo guide template |
| Preview | `tools/plant-preview` | Shared preview renderer (page and CLI) |
| Deployment | `deployment/web`, `deployment/postgres/01_bootstrap.sql` | Image, compose, env examples, bootstrap |
| Skill | `skills/flow-data-simulator` (installed copy in `~/.claude/skills`) | Claude Code route to the engine; keep the installed copy in sync |
| Tests | `tests/IndustrialDataSim.Tests` (`Plant*`, `Interview*`, `Gage*`, `Web*`) | Engine, store, interview, Gage client and web tests |

## Contracts that must not break (2.0)

The release specification lists them in full. In short: rows exactly once;
stored history never changes (bump `EngineVersion` for any output change; the
golden hashes in `PlantSnapshotTests` will tell you); tags equal the engine; a
simulation touches only its own tables; one host per simulation; approval is
the user's click; no model key in the simulator; no secrets in any output; TLS
verification stays on.

## Build and test (2.0)

```sh
dotnet build IndustrialDataSim.slnx --configuration Release
FLOWSIM_TEST_PG='<writer connection string>' dotnet test IndustrialDataSim.slnx --configuration Release
docker build -f deployment/web/Dockerfile -t flow-data-simulator-web:2.0.0-dev .
```

On the owner's Mac use `.tools/dotnet/dotnet` (SDK 10.0.401); zsh does not
split words in variables, so pass arguments directly. Keep the writer
connection string in a private env file and never print it. CI
(`.github/workflows/verify.yml`) builds and saves the web image for both
architectures; `docker load` the `web-image-<rid>` artifact to use it.

## Rules for live checks

- Confirm the run with the owner first. Use simulation names starting with
  `PlanTest`, and remove them afterwards from the page or with `plant remove`.
- Never touch `bluebirdbev-plant`, its tables or its image tag. Never retag
  `flow-data-simulator:2.0.0-dev`.
- Do not change Pulse settings (clients, policies, Gage providers) without
  asking.
- Verify by comparing Historian and Postgres with `plant preview` at the stored
  anchor; the method is in the acceptance matrix under "Evidence records".
  Historian keeps a removed plant's tags until the purge age, so a rebuilt plant
  needs a new name.

## Next work: to 2.0.0

1. The open and partial gates in the acceptance matrix: a multi-day soak of the
   two audience plants on the rc.1 image (P17); live kill, crash and sleep drills
   (P03, P05, P06); the Gage and Atlas demo-guide steps (P12).
2. The remaining documentation: further KB articles (local only; list in `docs/kb/README.md`),
   and reorganizing `plant-simulation.md` as a user guide rather than a build log.
3. Owner approval of a bare `2.0.0` in `scripts/package_release.py`, then the
   version-only commit, CI, and the tag.

Known limits carried into 2.0: the page has no login; the beverage prompt
without a syrup mention ranks storyline 6 over 5b; late orders in storyline 1
are not causally tied to jams; the chemicals base has no Quality area, so
quality holds are not modeled there; no prompt caching.

## 1.0 transfer (October 21, 2026)

The rest of this document is the original 1.0 handoff, kept as written. It
still governs the 1.x session simulator. Its "Status at transfer" and "Next
work" are history; 1.0.1 has since been released.

Prepared October 21, 2026 (America/New_York). Owner: Jeff Knepper. Collaborators
mentioned in prior demonstrations: Vaughan and Lenny. Project name:
**timebase-historian-data-sim**. The transfer's top-level inventory describes the
exact files included and excluded.

### Suggested first message to Claude Code

> Read CLAUDE.md, AGENTS.md and docs/claude-code-handoff.md. Inspect the repository
> status and release acceptance matrix before changing anything. We have finished
> the Phase 4 candidate packaging work, but have not completed live release
> acceptance or released v1.0.0. Summarize current state and propose the exact
> Phase 5 acceptance run, preserving all ordering, recovery and credential rules.
> Do not launch old demos, migrate their databases, install services or publish
> until we agree on the current deployment and test run. Work incrementally;
> test your changes, keep errors useful, and update documentation as you go.

### Status at transfer

Baseline source HEAD before handoff documents: `60e9409` on `main`, pushed to
origin. It records Phase 4 qualification. The archive includes the current working
files and a separate Git bundle; consult its manifest for the actual handoff HEAD.
Do not confuse the source tree's commit, candidate product version, model schema,
generator identity, database schema, or archive format.

- Implemented/qualified release phases: 1 scope; 2 bounded execution/capacity;
  3 recovery/retention; 4 self-contained packaging and compatibility baseline.
- Released version: **1.0.1** (tag `v1.0.1` on `192aaab`): the 1.0.0 program plus a
  native `linux-arm64` package. The owner deploys only in Docker. `v1.0.0` (`cdf0681`)
  was a version-only rebuild of the accepted `1.0.0-rc.2`; rc.1 is incompatible
  with Historian 2.0.0.
- SQLite schema: **10**. Archive export format: **3**. Evidence-only snapshot
  schema marker: **1000008**, deliberately not runnable.
- Last fully qualified implementation: `afb669d`.
  [All six CI jobs](https://github.com/jbknepp98/industrial-data-sim/actions/runs/39325253000)
  passed native package and regression checks on Linux x64, macOS ARM64 and
  Windows x64: **872 .NET tests and 36 Python tests per OS** plus independent
  pattern/schema/host/capacity checks.
- `60e9409` is the documentation follow-up to that implementation. The above
  counts are recorded evidence, not a claim that tests were rerun on October 21.
- The exact clean CI macOS package was downloaded and tested on the local Mac.
  It bundles .NET 10.0.13; an earlier local package bundled 10.0.12. Inspect each
  package manifest/runtimeconfig rather than assuming every build is identical.
- Phase 3 implementation `5818203` passed three-platform CI:
  https://github.com/jbknepp98/industrial-data-sim/actions/runs/39316708960
- No service was installed and no Historian samples were written during Phase 4.
  Transfer preparation likewise does not start or change the deployment.

### Product requirements and the owner's working style

This is an agent-authored industrial data simulator, not a UI/model-editor product.
Models are declarative JSON; no human-written executable simulation scripts are
required. Human readability nevertheless matters: understandable names, focused
methods, comments explaining invariants and recovery choices, not clever code.
Jeff expects slow, independent, checked increments and thorough documentation.
Errors must explain what failed, identify a stable code and structured location,
and give useful troubleshooting/correction steps without leaking private data.
Read AGENTS.md; it is the authoritative development-process document.

Multiple simultaneous sessions are required. Each session targets exactly one
Dataset. Sessions may share a Dataset only with disjoint output tags. Ownership
is enforced within one state database; it is not a distributed reservation system.
Different databases and outside writers must be assigned disjoint tags operationally.
Avoid Dataset special characters other than hyphen, underscore and space; use the
implemented validator as the exact accepted naming contract.

Capabilities include constants, bounded ramps, staircases, randomized holds,
sequences with randomized durations, optional noise/faults, Boolean gates and
conditional manufacturing models. Numeric, Boolean and string tags are supported.
A string SKU routes production to exactly one of two downstream packaging cells.
Groups may depend on other signals/states; readiness can delay a sequence.
A gate closing suppresses output and either pauses the pattern clock or lets it
continue without buffering/sending its suppressed samples. Opening the gate must
follow the configured time policy, not silently restart the pattern.

Totalizers can integrate elapsed-time rates OR randomized production increments
until a production target is reached. A simulated production batch is different
from an HTTP transport batch. Do not reintroduce the earlier incorrect blanket
rule that all accumulation must depend only on elapsed time.

### Nonnegotiable delivery and recovery contracts

1. Emit strictly increasing timestamps per tag, including across batches/restarts.
   Even if a server accepts older values in some circumstances, this simulator
   must not rely on historical insert, replacement or silent timestamp shifting.
2. Historian ignores duplicate timestamps per tag: first value wins, even if a
   later value or quality differs. Do not infer safe retries from this behavior.
3. Publishing is blind. HTTP completion is **Published**, not a per-point receipt.
   Current-value arrival/change observations are indicators; human pattern review
   is separate evidence. Counts, missing repeated samples and read-back gaps do
   not prove failed delivery and never authorize a replay.
4. Persist exact pending payload and generation checkpoint transactionally. Do
   not reroll randomness, reset clocks/totalizers or repeat production events.
5. Interrupted Sending becomes Uncertain on ordinary startup. Preserve payloads,
   ownership and evidence. No automatic POST replay, force-ack or reinterpretation
   of uncertainty as Pending. Read-only auth refresh is separately bounded.
6. Normal restart uses the newest original database and keeps tag/process identity.
   Older backups may omit later successful sends even if they show Pending.
   Guarded disaster restore permanently quarantines all restored sessions;
   fresh work requires its generated `Recovered.<uuid>.` tag prefix. Same-tag
   disaster continuation is outside v1. This is the conservative engineering
   default documented during Phase 3, not an assertion of a new server guarantee.
7. Completed-history segments may be archived in bounded portions while preserving
   model state, progress and tag ownership. Unresolved work cannot be pruned to
   meet a budget. Audit-history rollover is not a new session or a reset totalizer.
8. TLS hostname/chain validation stays enabled. Keep credentials out of model
   JSON, SQLite, CLI arguments, operational logs and public Git history.

### Architecture and where to look

| Area | Starting points | Responsibility |
| --- | --- | --- |
| Configuration/model validation | src/IndustrialDataSim.Core/Configuration and Validation; schemas; examples | Typed, bounded input contracts and diagnostics |
| Pattern generation | src/IndustrialDataSim.Core/Simulation | Deterministic TVQ streams and windows |
| Manufacturing/process logic | Core manufacturing files; docs/manufacturing-process.md | Conditions, dependencies, states, noise/faults, accumulation, windowed checkpoints |
| Durable state | src/IndustrialDataSim.Runtime/DurableRuntime*.cs; Schema.cs | Lifecycle, ownership, queues, transactions, cursors, migration |
| Production transport | HistorianClient.cs; HistorianConnection.cs; ProductionDelivery.cs | OAuth/TLS, preflight, publish, observations, no unsafe retries |
| Scheduling | ProductionWorker.cs; ProductionFollower.cs; CLI ContinuousSimulationHost.cs | Fair bounded turns, backfill-to-live pacing, local controls |
| Recovery and archival | StateBackup*.cs; DurableRuntime.Quarantine.cs; DurableRuntime.Archive*.cs; ArchiveStorage.cs | Guarded evidence, fresh-tag recovery, durable export/pruning |
| CLI | src/IndustrialDataSim.Cli | Validation, session/fake host, production commands, bounded JSON/IPC |
| Tests | tests/IndustrialDataSim.Tests; tests/IndustrialDataSim.CrashProbe | Unit/integration contracts and actual killed-process drills |
| Capacity/preview tools | tools/IndustrialDataSim.CapacityProbe; tools/IndustrialDataSim.DemoPreview | Synthetic throughput/history and independent previews |
| Verification/operations | scripts | Python oracles, live test helpers, supervisor, package assembly/checks |
| Deployment | deployment; docs/installation.md | Reviewed templates; no automatic service installation |

Simulation-only commands (`session`, `host`, `live`) use fake transport. Production
commands (`production`, `production-host`, `production-live`) can authenticate and
write real data. Help/argument validation is not permission to run an arbitrary
production mutation. A host owns its state; controls use same-user local IPC.
Use the same account and exact canonical database path. A stop reply accepts the
request; wait for process exit before reopening the database directly.

### Read documentation in this order

1. AGENTS.md and this handoff.
2. docs/release-1.0.0-specification.md and release-1.0.0-acceptance.md: current scope
   and explicit release gates. These supersede the original implementation plan's
   sequencing. Older docs named "phase 1" may refer to the original project phase.
3. docs/phase-4-qualification.md, installation.md, compatibility.md,
   phase-4-security.md: latest package evidence and remaining limits.
4. docs/state-backup-recovery.md, delivery-recovery.md, audit-archival.md:
   restart versus disaster restore, blind publishing and retention.
5. docs/phase-2-qualification.md and phase-3-qualification.md: measured workload,
   CPU/storage assumptions, crash/upgrade drills and history bounds.
6. docs/verification.md and resume-development.md: reproduction and chronology.
   Treat dated historical entries as history, not current deployment status.
7. docs/timebase-api-findings.md, production-delivery-v1.md, production-host.md,
   continuous-host.md, runtime-logging.md, and the pattern-specific contracts.

### Build and test from a fresh checkout

Requires .NET 10 SDK (global.json permits latest stable feature band), Python 3.12
for the documented tooling, and network/package access on initial restore.

```sh
dotnet restore IndustrialDataSim.slnx
dotnet build IndustrialDataSim.slnx --configuration Release --no-restore --disable-build-servers
dotnet test IndustrialDataSim.slnx --configuration Release --no-build --no-restore
python3 -m venv .tools/schema-check
.tools/schema-check/bin/python -m pip install -r scripts/requirements.txt
.tools/schema-check/bin/python -m unittest discover -s scripts -p 'test_*.py'
.tools/schema-check/bin/python scripts/verify_offline.py
.tools/schema-check/bin/python -O scripts/verify_host.py
```

On Windows use the venv's Scripts/python.exe path. Do not assume copied venvs,
obj/bin outputs or the bundled local SDK are portable to another OS/CPU. Restore
and rebuild there. No Node frontend/build is involved.

The Mac's local `.tools/dotnet/dotnet` is SDK 10.0.401. The normal launcher stalled
once during Phase 3; root cause was not established. A direct MSBuild invocation
worked with DOTNET_ROOT, DOTNET_HOST_PATH and DOTNET_CLI_HOME pointing to the local
SDK/config, NUGET_PACKAGES to the local cache, and TMPDIR=/tmp:

```text
.tools/dotnet/dotnet .tools/dotnet/sdk/10.0.401/MSBuild.dll IndustrialDataSim.slnx /t:Build,VSTest /p:Configuration=Release /p:UseSharedCompilation=false /m:1 /nr:false /v:minimal
```

This is a documented fallback, not a reason to change production code or suppress
failures. Clean CI used ordinary build/test commands successfully.

For packaging, use a new ignored output directory each time:

```sh
python3 scripts/package_release.py --rid osx-arm64 --output .tools/new-candidate
python3 scripts/verify_package.py .tools/new-candidate/industrial-data-sim-1.0.0-rc.2-osx-arm64.zip --require-clean
python3 scripts/verify_deployment_templates.py .tools/new-candidate/industrial-data-sim-1.0.0-rc.2-osx-arm64
```

Other qualified RIDs: linux-x64, win-x64. Packages include .NET; direct execution
needs neither SDK nor Python. Optional Python supervisor requires Python and only
its standard library. CI manifests identify exact source commit/dirty state and
runtime versions; a dirty developer package is not release evidence. ZIPs are not
code-signed/notarized. GitHub artifacts have 14-day retention; preserve exact
candidate ZIP/checksum/audit evidence locally before that expires.

### Current stack and private configuration

The user supplied a Docker Desktop screenshot October 19. Read-only Docker
inspection confirmed Historian and Pulse `2.0-gc1`, both Linux ARM64; exact image
digests are in docs/compatibility.md. A verified-TLS Python probe authenticated and
confirmed Test Dataset API shape with seven-day purge-age retention. It wrote no
samples. These observations are dated evidence, not a claim the stack is unchanged
on the day Claude Code first runs.

Local endpoint history: Historian https://localhost:4512, Pulse typically
https://localhost:4542. Read the private environment on the actual machine; do
not blindly hardcode these origins or assume Docker-internal names resolve from
another machine. A certificate must match the name used by the client.

`.env.example` lists setting names, not values. `.env` and certs are ignored.
Secrets were rotated during stack upgrades; do not reuse values from chat history.
If the transfer omits them, obtain current credentials and trusted root certificates
separately. Read-only probing: `scripts/probe_compatibility.py --environment-file
<private-file>`. Never print the private file to an agent transcript.

Do not change retention just to make a test pass. Record backfill evidence promptly
because seven-day retention can remove early history during the planned live soak.

### Local-only evidence and old demos

The transfer inventory distinguishes source, downloaded candidate artifacts,
local build/tool caches, runtime files and excluded sensitive material. Local
runtime files are preserved evidence, not an instruction to launch them. The
archive is not a guarded StateBackup snapshot and does not confer safe replay.

Notable local paths (if present in the transfer):

- `.tools/phase4-ci-macos/`: exact `afb669d` macOS ZIP, receipt and audit JSON.
- `.tools/phase3-final-tests.log`, phase3-history-load.json,
  phase3-legacy-upgrade.json: local 872-test, 40,000-batch retention and real old-CLI
  schema-8-to-10 upgrade/rejection evidence. Sanitized summaries are versioned.
- `.tools/phase3-legacy/`: old CLI drill build, not the current product.
- `.tools/phase4-package-local*`: intermediate dirty developer packages, including
  incomplete/failed attempts. Do not promote them over the clean CI artifact.
- `.tools/packaging-demo-20261002T1832-a16929/` and its speeds subdirectory:
  historical demo databases/launch material, originally schema 6 with old binaries
  and a finite horizon that expired October 9. No current running-state assertion
  is made. Never open them with schema-10 runtime for casual inspection.
- Other dated `.tools/*smoke*`, manufacturing qualification folders, previews,
  logs and audit exports: historical investigations, not current approval to write.

Transfer preparation found no matching simulator/supervisor processes through a
read-only process inspection. That is a point-in-time check, not a database
consistency guarantee or server delivery receipt. Preserve WAL/SHM companions
with databases. Do not merge transferred state with another copy that has advanced.

### Next work: Phase 5, then Phase 6

Status, November 21, 2026: all steps are done. **v1.0.1 is released** (tag on
`192aaab`; v1.0.0 on `cdf0681`; see release-notes.md). It is deployed in Docker for the owner's
team; see the Docker section of installation.md.

1. Confirm current stack identity, credentials/TLS trust, Dataset retention,
   available disk and the chosen deployment machine/account/startup owner.
   Inspect the acceptance matrix; do not restart an old demo as the RC run.
2. Select/freeze an exact candidate and preserve its source commit, ZIP/hash,
   dependency audit, manifest, model JSON/seeds and host configuration. Prepare
   four concurrent sessions / 32 tags; at least two share a Dataset using disjoint
   fresh tags. Include simple signals, gated sequences, two-cell SKU routing and
   a target-bounded production model. Match the release workload specification.
3. Review previews and independently check pattern/order/route/interlock behavior.
   Prepare 72-hour historical ranges and a continuing live horizon using windowed
   manufacturing execution; do not just raise precompiled-model limits.
4. With the user, authorize the exact live run and test Dataset/fresh namespace.
   Backfill and transition seamlessly into three hours of real time (owner scope
   decision October 26, 2026; originally seven days) without
   re-admission, reset clocks or new random seeds. Target-bounded models may finish.
5. Record arrivals/changes separately from Published progress. Measure queue,
   memory/disk, per-session fairness, backlog drain, control latency and published
   timestamp lag (healthy p95 targets: 5 seconds control, 10 seconds live lag).
   Keep healthy outliers in the data; label fault/maintenance windows separately.
6. Exercise actual deployment startup ownership, graceful restart, extension and
   safe history maintenance. Do not replay Uncertain writes or reinterpret missing
   repeated samples as failed delivery. Preserve exact state and review failures.
7. Obtain human pattern review. Elapsed wall time, point counts and a running host
   do not establish that the intended manufacturing behavior is correct.
8. Phase 6: final code/docs/security audit, exact-candidate CI/artifact verification,
   release notes/limitations, owner approval, then immutable v1.0.0 tag/artifacts.
   A behavior-changing repair invalidates affected soak evidence; rerun it.

### Limits and decisions still open

- v1.0.0 released November 21, 2026 with owner approval. The three-hour live soak
  (reduced from seven days, October 26) passed with rc.2. Future changes need a
  new version and the affected acceptance repeated.
- OS startup templates were parsed and package lifecycles tested, but no actual
  service registration/boot test was performed on the user's deployment machine.
- No project distribution license selected by owner; public GitHub visibility is
  not a downstream license grant. Third-party notices are bundled separately.
- Private-CA trust currently validates hostname/chain/validity/server auth but does
  not check revocation. Document operational trust rotation; do not claim more.
- Signing/notarization and organizational trust expectations remain release review.
- No same-tag disaster restore, distributed ownership, cross-session live input
  subscriptions, arbitrary executable model code or unrestricted model nesting.
- Finite horizons and guarded extensions; 1,000 revision limit, 100 unarchived
  sessions, 32 production tags/session, 128 MiB archive export limit. Safety
  ceilings are not general capacity guarantees. Reference planning allowance is
  10 GiB available storage, increased for archives/backups/larger workloads.
- No credentials/private configuration should be committed or included in a public
  handoff. Review the transfer manifest's exclusions before declaring migration
  complete; obtain omitted secrets through an appropriate private channel.
