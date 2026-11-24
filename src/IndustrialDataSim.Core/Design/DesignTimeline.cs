using System.Globalization;
using IndustrialDataSim.Core.Formula;

namespace IndustrialDataSim.Core.Design;

// The timeline: what the plant looked like at any past instant.
//
// Signals are a pure function of the run: a tag's value at an instant depends only on
// what the plant was doing then (asset states, operations and their phases, buffer
// levels, failures and their warning ramps, work orders, table rows) plus seeded noise.
// The engine records that history here as it runs, per asset, buffer, failure and table,
// so a signal can be computed for any instant, both while the engine runs (a rule's
// integral() over the last heat reads samples strictly before now, which are final) and
// after it (the host samples every tag in slices).
//
// Conventions:
//   - An instant sees the state after every change made at that instant (the last state
//     mark, row version or segment that starts at or before it).
//   - Entries are appended in time order, so lookups are binary searches.
//   - Open entries (the current state, the batch in progress, the open buffer segment and
//     warning ramp) are read from the live runtime; after the run every open entry is
//     closed at the run's end, so the same code answers both ways.
//   - A snapshot keeps the last HistoryRetention of the timeline (plus the entry in force
//     at its start), so a resumed run computes the same values from its first instant: a
//     signal with previous() or sumLast() replays at most two days of its grid, and a
//     rule's mean() or integral() reads at most 24 hours back (DesignSignals.cs).
internal sealed partial class DesignSimulation
{
    /// <summary>How much timeline a snapshot keeps before its instant (see DesignSignals.ReplayBlock).</summary>
    internal static readonly TimeSpan HistoryRetention = TimeSpan.FromHours(74);

    private readonly Dictionary<string, List<StateMark>> stateMarks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<OperationEpisode>> episodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OperationEpisode> openEpisodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DesignBufferSegment>> bufferHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DesignWarningSegment>> warningHistory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<FailureSpan>> failureSpans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<WorkSpan>> workSpans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TableHistory> tables = new(StringComparer.Ordinal);

