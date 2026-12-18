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
- [x] Build and full suite on the Mini
</automated-verification>
<end-to-end-verification>
- [x] On the Mini test container (port 8481, after the owner confirms the run): connect a Claude
      Code session with `claude mcp add`, list tools, validate/preview/build `PlanTestRecur`, read
      story moments and integration spec, remove it with its Dataset.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("Design files 3: MCP server"), push to the Mini, then Phase 4.
</post-verification>

</plan>

<implementation-note date="2026-12-17">
Two commits. First "Design engine: signal() reads a tag's first sample before it has one" (the
anchor bug Phase 2 found), then "Design files 3: MCP server". Full suite on the Mini: 1740 passing
without a database (1723 before: 10 new in `DesignAnchorTests`, 7 in `PlantSimMcpTests`), and
1740 passing with `FLOWSIM_TEST_PG` (PlantSim's own Postgres, 127.0.0.1:5435), which also ran
Phase 2's hosted round trip for the first time. Nothing on the Mini was started or changed;
the end-to-end item (test container on 8481) is not done: it needs the owner's go-ahead.

**Engine fix.** Root cause: a plant starts at anchor − backfill, which is rarely on every tag's
grid. A tag's first sample is the first multiple of its period at or after the start, and
`signal()` in a tag formula reads the other tag's last sample at or before the instant, so a
1-minute tag reading a 5-minute tag (`Hall3.CH1.PowerKW` reading `Hall3.Site.OutdoorAirC`) failed
with "has no sample yet" for up to four minutes after any start not on a 5-minute boundary. The
engine was wrong, not the design: a design cannot know its anchor. `SignalEngine.ReadAtOrBefore`
now reads the other tag's first sample until that tag has one (at most one period ahead, still a
pure function of its instant). Rules and checks keep reading strictly earlier samples. It also
affected `datacenter-hall.json`; steel and biologics were clean. `DesignAnchorTests` previews all
four examples at odd anchors (and one at midnight) with no run-time issues and no blocking
finding; the Phase 2 preview test now runs at an odd "now" (still a fixed clock, so the test does
not depend on the day it runs). Outputs at aligned anchors are unchanged (every fixture, snapshot
and golden test passes as before).

