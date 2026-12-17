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
- [ ] Full suite on the Mini on the version commit
- [ ] (approval) Mini switched; SteelWorks Live; MCP answers; health ok
- [ ] (approval) push and tag `v3.0.0-rc.2`, CI green
</success-criteria>

</plan>
