using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using MicroJit.Runtime;

namespace NetCalc.Benchmarks;

/// <summary>
/// Compares MicroJit 0.4.0 optimization presets (<c>O0</c>–<c>Oz</c>) and adaptive tiered compilation policies
/// (<c>O0→O2</c>, <c>O1→O2</c>, <c>Interpreter→O2</c>) across cold compile latency, steady-state scalar execution,
/// conditional/CSE expressions, and SIMD/loop batch workloads.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class ColdOptimizationBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;

    private const bool IsCancelled = false;
    private const string Tier = "gold";
    private const string Email = "VIP.Alice@example.com";
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = new(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string PolyExpr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";
    private const string PricingExpr = "if(x > 10, (x * y + sqrt(z)) * 0.85, (x * y + sqrt(z)) * 1.15) + (x * y) * 0.05";
    private const string RuleExpr =
        "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

    [Params("Polynomial", "PricingCse", "Tier1Rule")]
    public string Scenario { get; set; } = "Polynomial";

    private MathCompileOptions _o0 = null!;
    private MathCompileOptions _o1 = null!;
    private MathCompileOptions _o2 = null!;
    private MathCompileOptions _o3 = null!;
    private MathCompileOptions _os = null!;
    private MathCompileOptions _oz = null!;
    private MathCompileOptions _tieredO0ToO2 = null!;
    private MathCompileOptions _tieredO1ToO2 = null!;
    private MathCompileOptions _tieredInterpToO2 = null!;

    [GlobalSetup]
    public void Setup()
    {
        string[]? paramNames = Scenario == "Tier1Rule" ? null : ["x", "y", "z"];

        _o0 = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O0 };
        _o1 = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O1 };
        _o2 = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O2 };
        _o3 = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O3 };
        _os = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.Os };
        _oz = new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.Oz };
        _tieredO0ToO2 = new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default,
        };
        _tieredO1ToO2 = new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default with { InitialTier = ExecutionTier.O1 },
        };
        _tieredInterpToO2 = new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 16,
            },
        };
    }

    private double CompileAndEval(MathCompileOptions options)
    {
        if (Scenario == "Tier1Rule")
        {
            using var compiled = MathEngine.Compile(RuleExpr, options);
            return compiled.EvaluateBoolean(
                ("isCancelled", IsCancelled),
                ("tier", Tier),
                ("email", Email),
                ("expiresAt", ExpiresAt),
                ("createdAt", CreatedAt)) ? 1.0 : 0.0;
        }

        string text = Scenario == "Polynomial" ? PolyExpr : PricingExpr;
        using var expr = MathEngine.Compile(text, options);
        return expr.Evaluate(X, Y, Z);
    }

    [Benchmark(Baseline = true)] public double Static_O1() => CompileAndEval(_o1);
    [Benchmark] public double Static_O0() => CompileAndEval(_o0);
    [Benchmark] public double Static_O2() => CompileAndEval(_o2);
    [Benchmark] public double Static_O3() => CompileAndEval(_o3);
    [Benchmark] public double Static_Os() => CompileAndEval(_os);
    [Benchmark] public double Static_Oz() => CompileAndEval(_oz);
    [Benchmark] public double Tiered_O0_to_O2() => CompileAndEval(_tieredO0ToO2);
    [Benchmark] public double Tiered_O1_to_O2() => CompileAndEval(_tieredO1ToO2);
    [Benchmark] public double Tiered_Interpreter_to_O2() => CompileAndEval(_tieredInterpToO2);
}

