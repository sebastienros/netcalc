# NetCalc

[![Build](https://github.com/sebastienros/netcalc/actions/workflows/build.yml/badge.svg)](https://github.com/sebastienros/netcalc/actions/workflows/build.yml)
[![Docs](https://github.com/sebastienros/netcalc/actions/workflows/docs.yml/badge.svg)](https://sebastienros.github.io/netcalc/)
[![NuGet](https://img.shields.io/nuget/vpre/NetCalc.svg)](https://www.nuget.org/packages/NetCalc)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

**NetCalc** is a culture-invariant, NativeAOT-compatible mathematical and business-rule expression evaluator for `.NET 10+` powered by source-generated [Parlot](https://github.com/sebastienros/parlot) parsers and [MicroJit](https://github.com/sebastienros/microjit) `0.4.0` native x64/ARM64 machine code, adaptive tiered optimization (`O0`–`Oz`), and lazy/tiered AVX2/SSE2/NEON SIMD batch generation.

- **Zero runtime Parlot dependency** — both the AST parser and the zero-AST direct evaluator are compile-time source-generated (`PrivateAssets="all"`).
- **Adaptive tiered optimization (`MicroJit 0.4.0`)** — pure numeric/boolean expressions start at `O1` (Direct-ABI + lazy SIMD on call #1) and dynamic Tier-1 rules start at `O0`, automatically promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion unlocking SIMD on conditionals, global linear-scan regalloc); explicit static presets (`O0`–`Oz`) and zero-startup `Interpreter → O2` tiering are also configurable via `MathCompileOptions`.
- **Real native machine code & AVX2 SIMD in NativeAOT** — zero `Reflection.Emit`, zero `DynamicMethod`, `AllowUnsafeBlocks=false`, `IsAotCompatible=true`, and zero trim/AOT warnings.
- **Culture-invariant grammar** — numbers (`.`), ISO-8601 dates, and operators parse identically regardless of `CultureInfo.CurrentCulture`.
- **Cacheable & disposable** — `CompiledExpression` is thread-safe, cacheable, and implements `IDisposable` to release native executable arenas deterministically.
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

### Batch Evaluation (Auto-Vectorized AVX2/SSE2/NEON SIMD)

```csharp
using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

// Columnar SoA (zero-copy 256-bit AVX2 4xF64 SIMD: ~1.1 ns/row on CoreCLR, ~1.2 ns/row on NativeAOT)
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

Measured with `BenchmarkDotNet v0.16.0-preview.2` on Linux Ubuntu 24.04 x64 (`Intel Xeon 2.30GHz`, `x86-64-v3`, `.NET SDK 11.0.101`, `MicroJit 0.3.0`), comparing `.NET 10.0` (CoreCLR RyuJIT) and `NativeAOT 10.0` (`PublishAot=true`, `IsDynamicCodeSupported=False`) against `NCalc` (`NCalcSync 7.7.0` + `NCalc.LambdaCompilation 7.7.0`), `MathEvaluator 4.0.1`, `DynamicExpresso.Core 2.19.6`, `Jace 1.0.0`, and `Flee 2.0.0`.

### 1. Single Usage (Not Cached)

Unique expression per call: `(a * b + c) / (a - b) * 2.5 - c / (b + 0.75) + <unique>` (`a=5, b=10, c=60.5`), no expression caching.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
| **NetCalc** | **2.03 µs** | **384 B** | **3.13 µs** | **384 B** |
| MathEvaluator (Interpreted) | 2.15 µs | 952 B | 2.27 µs | 952 B |
| NCalc (Interpreted) | 13.76 µs | 2.00 KB | 15.33 µs | 2.00 KB |
| Jace (Interpreted) | 30.95 µs | 23.10 KB | 561.81 µs | 235.85 KB |
| DynamicExpresso | 465.81 µs | 197.53 KB | 168.58 µs | 75.31 KB |
| Flee | 7,141.49 µs¹ | 553.99 KB | Not supported² | — |

> ¹ Measured on the polynomial cold-compile benchmark (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), where `NetCalc` cold compile + evaluate takes **27.15 µs** (including eager AVX2 SIMD batch kernel codegen, vs. `NCalc.ToLambda` 176.29 µs, `MathEvaluator.Compile` 185.93 µs, `DynamicExpresso` 374.10 µs, `Jace` 2,113.52 µs).
> ² Throws `NotSupportedException` under NativeAOT (`GenericVariable<double>` missing native code/metadata).

### 2. Cached Usage (Steady-State Scalar)

Compiled/prepared once, evaluated in a tight loop (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`).

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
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

### 3. Batch Evaluation

1,000 rows per invocation (`x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0`), reported per row. `NetCalc (Batch)` uses columnar `EvaluateBatch(xs, ys, zs, results)` dispatched to MicroJit `0.3.0`'s auto-vectorized 256-bit AVX2 `4×F64` kernel; `NetCalc (BatchRows)` uses row-major `EvaluateBatchRows(rows, results)`; other engines evaluate row-by-row in a tight loop.

| Engine | CoreCLR | CoreCLR Alloc | NativeAOT | NativeAOT Alloc |
|---|---:|---:|---:|---:|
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
dotnet run -c Release --project benchmarks/NetCalc.Benchmarks -- --runtimes net10.0 nativeaot10.0 --filter "*NativeAotBatchBenchmarks*"
```

## License

MIT License — Copyright (c) 2026 Sebastien Ros.
