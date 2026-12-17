using System.Globalization;
using System.Text;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

/// <summary>How a preview samples tags.</summary>
public sealed record DesignPreviewOptions
{
    /// <summary>The coarse grid of the tag samples shown (default one hour).</summary>
    public TimeSpan TagGrid { get; init; } = TimeSpan.FromHours(1);
    /// <summary>
    /// How often each tag is checked against its range: every sample of the tag, or at
    /// most this often for faster tags (default 1 minute; zero checks every sample).
    /// </summary>
    public TimeSpan RangeCheckEvery { get; init; } = TimeSpan.FromMinutes(1);
    /// <summary>Example rows shown per table (their final values).</summary>
    public int ExampleRows { get; init; } = 3;
}

/// <summary>A table in the preview: its row count, inserts and updates, and a few final rows.</summary>
public sealed record DesignPreviewTable(string Name, bool Core, int Rows, int Inserts, int Updates, IReadOnlyList<IReadOnlyDictionary<string, object?>> Examples);

/// <summary>A tag in the preview: range-check statistics and coarse samples.</summary>
/// <param name="Checked">Samples checked against the range.</param>
/// <param name="OutOfRange">Checked samples whose value left the range (they are published clamped).</param>
/// <param name="RawMinimum">Lowest checked value before clamping (numbers only).</param>
public sealed record DesignPreviewTag(string Tag, string Unit, string? Asset, double RangeMinimum, double RangeMaximum, long Checked, long OutOfRange,
    double? RawMinimum, double? RawMaximum, double? Mean, IReadOnlyList<KeyValuePair<DateTimeOffset, object?>> Coarse);

/// <summary>
/// Rows written twice for one event: <c>same_key</c> when rules wrote the same key of a table
/// more than once for one event, <c>same_row</c> when different rules inserted rows with
/// identical values (all but the key) for one event. <see cref="Count"/> is how many events
/// did so; <see cref="Utc"/> is the first.
/// </summary>
public sealed record DesignPreviewDuplicate(string Kind, string Table, IReadOnlyList<string> Rules, DateTimeOffset Utc, string Event, int Count)
{
    public const string SameKey = "same_key", SameRow = "same_row";
}

/// <summary>An area's share of time running and its downtime over the run.</summary>
public sealed record DesignPreviewArea(string Area, string Name, int Assets, double UtilizationPercent, double UnplannedDowntimeHours, double PlannedDowntimeHours, int Failures);

/// <summary>An asset's share of the run in each state category that matters for sanity checks.</summary>
/// <param name="RunningPercent">Share of the run in a <c>running</c> state, 0-100.</param>
public sealed record DesignPreviewAsset(string Asset, string Area, double RunningPercent);

/// <summary>A buffer's lowest and highest level over the run.</summary>
public sealed record DesignPreviewBuffer(string Buffer, string Unit, double Capacity, double Minimum, DateTimeOffset MinimumUtc, double Maximum, DateTimeOffset MaximumUtc);

/// <summary>A KPI at the run's end, or why it has no value.</summary>
public sealed record DesignPreviewKpi(string Id, string Name, string Unit, double? Value, string? Problem);

