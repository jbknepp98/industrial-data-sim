using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Interview.Design;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Web;

/// <summary>
/// What the page shows for a 3.0 design: the design's progress (stage chips and the
/// realism review) and the plan built from the design itself (areas and their flow,
/// equipment with states, tables with columns, tags by equipment, stories with their
/// moments). Built only from stored data; nothing here calls the model.
///
/// Every name shown comes from the design, so a data hall reads like a data hall and a
/// melt shop like a melt shop: the page has no industry words of its own.
/// </summary>
public static class DesignPlanView
{
    /// <summary>Findings shown per review round; the stored rows keep them all.</summary>
    public const int MaxFindings = 30;

    /// <summary>
    /// The design behind an interview, for the stage chips and the review: the design the
    /// draft came from (needs.design), or, while design_plant is running, the interview's
    /// newest design. Null when the interview has no design yet or there is no store.
    /// </summary>
    public static JsonObject? Progress(InterviewRecord record, JsonObject needs, IDesignStore? designs)
    {
        if (designs is null || record.Flavor != InterviewFlavors.Design) return null;
        var versions = designs.ListByInterview(record.Id);
        if (versions.Count == 0) return null;
        // The newest version is the one running or just finished; it is also what needs.design names once done.
        var newest = versions[^1];
        var full = designs.Get(newest.Id);
        return full is null ? null : Describe(full, includeStages: true);
    }

    /// <summary>A stored design as the page shows it: status, the five stages, the review rounds.</summary>
    public static JsonObject Describe(DesignRecord design, bool includeStages)
    {
        var summary = design.Summary;
        bool running = summary.Status is DesignStatus.Drafting or DesignStatus.Reviewing;
        var result = new JsonObject
        {
            ["id"] = summary.Id.ToString("D"), ["interviewId"] = summary.InterviewId.ToString("D"), ["simulation"] = summary.Simulation,
            ["version"] = summary.Version, ["status"] = summary.Status, ["running"] = running, ["industry"] = summary.Industry,
            ["createdUtc"] = summary.CreatedUtc, ["basedOn"] = summary.BasedOn?.ToString("D"), ["notes"] = summary.Notes
        };
        if (includeStages) result["stages"] = Stages(design);
        var last = design.Reviews.Count == 0 ? null : design.Reviews[^1];
        result["review"] = last is null ? null : Review(last, design.Reviews.Count);
        result["verdict"] = last?.Verdict;
        return result;
    }

    /// <summary>
    /// One chip per stage: pending, running, repairing, accepted, kept (reused from the
    /// design it was based on) or failed, with the number of model calls it took.
    /// </summary>
    private static JsonArray Stages(DesignRecord design)
    {
        var chips = new JsonArray();
        bool drafting = design.Summary.Status == DesignStatus.Drafting;
        bool runningFound = false;
        foreach (var stage in DesignStages.All)
        {
            var calls = design.Stages.Where(s => s.Stage == stage.Id).ToList();
            var modelCalls = calls.Where(c => Mode(c) is not ("kept" or "amended" or "kpis_dropped")).ToList();
            string status;
            if (calls.Count == 0)
            {
                // The first stage without calls is the one in progress while the design is drafting.
                status = drafting && !runningFound ? "running" : "pending";
                runningFound |= status == "running";
            }
            else
            {
                var lastCall = calls[^1];
                bool accepted = lastCall.OutputJson is not null && lastCall.ErrorsJson is null;
                // While the design still runs (drafting, or a review sent findings back to this
                // stage), a call with errors is followed by a repair; only a finished design fails.
                bool stillRunning = design.Summary.Status is DesignStatus.Drafting or DesignStatus.Reviewing;
                status = accepted ? (Mode(lastCall) == "kept" ? "kept" : "accepted")
                    : stillRunning ? "repairing" : "failed";
                runningFound |= status == "repairing";
            }
            chips.Add(new JsonObject
            {
                ["stage"] = stage.Id, ["number"] = stage.Number, ["title"] = stage.Title, ["status"] = status, ["attempts"] = modelCalls.Count
            });
        }
        // The review chip: running while the status is reviewing, then the last verdict.
        var lastReview = design.Reviews.Count == 0 ? null : design.Reviews[^1];
        chips.Add(new JsonObject
        {
            ["stage"] = "review", ["number"] = 6, ["title"] = "Realism review",
            ["status"] = design.Summary.Status == DesignStatus.Reviewing ? "running" : lastReview?.Verdict ?? "pending",
            ["attempts"] = design.Reviews.Count
        });
        return chips;
    }

