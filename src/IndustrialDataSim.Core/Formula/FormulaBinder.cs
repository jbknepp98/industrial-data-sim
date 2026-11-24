using System.Globalization;

namespace IndustrialDataSim.Core.Formula;

/// <summary>
/// Turns a parsed formula into a typed tree: resolves every name against the field's
/// <see cref="IFormulaScope"/>, checks kinds and units, inserts unit conversions and
/// records signal dependencies. Problems are collected (up to
/// <see cref="MaximumDiagnostics"/> per formula) and a failed sub-expression becomes a
/// <see cref="PoisonNode"/> so one mistake is reported once, not again by every parent.
///
/// Unit rules, in short: a plain number (<c>150</c>) takes the unit of what it is
/// combined with, except that it never silently becomes a duration (write <c>20m</c>;
/// a literal 0 is allowed). <c>+</c>, <c>-</c>, <c>%</c>, comparisons and the branches of a
/// conditional need the same dimension and convert to the left unit; <c>*</c> and
/// <c>/</c> combine units; units that cancel give a dimensionless number.
/// </summary>
internal sealed partial class FormulaBinder
{
    public const int MaximumDiagnostics = 8;

    private readonly IFormulaScope scope;
    private readonly string path;
    private readonly List<FormulaDiagnostic> diagnostics;
    private int nextSlot;

    public FormulaBinder(IFormulaScope scope, string path, List<FormulaDiagnostic> diagnostics)
    {
        this.scope = scope;
        this.path = path;
        this.diagnostics = diagnostics;
    }

    public IFormulaScope Scope => scope;

    public FormulaCatalog Catalog => scope.Catalog;

    /// <summary>Signals read at the same instant, in order of appearance.</summary>
    public List<FormulaSignalReference> SignalReferences { get; } = [];

    /// <summary>A new call slot for a random or stateful call (stable: assigned in text order).</summary>
    public int NextSlot() => nextSlot++;

    /// <summary>
    /// True once the formula uses <c>previous()</c> or <c>sumLast()</c>: its value depends on
    /// its earlier evaluations. The engine evaluates such a signal along its own sample grid
    /// (DesignSignals.cs) so the value stays a function of the instant.
    /// </summary>
    public bool UsesState { get; set; }

    /// <summary>True once the formula reads <c>row.*</c> (an update rule whose key reads the row visits every row).</summary>
    public bool UsesRow { get; set; }

