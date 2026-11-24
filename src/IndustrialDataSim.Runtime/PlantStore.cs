using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IndustrialDataSim.Core.Plant;
using Npgsql;

namespace IndustrialDataSim.Runtime;

/// <summary>A plant admitted to flow_data_sim: its stored model, anchor and delivery progress.</summary>
public sealed record PlantRegistration(string Simulation, string TablePrefix, string ModelJson, string ModelSha256,
    DateTimeOffset AnchorUtc, DateTimeOffset StartUtc, long AppliedSequence, DateTimeOffset? TagCursorUtc,
    DateTimeOffset? SendingUntilUtc, long UncertainBatches)
{
    /// <summary>The engine that runs the plant (<see cref="PlantEngines"/>); every plant registered before 3.0 reads as "plant".</summary>
    public string Engine { get; init; } = PlantEngines.Plant;

    /// <summary>
    /// The physical tables created at admission, as a JSON array of names; null for plants
    /// admitted before the registry recorded them (removal then uses the 2.0 table list).
    /// </summary>
    public string? TablesJson { get; init; }
}

/// <summary>
/// The relational side of a plant in the shared flow_data_sim database.
///
/// Ownership: a simulation creates, writes and drops only tables carrying its
/// own prefix, recorded in flowsim_simulations. Tables with a prefix that no
/// simulation registered are never touched.
///
/// Exactly-once effect: engine changes are applied in sequence order, and the
/// registry's applied_sequence advances in the same transaction as the rows.
/// A crash rolls back both, so a restart applies the same changes again with no
/// duplicates and no gaps. The update of applied_sequence is conditional on the
/// value read, so a second writer cannot interleave silently.
///
/// Engines: a plant runs on the 2.0 engine ("plant") or the 3.0 design engine
/// ("design"), recorded in flowsim_simulations.engine with the physical tables it
/// created (tables_json). Both kinds live side by side in one database; each touches
/// only tables with its own prefix. Databases bootstrapped before 3.0 get the two
/// columns on first use (see EnsureRegistryColumns).
/// </summary>
public sealed class PlantStore : IDisposable
{
    private readonly NpgsqlDataSource source;

    public PlantStore(string connectionString) => source = NpgsqlDataSource.Create(connectionString);

    /// <summary>Reads FLOWSIM_PG_CONNECTION (an Npgsql connection string). It is never logged or echoed.</summary>
    public static PlantStore FromEnvironment()
    {
        string? connection = Environment.GetEnvironmentVariable("FLOWSIM_PG_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
            throw new RuntimeFailure("plant.database_unconfigured", "Set FLOWSIM_PG_CONNECTION to the flow_data_sim connection string (for example in the private env file passed with --env-file).");
        return new PlantStore(connection);
    }

    public void Dispose() => source.Dispose();

    public static string Sha256(string text) => System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ---------------- registry columns (3.0) ----------------

    /// <summary>The SQL a database owner runs when the writer role cannot add the 3.0 registry columns itself.</summary>
    public const string RegistryUpgradeSql =
        "ALTER TABLE flowsim_simulations ADD COLUMN IF NOT EXISTS engine text NOT NULL DEFAULT 'plant', ADD COLUMN IF NOT EXISTS tables_json text; " +
        "ALTER TABLE IF EXISTS flowsim_snapshots ADD COLUMN IF NOT EXISTS engine text NOT NULL DEFAULT 'plant';";

    private bool? registryColumns;

    /// <summary>
    /// True when flowsim_simulations has the 3.0 columns engine and tables_json, adding
    /// them first when they are missing (databases bootstrapped before 3.0). The ALTER
    /// runs only when a column is actually missing, under the admission lock: it takes an
    /// exclusive lock on the registry, and adding a column with a constant default is a
    /// catalog-only change, so running 2.0 hosts (also older versions, which name their
    /// columns) are not disturbed and existing rows read as engine "plant".
    ///
    /// Only the table's owner may ALTER it. When the writer role is not the owner, the
    /// answer is false and 2.0 plants keep working exactly as before (engine "plant",
    /// no recorded tables); admitting a 3.0 plant then fails with
    /// plant.registry_upgrade_needed and the SQL to run (<see cref="RegistryUpgradeSql"/>).
    /// </summary>
    private bool EnsureRegistryColumns(NpgsqlConnection connection)
    {
        if (registryColumns is { } known) return known;
        if (CountColumns(connection, null, "flowsim_simulations", ["engine", "tables_json"]) == 2) return (registryColumns = true).Value;
        using var transaction = connection.BeginTransaction();
        try
        {
            Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('flowsim-admission'))");
            Execute(connection, transaction, "ALTER TABLE flowsim_simulations ADD COLUMN IF NOT EXISTS engine text NOT NULL DEFAULT 'plant', ADD COLUMN IF NOT EXISTS tables_json text");
            transaction.Commit();
            return (registryColumns = true).Value;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            // Not the owner: remember it, so 2.0 plants run on the old columns without retrying every call.
            transaction.Rollback();
            return (registryColumns = false).Value;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // The database was never bootstrapped; the registry read that follows reports it.
            transaction.Rollback();
            return false;
        }
    }

