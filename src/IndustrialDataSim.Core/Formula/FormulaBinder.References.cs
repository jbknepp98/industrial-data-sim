using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Core.Formula;

// References: self.*, asset("X").*, op.*, failure.*, workOrder.*, time.*, event.*,
// row.*, buffer("X").*, story("X").*, signal("tag") and the table and history
// functions. Every name is checked against the catalog when the design loads.
internal sealed partial class FormulaBinder
{
    private static readonly string[] Roots = ["self", "op", "failure", "workOrder", "time", "event", "row"];

    /// <summary>The state categories, as text values of <c>self.category</c>.</summary>
    public static readonly IReadOnlyList<string> Categories = Enum.GetValues<StateCategory>().Select(c => DesignReaders.SnakeCase(c.ToString())).ToList();

    /// <summary>Hints for names from the draft notation and common slips, so the message says exactly what to write.</summary>
    private static readonly Dictionary<string, string> Hints = new(StringComparer.Ordinal)
    {
        ["now"] = "Use time.now.",
        ["phase"] = "Use op.phase.",
        ["warning"] = "Use failure.warning.",
        ["state"] = "Use self.state or asset(\"ID\").state.",
        ["category"] = "Use self.category or asset(\"ID\").category.",
        ["asset"] = "Use self.state or asset(\"ID\").state.",
        ["lot"] = "Use event.lot (the event's lot) or op.lot (the operation's current lot).",
        ["order"] = "Read the plant's own order table with latest(\"table\", \"column\") or lookup(\"table\", key, \"column\").",
        ["previous"] = "Use previous(x, initial), for example previous(signal(\"Area.Asset.Tag\"), 0).",
        ["buffer"] = "Use buffer(\"id\").level, .free, .capacity or .fraction.",
    };

    private FormulaNode BindName(NameSyntax name)
    {
        if (Roots.Contains(name.Name))
            return Error("design.formula.unknown_reference", name.Column, $"{name.Name} needs a member, for example {name.Name}.{MemberExample(name.Name)}.");
        string hint = Hints.TryGetValue(name.Name, out var h) ? " " + h : Suggest(name.Name, Roots.Concat(FormulaFunctions.Names));
        return Error("design.formula.unknown_reference", name.Column,
            $"This name is not a reference. Formulas reference self, op, failure, workOrder, time, event, row, signal(\"tag\"), asset(\"id\"), buffer(\"id\") and story(\"id\").{hint}");
    }

    private static string MemberExample(string root) => root switch
    {
        "self" => "state", "op" => "phase", "failure" => "active", "workOrder" => "started", "time" => "now", "event" => "lot", _ => "column_name"
    };

    // ---------------------------------------------------------------- members

    private FormulaNode BindMember(MemberSyntax member)
    {
        switch (member.Target)
        {
            case NameSyntax { Name: "self" } root:
                return SelfAsset(root.Column) is { } self ? AssetMember(self, member.Name, member.Column, isSelf: true) : new PoisonNode(member.Column);
            case NameSyntax { Name: "op" } root:
                return OperationMember(root.Column, member.Name, member.Column);
            case NameSyntax { Name: "failure" } root:
                return FailureMember(root.Column, member.Name, member.Column);
            case NameSyntax { Name: "workOrder" } root:
                return WorkOrderMember(root.Column, member.Name, member.Column);
            case NameSyntax { Name: "time" }:
                return TimeMember(member.Name, member.Column);
            case NameSyntax { Name: "event" } root:
                return EventMember(root.Column, member.Name, null, member.Column);
            case NameSyntax { Name: "row" } root:
                return RowMember(root.Column, member.Name, member.Column);
            case CallSyntax { Target: null, Name: "asset" } call:
                return NamedAsset(call) is { } asset ? AssetMember(asset, member.Name, member.Column, isSelf: false) : new PoisonNode(member.Column);
            case CallSyntax { Target: null, Name: "buffer" } call:
                return BufferMember(call, member.Name, member.Column);
            case CallSyntax { Target: null, Name: "story" } call:
                return StoryMember(call, member.Name, member.Column);
            case NameSyntax root:
                return BindName(root);
            default:
                return Error("design.formula.unknown_reference", member.Column,
                    "A '.' member can only follow self, op, failure, workOrder, time, event, row, asset(\"id\"), buffer(\"id\") or story(\"id\").");
        }
    }

    private FormulaNode BindMethodCall(CallSyntax call)
    {
        switch (call.Target)
        {
            case NameSyntax { Name: "self" } root when call.Name == "attr":
                return SelfAsset(root.Column) is { } self ? Attribute(self, call) : new PoisonNode(call.Column);
            case CallSyntax { Target: null, Name: "asset" } target when call.Name == "attr":
                return NamedAsset(target) is { } asset ? Attribute(asset, call) : new PoisonNode(call.Column);
            case NameSyntax { Name: "op" } root when call.Name is "consumed" or "produced":
                return OperationAmount(root.Column, call);
            case NameSyntax { Name: "event" } root:
                return EventMember(root.Column, call.Name, call, call.Column);
            default:
                return Error("design.formula.unknown_reference", call.Column,
                    "This is not a method. Methods are self.attr(\"name\"), asset(\"id\").attr(\"name\"), op.consumed(\"material\"), op.produced(\"material\"), event.consumed(\"material\"), event.produced(\"material\"), event.phaseTime(\"phase\") and event.result(\"parameter\").");
        }
    }

