<plan title="Phase 11: Acceptance and 3.0.0-rc.1">

<overview>
Phase 11 of "PlantSim 3.0" (`plan.md`). Proves the goal end to end: the AI designs a steel
plant, a data center hall and a biologics suite from the page; each is judged against a written
realism rubric; documents, specification, acceptance and release notes are completed; version
3.0.0-rc.1 is prepared. Push, tag and container switches happen only on the owner's say-so.
</overview>

<context>
Assumes Phases 1-10 committed and verified. Release practice from 2.0: version-only commit,
CI on every OS and the web images, live acceptance on the CI-built image, then the tag
(`docs/release-2.0.0-acceptance.md`, `docs/release-notes.md`).
</context>

<changes-required>

<change component="Specification and acceptance">
**File**: `docs/release-3.0.0-specification.md`, `docs/release-3.0.0-acceptance.md` (new)
**Changes**: Scope from `plan.md`; acceptance rows, for example:
- A1 format and loader errors; A2 formulas safe and deterministic; A3 engine determinism and snapshot equality; A4 cascade; A5 records/signals agree; A6 2.0 golden outputs identical
- A7 runtime admit/apply/remove/resume for 3.0 beside 2.0; A8 design storage and reuse
- A9 staged design + review on three live briefs; A10 page flow; A11 views, guide and briefs per industry
- A12 realism rubric score ≥ 4/5 on each of the three live designs (rubric: equipment and sequence, magnitudes and units, rhythms and correlations, table and column vocabulary, stories discoverable in the data), scored by the owner with the review's findings beside it
</change>

<change component="Version and notes">
**File**: version properties, `docs/release-notes.md`, `docs/compatibility.md`, `CLAUDE.md`, `docs/claude-code-handoff.md`
**Changes**: 3.0.0-rc.1; notes explain 3.0 plants, that 2.0 plants keep running, the registry
upgrade and how to run it, Gage thinking support, known limits (no physics/control fidelity, one
site per plant).
</change>

<change component="KB">
**File**: `docs/kb/` (local only, never committed)
**Changes**: Update the PlantSim articles for the 3.0 flow per `docs/kb/README.md`.
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [ ] Full suite, then CI on the version commit passes every job
</automated-verification>
<end-to-end-verification>
Owner confirms each live step.
- [ ] On the CI image in a test container: three live AI-designed plants (`PlanTestSteel`, `PlanTestDC`, `PlanTestBio`) from realistic briefs with one uploaded document each; each approved, backfilled, Live
- [ ] Owner scores each against the rubric; results recorded in the acceptance table
- [ ] Gallo and BluebirdBev unchanged for the whole run
- [ ] Snapshot growth bounded (Phase 6 risk: steel grew ~44 KB/day): a 90-day steel snapshot stays under 8 MB, or the release notes state the limit
- [ ] Clean up the PlanTest plants and Datasets
- [ ] With the owner's approval: push, tag `v3.0.0-rc.1`, switch 8480 (and the Mini) to the rc.1 image

**Verification Agent Team** runs the checks and gathers evidence for the acceptance table.
</end-to-end-verification>
</success-criteria>

<post-verification>
Plan complete. Record the release in memory and the handoff doc.
</post-verification>

</plan>

<implementation-note date="2026-11-24">
Pre-approval part done; the owner gate remains (scores, push, CI, tag, container switches,
cleanup). Commits on `feature/v3-any-plant` (local): `ef1de62` (bounded snapshots, bounded
Summary insight, story reveals), `16d5ef9` (specification, acceptance matrix, release notes,
compatibility, CLAUDE.md, handoff, web README), `0968c28` (insight cache fix found live),
`2d9f646` (version-only "3.0.0-rc.1"), then this note and the acceptance evidence.

- **Snapshot growth.** Measured steel (fixture, run past the anchor): 4.01 MB at 30 days,
  5.34 MB at 60, 6.55 MB at 89 with snapshot version 3. Version 4 keeps old rows of
  rule-updated or looked-up tables by key, plus only the columns formulas can read (`row.*` of
  that table's update rules, `lookup()`/`latest()` columns; the binder now records them):
  3.16, 3.48, 3.69 MB (about 9 KB a day, keys only). `DesignEngine.EngineVersion` 4;
  `CanResumeFrom` accepts 3 and 4 (a version 3 snapshot holds a superset), the store too;
  others refused. Tests: `DesignSnapshotBoundTests` (90-day size and key-only slabs, exact resume
  from 12- and 45-day snapshots, a rewritten version 3 snapshot resumes exactly, versions 2 and
  5 refused). 2.0 golden guard unchanged.
- **Summary cost.** `DesignInsight.Compute` at 30/60/90/180 days: steel 3.2/3.2/4.8/11.4 s,
  data center 0.6/1.2/1.7/3.4 s, biologics under 0.1 s. Bounded: past 31 days each computation
  captures a checkpoint 30 days back and the next resumes from it (steel refresh 1.6-2.0 s at 90
  and 180 days, data center 0.6 s); story moments seen earlier are kept. Tested equal to a full
  replay (KPIs, buffers, states, moments). Live found a second issue, fixed in `0968c28`: an
  insight from early in a backfill was reused for 5 minutes after Live.
- **Stories prompt.** The stories stage asks for `reveals` on every event; events without it
  are a minor pipeline finding (`DesignReview.StoryRevealFindings`); the steel example now
  explains every event. Scripted test `StoryEventsWithoutRevealsAreAskedForAndListedAsAMinorFinding`.
- **Live** (details and per-plant table in `docs/release-3.0.0-acceptance.md`): PlanTestDC and
  PlanTestBio designed from + New plant with uploaded documents, reviewed (`revise`), approved,
  backfilled and Live on 127.0.0.1:8481, left running for scoring. PlanTestSteel failed twice
  in the assets stage and was stopped at the two-attempt cap. The resume guard held on all
  three. Historian restarted once during the DC backfill; Gallo retried and recovered,
  BluebirdBev's process was restarted by Docker and resumed (see the acceptance record).
- **Findings for the next candidate:** (1) the outline stage redeclares built-in units every
  time (one repair each; drop such declarations in code); (2) unit hints for derived rates
  ("Convert with a factor … 0.62 [kA/MW]") do not help with `mm^2*t*min/m3/h` → t/h, and
  duration columns computed as a ratio of times come out dimensionless (`x * 1 [d]` hint was
  not followed in two repairs); (3) the assets stage can write a `when` reading `op` on an
  asset with no operation; (4) a nameplate on one module is applied to aggregate tags the
  design attaches to that module (DC UPS); (5) designs seed story records with rules at fixed
  times instead of letting the engine produce them (bio), which leaves engine-made and seeded
  rows inconsistent; (6) KPI `expect` bands the model declares are often outside what its own
  design produces (both plants' final blocking finding).
</implementation-note>
