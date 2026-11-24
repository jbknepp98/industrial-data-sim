using System.Text.Json;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Validation;

namespace IndustrialDataSim.Core.Design;

/// <summary>The ids an event pattern may name, gathered once all sections are read.</summary>
internal sealed record EventReferences(
    IReadOnlyList<DesignAsset> Assets,
    IReadOnlyList<DesignOperation> Operations,
    IReadOnlyList<DesignFailure> Failures,
    IReadOnlyList<DesignMaterial> Materials,
    IReadOnlyList<DesignDemand> Demand,
    IReadOnlyList<DesignQuality> Quality,
    IReadOnlyList<DesignStory> Stories);

// Tables, rules, signals, quality, stories and KPIs: the sections that describe
// records and tags rather than the physical plant.
internal sealed partial class DesignParser
{
    private DesignTables Tables(JsonElement root)
    {
        if (read.Object(root, "tables", "$", "design.tables.required", "Supply tables with core (optional display names) and domain (the plant's own tables, 0–30).") is not { } section)
            return new(new Dictionary<string, string>(), []);
        const string path = "$.tables";
        read.Check(section, path, "core", "domain");
        var rename = new Dictionary<string, string>(StringComparer.Ordinal);
        if (section.TryGetProperty("core", out var core))
        {
            if (core.ValueKind != JsonValueKind.Object)
                read.Add("design.object_required", path + ".core", "Supply core as an object with an optional rename map, or leave it out.");
            else
            {
                read.Check(core, path + ".core", "rename");
                if (core.TryGetProperty("rename", out var map))
                {
                    const string renamePath = path + ".core.rename";
                    if (map.ValueKind != JsonValueKind.Object)
                        read.Add("design.object_required", renamePath, "Use an object of core table name to display name, for example {\"work_orders\": \"Maintenance Jobs\"}.");
                    else foreach (var entry in map.EnumerateObject())
                    {
                        if (!DesignCoreTables.Names.Contains(entry.Name))
                            read.Add("design.table.unknown_core_table", renamePath, $"Rename only core tables: {string.Join(", ", DesignCoreTables.Names)}.");
                        else if (read.Text(map, entry.Name, renamePath) is { } display)
                            rename[entry.Name] = display;
                    }
                }
            }
        }
        var domain = read.List(section, "domain", path, 0, DesignLoader.MaximumDomainTables, (item, itemPath) =>
        {
            read.Check(item, itemPath, "name", "description", "key", "columns");
            string name = TableName(item, "name", itemPath, isTable: true);
            var columns = read.List(item, "columns", itemPath, 1, DesignLoader.MaximumColumns, (column, columnPath) =>
            {
                read.Check(column, columnPath, "name", "type", "unit", "description");
                return new DesignColumn(TableName(column, "name", columnPath, isTable: false), read.Enum<ColumnType>(column, "type", columnPath, "design.column.invalid_type"),
                    read.OptionalText(column, "unit", columnPath), read.LongText(column, "description", columnPath) ?? "");
            });
            read.Unique(columns.Select(c => c.Name), itemPath + ".columns", "column name");
            string key = read.Text(item, "key", itemPath) ?? "";
            var keyColumn = columns.FirstOrDefault(c => c.Name == key);
            if (key.Length > 0 && columns.Count > 0 && keyColumn is null)
                read.Add("design.table.unknown_key", itemPath + ".key", "Name one of this table's columns as the key.");
            else if (keyColumn is not null && keyColumn.Type is not (ColumnType.Text or ColumnType.Integer))
                read.Add("design.table.invalid_key_type", itemPath + ".key", "A key column must be text or integer so connectors can match rows exactly.");
            return new DesignTable(name, read.LongText(item, "description", itemPath) ?? "", key, columns);
        }, optional: true);
        read.Unique(domain.Select(t => t.Name), path + ".domain", "table name");
        return new(rename, domain);
    }

