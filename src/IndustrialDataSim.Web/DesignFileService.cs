using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Validation;
using IndustrialDataSim.Interview;
using IndustrialDataSim.Interview.Design;
using IndustrialDataSim.Runtime;
using Microsoft.AspNetCore.Http;

namespace IndustrialDataSim.Web;

/// <summary>
/// A request the caller must correct, or a step that failed: the HTTP status, a stable code
/// and a message that says what to do. <see cref="Issues"/> carries a design's validation
/// errors (at most <see cref="DesignFileService.MaxIssues"/>) when it did not load.
/// </summary>
public sealed class DesignFileRefusal(int status, string code, string message, IReadOnlyList<ValidationError>? issues = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IReadOnlyList<ValidationError> Issues { get; } = issues ?? [];
}

/// <summary>What <see cref="DesignFileService.Validate"/> found. <see cref="IssuesOmitted"/> counts issues beyond the listed ones.</summary>
public sealed record DesignFileValidation(bool Valid, DateTimeOffset AnchorUtc, string? Simulation, string? TablePrefix, string? Industry,
    int Tables, int Tags, int Stories, int RecurringStories, IReadOnlyList<ValidationError> Issues, int IssuesOmitted);

/// <summary>
/// A finding a Claude session can act on: where (a design path when known), what is wrong and how to fix it.
/// <see cref="Code"/> is set only on findings the design-file service adds itself
/// (<c>design.story.no_occurrence_in_backfill</c>); the engine's findings carry none.
/// </summary>
public sealed record DesignFileFinding(string Severity, string Section, string? Path, string Problem, string Fix, string? Code = null);

/// <summary>A table in the preview, by its physical name.</summary>
public sealed record DesignFileTable(string Name, bool Core, int Rows, int Inserts, int Updates);

/// <summary>A tag whose checked samples left its range in the preview (published values are clamped to it).</summary>
public sealed record DesignFileTagOutOfRange(string Tag, string Unit, double RangeMinimum, double RangeMaximum, double? RawMinimum, double? RawMaximum, long OutOfRange, long Checked);

/// <summary>
/// A KPI at the end of the preview with its plausible band: the design's <c>expect</c>, else a
/// built-in band for a few well-known KPIs (<see cref="DesignSanity.BuiltInBand"/>), else none.
/// <see cref="InBand"/> is null when there is no value or no band.
/// </summary>
public sealed record DesignFileKpi(string Id, string Name, string Unit, double? Value, string? Problem, double? ExpectLow, double? ExpectHigh, string? BandSource, bool? InBand);

/// <summary>An occurrence of a recurring story in a window. <see cref="Moved"/>: its window or a story sharing an asset moved it.</summary>
public sealed record DesignFileOccurrence(string Story, int Number, DateTimeOffset StartUtc, DateTimeOffset EndUtc, bool Moved);

/// <summary>A row a story moment wrote, by physical table name and key.</summary>
public sealed record DesignFileRow(string Table, string Key);

/// <summary>A story moment of the preview run. <see cref="Occurrence"/> is 0 for a one-time story.</summary>
public sealed record DesignFileMoment(string Story, int Occurrence, string Event, string Kind, string Target, DateTimeOffset PlannedUtc, DateTimeOffset? HappenedUtc,
    IReadOnlyList<string> Tags, IReadOnlyList<DesignFileRow> Rows, string Description);

/// <summary>
/// The preview of a design file: the engine run from the history start to the anchor plus
/// <see cref="Hours"/>, nothing written anywhere. <see cref="Findings"/> are the deterministic
/// checks the AI pipeline's review step also runs (tags out of range, idle areas, duplicate
/// rows, KPI bands, nameplates, supply/return pairs, run-time issues); a design with no
/// blocking finding is ready to build. Lists are bounded; the *Omitted counts say how many
/// were left out.
/// </summary>
public sealed record DesignFilePreview(
    string Simulation, string Site, string Industry, DateTimeOffset AnchorUtc, DateTimeOffset StartUtc, DateTimeOffset EndUtc, int Hours,
    int BlockingFindings, IReadOnlyList<DesignFileFinding> Findings,
    IReadOnlyList<DesignFileTable> Tables, int TagCount, IReadOnlyList<DesignFileTagOutOfRange> TagsOutOfRange,
    IReadOnlyList<DesignFileKpi> Kpis, IReadOnlyList<DesignPreviewArea> Areas, IReadOnlyList<DesignPreviewDuplicate> Duplicates,
    IReadOnlyList<DesignFileOccurrence> Occurrences, int OccurrencesOmitted,
    IReadOnlyList<DesignFileMoment> Moments, int MomentsOmitted,
    IReadOnlyList<DesignRuntimeIssue> Issues, int IssuesOmitted);

/// <summary>A plant built from a design file: hosted, backfilling, then live.</summary>
public sealed record DesignFileBuild(string Simulation, string Engine, string TablePrefix, int TagCount, DateTimeOffset AnchorUtc, DateTimeOffset StartUtc,
    string? Dataset, bool DatasetCreated, IReadOnlyList<string> Tables, Guid InterviewId, Guid? DesignId, string Message);

/// <summary>A plant rebuilt in place from a changed design file.</summary>
public sealed record DesignFileUpdate(string Simulation, DateTimeOffset AnchorUtc, DateTimeOffset StartUtc, string? Dataset, bool DatasetEmptied,
    int DroppedTables, IReadOnlyList<string> Tables, Guid? DesignId, string Message);

/// <summary>A removed plant. The DELETE /api/plants/{name} answer.</summary>
public sealed record PlantRemoval(string Simulation, int DroppedTables, bool DatasetDeleted, string Message);

/// <summary>One story event of an occurrence: when it was planted and when it showed, the tags to trend and the rows it wrote (none yet for an upcoming event).</summary>
public sealed record DesignStoryEventView(string Event, string Kind, string Target, DateTimeOffset PlannedUtc, DateTimeOffset? HappenedUtc, double? HoursAgo,
    IReadOnlyList<string> Tags, IReadOnlyList<DesignFileRow> Rows, string Description);

