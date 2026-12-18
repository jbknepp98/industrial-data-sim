---
name: flow-data-simulator
description: Design a simulated plant for a Timebase demo or PoC together with the user as a PlantSim design file, then validate, preview, build and run it through the PlantSim MCP server, where transactions (orders, work orders, quality results, holds, downtime) and Historian tags come from one engine and one clock and recurring stories keep the data current. Use when the user wants to create, preview, build, run, change, check or remove a demo plant, manufacturing simulation, synthetic plant data, or simulated SQL records plus Historian tags for Timebase, for example "build a demo plant for a bottling customer", "simulate a data hall with a fan that keeps failing", "add a quality hold story to the plant", "what happened in the demo plant this week", or "spin up simulated data for Atlas and Connect".
---

# PlantSim (Flow Data Simulator): design files through MCP

PlantSim runs simulated plants for Timebase demos. One deterministic engine and one clock
produce both:

- the plant's **transaction tables** in PlantSim's own Postgres (`flow_data_sim`, tables
  `<prefix>_<table>`): orders, work orders, quality results, holds, downtime, whatever the
  design declares;
- its **Historian tags**, written to the plant's own Dataset (named after the plant).

A plant is a **design file** (JSON, `"kind": "plant-design"`) that you write with the user in
this session. PlantSim checks it, previews it, builds it and keeps it running live. **Stories**
(a failure with its warning signs, a drift, a quality hold, a red herring) can **recur** at
seeded random times, so every demo always has recent examples and the plant never needs
re-anchoring.

PlantSim does **not** build Connect connectors or Atlas models. It hands you the exact spec
(`get_integration_spec`); build them with the Connect and Atlas MCP servers and their skills.

## Connect to PlantSim

Look for the `plantsim` MCP tools (`get_design_format`, `validate_design`, …). If they are
missing, the user adds the server (it runs in the PlantSim web container on the Mac Mini):

```bash
claude mcp add --transport http plantsim http://jeffs-mac-mini.local:8480/mcp
```

If calls fail with 421 `web.host_not_allowed`, the host name is not in the container's
`FLOWSIM_WEB_ALLOWED_HOSTS`; tell the user (it is a deployment setting, not yours to change).
The tools, inputs and errors are in the repository's `docs/plantsim-mcp.md`; the format is
`docs/plant-design-format.md` (also served by `get_design_format`).

## Rules (owner decisions; do not relax them)

- **Ask before anything that drops data.** `update_plant` rebuilds a plant in place (its tables
  and the tag history in its Dataset are deleted); `remove_plant` drops its tables and, with
  `deleteDataset`, its Dataset. Both need `confirm: true`: send it only after the user says yes
  in this conversation, naming the plant and what goes.
- **Preview before building**, and show the user the preview summary. Build only after they
  approve.
- **PlantSim owns only its own plants.** Never touch tables, Datasets or plants PlantSim did
  not create (other demos, `flow-demo-db`, other Datasets). PlantSim writes to its own Postgres,
  never to `flow-demo-db`.
- **Test names.** Plants built only to try something are named `PlanTest…` and removed after.
- **Never print secrets.** Connect credentials are the user's to enter; say where they are,
  never what they are.

## 1. Understand the demo

Before writing anything, agree with the user on:

1. **Audience and problem:** roles, industry and product, and the one or two problems that cost
   them the most (with a recent example).
2. **Their systems:** ERP/CMMS, MES/LIMS, historian/SCADA, so tables and names feel familiar.
3. **The stories** the data must tell, each as a moment the presenter can point at: what
   happens, which tags show it first, which rows record it, how often it should recur
   (for example "the CRAH-3 fan degrades and fails about every two weeks, on a weekday").
   Include one red herring if the audience likes to investigate.
4. **The plant:** a simulation name in PascalCase (it names the Dataset and the table prefix),
   site and equipment names that feel like theirs, and only the areas the stories need.

Use the question tool when available, with a recommended default first. Never use real
people's names unless the user gives them.

## 2. Write the design file

1. `get_design_format` (no section) for the contents, then read the sections you need: at
   least "Rules for the whole file", "Top level", "Assets", "Tables", "Signals", "Stories" and
   "Formulas".
2. `list_examples` and `get_example` show complete designs. `recurring-stories-demo` shows
   recurring stories; large examples come as an outline, read them a field at a time. Use them
   for shape, then write the user's plant, not a copy.
3. Write the file in the working folder (for example `designs/<Simulation>.json`) so the user
   keeps it under version control. Give recurring stories a `recur` (`every`, `first`,
   optional `window` and `spacing`) so they repeat.

## 3. Validate and preview

1. `validate_design` with the file. Fix every issue at its JSON path and validate again until
   `valid` is true.
2. `preview_design` (default 72 hours ahead). Fix every **blocking** finding (each has a fix),
   tags out of range, KPIs outside their band and run-time issues, then preview again.
3. Summarize for the user: tables and row counts, KPIs, the story occurrences in the window and
   when the next ones come. Ask them to approve or change it; iterate.

## 4. Build and watch

- `build_plant` with the approved file (optionally `backfillDays`, 1-60). It creates the
  Dataset, the tables, backfills history and goes live.
- `plant_status` until `state` is `live` (backfilling takes seconds to minutes). `list_plants`
  shows every PlantSim plant.
- Check the data without the page: `get_table_rows` (no table: the table list) and
  `get_tag_values` (no tags: the tag list; up to 4 tags, 200 points each).

## 5. Prepare a demo

`story_moments` (for example `pastDays: 7`, `aheadDays: 3`) lists each story's recent
occurrences with when they happened, the rows they wrote, the tags to trend and the time
window, plus what is coming. Turn it into a short demo guide for the presenter: what to show,
in which order, and what each moment means for the audience's problem.

## 6. Connect and Atlas

`get_integration_spec` (`name`, or `design` for a plant not built yet; `format: "markdown"` for
a readable version) gives the Connect mapping spec (tables, columns, keys, incremental queries
on `row_version`, topics) and the Atlas starter (`spec.atlas`: types and instances). Build them
with the Connect and Atlas MCP servers and their skills (for example `timebase-atlas:build-domain`
and `timebase-atlas:map-instances`). The Connect reader login is the user's to enter.

## Changing, stopping and removing

- **Change a plant:** edit the file, validate and preview it, show the user what changes, then
  (after they confirm the rebuild) `update_plant` with `confirm: true`. Same name, fresh
  history anchored at now. An unchanged file is refused.
- **Pause:** `stop_plant` / `start_plant`. Nothing is deleted; it catches up on start.
- **Remove:** after the user confirms, `remove_plant` with `confirm: true`, and
  `deleteDataset: true` only if they want the tag history gone too.

## Other ways in

- **The web page** (`http://<host>:8480`) lists, browses, stops, starts and removes the same
  plants. Its built-in AI interview still exists but is not the way plants are designed now.
- **The HTTP API** (`/api/design-files`, same service) and the **CLI** (`plant validate`,
  `plant preview`, 2.0 `plant compose`/`build`/`run`) remain for scripts and for 2.0 plants;
  see `docs/plant-simulation.md` and `deployment/web/README.md`.
