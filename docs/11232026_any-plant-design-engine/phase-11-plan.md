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
