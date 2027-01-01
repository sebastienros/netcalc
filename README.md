# NetCalc

[![Build](https://github.com/sebastienros/netcalc/actions/workflows/build.yml/badge.svg)](https://github.com/sebastienros/netcalc/actions/workflows/build.yml)
[![Docs](https://github.com/sebastienros/netcalc/actions/workflows/docs.yml/badge.svg)](https://sebastienros.github.io/netcalc/)
[![NuGet](https://img.shields.io/nuget/vpre/NetCalc.svg)](https://www.nuget.org/packages/NetCalc)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**NetCalc** is a culture-invariant, NativeAOT-compatible mathematical and business-rule expression evaluator for `.NET 10+` powered by source-generated [Parlot](https://github.com/sebastienros/parlot) parsers and [MicroJit](https://github.com/sebastienros/microjit) `0.4.2` native x64/ARM64 machine code, adaptive tiered optimization (`O0`–`Oz`), lazy/tiered AVX2/SSE2/NEON SIMD batch generation, and zero-reflection `.NET` struct, class, and polymorphic interoperability.

- **Zero runtime Parlot dependency** — both the AST parser and the zero-AST direct evaluator are compile-time source-generated (`PrivateAssets="all"`).
- **Adaptive tiered optimization (`MicroJit 0.4.2`)** — pure numeric/boolean expressions start at `O1` (Direct-ABI + lazy SIMD on call #1) and dynamic Tier-1 rules start at `O0`, automatically promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion unlocking SIMD on conditionals, global linear-scan regalloc); explicit static presets (`O0`–`Oz`) and zero-startup `Interpreter → O2` tiering are also configurable via `MathCompileOptions`.
- **Cooperative-GC `ObjPtr` Tier-1 Engine & Typed .NET Interop (`MicroJit 0.4.2` Phases 1–4)** — untyped Tier-1 business rules compile directly to cooperative-GC native machine code with zero heap allocations (**19.1× faster** than `0.4.1`), and `MathModelSchema` compiles expressions directly against unmanaged structs (`ForStruct<T>`), live managed classes & nested object graphs (`ForClass<T>`), embedded structs in classes (`StructField`), GC write-barrier string batches (`EvaluateBatchStrings`), and polymorphic interfaces/base classes (`ForPolymorphic<TBase>`) with Guarded Devirtualization (GDV) and tiered inline caches.
- **Real native machine code & AVX2 SIMD in NativeAOT** — zero `Reflection.Emit`, zero `DynamicMethod`, `AllowUnsafeBlocks=false`, `IsAotCompatible=true`, and zero trim/AOT warnings.
- **Culture-invariant grammar** — numbers (`.`), ISO-8601 dates, member access (`order.bounds.width`), and operators parse identically regardless of `CultureInfo.CurrentCulture`.
- **Cacheable & disposable** — `CompiledExpression`, `CompiledStructExpression<TStruct>`, and `CompiledObjectExpression<TModel>` are thread-safe, cacheable, and implement `IDisposable` to release native executable arenas deterministically.
- **Full Tier-1 expression types** — exact `Int64`, IEEE-754 `Double`, `Boolean` algebra, `String` functions, `DateTime` & `TimeSpan` durations, `null` / `??`, and unified variable & custom delegate arguments.

Documentation & API Reference: **https://sebastienros.github.io/netcalc/**

---

## Quick Start

```shell
dotnet add package NetCalc
```

### One-Shot (Uncached)

```csharp
using NetCalc;

double value = MathEngine.Evaluate(
    "(a * b + c) / (a - b) * 2.5 - c / (b + 0.75)",
    ("a", 5.0), ("b", 10.0), ("c", 60.5));
```

### Cached Expression + Session

```csharp
using NetCalc;

using var expr = MathEngine.Compile(
    "x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0",
    "x", "y", "z");

using var session = expr.CreateSession();
double result = session.Evaluate(12.5, 4.75, 16.0);
```

### Custom Operations & Tier-1 Business Rules

```csharp
using var custom = MathEngine.Compile("blend(x, y) + tax", new MathCompileOptions
{
    ParameterNames = ["x", "y"],
    Constants = new Dictionary<string, double> { ["tax"] = 1.25 },
    Arguments = new MathArguments
    {
        ["blend"] = new Func<double, double, double>((a, b) => a * 0.7 + b * 0.3),
    },
});
double total = custom.Evaluate(100.0, 50.0);

using var rule = MathEngine.Compile(
    "!isCancelled and (tier == 'gold' or tier == 'platinum') " +
    "and startsWith(toLower(email), 'vip') " +
    "and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')");
bool eligible = rule.EvaluateBoolean(
    ("isCancelled", false),
    ("tier", "gold"),
    ("email", "VIP.Alice@example.com"),
    ("expiresAt", CalcValue.Null),
    ("createdAt", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
```

### Typed Structs, Managed Classes & Polymorphic Models (`MicroJit 0.4.2`)

```csharp
// Compile directly against live .NET objects (zero reflection, zero copies, 0 B alloc)
var orderSchema = MathModelSchema.ForClass<OrderModel>()
    .Field("isCancelled", (OrderModel o) => ref o.IsCancelled)
    .Field("tier", (OrderModel o) => ref o.Tier)
    .Field("email", (OrderModel o) => ref o.Email)
    .Field("createdAt", (OrderModel o) => ref o.CreatedAt)
    .Field("expiresAt", (OrderModel o) => ref o.ExpiresAt)
    .StructField("bounds", (OrderModel o) => ref o.Bounds, dimSchema);

using var rule = MathEngine.Compile(
    "!isCancelled and (tier == 'gold' or tier == 'platinum') " +
    "and startsWith(toLower(email), 'vip') " +
    "and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')",
    orderSchema);

int matching = rule.CountMatches(orders); // 14.18 ns/object, 0 B alloc (1.74× faster than hand-written C#)

// Unmanaged structs & spans (Phase 1): ~2.72 ns/struct, 0 B alloc
using var lineTotal = MathEngine.Compile(
    "unitPrice * quantity * (1 - discount) + bounds.width * bounds.height",
    lineStructSchema);
lineTotal.EvaluateBatch(orderLinesSpan, totalsSpan);

// Polymorphic interfaces with Guarded Devirtualization & tiered inline caches (Phase 3)
var polySchema = MathModelSchema.ForPolymorphic<IPricedLine>()
    .Variant(standardLineSchema)
    .Variant(vipLineSchema);
using var polyTotal = MathEngine.Compile("unitPrice * quantity * (1 - discountRate)", polySchema);
double grandTotal = polyTotal.Sum(pricedLines);
```

### Batch Evaluation (Auto-Vectorized AVX2/SSE2/NEON SIMD)

```csharp
using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

// Columnar SoA (zero-copy 256-bit AVX2 4xF64 SIMD: ~0.42 ns/row on CoreCLR, ~0.45 ns/row on NativeAOT)
double[] xs = [12.5, 2.0];
double[] ys = [4.75, 3.0];
double[] zs = [16.0, 4.0];
double[] results = new double[2];
expr.EvaluateBatch(xs, ys, zs, results);

// Or row-major interleaved inputs:
double[] rows = [12.5, 4.75, 16.0, 2.0, 3.0, 4.0];
expr.EvaluateBatchRows(rows, results);
```

---

## Benchmarks

CoreCLR vs. NativeAOT baseline tables (Sections 1–3) were measured with `BenchmarkDotNet v0.16.0-preview.2` on Linux Ubuntu 24.04 x64 (`Intel Xeon Platinum 8581C 2.10GHz`, `x86-64-v4`, `.NET SDK 11.0.101`, `.NET 10.0.16`), comparing `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`PublishAot=true`, `IsDynamicCodeSupported=False`) against `NCalc` (`NCalcSync 7.7.0` + `NCalc.LambdaCompilation 7.7.0`), `MathEvaluator 4.0.1`, `DynamicExpresso.Core 2.19.6`, `Jace 1.0.0`, and `Flee 2.0.0`. Section 4 compares `MicroJit 0.4.1` vs. `MicroJit 0.4.2` interoperability improvements measured side-by-side on the same Linux Ubuntu 24.04 x64 host (`Intel Xeon 2.30GHz`, `x86-64-v3`, `.NET 10.0.16`).

### 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
| **NetCalc** | **0.80 µs** | **384 B** | **1.30 µs** | **384 B** |
| MathEvaluator (Interpreted) | 0.85 µs | 952 B | 1.21 µs | 952 B |
| NCalc (Interpreted) | 4.31 µs | 2,000 B | 4.80 µs | 2,000 B |
| Jace (Interpreted) | 15.86 µs | 23.09 KB | 259.90 µs | 235.81 KB |
| DynamicExpresso | 187.08 µs | 197.37 KB | 85.56 µs | 75.28 KB |
| Flee | 3,916.45 µs¹ | 553.89 KB | Not supported² | — |

> ¹ Measured on the polynomial cold-compile benchmark (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), where `NetCalc` cold compile + evaluate takes **6.57 µs** (`6.65 KB`, with lazy SIMD batch codegen and `O1 → O2` adaptive tiering, vs. `MathEvaluator.Compile` 57.16 µs, `NCalc.ToLambda` 64.71 µs, `DynamicExpresso` 163.33 µs, `Jace` 1,286.01 µs, `Flee` 3,916.45 µs).
> ² Throws `NotSupportedException` under NativeAOT (`GenericVariable<double>` missing native code/metadata).

### 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
| **NetCalc** | **2.63 ns** | **0 B** | **3.30 ns** | **0 B** |
| MathEvaluator (Compiled) | 2.02 ns | 0 B | Not supported⁴ | — |
| DynamicExpresso (Compiled) | 2.41 ns | 0 B | 217.27 ns³ | 440 B |
| NCalc (ToLambda) | 2.46 ns | 0 B | Not supported⁵ | — |
| Flee (Compiled) | 68.78 ns | 0 B | Not supported² | — |
| Jace (Compiled) | 223.81 ns | 624 B | 664.38 ns³ | 1,216 B |
| Jace (Interpreted) | 266.09 ns | 584 B | 278.76 ns | 584 B |
| NCalc (Interpreted) | 359.11 ns | 224 B | 374.26 ns | 224 B |
| MathEvaluator (Interpreted) | 625.62 ns | 840 B | 911.30 ns | 840 B |

> ³ `System.Linq.Expressions.Expression.Compile()` silently degrades to the `LightLambda` interpreter under NativeAOT (~90–130× slowdown with per-call allocations).
> ⁴ Throws `MathExpressionException` (*"Dynamic compilation is not supported in this runtime (e.g. NativeAOT)"*).
> ⁵ `NCalc.LambdaCompilation` marks `<IsAotCompatible>false</IsAotCompatible>` and defaults to `FastExpressionCompiler` (`DynamicMethod`). Enabling `AppContext.SetSwitch("NCalc.UseSystemLinqCompiler", true)` and rooting context getters falls back to `LightLambda` interpretation.

### 3. Batch Evaluation

1,000 rows per invocation (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row. `NetCalc (Batch)` uses columnar `EvaluateBatch(xs, ys, zs, results)` dispatched to MicroJit `0.4.2`'s lazily compiled, auto-vectorized 256-bit AVX2 `4×F64` kernel; `NetCalc (BatchRows)` uses row-major `EvaluateBatchRows(rows, results)`; other engines evaluate row-by-row in a tight loop.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
| **NetCalc (Batch)** | **0.42 ns** | **0 B** | **0.45 ns** | **0 B** |
| MathEvaluator (Compiled) | 1.49 ns | 0 B | Not supported⁴ | — |
| DynamicExpresso (Compiled) | 1.57 ns | 0 B | 210.15 ns³ | 440 B |
| **NetCalc (BatchRows)** | **1.88 ns** | **0 B** | **1.58 ns** | **0 B** |
| NCalc (ToLambda) | 1.92 ns | 0 B | Not supported⁵ | — |
| Flee (Compiled) | 112.59 ns | 72 B | Not supported² | — |
| Jace (Compiled) | 227.96 ns | 624 B | 607.25 ns³ | 1,216 B |
| Jace (Interpreted) | 270.11 ns | 584 B | 300.65 ns | 584 B |
| NCalc (Interpreted) | 452.92 ns | 296 B | 454.99 ns | 296 B |
| MathEvaluator (Interpreted) | 687.54 ns | 840 B | 817.32 ns | 840 B |

### 4. MicroJit `0.4.2` Interoperability & Tier-1 Business Rule Improvements

Measured on Linux Ubuntu 24.04 x64 (`Intel Xeon 2.30GHz`, `x86-64-v3`, `.NET 10.0.16`, `MicroJit 0.4.1 → 0.4.2`, `BenchmarkDotNet` ShortRun).

| Workload | Before (`0.4.1` / Legacy) | After (`0.4.2`) | Speedup | Reference Competitors |
|---|---:|---:|---:|---|
| **Dynamic Tier-1 Business Rule** (`BoundExpressionEvaluator`) | 873.40 ns (152 B) | **45.75 ns (0 B)** | **19.1×** | `DynamicExpresso` 84.19 ns (64 B) · `Flee` 352.90 ns (64 B) · `NCalc` 1,069.90 ns (648 B) |
| **Phase 2: Live `.NET` Object Rule** (`CountMatches`, 1k objs) | 227.29 ns (re-bind loop) | **14.18 ns (0 B)** | **16.0×** *(61.6× vs `0.4.1`)* | **Hand-written C#** 24.71 ns (18 B) · `DynamicExpresso` 46.00 ns (18 B) · `Flee` 185.68 ns (18 B) |
| **Phase 1: Unmanaged Struct Span** (`EvaluateBatch`, 1k structs) | 7.54 ns (flatten + `BatchRows`) | **2.72 ns (0 B)** | **2.77×** | Hand-written C# 2.45 ns (0 B) · `DynamicExpresso` 8.28 ns (0 B) |
| **Phase 3: Polymorphic GDV** (`Sum`, Mono / Bi / Mega 1k objs) | — | **4.36 / 4.64 / 5.85 ns (0 B)** | — | Hand-written C# virtual 3.56 / 4.45 / 4.77 ns · `DynamicExpresso` 9.98 / 13.40 / 12.07 ns |
| **Phase 4: Embedded Struct-in-Class** (`EvaluateBatch`, 1k objs) | — | **1.94 ns (0 B)** | — | **Hand-written C#** 2.31 ns (0 B) (**1.19× faster than C#**) |
| **Phase 4: GC Write-Barrier String Batch** (`EvaluateBatchStrings`) | — | **21.91 ns (0 B)** | — | Direct `WindowStoreObj` with CLR card-table write barrier + covariance check |
| **Row-Major `MathFormula` Batch** (`EvaluateBatchRows`, typed spans) | 8.60 ns (0 B) | **5.47 ns (0 B)** | **1.57×** | `DynamicExpresso` 5.70 ns · `NCalc.ToLambda` 7.04 ns |

---

## Building & Testing

Requires the `.NET 11` SDK (`global.json`). Tests use `xunit.v3.mtp-v2` on `Microsoft.Testing.Platform`.

```shell
dotnet build NetCalc.slnx -c Release
dotnet test --configuration Release --no-build --solution NetCalc.slnx
```

Run benchmarks:

```shell
dotnet run -c Release --project benchmarks/NetCalc.Benchmarks -- --filter "*SteadyStateEvaluationBenchmarks*"
dotnet run -c Release --project benchmarks/NetCalc.Benchmarks -- --filter "*Interop*"
dotnet run -c Release --project benchmarks/NetCalc.Benchmarks -- --runtimes net10.0 nativeaot10.0 --filter "*NativeAotBatchBenchmarks*"
```

## License

MIT License — Copyright (c) 2026 Sebastien Ros.
