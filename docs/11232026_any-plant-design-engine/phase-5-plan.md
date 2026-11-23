<plan title="Phase 5: Engine records, signals, quality and stories">

<overview>
Phase 5 of "PlantSim 3.0" (`plan.md`). Completes the engine: domain tables written by event
rules with formula columns, Historian signals computed from formulas, quality checks and holds,
story events (degrade, fail, shift, hold, red herring, hidden cause) and a design preview. Adds
the data center and biologics fixtures so all three proving worlds run.
</overview>

<context>
Assumes Phase 4: assets, maintenance, materials, buffers, operations, demand and lots run with
exact snapshots. 2.0 reference for pure signals: `PlantSignals.ValueAt` (`PlantSignals.cs:108-170`)
is a pure function of segments, failures and stateless noise; keep that property.
</context>

<changes-required>

<change component="Rules and domain rows">
**File**: `src/IndustrialDataSim.Core/Design/DesignRecords.cs` (new)
**Changes**: Events are matched to rules in declaration order; `when` filters; `key` and `set`
formulas evaluated with `event.*` and `row.*` (the row's current values for updates). Insert of
an existing key or update of a missing one is a design error found in preview
(`design.rule.duplicate_key` / `missing_row`) with the rule path. Rows in the change log as 2.0
does, so `PlantStore` applies them unchanged later.
</change>

<change component="Signals">
**File**: `src/IndustrialDataSim.Core/Design/DesignSignals.cs` (new)
**Changes**: `ISignalSource { IReadOnlyList<DesignTag> Tags; object? ValueAt(tag, utc) }` as a pure
function of the run (segments, operations, buffers, failures with warning ramps, story
effects) and seeded noise. Each tag sampled on its `sample` grid. Values outside `range` are
clamped and counted; the preview reports any tag that left its range (realism check for the
review step).
</change>

<change component="Quality">
**File**: `src/IndustrialDataSim.Core/Design/DesignQuality.cs` (new)
**Changes**: Checks fire on their event or schedule; results per parameter from formulas
(target, low, high); out-of-spec creates a hold row in the named table with release after the
formula's duration and a disposition; emits `quality.result` events for rules and signals.
</change>

<change component="Stories">
**File**: `src/IndustrialDataSim.Core/Design/DesignStories.cs` (new)
**Changes**: Story events at anchor-relative times. `degrade` raises a failure's warning ramp
and shortens its time to failure so it fails near the planted time; `fail` forces a failure;
`shift` changes a parameter, attribute or signal offset for a window; `hold` forces a quality
failure; `red_herring` makes a visible but harmless anomaly (signal excursion, alarm rows) that
correlates in time with the real cause; `hidden_cause` is a change that only shows in a
secondary signal or table (e.g. a scrap supplier change in `heat_chemistry`). `story("x").active`
and `.progress` are visible to formulas. Each event yields "moments" (time, what to look at:
tags, tables, rows) for the preview and the demo guide.
</change>

<change component="Preview">
**File**: `src/IndustrialDataSim.Core/Design/DesignPreview.cs` (new)
**Changes**: Final tables, tag samples on a coarse grid, per-area utilization and downtime,
KPI values from `kpis` formulas, buffer extremes, out-of-range tag report, story moments, row
counts per table. Industry-neutral wording.
</change>

<change component="Fixtures">
**File**: `examples/designs/datacenter-hall.json`, `examples/designs/biologics-suite.json` (new)
**Changes**:
- *Data center:* hall with 2 utility feeds, 2 UPS, 8 PDUs, 6 CRAH units, 2 chillers, 1 generator; materials none (service areas); demand `profile` IT load; signals (UPS load %, PDU kW, CRAH supply/return °C, chilled water supply °C, rack inlet °C, PUE); domain tables `incidents`, `change_requests`, `alarms`, `capacity_snapshots`; story: CRAH fan bearing degradation with a red herring (a planned change on a PDU at the same time) and a hidden cause (chilled water valve stuck).
- *Biologics:* seed train, 2000 L bioreactor, harvest centrifuge, chromatography skid, UF/DF; batch operations with phases; signals (VCD, viability, DO %, pH, temp, glucose g/L, titer); domain tables `batch_records`, `process_steps`, `deviations`, `samples`, `material_lots`, `capa`; story: a media lot change (hidden cause) lowers titer with a DO probe drift as red herring.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignRecordsSignalsTests.cs`, `DesignStoryTests.cs`, `DesignFixtureTests.cs` (new)
**Changes**: All three fixtures run 30 days with zero out-of-range tags and zero rule errors;
rows agree with events (every heat row has its operation; every incident has its asset
downtime); story moments at planted times ± the design's tolerance; red herring and hidden
cause both visible in their named tags or tables; determinism and snapshot-resume exact; 2.0
golden unchanged.
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; `--filter "FullyQualifiedName~Design"`; full suite
</automated-verification>
<end-to-end-verification>
- [x] For each fixture print the preview summary and review it against a short realism checklist written into the test notes (units, magnitudes, rhythms, correlations)
- [x] Spot-check 20 rows per domain table per fixture for internal consistency (timestamps ordered, statuses legal, keys linked)
- [x] Grep the three previews for beverage words (`case`, `sku`, `brix`, `filler`): none

**Verification Agent Team** runs the items above and reports per item.

Done (November 23, 2026): Design/Formula/golden filter (441) and the full suite (1605)
pass; 2.0 golden hashes unchanged. Previews (`FLOWSIM_DESIGN_DUMP=<dir>`, test
`RunsThirtyDaysWithNoTagOutOfRangeAndNoRuleOrFormulaErrors`) reviewed against the
realism checklist in `DesignFixtureTests`' notes: steel 18 tables / 39,145 rows / 27
tags, data hall 15 / 3,170 / 62, biologics 17 / 200 / 36; 0 tags out of range, 0 issues;
7, 6 and 4 story moments at their planted times. 20 rows per domain table checked by
`TwentyRowsPerDomainTableAreConsistent`; no beverage words in the three previews.
30-day runs: steel ~1.8-3 s (0.5 s without rules: integral/mean read ~600k samples),
data hall ~1.4 s, biologics 0.1 s; previews 1-6 s.
Deviations, with reasons: a timeline (`DesignTimeline.cs`) records history per asset,
buffer, failure and table so tags are pure at any instant, during the run and after;
engine-time `signal()`, `mean()`, `integral()` read samples strictly before now (final);
`previous()`/`sumLast()` in tags replay the tag's grid from the start of the previous
UTC day; a failing tag formula publishes no sample (not "last good", which is order
dependent); warning segments now start where the ramp begins (a symptom no longer
creeps up over days; planted failures show no ramp); after a batch ends the asset's
conditions are checked before the next batch starts (`culture -> turnaround when
op.done`); story parameters are a fixed vocabulary per kind with new loader codes
(`design.story.invalid_target`, `unknown_parameter`), steel's story params renamed
(`offset`, `rampHours`, `amplitude`); hold tables need an engine-fillable column
(`design.quality.hold_table_columns`) and hold keys share `id()` counters; story `fail`
retries while the asset is out of service and is recorded with `Story`, not `Planted`;
rule/quality/KPI identities are id-based; steel fixture fixes (noise moved inside
running branches, power only while the batch processes, `slab_charged` guarded,
coils credited to `event.order`); DC IT load is a 15-minute `profile` into
`capacity_snapshots`; biologics titer follows its batch's medium lot through
`lookup()`; snapshot version 3 keeps 74 h of timeline and rows by need (steel ~4 MB).
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 5: records, signals, quality, stories, preview"), then Phase 6.
</post-verification>

</plan>
