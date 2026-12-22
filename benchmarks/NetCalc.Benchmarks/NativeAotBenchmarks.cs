using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Order;
using Jace;
using Jace.Execution;
using MathEvaluation;
using MathEvaluation.Context;
using NCalc;
using NCalc.LambdaCompilation;
using NCalcOptions = NCalc.ExpressionOptions;
using FleeContext = Flee.PublicTypes.ExpressionContext;
using ExpressoInterpreter = DynamicExpresso.Interpreter;

namespace NetCalc.Benchmarks;

/// <summary>
/// Diagnostic probe executed inside a real BenchmarkDotNet NativeAOT child process
/// (<c>--runtimes nativeaot10.0 --filter "*NativeAotProbe*"</c>) to observe exactly which
/// engines support NativeAOT, which fall back to Expression Tree interpretation, and which throw.
/// </summary>
public class NativeAotProbeBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;
    private const string PolyExpr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";

    [GlobalSetup]
    public void ProbeAllEngines()
    {
        Console.WriteLine($"[AOT-PROBE] IsDynamicCodeSupported={RuntimeFeature.IsDynamicCodeSupported}, IsDynamicCodeCompiled={RuntimeFeature.IsDynamicCodeCompiled}");

        var dict = new Dictionary<string, double> { ["x"] = X, ["y"] = Y, ["z"] = Z };
        var paramObj = new FormulaParams { x = X, y = Y, z = Z };
        var dotNetCtx = new DotNetStandardMathContext();

        Probe("NetCalc (MicroJit NativeJit)", () =>
        {
            using var expr = MathEngine.Compile(PolyExpr, "x", "y", "z");
            return $"{expr.Evaluate(X, Y, Z):F4} (MachineCodeBytes={expr.MachineCodeBytes})";
        });

        Probe("NCalc (Interpreted)", () =>
        {
            var e = new Expression(PolyExpr, NCalcOptions.NoCache);
            e.Parameters["x"] = X;
            e.Parameters["y"] = Y;
            e.Parameters["z"] = Z;
            return $"{Convert.ToDouble(e.Evaluate()):F4}";
        });

        Probe("NCalc (ToLambda<FormulaParams>)", () =>
        {
            var e = new Expression(PolyExpr, NCalcOptions.NoCache);
            var fn = e.ToLambda<FormulaParams, double>();
            return $"{fn(paramObj):F4} (Delegate={fn.Method.Name})";
        });

        Probe("MathEvaluator (Interpreted Dictionary)", () =>
        {
            var e = new MathExpression(PolyExpr, dotNetCtx, CultureInfo.InvariantCulture);
            return $"{e.Evaluate(dict):F4}";
        });

        Probe("MathEvaluator (Compiled Dictionary)", () =>
        {
            var e = new MathExpression(PolyExpr, dotNetCtx, CultureInfo.InvariantCulture);
            var fn = e.Compile(dict);
            return $"{fn(dict):F4} (Delegate={fn.Method.Name})";
        });

        Probe("MathEvaluator (Compiled FormulaParams)", () =>
        {
            var e = new MathExpression(PolyExpr, dotNetCtx, CultureInfo.InvariantCulture);
            var fn = e.Compile(paramObj);
            return $"{fn(paramObj):F4} (Delegate={fn.Method.Name})";
        });

        Probe("Jace (ExecutionMode.Compiled)", () =>
        {
            var engine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
            var fn = engine.Build(PolyExpr);
            return $"{fn(dict):F4}";
        });

        Probe("Jace (ExecutionMode.Interpreted)", () =>
        {
            var engine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Interpreted);
            var fn = engine.Build(PolyExpr);
            return $"{fn(dict):F4}";
        });

        Probe("DynamicExpresso (ParseAsDelegate)", () =>
        {
            var interpreter = new ExpressoInterpreter();
            var fn = interpreter.ParseAsDelegate<Func<double, double, double, double>>(PolyExpr, "x", "y", "z");
            return $"{fn(X, Y, Z):F4} (Delegate={fn.Method.Name})";
        });

        Probe("Flee (CompileGeneric)", () =>
        {
            var ctx = new FleeContext();
            ctx.Variables["x"] = X;
            ctx.Variables["y"] = Y;
            ctx.Variables["z"] = Z;
            var compiled = ctx.CompileGeneric<double>(PolyExpr);
            return $"{compiled.Evaluate():F4}";
        });
    }

    private static void Probe(string name, Func<string> action)
    {
        try
        {
            string res = action();
            Console.WriteLine($"[AOT-PROBE] OK   | {name,-40} => {res}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AOT-PROBE] FAIL | {name,-40} => {ex.GetType().Name}: {ex.Message}");
        }
    }

    [Benchmark]
    public double NetCalc_ProbeSanity()
    {
        using var expr = MathEngine.Compile(PolyExpr, "x", "y", "z");
        return expr.Evaluate(X, Y, Z);
    }
}

