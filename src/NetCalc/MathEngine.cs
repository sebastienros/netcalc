using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using NetCalc.Ast;
using NetCalc.Compilation;
using NetCalc.Parsing;

namespace NetCalc;

/// <summary>
/// Entry point for parsing, compiling, and evaluating Tier-1 expressions with Parlot and MicroJit.
/// </summary>
public static class MathEngine
{
    /// <summary>
    /// Parses a culture-invariant expression into an AST using the source-generated Parlot parser.
    /// </summary>
    public static MathNode Parse(string expression) => MathExpressionParser.Parse(expression);

    /// <summary>
    /// Attempts to parse a culture-invariant expression into an AST.
    /// </summary>
    public static bool TryParse(string expression, [NotNullWhen(true)] out MathNode? ast)
        => MathExpressionParser.TryParse(expression, out ast);

    /// <summary>
    /// Parses and compiles an expression into a reusable, thread-safe, disposable
    /// <see cref="CompiledExpression"/> backed by MicroJit native machine code.
    /// </summary>
    public static CompiledExpression Compile(string expression, MathCompileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var ast = MathExpressionParser.Parse(expression);
        return MathIrCompiler.Compile(expression, ast, options ?? MathCompileOptions.Default);
    }

    /// <summary>
    /// Parses and compiles an expression with an explicit positional variable ordering.
    /// </summary>
    public static CompiledExpression Compile(string expression, params string[] parameterNames)
    {
        return Compile(expression, new MathCompileOptions { ParameterNames = parameterNames });
    }

    /// <summary>
    /// Parses and compiles an expression directly against an unmanaged struct schema
    /// (<see cref="MathStructModelSchema{TStruct}"/>) using MicroJit 0.4.2 Phase 1 direct struct/span accessors.
    /// </summary>
    public static CompiledStructExpression<TStruct> Compile<TStruct>(
        string expression,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions? options = null)
        where TStruct : unmanaged
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(schema);
        var ast = MathExpressionParser.Parse(expression);
        return ModelIrCompiler.CompileStruct(expression, ast, schema, options ?? MathCompileOptions.Default);
    }

    /// <summary>
    /// Parses and compiles an expression directly against a managed class, object-graph, embedded-struct,
    /// or polymorphic interface/base schema (<see cref="MathClassModelSchema{TModel}"/>) using MicroJit 0.4.2
    /// Phases 2–4 cooperative-GC object accessors, guarded devirtualization, and GC write-barrier object stores.
    /// </summary>
    public static CompiledObjectExpression<TModel> Compile<TModel>(
        string expression,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions? options = null)
        where TModel : class
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(schema);
        var ast = MathExpressionParser.Parse(expression);
        return ModelIrCompiler.CompileObject(expression, ast, schema, options ?? MathCompileOptions.Default);
    }

    /// <summary>
    /// One-shot evaluate to <see cref="double"/> using the zero-AST source-generated Parlot direct evaluator,
    /// falling back automatically to the full Tier-1 MicroJit compiler for short-circuiting or dynamic expressions.
    /// </summary>
    public static double Evaluate(string expression, MathCompileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (MathDirectEvaluator.TryEvaluate(expression, DirectEvalContext.FromOptions(options), out double direct))
        {
            return direct;
        }

        using var compiled = Compile(expression, options);
        return compiled.Evaluate();
    }

    /// <summary>
    /// One-shot evaluate to <see cref="double"/> with named arguments using the zero-AST direct evaluator,
    /// falling back automatically to the full Tier-1 compiler when needed.
    /// </summary>
    public static double Evaluate(
        string expression,
        IReadOnlyDictionary<string, MathArgument> arguments,
        MathCompileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(arguments);
        if (options?.Arguments is not { Count: > 0 }
            && MathDirectEvaluator.TryEvaluate(expression, DirectEvalContext.FromDictionary(arguments, options), out double direct))
        {
            return direct;
        }

        using var compiled = Compile(expression, options);
        return compiled.Evaluate(arguments);
    }

    /// <summary>
    /// One-shot evaluate to <see cref="double"/> with inline named arguments using the zero-AST direct evaluator,
    /// falling back automatically to the full Tier-1 compiler when needed.
    /// </summary>
    public static double Evaluate(
        string expression,
        params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        ArgumentNullException.ThrowIfNull(expression);
        if (DirectEvalContext.TryFromInlineSpan(arguments, out var ctx)
            && MathDirectEvaluator.TryEvaluate(expression, ctx, out double direct))
        {
            return direct;
        }

        using var compiled = Compile(expression);
        return compiled.Evaluate(arguments);
    }

    /// <summary>One-shot parse, compile, evaluate to <see cref="CalcValue"/>, and dispose.</summary>
    public static CalcValue EvaluateValue(string expression, MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateValue();
    }

    /// <summary>One-shot parse, compile, evaluate to <see cref="CalcValue"/> with named arguments, and dispose.</summary>
    public static CalcValue EvaluateValue(
        string expression,
        IReadOnlyDictionary<string, MathArgument> arguments,
        MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateValue(arguments);
    }

    /// <summary>One-shot parse, compile, evaluate to <see cref="CalcValue"/> with inline named arguments, and dispose.</summary>
    public static CalcValue EvaluateValue(
        string expression,
        params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        using var compiled = Compile(expression);
        return compiled.EvaluateValue(arguments);
    }

    public static bool EvaluateBoolean(string expression, MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateBoolean();
    }

    public static bool EvaluateBoolean(string expression, params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        using var compiled = Compile(expression);
        return compiled.EvaluateBoolean(arguments);
    }

    public static string EvaluateString(string expression, MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateString();
    }

    public static string EvaluateString(string expression, params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        using var compiled = Compile(expression);
        return compiled.EvaluateString(arguments);
    }

    public static DateTime EvaluateDateTime(string expression, MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateDateTime();
    }

    public static DateTime EvaluateDateTime(string expression, params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        using var compiled = Compile(expression);
        return compiled.EvaluateDateTime(arguments);
    }

    public static TimeSpan EvaluateTimeSpan(string expression, MathCompileOptions? options = null)
    {
        using var compiled = Compile(expression, options);
        return compiled.EvaluateTimeSpan();
    }

    public static TimeSpan EvaluateTimeSpan(string expression, params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        using var compiled = Compile(expression);
        return compiled.EvaluateTimeSpan(arguments);
    }
}

