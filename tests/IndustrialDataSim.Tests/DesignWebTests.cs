using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Interview.Design;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;
using Microsoft.AspNetCore.Builder;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 3.0 interview and page (plan phase 9) over a real Kestrel with a scripted model:
/// + New plant starts a design interview with the design tools; design_plant's stages
/// and review reach the page and the stored view; the plan is built from the design;
/// a design is approved and hosted with the design engine; a rebuild needs both
/// confirmations and supersedes the older design; saved designs are listed and a new
/// interview starts from one; 2.0 interviews keep their own tools. Tests that admit
/// plants need FLOWSIM_TEST_PG and use simulation names starting with PlanTest.
/// </summary>
public class DesignWebTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string StorylineFolder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "storylines");
    private static string? Connection => Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");
    private const string NoDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";

    // ---------------- the scripted model ----------------

    /// <summary>
    /// Answers the pipeline's forced stage calls with the steel fixture's sections and the
    /// review with pass; the interviewer's own (unforced) calls follow <see cref="Steps"/>,
    /// shared across turns. Every request is kept.
    /// </summary>
    private sealed class DesignModel : IInterviewModel
    {
        private readonly Dictionary<string, JsonObject> stages = SteelStages();
        private int step;
        public List<Func<GageMessageRequest, Message>> Steps { get; } = [];
        public List<GageMessageRequest> InterviewRequests { get; } = [];
        public int StageCalls;
        private int storyCalls;

        public Task<Message> CreateMessage(GageMessageRequest request, CancellationToken stop)
        {
            if (request.ToolChoice?.ToolName is { } tool)
            {
                Interlocked.Increment(ref StageCalls);
                if (tool == DesignPrompts.ReviewToolName)
                    return Task.FromResult(Reply("tool_use", Call(tool, new JsonObject { ["verdict"] = "pass", ["summary"] = "Reads like a mini-mill.", ["findings"] = new JsonArray() })));
                var answer = stages[tool].DeepClone().AsObject();
                // A later stories call is a change: it renames the first story, so the design differs.
                if (tool == "submit_stories" && Interlocked.Increment(ref storyCalls) > 1)
                    answer["stories"]![0]!["title"] = "The bearing that keeps failing, on night shift";
                return Task.FromResult(Reply("tool_use", Call(tool, answer)));
            }
            lock (InterviewRequests) InterviewRequests.Add(request);
            int index = Interlocked.Increment(ref step) - 1;
            if (index >= Steps.Count) throw new InvalidOperationException("The script has no more interviewer replies.");
            return Task.FromResult(Steps[index](request));
        }
    }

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

    private static Message Reply(string stopReason, params JsonObject[] blocks) => JsonSerializer.Deserialize<Message>(new JsonObject
    {
        ["id"] = "msg_test", ["type"] = "message", ["role"] = "assistant", ["model"] = "anthropic/claude",
        ["content"] = new JsonArray(blocks), ["stop_reason"] = stopReason, ["stop_sequence"] = null,
        ["usage"] = new JsonObject { ["input_tokens"] = 1000, ["output_tokens"] = 100 }
    }.ToJsonString())!;

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static int toolCounter;
    private static JsonObject Call(string name, JsonNode input) => new()
    {
        ["type"] = "tool_use", ["id"] = "toolu_dweb_" + Interlocked.Increment(ref toolCounter), ["name"] = name, ["input"] = input
    };
    private static JsonObject Call(string name, object input) => Call(name, JsonSerializer.SerializeToNode(input)!);

    private static readonly object SteelAudience = new
    {
        industry = "steel mini-mill: EAF melt shop, slab caster, hot strip mill", industryCategory = "metals", product = "hot-rolled coil",
        roles = new[] { "general manager", "reliability lead" }, kpis = new[] { "unplanned downtime" }, pains = new[] { "downtime that cascades from the melt shop" },
        systems = new[] { "SAP PM" }, constraints = Array.Empty<string>(), historyDays = 14, requestedStories = new[] { "a repeat bearing failure with a red herring" },
        documents = new[] { "equipment-list.txt: EAF1, LF1, CC1, FM1" }
    };

    /// <summary>One turn: record the needs, design, preview, then hand over to Review plan.</summary>
    private static IEnumerable<Func<GageMessageRequest, Message>> DesignTurn(string simulation, Func<string>? basedOn = null, string[]? changeStages = null)
    {
        if (basedOn is null) yield return _ => Reply("tool_use", Text("Noted."), Call(InterviewTools.RecordAudience, SteelAudience));
        yield return _ => Reply("tool_use", Call(InterviewTools.DesignPlant, new
        {
            simulation, brief_notes = "Corpus Christi melt shop, caster and hot mill; repeat bearing failure plus a red herring.",
            based_on_design = basedOn?.Invoke() ?? "", change_stages = changeStages ?? []
        }));
        yield return _ => Reply("tool_use", Call(InterviewTools.PreviewPlant, new { hours = 2 }));
        yield return _ => Reply("end_turn", Text("The design passed the realism review. Click Review plan, then Approve plan when it looks right."));
    }

    // ---------------- harness ----------------

    private sealed class Harness : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required WebServices Services { get; init; }
        public required InMemoryDesignStore Designs { get; init; }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<Harness> Start(DesignModel model, string connection = NoDatabase, bool hostPlants = false, IWebPlantRegistry? registry = null,
        IPlantDatasets? datasets = null, IInterviewStore? interviews = null)
    {
        var (library, errors) = InterviewLibrary.Load(StorylineFolder);
        Assert.True(library is not null, JsonSerializer.Serialize(errors));
        var designs = new InMemoryDesignStore();
        var services = new WebServices
        {
            Library = library!,
            Interviews = interviews ?? new InMemoryInterviewStore(),
            Designs = designs,
            Plants = new PlantStore(connection),
            Registry = registry ?? new InMemoryWebPlantRegistry(),
            Model = () => model,
            Gage = new GageHealth(_ => Task.FromResult(new GageCheckResult("anthropic/claude", "test", "ok", 1, 1, ["anthropic/claude"])), "anthropic/claude"),
            Historian = _ => null,
            Datasets = datasets,
            Dataset = "Test",
            Log = new JsonLog(TextWriter.Synchronized(new StringWriter())),
            DemoGuideTemplate = File.ReadAllText(Path.Combine(StorylineFolder, "demo-guide.md")),
            HostingOptions = new PlantHostingOptions { FirstBackoff = TimeSpan.FromMilliseconds(200), ElsewhereRecheck = TimeSpan.FromMilliseconds(300) }
        };
        var app = WebApp.Build(new WebOptions { Urls = "http://127.0.0.1:0", CheckGageAtStartup = false, HostPlants = hostPlants }, services);
        await app.StartAsync();
        var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromMinutes(3) };
        return new Harness { App = app, Http = http, Services = services, Designs = designs };
    }

    private static HttpContent JsonBody(object value) => new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<JsonObject> NewInterview(HttpClient http, object? body = null)
    {
        var response = body is null ? await http.PostAsync("/api/interviews", null) : await http.PostAsync("/api/interviews", JsonBody(body));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    private static async Task<List<(string Event, JsonObject Data)>> Send(HttpClient http, Guid id, string text)
    {
        var response = await http.PostAsync($"/api/interviews/{id}/messages", JsonBody(new { text }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        return body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Where(b => b.StartsWith("event: ", StringComparison.Ordinal)).Select(block =>
        {
            var lines = block.Split('\n');
            return (lines[0]["event: ".Length..], JsonNode.Parse(lines[1]["data: ".Length..])!.AsObject());
        }).ToList();
    }

    private static async Task<JsonObject> Get(HttpClient http, string url) => (await http.GetFromJsonAsync<JsonObject>(url))!;

    private static async Task<string> ErrorCode(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]!["code"]!.GetValue<string>();

    private static List<string> ToolNames(GageMessageRequest request) =>
        request.Tools!.Select(t => JsonNode.Parse(JsonSerializer.Serialize(t))!["name"]!.GetValue<string>()).ToList();

    private static string FirstUserText(GageMessageRequest request) =>
        string.Concat(JsonNode.Parse(JsonSerializer.Serialize(request.Messages[0]))!["content"]!.AsArray().OfType<JsonObject>()
            .Where(b => b["type"]!.GetValue<string>() == "text").Select(b => b["text"]!.GetValue<string>()));

    // ---------------- + New plant: the 3.0 interview ----------------

    [Fact]
    public async Task NewPlantStartsADesignInterviewWithTheDesignTools()
    {
        var model = new DesignModel();
        model.Steps.Add(_ => Reply("end_turn", Text("What does the site make, and who will watch?")));
        await using var web = await Start(model);
        var view = await NewInterview(web.Http);
        Assert.Equal(InterviewFlavors.Design, view["flavor"]!.GetValue<string>());
        await Send(web.Http, view["id"]!.GetValue<Guid>(), "A steel mini-mill for our GM.");

        var request = model.InterviewRequests.Single();
        var names = ToolNames(request);
        Assert.Equal([InterviewTools.RecordAudience, InterviewTools.DesignPlant, InterviewTools.PreviewPlant, InterviewTools.ListSavedDesigns, .. InterviewTools.PlantToolNames], names);
        Assert.DoesNotContain(InterviewTools.ComposeModel, names);
        Assert.DoesNotContain(InterviewTools.FindStorylines, names);
        Assert.Contains("design_plant", request.System);
        Assert.DoesNotContain("# Storyline library", request.System);
        // record_audience takes the industry in the user's words, with a suggested category.
        var audience = JsonNode.Parse(JsonSerializer.Serialize(request.Tools![0]))!["input_schema"]!["properties"]!;
        Assert.Equal("string", audience["industry"]!["type"]!.GetValue<string>());
        Assert.Null(audience["industry"]!["enum"]);
        Assert.Contains("data-center", audience["industryCategory"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));
    }

    [Fact]
    public async Task ATwoPointZeroInterviewKeepsItsOwnToolsWhenNewPlantsAreDesigns()
    {
        var model = new DesignModel();
        model.Steps.Add(_ => Reply("end_turn", Text("Which storylines?")));
        var interviews = new InMemoryInterviewStore();
        var old = Guid.NewGuid();
        interviews.Create(old, DateTimeOffset.UtcNow); // stored before 3.0: the plant flavor
        await using var web = await Start(model, interviews: interviews);
        Assert.Equal(InterviewFlavors.Plant, (await Get(web.Http, $"/api/interviews/{old}"))["flavor"]!.GetValue<string>());
        await Send(web.Http, old, "Change the bottler's storylines.");
        var names = ToolNames(model.InterviewRequests.Single());
        Assert.Equal([.. InterviewTools.Names, .. InterviewTools.PlantToolNames], names);
        Assert.Contains("# Storyline library", model.InterviewRequests.Single().System);
    }

    [Fact]
    public async Task ADesignRunsToAPreviewWithItsStagesReviewAndPlanOnThePage()
    {
        var model = new DesignModel();
        model.Steps.AddRange(DesignTurn("PlanTestDesign"));
        await using var web = await Start(model);
        var id = (await NewInterview(web.Http))["id"]!.GetValue<Guid>();
        var events = await Send(web.Http, id, "A steel mini-mill; the GM and the reliability lead will watch.");

        // Progress streamed: each stage started and accepted, then the review, then done.
        var progress = events.Where(e => e.Event == "design_progress").Select(e => e.Data["data"]!.AsObject()).ToList();
        Assert.Equal("design.stage", progress[0]["event"]!.GetValue<string>());
        Assert.Equal("outline", progress[0]["stage"]!.GetValue<string>());
        Assert.Contains(progress, p => p["event"]!.GetValue<string>() == "design.review" && p["status"]!.GetValue<string>() == "pass");
        Assert.Equal("ready", progress[^1]["status"]!.GetValue<string>());
        Assert.Equal("done", events[^1].Event);
        Assert.True(events[^1].Data["previewReady"]!.GetValue<bool>());

        var view = await Get(web.Http, $"/api/interviews/{id}");
        Assert.False(view["busy"]!.GetValue<bool>());
        // The stage chips and the review, from the stored design.
        var design = view["design"]!;
        Assert.Equal("ready", design["status"]!.GetValue<string>());
        Assert.Equal(["outline", "assets", "tables", "signals", "stories", "review"], design["stages"]!.AsArray().Select(s => s!["stage"]!.GetValue<string>()));
        Assert.All(design["stages"]!.AsArray().Take(5), s => Assert.Equal(("accepted", 1), (s!["status"]!.GetValue<string>(), s["attempts"]!.GetValue<int>())));
        Assert.Equal("pass", design["stages"]![5]!["status"]!.GetValue<string>());
        Assert.Equal("pass", design["review"]!["verdict"]!.GetValue<string>());
        // The plan is built from the design: its own areas, equipment, tables, tags and stories.
        var plan = view["plan"]!;
        Assert.Equal(["Melt Shop", "Slab Caster", "Hot Strip Mill"], plan["areas"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()).Take(3));
        Assert.Contains(plan["areas"]![0]!["assets"]!.AsArray(), a => a!["id"]!.GetValue<string>() == "EAF1");
        Assert.Contains(plan["flows"]!.AsArray(), f => f!["buffer"]!.GetValue<string>() == "tap_ladles");
        Assert.Contains(plan["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>() == "plantestdesign_heats");
        Assert.True(plan["tagCount"]!.GetValue<int>() > 10);
        Assert.Contains(plan["tagGroups"]!.AsArray(), g => g!["asset"]?.GetValue<string>() == "EAF1");
        Assert.NotEmpty(plan["stories"]![0]!["moments"]!.AsArray());
        // Approve offers the design engine's tables; the preview is the design report.
        Assert.Equal("design", view["previewKind"]!.GetValue<string>());
        var approval = view["approval"]!;
        Assert.True(approval["valid"]!.GetValue<bool>());
        Assert.Equal("design", approval["engine"]!.GetValue<string>());
        Assert.Contains("plantestdesign_work_orders", approval["tables"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Contains("plantestdesign_heats", approval["tables"]!.AsArray().Select(t => t!.GetValue<string>()));
        // The Gage kit of the draft comes from the design (phase 10): its stories, tables and tags.
        var kit = await web.Http.GetAsync($"/api/interviews/{id}/gage/prompts?format=json");
        Assert.Equal(HttpStatusCode.OK, kit.StatusCode);
        var prompts = (await kit.Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Equal("The bearing that keeps failing", prompts[0]!["title"]!.GetValue<string>());
        Assert.Contains("plantestdesign_downtime_events", prompts[0]!["prompt"]!.GetValue<string>());
        var connect = await web.Http.GetAsync($"/api/interviews/{id}/gage/connect");
        Assert.Equal(HttpStatusCode.OK, connect.StatusCode);
        Assert.Contains("`plantestdesign_heats`", await connect.Content.ReadAsStringAsync());
        Assert.Contains("| `Roll.FM1.F3BearingVibMmS` |", await (await web.Http.GetAsync($"/api/interviews/{id}/gage/atlas")).Content.ReadAsStringAsync());
        // The chat shows the design tool's chip, never the tool results.
        Assert.Contains(view["messages"]!.AsArray(), m => m!["role"]!.GetValue<string>() == "tool" && m["text"]!.GetValue<string>() == InterviewTools.Activity(InterviewTools.DesignPlant));
        // The design's token use is stored on a notice row, which is bookkeeping and never shown.
        Assert.DoesNotContain(view["messages"]!.AsArray(), m => m!["role"]!.GetValue<string>() == "notice");
        Assert.Equal(6, model.StageCalls);
    }

    [Fact]
    public async Task TheDesignsViewListsSavedDesignsAndANewInterviewStartsFromOne()
    {
        var model = new DesignModel();
        model.Steps.AddRange(DesignTurn("PlanTestSaved"));
        model.Steps.Add(_ => Reply("end_turn", Text("This starts from PlanTestSaved. What should change?")));
        await using var web = await Start(model);
        var first = (await NewInterview(web.Http))["id"]!.GetValue<Guid>();
        await Send(web.Http, first, "A steel mini-mill.");

        var list = (await Get(web.Http, "/api/designs"))["designs"]!.AsArray();
        var saved = Assert.Single(list)!;
        Assert.Equal(("PlanTestSaved", 1, "ready"), (saved["simulation"]!.GetValue<string>(), saved["version"]!.GetValue<int>(), saved["status"]!.GetValue<string>()));
        Assert.Equal("steel", saved["industry"]!.GetValue<string>());
        Assert.Empty((await Get(web.Http, "/api/designs?q=data%20hall"))["designs"]!.AsArray());
        string designId = saved["id"]!.GetValue<string>();

        var detail = await Get(web.Http, $"/api/designs/{designId}");
        Assert.Equal(5, detail["calls"]!.AsArray().Count);
        Assert.All(detail["calls"]!.AsArray(), c => Assert.True(c!["accepted"]!.GetValue<bool>()));
        Assert.Single(detail["reviews"]!.AsArray());
        Assert.Equal("PlanTestSaved", detail["plan"]!["simulation"]!.GetValue<string>());

        // Start from this: a design interview with the saved design as its base and draft.
        var started = await NewInterview(web.Http, new { basedOn = designId });
        Assert.Equal(InterviewFlavors.Design, started["flavor"]!.GetValue<string>());
        Assert.Equal(designId, started["basedOn"]!["id"]!.GetValue<string>());
        Assert.Equal("PlanTestSaved", started["plan"]!["simulation"]!.GetValue<string>());
        Assert.Null(started["preview"]); // a new preview is needed before approval
        await Send(web.Http, started["id"]!.GetValue<Guid>(), "Reuse it for the Gulf Coast team.");
        string facts = FirstUserText(model.InterviewRequests[^1]);
        Assert.Contains($"saved design {designId}", facts);
        Assert.Contains("based_on_design", facts);

        var missing = await web.Http.PostAsync("/api/interviews", JsonBody(new { basedOn = Guid.NewGuid() }));
        Assert.Equal((HttpStatusCode.NotFound, "design.not_found"), (missing.StatusCode, await ErrorCode(missing)));
        var bad = await web.Http.PostAsync("/api/interviews", JsonBody(new { basedOn = "not-an-id" }));
        Assert.Equal((HttpStatusCode.BadRequest, "interview.invalid_based_on"), (bad.StatusCode, await ErrorCode(bad)));
        Assert.Equal("design.not_found", await ErrorCode(await web.Http.GetAsync($"/api/designs/{Guid.NewGuid()}")));
    }

    // ---------------- approve, host and rebuild (live Postgres) ----------------

    [Fact]
    public async Task ADesignIsApprovedAndHostedWithTheDesignEngineAndARebuildNeedsBothConfirmations()
    {
        if (Connection is null) return; // needs FLOWSIM_TEST_PG
        string name = "PlanTestDsgn" + Guid.NewGuid().ToString("N")[..6];
        using var registry = new PostgresWebPlantRegistry(Connection);
        var datasets = new InMemoryPlantDatasets();
        var model = new DesignModel();
        string? firstDesign = null;
        model.Steps.AddRange(DesignTurn(name));
        model.Steps.AddRange(DesignTurn(name, basedOn: () => firstDesign!, changeStages: ["stories"]));
        await using var web = await Start(model, Connection, hostPlants: true, registry: registry, datasets: datasets);
        try
        {
            var id = (await NewInterview(web.Http))["id"]!.GetValue<Guid>();
            await Send(web.Http, id, "A steel mini-mill.");
            firstDesign = (await Get(web.Http, $"/api/interviews/{id}"))["design"]!["id"]!.GetValue<string>();

            var approve = await web.Http.PostAsync($"/api/interviews/{id}/approve", JsonBody(new { confirm = true }));
            Assert.Equal(HttpStatusCode.Created, approve.StatusCode);
            var approved = (await approve.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.Equal("design", approved["engine"]!.GetValue<string>());
            Assert.True(approved["datasetCreated"]!.GetValue<bool>());
            Assert.Contains(name.ToLowerInvariant() + "_heats", approved["tables"]!.AsArray().Select(t => t!.GetValue<string>()));
            Assert.Equal(PlantEngines.Design, web.Services.Plants.Registration(name)!.Engine);
            Assert.Equal(DesignStatus.Approved, web.Designs.Get(Guid.Parse(firstDesign))!.Summary.Status);
            Assert.Equal("approve.unchanged", await ErrorCode(await web.Http.PostAsync($"/api/interviews/{id}/approve", JsonBody(new { confirm = true }))));
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            // A change re-runs only the stories stage; approving it rebuilds the plant in place.
            await Send(web.Http, id, "Make the red herring a mold level swing on night shift.");
            var view = await Get(web.Http, $"/api/interviews/{id}");
            Assert.Equal(name, view["approval"]!["replaces"]!.GetValue<string>());
            string secondDesign = view["design"]!["id"]!.GetValue<string>();
            Assert.NotEqual(firstDesign, secondDesign);
            Assert.Equal(firstDesign, view["design"]!["basedOn"]!.GetValue<string>());
            Assert.Equal(["kept", "kept", "kept", "kept", "accepted"], view["design"]!["stages"]!.AsArray().Take(5).Select(s => s!["status"]!.GetValue<string>()));

            // One step is not enough: the page sends replaceExisting only after the second confirmation.
            Assert.Equal("approve.replace_confirm_required", await ErrorCode(await web.Http.PostAsync($"/api/interviews/{id}/approve", JsonBody(new { confirm = true }))));
            var rebuilt = await web.Http.PostAsync($"/api/interviews/{id}/approve", JsonBody(new { confirm = true, replaceExisting = true }));
            Assert.Equal(HttpStatusCode.Created, rebuilt.StatusCode);
            var result = (await rebuilt.Content.ReadFromJsonAsync<JsonObject>())!;
            Assert.True(result["replaced"]!.GetValue<bool>());
            Assert.True(result["datasetEmptied"]!.GetValue<bool>());
            Assert.Equal(PlantEngines.Design, web.Services.Plants.Registration(name)!.Engine);
            Assert.Equal(DesignStatus.Approved, web.Designs.Get(Guid.Parse(secondDesign))!.Summary.Status);
            Assert.Equal(DesignStatus.Superseded, web.Designs.Get(Guid.Parse(firstDesign))!.Summary.Status);
            Assert.Null((await Get(web.Http, $"/api/interviews/{id}"))["approval"]);
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            // The plant browser and downloads describe the plant from its design (phase 10).
            string prefix = name.ToLowerInvariant() + "_";
            var summary = await Get(web.Http, $"/api/browse/{name}");
            Assert.Equal(("design", "Corpus Christi Works"), (summary["engine"]!.GetValue<string>(), summary["site"]!["name"]!.GetValue<string>()));
            Assert.Equal(["Melt Shop", "Slab Caster", "Hot Strip Mill"], summary["areas"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()));
            Assert.Contains(summary["flows"]!.AsArray(), f => f!["id"]!.GetValue<string>() == "tap_ladles" && f["material"]!.GetValue<string>() == "liquid_steel");
            Assert.NotEmpty(summary["stories"]![0]!["moments"]!.AsArray());
            var overview = await Get(web.Http, $"/api/browse/{name}/overview");
            Assert.True(overview["counts"]!["heats"]!.GetValue<long>() > 0);
            Assert.NotEmpty(overview["states"]!.AsArray());
            Assert.NotEmpty(overview["insight"]!["kpis"]!.AsArray());
            Assert.Null(overview["insightProblem"]);
            var tables = (await web.Http.GetFromJsonAsync<JsonArray>($"/api/browse/{name}/tables"))!;
            Assert.Contains(tables, t => t!["name"]!.GetValue<string>() == prefix + "heats" && t["rows"]!.GetValue<long>() > 0);
            var rows = await Get(web.Http, $"/api/browse/{name}/tables/{prefix}heats/rows?sort=tapped_utc");
            Assert.Equal("heat_id", rows["columns"]![0]!.GetValue<string>());
            var series = await Get(web.Http, $"/api/browse/{name}/series");
            Assert.Contains(series["lines"]![0]!["equipment"]!.AsArray(), e => e!["id"]!.GetValue<string>() == "EAF1");
            var guide = await web.Http.GetAsync($"/api/plants/{name}/demo-guide");
            Assert.Equal(HttpStatusCode.OK, guide.StatusCode);
            Assert.Contains("**The reveal:**", await guide.Content.ReadAsStringAsync());
            Assert.Contains($"`{prefix}heats`", await (await web.Http.GetAsync($"/api/plants/{name}/gage/connect")).Content.ReadAsStringAsync());
            Assert.Contains("\"engine\": \"design\"", await (await web.Http.GetAsync($"/api/plants/{name}/connect-spec?format=json")).Content.ReadAsStringAsync());

            var removed = await web.Http.DeleteAsync($"/api/plants/{name}?confirm=true&deleteDataset=true");
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            Assert.Null(web.Services.Plants.Registration(name));
            Assert.False(datasets.Current.ContainsKey(name));
        }
        finally { Cleanup(name); }
    }

    private async Task WaitForState(Harness web, string name, string state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var plant = (await Get(web.Http, "/api/plants"))["plants"]!.AsArray().OfType<JsonObject>().FirstOrDefault(p => p["simulation"]!.GetValue<string>() == name);
            last = plant?["hosting"]?["state"]?.GetValue<string>();
            if (last == state) return;
            await Task.Delay(250);
        }
        output.WriteLine($"Last state: {last}");
        Assert.Fail($"Timed out waiting for {name} to be {state}.");
    }

    private static void Cleanup(string simulation)
    {
        Assert.StartsWith("PlanTest", simulation);
        using var store = new PlantStore(Connection!);
        if (store.Registration(simulation) is not null) store.Remove(simulation);
    }
}
