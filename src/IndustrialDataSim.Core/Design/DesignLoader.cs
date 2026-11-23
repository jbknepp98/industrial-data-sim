using System.Text.Json;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Configuration;
using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Validation;

namespace IndustrialDataSim.Core.Design;

/// <summary>The outcome of loading a plant design: the design when valid, otherwise every error found.</summary>
public sealed record DesignLoadResult(PlantDesign? Design, IReadOnlyList<ValidationError> Errors)
{
    /// <summary>True when the design loaded with no errors.</summary>
    public bool IsValid => Design is not null && Errors.Count == 0;

    /// <summary>
    /// Partial mode only: how many problems were set aside because they point into a
    /// section the design does not have yet (a missing required section, a reference to
    /// a table, tag, demand, check or story still to be written). Always 0 for a full load.
    /// </summary>
    public long DeferredCount { get; init; }
}

/// <summary>How <see cref="DesignLoader"/> validates.</summary>
public sealed record DesignLoadOptions
{
    /// <summary>
    /// Partial validation for a design written in stages (the AI design pipeline): only the
    /// top-level sections present in the JSON are required, and references into sections
    /// that are absent (a demand's table before the tables stage, a symptom's tag or a
    /// <c>signal()</c> before the signals stage, a rule on a quality check or story not yet
    /// written) are deferred instead of reported. Everything present is checked as strictly
    /// as in a full load, formulas included. A partial result is never a runnable design:
    /// load the complete design without this option before running it.
    /// </summary>
    public bool Partial { get; init; }

    /// <summary>The default: a complete design, every section checked.</summary>
    public static DesignLoadOptions Full { get; } = new();
}

/// <summary>
/// Strict loader for plant designs (kind "plant-design", schemaVersion 1). Unknown
/// fields are errors, every reference is checked, and every error is collected in
/// one pass (at most 100 are shown, then a truncation notice) with a stable
/// <c>design.*</c> code and a JSON path. Messages explain the fix and never echo
/// the caller's values. Once the structure is valid every formula is compiled
/// (<see cref="DesignFormulas"/>) and its errors carry the column inside the formula.
/// The anchor ("now") is supplied by the caller: the history starts at anchor minus
/// backfill, and story events are placed relative to it.
/// Format reference: docs/plant-design-format.md.
/// </summary>
public static class DesignLoader
{
    /// <summary>Most assets in one design.</summary>
    public const int MaximumAssets = 60;
    /// <summary>Most tags in one design.</summary>
    public const int MaximumSignals = 600;
    /// <summary>Most AI-designed tables in one design.</summary>
    public const int MaximumDomainTables = 30;
    /// <summary>Most columns in one domain table (standard columns not counted).</summary>
    public const int MaximumColumns = 40;
    /// <summary>Longest physical table name Postgres keeps (prefix + name).</summary>
    public const int MaximumPhysicalTableName = 63;
    /// <summary>Longest formula text accepted.</summary>
    public const int MaximumFormulaLength = DesignReaders.MaximumFormulaLength;
    /// <summary>How far after the anchor a story event may be planted (the engine's look-ahead window).</summary>
    public static readonly TimeSpan StoryLookahead = TimeSpan.FromHours(72);

    /// <summary>Loads and validates a design from JSON text against an anchor time.</summary>
    public static DesignLoadResult Load(string json, DateTimeOffset anchorUtc) => Load(json, anchorUtc, DesignLoadOptions.Full);

    /// <summary>Loads and validates a design, fully or (see <see cref="DesignLoadOptions.Partial"/>) only the sections present.</summary>
    public static DesignLoadResult Load(string json, DateTimeOffset anchorUtc, DesignLoadOptions options)
    {
        using var document = SessionDefinitionLoader.Parse(json, out var parseError);
        if (parseError is not null)
            return new(null, [new("design.invalid_json", parseError.Path, parseError.Message)]);
        var root = document!.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return new(null, [new("design.object_required", "$", "A plant design must be a JSON object with kind \"plant-design\".")]);
        var partial = options.Partial ? new PartialDesign(root) : null;
        var errors = new ValidationErrors(partial is null ? null : partial.Defers);
        var design = new DesignParser(new DesignReaders(errors), anchorUtc).Parse(root);
        if (errors.ErrorCount > 0 || design is null) return new(null, errors.AsReadOnly()) { DeferredCount = errors.DeferredCount };
        // Formulas are compiled only once the structure is valid, so every reference
        // they make can be resolved against complete sections (or, in partial mode,
        // is deferred when it points into a section not written yet).
        var formulas = DesignFormulas.Compile(design, errors, partial?.Pending ?? FormulaPendingSections.None);
        if (errors.ErrorCount > 0) return new(null, errors.AsReadOnly()) { DeferredCount = errors.DeferredCount };
        return new(design with { Formulas = formulas }, []) { DeferredCount = errors.DeferredCount };
    }
}

/// <summary>
/// The deferral rule of partial validation: which problems only say that a section the
/// staged design has not written yet is missing. A problem is deferred when it is
/// - a required top-level section that is absent (<c>design.required</c>,
///   <c>design.people.required</c>, <c>design.tables.required</c>, <c>design.site.required</c>
///   at <c>$.&lt;section&gt;</c>);
/// - a reference check whose target section is absent (a demand's or operation's table,
///   a quality hold table, a symptom's tag, an operation's orders generator, an area
///   with no assets before the assets exist);
/// - an event pattern of a rule or quality check naming an id in an absent section;
/// - a formula reference into an absent section (<c>design.formula.pending_reference</c>).
/// Nothing in a present section is ever deferred, so a stage's own mistakes are reported.
/// </summary>
internal sealed partial class PartialDesign
{
    private readonly JsonElement root;
    private readonly HashSet<string> present;

