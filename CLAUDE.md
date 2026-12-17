# Start here — Claude Code handoff

Read `AGENTS.md` first. Its human-readable code, actionable errors, bounded safe
logging, test and documentation rules apply to this project. Then read
`docs/claude-code-handoff.md`: its first part covers the current 3.0 and 2.0 work (status,
reading order, architecture, rules for live checks, next work), and its second part
is the original 1.0 handoff.

The repository holds two products:

- **Plant simulator, 3.0.0-rc.1 prepared** (branch `feature/v3-any-plant`, November 23,
  2026; version commit local, not pushed or tagged until the owner scores the three
  live AI-designed plants and approves): + New plant has the AI design any plant (steel,
  data center, biologics, …) in five checked stages plus a realism review, run by a
  second engine (`Core/Design`, `Core/Formula`, `Interview/Design`). Scope and gates:
  `docs/release-3.0.0-specification.md` and `docs/release-3.0.0-acceptance.md`; plan
  `docs/11232026_any-plant-design-engine/`; format `docs/plant-design-format.md`. 2.0
  plants keep the 2.0 engine; the last tagged candidate is **2.0.0-rc.3** (tag
  `v2.0.0-rc.3`; scope `docs/release-2.0.0-specification.md`, gates
  `docs/release-2.0.0-acceptance.md`). How it works: `docs/plant-simulation.md`; owner
  decisions: `docs/design-plant-simulation.md`. Projects: `src/IndustrialDataSim.Core`
  (engines), `Runtime` (Postgres, Historian, Pulse Gage client), `Interview` (the
  need-first interview tool loop and the design pipeline; Core has no LLM dependency), `Web`
  (`flow-data-simulator-web`: the interview page with in-container plant hosting) and
  `Cli`. The web image is built from `deployment/web/Dockerfile`; setup is
  `deployment/web/README.md`. The interview skill is `skills/flow-data-simulator`
  (installed copy: `~/.claude/skills`; keep it in sync).
- **Session simulator, 1.0.1** (tag `v1.0.1`, November 21, 2026; released, deployed in
  Docker for internal use). Unchanged by 2.0. Never open historical demo databases
  with the current runtime merely to inspect them: opening can migrate state. Never
  automatically replay Uncertain work or resume older backup Pending work on original
  tags. Use the latest original database for normal restart. Disaster restore
  permanently quarantines prior sessions and requires fresh tag names.

Any change needs a new version number and the affected acceptance repeated. Do not
print or commit secrets. A transferred archive or a handoff note is not authorization
to start hosts, install services, change the Timebase stack or publish historical
values: confirm the deployment and the intended run with the user before new live
acceptance.

Documentation is part of every change. Engineering documents live in `docs/`.
Customer-facing articles for the Timebase docs (docs.timebase.com) are kept on the
owner's machine in `docs/kb/`, which git ignores: never commit or push them. Follow the
rules in `docs/kb/README.md` there, and update an article when the behavior it describes
changes.

Where work happens (since December 16, 2026): **development and live testing run on the Mac
Mini** (`ssh mac-mini`). Repository `~/dev/plantsim` (all branches and tags, origin is GitHub),
.NET SDK `~/.dotnet/dotnet` (10.0.401), Docker `~/.docker/bin/docker`. Test with
`~/.dotnet/dotnet test tests/IndustrialDataSim.Tests -c Release`. Build the web image there with
`docker build -f deployment/web/Dockerfile`; Docker Hub pulls over SSH fail on the keychain, so take
public base images from `public.ecr.aws/docker/library/...` and tag them. The MacBook worktrees
(`wt-timebase-look` and the others in iCloud Documents) are frozen copies: iCloud offloads their
git files, which stalls git.

Mini deployment: compose project `~/plant-simulator` (`plant-simulator-web` on 0.0.0.0:8480,
`plant-simulator-pg` on 127.0.0.1:5435 with alias `flow-data-sim-pg`), writing to the Mini's
Timebase stack, hosting the plant SteelWorks. rc.1 live tests run there as a test container
on 8481 against `plant-simulator-pg` with PlanTest names, only after the owner confirms the run.

MacBook deployment (left in place, not migrated, never exported): Postgres `flow-data-sim-pg`,
`bluebirdbev-plant` (writing to the `Test` Dataset), `flow-data-simulator-web` on 127.0.0.1:8480
(rc.3) hosting the page-built plant Gallo, which is real: never remove or rebuild it, and the old
rc.1 test container on 8481 with PlanTestDC and PlanTestBio. The page lists only plants it
built, so BluebirdBev is not shown and never touched. Live checks use simulation names starting
with `PlanTest`. A simulation only touches tables with its own prefix; never touch another
simulation's tables. Do not change Pulse settings without asking.