    private static string? Mode(DesignStageRecord call)
    {
        if (call.InputJson is null) return null;
        try { return JsonNode.Parse(call.InputJson)?["mode"]?.GetValue<string>(); }
        catch (System.Text.Json.JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static JsonObject Review(DesignReviewRecord review, int rounds)
    {
        JsonObject? stored = null;
        try { stored = JsonNode.Parse(review.FindingsJson) as JsonObject; }
        catch (System.Text.Json.JsonException) { /* shown without findings */ }
        var findings = stored?["findings"] as JsonArray ?? [];
        return new JsonObject
        {
            ["round"] = review.Round, ["rounds"] = rounds, ["verdict"] = review.Verdict,
            ["reviewerVerdict"] = stored?["reviewerVerdict"]?.DeepClone(), ["summary"] = stored?["summary"]?.DeepClone(),
            ["findings"] = new JsonArray(findings.Take(MaxFindings).Select(f => f?.DeepClone()).ToArray()),
            ["omittedFindings"] = Math.Max(0, findings.Count - MaxFindings)
        };
    }

    /// <summary>
    /// The plan of a design draft for Review plan: site, areas with their equipment and
    /// states, the flow between areas through buffers, tables with columns, tags grouped
    /// by equipment, quality checks, KPIs and stories with their moments (times relative
    /// to <paramref name="nowUtc"/>). Null when the draft is not a design or does not load.
    /// </summary>
    public static JsonObject? Plan(string draftJson, DateTimeOffset nowUtc)
    {
        if (!InterviewState.IsDesign(draftJson)) return null;
        var loaded = DesignLoader.Load(draftJson, nowUtc);
        if (!loaded.IsValid) return null;
        var design = loaded.Design!;
        var runtime = new DesignRuntimeModel(design);
        var assetsById = design.Assets.ToDictionary(a => a.Id, StringComparer.Ordinal);
        string AssetName(string? id) => id is not null && assetsById.TryGetValue(id, out var a) ? a.Name : id ?? "Site";

        var areas = new JsonArray(design.Areas.Select(area => (JsonNode)new JsonObject
        {
            ["id"] = area.Id, ["name"] = area.Name, ["process"] = Snake(area.Process.ToString()),
            ["assets"] = new JsonArray(design.Assets.Where(a => a.Area == area.Id).Select(a => (JsonNode)new JsonObject
            {
                ["id"] = a.Id, ["name"] = a.Name, ["type"] = a.Type.Replace('_', ' '),
                ["states"] = new JsonArray(a.States.Select(st => (JsonNode)new JsonObject { ["id"] = st.Id, ["category"] = Snake(st.Category.ToString()) }).ToArray())
            }).ToArray())
        }).ToArray());

        // The flow: each buffer carries material from its upstream to its downstream equipment.
        var areaOf = design.Assets.ToDictionary(a => a.Id, a => a.Area, StringComparer.Ordinal);
        var flows = new JsonArray(design.Buffers.Select(b => (JsonNode)new JsonObject
        {
            ["buffer"] = b.Id, ["material"] = b.Material, ["capacity"] = b.Capacity,
            ["from"] = new JsonArray(b.From.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["name"] = AssetName(id), ["area"] = areaOf.GetValueOrDefault(id) }).ToArray()),
            ["to"] = new JsonArray(b.To.Select(id => (JsonNode)new JsonObject { ["id"] = id, ["name"] = AssetName(id), ["area"] = areaOf.GetValueOrDefault(id) }).ToArray())
        }).ToArray());

        var domainNames = design.Tables.Domain.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var tables = new JsonArray(design.Tables.Domain.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = design.TablePrefix + t.Name, ["description"] = t.Description, ["key"] = t.Key,
            ["columns"] = new JsonArray(t.Columns.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name, ["type"] = Snake(c.Type.ToString()), ["unit"] = c.Unit, ["description"] = c.Description
            }).ToArray())
        }).ToArray());
        var coreTables = new JsonArray(runtime.Tables.Where(t => !domainNames.Contains(t.Purpose))
            .Select(t => (JsonNode)(design.TablePrefix + t.Purpose)).ToArray());

        var tagGroups = new JsonArray(design.Signals.GroupBy(s => s.Asset ?? "").Select(g => (JsonNode)new JsonObject
        {
            ["asset"] = g.Key.Length == 0 ? null : g.Key, ["name"] = g.Key.Length == 0 ? "Site and area totals" : AssetName(g.Key),
            ["tags"] = new JsonArray(g.Select(s => (JsonNode)new JsonObject
            {
                ["tag"] = s.Tag, ["name"] = s.Name, ["unit"] = s.Unit, ["type"] = Snake(s.Type.ToString()),
                ["minimum"] = s.Type is SignalType.Number or SignalType.Integer ? s.Minimum : null,
                ["maximum"] = s.Type is SignalType.Number or SignalType.Integer ? s.Maximum : null,
                ["sampleSeconds"] = s.Sample.TotalSeconds
            }).ToArray())
        }).ToArray());

        var stories = new JsonArray(design.Stories.Select(story => (JsonNode)new JsonObject
        {
            ["id"] = story.Id, ["title"] = story.Title, ["pitch"] = story.Pitch, ["audienceLink"] = story.AudienceLink,
            ["moments"] = new JsonArray(story.Events.OrderBy(e => e.At).Select(e => (JsonNode)new JsonObject
            {
                ["id"] = e.Id, ["atUtc"] = PlantBrowser.StoryOrigin(design, story) + e.At, ["kind"] = Snake(e.Kind.ToString()), ["target"] = e.Target, ["reveals"] = e.Reveals
            }).ToArray())
        }).ToArray());

        return new JsonObject
        {
            ["simulation"] = design.Simulation, ["tablePrefix"] = design.TablePrefix,
            ["site"] = new JsonObject { ["name"] = design.Site.Name, ["industry"] = design.Site.Industry, ["description"] = design.Site.Description },
            ["backfillDays"] = Math.Round(design.Backfill.TotalDays, 1), ["historyStartsUtc"] = design.StartUtc,
            ["areas"] = areas, ["flows"] = flows, ["tables"] = tables, ["coreTables"] = coreTables,
            ["tagCount"] = design.Signals.Count, ["tagGroups"] = tagGroups,
            ["quality"] = new JsonArray(design.Quality.Select(q => (JsonNode)new JsonObject
            {
                ["name"] = q.Name, ["parameters"] = new JsonArray(q.Parameters.Select(p => (JsonNode)$"{p.Name} {p.Low}–{p.High} {p.Unit}".TrimEnd()).ToArray()),
                ["holdTable"] = q.OnFail is null ? null : design.TablePrefix + q.OnFail.HoldTable
            }).ToArray()),
            ["kpis"] = new JsonArray(design.Kpis.Select(k => (JsonNode)new JsonObject { ["name"] = k.Name, ["unit"] = k.Unit }).ToArray()),
            ["stories"] = stories
        };
    }

    /// <summary>"HiddenCause" → "hidden_cause", as the format writes the enum values.</summary>
    internal static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => char.IsUpper(c) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(c) : c.ToString()));
}
