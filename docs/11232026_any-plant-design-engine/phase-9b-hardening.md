# Hardening (between phases 9 and 10)

Date: 2026-11-23. Branch `feature/v3-any-plant`, after `e3874fa`.

## Why

Across six live designs (Phase 8 steel x3 and data hall x2, Phase 9 data hall) the second
realism review always came back `revise`. The recurring blocking cause was tags out of
range (noise and story offsets outside the declared `range`), plus formula run-time
errors. Prompt changes had not fixed it. Phase 9 also showed the interviewer resuming
failed designs without asking, two identical rules writing a duplicate row every hour
(called minor by the reviewer), and a cost of 0.5-1.1 M input tokens and 20-40 minutes
per design.

Goal: a clean review (`pass`, or only non-blocking findings) as the normal result, using
deterministic code rather than more prompt text, without hiding a real modelling error.

## What changed

1. **Range repair in code** (`Interview/Design/DesignRangeRepair.cs`, used by
   `DesignPipeline.Review` on every round). Option (a) of the brief: after the preview,
   an excursion of at most 15 % of the declared span is repaired; physical limits stay
   physical (a range starting at or above 0 never goes below 0, except degC/degF; `%`
   never past 0-100). Inside the limits the range is widened to the observed extreme
   plus 2 % of the span, rounded outward. Past a physical limit the formula is clamped
   there, with the signal's noise moved inside the clamp. The repaired design must load
   and its new preview must show each fixed tag in range, else the fix is dropped and
   the tag stays a finding. Kept fixes: an `amended` signals row (`by: range_repair`),
   a `design.stage` event `amended`, a section of the review message, `fixes` in the
   review's findings_json and `rangeFixes` in the design_plant result. Preview, engine
   findings and review input all come from the repaired design.
   Option (b), a static bound check at signals validation, was not built: formulas are
   arbitrary, so a static bound is loose or wrong; the preview is exact and fast.
2. **Resume guard** (`InterviewTools.Design.cs`): after a failed `design_plant`, another
   call before the user types a message is refused (`tool.resume_needs_user` for
   `based_on_design` = the failed design, `tool.redesign_needs_user` otherwise). Tracked
   in `Needs.failedDesigns` with the user-message count (`ToolContext.UserMessages`).
   The failure hint and the 3.0 prompt now say to ask the user.
3. **Duplicate rows are blocking engine findings** (`DesignReview.DuplicateRuleFindings`,
   `DesignPreviewReport.Duplicates`): a rule identical to an earlier one (key ignored
   for inserts), an event writing the same key of a table twice, or two rules inserting
   identical rows for one event. Sent to the stage that owns the later rule.
4. **Cost.** Pulse's Gage proxy passes prompt caching through (live probe: a 12,290-token
   system prompt was written by the first call and read by the second). Stage calls mark
   the system prompt, the first message and the newest user message; the review marks
   its system prompt only (after the live run showed 36k tokens of cache writes for a
   review that was never retried) and sends the design as compact JSON (31-39 % fewer
   characters). `GageMessageRequest.CacheSystem` is the new client option.
5. Tests: `DesignPipelineTests` (range repair rule and pipeline integration, duplicate
   rules static and from the preview, the three example designs clean, cache
   breakpoints, the resume guard in an interview) and `GageClientTests` (cached system
   block on the wire; live caching probe gated by `FLOWSIM_TEST_GAGE=1`).

## Live results

One live design (owner's Pulse, `anthropic/claude`, the Phase 8 data hall brief,
`PlanTestHall`, stored in `flowsim_design*` as design `55eb1688`; no plant hosted):

| Run | Verdict | Blocking findings (final) | Time | Calls (o/a/t/s/st/review) | Tokens in / out |
| --- | --- | --- | --- | --- | --- |
| Data hall (this pass) | `revise` (round 1; the revision failed at stories, so the design as first reviewed was kept) | 4, all from the reviewer, **none from the engine**: PUE 5.33 (IT load tag sums only 3 PDUs, about 0.9 MW of a 6 MW hall); total IT load too small; CH2 supply temperature at return temperature while in standby; a story points at a `work_orders` domain table that does not exist | 18.0 min | 1/2/2/3/4/1 | 0.48 M total input (289 uncached + 209,692 cache reads + 272,341 cache writes), about 0.36 M input-equivalent at cache prices / 89k out |
| Earlier, for comparison | Phase 9 data hall v1-v3: `revise` with engine range findings | | 41 min | 22 calls + 2 reviews | 1.07 M / 0.22 M |
| | Phase 8 data hall 4+5 (resume): `revise` with engine findings | | 28.6 min | | 0.66 M / 0.14 M |

- Engine findings: none. No tag left its range, no run-time issue, no duplicate rows, so
  no range fix was needed in this run (the repair did not have to act; its behaviour is
  covered by the scripted tests). The first review was the first ever with no engine
  finding.
- The misplaced `else` (`(mean(...) else x) - ...`, fixed in 9929640): the tables stage
  still wrote it once (`kw_per_ton` in a demand field and two rules), and the parser's
  message fixed all three in one repair (Phase 9 failed the stage twice on it).
