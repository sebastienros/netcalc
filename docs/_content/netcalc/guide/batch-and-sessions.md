---
title: Sessions & Batch Evaluation
description: Choose between Evaluate, MathEvaluationSession, and compiled batch kernels.
---

## Choosing an Execution Mode

| Mode | API | Best For |
|---|---|---|
| **One-shot (uncached)** | `MathEngine.Evaluate(text, ...)` | Unique/ad-hoc expressions evaluated once; zero-AST direct evaluation |
| **Thread-safe cached** | `compiled.Evaluate(x, y, z)` | Concurrent or infrequent calls against a shared cached `CompiledExpression` |
| **Tight scalar loop** | `using var s = compiled.CreateSession(); s.Evaluate(...)` | High-frequency scalar loops (~4.48 ns CoreCLR, ~6.37 ns NativeAOT, 0 B alloc) |
| **Bulk / columnar data** | `compiled.EvaluateBatch(xs, ys, zs, results)` or `EvaluateBatchRows(rows, results)` | Auto-vectorized 256-bit AVX2 / SSE2 / ARM64 NEON SIMD batch kernels (~1.07–1.10 ns/row, 0 B alloc) |
| **Typed structs & spans** | `CompiledStructExpression<T>` (`EvaluateBatch`, `Sum`, `CountMatches`, `CreateSession`) | Direct unmanaged struct/span loops with zero marshaling (~2.72 ns/struct, 0 B alloc) |
| **Typed classes & polymorphic arrays** | `CompiledObjectExpression<T>` (`EvaluateBatch`, `EvaluateBatchBoolean`, `EvaluateBatchStrings`, `Sum`, `CountMatches`, `CreateSession`) | Cooperative-GC object-graph, embedded-struct, GDV polymorphic, and write-barrier string loops (1.94–14.18 ns/object, 0 B alloc) |

## `MathEvaluationSession`

`MathEvaluationSession` is a stack-allocated `ref struct` that acquires MicroJit's ref-counted module lease once and reuses it across calls. Pure numeric/boolean expressions use MicroJit's trap-free `DirectAbiKind.F64` register ABI (`double(double, double, double, double)`), crossing directly into native machine code with zero heap allocation. Typed model expressions provide equivalent stack-allocated `MathStructSession<TStruct>` and `MathObjectSession<TModel>` sessions.

## Batch Kernels

For pure numeric expressions with 1–4 variables, `EvaluateBatch(x, ..., results)`, `EvaluateBatchInPlace(values)`, and `EvaluateBatchRows(rows, results)` automatically dispatch to MicroJit `0.4.2`'s lazily compiled, auto-vectorized 256-bit AVX2 (`4×F64`), SSE2, or ARM64 NEON SIMD batch kernels — including conditional `if(...)` / ternary expressions unlocked after `O2` if-conversion under adaptive tiered compilation (falling back cleanly to a 4×-unrolled `CheckBufWindow` native loop using typed `InvokeWithReadAndWriteSpans<double, double>` when custom delegates or >4 variables are used):

```csharp
using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

double[] xs = [12.5, 2.0];
double[] ys = [4.75, 3.0];
double[] zs = [16.0, 4.0];
double[] results = new double[2];
expr.EvaluateBatch(xs, ys, zs, results);
```

Single-variable in-place mutation (`expr.EvaluateBatchInPlace(values)`) and 1–4 variable SoA overloads (`expr.EvaluateBatch(xs, ys, zs, results)`) are also built in with zero heap allocations. For domain structs, managed classes, and polymorphic object arrays, see [Typed Models & .NET Interop](../typed-models-and-interop/).
