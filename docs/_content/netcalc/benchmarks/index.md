---
title: Benchmarks
description: CoreCLR vs. NativeAOT benchmarks comparing NetCalc (MicroJit 0.4.2) against NCalc, MathEvaluator, DynamicExpresso, Jace, and Flee.
---

All benchmarks were executed with `BenchmarkDotNet v0.16.0-preview.2` (`ShortRun`: 3 warmup, 8 iterations) on Linux Ubuntu 24.04 x64 (`Intel Xeon CPU 2.30GHz`, `x86-64-v3`, `.NET SDK 11.0.101`, `.NET 10.0.16`, `MicroJit 0.4.2`) across `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`PublishAot=true`, `IsDynamicCodeSupported=False`), comparing against `NCalc` (`NCalcSync 7.7.0` + `NCalc.LambdaCompilation 7.7.0`), `MathEvaluator 4.0.1`, `DynamicExpresso.Core 2.19.6`, `Jace 1.0.0`, and `Flee 2.0.0`.

## 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| MathEvaluator (Interpreted) | 1.99 µs | 952 B | 2.25 µs | 952 B |
| **NetCalc** | **2.04 µs** | **384 B** | **2.98 µs** | **384 B** |
| NCalc (Interpreted) | 14.27 µs | 2,000 B | 16.30 µs | 2,000 B |
| Jace (Interpreted) | 32.33 µs | 23.10 KB | 545.83 µs | 235.86 KB |
| DynamicExpresso | 435.67 µs | 197.52 KB | 188.81 µs | 75.30 KB |
| Flee | 6,266.86 µs¹ | 553.99 KB | Not supported² | — |

> ¹ Measured on the polynomial cold-compile benchmark (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), where `NetCalc` cold compile + evaluate takes **14.53 µs** (`6.98 KB`, with lazy SIMD batch codegen and `O1 → O2` adaptive tiering, vs. `NCalc.ToLambda` 148.26 µs, `MathEvaluator.Compile` 151.69 µs, `DynamicExpresso` 346.86 µs, `Jace` 1,834.57 µs, `Flee` 6,266.86 µs).
> ² Throws `NotSupportedException` under NativeAOT (`GenericVariable<double>` missing native code/metadata).

## 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| NCalc (ToLambda) | 3.56 ns | 0 B | Not supported⁵ | — |
| DynamicExpresso (Compiled) | 3.60 ns | 0 B | 381.08 ns³ | 440 B |
| MathEvaluator (Compiled) | 4.07 ns | 0 B | Not supported⁴ | — |
| **NetCalc** | **4.48 ns** | **0 B** | **6.37 ns** | **0 B** |
| Flee (Compiled) | 128.05 ns | 0 B | Not supported² | — |
| Jace (Compiled) | 447.76 ns | 624 B | 1,369.03 ns³ | 1,216 B |
| Jace (Interpreted) | 493.04 ns | 584 B | 581.80 ns | 584 B |
| NCalc (Interpreted) | 848.49 ns | 224 B | 814.36 ns | 224 B |
| MathEvaluator (Interpreted) | 1,653.62 ns | 896 B | 1,773.88 ns | 840 B |

> ³ `System.Linq.Expressions.Expression.Compile()` silently degrades to the `LightLambda` interpreter under NativeAOT (~100× slowdown with per-call allocations).
> ⁴ Throws `MathExpressionException` (*"Dynamic compilation is not supported in this runtime (e.g. NativeAOT)"*).
> ⁵ `NCalc.LambdaCompilation` marks `<IsAotCompatible>false</IsAotCompatible>` and defaults to `FastExpressionCompiler` (`DynamicMethod`). Enabling `AppContext.SetSwitch("NCalc.UseSystemLinqCompiler", true)` and rooting context getters falls back to `LightLambda` interpretation.

## 3. Batch Evaluation

1,000 rows per call (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row. `NetCalc (Batch)` dispatches columnar spans directly to MicroJit `0.4.2`'s lazily compiled, auto-vectorized 256-bit AVX2 `4×F64` SIMD kernel; `NetCalc (BatchRows)` uses row-major `EvaluateBatchRows`.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc (Batch)** | **1.07 ns** | **0 B** | **1.10 ns** | **0 B** |
| MathEvaluator (Compiled) | 2.73 ns | 0 B | Not supported⁴ | — |
| DynamicExpresso (Compiled) | 3.05 ns | 0 B | 623.64 ns³ | 440 B |
| NCalc (ToLambda) | 3.16 ns | 0 B | Not supported⁵ | — |
| **NetCalc (BatchRows)** | **5.28 ns** | **0 B** | **4.46 ns** | **0 B** |
| Flee (Compiled) | 232.61 ns | 72 B | Not supported² | — |
| Jace (Compiled) | 439.74 ns | 624 B | 1,374.13 ns³ | 1,216 B |
| Jace (Interpreted) | 481.38 ns | 584 B | 610.02 ns | 584 B |
| NCalc (Interpreted) | 929.68 ns | 296 B | 898.03 ns | 296 B |
| MathEvaluator (Interpreted) | 1,528.07 ns | 840 B | 1,712.86 ns | 840 B |

## 4. Additional Formulas & Tier-1 Workloads (CoreCLR)

| Workload | NetCalc | Allocated | Reference Competitors |
| --- | ---: | ---: | --- |
| **Batch `MathFormula`** (`(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))`) | **2.37 ns/row** | **0 B** | `NetCalc (BatchRows)` 5.47 ns · `DynamicExpresso` 5.70 ns · `NCalc.ToLambda` 7.04 ns · `MathEvaluator` 29.48 ns (40 B) · `Flee` 270.14 ns (72 B) |
| **Scalar `MathFormula`** | **10.27 ns** | **0 B** | `DynamicExpresso` 4.00 ns · `NCalc.ToLambda` 5.22 ns · `MathEvaluator` 31.60 ns (40 B) · `Flee` 157.30 ns · `Jace` 795.13 ns · `NCalc (Interpreted)` 963.13 ns |
| **Scalar `Transcendental`** (`sin(x) * cos(y) + sqrt(abs(z))`) | **36.90 ns** | **0 B** | `NCalc.ToLambda` 25.19 ns · `DynamicExpresso` 25.36 ns · `MathEvaluator` 39.32 ns · `Flee` 125.42 ns · `NCalc (Interpreted)` 780.39 ns · `Jace` 793.50 ns |
| **Boolean Algebra** (`!isCancelled and (x > 100 and y < 50 or z >= 10)`) | **8.67 ns** | **0 B** | `MathEvaluator` 3.29 ns · `DynamicExpresso` 3.61 ns · `NCalc.ToLambda` 5.54 ns · `Flee` 74.68 ns · `NCalc (Interpreted)` 395.29 ns (56 B) |
| **Tier-1 Business Rule** (bool + string + date + duration + `??`) | **45.75 ns** | **0 B** | `DynamicExpresso` 84.19 ns (64 B) · `Flee` 352.90 ns (64 B) · `NCalc (Interpreted)` 1,069.90 ns (648 B) |
| **Custom Operation** (`double custom(double, double)`) | **164.99 ns** | **0 B** | `DynamicExpresso` 10.54 ns · `MathEvaluator` 26.22 ns (40 B) · `Jace` 428.75 ns (624 B) · `NCalc (Interpreted)` 484.42 ns (416 B) |
| **Cold Compile + First Eval** (Polynomial) | **14.53 µs** | **6.98 KB** | `NCalc.ToLambda` 148.26 µs (3.40 KB) · `MathEvaluator` 151.69 µs (7.59 KB) · `DynamicExpresso` 346.86 µs (156.20 KB) · `Jace` 1,834.57 µs · `Flee` 6,266.86 µs |
| **Cold Compile + First Eval** (Tier-1 Rule) | **145.96 µs** | **40.09 KB** | `NCalc (Interpreted)` 17.88 µs (3.25 KB) · `DynamicExpresso` 830.89 µs (78.91 KB) · `Flee` 2,069.28 µs (642.44 KB) |

## 5. Adaptive Tiered Optimization (`MicroJit 0.4.2`)

`NetCalc` defaults to adaptive tiered compilation (`O1 → O2` for pure numeric/boolean/typed-model expressions, `O0 → O2` for dynamic Tier-1 rules), compiling fast initial native code and promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion, inline-cache specialization, and global linear-scan register allocation). Explicit static presets (`O0`–`Oz`) and zero-JIT-startup `Interpreter → O2` tiering are also configurable via `MathCompileOptions`.

### Steady-State Batch Throughput (1,000 rows, per row, 0 B alloc)

| Policy | `DiscountIf` (`if(x > 10, x * y * 0.85, x * y) + z * 0.1`) | `Polynomial` | `SixVarLoop` (6-var row loop) |
| --- | ---: | ---: | ---: |
| `Static O1` | 5.28 ns | 1.22 ns | 5.38 ns |
| **`Static O2`** | **1.11 ns** (4.8×) | **1.20 ns** | **4.88 ns** (1.10×) |
| **`Tiered (O1 → O2)`** *(default numeric)* | **0.99 ns** (5.3×) | **1.06 ns** | **4.85 ns** (1.11×) |
| **`Tiered (O0 → O2)`** | **1.18 ns** (4.5×) | **1.07 ns** | **4.98 ns** (1.08×) |
| **`Tiered (Interpreter → O2)`** | **1.08 ns** (4.9×) | **1.12 ns** | **4.86 ns** (1.11×) |
| **`Static O3`** | **0.99 ns** (5.4×) | **1.08 ns** | **4.81 ns** (1.12×) |

On `DiscountIf`, `O2` if-conversion turns the conditional branch into branchless selection, unlocking MicroJit's 256-bit AVX2 `4×F64` SIMD batch kernel (**4.5–5.4× faster** than `O1`).

### Cold Compile + First Evaluation Across Optimization Policies

| Policy | `Polynomial` | `PricingCse` (`if` + shared subexpressions) | `Tier1Rule` |
| --- | ---: | ---: | ---: |
| **`Tiered (Interpreter → O2)`** | **9.22 µs** (5.66 KB) | **14.62 µs** (8.22 KB) | **57.48 µs** (39.52 KB) |
| `Static O1` | 13.49 µs (5.49 KB) | 19.86 µs (8.08 KB) | 201.21 µs (35.34 KB) |
| `Tiered (O1 → O2)` *(default numeric)* | 13.91 µs (6.77 KB) | 21.01 µs (9.45 KB) | 205.78 µs (36.74 KB) |
| `Static O0` | 19.20 µs (4.45 KB) | 30.54 µs (7.42 KB) | 151.35 µs (38.35 KB) |
| `Tiered (O0 → O2)` *(default Tier-1)* | 21.74 µs (6.19 KB) | 32.02 µs (9.16 KB) | 156.04 µs (40.09 KB) |
| `Static O2` | 17.21 µs (5.62 KB) | 27.45 µs (8.20 KB) | 314.09 µs (44.06 KB) |
| `Static O3` | 21.47 µs (7.79 KB) | 27.58 µs (8.20 KB) | 315.98 µs (44.06 KB) |

## 6. MicroJit `0.4.2` Interoperability & Cooperative Tier-1 Benchmarks

Side-by-side comparison of `MicroJit 0.4.1` vs. `MicroJit 0.4.2` cooperative-GC `ObjPtr` execution and Phases 1–4 typed model compilation on the same host (`Intel Xeon CPU 2.30GHz`, `x86-64-v3`, `.NET 10.0.16`).

### Before (`0.4.1`) vs. After (`0.4.2`) — Existing Workloads

| Benchmark | `MicroJit 0.4.1` | `MicroJit 0.4.2` | Speedup | Reference Competitors |
| --- | ---: | ---: | ---: | --- |
| **Tier-1 Business Rule** (`BoundExpressionEvaluator`) | 873.40 ns (152 B) | **45.75 ns (0 B)** | **19.1×** | `DynamicExpresso` 84.19 ns (64 B) · `Flee` 352.90 ns (64 B) · `NCalc` 1,069.90 ns (648 B) |
| **`BatchEvaluation` `MathFormula`** (`EvaluateBatchRows`) | 8.60 ns (0 B) | **5.47 ns (0 B)** | **1.57×** | `DynamicExpresso` 5.70 ns · `NCalc.ToLambda` 7.04 ns · `MathEvaluator` 29.48 ns (40 B) |
| **`BatchEvaluation` `MathFormula`** (`EvaluateBatch` SoA) | 2.44 ns (0 B) | **2.37 ns (0 B)** | **1.03×** | Rank #1 (0 B) |
| **Cold Compile + First Eval** (Tier-1 Cooperative Rule) | 62.03 µs (28.13 KB) | **145.96 µs (40.09 KB)** | — | `DynamicExpresso` 830.89 µs (78.91 KB, **5.7× slower**) · `Flee` 2,069.28 µs (642.44 KB, **14.2× slower**) |

### Phase 1 — Unmanaged Struct & Nested Struct Span Batch (1,000 structs, per struct)

Expression: `unitPrice * quantity * (1 - discount) + dimensions.width * dimensions.height`

| Method | Mean | Allocated | vs. Baseline |
| --- | ---: | ---: | --- |
| `CSharp_DirectLoop` | 2.45 ns | 0 B | Hand-written C# reference |
| **`NetCalc_StructBatch`** (`EvaluateBatch`) | **2.72 ns** | **0 B** | **2.77× faster** than flatten + `BatchRows`, **3.04× faster** than `DynamicExpresso` |
| **`NetCalc_StructSum`** (`Sum`) | **2.81 ns** | **0 B** | **2.68× faster** than flatten + `BatchRows`, **2.94× faster** than `DynamicExpresso` |
| `NetCalc_LegacyFlattenAndBatchRows` | 7.54 ns | 0 B | Pre-`0.4.2` flatten-to-`double[]` + `EvaluateBatchRows` |
| `DynamicExpresso_StructLoop` | 8.28 ns | 0 B | Compiled delegate in C# loop |
| `NetCalc_StructSession` | 28.94 ns | 0 B | Single-struct session per call |

### Phase 2 — Live `.NET` Class Tier-1 Business Rule (1,000 objects, per object)

Expression: `!isCancelled and (tier == 'gold' or tier == 'platinum') and startsWith(toLower(email), 'vip') and (expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')`

| Method | Mean | Allocated | Notes |
| --- | ---: | ---: | --- |
| **`NetCalc_ObjectCountMatches`** | **14.18 ns** | **0 B** | **1.74× faster than hand-written C#** (zero-alloc fused UTF-16 ASCII case folding) |
| **`NetCalc_ObjectBatchBool`** | **19.35 ns** | **0 B** | **1.28× faster than hand-written C#**, **2.38× faster** than `DynamicExpresso` |
| `CSharp_DirectLoop` | 24.71 ns | 18 B | Hand-written C# (`email.ToLowerInvariant()` allocates strings) |
| **`NetCalc_TypedClassSession`** | **27.37 ns** | **0 B** | Zero-CAS single-object session (**1.68× faster** than `DynamicExpresso`) |
| **`NetCalc_TypedClassSingle`** | **40.80 ns** | **0 B** | Thread-safe single-object call |
| `DynamicExpresso_ObjectLoop` | 46.00 ns | 18 B | Compiled `Func<BenchOrderModel, bool>` |
| `Flee_ObjectLoop` | 185.68 ns | 18 B | Compiled Flee context |
| `NetCalc_DynamicBoundLoop` | 227.29 ns | 0 B | Re-binding 5 dynamic variables per object |

### Phase 3 — Polymorphic GDV & Tiered Inline Caches (1,000 `IPricedLine[]`, per object)

Expression: `unitPrice * quantity * (1 - discountRate)` across `StandardLine`, `VipLine`, `PromoLine`, and `BulkLine` (all 0 B allocated).

| Distribution | `NetCalc_GdvSum` | `NetCalc_GdvBatch` | `CSharp_InterfaceVirtualLoop` | `DynamicExpresso_InterfaceLoop` |
| --- | ---: | ---: | ---: | ---: |
| **Monomorphic** (1 type) | **4.36 ns** | 5.41 ns | 3.56 ns | 9.98 ns (**2.29× slower**) |
| **Bimorphic** (2 types) | **4.64 ns** | 6.19 ns | 4.45 ns | 13.40 ns (**2.89× slower**) |
| **Megamorphic** (4 types) | **5.85 ns** | 7.58 ns | 4.77 ns | 12.07 ns (**2.07× slower**) |

### Phase 4 — Embedded Struct-in-Class & GC Write-Barrier String Batch (1,000 objects, per object)

| Method | Mean | Allocated | Notes |
| --- | ---: | ---: | --- |
| **`NetCalc_EmbeddedStructBatch`** (`bounds.width * bounds.height * bounds.depth`) | **1.94 ns** | **0 B** | **1.19× faster than hand-written C#** (`2.31 ns`, 0 B); zero-copy `ClassStruct` loads |
| `CSharp_EmbeddedStructLoop` | 2.31 ns | 0 B | Hand-written C# loop |
| **`NetCalc_WriteBarrierStringBatch`** (`EvaluateBatchStrings`) | **21.91 ns** | **0 B** | Direct `WindowStoreObj` with CLR card-table write barrier + array covariance check |
| `CSharp_StringBatchLoop` / `DynamicExpresso_StringBatchLoop` | 9.05 ns / 9.16 ns | 0 B | CoreCLR RyuJIT loop (`DynamicExpresso` degrades ~100× under NativeAOT) |
