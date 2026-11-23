<plan title="Phase 7: Gage client upgrades and design storage">

<overview>
Phase 7 of "PlantSim 3.0" (`plan.md`). Prepares the AI side: design calls need more output per
request and benefit from extended thinking; every stage of a design, its review and every version
must be stored so it can be reviewed or reused (owner decision C1 with persistence). Depends only
on Phase 1, so it can run in parallel with Phases 2-6.
</overview>

<context>
Gage client facts (`src/IndustrialDataSim.Runtime/GageClient.cs`): model handle fixed per client
(`:47-85, 92-96`); `MaxTokens` 1-128000 (`:177-178`); request sends only model, max_tokens,
messages, system, tools (`:196-202`); streaming aggregated (`:191`); `MaxRetries=0` (`:209`);
10-minute SDK timeout per call (`:126,210`); errors map to `gage.*` codes (`:233-277`);
`GageRequestGuard` (`:378-478`). Interview storage: `InterviewStore.cs:106-150` (ALTER-based
schema changes), `InMemoryInterviewStore` `:319-391`. Owner decision D1: the review uses the same
model as the design (no second model handle).
</context>

<changes-required>

<change component="Request options">
**File**: `src/IndustrialDataSim.Runtime/GageClient.cs`
**Changes**: `GageMessageRequest` gains optional `Thinking` (`adaptive` | off) and `ToolChoice`
(`auto` | a named tool). Sent only when set. `Check()` probes once whether the Pulse Gage
proxy accepts `thinking` and a forced `tool_choice` with a tiny request, caching the result; when
not accepted the client silently omits them and reports `thinkingSupported:false` in health.
Per-call timeout raised to 15 minutes for calls with max_tokens > 32000. Retries stay 0 (the
pipeline decides).
</change>

<change component="Design store">
**File**: `src/IndustrialDataSim.Interview/DesignStore.cs` (new), `InterviewStore.cs`
**Changes**: Tables (created like the interview tables):
- `flowsim_designs (id uuid, interview_id uuid, simulation text, version int, status text, created_utc, design_json text, design_sha256 text, based_on uuid null, notes text)`
- `flowsim_design_stages (design_id uuid, stage text, attempt int, started_utc, finished_utc, input_json text, output_json text, errors_json text, usage_json text)`
- `flowsim_design_reviews (design_id uuid, round int, findings_json text, verdict text, usage_json text, created_utc)`
Statuses `drafting | reviewing | ready | approved | superseded | failed`. `IDesignStore` with
in-memory and Postgres implementations: create, append stage, append review, finish, list by
interview, list all (for reuse), get, mark approved/superseded. No secrets stored; uploaded file
contents are referenced by attachment id, not copied.
</change>

<change component="Tests">
**File**: `tests/IndustrialDataSim.Tests/GageClientTests.cs` (extend), `DesignStoreTests.cs` (new)
**Changes**: Fake Pulse asserts the new fields appear only when set and are dropped after a
negative probe; live probe gated by `FLOWSIM_TEST_GAGE=1`; store round-trips in memory and in
Postgres (`FLOWSIM_TEST_PG`), versions increase, `based_on` links, concurrent appends keep order.
</change>

<change component="Docs">
**File**: `docs/plant-simulation.md` (design storage), `deployment/web/README.md` (thinking support note)
</change>

</changes-required>

<success-criteria>
<automated-verification>
- [x] Build; `--filter "FullyQualifiedName~GageClient|DesignStore"`; full suite (41 filtered, 1318 total pass without FLOWSIM_TEST_PG/FLOWSIM_TEST_GAGE)
</automated-verification>
<end-to-end-verification>
- [ ] Live probe against the Mac's Pulse (`FLOWSIM_TEST_GAGE=1`): report whether thinking and forced tool choice pass through (not run by the implementer: `GageClientTests.LiveProbeOfRequestOptions`, owner's agent runs it)
- [ ] Create, append and read back a design with three stages and a review in the real Postgres test database; inspect the rows (not run by the implementer: `DesignStoreTests` with `FLOWSIM_TEST_PG`, owner's agent runs it)
- [x] Regression: interview tests unchanged (InterviewTests not edited; all pass)

**Verification Agent Team** runs the items above and reports per item.
</end-to-end-verification>
</success-criteria>

<post-verification>
Commit ("3.0 phase 7: Gage request options and design storage").
</post-verification>

</plan>