- Cost: about 55 % less raw input than Phase 9's 1.07 M and 27 % less than Phase 8's
  0.66 M, and 18 minutes instead of 29-41. Every repair read its prefix from the cache
  (for example the stories repairs: 48k and 53k cache reads, about 5k new tokens each).
  Cache writes cost 1.25x: a stage that passes on the first call pays that premium
  without a read (outline and stories here).
- The revision failed: the reviewer's `work_orders` finding was routed by its path to
  the stories stage, which cannot add tables; it tried to write rules into the core
  `work_orders` table (`design.rule.core_table`) three times. The rule in this phase
  stopped live work after the first run was not clean, so no steel run was made.

## For Phase 10

- The remaining blocking findings are realism judgements, not engine defects: scale
  (IT load against the stated MW, PUE) and standby behaviour. A deterministic KPI sanity
  check (PUE between 1.1 and 2.5 for a data hall, utilization against the planned rate)
  could catch the PUE class before the review.
- Finding routing: a reviewer finding whose fix needs a new table (or other section an
  earlier stage owns) should go to that stage, not to the stage named in its path. Today
  `FindingsByStage` routes by path first; the stories stage then cannot comply and the
  revision fails. Routing by the fix's target section, or allowing the stories stage to
  propose a table to the tables stage, would let the revision finish.
- Cost: stages do not share a cached prefix (each has its own tool and system prompt,
  and the cache prefix starts with the tools). One tool list and one system prompt for
  all stages (stage guidance in the user message) would let every stage read the earlier
  stages from the cache; that changes the prompts and was left out of this pass.
  Repairs still rewrite the whole stage (8-10k output tokens, 1-2 minutes each); a
  patch-style repair would cut both.
- `design_plant` refuses a second design in the same user turn after a failure; the
  page shows the refusal only through the interviewer's reply.

## Pass 2 (2026-11-23): finding routing and sanity checks

Owner decision: fix the remaining realism failures in code, then go on to Phase 10
whatever the live verdict (the Phase 11 rubric scoring is the real gate). Bounded to
about an hour and at most two live designs.

### What changed

1. **Finding routing** (`Interview/Design/DesignFindingRouter.cs`, replacing
   `DesignPipeline.FindingsByStage`). A blocking finding goes to the earliest stage that
   defines a name it uses but the design lacks (backticked, quoted or snake_case /
   dotted names; a dotted name is a tag, otherwise the finding's words say table, asset
   or area), else to its `OwnerStage` (engine checks, or the reviewer's new
   `owner_stage`, validated against the five stage ids), else by path, then section.
   When the owner is earlier than the path's stage, that later stage gets the finding
   too, marked as a follow-up; other later stages are re-checked and kept as before.
   A reviewer finding that says a name does not exist while every name it quotes exists
   is kept as **minor** with the service's check in front (pass 1's "`work_orders`
   domain table that doesn't exist": a core table). The review message now lists the
   core tables. Structured references were already loader errors; only free text
   (`reveals`, pitch) can name a missing table, so this was a reviewer mistake, not a
   loader gap.
2. **Sanity checks before the review** (`Interview/Design/DesignSanity.cs`), blocking
   engine findings for the signals stage: KPI bands (new optional `kpis[].expect:
   [low, high]`, error `design.kpi.invalid_expect`; built-in PUE 1.05-2.5 and 0-100 for
   OEE, yield, availability and utilization in %); nameplate (`rated<Unit>`,
   `nameplate<Unit>`, or `capacity<Unit>` in a throughput unit, against the asset's own
   tags in that dimension: peak above 110 %, or below 40 % on an asset running at least
   half the time); supply/return pairs with no difference on an asset running at least
   80 % of the time. Not built: "standby asset whose tags behave as if running" (tag
   formulas often read other assets on purpose; no per-state statistics in the
   preview). The first nameplate version flagged the data hall fixture's chiller
   (`capacityKW: 1580` is a cooling duty; it draws 240 kW), so the check was wrong, not
   the fixture: `capacity` is not read in power units. The data hall fixture gained
   `expect` on its PUE and IT load KPIs, which the stage prompts show as the example.
   The preview report carries each asset's running share (`DesignPreviewReport.Assets`).
   Offline, the PUE check reports pass 1's live design (`55eb1688`, PUE 5.33).
3. **Symptoms** (after the first live run below): a failure symptom on a tag that left
   its range is a finding for the assets stage at `$.failures[f].symptoms[s]`; and a tag
   that went only past a physical limit (below 0, past 100 %), by at most 15 % of its
   span, through a symptom or story offset, is a **minor** engine finding: published
   values are clamped there, which is what the instrument reads, and the formula's
   owner cannot fix it.
4. **Two revision rounds** (`DesignPipelineOptions.MaxRevisions = 2`, replacing
   `AllowRevision`): at most three reviews. Reason: a revision costs the re-run stages
   plus one review (5-7 minutes, roughly 0.1 M input-equivalent here); one round was
   lost to routing in pass 1. More than two is not worth it: rounds that do not
   converge point at a modelling problem for the user.
