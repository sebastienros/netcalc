using MicroJit.Runtime;

namespace NetCalc;

/// <summary>
/// Options controlling how an expression is compiled by <see cref="MathEngine"/>.
/// </summary>
public sealed class MathCompileOptions
{
    public static MathCompileOptions Default { get; } = new();

    /// <summary>
    /// Execution backend for MicroJit (<see cref="JitBackendKind.Auto"/> selects native x64/ARM64 JIT when available).
    /// </summary>
    public JitBackendKind Backend { get; init; } = JitBackendKind.Auto;

    /// <summary>
    /// Optional custom MicroJit <see cref="CodeArena"/> for grouping native code allocations across cached expressions.
    /// </summary>
    public CodeArena? CodeArena { get; init; }

    /// <summary>
    /// Whether to retain the managed MicroJit IR after native compilation. Defaults to <see langword="false"/>
    /// to minimize heap usage when caching compiled expressions.
    /// </summary>
    public bool RetainIr { get; init; } = false;

    /// <summary>
    /// Enables built-in mathematical constants (<c>pi</c>, <c>e</c>, <c>tau</c>) unless shadowed by explicit
    /// <see cref="ParameterNames"/>, <see cref="Constants"/>, or <see cref="Arguments"/>.
    /// </summary>
    public bool UseBuiltInConstants { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/>, variable and custom function names are matched case-insensitively.
    /// Built-in functions (e.g. <c>sin</c>, <c>startsWith</c>, <c>date</c>) are always case-insensitive.
    /// </summary>
    public bool IgnoreCase { get; init; } = false;

    /// <summary>
    /// Optional explicit ordering of variable parameter names for positional evaluation overloads.
    /// Any additional variables discovered in the expression are appended in order of first appearance.
    /// </summary>
    public IReadOnlyList<string>? ParameterNames { get; init; }

    /// <summary>
    /// Optional compile-time numeric constants baked directly into native code as immediate values.
    /// </summary>
    public IReadOnlyDictionary<string, double>? Constants { get; init; }

    /// <summary>
    /// Optional compile-time typed constants (numbers, booleans, strings, dates, durations, or null)
    /// baked into the compiled expression and participating in constant folding.
    /// </summary>
    public IReadOnlyDictionary<string, CalcValue>? ConstantValues { get; init; }

    /// <summary>
    /// Optional compile-time default arguments (custom function delegates and/or default variable values).
    /// Custom function delegates bound here can be invoked without passing arguments at call time, and can still
    /// be overridden per evaluation via <see cref="MathArguments"/>.
    /// </summary>
    public IReadOnlyDictionary<string, MathArgument>? Arguments { get; init; }

    internal StringComparer Comparer => IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

/// <summary>
/// Metadata describing a custom operation discovered during expression compilation.
/// </summary>
public readonly record struct CustomFunctionDescriptor(string Name, int Arity, int SlotIndex, bool HasDefaultDelegate);
