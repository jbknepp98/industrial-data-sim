using System.Globalization;
using System.Text.RegularExpressions;

namespace IndustrialDataSim.Core.Formula;

/// <summary>
/// The function library. Every function is deterministic: random draws come from a
/// stream keyed by the design seed, the formula, the call and the context's time
/// bucket (<see cref="FormulaFrame.Random"/>), and stateful calls keep their memory in
/// the context's <see cref="FormulaStateStore"/>. Names, signatures and units are
/// documented in docs/plant-design-format.md ("Formulas").
/// </summary>
internal static partial class FormulaFunctions
{
    /// <summary>Every function name, for suggestions and docs.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "min", "max", "clamp", "abs", "round", "floor", "ceil", "sqrt", "exp", "ln", "pow",
        "lerp", "smoothstep", "ramp", "step", "between", "cycle", "drift",
        "noise", "uniform", "normal", "lognormal", "choice", "weighted",
        "if", "oneOf", "minutesInState", "previous", "sumLast", "format", "id"
    ];

    /// <summary>Binds a call to a library function, or returns null when the name is not one.</summary>
    public static FormulaNode? Bind(FormulaBinder binder, CallSyntax call)
    {
        if (!Names.Contains(call.Name)) return null;
        var arity = Arity(call.Name);
        if (call.Arguments.Count < arity.Minimum || call.Arguments.Count > arity.Maximum)
            return binder.Error("design.formula.type", call.Column, $"{call.Name} takes {arity.Text}.");
        return call.Name switch
        {
            "previous" => Previous(binder, call),
            "sumLast" => SumLast(binder, call),
            "minutesInState" => MinutesInState(binder, call),
            "cycle" => Cycle(binder, call),
            "format" => Format(binder, call),
            "id" => Id(binder, call),
            "round" => Round(binder, call),
            "pow" => Pow(binder, call),
            "ramp" or "step" => Timed(binder, call),
            _ => BindEvaluated(binder, call, call.Arguments.Select(binder.Bind).ToList())
        };
    }

    private static (int Minimum, int Maximum, string Text) Arity(string name) => name switch
    {
        "min" or "max" => (2, 16, "2 to 16 values"),
        "choice" => (1, 32, "1 to 32 values"),
        "weighted" => (2, 32, "value and weight pairs: weighted(\"a\", 3, \"b\", 1)"),
        "oneOf" => (2, 33, "a value and 1 to 32 candidates: oneOf(op.phase, \"melt\", \"refine\")"),
        "format" => (1, 9, "a pattern in quotes and up to 8 values: format(\"H{0:000000}\", n)"),
        "clamp" or "lerp" or "smoothstep" or "between" or "ramp" or "if" => (3, 3, "3 arguments"),
        "round" => (1, 2, "a value and optionally the number of decimals (-6 to 6)"),
        "uniform" or "normal" or "lognormal" or "pow" or "previous" or "sumLast" or "cycle" => (2, 2, "2 arguments"),
        _ => (1, 1, "1 argument")
    };

    private static FormulaNode Number(FormulaBinder binder, FormulaNode node, string function)
    {
        if (FormulaBinder.IsPoison(node) || node.Type.Kind == FormulaKind.Number) return node;
        return binder.Error("design.formula.type", node.Column, $"{function} needs a number here, but this is {node.Type.Explain()}.");
    }

    private static bool IsPlain(FormulaNode node) => node.Type.Unit is null || node.Type.Unit.IsCancelled;

    /// <summary>Unifies several arguments to one type (the first argument's unit).</summary>
    private static (List<FormulaNode> Nodes, FormulaType Type)? UnifyAll(FormulaBinder binder, IReadOnlyList<FormulaNode> nodes, int column, string what)
    {
        if (FormulaBinder.IsPoison([.. nodes])) return null;
        var result = new List<FormulaNode> { nodes[0] };
        var type = nodes[0].Type;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (binder.Unify(result[0], nodes[i], column, what) is not { } pair) return null;
            result[0] = pair.Left;
            result.Add(pair.Right);
            type = pair.Type with { IsInteger = type.IsInteger && pair.Type.IsInteger };
        }
        // Earlier nodes may need the final unit when a later one decided it (plain then MW).
        for (int i = 1; i < result.Count; i++)
            if (binder.Unify(result[0], result[i], column, what) is { } pair) result[i] = pair.Right;
        return (result, type);
    }

    private static FormulaNode BindEvaluated(FormulaBinder binder, CallSyntax call, List<FormulaNode> args)
    {
        string name = call.Name;
        int column = call.Column;
        if (FormulaBinder.IsPoison([.. args])) return new PoisonNode(column);
        switch (name)
        {
            case "min" or "max":
            {
                foreach (var arg in args) if (Number(binder, arg, name) is PoisonNode) return new PoisonNode(column);
                if (UnifyAll(binder, args, column, $"the values of {name}") is not ({ } nodes, { } type)) return new PoisonNode(column);
                bool isMin = name == "min";
                return new CallNode(type, column, nodes, (_, v) => FormulaValue.Of(isMin ? v.Min(x => x.Number) : v.Max(x => x.Number)));
            }
            case "clamp" or "between":
            {
                foreach (var arg in args) if (Number(binder, arg, name) is PoisonNode) return new PoisonNode(column);
                if (UnifyAll(binder, args, column, $"the values of {name}") is not ({ } nodes, { } type)) return new PoisonNode(column);
                if (name == "between")
                    return new CallNode(FormulaType.Boolean, column, nodes, (_, v) => FormulaValue.Of(v[0].Number >= v[1].Number && v[0].Number <= v[2].Number));
                return new CallNode(type, column, nodes, (_, v) => v[1].Number > v[2].Number
                    ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: clamp needs its low limit at or below its high limit."))
                    : FormulaValue.Of(Math.Clamp(v[0].Number, v[1].Number, v[2].Number)));
            }
            case "abs" or "floor" or "ceil":
            {
                var x = Number(binder, args[0], name);
                if (x is PoisonNode) return x;
                Func<double, double> apply = name == "abs" ? Math.Abs : name == "floor" ? Math.Floor : Math.Ceiling;
                return new CallNode(x.Type with { IsInteger = name != "abs" || x.Type.IsInteger }, column, [x], (_, v) => FormulaValue.Of(apply(v[0].Number)));
            }
            case "sqrt":
            {
                var x = Number(binder, args[0], name);
                if (x is PoisonNode) return x;
                FormulaUnit? unit = x.Type.Unit;
                if (unit is { IsCancelled: false } u)
                {
                    if (FormulaUnit.SquareRoot(u) is { } root) unit = root;
                    else if (u.Dimension.Values.All(e => e % 2 == 0))
                    {
                        // sqrt of m2 or ft2: take the root in SI units (m).
                        x = new ScaleNode(FormulaType.Number(FormulaUnits.BaseUnit(u.Dimension)), x, u.Factor, 0);
                        unit = FormulaUnits.BaseUnit(u.Dimension.ToDictionary(d => d.Key, d => d.Value / 2));
                    }
                    else return binder.Error("design.formula.unit", x.Column, $"sqrt of {u.Explain()} is not a unit. Take sqrt of a plain number or of a squared quantity such as an area.");
                }
                return new CallNode(FormulaType.Number(unit), column, [x], (_, v) => v[0].Number < 0
                    ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: sqrt of a negative number."))
                    : FormulaValue.Of(Math.Sqrt(v[0].Number)));
            }
            case "exp" or "ln":
            {
                var x = Number(binder, args[0], name);
                if (x is PoisonNode) return x;
                if (!IsPlain(x)) return binder.Error("design.formula.unit", x.Column, $"{name} needs a plain number, but this is {x.Type.Explain()}. Divide by a unit first, for example x / 1 [bar].");
                bool isLn = name == "ln";
                return new CallNode(FormulaType.Plain, column, [x], (_, v) => isLn && v[0].Number <= 0
                    ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: ln of a number at or below zero."))
                    : FormulaValue.Of(isLn ? Math.Log(v[0].Number) : Math.Exp(v[0].Number)));
            }
            case "lerp":
            {
                if (UnifyAll(binder, [Number(binder, args[0], name), Number(binder, args[1], name)], column, "the two ends of lerp") is not ({ } nodes, { } type)) return new PoisonNode(column);
                var t = Number(binder, args[2], name);
                if (t is PoisonNode) return t;
                if (!IsPlain(t)) return binder.Error("design.formula.unit", t.Column, "The third argument of lerp is a fraction (0 to 1) without a unit, such as op.progress.");
                return new CallNode(type with { IsInteger = false }, column, [nodes[0], nodes[1], t], (_, v) => FormulaValue.Of(v[0].Number + (v[1].Number - v[0].Number) * v[2].Number));
            }
            case "smoothstep":
            {
                foreach (var arg in args) if (Number(binder, arg, name) is PoisonNode) return new PoisonNode(column);
                if (UnifyAll(binder, args, column, "the values of smoothstep") is not ({ } nodes, _)) return new PoisonNode(column);
                return new CallNode(FormulaType.Plain, column, nodes, (_, v) =>
                {
                    var (e0, e1, x) = (v[0].Number, v[1].Number, v[2].Number);
                    if (e0 == e1) return FormulaValue.Of(x < e0 ? 0 : 1);
                    double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
                    return FormulaValue.Of(t * t * (3 - 2 * t));
                });
            }
            case "drift":
            {
                var rate = Number(binder, args[0], name);
                if (rate is PoisonNode) return rate;
                return new CallNode(rate.Type with { IsInteger = false }, column, [rate], (f, v) => FormulaValue.Of(v[0].Number * (f.Context.Now - f.Context.Start).TotalDays));
            }
            case "noise":
            {
                var amount = Number(binder, args[0], name);
                if (amount is PoisonNode) return amount;
                int slot = binder.NextSlot();
                return new CallNode(amount.Type with { IsInteger = false }, column, [amount], (f, v) => FormulaValue.Of(v[0].Number * f.Random(slot).Gaussian()));
            }
            case "uniform" or "normal" or "lognormal":
            {
                foreach (var arg in args) if (Number(binder, arg, name) is PoisonNode) return new PoisonNode(column);
                if (UnifyAll(binder, args, column, $"the arguments of {name}") is not ({ } nodes, { } type)) return new PoisonNode(column);
                int slot = binder.NextSlot();
                return new CallNode(type with { IsInteger = false }, column, nodes, (f, v) => Draw(name, v[0].Number, v[1].Number, f.Random(slot), column));
            }
            case "choice":
            {
                if (UnifyAll(binder, args, column, "the choices") is not ({ } nodes, { } type)) return new PoisonNode(column);
                int slot = binder.NextSlot();
                return new CallNode(type, column, nodes, (f, v) => v[f.Random(slot).Integer(0, v.Length - 1)]);
            }
            case "weighted":
            {
                if (args.Count % 2 != 0) return binder.Error("design.formula.type", column, "weighted takes value and weight pairs: weighted(\"a\", 3, \"b\", 1).");
                var values = args.Where((_, i) => i % 2 == 0).ToList();
                var weights = args.Where((_, i) => i % 2 == 1).ToList();
                foreach (var weight in weights)
                    if (Number(binder, weight, name) is PoisonNode || !IsPlain(weight))
                        return binder.Error("design.formula.type", weight.Column, "Each weight of weighted is a plain number, for example 3.");
                if (UnifyAll(binder, values, column, "the values of weighted") is not ({ } nodes, { } type)) return new PoisonNode(column);
                int slot = binder.NextSlot(), count = nodes.Count;
                return new CallNode(type, column, [.. nodes, .. weights], (f, v) =>
                {
                    double total = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (v[count + i].Number < 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: weights must not be negative."));
                        total += v[count + i].Number;
                    }
                    if (total <= 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: at least one weight must be above zero."));
                    double pick = f.Random(slot).NextDouble() * total;
                    for (int i = 0; i < count; i++)
                    {
                        pick -= v[count + i].Number;
                        if (pick < 0) return v[i];
                    }
                    return v[count - 1];
                });
            }
            case "if":
                return binder.MakeConditional(args[0], args[1], args[2], column);
            case "oneOf":
            {
                if (args[0].Type.Kind is not (FormulaKind.Number or FormulaKind.Text))
                    return binder.Error("design.formula.type", args[0].Column, "oneOf compares a number or a text with candidates.");
                for (int i = 1; i < call.Arguments.Count; i++) binder.CheckChoice(args[0], call.Arguments[i]);
                if (UnifyAll(binder, args, column, "the value and candidates of oneOf") is not ({ } nodes, _)) return new PoisonNode(column);
                return new CallNode(FormulaType.Boolean, column, nodes, (_, v) =>
                    FormulaValue.Of(v.Skip(1).Any(c => v[0].Kind == FormulaValueKind.Number ? c.Number == v[0].Number : string.Equals(c.Text, v[0].Text, StringComparison.Ordinal))));
            }
            default:
                return binder.Error("design.formula.unknown_reference", column, "There is no function with this name.");
        }
    }

    /// <summary>
    /// Random draws. <see cref="Plant.PlantRandom.Gaussian"/> is a sum of four uniforms, so a
    /// normal draw stays within about 3.5 standard deviations: no absurd outliers in a demo.
    /// </summary>
    private static FormulaValue Draw(string name, double a, double b, Plant.PlantRandom random, int column)
    {
        switch (name)
        {
            case "uniform":
                if (a > b) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: uniform needs its low value at or below its high value."));
                return FormulaValue.Of(random.Uniform(a, b));
            case "normal":
                if (b < 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: normal needs a standard deviation at or above zero."));
                return FormulaValue.Of(a + b * random.Gaussian());
            default:
                // lognormal(mean, sd): the mean and standard deviation of the result itself.
                if (a <= 0 || b < 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: lognormal needs a mean above zero and a standard deviation at or above zero."));
                double sigma2 = Math.Log(1 + b * b / (a * a));
                double mu = Math.Log(a) - sigma2 / 2;
                return FormulaValue.Of(Math.Exp(mu + Math.Sqrt(sigma2) * random.Gaussian()));
        }
    }

    private static FormulaNode Round(FormulaBinder binder, CallSyntax call)
    {
        var x = Number(binder, binder.Bind(call.Arguments[0]), "round");
        if (x is PoisonNode) return x;
        int digits = 0;
        if (call.Arguments.Count == 2)
        {
            if (FormulaBinder.LiteralNumber(call.Arguments[1]) is not { } d || d != Math.Floor(d) || d < -6 || d > 6)
                return binder.Error("design.formula.type", call.Arguments[1].Column, "The decimals of round are a whole number from -6 to 6, for example round(x, 1) or round(x, -1) for tens.");
            digits = (int)d;
        }
        double scale = Math.Pow(10, digits);
        return new CallNode(x.Type with { IsInteger = digits <= 0 }, call.Column, [x], (_, v) =>
            FormulaValue.Of(Math.Round(v[0].Number * scale, MidpointRounding.AwayFromZero) / scale));
    }

    private static FormulaNode Pow(FormulaBinder binder, CallSyntax call)
    {
        var x = Number(binder, binder.Bind(call.Arguments[0]), "pow");
        if (x is PoisonNode) return x;
        int column = call.Column;
        if (!IsPlain(x))
        {
            if (FormulaBinder.LiteralNumber(call.Arguments[1]) is not { } n || n != Math.Floor(n) || n < -4 || n > 4 || n == 0)
                return binder.Error("design.formula.unit", call.Arguments[1].Column, "A number with a unit can only be raised to a whole power from -4 to 4 written as a number, for example pow(x, 2).");
            return new CallNode(FormulaType.Number(FormulaUnit.Power(x.Type.Unit!, (int)n)), column, [x], (_, v) => FormulaValue.Of(Math.Pow(v[0].Number, n)));
        }
        var exponent = Number(binder, binder.Bind(call.Arguments[1]), "pow");
        if (exponent is PoisonNode) return exponent;
        if (!IsPlain(exponent)) return binder.Error("design.formula.unit", exponent.Column, "The exponent of pow is a plain number.");
        return new CallNode(FormulaType.Number(x.Type.Unit), column, [x, exponent], (_, v) =>
            v[0].Number < 0 && v[1].Number != Math.Floor(v[1].Number)
                ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: a negative number to a fractional power."))
                : FormulaValue.Of(Math.Pow(v[0].Number, v[1].Number)));
    }

    /// <summary>
    /// <c>ramp(from, to, duration)</c> moves from <c>from</c> to <c>to</c> over the first
    /// <c>duration</c> of the asset's current state (or since the plant started, without an
    /// asset); <c>step(duration)</c> is 0 before that time and 1 after.
    /// </summary>
    private static FormulaNode Timed(FormulaBinder binder, CallSyntax call)
    {
        bool ramp = call.Name == "ramp";
        string? asset = binder.Scope.Allowed.HasFlag(FormulaReferences.Self) ? binder.Scope.SelfAsset : null;
        int column = call.Column;
        Func<FormulaFrame, double> elapsedSeconds = asset is null
            ? f => (f.Context.Now - f.Context.Start).TotalSeconds
            : f => f.Context.TimeInState(asset).TotalSeconds;
        if (!ramp)
        {
            if (binder.DurationArgument(call.Arguments[0], "the time of step") is not { } after) return new PoisonNode(column);
            return new CallNode(FormulaType.PlainInteger, column, [after], (f, v) => FormulaValue.Of(elapsedSeconds(f) >= v[0].Number ? 1 : 0));
        }
        var ends = new List<FormulaNode> { Number(binder, binder.Bind(call.Arguments[0]), "ramp"), Number(binder, binder.Bind(call.Arguments[1]), "ramp") };
        var duration = binder.DurationArgument(call.Arguments[2], "the duration of ramp");
        if (duration is null || UnifyAll(binder, ends, column, "the two ends of ramp") is not ({ } nodes, { } type)) return new PoisonNode(column);
        return new CallNode(type with { IsInteger = false }, column, [nodes[0], nodes[1], duration], (f, v) =>
        {
            double t = v[2].Number <= 0 ? 1 : Math.Clamp(elapsedSeconds(f) / v[2].Number, 0, 1);
            return FormulaValue.Of(v[0].Number + (v[1].Number - v[0].Number) * t);
        });
    }

    private static FormulaNode MinutesInState(FormulaBinder binder, CallSyntax call)
    {
        if (!binder.Scope.Allowed.HasFlag(FormulaReferences.Self) || binder.Scope.SelfAsset is not { } id || !binder.Catalog.Assets.TryGetValue(id, out var asset))
            return binder.Error("design.formula.unknown_reference", call.Column, $"minutesInState is not available in {binder.Scope.Description}: it does not belong to one asset.");
        if (binder.LiteralText(call.Arguments[0], "the state id") is not { } state) return new PoisonNode(call.Column);
        if (!asset.States.ContainsKey(state))
            return binder.Error("design.formula.unknown_reference", call.Arguments[0].Column, $"Asset {id} has no state with this id. Use one of: {string.Join(", ", asset.States.Keys)}.");
        return new ReferenceNode(FormulaType.Number(FormulaBinder.Minutes), call.Column, f =>
            FormulaValue.Of(f.Context.AssetState(id) == state ? f.Context.TimeInState(id).TotalMinutes : 0));
    }

    /// <summary>
    /// <c>previous(x, initial)</c>: x as it was at this formula's previous evaluation
    /// (initial the first time). <c>previous(signal("tag"), initial)</c> reads the tag's last
    /// published sample and is not a same-instant dependency, so it breaks cycles.
    /// </summary>
    private static FormulaNode Previous(FormulaBinder binder, CallSyntax call)
    {
        var initial = binder.Bind(call.Arguments[1]);
        int column = call.Column;
        binder.UsesState = true;
        if (call.Arguments[0] is CallSyntax { Target: null, Name: "signal" } signalCall)
        {
            var last = binder.SignalReference(signalCall, previous: true);
            if (binder.Unify(last, initial, column, "previous and its initial value") is not ({ } l, { } i, { } type)) return new PoisonNode(column);
            return new CallNode(type, column, [l, i], (_, v) => v[0].IsError ? v[1] : v[0], handlesErrors: true);
        }
        var value = binder.Bind(call.Arguments[0]);
        if (binder.Unify(value, initial, column, "previous and its initial value") is not ({ } current, { } start, { } unified)) return new PoisonNode(column);
        int slot = binder.NextSlot();
        return new CallNode(unified, column, [current, start], (f, v) =>
            v[1].IsError ? v[1] : f.Context.State.Previous(f.StateKey(slot), f.Context.Now.UtcTicks, v[0], v[1]), handlesErrors: true);
    }

    /// <summary><c>sumLast(x, window)</c>: the sum of x over this formula's evaluations within a fixed window (at most 24 h and 4096 samples).</summary>
    private static FormulaNode SumLast(FormulaBinder binder, CallSyntax call)
    {
        var x = Number(binder, binder.Bind(call.Arguments[0]), "sumLast");
        int column = call.Column;
        binder.UsesState = true;
        double? seconds = call.Arguments[1] switch
        {
            DurationSyntax duration => duration.Seconds,
            NumberSyntax { UnitText: { } unitText } number when binder.Catalog.BracketUnit(unitText, out _) is { IsTime: true } unit => number.Value * unit.Factor,
            _ => null
        };
        if (seconds is not { } windowSeconds || windowSeconds <= 0 || windowSeconds > FormulaLimits.MaximumWindow.TotalSeconds)
            return binder.Error("design.formula.type", call.Arguments[1].Column, "The window of sumLast is a written duration above 0 and at most 24h, for example 1h.");
        if (x is PoisonNode) return x;
        int slot = binder.NextSlot();
        long windowTicks = (long)(windowSeconds * TimeSpan.TicksPerSecond);
        return new CallNode(x.Type, column, [x], (f, v) =>
            FormulaValue.Of(f.Context.State.SumLast(f.StateKey(slot), f.Context.Now.UtcTicks, v[0].Number, windowTicks, f)));
    }

    /// <summary><c>cycle(period, shape)</c>: a wave from -1 to 1 aligned to UTC time, so a 1d cycle peaks at the same hour every day.</summary>
    private static FormulaNode Cycle(FormulaBinder binder, CallSyntax call)
    {
        var period = binder.DurationArgument(call.Arguments[0], "the period of cycle");
        string? shape = binder.LiteralText(call.Arguments[1], "the shape (\"sine\", \"triangle\" or \"square\")");
        if (shape is not null and not ("sine" or "triangle" or "square"))
            return binder.Error("design.formula.type", call.Arguments[1].Column, "The shape of cycle is \"sine\", \"triangle\" or \"square\".");
        if (period is null || shape is null) return new PoisonNode(call.Column);
        int column = call.Column;
        return new CallNode(FormulaType.Plain, column, [period], (f, v) =>
        {
            if (v[0].Number <= 0) return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the period of cycle must be longer than 0."));
            double seconds = f.Context.Now.UtcTicks / (double)TimeSpan.TicksPerSecond;
            double phase = seconds / v[0].Number % 1.0;
            return FormulaValue.Of(shape switch
            {
                "sine" => Math.Sin(2 * Math.PI * phase),
                "square" => phase < 0.5 ? 1 : -1,
                _ => phase < 0.25 ? 4 * phase : phase < 0.75 ? 2 - 4 * phase : 4 * phase - 4
            });
        });
    }

    /// <summary>Placeholders {0} to {7}, optionally with a numeric format of digits (000.0, #,##0) or F0-F6 / N0-N6; {{ and }} are literal braces.</summary>
    [GeneratedRegex(@"^(?:[^{}]|\{\{|\}\}|\{[0-7](?::(?:[0#.,]{1,12}|[FfNn][0-6]))?\})*$", RegexOptions.CultureInvariant)]
    private static partial Regex FormatPattern();

    [GeneratedRegex(@"\{([0-7])", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    private static FormulaNode Format(FormulaBinder binder, CallSyntax call)
    {
        if (binder.LiteralText(call.Arguments[0], "the format pattern") is not { } pattern) return new PoisonNode(call.Column);
        int count = call.Arguments.Count - 1;
        if (pattern.Length > 200 || !FormatPattern().IsMatch(pattern))
            return binder.Error("design.formula.type", call.Arguments[0].Column,
                "Use a pattern of up to 200 characters with placeholders {0} to {7}, optionally formatted as digits ({0:000000}, {0:0.0}, {0:#,##0}) or F0-F6 / N0-N6; write {{ and }} for literal braces.");
        foreach (Match match in Placeholder().Matches(pattern.Replace("{{", "", StringComparison.Ordinal)))
            if (match.Groups[1].Value[0] - '0' >= count)
                return binder.Error("design.formula.type", call.Arguments[0].Column, $"The pattern uses a placeholder beyond the {count} value(s) given.");
        var args = call.Arguments.Skip(1).Select(binder.Bind).ToList();
        if (FormulaBinder.IsPoison([.. args])) return new PoisonNode(call.Column);
        foreach (var arg in args)
            if (arg.Type.Kind is not (FormulaKind.Number or FormulaKind.Text))
                return binder.Error("design.formula.type", arg.Column, "format takes numbers and text; compare a condition to choose text instead.");
        int column = call.Column;
        return new CallNode(FormulaType.Text, column, args, (_, v) =>
        {
            object[] values = v.Select(x => x.Kind == FormulaValueKind.Number ? (object)x.Number : x.Text ?? "").ToArray();
            string text;
            try
            {
                text = string.Format(CultureInfo.InvariantCulture, pattern, values);
            }
            catch (FormatException)
            {
                // The pattern was validated when the design loaded; this guard only keeps evaluation exception-free.
                return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the format pattern could not be applied."));
            }
            return text.Length > FormulaLimits.MaximumTextLength
                ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: formatted text is longer than {FormulaLimits.MaximumTextLength} characters."))
                : FormulaValue.Of(text);
        });
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_-]{0,11}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPrefix();

    private static FormulaNode Id(FormulaBinder binder, CallSyntax call)
    {
        if (!binder.Scope.Allowed.HasFlag(FormulaReferences.Ids))
            return binder.Error("design.formula.unknown_reference", call.Column, $"id() is not available in {binder.Scope.Description}: new keys are allocated only by rules and demand.");
        if (binder.LiteralText(call.Arguments[0], "the prefix") is not { } prefix) return new PoisonNode(call.Column);
        if (!IdPrefix().IsMatch(prefix))
            return binder.Error("design.formula.type", call.Arguments[0].Column, "Use a prefix of 1-12 letters, digits, '_' or '-' starting with a letter, for example \"WO\" or \"DEV-\".");
        return new ReferenceNode(FormulaType.Text, call.Column, f => FormulaValue.Of(f.Context.NextId(prefix)));
    }
}
