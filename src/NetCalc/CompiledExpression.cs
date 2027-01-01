using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NetCalc.Compilation;
using NetCalc.Parsing;
using MicroJit.Runtime;

namespace NetCalc;

/// <summary>
/// A compiled, thread-safe, cacheable expression holding the native machine code and compiled
/// assets produced by MicroJit. Dispose when evicted from cache or no longer needed to release
/// executable native memory.
/// </summary>
public sealed class CompiledExpression : IDisposable
{
    private sealed class BatchKernel(CompiledModule module, CompiledFunction batchFn, bool usesVariadicScratchStack) : IDisposable
    {
        public CompiledModule Module { get; } = module;
        public CompiledFunction BatchFn { get; } = batchFn;
        public bool UsesVariadicScratchStack { get; } = usesVariadicScratchStack;
        public void Dispose() => Module.Dispose();
    }

    private readonly CompiledModule _module;
    private readonly CompiledFunction _evalFn;
    private readonly string[] _variableNames;
    private readonly Dictionary<string, int> _variableIndexMap;
    private readonly CustomFunctionDescriptor[] _customFunctions;
    private readonly MathArgument?[]? _defaultVariableArguments;
    private readonly bool _usesBufferParameters;
    private readonly StringComparer _comparer;
    private readonly bool _usesVariadicScratchStack;
    private readonly bool _isDynamic;
    private readonly bool _isCooperativeDynamic;
    private readonly bool _cooperativeReturnsBool;
    private readonly string[]? _cooperativeConstStrings;
    private readonly CalcValueKind _fastResultKind;
    private readonly DynamicModuleState? _dynamicModuleState;
    private readonly MathCompileOptions _compileOptions;
    private readonly bool _mayTierUpToSimdBatch;
    private readonly OptimizationLevel _tierTargetLevel;

    private CompiledExpression? _dynamicFallback;
    private CompiledExpression? _managedDynamicFallback;
    private BatchKernel? _batchKernel;
    private BatchKernel? _inPlaceBatchKernel;

    internal CompiledExpression(
        string expressionText,
        CompiledModule module,
        CompiledFunction evalFn,
        string[] variableNames,
        Dictionary<string, int> variableIndexMap,
        CustomFunctionDescriptor[] customFunctions,
        MathArgument?[]? defaultVariableArguments,
        bool usesBufferParameters,
        StringComparer comparer,
        bool usesVariadicScratchStack,
        bool isDynamic,
        CalcValueKind fastResultKind,
        DynamicModuleState? dynamicModuleState,
        MathCompileOptions compileOptions,
        bool mayTierUpToSimdBatch = false,
        OptimizationLevel tierTargetLevel = OptimizationLevel.O1,
        bool isCooperativeDynamic = false,
        bool cooperativeReturnsBool = false,
        string[]? cooperativeConstStrings = null)
    {
        ExpressionText = expressionText;
        _module = module;
        _evalFn = evalFn;
        _variableNames = variableNames;
        _variableIndexMap = variableIndexMap;
        _customFunctions = customFunctions;
        _defaultVariableArguments = defaultVariableArguments;
        _usesBufferParameters = usesBufferParameters;
        _comparer = comparer;
        _usesVariadicScratchStack = usesVariadicScratchStack;
        _isDynamic = isDynamic;
        _isCooperativeDynamic = isCooperativeDynamic;
        _cooperativeReturnsBool = cooperativeReturnsBool;
        _cooperativeConstStrings = cooperativeConstStrings;
        _fastResultKind = fastResultKind;
        _dynamicModuleState = dynamicModuleState;
        _compileOptions = compileOptions;
        _mayTierUpToSimdBatch = mayTierUpToSimdBatch;
        _tierTargetLevel = tierTargetLevel;
    }

    /// <summary>The original expression text that was parsed and compiled.</summary>
    public string ExpressionText { get; }

    /// <summary>Ordered variable names expected by positional <c>Evaluate(...)</c> overloads.</summary>
    public IReadOnlyList<string> VariableNames => _variableNames;

    /// <summary>Custom operations discovered in the expression.</summary>
    public IReadOnlyList<CustomFunctionDescriptor> CustomFunctions => _customFunctions;

    /// <summary>Size of the emitted native machine code in bytes (0 when running on the IR interpreter).</summary>
    public int MachineCodeBytes => _module.MachineCodeBytes;

    /// <summary>Current MicroJit optimization level active for this expression (advances automatically under tiered compilation).</summary>
    public OptimizationLevel CurrentOptimizationLevel => _evalFn.CurrentOptimizationLevel;

    /// <summary>Indicates whether an auto-vectorized native SIMD batch kernel is currently compiled for this expression.</summary>
    public bool HasSimdBatchKernel => !_isDynamic && _evalFn.HasSimdBatchKernel;

    /// <summary>
    /// Indicates whether this expression already has, or can lazily compile on first <c>EvaluateBatch</c> call,
    /// an auto-vectorized native SIMD batch kernel.
    /// </summary>
    public bool CanCompileSimdBatchKernel => !_isDynamic && _evalFn.CanCompileSimdBatchKernel;

    /// <summary>Indicates whether this expression compiled using the dynamic <see cref="CalcValue"/> pipeline.</summary>
    public bool IsDynamic => _isDynamic;

    /// <summary>Indicates whether this dynamic expression runs on MicroJit's zero-callback cooperative-GC <c>ObjPtr</c> native path.</summary>
    internal bool IsCooperativeDynamic => _isCooperativeDynamic;

    /// <summary>Indicates whether the expression's native compiled assets have been disposed.</summary>
    public bool IsDisposed => _module.IsDisposed;

    /// <summary>
    /// Waits for any in-flight background tiered compilation promotions associated with this expression to complete.
    /// Useful in benchmarks and tests to deterministically observe steady-state optimized tiers.
    /// </summary>
    public Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
    {
        var mainTask = _module.WaitForPendingTierUpsAsync(cancellationToken);
        var dyn = Volatile.Read(ref _dynamicFallback);
        var managedDyn = Volatile.Read(ref _managedDynamicFallback);
        var bk = Volatile.Read(ref _batchKernel);
        var ip = Volatile.Read(ref _inPlaceBatchKernel);
        if (dyn is null && managedDyn is null && bk is null && ip is null)
        {
            return mainTask;
        }

        return WaitAllPendingTierUpsAsync(mainTask, dyn, managedDyn, bk, ip, cancellationToken);
    }

