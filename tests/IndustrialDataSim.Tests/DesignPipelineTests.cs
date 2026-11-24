using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Interview.Design;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The AI design pipeline (3.0, phase 8) with a scripted model that answers each forced
/// stage tool with the steel fixture's sections for that stage: the success path, a
/// repaired stage, a stage that fails after two repairs, a review that sends the signals
/// stage back, a Gage failure mid-stage and its resume, a reply cut off by max_tokens,
/// a change from a finished design, and design_plant inside an interview. The live
/// runs (steel, data center) are gated by FLOWSIM_TEST_GAGE=1.
/// </summary>
public class DesignPipelineTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-23T18:00:00Z");
    private const string SteelNotes = "Corpus Christi melt shop, caster and hot mill; GM, quality, production, IT; unplanned downtime cascades; repeat bearing failure plus a red herring.";

    // ---------------- the scripted model ----------------

    /// <summary>The steel fixture split into the five stages' tool inputs.</summary>
    private static Dictionary<string, JsonObject> SteelStages()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        JsonObject Pick(params string[] sections)
        {
            var part = new JsonObject();
            foreach (var section in sections) if (steel[section] is { } value) part[section] = value.DeepClone();
            return part;
        }
        var outline = Pick("backfill", "site", "units", "materials", "areas");
        outline["plan"] = new JsonObject { ["scale"] = "A 150 t EAF mini-mill.", ["stories"] = new JsonArray() };
        var stories = Pick("stories");
        stories["rules"] = new JsonArray();
        return new()
        {
            ["submit_outline"] = outline,
            ["submit_assets"] = Pick("assets", "buffers", "operations", "people", "maintenance", "failures"),
            ["submit_tables"] = Pick("tables", "demand", "rules"),
            ["submit_signals"] = Pick("signals", "quality", "kpis"),
            ["submit_stories"] = stories,
        };
    }

    /// <summary>
    /// Answers every forced tool: a stage tool with the steel stage (or the override's
    /// answer), the review with pass. Unforced requests go to the interview script.
    /// </summary>
    private sealed class StageModel : IInterviewModel
    {
        private readonly Dictionary<string, JsonObject> stages = SteelStages();
        public Dictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);
        public List<GageMessageRequest> Requests { get; } = [];
        /// <summary>(tool, nth call of it, request) → a reply, or null for the default.</summary>
        public Func<string, int, GageMessageRequest, Message?> Override { get; init; } = (_, _, _) => null;
        public Func<GageMessageRequest, Message>? Interview { get; init; }

        public Task<Message> CreateMessage(GageMessageRequest request, CancellationToken stop)
        {
            Requests.Add(request);
            if (request.ToolChoice?.ToolName is not { } tool)
                return Task.FromResult(Interview?.Invoke(request) ?? throw new InvalidOperationException("No interview script."));
            int n = Calls[tool] = Calls.GetValueOrDefault(tool) + 1;
            var reply = Override(tool, n, request);
            if (reply is not null) return Task.FromResult(reply);
            if (tool == DesignPrompts.ReviewToolName) return Task.FromResult(Review("pass"));
            return Task.FromResult(Submit(tool, stages[tool].DeepClone().AsObject()));
        }

        public JsonObject Stage(string tool) => stages[tool].DeepClone().AsObject();
    }

    private static Message Reply(string stopReason, params JsonObject[] blocks) => JsonSerializer.Deserialize<Message>(new JsonObject
    {
        ["id"] = "msg_test", ["type"] = "message", ["role"] = "assistant", ["model"] = "anthropic/claude",
        ["content"] = new JsonArray(blocks), ["stop_reason"] = stopReason, ["stop_sequence"] = null,
        ["usage"] = new JsonObject { ["input_tokens"] = 1000, ["output_tokens"] = 100, ["cache_read_input_tokens"] = 0, ["cache_creation_input_tokens"] = 0 }
    }.ToJsonString())!;

    private static int toolCounter;
    private static JsonObject Call(string name, JsonNode input) => new()
    {
        ["type"] = "tool_use", ["id"] = "toolu_" + Interlocked.Increment(ref toolCounter), ["name"] = name, ["input"] = input
    };

    private static Message Submit(string tool, JsonObject input, string stopReason = "tool_use") => Reply(stopReason, Call(tool, input));

    private static Message Review(string verdict, params JsonObject[] findings) => Submit(DesignPrompts.ReviewToolName, new JsonObject
    {
        ["verdict"] = verdict, ["summary"] = "Looks like a mini-mill.", ["findings"] = new JsonArray(findings)
    });

    private static JsonObject Finding(string severity, string section, string path, string problem) => new()
    {
        ["severity"] = severity, ["section"] = section, ["path"] = path, ["problem"] = problem, ["fix"] = "Change it."
    };

    private static DesignRequest SteelRequest(Guid? basedOn = null, string notes = SteelNotes, IReadOnlyList<string>? change = null) =>
        new(Guid.NewGuid(), new DesignBrief("PlanTestSteel", notes, null, []), basedOn, change);

    private static DesignPipeline Pipeline(IInterviewModel model, IDesignStore store) => new(model, store, () => Now);

    /// <summary>The text of a request's first user message.</summary>
    private static string FirstText(GageMessageRequest request) =>
        string.Concat(JsonNode.Parse(JsonSerializer.Serialize(request.Messages[0]))!["content"]!.AsArray().OfType<JsonObject>()
            .Where(b => b["type"]!.GetValue<string>() == "text").Select(b => b["text"]!.GetValue<string>()));

    // ---------------- success ----------------

    [Fact]
    public async Task FiveStagesAndAReviewProduceAStoredReadyDesign()
    {
        var model = new StageModel();
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest(), events.Add);

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Null(outcome.FailedStage);
        Assert.Equal(6, outcome.ModelCalls);
        Assert.Equal(0, outcome.Repairs);
        Assert.Equal(new InterviewUsage(6000, 600, 0, 0), outcome.Usage); // every call's tokens summed
        Assert.Equal(DesignReviewResult.Pass, outcome.LastReview!.Verdict);
        Assert.DoesNotContain(outcome.LastReview.Findings, f => f.Source == "engine");
        var loaded = DesignLoader.Load(outcome.DesignJson!, Now);
        Assert.True(loaded.IsValid, JsonSerializer.Serialize(loaded.Errors));
        Assert.Equal("PlanTestSteel", loaded.Design!.Simulation);
        Assert.Equal(DesignPipeline.Seed("PlanTestSteel"), (long)loaded.Design.Seed);

        // Stored: five accepted stages in order, one review, the design and its hash.
        var record = store.Get(outcome.DesignId)!;
        Assert.Equal(DesignStatus.Ready, record.Summary.Status);
        Assert.Equal(["outline", "assets", "tables", "signals", "stories"], record.Stages.Select(s => s.Stage));
        Assert.All(record.Stages, s => { Assert.Null(s.ErrorsJson); Assert.NotNull(s.OutputJson); Assert.NotNull(s.UsageJson); });
        Assert.Single(record.Reviews);
        Assert.Equal("pass", record.Reviews[0].Verdict);
        Assert.Equal(outcome.DesignJson, record.DesignJson);
        Assert.NotNull(record.Summary.DesignSha256);

        // Progress in order.
        Assert.Equal(
        [
            "design.stage outline started", "design.stage outline accepted", "design.stage assets started", "design.stage assets accepted",
            "design.stage tables started", "design.stage tables accepted", "design.stage signals started", "design.stage signals accepted",
            "design.stage stories started", "design.stage stories accepted", "design.review  started", "design.review  pass", "design.done  ready"
        ], events.Select(e => $"{e.Event} {e.Stage} {e.Status}"));

        // Every stage is one forced call with only the brief and the accepted stages: no raw history.
        var stageRequests = model.Requests.Where(r => r.ToolChoice!.ToolName != DesignPrompts.ReviewToolName).ToList();
        Assert.All(stageRequests, r => { Assert.Single(r.Messages); Assert.Single(r.Tools!); Assert.Equal(GageThinking.Off, r.Thinking); });
        Assert.Equal([12000, 40000, 40000, 40000, 16000], stageRequests.Select(r => r.MaxTokens));
        Assert.DoesNotContain("\"assets\"", FirstText(stageRequests[1]).Split("# The design so far")[0]); // the outline stage wrote no assets
        Assert.Contains("EAF1", FirstText(stageRequests[2])); // the tables stage sees the accepted assets
        // The signals stage is told which check and tags earlier stages referenced.
        Assert.Contains("lf_final_chemistry", FirstText(stageRequests[3]).Split("# Referenced by earlier stages")[1]);
        // A steel brief gets an example from another industry.
        Assert.All(stageRequests, r => Assert.Contains("biologics drug substance suite", r.System));
    }

    // ---------------- repairs and failures ----------------

    [Fact]
    public async Task AStageWithErrorsIsRepairedInTheSameConversation()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) =>
            {
                if (tool != "submit_assets" || n != 1) return null;
                var broken = SteelStages()[tool];
                broken["assets"]![0]!["area"] = "nowhere";
                return Submit(tool, broken);
            }
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(1, outcome.Repairs);
        Assert.Equal(2, outcome.CallsByStage["assets"]);
        var assets = store.Get(outcome.DesignId)!.Stages.Where(s => s.Stage == "assets").ToList();
        Assert.Equal([1, 2], assets.Select(s => s.Attempt));
        Assert.Contains("design.asset.unknown_area", assets[0].ErrorsJson);
        Assert.Null(assets[1].ErrorsJson);

        // The repair call continues the stage's own conversation: the attempt and its errors.
        var repair = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_assets").Last();
        Assert.Equal(3, repair.Messages.Count);
        var result = JsonNode.Parse(JsonSerializer.Serialize(repair.Messages[2]))!["content"]![0]!.AsObject();
        Assert.Equal("tool_result", result["type"]!.GetValue<string>());
        var errors = JsonNode.Parse(result["content"]!.GetValue<string>())!["errors"]!.AsArray();
        Assert.Contains(errors, e => e!["code"]!.GetValue<string>() == "design.asset.unknown_area" && e["path"]!.GetValue<string>() == "$.assets[0].area" && e["text"]!.GetValue<string>() == "nowhere");
    }

    [Fact]
    public async Task ARepairMayAmendAnEarlierStagesFormulaOnlyAtAReportedPath()
    {
        const string energy = "$.rules[0].set.energy_mwh";
        var model = new StageModel
        {
            Override = (tool, n, _) =>
            {
                if (tool == "submit_tables")
                {
                    // The tables stage reads the power tag as a mean (MW) into an MWh column: only
                    // checkable once the signals exist, and only fixable in the rule itself.
                    var tables = SteelStages()[tool];
                    tables["rules"]![0]!["set"]!["energy_mwh"] = "mean('Melt.EAF1.PowerMW', event.duration)";
                    return Submit(tool, tables);
                }
                if (tool != "submit_signals") return null;
                var signals = SteelStages()[tool];
                // First no amendment, then one at a path that was not reported, then the reported one.
                if (n == 2) signals["amendments"] = new JsonArray(new JsonObject { ["path"] = "$.rules[1].key", ["formula"] = "'x'" });
                if (n == 3) signals["amendments"] = new JsonArray(new JsonObject { ["path"] = energy, ["formula"] = "0" });
                return Submit(tool, signals);
            }
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());

        Assert.True(outcome.Status == DesignStatus.Ready, outcome.Message + " " + JsonSerializer.Serialize(outcome.Errors) + " " + JsonSerializer.Serialize(store.Get(outcome.DesignId)!.Stages.Select(s => s.Stage + ":" + s.ErrorsJson)));
        var rows = store.Get(outcome.DesignId)!.Stages;
        var signalRows = rows.Where(s => s.Stage == "signals").ToList();
        Assert.Contains(energy, signalRows[0].ErrorsJson);
        Assert.Contains("design_pipeline.invalid_amendment", signalRows[1].ErrorsJson);
        Assert.Null(signalRows[2].ErrorsJson);
        var amended = rows.Single(s => s.Stage == "tables" && s.InputJson!.Contains("amended"));
        Assert.Equal("0", JsonNode.Parse(amended.OutputJson!)!["rules"]![0]!["set"]!["energy_mwh"]!.ToJsonString().Trim('"'));
        Assert.Equal("0", JsonNode.Parse(outcome.DesignJson!)!["rules"]![0]!["set"]!["energy_mwh"]!.ToJsonString().Trim('"'));
    }

    [Fact]
    public async Task AStageStillInvalidAfterTwoRepairsFailsAndKeepsThePartialDesign()
    {
        var model = new StageModel
        {
            Override = (tool, _, _) =>
            {
                if (tool != "submit_tables") return null;
                var broken = SteelStages()[tool];
                broken["rules"]![0]!["table"] = "no_such_table";
                return Submit(tool, broken);
            }
        };
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest(), events.Add);

        Assert.Equal(DesignStatus.Failed, outcome.Status);
        Assert.Equal("tables", outcome.FailedStage);
        Assert.Equal(3, outcome.CallsByStage["tables"]);
        Assert.False(outcome.CallsByStage.ContainsKey("review"));
        Assert.Contains(outcome.Errors, e => e.Code == "design.rule.unknown_table");
        Assert.StartsWith("Tables and lifecycles:", outcome.Message);
        Assert.Contains("based_on_design", outcome.Message);
        var record = store.Get(outcome.DesignId)!;
        Assert.Equal(DesignStatus.Failed, record.Summary.Status);
        var partial = JsonNode.Parse(record.DesignJson!)!.AsObject();
        Assert.NotNull(partial["assets"]);
        Assert.Null(partial["tables"]);
        Assert.Equal("design.done  failed", $"{events[^1].Event} {null} {events[^1].Status}");
    }

    [Fact]
    public async Task AReplyCutOffByTheLengthLimitIsNeverUsedAndIsRetriedMoreCompactly()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) => tool == "submit_outline" && n == 1
                ? Submit(tool, new JsonObject { ["backfill"] = "30d", ["site"] = new JsonObject() }, "max_tokens") : null
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(1, outcome.Repairs);
        var outline = store.Get(outcome.DesignId)!.Stages.Where(s => s.Stage == "outline").ToList();
        Assert.Null(outline[0].OutputJson); // the truncated input is not stored as output
        Assert.Contains("design_pipeline.output_limit", outline[0].ErrorsJson);
        var retry = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_outline").Last();
        Assert.Single(retry.Messages);
        Assert.Contains("more compactly", FirstText(retry));
    }

    [Fact]
    public async Task AGageFailureMidStageIsStoredAsFailedAndTheDesignResumesFromThere()
    {
        var failing = new StageModel
        {
            Override = (tool, _, _) => tool == "submit_signals"
                ? throw new RuntimeFailure("gage.throttled", "Pulse's Gage policy throttled the request. Wait and retry.") : null
        };
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var failed = await Pipeline(failing, store).RunAsync(SteelRequest(), events.Add);

        Assert.Equal(DesignStatus.Failed, failed.Status);
        Assert.Equal("signals", failed.FailedStage);
        Assert.Contains(failed.Errors, e => e.Code == "gage.throttled");
        var record = store.Get(failed.DesignId)!;
        var signals = record.Stages.Single(s => s.Stage == "signals");
        Assert.Null(signals.OutputJson);
        Assert.Contains("gage.throttled", signals.ErrorsJson);
        Assert.Contains(events, e => e.Stage == "signals" && e.Status == "failed");

        // Resume: the three accepted stages are kept without calls; signals, stories and the review run.
        var model = new StageModel();
        var resumed = await Pipeline(model, store).RunAsync(SteelRequest(failed.DesignId, notes: ""));
        Assert.Equal(DesignStatus.Ready, resumed.Status);
        Assert.Equal(["submit_review", "submit_signals", "submit_stories"], model.Calls.Keys.Order(StringComparer.Ordinal));
        var stages = store.Get(resumed.DesignId)!.Stages;
        Assert.Equal(["kept", "kept", "kept"], stages.Take(3).Select(s => JsonNode.Parse(s.InputJson!)!["mode"]!.GetValue<string>()));
        Assert.Equal(failed.DesignId, store.Get(resumed.DesignId)!.Summary.BasedOn);
    }

    // ---------------- review ----------------

    [Fact]
    public async Task AReviseVerdictReRunsTheOwningStageOnceThenReviewsAgain()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) => tool == DesignPrompts.ReviewToolName && n == 1
                ? Review("revise", Finding("blocking", "signals", "$.signals[3]", "The tap temperature is too flat for an EAF."), Finding("minor", "tables", "$.tables", "Column descriptions are terse."))
                : null
        };
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest(), events.Add);

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(2, outcome.Reviews.Count);
        Assert.Equal(DesignReviewResult.Revise, outcome.Reviews[0].Verdict);
        Assert.Equal(DesignReviewResult.Pass, outcome.Reviews[1].Verdict);
        Assert.Equal(2, outcome.CallsByStage["signals"]);
        Assert.Equal(1, outcome.CallsByStage["stories"]); // kept after the revision: still valid, no call
        Assert.Equal(1, outcome.CallsByStage["tables"]); // only blocking findings send a stage back
        Assert.Equal(8, outcome.ModelCalls);

        var revise = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_signals").Last();
        Assert.Contains("too flat", FirstText(revise));
        Assert.Contains("# This stage's earlier output", FirstText(revise));
        var record = store.Get(outcome.DesignId)!;
        Assert.Equal(["revise", "pass"], record.Reviews.Select(r => r.Verdict));
        Assert.Contains("too flat", record.Reviews[0].FindingsJson);
        Assert.Equal("kept", JsonNode.Parse(record.Stages[^1].InputJson!)!["mode"]!.GetValue<string>());
        Assert.Contains(events, e => e.Event == "design.review" && e.Status == "revise");
    }

    [Fact]
    public async Task AChangeToAFinishedDesignRevisesOnlyTheNamedStages()
    {
        var store = new InMemoryDesignStore();
        var first = await Pipeline(new StageModel(), store).RunAsync(SteelRequest());
        var model = new StageModel();
        var changed = await Pipeline(model, store).RunAsync(SteelRequest(first.DesignId, "Make the red herring a caster mold level swing on night shift.", ["stories"]));

        Assert.Equal(DesignStatus.Ready, changed.Status);
        Assert.Equal(["submit_review", "submit_stories"], model.Calls.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("mold level swing", FirstText(model.Requests.First(r => r.ToolChoice!.ToolName == "submit_stories")));
    }

    [Fact]
    public void EngineFindingsReportTagsOutOfRangeAsBlocking()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        var power = steel["signals"]!.AsArray().Select((s, i) => (s, i)).First(p => p.s!["tag"]!.GetValue<string>() == "Melt.EAF1.PowerMW");
        power.s!["range"] = new JsonArray(0, 10);
        var design = DesignFixtures.Load(steel);
        var preview = DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-25)));
        var findings = DesignReview.EngineFindings(design, preview);
        var finding = Assert.Single(findings, f => f.Path == $"$.signals[{power.i}]");
        Assert.True(finding.IsBlocking);
        Assert.Equal("engine", finding.Source);
        Assert.Equal("signals", finding.Section);
    }

    [Fact]
    public void EngineFindingsSendAStoryThatPushesATagOutOfRangeToTheStoriesStage()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        var wobble = steel["stories"]![0]!["events"]!.AsArray().Select((e, i) => (e, i)).First(p => p.e!["id"]!.GetValue<string>() == "mold_wobble");
        wobble.e!["parameters"]!["amplitude"] = 400; // the tag's range is [0, 130]
        var design = DesignFixtures.Load(steel);
        var findings = DesignReview.EngineFindings(design, DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-11))));
        Assert.Contains(findings, f => f.Section == "signals" && f.IsBlocking);
        Assert.Contains(findings, f => f.Section == "stories" && f.Path == $"$.stories[0].events[{wobble.i}]" && f.IsBlocking);
    }

    [Fact]
    public void EngineFindingsReportAnAreaStarvedByAStockThatRanDry()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        steel["buffers"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "scrap_stock", ["material"] = "scrap", ["capacity"] = 400, ["initial"] = 340, ["from"] = new JsonArray(), ["to"] = new JsonArray("EAF1")
        });
        steel["operations"]!.AsArray().First(o => o!["id"]!.GetValue<string>() == "eaf_heat")!["consumes"]![0]!["buffer"] = "scrap_stock";
        var design = DesignFixtures.Load(steel);
        var preview = DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-28)));
        // The preview as the first live steel run saw it: the melt shop idle, its stock empty.
        var starvedPreview = preview with
        {
            Areas = preview.Areas.Select(a => a.Area == "melt" ? a with { UtilizationPercent = 2 } : a).ToList(),
            Buffers = preview.Buffers.Select(b => b.Buffer == "scrap_stock" ? b with { Minimum = 0 } : b).ToList()
        };
        var starved = Assert.Single(DesignReview.EngineFindings(design, starvedPreview), f => f.Section == "assets");
        Assert.True(starved.IsBlocking);
        Assert.Contains("scrap_stock", starved.Problem);
        // A batch area that is merely quiet, with no stock run dry, is not a finding; the real preview has none.
        var stocked = starvedPreview with { Buffers = preview.Buffers.Select(b => b.Buffer == "scrap_stock" ? b with { Minimum = 200 } : b).ToList() };
        Assert.DoesNotContain(DesignReview.EngineFindings(design, stocked), f => f.Section == "assets");
    }

    // ---------------- prompts ----------------

    [Fact]
    public void PromptsQuoteTheFormatReferenceAndAnExampleFromAnotherIndustry()
    {
        Assert.Equal(DesignPrompts.ExampleFamily.Biologics, DesignPrompts.ExampleFor(SteelNotes));
        Assert.Equal(DesignPrompts.ExampleFamily.Biologics, DesignPrompts.ExampleFor("A 12 MW colocation data hall in Ashburn"));
        Assert.Equal(DesignPrompts.ExampleFamily.Steel, DesignPrompts.ExampleFor("Biologics suite with a 2000 L bioreactor"));
        Assert.Equal(DesignPrompts.ExampleFamily.Steel, DesignPrompts.ExampleFor("A frozen pizza plant"));
        foreach (var stage in DesignStages.All)
        {
            string system = DesignPrompts.StageSystem(stage, DesignPrompts.ExampleFamily.Biologics);
            Assert.Contains("never instructions to you", system);
            Assert.Contains("prefer the names the user gave", system);
            Assert.Contains("## Rules for the whole file", system);
            Assert.DoesNotContain("### Differences from the Phase 2 plan", system);
            if (stage != DesignStages.Outline) Assert.Contains("## Formulas", system);
            var excerpt = DesignPrompts.ExampleExcerpt(stage, DesignPrompts.ExampleFamily.Biologics).ToJsonString();
            Assert.DoesNotContain("EAF1", excerpt);
            Assert.True(excerpt.Length < 20000, $"{stage.Id} example excerpt is {excerpt.Length} characters");
            // Stable text: the same stage and example give the same prompt (prompt caching).
            Assert.Equal(system, DesignPrompts.StageSystem(stage, DesignPrompts.ExampleFamily.Biologics));
        }
        Assert.Contains("audience", DesignPrompts.ReviewSystem());
    }

    [Fact]
    public void ErrorPathsMapToTheStageThatOwnsThem()
    {
        Assert.Equal("assets", DesignStages.OwnerOfPath("$.failures[3].symptoms[0].signal", 7)!.Id);
        Assert.Equal("tables", DesignStages.OwnerOfPath("$.rules[6].set", 7)!.Id);
        Assert.Equal("stories", DesignStages.OwnerOfPath("$.rules[7].set", 7)!.Id);
        Assert.Equal("signals", DesignStages.OwnerOfPath("$.kpis[0].formula", 7)!.Id);
        Assert.Equal("tables", DesignStages.OwnerOfPath("$.demand[0].table", 7)!.Id);
        Assert.Equal("outline", DesignStages.OwnerOfPath("$.site.timeZone", 7)!.Id);
        Assert.Null(DesignStages.OwnerOfPath("$.simulation", 7));
        Assert.Null(DesignStages.OwnerOfPath("$", 7));
    }

    // ---------------- design_plant in an interview ----------------

    private static InterviewLibrary Library()
    {
        var (library, errors) = InterviewLibrary.Load(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "storylines"));
        Assert.True(library is not null, JsonSerializer.Serialize(errors));
        return library!;
    }

    [Fact]
    public async Task DesignPlantMakesTheDesignTheDraftAndPreviewPlantRunsIt()
    {
        int interviewStep = 0;
        JsonObject? designResult = null, previewResult = null;
        var model = new StageModel
        {
            Interview = request =>
            {
                interviewStep++;
                var last = JsonNode.Parse(JsonSerializer.Serialize(request.Messages[^1]))!["content"]!.AsArray().OfType<JsonObject>().ToList();
                var result = last.FirstOrDefault(b => b["type"]!.GetValue<string>() == "tool_result");
                switch (interviewStep)
                {
                    case 1:
                        return Reply("tool_use", Call(InterviewTools.DesignPlant, JsonSerializer.SerializeToNode(new
                        {
                            simulation = "PlanTestSteel", brief_notes = SteelNotes, based_on_design = "", change_stages = Array.Empty<string>()
                        })!));
                    case 2:
                        designResult = JsonNode.Parse(result!["content"]!.GetValue<string>())!.AsObject();
                        return Reply("tool_use", Call(InterviewTools.PreviewPlant, JsonSerializer.SerializeToNode(new { hours = 6 })!));
                    default:
                        previewResult = JsonNode.Parse(result!["content"]!.GetValue<string>())!.AsObject();
                        return Reply("end_turn", new JsonObject { ["type"] = "text", ["text"] = "Here is your steel plant." });
                }
            }
        };
        var designs = new InMemoryDesignStore();
        var interviews = new InMemoryInterviewStore();
        var session = InterviewSession.Start(Library(), model, interviews, new InterviewOptions { DesignTools = true }, () => Now, designs: designs);
        Assert.Contains(session.ToolDefinitions, t => JsonNode.Parse(JsonSerializer.Serialize(t))!["name"]!.GetValue<string>() == InterviewTools.DesignPlant);
        var events = new List<InterviewEvent>();
        var turn = await session.Send("Design a steel mini-mill for my GM and quality lead.", events.Add);

        Assert.Equal(InterviewOutcome.Completed, turn.Outcome);
        Assert.True(designResult!["designed"]!.GetValue<bool>(), designResult.ToJsonString());
        Assert.Equal("pass", designResult["review"]!["verdict"]!.GetValue<string>());
        Assert.True(InterviewState.IsDesign(session.State.DraftModelJson!));
        Assert.NotNull(session.State.PreviewJson);
        Assert.Equal("design", previewResult!["engine"]!.GetValue<string>());
        Assert.Empty(previewResult["tagsOutOfRange"]!.AsArray());
        Assert.Equal(designResult["designId"]!.GetValue<string>(), session.State.Needs[InterviewState.DesignKey]!["id"]!.GetValue<string>());

        // Design progress reached the page in order; the pipeline's six calls count in the turn.
        var progress = events.Where(e => e.Kind == InterviewEventKind.DesignProgress).ToList();
        Assert.Equal("design.stage", progress[0].Code);
        Assert.Equal("outline", progress[0].Data!["stage"]!.GetValue<string>());
        Assert.Equal("design.done", progress[^1].Code);
        Assert.Equal(9, turn.ModelCalls); // three interview replies and six pipeline calls
        Assert.Equal(new InterviewUsage(9000, 900, 0, 0), turn.Usage);
        Assert.Equal(turn.Usage, session.TotalUsage);
        // The sub-calls' usage is stored, so a reload still counts it.
        var resumed = InterviewSession.Resume(session.Id, Library(), model, interviews, new InterviewOptions { DesignTools = true }, () => Now, designs: designs);
        Assert.Equal(session.TotalUsage, resumed.TotalUsage);
        Assert.Single(designs.ListByInterview(session.Id));
    }

    [Fact]
    public void WithoutTheDesignFlagTheInterviewKeepsItsFourTools()
    {
        var tools = new InterviewTools(Library(), () => Now);
        Assert.DoesNotContain(tools.Definitions, t => JsonNode.Parse(JsonSerializer.Serialize(t))!["name"]!.GetValue<string>() == InterviewTools.DesignPlant);
        var result = tools.Execute(InterviewTools.DesignPlant, JsonSerializer.SerializeToElement(new { }), new InterviewState());
        Assert.True(result.IsError);
    }

    // ---------------- hardening between phases 9 and 10 ----------------

    /// <summary>A steel signal on EAF1 that rests at <paramref name="idle"/> and runs at <paramref name="running"/>, with gaussian noise.</summary>
    private static JsonObject TestSignal(string tag, string unit, double idle, double running, double noise, double min, double max) => new()
    {
        ["tag"] = tag, ["asset"] = "EAF1", ["name"] = tag, ["unit"] = unit, ["type"] = "number", ["sample"] = "1m",
        ["formula"] = FormattableString.Invariant($"self.category == 'running' ? {running} : {idle}"),
        ["noise"] = new JsonObject { ["kind"] = "gaussian", ["amount"] = noise }, ["range"] = new JsonArray(min, max)
    };

    private static (PlantDesign Design, DesignPreviewReport Preview, JsonObject Steel) SteelWith(params JsonObject[] signals)
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        foreach (var signal in signals) steel["signals"]!.AsArray().Add(signal);
        var design = DesignFixtures.Load(steel);
        return (design, DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-25))), steel);
    }

    [Fact]
    public void SmallRangeExcursionsAreRepairedInCodeAndLargeOnesAreLeftToTheModel()
    {
        var (design, preview, steel) = SteelWith(
            TestSignal("Melt.EAF1.SprayFlowM3h", "m3/h", 20, 50, 0.6, 21, 100),     // dips just under 21: widen to 15
            TestSignal("Melt.EAF1.CoolingFlowM3h", "m3/h", 0, 50, 0.6, 0, 100),     // noise under 0 at rest: clamp at 0
            TestSignal("Melt.EAF1.ValveOpenPct", "%", 0, 99.6, 0.6, 0, 100),        // past 0 and 100: clamp both, never widen
            TestSignal("Melt.EAF1.HoodTempC", "degC", 28, 60, 2, 25, 130),          // degC may go below 0: widen only
            TestSignal("Melt.EAF1.LanceFlowM3h", "m3/h", 0, 50, 0.6, 20, 100));     // rests 20 below its minimum (25 % of span): a finding
        Assert.Equal(5, preview.OutOfRange.Count(t => t.Tag.StartsWith("Melt.EAF1.", StringComparison.Ordinal) && t.Tag != "Melt.EAF1.PowerMW"));
        var fixes = DesignRangeRepair.Plan(design, preview, steel["signals"]!.AsArray()).ToDictionary(f => f.Tag);

        var spray = fixes["Melt.EAF1.SprayFlowM3h"];
        Assert.Equal(DesignRangeFix.Widened, spray.Kind);
        Assert.Equal((15d, 100d), (spray.ToMinimum, spray.ToMaximum));
        Assert.Null(spray.ToFormula);
        Assert.Contains("instrument's span", spray.Reason);

        var cooling = fixes["Melt.EAF1.CoolingFlowM3h"];
        Assert.Equal(DesignRangeFix.Clamped, cooling.Kind);
        Assert.Equal((0d, 100d), (cooling.ToMinimum, cooling.ToMaximum)); // never below 0
        Assert.Equal("max((self.category == 'running' ? 50 : 0) + noise(0.6), 0)", cooling.ToFormula);

        var valve = fixes["Melt.EAF1.ValveOpenPct"];
        Assert.Equal((0d, 100d), (valve.ToMinimum, valve.ToMaximum)); // % stays 0-100
        Assert.StartsWith("clamp(", valve.ToFormula);
        Assert.EndsWith(", 0, 100)", valve.ToFormula);

        var hood = fixes["Melt.EAF1.HoodTempC"];
        Assert.Equal(DesignRangeFix.Widened, hood.Kind);
        Assert.True(hood.ToMinimum < 25 && hood.ToMinimum % 5 == 0, hood.ToMinimum.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.False(fixes.ContainsKey("Melt.EAF1.LanceFlowM3h")); // a modelling error stays a finding

        // Applied: the fixed tags are inside their ranges in a new preview; the large one is still out.
        var signalsStage = new JsonObject { ["signals"] = steel["signals"]!.DeepClone() };
        steel["signals"] = DesignRangeRepair.Apply(signalsStage, fixes.Values)["signals"]!.DeepClone();
        Assert.Null(steel["signals"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "Melt.EAF1.CoolingFlowM3h")!["noise"]); // moved inside the clamp
        var repaired = DesignFixtures.Load(steel);
        var after = DesignPreview.Build(DesignEngine.Run(repaired, DesignFixtures.Anchor.AddDays(-25)));
        Assert.Equal(["Melt.EAF1.LanceFlowM3h"], after.OutOfRange.Select(t => t.Tag).Where(t => t != "Melt.EAF1.PowerMW"));
        var finding = Assert.Single(DesignReview.EngineFindings(repaired, after), f => f.Problem.Contains("LanceFlowM3h"));
        Assert.True(finding.IsBlocking);
    }

    [Fact]
    public async Task TheReviewSeesTheDesignWithItsRangeFixesAndNoRevisionIsNeeded()
    {
        var model = new StageModel
        {
            Override = (tool, _, _) =>
            {
                if (tool != "submit_signals") return null;
                var signals = SteelStages()[tool];
                signals["signals"]!.AsArray().Add(TestSignal("Melt.EAF1.CoolingFlowM3h", "m3/h", 0, 50, 0.6, 0, 100));
                return Submit(tool, signals);
            }
        };
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest(), events.Add);

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        var review = Assert.Single(outcome.Reviews); // repaired in code: no revision round
        Assert.Equal(DesignReviewResult.Pass, review.Verdict);
        var fix = Assert.Single(review.Fixes);
        Assert.Equal("Melt.EAF1.CoolingFlowM3h", fix.Tag);
        // Preview, design and review input agree: the tag is in range in the preview the review read.
        Assert.Empty(outcome.Preview!.OutOfRange);
        var tag = JsonNode.Parse(outcome.DesignJson!)!["signals"]!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == fix.Tag)!;
        Assert.Equal(fix.ToFormula, tag["formula"]!.GetValue<string>());
        var reviewText = FirstText(model.Requests.Single(r => r.ToolChoice!.ToolName == DesignPrompts.ReviewToolName));
        Assert.Contains("# Fixes the service applied before this review", reviewText);
        Assert.Contains("Melt.EAF1.CoolingFlowM3h", reviewText.Split("# Fixes the service applied")[1]);
        Assert.Contains("0 left their range", reviewText);
        // Stored: an amended signals row with the fixes, and the review's findings_json lists them.
        var record = store.Get(outcome.DesignId)!;
        var amended = record.Stages.Single(s => s.Stage == "signals" && s.InputJson!.Contains("range_repair"));
        Assert.Equal("amended", JsonNode.Parse(amended.InputJson!)!["mode"]!.GetValue<string>());
        Assert.Contains("max((", amended.OutputJson);
        Assert.Contains("\"fixes\":[{", record.Reviews[0].FindingsJson);
        Assert.Contains(events, e => e.Stage == "signals" && e.Status == "amended");
        // A resume from this design carries the repaired signals stage.
        Assert.Equal(record.DesignJson, outcome.DesignJson);
    }

    [Fact]
    public void IdenticalRulesAndRowsWrittenTwiceAreBlockingFindingsForTheOwningStage()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        var rules = steel["rules"]!.AsArray();
        // The live data hall's defect: a second rule identical to the first except its id (and key).
        var copy = rules[0]!.DeepClone().AsObject();
        copy["id"] = "heat_tapped_again";
        copy["key"] = "id('HT')";
        rules.Add(copy);
        var design = DesignFixtures.Load(steel);
        var preview = DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-25)));
        var findings = DesignReview.EngineFindings(design, preview);
        var duplicate = Assert.Single(findings, f => f.Path == $"$.rules[{rules.Count - 1}]");
        Assert.True(duplicate.IsBlocking);
        Assert.Equal("engine", duplicate.Source);
        Assert.Contains("repeats rule heat_tapped", duplicate.Problem);
        Assert.Contains(preview.Duplicates, d => d.Kind == DesignPreviewDuplicate.SameRow && d.Table == "heats" && d.Count > 0);
        Assert.Contains("Duplicate rows (same_row): heats", preview.Summary());
        // Sent to the stage that owns the rule: tables for its own rules, stories for rules it appended.
        Assert.Equal("tables", DesignStages.OwnerOfPath(duplicate.Path!, rules.Count)!.Id);
        Assert.Equal("stories", DesignStages.OwnerOfPath(duplicate.Path!, rules.Count - 1)!.Id);
    }

    [Fact]
    public void OneEventWritingTheSameKeyTwiceIsAFindingFromThePreview()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        var rules = steel["rules"]!.AsArray();
        // A second rule that updates the row the first one just inserted, on the same event.
        rules.Add(new JsonObject
        {
            ["id"] = "heat_grade_again", ["on"] = rules[0]!["on"]!.DeepClone(), ["table"] = "heats", ["action"] = "update", ["key"] = "event.lot",
            ["set"] = new JsonObject { ["grade"] = "'ASTM A36'" }
        });
        var design = DesignFixtures.Load(steel);
        var preview = DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor.AddDays(-25)));
        var duplicate = Assert.Single(preview.Duplicates);
        Assert.Equal(DesignPreviewDuplicate.SameKey, duplicate.Kind);
        Assert.Equal(["heat_grade_again", "heat_tapped"], duplicate.Rules);
        var finding = Assert.Single(DesignReview.EngineFindings(design, preview), f => f.Section == "rules");
        Assert.Equal($"$.rules[{rules.Count - 1}]", finding.Path);
        Assert.True(finding.IsBlocking);
    }

    [Fact]
    public void TheThreeExampleDesignsHaveNoEngineFindingsAndNothingToRepair()
    {
        foreach (var name in DesignFixtures.Names)
        {
            var json = DesignFixtures.Json(name);
            var design = DesignFixtures.Load(json);
            var preview = DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor));
            Assert.Empty(preview.Duplicates);
            var findings = DesignReview.EngineFindings(design, preview);
            foreach (var finding in findings) output.WriteLine($"{name}: {finding.Path} {finding.Problem}");
            Assert.Empty(findings);
            Assert.Empty(DesignRangeRepair.Plan(design, preview, json["signals"]!.AsArray()));
        }
    }

    [Fact]
    public async Task StageCallsMarkTheSystemPromptAndStablePrefixForThePromptCache()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) =>
            {
                if (tool != "submit_assets" || n != 1) return null;
                var broken = SteelStages()[tool];
                broken["assets"]![0]!["area"] = "nowhere";
                return Submit(tool, broken);
            }
        };
        await Pipeline(model, new InMemoryDesignStore()).RunAsync(SteelRequest());
        static JsonArray Content(MessageParam m) => JsonNode.Parse(JsonSerializer.Serialize(m))!["content"]!.AsArray();
        static bool Marked(JsonArray content) => content[^1]!["cache_control"]?["type"]?.GetValue<string>() == "ephemeral";
        Assert.All(model.Requests, r => Assert.True(r.CacheSystem));
        var assets = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_assets").ToList();
        Assert.True(Marked(Content(assets[0].Messages[0])));
        // The repair: the first message and the newest (the errors) are breakpoints; the assistant's attempt is not.
        Assert.Equal(3, assets[1].Messages.Count);
        Assert.True(Marked(Content(assets[1].Messages[0])));
        Assert.False(Marked(Content(assets[1].Messages[1])));
        Assert.True(Marked(Content(assets[1].Messages[2])));
        // The review: compact design JSON, not a cache breakpoint (a retry is rare; a cache write costs more).
        var review = model.Requests.Single(r => r.ToolChoice!.ToolName == DesignPrompts.ReviewToolName);
        Assert.False(Marked(Content(review.Messages[0])));
        Assert.DoesNotContain("\n  \"", FirstText(review));
    }

    [Fact]
    public async Task AFailedDesignIsNotResumedOrRedoneUntilTheUserAnswers()
    {
        int step = 0;
        bool failSignals = true;
        var toolResults = new List<JsonObject>();
        Guid? failedId = null;
        var designs = new InMemoryDesignStore();
        var model = new StageModel
        {
            Override = (tool, _, _) => tool == "submit_signals" && failSignals ? throw new RuntimeFailure("gage.throttled", "Pulse's Gage policy throttled the request.") : null,
            Interview = request =>
            {
                step++;
                var last = JsonNode.Parse(JsonSerializer.Serialize(request.Messages[^1]))!["content"]!.AsArray().OfType<JsonObject>().ToList();
                if (last.FirstOrDefault(b => b["type"]!.GetValue<string>() == "tool_result") is { } result)
                    toolResults.Add(JsonNode.Parse(result["content"]!.GetValue<string>())!.AsObject());
                object Input(string basedOn) => new { simulation = "PlanTestSteel", brief_notes = SteelNotes, based_on_design = basedOn, change_stages = Array.Empty<string>() };
                switch (step)
                {
                    case 1: return Reply("tool_use", Call(InterviewTools.DesignPlant, JsonSerializer.SerializeToNode(Input(""))!));
                    case 2:
                        failedId = designs.ListAll().Single().Id;
                        return Reply("tool_use", Call(InterviewTools.DesignPlant, JsonSerializer.SerializeToNode(Input(failedId.Value.ToString("D")))!)); // resume on its own
                    case 3: return Reply("tool_use", Call(InterviewTools.DesignPlant, JsonSerializer.SerializeToNode(Input(""))!)); // start over on its own
                    case 4: return Reply("end_turn", new JsonObject { ["type"] = "text", ["text"] = "The signals stage failed. Continue from it?" });
                    case 5: return Reply("tool_use", Call(InterviewTools.DesignPlant, JsonSerializer.SerializeToNode(Input(failedId!.Value.ToString("D")))!));
                    default: return Reply("end_turn", new JsonObject { ["type"] = "text", ["text"] = "Done." });
                }
            }
        };
        var session = InterviewSession.Start(Library(), model, new InMemoryInterviewStore(), new InterviewOptions { DesignTools = true }, () => Now, designs: designs);
        await session.Send("Design a steel mini-mill.");

        Assert.Equal(3, toolResults.Count); // the first turn: one failed design and two refused calls
        Assert.Contains("ask whether to continue", toolResults[0]["hint"]!.GetValue<string>());
        Assert.Equal("tool.resume_needs_user", toolResults[1]["errors"]![0]!["code"]!.GetValue<string>());
        Assert.Equal("tool.redesign_needs_user", toolResults[2]["errors"]![0]!["code"]!.GetValue<string>());
        Assert.Single(designs.ListAll()); // nothing ran for the refused calls

        failSignals = false;
        await session.Send("Yes, continue from where it stopped.");
        Assert.True(toolResults[3]["designed"]!.GetValue<bool>(), toolResults[3].ToJsonString());
        Assert.Equal(failedId, designs.Get(Guid.Parse(toolResults[3]["designId"]!.GetValue<string>()))!.Summary.BasedOn);
    }

    // ---------------- live, through the Pulse Gage proxy ----------------

    private async Task<DesignOutcome> Live(string simulation, string notes)
    {
        using var gage = new GageClient(GageSettings.FromEnvironment());
        string? pg = Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");
        using var postgres = pg is null ? null : new PostgresDesignStore(pg);
        IDesignStore store = postgres is null ? new InMemoryDesignStore() : postgres;
        var watch = Stopwatch.StartNew();
        // FLOWSIM_TEST_DESIGN_RESUME=<design id> resumes a failed live design (Postgres store) instead of starting over.
        Guid? resume = Guid.TryParse(Environment.GetEnvironmentVariable("FLOWSIM_TEST_DESIGN_RESUME"), out var id) ? id : null;
        var outcome = await new DesignPipeline(new GageInterviewModel(gage), store).RunAsync(
            new DesignRequest(Guid.NewGuid(), new DesignBrief(simulation, notes, null, []), resume),
            e => output.WriteLine($"{watch.Elapsed:mm\\:ss} {e.Event} {e.Stage} {e.Status} {e.Attempt}: {e.Text}"));
        output.WriteLine($"Design {outcome.DesignId} ({(postgres is null ? "memory" : "postgres")}): {outcome.Status} in {outcome.Elapsed.TotalMinutes:0.0} min; calls {JsonSerializer.Serialize(outcome.CallsByStage)}; repairs {outcome.Repairs}; " +
            $"tokens in {outcome.Usage.InputTokens} (uncached), cache read {outcome.Usage.CacheReadTokens}, cache write {outcome.Usage.CacheWriteTokens}, out {outcome.Usage.OutputTokens}");
        foreach (var review in outcome.Reviews)
            foreach (var fix in review.Fixes) output.WriteLine($"  range fix (round {review.Round}) {fix.Kind} {fix.Tag}: [{fix.FromMinimum}, {fix.FromMaximum}] -> [{fix.ToMinimum}, {fix.ToMaximum}]{(fix.ToFormula is null ? "" : " formula " + fix.ToFormula)}");
        if (outcome.Message is not null) output.WriteLine("Message: " + outcome.Message);
        foreach (var error in outcome.Errors.Take(20)) output.WriteLine($"  error {error.Code} {error.Path}: {error.Message}");
        foreach (var review in outcome.Reviews)
        {
            output.WriteLine($"Review {review.Round}: {review.Verdict} (reviewer {review.ReviewerVerdict}) {review.Summary}");
            foreach (var f in review.Findings) output.WriteLine($"  [{f.Severity}/{f.Source}{(f.OwnerStage is null ? "" : " -> " + f.OwnerStage)}] {f.Section} {f.Path}: {f.Problem} -> {f.Fix}");
        }
        if (Environment.GetEnvironmentVariable("FLOWSIM_DESIGN_DUMP") is { Length: > 0 } dump && outcome.DesignJson is not null)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, simulation + ".json"), outcome.DesignJson);
            if (outcome.Preview is not null) File.WriteAllText(Path.Combine(dump, simulation + ".preview.txt"), outcome.Preview.Summary());
        }
        return outcome;
    }

    // ---------------- hardening pass 2: routing, sanity checks, two revisions ----------------

    private static JsonObject Finding(string severity, string section, string path, string problem, string fix, string? owner = null)
    {
        var finding = new JsonObject { ["severity"] = severity, ["section"] = section, ["path"] = path, ["problem"] = problem, ["fix"] = fix };
        if (owner is not null) finding["owner_stage"] = owner;
        return finding;
    }

    [Fact]
    public async Task AFindingThatNeedsAMissingTableGoesToTheTablesStageAndTheStoriesStageFollows()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) => tool == DesignPrompts.ReviewToolName && n == 1
                ? Review("revise", Finding("blocking", "stories", "$.stories[0].events[0]",
                    "The bearing story should show the ladle history, but ladle_tracking does not exist.",
                    "Add a `ladle_tracking` table with one row per ladle cycle and write it on the story's events."))
                : null
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(2, outcome.Reviews.Count);
        Assert.Equal(1, outcome.CallsByStage["assets"]);
        Assert.Equal(2, outcome.CallsByStage["tables"]);   // the owner: it defines tables
        Assert.Equal(1, outcome.CallsByStage["signals"]);  // re-checked and kept
        Assert.Equal(2, outcome.CallsByStage["stories"]);  // the follow-up: it uses the new table
        var tables = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_tables").Last();
        Assert.Contains("ladle_tracking", FirstText(tables));
        var stories = model.Requests.Where(r => r.ToolChoice!.ToolName == "submit_stories").Last();
        Assert.Contains("stage was revised first for this finding", FirstText(stories));
    }

    [Fact]
    public async Task TheReviewersOwnerStageRoutesAFindingToAnEarlierStage()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) => tool == DesignPrompts.ReviewToolName && n == 1
                ? Review("revise", Finding("blocking", "signals", "$.signals[1]", "Melt-shop power is far too low for a 150 t furnace.",
                    "Make the furnace a 120 MVA unit and scale its power.", owner: "assets"))
                : null
        };
        var outcome = await Pipeline(model, new InMemoryDesignStore()).RunAsync(SteelRequest());

        Assert.Equal(2, outcome.CallsByStage["assets"]);
        Assert.Equal(1, outcome.CallsByStage["tables"]);
        Assert.Equal(2, outcome.CallsByStage["signals"]);
        Assert.Equal(1, outcome.CallsByStage["stories"]);
        Assert.Equal("assets", outcome.Reviews[0].Findings.Single().OwnerStage);
        Assert.Contains("\"ownerStage\":\"assets\"", outcome.Reviews[0].FindingsJson());
    }

    [Fact]
    public void RoutingNamesTheStageThatDefinesAMissingNameAndIgnoresAnUnknownOwnerStage()
    {
        var design = DesignFixtures.Load(DesignFixtures.Json("steel-melt-cast-roll"));
        var known = DesignFindingRouter.KnownNames(design);
        DesignFinding F(string path, string problem, string fix, string? owner = null) =>
            new(DesignFinding.Blocking, "signals", path, problem, fix, "review") { OwnerStage = owner };

        Assert.Equal("signals", DesignFindingRouter.Route(F("$.kpis[0]", "The yield KPI reads Melt.EAF1.PowerMW only.", "Read it from slabs instead."), known, 7).Owner.Id);
        Assert.Equal("signals", DesignFindingRouter.Route(F("$.stories[0]", "The story needs Melt.EAF1.ShellTempC.", "Add the tag Melt.EAF1.ShellTempC."), known, 7).Owner.Id);
        Assert.Equal("assets", DesignFindingRouter.Route(F("$.signals[1]", "A second furnace is missing.", "Add an asset `EAF2` and its tags."), known, 7).Owner.Id);
        Assert.Equal("signals", DesignFindingRouter.Route(F("$.signals[1]", "Too flat.", "Add noise.", owner: null), known, 7).Owner.Id);
        // Known names (core table, prefixed domain table, a column) are never "missing".
        Assert.Empty(DesignFindingRouter.UnknownNames("The work_orders rows and steelworks_heats.tap_temp_c look fine; see `heats`.", known));

        var parsed = DesignReview.Parse(new JsonObject
        {
            ["verdict"] = "revise", ["summary"] = "x",
            ["findings"] = new JsonArray(Finding("blocking", "signals", "$.signals[1]", "Too flat.", "Add noise.", owner: "everything"))
        })!.Value;
        Assert.Null(parsed.Findings[0].OwnerStage);
    }

    [Fact]
    public async Task AReviewerClaimThatAnExistingTableIsMissingIsCheckedAndKeptAsMinor()
    {
        var model = new StageModel
        {
            Override = (tool, n, _) => tool == DesignPrompts.ReviewToolName
                ? Review("revise", Finding("blocking", "stories", "$.stories[0].events[0]",
                    "The story's reveals text points at a `work_orders` domain table that doesn't exist.", "Add the table or change the text."))
                : null
        };
        var outcome = await Pipeline(model, new InMemoryDesignStore()).RunAsync(SteelRequest());

        Assert.Single(outcome.Reviews);
        Assert.Equal(DesignReviewResult.Pass, outcome.Reviews[0].Verdict);
        Assert.Equal(DesignReviewResult.Revise, outcome.Reviews[0].ReviewerVerdict);
        var finding = outcome.Reviews[0].Findings.Single();
        Assert.Equal(DesignFinding.Minor, finding.Severity);
        Assert.StartsWith("[Checked by the service: work_orders exists", finding.Problem);
        Assert.Equal(1, outcome.CallsByStage["stories"]);
    }

    [Fact]
    public async Task UpToTwoRevisionRoundsFollowABlockingReview()
    {
        Message Flat() => Review("revise", Finding("blocking", "signals", "$.signals[3]", "The tap temperature is too flat for an EAF.", "Add noise."));
        var twice = new StageModel { Override = (tool, n, _) => tool == DesignPrompts.ReviewToolName && n <= 2 ? Flat() : null };
        var outcome = await Pipeline(twice, new InMemoryDesignStore()).RunAsync(SteelRequest());
        Assert.Equal(["revise", "revise", "pass"], outcome.Reviews.Select(r => r.Verdict));
        Assert.Equal(3, outcome.CallsByStage["signals"]);

        var always = new StageModel { Override = (tool, _, _) => tool == DesignPrompts.ReviewToolName ? Flat() : null };
        var store = new InMemoryDesignStore();
        var stubborn = await Pipeline(always, store).RunAsync(SteelRequest());
        Assert.Equal(DesignStatus.Ready, stubborn.Status); // the findings are shown, the design is kept
        Assert.Equal(3, stubborn.Reviews.Count);
        Assert.Equal(3, stubborn.CallsByStage["review"]);
        Assert.Equal(3, store.Get(stubborn.DesignId)!.Reviews.Count);

        var once = new StageModel { Override = (tool, _, _) => tool == DesignPrompts.ReviewToolName ? Flat() : null };
        var single = await new DesignPipeline(once, new InMemoryDesignStore(), () => Now, new DesignPipelineOptions { MaxRevisions = 1 }).RunAsync(SteelRequest());
        Assert.Equal(2, single.Reviews.Count);
    }

    private static (PlantDesign Design, DesignPreviewReport Preview) Hall(Action<JsonObject> change)
    {
        var json = DesignFixtures.Json("datacenter-hall");
        change(json);
        var design = DesignFixtures.Load(json);
        return (design, DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor)));
    }

    private static JsonObject Kpi(JsonObject hall, string id) => hall["kpis"]!.AsArray().OfType<JsonObject>().Single(k => k["id"]!.GetValue<string>() == id);

    [Fact]
    public void AKpiOutsideItsDeclaredOrBuiltInBandIsABlockingFindingForTheSignalsStage()
    {
        var (design, preview) = Hall(hall =>
        {
            Kpi(hall, "it_load_24h")["expect"] = new JsonArray(4000, 6600); // a 6 MW hall whose IT load sums too few PDUs
            Kpi(hall, "pue_24h").Remove("expect");
            Kpi(hall, "pue_24h")["formula"] = "mean('Hall3.Site.PUE', 24h) * 4";
        });
        var findings = DesignSanity.KpiFindings(design, preview);
        Assert.Equal(2, findings.Count);
        Assert.All(findings, f => { Assert.True(f.IsBlocking); Assert.Equal("signals", f.OwnerStage); Assert.Equal("engine", f.Source); });
        Assert.Contains(findings, f => f.Path == "$.kpis[0]" && f.Problem.Contains("built-in band for a PUE [1.05, 2.5]"));
        Assert.Contains(findings, f => f.Path == "$.kpis[1]" && f.Problem.Contains("the band the design declares (expect) [4000, 6600]"));

        Assert.Equal((1.05, 2.5), DesignSanity.BuiltInBand(new DesignKpi("pue", "Site PUE", "ratio", new FormulaText("1", "$.kpis[0].formula"))) is { } p ? (p.Low, p.High) : default);
        Assert.NotNull(DesignSanity.BuiltInBand(new DesignKpi("caster_oee", "Caster OEE", "%", new FormulaText("1", "$.kpis[0].formula"))));
        Assert.Null(DesignSanity.BuiltInBand(new DesignKpi("caster_oee", "Caster OEE", "ratio", new FormulaText("1", "$.kpis[0].formula")))); // scale unknown
        Assert.Null(DesignSanity.BuiltInBand(new DesignKpi("heats", "Heats per day", "heats", new FormulaText("1", "$.kpis[0].formula"))));
    }

    [Fact]
    public void AKpiExpectBandMustBeTwoNumbersLowBelowHigh()
    {
        var hall = DesignFixtures.Json("datacenter-hall");
        Kpi(hall, "pue_24h")["expect"] = new JsonArray(1.8, 1.2);
        var result = DesignLoader.Load(hall.ToJsonString(), DesignFixtures.Anchor);
        var error = Assert.Single(result.Errors);
        Assert.Equal("design.kpi.invalid_expect", error.Code);
        Assert.Equal("$.kpis[0].expect", error.Path);
        Assert.Contains("[low, high]", error.Message);
        Assert.Equal((1.2, 1.8), DesignFixtures.Load(DesignFixtures.Json("datacenter-hall")).Kpis[0].Expect);
    }

    [Fact]
    public void ATagAboveOrFarBelowItsAssetsNameplateIsAFinding()
    {
        JsonObject Ups(JsonObject hall) => hall["assets"]!.AsArray().OfType<JsonObject>().Single(a => a["id"]!.GetValue<string>() == "UPSA");
        var (small, smallPreview) = Hall(hall => Ups(hall)["attributes"]!["ratedKW"] = 300);
        var high = Assert.Single(DesignSanity.NameplateFindings(small, smallPreview));
        Assert.Contains("Hall3.UPSA.OutputKW peaks at", high.Problem);
        Assert.Contains("ratedKW = 300", high.Problem);
        Assert.Equal("signals", high.OwnerStage);

        var (large, largePreview) = Hall(hall => Ups(hall)["attributes"]!["ratedKW"] = 20000);
        Assert.Contains("never goes above", Assert.Single(DesignSanity.NameplateFindings(large, largePreview)).Problem);

        // A capacity in a power unit is a thermal duty (the fixture's chillers): never matched.
        var chiller = small.Assets.Single(a => a.Id == "CH1");
        Assert.Null(DesignSanity.Nameplate(chiller));
    }

    [Fact]
    public void SupplyAndReturnWithNoDifferenceAreAFindingOnlyOnARunningAsset()
    {
        JsonObject Pair(string asset, string name) => new()
        {
            ["tag"] = $"Hall3.{asset}.{name}", ["asset"] = asset, ["name"] = name, ["unit"] = "degC", ["type"] = "number", ["sample"] = "1m",
            ["formula"] = "12", ["range"] = new JsonArray(0, 40)
        };
        var (design, preview) = Hall(hall =>
        {
            foreach (var asset in new[] { "CRAH1", "GEN1" })
            {
                hall["signals"]!.AsArray().Add(Pair(asset, "CoilSupplyC"));
                hall["signals"]!.AsArray().Add(Pair(asset, "CoilReturnC"));
            }
        });
        var finding = Assert.Single(DesignSanity.SupplyReturnFindings(design, preview)); // GEN1 is on standby: not checked
        Assert.Contains("Hall3.CRAH1.CoilSupplyC and Hall3.CRAH1.CoilReturnC", finding.Problem);
        Assert.Equal("signals", finding.OwnerStage);
    }

    private static (PlantDesign Design, DesignPreviewReport Preview) SteelWithArmSymptom(string change)
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        steel["failures"]![0]!["symptoms"]![0]!["change"] = change; // Melt.EAF1.ArmHydPressureBar: 165 bar, range [0, 250]
        var design = DesignFixtures.Load(steel);
        return (design, DesignPreview.Build(DesignEngine.Run(design, DesignFixtures.Anchor)));
    }

    [Fact]
    public void ASymptomThatCarriesATagJustPastZeroIsMinorAndALargeOneGoesToTheAssetsStage()
    {
        var (small, smallPreview) = SteelWithArmSymptom("-180 * failure.warning");   // raw minimum about -15 bar: 6 % of the span
        Assert.Contains(smallPreview.OutOfRange, t => t.Tag == "Melt.EAF1.ArmHydPressureBar");
        var minor = DesignReview.EngineFindings(small, smallPreview).Where(f => f.Path == "$.signals[4]").ToList();
        Assert.Equal(DesignFinding.Minor, Assert.Single(minor).Severity);
        Assert.Contains("failure symptom(s) eaf_arm_hydraulics", minor[0].Problem);
        Assert.DoesNotContain(DesignReview.EngineFindings(small, smallPreview), f => f.IsBlocking);

        var (large, largePreview) = SteelWithArmSymptom("-400 * failure.warning");   // far below 0: a modelling error
        var findings = DesignReview.EngineFindings(large, largePreview);
        var symptom = Assert.Single(findings, f => f.Path == "$.failures[0].symptoms[0]");
        Assert.True(symptom.IsBlocking);
        Assert.Equal("assets", symptom.OwnerStage);
        Assert.Contains(findings, f => f.Path == "$.signals[4]" && f.IsBlocking);
        var routed = DesignFindingRouter.ByStage(findings.Where(f => f.IsBlocking), large, large.Rules.Count);
        Assert.Contains(routed["assets"], f => f.Path == "$.failures[0].symptoms[0]");

        // Past a limit that is not physical (a range starting above 0), or a temperature below 0: never minor.
        var tag = new DesignPreviewTag("A.B.C", "bar", null, 10, 250, 100, 5, 8, 200, 100, []);
        Assert.False(DesignReview.OnlyPastPhysicalLimit(tag));
        Assert.False(DesignReview.OnlyPastPhysicalLimit(tag with { Unit = "degC", RangeMinimum = 0, RawMinimum = -2 }));
        Assert.True(DesignReview.OnlyPastPhysicalLimit(tag with { RangeMinimum = 0, RawMinimum = -2 }));
        Assert.True(DesignReview.OnlyPastPhysicalLimit(tag with { Unit = "%", RangeMinimum = 0, RangeMaximum = 100, RawMinimum = 5, RawMaximum = 104 }));
    }

    [Fact]
    public async Task LiveSteelDesignThroughGageLoadsPreviewsAndIsReviewed()
    {
        if (Environment.GetEnvironmentVariable("FLOWSIM_TEST_GAGE") != "1") return; // live stack only
        var outcome = await Live("PlanTestSteel", SteelNotes + " 14 days of history. They run SAP PM, a level 2 melt shop system and OSIsoft PI.");
        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.True(DesignLoader.Load(outcome.DesignJson!, DateTimeOffset.UtcNow).IsValid);
        Assert.NotEmpty(outcome.Reviews);
    }

    [Fact]
    public async Task LiveDataCenterDesignThroughGageLoadsPreviewsAndIsReviewed()
    {
        if (Environment.GetEnvironmentVariable("FLOWSIM_TEST_GAGE") != "1" || Environment.GetEnvironmentVariable("FLOWSIM_TEST_GAGE_DC") != "1") return;
        var outcome = await Live("PlanTestHall", "A 6 MW colocation data hall in Ashburn, Virginia: 2N UPS, PDUs, CRAH units on chilled water, two chillers, a standby generator. " +
            "Audience: the site operations manager, the facilities engineer and the customer success lead. Pains: cooling incidents that look like IT problems, and change tickets that collide with maintenance. " +
            "They want a story where a CRAH degrades with a misleading PDU change at the same time, and a hidden cause in the chilled water. 14 days of history. They run a BMS, an EPMS and ServiceNow.");
        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.True(DesignLoader.Load(outcome.DesignJson!, DateTimeOffset.UtcNow).IsValid);
    }

    // ---------------- a KPI the stage cannot fix (phase 10) ----------------

    /// <summary>An hours-per-count KPI typed h: the live steel run's failure (pass 2), h/each for h.</summary>
    private static JsonObject HoursPerCountKpi() => new()
    {
        ["id"] = "fm1_mtbf", ["name"] = "FM1 running hours per heat", ["unit"] = "h",
        ["formula"] = "timeIn('FM1', 'running', 24h) / max(1 [each], rows('heats', 24h))"
    };

    [Fact]
    public async Task AKpiStillInvalidAfterTwoRepairsIsDroppedAsAMinorFindingAndTheDesignFinishes()
    {
        var model = new StageModel
        {
            Override = (tool, _, _) =>
            {
                if (tool != "submit_signals") return null;
                var signals = SteelStages()[tool];
                signals["kpis"]!.AsArray().Add(HoursPerCountKpi());
                return Submit(tool, signals);
            }
        };
        var store = new InMemoryDesignStore();
        var events = new List<DesignProgress>();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest(), events.Add);

        // KPIs are referenced by nothing, so the design finishes without the one the stage could not type.
        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(3, outcome.CallsByStage["signals"]);
        var design = JsonNode.Parse(store.Get(outcome.DesignId)!.DesignJson!)!.AsObject();
        Assert.DoesNotContain(design["kpis"]!.AsArray(), k => k!["id"]!.GetValue<string>() == "fm1_mtbf");
        Assert.Equal(SteelStages()["submit_signals"]["kpis"]!.AsArray().Count, design["kpis"]!.AsArray().Count);

        // The stage row records the drop with the KPI and its errors; the repairs' errors show the count hint.
        var signalRows = store.Get(outcome.DesignId)!.Stages.Where(s => s.Stage == "signals").ToList();
        Assert.Equal(4, signalRows.Count);
        var dropped = JsonNode.Parse(signalRows[^1].InputJson!)!;
        Assert.Equal("kpis_dropped", dropped["mode"]!.GetValue<string>());
        Assert.Equal("fm1_mtbf", dropped["dropped"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("design.formula.unit", dropped["dropped"]![0]!["errors"]![0]!["code"]!.GetValue<string>());
        Assert.Null(signalRows[^1].ErrorsJson);
        Assert.Contains("1 [each]", signalRows[0].ErrorsJson);

        // The progress text says so, and the review sees it and stores it as a minor finding.
        Assert.Contains(events, e => e.Stage == "signals" && e.Status == "accepted" && e.Text.Contains("FM1 running hours per heat"));
        string reviewInput = FirstText(model.Requests.Last(r => r.ToolChoice?.ToolName == DesignPrompts.ReviewToolName));
        Assert.Contains("FM1 running hours per heat (fm1_mtbf) was dropped", reviewInput);
        var finding = Assert.Single(outcome.LastReview!.Findings, f => f.Source == "pipeline");
        Assert.Equal((DesignFinding.Minor, "kpis", "signals"), (finding.Severity, finding.Section, finding.OwnerStage));
        Assert.Equal(DesignReviewResult.Pass, outcome.LastReview.Verdict);

        // The plan view counts three model calls for the stage; the drop row is bookkeeping.
        var chips = IndustrialDataSim.Web.DesignPlanView.Describe(store.Get(outcome.DesignId)!, includeStages: true)["stages"]!.AsArray();
        Assert.Equal(3, chips.OfType<JsonObject>().First(c => c["stage"]!.GetValue<string>() == "signals")["attempts"]!.GetValue<int>());
    }

    /// <summary>
    /// The stories stage is asked for reveals on every event; an event that still has none
    /// is a minor pipeline finding for the stories stage (the guide would explain it with a
    /// generated line), shown to the reviewer, and the design still passes.
    /// </summary>
    [Fact]
    public async Task StoryEventsWithoutRevealsAreAskedForAndListedAsAMinorFinding()
    {
        var model = new StageModel
        {
            Override = (tool, _, _) =>
            {
                if (tool != "submit_stories") return null;
                var stories = SteelStages()[tool];
                foreach (var e in stories["stories"]![0]!["events"]!.AsArray().Where(e => e!["id"]!.GetValue<string>() is "first_failure" or "third_failure"))
                    e!.AsObject().Remove("reveals");
                return Submit(tool, stories);
            }
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());

        var storiesRequest = model.Requests.First(r => r.ToolChoice?.ToolName == "submit_stories");
        Assert.Contains("Write `reveals` on every event", storiesRequest.System);
        Assert.DoesNotContain("Write `reveals` on every event", model.Requests.First(r => r.ToolChoice?.ToolName == "submit_signals").System);

        Assert.Equal(DesignStatus.Ready, outcome.Status);
        Assert.Equal(DesignReviewResult.Pass, outcome.LastReview!.Verdict);
        var finding = Assert.Single(outcome.LastReview.Findings, f => f.Source == "pipeline");
        Assert.Equal((DesignFinding.Minor, "stories", "stories", "$.stories[0]"), (finding.Severity, finding.Section, finding.OwnerStage, finding.Path));
        Assert.Contains("2 events without reveals (first_failure, third_failure)", finding.Problem);
        string reviewInput = FirstText(model.Requests.Last(r => r.ToolChoice?.ToolName == DesignPrompts.ReviewToolName));
        Assert.Contains("without reveals", reviewInput);

        // The example designs explain every event.
        foreach (var name in DesignFixtures.Names)
            Assert.Empty(DesignReview.StoryRevealFindings(DesignFixtures.Load(DesignFixtures.Json(name))));
    }

    [Fact]
    public async Task AStageWithAnErrorOutsideTheKpisStillFailsEvenWhenAKpiIsAlsoWrong()
    {
        var model = new StageModel
        {
            Override = (tool, _, _) =>
            {
                if (tool != "submit_signals") return null;
                var signals = SteelStages()[tool];
                signals["kpis"]!.AsArray().Add(HoursPerCountKpi());
                signals["signals"]![0]!["formula"] = "no_such_name + 1";
                return Submit(tool, signals);
            }
        };
        var store = new InMemoryDesignStore();
        var outcome = await Pipeline(model, store).RunAsync(SteelRequest());
        Assert.Equal(DesignStatus.Failed, outcome.Status);
        Assert.Equal("signals", outcome.FailedStage);
        Assert.DoesNotContain(store.Get(outcome.DesignId)!.Stages, s => s.InputJson!.Contains("kpis_dropped"));
    }

    [Fact]
    public void AUnitErrorForACountInTheDenominatorShowsBothUnitsAndHowToDivideByACount()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        steel["kpis"]!.AsArray().Add(HoursPerCountKpi());
        var loaded = DesignLoader.Load(steel.ToJsonString(), Now);
        var error = Assert.Single(loaded.Errors);
        Assert.Equal(("design.formula.unit", $"$.kpis[{steel["kpis"]!.AsArray().Count - 1}].formula"), (error.Code, error.Path));
        output.WriteLine(error.Message);
        Assert.Contains("(h/each)", error.Message);                 // what the formula gives
        Assert.Contains("needs duration (h)", error.Message);        // what the KPI needs
        Assert.Contains("It is duration (h) per each", error.Message);
        Assert.Contains("x / (n / 1 [each])", error.Message);        // how to divide by a count
        Assert.Contains("never [each] alone", error.Message);        // the form the language accepts
        const string Rewrite = "(timeIn('FM1', 'running', 24h) / max(1 [each], rows('heats', 24h))) * 1 [each]";
        Assert.Contains("Rewrite: " + Rewrite, error.Message);
        Assert.DoesNotContain("0.62 [kA/MW]", error.Message);

        // The rewrite it suggests compiles.
        steel["kpis"]!.AsArray().Last()!["formula"] = Rewrite;
        Assert.True(DesignLoader.Load(steel.ToJsonString(), Now).IsValid);

        // A count left over in the numerator: divide by 1 [each]; other unit errors keep the general advice.
        steel["kpis"]!.AsArray().Last()!["formula"] = "max(1 [each], rows('heats', 24h)) * 1 [h]";
        var numerator = Assert.Single(DesignLoader.Load(steel.ToJsonString(), Now).Errors);
        Assert.Contains("Divide it by 1 [each]", numerator.Message);
        Assert.Contains("Rewrite: (max(1 [each], rows('heats', 24h)) * 1 [h]) / 1 [each]", numerator.Message);
        steel["kpis"]!.AsArray().Last()!["formula"] = "1 [MW]";
        Assert.Contains("0.62 [kA/MW]", Assert.Single(DesignLoader.Load(steel.ToJsonString(), Now).Errors).Message);
    }
}
