<plan title="PlantSim 3.0: AI-designed plants for any industry">

<overview>
Today PlantSim can only build from four hand-made base plants (two beverage, one chemicals,
one pharma batch) and renames them. A "SteelWorks" built on November 23, 2026 came out as a
beverage plant with mix tanks, fillers and Brix checks. The owner's goal (November 23, 2026):

> PlantSim needs to be able to model anything we throw at it in the manufacturing, life
> sciences, food and bev, industrial energy, data center world. The tables and historian
> simulations built as a result need to be realistic to the world we are modeling, never
> canned or fixed. The simulator needs the ability to adapt and build to the user's
> requirement. AI must really be involved in setting up how this sim will work each time
> before the build itself.

3.0 adds a second engine that runs a **plant design**: a structured description, written by
the AI in the interview, of that plant's areas, assets, state machines, flows, materials,
tables, record lifecycles, signals (as text formulas), quality checks, failures and stories.
The engine stays deterministic on one clock, so tables and tags always agree and the same
design and seed always give the same history. Old plants keep running on the 2.0 engine.
</overview>

<owner-decisions date="2026-11-23">
1. **Design, then engine**, with a safe **text formula language**, and broad building-block
   coverage. No AI while a plant runs. No AI-generated code.
2. **Tables:** a small **shared core** every plant has (assets, downtime events, work orders
   and their status history, people and skills), plus **AI-designed domain tables**.
3. **Realism:** a **separate AI review step** critiques every design before the user sees it.
4. **Stories:** the AI **writes the stories** from the needs assessment and uploaded documents
   (no storyline library for 3.0 plants).
5. **Old plants are left alone** (Gallo, BluebirdBev and any 2.0 plant keep the 2.0 engine).
6. **Proving cases:** steel (melt shop, caster, hot mill with a cascade), a data center hall
   (no products: power, cooling, incidents, changes) and a biologics suite (batch records,
   quality-heavy).
7. **A1** new engine beside the old one; **B1** text formulas; **C1** staged design with
   every stage and review **persisted** so it can be reviewed or reused later; **D1** the review
   uses the same Gage model as the design.
8. **+ New plant always uses the 3.0 design path.** The 2.0 storyline path stays only for
   existing plants (change and rebuild of a 2.0 plant keep working).
9. Version **3.0.0-rc.1**. rc.4 of 2.0 is not released separately.
</owner-decisions>

<current-state-analysis>
The engine's plumbing is generic; its domain is not.

<key-discoveries>
- Event queue, ordering and determinism are reusable: `PriorityQueue<Event,(Ticks,Priority,Order)>`
  (`src/IndustrialDataSim.Core/Plant/PlantEngine.cs:259`), data-only events (`:87-89`),
  whole-second rounding (`:583-589`), lazy calendar days (`:725-747`), `PlantRandom`
  SplitMix64 streams (`PlantRandom.cs:19-23`), `Record`/`NextId`/`PlantRecordChange`
  (`PlantEngine.cs:591-601`, `PlantRun.cs:11`).
- Determinism bug to avoid: every failure mode shares the one `failures` stream
  (`PlantEngine.cs:303,468,1219`), so adding a mode shifts the others. 3.0 uses one stream
  per failure mode.
- Domain coupling: closed equipment-class enum (`PlantModelLoader.cs:196-197`), case-based
  SKU (`PlantModel.cs:46`), static 30+ table schema (`PlantSchema.cs:38-139`), fixed tag set
  (`PlantSignals.cs:61-102`), fixed Connect foreign keys and Atlas queries
  (`PlantConnectSpec.cs:18-126`), beverage Summary, flow and timeline in `app.js:1004-1158`,
  `PlantBrowser.Overview` downtime query (`PlantBrowser.cs:352-354`), demo guide
  (`DemoGuide.cs:122-175`).
- A safe expression evaluator exists in 1.x: JSON AST, typed, budget 4096 nodes / depth 16,
  seeded random, state machines and accumulators, no I/O
  (`src/IndustrialDataSim.Core/Configuration/ManufacturingDefinitionLoader.cs:339-465`,
  `ManufacturingProcessStepper.cs`). It lacks math functions and record access, and uses one
  error code.
- No engine discriminator anywhere: `flowsim_simulations` has no engine column
  (`deployment/postgres/01_bootstrap.sql:29-47`); `PlantHostingService.LoadRegistered`
  always loads the 2.0 model (`PlantHostingService.cs:278-286`); `PlantStore.Remove` drops
  tables from the static `PlantSchema.AllTables` (`PlantStore.cs:381-405`), so a 3.0 plant's
  tables would not be dropped. `flowsim_snapshots.engine_version` exists (`PlantStore.cs:226-244`).
