using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using DynamicExpresso;
using Flee.PublicTypes;
using MicroJit.Runtime;
using FleeContext = Flee.PublicTypes.ExpressionContext;
using ExpressoInterpreter = DynamicExpresso.Interpreter;

namespace NetCalc.Benchmarks;

public struct BenchDimStruct
{
    public double Width;
    public double Height;
    public double Depth;
}

public struct BenchOrderLineStruct
{
    public double UnitPrice;
    public int Quantity;
    public double Discount;
    public BenchDimStruct Dimensions;
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
public sealed class BenchOrderModel
{
    public bool IsCancelled;
    public string Tier = string.Empty;
    public string Email = string.Empty;
    public DateTime CreatedAt;
    public DateTime? ExpiresAt;
    public BenchDimStruct Bounds;
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)]
public interface IBenchPricedLine
{
    double UnitPriceProp { get; }
    int QuantityProp { get; }
    double DiscountRateProp { get; }
    double ComputeTotal();
}

public sealed class BenchStandardLine : IBenchPricedLine
{
    public double UnitPrice;
    public int Quantity;
    public double UnitPriceProp => UnitPrice;
    public int QuantityProp => Quantity;
    public double DiscountRateProp => 0.0;
    public double ComputeTotal() => UnitPrice * Quantity;
}

public sealed class BenchVipLine : IBenchPricedLine
{
    public int Quantity;
    public double UnitPrice;
    public double DiscountRate;
    public double UnitPriceProp => UnitPrice;
    public int QuantityProp => Quantity;
    public double DiscountRateProp => DiscountRate;
    public double ComputeTotal() => UnitPrice * Quantity * (1.0 - DiscountRate);
}

public sealed class BenchPromoLine : IBenchPricedLine
{
    public string Code = string.Empty;
    public double UnitPrice;
    public int Quantity;
    public double UnitPriceProp => UnitPrice;
    public int QuantityProp => Quantity;
    public double DiscountRateProp => 0.15;
    public double ComputeTotal() => UnitPrice * Quantity * 0.85;
}

public sealed class BenchBulkLine : IBenchPricedLine
{
    public double UnitPrice;
    public double DiscountRate;
    public int Quantity;
    public double UnitPriceProp => UnitPrice;
    public int QuantityProp => Quantity;
    public double DiscountRateProp => DiscountRate;
    public double ComputeTotal() => UnitPrice * Quantity * (1.0 - DiscountRate);
}

