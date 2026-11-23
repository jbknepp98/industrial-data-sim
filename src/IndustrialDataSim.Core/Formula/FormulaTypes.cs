using System.Globalization;
using IndustrialDataSim.Core.Design;
using IndustrialDataSim.Core.Validation;

namespace IndustrialDataSim.Core.Formula;

/// <summary>The value kinds of the formula language. A duration is a number whose unit is a time.</summary>
public enum FormulaKind { Number, Boolean, Text, Timestamp }

/// <summary>The size limits every formula must respect (checked at compile time) and the run-time step budget.</summary>
public static class FormulaLimits
{
    /// <summary>Longest formula text.</summary>
    public const int MaximumLength = 2000;
    /// <summary>Most syntax nodes in one formula.</summary>
    public const int MaximumNodes = 512;
    /// <summary>Deepest nesting of the syntax tree.</summary>
    public const int MaximumDepth = 24;
    /// <summary>Most function calls (including signal(), asset() and other references) in one formula.</summary>
    public const int MaximumCalls = 64;
    /// <summary>Most evaluation steps per evaluation (nodes plus items scanned by windowed functions).</summary>
    public const int MaximumSteps = 200_000;
    /// <summary>Longest window of <c>sumLast</c>, <c>mean</c> and <c>integral</c>.</summary>
    public static readonly TimeSpan MaximumWindow = TimeSpan.FromHours(24);
    /// <summary>Most samples <c>sumLast</c> keeps for one call; older samples are dropped first.</summary>
    public const int MaximumWindowSamples = 4096;
    /// <summary>Longest text a formula may produce.</summary>
    public const int MaximumTextLength = 1000;
}

/// <summary>
/// The static type of a formula or sub-expression. For numbers, <see cref="Unit"/> is
/// null for a plain number (a literal such as <c>150</c>), which takes the unit of
/// whatever it is combined with; otherwise it is the value's unit (possibly
/// <see cref="FormulaUnit.Cancelled"/>, a dimensionless result such as <c>t/t</c>).
/// <see cref="Choices"/> lists the values a text can have (an asset's states, an
/// operation's phases) so comparisons with an impossible literal are caught.
/// </summary>
public sealed record FormulaType(FormulaKind Kind, FormulaUnit? Unit = null, bool IsInteger = false, IReadOnlySet<string>? Choices = null, string? ChoicesName = null)
{
    /// <summary>A plain number.</summary>
    public static FormulaType Plain { get; } = new(FormulaKind.Number);
    /// <summary>A plain integer.</summary>
    public static FormulaType PlainInteger { get; } = new(FormulaKind.Number, null, true);
    /// <summary>True or false.</summary>
    public static FormulaType Boolean { get; } = new(FormulaKind.Boolean);
    /// <summary>Any text.</summary>
    public static FormulaType Text { get; } = new(FormulaKind.Text);
    /// <summary>A UTC instant.</summary>
    public static FormulaType Timestamp { get; } = new(FormulaKind.Timestamp);

    /// <summary>A number in <paramref name="unit"/>.</summary>
    public static FormulaType Number(FormulaUnit? unit, bool integer = false) => new(FormulaKind.Number, unit, integer);

    /// <summary>A text whose possible values are known.</summary>
    public static FormulaType TextOf(IEnumerable<string> choices, string name) => new(FormulaKind.Text, null, false, new HashSet<string>(choices, StringComparer.Ordinal), name);

    /// <summary>True for a number whose unit is a duration.</summary>
    public bool IsDuration => Kind == FormulaKind.Number && Unit is { IsTime: true };

    /// <summary>Plain-language description for messages: "a number in t", "a duration", "text".</summary>
    public string Explain() => Kind switch
    {
        FormulaKind.Boolean => "true or false",
        FormulaKind.Text => "text",
        FormulaKind.Timestamp => "a timestamp",
        _ when IsDuration => "a duration",
        _ when Unit is null => IsInteger ? "a plain integer" : "a plain number",
        _ => $"a number in {Unit.Explain()}"
    };
}

/// <summary>Kind of a run-time value; <see cref="Error"/> carries a run-time failure as a value.</summary>
public enum FormulaValueKind { Number, Boolean, Text, Timestamp, Error }

