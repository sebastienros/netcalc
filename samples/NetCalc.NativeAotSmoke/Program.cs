using System.Runtime.CompilerServices;
using MicroJit.Runtime;
using NetCalc;

Console.WriteLine($"NetCalc NativeAOT Smoke Test (IsDynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}, IsDynamicCodeCompiled={RuntimeFeature.IsDynamicCodeCompiled})");

// 1. One-shot direct evaluation (zero AST, zero compilation)
double oneShot = MathEngine.Evaluate("(a * b + c) / (a - b) * 2.5 - c / (b + 0.75)", ("a", 5.0), ("b", 10.0), ("c", 60.5));
double expectedOneShot = (5.0 * 10.0 + 60.5) / (5.0 - 10.0) * 2.5 - 60.5 / (10.0 + 0.75);
AssertClose("OneShot", expectedOneShot, oneShot);

// 2. Compiled scalar + Session (native x64/ARM64 machine code even inside NativeAOT)
using (var poly = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z"))
{
    if (poly.MachineCodeBytes <= 0)
        throw new InvalidOperationException($"Expected native machine code, got {poly.MachineCodeBytes} bytes.");

    double expectedPoly = 12.5 * 12.5 * 3.5 + 4.75 * 2.25 - 16.0 * 0.5 + 1.0;
    AssertClose("Evaluate", expectedPoly, poly.Evaluate(12.5, 4.75, 16.0));

    using var session = poly.CreateSession();
    AssertClose("Session", expectedPoly, session.Evaluate(12.5, 4.75, 16.0));

    // 3. Batch evaluation
    double[] rows = [12.5, 4.75, 16.0, 2.0, 3.0, 4.0];
    double[] results = new double[2];
    poly.EvaluateBatchRows(rows, results);
    AssertClose("BatchRows[0]", expectedPoly, results[0]);
    AssertClose("BatchRows[1]", 2.0 * 2.0 * 3.5 + 3.0 * 2.25 - 4.0 * 0.5 + 1.0, results[1]);
}

// 4. Native transcendentals
using (var trig = MathEngine.Compile("sin(x) * cos(y) + sqrt(abs(z))", "x", "y", "z"))
{
    double expectedTrig = Math.Sin(1.2) * Math.Cos(0.7) + Math.Sqrt(Math.Abs(-9.0));
    AssertClose("Transcendental", expectedTrig, trig.Evaluate(1.2, 0.7, -9.0));
}

// 5. Custom delegate operations
using (var custom = MathEngine.Compile("blend(x, y) + offset", new MathCompileOptions
{
    ParameterNames = ["x", "y"],
    Constants = new Dictionary<string, double> { ["offset"] = 10.0 },
    Arguments = new MathArguments
    {
        ["blend"] = new Func<double, double, double>((a, b) => a * 0.7 + b * 0.3),
    },
}))
{
    AssertClose("CustomDelegate", 20.0 * 0.7 + 40.0 * 0.3 + 10.0, custom.Evaluate(20.0, 40.0));
}

// 6. Tier-1 dynamic business rule (booleans, strings, dates, durations, null-coalescing)
using (var rule = MathEngine.Compile("!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')"))
{
    bool allowed = rule.EvaluateBoolean(
        ("isCancelled", false),
        ("tier", "gold"),
        ("email", "VIP.User@example.com"),
        ("expiresAt", CalcValue.Null),
        ("createdAt", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
    if (!allowed)
        throw new InvalidOperationException("Tier-1 business rule smoke test returned false.");
}

// 7. Adaptive tiered optimization (O1 -> O2 with if-conversion unlocking SIMD batch in NativeAOT)
using (var discount = MathEngine.Compile("if(x > 10, x * y * 0.85, x * y) + z * 0.1", new MathCompileOptions
{
    ParameterNames = ["x", "y", "z"],
    Tiering = MathCompileOptions.DefaultTiering with { HotThreshold = 16, BackgroundCompilation = false },
}))
{
    if (discount.CurrentOptimizationLevel != OptimizationLevel.O1)
        throw new InvalidOperationException($"Expected initial tier O1, got {discount.CurrentOptimizationLevel}.");

    double[] xs = new double[32];
    double[] ys = new double[32];
    double[] zs = new double[32];
    double[] res = new double[32];
    for (int i = 0; i < xs.Length; i++) { xs[i] = i; ys[i] = 2.0; zs[i] = 10.0; }

    discount.EvaluateBatch(xs, ys, zs, res);

    if (discount.CurrentOptimizationLevel != OptimizationLevel.O2)
        throw new InvalidOperationException($"Expected promoted tier O2, got {discount.CurrentOptimizationLevel}.");
    if (!discount.HasSimdBatchKernel)
        throw new InvalidOperationException("Expected O2 if-conversion to unlock SIMD batch kernel.");

    AssertClose("TieredDiscount[5]", 5.0 * 2.0 + 1.0, res[5]);
    AssertClose("TieredDiscount[20]", 20.0 * 2.0 * 0.85 + 1.0, res[20]);
}

Console.WriteLine("All NetCalc NativeAOT smoke checks PASSED!");

static void AssertClose(string name, double expected, double actual)
{
    if (Math.Abs(expected - actual) > 1e-9)
        throw new InvalidOperationException($"Smoke check '{name}' failed: expected {expected}, got {actual}.");
}