/// <summary>
/// Head-to-head comparison across all expression evaluators that run under NativeAOT
/// (<c>--runtimes net10.0 nativeaot10.0 --filter "*NativeAotComparisonBenchmarks*"</c>).
/// Measures CoreCLR JIT vs real NativeAOT (<c>IsDynamicCodeSupported=False</c>) on
/// <c>x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0</c>.
/// Note: MathEvaluator.Compile, NCalc.ToLambda (default FEC), and Flee fail under NativeAOT and cannot run here.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class NativeAotComparisonBenchmarks
{
    private const double X = 12.5;
    private const double Y = 4.75;
    private const double Z = 16.0;
    private const int BatchSize = 1000;
    private const string PolyExpr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";

    private CompiledExpression _netCalc = null!;
    private Expression _ncalcExpr = null!;
    private MathExpression _mathEvalExpr = null!;
    private Dictionary<string, double> _dictVars = null!;
    private Func<IDictionary<string, double>, double> _jaceCompiled = null!;
    private Func<IDictionary<string, double>, double> _jaceInterpreted = null!;
    private Func<double, double, double, double> _dynamicExpresso = null!;

    [GlobalSetup]
    public void Setup()
    {
        _dictVars = new Dictionary<string, double> { ["x"] = X, ["y"] = Y, ["z"] = Z };

        // 1. NetCalc (MicroJit emits real x64 machine code even inside NativeAOT)
        _netCalc = MathEngine.Compile(PolyExpr, "x", "y", "z");

        // 2. DynamicExpresso (JIT-compiled on CoreCLR; silently falls back to Expression interpreter on NativeAOT)
        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<double, double, double, double>>(PolyExpr, "x", "y", "z");

        // 3. Jace Compiled (JIT-compiled on CoreCLR; silently falls back to Expression interpreter on NativeAOT)
        var jaceCompEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
        _jaceCompiled = jaceCompEngine.Build(PolyExpr);

        // 4. Jace Interpreted
        var jaceInterpEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Interpreted);
        _jaceInterpreted = jaceInterpEngine.Build(PolyExpr);

        // 5. NCalc Interpreted
        _ncalcExpr = new Expression(PolyExpr, NCalcOptions.NoCache);
        _ncalcExpr.Parameters["x"] = X;
        _ncalcExpr.Parameters["y"] = Y;
        _ncalcExpr.Parameters["z"] = Z;

        // 6. MathEvaluator Interpreted (the only mode MathEvaluator supports in NativeAOT, via Dictionary)
        var dotNetCtx = new DotNetStandardMathContext();
        _mathEvalExpr = new MathExpression(PolyExpr, dotNetCtx, CultureInfo.InvariantCulture);

        // Verify parity right inside the child process (CoreCLR or NativeAOT)
        double expected = _netCalc.Evaluate(X, Y, Z);
        if (Math.Abs(_dynamicExpresso(X, Y, Z) - expected) > 1e-9
            || Math.Abs(_jaceCompiled(_dictVars) - expected) > 1e-9
            || Math.Abs(_jaceInterpreted(_dictVars) - expected) > 1e-9
            || Math.Abs(Convert.ToDouble(_ncalcExpr.Evaluate()) - expected) > 1e-9
            || Math.Abs(_mathEvalExpr.Evaluate(_dictVars) - expected) > 1e-9)
        {
            throw new InvalidOperationException("NativeAOT benchmark parity mismatch!");
        }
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
    public double DynamicExpresso_ParseAsDelegate()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _dynamicExpresso(X, Y, Z);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double Jace_Compiled()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _jaceCompiled(_dictVars);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double Jace_Interpreted()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _jaceInterpreted(_dictVars);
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
    public double MathEvaluator_Interpreted()
    {
        double sum = 0;
        for (int i = 0; i < BatchSize; i++) sum += _mathEvalExpr.Evaluate(_dictVars);
        return sum;
    }
}