- `PlantStore.Apply` takes column types from the static schema (`PlantStore.cs:152-153`);
  everything else (exactly-once by `applied_sequence`, trigger-stamped `row_version`,
  prefix ownership, advisory lock) is generic. The web registry migrates by ALTER when a
  column is missing (`WebPlantRegistry.cs:59-81`): the template for new columns.
- Generic already: `/api/browse/{name}/tables`, `/rows`, `/series`, `/trend`
  (`PlantBrowser.cs:152-317`), `PlantStore.ReadOnlyQuery`, hosting, Datasets, plant tabs.
- Interview: one model call per loop step, `MaxTokens` 16000 (`InterviewSession.cs:52`),
  12 tool rounds, synchronous `InterviewTools.Execute` (`InterviewTools.cs:216`), strict
  tools with 200-char text caps (`ToolInput.cs:15-16`). Gage: model fixed per client, no
  thinking, no `tool_choice`, `MaxRetries=0`, max_tokens 1–128000
  (`src/IndustrialDataSim.Runtime/GageClient.cs:92-202`). A full design does not fit one call.
- Draft safety rules to carry over: approval needs draft and preview, a new draft clears the
  preview (`InterviewTools.cs:459`), `approvedDraft` SHA-256 (`InterviewTools.cs:33-36`).
</key-discoveries>
</current-state-analysis>

