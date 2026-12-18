using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Runtime;

namespace IndustrialDataSim.Web;

/// <summary>
/// The plant browser for 3.0 designed plants (registry engine "design"). Everything shown
/// comes from the plant's design and its own tables and tags: areas and assets with their
/// state categories, buffers and the materials they hold, KPIs and stories with their
/// moments; the core tables downtime_events and asset_states (industry-neutral columns)
/// for the timeline and the current states; an offline run of the design
/// (<see cref="DesignInsights"/>) for KPI values, buffer levels and when each story moment
/// actually showed. The page has no industry words of its own here.
///
/// Table and column names come only from the design (<see cref="DesignConnectSpec.Tables"/>),
/// which the loader restricts to lower-case identifiers; values from the browser are parameters.
/// </summary>
public sealed partial class PlantBrowser
{
    private static PlantDesign LoadDesign(PlantRegistration registration)
    {
        var loaded = DesignLoader.Load(registration.ModelJson, registration.AnchorUtc);
        if (!loaded.IsValid)
            throw new BrowseRefusal(409, "plant.stored_model_invalid", "The stored design no longer validates with this version of the simulator. Use the version that admitted it, or rebuild the plant from a new design.");
        return loaded.Design!;
    }

    private object DesignSummary(PlantRegistration registration)
    {
        var design = LoadDesign(registration);
        string simulation = registration.Simulation;
        var entry = services.Registry.Find(simulation);
        string Base(string path) => $"/api/plants/{Uri.EscapeDataString(simulation)}/{path}";
        var names = NameIndex(design);
        // What each asset makes: the materials its operations produce, for the flow's token labels.
        var produces = design.Operations.GroupBy(o => o.Asset, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.SelectMany(o => o.Produces).Select(f => f.Material).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var materials = design.Materials.ToDictionary(m => m.Id, StringComparer.Ordinal);
        return new
        {
            engine = PlantEngines.Design,
            simulation,
            tablePrefix = registration.TablePrefix,
            dataset = entry?.Dataset ?? services.Dataset,
            datasetCreated = entry?.DatasetCreated == true,
            window = new { startUtc = registration.StartUtc, anchorUtc = registration.AnchorUtc },
            delivery = new
            {
                appliedSequence = registration.AppliedSequence,
                tagCursorUtc = registration.TagCursorUtc,
                snapshotUtc = services.Plants.SnapshotUtc(simulation)
            },
            hosting = PagePlants.Status(services, hosting, simulation),
            site = new { name = design.Site.Name, industry = design.Site.Industry, description = design.Site.Description, timeZone = design.Site.TimeZone },
            audience = DesignAudience(simulation),
            areas = design.Areas.Select(area => new
            {
                id = area.Id, name = area.Name, process = DesignPlanView.Snake(area.Process.ToString()),
                assets = design.Assets.Where(a => a.Area == area.Id).Select(a => new
                {
                    id = a.Id, name = a.Name, type = a.Type.Replace('_', ' '), parent = a.Parent,
                    states = a.States.Select(s => new { id = s.Id, category = DesignPlanView.Snake(s.Category.ToString()) }),
                    produces = produces.GetValueOrDefault(a.Id) ?? []
                })
            }),
            flows = design.Buffers.Select(b => new
            {
                id = b.Id, material = b.Material, materialName = materials.GetValueOrDefault(b.Material)?.Name ?? b.Material,
                unit = materials.GetValueOrDefault(b.Material)?.Unit ?? "", capacity = b.Capacity, from = b.From, to = b.To
            }),
            materials = design.Materials.Select(m => new { id = m.Id, name = m.Name, unit = m.Unit }),
            tags = design.Signals.Select(DesignSignals.TagOf).Select(t => new { name = t.Name, asset = t.Asset, unit = t.Unit, type = t.ValueType }),
            kpis = design.Kpis.Select(k => new { id = k.Id, name = k.Name, unit = k.Unit, expect = k.Expect is { } e ? new[] { e.Low, e.High } : null }),
            stories = design.Stories.Select(story => new
            {
                id = story.Id, title = story.Title, pitch = story.Pitch, audienceLink = story.AudienceLink, recurs = story.Recur is not null,
                moments = story.Events.OrderBy(e => e.At).Select(e => new
                {
                    id = e.Id, kind = DesignPlanView.Snake(e.Kind.ToString()), target = e.Target, targetName = names.GetValueOrDefault(e.Target) ?? e.Target,
                    asset = AssetOfTarget(design, e.Target), atUtc = StoryOrigin(design, story) + e.At, reveals = e.Reveals
                })
            }),
            counts = new
            {
                areas = design.Areas.Count, assets = design.Assets.Count,
                tables = DesignConnectSpec.PlantTables(design).Count, domainTables = design.Tables.Domain.Count, tags = design.Signals.Count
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

    /// <summary>
    /// What a story's event times count from: the anchor for a one-time story; for a recurring
    /// story the start of its latest occurrence at or before the anchor (its first if none has started).
    /// </summary>
    internal static DateTimeOffset StoryOrigin(PlantDesign design, DesignStory story)
    {
        if (story.Recur is null) return design.AnchorUtc;
        var schedule = DesignStorySchedule.For(design);
        return (schedule.Latest(story.Id, design.AnchorUtc) ?? schedule.Occurrence(story.Id, 1)).StartUtc;
    }

    /// <summary>Display names of everything a story event can target (assets, tags, failures, operations, materials), by id.</summary>
    internal static Dictionary<string, string> NameIndex(PlantDesign design)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var m in design.Materials) names.TryAdd(m.Id, m.Name);
        foreach (var o in design.Operations) names.TryAdd(o.Id, o.Id.Replace('_', ' '));
        foreach (var f in design.Failures) names.TryAdd(f.Id, f.Name);
        foreach (var s in design.Signals) names.TryAdd(s.Tag, s.Name);
        foreach (var a in design.Assets) names[a.Id] = a.Name;
        return names;
    }

    /// <summary>The asset a story event acts on: the asset itself, a failure's or operation's asset, or a tag's asset; null for a material or site tag.</summary>
    internal static string? AssetOfTarget(PlantDesign design, string target) =>
        design.Assets.Any(a => a.Id == target) ? target
        : design.Failures.FirstOrDefault(f => f.Id == target)?.Asset
          ?? design.Operations.FirstOrDefault(o => o.Id == target)?.Asset
          ?? design.Signals.FirstOrDefault(s => s.Tag == target)?.Asset;

    /// <summary>The 3.0 interview's audience: the industry and product in the user's words, the roles and their problems.</summary>
    private object? DesignAudience(string simulation)
    {
        var interview = WebApp.FindInterview(services, simulation);
        if (interview?.NeedsJson is null || JsonNode.Parse(interview.NeedsJson)?["audience"] is not JsonObject audience) return null;
        static List<string> List(JsonNode? node) => (node as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>().ToList();
        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        return new { industry = Text(audience["industry"]), product = Text(audience["product"]), roles = List(audience["roles"]), pains = List(audience["pains"]) };
    }

    /// <summary>Row and soft-deleted counts of every table of the design (one query).</summary>
    private Dictionary<string, (long Total, long Deleted)> DesignCounts(IReadOnlyList<DesignSpecTable> tables)
    {
        // Identifiers come from the design; the index is a literal integer.
        string sql = string.Join(" UNION ALL ", tables.Select((t, i) =>
            $"SELECT {i} AS i, count(*) AS total, count(*) FILTER (WHERE is_deleted) AS deleted FROM {Quote(t.Name)}"));
        var (_, rows) = services.Plants.ReadOnlyQuery(sql, [], tables.Count);
        var byIndex = rows.ToDictionary(r => Convert.ToInt32(r[0]), r => (Convert.ToInt64(r[1]), Convert.ToInt64(r[2])));
        return tables.Select((t, i) => (t.Purpose, byIndex.GetValueOrDefault(i))).ToDictionary(p => p.Purpose, p => p.Item2, StringComparer.Ordinal);
    }

    private IReadOnlyList<object> DesignTables(PlantRegistration registration)
    {
        var tables = DesignConnectSpec.Tables(LoadDesign(registration));
        var counts = DesignCounts(tables);
        return tables.Select(t => (object)new
        {
            name = t.Name,
            purpose = t.Purpose,
            description = t.Description,
            core = t.Core,
            rows = counts[t.Purpose].Total,
            deletedRows = counts[t.Purpose].Deleted,
            columns = t.Columns.Select(c => new { name = c.Name, type = c.Type, unit = c.Unit })
        }).ToList();
    }

    /// <summary>
    /// A design table's physical name and columns (standard columns last), for paging its rows.
    /// <paramref name="table"/> is the physical name (<c>prefix_change_requests</c>) or the plain
    /// name the design uses (<c>change_requests</c>); the physical name is tried first.
    /// </summary>
    private (string Name, List<PlantColumn> Columns) DesignColumns(PlantRegistration registration, string table)
    {
        var tables = DesignConnectSpec.Tables(LoadDesign(registration));
        var found = tables.FirstOrDefault(t => t.Name == table) ?? tables.FirstOrDefault(t => t.Purpose == table)
            ?? throw UnknownTable(registration.Simulation, table);
        return (found.Name, found.Columns.Select(c => new PlantColumn(c.Name, c.Type, c.Nullable)).ToList());
    }

    /// <summary>What the trend picker and chips show for a design tag: its name, with the unit for numbers.</summary>
    private static string Measure(DesignTag tag) => tag.ValueType == "number" && tag.Unit.Length > 0 ? $"{tag.Description} ({tag.Unit})" : tag.Description;

    private static Dictionary<string, (string Measure, string ValueType)> DesignTagInfo(PlantRegistration registration) =>
        LoadDesign(registration).Signals.Select(DesignSignals.TagOf).ToDictionary(t => t.Name, t => (Measure(t), t.ValueType), StringComparer.Ordinal);

    /// <summary>
    /// The tags grouped by area and asset, in the same shape as a 2.0 plant's lines and
    /// equipment so the Time series view serves both: <c>lines</c> are the areas,
    /// <c>equipment</c> their assets, <c>plantTags</c> the site and area totals (tags without an asset).
    /// </summary>
    private object DesignSeries(PlantRegistration registration)
    {
        var design = LoadDesign(registration);
        var tags = design.Signals.Select(DesignSignals.TagOf).ToList();
        var assetIds = design.Assets.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        object Tag(DesignTag t) => new { name = t.Name, measure = Measure(t), valueType = t.ValueType, unit = t.Unit };
        return new
        {
            engine = PlantEngines.Design,
            dataset = DatasetOf(registration.Simulation),
            range = new { minUtc = registration.StartUtc, maxUtc = DataEnd(registration) },
            lines = design.Areas.Select(area => new
            {
                id = area.Id, name = area.Name,
                tags = Array.Empty<object>(),
                equipment = design.Assets.Where(a => a.Area == area.Id).Select(a => new
                {
                    id = a.Id, name = a.Name,
                    tags = tags.Where(t => t.Asset == a.Id).Select(Tag).ToList()
                }).Where(e => e.tags.Count > 0)
            }),
            plantTags = tags.Where(t => t.Asset is null || !assetIds.Contains(t.Asset)).Select(Tag)
        };
    }

    /// <summary>Most current asset states read for the flow (one row per asset).</summary>
    private const int MaxStateRows = 1_000;

    /// <summary>
    /// What the Summary shows beside the design: every tag's latest value (Historian), row
    /// counts, the newest downtime events and each asset's current state (core tables), and
    /// the insight (KPI values, buffer levels, story moments as they happened). A problem
    /// with one part is reported beside it; the rest is still shown.
    /// </summary>
    private async Task<object> DesignOverview(PlantRegistration registration, CancellationToken stop)
    {
        var design = LoadDesign(registration);
        var end = DataEnd(registration);
        var (now, nowProblem) = await LatestValues(registration, design.Signals.Select(s => s.Tag).ToList(), end, stop);
        var tables = DesignConnectSpec.Tables(design);
        var counts = DesignCounts(tables).ToDictionary(p => p.Key, p => p.Value.Total, StringComparer.Ordinal);
        string Table(string name) => Quote(design.TablePrefix + name);
        var (_, downtime) = services.Plants.ReadOnlyQuery(
            $"SELECT downtime_id, asset_id, area_id, category, reason, failure_id, start_utc, end_utc FROM {Table("downtime_events")} WHERE NOT is_deleted ORDER BY start_utc DESC LIMIT {MaxTimelineEvents}", [], MaxTimelineEvents);
        var (_, states) = services.Plants.ReadOnlyQuery(
            $"SELECT DISTINCT ON (asset_id) asset_id, state_id, category, start_utc FROM {Table("asset_states")} WHERE NOT is_deleted ORDER BY asset_id, start_utc DESC LIMIT {MaxStateRows}", [], MaxStateRows);

        object? insight = null;
        string? insightProblem = null;
        try
        {
            var found = services.Insights.Get(design, registration.ModelSha256, end);
            insight = new
            {
                throughUtc = found.ThroughUtc,
                computedUtc = found.ComputedUtc,
                failures = found.Failures,
                kpis = found.Kpis.Select(k => new { id = k.Id, name = k.Name, unit = k.Unit, value = k.Value, problem = k.Problem }),
                buffers = found.Buffers.Select(b => new { id = b.Buffer, material = b.Material, unit = b.Unit, capacity = b.Capacity, level = b.Level }),
                areas = found.Areas.Select(a => new { id = a.Area, name = a.Name, utilizationPercent = a.UtilizationPercent, unplannedHours = a.UnplannedDowntimeHours, plannedHours = a.PlannedDowntimeHours, failures = a.Failures }),
                assets = found.Assets.Select(a => new { asset = a.Asset, state = a.State, category = DesignPlanView.Snake(a.Category.ToString()), sinceUtc = a.SinceUtc }),
                moments = found.Moments.Select(m => new
                {
                    story = m.Story, @event = m.Event, occurrence = m.Occurrence, kind = DesignPlanView.Snake(m.Kind.ToString()), target = m.Target, asset = AssetOfTarget(design, m.Target),
                    plannedUtc = m.PlannedUtc, happenedUtc = m.HappenedUtc, description = m.Description, tags = m.Tags,
                    rows = m.Rows.Select(r => new { table = design.TablePrefix + r.Table, key = r.Key })
                })
            };
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            // The engine never throws for a valid design; say what is missing without the exception's details.
            insightProblem = "The plant's KPIs, buffer levels and story moments could not be worked out from its design. Rows and tags are still shown; report this as a simulator problem.";
            services.Log.Write("browse.insight_failed", registration.Simulation, new { error = error.GetType().Name });
        }

        return new
        {
            engine = PlantEngines.Design,
            asOfUtc = end,
            now,
            nowProblem,
            counts,
            downtime = downtime.Select(r => new
            {
                id = r[0], asset = r[1], area = r[2], category = r[3], reason = r[4], failureId = r[5],
                startUtc = Cell(r[6]), endUtc = Cell(r[7])
            }),
            states = states.Select(r => new { asset = r[0], state = r[1], category = r[2], sinceUtc = Cell(r[3]) }),
            insight,
            insightProblem
        };
    }
}
