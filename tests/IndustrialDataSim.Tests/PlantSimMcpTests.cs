using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;
using Microsoft.AspNetCore.Builder;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The MCP server at /mcp (plan docs/12172026_design-files-mcp-evergreen-stories, phase 3),
/// driven by the SDK's own client over a real Kestrel: the tools and their schemas, the
/// design-file round trip, confirm on destructive tools, the host and Origin checks and the
/// request limit. Offline tests point the plant store at a closed port (any database use would
/// fail them); the hosted round trip needs FLOWSIM_TEST_PG and uses a PlanTest name.
/// </summary>
public class PlantSimMcpTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string StorylineFolder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "storylines");
    private static string? Connection => Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");
    private const string NoDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";
    private const string Fixture = "recurring-stories-demo";
    private static readonly DateTimeOffset OddNow = new(2026, 12, 17, 14, 23, 47, TimeSpan.Zero);

    private static readonly string[] ToolNames =
    [
        "build_plant", "get_design_format", "get_example", "get_integration_spec", "get_table_rows", "get_tag_values",
        "list_examples", "list_plants", "plant_status", "preview_design", "remove_plant", "start_plant", "stop_plant",
        "story_moments", "update_plant", "validate_design"
    ];

    private sealed class Harness : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required Uri BaseAddress { get; init; }
        public required McpClient Client { get; init; }
        public required WebServices Services { get; init; }
        public required InMemoryDesignStore Designs { get; init; }
        public required InMemoryPlantDatasets Datasets { get; init; }
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    private static async Task<Harness> Start(string connection = NoDatabase, bool hostPlants = false, IWebPlantRegistry? registry = null, DateTimeOffset? clock = null)
    {
        var (library, errors) = InterviewLibrary.Load(StorylineFolder);
        Assert.True(library is not null, JsonSerializer.Serialize(errors));
        var designs = new InMemoryDesignStore();
        var datasets = new InMemoryPlantDatasets();
        var services = new WebServices
        {
            Library = library!,
            Interviews = new InMemoryInterviewStore(),
            Designs = designs,
            Plants = new PlantStore(connection),
            Registry = registry ?? new InMemoryWebPlantRegistry(),
            Model = () => throw new InvalidOperationException("The MCP tools never call the model."),
            Gage = new GageHealth(_ => Task.FromResult(new GageCheckResult("anthropic/claude", "test", "ok", 1, 1, ["anthropic/claude"])), "anthropic/claude"),
            Historian = _ => null,
            Datasets = datasets,
            Log = new JsonLog(TextWriter.Synchronized(new StringWriter())),
            DemoGuideTemplate = File.ReadAllText(Path.Combine(StorylineFolder, "demo-guide.md")),
            HostingOptions = new PlantHostingOptions { FirstBackoff = TimeSpan.FromMilliseconds(200), ElsewhereRecheck = TimeSpan.FromMilliseconds(300) },
            Clock = clock is { } fixedNow ? () => fixedNow : () => DateTimeOffset.UtcNow
        };
        var app = WebApp.Build(new WebOptions { Urls = "http://127.0.0.1:0", CheckGageAtStartup = false, HostPlants = hostPlants }, services);
        await app.StartAsync();
        var baseAddress = new Uri(app.Urls.First());
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(baseAddress, WebApp.McpPath), TransportMode = HttpTransportMode.StreamableHttp });
        var client = await McpClient.CreateAsync(transport);
        return new Harness { App = app, BaseAddress = baseAddress, Client = client, Services = services, Designs = designs, Datasets = datasets };
    }

    private static JsonObject Design(string? simulation = null)
    {
        var design = DesignFixtures.Json(Fixture);
        if (simulation is not null) design["simulation"] = simulation;
        return design;
    }

    /// <summary>Calls a tool with arguments given as an anonymous object (each becomes a JSON value).</summary>
    private static async Task<CallToolResult> Call(Harness web, string tool, object? arguments = null)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (arguments is not null)
            foreach (var property in JsonSerializer.SerializeToElement(arguments).EnumerateObject())
                values[property.Name] = property.Value.Clone();
        return await web.Client.CallToolAsync(tool, values);
    }

    private static string Text(CallToolResult result) => Assert.Single(result.Content.OfType<TextContentBlock>()).Text;

    private static JsonObject Answer(CallToolResult result)
    {
        Assert.True(result.IsError != true, Text(result));
        return JsonNode.Parse(Text(result))!.AsObject();
    }

    private static (string Code, string Message, JsonArray? Errors) Refusal(CallToolResult result)
    {
        Assert.True(result.IsError == true, "expected a tool error: " + Text(result));
        var body = JsonNode.Parse(Text(result))!.AsObject();
        return (body["error"]!["code"]!.GetValue<string>(), body["error"]!["message"]!.GetValue<string>(), body["errors"] as JsonArray);
    }

    // ---------------- the server and its tools ----------------

    [Fact]
    public async Task TheServerListsItsToolsWithSchemasAndTeachesTheWorkflow()
    {
        await using var web = await Start();
        Assert.Equal(PlantSimMcp.ServerName, web.Client.ServerInfo?.Name);
        string instructions = web.Client.ServerInstructions ?? "";
        foreach (var step in new[] { "get_design_format", "validate_design", "preview_design", "build_plant", "story_moments", "get_integration_spec", "confirm: true" })
            Assert.Contains(step, instructions);
        Assert.Contains("does not build Connect", instructions);

        var tools = await web.Client.ListToolsAsync();
        Assert.Equal(ToolNames, tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name);
            Assert.Equal(JsonValueKind.Object, tool.JsonSchema.ValueKind);
        }
        var validate = tools.Single(t => t.Name == "validate_design").ProtocolTool;
        Assert.Contains("design", validate.InputSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.True(validate.Annotations?.ReadOnlyHint);
        foreach (var destructive in new[] { "update_plant", "remove_plant" })
        {
            var tool = tools.Single(t => t.Name == destructive).ProtocolTool;
            Assert.True(tool.Annotations?.DestructiveHint, destructive);
            Assert.True(tool.InputSchema.GetProperty("properties").TryGetProperty("confirm", out _), destructive);
        }
        var build = tools.Single(t => t.Name == "build_plant").ProtocolTool;
        Assert.False(build.Annotations?.ReadOnlyHint ?? false);
    }

    [Fact]
    public async Task TheFormatAndExamplesComeFromTheBuildItself()
    {
        await using var web = await Start();
        string contents = Text(await Call(web, "get_design_format"));
        Assert.Contains("# Plant design format", contents);
        Assert.Contains("- Stories (", contents);
        Assert.StartsWith("## Stories", Text(await Call(web, "get_design_format", new { section = "stories" })));
        Assert.StartsWith("## Formulas", Text(await Call(web, "get_design_format", new { section = "Form" })));
        Assert.Contains("## Error code list", Text(await Call(web, "get_design_format", new { section = "all" })));
        Assert.Equal("mcp.unknown_section", Refusal(await Call(web, "get_design_format", new { section = "Nothing like it" })).Code);

        var examples = Answer(await Call(web, "list_examples"))["examples"]!.AsArray();
        Assert.Equal(["biologics-suite", "datacenter-hall", "recurring-stories-demo", "steel-melt-cast-roll"], examples.Select(e => e!["name"]!.GetValue<string>()));
        Assert.True(examples.Single(e => e!["name"]!.GetValue<string>() == Fixture)!["recurringStories"]!.GetValue<bool>());

        // The steel file (40 KB) comes whole; the recurring one (100 KB) as an outline, then a field at a time.
        Assert.Equal("plant-design", Answer(await Call(web, "get_example", new { name = "steel-melt-cast-roll" }))["kind"]!.GetValue<string>());
        var outline = Answer(await Call(web, "get_example", new { name = Fixture }));
        Assert.Contains(outline["fields"]!.AsArray(), f => f!["field"]!.GetValue<string>() == "stories" && f["items"]!.GetValue<int>() == 3);
        var stories = JsonNode.Parse(Text(await Call(web, "get_example", new { name = Fixture, section = "stories" })))!.AsArray();
        Assert.Equal(3, stories.Count);
        Assert.Equal("mcp.unknown_example", Refusal(await Call(web, "get_example", new { name = "no-such-plant" })).Code);
    }

    // ---------------- validate, preview and the integration spec (no database) ----------------

    [Fact]
    public async Task ALargeDesignIsValidatedAndPreviewedWithoutWritingAnything()
    {
        await using var web = await Start(clock: OddNow);
        var design = Design();
        Assert.True(design.ToJsonString().Length > WebApp.MaxRequestBytes, "the fixture should be larger than the 64 KiB limit of the page's routes");

        var valid = Answer(await Call(web, "validate_design", new { design }));
        Assert.True(valid["valid"]!.GetValue<bool>(), valid.ToJsonString());
        Assert.Equal(3, valid["recurringStories"]!.GetValue<int>());
        // The design may also be sent as a string holding the file.
        Assert.True(Answer(await Call(web, "validate_design", new { design = design.ToJsonString() }))["valid"]!.GetValue<bool>());

        var broken = Design();
        broken["backfill"] = "999d";
        var invalid = Answer(await Call(web, "validate_design", new { design = broken }));
        Assert.False(invalid["valid"]!.GetValue<bool>());
        Assert.Contains(invalid["issues"]!.AsArray(), i => i!["path"]!.GetValue<string>() == "$.backfill");
        Assert.Equal("design_file.design_required", Refusal(await Call(web, "validate_design", new { design = 42 })).Code);

        var preview = Answer(await Call(web, "preview_design", new { design, hours = 24 }));
        Assert.Equal(0, preview["blockingFindings"]!.GetValue<int>());
        Assert.Empty(preview["issues"]!.AsArray());
        Assert.Contains(preview["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>() == "evergreenhall3_generator_holds");
        Assert.NotEmpty(preview["occurrences"]!.AsArray());
        Assert.Equal("design_file.invalid_hours", Refusal(await Call(web, "preview_design", new { design, hours = 721 })).Code);
        var refused = Refusal(await Call(web, "preview_design", new { design = broken }));
        Assert.Equal("design_file.invalid", refused.Code);
        Assert.Contains(refused.Errors!, e => e!["path"]!.GetValue<string>() == "$.backfill");

        var spec = Answer(await Call(web, "get_integration_spec", new { design }));
        Assert.Equal(("EvergreenHall3", false), (spec["dataset"]!.GetValue<string>(), spec["built"]!.GetValue<bool>()));
        Assert.Contains(spec["spec"]!["atlas"]!["instances"]!.AsArray(), i => i!["type"]!.GetValue<string>() == "Site");
        Assert.Contains("Connect mapping spec", Text(await Call(web, "get_integration_spec", new { design, format = "markdown" })));
        Assert.Equal("mcp.name_or_design", Refusal(await Call(web, "get_integration_spec")).Code);
        Assert.Equal("mcp.name_or_design", Refusal(await Call(web, "get_integration_spec", new { name = "EvergreenHall3", design })).Code);

        Assert.Empty(web.Datasets.Current);
        Assert.Empty(web.Designs.ListAll());
        Assert.Empty(web.Services.Interviews.ApprovedSimulations());
    }

    [Fact]
    public async Task DestructiveToolsDoNothingWithoutConfirm()
    {
        await using var web = await Start();
        var update = Refusal(await Call(web, "update_plant", new { name = "EvergreenHall3", design = Design() }));
        Assert.Equal("design_file.confirm_required", update.Code);
        Assert.Contains("confirm: true", update.Message);
        var remove = Refusal(await Call(web, "remove_plant", new { name = "EvergreenHall3", deleteDataset = true }));
        Assert.Equal("remove.confirm_required", remove.Code);
        Assert.Contains("confirm: true", remove.Message);
        // With confirm, a plant this page did not build is still refused.
        Assert.Equal("plant.not_owned", Refusal(await Call(web, "remove_plant", new { name = "EvergreenHall3", confirm = true })).Code);
        Assert.Empty(web.Datasets.Current);
        Assert.Empty(web.Designs.ListAll());
    }

    // ---------------- the request guard on /mcp ----------------

    private static HttpRequestMessage Initialize(Uri baseAddress, string? origin = null, string? host = null)
    {
        const string body = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}""";
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseAddress, WebApp.McpPath)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (host is not null) request.Headers.Host = host;
        return request;
    }

    private static async Task<string> ErrorCode(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>();

    [Fact]
    public async Task TheEndpointRefusesForeignHostsForeignOriginsAndOversizedRequests()
    {
        await using var web = await Start();
        using var http = new HttpClient();

        var foreignHost = await http.SendAsync(Initialize(web.BaseAddress, host: "rebound.example"));
        Assert.Equal(HttpStatusCode.MisdirectedRequest, foreignHost.StatusCode);
        Assert.Equal("web.host_not_allowed", await ErrorCode(foreignHost));

        var foreignOrigin = await http.SendAsync(Initialize(web.BaseAddress, origin: "http://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);
        Assert.Equal("web.cross_origin", await ErrorCode(foreignOrigin));
        // Every method, not only the ones that change state.
        var get = new HttpRequestMessage(HttpMethod.Get, new Uri(web.BaseAddress, WebApp.McpPath));
        get.Headers.Add("Origin", "http://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(get)).StatusCode);

        // The page's own origin and no origin (an MCP client) are answered by the MCP server.
        string own = web.BaseAddress.GetLeftPart(UriPartial.Authority);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Initialize(web.BaseAddress, origin: own))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Initialize(web.BaseAddress))).StatusCode);

        var huge = new HttpRequestMessage(HttpMethod.Post, new Uri(web.BaseAddress, WebApp.McpPath))
        {
            Content = new StringContent(new string(' ', (int)WebApp.MaxMcpRequestBytes + 1), Encoding.UTF8, "application/json")
        };
        // Wait for the server's answer before sending the body: it refuses on Content-Length alone.
        huge.Headers.ExpectContinue = true;
        var tooLarge = await http.SendAsync(huge);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal("mcp.request_too_large", await ErrorCode(tooLarge));
    }

    [Fact]
    public async Task ADesignOverTheEndpointLimitIsRefusedWithWhatToDo()
    {
        await using var web = await Start();
        // A 1.5 MiB design (padded with whitespace, which JSON allows) is accepted; over 2 MiB is refused by the service.
        string padded = Design().ToJsonString() + new string(' ', 1536 * 1024);
        Assert.True(Answer(await Call(web, "validate_design", new { design = padded }))["valid"]!.GetValue<bool>());
        var tooLarge = Answer(await Call(web, "validate_design", new { design = "{" + new string(' ', DesignFileService.MaxDesignBytes) + "}" }));
        Assert.Equal("design_file.too_large", tooLarge["issues"]![0]!["code"]!.GetValue<string>());
    }

    // ---------------- build, run, read, update and remove (live Postgres) ----------------

    [Fact]
    public async Task APlantIsBuiltCheckedStoppedUpdatedAndRemovedThroughTheTools()
    {
        if (Connection is null) return; // needs FLOWSIM_TEST_PG
        string name = "PlanTestMcp" + Guid.NewGuid().ToString("N")[..6];
        using var registry = new PostgresWebPlantRegistry(Connection);
        await using var web = await Start(Connection, hostPlants: true, registry: registry);
        try
        {
            var build = Answer(await Call(web, "build_plant", new { design = Design(name), backfillDays = 2 }));
            Assert.Equal(("design", name, true), (build["engine"]!.GetValue<string>(), build["dataset"]!.GetValue<string>(), build["datasetCreated"]!.GetValue<bool>()));
            Assert.True(web.Datasets.Current.ContainsKey(name));
            Assert.Equal("design_file.plant_exists", Refusal(await Call(web, "build_plant", new { design = Design(name) })).Code);
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            Assert.Contains(Answer(await Call(web, "list_plants"))["plants"]!.AsArray(), p => p!["simulation"]!.GetValue<string>() == name);
            var stories = Answer(await Call(web, "story_moments", new { name, pastDays = 2, aheadDays = 10 }));
            Assert.Equal(3, stories["stories"]!.AsArray().Count);
            Assert.Equal("design_file.invalid_window", Refusal(await Call(web, "story_moments", new { name, pastDays = 31 })).Code);
            var spec = Answer(await Call(web, "get_integration_spec", new { name }));
            Assert.Equal((name, true), (spec["dataset"]!.GetValue<string>(), spec["built"]!.GetValue<bool>()));

            // Data checks: the table list, a few rows, a bad table; tags need a Historian (none in tests).
            var tables = Answer(await Call(web, "get_table_rows", new { name }))["tables"]!.AsArray();
            string table = tables.First(t => t!["name"]!.GetValue<string>().EndsWith("_downtime_events", StringComparison.Ordinal))!["name"]!.GetValue<string>();
            var rows = Answer(await Call(web, "get_table_rows", new { name, table, limit = 3 }));
            Assert.InRange(rows["rows"]!.AsArray().Count, 1, 3);
            Assert.Equal(3, rows["pageSize"]!.GetValue<int>());
            var unknown = Refusal(await Call(web, "get_table_rows", new { name, table = "no_such_table" }));
            Assert.Equal("browse.unknown_table", unknown.Code);
            Assert.Contains("without table", unknown.Message);
            Assert.Equal("mcp.invalid_limit", Refusal(await Call(web, "get_table_rows", new { name, table, limit = 51 })).Code);
            Assert.NotNull(Answer(await Call(web, "get_tag_values", new { name }))["lines"]);
            Assert.Equal("browse.historian_unavailable", Refusal(await Call(web, "get_tag_values", new { name, tags = new[] { "Hall3.CH1.PowerKW" } })).Code);

            // Stop and start keep everything.
            Assert.Equal("stopped", Answer(await Call(web, "stop_plant", new { name }))["state"]!.GetValue<string>());
            Assert.False(Answer(await Call(web, "plant_status", new { name }))["hostingEnabled"]!.GetValue<bool>());
            Answer(await Call(web, "start_plant", new { name }));
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            // Update: needs confirm, then rebuilds in place.
            var changed = Design(name);
            changed["backfill"] = "2d";
            changed["stories"]![0]!["title"] = "The CRAH fan that keeps failing";
            Assert.Equal("design_file.confirm_required", Refusal(await Call(web, "update_plant", new { name, design = changed })).Code);
            Assert.True(Answer(await Call(web, "update_plant", new { name, design = changed, confirm = true }))["datasetEmptied"]!.GetValue<bool>());
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            var removed = Answer(await Call(web, "remove_plant", new { name, confirm = true, deleteDataset = true }));
            Assert.True(removed["datasetDeleted"]!.GetValue<bool>());
            Assert.Null(web.Services.Plants.Registration(name));
            Assert.False(web.Datasets.Current.ContainsKey(name));
            Assert.Equal("design_file.plant_not_found", Refusal(await Call(web, "plant_status", new { name })).Code);
        }
        finally { Cleanup(name); }
    }

    private async Task WaitForState(Harness web, string name, string state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = Answer(await Call(web, "plant_status", new { name }))["state"]?.GetValue<string>();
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
