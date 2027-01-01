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

// 8. MicroJit 0.4.2 Phase 1: Unmanaged struct + nested struct + span batch
{
    var dimSchema = MathModelSchema.ForStruct<AotDim>()
        .Field("w", (ref AotDim d) => ref d.W)
        .Field("h", (ref AotDim d) => ref d.H);
    var lineSchema = MathModelSchema.ForStruct<AotLineStruct>()
        .Field("price", (ref AotLineStruct l) => ref l.Price)
        .Field("qty", (ref AotLineStruct l) => ref l.Qty)
        .StructField("dim", (ref AotLineStruct l) => ref l.Dim, dimSchema);

    using var structExpr = MathEngine.Compile("price * qty + dim.w * dim.h", lineSchema);
    var rows = new AotLineStruct[8];
    for (int i = 0; i < rows.Length; i++)
    {
        rows[i] = new AotLineStruct { Price = 10.0 + i, Qty = 2, Dim = new AotDim { W = 3.0, H = 4.0 } };
    }
    var outVals = new double[rows.Length];
    structExpr.EvaluateBatch(rows, outVals);
    AssertClose("Phase1StructSingle", 10.0 * 2 + 12.0, structExpr.Evaluate(in rows[0]));
    AssertClose("Phase1StructBatch[7]", 17.0 * 2 + 12.0, outVals[7]);
}

// 9. MicroJit 0.4.2 Phases 2 & 4: Managed class, strings, DateTime?, embedded struct-in-class, and GC write-barrier string batch
{
    var dimSchema = MathModelSchema.ForStruct<AotDim>()
        .Field("w", (ref AotDim d) => ref d.W)
        .Field("h", (ref AotDim d) => ref d.H);
    var orderSchema = MathModelSchema.ForClass<AotOrder>()
        .Field("isCancelled", (AotOrder o) => ref o.IsCancelled)
        .Field("tier", (AotOrder o) => ref o.Tier)
        .Field("email", (AotOrder o) => ref o.Email)
        .Field("createdAt", (AotOrder o) => ref o.CreatedAt)
        .Field("expiresAt", (AotOrder o) => ref o.ExpiresAt)
        .StructField("bounds", (AotOrder o) => ref o.Bounds, dimSchema);

    using var objRule = MathEngine.Compile(
        "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')",
        orderSchema);
    using var objArea = MathEngine.Compile("bounds.w * bounds.h", orderSchema);
    using var objLabel = MathEngine.Compile("tier == 'gold' ? 'VIP_GOLD' : 'STD'", orderSchema);

    var orders = new[]
    {
        new AotOrder
        {
            IsCancelled = false,
            Tier = "gold",
            Email = "VIP.Aot@example.com",
            CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ExpiresAt = null,
            Bounds = new AotDim { W = 5.0, H = 6.0 },
        },
        new AotOrder
        {
            IsCancelled = false,
            Tier = "silver",
            Email = "regular@example.com",
            CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ExpiresAt = null,
            Bounds = new AotDim { W = 2.0, H = 3.0 },
        },
    };

    if (!objRule.EvaluateBoolean(orders[0]) || objRule.EvaluateBoolean(orders[1]))
        throw new InvalidOperationException("Phase 2 class business rule check failed in NativeAOT.");
    AssertClose("Phase4EmbeddedStruct", 30.0, objArea.Evaluate(orders[0]));

    var labels = new string?[2];
    objLabel.EvaluateBatchStrings(orders, labels);
    if (labels[0] != "VIP_GOLD" || labels[1] != "STD")
        throw new InvalidOperationException($"Phase 4 write-barrier string batch failed: [{labels[0]}, {labels[1]}].");
}

// 10. MicroJit 0.4.2 Phase 3: Polymorphic GDV + Tiered Inline Cache Specialization & Deopt in NativeAOT
{
    var stdSchema = MathModelSchema.ForClass<AotStdLine>()
        .Field("price", (AotStdLine l) => ref l.Price)
        .Field("qty", (AotStdLine l) => ref l.Qty)
        .Constant("discount", 0.0);
    var vipSchema = MathModelSchema.ForClass<AotVipLine>()
        .Field("price", (AotVipLine l) => ref l.Price)
        .Field("qty", (AotVipLine l) => ref l.Qty)
        .Field("discount", (AotVipLine l) => ref l.Discount);

    var polySchema = MathModelSchema.ForPolymorphic<IAotLine>()
        .Variant(stdSchema)
        .Variant(vipSchema);

    using var polyExpr = MathEngine.Compile("price * qty * (1 - discount)", polySchema, new MathCompileOptions
    {
        Tiering = TieringOptions.Default with
        {
            InitialTier = ExecutionTier.O0,
            HotThreshold = 16,
            DeoptMissThreshold = 4,
            BackgroundCompilation = false,
            EnableInlineCacheSpecialization = true,
        },
    });

    var std = new AotStdLine { Price = 20.0, Qty = 5 };
    var vip = new AotVipLine { Price = 20.0, Qty = 5, Discount = 0.25 };

    for (int i = 0; i < 32; i++) AssertClose("Phase3PolyMono", 100.0, polyExpr.Evaluate(std));
    for (int i = 0; i < 16; i++) AssertClose("Phase3PolyBi", 75.0, polyExpr.Evaluate(vip));

    if (polyExpr.DeoptCount < 1)
        throw new InvalidOperationException($"Expected Phase 3 GDV inline-cache deopt >= 1 in NativeAOT, got {polyExpr.DeoptCount}.");
}

Console.WriteLine("All NetCalc NativeAOT smoke checks PASSED!");

static void AssertClose(string name, double expected, double actual)
{
    if (Math.Abs(expected - actual) > 1e-9)
        throw new InvalidOperationException($"Smoke check '{name}' failed: expected {expected}, got {actual}.");
}

struct AotDim { public double W; public double H; }
struct AotLineStruct { public double Price; public int Qty; public AotDim Dim; }
sealed class AotOrder
{
    public bool IsCancelled;
    public string Tier = string.Empty;
    public string Email = string.Empty;
    public DateTime CreatedAt;
    public DateTime? ExpiresAt;
    public AotDim Bounds;
}
interface IAotLine { }
sealed class AotStdLine : IAotLine { public double Price; public int Qty; }
sealed class AotVipLine : IAotLine { public int Qty; public double Price; public double Discount; }