/// <summary>
/// Measures steady-state batch performance across MicroJit 0.4.0 optimization levels and tiered compilation,
/// including a conditional/CSE pricing expression where <c>O2</c> if-conversion unlocks AVX2 SIMD vectorization,
/// and a 6-variable loop batch kernel.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class BatchOptimizationBenchmarks
{
    private const int RowCount = 1000;

    private const string PolyExpr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";
    private const string DiscountIfExpr = "if(x > 10, x * y * 0.85, x * y) + z * 0.1";
    private const string PricingExpr = "if(x > 10, (x * y + sqrt(z)) * 0.85, (x * y + sqrt(z)) * 1.15) + (x * y) * 0.05";
    private const string SixVarExpr = "a * a + b * 2.5 - c * 0.75 + sqrt(d) + (a * b) * 0.5 - (e + f) * 0.25 + (a * b) * 0.1";

    [Params("Polynomial", "DiscountIf", "SixVarLoop")]
    public string Scenario { get; set; } = "DiscountIf";

    private double[] _xs = null!;
    private double[] _ys = null!;
    private double[] _zs = null!;
    private double[] _rows6 = null!;
    private double[] _results = null!;

    private CompiledExpression _o1 = null!;
    private CompiledExpression _o2 = null!;
    private CompiledExpression _o3 = null!;
    private CompiledExpression _o2Fma = null!;
    private CompiledExpression _tieredO0ToO2 = null!;
    private CompiledExpression _tieredO1ToO2 = null!;
    private CompiledExpression _tieredInterpToO2 = null!;

    [GlobalSetup]
    public void Setup()
    {
        _xs = new double[RowCount];
        _ys = new double[RowCount];
        _zs = new double[RowCount];
        _rows6 = new double[RowCount * 6];
        _results = new double[RowCount];

        for (int i = 0; i < RowCount; i++)
        {
            double x = 1.5 + (i & 63) * 0.25;
            double y = 2.25 + (i & 15) * 0.5;
            double z = 4.0 + (i & 31) * 0.75;
            _xs[i] = x;
            _ys[i] = y;
            _zs[i] = z;

            int b = i * 6;
            _rows6[b] = x;
            _rows6[b + 1] = y;
            _rows6[b + 2] = z;
            _rows6[b + 3] = 9.0 + (i & 7);
            _rows6[b + 4] = 1.25 + (i & 3) * 0.5;
            _rows6[b + 5] = 0.5 + (i & 15) * 0.1;
        }

        string text = Scenario switch
        {
            "Polynomial" => PolyExpr,
            "DiscountIf" => DiscountIfExpr,
            "PricingCse" => PricingExpr,
            "SixVarLoop" => SixVarExpr,
            _ => throw new ArgumentOutOfRangeException(),
        };
        string[] paramNames = Scenario == "SixVarLoop"
            ? ["a", "b", "c", "d", "e", "f"]
            : ["x", "y", "z"];

        _o1 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O1 });
        _o2 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O2 });
        _o3 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O3 });
        _o2Fma = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Optimization = OptimizationOptions.O2 with { AllowFpContraction = true },
        });
        _tieredO0ToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default with { BackgroundCompilation = false },
        });
        _tieredO1ToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default with { InitialTier = ExecutionTier.O1, BackgroundCompilation = false },
        });
        _tieredInterpToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 16,
                BackgroundCompilation = false,
            },
        });

        // Warm all expressions past tiering & lazy batch thresholds so steady state is measured cleanly.
        CompiledExpression[] all = [_o1, _o2, _o3, _o2Fma, _tieredO0ToO2, _tieredO1ToO2, _tieredInterpToO2];
        foreach (var expr in all)
        {
            for (int w = 0; w < 80; w++)
            {
                RunBatch(expr);
            }
            expr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();
            RunBatch(expr);
        }

        // Verify parity across all variants.
        double expected = RunBatch(_o1);
        foreach (var expr in all)
        {
            double actual = RunBatch(expr);
            if (Math.Abs(expected - actual) > 1e-9)
            {
                throw new InvalidOperationException($"Batch optimization parity mismatch in {Scenario}: expected {expected}, got {actual}");
            }
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _o1?.Dispose();
        _o2?.Dispose();
        _o3?.Dispose();
        _o2Fma?.Dispose();
        _tieredO0ToO2?.Dispose();
        _tieredO1ToO2?.Dispose();
        _tieredInterpToO2?.Dispose();
    }

    private double RunBatch(CompiledExpression expr)
    {
        if (Scenario == "SixVarLoop")
        {
            expr.EvaluateBatchRows(_rows6, _results);
        }
        else
        {
            expr.EvaluateBatch(_xs, _ys, _zs, _results);
        }
        return _results[RowCount - 1];
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = RowCount)] public double Static_O1() => RunBatch(_o1);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Static_O2() => RunBatch(_o2);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Static_O3() => RunBatch(_o3);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Static_O2_Fma() => RunBatch(_o2Fma);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Tiered_O0_to_O2() => RunBatch(_tieredO0ToO2);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Tiered_O1_to_O2() => RunBatch(_tieredO1ToO2);
    [Benchmark(OperationsPerInvoke = RowCount)] public double Tiered_Interpreter_to_O2() => RunBatch(_tieredInterpToO2);
}