    public PartialDesign(JsonElement root)
    {
        this.root = root;
        present = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        Pending = (Absent("signals") ? FormulaPendingSections.Signals : 0) | (Absent("tables") ? FormulaPendingSections.Tables : 0) |
            (Absent("stories") ? FormulaPendingSections.Stories : 0) | (Absent("quality") ? FormulaPendingSections.Quality : 0);
    }

    /// <summary>The sections formulas may not resolve yet.</summary>
    public FormulaPendingSections Pending { get; }

    private bool Absent(string section) => !present.Contains(section);

    /// <summary>Reference checks and the top-level section each one points into.</summary>
    private static readonly Dictionary<string, string> ReferenceTargets = new(StringComparer.Ordinal)
    {
        ["design.area.no_assets"] = "assets",
        ["design.demand.unknown_table"] = "tables",
        ["design.demand.unknown_column"] = "tables",
        ["design.operation.unknown_table"] = "tables",
        ["design.quality.unknown_table"] = "tables",
        ["design.failure.unknown_signal"] = "signals",
        ["design.operation.unknown_demand"] = "demand",
        ["design.signal.unknown_asset"] = "assets",
    };

    /// <summary>The section an event pattern's id belongs to, by the pattern's kind.</summary>
    private static string? EventSection(string kind) => kind switch
    {
        "operation.started" or "operation.finished" => "operations",
        "asset.state" => "assets",
        "failure.detected" or "failure.repaired" => "failures",
        "lot.created" => "materials",
        "demand" => "demand",
        "quality.result" => "quality",
        "story" => "stories",
        _ => null
    };

    public bool Defers(ValidationError error)
    {
        if (error.Code == "design.formula.pending_reference") return true;
        if (error.Code.EndsWith(".required", StringComparison.Ordinal) && error.Path.StartsWith("$.", StringComparison.Ordinal) &&
            error.Path.IndexOfAny(['.', '['], 2) < 0)
            return Absent(error.Path[2..]);
        if (ReferenceTargets.TryGetValue(error.Code, out var section)) return Absent(section);
        if (error.Code == "design.event.unknown_target" && PatternAt(error.Path) is { } pattern)
        {
            int colon = pattern.IndexOf(':');
            return colon > 0 && EventSection(pattern[..colon]) is { } target && Absent(target);
        }
        return false;
    }

    /// <summary>The event pattern text at <c>$.rules[i].on</c> or <c>$.quality[i].on</c>, or null.</summary>
    private string? PatternAt(string path)
    {
        var match = EventPath().Match(path);
        if (!match.Success || !root.TryGetProperty(match.Groups[1].Value, out var list) || list.ValueKind != JsonValueKind.Array) return null;
        int index = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (index >= list.GetArrayLength()) return null;
        var item = list[index];
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.String ? on.GetString() : null;
    }

    [GeneratedRegex(@"^\$\.(rules|quality)\[(\d+)\]\.on$", RegexOptions.CultureInvariant)] private static partial Regex EventPath();
}

/// <summary>
/// One load of one design. Sections are read in dependency order (units before
/// materials, assets before buffers, tables before rules) so each reference check
/// can see the ids it needs; checks that span sections run after both are read.
/// </summary>
internal sealed partial class DesignParser(DesignReaders read, DateTimeOffset anchor)
{
    private static readonly string[] TopLevel = ["kind", "schemaVersion", "simulation", "seed", "backfill", "site", "units", "materials", "areas",
        "assets", "buffers", "operations", "demand", "people", "maintenance", "failures", "tables", "rules", "signals", "quality", "stories", "kpis"];

    private string? tablePrefix;
    private TimeSpan backfill = TimeSpan.FromDays(1);

    public PlantDesign? Parse(JsonElement root)
    {
        read.Check(root, "$", TopLevel);
        if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1)
            read.Add("design.unsupported_version", "$.schemaVersion", "Use schemaVersion 1 (integer literal).");
        if (read.Text(root, "kind", "$") is { } kind && kind != "plant-design")
            read.Add("design.invalid_kind", "$.kind", "Use \"plant-design\". 2.0 plant models (kind \"plant\") load with the plant model loader instead.");
        string? simulation = read.Text(root, "simulation", "$");
        if (simulation is not null && !SimulationName().IsMatch(simulation))
        {
            read.Add("design.invalid_simulation", "$.simulation", "Use 3–40 letters or digits in PascalCase starting with an upper-case letter, for example SteelWorks. It names the tag root and, in lower case plus \"_\", prefixes every table.");
            simulation = null;
        }
        tablePrefix = simulation is null ? null : simulation.ToLowerInvariant() + "_";
        ulong seed = 0;
        if (!root.TryGetProperty("seed", out var seedElement) || seedElement.ValueKind != JsonValueKind.Number || !seedElement.TryGetUInt64(out seed))
            read.Add("design.invalid_seed", "$.seed", "Supply a non-negative integer seed. The same design, seed and anchor always give the same history.");
        backfill = read.Duration(root, "backfill", "$", TimeSpan.FromHours(1), TimeSpan.FromDays(60), "design.invalid_backfill");

        var site = Site(root);
        var units = Units(root);
        var materials = Materials(root, units);
        var areas = Areas(root);
        var assets = Assets(root, areas);
        var tables = Tables(root);
        var people = People(root);
        var signals = Signals(root, assets);
        var buffers = Buffers(root, materials, assets);
        var operations = Operations(root, assets, materials, buffers, tables);
        CheckBufferConnections(buffers, operations);
        var demand = Demand(root, materials, tables);
        CheckOperationOrders(operations, demand);
        var failures = Failures(root, assets, people, signals);
        var maintenance = Maintenance(root, assets, people);
        var quality = Quality(root, tables);
        var stories = Stories(root, assets, signals, failures, operations, materials);
        var references = new EventReferences(assets, operations, failures, materials, demand, quality, stories);
        foreach (var (check, index) in quality.Select((q, n) => (q, n)))
            CheckEvent(check.On, $"$.quality[{index}].on", references);
        var rules = Rules(root, tables, references);
        var kpis = Kpis(root);
        foreach (var (area, index) in areas.Select((a, n) => (a, n)))
            if (area.Id.Length > 0 && assets.All(a => a.Area != area.Id))
                read.Add("design.area.no_assets", $"$.areas[{index}]", "No asset belongs to this area. Add an asset with this area id or remove the area.");

