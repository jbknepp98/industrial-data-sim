using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;
using Microsoft.AspNetCore.Builder;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The design-file service (plan docs/12172026_design-files-mcp-evergreen-stories, phase 2)
/// over a real Kestrel: validate, preview, integration spec and the request checks need no
/// database (the plant store points at a closed port, so any database use would fail the
/// test); the story report is checked on the fixture's own run; build, update, stories,
/// status and remove of a hosted plant need FLOWSIM_TEST_PG and use PlanTest names.
/// The fixture is examples/designs/recurring-stories-demo.json (about 100 KB, over the
/// 64 KiB limit of the other routes).
/// </summary>
public class DesignFileServiceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string StorylineFolder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "storylines");
    private static string? Connection => Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");
    private const string NoDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1";
    private const string Fixture = "recurring-stories-demo";
    private static readonly DateTimeOffset OddNow = new(2026, 12, 17, 14, 23, 47, TimeSpan.Zero);

    private sealed class Harness : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Http { get; init; }
        public required WebServices Services { get; init; }
        public required InMemoryDesignStore Designs { get; init; }
        public required InMemoryPlantDatasets Datasets { get; init; }
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    /// <summary>
    /// <paramref name="clock"/> fixes "now" for the offline tests so their results do not depend on
    /// the day the suite runs. Hosted plants use the real clock.
    /// </summary>
    private static async Task<Harness> Start(string connection = NoDatabase, bool hostPlants = false, IWebPlantRegistry? registry = null, DateTimeOffset? clock = null, string? readerSecretHint = null)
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
            Model = () => throw new InvalidOperationException("Design files never call the model."),
            Gage = new GageHealth(_ => Task.FromResult(new GageCheckResult("anthropic/claude", "test", "ok", 1, 1, ["anthropic/claude"])), "anthropic/claude"),
            Historian = _ => null,
            Datasets = datasets,
            Log = new JsonLog(TextWriter.Synchronized(new StringWriter())),
            DemoGuideTemplate = File.ReadAllText(Path.Combine(StorylineFolder, "demo-guide.md")),
            HostingOptions = new PlantHostingOptions { FirstBackoff = TimeSpan.FromMilliseconds(200), ElsewhereRecheck = TimeSpan.FromMilliseconds(300) },
            Clock = clock is { } fixedNow ? () => fixedNow : () => DateTimeOffset.UtcNow,
            ReaderSecretHint = ReaderSecretHint.Resolve(readerSecretHint)
        };
        var app = WebApp.Build(new WebOptions { Urls = "http://127.0.0.1:0", CheckGageAtStartup = false, HostPlants = hostPlants }, services);
        await app.StartAsync();
        var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromMinutes(3) };
        return new Harness { App = app, Http = http, Services = services, Designs = designs, Datasets = datasets };
    }

    private static HttpContent JsonBody(object value) => new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    private static HttpContent JsonText(string json) => new StringContent(json, Encoding.UTF8, "application/json");

    private static JsonObject Design(string? simulation = null)
    {
        var design = DesignFixtures.Json(Fixture);
        if (simulation is not null) design["simulation"] = simulation;
        return design;
    }

    private static async Task<JsonObject> Read(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonObject>())!;

    private static async Task<(HttpStatusCode Status, string Code)> Refusal(HttpResponseMessage response) =>
        (response.StatusCode, (await Read(response))["error"]!["code"]!.GetValue<string>());

    // ---------------- validate ----------------

    [Fact]
    public async Task ValidateAcceptsAFileOverTheUsualRequestLimit()
    {
        await using var web = await Start();
        string body = JsonSerializer.Serialize(new { design = Design() });
        Assert.True(body.Length > WebApp.MaxRequestBytes, "the fixture should be larger than the 64 KiB limit of other routes");
        var response = await web.Http.PostAsync("/api/design-files/validate", JsonText(body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await Read(response);
        Assert.True(result["valid"]!.GetValue<bool>(), result.ToJsonString());
        Assert.Equal("EvergreenHall3", result["simulation"]!.GetValue<string>());
        Assert.Equal(3, result["recurringStories"]!.GetValue<int>());
        Assert.Empty(result["issues"]!.AsArray());
        // The design may also be sent as a string holding the file.
        var asText = await Read(await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = Design().ToJsonString() })));
        Assert.True(asText["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ValidateListsIssuesByCodeAndPathAndRefusesWhatIsNotADesign()
    {
        await using var web = await Start();
        var broken = Design();
        broken["backfill"] = "999d";
        var result = await Read(await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = broken })));
        Assert.False(result["valid"]!.GetValue<bool>());
        Assert.Contains(result["issues"]!.AsArray(), i => i!["path"]!.GetValue<string>() == "$.backfill" && i["code"]!.GetValue<string>().Length > 0 && i["message"]!.GetValue<string>().Length > 0);

        var twoPointZero = await Read(await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = new { simulation = "Old", tagRoot = "Old" } })));
        Assert.False(twoPointZero["valid"]!.GetValue<bool>());
        var issue = Assert.Single(twoPointZero["issues"]!.AsArray())!;
        Assert.Equal(("design_file.not_a_design", "$.kind"), (issue["code"]!.GetValue<string>(), issue["path"]!.GetValue<string>()));
        Assert.Contains("plant-design", issue["message"]!.GetValue<string>());

        var notJson = await Read(await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = "{\"kind\": " })));
        Assert.Equal("design_file.invalid_json", notJson["issues"]![0]!["code"]!.GetValue<string>());

        // The request's own shape: the file must be wrapped in {"design": ...}.
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.design_required"), await Refusal(await web.Http.PostAsync("/api/design-files/validate", JsonBody(Design()))));
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.body_required"), await Refusal(await web.Http.PostAsync("/api/design-files/validate", JsonText("[1]"))));
    }

    // ---------------- preview ----------------

    [Fact]
    public async Task PreviewRunsTheDesignAndReportsFindingsTablesAndTheScheduleWithoutWriting()
    {
        // An odd "now" (not on the fixture's 12:00 anchor nor any tag's sample grid): a file
        // must preview cleanly whatever time it is built at (DesignAnchorTests covers more anchors).
        await using var web = await Start(clock: OddNow);
        var response = await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = Design(), hours = 24 }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await Read(response);
        Assert.Equal(24, preview["hours"]!.GetValue<int>());
        var span = preview["endUtc"]!.GetValue<DateTimeOffset>() - preview["startUtc"]!.GetValue<DateTimeOffset>();
        Assert.InRange(span, TimeSpan.FromHours(30 * 24 + 24), TimeSpan.FromHours(30 * 24 + 24) + TimeSpan.FromMinutes(1));
        Assert.Contains(preview["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>() == "evergreenhall3_generator_holds");
        Assert.Contains(preview["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>().EndsWith("_downtime_events", StringComparison.Ordinal) && t["rows"]!.GetValue<int>() > 0);
        Assert.True(preview["tagCount"]!.GetValue<int>() > 50);
        Assert.Empty(preview["tagsOutOfRange"]!.AsArray());
        // The fixture is clean: no blocking finding, so it is ready to build.
        Assert.True(preview["blockingFindings"]!.GetValue<int>() == 0, preview["findings"]!.ToJsonString());
        Assert.All(preview["findings"]!.AsArray(), f => Assert.NotEqual("blocking", f!["severity"]!.GetValue<string>()));
        // The recurring stories' occurrences in the run, and their moments with tags and physical table names.
        var occurrences = preview["occurrences"]!.AsArray();
        Assert.Contains(occurrences, o => o!["story"]!.GetValue<string>() == "row_c_warm" && o["number"]!.GetValue<int>() >= 1);
        var moment = preview["moments"]!.AsArray().First(m => m!["kind"]!.GetValue<string>() == "fail")!;
        Assert.NotEmpty(moment["tags"]!.AsArray());
        Assert.All(moment["rows"]!.AsArray(), r => Assert.StartsWith("evergreenhall3_", r!["table"]!.GetValue<string>()));
        Assert.Contains(preview["kpis"]!.AsArray(), k => k!["value"] is not null);
        // Nothing was written: no Dataset, no design stored, no interview approved (and no database exists).
        Assert.Empty(web.Datasets.Current);
        Assert.Empty(web.Designs.ListAll());
        Assert.Empty(web.Services.Interviews.ApprovedSimulations());

        Assert.Equal((HttpStatusCode.BadRequest, "design_file.invalid_hours"), await Refusal(await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = Design(), hours = 0 }))));
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.invalid_hours"), await Refusal(await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = Design(), hours = 721 }))));
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.invalid_option"), await Refusal(await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = Design(), hours = "a day" }))));
        var broken = Design();
        broken["backfill"] = "999d";
        var invalid = await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = broken }));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "design_file.invalid"), await Refusal(invalid));
    }

    [Fact]
    public async Task PreviewWarnsAboutARecurringStoryWithNoOccurrenceInTheBackfill()
    {
        // The 2026-12-18 live run: gen_start (first 2-10 d) with a 7-day backfill had no
        // occurrence when the plant was built, and nothing said so.
        await using var web = await Start(clock: OddNow);
        var shortHistory = Design();
        shortHistory["backfill"] = "7d";
        var preview = await Read(await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = shortHistory, hours = 1 })));
        var gaps = preview["findings"]!.AsArray().OfType<JsonObject>()
            .Where(f => f["code"]?.GetValue<string>() == "design.story.no_occurrence_in_backfill").ToList();
        var genStart = Assert.Single(gaps, f => f["path"]!.GetValue<string>() == "$.stories[2].recur.first");
        Assert.Equal(("minor", "stories"), (genStart["severity"]!.GetValue<string>(), genStart["section"]!.GetValue<string>()));
        Assert.Contains("gen_start", genStart["problem"]!.GetValue<string>());
        Assert.Contains("7d", genStart["fix"]!.GetValue<string>());
        // Only the stories whose first can pass 7 days are named (crah3_fan 1-5 d and row_c_warm 0-4 d fit), and nothing blocks.
        Assert.All(gaps, f => Assert.Equal("$.stories[2].recur.first", f["path"]!.GetValue<string>()));
        Assert.True(preview["blockingFindings"]!.GetValue<int>() == 0, preview["findings"]!.ToJsonString());

        // The schedule says whether the first occurrence falls after the anchor at this seed.
        var design = DesignLoader.Load(shortHistory.ToJsonString(), OddNow).Design!;
        var gap = Assert.Single(DesignStorySchedule.For(design).BackfillGaps());
        var first = DesignStorySchedule.For(design).Occurrence("gen_start", 1);
        Assert.Equal(first.StartUtc >= design.AnchorUtc ? first.StartUtc : null, gap.FirstStartUtc);
        Assert.Equal((TimeSpan.FromDays(10), TimeSpan.FromDays(7)), (gap.FirstHigh, gap.Backfill));

        // With the fixture's own 30-day backfill every story has an occurrence on day one.
        var full = await Read(await web.Http.PostAsync("/api/design-files/preview", JsonBody(new { design = Design(), hours = 1 })));
        Assert.DoesNotContain(full["findings"]!.AsArray(), f => f!["code"]?.GetValue<string>() == "design.story.no_occurrence_in_backfill");
    }

    // ---------------- build, update and remove: what is refused before any change ----------------

    [Fact]
    public async Task BuildUpdateAndRemoveRefuseBadRequestsBeforeChangingAnything()
    {
        await using var web = await Start();
        var broken = Design();
        broken["backfill"] = "999d";
        var invalid = await web.Http.PostAsync("/api/design-files", JsonBody(new { design = broken }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var body = await Read(invalid);
        Assert.Equal("design_file.invalid", body["error"]!["code"]!.GetValue<string>());
        Assert.Contains(body["errors"]!.AsArray(), e => e!["path"]!.GetValue<string>() == "$.backfill");
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.invalid_backfill_days"),
            await Refusal(await web.Http.PostAsync("/api/design-files", JsonBody(new { design = Design(), backfillDays = 61 }))));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "design_file.not_a_design"),
            await Refusal(await web.Http.PostAsync("/api/design-files", JsonBody(new { design = new { simulation = "Old" } }))));

        Assert.Equal((HttpStatusCode.BadRequest, "design_file.confirm_required"),
            await Refusal(await web.Http.PutAsync("/api/design-files/EvergreenHall3", JsonBody(new { design = Design() }))));
        var mismatch = await web.Http.PutAsync("/api/design-files/OtherPlant", JsonBody(new { design = Design(), confirm = true }));
        Assert.Equal((HttpStatusCode.Conflict, "design_file.name_mismatch"), await Refusal(mismatch));

        Assert.Equal((HttpStatusCode.BadRequest, "remove.confirm_required"), await Refusal(await web.Http.DeleteAsync("/api/plants/EvergreenHall3")));
        Assert.Equal((HttpStatusCode.Forbidden, "plant.not_owned"), await Refusal(await web.Http.DeleteAsync("/api/plants/EvergreenHall3?confirm=true")));
        // A plant this page did not build is not found by the design-file reads.
        Assert.Equal((HttpStatusCode.NotFound, "design_file.plant_not_found"), await Refusal(await web.Http.GetAsync("/api/design-files/EvergreenHall3")));
        Assert.Equal((HttpStatusCode.NotFound, "design_file.plant_not_found"), await Refusal(await web.Http.GetAsync("/api/design-files/EvergreenHall3/stories")));
        Assert.Equal((HttpStatusCode.NotFound, "design_file.plant_not_found"), await Refusal(await web.Http.GetAsync("/api/design-files/EvergreenHall3/integration-spec")));
        Assert.Equal((HttpStatusCode.BadRequest, "design_file.invalid_window"), await Refusal(await web.Http.GetAsync("/api/design-files/EvergreenHall3/stories?pastDays=31")));
        Assert.Empty(web.Datasets.Current);
        Assert.Empty(web.Designs.ListAll());
    }

    // ---------------- integration spec and body limits ----------------

    [Fact]
    public async Task TheIntegrationSpecOfAFileNamesTheDatasetItWouldGet()
    {
        await using var web = await Start();
        var spec = await Read(await web.Http.PostAsync("/api/design-files/integration-spec", JsonBody(new { design = Design() })));
        Assert.Equal(("EvergreenHall3", "EvergreenHall3", false), (spec["simulation"]!.GetValue<string>(), spec["dataset"]!.GetValue<string>(), spec["built"]!.GetValue<bool>()));
        Assert.Equal("design", spec["spec"]!["engine"]!.GetValue<string>());
        Assert.Contains(spec["spec"]!["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>() == "evergreenhall3_generator_holds");
        Assert.Contains(spec["atlasStarter"]!["instances"]!.AsArray(), i => i!["type"]!.GetValue<string>() == "Site");
        Assert.Contains("Connect mapping spec", spec["markdown"]!.GetValue<string>());
        Assert.Empty(web.Datasets.Current);
        // Without FLOWSIM_READER_SECRET_HINT the spec names no deployment path (found live on the Mini, 2026-12-18).
        Assert.Contains(ReaderSecretHint.Default, spec["spec"]!["database"]!["password"]!.GetValue<string>());
        Assert.Contains($"| Password | In {ReaderSecretHint.Default}.", spec["markdown"]!.GetValue<string>());
        Assert.DoesNotContain("flow-data-simulator/config", spec.ToJsonString());
    }

    [Fact]
    public async Task TheIntegrationSpecSaysWhereTheReaderPasswordIsKeptAsConfigured()
    {
        const string hint = "`~/plant-simulator/config/postgres.env` (FLOWSIM_READER_PASSWORD) on the demo host";
        await using var web = await Start(readerSecretHint: hint);
        var spec = await Read(await web.Http.PostAsync("/api/design-files/integration-spec", JsonBody(new { design = Design() })));
        Assert.Equal($"See {hint}. Never copy the password into specs or tickets.", spec["spec"]!["database"]!["password"]!.GetValue<string>());
        Assert.Contains($"| Password | In {hint}. Never paste it into specs or tickets. |", spec["markdown"]!.GetValue<string>());
    }

    [Fact]
    public async Task DesignFileRoutesTakeTwoMebibytesAndOtherRoutesKeepTheirLimit()
    {
        await using var web = await Start();
        // 1.5 MiB: the file padded with whitespace, which JSON allows after the object.
        string padded = Design().ToJsonString() + new string(' ', 1536 * 1024);
        var accepted = await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = padded }));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.True((await Read(accepted))["valid"]!.GetValue<bool>());

        var tooLarge = await web.Http.PostAsync("/api/design-files/validate", JsonBody(new { design = new string(' ', 2 * 1024 * 1024 + 1024) }));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "design_file.too_large"), await Refusal(tooLarge));

        var message = await web.Http.PostAsync($"/api/interviews/{Guid.NewGuid()}/messages", JsonBody(new { text = new string('x', 100 * 1024) }));
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "web.request_too_large"), await Refusal(message));
    }

    // ---------------- the story report ----------------

    [Fact]
    public void TheStoryReportListsPastOccurrencesFromTheRunAndUpcomingOnesFromTheSchedule()
    {
        var design = DesignFixtures.Load(DesignFixtures.Json(Fixture));
        // The plant has run ten days past its anchor; it delivered up to an hour ago.
        var now = design.AnchorUtc.AddDays(10);
        var through = now.AddHours(-1);
        var insight = DesignInsight.Compute(design, through, now);
        var report = DesignFileService.StoryReport(design, insight.RunMoments, through, now, pastDays: 30, aheadDays: 30);

        Assert.Equal(["crah3_fan", "gen_start", "row_c_warm"], report.Stories.Select(s => s.Story).Order(StringComparer.Ordinal));
        Assert.All(report.Stories, s => Assert.True(s.Recurs && s.LastStartUtc <= through && s.NextStartUtc > through, s.ToString()));

        Assert.NotEmpty(report.Past);
        foreach (var occurrence in report.Past)
        {
            Assert.True(occurrence.Occurrence >= 1);
            Assert.All(occurrence.Events, e => Assert.InRange(e.PlannedUtc, now.AddDays(-30), through));
            Assert.True(occurrence.TrendFromUtc < occurrence.Events[0].PlannedUtc && occurrence.TrendToUtc <= through);
            Assert.NotEmpty(occurrence.Tags);
        }
        // A failure that happened: its downtime and work order rows, how long ago, and the tags to trend.
        var failure = report.Past.SelectMany(o => o.Events).First(e => e.Kind == "fail" && e.HappenedUtc is not null);
        Assert.Contains(failure.Rows, r => r.Table == "evergreenhall3_downtime_events");
        Assert.Equal(Math.Round((now - failure.HappenedUtc!.Value).TotalHours, 1), failure.HoursAgo);
        Assert.NotEmpty(failure.Tags);

        Assert.NotEmpty(report.Upcoming);
        Assert.All(report.Upcoming.SelectMany(o => o.Events), e => Assert.True(e.PlannedUtc > through && e.PlannedUtc <= now.AddDays(30) && e.Rows.Count == 0 && e.HappenedUtc is null));
        // Upcoming events are named exactly as the engine will record them when they run.
        var later = DesignEngine.Run(design, now.AddDays(30)).StoryMoments;
        foreach (var occurrence in report.Upcoming)
            foreach (var storyEvent in occurrence.Events)
            {
                var happened = Assert.Single(later, m => m.Story == occurrence.Story && m.Occurrence == occurrence.Occurrence && m.Event == storyEvent.Event);
                Assert.Equal((happened.PlannedUtc, happened.Description), (storyEvent.PlannedUtc, storyEvent.Description));
                Assert.Equal(happened.Tags, storyEvent.Tags);
            }
        output.WriteLine($"past {report.Past.Count}, upcoming {report.Upcoming.Count}");

        // A narrow window keeps only what falls in it.
        var narrow = DesignFileService.StoryReport(design, insight.RunMoments, through, now, pastDays: 0, aheadDays: 0);
        Assert.Empty(narrow.Past);
        Assert.All(narrow.Upcoming.SelectMany(o => o.Events), e => Assert.InRange(e.PlannedUtc, through, now));
    }

    // ---------------- build, update, stories and remove of a hosted plant (live Postgres) ----------------

    [Fact]
    public async Task AFileIsBuiltHostedUpdatedInPlaceReportedAndRemoved()
    {
        if (Connection is null) return; // needs FLOWSIM_TEST_PG
        string name = "PlanTestFile" + Guid.NewGuid().ToString("N")[..6];
        using var registry = new PostgresWebPlantRegistry(Connection);
        await using var web = await Start(Connection, hostPlants: true, registry: registry);
        try
        {
            var built = await web.Http.PostAsync("/api/design-files", JsonBody(new { design = Design(name), backfillDays = 3 }));
            Assert.Equal(HttpStatusCode.Created, built.StatusCode);
            var build = await Read(built);
            Assert.Equal(("design", name, true), (build["engine"]!.GetValue<string>(), build["dataset"]!.GetValue<string>(), build["datasetCreated"]!.GetValue<bool>()));
            Assert.True(web.Datasets.Current.ContainsKey(name));
            var history = build["anchorUtc"]!.GetValue<DateTimeOffset>() - build["startUtc"]!.GetValue<DateTimeOffset>();
            Assert.InRange(history, TimeSpan.FromDays(3), TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1));
            var firstDesign = build["designId"]!.GetValue<Guid>();
            Assert.Equal(DesignStatus.Approved, web.Designs.Get(firstDesign)!.Summary.Status);
            Assert.Contains(name, web.Services.Interviews.ApprovedSimulations());
            Assert.Equal((HttpStatusCode.Conflict, "design_file.plant_exists"), await Refusal(await web.Http.PostAsync("/api/design-files", JsonBody(new { design = Design(name) }))));
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            var status = await Read(await web.Http.GetAsync($"/api/design-files/{name}"));
            Assert.Equal(("file", "live"), (status["source"]!.GetValue<string>(), status["state"]!.GetValue<string>()));
            Assert.Contains((await Read(await web.Http.GetAsync("/api/design-files")))["plants"]!.AsArray(), p => p!["simulation"]!.GetValue<string>() == name);

            var stories = await Read(await web.Http.GetAsync($"/api/design-files/{name}/stories?pastDays=3&aheadDays=10"));
            Assert.Equal(3, stories["stories"]!.AsArray().Count);
            Assert.NotEmpty(stories["upcoming"]!.AsArray());
            var spec = await Read(await web.Http.GetAsync($"/api/design-files/{name}/integration-spec"));
            Assert.Equal((name, true), (spec["dataset"]!.GetValue<string>(), spec["built"]!.GetValue<bool>()));

            // Rows by the physical name and by the design's plain name are the same table (found live, 2026-12-18).
            string physical = name.ToLowerInvariant() + "_change_requests";
            var byPhysical = await Read(await web.Http.GetAsync($"/api/browse/{name}/tables/{physical}/rows"));
            var byPlain = await Read(await web.Http.GetAsync($"/api/browse/{name}/tables/change_requests/rows"));
            Assert.Equal((physical, physical), (byPhysical["table"]!.GetValue<string>(), byPlain["table"]!.GetValue<string>()));
            Assert.Equal(byPhysical["total"]!.GetValue<long>(), byPlain["total"]!.GetValue<long>());
            Assert.Equal((HttpStatusCode.NotFound, "browse.unknown_table"), await Refusal(await web.Http.GetAsync($"/api/browse/{name}/tables/no_such_table/rows")));

            // Update: the same design is refused; a changed one needs confirm and rebuilds in place.
            var same = Design(name);
            same["backfill"] = "3d";
            Assert.Equal((HttpStatusCode.Conflict, "design_file.unchanged"), await Refusal(await web.Http.PutAsync($"/api/design-files/{name}", JsonBody(new { design = same, confirm = true }))));
            var changed = same.DeepClone().AsObject();
            changed["stories"]![0]!["title"] = "The CRAH fan that keeps failing";
            Assert.Equal((HttpStatusCode.BadRequest, "design_file.confirm_required"), await Refusal(await web.Http.PutAsync($"/api/design-files/{name}", JsonBody(new { design = changed }))));
            var updated = await web.Http.PutAsync($"/api/design-files/{name}", JsonBody(new { design = changed, confirm = true }));
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var update = await Read(updated);
            Assert.True(update["datasetEmptied"]!.GetValue<bool>());
            Assert.Equal(DesignStatus.Approved, web.Designs.Get(update["designId"]!.GetValue<Guid>())!.Summary.Status);
            Assert.Equal(DesignStatus.Superseded, web.Designs.Get(firstDesign)!.Summary.Status);
            await WaitForState(web, name, "live", TimeSpan.FromMinutes(4));

            var removed = await web.Http.DeleteAsync($"/api/plants/{name}?confirm=true&deleteDataset=true");
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            Assert.True((await Read(removed))["datasetDeleted"]!.GetValue<bool>());
            Assert.Null(web.Services.Plants.Registration(name));
            Assert.False(web.Datasets.Current.ContainsKey(name));
        }
        finally { Cleanup(name); }
    }

    private async Task WaitForState(Harness web, string name, string state, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var plant = (await Read(await web.Http.GetAsync("/api/plants")))["plants"]!.AsArray().OfType<JsonObject>().FirstOrDefault(p => p["simulation"]!.GetValue<string>() == name);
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
