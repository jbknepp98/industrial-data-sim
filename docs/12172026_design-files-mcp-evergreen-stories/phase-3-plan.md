<plan title="Phase 3: MCP server">

<overview>
Phase 3 of `plan.md`. An MCP server at `/mcp` (Streamable HTTP) in the PlantSim web container so a
Claude session can hand off design files and run plants. No authentication (owner decision): LAN
only through the existing allowed-hosts check; destructive tools need `confirm: true`.
</overview>

<context>
Assumes Phase 2 (`DesignFileService`). Use the official C# SDK (`ModelContextProtocol.AspNetCore`,
latest stable at least two weeks old; record it in `third-party/` notices with its license).
The request guard's same-origin rule applies to browsers; MCP clients send no Origin. The MCP
endpoint must still refuse hosts not in `FLOWSIM_WEB_ALLOWED_HOSTS`, and refuse any request that
carries an Origin header other than the page's own (DNS-rebinding protection).
</context>

<changes-required>

<change component="Server">
**File**: `Web/PlantSimMcp.cs` (new), wired in `WebApp.cs`. Server name `plantsim`, instructions
that explain the workflow (get the format, validate, preview and fix, build, then read
`get_integration_spec` to build Connect and Atlas with their own MCP servers). Tools (each with a
plain description, JSON-schema inputs and the service's errors as tool errors with the fix):
- `get_design_format` → `docs/plant-design-format.md` (in the image; optionally a section).
- `list_examples` / `get_example(name)` → `examples/designs/*.json`.
- `validate_design(design)`; `preview_design(design, hours)`.
- `build_plant(design, backfillDays?)`; `update_plant(name, design, confirm)`;
  `remove_plant(name, confirm, deleteDataset)`.
- `list_plants`; `plant_status(name)`; `start_plant(name)`; `stop_plant(name)`.
- `story_moments(name, pastDays, aheadDays)`.
- `get_integration_spec(name | design)`.
- `get_table_rows(name, table, limit, q?)` and `get_tag_values(name, tags, hours)` (read-only,
  bounded) so a session can check data without the page.
`design` inputs accept the JSON object or its text, up to 2 MiB.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/PlantSimMcpTests.cs` (new): an in-process MCP client
(SDK) against the test server: tools listed with schemas; validate/preview/build/update/remove
round trip with the scripted stores; confirm required; host not allowed refused; foreign Origin
refused; large design accepted.
</change>

<change component="Docs">
`docs/plantsim-mcp.md` (new: connecting with
`claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp`, tools, the
design-in-a-session workflow, safety notes), `deployment/web/README.md`, `docs/plant-simulation.md`.
Update the skill `skills/flow-data-simulator/SKILL.md` to the design-file + MCP workflow (keep the
installed copy in `~/.claude/skills` in sync).
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [ ] Build and full suite on the Mini
</automated-verification>
<end-to-end-verification>
- [ ] On the Mini test container (port 8481, after the owner confirms the run): connect a Claude
      Code session with `claude mcp add`, list tools, validate/preview/build `PlanTestRecur`, read
      story moments and integration spec, remove it with its Dataset.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("Design files 3: MCP server"), push to the Mini, then Phase 4.
</post-verification>

</plan>
