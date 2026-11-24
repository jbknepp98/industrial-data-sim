using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Interview.Design;

/// <summary>
/// Sends each blocking finding to the stage that can fix it (hardening pass 2). The first
/// live revision failed because a finding about a table went, by its path, to the stories
/// stage, which cannot add tables. The owner of a finding is, in order:
/// <list type="number">
/// <item>The earliest stage that defines a name the finding uses but the design does not
/// have (<see cref="UnknownNames"/>): a dotted tag goes to signals; otherwise the
/// finding's words decide (table or column: tables; asset, equipment, operation or
/// failure: assets; material or area: outline). This is code, not the model's opinion.</item>
/// <item><see cref="DesignFinding.OwnerStage"/>: set by the engine's checks, or the
/// reviewer's <c>owner_stage</c> (validated against the stage ids when parsed).</item>
/// <item>The stage owning the finding's path, then its section; the outline when neither
/// is known.</item>
/// </list>
/// When the owner is earlier than the stage of the finding's path or section, that later
/// stage gets the finding too (marked as a follow-up), so it can use what the owner
/// added; every other later stage is re-checked and kept when still valid.
/// </summary>
public static partial class DesignFindingRouter
{
    /// <summary>Blocking findings grouped by stage id, in the order given.</summary>
    public static Dictionary<string, List<DesignFinding>> ByStage(IEnumerable<DesignFinding> findings, PlantDesign design, int tableRuleCount)
    {
        var known = KnownNames(design);
        var result = new Dictionary<string, List<DesignFinding>>(StringComparer.Ordinal);
        void Add(DesignStage stage, DesignFinding finding)
        {
            if (!result.TryGetValue(stage.Id, out var list)) result[stage.Id] = list = [];
            list.Add(finding);
        }
        foreach (var finding in findings)
        {
            var (owner, located) = Route(finding, known, tableRuleCount);
            Add(owner, finding);
            if (located is not null && located.Number > owner.Number)
                Add(located, finding with
                {
                    Fix = $"(The {owner.Title.ToLowerInvariant()} stage was revised first for this finding; use what it now defines.) {finding.Fix}"
                });
        }
        return result;
    }

    /// <summary>The stage that fixes the finding, and the stage its path or section names (null when unknown).</summary>
    internal static (DesignStage Owner, DesignStage? Located) Route(DesignFinding finding, IReadOnlySet<string> known, int tableRuleCount)
    {
        var located = (finding.Path is { } path ? DesignStages.OwnerOfPath(path, tableRuleCount) : null)
            ?? DesignStages.OwnerOf(finding.Section.Trim().ToLowerInvariant());
        var missing = UnknownNames(finding.Problem + "\n" + finding.Fix, known)
            .Select(name => DefiningStage(name, finding.Problem + " " + finding.Fix)).OfType<DesignStage>().MinBy(s => s.Number);
        var owner = missing ?? (finding.OwnerStage is { } id ? DesignStages.Find(id) : null) ?? located ?? DesignStages.Outline;
        return (owner, located);
    }

    /// <summary>
    /// The stage that defines a missing name: a dotted name is a tag (signals); otherwise
    /// the finding's own words say what the name is. Null when they do not.
    /// </summary>
    internal static DesignStage? DefiningStage(string name, string text)
    {
        if (name.Contains('.')) return DesignStages.Signals;
        string lower = text.ToLowerInvariant();
        if (TableWords().IsMatch(lower)) return DesignStages.Tables;
        if (AssetWords().IsMatch(lower)) return DesignStages.Assets;
        if (OutlineWords().IsMatch(lower)) return DesignStages.Outline;
        return null;
    }

