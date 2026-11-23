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
            $"tokens in {outcome.Usage.InputTokens}, out {outcome.Usage.OutputTokens}");
        if (outcome.Message is not null) output.WriteLine("Message: " + outcome.Message);
        foreach (var error in outcome.Errors.Take(20)) output.WriteLine($"  error {error.Code} {error.Path}: {error.Message}");
        foreach (var review in outcome.Reviews)
        {
            output.WriteLine($"Review {review.Round}: {review.Verdict} (reviewer {review.ReviewerVerdict}) {review.Summary}");
            foreach (var f in review.Findings) output.WriteLine($"  [{f.Severity}/{f.Source}] {f.Section} {f.Path}: {f.Problem} -> {f.Fix}");
        }
        if (Environment.GetEnvironmentVariable("FLOWSIM_DESIGN_DUMP") is { Length: > 0 } dump && outcome.DesignJson is not null)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, simulation + ".json"), outcome.DesignJson);
            if (outcome.Preview is not null) File.WriteAllText(Path.Combine(dump, simulation + ".preview.txt"), outcome.Preview.Summary());
        }
        return outcome;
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
}
