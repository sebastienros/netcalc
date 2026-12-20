using System.Globalization;
using MicroJit.Runtime;
using Xunit;

namespace NetCalc.Tests;

public sealed class MathEngineTests
{
    private const double Tol = 1e-10;

    [Theory]
    [InlineData("42", 42.0)]
    [InlineData("3.14159", 3.14159)]
    [InlineData("1e5", 1e5)]
    [InlineData("1.5E-3", 1.5e-3)]
    [InlineData("2.5e+2", 250.0)]
    [InlineData("1 + 2 * 3", 7.0)]
    [InlineData("(1 + 2) * 3", 9.0)]
    [InlineData("10 - 3 - 2", 5.0)]
    [InlineData("20 / 4 / 2", 2.5)]
    [InlineData("10 % 3", 1.0)]
    [InlineData("-10 % 3", -1.0)]
    [InlineData("10 % -3", 1.0)]
    [InlineData("2 ^ 3 ^ 2", 512.0)]
    [InlineData("2 ** 3 ** 2", 512.0)]
    [InlineData("-2 ^ 2", -4.0)]
    [InlineData("(-2) ^ 2", 4.0)]
    [InlineData("2 ^ -3", 0.125)]
    [InlineData("--5", 5.0)]
    [InlineData("+5 + -3", 2.0)]
    [InlineData("!0", 1.0)]
    [InlineData("!5", 0.0)]
    [InlineData("!!5", 1.0)]
    [InlineData("3 < 5", 1.0)]
    [InlineData("5 <= 5", 1.0)]
    [InlineData("5 > 5", 0.0)]
    [InlineData("5 >= 5", 1.0)]
    [InlineData("3 == 3", 1.0)]
    [InlineData("3 != 4", 1.0)]
    [InlineData("1 && 2", 1.0)]
    [InlineData("1 && 0", 0.0)]
    [InlineData("0 || 2", 1.0)]
    [InlineData("0 || 0", 0.0)]
    [InlineData("1 ? 10 : 20", 10.0)]
    [InlineData("0 ? 10 : 20", 20.0)]
    [InlineData("0 ? 1 : 0 ? 2 : 3", 3.0)]
    [InlineData("1 ? 10 : 0 ? 20 : 30", 10.0)]
    [InlineData("if(2 + 2 == 4, 100, 200)", 100.0)]
    [InlineData("if(2 + 2 == 5, 100, 200)", 200.0)]
    public void ConstantExpressions_EvaluateCorrectly(string expression, double expected)
    {
        using var compiled = MathEngine.Compile(expression);
        Assert.Equal(expected, compiled.Evaluate(), Tol);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void Grammar_IsStrictlyCultureInvariant(string cultureName)
    {
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            using var expr = MathEngine.Compile("1.5 + 2.25e1 + custom(3.5, 4.5)");
            double result = expr.Evaluate(("custom", MathArgument.From((double a, double b) => a * b)));
            Assert.Equal(1.5 + 22.5 + 3.5 * 4.5, result, Tol);

            // Comma decimal separator and group separators must ALWAYS be rejected.
            Assert.False(MathEngine.TryParse("1,5", out _));
            Assert.False(MathEngine.TryParse("1,000.5", out _));
            Assert.Throws<MathParseException>(() => MathEngine.Compile("3,14 + 1"));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void BuiltInMathFunctions_AndConstants_MatchSystemMath()
    {
        using var expr = MathEngine.Compile(
            "sqrt(x) + abs(y) + floor(z) + ceil(z) + trunc(y) + min(x, y, z) + max(x, y, z) + clamp(x, 0, 10) + sin(pi / 2) + cos(0) + ln(e) + log2(8) + log10(100) + round(2.7) + round(2.345, 2) + sign(y) + cbrt(27) + hypot(3, 4) + atan2(1, 1) + exp(0) + tau");

        double x = 16.0, y = -3.7, z = 2.3;
        double expected =
            Math.Sqrt(x) + Math.Abs(y) + Math.Floor(z) + Math.Ceiling(z) + Math.Truncate(y)
            + Math.Min(Math.Min(x, y), z) + Math.Max(Math.Max(x, y), z) + Math.Clamp(x, 0, 10)
            + Math.Sin(Math.PI / 2) + Math.Cos(0) + Math.Log(Math.E) + Math.Log2(8) + Math.Log10(100)
            + Math.Round(2.7) + Math.Round(2.345, 2) + Math.Sign(y) + Math.Cbrt(27) + double.Hypot(3, 4)
            + Math.Atan2(1, 1) + Math.Exp(0) + Math.Tau;

        Assert.Equal(expected, expr.Evaluate(x, y, z), Tol);
    }

    [Fact]
    public void Variables_RegisterPath_And_BufferWindowPath_WorkCorrectly()
    {
        // 1 to 4 variables (direct register path)
        using var expr4 = MathEngine.Compile("a * 1 + b * 2 + c * 3 + d * 4", "a", "b", "c", "d");
        Assert.Equal(1 * 1 + 2 * 2 + 3 * 3 + 4 * 4, expr4.Evaluate(1, 2, 3, 4), Tol);
        Assert.Equal(1 * 1 + 2 * 2 + 3 * 3 + 4 * 4, expr4.Evaluate([1.0, 2.0, 3.0, 4.0]), Tol);

        // 6 variables (buffer window path > 4 parameters, also shadowing built-in `e`!)
        using var expr6 = MathEngine.Compile(
            "a + b * 2 + c * 3 + d * 4 + e * 5 + f * 6",
            "a", "b", "c", "d", "e", "f");

        Assert.Equal(["a", "b", "c", "d", "e", "f"], expr6.VariableNames);
        double[] values = [1, 2, 3, 4, 5, 6];
        double expected = 1 + 4 + 9 + 16 + 25 + 36;
        Assert.Equal(expected, expr6.Evaluate(values), Tol);

        using var session = expr6.CreateSession();
        Assert.Equal(expected, session.Evaluate(values), Tol);

        var named = new MathArguments
        {
            ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4, ["e"] = 5, ["f"] = 6,
        };
        Assert.Equal(expected, expr6.Evaluate(named), Tol);
    }

    [Fact]
    public void CustomOperations_PassedAtEvaluationTime_LikeArguments()
    {
        // Compile ONCE with no delegates known yet (fully cacheable by expression string!).
        using var expr = MathEngine.Compile("custom(x, y) + scale(z) + zero()");

        Assert.Equal(["x", "y", "z"], expr.VariableNames);
        Assert.Equal(3, expr.CustomFunctions.Count);

        // Call 1 with one set of delegates and values.
        var args1 = new MathArguments
        {
            ["x"] = 3.0,
            ["y"] = 4.0,
            ["z"] = 10.0,
            ["custom"] = MathArgument.From((double a, double b) => a * b + 1.0),
            ["scale"] = MathArgument.From((double v) => v * 0.5),
            ["zero"] = MathArgument.From(() => 7.0),
        };
        Assert.Equal((3 * 4 + 1) + 5 + 7, expr.Evaluate(args1), Tol);

        // Call 2 reusing the SAME cached CompiledExpression with DIFFERENT delegates!
        double r2 = expr.Evaluate(
            ("x", 3.0),
            ("y", 4.0),
            ("z", 10.0),
            ("custom", MathArgument.From((double a, double b) => a - b)),
            ("scale", MathArgument.From((double v) => v * 2.0)),
            ("zero", MathArgument.From(() => 100.0)));
        Assert.Equal((3 - 4) + 20 + 100, r2, Tol);
    }

    [Fact]
    public void Argument_CanBeRawValueOrZeroArgFunctionProvider()
    {
        using var expr = MathEngine.Compile("x * 2 + y");

        int calls = 0;
        var args = new MathArguments
        {
            ["x"] = MathArgument.From(() =>
            {
                calls++;
                return 21.0;
            }),
            ["y"] = 5.0,
        };

        Assert.Equal(47.0, expr.Evaluate(args), Tol);
        Assert.Equal(1, calls);

        // Also test on BoundExpressionEvaluator where dynamic provider re-evaluates on each call.
        var bound = expr.CreateBoundEvaluator();
        int counter = 0;
        bound.Set("x", MathArgument.From(() => (double)++counter));
        bound.Set("y", 10.0);

        Assert.Equal(12.0, bound.Evaluate(), Tol);
        Assert.Equal(14.0, bound.Evaluate(), Tol);
        Assert.Equal(16.0, bound.Evaluate(), Tol);
    }

    [Fact]
    public void CustomOperations_AllArities_IncludingHighArityAndNestedVariadic()
    {
        // Arity 3 and 4
        using var expr34 = MathEngine.Compile("f3(x, y, z) + f4(x, y, z, 10)");
        double r34 = expr34.Evaluate(
            ("x", 1.0),
            ("y", 2.0),
            ("z", 3.0),
            ("f3", MathArgument.From((double a, double b, double c) => a + b * c)),
            ("f4", MathArgument.From((double a, double b, double c, double d) => a + b + c + d)));
        Assert.Equal((1 + 6) + (1 + 2 + 3 + 10), r34, Tol);

        // Arity 5 & 6 with nested high-arity calls (tests VariadicArgStack nesting!)
        using var exprNested = MathEngine.Compile("sum(sum(x, 2, 3, 4, 5), 10, 20, 30, 40, 50) + sum(x)");
        MathVariadicFunction sumFn = static span =>
        {
            double s = 0;
            for (int i = 0; i < span.Length; i++) s += span[i];
            return s;
        };

        double rNested = exprNested.Evaluate(("x", 1.0), ("sum", MathArgument.From(sumFn)));
        Assert.Equal((1 + 2 + 3 + 4 + 5) + 10 + 20 + 30 + 40 + 50 + 1, rNested, Tol);
    }

    [Fact]
    public void CustomOperations_CompileTimeBound_AndRuntimeOverride()
    {
        var options = new MathCompileOptions
        {
            Arguments = new MathArguments
            {
                ["blend"] = MathArgument.From((double a, double b) => (a + b) / 2.0),
                ["sin"] = MathArgument.From((double x) => x * 10.0), // Override built-in!
            },
        };

        using var expr = MathEngine.Compile("blend(x, y) + sin(x)", options);

        // Direct positional evaluation uses compile-time bound delegates with zero CallState!
        Assert.Equal((4.0 + 6.0) / 2.0 + 40.0, expr.Evaluate(4.0, 6.0), Tol);

        // Runtime override replaces `blend` for this call only.
        double overridden = expr.Evaluate(
            ("x", 4.0),
            ("y", 6.0),
            ("blend", MathArgument.From((double a, double b) => a * b)));
        Assert.Equal(24.0 + 40.0, overridden, Tol);

        // Original compile-time delegate still works afterwards.
        Assert.Equal(45.0, expr.Evaluate(4.0, 6.0), Tol);
    }

    [Fact]
    public void ShortCircuiting_DoesNotInvokeUntakenBranch()
    {
        using var exprAnd = MathEngine.Compile("x && sideEffect(x)");
        using var exprOr = MathEngine.Compile("x || sideEffect(x)");
        using var exprTernary = MathEngine.Compile("x > 0 ? 10 : sideEffect(x)");
        using var exprIf = MathEngine.Compile("if(x > 0, sideEffect(x), 99)");

        int calls = 0;
        var sideEffect = MathArgument.From((double v) =>
        {
            calls++;
            return v + 1;
        });

        Assert.Equal(0.0, exprAnd.Evaluate(("x", 0.0), ("sideEffect", sideEffect)), Tol);
        Assert.Equal(0, calls);

        Assert.Equal(1.0, exprOr.Evaluate(("x", 5.0), ("sideEffect", sideEffect)), Tol);
        Assert.Equal(0, calls);

        Assert.Equal(10.0, exprTernary.Evaluate(("x", 1.0), ("sideEffect", sideEffect)), Tol);
        Assert.Equal(0, calls);

        Assert.Equal(99.0, exprIf.Evaluate(("x", -1.0), ("sideEffect", sideEffect)), Tol);
        Assert.Equal(0, calls);

        // Now verify taken branch DOES invoke sideEffect.
        Assert.Equal(6.0, exprIf.Evaluate(("x", 5.0), ("sideEffect", sideEffect)), Tol);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void BoundExpressionEvaluator_And_Session_ReuseZeroAlloc()
    {
        using var expr = MathEngine.Compile("custom(x, y) * 2 + z");

        var bound = expr.CreateBoundEvaluator();
        bound.Set("custom", MathArgument.From((double a, double b) => a + b * 3));
        bound.Set("z", 5.0);

        for (int i = 0; i < 100; i++)
        {
            bound.SetVariable(0, i);
            bound.SetVariable(1, i + 1);
            double expected = (i + (i + 1) * 3) * 2 + 5.0;
            Assert.Equal(expected, bound.Evaluate(), Tol);
        }

        // Also test session with custom functions bound once on session.
        using var session = expr.CreateSession(new MathArguments
        {
            ["custom"] = MathArgument.From((double a, double b) => a * b),
        });
        Assert.Equal((3 * 4) * 2 + 5, session.Evaluate(3.0, 4.0, 5.0), Tol);
        Assert.Equal((5 * 6) * 2 + 1, session.Evaluate(5.0, 6.0, 1.0), Tol);
    }

    [Fact]
    public void NativeJit_And_Interpreter_ProduceIdenticalResults()
    {
        string[] expressions =
        [
            "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
            "(x * y + sqrt(abs(z))) / (max(x, 1.0) + floor(y))",
            "if(x > 10, x * y * 0.85, x * y) + min(z, 25.0) - abs(y)",
            "sin(x) * cos(y) + pow(abs(z), 1.5) + (x % 3.5)",
            "(x > 0 && y > 0) ? custom(x, y) : custom(y, z)",
        ];

        var args = new MathArguments
        {
            ["x"] = 12.5,
            ["y"] = 4.75,
            ["z"] = -16.0,
            ["custom"] = MathArgument.From((double a, double b) => a * 2.5 - b),
        };

        foreach (var text in expressions)
        {
            using var nativeExpr = MathEngine.Compile(text, new MathCompileOptions { Backend = JitBackendKind.NativeJit });
            using var interpExpr = MathEngine.Compile(text, new MathCompileOptions { Backend = JitBackendKind.Interpreter });

            Assert.True(nativeExpr.MachineCodeBytes > 0);
            Assert.Equal(0, interpExpr.MachineCodeBytes);

            double rNative = nativeExpr.Evaluate(args);
            double rInterp = interpExpr.Evaluate(args);
            Assert.Equal(rInterp, rNative, Tol);
        }
    }

    [Fact]
    public void Caching_ConcurrentEvaluation_And_SafeDisposal()
    {
        using var arena = new CodeArena(slabSizeBytes: 32 * 1024);
        using var cache = new MathExpressionCache(new MathCompileOptions
        {
            CodeArena = arena,
            RetainIr = false,
        });

        var expr1 = cache.GetOrCompile("x * x + y * y");
        var expr2 = cache.GetOrCompile("x * x + y * y");
        Assert.Same(expr1, expr2);
        Assert.Equal(1, cache.Count);

        // Multi-threaded concurrent evaluation of the same cached CompiledExpression.
        Parallel.For(0, 1000, i =>
        {
            double x = i * 0.5;
            double y = i * 0.25;
            double result = expr1.Evaluate(x, y);
            Assert.Equal(x * x + y * y, result, Tol);
        });

        // Evicting disposes the compiled asset.
        Assert.True(cache.Remove("x * x + y * y"));
        Assert.True(expr1.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => expr1.Evaluate(1.0, 2.0));

        // Cache Dispose cleans up all remaining compiled assets.
        var expr3 = cache.GetOrCompile("x + 1");
        Assert.False(expr3.IsDisposed);
        cache.Dispose();
        Assert.True(expr3.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => cache.GetOrCompile("x + 2"));
    }

    [Fact]
    public void ErrorHandling_MissingArgs_WrongArity_And_ParseErrors()
    {
        // Missing variable
        using var exprVar = MathEngine.Compile("x + y");
        Assert.Throws<MathEvaluationException>(() => exprVar.Evaluate(("x", 1.0)));

        // Missing custom function
        using var exprFn = MathEngine.Compile("custom(x, y)");
        Assert.Throws<MathEvaluationException>(() => exprFn.Evaluate(("x", 1.0), ("y", 2.0)));

        // Number passed where function expected
        Assert.Throws<MathEvaluationException>(() =>
            exprFn.Evaluate(("x", 1.0), ("y", 2.0), ("custom", 42.0)));

        // Wrong arity function passed
        Assert.Throws<MathEvaluationException>(() =>
            exprFn.Evaluate(("x", 1.0), ("y", 2.0), ("custom", MathArgument.From((double a) => a))));

        // Multi-arg function passed for variable
        Assert.Throws<MathEvaluationException>(() =>
            exprVar.Evaluate(("x", MathArgument.From((double a, double b) => a + b)), ("y", 2.0)));

        // Parse error reports exact location
        var parseEx = Assert.Throws<MathParseException>(() => MathEngine.Compile("1 + * 2"));
        Assert.Equal(1, parseEx.Line);
        Assert.True(parseEx.Offset >= 4);

        // Variadic exception recovers scratch stack cleanly
        using var exprVar5 = MathEngine.Compile("boom(1, 2, 3, 4, 5)");
        Assert.Throws<InvalidOperationException>(() =>
            exprVar5.Evaluate(("boom", MathArgument.From((MathVariadicFunction)(_ => throw new InvalidOperationException("boom"))))));

        // Subsequent call on same thread still works cleanly
        double ok = exprVar5.Evaluate(("boom", MathArgument.From((MathVariadicFunction)(s => s[0] + s[4]))));
        Assert.Equal(6.0, ok, Tol);
    }
}
