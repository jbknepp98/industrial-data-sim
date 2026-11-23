using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Cli;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Plant;
using IndustrialDataSim.Runtime;
using Npgsql;
using Xunit.Abstractions;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Phase 6: 3.0 plant designs in the runtime. The model, table and CLI tests always run.
/// Database tests run only when FLOWSIM_TEST_PG holds a writer connection string; they
/// create PlanTest* simulations with unique names, remove them afterwards and touch
/// nothing else (another plant's tables are only counted, never changed).
/// </summary>
[Collection("Design fixtures")]
public class DesignRuntimeTests(DesignFixtures fixtures, ITestOutputHelper output)
{
    private const string Steel = "steel-melt-cast-roll";
    private static readonly string BluebirdPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "plants", "bluebird-bev.json");

    private static string? Connection => Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");

    private static string Unique() => "PlanTest" + Guid.NewGuid().ToString("N")[..10];

    private static (DesignRuntimeModel Model, string Json) SteelDesign(string? simulation = null)
    {
        var json = DesignFixtures.Json(Steel);
        if (simulation is not null) json["simulation"] = simulation;
        string text = json.ToJsonString();
        return ((DesignRuntimeModel)PlantRuntimeModels.Load(PlantEngines.Design, text, DesignFixtures.Anchor), text);
    }

    private static (PlantModel Model, string Json) Bluebird(string simulation)
    {
        var node = JsonNode.Parse(File.ReadAllText(BluebirdPath))!.AsObject();
        node["simulation"] = simulation;
        string json = node.ToJsonString();
        var loaded = PlantModelLoader.Load(json, DesignFixtures.Anchor);
        Assert.True(loaded.IsValid, JsonSerializer.Serialize(loaded.Errors));
        return (loaded.Model!, json);
    }

    // ---------------- models (no database) ----------------

    [Fact]
    public void DesignTablesAreTheCoreThenTheDomainTablesWithTheKeyFirstAndPlainNames()
    {
        var (model, _) = SteelDesign();
        var design = model.Design;
        Assert.Equal(DesignCoreTables.All.Select(t => t.Name).Concat(design.Tables.Domain.Select(t => t.Name)), model.Tables.Select(t => t.Purpose));
        foreach (var domain in design.Tables.Domain)
        {
            var table = model.Tables.Single(t => t.Purpose == domain.Name);
            Assert.Equal(domain.Key, table.Key);
            Assert.False(table.Columns[0].Nullable);
            Assert.Equal(domain.Columns.Select(c => c.Name).Order(), table.Columns.Select(c => c.Name).Order());
        }
        foreach (var table in model.Tables)
        {
            Assert.Matches("^[a-z][a-z0-9_]*$", model.TablePrefix + table.Purpose);
            Assert.True((model.TablePrefix + table.Purpose).Length <= 63);
            Assert.All(table.Columns, c => Assert.Contains(c.Type, new[] { "text", "numeric", "bigint", "boolean", "timestamptz" }));
        }
        Assert.Equal(PlantEngines.Design, model.Engine);
        Assert.Null(model.EndUtc);
        Assert.Equal(DesignEngine.EngineVersion, model.SnapshotVersion);
    }

    /// <summary>Every change of a 30-day steel run names a table and columns the plant creates, with a value of the column's type.</summary>
    [Fact]
    public void EveryDesignChangeMatchesTheTablesTheStoreCreates()
    {
        var run = fixtures[Steel].Run;
        var model = new DesignRuntimeModel(run.Design);
        var tables = model.Tables.ToDictionary(t => t.Purpose);
        foreach (var change in run.Changes)
        {
            Assert.True(tables.TryGetValue(change.Table, out var table), $"{change.Table} is not created");
            var types = table!.Columns.ToDictionary(c => c.Name, c => c.Type);
            foreach (var (name, value) in change.Columns)
            {
                Assert.True(types.ContainsKey(name), $"{change.Table}.{name} is not created");
                if (value is null) continue;
                bool ok = types[name] switch
                {
                    "text" => value is string,
                    "timestamptz" => value is DateTimeOffset,
                    "boolean" => value is bool,
                    "bigint" => value is int or long || value is double d && d == Math.Round(d),
                    "numeric" => value is int or long or double or decimal,
                    _ => false
                };
                Assert.True(ok, $"{change.Table}.{name} has a {value.GetType().Name}, the table says {types[name]}");
            }
        }
    }

    [Fact]
    public void LoadChoosesTheEngineAndTheModelKindMustAgree()
    {
        var (_, steel) = SteelDesign();
        var (_, bluebird) = Bluebird("PlanTestKind");
        Assert.IsType<DesignRuntimeModel>(PlantRuntimeModels.Load(PlantEngines.Design, steel, DesignFixtures.Anchor));
        Assert.IsType<LegacyPlantModel>(PlantRuntimeModels.Load(PlantEngines.Plant, bluebird, DesignFixtures.Anchor));
        Assert.Equal("plant.engine_mismatch", Assert.Throws<RuntimeFailure>(() => PlantRuntimeModels.Load(PlantEngines.Plant, steel, DesignFixtures.Anchor)).Error.Code);
        Assert.Equal("plant.engine_mismatch", Assert.Throws<RuntimeFailure>(() => PlantRuntimeModels.Load(PlantEngines.Design, bluebird, DesignFixtures.Anchor)).Error.Code);
        Assert.Equal("plant.unknown_engine", Assert.Throws<RuntimeFailure>(() => PlantRuntimeModels.Load("other", steel, DesignFixtures.Anchor)).Error.Code);
        var broken = DesignFixtures.Json(Steel);
        broken["seed"] = "not a number";
        var invalid = Assert.Throws<RuntimeFailure>(() => PlantRuntimeModels.Load(PlantEngines.Design, broken.ToJsonString(), DesignFixtures.Anchor));
        Assert.Equal("plant.stored_model_invalid", invalid.Error.Code);
        Assert.DoesNotContain("not a number", invalid.Message);
    }

    /// <summary>The 2.0 adapter is the 2.0 engine: same changes, snapshot, tags, grid, look-ahead and live interval.</summary>
    [Fact]
    public void LegacyAdapterReproducesThe20EngineExactly()
    {
        var (plant, _) = Bluebird("PlanTestLegacy");
        var model = new LegacyPlantModel(plant);
        var end = plant.AnchorUtc.AddHours(-200);
        var capture = plant.AnchorUtc.AddHours(-201);
        var direct = PlantEngine.Run(plant, end, null, capture);
        var adapted = model.Run(end, null, capture);
        Assert.Equal(JsonSerializer.Serialize(direct.Run.Changes), JsonSerializer.Serialize(adapted.Changes));
        Assert.Equal(direct.Snapshot!.State, adapted.Snapshot!.State);
        Assert.Equal(PlantSchema.TablesFor(plant), model.Tables);
        var signals = new PlantSignals(direct.Run);
        Assert.Equal(signals.Tags.Select(t => t.Name), model.Tags.Select(t => t.Name));
        Assert.All(model.Tags, t => Assert.Equal((TimeSpan.FromMilliseconds(plant.SampleIntervalMs), plant.StartUtc), (t.Sample, t.GridOrigin)));
        for (var t = plant.StartUtc; t < end; t += TimeSpan.FromHours(7))
            foreach (var (tag, runtimeTag) in signals.Tags.Zip(model.Tags))
                Assert.Equal(JsonSerializer.Serialize(signals.ValueAt(tag, t)), JsonSerializer.Serialize(adapted.Signals.ValueAt(runtimeTag, t)));
        Assert.Equal(plant.Maintenance.FailureModes.Select(m => m.WarningHours).DefaultIfEmpty(0).Max() + 1, model.LookaheadHours);
        Assert.Equal(TimeSpan.FromMilliseconds(Math.Max(1000, plant.SampleIntervalMs)), model.LiveInterval);
        // A snapshot of the other engine is refused, never interpreted.
        Assert.Throws<RuntimeSnapshotRefusedException>(() => model.Run(end, new RuntimeSnapshot(DesignEngine.EngineVersion, capture, 1, "{}"), null));
    }

    /// <summary>Each 3.0 tag publishes on its own grid; values through the interface are the run's own; a resumed run agrees.</summary>
    [Fact]
    public void DesignAdapterSamplesEachTagOnItsOwnGridAndResumesFromItsSnapshot()
    {
        var (model, _) = SteelDesign();
        var start = model.StartUtc;
        var straight = model.Run(start.AddHours(8), null, start.AddHours(5));
        var resumed = model.Run(start.AddHours(8), straight.Snapshot, null);
        Assert.Equal(JsonSerializer.Serialize(straight.Changes.Where(c => c.Utc >= start.AddHours(5))), JsonSerializer.Serialize(resumed.Changes));
        foreach (var tag in model.Tags)
        {
            Assert.Equal(0, tag.GridOrigin.UtcTicks);
            var first = new DateTimeOffset((start.AddHours(6).UtcTicks + tag.Sample.Ticks - 1) / tag.Sample.Ticks * tag.Sample.Ticks, TimeSpan.Zero);
            for (var t = first; t < first + TimeSpan.FromMinutes(3); t += tag.Sample)
                Assert.Equal(JsonSerializer.Serialize(straight.Signals.ValueAt(tag, t)), JsonSerializer.Serialize(resumed.Signals.ValueAt(tag, t)));
            if (tag.Sample > TimeSpan.FromSeconds(1)) Assert.Null(straight.Signals.ValueAt(tag, first.AddSeconds(1))); // off its grid
        }
        Assert.Equal(TimeSpan.FromSeconds(5), model.LiveInterval); // steel's shortest tag is 1 s; kept at 5 s
        Assert.Throws<RuntimeSnapshotRefusedException>(() => model.Run(start.AddHours(8), straight.Snapshot! with { EngineVersion = PlantEngine.EngineVersion + 100 }, null));
    }

    // ---------------- CLI (no database) ----------------

    [Fact]
    public void CliValidatesAndPreviewsADesignOffline()
    {
        string path = DesignFixtures.PathOf(Steel);
        var output = new StringWriter();
        Assert.Equal(0, CliApplication.Run(["plant", "design", "validate", path, "2026-11-23T12:00:00Z"], output));
        var validated = JsonNode.Parse(output.ToString())!;
        Assert.Equal("design", validated["engine"]!.GetValue<string>());
        Assert.Contains("steelworks_work_orders", validated["tables"]!.AsArray().Select(n => n!.GetValue<string>()));

        string target = Path.Combine(Path.GetTempPath(), "flowsim-design-preview-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            output = new StringWriter();
            Assert.Equal(0, CliApplication.Run(["plant", "design", "preview", path, target, "2", "2026-11-23T12:00:00Z"], output));
            var preview = JsonNode.Parse(output.ToString())!;
            Assert.Equal(DateTimeOffset.Parse("2026-11-23T14:00:00Z", CultureInfo.InvariantCulture), preview["endUtc"]!.GetValue<DateTimeOffset>());
            Assert.True(preview["rows"]!["steelworks_work_orders"]!.GetValue<int>() > 0);
            Assert.Equal("SteelWorks", JsonNode.Parse(File.ReadAllText(target))!["simulation"]!.GetValue<string>());
        }
        finally { File.Delete(target); }

        output = new StringWriter();
        Assert.Equal(1, CliApplication.Run(["plant", "design", "validate", BluebirdPath], output));
        Assert.Contains("design.invalid_kind", output.ToString());
        output = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["plant", "design", "preview", path, target, "721"], output));
        Assert.Contains("0 through 720", output.ToString());
        output = new StringWriter();
        Assert.Equal(2, CliApplication.Run(["plant", "design", "launch", path], output));
        Assert.Contains("plant design build", output.ToString());
    }

    // ---------------- Postgres ----------------

    /// <summary>
    /// A row normalized for comparison: timestamptz keeps microseconds, numeric six decimals
    /// (as stored); whole numbers compare equal whether stored as numeric or bigint.
    /// </summary>
    private static string Normalize(object? value) => value switch
    {
        null => "null",
        DateTimeOffset t => new DateTime(t.UtcTicks - t.UtcTicks % 10, DateTimeKind.Utc).ToString("O"),
        DateTime t => new DateTime(t.Ticks - t.Ticks % 10, DateTimeKind.Utc).ToString("O"),
        double d => Decimal((decimal)Math.Round(d, 6)), // rounded as the store rounds before writing numeric
        decimal d => Decimal(d),
        int or long => Convert.ToInt64(value).ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => value.ToString()!
    };

    private static string Decimal(decimal value)
    {
        string text = Math.Round(value, 6).ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;
    }

    /// <summary>Asserts the plant's tables hold exactly the engine's rows through an instant.</summary>
    private static void AssertTablesMatchEngine(string connection, IPlantRuntimeModel model, DateTimeOffset through)
    {
        var changes = model.Run(through.AddSeconds(1), null, null).Changes.Where(c => c.Utc <= through).ToList();
        using var db = new NpgsqlConnection(connection);
        db.Open();
        foreach (var table in model.Tables)
        {
            var expected = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var change in changes.Where(c => c.Table == table.Purpose))
            {
                if (!expected.TryGetValue(change.Key, out var row)) expected[change.Key] = row = new(StringComparer.Ordinal);
                foreach (var (column, value) in change.Columns) row[column] = value;
            }
            using var command = new NpgsqlCommand($"SELECT {string.Join(", ", table.Columns.Select(c => "\"" + c.Name + "\""))} FROM \"{model.TablePrefix + table.Purpose}\"", db);
            using var reader = command.ExecuteReader();
            int count = 0;
            while (reader.Read())
            {
                count++;
                string key = Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!;
                Assert.True(expected.TryGetValue(key, out var row), $"{table.Purpose} has an unexpected row {key}");
                for (int i = 0; i < table.Columns.Count; i++)
                    Assert.Equal(Normalize(row!.GetValueOrDefault(table.Columns[i].Name)), Normalize(reader.IsDBNull(i) ? null : reader.GetValue(i)));
            }
            Assert.Equal(expected.Count, count);
        }
    }

    private static long Count(NpgsqlConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new NpgsqlCommand(sql, db);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static List<string> PrefixTables(NpgsqlConnection db, string prefix)
    {
        using var command = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND left(tablename, length(@p)) = @p ORDER BY 1", db);
        command.Parameters.AddWithValue("p", prefix);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    /// <summary>What the writer role may do with the registry (reported, so a reader of the test log knows which upgrade path ran).</summary>
    [Fact]
    public void ReportsTheRegistryOwnershipAndColumns()
    {
        if (Connection is not { } connection) return;
        using var db = new NpgsqlConnection(connection);
        db.Open();
        bool owner = Count(db, "SELECT count(*) FROM pg_tables WHERE schemaname = current_schema() AND tablename = 'flowsim_simulations' AND tableowner = current_user") == 1;
        using var store = new PlantStore(connection);
        bool engines = store.SupportsEngines();
        output.WriteLine($"writer owns flowsim_simulations: {owner}; registry has the 3.0 columns: {engines}");
        Assert.Equal(owner, engines);
        if (engines)
            Assert.Equal(2L, Count(db, "SELECT count(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = 'flowsim_simulations' AND column_name IN ('engine', 'tables_json')"));
    }

    /// <summary>
    /// Admission creates exactly the design's tables with the prefix and standard columns,
    /// records engine and tables, and is idempotent; changes apply exactly once with the
    /// gap check; a 2.0 plant in the same database is untouched by all of it; removal
    /// drops exactly the recorded tables and nothing else.
    /// </summary>
    [Fact]
    public void DesignAdmitsAppliesOnceAndRemovesOnlyItsOwnTablesBesideA20Plant()
    {
        if (Connection is not { } connection) return;
        using var store = new PlantStore(connection);
        if (!store.SupportsEngines()) { output.WriteLine("Skipped: the registry lacks the 3.0 columns and this role cannot add them."); return; }
        string name = Unique(), neighbour = Unique();
        var (model, json) = SteelDesign(name);
        var (plant, plantJson) = Bluebird(neighbour);
        using var db = new NpgsqlConnection(connection);
        db.Open();
        try
        {
            // The 2.0 neighbour first, with an hour of rows.
            var plantRegistration = store.Admit(plant, plantJson);
            Assert.Equal(PlantEngines.Plant, plantRegistration.Engine);
            store.ApplyChanges(plant, PlantEngine.Run(plant, plant.StartUtc.AddHours(2)).Changes, plant.StartUtc.AddHours(1));
            var neighbourTables = PrefixTables(db, plant.TablePrefix);
            Assert.Equal(PlantSchema.TablesFor(plant).Select(t => plant.TablePrefix + t.Purpose).Order(), neighbourTables);
            Assert.Equal(neighbourTables, PlantStore.RecordedTables(plantRegistration)!.Order());
            string NeighbourState() => string.Join("|", neighbourTables.Select(t => t + ":" + Count(db, $"SELECT count(*) FROM \"{t}\"") + ":" + Count(db, $"SELECT coalesce(max(row_version), 0) FROM \"{t}\"")))
                + "|" + Count(db, "SELECT applied_sequence FROM flowsim_simulations WHERE simulation = @s", ("s", neighbour));
            string before = NeighbourState();

            var registration = store.Admit(model, json);
            Assert.Equal(registration, store.Admit(model, json)); // idempotent
            Assert.Equal(PlantEngines.Design, registration.Engine);
            var expectedTables = model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList();
            Assert.Equal(expectedTables, PlantStore.RecordedTables(registration));
            Assert.Equal(expectedTables.Order(), PrefixTables(db, model.TablePrefix));
            foreach (var table in model.Tables)
            {
                long columns = Count(db, "SELECT count(*) FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @t", ("t", model.TablePrefix + table.Purpose));
                Assert.Equal(table.Columns.Count + PlantSchema.StandardColumns.Count, columns);
            }
            // The same name with another engine's model is refused.
            Assert.Equal("plant.already_admitted", Assert.Throws<RuntimeFailure>(() => store.Admit(Bluebird(name).Model, Bluebird(name).Json)).Error.Code);

            // Apply in uneven steps with tiny transactions: same rows as the engine, nothing twice.
            var through = model.StartUtc.AddHours(30);
            var run = model.Run(through.AddSeconds(1), null, null);
            foreach (var step in new[] { 3, 11, 12, 30 })
                store.ApplyChanges(model, run.Changes, model.StartUtc.AddHours(step), perTransaction: 41);
            Assert.Equal(0, store.ApplyChanges(model, run.Changes, through));
            AssertTablesMatchEngine(connection, model, through);
            // A gap in the sequence is refused without writing anything.
            var later = model.Run(through.AddHours(2), null, null).Changes.Where(c => c.Utc > through).ToList();
            Assert.True(later.Count > 2);
            Assert.Equal("plant.history_mismatch", Assert.Throws<RuntimeFailure>(() => store.ApplyChanges(model, later.Skip(1).ToList(), through.AddHours(2))).Error.Code);
            Assert.Equal(run.Changes.Last(c => c.Utc <= through).Sequence, store.Registration(name)!.AppliedSequence);

            Assert.Equal(before, NeighbourState());
            Assert.Equal(expectedTables.Count, store.Remove(name));
            Assert.Empty(PrefixTables(db, model.TablePrefix));
            Assert.Null(store.Registration(name));
            Assert.Equal(before, NeighbourState()); // the 2.0 plant is untouched
        }
        finally
        {
            try { store.Remove(name); } catch (RuntimeFailure) { }
            try { store.Remove(neighbour); } catch (RuntimeFailure) { }
        }
        Assert.Empty(PrefixTables(db, plant.TablePrefix));
    }

    /// <summary>Records every point a host publishes (token and write endpoints only).</summary>
    private sealed class RecordingHistorian : HttpMessageHandler
    {
        public readonly Dictionary<string, List<(DateTimeOffset Utc, string Value)>> Points = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            if (request.RequestUri!.AbsolutePath == "/auth/token")
                return Json(JsonSerializer.Serialize(new { access_token = "token", expires_in = 3600 }));
            Assert.Equal(HttpMethod.Post, request.Method);
            var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(stop))!.AsObject();
            foreach (var (tag, data) in payload)
            {
                if (!Points.TryGetValue(tag, out var list)) Points[tag] = list = [];
                foreach (var point in data!.AsArray())
                    list.Add((point!["t"]!.GetValue<DateTimeOffset>(), point["v"]!.ToJsonString()));
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>The points a straight run gives for every tag on its own grid over [from, through].</summary>
    private static Dictionary<string, List<(DateTimeOffset Utc, string Value)>> Expected(IPlantRuntimeModel model, DateTimeOffset from, DateTimeOffset through)
    {
        var run = model.Run(through.AddHours(1), null, null);
        var expected = new Dictionary<string, List<(DateTimeOffset, string)>>(StringComparer.Ordinal);
        foreach (var tag in model.Tags)
        {
            var list = expected[tag.Name] = [];
            var first = new DateTimeOffset((from.UtcTicks + tag.Sample.Ticks - 1) / tag.Sample.Ticks * tag.Sample.Ticks, TimeSpan.Zero);
            for (var t = first; t <= through; t += tag.Sample)
                if (run.Signals.ValueAt(tag, t) is { } value) list.Add((t, JsonSerializer.Serialize(value)));
        }
        return expected;
    }

    /// <summary>
    /// The host backfills a design in 6-hour slices, publishing every tag on its own grid,
    /// stops in the middle (a bounded cycle, as after SIGINT), restarts from its snapshot and
    /// catches up: rows equal one straight run, and every tag has exactly the straight run's
    /// points with no gap and no duplicate. The snapshot is stored under the design engine.
    /// </summary>
    [Fact]
    public async Task HostBackfillsInSlicesAndResumesFromTheSnapshotWithoutGapsOrDuplicates()
    {
        if (Connection is not { } connection) return;
        using var store = new PlantStore(connection);
        if (!store.SupportsEngines()) { output.WriteLine("Skipped: the registry lacks the 3.0 columns and this role cannot add them."); return; }
        string name = Unique();
        var (model, json) = SteelDesign(name);
        var recorder = new RecordingHistorian();
        using var historian = new HistorianClient(ProductionDeliveryTests.Profile(), new HttpClient(recorder));
        try
        {
            store.Admit(model, json);
            var clock = model.StartUtc.AddHours(13).AddMinutes(17);
            var notices = new List<string>();
            PlantHost Host() => new(store, model, historian, "PlanTestDataset") { UtcNow = () => clock, Notice = (e, _) => notices.Add(e) };

            var host = Host();
            var cycles = new List<PlantCycle>();
            // Stop mid-backfill after a few bounded cycles (as a SIGINT between batches would).
            for (int i = 0; i < 6; i++) cycles.Add(await host.CycleAsync(4, CancellationToken.None));
            Assert.False(cycles[^1].CaughtUp);
            Assert.NotNull(store.SnapshotUtc(name));
            host = Host();
            do cycles.Add(await host.CycleAsync(50, CancellationToken.None)); while (!cycles[^1].CaughtUp);
            Assert.Equal(["plant.snapshot_resumed"], notices);
            Assert.All(cycles.Zip(cycles.Skip(1)), p => Assert.True(p.Second.ThroughUtc - p.First.ThroughUtc <= TimeSpan.FromHours(PlantHost.BackfillSliceHours)));
            AssertTablesMatchEngine(connection, model, clock);

            // Restart later: resume from the stored (design) snapshot and catch up again.
            clock = clock.AddHours(7).AddSeconds(3);
            notices.Clear();
            host = Host();
            do cycles.Add(await host.CycleAsync(50, CancellationToken.None)); while (!cycles[^1].CaughtUp);
            Assert.Equal(["plant.snapshot_resumed"], notices);
            Assert.True(store.SnapshotUtc(name) > model.StartUtc.AddHours(14));
            AssertTablesMatchEngine(connection, model, clock);
            using (var db = new NpgsqlConnection(connection))
            {
                db.Open();
                Assert.Equal(1L, Count(db, "SELECT count(*) FROM flowsim_snapshots WHERE simulation = @s AND engine = 'design' AND engine_version = @v", ("s", name), ("v", DesignEngine.EngineVersion)));
            }

            var expected = Expected(model, model.StartUtc, clock);
            Assert.Equal(expected.Keys.Order(), recorder.Points.Keys.Order());
            foreach (var (tag, points) in expected)
                Assert.True(points.SequenceEqual(recorder.Points[tag]), $"{tag}: {recorder.Points[tag].Count} published, {points.Count} expected");
            Assert.Equal(clock, store.Registration(name)!.TagCursorUtc); // the 1 s tag is due at every whole second
            output.WriteLine($"{cycles.Count} cycles, {recorder.Points.Values.Sum(p => p.Count)} points");
        }
        finally { try { store.Remove(name); } catch (RuntimeFailure) { } }
        Assert.Null(store.SnapshotUtc(name));
    }

    /// <summary>
    /// A registry bootstrapped before 3.0 (no engine columns) is upgraded on first use when
    /// the role owns it: old rows read as engine "plant" with no recorded tables. Runs in a
    /// throw-away schema when the role may create one; otherwise it reports the skip.
    /// </summary>
    [Fact]
    public void AnOldRegistryIsUpgradedOnFirstUse()
    {
        if (Connection is not { } connection) return;
        using var db = new NpgsqlConnection(connection);
        db.Open();
        if (Count(db, "SELECT CASE WHEN has_database_privilege(current_database(), 'CREATE') THEN 1 ELSE 0 END") == 0)
        {
            output.WriteLine("Skipped: this role may not create a schema, so an old registry cannot be staged without touching the real one.");
            return;
        }
        string schema = "plantest_upgrade_" + Guid.NewGuid().ToString("N")[..10];
        using (var create = new NpgsqlCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.flowsim_simulations (
              simulation text PRIMARY KEY, table_prefix text NOT NULL UNIQUE, model_json text NOT NULL, model_sha256 text NOT NULL,
              anchor_utc timestamptz NOT NULL, start_utc timestamptz NOT NULL, created_utc timestamptz NOT NULL DEFAULT now(),
              applied_sequence bigint NOT NULL DEFAULT 0, tag_cursor_utc timestamptz, sending_until_utc timestamptz, uncertain_batches bigint NOT NULL DEFAULT 0);
            INSERT INTO {schema}.flowsim_simulations (simulation, table_prefix, model_json, model_sha256, anchor_utc, start_utc)
              VALUES ('PlanTestOld', 'plantestold_', 'model', 'x', now(), now());
            """, db)) create.ExecuteNonQuery();
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
            using var store = new PlantStore(builder.ConnectionString);
            var old = store.Registration("PlanTestOld")!;
            Assert.Equal(PlantEngines.Plant, old.Engine);
            Assert.Null(old.TablesJson);
            Assert.True(store.SupportsEngines());
            Assert.Equal(2L, Count(db, "SELECT count(*) FROM information_schema.columns WHERE table_schema = @s AND table_name = 'flowsim_simulations' AND column_name IN ('engine', 'tables_json')", ("s", schema)));
        }
        finally
        {
            using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", db);
            drop.ExecuteNonQuery();
        }
    }
}
