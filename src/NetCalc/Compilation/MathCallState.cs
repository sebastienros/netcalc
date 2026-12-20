namespace NetCalc.Compilation;

/// <summary>
/// Per-call managed state passed through MicroJit's <see cref="MicroJit.Runtime.ExecutionHost.CallState"/>
/// for numeric fast-path runtime custom function overrides.
/// </summary>
internal sealed class MathCallState
{
    public MathArgument?[] Functions { get; }

    public MathCallState(int customFunctionCount)
    {
        Functions = new MathArgument?[customFunctionCount];
    }

    public bool TryGetFunction(int slotIndex, out MathArgument argument)
    {
        if ((uint)slotIndex < (uint)Functions.Length && Functions[slotIndex] is { } fn)
        {
            argument = fn;
            return true;
        }

        argument = default;
        return false;
    }
}

/// <summary>
/// Immutable per-module constant pool stored in MicroJit's <see cref="MicroJit.Runtime.CompilationOptions.ModuleState"/>
/// for dynamic Tier-1 compiled expressions (constants indexed via bitwise negation <c>~index</c>).
/// </summary>
internal sealed class DynamicModuleState
{
    public CalcValue[] Constants { get; }

    public DynamicModuleState(CalcValue[] constants)
    {
        Constants = constants;
    }
}

/// <summary>
/// Reusable per-call value arena and custom function override state passed via
/// <see cref="MicroJit.Runtime.ExecutionHost.CallState"/> during dynamic Tier-1 expression execution.
/// Positive slot indices refer to runtime slots; negative indices (<c>~idx</c>) refer to
/// <see cref="DynamicModuleState.Constants"/>.
/// </summary>
internal sealed class DynamicEvalState
{
    private CalcValue[] _slots;
    private int _slotCount;
    private int[] _argStack;
    private int _argStackCount;

    public int VariableCount { get; }
    public MathArgument?[] Functions { get; }

    public DynamicEvalState(int variableCount, int customFunctionCount)
    {
        VariableCount = variableCount;
        int initialCapacity = Math.Max(16, variableCount + 16);
        _slots = new CalcValue[initialCapacity];
        _slotCount = variableCount;
        _argStack = Array.Empty<int>();
        _argStackCount = 0;
        Functions = customFunctionCount > 0 ? new MathArgument?[customFunctionCount] : Array.Empty<MathArgument?>();
    }

    public void ResetForCall()
    {
        _slotCount = VariableCount;
        _argStackCount = 0;
    }

    public void SetVariable(int index, CalcValue value)
    {
        _slots[index] = value;
    }

    public CalcValue GetValue(int slot, DynamicModuleState? moduleState)
    {
        if (slot < 0)
        {
            return moduleState!.Constants[~slot];
        }

        return _slots[slot];
    }

    public int StoreResult(CalcValue value)
    {
        int idx = _slotCount;
        if (idx >= _slots.Length)
        {
            Array.Resize(ref _slots, _slots.Length * 2);
        }

        _slots[idx] = value;
        _slotCount = idx + 1;
        return idx;
    }

    public bool TryGetFunction(int slotIndex, out MathArgument argument)
    {
        if ((uint)slotIndex < (uint)Functions.Length && Functions[slotIndex] is { } fn)
        {
            argument = fn;
            return true;
        }

        argument = default;
        return false;
    }

    public void PushSlot1(int s0)
    {
        EnsureArgStack(_argStackCount + 1);
        _argStack[_argStackCount++] = s0;
    }

    public void PushSlot2(int s0, int s1)
    {
        EnsureArgStack(_argStackCount + 2);
        _argStack[_argStackCount++] = s0;
        _argStack[_argStackCount++] = s1;
    }

    public void PushSlot3(int s0, int s1, int s2)
    {
        EnsureArgStack(_argStackCount + 3);
        _argStack[_argStackCount++] = s0;
        _argStack[_argStackCount++] = s1;
        _argStack[_argStackCount++] = s2;
    }

    public void PushSlot4(int s0, int s1, int s2, int s3)
    {
        EnsureArgStack(_argStackCount + 4);
        _argStack[_argStackCount++] = s0;
        _argStack[_argStackCount++] = s1;
        _argStack[_argStackCount++] = s2;
        _argStack[_argStackCount++] = s3;
    }

    public CalcValue[] PopValues(int count, DynamicModuleState? moduleState)
    {
        int start = _argStackCount - count;
        if (start < 0)
        {
            _argStackCount = 0;
            throw new MathEvaluationException("Internal dynamic argument stack underflow.");
        }

        var values = new CalcValue[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(_argStack[start + i], moduleState);
        }

        _argStackCount = start;
        return values;
    }

    public void PopValuesInto(Span<CalcValue> destination, DynamicModuleState? moduleState)
    {
        int count = destination.Length;
        int start = _argStackCount - count;
        if (start < 0)
        {
            _argStackCount = 0;
            throw new MathEvaluationException("Internal dynamic argument stack underflow.");
        }

        for (int i = 0; i < count; i++)
        {
            destination[i] = GetValue(_argStack[start + i], moduleState);
        }

        _argStackCount = start;
    }

    private void EnsureArgStack(int required)
    {
        if (required <= _argStack.Length)
        {
            return;
        }

        int newLen = _argStack.Length == 0 ? 16 : _argStack.Length * 2;
        while (newLen < required) newLen *= 2;
        Array.Resize(ref _argStack, newLen);
    }
}

/// <summary>
/// Thread-local scratch argument stack used only when invoking numeric fast-path custom functions
/// with more than <see cref="MicroJit.Ir.IrFunctionSignature.MaxParameters"/> (4) arguments.
/// </summary>
internal sealed class VariadicArgStack
{
    [ThreadStatic]
    private static VariadicArgStack? t_instance;

    private double[] _buffer = new double[16];
    private int _count;

    public static VariadicArgStack Current => t_instance ??= new VariadicArgStack();

    public void Push1(double a0)
    {
        EnsureCapacity(_count + 1);
        _buffer[_count++] = a0;
    }

    public void Push2(double a0, double a1)
    {
        EnsureCapacity(_count + 2);
        _buffer[_count++] = a0;
        _buffer[_count++] = a1;
    }

    public void Push3(double a0, double a1, double a2)
    {
        EnsureCapacity(_count + 3);
        _buffer[_count++] = a0;
        _buffer[_count++] = a1;
        _buffer[_count++] = a2;
    }

    public void Push4(double a0, double a1, double a2, double a3)
    {
        EnsureCapacity(_count + 4);
        _buffer[_count++] = a0;
        _buffer[_count++] = a1;
        _buffer[_count++] = a2;
        _buffer[_count++] = a3;
    }

    public double PopAndInvoke(MathArgument fn, string name, int argCount)
    {
        int start = _count - argCount;
        if (start < 0)
        {
            _count = 0;
            throw new MathEvaluationException($"Internal argument stack underflow invoking '{name}'.");
        }

        if (argCount <= 32)
        {
            Span<double> args = stackalloc double[argCount];
            _buffer.AsSpan(start, argCount).CopyTo(args);
            _count = start;
            return fn.InvokeVariadic(name, args);
        }
        else
        {
            var args = _buffer.AsSpan(start, argCount).ToArray();
            _count = start;
            return fn.InvokeVariadic(name, args);
        }
    }

    public void Reset() => _count = 0;

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
        {
            return;
        }

        int newLength = _buffer.Length * 2;
        while (newLength < required)
        {
            newLength *= 2;
        }

        Array.Resize(ref _buffer, newLength);
    }
}
