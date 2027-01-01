using System.Runtime.CompilerServices;
using MicroJit.Expressions;
using MicroJit.Runtime;
using Xunit;

namespace NetCalc.Tests;

public sealed class InteropModelTests
{
    private const double Tol = 1e-9;

    // =========================================================================
    // Test Domain Models (Phases 1-4)
    // =========================================================================

    private enum LinePriority : byte
    {
        Low = 1,
        Normal = 2,
        High = 5,
    }

    private struct DimStruct
    {
        public double Width;
        public double Height;
        public double Depth;
    }

    private struct OrderLineStruct
    {
        public double UnitPrice;
        public float TaxRate;
        public int Quantity;
        public long Sequence;
        public short Adjustment;
        public byte Flags;
        public bool IsExpedited;
        public LinePriority Priority;
        public DateTime CreatedAt;
        public DateTime? ExpiresAt;
        public TimeSpan LeadTime;
        public double? OverrideDiscount;
        public DimStruct Dimensions;
    }

    private readonly struct ReadOnlyPointStruct
    {
        public readonly double X;
        public readonly double Y;
        public readonly double? Weight;

        public ReadOnlyPointStruct(double x, double y, double? weight)
        {
            X = x;
            Y = y;
            Weight = weight;
        }
    }

    private sealed class AddressModel
    {
        public string? Country;
        public string? ZipCode;
    }

    private sealed class CustomerModel
    {
        public string? Name;
        public string? Tier;
        public AddressModel? Address;
    }

    private sealed class OrderRuleModel
    {
        public bool IsCancelled;
        public string Tier = string.Empty;
        public string Email = string.Empty;
        public DateTime CreatedAt;
        public DateTime? ExpiresAt;
        public double Subtotal;
        public CustomerModel? Customer;
        public DimStruct PackageBounds;
        public readonly DimStruct FixedBounds;

        public OrderRuleModel()
        {
            FixedBounds = new DimStruct { Width = 2, Height = 3, Depth = 4 };
        }

        public OrderRuleModel(DimStruct fixedBounds)
        {
            FixedBounds = fixedBounds;
        }
    }

    private sealed class ImmutableAutoPropOrder
    {
        public double Price { get; }
        public int Count { get; }
        public string Code { get; }

        public ImmutableAutoPropOrder(double price, int count, string code)
        {
            Price = price;
            Count = count;
            Code = code;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Price>k__BackingField")]
        public static extern ref double GetPriceRef(ImmutableAutoPropOrder order);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Count>k__BackingField")]
        public static extern ref int GetCountRef(ImmutableAutoPropOrder order);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Code>k__BackingField")]
        public static extern ref string GetCodeRef(ImmutableAutoPropOrder order);
    }

    private interface IPricedLine
    {
        double ComputeExpected();
    }

    private sealed class StandardLine : IPricedLine
    {
        public double UnitPrice;
        public int Quantity;
        public string Label = "std";

        public double ComputeExpected() => UnitPrice * Quantity;
    }

    private sealed class VipLine : IPricedLine
    {
        public int Quantity;
        public double UnitPrice;
        public double DiscountRate;
        public string Label = "vip";

        public double ComputeExpected() => UnitPrice * Quantity * (1.0 - DiscountRate);
    }

    private sealed class PromoLine : IPricedLine
    {
        public string Code = string.Empty;
        public double UnitPrice;
        public int Quantity;
        public string Label = "promo";

        public double ComputeExpected() => UnitPrice * Quantity * (1.0 - 0.15);
    }

    private sealed class BulkLine : IPricedLine
    {
        public double UnitPrice;
        public double DiscountRate;
        public int Quantity;
        public string Label = "bulk";

        public double ComputeExpected() => UnitPrice * Quantity * (1.0 - DiscountRate);
    }

    private sealed class UnregisteredLine : IPricedLine
    {
        public double ComputeExpected() => 0;
    }

    private sealed class OrderWithPolymorphicPricing
    {
        public double Subtotal;
        public IPricedLine? Pricing;
    }

