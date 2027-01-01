using MicroJit.Ir;
using MicroJit.Runtime;
using NetCalc.Ast;

namespace NetCalc.Compilation;

/// <summary>
/// Compiles eligible Tier-1 dynamic expressions into pure cooperative-GC <see cref="IrType.ObjPtr"/>
/// native machine code using MicroJit 0.4.2's zero-reflection .NET object, string, and array accessors.
/// Executes with zero <see cref="HostHelperRegistry"/> callbacks and zero heap allocations in steady state,
/// returning <c>-1</c> to transparently fall back to <see cref="CalcOperations"/> on runtime type errors,
/// overflows, or non-ASCII Unicode case folding.
/// </summary>
internal static class CooperativeDynamicCompiler
{
    private const long MaxDateTimeTicks = 3155378975999999999L; // DateTime.MaxValue.Ticks

    [Flags]
    private enum KindMask : byte
    {
        None = 0,
        Null = 1 << 0,
        Boolean = 1 << 1,
        Integer = 1 << 2,
        Number = 1 << 3,
        DateTime = 1 << 4,
        Duration = 1 << 5,
        String = 1 << 6,

        Numeric = Integer | Number,
        I64Comparable = Boolean | Integer | DateTime | Duration,
        All = Null | Boolean | Integer | Number | DateTime | Duration | String,
    }

    private static KindMask ToMask(CalcValueKind kind) => kind switch
    {
        CalcValueKind.Null => KindMask.Null,
        CalcValueKind.Boolean => KindMask.Boolean,
        CalcValueKind.Integer => KindMask.Integer,
        CalcValueKind.Number => KindMask.Number,
        CalcValueKind.DateTime => KindMask.DateTime,
        CalcValueKind.Duration => KindMask.Duration,
        CalcValueKind.String => KindMask.String,
        _ => KindMask.All,
    };

    private readonly record struct CoopVal(
        ValI32 Kind,
        ValI64 Bits,
        ValObj Str,
        KindMask PossibleKinds = KindMask.All,
        CalcValueKind? StaticKind = null,
        string? StaticString = null,
        long? StaticBits = null);

    public static bool CanCompile(MathNode folded, MathCompileOptions options)
    {
        bool returnsBool = IsStaticallyBoolean(folded);
        if (!returnsBool && !ClrObjectLayout.IsWriteBarrierSupported && MayReturnString(folded))
        {
            return false;
        }

        return CheckNodeEligible(folded, options, allowCaseFoldChild: false);
    }

    public static bool IsStaticallyBoolean(MathNode node) => node switch
    {
        BooleanLiteralNode => true,
        ConstantValueNode c => c.Value.Kind == CalcValueKind.Boolean,
        UnaryNode { Op: UnaryOp.Not } => true,
        BinaryNode
        {
            Op: BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.LessOrEqual
                or BinaryOp.Greater or BinaryOp.GreaterOrEqual or BinaryOp.In
                or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor
        } => true,
        TernaryNode t => IsStaticallyBoolean(t.WhenTrue) && IsStaticallyBoolean(t.WhenFalse),
        CallNode c => IsStaticallyBooleanCall(c),
        _ => false,
    };

    private static bool IsStaticallyBooleanCall(CallNode c)
    {
        string lower = c.Name.ToLowerInvariant();
        if (lower == "if" && c.Arguments.Length == 3)
        {
            return IsStaticallyBoolean(c.Arguments[1]) && IsStaticallyBoolean(c.Arguments[2]);
        }

        return (lower, c.Arguments.Length) switch
        {
            ("isnull", 1) or ("bool", 1) => true,
            ("startswith", 2) or ("endswith", 2) or ("contains", 2) => true,
            _ => false,
        };
    }

    private static bool MayReturnString(MathNode node) => node switch
    {
        NumberLiteralNode or IntegerLiteralNode or BooleanLiteralNode or NullLiteralNode => false,
        ConstantValueNode c => c.Value.Kind == CalcValueKind.String,
        StringLiteralNode => true,
        UnaryNode => false,
        BinaryNode b => b.Op is BinaryOp.NullCoalesce or BinaryOp.Add,
        TernaryNode t => MayReturnString(t.WhenTrue) || MayReturnString(t.WhenFalse),
        CallNode c when c.Name.Equals("if", StringComparison.OrdinalIgnoreCase) && c.Arguments.Length == 3
            => MayReturnString(c.Arguments[1]) || MayReturnString(c.Arguments[2]),
        CallNode c when c.Name.Equals("coalesce", StringComparison.OrdinalIgnoreCase)
            => c.Arguments.Any(MayReturnString),
        CallNode => false,
        _ => true,
    };

