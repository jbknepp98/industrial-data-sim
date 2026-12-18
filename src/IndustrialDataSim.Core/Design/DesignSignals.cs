using System.Globalization;
using IndustrialDataSim.Core.Formula;
using IndustrialDataSim.Core.Plant;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// A Historian tag of a 3.0 plant: its full name, the JSON value type of its samples
/// ("number", "boolean" or "string"; integer tags are numbers with whole values), unit,
/// sample period and range. The runtime publishes a tag only at its sample instants.
/// </summary>
public sealed record DesignTag(string Name, string ValueType, string Unit, TimeSpan Sample, string? Asset, double Minimum, double Maximum, string Description);

/// <summary>
/// Tag values of a run as a pure function of the instant: the same run gives the same
/// value for a tag and instant whatever was asked before, so a host can sample any
/// window in any order and a resumed plant publishes exactly what a straight run would.
/// </summary>
public interface ISignalSource
{
    /// <summary>Every tag, in design order.</summary>
    IReadOnlyList<DesignTag> Tags { get; }

    /// <summary>
    /// The tag's value at an instant: a double, a bool or a string; null when the instant
    /// is not on the tag's sample grid, lies outside the run, or the formula failed then.
    /// </summary>
    object? ValueAt(DesignTag tag, DateTimeOffset utc);
}

/// <summary>One published sample: the value (clamped to the tag's range), whether the formula's value left the range, and the value before clamping.</summary>
public readonly record struct DesignSample(object? Value, bool OutOfRange, double Raw);

/// <summary>
/// The tags of a finished run (<see cref="ISignalSource"/>). Each value is the tag's
/// formula evaluated at the sample instant against the run's timeline (states,
/// operations, buffers, failures and warning ramps, work orders, rows), plus failure
/// symptoms, story effects on the tag and seeded noise, then converted to the tag's type
/// and clamped to its range (see <see cref="Sample"/> for whether it had to be).
///
/// Sample grid: a tag is sampled at whole multiples of its <c>sample</c> period since
/// 0001-01-01 UTC (so a 1h tag samples on the hour), from the plant start on.
/// Formulas with previous() or sumLast() are replayed along that grid (see
/// <see cref="ReplayBlock"/>), which keeps them pure functions of the instant.
/// One instance keeps caches (the last sample of each tag, replays), so it is not
/// thread-safe: give each thread its own (<c>new DesignSignals(run)</c>); all give the same values.
/// </summary>
public sealed class DesignSignals : ISignalSource
{
    /// <summary>
    /// A formula with previous() or sumLast() is evaluated by replaying the tag's own grid
    /// from a fixed origin: the start of the UTC day before the instant's day (never before
    /// the plant start). So sumLast windows (at most 24 hours) are always complete, a
    /// previous() of a value is the previous sample, and a value held by
    /// previous(signal(...)) is held for at least a day before it falls back to its initial value.
    /// </summary>
    public static readonly TimeSpan ReplayBlock = TimeSpan.FromDays(1);

    private readonly DesignRun run;
    private readonly SignalEngine engine;
    private readonly Dictionary<string, DesignTag> byName;

