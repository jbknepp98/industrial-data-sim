using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using IndustrialDataSim.Web;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Phase 10: the views, demo guide and Gage briefs of a 3.0 plant come from its design.
/// For each proving design (steel, data hall, biologics): the Connect spec and both briefs
/// name only tables and tags the plant has, the guide walks its stories with real times,
/// tags and rows, and none of it uses beverage words. The 2.0 guide and kit are covered,
/// unchanged, by the 2.0 web tests.
/// </summary>
[Collection("Design fixtures")]
public class DesignGuideTests(DesignFixtures fixtures, ITestOutputHelper output)
{
    public static IEnumerable<object[]> Names => DesignFixtures.Names.Select(n => new object[] { n });

    /// <summary>Words of the 2.0 beverage plants that must never appear in a steel, data hall or biologics plant's documents.</summary>
    private static readonly Regex BeverageWords = new(@"\b(bottl\w*|beverage\w*|brix|fillers?|labelers?|syrup|carbonat\w*|cases|skus?|soft drinks?|case packer)\b", RegexOptions.IgnoreCase);

    private const string Needs = """{"audience":{"industry":"the site in the user's words","product":"what it makes or provides","roles":["operations manager","reliability engineer"],"pains":["repeat failures nobody can explain"],"systems":["CMMS"]}}""";

    private (PlantDesign Design, DesignInsight Insight) Plant(string name)
    {
        var fixture = fixtures[name];
        return (fixture.Design, DesignInsight.FromRun(fixture.Run, fixture.Design.AnchorUtc, fixture.RunTime));
    }

    /// <summary>Every backticked name that starts with the plant's table prefix (a table, or a table in a query).</summary>
    private static HashSet<string> TableNames(string text, PlantDesign design) =>
        Regex.Matches(text, $@"\b{Regex.Escape(design.TablePrefix)}[a-z0-9_]+").Select(m => m.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>Every backticked dotted name (a Historian tag in the design's naming).</summary>
    private static HashSet<string> DottedNames(string text) =>
        Regex.Matches(text, @"`([A-Za-z][A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+){1,7})`").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(Names))]
    public void TheConnectSpecHasEveryTableOfTheRuntimeWithKeysAndReferencesThatExist(string name)
    {
        var design = fixtures[name].Design;
        var runtime = new DesignRuntimeModel(design);
        var tables = DesignConnectSpec.Tables(design);
        // Exactly the tables the runtime creates, in order, with the same columns and the standard columns last.
        Assert.Equal(runtime.Tables.Select(t => design.TablePrefix + t.Purpose), tables.Select(t => t.Name));
        foreach (var (table, spec) in runtime.Tables.Zip(tables))
        {
            Assert.Equal(table.Columns.Select(c => (c.Name, c.Type)), spec.BusinessColumns.Select(c => (c.Name, c.Type)));
            Assert.Equal(["row_version", "modified_utc", "is_deleted", "deleted_utc"], spec.Columns.TakeLast(4).Select(c => c.Name));
            Assert.Equal(table.Key, spec.Key);
            foreach (var reference in spec.References)
            {
                Assert.Contains(spec.Columns, c => c.Name == reference.Column);
                var target = Assert.Single(tables, t => t.Name == reference.Table);
                Assert.NotEqual(spec.Name, target.Name);
            }
        }
        var names = tables.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var json = JsonSerializer.SerializeToNode(DesignConnectSpec.Json(design, "PlanTestDataset"))!;
        Assert.All(TableNames(json.ToJsonString(), design), t => Assert.Contains(t, names));
        Assert.All(TableNames(DesignConnectSpec.Markdown(design), design), t => Assert.Contains(t, names));
        // Every domain table has a record template keyed by its key.
        Assert.Equal(design.Tables.Domain.Count, DesignConnectSpec.KeyTemplates(design).Count);
        Assert.All(DesignConnectSpec.KeyTemplates(design), t => Assert.Contains($"[{DesignConnectSpec.Pascal(design.Tables.Domain.First(d => d.Name == t.On).Key)}]", t.Sql));
    }

