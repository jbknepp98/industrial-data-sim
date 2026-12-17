<plan title="Phase 1: Recurring stories">

<overview>
Phase 1 of `plan.md`. A story may recur: its events are relative to the occurrence's start, and
occurrences follow one another at seeded random intervals for as long as the plant runs. Existing
one-time stories (events relative to the anchor) behave exactly as before.
</overview>

<context>
Today (`src/IndustrialDataSim.Core/Design/DesignStories.cs`): every story event is at
`AnchorUtc + at`; `ScheduleStories` queues each once; degrade ramps (`storyRamps`), tag effects
(`DesignSignals.cs` `StoryEffect`, built from `design.Stories` at line ~151), `StoryStatus`
(`.active`, `.progress`) and moments (`BuildMoments`) are pure functions of the design and anchor.
Events in the queue are `DesignEvent(Kind, Asset, Target, Index, Version, Minutes)`
(`DesignEvents.cs`); the snapshot serializes the queue (`DesignSnapshot.cs`, `EventDto`) and keys
on `DesignKey()` (includes the stories). Model: `DesignStory`, `DesignStoryEvent`
(`DesignModel.cs` ~335-344). Loader: `DesignLoader.Records.cs` ~198. Format reference:
`docs/plant-design-format.md` "Stories". Every random stream is derived from `PlantDesign.Seed`.
Engine guarantees to keep: a restart replays the same history; replaying further never changes
earlier records; tags are pure functions of time.
</context>

<changes-required>

<change component="Format and loader">
A story may have `recur`:
```json
"recur": {
  "every": ["5d", "9d"],          // required: time between the starts of consecutive occurrences, drawn per occurrence
  "first": ["6h", "3d"],          // optional: first occurrence after the plant's start (default ["0h", every max])
  "hours": ["06:00", "18:00"],    // optional: an occurrence starts only inside this local window (site.timeZone)
  "days": ["mon","tue","wed","thu","fri"], // optional: and only on these local days
  "spacing": "12h"                // optional: quiet gap to any other story occurrence that shares an asset (default 12h)
}
```
In a recurring story every event `at` is `>= 0` and relative to the occurrence start; the
story's span (largest `at`, plus a degrade's `hours` or an effect's `hours`) must be shorter
than `every` min. Numeric parameters may be a range `[lo, hi]`, drawn once per occurrence (only in
recurring stories). A `shift` or `hidden_cause` on a tag in a recurring story needs `hours` (it
must end). Up to 12 stories per design when any recurs (5 otherwise stays). New loader codes,
each with path and fix: `design.story.recur_invalid`, `design.story.recur_negative_time`,
`design.story.recur_span_too_long`, `design.story.recur_needs_end`,
`design.story.invalid_range`. Model: `DesignStoryRecur` on `DesignStory` (null = one-time).
</change>

<change component="Schedule">
**File**: `Design/DesignStorySchedule.cs` (new). A pure, deterministic function of the design
(seed, stories, site time zone) and `StartUtc`: the occurrences `{ story, number, startUtc,
parameters }` up to any instant, generated in time order across all recurring stories (ties by
declaration order), cached and extended on demand. Occurrence n+1 start = occurrence n start +
uniform draw from `every` (seeded by seed, story id, n), then moved to the next allowed
`hours`/`days` window, then later past any occurrence of another story that shares an asset
(target asset, a failure's asset, an operation's asset, a tag's asset) until `spacing` clears.
The first occurrence is drawn from `first` after `StartUtc` so backfilled history has
occurrences too. Parameter ranges drawn from the same seeded stream.
</change>

<change component="Engine">
**Files**: `DesignStories.cs`, `DesignSignals.cs`, `DesignEvents.cs`, `DesignEngine.cs`,
`DesignSnapshot.cs`, `DesignPreview.cs`.
- Queue lazily: a new event kind `StoryOccurrence` queues that occurrence's events and the next
  occurrence's scheduler event. `DesignEvent` gains `int Occurrence = 0` (old snapshots read 0).
- Degrade ramps, tag effects, `story("id").active/.progress` and degrade/fail pairing work per
  occurrence, looked up by time from the schedule (no infinite lists). One-time stories unchanged.
- The `story` event carries `event.occurrence` (1, 2, ...) for rules, so rows written for a
  story can have unique keys; document it. Story failures and holds record story + event +
  occurrence.
- Moments carry the occurrence number; `DesignRunResult` exposes them as today.
- Snapshot: queue and moments with occurrences; bump `DesignEngine.EngineVersion` only if the
  stored shape requires it, keeping `CanResumeFrom` for 3 and 4 when the design has no recurring
  story (test it).
- Preview: list occurrences in the window and add a finding `design.story.recur_stale` if any
  story's gap between occurrences exceeds `every` max + its span (should not happen; guards
  conflicts pushing occurrences too far).
</change>

