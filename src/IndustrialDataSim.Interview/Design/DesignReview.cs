using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Interview.Design;

/// <summary>
/// One problem with a design. <see cref="Source"/> is <c>review</c> (the realism
/// reviewer) or <c>engine</c> (found by code in the preview: a tag outside its range,
/// a rule or formula error); engine findings are always blocking.
/// </summary>
public sealed record DesignFinding(string Severity, string Section, string? Path, string Problem, string Fix, string Source)
{
    public const string Blocking = "blocking", Minor = "minor";
    public bool IsBlocking => Severity == Blocking;

    public JsonObject ToJson() => new()
    {
        ["severity"] = Severity, ["section"] = Section, ["path"] = Path, ["problem"] = Problem, ["fix"] = Fix, ["source"] = Source
    };
}

/// <summary>One review round as the pipeline stores and reports it.</summary>
/// <param name="Verdict">The effective verdict: <c>revise</c> when any finding (reviewer or engine) is blocking, else <c>pass</c>.</param>
/// <param name="ReviewerVerdict">What the reviewer itself answered.</param>
public sealed record DesignReviewResult(int Round, string Verdict, string ReviewerVerdict, string Summary, IReadOnlyList<DesignFinding> Findings, InterviewUsage Usage)
{
    public const string Pass = "pass", Revise = "revise";

    /// <summary>The stored findings_json: <c>{ summary, reviewerVerdict, findings: [...] }</c>.</summary>
    public string FindingsJson() => new JsonObject
    {
        ["summary"] = Summary, ["reviewerVerdict"] = ReviewerVerdict,
        ["findings"] = new JsonArray(Findings.Select(f => (JsonNode)f.ToJson()).ToArray())
    }.ToJsonString();
}

/// <summary>
/// The realism review (owner decision 3, D1: the same Gage model as the design): code
/// checks the preview (tags out of range, run-time issues), then one forced
/// <c>submit_review</c> call judges the design against the rubric in
/// <see cref="DesignPrompts.ReviewSystem"/> with the preview's numbers. A reply cut off
/// by the length limit, or one without the tool call, is retried once with a note.
/// </summary>
public static class DesignReview
{
    public const int MaxTokens = 16000;
    private const int MaxFindings = 12, MaxTextLength = 1000, MaxEngineFindings = 12;
    /// <summary>A production area below this share of time running is an engine finding (a flow that cannot run).</summary>
    public const double MinimumUtilizationPercent = 15;

