using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IndustrialDataSim.Runtime;
using Npgsql;

namespace IndustrialDataSim.Interview;

/// <summary>
/// The life of one plant design (3.0, owner decision C1): drafted in stages,
/// reviewed, then offered to the user. Only <see cref="Approved"/> and
/// <see cref="Superseded"/> are set after the pipeline finished.
/// </summary>
public static class DesignStatus
{
    /// <summary>The staged model calls are running.</summary>
    public const string Drafting = "drafting";
    /// <summary>The design is complete and the realism review is running.</summary>
    public const string Reviewing = "reviewing";
    /// <summary>Reviewed and checked by the engine; shown to the user.</summary>
    public const string Ready = "ready";
    /// <summary>The user approved this design and a plant was built from it.</summary>
    public const string Approved = "approved";
    /// <summary>A later design replaced this one. It stays readable and reusable.</summary>
    public const string Superseded = "superseded";
    /// <summary>The pipeline stopped; the stages say where and why.</summary>
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Drafting, Reviewing, Ready, Approved, Superseded, Failed];
}

/// <summary>A design without its stages and reviews: what lists show.</summary>
public sealed record DesignSummary(Guid Id, Guid InterviewId, string Simulation, int Version, string Status,
    DateTimeOffset CreatedUtc, string? DesignSha256, Guid? BasedOn, string? Notes)
{
    /// <summary>The design's site.industry once its JSON is stored (lists show it); null before.</summary>
    public string? Industry { get; init; }

    /// <summary>site.industry of a design document, or null when it has none or does not parse.</summary>
    public static string? IndustryOf(string? designJson)
    {
        if (designJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(designJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("site", out var site) &&
                   site.ValueKind == JsonValueKind.Object && site.TryGetProperty("industry", out var industry) && industry.ValueKind == JsonValueKind.String
                ? industry.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// One model call of the design pipeline as it happened. <see cref="Attempt"/>
/// counts calls of the same stage (a repaired stage is attempt 2, 3, ...);
/// <see cref="Sequence"/> is the order across all stages of the design.
/// </summary>
public sealed record DesignStageRecord(Guid DesignId, int Sequence, string Stage, int Attempt, DateTimeOffset StartedUtc,
    DateTimeOffset? FinishedUtc, string? InputJson, string? OutputJson, string? ErrorsJson, string? UsageJson);

/// <summary>What the pipeline hands the store for one stage. The store assigns the sequence and attempt.</summary>
public sealed record DesignStageInput(string Stage, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc,
    string? InputJson, string? OutputJson, string? ErrorsJson, string? UsageJson);

/// <summary>One round of the realism review. <see cref="Round"/> starts at 1.</summary>
public sealed record DesignReviewRecord(Guid DesignId, int Round, string FindingsJson, string Verdict, string? UsageJson, DateTimeOffset CreatedUtc);

/// <summary>A design with its full history.</summary>
public sealed record DesignRecord(DesignSummary Summary, string? DesignJson, IReadOnlyList<DesignStageRecord> Stages, IReadOnlyList<DesignReviewRecord> Reviews);

/// <summary>
/// Persistence for plant designs: every stage, every review round and every
/// version, so a design can be inspected later or used as the start of a new
/// plant (<c>based_on</c>).
///
/// Content contract (callers): the JSON texts hold model inputs and outputs,
/// never credentials or tokens, and uploaded files are referenced by
/// attachment id (flowsim_interview_attachments), never copied in. The store
/// checks that every JSON text parses and stays within its size limit.
/// Stages and reviews are append-only.
/// </summary>
public interface IDesignStore
{
    /// <summary>
    /// Starts a design for an interview with status drafting. The version is
    /// one more than the interview's highest so far (the first is 1).
    /// <paramref name="basedOn"/> names an existing design this one starts from.
    /// </summary>
    DesignSummary Create(Guid id, Guid interviewId, string simulation, DateTimeOffset createdUtc, Guid? basedOn = null, string? notes = null);
    /// <summary>Appends one stage call; returns it with its sequence and attempt.</summary>
    DesignStageRecord AppendStage(Guid designId, DesignStageInput stage);
    /// <summary>Appends one review round; returns it with its round number.</summary>
    DesignReviewRecord AppendReview(Guid designId, string findingsJson, string verdict, string? usageJson, DateTimeOffset createdUtc);
    /// <summary>
    /// Ends a pipeline step: stores the design JSON (and its SHA-256) when
    /// given and moves the status from drafting or reviewing to reviewing,
    /// ready or failed.
    /// </summary>
    DesignSummary Finish(Guid designId, string status, string? designJson, string? notes = null);
    /// <summary>Marks a ready design approved. False when it is not ready (nothing changes then).</summary>
    bool MarkApproved(Guid designId);
    /// <summary>Marks a ready or approved design superseded. False when it is in any other status.</summary>
    bool MarkSuperseded(Guid designId);
    DesignRecord? Get(Guid designId);
    /// <summary>The interview's designs, oldest version first.</summary>
    IReadOnlyList<DesignSummary> ListByInterview(Guid interviewId);
    /// <summary>The most recent designs of every interview (for reuse), newest first, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<DesignSummary> ListAll(int limit = 200);
}

/// <summary>Input checks and limits shared by both stores, so they fail the same way.</summary>
internal static class DesignStoreRules
{
    public const int MaxDesignBytes = 4 * 1024 * 1024;
    public const int MaxStageJsonBytes = 2 * 1024 * 1024;
    public const int MaxNameLength = 64;
    public const int MaxNotesLength = 4000;
    public const int MaxListLimit = 1000;

    public static RuntimeFailure NotFound() => new("design_store.not_found",
        "The design does not exist in flow_data_sim. List the interview's designs and use one of their ids.");

    public static void CheckName(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxNameLength)
            throw new RuntimeFailure("design_store.invalid_input", $"{field} must be 1 to {MaxNameLength} characters.");
    }

    public static void CheckNotes(string? notes)
    {
        if (notes is { Length: > MaxNotesLength })
            throw new RuntimeFailure("design_store.invalid_input", $"notes must be at most {MaxNotesLength} characters.");
    }

    /// <summary>Null is allowed; anything else must be one JSON value within the limit.</summary>
    public static void CheckJson(string? json, string field, int limit)
    {
        if (json is null) return;
        if (Encoding.UTF8.GetByteCount(json) > limit)
            throw new RuntimeFailure("design_store.too_large", $"{field} exceeds {limit} bytes. Store a smaller value; refer to uploaded files by attachment id instead of copying them.");
        try { using var _ = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 }); }
        catch (JsonException)
        {
            throw new RuntimeFailure("design_store.invalid_json", $"{field} is not valid JSON. Store the model output as parsed and re-serialized JSON.");
        }
    }

    public static void CheckStage(DesignStageInput stage)
    {
        CheckName(stage.Stage, "stage");
        if (stage.FinishedUtc is { } finished && finished < stage.StartedUtc)
            throw new RuntimeFailure("design_store.invalid_input", "finishedUtc must not be before startedUtc for a design stage.");
        CheckJson(stage.InputJson, "inputJson", MaxStageJsonBytes);
        CheckJson(stage.OutputJson, "outputJson", MaxStageJsonBytes);
        CheckJson(stage.ErrorsJson, "errorsJson", MaxStageJsonBytes);
        CheckJson(stage.UsageJson, "usageJson", MaxStageJsonBytes);
    }

    public static void CheckFinish(string status, string? designJson, string? notes)
    {
        if (status is not (DesignStatus.Reviewing or DesignStatus.Ready or DesignStatus.Failed))
            throw new RuntimeFailure("design_store.invalid_status", "Finish takes status reviewing, ready or failed. Use MarkApproved or MarkSuperseded for the later statuses.");
        if (status == DesignStatus.Ready && designJson is null)
            throw new RuntimeFailure("design_store.invalid_input", "A ready design needs its design JSON.");
        CheckJson(designJson, "designJson", MaxDesignBytes);
        CheckNotes(notes);
    }

    public static string Sha256(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}

/// <summary>
/// Designs in the shared flow_data_sim database, in simulator-owned tables
/// that no simulation prefix can claim, created on first use under the
/// admission lock like the interview tables:
/// flowsim_designs (one row per design version), flowsim_design_stages (every
/// stage call, append-only) and flowsim_design_reviews (every review round).
///
/// interview_id deliberately has no foreign key: a design stays readable and
/// reusable as a starting point even if its interview is removed later.
/// JSON is stored as text, not jsonb, so it is read back byte for byte and the
/// stored SHA-256 matches.
/// </summary>
public sealed class PostgresDesignStore : IDesignStore, IDisposable
{
    private readonly NpgsqlDataSource source;
    private bool tablesReady;

    public PostgresDesignStore(string connectionString) => source = NpgsqlDataSource.Create(connectionString);

    /// <summary>Reads FLOWSIM_PG_CONNECTION, like the interview store. It is never logged or echoed.</summary>
    public static PostgresDesignStore FromEnvironment()
    {
        string? connection = Environment.GetEnvironmentVariable("FLOWSIM_PG_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
            throw new RuntimeFailure("design_store.database_unconfigured", "Set FLOWSIM_PG_CONNECTION to the flow_data_sim connection string (for example in the private env file passed with --env-file). Designs are saved there so they can be reviewed and reused.");
        return new PostgresDesignStore(connection);
    }

    public void Dispose() => source.Dispose();

    private NpgsqlConnection Open()
    {
        NpgsqlConnection connection;
        try { connection = source.OpenConnection(); }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            throw new RuntimeFailure("design_store.database_unreachable", "Could not open the flow_data_sim database to read or save a design. Check FLOWSIM_PG_CONNECTION and that the Postgres container is running.");
        }
        EnsureTables(connection);
        return connection;
    }

    private void EnsureTables(NpgsqlConnection connection)
    {
        if (tablesReady) return;
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "SELECT pg_advisory_xact_lock(hashtext('flowsim-admission'))");
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS flowsim_designs (
              id                  uuid PRIMARY KEY,
              interview_id        uuid NOT NULL,
              simulation          text NOT NULL,
              version             integer NOT NULL,
              status              text NOT NULL CHECK (status IN ('drafting', 'reviewing', 'ready', 'approved', 'superseded', 'failed')),
              created_utc         timestamptz NOT NULL,
              design_json         text,
              design_sha256       text,
              based_on            uuid REFERENCES flowsim_designs (id) ON DELETE SET NULL,
              notes               text,
              UNIQUE (interview_id, version))
            """);
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS flowsim_design_stages (
              design_id           uuid NOT NULL REFERENCES flowsim_designs (id) ON DELETE CASCADE,
              seq                 integer NOT NULL,
              stage               text NOT NULL,
              attempt             integer NOT NULL,
              started_utc         timestamptz NOT NULL,
              finished_utc        timestamptz,
              input_json          text,
              output_json         text,
              errors_json         text,
              usage_json          text,
              PRIMARY KEY (design_id, seq),
              UNIQUE (design_id, stage, attempt))
            """);
        Execute(connection, transaction, """
            CREATE TABLE IF NOT EXISTS flowsim_design_reviews (
              design_id           uuid NOT NULL REFERENCES flowsim_designs (id) ON DELETE CASCADE,
              round               integer NOT NULL,
              findings_json       text NOT NULL,
              verdict             text NOT NULL,
              usage_json          text,
              created_utc         timestamptz NOT NULL,
              PRIMARY KEY (design_id, round))
            """);
        Execute(connection, transaction, "CREATE INDEX IF NOT EXISTS flowsim_designs_created ON flowsim_designs (created_utc DESC)");
        transaction.Commit();
        tablesReady = true;
    }

    public DesignSummary Create(Guid id, Guid interviewId, string simulation, DateTimeOffset createdUtc, Guid? basedOn = null, string? notes = null)
    {
        DesignStoreRules.CheckName(simulation, "simulation");
        DesignStoreRules.CheckNotes(notes);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        // Serializes version numbering per interview without locking any table.
        using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('flowsim-design:' || @i::text))", connection, transaction))
        {
            lockCommand.Parameters.AddWithValue("i", interviewId);
            lockCommand.ExecuteNonQuery();
        }
        if (basedOn is { } parent)
        {
            using var exists = new NpgsqlCommand("SELECT 1 FROM flowsim_designs WHERE id = @p", connection, transaction);
            exists.Parameters.AddWithValue("p", parent);
            if (exists.ExecuteScalar() is null)
                throw new RuntimeFailure("design_store.based_on_missing", "basedOn names a design that does not exist. List the stored designs and pass one of their ids, or leave basedOn empty.");
        }
        int version;
        using (var next = new NpgsqlCommand("SELECT COALESCE(MAX(version), 0) + 1 FROM flowsim_designs WHERE interview_id = @i", connection, transaction))
        {
            next.Parameters.AddWithValue("i", interviewId);
            version = Convert.ToInt32(next.ExecuteScalar());
        }
        using (var insert = new NpgsqlCommand("""
            INSERT INTO flowsim_designs (id, interview_id, simulation, version, status, created_utc, based_on, notes)
            VALUES (@d, @i, @s, @v, @st, @c, @b, @n)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("d", id);
            insert.Parameters.AddWithValue("i", interviewId);
            insert.Parameters.AddWithValue("s", simulation);
            insert.Parameters.AddWithValue("v", version);
            insert.Parameters.AddWithValue("st", DesignStatus.Drafting);
            insert.Parameters.AddWithValue("c", createdUtc.ToUniversalTime());
            insert.Parameters.AddWithValue("b", (object?)basedOn ?? DBNull.Value);
            insert.Parameters.AddWithValue("n", (object?)notes ?? DBNull.Value);
            try { insert.ExecuteNonQuery(); }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new RuntimeFailure("design_store.duplicate", "A design with this id already exists. Create each design with a new id.");
            }
        }
        transaction.Commit();
        return new DesignSummary(id, interviewId, simulation, version, DesignStatus.Drafting, createdUtc.ToUniversalTime(), null, basedOn, notes);
    }

    public DesignStageRecord AppendStage(Guid designId, DesignStageInput stage)
    {
        DesignStoreRules.CheckStage(stage);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        LockDesign(connection, transaction, designId);
        int sequence, attempt;
        using (var next = new NpgsqlCommand("""
            SELECT COALESCE(MAX(seq), 0) + 1, COALESCE(MAX(attempt) FILTER (WHERE stage = @s), 0) + 1
            FROM flowsim_design_stages WHERE design_id = @d
            """, connection, transaction))
        {
            next.Parameters.AddWithValue("d", designId);
            next.Parameters.AddWithValue("s", stage.Stage);
            using var reader = next.ExecuteReader();
            reader.Read();
            sequence = reader.GetInt32(0);
            attempt = reader.GetInt32(1);
        }
        using (var insert = new NpgsqlCommand("""
            INSERT INTO flowsim_design_stages (design_id, seq, stage, attempt, started_utc, finished_utc, input_json, output_json, errors_json, usage_json)
            VALUES (@d, @q, @s, @a, @st, @f, @in, @out, @err, @u)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("d", designId);
            insert.Parameters.AddWithValue("q", sequence);
            insert.Parameters.AddWithValue("s", stage.Stage);
            insert.Parameters.AddWithValue("a", attempt);
            insert.Parameters.AddWithValue("st", stage.StartedUtc.ToUniversalTime());
            insert.Parameters.AddWithValue("f", (object?)stage.FinishedUtc?.ToUniversalTime() ?? DBNull.Value);
            insert.Parameters.AddWithValue("in", (object?)stage.InputJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("out", (object?)stage.OutputJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("err", (object?)stage.ErrorsJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("u", (object?)stage.UsageJson ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return new DesignStageRecord(designId, sequence, stage.Stage, attempt, stage.StartedUtc.ToUniversalTime(), stage.FinishedUtc?.ToUniversalTime(),
            stage.InputJson, stage.OutputJson, stage.ErrorsJson, stage.UsageJson);
    }

    public DesignReviewRecord AppendReview(Guid designId, string findingsJson, string verdict, string? usageJson, DateTimeOffset createdUtc)
    {
        DesignStoreRules.CheckName(verdict, "verdict");
        if (findingsJson is null) throw new RuntimeFailure("design_store.invalid_input", "findingsJson is required for a review round; store [] when the review found nothing.");
        DesignStoreRules.CheckJson(findingsJson, "findingsJson", DesignStoreRules.MaxStageJsonBytes);
        DesignStoreRules.CheckJson(usageJson, "usageJson", DesignStoreRules.MaxStageJsonBytes);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        LockDesign(connection, transaction, designId);
        int round;
        using (var next = new NpgsqlCommand("SELECT COALESCE(MAX(round), 0) + 1 FROM flowsim_design_reviews WHERE design_id = @d", connection, transaction))
        {
            next.Parameters.AddWithValue("d", designId);
            round = Convert.ToInt32(next.ExecuteScalar());
        }
        using (var insert = new NpgsqlCommand("""
            INSERT INTO flowsim_design_reviews (design_id, round, findings_json, verdict, usage_json, created_utc)
            VALUES (@d, @r, @f, @v, @u, @c)
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("d", designId);
            insert.Parameters.AddWithValue("r", round);
            insert.Parameters.AddWithValue("f", findingsJson);
            insert.Parameters.AddWithValue("v", verdict);
            insert.Parameters.AddWithValue("u", (object?)usageJson ?? DBNull.Value);
            insert.Parameters.AddWithValue("c", createdUtc.ToUniversalTime());
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return new DesignReviewRecord(designId, round, findingsJson, verdict, usageJson, createdUtc.ToUniversalTime());
    }

    public DesignSummary Finish(Guid designId, string status, string? designJson, string? notes = null)
    {
        DesignStoreRules.CheckFinish(status, designJson, notes);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        string current = LockDesign(connection, transaction, designId);
        if (current is not (DesignStatus.Drafting or DesignStatus.Reviewing))
            throw new RuntimeFailure("design_store.invalid_status", $"The design is {current}; only a drafting or reviewing design can be finished. Create a new design version instead.");
        // A null designJson or notes keeps what is stored (a failed stage need not erase an earlier draft).
        using (var update = new NpgsqlCommand("""
            UPDATE flowsim_designs SET status = @s,
              design_json = COALESCE(@j, design_json), design_sha256 = COALESCE(@h, design_sha256), notes = COALESCE(@n, notes)
            WHERE id = @d
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("d", designId);
            update.Parameters.AddWithValue("s", status);
            update.Parameters.Add(new NpgsqlParameter("j", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)designJson ?? DBNull.Value });
            update.Parameters.Add(new NpgsqlParameter("h", NpgsqlTypes.NpgsqlDbType.Text) { Value = designJson is null ? DBNull.Value : DesignStoreRules.Sha256(designJson) });
            update.Parameters.Add(new NpgsqlParameter("n", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)notes ?? DBNull.Value });
            update.ExecuteNonQuery();
        }
        transaction.Commit();
        return Get(designId)!.Summary;
    }

    public bool MarkApproved(Guid designId) => Transition(designId, DesignStatus.Approved, [DesignStatus.Ready]);

    public bool MarkSuperseded(Guid designId) => Transition(designId, DesignStatus.Superseded, [DesignStatus.Ready, DesignStatus.Approved]);

    private bool Transition(Guid designId, string status, string[] from)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand("UPDATE flowsim_designs SET status = @s WHERE id = @d AND status = ANY(@f)", connection);
        command.Parameters.AddWithValue("d", designId);
        command.Parameters.AddWithValue("s", status);
        command.Parameters.AddWithValue("f", from);
        if (command.ExecuteNonQuery() == 1) return true;
        using var exists = new NpgsqlCommand("SELECT 1 FROM flowsim_designs WHERE id = @d", connection);
        exists.Parameters.AddWithValue("d", designId);
        if (exists.ExecuteScalar() is null) throw DesignStoreRules.NotFound();
        return false;
    }

    // The industry is read from the stored JSON in SQL so lists never load whole designs. design_json
    // is always valid JSON (DesignStoreRules.CheckJson); the json cast (not jsonb) avoids a rewrite.
    private const string SummaryColumns = "id, interview_id, simulation, version, status, created_utc, design_sha256, based_on, notes, " +
        "CASE WHEN design_json IS NULL THEN NULL ELSE design_json::json #>> '{site,industry}' END";

    private static DesignSummary ReadSummary(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4),
        reader.GetFieldValue<DateTimeOffset>(5).ToUniversalTime(), reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.IsDBNull(8) ? null : reader.GetString(8))
    { Industry = reader.IsDBNull(9) ? null : reader.GetString(9) };

    public DesignRecord? Get(Guid designId)
    {
        using var connection = Open();
        DesignSummary summary;
        string? designJson;
        using (var command = new NpgsqlCommand($"SELECT {SummaryColumns}, design_json FROM flowsim_designs WHERE id = @d", connection))
        {
            command.Parameters.AddWithValue("d", designId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            summary = ReadSummary(reader);
            designJson = reader.IsDBNull(10) ? null : reader.GetString(10);
        }
        var stages = new List<DesignStageRecord>();
        using (var command = new NpgsqlCommand("""
            SELECT seq, stage, attempt, started_utc, finished_utc, input_json, output_json, errors_json, usage_json
            FROM flowsim_design_stages WHERE design_id = @d ORDER BY seq
            """, connection))
        {
            command.Parameters.AddWithValue("d", designId);
            using var reader = command.ExecuteReader();
            string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            while (reader.Read())
                stages.Add(new DesignStageRecord(designId, reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2),
                    reader.GetFieldValue<DateTimeOffset>(3).ToUniversalTime(), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4).ToUniversalTime(),
                    Text(5), Text(6), Text(7), Text(8)));
        }
        var reviews = new List<DesignReviewRecord>();
        using (var command = new NpgsqlCommand("SELECT round, findings_json, verdict, usage_json, created_utc FROM flowsim_design_reviews WHERE design_id = @d ORDER BY round", connection))
        {
            command.Parameters.AddWithValue("d", designId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                reviews.Add(new DesignReviewRecord(designId, reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4).ToUniversalTime()));
        }
        return new DesignRecord(summary, designJson, stages, reviews);
    }

    public IReadOnlyList<DesignSummary> ListByInterview(Guid interviewId)
    {
        using var connection = Open();
        using var command = new NpgsqlCommand($"SELECT {SummaryColumns} FROM flowsim_designs WHERE interview_id = @i ORDER BY version", connection);
        command.Parameters.AddWithValue("i", interviewId);
        return ReadAll(command);
    }

    public IReadOnlyList<DesignSummary> ListAll(int limit = 200)
    {
        if (limit is < 1 or > DesignStoreRules.MaxListLimit)
            throw new RuntimeFailure("design_store.invalid_input", $"limit must be from 1 through {DesignStoreRules.MaxListLimit}.");
        using var connection = Open();
        using var command = new NpgsqlCommand($"SELECT {SummaryColumns} FROM flowsim_designs ORDER BY created_utc DESC, id LIMIT @l", connection);
        command.Parameters.AddWithValue("l", limit);
        return ReadAll(command);
    }

    private static List<DesignSummary> ReadAll(NpgsqlCommand command)
    {
        using var reader = command.ExecuteReader();
        var list = new List<DesignSummary>();
        while (reader.Read()) list.Add(ReadSummary(reader));
        return list;
    }

    /// <summary>Locks the design row so concurrent appenders take sequence numbers one after another. Returns its status.</summary>
    private static string LockDesign(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid designId)
    {
        using var command = new NpgsqlCommand("SELECT status FROM flowsim_designs WHERE id = @d FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("d", designId);
        return command.ExecuteScalar() as string ?? throw DesignStoreRules.NotFound();
    }

    private static void Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        using var command = new NpgsqlCommand(sql, connection, transaction);
        command.ExecuteNonQuery();
    }
}

/// <summary>An in-process store for tests and offline tools. Same rules and numbering as the Postgres store.</summary>
public sealed class InMemoryDesignStore : IDesignStore
{
    private sealed class Entry(DesignSummary summary)
    {
        public DesignSummary Summary = summary;
        public string? DesignJson;
        public readonly List<DesignStageRecord> Stages = [];
        public readonly List<DesignReviewRecord> Reviews = [];
    }

    private readonly Dictionary<Guid, Entry> designs = [];
    private readonly object gate = new();

    private Entry Find(Guid id) => designs.TryGetValue(id, out var entry) ? entry : throw DesignStoreRules.NotFound();

    public DesignSummary Create(Guid id, Guid interviewId, string simulation, DateTimeOffset createdUtc, Guid? basedOn = null, string? notes = null)
    {
        DesignStoreRules.CheckName(simulation, "simulation");
        DesignStoreRules.CheckNotes(notes);
        lock (gate)
        {
            if (designs.ContainsKey(id))
                throw new RuntimeFailure("design_store.duplicate", "A design with this id already exists. Create each design with a new id.");
            if (basedOn is { } parent && !designs.ContainsKey(parent))
                throw new RuntimeFailure("design_store.based_on_missing", "basedOn names a design that does not exist. List the stored designs and pass one of their ids, or leave basedOn empty.");
            int version = designs.Values.Where(d => d.Summary.InterviewId == interviewId).Select(d => d.Summary.Version).DefaultIfEmpty(0).Max() + 1;
            var summary = new DesignSummary(id, interviewId, simulation, version, DesignStatus.Drafting, createdUtc.ToUniversalTime(), null, basedOn, notes);
            designs.Add(id, new Entry(summary));
            return summary;
        }
    }

    public DesignStageRecord AppendStage(Guid designId, DesignStageInput stage)
    {
        DesignStoreRules.CheckStage(stage);
        lock (gate)
        {
            var entry = Find(designId);
            int attempt = entry.Stages.Count(s => s.Stage == stage.Stage) + 1;
            var record = new DesignStageRecord(designId, entry.Stages.Count + 1, stage.Stage, attempt, stage.StartedUtc.ToUniversalTime(),
                stage.FinishedUtc?.ToUniversalTime(), stage.InputJson, stage.OutputJson, stage.ErrorsJson, stage.UsageJson);
            entry.Stages.Add(record);
            return record;
        }
    }

    public DesignReviewRecord AppendReview(Guid designId, string findingsJson, string verdict, string? usageJson, DateTimeOffset createdUtc)
    {
        DesignStoreRules.CheckName(verdict, "verdict");
        if (findingsJson is null) throw new RuntimeFailure("design_store.invalid_input", "findingsJson is required for a review round; store [] when the review found nothing.");
        DesignStoreRules.CheckJson(findingsJson, "findingsJson", DesignStoreRules.MaxStageJsonBytes);
        DesignStoreRules.CheckJson(usageJson, "usageJson", DesignStoreRules.MaxStageJsonBytes);
        lock (gate)
        {
            var entry = Find(designId);
            var record = new DesignReviewRecord(designId, entry.Reviews.Count + 1, findingsJson, verdict, usageJson, createdUtc.ToUniversalTime());
            entry.Reviews.Add(record);
            return record;
        }
    }

    public DesignSummary Finish(Guid designId, string status, string? designJson, string? notes = null)
    {
        DesignStoreRules.CheckFinish(status, designJson, notes);
        lock (gate)
        {
            var entry = Find(designId);
            if (entry.Summary.Status is not (DesignStatus.Drafting or DesignStatus.Reviewing))
                throw new RuntimeFailure("design_store.invalid_status", $"The design is {entry.Summary.Status}; only a drafting or reviewing design can be finished. Create a new design version instead.");
            if (designJson is not null) entry.DesignJson = designJson;
            entry.Summary = entry.Summary with
            {
                Status = status,
                DesignSha256 = designJson is null ? entry.Summary.DesignSha256 : DesignStoreRules.Sha256(designJson),
                Notes = notes ?? entry.Summary.Notes
            };
            return entry.Summary;
        }
    }

    public bool MarkApproved(Guid designId) => Transition(designId, DesignStatus.Approved, [DesignStatus.Ready]);

    public bool MarkSuperseded(Guid designId) => Transition(designId, DesignStatus.Superseded, [DesignStatus.Ready, DesignStatus.Approved]);

    private bool Transition(Guid designId, string status, string[] from)
    {
        lock (gate)
        {
            var entry = Find(designId);
            if (!from.Contains(entry.Summary.Status)) return false;
            entry.Summary = entry.Summary with { Status = status };
            return true;
        }
    }

    public DesignRecord? Get(Guid designId)
    {
        lock (gate)
            return designs.TryGetValue(designId, out var entry)
                ? new DesignRecord(WithIndustry(entry), entry.DesignJson, entry.Stages.ToList(), entry.Reviews.ToList())
                : null;
    }

    public IReadOnlyList<DesignSummary> ListByInterview(Guid interviewId)
    {
        lock (gate) return designs.Values.Select(WithIndustry).Where(s => s.InterviewId == interviewId).OrderBy(s => s.Version).ToList();
    }

    public IReadOnlyList<DesignSummary> ListAll(int limit = 200)
    {
        if (limit is < 1 or > DesignStoreRules.MaxListLimit)
            throw new RuntimeFailure("design_store.invalid_input", $"limit must be from 1 through {DesignStoreRules.MaxListLimit}.");
        lock (gate) return designs.Values.Select(WithIndustry).OrderByDescending(s => s.CreatedUtc).ThenBy(s => s.Id).Take(limit).ToList();
    }

    private static DesignSummary WithIndustry(Entry entry) => entry.Summary with { Industry = DesignSummary.IndustryOf(entry.DesignJson) };
}