    private bool Allowed(FormulaReferences flag, int column, string reference, string why)
    {
        if (scope.Allowed.HasFlag(flag)) return true;
        Error("design.formula.unknown_reference", column, $"{reference} is not available in {scope.Description}: {why}");
        return false;
    }

    private FormulaAssetInfo? SelfAsset(int column)
    {
        if (!Allowed(FormulaReferences.Self, column, "self", "it does not belong to one asset. Name the asset instead, for example asset(\"CC1\").state.")) return null;
        if (scope.SelfAsset is { } id && Catalog.Assets.TryGetValue(id, out var asset)) return asset;
        Error("design.formula.unknown_reference", column, "self has no asset in this field. Name the asset instead, for example asset(\"CC1\").state.");
        return null;
    }

    private FormulaAssetInfo? NamedAsset(CallSyntax call)
    {
        if (call.Arguments.Count != 1)
        {
            Error("design.formula.type", call.Column, "asset takes one argument: the asset id in quotes, for example asset(\"CC1\").state.");
            return null;
        }
        if (LiteralText(call.Arguments[0], "the asset id") is not { } id) return null;
        if (Catalog.Assets.TryGetValue(id, out var asset)) return asset;
        Error("design.formula.unknown_reference", call.Arguments[0].Column, "No asset has this id." + Suggest(id, Catalog.Assets.Keys));
        return null;
    }

    private FormulaNode AssetMember(FormulaAssetInfo asset, string name, int column, bool isSelf)
    {
        string id = asset.Id;
        switch (name)
        {
            case "state":
                return new ReferenceNode(FormulaType.TextOf(asset.States.Keys, $"Asset {id}"), column, f => FormulaValue.Of(f.Context.AssetState(id)));
            case "category":
                return new ReferenceNode(FormulaType.TextOf(Categories, "A state category"), column,
                    f => FormulaValue.Of(asset.States.GetValueOrDefault(f.Context.AssetState(id), "")));
            case "id":
                return new ConstantNode(FormulaType.Text, column, FormulaValue.Of(id));
        }
        if (isSelf && asset.Attributes.TryGetValue(name, out var value)) return AttributeNode(value, column);
        string members = "state, category, id" + (isSelf ? " or one of its attributes" : "") + ", or attr(\"name\")";
        return Error("design.formula.unknown_reference", column, $"Asset {id} has no member with this name. Use {members}." + Suggest(name, new[] { "state", "category", "id" }.Concat(asset.Attributes.Keys)));
    }

    private FormulaNode Attribute(FormulaAssetInfo asset, CallSyntax call)
    {
        if (call.Arguments.Count != 1)
            return Error("design.formula.type", call.Column, "attr takes one argument: the attribute name in quotes.");
        if (LiteralText(call.Arguments[0], "the attribute name") is not { } name) return new PoisonNode(call.Column);
        if (asset.Attributes.TryGetValue(name, out var value)) return AttributeNode(value, call.Column);
        return Error("design.formula.unknown_reference", call.Arguments[0].Column, $"Asset {asset.Id} has no attribute with this name." + Suggest(name, asset.Attributes.Keys));
    }

    /// <summary>Attributes are constants from the design: plain numbers or text.</summary>
    private static FormulaNode AttributeNode(object value, int column) => value is double number
        ? new ConstantNode(FormulaType.Number(null, number == Math.Floor(number) && Math.Abs(number) < 1e15), column, FormulaValue.Of(number))
        : new ConstantNode(FormulaType.Text, column, FormulaValue.Of(value.ToString() ?? ""));

    // ---------------------------------------------------------------- op, failure, workOrder

    /// <summary>The operations <c>op</c> may be: this one (an operation's own fields) or any of the asset's.</summary>
    private (FormulaAssetInfo Asset, List<FormulaOperationInfo> Operations)? OperationScope(int column)
    {
        if (!Allowed(FormulaReferences.Operation, column, "op", "it does not belong to an asset with an operation.")) return null;
        if (SelfAsset(column) is not { } asset) return null;
        var operations = scope.Operation is { } only && Catalog.Operations.TryGetValue(only, out var single)
            ? [single] : asset.Operations.Where(Catalog.Operations.ContainsKey).Select(o => Catalog.Operations[o]).ToList();
        if (operations.Count > 0) return (asset, operations);
        Error("design.formula.unknown_reference", column, $"Asset {asset.Id} has no operation, so op is always idle. Add an operation for it or remove op.");
        return null;
    }