    [Fact]
    public void ReferencesComeFromTheCoreTablesTheRulesAndTheColumnNames()
    {
        static Dictionary<string, (string Table, string Source)> Refs(PlantDesign design, string table) =>
            DesignConnectSpec.Tables(design).First(t => t.Purpose == table).References.ToDictionary(r => r.Column, r => (r.Table[design.TablePrefix.Length..], r.Source));

        var steel = fixtures["steel-melt-cast-roll"].Design;
        Assert.Equal(("assets", "rule"), Refs(steel, "heats")["furnace_id"]);          // set from event.asset
        Assert.Equal(("heats", "name"), Refs(steel, "heat_chemistry")["heat_id"]);      // the heats table's key
        Assert.Equal(("slabs", "name"), Refs(steel, "coils")["slab_id"]);
        Assert.Equal(("customer_orders", "name"), Refs(steel, "coils")["order_id"]);
        Assert.Equal(("assets", "core"), Refs(steel, "work_orders")["asset_id"]);
        Assert.Equal(("downtime_events", "core"), Refs(steel, "work_orders")["downtime_id"]);

        var hall = fixtures["datacenter-hall"].Design;
        Assert.Equal("assets", Refs(hall, "incidents")["asset_id"].Table);
        Assert.Equal("downtime_events", Refs(hall, "incidents")["downtime_id"].Table);
        Assert.Equal("work_orders", Refs(hall, "incidents")["work_order_id"].Table);

        var bio = fixtures["biologics-suite"].Design;
        Assert.Equal(("material_lots", "rule"), Refs(bio, "batch_records")["media_lot"]); // latest('material_lots', 'material_lot_id', …)
        Assert.Equal("batch_records", Refs(bio, "samples")["batch_id"].Table);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void BothBriefsNameOnlyTablesAndTagsThePlantHas(string name)
    {
        var design = fixtures[name].Design;
        var tables = DesignConnectSpec.Tables(design).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var tags = design.Signals.Select(s => s.Tag).ToHashSet(StringComparer.Ordinal);
        string connect = DemoGuide.DesignConnectBrief(design, Needs, "PlanTestDataset");
        string atlas = DemoGuide.DesignAtlasBrief(design, Needs, "PlanTestDataset");

        // The Connect brief: one query topic per table, every table it names exists.
        foreach (var table in tables) Assert.Contains($"- `{table}`:", connect);
        Assert.All(TableNames(connect, design), t => Assert.Contains(t, tables));
        Assert.Contains("Dataset `PlanTestDataset`", connect);
        Assert.Contains("FLOWSIM_READER_PASSWORD", connect);
        Assert.DoesNotContain("Password=…;", connect.Replace("Password=…` |", "")); // never a password value

        // The Atlas brief: every tag of the plant is a sensor, and every dotted name it shows is a tag (or a topic).
        foreach (var tag in tags) Assert.Contains($"| `{tag}` |", atlas);
        Assert.All(DottedNames(atlas).Where(n => !n.Contains('/')), n => Assert.Contains(n, tags));
        Assert.All(TableNames(atlas, design), t => Assert.Contains(t, tables));
        foreach (var asset in design.Assets) Assert.Contains($"`{asset.Id}` {asset.Name}", atlas);
        foreach (var property in DesignConnectSpec.AtlasProperties(design)) Assert.Contains(property.Topic(design.Simulation), atlas);
        Assert.Contains(design.Site.Name, atlas);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheDemoGuideWalksEachStoryWithRealTimesTagsAndRows(string name)
    {
        var (design, insight) = Plant(name);
        var run = fixtures[name].Run;
        var guide = DemoGuide.BuildDesign(design, Needs, insight, "PlanTestDataset", design.AnchorUtc);
        output.WriteLine(guide.Markdown);
        string text = guide.Markdown;
        Assert.StartsWith($"# Demo guide: {design.Simulation}", text);
        Assert.Contains(design.Site.Name, text);
        Assert.Contains("repeat failures nobody can explain", text);
        foreach (var story in design.Stories)
        {
            Assert.Contains($": {story.Title}", text);
            if (story.Events.Any(e => e.Kind == StoryEventKind.RedHerring)) Assert.Contains("**The red herring:**", text);
            if (story.Events.Any(e => e.Kind == StoryEventKind.HiddenCause)) Assert.Contains("**The reveal:**", text);
            // Events after "now" are still to come; the others say where to look.
            if (story.Events.Any(e => e.At > TimeSpan.Zero)) Assert.Contains("Still to come", text);
        }
        // Every table, tag and row named exists in the plant.
        var tables = DesignConnectSpec.Tables(design).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.All(TableNames(text, design), t => Assert.Contains(t, tables));
        var tags = design.Signals.Select(s => s.Tag).ToHashSet(StringComparer.Ordinal);
        Assert.All(DottedNames(text), n => Assert.Contains(n, tags));
        foreach (Match row in Regex.Matches(text, @"row `([^`]+)` in `([a-z0-9_]+)`"))
        {
            string table = row.Groups[2].Value[design.TablePrefix.Length..];
            Assert.Contains(run.Changes, c => c.Table == table && c.Key == row.Groups[1].Value);
        }
        // KPI values from the run, and an HTML page with the same title.
        Assert.Contains("## Key numbers so far", text);
        Assert.Contains($"<title>Demo guide: {design.Simulation}</title>", guide.Html);
    }

    [Fact]
    public void TheSteelGuideShowsTheFailuresTheRedHerringAndTheReveal()
    {
        var (design, insight) = Plant("steel-melt-cast-roll");
        string text = DemoGuide.BuildDesign(design, Needs, insight, null, design.AnchorUtc).Markdown;
        Assert.Contains("stops: F3 work-roll chock bearing failure.**", text);
        Assert.Contains("row `", text);
        Assert.Contains("`steelworks_downtime_events`".Replace("steelworks_", design.TablePrefix), text);
        Assert.Contains("`Roll.FM1.ChockLubePressureBar`", text);  // the hidden cause's tag, in the reveal
        Assert.Contains("slide-gate wear", text);                    // the red herring's own explanation
        Assert.Contains("Dataset `" + design.Simulation + "`", text); // no Dataset recorded: the plant's name
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void GagePromptsComeFromTheDesignsStoriesKpisAndTables(string name)
    {
        var design = fixtures[name].Design;
        var prompts = DemoGuide.DesignGagePrompts(design, "PlanTestDataset");
        Assert.InRange(prompts.Count, 3, 8);
        Assert.Equal(design.Stories[0].Title, prompts[0].Title);
        Assert.Contains(prompts, p => p.Title == "Key numbers" && p.Prompt.Contains(design.Kpis[0].Name));
        var tables = DesignConnectSpec.Tables(design).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var tags = design.Signals.Select(s => s.Tag).ToHashSet(StringComparer.Ordinal);
        foreach (var prompt in prompts)
        {
            Assert.All(TableNames(prompt.Prompt, design), t => Assert.Contains(t, tables));
            Assert.All(DottedNames(prompt.Prompt), n => Assert.Contains(n, tags));
        }
        Assert.Contains($"# Gage prompts for {design.Simulation}", DemoGuide.GagePromptsMarkdown(prompts, design.Simulation));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void NoBeverageWordsInAnyDocumentOfASteelDataHallOrBiologicsPlant(string name)
    {
        var (design, insight) = Plant(name);
        var documents = new Dictionary<string, string>
        {
            ["guide"] = DemoGuide.BuildDesign(design, Needs, insight, null, design.AnchorUtc).Markdown,
            ["connect"] = DemoGuide.DesignConnectBrief(design, Needs, null),
            ["atlas"] = DemoGuide.DesignAtlasBrief(design, Needs, null),
            ["prompts"] = DemoGuide.GagePromptsMarkdown(DemoGuide.DesignGagePrompts(design, null), design.Simulation),
            ["spec"] = DesignConnectSpec.Markdown(design),
            ["starter"] = JsonSerializer.Serialize(DesignConnectSpec.Json(design, null))
        };
        foreach (var (kind, text) in documents)
        {
            var match = BeverageWords.Match(text);
            Assert.False(match.Success, $"{name} {kind} uses the beverage word \"{match.Value}\".");
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheInsightHasKpiValuesBufferLevelsAssetStatesAndStoryMoments(string name)
    {
        var (design, insight) = Plant(name);
        Assert.Equal(design.AnchorUtc, insight.ThroughUtc);
        Assert.Equal(design.Kpis.Count, insight.Kpis.Count);
        Assert.All(insight.Kpis, k => Assert.True(k.Value is not null, $"{k.Id}: {k.Problem}"));
        Assert.Equal(design.Buffers.Select(b => b.Id), insight.Buffers.Select(b => b.Buffer));
        Assert.All(insight.Buffers, b => Assert.InRange(b.Level, 0, b.Capacity));
        Assert.Equal(design.Assets.Count, insight.Assets.Count);
        Assert.Equal(design.Areas.Count, insight.Areas.Count);
        Assert.NotEmpty(insight.Moments);
        Assert.All(insight.Moments, m => Assert.Contains(design.Stories, s => s.Id == m.Story));
    }

    [Fact]
    public void TheInsightCacheComputesOncePerPlantModelAndExpires()
    {
        var design = DesignFixtures.Load(DesignFixtures.Json("datacenter-hall"));
        var now = design.AnchorUtc;
        var cache = new DesignInsights(() => now);
        var first = cache.Get(design, "sha-a", design.AnchorUtc);
        Assert.Same(first, cache.Get(design, "sha-a", design.AnchorUtc.AddMinutes(1)));
        Assert.NotSame(first, cache.Get(design, "sha-b", design.AnchorUtc)); // a rebuilt plant never reads the old insight
        var second = cache.Get(design, "sha-b", design.AnchorUtc);
        now += DesignInsights.MaxAge;
        Assert.NotSame(second, cache.Get(design, "sha-b", design.AnchorUtc));
    }

    /// <summary>
    /// During a backfill the delivery point moves days in a minute: an insight computed early
    /// in the backfill is not reused for a delivery point more than MaxAge later, even within
    /// MaxAge of real time (the live run showed a guide that read the plant's first day).
    /// </summary>
    [Fact]
    public void TheInsightCacheIsNotReusedOnceTheDeliveryPointHasMovedOn()
    {
        var design = DesignFixtures.Load(DesignFixtures.Json("biologics-suite"));
        var now = design.AnchorUtc;
        var cache = new DesignInsights(() => now);
        var early = cache.Get(design, "sha", design.StartUtc.AddDays(1));
        Assert.Same(early, cache.Get(design, "sha", design.StartUtc.AddDays(1).Add(DesignInsights.MaxAge)));
        var later = cache.Get(design, "sha", design.AnchorUtc);
        Assert.NotSame(early, later);
        Assert.Equal(design.AnchorUtc, later.ThroughUtc);
    }

    [Fact]
    public void TheRuntimeAndTheSpecShareOneTableDefinition()
    {
        foreach (var name in DesignFixtures.Names)
        {
            var design = fixtures[name].Design;
            Assert.Equal(JsonSerializer.Serialize(new DesignRuntimeModel(design).Tables), JsonSerializer.Serialize(DesignConnectSpec.PlantTables(design)));
        }
        Assert.Equal("numeric", DesignRuntimeModel.PostgresType(ColumnType.Number));
    }

    [Fact]
    public void TheDesignPlanViewDoesNotCountDroppedKpisAsAModelCall()
    {
        // Covered with the pipeline: a kpis_dropped row is bookkeeping like kept and amended rows.
        var record = new DesignRecord(
            new DesignSummary(Guid.NewGuid(), Guid.NewGuid(), "PlanTestSteel", 1, DesignStatus.Ready, DateTimeOffset.UnixEpoch, null, null, null),
            null, DesignStages(), []);
        var chips = DesignPlanView.Describe(record, includeStages: true)["stages"]!.AsArray();
        var signals = chips.OfType<JsonObject>().First(c => c["stage"]!.GetValue<string>() == "signals");
        Assert.Equal(("accepted", 3), (signals["status"]!.GetValue<string>(), signals["attempts"]!.GetValue<int>()));
    }

    private static IReadOnlyList<DesignStageRecord> DesignStages()
    {
        var at = DateTimeOffset.UnixEpoch;
        var id = Guid.NewGuid();
        var list = new List<DesignStageRecord>();
        const string Errors = """[{"code":"design.formula.unit","path":"$.kpis[4].formula","message":"x"}]""";
        void Add(string stage, string input, string? errors) => list.Add(new(id, list.Count + 1, stage, list.Count(s => s.Stage == stage) + 1, at, at, input, "{}", errors, null));
        foreach (var stage in new[] { "outline", "assets", "tables" }) Add(stage, """{"mode":"fresh"}""", null);
        Add("signals", """{"mode":"fresh"}""", Errors);
        Add("signals", """{"mode":"repair"}""", Errors);
        Add("signals", """{"mode":"repair"}""", Errors);
        Add("signals", """{"mode":"kpis_dropped","dropped":[{"id":"mtbf","name":"MTBF"}]}""", null);
        Add("stories", """{"mode":"fresh"}""", null);
        return list;
    }
}