    /// <summary>The tags of a run made by <see cref="DesignEngine.Run"/>.</summary>
    public DesignSignals(DesignRun run)
    {
        this.run = run;
        var timeline = run.Timeline ?? throw new ArgumentException("The run has no timeline; use a run made by DesignEngine.Run.", nameof(run));
        engine = new SignalEngine(timeline, run.Design, (code, path, utc, message) =>
        {
            if (reported.Add(path)) issues.Add(new DesignRuntimeIssue(code, path, utc, message));
        });
        Tags = run.Design.Signals.Select(TagOf).ToList();
        byName = Tags.ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    private readonly List<DesignRuntimeIssue> issues = [];
    private readonly HashSet<string> reported = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public IReadOnlyList<DesignTag> Tags { get; }

    /// <summary>Signal formulas that failed at some instant (reported once per tag); those samples are not published.</summary>
    public IReadOnlyList<DesignRuntimeIssue> Issues => issues;

    /// <summary>A tag by name, or null.</summary>
    public DesignTag? Tag(string name) => byName.GetValueOrDefault(name);

    /// <inheritdoc/>
    public object? ValueAt(DesignTag tag, DateTimeOffset utc) => Sample(tag, utc)?.Value;

    /// <summary>The sample at an instant with its range check; null when there is none (see <see cref="ValueAt"/>).</summary>
    public DesignSample? Sample(DesignTag tag, DateTimeOffset utc)
    {
        if (utc < run.StartUtc || utc >= run.EndUtc || utc.UtcTicks % tag.Sample.Ticks != 0) return null;
        var sample = engine.Published(tag.Name, utc.UtcTicks);
        return sample.Failed ? null : new DesignSample(sample.Value, sample.OutOfRange, sample.Raw);
    }

    /// <summary>The time-weighted mean or integral of a number tag over the window ending at <paramref name="until"/> (exclusive); null without samples.</summary>
    public double? Window(string tag, TimeSpan window, DateTimeOffset until, bool integral) => engine.Window(tag, window, until.UtcTicks, integral);

    /// <summary>The first sample instant of a tag at or after <paramref name="utc"/>.</summary>
    public static DateTimeOffset FirstSampleAtOrAfter(DesignTag tag, DateTimeOffset utc)
    {
        long step = tag.Sample.Ticks;
        long ticks = (utc.UtcTicks + step - 1) / step * step;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }

    /// <summary>The tag a signal publishes (name, value type, unit, grid, asset, range, description); no run needed.</summary>
    public static DesignTag TagOf(DesignSignal signal) => new(signal.Tag,
        signal.Type switch { SignalType.Text => "string", SignalType.Boolean => "boolean", _ => "number" },
        signal.Unit, signal.Sample, signal.Asset, signal.Minimum, signal.Maximum, signal.Name);
}

/// <summary>One evaluated sample (Failed when the formula failed at that instant).</summary>
internal readonly record struct SignalSample(object? Value, bool OutOfRange, double Raw, bool Failed)
{
    public static SignalSample Failure { get; } = new(null, false, double.NaN, true);
}

/// <summary>
/// Evaluates tags against a timeline. Used by the engine while it runs (rules read
/// signal(), mean() and integral() over samples strictly before the current instant,
/// which are final) and by <see cref="DesignSignals"/> after it. Both give the same values.
/// </summary>
internal sealed class SignalEngine
{
    private const int MaximumDepth = 24;

    private readonly DesignSimulation timeline;
    private readonly PlantDesign design;
    private readonly Action<string, string, DateTimeOffset, string> report;
    private readonly Dictionary<string, TagRuntime> tags = new(StringComparer.Ordinal);
    private int depth;
    private readonly FormulaStateStore statelessStore = new();

    public SignalEngine(DesignSimulation timeline, PlantDesign design, Action<string, string, DateTimeOffset, string> report)
    {
        this.timeline = timeline;
        this.design = design;
        this.report = report;
        var formulas = design.Formulas!;
        foreach (var signal in design.Signals)
        {
            var symptoms = new List<(DesignFailure Failure, CompiledFormula Change)>();
            foreach (var failure in design.Failures)
                foreach (var symptom in failure.Symptoms.Where(s => s.Signal == signal.Tag))
                    symptoms.Add((failure, formulas.Get(symptom.Change)));
            var effects = new List<IStoryTagEffect>();
            foreach (var story in design.Stories)
                for (int i = 0; i < story.Events.Count; i++)
                {
                    var e = story.Events[i];
                    if (e.Target != signal.Tag || e.Kind is not (StoryEventKind.Shift or StoryEventKind.HiddenCause or StoryEventKind.RedHerring)) continue;
                    effects.Add(story.Recur is null ? new StoryEffect(e, design.AnchorUtc + e.At) : new RecurringStoryEffect(design, story.Id, i));
                }
            long step = signal.Sample.Ticks;
            tags[signal.Tag] = new TagRuntime(signal, formulas.Get(signal.Formula), symptoms, effects,
                (design.StartUtc.UtcTicks + step - 1) / step * step);
        }
    }

    /// <summary>The published sample of a tag at a grid instant at or after its first sample.</summary>
    public SignalSample Published(string name, long ticks)
    {
        var tag = tags[name];
        if (ticks < tag.FirstGrid) return SignalSample.Failure;
        // Tags read each other at the same instant (PUE reads the IT load and the chillers'
        // power), so the last sample of each tag is kept: a value is a pure function of the
        // instant, so a kept value is always the right one.
        if (tag.CachedTicks == ticks) return tag.Cached;
        if (depth >= MaximumDepth) return SignalSample.Failure;
        depth++;
        try
        {
            // A formula without previous() or sumLast() never touches its state store, so one empty store serves them all.
            var sample = tag.Formula.IsStateful ? Replayed(tag, ticks) : Compute(tag, ticks, statelessStore, null, 0);
            tag.CachedTicks = ticks;
            tag.Cached = sample;
            return sample;
        }
        finally { depth--; }
    }

