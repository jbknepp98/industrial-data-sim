---
name: run-demo-plant
description: Prepare and run a demo on a PlantSim plant that is already built - find the latest occurrences of its recurring stories, check the data, and write the presenter's demo guide with times, tags to trend and rows to open; also check a plant's health, pause or resume it, change its stories, or remove it. Use when the user says "prep the demo", "what happened in the plant this week", "is the demo plant running", "write the demo guide", "pause/stop/remove the plant", or names a PlantSim plant before a demo.
---

# Run a demo on a PlantSim plant

The plant was built with `design-demo-plant`. Its stories recur at seeded random times, so
before each demo you find the latest occurrences and build the walk-through around them.

## Rules

- Read-only by default. `stop_plant`/`start_plant` delete nothing. `update_plant` and
  `remove_plant` delete data: say exactly what goes (tables, tag history, Dataset) and send
  `confirm: true` only after the user says yes in this conversation.
- Only plants PlantSim built; never other Datasets, tables or databases.
- Times: tool results are UTC. Present them in the site's local time (the design's
  `site.timeZone`), saying so.

## Prepare a demo

1. `list_plants`: the plant is `live`, `lagSeconds` small, `failures` 0. If not, see
   "Health" below before anything else.
2. `story_moments` with `pastDays: 14`, `aheadDays: 3` (wider if a story recurs rarely).
   For each story take the most recent past occurrence; note if one is happening right now
   (it can be shown live) or comes before the demo date.
3. Check each occurrence in the data:
   - `get_tag_values` with the moment's tags (up to 4 per call) and `hours` covering its
     trend window: the effect is visible;
   - `get_table_rows` on the tables it wrote (`q` with the row's key, for example the change
     ticket or work order id): the rows are there.
4. Write `plantsim-designs/<Simulation>/demo-guide.md` (from the design folder of the plant,
   if it is in this session's folder) and show the user the short version:
   - the opening: the audience's problem in their words (from `brief.md`);
   - per story, in the order that builds to the point: when it happened (local time), the
     trend to open (tags, time window), the rows to open (table, key), what it reveals, the
     red herring and how to rule it out, the question to ask the audience;
   - what is happening live now or next, and when;
   - for Explorer, Connect or Atlas views: the tag names and table names as they appear
     there (Dataset `<Simulation>`, tables `<prefix>_<name>`).

## Health

- `plant_status` gives `state` (`starting`, `backfilling`, `live`, `stopped`, `error`,
  `running_elsewhere`, `not_hosted`), `code`, `message`, `lagSeconds`, `failures` and
  `nextRetryUtc`. `error` usually means the Historian or Postgres was unreachable; it is
  retried with backoff by itself. Report the code and
  message; `start_plant` resumes a stopped plant and catches it up.
- Tools failing outright: the Mini or the `plant-simulator-web` container is down
  (`http://jeffs-mac-mini.local:8480/api/health`); tell the user.

## Change, pause, remove

- **Pause / resume:** `stop_plant` / `start_plant` (it catches up the missed time on start).
- **Change stories or equipment:** edit `design.json` the way `design-demo-plant` writes it,
  `validate_design`, `preview_design`, show what changes, then `update_plant` with
  `confirm: true` after the user agrees that the tables and all tag history are rebuilt
  anchored at now. Names stay the same, so Connect and Atlas keep working.
- **Remove:** after a yes, `remove_plant` with `confirm: true`; `deleteDataset: true` only if
  they also want the Dataset and its tag history gone.