    private static MathStructModelSchema<OrderLineStruct> CreateOrderLineStructSchema()
    {
        var dimSchema = MathModelSchema.ForStruct<DimStruct>()
            .Field("width", (ref DimStruct d) => ref d.Width)
            .Field("height", (ref DimStruct d) => ref d.Height)
            .Field("depth", (ref DimStruct d) => ref d.Depth);

        return MathModelSchema.ForStruct<OrderLineStruct>()
            .Field("unitPrice", (ref OrderLineStruct o) => ref o.UnitPrice)
            .Field("taxRate", (ref OrderLineStruct o) => ref o.TaxRate)
            .Field("quantity", (ref OrderLineStruct o) => ref o.Quantity)
            .Field("sequence", (ref OrderLineStruct o) => ref o.Sequence)
            .Field("adjustment", (ref OrderLineStruct o) => ref o.Adjustment)
            .Field("flags", (ref OrderLineStruct o) => ref o.Flags)
            .Field("isExpedited", (ref OrderLineStruct o) => ref o.IsExpedited)
            .Field("priority", (ref OrderLineStruct o) => ref o.Priority)
            .Field("createdAt", (ref OrderLineStruct o) => ref o.CreatedAt)
            .NullableField("expiresAt", (ref OrderLineStruct o) => ref o.ExpiresAt)
            .Field("leadTime", (ref OrderLineStruct o) => ref o.LeadTime)
            .NullableField("overrideDiscount", (ref OrderLineStruct o) => ref o.OverrideDiscount)
            .StructField("dimensions", (ref OrderLineStruct o) => ref o.Dimensions, dimSchema);
    }

    private static MathClassModelSchema<OrderRuleModel> CreateOrderRuleModelSchema()
    {
        var addrSchema = MathModelSchema.ForClass<AddressModel>()
            .Field("country", (AddressModel a) => ref a.Country)
            .Field("zip", (AddressModel a) => ref a.ZipCode);

        var custSchema = MathModelSchema.ForClass<CustomerModel>()
            .Field("name", (CustomerModel c) => ref c.Name)
            .Field("tier", (CustomerModel c) => ref c.Tier)
            .ObjectField("address", (CustomerModel c) => ref c.Address, addrSchema);

        var dimSchema = MathModelSchema.ForStruct<DimStruct>()
            .Field("width", (ref DimStruct d) => ref d.Width)
            .Field("height", (ref DimStruct d) => ref d.Height)
            .Field("depth", (ref DimStruct d) => ref d.Depth);

        return MathModelSchema.ForClass<OrderRuleModel>()
            .Field("isCancelled", (OrderRuleModel o) => ref o.IsCancelled)
            .Field("tier", (OrderRuleModel o) => ref o.Tier)
            .Field("email", (OrderRuleModel o) => ref o.Email)
            .Field("createdAt", (OrderRuleModel o) => ref o.CreatedAt)
            .Field("expiresAt", (OrderRuleModel o) => ref o.ExpiresAt)
            .Field("subtotal", (OrderRuleModel o) => ref o.Subtotal)
            .ObjectField("customer", (OrderRuleModel o) => ref o.Customer, custSchema)
            .StructField("bounds", (OrderRuleModel o) => ref o.PackageBounds, dimSchema)
            .ReadOnlyStructField("fixedBounds", (OrderRuleModel o) => ref o.FixedBounds, dimSchema);
    }