    /// <summary>
    /// A tag's value at its last sample at or before an instant, as a formula value. Before
    /// the tag's first sample it is the first sample: a plant starts at anchor minus backfill,
    /// which is rarely on every tag's grid, so a 1-minute tag reading a 5-minute tag would
    /// otherwise fail for the first minutes of any plant built at an odd time (and a design
    /// that previews cleanly at one anchor would fail at another). The first sample is at most
    /// one sample period after the plant start and is itself a pure function of its instant,
    /// so every tag has a value from the plant start on, whatever the anchor. Only signal
    /// formulas call this; rules and checks read strictly earlier samples (<see cref="ReadBefore"/>).
    /// </summary>
    public FormulaValue ReadAtOrBefore(string name, long ticks)
    {
        var tag = tags[name];
        long grid = Math.Max(ticks / tag.Step * tag.Step, tag.FirstGrid);
        return AsFormula(Published(name, grid), name);
    }

    /// <summary>A tag's last sample strictly before an instant (null before its first sample).</summary>
    public FormulaValue? ReadBefore(string name, long ticks)
    {
        var tag = tags[name];
        long grid = (ticks - 1) / tag.Step * tag.Step;
        if (grid < tag.FirstGrid) return null;
        var value = AsFormula(Published(name, grid), name);
        return value.IsError ? null : value;
    }

    /// <summary>
    /// The time-weighted integral (unit times hours) or mean of a number tag over
    /// [until - window, until): each sample holds until the next one. Null without samples.
    /// </summary>
    public double? Window(string name, TimeSpan window, long untilTicks, bool integral)
    {
        var tag = tags[name];
        long from = untilTicks - window.Ticks;
        long grid = Math.Max(from / tag.Step * tag.Step, tag.FirstGrid);
        double sum = 0, hours = 0;
        for (; grid < untilTicks; grid += tag.Step)
        {
            long start = Math.Max(grid, from), stop = Math.Min(grid + tag.Step, untilTicks);
            if (stop <= start) continue;
            if (Published(name, grid) is not { Failed: false, Value: double value }) continue;
            double span = (stop - start) / (double)TimeSpan.TicksPerHour;
            sum += value * span;
            hours += span;
        }
        if (hours <= 0) return null;
        return integral ? sum : sum / hours;
    }

    private static FormulaValue AsFormula(SignalSample sample, string name) => sample switch
    {
        { Failed: true } => FormulaValue.Fail($"Signal {name} has no value at this instant."),
        { Value: double number } => FormulaValue.Of(number),
        { Value: bool flag } => FormulaValue.Of(flag),
        { Value: string text } => FormulaValue.Of(text),
        _ => FormulaValue.Fail($"Signal {name} has no value at this instant.")
    };

    /// <summary>A stateful tag: replay its grid from the origin of the instant's block (see DesignSignals.ReplayBlock).</summary>
    private SignalSample Replayed(TagRuntime tag, long ticks)
    {
        long blockTicks = DesignSignals.ReplayBlock.Ticks;
        long block = ticks / blockTicks * blockTicks;
        var replay = tag.Current?.Block == block ? tag.Current : tag.Previous?.Block == block ? tag.Previous : null;
        if (replay is null)
        {
            long origin = Math.Max((block - blockTicks + tag.Step - 1) / tag.Step * tag.Step, tag.FirstGrid);
            replay = new Replay(block, origin);
            tag.Previous = tag.Current;
            tag.Current = replay;
        }
        int index = (int)((ticks - replay.Origin) / tag.Step);
        while (replay.Values.Count <= index)
        {
            int next = replay.Values.Count;
            replay.Values.Add(Compute(tag, replay.Origin + next * tag.Step, replay.Store, replay, next));
        }
        return replay.Values[index];
    }

