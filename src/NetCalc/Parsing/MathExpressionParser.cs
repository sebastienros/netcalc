using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using NetCalc.Ast;

namespace NetCalc.Parsing;

/// <summary>
/// Source-generated, culture-invariant Parlot parser for Tier-1 expressions
/// (numbers, booleans, strings, dates/durations, nulls, and custom operations).
/// </summary>
public static partial class MathExpressionParser
{
    public static partial bool TryParse(
        string input,
        [NotNullWhen(true)] out MathNode? value);

    public static partial bool TryParse(
        string input,
        [NotNullWhen(true)] out MathNode? value,
        out (int Offset, int Line, int Column, bool NestedTooDeeply) failure);

    public static MathNode Parse(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (TryParse(input, out var ast, out var failure))
        {
            return ast;
        }

        if (failure.NestedTooDeeply)
        {
            throw new MathParseException(
                "The expression is nested too deeply to parse.",
                input,
                failure.Offset,
                failure.Line,
                failure.Column);
        }

        throw new MathParseException(
            $"Invalid expression at line {failure.Line}, column {failure.Column} (offset {failure.Offset}).",
            input,
            failure.Offset,
            failure.Line,
            failure.Column);
    }

    internal static MathNode CreateNumberNode(ReadOnlySpan<char> raw)
    {
        ReadOnlySpan<char> s = raw.Trim();
        if (s.IndexOfAny('.', 'e', 'E') < 0
            && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out long i64))
        {
            return new IntegerLiteralNode(i64);
        }

        double d = double.Parse(
            s,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture);
        return new NumberLiteralNode(d);
    }
}
