# PlantSim MCP server

PlantSim's web container serves an MCP server at `/mcp` (Streamable HTTP). A Claude session
uses it to hand PlantSim a plant design file written together with the user, check it, build
and run the plant, prepare demos from its story moments, and get the exact spec to build
Connect and Atlas with their own MCP servers. PlantSim does not build Connect connectors or
Atlas models itself.

The tools are thin: each calls the same in-process service as the page and the HTTP API
(`DesignFileService`, the plant browser, the hosting service), so checks, limits, refusals and
results are the same ([plant-simulation.md](plant-simulation.md#30-the-design-file-service-design-files-phase-2)).
Code: `src/IndustrialDataSim.Web/PlantSimMcp.cs`, wired in `WebApp.cs`. SDK: the official MCP C#
SDK, `ModelContextProtocol.AspNetCore` 2.4.0 (Apache-2.0, [third-party notices](../third-party/NOTICES.md)).

## Connect

On the Mac Mini, PlantSim answers on port 8480:

```sh
claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp
```

The host name must be listed in the container's `FLOWSIM_WEB_ALLOWED_HOSTS` (`web.env`), or
every request is refused with 421 `web.host_not_allowed`. On the same machine,
`http://localhost:8480/mcp` works with the default list. Run `/mcp` in Claude Code to check that
`plantsim` is connected; the server's instructions explain the workflow to the session.

## Plugin for Cowork and Claude Code

`plugins/plantsim/` is a Claude plugin that bundles this server (address asked at install,
default `http://jeffs-mac-mini.local:8480/mcp`) with two skills: `design-demo-plant` interviews
the presenter, writes the design file with them, validates, previews and (after their yes)
builds the plant; `run-demo-plant` prepares each demo from the latest story occurrences and
handles pauses, changes and removal. Install it in Cowork from a zip of that folder; see its
`README.md`.

## Workflow

1. **`get_design_format`** — read the format reference. Without `section` it returns the
   introduction and the list of sections; read the sections you need (`"Top level"`,
   `"Signals"`, `"Stories"`, `"Formulas"`, …) or `"all"` (about 76 KB). `list_examples` and
   `get_example` show complete designs; `recurring-stories-demo` has recurring stories.
2. **Write the design file** with the user in the session.
3. **`validate_design`** — every issue with its code, JSON path and fix. Repeat until valid.
4. **`preview_design`** — runs the plant offline from its history start to now plus `hours`
   (nothing is written) and reports findings with fixes, tables and row counts, tags out of
   range, KPIs against their bands, story occurrences and moments. Fix blocking findings and
   preview again. A minor `design.story.no_occurrence_in_backfill` finding names a recurring
   story that may have no occurrence in the history when the plant is built: lower its
   `recur.first` upper bound below the backfill, or lengthen the backfill (`backfillDays`), so
   the demo has an example of every story on day one.
5. **`build_plant`** — creates the plant's Dataset (named after `simulation`), its tables,
   backfills history and keeps it live. `plant_status` shows backfilling, then live.
6. **`story_moments`** — for demo preparation: which story occurrences happened in the last
   days (rows written, tags to trend, time windows) and which are coming.
7. **`get_integration_spec`** — the Connect mapping spec (tables, columns, keys, incremental
   queries, topics) and the Atlas starter (`spec.atlas`). Build Connect and Atlas from it with
   the Connect and Atlas MCP servers and their skills. The spec never contains the reader
   password; it says where the deployment keeps it (`FLOWSIM_READER_SECRET_HINT`, see
   [deployment/web/README.md](../deployment/web/README.md)). Ask the user to type it into
   Connect themselves.

`get_table_rows` and `get_tag_values` read a built plant's data to check it without the page.

## Tools

Every answer is compact JSON text (camelCase), except the format reference, an example file and
the Markdown spec, which are text. A design file is passed as the JSON object (`"kind":
"plant-design"`) or as a string holding it, up to 2 MiB.

| Tool | Inputs | What it does |
| --- | --- | --- |
| `get_design_format` | `section?` (a heading, its start, or `"all"`) | The format reference (`docs/plant-design-format.md`, embedded in the build): contents, one section, or all |
| `list_examples` | | The example design files: name, simulation, industry, site, size, recurring stories |
| `get_example` | `name`, `section?` (a top-level field) | An example file; one over 48 KB comes as an outline of its top-level fields to read one at a time |
| `validate_design` | `design` | `{valid, issues, …}` at the current time; writes nothing |
| `preview_design` | `design`, `hours` (1-720, default 72) | The offline preview summary (as `POST /api/design-files/preview`); writes nothing |
| `build_plant` | `design`, `backfillDays?` (1-60) | Builds and starts the plant (as `POST /api/design-files`) |
| `update_plant` | `name`, `design`, `confirm` | Rebuilds the plant in place, anchored at now; **drops its tables and tag history**; needs `confirm: true` |
| `remove_plant` | `name`, `confirm`, `deleteDataset` (default false) | Stops the plant and drops its tables and registration; with `deleteDataset` also its own Dataset; needs `confirm: true` |
| `list_plants` | | Every plant PlantSim built, with state, Dataset, lag, rows and points |
| `plant_status` | `name` | One design plant's state |
| `start_plant`, `stop_plant` | `name` | Start or stop hosting (kept across restarts); nothing is deleted |
| `story_moments` | `name`, `pastDays` (0-30, default 7), `aheadDays` (0-30, default 3) | Past and upcoming story occurrences (as `GET /api/design-files/{name}/stories`) |
| `get_integration_spec` | `name` or `design`, `format` (`json` or `markdown`) | The Connect spec with the Atlas starter, for a built plant or a file not built yet |
| `get_table_rows` | `name`, `table?`, `limit` (1-50, default 20), `q?` | The newest rows of a table (physical name such as `myplant_work_orders`, or its name in the design such as `work_orders`), optionally only rows whose text contains `q`; without `table`, the tables with columns and row counts |
| `get_tag_values` | `name`, `tags?` (1-4 full names), `hours` (1-744, default 1) | The tags' values from the plant's Dataset, at most 200 points each (a number tag keeps the low and high of each slice); without `tags`, the plant's tags by area and asset |

Tool annotations: the reading tools are marked read-only; `update_plant` and `remove_plant` are
marked destructive.

## Errors

A refusal is a tool error (`isError: true`) whose text is the service's
`{"error": {"code", "message"}}`, plus `errors` (code, path, message) when a design did not
validate. The message says what to change; the codes are those of the HTTP API (for example
`design_file.invalid`, `design_file.plant_exists`, `design_file.confirm_required`,
`remove.confirm_required`, `plant.not_owned`, `browse.unknown_table`,
`browse.historian_unavailable`), plus the MCP layer's own: `mcp.unknown_section`,
`mcp.unknown_example`, `mcp.name_or_design`, `mcp.invalid_format`, `mcp.invalid_limit`,
`mcp.invalid_hours`, and `mcp.tool_failed` for an unexpected failure (logged as event
`mcp.tool_failed` with the tool and the error type only; check `GET /api/health`, then retry).

## Safety

- **No authentication** (owner decision, December 17, 2026). The MCP server is for a trusted
  LAN, like the page. Publish port 8480 only on the host or a trusted network.
- **Allowed hosts.** `/mcp` answers only on the names in `FLOWSIM_WEB_ALLOWED_HOSTS` (421
  otherwise).
- **No web pages.** `/mcp` refuses any request whose `Origin` header is not the server's own,
  on every method (403 `web.cross_origin`). MCP clients send no Origin; a browser always does,
  so a web page cannot drive the tools, even through DNS rebinding.
- **Confirm.** `update_plant` and `remove_plant` do nothing without `confirm: true`; a session
  should ask the user first. A Dataset PlantSim did not create is never deleted.
- **Limits.** Requests to `/mcp` are limited to 2 MiB + 64 KiB (413 `mcp.request_too_large`);
  a design file to 2 MiB. Reading tools are bounded (rows, points, tags, hours, story windows).
- **Stateless.** The server keeps no MCP sessions; each call stands alone, and the tools never
  call back into the client.
