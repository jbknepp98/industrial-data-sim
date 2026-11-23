using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IndustrialDataSim.Core.Configuration;

namespace IndustrialDataSim.Core.Validation;

/// <summary>
/// The wording a <see cref="JsonReaders"/> instance uses. Codes are the public
/// contract of each loader, so every loader keeps its own prefix and messages.
/// </summary>
/// <param name="CodePrefix">Prefix of the reader's own error codes, for example "plant" gives "plant.invalid_integer".</param>
/// <param name="StringCodePrefix">Prefix for "required" and "string_required" when a text field is missing or not a string.</param>
/// <param name="CountAdvice">Sentence appended to a wrong-length array message, or empty.</param>
/// <param name="IdPattern">The pattern every id read by <see cref="JsonReaders.Id"/> must match.</param>
/// <param name="IdAdvice">How to write a valid id, shown when an id does not match.</param>
/// <param name="MaximumTextLength">Longest accepted text value.</param>
internal sealed record JsonReaderStyle(string CodePrefix, string StringCodePrefix, string CountAdvice, Regex IdPattern,
    string IdAdvice, int MaximumTextLength);

/// <summary>
/// Small typed JSON readers shared by the strict loaders (plant models and plant
/// designs). Each reader reports a precise JSON path and a correction, and never
/// echoes the caller's value. On failure a reader returns a harmless default (or
/// null) so the loader can continue and report every error in one pass; loaders
/// must check <see cref="ValidationErrors.ErrorCount"/> before building a model.
/// </summary>
internal sealed partial class JsonReaders(JsonReaderStyle style)
{
    public JsonReaderStyle Style { get; } = style;

    private string Code(string problem) => Style.CodePrefix + "." + problem;

