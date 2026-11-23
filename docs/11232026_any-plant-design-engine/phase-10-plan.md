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
- [ ] Build; full suite
</automated-verification>
<end-to-end-verification>
Owner confirms the live run first.
- [ ] Build `PlanTestSteel`, `PlanTestDC`, `PlanTestBio` from the fixtures on the test container; in Chrome check Summary, Time series and Tables for each (flow animation, timeline, story moments)
- [ ] Download the demo guide and both Gage briefs for steel; check table and tag names against the database and Historian
- [ ] Gallo's Summary on 8480 unchanged
- [ ] Remove the three PlanTest plants and their Datasets

**Verification Agent Team** runs the items above and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 10: views, guide and briefs from the design"), then Phase 11.
</post-verification>

</plan>
