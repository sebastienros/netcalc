---
title: Benchmarks
description: CoreCLR vs. NativeAOT benchmarks comparing NetCalc (MicroJit 0.3.0) against NCalc, MathEvaluator, DynamicExpresso, Jace, and Flee.
---

All benchmarks were executed with `BenchmarkDotNet v0.16.0-preview.2` on Linux Ubuntu 24.04 x64 (`Intel Xeon 2.30GHz`, `x86-64-v3`, `.NET SDK 11.0.101`, `MicroJit 0.3.0`) across `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`PublishAot=true`, `IsDynamicCodeSupported=False`), comparing against `NCalc` (`NCalcSync 7.7.0` + `NCalc.LambdaCompilation 7.7.0`), `MathEvaluator 4.0.1`, `DynamicExpresso.Core 2.19.6`, `Jace 1.0.0`, and `Flee 2.0.0`.

## 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc** | **2.03 µs** | **384 B** | **3.13 µs** | **384 B** |
| MathEvaluator (Interpreted) | 2.15 µs | 952 B | 2.27 µs | 952 B |
| NCalc (Interpreted) | 13.76 µs | 2.00 KB | 15.33 µs | 2.00 KB |
| Jace (Interpreted) | 30.95 µs | 23.10 KB | 561.81 µs | 235.85 KB |
| DynamicExpresso | 465.81 µs | 197.53 KB | 168.58 µs | 75.31 KB |
| Flee | 7,141.49 µs¹ | 553.99 KB | Not supported² | — |

> ¹ Measured on the polynomial cold-compile benchmark (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), where `NetCalc` cold compile + evaluate takes **27.15 µs** (including eager AVX2 SIMD batch kernel codegen, vs. `NCalc.ToLambda` 176.29 µs, `MathEvaluator.Compile` 185.93 µs, `DynamicExpresso` 374.10 µs, `Jace` 2,113.52 µs).
> ² Throws `NotSupportedException` under NativeAOT (`GenericVariable<double>` missing native code/metadata).

## 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc** | **8.01 ns** | **0 B** | **7.90 ns** | **0 B** |
| DynamicExpresso (Compiled) | 3.54 ns | 0 B | 481.62 ns³ | 440 B |
| MathEvaluator (Compiled) | 3.70 ns | 0 B | Not supported⁴ | — |
| NCalc (ToLambda) | 5.33 ns | 0 B | Not supported⁵ | — |
| Flee (Compiled) | 129.47 ns | 0 B | Not supported² | — |
| Jace (Compiled) | 427.92 ns | 624 B | 1,369.90 ns³ | 1,216 B |
| Jace (Interpreted) | 484.14 ns | 584 B | 610.13 ns | 584 B |
| NCalc (Interpreted) | 859.87 ns | 224 B | 784.44 ns | 224 B |
| MathEvaluator (Interpreted) | 1,550.40 ns | 840 B | 1,696.84 ns | 840 B |

> ³ `System.Linq.Expressions.Expression.Compile()` silently degrades to the `LightLambda` interpreter under NativeAOT (~100× slowdown with per-call allocations).
> ⁴ Throws `MathExpressionException` (*"Dynamic compilation is not supported in this runtime (e.g. NativeAOT)"*).
> ⁵ `NCalc.LambdaCompilation` marks `<IsAotCompatible>false</IsAotCompatible>` and defaults to `FastExpressionCompiler` (`DynamicMethod`). Enabling `AppContext.SetSwitch("NCalc.UseSystemLinqCompiler", true)` and rooting context getters falls back to `LightLambda` interpretation.

## 3. Batch Evaluation

1,000 rows per call (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row. `NetCalc (Batch)` dispatches columnar spans directly to MicroJit `0.3.0`'s auto-vectorized 256-bit AVX2 `4×F64` SIMD kernel; `NetCalc (BatchRows)` uses row-major `EvaluateBatchRows`.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc (Batch)** | **1.12 ns** | **0 B** | **1.21 ns** | **0 B** |
| MathEvaluator (Compiled) | 2.76 ns | 0 B | Not supported⁴ | — |
| NCalc (ToLambda) | 2.94 ns | 0 B | Not supported⁵ | — |
| DynamicExpresso (Compiled) | 3.09 ns | 0 B | 427.26 ns³ | 440 B |
| **NetCalc (BatchRows)** | **5.38 ns** | **0 B** | **3.37 ns** | **0 B** |
| Flee (Compiled) | 222.14 ns | 72 B | Not supported² | — |
| Jace (Compiled) | 428.17 ns | 624 B | 1,490.48 ns³ | 1,216 B |
| Jace (Interpreted) | 499.01 ns | 584 B | 587.35 ns | 584 B |
| NCalc (Interpreted) | 985.01 ns | 296 B | 907.47 ns | 296 B |
| MathEvaluator (Interpreted) | 1,612.85 ns | 840 B | 1,763.17 ns | 840 B |

## Additional Formulas & Tier-1 Workloads (CoreCLR)

| Workload | NetCalc | Allocated | Reference Competitors |
| --- | ---: | ---: | --- |
| **Batch `MathFormula`** (`(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))`) | **2.53 ns/row** | **0 B** | `DynamicExpresso` 4.03 ns · `NCalc.ToLambda` 6.93 ns · `MathEvaluator` 36.15 ns (40 B) · `Flee` 264.74 ns |
| **Scalar `MathFormula`** | **11.10 ns** | **0 B** | `MathEvaluator` 35.27 ns (40 B) · `Flee` 159.30 ns · `Jace` 784.43 ns · `NCalc (Interpreted)` 1,009.69 ns |
| **Scalar `Transcendental`** (`sin(x) * cos(y) + sqrt(abs(z))`) | **38.10 ns** | **0 B** | `MathEvaluator` 38.54 ns · `Flee` 117.63 ns · `NCalc (Interpreted)` 767.83 ns · `Jace` 788.51 ns |
| **Boolean Algebra** (`!isCancelled and (x > 100 and y < 50 or z >= 10)`) | **7.47 ns** | **0 B** | `Flee` 71.81 ns · `NCalc (Interpreted)` 411.42 ns (56 B) |
| **Tier-1 Business Rule** (bool + string + date + duration + `??`) | **898.0 ns** | **152 B** | `NCalc (Interpreted)` 1,155.59 ns (648 B) |
| **Cold Compile + First Eval** (Polynomial) | **27.15 µs** | **8.81 KB** | `NCalc.ToLambda` 176.29 µs · `MathEvaluator` 185.93 µs · `DynamicExpresso` 374.10 µs · `Jace` 2,113.52 µs · `Flee` 7,141.49 µs |
