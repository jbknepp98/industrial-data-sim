using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview.Design;

namespace IndustrialDataSim.Interview;

// The 3.0 design tools (phase 8): design_plant runs the staged AI design pipeline and
// preview_plant previews a design draft with the 3.0 engine. Offered only when the
// tools are built with designTools (the 3.0 interview flavor, phase 9).
public sealed partial class InterviewTools
{
    private const int MaxListedFindings = 12, MaxListedMoments = 12, MaxListedIssues = 10;

    private async Task<ToolOutcome> Design(JsonElement input, InterviewState state, ToolContext context)
    {
        var read = new ToolInput(input, ["simulation", "brief_notes", "based_on_design", "change_stages"]);
        string simulation = read.Text("simulation", allowEmpty: false, 40);
        string notes = read.Text("brief_notes", allowEmpty: false, MaxBriefNotes);
        string basedOnText = read.Text("based_on_design", allowEmpty: true, 64);
        var changeStages = read.Strings("change_stages", 0, DesignStages.All.Count, DesignStages.All.Select(s => s.Id).ToList());
        if (!read.IsValid) return Failure(read.Errors);
        if (!DesignSimulationName().IsMatch(simulation))
            return Failure([new("tool.invalid_simulation", "$.simulation", "Use 3 to 40 letters or digits in PascalCase starting with an upper-case letter, for example CorpusMelt. It names the tag root, the Dataset and the table prefix.")]);
        if (state.LockedSimulation is { } locked && !string.Equals(simulation, locked, StringComparison.Ordinal))
            return Failure([new("tool.simulation_locked", "$.simulation", $"This interview changes the plant {locked}, which is running. Keep simulation \"{locked}\": approving the new draft rebuilds {locked} in place.")]);
        Guid? basedOn = null;
        if (basedOnText.Length > 0)
        {
            if (!Guid.TryParse(basedOnText, out var parsed))
                return Failure([new("tool.invalid_design_id", "$.based_on_design", "Use a design id (a UUID) from this interview's earlier design_plant result or the saved designs, or an empty string for a new design.")]);
            if (context.Designs!.Get(parsed) is null)
                return Failure([new("tool.unknown_design", "$.based_on_design", "No saved design has this id. Use the id an earlier design_plant result gave, or an empty string for a new design.")]);
            basedOn = parsed;
        }

        var brief = new DesignBrief(simulation, notes, state.Needs["audience"]?.DeepClone() as JsonObject, context.Attachments());
        var pipeline = new DesignPipeline(context.Model, context.Designs!, clock);
        var outcome = await pipeline.RunAsync(new DesignRequest(context.InterviewId, brief, basedOn, changeStages.Count > 0 ? changeStages : null),
            progress => context.Emit(new InterviewEvent(InterviewEventKind.DesignProgress, progress.Text, progress.Event) { Data = progress.ToJson() }),
            context.Cancellation);
        context.AddUsage(outcome.Usage, outcome.ModelCalls);

        var review = outcome.LastReview;
        state.Needs[InterviewState.DesignKey] = new JsonObject
        {
            ["id"] = outcome.DesignId.ToString("D"), ["version"] = outcome.Version, ["status"] = outcome.Status,
            ["verdict"] = review?.Verdict, ["failedStage"] = outcome.FailedStage
        };
        var usage = new JsonObject
        {
            ["modelCalls"] = outcome.ModelCalls, ["repairs"] = outcome.Repairs, ["inputTokens"] = outcome.Usage.InputTokens,
            ["outputTokens"] = outcome.Usage.OutputTokens, ["minutes"] = Math.Round(outcome.Elapsed.TotalMinutes, 1)
        };
        if (outcome.Status != DesignStatus.Ready)
        {
            var failed = Failure(outcome.Errors.Count > 0 ? outcome.Errors : [new("design_pipeline.failed", "$", outcome.Message ?? "The design pipeline failed.")],
                $"{outcome.Message} Design id {outcome.DesignId:D} keeps the stages done so far: to continue, call design_plant again with based_on_design set to it. Tell the user plainly which stage failed and why.");
            return failed with { NeedsChanged = true };
        }

        state.DraftModelJson = outcome.DesignJson;
        state.PreviewJson = null; // a preview of an older draft must never be approved
        var design = JsonNode.Parse(outcome.DesignJson!)!.AsObject();
        JsonArray Ids(string section, string field) => new((design[section] as JsonArray ?? []).Select(i => (JsonNode?)i?[field]?.DeepClone()).ToArray());
        var result = new JsonObject
        {
            ["designed"] = true, ["designId"] = outcome.DesignId.ToString("D"), ["version"] = outcome.Version, ["simulation"] = simulation,
            ["site"] = design["site"]?.DeepClone(), ["backfill"] = design["backfill"]?.DeepClone(),
            ["areas"] = new JsonArray((design["areas"] as JsonArray ?? []).Select(a => (JsonNode?)new JsonObject { ["id"] = a?["id"]?.DeepClone(), ["name"] = a?["name"]?.DeepClone(), ["process"] = a?["process"]?.DeepClone() }).ToArray()),
            ["assets"] = Ids("assets", "id"),
            ["tables"] = new JsonArray(((design["tables"] as JsonObject)?["domain"] as JsonArray ?? []).Select(t => (JsonNode?)t?["name"]?.DeepClone()).ToArray()),
            ["tags"] = (design["signals"] as JsonArray)?.Count ?? 0,
            ["stories"] = new JsonArray((design["stories"] as JsonArray ?? []).Select(st => (JsonNode?)new JsonObject { ["title"] = st?["title"]?.DeepClone(), ["audienceLink"] = st?["audienceLink"]?.DeepClone() }).ToArray()),
            ["review"] = review is null ? null : new JsonObject
            {
                ["rounds"] = outcome.Reviews.Count, ["verdict"] = review.Verdict, ["summary"] = review.Summary,
                ["findings"] = new JsonArray(review.Findings.Take(MaxListedFindings).Select(f => (JsonNode)f.ToJson()).ToArray())
            },
            ["usage"] = usage,
            ["next"] = "Summarize the design in plain words and the review's findings honestly (what the reviewer still flags, if anything). Then call preview_plant so the user can see the numbers, and send them to Review plan."
        };
        return new ToolOutcome(Json(result), false) { NeedsChanged = true, DraftChanged = true, PreviewChanged = true };
    }