<desired-end-state>
- A user opens **+ New plant**, describes any plant (for example "Corpus Christi melt shop,
  caster and hot mill; unplanned downtime cascades"), uploads documents, and the AI designs
  the plant in five stages, each checked by the engine, then reviewed for realism. The user
  sees the design, the review notes and a preview, and approves.
- The approved plant creates its own tables (core + domain), its own Historian Dataset, backfills
  and runs live, deterministic and resumable. Its tags and rows match the world modeled:
  heats, tap temperatures, slab widths and coil gauges for steel; PDU loads, CRAH supply
  temperatures and change tickets for a data center; batch records, viable cell density and
  deviations for biologics.
- Every design stage, review and version is stored and can be viewed and used as the start
  of a new plant.
- The plant browser, demo guide and the Connect and Atlas briefs describe a 3.0 plant from its
  design. Gallo, BluebirdBev and any 2.0 plant behave exactly as before.
</desired-end-state>

<out-of-scope>
- Real physics or closed-loop control (formulas give plausible shapes, not first principles).
- AI while a plant runs; AI-generated code.
- Converting 2.0 plants to the design format.
- Editing a design by hand on the page (changes go through the interview).
- More than one site per plant (a site may have several areas).
- The 2.0 CLI skill flow for 3.0 designs beyond `plant design validate|preview` (Phase 6).
</out-of-scope>

<implementation-approach>
Build bottom-up so each layer is proven before the AI writes for it.

1. **Format and formulas first**, proven with three hand-written designs
   (`examples/designs/steel-melt-cast-roll.json`, `datacenter-hall.json`, `biologics-suite.json`).
2. **A new engine** in `src/IndustrialDataSim.Core/Design/` that reuses the 2.0 plumbing
   by extracting small shared pieces (random, event queue key, change log, standard columns)
   rather than by editing 2.0 behavior. 2.0 engine output must stay byte-identical: every
   phase runs the existing 2.0 tests unchanged.
3. **Runtime by interface:** `IPlantRuntimeModel` (tables, tags, run, signals, look-ahead,
   snapshot version) with a 2.0 adapter and a 3.0 implementation; an `engine` column
   (`plant` | `design`) chooses which loads.
4. **The AI pipeline last**, against a format the engine already runs: five stages, each a
   separate model call whose output is validated and repaired, then a review call, then
   engine validation and preview. All persisted.
5. **Downstream views from the design**, not from fixed purposes.

Rules for every phase: human-readable code and actionable errors (`AGENTS.md`); docs updated
in the same phase (`docs/plant-simulation.md` gets a "3.0 plant designs" part, a new
`docs/plant-design-format.md` is the format reference); never print or commit secrets; live
checks only on `PlanTest*` plants after the owner confirms the run; never touch Gallo,
BluebirdBev or Datasets this tool did not create; stop plant hosts with SIGINT;
`docs/kb` is never committed. Work on branch `feature/v3-any-plant` from `main`.
</implementation-approach>

<phases>

<phase number="1" name="Design format and loader" detail-plan="phase-1-plan.md">
<summary>Define the plant-design format (JSON, `kind: "plant-design"`), its typed model and a
loader that reports every error with code and path. Formulas are kept as text and only checked
for presence in this phase. Write the steel design as the first fixture.</summary>
<files-affected>~8 new: `Core/Design/DesignModel.cs`, `DesignLoader.cs`, `DesignReaders.cs`, `docs/plant-design-format.md`, `examples/designs/steel-melt-cast-roll.json`, tests</files-affected>
<depends-on>None</depends-on>
<verification-summary>
- Steel design loads; 40+ negative cases return the right `design.*` code and JSON path
- All existing tests unchanged and passing
</verification-summary>
</phase>

<phase number="2" name="Formula language" detail-plan="phase-2-plan.md">
<summary>Text formulas compiled to a safe, typed AST with units, references and a function
library, evaluated deterministically. The loader compiles every formula in a design and
reports errors at their path.</summary>
<files-affected>~7: `Core/Formula/*` (lexer, parser, binder, functions, evaluator), loader hook, tests</files-affected>
<depends-on>Phase 1</depends-on>
<verification-summary>
- Grammar, type, unit, reference and budget tests; fuzzed input never throws or hangs
- Same inputs give identical values on every run
</verification-summary>
</phase>

<phase number="3" name="Engine core: assets, failures, maintenance, core tables" detail-plan="phase-3-plan.md">
<summary>The 3.0 engine's clock and event loop, asset state machines, failure modes with their
own random streams, detection, work orders, people and skills, the shared core tables, and
snapshots. Shared plumbing is extracted from 2.0 without changing 2.0 output.</summary>
<files-affected>~10: `Core/Design/DesignEngine*.cs`, `Core/Plant/Shared/*` extractions, tests</files-affected>
<depends-on>Phases 1-2</depends-on>
<verification-summary>
- Steel assets fail, raise downtime and work orders, are repaired; same seed gives same changes
- Snapshot at any hour then resume equals one straight run; 2.0 golden outputs unchanged
</verification-summary>
</phase>

<phase number="4" name="Engine process: materials, operations, buffers, flows, demand" detail-plan="phase-4-plan.md">
<summary>Batch, continuous and discrete operations that consume and produce materials through
buffers, so upstream downtime starves downstream; demand and dispatch generators; lots and
genealogy.</summary>
<files-affected>~8: `Core/Design/DesignProcess*.cs`, buffers, demand, tests</files-affected>
<depends-on>Phase 3</depends-on>
<verification-summary>
- Steel: an EAF outage empties the ladle buffer, the caster starves, then the hot mill does
- Mass balance holds within rounding; buffers never go negative or over capacity
</verification-summary>
</phase>

<phase number="5" name="Engine records, signals, quality and stories" detail-plan="phase-5-plan.md">
<summary>Domain tables driven by event rules with formula columns, tags computed from formulas,
quality checks and holds, and story events (degradation, injected failure, parameter shift,
hidden cause, red herring). Data center and biologics designs are written and run.</summary>
<files-affected>~10: `Core/Design/DesignRecords.cs`, `DesignSignals.cs`, `DesignQuality.cs`, `DesignStories.cs`, `DesignPreview.cs`, two fixtures, tests</files-affected>
<depends-on>Phase 4</depends-on>
<verification-summary>
- All three designs run 30 days; every tag and row is in range and agrees with the event log
- Each story's moments appear at their planted times; red herring and hidden cause are both visible
</verification-summary>
</phase>

<phase number="6" name="Runtime integration" detail-plan="phase-6-plan.md">
<summary>An `engine` discriminator on registered plants, a runtime interface with a 2.0 adapter
and a 3.0 implementation, per-plant table lists for create, apply and remove, hosting,
Historian publishing and snapshots for 3.0 plants, and `plant design validate|preview|build` in the CLI.</summary>
<files-affected>~10: `Runtime/PlantStore.cs`, `PlantHost.cs`, `Web/PlantHostingService.cs`, `WebPlantRegistry.cs`, bootstrap SQL, CLI, tests</files-affected>
<depends-on>Phase 5</depends-on>
<verification-summary>
- Postgres tests: a design admits, applies exactly once, resumes from snapshot and removes all its tables
- Live (after owner confirmation): `PlanTestSteel` hosts in a test container; Gallo and BluebirdBev unaffected
</verification-summary>
</phase>

<phase number="7" name="Gage client upgrades and design storage" detail-plan="phase-7-plan.md">
<summary>Per-request max tokens up to 64000 for design calls, extended thinking when Gage passes
it through (probed, not assumed), and Postgres storage for designs: every stage output, review,
version and its source interview.</summary>
<files-affected>~6: `Runtime/GageClient.cs`, `Interview/DesignStore.cs`, tests</files-affected>
<depends-on>Phase 1 (can run in parallel with Phases 2-6)</depends-on>
<verification-summary>
- Client tests for the new request fields and the thinking probe; live Gage probe gated by `FLOWSIM_TEST_GAGE`
- Store round-trips stages, reviews and versions in memory and in Postgres
</verification-summary>
</phase>

<phase number="8" name="AI staged design pipeline and realism review" detail-plan="phase-8-plan.md">
<summary>The `design_plant` pipeline: five stages (outline; assets and flows; tables and
lifecycles; signals and quality; stories), each a model call validated and repaired up to
twice, then a realism review that can send changes back once, then engine validation and
preview. Progress events and token use are reported; everything is persisted.</summary>
<files-affected>~9: `Interview/Design/*` (pipeline, stage prompts, review prompt), tool wiring, tests</files-affected>
<depends-on>Phases 5 and 7</depends-on>
<verification-summary>
- Scripted-model tests cover every stage, repair, review change, failure and resume
- One live Gage run designs a steel plant that loads, previews and passes review
</verification-summary>
</phase>

<phase number="9" name="The interview and page for 3.0" detail-plan="phase-9-plan.md">
<summary>+ New plant uses the 3.0 interview: needs, uploads, staged design with progress,
the plan view built from the design (areas, assets, flows, tables, tags, stories, review notes),
preview, approval, rebuild, viewing saved designs and starting from one. 2.0 plants keep their path.</summary>
<files-affected>~8: `InterviewPrompt` 3.0 variant, `InterviewTools`, `WebApp.cs`, `InterviewView.cs`, `wwwroot/*`, tests</files-affected>
<depends-on>Phases 6 and 8</depends-on>
<verification-summary>
- WebTests with a scripted model: interview → design → preview → approve → hosted
- Browser end to end on a test container with a `PlanTest` plant
</verification-summary>
</phase>

<phase number="10" name="Downstream views from the design" detail-plan="phase-10-plan.md">
<summary>Plant browser Summary (story paragraph, key numbers, animated flow, timeline) and the
demo guide, Gage prompts and the Connect and Atlas briefs built from the design's own areas,
assets, flows, tables and KPIs.</summary>
<files-affected>~8: `PlantBrowser.cs`, `DemoGuide*.cs`, `PlantConnectSpec` design variant, `app.js`, tests</files-affected>
<depends-on>Phase 9</depends-on>
<verification-summary>
- Browse and guide tests for all three fixtures; no beverage words in a steel or data center plant
- Browser check of Summary, Tables and Trends for each proving plant
</verification-summary>
</phase>

<phase number="11" name="Acceptance and 3.0.0-rc.1" detail-plan="phase-11-plan.md">
<summary>The AI designs steel, a data center and biologics live; realism is scored against a
written rubric; docs, release notes, specification and acceptance are completed; version
3.0.0-rc.1 is tagged and deployed only on the owner's say-so.</summary>
<files-affected>~8 docs, version files, acceptance table</files-affected>
<depends-on>Phase 10</depends-on>
<verification-summary>
- Full test suite and CI green on every OS
- Three live AI-designed plants pass the acceptance rows; owner approves the release
</verification-summary>
</phase>

</phases>

<overall-success-criteria>
When all phases are complete:
- [ ] Full suite passes: `../working-copy/.tools/dotnet/dotnet test tests/IndustrialDataSim.Tests -c Release`
- [ ] CI run on the release commit passes every job (packages, offline, web images)
- [ ] From + New plant, the AI designs a steel plant, a data center hall and a biologics suite;
      each passes review, previews, is approved, backfills and goes Live with realistic tables and tags
- [ ] Same design and seed give byte-identical changes and tag values
- [ ] Gallo and BluebirdBev run unchanged; 2.0 golden outputs are identical
- [ ] Every design stage and review is stored and viewable, and a new plant can start from a saved design
</overall-success-criteria>

<execution-notes>
Each phase has its own detailed plan. Execute in order with `/implement-plan`
(`docs/11232026_any-plant-design-engine/phase-N-plan.md`). Phase 7 depends only on Phase 1 and
may run in parallel with Phases 2-6 in its own session (it touches only Runtime/GageClient and
a new store). Commit at the end of every phase. No push, tag, container switch or live plant
without the owner's say-so. Live checks use `PlanTest*` names and clean up afterwards.
</execution-notes>

<references>
- Design rationale: `docs/design-plant-simulation.md`
- How 2.0 works: `docs/plant-simulation.md`
- Prior plans: `docs/11212026_interview-front-end/`, `docs/11222026_plant-browser/`
- 1.x expression language: `src/IndustrialDataSim.Core/Configuration/ManufacturingDefinitionLoader.cs`
- The SteelWorks experiment on the Mini (Nov 23, 2026): a beverage base plant renamed
</references>

</plan>
