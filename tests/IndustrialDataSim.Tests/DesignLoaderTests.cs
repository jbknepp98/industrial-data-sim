using System.Text.Json;
using System.Text.Json.Nodes;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Tests;

/// <summary>
/// The 3.0 plant-design loader (Phase 1): the steel fixture loads, and every check
/// reports a stable design.* code at the JSON path of the offending field.
/// Each negative case corrupts the steel fixture in one way.
/// </summary>
public class DesignLoaderTests
{
    private static readonly DateTimeOffset Anchor = DateTimeOffset.Parse("2026-11-23T18:00:00Z");
    private static readonly string SteelPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "designs", "steel-melt-cast-roll.json");

    private static JsonObject Steel() => JsonNode.Parse(File.ReadAllText(SteelPath))!.AsObject();

    private static DesignLoadResult Load(JsonObject design) => DesignLoader.Load(design.ToJsonString(), Anchor);

    private static JsonObject Asset(JsonObject design, string id) => design["assets"]!.AsArray().Select(a => a!.AsObject()).Single(a => (string?)a["id"] == id);

    private static int IndexOf(JsonObject design, string section, string field, string value) =>
        design[section]!.AsArray().Select((item, index) => (item, index)).Single(x => (string?)x.item![field] == value).index;

    [Fact]
    public void SteelFixtureLoadsWithNoErrors()
    {
        var result = Load(Steel());
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        var design = result.Design!;
        Assert.Equal("SteelWorks", design.Simulation);
        Assert.Equal("steelworks_", design.TablePrefix);
        Assert.Equal(3, design.Areas.Count);
        Assert.Equal(8, design.Assets.Count);
        Assert.Equal(7, design.Tables.Domain.Count);
        Assert.True(design.Signals.Count >= 20);
        Assert.Equal(TimeSpan.FromDays(30), design.Backfill);
        Assert.Equal(Anchor.AddDays(-30), design.StartUtc);
        Assert.Equal(TimeSpan.FromDays(-14) - TimeSpan.FromHours(6), design.Stories[0].Events.Single(e => e.Id == "first_failure").At);
        Assert.Equal(StoryEventKind.RedHerring, design.Stories[0].Events.Single(e => e.Id == "mold_wobble").Kind);
        Assert.Equal("$.operations[0].duration", design.Operations[0].Duration!.Path);
        // A JSON number is accepted as a constant formula.
        Assert.Equal("1", design.Operations.Single(o => o.Id == "cc_cast").Consumes[0].Quantity.Text);
    }

    [Fact]
    public void SameInputLoadsTheSameDesign()
    {
        string json = Steel().ToJsonString();
        Assert.Equal(JsonSerializer.Serialize(DesignLoader.Load(json, Anchor).Design), JsonSerializer.Serialize(DesignLoader.Load(json, Anchor).Design));
    }

    [Fact]
    public void FixtureHasNoBeverageConcepts()
    {
        string text = File.ReadAllText(SteelPath).ToLowerInvariant();
        foreach (var word in new[] { "sku", "case", "brix", "filler", "bottle", "beverage" })
            Assert.DoesNotContain(word, text);
    }

    [Fact]
    public void CoreTablesAreIndustryNeutralAndKeyedByTheirFirstColumn()
    {
        Assert.Equal(11, DesignCoreTables.All.Count);
        foreach (var table in DesignCoreTables.All)
        {
            Assert.Equal(table.Columns[0].Name, table.Key);
            Assert.All(table.Columns, c => Assert.DoesNotContain(c.Name, DesignCoreTables.StandardColumns));
            Assert.All(table.Columns, c => Assert.False(c.Name.Contains("sku") || c.Name.Contains("line") || c.Name.Contains("case"), c.Name));
        }
        Assert.Contains("lot_genealogy", DesignCoreTables.Names);
    }

    /// <summary>One corruption of the fixture, the expected code and the expected path.</summary>
    private static readonly Dictionary<string, (Action<JsonObject> Corrupt, string Code, string Path)> Cases = new()
    {
        ["wrong kind"] = (d => d["kind"] = "plant", "design.invalid_kind", "$.kind"),
        ["wrong version"] = (d => d["schemaVersion"] = 2, "design.unsupported_version", "$.schemaVersion"),
        ["unknown top-level field"] = (d => d["extra"] = 1, "design.unknown_property", "$"),
        ["bad simulation name"] = (d => d["simulation"] = "steel works", "design.invalid_simulation", "$.simulation"),
        ["negative seed"] = (d => d["seed"] = -1, "design.invalid_seed", "$.seed"),
        ["backfill too long"] = (d => d["backfill"] = "61d", "design.invalid_backfill", "$.backfill"),
        ["backfill too short"] = (d => d["backfill"] = "30m", "design.invalid_backfill", "$.backfill"),
        ["missing site"] = (d => d.Remove("site"), "design.site.required", "$.site"),
        ["bad time zone"] = (d => d["site"]!["timeZone"] = "Mars/Olympus", "design.site.invalid_time_zone", "$.site.timeZone"),
        ["redeclared built-in unit"] = (d => d["units"]!.AsArray().Add(new JsonObject { ["id"] = "kg", ["name"] = "kilo", ["dimension"] = "mass" }), "design.unit.builtin_redeclared", "$.units[1].id"),
        ["bad unit dimension"] = (d => d["units"]![0]!["dimension"] = "weight", "design.unit.invalid_dimension", "$.units[0].dimension"),
        ["material unknown unit"] = (d => d["materials"]![0]!["unit"] = "stone", "design.material.unknown_unit", "$.materials[0].unit"),
        ["duplicate material"] = (d => d["materials"]![1]!["id"] = "scrap", "design.duplicate_id", "$.materials"),
        ["bad area process"] = (d => d["areas"]![0]!["process"] = "bottling", "design.area.invalid_process", "$.areas[0].process"),
        ["area without assets"] = (d => d["areas"]!.AsArray().Add(new JsonObject { ["id"] = "ship", ["name"] = "Shipping", ["process"] = "service" }), "design.area.no_assets", "$.areas[3]"),
        ["asset unknown area"] = (d => d["assets"]![0]!["area"] = "nowhere", "design.asset.unknown_area", "$.assets[0].area"),
        ["asset lower-case id"] = (d => d["assets"]![0]!["id"] = "eaf1", "design.asset.invalid_id", "$.assets[0].id"),
        ["duplicate asset id"] = (d => d["assets"]![1]!["id"] = "EAF1", "design.duplicate_id", "$.assets"),
        ["bad state category"] = (d => d["assets"]![0]!["states"]![0]!["category"] = "broken", "design.asset.invalid_category", "$.assets[0].states[0].category"),
        ["no running state"] = (d => d["assets"]![0]!["states"]![0]!["category"] = "idle", "design.asset.no_running_state", "$.assets[0].states"),
        ["no down state"] = (d => d["assets"]![0]!["states"]![2]!["category"] = "offline", "design.asset.no_down_state", "$.assets[0].states"),
        ["unknown initial state"] = (d => d["assets"]![0]!["initialState"] = "hot", "design.asset.unknown_initial_state", "$.assets[0].initialState"),
        ["transition unknown state"] = (d => d["assets"]![0]!["transitions"]![0]!["to"] = "hot", "design.asset.unknown_state", "$.assets[0].transitions[0].to"),
        ["transition without trigger"] = (d => d["assets"]![0]!["transitions"]![0]!.AsObject().Remove("when"), "design.asset.transition_trigger_required", "$.assets[0].transitions[0]"),
        ["self transition"] = (d => d["assets"]![0]!["transitions"]![0]!["to"] = "melting", "design.asset.self_transition", "$.assets[0].transitions[0]"),
        ["unknown parent"] = (d => Asset(d, "TUN1")["parent"] = "CC9", "design.asset.unknown_parent", "$.assets[3].parent"),
        ["parent cycle"] = (d => Asset(d, "CC1")["parent"] = "TUN1", "design.asset.parent_cycle", "$.assets[2].parent"),
        ["bad attribute"] = (d => d["assets"]![0]!["attributes"]!["tapWeightT"] = new JsonArray(), "design.asset.invalid_attribute", "$.assets[0].attributes"),
        ["too many assets"] = (d => { var assets = d["assets"]!.AsArray(); while (assets.Count <= DesignLoader.MaximumAssets) assets.Add(assets[0]!.DeepClone()); }, "design.invalid_count", "$.assets"),
        ["buffer unknown material"] = (d => d["buffers"]![0]!["material"] = "ore", "design.buffer.unknown_material", "$.buffers[0].material"),
        ["buffer over capacity"] = (d => d["buffers"]![0]!["initial"] = 50000, "design.buffer.initial_over_capacity", "$.buffers[0].initial"),
        ["buffer unknown asset"] = (d => d["buffers"]![1]!["to"]![0] = "LF9", "design.buffer.unknown_asset", "$.buffers[1].to[0]"),
        ["buffer unconnected"] = (d => d["buffers"]!.AsArray().Add(new JsonObject { ["id"] = "spare", ["material"] = "coil", ["capacity"] = 10, ["initial"] = 0, ["from"] = new JsonArray(), ["to"] = new JsonArray() }), "design.buffer.unconnected", "$.buffers[6]"),
        ["buffer material mismatch"] = (d => d["buffers"]![3]!["from"]!.AsArray().Add("FM1"), "design.buffer.material_mismatch", "$.buffers[3].from[1]"),
        ["operation unknown asset"] = (d => d["operations"]![0]!["asset"] = "EAF9", "design.operation.unknown_asset", "$.operations[0].asset"),
        ["operation bad mode"] = (d => d["operations"]![0]!["mode"] = "magic", "design.operation.invalid_mode", "$.operations[0].mode"),
        ["operation unknown state"] = (d => d["operations"]![0]!["runsIn"]![0] = "boiling", "design.operation.unknown_state", "$.operations[0].runsIn[0]"),
        ["operation unknown material"] = (d => d["operations"]![0]!["consumes"]![1]!["material"] = "lime", "design.operation.unknown_material", "$.operations[0].consumes[1].material"),
        ["operation unknown buffer"] = (d => d["operations"]![0]!["produces"]![0]!["buffer"] = "bucket", "design.operation.unknown_buffer", "$.operations[0].produces[0].buffer"),
        ["operation buffer material"] = (d => d["operations"]![0]!["produces"]![0]!["buffer"] = "slab_yard", "design.operation.buffer_material_mismatch", "$.operations[0].produces[0].buffer"),
        ["operation buffer not connected"] = (d => d["operations"]![0]!["produces"]![0]!["buffer"] = "ladle_queue", "design.operation.buffer_not_connected", "$.operations[0].produces[0].buffer"),
        ["operation no flow"] = (d => { d["operations"]![0]!.AsObject().Remove("consumes"); d["operations"]![0]!.AsObject().Remove("produces"); }, "design.operation.no_material_flow", "$.operations[0]"),
        ["batch without duration"] = (d => d["operations"]![0]!.AsObject().Remove("duration"), "design.operation.duration_required", "$.operations[0].duration"),
        ["continuous without rate"] = (d => d["operations"]![2]!.AsObject().Remove("rate"), "design.operation.rate_required", "$.operations[2].rate"),
        ["discrete without cycle"] = (d => d["operations"]![6]!.AsObject().Remove("cycle"), "design.operation.cycle_required", "$.operations[6].cycle"),
        ["field for another mode"] = (d => d["operations"]![2]!["duration"] = "1h", "design.operation.field_not_for_mode", "$.operations[2].duration"),
        ["phases on continuous"] = (d => d["operations"]![2]!["phases"] = new JsonArray(), "design.operation.field_not_for_mode", "$.operations[2].phases"),
        ["bad lot prefix"] = (d => d["operations"]![0]!["lotPrefix"] = "heat", "design.operation.invalid_lot_prefix", "$.operations[0].lotPrefix"),
        ["recipe table unknown"] = (d => d["operations"]![0]!["recipeFrom"] = "recipes", "design.operation.unknown_table", "$.operations[0].recipeFrom"),
        ["demand bad kind"] = (d => d["demand"]![0]!["kind"] = "wish", "design.demand.invalid_kind", "$.demand[0].kind"),
        ["demand unknown table"] = (d => d["demand"]![0]!["table"] = "orders", "design.demand.unknown_table", "$.demand[0].table"),
        ["demand unknown column"] = (d => d["demand"]![0]!["fields"]!["colour"] = "'red'", "design.demand.unknown_column", "$.demand[0].fields"),
        ["orders without material"] = (d => d["demand"]![0]!.AsObject().Remove("material"), "design.demand.material_required", "$.demand[0].material"),
        ["demand bad every"] = (d => d["demand"]![0]!["every"] = "30s", "design.demand.invalid_every", "$.demand[0].every"),
        ["shift gap"] = (d => d["people"]!["shifts"]![0]!["hours"] = 8, "design.people.shift_coverage", "$.people.shifts"),
        ["person unknown role"] = (d => d["people"]!["people"]![0]!["role"] = "wizard", "design.person.unknown_role", "$.people.people[0].role"),
        ["person unknown shift"] = (d => d["people"]!["people"]![0]!["shift"] = "c_crew", "design.person.unknown_shift", "$.people.people[0].shift"),
        ["person unknown skill"] = (d => d["people"]!["people"]![6]!["skills"]![0] = "welding", "design.person.unknown_skill", "$.people.people[6].skills[0]"),
        ["too many people"] = (d => { var people = d["people"]!["people"]!.AsArray(); while (people.Count <= 40) people.Add(people[0]!.DeepClone()); }, "design.invalid_count", "$.people.people"),
        ["failure unknown asset"] = (d => d["failures"]![0]!["asset"] = "EAF9", "design.failure.unknown_asset", "$.failures[0].asset"),
        ["failure unknown skill"] = (d => d["failures"]![0]!["skill"] = "welding", "design.failure.unknown_skill", "$.failures[0].skill"),
        ["failure bad category"] = (d => d["failures"]![0]!["category"] = "planned", "design.failure.invalid_category", "$.failures[0].category"),
        ["failure unknown symptom signal"] = (d => d["failures"]![0]!["symptoms"]![0]!["signal"] = "Melt.EAF1.Nothing", "design.failure.unknown_signal", "$.failures[0].symptoms[0].signal"),
        ["failure mtbf out of range"] = (d => d["failures"]![0]!["mtbf"] = 0, "design.invalid_number", "$.failures[0].mtbf"),
        ["rename unknown core table"] = (d => d["tables"]!["core"]!["rename"]!["machines"] = "Machines", "design.table.unknown_core_table", "$.tables.core.rename"),
        ["table bad name"] = (d => d["tables"]!["domain"]![0]!["name"] = "Heats", "design.table.invalid_name", "$.tables.domain[0].name"),
        ["table reserved name"] = (d => d["tables"]!["domain"]![0]!["name"] = "order", "design.table.reserved_name", "$.tables.domain[0].name"),
        ["table core name"] = (d => d["tables"]!["domain"]![0]!["name"] = "work_orders", "design.table.core_name", "$.tables.domain[0].name"),
        ["table name too long"] = (d => { d["simulation"] = "SteelWorksCorpusChristiTexasGulfCoastMill"[..40]; d["tables"]!["domain"]![0]!["name"] = "heats_" + new string('x', 30); }, "design.table.name_too_long", "$.tables.domain[0].name"),
        ["duplicate table"] = (d => d["tables"]!["domain"]![1]!["name"] = "heats", "design.duplicate_id", "$.tables.domain"),
        ["table unknown key"] = (d => d["tables"]!["domain"]![0]!["key"] = "heat_number", "design.table.unknown_key", "$.tables.domain[0].key"),
        ["table key type"] = (d => d["tables"]!["domain"]![0]!["key"] = "tapped_utc", "design.table.invalid_key_type", "$.tables.domain[0].key"),
        ["column reserved name"] = (d => d["tables"]!["domain"]![0]!["columns"]![2]!["name"] = "user", "design.column.reserved_name", "$.tables.domain[0].columns[2].name"),
        ["column standard name"] = (d => d["tables"]!["domain"]![0]!["columns"]![2]!["name"] = "row_version", "design.column.standard_column", "$.tables.domain[0].columns[2].name"),
        ["column bad type"] = (d => d["tables"]!["domain"]![0]!["columns"]![2]!["type"] = "varchar", "design.column.invalid_type", "$.tables.domain[0].columns[2].type"),
        ["column bad name"] = (d => d["tables"]!["domain"]![0]!["columns"]![2]!["name"] = "Grade Name", "design.column.invalid_name", "$.tables.domain[0].columns[2].name"),
        ["too many domain tables"] = (d => { var domain = d["tables"]!["domain"]!.AsArray(); for (int i = 0; domain.Count <= DesignLoader.MaximumDomainTables; i++) { var copy = domain[0]!.DeepClone(); copy["name"] = $"extra_{i}"; domain.Add(copy); } }, "design.invalid_count", "$.tables.domain"),
        ["rule bad event"] = (d => d["rules"]![0]!["on"] = "when.heat.done", "design.event.invalid_pattern", "$.rules[0].on"),
        ["rule unknown event target"] = (d => d["rules"]![0]!["on"] = "operation.finished:eaf_melt", "design.event.unknown_target", "$.rules[0].on"),
        ["rule unknown asset state"] = (d => d["rules"]![0]!["on"] = "asset.state:EAF1:hot", "design.event.unknown_target", "$.rules[0].on"),
        ["rule unknown story event"] = (d => d["rules"]![0]!["on"] = "story:f3_bearing.fourth_failure", "design.event.unknown_target", "$.rules[0].on"),
        ["rule bad timer"] = (d => d["rules"]![6]!["on"] = "timer:10s", "design.event.invalid_pattern", "$.rules[6].on"),
        ["rule unknown table"] = (d => d["rules"]![0]!["table"] = "melts", "design.rule.unknown_table", "$.rules[0].table"),
        ["rule core table"] = (d => d["rules"]![0]!["table"] = "work_orders", "design.rule.core_table", "$.rules[0].table"),
        ["rule unknown column"] = (d => d["rules"]![0]!["set"]!["colour"] = "'red'", "design.rule.unknown_column", "$.rules[0].set"),
        ["rule bad action"] = (d => d["rules"]![0]!["action"] = "upsert", "design.rule.invalid_action", "$.rules[0].action"),
        ["rule empty set"] = (d => d["rules"]![0]!["set"] = new JsonObject(), "design.invalid_count", "$.rules[0].set"),
        ["signal bad tag"] = (d => d["signals"]![1]!["tag"] = "PowerMW", "design.signal.invalid_tag", "$.signals[1].tag"),
        ["duplicate tag"] = (d => d["signals"]![2]!["tag"] = "melt.eaf1.powermw", "design.signal.duplicate_tag", "$.signals[2].tag"),
        ["signal unknown asset"] = (d => d["signals"]![1]!["asset"] = "EAF9", "design.signal.unknown_asset", "$.signals[1].asset"),
        ["signal bad type"] = (d => d["signals"]![1]!["type"] = "float", "design.signal.invalid_type", "$.signals[1].type"),
        ["signal bad sample"] = (d => d["signals"]![1]!["sample"] = "2h", "design.signal.invalid_sample", "$.signals[1].sample"),
        ["signal bad range"] = (d => d["signals"]![1]!["range"] = new JsonArray(140, 0), "design.signal.invalid_range", "$.signals[1].range"),
        ["signal bad noise"] = (d => d["signals"]![4]!["noise"]!["kind"] = "pink", "design.signal.invalid_noise", "$.signals[4].noise.kind"),
        ["too many signals"] = (d => { var signals = d["signals"]!.AsArray(); for (int i = 0; signals.Count <= DesignLoader.MaximumSignals; i++) { var copy = signals[1]!.DeepClone(); copy["tag"] = $"Extra.Tag{i}.Value"; signals.Add(copy); } }, "design.invalid_count", "$.signals"),
        ["quality bad limits"] = (d => d["quality"]![0]!["parameters"]![0]!["low"] = 0.3, "design.quality.invalid_limits", "$.quality[0].parameters[0]"),
        ["quality unknown hold table"] = (d => d["quality"]![0]!["onFail"]!["holdTable"] = "holds", "design.quality.unknown_table", "$.quality[0].onFail.holdTable"),
        ["quality unknown event target"] = (d => d["quality"]![0]!["on"] = "operation.finished:lf_melt", "design.event.unknown_target", "$.quality[0].on"),
        ["story bad time"] = (d => d["stories"]![0]!["events"]![0]!["at"] = "21 days ago", "design.story.invalid_time", "$.stories[0].events[0].at"),
        ["story event outside window"] = (d => d["stories"]![0]!["events"]![0]!["at"] = "-31d", "design.story.event_outside_window", "$.stories[0].events[0].at"),
        ["story event too far ahead"] = (d => d["stories"]![0]!["events"]![0]!["at"] = "+4d", "design.story.event_outside_window", "$.stories[0].events[0].at"),
        ["story bad kind"] = (d => d["stories"]![0]!["events"]![0]!["kind"] = "explode", "design.story.invalid_kind", "$.stories[0].events[0].kind"),
        ["story unknown target"] = (d => d["stories"]![0]!["events"]![0]!["target"] = "FM9", "design.story.unknown_target", "$.stories[0].events[0].target"),
        ["story bad parameter"] = (d => d["stories"]![0]!["events"]![0]!["parameters"]!["drop"] = new JsonObject(), "design.story.invalid_parameter", "$.stories[0].events[0].parameters"),
        ["no stories"] = (d => d["stories"] = new JsonArray(), "design.invalid_count", "$.stories"),
        ["formula missing"] = (d => d["kpis"]![0]!.AsObject().Remove("formula"), "design.formula.required", "$.kpis[0].formula"),
        ["formula empty"] = (d => d["kpis"]![0]!["formula"] = "  ", "design.formula.invalid", "$.kpis[0].formula"),
        ["formula too long"] = (d => d["kpis"]![0]!["formula"] = new string('1', DesignLoader.MaximumFormulaLength + 1), "design.formula.too_long", "$.kpis[0].formula"),
        ["text too long"] = (d => d["areas"]![0]!["name"] = new string('a', 201), "design.invalid_text", "$.areas[0].name"),
        ["text wrong type"] = (d => d["areas"]![0]!["name"] = 7, "design.string_required", "$.areas[0].name"),
        ["missing required text"] = (d => d["areas"]![0]!.AsObject().Remove("name"), "design.required", "$.areas[0].name"),
        ["bad general id"] = (d => d["areas"]![0]!["id"] = "1melt", "design.invalid_id", "$.areas[0].id"),
    };

    public static TheoryData<string> CaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in Cases.Keys) data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void EachCorruptionReportsItsCodeAtItsPath(string name)
    {
        var (corrupt, code, path) = Cases[name];
        var design = Steel();
        corrupt(design);
        var result = Load(design);
        Assert.False(result.IsValid);
        Assert.Null(result.Design);
        Assert.True(result.Errors.Any(e => e.Code == code && e.Path == path),
            $"Expected {code} at {path}; got {JsonSerializer.Serialize(result.Errors)}");
        Assert.All(result.Errors, e => Assert.False(string.IsNullOrWhiteSpace(e.Message)));
    }

    [Fact]
    public void AFailureWhoseSkillNobodyHasIsUnstaffed()
    {
        var design = Steel();
        design["people"]!["skills"]!.AsArray().Add(new JsonObject { ["id"] = "welding", ["name"] = "Welding" });
        design["failures"]![0]!["skill"] = "welding";
        var result = Load(design);
        Assert.Contains(result.Errors, e => e.Code == "design.failure.unstaffed_skill" && e.Path == "$.failures[0].skill");
    }

    [Fact]
    public void ARepeatedPropertyIsReportedOnce()
    {
        string json = Steel().ToJsonString().Replace("\"seed\":42", "\"seed\":42,\"seed\":42", StringComparison.Ordinal);
        var result = DesignLoader.Load(json, Anchor);
        Assert.Contains(result.Errors, e => e.Code == "design.duplicate_property" && e.Path == "$.seed");
    }

    [Fact]
    public void InvalidJsonAndNonObjectsAreRejected()
    {
        Assert.Equal("design.invalid_json", Assert.Single(DesignLoader.Load("{\"kind\": ", Anchor).Errors).Code);
        Assert.Equal("design.object_required", Assert.Single(DesignLoader.Load("[]", Anchor).Errors).Code);
    }

    [Fact]
    public void UnknownFieldNamesAreNotEchoedButTheAllowedFieldsAreListed()
    {
        var design = Steel();
        design["assets"]![0]!["secret_token_abc123"] = "s3cr3t-value";
        var error = Assert.Single(Load(design).Errors);
        Assert.Equal("design.unknown_property", error.Code);
        Assert.Equal("$.assets[0]", error.Path);
        Assert.DoesNotContain("secret_token_abc123", error.Message);
        Assert.DoesNotContain("s3cr3t", error.Message);
        Assert.Contains("initialState", error.Message);
    }

    [Fact]
    public void LongUserValuesAreNeverEchoed()
    {
        string marker = "ZZZ-" + new string('q', 300);
        var design = Steel();
        design["simulation"] = marker;
        design["site"]!["timeZone"] = marker;
        design["assets"]![0]!["area"] = marker;
        design["signals"]![1]!["tag"] = marker;
        design["rules"]![0]!["on"] = marker;
        design["stories"]![0]!["events"]![0]!["at"] = marker;
        var result = Load(design);
        Assert.NotEmpty(result.Errors);
        Assert.All(result.Errors, e => Assert.DoesNotContain("ZZZ-", e.Message));
    }

    [Fact]
    public void ManyErrorsAreReportedTogetherInOneRun()
    {
        var design = Steel();
        foreach (var name in new[] { "asset unknown area", "buffer material mismatch", "table reserved name", "duplicate tag", "story event outside window", "rule core table" })
            Cases[name].Corrupt(design);
        var codes = Load(design).Errors.Select(e => e.Code).ToHashSet();
        Assert.Superset(new HashSet<string> { "design.asset.unknown_area", "design.buffer.material_mismatch", "design.table.reserved_name",
            "design.signal.duplicate_tag", "design.story.event_outside_window", "design.rule.core_table" }, codes);
    }

    [Fact]
    public void DiagnosticsAreCappedWithAnExplicitNotice()
    {
        var design = Steel();
        foreach (var signal in design["signals"]!.AsArray()) signal!["asset"] = "Nobody";
        foreach (var asset in design["assets"]!.AsArray()) asset!["area"] = "nowhere";
        foreach (var failure in design["failures"]!.AsArray()) failure!["category"] = "planned";
        foreach (var column in design["tables"]!["domain"]!.AsArray().SelectMany(t => t!["columns"]!.AsArray())) column!["type"] = "varchar";
        var errors = Load(design).Errors;
        Assert.Equal(101, errors.Count);
        Assert.Equal("validation.errors_truncated", errors[^1].Code);
    }

    [Fact]
    public void BuiltInUnitsAndBooleanAndTextSignalsNeedNoExtraDeclarations()
    {
        var design = Steel();
        design["signals"]!.AsArray().Add(new JsonObject
        {
            ["tag"] = "Melt.EAF1.DoorOpen", ["asset"] = "EAF1", ["name"] = "Slag door open", ["type"] = "boolean", ["sample"] = "10s", ["formula"] = "op.phase == 'refine'"
        });
        var result = Load(design);
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        var door = result.Design!.Signals.Single(s => s.Tag == "Melt.EAF1.DoorOpen");
        Assert.Equal((0d, 1d), (door.Minimum, door.Maximum));
        Assert.Equal(SignalType.Boolean, door.Type);
    }

    [Theory]
    [InlineData("1h", 3600)]
    [InlineData("90m", 5400)]
    [InlineData("6d4h", 6 * 86400 + 4 * 3600)]
    [InlineData("1d12h30m", 86400 + 12 * 3600 + 1800)]
    public void CompoundDurationsParse(string text, long seconds)
    {
        var design = Steel();
        design["backfill"] = text;
        design.Remove("stories"); // a short backfill would put the fixture's story outside the window
        design["stories"] = new JsonArray(new JsonObject
        {
            ["id"] = "short", ["title"] = "Short", ["pitch"] = "A short story.", ["audienceLink"] = "Tests durations.",
            ["events"] = new JsonArray(new JsonObject { ["id"] = "note", ["at"] = "-30m", ["kind"] = "note", ["target"] = "FM1" })
        });
        design["rules"]!.AsArray().RemoveAll(r => ((string?)r!["on"])!.StartsWith("story", StringComparison.Ordinal));
        var result = Load(design);
        Assert.True(result.IsValid, JsonSerializer.Serialize(result.Errors));
        Assert.Equal(TimeSpan.FromSeconds(seconds), result.Design!.Backfill);
    }

    [Theory]
    [InlineData("")]
    [InlineData("4h6d")]
    [InlineData("0s")]
    [InlineData("1.5h")]
    [InlineData("h")]
    [InlineData("-4h")]
    [InlineData("2d2d")]
    public void BadDurationsAreRejected(string text)
    {
        var design = Steel();
        design["backfill"] = text;
        Assert.Contains(Load(design).Errors, e => e.Path == "$.backfill");
    }
}