    private static List<T> ListOf<T>(Dictionary<string, List<T>> map, string key)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        return list;
    }

    // ---------------- recording (called by the engine as things happen) ----------------

    private void MarkState(AssetRuntime asset) =>
        ListOf(stateMarks, asset.Definition.Id).Add(new StateMark { At = now, State = asset.State.Id });

    private void BeginEpisode(OperationRuntime operation)
    {
        var state = operation.State;
        var episode = new OperationEpisode
        {
            Operation = operation.Definition.Id, Asset = operation.Asset.Definition.Id, Number = state.Number, Continuous = operation.IsContinuous,
            Start = now, DurationMinutes = state.DurationMinutes, PhaseMinutes = [.. state.PhaseMinutes],
            Lot = state.Lot, Consumed = operation.IsContinuous ? [] : new Dictionary<string, double>(state.Consumed, StringComparer.Ordinal)
        };
        if (!operation.IsContinuous) episode.Stretches.Add(new EpisodeStretch { Start = now });
        else episode.Lots.Add(new EpisodeLot { At = now, Lot = state.Lot });
        ListOf(episodes, episode.Asset).Add(episode);
        openEpisodes[episode.Operation] = episode;
    }

    private OperationEpisode? OpenEpisode(OperationRuntime operation) => openEpisodes.GetValueOrDefault(operation.Definition.Id);

    /// <summary>A batch stopped processing (paused, or processed in full).</summary>
    private void EpisodePaused(OperationRuntime operation)
    {
        if (OpenEpisode(operation) is { } episode && episode.Stretches.Count > 0 && episode.Stretches[^1].End is null)
            episode.Stretches[^1].End = now;
    }

    private void EpisodeResumed(OperationRuntime operation) =>
        OpenEpisode(operation)?.Stretches.Add(new EpisodeStretch { Start = now });

    private void EpisodeHolding(OperationRuntime operation)
    {
        if (OpenEpisode(operation) is { } episode) episode.HoldingFrom = now;
    }

    private void EndEpisode(OperationRuntime operation)
    {
        if (OpenEpisode(operation) is not { } episode) return;
        EpisodePaused(operation);
        episode.End = now;
        episode.Produced = new Dictionary<string, double>(operation.State.Produced, StringComparer.Ordinal);
        openEpisodes.Remove(operation.Definition.Id);
    }

    /// <summary>A continuous run's output lot changed (allocated, or its window closed).</summary>
    private void EpisodeLot(OperationRuntime operation)
    {
        if (OpenEpisode(operation) is not { Continuous: true } episode) return;
        if (episode.Lots.Count > 0 && episode.Lots[^1].Lot == operation.State.Lot) return;
        episode.Lots.Add(new EpisodeLot { At = now, Lot = operation.State.Lot });
    }

    private void RecordBufferSegment(DesignBufferSegment segment)
    {
        bufferSegments.Add(segment);
        ListOf(bufferHistory, segment.Buffer).Add(segment);
    }

    private void RecordWarning(DesignWarningSegment segment)
    {
        warnings.Add(segment);
        ListOf(warningHistory, segment.Failure).Add(segment);
    }

    private void FailureSpanStarted(AssetRuntime asset, string failure) =>
        ListOf(failureSpans, asset.Definition.Id).Add(new FailureSpan { Failure = failure, Failed = now });

    private void FailureSpanRepaired(AssetRuntime asset, string failure)
    {
        var spans = ListOf(failureSpans, asset.Definition.Id);
        for (int i = spans.Count - 1; i >= 0; i--)
            if (spans[i].Failure == failure && spans[i].Repaired is null) { spans[i].Repaired = now; return; }
    }

    /// <summary>The asset's out-of-service episode now has a work order (corrective once detected, preventive once started).</summary>
    private void WorkSpanActive(AssetRuntime asset, WorkOrderRuntime order) =>
        ListOf(workSpans, asset.Definition.Id).Add(new WorkSpan { WorkOrder = order.Id, Active = now, Started = order.Kind == "preventive" ? now : null });

    private void WorkSpanStarted(AssetRuntime asset, WorkOrderRuntime order)
    {
        if (ListOf(workSpans, asset.Definition.Id).LastOrDefault(w => w.WorkOrder == order.Id) is { } span) span.Started ??= now;
    }

    private void WorkSpanCompleted(AssetRuntime asset, WorkOrderRuntime order)
    {
        if (ListOf(workSpans, asset.Definition.Id).LastOrDefault(w => w.WorkOrder == order.Id) is { } span) span.Completed = now;
    }

    /// <summary>Keeps every row's versions (rules' row.*, lookup() and signals read rows as of an instant).</summary>
    private void TrackRow(string table, string key, string operation, Dictionary<string, object?> columns)
    {
        if (!tables.TryGetValue(table, out var history)) tables[table] = history = new TableHistory();
        if (operation == "insert" || !history.Rows.TryGetValue(key, out var versions))
        {
            if (!history.Rows.ContainsKey(key)) history.Order.Add(key);
            history.Rows[key] = versions = [];
            if (operation == "insert") history.Inserts.Add(new InsertMark { At = now, Key = key });
            versions.Add(new RowVersion { At = now, Columns = new Dictionary<string, object?>(columns, StringComparer.Ordinal) });
            return;
        }
        var merged = new Dictionary<string, object?>(versions[^1].Columns, StringComparer.Ordinal);
        foreach (var (column, value) in columns) merged[column] = value;
        // Several changes of one row at one instant keep one version: the instant's final row.
        if (versions[^1].At == now) versions[^1].Columns = merged;
        else versions.Add(new RowVersion { At = now, Columns = merged });
    }

    /// <summary>The row's current values, or null when the table has no row with this key.</summary>
    private Dictionary<string, object?>? CurrentRow(string table, string key) =>
        tables.TryGetValue(table, out var history) && history.Rows.TryGetValue(key, out var versions) ? versions[^1].Columns : null;

    // ---------------- reading the timeline at an instant ----------------

    /// <summary>Index of the last item whose time is at or before <paramref name="utc"/>, or -1.</summary>
    private static int LastAtOrBefore<T>(List<T> items, DateTimeOffset utc, Func<T, DateTimeOffset> time)
    {
        int low = 0, high = items.Count - 1, found = -1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (time(items[middle]) <= utc) { found = middle; low = middle + 1; }
            else high = middle - 1;
        }
        return found;
    }

    /// <summary>The asset's state at an instant and when it entered it; null before its first state.</summary>
    internal (DesignState State, DateTimeOffset Since)? StateAt(string asset, DateTimeOffset utc)
    {
        if (!stateMarks.TryGetValue(asset, out var marks) || !assets.TryGetValue(asset, out var runtime)) return null;
        int index = LastAtOrBefore(marks, utc, m => m.At);
        if (index < 0) return null;
        return (StateOf(runtime, marks[index].State), marks[index].At);
    }

    /// <summary>
    /// What op.* reads for an asset at an instant: the operation in progress then (the
    /// first in design order when several are), else the one that finished last.
    /// Continuous runs report progress 0 and no amounts; a batch reports what it took at
    /// its start and, once finished, what it made.
    /// </summary>
    internal FormulaOperationStatus OperationAt(string asset, DateTimeOffset utc)
    {
        if (!episodes.TryGetValue(asset, out var list) || list.Count == 0) return FormulaOperationStatus.Idle;
        int last = LastAtOrBefore(list, utc, e => e.Start);
        if (last < 0) return FormulaOperationStatus.Idle;
        OperationEpisode? running = null, finished = null;
        // Episodes of one asset rarely overlap; scan back over those that may still be open.
        for (int i = last; i >= 0 && i >= last - 32; i--)
        {
            var episode = list[i];
            if (episode.End is null || episode.End > utc)
            {
                if (running is null || OperationOrder(episode.Operation) < OperationOrder(running.Operation)) running = episode;
            }
            else if (finished is null || episode.End > finished.End) finished = episode;
        }
        if (running is null && finished is null)
            finished = list.Take(last + 1).Where(e => e.End is not null && e.End <= utc).MaxBy(e => e.End);
        var definition = running is not null ? operations[running.Operation].Definition : finished is not null ? operations[finished.Operation].Definition : null;
        if (definition is null) return FormulaOperationStatus.Idle;
        string material = definition.Produces.Count > 0 ? definition.Produces[0].Material : "";
        var empty = NoAmounts;
        if (running is null)
            return new FormulaOperationStatus(definition.Id, false, true, TimeSpan.Zero, 0, "", TimeSpan.Zero, 0, material, "",
                finished!.Consumed, (IReadOnlyDictionary<string, double>?)finished.Produced ?? empty);
        var elapsed = utc - running.Start;
        if (running.Continuous)
        {
            int lot = LastAtOrBefore(running.Lots, utc, l => l.At);
            return new FormulaOperationStatus(definition.Id, true, false, elapsed, 0, "", TimeSpan.Zero, 0, material,
                lot >= 0 ? running.Lots[lot].Lot ?? "" : "", empty, empty);
        }
        double processed = 0;
        bool processing = false;
        foreach (var stretch in running.Stretches)
        {
            if (stretch.Start > utc) break;
            var stop = stretch.End is { } end && end <= utc ? end : utc;
            processed += (stop - stretch.Start).TotalMinutes;
            if (stretch.End is null || stretch.End > utc) processing = true;
        }
        bool holding = running.HoldingFrom is { } from && from <= utc;
        double progress = holding ? 1 : running.DurationMinutes > 0 ? Math.Clamp(processed / running.DurationMinutes, 0, 1) : 1;
        string phase = "";
        double phaseElapsed = 0, phaseProgress = 0, start = 0;
        if (!holding)
            for (int i = 0; i < running.PhaseMinutes.Count; i++)
            {
                double end = start + running.PhaseMinutes[i];
                if (processed < end || i == running.PhaseMinutes.Count - 1)
                {
                    phase = definition.Phases[i].Id;
                    phaseElapsed = Math.Max(0, processed - start);
                    phaseProgress = running.PhaseMinutes[i] > 0 ? Math.Clamp(phaseElapsed / running.PhaseMinutes[i], 0, 1) : 1;
                    break;
                }
                start = end;
            }
        return new FormulaOperationStatus(definition.Id, !holding && processing, holding, elapsed, progress, phase,
            TimeSpan.FromMinutes(phaseElapsed), phaseProgress, material, running.Lot ?? "", running.Consumed, empty);
    }

    private static readonly IReadOnlyDictionary<string, double> NoAmounts = new Dictionary<string, double>(StringComparer.Ordinal);

    private int OperationOrder(string operation)
    {
        for (int i = 0; i < design.Operations.Count; i++) if (design.Operations[i].Id == operation) return i;
        return int.MaxValue;
    }

    /// <summary>A buffer's level at an instant: a recorded segment, else the open segment of the live buffer.</summary>
    internal double BufferLevelAt(string buffer, DateTimeOffset utc)
    {
        if (!buffers.TryGetValue(buffer, out var runtime)) return 0;
        if (bufferHistory.TryGetValue(buffer, out var list))
        {
            int index = LastAtOrBefore(list, utc, s => s.Start);
            if (index >= 0 && utc < list[index].End) return list[index].At(utc);
        }
        var state = runtime.State;
        if (utc >= state.SegmentStart) return state.SegmentFrom + state.SegmentRate * (utc - state.SegmentStart).TotalHours;
        // Before the timeline's first segment (a resumed run's retained history begins later): the first level known.
        return list is { Count: > 0 } ? list[0].From : state.SegmentFrom;
    }

    /// <summary>The asset's failure status at an instant: the failure active then, and the warning fraction (recorded ramps and story ramps).</summary>
    internal FormulaFailureStatus FailureAt(string asset, string? failure, DateTimeOffset utc)
    {
        if (!assets.TryGetValue(asset, out var runtime)) return new(false, "", 0);
        string active = "";
        if (failureSpans.TryGetValue(asset, out var spans))
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                var span = spans[i];
                if (span.Failed <= utc && (span.Repaired is null || span.Repaired > utc)) { active = span.Failure; break; }
            }
        double warning = failure is not null ? WarningAt(runtime, failure, utc)
            : runtime.Failures.Count == 0 ? 0 : runtime.Failures.Max(f => WarningAt(runtime, f.Definition.Id, utc));
        return new(active.Length > 0, active, warning);
    }

    private double WarningAt(AssetRuntime asset, string failure, DateTimeOffset utc)
    {
        double recorded = 0;
        bool found = false;
        if (warningHistory.TryGetValue(failure, out var list))
        {
            int index = LastAtOrBefore(list, utc, s => s.Start);
            if (index >= 0 && utc < list[index].End) { recorded = list[index].At(utc); found = true; }
        }
        if (!found && failureModes.TryGetValue(failure, out var mode) && mode.LeadHours > 0 && utc >= mode.WarningSince)
        {
            // The open ramp: the asset has kept its state since the ramp opened.
            if (mode.Active || !asset.IsRunning || asset.RunningSince is not { } since) recorded = mode.WarningFrom;
            else recorded = Math.Clamp(1 - (mode.Remaining - (utc - since).TotalHours) / mode.LeadHours, 0, 1);
        }
        return Math.Max(recorded, StoryWarning(failure, utc));
    }

    /// <summary>The asset's work order status at an instant (see FormulaWorkOrderStatus).</summary>
    internal FormulaWorkOrderStatus WorkOrderAt(string asset, DateTimeOffset utc)
    {
        if (!workSpans.TryGetValue(asset, out var spans)) return new(false, false, false);
        int index = LastAtOrBefore(spans, utc, w => w.Active);
        if (index < 0) return new(false, false, false);
        var span = spans[index];
        if (span.Completed is null || span.Completed > utc) return new(true, span.Started is { } started && started <= utc, false);
        // Completed: true until the next out-of-service episode begins (a failure, or preventive work).
        if (failureSpans.TryGetValue(asset, out var failuresOfAsset) && failuresOfAsset.Any(f => f.Failed > span.Completed && f.Failed <= utc))
            return new(false, false, false);
        return new(false, true, true);
    }

    /// <summary>A row's column as of an instant (null when the row did not exist then or the column is empty).</summary>
    internal FormulaValue? RowValueAt(string table, string key, string column, DateTimeOffset utc)
    {
        if (!tables.TryGetValue(table, out var history) || !history.Rows.TryGetValue(key, out var versions)) return null;
        int index = LastAtOrBefore(versions, utc, v => v.At);
        if (index < 0) return null;
        return ToFormulaValue(versions[index].Columns.GetValueOrDefault(column));
    }

    /// <summary>A column of the table's most recently inserted row as of an instant.</summary>
    internal FormulaValue? LatestValueAt(string table, string column, DateTimeOffset utc)
    {
        if (!tables.TryGetValue(table, out var history)) return null;
        int index = LastAtOrBefore(history.Inserts, utc, i => i.At);
        return index < 0 ? null : RowValueAt(table, history.Inserts[index].Key, column, utc);
    }

    /// <summary>A row value as a formula value; null for an empty column.</summary>
    internal static FormulaValue? ToFormulaValue(object? value) => value switch
    {
        string text => FormulaValue.Of(text),
        bool flag => FormulaValue.Of(flag),
        DateTimeOffset time => FormulaValue.Of(time),
        double or float or int or long or decimal => FormulaValue.Of(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => null
    };

    /// <summary>A formula value as a row key (text as is, numbers as whole numbers).</summary>
    internal static string? KeyText(FormulaValue? value) => value switch
    {
        { Kind: FormulaValueKind.Text } v => v.Text,
        { Kind: FormulaValueKind.Number } v when double.IsFinite(v.Number) => ((long)Math.Round(v.Number, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    // ---------------- snapshots ----------------

    /// <summary>The part of the timeline a snapshot at <paramref name="at"/> keeps (see HistoryRetention).</summary>
    private TimelineDto CaptureTimeline(DateTimeOffset at)
    {
        var from = at - HistoryRetention;
        static List<T> Tail<T>(List<T> list, Func<T, bool> keep, Func<T, DateTimeOffset> time, DateTimeOffset from)
        {
            // Everything from the retention start, plus the entry in force at it.
            int first = list.FindIndex(e => time(e) >= from || keep(e));
            if (first < 0) return list.Count > 0 ? [list[^1]] : [];
            return list.Skip(Math.Max(0, first - 1)).ToList();
        }
        var dto = new TimelineDto
        {
            States = stateMarks.ToDictionary(p => p.Key, p => Tail(p.Value, _ => false, m => m.At, from), StringComparer.Ordinal),
            Episodes = episodes.ToDictionary(p => p.Key, p =>
            {
                // Open and recent episodes, and the last finished one (op.done reads it).
                var lastFinished = p.Value.Where(e => e.End is not null).MaxBy(e => e.End);
                return p.Value.Where(e => e.End is null || e.End >= from || e == lastFinished).ToList();
            }, StringComparer.Ordinal),
            // Buffer segments are the bulk of the timeline: kept as [start, end, from, to], times in seconds from the snapshot instant (event times are whole seconds).
            Buffers = bufferHistory.ToDictionary(p => p.Key, p => p.Value.Where(s => s.End >= from)
                .Select(s => new[] { (s.Start - at).TotalSeconds, (s.End - at).TotalSeconds, s.From, s.To }).ToList(), StringComparer.Ordinal),
            Warnings = warningHistory.ToDictionary(p => p.Key, p => p.Value.Where(s => s.End >= from).ToList(), StringComparer.Ordinal),
            Failures = failureSpans.ToDictionary(p => p.Key, p => p.Value.Where(s => s.Repaired is null || s.Repaired >= from || s == p.Value[^1]).ToList(), StringComparer.Ordinal),
            Work = workSpans.ToDictionary(p => p.Key, p => p.Value.Where(s => s.Completed is null || s.Completed >= from || s == p.Value[^1]).ToList(), StringComparer.Ordinal),
            Tables = tables.Select(p => CaptureTable(p.Key, p.Value, from)).ToList()
        };
        return dto;
    }

    private void LoadTimeline(TimelineDto dto)
    {
        foreach (var (asset, marks) in dto.States) stateMarks[asset] = marks;
        foreach (var (asset, list) in dto.Episodes)
        {
            episodes[asset] = list;
            foreach (var episode in list.Where(e => e.End is null)) openEpisodes[episode.Operation] = episode;
        }
        foreach (var (buffer, list) in dto.Buffers)
            bufferHistory[buffer] = list.Select(s => new DesignBufferSegment(buffer, runStart.AddSeconds(s[0]), runStart.AddSeconds(s[1]), s[2], s[3])).ToList();
        foreach (var (failure, list) in dto.Warnings) warningHistory[failure] = list;
        foreach (var (asset, list) in dto.Failures) failureSpans[asset] = list;
        foreach (var (asset, list) in dto.Work) workSpans[asset] = list;
        foreach (var table in dto.Tables)
        {
            var types = TableColumns(table.Table).Columns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            var columns = table.Columns;
            var history = new TableHistory { Inserts = table.Inserts };
            var kept = new Dictionary<string, List<RowVersion>>(StringComparer.Ordinal);
            foreach (var row in table.Rows)
            {
                // A row with no versions (version 3 snapshots) is kept by key only.
                if (row.Versions.Count == 0) continue;
                kept[row.Key] = row.Versions.Select(v => new RowVersion
                {
                    At = v.At,
                    Columns = columns.Select((c, i) => (Column: c, Value: v.Values[i] is System.Text.Json.JsonElement json ? FromJson(json, types.GetValueOrDefault(c)) : v.Values[i]))
                        .Where(c => c.Value is not null).ToDictionary(c => c.Column, c => c.Value, StringComparer.Ordinal)
                }).ToList();
            }
            // Version 4 lists every kept key in first-write order in Keys; version 3 listed every row in Rows.
            foreach (string key in table.Keys ?? table.Rows.Select(r => r.Key).ToList())
            {
                history.Order.Add(key);
                // A row kept by key only (see CaptureTable) has one empty version: it exists, its values are not needed.
                history.Rows[key] = kept.TryGetValue(key, out var versions) ? versions : [new RowVersion { At = DateTimeOffset.MinValue }];
            }
            tables[table.Table] = history;
        }
    }

    /// <summary>
    /// What a snapshot keeps of a table, by what can still read it after the snapshot:
    ///   full   tables that update rules change (row.* reads any row) or that formulas read
    ///          with lookup(): every row's key; for rows changed in the window (or the latest
    ///          inserted) all their values and the window's versions; for older rows only the
    ///          current values of the columns a formula can read (the update rules' row.*
    ///          columns and the lookup()/latest() columns), or the key alone when no formula
    ///          reads any column of the table;
    ///   keys   other tables that insert rules write: every key (a duplicate insert must be
    ///          reported after a resume too), values only for rows changed in the window;
    ///   window every other table: rows changed in the window and the latest inserted row.
    /// Keys are listed once per table in first-write order (an update whose key reads row.*
    /// visits rows in that order). So a snapshot grows by one key per rule-written row, not
    /// by the rows' values (snapshot version 4; version 3 kept every value of full tables:
    /// 6.55 MB for a steel plant 89 days old, now 3.69 MB).
    /// </summary>
    private TableDto CaptureTable(string name, TableHistory history, DateTimeOffset from)
    {
        retention ??= ComputeRetention();
        var inserts = history.Inserts.FindLastIndex(i => i.At < from) is var before and >= 0 ? history.Inserts.Skip(before).ToList() : history.Inserts.ToList();
        var latestKeys = inserts.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var kind = retention.GetValueOrDefault(name, TableRetention.Window);
        var readable = readableColumns!.GetValueOrDefault(name) ?? [];
        var keys = new List<string>();
        var rows = new List<RowDto>();
        // Values are kept as arrays in the order of the table's columns, so column names are written once per table.
        var columns = TableColumns(name).Columns.Select(c => c.Name).ToList();
        foreach (string key in history.Order)
        {
            var versions = history.Rows[key];
            bool recent = versions[^1].At >= from || latestKeys.Contains(key);
            if (!recent && kind == TableRetention.Window) continue;
            keys.Add(key);
            if (recent)
            {
                var window = versions.Skip(Math.Max(0, versions.FindLastIndex(v => v.At < from)));
                rows.Add(new RowDto { Key = key, Versions = window.Select(v => new VersionDto { At = v.At, Values = columns.Select(c => v.Columns.GetValueOrDefault(c)).ToList() }).ToList() });
            }
            else if (kind == TableRetention.Full && readable.Count > 0)
            {
                // Only the readable columns of the row's current values: nothing else can read an old row.
                var current = versions[^1];
                rows.Add(new RowDto { Key = key, Versions = [new VersionDto { At = current.At, Values = columns.Select(c => readable.Contains(c) ? current.Columns.GetValueOrDefault(c) : null).ToList() }] });
            }
        }
        return new TableDto { Table = name, Columns = columns, Inserts = inserts, Keys = keys, Rows = rows };
    }

    private enum TableRetention { Window, Keys, Full }

    private Dictionary<string, TableRetention>? retention;
    private Dictionary<string, HashSet<string>>? readableColumns;

    private Dictionary<string, TableRetention> ComputeRetention()
    {
        var result = new Dictionary<string, TableRetention>(StringComparer.Ordinal);
        foreach (var rule in design.Rules.Where(r => r.Action == RuleAction.Insert)) result[rule.Table] = TableRetention.Keys;
        foreach (var rule in design.Rules.Where(r => r.Action == RuleAction.Update)) result[rule.Table] = TableRetention.Full;
        foreach (var table in formulas.ByPath.Values.SelectMany(f => f.LookupTables)) result[table] = TableRetention.Full;
        readableColumns = ComputeReadableColumns();
        return result;
    }

    /// <summary>
    /// Per table, the columns any formula can read from a row other than the one it is
    /// writing: row.* in an update rule of that table (key, when and set) and every
    /// lookup()/latest() column.
    /// </summary>
    private Dictionary<string, HashSet<string>> ComputeReadableColumns()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        HashSet<string> Of(string table) => result.TryGetValue(table, out var set) ? set : result[table] = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in design.Rules.Where(r => r.Action == RuleAction.Update))
        {
            var ruleFormulas = new List<FormulaText> { rule.Key };
            if (rule.When is { } when) ruleFormulas.Add(when);
            ruleFormulas.AddRange(rule.Set.Values);
            foreach (var formula in ruleFormulas) Of(rule.Table).UnionWith(formulas.Get(formula).RowColumns);
        }
        foreach (var read in formulas.ByPath.Values.SelectMany(f => f.TableColumnReads)) Of(read.Table).Add(read.Column);
        return result;
    }

    /// <summary>A snapshot row value back in its column's type (JSON keeps text, numbers, true/false and timestamps as text).</summary>
    private static object? FromJson(System.Text.Json.JsonElement value, ColumnType type) => value.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Null => null,
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Number => type == ColumnType.Integer ? value.GetInt64() : value.GetDouble(),
        System.Text.Json.JsonValueKind.String when type == ColumnType.Timestamp => value.GetDateTimeOffset(),
        System.Text.Json.JsonValueKind.String => value.GetString(),
        _ => null
    };

    internal sealed class TimelineDto
    {
        public Dictionary<string, List<StateMark>> States { get; set; } = [];
        public Dictionary<string, List<OperationEpisode>> Episodes { get; set; } = [];
        public Dictionary<string, List<double[]>> Buffers { get; set; } = [];
        public Dictionary<string, List<DesignWarningSegment>> Warnings { get; set; } = [];
        public Dictionary<string, List<FailureSpan>> Failures { get; set; } = [];
        public Dictionary<string, List<WorkSpan>> Work { get; set; } = [];
        public List<TableDto> Tables { get; set; } = [];
    }

    internal sealed class TableDto
    {
        public string Table { get; set; } = "";
        public List<string> Columns { get; set; } = [];
        public List<InsertMark> Inserts { get; set; } = [];
        /// <summary>Every kept key in first-write order (version 4; null in version 3, where Rows held every row).</summary>
        public List<string>? Keys { get; set; }
        /// <summary>Rows kept with values (see CaptureTable).</summary>
        public List<RowDto> Rows { get; set; } = [];
    }

    internal sealed class RowDto
    {
        public string Key { get; set; } = "";
        public List<VersionDto> Versions { get; set; } = [];
    }

    internal sealed class VersionDto
    {
        public DateTimeOffset At { get; set; }
        /// <summary>The row's values in the order of <see cref="TableDto.Columns"/>; written as plain JSON values and typed back from the table's columns.</summary>
        public List<object?> Values { get; set; } = [];
    }
}

