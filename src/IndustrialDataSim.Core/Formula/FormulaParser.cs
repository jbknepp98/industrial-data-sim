namespace IndustrialDataSim.Core.Formula;

/// <summary>A node of the parsed formula (before names and types are resolved). <see cref="Column"/> is 1-based.</summary>
internal abstract record FormulaSyntax(int Column);

/// <summary>A number, optionally with a unit in brackets (<c>1620 [degC]</c>).</summary>
internal sealed record NumberSyntax(int Column, double Value, bool IsInteger, string? UnitText, int UnitColumn) : FormulaSyntax(Column);

/// <summary>A duration literal such as <c>55m</c>, in seconds.</summary>
internal sealed record DurationSyntax(int Column, double Seconds) : FormulaSyntax(Column);

/// <summary>A text literal.</summary>
internal sealed record TextSyntax(int Column, string Value) : FormulaSyntax(Column);

/// <summary><c>true</c> or <c>false</c>.</summary>
internal sealed record BooleanSyntax(int Column, bool Value) : FormulaSyntax(Column);

/// <summary>A bare name such as <c>self</c> or <c>op</c>.</summary>
internal sealed record NameSyntax(int Column, string Name) : FormulaSyntax(Column);

/// <summary><c>target.name</c>.</summary>
internal sealed record MemberSyntax(int Column, FormulaSyntax Target, string Name) : FormulaSyntax(Column);

/// <summary><c>name(arguments)</c>, or <c>target.name(arguments)</c> when <see cref="Target"/> is set.</summary>
internal sealed record CallSyntax(int Column, FormulaSyntax? Target, string Name, IReadOnlyList<FormulaSyntax> Arguments) : FormulaSyntax(Column);

/// <summary><c>-x</c> or <c>not x</c>.</summary>
internal sealed record UnarySyntax(int Column, string Operator, FormulaSyntax Operand) : FormulaSyntax(Column);

/// <summary>A binary operator, including <c>and</c> and <c>or</c>.</summary>
internal sealed record BinarySyntax(int Column, string Operator, FormulaSyntax Left, FormulaSyntax Right) : FormulaSyntax(Column);

/// <summary><c>condition ? then : otherwise</c>.</summary>
internal sealed record ConditionalSyntax(int Column, FormulaSyntax Condition, FormulaSyntax Then, FormulaSyntax Otherwise) : FormulaSyntax(Column);

/// <summary>A whole formula: its body and the optional run-time fallback after <c>else</c>.</summary>
internal sealed record FormulaTree(FormulaSyntax Body, FormulaSyntax? Fallback, int Nodes, int Depth, int Calls);