<change component="Fixture">
Add `examples/designs/recurring-stories-demo.json` (copy of the data-center or biologics fixture,
whichever fits better) with at least three recurring stories: one degrade-then-fail, one hold,
one red herring plus hidden cause that ends; two of them sharing an asset; one story rule writing
rows keyed with `event.occurrence`. Keep the existing fixtures unchanged.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/DesignRecurringStoryTests.cs` (new)
- Loader: each new code with its path; ranges; one-time stories unaffected.
- Determinism: two runs of the fixture to 60 days are equal (rows, tags sampled, moments).
- Resume: snapshots at 7 and 33 days resumed to 60 days equal a straight run.
- Freshness: over a 180-day run, at every hour each recurring story's latest occurrence start is
  within `every` max + span; intervals stay within `every` except where moved by windows/spacing.
- Windows and spacing: every occurrence starts inside `hours`/`days`; occurrences of stories that
  share an asset never overlap and keep `spacing`.
- Effects end: tags return to baseline between occurrences; no rule duplicate-key issues.
- Existing story, snapshot and fixture tests and the 2.0 golden guard unchanged.
</change>

<change component="Docs">
`docs/plant-design-format.md` (Stories: `recur`, relative times, ranges, `event.occurrence`,
codes), `docs/plant-simulation.md` (engine section), `CHANGELOG`/release notes entry pending
Phase 4.
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build and full suite on the Mini; `--filter "FullyQualifiedName~Design"` passes
- [x] 2.0 golden hashes unchanged
</automated-verification>
<end-to-end-verification>
- [x] Print the fixture's 30-day preview: occurrences listed, no out-of-range tags, no rule errors
- [x] Spot-check 3 occurrences of each story: tags move and return, rows keyed per occurrence
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("Design files 1: recurring stories"), push to the Mini, then Phase 2.
</post-verification>

</plan>

<implementation-note date="2026-12-17">
One commit, "Design files 1: recurring stories". Full suite on the Mini: 1715 passing (1700 before;
15 new in `DesignRecurringStoryTests`), the 2.0 golden guard (`PlantGoldenOutputTests`) unchanged,
every existing story, snapshot and fixture test unchanged. Postgres-gated tests were not run (no
`FLOWSIM_TEST_PG`); nothing live was started.

Built: `DesignModel.cs` (`DesignStoryRecur`, `DesignDurationRange`, `DesignNumberRange`,
`DesignStory.Recur`); `DesignLoader.Records.cs` (`recur`, occurrence-relative `at`, ranges, 12
stories when any recurs, the five new codes); `DesignStorySchedule.cs` (new: placement, cached and
extended on demand, `Between`/`Latest`/`Occurrence`, `SpanOf`, `StaleLimit`, `StaleIssues`);
`DesignStories.cs`, `DesignEvents.cs` (`StoryOccurrence` kind, `DesignEvent.Occurrence`),
`DesignEngine.cs`, `DesignMaintenance.cs`, `DesignQuality.cs`, `DesignSignals.cs`
(`RecurringStoryEffect`), `DesignSnapshot.cs` (design key includes `recur`), `DesignPreview.cs`
(`StoryOccurrences`, `design.story.recur_stale`); `FormulaBinder.References.cs` (`event.occurrence`);
Web: the demo guide, plan view and browser tell a recurring story from its latest occurrence (the
guide's `ToDictionary` by event id would have thrown on a second occurrence). Fixture
`examples/designs/recurring-stories-demo.json` (data hall copy, `EvergreenHall3`): `crah3_fan`
(degrade then fail, weekdays 08:00-18:00), `row_c_warm` (red herring plus a hidden cause that ends,
change ticket keyed `CHG-PDU-<occurrence>`), `gen_start` (hold; an added check `gen_start_test` and
table `generator_holds`); the first two share CRAH-3.

Deviations and decisions:
- **Stale limit.** "`every` max + span" is exceeded legitimately whenever a window or spacing moves
  an occurrence (the fixture's crah3_fan: 16.6 days without one against 20 days every max + span, but
  12 of 13 occurrences are moved by its weekday window). The limit is therefore `every` max + span +
  the window's longest closed stretch (+1 h for daylight saving) + one conflicting occurrence (its span
  + spacing). The 180-day test checks every hour against it and that drawn intervals stay within
  `every`, and actual intervals too unless moved. Before a story's first occurrence the gap counts from
  `first` max − `every` max, so a story crowded out from the start is reported.
- **No engine version bump.** The stored shape only gained optional fields (`Occurrence` on queued
  events and armed holds, `StoryOccurrence` on open failure records); occurrences are recomputed from
  the design. Versions 3 and 4 still resume; a test strips those fields from a data-hall snapshot and
  resumes it as version 3 and 4 exactly. The design key appends `recur` only for recurring stories, so
  existing keys are unchanged.
- **Numbering.** `event.occurrence` is 1, 2, ... (1 in a one-time story, so a rule can use it
  regardless); records and moments carry 0 for a one-time story (and old snapshots read 0).
- **Span** also counts a `fail`'s `repairMinutes` (upper end), so stories sharing an asset keep apart
  until the repair; a one-time story's `shift`/`hidden_cause` without `hours` counts as an instant when
  it is used for spacing.
- **`every`/`first`** accept one duration or a range; `first` and `spacing` accept zero (`"0h"`).
  `at` in a recurring story accepts `"6h"` and `"+6h"`. Interval draws are whole minutes.
- **Spacing also applies to one-time stories** sharing an asset (as fixed stretches), not only to
  other recurring stories.
- **Stale finding** is a run-time issue in the preview's `Issues` (path `$.stories[i].recur`), from
  `DesignStorySchedule.StaleIssues`, which Phase 2 can call for any window without a run.

30-day preview of the fixture (anchor 2026-11-23 12:00 UTC): 8 occurrences (row_c_warm 4, crah3_fan
2, gen_start 2; 5 moved), 28 moments, 0 of 62 tags out of range, no duplicates, issues none. Over 180
days: crah3_fan 13 occurrences, row_c_warm 20, gen_start 12; no `recur_stale`.

Open: the page's own stories panel (app.js) shows a recurring story's events at its latest occurrence
but does not yet say it recurs (`recurs` is in the JSON); listing past and upcoming moments is Phase 2.
`docs/kb` (owner's machine, not in this copy) and the release notes are Phase 4.
</implementation-note>
