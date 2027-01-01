using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Expressions;
using MicroJit.Runtime;

namespace NetCalc;

/// <summary>Ref-returning delegate selecting a nullable field inside an unmanaged struct.</summary>
public delegate ref TField NullableStructFieldRef<TStruct, TField>(ref TStruct value) where TStruct : unmanaged;

/// <summary>Readonly ref-returning delegate selecting a readonly nullable field inside an unmanaged struct.</summary>
public delegate ref readonly TField ReadOnlyNullableStructFieldRef<TStruct, TField>(in TStruct value) where TStruct : unmanaged;

/// <summary>
/// Runtime-verified binary layout metadata for <see cref="DateTime"/>, <see cref="TimeSpan"/>, and
/// <see cref="Nullable{T}"/> unmanaged structs, discovered once at startup via <see cref="MemoryMarshal"/>
/// with zero unsafe code and zero hardcoded CLR layout assumptions.
/// </summary>
internal static class ClrTemporalLayout
{
    public const long DateTimeTicksMask = 0x3FFF_FFFF_FFFF_FFFFL;
    public const long MaxDateTimeTicks = 3155378975999999999L;

    public static bool IsDateTimeLayoutVerified { get; }
    public static bool IsTimeSpanLayoutVerified { get; }

    static ClrTemporalLayout()
    {
        IsTimeSpanLayoutVerified = VerifyTimeSpanLayout();
        IsDateTimeLayoutVerified = VerifyDateTimeLayout();
    }

    private static bool VerifyTimeSpanLayout()
    {
        if (Unsafe.SizeOf<TimeSpan>() != sizeof(long))
        {
            return false;
        }

        const long sentinel = 0x0123_4567_89AB_CDEFL;
        TimeSpan ts = new(sentinel);
        long raw = MemoryMarshal.Cast<TimeSpan, long>(MemoryMarshal.CreateReadOnlySpan(ref ts, 1))[0];
        return raw == sentinel;
    }

    private static bool VerifyDateTimeLayout()
    {
        if (Unsafe.SizeOf<DateTime>() != sizeof(long))
        {
            return false;
        }

        const long ticks = 638_712_864_000_000_000L; // 2025-01-01T00:00:00Z
        DateTime dtUtc = new(ticks, DateTimeKind.Utc);
        DateTime dtUnspec = new(ticks, DateTimeKind.Unspecified);
        DateTime dtLocal = new(ticks, DateTimeKind.Local);

        long rawUtc = MemoryMarshal.Cast<DateTime, long>(MemoryMarshal.CreateReadOnlySpan(ref dtUtc, 1))[0];
        long rawUnspec = MemoryMarshal.Cast<DateTime, long>(MemoryMarshal.CreateReadOnlySpan(ref dtUnspec, 1))[0];
        long rawLocal = MemoryMarshal.Cast<DateTime, long>(MemoryMarshal.CreateReadOnlySpan(ref dtLocal, 1))[0];

        // Unspecified (kind=0) and Utc (kind=1) must both have bit 63 == 0 (raw >= 0) and low 62 bits == ticks.
        // Local (kind=2 or 3) must have bit 63 == 1 (raw < 0) so a single sign check detects Local DateTime.
        return rawUnspec >= 0 && (rawUnspec & DateTimeTicksMask) == ticks
            && rawUtc >= 0 && (rawUtc & DateTimeTicksMask) == ticks
            && rawLocal < 0;
    }
}

internal static class ClrNullableLayout<T> where T : unmanaged
{
    private struct NullableHolder
    {
        public T? Value;
    }

    public static int HasValueOffset { get; }
    public static int ValueOffset { get; }
    public static bool IsVerified { get; }

