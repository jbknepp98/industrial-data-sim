using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview.Design;

namespace IndustrialDataSim.Interview;

// The 3.0 design interview's tools: record_audience with a free-text industry,
// design_plant (the staged AI design pipeline), preview_plant of a design draft with the
// 3.0 engine and list_saved_designs. Offered only when the tools are built with
// designTools (the design interview flavor).
public sealed partial class InterviewTools
{
    private const int MaxListedFindings = 12, MaxListedMoments = 12, MaxListedIssues = 10;
    /// <summary>Saved designs list_saved_designs returns at most.</summary>
    public const int MaxListedDesigns = 20;
    /// <summary>Longest history a design interview records, as the design format allows (backfill up to 60d).</summary>
    public const int MaxDesignHistoryDays = 60;

    /// <summary>The suggested categories for a 3.0 industry: the library's industries plus the ones 3.0 adds, and "other".</summary>
    public static readonly IReadOnlyList<string> IndustryCategories =
        [.. IndustrialDataSim.Core.Plant.PlantStorylines.Industries, "data-center", "life-sciences", "energy", "other"];

    /// <summary>The 3.0 design interview's tools (see <see cref="DesignNames"/>), plus the plant tools on the page.</summary>
    private static IReadOnlyList<Anthropic.Models.Messages.ToolUnion> BuildDesignDefinitions(bool withPlants)
    {
        JsonObject StringList(string description) => new() { ["type"] = "array", ["description"] = description, ["items"] = new JsonObject { ["type"] = "string" } };
        JsonObject Enum(IEnumerable<string> values) => new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)v).ToArray()) };
        JsonObject String(string description) => new() { ["type"] = "string", ["description"] = description };
        var tools = new List<JsonObject>
        {
            Tool(RecordAudience,
                "Save the needs assessment: who will watch the demo, what costs them the most, what they run, how much history they need and the stories they want. Call it as soon as you know the industry, the roles and the main problems, and again whenever they change (it replaces the previous profile). Use the user's own words. Every field is required; use an empty list or string when unknown.",
                new()
                {
                    ["industry"] = String("The industry and process in the user's words, for example \"steel mini-mill: EAF melt shop, slab caster, hot strip mill\" or \"colocation data hall\"."),
                    ["industryCategory"] = Enum(IndustryCategories),
                    ["product"] = String("What the site makes or provides, and at what scale, for example \"hot-rolled coil, 1.2 Mt a year\" or \"6 MW of IT load\"."),
                    ["roles"] = StringList("Roles in the room, in their words (at least one), for example \"site operations manager\"."),
                    ["kpis"] = StringList("The KPIs they track, in their words."),
                    ["pains"] = StringList("The one or two problems that cost them the most, each with a recent example if given."),
                    ["systems"] = StringList("Systems they run: ERP, CMMS, MES, LIMS, BMS, EPMS, historian, SCADA, ticketing, for example \"SAP PM\", \"ServiceNow\"."),
                    ["constraints"] = StringList("AI, cloud, network or timing constraints."),
                    ["historyDays"] = new JsonObject { ["type"] = "integer", ["description"] = $"Days of history the demo needs, 1 to {MaxDesignHistoryDays} (14 is a good default)." },
                    ["requestedStories"] = StringList("The stories the user wants the data to tell, in their words, including red herrings or hidden causes they asked for."),
                    ["documents"] = StringList("What each attached file showed (equipment lists, layouts, reports), one short line per file.")
                }),
            Tool(DesignPlant,
                "Design the plant with the AI design pipeline: five stages (outline; assets and flows; tables and record lifecycles; signals and quality; stories), each checked by the engine and repaired, then a realism review that can send it back once. Takes 10 to 30 minutes; the page shows the stages as they run. On success the design becomes the draft (any preview is cleared) and the result lists the review's verdict and findings: tell the user about them honestly, then call preview_plant. On failure it names the stage and the problem; the stages done so far are kept.",
                new()
                {
                    ["simulation"] = String("PascalCase plant name, 3 to 40 letters or digits starting with an upper-case letter, for example CorpusMelt. It names the Dataset and the table prefix."),
                    ["brief_notes"] = String($"Everything the designer needs, in the user's words where possible: the industry and process, scale, equipment and names they gave, the audience and their pains, history days, the stories they want (red herrings, hidden causes), and what their attached files show. At most {MaxBriefNotes} characters."),
                    ["based_on_design"] = String("The id of a saved design to start from (to continue a failed design, change a finished one, or reuse a saved one), or an empty string for a new design."),
                    ["change_stages"] = new JsonObject
                    {
                        ["type"] = "array", ["description"] = "With based_on_design and a change request in brief_notes: the stages the change touches (later stages that depend on them are re-run too). Empty list: all stages.",
                        ["items"] = Enum(DesignStages.All.Select(stage => stage.Id))
                    }
                }),
            Tool(PreviewPlant,
                "Run the 3.0 engine offline over the design draft's history plus the given hours after now. Returns the row counts per table, tags that left their range, utilization and downtime per area, the KPIs and where each story shows, so you can explain it. Nothing is written to Postgres or Historian. The full preview is saved for the page's Review plan.",
                new() { ["hours"] = new JsonObject { ["type"] = "integer", ["description"] = $"Hours after now to include, 1 to {MaxPreviewHours} ({DefaultPreviewHours} is the default)." } }),
            Tool(ListSavedDesigns,
                "List the saved plant designs (newest first, at most 20): id, plant name, version, status (ready, approved, superseded, failed), industry and when it was made. Use it when the user wants to reuse or start from an earlier design; pass the id as based_on_design.",
                new() { ["filter"] = String("Words to narrow the list by plant name or industry, or an empty string for all.") })
        };
        if (withPlants) tools.AddRange(PlantToolDefinitions(Enum));
        return tools.Select(t => System.Text.Json.JsonSerializer.Deserialize<Anthropic.Models.Messages.ToolUnion>(t.ToJsonString())!).ToList();
    }

    /// <summary>
    /// record_audience in a design interview: the industry is the user's own words, with a
    /// suggested category for grouping; roles are free text. The profile goes to every
    /// design stage as part of the brief.
    /// </summary>
    private static ToolOutcome RecordDesignAudience(JsonElement input, InterviewState state)
    {
        var read = new ToolInput(input, ["industry", "industryCategory", "product", "roles", "kpis", "pains", "systems", "constraints", "historyDays", "requestedStories", "documents"]);
        string industry = read.Text("industry", allowEmpty: false);
        string category = read.Text("industryCategory", allowEmpty: false, 32);
        if (category.Length > 0 && !IndustryCategories.Contains(category))
            read.Errors.Add(new("tool.value_not_allowed", "$.industryCategory", $"Use one of: {string.Join(", ", IndustryCategories)}."));
        string product = read.Text("product", allowEmpty: true);
        var roles = read.Strings("roles", minimum: 1);
        var kpis = read.Strings("kpis", 0);
        var pains = read.Strings("pains", 0);
        var systems = read.Strings("systems", 0);
        var constraints = read.Strings("constraints", 0);
        int historyDays = read.Integer("historyDays", 1, MaxDesignHistoryDays);
        var requested = read.Strings("requestedStories", 0);
        var documents = read.Strings("documents", 0);
        if (!read.IsValid) return Failure(read.Errors);

        JsonArray Array(IEnumerable<string> items) => new(items.Select(i => (JsonNode)i).ToArray());
        state.Needs["audience"] = new JsonObject
        {
            ["industry"] = industry, ["industryCategory"] = category, ["product"] = product, ["roles"] = Array(roles), ["kpis"] = Array(kpis),
            ["pains"] = Array(pains), ["systems"] = Array(systems), ["constraints"] = Array(constraints), ["historyDays"] = historyDays,
            ["requestedStories"] = Array(requested), ["documents"] = Array(documents)
        };
        return new ToolOutcome(Json(new JsonObject
        {
            ["saved"] = true,
            ["next"] = "When you know enough, confirm the plan with the user in plain words (areas, main equipment, what the tables and tags will show, the stories, the history), then call design_plant."
        }), false) { NeedsChanged = true };
    }

    /// <summary>list_saved_designs: the newest saved designs, optionally narrowed by name or industry.</summary>
    private static ToolOutcome SavedDesigns(JsonElement input, IDesignStore designs)
    {
        var read = new ToolInput(input, ["filter"]);
        string filter = read.Text("filter", allowEmpty: true, 80);
        if (!read.IsValid) return Failure(read.Errors);
        var listed = designs.ListAll(200)
            .Where(d => filter.Length == 0 || d.Simulation.Contains(filter, StringComparison.OrdinalIgnoreCase) || (d.Industry?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
            .Take(MaxListedDesigns).ToList();
        return new ToolOutcome(Json(new JsonObject
        {
            ["designs"] = new JsonArray(listed.Select(d => (JsonNode)new JsonObject
            {
                ["id"] = d.Id.ToString("D"), ["simulation"] = d.Simulation, ["version"] = d.Version, ["status"] = d.Status,
                ["industry"] = d.Industry, ["createdUtc"] = d.CreatedUtc
            }).ToArray()),
            ["note"] = listed.Count == 0
                ? "No saved design matches. Design a new plant with design_plant."
                : "To reuse one, call design_plant with based_on_design set to its id: a ready, approved or superseded design is changed by brief_notes in change_stages; a failed one continues where it stopped."
        }), false);
    }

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
        if (RefuseWithoutTheUser(state, basedOn, context) is { } refused) return refused;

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
            // Remember the turn it failed in: another design_plant before the user answers is refused.
            if (state.Needs[FailedDesignsKey] is not JsonObject failures) state.Needs[FailedDesignsKey] = failures = new JsonObject();
            failures[outcome.DesignId.ToString("D")] = context.UserMessages;
            var failed = Failure(outcome.Errors.Count > 0 ? outcome.Errors : [new("design_pipeline.failed", "$", outcome.Message ?? "The design pipeline failed.")],
                $"{outcome.Message} Design id {outcome.DesignId:D} keeps the stages done so far. Tell the user plainly which stage failed and why, and ask whether to continue from it; only after the user answers yes, call design_plant with based_on_design set to it (a second design_plant call in this turn is refused).");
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
            ["rangeFixes"] = new JsonArray(outcome.Reviews.SelectMany(r => r.Fixes).Select(f => (JsonNode)new JsonObject
            {
                ["tag"] = f.Tag, ["kind"] = f.Kind, ["fromRange"] = new JsonArray(f.FromMinimum, f.FromMaximum), ["toRange"] = new JsonArray(f.ToMinimum, f.ToMaximum)
            }).ToArray()),
            ["next"] = "Summarize the design in plain words and the review's findings honestly (what the reviewer still flags, if anything). Then call preview_plant so the user can see the numbers, and send them to Review plan."
        };
        return new ToolOutcome(Json(result), false) { NeedsChanged = true, DraftChanged = true, PreviewChanged = true };
    }

    /// <summary>Needs key: { "&lt;design id&gt;": user messages typed when it failed } for every design_plant run that failed.</summary>
    public const string FailedDesignsKey = "failedDesigns";

    /// <summary>
    /// Resuming or redoing a failed design is the user's choice (hardening between phases 9
    /// and 10: the live interviewer twice resumed a failed design on its own, each time
    /// 10-20 minutes and several hundred thousand tokens). After a design_plant run failed,
    /// another design_plant call is refused until the user has typed a message: one that
    /// continues the failed design (based_on_design) gets the specific reason, any other
    /// gets the general one. A design that failed before this user turn, or outside this
    /// interview, does not block.
    /// </summary>
    private static ToolOutcome? RefuseWithoutTheUser(InterviewState state, Guid? basedOn, ToolContext context)
    {
        if (state.Needs[FailedDesignsKey] is not JsonObject failures) return null;
        bool FailedThisTurn(string id) => failures[id] is JsonValue value && value.TryGetValue<int>(out int at) && at >= context.UserMessages;
        if (basedOn is { } id && FailedThisTurn(id.ToString("D")))
            return Failure([new("tool.resume_needs_user", "$.based_on_design",
                $"Design {id:D} failed in this turn. Do not continue it on your own: tell the user which stage failed and why (from the earlier design_plant result), and ask whether to continue from that stage, change the request, or stop. Call design_plant with based_on_design only after the user answers.")]);
        if (failures.Select(p => p.Key).Any(FailedThisTurn))
            return Failure([new("tool.redesign_needs_user", "$",
                "A design failed in this turn. Do not start another design on your own: tell the user which stage failed and why, and ask whether to continue it (based_on_design), change the request, or stop. Call design_plant again only after the user answers.")]);
        return null;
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
