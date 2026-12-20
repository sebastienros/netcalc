using Parlot;
using Parlot.Fluent;
using Parlot.SourceGenerator;
using static Parlot.Fluent.Parsers;

namespace NetCalc.Parsing;

internal static partial class MathDirectEvaluator
{
    private const string IdentifierPartChars =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";

    [GenerateParser(nameof(TryEvaluate), MaxRecursionDepth = 256)]
    private static Parser<double> BuildEvaluator(DirectEvalContext evalCtx)
    {
        var expression = Deferred<double>();

        // Culture-invariant floating-point literal parsed directly to double (zero AST allocation).
        var number = Terms.Number<double>(
            NumberOptions.AllowDecimalSeparator | NumberOptions.AllowExponent,
            decimalSeparator: '.');

        var callArguments = Between(
            Terms.Char('('),
            Optional(Separated(Terms.Char(','), expression)),
            Terms.Char(')'))
            .Then(static opt => opt.HasValue ? opt.Value : (IReadOnlyList<double>)Array.Empty<double>());

        var identifierOrCall = Terms.Identifier()
            .And(Optional(callArguments))
            .ThenTry(pair =>
            {
                if (pair.Item2.HasValue)
                {
                    return evalCtx.TryInvokeFunction(pair.Item1.Span, pair.Item2.Value, out double fnVal)
                        ? (true, fnVal)
                        : (false, 0.0);
                }

                return evalCtx.TryResolveVariable(pair.Item1.Span, out double varVal)
                    ? (true, varVal)
                    : (false, 0.0);
            });

        var grouped = Between(Terms.Char('('), expression, Terms.Char(')'));

        var primary = OneOf(number, identifierOrCall, grouped);

        // Unary and right-associative exponentiation (`-2^2 == -4`, `2^-3 == 0.125`, `2^3^2 == 512`).
        var unary = Deferred<double>();
        var powerOp = OneOf(Terms.Text("**"), Terms.Text("^"));

        var power = primary
            .And(Optional(powerOp.SkipAnd(unary)))
            .Then(static pair => pair.Item2.HasValue
                ? Math.Pow(pair.Item1, pair.Item2.Value)
                : pair.Item1);

        var notKeyword = Terms.Keyword("not", IdentifierPartChars, caseInsensitive: true);

        unary.Parser = OneOf(
            Terms.Char('-').SkipAnd(unary).Then(static x => -x),
            Terms.Char('+').SkipAnd(unary),
            Terms.Char('!').SkipAnd(unary).Then(static x => x == 0.0 ? 1.0 : 0.0),
            notKeyword.SkipAnd(unary).Then(static x => x == 0.0 ? 1.0 : 0.0),
            power);

        var xorKeyword = Terms.Keyword("xor", IdentifierPartChars, caseInsensitive: true);

        expression.Parser = unary.Operators()
            .LeftAssociative(
                (Terms.Char('*'), static (a, b) => a * b),
                (Terms.Char('/'), static (a, b) => a / b),
                (Terms.Char('%'), static (a, b) => a % b))
            .LeftAssociative(
                (Terms.Char('+'), static (a, b) => a + b),
                (Terms.Char('-'), static (a, b) => a - b))
            .LeftAssociative(
                (Terms.Text("<="), static (a, b) => a <= b ? 1.0 : 0.0),
                (Terms.Text("<"), static (a, b) => a < b ? 1.0 : 0.0),
                (Terms.Text(">="), static (a, b) => a >= b ? 1.0 : 0.0),
                (Terms.Text(">"), static (a, b) => a > b ? 1.0 : 0.0))
            .LeftAssociative(
                (Terms.Text("=="), static (a, b) => a == b ? 1.0 : 0.0),
                (Terms.Text("!="), static (a, b) => a != b ? 1.0 : 0.0),
                (Terms.Text("<>"), static (a, b) => a != b ? 1.0 : 0.0))
            .LeftAssociative(
                (xorKeyword, static (a, b) => ((a != 0.0) ^ (b != 0.0)) ? 1.0 : 0.0));

        return expression.Eof();
    }
}
