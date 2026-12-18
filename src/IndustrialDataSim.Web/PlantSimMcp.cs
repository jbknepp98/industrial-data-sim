using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Validation;
using IndustrialDataSim.Runtime;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace IndustrialDataSim.Web;

/// <summary>
/// The MCP server at <c>/mcp</c> (Streamable HTTP, stateless): a Claude session hands PlantSim a
/// design file and runs the plant without the page. Every tool calls the same in-process services
/// as the HTTP routes (<see cref="DesignFileService"/>, <see cref="PlantBrowser"/>, the hosting
/// service), so its checks, limits and refusals are the page's.
///
/// Safety (owner decision, December 17, 2026): no authentication. The endpoint answers only on
/// the host names in FLOWSIM_WEB_ALLOWED_HOSTS and refuses any request carrying an Origin other
/// than its own (WebApp.Refusal), so a web page cannot reach it through DNS rebinding. The tools
/// that drop data (update_plant, remove_plant) do nothing without <c>confirm: true</c>.
///
/// Answers are compact JSON text (camelCase, as the HTTP routes). A refusal is a tool error whose
/// text is <c>{"error": {"code", "message"}, "errors"?: [...]}</c>: the service's stable code and a
/// message that says what to do, plus a design's validation issues (code, path, message).
/// </summary>
[McpServerToolType]
public sealed class PlantSimMcp(WebServices services, PlantHostingService hosting, DesignFileService designFiles)
{
    public const string ServerName = "plantsim";

    /// <summary>Points per tag get_tag_values returns at most (the page's trend keeps 1,000).</summary>
    public const int MaxTagValuePoints = 200;
    public const int MaxTagValueHours = 744; // 31 days, the trend's longest range
    public const int MaxTableRows = 50, DefaultTableRows = 20;
    /// <summary>get_example returns a whole file up to this size; a larger one comes as an outline to read by section.</summary>
    public const int MaxWholeExampleBytes = 48 * 1024;

    /// <summary>What a connecting session is told first: the workflow and the limits of what PlantSim does.</summary>
    public const string Instructions = """
        PlantSim (Flow Data Simulator) runs simulated plants for Timebase demos: one engine and one clock write a plant's transaction tables (orders, work orders, quality results, holds, downtime) to PlantSim's own Postgres and its tags to the plant's own Historian Dataset, with stories (failures, drifts, holds) that recur at seeded random times so the data stays current.

        A plant is a design file (JSON, "kind": "plant-design") that you write with the user in this session. Workflow:
        1. get_design_format: read the format (start without a section for the contents, then read the sections you need). list_examples / get_example show complete designs; recurring-stories-demo shows recurring stories.
        2. Write the design file with the user.
        3. validate_design: fix every issue at its path and validate again until it is valid.
        4. preview_design: runs the plant offline (nothing is written). Fix blocking findings, tags out of range and KPIs outside their band, then preview again.
        5. build_plant: creates the plant's Dataset (named after "simulation"), its tables, backfills history and keeps it live. plant_status shows the progress (backfilling, then live).
        6. story_moments: what happened recently and what is coming, with the tags to trend and the rows written, to prepare a demo.
        7. get_integration_spec: the exact Connect spec (tables, keys, incremental queries) and an Atlas starter. PlantSim does not build Connect connectors or Atlas models: build them with the Connect and Atlas MCP servers and their skills.

        get_table_rows and get_tag_values read a built plant's data (bounded) to check it. update_plant rebuilds a plant in place and remove_plant removes it; both drop data and need confirm: true, so ask the user first. Errors carry a code and a message that says what to change.
        """;

    private static readonly Lazy<string> Format = new(() => Resource("mcp/plant-design-format.md"));
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Examples = new(LoadExamples);

    private PlantBrowser Browser => new(services, hosting);

    // ---------------- the format and examples ----------------

