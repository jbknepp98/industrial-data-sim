<plan title="Phase 4: Release 3.0.0-rc.2 and deploy to the Mini">

<overview>
Phase 4 of `plan.md`. Version 3.0.0-rc.2 for the new scope (design files, MCP, recurring
stories; the AI interview stays dormant), docs, and the image on the Mini. Switching the Mini's
`~/plant-simulator` to it needs the owner's approval; pushing and tagging too.
</overview>

<changes-required>

<change component="Version and release docs">
Version properties → 3.0.0-rc.2 (version-only commit). `docs/release-3.0.0-specification.md` and
`docs/release-3.0.0-acceptance.md`: the new scope and rows (recurring stories, design-file
service, MCP, upgrade of an existing deployment with 2.0 plants), A9-A12 of rc.1 marked out of
scope with the owner's decision. `docs/release-notes.md`, `docs/compatibility.md` (new endpoints,
MCP, snapshot compatibility), `CLAUDE.md`, `docs/claude-code-handoff.md`. KB (`docs/kb`, never
committed): a PlantSim MCP article per `docs/kb/README.md`.
</change>

<change component="Image and deployment">
Build `flow-data-simulator-web:3.0.0-rc.2-dev-<sha>` on the Mini. With the owner's approval:
back up the `plant-simulator-pg` registry (pg_dump of `flow_data_sim` to
`~/plant-simulator/backups/`), change the image in `~/plant-simulator/compose.yml`, recreate
`plant-simulator-web` (SIGINT stop), confirm the registry upgrade, SteelWorks resumes from its
snapshot and stays Live, `/mcp` answers on `jeffs-mac-mini.local:8480`. Log the change in the
Mini project's `CHANGELOG.md`.
</change>

</changes-required>

<success-criteria>
- [x] Full suite on the Mini on the version commit
- [ ] (approval) Mini switched; SteelWorks Live; MCP answers; health ok
- [ ] (approval) push and tag `v3.0.0-rc.2`, CI green
</success-criteria>

</plan>

<implementation-note date="2026-12-18">
Four commits on `feature/v3-design-files`, pushed to the Mini's repository only (not to GitHub,
no tag): `5c17b06` "Design files 4a: fixes from the live run", `a99620e` "Design files 4: release
notes, specification and acceptance for 3.0.0-rc.2", `0a33257` "3.0.0-rc.2" (version only:
`verify.yml`, Dockerfile, compose snippet, `package_release.py`, as `2d9f646` did for rc.1), then
this note with the acceptance evidence.

**Verified.** Full suite on the Mini on the version commit `0a33257`: **1,748 passed, 0 failed**
without a database, and **1,748 passed, 0 failed** with `FLOWSIM_TEST_PG` (PlantSim's own Postgres,
127.0.0.1:5435), which runs the Postgres-gated tests including the hosted design-file round trip
and the 2.0 browse test; `PlantGoldenOutputTests` included. 1,740 before 4a (8 new: 6 in
`ReaderSecretHintTests`, 2 in `DesignFileServiceTests`; 2 existing Postgres tests extended). Python
`test_package_release`: 5 passed. Image built on the Mini from `0a33257`:
**`flow-data-simulator-web:3.0.0-rc.2-dev-0a33257`**, image id `c8c50a90cd75`, 389 MB, linux/arm64,
label `org.opencontainers.image.version` 3.0.0-rc.2. Not run (no container started).

**4a fixes** (each found in the 2026-12-18 end-to-end run):
- Plain table names: `PlantBrowser.Rows` resolves the physical name first, then the name without
  the prefix (design tables by `Purpose`, 2.0 tables by purpose); the answer names the physical
  table; `browse.unknown_table` otherwise ("with or without its prefix"). Tested on a 2.0 plant and
  on a hosted design plant (`change_requests`), both Postgres-gated.
- Reader password location: `Core/Plant/ReaderSecretHint` (`FLOWSIM_READER_SECRET_HINT`, default
  "the deployment's private Postgres env file (FLOWSIM_READER_PASSWORD)"), passed to both Connect
  specs (JSON and Markdown) from `WebServices.ReaderSecretHint` (web) and the environment (CLI
  `plant connect-spec`). A hint over 200 characters, with a control character or `|`, or containing
  `FLOWSIM_READER_PASSWORD` when the process has it is not used; the web container logs
  `web.reader_hint_ignored` with the reason only. The 2.0 demo guide template says the same thing
  without a path. Documented in `deployment/web/README.md` and `web.env.example`.
- Backfill warning: `DesignStorySchedule.BackfillGaps` (first occurrence at or after the anchor, or
  `first`'s upper bound not below the backfill) gives a minor preview finding
  `design.story.no_occurrence_in_backfill` at `$.stories[i].recur.first` from
  `DesignFileService.Preview` only (not in `DesignReview.EngineFindings`, so the dormant AI pipeline
  is unchanged). Preview findings gained an optional `code`, set only on this finding. Tested with
  the recurring fixture at a 7-day backfill (gen_start only) and at its own 30 days (none).

**Docs.** Specification and acceptance rewritten (A9-A12 out of scope by the owner's decision of
2026-12-17; new rows A15-A24); release notes and compatibility record for rc.2; `CLAUDE.md`;
handoff (rc.2 status and next steps); `docs/plantsim-mcp.md` and `docs/plant-simulation.md` for the
fixes. KB: `docs/kb/plantsim-mcp.md` written in the MacBook editing copy (git-ignored, not
committed). The KB's own README keeps articles under `docs/kb/90-data-simulator/` and its master
copy is in the Mini's checkout, which was not edited: the owner moves the article there.

**Deviations.** The 2.0 Connect spec and demo guide template changed wording (the password line,
no path): output text only, not the 2.0 engine; the golden outputs are unchanged.

**Found, not changed.** The Mini's `plant-simulator-web` (8480) still runs the 2.0-era image
`flow-data-simulator-web:772c3765668f…` and `GET /api/plants` lists no page plants, so the plan's
"SteelWorks resumes from its snapshot" check needs the owner to say which plants are expected.

**Open (owner approval):** deploy on the Mini (registry backup, image switch, add
`FLOWSIM_READER_SECRET_HINT` to its `web.env`, health, `/mcp` on `jeffs-mac-mini.local:8480`,
CHANGELOG entry); push, CI and tag `v3.0.0-rc.2`; then the pilot (Phase 5). The embedded resources
and `/opt/datasim/notices` inside the image are not checked in a running container.
</implementation-note>