    static ClrNullableLayout()
    {
        int totalSize = Unsafe.SizeOf<NullableHolder>();
        int valueSize = Unsafe.SizeOf<T>();
        if (totalSize != Unsafe.SizeOf<T?>() || totalSize < valueSize + 1)
        {
            IsVerified = false;
            return;
        }

        // 1. Locate hasValue byte: default(T?) is all-zero; new T?(default(T)) has only the hasValue byte == 1.
        NullableHolder empty = default;
        NullableHolder withDefault = new() { Value = new T?(default) };
        var emptyBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref empty, 1));
        var withDefaultBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref withDefault, 1));

        int hasValOff = -1;
        for (int i = 0; i < totalSize; i++)
        {
            if (emptyBytes[i] != 0)
            {
                IsVerified = false;
                return;
            }

            if (withDefaultBytes[i] != 0)
            {
                if (hasValOff >= 0 || withDefaultBytes[i] != 1)
                {
                    IsVerified = false;
                    return;
                }
                hasValOff = i;
            }
        }

        if (hasValOff < 0)
        {
            IsVerified = false;
            return;
        }

        // 2. Locate value bytes using a non-zero sentinel value.
        T sentinelVal = CreateNonZeroSentinel();
        NullableHolder withSentinel = new() { Value = new T?(sentinelVal) };
        var sentinelPayload = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref sentinelVal, 1));
        var withSentinelBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref withSentinel, 1));

        int valOff = -1;
        for (int i = 0; i <= totalSize - valueSize; i++)
        {
            if (i <= hasValOff && hasValOff < i + valueSize)
            {
                continue;
            }

            if (withSentinelBytes.Slice(i, valueSize).SequenceEqual(sentinelPayload))
            {
                // Verify all bytes outside [i..i+valueSize) and hasValOff remain 0.
                bool clean = true;
                for (int j = 0; j < totalSize; j++)
                {
                    if (j == hasValOff)
                    {
                        if (withSentinelBytes[j] != 1) { clean = false; break; }
                    }
                    else if (j < i || j >= i + valueSize)
                    {
                        if (withSentinelBytes[j] != 0) { clean = false; break; }
                    }
                }

                if (clean)
                {
                    valOff = i;
                    break;
                }
            }
        }

        if (valOff < 0)
        {
            IsVerified = false;
            return;
        }

        HasValueOffset = hasValOff;
        ValueOffset = valOff;
        IsVerified = true;
    }

    private static T CreateNonZeroSentinel()
    {
        Span<byte> buf = stackalloc byte[Unsafe.SizeOf<T>()];
        for (int i = 0; i < buf.Length; i++)
        {
            buf[i] = (byte)(0x11 + (i * 0x13));
        }

        if (typeof(T) == typeof(bool))
        {
            buf[0] = 1;
        }

        return MemoryMarshal.Read<T>(buf);
    }
}

internal enum ModelScalarKind : byte
{
    Bool,
    Int8,
    UInt8,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float32,
    Float64,
    DateTime,
    TimeSpan,
    String,
}

internal enum ModelMemberKind : byte
{
    Scalar,
    EmbeddedStruct,
    NestedObject,
    Constant,
}

internal sealed class ModelMemberDescriptor
{
    public string Name { get; }
    public ModelMemberKind Kind { get; }
    public int ByteOffset { get; }
    public ModelScalarKind ScalarKind { get; }
    public bool IsNullable { get; }
    public int NullableHasValueOffset { get; }
    public int NullableValueOffset { get; }
    public MathStructModelSchemaBase? EmbeddedStructSchema { get; }
    public MathClassModelSchemaBase? NestedObjectSchema { get; }
    public CalcValue ConstantValue { get; }
    public Func<object, CalcValue>? ManagedClassGetter { get; }
    public Func<object, object?>? ManagedObjectGetter { get; }
    public Action<object, Span<byte>>? ManagedStructCopier { get; }

    private ModelMemberDescriptor(
        string name,
        ModelMemberKind kind,
        int byteOffset,
        ModelScalarKind scalarKind = default,
        bool isNullable = false,
        int nullableHasValueOffset = 0,
        int nullableValueOffset = 0,
        MathStructModelSchemaBase? embeddedStructSchema = null,
        MathClassModelSchemaBase? nestedObjectSchema = null,
        CalcValue constantValue = default,
        Func<object, CalcValue>? managedClassGetter = null,
        Func<object, object?>? managedObjectGetter = null,
        Action<object, Span<byte>>? managedStructCopier = null)
    {
        Name = name;
        Kind = kind;
        ByteOffset = byteOffset;
        ScalarKind = scalarKind;
        IsNullable = isNullable;
        NullableHasValueOffset = nullableHasValueOffset;
        NullableValueOffset = nullableValueOffset;
        EmbeddedStructSchema = embeddedStructSchema;
        NestedObjectSchema = nestedObjectSchema;
        ConstantValue = constantValue;
        ManagedClassGetter = managedClassGetter;
        ManagedObjectGetter = managedObjectGetter;
        ManagedStructCopier = managedStructCopier;
    }

    public static ModelMemberDescriptor CreateScalar(
        string name,
        int byteOffset,
        ModelScalarKind scalarKind,
        bool isNullable = false,
        int nullableHasValueOffset = 0,
        int nullableValueOffset = 0,
        Func<object, CalcValue>? managedClassGetter = null)
        => new(
            name,
            ModelMemberKind.Scalar,
            byteOffset,
            scalarKind,
            isNullable,
            nullableHasValueOffset,
            nullableValueOffset,
            managedClassGetter: managedClassGetter);

    public static ModelMemberDescriptor CreateEmbeddedStruct(
        string name,
        int byteOffset,
        MathStructModelSchemaBase structSchema,
        Action<object, Span<byte>>? managedStructCopier = null)
        => new(
            name,
            ModelMemberKind.EmbeddedStruct,
            byteOffset,
            embeddedStructSchema: structSchema,
            managedStructCopier: managedStructCopier);

    public static ModelMemberDescriptor CreateNestedObject(
        string name,
        int byteOffset,
        MathClassModelSchemaBase classSchema,
        Func<object, object?>? managedObjectGetter = null)
        => new(
            name,
            ModelMemberKind.NestedObject,
            byteOffset,
            nestedObjectSchema: classSchema,
            managedObjectGetter: managedObjectGetter);

