# Compatibility record

## Release 3.0.0-rc.2 (prepared December 18, 2026; not yet deployed, pushed or tagged)

Candidate, not a release: design files, the design-file service, the MCP server and recurring
stories on top of 3.0.0-rc.1 (see release notes). Same base image (Debian 13 trixie-slim, .NET 10
self-contained, user `datasim`, SIGINT stop), Timebase stack and Postgres layout as rc.1.

| Item | 3.0.0-rc.2 |
| --- | --- |
| 2.0 plants | Unchanged: engine `plant` (2.0 `EngineVersion` 4); golden outputs byte-identical |
| 3.0 plants | Engine `design`, `DesignEngine.EngineVersion` 4 (unchanged). Snapshots of version 3 and 4 resume: rc.2 adds only optional fields (`Occurrence` on queued events and armed holds, `StoryOccurrence` on open failure records), absent fields read as a one-time story. The design key appends `recur` only for recurring stories, so keys of existing designs are unchanged |
| Design format | `kind` `plant-design`, `schemaVersion` 1; new optional `recur` on stories, ranged event parameters in recurring stories, up to 12 stories when any recurs. Every rc.1 design loads unchanged |
| Engine output | Unchanged at anchors on every tag's sample grid; at other anchors `signal()` now reads a tag's first sample before it has one, where rc.1 reported `design.formula.runtime` |
| Postgres | No change from rc.1 (rc.1's additive columns and design tables, applied on first start when the writer owns the tables). A design-file build stores a file interview (`flowsim_interviews`, flavor `design`, needs `{"source": "file"}`) and its design versions in `flowsim_designs` |
| New HTTP endpoints | `POST /api/design-files/validate`, `POST /api/design-files/preview`, `POST /api/design-files/integration-spec`, `POST /api/design-files`, `PUT /api/design-files/{name}`, `GET /api/design-files`, `GET /api/design-files/{name}`, `GET /api/design-files/{name}/stories`, `GET /api/design-files/{name}/integration-spec`. Bodies up to 2 MiB on these routes, 64 KiB elsewhere as before. `DELETE /api/plants/{name}` keeps its codes and answers. `GET /api/browse/{name}/tables/{table}/rows` also accepts the table name without the plant's prefix |
| MCP | `/mcp`, Streamable HTTP, stateless; `ModelContextProtocol.AspNetCore` 2.4.0 (Apache-2.0) with `ModelContextProtocol`/`.Core` 2.4.0 and `Microsoft.Extensions.AI.Abstractions` 10.11.0 (MIT), notices in `third-party/` and in the image at `/opt/datasim/notices`. 16 tools ([plantsim-mcp.md](plantsim-mcp.md)). Origin checked on every method of `/mcp`; requests up to 2 MiB + 64 KiB |
| Environment | New optional `FLOWSIM_READER_SECRET_HINT` (web container and CLI `plant connect-spec`): where Connect specs say the reader password is kept. Without it the specs use neutral wording instead of rc.1's `~/flow-data-simulator/config/postgres.env` |
| Spec output | The Connect spec's password entry and the 2.0 demo guide template changed wording (no path); nothing else in the 2.0 or 3.0 specs changed |
| Design-file preview | Findings gain an optional `code`; set only on the service's own minor finding `design.story.no_occurrence_in_backfill` |

| Architecture | Evidence |
| --- | --- |
| linux-arm64 | Local image built on the Mac Mini (Apple Silicon, Docker Desktop) from `deployment/web/Dockerfile` at the version commit: see acceptance A23. Not run: the switch of `~/plant-simulator` waits for the owner. The Phase 3 code ran live on the Mini as `flow-data-simulator-web:3.0.0-rc.1-dev-40c4809` (test container on 8481, acceptance A19). The CI image comes after the owner approves the push. |
| linux-x64 | CI build and smoke only, after the push. |

## Release 3.0.0-rc.1 (prepared November 23, 2026; never pushed or tagged, superseded by rc.2)

Candidate, not a release: AI-designed plants on a second engine, plus the changes held
after 2.0.0-rc.3 (see release notes). Same base image (Debian 13 trixie-slim, .NET 10
self-contained, user `datasim`, SIGINT stop), Timebase stack and Postgres as 2.0.0-rc.3.

| Item | 3.0.0-rc.1 |
| --- | --- |
| 2.0 plants | Unchanged: engine `plant` (2.0 `EngineVersion` 4); golden outputs byte-identical |
| 3.0 plants | Engine `design`, `DesignEngine.EngineVersion` 4; resumes from snapshot versions 3 and 4, replays from the start otherwise |
| Design format | `kind` `plant-design`, `schemaVersion` 1 |
| Postgres (additive, applied on first start when the writer owns the tables) | `flowsim_simulations.engine`, `.tables_json`; `flowsim_snapshots.engine`; `flowsim_interviews.flavor`; new `flowsim_designs`, `flowsim_design_stages`, `flowsim_design_reviews`. Older containers keep working on the upgraded database |
| Gage (owner's Pulse, `anthropic/claude` = claude-sonnet-4-6) | Forced tool choice: yes. Extended thinking: not passed through (probed; calls run without it). Prompt caching: passed through (probed) |

| Architecture | Evidence |
| --- | --- |
| linux-arm64 | Local dev image built from `deployment/web/Dockerfile` at the version commit (`flow-data-simulator-web:3.0.0-rc.1-dev-<sha>`) and run as a test container on 127.0.0.1:8481 on Docker Desktop on Apple Silicon against the stack below for the three live designs (acceptance A9-A12). The CI-built image comes after the owner approves the push. |
| linux-x64 | CI build and smoke only, after the push. |

## 3.0 development, Phase 6: runtime integration (November 23, 2026)

Branch `feature/v3-any-plant`; recorded during development, now part of 3.0.0-rc.1.

- **Registry schema.** `flowsim_simulations` gains `engine text NOT NULL DEFAULT 'plant'`
  and `tables_json text`; `flowsim_snapshots` gains `engine text NOT NULL DEFAULT 'plant'`.
  New databases get them from `deployment/postgres/01_bootstrap.sql`; an existing database
  gets them on the simulator's first use (`ALTER TABLE … ADD COLUMN IF NOT EXISTS`, only
  when missing) when `flowsim_writer` owns the tables. Adding a column with a constant
  default is catalog-only in Postgres 11 and later, and 2.0.0-rc.3 and older name their
  columns in every statement, so older containers keep working on an upgraded database
  and their new plants read as engine `plant`. If the writer does not own the tables, the
  simulator keeps 2.0 plants on the old columns and refuses 3.0 designs with
  `plant.registry_upgrade_needed`, which names the SQL for the owner. On the owner's
  `flow_data_sim` (November 23, 2026) the writer owns the registry; the columns were in
  place after the Phase 6 Postgres tests ran there (the first `PlantStore` use adds them).
- **Engine choice.** A plant runs on the engine its registry row names (`plant` = 2.0,
  `design` = 3.0); the stored JSON's `kind` must agree. Every plant registered before 3.0
  (Gallo, BluebirdBev) reads as `plant` and runs unchanged.
- **Removal.** Plants admitted from now on record their tables; `plant remove` drops
  exactly those. Plants admitted earlier drop the 2.0 tables with their prefix, as before.
- **Snapshots** are keyed by engine as well as engine version, so the 2.0 (version 4) and
  3.0 (version 3 then; version 4 since 3.0.0-rc.1, which still resumes version 3) engines
  never resume from each other's state.
- **CLI.** `plant design validate|preview|build`; `plant sync|status|run|remove` work for
  either engine and `plant status` reports the engine.

## Release 2.0.0-rc.3 (November 23, 2026)

Candidate, not a release: rc.2 plus the Timebase Plant Simulator page, file uploads,
rebuild in place, the Gage kit and the plant browser (see release notes). Same base
image, .NET runtime and Timebase stack as rc.1 below.

| Architecture | Evidence |
| --- | --- |
| linux-arm64 | Built natively on the CI `ubuntu-24.04-arm` runner (run 45118826885 on `f753bcd`, every job passed). The artifact's SHA-256 matched its `SHA256SUMS`; the loaded image `sha256:4cb121a5a186…` carries `flow-data-simulator-web:2.0.0-rc.3` and `:f753bcd4ee61…`. Live acceptance P10, P13 and P23–P27 ran on that exact image in the test container on 127.0.0.1:8481 on Docker Desktop on Apple Silicon against the stack below. **Primary target.** |
| linux-x64 | Built natively on the CI `ubuntu-24.04` runner and smoke-tested there (same run). No live run against a Timebase stack. |

## Release 2.0.0-rc.1 (November 22, 2026)

Candidate, not a release. It adds the plant simulator and the web container
`flow-data-simulator-web`; the 1.x session simulator is unchanged, and its records
below still apply. Gates are in [release-2.0.0-acceptance.md](release-2.0.0-acceptance.md).

**Web image** (`deployment/web/Dockerfile`; Docker only, so it has no macOS or Windows
build). Debian 13 (trixie-slim) base, .NET 10.0.15 self-contained, user `datasim`
(uid 10001), stop signal SIGINT.

| Architecture | Evidence |
| --- | --- |
| linux-arm64 | Built natively on the CI `ubuntu-24.04-arm` runner (run 44999977188) and smoke-tested there against a throwaway Postgres. That exact image (`sha256:928099b62656…`, artifact SHA-256 `293bb971…`) passed the fresh-install drill on Docker Desktop on Apple Silicon against the stack below. Phase 8 live acceptance ran on a local build of the same source. **Primary target.** |
| linux-x64 | Built natively on the CI `ubuntu-24.04` runner and smoke-tested there (artifact SHA-256 `0019b5ab…`). No live run against a Timebase stack. |

**CLI packages** `industrial-data-sim-2.0.0-rc.1-<rid>.zip` for linux-arm64, linux-x64,
osx-arm64 and win-x64: CI package checks and dependency audits passed (run 44999977188).
The `plant` commands were exercised live only inside the Docker images.

**Stack used for the 2.0 live checks** (Docker Desktop, Apple Silicon, all arm64; the
web container on the stack network `timebase-2-0-beta_default`):

| Component | Image | Image ID |
| --- | --- | --- |
| Pulse | `timebase/pulse:2.0.0` | `sha256:e96725f3af8a…` |
| Historian | `timebase/historian:2.0.0` | `sha256:a16b8e33604312…` |
| Explorer | `timebase/explorer:2.0.0` | `sha256:90430dd242c5…` |
| Connect | `timebase/connect:2.0.0` | `sha256:6aa6ab2c6fd3…` |
| Atlas | `timebase/atlas:2.0.0` | `sha256:29528066a9b3…` |
| Postgres (`flow-data-sim-pg`) | `postgres:16` (server 16.15) | `sha256:1beaa3084eee…` |

The Collector and Bridge (`2.0.0`) ran in the same stack but the simulator does not use
them.

**Pulse Gage:** model handle `anthropic/claude`, answered by Claude Sonnet 4.6. The Pulse
client needs the `Historian` and `Pulse` audiences and a Soft client policy (see
`deployment/web/README.md`). Other providers and models behind Gage are untested; the
interview uses only portable features (strict tool schemas, no forced tool choice, no
prefill).

**Not qualified:** Pulse or Historian versions other than 2.0.0, Podman, Kubernetes,
rootless Docker, a remote Docker host, Postgres versions other than 16, and publishing
the page beyond the host's loopback.

## Release 1.0.1 (November 21, 2026)

The supported deployment is Docker; the owner never runs it natively on macOS.

| Artifact RID | Evidence |
| --- | --- |
| linux-arm64 | Built and checked on the CI `ubuntu-24.04-arm` runner. `verify_package.py --require-clean` passed in a native ARM64 Debian container. Full smoke passed natively in Docker on Apple Silicon against 2.0.0, and the SIGINT stop and restart were verified. **Primary target.** |
| linux-x64, osx-arm64, win-x64 | Same source as 1.0.0, rebuilt; CI package checks passed. See 1.0.0 below for live evidence. |

## Release 1.0.0 (November 21, 2026)

| Artifact RID | Evidence |
| --- | --- |
| osx-arm64 | CI package checks passed. Locally verified on macOS 26.2 ARM64 against Historian/Pulse 2.0.0: the rc.2 three-hour acceptance and the 1.0.0 smoke run both passed. |
| linux-x64 | CI package checks passed. 1.0.0 smoke passed in a Docker container (`python:3.12-slim` with ICU) under x64 emulation on Apple Silicon, on the Timebase stack network, against 2.0.0. The SIGINT stop and restart were also verified. |
| win-x64 | CI package checks only. |

Container prerequisites, stop signal and network naming are in installation.md.
A container image is not shipped, and long container runs are unqualified.

## Phase 4 baseline

Phase 4 candidate: 0.4.0-phase4.1. No general OS or Timebase version range is
claimed. ZIP artifacts bundle .NET and SQLite native components for their RID.

| Artifact RID | Qualification target | Evidence |
| --- | --- | --- |
| linux-x64 | GitHub ubuntu-24.04 x64 | Extracted-package CI passed (`afb669d`) |
| osx-arm64 | GitHub macos-15 ARM64; local macOS 26.2 ARM64 | Extracted-package CI and downloaded CI artifact on local Mac passed (`afb669d`) |
| win-x64 | GitHub windows-2022 x64 | Extracted-package CI passed (`afb669d`) |

Other architectures, musl/Alpine, Windows ARM64, macOS Intel, simulator containers
other than the Debian-based smoke run recorded above, unattended reboot and service-manager registration are unqualified.
Hosted runners include native OS prerequisites; this is a clean extraction
without an SDK/runtime dependency, not proof on every bare OS installation.

## Local Timebase deployment, November 20, 2026 (Phase 5 target)

The local stack was upgraded through 2.0-gc4 and 2.0-gc6 to the 2.0.0 release
after the October baseline. Phase 5 acceptance targets this deployment. Read-only
Docker identity inspection:

| Component | Image tag | Immutable image/repository digest | Architecture |
| --- | --- | --- | --- |
| Historian | timebase/historian:2.0.0 | sha256:a16b8e33604312c506559ef21669b935e19b5645b5cac8743fce6cf8066887f7 | linux/arm64 |
| Pulse | timebase/pulse:2.0.0 | sha256:e96725f3af8a4b7d55d5a1438b2da583de146d4620b85abd8f2b0bf775297c86 | linux/arm64 |

The Pulse root CA was rotated on October 21, 2026; clients need the new root
in their PEM trust bundle. The earlier `Test` Dataset no longer existed after the
upgrade. A new `Test` Dataset was created for simulator acceptance only (purge
age seven days, purge size zero, late-data settings left at server defaults).
Other Datasets on the deployment belong to other work and must not be written,
reconfigured or deleted by simulator testing.

Read-only Python probe: passed with verified TLS, token acquisition and expected
Test settings. No values were written.

C# adapter preflight (`production start`, development build of `05af1db`, scratch
state database, three fresh `CompatSmoke-20261120.*` tags): admitted after
authentication, existence, settings, tag inventory and current-value reads. It
parsed `lateToleranceMs` 0 and `lateAgeDays` 30. `production run` was not invoked,
so no values were written; the session is left unpublished in ignored local state.
This is a compatibility smoke check, not exact-candidate evidence.