    /// <summary>
    /// Findings code makes from a preview: every tag whose checked samples left its range
    /// and every run-time issue (rule errors, formula failures), at their design paths.
    /// </summary>
    public static List<DesignFinding> EngineFindings(PlantDesign design, DesignPreviewReport preview)
    {
        var findings = new List<DesignFinding>();
        string N(double? value) => (value ?? 0).ToString("0.###", CultureInfo.InvariantCulture);
        foreach (var tag in preview.OutOfRange.Take(MaxEngineFindings))
        {
            int index = design.Signals.ToList().FindIndex(s => s.Tag == tag.Tag);
            findings.Add(new(DesignFinding.Blocking, "signals", index >= 0 ? $"$.signals[{index}]" : null,
                $"Tag {tag.Tag} left its range [{N(tag.RangeMinimum)}, {N(tag.RangeMaximum)}] in {tag.OutOfRange} of {tag.Checked} checked samples (raw minimum {N(tag.RawMinimum)}, maximum {N(tag.RawMaximum)} {tag.Unit}).",
                "Make the range the instrument's span so every normal, idle, failure and story value fits, or correct the formula (put noise inside the running branch).", "engine"));
            // A story that moves the tag adds its offset in every state: the stories stage
            // owns that part of the problem, so it is sent there too (the first live run kept
            // the stories when only the signals stage was revised, and the tag stayed out).
            foreach (var (story, s) in design.Stories.Select((st, n) => (st, n)))
                foreach (var (storyEvent, e) in story.Events.Select((ev, n) => (ev, n)))
                    if (storyEvent.Target == tag.Tag && storyEvent.Kind is StoryEventKind.Shift or StoryEventKind.HiddenCause or StoryEventKind.RedHerring)
                        findings.Add(new(DesignFinding.Blocking, "stories", $"$.stories[{s}].events[{e}]",
                            $"This {(storyEvent.Kind == StoryEventKind.RedHerring ? "red_herring" : storyEvent.Kind == StoryEventKind.HiddenCause ? "hidden_cause" : "shift")} moves {tag.Tag}, which left its range [{N(tag.RangeMinimum)}, {N(tag.RangeMaximum)}] (raw minimum {N(tag.RawMinimum)}, maximum {N(tag.RawMaximum)}).",
                            "Make the offset or amplitude small enough that the tag's idle, running and failure values plus the offset stay inside its range, or move the event to another tag.", "engine"));
        }
        // A continuous area that hardly runs, or any area whose stock ran dry, is almost
        // always a flow that cannot start, not a design intent.
        foreach (var area in preview.Areas)
        {
            var declared = design.Areas.FirstOrDefault(a => a.Id == area.Area);
            if (declared is null || declared.Process == AreaProcess.Service || area.UtilizationPercent >= MinimumUtilizationPercent) continue;
            var dry = preview.Buffers.Where(b => b.Minimum <= b.Capacity * 0.05 &&
                    design.Buffers.FirstOrDefault(x => x.Id == b.Buffer) is { From.Count: 0 } stock &&
                    stock.To.Any(asset => design.Assets.Any(x => x.Id == asset && x.Area == area.Area)))
                .Select(b => b.Buffer).ToList();
            // A batch or discrete area may rightly wait long between campaigns (a downstream
            // suite between 14-day cultures); there only a stock that ran dry is a finding.
            if (declared.Process != AreaProcess.Continuous && dry.Count == 0) continue;
            findings.Add(new(DesignFinding.Blocking, "assets", null,
                $"Area {area.Name} ran only {N(area.UtilizationPercent)}% of the time in the preview, so its tags and records show an idle plant." +
                (dry.Count > 0 ? $" The stock buffer(s) {string.Join(", ", dry)} have no producer and ran dry." : ""),
                "Make the area run near its planned rate: leave the buffer out of raw-material flows (an unlimited source), give each asset transitions that start its operation again when input is there, and balance the rates between stages.", "engine"));
        }
        foreach (var issue in preview.Issues.GroupBy(i => (i.Code, i.Path)).Select(g => g.First()).Take(MaxEngineFindings))
        {
            var owner = DesignStages.OwnerOfPath(issue.Path, int.MaxValue);
            string section = owner is null ? "design" : SectionOf(issue.Path);
            findings.Add(new(DesignFinding.Blocking, section, issue.Path, $"The preview run reported {issue.Code}: {issue.Message}",
                "Fix the formula or rule at this path so the engine reports no issue.", "engine"));
        }
        return findings;
    }