    public static ModelMemberDescriptor CreateConstant(string name, CalcValue value)
        => new(name, ModelMemberKind.Constant, 0, constantValue: value);
}

internal sealed class PolymorphicVariantEntry
{
    public JitTypeToken ExactTypeToken { get; }
    public MathClassModelSchemaBase Schema { get; }
    public Func<object, bool> MatchesInstance { get; }
    public string TypeName { get; }

    public PolymorphicVariantEntry(
        JitTypeToken exactTypeToken,
        MathClassModelSchemaBase schema,
        Func<object, bool> matchesInstance,
        string typeName)
    {
        ExactTypeToken = exactTypeToken;
        Schema = schema;
        MatchesInstance = matchesInstance;
        TypeName = typeName;
    }
}

/// <summary>
/// Factory entry point for building zero-reflection, NativeAOT-compatible model schemas
/// backed by MicroJit 0.4.2's struct, class, embedded-struct, and guarded-devirtualization descriptors.
/// </summary>
public static class MathModelSchema
{
    /// <summary>
    /// Creates a model schema for an unmanaged value type <typeparamref name="TStruct"/>
    /// (MicroJit Phase 1 direct struct and span accessors).
    /// </summary>
    public static MathStructModelSchema<TStruct> ForStruct<TStruct>(bool ignoreCase = false)
        where TStruct : unmanaged
        => new(ignoreCase);

    /// <summary>
    /// Creates a model schema for a concrete managed class <typeparamref name="TModel"/> with a parameterless
    /// constructor (MicroJit Phases 2 &amp; 4 cooperative-GC object, string, array, and embedded-struct accessors).
    /// </summary>
    public static MathClassModelSchema<TModel> ForClass<TModel>(bool ignoreCase = false)
        where TModel : class, new()
    {
        var sample = new TModel();
        return new MathClassModelSchema<TModel>(sample, ClrObjectLayout.GetExactTypeToken(sample), ignoreCase);
    }

    /// <summary>
    /// Creates a model schema for a concrete managed class <typeparamref name="TModel"/> using a caller-supplied
    /// <paramref name="sample"/> instance (zero reflection; works for classes without parameterless constructors).
    /// </summary>
    public static MathClassModelSchema<TModel> ForClass<TModel>(TModel sample, bool ignoreCase = false)
        where TModel : class
    {
        ArgumentNullException.ThrowIfNull(sample);
        return new MathClassModelSchema<TModel>(sample, ClrObjectLayout.GetExactTypeToken(sample), ignoreCase);
    }

    /// <summary>
    /// Creates a polymorphic model schema for an interface, abstract class, or base class <typeparamref name="TBase"/>
    /// dispatched via MicroJit Phase 3 Guarded Devirtualization (GDV) and tiered inline caches.
    /// Register concrete subtypes via <see cref="MathClassModelSchema{TModel}.Variant{TConcrete}"/>.
    /// </summary>
    public static MathClassModelSchema<TBase> ForPolymorphic<TBase>(bool ignoreCase = false)
        where TBase : class
        => new(sample: null, exactTypeToken: default, ignoreCase: ignoreCase);

    internal static (ModelScalarKind Kind, bool IsNullable, int HasValOff, int ValOff) ClassifyFieldType<TField>()
    {
        var type = typeof(TField);
        if (type == typeof(string))
        {
            return (ModelScalarKind.String, true, 0, 0);
        }

        if (TryClassifyNonNullableScalar(type, out var kind))
        {
            return (kind, false, 0, 0);
        }

        if (TryClassifyNullableScalar<TField>(out var innerKind, out int hasValOff, out int valOff))
        {
            return (innerKind, true, hasValOff, valOff);
        }

        throw new NotSupportedException(
            $"Field type '{type.Name}' is not a supported scalar/temporal/string type. " +
            "Use StructField(...) for nested structs or ObjectField(...) for nested classes.");
    }

    internal static (ModelScalarKind Kind, bool IsNullable, int HasValOff, int ValOff) ClassifyJitField(JitField field)
    {
        var type = field.FieldType;
        if (type == typeof(string))
        {
            return (ModelScalarKind.String, true, 0, 0);
        }

        if (TryClassifyNonNullableScalar(type, out var kind))
        {
            return (kind, false, 0, 0);
        }

        throw new NotSupportedException(
            $"JitField '{field.Name}' of type '{type.Name}' cannot be bound as a scalar field directly. " +
            "Use the typed Field<TField>(...) or StructField/ObjectField overloads instead.");
    }

    internal static bool IsTemporalOrNullableValueType<TField>()
    {
        var t = typeof(TField);
        return t == typeof(DateTime) || t == typeof(TimeSpan)
            || t == typeof(bool?) || t == typeof(sbyte?) || t == typeof(byte?)
            || t == typeof(short?) || t == typeof(ushort?) || t == typeof(char?)
            || t == typeof(int?) || t == typeof(uint?) || t == typeof(long?) || t == typeof(ulong?)
            || t == typeof(float?) || t == typeof(double?)
            || t == typeof(DateTime?) || t == typeof(TimeSpan?);
    }

