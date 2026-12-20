---
title: Benchmarks
description: CoreCLR vs. NativeAOT benchmarks comparing NetCalc against NCalc, MathEvaluator, DynamicExpresso, Jace, and Flee.
---

All benchmarks were executed with `BenchmarkDotNet v0.16.0-preview.2` on Linux Ubuntu 24.04 x64 (`Intel Xeon 2.30GHz`, `x86-64-v3`) across `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`IsDynamicCodeSupported=False`).

## 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc** | **1.97 µs** | **384 B** | **3.21 µs** | **384 B** |
| MathEvaluator (Interpreted) | 2.15 µs | 952 B | 2.27 µs | 952 B |
| NCalc (Interpreted) | 13.76 µs | 2.00 KB | 15.33 µs | 2.00 KB |
| Jace (Interpreted) | 30.95 µs | 23.10 KB | 561.81 µs | 235.85 KB |
| DynamicExpresso | 465.81 µs | 197.53 KB | 168.58 µs | 75.31 KB |
| Flee | 7,141.49 µs | 553.99 KB | Not supported | — |

## 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc** | **5.14 ns** | **0 B** | **6.13 ns** | **0 B** |
| DynamicExpresso (Compiled) | 3.54 ns | 0 B | 481.62 ns | 440 B |
| MathEvaluator (Compiled) | 3.70 ns | 0 B | Not supported | — |
| NCalc (ToLambda) | 5.33 ns | 0 B | Not supported | — |
| Flee (Compiled) | 129.47 ns | 0 B | Not supported | — |
| Jace (Compiled) | 427.92 ns | 624 B | 1,369.90 ns | 1,216 B |
| Jace (Interpreted) | 484.14 ns | 584 B | 610.13 ns | 584 B |
| NCalc (Interpreted) | 859.87 ns | 224 B | 784.44 ns | 224 B |
| MathEvaluator (Interpreted) | 1,550.40 ns | 840 B | 1,696.84 ns | 840 B |

## 3. Batch Evaluation

1,000 rows per call (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
| --- | ---: | ---: | ---: | ---: |
| **NetCalc (BatchRows)** | **12.64 ns** | **0 B** | **12.53 ns** | **0 B** |
| MathEvaluator (Compiled) | 2.76 ns | 0 B | Not supported | — |
| NCalc (ToLambda) | 2.94 ns | 0 B | Not supported | — |
| DynamicExpresso (Compiled) | 3.09 ns | 0 B | 427.26 ns | 440 B |
| Flee (Compiled) | 222.14 ns | 72 B | Not supported | — |
| Jace (Compiled) | 428.17 ns | 624 B | 1,490.48 ns | 1,216 B |
| Jace (Interpreted) | 499.01 ns | 584 B | 587.35 ns | 584 B |
| NCalc (Interpreted) | 985.01 ns | 296 B | 907.47 ns | 296 B |
| MathEvaluator (Interpreted) | 1,612.85 ns | 840 B | 1,763.17 ns | 840 B |

## Additional Formulas & Cold Compile (CoreCLR)

- **MathFormula** (`(x * y + sqrt(z)) / (max(x, 1.0) + floor(y))`): `NetCalc` **5.81 ns** (0 B) vs. `NCalc.ToLambda` **5.28 ns**, `MathEvaluator` **35.27 ns** (40 B), `Flee` **159.30 ns**.
- **Transcendental** (`sin(x) * cos(y) + sqrt(abs(z))`): `NetCalc` **26.61 ns** (0 B) vs. `DynamicExpresso` **25.35 ns**, `NCalc.ToLambda` **25.40 ns**, `MathEvaluator` **38.54 ns**, `Flee` **117.63 ns**.
- **Boolean Algebra** (`!isCancelled and (x > 100 and y < 50 or z >= 10)`): `NetCalc` **8.20 ns** (0 B) vs. `Flee` **71.81 ns**, `NCalc (Interpreted)` **411.42 ns**.
- **Cold Compile + First Eval** (Polynomial): `NetCalc` **9.18 µs** (7.87 KB) vs. `NCalc.ToLambda` **176.29 µs**, `MathEvaluator` **185.93 µs**, `DynamicExpresso` **374.10 µs**, `Jace` **2,113.52 µs**, `Flee` **7,141.49 µs**.
