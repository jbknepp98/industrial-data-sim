# Design checklist

What makes a design look real to someone from the industry and pass `preview_design` the
first time. The format reference (`get_design_format`) is the authority; this is what
designs most often get wrong.

## Realism

- **One industry only.** Equipment, sequence, units, magnitudes, table and column names come
  from the user's industry. No products, units or words borrowed from another plant (and
  nothing copied from an example file).
- **Tables named like the system that holds the record** (a LIMS `sample_results`, a CMMS
  work request, a BMS `alarms`, an ITSM `change_requests`), 4–12 domain tables, snake_case.
  A service plant (data hall, utility) makes no product lots: no held-product table; its
  problems are incidents, alarms, change tickets and work orders.
- **Tags a real historian would hold:** 2–6 per asset plus a few area or site totals,
  15–80 in all, dotted `Area.Asset.Measurement`, units from the built-in catalog.
- **Scale adds up.** Give every asset with a nameplate an attribute `rated<Unit>` (`ratedKW`,
  `ratedKVA`) or `capacity<Unit>` (`capacityTph`, `capacityLpm`); its tags in that unit must
  peak at or below about 110 % of it and reach at least 40 % while running. Site totals sum
  every asset of that kind. A stated capacity (6 MW, 220 t/h) gets a KPI with
  `expect` at 40–110 % of it.
- **The plant runs near its planned rate.** Each stage's rate times yield feeds the next at
  least as fast as it consumes. Producing assets need transitions back to running
  (`buffer('x').level >= 150`, or after a short turnaround) and out of it when starved or
  blocked.
- **Failures:** real failure modes per asset type, plausible MTBF (running hours) and repair
  times, detection minutes, symptoms on the tags that would show them (needed for any
  failure a story degrades).
- **KPIs:** 3–6 the audience tracks, each with `expect: [low, high]` when you know the band.

## Signals

- **Ranges are the instrument's span, not alarm limits.** Every value the formula can give
  (running, idle, down, startup, symptoms, story offsets) must fit: a bath that reads 0 when
  idle needs `[0, 1700]`, never `[1480, 1680]`.
- **Noise inside the running branch** (`self.category == 'running' ? 90 + noise(1.2) : 0`)
  or under `clamp()`, so idle values do not go below 0.
- **Units are checked:** both branches of `?:`, both sides of `+`/`-`, and `min`/`max`/`clamp`
  arguments share a unit, and the result has the signal's unit. Convert with a constant
  whose bracket unit cancels (`signal('Hall.PDU1.LoadKW') * 1.44 [A/kW]`).
- **Story offsets apply in every state.** A `shift`, `hidden_cause` or `red_herring` adds to
  the tag idle and down too: the tag's lowest and highest values plus the offset must stay
  in range. Never shift a tag that rests at 0 downwards.

## Formulas

- At the start of history a tag has no samples: every rule or demand field reading
  `mean()`, `integral()` or `signal()` gets an `else` fallback at the very end of the whole
  formula (`mean('A', 1h) - mean('B', 1h) else 14`), never inside parentheses or per term.
- `mean()` and `integral()` windows are longer than 0 and at most 24 h:
  `integral('Tag', clamp(event.duration, 1m, 24h))`.
- `lookup()` and `latest()` get a default. `row.*` only in update rules.
- Insert keys are unique per event (`event.lot`, `id("WO")`); updates are guarded with
  `when` so they never miss their row.
- Rows written on a recurring story's event are keyed by the occurrence
  (`format('CHG-PDU-{0:000}', event.occurrence)`) or `id("CHG")`, never a fixed text.

## Recurring stories

- `every` is a range (`["10d", "15d"]`) whose lower bound is longer than the story's span
  (latest event's `at` plus its length). A `shift` or `hidden_cause` on a tag needs `hours`.
- `first`'s upper bound below the backfill, so the history already holds an example.
- `hours` and `days` use the site's time zone; leave them wide enough, or preview reports
  `design.story.recur_stale` (the story is crowded out).
- Stories sharing an asset keep `spacing` (default 12 h) apart; two stories on one asset
  with long spans and short `every` crowd each other.
- Ranges in parameters (`"repairMinutes": [180, 360]`, `"offset": [1.2, 2.0]`) vary each
  occurrence, so repeated demos do not look identical.
- Every story must be discoverable: its moments touch the tags and rows a person would open.
  Give events `reveals` text in the audience's words.

## Limits

areas 1–12 · assets 1–60 · signals 1–600 · domain tables 0–30, columns 1–40 · rules 0–200 ·
quality checks 0–30 · stories 1–5, or 1–12 when any recurs, events 1–12 each · KPIs 0–20 ·
backfill 1 h–60 d · ids 1–40 characters starting with a letter; asset ids start upper case,
at most 32 · table name plus prefix at most 63 characters · design file up to 2 MiB.
