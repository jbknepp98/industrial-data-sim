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
