using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Running;
using DynamicExpresso;
using Flee.PublicTypes;
using Jace;
using Jace.Execution;
using MathEvaluation;
using MathEvaluation.Context;
using NetCalc;
using NCalc;
using NCalc.LambdaCompilation;
using NCalcOptions = NCalc.ExpressionOptions;
using FleeContext = Flee.PublicTypes.ExpressionContext;
using ExpressoInterpreter = DynamicExpresso.Interpreter;

namespace NetCalc.Benchmarks;

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed class FormulaParams
{
    public double x { get; set; }
    public double y { get; set; }
    public double z { get; set; }
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed class BoolRuleParams
{
    public bool isCancelled { get; set; }
    public double x { get; set; }
    public double y { get; set; }
    public double z { get; set; }
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed class AbcParams
{
    public double a { get; set; }
    public double b { get; set; }
    public double c { get; set; }
}

public static class BenchmarkProgram
{
    public static void Main(string[] args)
    {
        // Verify exact parity across all engines before running benchmarks.
        VerifyParity();

        bool hasExplicitRuntimeOrJob = args.Any(a =>
            a.Equals("--runtimes", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-r", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--job", StringComparison.OrdinalIgnoreCase)
            || a.Equals("-j", StringComparison.OrdinalIgnoreCase));

        IConfig config = DefaultConfig.Instance
            .WithOptions(ConfigOptions.DisableOptimizationsValidator);

        if (!hasExplicitRuntimeOrJob)
        {
            config = config.AddJob(Job.ShortRun
                .WithWarmupCount(3)
                .WithIterationCount(8));
        }

        BenchmarkSwitcher.FromAssembly(typeof(BenchmarkProgram).Assembly).Run(args, config);
    }

    private static void VerifyParity()
    {
        var eval = new SteadyStateEvaluationBenchmarks();
        foreach (var formula in new[] { "Polynomial", "MathFormula", "Transcendental" })
        {
            eval.Formula = formula;
            eval.Setup();
            double expected = eval.NetCalc();
            AssertClose(formula, "NCalc_Interpreted", expected, eval.NCalc_Interpreted());
            AssertClose(formula, "NCalc_ToLambda", expected, eval.NCalc_ToLambda());
            AssertClose(formula, "MathEvaluator_Interpreted", expected, eval.MathEvaluator_Interpreted());
            AssertClose(formula, "MathEvaluator_Compiled", expected, eval.MathEvaluator_Compiled());
            AssertClose(formula, "Jace_Compiled", expected, eval.Jace_Compiled());
            AssertClose(formula, "DynamicExpresso_Compiled", expected, eval.DynamicExpresso_Compiled());
            AssertClose(formula, "Flee_Compiled", expected, eval.Flee_Compiled());
            eval.Cleanup();
        }

        var custom = new CustomOperationBenchmarks();
        custom.Setup();
        double expectedCustom = custom.NetCalc_CompileBound();
        AssertClose("Custom", "NetCalc_Runtime", expectedCustom, custom.NetCalc_Runtime());
        AssertClose("Custom", "NCalc_Interpreted", expectedCustom, custom.NCalc_Interpreted());
        AssertClose("Custom", "MathEvaluator_Compiled", expectedCustom, custom.MathEvaluator_Compiled());
        AssertClose("Custom", "Jace_Compiled", expectedCustom, custom.Jace_Compiled());
        AssertClose("Custom", "DynamicExpresso_Compiled", expectedCustom, custom.DynamicExpresso_Compiled());
        custom.Cleanup();

        var cold = new ColdCompileAndEvaluateBenchmarks();
        cold.Setup();
        double expectedCold = cold.NetCalc_CompileAndEval();
        AssertClose("Cold", "NCalc_ToLambda_CompileAndEval", expectedCold, cold.NCalc_ToLambda_CompileAndEval());
        AssertClose("Cold", "MathEvaluator_CompileAndEval", expectedCold, cold.MathEvaluator_CompileAndEval());
        AssertClose("Cold", "Jace_CompileAndEval", expectedCold, cold.Jace_CompileAndEval());
        AssertClose("Cold", "DynamicExpresso_CompileAndEval", expectedCold, cold.DynamicExpresso_CompileAndEval());
        AssertClose("Cold", "Flee_CompileAndEval", expectedCold, cold.Flee_CompileAndEval());

        var boolBench = new Tier1BooleanBenchmarks();
        boolBench.Setup();
        int expectedBool = boolBench.NetCalc();
        AssertEqual("Tier1Bool", "NCalc_Interpreted", expectedBool, boolBench.NCalc_Interpreted());
        AssertEqual("Tier1Bool", "NCalc_ToLambda", expectedBool, boolBench.NCalc_ToLambda());
        AssertEqual("Tier1Bool", "MathEvaluator_Compiled", expectedBool, boolBench.MathEvaluator_Compiled());
        AssertEqual("Tier1Bool", "DynamicExpresso_Compiled", expectedBool, boolBench.DynamicExpresso_Compiled());
        AssertEqual("Tier1Bool", "Flee_Compiled", expectedBool, boolBench.Flee_Compiled());
        boolBench.Cleanup();

        var ruleBench = new Tier1BusinessRuleBenchmarks();
        ruleBench.Setup();
        int expectedRule = ruleBench.NetCalc();
        AssertEqual("Tier1Rule", "NCalc_Interpreted", expectedRule, ruleBench.NCalc_Interpreted());
        AssertEqual("Tier1Rule", "DynamicExpresso_Compiled", expectedRule, ruleBench.DynamicExpresso_Compiled());
        AssertEqual("Tier1Rule", "Flee_Compiled", expectedRule, ruleBench.Flee_Compiled());
        ruleBench.Cleanup();

        var ruleCold = new Tier1ColdCompileBenchmarks();
        ruleCold.Setup();
        bool expectedRuleCold = ruleCold.NetCalc_CompileAndEval();
        AssertEqual("Tier1Cold", "NCalc_ParseAndEval", expectedRuleCold ? 1 : 0, ruleCold.NCalc_ParseAndEval() ? 1 : 0);
        AssertEqual("Tier1Cold", "DynamicExpresso_CompileAndEval", expectedRuleCold ? 1 : 0, ruleCold.DynamicExpresso_CompileAndEval() ? 1 : 0);
        AssertEqual("Tier1Cold", "Flee_CompileAndEval", expectedRuleCold ? 1 : 0, ruleCold.Flee_CompileAndEval() ? 1 : 0);

        var oneShot = new OneShotUncachedBenchmarks();
        oneShot.Setup();
        double expectedOneShot = oneShot.NetCalc();
        oneShot.ResetCursor();
        AssertClose("OneShot", "NetCalc_Dictionary", expectedOneShot, oneShot.NetCalc_Dictionary());
        oneShot.ResetCursor();
        AssertClose("OneShot", "MathEvaluator", expectedOneShot, oneShot.MathEvaluator());
        oneShot.ResetCursor();
        AssertClose("OneShot", "NCalc", expectedOneShot, oneShot.NCalc());

        var batch = new BatchEvaluationBenchmarks();
        foreach (var formula in new[] { "Polynomial", "MathFormula" })
        {
            batch.Formula = formula;
            batch.Setup();
            double expectedBatch = batch.NetCalc_BatchRows();
            AssertClose($"Batch/{formula}", "NetCalc_BatchSoA", expectedBatch, batch.NetCalc_BatchSoA());
            AssertClose($"Batch/{formula}", "MathEvaluator_Compiled_Loop", expectedBatch, batch.MathEvaluator_Compiled_Loop());
            AssertClose($"Batch/{formula}", "NCalc_ToLambda_Loop", expectedBatch, batch.NCalc_ToLambda_Loop());
            AssertClose($"Batch/{formula}", "DynamicExpresso_Compiled_Loop", expectedBatch, batch.DynamicExpresso_Compiled_Loop());
            AssertClose($"Batch/{formula}", "Flee_Compiled_Loop", expectedBatch, batch.Flee_Compiled_Loop());
            batch.Cleanup();
        }

        var interopRule = new InteropBusinessRuleBenchmarks();
        interopRule.Setup();
        int expectedInteropRule = interopRule.CSharp_DirectLoop();
        AssertEqual("InteropRule", "NetCalc_ObjectCountMatches", expectedInteropRule, interopRule.NetCalc_ObjectCountMatches());
        AssertEqual("InteropRule", "NetCalc_ObjectBatchBool", expectedInteropRule, interopRule.NetCalc_ObjectBatchBool());
        AssertEqual("InteropRule", "NetCalc_TypedClassSession", expectedInteropRule, interopRule.NetCalc_TypedClassSession());
        AssertEqual("InteropRule", "NetCalc_TypedClassSingle", expectedInteropRule, interopRule.NetCalc_TypedClassSingle());
        AssertEqual("InteropRule", "NetCalc_DynamicBoundLoop", expectedInteropRule, interopRule.NetCalc_DynamicBoundLoop());
        AssertEqual("InteropRule", "DynamicExpresso_ObjectLoop", expectedInteropRule, interopRule.DynamicExpresso_ObjectLoop());
        AssertEqual("InteropRule", "Flee_ObjectLoop", expectedInteropRule, interopRule.Flee_ObjectLoop());
        interopRule.Cleanup();

        var interopStruct = new InteropStructBatchBenchmarks();
        interopStruct.Setup();
        double expectedStructSum = interopStruct.CSharp_DirectLoop();
        AssertClose("InteropStruct", "NetCalc_StructSum", expectedStructSum, interopStruct.NetCalc_StructSum());
        AssertClose("InteropStruct", "NetCalc_StructSession", expectedStructSum, interopStruct.NetCalc_StructSession());
        AssertClose("InteropStruct", "DynamicExpresso_StructLoop", expectedStructSum, interopStruct.DynamicExpresso_StructLoop());
        AssertClose("InteropStruct", "NetCalc_StructBatch vs Legacy", interopStruct.NetCalc_LegacyFlattenAndBatchRows(), interopStruct.NetCalc_StructBatch());
        interopStruct.Cleanup();

        var interopGdv = new InteropPolymorphicGdvBenchmarks();
        foreach (var dist in new[] { "Monomorphic", "Bimorphic", "Megamorphic" })
        {
            interopGdv.Distribution = dist;
            interopGdv.Setup();
            double expectedGdv = interopGdv.CSharp_InterfaceVirtualLoop();
            AssertClose($"InteropGdv/{dist}", "NetCalc_GdvSum", expectedGdv, interopGdv.NetCalc_GdvSum());
            AssertClose($"InteropGdv/{dist}", "DynamicExpresso_InterfaceLoop", expectedGdv, interopGdv.DynamicExpresso_InterfaceLoop());
            _ = interopGdv.NetCalc_GdvBatch();
            interopGdv.Cleanup();
        }

        var interopP4 = new InteropPhase4Benchmarks();
        interopP4.Setup();
        AssertClose("InteropP4", "EmbeddedStruct", interopP4.CSharp_EmbeddedStructLoop(), interopP4.NetCalc_EmbeddedStructBatch());
        string? expectedStr = interopP4.CSharp_StringBatchLoop();
        if (expectedStr != interopP4.NetCalc_WriteBarrierStringBatch() || expectedStr != interopP4.DynamicExpresso_StringBatchLoop())
        {
            throw new InvalidOperationException($"Parity mismatch in InteropP4/StringBatch.");
        }
        interopP4.Cleanup();

        Console.WriteLine("Parity verified across all engines, math formulas, Tier-1 rules, one-shot, batch, and MicroJit 0.4.2 interop benchmarks!");
    }

    private static void AssertClose(string scenario, string name, double expected, double actual)
    {
        if (Math.Abs(expected - actual) > 1e-9)
        {
            throw new InvalidOperationException($"Parity mismatch in {scenario}/{name}: expected {expected}, got {actual}");
        }
    }

    private static void AssertEqual(string scenario, string name, int expected, int actual)
    {
        if (expected != actual)
        {
            throw new InvalidOperationException($"Parity mismatch in {scenario}/{name}: expected {expected}, got {actual}");
        }
    }
}

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class SteadyStateEvaluationBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;
    private const int BatchSize = 1000;

    [Params("Polynomial", "MathFormula", "Transcendental")]
    public string Formula { get; set; } = "Polynomial";

    private CompiledExpression _netCalc = null!;
    private Expression _ncalcExpr = null!;
    private Func<FormulaParams, double> _ncalcLambda = null!;
    private MathExpression _mathEvalExpr = null!;
    private Func<FormulaParams, double> _mathEvalCompiled = null!;
    private Func<IDictionary<string, double>, double> _jaceCompiled = null!;
    private Func<double, double, double, double> _dynamicExpresso = null!;
    private IGenericExpression<double> _fleeCompiled = null!;

    private FormulaParams _params = null!;
    private Dictionary<string, double> _jaceVars = null!;

    [GlobalSetup]
    public void Setup()
    {
        _params = new FormulaParams { x = X, y = Y, z = Z };
        _jaceVars = new Dictionary<string, double> { ["x"] = X, ["y"] = Y, ["z"] = Z };

        (string netCalcText, string ncalcText, string mathEvalText, string jaceText, string expressoText, string fleeText) = Formula switch
        {
            "Polynomial" => (
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0"),
            "MathFormula" => (
                "(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))",
                "(x * y + Sqrt(z)) / (Max(x, 1.0) + Floor(y))",
                "(x * y + Math.Sqrt(z)) / (Math.Max(x, 1.0) + Math.Floor(y))",
                "(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))",
                "(x * y + Math.Sqrt(z)) / (Math.Max(x, 1.0) + Math.Floor(y))",
                "(x * y + Sqrt(z)) / (Max(x, 1.0) + Floor(y))"),
            "Transcendental" => (
                "sin(x) * cos(y) + sqrt(abs(z))",
                "Sin(x) * Cos(y) + Sqrt(Abs(z))",
                "Math.Sin(x) * Math.Cos(y) + Math.Sqrt(Math.Abs(z))",
                "sin(x) * cos(y) + sqrt(abs(z))",
                "Math.Sin(x) * Math.Cos(y) + Math.Sqrt(Math.Abs(z))",
                "Sin(x) * Cos(y) + Sqrt(Abs(z))"),
            _ => throw new ArgumentOutOfRangeException(),
        };

        _netCalc = MathEngine.Compile(netCalcText, "x", "y", "z");

        _ncalcExpr = new Expression(ncalcText, NCalcOptions.NoCache);
        _ncalcExpr.Parameters["x"] = X;
        _ncalcExpr.Parameters["y"] = Y;
        _ncalcExpr.Parameters["z"] = Z;
        _ncalcLambda = _ncalcExpr.ToLambda<FormulaParams, double>();

        var dotNetCtx = new DotNetStandardMathContext();
        _mathEvalExpr = new MathExpression(mathEvalText, dotNetCtx, CultureInfo.InvariantCulture);
        _mathEvalCompiled = _mathEvalExpr.Compile(_params);

        var jaceEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
        _jaceCompiled = jaceEngine.Build(jaceText);

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<double, double, double, double>>(expressoText, "x", "y", "z");

        var fleeCtx = new FleeContext();
        fleeCtx.Imports.AddType(typeof(Math));
        fleeCtx.Variables["x"] = X;
        fleeCtx.Variables["y"] = Y;
        fleeCtx.Variables["z"] = Z;
        _fleeCompiled = fleeCtx.CompileGeneric<double>(fleeText);
    }

    [GlobalCleanup]
    public void Cleanup() => _netCalc?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public double NetCalc()
    {
        double sum = 0;
        using var session = _netCalc.CreateSession();
        for (int i = 0; i < BatchSize; i++) sum += session.Evaluate(X, Y, Z);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NCalc_Interpreted()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += Convert.ToDouble(_ncalcExpr.Evaluate());
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NCalc_ToLambda()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _ncalcLambda(_params);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double MathEvaluator_Interpreted()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _mathEvalExpr.Evaluate(_params);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double MathEvaluator_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _mathEvalCompiled(_params);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double Jace_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _jaceCompiled(_jaceVars);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double DynamicExpresso_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _dynamicExpresso(X, Y, Z);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double Flee_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _fleeCompiled.Evaluate();
        return sum;
    }
}

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class CustomOperationBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;
    private const int BatchSize = 1000;

    private static double CustomOp(double a, double b) => a * b + 1.5;
    private static double ScaleOp(double v) => v * 0.25;

    private static readonly Func<double, double, double> s_custom = CustomOp;
    private static readonly Func<double, double> s_scale = ScaleOp;

    private CompiledExpression _netCalcBound = null!;
    private CompiledExpression _netCalcRuntime = null!;
    private Expression _ncalcExpr = null!;
    private Func<FormulaParams, double> _mathEvalCompiled = null!;
    private Func<IDictionary<string, double>, double> _jaceCompiled = null!;
    private Func<double, double, double, double> _dynamicExpresso = null!;

    private FormulaParams _params = null!;
    private Dictionary<string, double> _jaceVars = null!;

    [GlobalSetup]
    public void Setup()
    {
        _params = new FormulaParams { x = X, y = Y, z = Z };
        _jaceVars = new Dictionary<string, double> { ["x"] = X, ["y"] = Y, ["z"] = Z };

        const string expr = "custom(x, y) + scale(z)";

        _netCalcBound = MathEngine.Compile(expr, new MathCompileOptions
        {
            ParameterNames = ["x", "y", "z"],
            Arguments = new MathArguments
            {
                ["custom"] = s_custom,
                ["scale"] = s_scale,
            },
        });

        _netCalcRuntime = MathEngine.Compile(expr, "x", "y", "z");

        _ncalcExpr = new Expression(expr, NCalcOptions.NoCache);
        _ncalcExpr.Parameters["x"] = X;
        _ncalcExpr.Parameters["y"] = Y;
        _ncalcExpr.Parameters["z"] = Z;
        _ncalcExpr.Functions["custom"] = args => CustomOp(Convert.ToDouble(args.Evaluate(0)), Convert.ToDouble(args.Evaluate(1)));
        _ncalcExpr.Functions["scale"] = args => ScaleOp(Convert.ToDouble(args.Evaluate(0)));

        var mathCtx = new MathContext();
        mathCtx.BindFunction(s_custom, "custom");
        mathCtx.BindFunction(s_scale, "scale");
        _mathEvalCompiled = new MathExpression(expr, mathCtx, CultureInfo.InvariantCulture).Compile(_params);

        var jaceEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
        jaceEngine.AddFunction("custom", s_custom);
        jaceEngine.AddFunction("scale", s_scale);
        _jaceCompiled = jaceEngine.Build(expr);

        var interpreter = new ExpressoInterpreter();
        interpreter.SetFunction("custom", s_custom);
        interpreter.SetFunction("scale", s_scale);
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<double, double, double, double>>(expr, "x", "y", "z");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _netCalcBound?.Dispose();
        _netCalcRuntime?.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public double NetCalc_CompileBound()
    {
        double sum = 0;
        using var session = _netCalcBound.CreateSession();
        for (int i = 0; i < BatchSize; i++) sum += session.Evaluate(X, Y, Z);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_Runtime()
    {
        double sum = 0;
        using var session = _netCalcRuntime.CreateSession(new MathArguments
        {
            ["custom"] = s_custom,
            ["scale"] = s_scale,
        });
        for (int i = 0; i < BatchSize; i++) sum += session.Evaluate(X, Y, Z);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NCalc_Interpreted()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += Convert.ToDouble(_ncalcExpr.Evaluate());
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double MathEvaluator_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _mathEvalCompiled(_params);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double Jace_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _jaceCompiled(_jaceVars);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double DynamicExpresso_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _dynamicExpresso(X, Y, Z);
        return sum;
    }
}

[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class ColdCompileAndEvaluateBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;

    private const string Expr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";

    private FormulaParams _params = null!;
    private Dictionary<string, double> _jaceVars = null!;
    private DotNetStandardMathContext _dotNetCtx = null!;

    [GlobalSetup]
    public void Setup()
    {
        _params = new FormulaParams { x = X, y = Y, z = Z };
        _jaceVars = new Dictionary<string, double> { ["x"] = X, ["y"] = Y, ["z"] = Z };
        _dotNetCtx = new DotNetStandardMathContext();
    }

    [Benchmark(Baseline = true)]
    public double NetCalc_CompileAndEval()
    {
        using var compiled = MathEngine.Compile(Expr, "x", "y", "z");
        return compiled.Evaluate(X, Y, Z);
    }

    [Benchmark]
    public double NCalc_ToLambda_CompileAndEval()
    {
        var expr = new Expression(Expr, NCalcOptions.NoCache);
        var fn = expr.ToLambda<FormulaParams, double>();
        return fn(_params);
    }

    [Benchmark]
    public double MathEvaluator_CompileAndEval()
    {
        var expr = new MathExpression(Expr, _dotNetCtx, CultureInfo.InvariantCulture);
        var fn = expr.Compile(_params);
        return fn(_params);
    }

    [Benchmark]
    public double Jace_CompileAndEval()
    {
        var engine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
        var fn = engine.Build(Expr);
        return fn(_jaceVars);
    }

    [Benchmark]
    public double DynamicExpresso_CompileAndEval()
    {
        var interpreter = new ExpressoInterpreter();
        var fn = interpreter.ParseAsDelegate<Func<double, double, double, double>>(Expr, "x", "y", "z");
        return fn(X, Y, Z);
    }

    [Benchmark]
    public double Flee_CompileAndEval()
    {
        var ctx = new FleeContext();
        ctx.Variables["x"] = X;
        ctx.Variables["y"] = Y;
        ctx.Variables["z"] = Z;
        var compiled = ctx.CompileGeneric<double>(Expr);
        return compiled.Evaluate();
    }
}

/// <summary>
/// Tier-1 Boolean algebra benchmark: <c>!isCancelled and (x &gt; 100 and y &lt; 50 or z &gt;= 10)</c>.
/// NetCalc compiles this onto its unboxed native MicroJit fast-path.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class Tier1BooleanBenchmarks
{
    private const bool IsCancelled = false;
    private const double X = 125.0;
    private const double Y = 20.0;
    private const double Z = 5.0;
    private const int BatchSize = 1000;

    private CompiledExpression _netCalc = null!;
    private Expression _ncalcExpr = null!;
    private Func<BoolRuleParams, bool> _ncalcLambda = null!;
    private Func<BoolRuleParams, bool> _mathEvalCompiled = null!;
    private Func<bool, double, double, double, bool> _dynamicExpresso = null!;
    private IGenericExpression<bool> _fleeCompiled = null!;

    private BoolRuleParams _params = null!;

    [GlobalSetup]
    public void Setup()
    {
        _params = new BoolRuleParams { isCancelled = IsCancelled, x = X, y = Y, z = Z };

        _netCalc = MathEngine.Compile("!isCancelled and (x > 100 and y < 50 or z >= 10)", "isCancelled", "x", "y", "z");

        _ncalcExpr = new Expression("!isCancelled && (x > 100 && y < 50 || z >= 10)", NCalcOptions.NoCache);
        _ncalcExpr.Parameters["isCancelled"] = IsCancelled;
        _ncalcExpr.Parameters["x"] = X;
        _ncalcExpr.Parameters["y"] = Y;
        _ncalcExpr.Parameters["z"] = Z;
        _ncalcLambda = _ncalcExpr.ToLambda<BoolRuleParams, bool>();

        var progCtx = new ProgrammingMathContext();
        _mathEvalCompiled = new MathExpression("NOT isCancelled AND (x > 100 AND y < 50 OR z >= 10)", progCtx, CultureInfo.InvariantCulture)
            .CompileBoolean(_params);

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<bool, double, double, double, bool>>(
            "!isCancelled && (x > 100 && y < 50 || z >= 10)", "isCancelled", "x", "y", "z");

        var fleeCtx = new FleeContext();
        fleeCtx.Variables["isCancelled"] = IsCancelled;
        fleeCtx.Variables["x"] = X;
        fleeCtx.Variables["y"] = Y;
        fleeCtx.Variables["z"] = Z;
        _fleeCompiled = fleeCtx.CompileGeneric<bool>("not isCancelled and (x > 100 and y < 50 or z >= 10)");
    }

    [GlobalCleanup]
    public void Cleanup() => _netCalc?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public int NetCalc()
    {
        int count = 0;
        using var session = _netCalc.CreateSession();
        double c = IsCancelled ? 1.0 : 0.0;
        for (int i = 0; i < BatchSize; i++)
            if (session.EvaluateBoolean(c, X, Y, Z)) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NCalc_Interpreted()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if ((bool)_ncalcExpr.Evaluate()!) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NCalc_ToLambda()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_ncalcLambda(_params)) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int MathEvaluator_Compiled()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_mathEvalCompiled(_params)) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int DynamicExpresso_Compiled()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_dynamicExpresso(IsCancelled, X, Y, Z)) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Flee_Compiled()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_fleeCompiled.Evaluate()) count++;
        return count;
    }
}