    /// <summary>Tables the formula reads with <c>lookup()</c> (any row, by key): the engine keeps their rows.</summary>
    public HashSet<string> LookupTables { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The columns the formula reads as <c>row.*</c>. A snapshot keeps only these (and the
    /// columns other formulas read with lookup() or latest()) of rows it keeps for existence alone.
    /// </summary>
    public HashSet<string> RowColumns { get; } = new(StringComparer.Ordinal);

    /// <summary>Table columns the formula reads with <c>lookup()</c> or <c>latest()</c>.</summary>
    public HashSet<FormulaColumnRead> TableColumnReads { get; } = [];

    /// <summary>Records a problem and returns a poison node in its place.</summary>
    public FormulaNode Error(string code, int column, string message)
    {
        if (diagnostics.Count < MaximumDiagnostics) diagnostics.Add(new(code, path, column, message));
        return new PoisonNode(column);
    }

    /// <summary>
    /// Records a name that is not in the catalog. When its section is still pending (a
    /// staged design that has not written it yet) the code is
    /// <c>design.formula.pending_reference</c>, which partial validation defers;
    /// otherwise it is <c>design.formula.unknown_reference</c>.
    /// </summary>
    public FormulaNode Missing(FormulaPendingSections section, int column, string message) =>
        Error((Catalog.Pending & section) != 0 ? "design.formula.pending_reference" : "design.formula.unknown_reference", column, message);

    public static bool IsPoison(params FormulaNode[] nodes) => nodes.Any(n => n is PoisonNode);

    // ---------------------------------------------------------------- expressions

    public FormulaNode Bind(FormulaSyntax syntax) => syntax switch
    {
        NumberSyntax number => BindNumber(number),
        DurationSyntax duration => new ConstantNode(FormulaType.Number(FormulaUnit.Of(FormulaUnits.Atoms["s"])), duration.Column, FormulaValue.Of(duration.Seconds)),
        TextSyntax text => new ConstantNode(FormulaType.Text, text.Column, FormulaValue.Of(text.Value)),
        BooleanSyntax boolean => new ConstantNode(FormulaType.Boolean, boolean.Column, FormulaValue.Of(boolean.Value)),
        NameSyntax name => BindName(name),
        MemberSyntax member => BindMember(member),
        CallSyntax call => call.Target is null ? BindFreeCall(call) : BindMethodCall(call),
        UnarySyntax unary => BindUnary(unary),
        BinarySyntax binary => BindBinary(binary),
        ConditionalSyntax conditional => BindConditional(conditional),
        _ => Error("design.formula.syntax", syntax.Column, "This part of the formula is not supported.")
    };

    private FormulaNode BindNumber(NumberSyntax number)
    {
        if (number.UnitText is null)
            return new ConstantNode(FormulaType.Number(null, number.IsInteger), number.Column, FormulaValue.Of(number.Value));
        var unit = Catalog.BracketUnit(number.UnitText, out string? problem);
        if (unit is null) return Error("design.formula.unit", number.UnitColumn, problem ?? "This unit is not known.");
        return new ConstantNode(FormulaType.Number(unit, number.IsInteger), number.Column, FormulaValue.Of(number.Value));
    }

    private FormulaNode BindUnary(UnarySyntax unary)
    {
        var operand = Bind(unary.Operand);
        if (IsPoison(operand)) return operand;
        if (unary.Operator == "not")
        {
            if (operand.Type.Kind != FormulaKind.Boolean)
                return Error("design.formula.type", unary.Column, $"not needs true or false, but this is {operand.Type.Explain()}.");
            return new CallNode(FormulaType.Boolean, unary.Column, [operand], (_, v) => FormulaValue.Of(!v[0].Boolean));
        }
        if (operand.Type.Kind != FormulaKind.Number)
            return Error("design.formula.type", unary.Column, $"'-' needs a number, but this is {operand.Type.Explain()}.");
        return new CallNode(operand.Type, unary.Column, [operand], (_, v) => FormulaValue.Of(-v[0].Number));
    }

    private FormulaNode BindConditional(ConditionalSyntax conditional)
    {
        var condition = Bind(conditional.Condition);
        var then = Bind(conditional.Then);
        var otherwise = Bind(conditional.Otherwise);
        return MakeConditional(condition, then, otherwise, conditional.Column);
    }

    /// <summary>
    /// <c>c ? a : b</c> and <c>if(c, a, b)</c>. Both branches are evaluated (stateful calls
    /// see every instant); an error in the branch not chosen is discarded.
    /// </summary>
    public FormulaNode MakeConditional(FormulaNode condition, FormulaNode then, FormulaNode otherwise, int column)
    {
        if (IsPoison(condition, then, otherwise)) return new PoisonNode(column);
        if (condition.Type.Kind != FormulaKind.Boolean)
            return Error("design.formula.type", condition.Column, $"A condition must be true or false, but this is {condition.Type.Explain()}. Compare it, for example x > 0.");
        var unified = Unify(then, otherwise, column, "the two results of a conditional");
        if (unified is not { } pair) return new PoisonNode(column);
        return new CallNode(pair.Type, column, [condition, pair.Left, pair.Right], (_, v) =>
            v[0].IsError ? v[0] : v[0].Boolean ? v[1] : v[2], handlesErrors: true);
    }

    private FormulaNode BindBinary(BinarySyntax binary)
    {
        var left = Bind(binary.Left);
        var right = Bind(binary.Right);
        if (IsPoison(left, right)) return new PoisonNode(binary.Column);
        return binary.Operator switch
        {
            "and" or "or" => BindLogic(binary.Operator, left, right, binary.Column),
            "+" or "-" => BindAdditive(binary.Operator, left, right, binary.Column),
            "*" or "/" => BindMultiplicative(binary.Operator, left, right, binary.Column),
            "%" => BindModulo(left, right, binary.Column),
            _ => BindComparison(binary.Operator, left, right, binary.Column, binary.Left, binary.Right)
        };
    }

    private FormulaNode BindLogic(string op, FormulaNode left, FormulaNode right, int column)
    {
        foreach (var side in new[] { left, right })
            if (side.Type.Kind != FormulaKind.Boolean)
                return Error("design.formula.type", side.Column, $"{op} joins conditions that are true or false, but this is {side.Type.Explain()}. Compare it, for example x > 0.");
        bool isAnd = op == "and";
        // Both sides are always evaluated. A definite answer (false for and, true for or)
        // wins over an error on the other side; otherwise an error propagates.
        return new CallNode(FormulaType.Boolean, column, [left, right], (_, v) =>
        {
            if (isAnd && v.Any(x => !x.IsError && !x.Boolean)) return FormulaValue.Of(false);
            if (!isAnd && v.Any(x => !x.IsError && x.Boolean)) return FormulaValue.Of(true);
            return v.FirstOrDefault(x => x.IsError) is { IsError: true } error ? error : FormulaValue.Of(isAnd);
        }, handlesErrors: true);
    }

    private FormulaNode BindAdditive(string op, FormulaNode left, FormulaNode right, int column)
    {
        var (l, r) = (left.Type, right.Type);
        if (op == "+" && l.Kind == FormulaKind.Text && r.Kind == FormulaKind.Text)
            return new CallNode(FormulaType.Text, column, [left, right], (_, v) =>
                v[0].Text!.Length + v[1].Text!.Length > FormulaLimits.MaximumTextLength
                    ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: joined text is longer than {FormulaLimits.MaximumTextLength} characters."))
                    : FormulaValue.Of(v[0].Text + v[1].Text));
        if (l.Kind == FormulaKind.Timestamp || r.Kind == FormulaKind.Timestamp)
            return BindTimestampArithmetic(op, left, right, column);
        if (l.Kind != FormulaKind.Number || r.Kind != FormulaKind.Number)
            return Error("design.formula.type", column, l.Kind == FormulaKind.Text || r.Kind == FormulaKind.Text
                ? "+ joins text only with text. To put a number into text use format(\"{0:0.0}\", x)."
                : $"{op} needs two numbers, but got {l.Explain()} and {r.Explain()}.");
        if (Unify(left, right, column, $"both sides of {op}") is not { } pair) return new PoisonNode(column);
        bool subtract = op == "-";
        return new CallNode(pair.Type, column, [pair.Left, pair.Right], (_, v) => FormulaValue.Of(subtract ? v[0].Number - v[1].Number : v[0].Number + v[1].Number));
    }

    private FormulaNode BindTimestampArithmetic(string op, FormulaNode left, FormulaNode right, int column)
    {
        var (l, r) = (left.Type, right.Type);
        if (op == "-" && l.Kind == FormulaKind.Timestamp && r.Kind == FormulaKind.Timestamp)
            return new CallNode(FormulaType.Number(Seconds), column, [left, right], (_, v) => FormulaValue.Of((v[0].Ticks - v[1].Ticks) / (double)TimeSpan.TicksPerSecond));
        var (time, span) = l.Kind == FormulaKind.Timestamp ? (left, right) : (right, left);
        if ((op == "-" && span == left) || !span.Type.IsDuration)
            return Error("design.formula.type", column, "A timestamp takes + or - a duration (time.now + 2h), and two timestamps subtract to a duration.");
        var seconds = Convert(span, Seconds);
        bool subtract = op == "-";
        return new CallNode(FormulaType.Timestamp, column, [time, seconds], (_, v) =>
        {
            double ticks = v[0].Ticks + (subtract ? -1 : 1) * v[1].Number * TimeSpan.TicksPerSecond;
            return ticks is < 0 or > 3155378975999999999
                ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: the timestamp falls outside the years 1-9999."))
                : FormulaValue.Of(new DateTimeOffset((long)Math.Round(ticks), TimeSpan.Zero));
        });
    }

    private FormulaNode BindMultiplicative(string op, FormulaNode left, FormulaNode right, int column)
    {
        if (left.Type.Kind != FormulaKind.Number || right.Type.Kind != FormulaKind.Number)
            return Error("design.formula.type", column, $"{op} needs two numbers, but got {left.Type.Explain()} and {right.Type.Explain()}.");
        bool divide = op == "/";
        FormulaUnit? unit = (left.Type.Unit, right.Type.Unit) switch
        {
            (null, null) => null,
            ({ } l, null) => l,
            (null, { } r) => divide ? FormulaUnit.Power(r, -1) : r,
            ({ } l, { } r) => divide ? FormulaUnit.Divide(l, r) : FormulaUnit.Multiply(l, r)
        };
        bool integer = !divide && left.Type.IsInteger && right.Type.IsInteger;
        FormulaNode node = new CallNode(FormulaType.Number(unit, integer), column, [left, right], (_, v) =>
        {
            if (!divide) return FormulaValue.Of(v[0].Number * v[1].Number);
            if (v[1].Number == 0)
                return FormulaValue.Fail(FormattableString.Invariant($"Column {column}: division by zero. Guard the divisor (x > 0 ? a / x : 0) or add a fallback with else."));
            return FormulaValue.Of(v[0].Number / v[1].Number);
        });
        return Normalize(node);
    }

    /// <summary>
    /// Units whose dimensions cancel but whose atoms differ (<c>h/s</c>, <c>kg/t</c>) are
    /// folded into a dimensionless number by multiplying by their factor, so
    /// <c>timeIn(...) / 24h</c> is a true fraction.
    /// </summary>
    private static FormulaNode Normalize(FormulaNode node)
    {
        var unit = node.Type.Unit;
        if (unit is null || unit.IsCancelled || !unit.IsDimensionless) return node;
        if (unit.Terms.All(t => t.Atom.Dimension.Count == 0)) return node; // % and ppm stay as written
        return new ScaleNode(FormulaType.Number(FormulaUnit.Cancelled), node, unit.Factor, 0);
    }

    private FormulaNode BindModulo(FormulaNode left, FormulaNode right, int column)
    {
        if (left.Type.Kind != FormulaKind.Number || right.Type.Kind != FormulaKind.Number)
            return Error("design.formula.type", column, $"% needs two numbers, but got {left.Type.Explain()} and {right.Type.Explain()}.");
        if (Unify(left, right, column, "both sides of %") is not { } pair) return new PoisonNode(column);
        return new CallNode(pair.Type, column, [pair.Left, pair.Right], (_, v) => v[1].Number == 0
            ? FormulaValue.Fail(FormattableString.Invariant($"Column {column}: remainder after division by zero. Guard the divisor."))
            : FormulaValue.Of(v[0].Number - v[1].Number * Math.Floor(v[0].Number / v[1].Number)));
    }

    private FormulaNode BindComparison(string op, FormulaNode left, FormulaNode right, int column, FormulaSyntax leftSyntax, FormulaSyntax rightSyntax)
    {
        var (l, r) = (left.Type, right.Type);
        bool equality = op is "==" or "!=";
        if (l.Kind != r.Kind)
            return Error("design.formula.type", column, $"{op} compares values of the same kind, but got {l.Explain()} and {r.Explain()}.");
        if (!equality && l.Kind is FormulaKind.Text or FormulaKind.Boolean)
            return Error("design.formula.type", column, $"{op} orders numbers, durations and timestamps only; compare {l.Explain()} with == or !=.");
        if (l.Kind == FormulaKind.Text)
        {
            CheckChoice(left, rightSyntax);
            CheckChoice(right, leftSyntax);
        }
        if (l.Kind == FormulaKind.Number)
        {
            if (Unify(left, right, column, $"both sides of {op}") is not { } pair) return new PoisonNode(column);
            (left, right) = (pair.Left, pair.Right);
        }
        Func<int, bool> test = op switch
        {
            "<" => c => c < 0, "<=" => c => c <= 0, ">" => c => c > 0, ">=" => c => c >= 0, "==" => c => c == 0, _ => c => c != 0
        };
        return new CallNode(FormulaType.Boolean, column, [left, right], (_, v) => FormulaValue.Of(test(Compare(v[0], v[1]))));
    }

    private static int Compare(FormulaValue a, FormulaValue b) => a.Kind switch
    {
        FormulaValueKind.Number => a.Number.CompareTo(b.Number),
        FormulaValueKind.Timestamp => a.Ticks.CompareTo(b.Ticks),
        FormulaValueKind.Boolean => a.Boolean == b.Boolean ? 0 : 1,
        _ => string.CompareOrdinal(a.Text, b.Text) == 0 ? 0 : 1
    };

    /// <summary>
    /// When text with known values (an asset's states, an operation's phases) is
    /// compared with a literal, the literal must be one of those values, so a typo such
    /// as self.state == "runing" is caught when the design loads.
    /// </summary>
    public void CheckChoice(FormulaNode known, FormulaSyntax literal)
    {
        if (known.Type.Choices is not { } choices || literal is not TextSyntax text || choices.Contains(text.Value)) return;
        Error("design.formula.unknown_reference", literal.Column,
            $"{known.Type.ChoicesName} has no such value. Use one of: {string.Join(", ", choices.Where(c => c.Length > 0).Order(StringComparer.Ordinal).Select(c => $"\"{c}\""))}.");
    }

