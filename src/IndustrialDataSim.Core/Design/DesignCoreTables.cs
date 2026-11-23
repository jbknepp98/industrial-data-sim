namespace IndustrialDataSim.Core.Design;

/// <summary>A column of a core table. The first column of each table is its natural key.</summary>
public sealed record CoreColumn(string Name, ColumnType Type, string Description);

/// <summary>A core table: same shape in every 3.0 plant, written only by the engine.</summary>
public sealed record CoreTable(string Name, string Description, IReadOnlyList<CoreColumn> Columns)
{
    /// <summary>The natural single-column key (the first column).</summary>
    public string Key => Columns[0].Name;
}

/// <summary>
/// The shared core tables every 3.0 plant has (owner decision, November 23, 2026),
/// plus the names a design may not use for its own tables and columns.
/// Names are industry-neutral: an asset may be a furnace, a CRAH unit or a bioreactor,
/// and a material may be steel, chilled water or a cell-culture harvest.
/// The physical table name is the plant's prefix plus the name, for example
/// "steelworks_work_orders". The engine adds <see cref="StandardColumns"/> to every table.
/// </summary>
public static class DesignCoreTables
{
    private static CoreColumn Text(string name, string description) => new(name, ColumnType.Text, description);
    private static CoreColumn Number(string name, string description) => new(name, ColumnType.Number, description);
    private static CoreColumn Time(string name, string description) => new(name, ColumnType.Timestamp, description);

    /// <summary>The core tables in creation order.</summary>
    public static readonly IReadOnlyList<CoreTable> All =
    [
        new("assets", "Every asset of the design, with its area and parent", [
            Text("asset_id", "Asset id from the design"), Text("area_id", "Area id"), Text("area_name", "Area display name"),
            Text("name", "Asset display name"), Text("asset_type", "Free-text type, for example electric_arc_furnace"),
            Text("parent_asset_id", "Parent asset id, or null")]),
        new("asset_states", "One row per state an asset was in", [
            Text("state_change_id", "Unique id of this state period"), Text("asset_id", "Asset id"), Text("state_id", "State id from the asset's state machine"),
            Text("category", "running, idle, starved, blocked, setup, down, maintenance, standby or offline"),
            Time("start_utc", "When the asset entered the state"), Time("end_utc", "When it left, or null while current"),
            Number("duration_minutes", "Minutes in the state, or null while current"), Text("reason", "Why the state changed (failure id, transition, story)")]),
        new("downtime_events", "Planned and unplanned downtime of an asset", [
            Text("downtime_id", "Unique downtime id"), Text("asset_id", "Asset id"), Text("area_id", "Area id"),
            Text("category", "unplanned or planned"), Text("reason", "Failure name or planned reason"), Text("failure_id", "Failure mode id, or null"),
            Time("start_utc", "When the asset stopped"), Time("detected_utc", "When the stop was detected"),
            Time("end_utc", "When the asset returned to service, or null while down"), Number("duration_minutes", "Minutes down, or null while down")]),
        new("work_orders", "Corrective, preventive and inspection work", [
            Text("work_order_id", "Unique work order id"), Text("asset_id", "Asset id"), Text("failure_id", "Failure mode id, or null"),
            Text("kind", "corrective, preventive or inspection"), Text("priority", "low, medium, high or critical"),
            Text("status", "Current status (see work_order_status)"), Time("created_utc", "When the work order was raised"),
            Text("assigned_to", "Person id, or null"), Time("started_utc", "When work started, or null"),
            Time("completed_utc", "When work finished, or null"), Text("downtime_id", "Downtime the work order answers, or null"),
            Text("description", "Short description")]),
        new("work_order_status", "Status history of every work order", [
            Text("status_id", "Unique status change id"), Text("work_order_id", "Work order id"),
            Text("status", "created, assigned, in_progress, waiting, completed or cancelled"), Time("changed_utc", "When the status changed"),
            Text("changed_by", "Person id, or null for the system"), Text("note", "Short note")]),
        new("people", "People on the site", [
            Text("person_id", "Person id"), Text("name", "Display name"), Text("role", "Role id"), Text("shift", "Shift id")]),
        new("skills", "Skills work can need", [Text("skill_id", "Skill id"), Text("name", "Display name")]),
        new("person_skills", "Which person has which skill", [
            Text("person_skill_id", "person id + \"_\" + skill id"), Text("person_id", "Person id"), Text("skill_id", "Skill id")]),
        new("materials", "Materials that move between assets", [
            Text("material_id", "Material id"), Text("name", "Display name"), Text("unit", "Unit id")]),
        new("lots", "Identified quantities of material made by an operation", [
            Text("lot_id", "Lot id (lot prefix + sequence)"), Text("material_id", "Material id"), Text("operation_id", "Operation id"),
            Text("asset_id", "Asset that made the lot"), Number("quantity", "Quantity in the material's unit"), Text("unit", "Unit id"),
            Time("created_utc", "When the lot started"), Time("completed_utc", "When the lot finished, or null"),
            Text("status", "in_process, complete, on_hold, released or consumed")]),
        new("lot_genealogy", "Which lots were consumed to make which lot (filled from Phase 4)", [
            Text("genealogy_id", "parent lot id + \">\" + child lot id"), Text("parent_lot_id", "The consumed lot"),
            Text("child_lot_id", "The lot made from it"), Number("quantity", "Quantity of the parent used, in its unit"),
            Time("linked_utc", "When the parent was consumed")])
    ];

    /// <summary>Core table names (a domain table may not reuse one).</summary>
    public static readonly IReadOnlySet<string> Names = All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Columns the engine adds to every core and domain table; a design may not declare them.</summary>
    public static readonly IReadOnlyList<string> StandardColumns = ["row_version", "modified_utc", "is_deleted", "deleted_utc"];

    /// <summary>
    /// Words a table or column may not be named: SQL reserved words (Postgres and the
    /// SQL standard core) that would need quoting in every query a connector writes.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric", "authorization", "between", "binary", "both",
        "case", "cast", "check", "collate", "collation", "column", "concurrently", "constraint", "create", "cross", "current_catalog",
        "current_date", "current_role", "current_schema", "current_time", "current_timestamp", "current_user", "default",
        "deferrable", "delete", "desc", "distinct", "do", "drop", "else", "end", "except", "false", "fetch", "for", "foreign",
        "freeze", "from", "full", "grant", "group", "having", "ilike", "in", "index", "initially", "inner", "insert", "intersect",
        "into", "is", "isnull", "join", "lateral", "leading", "left", "like", "limit", "localtime", "localtimestamp", "natural",
        "not", "notnull", "null", "offset", "on", "only", "or", "order", "outer", "overlaps", "placing", "primary", "references",
        "returning", "right", "select", "session_user", "similar", "some", "symmetric", "system_user", "table", "tablesample",
        "then", "to", "trailing", "true", "union", "unique", "update", "user", "using", "values", "variadic", "verbose", "when",
        "where", "window", "with"
    };
}
