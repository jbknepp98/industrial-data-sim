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

    /// <summary>
    /// The stage that must change to fix it, when known: set by the engine's checks, or the
    /// reviewer's <c>owner_stage</c> (a stage id; anything else is dropped when parsed).
    /// <see cref="DesignFindingRouter"/> decides the final route.
    /// </summary>
    public string? OwnerStage { get; init; }

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["severity"] = Severity, ["section"] = Section, ["path"] = Path, ["problem"] = Problem, ["fix"] = Fix, ["source"] = Source
        };
        if (OwnerStage is not null) json["ownerStage"] = OwnerStage;
        return json;
    }
}

/// <summary>One review round as the pipeline stores and reports it.</summary>
/// <param name="Verdict">The effective verdict: <c>revise</c> when any finding (reviewer or engine) is blocking, else <c>pass</c>.</param>
/// <param name="ReviewerVerdict">What the reviewer itself answered.</param>
/// <param name="Fixes">Range fixes code applied before this round (<see cref="DesignRangeRepair"/>); the preview and findings are of the fixed design.</param>
public sealed record DesignReviewResult(int Round, string Verdict, string ReviewerVerdict, string Summary, IReadOnlyList<DesignFinding> Findings, InterviewUsage Usage)
{
    public const string Pass = "pass", Revise = "revise";

    public IReadOnlyList<DesignRangeFix> Fixes { get; init; } = [];

    /// <summary>The stored findings_json: <c>{ summary, reviewerVerdict, findings: [...], fixes: [...] }</c>.</summary>
    public string FindingsJson() => new JsonObject
    {
        ["summary"] = Summary, ["reviewerVerdict"] = ReviewerVerdict,
        ["findings"] = new JsonArray(Findings.Select(f => (JsonNode)f.ToJson()).ToArray()),
        ["fixes"] = new JsonArray(Fixes.Select(f => (JsonNode)f.ToJson()).ToArray())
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
            var symptoms = design.Failures.Select((failure, f) => (failure, f))
                .SelectMany(x => x.failure.Symptoms.Select((symptom, s) => (x.failure, x.f, symptom, s)))
                .Where(x => x.symptom.Signal == tag.Tag).ToList();
            bool offsetByStory = design.Stories.Any(st => st.Events.Any(ev => ev.Target == tag.Tag && ev.Kind is StoryEventKind.Shift or StoryEventKind.HiddenCause or StoryEventKind.RedHerring));
            if (OnlyPastPhysicalLimit(tag) && (symptoms.Count > 0 || offsetByStory))
            {
                // Hardening pass 2: the live data hall spent both revision rounds on tags such as a
                // valve position at -8 %. The formula gives 0 while the asset is down and a failure
                // symptom (or story offset), which acts after the formula, subtracts from it. Published
                // values are clamped to the range, so the Historian shows 0: what the instrument reads.
                // That is not a modelling error the model can fix in the tag's formula, so it is minor.
                findings.Add(new(DesignFinding.Minor, "signals", index >= 0 ? $"$.signals[{index}]" : null,
                    $"Tag {tag.Tag} went past its physical limit before publishing (raw minimum {N(tag.RawMinimum)}, maximum {N(tag.RawMaximum)} {tag.Unit}, range [{N(tag.RangeMinimum)}, {N(tag.RangeMaximum)}]) only through " +
                    $"{(symptoms.Count > 0 ? "failure symptom(s) " + string.Join(", ", symptoms.Select(x => x.failure.Id)) : "")}{(symptoms.Count > 0 && offsetByStory ? " and " : "")}{(offsetByStory ? "story offsets" : "")}, which act after the formula; published values are clamped at the limit, which is what the instrument reads.",
                    "Nothing is required. To keep the raw value inside, make the symptom's change smaller or zero while the asset is not running.", "engine"));
                continue;
            }
            // A symptom on the tag adds its change after the formula: the assets stage owns it.
            foreach (var (failure, f, symptom, s) in symptoms)
                findings.Add(new(DesignFinding.Blocking, "failures", $"$.failures[{f}].symptoms[{s}]",
                    $"Failure {failure.Id}'s symptom adds {symptom.Change.Text} to {tag.Tag} as its warning rises; the tag left its range [{N(tag.RangeMinimum)}, {N(tag.RangeMaximum)}] (raw minimum {N(tag.RawMinimum)}, maximum {N(tag.RawMaximum)}).",
                    "Make the change small enough that the tag's running, idle and down values plus the change stay inside the range.", "engine") { OwnerStage = DesignStages.Assets.Id });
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
        findings.AddRange(DuplicateRuleFindings(design, preview));
        findings.AddRange(DesignSanity.Findings(design, preview));
        foreach (var issue in preview.Issues.GroupBy(i => (i.Code, i.Path)).Select(g => g.First()).Take(MaxEngineFindings))
        {
            var owner = DesignStages.OwnerOfPath(issue.Path, int.MaxValue);
            string section = owner is null ? "design" : SectionOf(issue.Path);
            findings.Add(new(DesignFinding.Blocking, section, issue.Path, $"The preview run reported {issue.Code}: {issue.Message}",
                "Fix the formula or rule at this path so the engine reports no issue.", "engine"));
        }
        return findings;
    }