/// <summary>
/// Measures steady-state scalar performance (direct <see cref="CompiledExpression.Evaluate"/> and
/// <see cref="BoundExpressionEvaluator"/>) across MicroJit 0.4.0 optimization levels and tiered compilation.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class ScalarOptimizationBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;
    private const int BatchSize = 1000;

    private const bool IsCancelled = false;
    private const string Tier = "gold";
    private const string Email = "VIP.Alice@example.com";
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = new(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string PricingExpr = "if(x > 10, (x * y + sqrt(z)) * 0.85, (x * y + sqrt(z)) * 1.15) + (x * y) * 0.05";
    private const string RuleExpr =
        "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

    [Params("PricingCse", "Tier1Rule")]
    public string Scenario { get; set; } = "PricingCse";

    private CompiledExpression _o0 = null!;
    private CompiledExpression _o1 = null!;
    private CompiledExpression _o2 = null!;
    private CompiledExpression _o3 = null!;
    private CompiledExpression _tieredO0ToO2 = null!;
    private CompiledExpression _tieredO1ToO2 = null!;
    private CompiledExpression _tieredInterpToO2 = null!;

    private BoundExpressionEvaluator? _bO0;
    private BoundExpressionEvaluator? _bO1;
    private BoundExpressionEvaluator? _bO2;
    private BoundExpressionEvaluator? _bO3;
    private BoundExpressionEvaluator? _bTieredO0ToO2;
    private BoundExpressionEvaluator? _bTieredO1ToO2;
    private BoundExpressionEvaluator? _bTieredInterpToO2;

    [GlobalSetup]
    public void Setup()
    {
        string text = Scenario == "Tier1Rule" ? RuleExpr : PricingExpr;
        string[]? paramNames = Scenario == "Tier1Rule" ? null : ["x", "y", "z"];

        _o0 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O0 });
        _o1 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O1 });
        _o2 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O2 });
        _o3 = MathEngine.Compile(text, new MathCompileOptions { ParameterNames = paramNames, Optimization = OptimizationOptions.O3 });
        _tieredO0ToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default with { BackgroundCompilation = false },
        });
        _tieredO1ToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = TieringOptions.Default with { InitialTier = ExecutionTier.O1, BackgroundCompilation = false },
        });
        _tieredInterpToO2 = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = paramNames,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 16,
                BackgroundCompilation = false,
            },
        });

        if (Scenario == "Tier1Rule")
        {
            _bO0 = BindRule(_o0);
            _bO1 = BindRule(_o1);
            _bO2 = BindRule(_o2);
            _bO3 = BindRule(_o3);
            _bTieredO0ToO2 = BindRule(_tieredO0ToO2);
            _bTieredO1ToO2 = BindRule(_tieredO1ToO2);
            _bTieredInterpToO2 = BindRule(_tieredInterpToO2);
        }

        // Warm past tiering threshold so steady-state tiers are active.
        for (int i = 0; i < 100; i++)
        {
            EvalOnce(_o0, _bO0);
            EvalOnce(_o1, _bO1);
            EvalOnce(_o2, _bO2);
            EvalOnce(_o3, _bO3);
            EvalOnce(_tieredO0ToO2, _bTieredO0ToO2);
            EvalOnce(_tieredO1ToO2, _bTieredO1ToO2);
            EvalOnce(_tieredInterpToO2, _bTieredInterpToO2);
        }
    }

    private static BoundExpressionEvaluator BindRule(CompiledExpression expr)
        => expr.CreateBoundEvaluator()
            .Set("isCancelled", IsCancelled)
            .Set("tier", Tier)
            .Set("email", Email)
            .Set("expiresAt", ExpiresAt)
            .Set("createdAt", CreatedAt);

    [GlobalCleanup]
    public void Cleanup()
    {
        _o0?.Dispose();
        _o1?.Dispose();
        _o2?.Dispose();
        _o3?.Dispose();
        _tieredO0ToO2?.Dispose();
        _tieredO1ToO2?.Dispose();
        _tieredInterpToO2?.Dispose();
    }

    private double EvalOnce(CompiledExpression expr, BoundExpressionEvaluator? bound)
        => bound is not null ? (bound.EvaluateBoolean() ? 1.0 : 0.0) : expr.Evaluate(X, Y, Z);

    private double RunLoop(CompiledExpression expr, BoundExpressionEvaluator? bound)
    {
        double sum = 0;
        if (bound is not null)
        {
            for (int i = 0; i < BatchSize; i++) sum += bound.EvaluateBoolean() ? 1.0 : 0.0;
        }
        else
        {
            for (int i = 0; i < BatchSize; i++) sum += expr.Evaluate(X, Y, Z);
        }
        return sum;
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)] public double Static_O1() => RunLoop(_o1, _bO1);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Static_O0() => RunLoop(_o0, _bO0);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Static_O2() => RunLoop(_o2, _bO2);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Static_O3() => RunLoop(_o3, _bO3);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Tiered_O0_to_O2() => RunLoop(_tieredO0ToO2, _bTieredO0ToO2);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Tiered_O1_to_O2() => RunLoop(_tieredO1ToO2, _bTieredO1ToO2);
    [Benchmark(OperationsPerInvoke = BatchSize)] public double Tiered_Interpreter_to_O2() => RunLoop(_tieredInterpToO2, _bTieredInterpToO2);
}
