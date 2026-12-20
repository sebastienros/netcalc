using System.Globalization;
using NetCalc.Ast;

namespace NetCalc.Compilation;

/// <summary>
/// Single source of truth for all Tier-1 operator and built-in function semantics across
/// numbers, booleans, strings, dates/durations, and nulls. Used both at compile time (constant folding)
/// and at runtime (MicroJit dynamic helpers).
/// </summary>
internal static class CalcOperations
{
    public static CalcValue EvalUnary(UnaryOp op, CalcValue operand) => op switch
    {
        UnaryOp.Negate => operand.Kind switch
        {
            CalcValueKind.Integer => operand.RawBits == long.MinValue
                ? CalcValue.FromDouble(-(double)long.MinValue)
                : CalcValue.FromInt64(-operand.RawBits),
            CalcValueKind.Number => CalcValue.FromDouble(-operand.AsDouble()),
            CalcValueKind.Duration => CalcValue.FromTimeSpan(-operand.AsTimeSpan()),
            _ => throw new MathEvaluationException($"Cannot negate value of type {operand.Kind}."),
        },
        UnaryOp.Not => CalcValue.FromBoolean(!operand.IsTruthy()),
        _ => throw new MathEvaluationException($"Unsupported unary operator: {op}"),
    };

    public static CalcValue EvalBinary(BinaryOp op, CalcValue left, CalcValue right)
    {
        switch (op)
        {
            case BinaryOp.Add:
                return EvalAdd(left, right);
            case BinaryOp.Subtract:
                return EvalSubtract(left, right);
            case BinaryOp.Multiply:
                return EvalMultiply(left, right);
            case BinaryOp.Divide:
                return EvalDivide(left, right);
            case BinaryOp.Modulo:
                return EvalModulo(left, right);
            case BinaryOp.Power:
                EnsureNumericPair(op, left, right);
                return CalcValue.FromDouble(Math.Pow(left.AsDouble(), right.AsDouble()));
            case BinaryOp.Equal:
                return CalcValue.FromBoolean(left.Equals(right));
            case BinaryOp.NotEqual:
                return CalcValue.FromBoolean(!left.Equals(right));
            case BinaryOp.Less:
                return CalcValue.FromBoolean(CompareValues(left, right, "<") < 0);
            case BinaryOp.LessOrEqual:
                return CalcValue.FromBoolean(CompareValues(left, right, "<=") <= 0);
            case BinaryOp.Greater:
                return CalcValue.FromBoolean(CompareValues(left, right, ">") > 0);
            case BinaryOp.GreaterOrEqual:
                return CalcValue.FromBoolean(CompareValues(left, right, ">=") >= 0);
            case BinaryOp.In:
                return EvalIn(left, right);
            case BinaryOp.Xor:
                return CalcValue.FromBoolean(left.IsTruthy() ^ right.IsTruthy());
            case BinaryOp.And:
                return CalcValue.FromBoolean(left.IsTruthy() && right.IsTruthy());
            case BinaryOp.Or:
                return CalcValue.FromBoolean(left.IsTruthy() || right.IsTruthy());
            case BinaryOp.NullCoalesce:
                return left.IsNull ? right : left;
            default:
                throw new MathEvaluationException($"Unsupported binary operator: {op}");
        }
    }