    private FormulaNode OperationMember(int rootColumn, string name, int column)
    {
        if (OperationScope(rootColumn) is not ({ } asset, { } operations)) return new PoisonNode(column);
        string id = asset.Id;
        var phases = operations.SelectMany(o => o.Phases).Append("");
        var materials = operations.SelectMany(o => o.Produces.Concat(o.Consumes)).Append("");
        FormulaNode Read(FormulaType type, Func<FormulaOperationStatus, FormulaValue> read) => new ReferenceNode(type, column, f => read(f.Context.Operation(id)));
        return name switch
        {
            "active" => Read(FormulaType.Boolean, s => FormulaValue.Of(s.Active)),
            "done" => Read(FormulaType.Boolean, s => FormulaValue.Of(s.Done)),
            "elapsed" => Read(FormulaType.Number(Seconds), s => FormulaValue.Seconds(s.Elapsed)),
            "progress" => Read(FormulaType.Plain, s => FormulaValue.Of(s.Progress)),
            "phase" => Read(FormulaType.TextOf(phases, $"The phases of {id}'s operations"), s => FormulaValue.Of(s.Phase)),
            "phaseElapsed" => Read(FormulaType.Number(Seconds), s => FormulaValue.Seconds(s.PhaseElapsed)),
            "phaseProgress" => Read(FormulaType.Plain, s => FormulaValue.Of(s.PhaseProgress)),
            "operation" => Read(FormulaType.TextOf(operations.Select(o => o.Id).Append(""), $"The operations of {id}"), s => FormulaValue.Of(s.Operation)),
            "material" => Read(FormulaType.TextOf(materials, $"The materials of {id}'s operations"), s => FormulaValue.Of(s.Material)),
            "lot" => Read(FormulaType.Text, s => FormulaValue.Of(s.Lot)),
            _ => Error("design.formula.unknown_reference", column,
                "op has no member with this name. Use active, done, elapsed, progress, phase, phaseElapsed, phaseProgress, operation, material, lot, consumed(\"material\") or produced(\"material\")."
                + Suggest(name, ["active", "done", "elapsed", "progress", "phase", "phaseElapsed", "phaseProgress", "operation", "material", "lot", "consumed", "produced"]))
        };
    }