    /// <summary>preview_plant for a 3.0 design draft: the 3.0 engine from the history start to now plus <paramref name="hours"/>.</summary>
    private ToolOutcome PreviewDesign(int hours, InterviewState state)
    {
        var anchor = Anchor();
        var loaded = DesignLoader.Load(state.DraftModelJson!, anchor);
        if (!loaded.IsValid)
            return Failure(loaded.Errors.Select(e => e with { Path = "design " + e.Path }).ToList(), "The design draft no longer validates at the current time. Call design_plant again with based_on_design set to the draft's design id.");
        var design = loaded.Design!;
        var run = DesignEngine.Run(design, anchor.AddHours(hours));
        var report = DesignPreview.Build(run);
        state.PreviewJson = JsonSerializer.Serialize(report, CamelCase);
        var output = new JsonObject
        {
            ["simulation"] = design.Simulation, ["engine"] = "design", ["anchorUtc"] = anchor, ["startUtc"] = run.StartUtc, ["endUtc"] = run.EndUtc,
            ["rows"] = new JsonObject(report.Tables.Where(t => t.Rows > 0).Select(t => KeyValuePair.Create(design.TablePrefix + t.Name, (JsonNode?)t.Rows))),
            ["tags"] = report.Tags.Count,
            ["tagsOutOfRange"] = new JsonArray(report.OutOfRange.Select(t => (JsonNode)t.Tag).ToArray()),
            ["areas"] = new JsonArray(report.Areas.Select(a => (JsonNode)new JsonObject
            {
                ["name"] = a.Name, ["utilizationPercent"] = Math.Round(a.UtilizationPercent, 1), ["failures"] = a.Failures,
                ["unplannedDowntimeHours"] = Math.Round(a.UnplannedDowntimeHours, 1)
            }).ToArray()),
            ["kpis"] = new JsonArray(report.Kpis.Select(k => (JsonNode)new JsonObject { ["name"] = k.Name, ["value"] = k.Value is { } v ? Math.Round(v, 2) : null, ["unit"] = k.Unit }).ToArray()),
            ["storyMoments"] = new JsonArray(report.Moments.Take(MaxListedMoments).Select(m => (JsonNode)new JsonObject
            {
                ["utc"] = m.HappenedUtc ?? m.PlannedUtc, ["story"] = m.Story, ["event"] = m.Event, ["what"] = m.Description,
                ["tags"] = new JsonArray(m.Tags.Select(t => (JsonNode)t).ToArray()),
                ["rows"] = new JsonArray(m.Rows.Select(r => (JsonNode)(design.TablePrefix + r.Table + " " + r.Key)).ToArray())
            }).ToArray()),
            ["issues"] = new JsonArray(report.Issues.Take(MaxListedIssues).Select(i => (JsonNode)new JsonObject { ["code"] = i.Code, ["path"] = i.Path, ["message"] = i.Message }).ToArray()),
            ["next"] = "Explain the numbers and where each story shows (times are UTC), then ask the user to click \"Review plan\", check the plan, and click \"Approve plan\", or say what to change. You cannot build or run the plant yourself."
        };
        return new ToolOutcome(Json(output), false) { PreviewChanged = true };
    }

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{2,39}$", RegexOptions.CultureInvariant)] private static partial Regex DesignSimulationName();
}
