---
title: Variables & Custom Operations
description: Pass raw values, lazy providers, and custom C# delegates uniformly via MathArgument.
---

## Unified `MathArgument` Model

In NetCalc, variables and custom operations share a single `MathArgument` abstraction. An argument can be:

- A raw value (`double`, `long`, `int`, `bool`, `string`, `DateTime`, `TimeSpan`, `CalcValue`)
- A lazy value provider (`Func<double>` or `Func<CalcValue>`)
- A custom operation delegate (`Func<double, double>`, `Func<double, double, double>`, up to 4 parameters, variadic `Func<double[], double>`, or `Func<CalcValue[], CalcValue>`)

## Compile-Time vs. Runtime Binding

### Compile-Time Bound Operations

Bind delegates once in `MathCompileOptions.Arguments` for direct dispatch without per-call lookup:

```csharp
using var expr = MathEngine.Compile("blend(x, y) + tax", new MathCompileOptions
{
    ParameterNames = ["x", "y"],
    Constants = new Dictionary<string, double> { ["tax"] = 1.25 },
    Arguments = new MathArguments
    {
        ["blend"] = new Func<double, double, double>((a, b) => a * 0.7 + b * 0.3),
    },
});

double total = expr.Evaluate(100.0, 50.0);
```

### Runtime-Supplied Operations

Leave custom operations unbound at compile time and supply them per call or per session:

```csharp
using var expr = MathEngine.Compile("custom(x, y)", "x", "y");

using var session = expr.CreateSession(new MathArguments
{
    ["custom"] = new Func<double, double, double>((a, b) => a * b + 1.5),
});

double res = session.Evaluate(12.5, 4.75);
```

### Reusable Dynamic Evaluator

For repeated evaluation of expressions that use strings, dates, or dynamic `CalcValue` types, use `CreateBoundEvaluator()` to update variable slots without dictionary lookups:

```csharp
var evaluator = expr.CreateBoundEvaluator()
    .Set("tier", "gold")
    .Set("email", "VIP.Alice@example.com");

bool match = evaluator.EvaluateBoolean();
```