    private static bool TryClassifyNonNullableScalar(Type type, out ModelScalarKind kind)
    {
        if (type == typeof(DateTime))
        {
            if (!ClrTemporalLayout.IsDateTimeLayoutVerified)
            {
                throw new PlatformNotSupportedException("Runtime DateTime binary layout could not be verified.");
            }
            kind = ModelScalarKind.DateTime;
            return true;
        }

        if (type == typeof(TimeSpan))
        {
            if (!ClrTemporalLayout.IsTimeSpanLayoutVerified)
            {
                throw new PlatformNotSupportedException("Runtime TimeSpan binary layout could not be verified.");
            }
            kind = ModelScalarKind.TimeSpan;
            return true;
        }

        // Type.GetTypeCode works cleanly for primitives AND primitive-backed enums with zero reflection!
        switch (Type.GetTypeCode(type))
        {
            case TypeCode.Boolean: kind = ModelScalarKind.Bool; return true;
            case TypeCode.SByte: kind = ModelScalarKind.Int8; return true;
            case TypeCode.Byte: kind = ModelScalarKind.UInt8; return true;
            case TypeCode.Int16: kind = ModelScalarKind.Int16; return true;
            case TypeCode.UInt16:
            case TypeCode.Char: kind = ModelScalarKind.UInt16; return true;
            case TypeCode.Int32: kind = ModelScalarKind.Int32; return true;
            case TypeCode.UInt32: kind = ModelScalarKind.UInt32; return true;
            case TypeCode.Int64: kind = ModelScalarKind.Int64; return true;
            case TypeCode.UInt64: kind = ModelScalarKind.UInt64; return true;
            case TypeCode.Single: kind = ModelScalarKind.Float32; return true;
            case TypeCode.Double: kind = ModelScalarKind.Float64; return true;
            default:
                kind = default;
                return false;
        }
    }

    private static bool TryClassifyNullableScalar<TField>(out ModelScalarKind innerKind, out int hasValOff, out int valOff)
    {
        var t = typeof(TField);
        if (t == typeof(bool?)) return VerifiedNullable<bool>(ModelScalarKind.Bool, out innerKind, out hasValOff, out valOff);
        if (t == typeof(sbyte?)) return VerifiedNullable<sbyte>(ModelScalarKind.Int8, out innerKind, out hasValOff, out valOff);
        if (t == typeof(byte?)) return VerifiedNullable<byte>(ModelScalarKind.UInt8, out innerKind, out hasValOff, out valOff);
        if (t == typeof(short?)) return VerifiedNullable<short>(ModelScalarKind.Int16, out innerKind, out hasValOff, out valOff);
        if (t == typeof(ushort?)) return VerifiedNullable<ushort>(ModelScalarKind.UInt16, out innerKind, out hasValOff, out valOff);
        if (t == typeof(char?)) return VerifiedNullable<char>(ModelScalarKind.UInt16, out innerKind, out hasValOff, out valOff);
        if (t == typeof(int?)) return VerifiedNullable<int>(ModelScalarKind.Int32, out innerKind, out hasValOff, out valOff);
        if (t == typeof(uint?)) return VerifiedNullable<uint>(ModelScalarKind.UInt32, out innerKind, out hasValOff, out valOff);
        if (t == typeof(long?)) return VerifiedNullable<long>(ModelScalarKind.Int64, out innerKind, out hasValOff, out valOff);
        if (t == typeof(ulong?)) return VerifiedNullable<ulong>(ModelScalarKind.UInt64, out innerKind, out hasValOff, out valOff);
        if (t == typeof(float?)) return VerifiedNullable<float>(ModelScalarKind.Float32, out innerKind, out hasValOff, out valOff);
        if (t == typeof(double?)) return VerifiedNullable<double>(ModelScalarKind.Float64, out innerKind, out hasValOff, out valOff);
        if (t == typeof(DateTime?))
        {
            if (!ClrTemporalLayout.IsDateTimeLayoutVerified)
                throw new PlatformNotSupportedException("Runtime DateTime binary layout could not be verified.");
            return VerifiedNullable<DateTime>(ModelScalarKind.DateTime, out innerKind, out hasValOff, out valOff);
        }
        if (t == typeof(TimeSpan?))
        {
            if (!ClrTemporalLayout.IsTimeSpanLayoutVerified)
                throw new PlatformNotSupportedException("Runtime TimeSpan binary layout could not be verified.");
            return VerifiedNullable<TimeSpan>(ModelScalarKind.TimeSpan, out innerKind, out hasValOff, out valOff);
        }

        innerKind = default;
        hasValOff = 0;
        valOff = 0;
        return false;
    }

