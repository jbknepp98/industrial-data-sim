using System.Globalization;
using System.Text;
using IndustrialDataSim.Core.Design;

namespace IndustrialDataSim.Core.Formula;

/// <summary>
/// One named unit of measure (an "atom"): its symbol, its dimension as exponents of
/// base dimensions, and how to convert a value to the SI base unit
/// (<c>si = value * Factor + Offset</c>). Only absolute temperatures (degC, degF) have
/// an offset. A unit the catalog does not know is "opaque": its dimension is the unit
/// itself, so it converts only to itself.
/// </summary>
/// <param name="Symbol">What a design writes, for example <c>MW</c> or <c>degC</c>.</param>
/// <param name="Name">Plain-language name for messages and docs.</param>
/// <param name="Dimension">Base dimension exponents, for example power is mass 1, length 2, time -3.</param>
/// <param name="Factor">Multiply by this to get the SI base unit.</param>
/// <param name="Offset">Add this after multiplying (absolute temperatures only).</param>
/// <param name="Coarse">The Phase 1 dimension category used by <see cref="DesignUnits"/>.</param>
public sealed record FormulaUnitAtom(string Symbol, string Name, IReadOnlyDictionary<string, int> Dimension, double Factor, double Offset, UnitDimension Coarse);

/// <summary>An atom raised to a power inside a compound unit (<c>m</c> with exponent -1 in <c>t/m</c>).</summary>
public sealed record FormulaUnitTerm(FormulaUnitAtom Atom, int Exponent);

/// <summary>
/// A unit as a product of atoms with integer exponents, for example <c>degC*min/m</c>.
/// Atoms of the same symbol are combined (<c>m/min * min</c> is <c>m</c>), so a
/// conversion factor such as <c>2 [degC*min/m]</c> times a speed gives exactly
/// <c>degC</c> again. A unit whose atoms all cancel has no terms: the formula
/// language calls that a dimensionless result (<see cref="IsCancelled"/>).
/// </summary>
public sealed class FormulaUnit
{
    private FormulaUnit(IReadOnlyList<FormulaUnitTerm> terms)
    {
        Terms = terms;
        var dimension = new SortedDictionary<string, int>(StringComparer.Ordinal);
        double factor = 1;
        foreach (var term in terms)
        {
            factor *= Math.Pow(term.Atom.Factor, term.Exponent);
            foreach (var (baseName, exponent) in term.Atom.Dimension)
            {
                int total = dimension.GetValueOrDefault(baseName) + exponent * term.Exponent;
                if (total == 0) dimension.Remove(baseName); else dimension[baseName] = total;
            }
        }
        Dimension = dimension;
        Factor = factor;
        // An offset only makes sense for an absolute temperature standing alone. Inside
        // a product or quotient a degree is a temperature difference (K-sized step).
        Offset = terms.Count == 1 && terms[0].Exponent == 1 ? terms[0].Atom.Offset : 0;
        DimensionKey = string.Join("*", dimension.Select(d => FormattableString.Invariant($"{d.Key}^{d.Value}")));
        Symbol = Describe(terms);
    }

    /// <summary>The atoms and their exponents, in order of first appearance.</summary>
    public IReadOnlyList<FormulaUnitTerm> Terms { get; }

    /// <summary>Exponents of base dimensions (mass, length, time, temperature, current, amount, or an opaque unit).</summary>
    public IReadOnlyDictionary<string, int> Dimension { get; }

    /// <summary>A canonical text of <see cref="Dimension"/>; two units convert when their keys are equal.</summary>
    public string DimensionKey { get; }

    /// <summary>Multiply by this to get SI base units.</summary>
    public double Factor { get; }

    /// <summary>Add this after <see cref="Factor"/> (only a lone absolute temperature has one).</summary>
    public double Offset { get; }

    /// <summary>Display text such as <c>t/h</c> or <c>degC*min/m</c>; empty when cancelled.</summary>
    public string Symbol { get; }

    /// <summary>True when every atom cancelled (for example <c>t/t</c>): a dimensionless result.</summary>
    public bool IsCancelled => Terms.Count == 0;

    /// <summary>True when the unit has no dimension (cancelled, %, ppm, ratio).</summary>
    public bool IsDimensionless => Dimension.Count == 0;

    /// <summary>True for a duration unit (time, exponent 1, nothing else).</summary>
    public bool IsTime => Dimension.Count == 1 && Dimension.TryGetValue(FormulaUnits.Time, out int exponent) && exponent == 1;