    /// <summary>
    /// Reads a table or column name: snake case, not a SQL reserved word, and not a
    /// name the engine owns (core tables, standard columns). Table names must also
    /// fit Postgres's 63-character limit once the plant's prefix is added.
    /// </summary>
    private string TableName(JsonElement item, string field, string path, bool isTable)
    {
        string? name = read.Text(item, field, path);
        string what = isTable ? "table" : "column";
        string fieldPath = $"{path}.{field}";
        if (name is null) return "";
        if (!SnakeName().IsMatch(name))
        {
            read.Add($"design.{what}.invalid_name", fieldPath, $"Use 2–40 lower-case letters, digits or underscores starting with a letter, for example heat_chemistry.");
            return "";
        }
        if (DesignCoreTables.ReservedWords.Contains(name))
            read.Add($"design.{what}.reserved_name", fieldPath, $"This is a SQL reserved word; every query would need quoting. Choose another {what} name, for example order_ref instead of order.");
        else if (isTable && DesignCoreTables.Names.Contains(name))
            read.Add("design.table.core_name", fieldPath, "A core table already has this name. Choose another name, or use tables.core.rename to change the core table's display name.");
        else if (!isTable && DesignCoreTables.StandardColumns.Contains(name))
            read.Add("design.column.standard_column", fieldPath, $"The engine adds this column to every table. Remove it; the standard columns are {string.Join(", ", DesignCoreTables.StandardColumns)}.");
        else if (isTable && tablePrefix is not null && tablePrefix.Length + name.Length > DesignLoader.MaximumPhysicalTableName)
            read.Add("design.table.name_too_long", fieldPath, FormattableString.Invariant($"The table prefix plus this name is longer than {DesignLoader.MaximumPhysicalTableName} characters. Shorten the table name to {DesignLoader.MaximumPhysicalTableName - tablePrefix.Length} characters or fewer."));
        return name;
    }

