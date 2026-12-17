<plan title="PlantSim: design files, an MCP and evergreen stories">

<overview>
Turn PlantSim into the one data source for customer demos on the Mac Mini. Plants are designed
as design files in a Claude session (not by the built-in AI interview), handed to PlantSim
through an MCP server in the web container, and run forever: tags and transaction rows from
one engine and one clock, with a catalog of stories that recur at seeded random times, so
every demo always has recent examples and never needs re-anchoring.
</overview>

<context>
Owner decisions (Jeff, December 17, 2026):
- Design files are written together in a Claude session; PlantSim checks, previews and runs
  them. The 3.0 AI interview and design pipeline stay in the code, dormant; their realism gate
  (rc.1 acceptance A9-A12) leaves the release scope.
- Handoff through an MCP server in the PlantSim web container. **No authentication, LAN only**
  (the existing allowed-hosts check); destructive tools need an explicit `confirm`.
- PlantSim keeps its own Postgres (`plant-simulator-pg` on the Mini, `prefix_table` names,
  `row_version` watermark). It does not write to `flow-demo-db`.
- Stories: a series of stories per plant whose occurrence and recurrence are randomized so the
  data stays current ("evergreen").
- PlantSim does not build Atlas models or Connect connectors. It hands the session the exact
  Connect spec and Atlas starter (`get_integration_spec`); the session builds Connect and Atlas
  with their own MCP servers and skills.
- Pilot: a new demo, so no existing ACME demo is touched.

Where work happens: canonical repo `~/dev/plantsim` on the Mini (`ssh mac-mini`), branch
`feature/v3-design-files` from `feature/v3-any-plant` (3.0.0-rc.1, local, never pushed).
Editing mirror on the MacBook: `~/dev/plantsim-edit` (remote `mini`; the Mini repo accepts
pushes to its checked-out branch with `receive.denyCurrentBranch updateInstead`). Build and
test on the Mini: `~/.dotnet/dotnet test tests/IndustrialDataSim.Tests -c Release`.
</context>

<scope>
In: recurring stories in the 3.0 design engine; an HTTP design-file service; an MCP server;
integration spec for Connect and Atlas; docs; a new version; deployment to the Mini's
`~/plant-simulator` on approval; a pilot demo.
Out: writing to `flow-demo-db`; authentication; building Atlas/Connect from PlantSim; changes to
the 2.0 engine or 2.0 plants; removing the AI interview; Collector/OPC UA/MQTT paths.
</scope>

<phases>
1. **Recurring stories** (`phase-1-plan.md`). Format `recur`, seeded schedule, parameter
   ranges, conflicts and spacing, occurrence-aware status, effects, rows and moments. Verified by
   determinism, resume equality and a 180-day freshness test.
2. **Design-file service** (`phase-2-plan.md`). HTTP endpoints to validate, preview, build,
   update, remove, report story moments (past and upcoming) and the integration spec, through the
   same path as the page's Approve. Depends on 1 for moments.
3. **MCP server** (`phase-3-plan.md`). `/mcp` (Streamable HTTP) in the web container with the
   official C# SDK; tools wrap Phase 2. Depends on 2.
4. **Release and deploy** (`phase-4-plan.md`). Version 3.0.0-rc.2, specification and
   acceptance for the new scope, docs and KB, image built on the Mini; switching
   `~/plant-simulator` to it only with the owner's approval. Depends on 3.
5. **Pilot** (no plan file): design a new demo with Jeff in a session, build it through the MCP,
   build its Connect and Atlas side with their MCPs, and watch it stay current for several days.
</phases>

<success-criteria>
- Full suite passes on the Mini after every phase; 2.0 golden outputs unchanged.
- A plant built from a design file through the MCP runs Live on the Mini; every story in its
  catalog has an occurrence within its recurrence window at any time, with no re-anchoring.
- Existing plants (SteelWorks on the Mini) keep running unchanged after the upgrade.
</success-criteria>

</plan>
