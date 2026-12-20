---
title: Sessions & Batch Evaluation
description: Choose between Evaluate, MathEvaluationSession, and compiled batch kernels.
---

## Choosing an Execution Mode

| Mode | API | Best For |
|---|---|---|
| **One-shot (uncached)** | `MathEngine.Evaluate(text, ...)` | Unique/ad-hoc expressions evaluated once; zero-AST direct evaluation |
| **Thread-safe cached** | `compiled.Evaluate(x, y, z)` | Concurrent or infrequent calls against a shared cached `CompiledExpression` |
| **Tight scalar loop** | `using var s = compiled.CreateSession(); s.Evaluate(...)` | High-frequency scalar loops (~5 ns CoreCLR, ~6 ns NativeAOT, 0 B alloc) |
| **Bulk / columnar data** | `compiled.EvaluateBatchRows(rows, results)` or `EvaluateBatch(xs, ys, zs, results)` | Contiguous arrays/spans evaluated in a single 4×-unrolled native MicroJit loop |

## `MathEvaluationSession`

`MathEvaluationSession` is a stack-allocated `ref struct` that acquires MicroJit's ref-counted module lease once and reuses it across calls. Because MicroJit `0.1.7+` compiles pure numeric/boolean expressions to its trap-free `DirectF64` register ABI (`double(double, double, double, double)`), each `session.Evaluate(...)` call crosses directly into native machine code with zero heap allocation.

## Batch Kernels

For contiguous row-major or structure-of-arrays (SoA) data, `CompiledExpression` lazily compiles a dedicated 4×-unrolled native MicroJit loop with hoisted `CheckBufWindow` bounds checks:

```csharp
using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

double[] rows = [1.0, 2.0, 3.0, 4.0, 5.0, 6.0];
double[] results = new double[2];
expr.EvaluateBatchRows(rows, results);
```

Single-variable in-place mutation (`expr.EvaluateBatchInPlace(values)`) and 1–4 variable SoA overloads (`expr.EvaluateBatch(xs, ys, zs, results)`) are also built in with zero heap allocations.