    /// <summary>Evaluates one sample: formula, symptoms, story effects, noise, type and range.</summary>
    private SignalSample Compute(TagRuntime tag, long ticks, FormulaStateStore store, Replay? replay, int index)
    {
        var utc = new DateTimeOffset(ticks, TimeSpan.Zero);
        var context = new SignalContext(this, timeline, design, tag, utc, store, replay, index);
        var result = tag.Formula.Evaluate(context);
        if (!result.Succeeded)
        {
            report(FormulaResult.RuntimeCode, tag.Formula.Path, utc,
                $"{result.ErrorMessage} The tag publishes no sample at such instants; add an else fallback or guard the formula.");
            return SignalSample.Failure;
        }
        var value = result.Value;
        var signal = tag.Signal;
        if (signal.Type == SignalType.Text) return new SignalSample(value.Text ?? "", false, double.NaN, false);
        if (signal.Type == SignalType.Boolean) return new SignalSample(value.Boolean, false, value.Boolean ? 1 : 0, false);
        double number = value.Number;
        foreach (var (failure, change) in tag.Symptoms)
        {
            // A symptom adds nothing while its failure's warning is 0.
            if (timeline.FailureAt(failure.Asset, failure.Id, utc).Warning <= 0) continue;
            var added = change.Evaluate(context);
            if (added.Succeeded) number += added.Value.Number;
            else report(FormulaResult.RuntimeCode, change.Path, utc, $"{added.ErrorMessage} The symptom adds nothing at such instants.");
        }
        foreach (var effect in tag.Effects) number += effect.OffsetAt(utc);
        if (signal.Noise is { Amount: > 0 } noise)
            number += noise.Kind == NoiseKind.Gaussian
                ? noise.Amount * PlantRandom.Noise(design.Seed, signal.Tag, ticks)
                : new PlantRandom(design.Seed, $"noise-uniform:{signal.Tag}:{ticks}").Uniform(-noise.Amount, noise.Amount);
        if (signal.Type == SignalType.Integer) number = Math.Round(number, MidpointRounding.AwayFromZero);
        double raw = number;
        bool outOfRange = number < signal.Minimum || number > signal.Maximum;
        number = Math.Clamp(number, signal.Minimum, signal.Maximum);
        return new SignalSample(Significant(number), outOfRange, raw, false);
    }

    /// <summary>Rounds to about seven significant digits, so published values carry no float noise.</summary>
    private static double Significant(double value)
    {
        if (value == 0 || !double.IsFinite(value)) return value;
        int digits = Math.Clamp(6 - (int)Math.Floor(Math.Log10(Math.Abs(value))), 0, 12);
        return Math.Round(value, digits, MidpointRounding.AwayFromZero);
    }

    /// <summary>A tag's formulas and replay state.</summary>
    private sealed class TagRuntime(DesignSignal signal, CompiledFormula formula, List<(DesignFailure, CompiledFormula)> symptoms, List<IStoryTagEffect> effects, long firstGrid)
    {
        public readonly DesignSignal Signal = signal;
        public readonly CompiledFormula Formula = formula;
        public readonly List<(DesignFailure Failure, CompiledFormula Change)> Symptoms = symptoms;
        public readonly List<IStoryTagEffect> Effects = effects;
        public readonly long FirstGrid = firstGrid;
        public readonly long Step = signal.Sample.Ticks;
        public Replay? Current, Previous;
        public long CachedTicks = long.MinValue;
        public SignalSample Cached;
    }

    /// <summary>One replay of a stateful tag's grid from <see cref="Origin"/>; answers instants of the day starting at <see cref="Block"/>.</summary>
    private sealed class Replay(long block, long origin)
    {
        public readonly long Block = block;
        public readonly long Origin = origin;
        public readonly FormulaStateStore Store = new();
        public readonly List<SignalSample> Values = [];
    }

