using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Validation;

namespace IndustrialDataSim.Core.Design;

/// <summary>
/// Design-specific readers layered on the shared <see cref="JsonReaders"/>:
/// formulas, enums, durations, optional fields and event patterns. Like the shared
/// readers, each reports its own error with a code and path and returns a
/// harmless default so loading continues and every error is reported at once.
/// </summary>
internal sealed partial class DesignReaders
{
    /// <summary>Longest formula text accepted (the formula compiler enforces the same limit).</summary>
    public const int MaximumFormulaLength = 2000;

    /// <summary>Longest event pattern text.</summary>
    public const int MaximumPatternLength = 120;

    private readonly ValidationErrors errors;

    public DesignReaders(ValidationErrors errors)
    {
        this.errors = errors;
        Short = new JsonReaders(new JsonReaderStyle("design", "design", "", GeneralId(),
            "Use 1–40 letters, digits, underscores or hyphens, starting with a letter, for example liquid_steel.", 200));
        Long = new JsonReaders(Short.Style with { MaximumTextLength = 1000 });
    }

    /// <summary>Readers for names and ids (text up to 200 characters).</summary>
    public JsonReaders Short { get; }

    /// <summary>Readers for descriptions, pitches and other prose (text up to 1000 characters).</summary>
    public JsonReaders Long { get; }

    public ValidationErrors Errors => errors;

    public void Add(string code, string path, string message) => errors.Add(new(code, path, message));

    public void Check(JsonElement item, string path, params string[] allowed) => Short.CheckProperties(item, allowed, path, errors);

    public static bool Has(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out _);

    /// <summary>Reads a required object, reporting <paramref name="code"/> with <paramref name="advice"/> when missing or not an object.</summary>
    public JsonElement? Object(JsonElement parent, string name, string path, string code, string advice)
    {
        if (parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object) return value;
        Add(code, $"{path}.{name}", advice);
        return null;
    }

    public string? Text(JsonElement item, string name, string path) => Short.Text(item, name, path, errors);

    public string? LongText(JsonElement item, string name, string path) => Long.Text(item, name, path, errors);

    public string? OptionalText(JsonElement item, string name, string path) => Has(item, name) ? Text(item, name, path) : null;

    public string? Id(JsonElement item, string name, string path) => Short.Id(item, name, path, errors);

    public int Integer(JsonElement item, string name, string path, int minimum, int maximum) => Short.Integer(item, name, path, minimum, maximum, errors);

    public double Number(JsonElement item, string name, string path, double minimum, double maximum) => Short.Number(item, name, path, minimum, maximum, errors);

    public List<T> List<T>(JsonElement parent, string name, string path, int minimum, int maximum, Func<JsonElement, string, T> read, bool optional = false) =>
        Short.List(parent, name, path, minimum, maximum, errors, read, optional);

    /// <summary>Reads an optional array of id strings (references are checked by the caller).</summary>
    public List<string> Strings(JsonElement parent, string name, string path, int minimum, int maximum, bool optional = false) =>
        List(parent, name, path, minimum, maximum, (item, itemPath) => item.ValueKind == JsonValueKind.String && item.GetString()!.Length is > 0 and <= 200
            ? item.GetString()! : JsonReaders.Invalid(errors, itemPath, "design.invalid_text", "Use a string of 1–200 characters."), optional);

    public void Unique(IEnumerable<string> values, string path, string what) => Short.Unique(values, path, what, errors);