    // ---------------------------------------------------------------- units

    public static FormulaUnit Seconds { get; } = FormulaUnit.Of(FormulaUnits.Atoms["s"]);
    public static FormulaUnit Minutes { get; } = FormulaUnit.Of(FormulaUnits.Atoms["min"]);
    public static FormulaUnit Hours { get; } = FormulaUnit.Of(FormulaUnits.Atoms["h"]);

    /// <summary>A node converted to <paramref name="target"/> (same dimension, checked by the caller).</summary>
    public static FormulaNode Convert(FormulaNode node, FormulaUnit target)
    {
        var unit = node.Type.Unit;
        var type = node.Type with { Unit = target };
        if (unit is null || unit.Symbol == target.Symbol) return new RetypeNode(type, node);
        var (scale, shift) = unit.ConversionTo(target);
        return new ScaleNode(type with { IsInteger = node.Type.IsInteger && scale == 1 && shift == 0 }, node, scale, shift);
    }

    private static bool IsZeroLiteral(FormulaNode node) => node is ConstantNode { Value.Kind: FormulaValueKind.Number, Value.Number: 0 } && node.Type.Unit is null;

    /// <summary>
    /// Brings two values to one type for +, -, %, comparisons, conditionals, min, max and
    /// similar. Numbers convert to the left operand's unit (a plain number adopts the
    /// other's unit); texts merge their known values; other kinds must match exactly.
    /// Returns null after reporting a problem.
    /// </summary>
    public (FormulaNode Left, FormulaNode Right, FormulaType Type)? Unify(FormulaNode left, FormulaNode right, int column, string what)
    {
        if (IsPoison(left, right)) return null;
        var (l, r) = (left.Type, right.Type);
        if (l.Kind != r.Kind)
        {
            Error("design.formula.type", column, $"{Capitalize(what)} must be of the same kind, but got {l.Explain()} and {r.Explain()}.");
            return null;
        }
        if (l.Kind == FormulaKind.Text)
        {
            var choices = l.Choices is not null && r.Choices is not null ? l.Choices.Union(r.Choices).ToHashSet(StringComparer.Ordinal) : null;
            var type = FormulaType.Text with { Choices = choices, ChoicesName = choices is null ? null : l.ChoicesName };
            return (left, right, type);
        }
        if (l.Kind != FormulaKind.Number) return (left, right, l with { Choices = null });
        bool integer = l.IsInteger && r.IsInteger;
        switch (l.Unit, r.Unit)
        {
            case (null, null):
                return (left, right, FormulaType.Number(null, integer));
            case (null, { } unit):
                if (!AdoptOk(left, unit, column)) return null;
                return (new RetypeNode(FormulaType.Number(unit, l.IsInteger), left), right, FormulaType.Number(unit, integer));
            case ({ } unit, null):
                if (!AdoptOk(right, unit, column)) return null;
                return (left, new RetypeNode(FormulaType.Number(unit, r.IsInteger), right), FormulaType.Number(unit, integer));
            case ({ } a, { } b):
                if (a.IsCancelled && b.IsDimensionless) return (new RetypeNode(FormulaType.Number(b, l.IsInteger), left), right, FormulaType.Number(b, integer));
                if (b.IsCancelled && a.IsDimensionless) return (left, new RetypeNode(FormulaType.Number(a, r.IsInteger), right), FormulaType.Number(a, integer));
                if (!a.SameDimension(b))
                {
                    Error("design.formula.unit", column, $"{Capitalize(what)} must measure the same kind of quantity, but got {a.Explain()} and {b.Explain()}. " +
                        (CountHint(b, a, null) ?? CountHint(a, b, null) ?? "Convert with a factor that has units, for example 0.62 [kA/MW]."));
                    return null;
                }
                var converted = Convert(right, a);
                return (left, converted, FormulaType.Number(a, integer && converted.Type.IsInteger));
        }
    }