    /// <summary>True when both units measure the same dimension and so convert into each other.</summary>
    public bool SameDimension(FormulaUnit other) => DimensionKey == other.DimensionKey;

    /// <summary>A unit of one atom.</summary>
    public static FormulaUnit Of(FormulaUnitAtom atom) => new([new(atom, 1)]);

    /// <summary>The dimensionless result of cancelling units.</summary>
    public static FormulaUnit Cancelled { get; } = new([]);

    /// <summary>Product of two units, combining atoms of the same symbol.</summary>
    public static FormulaUnit Multiply(FormulaUnit left, FormulaUnit right) => Combine(left.Terms, right.Terms, 1);

    /// <summary>Quotient of two units.</summary>
    public static FormulaUnit Divide(FormulaUnit left, FormulaUnit right) => Combine(left.Terms, right.Terms, -1);

    /// <summary>The unit raised to an integer power.</summary>
    public static FormulaUnit Power(FormulaUnit unit, int exponent) =>
        exponent == 0 ? Cancelled : new(unit.Terms.Select(t => new FormulaUnitTerm(t.Atom, t.Exponent * exponent)).ToList());

    /// <summary>The square root, or null when some exponent is odd (sqrt of m2 is m, sqrt of m is not a unit).</summary>
    public static FormulaUnit? SquareRoot(FormulaUnit unit) =>
        unit.Terms.All(t => t.Exponent % 2 == 0) ? new(unit.Terms.Select(t => new FormulaUnitTerm(t.Atom, t.Exponent / 2)).ToList()) : null;

    /// <summary>
    /// The linear map from this unit to <paramref name="target"/> of the same dimension:
    /// <c>target = value * Scale + Shift</c>. Absolute temperatures convert with their offsets.
    /// </summary>
    public (double Scale, double Shift) ConversionTo(FormulaUnit target) =>
        (Factor / target.Factor, (Offset - target.Offset) / target.Factor);

    /// <summary>A plain-language description for messages, for example "power (MW)".</summary>
    public string Explain() => IsCancelled ? "a dimensionless number" : $"{FormulaUnits.DimensionName(this)} ({Symbol})";

    private static FormulaUnit Combine(IReadOnlyList<FormulaUnitTerm> left, IReadOnlyList<FormulaUnitTerm> right, int sign)
    {
        var order = new List<FormulaUnitAtom>();
        var exponents = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (term, multiplier) in left.Select(t => (t, 1)).Concat(right.Select(t => (t, sign))))
        {
            if (!exponents.ContainsKey(term.Atom.Symbol)) order.Add(term.Atom);
            exponents[term.Atom.Symbol] = exponents.GetValueOrDefault(term.Atom.Symbol) + term.Exponent * multiplier;
        }
        return new(order.Where(a => exponents[a.Symbol] != 0).Select(a => new FormulaUnitTerm(a, exponents[a.Symbol])).ToList());
    }

    private static string Describe(IReadOnlyList<FormulaUnitTerm> terms)
    {
        static string Part(FormulaUnitTerm term, int exponent) => exponent == 1 ? term.Atom.Symbol : FormattableString.Invariant($"{term.Atom.Symbol}^{exponent}");
        var numerator = terms.Where(t => t.Exponent > 0).Select(t => Part(t, t.Exponent)).ToList();
        var denominator = terms.Where(t => t.Exponent < 0).Select(t => Part(t, -t.Exponent)).ToList();
        if (numerator.Count == 0 && denominator.Count == 0) return "";
        var builder = new StringBuilder(numerator.Count == 0 ? "1" : string.Join("*", numerator));
        foreach (var part in denominator) builder.Append('/').Append(part);
        return builder.ToString();
    }

    /// <inheritdoc/>
    public override string ToString() => Symbol;
}

/// <summary>
/// The built-in unit catalog shared by plant designs and formulas: SI and common
/// industrial units across manufacturing, energy, data centers and life sciences.
/// Compound units are written with <c>*</c>, <c>/</c> and <c>^</c> (<c>m3/h</c>,
/// <c>kg/m3</c>, <c>cells/mL</c>, <c>degC*min/m</c>); a trailing digit is an exponent
/// when the symbol is not itself an atom (<c>cm3</c> is <c>cm^3</c>).
/// </summary>
public static class FormulaUnits
{
    /// <summary>Base dimension names.</summary>
    public const string Mass = "mass", Length = "length", Time = "time", Temperature = "temperature", Current = "current", Amount = "amount";