    [McpServerTool(Name = "get_design_format", ReadOnly = true, Idempotent = true), Description(
        "Reads the plant design format reference (docs/plant-design-format.md). Without section: the introduction and the list of sections with their sizes. " +
        "With section: that section (a heading such as \"Stories\" or \"Formulas\"; case is ignored and the start of a heading is enough), or \"all\" for the whole reference (about 76 KB).")]
    public CallToolResult GetDesignFormat([Description("A section heading (for example \"Top level\", \"Signals\", \"Stories\", \"Formulas\"), or \"all\". Leave it out for the contents.")] string? section = null) =>
        Run("get_design_format", () =>
        {
            var sections = Sections(Format.Value);
            if (string.IsNullOrWhiteSpace(section))
            {
                var text = new StringBuilder(sections[0].Text.TrimEnd()).AppendLine().AppendLine();
                text.AppendLine("Sections (read one with get_design_format(section), or \"all\"):");
                foreach (var (heading, body) in sections.Skip(1)) text.AppendLine($"- {heading} ({body.Length / 1024.0:0.0} KB)");
                return Text(text.ToString());
            }
            string wanted = section.Trim();
            if (wanted.Equals("all", StringComparison.OrdinalIgnoreCase)) return Text(Format.Value);
            // An exact heading first, else the first heading that starts with the text.
            var named = sections.Skip(1).ToList();
            int index = named.FindIndex(s => s.Heading.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (index < 0) index = named.FindIndex(s => s.Heading.StartsWith(wanted, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new McpRefusal("mcp.unknown_section",
                    $"The format has no section \"{Shorten(wanted)}\". Sections: {string.Join(", ", sections.Skip(1).Select(s => s.Heading))}; or \"all\".");
            return Text(named[index].Text);
        });

    [McpServerTool(Name = "list_examples", ReadOnly = true, Idempotent = true), Description(
        "Lists the example design files shipped with PlantSim: name, simulation, industry, site, size and whether it has recurring stories. Read one with get_example.")]
    public CallToolResult ListExamples() => Run("list_examples", () =>
        Json(new
        {
            examples = Examples.Value.Select(e =>
            {
                var root = JsonNode.Parse(e.Value)!.AsObject();
                bool recurs = root["stories"] is JsonArray stories && stories.Any(s => s?["recur"] is not null);
                return new
                {
                    name = e.Key,
                    simulation = root["simulation"]?.GetValue<string>(),
                    industry = root["site"]?["industry"]?.GetValue<string>(),
                    site = root["site"]?["name"]?.GetValue<string>(),
                    sizeKb = Math.Round(e.Value.Length / 1024.0, 1),
                    recurringStories = recurs
                };
            })
        }));

    [McpServerTool(Name = "get_example", ReadOnly = true, Idempotent = true), Description(
        "Reads an example design file. Files up to 48 KB come whole; a larger one comes as an outline (its top-level fields with sizes) unless section names a top-level field " +
        "(for example \"signals\" or \"stories\"), which returns that field. Use the examples for shape and style; write the user's own plant, not a copy.")]
    public CallToolResult GetExample(
        [Description("The example's name, as list_examples gives it (for example \"recurring-stories-demo\").")] string name,
        [Description("A top-level field of the file (for example \"site\", \"assets\", \"signals\", \"stories\"). Leave it out for the whole file or its outline.")] string? section = null) =>
        Run("get_example", () =>
        {
            if (!Examples.Value.TryGetValue(name ?? "", out var json))
                throw new McpRefusal("mcp.unknown_example", $"There is no example \"{Shorten(name)}\". Examples: {string.Join(", ", Examples.Value.Keys)}.");
            var root = JsonNode.Parse(json)!.AsObject();
            if (!string.IsNullOrWhiteSpace(section))
            {
                if (root[section.Trim()] is not { } part)
                    throw new McpRefusal("mcp.unknown_section", $"{name} has no top-level field \"{Shorten(section)}\". Fields: {string.Join(", ", root.Select(p => p.Key))}.");
                return Text(part.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            if (json.Length <= MaxWholeExampleBytes) return Text(json);
            return Json(new
            {
                name,
                sizeKb = Math.Round(json.Length / 1024.0, 1),
                note = $"This file is larger than {MaxWholeExampleBytes / 1024} KB. Read it a field at a time: get_example(name, section).",
                fields = root.Select(p => new
                {
                    field = p.Key,
                    items = p.Value is JsonArray array ? array.Count : (int?)null,
                    sizeKb = Math.Round((p.Value?.ToJsonString().Length ?? 4) / 1024.0, 1),
                    value = p.Value is JsonValue ? p.Value : null
                })
            });
        });

    // ---------------- validate, preview, build, update, remove ----------------

    [McpServerTool(Name = "validate_design", ReadOnly = true, Idempotent = true), Description(
        "Checks a design file at the current time and lists every issue with its code, JSON path and how to fix it. Writes nothing. " +
        "Valid means it loads; run preview_design next to see how it behaves.")]
    public CallToolResult ValidateDesign([Description(DesignArgument)] JsonElement design) =>
        Run("validate_design", () => Json(designFiles.Validate(DesignText(design))));

    [McpServerTool(Name = "preview_design", ReadOnly = true, Idempotent = true), Description(
        "Runs a design file offline from its history start (now minus backfill) to now plus hours, and reports findings with fixes (blocking ones must be fixed before building), " +
        "tables with row counts, tags out of range, KPIs against their bands, story occurrences and moments, and run-time issues. Writes nothing; takes seconds.")]
    public CallToolResult PreviewDesign(
        [Description(DesignArgument)] JsonElement design,
        [Description("Hours past now to run (1 to 720, default 72), so upcoming story occurrences show.")] int hours = DesignFileService.DefaultPreviewHours) =>
        Run("preview_design", () => Json(designFiles.Preview(DesignText(design), hours)));

    [McpServerTool(Name = "build_plant", Destructive = false, Idempotent = false), Description(
        "Builds and starts a plant from a valid design file: creates its Historian Dataset (named after \"simulation\"; refused if one exists), its tables in PlantSim's Postgres, " +
        "backfills the history and keeps it live. Refused when a plant of that name exists (use update_plant). Check progress with plant_status.")]
    public Task<CallToolResult> BuildPlant(
        [Description(DesignArgument)] JsonElement design,
        [Description("Days of history to backfill (1 to 60). Leave it out to use the file's \"backfill\".")] int? backfillDays = null,
        CancellationToken stop = default) =>
        RunAsync("build_plant", async () => Json(await designFiles.Build(DesignText(design), backfillDays, stop)));

    [McpServerTool(Name = "update_plant", Destructive = true, Idempotent = false), Description(
        "Rebuilds an existing plant in place from a changed design file, anchored at now: its tables are dropped and created again and the tag history in its own Dataset is deleted; " +
        "names stay the same. Does nothing without confirm: true, so ask the user first. Refused when the design is unchanged or its simulation is not name.")]
    public Task<CallToolResult> UpdatePlant(
        [Description("The plant's simulation name.")] string name,
        [Description(DesignArgument)] JsonElement design,
        [Description("true to rebuild (drops the plant's data). Ask the user before sending it.")] bool confirm = false,
        CancellationToken stop = default) =>
        RunAsync("update_plant", async () => Json(await designFiles.Update(name, DesignText(design), confirm, stop)));

    [McpServerTool(Name = "remove_plant", Destructive = true, Idempotent = false), Description(
        "Removes a plant built by PlantSim: stops it and drops its tables and registration. With deleteDataset: true it also deletes the Dataset PlantSim created for it, with all its tags " +
        "(a Dataset PlantSim did not create is never deleted). Does nothing without confirm: true, so ask the user first.")]
    public Task<CallToolResult> RemovePlant(
        [Description("The plant's simulation name.")] string name,
        [Description("true to remove (drops the plant's tables). Ask the user before sending it.")] bool confirm = false,
        [Description("true to delete the plant's own Dataset and its tag history as well. Default false keeps it.")] bool deleteDataset = false) =>
        RunAsync("remove_plant", async () =>
        {
            if (!confirm)
                throw new McpRefusal("remove.confirm_required",
                    $"Removing {Shorten(name)} drops its tables{(deleteDataset ? " and deletes its Dataset with all its tags" : "")}. Ask the user, then call remove_plant again with confirm: true.");
            return Json(await designFiles.Remove(name, confirm, deleteDataset));
        });

    // ---------------- plants ----------------

    [McpServerTool(Name = "list_plants", ReadOnly = true, Idempotent = true), Description(
        "Lists the plants PlantSim built (from design files or its interview) with their state (backfilling, live, stopped, failed), Dataset, lag behind now, and rows and points delivered.")]
    public CallToolResult ListPlants() => Run("list_plants", () => Json(new { plants = designFiles.List() }));

    [McpServerTool(Name = "plant_status", ReadOnly = true, Idempotent = true), Description(
        "One design plant's state: backfilling or live (or stopped, failed with its code and message), delivered-through time, lag, rows, points and failures.")]
    public CallToolResult PlantStatus([Description("The plant's simulation name.")] string name) =>
        Run("plant_status", () => Json(designFiles.Status(name)));

    [McpServerTool(Name = "start_plant", Idempotent = true), Description(
        "Starts a stopped plant again. It catches up from where it stopped, then runs live. Nothing is lost or rebuilt.")]
    public CallToolResult StartPlant([Description("The plant's simulation name.")] string name) => Run("start_plant", () =>
    {
        designFiles.Start(name);
        return Json(designFiles.Describe(name));
    });

    [McpServerTool(Name = "stop_plant", Idempotent = true), Description(
        "Stops a plant (it stays stopped across restarts until start_plant). Its tables, tags and Dataset are kept; nothing is deleted.")]
    public Task<CallToolResult> StopPlant([Description("The plant's simulation name.")] string name) => RunAsync("stop_plant", async () =>
    {
        await designFiles.Stop(name);
        return Json(designFiles.Describe(name));
    });

    // ---------------- stories and integration ----------------

    [McpServerTool(Name = "story_moments", ReadOnly = true, Idempotent = true), Description(
        "A built design plant's story occurrences for demo preparation: what happened in the last pastDays (when, the rows written, the tags to trend and the time window) " +
        "and what is planned in the next aheadDays, plus each story's last and next start.")]
    public CallToolResult StoryMoments(
        [Description("The plant's simulation name.")] string name,
        [Description("Days back to report (0 to 30, default 7).")] int pastDays = DesignFileService.DefaultPastDays,
        [Description("Days ahead to report (0 to 30, default 3).")] int aheadDays = DesignFileService.DefaultAheadDays) =>
        Run("story_moments", () => Json(designFiles.Stories(name, pastDays, aheadDays)));

    [McpServerTool(Name = "get_integration_spec", ReadOnly = true, Idempotent = true), Description(
        "The Connect mapping spec (tables, columns, keys, incremental queries, topics) and the Atlas starter (types and instances) for a built plant (name) or for a design file not built yet (design). " +
        "Give exactly one. Build Connect and Atlas from it with their own MCP servers; PlantSim does not build them.")]
    public CallToolResult GetIntegrationSpec(
        [Description("A built plant's simulation name.")] string? name = null,
        [Description("A design file not built yet (instead of name): " + DesignArgument)] JsonElement? design = null,
        [Description("\"json\" (default): the spec with the Atlas starter in spec.atlas. \"markdown\": the same as a readable document.")] string format = "json") =>
        Run("get_integration_spec", () =>
        {
            bool hasName = !string.IsNullOrWhiteSpace(name), hasDesign = design is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
            if (hasName == hasDesign)
                throw new McpRefusal("mcp.name_or_design", "Give either name (a built plant) or design (a file not built yet), not both and not neither.");
            if (format is not ("json" or "markdown"))
                throw new McpRefusal("mcp.invalid_format", "format is \"json\" or \"markdown\".");
            var spec = hasName ? designFiles.IntegrationSpec(name!) : designFiles.IntegrationSpecFromFile(DesignText(design!.Value));
            return format == "markdown" ? Text(spec.Markdown) : Json(new { spec.Simulation, spec.Dataset, spec.Built, spec.Spec });
        });

    // ---------------- data checks ----------------

    [McpServerTool(Name = "get_table_rows", ReadOnly = true, Idempotent = true), Description(
        "Reads a built plant's newest rows of one table (by its physical name, such as myplant_work_orders, or its name in the design, such as work_orders), optionally only rows whose text columns contain q. " +
        "Leave table out to list the plant's tables with their columns and row counts.")]
    public CallToolResult GetTableRows(
        [Description("The plant's simulation name.")] string name,
        [Description("The table's physical name (myplant_work_orders) or its name in the design (work_orders). Leave it out to list the tables.")] string? table = null,
        [Description("Rows to return, newest first (1 to 50, default 20).")] int limit = DefaultTableRows,
        [Description("Only rows with a text column containing this (case is ignored; at most 100 characters).")] string? q = null) =>
        Run("get_table_rows", () =>
        {
            if (string.IsNullOrWhiteSpace(table)) return Json(new { tables = Browser.Tables(name) });
            if (limit is < 1 or > MaxTableRows)
                throw new McpRefusal("mcp.invalid_limit", $"limit is 1 to {MaxTableRows} rows.");
            return Json(Browser.Rows(name, table, null, null, q, deleted: false, page: 1, pageSize: limit));
        });

    [McpServerTool(Name = "get_tag_values", ReadOnly = true, Idempotent = true), Description(
        "Reads up to 4 of a built plant's tags from its Historian Dataset over the last hours (1 to 744), each thinned to at most 200 points (a number tag keeps the low and high of each slice). " +
        "Leave tags out to list the plant's tags by area and asset.")]
    public Task<CallToolResult> GetTagValues(
        [Description("The plant's simulation name.")] string name,
        [Description("1 to 4 full tag names (for example \"Hall3.CH1.PowerKW\"). Leave it out to list the tags.")] string[]? tags = null,
        [Description("Hours back from now to read (1 to 744, default 1).")] int hours = 1,
        CancellationToken stop = default) =>
        RunAsync("get_tag_values", async () =>
        {
            if (tags is null || tags.Length == 0) return Json(Browser.Series(name));
            if (hours is < 1 or > MaxTagValueHours)
                throw new McpRefusal("mcp.invalid_hours", $"hours is 1 to {MaxTagValueHours} (31 days).");
            var end = services.Clock();
            return Json(await Browser.Trend(name, tags, end.AddHours(-hours), end, stop, MaxTagValuePoints));
        });

    // ---------------- helpers ----------------

    private const string DesignArgument = "The design file: the JSON object (\"kind\": \"plant-design\") or a string holding it, up to 2 MiB.";

    /// <summary>A refusal of the MCP layer itself (an argument the tools check): a stable code and what to send instead.</summary>
    private sealed class McpRefusal(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private static string DesignText(JsonElement design) => design.ValueKind switch
    {
        JsonValueKind.Object => design.GetRawText(),
        JsonValueKind.String => design.GetString() ?? "",
        _ => throw new McpRefusal("design_file.design_required",
            "design is the design file: a JSON object with \"kind\": \"plant-design\", or a string holding it. Send the whole file.")
    };

    private CallToolResult Run(string tool, Func<CallToolResult> call)
    {
        try { return call(); }
        catch (Exception error) when (Refusal(tool, error) is { } refused) { return refused; }
    }

    private async Task<CallToolResult> RunAsync(string tool, Func<Task<CallToolResult>> call)
    {
        try { return await call(); }
        catch (Exception error) when (Refusal(tool, error) is { } refused) { return refused; }
    }

    /// <summary>
    /// A failure as a tool error the session can act on. Known refusals keep their code and
    /// message; anything else is logged by type only (never its message, which may hold values)
    /// and answered with what to check. Cancellation is not a refusal: it ends the call.
    /// </summary>
    private CallToolResult? Refusal(string tool, Exception error)
    {
        switch (error)
        {
            case OperationCanceledException:
                return null;
            case DesignFileRefusal refusal:
                return Error(refusal.Code, refusal.Message, refusal.Issues);
            case BrowseRefusal refusal:
                return Error(refusal.Code, refusal.Code == "browse.unknown_table"
                    ? refusal.Message + " Call get_table_rows without table to list them."
                    : refusal.Message);
            case McpRefusal refusal:
                return Error(refusal.Code, refusal.Message);
            case RuntimeFailure failure:
                return Error(failure.Error.Code, failure.Message);
            default:
                services.Log.Write("mcp.tool_failed", null, new
                {
                    tool,
                    errorType = error.GetType().Name,
                    message = "An MCP tool failed unexpectedly. Nothing was reported to the caller beyond this event's code; check the steps the tool takes (database, Historian) and retry."
                });
                return Error("mcp.tool_failed", $"{tool} failed unexpectedly. The container log has event mcp.tool_failed; check that PlantSim's Postgres and Historian are reachable (GET /api/health), then retry.");
        }
    }

    private static CallToolResult Error(string code, string message, IReadOnlyList<ValidationError>? issues = null)
    {
        object body = issues is { Count: > 0 } ? new { error = new { code, message }, errors = issues } : new { error = new { code, message } };
        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = JsonSerializer.Serialize(body, WebApp.Json) }] };
    }

    private static CallToolResult Json(object value) => Text(JsonSerializer.Serialize(value, WebApp.Json));

    private static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };

    /// <summary>Echoes a caller's value in a message at most 80 characters long.</summary>
    private static string Shorten(string? value) => value is null ? "" : value.Length <= 80 ? value : value[..80] + "…";

    /// <summary>The reference split at its "## " headings: the introduction first (heading ""), then each section with its heading line.</summary>
    internal static List<(string Heading, string Text)> Sections(string markdown)
    {
        var sections = new List<(string, string)>();
        string heading = "";
        var text = new StringBuilder();
        foreach (var line in markdown.Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                sections.Add((heading, text.ToString()));
                heading = line[3..].Trim();
                text.Clear();
            }
            text.Append(line).Append('\n');
        }
        sections.Add((heading, text.ToString()));
        return sections;
    }

    /// <summary>The server's version for MCP clients: the build's informational version without its commit suffix.</summary>
    public static string Version()
    {
        string? version = typeof(PlantSimMcp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return version is null ? "0.0.0" : version.Split('+')[0];
    }

    private static string Resource(string name)
    {
        using var stream = typeof(PlantSimMcp).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing from the web assembly; rebuild it from the repository (docs/ and examples/designs/ must be present).");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static IReadOnlyDictionary<string, string> LoadExamples()
    {
        const string prefix = "mcp/examples/";
        var examples = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in typeof(PlantSimMcp).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal)))
            examples[resource[prefix.Length..^".json".Length]] = Resource(resource);
        return examples;
    }
}