    private static long CountColumns(NpgsqlConnection connection, NpgsqlTransaction? transaction, string table, string[] columns)
    {
        using var check = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = @t AND column_name = ANY(@c)
            """, connection, transaction);
        check.Parameters.AddWithValue("t", table);
        check.Parameters.AddWithValue("c", columns);
        return Convert.ToInt64(check.ExecuteScalar());
    }

    private static RuntimeFailure RegistryUpgradeNeeded() => new("plant.registry_upgrade_needed",
        "The flow_data_sim registry predates 3.0 plants and this role cannot add the engine columns, because it does not own flowsim_simulations " +
        "(and flowsim_snapshots). 2.0 plants are not affected. Ask the database owner to run, once: " + RegistryUpgradeSql + " Then retry.");

    /// <summary>True when this database can register 3.0 plants (the registry has its engine columns, added on first use when this role owns it).</summary>
    public bool SupportsEngines()
    {
        using var connection = Open();
        return EnsureRegistryColumns(connection);
    }

    // ---------------- admission ----------------

    /// <summary>
    /// Registers the plant and creates its tables. Repeating with the same model
    /// and anchor returns the existing registration. A different model under the
    /// same name, a prefix owned by another simulation, or unregistered tables
    /// with this prefix are refused without changing anything.
    /// </summary>
    public PlantRegistration Admit(PlantModel model, string modelJson) => Admit(new LegacyPlantModel(model), modelJson);

    /// <summary>
    /// Registers a plant of either engine and creates exactly its tables
    /// (<see cref="IPlantRuntimeModel.Tables"/>), recording them in tables_json so removal
    /// drops exactly those. Same rules as for 2.0 plants: idempotent for the same model,
    /// anchor and engine; refused when the name is taken by another model, the prefix is
    /// owned by another simulation, or unregistered tables carry the prefix. Every name is
    /// checked (<see cref="CheckIdentifier"/>) and quoted.
    /// </summary>
    public PlantRegistration Admit(IPlantRuntimeModel model, string modelJson)
    {
        using var connection = Open();
        bool columns = EnsureRegistryColumns(connection);
        if (!columns && model.Engine != PlantEngines.Plant) throw RegistryUpgradeNeeded();
        var tables = model.Tables;
        foreach (var table in tables)
        {
            CheckIdentifier(model.TablePrefix + table.Purpose, "table");
            foreach (var column in table.Columns) CheckIdentifier(column.Name, "column");
        }
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('flowsim-admission'))");
        string sha = Sha256(modelJson);
        if (Read(connection, transaction, model.Simulation) is { } existing)
        {
            if (existing.ModelSha256 == sha && existing.AnchorUtc == model.AnchorUtc && existing.Engine == model.Engine) return existing;
            throw new RuntimeFailure("plant.already_admitted", "A simulation with this name already exists with a different model or anchor. Remove it first (plant remove), or use a new simulation name.");
        }
        using (var owner = new NpgsqlCommand("SELECT simulation FROM flowsim_simulations WHERE table_prefix = @p", connection, transaction))
        {
            owner.Parameters.AddWithValue("p", model.TablePrefix);
            if (owner.ExecuteScalar() is string)
                throw new RuntimeFailure("plant.prefix_owned", "Another simulation owns this table prefix. Choose a different simulation name.");
        }
        using (var stray = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname = 'public' AND left(tablename, length(@p)) = @p", connection, transaction))
        {
            stray.Parameters.AddWithValue("p", model.TablePrefix);
            if ((long)stray.ExecuteScalar()! > 0)
                throw new RuntimeFailure("plant.prefix_in_use", "Tables with this prefix already exist but no simulation registered them. They were left untouched; choose a different simulation name.");
        }
        foreach (var table in tables)
        {
            string name = Quote(model.TablePrefix + table.Purpose);
            var definitions = table.Columns.Concat(PlantSchema.StandardColumns)
                .Select(c => $"{Quote(c.Name)} {c.Type}{(c.Nullable ? "" : " NOT NULL")}{(c.Name == "is_deleted" ? " DEFAULT false" : "")}");
            Execute(connection, transaction, $"CREATE TABLE {name} ({string.Join(", ", definitions)}, PRIMARY KEY ({Quote(table.Key)}))");
            Execute(connection, transaction, $"CREATE INDEX ON {name} (row_version)");
            Execute(connection, transaction, $"CREATE TRIGGER stamp_row_version BEFORE INSERT OR UPDATE ON {name} FOR EACH ROW EXECUTE FUNCTION flowsim_stamp_row_version()");
            Execute(connection, transaction, $"COMMENT ON TABLE {name} IS '{table.Description.Replace("'", "''")}. Watermark: row_version.'");
        }
        string insertSql = columns
            ? "INSERT INTO flowsim_simulations (simulation, table_prefix, model_json, model_sha256, anchor_utc, start_utc, engine, tables_json) VALUES (@s, @p, @m, @h, @a, @t, @e, @j)"
            : "INSERT INTO flowsim_simulations (simulation, table_prefix, model_json, model_sha256, anchor_utc, start_utc) VALUES (@s, @p, @m, @h, @a, @t)";
        using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("s", model.Simulation);
            insert.Parameters.AddWithValue("p", model.TablePrefix);
            insert.Parameters.AddWithValue("m", modelJson);
            insert.Parameters.AddWithValue("h", sha);
            insert.Parameters.AddWithValue("a", model.AnchorUtc);
            insert.Parameters.AddWithValue("t", model.StartUtc);
            if (columns)
            {
                insert.Parameters.AddWithValue("e", model.Engine);
                insert.Parameters.AddWithValue("j", JsonSerializer.Serialize(tables.Select(t => model.TablePrefix + t.Purpose).ToList()));
            }
            insert.ExecuteNonQuery();
        }
        var registration = Read(connection, transaction, model.Simulation)!;
        transaction.Commit();
        return registration;
    }

    /// <summary>
    /// Table and column names reach SQL as quoted identifiers; they must also be plain
    /// lower-case names (letters, digits, underscores, starting with a letter, at most
    /// 63 bytes, the Postgres limit) so a connector can query them without quoting and
    /// Postgres never truncates one into another table's name. The loaders enforce the
    /// same rules; this is the store's own check.
    /// </summary>
    private static void CheckIdentifier(string name, string what)
    {
        bool plain = name.Length is > 0 and <= 63 && name[0] is >= 'a' and <= 'z' && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
        if (!plain)
            throw new RuntimeFailure("plant.invalid_identifier", $"A {what} name of the plant is not a plain lower-case Postgres name (letters, digits and underscores, starting with a letter, at most 63 characters including the table prefix). Shorten or rename it in the model and validate again. Nothing was created.");
    }

    public PlantRegistration? Registration(string simulation)
    {
        using var connection = Open();
        return Read(connection, null, simulation);
    }

    public IReadOnlyList<PlantRegistration> List()
    {
        using var connection = Open();
        using var command = new NpgsqlCommand($"{SelectRegistration} ORDER BY simulation", connection);
        using var reader = command.ExecuteReader();
        var all = new List<PlantRegistration>();
        while (reader.Read()) all.Add(Map(reader));
        return all;
    }

    /// <summary>Applies 2.0 engine changes (see <see cref="ApplyChanges(IPlantRuntimeModel, IReadOnlyList{PlantRecordChange}, DateTimeOffset, int)"/>).</summary>
    public int ApplyChanges(PlantModel model, IReadOnlyList<PlantRecordChange> changes, DateTimeOffset throughUtc, int perTransaction = 500) =>
        ApplyChanges(new LegacyPlantModel(model), changes, throughUtc, perTransaction);

    /// <summary>
    /// Applies changes with a sequence above the registration's applied_sequence
    /// and a time at or before throughUtc, in bounded transactions. Returns the
    /// number applied. Rows keep their simulated change time in modified_utc.
    /// Column types come from the model's own table list.
    /// </summary>
    public int ApplyChanges(IPlantRuntimeModel model, IReadOnlyList<PlantRecordChange> changes, DateTimeOffset throughUtc, int perTransaction = 500)
    {
        int applied = 0;
        var tables = model.Tables.ToDictionary(t => t.Purpose, StringComparer.Ordinal);
        using var connection = Open();
        while (true)
        {
            var registration = Read(connection, null, model.Simulation)
                ?? throw new RuntimeFailure("plant.not_admitted", "This simulation is not registered in flow_data_sim. Run plant build first.");
            var pending = changes.Where(c => c.Sequence > registration.AppliedSequence && c.Utc <= throughUtc)
                .OrderBy(c => c.Sequence).Take(perTransaction).ToList();
            if (pending.Count == 0) return applied;
            // The engine numbers changes 1, 2, 3 … with no gaps; anything else means
            // the stored model no longer reproduces the stored history.
            if (pending[0].Sequence != registration.AppliedSequence + 1)
                throw new RuntimeFailure("plant.history_mismatch", "The plant model no longer reproduces the history already written. Keep the stored model and anchor; never edit them in place.");
            using var transaction = connection.BeginTransaction();
            foreach (var change in pending) Apply(connection, transaction, model.TablePrefix, tables, change);
            using (var progress = new NpgsqlCommand("UPDATE flowsim_simulations SET applied_sequence = @n WHERE simulation = @s AND applied_sequence = @o", connection, transaction))
            {
                progress.Parameters.AddWithValue("n", pending[^1].Sequence);
                progress.Parameters.AddWithValue("s", model.Simulation);
                progress.Parameters.AddWithValue("o", registration.AppliedSequence);
                if (progress.ExecuteNonQuery() != 1)
                    throw new RuntimeFailure("plant.concurrent_writer", "Another process advanced this simulation at the same time. Run one plant host per simulation; nothing from this attempt was committed.");
            }
            transaction.Commit();
            applied += pending.Count;
        }
    }

    private static void Apply(NpgsqlConnection connection, NpgsqlTransaction transaction, string prefix, IReadOnlyDictionary<string, PlantTable> tables, PlantRecordChange change)
    {
        if (!tables.TryGetValue(change.Table, out var table))
            throw OutsideSchema(change);
        var types = table.Columns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
        if (change.Columns.Keys.Any(c => !types.ContainsKey(c))) throw OutsideSchema(change);
        string name = Quote(prefix + table.Purpose);
        using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
        int index = 0;
        string Parameter(object? value, string type)
        {
            string p = "p" + index++;
            command.Parameters.AddWithValue(p, ToDatabase(value, type));
            return "@" + p;
        }
        if (change.Operation == "insert")
        {
            var columns = change.Columns.Keys.ToList();
            var values = columns.Select(c => Parameter(change.Columns[c], types[c])).ToList();
            command.CommandText = $"INSERT INTO {name} ({string.Join(", ", columns.Select(Quote))}, modified_utc) VALUES ({string.Join(", ", values)}, {Parameter(change.Utc, "timestamptz")})";
            command.ExecuteNonQuery();
            return;
        }
        var sets = change.Columns.Select(c => $"{Quote(c.Key)} = {Parameter(c.Value, types[c.Key])}").ToList();
        sets.Add($"modified_utc = {Parameter(change.Utc, "timestamptz")}");
        command.CommandText = $"UPDATE {name} SET {string.Join(", ", sets)} WHERE {Quote(table.Key)} = {Parameter(KeyValue(change.Key, types[table.Key]), types[table.Key])}";
        if (command.ExecuteNonQuery() != 1)
            throw new RuntimeFailure("plant.row_missing", "An update found no row to change. The table may have been edited outside the simulator; restore it or remove and rebuild the simulation.");
    }

    private static RuntimeFailure OutsideSchema(PlantRecordChange change) => new("plant.change_outside_schema",
        $"Engine change {change.Sequence} writes a table or column the plant did not create. This is a simulator defect: nothing from this transaction was committed. Report it with the plant's model; removing and rebuilding the plant will not help.");

    /// <summary>The change log carries keys as text; a 3.0 domain table may key on a whole number (bigint).</summary>
    private static object KeyValue(string key, string type) =>
        type == "bigint" && long.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long number) ? number : key;

    private static object ToDatabase(object? value, string type) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset time => time.ToUniversalTime(),
        double number when type == "numeric" => (decimal)Math.Round(number, 6),
        double number => (long)Math.Round(number),
        int whole when type == "numeric" => (decimal)whole,
        int whole => (long)whole,
        long whole when type == "numeric" => (decimal)whole,
        _ => value
    };

    // ---------------- Historian progress ----------------

    /// <summary>Records the intent to publish tag points through untilUtc, before sending them.</summary>
    public void BeginSending(string simulation, DateTimeOffset untilUtc) =>
        Progress(simulation, "UPDATE flowsim_simulations SET sending_until_utc = @u WHERE simulation = @s AND sending_until_utc IS NULL", untilUtc);

    /// <summary>Records that the publish through untilUtc completed.</summary>
    public void CompleteSending(string simulation, DateTimeOffset untilUtc) =>
        Progress(simulation, "UPDATE flowsim_simulations SET tag_cursor_utc = @u, sending_until_utc = NULL WHERE simulation = @s AND sending_until_utc = @u", untilUtc);

    /// <summary>
    /// After a crash or power loss between intent and completion, the batch's
    /// acceptance is unknown. Plant tags are deterministic (the same tag, time
    /// and value every time), so sending the batch again is harmless: the
    /// intent is cleared, the cursor stays where it was, and the next cycle
    /// resends the batch. Counted in uncertain_batches. (Owner decision,
    /// November 22, 2026: resend for plant simulations.)
    /// </summary>
    public bool ResendInterruptedBatch(string simulation)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand("UPDATE flowsim_simulations SET sending_until_utc = NULL, uncertain_batches = uncertain_batches + 1 WHERE simulation = @s AND sending_until_utc IS NOT NULL", connection);
        command.Parameters.AddWithValue("s", simulation);
        return command.ExecuteNonQuery() == 1;
    }

    // ---------------- engine snapshots ----------------

    private volatile bool snapshotTableReady;
    private bool snapshotEngineColumn;

    /// <summary>
    /// The latest engine snapshot of each simulation. The writer owns the
    /// registry, so the table is created on first use, also in databases
    /// bootstrapped before snapshots existed. Deleting a simulation's
    /// registration deletes its snapshot.
    ///
    /// The engine column (3.0) names the engine that wrote the snapshot, so a
    /// 2.0 and a 3.0 engine version number can never be mistaken for each other.
    /// It is added when missing, like the registry columns; when this role does
    /// not own the table, 2.0 snapshots keep working without it and 3.0 plants
    /// get plant.registry_upgrade_needed.
    /// </summary>
    private void EnsureSnapshotTable(NpgsqlConnection connection)
    {
        if (snapshotTableReady) return;
        using (var transaction = connection.BeginTransaction())
        {
            Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('flowsim-admission'))");
            Execute(connection, transaction, """
                CREATE TABLE IF NOT EXISTS flowsim_snapshots (
                  simulation      text PRIMARY KEY REFERENCES flowsim_simulations (simulation) ON DELETE CASCADE,
                  at_utc          timestamptz NOT NULL,
                  engine_version  integer NOT NULL,
                  model_sha256    text NOT NULL,
                  change_sequence bigint NOT NULL,
                  state           text NOT NULL,
                  state_sha256    text NOT NULL,
                  saved_utc       timestamptz NOT NULL DEFAULT now(),
                  engine          text NOT NULL DEFAULT 'plant')
                """);
            transaction.Commit();
        }
        snapshotEngineColumn = CountColumns(connection, null, "flowsim_snapshots", ["engine"]) == 1;
        if (!snapshotEngineColumn)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('flowsim-admission'))");
                Execute(connection, transaction, "ALTER TABLE flowsim_snapshots ADD COLUMN IF NOT EXISTS engine text NOT NULL DEFAULT 'plant'");
                transaction.Commit();
                snapshotEngineColumn = true;
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                transaction.Rollback();
            }
        }
        snapshotTableReady = true;
    }

    /// <summary>Saves a 2.0 engine snapshot (see <see cref="SaveSnapshot(PlantRegistration, RuntimeSnapshot)"/>).</summary>
    public void SaveSnapshot(PlantRegistration registration, PlantSnapshot snapshot) =>
        SaveSnapshot(registration, new RuntimeSnapshot(snapshot.EngineVersion, snapshot.AtUtc, snapshot.ChangeSequence, snapshot.State));

    /// <summary>
    /// Saves (replaces) the simulation's snapshot, labelled with the registration's engine.
    /// Only call once rows and tags are delivered through its time.
    /// </summary>
    public void SaveSnapshot(PlantRegistration registration, RuntimeSnapshot snapshot)
    {
        using var connection = Open();
        EnsureSnapshotTable(connection);
        if (!snapshotEngineColumn && registration.Engine != PlantEngines.Plant) throw RegistryUpgradeNeeded();
        string engineColumn = snapshotEngineColumn ? ", engine" : "", engineValue = snapshotEngineColumn ? ", @e" : "",
            engineUpdate = snapshotEngineColumn ? ", engine = EXCLUDED.engine" : "";
        using var command = new NpgsqlCommand($"""
            INSERT INTO flowsim_snapshots (simulation, at_utc, engine_version, model_sha256, change_sequence, state, state_sha256, saved_utc{engineColumn})
            VALUES (@s, @a, @v, @m, @c, @t, @h, now(){engineValue})
            ON CONFLICT (simulation) DO UPDATE SET at_utc = EXCLUDED.at_utc, engine_version = EXCLUDED.engine_version,
              model_sha256 = EXCLUDED.model_sha256, change_sequence = EXCLUDED.change_sequence, state = EXCLUDED.state,
              state_sha256 = EXCLUDED.state_sha256, saved_utc = EXCLUDED.saved_utc{engineUpdate}
            """, connection);
        command.Parameters.AddWithValue("s", registration.Simulation);
        command.Parameters.AddWithValue("a", snapshot.AtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("v", snapshot.EngineVersion);
        command.Parameters.AddWithValue("m", registration.ModelSha256);
        command.Parameters.AddWithValue("c", snapshot.ChangeSequence);
        command.Parameters.AddWithValue("t", snapshot.State);
        command.Parameters.AddWithValue("h", Sha256(snapshot.State));
        if (snapshotEngineColumn) command.Parameters.AddWithValue("e", registration.Engine);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The stored snapshot, or null with the reason it cannot be used. A
    /// snapshot is used only when it was written by the plant's own engine, in
    /// this engine version, for this exact model, is intact, and lies within
    /// what was already delivered; otherwise the plant replays from its start,
    /// which is always correct.
    /// </summary>
    public (RuntimeSnapshot? Snapshot, string? Ignored) LoadSnapshot(PlantRegistration registration, DateTimeOffset? deliveredThroughUtc)
    {
        using var connection = Open();
        EnsureSnapshotTable(connection);
        if (!snapshotEngineColumn && registration.Engine != PlantEngines.Plant) throw RegistryUpgradeNeeded();
        string engine = snapshotEngineColumn ? "engine" : "'plant'";
        using var command = new NpgsqlCommand($"SELECT at_utc, engine_version, model_sha256, change_sequence, state, state_sha256, {engine} FROM flowsim_snapshots WHERE simulation = @s", connection);
        command.Parameters.AddWithValue("s", registration.Simulation);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null);
        var snapshot = new RuntimeSnapshot(reader.GetInt32(1), reader.GetFieldValue<DateTimeOffset>(0).ToUniversalTime(), reader.GetInt64(3), reader.GetString(4));
        int expected = PlantRuntimeModels.SnapshotVersionOf(registration.Engine);
        if (reader.GetString(6) != registration.Engine) return (null, $"it was written by the {reader.GetString(6)} engine, and this plant runs on the {registration.Engine} engine");
        if (!PlantRuntimeModels.CanResumeFrom(registration.Engine, snapshot.EngineVersion)) return (null, $"it was written by engine version {snapshot.EngineVersion}, and this is version {expected}");
        if (reader.GetString(2) != registration.ModelSha256) return (null, "it belongs to a different model");
        if (reader.GetString(5) != Sha256(snapshot.State)) return (null, "its state is damaged");
        if (snapshot.ChangeSequence > registration.AppliedSequence) return (null, "it is ahead of the rows in the database");
        if (deliveredThroughUtc is { } delivered && snapshot.AtUtc > delivered) return (null, "it is ahead of the tags in Historian");
        return (snapshot, null);
    }

    /// <summary>The time of the stored snapshot, for status; null when there is none.</summary>
    public DateTimeOffset? SnapshotUtc(string simulation)
    {
        using var connection = Open();
        EnsureSnapshotTable(connection);
        using var command = new NpgsqlCommand("SELECT at_utc FROM flowsim_snapshots WHERE simulation = @s", connection);
        command.Parameters.AddWithValue("s", simulation);
        return command.ExecuteScalar() is DateTime time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null;
    }

    private void Progress(string simulation, string sql, DateTimeOffset untilUtc)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("s", simulation);
        command.Parameters.AddWithValue("u", untilUtc.ToUniversalTime());
        if (command.ExecuteNonQuery() != 1)
            throw new RuntimeFailure("plant.progress_conflict", "Tag delivery progress changed unexpectedly. Run one plant host per simulation and inspect plant status.");
    }

    /// <summary>
    /// Holds a session-level advisory lock for one simulation while its host runs,
    /// so two hosts can never deliver the same plant. Dispose releases it.
    /// </summary>
    public IDisposable LockSimulation(string simulation)
    {
        var connection = Open();
        using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext('flowsim-host:' || @s))", connection);
        command.Parameters.AddWithValue("s", simulation);
        if (command.ExecuteScalar() is not true)
        {
            connection.Dispose();
            throw new RuntimeFailure("plant.host_running", "Another plant host is already running this simulation. Stop it first; one host per simulation.");
        }
        return new HostLock(connection, simulation);
    }

    /// <summary>
    /// Releases the host lock explicitly before returning the connection. A
    /// pooled connection keeps its session (and so its advisory locks) until
    /// the pool reuses it, so merely disposing it would leave the plant looking
    /// "running elsewhere" to a host started again in the same process.
    /// </summary>
    private sealed class HostLock(NpgsqlConnection connection, string simulation) : IDisposable
    {
        private bool released;

        public void Dispose()
        {
            if (released) return;
            released = true;
            try
            {
                using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtext('flowsim-host:' || @s))", connection);
                unlock.Parameters.AddWithValue("s", simulation);
                unlock.ExecuteNonQuery();
            }
            catch (Exception error) when (error is NpgsqlException or InvalidOperationException)
            {
                // The connection is broken, so its session (and the lock) is gone with it.
                NpgsqlConnection.ClearPool(connection);
            }
            finally { connection.Dispose(); }
        }
    }

    /// <summary>
    /// True when some session holds the simulation's host lock (another process
    /// or container is delivering it). Reads pg_locks without taking the lock,
    /// so asking never blocks or disturbs the host that owns it. The key split
    /// matches pg_try_advisory_lock(bigint): high 32 bits in classid, low 32 in
    /// objid, objsubid 1.
    /// </summary>
    public bool IsHostRunning(string simulation)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand("""
            WITH k AS (SELECT hashtext('flowsim-host:' || @s)::bigint AS key)
            SELECT EXISTS (SELECT 1 FROM pg_locks, k
              WHERE locktype = 'advisory' AND granted AND objsubid = 1
                AND classid = ((key >> 32) & 4294967295)::oid AND objid = (key & 4294967295)::oid
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))
            """, connection);
        command.Parameters.AddWithValue("s", simulation);
        return command.ExecuteScalar() is true;
    }

    // ---------------- removal ----------------

    /// <summary>
    /// Drops this simulation's tables and registration, and nothing else. A plant whose
    /// registration records its tables (tables_json, every plant admitted since 3.0)
    /// drops exactly those; an older 2.0 plant drops the 2.0 tables with its prefix that
    /// exist. Every name is checked to carry the plant's own prefix before anything is
    /// dropped, all in one transaction.
    /// </summary>
    public int Remove(string simulation)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var registration = Read(connection, transaction, simulation)
            ?? throw new RuntimeFailure("plant.not_admitted", "No simulation with this name is registered. Nothing was removed.");
        var names = RecordedTables(registration)
            ?? PlantSchema.AllTables.Select(t => registration.TablePrefix + t.Purpose).ToList();
        if (names.Any(n => !n.StartsWith(registration.TablePrefix, StringComparison.Ordinal)))
            throw new RuntimeFailure("plant.registry_damaged", "The registry lists a table without this plant's prefix, so nothing was removed. The registry row was edited by hand; check flowsim_simulations.tables_json for this plant.");
        foreach (var name in names) CheckIdentifier(name, "table");
        int dropped = 0;
        foreach (var name in names)
        {
            using (var exists = new NpgsqlCommand("SELECT to_regclass(@t) IS NOT NULL", connection, transaction))
            {
                exists.Parameters.AddWithValue("t", "public." + Quote(name));
                if (exists.ExecuteScalar() is not true) continue;
            }
            Execute(connection, transaction, $"DROP TABLE {Quote(name)}");
            dropped++;
        }
        using (var delete = new NpgsqlCommand("DELETE FROM flowsim_simulations WHERE simulation = @s", connection, transaction))
        {
            delete.Parameters.AddWithValue("s", simulation);
            delete.ExecuteNonQuery();
        }
        transaction.Commit();
        return dropped;
    }

    /// <summary>The physical tables recorded at admission, or null when none were recorded (2.0 plants admitted before 3.0).</summary>
    public static IReadOnlyList<string>? RecordedTables(PlantRegistration registration)
    {
        if (registration.TablesJson is null) return null;
        try { return JsonSerializer.Deserialize<List<string>>(registration.TablesJson) ?? throw new JsonException("null"); }
        catch (JsonException)
        {
            throw new RuntimeFailure("plant.registry_damaged", "The registry's list of this plant's tables (tables_json) is not a JSON array of names, so nothing was changed. The registry row was edited by hand; restore it or ask the database owner to fix it.");
        }
    }

    /// <summary>
    /// Runs one SELECT in a READ ONLY transaction with a 5-second statement
    /// timeout and returns at most maxRows rows, for the page's plant browser.
    /// The caller builds the SQL from schema identifiers only and passes every
    /// value as a parameter. Timestamps come back as UTC DateTimeOffset and
    /// SQL NULL as null. The transaction is always rolled back.
    /// </summary>
    public (IReadOnlyList<string> Columns, IReadOnlyList<object?[]> Rows) ReadOnlyQuery(
        string sql, IReadOnlyList<NpgsqlParameter> parameters, int maxRows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        try
        {
            Execute(connection, transaction, "SET TRANSACTION READ ONLY");
            Execute(connection, transaction, "SET LOCAL statement_timeout = '5s'");
            using var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var parameter in parameters) command.Parameters.Add(parameter);
            using var reader = command.ExecuteReader();
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<object?[]>();
            while (rows.Count < maxRows && reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (int i = 0; i < row.Length; i++)
                {
                    object value = reader.GetValue(i);
                    row[i] = value switch
                    {
                        DBNull => null,
                        DateTime time => new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)),
                        _ => value
                    };
                }
                rows.Add(row);
            }
            return (columns, rows);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.QueryCanceled)
        {
            throw new RuntimeFailure("browse.query_timeout", "The table query took longer than 5 seconds. Narrow the search or try again.");
        }
        finally
        {
            try { transaction.Rollback(); } catch (Exception error) when (error is NpgsqlException or InvalidOperationException) { /* connection already broken */ }
        }
    }

    // ---------------- helpers ----------------

    private const string RegistryColumns = "simulation, table_prefix, model_json, model_sha256, anchor_utc, start_utc, applied_sequence, tag_cursor_utc, sending_until_utc, uncertain_batches";

    /// <summary>The registry query; without the 3.0 columns (a role that cannot add them) every plant reads as engine "plant" with no recorded tables.</summary>
    private string SelectRegistration => registryColumns == true
        ? $"SELECT {RegistryColumns}, engine, tables_json FROM flowsim_simulations"
        : $"SELECT {RegistryColumns}, 'plant' AS engine, NULL::text AS tables_json FROM flowsim_simulations";

    /// <summary>
    /// Opens a connection; the first one also checks (and when needed adds) the 3.0
    /// registry columns, before any caller starts a transaction on it.
    /// </summary>
    private NpgsqlConnection Open()
    {
        NpgsqlConnection connection;
        try { connection = source.OpenConnection(); }
        catch (Exception error) when (error is NpgsqlException or TimeoutException)
        {
            throw new RuntimeFailure("plant.database_unavailable", "Could not connect to flow_data_sim. Check that the flow-data-sim-pg container is running, the host and port in FLOWSIM_PG_CONNECTION, and the credentials.");
        }
        if (registryColumns is null)
        {
            try { EnsureRegistryColumns(connection); }
            catch { connection.Dispose(); throw; }
        }
        return connection;
    }

    private PlantRegistration? Read(NpgsqlConnection connection, NpgsqlTransaction? transaction, string simulation)
    {
        using var command = new NpgsqlCommand($"{SelectRegistration} WHERE simulation = @s", connection, transaction);
        command.Parameters.AddWithValue("s", simulation);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static PlantRegistration Map(NpgsqlDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetInt64(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8), reader.GetInt64(9))
    {
        Engine = reader.GetString(10),
        TablesJson = reader.IsDBNull(11) ? null : reader.GetString(11)
    };

    private static void Execute(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection, transaction);
        command.ExecuteNonQuery();
    }

    /// <summary>Names come from validated prefixes, fixed 2.0 purposes and checked design names (CheckIdentifier); quoting is defense in depth.</summary>
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}