/// <summary>
/// What a design does over a run, for the review step and the person approving it: final
/// tables with row counts, tags on a coarse grid with a range check, utilization and
/// downtime per area, buffer extremes, KPIs, story moments and run-time issues (rule
/// errors such as design.rule.duplicate_key, formula failures). Industry-neutral: every
/// name comes from the design.
/// </summary>
public sealed record DesignPreviewReport(
    string Simulation, string Site, string Industry, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    IReadOnlyList<DesignPreviewTable> Tables, IReadOnlyList<DesignPreviewTag> Tags, IReadOnlyList<DesignPreviewArea> Areas,
    IReadOnlyList<DesignPreviewBuffer> Buffers, IReadOnlyList<DesignPreviewKpi> Kpis, IReadOnlyList<DesignStoryMoment> Moments,
    IReadOnlyList<DesignRuntimeIssue> Issues)
{
    /// <summary>Rows that one event wrote twice (a duplicated rule, or two rules on one key); a design error.</summary>
    public IReadOnlyList<DesignPreviewDuplicate> Duplicates { get; init; } = [];

    /// <summary>The occurrences of recurring stories that start in the run, in time order (empty without recurring stories).</summary>
    public IReadOnlyList<DesignStoryOccurrence> StoryOccurrences { get; init; } = [];

    /// <summary>Each asset's share of the run spent running (not in <see cref="Summary"/>; the areas summarise it there).</summary>
    public IReadOnlyList<DesignPreviewAsset> Assets { get; init; } = [];

    /// <summary>Tags whose checked values left their range.</summary>
    public IReadOnlyList<DesignPreviewTag> OutOfRange => Tags.Where(t => t.OutOfRange > 0).ToList();

    /// <summary>A plain-text summary of the preview (no values beyond the design's own names and numbers).</summary>
    public string Summary()
    {
        var text = new StringBuilder();
        string N(double value, string format = "#,##0.#") => value.ToString(format, CultureInfo.InvariantCulture);
        text.AppendLine(FormattableString.Invariant($"{Simulation} ({Site}, {Industry}): {N((EndUtc - StartUtc).TotalDays)} days, {StartUtc:yyyy-MM-dd HH:mm} to {EndUtc:yyyy-MM-dd HH:mm} UTC."));
        var domain = Tables.Where(t => !t.Core).ToList();
        text.AppendLine($"Tables: {Tables.Count} ({Tables.Count - domain.Count} core, {domain.Count} domain), {N(Tables.Sum(t => t.Rows))} rows.");
        foreach (var table in Tables.Where(t => t.Rows > 0))
            text.AppendLine($"  {table.Name}: {N(table.Rows)} rows ({N(table.Inserts)} inserts, {N(table.Updates)} updates){(table.Core ? "" : " [domain]")}");
        text.AppendLine($"Tags: {Tags.Count}; {OutOfRange.Count} left their range.");
        foreach (var tag in Tags)
            text.AppendLine($"  {tag.Tag} [{tag.Unit}]: {(tag.Mean is { } mean ? $"mean {N(mean, "#,##0.###")}, min {N(tag.RawMinimum ?? 0, "#,##0.###")}, max {N(tag.RawMaximum ?? 0, "#,##0.###")}" : "text/boolean")}" +
                $"{(tag.OutOfRange > 0 ? $"; {N(tag.OutOfRange)} of {N(tag.Checked)} checked samples out of range [{N(tag.RangeMinimum)}, {N(tag.RangeMaximum)}]" : "")}");
        text.AppendLine("Areas:");
        foreach (var area in Areas)
            text.AppendLine($"  {area.Name}: utilization {N(area.UtilizationPercent)}%, unplanned downtime {N(area.UnplannedDowntimeHours)} h ({area.Failures} failures), planned {N(area.PlannedDowntimeHours)} h");
        if (Buffers.Count > 0) text.AppendLine("Buffers:");
        foreach (var buffer in Buffers)
            text.AppendLine($"  {buffer.Buffer}: {N(buffer.Minimum)} to {N(buffer.Maximum)} {buffer.Unit} of {N(buffer.Capacity)}");
        if (Kpis.Count > 0) text.AppendLine("KPIs:");
        foreach (var kpi in Kpis)
            text.AppendLine($"  {kpi.Name}: {(kpi.Value is { } value ? N(value, "#,##0.##") + " " + kpi.Unit : "no value (" + kpi.Problem + ")")}");
        if (StoryOccurrences.Count > 0)
        {
            text.AppendLine($"Story occurrences: {StoryOccurrences.Count}");
            foreach (var story in StoryOccurrences.GroupBy(o => o.Story))
                text.AppendLine($"  {story.Key}: {story.Count()} ({string.Join(", ", story.Select(o => FormattableString.Invariant($"#{o.Number} {o.StartUtc:yyyy-MM-dd HH:mm}{(o.Moved ? "*" : "")}")))})");
            text.AppendLine("  (* moved by its window or by another story sharing an asset)");
        }
        text.AppendLine($"Story moments: {Moments.Count}");
        foreach (var moment in Moments)
            text.AppendLine(FormattableString.Invariant($"  {moment.HappenedUtc ?? moment.PlannedUtc:yyyy-MM-dd HH:mm} {moment.Story}.{moment.Event} ({DesignReaders.SnakeCase(moment.Kind.ToString())} on {moment.Target}): {moment.Description}") +
                (moment.Tags.Count > 0 ? $" Tags: {string.Join(", ", moment.Tags)}." : "") +
                (moment.Rows.Count > 0 ? $" Rows: {string.Join(", ", moment.Rows.Select(r => r.Table + " " + r.Key))}." : ""));
        foreach (var duplicate in Duplicates)
            text.AppendLine(FormattableString.Invariant($"Duplicate rows ({duplicate.Kind}): {duplicate.Table} written twice by rule(s) {string.Join(", ", duplicate.Rules)} for {duplicate.Count} event(s), first {duplicate.Utc:yyyy-MM-dd HH:mm} on {duplicate.Event}."));
        text.AppendLine(Issues.Count == 0 ? "Issues: none." : $"Issues: {Issues.Count}");
        foreach (var issue in Issues) text.AppendLine($"  {issue.Code} at {issue.Path}: {issue.Message}");
        return text.ToString();
    }
}

/// <summary>Builds a <see cref="DesignPreviewReport"/> from a run.</summary>
public static class DesignPreview
{
    /// <summary>Previews a run made by <see cref="DesignEngine.Run"/> (normally from the plant start to the anchor).</summary>
    public static DesignPreviewReport Build(DesignRun run, DesignPreviewOptions? options = null)
    {
        options ??= new DesignPreviewOptions();
        var design = run.Design;
        var signals = run.Signals;
        var tables = BuildTables(run, options);
        var tags = signals.Tags.Select(tag => BuildTag(signals, tag, run, options)).ToList();
        var issues = run.Issues.Concat(signals.Issues).ToList();
        var schedule = DesignStorySchedule.For(design);
        var occurrences = schedule.HasRecurring ? schedule.Between(run.StartUtc, run.EndUtc) : [];
        issues.AddRange(schedule.StaleIssues(run.StartUtc, run.EndUtc));
        return new DesignPreviewReport(design.Simulation, design.Site.Name, design.Site.Industry, run.StartUtc, run.EndUtc,
            tables, tags, BuildAreas(run), BuildBuffers(run), BuildKpis(run), run.StoryMoments, issues)
        { Duplicates = BuildDuplicates(run), Assets = BuildAssets(run), StoryOccurrences = occurrences };
    }


    /// <summary>
    /// Each KPI at the run's end, or why it has no value. Cheap next to <see cref="Build"/>
    /// (no tag range check): the plant browser and the demo guide use it on a live plant.
    /// </summary>
    public static IReadOnlyList<DesignPreviewKpi> Kpis(DesignRun run) => BuildKpis(run);

    /// <summary>Utilization, planned and unplanned downtime hours and failures per area over the run.</summary>
    public static IReadOnlyList<DesignPreviewArea> Areas(DesignRun run) => BuildAreas(run);

    /// <summary>
    /// Rule writes grouped by the event that caused them (instant, event and table): the same
    /// key written more than once, or inserts by different rules whose rows are identical
    /// apart from the key (a duplicated rule with an id() key). Columns holding the row's own
    /// key are left out of the comparison. One entry per kind, table and rules, with a count.
    /// </summary>
    private static List<DesignPreviewDuplicate> BuildDuplicates(DesignRun run)
    {
        var inserted = new Dictionary<(DateTimeOffset, string, string), IReadOnlyDictionary<string, object?>>();
        foreach (var change in run.Changes.Where(c => c.Operation == "insert")) inserted.TryAdd((change.Utc, change.Table, change.Key), change.Columns);
        var found = new Dictionary<(string Kind, string Table, string Rules), DesignPreviewDuplicate>();
        void Add(string kind, string table, IEnumerable<string> rules, DesignRuleWrite first)
        {
            var list = rules.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var key = (kind, table, string.Join(",", list));
            string occurrence = first.EventKind + ":" + first.EventTarget + (first.EventDetail is null ? "" : "." + first.EventDetail);
            found[key] = found.TryGetValue(key, out var seen) ? seen with { Count = seen.Count + 1 } : new DesignPreviewDuplicate(kind, table, list, first.Utc, occurrence, 1);
        }
        foreach (var group in run.RuleWrites.GroupBy(w => (w.Utc, w.EventKind, w.EventTarget, w.EventDetail, w.Table)))
        {
            var writes = group.ToList();
            if (writes.Count < 2) continue;
            foreach (var sameKey in writes.GroupBy(w => w.Key, StringComparer.Ordinal).Where(g => g.Count() > 1))
                Add(DesignPreviewDuplicate.SameKey, group.Key.Table, sameKey.Select(w => w.Rule), sameKey.First());
            var inserts = writes.Where(w => w.Operation == "insert" && inserted.ContainsKey((w.Utc, w.Table, w.Key))).ToList();
            for (int i = 0; i < inserts.Count; i++)
                for (int j = i + 1; j < inserts.Count; j++)
                    if (inserts[i].Rule != inserts[j].Rule && inserts[i].Key != inserts[j].Key &&
                        SameValues(inserted[(inserts[i].Utc, inserts[i].Table, inserts[i].Key)], inserts[i].Key, inserted[(inserts[j].Utc, inserts[j].Table, inserts[j].Key)], inserts[j].Key))
                        Add(DesignPreviewDuplicate.SameRow, group.Key.Table, [inserts[i].Rule, inserts[j].Rule], inserts[i]);
        }
        return found.Values.ToList();
    }

    private static bool SameValues(IReadOnlyDictionary<string, object?> a, string keyA, IReadOnlyDictionary<string, object?> b, string keyB)
    {
        static Dictionary<string, string?> Values(IReadOnlyDictionary<string, object?> row, string key) =>
            row.Where(p => !string.Equals(Convert.ToString(p.Value, CultureInfo.InvariantCulture), key, StringComparison.Ordinal))
                .ToDictionary(p => p.Key, p => Convert.ToString(p.Value, CultureInfo.InvariantCulture), StringComparer.Ordinal);
        var left = Values(a, keyA);
        var right = Values(b, keyB);
        return left.Count > 0 && left.Count == right.Count && left.All(p => right.TryGetValue(p.Key, out var v) && v == p.Value);
    }

    private static List<DesignPreviewTable> BuildTables(DesignRun run, DesignPreviewOptions options)
    {
        var result = new List<DesignPreviewTable>();
        var names = DesignCoreTables.All.Select(t => (t.Name, Core: true)).Concat(run.Design.Tables.Domain.Select(t => (t.Name, Core: false)));
        var byTable = run.Changes.GroupBy(c => c.Table).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var (name, core) in names)
        {
            var changes = byTable.GetValueOrDefault(name) ?? [];
            var rows = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var change in changes)
            {
                if (!rows.TryGetValue(change.Key, out var row)) { rows[change.Key] = row = new(StringComparer.Ordinal); order.Add(change.Key); }
                foreach (var (column, value) in change.Columns) row[column] = value;
            }
            var examples = order.Count == 0 ? [] : new[] { 0, order.Count / 2, order.Count - 1 }.Distinct().Take(options.ExampleRows)
                .Select(i => (IReadOnlyDictionary<string, object?>)rows[order[i]]).ToList();
            result.Add(new DesignPreviewTable(name, core, rows.Count, changes.Count(c => c.Operation == "insert"), changes.Count(c => c.Operation == "update"), examples));
        }
        return result;
    }

    private static DesignPreviewTag BuildTag(DesignSignals signals, DesignTag tag, DesignRun run, DesignPreviewOptions options)
    {
        long step = Math.Max(tag.Sample.Ticks, options.RangeCheckEvery.Ticks);
        step = (step + tag.Sample.Ticks - 1) / tag.Sample.Ticks * tag.Sample.Ticks; // stay on the tag's grid
        long checkedCount = 0, outOfRange = 0, numbers = 0;
        double sum = 0, minimum = double.PositiveInfinity, maximum = double.NegativeInfinity;
        for (var t = DesignSignals.FirstSampleAtOrAfter(tag, run.StartUtc); t < run.EndUtc; t = t.AddTicks(step))
        {
            if (signals.Sample(tag, t) is not { } sample) continue;
            checkedCount++;
            if (sample.OutOfRange) outOfRange++;
            if (sample.Value is double)
            {
                numbers++;
                sum += sample.Raw;
                minimum = Math.Min(minimum, sample.Raw);
                maximum = Math.Max(maximum, sample.Raw);
            }
        }
        var coarse = new List<KeyValuePair<DateTimeOffset, object?>>();
        for (var t = DesignSignals.FirstSampleAtOrAfter(tag with { Sample = Lcm(tag.Sample, options.TagGrid) }, run.StartUtc); t < run.EndUtc; t += Lcm(tag.Sample, options.TagGrid))
            coarse.Add(new(t, signals.ValueAt(tag, t)));
        return new DesignPreviewTag(tag.Name, tag.Unit, tag.Asset, tag.Minimum, tag.Maximum, checkedCount, outOfRange,
            numbers > 0 ? minimum : null, numbers > 0 ? maximum : null, numbers > 0 ? sum / numbers : null, coarse);
    }

    /// <summary>The coarse grid rounded to a whole number of the tag's samples.</summary>
    private static TimeSpan Lcm(TimeSpan sample, TimeSpan grid) =>
        TimeSpan.FromTicks(Math.Max(1, (grid.Ticks + sample.Ticks - 1) / sample.Ticks) * sample.Ticks);

    private static List<DesignPreviewArea> BuildAreas(DesignRun run)
    {
        var design = run.Design;
        double hours = (run.EndUtc - run.StartUtc).TotalHours;
        var downtime = new Dictionary<string, (string Asset, string Category, double Minutes)>(StringComparer.Ordinal);
        foreach (var change in run.Changes.Where(c => c.Table == "downtime_events"))
        {
            downtime.TryGetValue(change.Key, out var row);
            if (change.Columns.TryGetValue("asset_id", out var asset)) row.Asset = (string)asset!;
            if (change.Columns.TryGetValue("category", out var category)) row.Category = (string)category!;
            if (change.Columns.TryGetValue("duration_minutes", out var minutes) && minutes is double m) row.Minutes = m;
            downtime[change.Key] = row;
        }
        return design.Areas.Select(area =>
        {
            var members = design.Assets.Where(a => a.Area == area.Id).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            double running = run.Segments.Where(s => members.Contains(s.Asset) && s.Category == StateCategory.Running).Sum(s => (s.End - s.Start).TotalHours);
            var rows = downtime.Values.Where(d => d.Asset is not null && members.Contains(d.Asset)).ToList();
            return new DesignPreviewArea(area.Id, area.Name, members.Count, Math.Round(100 * running / Math.Max(1e-9, hours * members.Count), 1),
                Math.Round(rows.Where(r => r.Category == "unplanned").Sum(r => r.Minutes) / 60, 1),
                Math.Round(rows.Where(r => r.Category == "planned").Sum(r => r.Minutes) / 60, 1),
                run.Failures.Count(f => members.Contains(f.Asset)));
        }).ToList();
    }

    private static List<DesignPreviewAsset> BuildAssets(DesignRun run)
    {
        double hours = Math.Max(1e-9, (run.EndUtc - run.StartUtc).TotalHours);
        var running = run.Segments.Where(s => s.Category == StateCategory.Running)
            .GroupBy(s => s.Asset, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(s => (s.End - s.Start).TotalHours), StringComparer.Ordinal);
        return run.Design.Assets.Select(a => new DesignPreviewAsset(a.Id, a.Area, Math.Round(100 * running.GetValueOrDefault(a.Id) / hours, 1))).ToList();
    }

    private static List<DesignPreviewBuffer> BuildBuffers(DesignRun run) =>
        run.Design.Buffers.Select(buffer =>
        {
            var segments = run.BufferSegments.Where(s => s.Buffer == buffer.Id).ToList();
            string unit = run.Design.Materials.FirstOrDefault(m => m.Id == buffer.Material)?.Unit ?? "";
            if (segments.Count == 0) return new DesignPreviewBuffer(buffer.Id, unit, buffer.Capacity, buffer.Initial, run.StartUtc, buffer.Initial, run.StartUtc);
            // Levels are linear within a segment, so the extremes are at segment ends.
            var points = segments.SelectMany(s => new[] { (s.Start, s.From), (s.End, s.To) }).ToList();
            var low = points.MinBy(p => p.Item2);
            var high = points.MaxBy(p => p.Item2);
            return new DesignPreviewBuffer(buffer.Id, unit, buffer.Capacity, Math.Round(low.Item2, 3), low.Item1, Math.Round(high.Item2, 3), high.Item1);
        }).ToList();

    private static List<DesignPreviewKpi> BuildKpis(DesignRun run)
    {
        var context = new KpiContext(run);
        return run.Design.Kpis.Select(kpi =>
        {
            var result = run.Design.Formulas!.Get(kpi.Formula).Evaluate(context);
            return result.Succeeded && result.Value.Kind == FormulaValueKind.Number
                ? new DesignPreviewKpi(kpi.Id, kpi.Name, kpi.Unit, Math.Round(result.Value.Number, 4), null)
                : new DesignPreviewKpi(kpi.Id, kpi.Name, kpi.Unit, null, result.ErrorMessage ?? "no value");
        }).ToList();
    }

    /// <summary>
    /// What a KPI formula reads: the run's history up to its end. rows() counts inserts in
    /// the window, timeIn() sums state segments, produced() and consumed() take batches and
    /// cycles finished in the window and continuous runs in proportion to their overlap,
    /// meanRepair() averages failure-to-repair times of repairs in the window, mean() and
    /// integral() read the tags. Other references read the plant as it was at the end.
    /// </summary>
    private sealed class KpiContext(DesignRun run) : IFormulaContext
    {
        private readonly DesignSimulation timeline = run.Timeline!;
        private readonly DateTimeOffset at = run.EndUtc.AddTicks(-1);

        public ulong Seed => run.Design.Seed;
        public DateTimeOffset Now => run.EndUtc;
        public DateTimeOffset Start => run.Design.StartUtc;
        public long RandomBucket => run.EndUtc.UtcTicks;
        public string Instance => "";
        public FormulaStateStore State { get; } = new();
        public string AssetState(string asset) => timeline.StateAt(asset, at)?.State.Id ?? "";
        public TimeSpan TimeInState(string asset) => timeline.StateAt(asset, at) is { } state ? run.EndUtc - state.Since : TimeSpan.Zero;
        public FormulaValue Signal(string tag) => run.Signals.Tag(tag) is { } t && run.Signals.ValueAt(t, new DateTimeOffset((at.UtcTicks / t.Sample.Ticks) * t.Sample.Ticks, TimeSpan.Zero)) is { } value
            ? value switch { double d => FormulaValue.Of(d), bool b => FormulaValue.Of(b), _ => FormulaValue.Of(value.ToString() ?? "") }
            : FormulaValue.Fail("The tag has no sample at the end of the run.");
        public FormulaValue? PreviousSignal(string tag) => Signal(tag) is { IsError: false } value ? value : null;
        public double BufferLevel(string buffer) => timeline.BufferLevelAt(buffer, at);
        public FormulaOperationStatus Operation(string asset) => timeline.OperationAt(asset, at);
        public FormulaFailureStatus Failure(string asset, string? failure) => timeline.FailureAt(asset, failure, at);
        public FormulaWorkOrderStatus WorkOrder(string asset) => timeline.WorkOrderAt(asset, at);
        public FormulaStoryStatus Story(string story) => DesignSimulation.StoryStatus(run.Design, story, at);
        public FormulaValue EventField(string field, string? argument) => FormulaValue.Fail("No triggering event in a KPI.");
        public FormulaValue Row(string column) => FormulaValue.Fail("No table row in a KPI.");
        public FormulaValue? Lookup(string table, FormulaValue key, string column) =>
            DesignSimulation.KeyText(key) is { } text ? timeline.RowValueAt(table, text, column, at) : null;
        public FormulaValue? Latest(string table, string column) => timeline.LatestValueAt(table, column, at);
        public string NextId(string prefix) => "";
        public double? SignalMean(string tag, TimeSpan window) => run.Signals.Window(tag, window, run.EndUtc, integral: false);
        public double? SignalIntegral(string tag, TimeSpan window) => run.Signals.Window(tag, window, run.EndUtc, integral: true);

        public double? Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window)
        {
            var from = run.EndUtc - window;
            double Overlap(DateTimeOffset start, DateTimeOffset end) => Math.Max(0, ((end < run.EndUtc ? end : run.EndUtc) - (start > from ? start : from)).TotalSeconds);
            switch (aggregate)
            {
                case FormulaAggregate.Rows:
                    return run.Changes.Count(c => c.Table == target && c.Operation == "insert" && c.Utc > from && c.Utc <= run.EndUtc);
                case FormulaAggregate.TimeIn:
                    return run.Segments.Where(s => s.Asset == target && (s.State == detail || DesignReaders.SnakeCase(s.Category.ToString()) == detail))
                        .Sum(s => Overlap(s.Start, s.End));
                case FormulaAggregate.Produced or FormulaAggregate.Consumed:
                    double total = 0;
                    foreach (var record in run.OperationRecords)
                    {
                        var amounts = aggregate == FormulaAggregate.Produced ? record.Produced : record.Consumed;
                        if (!amounts.TryGetValue(target, out double amount)) continue;
                        bool continuous = run.Design.Operations.First(o => o.Id == record.Operation).Mode == OperationMode.Continuous;
                        if (continuous && record.End > record.Start) total += amount * Overlap(record.Start, record.End) / (record.End - record.Start).TotalSeconds;
                        else if (!continuous && record.End > from && record.End <= run.EndUtc) total += amount;
                    }
                    return total;
                case FormulaAggregate.MeanRepair:
                    var repairs = run.Failures.Where(f => f.Asset == target && f.RepairedUtc is { } r && r > from && r <= run.EndUtc)
                        .Select(f => (f.RepairedUtc!.Value - f.FailedUtc).TotalSeconds).ToList();
                    return repairs.Count == 0 ? null : repairs.Average();
                default:
                    return null;
            }
        }
    }
}