/// <summary>An asset entered <see cref="State"/> at <see cref="At"/>.</summary>
internal sealed class StateMark
{
    public DateTimeOffset At { get; set; }
    public string State { get; set; } = "";
}

/// <summary>A processing stretch of a batch (End null while it processes).</summary>
internal sealed class EpisodeStretch
{
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset? End { get; set; }
}

/// <summary>A continuous run's output lot from <see cref="At"/> on (null between lots).</summary>
internal sealed class EpisodeLot
{
    public DateTimeOffset At { get; set; }
    public string? Lot { get; set; }
}

/// <summary>
/// One batch, cycle or continuous run as op.* sees it over time: when it started and
/// ended, its planned duration and phase shape, the stretches it actually processed in
/// (a pause stretches it), when it began holding finished outputs, and its lots and amounts.
/// </summary>
internal sealed class OperationEpisode
{
    public string Operation { get; set; } = "";
    public string Asset { get; set; } = "";
    public int Number { get; set; }
    public bool Continuous { get; set; }
    public DateTimeOffset Start { get; set; }
    public DateTimeOffset? End { get; set; }
    public DateTimeOffset? HoldingFrom { get; set; }
    public double DurationMinutes { get; set; }
    public List<double> PhaseMinutes { get; set; } = [];
    public List<EpisodeStretch> Stretches { get; set; } = [];
    public List<EpisodeLot> Lots { get; set; } = [];
    public string? Lot { get; set; }
    public Dictionary<string, double> Consumed { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, double>? Produced { get; set; }
}

/// <summary>A failure from when it happened until its repair (null while unrepaired).</summary>
internal sealed class FailureSpan
{
    public string Failure { get; set; } = "";
    public DateTimeOffset Failed { get; set; }
    public DateTimeOffset? Repaired { get; set; }
}

/// <summary>A work order of an asset's out-of-service episode: when it became the asset's order, started and completed.</summary>
internal sealed class WorkSpan
{
    public string WorkOrder { get; set; } = "";
    public DateTimeOffset Active { get; set; }
    public DateTimeOffset? Started { get; set; }
    public DateTimeOffset? Completed { get; set; }
}

/// <summary>A row's values from <see cref="At"/> on (the whole row after the change).</summary>
internal sealed class RowVersion
{
    public DateTimeOffset At { get; set; }
    public Dictionary<string, object?> Columns { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A row was inserted at <see cref="At"/> (latest() reads the last insert).</summary>
internal sealed class InsertMark
{
    public DateTimeOffset At { get; set; }
    public string Key { get; set; } = "";
}

/// <summary>Every row of one table with its versions, and the inserts in order.</summary>
internal sealed class TableHistory
{
    public Dictionary<string, List<RowVersion>> Rows { get; } = new(StringComparer.Ordinal);
    /// <summary>Row keys in the order they were first written (update rules that read row.* visit rows in this order).</summary>
    public List<string> Order { get; } = [];
    public List<InsertMark> Inserts { get; set; } = [];
}