/// <summary>
/// One occurrence of a story (<see cref="Occurrence"/> 0: a one-time story) with the window to
/// trend: from an hour before it starts to an hour after its end (a past occurrence's window
/// stops at what was delivered). <see cref="Tags"/> unites its events' tags. An occurrence in
/// progress shows in both lists: its fired events under past, the rest under upcoming.
/// </summary>
public sealed record DesignStoryOccurrenceView(string Story, string Title, int Occurrence, DateTimeOffset StartUtc, DateTimeOffset EndUtc, bool Moved,
    DateTimeOffset TrendFromUtc, DateTimeOffset TrendToUtc, IReadOnlyList<string> Tags, IReadOnlyList<DesignStoryEventView> Events);

/// <summary>A story of the plant at a glance: whether it recurs, its latest start up to what was delivered, and its next start after that.</summary>
public sealed record DesignStorySummary(string Story, string Title, bool Recurs, DateTimeOffset? LastStartUtc, DateTimeOffset? NextStartUtc, int? LastOccurrence);

/// <summary>
/// A hosted plant's story moments for demo preparation. <see cref="ThroughUtc"/> is how far the
/// plant has delivered (its tag cursor, at most now): <see cref="Past"/> holds what happened in
/// [now − pastDays, through], <see cref="Upcoming"/> what is planned in (through, now + aheadDays],
/// both in time order.
/// </summary>
public sealed record DesignStoriesReport(string Simulation, DateTimeOffset NowUtc, DateTimeOffset ThroughUtc, int PastDays, int AheadDays,
    IReadOnlyList<DesignStorySummary> Stories, IReadOnlyList<DesignStoryOccurrenceView> Past, int PastOmitted,
    IReadOnlyList<DesignStoryOccurrenceView> Upcoming, int UpcomingOmitted);

/// <summary>
/// What a Claude session needs to build Connect and Atlas for a plant: the Connect spec (tables,
/// columns, keys, incremental queries, topic templates) with its Atlas starter, and the same as
/// Markdown. PlantSim never builds them itself.
/// </summary>
public sealed record DesignIntegrationSpec(string Simulation, string? Dataset, bool Built, JsonNode Spec, JsonNode? AtlasStarter, string Markdown);

/// <summary>
/// A page plant's state. <see cref="Source"/> is <c>file</c> for a plant built from a design file,
/// <c>interview</c> for one approved in an interview. <see cref="LagSeconds"/> is how far its
/// delivered data trails now. Rows, points and failures count since this web process started hosting it.
/// </summary>
public sealed record DesignFilePlant(string Simulation, string Engine, string Source, string? Dataset, bool DatasetCreated, bool HostingEnabled,
    string State, DateTimeOffset StateSinceUtc, string? Code, string? Message, DateTimeOffset AnchorUtc, DateTimeOffset StartUtc,
    DateTimeOffset? DeliveredThroughUtc, double? LagSeconds, long RowsApplied, long PointsPublished, int Failures, DateTimeOffset? NextRetryUtc);

/// <summary>
/// The design-file service: a 3.0 design file, written in a Claude session, validated,
/// previewed, built, updated, removed, its story moments reported and its integration spec
/// handed back, without the AI interview. The HTTP endpoints (WebApp.DesignFiles.cs) and the
/// MCP tools call this class in process; every refusal is a <see cref="DesignFileRefusal"/>
/// with a code and a message that says what to do.
///
/// Ownership. The page only stops, starts, rebuilds and removes plants approved in one of its
/// interviews (flowsim_interviews.approved_simulation). A plant built from a file gets a "file
/// interview": an interview record (flavor design, needs <c>{"source": "file"}</c>, no messages)
/// that approves it, so the Plants tab, the browser, the downloads and removal treat it like any
/// page plant with no schema change. Its design is stored as a design version of that interview
/// (notes "source: file"), approved; an update stores the next version and supersedes the older.
///
/// Builds share their steps, order and rollback with the interview's Approve (PlantBuild.cs).
/// Build, update and remove run one at a time in this process.
/// </summary>
public sealed class DesignFileService(WebServices services, PlantHostingService hosting)
{
    /// <summary>Largest design file accepted, as compact JSON (the HTTP body limit of these routes is the same).</summary>
    public const int MaxDesignBytes = 2 * 1024 * 1024;
    /// <summary>Validation issues listed at most; the rest are counted.</summary>
    public const int MaxIssues = 50;
    public const int MinPreviewHours = 1, MaxPreviewHours = 720, DefaultPreviewHours = 72;
    public const int MinBackfillDays = 1, MaxBackfillDays = 60;
    /// <summary>Story windows: at most 30 days back (the insight run's window, DesignInsights.Window) and ahead.</summary>
    public const int MaxStoryDays = 30, DefaultPastDays = 7, DefaultAheadDays = 3;
    private const int MaxListedFindings = 40, MaxListedOccurrences = 100, MaxListedMoments = 100, MaxListedRuntimeIssues = 50, MaxListedStoryOccurrences = 200;
    /// <summary>needs.source of a file interview.</summary>
    public const string SourceKey = "source", FileSource = "file";
    private const string FileNotes = "source: file";

    private readonly SemaphoreSlim changes = new(1, 1);

    // ---------------- validate and preview ----------------

    /// <summary>Loads the design at now and lists what is wrong with it, by code and path. Writes nothing.</summary>
    public DesignFileValidation Validate(string designJson)
    {
        var anchor = PlantBuild.AnchorNow(services);
        if (Parse(designJson) is { Issue: { } issue }) return new(false, anchor, null, null, null, 0, 0, 0, 0, [issue], 0);
        var loaded = DesignLoader.Load(Canonical(designJson), anchor);
        if (!loaded.IsValid)
            return new(false, anchor, null, null, null, 0, 0, 0, 0, loaded.Errors.Take(MaxIssues).ToList(), Math.Max(0, loaded.Errors.Count - MaxIssues));
        var design = loaded.Design!;
        return new(true, anchor, design.Simulation, design.TablePrefix, design.Site.Industry, DesignConnectSpec.PlantTables(design).Count, design.Signals.Count,
            design.Stories.Count, design.Stories.Count(s => s.Recur is not null), [], 0);
    }

