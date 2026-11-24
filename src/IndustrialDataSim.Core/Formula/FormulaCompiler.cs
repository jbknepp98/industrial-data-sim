namespace IndustrialDataSim.Core.Formula;

/// <summary>The outcome of compiling one formula: the compiled form, or every problem found (never both).</summary>
public sealed record FormulaCompileResult(CompiledFormula? Formula, IReadOnlyList<FormulaDiagnostic> Errors)
{
    /// <summary>True when the formula compiled.</summary>
    public bool Succeeded => Formula is not null;
}

/// <summary>
/// Compiles formula text: lex, parse (with size budgets), bind names, types and units
/// against the field's scope, and convert the result to what the field needs. Any
/// input, however malformed, gives a result with diagnostics; compiling never throws.
/// </summary>
public static class FormulaCompiler
{
    /// <summary>Compiles <paramref name="text"/> for one field.</summary>
    /// <param name="text">The formula.</param>
    /// <param name="path">JSON path of the field, reported with every diagnostic.</param>
    /// <param name="identity">Stable identity for random streams and state (a signal's is "signal:" plus its tag); the path when empty.</param>
    /// <param name="scope">What the field may reference.</param>
    /// <param name="expected">What the field needs.</param>
    public static FormulaCompileResult Compile(string text, string path, string identity, IFormulaScope scope, FormulaExpectation expected)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new(null, [new("design.formula.syntax", path, 1, "The formula is empty. Write a value such as 0, a condition such as self.state == \"running\", or a calculation.")]);
        FormulaTree tree;
        try
        {
            tree = FormulaParser.Parse(text);
        }
        catch (FormulaSyntaxException error)
        {
            return new(null, [new(error.Code, path, error.Column, error.Message)]);
        }
        var diagnostics = new List<FormulaDiagnostic>();
        var binder = new FormulaBinder(scope, path, diagnostics);
        // The body's own text for a concrete rewrite in a unit message: the whole formula, or
        // the part before its one top-level else (else is only a whole-formula fallback).
        var parts = text.Split(" else ", StringSplitOptions.None);
        string? bodyText = tree.Fallback is null ? text : parts.Length == 2 ? parts[0] : null;
        var body = binder.Coerce(binder.Bind(tree.Body), expected, bodyText);
        FormulaNode? fallback = null;
        if (tree.Fallback is not null)
            fallback = binder.Coerce(binder.Bind(tree.Fallback), expected with { Description = "the fallback after else" });
        if (diagnostics.Count > 0 || body is PoisonNode || fallback is PoisonNode)
        {
            if (diagnostics.Count == 0) diagnostics.Add(new("design.formula.type", path, 1, "The formula did not compile."));
            return new(null, diagnostics);
        }
        return new(new CompiledFormula(text, path, string.IsNullOrEmpty(identity) ? path : identity, body.Type, body, fallback, binder.SignalReferences.ToList()) { IsStateful = binder.UsesState, ReadsRow = binder.UsesRow, LookupTables = binder.LookupTables.Order(StringComparer.Ordinal).ToList(),
            RowColumns = binder.RowColumns.Order(StringComparer.Ordinal).ToList(),
            TableColumnReads = binder.TableColumnReads.OrderBy(r => r.Table, StringComparer.Ordinal).ThenBy(r => r.Column, StringComparer.Ordinal).ToList() }, []);
    }
}
