using System.Text.Json.Serialization;

namespace IndustrialDataSim.Core.Validation;

/// <summary>
/// A machine-readable failure. Codes and paths are the contract; messages explain
/// the rule without echoing potentially sensitive caller-supplied values.
/// </summary>
public sealed record ValidationError(string Code, string Path, string Message)
{
    /// <summary>
    /// The 1-based column inside a text value (a formula) where the problem is, when
    /// the field is text that is itself parsed. Null for every other error, and then
    /// left out of serialized output so existing error shapes are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Column { get; init; }
}
