using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Runtime;
using Npgsql;

namespace IndustrialDataSim.Web;

/// <summary>
/// The plants this page built: approved from one of its interviews and still
/// registered in flow_data_sim. The Plants list, the interviewer's plant tools
/// and the plant browser all use this one rule, so they never disagree.
/// BluebirdBev and plants made by other tools are never included.
/// </summary>
internal static class PagePlants
{
    public static IReadOnlyList<PlantRegistration> List(WebServices services)
    {
        var owned = services.Interviews.ApprovedSimulations();
        return services.Plants.List().Where(r => owned.Contains(r.Simulation)).ToList();
    }

    public static PlantRegistration? Find(WebServices services, string simulation) =>
        services.Interviews.ApprovedSimulations().Contains(simulation) ? services.Plants.Registration(simulation) : null;

    /// <summary>The hosting status shown for a page-built plant, with the fallbacks the Plants list uses.</summary>
    public static PlantHostingStatus Status(WebServices services, PlantHostingService hosting, string simulation) =>
        hosting.Status(simulation) ?? (services.Plants.IsHostRunning(simulation)
            ? new PlantHostingStatus(HostingState.RunningElsewhere, DateTimeOffset.UtcNow, Message: "Another process is delivering this plant. This container does not touch it.")
            : new PlantHostingStatus(HostingState.Stopped, DateTimeOffset.UtcNow, Message: "Not running. Start it to continue where it left off."));
}