**Built.** `Web/PlantSimMcp.cs` (16 tools, instructions, error mapping), wired in `WebApp.cs`
(`AddMcpServer` + `WithHttpTransport(Stateless)` + `MapMcp("/mcp")`). SDK
`ModelContextProtocol.AspNetCore` **2.4.0** (published 2026-11-07; 2.4.1 of 2026-12-04 was under
two weeks old), Apache-2.0, with `ModelContextProtocol`/`.Core` 2.4.0 and
`Microsoft.Extensions.AI.Abstractions` 10.11.0 (MIT) as new transitive packages:
`third-party/NOTICES.md` (new) and `third-party/MIT.txt`. `DesignFileService.Start`/`Stop`/
`Describe(name)` (the page's stop/start steps for the MCP tools); `PlantBrowser.Rows` takes a
page size and `Trend` a point limit, `TrendThinning.Thin` a maximum (defaults unchanged). The
format reference and the example designs are embedded in the web assembly (the Dockerfile
already copied both into the build stage). Docs: `docs/plantsim-mcp.md` (new),
`deployment/web/README.md`, `docs/plant-simulation.md` (MCP section; `signal()` first-sample rule),
`docs/plant-design-format.md` (`signal()`), `skills/flow-data-simulator/SKILL.md` rewritten for
the design-file + MCP workflow (the installed copy in `~/.claude/skills` is synced by the owner).

Deviations and decisions:
- **Request guard.** `Refusal` now checks Origin on every method for `/mcp` (GET too); other
  routes as before. `/mcp` takes 2 MiB + 64 KiB (`WebApp.MaxMcpRequestBytes`: the design plus
  the JSON-RPC call), refused with 413 `mcp.request_too_large` on Content-Length before the body
  is read; the design itself is still limited to 2 MiB by the service.
- **Stateless transport** (no sessions; the tools never call back into the client). It is the
  SDK's default for the current protocol revision, set explicitly.
- **Errors.** Every tool returns a tool error with `{"error": {"code", "message"}, "errors"?}`
  (`DesignFileRefusal`, `BrowseRefusal`, `RuntimeFailure` keep their code). New MCP-layer codes:
  `mcp.unknown_section`, `mcp.unknown_example`, `mcp.name_or_design`, `mcp.invalid_format`,
  `mcp.invalid_limit`, `mcp.invalid_hours`, `mcp.tool_failed` (logged with tool and error type
  only), `mcp.request_too_large`; and `browse.bad_page_size`. Four service messages that named only
  HTTP routes now name the MCP tool as well (`plant_exists`, `rebuild_failed`, `plant_not_found`,
  `remove.confirm_required`); codes unchanged.
- **remove_plant** checks `confirm` itself (with an MCP-worded message, same code) before the
  service, which checks it again.
- **Bounded reads beyond the plan.** `get_design_format` without a section returns the contents
  (the reference is 76 KB); `get_example` returns files over 48 KB as an outline to read by
  top-level field (the recurring fixture is 100 KB); `get_table_rows` without `table` lists the
  tables and `get_tag_values` without `tags` lists the tags (the plan had no listing tools).
  `get_table_rows` returns 1-50 rows (default 20); `get_tag_values` 1-4 tags over 1-744 hours,
  200 points per tag.
- **get_integration_spec** returns `{simulation, dataset, built, spec}` (the Atlas starter is
  `spec.atlas`, not repeated) or, with `format: "markdown"`, the Markdown alone.
- **The image** now also copies `third-party/` to `/opt/datasim/notices` (Dockerfile and its
  dockerignore). The image was not built in this phase (Phase 4 builds it): that change and the
  embedded resources inside the container are unverified there; the embedding itself is covered by
  the tests, which read the resources from the built assembly.

Open: the end-to-end check on a test container (above); Phase 4 (version, release notes, KB
article, image). `docs/kb` is not in this copy.
</implementation-note>

<implementation-note date="2026-12-18" topic="end-to-end">
Owner approved the live run ("keep going through phase 4"). Image
`flow-data-simulator-web:3.0.0-rc.1-dev-40c4809` built on the Mini, run as `plantsim-test` on
0.0.0.0:8481 with `~/plant-simulator`'s env and certs on `timebase_default`; health ok, Gage ok.
Driven from the MacBook over the LAN (`http://jeffs-mac-mini.local:8481/mcp`) with a JSON-RPC
script (Streamable HTTP; `claude mcp add` would only add the same client): 16 tools listed;
`get_design_format`, `list_examples`; `validate_design` (a bad `recur` gives
`design.story.recur_invalid` at its path; the fixture renamed `PlanTestRecur` with a 7-day
backfill is valid); `preview_design` 72 h (0 blocking findings); `update_plant` without confirm
refused; `build_plant` → Dataset created, Live in about 5 s (1.47 M points, 956 rows);
`plant_status`, `list_plants`; `story_moments` (past occurrence of `row_c_warm` with trend window,
tags and rows keyed `CHG-PDU-001`; next starts of all three stories);
`get_integration_spec` (Markdown); `get_table_rows` (list, then rows); `get_tag_values`;
`update_plant` with confirm (tables recreated, Dataset emptied, Live again); `remove_plant`
without confirm refused, with confirm and `deleteDataset` removed 16 tables and the Dataset.
Container removed afterwards; the Mini's `plant-simulator-web` (8480) untouched.

Found (fixed in Phase 4): `get_table_rows` needs the prefixed table name (the plain name
`change_requests` is refused); the integration spec names `~/flow-data-simulator/config/postgres.env`
for the reader password, which is not where the Mini keeps it; a recurring story whose `first`
lies beyond the backfill (`gen_start`, first 2-10 d, backfill 7 d) has no occurrence yet when the
plant is built and nothing warns about it.
</implementation-note>