    private static IReadOnlyDictionary<string, int> D(int mass = 0, int length = 0, int time = 0, int temperature = 0, int current = 0, int amount = 0)
    {
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, exponent) in new[] { (Mass, mass), (Length, length), (Time, time), (Temperature, temperature), (Current, current), (Amount, amount) })
            if (exponent != 0) result[name] = exponent;
        return result;
    }

    private static readonly IReadOnlyDictionary<string, int> Power = D(mass: 1, length: 2, time: -3);
    private static readonly IReadOnlyDictionary<string, int> Energy = D(mass: 1, length: 2, time: -2);
    private static readonly IReadOnlyDictionary<string, int> Pressure = D(mass: 1, length: -1, time: -2);
    private static readonly IReadOnlyDictionary<string, int> Volume = D(length: 3);

    /// <summary>Every built-in atom by symbol (case-sensitive: <c>mm</c> is not <c>Mm</c>).</summary>
    public static IReadOnlyDictionary<string, FormulaUnitAtom> Atoms { get; } = new FormulaUnitAtom[]
    {
        // Mass
        new("kg", "kilogram", D(mass: 1), 1, 0, UnitDimension.Mass),
        new("g", "gram", D(mass: 1), 1e-3, 0, UnitDimension.Mass),
        new("mg", "milligram", D(mass: 1), 1e-6, 0, UnitDimension.Mass),
        new("t", "metric ton", D(mass: 1), 1000, 0, UnitDimension.Mass),
        new("lb", "pound", D(mass: 1), 0.45359237, 0, UnitDimension.Mass),
        // Length and area
        new("m", "meter", D(length: 1), 1, 0, UnitDimension.Length),
        new("mm", "millimeter", D(length: 1), 1e-3, 0, UnitDimension.Length),
        new("cm", "centimeter", D(length: 1), 1e-2, 0, UnitDimension.Length),
        new("um", "micrometer", D(length: 1), 1e-6, 0, UnitDimension.Length),
        new("km", "kilometer", D(length: 1), 1e3, 0, UnitDimension.Length),
        new("in", "inch", D(length: 1), 0.0254, 0, UnitDimension.Length),
        new("ft", "foot", D(length: 1), 0.3048, 0, UnitDimension.Length),
        new("m2", "square meter", D(length: 2), 1, 0, UnitDimension.Area),
        new("ft2", "square foot", D(length: 2), 0.09290304, 0, UnitDimension.Area),
        // Volume
        new("m3", "cubic meter", Volume, 1, 0, UnitDimension.Volume),
        new("L", "liter", Volume, 1e-3, 0, UnitDimension.Volume),
        new("mL", "milliliter", Volume, 1e-6, 0, UnitDimension.Volume),
        new("uL", "microliter", Volume, 1e-9, 0, UnitDimension.Volume),
        new("gal", "US gallon", Volume, 3.785411784e-3, 0, UnitDimension.Volume),
        new("ft3", "cubic foot", Volume, 0.028316846592, 0, UnitDimension.Volume),
        new("bbl", "oil barrel", Volume, 0.158987294928, 0, UnitDimension.Volume),
        // Time
        new("s", "second", D(time: 1), 1, 0, UnitDimension.Time),
        new("ms", "millisecond", D(time: 1), 1e-3, 0, UnitDimension.Time),
        new("min", "minute", D(time: 1), 60, 0, UnitDimension.Time),
        new("h", "hour", D(time: 1), 3600, 0, UnitDimension.Time),
        new("d", "day", D(time: 1), 86400, 0, UnitDimension.Time),
        // Temperature (absolute; inside compound units a degree is a difference)
        new("K", "kelvin", D(temperature: 1), 1, 0, UnitDimension.Temperature),
        new("degC", "degree Celsius", D(temperature: 1), 1, 273.15, UnitDimension.Temperature),
        new("degF", "degree Fahrenheit", D(temperature: 1), 5.0 / 9.0, 459.67 * 5.0 / 9.0, UnitDimension.Temperature),
        // Electrical
        new("A", "ampere", D(current: 1), 1, 0, UnitDimension.Other),
        new("mA", "milliampere", D(current: 1), 1e-3, 0, UnitDimension.Other),
        new("kA", "kiloampere", D(current: 1), 1e3, 0, UnitDimension.Other),
        new("V", "volt", D(mass: 1, length: 2, time: -3, current: -1), 1, 0, UnitDimension.Other),
        new("kV", "kilovolt", D(mass: 1, length: 2, time: -3, current: -1), 1e3, 0, UnitDimension.Other),
        new("Hz", "hertz", D(time: -1), 1, 0, UnitDimension.Other),
        new("rpm", "revolutions per minute", D(time: -1), 1.0 / 60, 0, UnitDimension.Other),
        // Power (apparent power VA has the same dimension as W)
        new("W", "watt", Power, 1, 0, UnitDimension.Power),
        new("kW", "kilowatt", Power, 1e3, 0, UnitDimension.Power),
        new("MW", "megawatt", Power, 1e6, 0, UnitDimension.Power),
        new("hp", "horsepower", Power, 745.69987158227022, 0, UnitDimension.Power),
        new("VA", "volt-ampere", Power, 1, 0, UnitDimension.Power),
        new("kVA", "kilovolt-ampere", Power, 1e3, 0, UnitDimension.Power),
        new("MVA", "megavolt-ampere", Power, 1e6, 0, UnitDimension.Power),
        // Energy
        new("J", "joule", Energy, 1, 0, UnitDimension.Energy),
        new("kJ", "kilojoule", Energy, 1e3, 0, UnitDimension.Energy),
        new("MJ", "megajoule", Energy, 1e6, 0, UnitDimension.Energy),
        new("Wh", "watt hour", Energy, 3600, 0, UnitDimension.Energy),
        new("kWh", "kilowatt hour", Energy, 3.6e6, 0, UnitDimension.Energy),
        new("MWh", "megawatt hour", Energy, 3.6e9, 0, UnitDimension.Energy),
        new("BTU", "British thermal unit", Energy, 1055.05585262, 0, UnitDimension.Energy),
        // Pressure and force
        new("Pa", "pascal", Pressure, 1, 0, UnitDimension.Pressure),
        new("kPa", "kilopascal", Pressure, 1e3, 0, UnitDimension.Pressure),
        new("MPa", "megapascal", Pressure, 1e6, 0, UnitDimension.Pressure),
        new("bar", "bar", Pressure, 1e5, 0, UnitDimension.Pressure),
        new("mbar", "millibar", Pressure, 100, 0, UnitDimension.Pressure),
        new("psi", "pound per square inch", Pressure, 6894.757293168361, 0, UnitDimension.Pressure),
        new("inH2O", "inch of water", Pressure, 249.08891, 0, UnitDimension.Pressure),
        new("N", "newton", D(mass: 1, length: 1, time: -2), 1, 0, UnitDimension.Other),
        new("kN", "kilonewton", D(mass: 1, length: 1, time: -2), 1e3, 0, UnitDimension.Other),
        // Volume flow shorthands
        new("gpm", "US gallons per minute", D(length: 3, time: -1), 3.785411784e-3 / 60, 0, UnitDimension.Flow),
        new("cfm", "cubic feet per minute", D(length: 3, time: -1), 0.028316846592 / 60, 0, UnitDimension.Flow),
        // Counts
        new("each", "each", D(amount: 1), 1, 0, UnitDimension.Count),
        new("cells", "cells", D(amount: 1), 1, 0, UnitDimension.Count),
        // Dimensionless
        new("%", "percent", D(), 0.01, 0, UnitDimension.Ratio),
        new("ppm", "parts per million", D(), 1e-6, 0, UnitDimension.Ratio),
        new("ratio", "ratio", D(), 1, 0, UnitDimension.Ratio),
        // pH is logarithmic: its own dimension so it never mixes with ratios.
        new("pH", "pH", new SortedDictionary<string, int>(StringComparer.Ordinal) { ["unit:pH"] = 1 }, 1, 0, UnitDimension.Other),
    }.ToDictionary(a => a.Symbol, StringComparer.Ordinal);

    /// <summary>
    /// An opaque atom for a unit the catalog does not know (a design-declared unit such
    /// as <c>Nm3</c>, or a field unit such as <c>heats</c>). It converts only to itself.
    /// </summary>
    public static FormulaUnitAtom Opaque(string symbol, UnitDimension coarse = UnitDimension.Other) =>
        new(symbol, symbol, new SortedDictionary<string, int>(StringComparer.Ordinal) { ["unit:" + symbol] = 1 }, 1, 0, coarse);

    /// <summary>
    /// Parses a unit expression such as <c>t/h</c>, <c>degC*min/m</c>, <c>m^2</c> or <c>1/h</c>.
    /// <paramref name="extra"/> resolves symbols the catalog does not know (design-declared units).
    /// Returns null with a reason when the text is not a unit expression or names an unknown symbol.
    /// </summary>
    public static FormulaUnit? Parse(string text, Func<string, FormulaUnitAtom?>? extra, out string? problem)
    {
        problem = null;
        if (text.Length is 0 or > 40)
        {
            problem = "Write a unit of 1–40 characters, for example t/h or degC.";
            return null;
        }
        FormulaUnit result = FormulaUnit.Cancelled;
        int position = 0, sign = 1;
        bool first = true;
        while (true)
        {
            int start = position;
            while (position < text.Length && (char.IsAsciiLetterOrDigit(text[position]) || text[position] is '%' or '_')) position++;
            string symbol = text[start..position];
            int exponent = 1;
            if (position < text.Length && text[position] == '^')
            {
                position++;
                int exponentStart = position;
                if (position < text.Length && text[position] == '-') position++;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
                if (!int.TryParse(text.AsSpan(exponentStart, position - exponentStart), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent) || exponent is 0 or < -4 or > 4)
                {
                    problem = "Write an exponent from -4 to 4 after ^, for example m^2.";
                    return null;
                }
            }
            FormulaUnit? part;
            if (first && symbol == "1") part = FormulaUnit.Cancelled;
            else if (Atom(symbol, extra) is { } atom) part = FormulaUnit.Of(atom);
            else if (exponent == 1 && symbol.Length > 1 && char.IsAsciiDigit(symbol[^1]) && Atom(symbol[..^1], extra) is { } baseAtom)
                part = FormulaUnit.Power(FormulaUnit.Of(baseAtom), symbol[^1] - '0');
            else
            {
                problem = symbol.Length == 0
                    ? "A unit expression is unit symbols joined by * or /, for example t/h or degC*min/m."
                    : "This unit symbol is not known. Use a built-in unit (for example t, kg, m, mm, min, h, degC, bar, kW, MW, MWh, A, %, rpm, m3, L) or declare it under units.";
                return null;
            }
            part = FormulaUnit.Power(part, exponent);
            result = sign > 0 ? FormulaUnit.Multiply(result, part) : FormulaUnit.Divide(result, part);
            first = false;
            if (position == text.Length) return result;
            if (text[position] is not ('*' or '/'))
            {
                problem = "A unit expression is unit symbols joined by * or /, for example t/h or degC*min/m.";
                return null;
            }
            sign = text[position] == '*' ? 1 : -1;
            position++;
        }
    }

    /// <summary>
    /// The SI unit of a dimension (kg, m, s, K, A, each, or the opaque unit itself), for
    /// results that have no catalog unit, such as the square root of an area in m2.
    /// </summary>
    public static FormulaUnit BaseUnit(IReadOnlyDictionary<string, int> dimension)
    {
        var unit = FormulaUnit.Cancelled;
        foreach (var (name, exponent) in dimension)
        {
            var atom = name switch
            {
                Mass => Atoms["kg"], Length => Atoms["m"], Time => Atoms["s"], Temperature => Atoms["K"], Current => Atoms["A"], Amount => Atoms["each"],
                _ when name == "unit:pH" => Atoms["pH"],
                _ => Opaque(name["unit:".Length..])
            };
            unit = FormulaUnit.Multiply(unit, FormulaUnit.Power(FormulaUnit.Of(atom), exponent));
        }
        return unit;
    }

    private static FormulaUnitAtom? Atom(string symbol, Func<string, FormulaUnitAtom?>? extra) =>
        Atoms.TryGetValue(symbol, out var atom) ? atom : extra?.Invoke(symbol);

    private static readonly (IReadOnlyDictionary<string, int> Dimension, string Name)[] Names =
    [
        (D(mass: 1), "mass"), (D(length: 1), "length"), (D(length: 2), "area"), (Volume, "volume"), (D(time: 1), "duration"),
        (D(temperature: 1), "temperature"), (D(current: 1), "current"), (D(mass: 1, length: 2, time: -3, current: -1), "voltage"),
        (D(time: -1), "frequency"), (Power, "power"), (Energy, "energy"), (Pressure, "pressure"), (D(mass: 1, length: 1, time: -2), "force"),
        (D(length: 1, time: -1), "speed"), (D(length: 3, time: -1), "volume flow"), (D(mass: 1, time: -1), "mass flow"),
        (D(mass: 1, length: -3), "concentration or density"), (D(amount: 1), "count"), (D(amount: 1, length: -3), "count per volume"), (D(), "dimensionless"),
    ];

    /// <summary>A plain-language dimension name ("power", "mass flow") or "a unit of <c>x</c>" for other combinations.</summary>
    public static string DimensionName(FormulaUnit unit)
    {
        foreach (var (dimension, name) in Names)
            if (dimension.Count == unit.Dimension.Count && dimension.All(d => unit.Dimension.TryGetValue(d.Key, out int e) && e == d.Value))
                return name;
        return "a quantity";
    }
}