    private static MathClassModelSchema<IPricedLine> CreatePolymorphicLineSchema()
    {
        var stdSchema = MathModelSchema.ForClass<StandardLine>()
            .Field("unitPrice", (StandardLine l) => ref l.UnitPrice)
            .Field("quantity", (StandardLine l) => ref l.Quantity)
            .Field("label", (StandardLine l) => ref l.Label)
            .Constant("discountRate", 0.0)
            .Constant("kind", "standard");

        var vipSchema = MathModelSchema.ForClass<VipLine>()
            .Field("unitPrice", (VipLine l) => ref l.UnitPrice)
            .Field("quantity", (VipLine l) => ref l.Quantity)
            .Field("discountRate", (VipLine l) => ref l.DiscountRate)
            .Field("label", (VipLine l) => ref l.Label)
            .Constant("kind", "vip");

        var promoSchema = MathModelSchema.ForClass<PromoLine>()
            .Field("unitPrice", (PromoLine l) => ref l.UnitPrice)
            .Field("quantity", (PromoLine l) => ref l.Quantity)
            .Field("label", (PromoLine l) => ref l.Label)
            .Constant("discountRate", 0.15)
            .Constant("kind", "promo");

        var bulkSchema = MathModelSchema.ForClass<BulkLine>()
            .Field("unitPrice", (BulkLine l) => ref l.UnitPrice)
            .Field("quantity", (BulkLine l) => ref l.Quantity)
            .Field("discountRate", (BulkLine l) => ref l.DiscountRate)
            .Field("label", (BulkLine l) => ref l.Label)
            .Constant("kind", "bulk");

        return MathModelSchema.ForPolymorphic<IPricedLine>()
            .Variant(stdSchema)
            .Variant(vipSchema)
            .Variant(promoSchema)
            .Variant(bulkSchema);
    }

