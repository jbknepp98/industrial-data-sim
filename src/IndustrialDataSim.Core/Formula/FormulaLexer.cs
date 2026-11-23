using System.Globalization;
using System.Text;

namespace IndustrialDataSim.Core.Formula;

/// <summary>Kinds of formula tokens.</summary>
internal enum TokenKind { Number, Duration, Text, Identifier, Unit, Symbol, End }

/// <summary>
/// One token. <see cref="Column"/> is 1-based. Numbers carry their value and whether
/// they were written as integers; durations carry seconds; <see cref="Unit"/> tokens
/// carry the text between <c>[</c> and <c>]</c>.
/// </summary>
internal sealed record Token(TokenKind Kind, string Text, int Column, double Number = 0, bool IsInteger = false);

/// <summary>Raised inside the lexer and parser only; the compiler turns it into a diagnostic.</summary>
internal sealed class FormulaSyntaxException(string code, int column, string message) : Exception(message)
{
    public string Code { get; } = code;
    public int Column { get; } = column;
}

/// <summary>
/// Splits formula text into tokens. Hand-written and linear: each character is read
/// once, so any input of at most <see cref="FormulaLimits.MaximumLength"/> characters
/// is tokenized in bounded time.
/// <list type="bullet">
/// <item>Numbers: <c>12</c>, <c>1.5</c>, <c>1.5e3</c>, <c>1E-05</c>.</item>
/// <item>Durations: a number immediately followed by <c>d</c>, <c>h</c>, <c>m</c> or <c>s</c>, parts in that order: <c>55m</c>, <c>5m30s</c>, <c>1.5h</c>.</item>
/// <item>Quantities: a number then a unit in brackets, <c>1620 [degC]</c> (the brackets are a <see cref="TokenKind.Unit"/> token).</item>
/// <item>Text: <c>'single'</c> or <c>"double"</c> quotes with <c>\'</c>, <c>\"</c> and <c>\\</c> escapes. Single quotes avoid escaping inside JSON.</item>
/// </list>
/// </summary>
internal static class FormulaLexer
{
    private static readonly string[] TwoCharacterSymbols = ["<=", ">=", "==", "!="];
    private const string OneCharacterSymbols = "+-*/%<>?:(),.";

    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        int position = 0;
        while (true)
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
            if (position >= text.Length)
            {
                tokens.Add(new(TokenKind.End, "", text.Length + 1));
                return tokens;
            }
            char c = text[position];
            int column = position + 1;
            if (char.IsAsciiDigit(c)) tokens.Add(ReadNumber(text, ref position));
            else if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = position;
                while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_')) position++;
                tokens.Add(new(TokenKind.Identifier, text[start..position], column));
            }
            else if (c is '\'' or '"') tokens.Add(ReadText(text, ref position));
            else if (c == '[')
            {
                int close = text.IndexOf(']', position + 1);
                if (close < 0)
                    throw new FormulaSyntaxException("design.formula.syntax", column, "This unit has no closing ']'. Write a quantity as 1620 [degC].");
                string unit = text[(position + 1)..close].Trim();
                tokens.Add(new(TokenKind.Unit, unit, column));
                position = close + 1;
            }
            else if (position + 1 < text.Length && TwoCharacterSymbols.Contains(text.Substring(position, 2)))
            {
                tokens.Add(new(TokenKind.Symbol, text.Substring(position, 2), column));
                position += 2;
            }
            else if (OneCharacterSymbols.Contains(c))
            {
                tokens.Add(new(TokenKind.Symbol, c.ToString(), column));
                position++;
            }
            else if (c == '=')
                throw new FormulaSyntaxException("design.formula.syntax", column, "Use == to compare; formulas never assign.");
            else if (c is '&' or '|')
                throw new FormulaSyntaxException("design.formula.syntax", column, "Write and, or and not as words, for example a > 1 and b < 2.");
            else if (c == '!')
                throw new FormulaSyntaxException("design.formula.syntax", column, "Write not as a word (not a) or compare with !=.");
            else if (c == '^')
                throw new FormulaSyntaxException("design.formula.syntax", column, "Use pow(x, 2) for powers; ^ is only used inside unit brackets such as [m^2].");
            else
                throw new FormulaSyntaxException("design.formula.syntax", column, "This character is not part of the formula language. Use numbers, 'text', names, operators + - * / % < <= > >= == != ? : and parentheses.");
        }
    }

    private static Token ReadNumber(string text, ref int position)
    {
        int start = position, column = position + 1;
        SkipDigits(text, ref position);
        bool integer = true;
        if (position + 1 < text.Length && text[position] == '.' && char.IsAsciiDigit(text[position + 1]))
        {
            integer = false;
            position++;
            SkipDigits(text, ref position);
        }
        // A letter straight after the digits is either an exponent (1.5e3) or a duration (55m, 5m30s).
        if (position < text.Length && text[position] is 'e' or 'E' && IsExponent(text, position))
        {
            integer = false;
            position++;
            if (text[position] is '+' or '-') position++;
            SkipDigits(text, ref position);
        }
        else if (position < text.Length && text[position] is 'd' or 'h' or 'm' or 's')
        {
            position = start;
            return ReadDuration(text, ref position);
        }
        if (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_'))
            throw new FormulaSyntaxException("design.formula.syntax", position + 1,
                "A number cannot be followed by letters. Write a quantity with its unit in brackets, such as 2 [mm], or a duration such as 55m or 5m30s.");
        if (!double.TryParse(text.AsSpan(start, position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
            throw new FormulaSyntaxException("design.formula.syntax", column, "This number is too large. Keep numbers finite, below about 1e308.");
        return new(TokenKind.Number, text[start..position], column, value, integer);
    }

    private static bool IsExponent(string text, int position)
    {
        int next = position + 1;
        if (next < text.Length && text[next] is '+' or '-') next++;
        return next < text.Length && char.IsAsciiDigit(text[next]);
    }

    /// <summary>Reads parts such as 1d, 12h, 30m, 15s in that order, each at most once.</summary>
    private static Token ReadDuration(string text, ref int position)
    {
        int start = position, column = position + 1;
        const string order = "dhms";
        int nextUnit = 0;
        double seconds = 0;
        while (position < text.Length && char.IsAsciiDigit(text[position]))
        {
            int partStart = position;
            SkipDigits(text, ref position);
            if (position + 1 < text.Length && text[position] == '.' && char.IsAsciiDigit(text[position + 1]))
            {
                position++;
                SkipDigits(text, ref position);
            }
            int unitIndex = position < text.Length ? order.IndexOf(text[position], nextUnit) : -1;
            if (unitIndex < 0)
                throw new FormulaSyntaxException("design.formula.syntax", position + 1,
                    "Write a duration as numbers with d, h, m and s in that order, each once, for example 55m, 1d12h or 5m30s.");
            double amount = double.Parse(text.AsSpan(partStart, position - partStart), NumberStyles.Float, CultureInfo.InvariantCulture);
            seconds += amount * text[position] switch { 'd' => 86400, 'h' => 3600, 'm' => 60, _ => 1 };
            position++;
            nextUnit = unitIndex + 1;
        }
        if (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] == '_'))
            throw new FormulaSyntaxException("design.formula.syntax", position + 1,
                "Write a duration as numbers with d, h, m and s in that order, each once, for example 55m or 5m30s. For meters write 2 [m]; for milliseconds 5 [ms].");
        if (!double.IsFinite(seconds))
            throw new FormulaSyntaxException("design.formula.syntax", column, "This duration is too large.");
        return new(TokenKind.Duration, text[start..position], column, seconds);
    }

    private static void SkipDigits(string text, ref int position)
    {
        while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
    }

    private static Token ReadText(string text, ref int position)
    {
        char quote = text[position];
        int column = position + 1;
        var builder = new StringBuilder();
        position++;
        while (position < text.Length && text[position] != quote)
        {
            if (text[position] == '\\' && position + 1 < text.Length && text[position + 1] is '\\' or '\'' or '"')
                position++;
            builder.Append(text[position]);
            position++;
        }
        if (position >= text.Length)
            throw new FormulaSyntaxException("design.formula.syntax", column, "This text has no closing quote. Close it with the same quote it starts with.");
        position++;
        return new(TokenKind.Text, builder.ToString(), column);
    }
}
