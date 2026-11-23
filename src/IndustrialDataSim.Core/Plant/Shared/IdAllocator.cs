using System.Globalization;

namespace IndustrialDataSim.Core.Plant.Shared;

/// <summary>
/// Readable record keys with a prefix and a six-digit counter per prefix
/// (<c>WO-000001</c>, <c>DT-000002</c>). The counters are engine state: snapshots save
/// <see cref="Counters"/> and restore them, so keys continue without gaps or repeats.
/// Shared by the 2.0 and 3.0 engines.
/// </summary>
internal sealed class IdAllocator(string separator = "-")
{
    private Dictionary<string, int> counters = new(StringComparer.Ordinal);

    /// <summary>The last number used per prefix.</summary>
    public Dictionary<string, int> Counters
    {
        get => counters;
        set => counters = new Dictionary<string, int>(value, StringComparer.Ordinal);
    }

    /// <summary>Allocates the next key with this prefix.</summary>
    public string Next(string prefix)
    {
        counters[prefix] = counters.GetValueOrDefault(prefix) + 1;
        return prefix + separator + counters[prefix].ToString("000000", CultureInfo.InvariantCulture);
    }
}
