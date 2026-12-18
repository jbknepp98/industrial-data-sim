using System.Text;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Design;

/// <summary>A column of a 3.0 plant's table as a connector sees it: the Postgres type, plus the design's unit and description.</summary>
public sealed record DesignSpecColumn(string Name, string Type, bool Nullable, string? Unit, string Description);

/// <summary>
/// A column that holds another table's key. <see cref="Source"/> says how it was found:
/// <c>core</c> (the fixed core-table relationships), <c>rule</c> (a rule sets the column
/// from an event field or a <c>latest()</c> of the other table's key) or <c>name</c> (the
/// column has the name of exactly one other table's key).
/// </summary>
public sealed record DesignSpecReference(string Column, string Table, string Source);

/// <summary>One physical table of a 3.0 plant: core or domain, its natural key, columns (standard columns last) and references.</summary>
public sealed record DesignSpecTable(string Name, string Purpose, bool Core, string Description, string Key,
    IReadOnlyList<DesignSpecColumn> Columns, IReadOnlyList<DesignSpecReference> References)
{
    /// <summary>The business columns (key first), without the standard columns.</summary>
    public IEnumerable<DesignSpecColumn> BusinessColumns => Columns.Where(c => !DesignCoreTables.StandardColumns.Contains(c.Name));

    /// <summary>Polling by watermark, the same contract as every 2.0 table.</summary>
    public string IncrementalQuery =>
        $"SELECT {string.Join(", ", BusinessColumns.Select(c => c.Name))}, row_version, modified_utc, is_deleted FROM {Name} WHERE row_version > @watermark ORDER BY row_version LIMIT 1000";

    /// <summary>One query topic per table: every live row.</summary>
    public string TopicQuery => $"SELECT {string.Join(", ", BusinessColumns.Select(c => c.Name))}, row_version, modified_utc FROM {Name} WHERE NOT is_deleted";
}

/// <summary>
/// A parameterized Postgres query that Connect publishes as a template topic and Atlas binds
/// a property to. <see cref="Placeholder"/> (for example <c>[AssetId]</c>) is the template's
/// one parameter, a string; <see cref="On"/> is the Atlas instance type it hangs from
/// (Asset, Area, Material, Person) or, for a record lookup by key, the table name.
/// </summary>
public sealed record DesignQueryProperty(string On, string Name, string Placeholder, string Sql)
{
    /// <summary>The Connect topic: <c>Simulation/On/Name/[Placeholder]</c>.</summary>
    public string Topic(string simulation) => $"{simulation}/{On}/{Name}/{Placeholder}";
}

/// <summary>
/// The hand-off documents of a 3.0 plant, built only from its design (no fixed purposes,
/// no industry words of its own): the tables a connector polls with their keys,
/// watermark and references; the Connect query topics (one per table) and template topics
/// (a record by its key for every domain table, and the asset, area, material and person
/// properties Atlas binds); and the Atlas starter (site, areas, assets by type, sensors
/// with units, materials, people). The 2.0 equivalent is <see cref="PlantConnectSpec"/>.
/// </summary>
public static partial class DesignConnectSpec
{
    /// <summary>The Postgres type of a design column type (also used by the runtime when it creates the tables).</summary>
    public static string PostgresType(ColumnType type) => type switch
    {
        ColumnType.Text => "text",
        ColumnType.Number => "numeric",
        ColumnType.Integer => "bigint",
        ColumnType.Boolean => "boolean",
        ColumnType.Timestamp => "timestamptz",
        _ => throw new ArgumentOutOfRangeException(nameof(type), "Unknown column type.")
    };