/// <summary>
/// A run-time value. Numbers are in the unit of the expression that produced them
/// (the binder inserts conversions); durations supplied by a context are seconds
/// (<see cref="Seconds"/>); timestamps are UTC ticks. Errors are values, so a failed
/// branch of a conditional that is not chosen does no harm.
/// </summary>
public readonly record struct FormulaValue(FormulaValueKind Kind, double Number, bool Boolean, string? Text, long Ticks)
{
    /// <summary>A number.</summary>
    public static FormulaValue Of(double number) => new(FormulaValueKind.Number, number, false, null, 0);
    /// <summary>True or false.</summary>
    public static FormulaValue Of(bool value) => new(FormulaValueKind.Boolean, 0, value, null, 0);
    /// <summary>A text.</summary>
    public static FormulaValue Of(string text) => new(FormulaValueKind.Text, 0, false, text, 0);
    /// <summary>A UTC timestamp.</summary>
    public static FormulaValue Of(DateTimeOffset time) => new(FormulaValueKind.Timestamp, 0, false, null, time.UtcTicks);
    /// <summary>A duration as a number of seconds (the unit contexts use for durations).</summary>
    public static FormulaValue Seconds(TimeSpan span) => Of(span.TotalSeconds);
    /// <summary>A run-time failure with a plain-language explanation.</summary>
    public static FormulaValue Fail(string message) => new(FormulaValueKind.Error, 0, false, message, 0);

    /// <summary>True for a run-time failure.</summary>
    public bool IsError => Kind == FormulaValueKind.Error;

    /// <summary>The timestamp of a timestamp value.</summary>
    public DateTimeOffset Timestamp => new(Ticks, TimeSpan.Zero);

    /// <inheritdoc/>
    public override string ToString() => Kind switch
    {
        FormulaValueKind.Number => Number.ToString("R", CultureInfo.InvariantCulture),
        FormulaValueKind.Boolean => Boolean ? "true" : "false",
        FormulaValueKind.Text => Text ?? "",
        FormulaValueKind.Timestamp => Timestamp.ToString("O", CultureInfo.InvariantCulture),
        _ => "error: " + Text
    };
}

/// <summary>
/// What a formula field needs: its kind, its unit (a plain number in the formula takes
/// this unit), whether it must be an integer, and for durations that a lone plain
/// number means minutes.
/// </summary>
/// <param name="Kind">Required kind; null accepts any kind (a key may be text or integer, set by the table).</param>
/// <param name="Unit">Required unit text, or null for no unit (then any number is kept in its own unit).</param>
/// <param name="Integer">The value must be an integer.</param>
/// <param name="Duration">The value is a duration; a plain number means minutes.</param>
/// <param name="Description">What the field is, for messages ("a transition condition").</param>
public sealed record FormulaExpectation(FormulaKind? Kind, string? Unit, bool Integer, bool Duration, string Description)
{
    /// <summary>A condition.</summary>
    public static FormulaExpectation Condition(string description) => new(FormulaKind.Boolean, null, false, false, description);
    /// <summary>A duration (plain numbers are minutes).</summary>
    public static FormulaExpectation DurationOf(string description) => new(FormulaKind.Number, "min", false, true, description);
    /// <summary>A number in a unit (or with no unit).</summary>
    public static FormulaExpectation NumberIn(string? unit, string description) => new(FormulaKind.Number, string.IsNullOrEmpty(unit) ? null : unit, false, false, description);

    /// <summary>The value a domain-table column needs.</summary>
    public static FormulaExpectation Column(ColumnType type, string? unit, string description) => type switch
    {
        ColumnType.Text => new(FormulaKind.Text, null, false, false, description),
        ColumnType.Boolean => new(FormulaKind.Boolean, null, false, false, description),
        ColumnType.Timestamp => new(FormulaKind.Timestamp, null, false, false, description),
        ColumnType.Integer => new(FormulaKind.Number, string.IsNullOrEmpty(unit) ? null : unit, true, false, description),
        _ => NumberIn(unit, description)
    };

    /// <summary>The value a tag needs.</summary>
    public static FormulaExpectation Signal(SignalType type, string? unit, string description) => type switch
    {
        SignalType.Text => new(FormulaKind.Text, null, false, false, description),
        SignalType.Boolean => new(FormulaKind.Boolean, null, false, false, description),
        SignalType.Integer => new(FormulaKind.Number, string.IsNullOrEmpty(unit) ? null : unit, true, false, description),
        _ => NumberIn(unit, description)
    };
}

/// <summary>
/// A compile-time problem in one formula: a stable code (<c>design.formula.syntax</c>,
/// <c>unknown_reference</c>, <c>type</c>, <c>unit</c>, <c>cycle</c>, <c>budget</c>), the
/// JSON path of the field, the 1-based column in the formula text and how to fix it.
/// </summary>
public sealed record FormulaDiagnostic(string Code, string Path, int Column, string Message)
{
    /// <summary>The diagnostic as a loader error; the message starts with the column.</summary>
    public ValidationError ToValidationError() =>
        new(Code, Path, FormattableString.Invariant($"Column {Column}: {Message}")) { Column = Column };
}

/// <summary>
/// The outcome of one evaluation: a value, or a run-time failure
/// (<c>design.formula.runtime</c>) the engine records once per formula while it holds
/// the last good value. Never an exception.
/// </summary>
public readonly record struct FormulaResult(FormulaValue Value, string? ErrorCode, string? ErrorMessage)
{
    /// <summary>The run-time failure code.</summary>
    public const string RuntimeCode = "design.formula.runtime";

    /// <summary>True when a value was produced.</summary>
    public bool Succeeded => ErrorCode is null;
}
