---
title: Benchmarks
description: CoreCLR vs. NativeAOT benchmarks comparing NetCalc (MicroJit 0.4.1) against NCalc, MathEvaluator, DynamicExpresso, Jace, and Flee.
---

All benchmarks were executed with `BenchmarkDotNet v0.16.0-preview.2` on Linux Ubuntu 24.04 x64 (`Intel Xeon Platinum 8581C 2.10GHz`, `x86-64-v4`, `.NET SDK 11.0.101`, `.NET 10.0.16`, `MicroJit 0.4.1`) across `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`PublishAot=true`, `IsDynamicCodeSupported=False`), comparing against `NCalc` (`NCalcSync 7.7.0` + `NCalc.LambdaCompilation 7.7.0`), `MathEvaluator 4.0.1`, `DynamicExpresso.Core 2.19.6`, `Jace 1.0.0`, and `Flee 2.0.0`.

## 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc** | **0.80 µs** | **384 B** | **1.30 µs** | **384 B** |
| MathEvaluator (Interpreted) | 0.85 µs | 952 B | 1.21 µs | 952 B |
| NCalc (Interpreted) | 4.31 µs | 2,000 B | 4.80 µs | 2,000 B |
| Jace (Interpreted) | 15.86 µs | 23.09 KB | 259.90 µs | 235.81 KB |
| DynamicExpresso | 187.08 µs | 197.37 KB | 85.56 µs | 75.28 KB |
| Flee | 3,916.45 µs¹ | 553.89 KB | Not supported² | — |

> ¹ Measured on the polynomial cold-compile benchmark (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), where `NetCalc` cold compile + evaluate takes **6.57 µs** (`6.65 KB`, with lazy SIMD batch codegen and `O1 → O2` adaptive tiering, vs. `MathEvaluator.Compile` 57.16 µs, `NCalc.ToLambda` 64.71 µs, `DynamicExpresso` 163.33 µs, `Jace` 1,286.01 µs, `Flee` 3,916.45 µs).
> ² Throws `NotSupportedException` under NativeAOT (`GenericVariable<double>` missing native code/metadata).

## 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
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

## 3. Batch Evaluation

1,000 rows per call (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row. `NetCalc (Batch)` dispatches columnar spans directly to MicroJit `0.4.1`'s lazily compiled, auto-vectorized 256-bit AVX2 `4×F64` SIMD kernel; `NetCalc (BatchRows)` uses row-major `EvaluateBatchRows`.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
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

## 4. Additional Formulas & Tier-1 Workloads (CoreCLR)

| Workload | NetCalc | Allocated | Reference Competitors |
| --- | ---: | ---: | --- |
| **Batch `MathFormula`** (`(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))`) | **1.50 ns/row** | **0 B** | `DynamicExpresso` 3.09 ns · `NCalc.ToLambda` 5.53 ns · `MathEvaluator` 18.75 ns (40 B) · `Flee` 137.63 ns (72 B) |
| **Scalar `MathFormula`** | **2.56 ns** | **0 B** | `DynamicExpresso` 2.54 ns · `NCalc.ToLambda` 4.13 ns · `MathEvaluator` 20.92 ns (40 B) · `Flee` 80.51 ns · `Jace` 391.56 ns · `NCalc (Interpreted)` 435.64 ns |
| **Scalar `Transcendental`** (`sin(x) * cos(y) + sqrt(abs(z))`) | **11.37 ns** | **0 B** | `DynamicExpresso` 11.25 ns · `NCalc.ToLambda` 12.86 ns · `MathEvaluator` 22.44 ns · `Flee` 57.26 ns · `NCalc (Interpreted)` 345.31 ns · `Jace` 427.76 ns |
| **Boolean Algebra** (`!isCancelled and (x > 100 and y < 50 or z >= 10)`) | **5.01 ns** | **0 B** | `DynamicExpresso` 1.56 ns · `MathEvaluator` 1.88 ns · `NCalc.ToLambda` 2.56 ns · `Flee` 34.53 ns · `NCalc (Interpreted)` 199.74 ns (56 B) |
| **Tier-1 Business Rule** (bool + string + date + duration + `??`) | **406.96 ns** | **152 B** | `DynamicExpresso` 34.22 ns (64 B) · `Flee` 98.67 ns (64 B) · `NCalc (Interpreted)` 452.09 ns (648 B) |
| **Custom Operation** (`double custom(double, double)`) | **72.30 ns** | **0 B** | `DynamicExpresso` 6.15 ns · `MathEvaluator` 16.27 ns (40 B) · `Jace` 214.33 ns (624 B) · `NCalc (Interpreted)` 251.72 ns (416 B) |
| **Cold Compile + First Eval** (Polynomial) | **6.57 µs** | **6.65 KB** | `MathEvaluator` 57.16 µs · `NCalc.ToLambda` 64.71 µs · `DynamicExpresso` 163.33 µs · `Jace` 1,286.01 µs · `Flee` 3,916.45 µs |
| **Cold Compile + First Eval** (Tier-1 Rule) | **31.10 µs** | **28.13 KB** | `NCalc (Interpreted)` 5.36 µs (3.25 KB) · `DynamicExpresso` 698.84 µs (78.54 KB) · `Flee` 1,501.29 µs (639.4 KB) |

## 5. Adaptive Tiered Optimization (`MicroJit 0.4.1`)

`NetCalc` defaults to adaptive tiered compilation (`O1 → O2` for pure numeric/boolean expressions, `O0 → O2` for dynamic Tier-1 rules), compiling fast initial native code and promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion, and global linear-scan register allocation). Explicit static presets (`O0`–`Oz`) and zero-JIT-startup `Interpreter → O2` tiering are also configurable via `MathCompileOptions`.

### Steady-State Batch Throughput (1,000 rows, per row, 0 B alloc)

| Policy | `DiscountIf` (`if(x > 10, x * y * 0.85, x * y) + z * 0.1`) | `Polynomial` | `SixVarLoop` (6-var row loop) |
| --- | ---: | ---: | ---: |
| `Static O1` | 3.01 ns | 0.49 ns | 2.32 ns |
| **`Static O2`** | **0.44 ns** (6.9×) | **0.47 ns** | **1.71 ns** (1.35×) |
| **`Tiered (O1 → O2)`** *(default numeric)* | **0.49 ns** (6.1×) | **0.39 ns** | **1.86 ns** (1.25×) |
| **`Tiered (O0 → O2)`** | **0.43 ns** (7.0×) | **0.46 ns** | **1.88 ns** (1.23×) |
| **`Tiered (Interpreter → O2)`** | **0.43 ns** (7.0×) | **0.42 ns** | **1.97 ns** (1.18×) |

On `DiscountIf`, `O2` if-conversion turns the conditional branch into branchless selection, unlocking MicroJit's 256-bit AVX2 `4×F64` SIMD batch kernel (**6.1–7.0× faster** than `O1`).

### Cold Compile + First Evaluation Across Optimization Policies

| Policy | `Polynomial` | `PricingCse` (`if` + shared subexpressions) | `Tier1Rule` |
| --- | ---: | ---: | ---: |
| **`Tiered (Interpreter → O2)`** | **4.26 µs** (5.34 KB) | **6.28 µs** (7.90 KB) | **13.06 µs** (24.61 KB) |
| `Static O1` | 6.11 µs (5.33 KB) | 9.16 µs (7.91 KB) | 34.87 µs (26.99 KB) |
| `Tiered (O1 → O2)` *(default numeric)* | 6.87 µs (6.45 KB) | 9.78 µs (9.13 KB) | 39.51 µs (28.24 KB) |
| `Static O0` | 7.31 µs (4.31 KB) | 13.71 µs (7.29 KB) | 28.19 µs (26.57 KB) |
| `Tiered (O0 → O2)` *(default Tier-1)* | 9.61 µs (5.87 KB) | 15.17 µs (8.84 KB) | 31.82 µs (28.13 KB) |
| `Static O2` | 7.49 µs (5.45 KB) | 12.39 µs (8.04 KB) | 50.12 µs (30.92 KB) |
| `Static O3` | 10.52 µs (7.63 KB) | 12.24 µs (8.04 KB) | 50.91 µs (30.92 KB) |
