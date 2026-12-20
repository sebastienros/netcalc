using System.Collections;

namespace NetCalc;

/// <summary>
/// Delegate for custom numeric operations accepting an arbitrary number of <see cref="double"/> arguments.
/// </summary>
public delegate double MathVariadicFunction(ReadOnlySpan<double> args);

/// <summary>
/// Delegate for custom dynamic operations accepting an arbitrary number of <see cref="CalcValue"/> arguments.
/// </summary>
public delegate CalcValue CalcVariadicFunction(ReadOnlySpan<CalcValue> args);

/// <summary>
/// Discriminator for the payload stored in a <see cref="MathArgument"/>.
/// </summary>
public enum MathArgumentKind : byte
{
    Value = 0,
    Number = 0, // Backwards-compatible alias for raw value payloads
    Func0 = 1,
    Func1 = 2,
    Func2 = 3,
    Func3 = 4,
    Func4 = 5,
    Variadic = 6,
    CalcFunc0 = 7,
    CalcFunc1 = 8,
    CalcFunc2 = 9,
    CalcFunc3 = 10,
    CalcFunc4 = 11,
    CalcVariadic = 12,
}

/// <summary>
/// Represents an argument supplied to an expression: either a raw value (<see cref="CalcValue"/> —
/// number, integer, boolean, string, date/time, duration, or null) or a custom operation delegate.
/// </summary>
public readonly struct MathArgument
{
    private readonly CalcValue _value;
    private readonly Delegate? _delegate;

    public MathArgumentKind Kind { get; }

    public bool IsValue => Kind == MathArgumentKind.Value;
    public bool IsNumber => Kind == MathArgumentKind.Value && (_value.IsNumeric || _value.Kind == CalcValueKind.Boolean);
    public bool IsFunction => Kind != MathArgumentKind.Value;
    public bool IsDynamicValue => Kind == MathArgumentKind.Value
        && (_value.Kind is CalcValueKind.Null or CalcValueKind.String or CalcValueKind.DateTime or CalcValueKind.Duration
            || (_value.Kind == CalcValueKind.Integer && (_value.RawBits > (1L << 53) || _value.RawBits < -(1L << 53))));
    public bool IsDynamicFunction => Kind >= MathArgumentKind.CalcFunc0;

    /// <summary>Gets the raw <see cref="CalcValue"/> when <see cref="IsValue"/> is <see langword="true"/>.</summary>
    public CalcValue RawValue => _value;

    /// <summary>
    /// Gets the fixed arity of a function argument, or <see langword="null"/> for values and variadic functions.
    /// </summary>
    public int? Arity => Kind switch
    {
        MathArgumentKind.Func0 or MathArgumentKind.CalcFunc0 => 0,
        MathArgumentKind.Func1 or MathArgumentKind.CalcFunc1 => 1,
        MathArgumentKind.Func2 or MathArgumentKind.CalcFunc2 => 2,
        MathArgumentKind.Func3 or MathArgumentKind.CalcFunc3 => 3,
        MathArgumentKind.Func4 or MathArgumentKind.CalcFunc4 => 4,
        _ => null,
    };

    private MathArgument(CalcValue value)
    {
        _value = value;
        _delegate = null;
        Kind = MathArgumentKind.Value;
    }

    private MathArgument(Delegate func, MathArgumentKind kind)
    {
        ArgumentNullException.ThrowIfNull(func);
        _value = default;
        _delegate = func;
        Kind = kind;
    }

    public static MathArgument Null => new(CalcValue.Null);

    public static MathArgument From(CalcValue value) => new(value);
    public static MathArgument From(double value) => new(CalcValue.FromDouble(value));
    public static MathArgument From(long value) => new(CalcValue.FromInt64(value));
    public static MathArgument From(bool value) => new(CalcValue.FromBoolean(value));
    public static MathArgument From(string? value) => new(CalcValue.FromString(value));
    public static MathArgument From(DateTime value) => new(CalcValue.FromDateTime(value));
    public static MathArgument From(DateTimeOffset value) => new(CalcValue.FromDateTimeOffset(value));
    public static MathArgument From(TimeSpan value) => new(CalcValue.FromTimeSpan(value));

    public static MathArgument From(Func<double> func) => new(func, MathArgumentKind.Func0);
    public static MathArgument From(Func<double, double> func) => new(func, MathArgumentKind.Func1);
    public static MathArgument From(Func<double, double, double> func) => new(func, MathArgumentKind.Func2);
    public static MathArgument From(Func<double, double, double, double> func) => new(func, MathArgumentKind.Func3);
    public static MathArgument From(Func<double, double, double, double, double> func) => new(func, MathArgumentKind.Func4);
    public static MathArgument From(MathVariadicFunction func) => new(func, MathArgumentKind.Variadic);

    public static MathArgument From(Func<CalcValue> func) => new(func, MathArgumentKind.CalcFunc0);
    public static MathArgument From(Func<CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc1);
    public static MathArgument From(Func<CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc2);
    public static MathArgument From(Func<CalcValue, CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc3);
    public static MathArgument From(Func<CalcValue, CalcValue, CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc4);
    public static MathArgument From(CalcVariadicFunction func) => new(func, MathArgumentKind.CalcVariadic);

    public static implicit operator MathArgument(CalcValue value) => new(value);
    public static implicit operator MathArgument(double value) => new(CalcValue.FromDouble(value));
    public static implicit operator MathArgument(int value) => new(CalcValue.FromInt64(value));
    public static implicit operator MathArgument(long value) => new(CalcValue.FromInt64(value));
    public static implicit operator MathArgument(float value) => new(CalcValue.FromDouble(value));
    public static implicit operator MathArgument(decimal value) => new(CalcValue.FromDouble((double)value));
    public static implicit operator MathArgument(bool value) => new(CalcValue.FromBoolean(value));
    public static implicit operator MathArgument(string? value) => new(CalcValue.FromString(value));
    public static implicit operator MathArgument(DateTime value) => new(CalcValue.FromDateTime(value));
    public static implicit operator MathArgument(DateTimeOffset value) => new(CalcValue.FromDateTimeOffset(value));
    public static implicit operator MathArgument(TimeSpan value) => new(CalcValue.FromTimeSpan(value));

    public static implicit operator MathArgument(Func<double> func) => new(func, MathArgumentKind.Func0);
    public static implicit operator MathArgument(Func<double, double> func) => new(func, MathArgumentKind.Func1);
    public static implicit operator MathArgument(Func<double, double, double> func) => new(func, MathArgumentKind.Func2);
    public static implicit operator MathArgument(Func<double, double, double, double> func) => new(func, MathArgumentKind.Func3);
    public static implicit operator MathArgument(Func<double, double, double, double, double> func) => new(func, MathArgumentKind.Func4);
    public static implicit operator MathArgument(MathVariadicFunction func) => new(func, MathArgumentKind.Variadic);

    public static implicit operator MathArgument(Func<CalcValue> func) => new(func, MathArgumentKind.CalcFunc0);
    public static implicit operator MathArgument(Func<CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc1);
    public static implicit operator MathArgument(Func<CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc2);
    public static implicit operator MathArgument(Func<CalcValue, CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc3);
    public static implicit operator MathArgument(Func<CalcValue, CalcValue, CalcValue, CalcValue, CalcValue> func) => new(func, MathArgumentKind.CalcFunc4);
    public static implicit operator MathArgument(CalcVariadicFunction func) => new(func, MathArgumentKind.CalcVariadic);

    /// <summary>
    /// Resolves this argument as a <see cref="double"/> (for numeric fast-path evaluation).
    /// </summary>
    public double ResolveValue(string name) => Kind switch
    {
        MathArgumentKind.Value => _value.AsDouble(),
        MathArgumentKind.Func0 => ((Func<double>)_delegate!)(),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)(ReadOnlySpan<double>.Empty),
        MathArgumentKind.CalcFunc0 => ((Func<CalcValue>)_delegate!)().AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)(ReadOnlySpan<CalcValue>.Empty).AsDouble(),
        _ => throw new MathEvaluationException(
            $"Argument '{name}' is a function of arity {Arity} and cannot be used as a variable."),
    };

    /// <summary>
    /// Resolves this argument as a <see cref="CalcValue"/> (for dynamic Tier-1 evaluation).
    /// Accepts any raw value or a zero-argument provider delegate.
    /// </summary>
    public CalcValue ResolveCalcValue(string name) => Kind switch
    {
        MathArgumentKind.Value => _value,
        MathArgumentKind.Func0 => CalcValue.FromDouble(((Func<double>)_delegate!)()),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)(ReadOnlySpan<double>.Empty)),
        MathArgumentKind.CalcFunc0 => ((Func<CalcValue>)_delegate!)(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)(ReadOnlySpan<CalcValue>.Empty),
        _ => throw new MathEvaluationException(
            $"Argument '{name}' is a function of arity {Arity} and cannot be used as a variable."),
    };

    public bool CanInvokeWithArity(int arity) => Kind switch
    {
        MathArgumentKind.Func0 or MathArgumentKind.CalcFunc0 => arity == 0,
        MathArgumentKind.Func1 or MathArgumentKind.CalcFunc1 => arity == 1,
        MathArgumentKind.Func2 or MathArgumentKind.CalcFunc2 => arity == 2,
        MathArgumentKind.Func3 or MathArgumentKind.CalcFunc3 => arity == 3,
        MathArgumentKind.Func4 or MathArgumentKind.CalcFunc4 => arity == 4,
        MathArgumentKind.Variadic or MathArgumentKind.CalcVariadic => true,
        _ => false,
    };

    public double Invoke0(string name) => Kind switch
    {
        MathArgumentKind.Func0 => ((Func<double>)_delegate!)(),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)(ReadOnlySpan<double>.Empty),
        MathArgumentKind.CalcFunc0 => ((Func<CalcValue>)_delegate!)().AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)(ReadOnlySpan<CalcValue>.Empty).AsDouble(),
        _ => throw CreateArityMismatch(name, 0),
    };

    public double Invoke1(string name, double a0) => Kind switch
    {
        MathArgumentKind.Func1 => ((Func<double, double>)_delegate!)(a0),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)([a0]),
        MathArgumentKind.CalcFunc1 => ((Func<CalcValue, CalcValue>)_delegate!)(CalcValue.FromDouble(a0)).AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([CalcValue.FromDouble(a0)]).AsDouble(),
        _ => throw CreateArityMismatch(name, 1),
    };

    public double Invoke2(string name, double a0, double a1) => Kind switch
    {
        MathArgumentKind.Func2 => ((Func<double, double, double>)_delegate!)(a0, a1),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)([a0, a1]),
        MathArgumentKind.CalcFunc2 => ((Func<CalcValue, CalcValue, CalcValue>)_delegate!)(CalcValue.FromDouble(a0), CalcValue.FromDouble(a1)).AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([CalcValue.FromDouble(a0), CalcValue.FromDouble(a1)]).AsDouble(),
        _ => throw CreateArityMismatch(name, 2),
    };

    public double Invoke3(string name, double a0, double a1, double a2) => Kind switch
    {
        MathArgumentKind.Func3 => ((Func<double, double, double, double>)_delegate!)(a0, a1, a2),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)([a0, a1, a2]),
        MathArgumentKind.CalcFunc3 => ((Func<CalcValue, CalcValue, CalcValue, CalcValue>)_delegate!)(
            CalcValue.FromDouble(a0), CalcValue.FromDouble(a1), CalcValue.FromDouble(a2)).AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([
            CalcValue.FromDouble(a0), CalcValue.FromDouble(a1), CalcValue.FromDouble(a2)]).AsDouble(),
        _ => throw CreateArityMismatch(name, 3),
    };

    public double Invoke4(string name, double a0, double a1, double a2, double a3) => Kind switch
    {
        MathArgumentKind.Func4 => ((Func<double, double, double, double, double>)_delegate!)(a0, a1, a2, a3),
        MathArgumentKind.Variadic => ((MathVariadicFunction)_delegate!)([a0, a1, a2, a3]),
        MathArgumentKind.CalcFunc4 => ((Func<CalcValue, CalcValue, CalcValue, CalcValue, CalcValue>)_delegate!)(
            CalcValue.FromDouble(a0), CalcValue.FromDouble(a1), CalcValue.FromDouble(a2), CalcValue.FromDouble(a3)).AsDouble(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([
            CalcValue.FromDouble(a0), CalcValue.FromDouble(a1), CalcValue.FromDouble(a2), CalcValue.FromDouble(a3)]).AsDouble(),
        _ => throw CreateArityMismatch(name, 4),
    };

    public double InvokeVariadic(string name, ReadOnlySpan<double> args)
    {
        if (Kind == MathArgumentKind.Variadic)
        {
            return ((MathVariadicFunction)_delegate!)(args);
        }

        if (Kind == MathArgumentKind.CalcVariadic)
        {
            var cargs = new CalcValue[args.Length];
            for (int i = 0; i < args.Length; i++) cargs[i] = CalcValue.FromDouble(args[i]);
            return ((CalcVariadicFunction)_delegate!)(cargs).AsDouble();
        }

        return args.Length switch
        {
            0 => Invoke0(name),
            1 => Invoke1(name, args[0]),
            2 => Invoke2(name, args[0], args[1]),
            3 => Invoke3(name, args[0], args[1], args[2]),
            4 => Invoke4(name, args[0], args[1], args[2], args[3]),
            _ => throw CreateArityMismatch(name, args.Length),
        };
    }

    public CalcValue InvokeCalc0(string name) => Kind switch
    {
        MathArgumentKind.CalcFunc0 => ((Func<CalcValue>)_delegate!)(),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)(ReadOnlySpan<CalcValue>.Empty),
        MathArgumentKind.Func0 => CalcValue.FromDouble(((Func<double>)_delegate!)()),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)(ReadOnlySpan<double>.Empty)),
        _ => throw CreateArityMismatch(name, 0),
    };

    public CalcValue InvokeCalc1(string name, CalcValue a0) => Kind switch
    {
        MathArgumentKind.CalcFunc1 => ((Func<CalcValue, CalcValue>)_delegate!)(a0),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([a0]),
        MathArgumentKind.Func1 => CalcValue.FromDouble(((Func<double, double>)_delegate!)(a0.AsDouble())),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)([a0.AsDouble()])),
        _ => throw CreateArityMismatch(name, 1),
    };

    public CalcValue InvokeCalc2(string name, CalcValue a0, CalcValue a1) => Kind switch
    {
        MathArgumentKind.CalcFunc2 => ((Func<CalcValue, CalcValue, CalcValue>)_delegate!)(a0, a1),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([a0, a1]),
        MathArgumentKind.Func2 => CalcValue.FromDouble(((Func<double, double, double>)_delegate!)(a0.AsDouble(), a1.AsDouble())),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)([a0.AsDouble(), a1.AsDouble()])),
        _ => throw CreateArityMismatch(name, 2),
    };

    public CalcValue InvokeCalc3(string name, CalcValue a0, CalcValue a1, CalcValue a2) => Kind switch
    {
        MathArgumentKind.CalcFunc3 => ((Func<CalcValue, CalcValue, CalcValue, CalcValue>)_delegate!)(a0, a1, a2),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([a0, a1, a2]),
        MathArgumentKind.Func3 => CalcValue.FromDouble(((Func<double, double, double, double>)_delegate!)(a0.AsDouble(), a1.AsDouble(), a2.AsDouble())),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)([a0.AsDouble(), a1.AsDouble(), a2.AsDouble()])),
        _ => throw CreateArityMismatch(name, 3),
    };

    public CalcValue InvokeCalc4(string name, CalcValue a0, CalcValue a1, CalcValue a2, CalcValue a3) => Kind switch
    {
        MathArgumentKind.CalcFunc4 => ((Func<CalcValue, CalcValue, CalcValue, CalcValue, CalcValue>)_delegate!)(a0, a1, a2, a3),
        MathArgumentKind.CalcVariadic => ((CalcVariadicFunction)_delegate!)([a0, a1, a2, a3]),
        MathArgumentKind.Func4 => CalcValue.FromDouble(((Func<double, double, double, double, double>)_delegate!)(a0.AsDouble(), a1.AsDouble(), a2.AsDouble(), a3.AsDouble())),
        MathArgumentKind.Variadic => CalcValue.FromDouble(((MathVariadicFunction)_delegate!)([a0.AsDouble(), a1.AsDouble(), a2.AsDouble(), a3.AsDouble()])),
        _ => throw CreateArityMismatch(name, 4),
    };

    public CalcValue InvokeCalcVariadic(string name, ReadOnlySpan<CalcValue> args)
    {
        if (Kind == MathArgumentKind.CalcVariadic)
        {
            return ((CalcVariadicFunction)_delegate!)(args);
        }

        if (Kind == MathArgumentKind.Variadic)
        {
            Span<double> dargs = args.Length <= 32 ? stackalloc double[args.Length] : new double[args.Length];
            for (int i = 0; i < args.Length; i++) dargs[i] = args[i].AsDouble();
            return CalcValue.FromDouble(((MathVariadicFunction)_delegate!)(dargs));
        }

        return args.Length switch
        {
            0 => InvokeCalc0(name),
            1 => InvokeCalc1(name, args[0]),
            2 => InvokeCalc2(name, args[0], args[1]),
            3 => InvokeCalc3(name, args[0], args[1], args[2]),
            4 => InvokeCalc4(name, args[0], args[1], args[2], args[3]),
            _ => throw CreateArityMismatch(name, args.Length),
        };
    }

    private MathEvaluationException CreateArityMismatch(string name, int expectedArity)
    {
        if (IsValue)
        {
            return new MathEvaluationException(
                $"Argument '{name}' is a value of type {_value.Kind}, not a callable function (expected {expectedArity} argument(s)).");
        }

        return new MathEvaluationException(
            $"Custom function '{name}' expects {Arity} argument(s), but was invoked with {expectedArity}.");
    }
}

