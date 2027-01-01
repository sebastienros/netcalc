using System.Runtime.CompilerServices;
using NetCalc.Ast;
using MicroJit.Ir;
using MicroJit.Runtime;

namespace NetCalc.Compilation;

[InlineArray(4)]
internal struct CalcValue4
{
    private CalcValue _element0;
}

/// <summary>
/// Compiles a parsed <see cref="MathNode"/> AST into a verified MicroJit IR module and native machine code.
/// Automatically selects the unboxed native <see cref="IrType.F64"/> fast-path for pure numeric/boolean expressions
/// and the dynamic <see cref="CalcValue"/> MicroJit path for expressions using strings, dates, durations, nulls,
/// or heterogeneous values.
/// </summary>
internal static class MathIrCompiler
{
    private const long MaxExactDoubleInt = 1L << 53;
    private const int MaxDirectParameters = 4;

    private static readonly Dictionary<string, double> s_builtInConstants = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pi"] = Math.PI,
        ["e"] = Math.E,
        ["tau"] = Math.Tau,
    };

    public static CompiledExpression Compile(
        string expressionText,
        MathNode ast,
        MathCompileOptions options,
        bool forceDynamic = false,
        bool forceManagedDynamic = false)
    {
        // 1. Full Tier-1 constant folding pass (resolves compile-time constants and folds pure subexpressions).
        var folded = FoldConstants(ast, options);

        // 2. Discover variables in deterministic order (explicit ParameterNames first, then AST order).
        var varIndexMap = new Dictionary<string, int>(options.Comparer);
        var varNames = new List<string>();

        if (options.ParameterNames is not null)
        {
            foreach (var paramName in options.ParameterNames)
            {
                if (string.IsNullOrWhiteSpace(paramName))
                {
                    throw new ArgumentException("Parameter names cannot be null or whitespace.", nameof(options));
                }

                if (!varIndexMap.ContainsKey(paramName))
                {
                    varIndexMap[paramName] = varNames.Count;
                    varNames.Add(paramName);
                }
            }
        }

        DiscoverVariables(folded, varIndexMap, varNames);

        // Extract optional default variable arguments from options.Arguments.
        MathArgument?[]? defaultVarArgs = null;
        if (options.Arguments is not null && varNames.Count > 0)
        {
            for (int i = 0; i < varNames.Count; i++)
            {
                if (options.Arguments.TryGetValue(varNames[i], out var arg))
                {
                    defaultVarArgs ??= new MathArgument?[varNames.Count];
                    defaultVarArgs[i] = arg;
                }
            }
        }

        // 3. Choose unboxed F64 fast-path vs cooperative-GC ObjPtr dynamic path vs managed-helper dynamic path.
        bool useDynamic = forceDynamic || RequiresDynamicMode(folded, options, defaultVarArgs);

        if (useDynamic)
        {
            if (!forceManagedDynamic && CooperativeDynamicCompiler.CanCompile(folded, options))
            {
                return CooperativeDynamicCompiler.Compile(expressionText, folded, options, varNames, varIndexMap, defaultVarArgs);
            }

            return CompileDynamicPath(expressionText, folded, options, varNames, varIndexMap, defaultVarArgs);
        }

        return CompileNumericFastPath(expressionText, folded, options, varNames, varIndexMap, defaultVarArgs);
    }

    private static bool RequiresDynamicMode(
        MathNode node,
        MathCompileOptions options,
        MathArgument?[]? defaultVarArgs)
    {
        if (defaultVarArgs is not null)
        {
            for (int i = 0; i < defaultVarArgs.Length; i++)
            {
                if (defaultVarArgs[i] is { } arg && (arg.IsDynamicValue || arg.IsDynamicFunction))
                {
                    return true;
                }
            }
        }

        if (options.Arguments is not null)
        {
            foreach (var kvp in options.Arguments)
            {
                if (kvp.Value.IsDynamicValue || kvp.Value.IsDynamicFunction)
                {
                    return true;
                }
            }
        }

        return AstRequiresDynamicMode(node, options);
    }

    private static bool AstRequiresDynamicMode(MathNode node, MathCompileOptions options)
    {
        switch (node)
        {
            case NumberLiteralNode:
            case BooleanLiteralNode:
            case VariableNode:
                return false;

            case IntegerLiteralNode intLit:
                return intLit.Value > MaxExactDoubleInt || intLit.Value < -MaxExactDoubleInt;

            case StringLiteralNode:
            case NullLiteralNode:
            case ConstantValueNode:
                return true;

            case UnaryNode u:
                return AstRequiresDynamicMode(u.Operand, options);

            case BinaryNode b:
                if (b.Op is BinaryOp.In or BinaryOp.NullCoalesce)
                {
                    return true;
                }

                return AstRequiresDynamicMode(b.Left, options) || AstRequiresDynamicMode(b.Right, options);

            case TernaryNode t:
                return AstRequiresDynamicMode(t.Condition, options)
                    || AstRequiresDynamicMode(t.WhenTrue, options)
                    || AstRequiresDynamicMode(t.WhenFalse, options);

            case CallNode c:
                if (!HasCompileTimeFunctionOverride(c.Name, options)
                    && !IsNumericFastPathBuiltIn(c.Name, c.Arguments.Length)
                    && CalcOperations.IsBuiltInFunction(c.Name, c.Arguments.Length, out _))
                {
                    return true;
                }

                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    if (AstRequiresDynamicMode(c.Arguments[i], options))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return true;
        }
    }

    private static bool IsNumericFastPathBuiltIn(string name, int arity)
    {
        string lower = name.ToLowerInvariant();
        if (lower == "if" && arity == 3) return true;
        if ((lower == "min" || lower == "max") && arity >= 2) return true;

        return arity switch
        {
            1 => lower is "sqrt" or "abs" or "floor" or "ceil" or "ceiling" or "trunc" or "truncate"
                or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "sinh" or "cosh" or "tanh"
                or "exp" or "ln" or "log" or "log10" or "log2" or "round" or "sign" or "cbrt",
            2 => lower is "pow" or "log" or "atan2" or "round" or "hypot",
            3 => lower is "clamp",
            _ => false,
        };
    }

    private static CalcValueKind InferFastPathResultKind(MathNode node) => node switch
    {
        BooleanLiteralNode => CalcValueKind.Boolean,
        IntegerLiteralNode => CalcValueKind.Integer,
        UnaryNode { Op: UnaryOp.Not } => CalcValueKind.Boolean,
        BinaryNode
        {
            Op: BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.LessOrEqual
                or BinaryOp.Greater or BinaryOp.GreaterOrEqual or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor
        } => CalcValueKind.Boolean,
        TernaryNode t when InferFastPathResultKind(t.WhenTrue) == CalcValueKind.Boolean
            && InferFastPathResultKind(t.WhenFalse) == CalcValueKind.Boolean => CalcValueKind.Boolean,
        _ => CalcValueKind.Number,
    };

    private static CompiledExpression CompileNumericFastPath(
        string expressionText,
        MathNode folded,
        MathCompileOptions options,
        List<string> varNames,
        Dictionary<string, int> varIndexMap,
        MathArgument?[]? defaultVarArgs)
    {
        bool useBuffer = varNames.Count > MaxDirectParameters;
        var mb = new IrModuleBuilder();
        var helpers = new HostHelperRegistry();

        var paramTypes = useBuffer
            ? Array.Empty<IrType>()
            : CreateF64ParamTypes(varNames.Count);

        var fn = mb.DefineFunction("eval", IrType.F64, paramTypes);

        ValWindow? varWindow = useBuffer
            ? fn.CheckBufWindow(new BufferId(0), fn.ConstI32(0), varNames.Count * sizeof(double))
            : null;

        ValF64[]? directArgs = null;
        if (!useBuffer && varNames.Count > 0)
        {
            directArgs = new ValF64[varNames.Count];
            for (int i = 0; i < varNames.Count; i++)
            {
                directArgs[i] = fn.ArgF64(i);
            }
        }

        var customFunctions = new List<CustomFunctionDescriptor>();
        var lowering = new NumericIrLoweringContext(mb, fn, helpers, varIndexMap, varWindow, directArgs, options, customFunctions);

        var result = lowering.Emit(folded);
        fn.Return(result);

        var irModule = mb.Build(verify: true);
        var (optimization, tiering) = options.ResolveMicroJitOptimization(isDynamicPath: false);
        var compileOptions = new CompilationOptions
        {
            Backend = options.Backend,
            RetainIr = options.RetainIr,
            CodeArena = options.CodeArena,
            Optimization = optimization,
            Tiering = tiering,
        };

        var compiledModule = JitCompiler.Compile(
            irModule,
            helpers.Count > 0 ? helpers : null,
            compileOptions);

        var evalFn = compiledModule.GetFunction("eval");
        var fastResultKind = InferFastPathResultKind(folded);
        bool mayTierUpToSimdBatch = !useBuffer
            && varNames.Count is >= 1 and <= MaxDirectParameters
            && customFunctions.Count == 0
            && helpers.Count == 0
            && compiledModule.ActiveBackend == JitBackendKind.NativeJit
            && tiering.Enabled
            && tiering.TargetOptimization.BatchSimd != BatchSimdMode.Disabled;

        return new CompiledExpression(
            expressionText,
            compiledModule,
            evalFn,
            varNames.ToArray(),
            varIndexMap,
            customFunctions.ToArray(),
            defaultVarArgs,
            useBuffer,
            options.Comparer,
            lowering.UsesVariadicScratchStack,
            isDynamic: false,
            fastResultKind: fastResultKind,
            dynamicModuleState: null,
            compileOptions: options,
            mayTierUpToSimdBatch: mayTierUpToSimdBatch,
            tierTargetLevel: tiering.Enabled ? tiering.TargetOptimization.Level : optimization.Level);
    }

    internal static (CompiledModule Module, CompiledFunction BatchFn, bool UsesVariadicScratchStack) CompileBatchModule(
        MathNode ast,
        MathCompileOptions options,
        string[] varNames,
        Dictionary<string, int> varIndexMap,
        bool inPlaceSingleVar)
    {
        var folded = FoldConstants(ast, options);
        int k = varNames.Length;
        int rowBytes = k * sizeof(double);

        var mb = new IrModuleBuilder();
        var helpers = new HostHelperRegistry();
        var fn = mb.DefineFunction("eval_batch", IrType.I32, IrType.I32);

        var rowCount = fn.ArgI32(0);
        var iLocal = fn.DeclareLocalI32();
        var inOffLocal = fn.DeclareLocalI32();
        var outOffLocal = fn.DeclareLocalI32();

        fn.StoreLocal(iLocal, fn.ConstI32(0));
        fn.StoreLocal(inOffLocal, fn.ConstI32(0));
        fn.StoreLocal(outOffLocal, fn.ConstI32(0));

        var customFunctions = new List<CustomFunctionDescriptor>();
        var lowering = new NumericIrLoweringContext(mb, fn, helpers, varIndexMap, null, null, options, customFunctions);

        var inBuf = new BufferId(0);
        var outBuf = inPlaceSingleVar ? new BufferId(0) : new BufferId(1);

        // 4x unrolled main loop: 1 bounds check per 4 input rows and 1 per 4 outputs, zero fuel checks.
        if (k > 0)
        {
            var limit4 = fn.Sub(rowCount, fn.ConstI32(3));
            fn.While(
                () => fn.LtS(fn.LoadLocal(iLocal), limit4),
                () =>
                {
                    var inOff = fn.LoadLocal(inOffLocal);
                    var outOff = fn.LoadLocal(outOffLocal);

                    var inWin4 = fn.CheckBufWindow(inBuf, inOff, 4 * rowBytes, writable: inPlaceSingleVar);
                    var outWin4 = inPlaceSingleVar
                        ? inWin4
                        : fn.CheckBufWindow(outBuf, outOff, 4 * sizeof(double), writable: true);

                    for (int u = 0; u < 4; u++)
                    {
                        lowering.SetVariableWindow(inWin4, u * rowBytes);
                        var res = lowering.Emit(folded);
                        fn.WindowStoreF64(outWin4, u * sizeof(double), res);
                    }

                    fn.StoreLocal(iLocal, fn.Add(fn.LoadLocal(iLocal), fn.ConstI32(4)));
                    fn.StoreLocal(inOffLocal, fn.Add(inOff, fn.ConstI32(4 * rowBytes)));
                    if (!inPlaceSingleVar)
                    {
                        fn.StoreLocal(outOffLocal, fn.Add(outOff, fn.ConstI32(4 * sizeof(double))));
                    }
                },
                fuelPerIteration: 0);

            // Scalar tail loop for remaining (rowCount % 4) rows.
            fn.While(
                () => fn.LtS(fn.LoadLocal(iLocal), rowCount),
                () =>
                {
                    var inOff = fn.LoadLocal(inOffLocal);
                    var outOff = fn.LoadLocal(outOffLocal);

                    var inWin1 = fn.CheckBufWindow(inBuf, inOff, rowBytes, writable: inPlaceSingleVar);
                    lowering.SetVariableWindow(inWin1, 0);
                    var res = lowering.Emit(folded);

                    if (inPlaceSingleVar)
                    {
                        fn.WindowStoreF64(inWin1, 0, res);
                    }
                    else
                    {
                        fn.BufStoreF64(outBuf, outOff, res);
                    }

                    fn.StoreLocal(iLocal, fn.Add(fn.LoadLocal(iLocal), fn.ConstI32(1)));
                    fn.StoreLocal(inOffLocal, fn.Add(inOff, fn.ConstI32(rowBytes)));
                    if (!inPlaceSingleVar)
                    {
                        fn.StoreLocal(outOffLocal, fn.Add(outOff, fn.ConstI32(sizeof(double))));
                    }
                },
                fuelPerIteration: 0);
        }

        fn.Return(rowCount);

        var irModule = mb.Build(verify: true);
        var (optimization, tiering) = options.ResolveMicroJitOptimization(isDynamicPath: false);
        var compiledModule = JitCompiler.Compile(
            irModule,
            helpers.Count > 0 ? helpers : null,
            new CompilationOptions
            {
                Backend = options.Backend,
                RetainIr = options.RetainIr,
                CodeArena = options.CodeArena,
                Optimization = optimization,
                Tiering = tiering,
            });

        return (compiledModule, compiledModule.GetFunction("eval_batch"), lowering.UsesVariadicScratchStack);
    }

    private static CompiledExpression CompileDynamicPath(
        string expressionText,
        MathNode folded,
        MathCompileOptions options,
        List<string> varNames,
        Dictionary<string, int> varIndexMap,
        MathArgument?[]? defaultVarArgs)
    {
        var mb = new IrModuleBuilder();
        var helpers = new HostHelperRegistry();
        var fn = mb.DefineFunction("eval", IrType.I32);

        var customFunctions = new List<CustomFunctionDescriptor>();
        var constants = new List<CalcValue>();
        var lowering = new DynamicIrLoweringContext(mb, fn, helpers, varIndexMap, options, customFunctions, constants);

        var resultSlot = lowering.Emit(folded);
        fn.Return(resultSlot);

        var moduleState = new DynamicModuleState(constants.ToArray());
        var irModule = mb.Build(verify: true);
        var (optimization, tiering) = options.ResolveMicroJitOptimization(isDynamicPath: true);
        var compileOptions = new CompilationOptions
        {
            Backend = options.Backend,
            RetainIr = options.RetainIr,
            CodeArena = options.CodeArena,
            ModuleState = moduleState,
            Optimization = optimization,
            Tiering = tiering,
        };

        var compiledModule = JitCompiler.Compile(
            irModule,
            helpers.Count > 0 ? helpers : null,
            compileOptions);

        var evalFn = compiledModule.GetFunction("eval");

        return new CompiledExpression(
            expressionText,
            compiledModule,
            evalFn,
            varNames.ToArray(),
            varIndexMap,
            customFunctions.ToArray(),
            defaultVarArgs,
            usesBufferParameters: false,
            options.Comparer,
            usesVariadicScratchStack: false,
            isDynamic: true,
            fastResultKind: CalcValueKind.Null,
            dynamicModuleState: moduleState,
            compileOptions: options,
            mayTierUpToSimdBatch: false,
            tierTargetLevel: tiering.Enabled ? tiering.TargetOptimization.Level : optimization.Level);
    }

    private static IrType[] CreateF64ParamTypes(int count)
    {
        if (count == 0) return Array.Empty<IrType>();
        var types = new IrType[count];
        Array.Fill(types, IrType.F64);
        return types;
    }

    private static IrType[] CreateI32ParamTypes(int count)
    {
        if (count == 0) return Array.Empty<IrType>();
        var types = new IrType[count];
        Array.Fill(types, IrType.I32);
        return types;
    }

    private static bool TryResolveCompileTimeConstant(string name, MathCompileOptions options, out CalcValue value)
    {
        if (options.ConstantValues is not null && options.ConstantValues.TryGetValue(name, out value))
        {
            return true;
        }

        if (options.Constants is not null && options.Constants.TryGetValue(name, out double numConst))
        {
            value = CalcValue.FromDouble(numConst);
            return true;
        }

        // Explicit ParameterNames or compile-time Arguments shadow built-in constants (e.g. variable named `e`).
        if (options.ParameterNames is not null)
        {
            for (int i = 0; i < options.ParameterNames.Count; i++)
            {
                if (options.Comparer.Equals(options.ParameterNames[i], name))
                {
                    value = default;
                    return false;
                }
            }
        }

        if (options.Arguments is not null && options.Arguments.ContainsKey(name))
        {
            value = default;
            return false;
        }

        if (options.UseBuiltInConstants && s_builtInConstants.TryGetValue(name, out double builtIn))
        {
            value = CalcValue.FromDouble(builtIn);
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetConstantValue(MathNode node, out CalcValue value)
    {
        switch (node)
        {
            case NumberLiteralNode n:
                value = CalcValue.FromDouble(n.Value);
                return true;
            case IntegerLiteralNode i:
                value = CalcValue.FromInt64(i.Value);
                return true;
            case BooleanLiteralNode b:
                value = CalcValue.FromBoolean(b.Value);
                return true;
            case StringLiteralNode s:
                value = CalcValue.FromString(s.Value);
                return true;
            case NullLiteralNode:
                value = CalcValue.Null;
                return true;
            case ConstantValueNode c:
                value = c.Value;
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static MathNode ToLiteralNode(CalcValue value) => value.Kind switch
    {
        CalcValueKind.Null => NullLiteralNode.Instance,
        CalcValueKind.Boolean => value.AsBoolean() ? BooleanLiteralNode.True : BooleanLiteralNode.False,
        CalcValueKind.Integer => new IntegerLiteralNode(value.RawBits),
        CalcValueKind.Number => new NumberLiteralNode(value.AsDouble()),
        CalcValueKind.String => new StringLiteralNode(value.RawString!),
        _ => new ConstantValueNode(value),
    };

    internal static MathNode FoldConstants(MathNode node, MathCompileOptions options, bool flattenMemberAccess = true)
    {
        switch (node)
        {
            case NumberLiteralNode:
            case IntegerLiteralNode:
            case BooleanLiteralNode:
            case StringLiteralNode:
            case NullLiteralNode:
            case ConstantValueNode:
                return node;

            case VariableNode v:
                return TryResolveCompileTimeConstant(v.Name, options, out var constVal)
                    ? ToLiteralNode(constVal)
                    : v;

            case MemberAccessNode ma:
                if (flattenMemberAccess && ma.TryGetDottedPath(out string dotted))
                {
                    return TryResolveCompileTimeConstant(dotted, options, out var dottedConst)
                        ? ToLiteralNode(dottedConst)
                        : new VariableNode(dotted);
                }

                return ma;

            case UnaryNode u:
            {
                var operand = FoldConstants(u.Operand, options, flattenMemberAccess);
                if (TryGetConstantValue(operand, out var val))
                {
                    return ToLiteralNode(CalcOperations.EvalUnary(u.Op, val));
                }

                return ReferenceEquals(operand, u.Operand) ? u : new UnaryNode(u.Op, operand);
            }

            case BinaryNode b:
            {
                var left = FoldConstants(b.Left, options, flattenMemberAccess);
                var right = FoldConstants(b.Right, options, flattenMemberAccess);

                if (TryGetConstantValue(left, out var leftVal))
                {
                    // Short-circuit constant folding when LHS determines result without evaluating RHS.
                    if (b.Op == BinaryOp.And && !leftVal.IsTruthy())
                    {
                        return BooleanLiteralNode.False;
                    }

                    if (b.Op == BinaryOp.Or && leftVal.IsTruthy())
                    {
                        return BooleanLiteralNode.True;
                    }

                    if (b.Op == BinaryOp.NullCoalesce)
                    {
                        return leftVal.IsNull ? right : left;
                    }

                    if (TryGetConstantValue(right, out var rightVal))
                    {
                        return ToLiteralNode(CalcOperations.EvalBinary(b.Op, leftVal, rightVal));
                    }
                }

                return ReferenceEquals(left, b.Left) && ReferenceEquals(right, b.Right)
                    ? b
                    : new BinaryNode(b.Op, left, right);
            }

            case TernaryNode t:
            {
                var cond = FoldConstants(t.Condition, options, flattenMemberAccess);
                if (TryGetConstantValue(cond, out var condVal))
                {
                    return condVal.IsTruthy()
                        ? FoldConstants(t.WhenTrue, options, flattenMemberAccess)
                        : FoldConstants(t.WhenFalse, options, flattenMemberAccess);
                }

                var whenTrue = FoldConstants(t.WhenTrue, options, flattenMemberAccess);
                var whenFalse = FoldConstants(t.WhenFalse, options, flattenMemberAccess);
                return ReferenceEquals(cond, t.Condition)
                    && ReferenceEquals(whenTrue, t.WhenTrue)
                    && ReferenceEquals(whenFalse, t.WhenFalse)
                    ? t
                    : new TernaryNode(cond, whenTrue, whenFalse);
            }

            case CallNode c:
            {
                bool isOverridden = HasCompileTimeFunctionOverride(c.Name, options);

                // Short-circuit constant fold `if(cond, a, b)`.
                if (!isOverridden && c.Arguments.Length == 3 && c.Name.Equals("if", StringComparison.OrdinalIgnoreCase))
                {
                    var cond = FoldConstants(c.Arguments[0], options, flattenMemberAccess);
                    if (TryGetConstantValue(cond, out var condVal))
                    {
                        return condVal.IsTruthy()
                            ? FoldConstants(c.Arguments[1], options, flattenMemberAccess)
                            : FoldConstants(c.Arguments[2], options, flattenMemberAccess);
                    }
                }

                // Short-circuit constant fold `coalesce(a, b, ...)`.
                if (!isOverridden && c.Arguments.Length >= 1 && c.Name.Equals("coalesce", StringComparison.OrdinalIgnoreCase))
                {
                    var foldedList = new List<MathNode>(c.Arguments.Length);
                    for (int i = 0; i < c.Arguments.Length; i++)
                    {
                        var arg = FoldConstants(c.Arguments[i], options, flattenMemberAccess);
                        if (TryGetConstantValue(arg, out var argVal))
                        {
                            if (!argVal.IsNull)
                            {
                                if (foldedList.Count == 0)
                                {
                                    return arg;
                                }

                                foldedList.Add(arg);
                                break;
                            }
                            // Null constant can be dropped unless it's the only element.
                            continue;
                        }

                        foldedList.Add(arg);
                    }

                    if (foldedList.Count == 0)
                    {
                        return NullLiteralNode.Instance;
                    }

                    if (foldedList.Count == 1)
                    {
                        return foldedList[0];
                    }

                    return new CallNode(c.Name, foldedList.ToArray());
                }

                bool allLiterals = true;
                bool anyChanged = false;
                var foldedArgs = new MathNode[c.Arguments.Length];
                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    foldedArgs[i] = FoldConstants(c.Arguments[i], options, flattenMemberAccess);
                    if (!ReferenceEquals(foldedArgs[i], c.Arguments[i]))
                    {
                        anyChanged = true;
                    }

                    if (!TryGetConstantValue(foldedArgs[i], out _))
                    {
                        allLiterals = false;
                    }
                }

                if (!isOverridden
                    && allLiterals
                    && CalcOperations.IsBuiltInFunction(c.Name, foldedArgs.Length, out bool isPure)
                    && isPure)
                {
                    var vals = new CalcValue[foldedArgs.Length];
                    for (int i = 0; i < foldedArgs.Length; i++)
                    {
                        TryGetConstantValue(foldedArgs[i], out vals[i]);
                    }

                    return ToLiteralNode(CalcOperations.InvokeBuiltIn(c.Name, vals));
                }

                return anyChanged ? new CallNode(c.Name, foldedArgs) : c;
            }

            default:
                return node;
        }
    }

    private static bool HasCompileTimeFunctionOverride(string name, MathCompileOptions options)
    {
        return options.Arguments is not null
            && options.Arguments.TryGetValue(name, out var arg)
            && arg.IsFunction;
    }

    private static void DiscoverVariables(MathNode node, Dictionary<string, int> varIndexMap, List<string> varNames)
    {
        switch (node)
        {
            case VariableNode v:
                if (!varIndexMap.ContainsKey(v.Name))
                {
                    varIndexMap[v.Name] = varNames.Count;
                    varNames.Add(v.Name);
                }
                break;

            case UnaryNode u:
                DiscoverVariables(u.Operand, varIndexMap, varNames);
                break;

            case BinaryNode b:
                DiscoverVariables(b.Left, varIndexMap, varNames);
                DiscoverVariables(b.Right, varIndexMap, varNames);
                break;

            case TernaryNode t:
                DiscoverVariables(t.Condition, varIndexMap, varNames);
                DiscoverVariables(t.WhenTrue, varIndexMap, varNames);
                DiscoverVariables(t.WhenFalse, varIndexMap, varNames);
                break;

            case CallNode c:
                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    DiscoverVariables(c.Arguments[i], varIndexMap, varNames);
                }
                break;
        }
    }

    // =========================================================================
    // PATH A: Unboxed Native F64 Fast-Path (0 allocations, ~27 ns steady state)
    // =========================================================================
    private sealed class NumericIrLoweringContext
    {
        private readonly IrModuleBuilder _mb;
        private readonly IrFunctionBuilder _fn;
        private readonly HostHelperRegistry _helpers;
        private readonly Dictionary<string, int> _varIndexMap;
        private ValWindow? _varWindow;
        private readonly ValF64[]? _directArgs;
        private int _varWindowBaseOffset;
        private readonly MathCompileOptions _options;
        private readonly List<CustomFunctionDescriptor> _customFunctions;

        private readonly Dictionary<string, HelperId> _builtInHelperCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Name, int Arity), (int SlotIndex, HelperId HelperId)> _customHelperCache;

        private HelperId? _push1Helper;
        private HelperId? _push2Helper;
        private HelperId? _push3Helper;
        private HelperId? _push4Helper;

        public bool UsesVariadicScratchStack { get; private set; }

        public NumericIrLoweringContext(
            IrModuleBuilder mb,
            IrFunctionBuilder fn,
            HostHelperRegistry helpers,
            Dictionary<string, int> varIndexMap,
            ValWindow? varWindow,
            ValF64[]? directArgs,
            MathCompileOptions options,
            List<CustomFunctionDescriptor> customFunctions)
        {
            _mb = mb;
            _fn = fn;
            _helpers = helpers;
            _varIndexMap = varIndexMap;
            _varWindow = varWindow;
            _directArgs = directArgs;
            _varWindowBaseOffset = 0;
            _options = options;
            _customFunctions = customFunctions;
            _customHelperCache = new Dictionary<(string, int), (int, HelperId)>(
                new CustomCallKeyComparer(options.Comparer));
        }

        public void SetVariableWindow(ValWindow window, int baseByteOffset)
        {
            _varWindow = window;
            _varWindowBaseOffset = baseByteOffset;
        }

        public ValF64 Emit(MathNode node) => node switch
        {
            NumberLiteralNode lit => _fn.ConstF64(lit.Value),
            IntegerLiteralNode intLit => _fn.ConstF64(intLit.Value),
            BooleanLiteralNode boolLit => _fn.ConstF64(boolLit.Value ? 1.0 : 0.0),
            VariableNode v => EmitVariable(v),
            UnaryNode u => EmitUnary(u),
            BinaryNode b => EmitBinary(b),
            TernaryNode t => EmitTernary(t),
            CallNode c => EmitCall(c),
            _ => throw new MathEvaluationException($"Unsupported AST node on numeric fast-path: {node.GetType().Name}"),
        };

        /// <summary>
        /// Emits a boolean condition directly as <see cref="ValI32"/> (0 or 1), avoiding F64 round-trips
        /// and emitting branchless <c>AndI32</c>/<c>OrI32</c>/<c>XorI32</c> whenever the RHS is pure and cheap.
        /// </summary>
        public ValI32 EmitBool(MathNode node)
        {
            switch (node)
            {
                case BooleanLiteralNode b:
                    return _fn.ConstI32(b.Value ? 1 : 0);

                case IntegerLiteralNode i:
                    return _fn.ConstI32(i.Value != 0 ? 1 : 0);

                case NumberLiteralNode n:
                    return _fn.ConstI32(n.Value != 0.0 ? 1 : 0);

                case UnaryNode { Op: UnaryOp.Not } u:
                    return _fn.Eq(EmitBool(u.Operand), _fn.ConstI32(0));

                case BinaryNode b:
                    switch (b.Op)
                    {
                        case BinaryOp.Equal: return _fn.Eq(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.NotEqual: return _fn.Ne(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.Less: return _fn.Lt(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.LessOrEqual: return _fn.Le(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.Greater: return _fn.Gt(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.GreaterOrEqual: return _fn.Ge(Emit(b.Left), Emit(b.Right));
                        case BinaryOp.Xor: return _fn.Xor(EmitBool(b.Left), EmitBool(b.Right));

                        case BinaryOp.And:
                            if (IsPureCheapForBranchless(b.Right))
                            {
                                return _fn.And(EmitBool(b.Left), EmitBool(b.Right));
                            }
                            else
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
                            if (IsPureCheapForBranchless(b.Right))
                            {
                                return _fn.Or(EmitBool(b.Left), EmitBool(b.Right));
                            }
                            else
                            {
                                var res = _fn.DeclareLocalI32();
                                var lhs = EmitBool(b.Left);
                                _fn.IfElse(
                                    lhs,
                                    () => _fn.StoreLocal(res, _fn.ConstI32(1)),
                                    () => _fn.StoreLocal(res, EmitBool(b.Right)));
                                return _fn.LoadLocal(res);
                            }
                    }
                    break;
            }

            return _fn.Ne(Emit(node), _fn.ConstF64(0.0));
        }

        private bool IsPureCheapForBranchless(MathNode node) => node switch
        {
            NumberLiteralNode or IntegerLiteralNode or BooleanLiteralNode or VariableNode => true,
            UnaryNode u => IsPureCheapForBranchless(u.Operand),
            BinaryNode b => b.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply
                or BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.LessOrEqual
                or BinaryOp.Greater or BinaryOp.GreaterOrEqual or BinaryOp.And or BinaryOp.Or or BinaryOp.Xor
                && IsPureCheapForBranchless(b.Left)
                && IsPureCheapForBranchless(b.Right),
            CallNode c when !HasCompileTimeFunctionOverride(c.Name, _options)
                && c.Name.ToLowerInvariant() is "abs" or "min" or "max" or "clamp" or "floor" or "ceil" or "ceiling" or "sqrt"
                => AllPureCheap(c.Arguments),
            _ => false,
        };

        private bool AllPureCheap(MathNode[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (!IsPureCheapForBranchless(args[i])) return false;
            }
            return true;
        }

        private ValF64 EmitVariable(VariableNode v)
        {
            int idx = _varIndexMap[v.Name];
            if (_directArgs is not null)
            {
                return _directArgs[idx];
            }

            return _varWindow is { } win
                ? _fn.WindowLoadF64(win, _varWindowBaseOffset + idx * sizeof(double))
                : _fn.ArgF64(idx);
        }

        private ValF64 EmitUnary(UnaryNode u) => u.Op switch
        {
            UnaryOp.Negate => _fn.Neg(Emit(u.Operand)),
            UnaryOp.Not => _fn.ToF64(EmitBool(u)),
            _ => throw new MathEvaluationException($"Unsupported unary operator: {u.Op}"),
        };

        private ValF64 EmitBinary(BinaryNode b)
        {
            if (b.Op is BinaryOp.And or BinaryOp.Or or BinaryOp.Xor
                or BinaryOp.Equal or BinaryOp.NotEqual
                or BinaryOp.Less or BinaryOp.LessOrEqual
                or BinaryOp.Greater or BinaryOp.GreaterOrEqual)
            {
                return _fn.ToF64(EmitBool(b));
            }

            if (b.Op == BinaryOp.Power && TryGetSimpleExponent(b.Right, out double expVal))
            {
                if (expVal == 2.0)
                {
                    var x = Emit(b.Left);
                    return _fn.Mul(x, x);
                }

                if (expVal == 3.0)
                {
                    var x = Emit(b.Left);
                    return _fn.Mul(_fn.Mul(x, x), x);
                }
            }

            var left = Emit(b.Left);
            var right = Emit(b.Right);

            return b.Op switch
            {
                BinaryOp.Add => _fn.Add(left, right),
                BinaryOp.Subtract => _fn.Sub(left, right),
                BinaryOp.Multiply => _fn.Mul(left, right),
                BinaryOp.Divide => _fn.Div(left, right),
                BinaryOp.Modulo => EmitRemainder(left, right),
                BinaryOp.Power => _fn.Pow(left, right),
                _ => throw new MathEvaluationException($"Unsupported binary operator: {b.Op}"),
            };
        }

        private static bool TryGetSimpleExponent(MathNode node, out double val)
        {
            if (node is NumberLiteralNode n) { val = n.Value; return true; }
            if (node is IntegerLiteralNode i) { val = i.Value; return true; }
            val = 0;
            return false;
        }

        private ValF64 EmitRemainder(ValF64 left, ValF64 right)
        {
            var quotient = _fn.Div(left, right);
            var truncated = EmitTruncate(quotient);
            return _fn.Sub(left, _fn.Mul(truncated, right));
        }

        private ValF64 EmitTruncate(ValF64 value)
            => _fn.Select(_fn.Ge(value, _fn.ConstF64(0.0)), _fn.Floor(value), _fn.Ceil(value));

        private ValF64 EmitTernary(TernaryNode t)
        {
            var res = _fn.DeclareLocalF64();
            var cond = EmitBool(t.Condition);
            _fn.IfElse(
                cond,
                () => _fn.StoreLocal(res, Emit(t.WhenTrue)),
                () => _fn.StoreLocal(res, Emit(t.WhenFalse)));
            return _fn.LoadLocal(res);
        }

        private ValF64 EmitCall(CallNode call)
        {
            string name = call.Name;
            var args = call.Arguments;

            if (!HasCompileTimeFunctionOverride(name, _options))
            {
                if (TryEmitBuiltInCall(name, args, out var builtInVal))
                {
                    return builtInVal;
                }
            }

            return EmitCustomCall(name, args);
        }

        private bool TryEmitBuiltInCall(string name, MathNode[] args, out ValF64 result)
        {
            if (args.Length == 3 && name.Equals("if", StringComparison.OrdinalIgnoreCase))
            {
                var res = _fn.DeclareLocalF64();
                var cond = EmitBool(args[0]);
                _fn.IfElse(
                    cond,
                    () => _fn.StoreLocal(res, Emit(args[1])),
                    () => _fn.StoreLocal(res, Emit(args[2])));
                result = _fn.LoadLocal(res);
                return true;
            }

            if (args.Length == 1)
            {
                string lower = name.ToLowerInvariant();
                switch (lower)
                {
                    case "sqrt": result = _fn.Sqrt(Emit(args[0])); return true;
                    case "abs": result = _fn.Abs(Emit(args[0])); return true;
                    case "floor": result = _fn.Floor(Emit(args[0])); return true;
                    case "ceil":
                    case "ceiling": result = _fn.Ceil(Emit(args[0])); return true;
                    case "trunc":
                    case "truncate": result = EmitTruncate(Emit(args[0])); return true;
                    case "sin": result = _fn.Sin(Emit(args[0])); return true;
                    case "cos": result = _fn.Cos(Emit(args[0])); return true;
                    case "tan": result = _fn.Tan(Emit(args[0])); return true;
                    case "asin": result = _fn.Asin(Emit(args[0])); return true;
                    case "acos": result = _fn.Acos(Emit(args[0])); return true;
                    case "atan": result = _fn.Atan(Emit(args[0])); return true;
                    case "sinh": result = _fn.Sinh(Emit(args[0])); return true;
                    case "cosh": result = _fn.Cosh(Emit(args[0])); return true;
                    case "tanh": result = _fn.Tanh(Emit(args[0])); return true;
                    case "exp": result = _fn.Exp(Emit(args[0])); return true;
                    case "ln":
                    case "log": result = _fn.Log(Emit(args[0])); return true;
                    case "log10": result = _fn.Log10(Emit(args[0])); return true;
                    case "log2": result = _fn.Log2(Emit(args[0])); return true;
                    case "round": result = EmitBuiltIn1("round1", Math.Round, args[0]); return true;
                    case "sign": result = EmitBuiltIn1("sign", static x => Math.Sign(x), args[0]); return true;
                    case "cbrt": result = EmitBuiltIn1("cbrt", Math.Cbrt, args[0]); return true;
                }
            }
            else if (args.Length == 2)
            {
                string lower = name.ToLowerInvariant();
                switch (lower)
                {
                    case "min": result = _fn.Min(Emit(args[0]), Emit(args[1])); return true;
                    case "max": result = _fn.Max(Emit(args[0]), Emit(args[1])); return true;
                    case "pow":
                        if (TryGetSimpleExponent(args[1], out double expVal) && expVal == 2.0)
                        {
                            var x = Emit(args[0]);
                            result = _fn.Mul(x, x);
                            return true;
                        }
                        result = _fn.Pow(Emit(args[0]), Emit(args[1]));
                        return true;
                    case "log": result = EmitBuiltIn2("log2arg", Math.Log, args[0], args[1]); return true;
                    case "atan2": result = _fn.Atan2(Emit(args[0]), Emit(args[1])); return true;
                    case "round": result = EmitBuiltIn2("round2", static (x, d) => Math.Round(x, (int)d), args[0], args[1]); return true;
                    case "hypot": result = EmitBuiltIn2("hypot", double.Hypot, args[0], args[1]); return true;
                }
            }
            else if (args.Length == 3 && name.Equals("clamp", StringComparison.OrdinalIgnoreCase))
            {
                var x = Emit(args[0]);
                var lo = Emit(args[1]);
                var hi = Emit(args[2]);
                result = _fn.Min(_fn.Max(x, lo), hi);
                return true;
            }

            if (args.Length >= 3)
            {
                if (name.Equals("min", StringComparison.OrdinalIgnoreCase))
                {
                    var acc = Emit(args[0]);
                    for (int i = 1; i < args.Length; i++) acc = _fn.Min(acc, Emit(args[i]));
                    result = acc;
                    return true;
                }

                if (name.Equals("max", StringComparison.OrdinalIgnoreCase))
                {
                    var acc = Emit(args[0]);
                    for (int i = 1; i < args.Length; i++) acc = _fn.Max(acc, Emit(args[i]));
                    result = acc;
                    return true;
                }
            }

            result = default;
            return false;
        }

        private ValF64 EmitBuiltIn1(string key, Func<double, double> impl, MathNode arg0)
        {
            var a0 = Emit(arg0);
            var id = GetOrRegisterBuiltIn1(key, impl);
            return _fn.CallHelperF64(id, a0.AsValue());
        }

        private ValF64 EmitBuiltIn2(string key, Func<double, double, double> impl, MathNode arg0, MathNode arg1)
        {
            var a0 = Emit(arg0);
            var a1 = Emit(arg1);
            var id = GetOrRegisterBuiltIn2(key, impl);
            return _fn.CallHelperF64(id, a0.AsValue(), a1.AsValue());
        }

        private HelperId GetOrRegisterBuiltIn1(string key, Func<double, double> impl)
        {
            if (_builtInHelperCache.TryGetValue(key, out var id)) return id;
            id = _mb.DeclareHelper(IrType.F64, IrType.F64);
            _helpers.RegisterF64(impl);
            _builtInHelperCache[key] = id;
            return id;
        }

        private HelperId GetOrRegisterBuiltIn2(string key, Func<double, double, double> impl)
        {
            if (_builtInHelperCache.TryGetValue(key, out var id)) return id;
            id = _mb.DeclareHelper(IrType.F64, IrType.F64, IrType.F64);
            _helpers.RegisterF64(impl);
            _builtInHelperCache[key] = id;
            return id;
        }

        private ValF64 EmitCustomCall(string name, MathNode[] args)
        {
            int arity = args.Length;
            var emittedArgs = new ValF64[arity];
            for (int i = 0; i < arity; i++)
            {
                emittedArgs[i] = Emit(args[i]);
            }

            var (_, helperId) = GetOrRegisterCustomHelper(name, arity);

            if (arity <= MaxDirectParameters)
            {
                var irArgs = new IrValue[arity];
                for (int i = 0; i < arity; i++) irArgs[i] = emittedArgs[i].AsValue();
                return _fn.CallHelperF64(helperId, irArgs);
            }

            UsesVariadicScratchStack = true;
            int offset = 0;
            while (offset < arity)
            {
                int remaining = arity - offset;
                if (remaining >= 4)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush4(),
                        emittedArgs[offset].AsValue(),
                        emittedArgs[offset + 1].AsValue(),
                        emittedArgs[offset + 2].AsValue(),
                        emittedArgs[offset + 3].AsValue());
                    offset += 4;
                }
                else if (remaining == 3)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush3(),
                        emittedArgs[offset].AsValue(),
                        emittedArgs[offset + 1].AsValue(),
                        emittedArgs[offset + 2].AsValue());
                    offset += 3;
                }
                else if (remaining == 2)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush2(),
                        emittedArgs[offset].AsValue(),
                        emittedArgs[offset + 1].AsValue());
                    offset += 2;
                }
                else
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush1(),
                        emittedArgs[offset].AsValue());
                    offset += 1;
                }
            }

            return _fn.CallHelperF64(helperId);
        }

        private (int SlotIndex, HelperId HelperId) GetOrRegisterCustomHelper(string name, int arity)
        {
            var key = (name, arity);
            if (_customHelperCache.TryGetValue(key, out var existing)) return existing;

            int slotIndex = _customFunctions.Count;
            MathArgument? defaultArg = null;
            if (_options.Arguments is not null && _options.Arguments.TryGetValue(name, out var configured))
            {
                if (!configured.IsFunction)
                {
                    throw new MathEvaluationException(
                        $"Compile-time argument '{name}' is a value of type {configured.RawValue.Kind}, not a callable function.");
                }

                if (!configured.CanInvokeWithArity(arity))
                {
                    throw new MathEvaluationException(
                        $"Compile-time function '{name}' expects {configured.Arity} argument(s), but the expression invokes it with {arity}.");
                }

                defaultArg = configured;
            }

            _customFunctions.Add(new CustomFunctionDescriptor(name, arity, slotIndex, defaultArg.HasValue));

            HelperId helperId;
            if (arity <= MaxDirectParameters)
            {
                var sigParams = CreateF64ParamTypes(arity);
                helperId = _mb.DeclareHelper(IrType.F64, sigParams);
                var sig = new IrFunctionSignature(IrType.F64, sigParams);

                HostHelperDelegate callback = arity switch
                {
                    0 => (host, _) =>
                    {
                        var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, 0);
                        return BitConverter.DoubleToInt64Bits(fnArg.Invoke0(name));
                    },
                    1 => (host, a) =>
                    {
                        var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, 1);
                        return BitConverter.DoubleToInt64Bits(
                            fnArg.Invoke1(name, BitConverter.Int64BitsToDouble(a[0])));
                    },
                    2 => (host, a) =>
                    {
                        var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, 2);
                        return BitConverter.DoubleToInt64Bits(fnArg.Invoke2(
                            name,
                            BitConverter.Int64BitsToDouble(a[0]),
                            BitConverter.Int64BitsToDouble(a[1])));
                    },
                    3 => (host, a) =>
                    {
                        var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, 3);
                        return BitConverter.DoubleToInt64Bits(fnArg.Invoke3(
                            name,
                            BitConverter.Int64BitsToDouble(a[0]),
                            BitConverter.Int64BitsToDouble(a[1]),
                            BitConverter.Int64BitsToDouble(a[2])));
                    },
                    4 => (host, a) =>
                    {
                        var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, 4);
                        return BitConverter.DoubleToInt64Bits(fnArg.Invoke4(
                            name,
                            BitConverter.Int64BitsToDouble(a[0]),
                            BitConverter.Int64BitsToDouble(a[1]),
                            BitConverter.Int64BitsToDouble(a[2]),
                            BitConverter.Int64BitsToDouble(a[3])));
                    },
                    _ => throw new InvalidOperationException(),
                };

                _helpers.RegisterWithHost(sig, callback);
            }
            else
            {
                helperId = _mb.DeclareHelper(IrType.F64);
                var sig = new IrFunctionSignature(IrType.F64);
                _helpers.RegisterWithHost(sig, (host, _) =>
                {
                    var fnArg = ResolveCustomFunction(host, slotIndex, defaultArg, name, arity);
                    return BitConverter.DoubleToInt64Bits(
                        VariadicArgStack.Current.PopAndInvoke(fnArg, name, arity));
                });
            }

            var entry = (slotIndex, helperId);
            _customHelperCache[key] = entry;
            return entry;
        }

        private static MathArgument ResolveCustomFunction(
            ExecutionHost host,
            int slotIndex,
            MathArgument? defaultArg,
            string name,
            int arity)
        {
            if (host.CallState is MathCallState state && state.TryGetFunction(slotIndex, out var runtimeArg))
            {
                return runtimeArg;
            }

            if (defaultArg is { } bound)
            {
                return bound;
            }

            throw new MathEvaluationException(
                $"Custom function '{name}' (arity {arity}) was not provided in the evaluation arguments.");
        }

        private HelperId GetOrRegisterPush1()
        {
            if (_push1Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.F64);
            _helpers.Register(new IrFunctionSignature(IrType.I32, IrType.F64), (_, a) =>
            {
                VariadicArgStack.Current.Push1(BitConverter.Int64BitsToDouble(a[0]));
                return 0;
            });
            _push1Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush2()
        {
            if (_push2Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.F64, IrType.F64);
            _helpers.Register(new IrFunctionSignature(IrType.I32, IrType.F64, IrType.F64), (_, a) =>
            {
                VariadicArgStack.Current.Push2(
                    BitConverter.Int64BitsToDouble(a[0]),
                    BitConverter.Int64BitsToDouble(a[1]));
                return 0;
            });
            _push2Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush3()
        {
            if (_push3Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.F64, IrType.F64, IrType.F64);
            _helpers.Register(new IrFunctionSignature(IrType.I32, IrType.F64, IrType.F64, IrType.F64), (_, a) =>
            {
                VariadicArgStack.Current.Push3(
                    BitConverter.Int64BitsToDouble(a[0]),
                    BitConverter.Int64BitsToDouble(a[1]),
                    BitConverter.Int64BitsToDouble(a[2]));
                return 0;
            });
            _push3Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush4()
        {
            if (_push4Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.F64, IrType.F64, IrType.F64, IrType.F64);
            _helpers.Register(new IrFunctionSignature(IrType.I32, IrType.F64, IrType.F64, IrType.F64, IrType.F64), (_, a) =>
            {
                VariadicArgStack.Current.Push4(
                    BitConverter.Int64BitsToDouble(a[0]),
                    BitConverter.Int64BitsToDouble(a[1]),
                    BitConverter.Int64BitsToDouble(a[2]),
                    BitConverter.Int64BitsToDouble(a[3]));
                return 0;
            });
            _push4Helper = id;
            return id;
        }
    }

    // =========================================================================
    // PATH B: Full Tier-1 Dynamic CalcValue Native MicroJit Path
    // =========================================================================
    private sealed class DynamicIrLoweringContext
    {
        private readonly IrModuleBuilder _mb;
        private readonly IrFunctionBuilder _fn;
        private readonly HostHelperRegistry _helpers;
        private readonly Dictionary<string, int> _varIndexMap;
        private readonly MathCompileOptions _options;
        private readonly List<CustomFunctionDescriptor> _customFunctions;
        private readonly List<CalcValue> _constants;

        private readonly Dictionary<UnaryOp, HelperId> _unaryHelpers = new();
        private readonly Dictionary<BinaryOp, HelperId> _binaryHelpers = new();
        private readonly Dictionary<(string Name, int Arity), HelperId> _builtInHelpers = new(
            new CustomCallKeyComparer(StringComparer.OrdinalIgnoreCase));
        private readonly Dictionary<(string Name, int Arity), (int SlotIndex, HelperId HelperId)> _customHelpers;

        private HelperId? _isTruthyHelper;
        private HelperId? _isNullHelper;
        private HelperId? _toBoolHelper;
        private HelperId? _push1Helper;
        private HelperId? _push2Helper;
        private HelperId? _push3Helper;
        private HelperId? _push4Helper;

        private int? _trueConstSlot;
        private int? _falseConstSlot;
        private int? _nullConstSlot;

        public DynamicIrLoweringContext(
            IrModuleBuilder mb,
            IrFunctionBuilder fn,
            HostHelperRegistry helpers,
            Dictionary<string, int> varIndexMap,
            MathCompileOptions options,
            List<CustomFunctionDescriptor> customFunctions,
            List<CalcValue> constants)
        {
            _mb = mb;
            _fn = fn;
            _helpers = helpers;
            _varIndexMap = varIndexMap;
            _options = options;
            _customFunctions = customFunctions;
            _constants = constants;
            _customHelpers = new Dictionary<(string, int), (int, HelperId)>(
                new CustomCallKeyComparer(options.Comparer));
        }

        private int AddConstant(CalcValue value)
        {
            int idx = _constants.Count;
            _constants.Add(value);
            return ~idx;
        }

        private int TrueSlot => _trueConstSlot ??= AddConstant(CalcValue.True);
        private int FalseSlot => _falseConstSlot ??= AddConstant(CalcValue.False);
        private int NullSlot => _nullConstSlot ??= AddConstant(CalcValue.Null);

        public ValI32 Emit(MathNode node) => node switch
        {
            NumberLiteralNode n => _fn.ConstI32(AddConstant(CalcValue.FromDouble(n.Value))),
            IntegerLiteralNode i => _fn.ConstI32(AddConstant(CalcValue.FromInt64(i.Value))),
            BooleanLiteralNode b => _fn.ConstI32(b.Value ? TrueSlot : FalseSlot),
            StringLiteralNode s => _fn.ConstI32(AddConstant(CalcValue.FromString(s.Value))),
            NullLiteralNode => _fn.ConstI32(NullSlot),
            ConstantValueNode c => _fn.ConstI32(AddConstant(c.Value)),
            VariableNode v => _fn.ConstI32(_varIndexMap[v.Name]),
            UnaryNode u => EmitUnary(u),
            BinaryNode b => EmitBinary(b),
            TernaryNode t => EmitTernary(t),
            CallNode c => EmitCall(c),
            _ => throw new MathEvaluationException($"Unsupported AST node: {node.GetType().Name}"),
        };

        private ValI32 EmitUnary(UnaryNode u)
        {
            var operand = Emit(u.Operand);
            var helper = GetOrRegisterUnary(u.Op);
            return _fn.CallHelperI32(helper, operand.AsValue());
        }

        private ValI32 EmitBinary(BinaryNode b)
        {
            // Short-circuiting `&&` / `and`
            if (b.Op == BinaryOp.And)
            {
                var res = _fn.DeclareLocalI32();
                var lhs = Emit(b.Left);
                var lhsTrue = _fn.CallHelperI32(GetOrRegisterIsTruthy(), lhs.AsValue());
                _fn.IfElse(
                    lhsTrue,
                    () =>
                    {
                        var rhs = Emit(b.Right);
                        _fn.StoreLocal(res, _fn.CallHelperI32(GetOrRegisterToBoolSlot(), rhs.AsValue()));
                    },
                    () => _fn.StoreLocal(res, _fn.ConstI32(FalseSlot)));
                return _fn.LoadLocal(res);
            }

            // Short-circuiting `||` / `or`
            if (b.Op == BinaryOp.Or)
            {
                var res = _fn.DeclareLocalI32();
                var lhs = Emit(b.Left);
                var lhsTrue = _fn.CallHelperI32(GetOrRegisterIsTruthy(), lhs.AsValue());
                _fn.IfElse(
                    lhsTrue,
                    () => _fn.StoreLocal(res, _fn.ConstI32(TrueSlot)),
                    () =>
                    {
                        var rhs = Emit(b.Right);
                        _fn.StoreLocal(res, _fn.CallHelperI32(GetOrRegisterToBoolSlot(), rhs.AsValue()));
                    });
                return _fn.LoadLocal(res);
            }

            // Short-circuiting null-coalescing `??`
            if (b.Op == BinaryOp.NullCoalesce)
            {
                var res = _fn.DeclareLocalI32();
                var lhs = Emit(b.Left);
                var isNull = _fn.CallHelperI32(GetOrRegisterIsNull(), lhs.AsValue());
                _fn.IfElse(
                    isNull,
                    () => _fn.StoreLocal(res, Emit(b.Right)),
                    () => _fn.StoreLocal(res, lhs));
                return _fn.LoadLocal(res);
            }

            var left = Emit(b.Left);
            var right = Emit(b.Right);
            var helper = GetOrRegisterBinary(b.Op);
            return _fn.CallHelperI32(helper, left.AsValue(), right.AsValue());
        }

        private ValI32 EmitTernary(TernaryNode t)
        {
            var res = _fn.DeclareLocalI32();
            var cond = Emit(t.Condition);
            var condTrue = _fn.CallHelperI32(GetOrRegisterIsTruthy(), cond.AsValue());
            _fn.IfElse(
                condTrue,
                () => _fn.StoreLocal(res, Emit(t.WhenTrue)),
                () => _fn.StoreLocal(res, Emit(t.WhenFalse)));
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitCall(CallNode call)
        {
            string name = call.Name;
            var args = call.Arguments;

            if (!HasCompileTimeFunctionOverride(name, _options))
            {
                // Short-circuiting `if(cond, thenExpr, elseExpr)`
                if (args.Length == 3 && name.Equals("if", StringComparison.OrdinalIgnoreCase))
                {
                    var res = _fn.DeclareLocalI32();
                    var cond = Emit(args[0]);
                    var condTrue = _fn.CallHelperI32(GetOrRegisterIsTruthy(), cond.AsValue());
                    _fn.IfElse(
                        condTrue,
                        () => _fn.StoreLocal(res, Emit(args[1])),
                        () => _fn.StoreLocal(res, Emit(args[2])));
                    return _fn.LoadLocal(res);
                }

                // Short-circuiting `coalesce(a, b, ...)`
                if (args.Length >= 1 && name.Equals("coalesce", StringComparison.OrdinalIgnoreCase))
                {
                    return EmitShortCircuitCoalesce(args, 0);
                }

                if (CalcOperations.IsBuiltInFunction(name, args.Length, out _))
                {
                    return EmitDynamicBuiltInCall(name, args);
                }
            }

            return EmitDynamicCustomCall(name, args);
        }

        private ValI32 EmitShortCircuitCoalesce(MathNode[] args, int index)
        {
            if (index == args.Length - 1)
            {
                return Emit(args[index]);
            }

            var res = _fn.DeclareLocalI32();
            var cur = Emit(args[index]);
            var isNull = _fn.CallHelperI32(GetOrRegisterIsNull(), cur.AsValue());
            _fn.IfElse(
                isNull,
                () => _fn.StoreLocal(res, EmitShortCircuitCoalesce(args, index + 1)),
                () => _fn.StoreLocal(res, cur));
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitDynamicBuiltInCall(string name, MathNode[] args)
        {
            int arity = args.Length;
            var emitted = new ValI32[arity];
            for (int i = 0; i < arity; i++)
            {
                emitted[i] = Emit(args[i]);
            }

            var helperId = GetOrRegisterBuiltIn(name, arity);

            if (arity <= MaxDirectParameters)
            {
                var irArgs = new IrValue[arity];
                for (int i = 0; i < arity; i++) irArgs[i] = emitted[i].AsValue();
                return _fn.CallHelperI32(helperId, irArgs);
            }

            EmitPushSlots(emitted);
            return _fn.CallHelperI32(helperId);
        }

        private ValI32 EmitDynamicCustomCall(string name, MathNode[] args)
        {
            int arity = args.Length;
            var emitted = new ValI32[arity];
            for (int i = 0; i < arity; i++)
            {
                emitted[i] = Emit(args[i]);
            }

            var (_, helperId) = GetOrRegisterCustomHelper(name, arity);

            if (arity <= MaxDirectParameters)
            {
                var irArgs = new IrValue[arity];
                for (int i = 0; i < arity; i++) irArgs[i] = emitted[i].AsValue();
                return _fn.CallHelperI32(helperId, irArgs);
            }

            EmitPushSlots(emitted);
            return _fn.CallHelperI32(helperId);
        }

        private void EmitPushSlots(ValI32[] slots)
        {
            int offset = 0;
            while (offset < slots.Length)
            {
                int remaining = slots.Length - offset;
                if (remaining >= 4)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush4(),
                        slots[offset].AsValue(),
                        slots[offset + 1].AsValue(),
                        slots[offset + 2].AsValue(),
                        slots[offset + 3].AsValue());
                    offset += 4;
                }
                else if (remaining == 3)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush3(),
                        slots[offset].AsValue(),
                        slots[offset + 1].AsValue(),
                        slots[offset + 2].AsValue());
                    offset += 3;
                }
                else if (remaining == 2)
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush2(),
                        slots[offset].AsValue(),
                        slots[offset + 1].AsValue());
                    offset += 2;
                }
                else
                {
                    _ = _fn.CallHelperI32(
                        GetOrRegisterPush1(),
                        slots[offset].AsValue());
                    offset += 1;
                }
            }
        }

        private static (DynamicEvalState State, DynamicModuleState? Mod) GetStates(ExecutionHost host)
            => ((DynamicEvalState)host.CallState!, (DynamicModuleState?)host.ModuleState);

        private HelperId GetOrRegisterIsTruthy()
        {
            if (_isTruthyHelper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, a) =>
            {
                var (state, mod) = GetStates(host);
                return state.GetValue((int)a[0], mod).IsTruthy() ? 1 : 0;
            });
            _isTruthyHelper = id;
            return id;
        }

        private HelperId GetOrRegisterIsNull()
        {
            if (_isNullHelper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, a) =>
            {
                var (state, mod) = GetStates(host);
                return state.GetValue((int)a[0], mod).IsNull ? 1 : 0;
            });
            _isNullHelper = id;
            return id;
        }

        private HelperId GetOrRegisterToBoolSlot()
        {
            if (_toBoolHelper is { } id) return id;
            int trueSlot = TrueSlot;
            int falseSlot = FalseSlot;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, a) =>
            {
                var (state, mod) = GetStates(host);
                return state.GetValue((int)a[0], mod).IsTruthy() ? trueSlot : falseSlot;
            });
            _toBoolHelper = id;
            return id;
        }

        private HelperId GetOrRegisterUnary(UnaryOp op)
        {
            if (_unaryHelpers.TryGetValue(op, out var id)) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, a) =>
            {
                var (state, mod) = GetStates(host);
                var val = state.GetValue((int)a[0], mod);
                return state.StoreResult(CalcOperations.EvalUnary(op, val));
            });
            _unaryHelpers[op] = id;
            return id;
        }

        private HelperId GetOrRegisterBinary(BinaryOp op)
        {
            if (_binaryHelpers.TryGetValue(op, out var id)) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32, IrType.I32), (host, a) =>
            {
                var (state, mod) = GetStates(host);
                var lhs = state.GetValue((int)a[0], mod);
                var rhs = state.GetValue((int)a[1], mod);
                return state.StoreResult(CalcOperations.EvalBinary(op, lhs, rhs));
            });
            _binaryHelpers[op] = id;
            return id;
        }

        private HelperId GetOrRegisterBuiltIn(string name, int arity)
        {
            var key = (name, arity);
            if (_builtInHelpers.TryGetValue(key, out var id)) return id;

            if (arity <= MaxDirectParameters)
            {
                var sigParams = CreateI32ParamTypes(arity);
                id = _mb.DeclareHelper(IrType.I32, sigParams);
                var sig = new IrFunctionSignature(IrType.I32, sigParams);
                _helpers.RegisterWithHost(sig, (host, a) =>
                {
                    var (state, mod) = GetStates(host);
                    CalcValue4 buf = default;
                    Span<CalcValue> vals = ((Span<CalcValue>)buf)[..arity];
                    for (int i = 0; i < arity; i++)
                    {
                        vals[i] = state.GetValue((int)a[i], mod);
                    }
                    return state.StoreResult(CalcOperations.InvokeBuiltIn(name, vals));
                });
            }
            else
            {
                id = _mb.DeclareHelper(IrType.I32);
                var sig = new IrFunctionSignature(IrType.I32);
                _helpers.RegisterWithHost(sig, (host, _) =>
                {
                    var (state, mod) = GetStates(host);
                    var vals = state.PopValues(arity, mod);
                    return state.StoreResult(CalcOperations.InvokeBuiltIn(name, vals));
                });
            }

            _builtInHelpers[key] = id;
            return id;
        }

        private (int SlotIndex, HelperId HelperId) GetOrRegisterCustomHelper(string name, int arity)
        {
            var key = (name, arity);
            if (_customHelpers.TryGetValue(key, out var existing)) return existing;

            int slotIndex = _customFunctions.Count;
            MathArgument? defaultArg = null;
            if (_options.Arguments is not null && _options.Arguments.TryGetValue(name, out var configured))
            {
                if (!configured.IsFunction)
                {
                    throw new MathEvaluationException(
                        $"Compile-time argument '{name}' is a value of type {configured.RawValue.Kind}, not a callable function.");
                }

                if (!configured.CanInvokeWithArity(arity))
                {
                    throw new MathEvaluationException(
                        $"Compile-time function '{name}' expects {configured.Arity} argument(s), but the expression invokes it with {arity}.");
                }

                defaultArg = configured;
            }

            _customFunctions.Add(new CustomFunctionDescriptor(name, arity, slotIndex, defaultArg.HasValue));

            HelperId helperId;
            if (arity <= MaxDirectParameters)
            {
                var sigParams = CreateI32ParamTypes(arity);
                helperId = _mb.DeclareHelper(IrType.I32, sigParams);
                var sig = new IrFunctionSignature(IrType.I32, sigParams);

                HostHelperDelegate callback = arity switch
                {
                    0 => (host, _) =>
                    {
                        var (state, _) = GetStates(host);
                        var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, 0);
                        return state.StoreResult(fnArg.InvokeCalc0(name));
                    },
                    1 => (host, a) =>
                    {
                        var (state, mod) = GetStates(host);
                        var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, 1);
                        return state.StoreResult(fnArg.InvokeCalc1(name, state.GetValue((int)a[0], mod)));
                    },
                    2 => (host, a) =>
                    {
                        var (state, mod) = GetStates(host);
                        var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, 2);
                        return state.StoreResult(fnArg.InvokeCalc2(
                            name,
                            state.GetValue((int)a[0], mod),
                            state.GetValue((int)a[1], mod)));
                    },
                    3 => (host, a) =>
                    {
                        var (state, mod) = GetStates(host);
                        var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, 3);
                        return state.StoreResult(fnArg.InvokeCalc3(
                            name,
                            state.GetValue((int)a[0], mod),
                            state.GetValue((int)a[1], mod),
                            state.GetValue((int)a[2], mod)));
                    },
                    4 => (host, a) =>
                    {
                        var (state, mod) = GetStates(host);
                        var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, 4);
                        return state.StoreResult(fnArg.InvokeCalc4(
                            name,
                            state.GetValue((int)a[0], mod),
                            state.GetValue((int)a[1], mod),
                            state.GetValue((int)a[2], mod),
                            state.GetValue((int)a[3], mod)));
                    },
                    _ => throw new InvalidOperationException(),
                };

                _helpers.RegisterWithHost(sig, callback);
            }
            else
            {
                helperId = _mb.DeclareHelper(IrType.I32);
                var sig = new IrFunctionSignature(IrType.I32);
                _helpers.RegisterWithHost(sig, (host, _) =>
                {
                    var (state, mod) = GetStates(host);
                    var fnArg = ResolveDynamicCustomFunction(state, slotIndex, defaultArg, name, arity);
                    var vals = state.PopValues(arity, mod);
                    return state.StoreResult(fnArg.InvokeCalcVariadic(name, vals));
                });
            }

            var entry = (slotIndex, helperId);
            _customHelpers[key] = entry;
            return entry;
        }

        private static MathArgument ResolveDynamicCustomFunction(
            DynamicEvalState state,
            int slotIndex,
            MathArgument? defaultArg,
            string name,
            int arity)
        {
            if (state.TryGetFunction(slotIndex, out var runtimeArg))
            {
                return runtimeArg;
            }

            if (defaultArg is { } bound)
            {
                return bound;
            }

            throw new MathEvaluationException(
                $"Custom function '{name}' (arity {arity}) was not provided in the evaluation arguments.");
        }

        private HelperId GetOrRegisterPush1()
        {
            if (_push1Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32), (host, a) =>
            {
                ((DynamicEvalState)host.CallState!).PushSlot1((int)a[0]);
                return 0;
            });
            _push1Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush2()
        {
            if (_push2Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32, IrType.I32), (host, a) =>
            {
                ((DynamicEvalState)host.CallState!).PushSlot2((int)a[0], (int)a[1]);
                return 0;
            });
            _push2Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush3()
        {
            if (_push3Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32, IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32, IrType.I32, IrType.I32), (host, a) =>
            {
                ((DynamicEvalState)host.CallState!).PushSlot3((int)a[0], (int)a[1], (int)a[2]);
                return 0;
            });
            _push3Helper = id;
            return id;
        }

        private HelperId GetOrRegisterPush4()
        {
            if (_push4Helper is { } id) return id;
            id = _mb.DeclareHelper(IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32);
            _helpers.RegisterWithHost(new IrFunctionSignature(IrType.I32, IrType.I32, IrType.I32, IrType.I32, IrType.I32), (host, a) =>
            {
                ((DynamicEvalState)host.CallState!).PushSlot4((int)a[0], (int)a[1], (int)a[2], (int)a[3]);
                return 0;
            });
            _push4Helper = id;
            return id;
        }
    }

    private sealed class CustomCallKeyComparer(StringComparer nameComparer) : IEqualityComparer<(string Name, int Arity)>
    {
        public bool Equals((string Name, int Arity) x, (string Name, int Arity) y)
            => x.Arity == y.Arity && nameComparer.Equals(x.Name, y.Name);

        public int GetHashCode((string Name, int Arity) obj)
            => HashCode.Combine(nameComparer.GetHashCode(obj.Name), obj.Arity);
    }
}
