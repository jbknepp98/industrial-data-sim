namespace IndustrialDataSim.Core.Plant.Shared;

/// <summary>
/// The record changes of one engine run, in the order they happen. Each change gets
/// the next sequence number (1, 2, 3 ...); the sequence continues across a snapshot
/// (<see cref="Sequence"/> is saved and restored), so a resumed run numbers its
/// changes exactly as a straight run does. Shared by the 2.0 and 3.0 engines.
/// </summary>
internal sealed class ChangeLog
{
    private readonly List<PlantRecordChange> changes = [];

    /// <summary>The sequence number of the last change written (0 before the first).</summary>
    public long Sequence { get; set; }

    /// <summary>The changes written by this run, in sequence order.</summary>
    public List<PlantRecordChange> Changes => changes;

    /// <summary>Writes one insert or update of a table row at the simulated instant <paramref name="utc"/>.</summary>
    public PlantRecordChange Add(DateTimeOffset utc, string table, string key, string operation, Dictionary<string, object?> columns)
    {
        var change = new PlantRecordChange(++Sequence, utc, table, key, operation, columns);
        changes.Add(change);
        return change;
    }
}