    /// <summary>
    /// Reads an array of objects (or strings) with a length limit. A missing array
    /// is an error unless <paramref name="optional"/> and <paramref name="minimum"/> is 0.
    /// </summary>
    public List<T> List<T>(JsonElement parent, string name, string path, int minimum, int maximum, ValidationErrors errors,
        Func<JsonElement, string, T> read, bool optional = false)
    {
        var result = new List<T>();
        if (!parent.TryGetProperty(name, out var array))
        {
            if (!optional || minimum > 0) errors.Add(new(Code("required"), $"{path}.{name}", FormattableString.Invariant($"Supply {name} as an array of {minimum}–{maximum} items.")));
            return result;
        }
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() < minimum || array.GetArrayLength() > maximum)
        {
            errors.Add(new(Code("invalid_count"), $"{path}.{name}", FormattableString.Invariant($"Supply {name} as an array of {minimum}–{maximum} items.") + Style.CountAdvice));
            return result;
        }
        int index = 0;
        foreach (var item in array.EnumerateArray())
        {
            string itemPath = $"{path}.{name}[{index++}]";
            if (item.ValueKind != JsonValueKind.Object && item.ValueKind != JsonValueKind.String)
            {
                errors.Add(new(Code("object_required"), itemPath, "Expected an object."));
                continue;
            }
            result.Add(read(item, itemPath));
        }
        return result;
    }

    /// <summary>Reads a required string of 1 to <see cref="JsonReaderStyle.MaximumTextLength"/> characters.</summary>
    public string? Text(JsonElement item, string name, string path, ValidationErrors errors)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string? value = ReadString(item, name, path, errors);
        if (value is not null && (value.Length == 0 || value.Length > Style.MaximumTextLength))
        {
            errors.Add(new(Code("invalid_text"), $"{path}.{name}", FormattableString.Invariant($"Use 1–{Style.MaximumTextLength} characters.")));
            return null;
        }
        return value;
    }

    /// <summary>Reads a required id that matches the style's id pattern.</summary>
    public string? Id(JsonElement item, string name, string path, ValidationErrors errors)
    {
        string? value = Text(item, name, path, errors);
        if (value is not null && !Style.IdPattern.IsMatch(value))
        {
            errors.Add(new(Code("invalid_id"), $"{path}.{name}", Style.IdAdvice));
            return null;
        }
        return value;
    }

    /// <summary>Reads a required integer inside [minimum, maximum]; returns minimum on error.</summary>
    public int Integer(JsonElement item, string name, string path, int minimum, int maximum, ValidationErrors errors)
    {
        if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number >= minimum && number <= maximum)
            return number;
        errors.Add(new(Code("invalid_integer"), $"{path}.{name}", FormattableString.Invariant($"Supply an integer from {minimum} through {maximum}.")));
        return minimum;
    }

    /// <summary>Reads a required finite number inside [minimum, maximum]; returns minimum on error.</summary>
    public double Number(JsonElement item, string name, string path, double minimum, double maximum, ValidationErrors errors)
    {
        if (item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) &&
            double.IsFinite(number) && number >= minimum && number <= maximum)
            return number;
        errors.Add(new(Code("invalid_number"), $"{path}.{name}", FormattableString.Invariant($"Supply a number from {minimum} through {maximum}.")));
        return minimum;
    }

    /// <summary>Reads an object {minimum, maximum} whose bounds lie inside [minimum, maximum].</summary>
    public (double Low, double High) Range(JsonElement item, string name, string path, double minimum, double maximum, ValidationErrors errors)
    {
        if (!item.TryGetProperty(name, out var range) || range.ValueKind != JsonValueKind.Object)
        {
            errors.Add(new(Code("range_required"), $"{path}.{name}", "Supply an object with minimum and maximum."));
            return (minimum, minimum);
        }
        CheckProperties(range, ["minimum", "maximum"], $"{path}.{name}", errors);
        double low = Number(range, "minimum", $"{path}.{name}", minimum, maximum, errors), high = Number(range, "maximum", $"{path}.{name}", minimum, maximum, errors);
        if (low > high) errors.Add(new(Code("invalid_range"), $"{path}.{name}", "maximum must be at least minimum."));
        return (low, high);
    }

    /// <summary>Reads an ISO 8601 UTC time ending in Z.</summary>
    public DateTimeOffset? Utc(JsonElement item, string name, string path, ValidationErrors errors)
    {
        string? text = Text(item, name, path, errors);
        if (text is not null && text.EndsWith('Z') && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
            return value.ToUniversalTime();
        if (text is not null) errors.Add(new(Code("invalid_utc"), $"{path}.{name}", "Use an ISO 8601 UTC time ending in Z, for example 2026-11-20T00:00:00Z."));
        return null;
    }

    /// <summary>
    /// Reports a duplicate (case-insensitive) once per repeated value, at the list's path.
    /// Empty values are skipped: they were already reported by the reader that produced them.
    /// </summary>
    public void Unique(IEnumerable<string> values, string path, string what, ValidationErrors errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
            if (value.Length > 0 && !seen.Add(value))
                errors.Add(new(Code("duplicate_id"), path, $"Each {what} must be unique (case-insensitive)."));
    }

    /// <summary>Adds an error and returns an empty string, for use inside list readers.</summary>
    public static string Invalid(ValidationErrors errors, string path, string code, string message)
    {
        errors.Add(new(code, path, message));
        return "";
    }

    /// <summary>
    /// Rejects unknown and repeated properties. Unknown property names may contain
    /// sensitive content, so the containing object is reported and the allowed
    /// names are listed instead of the offending name.
    /// </summary>
    public void CheckProperties(JsonElement item, string[] allowed, string path, ValidationErrors errors)
    {
        if (Style.StringCodePrefix == "session")
        {
            // The plant model keeps the original session wording (a pure move).
            SessionDefinitionLoader.CheckProperties(item, allowed, path, errors);
            return;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool unknownReported = false;
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                if (unknownReported) continue;
                unknownReported = true;
                errors.Add(new(Code("unknown_property"), path,
                    $"This object contains an unsupported property. Remove it; the allowed properties are: {string.Join(", ", allowed)}."));
            }
            else if (!seen.Add(property.Name))
            {
                errors.Add(new(Code("duplicate_property"), path + "." + property.Name, "A property must occur only once."));
            }
        }
    }

    private string? ReadString(JsonElement item, string name, string path, ValidationErrors errors)
    {
        if (Style.StringCodePrefix == "session") return SessionDefinitionLoader.ReadString(item, name, path, errors);
        if (!item.TryGetProperty(name, out JsonElement value))
        {
            errors.Add(new(Style.StringCodePrefix + ".required", path + "." + name, "This field is required."));
            return null;
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            errors.Add(new(Style.StringCodePrefix + ".string_required", path + "." + name, "Expected a JSON string."));
            return null;
        }
        return value.GetString()!;
    }

    /// <summary>
    /// Parses a signed single-unit duration relative to an anchor, for example
    /// "-30h" or "+2h" (whole number followed by s, m, h or d). Returns null when invalid.
    /// </summary>
    public static TimeSpan? RelativeTime(string? text)
    {
        if (text is null || text.Length < 3 || text[0] is not ('-' or '+')) return null;
        var span = BackfillResolver.ParseDuration(text[1..]);
        return span is null ? null : text[0] == '-' ? -span.Value : span.Value;
    }

    /// <summary>
    /// Parses an unsigned compound duration such as "30s", "15m", "4h", "6d" or
    /// "6d4h30m": one or more whole-number parts, units in the order d, h, m, s,
    /// each used at most once. Returns null when invalid, zero, or longer than 3650 days.
    /// </summary>
    public static TimeSpan? Duration(string? text)
    {
        if (text is null || text.Length is 0 or > 24) return null;
        var match = CompoundDuration().Match(text);
        if (!match.Success) return null;
        long seconds = 0;
        (string Group, long Scale)[] parts = [("d", 86400), ("h", 3600), ("m", 60), ("s", 1)];
        foreach (var (group, scale) in parts)
        {
            if (!match.Groups[group].Success) continue;
            if (!long.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long amount)) return null;
            seconds += amount * scale;
        }
        return seconds is >= 1 and <= 3650L * 86400 ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>Parses a signed compound duration such as "-6d4h" or "+90m". Returns null when invalid.</summary>
    public static TimeSpan? SignedDuration(string? text)
    {
        if (text is null || text.Length < 3 || text[0] is not ('-' or '+')) return null;
        var span = Duration(text[1..]);
        return span is null ? null : text[0] == '-' ? -span.Value : span.Value;
    }

    [GeneratedRegex("^(?=\\d)(?:(?<d>\\d{1,4})d)?(?:(?<h>\\d{1,5})h)?(?:(?<m>\\d{1,6})m)?(?:(?<s>\\d{1,7})s)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CompoundDuration();
}
