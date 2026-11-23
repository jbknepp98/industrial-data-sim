namespace IndustrialDataSim.Core.Design;

// Core-table reference rows (DesignCoreTables). Written once, at the first instant of a
// run from the plant start, in a fixed order: assets, materials, people, skills,
// person_skills. Table names in the change log are the core names; the physical name
// adds the plant's prefix when the rows are stored (Phase 6). The other core tables
// are written as things happen: asset_states (DesignAssets.cs), downtime_events,
// work_orders and work_order_status (DesignMaintenance.cs); lots and lot_genealogy
// come with operations in Phase 4.
internal sealed partial class DesignSimulation
{
    private void WriteReferenceRows()
    {
        foreach (var asset in design.Assets)
        {
            var area = assets[asset.Id].Area;
            Record("assets", asset.Id, "insert", new()
            {
                ["asset_id"] = asset.Id, ["area_id"] = area.Id, ["area_name"] = area.Name, ["name"] = asset.Name,
                ["asset_type"] = asset.Type, ["parent_asset_id"] = asset.Parent
            });
        }
        foreach (var material in design.Materials)
            Record("materials", material.Id, "insert", new() { ["material_id"] = material.Id, ["name"] = material.Name, ["unit"] = material.Unit });
        foreach (var person in design.People.People)
            Record("people", person.Id, "insert", new() { ["person_id"] = person.Id, ["name"] = person.Name, ["role"] = person.Role, ["shift"] = person.Shift });
        foreach (var skill in design.People.Skills)
            Record("skills", skill.Id, "insert", new() { ["skill_id"] = skill.Id, ["name"] = skill.Name });
        foreach (var person in design.People.People)
            foreach (var skill in person.Skills)
            {
                string key = person.Id + "_" + skill;
                Record("person_skills", key, "insert", new() { ["person_skill_id"] = key, ["person_id"] = person.Id, ["skill_id"] = skill });
            }
    }
}