    // =========================================================================
    // 1. Cooperative-GC ObjPtr Dynamic Tier-1 Engine
    // =========================================================================

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void CooperativeDynamic_BusinessRule_AsciiAndUnicodeBailoutParity(JitBackendKind backend)
    {
        const string rule =
            "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";

        using var expr = MathEngine.Compile(rule, new MathCompileOptions { Backend = backend });
        var bound = expr.CreateBoundEvaluator();

        // Fast ASCII cooperative path (0 allocations)
        bound
            .Set("isCancelled", false)
            .Set("tier", "gold")
            .Set("email", "VIP.Customer@example.com")
            .Set("expiresAt", CalcValue.Null)
            .Set("createdAt", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.True(bound.EvaluateBoolean());

        bound.Set("tier", "silver");
        Assert.False(bound.EvaluateBoolean());

        bound.Set("tier", "platinum").Set("expiresAt", new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        Assert.False(bound.EvaluateBoolean());

        // Non-ASCII Unicode bailout parity: 'É' triggers cooperative bailout to CalcOperations
        bound
            .Set("expiresAt", CalcValue.Null)
            .Set("email", "vip_Élodie@example.com");
        Assert.True(bound.EvaluateBoolean());

        // Long string literal (> 16 chars) exercising AddConstData path
        using var longStrExpr = MathEngine.Compile("tier == 'enterprise_platinum_ultimate_tier' and endsWith(toLower(email), '@enterprise-domain.example.com')", new MathCompileOptions { Backend = backend });
        Assert.True(longStrExpr.EvaluateBoolean(
            ("tier", "enterprise_platinum_ultimate_tier"),
            ("email", "Admin@ENTERPRISE-DOMAIN.EXAMPLE.COM")));
        Assert.False(longStrExpr.EvaluateBoolean(
            ("tier", "enterprise_platinum_ultimate_tier"),
            ("email", "Admin@other.com")));
    }

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void CooperativeDynamic_OverflowVariablesAndErrorBailouts(JitBackendKind backend)
    {
        // > 8 variables forces DynamicNativeFrame overflow arrays
        const string manyVars =
            "v1 == 'a' and v2 == 'b' and v3 == 'c' and v4 == 'd' and v5 == 'e' and v6 == 'f' and v7 == 'g' and v8 == 'h' and v9 == 'i' and v10 == 'j'";
        using var expr = MathEngine.Compile(manyVars, new MathCompileOptions { Backend = backend });
        var bound = expr.CreateBoundEvaluator()
            .Set("v1", "a").Set("v2", "b").Set("v3", "c").Set("v4", "d")
            .Set("v5", "e").Set("v6", "f").Set("v7", "g").Set("v8", "h")
            .Set("v9", "i").Set("v10", "j");
        Assert.True(bound.EvaluateBoolean());
        bound.Set("v10", "z");
        Assert.False(bound.EvaluateBoolean());

        // Int64 overflow bails out cleanly to CalcOperations and promotes to double; runtime type errors throw MathEvaluationException
        using var addExpr = MathEngine.Compile("a + b", new MathCompileOptions { Backend = backend });
        var overflowVal = addExpr.EvaluateValue(("a", long.MaxValue), ("b", 1L));
        Assert.Equal(CalcValueKind.Number, overflowVal.Kind);
        Assert.Equal((double)long.MaxValue + 1.0, overflowVal.AsDouble(), Tol);

        using var predExpr = MathEngine.Compile("startsWith(s, 'a')", new MathCompileOptions { Backend = backend });
        Assert.Throws<MathEvaluationException>(() => predExpr.EvaluateBoolean(("s", 42L)));
    }

    [Fact]
    public void MemberAccessSyntax_UntypedFlattenedDottedVariablesAndLiterals()
    {
        using var expr = MathEngine.Compile("order.subtotal * (1 + tax.rate) + 0.5");
        Assert.Equal(["order.subtotal", "tax.rate"], expr.VariableNames);
        Assert.Equal(100.0 * 1.08 + 0.5, expr.Evaluate(("order.subtotal", 100.0), ("tax.rate", 0.08)), Tol);
    }

    // =========================================================================
    // 2. Phase 1: Unmanaged Struct & Span Accessors
    // =========================================================================

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void Phase1_StructModel_ScalarsNestedStructsTemporalAndBatch(JitBackendKind backend)
    {
        var schema = CreateOrderLineStructSchema();
        var opts = new MathCompileOptions { Backend = backend };

        using var totalExpr = MathEngine.Compile(
            "unitPrice * quantity * (1 - (overrideDiscount ?? 0.0)) * (1 + taxRate) + adjustment + (isExpedited ? 15.0 : 0.0)",
            schema,
            opts);

        using var volumeExpr = MathEngine.Compile(
            "dimensions.width * dimensions.height * dimensions.depth",
            schema,
            opts);

        using var ruleExpr = MathEngine.Compile(
            "priority >= 2 and (expiresAt ?? date('2099-01-01')) > createdAt + leadTime and flags == 3",
            schema,
            opts);

        var line = new OrderLineStruct
        {
            UnitPrice = 25.5,
            TaxRate = 0.1f,
            Quantity = 4,
            Sequence = 100001,
            Adjustment = -2,
            Flags = 3,
            IsExpedited = true,
            Priority = LinePriority.High,
            CreatedAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            ExpiresAt = null,
            LeadTime = TimeSpan.FromDays(14),
            OverrideDiscount = 0.2,
            Dimensions = new DimStruct { Width = 2.5, Height = 4.0, Depth = 3.0 },
        };

        double expectedTotal = 25.5 * 4 * (1.0 - 0.2) * (1.0 + 0.1f) - 2 + 15.0;
        Assert.Equal(expectedTotal, totalExpr.Evaluate(in line), Tol);
        Assert.Equal(30.0, volumeExpr.Evaluate(in line), Tol);
        Assert.True(ruleExpr.EvaluateBoolean(in line));

        using (var session = totalExpr.CreateSession())
        {
            Assert.Equal(expectedTotal, session.Evaluate(in line), Tol);
        }

        // Batch sizes covering 0, tail-only (3), exact 4, 4+tail (17)
        foreach (int n in new[] { 0, 1, 3, 4, 17 })
        {
            var items = new OrderLineStruct[n];
            double expectedSum = 0;
            int expectedMatches = 0;
            for (int i = 0; i < n; i++)
            {
                items[i] = line;
                items[i].UnitPrice = 10.0 + i * 1.5;
                items[i].Quantity = (i % 5) + 1;
                items[i].OverrideDiscount = i % 2 == 0 ? 0.1 : null;
                items[i].IsExpedited = i % 3 == 0;
                items[i].ExpiresAt = i % 4 == 0
                    ? new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Utc) // fails > createdAt + 14d
                    : null;

                double t = items[i].UnitPrice * items[i].Quantity * (1.0 - (items[i].OverrideDiscount ?? 0.0)) * (1.0 + items[i].TaxRate) + items[i].Adjustment + (items[i].IsExpedited ? 15.0 : 0.0);
                expectedSum += t;
                if (items[i].ExpiresAt is null) expectedMatches++;
            }

            var batchTotals = new double[n];
            var batchFlags = new bool[n];
            totalExpr.EvaluateBatch(items, batchTotals);
            ruleExpr.EvaluateBatchBoolean(items, batchFlags);

            for (int i = 0; i < n; i++)
            {
                Assert.Equal(totalExpr.Evaluate(in items[i]), batchTotals[i], Tol);
                Assert.Equal(items[i].ExpiresAt is null, batchFlags[i]);
            }

            Assert.Equal(expectedSum, totalExpr.Sum(items), 1e-6);
            Assert.Equal(expectedMatches, ruleExpr.CountMatches(items));
        }
    }

    [Fact]
    public void Phase1_ReadOnlyStructAndPrebuiltJitField()
    {
        var schema = MathModelSchema.ForStruct<ReadOnlyPointStruct>()
            .ReadOnlyField("x", (in ReadOnlyPointStruct p) => ref p.X)
            .Field("y", JitField.ReadOnlyStruct((in ReadOnlyPointStruct p) => ref p.Y, "y"))
            .ReadOnlyNullableField("w", (in ReadOnlyPointStruct p) => ref p.Weight);

        using var expr = MathEngine.Compile("sqrt(x * x + y * y) * (w ?? 1.0)", schema);
        var pt1 = new ReadOnlyPointStruct(3.0, 4.0, null);
        var pt2 = new ReadOnlyPointStruct(3.0, 4.0, 2.5);
        Assert.Equal(5.0, expr.Evaluate(in pt1), Tol);
        Assert.Equal(12.5, expr.Evaluate(in pt2), Tol);
    }

    // =========================================================================
    // 3. Phase 2 & 4: Managed Class, Auto-Properties, Nested Graph & Embedded Struct
    // =========================================================================

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void Phase2And4_ClassModel_BusinessRuleNestedGraphEmbeddedStructAndBatch(JitBackendKind backend)
    {
        var schema = CreateOrderRuleModelSchema();
        var opts = new MathCompileOptions { Backend = backend };

        // Full Tier-1 business rule evaluated directly against live .NET OrderRuleModel objects
        const string rule =
            "!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')";
        using var ruleExpr = MathEngine.Compile(rule, schema, opts);

        // Phase 4 embedded struct-in-class + nested object graph with null safety
        using var shippingExpr = MathEngine.Compile(
            "bounds.width * bounds.height * bounds.depth + fixedBounds.width * fixedBounds.height + ((customer.address.country ?? 'US') == 'CA' ? 12.0 : 5.0)",
            schema,
            opts);

        // Nullable object check
        using var nullCheckExpr = MathEngine.Compile("isNull(customer) or customer.address == null", schema, opts);

        var order1 = new OrderRuleModel
        {
            IsCancelled = false,
            Tier = "gold",
            Email = "VIP.Alice@example.com",
            CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ExpiresAt = null,
            Subtotal = 250.0,
            Customer = new CustomerModel
            {
                Name = "Alice",
                Tier = "gold",
                Address = new AddressModel { Country = "CA", ZipCode = "H2X" },
            },
            PackageBounds = new DimStruct { Width = 3.0, Height = 4.0, Depth = 5.0 },
        };

        var order2 = new OrderRuleModel
        {
            IsCancelled = false,
            Tier = "platinum",
            Email = "vip_Élodie@example.com", // triggers Unicode bailout + resume!
            CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            ExpiresAt = new DateTime(2027, 2, 1, 0, 0, 0, DateTimeKind.Utc),
            Subtotal = 100.0,
            Customer = null, // null intermediate object!
            PackageBounds = new DimStruct { Width = 2.0, Height = 2.0, Depth = 2.0 },
        };

        var order3 = new OrderRuleModel
        {
            IsCancelled = true,
            Tier = "gold",
            Email = "vip@example.com",
            CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
            Customer = new CustomerModel { Name = "Bob", Address = null },
            PackageBounds = new DimStruct { Width = 1.0, Height = 1.0, Depth = 1.0 },
        };

        Assert.True(ruleExpr.EvaluateBoolean(order1));
        Assert.True(ruleExpr.EvaluateBoolean(order2));
        Assert.False(ruleExpr.EvaluateBoolean(order3));

        // 3*4*5 + 2*3 + 12 = 60 + 6 + 12 = 78
        Assert.Equal(78.0, shippingExpr.Evaluate(order1), Tol);
        // 2*2*2 + 2*3 + 5 = 8 + 6 + 5 = 19 (customer == null -> country defaults to 'US')
        Assert.Equal(19.0, shippingExpr.Evaluate(order2), Tol);
        // 1*1*1 + 2*3 + 5 = 12 (customer.address == null -> defaults to 'US')
        Assert.Equal(12.0, shippingExpr.Evaluate(order3), Tol);

        Assert.False(nullCheckExpr.EvaluateBoolean(order1));
        Assert.True(nullCheckExpr.EvaluateBoolean(order2));
        Assert.True(nullCheckExpr.EvaluateBoolean(order3));

        using (var session = ruleExpr.CreateSession())
        {
            Assert.True(session.EvaluateBoolean(order1));
            Assert.True(session.EvaluateBoolean(order2));
            Assert.False(session.EvaluateBoolean(order3));
        }

        // Batch with mixed ASCII + non-ASCII Unicode bailout-and-resume across > 4 items
        var batch = new[] { order1, order2, order3, order1, order2, order3, order1 };
        var boolOut = new bool[batch.Length];
        var shipOut = new double[batch.Length];
        ruleExpr.EvaluateBatchBoolean(batch, boolOut);
        shippingExpr.EvaluateBatch(batch, shipOut);

        Assert.Equal([true, true, false, true, true, false, true], boolOut);
        Assert.Equal(5, ruleExpr.CountMatches(batch));
        Assert.Equal(78 + 19 + 12 + 78 + 19 + 12 + 78, shippingExpr.Sum(batch), Tol);
    }

    [Fact]
    public void Phase2_AutoPropertyWithUnsafeAccessorAndSampleConstructor()
    {
        var sample = new ImmutableAutoPropOrder(1.0, 1, "X");
        var schema = MathModelSchema.ForClass(sample)
            .Field("price", static (ImmutableAutoPropOrder o) => ref ImmutableAutoPropOrder.GetPriceRef(o))
            .Field("count", static (ImmutableAutoPropOrder o) => ref ImmutableAutoPropOrder.GetCountRef(o))
            .Field("code", static (ImmutableAutoPropOrder o) => ref ImmutableAutoPropOrder.GetCodeRef(o));

        using var expr = MathEngine.Compile("startsWith(code, 'PRO') ? price * count * 0.9 : price * count", schema);
        Assert.Equal(90.0, expr.Evaluate(new ImmutableAutoPropOrder(25.0, 4, "PRO-1")), Tol);
        Assert.Equal(100.0, expr.Evaluate(new ImmutableAutoPropOrder(25.0, 4, "STD-1")), Tol);
    }

    // =========================================================================
    // 4. Phase 3: Polymorphic GDV & Tiered Inline-Cache Specialization + Deopt
    // =========================================================================

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void Phase3_PolymorphicGdv_AllVariantsAndNestedPolymorphicField(JitBackendKind backend)
    {
        var polySchema = CreatePolymorphicLineSchema();
        var opts = new MathCompileOptions { Backend = backend };

        using var totalExpr = MathEngine.Compile("unitPrice * quantity * (1 - discountRate)", polySchema, opts);
        using var predExpr = MathEngine.Compile("kind == 'vip' or unitPrice * quantity >= 100", polySchema, opts);
        using var labelExpr = MathEngine.Compile("label", polySchema, opts);

        IPricedLine[] lines =
        [
            new StandardLine { UnitPrice = 20, Quantity = 3, Label = "s1" },
            new VipLine { UnitPrice = 50, Quantity = 2, DiscountRate = 0.25, Label = "v1" },
            new PromoLine { UnitPrice = 40, Quantity = 3, Label = "p1" },
            new BulkLine { UnitPrice = 10, Quantity = 20, DiscountRate = 0.30, Label = "b1" },
        ];

        var results = new double[lines.Length];
        totalExpr.EvaluateBatch(lines, results);
        for (int i = 0; i < lines.Length; i++)
        {
            Assert.Equal(lines[i].ComputeExpected(), totalExpr.Evaluate(lines[i]), Tol);
            Assert.Equal(lines[i].ComputeExpected(), results[i], Tol);
        }

        Assert.Equal(lines.Sum(l => l.ComputeExpected()), totalExpr.Sum(lines), Tol);
        Assert.Equal(3, predExpr.CountMatches(lines)); // VipLine, PromoLine (120), BulkLine (200)

        var labels = new string?[lines.Length];
        labelExpr.EvaluateBatchStrings(lines, labels);
        Assert.Equal(["s1", "v1", "p1", "b1"], labels);

        // Unregistered subtype throws clean MathEvaluationException
        Assert.Throws<MathEvaluationException>(() => totalExpr.Evaluate(new UnregisteredLine()));

        // Nested polymorphic field traversal
        var orderSchema = MathModelSchema.ForClass<OrderWithPolymorphicPricing>()
            .Field("subtotal", (OrderWithPolymorphicPricing o) => ref o.Subtotal)
            .ObjectField("pricing", (OrderWithPolymorphicPricing o) => ref o.Pricing, polySchema);

        using var nestedPolyExpr = MathEngine.Compile("subtotal * (1 - (pricing.discountRate ?? 0.0))", orderSchema, opts);
        Assert.Equal(100.0, nestedPolyExpr.Evaluate(new OrderWithPolymorphicPricing { Subtotal = 100, Pricing = lines[0] }), Tol);
        Assert.Equal(75.0, nestedPolyExpr.Evaluate(new OrderWithPolymorphicPricing { Subtotal = 100, Pricing = lines[1] }), Tol);
        Assert.Equal(85.0, nestedPolyExpr.Evaluate(new OrderWithPolymorphicPricing { Subtotal = 100, Pricing = lines[2] }), Tol);
        Assert.Equal(100.0, nestedPolyExpr.Evaluate(new OrderWithPolymorphicPricing { Subtotal = 100, Pricing = null }), Tol);
    }

    [Fact]
    public void Phase3_PolymorphicGdv_InlineCacheSpecializationAndDeoptOnTrafficShift()
    {
        var polySchema = CreatePolymorphicLineSchema();
        var opts = new MathCompileOptions
        {
            Backend = JitBackendKind.Auto,
            Tiering = TieringOptions.Default with
            {
                InitialTier = ExecutionTier.O0,
                HotThreshold = 16,
                DeoptMissThreshold = 4,
                BackgroundCompilation = false,
                EnableInlineCacheSpecialization = true,
            },
        };

        using var expr = MathEngine.Compile("unitPrice * quantity * (1 - discountRate)", polySchema, opts);
        Assert.True(expr.IsPolymorphic);
        Assert.True(expr.TypeProfileSiteCount >= 1);

        var std = new StandardLine { UnitPrice = 20, Quantity = 5 };
        var vip = new VipLine { UnitPrice = 20, Quantity = 5, DiscountRate = 0.2 };
        var promo = new PromoLine { UnitPrice = 20, Quantity = 5 };
        var bulk = new BulkLine { UnitPrice = 20, Quantity = 5, DiscountRate = 0.3 };

        // 1. Warm up monomorphically with StandardLine -> Tier-1 Mono IC
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal(100.0, expr.Evaluate(std), Tol);
        }

        var monoProfiles = expr.GetTypeProfiles();
        Assert.NotEmpty(monoProfiles);
        Assert.Equal(TypeProfileState.Monomorphic, monoProfiles[0].State);
        Assert.Equal(0, expr.DeoptCount);

        // 2. Shift traffic to VipLine -> triggers bounded miss-deopt to Bimorphic IC!
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(80.0, expr.Evaluate(vip), Tol);
        }

