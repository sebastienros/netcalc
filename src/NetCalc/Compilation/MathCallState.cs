using System.Runtime.CompilerServices;
using MicroJit.Expressions;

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
/// Zero-reflection cooperative-GC variable &amp; result frame passed directly as an <see cref="MicroJit.Ir.IrType.ObjPtr"/>
/// into MicroJit 0.4.2 native code. Field offsets are probed once at startup via <see cref="JitField"/>
/// with zero reflection and zero unsafe code.
/// </summary>
internal sealed class DynamicNativeFrame
{
    internal const int InlineSlotCount = 8;

    [ThreadStatic]
    private static DynamicNativeFrame? t_shared;

    // Inline slots for expressions with <= 8 variables: zero array allocations, zero ObjSliceWindow checks.
    public byte K0, K1, K2, K3, K4, K5, K6, K7;
    public long B0, B1, B2, B3, B4, B5, B6, B7;
    public string? S0, S1, S2, S3, S4, S5, S6, S7;

    // Overflow arrays used only when variableCount > InlineSlotCount (8).
    public byte[] Kinds;
    public long[] Bits;
    public string?[] Strings;

    public byte ResultKind;
    public long ResultBits;
    public string? ResultString;

    public static readonly int[] InlineKOffsets =
    [
        JitField.Class((DynamicNativeFrame f) => ref f.K0, nameof(K0)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K1, nameof(K1)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K2, nameof(K2)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K3, nameof(K3)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K4, nameof(K4)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K5, nameof(K5)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K6, nameof(K6)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.K7, nameof(K7)).ByteOffset,
    ];

    public static readonly int[] InlineBOffsets =
    [
        JitField.Class((DynamicNativeFrame f) => ref f.B0, nameof(B0)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B1, nameof(B1)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B2, nameof(B2)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B3, nameof(B3)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B4, nameof(B4)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B5, nameof(B5)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B6, nameof(B6)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.B7, nameof(B7)).ByteOffset,
    ];

    public static readonly int[] InlineSOffsets =
    [
        JitField.Class((DynamicNativeFrame f) => ref f.S0, nameof(S0)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S1, nameof(S1)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S2, nameof(S2)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S3, nameof(S3)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S4, nameof(S4)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S5, nameof(S5)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S6, nameof(S6)).ByteOffset,
        JitField.Class((DynamicNativeFrame f) => ref f.S7, nameof(S7)).ByteOffset,
    ];

    public static readonly int KindsOffset = JitField.Class((DynamicNativeFrame f) => ref f.Kinds, nameof(Kinds)).ByteOffset;
    public static readonly int BitsOffset = JitField.Class((DynamicNativeFrame f) => ref f.Bits, nameof(Bits)).ByteOffset;
    public static readonly int StringsOffset = JitField.Class((DynamicNativeFrame f) => ref f.Strings, nameof(Strings)).ByteOffset;
    public static readonly int ResultKindOffset = JitField.Class((DynamicNativeFrame f) => ref f.ResultKind, nameof(ResultKind)).ByteOffset;
    public static readonly int ResultBitsOffset = JitField.Class((DynamicNativeFrame f) => ref f.ResultBits, nameof(ResultBits)).ByteOffset;
    public static readonly int ResultStringOffset = JitField.Class((DynamicNativeFrame f) => ref f.ResultString, nameof(ResultString)).ByteOffset;

    public DynamicNativeFrame()
    {
        Kinds = Array.Empty<byte>();
        Bits = Array.Empty<long>();
        Strings = Array.Empty<string?>();
    }

    public DynamicNativeFrame(int variableCount)
    {
        if (variableCount > InlineSlotCount)
        {
            Kinds = new byte[variableCount];
            Bits = new long[variableCount];
            Strings = new string?[variableCount];
        }
        else
        {
            Kinds = Array.Empty<byte>();
            Bits = Array.Empty<long>();
            Strings = Array.Empty<string?>();
        }
    }

    public static DynamicNativeFrame RentThreadLocal(int variableCount)
    {
        var frame = t_shared;
        if (frame is null)
        {
            frame = new DynamicNativeFrame(variableCount);
            t_shared = frame;
            return frame;
        }

        if (variableCount > InlineSlotCount && frame.Kinds.Length < variableCount)
        {
            int newLen = Math.Max(variableCount, frame.Kinds.Length == 0 ? 16 : frame.Kinds.Length * 2);
            frame.Kinds = new byte[newLen];
            frame.Bits = new long[newLen];
            frame.Strings = new string?[newLen];
        }

        return frame;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetVariable(int index, CalcValue value)
    {
        byte k = (byte)value.Kind;
        long b = value.RawBits;
        string? s = value.RawString;

        switch (index)
        {
            case 0: K0 = k; B0 = b; S0 = s; return;
            case 1: K1 = k; B1 = b; S1 = s; return;
            case 2: K2 = k; B2 = b; S2 = s; return;
            case 3: K3 = k; B3 = b; S3 = s; return;
            case 4: K4 = k; B4 = b; S4 = s; return;
            case 5: K5 = k; B5 = b; S5 = s; return;
            case 6: K6 = k; B6 = b; S6 = s; return;
            case 7: K7 = k; B7 = b; S7 = s; return;
            default:
                Kinds[index] = k;
                Bits[index] = b;
                Strings[index] = s;
                return;
        }
    }

    public CalcValue GetVariable(int index) => index switch
    {
        0 => CalcValue.FromRaw((CalcValueKind)K0, B0, S0),
        1 => CalcValue.FromRaw((CalcValueKind)K1, B1, S1),
        2 => CalcValue.FromRaw((CalcValueKind)K2, B2, S2),
        3 => CalcValue.FromRaw((CalcValueKind)K3, B3, S3),
        4 => CalcValue.FromRaw((CalcValueKind)K4, B4, S4),
        5 => CalcValue.FromRaw((CalcValueKind)K5, B5, S5),
        6 => CalcValue.FromRaw((CalcValueKind)K6, B6, S6),
        7 => CalcValue.FromRaw((CalcValueKind)K7, B7, S7),
        _ => CalcValue.FromRaw((CalcValueKind)Kinds[index], Bits[index], Strings[index]),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ClearReferences(int variableCount)
    {
        if (variableCount > 0) S0 = null;
        if (variableCount > 1) S1 = null;
        if (variableCount > 2) S2 = null;
        if (variableCount > 3) S3 = null;
        if (variableCount > 4) S4 = null;
        if (variableCount > 5) S5 = null;
        if (variableCount > 6) S6 = null;
        if (variableCount > 7) S7 = null;
        if (variableCount > InlineSlotCount)
        {
            Array.Clear(Strings, InlineSlotCount, variableCount - InlineSlotCount);
        }
        ResultString = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CalcValue GetResult()
        => CalcValue.FromRaw((CalcValueKind)ResultKind, ResultBits, ResultString);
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