        if (read.Errors.ErrorCount > 0 || simulation is null || tablePrefix is null) return null;
        var start = new DateTimeOffset(anchor.UtcTicks - backfill.Ticks - (anchor.UtcTicks - backfill.Ticks) % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        return new PlantDesign(simulation, tablePrefix, seed, backfill, start, anchor, site, units, materials, areas, assets, buffers, operations,
            demand, people, failures, tables, rules, signals, quality, stories, kpis) { Maintenance = maintenance };
    }

    private DesignSite Site(JsonElement root)
    {
        if (read.Object(root, "site", "$", "design.site.required", "Supply site with name, industry, description and timeZone (an IANA id such as America/Chicago).") is not { } site)
            return new("", "", "", "UTC");
        const string path = "$.site";
        read.Check(site, path, "name", "industry", "description", "timeZone");
        string timeZone = read.Text(site, "timeZone", path) ?? "UTC";
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
            read.Add("design.site.invalid_time_zone", path + ".timeZone", "Use an IANA time zone id such as America/Chicago, Europe/Berlin or UTC.");
        return new(read.Text(site, "name", path) ?? "", read.Text(site, "industry", path) ?? "", read.LongText(site, "description", path) ?? "", timeZone);
    }

    private IReadOnlyList<DesignUnit> Units(JsonElement root)
    {
        var units = read.List(root, "units", "$", 0, 30, (item, path) =>
        {
            read.Check(item, path, "id", "name", "dimension");
            string id = read.Id(item, "id", path) ?? "";
            if (DesignUnits.BuiltIn.ContainsKey(id))
                read.Add("design.unit.builtin_redeclared", path + ".id", $"This unit is built in; remove the declaration. Built-in units: {string.Join(", ", DesignUnits.BuiltIn.Keys)}.");
            return new DesignUnit(id, read.Text(item, "name", path) ?? "", read.Enum<UnitDimension>(item, "dimension", path, "design.unit.invalid_dimension"));
        }, optional: true);
        read.Unique(units.Select(u => u.Id), "$.units", "unit id");
        return units;
    }

    private IReadOnlyList<DesignMaterial> Materials(JsonElement root, IReadOnlyList<DesignUnit> units)
    {
        var materials = read.List(root, "materials", "$", 0, 40, (item, path) =>
        {
            read.Check(item, path, "id", "name", "unit");
            string unit = read.Text(item, "unit", path) ?? "";
            if (unit.Length > 0 && !DesignUnits.BuiltIn.ContainsKey(unit) && units.All(u => u.Id != unit))
                read.Add("design.material.unknown_unit", path + ".unit", $"Reference a unit declared under units or a built-in unit: {string.Join(", ", DesignUnits.BuiltIn.Keys)}.");
            return new DesignMaterial(read.Id(item, "id", path) ?? "", read.Text(item, "name", path) ?? "", unit);
        }, optional: true);
        read.Unique(materials.Select(m => m.Id), "$.materials", "material id");
        return materials;
    }

    private IReadOnlyList<DesignArea> Areas(JsonElement root)
    {
        var areas = read.List(root, "areas", "$", 1, 12, (item, path) =>
        {
            read.Check(item, path, "id", "name", "process");
            return new DesignArea(read.Id(item, "id", path) ?? "", read.Text(item, "name", path) ?? "", read.Enum<AreaProcess>(item, "process", path, "design.area.invalid_process"));
        });
        read.Unique(areas.Select(a => a.Id), "$.areas", "area id");
        return areas;
    }