    private static bool VerifiedNullable<TInner>(
        ModelScalarKind kind,
        out ModelScalarKind innerKind,
        out int hasValOff,
        out int valOff)
        where TInner : unmanaged
    {
        if (!ClrNullableLayout<TInner>.IsVerified)
        {
            throw new PlatformNotSupportedException($"Runtime Nullable<{typeof(TInner).Name}> binary layout could not be verified.");
        }

        innerKind = kind;
        hasValOff = ClrNullableLayout<TInner>.HasValueOffset;
        valOff = ClrNullableLayout<TInner>.ValueOffset;
        return true;
    }

    internal static CalcValue ConvertFieldToCalcValue<TField>(TField value)
    {
        if (value is null) return CalcValue.Null;
        if (value is string s) return CalcValue.FromString(s);
        if (value is bool b) return CalcValue.FromBoolean(b);
        if (value is double d) return CalcValue.FromDouble(d);
        if (value is float f) return CalcValue.FromDouble(f);
        if (value is int i) return CalcValue.FromInt64(i);
        if (value is long l) return CalcValue.FromInt64(l);
        if (value is short sh) return CalcValue.FromInt64(sh);
        if (value is ushort ush) return CalcValue.FromInt64(ush);
        if (value is byte by) return CalcValue.FromInt64(by);
        if (value is sbyte sby) return CalcValue.FromInt64(sby);
        if (value is char ch) return CalcValue.FromInt64(ch);
        if (value is uint ui) return CalcValue.FromInt64(ui);
        if (value is ulong ul) return ul <= long.MaxValue ? CalcValue.FromInt64((long)ul) : CalcValue.FromDouble(ul);
        if (value is DateTime dt) return CalcValue.FromDateTime(dt);
        if (value is TimeSpan ts) return CalcValue.FromTimeSpan(ts);

        // Primitive-backed enums (handled with zero reflection via Convert/TypeCode):
        return Type.GetTypeCode(typeof(TField)) switch
        {
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64
                => CalcValue.FromInt64(Convert.ToInt64(value)),
            TypeCode.UInt64 => Convert.ToUInt64(value) is var u && u <= long.MaxValue
                ? CalcValue.FromInt64((long)u)
                : CalcValue.FromDouble(u),
            _ => throw new MathEvaluationException($"Cannot convert field value of type '{typeof(TField).Name}' to CalcValue."),
        };
    }
}

/// <summary>
/// Non-generic internal base class for unmanaged struct model schemas.
/// </summary>
public abstract class MathStructModelSchemaBase
{
    private readonly Dictionary<string, ModelMemberDescriptor> _members;

    internal int StructByteSize { get; }
    internal bool IgnoreCase { get; }
    internal StringComparer Comparer => IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal IReadOnlyDictionary<string, ModelMemberDescriptor> Members => _members;

    private protected MathStructModelSchemaBase(int structByteSize, bool ignoreCase)
    {
        StructByteSize = structByteSize;
        IgnoreCase = ignoreCase;
        _members = new Dictionary<string, ModelMemberDescriptor>(Comparer);
    }

    internal void AddMember(ModelMemberDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);
        _members[descriptor.Name] = descriptor;
    }

    internal bool TryGetMember(string name, out ModelMemberDescriptor descriptor)
        => _members.TryGetValue(name, out descriptor!);

    internal void CollectRootMemberNames(HashSet<string> names)
    {
        foreach (var key in _members.Keys)
        {
            names.Add(key);
        }
    }
}

