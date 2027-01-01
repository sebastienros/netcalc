using NetCalc.Ast;
using Parlot;
using Parlot.Fluent;
using Parlot.SourceGenerator;
using static Parlot.Fluent.Parsers;

namespace NetCalc.Parsing;

public static partial class MathExpressionParser
{
    private const string IdentifierPartChars =
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_";

    [GenerateParser(nameof(TryParse), MaxRecursionDepth = 256)]
    private static Parser<MathNode> BuildParser()
    {
        var expression = Deferred<MathNode>();

        // Culture-invariant numeric literal: dot decimal separator only, no group separators,
        // no leading sign (unary +/- handled by grammar so `1-2` and `-2^2` work naturally).
        // Captures exact text so pure integers preserve full 64-bit precision.
        var number = Capture(
                Terms.Number<double>(
                    NumberOptions.AllowDecimalSeparator | NumberOptions.AllowExponent,
                    decimalSeparator: '.'))
            .Then(static span => CreateNumberNode(span.Span));

        // Culture-invariant string literals ('...' or "...") with standard escape sequences.
        var stringLiteral = Terms.String(StringLiteralQuotes.SingleOrDouble)
            .Then(static span => (MathNode)new StringLiteralNode(span.ToString()));

        var callArguments = Between(
            Terms.Char('('),
            Optional(Separated(Terms.Char(','), expression)),
            Terms.Char(')'))
            .Then(static opt =>
            {
                if (!opt.HasValue || opt.Value.Count == 0)
                {
                    return Array.Empty<MathNode>();
                }

                var list = opt.Value;
                var result = new MathNode[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    result[i] = list[i];
                }
                return result;
            });

        var memberChain = ZeroOrMany(Terms.Char('.').SkipAnd(Terms.Identifier()));

        // Left-factored identifier: function call `name(args)`, literal keyword (`true`/`false`/`null`),
        // variable, or member access chain (`customer.name`, `order.bounds.width`).
        var identifierOrCall = Terms.Identifier()
            .And(Optional(callArguments))
            .And(memberChain)
            .Then(static pair =>
            {
                string name = pair.Item1.ToString();
                var members = pair.Item3;
                MathNode node;

                if (pair.Item2.HasValue)
                {
                    node = new CallNode(name, pair.Item2.Value);
                }
                else if (members.Count == 0)
                {
                    if (name.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        return BooleanLiteralNode.True;
                    }

                    if (name.Equals("false", StringComparison.OrdinalIgnoreCase))
                    {
                        return BooleanLiteralNode.False;
                    }

                    if (name.Equals("null", StringComparison.OrdinalIgnoreCase))
                    {
                        return NullLiteralNode.Instance;
                    }

                    return (MathNode)new VariableNode(name);
                }
                else
                {
                    node = new VariableNode(name);
                }

                for (int i = 0; i < members.Count; i++)
                {
                    node = new MemberAccessNode(node, members[i].ToString());
                }

                return node;
            });

        var grouped = Between(Terms.Char('('), expression, Terms.Char(')'));

        var primary = OneOf(number, stringLiteral, identifierOrCall, grouped);

        // Unary and exponentiation:
        // - `-2^2` parses as `-(2^2) = -4`
        // - `2^-3` parses as `2^(-3) = 0.125`
        // - `2^3^2` parses as `2^(3^2) = 512` (right-associative)
        var unary = Deferred<MathNode>();
        var powerOp = OneOf(
            Terms.Text("**"),
            Terms.Text("^"));

        var power = primary
            .And(Optional(powerOp.SkipAnd(unary)))
            .Then(static pair => pair.Item2.HasValue
                ? (MathNode)new BinaryNode(BinaryOp.Power, pair.Item1, pair.Item2.Value)
                : pair.Item1);

        var notKeyword = Terms.Keyword("not", IdentifierPartChars, caseInsensitive: true);

        unary.Parser = OneOf(
            Terms.Char('-').SkipAnd(unary).Then(static x => (MathNode)new UnaryNode(UnaryOp.Negate, x)),
            Terms.Char('+').SkipAnd(unary),
            Terms.Char('!').SkipAnd(unary).Then(static x => (MathNode)new UnaryNode(UnaryOp.Not, x)),
            notKeyword.SkipAnd(unary).Then(static x => (MathNode)new UnaryNode(UnaryOp.Not, x)),
            power);

        var inKeyword = Terms.Keyword("in", IdentifierPartChars, caseInsensitive: true);
        var andKeyword = Terms.Keyword("and", IdentifierPartChars, caseInsensitive: true);
        var xorKeyword = Terms.Keyword("xor", IdentifierPartChars, caseInsensitive: true);
        var orKeyword = Terms.Keyword("or", IdentifierPartChars, caseInsensitive: true);

        expression.Parser = unary.Operators()
            .LeftAssociative(
                (Terms.Char('*'), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Multiply, a, b)),
                (Terms.Char('/'), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Divide, a, b)),
                (Terms.Char('%'), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Modulo, a, b)))
            .LeftAssociative(
                (Terms.Char('+'), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Add, a, b)),
                (Terms.Char('-'), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Subtract, a, b)))
            .LeftAssociative(
                (Terms.Text("<="), static (a, b) => (MathNode)new BinaryNode(BinaryOp.LessOrEqual, a, b)),
                (Terms.Text("<"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Less, a, b)),
                (Terms.Text(">="), static (a, b) => (MathNode)new BinaryNode(BinaryOp.GreaterOrEqual, a, b)),
                (Terms.Text(">"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Greater, a, b)),
                (inKeyword, static (a, b) => (MathNode)new BinaryNode(BinaryOp.In, a, b)))
            .LeftAssociative(
                (Terms.Text("=="), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Equal, a, b)),
                (Terms.Text("!="), static (a, b) => (MathNode)new BinaryNode(BinaryOp.NotEqual, a, b)),
                (Terms.Text("<>"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.NotEqual, a, b)))
            .LeftAssociative(
                (Terms.Text("&&"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.And, a, b)),
                (andKeyword, static (a, b) => (MathNode)new BinaryNode(BinaryOp.And, a, b)))
            .LeftAssociative(
                (xorKeyword, static (a, b) => (MathNode)new BinaryNode(BinaryOp.Xor, a, b)))
            .LeftAssociative(
                (Terms.Text("||"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.Or, a, b)),
                (orKeyword, static (a, b) => (MathNode)new BinaryNode(BinaryOp.Or, a, b)))
            .RightAssociative(
                (Terms.Text("??"), static (a, b) => (MathNode)new BinaryNode(BinaryOp.NullCoalesce, a, b)))
            .Ternary(
                Terms.Char('?'),
                expression,
                Terms.Char(':'),
                static (cond, whenTrue, whenFalse) => (MathNode)new TernaryNode(cond, whenTrue, whenFalse),
                rightAssociative: true);

        return expression.Eof();
    }
}