    private FormulaNode OperationAmount(int rootColumn, CallSyntax call)
    {
        if (OperationScope(rootColumn) is not ({ } asset, { } operations)) return new PoisonNode(call.Column);
        bool consumed = call.Name == "consumed";
        if (call.Arguments.Count != 1) return Error("design.formula.type", call.Column, $"op.{call.Name} takes one argument: the material id in quotes.");
        if (LiteralText(call.Arguments[0], "the material id") is not { } material) return new PoisonNode(call.Column);
        var options = operations.SelectMany(o => consumed ? o.Consumes : o.Produces).Distinct().ToList();
        if (!options.Contains(material))
            return Error("design.formula.unknown_reference", call.Arguments[0].Column,
                $"No operation of {asset.Id} {(consumed ? "consumes" : "produces")} this material. Use one of: {string.Join(", ", options.Select(o => $"\"{o}\""))}.");
        string id = asset.Id;
        return new ReferenceNode(FormulaType.Number(Catalog.FieldUnit(Catalog.Materials.GetValueOrDefault(material))), call.Column, f =>
        {
            var status = f.Context.Operation(id);
            return FormulaValue.Of((consumed ? status.Consumed : status.Produced).GetValueOrDefault(material));
        });
    }

    private FormulaNode FailureMember(int rootColumn, string name, int column)
    {
        if (!Allowed(FormulaReferences.Failure, rootColumn, "failure", "it does not belong to an asset that can fail.") || SelfAsset(rootColumn) is not { } asset)
            return new PoisonNode(column);
        string id = asset.Id;
        string? only = scope.Failure;
        var failures = Catalog.Failures.Where(f => f.Value == id).Select(f => f.Key).Append("");
        return name switch
        {
            "active" => new ReferenceNode(FormulaType.Boolean, column, f => FormulaValue.Of(f.Context.Failure(id, only).Active)),
            "warning" => new ReferenceNode(FormulaType.Plain, column, f => FormulaValue.Of(f.Context.Failure(id, only).Warning)),
            "id" => new ReferenceNode(FormulaType.TextOf(failures, $"The failures of {id}"), column, f => FormulaValue.Of(f.Context.Failure(id, only).Id)),
            _ => Error("design.formula.unknown_reference", column, "failure has no member with this name. Use active, warning (0 to 1 before a failure) or id." + Suggest(name, ["active", "warning", "id"]))
        };
    }

    private FormulaNode WorkOrderMember(int rootColumn, string name, int column)
    {
        if (!Allowed(FormulaReferences.WorkOrder, rootColumn, "workOrder", "it does not belong to an asset.") || SelfAsset(rootColumn) is not { } asset)
            return new PoisonNode(column);
        string id = asset.Id;
        return name switch
        {
            "open" => new ReferenceNode(FormulaType.Boolean, column, f => FormulaValue.Of(f.Context.WorkOrder(id).Open)),
            "started" => new ReferenceNode(FormulaType.Boolean, column, f => FormulaValue.Of(f.Context.WorkOrder(id).Started)),
            "completed" => new ReferenceNode(FormulaType.Boolean, column, f => FormulaValue.Of(f.Context.WorkOrder(id).Completed)),
            _ => Error("design.formula.unknown_reference", column, "workOrder has no member with this name. Use open, started or completed." + Suggest(name, ["open", "started", "completed"]))
        };
    }

    // ---------------------------------------------------------------- time

    private FormulaNode TimeMember(string name, int column)
    {
        switch (name)
        {
            case "now":
                return new ReferenceNode(FormulaType.Timestamp, column, f => FormulaValue.Of(f.Context.Now));
            case "hourOfDay":
                return new ReferenceNode(FormulaType.Plain, column, f => FormulaValue.Of(f.Context.Now.UtcDateTime.TimeOfDay.TotalHours));
            case "dayOfWeek":
                // ISO numbering: Monday 1 through Sunday 7, in UTC like shifts.
                return new ReferenceNode(FormulaType.PlainInteger, column, f => FormulaValue.Of(((int)f.Context.Now.UtcDateTime.DayOfWeek + 6) % 7 + 1));
            case "sinceStart":
                return new ReferenceNode(FormulaType.Number(Hours), column, f => FormulaValue.Of((f.Context.Now - f.Context.Start).TotalHours));
            case "minutesInState":
                if (SelfAsset(column) is not { } asset) return new PoisonNode(column);
                string id = asset.Id;
                return new ReferenceNode(FormulaType.Number(Minutes), column, f => FormulaValue.Of(f.Context.TimeInState(id).TotalMinutes));
            default:
                return Error("design.formula.unknown_reference", column, "time has no member with this name. Use now, hourOfDay, dayOfWeek, minutesInState or sinceStart."
                    + Suggest(name, ["now", "hourOfDay", "dayOfWeek", "minutesInState", "sinceStart"]));
        }
    }

    // ---------------------------------------------------------------- buffer, story

    private FormulaNode BufferMember(CallSyntax call, string name, int column)
    {
        if (call.Arguments.Count != 1) return Error("design.formula.type", call.Column, "buffer takes one argument: the buffer id in quotes, for example buffer(\"ladle_queue\").level.");
        if (LiteralText(call.Arguments[0], "the buffer id") is not { } id) return new PoisonNode(column);
        if (!Catalog.Buffers.TryGetValue(id, out var buffer))
            return Error("design.formula.unknown_reference", call.Arguments[0].Column, "No buffer has this id." + Suggest(id, Catalog.Buffers.Keys));
        var unit = Catalog.FieldUnit(buffer.Unit);
        // Capacity is a constant of the design; the level comes from the engine.
        double capacity = buffer.Capacity;
        return name switch
        {
            "level" => new ReferenceNode(FormulaType.Number(unit), column, f => FormulaValue.Of(f.Context.BufferLevel(id))),
            "capacity" => new ConstantNode(FormulaType.Number(unit), column, FormulaValue.Of(capacity)),
            "free" => new ReferenceNode(FormulaType.Number(unit), column, f => FormulaValue.Of(capacity - f.Context.BufferLevel(id))),
            "fraction" => new ReferenceNode(FormulaType.Plain, column, f => FormulaValue.Of(f.Context.BufferLevel(id) / capacity)),
            "nextLot" => new ReferenceNode(FormulaType.Number(unit), column, f => FormulaValue.Of(f.Context.BufferNextLot(id))),
            _ => Error("design.formula.unknown_reference", column, "buffer has no member with this name. Use level, free, capacity, fraction (0 to 1) or nextLot (the quantity of the oldest lot in it)." + Suggest(name, ["level", "free", "capacity", "fraction", "nextLot"]))
        };
    }

    private FormulaNode StoryMember(CallSyntax call, string name, int column)
    {
        if (call.Arguments.Count != 1) return Error("design.formula.type", call.Column, "story takes one argument: the story id in quotes, for example story(\"f3_bearing\").active.");
        if (LiteralText(call.Arguments[0], "the story id") is not { } id) return new PoisonNode(column);
        if (!Catalog.Stories.Contains(id))
            return Missing(FormulaPendingSections.Stories, call.Arguments[0].Column, "No story has this id." + Suggest(id, Catalog.Stories));
        return name switch
        {
            "active" => new ReferenceNode(FormulaType.Boolean, column, f => FormulaValue.Of(f.Context.Story(id).Active)),
            "progress" => new ReferenceNode(FormulaType.Plain, column, f => FormulaValue.Of(f.Context.Story(id).Progress)),
            _ => Error("design.formula.unknown_reference", column, "story has no member with this name. Use active or progress (0 to 1)." + Suggest(name, ["active", "progress"]))
        };
    }

    // ---------------------------------------------------------------- event, row

    /// <summary>One field of an event family: its type and, for call fields, the values its argument may take.</summary>
    private sealed record EventFieldInfo(FormulaType Type, IReadOnlyDictionary<string, FormulaType>? Arguments = null);

    private Dictionary<string, EventFieldInfo>? EventFields(DesignEventPattern pattern)
    {
        var fields = new Dictionary<string, EventFieldInfo>(StringComparer.Ordinal) { ["time"] = new(FormulaType.Timestamp) };
        var duration = new EventFieldInfo(FormulaType.Number(Seconds));
        var text = new EventFieldInfo(FormulaType.Text);
        FormulaType MaterialAmount(string material) => FormulaType.Number(Catalog.FieldUnit(Catalog.Materials.GetValueOrDefault(material)));
        string target = pattern.Target ?? "";
        switch (pattern.Kind)
        {
            case "operation.started" or "operation.finished":
                fields["asset"] = text; fields["operation"] = text; fields["lot"] = text; fields["inputLot"] = text; fields["duration"] = duration;
                fields["order"] = text;
                if (Catalog.Operations.TryGetValue(target, out var operation))
                {
                    fields["consumed"] = new(FormulaType.Plain, operation.Consumes.Distinct().ToDictionary(m => m, MaterialAmount, StringComparer.Ordinal));
                    fields["produced"] = new(FormulaType.Plain, operation.Produces.Distinct().ToDictionary(m => m, MaterialAmount, StringComparer.Ordinal));
                    fields["phaseTime"] = new(FormulaType.Plain, operation.Phases.ToDictionary(p => p, _ => FormulaType.Number(Seconds), StringComparer.Ordinal));
                }
                break;
            case "asset.state":
                var states = Catalog.Assets.TryGetValue(target, out var asset) ? asset.States.Keys.ToList() : [];
                fields["asset"] = text;
                fields["state"] = new(FormulaType.TextOf(states, $"Asset {target}"));
                fields["previousState"] = new(FormulaType.TextOf(states.Append(""), $"Asset {target}"));
                fields["category"] = new(FormulaType.TextOf(Categories, "A state category"));
                fields["previousDuration"] = duration;
                break;
            case "failure.detected" or "failure.repaired":
                fields["failure"] = text; fields["asset"] = text; fields["downtime"] = text; fields["workOrder"] = text; fields["downtimeDuration"] = duration;
                break;
            case "lot.created":
                fields["lot"] = text; fields["parentLot"] = text; fields["material"] = text; fields["asset"] = text; fields["operation"] = text;
                fields["quantity"] = new(MaterialAmount(target)); fields["sequence"] = new(FormulaType.PlainInteger); fields["duration"] = duration;
                fields["order"] = text;
                break;
            case "demand":
                fields["demand"] = text; fields["sequence"] = new(FormulaType.PlainInteger);
                var demand = Catalog.Demand.GetValueOrDefault(target);
                fields["quantity"] = new(FormulaType.Number(Catalog.FieldUnit(demand?.Unit)));
                if (demand?.HasDue == true) fields["due"] = duration;
                break;
            case "quality.result":
                fields["check"] = text; fields["lot"] = text; fields["asset"] = text; fields["passed"] = new(FormulaType.Boolean);
                if (Catalog.Quality.TryGetValue(target, out var check))
                    fields["result"] = new(FormulaType.Plain, check.ParameterUnits.ToDictionary(p => p.Key, p => FormulaType.Number(Catalog.FieldUnit(p.Value)), StringComparer.Ordinal));
                break;
            case "story":
                // occurrence: 1, 2, ... for a recurring story; 1 for a one-time story.
                fields["story"] = text; fields["event"] = text; fields["occurrence"] = new(FormulaType.PlainInteger);
                break;
            case "timer":
                break;
            default:
                return null;
        }
        return fields;
    }

    private FormulaNode EventMember(int rootColumn, string name, CallSyntax? call, int column)
    {
        if (!Allowed(FormulaReferences.Event, rootColumn, "event", "no event triggers it. event is available in rules, quality checks and demand fields.") ||
            scope.Event is not { } pattern || EventFields(pattern) is not { } fields)
            return new PoisonNode(column);
        string family = pattern.Kind;
        if (!fields.TryGetValue(name, out var field))
            // event.result() of a check the staged design has not written yet cannot be checked.
            return Missing(family == "quality.result" && name == "result" && !Catalog.Quality.ContainsKey(pattern.Target ?? "") ? FormulaPendingSections.Quality : FormulaPendingSections.None, column,
                $"A {family} event has no field with this name. Its fields are: {string.Join(", ", fields.Select(f => f.Value.Arguments is null ? f.Key : f.Key + "(\"...\")"))}." + Suggest(name, fields.Keys));
        if (field.Arguments is null)
        {
            if (call is not null) return Error("design.formula.type", column, $"event.{name} is a value, not a method; remove the parentheses.");
            return new ReferenceNode(field.Type, column, f => f.Context.EventField(name, null));
        }
        if (call is null || call.Arguments.Count != 1)
            return Error("design.formula.type", column, $"event.{name} takes one argument in quotes, for example event.{name}(\"{field.Arguments.Keys.FirstOrDefault() ?? "id"}\").");
        if (LiteralText(call.Arguments[0], "the argument") is not { } argument) return new PoisonNode(column);
        if (!field.Arguments.TryGetValue(argument, out var type))
            return Error("design.formula.unknown_reference", call.Arguments[0].Column,
                field.Arguments.Count == 0 ? $"This event has no values for event.{name}." : $"Use one of: {string.Join(", ", field.Arguments.Keys.Select(k => $"\"{k}\""))}.");
        return new ReferenceNode(type, column, f => f.Context.EventField(name, argument));
    }

    private FormulaNode RowMember(int rootColumn, string name, int column)
    {
        if (!Allowed(FormulaReferences.Row, rootColumn, "row", "only rules write rows.") || scope.RowTable is not { } table || !Catalog.Tables.TryGetValue(table, out var info))
            return new PoisonNode(column);
        if (!info.Columns.TryGetValue(name, out var columnInfo))
            return Error("design.formula.unknown_reference", column, $"Table {table} has no column with this name." + Suggest(name, info.Columns.Keys));
        UsesRow = true;
        RowColumns.Add(name);
        return new ReferenceNode(ColumnType(columnInfo), column, f => f.Context.Row(name));
    }

    /// <summary>The formula type of a table column's values.</summary>
    public FormulaType ColumnType(FormulaColumnInfo column) => column.Type switch
    {
        Design.ColumnType.Text => FormulaType.Text,
        Design.ColumnType.Boolean => FormulaType.Boolean,
        Design.ColumnType.Timestamp => FormulaType.Timestamp,
        Design.ColumnType.Integer => FormulaType.Number(Catalog.FieldUnit(column.Unit), true),
        _ => FormulaType.Number(Catalog.FieldUnit(column.Unit))
    };

    // ---------------------------------------------------------------- free calls

    private FormulaNode BindFreeCall(CallSyntax call)
    {
        switch (call.Name)
        {
            case "asset" or "buffer" or "story":
                return Error("design.formula.unknown_reference", call.Column, $"{call.Name}(\"id\") needs a member, for example {call.Name}(\"id\").{(call.Name == "asset" ? "state" : call.Name == "buffer" ? "level" : "active")}.");
            case "signal":
                return SignalReference(call, previous: false);
        }
        if (FormulaFunctions.Bind(this, call) is { } bound) return bound;
        if (ReferenceFunction(call) is { } reference) return reference;
        string hint = call.Name switch
        {
            "pick" => " Use choice(a, b, ...).",
            "hold_last" => " Use previous(signal(\"tag\"), initial) to keep the last value.",
            "phase_minutes" or "phase_fraction" => " Use op.phaseElapsed, op.phaseProgress or event.phaseTime(\"phase\").",
            _ => Suggest(call.Name, FormulaFunctions.Names.Concat(ReferenceFunctionNames))
        };
        return Error("design.formula.unknown_reference", call.Column, "There is no function with this name." + hint);
    }

    /// <summary>
    /// <c>signal("tag")</c>: the tag's value at the same instant. A direct
    /// <c>previous(signal("tag"), initial)</c> reads the last published sample instead
    /// and is not a dependency, which is how cycles are broken.
    /// </summary>
    public FormulaNode SignalReference(CallSyntax call, bool previous)
    {
        if (call.Arguments.Count != 1) return Error("design.formula.type", call.Column, "signal takes one argument: the tag in quotes, for example signal(\"Melt.EAF1.PowerMW\").");
        if (LiteralText(call.Arguments[0], "the tag") is not { } tag) return new PoisonNode(call.Column);
        if (!Catalog.Signals.TryGetValue(tag, out var signal))
            return Missing(FormulaPendingSections.Signals, call.Arguments[0].Column, "No signal has this tag." + Suggest(tag, Catalog.Signals.Keys));
        var type = signal.Type switch
        {
            SignalType.Text => FormulaType.Text,
            SignalType.Boolean => FormulaType.Boolean,
            SignalType.Integer => FormulaType.Number(Catalog.FieldUnit(signal.Unit), true),
            _ => FormulaType.Number(Catalog.FieldUnit(signal.Unit))
        };
        if (previous) return new ReferenceNode(type, call.Column, f => f.Context.PreviousSignal(tag) ?? FormulaValue.Fail("no previous sample"));
        SignalReferences.Add(new(tag, call.Arguments[0].Column));
        return new ReferenceNode(type, call.Column, f => f.Context.Signal(tag));
    }

    private static readonly string[] ReferenceFunctionNames = ["signal", "asset", "buffer", "story", "lookup", "latest", "mean", "integral", "rows", "timeIn", "produced", "consumed", "meanRepair"];

    private FormulaNode? ReferenceFunction(CallSyntax call) => call.Name switch
    {
        "lookup" => Lookup(call),
        "latest" => Latest(call),
        "mean" or "integral" => SignalHistory(call),
        "rows" or "timeIn" or "produced" or "consumed" or "meanRepair" => KpiAggregate(call),
        _ => null
    };

    private (FormulaTableInfo Table, string Column, FormulaColumnInfo Info)? TableColumn(FormulaSyntax tableSyntax, FormulaSyntax columnSyntax)
    {
        if (LiteralText(tableSyntax, "the table name") is not { } table || LiteralText(columnSyntax, "the column name") is not { } column) return null;
        if (!Catalog.Tables.TryGetValue(table, out var info))
        {
            Missing(FormulaPendingSections.Tables, tableSyntax.Column, "No table has this name." + Suggest(table, Catalog.Tables.Keys));
            return null;
        }
        if (!info.Columns.TryGetValue(column, out var columnInfo))
        {
            Error("design.formula.unknown_reference", columnSyntax.Column, $"Table {table} has no column with this name." + Suggest(column, info.Columns.Keys));
            return null;
        }
        return (info, column, columnInfo);
    }

    /// <summary>The optional default of lookup/latest, unified with the column's type.</summary>
    private FormulaNode WithDefault(FormulaNode read, FormulaSyntax? defaultSyntax, int column, string what)
    {
        if (defaultSyntax is null) return read;
        var fallback = Bind(defaultSyntax);
        if (Unify(read, fallback, column, $"the column and the default of {what}") is not { } pair) return new PoisonNode(column);
        // The read yields an error value when nothing is found; the default replaces it.
        return new CallNode(pair.Type, column, [pair.Left, pair.Right], (_, v) => v[0].IsError ? v[1] : v[0], handlesErrors: true);
    }

    private FormulaNode Lookup(CallSyntax call)
    {
        if (call.Arguments.Count is < 3 or > 4)
            return Error("design.formula.type", call.Column, "lookup takes the table, the key and the column, and an optional default: lookup(\"orders\", event.lot, \"grade\", \"A36\").");
        if (TableColumn(call.Arguments[0], call.Arguments[2]) is not ({ } table, { } column, { } info)) return new PoisonNode(call.Column);
        var key = Bind(call.Arguments[1]);
        if (IsPoison(key)) return key;
        var keyType = ColumnType(table.Columns[table.Key]);
        if (key.Type.Kind != keyType.Kind)
            return Error("design.formula.type", call.Arguments[1].Column, $"The key of {table.Name} is {keyType.Explain()}, but this is {key.Type.Explain()}.");
        string name = table.Name;
        LookupTables.Add(name);
        TableColumnReads.Add(new FormulaColumnRead(name, column));
        var read = new CallNode(ColumnType(info), call.Column, [key], (f, v) =>
            f.Context.Lookup(name, v[0], column) ?? FormulaValue.Fail(FormattableString.Invariant($"Column {call.Column}: no row of {name} has this key. Give lookup a default as its fourth argument.")));
        return WithDefault(read, call.Arguments.Count == 4 ? call.Arguments[3] : null, call.Column, "lookup");
    }

    private FormulaNode Latest(CallSyntax call)
    {
        if (call.Arguments.Count is < 2 or > 3)
            return Error("design.formula.type", call.Column, "latest takes the table and the column, and an optional default: latest(\"rolling_schedule\", \"width_mm\", 1250).");
        if (TableColumn(call.Arguments[0], call.Arguments[1]) is not ({ } table, { } column, { } info)) return new PoisonNode(call.Column);
        string name = table.Name;
        TableColumnReads.Add(new FormulaColumnRead(name, column));
        var read = new ReferenceNode(ColumnType(info), call.Column, f =>
            f.Context.Latest(name, column) ?? FormulaValue.Fail(FormattableString.Invariant($"Column {call.Column}: {name} has no rows yet. Give latest a default as its third argument.")));
        return WithDefault(read, call.Arguments.Count == 3 ? call.Arguments[2] : null, call.Column, "latest");
    }

    /// <summary>A duration argument converted to seconds, or null after reporting.</summary>
    public FormulaNode? DurationArgument(FormulaSyntax syntax, string what)
    {
        var node = Bind(syntax);
        if (IsPoison(node)) return null;
        if (!node.Type.IsDuration)
        {
            Error("design.formula.type", syntax.Column, $"{Capitalize(what)} must be a duration such as 30m, 4h or 7d, but this is {node.Type.Explain()}.");
            return null;
        }
        return Convert(node, Seconds);
    }

    private FormulaNode SignalHistory(CallSyntax call)
    {
        if (!Allowed(FormulaReferences.SignalHistory, call.Column, call.Name + "()", "a signal's history is read by rules, quality checks, demand and KPIs; inside a signal use previous() or sumLast()."))
            return new PoisonNode(call.Column);
        if (call.Arguments.Count != 2)
            return Error("design.formula.type", call.Column, $"{call.Name} takes the tag and a window: {call.Name}(\"Melt.EAF1.PowerMW\", event.duration).");
        if (LiteralText(call.Arguments[0], "the tag") is not { } tag) return new PoisonNode(call.Column);
        if (!Catalog.Signals.TryGetValue(tag, out var signal))
            return Missing(FormulaPendingSections.Signals, call.Arguments[0].Column, "No signal has this tag." + Suggest(tag, Catalog.Signals.Keys));
        if (signal.Type is not (SignalType.Number or SignalType.Integer))
            return Error("design.formula.type", call.Arguments[0].Column, $"{call.Name} needs a number signal; this one is {DesignReaders.SnakeCase(signal.Type.ToString())}.");
        if (DurationArgument(call.Arguments[1], "the window") is not { } window) return new PoisonNode(call.Column);
        var unit = Catalog.FieldUnit(signal.Unit);
        bool integral = call.Name == "integral";
        var type = FormulaType.Number(integral ? (unit is null ? Hours : FormulaUnit.Multiply(unit, Hours)) : unit);
        int column = call.Column;
        return new CallNode(type, column, [window], (f, v) =>
        {
            var span = TimeSpan.FromSeconds(v[0].Number);
            if (span <= TimeSpan.Zero || span > FormulaLimits.MaximumWindow)
                return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the window must be longer than 0 and at most {FormulaLimits.MaximumWindow.TotalHours} hours."));
            double? value = integral ? f.Context.SignalIntegral(tag, span) : f.Context.SignalMean(tag, span);
            return value is { } number ? FormulaValue.Of(number) : FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the signal has no samples in the window yet."));
        });
    }

    private FormulaNode KpiAggregate(CallSyntax call)
    {
        if (!Allowed(FormulaReferences.Kpi, call.Column, call.Name + "()", "history aggregates are for KPIs."))
            return new PoisonNode(call.Column);
        int expectedArguments = call.Name == "timeIn" ? 3 : 2;
        if (call.Arguments.Count != expectedArguments)
            return Error("design.formula.type", call.Column, call.Name switch
            {
                "rows" => "rows takes the table and a window: rows(\"heats\", 24h).",
                "timeIn" => "timeIn takes the asset, a state or category and a window: timeIn(\"CC1\", \"running\", 24h).",
                "meanRepair" => "meanRepair takes the asset and a window: meanRepair(\"FM1\", 30d).",
                _ => $"{call.Name} takes the material and a window: {call.Name}(\"coil\", 7d)."
            });
        if (LiteralText(call.Arguments[0], "the name") is not { } target) return new PoisonNode(call.Column);
        string? detail = null;
        FormulaType type;
        FormulaAggregate aggregate;
        switch (call.Name)
        {
            case "rows":
                if (!Catalog.Tables.ContainsKey(target))
                    return Missing(FormulaPendingSections.Tables, call.Arguments[0].Column, "No table has this name." + Suggest(target, Catalog.Tables.Keys));
                (type, aggregate) = (FormulaType.PlainInteger, FormulaAggregate.Rows);
                break;
            case "timeIn" or "meanRepair":
                if (!Catalog.Assets.TryGetValue(target, out var asset))
                    return Error("design.formula.unknown_reference", call.Arguments[0].Column, "No asset has this id." + Suggest(target, Catalog.Assets.Keys));
                if (call.Name == "timeIn")
                {
                    if (LiteralText(call.Arguments[1], "the state or category") is not { } state) return new PoisonNode(call.Column);
                    if (!asset.States.ContainsKey(state) && !Categories.Contains(state))
                        return Error("design.formula.unknown_reference", call.Arguments[1].Column,
                            $"Use one of {asset.Id}'s states ({string.Join(", ", asset.States.Keys)}) or a category ({string.Join(", ", Categories)}).");
                    detail = state;
                    (type, aggregate) = (FormulaType.Number(Hours), FormulaAggregate.TimeIn);
                }
                else (type, aggregate) = (FormulaType.Number(Minutes), FormulaAggregate.MeanRepair);
                break;
            default:
                if (!Catalog.Materials.TryGetValue(target, out var unit))
                    return Error("design.formula.unknown_reference", call.Arguments[0].Column, "No material has this id." + Suggest(target, Catalog.Materials.Keys));
                (type, aggregate) = (FormulaType.Number(Catalog.FieldUnit(unit)), call.Name == "produced" ? FormulaAggregate.Produced : FormulaAggregate.Consumed);
                break;
        }
        if (DurationArgument(call.Arguments[^1], "the window") is not { } window) return new PoisonNode(call.Column);
        int column = call.Column;
        bool isDuration = aggregate is FormulaAggregate.TimeIn or FormulaAggregate.MeanRepair;
        double toUnit = aggregate == FormulaAggregate.TimeIn ? 3600 : 60; // the context answers durations in seconds
        return new CallNode(type, column, [window], (f, v) =>
        {
            if (v[0].Number <= 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the window must be longer than 0."));
            double? value = f.Context.Aggregate(aggregate, target, detail, TimeSpan.FromSeconds(v[0].Number));
            if (value is not { } number)
                return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: there is nothing to aggregate in the window yet. Add a fallback with else."));
            return FormulaValue.Of(isDuration ? number / toUnit : number);
        });
    }
}