/// <summary>
/// Hand-written recursive-descent parser. Grammar, lowest precedence first:
/// <code>
/// formula        := conditional ('else' conditional)?
/// conditional    := or ('?' conditional ':' conditional)?
/// or             := and ('or' and)*
/// and            := not ('and' not)*
/// not            := 'not' not | comparison
/// comparison     := additive (('&lt;'|'&lt;='|'&gt;'|'&gt;='|'=='|'!=') additive)?
/// additive       := multiplicative (('+'|'-') multiplicative)*
/// multiplicative := unary (('*'|'/'|'%') unary)*
/// unary          := '-' unary | postfix
/// postfix        := primary ('.' name ('(' arguments ')')?)*
/// primary        := number unit? | duration | text | 'true' | 'false' | name ('(' arguments ')')? | '(' conditional ')'
/// </code>
/// Nesting is limited while parsing (so hostile input cannot exhaust the stack) and
/// node, depth and call budgets are measured on the finished tree.
/// </summary>
internal sealed class FormulaParser
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal) { "and", "or", "not", "true", "false", "else" };
    private readonly List<Token> tokens;
    private int position;
    private int nesting;
    private int nodes;
    private int calls;

    private FormulaParser(List<Token> tokens) => this.tokens = tokens;

    /// <summary>Parses formula text; throws <see cref="FormulaSyntaxException"/> on the first problem (the compiler catches it).</summary>
    public static FormulaTree Parse(string text)
    {
        if (text.Length > FormulaLimits.MaximumLength)
            throw new FormulaSyntaxException("design.formula.budget", FormulaLimits.MaximumLength + 1,
                FormattableString.Invariant($"A formula may have at most {FormulaLimits.MaximumLength} characters. Move repeated parts into a signal or KPI and reference it."));
        var parser = new FormulaParser(FormulaLexer.Tokenize(text));
        var body = parser.Conditional();
        FormulaSyntax? fallback = null;
        if (parser.IsWord("else"))
        {
            parser.position++;
            fallback = parser.Conditional();
        }
        var end = parser.Current;
        if (parser.IsWord("else")) throw parser.ElseNotAtEnd();
        if (end.Kind != TokenKind.End)
            throw new FormulaSyntaxException("design.formula.syntax", end.Column, end.Kind == TokenKind.Symbol && end.Text == ")"
                ? "This ')' has no matching '('."
                : "Expected an operator or the end of the formula here. Join parts with an operator such as + or and, or separate function arguments with commas.");
        if (parser.nodes > FormulaLimits.MaximumNodes)
            throw new FormulaSyntaxException("design.formula.budget", 1, FormattableString.Invariant($"The formula has more than {FormulaLimits.MaximumNodes} parts. Simplify it or split it into signals or KPIs."));
        int depth = Math.Max(Depth(body), fallback is null ? 0 : Depth(fallback));
        if (depth > FormulaLimits.MaximumDepth)
            throw new FormulaSyntaxException("design.formula.budget", 1, FormattableString.Invariant($"The formula nests more than {FormulaLimits.MaximumDepth} levels deep. Flatten it, for example with min(a, b, c) instead of nested min calls, or split it."));
        if (parser.calls > FormulaLimits.MaximumCalls)
            throw new FormulaSyntaxException("design.formula.budget", 1, FormattableString.Invariant($"The formula makes more than {FormulaLimits.MaximumCalls} function calls (references such as signal() count). Split it into signals or KPIs."));
        return new(body, fallback, parser.nodes, depth, parser.calls);
    }

    /// <summary>
    /// <c>else</c> inside parentheses, inside a call or a second time. Models often write a
    /// fallback per term (<c>(mean(a) else 0) + (mean(b) else 0)</c>); say exactly what to write.
    /// </summary>
    private FormulaSyntaxException ElseNotAtEnd() => new("design.formula.syntax", Current.Column,
        "'else' may appear only once, at the very end of the whole formula, as its single run-time fallback: never inside parentheses, inside a function call or per term. " +
        "Write `mean('A', 1h) - mean('B', 1h) else 14`, not `(mean('A', 1h) else 74) - (mean('B', 1h) else 60)`.");

    private Token Current => tokens[position];

    private bool IsSymbol(string symbol) => Current.Kind == TokenKind.Symbol && Current.Text == symbol;

    private bool IsWord(string word) => Current.Kind == TokenKind.Identifier && Current.Text == word;

    private T Node<T>(T node) where T : FormulaSyntax
    {
        // Stop early on huge inputs; the exact count is checked again after parsing.
        if (++nodes > FormulaLimits.MaximumNodes * 4)
            throw new FormulaSyntaxException("design.formula.budget", node.Column, FormattableString.Invariant($"The formula has more than {FormulaLimits.MaximumNodes} parts. Simplify it or split it into signals or KPIs."));
        return node;
    }

    private void Expect(string symbol, string advice)
    {
        if (!IsSymbol(symbol) && IsWord("else")) throw ElseNotAtEnd();
        if (!IsSymbol(symbol)) throw new FormulaSyntaxException("design.formula.syntax", Current.Column, advice);
        position++;
    }

    /// <summary>Guards recursion: nested parentheses, calls, unary operators and conditionals each add a level.</summary>
    private void Enter(int column)
    {
        if (++nesting > FormulaLimits.MaximumDepth)
            throw new FormulaSyntaxException("design.formula.budget", column, FormattableString.Invariant($"The formula nests more than {FormulaLimits.MaximumDepth} levels deep. Flatten it or split it into signals."));
    }

    private FormulaSyntax Conditional()
    {
        Enter(Current.Column);
        var condition = Or();
        if (IsSymbol("?"))
        {
            int column = Current.Column;
            position++;
            var then = Conditional();
            Expect(":", "A conditional needs ':' between its two results: condition ? a : b.");
            var otherwise = Conditional();
            condition = Node(new ConditionalSyntax(column, condition, then, otherwise));
        }
        nesting--;
        return condition;
    }

    private FormulaSyntax Or()
    {
        var left = And();
        while (IsWord("or"))
        {
            int column = Current.Column;
            position++;
            left = Node(new BinarySyntax(column, "or", left, And()));
        }
        return left;
    }

    private FormulaSyntax And()
    {
        var left = Not();
        while (IsWord("and"))
        {
            int column = Current.Column;
            position++;
            left = Node(new BinarySyntax(column, "and", left, Not()));
        }
        return left;
    }

    private FormulaSyntax Not()
    {
        if (!IsWord("not")) return Comparison();
        int column = Current.Column;
        position++;
        Enter(column);
        var operand = Not();
        nesting--;
        return Node(new UnarySyntax(column, "not", operand));
    }

    private static readonly HashSet<string> ComparisonOperators = new(StringComparer.Ordinal) { "<", "<=", ">", ">=", "==", "!=" };

    private FormulaSyntax Comparison()
    {
        var left = Additive();
        if (Current.Kind == TokenKind.Symbol && ComparisonOperators.Contains(Current.Text))
        {
            var op = Current;
            position++;
            left = Node(new BinarySyntax(op.Column, op.Text, left, Additive()));
            if (Current.Kind == TokenKind.Symbol && ComparisonOperators.Contains(Current.Text))
                throw new FormulaSyntaxException("design.formula.syntax", Current.Column, "Comparisons cannot be chained. Use between(x, low, high) or join two comparisons with and.");
        }
        return left;
    }

    private FormulaSyntax Additive()
    {
        var left = Multiplicative();
        while (IsSymbol("+") || IsSymbol("-"))
        {
            var op = Current;
            position++;
            left = Node(new BinarySyntax(op.Column, op.Text, left, Multiplicative()));
        }
        return left;
    }

    private FormulaSyntax Multiplicative()
    {
        var left = Unary();
        while (IsSymbol("*") || IsSymbol("/") || IsSymbol("%"))
        {
            var op = Current;
            position++;
            left = Node(new BinarySyntax(op.Column, op.Text, left, Unary()));
        }
        return left;
    }

    private FormulaSyntax Unary()
    {
        if (!IsSymbol("-")) return Postfix();
        int column = Current.Column;
        position++;
        Enter(column);
        var operand = Unary();
        nesting--;
        return Node(new UnarySyntax(column, "-", operand));
    }

    private FormulaSyntax Postfix()
    {
        var target = Primary();
        while (IsSymbol("."))
        {
            position++;
            var name = Current;
            if (name.Kind != TokenKind.Identifier || Keywords.Contains(name.Text))
                throw new FormulaSyntaxException("design.formula.syntax", name.Column, "Expected a name after '.', for example self.state or buffer(\"queue\").level.");
            position++;
            target = IsSymbol("(")
                ? Node(new CallSyntax(name.Column, target, name.Text, Arguments(name.Column)))
                : Node(new MemberSyntax(name.Column, target, name.Text));
        }
        return target;
    }

    private IReadOnlyList<FormulaSyntax> Arguments(int column)
    {
        calls++;
        position++; // "(" (each argument is a conditional, which counts its own nesting level)
        var arguments = new List<FormulaSyntax>();
        if (!IsSymbol(")"))
        {
            while (true)
            {
                arguments.Add(Conditional());
                if (IsSymbol(",")) { position++; continue; }
                break;
            }
        }
        if (!IsSymbol(")") && IsWord("else")) throw ElseNotAtEnd();
        if (!IsSymbol(")"))
            throw new FormulaSyntaxException("design.formula.syntax", Current.Column, "Expected ',' between arguments or ')' to close the call that starts at column " + column.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
        position++;
        return arguments;
    }

    private FormulaSyntax Primary()
    {
        var token = Current;
        switch (token.Kind)
        {
            case TokenKind.Number:
                position++;
                if (Current.Kind == TokenKind.Unit)
                {
                    var unit = Current;
                    position++;
                    return Node(new NumberSyntax(token.Column, token.Number, token.IsInteger, unit.Text, unit.Column));
                }
                return Node(new NumberSyntax(token.Column, token.Number, token.IsInteger, null, 0));
            case TokenKind.Duration:
                position++;
                if (Current.Kind == TokenKind.Unit)
                    throw new FormulaSyntaxException("design.formula.syntax", Current.Column, "A duration already has its unit (55m). Remove the brackets, or write a number such as 55 [min].");
                return Node(new DurationSyntax(token.Column, token.Number));
            case TokenKind.Text:
                position++;
                return Node(new TextSyntax(token.Column, token.Text));
            case TokenKind.Unit:
                throw new FormulaSyntaxException("design.formula.syntax", token.Column, "A unit in brackets must follow a number, for example 1620 [degC]. To convert a value, multiply it by a factor with units such as 0.62 [kA/MW].");
            case TokenKind.Identifier when token.Text is "true" or "false":
                position++;
                return Node(new BooleanSyntax(token.Column, token.Text == "true"));
            case TokenKind.Identifier when Keywords.Contains(token.Text):
                throw new FormulaSyntaxException("design.formula.syntax", token.Column, "Expected a value here, not a keyword (and, or, not, else).");
            case TokenKind.Identifier:
                position++;
                return IsSymbol("(")
                    ? Node(new CallSyntax(token.Column, null, token.Text, Arguments(token.Column)))
                    : Node(new NameSyntax(token.Column, token.Text));
            case TokenKind.Symbol when token.Text == "(":
                position++;
                var inner = Conditional();
                Expect(")", "Expected ')' to close this parenthesis.");
                return inner;
            case TokenKind.End:
                throw new FormulaSyntaxException("design.formula.syntax", token.Column, "The formula ends too early; a value is missing here.");
            default:
                throw new FormulaSyntaxException("design.formula.syntax", token.Column, "Expected a value here: a number, 'text', a name, a function call or '('.");
        }
    }

    /// <summary>Height of a syntax tree (a literal is 1). Trees are at most a few hundred nodes, so recursion is safe.</summary>
    private static int Depth(FormulaSyntax syntax) => syntax switch
    {
        MemberSyntax member => 1 + Depth(member.Target),
        CallSyntax call => 1 + Math.Max(call.Target is null ? 0 : Depth(call.Target), call.Arguments.Count == 0 ? 0 : call.Arguments.Max(Depth)),
        UnarySyntax unary => 1 + Depth(unary.Operand),
        BinarySyntax binary => 1 + Math.Max(Depth(binary.Left), Depth(binary.Right)),
        ConditionalSyntax conditional => 1 + Math.Max(Depth(conditional.Condition), Math.Max(Depth(conditional.Then), Depth(conditional.Otherwise))),
        _ => 1
    };
}