    private IReadOnlyList<DesignSignal> Signals(JsonElement root, IReadOnlyList<DesignAsset> assets)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var signals = read.List(root, "signals", "$", 1, DesignLoader.MaximumSignals, (item, path) =>
        {
            read.Check(item, path, "tag", "asset", "name", "unit", "type", "sample", "formula", "noise", "range");
            string? tag = read.Text(item, "tag", path);
            if (tag is not null && !TagName().IsMatch(tag))
            {
                read.Add("design.signal.invalid_tag", path + ".tag", "Use a dotted tag of 2–8 segments (letters, digits, underscores or hyphens, each starting with a letter), up to 128 characters, for example Melt.EAF1.PowerMW.");
                tag = null;
            }
            else if (tag is not null && !seen.Add(tag))
                read.Add("design.signal.duplicate_tag", path + ".tag", "Another signal already has this tag (case-insensitive). Give each signal its own tag.");
            string? asset = read.OptionalText(item, "asset", path);
            if (asset is not null && assets.All(a => a.Id != asset))
                read.Add("design.signal.unknown_asset", path + ".asset", "Reference an asset id declared under assets, or leave asset out for a site-level signal.");
            string unit = read.OptionalText(item, "unit", path) ?? ""; // text and boolean tags usually have none
            if (unit.Length > 32) read.Add("design.signal.invalid_unit", path + ".unit", "Keep the unit to 32 characters or fewer, for example MW or degC.");
            var type = read.Enum<SignalType>(item, "type", path, "design.signal.invalid_type");
            var sample = read.Duration(item, "sample", path, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), "design.signal.invalid_sample");
            DesignNoise? noise = null;
            if (item.TryGetProperty("noise", out var noiseItem))
            {
                if (noiseItem.ValueKind != JsonValueKind.Object)
                    read.Add("design.signal.invalid_noise", path + ".noise", "Supply noise as {\"kind\": \"gaussian\", \"amount\": 0.5}, or leave it out.");
                else
                {
                    read.Check(noiseItem, path + ".noise", "kind", "amount");
                    noise = new(read.Enum<NoiseKind>(noiseItem, "kind", path + ".noise", "design.signal.invalid_noise"), read.Number(noiseItem, "amount", path + ".noise", 0, 1e9));
                }
            }
            // Text tags have no numeric range; boolean tags are 0 or 1 unless a range is given.
            var (minimum, maximum) = type is SignalType.Text or SignalType.Boolean && !item.TryGetProperty("range", out _) ? (0d, 1d) : SignalRange(item, path);
            return new DesignSignal(tag ?? "", asset, read.Text(item, "name", path) ?? "", unit, type, sample, read.Formula(item, "formula", path), noise, minimum, maximum);
        });
        return signals;
    }

    private (double Minimum, double Maximum) SignalRange(JsonElement item, string path)
    {
        if (item.TryGetProperty("range", out var range) && range.ValueKind == JsonValueKind.Array && range.GetArrayLength() == 2 &&
            range[0].ValueKind == JsonValueKind.Number && range[1].ValueKind == JsonValueKind.Number &&
            range[0].TryGetDouble(out double low) && range[1].TryGetDouble(out double high) &&
            double.IsFinite(low) && double.IsFinite(high) && low < high)
            return (low, high);
        read.Add("design.signal.invalid_range", path + ".range", "Supply range as [minimum, maximum] with two finite numbers and minimum below maximum, for example [0, 140]. Boolean tags use [0, 1].");
        return (0, 1);
    }

    private IReadOnlyList<DesignQuality> Quality(JsonElement root, DesignTables tables)
    {
        var checks = read.List(root, "quality", "$", 0, 30, (item, path) =>
        {
            read.Check(item, path, "id", "name", "on", "sampleEvery", "parameters", "onFail");
            var on = read.EventPattern(item, "on", path);
            int sampleEvery = DesignReaders.Has(item, "sampleEvery") ? read.Integer(item, "sampleEvery", path, 1, 1000) : 1;
            var parameters = read.List(item, "parameters", path, 1, 12, (parameter, parameterPath) =>
            {
                read.Check(parameter, parameterPath, "name", "unit", "target", "low", "high", "value");
                double target = read.Number(parameter, "target", parameterPath, -1e9, 1e9), low = read.Number(parameter, "low", parameterPath, -1e9, 1e9),
                    high = read.Number(parameter, "high", parameterPath, -1e9, 1e9);
                if (!(low <= target && target <= high && low < high))
                    read.Add("design.quality.invalid_limits", parameterPath, "Use low <= target <= high with low below high.");
                return new DesignQualityParameter(read.Text(parameter, "name", parameterPath) ?? "", read.Text(parameter, "unit", parameterPath) ?? "",
                    target, low, high, read.Formula(parameter, "value", parameterPath));
            });
            read.Unique(parameters.Select(p => p.Name), path + ".parameters", "quality parameter name");
            DesignQualityFail? onFail = null;
            if (item.TryGetProperty("onFail", out var fail))
            {
                string failPath = path + ".onFail";
                if (fail.ValueKind != JsonValueKind.Object)
                    read.Add("design.object_required", failPath, "Supply onFail as an object with holdTable, release and disposition, or leave it out.");
                else
                {
                    read.Check(fail, failPath, "holdTable", "release", "disposition");
                    string holdTable = read.Text(fail, "holdTable", failPath) ?? "";
                    var hold = tables.Domain.FirstOrDefault(t => t.Name == holdTable);
                    if (holdTable.Length > 0 && hold is null)
                        read.Add("design.quality.unknown_table", failPath + ".holdTable", "Reference a domain table declared under tables.domain.");
                    else if (hold is not null && !hold.Columns.Any(c => c.Name != hold.Key && DesignSimulation.HoldColumns.Contains(c.Name)))
                        read.Add("design.quality.hold_table_columns", failPath + ".holdTable",
                            $"The engine writes a hold row with the columns it knows; this table has none of them besides its key. Add some of: {string.Join(", ", DesignSimulation.HoldColumns)}.");
                    onFail = new(holdTable, read.Formula(fail, "release", failPath), read.Text(fail, "disposition", failPath) ?? "");
                }
            }
            return new DesignQuality(read.Id(item, "id", path) ?? "", read.Text(item, "name", path) ?? "", on ?? new("", "", null, null, null), sampleEvery, parameters, onFail);
        }, optional: true);
        read.Unique(checks.Select(q => q.Id), "$.quality", "quality check id");
        return checks;
    }

    private IReadOnlyList<DesignStory> Stories(JsonElement root, IReadOnlyList<DesignAsset> assets, IReadOnlyList<DesignSignal> signals,
        IReadOnlyList<DesignFailure> failures, IReadOnlyList<DesignOperation> operations, IReadOnlyList<DesignMaterial> materials)
    {
        var targets = assets.Select(a => a.Id).Concat(signals.Select(s => s.Tag)).Concat(failures.Select(f => f.Id))
            .Concat(operations.Select(o => o.Id)).Concat(materials.Select(m => m.Id)).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var stories = read.List(root, "stories", "$", 1, 5, (item, path) =>
        {
            read.Check(item, path, "id", "title", "pitch", "audienceLink", "events");
            var events = read.List(item, "events", path, 1, 12, (storyEvent, eventPath) =>
            {
                read.Check(storyEvent, eventPath, "id", "at", "kind", "target", "parameters", "reveals");
                string? atText = read.Text(storyEvent, "at", eventPath);
                var at = atText is null ? null : JsonReaders.SignedDuration(atText);
                if (atText is not null && at is null)
                    read.Add("design.story.invalid_time", eventPath + ".at", "Use a signed duration relative to the anchor (now), for example \"-6d4h\" or \"+2h\".");
                else if (at is { } offset && (offset < -backfill || offset > DesignLoader.StoryLookahead))
                    read.Add("design.story.event_outside_window", eventPath + ".at",
                        $"Place the event inside the plant's history and look-ahead: from -{DesignReaders.Describe(backfill)} (the backfill) through +{DesignReaders.Describe(DesignLoader.StoryLookahead)}.");
                string target = read.Text(storyEvent, "target", eventPath) ?? "";
                if (target.Length > 0 && !targets.Contains(target))
                    read.Add("design.story.unknown_target", eventPath + ".target", "Reference an asset id, signal tag, failure id, operation id or material id declared in this design.");
                var kind = read.Enum<StoryEventKind>(storyEvent, "kind", eventPath, "design.story.invalid_kind");
                var parameters = StoryParameters(storyEvent, eventPath);
                if (target.Length > 0 && targets.Contains(target) && DesignReaders.Has(storyEvent, "kind"))
                    CheckStoryEvent(kind, target, parameters, eventPath, assets, signals, failures, operations, materials);
                return new DesignStoryEvent(read.Id(storyEvent, "id", eventPath) ?? "", at ?? TimeSpan.Zero, kind, target,
                    parameters, DesignReaders.Has(storyEvent, "reveals") ? read.LongText(storyEvent, "reveals", eventPath) : null);
            });
            read.Unique(events.Select(e => e.Id), path + ".events", "story event id");
            return new DesignStory(read.Id(item, "id", path) ?? "", read.Text(item, "title", path) ?? "", read.LongText(item, "pitch", path) ?? "",
                read.LongText(item, "audienceLink", path) ?? "", events);
        });
        read.Unique(stories.Select(s => s.Id), "$.stories", "story id");
        return stories;
    }

    /// <summary>The parameters each story event kind understands (see docs/plant-design-format.md, Stories).</summary>
    private static readonly Dictionary<StoryEventKind, string[]> StoryParameterNames = new()
    {
        [StoryEventKind.Fail] = ["repairMinutes"],
        [StoryEventKind.Degrade] = ["hours"],
        [StoryEventKind.Shift] = ["offset", "rampHours", "hours"],
        [StoryEventKind.HiddenCause] = ["offset", "rampHours", "rampDays", "hours"],
        [StoryEventKind.RedHerring] = ["amplitude", "offset", "periodMinutes", "hours"],
        [StoryEventKind.Hold] = ["parameter", "value"],
        [StoryEventKind.Note] = [],
    };

    /// <summary>
    /// Checks that a story event's target suits its kind (fail and degrade act on a failure
    /// mode, hold on what a quality check is triggered by) and that its parameters are the
    /// kind's own, of the right type. A tag-moving kind on a tag needs an offset or amplitude.
    /// </summary>
    private void CheckStoryEvent(StoryEventKind kind, string target, Dictionary<string, object> parameters, string path,
        IReadOnlyList<DesignAsset> assets, IReadOnlyList<DesignSignal> signals, IReadOnlyList<DesignFailure> failures,
        IReadOnlyList<DesignOperation> operations, IReadOnlyList<DesignMaterial> materials)
    {
        bool isFailureTarget = failures.Any(f => f.Id == target) || failures.Any(f => f.Asset == target);
        bool isSignal = signals.Any(s => s.Tag == target);
        switch (kind)
        {
            case StoryEventKind.Fail or StoryEventKind.Degrade when !isFailureTarget:
                read.Add("design.story.invalid_target", path + ".target", $"A {DesignReaders.SnakeCase(kind.ToString())} event acts on a failure mode: target a failure id, or an asset that has failure modes.");
                break;
            case StoryEventKind.Hold when !(operations.Any(o => o.Id == target) || materials.Any(m => m.Id == target) || assets.Any(a => a.Id == target)):
                read.Add("design.story.invalid_target", path + ".target", "A hold event forces the next quality result of an operation, a material's lot or an asset to fail: target an operation id, material id or asset id.");
                break;
        }
        string[] allowed = StoryParameterNames[kind];
        foreach (var (name, value) in parameters)
        {
            if (!allowed.Contains(name))
            {
                read.Add("design.story.unknown_parameter", path + ".parameters",
                    allowed.Length == 0 ? $"A {DesignReaders.SnakeCase(kind.ToString())} event takes no parameters; remove them."
                        : $"A {DesignReaders.SnakeCase(kind.ToString())} event takes these parameters: {string.Join(", ", allowed)}.");
                continue;
            }
            bool positive = name is "hours" or "rampHours" or "rampDays" or "periodMinutes" or "repairMinutes";
            if (name == "parameter" ? value is not string : value is not double number || (positive && number <= 0))
                read.Add("design.story.invalid_parameter", path + ".parameters",
                    name == "parameter" ? "parameter is the name of a quality parameter, as text."
                        : positive ? $"{name} is a number above 0." : $"{name} is a number (in the tag's unit for offset and amplitude).");
        }
        if (isSignal && kind is StoryEventKind.Shift or StoryEventKind.HiddenCause && !parameters.ContainsKey("offset"))
            read.Add("design.story.invalid_parameter", path + ".parameters", "A shift or hidden_cause of a tag needs offset: how far the tag moves, in its unit (negative for down).");
        if (isSignal && kind == StoryEventKind.RedHerring && !parameters.ContainsKey("amplitude") && !parameters.ContainsKey("offset"))
            read.Add("design.story.invalid_parameter", path + ".parameters", "A red_herring on a tag needs amplitude (a swing) or offset (a step), in the tag's unit.");
    }

    private Dictionary<string, object> StoryParameters(JsonElement item, string path)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!item.TryGetProperty("parameters", out var parameters)) return result;
        string parametersPath = path + ".parameters";
        if (parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Count() > 12)
        {
            read.Add("design.story.invalid_parameter", parametersPath, "Use an object of up to 12 name-to-value entries, for example {\"offset\": -1.5, \"rampHours\": 48}.");
            return result;
        }
        foreach (var entry in parameters.EnumerateObject())
        {
            var value = entry.Value;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)) result[entry.Name] = number;
            else if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length is > 0 and <= 200) result[entry.Name] = value.GetString()!;
            else if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) result[entry.Name] = value.GetBoolean();
            else read.Add("design.story.invalid_parameter", parametersPath, "Parameter values are finite numbers, true or false, or text of 1–200 characters.");
        }
        return result;
    }

    private IReadOnlyList<DesignRule> Rules(JsonElement root, DesignTables tables, EventReferences references)
    {
        var rules = read.List(root, "rules", "$", 0, 200, (item, path) =>
        {
            read.Check(item, path, "id", "on", "table", "action", "key", "set", "when");
            var on = read.EventPattern(item, "on", path);
            if (on is not null) CheckEvent(on, path + ".on", references);
            string table = read.Text(item, "table", path) ?? "";
            var domain = tables.Domain.FirstOrDefault(t => t.Name == table);
            if (table.Length > 0 && domain is null)
                read.Add(DesignCoreTables.Names.Contains(table) ? "design.rule.core_table" : "design.rule.unknown_table", path + ".table",
                    DesignCoreTables.Names.Contains(table)
                        ? "Core tables are written by the engine. Point the rule at a domain table declared under tables.domain."
                        : "Reference a domain table declared under tables.domain.");
            var set = read.FormulaMap(item, "set", path, 1, DesignLoader.MaximumColumns);
            if (domain is not null && set.Keys.Any(c => domain.Columns.All(column => column.Name != c)))
                read.Add("design.rule.unknown_column", path + ".set", "Every key of set must be a column of the rule's table (standard columns are set by the engine).");
            return new DesignRule(read.Id(item, "id", path) ?? "", on ?? new("", "", null, null, null), table,
                read.Enum<RuleAction>(item, "action", path, "design.rule.invalid_action"), read.Formula(item, "key", path), set, read.OptionalFormula(item, "when", path));
        }, optional: true);
        read.Unique(rules.Select(r => r.Id), "$.rules", "rule id");
        return rules;
    }

    /// <summary>Checks that the ids an event pattern names exist (the pattern's shape was checked when it was read).</summary>
    private void CheckEvent(DesignEventPattern pattern, string path, EventReferences references)
    {
        if (pattern.Kind is "" or "timer") return;
        string target = pattern.Target ?? "";
        (bool found, string what) = pattern.Kind switch
        {
            "operation.started" or "operation.finished" => (references.Operations.Any(o => o.Id == target), "an operation id declared under operations"),
            "asset.state" => (references.Assets.Any(a => a.Id == target), "an asset id declared under assets"),
            "failure.detected" or "failure.repaired" => (references.Failures.Any(f => f.Id == target), "a failure id declared under failures"),
            "lot.created" => (references.Materials.Any(m => m.Id == target), "a material id declared under materials"),
            "demand" => (references.Demand.Any(d => d.Id == target), "a demand id declared under demand"),
            "quality.result" => (references.Quality.Any(q => q.Id == target), "a quality check id declared under quality"),
            "story" => (references.Stories.Any(s => s.Id == target), "a story id declared under stories"),
            _ => (false, "a declared id")
        };
        if (!found)
        {
            read.Add("design.event.unknown_target", path, $"The event names an id that does not exist. Reference {what}.");
            return;
        }
        if (pattern.Kind == "asset.state" && references.Assets.First(a => a.Id == target).States.All(s => s.Id != pattern.Detail))
            read.Add("design.event.unknown_target", path, "The event names a state the asset does not have. Reference one of the asset's state ids.");
        if (pattern.Kind == "story" && references.Stories.First(s => s.Id == target).Events.All(e => e.Id != pattern.Detail))
            read.Add("design.event.unknown_target", path, "The event names a story event that does not exist. Reference one of the story's event ids.");
    }

    private IReadOnlyList<DesignKpi> Kpis(JsonElement root)
    {
        var kpis = read.List(root, "kpis", "$", 0, 20, (item, path) =>
        {
            read.Check(item, path, "id", "name", "unit", "formula", "expect");
            return new DesignKpi(read.Id(item, "id", path) ?? "", read.Text(item, "name", path) ?? "", read.Text(item, "unit", path) ?? "", read.Formula(item, "formula", path))
            {
                Expect = KpiExpect(item, path)
            };
        }, optional: true);
        read.Unique(kpis.Select(k => k.Id), "$.kpis", "KPI id");
        return kpis;
    }

    /// <summary>The optional <c>expect: [low, high]</c> band of a KPI: two finite numbers, low below high.</summary>
    private (double Low, double High)? KpiExpect(JsonElement item, string path)
    {
        if (!item.TryGetProperty("expect", out var expect)) return null;
        if (expect.ValueKind == JsonValueKind.Array && expect.GetArrayLength() == 2 &&
            expect[0].ValueKind == JsonValueKind.Number && expect[1].ValueKind == JsonValueKind.Number &&
            expect[0].TryGetDouble(out double low) && expect[1].TryGetDouble(out double high) &&
            double.IsFinite(low) && double.IsFinite(high) && low < high)
            return (low, high);
        read.Add("design.kpi.invalid_expect", path + ".expect", "Supply expect as [low, high] in the KPI's unit, two finite numbers with low below high, for example [1.2, 1.6] for a PUE; or leave it out.");
        return null;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{1,39}$", RegexOptions.CultureInvariant)] private static partial Regex SnakeName();
    [GeneratedRegex("^(?=.{3,128}$)[A-Za-z][A-Za-z0-9_-]*(\\.[A-Za-z][A-Za-z0-9_-]*){1,7}$", RegexOptions.CultureInvariant)] private static partial Regex TagName();
}