    private static CalcValue EvalAdd(CalcValue left, CalcValue right)
    {
        if (left.Kind == CalcValueKind.Integer && right.Kind == CalcValueKind.Integer)
        {
            long a = left.RawBits, b = right.RawBits;
            long sum = unchecked(a + b);
            // Overflow check: if signs of a and b match, and sum sign differs, promote to double.
            if (((a ^ sum) & (b ^ sum)) < 0)
            {
                return CalcValue.FromDouble((double)a + b);
            }
            return CalcValue.FromInt64(sum);
        }

        if (left.IsNumeric && right.IsNumeric)
        {
            return CalcValue.FromDouble(left.AsDouble() + right.AsDouble());
        }

        if (left.Kind == CalcValueKind.String && right.Kind == CalcValueKind.String)
        {
            return CalcValue.FromString(string.Concat(left.RawString, right.RawString));
        }

        if (left.Kind == CalcValueKind.DateTime && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromDateTime(left.AsDateTime().Add(right.AsTimeSpan()));
        }

        if (left.Kind == CalcValueKind.Duration && right.Kind == CalcValueKind.DateTime)
        {
            return CalcValue.FromDateTime(right.AsDateTime().Add(left.AsTimeSpan()));
        }

        if (left.Kind == CalcValueKind.Duration && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromTimeSpan(left.AsTimeSpan() + right.AsTimeSpan());
        }

        throw new MathEvaluationException($"Operator '+' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static CalcValue EvalSubtract(CalcValue left, CalcValue right)
    {
        if (left.Kind == CalcValueKind.Integer && right.Kind == CalcValueKind.Integer)
        {
            long a = left.RawBits, b = right.RawBits;
            long diff = unchecked(a - b);
            if (((a ^ b) & (a ^ diff)) < 0)
            {
                return CalcValue.FromDouble((double)a - b);
            }
            return CalcValue.FromInt64(diff);
        }

        if (left.IsNumeric && right.IsNumeric)
        {
            return CalcValue.FromDouble(left.AsDouble() - right.AsDouble());
        }

        if (left.Kind == CalcValueKind.DateTime && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromDateTime(left.AsDateTime().Subtract(right.AsTimeSpan()));
        }

        if (left.Kind == CalcValueKind.DateTime && right.Kind == CalcValueKind.DateTime)
        {
            return CalcValue.FromTimeSpan(left.AsDateTime() - right.AsDateTime());
        }

        if (left.Kind == CalcValueKind.Duration && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromTimeSpan(left.AsTimeSpan() - right.AsTimeSpan());
        }

        throw new MathEvaluationException($"Operator '-' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static CalcValue EvalMultiply(CalcValue left, CalcValue right)
    {
        if (left.Kind == CalcValueKind.Integer && right.Kind == CalcValueKind.Integer)
        {
            try
            {
                return CalcValue.FromInt64(checked(left.RawBits * right.RawBits));
            }
            catch (OverflowException)
            {
                return CalcValue.FromDouble((double)left.RawBits * right.RawBits);
            }
        }

        if (left.IsNumeric && right.IsNumeric)
        {
            return CalcValue.FromDouble(left.AsDouble() * right.AsDouble());
        }

        if (left.Kind == CalcValueKind.Duration && right.IsNumeric)
        {
            return CalcValue.FromTimeSpan(TimeSpan.FromTicks((long)Math.Round(left.RawBits * right.AsDouble())));
        }

        if (left.IsNumeric && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromTimeSpan(TimeSpan.FromTicks((long)Math.Round(left.AsDouble() * right.RawBits)));
        }

        throw new MathEvaluationException($"Operator '*' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static CalcValue EvalDivide(CalcValue left, CalcValue right)
    {
        if (left.IsNumeric && right.IsNumeric)
        {
            // Standard mathematical division produces floating-point (5 / 2 == 2.5).
            return CalcValue.FromDouble(left.AsDouble() / right.AsDouble());
        }

        if (left.Kind == CalcValueKind.Duration && right.IsNumeric)
        {
            return CalcValue.FromTimeSpan(TimeSpan.FromTicks((long)Math.Round(left.RawBits / right.AsDouble())));
        }

        if (left.Kind == CalcValueKind.Duration && right.Kind == CalcValueKind.Duration)
        {
            return CalcValue.FromDouble((double)left.RawBits / right.RawBits);
        }

        throw new MathEvaluationException($"Operator '/' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static CalcValue EvalModulo(CalcValue left, CalcValue right)
    {
        if (left.Kind == CalcValueKind.Integer && right.Kind == CalcValueKind.Integer)
        {
            if (right.RawBits == 0)
            {
                return CalcValue.FromDouble(double.NaN);
            }

            if (left.RawBits == long.MinValue && right.RawBits == -1)
            {
                return CalcValue.FromInt64(0);
            }

            return CalcValue.FromInt64(left.RawBits % right.RawBits);
        }

        if (left.IsNumeric && right.IsNumeric)
        {
            return CalcValue.FromDouble(left.AsDouble() % right.AsDouble());
        }

        throw new MathEvaluationException($"Operator '%' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static CalcValue EvalIn(CalcValue left, CalcValue right)
    {
        if (left.Kind == CalcValueKind.String && right.Kind == CalcValueKind.String)
        {
            return CalcValue.FromBoolean(right.RawString!.Contains(left.RawString!, StringComparison.Ordinal));
        }

        throw new MathEvaluationException($"Operator 'in' cannot be applied to operands of type {left.Kind} and {right.Kind}.");
    }

    private static int CompareValues(CalcValue left, CalcValue right, string opSymbol)
    {
        if (left.Kind == CalcValueKind.Integer && right.Kind == CalcValueKind.Integer)
        {
            return left.RawBits.CompareTo(right.RawBits);
        }

        if (left.IsNumeric && right.IsNumeric)
        {
            return left.AsDouble().CompareTo(right.AsDouble());
        }

        if (left.Kind == right.Kind)
        {
            return left.Kind switch
            {
                CalcValueKind.Boolean => left.RawBits.CompareTo(right.RawBits),
                CalcValueKind.DateTime => left.RawBits.CompareTo(right.RawBits),
                CalcValueKind.Duration => left.RawBits.CompareTo(right.RawBits),
                CalcValueKind.String => string.CompareOrdinal(left.RawString, right.RawString),
                _ => throw new MathEvaluationException($"Operator '{opSymbol}' cannot be applied to values of type {left.Kind}."),
            };
        }

        throw new MathEvaluationException($"Operator '{opSymbol}' cannot compare values of type {left.Kind} and {right.Kind}.");
    }

    private static void EnsureNumericPair(BinaryOp op, CalcValue left, CalcValue right)
    {
        if (!left.IsNumeric || !right.IsNumeric)
        {
            throw new MathEvaluationException($"Operator '{op}' requires numeric operands, got {left.Kind} and {right.Kind}.");
        }
    }

    /// <summary>
    /// Returns true if the named built-in function is recognized for the given argument count.
    /// Also indicates whether the function is pure (safe to constant-fold at compile time).
    /// </summary>
    public static bool IsBuiltInFunction(string name, int arity, out bool isPure)
    {
        string lower = name.ToLowerInvariant();

        // Non-pure temporal functions (must always run at evaluation time).
        if (arity == 0 && lower is "now" or "utcnow" or "today")
        {
            isPure = false;
            return true;
        }

        isPure = true;
        if (lower is "if" && arity == 3) return true;
        if (lower is "coalesce" && arity >= 1) return true;
        if (lower is "concat" && arity >= 1) return true;
        if (lower is "min" or "max" && arity >= 2) return true;

        return arity switch
        {
            1 => lower is
                // Math
                "sqrt" or "abs" or "floor" or "ceil" or "ceiling" or "trunc" or "truncate" or "round" or "sign"
                or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "sinh" or "cosh" or "tanh"
                or "exp" or "ln" or "log" or "log10" or "log2" or "cbrt"
                // Null & Conversions
                or "isnull" or "int" or "double" or "bool" or "string"
                // Strings
                or "length" or "len" or "tolower" or "lower" or "toupper" or "upper" or "trim" or "trimstart" or "trimend"
                // Dates & Durations
                or "date" or "datetime" or "timestamp" or "duration" or "timespan"
                or "days" or "hours" or "minutes" or "seconds" or "milliseconds"
                or "year" or "month" or "day" or "hour" or "minute" or "second" or "millisecond" or "dayofweek" or "dayofyear"
                or "totaldays" or "totalhours" or "totalminutes" or "totalseconds" or "totalmilliseconds",

            2 => lower is
                // Math
                "pow" or "log" or "atan2" or "round" or "hypot"
                // Strings
                or "contains" or "startswith" or "endswith" or "indexof" or "substring" or "slice" or "left" or "right",

            3 => lower is
                // Math
                "clamp"
                // Strings
                or "substring" or "slice" or "replace" or "padleft" or "padright"
                // Dates
                or "date",

            6 => lower is "datetime" or "timestamp",

            _ => false,
        };
    }

    public static CalcValue InvokeBuiltIn(string name, ReadOnlySpan<CalcValue> args)
    {
        string lower = name.ToLowerInvariant();
        int arity = args.Length;

        // Variadic built-ins
        if (lower == "coalesce" && arity >= 1)
        {
            for (int i = 0; i < arity; i++)
            {
                if (!args[i].IsNull)
                {
                    return args[i];
                }
            }
            return CalcValue.Null;
        }

        if (lower == "concat" && arity >= 1)
        {
            if (arity == 1)
            {
                return CalcValue.FromString(args[0].IsNull ? string.Empty : args[0].ToInvariantString());
            }

            if (arity == 2)
            {
                string s0 = args[0].IsNull ? string.Empty : args[0].ToInvariantString();
                string s1 = args[1].IsNull ? string.Empty : args[1].ToInvariantString();
                return CalcValue.FromString(string.Concat(s0, s1));
            }

            var parts = new string[arity];
            for (int i = 0; i < arity; i++)
            {
                parts[i] = args[i].IsNull ? string.Empty : args[i].ToInvariantString();
            }
            return CalcValue.FromString(string.Concat(parts));
        }

        if ((lower == "min" || lower == "max") && arity >= 2)
        {
            bool isMin = lower == "min";
            CalcValue best = args[0];
            for (int i = 1; i < arity; i++)
            {
                int cmp = CompareValues(args[i], best, lower);
                if (isMin ? cmp < 0 : cmp > 0)
                {
                    best = args[i];
                }
            }
            return best;
        }

        if (arity == 0)
        {
            return lower switch
            {
                "now" or "utcnow" => CalcValue.FromDateTime(DateTime.UtcNow),
                "today" => CalcValue.FromDateTime(DateTime.UtcNow.Date),
                _ => throw new MathEvaluationException($"Unknown 0-argument built-in function '{name}'."),
            };
        }

        if (arity == 1)
        {
            var a0 = args[0];
            return lower switch
            {
                // Null & conversions
                "isnull" => CalcValue.FromBoolean(a0.IsNull),
                "int" => ConvertToInt64(a0),
                "double" => ConvertToDouble(a0),
                "bool" => ConvertToBool(a0),
                "string" => CalcValue.FromString(a0.ToInvariantString()),

                // Math
                "sqrt" => CalcValue.FromDouble(Math.Sqrt(a0.AsDouble())),
                "abs" => a0.Kind == CalcValueKind.Integer && a0.RawBits != long.MinValue
                    ? CalcValue.FromInt64(Math.Abs(a0.RawBits))
                    : a0.Kind == CalcValueKind.Duration
                        ? CalcValue.FromTimeSpan(a0.AsTimeSpan().Duration())
                        : CalcValue.FromDouble(Math.Abs(a0.AsDouble())),
                "floor" => CalcValue.FromDouble(Math.Floor(a0.AsDouble())),
                "ceil" or "ceiling" => CalcValue.FromDouble(Math.Ceiling(a0.AsDouble())),
                "trunc" or "truncate" => CalcValue.FromDouble(Math.Truncate(a0.AsDouble())),
                "round" => CalcValue.FromDouble(Math.Round(a0.AsDouble())),
                "sign" => CalcValue.FromInt64(a0.Kind == CalcValueKind.Integer ? Math.Sign(a0.RawBits) : Math.Sign(a0.AsDouble())),
                "sin" => CalcValue.FromDouble(Math.Sin(a0.AsDouble())),
                "cos" => CalcValue.FromDouble(Math.Cos(a0.AsDouble())),
                "tan" => CalcValue.FromDouble(Math.Tan(a0.AsDouble())),
                "asin" => CalcValue.FromDouble(Math.Asin(a0.AsDouble())),
                "acos" => CalcValue.FromDouble(Math.Acos(a0.AsDouble())),
                "atan" => CalcValue.FromDouble(Math.Atan(a0.AsDouble())),
                "sinh" => CalcValue.FromDouble(Math.Sinh(a0.AsDouble())),
                "cosh" => CalcValue.FromDouble(Math.Cosh(a0.AsDouble())),
                "tanh" => CalcValue.FromDouble(Math.Tanh(a0.AsDouble())),
                "exp" => CalcValue.FromDouble(Math.Exp(a0.AsDouble())),
                "ln" or "log" => CalcValue.FromDouble(Math.Log(a0.AsDouble())),
                "log10" => CalcValue.FromDouble(Math.Log10(a0.AsDouble())),
                "log2" => CalcValue.FromDouble(Math.Log2(a0.AsDouble())),
                "cbrt" => CalcValue.FromDouble(Math.Cbrt(a0.AsDouble())),

                // Strings
                "length" or "len" => CalcValue.FromInt64(a0.AsString().Length),
                "tolower" or "lower" => CalcValue.FromString(a0.AsString().ToLowerInvariant()),
                "toupper" or "upper" => CalcValue.FromString(a0.AsString().ToUpperInvariant()),
                "trim" => CalcValue.FromString(a0.AsString().Trim()),
                "trimstart" => CalcValue.FromString(a0.AsString().TrimStart()),
                "trimend" => CalcValue.FromString(a0.AsString().TrimEnd()),

                // Dates & Durations
                "date" => ParseIsoDate(a0.AsString()),
                "datetime" or "timestamp" => ParseIsoTimestamp(a0.AsString()),
                "duration" or "timespan" => ParseDuration(a0.AsString()),
                "days" => CalcValue.FromTimeSpan(TimeSpan.FromDays(a0.AsDouble())),
                "hours" => CalcValue.FromTimeSpan(TimeSpan.FromHours(a0.AsDouble())),
                "minutes" => CalcValue.FromTimeSpan(TimeSpan.FromMinutes(a0.AsDouble())),
                "seconds" => CalcValue.FromTimeSpan(TimeSpan.FromSeconds(a0.AsDouble())),
                "milliseconds" => CalcValue.FromTimeSpan(TimeSpan.FromMilliseconds(a0.AsDouble())),

                "year" => CalcValue.FromInt64(a0.AsDateTime().Year),
                "month" => CalcValue.FromInt64(a0.AsDateTime().Month),
                "day" => CalcValue.FromInt64(a0.AsDateTime().Day),
                "hour" => CalcValue.FromInt64(a0.AsDateTime().Hour),
                "minute" => CalcValue.FromInt64(a0.AsDateTime().Minute),
                "second" => CalcValue.FromInt64(a0.AsDateTime().Second),
                "millisecond" => CalcValue.FromInt64(a0.AsDateTime().Millisecond),
                "dayofweek" => CalcValue.FromInt64((int)a0.AsDateTime().DayOfWeek),
                "dayofyear" => CalcValue.FromInt64(a0.AsDateTime().DayOfYear),

                "totaldays" => CalcValue.FromDouble(a0.AsTimeSpan().TotalDays),
                "totalhours" => CalcValue.FromDouble(a0.AsTimeSpan().TotalHours),
                "totalminutes" => CalcValue.FromDouble(a0.AsTimeSpan().TotalMinutes),
                "totalseconds" => CalcValue.FromDouble(a0.AsTimeSpan().TotalSeconds),
                "totalmilliseconds" => CalcValue.FromDouble(a0.AsTimeSpan().TotalMilliseconds),

                _ => throw new MathEvaluationException($"Unknown 1-argument built-in function '{name}'."),
            };
        }

        if (arity == 2)
        {
            var a0 = args[0];
            var a1 = args[1];
            return lower switch
            {
                // Math
                "pow" => CalcValue.FromDouble(Math.Pow(a0.AsDouble(), a1.AsDouble())),
                "log" => CalcValue.FromDouble(Math.Log(a0.AsDouble(), a1.AsDouble())),
                "atan2" => CalcValue.FromDouble(Math.Atan2(a0.AsDouble(), a1.AsDouble())),
                "round" => CalcValue.FromDouble(Math.Round(a0.AsDouble(), (int)a1.AsInt64())),
                "hypot" => CalcValue.FromDouble(double.Hypot(a0.AsDouble(), a1.AsDouble())),

                // Strings
                "contains" => CalcValue.FromBoolean(a0.AsString().Contains(a1.AsString(), StringComparison.Ordinal)),
                "startswith" => CalcValue.FromBoolean(a0.AsString().StartsWith(a1.AsString(), StringComparison.Ordinal)),
                "endswith" => CalcValue.FromBoolean(a0.AsString().EndsWith(a1.AsString(), StringComparison.Ordinal)),
                "indexof" => CalcValue.FromInt64(a0.AsString().IndexOf(a1.AsString(), StringComparison.Ordinal)),
                "substring" or "slice" => Substring2(a0.AsString(), (int)a1.AsInt64()),
                "left" => Left(a0.AsString(), (int)a1.AsInt64()),
                "right" => Right(a0.AsString(), (int)a1.AsInt64()),

                _ => throw new MathEvaluationException($"Unknown 2-argument built-in function '{name}'."),
            };
        }

        if (arity == 3)
        {
            var a0 = args[0];
            var a1 = args[1];
            var a2 = args[2];
            return lower switch
            {
                "if" => a0.IsTruthy() ? a1 : a2,
                "clamp" => CalcValue.FromDouble(Math.Clamp(a0.AsDouble(), a1.AsDouble(), a2.AsDouble())),
                "substring" or "slice" => Substring3(a0.AsString(), (int)a1.AsInt64(), (int)a2.AsInt64()),
                "replace" => CalcValue.FromString(a0.AsString().Replace(a1.AsString(), a2.AsString(), StringComparison.Ordinal)),
                "padleft" => Pad(a0.AsString(), (int)a1.AsInt64(), a2.AsString(), left: true),
                "padright" => Pad(a0.AsString(), (int)a1.AsInt64(), a2.AsString(), left: false),
                "date" => CalcValue.FromDateTime(new DateTime((int)a0.AsInt64(), (int)a1.AsInt64(), (int)a2.AsInt64(), 0, 0, 0, DateTimeKind.Utc)),
                _ => throw new MathEvaluationException($"Unknown 3-argument built-in function '{name}'."),
            };
        }

        if (arity == 6 && (lower is "datetime" or "timestamp"))
        {
            return CalcValue.FromDateTime(new DateTime(
                (int)args[0].AsInt64(),
                (int)args[1].AsInt64(),
                (int)args[2].AsInt64(),
                (int)args[3].AsInt64(),
                (int)args[4].AsInt64(),
                (int)args[5].AsInt64(),
                DateTimeKind.Utc));
        }

        throw new MathEvaluationException($"Unknown built-in function '{name}' with {arity} argument(s).");
    }

    private static CalcValue ConvertToInt64(CalcValue value) => value.Kind switch
    {
        CalcValueKind.Integer => value,
        CalcValueKind.Number => CalcValue.FromInt64((long)value.AsDouble()),
        CalcValueKind.Boolean => CalcValue.FromInt64(value.AsBoolean() ? 1L : 0L),
        CalcValueKind.String when long.TryParse(value.RawString, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
            => CalcValue.FromInt64(parsed),
        _ => throw new MathEvaluationException($"Cannot convert '{value}' ({value.Kind}) to integer."),
    };

    private static CalcValue ConvertToDouble(CalcValue value) => value.Kind switch
    {
        CalcValueKind.Number => value,
        CalcValueKind.Integer => CalcValue.FromDouble(value.RawBits),
        CalcValueKind.Boolean => CalcValue.FromDouble(value.AsBoolean() ? 1.0 : 0.0),
        CalcValueKind.String when double.TryParse(
                value.RawString,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double parsed)
            => CalcValue.FromDouble(parsed),
        _ => throw new MathEvaluationException($"Cannot convert '{value}' ({value.Kind}) to double."),
    };

    private static CalcValue ConvertToBool(CalcValue value) => value.Kind switch
    {
        CalcValueKind.Boolean => value,
        CalcValueKind.Integer => CalcValue.FromBoolean(value.RawBits != 0),
        CalcValueKind.Number => CalcValue.FromBoolean(value.AsDouble() != 0.0),
        CalcValueKind.Null => CalcValue.False,
        CalcValueKind.String => value.RawString!.Equals("true", StringComparison.OrdinalIgnoreCase)
            ? CalcValue.True
            : value.RawString.Equals("false", StringComparison.OrdinalIgnoreCase)
                ? CalcValue.False
                : throw new MathEvaluationException($"Cannot convert string '{value.RawString}' to boolean."),
        _ => throw new MathEvaluationException($"Cannot convert value of type {value.Kind} to boolean."),
    };

    private static CalcValue Substring2(string s, int start)
    {
        if (start < 0) start = Math.Max(0, s.Length + start);
        if (start >= s.Length) return CalcValue.FromString(string.Empty);
        return CalcValue.FromString(s.Substring(start));
    }

    private static CalcValue Substring3(string s, int start, int length)
    {
        if (start < 0) start = Math.Max(0, s.Length + start);
        if (start >= s.Length || length <= 0) return CalcValue.FromString(string.Empty);
        int clampedLen = Math.Min(length, s.Length - start);
        return CalcValue.FromString(s.Substring(start, clampedLen));
    }

    private static CalcValue Left(string s, int count)
    {
        if (count <= 0) return CalcValue.FromString(string.Empty);
        return CalcValue.FromString(count >= s.Length ? s : s.Substring(0, count));
    }

    private static CalcValue Right(string s, int count)
    {
        if (count <= 0) return CalcValue.FromString(string.Empty);
        return CalcValue.FromString(count >= s.Length ? s : s.Substring(s.Length - count));
    }

    private static CalcValue Pad(string s, int totalWidth, string padStr, bool left)
    {
        if (padStr.Length != 1)
        {
            throw new MathEvaluationException($"Padding character must be a single character, got '{padStr}'.");
        }
        return CalcValue.FromString(left ? s.PadLeft(totalWidth, padStr[0]) : s.PadRight(totalWidth, padStr[0]));
    }

    /// <summary>
    /// Parses a culture-invariant ISO-8601 date string (<c>yyyy-MM-dd</c> or full ISO-8601 timestamp, truncated to UTC date).
    /// </summary>
    public static CalcValue ParseIsoDate(string text)
    {
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return CalcValue.FromDateTime(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        }

        if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            return CalcValue.FromDateTime(dto.UtcDateTime.Date);
        }

        throw new MathEvaluationException($"Invalid ISO-8601 date literal: '{text}'. Expected format like '2026-12-19'.");
    }

    /// <summary>
    /// Parses a culture-invariant ISO-8601 timestamp string into a UTC <see cref="DateTime"/>.
    /// </summary>
    public static CalcValue ParseIsoTimestamp(string text)
    {
        if (DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            return CalcValue.FromDateTime(dto.UtcDateTime);
        }

        throw new MathEvaluationException($"Invalid ISO-8601 timestamp literal: '{text}'. Expected format like '2026-12-19T10:30:00Z'.");
    }

    /// <summary>
    /// Parses a culture-invariant duration string supporting either Go/CEL style (<c>1d2h30m15s500ms</c>, <c>-30m</c>)
    /// or standard invariant <see cref="TimeSpan"/> format (<c>1.02:30:00</c>, <c>00:15:00</c>).
    /// </summary>
    public static CalcValue ParseDuration(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new MathEvaluationException("Duration string cannot be empty.");
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (TryParseCompoundDuration(span, out var compound))
        {
            return CalcValue.FromTimeSpan(compound);
        }

        if (TimeSpan.TryParseExact(span, "c", CultureInfo.InvariantCulture, out var ts))
        {
            return CalcValue.FromTimeSpan(ts);
        }

        throw new MathEvaluationException(
            $"Invalid duration literal: '{text}'. Expected format like '2h30m', '1d12h', '500ms', or '01:30:00'.");
    }

    private static bool TryParseCompoundDuration(ReadOnlySpan<char> span, out TimeSpan result)
    {
        result = default;
        if (span.IsEmpty) return false;

        bool negative = false;
        int pos = 0;
        if (span[pos] == '-')
        {
            negative = true;
            pos++;
        }
        else if (span[pos] == '+')
        {
            pos++;
        }

        if (pos >= span.Length || (!char.IsAsciiDigit(span[pos]) && span[pos] != '.'))
        {
            return false;
        }

        double totalTicks = 0;
        bool parsedAny = false;

        while (pos < span.Length)
        {
            int numStart = pos;
            bool hasDot = false;
            while (pos < span.Length && (char.IsAsciiDigit(span[pos]) || (span[pos] == '.' && !hasDot)))
            {
                if (span[pos] == '.') hasDot = true;
                pos++;
            }

            if (pos == numStart || pos >= span.Length)
            {
                return false;
            }

            if (!double.TryParse(span.Slice(numStart, pos - numStart), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double amount))
            {
                return false;
            }

            int unitStart = pos;
            while (pos < span.Length && char.IsAsciiLetter(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> unit = span.Slice(unitStart, pos - unitStart);
            double ticksPerUnit;
            if (unit.Equals("d", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerDay;
            else if (unit.Equals("h", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerHour;
            else if (unit.Equals("m", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerMinute;
            else if (unit.Equals("s", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerSecond;
            else if (unit.Equals("ms", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerMillisecond;
            else if (unit.Equals("us", StringComparison.OrdinalIgnoreCase))
                ticksPerUnit = TimeSpan.TicksPerMicrosecond;
            else
                return false;

            totalTicks += amount * ticksPerUnit;
            parsedAny = true;
        }

        if (!parsedAny) return false;

        long ticks = (long)Math.Round(negative ? -totalTicks : totalTicks);
        result = TimeSpan.FromTicks(ticks);
        return true;
    }
}