/// <summary>
/// Tier-1 full business rule combining booleans, strings, dates, durations, and null-coalescing:
/// <c>!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) &gt; createdAt + duration('30d')</c>
/// (MathEvaluator and Jace do not support strings or dates.)
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class Tier1BusinessRuleBenchmarks
{
    private const bool IsCancelled = false;
    private const string Tier = "gold";
    private const string Email = "VIP.Alice@example.com";
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = new(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private const int BatchSize = 1000;

    private CompiledExpression _netCalc = null!;
    private BoundExpressionEvaluator _netCalcBound = null!;
    private Expression _ncalcExpr = null!;
    private Func<bool, string, string, DateTime, DateTime, bool> _dynamicExpresso = null!;
    private IGenericExpression<bool> _fleeCompiled = null!;

    [GlobalSetup]
    public void Setup()
    {
        const string netCalcRule =
            "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

        _netCalc = MathEngine.Compile(netCalcRule);
        _netCalcBound = _netCalc.CreateBoundEvaluator()
            .Set("isCancelled", IsCancelled)
            .Set("tier", Tier)
            .Set("email", Email)
            .Set("expiresAt", ExpiresAt)
            .Set("createdAt", CreatedAt);

        _ncalcExpr = new Expression(
            "!isCancelled && (tier == 'gold' || tier == 'platinum') && startsWith(toLower(email), 'vip') && expiresAt > addDays(createdAt, 30)",
            NCalcOptions.NoCache);
        _ncalcExpr.Parameters["isCancelled"] = IsCancelled;
        _ncalcExpr.Parameters["tier"] = Tier;
        _ncalcExpr.Parameters["email"] = Email;
        _ncalcExpr.Parameters["expiresAt"] = ExpiresAt;
        _ncalcExpr.Parameters["createdAt"] = CreatedAt;
        _ncalcExpr.Functions["startsWith"] = args =>
            ((string)args.Evaluate(0)!).StartsWith((string)args.Evaluate(1)!, StringComparison.Ordinal);
        _ncalcExpr.Functions["toLower"] = args =>
            ((string)args.Evaluate(0)!).ToLowerInvariant();
        _ncalcExpr.Functions["addDays"] = args =>
            ((DateTime)args.Evaluate(0)!).AddDays(Convert.ToDouble(args.Evaluate(1)));

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<bool, string, string, DateTime, DateTime, bool>>(
            "!isCancelled && (tier == \"gold\" || tier == \"platinum\") && email.ToLowerInvariant().StartsWith(\"vip\") && expiresAt > createdAt.AddDays(30)",
            "isCancelled", "tier", "email", "expiresAt", "createdAt");

        var fleeCtx = new FleeContext();
        fleeCtx.Variables["isCancelled"] = IsCancelled;
        fleeCtx.Variables["tier"] = Tier;
        fleeCtx.Variables["email"] = Email;
        fleeCtx.Variables["expiresAt"] = ExpiresAt;
        fleeCtx.Variables["createdAt"] = CreatedAt;
        _fleeCompiled = fleeCtx.CompileGeneric<bool>(
            "not isCancelled and (tier = \"gold\" or tier = \"platinum\") and email.ToLowerInvariant().StartsWith(\"vip\") and expiresAt > createdAt.AddDays(30)");
    }

    [GlobalCleanup]
    public void Cleanup() => _netCalc?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public int NetCalc()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_netCalcBound.EvaluateBoolean()) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NCalc_Interpreted()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if ((bool)_ncalcExpr.Evaluate()!) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int DynamicExpresso_Compiled()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_dynamicExpresso(IsCancelled, Tier, Email, ExpiresAt, CreatedAt)) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Flee_Compiled()
    {
        int count = 0;
        for (int i = 0; i < BatchSize; i++)
            if (_fleeCompiled.Evaluate()) count++;
        return count;
    }
}

