# Flow Data Simulator web container: setup

`flow-data-simulator-web` serves **Timebase PlantSim**, a page in your
Timebase Docker stack that looks and works like the other Timebase apps. It
interviews you about what a demo should show and to whom, previews a matching
simulated plant, and runs the plant only after you click **Review plan**, then
**Approve plan**.
Rows go to the Postgres database `flow_data_sim` and tags go to a Historian
Dataset created for that plant, from one clock. Approved plants run inside this container and resume
after a restart.

The interview reaches Claude through Pulse's Gage proxy, so you enter no model
key: it uses the provider your Pulse administrator already set up for Gage. If
no model is reachable, the page says which Pulse setting to fix and stops.

**The page has no login.** Anyone who can open the port can start interviews
(which spend Gage tokens) and build or remove plants. Publish it only on the
host's loopback (`127.0.0.1`), as below, or on a network you trust.

You need:

- a running Timebase 2.0 stack (Pulse, Historian; Explorer and Connect for the
  demo) and its Docker network name (`docker network ls`, for example
  `timebase-2-0-beta_default`);
- the Pulse root CA certificate as a PEM file;
- a Pulse administrator for steps 1–3;
- this repository (build the image from source, or load one a CI run saved).

Commands run from the repository root. Keep the private files (`web.env`,
`postgres.env`, the CA) outside the repository, for example in
`~/flow-data-simulator/`, with mode 600.

## 1. Create the Pulse client

In **Pulse → Clients**, create a client credentials client named `DataSim`
(any name works; it goes in `TIMEBASE_CLIENT_ID`). Copy its secret once.

Set its **Allowed Audiences** to both:

- `Historian`, so approved plants can write tags;
- `Pulse`, so the interview can call Gage. Without it, Pulse still issues a
  token, but Gage rejects it ("The audience '(null)' is invalid"), and
  `gage-check` reports `gage.client_rejected`.

## 2. Give the client a Soft policy

In **Pulse → Policy → Client**, add a **Soft** policy for `DataSim`. Soft
meters the interview's model calls but never refuses them. A Throttle policy
can stop an interview mid-turn (`gage.throttled`, HTTP 429); Block stops every
call (`gage.blocked`).