/// <summary>
/// Distinct batch evaluation benchmark for NativeAOT vs CoreCLR
/// (<c>--runtimes net10.0 nativeaot10.0 --filter "*NativeAotBatchBenchmarks*"</c>),
/// comparing <see cref="CompiledExpression.EvaluateBatchRows"/> against per-row loops in NativeAOT-capable engines.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class NativeAotBatchBenchmarks
{
    private const int RowCount = 1000;
    private const string PolyExpr = "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0";

    private double[] _xs = null!;
    private double[] _ys = null!;
    private double[] _zs = null!;
    private double[] _rows = null!;
    private double[] _results = null!;
    private Dictionary<string, double>[] _dictRows = null!;

    private CompiledExpression _netCalc = null!;
    private Expression _ncalcExpr = null!;
    private MathExpression _mathEvalExpr = null!;
    private Func<IDictionary<string, double>, double> _jaceCompiled = null!;
    private Func<IDictionary<string, double>, double> _jaceInterpreted = null!;
    private Func<double, double, double, double> _dynamicExpresso = null!;

    [GlobalSetup]
    public void Setup()
    {
        _xs = new double[RowCount];
        _ys = new double[RowCount];
        _zs = new double[RowCount];
        _rows = new double[RowCount * 3];
        _results = new double[RowCount];
        _dictRows = new Dictionary<string, double>[RowCount];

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
            _dictRows[i] = new Dictionary<string, double> { ["x"] = x, ["y"] = y, ["z"] = z };
        }

        _netCalc = MathEngine.Compile(PolyExpr, "x", "y", "z");
        _netCalc.EvaluateBatchRows(_rows, _results);

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<double, double, double, double>>(PolyExpr, "x", "y", "z");

        var jaceCompEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Compiled);
        _jaceCompiled = jaceCompEngine.Build(PolyExpr);

        var jaceInterpEngine = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Interpreted);
        _jaceInterpreted = jaceInterpEngine.Build(PolyExpr);

        _ncalcExpr = new Expression(PolyExpr, NCalcOptions.NoCache);

        var dotNetCtx = new DotNetStandardMathContext();
        _mathEvalExpr = new MathExpression(PolyExpr, dotNetCtx, CultureInfo.InvariantCulture);

        double expected = _results[RowCount - 1];
        if (Math.Abs(_dynamicExpresso(_xs[RowCount - 1], _ys[RowCount - 1], _zs[RowCount - 1]) - expected) > 1e-9
            || Math.Abs(_jaceCompiled(_dictRows[RowCount - 1]) - expected) > 1e-9
            || Math.Abs(_jaceInterpreted(_dictRows[RowCount - 1]) - expected) > 1e-9
            || Math.Abs(_mathEvalExpr.Evaluate(_dictRows[RowCount - 1]) - expected) > 1e-9)
        {
            throw new InvalidOperationException("NativeAOT batch benchmark parity mismatch!");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _netCalc?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = RowCount)]
    public double NetCalc_Batch()
    {
        _netCalc.EvaluateBatch(_xs, _ys, _zs, _results);
        return _results[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double NetCalc_BatchRows()
    {
        _netCalc.EvaluateBatchRows(_rows, _results);
        return _results[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double DynamicExpresso_Loop()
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
    public double Jace_Compiled_Loop()
    {
        var fn = _jaceCompiled;
        var rows = _dictRows;
        var res = _results;
        for (int i = 0; i < res.Length; i++) res[i] = fn(rows[i]);
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double Jace_Interpreted_Loop()
    {
        var fn = _jaceInterpreted;
        var rows = _dictRows;
        var res = _results;
        for (int i = 0; i < res.Length; i++) res[i] = fn(rows[i]);
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double NCalc_Interpreted_Loop()
    {
        var expr = _ncalcExpr;
        var xs = _xs;
        var ys = _ys;
        var zs = _zs;
        var res = _results;
        for (int i = 0; i < res.Length; i++)
        {
            expr.Parameters["x"] = xs[i];
            expr.Parameters["y"] = ys[i];
            expr.Parameters["z"] = zs[i];
            res[i] = Convert.ToDouble(expr.Evaluate());
        }
        return res[RowCount - 1];
    }

    [Benchmark(OperationsPerInvoke = RowCount)]
    public double MathEvaluator_Interpreted_Loop()
    {
        var expr = _mathEvalExpr;
        var rows = _dictRows;
        var res = _results;
        for (int i = 0; i < res.Length; i++) res[i] = expr.Evaluate(rows[i]);
        return res[RowCount - 1];
    }
}

/// <summary>
/// Single-usage uncached benchmark for NativeAOT vs CoreCLR
/// (<c>--runtimes net10.0 nativeaot10.0 --filter "*NativeAotOneShotBenchmarks*"</c>),
/// measuring uncached parse + evaluate of unique expressions across all NativeAOT-capable engines.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class NativeAotOneShotBenchmarks
{
    private const int PoolSize = 1024;
    private string[] _expressions = null!;
    private int _cursor;

    private Dictionary<string, double> _dictVars = null!;
    private DotNetStandardMathContext _dotNetCtx = null!;

    [GlobalSetup]
    public void Setup()
    {
        _expressions = new string[PoolSize];
        for (int i = 0; i < PoolSize; i++)
        {
            _expressions[i] = $"(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + {1000 + i}";
        }

        _dictVars = new Dictionary<string, double> { ["a"] = 5.0, ["b"] = 10.0, ["c"] = 60.5 };
        _dotNetCtx = new DotNetStandardMathContext();
        _cursor = 0;

        double expected = MathEngine.Evaluate(_expressions[0], ("a", 5.0), ("b", 10.0), ("c", 60.5));
        double mathEval = new MathExpression(_expressions[0], _dotNetCtx, CultureInfo.InvariantCulture).Evaluate(_dictVars);
        var ncalcExpr = new Expression(_expressions[0], NCalcOptions.NoCache);
        ncalcExpr.Parameters["a"] = 5.0;
        ncalcExpr.Parameters["b"] = 10.0;
        ncalcExpr.Parameters["c"] = 60.5;
        double ncalc = Convert.ToDouble(ncalcExpr.Evaluate());
        double jace = new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Interpreted).Calculate(_expressions[0], _dictVars);
        double expresso = new ExpressoInterpreter().Eval<double>(
            _expressions[0],
            new DynamicExpresso.Parameter("a", 5.0),
            new DynamicExpresso.Parameter("b", 10.0),
            new DynamicExpresso.Parameter("c", 60.5));

        if (Math.Abs(mathEval - expected) > 1e-9
            || Math.Abs(ncalc - expected) > 1e-9
            || Math.Abs(jace - expected) > 1e-9
            || Math.Abs(expresso - expected) > 1e-9)
        {
            throw new InvalidOperationException("NativeAOT one-shot benchmark parity mismatch!");
        }
    }

    private string NextExpression() => _expressions[_cursor++ & (PoolSize - 1)];

    [Benchmark(Baseline = true)]
    public double NetCalc()
        => MathEngine.Evaluate(NextExpression(), ("a", 5.0), ("b", 10.0), ("c", 60.5));

    [Benchmark]
    public double MathEvaluator_Interpreted()
        => new MathExpression(NextExpression(), _dotNetCtx, CultureInfo.InvariantCulture).Evaluate(_dictVars);

    [Benchmark]
    public double NCalc_Interpreted()
    {
        var expr = new Expression(NextExpression(), NCalcOptions.NoCache);
        expr.Parameters["a"] = 5.0;
        expr.Parameters["b"] = 10.0;
        expr.Parameters["c"] = 60.5;
        return Convert.ToDouble(expr.Evaluate());
    }

    [Benchmark]
    public double Jace_Interpreted()
        => new CalculationEngine(CultureInfo.InvariantCulture, ExecutionMode.Interpreted)
            .Calculate(NextExpression(), _dictVars);

    [Benchmark]
    public double DynamicExpresso()
        => new ExpressoInterpreter().Eval<double>(
            NextExpression(),
            new DynamicExpresso.Parameter("a", 5.0),
            new DynamicExpresso.Parameter("b", 10.0),
            new DynamicExpresso.Parameter("c", 60.5));
}