    /// <summary>What a signal formula reads at its sample instant: the timeline at that instant.</summary>
    private sealed class SignalContext(SignalEngine engine, DesignSimulation timeline, PlantDesign design, TagRuntime tag, DateTimeOffset utc,
        FormulaStateStore store, Replay? replay, int index) : IFormulaContext
    {
        public ulong Seed => design.Seed;
        public DateTimeOffset Now => utc;
        public DateTimeOffset Start => design.StartUtc;
        public long RandomBucket => utc.UtcTicks;
        public string Instance => "";
        public FormulaStateStore State => store;

        public string AssetState(string asset) => timeline.StateAt(asset, utc)?.State.Id ?? "";
        public TimeSpan TimeInState(string asset) => timeline.StateAt(asset, utc) is { } state ? utc - state.Since : TimeSpan.Zero;
        public FormulaValue Signal(string name) => engine.ReadAtOrBefore(name, utc.UtcTicks);

        public FormulaValue? PreviousSignal(string name)
        {
            // The tag's own previous sample comes from its replay; another tag's from its own grid.
            if (name == tag.Signal.Tag && replay is not null)
                return index > 0 ? AsFormula(replay.Values[index - 1], name) is { IsError: false } own ? own : null : null;
            return engine.ReadBefore(name, utc.UtcTicks);
        }

        public double BufferLevel(string buffer) => timeline.BufferLevelAt(buffer, utc);
        public FormulaOperationStatus Operation(string asset) => timeline.OperationAt(asset, utc);
        public FormulaFailureStatus Failure(string asset, string? failure) => timeline.FailureAt(asset, failure, utc);
        public FormulaWorkOrderStatus WorkOrder(string asset) => timeline.WorkOrderAt(asset, utc);
        public FormulaStoryStatus Story(string story) => DesignSimulation.StoryStatus(design, story, utc);
        public FormulaValue EventField(string field, string? argument) => FormulaValue.Fail("No triggering event in a signal.");
        public FormulaValue Row(string column) => FormulaValue.Fail("No table row in a signal.");
        public FormulaValue? Lookup(string table, FormulaValue key, string column) =>
            DesignSimulation.KeyText(key) is { } text ? timeline.RowValueAt(table, text, column, utc) : null;
        public FormulaValue? Latest(string table, string column) => timeline.LatestValueAt(table, column, utc);
        public string NextId(string prefix) => "";
        public double? SignalMean(string name, TimeSpan window) => null;
        public double? SignalIntegral(string name, TimeSpan window) => null;
        public double? Aggregate(FormulaAggregate aggregate, string target, string? detail, TimeSpan window) => null;
    }
}

/// <summary>
/// A story event's direct effect on a tag (shift, hidden_cause, red_herring with the tag
/// as target), a pure function of time:
///   shift        adds <c>offset</c>, reached over <c>rampHours</c> (default 0), for
///                <c>hours</c> (default to the end of the history and look-ahead);
///   hidden_cause adds <c>offset</c>, reached over <c>rampHours</c> (or <c>rampDays</c>),
///                and keeps it (for <c>hours</c> when given; a recurring story must give it);
///   red_herring  adds <c>offset</c> (default 0) plus a swing of <c>amplitude</c> with a
///                period of <c>periodMinutes</c> (default 30) for <c>hours</c> (default 6),
///                easing in and out over the first and last tenth.
/// </summary>
internal sealed class StoryEffect(DesignStoryEvent storyEvent, DateTimeOffset start) : IStoryTagEffect
{
    private readonly double offset = Number(storyEvent, "offset", 0);
    private readonly double rampHours = Number(storyEvent, "rampHours", Number(storyEvent, "rampDays", 0) * 24);
    private readonly double hours = Number(storyEvent, "hours", storyEvent.Kind == StoryEventKind.RedHerring ? 6 : double.PositiveInfinity);
    private readonly double amplitude = Number(storyEvent, "amplitude", 0);
    private readonly double periodMinutes = Math.Max(1, Number(storyEvent, "periodMinutes", 30));

    internal static double Number(DesignStoryEvent storyEvent, string name, double fallback) =>
        storyEvent.Parameters.TryGetValue(name, out var value) && value is double number ? number : fallback;

    public double OffsetAt(DateTimeOffset utc)
    {
        double elapsed = (utc - start).TotalHours;
        if (elapsed < 0 || elapsed >= hours) return 0;
        if (storyEvent.Kind == StoryEventKind.RedHerring)
        {
            double edge = Math.Max(hours / 10, 1e-9);
            double envelope = Math.Min(1, Math.Min(elapsed / edge, (hours - elapsed) / edge));
            return envelope * (offset + amplitude * Math.Sin(2 * Math.PI * elapsed * 60 / periodMinutes));
        }
        double ramp = rampHours > 0 ? Math.Min(1, elapsed / rampHours) : 1;
        return offset * ramp;
    }
}

/// <summary>What a story event adds to a tag at an instant (a pure function of time).</summary>
internal interface IStoryTagEffect
{
    double OffsetAt(DateTimeOffset utc);
}

/// <summary>
/// A recurring story event's effect on a tag: the <see cref="StoryEffect"/> of the story's
/// latest occurrence at the instant, with that occurrence's start and drawn parameters.
/// An occurrence ends before the next one starts (the loader keeps the span below
/// <c>every</c>), so no earlier occurrence can still be acting. The last occurrence's
/// effect is kept, as samples are mostly read in time order.
/// </summary>
internal sealed class RecurringStoryEffect(PlantDesign design, string story, int eventIndex) : IStoryTagEffect
{
    private DesignStoryOccurrence? occurrence;
    private StoryEffect? effect;

    public double OffsetAt(DateTimeOffset utc)
    {
        if (DesignStorySchedule.For(design).Latest(story, utc) is not { } latest) return 0;
        if (!ReferenceEquals(latest, occurrence))
        {
            occurrence = latest;
            effect = new StoryEffect(latest.Events[eventIndex], latest.EventUtc(eventIndex));
        }
        return effect!.OffsetAt(utc);
    }
}

/// <summary>Formats sample values for summaries.</summary>
internal static class SampleText
{
    public static string Of(object? value) => value switch
    {
        null => "",
        double number => number.ToString("0.###", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        _ => value.ToString() ?? ""
    };
}