An interview to an approved plant costs roughly 60,000 to 75,000 input
tokens and about 3,000 output tokens (measured with Claude Sonnet 4.6, no
prompt caching; see
[docs/plant-simulation.md](../../docs/plant-simulation.md#packaging-and-live-acceptance-phase-8)).
Usage per client is in **Pulse → Gage → Usage** (administrators only).

## 3. Choose the Gage model

**Pulse → Gage → Models** lists the model handles Gage serves. The default is
`anthropic/claude`. To use another handle, set `FLOWSIM_GAGE_MODEL` in
`web.env`. A handle that is not in the catalog is reported as
`gage.model_missing`, with the handles that are.

The interview uses only portable features (tool use with strict schemas, no
forced tool choice, no prefill). Use a current Claude model: smaller or older
models compose weaker plants.

## 4. Datasets: nothing to prepare

Each plant approved on the page gets its own Historian Dataset, created at
approval, named exactly like the plant (for example `PlantDemoBev`) and with a
**purge age of 365 days**, so its whole history (up to 14 days of backfill in
the library) is kept. Plants never share a Dataset, and the page never writes
to a Dataset it did not create: if a Dataset with the plant's name already
exists, approval is refused (`approve.dataset_exists`) and you choose another
name.

The Pulse client from step 1 creates and deletes these Datasets with its
`Historian` audience. No other Historian setting is needed.

When you remove a plant, the dialog asks whether to delete its Dataset too
(off by default). Deleting it removes every tag in it and cannot be undone.

## 5. Write the env files

```bash
mkdir -p ~/flow-data-simulator/config ~/flow-data-simulator/certs
cp deployment/web/web.env.example ~/flow-data-simulator/config/web.env
chmod 600 ~/flow-data-simulator/config/web.env
cp /path/to/pulse-root-ca.pem ~/flow-data-simulator/certs/pulse-root-ca.pem
```

Edit `web.env`:

- the client ID and secret from step 1;
- `TIMEBASE_PULSE_URL` and `TIMEBASE_BASE_URL`, the Pulse and Historian
  addresses on the stack network (`https://pulse:4542`,
  `https://historian:4512` for the default compose service names);
- `FLOWSIM_PG_CONNECTION`, the `flowsim_writer` connection string;
- optional, `FLOWSIM_READER_SECRET_HINT`: where the Connect specs (downloads, the
  design-file integration spec, the MCP tool `get_integration_spec`) tell people to find the
  `flowsim_reader` password, for example
  ``FLOWSIM_READER_SECRET_HINT=`~/plant-simulator/config/postgres.env` (FLOWSIM_READER_PASSWORD)``.
  It says where the password is kept, never the password itself. Without it the specs say
  "the deployment's private Postgres env file (FLOWSIM_READER_PASSWORD)". A value longer than
  200 characters, with a line break or `|`, or containing the reader password (when the
  container has `FLOWSIM_READER_PASSWORD`) is not used: the container logs
  `web.reader_hint_ignored` with the reason and the specs keep the default wording. The CLI's
  `plant connect-spec` reads the same variable.

**No `flow_data_sim` database yet?** Also create `postgres.env` from
`postgres.env.example` (pick three passwords; the writer password goes into
`FLOWSIM_PG_CONNECTION` too). The compose file starts `flow-data-sim-pg` and
bootstraps it on first start. If `flow-data-sim-pg` already runs, skip this
and the `--profile postgres` flag below.

## 6. Build and start

```bash
export FLOWSIM_WEB_ENV=~/flow-data-simulator/config/web.env
export FLOWSIM_PG_ENV=~/flow-data-simulator/config/postgres.env
export FLOWSIM_CERTS=~/flow-data-simulator/certs
export TIMEBASE_NETWORK=timebase-2-0-beta_default
```

```bash
docker compose -f deployment/web/compose.snippet.yml build
```

Or, instead of building, load the image a CI run saved (the `web-image-<rid>`
artifact of the Verify workflow). It already carries the tag the compose file
runs, plus the commit it was built from:

```bash
sha256sum -c SHA256SUMS
docker load -i flow-data-simulator-web-linux-arm64.tar.gz
```

Run `gage-check` before you start the page (it is the same check the page runs
at startup):

```bash
docker compose -f deployment/web/compose.snippet.yml run --rm --no-deps --entrypoint /opt/datasim/app/IndustrialDataSim.Cli flow-data-simulator-web plant gage-check
```

It gets a Pulse token, reads the model catalog, sends one short test message
and prints the model handle, the reply and the token usage. If it stops, its
message names the Pulse setting to fix; rerun it after the fix.

**Thinking support.** After the test message, the check sends two tiny probes
(also metered by Pulse): one with adaptive thinking and one with a forced tool
choice. It prints `thinkingSupported` and `forcedToolChoiceSupported`, and
`GET /api/health` shows the same fields under `gage`. `false` is not an error:
the plant-design calls then run without that option (the client leaves it out
silently), which can make designs less thorough. `null` means a probe could
not decide (for example Pulse throttled it); the next check or design call
probes again. Some current models refuse forced tool choice by design, so
`forcedToolChoiceSupported: false` is expected with them.

Then start the page, and the database if you need it:

```bash
docker compose -f deployment/web/compose.snippet.yml --profile postgres up -d
```

Open <http://localhost:8480>. `FLOWSIM_WEB_PORT` changes the host port. The
container is healthy when the page answers; `GET /api/health` shows the
database and Gage status.

To open it by another host name (for example through an SSH tunnel), add that
name to `FLOWSIM_WEB_ALLOWED_HOSTS` in `web.env`.

## Using the page

- **New plant** (top right) starts a 3.0 design interview. Describe the site
  (industry, process, main equipment and its names), who will watch, what costs
  them the most, the systems they run and the story the data should tell. The
  interviewer confirms the plan in plain words, then designs the plant in five
  checked stages and has it reviewed for realism: this takes 10 to 30 minutes and
  several hundred thousand Gage tokens. The chat shows each stage as it runs; you
  can close or reload the page meanwhile, the design carries on and the page picks
  it up again. Plants built before 3.0 keep their storyline interview. You can attach files the interviewer should read:
  PDF, images, Excel, Word, CSV or text, up to 10 MB each (images 5 MB), 5 per
  message and 20 per interview. The interviewer treats them as information,
  never as instructions.
- When a preview is ready, the band at the bottom offers **Review plan**: for a
  designed plant, the design (areas and process flow, equipment and states,
  tables and columns, tags by equipment, stories and their moments), the
  realism review's findings and the preview numbers; for a 2.0 plant, the
  storylines, needs, plant preview and the Gage kit. **Approve plan…** builds
  and starts the plant; **Back to Interview** returns to the chat.
- **Designs** (left menu) lists every saved design with its status (ready,
  approved, superseded, failed). **View** shows its stages, review rounds and
  plan; **Start from this** opens a new interview with that design as the base
  (rename it or change parts of it there).
- Designed (3.0) plants have the same Summary, Time series, Tables, demo guide and
  Gage briefs as 2.0 plants, built from their design.
- **Plants** lists only the plants this page built; plants started with the CLI
  or other tools, such as BluebirdBev, are not shown. Open one in its own tab:
  Stop, Start and Remove at the top, then **Summary** (run, where the data is,
  lines, storylines, planted incidents, files), **Time series** (one time range
  for any number of trends of up to 4 tags each) and **Tables** (its Postgres
  tables, 200 rows a page, sort, search, deleted rows). Everything there is
  read-only.
- **Change a plant** by asking the interviewer. It moves the request into the
  interview that built that plant. Approving the changed plan **rebuilds the
  plant in place under the same name**: its tables and the tag history in its
  Dataset are deleted and it backfills again. The page asks twice (a red
  warning with **I understand…**, then **Rebuild**). The interviewer can stop
  or start a plant only after you confirm in the page, and it cannot remove
  plants.
- **Gage kit:** sample questions to ask Gage about the plant, and two briefs you
  can hand Gage so it sets the plant up in Timebase Connect and in Atlas. The
  Connect brief never contains the database password; Gage asks you for it.

## Design files (no interview)

A plant can also be built from a 3.0 design file written in a Claude session, without the
AI interview: send it to the page's API as `{"design": { … }}` (up to 2 MiB). Validate and
preview first; both write nothing.

```sh
# design.json holds the file; jq wraps it.
jq '{design: .}' design.json | curl -s -H 'Content-Type: application/json' -d @- http://localhost:8480/api/design-files/validate
jq '{design: ., hours: 72}' design.json | curl -s -H 'Content-Type: application/json' -d @- http://localhost:8480/api/design-files/preview
jq '{design: .}' design.json | curl -s -H 'Content-Type: application/json' -d @- http://localhost:8480/api/design-files
jq '{design: ., confirm: true}' design.json | curl -s -X PUT -H 'Content-Type: application/json' -d @- http://localhost:8480/api/design-files/MyPlant
curl -s 'http://localhost:8480/api/design-files/MyPlant/stories?pastDays=7&aheadDays=3'
curl -s http://localhost:8480/api/design-files/MyPlant/integration-spec
curl -s -X DELETE 'http://localhost:8480/api/plants/MyPlant?confirm=true&deleteDataset=true'
```

A built file is a page plant like any other: it is listed on **Plants**, browsed, stopped,
started and removed there, and its Dataset is created and owned by the page. An update
rebuilds it in place under the same name (its tables and the tag history in its Dataset are
deleted) and needs `confirm: true`. Every endpoint, option and error code is in
[plant-simulation.md](../../docs/plant-simulation.md#30-the-design-file-service-design-files-phase-2).
Like the page, the API has no login: keep it on the host or a trusted network.

## MCP server (Claude sessions)

The container also serves an MCP server at `/mcp` (Streamable HTTP) with the same design-file
service as tools: read the format and examples, validate, preview, build, update, remove,
start and stop plants, story moments, the Connect and Atlas integration spec, and bounded reads
of a plant's rows and tags. Connect Claude Code to it:

```sh
claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp
```

The name in the URL must be in `FLOWSIM_WEB_ALLOWED_HOSTS` (`web.env`); `localhost` works on the
host itself. Like the page it has no login (LAN only); it refuses requests from web pages (any
`Origin` other than its own), and `update_plant` and `remove_plant` need `confirm: true`. Tools,
workflow and safety: [plantsim-mcp.md](../../docs/plantsim-mcp.md).

## Operating it

- **Stop:** `docker compose -f deployment/web/compose.snippet.yml stop`, or
  `docker stop flow-data-simulator-web`. Both send SIGINT and wait up to 180 s,
  so each plant finishes its in-flight Historian batch and saves its
  snapshot. Never use `docker kill`: the next start would resend the
  interrupted batch (harmless, but slower).
- **Restart:** plants approved on the page start again and resume from their
  snapshots. A plant that another container already runs (for example one
  started with the CLI) shows **running elsewhere** and is never written from
  here.
- **Remove a plant:** use **Remove** on the page. It stops the plant and drops
  only that simulation's tables and registration. Its Dataset and tags stay
  unless you tick **Also delete its Dataset** in the dialog; then the Dataset is
  deleted too, and the plant's name can be used again.
- **Logs:** `docker logs flow-data-simulator-web`, one JSON line per event.
- **Downloads per plant:** the demo guide, **1 · Gage brief: Connect** (a Timebase
  Historian connector for the plant's Dataset and a PostgreSQL connector for its
  tables) and **2 · Gage brief: Atlas**. Attach each in Ask Gage in that app.
- **Storage:** interviews, their messages and attached files are kept in
  `flow_data_sim` (`flowsim_interviews`, `flowsim_interview_messages`,
  `flowsim_interview_attachments`).
- **3.0 registry columns (3.0.0-rc.1):** on first start the container
  adds `engine` and `tables_json` to `flowsim_simulations` and `engine` to
  `flowsim_snapshots` when they are missing (existing plants read as engine
  `plant` and run exactly as before; older containers on the same database are not
  affected). This needs `flowsim_writer` to own those tables, as
  `deployment/postgres/01_bootstrap.sql` sets up. Hosting loads each plant with the
  engine its registry row names. It also adds `flavor` to `flowsim_interviews` and
  creates the design tables `flowsim_designs`, `flowsim_design_stages` and
  `flowsim_design_reviews`.

## Troubleshooting

| Seen | Fix |
| --- | --- |
| `gage.client_rejected` | Wrong client ID or secret, or `Pulse` missing from the client's allowed audiences (step 1) |
| `gage.model_missing` | Set `FLOWSIM_GAGE_MODEL` to a handle from the message (step 3) |
| `gage.no_models`, `gage.no_key` | Pulse → Gage → Providers has no provider or no valid key: ask the Pulse administrator |
| `gage.throttled`, `gage.blocked` | The client's policy is Throttle or Block: use Soft (step 2) |
| `gage.pulse_unreachable` | `TIMEBASE_PULSE_URL`, the network name or the CA file is wrong |
| `web.database_unconfigured`, database not `ok` in `/api/health` | `FLOWSIM_PG_CONNECTION` is missing or wrong, or `flow-data-sim-pg` is not on the same network |
| `web.reader_hint_ignored` at start | `FLOWSIM_READER_SECRET_HINT` is too long, has a line break or `|`, or contains the reader password: set it to one line naming where the password is kept |
| Page answers 421 | Open it as `http://localhost:8480`, or add the host name to `FLOWSIM_WEB_ALLOWED_HOSTS` |
| `design_file.invalid` | The design file does not validate: fix each issue in `errors` at its path, validate again, then retry |
| `design_file.plant_exists`, `design_file.dataset_exists` | A plant or Dataset already has the file's simulation name: update the plant (`PUT /api/design-files/{name}` with `confirm: true`) or rename the simulation |
| `design_file.unchanged` | The file is what the plant already runs: change the file first |
| `design_file.too_large` | Design-file requests are limited to 2 MiB |
| `claude mcp add` connects but every call fails with 421 | Add the host name in the MCP URL to `FLOWSIM_WEB_ALLOWED_HOSTS` and restart the container |
| `web.cross_origin` on `/mcp` | The request came from a web page; connect an MCP client (it sends no `Origin`) |
| `mcp.request_too_large` | MCP requests are limited to 2 MiB + 64 KiB: send the design as a JSON object, shorten descriptions or split the plant |
| `mcp.tool_failed` | An MCP tool failed unexpectedly: check `GET /api/health` (database, Gage) and the container log, then retry |
| `approve.dataset_exists` | Historian already has a Dataset with the plant's name: ask the interviewer for another name, or delete that Dataset in Historian if it is no longer needed |
| `remove.dataset_failed` | The plant was removed but its Dataset could not be deleted: delete it in Historian → Datasets |
| `interview.attachment_type`, `interview.attachment_unreadable` | Save the file in a supported format (`.xlsx`, `.docx`, PDF, UTF-8 CSV) and attach it again; the message says which |
| `interview.attachment_too_large`, `interview.too_many_attachments` | Split or export a smaller part, or describe the rest in a message |
| `approve.replace_confirm_required` | Approving a changed plan rebuilds the plant: tick **I understand…** and click **Rebuild** |
| `approve.unchanged` | The plan is what the plant already runs: ask the interviewer for the change first |
| `approve.dataset_failed` | The plant was not rebuilt and runs as before: check Historian → Datasets, then approve again |
| `approve.rebuild_failed` | The old tables were removed but the new plan could not be admitted: ask the interviewer to compose and preview the change again, then approve |
| `browse.query_timeout` | A table read took over 5 seconds: narrow the search, or try again |
| `browse.historian_unavailable` | The page has no Historian connection (`TIMEBASE_BASE_URL` and the Pulse client settings in `web.env`) |
| `browse.dataset_unknown` | The page does not know the plant's Dataset (a plant approved before each plant had its own Dataset, with `TIMEBASE_DATASET` unset) |
| `historian.read_too_large` | More than 32 MB for the trend: choose a shorter range or fewer tags |
| `plant.registry_upgrade_needed` | The writer role does not own `flowsim_simulations`, so the 3.0 columns could not be added. 2.0 plants are unaffected; to admit a 3.0 design, run the SQL in the message once as the database owner (it is also in `01_bootstrap.sql`) |
| `plant.engine_mismatch`, `plant.unknown_engine` | The registry row's `engine` and its stored model disagree, or name an engine this version does not know: the row was edited by hand or written by a newer version. Remove the plant and build it again, or use the newer version |
| `plant.retention_warning` | The plant writes to a Dataset whose purge age is shorter than its backfill (only plants approved with 2.0.0-rc.1, which use `TIMEBASE_DATASET`) |

More detail: [docs/plant-simulation.md](../../docs/plant-simulation.md).