    private IReadOnlyList<DesignAsset> Assets(JsonElement root, IReadOnlyList<DesignArea> areas)
    {
        var assets = read.List(root, "assets", "$", 1, DesignLoader.MaximumAssets, (item, path) =>
        {
            read.Check(item, path, "id", "area", "name", "type", "parent", "states", "initialState", "transitions", "attributes", "checkEvery");
            string? id = read.Text(item, "id", path);
            if (id is not null && !AssetId().IsMatch(id))
            {
                read.Add("design.asset.invalid_id", path + ".id", "Use 1–32 letters, digits, underscores or hyphens starting with an upper-case letter, for example EAF1. Asset ids become tag path segments.");
                id = null;
            }
            string area = read.Text(item, "area", path) ?? "";
            if (area.Length > 0 && areas.All(a => a.Id != area))
                read.Add("design.asset.unknown_area", path + ".area", "Reference an area id declared under areas.");
            var states = read.List(item, "states", path, 2, 20, (state, statePath) =>
            {
                read.Check(state, statePath, "id", "category");
                return new DesignState(read.Id(state, "id", statePath) ?? "", read.Enum<StateCategory>(state, "category", statePath, "design.asset.invalid_category"));
            });
            read.Unique(states.Select(s => s.Id), path + ".states", "state id");
            if (states.Count >= 2 && states.All(s => s.Category != StateCategory.Running))
                read.Add("design.asset.no_running_state", path + ".states", "Give the asset at least one state with category running; utilization is measured from it.");
            if (states.Count >= 2 && states.All(s => s.Category != StateCategory.Down))
                read.Add("design.asset.no_down_state", path + ".states", "Give the asset at least one state with category down; failures put the asset there.");
            string initial = read.Text(item, "initialState", path) ?? "";
            if (initial.Length > 0 && states.Count > 0 && states.All(s => s.Id != initial))
                read.Add("design.asset.unknown_initial_state", path + ".initialState", "Reference one of this asset's state ids.");
            var transitions = read.List(item, "transitions", path, 1, 60, (transition, transitionPath) =>
            {
                read.Check(transition, transitionPath, "from", "to", "when", "after", "priority");
                string from = read.Text(transition, "from", transitionPath) ?? "", to = read.Text(transition, "to", transitionPath) ?? "";
                foreach (var (end, name) in new[] { (from, "from"), (to, "to") })
                    if (end.Length > 0 && states.Count > 0 && states.All(s => s.Id != end))
                        read.Add("design.asset.unknown_state", $"{transitionPath}.{name}", "Reference one of this asset's state ids.");
                if (from.Length > 0 && from == to)
                    read.Add("design.asset.self_transition", transitionPath, "A transition must change state; make to differ from from.");
                if (!DesignReaders.Has(transition, "when") && !DesignReaders.Has(transition, "after"))
                    read.Add("design.asset.transition_trigger_required", transitionPath, "Give the transition a when (a condition formula), an after (a duration formula), or both.");
                int priority = DesignReaders.Has(transition, "priority") ? read.Integer(transition, "priority", transitionPath, 0, 100) : 0;
                return new DesignTransition(from, to, read.OptionalFormula(transition, "when", transitionPath), read.OptionalFormula(transition, "after", transitionPath), priority);
            });
            var checkEvery = DesignReaders.Has(item, "checkEvery")
                ? read.Duration(item, "checkEvery", path, DesignAsset.MinimumCheckEvery, DesignAsset.MaximumCheckEvery, "design.asset.invalid_check_every")
                : DesignAsset.DefaultCheckEvery;
            return new DesignAsset(id ?? "", area, read.Text(item, "name", path) ?? "", read.Text(item, "type", path) ?? "",
                read.OptionalText(item, "parent", path), states, initial, transitions, Attributes(item, path)) { CheckEvery = checkEvery };
        });
        read.Unique(assets.Select(a => a.Id), "$.assets", "asset id");
        for (int i = 0; i < assets.Count; i++)
        {
            if (assets[i].Parent is not { } parent) continue;
            if (assets.All(a => a.Id != parent))
                read.Add("design.asset.unknown_parent", $"$.assets[{i}].parent", "Reference another asset id declared under assets, or leave parent out.");
            else if (HasParentCycle(assets, assets[i]))
                read.Add("design.asset.parent_cycle", $"$.assets[{i}].parent", "Parents must form a tree: an asset cannot be its own ancestor. Change or remove this parent.");
        }
        return assets;
    }

    /// <summary>Follows parents from an asset; a chain longer than the asset count or returning to the start is a cycle.</summary>
    private static bool HasParentCycle(IReadOnlyList<DesignAsset> assets, DesignAsset start)
    {
        var current = start;
        for (int steps = 0; steps <= assets.Count; steps++)
        {
            if (current.Parent is not { } parent) return false;
            if (parent == start.Id) return true;
            var next = assets.FirstOrDefault(a => a.Id == parent);
            if (next is null) return false;
            current = next;
        }
        return true;
    }

