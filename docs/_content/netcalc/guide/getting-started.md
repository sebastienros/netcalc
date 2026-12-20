---
title: Getting Started
description: Install NetCalc and evaluate expressions in one-shot, cached session, or batch mode.
---

## Installation

```shell
dotnet add package NetCalc
```

NetCalc targets `.NET 10` and `.NET 11`, compiles with `AllowUnsafeBlocks=false`, and is 100% trim- and NativeAOT-compatible (`IsAotCompatible=true`).

## One-Shot Evaluation (Uncached)

For dynamic expressions evaluated once, call `MathEngine.Evaluate` directly. Numeric expressions take a zero-AST, source-generated direct evaluator path without allocating an AST or compiling native code:

```csharp
using NetCalc;

double value = MathEngine.Evaluate(
    "(a * b + c) / (a - b) * 2.5",
    ("a", 5.0), ("b", 10.0), ("c", 60.5));
```

## Compiled & Cached Evaluation

When an expression is evaluated repeatedly, compile it once into a thread-safe, cacheable `CompiledExpression` and dispose it when evicted from your cache to release native executable memory:

```csharp
using NetCalc;

using var expr = MathEngine.Compile("x * x * 3.5 + y * 2.25 - z * 0.5 + 1.0", "x", "y", "z");

// Thread-safe single call
double single = expr.Evaluate(12.5, 4.75, 16.0);

// Tight scalar loop (amortizes module lease acquisition)
using var session = expr.CreateSession();
double sum = 0;
for (int i = 0; i < 10_000; i++)
{
    sum += session.Evaluate(i * 0.1, 4.75, 16.0);
}
```

## Typed Tier-1 Results

Expressions can return numbers, exact 64-bit integers, booleans, strings, dates, durations, or `null`:

```csharp
using var rule = MathEngine.Compile("age >= 18 and startsWith(toLower(country), 'us')");
bool ok = rule.EvaluateBoolean(("age", 25), ("country", "US-West"));
```