    /// <summary>
    /// Runs the design offline from its history start to now plus <paramref name="hours"/> and
    /// reports what a reviewer checks. No database, Historian or store is touched.
    /// </summary>
    public DesignFilePreview Preview(string designJson, int hours = DefaultPreviewHours)
    {
        if (hours is < MinPreviewHours or > MaxPreviewHours)
            throw new DesignFileRefusal(StatusCodes.Status400BadRequest, "design_file.invalid_hours",
                $"hours must be {MinPreviewHours} to {MaxPreviewHours} (the preview runs the history plus this many hours ahead). The default is {DefaultPreviewHours}.");
        var anchor = PlantBuild.AnchorNow(services);
        var design = LoadOrRefuse(Canonical(RequireDesign(designJson)), anchor);
        var run = DesignEngine.Run(design, anchor.AddHours(hours));
        var report = DesignPreview.Build(run);
        var findings = DesignReview.EngineFindings(design, report)
            .Select(f => new DesignFileFinding(f.Severity, f.Section, f.Path, f.Problem, f.Fix)).ToList();
        findings.AddRange(BackfillFindings(design));
        var kpis = report.Kpis.Select(k =>
        {
            var declared = design.Kpis.FirstOrDefault(d => d.Id == k.Id);
            (double Low, double High, string Source)? band = declared?.Expect is { } expect ? (expect.Low, expect.High, "design")
                : declared is null ? null : DesignSanity.BuiltInBand(declared);
            bool? inBand = k.Value is { } value && band is { } b ? value >= b.Low && value <= b.High : null;
            return new DesignFileKpi(k.Id, k.Name, k.Unit, Round(k.Value), k.Problem, band?.Low, band?.High, band?.Source, inBand);
        }).ToList();
        var occurrences = report.StoryOccurrences;
        var moments = report.Moments;
        return new DesignFilePreview(
            design.Simulation, design.Site.Name, design.Site.Industry, anchor, run.StartUtc, run.EndUtc, hours,
            findings.Count(f => f.Severity == DesignFinding.Blocking),
            findings.Take(MaxListedFindings).ToList(),
            report.Tables.Select(t => new DesignFileTable(design.TablePrefix + t.Name, t.Core, t.Rows, t.Inserts, t.Updates)).ToList(),
            report.Tags.Count,
            report.OutOfRange.Select(t => new DesignFileTagOutOfRange(t.Tag, t.Unit, t.RangeMinimum, t.RangeMaximum, Round(t.RawMinimum), Round(t.RawMaximum), t.OutOfRange, t.Checked)).ToList(),
            kpis,
            report.Areas.Select(a => a with { UtilizationPercent = Math.Round(a.UtilizationPercent, 1), UnplannedDowntimeHours = Math.Round(a.UnplannedDowntimeHours, 1), PlannedDowntimeHours = Math.Round(a.PlannedDowntimeHours, 1) }).ToList(),
            report.Duplicates,
            occurrences.Take(MaxListedOccurrences).Select(o => new DesignFileOccurrence(o.Story, o.Number, o.StartUtc, o.EndUtc, o.Moved)).ToList(),
            Math.Max(0, occurrences.Count - MaxListedOccurrences),
            moments.Take(MaxListedMoments).Select(m => new DesignFileMoment(m.Story, m.Occurrence, m.Event, DesignPlanView.Snake(m.Kind.ToString()), m.Target, m.PlannedUtc, m.HappenedUtc,
                m.Tags, m.Rows.Select(r => new DesignFileRow(design.TablePrefix + r.Table, r.Key)).ToList(), m.Description)).ToList(),
            Math.Max(0, moments.Count - MaxListedMoments),
            report.Issues.Take(MaxListedRuntimeIssues).ToList(),
            Math.Max(0, report.Issues.Count - MaxListedRuntimeIssues));
    }

    /// <summary>
    /// Minor findings for recurring stories that may have no occurrence in the plant's history
    /// (<see cref="DesignStorySchedule.BackfillGaps"/>), so a demo built from the file has an example
    /// of every story on day one. Not blocking: the story still occurs once the plant is live.
    /// </summary>
    private static IEnumerable<DesignFileFinding> BackfillFindings(PlantDesign design)
    {
        static string Days(TimeSpan span) => span.TotalHours % 24 == 0
            ? FormattableString.Invariant($"{span.TotalDays:0}d")
            : FormattableString.Invariant($"{span.TotalHours:0.#}h");
        foreach (var gap in DesignStorySchedule.For(design).BackfillGaps())
        {
            string problem = gap.FirstStartUtc is { } start
                ? FormattableString.Invariant($"Story {gap.Story} has no occurrence in the {Days(gap.Backfill)} of history: its first occurrence starts {start:yyyy-MM-dd HH:mm} UTC, after the plant is built, so a demo built now has no example of it yet.")
                : FormattableString.Invariant($"Story {gap.Story} can start its first occurrence after the plant is built: recur.first goes up to {Days(gap.FirstHigh)}, not below the {Days(gap.Backfill)} of history. At this seed and anchor it falls inside the history, but another seed or a window that moves it can leave the demo without an example on day one.");
            yield return new DesignFileFinding(DesignFinding.Minor, "stories", FormattableString.Invariant($"$.stories[{gap.Index}].recur.first"), problem,
                FormattableString.Invariant($"Lower recur.first's upper bound below the backfill ({Days(gap.Backfill)}), or lengthen backfill (or backfillDays when building) past {Days(gap.FirstHigh)}, so every story has an occurrence on day one."),
                "design.story.no_occurrence_in_backfill");
        }
    }

    // ---------------- build, update, remove ----------------

