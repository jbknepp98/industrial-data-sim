using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Partial validation (3.0, phase 8): the loader checks only the sections a staged design
/// has written so far and defers references into sections still to come. Each stage
/// prefix of the three fixtures loads; mistakes in present sections are still errors;
/// a reference into a present section that does not exist is never deferred.
/// </summary>
public class DesignPartialLoadTests
{
    private static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-23T18:00:00Z");
    private static readonly DesignLoadOptions Partial = new() { Partial = true };

    /// <summary>The top-level sections in pipeline stage order (stories last; KPIs with signals; demand with tables).</summary>
    private static readonly string[][] Stages =
    [
        ["kind", "schemaVersion", "simulation", "seed", "backfill", "site", "units", "materials", "areas"],
        ["assets", "buffers", "operations", "people", "maintenance", "failures"],
        ["tables", "demand", "rules"],
        ["signals", "quality", "kpis"],
        ["stories"],
    ];

    private static JsonObject Prefix(JsonObject design, int stages)
    {
        var keep = Stages.Take(stages).SelectMany(s => s).ToHashSet();
        var result = new JsonObject();
        foreach (var (key, value) in design)
            if (keep.Contains(key)) result[key] = value?.DeepClone();
        if (stages < 5 && result["rules"] is JsonArray rules)
            // Rules on story events belong to the stories stage.
            result["rules"] = new JsonArray(rules.Where(r => !(r!["on"]!.GetValue<string>()).StartsWith("story:", StringComparison.Ordinal)).Select(r => r!.DeepClone()).ToArray());
        return result;
    }

    [Theory]
    [InlineData("steel-melt-cast-roll")]
    [InlineData("datacenter-hall")]
    [InlineData("biologics-suite")]
    public void EveryStagePrefixOfTheFixturesLoadsPartially(string fixture)
    {
        var design = DesignFixtures.Json(fixture);
        for (int stages = 1; stages <= 5; stages++)
        {
            var result = DesignLoader.Load(Prefix(design, stages).ToJsonString(), Anchor, Partial);
            Assert.True(result.IsValid, $"{fixture} stages 1..{stages}: {JsonSerializer.Serialize(result.Errors)}");
            if (stages == 5) Assert.Equal(0, result.DeferredCount);
        }
    }

    [Fact]
    public void StageOneAloneDefersTheMissingSectionsButAFullLoadReportsThem()
    {
        var outline = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 1);
        var partial = DesignLoader.Load(outline.ToJsonString(), Anchor, Partial);
        Assert.True(partial.IsValid, JsonSerializer.Serialize(partial.Errors));
        Assert.True(partial.DeferredCount >= 5); // assets, people, tables, signals, stories, areas without assets
        var full = DesignLoader.Load(outline.ToJsonString(), Anchor);
        Assert.False(full.IsValid);
        Assert.Contains(full.Errors, e => e.Path == "$.assets");
        Assert.Equal(0, full.DeferredCount);
    }

    [Fact]
    public void ReferencesIntoLaterSectionsAreDeferredUntilThoseSectionsExist()
    {
        var steel = DesignFixtures.Json("steel-melt-cast-roll");
        // Stages 1-3: the rule on quality.result:lf_final_chemistry and rules reading tags
        // point into the signals stage; they are deferred, not errors.
        var three = DesignLoader.Load(Prefix(steel, 3).ToJsonString(), Anchor, Partial);
        Assert.True(three.IsValid, JsonSerializer.Serialize(three.Errors));
        Assert.True(three.DeferredCount > 0);

        // With signals present but without the check the rule names, it is an error at the rule.
        var four = Prefix(steel, 4);
        four["quality"] = new JsonArray();
        var missingCheck = DesignLoader.Load(four.ToJsonString(), Anchor, Partial);
        Assert.Contains(missingCheck.Errors, e => e.Code == "design.event.unknown_target" && e.Path.StartsWith("$.rules[", StringComparison.Ordinal));
    }

    [Fact]
    public void ASymptomTagIsDeferredBeforeTheSignalsStageAndAnErrorAfterIt()
    {
        var two = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 2);
        two["failures"]![0]!["symptoms"]![0]!["signal"] = "Melt.EAF1.NotYetDefined";
        Assert.True(DesignLoader.Load(two.ToJsonString(), Anchor, Partial).IsValid);

        var four = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 4);
        four["failures"]![0]!["symptoms"]![0]!["signal"] = "Melt.EAF1.NotYetDefined";
        var result = DesignLoader.Load(four.ToJsonString(), Anchor, Partial);
        Assert.Contains(result.Errors, e => e.Code == "design.failure.unknown_signal" && e.Path == "$.failures[0].symptoms[0].signal");
    }

    [Fact]
    public void FormulaReferencesToPendingSectionsAreDeferredButOtherMistakesAreNot()
    {
        var two = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 2);
        var transition = two["assets"]![0]!["transitions"]![0]!.AsObject();
        // A tag of the later signals stage, a story and a table: all pending.
        transition["when"] = "signal('Melt.EAF1.Later') > 1 and story('later').active and latest('later_table', 'x', 0) > 0";
        Assert.True(DesignLoader.Load(two.ToJsonString(), Anchor, Partial).IsValid);

        // An unknown asset is a mistake in a present section: never deferred.
        transition["when"] = "asset('NoSuchAsset').category == 'running'";
        var wrongAsset = DesignLoader.Load(two.ToJsonString(), Anchor, Partial);
        Assert.Contains(wrongAsset.Errors, e => e.Code == "design.formula.unknown_reference" && e.Path == "$.assets[0].transitions[0].when");

        // A syntax error is reported as always.
        transition["when"] = "self.category = 'running'";
        Assert.Contains(DesignLoader.Load(two.ToJsonString(), Anchor, Partial).Errors, e => e.Code == "design.formula.syntax");

        // Once signals exist, an unknown tag is an unknown reference, not deferred.
        var four = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 4);
        four["assets"]![0]!["transitions"]![0]!["when"] = "signal('Melt.EAF1.Later') > 1";
        Assert.Contains(DesignLoader.Load(four.ToJsonString(), Anchor, Partial).Errors,
            e => e.Code == "design.formula.unknown_reference" && e.Path == "$.assets[0].transitions[0].when");
    }

    [Fact]
    public void MistakesInPresentSectionsAreReportedInPartialMode()
    {
        var two = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 2);
        two["assets"]![0]!["area"] = "nowhere";
        two["people"]!["shifts"] = new JsonArray(new JsonObject { ["id"] = "day", ["name"] = "Day", ["startHour"] = 6, ["hours"] = 12 });
        var result = DesignLoader.Load(two.ToJsonString(), Anchor, Partial);
        Assert.Contains(result.Errors, e => e.Code == "design.asset.unknown_area" && e.Path == "$.assets[0].area");
        Assert.Contains(result.Errors, e => e.Code == "design.people.shift_coverage");
    }

    [Fact]
    public void AnEmptyRequiredSectionThatIsPresentIsStillAnError()
    {
        var two = Prefix(DesignFixtures.Json("steel-melt-cast-roll"), 2);
        two["assets"] = new JsonArray();
        var result = DesignLoader.Load(two.ToJsonString(), Anchor, Partial);
        Assert.Contains(result.Errors, e => e.Path == "$.assets" && e.Code == "design.invalid_count");
    }
}