/// <summary>
/// Cold parse + compile + first execution for the full Tier-1 business rule (booleans + strings + dates + durations + null coalescing).
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class Tier1ColdCompileBenchmarks
{
    private const bool IsCancelled = false;
    private const string Tier = "gold";
    private const string Email = "VIP.Alice@example.com";
    private static readonly DateTime CreatedAt = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = new(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string NetCalcRule =
        "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

    private const string NCalcRule =
        "!isCancelled && (tier == 'gold' || tier == 'platinum') && startsWith(toLower(email), 'vip') && expiresAt > addDays(createdAt, 30)";

    private const string ExpressoRule =
        "!isCancelled && (tier == \"gold\" || tier == \"platinum\") && email.ToLowerInvariant().StartsWith(\"vip\") && expiresAt > createdAt.AddDays(30)";

    private const string FleeRule =
        "not isCancelled and (tier = \"gold\" or tier = \"platinum\") and email.ToLowerInvariant().StartsWith(\"vip\") and expiresAt > createdAt.AddDays(30)";

    [GlobalSetup]
    public void Setup()
    {
    }

    [Benchmark(Baseline = true)]
    public bool NetCalc_CompileAndEval()
    {
        using var compiled = MathEngine.Compile(NetCalcRule);
        return compiled.EvaluateBoolean(
            ("isCancelled", IsCancelled),
            ("tier", Tier),
            ("email", Email),
            ("expiresAt", ExpiresAt),
            ("createdAt", CreatedAt));
    }

    [Benchmark]
    public bool NCalc_ParseAndEval()
    {
        var expr = new Expression(NCalcRule, NCalcOptions.NoCache);
        expr.Parameters["isCancelled"] = IsCancelled;
        expr.Parameters["tier"] = Tier;
        expr.Parameters["email"] = Email;
        expr.Parameters["expiresAt"] = ExpiresAt;
        expr.Parameters["createdAt"] = CreatedAt;
        expr.Functions["startsWith"] = args =>
            ((string)args.Evaluate(0)!).StartsWith((string)args.Evaluate(1)!, StringComparison.Ordinal);
        expr.Functions["toLower"] = args =>
            ((string)args.Evaluate(0)!).ToLowerInvariant();
        expr.Functions["addDays"] = args =>
            ((DateTime)args.Evaluate(0)!).AddDays(Convert.ToDouble(args.Evaluate(1)));
        return (bool)expr.Evaluate()!;
    }

    [Benchmark]
    public bool DynamicExpresso_CompileAndEval()
    {
        var interpreter = new ExpressoInterpreter();
        var fn = interpreter.ParseAsDelegate<Func<bool, string, string, DateTime, DateTime, bool>>(
            ExpressoRule, "isCancelled", "tier", "email", "expiresAt", "createdAt");
        return fn(IsCancelled, Tier, Email, ExpiresAt, CreatedAt);
    }

    [Benchmark]
    public bool Flee_CompileAndEval()
    {
        var ctx = new FleeContext();
        ctx.Variables["isCancelled"] = IsCancelled;
        ctx.Variables["tier"] = Tier;
        ctx.Variables["email"] = Email;
        ctx.Variables["expiresAt"] = ExpiresAt;
        ctx.Variables["createdAt"] = CreatedAt;
        var compiled = ctx.CompileGeneric<bool>(FleeRule);
        return compiled.Evaluate();
    }
}

/// <summary>
/// Head-to-head uncached one-shot parse + evaluate benchmark using MathEvaluator's reference formula:
/// <c>(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + &lt;unique&gt;</c> with a=5, b=10, c=60.5.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class OneShotUncachedBenchmarks
{
    private const int PoolSize = 1024;
    private string[] _expressions = null!;
    private int _cursor;

    private MathArguments _mathArgs = null!;
    private AbcParams _abcParams = null!;
    private DotNetStandardMathContext _dotNetCtx = null!;

    [GlobalSetup]
    public void Setup()
    {
        _expressions = new string[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            _expressions[i] = $"(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + {1000 + i}";
        }

        _mathArgs = new MathArguments { ["a"] = 5.0, ["b"] = 10.0, ["c"] = 60.5 };
        _abcParams = new AbcParams { a = 5.0, b = 10.0, c = 60.5 };
        _dotNetCtx = new DotNetStandardMathContext();
        _cursor = 0;
    }

    internal void ResetCursor() => _cursor = 0;

    private string NextExpression() => _expressions[_cursor++ & (PoolSize - 1)];

    [Benchmark(Baseline = true)]
    public double NetCalc()
        => MathEngine.Evaluate(NextExpression(), ("a", 5.0), ("b", 10.0), ("c", 60.5));

    [Benchmark]
    public double NetCalc_Dictionary()
        => MathEngine.Evaluate(NextExpression(), _mathArgs);

    [Benchmark]
    public double MathEvaluator()
        => new MathExpression(NextExpression(), _dotNetCtx, CultureInfo.InvariantCulture).Evaluate(_abcParams);

    [Benchmark]
    public double NCalc()
    {
        var expr = new Expression(NextExpression(), NCalcOptions.NoCache);
        expr.Parameters["a"] = 5.0;
        expr.Parameters["b"] = 10.0;
        expr.Parameters["c"] = 60.5;
        return Convert.ToDouble(expr.Evaluate());
    }
}

/// <summary>
/// Batch evaluation benchmark (1,000 rows per call, reported per element): compares NetCalc's
/// native 4x-unrolled MicroJit batch loop against per-row delegate loops in MathEvaluator, NCalc,
/// DynamicExpresso, and Flee.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class BatchEvaluationBenchmarks
{
    private const int RowCount = 1000;

    [Params("Polynomial", "MathFormula")]
    public string Formula { get; set; } = "Polynomial";

    private double[] _xs = null!;
    private double[] _ys = null!;
    private double[] _zs = null!;
    private double[] _rows = null!;
    private double[] _results = null!;
    private FormulaParams[] _paramRows = null!;

    private CompiledExpression _netCalc = null!;
    private Func<FormulaParams, double> _mathEvalCompiled = null!;
    private Func<FormulaParams, double> _ncalcLambda = null!;
    private Func<double, double, double, double> _dynamicExpresso = null!;
    private FleeContext _fleeCtx = null!;
    private IGenericExpression<double> _fleeCompiled = null!;

    [GlobalSetup]
    public void Setup()
    {
        _xs = new double[RowCount];
        _ys = new double[RowCount];
        _zs = new double[RowCount];
        _rows = new double[RowCount * 3];
        _results = new double[RowCount];
        _paramRows = new FormulaParams[RowCount];

        for (int i = 0; i < RowCount; i++)
        {
            double x = 1.5 + (i & 63) * 0.25;
            double y = 2.25 + (i & 15) * 0.5;
            double z = 4.0 + (i & 31) * 0.75;
            _xs[i] = x;
            _ys[i] = y;
            _zs[i] = z;
            _rows[i * 3] = x;
            _rows[i * 3 + 1] = y;
            _rows[i * 3 + 2] = z;
            _paramRows[i] = new FormulaParams { x = x, y = y, z = z };
        }

        (string netCalcText, string ncalcText, string mathEvalText, string expressoText, string fleeText) = Formula switch
        {
            "Polynomial" => (
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
                "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0"),
            "MathFormula" => (
                "(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))",
                "(x * y + Sqrt(z)) / (Max(x, 1.0) + Floor(y))",
                "(x * y + Math.Sqrt(z)) / (Math.Max(x, 1.0) + Math.Floor(y))",
                "(x * y + Math.Sqrt(z)) / (Math.Max(x, 1.0) + Math.Floor(y))",
                "(x * y + Sqrt(z)) / (Max(x, 1.0) + Floor(y))"),
            _ => throw new ArgumentOutOfRangeException(),
        };

        _netCalc = MathEngine.Compile(netCalcText, "x", "y", "z");
        // Warm lazy batch kernel once in GlobalSetup so steady-state execution is measured cleanly.
        _netCalc.EvaluateBatchRows(_rows, _results);

        var dotNetCtx = new DotNetStandardMathContext();
        _mathEvalCompiled = new MathExpression(mathEvalText, dotNetCtx, CultureInfo.InvariantCulture)
            .Compile(_paramRows[0]);

        var ncalcExpr = new Expression(ncalcText, NCalcOptions.NoCache);
        _ncalcLambda = ncalcExpr.ToLambda<FormulaParams, double>();

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<double, double, double, double>>(expressoText, "x", "y", "z");

        _fleeCtx = new FleeContext();
        _fleeCtx.Imports.AddType(typeof(Math));
        _fleeCtx.Variables["x"] = 0.0;
        _fleeCtx.Variables["y"] = 0.0;
        _fleeCtx.Variables["z"] = 0.0;
        _fleeCompiled = _fleeCtx.CompileGeneric<double>(fleeText);
    }

    [GlobalCleanup]
    public void Cleanup() => _netCalc?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = RowCount)]
    public double NetCalc_BatchRows()
    {
        _netCalc.EvaluateBatchRows(_rows, _results);
        return _results[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double NetCalc_BatchSoA()
    {
        _netCalc.EvaluateBatch(_xs, _ys, _zs, _results);
        return _results[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double MathEvaluator_Compiled_Loop()
    {
        var fn = _mathEvalCompiled;
        var rows = _paramRows;
        var res = _results;
        for (int i = 0; i < rows.Length; i++) res[i] = fn(rows[i]);
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double NCalc_ToLambda_Loop()
    {
        var fn = _ncalcLambda;
        var rows = _paramRows;
        var res = _results;
        for (int i = 0; i < rows.Length; i++) res[i] = fn(rows[i]);
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double DynamicExpresso_Compiled_Loop()
    {
        var fn = _dynamicExpresso;
        var xs = _xs;
        var ys = _ys;
        var zs = _zs;
        var res = _results;
        for (int i = 0; i < res.Length; i++) res[i] = fn(xs[i], ys[i], zs[i]);
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double Flee_Compiled_Loop()
    {
        var vars = _fleeCtx.Variables;
        var compiled = _fleeCompiled;
        var xs = _xs;
        var ys = _ys;
        var zs = _zs;
        var res = _results;
        for (int i = 0; i < res.Length; i++)
        {
            vars["x"] = xs[i];
            vars["y"] = ys[i];
            vars["z"] = zs[i];
            res[i] = compiled.Evaluate();
        }
        return res[RowCount - 1];
    }
}
