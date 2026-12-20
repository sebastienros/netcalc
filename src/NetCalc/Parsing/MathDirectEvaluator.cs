using System.Runtime.CompilerServices;

namespace NetCalc.Parsing;

/// <summary>
/// Stack-allocated context passed by value into the source-generated <see cref="MathDirectEvaluator"/>
/// so one-shot numeric evaluations allocate zero AST nodes and zero identifier strings.
/// </summary>
internal readonly struct DirectEvalContext
{
    public readonly Dictionary<string, MathArgument>? ConcreteDict;
    public readonly IReadOnlyDictionary<string, MathArgument>? ReadOnlyDict;
    public readonly IReadOnlyDictionary<string, double>? Constants;
    public readonly IReadOnlyDictionary<string, CalcValue>? ConstantValues;
    public readonly string? K0, K1, K2, K3;
    public readonly MathArgument V0, V1, V2, V3;
    public readonly int InlineCount;
    public readonly bool UseBuiltInConstants;
    public readonly bool IgnoreCase;

    private DirectEvalContext(
        Dictionary<string, MathArgument>? concreteDict,
        IReadOnlyDictionary<string, MathArgument>? readOnlyDict,
        IReadOnlyDictionary<string, double>? constants,
        IReadOnlyDictionary<string, CalcValue>? constantValues,
        string? k0, MathArgument v0,
        string? k1, MathArgument v1,
        string? k2, MathArgument v2,
        string? k3, MathArgument v3,
        int inlineCount,
        bool useBuiltInConstants,
        bool ignoreCase)
    {
        ConcreteDict = concreteDict;
        ReadOnlyDict = readOnlyDict;
        Constants = constants;
        ConstantValues = constantValues;
        K0 = k0; V0 = v0;
        K1 = k1; V1 = v1;
        K2 = k2; V2 = v2;
        K3 = k3; V3 = v3;
        InlineCount = inlineCount;
        UseBuiltInConstants = useBuiltInConstants;
        IgnoreCase = ignoreCase;
    }

    public static DirectEvalContext FromOptions(MathCompileOptions? options)
    {
        if (options is null)
        {
            return new DirectEvalContext(
                null, null, null, null,
                null, default, null, default, null, default, null, default,
                0, useBuiltInConstants: true, ignoreCase: false);
        }

        ExtractDict(options.Arguments, out var concrete, out var ro);
        return new DirectEvalContext(
            concrete, ro, options.Constants, options.ConstantValues,
            null, default, null, default, null, default, null, default,
            0, options.UseBuiltInConstants, options.IgnoreCase);
    }

    public static DirectEvalContext FromDictionary(
        IReadOnlyDictionary<string, MathArgument> arguments,
        MathCompileOptions? options)
    {
        // If options also supply default arguments, let the compiled path handle merging cleanly.
        if (options?.Arguments is { Count: > 0 })
        {
            return default;
        }

        ExtractDict(arguments, out var concrete, out var ro);
        return new DirectEvalContext(
            concrete,
            ro,
            options?.Constants,
            options?.ConstantValues,
            null, default, null, default, null, default, null, default,
            0,
            options?.UseBuiltInConstants ?? true,
            options?.IgnoreCase ?? false);
    }

    public static bool TryFromInlineSpan(
        ReadOnlySpan<(string Name, MathArgument Value)> arguments,
        out DirectEvalContext context)
    {
        if (arguments.Length > 4)
        {
            context = default;
            return false;
        }

        for (int i = 0; i < arguments.Length; i++)
        {
            var val = arguments[i].Value;
            if (val.IsDynamicValue || val.IsDynamicFunction)
            {
                context = default;
                return false;
            }
        }

        string? k0 = null, k1 = null, k2 = null, k3 = null;
        MathArgument v0 = default, v1 = default, v2 = default, v3 = default;

        if (arguments.Length > 0) { k0 = arguments[0].Name; v0 = arguments[0].Value; }
        if (arguments.Length > 1) { k1 = arguments[1].Name; v1 = arguments[1].Value; }
        if (arguments.Length > 2) { k2 = arguments[2].Name; v2 = arguments[2].Value; }
        if (arguments.Length > 3) { k3 = arguments[3].Name; v3 = arguments[3].Value; }

        context = new DirectEvalContext(
            null, null, null, null,
            k0, v0, k1, v1, k2, v2, k3, v3,
            arguments.Length,
            useBuiltInConstants: true,
            ignoreCase: false);
        return true;
    }

    private static void ExtractDict(
        IReadOnlyDictionary<string, MathArgument>? dict,
        out Dictionary<string, MathArgument>? concrete,
        out IReadOnlyDictionary<string, MathArgument>? readOnly)
    {
        if (dict is MathArguments ma)
        {
            concrete = ma.InnerDictionary;
            readOnly = null;
        }
        else if (dict is Dictionary<string, MathArgument> d)
        {
            concrete = d;
            readOnly = null;
        }
        else
        {
            concrete = null;
            readOnly = dict;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryLookupArgument(ReadOnlySpan<char> name, out MathArgument argument)
    {
        if (InlineCount > 0)
        {
            var cmp = IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // Scan from back to front so duplicate keys follow last-write-wins semantics.
            if (InlineCount > 3 && name.Equals(K3, cmp)) { argument = V3; return true; }
            if (InlineCount > 2 && name.Equals(K2, cmp)) { argument = V2; return true; }
            if (InlineCount > 1 && name.Equals(K1, cmp)) { argument = V1; return true; }
            if (name.Equals(K0, cmp)) { argument = V0; return true; }
        }

        if (ConcreteDict is not null)
        {
            if (ConcreteDict.TryGetAlternateLookup<ReadOnlySpan<char>>(out var lookup))
            {
                return lookup.TryGetValue(name, out argument);
            }

            return ConcreteDict.TryGetValue(name.ToString(), out argument);
        }

        if (ReadOnlyDict is not null)
        {
            return ReadOnlyDict.TryGetValue(name.ToString(), out argument);
        }

        argument = default;
        return false;
    }

    public bool TryResolveVariable(ReadOnlySpan<char> name, out double value)
    {
        if (name.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = 1.0;
            return true;
        }

        if (name.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = 0.0;
            return true;
        }

        if (name.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            value = 0;
            return false; // Fall back to Tier-1 dynamic path
        }

        if (ConstantValues is not null)
        {
            string key = name.ToString();
            if (ConstantValues.TryGetValue(key, out var cv))
            {
                if (cv.Kind is CalcValueKind.Number or CalcValueKind.Integer or CalcValueKind.Boolean)
                {
                    value = cv.AsDouble();
                    return true;
                }
                value = 0;
                return false;
            }
        }

        if (Constants is not null)
        {
            if (Constants is Dictionary<string, double> cd && cd.TryGetAlternateLookup<ReadOnlySpan<char>>(out var cl))
            {
                if (cl.TryGetValue(name, out value)) return true;
            }
            else if (Constants.TryGetValue(name.ToString(), out value))
            {
                return true;
            }
        }

        if (TryLookupArgument(name, out var arg))
        {
            if (arg.IsDynamicValue || arg.IsDynamicFunction)
            {
                value = 0;
                return false;
            }

            if (arg.IsValue)
            {
                value = arg.RawValue.AsDouble();
                return true;
            }

            if (arg.Kind is MathArgumentKind.Func0 or MathArgumentKind.Variadic)
            {
                value = arg.ResolveValue(name.ToString());
                return true;
            }

            // Multi-arg function used as variable -> fall back to compiled path for descriptive exception
            value = 0;
            return false;
        }

        if (UseBuiltInConstants)
        {
            if (name.Equals("pi", StringComparison.OrdinalIgnoreCase)) { value = Math.PI; return true; }
            if (name.Equals("e", StringComparison.OrdinalIgnoreCase)) { value = Math.E; return true; }
            if (name.Equals("tau", StringComparison.OrdinalIgnoreCase)) { value = Math.Tau; return true; }
        }

        value = 0;
        return false;
    }

    public bool TryInvokeFunction(ReadOnlySpan<char> name, IReadOnlyList<double> args, out double result)
    {
        int count = args.Count;

        // Custom function override takes precedence over built-ins.
        if (TryLookupArgument(name, out var arg))
        {
            if (!arg.IsFunction || arg.IsDynamicFunction || !arg.CanInvokeWithArity(count))
            {
                result = 0;
                return false;
            }

            string fnName = name.ToString();
            result = count switch
            {
                0 => arg.Invoke0(fnName),
                1 => arg.Invoke1(fnName, args[0]),
                2 => arg.Invoke2(fnName, args[0], args[1]),
                3 => arg.Invoke3(fnName, args[0], args[1], args[2]),
                4 => arg.Invoke4(fnName, args[0], args[1], args[2], args[3]),
                _ => InvokeVariadicList(arg, fnName, args),
            };
            return true;
        }

        // Fast built-in numeric math dispatch (zero allocations via ReadOnlySpan<char>).
        if (count == 1)
        {
            double x = args[0];
            if (name.Equals("sqrt", StringComparison.OrdinalIgnoreCase)) { result = Math.Sqrt(x); return true; }
            if (name.Equals("abs", StringComparison.OrdinalIgnoreCase)) { result = Math.Abs(x); return true; }
            if (name.Equals("floor", StringComparison.OrdinalIgnoreCase)) { result = Math.Floor(x); return true; }
            if (name.Equals("ceil", StringComparison.OrdinalIgnoreCase) || name.Equals("ceiling", StringComparison.OrdinalIgnoreCase)) { result = Math.Ceiling(x); return true; }
            if (name.Equals("trunc", StringComparison.OrdinalIgnoreCase) || name.Equals("truncate", StringComparison.OrdinalIgnoreCase)) { result = Math.Truncate(x); return true; }
            if (name.Equals("round", StringComparison.OrdinalIgnoreCase)) { result = Math.Round(x); return true; }
            if (name.Equals("sign", StringComparison.OrdinalIgnoreCase)) { result = Math.Sign(x); return true; }
            if (name.Equals("sin", StringComparison.OrdinalIgnoreCase)) { result = Math.Sin(x); return true; }
            if (name.Equals("cos", StringComparison.OrdinalIgnoreCase)) { result = Math.Cos(x); return true; }
            if (name.Equals("tan", StringComparison.OrdinalIgnoreCase)) { result = Math.Tan(x); return true; }
            if (name.Equals("asin", StringComparison.OrdinalIgnoreCase)) { result = Math.Asin(x); return true; }
            if (name.Equals("acos", StringComparison.OrdinalIgnoreCase)) { result = Math.Acos(x); return true; }
            if (name.Equals("atan", StringComparison.OrdinalIgnoreCase)) { result = Math.Atan(x); return true; }
            if (name.Equals("sinh", StringComparison.OrdinalIgnoreCase)) { result = Math.Sinh(x); return true; }
            if (name.Equals("cosh", StringComparison.OrdinalIgnoreCase)) { result = Math.Cosh(x); return true; }
            if (name.Equals("tanh", StringComparison.OrdinalIgnoreCase)) { result = Math.Tanh(x); return true; }
            if (name.Equals("exp", StringComparison.OrdinalIgnoreCase)) { result = Math.Exp(x); return true; }
            if (name.Equals("ln", StringComparison.OrdinalIgnoreCase) || name.Equals("log", StringComparison.OrdinalIgnoreCase)) { result = Math.Log(x); return true; }
            if (name.Equals("log10", StringComparison.OrdinalIgnoreCase)) { result = Math.Log10(x); return true; }
            if (name.Equals("log2", StringComparison.OrdinalIgnoreCase)) { result = Math.Log2(x); return true; }
            if (name.Equals("cbrt", StringComparison.OrdinalIgnoreCase)) { result = Math.Cbrt(x); return true; }
            result = 0;
            return false;
        }

        if (count == 2)
        {
            double a = args[0], b = args[1];
            if (name.Equals("min", StringComparison.OrdinalIgnoreCase)) { result = Math.Min(a, b); return true; }
            if (name.Equals("max", StringComparison.OrdinalIgnoreCase)) { result = Math.Max(a, b); return true; }
            if (name.Equals("pow", StringComparison.OrdinalIgnoreCase)) { result = Math.Pow(a, b); return true; }
            if (name.Equals("log", StringComparison.OrdinalIgnoreCase)) { result = Math.Log(a, b); return true; }
            if (name.Equals("atan2", StringComparison.OrdinalIgnoreCase)) { result = Math.Atan2(a, b); return true; }
            if (name.Equals("round", StringComparison.OrdinalIgnoreCase)) { result = Math.Round(a, (int)b); return true; }
            if (name.Equals("hypot", StringComparison.OrdinalIgnoreCase)) { result = double.Hypot(a, b); return true; }
            result = 0;
            return false;
        }

        if (count == 3 && name.Equals("clamp", StringComparison.OrdinalIgnoreCase))
        {
            result = Math.Clamp(args[0], args[1], args[2]);
            return true;
        }

        if (count >= 3)
        {
            if (name.Equals("min", StringComparison.OrdinalIgnoreCase))
            {
                double acc = args[0];
                for (int i = 1; i < count; i++) acc = Math.Min(acc, args[i]);
                result = acc;
                return true;
            }

            if (name.Equals("max", StringComparison.OrdinalIgnoreCase))
            {
                double acc = args[0];
                for (int i = 1; i < count; i++) acc = Math.Max(acc, args[i]);
                result = acc;
                return true;
            }
        }

        result = 0;
        return false;
    }

    private static double InvokeVariadicList(MathArgument arg, string name, IReadOnlyList<double> list)
    {
        Span<double> buf = list.Count <= 32 ? stackalloc double[list.Count] : new double[list.Count];
        for (int i = 0; i < list.Count; i++) buf[i] = list[i];
        return arg.InvokeVariadic(name, buf);
    }
}

/// <summary>
/// Source-generated zero-AST direct numeric evaluator powered by Parlot.
/// Evaluates culture-invariant numeric expressions in a single pass with zero AST allocations.
/// </summary>
internal static partial class MathDirectEvaluator
{
    public static partial bool TryEvaluate(
        string input,
        DirectEvalContext evalCtx,
        out double value);
}
