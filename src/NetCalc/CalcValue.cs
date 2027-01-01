using System.Globalization;

namespace NetCalc;

/// <summary>
/// Discriminator for the runtime value type stored in a <see cref="CalcValue"/>.
/// </summary>
public enum CalcValueKind : byte
{
    Null = 0,
    Boolean = 1,
    Integer = 2,
    Number = 3,
    DateTime = 4,
    Duration = 5,
    String = 6,
}

/// <summary>
/// Compact, allocation-free discriminated union representing all Tier-1 expression value types:
/// <c>null</c>, <see cref="bool"/>, <see cref="long"/>, <see cref="double"/>, UTC <see cref="DateTime"/>,
/// <see cref="TimeSpan"/>, and <see cref="string"/>.
/// </summary>
public readonly struct CalcValue : IEquatable<CalcValue>
{
    private readonly long _bits;
    private readonly string? _string;

    public CalcValueKind Kind { get; }

    public static CalcValue Null => default;
    public static CalcValue True { get; } = new(CalcValueKind.Boolean, 1, null);
    public static CalcValue False { get; } = new(CalcValueKind.Boolean, 0, null);

    public bool IsNull => Kind == CalcValueKind.Null;
    public bool IsNumeric => Kind is CalcValueKind.Integer or CalcValueKind.Number;

    private CalcValue(CalcValueKind kind, long bits, string? str)
    {
        Kind = kind;
        _bits = bits;
        _string = str;
    }

    public static CalcValue FromBoolean(bool value) => value ? True : False;
    public static CalcValue FromInt64(long value) => new(CalcValueKind.Integer, value, null);
    public static CalcValue FromDouble(double value) => new(CalcValueKind.Number, BitConverter.DoubleToInt64Bits(value), null);

    public static CalcValue FromDateTime(DateTime value)
    {
        long utcTicks = value.Kind == DateTimeKind.Local
            ? value.ToUniversalTime().Ticks
            : value.Ticks;
        return new(CalcValueKind.DateTime, utcTicks, null);
    }

    public static CalcValue FromDateTimeOffset(DateTimeOffset value)
        => new(CalcValueKind.DateTime, value.UtcTicks, null);

    public static CalcValue FromTimeSpan(TimeSpan value)
        => new(CalcValueKind.Duration, value.Ticks, null);

    public static CalcValue FromString(string? value)
        => value is null ? Null : new(CalcValueKind.String, 0, value);

    public static implicit operator CalcValue(bool value) => FromBoolean(value);
    public static implicit operator CalcValue(int value) => FromInt64(value);
    public static implicit operator CalcValue(long value) => FromInt64(value);
    public static implicit operator CalcValue(float value) => FromDouble(value);
    public static implicit operator CalcValue(double value) => FromDouble(value);
    public static implicit operator CalcValue(decimal value) => FromDouble((double)value);
    public static implicit operator CalcValue(DateTime value) => FromDateTime(value);
    public static implicit operator CalcValue(DateTimeOffset value) => FromDateTimeOffset(value);
    public static implicit operator CalcValue(TimeSpan value) => FromTimeSpan(value);
    public static implicit operator CalcValue(string? value) => FromString(value);

    public bool AsBoolean() => Kind switch
    {
        CalcValueKind.Boolean => _bits != 0,
        CalcValueKind.Integer => _bits != 0,
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits) != 0.0,
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to Boolean."),
    };

    public bool IsTruthy() => Kind switch
    {
        CalcValueKind.Null => false,
        CalcValueKind.Boolean => _bits != 0,
        CalcValueKind.Integer => _bits != 0,
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits) != 0.0,
        CalcValueKind.String => _string!.Length > 0,
        _ => throw new MathEvaluationException($"Value of type {Kind} cannot be evaluated as a boolean condition."),
    };

    public long AsInt64() => Kind switch
    {
        CalcValueKind.Integer => _bits,
        CalcValueKind.Number => checked((long)BitConverter.Int64BitsToDouble(_bits)),
        CalcValueKind.Boolean => _bits != 0 ? 1L : 0L,
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to Int64."),
    };

    public double AsDouble() => Kind switch
    {
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits),
        CalcValueKind.Integer => _bits,
        CalcValueKind.Boolean => _bits != 0 ? 1.0 : 0.0,
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to Double."),
    };

    public DateTime AsDateTime() => Kind switch
    {
        CalcValueKind.DateTime => new DateTime(_bits, DateTimeKind.Utc),
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to DateTime."),
    };

    public TimeSpan AsTimeSpan() => Kind switch
    {
        CalcValueKind.Duration => new TimeSpan(_bits),
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to TimeSpan."),
    };

    public string AsString() => Kind switch
    {
        CalcValueKind.String => _string!,
        _ => throw new MathEvaluationException($"Cannot convert value of type {Kind} to String."),
    };

    internal long RawBits => _bits;
    internal string? RawString => _string;
    internal static CalcValue FromRaw(CalcValueKind kind, long bits, string? str) => new(kind, bits, str);

    /// <summary>Converts this value to its invariant string representation (used by <c>string(x)</c>).</summary>
    public string ToInvariantString() => Kind switch
    {
        CalcValueKind.Null => "null",
        CalcValueKind.Boolean => _bits != 0 ? "true" : "false",
        CalcValueKind.Integer => _bits.ToString(CultureInfo.InvariantCulture),
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits).ToString("G", CultureInfo.InvariantCulture),
        CalcValueKind.DateTime => new DateTime(_bits, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
        CalcValueKind.Duration => new TimeSpan(_bits).ToString("c", CultureInfo.InvariantCulture),
        CalcValueKind.String => _string!,
        _ => string.Empty,
    };

    public object? ToObject() => Kind switch
    {
        CalcValueKind.Null => null,
        CalcValueKind.Boolean => _bits != 0,
        CalcValueKind.Integer => _bits,
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits),
        CalcValueKind.DateTime => new DateTime(_bits, DateTimeKind.Utc),
        CalcValueKind.Duration => new TimeSpan(_bits),
        CalcValueKind.String => _string,
        _ => null,
    };

    public bool Equals(CalcValue other)
    {
        if (Kind == other.Kind)
        {
            return Kind switch
            {
                CalcValueKind.Null => true,
                CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits) == BitConverter.Int64BitsToDouble(other._bits),
                CalcValueKind.String => string.Equals(_string, other._string, StringComparison.Ordinal),
                _ => _bits == other._bits,
            };
        }

        // Cross-numeric equality (e.g. 5 == 5.0)
        if (IsNumeric && other.IsNumeric)
        {
            return AsDouble() == other.AsDouble();
        }

        return false;
    }

    public override bool Equals(object? obj) => obj is CalcValue other && Equals(other);

    public override int GetHashCode() => Kind switch
    {
        CalcValueKind.Null => 0,
        CalcValueKind.Integer => ((double)_bits).GetHashCode(),
        CalcValueKind.Number => BitConverter.Int64BitsToDouble(_bits).GetHashCode(),
        CalcValueKind.String => StringComparer.Ordinal.GetHashCode(_string!),
        _ => HashCode.Combine(Kind, _bits),
    };

    public static bool operator ==(CalcValue left, CalcValue right) => left.Equals(right);
    public static bool operator !=(CalcValue left, CalcValue right) => !left.Equals(right);

    public override string ToString() => ToInvariantString();
}