    /// <summary>
    /// Builds a new plant from the file: its own Dataset (named after the simulation; a name
    /// Historian already has is refused), its tables, a file interview that owns it, the stored
    /// design (approved), then hosting (backfill, then live). <paramref name="backfillDays"/>
    /// replaces the file's <c>backfill</c> (the stored design carries the new value).
    /// </summary>
    public async Task<DesignFileBuild> Build(string designJson, int? backfillDays, CancellationToken stop)
    {
        var root = RequireDesign(designJson);
        if (backfillDays is { } days)
        {
            if (days is < MinBackfillDays or > MaxBackfillDays)
                throw new DesignFileRefusal(StatusCodes.Status400BadRequest, "design_file.invalid_backfill_days",
                    $"backfillDays must be {MinBackfillDays} to {MaxBackfillDays}; it replaces the file's backfill. Leave it out to keep the file's own.");
            root["backfill"] = $"{days}d";
        }
        string json = root.ToJsonString();
        var anchor = PlantBuild.AnchorNow(services);
        var design = LoadOrRefuse(json, anchor);
        var model = new DesignRuntimeModel(design);

        await changes.WaitAsync(stop);
        try
        {
            var existing = Store(() => services.Plants.Registration(model.Simulation));
            if (existing is not null)
                throw Owned(model.Simulation)
                    ? new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.plant_exists",
                        $"A plant named {model.Simulation} already runs. To change it, update it in place (PUT /api/design-files/{model.Simulation} or the MCP tool update_plant, with confirm: true); to run a second plant, give the file another simulation name.")
                    : new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.plant_exists",
                        $"Another tool already registered a plant named {model.Simulation}, and the page never touches it. Give the file another simulation name, then build again.");