    private static bool CheckNodeEligible(MathNode node, MathCompileOptions options, bool allowCaseFoldChild)
    {
        switch (node)
        {
            case NumberLiteralNode:
            case IntegerLiteralNode:
            case BooleanLiteralNode:
            case StringLiteralNode:
            case NullLiteralNode:
            case ConstantValueNode:
            case VariableNode:
                return true;

            case UnaryNode u:
                return CheckNodeEligible(u.Operand, options, allowCaseFoldChild: false);

            case BinaryNode b:
                if (b.Op == BinaryOp.Add && (IsStaticString(b.Left) || IsStaticString(b.Right)))
                {
                    return false;
                }

                if (b.Op is BinaryOp.Equal or BinaryOp.NotEqual)
                {
                    return CheckNodeEligible(b.Left, options, allowCaseFoldChild: true)
                        && CheckNodeEligible(b.Right, options, allowCaseFoldChild: true);
                }

                if (b.Op == BinaryOp.In)
                {
                    return CheckNodeEligible(b.Left, options, allowCaseFoldChild: false)
                        && CheckNodeEligible(b.Right, options, allowCaseFoldChild: true);
                }

                return CheckNodeEligible(b.Left, options, allowCaseFoldChild: false)
                    && CheckNodeEligible(b.Right, options, allowCaseFoldChild: false);

            case TernaryNode t:
                return CheckNodeEligible(t.Condition, options, allowCaseFoldChild: false)
                    && CheckNodeEligible(t.WhenTrue, options, allowCaseFoldChild: false)
                    && CheckNodeEligible(t.WhenFalse, options, allowCaseFoldChild: false);

            case CallNode c:
                if (HasCompileTimeFunctionOverride(c.Name, options))
                {
                    return false;
                }

                string lower = c.Name.ToLowerInvariant();
                int arity = c.Arguments.Length;

                if (arity == 1 && lower is "tolower" or "lower" or "toupper" or "upper")
                {
                    return allowCaseFoldChild && CheckNodeEligible(c.Arguments[0], options, allowCaseFoldChild: false);
                }

                if (arity == 3 && lower == "if")
                {
                    return CheckNodeEligible(c.Arguments[0], options, false)
                        && CheckNodeEligible(c.Arguments[1], options, false)
                        && CheckNodeEligible(c.Arguments[2], options, false);
                }

                if (arity >= 1 && lower == "coalesce")
                {
                    for (int i = 0; i < arity; i++)
                    {
                        if (!CheckNodeEligible(c.Arguments[i], options, false)) return false;
                    }
                    return true;
                }

                if (arity == 1 && lower is "length" or "len")
                {
                    return CheckNodeEligible(c.Arguments[0], options, allowCaseFoldChild: true);
                }

                if (arity == 2 && lower is "startswith" or "endswith" or "contains" or "indexof")
                {
                    return CheckNodeEligible(c.Arguments[0], options, allowCaseFoldChild: true)
                        && CheckNodeEligible(c.Arguments[1], options, allowCaseFoldChild: false);
                }

                if (arity == 1 && lower is "isnull" or "bool" or "int" or "double"
                    or "sqrt" or "abs" or "floor" or "ceil" or "ceiling" or "trunc" or "truncate"
                    or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "sinh" or "cosh" or "tanh"
                    or "exp" or "ln" or "log" or "log10" or "log2"
                    or "totaldays" or "totalhours" or "totalminutes" or "totalseconds" or "totalmilliseconds"
                    or "hour" or "minute" or "second" or "millisecond" or "dayofweek")
                {
                    return CheckNodeEligible(c.Arguments[0], options, false);
                }

                if (arity == 2 && lower is "pow" or "atan2")
                {
                    return CheckNodeEligible(c.Arguments[0], options, false)
                        && CheckNodeEligible(c.Arguments[1], options, false);
                }

                if (arity == 3 && lower == "clamp")
                {
                    return CheckNodeEligible(c.Arguments[0], options, false)
                        && CheckNodeEligible(c.Arguments[1], options, false)
                        && CheckNodeEligible(c.Arguments[2], options, false);
                }

                if (arity >= 2 && lower is "min" or "max")
                {
                    for (int i = 0; i < arity; i++)
                    {
                        if (!CheckNodeEligible(c.Arguments[i], options, false)) return false;
                    }
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    private static bool IsStaticString(MathNode node) => node switch
    {
        StringLiteralNode => true,
        ConstantValueNode c => c.Value.Kind == CalcValueKind.String,
        _ => false,
    };

    private static bool HasCompileTimeFunctionOverride(string name, MathCompileOptions options)
        => options.Arguments is not null
            && options.Arguments.TryGetValue(name, out var arg)
            && arg.IsFunction;

    private static bool TryGetStaticString(MathNode node, out string value)
    {
        if (node is StringLiteralNode s) { value = s.Value; return true; }
        if (node is ConstantValueNode { Value.Kind: CalcValueKind.String } c) { value = c.Value.RawString!; return true; }
        value = string.Empty;
        return false;
    }

    private static (MathNode Inner, AsciiCaseMode Mode) UnwrapCaseFold(MathNode node)
    {
        if (node is CallNode { Arguments.Length: 1 } c)
        {
            string lower = c.Name.ToLowerInvariant();
            if (lower is "tolower" or "lower") return (c.Arguments[0], AsciiCaseMode.ToLower);
            if (lower is "toupper" or "upper") return (c.Arguments[0], AsciiCaseMode.ToUpper);
        }

        return (node, AsciiCaseMode.None);
    }

    public static CompiledExpression Compile(
        string expressionText,
        MathNode folded,
        MathCompileOptions options,
        List<string> varNames,
        Dictionary<string, int> varIndexMap,
        MathArgument?[]? defaultVarArgs)
    {
        bool returnsBool = IsStaticallyBoolean(folded);

        var constStringList = new List<string>();
        var constStringMap = new Dictionary<string, int>(StringComparer.Ordinal);
        CollectMaterializedConstantStrings(folded, constStringList, constStringMap);

        string[]? constStrings = constStringList.Count > 0 ? constStringList.ToArray() : null;

        var mb = new IrModuleBuilder();
        var fn = constStrings is not null
            ? mb.DefineFunction("eval_coop", IrType.I32, IrType.ObjPtr, IrType.ObjPtr)
            : mb.DefineFunction("eval_coop", IrType.I32, IrType.ObjPtr);

        var ctx = new LoweringContext(mb, fn, varIndexMap, varNames.Count, constStringMap, constStrings);

        if (returnsBool)
        {
            ctx.EmitReturnTopLevelBool(folded);
        }
        else
        {
            var res = ctx.Emit(folded);
            ctx.EmitStoreResult(res);
            fn.Return(fn.ConstI32(0));
        }

        ctx.EmitBailoutBlock();

        var irModule = mb.Build(verify: true);
        var (optimization, tiering) = options.ResolveMicroJitOptimization(isDynamicPath: true);
        var compiledModule = JitCompiler.Compile(
            irModule,
            helpers: null,
            new CompilationOptions
            {
                Backend = options.Backend,
                RetainIr = options.RetainIr,
                CodeArena = options.CodeArena,
                Optimization = optimization,
                Tiering = tiering,
            });

        var evalFn = compiledModule.GetFunction("eval_coop");

        return new CompiledExpression(
            expressionText,
            compiledModule,
            evalFn,
            varNames.ToArray(),
            varIndexMap,
            Array.Empty<CustomFunctionDescriptor>(),
            defaultVarArgs,
            usesBufferParameters: false,
            options.Comparer,
            usesVariadicScratchStack: false,
            isDynamic: true,
            fastResultKind: returnsBool ? CalcValueKind.Boolean : CalcValueKind.Null,
            dynamicModuleState: null,
            compileOptions: options,
            mayTierUpToSimdBatch: false,
            tierTargetLevel: tiering.Enabled ? tiering.TargetOptimization.Level : optimization.Level,
            isCooperativeDynamic: true,
            cooperativeReturnsBool: returnsBool,
            cooperativeConstStrings: constStrings);
    }

    private static void CollectMaterializedConstantStrings(
        MathNode node,
        List<string> list,
        Dictionary<string, int> map)
    {
        switch (node)
        {
            case StringLiteralNode s:
                AddConstString(s.Value, list, map);
                break;

            case ConstantValueNode c when c.Value.Kind == CalcValueKind.String:
                AddConstString(c.Value.RawString!, list, map);
                break;

            case UnaryNode u:
                CollectMaterializedConstantStrings(u.Operand, list, map);
                break;

            case BinaryNode b:
                if (b.Op is BinaryOp.Equal or BinaryOp.NotEqual)
                {
                    var (lInner, _) = UnwrapCaseFold(b.Left);
                    var (rInner, _) = UnwrapCaseFold(b.Right);
                    if (TryGetStaticString(rInner, out _) && !TryGetStaticString(lInner, out _))
                    {
                        CollectMaterializedConstantStrings(lInner, list, map);
                        return;
                    }
                    if (TryGetStaticString(lInner, out _) && !TryGetStaticString(rInner, out _))
                    {
                        CollectMaterializedConstantStrings(rInner, list, map);
                        return;
                    }
                }
                else if (b.Op == BinaryOp.In)
                {
                    var (rInner, _) = UnwrapCaseFold(b.Right);
                    if (TryGetStaticString(b.Left, out _))
                    {
                        CollectMaterializedConstantStrings(rInner, list, map);
                        return;
                    }
                }

                CollectMaterializedConstantStrings(b.Left, list, map);
                CollectMaterializedConstantStrings(b.Right, list, map);
                break;

            case TernaryNode t:
                CollectMaterializedConstantStrings(t.Condition, list, map);
                CollectMaterializedConstantStrings(t.WhenTrue, list, map);
                CollectMaterializedConstantStrings(t.WhenFalse, list, map);
                break;

            case CallNode c:
            {
                string lower = c.Name.ToLowerInvariant();
                if (c.Arguments.Length == 2 && lower is "startswith" or "endswith" or "contains" or "indexof")
                {
                    var (arg0Inner, _) = UnwrapCaseFold(c.Arguments[0]);
                    CollectMaterializedConstantStrings(arg0Inner, list, map);
                    if (!TryGetStaticString(c.Arguments[1], out _))
                    {
                        CollectMaterializedConstantStrings(c.Arguments[1], list, map);
                    }
                    return;
                }

                if (c.Arguments.Length == 1 && lower is "length" or "len")
                {
                    var (arg0Inner, _) = UnwrapCaseFold(c.Arguments[0]);
                    CollectMaterializedConstantStrings(arg0Inner, list, map);
                    return;
                }

                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    CollectMaterializedConstantStrings(c.Arguments[i], list, map);
                }
                break;
            }
        }
    }

    private static void AddConstString(string value, List<string> list, Dictionary<string, int> map)
    {
        if (!map.ContainsKey(value))
        {
            map[value] = list.Count;
            list.Add(value);
        }
    }

    private sealed class LoweringContext
    {
        private readonly IrModuleBuilder _mb;
        private readonly IrFunctionBuilder _fn;
        private readonly Dictionary<string, int> _varIndexMap;
        private readonly Dictionary<string, int> _constStringMap;
        private readonly NativeStringIrHelpers _strings;
        private readonly ValObj _frameNN;
        private readonly ValWindow? _kindsWin;
        private readonly ValWindow? _bitsWin;
        private readonly ValWindow? _strsWin;
        private readonly ValWindow? _constStrsWin;
        private readonly int _refSize = ClrObjectLayout.ReferenceSize;
        private readonly int _strLenOff = ClrObjectLayout.StringLengthOffset;
        private readonly IrLabel _bailoutLabel;

        public LoweringContext(
            IrModuleBuilder mb,
            IrFunctionBuilder fn,
            Dictionary<string, int> varIndexMap,
            int varCount,
            Dictionary<string, int> constStringMap,
            string[]? constStrings)
        {
            _mb = mb;
            _fn = fn;
            _varIndexMap = varIndexMap;
            _constStringMap = constStringMap;
            _strings = new NativeStringIrHelpers(mb);
            _bailoutLabel = fn.DefineLabel();

            _frameNN = fn.CheckNotNull(fn.ArgObj(0));

            // Variables 0..7 live inline on DynamicNativeFrame (zero array chases, zero ObjSliceWindow checks!).
            // Overflow array windows are hoisted only when varCount > 8.
            if (varCount > DynamicNativeFrame.InlineSlotCount)
            {
                var kindsLayout = ClrObjectLayout.GetArrayLayout<byte>();
                var bitsLayout = ClrObjectLayout.GetArrayLayout<long>();
                var strsLayout = ClrObjectLayout.GetArrayLayout<string?>();

                var kindsArr = fn.CheckNotNull(fn.ObjLoadObj(_frameNN, DynamicNativeFrame.KindsOffset));
                _kindsWin = fn.ObjSliceWindow(kindsArr, fn.ConstI32(0), varCount, kindsLayout.LengthOffset, kindsLayout.DataOffset, kindsLayout.ElementSize);

                var bitsArr = fn.CheckNotNull(fn.ObjLoadObj(_frameNN, DynamicNativeFrame.BitsOffset));
                _bitsWin = fn.ObjSliceWindow(bitsArr, fn.ConstI32(0), varCount, bitsLayout.LengthOffset, bitsLayout.DataOffset, bitsLayout.ElementSize);

                var strsArr = fn.CheckNotNull(fn.ObjLoadObj(_frameNN, DynamicNativeFrame.StringsOffset));
                _strsWin = fn.ObjSliceWindow(strsArr, fn.ConstI32(0), varCount, strsLayout.LengthOffset, strsLayout.DataOffset, strsLayout.ElementSize, writable: false, allowObjLoad: true);
            }

            if (constStrings is { Length: > 0 })
            {
                var strsLayout = ClrObjectLayout.GetArrayLayout<string?>();
                var constArr = fn.CheckNotNull(fn.ArgObj(1));
                _constStrsWin = fn.ObjSliceWindow(constArr, fn.ConstI32(0), constStrings.Length, strsLayout.LengthOffset, strsLayout.DataOffset, strsLayout.ElementSize, writable: false, allowObjLoad: true);
            }
        }

        private ValI32 LoadVarKind(int idx)
            => idx < DynamicNativeFrame.InlineSlotCount
                ? _fn.ObjLoadU8(_frameNN, DynamicNativeFrame.InlineKOffsets[idx])
                : _fn.WindowLoadU8(_kindsWin!.Value, idx);

        private ValI64 LoadVarBits(int idx)
            => idx < DynamicNativeFrame.InlineSlotCount
                ? _fn.ObjLoadI64(_frameNN, DynamicNativeFrame.InlineBOffsets[idx])
                : _fn.WindowLoadI64(_bitsWin!.Value, idx * sizeof(long));

        private ValObj LoadVarStr(int idx)
            => idx < DynamicNativeFrame.InlineSlotCount
                ? _fn.ObjLoadObj(_frameNN, DynamicNativeFrame.InlineSOffsets[idx])
                : _fn.WindowLoadObj(_strsWin!.Value, idx * _refSize);

        public void EmitBailoutBlock()
        {
            _fn.MarkLabel(_bailoutLabel);
            _fn.Return(_fn.ConstI32(-1));
        }

        public void EmitStoreResult(CoopVal val)
        {
            _fn.ObjStoreU8(_frameNN, DynamicNativeFrame.ResultKindOffset, val.Kind);
            _fn.ObjStoreI64(_frameNN, DynamicNativeFrame.ResultBitsOffset, val.Bits);
            if ((val.PossibleKinds & KindMask.String) != 0)
            {
                _fn.ObjStoreObj(_frameNN, DynamicNativeFrame.ResultStringOffset, val.Str);
            }
        }

        /// <summary>
        /// Emits top-level boolean return with flat short-circuit returns on conjunction chains (<c>a and b and c</c>).
        /// </summary>
        public void EmitReturnTopLevelBool(MathNode node)
        {
            if (node is BinaryNode { Op: BinaryOp.And } andNode)
            {
                var lblFalse = _fn.DefineLabel();
                EmitJumpIfFalse(andNode.Left, lblFalse);
                EmitJumpIfFalse(andNode.Right, lblFalse);
                _fn.Return(_fn.ConstI32(1));
                _fn.MarkLabel(lblFalse);
                _fn.Return(_fn.ConstI32(0));
                return;
            }

            _fn.Return(EmitBool(node));
        }

        private void EmitJumpIfFalse(MathNode node, IrLabel falseLabel)
        {
            if (node is BinaryNode { Op: BinaryOp.And } andNode)
            {
                EmitJumpIfFalse(andNode.Left, falseLabel);
                EmitJumpIfFalse(andNode.Right, falseLabel);
                return;
            }

            if (node is BinaryNode { Op: BinaryOp.Or } orNode)
            {
                var lblTrue = _fn.DefineLabel();
                EmitJumpIfTrue(orNode.Left, lblTrue);
                EmitJumpIfFalse(orNode.Right, falseLabel);
                _fn.MarkLabel(lblTrue);
                return;
            }

            _fn.BranchIfFalse(EmitBool(node), falseLabel);
        }

        private void EmitJumpIfTrue(MathNode node, IrLabel trueLabel)
        {
            if (node is BinaryNode { Op: BinaryOp.Or } orNode)
            {
                EmitJumpIfTrue(orNode.Left, trueLabel);
                EmitJumpIfTrue(orNode.Right, trueLabel);
                return;
            }

            _fn.BranchIfTrue(EmitBool(node), trueLabel);
        }

        public ValI32 EmitBool(MathNode node)
        {
            switch (node)
            {
                case BooleanLiteralNode b:
                    return _fn.ConstI32(b.Value ? 1 : 0);

                case NullLiteralNode:
                    return _fn.ConstI32(0);

                case IntegerLiteralNode i:
                    return _fn.ConstI32(i.Value != 0 ? 1 : 0);

                case NumberLiteralNode n:
                    return _fn.ConstI32(n.Value != 0.0 ? 1 : 0);

                case StringLiteralNode s:
                    return _fn.ConstI32(s.Value.Length > 0 ? 1 : 0);

                case ConstantValueNode c:
                    return _fn.ConstI32(c.Value.IsTruthy() ? 1 : 0);

                case VariableNode v:
                    return EmitVarIsTruthy(_varIndexMap[v.Name]);

                case UnaryNode { Op: UnaryOp.Not } u:
                    return _fn.Eq(EmitBool(u.Operand), _fn.ConstI32(0));

                case BinaryNode b:
                    switch (b.Op)
                    {
                        case BinaryOp.And:
                        {
                            var res = _fn.DeclareLocalI32();
                            var lhs = EmitBool(b.Left);
                            _fn.IfElse(
                                lhs,
                                () => _fn.StoreLocal(res, EmitBool(b.Right)),
                                () => _fn.StoreLocal(res, _fn.ConstI32(0)));
                            return _fn.LoadLocal(res);
                        }

                        case BinaryOp.Or:
                        {
                            var res = _fn.DeclareLocalI32();
                            var lhs = EmitBool(b.Left);
                            _fn.IfElse(
                                lhs,
                                () => _fn.StoreLocal(res, _fn.ConstI32(1)),
                                () => _fn.StoreLocal(res, EmitBool(b.Right)));
                            return _fn.LoadLocal(res);
                        }

                        case BinaryOp.Xor:
                            return _fn.Xor(EmitBool(b.Left), EmitBool(b.Right));

                        case BinaryOp.Equal:
                            return EmitEquality(b.Left, b.Right, negate: false);

                        case BinaryOp.NotEqual:
                            return EmitEquality(b.Left, b.Right, negate: true);

                        case BinaryOp.Less:
                        case BinaryOp.LessOrEqual:
                        case BinaryOp.Greater:
                        case BinaryOp.GreaterOrEqual:
                            return EmitRelational(b.Op, b.Left, b.Right);

                        case BinaryOp.In:
                            return EmitIn(b.Left, b.Right);
                    }
                    break;

                case TernaryNode t when IsStaticallyBoolean(t.WhenTrue) && IsStaticallyBoolean(t.WhenFalse):
                {
                    var res = _fn.DeclareLocalI32();
                    var cond = EmitBool(t.Condition);
                    _fn.IfElse(
                        cond,
                        () => _fn.StoreLocal(res, EmitBool(t.WhenTrue)),
                        () => _fn.StoreLocal(res, EmitBool(t.WhenFalse)));
                    return _fn.LoadLocal(res);
                }

                case CallNode c:
                {
                    string lower = c.Name.ToLowerInvariant();
                    if (lower == "if" && c.Arguments.Length == 3 && IsStaticallyBoolean(c.Arguments[1]) && IsStaticallyBoolean(c.Arguments[2]))
                    {
                        var res = _fn.DeclareLocalI32();
                        var cond = EmitBool(c.Arguments[0]);
                        _fn.IfElse(
                            cond,
                            () => _fn.StoreLocal(res, EmitBool(c.Arguments[1])),
                            () => _fn.StoreLocal(res, EmitBool(c.Arguments[2])));
                        return _fn.LoadLocal(res);
                    }

                    if (lower == "isnull" && c.Arguments.Length == 1)
                    {
                        if (c.Arguments[0] is VariableNode vn)
                        {
                            return _fn.Eq(LoadVarKind(_varIndexMap[vn.Name]), _fn.ConstI32((int)CalcValueKind.Null));
                        }
                        var v = Emit(c.Arguments[0]);
                        return _fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Null));
                    }

                    if (lower == "startswith" && c.Arguments.Length == 2)
                    {
                        return EmitStringPredicate(c.Arguments[0], c.Arguments[1], StringPredKind.StartsWith);
                    }

                    if (lower == "endswith" && c.Arguments.Length == 2)
                    {
                        return EmitStringPredicate(c.Arguments[0], c.Arguments[1], StringPredKind.EndsWith);
                    }

                    if (lower == "contains" && c.Arguments.Length == 2)
                    {
                        return EmitStringPredicate(c.Arguments[0], c.Arguments[1], StringPredKind.Contains);
                    }

                    if (lower == "bool" && c.Arguments.Length == 1)
                    {
                        return EmitConvertToBool(Emit(c.Arguments[0]));
                    }
                    break;
                }
            }

            return EmitIsTruthy(Emit(node));
        }

        private enum StringPredKind : byte { StartsWith, EndsWith, Contains }

        private ValI32 EmitVarIsTruthy(int varIdx)
        {
            var kind = LoadVarKind(varIdx);
            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblNotBoolInt = _fn.DefineLabel();
            var lblNotNull = _fn.DefineLabel();
            var lblNotNum = _fn.DefineLabel();

            var isBoolOrInt = _fn.Or(
                _fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Boolean)),
                _fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(isBoolOrInt, lblNotBoolInt);
            _fn.StoreLocal(res, _fn.Ne(LoadVarBits(varIdx), _fn.ConstI64(0)));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotBoolInt);
            _fn.BranchIfFalse(_fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Null)), lblNotNull);
            _fn.StoreLocal(res, _fn.ConstI32(0));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNull);
            _fn.BranchIfFalse(_fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
            _fn.StoreLocal(res, _fn.Ne(_fn.BitCastToF64(LoadVarBits(varIdx)), _fn.ConstF64(0.0)));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNum);
            _fn.BranchIfFalse(_fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
            var sNN = _fn.CheckNotNull(LoadVarStr(varIdx));
            _fn.StoreLocal(res, _fn.GtS(_fn.ObjLoadI32(sNN, _strLenOff), _fn.ConstI32(0)));

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitIsTruthy(CoopVal val)
        {
            if (val.StaticKind is { } sk)
            {
                return sk switch
                {
                    CalcValueKind.Null => _fn.ConstI32(0),
                    CalcValueKind.Boolean or CalcValueKind.Integer => _fn.Ne(val.Bits, _fn.ConstI64(0)),
                    CalcValueKind.Number => _fn.Ne(_fn.BitCastToF64(val.Bits), _fn.ConstF64(0.0)),
                    CalcValueKind.String => _fn.GtS(_fn.ObjLoadI32(_fn.CheckNotNull(val.Str), _strLenOff), _fn.ConstI32(0)),
                    _ => EmitBailoutI32(),
                };
            }

            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblNotBoolInt = _fn.DefineLabel();
            var lblNotNull = _fn.DefineLabel();
            var lblNotNum = _fn.DefineLabel();

            var isBoolOrInt = _fn.Or(
                _fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Boolean)),
                _fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(isBoolOrInt, lblNotBoolInt);
            _fn.StoreLocal(res, _fn.Ne(val.Bits, _fn.ConstI64(0)));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotBoolInt);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Null)), lblNotNull);
            _fn.StoreLocal(res, _fn.ConstI32(0));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNull);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
            _fn.StoreLocal(res, _fn.Ne(_fn.BitCastToF64(val.Bits), _fn.ConstF64(0.0)));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNum);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
            var sNN = _fn.CheckNotNull(val.Str);
            _fn.StoreLocal(res, _fn.GtS(_fn.ObjLoadI32(sNN, _strLenOff), _fn.ConstI32(0)));

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitConvertToBool(CoopVal val)
        {
            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblNotBoolInt = _fn.DefineLabel();
            var lblNotNull = _fn.DefineLabel();

            var isBoolOrInt = _fn.Or(
                _fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Boolean)),
                _fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(isBoolOrInt, lblNotBoolInt);
            _fn.StoreLocal(res, _fn.Ne(val.Bits, _fn.ConstI64(0)));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotBoolInt);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Null)), lblNotNull);
            _fn.StoreLocal(res, _fn.ConstI32(0));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNull);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Number)), _bailoutLabel);
            _fn.StoreLocal(res, _fn.Ne(_fn.BitCastToF64(val.Bits), _fn.ConstF64(0.0)));

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitBailoutI32()
        {
            _fn.BranchIfTrue(_fn.ConstI32(1), _bailoutLabel);
            return _fn.ConstI32(0);
        }

        public CoopVal Emit(MathNode node)
        {
            switch (node)
            {
                case NullLiteralNode:
                    return new CoopVal(
                        _fn.ConstI32((int)CalcValueKind.Null),
                        _fn.ConstI64(0),
                        _fn.ConstNullObj(),
                        KindMask.Null,
                        CalcValueKind.Null,
                        StaticBits: 0);

                case BooleanLiteralNode b:
                    return new CoopVal(
                        _fn.ConstI32((int)CalcValueKind.Boolean),
                        _fn.ConstI64(b.Value ? 1L : 0L),
                        _fn.ConstNullObj(),
                        KindMask.Boolean,
                        CalcValueKind.Boolean,
                        StaticBits: b.Value ? 1L : 0L);

                case IntegerLiteralNode i:
                    return new CoopVal(
                        _fn.ConstI32((int)CalcValueKind.Integer),
                        _fn.ConstI64(i.Value),
                        _fn.ConstNullObj(),
                        KindMask.Integer,
                        CalcValueKind.Integer,
                        StaticBits: i.Value);

                case NumberLiteralNode n:
                {
                    long bits = BitConverter.DoubleToInt64Bits(n.Value);
                    return new CoopVal(
                        _fn.ConstI32((int)CalcValueKind.Number),
                        _fn.ConstI64(bits),
                        _fn.ConstNullObj(),
                        KindMask.Number,
                        CalcValueKind.Number,
                        StaticBits: bits);
                }

                case StringLiteralNode s:
                    return EmitConstString(s.Value);

                case ConstantValueNode c:
                    if (c.Value.Kind == CalcValueKind.String)
                    {
                        return EmitConstString(c.Value.RawString!);
                    }
                    return new CoopVal(
                        _fn.ConstI32((int)c.Value.Kind),
                        _fn.ConstI64(c.Value.RawBits),
                        _fn.ConstNullObj(),
                        ToMask(c.Value.Kind),
                        c.Value.Kind,
                        StaticBits: c.Value.RawBits);

                case VariableNode v:
                    return EmitVariable(v);

                case UnaryNode u:
                    return EmitUnary(u);

                case BinaryNode b:
                    return EmitBinary(b);

                case TernaryNode t:
                    return EmitTernary(t.Condition, t.WhenTrue, t.WhenFalse);

                case CallNode c:
                    return EmitCall(c);

                default:
                    throw new MathEvaluationException($"Unsupported AST node: {node.GetType().Name}");
            }
        }

        private CoopVal EmitConstString(string value)
        {
            int idx = _constStringMap[value];
            var strObj = _fn.WindowLoadObj(_constStrsWin!.Value, idx * _refSize);
            return new CoopVal(
                _fn.ConstI32((int)CalcValueKind.String),
                _fn.ConstI64(0),
                strObj,
                KindMask.String,
                CalcValueKind.String,
                StaticString: value);
        }

        private CoopVal EmitVariable(VariableNode v)
        {
            int idx = _varIndexMap[v.Name];
            return new CoopVal(LoadVarKind(idx), LoadVarBits(idx), LoadVarStr(idx), KindMask.All);
        }

        private CoopVal WrapBool(ValI32 b)
            => new CoopVal(
                _fn.ConstI32((int)CalcValueKind.Boolean),
                _fn.ToI64(b),
                _fn.ConstNullObj(),
                KindMask.Boolean,
                CalcValueKind.Boolean);

        private CoopVal WrapInt64(ValI64 v)
            => new CoopVal(
                _fn.ConstI32((int)CalcValueKind.Integer),
                v,
                _fn.ConstNullObj(),
                KindMask.Integer,
                CalcValueKind.Integer);

        private CoopVal WrapDouble(ValF64 v)
            => new CoopVal(
                _fn.ConstI32((int)CalcValueKind.Number),
                _fn.BitCastToI64(v),
                _fn.ConstNullObj(),
                KindMask.Number,
                CalcValueKind.Number);

        private CoopVal EmitUnary(UnaryNode u)
        {
            if (u.Op == UnaryOp.Not)
            {
                return WrapBool(EmitBool(u));
            }

            var op = Emit(u.Operand);
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var lblDone = _fn.DefineLabel();
            var lblNotInt = _fn.DefineLabel();
            var lblNotNum = _fn.DefineLabel();

            _fn.BranchIfFalse(_fn.Eq(op.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), lblNotInt);
            _fn.BranchIfTrue(_fn.Eq(op.Bits, _fn.ConstI64(long.MinValue)), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
            _fn.StoreLocal(resBits, _fn.Neg(op.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotInt);
            _fn.BranchIfFalse(_fn.Eq(op.Kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Neg(_fn.BitCastToF64(op.Bits))));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNum);
            _fn.BranchIfFalse(_fn.Eq(op.Kind, _fn.ConstI32((int)CalcValueKind.Duration)), _bailoutLabel);
            _fn.BranchIfTrue(_fn.Eq(op.Bits, _fn.ConstI64(long.MinValue)), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
            _fn.StoreLocal(resBits, _fn.Neg(op.Bits));

            _fn.MarkLabel(lblDone);
            return new CoopVal(
                _fn.LoadLocal(resKind),
                _fn.LoadLocal(resBits),
                _fn.ConstNullObj(),
                op.PossibleKinds & (KindMask.Integer | KindMask.Number | KindMask.Duration));
        }

        private CoopVal EmitTernary(MathNode condNode, MathNode whenTrue, MathNode whenFalse)
        {
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var resStr = _fn.DeclareLocalObj();
            KindMask maskT = KindMask.All, maskF = KindMask.All;

            var cond = EmitBool(condNode);
            _fn.IfElse(
                cond,
                () =>
                {
                    var t = Emit(whenTrue);
                    maskT = t.PossibleKinds;
                    _fn.StoreLocal(resKind, t.Kind);
                    _fn.StoreLocal(resBits, t.Bits);
                    _fn.StoreLocal(resStr, t.Str);
                },
                () =>
                {
                    var f = Emit(whenFalse);
                    maskF = f.PossibleKinds;
                    _fn.StoreLocal(resKind, f.Kind);
                    _fn.StoreLocal(resBits, f.Bits);
                    _fn.StoreLocal(resStr, f.Str);
                });

            KindMask combined = maskT | maskF;
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.LoadLocal(resStr), combined);
        }

        private CoopVal EmitNullCoalesce(MathNode leftNode, MathNode rightNode)
        {
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var resStr = _fn.DeclareLocalObj();

            var lhs = Emit(leftNode);
            KindMask rhsMask = KindMask.All;
            var isNull = _fn.Eq(lhs.Kind, _fn.ConstI32((int)CalcValueKind.Null));
            _fn.IfElse(
                isNull,
                () =>
                {
                    var rhs = Emit(rightNode);
                    rhsMask = rhs.PossibleKinds;
                    _fn.StoreLocal(resKind, rhs.Kind);
                    _fn.StoreLocal(resBits, rhs.Bits);
                    _fn.StoreLocal(resStr, rhs.Str);
                },
                () =>
                {
                    _fn.StoreLocal(resKind, lhs.Kind);
                    _fn.StoreLocal(resBits, lhs.Bits);
                    _fn.StoreLocal(resStr, lhs.Str);
                });

            KindMask combined = (lhs.PossibleKinds & ~KindMask.Null) | rhsMask;
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.LoadLocal(resStr), combined);
        }

        private CoopVal EmitCoalesce(MathNode[] args, int index)
        {
            if (index == args.Length - 1)
            {
                return Emit(args[index]);
            }

            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var resStr = _fn.DeclareLocalObj();

            var cur = Emit(args[index]);
            KindMask nextMask = KindMask.All;
            var isNull = _fn.Eq(cur.Kind, _fn.ConstI32((int)CalcValueKind.Null));
            _fn.IfElse(
                isNull,
                () =>
                {
                    var next = EmitCoalesce(args, index + 1);
                    nextMask = next.PossibleKinds;
                    _fn.StoreLocal(resKind, next.Kind);
                    _fn.StoreLocal(resBits, next.Bits);
                    _fn.StoreLocal(resStr, next.Str);
                },
                () =>
                {
                    _fn.StoreLocal(resKind, cur.Kind);
                    _fn.StoreLocal(resBits, cur.Bits);
                    _fn.StoreLocal(resStr, cur.Str);
                });

            KindMask combined = (cur.PossibleKinds & ~KindMask.Null) | nextMask;
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.LoadLocal(resStr), combined);
        }

        private CoopVal EmitBinary(BinaryNode b)
        {
            switch (b.Op)
            {
                case BinaryOp.And:
                case BinaryOp.Or:
                case BinaryOp.Xor:
                case BinaryOp.Equal:
                case BinaryOp.NotEqual:
                case BinaryOp.Less:
                case BinaryOp.LessOrEqual:
                case BinaryOp.Greater:
                case BinaryOp.GreaterOrEqual:
                case BinaryOp.In:
                    return WrapBool(EmitBool(b));

                case BinaryOp.NullCoalesce:
                    return EmitNullCoalesce(b.Left, b.Right);

                case BinaryOp.Add:
                    return EmitAdd(Emit(b.Left), Emit(b.Right));

                case BinaryOp.Subtract:
                    return EmitSubtract(Emit(b.Left), Emit(b.Right));

                case BinaryOp.Multiply:
                    return EmitMultiply(Emit(b.Left), Emit(b.Right));

                case BinaryOp.Divide:
                    return EmitDivide(Emit(b.Left), Emit(b.Right));

                case BinaryOp.Modulo:
                    return EmitModulo(Emit(b.Left), Emit(b.Right));

                case BinaryOp.Power:
                {
                    var l = EmitNumericAsDouble(Emit(b.Left));
                    var r = EmitNumericAsDouble(Emit(b.Right));
                    return WrapDouble(_fn.Pow(l, r));
                }

                default:
                    throw new MathEvaluationException($"Unsupported binary operator: {b.Op}");
            }
        }

        private ValF64 EmitNumericAsDouble(CoopVal val)
        {
            if (val.StaticKind == CalcValueKind.Number)
            {
                return _fn.BitCastToF64(val.Bits);
            }

            if (val.StaticKind == CalcValueKind.Integer)
            {
                return _fn.ToF64(val.Bits);
            }

            var res = _fn.DeclareLocalF64();
            var lblDone = _fn.DefineLabel();
            var lblNotNum = _fn.DefineLabel();

            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
            _fn.StoreLocal(res, _fn.BitCastToF64(val.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNum);
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), _bailoutLabel);
            _fn.StoreLocal(res, _fn.ToF64(val.Bits));

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 IsNumericKind(ValI32 kind)
            => _fn.Or(
                _fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                _fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.Number)));

        private ValF64 NumericBitsToDoubleUnchecked(CoopVal val)
            => _fn.Select(
                _fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Number)),
                _fn.BitCastToF64(val.Bits),
                _fn.ToF64(val.Bits));

        private CoopVal EmitAdd(CoopVal l, CoopVal r)
        {
            if (r.StaticKind == CalcValueKind.Duration)
            {
                var resKind = _fn.DeclareLocalI32();
                var resBits = _fn.DeclareLocalI64();
                var lblDone = _fn.DefineLabel();
                var lblNotDt = _fn.DefineLabel();

                _fn.BranchIfFalse(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)), lblNotDt);
                var sumDt = _fn.Add(l.Bits, r.Bits);
                var ovfDt = _fn.LtS(_fn.And(_fn.Xor(l.Bits, sumDt), _fn.Xor(r.Bits, sumDt)), _fn.ConstI64(0));
                _fn.BranchIfTrue(ovfDt, _bailoutLabel);
                _fn.BranchIfTrue(_fn.LtS(sumDt, _fn.ConstI64(0)), _bailoutLabel);
                _fn.BranchIfTrue(_fn.GtS(sumDt, _fn.ConstI64(MaxDateTimeTicks)), _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.DateTime));
                _fn.StoreLocal(resBits, sumDt);
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotDt);
                _fn.BranchIfFalse(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)), _bailoutLabel);
                var sumDur = _fn.Add(l.Bits, r.Bits);
                var ovfDur = _fn.LtS(_fn.And(_fn.Xor(l.Bits, sumDur), _fn.Xor(r.Bits, sumDur)), _fn.ConstI64(0));
                _fn.BranchIfTrue(ovfDur, _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
                _fn.StoreLocal(resBits, sumDur);

                _fn.MarkLabel(lblDone);
                return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.DateTime | KindMask.Duration);
            }

            {
                var resKind = _fn.DeclareLocalI32();
                var resBits = _fn.DeclareLocalI64();
                var lblDone = _fn.DefineLabel();
                var lblNotIntInt = _fn.DefineLabel();
                var lblNotNumNum = _fn.DefineLabel();
                var lblNotDtDur = _fn.DefineLabel();
                var lblNotDurDt = _fn.DefineLabel();

                var bothInt = _fn.And(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                    _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
                _fn.BranchIfFalse(bothInt, lblNotIntInt);
                var sumI = _fn.Add(l.Bits, r.Bits);
                var ovfI = _fn.LtS(_fn.And(_fn.Xor(l.Bits, sumI), _fn.Xor(r.Bits, sumI)), _fn.ConstI64(0));
                _fn.BranchIfTrue(ovfI, _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
                _fn.StoreLocal(resBits, sumI);
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotIntInt);
                var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
                _fn.BranchIfFalse(bothNum, lblNotNumNum);
                var fl = NumericBitsToDoubleUnchecked(l);
                var fr = NumericBitsToDoubleUnchecked(r);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
                _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Add(fl, fr)));
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotNumNum);
                var dtPlusDur = _fn.And(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)),
                    _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Duration)));
                _fn.BranchIfFalse(dtPlusDur, lblNotDtDur);
                var sumDt = _fn.Add(l.Bits, r.Bits);
                _fn.BranchIfTrue(_fn.LtS(_fn.And(_fn.Xor(l.Bits, sumDt), _fn.Xor(r.Bits, sumDt)), _fn.ConstI64(0)), _bailoutLabel);
                _fn.BranchIfTrue(_fn.LtS(sumDt, _fn.ConstI64(0)), _bailoutLabel);
                _fn.BranchIfTrue(_fn.GtS(sumDt, _fn.ConstI64(MaxDateTimeTicks)), _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.DateTime));
                _fn.StoreLocal(resBits, sumDt);
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotDtDur);
                var durPlusDt = _fn.And(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                    _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)));
                _fn.BranchIfFalse(durPlusDt, lblNotDurDt);
                var sumDt2 = _fn.Add(l.Bits, r.Bits);
                _fn.BranchIfTrue(_fn.LtS(_fn.And(_fn.Xor(l.Bits, sumDt2), _fn.Xor(r.Bits, sumDt2)), _fn.ConstI64(0)), _bailoutLabel);
                _fn.BranchIfTrue(_fn.LtS(sumDt2, _fn.ConstI64(0)), _bailoutLabel);
                _fn.BranchIfTrue(_fn.GtS(sumDt2, _fn.ConstI64(MaxDateTimeTicks)), _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.DateTime));
                _fn.StoreLocal(resBits, sumDt2);
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotDurDt);
                var bothDur = _fn.And(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                    _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Duration)));
                _fn.BranchIfFalse(bothDur, _bailoutLabel);
                var sumDur = _fn.Add(l.Bits, r.Bits);
                _fn.BranchIfTrue(_fn.LtS(_fn.And(_fn.Xor(l.Bits, sumDur), _fn.Xor(r.Bits, sumDur)), _fn.ConstI64(0)), _bailoutLabel);
                _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
                _fn.StoreLocal(resBits, sumDur);

                _fn.MarkLabel(lblDone);
                return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Numeric | KindMask.DateTime | KindMask.Duration);
            }
        }

        private CoopVal EmitSubtract(CoopVal l, CoopVal r)
        {
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var lblDone = _fn.DefineLabel();
            var lblNotIntInt = _fn.DefineLabel();
            var lblNotNumNum = _fn.DefineLabel();
            var lblNotDtDur = _fn.DefineLabel();
            var lblNotDtDt = _fn.DefineLabel();

            var bothInt = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(bothInt, lblNotIntInt);
            var diffI = _fn.Sub(l.Bits, r.Bits);
            var ovfI = _fn.LtS(_fn.And(_fn.Xor(l.Bits, r.Bits), _fn.Xor(l.Bits, diffI)), _fn.ConstI64(0));
            _fn.BranchIfTrue(ovfI, _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
            _fn.StoreLocal(resBits, diffI);
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotIntInt);
            var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
            _fn.BranchIfFalse(bothNum, lblNotNumNum);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Sub(NumericBitsToDoubleUnchecked(l), NumericBitsToDoubleUnchecked(r))));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNumNum);
            var dtMinusDur = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Duration)));
            _fn.BranchIfFalse(dtMinusDur, lblNotDtDur);
            var diffDt = _fn.Sub(l.Bits, r.Bits);
            _fn.BranchIfTrue(_fn.LtS(_fn.And(_fn.Xor(l.Bits, r.Bits), _fn.Xor(l.Bits, diffDt)), _fn.ConstI64(0)), _bailoutLabel);
            _fn.BranchIfTrue(_fn.LtS(diffDt, _fn.ConstI64(0)), _bailoutLabel);
            _fn.BranchIfTrue(_fn.GtS(diffDt, _fn.ConstI64(MaxDateTimeTicks)), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.DateTime));
            _fn.StoreLocal(resBits, diffDt);
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotDtDur);
            var dtMinusDt = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)));
            _fn.BranchIfFalse(dtMinusDt, lblNotDtDt);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
            _fn.StoreLocal(resBits, _fn.Sub(l.Bits, r.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotDtDt);
            var bothDur = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Duration)));
            _fn.BranchIfFalse(bothDur, _bailoutLabel);
            var diffDur = _fn.Sub(l.Bits, r.Bits);
            _fn.BranchIfTrue(_fn.LtS(_fn.And(_fn.Xor(l.Bits, r.Bits), _fn.Xor(l.Bits, diffDur)), _fn.ConstI64(0)), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
            _fn.StoreLocal(resBits, diffDur);

            _fn.MarkLabel(lblDone);
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Numeric | KindMask.DateTime | KindMask.Duration);
        }

        private CoopVal EmitMultiply(CoopVal l, CoopVal r)
        {
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var lblDone = _fn.DefineLabel();
            var lblNotIntInt = _fn.DefineLabel();

            var bothInt = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(bothInt, lblNotIntInt);
            var lFits32 = _fn.Eq(_fn.ToI64(_fn.ToI32(l.Bits)), l.Bits);
            var rFits32 = _fn.Eq(_fn.ToI64(_fn.ToI32(r.Bits)), r.Bits);
            _fn.BranchIfFalse(_fn.And(lFits32, rFits32), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
            _fn.StoreLocal(resBits, _fn.Mul(l.Bits, r.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotIntInt);
            var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
            _fn.BranchIfFalse(bothNum, _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Mul(NumericBitsToDoubleUnchecked(l), NumericBitsToDoubleUnchecked(r))));

            _fn.MarkLabel(lblDone);
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Numeric);
        }

        private CoopVal EmitDivide(CoopVal l, CoopVal r)
        {
            var resBits = _fn.DeclareLocalI64();
            var lblDone = _fn.DefineLabel();
            var lblNotNum = _fn.DefineLabel();

            var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
            _fn.BranchIfFalse(bothNum, lblNotNum);
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Div(NumericBitsToDoubleUnchecked(l), NumericBitsToDoubleUnchecked(r))));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotNum);
            var bothDur = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Duration)));
            _fn.BranchIfFalse(bothDur, _bailoutLabel);
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Div(_fn.ToF64(l.Bits), _fn.ToF64(r.Bits))));

            _fn.MarkLabel(lblDone);
            return new CoopVal(_fn.ConstI32((int)CalcValueKind.Number), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Number, CalcValueKind.Number);
        }

        private CoopVal EmitModulo(CoopVal l, CoopVal r)
        {
            var resKind = _fn.DeclareLocalI32();
            var resBits = _fn.DeclareLocalI64();
            var lblDone = _fn.DefineLabel();
            var lblNotIntInt = _fn.DefineLabel();

            var bothInt = _fn.And(
                _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.Integer)));
            _fn.BranchIfFalse(bothInt, lblNotIntInt);
            _fn.BranchIfTrue(_fn.Eq(r.Bits, _fn.ConstI64(0)), _bailoutLabel);
            _fn.BranchIfTrue(_fn.And(_fn.Eq(l.Bits, _fn.ConstI64(long.MinValue)), _fn.Eq(r.Bits, _fn.ConstI64(-1))), _bailoutLabel);
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
            _fn.StoreLocal(resBits, _fn.RemS(l.Bits, r.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotIntInt);
            var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
            _fn.BranchIfFalse(bothNum, _bailoutLabel);
            var fl = NumericBitsToDoubleUnchecked(l);
            var fr = NumericBitsToDoubleUnchecked(r);
            _fn.BranchIfTrue(_fn.Eq(fr, _fn.ConstF64(0.0)), _bailoutLabel);
            var q = _fn.Div(fl, fr);
            var trunc = _fn.Select(_fn.Ge(q, _fn.ConstF64(0.0)), _fn.Floor(q), _fn.Ceil(q));
            _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
            _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Sub(fl, _fn.Mul(trunc, fr))));

            _fn.MarkLabel(lblDone);
            return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Numeric);
        }

        private (ValI32 Kind, ValObj Str) EmitStringCandidate(MathNode node)
        {
            if (node is VariableNode v)
            {
                int idx = _varIndexMap[v.Name];
                return (LoadVarKind(idx), LoadVarStr(idx));
            }

            var cv = Emit(node);
            return (cv.Kind, cv.Str);
        }

        private ValI32 EmitEquality(MathNode leftNode, MathNode rightNode, bool negate)
        {
            var (lInner, lCase) = UnwrapCaseFold(leftNode);
            var (rInner, rCase) = UnwrapCaseFold(rightNode);

            ValI32 eq;

            if (TryGetStaticString(rInner, out string litR) && !TryGetStaticString(lInner, out _))
            {
                eq = EmitEqualsStringLiteral(lInner, lCase, litR);
            }
            else if (TryGetStaticString(lInner, out string litL) && !TryGetStaticString(rInner, out _))
            {
                eq = EmitEqualsStringLiteral(rInner, rCase, litL);
            }
            else if (lCase != AsciiCaseMode.None || rCase != AsciiCaseMode.None)
            {
                var (lk, ls) = EmitStringCandidate(lInner);
                var (rk, rs) = EmitStringCandidate(rInner);
                if (lCase != AsciiCaseMode.None)
                {
                    _fn.BranchIfFalse(_fn.Eq(lk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                }
                if (rCase != AsciiCaseMode.None)
                {
                    _fn.BranchIfFalse(_fn.Eq(rk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                }
                var res = _fn.DeclareLocalI32();
                _fn.StoreLocal(res, _fn.ConstI32(0));
                _fn.If(_fn.And(_fn.Eq(lk, _fn.ConstI32((int)CalcValueKind.String)), _fn.Eq(rk, _fn.ConstI32((int)CalcValueKind.String))), () =>
                {
                    _fn.StoreLocal(res, _strings.EmitEqualsStringsAsciiCase(_fn, _fn.CheckNotNull(ls), lCase, _fn.CheckNotNull(rs), rCase, _bailoutLabel));
                });
                eq = _fn.LoadLocal(res);
            }
            else
            {
                eq = EmitGeneralEquals(Emit(leftNode), Emit(rightNode));
            }

            return negate ? _fn.Eq(eq, _fn.ConstI32(0)) : eq;
        }

        private ValI32 EmitEqualsStringLiteral(MathNode exprNode, AsciiCaseMode caseMode, string literal)
        {
            var res = _fn.DeclareLocalI32();
            _fn.StoreLocal(res, _fn.ConstI32(0));

            if (exprNode is VariableNode v)
            {
                int idx = _varIndexMap[v.Name];
                var kind = LoadVarKind(idx);
                if (caseMode != AsciiCaseMode.None)
                {
                    _fn.BranchIfFalse(_fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                    var sNN = _fn.CheckNotNull(LoadVarStr(idx));
                    _fn.StoreLocal(res, _strings.EmitEqualsLiteral(_fn, sNN, literal, caseMode, _bailoutLabel));
                }
                else
                {
                    _fn.If(_fn.Eq(kind, _fn.ConstI32((int)CalcValueKind.String)), () =>
                    {
                        var sNN = _fn.CheckNotNull(LoadVarStr(idx));
                        _fn.StoreLocal(res, _strings.EmitEqualsLiteral(_fn, sNN, literal, AsciiCaseMode.None, _bailoutLabel));
                    });
                }
                return _fn.LoadLocal(res);
            }

            var cv = Emit(exprNode);
            if (caseMode != AsciiCaseMode.None)
            {
                _fn.BranchIfFalse(_fn.Eq(cv.Kind, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                _fn.StoreLocal(res, _strings.EmitEqualsLiteral(_fn, _fn.CheckNotNull(cv.Str), literal, caseMode, _bailoutLabel));
            }
            else
            {
                _fn.If(_fn.Eq(cv.Kind, _fn.ConstI32((int)CalcValueKind.String)), () =>
                {
                    _fn.StoreLocal(res, _strings.EmitEqualsLiteral(_fn, _fn.CheckNotNull(cv.Str), literal, AsciiCaseMode.None, _bailoutLabel));
                });
            }
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitGeneralEquals(CoopVal l, CoopVal r)
        {
            bool canBothBeString = ((l.PossibleKinds & KindMask.String) != 0) && ((r.PossibleKinds & KindMask.String) != 0);
            bool canBothBeNumeric = ((l.PossibleKinds & KindMask.Numeric) != 0) && ((r.PossibleKinds & KindMask.Numeric) != 0);

            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblDiffKind = _fn.DefineLabel();

            _fn.BranchIfFalse(_fn.Eq(l.Kind, r.Kind), lblDiffKind);
            {
                var lblNotNull = _fn.DefineLabel();
                var lblNotNum = _fn.DefineLabel();

                _fn.BranchIfFalse(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Null)), lblNotNull);
                _fn.StoreLocal(res, _fn.ConstI32(1));
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotNull);
                _fn.BranchIfFalse(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
                _fn.StoreLocal(res, _fn.Eq(_fn.BitCastToF64(l.Bits), _fn.BitCastToF64(r.Bits)));
                _fn.Jump(lblDone);

                _fn.MarkLabel(lblNotNum);
                if (canBothBeString)
                {
                    var lblNotStr = _fn.DefineLabel();
                    _fn.BranchIfFalse(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.String)), lblNotStr);
                    _fn.StoreLocal(res, _strings.EmitEqualsStrings(_fn, _fn.CheckNotNull(l.Str), _fn.CheckNotNull(r.Str)));
                    _fn.Jump(lblDone);
                    _fn.MarkLabel(lblNotStr);
                }

                _fn.StoreLocal(res, _fn.Eq(l.Bits, r.Bits));
                _fn.Jump(lblDone);
            }

            _fn.MarkLabel(lblDiffKind);
            _fn.StoreLocal(res, _fn.ConstI32(0));
            if (canBothBeNumeric)
            {
                _fn.If(_fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind)), () =>
                {
                    _fn.StoreLocal(res, _fn.Eq(NumericBitsToDoubleUnchecked(l), NumericBitsToDoubleUnchecked(r)));
                });
            }

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitRelational(BinaryOp op, MathNode leftNode, MathNode rightNode)
        {
            var l = Emit(leftNode);
            var r = Emit(rightNode);

            KindMask common = l.PossibleKinds & r.PossibleKinds;
            bool canBeI64 = (common & KindMask.I64Comparable) != 0;
            bool canBeNum = ((l.PossibleKinds & KindMask.Numeric) != 0) && ((r.PossibleKinds & KindMask.Numeric) != 0);
            bool canBeStr = (common & KindMask.String) != 0;

            // Ultra-fast specialized path when ONLY signed 64-bit comparable kinds can match
            // (e.g. `(expiresAt ?? date('2099-01-01')) > createdAt + duration('30d')`):
            // emits 2 instructions + 0 helper functions!
            if (canBeI64 && !canBeNum && !canBeStr)
            {
                _fn.BranchIfFalse(_fn.Eq(l.Kind, r.Kind), _bailoutLabel);
                // If both sides could still be Null/String at runtime, ensure kind is I64Comparable
                if (((l.PossibleKinds & ~KindMask.I64Comparable) != 0) && ((r.PossibleKinds & ~KindMask.I64Comparable) != 0))
                {
                    var isI64 = _fn.Or(
                        _fn.Or(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime))),
                        _fn.Or(_fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)), _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Boolean))));
                    _fn.BranchIfFalse(isI64, _bailoutLabel);
                }

                return EmitI64Relational(op, l.Bits, r.Bits);
            }

            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();

            if (canBeI64)
            {
                var lblNext = (canBeNum || canBeStr) ? _fn.DefineLabel() : _bailoutLabel;
                var sameKind = _fn.Eq(l.Kind, r.Kind);
                var isI64Kind = _fn.Or(
                    _fn.Or(
                        _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                        _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime))),
                    _fn.Or(
                        _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                        _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Boolean))));
                _fn.BranchIfFalse(_fn.And(sameKind, isI64Kind), lblNext);
                _fn.StoreLocal(res, EmitI64Relational(op, l.Bits, r.Bits));
                _fn.Jump(lblDone);
                if (canBeNum || canBeStr) _fn.MarkLabel(lblNext);
            }

            if (canBeNum)
            {
                var lblNext = canBeStr ? _fn.DefineLabel() : _bailoutLabel;
                var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
                _fn.BranchIfFalse(bothNum, lblNext);
                var fl = NumericBitsToDoubleUnchecked(l);
                var fr = NumericBitsToDoubleUnchecked(r);
                _fn.BranchIfTrue(_fn.Or(_fn.Ne(fl, fl), _fn.Ne(fr, fr)), _bailoutLabel);
                _fn.StoreLocal(res, op switch
                {
                    BinaryOp.Less => _fn.Lt(fl, fr),
                    BinaryOp.LessOrEqual => _fn.Le(fl, fr),
                    BinaryOp.Greater => _fn.Gt(fl, fr),
                    BinaryOp.GreaterOrEqual => _fn.Ge(fl, fr),
                    _ => throw new InvalidOperationException(),
                });
                _fn.Jump(lblDone);
                if (canBeStr) _fn.MarkLabel(lblNext);
            }

            if (canBeStr)
            {
                var bothStr = _fn.And(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.String)),
                    _fn.Eq(r.Kind, _fn.ConstI32((int)CalcValueKind.String)));
                _fn.BranchIfFalse(bothStr, _bailoutLabel);
                var cmp = _strings.EmitCompareOrdinal(_fn, _fn.CheckNotNull(l.Str), _fn.CheckNotNull(r.Str));
                _fn.StoreLocal(res, op switch
                {
                    BinaryOp.Less => _fn.LtS(cmp, _fn.ConstI32(0)),
                    BinaryOp.LessOrEqual => _fn.LeS(cmp, _fn.ConstI32(0)),
                    BinaryOp.Greater => _fn.GtS(cmp, _fn.ConstI32(0)),
                    BinaryOp.GreaterOrEqual => _fn.GeS(cmp, _fn.ConstI32(0)),
                    _ => throw new InvalidOperationException(),
                });
            }
            else if (!canBeI64 && !canBeNum)
            {
                _fn.BranchIfTrue(_fn.ConstI32(1), _bailoutLabel);
            }

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitI64Relational(BinaryOp op, ValI64 l, ValI64 r) => op switch
        {
            BinaryOp.Less => _fn.LtS(l, r),
            BinaryOp.LessOrEqual => _fn.LeS(l, r),
            BinaryOp.Greater => _fn.GtS(l, r),
            BinaryOp.GreaterOrEqual => _fn.GeS(l, r),
            _ => throw new InvalidOperationException(),
        };

        private ValI32 EmitIn(MathNode needleNode, MathNode haystackNode)
            => EmitStringPredicate(haystackNode, needleNode, StringPredKind.Contains);

        private ValI32 EmitStringPredicate(MathNode targetNode, MathNode patternNode, StringPredKind kind)
        {
            var (innerTarget, caseMode) = UnwrapCaseFold(targetNode);
            ValObj tNN;
            if (innerTarget is VariableNode vn)
            {
                int idx = _varIndexMap[vn.Name];
                _fn.BranchIfFalse(_fn.Eq(LoadVarKind(idx), _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                tNN = _fn.CheckNotNull(LoadVarStr(idx));
            }
            else
            {
                var tv = Emit(innerTarget);
                _fn.BranchIfFalse(_fn.Eq(tv.Kind, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                tNN = _fn.CheckNotNull(tv.Str);
            }

            if (TryGetStaticString(patternNode, out string lit))
            {
                return kind switch
                {
                    StringPredKind.StartsWith => _strings.EmitStartsWithLiteral(_fn, tNN, lit, caseMode, _bailoutLabel),
                    StringPredKind.EndsWith => _strings.EmitEndsWithLiteral(_fn, tNN, lit, caseMode, _bailoutLabel),
                    StringPredKind.Contains => _fn.GeS(_strings.EmitIndexOfLiteral(_fn, tNN, lit, caseMode, _bailoutLabel), _fn.ConstI32(0)),
                    _ => throw new InvalidOperationException(),
                };
            }

            var (pk, ps) = EmitStringCandidate(patternNode);
            _fn.BranchIfFalse(_fn.Eq(pk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
            var pNN = _fn.CheckNotNull(ps);

            return kind switch
            {
                StringPredKind.StartsWith => _strings.EmitStartsWithStrings(_fn, tNN, pNN, caseMode, _bailoutLabel),
                StringPredKind.EndsWith => _strings.EmitEndsWithStrings(_fn, tNN, pNN, caseMode, _bailoutLabel),
                StringPredKind.Contains => _fn.GeS(_strings.EmitIndexOfStrings(_fn, tNN, pNN, caseMode, _bailoutLabel), _fn.ConstI32(0)),
                _ => throw new InvalidOperationException(),
            };
        }

        private CoopVal EmitCall(CallNode c)
        {
            string lower = c.Name.ToLowerInvariant();
            int arity = c.Arguments.Length;

            if (arity == 3 && lower == "if")
            {
                return EmitTernary(c.Arguments[0], c.Arguments[1], c.Arguments[2]);
            }

            if (arity >= 1 && lower == "coalesce")
            {
                return EmitCoalesce(c.Arguments, 0);
            }

            if (arity == 1)
            {
                switch (lower)
                {
                    case "isnull":
                    case "bool":
                        return WrapBool(EmitBool(c));

                    case "length":
                    case "len":
                    {
                        var (inner, _) = UnwrapCaseFold(c.Arguments[0]);
                        var (vk, vs) = EmitStringCandidate(inner);
                        _fn.BranchIfFalse(_fn.Eq(vk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                        var len = _fn.ObjLoadI32(_fn.CheckNotNull(vs), _strLenOff);
                        return WrapInt64(_fn.ToI64(len));
                    }

                    case "int":
                    {
                        var v = Emit(c.Arguments[0]);
                        var res = _fn.DeclareLocalI64();
                        var lblDone = _fn.DefineLabel();
                        var lblNotInt = _fn.DefineLabel();
                        var lblNotBool = _fn.DefineLabel();

                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), lblNotInt);
                        _fn.StoreLocal(res, v.Bits);
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotInt);
                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Boolean)), lblNotBool);
                        _fn.StoreLocal(res, _fn.Select(_fn.Ne(v.Bits, _fn.ConstI64(0)), _fn.ConstI64(1), _fn.ConstI64(0)));
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotBool);
                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Number)), _bailoutLabel);
                        var d = _fn.BitCastToF64(v.Bits);
                        _fn.BranchIfTrue(_fn.Or(_fn.Ne(d, d), _fn.Or(_fn.Lt(d, _fn.ConstF64(-9.0e18)), _fn.Gt(d, _fn.ConstF64(9.0e18)))), _bailoutLabel);
                        _fn.StoreLocal(res, _fn.ToI64(d));

                        _fn.MarkLabel(lblDone);
                        return WrapInt64(_fn.LoadLocal(res));
                    }

                    case "double":
                    {
                        var v = Emit(c.Arguments[0]);
                        var res = _fn.DeclareLocalF64();
                        var lblDone = _fn.DefineLabel();
                        var lblNotNum = _fn.DefineLabel();
                        var lblNotInt = _fn.DefineLabel();

                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Number)), lblNotNum);
                        _fn.StoreLocal(res, _fn.BitCastToF64(v.Bits));
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotNum);
                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), lblNotInt);
                        _fn.StoreLocal(res, _fn.ToF64(v.Bits));
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotInt);
                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Boolean)), _bailoutLabel);
                        _fn.StoreLocal(res, _fn.Select(_fn.Ne(v.Bits, _fn.ConstI64(0)), _fn.ConstF64(1.0), _fn.ConstF64(0.0)));

                        _fn.MarkLabel(lblDone);
                        return WrapDouble(_fn.LoadLocal(res));
                    }

                    case "abs":
                    {
                        var v = Emit(c.Arguments[0]);
                        var resKind = _fn.DeclareLocalI32();
                        var resBits = _fn.DeclareLocalI64();
                        var lblDone = _fn.DefineLabel();
                        var lblNotInt = _fn.DefineLabel();
                        var lblNotDur = _fn.DefineLabel();

                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Integer)), lblNotInt);
                        _fn.BranchIfTrue(_fn.Eq(v.Bits, _fn.ConstI64(long.MinValue)), _bailoutLabel);
                        _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Integer));
                        _fn.StoreLocal(resBits, _fn.Select(_fn.LtS(v.Bits, _fn.ConstI64(0)), _fn.Neg(v.Bits), v.Bits));
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotInt);
                        _fn.BranchIfFalse(_fn.Eq(v.Kind, _fn.ConstI32((int)CalcValueKind.Duration)), lblNotDur);
                        _fn.BranchIfTrue(_fn.Eq(v.Bits, _fn.ConstI64(long.MinValue)), _bailoutLabel);
                        _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Duration));
                        _fn.StoreLocal(resBits, _fn.Select(_fn.LtS(v.Bits, _fn.ConstI64(0)), _fn.Neg(v.Bits), v.Bits));
                        _fn.Jump(lblDone);

                        _fn.MarkLabel(lblNotDur);
                        var d = EmitNumericAsDouble(v);
                        _fn.StoreLocal(resKind, _fn.ConstI32((int)CalcValueKind.Number));
                        _fn.StoreLocal(resBits, _fn.BitCastToI64(_fn.Abs(d)));

                        _fn.MarkLabel(lblDone);
                        return new CoopVal(_fn.LoadLocal(resKind), _fn.LoadLocal(resBits), _fn.ConstNullObj(), KindMask.Numeric | KindMask.Duration);
                    }

                    case "sqrt": return WrapDouble(_fn.Sqrt(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "floor": return WrapDouble(_fn.Floor(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "ceil":
                    case "ceiling": return WrapDouble(_fn.Ceil(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "trunc":
                    case "truncate":
                    {
                        var x = EmitNumericAsDouble(Emit(c.Arguments[0]));
                        return WrapDouble(_fn.Select(_fn.Ge(x, _fn.ConstF64(0.0)), _fn.Floor(x), _fn.Ceil(x)));
                    }
                    case "sin": return WrapDouble(_fn.Sin(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "cos": return WrapDouble(_fn.Cos(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "tan": return WrapDouble(_fn.Tan(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "asin": return WrapDouble(_fn.Asin(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "acos": return WrapDouble(_fn.Acos(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "atan": return WrapDouble(_fn.Atan(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "sinh": return WrapDouble(_fn.Sinh(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "cosh": return WrapDouble(_fn.Cosh(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "tanh": return WrapDouble(_fn.Tanh(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "exp": return WrapDouble(_fn.Exp(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "ln":
                    case "log": return WrapDouble(_fn.Log(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "log10": return WrapDouble(_fn.Log10(EmitNumericAsDouble(Emit(c.Arguments[0]))));
                    case "log2": return WrapDouble(_fn.Log2(EmitNumericAsDouble(Emit(c.Arguments[0]))));

                    case "totaldays": return EmitDurationTotal(Emit(c.Arguments[0]), TimeSpan.TicksPerDay);
                    case "totalhours": return EmitDurationTotal(Emit(c.Arguments[0]), TimeSpan.TicksPerHour);
                    case "totalminutes": return EmitDurationTotal(Emit(c.Arguments[0]), TimeSpan.TicksPerMinute);
                    case "totalseconds": return EmitDurationTotal(Emit(c.Arguments[0]), TimeSpan.TicksPerSecond);
                    case "totalmilliseconds": return EmitDurationTotal(Emit(c.Arguments[0]), TimeSpan.TicksPerMillisecond);

                    case "hour":
                        return EmitDateTimeComponent(Emit(c.Arguments[0]), ticks => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerHour)), _fn.ConstI64(24)));
                    case "minute":
                        return EmitDateTimeComponent(Emit(c.Arguments[0]), ticks => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerMinute)), _fn.ConstI64(60)));
                    case "second":
                        return EmitDateTimeComponent(Emit(c.Arguments[0]), ticks => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerSecond)), _fn.ConstI64(60)));
                    case "millisecond":
                        return EmitDateTimeComponent(Emit(c.Arguments[0]), ticks => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerMillisecond)), _fn.ConstI64(1000)));
                    case "dayofweek":
                        return EmitDateTimeComponent(Emit(c.Arguments[0]), ticks => _fn.RemS(_fn.Add(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerDay)), _fn.ConstI64(1)), _fn.ConstI64(7)));
                }
            }

            if (arity == 2)
            {
                switch (lower)
                {
                    case "startswith":
                    case "endswith":
                    case "contains":
                        return WrapBool(EmitBool(c));

                    case "indexof":
                    {
                        var (innerTarget, caseMode) = UnwrapCaseFold(c.Arguments[0]);
                        var (tk, ts) = EmitStringCandidate(innerTarget);
                        _fn.BranchIfFalse(_fn.Eq(tk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                        var tNN = _fn.CheckNotNull(ts);
                        ValI32 idx;
                        if (TryGetStaticString(c.Arguments[1], out string lit))
                        {
                            idx = _strings.EmitIndexOfLiteral(_fn, tNN, lit, caseMode, _bailoutLabel);
                        }
                        else
                        {
                            var (pk, ps) = EmitStringCandidate(c.Arguments[1]);
                            _fn.BranchIfFalse(_fn.Eq(pk, _fn.ConstI32((int)CalcValueKind.String)), _bailoutLabel);
                            idx = _strings.EmitIndexOfStrings(_fn, tNN, _fn.CheckNotNull(ps), caseMode, _bailoutLabel);
                        }
                        return WrapInt64(_fn.ToI64(idx));
                    }

                    case "pow":
                        return WrapDouble(_fn.Pow(EmitNumericAsDouble(Emit(c.Arguments[0])), EmitNumericAsDouble(Emit(c.Arguments[1]))));

                    case "atan2":
                        return WrapDouble(_fn.Atan2(EmitNumericAsDouble(Emit(c.Arguments[0])), EmitNumericAsDouble(Emit(c.Arguments[1]))));
                }
            }

            if (arity == 3 && lower == "clamp")
            {
                var x = EmitNumericAsDouble(Emit(c.Arguments[0]));
                var lo = EmitNumericAsDouble(Emit(c.Arguments[1]));
                var hi = EmitNumericAsDouble(Emit(c.Arguments[2]));
                return WrapDouble(_fn.Min(_fn.Max(x, lo), hi));
            }

            if (arity >= 2 && lower is "min" or "max")
            {
                bool isMin = lower == "min";
                var best = Emit(c.Arguments[0]);
                KindMask mask = best.PossibleKinds;
                var bestKind = _fn.DeclareLocalI32();
                var bestBits = _fn.DeclareLocalI64();
                var bestStr = _fn.DeclareLocalObj();
                _fn.StoreLocal(bestKind, best.Kind);
                _fn.StoreLocal(bestBits, best.Bits);
                _fn.StoreLocal(bestStr, best.Str);

                for (int i = 1; i < arity; i++)
                {
                    var cur = Emit(c.Arguments[i]);
                    mask |= cur.PossibleKinds;
                    var curBest = new CoopVal(_fn.LoadLocal(bestKind), _fn.LoadLocal(bestBits), _fn.LoadLocal(bestStr), mask);
                    var takeCur = EmitCompareForMinMax(cur, curBest, isMin);
                    _fn.If(takeCur, () =>
                    {
                        _fn.StoreLocal(bestKind, cur.Kind);
                        _fn.StoreLocal(bestBits, cur.Bits);
                        _fn.StoreLocal(bestStr, cur.Str);
                    });
                }

                return new CoopVal(_fn.LoadLocal(bestKind), _fn.LoadLocal(bestBits), _fn.LoadLocal(bestStr), mask);
            }

            throw new MathEvaluationException($"Unsupported cooperative dynamic built-in '{c.Name}' (arity {arity}).");
        }

        private CoopVal EmitDurationTotal(CoopVal val, long ticksPerUnit)
        {
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.Duration)), _bailoutLabel);
            return WrapDouble(_fn.Div(_fn.ToF64(val.Bits), _fn.ConstF64(ticksPerUnit)));
        }

        private CoopVal EmitDateTimeComponent(CoopVal val, Func<ValI64, ValI64> compute)
        {
            _fn.BranchIfFalse(_fn.Eq(val.Kind, _fn.ConstI32((int)CalcValueKind.DateTime)), _bailoutLabel);
            return WrapInt64(compute(val.Bits));
        }

        private ValI32 EmitCompareForMinMax(CoopVal l, CoopVal r, bool isMin)
        {
            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblNotI64 = _fn.DefineLabel();

            var sameKind = _fn.Eq(l.Kind, r.Kind);
            var isI64Kind = _fn.Or(
                _fn.Or(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Integer)),
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.DateTime))),
                _fn.Or(
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Duration)),
                    _fn.Eq(l.Kind, _fn.ConstI32((int)CalcValueKind.Boolean))));
            _fn.BranchIfFalse(_fn.And(sameKind, isI64Kind), lblNotI64);
            _fn.StoreLocal(res, isMin ? _fn.LtS(l.Bits, r.Bits) : _fn.GtS(l.Bits, r.Bits));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotI64);
            var bothNum = _fn.And(IsNumericKind(l.Kind), IsNumericKind(r.Kind));
            _fn.BranchIfFalse(bothNum, _bailoutLabel);
            var fl = NumericBitsToDoubleUnchecked(l);
            var fr = NumericBitsToDoubleUnchecked(r);
            _fn.BranchIfTrue(_fn.Or(_fn.Ne(fl, fl), _fn.Ne(fr, fr)), _bailoutLabel);
            _fn.StoreLocal(res, isMin ? _fn.Lt(fl, fr) : _fn.Gt(fl, fr));

            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }
    }
}
