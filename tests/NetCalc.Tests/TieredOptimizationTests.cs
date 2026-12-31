using MicroJit.Runtime;
using Xunit;

namespace NetCalc.Tests;

public sealed class TieredOptimizationTests
{
    private const double Tol = 1e-10;

    [Fact]
    public async Task DefaultTiering_NumericStartsAtO1_AndPromotesToO2InBackground()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

        Assert.Equal(OptimizationLevel.O1, expr.CurrentOptimizationLevel);
        Assert.True(expr.MachineCodeBytes > 0);
        Assert.False(expr.HasSimdBatchKernel); // Lazy at O1
        Assert.True(expr.CanCompileSimdBatchKernel);

        double expected = 12.5 * 12.5 * 3.5 + 4.75 * 2.25 - 16.0 * 0.5 + 1.0;

        using (var session = expr.CreateSession())
        {
            for (int i = 0; i < 80; i++)
            {
                Assert.Equal(expected, session.Evaluate(12.5, 4.75, 16.0), Tol);
            }
        }

        await expr.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);
        Assert.Equal(expected, expr.Evaluate(12.5, 4.75, 16.0), Tol);
    }

    [Fact]
    public async Task DefaultTiering_DynamicRuleStartsAtO0_AndPromotesToO2InBackground()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        const string rule =
            "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip')";

        using var expr = MathEngine.Compile(rule);

        Assert.True(expr.IsDynamic);
        Assert.Equal(OptimizationLevel.O0, expr.CurrentOptimizationLevel);
        Assert.True(expr.MachineCodeBytes > 0);

        var bound = expr.CreateBoundEvaluator()
            .Set("isCancelled", false)
            .Set("tier", "gold")
            .Set("email", "VIP.Alice@example.com");

        for (int i = 0; i < 80; i++)
        {
            Assert.True(bound.EvaluateBoolean());
        }

        await expr.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);
        Assert.True(bound.EvaluateBoolean());
    }

    [Theory]
    [InlineData(OptimizationLevel.O0)]
    [InlineData(OptimizationLevel.O1)]
    [InlineData(OptimizationLevel.O2)]
    [InlineData(OptimizationLevel.O3)]
    [InlineData(OptimizationLevel.Os)]
    [InlineData(OptimizationLevel.Oz)]
    public void ExplicitStaticOptimizationLevel_DisablesTiering_AndPreservesBitExactParity(OptimizationLevel level)
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        const string text = "if(x > 10, x * y * 0.85, x * y) + sqrt(z) - y * 0.25";
        using var expr = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = ["x", "y", "z"],
            Optimization = level,
        });

        Assert.Equal(level, expr.CurrentOptimizationLevel);
        Assert.True(expr.MachineCodeBytes > 0);

        double expectedHi = 12.5 * 4.75 * 0.85 + Math.Sqrt(16.0) - 4.75 * 0.25;
        double expectedLo = 5.0 * 4.75 + Math.Sqrt(16.0) - 4.75 * 0.25;

        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(expectedHi, expr.Evaluate(12.5, 4.75, 16.0), Tol);
            Assert.Equal(expectedLo, expr.Evaluate(5.0, 4.75, 16.0), Tol);
        }

        // Static optimization must remain at the requested level even after 200 calls.
        Assert.Equal(level, expr.CurrentOptimizationLevel);

        if (level == OptimizationLevel.O3)
        {
            // O3 compiles the AVX2/NEON SIMD batch kernel eagerly (including O2 if-converted conditional!).
            Assert.True(expr.HasSimdBatchKernel);
        }
        else if (level == OptimizationLevel.O2)
        {
            // O2 converts the conditional diamond to SelectF64 and marks it eligible for lazy SIMD batch compilation!
            Assert.False(expr.HasSimdBatchKernel);
            Assert.True(expr.CanCompileSimdBatchKernel);
        }
    }

    [Fact]
    public void ConditionalExpression_TieredPromotionUnlocksLazySimdBatchKernel()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        const string text = "if(x > 10, x * y * 0.85, x * y) + z * 0.1";
        using var expr = MathEngine.Compile(text, new MathCompileOptions
        {
            ParameterNames = ["x", "y", "z"],
            Tiering = TieringOptions.Default with
            {
                InitialTier = ExecutionTier.O1,
                HotThreshold = 32,
                BackgroundCompilation = false,
            },
        });

        // At O1, the diamond IfElse has not yet been if-converted to SelectF64.
        Assert.Equal(OptimizationLevel.O1, expr.CurrentOptimizationLevel);
        Assert.False(expr.HasSimdBatchKernel);

        const int n = 128;
        var xs = new double[n];
        var ys = new double[n];
        var zs = new double[n];
        var results = new double[n];
        for (int i = 0; i < n; i++)
        {
            xs[i] = i * 0.2;
            ys[i] = 3.0 + (i & 7);
            zs[i] = 1.0 + i;
        }

        // First EvaluateBatch call weights hotness by 128 >= 32 -> synchronously promotes to O2,
        // if-converts the diamond branch into SelectF64, and lazily compiles the SIMD batch kernel!
        expr.EvaluateBatch(xs, ys, zs, results);

        Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);
        Assert.True(expr.HasSimdBatchKernel);

        for (int i = 0; i < n; i++)
        {
            double expected = (xs[i] > 10.0 ? xs[i] * ys[i] * 0.85 : xs[i] * ys[i]) + zs[i] * 0.1;
            Assert.Equal(expected, results[i], Tol);
        }
    }

    [Fact]
    public void InterpreterInitialTier_ZeroStartupMachineCode_PromotesToNativeO2()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", new MathCompileOptions
        {
            ParameterNames = ["x", "y", "z"],
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.Interpreter,
                LoopInitialTier = ExecutionTier.Interpreter,
                TargetOptimization = OptimizationOptions.O2,
                HotThreshold = 8,
                BackgroundCompilation = false,
            },
        });

        // Zero native machine code emitted until the expression becomes hot!
        Assert.Equal(0, expr.MachineCodeBytes);
        Assert.Equal(OptimizationLevel.O0, expr.CurrentOptimizationLevel);

        double expected = 12.5 * 12.5 * 3.5 + 4.75 * 2.25 - 16.0 * 0.5 + 1.0;

        using var session = expr.CreateSession();
        for (int i = 0; i < 7; i++)
        {
            Assert.Equal(expected, session.Evaluate(12.5, 4.75, 16.0), Tol);
        }
        Assert.Equal(0, expr.MachineCodeBytes);

        // 8th call promotes cleanly to O2 native machine code (live session observes promotion!).
        Assert.Equal(expected, session.Evaluate(12.5, 4.75, 16.0), Tol);
        Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);
        Assert.Equal(OptimizationLevel.O2, session.CurrentOptimizationLevel);
        Assert.True(expr.MachineCodeBytes > 0);
        Assert.Equal(expected, session.Evaluate(12.5, 4.75, 16.0), Tol);
    }

    [Fact]
    public void LazySimdBatchKernel_CompilesOnFirstBatchCall_EvenWithRetainIrFalse()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        using var expr = MathEngine.Compile("x * x + y * 2.0", new MathCompileOptions
        {
            ParameterNames = ["x", "y"],
            RetainIr = false,
            Optimization = OptimizationOptions.O1,
        });

        Assert.False(expr.HasSimdBatchKernel);
        Assert.True(expr.CanCompileSimdBatchKernel);

        double[] xs = [1, 2, 3, 4, 5];
        double[] ys = [10, 20, 30, 40, 50];
        double[] res = new double[5];

        expr.EvaluateBatch(xs, ys, res);

        Assert.True(expr.HasSimdBatchKernel);
        for (int i = 0; i < xs.Length; i++)
        {
            Assert.Equal(xs[i] * xs[i] + ys[i] * 2.0, res[i], Tol);
        }
    }

    [Fact]
    public void CustomMultiTierAndFpContraction_PromoteToO3_AndDisposeSafelyWithCodeArena()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        using var arena = new CodeArena(slabSizeBytes: 32 * 1024);
        using var expr = MathEngine.Compile("x * y + z", new MathCompileOptions
        {
            ParameterNames = ["x", "y", "z"],
            CodeArena = arena,
            RetainIr = false,
            Tiering = new TieringOptions
            {
                Enabled = true,
                InitialTier = ExecutionTier.O0,
                WarmThreshold = 4,
                HotThreshold = 10,
                ScorchingThreshold = 20,
                TargetOptimization = OptimizationOptions.O3 with { AllowFpContraction = true },
                BackgroundCompilation = false,
            },
        });

        Assert.Equal(OptimizationLevel.O0, expr.CurrentOptimizationLevel);

        for (int i = 0; i < 4; i++) Assert.Equal(12.5 * 4.75 + 16.0, expr.Evaluate(12.5, 4.75, 16.0), Tol);
        Assert.Equal(OptimizationLevel.O1, expr.CurrentOptimizationLevel);

        for (int i = 0; i < 6; i++) Assert.Equal(12.5 * 4.75 + 16.0, expr.Evaluate(12.5, 4.75, 16.0), Tol);
        Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);

        for (int i = 0; i < 10; i++) Assert.Equal(12.5 * 4.75 + 16.0, expr.Evaluate(12.5, 4.75, 16.0), Tol);
        Assert.Equal(OptimizationLevel.O3, expr.CurrentOptimizationLevel);
        Assert.True(expr.HasSimdBatchKernel); // Eager at O3!
    }

    [Fact]
    public async Task ConcurrentInterpreterToO2_WithRetainIrFalse_NeverRacesDuringBackgroundReclamation()
    {
        if (!JitCompiler.IsNativeJitSupported) return;

        // Exercises MicroJit 0.4.1's InterpretedIr dispatch-slot snapshot fix under concurrent
        // Interpreter -> O2 background tier-up with RetainIr = false.
        for (int round = 0; round < 12; round++)
        {
            using var expr = MathEngine.Compile("if(x > 10, x * y * 0.85, x * y) + sqrt(z)", new MathCompileOptions
            {
                ParameterNames = ["x", "y", "z"],
                RetainIr = false,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    InitialTier = ExecutionTier.Interpreter,
                    LoopInitialTier = ExecutionTier.Interpreter,
                    TargetOptimization = OptimizationOptions.O2,
                    HotThreshold = 4,
                    BackgroundCompilation = true,
                },
            });

            var tasks = new Task[4];
            for (int t = 0; t < tasks.Length; t++)
            {
                int worker = t;
                tasks[t] = Task.Run(() =>
                {
                    using var session = expr.CreateSession();
                    for (int i = 0; i < 64; i++)
                    {
                        double x = (i + worker) % 20;
                        double y = 3.5;
                        double z = 16.0;
                        double expected = (x > 10 ? x * y * 0.85 : x * y) + Math.Sqrt(z);
                        Assert.Equal(expected, session.Evaluate(x, y, z), Tol);
                        Assert.Equal(expected, expr.Evaluate(x, y, z), Tol);
                    }
                }, TestContext.Current.CancellationToken);
            }

            await Task.WhenAll(tasks);
            await expr.WaitForPendingTierUpsAsync(TestContext.Current.CancellationToken);
            Assert.Equal(OptimizationLevel.O2, expr.CurrentOptimizationLevel);
        }
    }
}