    internal static string SectionOf(string path)
    {
        if (!path.StartsWith("$.", StringComparison.Ordinal)) return "design";
        string rest = path[2..];
        int end = rest.IndexOfAny(['.', '[']);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>The review request's user message: the brief, the design and the preview with the engine's findings.</summary>
    public static string ReviewMessage(string briefText, string designJson, DesignPreviewReport preview, IReadOnlyList<DesignFinding> engineFindings, int round)
    {
        var text = new StringBuilder();
        text.AppendLine(briefText.Trim()).AppendLine();
        if (round > 1) text.AppendLine("This is the second review, after the stages that owned the first review's blocking findings were revised.").AppendLine();
        text.AppendLine("# The design (plant-design JSON)").AppendLine();
        text.AppendLine(designJson).AppendLine();
        text.AppendLine("# Preview of a run from the start of the history to 24 hours after now").AppendLine();
        text.AppendLine(preview.Summary()).AppendLine();
        text.AppendLine("# Problems the engine found in the preview (always blocking)").AppendLine();
        text.AppendLine(engineFindings.Count == 0 ? "None." : new JsonArray(engineFindings.Select(f => (JsonNode)f.ToJson()).ToArray()).ToJsonString());
        text.AppendLine().AppendLine($"Review the design against the rubric and call {DesignPrompts.ReviewToolName}.");
        return text.ToString();
    }

    /// <summary>
    /// Reads a <c>submit_review</c> input. Unknown severities count as minor, text is
    /// shortened, and at most 12 findings are kept. Returns null when the input has no
    /// verdict or findings list.
    /// </summary>
    public static (string Verdict, string Summary, List<DesignFinding> Findings)? Parse(JsonObject input)
    {
        string? verdict = (input["verdict"] as JsonValue)?.TryGetValue<string>(out var v) == true ? v : null;
        if (verdict is not (DesignReviewResult.Pass or DesignReviewResult.Revise) || input["findings"] is not JsonArray list) return null;
        string Text(JsonNode? node) => Shorten((node as JsonValue)?.TryGetValue<string>(out var s) == true ? s : "");
        var findings = list.OfType<JsonObject>().Take(MaxFindings).Select(f => new DesignFinding(
            Text(f["severity"]) == DesignFinding.Blocking ? DesignFinding.Blocking : DesignFinding.Minor,
            Text(f["section"]) is { Length: > 0 } section ? section : "design",
            Text(f["path"]) is { Length: > 0 } path ? path : null,
            Text(f["problem"]), Text(f["fix"]), "review")).Where(f => f.Problem.Length > 0).ToList();
        return (verdict, Text(input["summary"]), findings);
    }

    private static string Shorten(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength];

    /// <summary>
    /// Runs the review call. Throws <see cref="RuntimeFailure"/> (gage.* from the model,
    /// or <c>design_pipeline.review_unusable</c> when two replies had no usable review).
    /// </summary>
    internal static async Task<(string Verdict, string Summary, List<DesignFinding> Findings, InterviewUsage Usage, int Calls)> Call(
        IInterviewModel model, string message, CancellationToken stop)
    {
        var tool = DesignPrompts.ReviewTool();
        var usage = InterviewUsage.None;
        int calls = 0;
        string note = "";
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            var messages = new List<MessageParam> { DesignPipeline.UserText(message + note) };
            var reply = await model.CreateMessage(new GageMessageRequest(messages, MaxTokens)
            {
                System = DesignPrompts.ReviewSystem(), Tools = [tool], ToolChoice = GageToolChoice.Tool(DesignPrompts.ReviewToolName)
            }, stop);
            calls++;
            usage = usage.Add(DesignPipeline.UsageOf(reply));
            bool cut = reply.StopReason?.Raw() == "max_tokens";
            if (!cut && DesignPipeline.ToolInput(reply, DesignPrompts.ReviewToolName) is { } input && Parse(input) is { } parsed)
                return (parsed.Verdict, parsed.Summary, parsed.Findings, usage, calls);
            note = cut
                ? "\n\n[Note from the design service] Your previous review was cut off by the output limit. Keep the summary short and give at most 8 findings of one or two sentences each."
                : $"\n\n[Note from the design service] Your previous reply did not contain a usable {DesignPrompts.ReviewToolName} call. Call it once with verdict, summary and findings.";
        }
        throw new RuntimeFailure("design_pipeline.review_unusable",
            "The realism review returned no usable verdict twice. The design is stored; run design_plant again with based_on_design set to this design's id to repeat the review without redesigning.");
    }

    internal static string UsageJson(InterviewUsage usage) => JsonSerializer.Serialize(usage, DesignPipeline.Camel);
}