    /// <summary>
    /// The tables the runtime creates for a design, in creation order: the core tables, then
    /// the domain tables, each with its natural key first (not nullable). Purpose is the
    /// name without the plant's prefix, exactly as the engine's change log names it.
    /// </summary>
    public static IReadOnlyList<PlantTable> PlantTables(PlantDesign design)
    {
        var result = new List<PlantTable>();
        foreach (var core in DesignCoreTables.All)
            result.Add(new PlantTable(core.Name, core.Description, core.Columns
                .Select((c, i) => new PlantColumn(c.Name, PostgresType(c.Type), Nullable: i != 0)).ToList()));
        foreach (var domain in design.Tables.Domain)
        {
            var key = domain.Columns.First(c => c.Name == domain.Key);
            var columns = new List<PlantColumn> { new(key.Name, PostgresType(key.Type), Nullable: false) };
            columns.AddRange(domain.Columns.Where(c => c.Name != domain.Key).Select(c => new PlantColumn(c.Name, PostgresType(c.Type))));
            result.Add(new PlantTable(domain.Name, domain.Description, columns));
        }
        return result;
    }

    /// <summary>The core tables' references, by core table name (column → referenced core table).</summary>
    private static readonly (string Table, string Column, string References)[] CoreReferences =
    [
        ("asset_states", "asset_id", "assets"),
        ("downtime_events", "asset_id", "assets"),
        ("work_orders", "asset_id", "assets"), ("work_orders", "downtime_id", "downtime_events"), ("work_orders", "assigned_to", "people"),
        ("work_order_status", "work_order_id", "work_orders"), ("work_order_status", "changed_by", "people"),
        ("person_skills", "person_id", "people"), ("person_skills", "skill_id", "skills"),
        ("lots", "material_id", "materials"), ("lots", "asset_id", "assets"),
        ("lot_genealogy", "parent_lot_id", "lots"), ("lot_genealogy", "child_lot_id", "lots")
    ];

    /// <summary>Event fields whose value is another table's key: a rule column set to exactly this field references that core table.</summary>
    private static readonly Dictionary<string, string> EventKeyFields = new(StringComparer.Ordinal)
    {
        ["event.asset"] = "assets", ["event.downtime"] = "downtime_events", ["event.workOrder"] = "work_orders",
        ["event.lot"] = "lots", ["event.inputLot"] = "lots"
    };

    /// <summary>Every table of the plant (core then domain) with its columns and references.</summary>
    public static IReadOnlyList<DesignSpecTable> Tables(PlantDesign design)
    {
        var domainByName = design.Tables.Domain.ToDictionary(t => t.Name, StringComparer.Ordinal);
        // Key column name → the tables keyed by it (a name shared by two tables is ambiguous).
        var keyOwners = DesignCoreTables.All.Select(t => (t.Name, t.Key)).Concat(design.Tables.Domain.Select(t => (t.Name, t.Key)))
            .GroupBy(p => p.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(p => p.Name).ToList(), StringComparer.Ordinal);
        var result = new List<DesignSpecTable>();
        foreach (var table in PlantTables(design))
        {
            bool core = DesignCoreTables.Names.Contains(table.Purpose);
            var coreTable = core ? DesignCoreTables.All.First(t => t.Name == table.Purpose) : null;
            var domain = core ? null : domainByName[table.Purpose];
            var columns = table.Columns.Select(c =>
            {
                var designColumn = domain?.Columns.First(d => d.Name == c.Name);
                string description = designColumn?.Description ?? coreTable!.Columns.First(d => d.Name == c.Name).Description;
                return new DesignSpecColumn(c.Name, c.Type, c.Nullable, designColumn?.Unit, description);
            }).Concat(PlantSchema.StandardColumns.Select(c => new DesignSpecColumn(c.Name, c.Type, c.Nullable, null, StandardDescription(c.Name)))).ToList();

            var references = new List<DesignSpecReference>();
            if (core)
                references.AddRange(CoreReferences.Where(r => r.Table == table.Purpose).Select(r => new DesignSpecReference(r.Column, design.TablePrefix + r.References, "core")));
            else
                foreach (var column in table.Columns.Skip(1))
                    if (DomainReference(design, table.Purpose, column.Name, keyOwners) is { } found)
                        references.Add(new DesignSpecReference(column.Name, design.TablePrefix + found.Table, found.Source));
            string description = core && design.Tables.CoreRename.TryGetValue(table.Purpose, out var display) ? $"{display}: {table.Description}" : table.Description;
            result.Add(new DesignSpecTable(design.TablePrefix + table.Purpose, table.Purpose, core, description, table.Key, columns, references));
        }
        return result;
    }