/// <summary>
/// Named collection of <see cref="MathArgument"/> values (variables of any Tier-1 type and/or custom operation delegates).
/// </summary>
public sealed class MathArguments : IReadOnlyDictionary<string, MathArgument>
{
    private readonly Dictionary<string, MathArgument> _entries;

    public MathArguments(StringComparer? comparer = null)
    {
        _entries = new Dictionary<string, MathArgument>(comparer ?? StringComparer.Ordinal);
    }

    internal Dictionary<string, MathArgument> InnerDictionary => _entries;

    public MathArgument this[string name]
    {
        get => _entries[name];
        set => _entries[name] = value;
    }

    public IEnumerable<string> Keys => _entries.Keys;
    public IEnumerable<MathArgument> Values => _entries.Values;
    public int Count => _entries.Count;

    public bool ContainsKey(string key) => _entries.ContainsKey(key);
    public bool TryGetValue(string key, out MathArgument value) => _entries.TryGetValue(key, out value);

    public MathArguments Set(string name, CalcValue value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, double value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, long value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, bool value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, string? value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, DateTime value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, DateTimeOffset value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, TimeSpan value) { _entries[name] = value; return this; }
    public MathArguments Set(string name, Func<double> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<double, double> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<double, double, double> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<double, double, double, double> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<double, double, double, double, double> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, MathVariadicFunction func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<CalcValue> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<CalcValue, CalcValue> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<CalcValue, CalcValue, CalcValue> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<CalcValue, CalcValue, CalcValue, CalcValue> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, Func<CalcValue, CalcValue, CalcValue, CalcValue, CalcValue> func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, CalcVariadicFunction func) { _entries[name] = func; return this; }
    public MathArguments Set(string name, MathArgument argument) { _entries[name] = argument; return this; }

    public void Add(string name, MathArgument argument) => _entries.Add(name, argument);

    public IEnumerator<KeyValuePair<string, MathArgument>> GetEnumerator() => _entries.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _entries.GetEnumerator();
}
