namespace IndustrialDataSim.Interview.Design;

/// <summary>
/// One stage of the AI design pipeline: a separate model call that writes some
/// top-level sections of the plant design through one forced tool.
/// </summary>
/// <param name="Id">Stable id, stored with every stage call (<c>outline</c>, <c>assets</c>, ...).</param>
/// <param name="Number">1 to 5, the order the stages run in.</param>
/// <param name="Title">Plain name for progress and errors.</param>
/// <param name="Activity">What the page shows while the stage runs.</param>
/// <param name="ToolName">The tool the stage must call (<c>submit_&lt;stage&gt;</c>).</param>
/// <param name="Sections">The top-level design sections the stage writes.</param>
/// <param name="Required">Sections the stage must always return (the others may be left out).</param>
/// <param name="MaxTokens">Output budget of one call. A reply cut off by it is never used.</param>
public sealed record DesignStage(string Id, int Number, string Title, string Activity, string ToolName,
    IReadOnlyList<string> Sections, IReadOnlyList<string> Required, int MaxTokens);

/// <summary>
/// The five stages and which stage owns each part of a design.
///
/// The split follows the loader's references so each stage can be checked on its
/// own (partial validation, <c>DesignLoadOptions.Partial</c>): what a stage refers to
/// is written by an earlier stage, except references that the loader defers (a
/// symptom's tag, a demand's table, a rule on a quality check or a story), which the
/// later stage is told to define. Two deliberate differences from the plan text:
/// KPIs are written with the signals (their formulas read assets, tables and tags,
/// which do not exist at the outline; the outline only plans them in words) and
/// demand is written with the tables (every generator writes rows to a table).
/// The stories stage may add rules, appended after the tables stage's rules, for
/// rows written on story events (a change ticket, a supplier's lot).
///
/// Budgets: a realistic stage is 3k-15k output tokens (the 32 KB steel fixture is
/// about 10k tokens in all, the 65 KB data hall about 20k); the budgets leave room
/// for a larger plant while keeping one call within the Gage client's timeout
/// (15 minutes above 32,000 tokens).
/// </summary>
public static class DesignStages
{
    public static readonly DesignStage Outline = new("outline", 1, "Outline", "Designing the site, areas and materials…", "submit_outline",
        ["backfill", "site", "units", "materials", "areas"], ["backfill", "site", "areas"], 12000);

    public static readonly DesignStage Assets = new("assets", 2, "Assets and flows", "Designing assets and flows…", "submit_assets",
        ["assets", "buffers", "operations", "people", "maintenance", "failures"], ["assets", "people"], 40000);

    public static readonly DesignStage Tables = new("tables", 3, "Tables and lifecycles", "Designing tables and record lifecycles…", "submit_tables",
        ["tables", "demand", "rules"], ["tables"], 40000);

    public static readonly DesignStage Signals = new("signals", 4, "Signals and quality", "Designing signals and quality checks…", "submit_signals",
        ["signals", "quality", "kpis"], ["signals"], 40000);

    public static readonly DesignStage Stories = new("stories", 5, "Stories", "Writing the stories…", "submit_stories",
        ["stories", "rules"], ["stories"], 16000);

    public static IReadOnlyList<DesignStage> All { get; } = [Outline, Assets, Tables, Signals, Stories];

    public static DesignStage? Find(string id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>The order of top-level keys in an assembled design (the order of the format reference).</summary>
    public static readonly IReadOnlyList<string> SectionOrder =
    [
        "kind", "schemaVersion", "simulation", "seed", "backfill", "site", "units", "materials", "areas", "assets", "buffers", "operations",
        "demand", "people", "maintenance", "failures", "tables", "rules", "signals", "quality", "stories", "kpis"
    ];

    /// <summary>
    /// The stage that owns a top-level section. Rules belong to the tables stage except
    /// those the stories stage appended (index at or after <paramref name="tableRuleCount"/>).
    /// Null for the keys code sets (kind, schemaVersion, simulation, seed).
    /// </summary>
    public static DesignStage? OwnerOf(string section, int? ruleIndex = null, int tableRuleCount = int.MaxValue)
    {
        if (section == "rules") return ruleIndex is { } index && index >= tableRuleCount ? Stories : Tables;
        return All.FirstOrDefault(s => s != Stories && s.Sections.Contains(section)) ?? (Stories.Sections.Contains(section) ? Stories : null);
    }

    /// <summary>
    /// The owner of a loader error path such as <c>$.rules[12].set</c> or
    /// <c>$.failures[3].symptoms[0].signal</c>; null for paths outside any section
    /// (<c>$</c>, <c>$.simulation</c>).
    /// </summary>
    public static DesignStage? OwnerOfPath(string path, int tableRuleCount)
    {
        if (!path.StartsWith("$.", StringComparison.Ordinal)) return null;
        string rest = path[2..];
        int end = rest.IndexOfAny(['.', '[']);
        string section = end < 0 ? rest : rest[..end];
        int? index = null;
        if (end >= 0 && rest[end] == '[')
        {
            int close = rest.IndexOf(']', end);
            if (close > end && int.TryParse(rest.AsSpan(end + 1, close - end - 1), out int parsed)) index = parsed;
        }
        return OwnerOf(section, index, tableRuleCount);
    }
}
