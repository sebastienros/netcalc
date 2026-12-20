using System.Globalization;
using MicroJit.Runtime;
using Xunit;

namespace NetCalc.Tests;

public sealed class PerformanceFeaturesTests
{
    private const double Tol = 1e-10;

    // =========================================================================
    // 1. One-shot zero-AST direct evaluator
    // =========================================================================

    [Fact]
    public void OneShotDirectEvaluator_MatchesCompiledResults_AndCultureInvariance()
    {
        const string expr = "(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + 1000";
        double expected = (5.0 * 10.0 + 60.5) / (5.0 - 10.0) * 2.5 - 60.5 / (10.0 + 0.75) + 1000.0;

        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");

            // Inline Span args (0-alloc path)
            Assert.Equal(expected, MathEngine.Evaluate(expr, ("a", 5.0), ("b", 10.0), ("c", 60.5)), Tol);

            // MathArguments (alternate span lookup path)
            var args = new MathArguments { ["a"] = 5.0, ["b"] = 10.0, ["c"] = 60.5 };
            Assert.Equal(expected, MathEngine.Evaluate(expr, args), Tol);

            // Built-in functions, precedence, power associativity, constants, custom delegates
            Assert.Equal(-4.0, MathEngine.Evaluate("-2 ^ 2"), Tol);
            Assert.Equal(0.125, MathEngine.Evaluate("2 ^ -3"), Tol);
            Assert.Equal(512.0, MathEngine.Evaluate("2 ^ 3 ^ 2"), Tol);
            Assert.Equal(Math.Sin(Math.PI / 2) + Math.Sqrt(16), MathEngine.Evaluate("sin(pi / 2) + sqrt(16)"), Tol);
            Assert.Equal(27.5, MathEngine.Evaluate("custom(x, y) + 1.5", ("x", 4.0), ("y", 6.5), ("custom", MathArgument.From((double a, double b) => a * b))), Tol);

            // Fallback to compiled path still preserves short-circuiting, Tier-1, and exact exceptions
            int calls = 0;
            var sideEffect = MathArgument.From((double v) => { calls++; return v; });
            Assert.Equal(0.0, MathEngine.Evaluate("0 && sideEffect(1)", ("sideEffect", sideEffect)), Tol);
            Assert.Equal(0, calls);

            Assert.Equal(4.0, MathEngine.Evaluate("days(2) / hours(12)"), Tol);
            Assert.Throws<MathParseException>(() => MathEngine.Evaluate("1,5 + 2"));
            Assert.Throws<MathEvaluationException>(() => MathEngine.Evaluate("a + b", ("a", 1.0)));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    // =========================================================================
    // 2. Branchless Boolean IR (exhaustively verified + short-circuit preserved)
    // =========================================================================

    [Fact]
    public void BranchlessBooleanIr_ExhaustiveTruthTable_AndInterpreterParity()
    {
        const string expr = "!isCancelled and (x > 100 and y < 50 or z >= 10) xor (x == 0)";

        using var nativeExpr = MathEngine.Compile(expr, new MathCompileOptions
        {
            ParameterNames = ["isCancelled", "x", "y", "z"],
            Backend = JitBackendKind.NativeJit,
        });
        using var interpExpr = MathEngine.Compile(expr, new MathCompileOptions
        {
            ParameterNames = ["isCancelled", "x", "y", "z"],
            Backend = JitBackendKind.Interpreter,
        });

        Assert.False(nativeExpr.IsDynamic);

        double[] cancelVals = [0.0, 1.0];
        double[] xVals = [0.0, 50.0, 150.0];
        double[] yVals = [20.0, 80.0];
        double[] zVals = [5.0, 15.0];

        foreach (double c in cancelVals)
        foreach (double x in xVals)
        foreach (double y in yVals)
        foreach (double z in zVals)
        {
            bool expected = (!(c != 0.0) && ((x > 100 && y < 50) || z >= 10)) ^ (x == 0);
            Assert.Equal(expected, nativeExpr.EvaluateBoolean(c, x, y, z));
            Assert.Equal(expected, interpExpr.EvaluateBoolean(c, x, y, z));
        }
    }

    // =========================================================================
    // 3. EvaluateBatch API (1..4 SoA, Row-Major K-var, InPlace, Unroll + Tail)
    // =========================================================================

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(257)]
    [InlineData(1000)]
    public void EvaluateBatch_SingleVariable_AndInPlace_AllLengths(int n)
    {
        using var nativeExpr = MathEngine.Compile("x * x * 3.5 - sqrt(abs(x)) + 1.0", "x");
        using var interpExpr = MathEngine.Compile("x * x * 3.5 - sqrt(abs(x)) + 1.0", new MathCompileOptions
        {
            ParameterNames = ["x"],
            Backend = JitBackendKind.Interpreter,
        });

        var xs = new double[n];
        for (int i = 0; i < n; i++) xs[i] = i * 0.25 - 10.0;

        var resNative = new double[n];
        var resInterp = new double[n];
        nativeExpr.EvaluateBatch(xs, resNative);
        interpExpr.EvaluateBatch(xs, resInterp);

        var inPlace = (double[])xs.Clone();
        nativeExpr.EvaluateBatchInPlace(inPlace);

        for (int i = 0; i < n; i++)
        {
            double x = xs[i];
            double expected = x * x * 3.5 - Math.Sqrt(Math.Abs(x)) + 1.0;
            Assert.Equal(expected, resNative[i], Tol);
            Assert.Equal(expected, resInterp[i], Tol);
            Assert.Equal(expected, inPlace[i], Tol);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(1000)]
    public void EvaluateBatch_MultiVariable_SoA_AndRows(int n)
    {
        using var expr3 = MathEngine.Compile("(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))", "x", "y", "z");

        var xs = new double[n];
        var ys = new double[n];
        var zs = new double[n];
        var rows = new double[n * 3];

        for (int i = 0; i < n; i++)
        {
            xs[i] = 1.5 + i * 0.1;
            ys[i] = 2.25 + (i % 7) * 0.5;
            zs[i] = 4.0 + i * 0.25;
            rows[i * 3] = xs[i];
            rows[i * 3 + 1] = ys[i];
            rows[i * 3 + 2] = zs[i];
        }

        var outSoA = new double[n];
        var outRows = new double[n];
        expr3.EvaluateBatch(xs, ys, zs, outSoA);
        expr3.EvaluateBatchRows(rows, outRows);

        for (int i = 0; i < n; i++)
        {
            double expected = (xs[i] * ys[i] + Math.Sqrt(zs[i])) / (Math.Max(xs[i], 1.0) + Math.Floor(ys[i]));
            Assert.Equal(expected, outSoA[i], Tol);
            Assert.Equal(expected, outRows[i], Tol);
        }
    }

    [Fact]
    public void EvaluateBatchRows_SupportsSixVariables_CustomFunctions_AndDisposal()
    {
        using var expr = MathEngine.Compile("a + b * 2 + c * 3 + d * 4 + e * 5 + custom(f)", "a", "b", "c", "d", "e", "f");

        const int n = 13;
        var rows = new double[n * 6];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < 6; j++) rows[i * 6 + j] = i + j + 1;
        }

        var results = new double[n];
        var customFns = new MathArguments { ["custom"] = MathArgument.From((double v) => v * 10.0) };
        expr.EvaluateBatchRows(rows, results, customFns);

        for (int i = 0; i < n; i++)
        {
            int b = i * 6;
            double expected = rows[b] + rows[b + 1] * 2 + rows[b + 2] * 3 + rows[b + 3] * 4 + rows[b + 4] * 5 + rows[b + 5] * 10.0;
            Assert.Equal(expected, results[i], Tol);
        }

        expr.Dispose();
        Assert.Throws<ObjectDisposedException>(() => expr.EvaluateBatchRows(rows, results, customFns));
    }
}
