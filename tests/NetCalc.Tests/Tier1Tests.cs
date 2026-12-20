using System.Globalization;
using MicroJit.Runtime;
using Xunit;

namespace NetCalc.Tests;

public sealed class Tier1Tests
{
    private const double Tol = 1e-10;

    // =========================================================================
    // 1. Boolean Algebra
    // =========================================================================

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("TRUE", true)]
    [InlineData("False", false)]
    [InlineData("!true", false)]
    [InlineData("!false", true)]
    [InlineData("not true", false)]
    [InlineData("NOT false", true)]
    [InlineData("true and true", true)]
    [InlineData("true and false", false)]
    [InlineData("false or true", true)]
    [InlineData("false or false", false)]
    [InlineData("true xor true", false)]
    [InlineData("true xor false", true)]
    [InlineData("false xor true", true)]
    [InlineData("false xor false", false)]
    [InlineData("true or false and false", true)]       // AND binds tighter than OR
    [InlineData("false and true or true", true)]
    [InlineData("not false and true", true)]            // NOT binds tighter than AND
    [InlineData("true xor false or false", true)]
    [InlineData("1 <> 2", true)]
    [InlineData("2 <> 2", false)]
    [InlineData("true == true", true)]
    [InlineData("true != false", true)]
    [InlineData("false < true", true)]
    public void BooleanAlgebra_ConstantExpressions(string expression, bool expected)
    {
        using var compiled = MathEngine.Compile(expression);
        Assert.Equal(expected, compiled.EvaluateBoolean());
        var val = compiled.EvaluateValue();
        Assert.Equal(CalcValueKind.Boolean, val.Kind);
        Assert.Equal(expected, val.AsBoolean());
    }

    [Fact]
    public void BooleanAlgebra_KeywordsDoNotShadowIdentifiers()
    {
        using var expr = MathEngine.Compile("not_found + order + and_flag + xor_mask + in_stock + true_val + false1 + null_count");
        Assert.Equal(
            ["not_found", "order", "and_flag", "xor_mask", "in_stock", "true_val", "false1", "null_count"],
            expr.VariableNames);
        Assert.Equal(36.0, expr.Evaluate([1, 2, 3, 4, 5, 6, 7, 8]), Tol);
    }

    [Fact]
    public void BooleanAlgebra_FastPath_AndShortCircuiting()
    {
        using var fastBool = MathEngine.Compile("x > 10 and y < 5 or (x == 0 xor y == 0)", "x", "y");
        Assert.False(fastBool.IsDynamic); // Uses unboxed native F64 fast-path!
        Assert.True(fastBool.EvaluateBoolean(15, 2));
        Assert.False(fastBool.EvaluateBoolean(5, 2));
        Assert.True(fastBool.EvaluateBoolean(0, 2));
        Assert.False(fastBool.EvaluateBoolean(0, 0));

        // Short-circuiting with word operators on both fast-path and dynamic path
        int calls = 0;
        var probe = MathArgument.From((CalcValue v) =>
        {
            calls++;
            return CalcValue.True;
        });

        using var dynAnd = MathEngine.Compile("name == 'Bob' and probe(name)");
        Assert.False(dynAnd.EvaluateBoolean(("name", "Alice"), ("probe", probe)));
        Assert.Equal(0, calls);

        using var dynOr = MathEngine.Compile("name == 'Alice' or probe(name)");
        Assert.True(dynOr.EvaluateBoolean(("name", "Alice"), ("probe", probe)));
        Assert.Equal(0, calls);

        Assert.True(dynOr.EvaluateBoolean(("name", "Bob"), ("probe", probe)));
        Assert.Equal(1, calls);
    }

    // =========================================================================
    // 2. Numbers (Int64 + Double)
    // =========================================================================

    [Fact]
    public void Numbers_ExactInt64Precision_AndFloatDivision()
    {
        // Preserves full 64-bit integer precision beyond 2^53 where double loses precision.
        var bigSum = MathEngine.EvaluateValue("9007199254740993 + 1");
        Assert.Equal(CalcValueKind.Integer, bigSum.Kind);
        Assert.Equal(9007199254740994L, bigSum.AsInt64());

        // Dynamic integer arithmetic with variables
        using var bigExpr = MathEngine.Compile("a + 1");
        var res = bigExpr.EvaluateValue(("a", 9007199254740993L));
        Assert.Equal(9007199254740994L, res.AsInt64());

        // Mathematical division always yields floating-point (5 / 2 == 2.5)
        Assert.Equal(2.5, MathEngine.Evaluate("5 / 2"), Tol);

        // Cross-numeric equality
        Assert.True(MathEngine.EvaluateBoolean("5 == 5.0"));
        Assert.True(MathEngine.EvaluateBoolean("5 < 5.5"));
    }

    // =========================================================================
    // 3. Strings
    // =========================================================================

    [Fact]
    public void Strings_LiteralsEscapesConcatComparisonAndMembership()
    {
        Assert.Equal("hello world", MathEngine.EvaluateString("'hello' + \" \" + 'world'"));
        Assert.Equal("line1\nline2\t\"quoted\"\\'A", MathEngine.EvaluateString("\"line1\\nline2\\t\\\"quoted\\\"\\\\'\\u0041\""));
        Assert.True(MathEngine.EvaluateBoolean("'apple' < 'banana'"));
        Assert.True(MathEngine.EvaluateBoolean("\"abc\" == 'abc'"));
        Assert.True(MathEngine.EvaluateBoolean("'abc' <> 'def'"));
        Assert.True(MathEngine.EvaluateBoolean("'cat' in 'concatenate'"));
        Assert.False(MathEngine.EvaluateBoolean("'dog' in 'concatenate'"));
    }

    [Fact]
    public void Strings_BuiltInFunctions()
    {
        using var expr = MathEngine.Compile(
            "concat(toUpper(trim(first)), '-', toLower(replace(last, ' ', '_')), ':', string(length(trim(first))))");

        string result = expr.EvaluateString(("first", "  Alice  "), ("last", "Van Der Berg"));
        Assert.Equal("ALICE-van_der_berg:5", result);

        Assert.True(MathEngine.EvaluateBoolean("startsWith(s, 'Pre') and endsWith(s, 'Suf') and contains(s, 'Mid')", ("s", "PreMidSuf")));
        Assert.Equal(3L, MathEngine.EvaluateValue("indexOf(s, 'Mid')", ("s", "PreMidSuf")).AsInt64());
        Assert.Equal("Mid", MathEngine.EvaluateString("substring(s, 3, 3)", ("s", "PreMidSuf")));
        Assert.Equal("Suf", MathEngine.EvaluateString("slice(s, -3)", ("s", "PreMidSuf")));
        Assert.Equal("Pre", MathEngine.EvaluateString("left(s, 3)", ("s", "PreMidSuf")));
        Assert.Equal("Suf", MathEngine.EvaluateString("right(s, 3)", ("s", "PreMidSuf")));
        Assert.Equal("00042", MathEngine.EvaluateString("padLeft('42', 5, '0')"));
        Assert.Equal("hi...", MathEngine.EvaluateString("padRight('hi', 5, '.')"));
        Assert.Equal("abc  ", MathEngine.EvaluateString("trimStart('  abc  ')"));
        Assert.Equal("  abc", MathEngine.EvaluateString("trimEnd('  abc  ')"));
    }

    [Fact]
    public void PolymorphicExpression_FastPathUpgradesLazilyForStringsAndDates()
    {
        using var addExpr = MathEngine.Compile("a + b");
        Assert.False(addExpr.IsDynamic); // Starts on unboxed F64 fast-path!

        // Numeric calls use the unboxed native F64 fast-path
        Assert.Equal(7.0, addExpr.Evaluate(3.0, 4.0), Tol);

        // Passing strings transparently upgrades to dynamic companion module
        Assert.Equal("Hello, NetCalc", addExpr.EvaluateString(("a", "Hello, "), ("b", "NetCalc")));

        // Passing DateTime + TimeSpan also works on the exact same cached CompiledExpression
        var dt = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(
            new DateTime(2026, 12, 19, 12, 30, 0, DateTimeKind.Utc),
            addExpr.EvaluateDateTime(("a", dt), ("b", TimeSpan.FromMinutes(150))));

        // Disposing releases both primary and dynamic companion modules cleanly
        addExpr.Dispose();
        Assert.True(addExpr.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => addExpr.EvaluateString(("a", "x"), ("b", "y")));
    }

    // =========================================================================
    // 4. Dates, Timestamps & Durations
    // =========================================================================

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    [InlineData("en-US")]
    public void DatesAndDurations_CultureInvariantParsingAndArithmetic(string cultureName)
    {
        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            Assert.Equal(
                new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc),
                MathEngine.EvaluateDateTime("date('2026-12-19')"));

            Assert.Equal(
                new DateTime(2026, 12, 19, 8, 30, 0, DateTimeKind.Utc),
                MathEngine.EvaluateDateTime("timestamp('2026-12-19T10:30:00+02:00')"));

            Assert.Equal(
                new DateTime(2026, 12, 19, 14, 15, 30, DateTimeKind.Utc),
                MathEngine.EvaluateDateTime("datetime(2026, 12, 19, 14, 15, 30)"));

            // Compound Go/CEL-style duration and standard invariant TimeSpan format
            Assert.Equal(
                new TimeSpan(1, 2, 30, 15, 500),
                MathEngine.EvaluateTimeSpan("duration('1d2h30m15s500ms')"));

            Assert.Equal(
                TimeSpan.FromMinutes(-30),
                MathEngine.EvaluateTimeSpan("duration('-30m')"));

            Assert.Equal(
                new TimeSpan(1, 30, 0),
                MathEngine.EvaluateTimeSpan("timespan('01:30:00')"));

            // Arithmetic: timestamp + duration, duration + timestamp, timestamp - timestamp, duration scaling
            Assert.Equal(
                new DateTime(2026, 12, 20, 2, 30, 0, DateTimeKind.Utc),
                MathEngine.EvaluateDateTime("date('2026-12-19') + duration('1d2h30m')"));

            Assert.Equal(
                new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc),
                MathEngine.EvaluateDateTime("hours(12) + date('2026-12-19')"));

            Assert.Equal(
                TimeSpan.FromDays(10),
                MathEngine.EvaluateTimeSpan("date('2026-12-29') - date('2026-12-19')"));

            Assert.Equal(
                TimeSpan.FromHours(7.5),
                MathEngine.EvaluateTimeSpan("(hours(2) + minutes(30)) * 3"));

            Assert.Equal(
                4.0,
                MathEngine.Evaluate("days(2) / hours(12)"),
                Tol);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void DatesAndDurations_ComponentsAndTemporalFunctions()
    {
        var dt = new DateTime(2026, 12, 19, 15, 45, 30, 250, DateTimeKind.Utc);
        using var compExpr = MathEngine.Compile(
            "year(d) * 10000 + month(d) * 100 + day(d) + hour(d) + minute(d) + second(d) + millisecond(d) + dayOfWeek(d) + dayOfYear(d)");

        double expected = 20261219 + 15 + 45 + 30 + 250 + (int)dt.DayOfWeek + dt.DayOfYear;
        Assert.Equal(expected, compExpr.Evaluate(("d", dt)), Tol);

        // Total duration accessors
        using var durExpr = MathEngine.Compile("totalHours(d) + totalMinutes(d) + totalSeconds(d)");
        var ts = TimeSpan.FromHours(1.5);
        Assert.Equal(1.5 + 90.0 + 5400.0, durExpr.Evaluate(("d", ts)), Tol);

        // now() / utcNow() / today() must NOT be constant-folded
        using var nowExpr = MathEngine.Compile("utcNow() >= today() and now() < today() + days(2)");
        Assert.True(nowExpr.EvaluateBoolean());
    }

    // =========================================================================
    // 5. Null Handling & Type Conversions
    // =========================================================================

    [Fact]
    public void NullHandling_EqualityCoalescingAndShortCircuiting()
    {
        Assert.True(MathEngine.EvaluateBoolean("null == null"));
        Assert.True(MathEngine.EvaluateBoolean("null != 0"));
        Assert.True(MathEngine.EvaluateBoolean("null != ''"));
        Assert.True(MathEngine.EvaluateBoolean("null != false"));
        Assert.True(MathEngine.EvaluateBoolean("isNull(x)", ("x", MathArgument.Null)));
        Assert.False(MathEngine.EvaluateBoolean("isNull(x)", ("x", 0)));

        // ?? and coalesce short-circuiting
        int calls = 0;
        var fallback = MathArgument.From(() =>
        {
            calls++;
            return CalcValue.FromString("computed");
        });

        using var exprCoalesceOp = MathEngine.Compile("a ?? b ?? fallback()");
        Assert.Equal("primary", exprCoalesceOp.EvaluateString(("a", "primary"), ("b", MathArgument.Null), ("fallback", fallback)));
        Assert.Equal(0, calls);

        Assert.Equal("secondary", exprCoalesceOp.EvaluateString(("a", MathArgument.Null), ("b", "secondary"), ("fallback", fallback)));
        Assert.Equal(0, calls);

        Assert.Equal("computed", exprCoalesceOp.EvaluateString(("a", MathArgument.Null), ("b", MathArgument.Null), ("fallback", fallback)));
        Assert.Equal(1, calls);

        using var exprCoalesceFn = MathEngine.Compile("coalesce(a, b, fallback())");
        calls = 0;
        Assert.Equal("hit", exprCoalesceFn.EvaluateString(("a", MathArgument.Null), ("b", "hit"), ("fallback", fallback)));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void TypeConversions_WorkAcrossTier1Types()
    {
        Assert.Equal(42L, MathEngine.EvaluateValue("int('42')").AsInt64());
        Assert.Equal(3L, MathEngine.EvaluateValue("int(3.9)").AsInt64());
        Assert.Equal(3.14, MathEngine.Evaluate("double('3.14')"), Tol);
        Assert.True(MathEngine.EvaluateBoolean("bool('true')"));
        Assert.False(MathEngine.EvaluateBoolean("bool(null)"));
        Assert.Equal("123.5", MathEngine.EvaluateString("string(123.5)"));
        Assert.Equal("true", MathEngine.EvaluateString("string(true)"));
        Assert.Equal("null", MathEngine.EvaluateString("string(null)"));
    }

    // =========================================================================
    // 6. Combined Business Rules, Custom CalcValue Ops, BoundEvaluator & Parity
    // =========================================================================

    [Fact]
    public void RealWorldRule_CombinesAllTier1Features_AndMatchesInterpreterParity()
    {
        const string rule =
            "!isCancelled " +
            "and (tier == 'gold' or tier == 'platinum') " +
            "and startsWith(toLower(email), 'vip') " +
            "and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d') " +
            "and (discount ?? 0) >= 0.1 " +
            "and customCheck(tier, total)";

        var args = new MathArguments
        {
            ["isCancelled"] = false,
            ["tier"] = "gold",
            ["email"] = "VIP.Alice@example.com",
            ["expiresAt"] = MathArgument.Null,
            ["createdAt"] = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ["discount"] = 0.15,
            ["total"] = 250.0,
            ["customCheck"] = MathArgument.From((CalcValue tier, CalcValue total) =>
                CalcValue.FromBoolean(tier.AsString() == "gold" && total.AsDouble() >= 100.0)),
        };

        using var nativeExpr = MathEngine.Compile(rule, new MathCompileOptions { Backend = JitBackendKind.NativeJit });
        using var interpExpr = MathEngine.Compile(rule, new MathCompileOptions { Backend = JitBackendKind.Interpreter });

        Assert.True(nativeExpr.MachineCodeBytes > 0);
        Assert.True(nativeExpr.EvaluateBoolean(args));
        Assert.Equal(interpExpr.EvaluateValue(args), nativeExpr.EvaluateValue(args));

        // Flip discount to null -> falls back to 0 -> rule becomes false
        args["discount"] = MathArgument.Null;
        Assert.False(nativeExpr.EvaluateBoolean(args));
        Assert.Equal(interpExpr.EvaluateValue(args), nativeExpr.EvaluateValue(args));
    }

    [Fact]
    public void BoundExpressionEvaluator_DynamicReusedAcrossCalls_WithCustomCalcFunctions()
    {
        using var expr = MathEngine.Compile("formatTag(prefix, name, count, active, createdAt)");

        var bound = expr.CreateBoundEvaluator()
            .Set("formatTag", MathArgument.From((CalcVariadicFunction)(span =>
                CalcValue.FromString($"{span[0].AsString()}:{span[1].AsString()}#{span[2].AsInt64()}:{span[3].AsBoolean()}:{span[4].AsDateTime():yyyy-MM-dd}"))));

        int seq = 0;
        bound.Set("prefix", "USR")
             .Set("count", MathArgument.From(() => CalcValue.FromInt64(++seq)))
             .Set("active", true)
             .Set("createdAt", new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc));

        bound.Set("name", "Alice");
        Assert.Equal("USR:Alice#1:True:2026-12-19", bound.EvaluateString());

        bound.Set("name", "Bob");
        Assert.Equal("USR:Bob#2:True:2026-12-19", bound.EvaluateString());
    }

    [Fact]
    public void DynamicErrors_InvalidOperationsAndFormats_ThrowMathEvaluationException()
    {
        Assert.Throws<MathEvaluationException>(() => MathEngine.EvaluateValue("'a' - 'b'"));
        Assert.Throws<MathEvaluationException>(() => MathEngine.EvaluateValue("null < 5"));
        Assert.Throws<MathEvaluationException>(() => MathEngine.EvaluateValue("date('not-a-date')"));
        Assert.Throws<MathEvaluationException>(() => MathEngine.EvaluateValue("duration('not-a-duration')"));
        Assert.Throws<MathEvaluationException>(() => MathEngine.EvaluateValue("1 in 'abc'"));
    }
}