Smoke run of 1.0.0-rc.1 (November 21, 2026, `SMOKE-20261121T0013.*` tags in
Test): the first publish returned HTTP 200 with the new 2.0.0 write receipt body,
which rc.1 treated as an unexpected response, so that session became Uncertain
and the run stopped with state preserved. Nothing was resent. 1.0.0-rc.2 accepts
the receipt; see timebase-api-findings.md. rc.1 is not compatible with 2.0.0.

Historian 2.0.0 Dataset settings expose late-data tolerance (`ldt`, ms; server
default 0) and late-data age (`lda`, days; server default 30) plus read-only size,
tag-count and age fields. The adapter already reads `ldt`/`lda` as optional and
ignores unrecognized members, so the new fields do not change preflight. The
simulator never sends an older timestamp than one already sent for the same tag
and depends on neither setting; the 72-hour backfill is far inside the 30-day
default. This is a reasoned expectation, not yet exact-candidate live evidence.

## Local Timebase deployment, October 19, 2026 (superseded)

User screenshot and read-only Docker identity inspection agree on:

| Component | Image tag | Immutable image/repository digest | Architecture |
| --- | --- | --- | --- |
| Historian | timebase/historian:2.0-gc1 | sha256:ee76111001fbad484ddee67f934350bd6e70917aeefc65db6e01ea39bdc9d483 | linux/arm64 |
| Pulse | timebase/pulse:2.0-gc1 | sha256:e3bf9684595809119e18734b34bb83f4f9cb6d76c65f298bf5b117e697b160b1 | linux/arm64 |

These are deployment identities, not test results. Read-only authentication and
Dataset shape probe: passed with verified TLS, token acquisition and expected
Test settings (purge age seven days, size zero). No values were written.
This Python read-only probe is independent of the packaged C# adapter.
Retention means early backfill can age out during the live soak; collect
transition evidence promptly and do not infer missing-point delivery failure. Published TVQ/arrival behavior and seven-day
continuity on the exact packaged candidate remain Phase 5 acceptance. Earlier
live evidence does not substitute for an exact-candidate test. Do not restart,
upgrade or reconfigure these containers merely to collect compatibility evidence.

Candidate artifacts and all three package checks: [CI run](https://github.com/jbknepp98/industrial-data-sim/actions/runs/39325253000).
Runner CPU labels follow [GitHub's published matrix](https://docs.github.com/en/actions/reference/runners/github-hosted-runners); the actual native executables were exercised on each listed runner.
