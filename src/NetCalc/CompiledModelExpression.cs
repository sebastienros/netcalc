using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Runtime;
using NetCalc.Ast;
using NetCalc.Compilation;

namespace NetCalc;

/// <summary>
/// A compiled, thread-safe, disposable NetCalc expression bound directly to an unmanaged struct
/// <typeparamref name="TStruct"/> via MicroJit 0.4.2 Phase 1 direct struct and span accessors.
/// </summary>
public sealed class CompiledStructExpression<TStruct> : IDisposable
    where TStruct : unmanaged
{
    private const byte AbiDirectF64 = 0;
    private const byte AbiDirectI32Bool = 1;
    private const byte AbiDirectI64 = 2;
    private const byte AbiStatusAndBits = 3;

    private readonly MathNode _foldedAst;
    private readonly MathStructModelSchema<TStruct> _schema;
    private readonly MathCompileOptions _options;
    private readonly ModelTypeInfo _resultType;
    private readonly byte _abi;
    private readonly CompiledModule _module;
    private readonly CompiledFunction _evalFn;

    private readonly object _batchLock = new();
    private CompiledModule? _batchDoubleModule;
    private CompiledFunction? _batchDoubleFn;
    private CompiledModule? _batchBoolModule;
    private CompiledFunction? _batchBoolFn;
    private CompiledModule? _sumModule;
    private CompiledFunction? _sumFn;
    private CompiledModule? _countModule;
    private CompiledFunction? _countFn;
    private int _disposed;

    internal CompiledStructExpression(
        string expression,
        MathNode foldedAst,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options,
        ModelTypeInfo resultType,
        byte abi,
        CompiledModule module,
        CompiledFunction evalFn)
    {
        Expression = expression;
        _foldedAst = foldedAst;
        _schema = schema;
        _options = options;
        _resultType = resultType;
        _abi = abi;
        _module = module;
        _evalFn = evalFn;
    }

    public string Expression { get; }
    public JitBackendKind ActiveBackend => _module.ActiveBackend;
    public int MachineCodeBytes => _module.MachineCodeBytes;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(in TStruct model)
    {
        ThrowIfDisposed();
        if (_abi == AbiDirectF64)
        {
            return _evalFn.InvokeF64WithReadOnlyStruct(in model);
        }

        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Integer)
        {
            return _evalFn.InvokeWithReadOnlyStruct(in model);
        }

        if (_abi == AbiDirectI32Bool)
        {
            int r = (int)_evalFn.InvokeWithReadOnlyStruct(in model);
            return r >= 0 ? (r != 0 ? 1.0 : 0.0) : EvaluateManaged(in model).AsDouble();
        }

        return EvaluateValue(in model).AsDouble();
    }

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a <see cref="bool"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(in TStruct model)
    {
        ThrowIfDisposed();
        if (_abi == AbiDirectI32Bool)
        {
            int r = (int)_evalFn.InvokeWithReadOnlyStruct(in model);
            return r >= 0 ? r != 0 : EvaluateManaged(in model).AsBoolean();
        }

        return EvaluateValue(in model).AsBoolean();
    }

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a <see cref="long"/>.</summary>
    public long EvaluateInt64(in TStruct model)
    {
        ThrowIfDisposed();
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Integer)
        {
            return _evalFn.InvokeWithReadOnlyStruct(in model);
        }

        return EvaluateValue(in model).AsInt64();
    }

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a <see cref="DateTime"/>.</summary>
    public DateTime EvaluateDateTime(in TStruct model)
    {
        ThrowIfDisposed();
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.DateTime)
        {
            return new DateTime(_evalFn.InvokeWithReadOnlyStruct(in model), DateTimeKind.Utc);
        }

        return EvaluateValue(in model).AsDateTime();
    }

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a <see cref="TimeSpan"/>.</summary>
    public TimeSpan EvaluateTimeSpan(in TStruct model)
    {
        ThrowIfDisposed();
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Duration)
        {
            return new TimeSpan(_evalFn.InvokeWithReadOnlyStruct(in model));
        }

        return EvaluateValue(in model).AsTimeSpan();
    }

    /// <summary>Evaluates this expression against a single <typeparamref name="TStruct"/> and returns a typed <see cref="CalcValue"/>.</summary>
    public CalcValue EvaluateValue(in TStruct model)
    {
        ThrowIfDisposed();
        switch (_abi)
        {
            case AbiDirectF64:
                return CalcValue.FromDouble(_evalFn.InvokeF64WithReadOnlyStruct(in model));

            case AbiDirectI32Bool:
            {
                int r = (int)_evalFn.InvokeWithReadOnlyStruct(in model);
                return r >= 0 ? CalcValue.FromBoolean(r != 0) : EvaluateManaged(in model);
            }

            case AbiDirectI64:
            {
                long raw = _evalFn.InvokeWithReadOnlyStruct(in model);
                return WrapRaw(_resultType.Type, raw);
            }

            default:
            {
                Span<long> outSlot = stackalloc long[1];
                int status = (int)_evalFn.InvokeWithReadAndWriteSpans(MemoryMarshal.CreateReadOnlySpan(in model, 1), outSlot);
                if (status < 0)
                {
                    return EvaluateManaged(in model);
                }

                return status == 0 ? CalcValue.Null : WrapRaw(_resultType.Type, outSlot[0]);
            }
        }
    }

    /// <summary>
    /// Opens a stack-allocated <see cref="MathStructSession{TStruct}"/> that amortizes MicroJit lease
    /// acquisition for zero-CAS repeated single-struct evaluations.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public MathStructSession<TStruct> CreateSession()
    {
        ThrowIfDisposed();
        return new MathStructSession<TStruct>(this, _evalFn.CreateSession(), _abi, _resultType);
    }

    /// <summary>
    /// Evaluates this expression across a contiguous <see cref="ReadOnlySpan{T}"/> of <typeparamref name="TStruct"/>
    /// in a single 4×-unrolled native MicroJit loop, writing <see cref="double"/> results into <paramref name="results"/>
    /// with zero heap allocations.
    /// </summary>
    public void EvaluateBatch(ReadOnlySpan<TStruct> models, Span<double> results)
    {
        ThrowIfDisposed();
        int count = models.Length;
        if (results.Length < count)
        {
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({count}).", nameof(results));
        }

        if (count == 0) return;
        var fn = GetOrCompileBatchDouble();
        var dst = results[..count];
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithReadAndWriteSpans(models, dst, start, count);
            if (rc == 0) return;
            int bailIdx = -rc - 1;
            dst[bailIdx] = EvaluateManaged(in models[bailIdx]).AsDouble();
            start = bailIdx + 1;
        }
    }

    /// <summary>
    /// Evaluates this boolean expression across a contiguous <see cref="ReadOnlySpan{T}"/> of <typeparamref name="TStruct"/>
    /// in a single 4×-unrolled native MicroJit loop, writing <see cref="bool"/> results into <paramref name="results"/>.
    /// </summary>
    public void EvaluateBatchBoolean(ReadOnlySpan<TStruct> models, Span<bool> results)
    {
        ThrowIfDisposed();
        int count = models.Length;
        if (results.Length < count)
        {
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input length ({count}).", nameof(results));
        }

        if (count == 0) return;
        var fn = GetOrCompileBatchBool();
        var dstBytes = MemoryMarshal.AsBytes(results[..count]);
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithReadAndWriteSpans(models, dstBytes, start, count);
            if (rc == 0) return;
            int bailIdx = -rc - 1;
            results[bailIdx] = EvaluateManaged(in models[bailIdx]).AsBoolean();
            start = bailIdx + 1;
        }
    }

    /// <summary>
    /// Evaluates and sums this numeric expression across all elements in <paramref name="models"/>
    /// inside a single 4×-unrolled native loop with zero allocations and no intermediate result buffer.
    /// </summary>
    public double Sum(ReadOnlySpan<TStruct> models)
    {
        ThrowIfDisposed();
        int count = models.Length;
        if (count == 0) return 0.0;
        var fn = GetOrCompileSum();
        Span<double> acc = stackalloc double[1];
        acc[0] = 0.0;
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithReadAndWriteSpans(models, acc, start, count);
            if (rc == 0) return acc[0];
            int bailIdx = -rc - 1;
            acc[0] += EvaluateManaged(in models[bailIdx]).AsDouble();
            start = bailIdx + 1;
        }

        return acc[0];
    }

    /// <summary>
    /// Counts how many elements in <paramref name="models"/> satisfy this boolean predicate
    /// inside a single 4×-unrolled native loop with zero allocations.
    /// </summary>
    public int CountMatches(ReadOnlySpan<TStruct> models)
    {
        ThrowIfDisposed();
        int count = models.Length;
        if (count == 0) return 0;
        var fn = GetOrCompileCountMatches();
        int total = 0;
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithReadOnlySpan(models, start, count);
            if (rc >= 0) return total + rc;
            int bailIdx = -rc - 1;
            // Re-run prefix safely? No, rc < 0 means elements [start..bailIdx-1] were already counted only inside the loop,
            // so evaluate bailIdx and use exact count via prefix when bailout occurs.
            total = 0;
            for (int i = 0; i < bailIdx; i++)
            {
                if (EvaluateBoolean(in models[i])) total++;
            }
            if (EvaluateManaged(in models[bailIdx]).IsTruthy()) total++;
            start = bailIdx + 1;
        }

        return total;
    }

    /// <summary>Waits for any background adaptive tier-up compilations on this expression to finish.</summary>
    public async Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _module.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (_batchDoubleModule is { } bm1) await bm1.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (_batchBoolModule is { } bm2) await bm2.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (_sumModule is { } bm3) await bm3.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (_countModule is { } bm4) await bm4.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
    }

    internal CalcValue EvaluateManaged(in TStruct model)
        => ModelIrCompiler.EvaluateStructManaged(_foldedAst, in model, _schema);

    internal static CalcValue WrapRaw(ModelValType type, long raw) => type switch
    {
        ModelValType.Boolean => CalcValue.FromBoolean(raw != 0),
        ModelValType.Integer => CalcValue.FromInt64(raw),
        ModelValType.Number => CalcValue.FromRaw(CalcValueKind.Number, raw, null),
        ModelValType.DateTime => CalcValue.FromRaw(CalcValueKind.DateTime, raw, null),
        ModelValType.Duration => CalcValue.FromRaw(CalcValueKind.Duration, raw, null),
        _ => CalcValue.Null,
    };

    private CompiledFunction GetOrCompileBatchDouble()
    {
        if (Volatile.Read(ref _batchDoubleModule) is not null) return _batchDoubleFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_batchDoubleModule is not null) return _batchDoubleFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileStructBatchDouble(_foldedAst, _schema, _options);
            _batchDoubleFn = fn;
            Volatile.Write(ref _batchDoubleModule, mod);
            return fn;
        }
    }

    private CompiledFunction GetOrCompileBatchBool()
    {
        if (Volatile.Read(ref _batchBoolModule) is not null) return _batchBoolFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_batchBoolModule is not null) return _batchBoolFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileStructBatchBool(_foldedAst, _schema, _options);
            _batchBoolFn = fn;
            Volatile.Write(ref _batchBoolModule, mod);
            return fn;
        }
    }

    private CompiledFunction GetOrCompileSum()
    {
        if (Volatile.Read(ref _sumModule) is not null) return _sumFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_sumModule is not null) return _sumFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileStructSum(_foldedAst, _schema, _options);
            _sumFn = fn;
            Volatile.Write(ref _sumModule, mod);
            return fn;
        }
    }

    private CompiledFunction GetOrCompileCountMatches()
    {
        if (Volatile.Read(ref _countModule) is not null) return _countFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_countModule is not null) return _countFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileStructCountMatches(_foldedAst, _schema, _options);
            _countFn = fn;
            Volatile.Write(ref _countModule, mod);
            return fn;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _module.Dispose();
        lock (_batchLock)
        {
            _batchDoubleModule?.Dispose();
            _batchBoolModule?.Dispose();
            _sumModule?.Dispose();
            _countModule?.Dispose();
            _batchDoubleModule = null;
            _batchBoolModule = null;
            _sumModule = null;
            _countModule = null;
            _batchDoubleFn = null;
            _batchBoolFn = null;
            _sumFn = null;
            _countFn = null;
        }
    }
}

