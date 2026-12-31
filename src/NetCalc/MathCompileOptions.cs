using MicroJit.Runtime;

namespace NetCalc;

/// <summary>
/// Options controlling how an expression is compiled by <see cref="MathEngine"/>.
/// </summary>
public sealed class MathCompileOptions
{
    public static MathCompileOptions Default { get; } = new();

    /// <summary>
    /// Default adaptive tiered compilation policy for the unboxed numeric/boolean fast-path and batch loops
    /// (<see cref="ExecutionTier.O1"/> Direct-ABI + lazy SIMD on call #1, promoting asynchronously in the
    /// background to <see cref="OptimizationLevel.O2"/> when hot).
    /// </summary>
    public static TieringOptions DefaultTiering { get; } = TieringOptions.Default with
    {
        InitialTier = ExecutionTier.O1,
    };

    /// <summary>
    /// Default adaptive tiered compilation policy for the dynamic Tier-1 path (<see cref="TieringOptions.Default"/>:
    /// starts at <see cref="ExecutionTier.O0"/> for fast cold compilation and promotes asynchronously in the
    /// background to <see cref="OptimizationLevel.O2"/> when hot).
    /// </summary>
    public static TieringOptions DefaultDynamicTiering { get; } = TieringOptions.Default;

    /// <summary>
    /// Execution backend for MicroJit (<see cref="JitBackendKind.Auto"/> selects native x64/ARM64 JIT when available).
    /// </summary>
    public JitBackendKind Backend { get; init; } = JitBackendKind.Auto;

    /// <summary>
    /// Optional explicit MicroJit optimization profile (<see cref="OptimizationLevel.O0"/> through
    /// <see cref="OptimizationLevel.Oz"/>, or a customized <see cref="OptimizationOptions"/>).
    /// When <see langword="null"/> and <see cref="Tiering"/> is unset, NetCalc uses adaptive tiered optimization
    /// (<see cref="DefaultTiering"/> for numeric/batch expressions and <see cref="DefaultDynamicTiering"/> for
    /// dynamic Tier-1 expressions). Setting an explicit <see cref="Optimization"/> without specifying
    /// <see cref="Tiering"/> compiles statically at that optimization level.
    /// </summary>
    public OptimizationOptions? Optimization { get; init; }

    /// <summary>
    /// Optional per-function adaptive tiered compilation policy.
    /// When <see langword="null"/>, NetCalc enables adaptive tiering unless an explicit static
    /// <see cref="Optimization"/> profile was provided. Set to <see cref="TieringOptions.Disabled"/> to compile
    /// statically at <see cref="Optimization"/> (or <see cref="OptimizationLevel.O1"/> if unset).
    /// </summary>
    public TieringOptions? Tiering { get; init; }

    /// <summary>
    /// Optional custom MicroJit <see cref="CodeArena"/> for grouping native code allocations across cached expressions.
    /// </summary>
    public CodeArena? CodeArena { get; init; }

    /// <summary>
    /// Whether to retain the managed MicroJit IR after native compilation. Defaults to <see langword="false"/>
    /// to minimize heap usage when caching compiled expressions (under tiered compilation, MicroJit automatically
    /// reclaims internal IR once all functions reach their final tier).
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

    internal (OptimizationOptions Optimization, TieringOptions Tiering) ResolveMicroJitOptimization(bool isDynamicPath = false)
    {
        if (Tiering is { } explicitTiering)
        {
            return (Optimization ?? OptimizationOptions.O1, explicitTiering);
        }

        if (Optimization is { } explicitOpt)
        {
            return (explicitOpt, TieringOptions.Disabled);
        }

        return (OptimizationOptions.O1, isDynamicPath ? DefaultDynamicTiering : DefaultTiering);
    }
}

/// <summary>
/// Metadata describing a custom operation discovered during expression compilation.
/// </summary>
public readonly record struct CustomFunctionDescriptor(string Name, int Arity, int SlotIndex, bool HasDefaultDelegate);