5. Prompts: assets and signals stages ask for nameplates and capacity-sized totals,
   `expect` on KPIs and a load-against-capacity KPI; the review prompt adds
   `owner_stage`, the core-table and standby supply/return notes, and not repeating
   minor engine findings.
6. Tests (scripted model, no live calls): missing-table routing with the stories
   follow-up, reviewer `owner_stage` routing, router name rules and an invalid
   `owner_stage`, the existence-claim check, two revision rounds (and `MaxRevisions = 1`),
   KPI declared and built-in bands, `invalid_expect`, nameplate high/low and the
   chiller exclusion, supply/return running vs standby, symptom minor vs routed to
   assets. Suite 1668 passed (1658 before; the 2.0 golden guard is part of it); the three fixtures have no engine findings.

### Live results

Two designs (owner's Pulse, `anthropic/claude`, Phase 8 harness with
`FLOWSIM_TEST_GAGE=1`, stored in `flowsim_design*`; no plant hosted, no Historian or
Dataset writes). Input-equivalent = uncached + 0.1 x cache reads + 1.25 x cache writes.

| Run | Verdict | Blocking findings (final) | Time | Calls (o/a/t/s/st/review) | Tokens |
| --- | --- | --- | --- | --- | --- |
| Data hall `990a9c87` (before item 3) | `revise` after 3 reviews (2 revision rounds ran) | 8: four engine range findings on 3 tags, and the reviewer's four restatements of them; all three tags went below 0 only through failure symptoms (CRAH-2 valve -8 %, CRAH-3 fan -3 %) or a symptom plus a story offset (CHWP-1 flow -173 L/min) while the asset rested at 0 | 28.8 min | 1/3/3/5/3/3 | 122k uncached, 186k cache read, 367k cache write (about 0.60 M input-equivalent), 137k out |
| Steel `a64f4010` | failed at the signals stage (no review) | `design.formula.unit` at `$.kpis[6].formula`: a KPI giving h/each where h was declared, still wrong after two repairs | 13.5 min | 2/1/2/3/-/- | 176 uncached, 122k cache read, 126k cache write (about 0.17 M), 64k out |

Data hall, what pass 2 changed:

- **The pass 1 realism failures are gone.** The design declared `ratedKW` on its UPS,
  PDU and chiller assets (4 x 750 kW PDUs, 2 x 3000 kW UPS for a 6 MW hall) and
  `expect` on six KPIs (PUE [1.05, 2.5], IT load [2400, 6600] kW, IT utilization
  [40, 110] %). PUE came out 1.15 (in band; the reviewer called it low, minor), no
  nameplate or KPI finding fired, no scale or PUE finding from the reviewer, no
  "missing table" finding.
- **Routing worked**: every reviewer finding carried an `owner_stage`; round 1 sent
  signals and stories, round 2 also the assets stage (tables kept without a call).
  Both revisions completed (pass 1's failed).
- **Both rounds were spent on one class**: failure symptoms act after the formula, so
  a tag resting at 0 while its asset is down goes negative; the signals stage owns
  neither the symptom nor the story offset and could not fix it, and range repair's
  clamp cannot contain it. Item 3 (symptom findings to the assets stage; small
  physical-limit excursions through symptoms or offsets minor) was built after this
  run. Re-checked offline against the stored design, all three tags now give minor
  engine findings and no blocking engine finding remains; the reviewer's own
  restatements were driven by the engine findings and the rubric line, which now says
  not to repeat minor ones. That was not verified live (the two-design limit was used).

Steel: the signals stage wrote 7 KPIs (more than the 3-6 asked; the new prompt line
asking for a load-against-capacity KPI may have added one) and one, by its unit an
hours-per-count ratio such as a mean time between failures, stayed `h/each` for
`h` through two repairs. The loader's unit message suggests "a factor that has units,
for example 0.62 [kA/MW]", which does not help with a count in the denominator. This is
a formula-unit repair gap that pass 1 did not hit, not a pass 2 check; per the rules
no third design was run.

### For Phase 10

- The pass 1 classes (scale, PUE, missing tables, routing) did not recur. Two classes
  remain: symptom offsets at a physical limit (fixed in code after the run, not yet seen
  live) and formula-unit repairs that do not converge. For the second: a unit message
  for a count in the denominator should say how to cancel it (a constant with a
  bracket unit that cancels `each`, in the form the formula language accepts; check
  the unit rules in `DesignFormulas`), and
  a KPI the stage cannot type after two repairs could be dropped with a minor finding
  instead of failing the whole design (KPIs are optional; nothing references them).
- The steel design is resumable: `based_on_design = a64f4010` continues from the
  signals stage.
- Cost: reviews mark only the system prompt, so each review is about 40k uncached
  input; three reviews were 122k of the data hall's uncached input. With two revision
  rounds a design is now about 0.6 M input-equivalent and 25-30 minutes when both rounds
  run. Caching the review's design block (written once, read by rounds 2 and 3) would
  cut that, at the cost of a cache write on designs that pass first time.
- Revisions re-run whole stages (8-10k output tokens each); a patch-style revision is
  still the larger saving.