/// <summary>
/// Stack-allocated zero-CAS session for repeated single-struct evaluations on a
/// <see cref="CompiledStructExpression{TStruct}"/>.
/// </summary>
public ref struct MathStructSession<TStruct>
    where TStruct : unmanaged
{
    private readonly CompiledStructExpression<TStruct> _owner;
    private ExecutionSession _session;
    private readonly byte _abi;
    private readonly ModelTypeInfo _resultType;

    internal MathStructSession(
        CompiledStructExpression<TStruct> owner,
        ExecutionSession session,
        byte abi,
        ModelTypeInfo resultType)
    {
        _owner = owner;
        _session = session;
        _abi = abi;
        _resultType = resultType;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(in TStruct model)
    {
        if (_abi == 0) // DirectF64
        {
            return _session.InvokeF64WithReadOnlyStruct(in model);
        }

        if (_abi == 2 && _resultType.Type == ModelValType.Integer)
        {
            return _session.InvokeWithReadOnlyStruct(in model);
        }

        return EvaluateValue(in model).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(in TStruct model)
    {
        if (_abi == 1) // DirectI32Bool
        {
            int r = (int)_session.InvokeWithReadOnlyStruct(in model);
            return r >= 0 ? r != 0 : _owner.EvaluateManaged(in model).AsBoolean();
        }

        return EvaluateValue(in model).AsBoolean();
    }

    public CalcValue EvaluateValue(in TStruct model)
    {
        switch (_abi)
        {
            case 0:
                return CalcValue.FromDouble(_session.InvokeF64WithReadOnlyStruct(in model));
            case 1:
            {
                int r = (int)_session.InvokeWithReadOnlyStruct(in model);
                return r >= 0 ? CalcValue.FromBoolean(r != 0) : _owner.EvaluateManaged(in model);
            }
            case 2:
                return CompiledStructExpression<TStruct>.WrapRaw(_resultType.Type, _session.InvokeWithReadOnlyStruct(in model));
            default:
            {
                Span<long> outSlot = stackalloc long[1];
                int status = (int)_session.InvokeWithReadAndWriteSpans(MemoryMarshal.CreateReadOnlySpan(in model, 1), outSlot);
                if (status < 0) return _owner.EvaluateManaged(in model);
                return status == 0 ? CalcValue.Null : CompiledStructExpression<TStruct>.WrapRaw(_resultType.Type, outSlot[0]);
            }
        }
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// A compiled, thread-safe, disposable NetCalc expression bound directly to a managed class,
/// object graph, embedded-struct container, or polymorphic interface/base type <typeparamref name="TModel"/>
/// via MicroJit 0.4.2 Phases 2–4 cooperative-GC <see cref="MicroJit.Ir.IrType.ObjPtr"/> accessors,
/// guarded devirtualization (GDV), tiered inline caches, and GC write-barrier object stores.
/// </summary>
public sealed class CompiledObjectExpression<TModel> : IDisposable
    where TModel : class
{
    private const byte AbiDirectF64 = 0;
    private const byte AbiDirectI32Bool = 1;
    private const byte AbiDirectI64 = 2;
    private const byte AbiDirectStringObj = 3;
    private const byte AbiSentinelObject = 4;
    private const byte AbiStatusAndOutBytes = 5;

    private readonly MathNode _foldedAst;
    private readonly MathClassModelSchema<TModel> _schema;
    private readonly MathCompileOptions _options;
    private readonly ModelTypeInfo _resultType;
    private readonly byte _abi;
    private readonly object[] _constObjects;
    private readonly Dictionary<string, int> _constStringMap;
    private readonly CompiledModule _module;
    private readonly CompiledFunction _evalFn;

    private readonly object _batchLock = new();
    private CompiledModule? _batchDoubleModule;
    private CompiledFunction? _batchDoubleFn;
    private CompiledModule? _batchBoolModule;
    private CompiledFunction? _batchBoolFn;
    private CompiledModule? _batchStringModule;
    private CompiledFunction? _batchStringFn;
    private bool _batchStringUsesEnvelope;
    private CompiledModule? _sumModule;
    private CompiledFunction? _sumFn;
    private CompiledModule? _countModule;
    private CompiledFunction? _countFn;
    private int _disposed;

    internal CompiledObjectExpression(
        string expression,
        MathNode foldedAst,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options,
        ModelTypeInfo resultType,
        byte abi,
        object[] constObjects,
        Dictionary<string, int> constStringMap,
        CompiledModule module,
        CompiledFunction evalFn)
    {
        Expression = expression;
        _foldedAst = foldedAst;
        _schema = schema;
        _options = options;
        _resultType = resultType;
        _abi = abi;
        _constObjects = constObjects;
        _constStringMap = constStringMap;
        _module = module;
        _evalFn = evalFn;
    }

    public string Expression { get; }
    public JitBackendKind ActiveBackend => _module.ActiveBackend;
    public int MachineCodeBytes => _module.MachineCodeBytes;
    public bool IsPolymorphic => _schema.IsPolymorphic;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Gets the total number of Phase 3 inline-cache miss-triggered deoptimization re-specializations
    /// performed across the compiled functions of this expression.
    /// </summary>
    public long DeoptCount
    {
        get
        {
            ThrowIfDisposed();
            long total = _evalFn.DeoptCount;
            if (Volatile.Read(ref _batchDoubleModule) is not null && _batchDoubleFn is { } f1) total += f1.DeoptCount;
            if (Volatile.Read(ref _batchBoolModule) is not null && _batchBoolFn is { } f2) total += f2.DeoptCount;
            if (Volatile.Read(ref _batchStringModule) is not null && _batchStringFn is { } f3) total += f3.DeoptCount;
            if (Volatile.Read(ref _sumModule) is not null && _sumFn is { } f4) total += f4.DeoptCount;
            if (Volatile.Read(ref _countModule) is not null && _countFn is { } f5) total += f5.DeoptCount;
            return total;
        }
    }

    /// <summary>
    /// Gets the total number of Phase 3 type-profiling sites registered across this expression's compiled modules.
    /// </summary>
    public int TypeProfileSiteCount
    {
        get
        {
            ThrowIfDisposed();
            int total = _module.TypeProfileSiteCount;
            if (Volatile.Read(ref _batchDoubleModule) is { } m1) total += m1.TypeProfileSiteCount;
            if (Volatile.Read(ref _batchBoolModule) is { } m2) total += m2.TypeProfileSiteCount;
            if (Volatile.Read(ref _batchStringModule) is { } m3) total += m3.TypeProfileSiteCount;
            if (Volatile.Read(ref _sumModule) is { } m4) total += m4.TypeProfileSiteCount;
            if (Volatile.Read(ref _countModule) is { } m5) total += m5.TypeProfileSiteCount;
            return total;
        }
    }

    /// <summary>
    /// Returns live Phase 3 polymorphic type-profile snapshots collected across this expression's compiled modules.
    /// </summary>
    public TypeProfileSnapshot[] GetTypeProfiles()
    {
        ThrowIfDisposed();
        var list = new List<TypeProfileSnapshot>();
        AppendProfiles(_module, list);
        AppendProfiles(Volatile.Read(ref _batchDoubleModule), list);
        AppendProfiles(Volatile.Read(ref _batchBoolModule), list);
        AppendProfiles(Volatile.Read(ref _batchStringModule), list);
        AppendProfiles(Volatile.Read(ref _sumModule), list);
        AppendProfiles(Volatile.Read(ref _countModule), list);
        return list.ToArray();
    }

    private static void AppendProfiles(CompiledModule? module, List<TypeProfileSnapshot> target)
    {
        if (module is null || module.TypeProfileSiteCount == 0) return;
        target.AddRange(module.GetTypeProfiles());
    }

    /// <summary>Evaluates this expression directly against live managed object <paramref name="model"/> and returns a <see cref="double"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectF64)
        {
            return _evalFn.InvokeF64WithObject(model);
        }

        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Integer)
        {
            return _evalFn.InvokeI64WithObject(model);
        }

        if (_abi == AbiDirectI32Bool)
        {
            int r = _evalFn.InvokeI32WithObject(model);
            return r >= 0 ? (r != 0 ? 1.0 : 0.0) : EvaluateManaged(model).AsDouble();
        }

        return EvaluateValue(model).AsDouble();
    }

    /// <summary>Evaluates this expression directly against live managed object <paramref name="model"/> and returns a <see cref="bool"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectI32Bool)
        {
            int r = _evalFn.InvokeI32WithObject(model);
            return r >= 0 ? r != 0 : EvaluateManaged(model).AsBoolean();
        }

        return EvaluateValue(model).AsBoolean();
    }

    /// <summary>Evaluates this string expression directly against live managed object <paramref name="model"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string? EvaluateString(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectStringObj)
        {
            return _evalFn.InvokeObjectWithObject<string>(model);
        }

        if (_abi == AbiSentinelObject)
        {
            object? res = _evalFn.InvokeObjectWithObjects<object>(model, _constObjects);
            if (ReferenceEquals(res, ModelIrCompiler.BailoutSentinel))
            {
                var managed = EvaluateManaged(model);
                return managed.IsNull ? null : managed.AsString();
            }
            return (string?)res;
        }

        var v = EvaluateValue(model);
        return v.IsNull ? null : v.AsString();
    }

    public long EvaluateInt64(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Integer)
        {
            return _evalFn.InvokeI64WithObject(model);
        }

        return EvaluateValue(model).AsInt64();
    }

    public DateTime EvaluateDateTime(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.DateTime)
        {
            return new DateTime(_evalFn.InvokeI64WithObject(model), DateTimeKind.Utc);
        }

        return EvaluateValue(model).AsDateTime();
    }

    public TimeSpan EvaluateTimeSpan(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == AbiDirectI64 && _resultType.Type == ModelValType.Duration)
        {
            return new TimeSpan(_evalFn.InvokeI64WithObject(model));
        }

        return EvaluateValue(model).AsTimeSpan();
    }

    /// <summary>Evaluates this expression directly against <paramref name="model"/> and returns a typed <see cref="CalcValue"/>.</summary>
    public CalcValue EvaluateValue(TModel model)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(model);
        switch (_abi)
        {
            case AbiDirectF64:
                return CalcValue.FromDouble(_evalFn.InvokeF64WithObject(model));

            case AbiDirectI32Bool:
            {
                int r = _evalFn.InvokeI32WithObject(model);
                return r >= 0 ? CalcValue.FromBoolean(r != 0) : EvaluateManaged(model);
            }

            case AbiDirectI64:
                return WrapRaw(_resultType.Type, _evalFn.InvokeI64WithObject(model));

            case AbiDirectStringObj:
                return CalcValue.FromString(_evalFn.InvokeObjectWithObject<string>(model));

            case AbiSentinelObject:
            {
                object? res = _evalFn.InvokeObjectWithObjects<object>(model, _constObjects);
                return ReferenceEquals(res, ModelIrCompiler.BailoutSentinel)
                    ? EvaluateManaged(model)
                    : CalcValue.FromString((string?)res);
            }

            default:
            {
                Span<long> outSlot = stackalloc long[1];
                int status = (int)_evalFn.InvokeWithBytesAndObject(MemoryMarshal.AsBytes(outSlot), model);
                if (status < 0)
                {
                    return EvaluateManaged(model);
                }

                return status == 0 ? CalcValue.Null : WrapRaw(_resultType.Type, outSlot[0]);
            }
        }
    }

    /// <summary>
    /// Opens a stack-allocated <see cref="MathObjectSession{TModel}"/> for zero-CAS repeated single-object evaluations.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public MathObjectSession<TModel> CreateSession()
    {
        ThrowIfDisposed();
        return new MathObjectSession<TModel>(this, _evalFn.CreateSession(), _abi, _resultType, _constObjects);
    }

    /// <summary>
    /// Evaluates this numeric expression across all elements of <paramref name="models"/> in a single
    /// cooperative-GC native loop, writing <see cref="double"/> results into <paramref name="results"/> with zero allocations.
    /// </summary>
    public void EvaluateBatch(TModel[] models, Span<double> results)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(models);
        int count = models.Length;
        if (results.Length < count)
        {
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input array length ({count}).", nameof(results));
        }

        if (count == 0) return;
        var fn = GetOrCompileBatchDouble();
        var dstBytes = MemoryMarshal.AsBytes(results[..count]);
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithBytesAndObject(dstBytes, models, start, count);
            if (rc == 0) return;
            int bailIdx = -rc - 1;
            var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
            results[bailIdx] = EvaluateManaged(item).AsDouble();
            start = bailIdx + 1;
        }
    }

    /// <summary>
    /// Evaluates this boolean expression across all elements of <paramref name="models"/> in a single
    /// cooperative-GC native loop, writing <see cref="bool"/> results into <paramref name="results"/> with zero allocations.
    /// </summary>
    public void EvaluateBatchBoolean(TModel[] models, Span<bool> results)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(models);
        int count = models.Length;
        if (results.Length < count)
        {
            throw new ArgumentException($"Output span length ({results.Length}) must be at least input array length ({count}).", nameof(results));
        }

        if (count == 0) return;
        var fn = GetOrCompileBatchBool();
        var dstBytes = MemoryMarshal.AsBytes(results[..count]);
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithBytesAndObject(dstBytes, models, start, count);
            if (rc == 0) return;
            int bailIdx = -rc - 1;
            var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
            results[bailIdx] = EvaluateManaged(item).AsBoolean();
            start = bailIdx + 1;
        }
    }

    /// <summary>
    /// Evaluates this string expression across all elements of <paramref name="models"/> in a single
    /// cooperative-GC native loop, writing <see cref="string"/> references directly into <paramref name="results"/>
    /// via MicroJit 0.4.2 Phase 4 GC write-barrier <c>WindowStoreObj</c> with runtime CLR reference-array covariance checks.
    /// </summary>
    public void EvaluateBatchStrings(TModel[] models, string?[] results)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(results);
        int count = models.Length;
        if (results.Length < count)
        {
            throw new ArgumentException($"Output array length ({results.Length}) must be at least input array length ({count}).", nameof(results));
        }

        if (count == 0) return;
        if (_resultType.Type != ModelValType.String && _resultType.Type != ModelValType.Null)
        {
            throw new MathEvaluationException($"Expression returns '{_resultType.Type}', not String.");
        }

        if (!ClrObjectLayout.IsWriteBarrierSupported)
        {
            for (int i = 0; i < count; i++)
            {
                results[i] = EvaluateString(models[i]);
            }
            return;
        }

        var (fn, usesEnvelope) = GetOrCompileBatchStrings();
        int start = 0;
        if (usesEnvelope)
        {
            var env = ModelStringBatchEnvelope.RentThreadLocal();
            env.Models = models;
            env.ConstObjects = _constObjects;
            try
            {
                while (start < count)
                {
                    int rc = fn.InvokeI32WithObjects(env, results, start, count);
                    if (rc == 0) return;
                    int bailIdx = -rc - 1;
                    var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
                    var val = EvaluateManaged(item);
                    results[bailIdx] = val.IsNull ? null : val.AsString();
                    start = bailIdx + 1;
                }
            }
            finally
            {
                env.Models = null;
                env.ConstObjects = null;
            }
        }
        else
        {
            while (start < count)
            {
                int rc = fn.InvokeI32WithObjects(models, results, start, count);
                if (rc == 0) return;
                int bailIdx = -rc - 1;
                var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
                var val = EvaluateManaged(item);
                results[bailIdx] = val.IsNull ? null : val.AsString();
                start = bailIdx + 1;
            }
        }
    }

    /// <summary>
    /// Evaluates and sums this numeric expression across all elements of <paramref name="models"/> inside
    /// a single cooperative-GC native loop with zero allocations.
    /// </summary>
    public double Sum(TModel[] models)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(models);
        int count = models.Length;
        if (count == 0) return 0.0;
        var fn = GetOrCompileSum();
        Span<double> acc = stackalloc double[1];
        acc[0] = 0.0;
        var accBytes = MemoryMarshal.AsBytes(acc);
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithBytesAndObject(accBytes, models, start, count);
            if (rc == 0) return acc[0];
            int bailIdx = -rc - 1;
            var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
            acc[0] += EvaluateManaged(item).AsDouble();
            start = bailIdx + 1;
        }

        return acc[0];
    }

    /// <summary>
    /// Counts how many elements of <paramref name="models"/> satisfy this boolean predicate inside
    /// a single cooperative-GC native loop with zero allocations.
    /// </summary>
    public int CountMatches(TModel[] models)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(models);
        int count = models.Length;
        if (count == 0) return 0;
        var fn = GetOrCompileCountMatches();
        Span<int> acc = stackalloc int[1];
        acc[0] = 0;
        var accBytes = MemoryMarshal.AsBytes(acc);
        int start = 0;
        while (start < count)
        {
            int rc = (int)fn.InvokeWithBytesAndObject(accBytes, models, start, count);
            if (rc == 0) return acc[0];
            int bailIdx = -rc - 1;
            var item = models[bailIdx] ?? throw new ArgumentNullException(nameof(models), $"Element at index {bailIdx} is null.");
            if (EvaluateManaged(item).IsTruthy()) acc[0]++;
            start = bailIdx + 1;
        }

        return acc[0];
    }

    /// <summary>Waits for any background adaptive tier-up or inline-cache re-specialization tasks to finish.</summary>
    public async Task WaitForPendingTierUpsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _module.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _batchDoubleModule) is { } m1) await m1.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _batchBoolModule) is { } m2) await m2.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _batchStringModule) is { } m3) await m3.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _sumModule) is { } m4) await m4.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
        if (Volatile.Read(ref _countModule) is { } m5) await m5.WaitForPendingTierUpsAsync(cancellationToken).ConfigureAwait(false);
    }

    internal CalcValue EvaluateManaged(TModel model)
        => ModelIrCompiler.EvaluateObjectManaged(_foldedAst, model, _schema);

    internal static CalcValue WrapRaw(ModelValType type, long raw) => type switch
    {
        ModelValType.Boolean => CalcValue.FromBoolean(raw != 0),
        ModelValType.Integer => CalcValue.FromInt64(raw),
        ModelValType.Number => CalcValue.FromRaw(CalcValueKind.Number, raw, null),
        ModelValType.DateTime => CalcValue.FromRaw(CalcValueKind.DateTime, raw, null),
        ModelValType.Duration => CalcValue.FromRaw(CalcValueKind.Duration, raw, null),
        _ => CalcValue.Null,
    };

    private CompiledFunction GetOrCompileBatchDouble()
    {
        if (Volatile.Read(ref _batchDoubleModule) is not null) return _batchDoubleFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_batchDoubleModule is not null) return _batchDoubleFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileObjectBatchDouble(_foldedAst, _schema, _options);
            _batchDoubleFn = fn;
            Volatile.Write(ref _batchDoubleModule, mod);
            return fn;
        }
    }

    private CompiledFunction GetOrCompileBatchBool()
    {
        if (Volatile.Read(ref _batchBoolModule) is not null) return _batchBoolFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_batchBoolModule is not null) return _batchBoolFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileObjectBatchBool(_foldedAst, _schema, _options);
            _batchBoolFn = fn;
            Volatile.Write(ref _batchBoolModule, mod);
            return fn;
        }
    }

    private (CompiledFunction Fn, bool UsesEnvelope) GetOrCompileBatchStrings()
    {
        if (Volatile.Read(ref _batchStringModule) is not null) return (_batchStringFn!.Value, _batchStringUsesEnvelope);
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_batchStringModule is not null) return (_batchStringFn!.Value, _batchStringUsesEnvelope);
            var (mod, fn, usesEnvelope) =
                ModelIrCompiler.CompileObjectBatchStrings(_foldedAst, _schema, _constObjects, _constStringMap, _options);
            _batchStringFn = fn;
            _batchStringUsesEnvelope = usesEnvelope;
            Volatile.Write(ref _batchStringModule, mod);
            return (fn, usesEnvelope);
        }
    }

    private CompiledFunction GetOrCompileSum()
    {
        if (Volatile.Read(ref _sumModule) is not null) return _sumFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_sumModule is not null) return _sumFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileObjectSum(_foldedAst, _schema, _options);
            _sumFn = fn;
            Volatile.Write(ref _sumModule, mod);
            return fn;
        }
    }

    private CompiledFunction GetOrCompileCountMatches()
    {
        if (Volatile.Read(ref _countModule) is not null) return _countFn!.Value;
        lock (_batchLock)
        {
            ThrowIfDisposed();
            if (_countModule is not null) return _countFn!.Value;
            var (mod, fn) = ModelIrCompiler.CompileObjectCountMatches(_foldedAst, _schema, _options);
            _countFn = fn;
            Volatile.Write(ref _countModule, mod);
            return fn;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _module.Dispose();
        lock (_batchLock)
        {
            _batchDoubleModule?.Dispose();
            _batchBoolModule?.Dispose();
            _batchStringModule?.Dispose();
            _sumModule?.Dispose();
            _countModule?.Dispose();
            _batchDoubleModule = null;
            _batchBoolModule = null;
            _batchStringModule = null;
            _sumModule = null;
            _countModule = null;
            _batchDoubleFn = null;
            _batchBoolFn = null;
            _batchStringFn = null;
            _sumFn = null;
            _countFn = null;
        }
    }
}

