using IndustrialDataSim.Interview;
using IndustrialDataSim.Runtime;
using Npgsql;

namespace IndustrialDataSim.Tests;

/// <summary>
/// Design storage (3.0, phase 7): every scenario runs against the in-memory
/// store and, when FLOWSIM_TEST_PG holds a connection string, against the
/// Postgres store too. Postgres rows are removed after each test by design id;
/// every design is created under a fresh random interview id.
/// </summary>
public class DesignStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-23T18:00:00Z");
    private static string? Connection => Environment.GetEnvironmentVariable("FLOWSIM_TEST_PG");

    /// <summary>Runs a scenario on every available store, cleaning up the Postgres rows it created.</summary>
    private static void OnEveryStore(Action<IDesignStore, List<Guid>> scenario)
    {
        scenario(new InMemoryDesignStore(), []);
        if (Connection is null) return; // database tests run only with FLOWSIM_TEST_PG
        var created = new List<Guid>();
        using var store = new PostgresDesignStore(Connection);
        try { scenario(store, created); }
        finally { RemoveDesigns(created); }
    }

    private static void RemoveDesigns(List<Guid> ids)
    {
        if (ids.Count == 0) return;
        using var connection = new NpgsqlConnection(Connection);
        connection.Open();
        // Stages and reviews cascade; based_on links between these designs are set to null by the delete.
        using var command = new NpgsqlCommand("DELETE FROM flowsim_designs WHERE id = ANY(@d)", connection);
        command.Parameters.AddWithValue("d", ids.ToArray());
        command.ExecuteNonQuery();
    }

    private static DesignSummary Create(IDesignStore store, List<Guid> created, Guid interview, string simulation = "PlanTestSteel", Guid? basedOn = null, int minutes = 0)
    {
        var id = Guid.NewGuid();
        created.Add(id);
        return store.Create(id, interview, simulation, Now.AddMinutes(minutes), basedOn);
    }

    private static DesignStageInput Stage(string name, int minute, string output = """{"ok":true}""", string? errors = null) =>
        new(name, Now.AddMinutes(minute), Now.AddMinutes(minute).AddSeconds(30), """{"attachments":["a1"]}""", output, errors, """{"inputTokens":10,"outputTokens":20}""");

    [Fact]
    public void ADesignRoundTripsWithItsStagesReviewAndHash()
    {
        OnEveryStore((store, created) =>
        {
            var interview = Guid.NewGuid();
            var design = Create(store, created, interview);
            Assert.Equal(1, design.Version);
            Assert.Equal(DesignStatus.Drafting, design.Status);

            Assert.Equal((1, 1), Pair(store.AppendStage(design.Id, Stage("site", 1))));
            Assert.Equal((2, 1), Pair(store.AppendStage(design.Id, Stage("assets", 2, errors: """[{"code":"design.unknown_area"}]"""))));
            Assert.Equal((3, 2), Pair(store.AppendStage(design.Id, Stage("assets", 3))));
            Assert.Equal((4, 1), Pair(store.AppendStage(design.Id, Stage("signals", 4))));
            store.Finish(design.Id, DesignStatus.Reviewing, """{"kind":"plant-design","name":"draft"}""");
            Assert.Equal(1, store.AppendReview(design.Id, """[{"severity":"major","path":"$.areas[0]","note":"No ladle furnace."}]""", "revise", null, Now.AddMinutes(5)).Round);
            Assert.Equal(2, store.AppendReview(design.Id, "[]", "pass", """{"inputTokens":5}""", Now.AddMinutes(6)).Round);
            string final = """{"kind":"plant-design","name":"PlanTestSteel"}""";
            var finished = store.Finish(design.Id, DesignStatus.Ready, final, "Two review rounds.");

            Assert.Equal(DesignStatus.Ready, finished.Status);
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(final))), finished.DesignSha256);
            var record = store.Get(design.Id)!;
            Assert.Equal(final, record.DesignJson);
            Assert.Equal("Two review rounds.", record.Summary.Notes);
            Assert.Equal(["site", "assets", "assets", "signals"], record.Stages.Select(s => s.Stage));
            Assert.Equal([1, 2, 3, 4], record.Stages.Select(s => s.Sequence));
            Assert.Equal("""[{"code":"design.unknown_area"}]""", record.Stages[1].ErrorsJson);
            Assert.Equal("""{"attachments":["a1"]}""", record.Stages[0].InputJson);
            Assert.Equal(Now.AddMinutes(1).AddSeconds(30), record.Stages[0].FinishedUtc);
            Assert.Equal(["revise", "pass"], record.Reviews.Select(r => r.Verdict));
            Assert.Null(record.Reviews[0].UsageJson);
            Assert.Null(store.Get(Guid.NewGuid()));
        });
        static (int, int) Pair(DesignStageRecord stage) => (stage.Sequence, stage.Attempt);
    }

    [Fact]
    public void VersionsIncreasePerInterviewAndBasedOnLinksDesigns()
    {
        OnEveryStore((store, created) =>
        {
            var interview = Guid.NewGuid();
            var first = Create(store, created, interview, minutes: 0);
            var second = Create(store, created, interview, basedOn: first.Id, minutes: 1);
            var other = Create(store, created, Guid.NewGuid(), "PlanTestHall", basedOn: second.Id, minutes: 2);
            Assert.Equal([1, 2], store.ListByInterview(interview).Select(d => d.Version));
            Assert.Equal(1, other.Version);
            Assert.Equal(first.Id, store.Get(second.Id)!.Summary.BasedOn);
            Assert.Equal(second.Id, store.Get(other.Id)!.Summary.BasedOn);

            var missing = Assert.Throws<RuntimeFailure>(() => store.Create(Guid.NewGuid(), interview, "PlanTestSteel", Now, basedOn: Guid.NewGuid()));
            Assert.Equal("design_store.based_on_missing", missing.Error.Code);
            Assert.Equal("design_store.duplicate", Assert.Throws<RuntimeFailure>(() => store.Create(first.Id, interview, "PlanTestSteel", Now)).Error.Code);

            // ListAll is newest first; the test's own designs keep that order among the rest.
            var mine = store.ListAll(1000).Where(d => created.Contains(d.Id)).Select(d => d.Id).ToList();
            Assert.Equal([other.Id, second.Id, first.Id], mine.Take(3));
        });
    }

    [Fact]
    public void StatusesMoveOnlyForward()
    {
        OnEveryStore((store, created) =>
        {
            var design = Create(store, created, Guid.NewGuid());
            Assert.False(store.MarkApproved(design.Id)); // still drafting
            Assert.Equal("design_store.invalid_status", Assert.Throws<RuntimeFailure>(() => store.Finish(design.Id, DesignStatus.Approved, "{}")).Error.Code);
            Assert.Equal("design_store.invalid_input", Assert.Throws<RuntimeFailure>(() => store.Finish(design.Id, DesignStatus.Ready, null)).Error.Code);
            store.Finish(design.Id, DesignStatus.Ready, "{}");
            Assert.True(store.MarkApproved(design.Id));
            Assert.False(store.MarkApproved(design.Id));
            Assert.Equal("design_store.invalid_status", Assert.Throws<RuntimeFailure>(() => store.Finish(design.Id, DesignStatus.Failed, null)).Error.Code);
            Assert.True(store.MarkSuperseded(design.Id));
            Assert.Equal(DesignStatus.Superseded, store.Get(design.Id)!.Summary.Status);

            var failed = Create(store, created, Guid.NewGuid());
            store.Finish(failed.Id, DesignStatus.Failed, null, "Stage assets failed three times.");
            Assert.False(store.MarkSuperseded(failed.Id));
            Assert.Null(store.Get(failed.Id)!.DesignJson);
            Assert.Equal("design_store.not_found", Assert.Throws<RuntimeFailure>(() => store.MarkApproved(Guid.NewGuid())).Error.Code);
        });
    }

    [Fact]
    public void InvalidInputIsRefusedWithAnExplanationThatEchoesNothing()
    {
        OnEveryStore((store, created) =>
        {
            var design = Create(store, created, Guid.NewGuid());
            var badJson = Assert.Throws<RuntimeFailure>(() => store.AppendStage(design.Id, Stage("site", 1, output: "PRIVATE not json")));
            Assert.Equal("design_store.invalid_json", badJson.Error.Code);
            Assert.Contains("outputJson", badJson.Message);
            Assert.DoesNotContain("PRIVATE", badJson.Message);
            Assert.Equal("design_store.invalid_input", Assert.Throws<RuntimeFailure>(() => store.AppendStage(design.Id, Stage("", 1))).Error.Code);
            Assert.Equal("design_store.invalid_input", Assert.Throws<RuntimeFailure>(() =>
                store.AppendStage(design.Id, new DesignStageInput("site", Now, Now.AddMinutes(-1), null, null, null, null))).Error.Code);
            Assert.Equal("design_store.not_found", Assert.Throws<RuntimeFailure>(() => store.AppendStage(Guid.NewGuid(), Stage("site", 1))).Error.Code);
            Assert.Equal("design_store.not_found", Assert.Throws<RuntimeFailure>(() => store.AppendReview(Guid.NewGuid(), "[]", "pass", null, Now)).Error.Code);
            string huge = "\"" + new string('x', 4 * 1024 * 1024) + "\"";
            Assert.Equal("design_store.too_large", Assert.Throws<RuntimeFailure>(() => store.AppendStage(design.Id, Stage("site", 1, output: huge))).Error.Code);
            Assert.Equal("design_store.invalid_input", Assert.Throws<RuntimeFailure>(() => store.ListAll(0)).Error.Code);
            Assert.Empty(store.Get(design.Id)!.Stages); // nothing partial was stored
        });
    }

    [Fact]
    public void ConcurrentAppendsKeepADenseOrder()
    {
        OnEveryStore((store, created) =>
        {
            var design = Create(store, created, Guid.NewGuid());
            Parallel.For(0, 24, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                store.AppendStage(design.Id, Stage(i % 2 == 0 ? "assets" : "signals", i));
                if (i % 4 == 0) store.AppendReview(design.Id, "[]", "pass", null, Now.AddMinutes(i));
            });
            var record = store.Get(design.Id)!;
            Assert.Equal(Enumerable.Range(1, 24), record.Stages.Select(s => s.Sequence));
            Assert.Equal(Enumerable.Range(1, 12), record.Stages.Where(s => s.Stage == "assets").Select(s => s.Attempt));
            Assert.Equal(Enumerable.Range(1, 12), record.Stages.Where(s => s.Stage == "signals").Select(s => s.Attempt));
            Assert.Equal(Enumerable.Range(1, 6), record.Reviews.Select(r => r.Round));
        });
    }

    [Fact]
    public void ConcurrentCreatesGiveDistinctVersions()
    {
        OnEveryStore((store, created) =>
        {
            var interview = Guid.NewGuid();
            var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToList();
            created.AddRange(ids);
            Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = 8 }, id => store.Create(id, interview, "PlanTestSteel", Now));
            Assert.Equal(Enumerable.Range(1, 8), store.ListByInterview(interview).Select(d => d.Version));
        });
    }
}
