using System.Runtime.InteropServices;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace NetCalc.Compilation;

internal enum AsciiCaseMode : byte
{
    None = 0,
    ToLower = 1,
    ToUpper = 2,
}

/// <summary>
/// Shared cooperative-GC native UTF-16 <see cref="IrType.ObjPtr"/> string IR emitters using
/// MicroJit 0.4.2's <see cref="ClrObjectLayout"/> and <see cref="IrFunctionBuilder.ObjSliceWindow"/>.
/// Used by both the dynamic Tier-1 cooperative compiler and the typed model compiler.
/// </summary>
internal sealed class NativeStringIrHelpers
{
    private readonly IrModuleBuilder _mb;
    private readonly int _strLenOff = ClrObjectLayout.StringLengthOffset;
    private readonly int _strDataOff = ClrObjectLayout.StringFirstCharOffset;

    private FuncId? _fnStrEquals;
    private FuncId? _fnStrCompareOrdinal;
    private FuncId? _fnStrStartsWith;
    private FuncId? _fnStrEndsWith;
    private FuncId? _fnStrIndexOf;
    private FuncId? _fnStrIndexOfAsciiCase;
    private FuncId? _fnStrEqualsAsciiCase;
    private FuncId? _fnStrStartsWithAsciiCase;
    private FuncId? _fnStrEndsWithAsciiCase;

    public NativeStringIrHelpers(IrModuleBuilder mb)
    {
        _mb = mb;
    }

