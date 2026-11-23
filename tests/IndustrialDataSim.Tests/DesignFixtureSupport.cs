using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The three proving designs (steel, data center, biologics), each loaded, run over its
/// 30-day backfill and previewed once per test run, shared by the Phase 5 tests.
/// </summary>
public sealed class DesignFixtures
{
    public static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-23T12:00:00Z", CultureInfo.InvariantCulture);
    public static readonly string[] Names = ["steel-melt-cast-roll", "datacenter-hall", "biologics-suite"];

    private readonly Dictionary<string, Lazy<DesignFixture>> fixtures;

    public DesignFixtures() =>
        fixtures = Names.ToDictionary(n => n, n => new Lazy<DesignFixture>(() => DesignFixture.Build(n), LazyThreadSafetyMode.ExecutionAndPublication));

    public DesignFixture this[string name] => fixtures[name].Value;

    public static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "designs", name + ".json");

    public static JsonObject Json(string name) => JsonNode.Parse(File.ReadAllText(PathOf(name)))!.AsObject();

    public static PlantDesign Load(JsonObject json)
    {
        var result = DesignLoader.Load(json.ToJsonString(), Anchor);
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        return result.Design!;
    }

    /// <summary>A table's rows with their final values (insert plus every later update), in first-write order.</summary>
    public static Dictionary<string, Dictionary<string, object?>> Rows(DesignRun run, string table)
    {
        var rows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var change in run.Changes.Where(c => c.Table == table))
        {
            if (!rows.TryGetValue(change.Key, out var row)) rows[change.Key] = row = new(StringComparer.Ordinal);
            foreach (var (column, value) in change.Columns) row[column] = value;
        }
        return rows;
    }

    /// <summary>A number tag's value at its last sample at or before an instant.</summary>
    public static double Value(DesignRun run, string tag, DateTimeOffset utc)
    {
        var t = run.Signals.Tag(tag)!;
        var at = new DateTimeOffset(utc.UtcTicks / t.Sample.Ticks * t.Sample.Ticks, TimeSpan.Zero);
        return (double)run.Signals.ValueAt(t, at)!;
    }
}

/// <summary>One proving design with its 30-day run and preview.</summary>
public sealed record DesignFixture(string Name, PlantDesign Design, DesignRun Run, DesignPreviewReport Preview, TimeSpan RunTime, TimeSpan PreviewTime)
{
    public static DesignFixture Build(string name)
    {
        var design = DesignFixtures.Load(DesignFixtures.Json(name));
        var watch = Stopwatch.StartNew();
        var run = DesignEngine.Run(design, design.AnchorUtc);
        var runTime = watch.Elapsed;
        watch.Restart();
        var preview = DesignPreview.Build(run);
        return new DesignFixture(name, design, run, preview, runTime, watch.Elapsed);
    }
}

[CollectionDefinition("Design fixtures")]
public sealed class DesignFixtureCollection : ICollectionFixture<DesignFixtures>;