    private Dictionary<string, object> Attributes(JsonElement item, string path)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!item.TryGetProperty("attributes", out var attributes)) return result;
        string attributesPath = path + ".attributes";
        if (attributes.ValueKind != JsonValueKind.Object || attributes.EnumerateObject().Count() > 20)
        {
            read.Add("design.asset.invalid_attribute", attributesPath, "Use an object of up to 20 name-to-value entries, for example {\"capacityT\": 150}.");
            return result;
        }
        foreach (var entry in attributes.EnumerateObject())
        {
            bool validName = AttributeName().IsMatch(entry.Name);
            if (validName && entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDouble(out double number) && double.IsFinite(number))
                result[entry.Name] = number;
            else if (validName && entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString()!.Length is > 0 and <= 200)
                result[entry.Name] = entry.Value.GetString()!;
            else
                read.Add("design.asset.invalid_attribute", attributesPath, "Attribute names use 1–40 letters, digits or underscores starting with a letter; values are finite numbers or text of 1–200 characters.");
        }
        return result;
    }

    private IReadOnlyList<DesignBuffer> Buffers(JsonElement root, IReadOnlyList<DesignMaterial> materials, IReadOnlyList<DesignAsset> assets)
    {
        var buffers = read.List(root, "buffers", "$", 0, 40, (item, path) =>
        {
            read.Check(item, path, "id", "material", "capacity", "initial", "from", "to", "low", "high");
            string material = read.Text(item, "material", path) ?? "";
            if (material.Length > 0 && materials.All(m => m.Id != material))
                read.Add("design.buffer.unknown_material", path + ".material", "Reference a material id declared under materials.");
            double capacity = read.Number(item, "capacity", path, 0.001, 1e9);
            double initial = read.Number(item, "initial", path, 0, 1e9);
            if (initial > capacity)
                read.Add("design.buffer.initial_over_capacity", path + ".initial", "Start the buffer at or below its capacity.");
            var from = read.Strings(item, "from", path, 0, 10);
            var to = read.Strings(item, "to", path, 0, 10);
            foreach (var (list, name) in new[] { (from, "from"), (to, "to") })
                for (int j = 0; j < list.Count; j++)
                    if (list[j].Length > 0 && assets.All(a => a.Id != list[j]))
                        read.Add("design.buffer.unknown_asset", $"{path}.{name}[{j}]", "Reference an asset id declared under assets.");
            if (DesignReaders.Has(item, "from") && DesignReaders.Has(item, "to") && from.Count == 0 && to.Count == 0)
                read.Add("design.buffer.unconnected", path, "Connect the buffer: list the assets that fill it under from, the assets that draw from it under to, or both.");
            // The marks where the engine restarts a starved consumer (low) and a blocked
            // producer (high). Low above 0 and high below capacity, so a restart never
            // meets the very condition that stopped it.
            double low = DesignReaders.Has(item, "low") ? read.Number(item, "low", path, 0, 1e9) : capacity * 0.1;
            double high = DesignReaders.Has(item, "high") ? read.Number(item, "high", path, 0, 1e9) : capacity * 0.9;
            if (DesignReaders.Has(item, "low") && (low <= 0 || low > capacity))
                read.Add("design.buffer.invalid_mark", path + ".low", "Set low above 0 and at most the capacity: a starved consumer restarts when the level is back at low (default 10% of capacity).");
            if (DesignReaders.Has(item, "high") && high >= capacity)
                read.Add("design.buffer.invalid_mark", path + ".high", "Set high below the capacity: a blocked producer restarts when the level is back at high (default 90% of capacity).");
            return new DesignBuffer(read.Id(item, "id", path) ?? "", material, capacity, initial, from, to) { Low = low, High = high };
        }, optional: true);
        read.Unique(buffers.Select(b => b.Id), "$.buffers", "buffer id");
        return buffers;
    }

    /// <summary>
    /// A buffer's upstream assets must produce its material and its downstream assets
    /// must consume it; otherwise the buffer could never fill or drain and the
    /// starvation cascade would be silently wrong.
    /// </summary>
    private void CheckBufferConnections(IReadOnlyList<DesignBuffer> buffers, IReadOnlyList<DesignOperation> operations)
    {
        for (int i = 0; i < buffers.Count; i++)
        {
            var buffer = buffers[i];
            for (int j = 0; j < buffer.From.Count; j++)
                if (!operations.Any(o => o.Asset == buffer.From[j] && o.Produces.Any(p => p.Material == buffer.Material)))
                    read.Add("design.buffer.material_mismatch", $"$.buffers[{i}].from[{j}]", "No operation of this asset produces the buffer's material. Add the material to one of its operations' produces, or remove the asset from the buffer's from list.");
            for (int j = 0; j < buffer.To.Count; j++)
                if (!operations.Any(o => o.Asset == buffer.To[j] && o.Consumes.Any(c => c.Material == buffer.Material)))
                    read.Add("design.buffer.material_mismatch", $"$.buffers[{i}].to[{j}]", "No operation of this asset consumes the buffer's material. Add the material to one of its operations' consumes, or remove the asset from the buffer's to list.");
        }
    }

    private IReadOnlyList<DesignOperation> Operations(JsonElement root, IReadOnlyList<DesignAsset> assets, IReadOnlyList<DesignMaterial> materials,
        IReadOnlyList<DesignBuffer> buffers, DesignTables tables)
    {
        var operations = read.List(root, "operations", "$", 0, 100, (item, path) =>
        {
            read.Check(item, path, "id", "asset", "mode", "runsIn", "consumes", "produces", "duration", "rate", "cycle", "phases", "lotPrefix", "recipeFrom",
                "lotSize", "orders");
            string assetId = read.Text(item, "asset", path) ?? "";
            var asset = assets.FirstOrDefault(a => a.Id == assetId);
            if (assetId.Length > 0 && asset is null)
                read.Add("design.operation.unknown_asset", path + ".asset", "Reference an asset id declared under assets.");
            var mode = read.Enum<OperationMode>(item, "mode", path, "design.operation.invalid_mode");
            var runsIn = read.Strings(item, "runsIn", path, 1, 10);
            for (int j = 0; j < runsIn.Count; j++)
                if (asset is not null && runsIn[j].Length > 0 && asset.States.All(s => s.Id != runsIn[j]))
                    read.Add("design.operation.unknown_state", $"{path}.runsIn[{j}]", "Reference a state id of the operation's asset.");
            DesignFlow Flow(JsonElement flow, string flowPath, bool consumes)
            {
                read.Check(flow, flowPath, "material", "buffer", "quantity");
                string material = read.Text(flow, "material", flowPath) ?? "";
                if (material.Length > 0 && materials.All(m => m.Id != material))
                    read.Add("design.operation.unknown_material", flowPath + ".material", "Reference a material id declared under materials.");
                string? bufferId = read.OptionalText(flow, "buffer", flowPath);
                if (bufferId is not null)
                {
                    var buffer = buffers.FirstOrDefault(b => b.Id == bufferId);
                    if (buffer is null)
                        read.Add("design.operation.unknown_buffer", flowPath + ".buffer", "Reference a buffer id declared under buffers, or leave buffer out for an unlimited source or sink.");
                    else if (material.Length > 0 && buffer.Material != material)
                        read.Add("design.operation.buffer_material_mismatch", flowPath + ".buffer", "The buffer holds a different material. Use a buffer of this material.");
                    else if (assetId.Length > 0 && !(consumes ? buffer.To : buffer.From).Contains(assetId))
                        read.Add("design.operation.buffer_not_connected", flowPath + ".buffer", consumes
                            ? "The operation's asset is not listed under this buffer's to. Add it there so the buffer can feed it."
                            : "The operation's asset is not listed under this buffer's from. Add it there so the asset can fill the buffer.");
                }
                return new DesignFlow(material, bufferId, read.Formula(flow, "quantity", flowPath));
            }
            var consumesList = read.List(item, "consumes", path, 0, 10, (f, p) => Flow(f, p, true), optional: true);
            var producesList = read.List(item, "produces", path, 0, 10, (f, p) => Flow(f, p, false), optional: true);
            if (consumesList.Count == 0 && producesList.Count == 0)
                read.Add("design.operation.no_material_flow", path, "An operation moves material: give it consumes, produces or both. Model an asset that moves no material with its states and signals only.");
            // Each mode has exactly one timing field; the others are mistakes the engine would ignore.
            var timing = new[] { ("duration", OperationMode.Batch), ("rate", OperationMode.Continuous), ("cycle", OperationMode.Discrete) };
            foreach (var (field, owner) in timing)
            {
                bool present = DesignReaders.Has(item, field);
                if (owner == mode && !present)
                    read.Add($"design.operation.{field}_required", $"{path}.{field}", $"A {DesignReaders.SnakeCase(mode.ToString())} operation needs {field} (a formula).");
                else if (owner != mode && present)
                    read.Add("design.operation.field_not_for_mode", $"{path}.{field}", $"{field} belongs to {DesignReaders.SnakeCase(owner.ToString())} operations. Remove it or change mode.");
            }
            if (mode != OperationMode.Batch && DesignReaders.Has(item, "phases"))
                read.Add("design.operation.field_not_for_mode", path + ".phases", "phases belong to batch operations. Remove them or change mode to batch.");
            var phases = mode == OperationMode.Batch ? read.List(item, "phases", path, 0, 12, (phase, phasePath) =>
            {
                read.Check(phase, phasePath, "id", "name", "duration");
                return new DesignPhase(read.Id(phase, "id", phasePath) ?? "", read.Text(phase, "name", phasePath) ?? "", read.Formula(phase, "duration", phasePath));
            }, optional: true) : [];
            read.Unique(phases.Select(p => p.Id), path + ".phases", "phase id");
            string? lotPrefix = read.OptionalText(item, "lotPrefix", path);
            if (lotPrefix is not null && !LotPrefix().IsMatch(lotPrefix))
                read.Add("design.operation.invalid_lot_prefix", path + ".lotPrefix", "Use 1–8 upper-case letters, digits or hyphens starting with a letter, for example H or SLB-.");
            string? recipeFrom = read.OptionalText(item, "recipeFrom", path);
            if (recipeFrom is not null && tables.Domain.All(t => t.Name != recipeFrom))
                read.Add("design.operation.unknown_table", path + ".recipeFrom", "Reference a domain table declared under tables.domain.");
            if (mode != OperationMode.Continuous && DesignReaders.Has(item, "lotSize"))
                read.Add("design.operation.field_not_for_mode", path + ".lotSize", "lotSize belongs to continuous operations (a batch or cycle is one lot). Remove it or change mode to continuous.");
            if (DesignReaders.Has(item, "lotSize") && producesList.Count == 0)
                read.Add("design.operation.lot_size_without_output", path + ".lotSize", "lotSize counts the first produced material; give the operation a produces flow or remove lotSize.");
            var orders = OrderIntake(item, path, asset, runsIn);
            return new DesignOperation(read.Id(item, "id", path) ?? "", assetId, mode, runsIn, consumesList, producesList,
                mode == OperationMode.Batch ? read.OptionalFormula(item, "duration", path) : null,
                mode == OperationMode.Continuous ? read.OptionalFormula(item, "rate", path) : null,
                mode == OperationMode.Discrete ? read.OptionalFormula(item, "cycle", path) : null,
                phases, lotPrefix, recipeFrom)
            {
                LotSize = mode == OperationMode.Continuous ? read.OptionalFormula(item, "lotSize", path) : null,
                Orders = orders
            };
        }, optional: true);
        read.Unique(operations.Select(o => o.Id), "$.operations", "operation id");
        return operations;
    }

    /// <summary>
    /// The optional <c>orders</c> section of an operation: <c>{ demand, changeover? }</c>,
    /// changeover <c>{ on?, state, duration }</c>. The demand id is checked against the
    /// demand section in <see cref="CheckOperationOrders"/>, which is read later.
    /// </summary>
    private DesignOrderIntake? OrderIntake(JsonElement item, string path, DesignAsset? asset, IReadOnlyList<string> runsIn)
    {
        if (!DesignReaders.Has(item, "orders")) return null;
        if (read.Object(item, "orders", path, "design.operation.invalid_orders", "Give orders as an object: { \"demand\": \"<orders demand id>\", \"changeover\": { \"on\": \"grade\", \"state\": \"<setup state>\", \"duration\": \"20m\" } }.") is not { } orders)
            return null;
        string ordersPath = path + ".orders";
        read.Check(orders, ordersPath, "demand", "changeover");
        string demand = read.Text(orders, "demand", ordersPath) ?? "";
        DesignChangeover? changeover = null;
        if (DesignReaders.Has(orders, "changeover") &&
            read.Object(orders, "changeover", ordersPath, "design.operation.invalid_orders", "Give changeover as an object: { \"on\": \"grade\", \"state\": \"<setup state>\", \"duration\": \"20m\" }.") is { } setup)
        {
            string setupPath = ordersPath + ".changeover";
            read.Check(setup, setupPath, "on", "state", "duration");
            string state = read.Text(setup, "state", setupPath) ?? "";
            if (asset is not null && state.Length > 0 && asset.States.All(s => s.Id != state))
                read.Add("design.operation.unknown_state", setupPath + ".state", "Reference a state id of the operation's asset (usually one of category setup).");
            else if (runsIn.Contains(state))
                read.Add("design.operation.changeover_state_runs_in", setupPath + ".state", "The changeover state must not be one the operation runs in; use a separate setup state.");
            changeover = new DesignChangeover(read.OptionalText(setup, "on", setupPath), state, read.Formula(setup, "duration", setupPath));
        }
        return new DesignOrderIntake(demand, changeover);
    }

    /// <summary>
    /// An operation's orders must come from an <c>orders</c> generator of a material the
    /// operation produces, and a changeover's <c>on</c> must be one of the generator's fields.
    /// </summary>
    private void CheckOperationOrders(IReadOnlyList<DesignOperation> operations, IReadOnlyList<DesignDemand> demand)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i].Orders is not { } orders) continue;
            string path = $"$.operations[{i}].orders";
            var generator = demand.FirstOrDefault(d => d.Id == orders.Demand);
            if (generator is null)
            {
                if (orders.Demand.Length > 0)
                    read.Add("design.operation.unknown_demand", path + ".demand", "Reference a demand id declared under demand (of kind orders).");
                continue;
            }
            if (generator.Kind != DemandKind.Orders)
                read.Add("design.operation.demand_not_orders", path + ".demand", "Only an orders generator feeds operations. Use a demand of kind orders, or leave orders out (dispatch and profile generators are read with latest()).");
            else if (operations[i].Produces.All(p => p.Material != generator.Material))
                read.Add("design.operation.order_material_not_produced", path + ".demand", $"The operation does not produce the ordered material ({generator.Material}). Take the orders on the operation that makes it.");
            if (orders.Changeover?.On is { } on && !generator.Fields.ContainsKey(on))
                read.Add("design.operation.unknown_changeover_field", path + ".changeover.on",
                    $"Use one of the generator's fields ({string.Join(", ", generator.Fields.Keys)}), or leave on out to change over when the ordered material changes.");
        }
    }

    private IReadOnlyList<DesignDemand> Demand(JsonElement root, IReadOnlyList<DesignMaterial> materials, DesignTables tables)
    {
        var demand = read.List(root, "demand", "$", 0, 20, (item, path) =>
        {
            read.Check(item, path, "id", "kind", "table", "every", "quantity", "material", "due", "fields");
            var kind = read.Enum<DemandKind>(item, "kind", path, "design.demand.invalid_kind");
            string table = read.Text(item, "table", path) ?? "";
            var columns = ColumnsOf(tables, table);
            if (table.Length > 0 && columns is null)
                read.Add("design.demand.unknown_table", path + ".table", "Reference a domain table declared under tables.domain or a core table.");
            var every = read.Duration(item, "every", path, TimeSpan.FromMinutes(1), TimeSpan.FromDays(30), "design.demand.invalid_every");
            string? material = read.OptionalText(item, "material", path);
            if (material is not null && materials.All(m => m.Id != material))
                read.Add("design.demand.unknown_material", path + ".material", "Reference a material id declared under materials, or leave material out.");
            if (material is null && kind == DemandKind.Orders)
                read.Add("design.demand.material_required", path + ".material", "Orders are for a material; name the material ordered.");
            var fields = DesignReaders.Has(item, "fields") ? read.FormulaMap(item, "fields", path, 0, DesignLoader.MaximumColumns) : [];
            if (columns is not null && fields.Keys.Any(c => !columns.Contains(c)))
                read.Add("design.demand.unknown_column", path + ".fields", "Every key of fields must be a column of the demand's table (standard columns are set by the engine).");
            return new DesignDemand(read.Id(item, "id", path) ?? "", kind, table, every, read.Formula(item, "quantity", path), material,
                read.OptionalFormula(item, "due", path), fields);
        }, optional: true);
        read.Unique(demand.Select(d => d.Id), "$.demand", "demand id");
        return demand;
    }

    private DesignPeople People(JsonElement root)
    {
        if (read.Object(root, "people", "$", "design.people.required", "Supply people with shifts, roles, skills and people.") is not { } section)
            return new([], [], [], []);
        const string path = "$.people";
        read.Check(section, path, "shifts", "roles", "people", "skills");
        var shifts = read.List(section, "shifts", path, 1, 4, (item, itemPath) =>
        {
            read.Check(item, itemPath, "id", "name", "startHour", "hours");
            return new DesignShift(read.Id(item, "id", itemPath) ?? "", read.Text(item, "name", itemPath) ?? "",
                read.Integer(item, "startHour", itemPath, 0, 23), read.Integer(item, "hours", itemPath, 1, 24));
        });
        read.Unique(shifts.Select(s => s.Id), path + ".shifts", "shift id");
        // Shifts must tile the day exactly once so "who is on shift" always has one answer.
        var covered = new int[24];
        foreach (var shift in shifts)
            for (int h = 0; h < shift.Hours; h++) covered[(shift.StartHour + h) % 24]++;
        if (shifts.Count > 0 && covered.Any(c => c != 1))
            read.Add("design.people.shift_coverage", path + ".shifts", "Shifts must cover all 24 UTC hours exactly once, for example startHour 12 and hours 12 plus startHour 0 and hours 12.");
        var roles = read.List(section, "roles", path, 1, 12, (item, itemPath) =>
        {
            read.Check(item, itemPath, "id", "name");
            return new DesignRole(read.Id(item, "id", itemPath) ?? "", read.Text(item, "name", itemPath) ?? "");
        });
        read.Unique(roles.Select(r => r.Id), path + ".roles", "role id");
        var skills = read.List(section, "skills", path, 1, 30, (item, itemPath) =>
        {
            read.Check(item, itemPath, "id", "name");
            return new DesignSkill(read.Id(item, "id", itemPath) ?? "", read.Text(item, "name", itemPath) ?? "");
        });
        read.Unique(skills.Select(s => s.Id), path + ".skills", "skill id");
        var people = read.List(section, "people", path, 1, 40, (item, itemPath) =>
        {
            read.Check(item, itemPath, "id", "name", "role", "shift", "skills");
            string role = read.Text(item, "role", itemPath) ?? "", shift = read.Text(item, "shift", itemPath) ?? "";
            if (role.Length > 0 && roles.All(r => r.Id != role))
                read.Add("design.person.unknown_role", itemPath + ".role", "Reference a role id declared under people.roles.");
            if (shift.Length > 0 && shifts.All(s => s.Id != shift))
                read.Add("design.person.unknown_shift", itemPath + ".shift", "Reference a shift id declared under people.shifts.");
            var personSkills = read.Strings(item, "skills", itemPath, 0, 10);
            for (int j = 0; j < personSkills.Count; j++)
                if (personSkills[j].Length > 0 && skills.All(s => s.Id != personSkills[j]))
                    read.Add("design.person.unknown_skill", $"{itemPath}.skills[{j}]", "Reference a skill id declared under people.skills.");
            return new DesignPerson(read.Id(item, "id", itemPath) ?? "", read.Text(item, "name", itemPath) ?? "", role, shift, personSkills);
        });
        read.Unique(people.Select(p => p.Id), path + ".people", "person id");
        return new(shifts, roles, people, skills);
    }

    private IReadOnlyList<DesignFailure> Failures(JsonElement root, IReadOnlyList<DesignAsset> assets, DesignPeople people, IReadOnlyList<DesignSignal> signals)
    {
        var failures = read.List(root, "failures", "$", 0, 60, (item, path) =>
        {
            read.Check(item, path, "id", "asset", "name", "mtbf", "mttr", "skill", "detection", "symptoms", "category");
            string asset = read.Text(item, "asset", path) ?? "";
            if (asset.Length > 0 && assets.All(a => a.Id != asset))
                read.Add("design.failure.unknown_asset", path + ".asset", "Reference an asset id declared under assets.");
            string skill = read.Text(item, "skill", path) ?? "";
            if (skill.Length > 0 && people.Skills.All(s => s.Id != skill))
                read.Add("design.failure.unknown_skill", path + ".skill", "Reference a skill id declared under people.skills.");
            else if (skill.Length > 0 && people.People.All(p => !p.Skills.Contains(skill)))
                read.Add("design.failure.unstaffed_skill", path + ".skill", "No person has this skill, so the repair could never start. Give the skill to someone under people.people.");
            string category = read.Text(item, "category", path) ?? "";
            if (category.Length > 0 && category != "unplanned")
                read.Add("design.failure.invalid_category", path + ".category", "Use \"unplanned\". Planned work is scheduled through maintenance.preventive, demand or rules, not failures.");
            var symptoms = read.List(item, "symptoms", path, 0, 6, (symptom, symptomPath) =>
            {
                read.Check(symptom, symptomPath, "signal", "change", "leadHours");
                string signal = read.Text(symptom, "signal", symptomPath) ?? "";
                if (signal.Length > 0 && signals.All(s => s.Tag != signal))
                    read.Add("design.failure.unknown_signal", symptomPath + ".signal", "Reference a tag declared under signals.");
                return new DesignSymptom(signal, read.Formula(symptom, "change", symptomPath), read.Number(symptom, "leadHours", symptomPath, 0.1, 720));
            }, optional: true);
            return new DesignFailure(read.Id(item, "id", path) ?? "", asset, read.Text(item, "name", path) ?? "",
                read.Number(item, "mtbf", path, 0.5, 100_000), read.Formula(item, "mttr", path), skill,
                read.Integer(item, "detection", path, 0, 1440), symptoms, category);
        }, optional: true);
        read.Unique(failures.Select(f => f.Id), "$.failures", "failure id");
        return failures;
    }

    /// <summary>
    /// The optional maintenance section: preventive work an asset gets on a fixed
    /// calendar. Each plan names its asset, the skill the work needs (someone must have
    /// it) and, optionally, the maintenance or down state the asset is held in meanwhile.
    /// </summary>
    private DesignMaintenance Maintenance(JsonElement root, IReadOnlyList<DesignAsset> assets, DesignPeople people)
    {
        if (!DesignReaders.Has(root, "maintenance")) return DesignMaintenance.None;
        if (read.Object(root, "maintenance", "$", "design.object_required", "Supply maintenance as an object with a preventive list, or leave it out.") is not { } section)
            return DesignMaintenance.None;
        const string sectionPath = "$.maintenance";
        read.Check(section, sectionPath, "preventive");
        var preventive = read.List(section, "preventive", sectionPath, 0, 60, (item, path) =>
        {
            read.Check(item, path, "id", "asset", "name", "every", "startHour", "duration", "skill", "state");
            string asset = read.Text(item, "asset", path) ?? "";
            var owner = assets.FirstOrDefault(a => a.Id == asset);
            if (asset.Length > 0 && owner is null)
                read.Add("design.maintenance.unknown_asset", path + ".asset", "Reference an asset id declared under assets.");
            string skill = read.Text(item, "skill", path) ?? "";
            if (skill.Length > 0 && people.Skills.All(s => s.Id != skill))
                read.Add("design.maintenance.unknown_skill", path + ".skill", "Reference a skill id declared under people.skills.");
            else if (skill.Length > 0 && people.People.All(p => !p.Skills.Contains(skill)))
                read.Add("design.maintenance.unstaffed_skill", path + ".skill", "No person has this skill, so the work could never start. Give the skill to someone under people.people.");
            string? state = read.OptionalText(item, "state", path);
            if (state is not null && owner is not null)
            {
                var declared = owner.States.FirstOrDefault(s => s.Id == state);
                if (declared is null)
                    read.Add("design.maintenance.unknown_state", path + ".state", "Reference one of the asset's state ids, or leave state out to use its first maintenance state.");
                else if (declared.Category is not (StateCategory.Maintenance or StateCategory.Down))
                    read.Add("design.maintenance.invalid_state", path + ".state", "Use a state with category maintenance or down: the asset is out of service while the work is done.");
            }
            return new DesignPreventive(read.Id(item, "id", path) ?? "", asset, read.Text(item, "name", path) ?? "",
                read.Duration(item, "every", path, TimeSpan.FromHours(4), TimeSpan.FromDays(90), "design.maintenance.invalid_every"),
                read.Integer(item, "startHour", path, 0, 23), read.Formula(item, "duration", path), skill, state);
        }, optional: true);
        read.Unique(preventive.Select(p => p.Id), sectionPath + ".preventive", "preventive plan id");
        return new DesignMaintenance(preventive);
    }

    /// <summary>The columns of a domain or core table, or null when no such table exists.</summary>
    private static HashSet<string>? ColumnsOf(DesignTables tables, string table)
    {
        if (tables.Domain.FirstOrDefault(t => t.Name == table) is { } domain) return domain.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        if (DesignCoreTables.All.FirstOrDefault(t => t.Name == table) is { } core) return core.Columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return null;
    }

    [GeneratedRegex("^[A-Z][A-Za-z0-9]{2,39}$", RegexOptions.CultureInvariant)] private static partial Regex SimulationName();
    [GeneratedRegex("^[A-Z][A-Za-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)] private static partial Regex AssetId();
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,39}$", RegexOptions.CultureInvariant)] private static partial Regex AttributeName();
    [GeneratedRegex("^[A-Z][A-Z0-9-]{0,7}$", RegexOptions.CultureInvariant)] private static partial Regex LotPrefix();
}