    private static string StandardDescription(string column) => column switch
    {
        "row_version" => "Watermark: strictly increasing across inserts and updates of every simulation table",
        "modified_utc" => "Simulated time of the last change (display only, not a watermark)",
        "is_deleted" => "Soft-delete flag (the simulator never deletes rows)",
        _ => "When the row was soft-deleted, or null"
    };

    /// <summary>
    /// The table a domain column references, if any, in this order: a rule sets the column
    /// to <c>latest('table', 'key', ...)</c> of another table's key; the column has the key
    /// name of exactly one other table (<c>heat_id</c> → heats); a rule sets it to exactly
    /// an event field that carries a core key (<c>event.asset</c>, <c>event.lot</c>, ...).
    /// </summary>
    private static (string Table, string Source)? DomainReference(PlantDesign design, string table, string column, Dictionary<string, List<string>> keyOwners)
    {
        var formulas = design.Rules.Where(r => r.Table == table && r.Set.ContainsKey(column)).Select(r => r.Set[column].Text.Trim()).ToList();
        // 1. latest('other', 'its_key', …): the row the rule looked up.
        foreach (var text in formulas)
        {
            var latest = LatestKey().Match(text);
            if (latest.Success && latest.Groups["table"].Value != table && keyOwners.TryGetValue(latest.Groups["column"].Value, out var owners) && owners.Contains(latest.Groups["table"].Value))
                return (latest.Groups["table"].Value, "rule");
        }
        // 2. The key name of exactly one other table (heat_id → heats). It wins over an event
        //    field: a heat's id is also its lot id (event.lot), but the heats table is what it names.
        if (keyOwners.TryGetValue(column, out var named) && named.Count == 1 && named[0] != table) return (named[0], "name");
        // 3. An event field that carries a core key (furnace_id set from event.asset → assets).
        foreach (var text in formulas)
            if (EventKeyFields.TryGetValue(text, out var coreTable)) return (coreTable, "rule");
        return null;
    }

    [GeneratedRegex(@"^latest\(\s*['""](?<table>[A-Za-z0-9_]+)['""]\s*,\s*['""](?<column>[A-Za-z0-9_]+)['""]")]
    private static partial Regex LatestKey();

