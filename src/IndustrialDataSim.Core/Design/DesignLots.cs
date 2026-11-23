using IndustrialDataSim.Core.Plant.Shared;

namespace IndustrialDataSim.Core.Design;

// Lots and genealogy.
//
// An operation with a lotPrefix makes lots of its first produced material: one per batch
// or cycle, and for a continuous operation one per lotSize (or per run without lotSize;
// a run that stops closes its lot early). Lot ids are the prefix plus a six-digit
// sequence per prefix (H000123). A lot's parents are the lots it consumed from its
// buffered inputs, first in, first out, with the quantity taken from each.
//
// An operation without a lotPrefix passes its main input's lots through: what it makes
// carries the lots of its first buffered input in proportion (a ladle furnace keeps the
// heat number; a reheat furnace and the mills keep the slab id). So genealogy reads
// coil -> slab -> heat although the material changes on the way.
//
// Rows: a lot's core `lots` row is inserted when the lot is complete (status complete,
// created_utc its start), then one `lot_genealogy` row per parent, then the
// lot.created occurrence for rules and quality checks.
internal sealed partial class DesignSimulation
{
    private readonly IdAllocator lotIds = new("");
    private readonly List<DesignLotRecord> lotRecords = [];

    /// <summary>Opens a continuous operation's next lot window: a lot (allocated at its first material) with a drawn size.</summary>
    private void OpenLotWindow(OperationRuntime operation)
    {
        var state = operation.State;
        state.Lot = null;
        EpisodeLot(operation);
        state.LotStart = now;
        state.LotQuantity = 0;
        state.LotParents = [];
        state.LotTarget = null;
        if (operation.Definition.LotPrefix is null || operation.Definition.LotSize is not { } size) return;
        // Keyed by the lot's number, so a lot's size never depends on when it started.
        double target = EvaluateNumber(operation, size, state.LotCount + 1, 0);
        state.LotTarget = target > 0 ? target : null;
    }

    /// <summary>Completes a continuous operation's open lot (if it holds any material).</summary>
    private void CloseLotWindow(OperationRuntime operation)
    {
        var state = operation.State;
        if (state.Lot is { } lot && state.LotQuantity > 0) CompleteLot(operation, lot, state.LotQuantity, state.LotStart ?? state.Started);
        state.Lot = null;
        EpisodeLot(operation);
        state.LotQuantity = 0;
        state.LotParents = [];
        state.LotTarget = null;
        state.LotStart = null;
    }

    /// <summary>Writes a complete lot's row and genealogy, records it and emits lot.created.</summary>
    private void CompleteLot(OperationRuntime operation, string lot, double quantity, DateTimeOffset start)
    {
        var state = operation.State;
        var definition = operation.Definition;
        string material = definition.Produces[0].Material;
        string unit = design.Materials.First(m => m.Id == material).Unit;
        state.LotCount++;
        Record("lots", lot, "insert", new()
        {
            ["lot_id"] = lot, ["material_id"] = material, ["operation_id"] = definition.Id, ["asset_id"] = operation.Asset.Definition.Id,
            ["quantity"] = Math.Round(quantity, 3), ["unit"] = unit, ["created_utc"] = start, ["completed_utc"] = now, ["status"] = "complete"
        });
        var parents = state.LotParents.Where(p => p.Lot is not null).Select(p => new DesignLotParent(p.Lot!, p.Quantity)).ToList();
        foreach (var parent in parents)
        {
            string key = parent.Lot + ">" + lot;
            Record("lot_genealogy", key, "insert", new()
            {
                ["genealogy_id"] = key, ["parent_lot_id"] = parent.Lot, ["child_lot_id"] = lot, ["quantity"] = Math.Round(parent.Quantity, 3), ["linked_utc"] = now
            });
        }
        lotRecords.Add(new DesignLotRecord(lot, material, definition.Id, operation.Asset.Definition.Id, quantity, start, now, parents, state.Order));
        Emit("lot.created", material, null, new()
        {
            ["lot"] = lot, ["parentLot"] = parents.Count == 0 ? "" : parents.MaxBy(p => p.Quantity)!.Lot, ["material"] = material,
            ["asset"] = operation.Asset.Definition.Id, ["operation"] = definition.Id, ["quantity"] = quantity, ["sequence"] = (long)state.LotCount,
            ["duration"] = now - start, ["order"] = state.Order ?? ""
        });
    }
}