        Assert.True(expr.DeoptCount >= 1, $"Expected at least 1 deopt after traffic shift, got {expr.DeoptCount}.");
        var biProfiles = expr.GetTypeProfiles();
        Assert.Equal(TypeProfileState.Bimorphic, biProfiles[0].State);

        // 3. Shift traffic to PromoLine + BulkLine -> transitions to Megamorphic IC, still 100% accurate
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(85.0, expr.Evaluate(promo), Tol);
            Assert.Equal(70.0, expr.Evaluate(bulk), Tol);
        }

        var megaProfiles = expr.GetTypeProfiles();
        Assert.Equal(TypeProfileState.Megamorphic, megaProfiles[0].State);
        Assert.Equal(100.0, expr.Evaluate(std), Tol);
        Assert.Equal(80.0, expr.Evaluate(vip), Tol);
    }

    // =========================================================================
    // 5. Phase 4: GC Write-Barrier Reference Stores (WindowStoreObj)
    // =========================================================================

    [Theory]
    [InlineData(JitBackendKind.Auto)]
    [InlineData(JitBackendKind.Interpreter)]
    public void Phase4_WriteBarrierStringBatch_DirectAndConditionalWithGcSurvival(JitBackendKind backend)
    {
        var schema = CreateOrderRuleModelSchema();
        var opts = new MathCompileOptions { Backend = backend };

        // Expression returning string field directly (no constant string envelope needed)
        using var directStr = MathEngine.Compile("customer.name", schema, opts);
        // Expression returning conditional / coalesced string literals (uses const string table + WindowStoreObj)
        using var labelStr = MathEngine.Compile(
            "isCancelled ? 'CANCELLED' : (tier == 'gold' ? (customer.name ?? 'VIP_ANON') : 'STANDARD')",
            schema,
            opts);

        const int count = 64;
        // Allocate destination arrays early and promote them to Gen2 to test Gen2 -> Gen0 card-table write barrier!
        var directOut = new string?[count];
        var labelOut = new string?[count];
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);

        // Allocate fresh Gen0 strings on fresh models
        var models = new OrderRuleModel[count];
        for (int i = 0; i < count; i++)
        {
            models[i] = new OrderRuleModel
            {
                IsCancelled = i % 5 == 0,
                Tier = i % 2 == 0 ? "gold" : "silver",
                Customer = i % 3 == 0
                    ? null
                    : new CustomerModel { Name = string.Concat("Customer_", i.ToString()) },
            };
        }

        directStr.EvaluateBatchStrings(models, directOut);
        labelStr.EvaluateBatchStrings(models, labelOut);

        // Force Gen0 + Gen2 GC compaction to verify every written string reference survived via CLR write barrier!
        models = null!;
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);

        for (int i = 0; i < count; i++)
        {
            string? expectedName = i % 3 == 0 ? null : $"Customer_{i}";
            Assert.Equal(expectedName, directOut[i]);

            string expectedLabel = i % 5 == 0
                ? "CANCELLED"
                : (i % 2 == 0 ? (expectedName ?? "VIP_ANON") : "STANDARD");
            Assert.Equal(expectedLabel, labelOut[i]);
        }
    }

    [Fact]
    public void TypedModel_CompileTimeValidationRejectsUnknownFields()
    {
        var structSchema = CreateOrderLineStructSchema();
        var classSchema = CreateOrderRuleModelSchema();

        Assert.Throws<MathEvaluationException>(() => MathEngine.Compile("nonExistent + 1", structSchema));
        Assert.Throws<MathEvaluationException>(() => MathEngine.Compile("dimensions.unknownField", structSchema));
        Assert.Throws<MathEvaluationException>(() => MathEngine.Compile("customer.nonExistent", classSchema));
        Assert.Throws<MathEvaluationException>(() => MathEngine.Compile("bounds.nonExistent", classSchema));
    }
}