    /// <summary>A plain number may take any unit except a duration (write 20m, not 20); a literal 0 is fine.</summary>
    private bool AdoptOk(FormulaNode plain, FormulaUnit unit, int column)
    {
        if (!unit.IsTime || IsZeroLiteral(plain)) return true;
        Error("design.formula.unit", plain.Column, "A plain number cannot stand for a duration here; write it with its unit, for example 20m, 2h or 90s.");
        return false;
    }

    /// <summary>
    /// Converts a finished formula to what its field needs (kind, integer, unit). A plain
    /// number takes the field's unit (minutes for a duration); a dimensionless result is
    /// accepted as-is by a %, ratio, count or unknown unit; any other unit must convert.
    /// </summary>
    /// <param name="bodyText">The text of the formula being coerced (without an else fallback), for a concrete rewrite in a unit message; null for none.</param>
    public FormulaNode Coerce(FormulaNode node, FormulaExpectation expected, string? bodyText = null)
    {
        if (IsPoison(node)) return node;
        var type = node.Type;
        string needs = expected.Duration ? "a duration" : expected.Kind switch
        {
            FormulaKind.Boolean => "true or false",
            FormulaKind.Text => "text",
            FormulaKind.Timestamp => "a timestamp",
            FormulaKind.Number when expected.Integer => "an integer",
            FormulaKind.Number => string.IsNullOrEmpty(expected.Unit) ? "a number" : $"a number in {expected.Unit}",
            _ => "a value"
        };
        if (expected.Kind is { } kind && kind != type.Kind)
            return Error("design.formula.type", 1, $"This formula gives {type.Explain()}, but {expected.Description} needs {needs}.");
        if (type.Kind != FormulaKind.Number) return node;
        if (expected.Integer && !type.IsInteger)
            return Error("design.formula.type", 1, $"{Capitalize(expected.Description)} needs an integer. Wrap the value in round(), floor() or ceil().");
        var target = expected.Duration ? Minutes : Catalog.FieldUnit(expected.Unit);
        if (target is null || type.Unit is null) return target is null ? node : new RetypeNode(type with { Unit = target }, node);
        var unit = type.Unit;
        if (unit.IsCancelled)
        {
            bool accepts = target.IsDimensionless || target.Dimension.Keys.All(k => k is FormulaUnits.Amount || k.StartsWith("unit:", StringComparison.Ordinal));
            return accepts ? new RetypeNode(type with { Unit = target }, node)
                : Error("design.formula.unit", 1, $"This formula gives a dimensionless number (its units cancel), but {expected.Description} needs {target.Explain()}. Multiply by a quantity with units, for example x * 1 [{target.Symbol}].");
        }
        if (!unit.SameDimension(target))
            return Error("design.formula.unit", 1, expected.Duration
                ? $"This formula gives {unit.Explain()}, but {expected.Description} needs a duration such as 20m or 2h."
                : $"This formula gives {unit.Explain()}, but {expected.Description} needs {target.Explain()}. " +
                  (CountHint(unit, target, bodyText) ?? "Convert with a factor that has units, for example 0.62 [kA/MW]."));
        return Convert(node, target);
    }

