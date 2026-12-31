---
title: Architecture & NativeAOT
description: How Parlot.SourceGenerator and MicroJit achieve native speed without Reflection.Emit.
---

## Compilation Pipeline

1. **Source-Generated Parsing (`Parlot.SourceGenerator`)**: Both the full Tier-1 AST parser and the zero-AST direct numeric evaluator are generated at compile time into pure C#. `Parlot` is marked `PrivateAssets="all"` so it is not shipped as a runtime dependency.
2. **Tier-1 Constant Folding**: Pure constant subexpressions (arithmetic, boolean logic, strings, dates, durations, short-circuiting `if`/`coalesce`/`and`/`or`) are folded before code generation.
3. **Dual-Path MicroJit Lowering**:
   - **Numeric & Boolean Fast Path**: Pure numeric and boolean expressions lower directly to unboxed `IrType.F64` and branchless `ValI32` MicroJit IR, including native hardware math and libm transcendentals (`Sin`, `Cos`, `Exp`, `Log`, `Pow`, `Atan2`, etc.).
   - **Dynamic Tier-1 Path**: Expressions using strings, dates, durations, `null`, or exact 64-bit integers beyond $2^{53}$ lower to MicroJit IR operating over a compact 16-byte `CalcValue` slot table, with lazy fallback when runtime arguments introduce dynamic types.
4. **Adaptive Tiered Native Machine Code (`MicroJit 0.4.0`)**: MicroJit verifies the SSA IR and compiles native x86-64 or ARM64 machine code directly into W^X ref-counted executable memory arenas, with an exact IR interpreter fallback on unsupported targets. By default, NetCalc uses adaptive tiered optimization (`O1 → O2` for numeric/batch expressions, `O0 → O2` for dynamic Tier-1 rules), promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion, LICM, global linear-scan register allocation, and lazy SIMD batch upgrades) while supporting static `O0`–`Oz` presets and custom `TieringOptions` via `MathCompileOptions`.

## Why NetCalc Stays Fast in NativeAOT

Traditional .NET expression compilers rely on `System.Reflection.Emit`, `DynamicMethod`, `FastExpressionCompiler`, or `System.Linq.Expressions.Expression.Compile()`. When `PublishAot=true` (`RuntimeFeature.IsDynamicCodeSupported == false`):

- Engines built on `Reflection.Emit` / `DynamicMethod` / `FastExpressionCompiler` (`Flee`, `MathEvaluator.Compile`, default `NCalc.ToLambda`) throw at runtime.
- Engines built on `System.Linq.Expressions.Compile()` (`DynamicExpresso`, `Jace`) silently degrade to the BCL `LightLambda` interpreter (~100× slower, with per-call allocations).

Because **MicroJit** emits native x64/ARM64 machine code directly from pure C# without any CLR JIT or reflection dependency, **NetCalc compiles and executes real native machine code inside NativeAOT**—with `AllowUnsafeBlocks=false` and zero trim/AOT warnings.
