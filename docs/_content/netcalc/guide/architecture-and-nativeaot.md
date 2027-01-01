---
title: Architecture & NativeAOT
description: How Parlot.SourceGenerator and MicroJit achieve native speed without Reflection.Emit.
---

## Compilation Pipeline

1. **Source-Generated Parsing (`Parlot.SourceGenerator`)**: Both the full Tier-1 AST parser and the zero-AST direct numeric evaluator are generated at compile time into pure C#. `Parlot` is marked `PrivateAssets="all"` so it is not shipped as a runtime dependency.
2. **Tier-1 Constant Folding**: Pure constant subexpressions (arithmetic, boolean logic, strings, dates, durations, short-circuiting `if`/`coalesce`/`and`/`or`) are folded before code generation.
3. **Three-Path MicroJit Lowering**:
   - **Numeric & Boolean Fast Path**: Pure numeric and boolean expressions lower directly to unboxed `IrType.F64` and branchless `ValI32` MicroJit IR, including native hardware math and libm transcendentals (`Sin`, `Cos`, `Exp`, `Log`, `Pow`, `Atan2`, etc.).
   - **Cooperative-GC Dynamic Tier-1 Path**: Expressions using strings, dates, durations, `null`, or exact 64-bit integers beyond $2^{53}$ compile into pure cooperative-GC `IrType.ObjPtr` machine code operating over an inline-slot `DynamicNativeFrame` with zero managed callbacks, zero allocations, and direct UTF-16 `ObjSliceWindow` string/case-folding comparisons — seamlessly falling back to `CalcOperations` on non-ASCII Unicode case folding, `Int64` overflow, or runtime type errors.
   - **Zero-Reflection Typed Model Path (`MicroJit 0.4.2` Phases 1–4)**: `MathModelSchema` compiles expressions directly against unmanaged structs & spans (`CheckBufWindow` / `WindowLoad*`), live managed classes & nested object graphs (`ObjLoad*`), embedded unmanaged structs in classes (`JitField.ClassStruct`), GC write-barrier `string?[]` batch stores (`WindowStoreObj` with CLR covariance checks), and polymorphic interfaces/base classes via Guarded Devirtualization (`ProfileTypeToken` + `GuardTypeToken`) and PGO tiered inline caches (`Mono → Bi → Mega`).
4. **Adaptive Tiered Native Machine Code (`MicroJit 0.4.2`)**: MicroJit verifies the SSA IR and compiles native x86-64 or ARM64 machine code directly into W^X ref-counted executable memory arenas, with an exact IR interpreter fallback on unsupported targets. By default, NetCalc uses adaptive tiered optimization (`O1 → O2` for numeric/batch/typed-model expressions, `O0 → O2` for dynamic Tier-1 rules), promoting hot expressions in the background to `O2` (GVN/CSE, if-conversion, LICM, inline-cache specialization with bounded miss-triggered deoptimization, global linear-scan register allocation, and lazy SIMD batch upgrades) while supporting static `O0`–`Oz` presets and custom `TieringOptions` via `MathCompileOptions`.

## Why NetCalc Stays Fast in NativeAOT

Traditional .NET expression compilers rely on `System.Reflection.Emit`, `DynamicMethod`, `FastExpressionCompiler`, or `System.Linq.Expressions.Expression.Compile()`. When `PublishAot=true` (`RuntimeFeature.IsDynamicCodeSupported == false`):

- Engines built on `Reflection.Emit` / `DynamicMethod` / `FastExpressionCompiler` (`Flee`, `MathEvaluator.Compile`, default `NCalc.ToLambda`) throw at runtime.
- Engines built on `System.Linq.Expressions.Compile()` (`DynamicExpresso`, `Jace`) silently degrade to the BCL `LightLambda` interpreter (~100× slower, with per-call allocations).

Because **MicroJit** emits native x64/ARM64 machine code directly from pure C# without any CLR JIT or reflection dependency, **NetCalc compiles and executes real native machine code — including direct struct/class/polymorphic GDV accessors and write-barrier object stores — inside NativeAOT**, with `AllowUnsafeBlocks=false` and zero trim/AOT warnings.