    /// <summary>
    /// The fix when <paramref name="unit"/> differs from <paramref name="target"/> only by one
    /// count unit (each, cells): a ratio such as hours per failure keeps h/each when the count
    /// carries its unit. Says which unit is left over and how to cancel it in the form the
    /// language accepts (a bracket unit always follows a number: 1 [each]), with a rewrite of
    /// <paramref name="bodyText"/> when given. Null when the units differ in another way.
    /// </summary>
    internal static string? CountHint(FormulaUnit unit, FormulaUnit target, string? bodyText)
    {
        foreach (var term in unit.Terms.Where(t => t.Atom.Coarse == IndustrialDataSim.Core.Design.UnitDimension.Count && Math.Abs(t.Exponent) == 1))
        {
            var without = FormulaUnit.Divide(unit, FormulaUnit.Power(FormulaUnit.Of(term.Atom), term.Exponent));
            if (!without.SameDimension(target)) continue;
            string count = term.Atom.Symbol;
            string body = bodyText is null ? "" : bodyText.Trim();
            bool rewrite = body.Length is > 0 and <= 200;
            return term.Exponent < 0
                ? $"It is {without.Explain()} per {count}: the count in the denominator still carries the unit {count}. " +
                  $"To divide by a count, divide by it as a plain number: put the count over 1 [{count}], for example x / (n / 1 [{count}]), " +
                  $"or multiply the whole result by 1 [{count}]. A unit in brackets always follows a number: write 1 [{count}], never [{count}] alone." +
                  (rewrite ? $" Rewrite: ({body}) * 1 [{count}]" : "")
                : $"It is {without.Explain()} times {count}: the result still carries the count unit {count}. Divide it by 1 [{count}] to make the count a plain number. " +
                  $"A unit in brackets always follows a number: write 1 [{count}], never [{count}] alone." +
                  (rewrite ? $" Rewrite: ({body}) / 1 [{count}]" : "");
        }
        return null;
    }

