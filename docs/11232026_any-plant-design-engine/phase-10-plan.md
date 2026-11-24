<plan title="Phase 10: Downstream views from the design">

<overview>
Phase 10 of "PlantSim 3.0" (`plan.md`). Everything that describes a plant after it is built
works from the design instead of the 2.0 fixed tables: the plant browser Summary (story
paragraph, key numbers, animated flow, timeline, records), the demo guide, the Gage prompts and
the Connect and Atlas briefs.
</overview>

<context>
Assumes Phase 9: 3.0 plants are built and hosted from the page. 2.0-specific code to branch
around (keep for 2.0 plants): `PlantBrowser.Summary/Series/Overview` (`Web/PlantBrowser.cs:71-129, 238-259, 329-367`),
`app.js` `renderSummary`, `plantStory`, `flowSvg`, `timeline` (`:1004-1158`),
`DemoGuide.cs:44-175`, `DemoGuide.Gage.cs:37-188`, `PlantConnectSpec.cs:18-126`.
Generic and reused as is: `/tables`, `/rows`, `/series`, `/trend`, `ReadOnlyQuery`.
</context>

<changes-required>

<change component="Browser API">
**File**: `Web/PlantBrowser.cs`
**Changes**: For `engine = design`: Summary from the design (site, industry, areas, assets with
type and category states, materials, buffers, KPIs, stories, audience); Series grouped by area
and asset; Overview reads core `downtime_events` and `asset_states` (industry-neutral columns),
buffer levels and KPI tags; story moments with their times.
</change>

<change component="Summary page">
**File**: `wwwroot/app.js`, `styles.css`
**Changes**: Same layout as the 2.0 Summary the owner approved (paragraph, key numbers, flow,
timeline, records), drawn from the design: the flow diagram follows areas and buffers (material
moving between areas, buffer fill shown), animated tokens labeled by material (heats, slabs,
coils; power; batches), no bottles; the timeline colors unplanned downtime, planned work and
story moments; the paragraph says what the plant makes or serves in its own words.
</change>

