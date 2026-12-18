# Interview guide

Questions per round, with the recommended default first, and where each answer goes in the
design file. Ask with the question tool, two to four questions per call. Skip a question
the user already answered; never ask for something you can infer and state as a default.

## Round 1: The demo

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| Who will be in the room? | Plant leadership (plant manager, ops director) · Reliability and maintenance · Quality · IT/OT and data team | stories' `audienceLink`, KPIs, which tables matter |
| What industry and process? | Free text, offer the closest: discrete assembly · batch process (food, pharma, chemicals) · continuous process (metals, paper, energy) · facility or service (data center, utility) | `site.industry`, `areas[].process` |
| What costs them the most today? | Unplanned downtime · quality escapes and holds · slow root cause analysis · data silos between OT and business systems | which stories to propose |
| A recent example of that problem? | Free text | the first story, in their words |
| What should they say at the end? | "That is our plant" · "I can find the cause myself" · "Our systems finally agree" | the order of the demo guide |

Also learn, without a question if it came up: the prospect's real name (keep it out of the
file unless they want it), the date of the first demo, who presents.

## Round 2: The plant

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| Site name? | A generic name you propose (ACME + process, for example "ACME Bottling, Line 3") · Their own name for it | `site.name`, `site.description` |
| Where is it (for local time)? | Their region; propose a city's IANA zone (America/Chicago) | `site.timeZone` (stories' `hours`/`days` use it) |
| Which areas and main equipment, how many of each? | Free text, or offer a typical layout for the industry; attach an equipment list if they have one | `areas`, `assets` (ids like `FIL1`, `CRAH3`) |
| Scale and rhythm? | Propose typical numbers: batch size and cycle time, line rate, heats per shift, MW of IT load | operations, buffers, asset attributes (`ratedKW`, `capacityTph`) |
| Products or materials that move? | Free text; none for a data hall | `materials`, `lots`, genealogy |
| Shifts and crew? | 3 × 8 h · 2 × 12 h · days only | `people.shifts`, roles, about 8–20 people |

Keep the plant as small as the stories allow: 2–6 areas, 8–30 assets, 15–80 tags is the
sweet spot. Equipment no story touches can still exist, but keep it few.

## Round 3: Their systems

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| Which systems do they run? | multi-select: ERP (SAP, Oracle) · CMMS (Maximo, eMaint) · MES · LIMS · BMS / DCIM · ticketing (ServiceNow) | names and columns of `tables.domain` |
| Which records should the demo show? | multi-select by industry: production orders, batch records, quality results, holds or deviations, alarms, incidents, change tickets, shipments, energy readings | 4–12 domain tables + rules |
| Tag naming? | PlantSim's `Area.Asset.Measurement` (default) · their convention mapped onto it | signal `tag` names |

The core tables (assets, asset states, downtime, work orders and their status, people,
skills, materials, lots, genealogy) always exist: do not ask about them.

## Round 4: The stories

Propose 3–4 stories that fit round 1's problems, then refine with the user. For each one
learn: what happens, the first sign on the tags, the rows that record it, what the
audience should conclude, and how often it should come back.

| Pattern | Story kinds | Recurrence default |
| --- | --- | --- |
| Equipment wears out and fails (bearing, pump, fan, compressor) | `degrade` then `fail` on a failure, symptoms on 1–3 tags | every 10–15 days, weekdays, day shift |
| Process drifts until a quality check fails (temperature, fill weight, pH) | `hidden_cause` or `shift` on a tag, then `hold` on the check | every 7–12 days |
| A misleading signal draws the blame (a change ticket, a supplier, an operator) | `red_herring` on a tag + rule rows on `story:<id>.<event>` (a change ticket, an alarm) | together with the real cause |
| Hidden cause tied to material (a new supplier's lot) | rows: a lot attribute that formulas read through `lookup()` | every 2–3 weeks |
| Utility or environment problem (chilled water, compressed air, power) | `shift` on site tags, downtime on several assets | every 2–4 weeks, any day |
| Quality hold and release (lab result, deviation) | `hold` on an operation or material; hold table with release | weekly |
| Planned work done badly or late (PM skipped, wrong skill assigned) | `note` + rules on maintenance events | every 1–2 weeks |

Questions per story:

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| How often should it come back? | Every 1–2 weeks · Every week · Every 3–4 weeks | `recur.every` as a range |
| When may it start? | Weekdays, day shift · Any time · Night shift only | `recur.days`, `recur.hours` |
| Add a red herring to it? | No · Yes, a change ticket / supplier / operator gets blamed | extra `red_herring` event + rule rows |
| What should the rows say? | Propose ticket and alarm texts; keys numbered per occurrence | rules on `story:<id>.<event>` |

At most 5 stories when none recurs, 12 when any recurs; 2–5 is plenty for a demo. Stories
that share an asset never overlap (`spacing`, default 12 h).

## Round 5: History and life

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| How much history should exist? | 14 days · 30 days · 7 days · 60 days | `backfill` (max 60 d); every story's `recur.first` upper bound below it |
| How long will this demo be reused? | Months, keep it evergreen (all stories recur) · One event, then remove it | `recur` on every story or none |
| Plant name? | Propose PascalCase from the site (`AcmeBottling`); 3–40 letters or digits, not in `list_plants` | `simulation`: Dataset name and table prefix (`acmebottling_`) |

## Round 6: After the build

| Question | Options (default first) | Goes to |
| --- | --- | --- |
| Will Connect and Atlas read this plant? | Yes, both · Connect only · Not now | save the integration spec; note the Atlas domain name |
| Atlas domain name and library to reuse? | Propose `<site>-<process>` and an existing library | `brief.md` hand-off notes |
| First demo date and presenter? | Free text | `brief.md`; reminder to run `run-demo-plant` before it |