    public static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // ---------------------------------------------------------------- suggestions

    /// <summary>" Did you mean "x"?" for the closest candidate, or empty. Never echoes the misspelled input.</summary>
    public static string Suggest(string name, IEnumerable<string> candidates)
    {
        string? best = null;
        int bestDistance = int.MaxValue;
        foreach (var candidate in candidates.Take(2000))
        {
            int distance = string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase) ? 0 : Distance(name, candidate);
            if (distance < bestDistance) (best, bestDistance) = (candidate, distance);
        }
        return best is not null && bestDistance <= Math.Max(2, name.Length / 3) ? $" Did you mean \"{best}\"?" : "";
    }

    /// <summary>Levenshtein distance, capped for long inputs (names are short).</summary>
    private static int Distance(string a, string b)
    {
        if (a.Length > 128 || b.Length > 128) return int.MaxValue;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) previous[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }

    /// <summary>A literal text argument (names must be literal so the design can be checked when it loads), or null after reporting.</summary>
    public string? LiteralText(FormulaSyntax syntax, string what)
    {
        if (syntax is TextSyntax text) return text.Value;
        Error("design.formula.type", syntax.Column, $"Write {what} as text in quotes, for example \"Melt.EAF1.PowerMW\"; names must be literal so the design can be checked when it loads.");
        return null;
    }

    /// <summary>A literal number (optionally negative) or null.</summary>
    public static double? LiteralNumber(FormulaSyntax syntax) => syntax switch
    {
        NumberSyntax { UnitText: null } number => number.Value,
        UnarySyntax { Operator: "-", Operand: NumberSyntax { UnitText: null } number } => -number.Value,
        _ => null
    };

    public static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);
}