<change component="Demo guide and Gage kit">
**File**: `Web/DemoGuide.cs`, `DemoGuide.Gage.cs`, `src/IndustrialDataSim.Core/Design/DesignConnectSpec.cs` (new)
**Changes**: Demo guide from the design's stories and moments (what to show, which tags and
tables, the red herring and the reveal). Gage prompts from the design's tables and KPIs. Connect
brief: the Historian connector for the plant's Dataset and the Postgres connector with one query
topic per table (core + domain) and template topics keyed by each domain table's key; foreign
keys from rules and column names. Atlas brief: site, areas, assets (by type), sensors (tags with
units), materials and lots, people; bindings to the two connectors.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/BrowseTests.cs`, `WebTests.cs` (extend), `DesignGuideTests.cs` (new)
**Changes**: For each fixture: Summary, overview, guide and briefs build; no beverage words for
steel, data center, biologics; every table in the Connect brief exists; every tag in the Atlas
brief exists; 2.0 browse and guide tests unchanged (Gallo-like plant still shows its Summary).
</change>

<change component="Docs">
**File**: `docs/plant-simulation.md`, `docs/plant-design-format.md` (what the views read)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; full suite
</automated-verification>
<end-to-end-verification>
Owner confirms the live run first.
- [x] Build `PlanTestSteel`, `PlanTestDC`, `PlanTestBio` from the fixtures on the test container; in Chrome check Summary, Time series and Tables for each (flow animation, timeline, story moments)
- [x] Download the demo guide and both Gage briefs for steel; check table and tag names against the database and Historian
- [x] Gallo's Summary on 8480 unchanged
- [x] Remove the three PlanTest plants and their Datasets

**Verification Agent Team** runs the items above and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 10: views, guide and briefs from the design"), then Phase 11.
</post-verification>

</plan>

<implementation-note date="2026-11-24">
Commits `4811bab` (code, docs, tests), `65d8443` and `c85e073` (Summary polish found in the live run),
then this note. Full suite 1694 passing (1668 before: 21 new `DesignGuideTests`, 3 new
`DesignPipelineTests`, 2 changed `DesignWebTests` assertions); the 2.0 golden guard
(`PlantGoldenOutputTests`) is part of it and passed unchanged. Postgres-gated tests were not run
(no `FLOWSIM_TEST_PG` in this session); the extended `ADesignIsApprovedAndHosted…` web test covers
the browse and download endpoints there, and the live run below covered them against the real database.

What was built (details in `docs/plant-simulation.md`, "3.0: views, guide and briefs from the design"):
`Core/Design/DesignConnectSpec.cs` (tables with keys, units, references from core relations, rules
and key names; record templates; Atlas properties and starter; the runtime now takes its design
tables from it), `Web/PlantBrowser.Design.cs` (Summary, Tables, Rows, Series, Trend, Overview for
engine `design`; every view branches on the engine first), `Web/DesignInsights.cs` (offline run to
the delivery point, cached 5 min per plant/model/anchor: KPIs, buffer levels, asset states, story
moments as they happened), `Web/DemoGuide.Design.cs` (demo guide, Gage prompts, Connect and Atlas
briefs), the design Summary in `app.js`/`styles.css`, and the two hardening items: a KPI still
invalid after the signals stage's repairs is dropped as a minor `pipeline` finding (stage row
`mode: kpis_dropped`, progress text, review input; checked first that nothing references KPIs:
no formula function, story target, rule or check names one, and the engine never evaluates them),
and the `design.formula.unit` message for a count left in a ratio (h/each) with both units, how to
divide by a count (`x / (n / 1 [each])`) and a rewrite.

Live (test container `flow-data-simulator-web:3.0-dev-*` on 127.0.0.1:8481, `docker run` with the
8480 env file, certs and network, against flow-data-sim-pg; removed afterwards with its three image tags):

| Item | Result | Evidence |
| --- | --- | --- |
| Build the 3 plants from the fixtures | pass | Fixtures imported as saved designs (see deviations), Start from this, one interviewer turn each (`preview_plant` only, no `design_plant`), Approve: engine design, own Datasets, 18/15/17 tables; all Live in about 2 min; survived two SIGINT restarts (`plant.snapshot_resumed` x3 each) |
| Summary, steel | pass | Paragraph from the site description; KPIs 25 heats/day, caster 100 %, yield 85.7 %, FM1 MTTR 193 min; flow rows Melt Shop / Slab Caster / Hot Strip Mill with tanks (ladle_queue 48 %, slab_yard 21 %) and tokens "liquid steel", "slab", "heated slab"; FM1 badge 6, CC1 badge 1; timeline 46 stops and the 7 moments; no Historian or insight problem |
| Summary, data hall | pass | PUE 1.27 (expected 1.20-1.80), IT load 1,192 kW, 8 incidents; Electrical row "power", Mechanical row "heat" (after polish); PDU A3/B3 red-herring badges, CRAH-3 badge 5; future moment (+8 h) hollow on the timeline |
| Summary, biologics | pass | 2 batches, 9.0 kg drug substance, titer 3.79 g/L; tokens "seed culture", "clarified harvest"; Site lane for the medium-lot moment (a material target) |
| Time series, Tables (all three) | pass | Steel EAF1 power and current trends, DC utility voltages; heats 736 rows, incidents searchable ("CRAH"), batch_records 2 rows |
| Dark, light, phone width | pass | Dark (system) and light (`data-theme`) readable; 375 px (Browser pane emulation): no horizontal overflow, KPI grid wraps, flow scales down like the 2.0 flow |
| Steel guide and both briefs vs database and Historian | pass | 18 table names, all in `pg_tables`; 27 tag names, all among the 27 user tags of Dataset PlanTestSteel; the 6 rows named (DT-/WO-000022, 32, 45) exist with FM1 and the guide's times; the reveal tag ChockLubePressureBar reads 2.81 bar |
| Gallo unchanged | pass | Gallo Live on 8480 throughout, no errors in its log; `/api/browse/Gallo` (+ tables, series, overview) from the new code equal to 8480's on every stable field; demo guide, both briefs, prompts and connect spec byte-identical apart from time lines; screenshots identical |
| BluebirdBev untouched | pass | bluebirdbev-plant not restarted (up 13 h), its 23 tables unchanged |
| Remove with Datasets | pass | 18 + 15 + 17 tables dropped, Datasets deleted; table counts per prefix and the Historian Dataset list equal to the baseline taken before the run |

Deviations and findings:
- **No page or API path imports a design JSON.** The three fixtures were inserted as saved designs
  (`flowsim_designs`, status ready, simulation renamed to PlanTestSteel/DC/Bio, note "Imported from
  examples/designs/… for the Phase 10 live check") with one SQL insert, then went through the real
  page path (Start from this, preview, Approve). The preview needed one interviewer turn each
  (about 3 short Gage calls in all, no design calls). The three design rows (now approved) and their
  interviews stay stored, like Phase 9's; the CLI route was not used because the page lists only
  plants approved from its own interviews.
- The live run found and fixed (commits `65d8443`, `c85e073`): integer KPIs shown with decimals;
  story titles and material names lower-cased (CRAH, N-1); "N slabs rows"; a buffer feeding the next
  area placed mid-row; the data hall's cooling row labeled "power" (now by the majority of tag units);
  timeline tips near the right edge widened the page by 256 px (now open inwards; the 2.0 timeline
  has the same CSS and was left as it is, so Gallo looks exactly as before).
- The old 8480 container listed the PlanTest plants as "running elsewhere" while they existed (shared
  database); it never touched them.
- Opening the page creates an empty interview per browser load (existing behavior); a few were made.
- The insight reruns the plant's whole history every 5 minutes while its Summary is open (0.1-1.9 s
  here for 30 days); its cost grows with the plant's age.

For Phase 11:
- Snapshot growth: not measured here (the plants ran 30 days of backfill and a few minutes live). The
  steel snapshot check (90 days under 8 MB) still has to be run; the insight's run time on a 90-day
  steel plant should be measured at the same time.
- The three live AI designs (steel, data hall, biologics) are still required; none was run in this
  phase. The KPI drop and the count-unit hint address the steel failure of hardening pass 2 but are
  verified only by scripted tests. A design whose stories lack `reveals` gives a thinner guide: the
  stories prompt should ask for `reveals` on every event the presenter explains.
- KB articles (`docs/kb`) for the 3.0 Summary, guide and briefs are not updated yet.
</implementation-note>