/// <summary>
/// Zero-reflection schema describing fields and nested structs of an unmanaged value type
/// <typeparamref name="TStruct"/> for direct native compilation via MicroJit 0.4.2 Phase 1.
/// </summary>
public sealed class MathStructModelSchema<TStruct> : MathStructModelSchemaBase
    where TStruct : unmanaged
{
    internal MathStructModelSchema(bool ignoreCase)
        : base(Unsafe.SizeOf<TStruct>(), ignoreCase)
    {
    }

    /// <summary>
    /// Binds a mutable scalar, enum, <see cref="DateTime"/>, <see cref="TimeSpan"/>, or <see cref="Nullable{T}"/>
    /// field of <typeparamref name="TStruct"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathStructModelSchema<TStruct> Field<TField>(string name, StructFieldRef<TStruct, TField> accessor)
        where TField : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TField>();
        JitField jf = MathModelSchema.IsTemporalOrNullableValueType<TField>()
            ? JitField.NestedStruct(accessor, name)
            : JitField.Struct(accessor, name);
        AddMember(ModelMemberDescriptor.CreateScalar(name, jf.ByteOffset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> scalar, enum, <see cref="DateTime"/>, <see cref="TimeSpan"/>, or <see cref="Nullable{T}"/>
    /// field of <typeparamref name="TStruct"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathStructModelSchema<TStruct> ReadOnlyField<TField>(string name, ReadOnlyStructFieldRef<TStruct, TField> accessor)
        where TField : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TField>();
        JitField jf = MathModelSchema.IsTemporalOrNullableValueType<TField>()
            ? JitField.ReadOnlyNestedStruct(accessor, name)
            : JitField.ReadOnlyStruct(accessor, name);
        AddMember(ModelMemberDescriptor.CreateScalar(name, jf.ByteOffset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds a mutable <see cref="Nullable{T}"/> field (e.g. <c>DateTime?</c>, <c>double?</c>, <c>int?</c>)
    /// of <typeparamref name="TStruct"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathStructModelSchema<TStruct> NullableField<TInner>(string name, NullableStructFieldRef<TStruct, TInner?> accessor)
        where TInner : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TInner?>();
        TStruct sample = default;
        ref byte baseRef = ref Unsafe.As<TStruct, byte>(ref sample);
        ref byte fieldRef = ref Unsafe.As<TInner?, byte>(ref accessor(ref sample));
        nint offset = Unsafe.ByteOffset(ref baseRef, ref fieldRef);
        if (offset < 0 || offset + Unsafe.SizeOf<TInner?>() > Unsafe.SizeOf<TStruct>())
        {
            throw new ArgumentException($"Accessor for nullable field '{name}' does not point inside struct '{typeof(TStruct).Name}'.", nameof(accessor));
        }

        AddMember(ModelMemberDescriptor.CreateScalar(name, (int)offset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> <see cref="Nullable{T}"/> field of <typeparamref name="TStruct"/>
    /// to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathStructModelSchema<TStruct> ReadOnlyNullableField<TInner>(string name, ReadOnlyNullableStructFieldRef<TStruct, TInner?> accessor)
        where TInner : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TInner?>();
        TStruct sample = default;
        ref byte baseRef = ref Unsafe.As<TStruct, byte>(ref sample);
        ref byte fieldRef = ref Unsafe.As<TInner?, byte>(ref Unsafe.AsRef(in accessor(in sample)));
        nint offset = Unsafe.ByteOffset(ref baseRef, ref fieldRef);
        if (offset < 0 || offset + Unsafe.SizeOf<TInner?>() > Unsafe.SizeOf<TStruct>())
        {
            throw new ArgumentException($"Accessor for readonly nullable field '{name}' does not point inside struct '{typeof(TStruct).Name}'.", nameof(accessor));
        }

        AddMember(ModelMemberDescriptor.CreateScalar(name, (int)offset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds a pre-built <see cref="JitField"/> descriptor (including composed <c>SubField</c> descriptors)
    /// owned by <typeparamref name="TStruct"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathStructModelSchema<TStruct> Field(string name, JitField field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsValueTypeOwner || field.OwnerType != typeof(TStruct))
        {
            throw new ArgumentException(
                $"JitField '{field.Name}' belongs to '{field.OwnerType.Name}', expected struct '{typeof(TStruct).Name}'.",
                nameof(field));
        }

        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyJitField(field);
        AddMember(ModelMemberDescriptor.CreateScalar(name, field.ByteOffset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds an embedded unmanaged nested struct field <typeparamref name="TNested"/> for zero-copy
    /// member access (e.g. <c>bounds.width</c>).
    /// </summary>
    public MathStructModelSchema<TStruct> StructField<TNested>(
        string name,
        StructFieldRef<TStruct, TNested> accessor,
        MathStructModelSchema<TNested> nestedSchema)
        where TNested : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(nestedSchema);
        var jf = JitField.NestedStruct(accessor, name);
        AddMember(ModelMemberDescriptor.CreateEmbeddedStruct(name, jf.ByteOffset, nestedSchema));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> embedded unmanaged nested struct field <typeparamref name="TNested"/>
    /// for zero-copy member access (e.g. <c>bounds.width</c>).
    /// </summary>
    public MathStructModelSchema<TStruct> ReadOnlyStructField<TNested>(
        string name,
        ReadOnlyStructFieldRef<TStruct, TNested> accessor,
        MathStructModelSchema<TNested> nestedSchema)
        where TNested : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(nestedSchema);
        var jf = JitField.ReadOnlyNestedStruct(accessor, name);
        AddMember(ModelMemberDescriptor.CreateEmbeddedStruct(name, jf.ByteOffset, nestedSchema));
        return this;
    }

    /// <summary>
    /// Binds a compile-time constant identifier directly onto this struct schema.
    /// </summary>
    public MathStructModelSchema<TStruct> Constant(string name, CalcValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddMember(ModelMemberDescriptor.CreateConstant(name, value));
        return this;
    }
}

/// <summary>
/// Non-generic internal base class for managed class and polymorphic model schemas.
/// </summary>
public abstract class MathClassModelSchemaBase
{
    private readonly Dictionary<string, ModelMemberDescriptor> _members;
    private readonly List<PolymorphicVariantEntry> _variants = [];

    internal JitTypeToken ExactTypeToken { get; }
    internal bool HasExactTypeToken { get; }
    internal bool IgnoreCase { get; }
    internal StringComparer Comparer => IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal IReadOnlyDictionary<string, ModelMemberDescriptor> Members => _members;
    internal IReadOnlyList<PolymorphicVariantEntry> Variants => _variants;
    internal bool IsPolymorphic => _variants.Count > 0;
    internal Type ModelType { get; }

    private protected MathClassModelSchemaBase(Type modelType, JitTypeToken exactTypeToken, bool hasExactTypeToken, bool ignoreCase)
    {
        ModelType = modelType;
        ExactTypeToken = exactTypeToken;
        HasExactTypeToken = hasExactTypeToken;
        IgnoreCase = ignoreCase;
        _members = new Dictionary<string, ModelMemberDescriptor>(Comparer);
    }

    internal void AddMember(ModelMemberDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Name);
        _members[descriptor.Name] = descriptor;
    }

    internal void AddVariant(PolymorphicVariantEntry entry)
    {
        for (int i = 0; i < _variants.Count; i++)
        {
            if (_variants[i].ExactTypeToken == entry.ExactTypeToken)
            {
                throw new ArgumentException($"Variant type '{entry.TypeName}' has already been registered on this schema.");
            }
        }

        _variants.Add(entry);
    }

    internal bool TryGetMember(string name, out ModelMemberDescriptor descriptor)
        => _members.TryGetValue(name, out descriptor!);

    internal void CollectRootMemberNames(HashSet<string> names)
    {
        foreach (var key in _members.Keys)
        {
            names.Add(key);
        }

        for (int i = 0; i < _variants.Count; i++)
        {
            _variants[i].Schema.CollectRootMemberNames(names);
        }
    }
}

/// <summary>
/// Zero-reflection schema describing fields, nested classes, embedded unmanaged structs, and polymorphic
/// subtypes of a managed class or interface <typeparamref name="TModel"/> for direct cooperative-GC
/// native compilation via MicroJit 0.4.2 Phases 2–4.
/// </summary>
public sealed class MathClassModelSchema<TModel> : MathClassModelSchemaBase
    where TModel : class
{
    private readonly TModel? _sample;

    internal MathClassModelSchema(TModel? sample, JitTypeToken exactTypeToken, bool ignoreCase)
        : base(typeof(TModel), exactTypeToken, sample is not null, ignoreCase)
    {
        _sample = sample;
    }

    private TModel RequireSample()
        => _sample ?? throw new InvalidOperationException(
            $"Schema for '{typeof(TModel).Name}' was created with MathModelSchema.ForPolymorphic<{typeof(TModel).Name}>() " +
            "and does not have a concrete sample instance. Bind fields on concrete variant schemas registered via Variant<TConcrete>(...), " +
            "or create a concrete schema via MathModelSchema.ForClass<TModel>().");

    /// <summary>
    /// Binds a mutable scalar, enum, <see cref="string"/>, <see cref="DateTime"/>, <see cref="TimeSpan"/>, or
    /// <see cref="Nullable{T}"/> field of <typeparamref name="TModel"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathClassModelSchema<TModel> Field<TField>(string name, ClassFieldRef<TModel, TField> accessor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var sample = RequireSample();
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TField>();
        int byteOffset = JitField.Class(sample, accessor, name).ByteOffset;
        AddMember(ModelMemberDescriptor.CreateScalar(
            name,
            byteOffset,
            kind,
            isNullable,
            hasValOff,
            valOff,
            managedClassGetter: obj => MathModelSchema.ConvertFieldToCalcValue(accessor((TModel)obj))));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> scalar, enum, <see cref="string"/>, <see cref="DateTime"/>, <see cref="TimeSpan"/>, or
    /// <see cref="Nullable{T}"/> field of <typeparamref name="TModel"/> to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathClassModelSchema<TModel> ReadOnlyField<TField>(string name, ReadOnlyClassFieldRef<TModel, TField> accessor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        var sample = RequireSample();
        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyFieldType<TField>();
        int byteOffset = JitField.ReadOnlyClass(sample, accessor, name).ByteOffset;
        AddMember(ModelMemberDescriptor.CreateScalar(
            name,
            byteOffset,
            kind,
            isNullable,
            hasValOff,
            valOff,
            managedClassGetter: obj => MathModelSchema.ConvertFieldToCalcValue(accessor((TModel)obj))));
        return this;
    }

    /// <summary>
    /// Binds a pre-built <see cref="JitField"/> descriptor (including composed <c>SubField</c> descriptors
    /// on embedded structs inside <typeparamref name="TModel"/>) to expression identifier <paramref name="name"/>.
    /// </summary>
    public MathClassModelSchema<TModel> Field(string name, JitField field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(field);
        if (field.IsValueTypeOwner || field.OwnerType != typeof(TModel))
        {
            throw new ArgumentException(
                $"JitField '{field.Name}' belongs to '{field.OwnerType.Name}', expected class '{typeof(TModel).Name}'.",
                nameof(field));
        }

        var (kind, isNullable, hasValOff, valOff) = MathModelSchema.ClassifyJitField(field);
        AddMember(ModelMemberDescriptor.CreateScalar(name, field.ByteOffset, kind, isNullable, hasValOff, valOff));
        return this;
    }

    /// <summary>
    /// Binds a nested managed reference-type field <typeparamref name="TChild"/> (concrete class or polymorphic
    /// base/interface) for direct cooperative-GC object-graph traversal (e.g. <c>customer.tier</c>).
    /// </summary>
    public MathClassModelSchema<TModel> ObjectField<TChild>(
        string name,
        ClassFieldRef<TModel, TChild?> accessor,
        MathClassModelSchema<TChild> childSchema)
        where TChild : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(childSchema);
        var sample = RequireSample();
        var jf = JitField.Class(sample, accessor, name);
        AddMember(ModelMemberDescriptor.CreateNestedObject(
            name,
            jf.ByteOffset,
            childSchema,
            managedObjectGetter: obj => accessor((TModel)obj)));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> nested managed reference-type field <typeparamref name="TChild"/>
    /// for direct cooperative-GC object-graph traversal (e.g. <c>customer.tier</c>).
    /// </summary>
    public MathClassModelSchema<TModel> ReadOnlyObjectField<TChild>(
        string name,
        ReadOnlyClassFieldRef<TModel, TChild?> accessor,
        MathClassModelSchema<TChild> childSchema)
        where TChild : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(childSchema);
        var sample = RequireSample();
        var jf = JitField.ReadOnlyClass(sample, accessor, name);
        AddMember(ModelMemberDescriptor.CreateNestedObject(
            name,
            jf.ByteOffset,
            childSchema,
            managedObjectGetter: obj => accessor((TModel)obj)));
        return this;
    }

    /// <summary>
    /// Binds an embedded unmanaged struct field <typeparamref name="TStruct"/> stored inline inside
    /// <typeparamref name="TModel"/> (MicroJit 0.4.2 Phase 4 <c>ClassStruct</c>), enabling zero-copy
    /// direct subfield access at <c>classFieldOffset + structSubfieldOffset</c> (e.g. <c>bounds.width</c>).
    /// </summary>
    public MathClassModelSchema<TModel> StructField<TStruct>(
        string name,
        ClassFieldRef<TModel, TStruct> accessor,
        MathStructModelSchema<TStruct> structSchema)
        where TStruct : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(structSchema);
        var sample = RequireSample();
        var jf = JitField.ClassStruct(sample, accessor, name);
        AddMember(ModelMemberDescriptor.CreateEmbeddedStruct(
            name,
            jf.ByteOffset,
            structSchema,
            managedStructCopier: (obj, dst) =>
            {
                TStruct copy = accessor((TModel)obj);
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref copy, 1)).CopyTo(dst);
            }));
        return this;
    }

    /// <summary>
    /// Binds a <c>readonly</c> embedded unmanaged struct field <typeparamref name="TStruct"/> stored inline inside
    /// <typeparamref name="TModel"/> (MicroJit 0.4.2 Phase 4 <c>ReadOnlyClassStruct</c>).
    /// </summary>
    public MathClassModelSchema<TModel> ReadOnlyStructField<TStruct>(
        string name,
        ReadOnlyClassFieldRef<TModel, TStruct> accessor,
        MathStructModelSchema<TStruct> structSchema)
        where TStruct : unmanaged
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(structSchema);
        var sample = RequireSample();
        var jf = JitField.ReadOnlyClassStruct(sample, accessor, name);
        AddMember(ModelMemberDescriptor.CreateEmbeddedStruct(
            name,
            jf.ByteOffset,
            structSchema,
            managedStructCopier: (obj, dst) =>
            {
                TStruct copy = accessor((TModel)obj);
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref copy, 1)).CopyTo(dst);
            }));
        return this;
    }

    /// <summary>
    /// Registers a concrete subtype <typeparamref name="TConcrete"/> for MicroJit 0.4.2 Phase 3
    /// Guarded Devirtualization (GDV) and tiered inline-cache specialization.
    /// </summary>
    public MathClassModelSchema<TModel> Variant<TConcrete>(MathClassModelSchema<TConcrete> variantSchema)
        where TConcrete : class, TModel
    {
        ArgumentNullException.ThrowIfNull(variantSchema);
        if (!variantSchema.HasExactTypeToken)
        {
            throw new ArgumentException(
                $"Variant schema for '{typeof(TConcrete).Name}' must be created via MathModelSchema.ForClass<{typeof(TConcrete).Name}>().",
                nameof(variantSchema));
        }

        AddVariant(new PolymorphicVariantEntry(
            variantSchema.ExactTypeToken,
            variantSchema,
            static obj => obj.GetType() == typeof(TConcrete),
            typeof(TConcrete).Name));
        return this;
    }

    /// <summary>
    /// Binds a compile-time constant identifier onto this class (or polymorphic variant) schema.
    /// </summary>
    public MathClassModelSchema<TModel> Constant(string name, CalcValue value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddMember(ModelMemberDescriptor.CreateConstant(name, value));
        return this;
    }
}