/// <summary>
/// Stack-allocated zero-CAS session for repeated single-object evaluations on a
/// <see cref="CompiledObjectExpression{TModel}"/>.
/// </summary>
public ref struct MathObjectSession<TModel>
    where TModel : class
{
    private readonly CompiledObjectExpression<TModel> _owner;
    private ExecutionSession _session;
    private readonly byte _abi;
    private readonly ModelTypeInfo _resultType;
    private readonly object[] _constObjects;

    internal MathObjectSession(
        CompiledObjectExpression<TModel> owner,
        ExecutionSession session,
        byte abi,
        ModelTypeInfo resultType,
        object[] constObjects)
    {
        _owner = owner;
        _session = session;
        _abi = abi;
        _resultType = resultType;
        _constObjects = constObjects;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Evaluate(TModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == 0) return _session.InvokeF64WithObject(model);
        if (_abi == 2 && _resultType.Type == ModelValType.Integer) return _session.InvokeI64WithObject(model);
        if (_abi == 1)
        {
            int r = _session.InvokeI32WithObject(model);
            return r >= 0 ? (r != 0 ? 1.0 : 0.0) : _owner.EvaluateManaged(model).AsDouble();
        }
        return EvaluateValue(model).AsDouble();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EvaluateBoolean(TModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == 1)
        {
            int r = _session.InvokeI32WithObject(model);
            return r >= 0 ? r != 0 : _owner.EvaluateManaged(model).AsBoolean();
        }
        return EvaluateValue(model).AsBoolean();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public string? EvaluateString(TModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_abi == 3) return _session.InvokeObjectWithObject<string>(model);
        if (_abi == 4)
        {
            object? res = _session.InvokeObjectWithObjects<object>(model, _constObjects);
            if (ReferenceEquals(res, ModelIrCompiler.BailoutSentinel))
            {
                var managed = _owner.EvaluateManaged(model);
                return managed.IsNull ? null : managed.AsString();
            }
            return (string?)res;
        }
        var v = EvaluateValue(model);
        return v.IsNull ? null : v.AsString();
    }

    public CalcValue EvaluateValue(TModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        switch (_abi)
        {
            case 0: return CalcValue.FromDouble(_session.InvokeF64WithObject(model));
            case 1:
            {
                int r = _session.InvokeI32WithObject(model);
                return r >= 0 ? CalcValue.FromBoolean(r != 0) : _owner.EvaluateManaged(model);
            }
            case 2: return CompiledObjectExpression<TModel>.WrapRaw(_resultType.Type, _session.InvokeI64WithObject(model));
            case 3: return CalcValue.FromString(_session.InvokeObjectWithObject<string>(model));
            case 4:
            {
                object? res = _session.InvokeObjectWithObjects<object>(model, _constObjects);
                return ReferenceEquals(res, ModelIrCompiler.BailoutSentinel)
                    ? _owner.EvaluateManaged(model)
                    : CalcValue.FromString((string?)res);
            }
            default:
            {
                Span<long> outSlot = stackalloc long[1];
                int status = (int)_session.InvokeWithBytesAndObject(MemoryMarshal.AsBytes(outSlot), model);
                if (status < 0) return _owner.EvaluateManaged(model);
                return status == 0 ? CalcValue.Null : CompiledObjectExpression<TModel>.WrapRaw(_resultType.Type, outSlot[0]);
            }
        }
    }

    public void Dispose() => _session.Dispose();
}