    /// <summary>
    /// Reads a formula. A JSON string is kept as text; a JSON number is accepted as a
    /// constant formula (written back in invariant culture). Only presence and length
    /// are checked here; once the structure is valid the loader compiles the text and reports errors at <see cref="FormulaText.Path"/>.
    /// </summary>
    public FormulaText Formula(JsonElement item, string name, string path)
    {
        string fieldPath = $"{path}.{name}";
        if (!item.TryGetProperty(name, out var value))
        {
            Add("design.formula.required", fieldPath, "Supply a formula as text, for example \"normal(55m, 4m)\", or a number.");
            return new("", fieldPath);
        }
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double constant) && double.IsFinite(constant))
            return new(constant.ToString("R", CultureInfo.InvariantCulture), fieldPath);
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Trim().Length == 0)
        {
            Add("design.formula.invalid", fieldPath, "Use a non-empty formula string or a finite number.");
            return new("", fieldPath);
        }
        string text = value.GetString()!;
        if (text.Length > MaximumFormulaLength)
        {
            Add("design.formula.too_long", fieldPath, FormattableString.Invariant($"Keep a formula to {MaximumFormulaLength} characters or fewer; move repeated parts into a signal or KPI and reference it."));
            return new("", fieldPath);
        }
        return new(text, fieldPath);
    }

    public FormulaText? OptionalFormula(JsonElement item, string name, string path) => Has(item, name) ? Formula(item, name, path) : null;

    /// <summary>
    /// Reads an object whose property names are columns (or other names) and whose values are formulas.
    /// Property names are not echoed in errors; the path names the map.
    /// </summary>
    public Dictionary<string, FormulaText> FormulaMap(JsonElement item, string name, string path, int minimum, int maximum)
    {
        var result = new Dictionary<string, FormulaText>(StringComparer.Ordinal);
        string mapPath = $"{path}.{name}";
        if (!item.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object)
        {
            Add("design.object_required", mapPath, FormattableString.Invariant($"Supply {name} as an object of column name to formula ({minimum}–{maximum} entries)."));
            return result;
        }
        int count = map.EnumerateObject().Count();
        if (count < minimum || count > maximum)
        {
            Add("design.invalid_count", mapPath, FormattableString.Invariant($"Supply {minimum}–{maximum} entries in {name}."));
            return result;
        }
        foreach (var entry in map.EnumerateObject())
            if (!result.TryAdd(entry.Name, Formula(map, entry.Name, mapPath)))
                Add("design.duplicate_property", mapPath, "A column may be set only once.");
        return result;
    }

    /// <summary>
    /// Reads an enum written in lower snake case (for example "red_herring" for
    /// <c>RedHerring</c>). Reports <paramref name="code"/> listing the allowed values.
    /// </summary>
    public T Enum<T>(JsonElement item, string name, string path, string code) where T : struct, System.Enum
    {
        string? text = Text(item, name, path);
        if (text is null) return default;
        foreach (var value in System.Enum.GetValues<T>())
            if (SnakeCase(value.ToString()) == text) return value;
        Add(code, $"{path}.{name}", $"Use one of: {string.Join(", ", System.Enum.GetValues<T>().Select(v => SnakeCase(v.ToString())))}.");
        return default;
    }

    /// <summary>Converts a PascalCase enum name to the snake case the format uses.</summary>
    public static string SnakeCase(string name)
    {
        var builder = new StringBuilder();
        foreach (char c in name)
        {
            if (char.IsUpper(c) && builder.Length > 0) builder.Append('_');
            builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    /// <summary>Reads a duration such as "30s", "15m", "4h", "6d" or "1d12h" within [minimum, maximum].</summary>
    public TimeSpan Duration(JsonElement item, string name, string path, TimeSpan minimum, TimeSpan maximum, string code)
    {
        string? text = Text(item, name, path);
        if (text is null) return minimum;
        var span = JsonReaders.Duration(text);
        if (span is null || span < minimum || span > maximum)
        {
            Add(code, $"{path}.{name}", $"Use a duration from {Describe(minimum)} through {Describe(maximum)}, written as whole numbers with d, h, m or s, for example \"15m\" or \"1d12h\".");
            return minimum;
        }
        return span.Value;
    }

    /// <summary>Formats a duration in the format's own notation, for messages.</summary>
    public static string Describe(TimeSpan span)
    {
        if (span.Ticks % TimeSpan.TicksPerDay == 0) return FormattableString.Invariant($"{(long)span.TotalDays}d");
        if (span.Ticks % TimeSpan.TicksPerHour == 0) return FormattableString.Invariant($"{(long)span.TotalHours}h");
        if (span.Ticks % TimeSpan.TicksPerMinute == 0) return FormattableString.Invariant($"{(long)span.TotalMinutes}m");
        return FormattableString.Invariant($"{(long)span.TotalSeconds}s");
    }

    /// <summary>
    /// Parses an event pattern into its parts. Returns null and reports
    /// design.event.invalid_pattern when the text does not fit any family.
    /// References inside the pattern are checked later by <see cref="DesignParser"/>.
    /// </summary>
    public DesignEventPattern? EventPattern(JsonElement item, string name, string path)
    {
        string? text = Text(item, name, path);
        if (text is null) return null;
        string fieldPath = $"{path}.{name}";
        var match = text.Length <= MaximumPatternLength ? Pattern().Match(text) : Match.Empty;
        if (!match.Success)
        {
            Add("design.event.invalid_pattern", fieldPath,
                "Use an event pattern: operation.started:<operation>, operation.finished:<operation>, asset.state:<asset>:<state>, " +
                "failure.detected:<failure>, failure.repaired:<failure>, lot.created:<material>, demand:<demand>, " +
                "quality.result:<check>, story:<story>.<event> or timer:<duration>.");
            return null;
        }
        string kind = match.Groups["kind"].Value;
        string target = match.Groups["target"].Value;
        string? detail = match.Groups["detail"].Success ? match.Groups["detail"].Value : null;
        if (kind == "timer")
        {
            var every = JsonReaders.Duration(target);
            if (every is null || every < TimeSpan.FromMinutes(1) || every > TimeSpan.FromDays(30))
            {
                Add("design.event.invalid_pattern", fieldPath, "Use a timer period from 1m through 30d, for example timer:8h.");
                return null;
            }
            return new(text, kind, null, null, every);
        }
        bool needsDetail = kind is "asset.state" or "story";
        if (needsDetail != (detail is not null))
        {
            Add("design.event.invalid_pattern", fieldPath, needsDetail
                ? "This event needs two parts: asset.state:<asset>:<state> or story:<story>.<event>."
                : "This event names one id only, for example operation.finished:eaf_heat.");
            return null;
        }
        return new(text, kind, target, detail, null);
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,39}$", RegexOptions.CultureInvariant)] private static partial Regex GeneralId();

    // story uses "." between story and event; asset.state uses ":" between asset and state.
    [GeneratedRegex("^(?:(?<kind>operation\\.started|operation\\.finished|failure\\.detected|failure\\.repaired|lot\\.created|demand|quality\\.result):(?<target>[A-Za-z][A-Za-z0-9_-]{0,39})" +
        "|(?<kind>asset\\.state):(?<target>[A-Za-z][A-Za-z0-9_-]{0,39})(?::(?<detail>[A-Za-z][A-Za-z0-9_-]{0,39}))?" +
        "|(?<kind>story):(?<target>[A-Za-z][A-Za-z0-9_-]{0,39})(?:\\.(?<detail>[A-Za-z][A-Za-z0-9_-]{0,39}))?" +
        "|(?<kind>timer):(?<target>[0-9dhms]{2,24}))$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Pattern();
}