    private static async Task WaitAllPendingTierUpsAsync(
        Task mainTask,
        CompiledExpression? dyn,
        CompiledExpression? managedDyn,
        BatchKernel? bk,
        BatchKernel? ip,
        CancellationToken cancellationToken)
    {
        await mainTask.ConfigureAwait(false);
        if (dyn is not null) await dyn.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (managedDyn is not null) await managedDyn.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (bk is not null) await bk.Module.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (ip is not null) await ip.Module.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the positional slot index for a variable name, or <c>-1</c> if the variable is not referenced.
    /// </summary>
    public int GetVariableIndex(string name)
        => _variableIndexMap.TryGetValue(name, out int idx) ? idx : -1;

    // =========================================================================
    // Numeric double Evaluate(...) overloads (unboxed F64 fast-path)
    // =========================================================================

    public double Evaluate()
    {
        if (_isDynamic)
        {
            return EvaluateValue().AsDouble();
        }

        if (_variableNames.Length == 0)
        {
            return InvokeDirect(0, 0, 0, 0, callState: null);
        }

        if (_defaultVariableArguments is not null)
        {
            return EvaluateWithDefaultsOnly();
        }

        throw CreateVariableCountMismatch(0);
    }

    public double Evaluate(double arg0)
    {
        if (_isDynamic) return EvaluateValue(arg0).AsDouble();
        ValidatePositionalCount(1);
        return InvokeDirect(arg0, 0, 0, 0, callState: null);
    }

    public double Evaluate(double arg0, double arg1)
    {
        if (_isDynamic) return EvaluateValue(arg0, arg1).AsDouble();
        ValidatePositionalCount(2);
        return InvokeDirect(arg0, arg1, 0, 0, callState: null);
    }

    public double Evaluate(double arg0, double arg1, double arg2)
    {
        if (_isDynamic) return EvaluateValue(arg0, arg1, arg2).AsDouble();
        ValidatePositionalCount(3);
        return InvokeDirect(arg0, arg1, arg2, 0, callState: null);
    }

    public double Evaluate(double arg0, double arg1, double arg2, double arg3)
    {
        if (_isDynamic) return EvaluateValue(arg0, arg1, arg2, arg3).AsDouble();
        ValidatePositionalCount(4);
        return InvokeDirect(arg0, arg1, arg2, arg3, callState: null);
    }

    public double Evaluate(ReadOnlySpan<double> values)
    {
        if (_isDynamic) return EvaluateValue(values).AsDouble();
        if (values.Length < _variableNames.Length)
        {
            throw CreateVariableCountMismatch(values.Length);
        }

        if (_usesBufferParameters)
        {
            return InvokeBuffer(values, callState: null);
        }

        return _variableNames.Length switch
        {
            0 => InvokeDirect(0, 0, 0, 0, callState: null),
            1 => InvokeDirect(values[0], 0, 0, 0, callState: null),
            2 => InvokeDirect(values[0], values[1], 0, 0, callState: null),
            3 => InvokeDirect(values[0], values[1], values[2], 0, callState: null),
            _ => InvokeDirect(values[0], values[1], values[2], values[3], callState: null),
        };
    }

    public double Evaluate(IReadOnlyDictionary<string, MathArgument> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (_isDynamic || ContainsDynamicArgument(arguments))
        {
            return EvaluateValue(arguments).AsDouble();
        }

        MathCallState? callState = BuildCallState(arguments);
        int varCount = _variableNames.Length;

        if (varCount == 0)
        {
            return InvokeDirect(0, 0, 0, 0, callState);
        }

        if (!_usesBufferParameters)
        {
            double a0 = ResolveVariable(0, arguments);
            double a1 = varCount > 1 ? ResolveVariable(1, arguments) : 0;
            double a2 = varCount > 2 ? ResolveVariable(2, arguments) : 0;
            double a3 = varCount > 3 ? ResolveVariable(3, arguments) : 0;
            return InvokeDirect(a0, a1, a2, a3, callState);
        }

        Span<double> buffer = varCount <= 64 ? stackalloc double[varCount] : new double[varCount];
        for (int i = 0; i < varCount; i++)
        {
            buffer[i] = ResolveVariable(i, arguments);
        }

        return InvokeBuffer(buffer, callState);
    }

    public double Evaluate(params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        if (_isDynamic || ContainsDynamicArgument(arguments))
        {
            return EvaluateValue(arguments).AsDouble();
        }

        MathCallState? callState = BuildCallState(arguments);
        int varCount = _variableNames.Length;

        if (varCount == 0)
        {
            return InvokeDirect(0, 0, 0, 0, callState);
        }

        if (!_usesBufferParameters)
        {
            double a0 = ResolveVariable(0, arguments);
            double a1 = varCount > 1 ? ResolveVariable(1, arguments) : 0;
            double a2 = varCount > 2 ? ResolveVariable(2, arguments) : 0;
            double a3 = varCount > 3 ? ResolveVariable(3, arguments) : 0;
            return InvokeDirect(a0, a1, a2, a3, callState);
        }

        Span<double> buffer = varCount <= 64 ? stackalloc double[varCount] : new double[varCount];
        for (int i = 0; i < varCount; i++)
        {
            buffer[i] = ResolveVariable(i, arguments);
        }

        return InvokeBuffer(buffer, callState);
    }

    // =========================================================================
    // Tier-1 EvaluateValue(...) and typed overloads (bool, string, long, DateTime, TimeSpan)
    // =========================================================================

    public CalcValue EvaluateValue()
    {
        if (!_isDynamic)
        {
            return WrapFastResult(Evaluate());
        }

        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                if (_variableNames.Length > 0)
                {
                    if (_defaultVariableArguments is null)
                    {
                        throw CreateVariableCountMismatch(0);
                    }

                    for (int i = 0; i < _variableNames.Length; i++)
                    {
                        if (_defaultVariableArguments[i] is { } def)
                        {
                            frame.SetVariable(i, def.ResolveCalcValue(_variableNames[i]));
                        }
                        else
                        {
                            throw new MathEvaluationException($"Variable '{_variableNames[i]}' was not provided.");
                        }
                    }
                }

                return InvokeCooperativeValue(frame);
            }
            finally
            {
                frame.ClearReferences(_variableNames.Length);
            }
        }