/// <summary>
/// Thread-safe cache of <see cref="CompiledExpression"/> instances that owns their lifetime and
/// disposes all compiled native assets when entries are removed or the cache is disposed.
/// </summary>
public sealed class MathExpressionCache : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<CompiledExpression>> _entries = new(StringComparer.Ordinal);
    private readonly MathCompileOptions _options;
    private int _disposed;

    public MathExpressionCache(MathCompileOptions? options = null)
    {
        _options = options ?? MathCompileOptions.Default;
    }

    public int Count => _entries.Count;

    /// <summary>
    /// Returns an existing cached <see cref="CompiledExpression"/> for <paramref name="expression"/>,
    /// or compiles and caches it atomically.
    /// </summary>
    public CompiledExpression GetOrCompile(string expression)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(expression);

        var lazy = _entries.GetOrAdd(
            expression,
            static (expr, opts) => new Lazy<CompiledExpression>(
                () => MathEngine.Compile(expr, opts),
                LazyThreadSafetyMode.ExecutionAndPublication),
            _options);

        try
        {
            var compiled = lazy.Value;
            if (Volatile.Read(ref _disposed) != 0)
            {
                compiled.Dispose();
                throw new ObjectDisposedException(nameof(MathExpressionCache));
            }
            return compiled;
        }
        catch
        {
            _entries.TryRemove(new KeyValuePair<string, Lazy<CompiledExpression>>(expression, lazy));
            throw;
        }
    }

    /// <summary>
    /// Removes a cached expression and disposes its compiled native assets.
    /// </summary>
    public bool Remove(string expression)
    {
        if (_entries.TryRemove(expression, out var lazy))
        {
            if (lazy.IsValueCreated)
            {
                lazy.Value.Dispose();
            }
            return true;
        }

        return false;
    }

    /// <summary>
    /// Evicts and disposes all cached compiled expressions.
    /// </summary>
    public void Clear()
    {
        foreach (var kvp in _entries)
        {
            if (_entries.TryRemove(kvp.Key, out var lazy) && lazy.IsValueCreated)
            {
                lazy.Value.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Clear();
    }
}