/// <summary>A browser request the page must correct; the endpoint answers with this status, code and message.</summary>
public sealed class BrowseRefusal(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// Read-only views of one page-built plant for the page's plant browser:
/// a summary from its model and registration, its own tables with row counts,
/// and pages of rows. Every query runs in a read-only transaction with a
/// 5-second timeout; table and column names come only from PlantSchema (2.0)
/// or the plant's design (3.0, PlantBrowser.Design.cs), and every value from
/// the browser is a parameter. Each view branches on the registry's engine
/// first, so a 2.0 plant is served by exactly the code it always was.
/// </summary>
public sealed partial class PlantBrowser(WebServices services, PlantHostingService hosting)
{
    public const int PageSize = 200;
    public const int MaxSearchLength = 100;
    /// <summary>Deepest offset served ((page − 1) × PageSize); deeper paging is refused, search narrows instead.</summary>
    public const int MaxOffset = 100_000;
    /// <summary>Longer text is cut and ends with "…".</summary>
    public const int MaxCellLength = 2_000;

    public static int MaxPage => MaxOffset / PageSize + 1;

    private static BrowseRefusal NotFound() =>
        new(404, "browse.not_found", "No plant with this name was built on this page. Pick one from the Plants list.");

    /// <summary>The registration of a plant this page built (either engine).</summary>
    private PlantRegistration Registration(string simulation) => PagePlants.Find(services, simulation) ?? throw NotFound();

    /// <summary>The registration and loaded 2.0 model of a plant this page built.</summary>
    public (PlantRegistration Registration, PlantModel Model) Find(string simulation) => Find(Registration(simulation));

    private static (PlantRegistration Registration, PlantModel Model) Find(PlantRegistration registration)
    {
        var loaded = PlantModelLoader.Load(registration.ModelJson, registration.AnchorUtc);
        if (!loaded.IsValid)
            throw new BrowseRefusal(409, "plant.stored_model_invalid", "The stored model no longer validates with this version of the simulator.");
        return (registration, loaded.Model!);
    }

    public object Summary(string simulation)
    {
        var found = Registration(simulation);
        if (found.Engine == PlantEngines.Design) return DesignSummary(found);
        var (registration, model) = Find(found);
        var entry = services.Registry.Find(simulation);
        string? dataset = entry?.Dataset ?? services.Dataset;
        var failureModes = model.Maintenance.FailureModes.ToDictionary(f => f.Code, StringComparer.Ordinal);
        string Base(string path) => $"/api/plants/{Uri.EscapeDataString(simulation)}/{path}";
        return new
        {
            simulation = model.Simulation,
            tablePrefix = model.TablePrefix,
            tagRoot = model.TagRoot,
            dataset,
            datasetCreated = entry?.DatasetCreated == true,
            window = new { startUtc = registration.StartUtc, anchorUtc = registration.AnchorUtc },
            delivery = new
            {
                appliedSequence = registration.AppliedSequence,
                tagCursorUtc = registration.TagCursorUtc,
                snapshotUtc = services.Plants.SnapshotUtc(simulation)
            },
            hosting = PagePlants.Status(services, hosting, simulation),
            lines = model.Lines.Select(l => new
            {
                id = l.Id, name = l.Name, kind = l.Kind,
                equipment = l.Equipment.Select(e => new { id = e.Id, name = e.Name, @class = e.Class })
            }),
            incidents = model.Incidents.Select(i =>
            {
                failureModes.TryGetValue(i.FailureMode, out var mode);
                return new { failureMode = i.FailureMode, atUtc = i.AtUtc, note = i.Note, shift = i.Shift, line = mode?.Line, equipment = mode?.Equipment };
            }),
            drifts = model.Drifts.Select(d => new { line = d.Line, recipe = d.Recipe, phase = d.Phase, cause = d.Cause, fromUtc = d.FromUtc, untilUtc = d.UntilUtc }),
            storylines = Storylines(simulation),
            audience = Audience(simulation),
            products = model.Skus.Select(k => new { code = k.Code, description = k.Description }),
            modules = new
            {
                quality = model.Quality is not null,
                shipping = model.Shipping is not null,
                certification = model.Maintenance.Certification is not null,
                batch = model.Lines.Any(l => l.Kind == "batch")
            },
            counts = new
            {
                tables = PlantSchema.TablesFor(model).Count,
                tags = new PlantSignals(new PlantRun(model, model.StartUtc, model.StartUtc, [], [], [])).Tags.Count
            },
            downloads = new
            {
                connectSpec = Base("connect-spec"),
                atlasStarter = Base("atlas-starter"),
                demoGuide = Base("demo-guide"),
                gagePrompts = Base("gage/prompts"),
                gageConnect = Base("gage/connect"),
                gageAtlas = Base("gage/atlas")
            }
        };
    }

    /// <summary>The interview's audience: the industry and what the plant makes, for the Summary's opening paragraph.</summary>
    private object? Audience(string simulation)
    {
        var interview = WebApp.FindInterview(services, simulation);
        if (interview?.NeedsJson is null || JsonNode.Parse(interview.NeedsJson)?["audience"] is not JsonObject audience) return null;
        return new { industry = audience["industry"]?.GetValue<string>(), product = audience["product"]?.GetValue<string>() };
    }

    private List<object> Storylines(string simulation)
    {
        var interview = WebApp.FindInterview(services, simulation);
        if (interview?.NeedsJson is null) return [];
        var needs = JsonNode.Parse(interview.NeedsJson) as JsonObject;
        var result = new List<object>();
        foreach (var id in (needs?["chosenStorylines"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>())
            if (services.Library.Storylines.Find(id) is { } storyline)
                result.Add(new { id = storyline.Id, title = storyline.Title, pitch = storyline.Pitch });
        return result;
    }

    /// <summary>Every table of the plant with its columns and row counts (one query).</summary>
    public IReadOnlyList<object> Tables(string simulation)
    {
        var found = Registration(simulation);
        if (found.Engine == PlantEngines.Design) return DesignTables(found);
        var (_, model) = Find(found);
        var tables = PlantSchema.TablesFor(model);
        // Identifiers come from PlantSchema; the index is a literal integer.
        string sql = string.Join(" UNION ALL ", tables.Select((t, i) =>
            $"SELECT {i} AS i, count(*) AS total, count(*) FILTER (WHERE is_deleted) AS deleted FROM {Quote(PlantSchema.PhysicalName(model, t.Purpose))}"));
        var (_, rows) = services.Plants.ReadOnlyQuery(sql, [], tables.Count);
        var counts = rows.ToDictionary(r => Convert.ToInt32(r[0]), r => (Total: Convert.ToInt64(r[1]), Deleted: Convert.ToInt64(r[2])));
        return tables.Select((t, i) => (object)new
        {
            name = PlantSchema.PhysicalName(model, t.Purpose),
            purpose = t.Purpose,
            description = t.Description,
            rows = counts.TryGetValue(i, out var c) ? c.Total : 0,
            deletedRows = counts.TryGetValue(i, out var d) ? d.Deleted : 0,
            columns = Columns(t).Select(col => new { name = col.Name, type = col.Type })
        }).ToList();
    }

    private static IEnumerable<PlantColumn> Columns(PlantTable table) => table.Columns.Concat(PlantSchema.StandardColumns);

    private static BrowseRefusal UnknownTable(string simulation, string table) =>
        new(404, "browse.unknown_table", $"{simulation} has no table named {table}, with or without its prefix. Pick one from its table list.");

    /// <summary>
    /// One page of a table's rows, newest first by default. <paramref name="table"/> is the
    /// physical name (with the plant's prefix) or the plain name without it; the answer always
    /// names the physical table. <paramref name="pageSize"/> (1 to <see cref="PageSize"/>) is
    /// smaller only for the MCP tool get_table_rows.
    /// </summary>
    public object Rows(string simulation, string table, string? sort, string? dir, string? q, bool deleted, int page, int pageSize = PageSize)
    {
        var found = Registration(simulation);
        List<PlantColumn> columns;
        if (found.Engine == PlantEngines.Design)
            (table, columns) = DesignColumns(found, table);
        else
        {
            var (_, model) = Find(found);
            var tables = PlantSchema.TablesFor(model);
            var plantTable = tables.FirstOrDefault(t => PlantSchema.PhysicalName(model, t.Purpose) == table)
                ?? tables.FirstOrDefault(t => t.Purpose == table)
                ?? throw UnknownTable(simulation, table);
            table = PlantSchema.PhysicalName(model, plantTable.Purpose);
            columns = Columns(plantTable).ToList();
        }

        string sortColumn = string.IsNullOrEmpty(sort) ? "row_version" : sort;
        if (columns.All(c => c.Name != sortColumn))
            throw new BrowseRefusal(400, "browse.bad_sort", $"Sort by one of the table's columns: {string.Join(", ", columns.Select(c => c.Name))}.");
        string direction = (dir ?? "desc").ToLowerInvariant();
        if (direction is not ("asc" or "desc"))
            throw new BrowseRefusal(400, "browse.bad_sort", "The sort direction is asc or desc.");

        string? search = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        if (search is { Length: > MaxSearchLength })
            throw new BrowseRefusal(400, "browse.bad_search", $"Search for at most {MaxSearchLength} characters.");
        if (pageSize is < 1 or > PageSize)
            throw new BrowseRefusal(400, "browse.bad_page_size", $"Ask for 1 to {PageSize} rows at a time.");
        if (page < 1 || (long)(page - 1) * pageSize > MaxOffset)
            throw new BrowseRefusal(400, "browse.bad_page", $"Pages run from 1 to {MaxPage}. Narrow the rows with the search box to reach older ones.");

        var where = new List<string>();
        if (!deleted) where.Add("NOT is_deleted");
        var textColumns = columns.Where(c => c.Type == "text").ToList();
        if (search is not null)
            where.Add(textColumns.Count == 0 ? "false" : "(" + string.Join(" OR ", textColumns.Select(c => $"{Quote(c.Name)} ILIKE @pattern ESCAPE '\\'")) + ")");
        string filter = where.Count == 0 ? "" : " WHERE " + string.Join(" AND ", where);
        string pattern = search is null ? "" : "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        List<NpgsqlParameter> Parameters(bool withOffset)
        {
            var list = new List<NpgsqlParameter>();
            if (search is not null) list.Add(new NpgsqlParameter("pattern", pattern));
            if (withOffset) list.Add(new NpgsqlParameter("offset", (page - 1) * pageSize));
            return list;
        }

        string from = Quote(table);
        string select = $"SELECT {string.Join(", ", columns.Select(c => Quote(c.Name)))} FROM {from}{filter} " +
                        $"ORDER BY {Quote(sortColumn)} {direction.ToUpperInvariant()} NULLS LAST, row_version DESC LIMIT {pageSize} OFFSET @offset";
        var (names, rows) = services.Plants.ReadOnlyQuery(select, Parameters(withOffset: true), pageSize);
        var (_, count) = services.Plants.ReadOnlyQuery($"SELECT count(*) FROM {from}{filter}", Parameters(withOffset: false), 1);

        return new
        {
            table,
            columns = names,
            rows = rows.Select(r => r.Select(Cell).ToArray()),
            page,
            pageSize,
            total = Convert.ToInt64(count[0][0]),
            sort = sortColumn,
            dir = direction,
            q = search,
            deleted
        };
    }

    public const int MaxTrendTags = 4;
    public static readonly TimeSpan MaxTrendSpan = TimeSpan.FromDays(31);

    private static IReadOnlyList<PlantTag> TagsOf(PlantModel model) =>
        new PlantSignals(new PlantRun(model, model.StartUtc, model.StartUtc, [], [], [])).Tags;

    /// <summary>The plant's tags grouped by line and machine, and the time range that has data.</summary>
    public object Series(string simulation)
    {
        var found = Registration(simulation);
        if (found.Engine == PlantEngines.Design) return DesignSeries(found);
        var (registration, model) = Find(found);
        var tags = TagsOf(model);
        object Tag(PlantTag t) => new { name = t.Name, measure = t.Measure, valueType = t.ValueType };
        return new
        {
            dataset = DatasetOf(simulation),
            range = new { minUtc = registration.StartUtc, maxUtc = DataEnd(registration) },
            lines = model.Lines.Select(l => new
            {
                id = l.Id, name = l.Name,
                tags = tags.Where(t => t.Line == l.Id && t.Equipment is null).Select(Tag),
                equipment = l.Equipment.Select(e => new
                {
                    id = e.Id, name = e.Name,
                    tags = tags.Where(t => t.Line == l.Id && t.Equipment == e.Id).Select(Tag)
                }).Where(e => e.tags.Any())
            }),
            plantTags = tags.Where(t => model.Lines.All(l => l.Id != t.Line)).Select(Tag)
        };
    }

    private string? DatasetOf(string simulation) => services.Registry.Find(simulation)?.Dataset ?? services.Dataset;

    private DateTimeOffset DataEnd(PlantRegistration registration)
    {
        var now = services.Clock();
        return registration.TagCursorUtc is { } cursor && cursor < now ? cursor : now;
    }

    /// <summary>Up to 4 of the plant's tags between start and end, each thinned to at most <paramref name="maxPoints"/> (1,000 for the page).</summary>
    public async Task<object> Trend(string simulation, IReadOnlyList<string> tagNames, DateTimeOffset? start, DateTimeOffset? end, CancellationToken stop,
        int maxPoints = TrendThinning.MaxPoints)
    {
        var registration = Registration(simulation);
        // Name → (measure, value type) of every tag the plant publishes, from its own engine's model.
        var tags = registration.Engine == PlantEngines.Design
            ? DesignTagInfo(registration)
            : TagsOf(Find(registration).Model).ToDictionary(t => t.Name, t => (t.Measure, t.ValueType), StringComparer.Ordinal);
        var requested = tagNames.Distinct(StringComparer.Ordinal).ToList();
        if (requested.Count is < 1 or > MaxTrendTags)
            throw new BrowseRefusal(400, "browse.bad_tags", $"Pick 1 to {MaxTrendTags} tags for one trend.");
        if (requested.FirstOrDefault(t => !tags.ContainsKey(t)) is { } unknown)
            throw new BrowseRefusal(400, "browse.bad_tags", $"{unknown} is not one of {simulation}'s tags. Pick tags from its tag list.");

        var latest = services.Clock().AddMinutes(5);
        string window = $"from {registration.StartUtc:yyyy-MM-dd HH:mm} UTC to now, at most {MaxTrendSpan.TotalDays:0} days at a time";
        if (start is not { } from || end is not { } to || from >= to)
            throw new BrowseRefusal(400, "browse.bad_range", $"Give a start before the end. The plant has data {window}.");
        from = from.ToUniversalTime(); to = to.ToUniversalTime();
        if (to - from > MaxTrendSpan || from < registration.StartUtc || to > latest)
            throw new BrowseRefusal(400, "browse.bad_range", $"Choose a range {window}.");

        string dataset = DatasetOf(simulation)
            ?? throw new BrowseRefusal(409, "browse.dataset_unknown", $"The page does not know which Dataset {simulation} writes to, so it cannot show its trends.");
        if (services.HistorianReader is null)
            throw new BrowseRefusal(503, "browse.historian_unavailable", "The page has no Historian connection (TIMEBASE_BASE_URL and the Pulse client settings), so it cannot show trends.");

        IReadOnlyList<TagSeries> series;
        using (var historian = services.HistorianReader())
        {
            try { series = await historian.ReadTagData(dataset, requested, from, to, stop); }
            catch (RuntimeFailure failure) { throw new BrowseRefusal(502, failure.Error.Code, failure.Message); }
        }
        return new
        {
            dataset,
            start = from,
            end = to,
            tags = series.Select(s =>
            {
                var (measure, valueType) = tags[s.Tag];
                var (points, thinned) = TrendThinning.Thin(s.Points, from, to, valueType, maxPoints);
                return new
                {
                    name = s.Tag, measure, valueType,
                    points = points.Select(p => new object[] { p.Time.UtcDateTime, p.Value }),
                    rawPoints = s.Points.Count,
                    thinned
                };
            })
        };
    }

    /// <summary>Downtime events listed on the Summary timeline (newest first).</summary>
    public const int MaxTimelineEvents = 500;

    /// <summary>
    /// What the Summary shows beside the model: every tag's current value (one
    /// Historian read over the last 15 minutes; Historian returns the value in
    /// force at the start, so a tag that has not changed lately still has one),
    /// the row count of each table, and the downtime events for the timeline.
    /// Values are null when the page has no Historian connection.
    /// </summary>
    public async Task<object> Overview(string simulation, CancellationToken stop)
    {
        var found = Registration(simulation);
        if (found.Engine == PlantEngines.Design) return await DesignOverview(found, stop);
        var (registration, model) = Find(found);
        var tags = TagsOf(model);
        var end = DataEnd(registration);
        var (now, nowProblem) = await LatestValues(registration, tags.Select(t => t.Name).ToList(), end, stop);

        var counts = Tables(simulation).Select(t => JsonSerializer.SerializeToNode(t)!).ToDictionary(t => t["purpose"]!.GetValue<string>(), t => t["rows"]!.GetValue<long>());
        string downtime = Quote(PlantSchema.PhysicalName(model, "downtimeevents"));
        var (_, rows) = services.Plants.ReadOnlyQuery(
            $"SELECT downtime_id, line_id, equipment_id, category, reason, failure_code, start_utc, end_utc FROM {downtime} WHERE NOT is_deleted ORDER BY start_utc DESC LIMIT {MaxTimelineEvents}", [], MaxTimelineEvents);
        return new
        {
            asOfUtc = end,
            now,
            nowProblem,
            counts,
            downtime = rows.Select(r => new
            {
                id = r[0], line = r[1], equipment = r[2], category = r[3], reason = r[4], failureCode = r[5],
                startUtc = Cell(r[6]), endUtc = Cell(r[7])
            })
        };
    }

    /// <summary>
    /// Every tag's latest value over the last 15 minutes before <paramref name="end"/> (one
    /// Historian read; Historian returns the value in force at the start, so a tag that has
    /// not changed lately still has one), or why there are none.
    /// </summary>
    private async Task<(Dictionary<string, object?>? Now, string? Problem)> LatestValues(PlantRegistration registration, IReadOnlyList<string> tagNames, DateTimeOffset end, CancellationToken stop)
    {
        var start = end.AddMinutes(-15) < registration.StartUtc ? registration.StartUtc : end.AddMinutes(-15);
        string? dataset = DatasetOf(registration.Simulation);
        if (dataset is null || services.HistorianReader is null || start >= end)
            return (null, "The page has no Historian connection, so live values are not shown.");
        try
        {
            using var historian = services.HistorianReader();
            var series = await historian.ReadTagData(dataset, tagNames, start, end, stop);
            return (series.Where(s => s.Points.Count > 0).ToDictionary(s => s.Tag, s => (object?)new object[] { s.Points[^1].Time.UtcDateTime, s.Points[^1].Value }, StringComparer.Ordinal), null);
        }
        catch (RuntimeFailure failure) { return (null, failure.Message); }
    }

    private static object? Cell(object? value) => value switch
    {
        string text when text.Length > MaxCellLength => text[..MaxCellLength] + "…",
        DateTimeOffset time => time.ToUniversalTime(),
        _ => value
    };

    /// <summary>Names come from PlantSchema and validated prefixes; quoting is defense in depth.</summary>
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