    /// <summary>
    /// Emits an inline check for <c>str == literal</c> (with optional ASCII case folding on <paramref name="strNonNull"/>).
    /// Jumps to <paramref name="bailoutLabel"/> if <paramref name="caseMode"/> != None and any inspected character is non-ASCII (&gt;= 128).
    /// </summary>
    public ValI32 EmitEqualsLiteral(
        IrFunctionBuilder fn,
        ValObj strNonNull,
        string literal,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        var len = fn.ObjLoadI32(strNonNull, _strLenOff);
        if (literal.Length == 0)
        {
            return fn.Eq(len, fn.ConstI32(0));
        }

        if (caseMode != AsciiCaseMode.None && !IsPureAscii(literal) && bailoutLabel is { } bailNonAscii)
        {
            fn.BranchIfTrue(fn.ConstI32(1), bailNonAscii);
            return fn.ConstI32(0);
        }

        var res = fn.DeclareLocalI32();
        fn.StoreLocal(res, fn.ConstI32(0));

        fn.If(fn.Eq(len, fn.ConstI32(literal.Length)), () =>
        {
            if (caseMode == AsciiCaseMode.None)
            {
                if (literal.Length <= 16)
                {
                    var win = fn.ObjSliceWindow(strNonNull, fn.ConstI32(0), literal.Length, _strLenOff, _strDataOff, sizeof(char));
                    fn.StoreLocal(res, EmitWindowMatchesLiteralExact(fn, win, literal));
                }
                else
                {
                    var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(literal.AsSpan()));
                    fn.StoreLocal(res, EmitInlineMatchesDataAt(fn, strNonNull, fn.ConstI32(0), dataId, literal.Length));
                }
            }
            else if (literal.Length <= 16)
            {
                var win = fn.ObjSliceWindow(strNonNull, fn.ConstI32(0), literal.Length, _strLenOff, _strDataOff, sizeof(char));
                fn.StoreLocal(res, EmitWindowMatchesLiteralAsciiCase(fn, win, literal, caseMode, bailoutLabel));
            }
            else if (bailoutLabel is { } bail)
            {
                fn.Jump(bail);
            }
            else
            {
                var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(literal.AsSpan()));
                fn.StoreLocal(res, EmitInlineMatchesDataAsciiCaseAt(fn, strNonNull, fn.ConstI32(0), dataId, literal.Length, caseMode, bailoutLabel));
            }
        });

        return fn.LoadLocal(res);
    }

    /// <summary>
    /// Emits <c>startsWith(str, prefix)</c> (with optional ASCII case folding on <paramref name="strNonNull"/>).
    /// </summary>
    public ValI32 EmitStartsWithLiteral(
        IrFunctionBuilder fn,
        ValObj strNonNull,
        string prefix,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        if (prefix.Length == 0)
        {
            return fn.ConstI32(1);
        }

        if (caseMode != AsciiCaseMode.None && !IsPureAscii(prefix) && bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.ConstI32(1), bail);
            return fn.ConstI32(0);
        }

        var len = fn.ObjLoadI32(strNonNull, _strLenOff);
        var res = fn.DeclareLocalI32();
        fn.StoreLocal(res, fn.ConstI32(0));

        fn.If(fn.GeS(len, fn.ConstI32(prefix.Length)), () =>
        {
            if (caseMode == AsciiCaseMode.None)
            {
                if (prefix.Length <= 16)
                {
                    var win = fn.ObjSliceWindow(strNonNull, fn.ConstI32(0), prefix.Length, _strLenOff, _strDataOff, sizeof(char));
                    fn.StoreLocal(res, EmitWindowMatchesLiteralExact(fn, win, prefix));
                }
                else
                {
                    var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(prefix.AsSpan()));
                    fn.StoreLocal(res, EmitInlineMatchesDataAt(fn, strNonNull, fn.ConstI32(0), dataId, prefix.Length));
                }
            }
            else if (prefix.Length <= 16)
            {
                var win = fn.ObjSliceWindow(strNonNull, fn.ConstI32(0), prefix.Length, _strLenOff, _strDataOff, sizeof(char));
                fn.StoreLocal(res, EmitWindowMatchesLiteralAsciiCase(fn, win, prefix, caseMode, bailoutLabel));
            }
            else if (bailoutLabel is { } bail2)
            {
                fn.Jump(bail2);
            }
            else
            {
                var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(prefix.AsSpan()));
                fn.StoreLocal(res, EmitInlineMatchesDataAsciiCaseAt(fn, strNonNull, fn.ConstI32(0), dataId, prefix.Length, caseMode, bailoutLabel));
            }
        });

        return fn.LoadLocal(res);
    }

    /// <summary>
    /// Emits <c>endsWith(str, suffix)</c> (with optional ASCII case folding on <paramref name="strNonNull"/>).
    /// </summary>
    public ValI32 EmitEndsWithLiteral(
        IrFunctionBuilder fn,
        ValObj strNonNull,
        string suffix,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        if (suffix.Length == 0)
        {
            return fn.ConstI32(1);
        }

        if (caseMode != AsciiCaseMode.None && !IsPureAscii(suffix) && bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.ConstI32(1), bail);
            return fn.ConstI32(0);
        }

        var len = fn.ObjLoadI32(strNonNull, _strLenOff);
        var res = fn.DeclareLocalI32();
        fn.StoreLocal(res, fn.ConstI32(0));

        fn.If(fn.GeS(len, fn.ConstI32(suffix.Length)), () =>
        {
            var start = fn.Sub(len, fn.ConstI32(suffix.Length));
            if (caseMode == AsciiCaseMode.None)
            {
                if (suffix.Length <= 16)
                {
                    var win = fn.ObjSliceWindow(strNonNull, start, suffix.Length, _strLenOff, _strDataOff, sizeof(char));
                    fn.StoreLocal(res, EmitWindowMatchesLiteralExact(fn, win, suffix));
                }
                else
                {
                    var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(suffix.AsSpan()));
                    fn.StoreLocal(res, EmitInlineMatchesDataAt(fn, strNonNull, start, dataId, suffix.Length));
                }
            }
            else if (suffix.Length <= 16)
            {
                var win = fn.ObjSliceWindow(strNonNull, start, suffix.Length, _strLenOff, _strDataOff, sizeof(char));
                fn.StoreLocal(res, EmitWindowMatchesLiteralAsciiCase(fn, win, suffix, caseMode, bailoutLabel));
            }
            else if (bailoutLabel is { } bail2)
            {
                fn.Jump(bail2);
            }
            else
            {
                var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(suffix.AsSpan()));
                fn.StoreLocal(res, EmitInlineMatchesDataAsciiCaseAt(fn, strNonNull, start, dataId, suffix.Length, caseMode, bailoutLabel));
            }
        });

        return fn.LoadLocal(res);
    }

    /// <summary>
    /// Emits <c>indexOf(str, needle)</c> for a compile-time constant <paramref name="needle"/>.
    /// Returns the 0-based index or <c>-1</c> if not found. Jumps to <paramref name="bailoutLabel"/> on non-ASCII when case folding.
    /// </summary>
    public ValI32 EmitIndexOfLiteral(
        IrFunctionBuilder fn,
        ValObj strNonNull,
        string needle,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        if (needle.Length == 0)
        {
            return fn.ConstI32(0);
        }

        if (caseMode != AsciiCaseMode.None && !IsPureAscii(needle) && bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.ConstI32(1), bail);
            return fn.ConstI32(-1);
        }

        if (caseMode != AsciiCaseMode.None && needle.Length > 16 && bailoutLabel is { } bailLong)
        {
            fn.BranchIfTrue(fn.ConstI32(1), bailLong);
            return fn.ConstI32(-1);
        }

        var len = fn.ObjLoadI32(strNonNull, _strLenOff);
        var res = fn.DeclareLocalI32();
        fn.StoreLocal(res, fn.ConstI32(-1));

        var maxStart = fn.Sub(len, fn.ConstI32(needle.Length));
        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        var lblFound = fn.DefineLabel();

        if (caseMode == AsciiCaseMode.None)
        {
            if (needle.Length <= 16)
            {
                char first = needle[0];
                fn.While(
                    () => fn.LeS(fn.LoadLocal(locIdx), maxStart),
                    () =>
                    {
                        var idx = fn.LoadLocal(locIdx);
                        var win = fn.ObjSliceWindow(strNonNull, idx, needle.Length, _strLenOff, _strDataOff, sizeof(char));
                        if (needle.Length == 1)
                        {
                            fn.If(fn.Eq(fn.WindowLoadU16(win, 0), fn.ConstI32(first)), () =>
                            {
                                fn.StoreLocal(res, idx);
                                fn.Jump(lblFound);
                            });
                        }
                        else
                        {
                            fn.If(EmitWindowMatchesLiteralExact(fn, win, needle), () =>
                            {
                                fn.StoreLocal(res, idx);
                                fn.Jump(lblFound);
                            });
                        }
                        fn.StoreLocal(locIdx, fn.Add(idx, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);
            }
            else
            {
                var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(needle.AsSpan()));
                fn.While(
                    () => fn.LeS(fn.LoadLocal(locIdx), maxStart),
                    () =>
                    {
                        var idx = fn.LoadLocal(locIdx);
                        var matched = EmitInlineMatchesDataAt(fn, strNonNull, idx, dataId, needle.Length);
                        fn.If(matched, () =>
                        {
                            fn.StoreLocal(res, idx);
                            fn.Jump(lblFound);
                        });
                        fn.StoreLocal(locIdx, fn.Add(idx, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);
            }
        }
        else if (needle.Length <= 16)
        {
            fn.While(
                () => fn.LeS(fn.LoadLocal(locIdx), maxStart),
                () =>
                {
                    var idx = fn.LoadLocal(locIdx);
                    var win = fn.ObjSliceWindow(strNonNull, idx, needle.Length, _strLenOff, _strDataOff, sizeof(char));
                    fn.If(EmitWindowMatchesLiteralAsciiCase(fn, win, needle, caseMode, bailoutLabel), () =>
                    {
                        fn.StoreLocal(res, idx);
                        fn.Jump(lblFound);
                    });
                    fn.StoreLocal(locIdx, fn.Add(idx, fn.ConstI32(1)));
                },
                fuelPerIteration: 0);
        }
        else
        {
            var dataId = _mb.AddConstData(MemoryMarshal.AsBytes(needle.AsSpan()));
            fn.While(
                () => fn.LeS(fn.LoadLocal(locIdx), maxStart),
                () =>
                {
                    var idx = fn.LoadLocal(locIdx);
                    var matched = EmitInlineMatchesDataAsciiCaseAt(fn, strNonNull, idx, dataId, needle.Length, caseMode, bailoutLabel);
                    fn.If(matched, () =>
                    {
                        fn.StoreLocal(res, idx);
                        fn.Jump(lblFound);
                    });
                    fn.StoreLocal(locIdx, fn.Add(idx, fn.ConstI32(1)));
                },
                fuelPerIteration: 0);
        }

        fn.MarkLabel(lblFound);
        return fn.LoadLocal(res);
    }

    private ValI32 EmitInlineMatchesDataAt(IrFunctionBuilder fn, ValObj strNonNull, ValI32 startChar, DataId dataId, int charLen)
    {
        var matched = fn.DeclareLocalI32();
        var iLoc = fn.DeclareLocalI32();
        fn.StoreLocal(matched, fn.ConstI32(1));
        fn.StoreLocal(iLoc, fn.ConstI32(0));
        var lblDone = fn.DefineLabel();

        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), fn.ConstI32(charLen)),
            () =>
            {
                var i = fn.LoadLocal(iLoc);
                var win = fn.ObjSliceWindow(strNonNull, fn.Add(startChar, i), 4, _strLenOff, _strDataOff, sizeof(char));
                var sVal = fn.WindowLoadI64(win, 0);
                var dVal = fn.DataLoadI64(dataId, fn.Shl(i, fn.ConstI32(1)));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(sVal, dVal), lblNext);
                fn.StoreLocal(matched, fn.ConstI32(0));
                fn.Jump(lblDone);
                fn.MarkLabel(lblNext);
                fn.StoreLocal(iLoc, fn.Add(i, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), fn.ConstI32(charLen)),
            () =>
            {
                var i = fn.LoadLocal(iLoc);
                var win = fn.ObjSliceWindow(strNonNull, fn.Add(startChar, i), 1, _strLenOff, _strDataOff, sizeof(char));
                var sVal = fn.WindowLoadU16(win, 0);
                var dVal = fn.DataLoadU16(dataId, fn.Shl(i, fn.ConstI32(1)));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(sVal, dVal), lblNext);
                fn.StoreLocal(matched, fn.ConstI32(0));
                fn.Jump(lblDone);
                fn.MarkLabel(lblNext);
                fn.StoreLocal(iLoc, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.MarkLabel(lblDone);
        return fn.LoadLocal(matched);
    }

    private ValI32 EmitInlineMatchesDataAsciiCaseAt(
        IrFunctionBuilder fn,
        ValObj strNonNull,
        ValI32 startChar,
        DataId dataId,
        int charLen,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        var matched = fn.DeclareLocalI32();
        var iLoc = fn.DeclareLocalI32();
        fn.StoreLocal(matched, fn.ConstI32(1));
        fn.StoreLocal(iLoc, fn.ConstI32(0));
        var lblDone = fn.DefineLabel();
        var lo = fn.ConstI32(caseMode == AsciiCaseMode.ToLower ? 'A' : 'a');
        var hi = fn.ConstI32(caseMode == AsciiCaseMode.ToLower ? 'Z' : 'z');
        var delta = fn.ConstI32(caseMode == AsciiCaseMode.ToLower ? 32 : -32);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), fn.ConstI32(charLen)),
            () =>
            {
                var i = fn.LoadLocal(iLoc);
                var win = fn.ObjSliceWindow(strNonNull, fn.Add(startChar, i), 1, _strLenOff, _strDataOff, sizeof(char));
                var ch = fn.WindowLoadU16(win, 0);
                if (bailoutLabel is { } bail)
                {
                    fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), bail);
                }
                var inRange = fn.And(fn.GeS(ch, lo), fn.LeS(ch, hi));
                var folded = fn.Select(inRange, fn.Add(ch, delta), ch);
                var dVal = fn.DataLoadU16(dataId, fn.Shl(i, fn.ConstI32(1)));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(folded, dVal), lblNext);
                fn.StoreLocal(matched, fn.ConstI32(0));
                fn.Jump(lblDone);
                fn.MarkLabel(lblNext);
                fn.StoreLocal(iLoc, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.MarkLabel(lblDone);
        return fn.LoadLocal(matched);
    }

    public ValI32 EmitEqualsStrings(IrFunctionBuilder fn, ValObj s1NonNull, ValObj s2NonNull)
    {
        var helper = GetOrEmitEqualsStringsHelper();
        return fn.CallLocalI32(helper, s1NonNull.AsValue(), s2NonNull.AsValue());
    }

    public ValI32 EmitEqualsStringsAsciiCase(
        IrFunctionBuilder fn,
        ValObj s1NonNull,
        AsciiCaseMode m1,
        ValObj s2NonNull,
        AsciiCaseMode m2,
        IrLabel bailoutLabel)
    {
        var helper = GetOrEmitEqualsStringsAsciiCaseHelper();
        var r = fn.CallLocalI32(
            helper,
            s1NonNull.AsValue(),
            s2NonNull.AsValue(),
            fn.ConstI32((int)m1 | ((int)m2 << 2)).AsValue());
        fn.BranchIfTrue(fn.LtS(r, fn.ConstI32(0)), bailoutLabel);
        return r;
    }

    public ValI32 EmitCompareOrdinal(IrFunctionBuilder fn, ValObj s1NonNull, ValObj s2NonNull)
    {
        var helper = GetOrEmitCompareOrdinalHelper();
        return fn.CallLocalI32(helper, s1NonNull.AsValue(), s2NonNull.AsValue());
    }

    public ValI32 EmitStartsWithStrings(IrFunctionBuilder fn, ValObj sNonNull, ValObj prefixNonNull, AsciiCaseMode caseMode, IrLabel? bailoutLabel)
    {
        if (caseMode == AsciiCaseMode.None)
        {
            var helper = GetOrEmitStartsWithStringsHelper();
            return fn.CallLocalI32(helper, sNonNull.AsValue(), prefixNonNull.AsValue());
        }

        var helperCase = GetOrEmitStartsWithStringsAsciiCaseHelper();
        var r = fn.CallLocalI32(helperCase, sNonNull.AsValue(), prefixNonNull.AsValue(), fn.ConstI32((int)caseMode).AsValue());
        if (bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.LtS(r, fn.ConstI32(0)), bail);
        }
        return r;
    }

    public ValI32 EmitEndsWithStrings(IrFunctionBuilder fn, ValObj sNonNull, ValObj suffixNonNull, AsciiCaseMode caseMode, IrLabel? bailoutLabel)
    {
        if (caseMode == AsciiCaseMode.None)
        {
            var helper = GetOrEmitEndsWithStringsHelper();
            return fn.CallLocalI32(helper, sNonNull.AsValue(), suffixNonNull.AsValue());
        }

        var helperCase = GetOrEmitEndsWithStringsAsciiCaseHelper();
        var r = fn.CallLocalI32(helperCase, sNonNull.AsValue(), suffixNonNull.AsValue(), fn.ConstI32((int)caseMode).AsValue());
        if (bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.LtS(r, fn.ConstI32(0)), bail);
        }
        return r;
    }

    public ValI32 EmitIndexOfStrings(IrFunctionBuilder fn, ValObj sNonNull, ValObj needleNonNull, AsciiCaseMode caseMode, IrLabel? bailoutLabel)
    {
        if (caseMode == AsciiCaseMode.None)
        {
            var helper = GetOrEmitIndexOfStringsHelper();
            return fn.CallLocalI32(helper, sNonNull.AsValue(), needleNonNull.AsValue());
        }

        var helperCase = GetOrEmitIndexOfStringsAsciiCaseHelper();
        var r = fn.CallLocalI32(helperCase, sNonNull.AsValue(), needleNonNull.AsValue(), fn.ConstI32((int)caseMode).AsValue());
        if (bailoutLabel is { } bail)
        {
            fn.BranchIfTrue(fn.Eq(r, fn.ConstI32(-2)), bail);
        }
        return r;
    }

    private static bool IsPureAscii(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] >= 128) return false;
        }
        return true;
    }

    private static ValI32 EmitWindowMatchesLiteralExact(IrFunctionBuilder fn, ValWindow win, string literal)
    {
        ValI32? acc = null;
        int i = 0;
        while (i + 4 <= literal.Length)
        {
            long packed = (long)literal[i]
                | ((long)literal[i + 1] << 16)
                | ((long)literal[i + 2] << 32)
                | ((long)literal[i + 3] << 48);
            var cmp = fn.Eq(fn.WindowLoadI64(win, i * 2), fn.ConstI64(packed));
            acc = acc is { } prev ? fn.And(prev, cmp) : cmp;
            i += 4;
        }

        while (i + 2 <= literal.Length)
        {
            int packed = literal[i] | (literal[i + 1] << 16);
            var cmp = fn.Eq(fn.WindowLoadI32(win, i * 2), fn.ConstI32(packed));
            acc = acc is { } prev ? fn.And(prev, cmp) : cmp;
            i += 2;
        }

        if (i < literal.Length)
        {
            var cmp = fn.Eq(fn.WindowLoadU16(win, i * 2), fn.ConstI32(literal[i]));
            acc = acc is { } prev ? fn.And(prev, cmp) : cmp;
        }

        return acc ?? fn.ConstI32(1);
    }

    private static ValI32 EmitWindowMatchesLiteralAsciiCase(
        IrFunctionBuilder fn,
        ValWindow win,
        string literal,
        AsciiCaseMode caseMode,
        IrLabel? bailoutLabel)
    {
        ValI32? asciiOr = null;
        ValI32? matchAcc = null;
        bool impossibleAscii = false;

        for (int i = 0; i < literal.Length; i++)
        {
            char target = literal[i];
            var ch = fn.WindowLoadU16(win, i * 2);
            asciiOr = asciiOr is { } prevOr ? fn.Or(prevOr, ch) : ch;

            if (caseMode == AsciiCaseMode.ToLower)
            {
                if (target >= 'A' && target <= 'Z')
                {
                    impossibleAscii = true;
                }
                else if (target >= 'a' && target <= 'z')
                {
                    var cmp = fn.Eq(fn.Or(ch, fn.ConstI32(0x20)), fn.ConstI32(target));
                    matchAcc = matchAcc is { } prev ? fn.And(prev, cmp) : cmp;
                }
                else
                {
                    var cmp = fn.Eq(ch, fn.ConstI32(target));
                    matchAcc = matchAcc is { } prev ? fn.And(prev, cmp) : cmp;
                }
            }
            else // ToUpper
            {
                if (target >= 'a' && target <= 'z')
                {
                    impossibleAscii = true;
                }
                else if (target >= 'A' && target <= 'Z')
                {
                    var cmp = fn.Eq(fn.And(ch, fn.ConstI32(~0x20)), fn.ConstI32(target));
                    matchAcc = matchAcc is { } prev ? fn.And(prev, cmp) : cmp;
                }
                else
                {
                    var cmp = fn.Eq(ch, fn.ConstI32(target));
                    matchAcc = matchAcc is { } prev ? fn.And(prev, cmp) : cmp;
                }
            }
        }

        if (bailoutLabel is { } bail && asciiOr is { } orVal)
        {
            fn.BranchIfTrue(fn.GeS(orVal, fn.ConstI32(128)), bail);
        }

        return impossibleAscii ? fn.ConstI32(0) : (matchAcc ?? fn.ConstI32(1));
    }

    private FuncId GetOrEmitEqualsStringsHelper()
    {
        if (_fnStrEquals is { } id) return id;
        var fn = _mb.DefineFunction("str_eq", IrType.I32, IrType.ObjPtr, IrType.ObjPtr);
        var a = fn.CheckNotNull(fn.ArgObj(0));
        var b = fn.CheckNotNull(fn.ArgObj(1));

        var lblDiff = fn.DefineLabel();
        fn.BranchIfFalse(fn.Eq(a, b), lblDiff);
        fn.Return(fn.ConstI32(1));
        fn.MarkLabel(lblDiff);

        var lenA = fn.ObjLoadI32(a, _strLenOff);
        var lenB = fn.ObjLoadI32(b, _strLenOff);
        var lblSameLen = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(lenA, lenB), lblSameLen);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblSameLen);

        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));

        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(locIdx), fn.ConstI32(4)), lenA),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var wa = fn.ObjSliceWindow(a, i, 4, _strLenOff, _strDataOff, sizeof(char));
                var wb = fn.ObjSliceWindow(b, i, 4, _strLenOff, _strDataOff, sizeof(char));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(fn.WindowLoadI64(wa, 0), fn.WindowLoadI64(wb, 0)), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenA),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var wa = fn.ObjSliceWindow(a, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var wb = fn.ObjSliceWindow(b, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(fn.WindowLoadU16(wa, 0), fn.WindowLoadU16(wb, 0)), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        _fnStrEquals = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitCompareOrdinalHelper()
    {
        if (_fnStrCompareOrdinal is { } id) return id;
        var fn = _mb.DefineFunction("str_cmp", IrType.I32, IrType.ObjPtr, IrType.ObjPtr);
        var a = fn.CheckNotNull(fn.ArgObj(0));
        var b = fn.CheckNotNull(fn.ArgObj(1));

        var lblDiff = fn.DefineLabel();
        fn.BranchIfFalse(fn.Eq(a, b), lblDiff);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblDiff);

        var lenA = fn.ObjLoadI32(a, _strLenOff);
        var lenB = fn.ObjLoadI32(b, _strLenOff);
        var minLen = fn.Select(fn.LtS(lenA, lenB), lenA, lenB);

        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));

        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), minLen),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var wa = fn.ObjSliceWindow(a, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var wb = fn.ObjSliceWindow(b, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var ca = fn.WindowLoadU16(wa, 0);
                var cb = fn.WindowLoadU16(wb, 0);
                var diff = fn.Sub(ca, cb);
                var lblEq = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(diff, fn.ConstI32(0)), lblEq);
                fn.Return(diff);
                fn.MarkLabel(lblEq);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.Sub(lenA, lenB));
        _fnStrCompareOrdinal = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitStartsWithStringsHelper()
    {
        if (_fnStrStartsWith is { } id) return id;
        var fn = _mb.DefineFunction("str_sw", IrType.I32, IrType.ObjPtr, IrType.ObjPtr);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(lenS, lenP), lblOk);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblOk);

        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenP),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var ws = fn.ObjSliceWindow(s, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var wp = fn.ObjSliceWindow(p, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(fn.WindowLoadU16(ws, 0), fn.WindowLoadU16(wp, 0)), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        _fnStrStartsWith = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitEndsWithStringsHelper()
    {
        if (_fnStrEndsWith is { } id) return id;
        var fn = _mb.DefineFunction("str_ew", IrType.I32, IrType.ObjPtr, IrType.ObjPtr);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(lenS, lenP), lblOk);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblOk);

        var baseOff = fn.Sub(lenS, lenP);
        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenP),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var ws = fn.ObjSliceWindow(s, fn.Add(baseOff, i), 1, _strLenOff, _strDataOff, sizeof(char));
                var wp = fn.ObjSliceWindow(p, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(fn.WindowLoadU16(ws, 0), fn.WindowLoadU16(wp, 0)), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        _fnStrEndsWith = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitIndexOfStringsHelper()
    {
        if (_fnStrIndexOf is { } id) return id;
        var fn = _mb.DefineFunction("str_idx", IrType.I32, IrType.ObjPtr, IrType.ObjPtr);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);

        var lblNonEmpty = fn.DefineLabel();
        fn.BranchIfFalse(fn.Eq(lenP, fn.ConstI32(0)), lblNonEmpty);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblNonEmpty);

        var maxStart = fn.Sub(lenS, lenP);
        var locI = fn.DeclareLocalI32();
        var locJ = fn.DeclareLocalI32();
        fn.StoreLocal(locI, fn.ConstI32(0));

        fn.While(
            () => fn.LeS(fn.LoadLocal(locI), maxStart),
            () =>
            {
                var i = fn.LoadLocal(locI);
                fn.StoreLocal(locJ, fn.ConstI32(0));
                var lblMismatch = fn.DefineLabel();
                fn.While(
                    () => fn.LtS(fn.LoadLocal(locJ), lenP),
                    () =>
                    {
                        var j = fn.LoadLocal(locJ);
                        var ws = fn.ObjSliceWindow(s, fn.Add(i, j), 1, _strLenOff, _strDataOff, sizeof(char));
                        var wp = fn.ObjSliceWindow(p, j, 1, _strLenOff, _strDataOff, sizeof(char));
                        fn.BranchIfFalse(fn.Eq(fn.WindowLoadU16(ws, 0), fn.WindowLoadU16(wp, 0)), lblMismatch);
                        fn.StoreLocal(locJ, fn.Add(j, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);

                fn.Return(i);
                fn.MarkLabel(lblMismatch);
                fn.StoreLocal(locI, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(-1));
        _fnStrIndexOf = fn.FuncId;
        return fn.FuncId;
    }

    private static ValI32 EmitFoldAsciiChar(IrFunctionBuilder fn, ValI32 ch, ValI32 mode, IrLabel bailoutLabel)
    {
        var loc = fn.DeclareLocalI32();
        fn.StoreLocal(loc, ch);
        fn.If(fn.Ne(mode, fn.ConstI32(0)), () =>
        {
            fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), bailoutLabel);
            var isLower = fn.Eq(mode, fn.ConstI32((int)AsciiCaseMode.ToLower));
            var lo = fn.Select(isLower, fn.ConstI32('A'), fn.ConstI32('a'));
            var hi = fn.Select(isLower, fn.ConstI32('Z'), fn.ConstI32('z'));
            var delta = fn.Select(isLower, fn.ConstI32(32), fn.ConstI32(-32));
            var inRange = fn.And(fn.GeS(ch, lo), fn.LeS(ch, hi));
            fn.StoreLocal(loc, fn.Select(inRange, fn.Add(ch, delta), ch));
        });
        return fn.LoadLocal(loc);
    }

    private FuncId GetOrEmitEqualsStringsAsciiCaseHelper()
    {
        if (_fnStrEqualsAsciiCase is { } id) return id;
        var fn = _mb.DefineFunction("str_eq_ci", IrType.I32, IrType.ObjPtr, IrType.ObjPtr, IrType.I32);
        var a = fn.CheckNotNull(fn.ArgObj(0));
        var b = fn.CheckNotNull(fn.ArgObj(1));
        var packedMode = fn.ArgI32(2);
        var m1 = fn.And(packedMode, fn.ConstI32(3));
        var m2 = fn.And(fn.ShrU(packedMode, fn.ConstI32(2)), fn.ConstI32(3));
        var lblBail = fn.DefineLabel();

        var lenA = fn.ObjLoadI32(a, _strLenOff);
        var lenB = fn.ObjLoadI32(b, _strLenOff);
        var lblSameLen = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(lenA, lenB), lblSameLen);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblSameLen);

        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenA),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var wa = fn.ObjSliceWindow(a, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var wb = fn.ObjSliceWindow(b, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var ca = EmitFoldAsciiChar(fn, fn.WindowLoadU16(wa, 0), m1, lblBail);
                var cb = EmitFoldAsciiChar(fn, fn.WindowLoadU16(wb, 0), m2, lblBail);
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(ca, cb), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        fn.MarkLabel(lblBail);
        fn.Return(fn.ConstI32(-1));
        _fnStrEqualsAsciiCase = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitStartsWithStringsAsciiCaseHelper()
    {
        if (_fnStrStartsWithAsciiCase is { } id) return id;
        var fn = _mb.DefineFunction("str_sw_ci", IrType.I32, IrType.ObjPtr, IrType.ObjPtr, IrType.I32);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));
        var mode = fn.ArgI32(2);
        var lblBail = fn.DefineLabel();

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(lenS, lenP), lblOk);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblOk);

        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenP),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var ws = fn.ObjSliceWindow(s, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var wp = fn.ObjSliceWindow(p, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var cs = EmitFoldAsciiChar(fn, fn.WindowLoadU16(ws, 0), mode, lblBail);
                var cp = fn.WindowLoadU16(wp, 0);
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(cs, cp), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        fn.MarkLabel(lblBail);
        fn.Return(fn.ConstI32(-1));
        _fnStrStartsWithAsciiCase = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitEndsWithStringsAsciiCaseHelper()
    {
        if (_fnStrEndsWithAsciiCase is { } id) return id;
        var fn = _mb.DefineFunction("str_ew_ci", IrType.I32, IrType.ObjPtr, IrType.ObjPtr, IrType.I32);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));
        var mode = fn.ArgI32(2);
        var lblBail = fn.DefineLabel();

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(lenS, lenP), lblOk);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblOk);

        var baseOff = fn.Sub(lenS, lenP);
        var locIdx = fn.DeclareLocalI32();
        fn.StoreLocal(locIdx, fn.ConstI32(0));
        fn.While(
            () => fn.LtS(fn.LoadLocal(locIdx), lenP),
            () =>
            {
                var i = fn.LoadLocal(locIdx);
                var ws = fn.ObjSliceWindow(s, fn.Add(baseOff, i), 1, _strLenOff, _strDataOff, sizeof(char));
                var wp = fn.ObjSliceWindow(p, i, 1, _strLenOff, _strDataOff, sizeof(char));
                var cs = EmitFoldAsciiChar(fn, fn.WindowLoadU16(ws, 0), mode, lblBail);
                var cp = fn.WindowLoadU16(wp, 0);
                var lblNext = fn.DefineLabel();
                fn.BranchIfTrue(fn.Eq(cs, cp), lblNext);
                fn.Return(fn.ConstI32(0));
                fn.MarkLabel(lblNext);
                fn.StoreLocal(locIdx, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(1));
        fn.MarkLabel(lblBail);
        fn.Return(fn.ConstI32(-1));
        _fnStrEndsWithAsciiCase = fn.FuncId;
        return fn.FuncId;
    }

    private FuncId GetOrEmitIndexOfStringsAsciiCaseHelper()
    {
        if (_fnStrIndexOfAsciiCase is { } id) return id;
        var fn = _mb.DefineFunction("str_idx_ci", IrType.I32, IrType.ObjPtr, IrType.ObjPtr, IrType.I32);
        var s = fn.CheckNotNull(fn.ArgObj(0));
        var p = fn.CheckNotNull(fn.ArgObj(1));
        var mode = fn.ArgI32(2);
        var lblBail = fn.DefineLabel();

        var lenS = fn.ObjLoadI32(s, _strLenOff);
        var lenP = fn.ObjLoadI32(p, _strLenOff);

        var lblNonEmpty = fn.DefineLabel();
        fn.BranchIfFalse(fn.Eq(lenP, fn.ConstI32(0)), lblNonEmpty);
        fn.Return(fn.ConstI32(0));
        fn.MarkLabel(lblNonEmpty);

        var maxStart = fn.Sub(lenS, lenP);
        var locI = fn.DeclareLocalI32();
        var locJ = fn.DeclareLocalI32();
        fn.StoreLocal(locI, fn.ConstI32(0));

        fn.While(
            () => fn.LeS(fn.LoadLocal(locI), maxStart),
            () =>
            {
                var i = fn.LoadLocal(locI);
                fn.StoreLocal(locJ, fn.ConstI32(0));
                var lblMismatch = fn.DefineLabel();
                fn.While(
                    () => fn.LtS(fn.LoadLocal(locJ), lenP),
                    () =>
                    {
                        var j = fn.LoadLocal(locJ);
                        var ws = fn.ObjSliceWindow(s, fn.Add(i, j), 1, _strLenOff, _strDataOff, sizeof(char));
                        var wp = fn.ObjSliceWindow(p, j, 1, _strLenOff, _strDataOff, sizeof(char));
                        var cs = EmitFoldAsciiChar(fn, fn.WindowLoadU16(ws, 0), mode, lblBail);
                        var cp = fn.WindowLoadU16(wp, 0);
                        fn.BranchIfFalse(fn.Eq(cs, cp), lblMismatch);
                        fn.StoreLocal(locJ, fn.Add(j, fn.ConstI32(1)));
                    },
                    fuelPerIteration: 0);

                fn.Return(i);
                fn.MarkLabel(lblMismatch);
                fn.StoreLocal(locI, fn.Add(i, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(-1));
        fn.MarkLabel(lblBail);
        fn.Return(fn.ConstI32(-2));
        _fnStrIndexOfAsciiCase = fn.FuncId;
        return fn.FuncId;
    }
}