    /// <summary>
    /// Identifier-like names in a finding's text that the design does not define: anything
    /// in backticks or quotes, and bare words with an underscore or an inner dot
    /// (<c>work_orders</c>, <c>it_floor.PDU_A3.TotalKw</c>). Names are compared without
    /// case and also without the plant's table prefix; JSON paths (<c>$.…</c>) and numbers
    /// are skipped.
    /// </summary>
    internal static List<string> UnknownNames(string text, IReadOnlySet<string> known) =>
        Names(text).Where(n => !known.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    internal static IEnumerable<string> Names(string text)
    {
        foreach (Match match in Quoted().Matches(text))
        {
            string name = match.Groups["name"].Value.Trim().TrimEnd('.', ',', ';', ':');
            if (IdentifierLike().IsMatch(name)) yield return name;
        }
        foreach (Match match in Bare().Matches(text))
            if (match.Value.Length >= 4) yield return match.Value.TrimEnd('.');
    }

    /// <summary>Every name a finding could mean (case-insensitive): tables (core and domain, with and without prefix), columns, ids, tags, states, attributes.</summary>
    internal static IReadOnlySet<string> KnownNames(PlantDesign design)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Table(string name, IEnumerable<string> columns)
        {
            names.Add(name);
            names.Add(design.TablePrefix + name);
            foreach (var column in columns)
            {
                names.Add(column);
                names.Add(name + "." + column);
                names.Add(design.TablePrefix + name + "." + column);
            }
        }
        foreach (var core in DesignCoreTables.All) Table(core.Name, core.Columns.Select(c => c.Name));
        foreach (var table in design.Tables.Domain) Table(table.Name, table.Columns.Select(c => c.Name));
        names.UnionWith(DesignCoreTables.StandardColumns);
        names.UnionWith(FormatWords);
        names.UnionWith(design.Areas.Select(a => a.Id));
        names.UnionWith(design.Materials.Select(m => m.Id));
        names.UnionWith(design.Units.Select(u => u.Id));
        foreach (var asset in design.Assets)
        {
            names.Add(asset.Id);
            names.UnionWith(asset.States.Select(s => s.Id));
            names.UnionWith(asset.Attributes.Keys);
        }
        names.UnionWith(design.Buffers.Select(b => b.Id));
        names.UnionWith(design.Operations.Select(o => o.Id));
        names.UnionWith(design.Demand.Select(d => d.Id));
        names.UnionWith(design.Failures.Select(f => f.Id));
        names.UnionWith(design.People.Roles.Select(r => r.Id));
        names.UnionWith(design.People.Skills.Select(s => s.Id));
        names.UnionWith(design.People.Shifts.Select(s => s.Id));
        names.UnionWith(design.People.People.Select(p => p.Id));
        names.UnionWith(design.Rules.Select(r => r.Id));
        names.UnionWith(design.Signals.Select(s => s.Tag));
        names.UnionWith(design.Quality.Select(q => q.Id));
        names.UnionWith(design.Kpis.Select(k => k.Id));
        foreach (var story in design.Stories)
        {
            names.Add(story.Id);
            foreach (var storyEvent in story.Events) { names.Add(storyEvent.Id); names.Add(story.Id + "." + storyEvent.Id); }
        }
        return names;
    }

    /// <summary>Words of the format itself that look like names in a finding (story kinds, state categories, lot statuses).</summary>
    private static readonly string[] FormatWords =
    [
        "red_herring", "hidden_cause", "on_hold", "audience_link", "audienceLink", "initialState", "checkEvery", "sampleEvery", "onFail", "holdTable",
        "quality.result", "operation.started", "operation.finished", "asset.state", "failure.detected", "failure.repaired", "lot.created"
    ];

    /// <summary>
    /// A reviewer finding that says a name does not exist when every name it quotes does
    /// exist is a reviewer mistake (the live data hall's "a <c>work_orders</c> domain table
    /// that doesn't exist": <c>work_orders</c> is a core table). It becomes minor, with the
    /// service's check in front of the problem, so it cannot send a stage chasing a
    /// non-problem. Findings without such a claim, or naming anything unknown, are unchanged.
    /// </summary>
    public static List<DesignFinding> CheckExistenceClaims(IEnumerable<DesignFinding> findings, PlantDesign design)
    {
        var known = KnownNames(design);
        return findings.Select(finding =>
        {
            if (finding.Source != "review" || !finding.IsBlocking || !ExistenceClaim().IsMatch(finding.Problem)) return finding;
            var named = Names(finding.Problem).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (named.Count == 0 || named.Any(n => !known.Contains(n))) return finding;
            var core = named.Where(n => DesignCoreTables.Names.Contains(n.ToLowerInvariant())).ToList();
            string note = $"[Checked by the service: {string.Join(", ", named)} exist{(named.Count == 1 ? "s" : "")} in the design" +
                (core.Count > 0 ? $" ({string.Join(", ", core)}: core table{(core.Count == 1 ? "" : "s")}, always present and written by the engine)" : "") + "; kept as minor.] ";
            return finding with { Severity = DesignFinding.Minor, Problem = note + finding.Problem };
        }).ToList();
    }

    [GeneratedRegex(@"`(?<name>[^`\s]{2,128})`|'(?<name>[A-Za-z][A-Za-z0-9_.\-]{1,127})'|""(?<name>[A-Za-z][A-Za-z0-9_.\-]{1,127})""", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_\-]*([._][A-Za-z0-9_\-]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierLike();
    [GeneratedRegex(@"(?<![\w$.])[A-Za-z][A-Za-z0-9]*(?:[_.][A-Za-z0-9]+)*_[A-Za-z0-9]+(?:[_.][A-Za-z0-9]+)*|(?<![\w$.])[A-Za-z][A-Za-z0-9_]*\.[A-Za-z][A-Za-z0-9_]*\.[A-Za-z0-9_.]+", RegexOptions.CultureInvariant)]
    private static partial Regex Bare();
    [GeneratedRegex(@"\b(tables?|columns?)\b", RegexOptions.CultureInvariant)] private static partial Regex TableWords();
    [GeneratedRegex(@"\b(assets?|equipment|operations?|failures?|failure modes?)\b", RegexOptions.CultureInvariant)] private static partial Regex AssetWords();
    [GeneratedRegex(@"\b(materials?|areas?)\b", RegexOptions.CultureInvariant)] private static partial Regex OutlineWords();
    [GeneratedRegex(@"(does not|doesn't|do not|don't|did not) exist|not defined|undefined|no such|non-?existent|not declared|isn't declared|is not declared", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExistenceClaim();
}