            var (taken, dataset) = await PlantBuild.ClaimDataset(services, model.Simulation, stop);
            if (taken)
                throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.dataset_exists",
                    $"Historian already has a Dataset named {model.Simulation}. Each plant gets a new Dataset named after it, and the page never writes to one it did not create. Give the file another simulation name, or delete that Dataset in Historian if it is no longer needed, then build again.");
            PlantRegistration registration;
            try { registration = await PlantBuild.AdmitOrRelease(services, model, json, dataset); }
            catch (RuntimeFailure failure)
            {
                throw new DesignFileRefusal(StatusCodes.Status409Conflict, failure.Error.Code, $"{model.Simulation} was not built: {failure.Message} Nothing was kept.");
            }

            // The file interview that owns the plant. If it cannot be stored, the plant is taken
            // out again: a plant nobody owns could never be stopped or removed from the page.
            var interviewId = Guid.NewGuid();
            var needs = new JsonObject { [SourceKey] = FileSource };
            try
            {
                services.Interviews.Create(interviewId, services.Clock(), InterviewFlavors.Design);
                if (!services.Interviews.MarkApproved(interviewId, model.Simulation))
                    throw new RuntimeFailure("design_file.owner_not_recorded", "The new file interview was approved by another request.");
            }
            catch (RuntimeFailure failure)
            {
                await Unbuild(model.Simulation, dataset);
                throw new DesignFileRefusal(StatusCodes.Status503ServiceUnavailable, failure.Error.Code,
                    $"{model.Simulation} was not built: the page could not record that it owns the plant ({failure.Message}). Its tables{(dataset is null ? "" : " and Dataset")} were removed again. Check the flow_data_sim database, then build again.");
            }
            Guid? designId = StoreDesign(interviewId, model.Simulation, json, basedOn: null);
            if (designId is { } stored) needs[InterviewState.DesignKey] = DesignNeeds(stored);
            needs[InterviewState.ApprovedDraftKey] = InterviewState.DraftHash(json);
            needs[InterviewSession.ChangeBriefedKey] = false;
            services.Interviews.SaveState(interviewId, needs.ToJsonString(), json, null);
            PlantBuild.RegisterAndHost(services, hosting, model.Simulation, interviewId, dataset);
            WebApp.MarkDesignApproved(interviewId, needs, services);
            var tables = model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList();
            services.Log.Write("plant.approved", model.Simulation, new { source = FileSource, interviewId, engine = model.Engine, anchorUtc = registration.AnchorUtc, startUtc = registration.StartUtc, tables = tables.Count, tags = model.Tags.Count, dataset = dataset ?? services.Dataset, datasetCreated = dataset is not null });
            return new DesignFileBuild(model.Simulation, model.Engine, model.TablePrefix, model.Tags.Count, registration.AnchorUtc, registration.StartUtc,
                dataset ?? services.Dataset, dataset is not null, tables, interviewId, designId,
                dataset is null
                    ? "Built. The plant is admitted and starting: it backfills its history, then runs live."
                    : $"Built. The Dataset {dataset} was created (purge age {PlantDatasets.PurgeAgeDays} days) and the plant is starting: it backfills its history, then runs live.");
        }
        finally { changes.Release(); }
    }

    /// <summary>
    /// Rebuilds a page plant in place from a changed file, with the anchor at now: its tables are
    /// dropped and created again and its own Dataset is emptied and reused, so names, Connect and
    /// Atlas setups keep working and the old history is gone. Needs <paramref name="confirm"/>.
    /// An unchanged design is refused. Works for plants built from files and from interviews; the
    /// owning interview gets the new design as its approved draft.
    /// </summary>
    public async Task<DesignFileUpdate> Update(string name, string designJson, bool confirm, CancellationToken stop)
    {
        string json = Canonical(RequireDesign(designJson));
        var anchor = PlantBuild.AnchorNow(services);
        var design = LoadOrRefuse(json, anchor);
        if (design.Simulation != name)
            throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.name_mismatch",
                $"The file's simulation is {design.Simulation}, but this updates {name}. Keep \"simulation\": \"{name}\" (it names the tables, tags and Dataset), or build {design.Simulation} as a new plant.");
        if (!confirm)
            throw new DesignFileRefusal(StatusCodes.Status400BadRequest, "design_file.confirm_required",
                $"Updating rebuilds {name} in place: its tables are dropped and created again and the tag history in its own Dataset is deleted; names stay the same. Send confirm: true to go ahead.");

        await changes.WaitAsync(stop);
        try
        {
            var registration = RequirePagePlant(name);
            if (Canonical(registration.ModelJson) == json)
                throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.unchanged",
                    $"This design is what {name} already runs, so nothing was rebuilt. Change the file first; to start its history again without a change, remove the plant and build it again.");
            var entry = services.Registry.Find(name);
            if (entry is null || entry.InterviewId == Guid.Empty || services.Interviews.Load(entry.InterviewId) is not { } owner)
                throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.owner_unknown",
                    $"{name} was approved on this page, but the page cannot find the interview that owns it, so it cannot record the new design. Remove the plant and build it again from the file.");
            using var gate = services.Gate.TryEnter(owner.Id);
            if (gate is null)
                throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.busy",
                    $"The interview that owns {name} is answering a message. Wait for it to finish, then update again.");

            var model = new DesignRuntimeModel(design);
            var replaced = await PlantBuild.ReplaceInPlace(services, hosting, name, model, json, owner.Id);
            switch (replaced.Failure)
            {
                case ReplaceFailure.Dataset:
                    throw new DesignFileRefusal(StatusCodes.Status502BadGateway, "design_file.dataset_failed",
                        $"{name} was not rebuilt: its Dataset {replaced.EmptiedDataset} could not be emptied ({replaced.FailureMessage}). Its tables are unchanged and it runs as before. Check Historian → Datasets, then update again.");
                case ReplaceFailure.Admit:
                    throw new DesignFileRefusal(StatusCodes.Status500InternalServerError, "design_file.rebuild_failed",
                        $"{name}'s old tables were removed, but the new design could not be admitted: {replaced.FailureMessage} Validate the file, then build it again (POST /api/design-files or the MCP tool build_plant).");
            }

            var needs = owner.NeedsJson is null ? new JsonObject() : JsonNode.Parse(owner.NeedsJson)!.AsObject();
            Guid? basedOn = Guid.TryParse(needs[InterviewState.DesignKey]?["id"]?.GetValue<string>(), out var previous) ? previous : null;
            Guid? designId = StoreDesign(owner.Id, name, json, basedOn);
            if (designId is { } stored) needs[InterviewState.DesignKey] = DesignNeeds(stored);
            needs[InterviewState.ApprovedDraftKey] = InterviewState.DraftHash(json);
            needs[InterviewSession.ChangeBriefedKey] = false;
            // The old preview belonged to the old design; the interview shows none until it previews again.
            services.Interviews.SaveState(owner.Id, needs.ToJsonString(), json, null);
            services.Interviews.SetStatus(owner.Id, InterviewStatus.Approved);
            WebApp.MarkDesignApproved(owner.Id, needs, services);
            var result = replaced.Registration!;
            services.Log.Write("plant.rebuilt", name, new { source = FileSource, interviewId = owner.Id, engine = model.Engine, anchorUtc = result.AnchorUtc, startUtc = result.StartUtc, droppedTables = replaced.DroppedTables, datasetEmptied = replaced.EmptiedDataset is not null });
            return new DesignFileUpdate(name, result.AnchorUtc, result.StartUtc, replaced.Dataset, replaced.EmptiedDataset is not null, replaced.DroppedTables,
                model.Tables.Select(t => model.TablePrefix + t.Purpose).ToList(), designId,
                $"{name} was rebuilt from the new design: its old tables{(replaced.EmptiedDataset is null ? "" : " and the tag history in " + replaced.EmptiedDataset)} were deleted, and it is backfilling, then runs live.");
        }
        finally { changes.Release(); }
    }

    /// <summary>
    /// Removes a page plant: stops it, drops its tables and registration and, with
    /// <paramref name="deleteDataset"/>, deletes the Dataset the page created for it. A Dataset
    /// the page did not create is never deleted. Needs <paramref name="confirm"/>.
    /// </summary>
    public async Task<PlantRemoval> Remove(string name, bool confirm, bool deleteDataset)
    {
        if (!confirm)
            throw new DesignFileRefusal(StatusCodes.Status400BadRequest, "remove.confirm_required", "Removing drops the plant's tables. Confirm it: the page sends ?confirm=true, the MCP tool remove_plant takes confirm: true.");
        RefuseUnowned(name);
        await changes.WaitAsync();
        try
        {
            try
            {
                // Read the entry first: removing the plant deletes its registry row.
                var entry = services.Registry.Find(name);
                string? dataset = entry?.DatasetCreated == true ? entry.Dataset : null;
                if (deleteDataset && (dataset is null || services.Datasets is null))
                {
                    string target = (entry?.Dataset ?? services.Dataset) is { } other ? "the Dataset " + other : "a Dataset";
                    throw new DesignFileRefusal(StatusCodes.Status409Conflict, "remove.dataset_not_owned",
                        $"This plant writes to {target} that the page did not create, so the page never deletes it. Remove the plant without deleting its Dataset. Nothing was removed.");
                }

                await hosting.StopPlant(name);
                int dropped = services.Plants.Remove(name);
                hosting.Forget(name);
                if (!deleteDataset)
                {
                    services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset = entry?.Dataset, datasetDeleted = false });
                    return new(name, dropped, false, entry?.Dataset is { } kept
                        ? $"Tables and registration removed. The Dataset {kept} and its tags were kept; delete it in Historian when it is no longer needed."
                        : "Tables and registration removed. Historian tags already published are not affected.");
                }
                try { await services.Datasets!.Delete(dataset!, CancellationToken.None); }
                catch (RuntimeFailure failure)
                {
                    services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset, datasetDeleted = false, code = failure.Error.Code });
                    throw new DesignFileRefusal(StatusCodes.Status502BadGateway, "remove.dataset_failed",
                        $"The plant's tables and registration were removed, but its Dataset {dataset} could not be deleted: {failure.Message} Delete it in Historian → Datasets.");
                }
                services.Log.Write("plant.removed", name, new { droppedTables = dropped, dataset, datasetDeleted = true });
                return new(name, dropped, true, $"Tables, registration and the Dataset {dataset} with all its tags were removed.");
            }
            // A store failure (the database) is answered as before this service existed: 409 with its code.
            catch (RuntimeFailure failure) { throw new DesignFileRefusal(StatusCodes.Status409Conflict, failure.Error.Code, failure.Message); }
        }
        finally { changes.Release(); }
    }

    // ---------------- stories, integration spec, status ----------------

    /// <summary>
    /// A hosted 3.0 plant's story occurrences: what happened in the last <paramref name="pastDays"/>
    /// (from the plant's own run, so times and rows are those the live plant wrote) and what is
    /// planned in the next <paramref name="aheadDays"/> (from the story schedule).
    /// </summary>
    public DesignStoriesReport Stories(string name, int pastDays = DefaultPastDays, int aheadDays = DefaultAheadDays)
    {
        if (pastDays is < 0 or > MaxStoryDays || aheadDays is < 0 or > MaxStoryDays)
            throw new DesignFileRefusal(StatusCodes.Status400BadRequest, "design_file.invalid_window",
                $"pastDays and aheadDays must be 0 to {MaxStoryDays} (defaults {DefaultPastDays} and {DefaultAheadDays}).");
        var registration = RequirePagePlant(name);
        var design = StoredDesign(registration);
        var now = services.Clock();
        var through = registration.TagCursorUtc is { } cursor && cursor < now ? cursor : now;
        var insight = services.Insights.Get(design, registration.ModelSha256, through);
        return StoryReport(design, insight.RunMoments, insight.ThroughUtc < through ? insight.ThroughUtc : through, now, pastDays, aheadDays);
    }

    /// <summary>
    /// The story report from a run's moments (past) and the design's schedule (upcoming). Pure:
    /// the same design, moments and instants give the same report.
    /// </summary>
    internal static DesignStoriesReport StoryReport(PlantDesign design, IReadOnlyList<DesignStoryMoment> runMoments, DateTimeOffset throughUtc,
        DateTimeOffset nowUtc, int pastDays, int aheadDays)
    {
        var schedule = DesignStorySchedule.For(design);
        var stories = design.Stories.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var horizon = nowUtc.AddDays(aheadDays);
        var pastFrom = nowUtc.AddDays(-pastDays);

        // Past: every moment the run recorded in the window, grouped by occurrence.
        var past = runMoments.Where(m => m.PlannedUtc >= pastFrom && m.PlannedUtc <= throughUtc)
            .GroupBy(m => (m.Story, m.Occurrence))
            .Select(g =>
            {
                var story = stories[g.Key.Story];
                var events = g.OrderBy(m => m.PlannedUtc).Select(m => new DesignStoryEventView(m.Event, DesignPlanView.Snake(m.Kind.ToString()), m.Target, m.PlannedUtc, m.HappenedUtc,
                    m.HappenedUtc is { } happened ? Math.Round((nowUtc - happened).TotalHours, 1) : null,
                    m.Tags, m.Rows.Select(r => new DesignFileRow(design.TablePrefix + r.Table, r.Key)).ToList(), m.Description)).ToList();
                return View(design, schedule, story, g.Key.Occurrence, events, capAt: throughUtc);
            })
            .OrderBy(o => o.StartUtc).ThenBy(o => o.Story, StringComparer.Ordinal).ToList();

        // Upcoming: events planned after what was delivered, up to the horizon. An occurrence can
        // start before the delivery point and still have events ahead, so look back one span.
        var upcoming = new List<DesignStoryOccurrenceView>();
        var lookBack = design.Stories.Where(s => s.Recur is not null).Select(s => schedule.Span(s.Id)).DefaultIfEmpty(TimeSpan.Zero).Max();
        foreach (var occurrence in schedule.Between(throughUtc - lookBack, horizon))
        {
            var story = stories[occurrence.Story];
            var events = occurrence.Events.Select((e, i) => (e, at: occurrence.EventUtc(i))).Where(x => x.at > throughUtc && x.at <= horizon)
                .Select(x => Upcoming(design, x.e, x.at)).ToList();
            if (events.Count > 0) upcoming.Add(View(design, schedule, story, occurrence.Number, events, capAt: null));
        }
        foreach (var story in design.Stories.Where(s => s.Recur is null))
        {
            var events = story.Events.Select(e => (e, at: design.AnchorUtc + e.At)).Where(x => x.at > throughUtc && x.at <= horizon)
                .Select(x => Upcoming(design, x.e, x.at)).ToList();
            if (events.Count > 0) upcoming.Add(View(design, schedule, story, 0, events, capAt: null));
        }
        upcoming = upcoming.OrderBy(o => o.Events[0].PlannedUtc).ThenBy(o => o.Story, StringComparer.Ordinal).ToList();

        var summaries = design.Stories.Select(story =>
        {
            if (story.Recur is null)
            {
                var start = design.AnchorUtc + story.Events.Min(e => e.At);
                return new DesignStorySummary(story.Id, story.Title, false, start <= throughUtc ? start : null, start > throughUtc ? start : null, null);
            }
            var latest = schedule.Latest(story.Id, throughUtc);
            var next = schedule.Occurrence(story.Id, (latest?.Number ?? 0) + 1);
            return new DesignStorySummary(story.Id, story.Title, true, latest?.StartUtc, next.StartUtc, latest?.Number);
        }).ToList();

        // The most recent past and the nearest upcoming occurrences are kept when the lists are cut.
        return new DesignStoriesReport(design.Simulation, nowUtc, throughUtc, pastDays, aheadDays, summaries,
            past.Skip(Math.Max(0, past.Count - MaxListedStoryOccurrences)).ToList(), Math.Max(0, past.Count - MaxListedStoryOccurrences),
            upcoming.Take(MaxListedStoryOccurrences).ToList(), Math.Max(0, upcoming.Count - MaxListedStoryOccurrences));
    }

    private static DesignStoryEventView Upcoming(PlantDesign design, DesignStoryEvent storyEvent, DateTimeOffset at) =>
        new(storyEvent.Id, DesignPlanView.Snake(storyEvent.Kind.ToString()), storyEvent.Target, at, null, null,
            DesignStoryLinks.Tags(design, storyEvent), [], DesignStoryLinks.Describe(storyEvent));

    /// <summary>
    /// An occurrence with its trend window: an hour before its start to an hour after its end
    /// (a recurring story's span from the schedule; a one-time story's last event), never past
    /// <paramref name="capAt"/> when given.
    /// </summary>
    private static DesignStoryOccurrenceView View(PlantDesign design, DesignStorySchedule schedule, DesignStory story, int number,
        IReadOnlyList<DesignStoryEventView> events, DateTimeOffset? capAt)
    {
        DateTimeOffset start, end;
        bool moved = false;
        if (number > 0)
        {
            var occurrence = schedule.Occurrence(story.Id, number);
            (start, end, moved) = (occurrence.StartUtc, occurrence.EndUtc, occurrence.Moved);
        }
        else
        {
            start = design.AnchorUtc + story.Events.Min(e => e.At);
            end = design.AnchorUtc + story.Events.Max(e => e.At);
        }
        var lastSeen = events.Max(e => e.HappenedUtc ?? e.PlannedUtc);
        var trendTo = (lastSeen > end ? lastSeen : end).AddHours(1);
        if (capAt is { } cap && trendTo > cap) trendTo = cap;
        var tags = events.SelectMany(e => e.Tags).Distinct(StringComparer.Ordinal).ToList();
        return new DesignStoryOccurrenceView(story.Id, story.Title, number, start, end, moved, start.AddHours(-1), trendTo, tags, events);
    }

    /// <summary>The integration spec of a page plant, from its stored design and the Dataset it writes to.</summary>
    public DesignIntegrationSpec IntegrationSpec(string name)
    {
        var registration = RequirePagePlant(name);
        var design = StoredDesign(registration);
        string? dataset = Store(() => services.Registry.Find(name))?.Dataset ?? services.Dataset;
        return Spec(design, dataset, built: true);
    }

    /// <summary>The integration spec a file would get if it were built now (its Dataset named after the simulation). Writes nothing.</summary>
    public DesignIntegrationSpec IntegrationSpecFromFile(string designJson)
    {
        var design = LoadOrRefuse(Canonical(RequireDesign(designJson)), PlantBuild.AnchorNow(services));
        return Spec(design, services.Datasets is null ? services.Dataset : design.Simulation, built: false);
    }

    private DesignIntegrationSpec Spec(PlantDesign design, string? dataset, bool built)
    {
        var spec = JsonSerializer.SerializeToNode(DesignConnectSpec.Json(design, dataset, services.ReaderSecretHint), WebApp.Json)!;
        return new DesignIntegrationSpec(design.Simulation, dataset, built, spec, spec["atlas"]?.DeepClone(), DesignConnectSpec.Markdown(design, services.ReaderSecretHint));
    }

    /// <summary>Every page plant with its hosting state, newest data first by name order.</summary>
    public IReadOnlyList<DesignFilePlant> List() =>
        Store(() => PagePlants.List(services)).Select(Describe).ToList();

    /// <summary>One page plant's state.</summary>
    public DesignFilePlant Status(string name) => Describe(RequirePagePlant(name));

    /// <summary>The state of any plant this page built (either engine), as after start or stop.</summary>
    public DesignFilePlant Describe(string name) => Describe(Store(() => PagePlants.Find(services, name)) ?? throw NotBuiltHere(name));

    /// <summary>
    /// Starts a page plant again (the MCP tool start_plant; the page's POST /api/plants/{name}/start
    /// takes the same steps): hosting is enabled in the registry, so it also starts after a restart,
    /// and the plant catches up from its snapshot.
    /// </summary>
    public void Start(string name)
    {
        RefuseUnowned(name);
        Store(() => { services.Registry.SetHostingEnabled(name, true); return true; });
        hosting.StartPlant(name);
    }

    /// <summary>Stops a page plant until it is started again (the MCP tool stop_plant; the page's stop takes the same steps). Nothing is deleted.</summary>
    public async Task Stop(string name)
    {
        RefuseUnowned(name);
        Store(() => { services.Registry.SetHostingEnabled(name, false); return true; });
        await hosting.StopPlant(name);
        services.Log.Write("plant.stop_requested", name, new { message = "Stopped through the MCP tool stop_plant." });
    }

    private DesignFilePlant Describe(PlantRegistration registration)
    {
        string name = registration.Simulation;
        var entry = Store(() => services.Registry.Find(name));
        var status = PagePlants.Status(services, hosting, name);
        var now = services.Clock();
        string source = "interview";
        if (entry is { InterviewId: var id } && id != Guid.Empty && Store(() => services.Interviews.Load(id))?.NeedsJson is { } needsJson)
        {
            try { if (JsonNode.Parse(needsJson)?[SourceKey]?.GetValue<string>() == FileSource) source = FileSource; }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { /* unreadable needs: an interview plant */ }
        }
        double? lag = registration.TagCursorUtc is { } cursor ? Math.Round(Math.Max(0, (now - cursor).TotalSeconds), 0) : null;
        return new DesignFilePlant(name, registration.Engine, source, entry?.Dataset ?? services.Dataset, entry?.DatasetCreated == true, entry?.HostingEnabled != false,
            status.State, status.SinceUtc, status.Code, status.Message, registration.AnchorUtc, registration.StartUtc,
            registration.TagCursorUtc, lag, status.RowsApplied, status.PointsPublished, status.Failures, status.NextRetryUtc);
    }

    // ---------------- helpers ----------------

    /// <summary>Checks the text is a JSON object of kind plant-design; the issue says what to change when not.</summary>
    private static (JsonObject? Root, ValidationError? Issue) Parse(string designJson)
    {
        if (string.IsNullOrWhiteSpace(designJson))
            return (null, new("design_file.empty", "$", "The design is empty. Send the whole design file as {\"design\": { ... }}."));
        if (designJson.Length > MaxDesignBytes)
            return (null, new("design_file.too_large", "$", $"Design files are limited to {MaxDesignBytes / 1024 / 1024} MiB. Shorten descriptions or split the plant."));
        JsonNode? node;
        try { node = JsonNode.Parse(designJson); }
        catch (JsonException error)
        {
            return (null, new("design_file.invalid_json", "$", $"The design is not valid JSON (line {(error.LineNumber ?? 0) + 1}, byte {(error.BytePositionInLine ?? 0) + 1}). Fix the syntax and send it again."));
        }
        if (node is not JsonObject root)
            return (null, new("design_file.invalid_json", "$", "The design must be a JSON object with \"kind\": \"plant-design\"."));
        if (root["kind"] is not JsonValue kind || !kind.TryGetValue(out string? text) || text != "plant-design")
            return (null, new("design_file.not_a_design", "$.kind",
                "This is not a 3.0 plant design: \"kind\" must be \"plant-design\". 2.0 plant models are not accepted here; write the plant in the design format (docs/plant-design-format.md)."));
        return (root, null);
    }

    private static JsonObject RequireDesign(string designJson)
    {
        var (root, issue) = Parse(designJson);
        if (issue is not null)
            throw new DesignFileRefusal(issue.Code == "design_file.too_large" ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status422UnprocessableEntity, issue.Code, issue.Message);
        return root!;
    }

    /// <summary>Compact JSON of the design: what is stored, hashed and compared for "unchanged".</summary>
    private static string Canonical(JsonObject root) => root.ToJsonString();

    private static string Canonical(string json)
    {
        try { return JsonNode.Parse(json)?.ToJsonString() ?? json; }
        catch (JsonException) { return json; }
    }

    private static PlantDesign LoadOrRefuse(string json, DateTimeOffset anchor)
    {
        var loaded = DesignLoader.Load(json, anchor);
        if (loaded.IsValid) return loaded.Design!;
        throw new DesignFileRefusal(StatusCodes.Status422UnprocessableEntity, "design_file.invalid",
            $"The design does not validate ({loaded.Errors.Count} issue(s){(loaded.Errors.Count > MaxIssues ? $", the first {MaxIssues} listed" : "")}). Fix each issue at its path, validate again, then retry.",
            loaded.Errors.Take(MaxIssues).ToList());
    }

    private bool Owned(string name) => Store(() => services.Interviews.ApprovedSimulations()).Contains(name);

    private void RefuseUnowned(string name)
    {
        if (!Owned(name))
            throw new DesignFileRefusal(StatusCodes.Status403Forbidden, "plant.not_owned", "This plant was not approved from this page, so the page does not stop, start or remove it. Use the tool that created it (for example plant remove in its own container).");
    }

    /// <summary>The registration of a plant this page built; 404 for any other name, 409 for a 2.0 plant.</summary>
    private PlantRegistration RequirePagePlant(string name)
    {
        var registration = Store(() => PagePlants.Find(services, name)) ?? throw NotBuiltHere(name);
        if (registration.Engine != PlantEngines.Design)
            throw new DesignFileRefusal(StatusCodes.Status409Conflict, "design_file.not_design_plant",
                $"{name} is a 2.0 plant. Design files are 3.0 plant designs; change {name} in its interview, or build a new plant from a design file.");
        return registration;
    }

    private static DesignFileRefusal NotBuiltHere(string name) => new(StatusCodes.Status404NotFound, "design_file.plant_not_found",
        $"No plant named {name} was built on this page. List the plants (GET /api/plants or the MCP tool list_plants), or build it from its file (POST /api/design-files or build_plant).");

    private static PlantDesign StoredDesign(PlantRegistration registration)
    {
        var loaded = DesignLoader.Load(registration.ModelJson, registration.AnchorUtc);
        if (!loaded.IsValid)
            throw new DesignFileRefusal(StatusCodes.Status409Conflict, "plant.stored_model_invalid", "The stored design no longer validates with this version of the simulator.");
        return loaded.Design!;
    }

    /// <summary>Runs a store call; a database failure becomes a refusal with its code (503 unless given).</summary>
    private static T Store<T>(Func<T> read, int status = StatusCodes.Status503ServiceUnavailable)
    {
        try { return read(); }
        catch (RuntimeFailure failure) { throw new DesignFileRefusal(status, failure.Error.Code, failure.Message); }
    }

    /// <summary>
    /// Stores the design as the interview's next design version, ready (it is approved after the
    /// plant runs). Bookkeeping only: the plant runs either way, so a store failure is logged and
    /// the design id is null.
    /// </summary>
    private Guid? StoreDesign(Guid interviewId, string simulation, string json, Guid? basedOn)
    {
        if (services.Designs is not { } designs) return null;
        var id = Guid.NewGuid();
        try
        {
            designs.Create(id, interviewId, simulation, services.Clock(), basedOn, FileNotes);
            designs.Finish(id, DesignStatus.Ready, json);
            return id;
        }
        catch (RuntimeFailure failure)
        {
            services.Log.Write("design_file.design_not_stored", simulation, new { interviewId, code = failure.Error.Code, message = "The plant runs, but its design could not be saved as a design version. The Designs view will not list it; nothing else is affected." });
            return null;
        }
    }

    private JsonObject DesignNeeds(Guid designId)
    {
        var summary = services.Designs?.Get(designId)?.Summary;
        return new JsonObject
        {
            ["id"] = designId.ToString("D"), ["version"] = summary?.Version, ["status"] = summary?.Status, ["verdict"] = null, ["failedStage"] = null
        };
    }

    /// <summary>Takes back an admitted plant that could not be given an owner: its tables, then the Dataset this build created.</summary>
    private async Task Unbuild(string simulation, string? dataset)
    {
        try { services.Plants.Remove(simulation); }
        catch (RuntimeFailure failure) { services.Log.Write("plant.unbuild_failed", simulation, new { step = "tables", code = failure.Error.Code, message = "The plant's tables could not be removed after its build failed. Remove it with the CLI (plant remove)." }); }
        if (dataset is null) return;
        try { await services.Datasets!.Delete(dataset, CancellationToken.None); }
        catch (RuntimeFailure failure) { services.Log.Write("plant.dataset_cleanup_failed", simulation, new { code = failure.Error.Code, message = $"The plant was not built, and its new Dataset {dataset} could not be deleted again. Delete it in Historian → Datasets." }); }
    }

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 3) : null;
}