        var state = new DynamicEvalState(_variableNames.Length, _customFunctions.Length);
        if (_variableNames.Length > 0)
        {
            if (_defaultVariableArguments is null)
            {
                throw CreateVariableCountMismatch(0);
            }

            for (int i = 0; i < _variableNames.Length; i++)
            {
                if (_defaultVariableArguments[i] is { } def)
                {
                    state.SetVariable(i, def.ResolveCalcValue(_variableNames[i]));
                }
                else
                {
                    throw new MathEvaluationException($"Variable '{_variableNames[i]}' was not provided.");
                }
            }
        }

        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(double arg0)
    {
        if (!_isDynamic) return WrapFastResult(Evaluate(arg0));
        ValidatePositionalCount(1);
        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(1);
            try
            {
                frame.SetVariable(0, CalcValue.FromDouble(arg0));
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(1); }
        }
        var state = new DynamicEvalState(1, _customFunctions.Length);
        state.SetVariable(0, CalcValue.FromDouble(arg0));
        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(double arg0, double arg1)
    {
        if (!_isDynamic) return WrapFastResult(Evaluate(arg0, arg1));
        ValidatePositionalCount(2);
        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(2);
            try
            {
                frame.SetVariable(0, CalcValue.FromDouble(arg0));
                frame.SetVariable(1, CalcValue.FromDouble(arg1));
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(2); }
        }
        var state = new DynamicEvalState(2, _customFunctions.Length);
        state.SetVariable(0, CalcValue.FromDouble(arg0));
        state.SetVariable(1, CalcValue.FromDouble(arg1));
        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(double arg0, double arg1, double arg2)
    {
        if (!_isDynamic) return WrapFastResult(Evaluate(arg0, arg1, arg2));
        ValidatePositionalCount(3);
        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(3);
            try
            {
                frame.SetVariable(0, CalcValue.FromDouble(arg0));
                frame.SetVariable(1, CalcValue.FromDouble(arg1));
                frame.SetVariable(2, CalcValue.FromDouble(arg2));
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(3); }
        }
        var state = new DynamicEvalState(3, _customFunctions.Length);
        state.SetVariable(0, CalcValue.FromDouble(arg0));
        state.SetVariable(1, CalcValue.FromDouble(arg1));
        state.SetVariable(2, CalcValue.FromDouble(arg2));
        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(double arg0, double arg1, double arg2, double arg3)
    {
        if (!_isDynamic) return WrapFastResult(Evaluate(arg0, arg1, arg2, arg3));
        ValidatePositionalCount(4);
        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(4);
            try
            {
                frame.SetVariable(0, CalcValue.FromDouble(arg0));
                frame.SetVariable(1, CalcValue.FromDouble(arg1));
                frame.SetVariable(2, CalcValue.FromDouble(arg2));
                frame.SetVariable(3, CalcValue.FromDouble(arg3));
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(4); }
        }
        var state = new DynamicEvalState(4, _customFunctions.Length);
        state.SetVariable(0, CalcValue.FromDouble(arg0));
        state.SetVariable(1, CalcValue.FromDouble(arg1));
        state.SetVariable(2, CalcValue.FromDouble(arg2));
        state.SetVariable(3, CalcValue.FromDouble(arg3));
        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(ReadOnlySpan<double> values)
    {
        if (!_isDynamic) return WrapFastResult(Evaluate(values));
        if (values.Length < _variableNames.Length)
        {
            throw CreateVariableCountMismatch(values.Length);
        }

        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                for (int i = 0; i < _variableNames.Length; i++)
                {
                    frame.SetVariable(i, CalcValue.FromDouble(values[i]));
                }
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(_variableNames.Length); }
        }

        var state = new DynamicEvalState(_variableNames.Length, _customFunctions.Length);
        for (int i = 0; i < _variableNames.Length; i++)
        {
            state.SetVariable(i, CalcValue.FromDouble(values[i]));
        }
        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(IReadOnlyDictionary<string, MathArgument> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (!_isDynamic)
        {
            if (ContainsDynamicArgument(arguments))
            {
                return GetOrCreateDynamicFallback().EvaluateValue(arguments);
            }

            return WrapFastResult(Evaluate(arguments));
        }

        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                for (int i = 0; i < _variableNames.Length; i++)
                {
                    frame.SetVariable(i, ResolveCalcVariable(i, arguments));
                }
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(_variableNames.Length); }
        }

        var state = new DynamicEvalState(_variableNames.Length, _customFunctions.Length);
        for (int i = 0; i < _variableNames.Length; i++)
        {
            state.SetVariable(i, ResolveCalcVariable(i, arguments));
        }

        for (int i = 0; i < _customFunctions.Length; i++)
        {
            var desc = _customFunctions[i];
            if (arguments.TryGetValue(desc.Name, out var arg))
            {
                state.Functions[desc.SlotIndex] = arg;
            }
        }

        return InvokeDynamic(state);
    }

    public CalcValue EvaluateValue(params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        if (!_isDynamic)
        {
            if (ContainsDynamicArgument(arguments))
            {
                return GetOrCreateDynamicFallback().EvaluateValue(arguments);
            }

            return WrapFastResult(Evaluate(arguments));
        }

        if (_isCooperativeDynamic)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                for (int i = 0; i < _variableNames.Length; i++)
                {
                    frame.SetVariable(i, ResolveCalcVariable(i, arguments));
                }
                return InvokeCooperativeValue(frame);
            }
            finally { frame.ClearReferences(_variableNames.Length); }
        }

        var state = new DynamicEvalState(_variableNames.Length, _customFunctions.Length);
        for (int i = 0; i < _variableNames.Length; i++)
        {
            state.SetVariable(i, ResolveCalcVariable(i, arguments));
        }

        for (int i = 0; i < _customFunctions.Length; i++)
        {
            var desc = _customFunctions[i];
            for (int j = arguments.Length - 1; j >= 0; j--)
            {
                if (_comparer.Equals(arguments[j].Name, desc.Name))
                {
                    state.Functions[desc.SlotIndex] = arguments[j].Value;
                    break;
                }
            }
        }

        return InvokeDynamic(state);
    }

    public bool EvaluateBoolean() => _isDynamic ? EvaluateValue().AsBoolean() : Evaluate() != 0.0;
    public bool EvaluateBoolean(double arg0) => _isDynamic ? EvaluateValue(arg0).AsBoolean() : Evaluate(arg0) != 0.0;
    public bool EvaluateBoolean(double arg0, double arg1) => _isDynamic ? EvaluateValue(arg0, arg1).AsBoolean() : Evaluate(arg0, arg1) != 0.0;
    public bool EvaluateBoolean(double arg0, double arg1, double arg2) => _isDynamic ? EvaluateValue(arg0, arg1, arg2).AsBoolean() : Evaluate(arg0, arg1, arg2) != 0.0;
    public bool EvaluateBoolean(double arg0, double arg1, double arg2, double arg3) => _isDynamic ? EvaluateValue(arg0, arg1, arg2, arg3).AsBoolean() : Evaluate(arg0, arg1, arg2, arg3) != 0.0;

    public bool EvaluateBoolean(IReadOnlyDictionary<string, MathArgument> arguments)
    {
        if (_isCooperativeDynamic && _cooperativeReturnsBool)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                for (int i = 0; i < _variableNames.Length; i++)
                {
                    frame.SetVariable(i, ResolveCalcVariable(i, arguments));
                }
                return InvokeCooperativeBoolean(frame);
            }
            finally { frame.ClearReferences(_variableNames.Length); }
        }

        return EvaluateValue(arguments).AsBoolean();
    }

    public bool EvaluateBoolean(params ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        if (_isCooperativeDynamic && _cooperativeReturnsBool)
        {
            var frame = DynamicNativeFrame.RentThreadLocal(_variableNames.Length);
            try
            {
                for (int i = 0; i < _variableNames.Length; i++)
                {
                    frame.SetVariable(i, ResolveCalcVariable(i, arguments));
                }
                return InvokeCooperativeBoolean(frame);
            }
            finally { frame.ClearReferences(_variableNames.Length); }
        }

        return EvaluateValue(arguments).AsBoolean();
    }

    public string EvaluateString() => EvaluateValue().AsString();
    public string EvaluateString(IReadOnlyDictionary<string, MathArgument> arguments) => EvaluateValue(arguments).AsString();
    public string EvaluateString(params ReadOnlySpan<(string Name, MathArgument Value)> arguments) => EvaluateValue(arguments).AsString();

    public long EvaluateInt64() => EvaluateValue().AsInt64();
    public long EvaluateInt64(IReadOnlyDictionary<string, MathArgument> arguments) => EvaluateValue(arguments).AsInt64();
    public long EvaluateInt64(params ReadOnlySpan<(string Name, MathArgument Value)> arguments) => EvaluateValue(arguments).AsInt64();

    public DateTime EvaluateDateTime() => EvaluateValue().AsDateTime();
    public DateTime EvaluateDateTime(IReadOnlyDictionary<string, MathArgument> arguments) => EvaluateValue(arguments).AsDateTime();
    public DateTime EvaluateDateTime(params ReadOnlySpan<(string Name, MathArgument Value)> arguments) => EvaluateValue(arguments).AsDateTime();

    public TimeSpan EvaluateTimeSpan() => EvaluateValue().AsTimeSpan();
    public TimeSpan EvaluateTimeSpan(IReadOnlyDictionary<string, MathArgument> arguments) => EvaluateValue(arguments).AsTimeSpan();
    public TimeSpan EvaluateTimeSpan(params ReadOnlySpan<(string Name, MathArgument Value)> arguments) => EvaluateValue(arguments).AsTimeSpan();

    /// <summary>
    /// Opens a lightweight, stack-allocated <see cref="MathEvaluationSession"/> that amortizes
    /// MicroJit lease and execution context setup across tight evaluation loops.
    /// </summary>
    // Prevent Tier-1 RyuJIT from inlining the 200-byte ExecutionSession struct copy (vmovdqu ymm/zmm)
    // directly into a caller's tight loop without emitting vzeroupper before [SuppressGCTransition]
    // calls into MicroJit's legacy-SSE DirectF64 code on AVX2/AVX-512 x64 hosts.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public MathEvaluationSession CreateSession(IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        if (_isDynamic)
        {
            throw new NotSupportedException(
                "CreateSession() is optimized for numeric/boolean fast-path expressions. Use CreateBoundEvaluator() for zero-allocation loops on dynamic Tier-1 expressions.");
        }

        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;
        return new MathEvaluationSession(
            _evalFn.CreateSession(callState: callState),
            _variableNames.Length,
            _usesBufferParameters,
            _usesVariadicScratchStack,
            _fastResultKind);
    }

    /// <summary>
    /// Creates a reusable, zero-allocation-per-call evaluator with pre-bound slots for variables
    /// (of any Tier-1 type) and runtime custom operation delegates.
    /// </summary>
    public BoundExpressionEvaluator CreateBoundEvaluator() => new(this);

    /// <summary>
    /// Evaluates a 1-variable expression across an entire input span (<c>results[i] = f(x[i])</c>)
    /// using MicroJit's auto-vectorized AVX2/SSE2/NEON SIMD kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatch(
        ReadOnlySpan<double> x,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        EnsureBatchEligible(expectedVariables: 1);
        if (results.Length < x.Length)
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({x.Length}).", nameof(results));
        if (x.IsEmpty) return;

        if (ShouldUseEvalFnSimdBatch(customFunctions))
        {
            _evalFn.InvokeBatch(x, results[..x.Length]);
            return;
        }

        InvokeBatchRowsCore(x, results[..x.Length], customFunctions);
    }

    /// <summary>
    /// Evaluates a 2-variable expression across parallel input spans (<c>results[i] = f(x[i], y[i])</c>)
    /// using MicroJit's auto-vectorized AVX2/SSE2/NEON SIMD kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatch(
        ReadOnlySpan<double> x,
        ReadOnlySpan<double> y,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        EnsureBatchEligible(expectedVariables: 2);
        int count = x.Length;
        if (y.Length != count)
            throw new ArgumentException($"Input span lengths must match (x={count}, y={y.Length}).", nameof(y));
        if (results.Length < count)
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({count}).", nameof(results));
        if (count == 0) return;

        if (ShouldUseEvalFnSimdBatch(customFunctions))
        {
            _evalFn.InvokeBatch(x, y, results[..count]);
            return;
        }

        var kernel = GetOrCreateBatchKernel(inPlaceSingleVar: false);
        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;
        const int ChunkRows = 256;
        Span<double> chunk = stackalloc double[ChunkRows * 2];

        int offset = 0;
        while (offset < count)
        {
            int n = Math.Min(ChunkRows, count - offset);
            for (int i = 0; i < n; i++)
            {
                chunk[i * 2] = x[offset + i];
                chunk[i * 2 + 1] = y[offset + i];
            }

            InvokeBatchKernel(kernel, chunk[..(n * 2)], results.Slice(offset, n), callState);
            offset += n;
        }
    }

    /// <summary>
    /// Evaluates a 3-variable expression across parallel input spans (<c>results[i] = f(x[i], y[i], z[i])</c>)
    /// using MicroJit's auto-vectorized AVX2/SSE2/NEON SIMD kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatch(
        ReadOnlySpan<double> x,
        ReadOnlySpan<double> y,
        ReadOnlySpan<double> z,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        EnsureBatchEligible(expectedVariables: 3);
        int count = x.Length;
        if (y.Length != count || z.Length != count)
            throw new ArgumentException($"Input span lengths must match (x={count}, y={y.Length}, z={z.Length}).");
        if (results.Length < count)
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({count}).", nameof(results));
        if (count == 0) return;

        if (ShouldUseEvalFnSimdBatch(customFunctions))
        {
            _evalFn.InvokeBatch(x, y, z, results[..count]);
            return;
        }

        var kernel = GetOrCreateBatchKernel(inPlaceSingleVar: false);
        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;
        const int ChunkRows = 256;
        Span<double> chunk = stackalloc double[ChunkRows * 3];

        int offset = 0;
        while (offset < count)
        {
            int n = Math.Min(ChunkRows, count - offset);
            for (int i = 0; i < n; i++)
            {
                int dst = i * 3;
                chunk[dst] = x[offset + i];
                chunk[dst + 1] = y[offset + i];
                chunk[dst + 2] = z[offset + i];
            }

            InvokeBatchKernel(kernel, chunk[..(n * 3)], results.Slice(offset, n), callState);
            offset += n;
        }
    }

    /// <summary>
    /// Evaluates a 4-variable expression across parallel input spans (<c>results[i] = f(x[i], y[i], z[i], w[i])</c>)
    /// using MicroJit's auto-vectorized AVX2/SSE2/NEON SIMD kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatch(
        ReadOnlySpan<double> x,
        ReadOnlySpan<double> y,
        ReadOnlySpan<double> z,
        ReadOnlySpan<double> w,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        EnsureBatchEligible(expectedVariables: 4);
        int count = x.Length;
        if (y.Length != count || z.Length != count || w.Length != count)
            throw new ArgumentException($"Input span lengths must match (x={count}, y={y.Length}, z={z.Length}, w={w.Length}).");
        if (results.Length < count)
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({count}).", nameof(results));
        if (count == 0) return;

        if (ShouldUseEvalFnSimdBatch(customFunctions))
        {
            _evalFn.InvokeBatch(x, y, z, w, results[..count]);
            return;
        }

        var kernel = GetOrCreateBatchKernel(inPlaceSingleVar: false);
        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;
        const int ChunkRows = 256;
        Span<double> chunk = stackalloc double[ChunkRows * 4];

        int offset = 0;
        while (offset < count)
        {
            int n = Math.Min(ChunkRows, count - offset);
            for (int i = 0; i < n; i++)
            {
                int dst = i * 4;
                chunk[dst] = x[offset + i];
                chunk[dst + 1] = y[offset + i];
                chunk[dst + 2] = z[offset + i];
                chunk[dst + 3] = w[offset + i];
            }

            InvokeBatchKernel(kernel, chunk[..(n * 4)], results.Slice(offset, n), callState);
            offset += n;
        }
    }

    /// <summary>
    /// Evaluates an expression of any variable count <c>K</c> across row-major interleaved inputs
    /// (<c>[v0, v1, ..., v_{K-1}, ...]</c>) using MicroJit's SIMD batch kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatchRows(
        ReadOnlySpan<double> rows,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        if (_isDynamic)
            throw new NotSupportedException("EvaluateBatchRows is supported for numeric/boolean fast-path expressions.");
        if (results.IsEmpty) return;

        int k = _variableNames.Length;
        if (k == 0)
        {
            MathCallState? cs = customFunctions is not null ? BuildCallState(customFunctions) : null;
            if (_customFunctions.Length == 0)
            {
                results.Fill(InvokeDirect(0, 0, 0, 0, cs));
            }
            else
            {
                for (int i = 0; i < results.Length; i++) results[i] = InvokeDirect(0, 0, 0, 0, cs);
            }
            return;
        }

        long required = (long)results.Length * k;
        if (rows.Length < required)
            throw new ArgumentException($"Interleaved input span length ({rows.Length}) must be at least {results.Length} * {k} = {required}.", nameof(rows));

        if (k <= 4 && ShouldUseEvalFnSimdBatch(customFunctions))
        {
            InvokeBatchRowsViaSimd(rows, results, k);
            return;
        }

        InvokeBatchRowsCore(rows, results, customFunctions);
    }

    private void InvokeBatchRowsViaSimd(ReadOnlySpan<double> rows, Span<double> results, int k)
    {
        int count = results.Length;
        if (k == 1)
        {
            _evalFn.InvokeBatch(rows[..count], results);
            return;
        }

        const int ChunkRows = 256;
        using var session = _evalFn.CreateSession();

        if (k == 2)
        {
            Span<double> c0 = stackalloc double[ChunkRows];
            Span<double> c1 = stackalloc double[ChunkRows];
            int offset = 0;
            while (offset < count)
            {
                int n = Math.Min(ChunkRows, count - offset);
                int src = offset * 2;
                for (int i = 0; i < n; i++, src += 2)
                {
                    c0[i] = rows[src];
                    c1[i] = rows[src + 1];
                }
                session.InvokeBatch(c0[..n], c1[..n], results.Slice(offset, n));
                offset += n;
            }
            return;
        }

        if (k == 3)
        {
            Span<double> c0 = stackalloc double[ChunkRows];
            Span<double> c1 = stackalloc double[ChunkRows];
            Span<double> c2 = stackalloc double[ChunkRows];
            int offset = 0;
            while (offset < count)
            {
                int n = Math.Min(ChunkRows, count - offset);
                int src = offset * 3;
                for (int i = 0; i < n; i++, src += 3)
                {
                    c0[i] = rows[src];
                    c1[i] = rows[src + 1];
                    c2[i] = rows[src + 2];
                }
                session.InvokeBatch(c0[..n], c1[..n], c2[..n], results.Slice(offset, n));
                offset += n;
            }
            return;
        }

        {
            Span<double> c0 = stackalloc double[ChunkRows];
            Span<double> c1 = stackalloc double[ChunkRows];
            Span<double> c2 = stackalloc double[ChunkRows];
            Span<double> c3 = stackalloc double[ChunkRows];
            int offset = 0;
            while (offset < count)
            {
                int n = Math.Min(ChunkRows, count - offset);
                int src = offset * 4;
                for (int i = 0; i < n; i++, src += 4)
                {
                    c0[i] = rows[src];
                    c1[i] = rows[src + 1];
                    c2[i] = rows[src + 2];
                    c3[i] = rows[src + 3];
                }
                session.InvokeBatch(c0[..n], c1[..n], c2[..n], c3[..n], results.Slice(offset, n));
                offset += n;
            }
        }
    }

    /// <summary>
    /// Evaluates a 1-variable expression in-place (<c>values[i] = f(values[i])</c>) using MicroJit's
    /// auto-vectorized AVX2/SSE2/NEON SIMD kernel when available, with zero heap allocations.
    /// </summary>
    public void EvaluateBatchInPlace(
        Span<double> values,
        IReadOnlyDictionary<string, MathArgument>? customFunctions = null)
    {
        EnsureBatchEligible(expectedVariables: 1);
        if (values.IsEmpty) return;

        if (ShouldUseEvalFnSimdBatch(customFunctions))
        {
            _evalFn.InvokeBatch(values, values);
            return;
        }

        var kernel = GetOrCreateBatchKernel(inPlaceSingleVar: true);
        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;

        if (!kernel.UsesVariadicScratchStack)
        {
            kernel.BatchFn.InvokeWithSpan(values, values.Length, callState: callState);
            return;
        }

        try
        {
            kernel.BatchFn.InvokeWithSpan(values, values.Length, callState: callState);
        }
        catch
        {
            VariadicArgStack.Current.Reset();
            throw;
        }
    }

    /// <summary>
    /// Releases the underlying MicroJit compiled module and its native executable memory.
    /// Safe to call concurrently with in-flight evaluations (memory unmaps once active calls finish).
    /// </summary>
    public void Dispose()
    {
        _module.Dispose();
        Interlocked.Exchange(ref _dynamicFallback, null)?.Dispose();
        Interlocked.Exchange(ref _managedDynamicFallback, null)?.Dispose();
        Interlocked.Exchange(ref _batchKernel, null)?.Dispose();
        Interlocked.Exchange(ref _inPlaceBatchKernel, null)?.Dispose();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldUseEvalFnSimdBatch(IReadOnlyDictionary<string, MathArgument>? customFunctions)
    {
        if (customFunctions is not null || _usesVariadicScratchStack)
            return false;

        if (_evalFn.CanCompileSimdBatchKernel)
            return true;

        return _mayTierUpToSimdBatch
            && _evalFn.CurrentOptimizationLevel != _tierTargetLevel;
    }

    private void EnsureBatchEligible(int expectedVariables)
    {
        if (_isDynamic)
            throw new NotSupportedException("EvaluateBatch is supported for numeric/boolean fast-path expressions.");
        if (_variableNames.Length != expectedVariables)
            throw CreateVariableCountMismatch(expectedVariables);
    }

    private void InvokeBatchRowsCore(
        ReadOnlySpan<double> rows,
        Span<double> results,
        IReadOnlyDictionary<string, MathArgument>? customFunctions)
    {
        var kernel = GetOrCreateBatchKernel(inPlaceSingleVar: false);
        MathCallState? callState = customFunctions is not null ? BuildCallState(customFunctions) : null;
        InvokeBatchKernel(kernel, rows, results, callState);
    }

    private static void InvokeBatchKernel(
        BatchKernel kernel,
        ReadOnlySpan<double> rows,
        Span<double> results,
        MathCallState? callState)
    {
        if (!kernel.UsesVariadicScratchStack)
        {
            kernel.BatchFn.InvokeWithReadAndWriteSpans(rows, results, results.Length, callState: callState);
            return;
        }

        try
        {
            kernel.BatchFn.InvokeWithReadAndWriteSpans(rows, results, results.Length, callState: callState);
        }
        catch
        {
            VariadicArgStack.Current.Reset();
            throw;
        }
    }

    private BatchKernel GetOrCreateBatchKernel(bool inPlaceSingleVar)
    {
        ObjectDisposedException.ThrowIf(_module.IsDisposed, this);

        ref BatchKernel? slot = ref (inPlaceSingleVar ? ref _inPlaceBatchKernel : ref _batchKernel);
        var existing = Volatile.Read(ref slot);
        if (existing is not null)
        {
            return existing;
        }

        var ast = MathExpressionParser.Parse(ExpressionText);
        var (module, fn, usesVariadic) = MathIrCompiler.CompileBatchModule(
            ast,
            _compileOptions,
            _variableNames,
            _variableIndexMap,
            inPlaceSingleVar);

        var created = new BatchKernel(module, fn, usesVariadic);
        var prev = Interlocked.CompareExchange(ref slot, created, null);
        if (prev is not null)
        {
            created.Dispose();
            return prev;
        }

        if (_module.IsDisposed)
        {
            Interlocked.Exchange(ref slot, null)?.Dispose();
            throw new ObjectDisposedException(nameof(CompiledExpression));
        }

        return created;
    }

    internal CompiledFunction EvalFunction => _evalFn;
    internal string[] VariableNamesArray => _variableNames;
    internal Dictionary<string, int> VariableIndexMap => _variableIndexMap;
    internal CustomFunctionDescriptor[] CustomFunctionsArray => _customFunctions;
    internal MathArgument?[]? DefaultVariableArguments => _defaultVariableArguments;
    internal bool UsesBufferParameters => _usesBufferParameters;
    internal StringComparer Comparer => _comparer;
    internal bool UsesVariadicScratchStack => _usesVariadicScratchStack;
    internal CalcValueKind FastResultKind => _fastResultKind;

    internal CalcValue WrapFastResult(double value) => _fastResultKind switch
    {
        CalcValueKind.Boolean => CalcValue.FromBoolean(value != 0.0),
        CalcValueKind.Integer => CalcValue.FromInt64((long)value),
        _ => CalcValue.FromDouble(value),
    };

    internal CompiledExpression GetOrCreateDynamicFallback()
    {
        ObjectDisposedException.ThrowIf(_module.IsDisposed, this);

        var existing = Volatile.Read(ref _dynamicFallback);
        if (existing is not null)
        {
            return existing;
        }

        var ast = MathExpressionParser.Parse(ExpressionText);
        var created = MathIrCompiler.Compile(ExpressionText, ast, _compileOptions, forceDynamic: true);

        var prev = Interlocked.CompareExchange(ref _dynamicFallback, created, null);
        if (prev is not null)
        {
            created.Dispose();
            return prev;
        }

        if (_module.IsDisposed)
        {
            Interlocked.Exchange(ref _dynamicFallback, null)?.Dispose();
            throw new ObjectDisposedException(nameof(CompiledExpression));
        }

        return created;
    }

    private CompiledExpression GetOrCreateManagedDynamicFallback()
    {
        ObjectDisposedException.ThrowIf(_module.IsDisposed, this);

        var existing = Volatile.Read(ref _managedDynamicFallback);
        if (existing is not null)
        {
            return existing;
        }

        var ast = MathExpressionParser.Parse(ExpressionText);
        var created = MathIrCompiler.Compile(ExpressionText, ast, _compileOptions, forceDynamic: true, forceManagedDynamic: true);

        var prev = Interlocked.CompareExchange(ref _managedDynamicFallback, created, null);
        if (prev is not null)
        {
            created.Dispose();
            return prev;
        }

        if (_module.IsDisposed)
        {
            Interlocked.Exchange(ref _managedDynamicFallback, null)?.Dispose();
            throw new ObjectDisposedException(nameof(CompiledExpression));
        }

        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool InvokeCooperativeBoolean(DynamicNativeFrame frame)
    {
        int status = _cooperativeConstStrings is null
            ? _evalFn.InvokeI32WithObject(frame)
            : _evalFn.InvokeI32WithObjects(frame, _cooperativeConstStrings);

        if (status >= 0)
        {
            return _cooperativeReturnsBool ? status != 0 : frame.GetResult().AsBoolean();
        }

        return InvokeManagedDynamicBailout(frame).AsBoolean();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CalcValue InvokeCooperativeValue(DynamicNativeFrame frame)
    {
        int status = _cooperativeConstStrings is null
            ? _evalFn.InvokeI32WithObject(frame)
            : _evalFn.InvokeI32WithObjects(frame, _cooperativeConstStrings);

        if (status >= 0)
        {
            return _cooperativeReturnsBool ? CalcValue.FromBoolean(status != 0) : frame.GetResult();
        }

        return InvokeManagedDynamicBailout(frame);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private CalcValue InvokeManagedDynamicBailout(DynamicNativeFrame frame)
    {
        var fallback = GetOrCreateManagedDynamicFallback();
        var state = new DynamicEvalState(_variableNames.Length, 0);
        for (int i = 0; i < _variableNames.Length; i++)
        {
            state.SetVariable(i, frame.GetVariable(i));
        }
        return fallback.InvokeDynamic(state);
    }

    internal CalcValue InvokeDynamic(DynamicEvalState state)
    {
        int resultSlot = _evalFn.InvokeI32(callState: state);
        return state.GetValue(resultSlot, _dynamicModuleState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double InvokeDirect(double a0, double a1, double a2, double a3, MathCallState? callState)
    {
        if (!_usesVariadicScratchStack)
        {
            return _evalFn.InvokeF64(a0, a1, a2, a3, callState: callState);
        }

        return InvokeDirectWithVariadicReset(a0, a1, a2, a3, callState);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeDirectWithVariadicReset(double a0, double a1, double a2, double a3, MathCallState? callState)
    {
        try
        {
            return _evalFn.InvokeF64(a0, a1, a2, a3, callState: callState);
        }
        catch
        {
            VariadicArgStack.Current.Reset();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal double InvokeBuffer(ReadOnlySpan<double> values, MathCallState? callState)
    {
        if (!_usesVariadicScratchStack)
        {
            return _evalFn.InvokeF64WithDoubles(values, callState: callState);
        }

        return InvokeBufferWithVariadicReset(values, callState);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeBufferWithVariadicReset(ReadOnlySpan<double> values, MathCallState? callState)
    {
        try
        {
            return _evalFn.InvokeF64WithDoubles(values, callState: callState);
        }
        catch
        {
            VariadicArgStack.Current.Reset();
            throw;
        }
    }

    private bool ContainsDynamicArgument(IReadOnlyDictionary<string, MathArgument> arguments)
    {
        for (int i = 0; i < _variableNames.Length; i++)
        {
            if (arguments.TryGetValue(_variableNames[i], out var arg) && (arg.IsDynamicValue || arg.IsDynamicFunction))
            {
                return true;
            }
        }

        for (int i = 0; i < _customFunctions.Length; i++)
        {
            if (arguments.TryGetValue(_customFunctions[i].Name, out var arg) && arg.IsDynamicFunction)
            {
                return true;
            }
        }

        return false;
    }

    private bool ContainsDynamicArgument(ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            var val = arguments[i].Value;
            if (val.IsDynamicValue || val.IsDynamicFunction)
            {
                return true;
            }
        }

        return false;
    }

    private double EvaluateWithDefaultsOnly()
    {
        int varCount = _variableNames.Length;
        Span<double> buffer = varCount <= 64 ? stackalloc double[varCount] : new double[varCount];
        for (int i = 0; i < varCount; i++)
        {
            if (_defaultVariableArguments![i] is { } defaultArg)
            {
                buffer[i] = defaultArg.ResolveValue(_variableNames[i]);
            }
            else
            {
                throw new MathEvaluationException($"Variable '{_variableNames[i]}' was not provided.");
            }
        }

        return Evaluate(buffer);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidatePositionalCount(int provided)
    {
        if (_variableNames.Length != provided)
        {
            ThrowVariableCountMismatch(provided);
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowVariableCountMismatch(int provided)
        => throw CreateVariableCountMismatch(provided);

    private MathEvaluationException CreateVariableCountMismatch(int provided)
        => new($"Expression expects {_variableNames.Length} variable(s) ({string.Join(", ", _variableNames)}), but {provided} were provided.");

    private double ResolveVariable(int index, IReadOnlyDictionary<string, MathArgument> arguments)
    {
        string name = _variableNames[index];
        if (arguments.TryGetValue(name, out var arg))
        {
            return arg.ResolveValue(name);
        }

        if (_defaultVariableArguments is not null && _defaultVariableArguments[index] is { } defaultArg)
        {
            return defaultArg.ResolveValue(name);
        }

        throw new MathEvaluationException($"Variable '{name}' was not provided in the evaluation arguments.");
    }

    private double ResolveVariable(int index, ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        string name = _variableNames[index];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            if (_comparer.Equals(arguments[i].Name, name))
            {
                return arguments[i].Value.ResolveValue(name);
            }
        }

        if (_defaultVariableArguments is not null && _defaultVariableArguments[index] is { } defaultArg)
        {
            return defaultArg.ResolveValue(name);
        }

        throw new MathEvaluationException($"Variable '{name}' was not provided in the evaluation arguments.");
    }

    private CalcValue ResolveCalcVariable(int index, IReadOnlyDictionary<string, MathArgument> arguments)
    {
        string name = _variableNames[index];
        if (arguments.TryGetValue(name, out var arg))
        {
            return arg.ResolveCalcValue(name);
        }

        if (_defaultVariableArguments is not null && _defaultVariableArguments[index] is { } defaultArg)
        {
            return defaultArg.ResolveCalcValue(name);
        }

        throw new MathEvaluationException($"Variable '{name}' was not provided in the evaluation arguments.");
    }

    private CalcValue ResolveCalcVariable(int index, ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        string name = _variableNames[index];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            if (_comparer.Equals(arguments[i].Name, name))
            {
                return arguments[i].Value.ResolveCalcValue(name);
            }
        }

        if (_defaultVariableArguments is not null && _defaultVariableArguments[index] is { } defaultArg)
        {
            return defaultArg.ResolveCalcValue(name);
        }

        throw new MathEvaluationException($"Variable '{name}' was not provided in the evaluation arguments.");
    }

    private MathCallState? BuildCallState(IReadOnlyDictionary<string, MathArgument> arguments)
    {
        if (_customFunctions.Length == 0)
        {
            return null;
        }

        MathCallState? state = null;
        for (int i = 0; i < _customFunctions.Length; i++)
        {
            var desc = _customFunctions[i];
            if (arguments.TryGetValue(desc.Name, out var arg))
            {
                state ??= new MathCallState(_customFunctions.Length);
                state.Functions[desc.SlotIndex] = arg;
            }
        }

        return state;
    }

    private MathCallState? BuildCallState(ReadOnlySpan<(string Name, MathArgument Value)> arguments)
    {
        if (_customFunctions.Length == 0)
        {
            return null;
        }

        MathCallState? state = null;
        for (int i = 0; i < _customFunctions.Length; i++)
        {
            var desc = _customFunctions[i];
            for (int j = arguments.Length - 1; j >= 0; j--)
            {
                if (_comparer.Equals(arguments[j].Name, desc.Name))
                {
                    state ??= new MathCallState(_customFunctions.Length);
                    state.Functions[desc.SlotIndex] = arguments[j].Value;
                    break;
                }
            }
        }

        return state;
    }
}

/// <summary>
/// Stack-allocated high-throughput evaluation session wrapping MicroJit's <see cref="ExecutionSession"/>.
/// Amortizes lease acquisition and execution context setup across tight loops.
/// </summary>
public ref struct MathEvaluationSession
{
    private ExecutionSession _session;
    private readonly int _variableCount;
    private readonly bool _usesBufferParameters;
    private readonly bool _usesVariadicScratchStack;
    private readonly CalcValueKind _fastResultKind;

    internal MathEvaluationSession(
        ExecutionSession session,
        int variableCount,
        bool usesBufferParameters,
        bool usesVariadicScratchStack,
        CalcValueKind fastResultKind)
    {
        _session = session;
        _variableCount = variableCount;
        _usesBufferParameters = usesBufferParameters;
        _usesVariadicScratchStack = usesVariadicScratchStack;
        _fastResultKind = fastResultKind;
    }

    /// <summary>Current MicroJit optimization level active for this session's compiled expression.</summary>
    public readonly OptimizationLevel CurrentOptimizationLevel => _session.CurrentOptimizationLevel;

    /// <summary>Indicates whether a native SIMD batch kernel is currently compiled for this session's expression.</summary>
    public readonly bool HasSimdBatchKernel => _session.HasSimdBatchKernel;

    /// <summary>Indicates whether a native SIMD batch kernel is compiled or eligible for lazy compilation.</summary>
    public readonly bool CanCompileSimdBatchKernel => _session.CanCompileSimdBatchKernel;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate()
    {
        if (_variableCount != 0) ThrowVariableCountMismatch(_variableCount, 0);
        return InvokeDirect(0, 0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(double arg0)
    {
        if (_variableCount != 1) ThrowVariableCountMismatch(_variableCount, 1);
        return InvokeDirect(arg0, 0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(double arg0, double arg1)
    {
        if (_variableCount != 2) ThrowVariableCountMismatch(_variableCount, 2);
        return InvokeDirect(arg0, arg1, 0, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(double arg0, double arg1, double arg2)
    {
        if (_variableCount != 3) ThrowVariableCountMismatch(_variableCount, 3);
        return InvokeDirect(arg0, arg1, arg2, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(double arg0, double arg1, double arg2, double arg3)
    {
        if (_variableCount != 4) ThrowVariableCountMismatch(_variableCount, 4);
        return InvokeDirect(arg0, arg1, arg2, arg3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(ReadOnlySpan<double> values)
    {
        if (values.Length < _variableCount) ThrowVariableCountMismatch(_variableCount, values.Length);

        if (_usesBufferParameters)
        {
            return !_usesVariadicScratchStack
                ? _session.InvokeF64WithDoubles(values)
                : InvokeBufferWithVariadicReset(values);
        }

        return _variableCount switch
        {
            0 => InvokeDirect(0, 0, 0, 0),
            1 => InvokeDirect(values[0], 0, 0, 0),
            2 => InvokeDirect(values[0], values[1], 0, 0),
            3 => InvokeDirect(values[0], values[1], values[2], 0),
            _ => InvokeDirect(values[0], values[1], values[2], values[3]),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean() => Evaluate() != 0.0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(double arg0) => Evaluate(arg0) != 0.0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(double arg0, double arg1) => Evaluate(arg0, arg1) != 0.0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(double arg0, double arg1, double arg2) => Evaluate(arg0, arg1, arg2) != 0.0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(double arg0, double arg1, double arg2, double arg3) => Evaluate(arg0, arg1, arg2, arg3) != 0.0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CalcValue EvaluateValue(double arg0, double arg1, double arg2)
        => Wrap(Evaluate(arg0, arg1, arg2));

    private CalcValue Wrap(double v) => _fastResultKind switch
    {
        CalcValueKind.Boolean => CalcValue.FromBoolean(v != 0.0),
        CalcValueKind.Integer => CalcValue.FromInt64((long)v),
        _ => CalcValue.FromDouble(v),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double InvokeDirect(double a0, double a1, double a2, double a3)
        => !_usesVariadicScratchStack
            ? _session.InvokeF64(a0, a1, a2, a3)
            : InvokeDirectWithVariadicReset(a0, a1, a2, a3);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeDirectWithVariadicReset(double a0, double a1, double a2, double a3)
    {
        try { return _session.InvokeF64(a0, a1, a2, a3); }
        catch { VariadicArgStack.Current.Reset(); throw; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private double InvokeBufferWithVariadicReset(ReadOnlySpan<double> values)
    {
        try { return _session.InvokeF64WithDoubles(values); }
        catch { VariadicArgStack.Current.Reset(); throw; }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowVariableCountMismatch(int expected, int provided)
        => throw new MathEvaluationException($"Expression expects {expected} variable(s), but {provided} were provided.");

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// Reusable, pre-bound evaluator for a <see cref="CompiledExpression"/> that stores variable slots
/// (of any Tier-1 type) and runtime custom operation delegates for zero-allocation repeated evaluation.
/// Not thread-safe across concurrent mutations; create one per thread/worker if needed.
/// </summary>
public sealed class BoundExpressionEvaluator
{
    private CompiledExpression _expression;
    private readonly double[] _numericValues;
    private readonly CalcValue[] _calcValues;
    private Func<CalcValue>?[]? _lazyProviders;
    private readonly bool[] _assigned;
    private int _unassignedCount;
    private MathCallState? _callState;
    private DynamicEvalState? _dynamicState;
    private DynamicNativeFrame? _nativeFrame;
    private bool _hasAnyLazyProvider;
    private bool _useDynamic;

    internal BoundExpressionEvaluator(CompiledExpression expression)
    {
        _expression = expression;
        _useDynamic = expression.IsDynamic;
        int varCount = expression.VariableNamesArray.Length;
        _numericValues = varCount > 0 ? new double[varCount] : Array.Empty<double>();
        _calcValues = varCount > 0 ? new CalcValue[varCount] : Array.Empty<CalcValue>();
        _assigned = varCount > 0 ? new bool[varCount] : Array.Empty<bool>();
        _unassignedCount = varCount;

        if (_useDynamic)
        {
            if (expression.IsCooperativeDynamic)
            {
                _nativeFrame = new DynamicNativeFrame(varCount);
            }
            else
            {
                _dynamicState = new DynamicEvalState(varCount, expression.CustomFunctionsArray.Length);
            }
        }
        else if (expression.CustomFunctionsArray.Length > 0)
        {
            _callState = new MathCallState(expression.CustomFunctionsArray.Length);
        }

        if (expression.DefaultVariableArguments is { } defaults)
        {
            for (int i = 0; i < varCount; i++)
            {
                if (defaults[i] is { } def)
                {
                    SetVariableInternal(i, expression.VariableNamesArray[i], def);
                }
            }
        }
    }

    /// <summary>Sets a variable or custom operation argument by name.</summary>
    public BoundExpressionEvaluator Set(string name, MathArgument argument)
    {
        if (_expression.VariableIndexMap.TryGetValue(name, out int varIdx))
        {
            SetVariableInternal(varIdx, name, argument);
        }

        var customFns = _expression.CustomFunctionsArray;
        if (customFns.Length > 0)
        {
            bool matchedFn = false;
            for (int i = 0; i < customFns.Length; i++)
            {
                if (_expression.Comparer.Equals(customFns[i].Name, name))
                {
                    if (!_useDynamic && argument.IsDynamicFunction)
                    {
                        UpgradeToDynamic();
                    }

                    if (_useDynamic)
                    {
                        _dynamicState!.Functions[customFns[i].SlotIndex] = argument;
                    }
                    else
                    {
                        _callState!.Functions[customFns[i].SlotIndex] = argument;
                    }

                    matchedFn = true;
                }
            }

            _ = matchedFn;
        }

        return this;
    }

    /// <summary>Sets a numeric variable directly by positional index (zero dictionary lookup).</summary>
    public BoundExpressionEvaluator SetVariable(int index, double value)
    {
        var cv = CalcValue.FromDouble(value);
        _numericValues[index] = value;
        _calcValues[index] = cv;
        _nativeFrame?.SetVariable(index, cv);
        if (_lazyProviders is not null) _lazyProviders[index] = null;
        MarkAssigned(index);
        return this;
    }

    /// <summary>Sets a typed <see cref="CalcValue"/> variable directly by positional index.</summary>
    public BoundExpressionEvaluator SetVariable(int index, CalcValue value)
    {
        if (!_useDynamic
            && (value.Kind is CalcValueKind.Null or CalcValueKind.String or CalcValueKind.DateTime or CalcValueKind.Duration
                || (value.Kind == CalcValueKind.Integer && (value.RawBits > (1L << 53) || value.RawBits < -(1L << 53)))))
        {
            UpgradeToDynamic();
        }

        _calcValues[index] = value;
        _nativeFrame?.SetVariable(index, value);
        if (!_useDynamic)
        {
            _numericValues[index] = value.AsDouble();
        }

        if (_lazyProviders is not null) _lazyProviders[index] = null;
        MarkAssigned(index);
        return this;
    }

    /// <summary>Evaluates the expression and returns the numeric <see cref="double"/> result.</summary>
    public double Evaluate()
    {
        if (_useDynamic)
        {
            return EvaluateValue().AsDouble();
        }

        if (_unassignedCount != 0)
        {
            ThrowUnassignedVariable();
        }

        int varCount = _numericValues.Length;
        if (_hasAnyLazyProvider && _lazyProviders is not null)
        {
            for (int i = 0; i < varCount; i++)
            {
                if (_lazyProviders[i] is { } provider)
                {
                    var val = provider();
                    _calcValues[i] = val;
                    _numericValues[i] = val.AsDouble();
                }
            }
        }

        if (_expression.UsesBufferParameters)
        {
            return _expression.InvokeBuffer(_numericValues, _callState);
        }

        return varCount switch
        {
            0 => _expression.InvokeDirect(0, 0, 0, 0, _callState),
            1 => _expression.InvokeDirect(_numericValues[0], 0, 0, 0, _callState),
            2 => _expression.InvokeDirect(_numericValues[0], _numericValues[1], 0, 0, _callState),
            3 => _expression.InvokeDirect(_numericValues[0], _numericValues[1], _numericValues[2], 0, _callState),
            _ => _expression.InvokeDirect(_numericValues[0], _numericValues[1], _numericValues[2], _numericValues[3], _callState),
        };
    }

    /// <summary>Evaluates the expression and returns the typed <see cref="CalcValue"/> result.</summary>
    public CalcValue EvaluateValue()
    {
        if (!_useDynamic)
        {
            return _expression.WrapFastResult(Evaluate());
        }

        if (_unassignedCount != 0)
        {
            ThrowUnassignedVariable();
        }

        if (_nativeFrame is { } frame)
        {
            if (_hasAnyLazyProvider && _lazyProviders is not null)
            {
                RefreshLazyProvidersToFrame(frame);
            }

            return _expression.InvokeCooperativeValue(frame);
        }

        int varCount = _calcValues.Length;
        var state = _dynamicState!;
        state.ResetForCall();

        for (int i = 0; i < varCount; i++)
        {
            if (_hasAnyLazyProvider && _lazyProviders is not null && _lazyProviders[i] is { } provider)
            {
                _calcValues[i] = provider();
            }

            state.SetVariable(i, _calcValues[i]);
        }

        return _expression.InvokeDynamic(state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean()
    {
        if (_nativeFrame is { } frame && !_hasAnyLazyProvider && _unassignedCount == 0)
        {
            return _expression.InvokeCooperativeBoolean(frame);
        }

        return EvaluateValue().AsBoolean();
    }

    public string EvaluateString() => EvaluateValue().AsString();
    public long EvaluateInt64() => EvaluateValue().AsInt64();
    public DateTime EvaluateDateTime() => EvaluateValue().AsDateTime();
    public TimeSpan EvaluateTimeSpan() => EvaluateValue().AsTimeSpan();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkAssigned(int index)
    {
        if (!_assigned[index])
        {
            _assigned[index] = true;
            _unassignedCount--;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefreshLazyProvidersToFrame(DynamicNativeFrame frame)
    {
        for (int i = 0; i < _calcValues.Length; i++)
        {
            if (_lazyProviders![i] is { } provider)
            {
                var val = provider();
                _calcValues[i] = val;
                frame.SetVariable(i, val);
            }
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowUnassignedVariable()
    {
        for (int i = 0; i < _assigned.Length; i++)
        {
            if (!_assigned[i])
            {
                throw new MathEvaluationException(
                    $"Variable '{_expression.VariableNamesArray[i]}' has not been assigned on this evaluator.");
            }
        }

        throw new MathEvaluationException("One or more variables have not been assigned on this evaluator.");
    }

    private void SetVariableInternal(int varIdx, string name, MathArgument argument)
    {
        if (argument.IsValue)
        {
            if (!_useDynamic && argument.IsDynamicValue)
            {
                UpgradeToDynamic();
            }

            _calcValues[varIdx] = argument.RawValue;
            _nativeFrame?.SetVariable(varIdx, argument.RawValue);
            if (!_useDynamic)
            {
                _numericValues[varIdx] = argument.RawValue.AsDouble();
            }

            if (_lazyProviders is not null) _lazyProviders[varIdx] = null;
        }
        else if (argument.Kind is MathArgumentKind.Func0 or MathArgumentKind.Variadic or MathArgumentKind.CalcFunc0 or MathArgumentKind.CalcVariadic)
        {
            if (!_useDynamic && argument.IsDynamicFunction)
            {
                UpgradeToDynamic();
            }

            var captured = argument;
            string capturedName = name;
            _lazyProviders ??= new Func<CalcValue>?[_calcValues.Length];
            _lazyProviders[varIdx] = () => captured.ResolveCalcValue(capturedName);
            _hasAnyLazyProvider = true;
        }
        else
        {
            throw new MathEvaluationException(
                $"Argument '{name}' is a function of arity {argument.Arity} and cannot be assigned to variable '{name}'.");
        }

        MarkAssigned(varIdx);
    }

    private void UpgradeToDynamic()
    {
        if (_useDynamic) return;

        var dynamicExpr = _expression.GetOrCreateDynamicFallback();
        int varCount = dynamicExpr.VariableNamesArray.Length;

        if (dynamicExpr.IsCooperativeDynamic)
        {
            var frame = new DynamicNativeFrame(varCount);
            for (int i = 0; i < varCount; i++)
            {
                if (_assigned[i])
                {
                    frame.SetVariable(i, _calcValues[i]);
                }
            }
            _nativeFrame = frame;
        }
        else
        {
            var state = new DynamicEvalState(varCount, dynamicExpr.CustomFunctionsArray.Length);
            if (_callState is not null)
            {
                int len = Math.Min(_callState.Functions.Length, state.Functions.Length);
                for (int i = 0; i < len; i++)
                {
                    state.Functions[i] = _callState.Functions[i];
                }
            }
            _dynamicState = state;
        }

        _expression = dynamicExpr;
        _callState = null;
        _useDynamic = true;
    }
}
