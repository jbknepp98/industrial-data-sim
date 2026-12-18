using System.Globalization;
using System.Text.Json;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview.Design;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Design files are built at whatever "now" the owner builds them, so the plant start
/// (anchor minus backfill) rarely falls on a tag's sample grid. A valid design must run and
/// preview cleanly at any anchor: no run-time formula failure, no blocking finding.
/// Regression: a 1-minute tag reading a 5-minute tag failed with "has no sample yet" for the
/// first minutes of a plant whose start was not on a 5-minute boundary.
/// </summary>
public class DesignAnchorTests(ITestOutputHelper output)
{
    /// <summary>Anchors with odd minutes and seconds (not on any 5-minute, 15-minute or hourly grid), and a whole hour.</summary>
    public static TheoryData<string, string> Anchors() => new()
    {
        { "recurring-stories-demo", "2026-12-17T14:23:47Z" },
        { "recurring-stories-demo", "2026-12-18T03:07:11Z" },
        { "recurring-stories-demo", "2027-02-09T21:59:59Z" },
        { "recurring-stories-demo", "2026-12-17T00:00:00Z" },
        { "datacenter-hall", "2026-12-17T14:23:47Z" },
        { "datacenter-hall", "2027-01-05T08:41:03Z" },
        { "steel-melt-cast-roll", "2026-12-17T14:23:47Z" },
        { "steel-melt-cast-roll", "2027-01-05T08:41:03Z" },
        { "biologics-suite", "2026-12-17T14:23:47Z" },
        { "biologics-suite", "2027-01-05T08:41:03Z" },
    };

    [Theory]
    [MemberData(nameof(Anchors))]
    public void AFixturePreviewsWithoutRunTimeIssuesAtAnArbitraryAnchor(string fixture, string anchorText)
    {
        var anchor = DateTimeOffset.Parse(anchorText, CultureInfo.InvariantCulture);
        var loaded = DesignLoader.Load(DesignFixtures.Json(fixture).ToJsonString(), anchor);
        Assert.True(loaded.IsValid, JsonSerializer.Serialize(loaded.Errors));
        var design = loaded.Design!;
        // The same look-ahead as the design-file service's default preview (72 hours).
        var run = DesignEngine.Run(design, anchor.AddHours(72));
        var preview = DesignPreview.Build(run);
        foreach (var issue in preview.Issues) output.WriteLine($"{issue.Code} {issue.Path} {issue.Utc:O} {issue.Message}");
        Assert.Empty(preview.Issues);
        Assert.Empty(run.Issues);
        var blocking = DesignReview.EngineFindings(design, preview).Where(f => f.IsBlocking).ToList();
        Assert.True(blocking.Count == 0, JsonSerializer.Serialize(blocking.Select(f => new { f.Path, f.Problem })));
    }
}
