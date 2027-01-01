---
title: Typed Models & .NET Interop
description: Compile expressions directly against unmanaged structs, managed classes, nested graphs, embedded structs, and polymorphic interfaces with MicroJit 0.4.2.
---

Starting with **MicroJit `0.4.2`**, NetCalc compiles expressions directly against live `.NET` structs, classes, nested object graphs, embedded structs, and polymorphic interfaces/base classes — with **zero reflection**, **zero `unsafe` code**, **zero marshaling copies**, and **100% NativeAOT compatibility**.

All four MicroJit `0.4.2` interoperability phases are exposed through the fluent [`MathModelSchema`](../../api/) API and `MathEngine.Compile(expression, schema)`.

## Phase 1: Unmanaged Structs & Spans

Use `MathModelSchema.ForStruct<TStruct>()` to bind unmanaged value types (including nested structs, enums, `DateTime`, `TimeSpan`, and `Nullable<T>` fields via `NullableField`):

```csharp
using NetCalc;

struct Dimensions { public double Width, Height, Depth; }
struct OrderLine
{
    public double UnitPrice;
    public int Quantity;
    public double Discount;
    public Dimensions Bounds;
}

var dimSchema = MathModelSchema.ForStruct<Dimensions>()
    .Field("width", (ref Dimensions d) => ref d.Width)
    .Field("height", (ref Dimensions d) => ref d.Height)
    .Field("depth", (ref Dimensions d) => ref d.Depth);

var lineSchema = MathModelSchema.ForStruct<OrderLine>()
    .Field("unitPrice", (ref OrderLine l) => ref l.UnitPrice)
    .Field("quantity", (ref OrderLine l) => ref l.Quantity)
    .Field("discount", (ref OrderLine l) => ref l.Discount)
    .StructField("bounds", (ref OrderLine l) => ref l.Bounds, dimSchema);

using var expr = MathEngine.Compile(
    "unitPrice * quantity * (1 - discount) + bounds.width * bounds.height",
    lineSchema);

ReadOnlySpan<OrderLine> lines = GetOrderLines();
double[] totals = new double[lines.Length];

expr.EvaluateBatch(lines, totals); // 4×-unrolled CheckBufWindow native loop (~2.72 ns/row, 0 B)
double grandTotal = expr.Sum(lines); // single native pass, no output buffer (~2.81 ns/row, 0 B)
```

For `readonly struct` models, use `ReadOnlyField`, `ReadOnlyNullableField`, and `ReadOnlyStructField`.

## Phase 2: Managed Classes, Strings & Nested Object Graphs

Use `MathModelSchema.ForClass<TModel>()` (or `ForClass(sampleInstance)` when no parameterless constructor exists) to compile expressions directly against live GC-heap objects using cooperative-GC `ObjPtr` accessors:

```csharp
sealed class OrderModel
{
    public bool IsCancelled;
    public string Tier = "";
    public string Email = "";
    public DateTime CreatedAt;
    public DateTime? ExpiresAt;
    public CustomerModel? Customer;
}

var orderSchema = MathModelSchema.ForClass<OrderModel>()
    .Field("isCancelled", (OrderModel o) => ref o.IsCancelled)
    .Field("tier", (OrderModel o) => ref o.Tier)
    .Field("email", (OrderModel o) => ref o.Email)
    .Field("createdAt", (OrderModel o) => ref o.CreatedAt)
    .Field("expiresAt", (OrderModel o) => ref o.ExpiresAt)
    .ObjectField("customer", (OrderModel o) => ref o.Customer, customerSchema);

using var rule = MathEngine.Compile(
    "!isCancelled and (tier == 'gold' or tier == 'platinum') " +
    "and startsWith(toLower(email), 'vip') " +
    "and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')",
    orderSchema);

// Single object, zero-CAS session, or 1,000-object native batch:
bool ok = rule.EvaluateBoolean(order);
int matching = rule.CountMatches(orders); // ~14.18 ns/object, 0 B alloc (faster than hand-written C#)
```

- **Auto-properties without reflection**: Bind auto-property backing fields with C# `[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Prop>k__BackingField")]`.
- **Zero-allocation ASCII case folding**: Expressions like `startsWith(toLower(email), 'vip')` inspect UTF-16 characters directly inside the `string` object on the GC heap with zero string allocations, automatically bailing out to `CalcOperations` for exact Unicode semantics when any character `>= 128` is encountered.
- **Null-safe nested graphs**: Traversing `customer.address.country ?? 'US'` or testing `isNull(customer)` / `customer != null` handles null intermediate objects safely without `NullReferenceException`.

## Phase 3: Polymorphic GDV & Tiered Inline Caches

Use `MathModelSchema.ForPolymorphic<TBase>()` and `.Variant<TConcrete>(...)` to evaluate a single expression over heterogeneous interfaces or class hierarchies via MicroJit's **Guarded Devirtualization (GDV)** (`ProfileTypeToken` + `GuardTypeToken`) and PGO tiered inline caches (`Monomorphic → Bimorphic → Megamorphic` with bounded miss-triggered deoptimization):

```csharp
var polySchema = MathModelSchema.ForPolymorphic<IPricedLine>()
    .Variant(MathModelSchema.ForClass<StandardLine>()
        .Field("unitPrice", (StandardLine l) => ref l.UnitPrice)
        .Field("quantity", (StandardLine l) => ref l.Quantity)
        .Constant("discountRate", 0.0))
    .Variant(MathModelSchema.ForClass<VipLine>()
        .Field("unitPrice", (VipLine l) => ref l.UnitPrice)
        .Field("quantity", (VipLine l) => ref l.Quantity)
        .Field("discountRate", (VipLine l) => ref l.DiscountRate));

using var total = MathEngine.Compile("unitPrice * quantity * (1 - discountRate)", polySchema);

double sum = total.Sum(pricedLines);       // ~4.36–5.85 ns/object across Mono/Bi/Mega, 0 B alloc
var profiles = total.GetTypeProfiles();    // Inspect live TypeProfileSnapshot state & counts
long deopts = total.DeoptCount;            // Inspect miss-triggered re-specializations
```

Variant-specific `.Constant(...)` values are constant-folded inside each guarded arm (for example, `1 - 0.0` disappears inside the `StandardLine` arm).

## Phase 4: Embedded Struct-in-Class & GC Write-Barrier String Batches

1. **Zero-copy embedded structs in classes**: Bind an unmanaged struct field inside a managed class with `.StructField(...)` or `.ReadOnlyStructField(...)` (`JitField.ClassStruct`). Subfield expressions like `bounds.width * bounds.height * bounds.depth` compile to direct `ObjLoadF64` loads at `classFieldOffset + structSubfieldOffset` with zero struct copying (**~1.94 ns/object**, faster than a hand-written C# loop).
2. **GC write-barrier object-array writes**: For string-returning expressions, `EvaluateBatchStrings(TModel[] models, string?[] results)` writes managed `string?` references directly into `results` inside a single cooperative-GC native loop using MicroJit `0.4.2`'s `WindowStoreObj` (emitting the CLR card-table write barrier and runtime reference-array covariance check).