    /// <summary>
    /// True when a tag left its range only past a physical limit (below 0 on a range that
    /// starts at 0, except temperatures; past 100 on a % range that ends at 100), by at
    /// most <see cref="DesignRangeRepair.MaxExcursionShare"/> of the span, and stayed inside
    /// on the other side. A larger excursion is still a modelling error.
    /// </summary>
    internal static bool OnlyPastPhysicalLimit(DesignPreviewTag tag)
    {
        if (tag.RawMinimum is not { } low || tag.RawMaximum is not { } high) return false;
        double span = tag.RangeMaximum - tag.RangeMinimum, limit = DesignRangeRepair.MaxExcursionShare * span;
        bool belowZero = low < tag.RangeMinimum && tag.RangeMinimum == 0 && !DesignRangeRepair.CanBeNegative(tag.Unit) && tag.RangeMinimum - low <= limit;
        bool overHundred = high > tag.RangeMaximum && tag.RangeMaximum == 100 && DesignRangeRepair.IsPercent(tag.Unit) && high - tag.RangeMaximum <= limit;
        bool lowOk = low >= tag.RangeMinimum || belowZero, highOk = high <= tag.RangeMaximum || overHundred;
        return (belowZero || overHundred) && lowOk && highOk;
    }

    /// <summary>
    /// Duplicate rows are blocking (hardening between phases 9 and 10; a live data hall
    /// wrote every CRAH reading twice from two identical rules and the reviewer called it
    /// minor). Two checks, both sent to the stage that owns the later rule (tables, or
    /// stories for the rules it appended):
    /// <list type="bullet">
    /// <item>Static: a rule identical to an earlier one (same event, table, action,
    /// condition and columns; for an insert the key formula is ignored, since two
    /// <c>id()</c> keys still give two copies of one row).</item>
    /// <item>From the preview: an event that wrote the same key of a table twice, or two
    /// rules that inserted identical rows for one event (<see cref="DesignPreviewReport.Duplicates"/>).</item>
    /// </list>
    /// </summary>
    internal static List<DesignFinding> DuplicateRuleFindings(PlantDesign design, DesignPreviewReport preview)
    {
        var findings = new List<DesignFinding>();
        var rules = design.Rules.ToList();
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < rules.Count; i++)
        {
            string signature = RuleSignature(rules[i]);
            if (!first.TryGetValue(signature, out int earlier)) { first[signature] = i; continue; }
            findings.Add(new(DesignFinding.Blocking, "rules", $"$.rules[{i}]",
                $"Rule {rules[i].Id} repeats rule {rules[earlier].Id} ($.rules[{earlier}]): same event ({rules[i].On.Text}), table {rules[i].Table}, condition and columns, so every such event writes the row twice.",
                $"Remove rule {rules[i].Id}, or make it write something rule {rules[earlier].Id} does not (another event, condition or columns).", "engine"));
        }
        var reported = findings.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var duplicate in preview.Duplicates.Take(MaxEngineFindings))
        {
            int index = duplicate.Rules.Select(id => rules.FindIndex(r => r.Id == id)).Where(n => n >= 0).DefaultIfEmpty(-1).Max();
            string? path = index >= 0 ? $"$.rules[{index}]" : null;
            if (path is not null && reported.Contains(path)) continue; // the static check already names this rule
            string what = duplicate.Kind == DesignPreviewDuplicate.SameKey
                ? $"wrote the same {duplicate.Table} row more than once for one event"
                : $"inserted identical {duplicate.Table} rows (all but the key) for one event";
            findings.Add(new(DesignFinding.Blocking, "rules", path,
                FormattableString.Invariant($"Rule(s) {string.Join(", ", duplicate.Rules)} {what}: {duplicate.Count} event(s) in the preview, the first {duplicate.Utc:yyyy-MM-dd HH:mm} UTC on {duplicate.Event}."),
                "Write each record once per event: merge the rules into one, or give them different events or conditions.", "engine"));
        }
        return findings;
    }

    /// <summary>What a rule does, without its id (and without the key for an insert), with whitespace in formulas collapsed.</summary>
    private static string RuleSignature(DesignRule rule)
    {
        static string F(FormulaText? formula) => formula is null ? "" : System.Text.RegularExpressions.Regex.Replace(formula.Text, @"\s+", " ").Trim();
        var set = rule.Set.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + F(p.Value));
        return string.Join("\u0001", new[] { rule.On.Text.Trim(), rule.Table, rule.Action.ToString(), rule.Action == RuleAction.Insert ? "" : F(rule.Key), F(rule.When) }.Concat(set));
    }

    internal static string SectionOf(string path)
    {
        if (!path.StartsWith("$.", StringComparison.Ordinal)) return "design";
        string rest = path[2..];
        int end = rest.IndexOfAny(['.', '[']);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>
    /// One minor finding per story with events that have no <c>reveals</c> text. The demo
    /// guide and the Summary explain each event with it; without it they fall back to a
    /// generated line, which makes a thin guide. Minor: it never sends the design back on its
    /// own, but the stories stage gets it with any revision and the user sees it.
    /// </summary>
    public static List<DesignFinding> StoryRevealFindings(PlantDesign design)
    {
        var findings = new List<DesignFinding>();
        for (int s = 0; s < design.Stories.Count && findings.Count < MaxEngineFindings; s++)
        {
            var story = design.Stories[s];
            var missing = story.Events.Where(e => string.IsNullOrWhiteSpace(e.Reveals)).Select(e => e.Id).ToList();
            if (missing.Count == 0) continue;
            findings.Add(new DesignFinding(DesignFinding.Minor, "stories", FormattableString.Invariant($"$.stories[{s}]"),
                $"Story \"{story.Title}\" has {missing.Count} event{(missing.Count == 1 ? "" : "s")} without reveals ({string.Join(", ", missing)}): the demo guide will explain {(missing.Count == 1 ? "it" : "them")} with a generated line.",
                "Give every event a reveals text: what the presenter opens (the tag or table), what changes there, and what it means for the audience.", "pipeline")
            { OwnerStage = DesignStages.Stories.Id });
        }
        return findings;
    }

    /// <summary>The review request's user message: the brief, the design and the preview with the engine's findings.</summary>
    /// <remarks>
    /// The design goes in compact JSON (no indentation): the reviewer reads it as data,
    /// and compact JSON is 31-39 % fewer characters than the indented JSON it used to get (three example designs).
    /// </remarks>
    public static string ReviewMessage(string briefText, string designJson, DesignPreviewReport preview, IReadOnlyList<DesignFinding> engineFindings, int round,
        IReadOnlyList<DesignRangeFix>? fixes = null)
    {
        var text = new StringBuilder();
        text.AppendLine(briefText.Trim()).AppendLine();
        if (round > 1) text.AppendLine($"This is review {round}, after the stages that owned the previous review's blocking findings were revised.").AppendLine();
        text.AppendLine("# The design (plant-design JSON)").AppendLine();
        text.AppendLine(Compact(designJson)).AppendLine();
        if (fixes is { Count: > 0 })
        {
            text.AppendLine("# Fixes the service applied before this review (deterministic, from the preview)").AppendLine();
            text.AppendLine("Tags that left their declared range by a small margin were repaired in code: the range widened to the observed values (a range is the instrument's span), or the formula clamped at a physical limit (0, or 100 for %). The design and preview above already include them; judge whether each still reads as a real instrument.");
            text.AppendLine(new JsonArray(fixes.Select(f => (JsonNode)f.ToJson()).ToArray()).ToJsonString()).AppendLine();
        }
        text.AppendLine("# Core tables (always present, written by the engine; their physical names carry the plant's prefix)").AppendLine();
        text.AppendLine(string.Join(", ", DesignCoreTables.All.Select(t => t.Name)) + ". A story or rule that names one of these is not naming a missing table.").AppendLine();
        text.AppendLine("# Preview of a run from the start of the history to 24 hours after now").AppendLine();
        text.AppendLine(preview.Summary()).AppendLine();
        text.AppendLine("# Problems the engine and the service found (blocking unless severity is minor; source pipeline: a KPI the signals stage could not fix was dropped from the design above)").AppendLine();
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
            Text(f["problem"]), Text(f["fix"]), "review")
        {
            OwnerStage = DesignStages.Find(Text(f["owner_stage"]).Trim().ToLowerInvariant())?.Id
        }).Where(f => f.Problem.Length > 0).ToList();
        return (verdict, Text(input["summary"]), findings);
    }

    private static string Compact(string json)
    {
        try { return JsonNode.Parse(json)?.ToJsonString() ?? json; }
        catch (JsonException) { return json; }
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
            // The message is not a cache breakpoint: a retry is rare, and writing the cache costs
            // a quarter more than plain input (the first live run after caching paid 36k tokens
            // of cache writes for a review that was never retried). The system prompt is marked
            // but is below the cache minimum, so it costs nothing extra.
            var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message });
            if (note.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = note.Trim() });
            var messages = new List<MessageParam> { DesignPipeline.ToParam(new JsonObject { ["role"] = "user", ["content"] = content }) };
            var reply = await model.CreateMessage(new GageMessageRequest(messages, MaxTokens)
            {
                System = DesignPrompts.ReviewSystem(), CacheSystem = true, Tools = [tool], ToolChoice = GageToolChoice.Tool(DesignPrompts.ReviewToolName)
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