/// <summary>
/// MicroJit 0.4.2 Phase 2: Full Tier-1 business rule evaluated directly against live .NET objects
/// (single object, zero-CAS session, and 1,000-object batch) vs untyped dynamic NetCalc, DynamicExpresso,
/// Flee, and hand-written C#.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class InteropBusinessRuleBenchmarks
{
    private const int BatchSize = 1000;
    private static readonly DateTime DefaultExpiry = new(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan ThirtyDays = TimeSpan.FromDays(30);

    private BenchOrderModel[] _orders = null!;
    private bool[] _boolOut = null!;
    private CompiledObjectExpression<BenchOrderModel> _typedRule = null!;
    private CompiledExpression _dynamicRule = null!;
    private BoundExpressionEvaluator _dynamicBound = null!;
    private Func<BenchOrderModel, bool> _dynamicExpresso = null!;
    private Func<BenchOrderModel, bool> _fleeCompiled = null!;

    [GlobalSetup]
    public void Setup()
    {
        var baseDate = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _orders = new BenchOrderModel[BatchSize];
        _boolOut = new bool[BatchSize];

        for (int i = 0; i < BatchSize; i++)
        {
            _orders[i] = new BenchOrderModel
            {
                IsCancelled = (i % 7) == 0,
                Tier = (i % 3) switch { 0 => "gold", 1 => "platinum", _ => "silver" },
                Email = (i % 2) == 0 ? "VIP.Alice@example.com" : "regular.bob@example.com",
                CreatedAt = baseDate,
                ExpiresAt = (i % 5) == 0 ? null : baseDate.AddDays(60),
                Bounds = new BenchDimStruct { Width = 2.0 + (i & 7), Height = 3.0, Depth = 4.0 },
            };
        }

        const string ruleExpr =
            "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

        var schema = MathModelSchema.ForClass<BenchOrderModel>()
            .Field("isCancelled", (BenchOrderModel o) => ref o.IsCancelled)
            .Field("tier", (BenchOrderModel o) => ref o.Tier)
            .Field("email", (BenchOrderModel o) => ref o.Email)
            .Field("createdAt", (BenchOrderModel o) => ref o.CreatedAt)
            .Field("expiresAt", (BenchOrderModel o) => ref o.ExpiresAt);

        _typedRule = MathEngine.Compile(ruleExpr, schema);
        // Warm up Tier-1 O2 before measuring
        for (int i = 0; i < 128; i++) _typedRule.EvaluateBoolean(_orders[i % BatchSize]);
        _typedRule.EvaluateBatchBoolean(_orders, _boolOut);
        _ = _typedRule.CountMatches(_orders);
        for (int i = 0; i < 64; i++)
        {
            _typedRule.EvaluateBatchBoolean(_orders, _boolOut);
            _ = _typedRule.CountMatches(_orders);
        }
        _typedRule.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        _dynamicRule = MathEngine.Compile(ruleExpr);
        _dynamicBound = _dynamicRule.CreateBoundEvaluator();
        for (int i = 0; i < 128; i++)
        {
            var o = _orders[i % BatchSize];
            _dynamicBound
                .Set("isCancelled", o.IsCancelled)
                .Set("tier", o.Tier)
                .Set("email", o.Email)
                .Set("expiresAt", o.ExpiresAt is { } dt ? CalcValue.FromDateTime(dt) : CalcValue.Null)
                .Set("createdAt", o.CreatedAt);
            _ = _dynamicBound.EvaluateBoolean();
        }
        _dynamicRule.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        var interpreter = new ExpressoInterpreter();
        interpreter.SetVariable("defaultExpiry", DefaultExpiry);
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<BenchOrderModel, bool>>(
            "!o.IsCancelled && (o.Tier == \"gold\" || o.Tier == \"platinum\") && o.Email.ToLowerInvariant().StartsWith(\"vip\") && (o.ExpiresAt ?? defaultExpiry) > o.CreatedAt.AddDays(30)",
            "o");

        var fleeCtx = new FleeContext();
        fleeCtx.Variables["o"] = _orders[0];
        fleeCtx.Variables["fallback"] = DefaultExpiry;
        var fleeExpr = fleeCtx.CompileGeneric<bool>(
            "not o.IsCancelled and (o.Tier = \"gold\" or o.Tier = \"platinum\") and o.Email.ToLowerInvariant().StartsWith(\"vip\") and (if(o.ExpiresAt.HasValue, o.ExpiresAt.Value, fallback)) > o.CreatedAt.AddDays(30)");
        _fleeCompiled = order =>
        {
            fleeCtx.Variables["o"] = order;
            return fleeExpr.Evaluate();
        };
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _typedRule?.Dispose();
        _dynamicRule?.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public int NetCalc_ObjectCountMatches() => _typedRule.CountMatches(_orders);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NetCalc_ObjectBatchBool()
    {
        _typedRule.EvaluateBatchBoolean(_orders, _boolOut);
        int count = 0;
        for (int i = 0; i < _boolOut.Length; i++)
            if (_boolOut[i]) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NetCalc_TypedClassSession()
    {
        int count = 0;
        using var session = _typedRule.CreateSession();
        for (int i = 0; i < _orders.Length; i++)
            if (session.EvaluateBoolean(_orders[i])) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NetCalc_TypedClassSingle()
    {
        int count = 0;
        for (int i = 0; i < _orders.Length; i++)
            if (_typedRule.EvaluateBoolean(_orders[i])) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int NetCalc_DynamicBoundLoop()
    {
        int count = 0;
        for (int i = 0; i < _orders.Length; i++)
        {
            var o = _orders[i];
            _dynamicBound
                .Set("isCancelled", o.IsCancelled)
                .Set("tier", o.Tier)
                .Set("email", o.Email)
                .Set("expiresAt", o.ExpiresAt is { } dt ? CalcValue.FromDateTime(dt) : CalcValue.Null)
                .Set("createdAt", o.CreatedAt);
            if (_dynamicBound.EvaluateBoolean()) count++;
        }
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int DynamicExpresso_ObjectLoop()
    {
        int count = 0;
        for (int i = 0; i < _orders.Length; i++)
            if (_dynamicExpresso(_orders[i])) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Flee_ObjectLoop()
    {
        int count = 0;
        for (int i = 0; i < _orders.Length; i++)
            if (_fleeCompiled(_orders[i])) count++;
        return count;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int CSharp_DirectLoop()
    {
        int count = 0;
        for (int i = 0; i < _orders.Length; i++)
        {
            var o = _orders[i];
            if (!o.IsCancelled
                && (o.Tier == "gold" || o.Tier == "platinum")
                && o.Email.ToLowerInvariant().StartsWith("vip", StringComparison.Ordinal)
                && (o.ExpiresAt ?? DefaultExpiry) > o.CreatedAt + ThirtyDays)
            {
                count++;
            }
        }
        return count;
    }
}

/// <summary>
/// MicroJit 0.4.2 Phase 1: Unmanaged struct + nested struct span evaluation (1,000 rows, per row)
/// vs legacy double[] flattening + BatchRows, DynamicExpresso, and hand-written C#.
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class InteropStructBatchBenchmarks
{
    private const int BatchSize = 1000;

    private BenchOrderLineStruct[] _lines = null!;
    private double[] _results = null!;
    private double[] _flattenedRows = null!;
    private CompiledStructExpression<BenchOrderLineStruct> _structExpr = null!;
    private CompiledExpression _legacyRowsExpr = null!;
    private Func<BenchOrderLineStruct, double> _dynamicExpresso = null!;

    [GlobalSetup]
    public void Setup()
    {
        _lines = new BenchOrderLineStruct[BatchSize];
        _results = new double[BatchSize];
        _flattenedRows = new double[BatchSize * 5];

        for (int i = 0; i < BatchSize; i++)
        {
            _lines[i] = new BenchOrderLineStruct
            {
                UnitPrice = 12.5 + (i % 50) * 0.75,
                Quantity = (i % 9) + 1,
                Discount = (i % 4) * 0.05,
                Dimensions = new BenchDimStruct
                {
                    Width = 1.5 + (i % 5),
                    Height = 2.0 + (i % 3),
                    Depth = 3.0,
                },
            };
        }

        var dimSchema = MathModelSchema.ForStruct<BenchDimStruct>()
            .Field("width", (ref BenchDimStruct d) => ref d.Width)
            .Field("height", (ref BenchDimStruct d) => ref d.Height)
            .Field("depth", (ref BenchDimStruct d) => ref d.Depth);

        var lineSchema = MathModelSchema.ForStruct<BenchOrderLineStruct>()
            .Field("unitPrice", (ref BenchOrderLineStruct l) => ref l.UnitPrice)
            .Field("quantity", (ref BenchOrderLineStruct l) => ref l.Quantity)
            .Field("discount", (ref BenchOrderLineStruct l) => ref l.Discount)
            .StructField("dimensions", (ref BenchOrderLineStruct l) => ref l.Dimensions, dimSchema);

        _structExpr = MathEngine.Compile("unitPrice * quantity * (1 - discount) + dimensions.width * dimensions.height", lineSchema);
        for (int i = 0; i < 80; i++)
        {
            _structExpr.EvaluateBatch(_lines, _results);
            _ = _structExpr.Sum(_lines);
            _ = _structExpr.Evaluate(in _lines[0]);
        }
        _structExpr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        _legacyRowsExpr = MathEngine.Compile("p * q * (1 - d) + w * h", "p", "q", "d", "w", "h");
        for (int i = 0; i < 80; i++)
        {
            _legacyRowsExpr.EvaluateBatchRows(_flattenedRows, _results);
        }
        _legacyRowsExpr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<BenchOrderLineStruct, double>>(
            "l.UnitPrice * l.Quantity * (1.0 - l.Discount) + l.Dimensions.Width * l.Dimensions.Height",
            "l");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _structExpr?.Dispose();
        _legacyRowsExpr?.Dispose();
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public double NetCalc_StructSum() => _structExpr.Sum(_lines);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_StructBatch()
    {
        _structExpr.EvaluateBatch(_lines, _results);
        return _results[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_StructSession()
    {
        double sum = 0;
        using var session = _structExpr.CreateSession();
        for (int i = 0; i < _lines.Length; i++)
            sum += session.Evaluate(in _lines[i]);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_LegacyFlattenAndBatchRows()
    {
        for (int i = 0; i < _lines.Length; i++)
        {
            ref readonly var l = ref _lines[i];
            int dst = i * 5;
            _flattenedRows[dst] = l.UnitPrice;
            _flattenedRows[dst + 1] = l.Quantity;
            _flattenedRows[dst + 2] = l.Discount;
            _flattenedRows[dst + 3] = l.Dimensions.Width;
            _flattenedRows[dst + 4] = l.Dimensions.Height;
        }
        _legacyRowsExpr.EvaluateBatchRows(_flattenedRows, _results);
        return _results[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double DynamicExpresso_StructLoop()
    {
        double sum = 0;
        for (int i = 0; i < _lines.Length; i++)
            sum += _dynamicExpresso(_lines[i]);
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double CSharp_DirectLoop()
    {
        double sum = 0;
        for (int i = 0; i < _lines.Length; i++)
        {
            ref readonly var l = ref _lines[i];
            sum += l.UnitPrice * l.Quantity * (1.0 - l.Discount) + l.Dimensions.Width * l.Dimensions.Height;
        }
        return sum;
    }
}

/// <summary>
/// MicroJit 0.4.2 Phase 3: Polymorphic Guarded Devirtualization (GDV) &amp; PGO tiered inline caches
/// across Monomorphic, Bimorphic, and Megamorphic object arrays (1,000 objects, per object).
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class InteropPolymorphicGdvBenchmarks
{
    private const int BatchSize = 1000;

    [Params("Monomorphic", "Bimorphic", "Megamorphic")]
    public string Distribution { get; set; } = "Monomorphic";

    private IBenchPricedLine[] _lines = null!;
    private double[] _results = null!;
    private CompiledObjectExpression<IBenchPricedLine> _gdvExpr = null!;
    private Func<IBenchPricedLine, double> _dynamicExpresso = null!;

    [GlobalSetup]
    public void Setup()
    {
        _lines = new IBenchPricedLine[BatchSize];
        _results = new double[BatchSize];

        for (int i = 0; i < BatchSize; i++)
        {
            double price = 15.0 + (i % 40);
            int qty = (i % 7) + 1;
            _lines[i] = Distribution switch
            {
                "Monomorphic" => new BenchStandardLine { UnitPrice = price, Quantity = qty },
                "Bimorphic" => (i & 1) == 0
                    ? new BenchStandardLine { UnitPrice = price, Quantity = qty }
                    : new BenchVipLine { UnitPrice = price, Quantity = qty, DiscountRate = 0.2 },
                _ => (i & 3) switch
                {
                    0 => new BenchStandardLine { UnitPrice = price, Quantity = qty },
                    1 => new BenchVipLine { UnitPrice = price, Quantity = qty, DiscountRate = 0.2 },
                    2 => new BenchPromoLine { UnitPrice = price, Quantity = qty, Code = "PROMO" },
                    _ => new BenchBulkLine { UnitPrice = price, Quantity = qty, DiscountRate = 0.25 },
                },
            };
        }

        var stdSchema = MathModelSchema.ForClass<BenchStandardLine>()
            .Field("unitPrice", (BenchStandardLine l) => ref l.UnitPrice)
            .Field("quantity", (BenchStandardLine l) => ref l.Quantity)
            .Constant("discountRate", 0.0);

        var vipSchema = MathModelSchema.ForClass<BenchVipLine>()
            .Field("unitPrice", (BenchVipLine l) => ref l.UnitPrice)
            .Field("quantity", (BenchVipLine l) => ref l.Quantity)
            .Field("discountRate", (BenchVipLine l) => ref l.DiscountRate);

        var promoSchema = MathModelSchema.ForClass<BenchPromoLine>()
            .Field("unitPrice", (BenchPromoLine l) => ref l.UnitPrice)
            .Field("quantity", (BenchPromoLine l) => ref l.Quantity)
            .Constant("discountRate", 0.15);

        var bulkSchema = MathModelSchema.ForClass<BenchBulkLine>()
            .Field("unitPrice", (BenchBulkLine l) => ref l.UnitPrice)
            .Field("quantity", (BenchBulkLine l) => ref l.Quantity)
            .Field("discountRate", (BenchBulkLine l) => ref l.DiscountRate);

        var polySchema = MathModelSchema.ForPolymorphic<IBenchPricedLine>()
            .Variant(stdSchema)
            .Variant(vipSchema)
            .Variant(promoSchema)
            .Variant(bulkSchema);

        _gdvExpr = MathEngine.Compile("unitPrice * quantity * (1 - discountRate)", polySchema);
        // Warm up Tier-0 profiling -> Tier-1 inline cache specialization
        for (int i = 0; i < 80; i++)
        {
            _ = _gdvExpr.Sum(_lines);
            _gdvExpr.EvaluateBatch(_lines, _results);
        }
        _gdvExpr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        var interpreter = new ExpressoInterpreter();
        _dynamicExpresso = interpreter.ParseAsDelegate<Func<IBenchPricedLine, double>>(
            "l.UnitPriceProp * l.QuantityProp * (1.0 - l.DiscountRateProp)",
            "l");
    }

    [GlobalCleanup]
    public void Cleanup() => _gdvExpr?.Dispose();

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public double NetCalc_GdvSum() => _gdvExpr.Sum(_lines);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_GdvBatch()
    {
        _gdvExpr.EvaluateBatch(_lines, _results);
        return _results[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double CSharp_InterfaceVirtualLoop()
    {
        double sum = 0;
        for (int i = 0; i < _lines.Length; i++)
            sum += _lines[i].ComputeTotal();
        return sum;
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double DynamicExpresso_InterfaceLoop()
    {
        double sum = 0;
        for (int i = 0; i < _lines.Length; i++)
            sum += _dynamicExpresso(_lines[i]);
        return sum;
    }
}

/// <summary>
/// MicroJit 0.4.2 Phase 4: Embedded struct-in-class zero-copy loads and GC write-barrier
/// <c>WindowStoreObj</c> string batch writes (1,000 objects, per object).
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
public class InteropPhase4Benchmarks
{
    private const int BatchSize = 1000;

    private BenchOrderModel[] _orders = null!;
    private double[] _doubleOut = null!;
    private string?[] _strOut = null!;
    private CompiledObjectExpression<BenchOrderModel> _embeddedExpr = null!;
    private CompiledObjectExpression<BenchOrderModel> _stringBatchExpr = null!;
    private Func<BenchOrderModel, string> _dynamicExpressoStr = null!;

    [GlobalSetup]
    public void Setup()
    {
        _orders = new BenchOrderModel[BatchSize];
        _doubleOut = new double[BatchSize];
        _strOut = new string?[BatchSize];

        for (int i = 0; i < BatchSize; i++)
        {
            _orders[i] = new BenchOrderModel
            {
                IsCancelled = (i % 7) == 0,
                Tier = (i % 3) == 0 ? "gold" : "silver",
                Bounds = new BenchDimStruct
                {
                    Width = 2.0 + (i % 10),
                    Height = 3.0 + (i % 5),
                    Depth = 4.0 + (i % 3),
                },
            };
        }

        var dimSchema = MathModelSchema.ForStruct<BenchDimStruct>()
            .Field("width", (ref BenchDimStruct d) => ref d.Width)
            .Field("height", (ref BenchDimStruct d) => ref d.Height)
            .Field("depth", (ref BenchDimStruct d) => ref d.Depth);

        var orderSchema = MathModelSchema.ForClass<BenchOrderModel>()
            .Field("isCancelled", (BenchOrderModel o) => ref o.IsCancelled)
            .Field("tier", (BenchOrderModel o) => ref o.Tier)
            .StructField("bounds", (BenchOrderModel o) => ref o.Bounds, dimSchema);

        _embeddedExpr = MathEngine.Compile("bounds.width * bounds.height * bounds.depth", orderSchema);
        _stringBatchExpr = MathEngine.Compile("isCancelled ? 'CANCELLED' : (tier == 'gold' ? 'VIP' : 'STANDARD')", orderSchema);

        for (int i = 0; i < 80; i++)
        {
            _embeddedExpr.EvaluateBatch(_orders, _doubleOut);
            _stringBatchExpr.EvaluateBatchStrings(_orders, _strOut);
        }
        _embeddedExpr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();
        _stringBatchExpr.WaitForPendingTierUpsAsync().GetAwaiter().GetResult();

        var interpreter = new ExpressoInterpreter();
        _dynamicExpressoStr = interpreter.ParseAsDelegate<Func<BenchOrderModel, string>>(
            "o.IsCancelled ? \"CANCELLED\" : (o.Tier == \"gold\" ? \"VIP\" : \"STANDARD\")",
            "o");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _embeddedExpr?.Dispose();
        _stringBatchExpr?.Dispose();
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double NetCalc_EmbeddedStructBatch()
    {
        _embeddedExpr.EvaluateBatch(_orders, _doubleOut);
        return _doubleOut[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public double CSharp_EmbeddedStructLoop()
    {
        for (int i = 0; i < _orders.Length; i++)
        {
            var b = _orders[i].Bounds;
            _doubleOut[i] = b.Width * b.Height * b.Depth;
        }
        return _doubleOut[BatchSize - 1];
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = BatchSize)]
    public string? NetCalc_WriteBarrierStringBatch()
    {
        _stringBatchExpr.EvaluateBatchStrings(_orders, _strOut);
        return _strOut[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public string? CSharp_StringBatchLoop()
    {
        for (int i = 0; i < _orders.Length; i++)
        {
            var o = _orders[i];
            _strOut[i] = o.IsCancelled ? "CANCELLED" : (o.Tier == "gold" ? "VIP" : "STANDARD");
        }
        return _strOut[BatchSize - 1];
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public string? DynamicExpresso_StringBatchLoop()
    {
        for (int i = 0; i < _orders.Length; i++)
        {
            _strOut[i] = _dynamicExpressoStr(_orders[i]);
        }
        return _strOut[BatchSize - 1];
    }
}