    /// <summary>"heat_id" → "HeatId": a placeholder or property name from a snake_case name.</summary>
    public static string Pascal(string snake) =>
        string.Concat(snake.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    /// <summary>
    /// The template topics for record lookups: one per domain table, its row by its key
    /// (<c>Simulation/heats/Record/[HeatId]</c>).
    /// </summary>
    public static IReadOnlyList<DesignQueryProperty> KeyTemplates(PlantDesign design) =>
        Tables(design).Where(t => !t.Core).Select(t => new DesignQueryProperty(t.Purpose, "Record", $"[{Pascal(t.Key)}]",
            $"SELECT {string.Join(", ", t.BusinessColumns.Select(c => c.Name))} FROM {t.Name} WHERE {t.Key} = [{Pascal(t.Key)}] AND NOT is_deleted")).ToList();

    /// <summary>
    /// The properties Atlas binds on its instances: an asset's open work orders, downtime and
    /// state history, and its rows in every domain table that references assets; an area's
    /// downtime; a material's lots; a person's assigned work orders.
    /// </summary>
    public static IReadOnlyList<DesignQueryProperty> AtlasProperties(PlantDesign design)
    {
        string T(string name) => design.TablePrefix + name;
        var list = new List<DesignQueryProperty>
        {
            new("Asset", "OpenWorkOrders", "[AssetId]", $"SELECT work_order_id, kind, priority, status, created_utc, assigned_to, description FROM {T("work_orders")} WHERE asset_id = [AssetId] AND status NOT IN ('completed', 'cancelled') AND NOT is_deleted ORDER BY created_utc"),
            new("Asset", "DowntimeEvents", "[AssetId]", $"SELECT downtime_id, category, reason, failure_id, start_utc, end_utc, duration_minutes FROM {T("downtime_events")} WHERE asset_id = [AssetId] AND NOT is_deleted ORDER BY start_utc DESC LIMIT 50"),
            new("Asset", "StateHistory", "[AssetId]", $"SELECT state_id, category, start_utc, end_utc, duration_minutes, reason FROM {T("asset_states")} WHERE asset_id = [AssetId] AND NOT is_deleted ORDER BY start_utc DESC LIMIT 100"),
            new("Area", "DowntimeEvents", "[AreaId]", $"SELECT downtime_id, asset_id, category, reason, start_utc, end_utc, duration_minutes FROM {T("downtime_events")} WHERE area_id = [AreaId] AND NOT is_deleted ORDER BY start_utc DESC LIMIT 50")
        };
        foreach (var table in Tables(design).Where(t => !t.Core))
        {
            var byAsset = table.References.FirstOrDefault(r => r.Table == T("assets"));
            if (byAsset is null) continue;
            string order = table.BusinessColumns.FirstOrDefault(c => c.Type == "timestamptz")?.Name ?? "row_version";
            list.Add(new("Asset", Pascal(table.Purpose), "[AssetId]",
                $"SELECT {string.Join(", ", table.BusinessColumns.Select(c => c.Name))} FROM {table.Name} WHERE {byAsset.Column} = [AssetId] AND NOT is_deleted ORDER BY {order} DESC LIMIT 50"));
        }
        if (design.Materials.Count > 0)
            list.Add(new("Material", "Lots", "[MaterialId]", $"SELECT lot_id, operation_id, asset_id, quantity, unit, created_utc, completed_utc, status FROM {T("lots")} WHERE material_id = [MaterialId] AND NOT is_deleted ORDER BY created_utc DESC LIMIT 50"));
        list.Add(new("Person", "AssignedWorkOrders", "[PersonId]", $"SELECT work_order_id, asset_id, kind, priority, status, created_utc FROM {T("work_orders")} WHERE assigned_to = [PersonId] AND status NOT IN ('completed', 'cancelled') AND NOT is_deleted ORDER BY created_utc"));
        return list;
    }

    /// <summary>A sensor's parent in the Atlas starter: its asset, else the site.</summary>
    public static string SensorParent(PlantDesign design, DesignSignal signal) => signal.Asset ?? design.Simulation;

    /// <summary>
    /// The spec as JSON (the downloadable connect-spec and the Atlas starter).
    /// <paramref name="readerSecretHint"/> says where the reader password is kept
    /// (<see cref="ReaderSecretHint"/>; null: its neutral default).
    /// </summary>
    public static object Json(PlantDesign design, string? dataset, string? readerSecretHint = null)
    {
        var tables = Tables(design);
        return new
        {
            simulation = design.Simulation,
            engine = "design",
            dataset = string.IsNullOrWhiteSpace(dataset) ? design.Simulation : dataset,
            database = new
            {
                host = "flow-data-sim-pg", port = 5432, database = "flow_data_sim", user = "flowsim_reader",
                password = ReaderSecretHint.JsonEntry(readerSecretHint)
            },
            watermark = "row_version (bigint, strictly increasing across inserts and updates of every simulation table)",
            tables = tables.Select(t => new
            {
                name = t.Name, purpose = t.Purpose, core = t.Core, description = t.Description, key = t.Key,
                columns = t.Columns.Select(c => new { name = c.Name, type = c.Type, nullable = c.Nullable, unit = c.Unit, description = c.Description }),
                references = t.References.Select(r => new { column = r.Column, table = r.Table, source = r.Source }),
                incrementalQuery = t.IncrementalQuery
            }),
            templates = KeyTemplates(design).Select(p => new { table = p.On, topic = p.Topic(design.Simulation), query = p.Sql }),
            atlas = AtlasStarter(design)
        };
    }

    private static object AtlasStarter(PlantDesign design)
    {
        var areaNames = design.Areas.ToDictionary(a => a.Id, a => a.Name, StringComparer.Ordinal);
        return new
        {
            note = "Starter for Atlas modeling: instances for the site, areas, assets and sensors; records as query-backed properties. Not a compiled Atlas payload.",
            instances = new object[] { new { type = "Site", id = design.Simulation, name = design.Site.Name, industry = design.Site.Industry } }
                .Concat(design.Areas.Select(a => (object)new { type = "Area", id = a.Id, name = a.Name, process = a.Process.ToString().ToLowerInvariant(), parent = design.Simulation }))
                .Concat(design.Assets.Select(a => (object)new { type = "Asset", id = a.Id, name = a.Name, assetType = a.Type, parent = a.Parent ?? a.Area }))
                .Concat(design.Signals.Select(s => (object)new
                {
                    type = "Sensor", id = s.Tag, name = s.Name, unit = s.Unit, valueType = s.Type.ToString().ToLowerInvariant(),
                    parent = SensorParent(design, s), historianTag = s.Tag
                }))
                .Concat(design.Materials.Select(m => (object)new { type = "Material", id = m.Id, name = m.Name, unit = m.Unit }))
                .Concat(design.People.People.Select(p => (object)new { type = "Person", id = p.Id, name = p.Name, role = p.Role, shift = p.Shift, skills = p.Skills })),
            queryProperties = AtlasProperties(design).Select(p => new { on = p.On, name = p.Name, topic = p.Topic(design.Simulation), query = p.Sql }),
            areas = areaNames
        };
    }

    /// <summary>The spec as Markdown, for people: settings, polling rules, every table with its columns, references and query.</summary>
    public static string Markdown(PlantDesign design, string? readerSecretHint = null)
    {
        var tables = Tables(design);
        var text = new StringBuilder();
        text.AppendLine($"# {design.Simulation}: Connect mapping spec").AppendLine();
        text.AppendLine($"Read-only Postgres source for Timebase Connect, generated from the plant design ({design.Site.Name}, {design.Site.Industry}).").AppendLine();
        text.AppendLine("| Setting | Value |").AppendLine("| --- | --- |");
        text.AppendLine("| Host | `flow-data-sim-pg` (Timebase Docker network) |");
        text.AppendLine("| Database | `flow_data_sim` |");
        text.AppendLine("| User | `flowsim_reader` (read-only) |");
        text.AppendLine(ReaderSecretHint.MarkdownRow(readerSecretHint));
        text.AppendLine($"| Tables | {tables.Count} ({tables.Count(t => t.Core)} core, {tables.Count(t => !t.Core)} designed for this plant), all named `{design.TablePrefix}<name>` |").AppendLine();
        text.AppendLine("## Polling rules").AppendLine();
        text.AppendLine("- **Watermark:** `row_version` is a bigint from one shared sequence, stamped on every insert and update. Poll `WHERE row_version > @watermark ORDER BY row_version`.");
        text.AppendLine("- **Keys:** each table's natural key (first column) is its primary key. Updates change the row in place, so map by key.");
        text.AppendLine("- **`modified_utc`** is the simulated change time, for display only.");
        text.AppendLine("- **Soft deletes:** `is_deleted` and `deleted_utc` exist for the connector contract. The simulator never deletes rows.").AppendLine();
        foreach (var table in tables)
        {
            text.AppendLine($"## `{table.Name}`{(table.Core ? " (core)" : "")}").AppendLine();
            text.AppendLine($"{table.Description}. Key: `{table.Key}`.").AppendLine();
            text.AppendLine("| Column | Type | Unit | Description |").AppendLine("| --- | --- | --- | --- |");
            foreach (var column in table.Columns)
                text.AppendLine($"| `{column.Name}` | {column.Type}{(column.Nullable ? "" : ", not null")} | {column.Unit ?? ""} | {column.Description} |");
            if (table.References.Count > 0)
                text.AppendLine().AppendLine("References: " + string.Join(", ", table.References.Select(r => $"`{r.Column}` → `{r.Table}`")));
            text.AppendLine().AppendLine("```sql").AppendLine(table.IncrementalQuery).AppendLine("```").AppendLine();
        }
        return text.ToString();
    }
}
