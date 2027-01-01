using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MicroJit.Expressions;
using MicroJit.Ir;
using MicroJit.Runtime;
using NetCalc.Ast;

namespace NetCalc.Compilation;

internal enum ModelValType : byte
{
    Null = 0,
    Boolean = 1,
    Integer = 2,
    Number = 3,
    DateTime = 4,
    Duration = 5,
    String = 6,
}

internal readonly record struct ModelTypeInfo(ModelValType Type, bool IsNullable)
{
    public bool IsNumeric => Type is ModelValType.Integer or ModelValType.Number;
}

internal sealed class ModelStringBatchEnvelope
{
    public object? Models;
    public object[]? ConstObjects;

    public static readonly int ModelsOffset =
        JitField.Class((ModelStringBatchEnvelope e) => ref e.Models, nameof(Models)).ByteOffset;

    public static readonly int ConstObjectsOffset =
        JitField.Class((ModelStringBatchEnvelope e) => ref e.ConstObjects, nameof(ConstObjects)).ByteOffset;

    [ThreadStatic]
    private static ModelStringBatchEnvelope? s_tls;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ModelStringBatchEnvelope RentThreadLocal() => s_tls ??= new ModelStringBatchEnvelope();
}

/// <summary>
/// Compiles NetCalc ASTs directly against zero-reflection <see cref="MathStructModelSchema{TStruct}"/>
/// and <see cref="MathClassModelSchema{TModel}"/> schemas using MicroJit 0.4.2 Phases 1–4:
/// unmanaged struct/span windows, cooperative-GC <see cref="IrType.ObjPtr"/> object/string/array accessors,
/// guarded devirtualization (<c>ProfileTypeToken</c> + <c>GuardTypeToken</c>) with tiered inline caches,
/// embedded struct-in-class zero-copy subfield loads, and GC write-barrier <c>WindowStoreObj</c> string batches.
/// </summary>
internal static class ModelIrCompiler
{
    private const long MaxDateTimeTicks = ClrTemporalLayout.MaxDateTimeTicks;
    private const long DateTimeTicksMask = ClrTemporalLayout.DateTimeTicksMask;

    internal static readonly object BailoutSentinel = new();

    private sealed class LazyLabel
    {
        private readonly IrFunctionBuilder _fn;
        private IrLabel? _label;

        public LazyLabel(IrFunctionBuilder fn) => _fn = fn;
        public bool IsUsed => _label.HasValue;
        public IrLabel Get() => _label ??= _fn.DefineLabel();
    }

    private enum StructEvalAbi : byte
    {
        DirectF64,
        DirectI32Bool,
        DirectI64,
        StatusAndBits,
    }

    private enum ObjectEvalAbi : byte
    {
        DirectF64,
        DirectI32Bool,
        DirectI64,
        DirectStringObj,
        SentinelObject,
        StatusAndOutBytes,
    }

    internal static MathNode FoldForModel(MathNode ast, MathCompileOptions options, HashSet<string> rootMemberNames)
    {
        MathCompileOptions effectiveOptions = options;
        if (options.UseBuiltInConstants && rootMemberNames.Count > 0)
        {
            var paramNames = new List<string>(rootMemberNames.Count + (options.ParameterNames?.Count ?? 0));
            if (options.ParameterNames is not null)
            {
                paramNames.AddRange(options.ParameterNames);
            }
            foreach (var name in rootMemberNames)
            {
                paramNames.Add(name);
            }

            effectiveOptions = new MathCompileOptions
            {
                Backend = options.Backend,
                Optimization = options.Optimization,
                Tiering = options.Tiering,
                CodeArena = options.CodeArena,
                RetainIr = options.RetainIr,
                UseBuiltInConstants = options.UseBuiltInConstants,
                IgnoreCase = options.IgnoreCase,
                ParameterNames = paramNames,
                Constants = options.Constants,
                ConstantValues = options.ConstantValues,
                Arguments = options.Arguments,
            };
        }

        return MathIrCompiler.FoldConstants(ast, effectiveOptions, flattenMemberAccess: false);
    }

    private static CompiledModule CompileModule(IrModuleBuilder mb, MathCompileOptions options)
    {
        var (optimization, tiering) = options.ResolveMicroJitOptimization(isDynamicPath: false);
        var compileOptions = new CompilationOptions
        {
            Backend = options.Backend,
            RetainIr = options.RetainIr,
            CodeArena = options.CodeArena,
            Optimization = optimization,
            Tiering = tiering,
        };
        return JitCompiler.Compile(mb.Build(verify: true), helpers: null, options: compileOptions);
    }

    // -------------------------------------------------------------------------
    // Phase 1: Unmanaged Struct Compilation
    // -------------------------------------------------------------------------

    public static CompiledStructExpression<TStruct> CompileStruct<TStruct>(
        string expressionText,
        MathNode ast,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options)
        where TStruct : unmanaged
    {
        var rootNames = new HashSet<string>(schema.Comparer);
        schema.CollectRootMemberNames(rootNames);
        var folded = FoldForModel(ast, options, rootNames);

        var resultType = InferStructType(folded, schema);

        var mb = new IrModuleBuilder();
        var inBuf = new BufferId(0);
        BufferId? outBuf = null;

        bool canBailout = NodeMayBailoutForStruct(folded, schema);
        StructEvalAbi abi = ChooseStructAbi(resultType, canBailout);

        IrFunctionBuilder fn;
        if (abi == StructEvalAbi.DirectF64)
        {
            fn = mb.DefineFunction("eval_struct", IrType.F64);
        }
        else if (abi == StructEvalAbi.DirectI32Bool)
        {
            fn = mb.DefineFunction("eval_struct", IrType.I32);
        }
        else if (abi == StructEvalAbi.DirectI64)
        {
            fn = mb.DefineFunction("eval_struct", IrType.I64);
        }
        else
        {
            outBuf = new BufferId(1);
            fn = mb.DefineFunction("eval_struct", IrType.I32);
        }

        int stride = schema.StructByteSize;
        var win = fn.CheckBufWindow(inBuf, fn.ConstI32(0), stride, writable: false);
        var bailoutLbl = new LazyLabel(fn);

        var emitter = new StructEmitter(
            fn,
            schema,
            win,
            baseOffset: 0,
            bailoutLbl);

        EmitStructReturn(fn, emitter, folded, resultType, abi, outBuf);

        if (bailoutLbl.IsUsed)
        {
            fn.MarkLabel(bailoutLbl.Get());
            if (abi == StructEvalAbi.DirectI32Bool || abi == StructEvalAbi.StatusAndBits)
            {
                fn.Return(fn.ConstI32(-1));
            }
            else if (abi == StructEvalAbi.DirectF64)
            {
                fn.Return(fn.ConstF64(double.NaN));
            }
            else
            {
                fn.Return(fn.ConstI64(0));
            }
        }

        var module = CompileModule(mb, options);

        return new CompiledStructExpression<TStruct>(
            expressionText,
            folded,
            schema,
            options,
            resultType,
            (byte)abi,
            module,
            module.GetFunction("eval_struct"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileStructBatchDouble<TStruct>(
        MathNode folded,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options)
        where TStruct : unmanaged
    {
        var mb = new IrModuleBuilder();
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);
        var fn = mb.DefineFunction("batch_f64", IrType.I32, IrType.I64, IrType.I64);

        int stride = schema.StructByteSize;
        var startIdx = fn.ToI32(fn.ArgI64(0));
        var count = fn.ToI32(fn.ArgI64(1));

        var iLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        // 4x unrolled main loop with a single input CheckBufWindow and single output CheckBufWindow per 4 structs.
        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride * 4, writable: false);
                var outWin = fn.CheckBufWindow(outBuf, fn.Shl(idx, fn.ConstI32(3)), 32, writable: true);

                for (int lane = 0; lane < 4; lane++)
                {
                    var laneBail = new LazyLabel(fn);
                    var emitter = new StructEmitter(fn, schema, inWin, lane * stride, laneBail);
                    var val = emitter.EmitAsDouble(folded);
                    fn.WindowStoreF64(outWin, lane * 8, val);

                    if (laneBail.IsUsed)
                    {
                        var lblCont = fn.DefineLabel();
                        fn.Jump(lblCont);
                        fn.MarkLabel(laneBail.Get());
                        fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                        fn.Jump(lblBailout.Get());
                        fn.MarkLabel(lblCont);
                    }
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        // Tail loop (0..3 elements).
        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride, writable: false);
                var outWin = fn.CheckBufWindow(outBuf, fn.Shl(idx, fn.ConstI32(3)), 8, writable: true);
                var laneBail = new LazyLabel(fn);
                var emitter = new StructEmitter(fn, schema, inWin, 0, laneBail);
                var val = emitter.EmitAsDouble(folded);
                fn.WindowStoreF64(outWin, 0, val);

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("batch_f64"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileStructBatchBool<TStruct>(
        MathNode folded,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options)
        where TStruct : unmanaged
    {
        var mb = new IrModuleBuilder();
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);
        var fn = mb.DefineFunction("batch_bool", IrType.I32, IrType.I64, IrType.I64);

        int stride = schema.StructByteSize;
        var startIdx = fn.ToI32(fn.ArgI64(0));
        var count = fn.ToI32(fn.ArgI64(1));

        var iLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride * 4, writable: false);
                var outWin = fn.CheckBufWindow(outBuf, idx, 4, writable: true);

                for (int lane = 0; lane < 4; lane++)
                {
                    var laneBail = new LazyLabel(fn);
                    var emitter = new StructEmitter(fn, schema, inWin, lane * stride, laneBail);
                    var b = emitter.EmitAsBool(folded);
                    fn.WindowStoreU8(outWin, lane, b);

                    if (laneBail.IsUsed)
                    {
                        var lblCont = fn.DefineLabel();
                        fn.Jump(lblCont);
                        fn.MarkLabel(laneBail.Get());
                        fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                        fn.Jump(lblBailout.Get());
                        fn.MarkLabel(lblCont);
                    }
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride, writable: false);
                var outWin = fn.CheckBufWindow(outBuf, idx, 1, writable: true);
                var laneBail = new LazyLabel(fn);
                var emitter = new StructEmitter(fn, schema, inWin, 0, laneBail);
                var b = emitter.EmitAsBool(folded);
                fn.WindowStoreU8(outWin, 0, b);

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("batch_bool"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileStructSum<TStruct>(
        MathNode folded,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options)
        where TStruct : unmanaged
    {
        var mb = new IrModuleBuilder();
        var inBuf = new BufferId(0);
        var outBuf = new BufferId(1);
        var fn = mb.DefineFunction("sum_f64", IrType.I32, IrType.I64, IrType.I64);

        int stride = schema.StructByteSize;
        var startIdx = fn.ToI32(fn.ArgI64(0));
        var count = fn.ToI32(fn.ArgI64(1));

        var iLoc = fn.DeclareLocalI32();
        var sumLoc = fn.DeclareLocalF64();
        var bailIdxLoc = fn.DeclareLocalI32();
        var outWin = fn.CheckBufWindow(outBuf, fn.ConstI32(0), 8, writable: true);
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(sumLoc, fn.WindowLoadF64(outWin, 0));
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride * 4, writable: false);

                for (int lane = 0; lane < 4; lane++)
                {
                    var laneBail = new LazyLabel(fn);
                    var emitter = new StructEmitter(fn, schema, inWin, lane * stride, laneBail);
                    var v = emitter.EmitAsDouble(folded);
                    fn.StoreLocal(sumLoc, fn.Add(fn.LoadLocal(sumLoc), v));

                    if (laneBail.IsUsed)
                    {
                        var lblCont = fn.DefineLabel();
                        fn.Jump(lblCont);
                        fn.MarkLabel(laneBail.Get());
                        fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                        fn.Jump(lblBailout.Get());
                        fn.MarkLabel(lblCont);
                    }
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride, writable: false);
                var laneBail = new LazyLabel(fn);
                var emitter = new StructEmitter(fn, schema, inWin, 0, laneBail);
                var v = emitter.EmitAsDouble(folded);
                fn.StoreLocal(sumLoc, fn.Add(fn.LoadLocal(sumLoc), v));

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.WindowStoreF64(outWin, 0, fn.LoadLocal(sumLoc));
        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.WindowStoreF64(outWin, 0, fn.LoadLocal(sumLoc));
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("sum_f64"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileStructCountMatches<TStruct>(
        MathNode folded,
        MathStructModelSchema<TStruct> schema,
        MathCompileOptions options)
        where TStruct : unmanaged
    {
        var mb = new IrModuleBuilder();
        var inBuf = new BufferId(0);
        var fn = mb.DefineFunction("count_matches", IrType.I32, IrType.I64, IrType.I64);

        int stride = schema.StructByteSize;
        var startIdx = fn.ToI32(fn.ArgI64(0));
        var count = fn.ToI32(fn.ArgI64(1));

        var iLoc = fn.DeclareLocalI32();
        var matchLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(matchLoc, fn.ConstI32(0));
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        fn.While(
            () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride * 4, writable: false);

                for (int lane = 0; lane < 4; lane++)
                {
                    var laneBail = new LazyLabel(fn);
                    var emitter = new StructEmitter(fn, schema, inWin, lane * stride, laneBail);
                    var b = emitter.EmitAsBool(folded);
                    fn.StoreLocal(matchLoc, fn.Add(fn.LoadLocal(matchLoc), b));

                    if (laneBail.IsUsed)
                    {
                        var lblCont = fn.DefineLabel();
                        fn.Jump(lblCont);
                        fn.MarkLabel(laneBail.Get());
                        fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                        fn.Jump(lblBailout.Get());
                        fn.MarkLabel(lblCont);
                    }
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
            },
            fuelPerIteration: 0);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.CheckBufWindow(inBuf, fn.Mul(idx, fn.ConstI32(stride)), stride, writable: false);
                var laneBail = new LazyLabel(fn);
                var emitter = new StructEmitter(fn, schema, inWin, 0, laneBail);
                var b = emitter.EmitAsBool(folded);
                fn.StoreLocal(matchLoc, fn.Add(fn.LoadLocal(matchLoc), b));

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.LoadLocal(matchLoc));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("count_matches"));
    }

    // -------------------------------------------------------------------------
    // Phases 2, 3, 4: Managed Class & Polymorphic GDV Compilation
    // -------------------------------------------------------------------------

    public static CompiledObjectExpression<TModel> CompileObject<TModel>(
        string expressionText,
        MathNode ast,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options)
        where TModel : class
    {
        var rootNames = new HashSet<string>(schema.Comparer);
        schema.CollectRootMemberNames(rootNames);
        var folded = FoldForModel(ast, options, rootNames);

        var resultType = InferClassType(folded, schema);

        // Collect string literals that need to be materialized as ValObj (e.g. returned as string values).
        var constObjectList = new List<object> { BailoutSentinel };
        var constStringMap = new Dictionary<string, int>(StringComparer.Ordinal);
        CollectMaterializedStrings(folded, constObjectList, constStringMap, needsValue: resultType.Type == ModelValType.String);
        if (resultType.Type == ModelValType.String)
        {
            CollectSchemaConstantStrings(schema, constObjectList, constStringMap);
        }
        bool hasConstStrings = constStringMap.Count > 0;

        bool canBailout = schema.IsPolymorphic || NodeMayBailoutForClass(folded, schema);
        ObjectEvalAbi abi = ChooseObjectAbi(resultType, canBailout, hasConstStrings);

        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        BufferId? outBuf = null;
        IrFunctionBuilder fn;

        switch (abi)
        {
            case ObjectEvalAbi.DirectF64:
                fn = mb.DefineFunction("eval_obj", IrType.F64, IrType.ObjPtr);
                break;
            case ObjectEvalAbi.DirectI32Bool:
                fn = mb.DefineFunction("eval_obj", IrType.I32, IrType.ObjPtr);
                break;
            case ObjectEvalAbi.DirectI64:
                fn = mb.DefineFunction("eval_obj", IrType.I64, IrType.ObjPtr);
                break;
            case ObjectEvalAbi.DirectStringObj:
                fn = mb.DefineFunction("eval_obj", IrType.ObjPtr, IrType.ObjPtr);
                break;
            case ObjectEvalAbi.SentinelObject:
                fn = mb.DefineFunction("eval_obj", IrType.ObjPtr, IrType.ObjPtr, IrType.ObjPtr);
                break;
            default: // StatusAndOutBytes
                outBuf = new BufferId(0);
                fn = mb.DefineFunction("eval_obj", IrType.I32, IrType.ObjPtr);
                break;
        }

        var modelNN = fn.CheckNotNull(fn.ArgObj(0));
        ValWindow? constObjsWin = null;
        if (abi == ObjectEvalAbi.SentinelObject)
        {
            var constArrNN = fn.CheckNotNull(fn.ArgObj(1));
            var objArrLayout = ClrObjectLayout.GetArrayLayout<object>();
            constObjsWin = fn.ObjSliceWindow(
                constArrNN,
                fn.ConstI32(0),
                constObjectList.Count,
                objArrLayout.LengthOffset,
                objArrLayout.DataOffset,
                objArrLayout.ElementSize,
                writable: false,
                allowObjLoad: true);
        }

        var bailoutLbl = new LazyLabel(fn);
        var emitter = new ObjectEmitter(
            fn,
            strings,
            constObjsWin,
            constStringMap,
            bailoutLbl,
            mb.AllocateTypeProfileSite);

        EmitObjectReturn(fn, emitter, modelNN, schema, folded, resultType, abi, outBuf);

        if (bailoutLbl.IsUsed)
        {
            fn.MarkLabel(bailoutLbl.Get());
            switch (abi)
            {
                case ObjectEvalAbi.DirectI32Bool:
                case ObjectEvalAbi.StatusAndOutBytes:
                    fn.Return(fn.ConstI32(-1));
                    break;
                case ObjectEvalAbi.SentinelObject:
                    fn.Return(fn.WindowLoadObj(constObjsWin!.Value, 0));
                    break;
                case ObjectEvalAbi.DirectF64:
                    fn.Return(fn.ConstF64(double.NaN));
                    break;
                case ObjectEvalAbi.DirectI64:
                    fn.Return(fn.ConstI64(0));
                    break;
                case ObjectEvalAbi.DirectStringObj:
                    fn.Return(fn.ConstNullObj());
                    break;
            }
        }

        var module = CompileModule(mb, options);

        return new CompiledObjectExpression<TModel>(
            expressionText,
            folded,
            schema,
            options,
            resultType,
            (byte)abi,
            constObjectList.ToArray(),
            constStringMap,
            module,
            module.GetFunction("eval_obj"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileObjectBatchDouble<TModel>(
        MathNode folded,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options)
        where TModel : class
    {
        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        var outBuf = new BufferId(0);
        var fn = mb.DefineFunction("batch_f64", IrType.I32, IrType.ObjPtr, IrType.I64, IrType.I64);

        var arrLayout = ClrObjectLayout.GetArrayLayout<TModel>();
        var arrNN = fn.CheckNotNull(fn.ArgObj(0));
        var startIdx = fn.ToI32(fn.ArgI64(1));
        var count = fn.ToI32(fn.ArgI64(2));

        var iLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        if (!schema.IsPolymorphic)
        {
            // Monomorphic root: 4x unrolled ObjSliceWindow + CheckBufWindow loop.
            fn.While(
                () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
                () =>
                {
                    var idx = fn.LoadLocal(iLoc);
                    var inWin = fn.ObjSliceWindow(arrNN, idx, 4, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                    var outWin = fn.CheckBufWindow(outBuf, fn.Shl(idx, fn.ConstI32(3)), 32, writable: true);

                    for (int lane = 0; lane < 4; lane++)
                    {
                        var laneBail = new LazyLabel(fn);
                        var elemRaw = fn.WindowLoadObj(inWin, lane * arrLayout.ElementSize);
                        fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                        var elemNN = fn.CheckNotNull(elemRaw);
                        var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                        var val = emitter.EmitAsDouble(elemNN, schema, folded);
                        fn.WindowStoreF64(outWin, lane * 8, val);

                        if (laneBail.IsUsed)
                        {
                            var lblCont = fn.DefineLabel();
                            fn.Jump(lblCont);
                            fn.MarkLabel(laneBail.Get());
                            fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                            fn.Jump(lblBailout.Get());
                            fn.MarkLabel(lblCont);
                        }
                    }

                    fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
                },
                fuelPerIteration: 0);
        }

        // Single-element loop (main loop for polymorphic GDV with 1 clean profile site; tail loop for monomorphic).
        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.ObjSliceWindow(arrNN, idx, 1, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                var outWin = fn.CheckBufWindow(outBuf, fn.Shl(idx, fn.ConstI32(3)), 8, writable: true);
                var laneBail = new LazyLabel(fn);
                var elemRaw = fn.WindowLoadObj(inWin, 0);
                fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                var elemNN = fn.CheckNotNull(elemRaw);
                var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                var val = emitter.EmitAsDouble(elemNN, schema, folded);
                fn.WindowStoreF64(outWin, 0, val);

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("batch_f64"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileObjectBatchBool<TModel>(
        MathNode folded,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options)
        where TModel : class
    {
        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        var outBuf = new BufferId(0);
        var fn = mb.DefineFunction("batch_bool", IrType.I32, IrType.ObjPtr, IrType.I64, IrType.I64);

        var arrLayout = ClrObjectLayout.GetArrayLayout<TModel>();
        var arrNN = fn.CheckNotNull(fn.ArgObj(0));
        var startIdx = fn.ToI32(fn.ArgI64(1));
        var count = fn.ToI32(fn.ArgI64(2));

        var iLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        if (!schema.IsPolymorphic)
        {
            fn.While(
                () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
                () =>
                {
                    var idx = fn.LoadLocal(iLoc);
                    var inWin = fn.ObjSliceWindow(arrNN, idx, 4, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                    var outWin = fn.CheckBufWindow(outBuf, idx, 4, writable: true);

                    for (int lane = 0; lane < 4; lane++)
                    {
                        var laneBail = new LazyLabel(fn);
                        var elemRaw = fn.WindowLoadObj(inWin, lane * arrLayout.ElementSize);
                        fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                        var elemNN = fn.CheckNotNull(elemRaw);
                        var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                        var b = emitter.EmitAsBool(elemNN, schema, folded);
                        fn.WindowStoreU8(outWin, lane, b);

                        if (laneBail.IsUsed)
                        {
                            var lblCont = fn.DefineLabel();
                            fn.Jump(lblCont);
                            fn.MarkLabel(laneBail.Get());
                            fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                            fn.Jump(lblBailout.Get());
                            fn.MarkLabel(lblCont);
                        }
                    }

                    fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
                },
                fuelPerIteration: 0);
        }

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.ObjSliceWindow(arrNN, idx, 1, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                var outWin = fn.CheckBufWindow(outBuf, idx, 1, writable: true);
                var laneBail = new LazyLabel(fn);
                var elemRaw = fn.WindowLoadObj(inWin, 0);
                fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                var elemNN = fn.CheckNotNull(elemRaw);
                var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                var b = emitter.EmitAsBool(elemNN, schema, folded);
                fn.WindowStoreU8(outWin, 0, b);

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("batch_bool"));
    }

    /// <summary>
    /// Compiles a Phase 4 GC-write-barrier string batch kernel using <see cref="IrFunctionBuilder.WindowStoreObj"/>
    /// to write <see cref="string"/> results directly into a managed <c>string?[]</c> array with runtime CLR
    /// reference-array covariance verification and zero managed callbacks.
    /// </summary>
    internal static (CompiledModule Module, CompiledFunction Function, bool UsesEnvelope) CompileObjectBatchStrings<TModel>(
        MathNode folded,
        MathClassModelSchema<TModel> schema,
        object[] constObjects,
        Dictionary<string, int> constStringMap,
        MathCompileOptions options)
        where TModel : class
    {
        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        var fn = mb.DefineFunction("batch_str", IrType.I32, IrType.ObjPtr, IrType.ObjPtr, IrType.I64, IrType.I64);

        bool usesEnvelope = constStringMap.Count > 0;
        var arrLayout = ClrObjectLayout.GetArrayLayout<TModel>();
        var strArrLayout = ClrObjectLayout.GetArrayLayout<string?>();

        ValObj modelsArrNN;
        ValWindow? constObjsWin = null;
        if (usesEnvelope)
        {
            var envNN = fn.CheckNotNull(fn.ArgObj(0));
            modelsArrNN = fn.CheckNotNull(fn.ObjLoadObj(envNN, ModelStringBatchEnvelope.ModelsOffset));
            var constArrNN = fn.CheckNotNull(fn.ObjLoadObj(envNN, ModelStringBatchEnvelope.ConstObjectsOffset));
            var objArrLayout = ClrObjectLayout.GetArrayLayout<object>();
            constObjsWin = fn.ObjSliceWindow(
                constArrNN,
                fn.ConstI32(0),
                constObjects.Length,
                objArrLayout.LengthOffset,
                objArrLayout.DataOffset,
                objArrLayout.ElementSize,
                writable: false,
                allowObjLoad: true);
        }
        else
        {
            modelsArrNN = fn.CheckNotNull(fn.ArgObj(0));
        }

        var resultsArrNN = fn.CheckNotNull(fn.ArgObj(1));
        var startIdx = fn.ToI32(fn.ArgI64(2));
        var count = fn.ToI32(fn.ArgI64(3));

        var iLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.ObjSliceWindow(modelsArrNN, idx, 1, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                var outWin = fn.ObjSliceWindow(resultsArrNN, idx, 1, strArrLayout.LengthOffset, strArrLayout.DataOffset, strArrLayout.ElementSize, writable: true, allowObjLoad: true);

                var laneBail = new LazyLabel(fn);
                var elemRaw = fn.WindowLoadObj(inWin, 0);
                fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                var elemNN = fn.CheckNotNull(elemRaw);
                var emitter = new ObjectEmitter(fn, strings, constObjsWin, constStringMap, laneBail, mb.AllocateTypeProfileSite);
                var strObj = emitter.EmitAsStringObj(elemNN, schema, folded);
                // Phase 4 GC write barrier + runtime CLR reference-array covariance check!
                fn.WindowStoreObj(outWin, 0, strObj);

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("batch_str"), usesEnvelope);
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileObjectSum<TModel>(
        MathNode folded,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options)
        where TModel : class
    {
        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        var outBuf = new BufferId(0);
        var fn = mb.DefineFunction("sum_f64", IrType.I32, IrType.ObjPtr, IrType.I64, IrType.I64);

        var arrLayout = ClrObjectLayout.GetArrayLayout<TModel>();
        var arrNN = fn.CheckNotNull(fn.ArgObj(0));
        var startIdx = fn.ToI32(fn.ArgI64(1));
        var count = fn.ToI32(fn.ArgI64(2));

        var outWin = fn.CheckBufWindow(outBuf, fn.ConstI32(0), 8, writable: true);
        var iLoc = fn.DeclareLocalI32();
        var sumLoc = fn.DeclareLocalF64();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(sumLoc, fn.WindowLoadF64(outWin, 0));
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        if (!schema.IsPolymorphic)
        {
            fn.While(
                () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
                () =>
                {
                    var idx = fn.LoadLocal(iLoc);
                    var inWin = fn.ObjSliceWindow(arrNN, idx, 4, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);

                    for (int lane = 0; lane < 4; lane++)
                    {
                        var laneBail = new LazyLabel(fn);
                        var elemRaw = fn.WindowLoadObj(inWin, lane * arrLayout.ElementSize);
                        fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                        var elemNN = fn.CheckNotNull(elemRaw);
                        var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                        var v = emitter.EmitAsDouble(elemNN, schema, folded);
                        fn.StoreLocal(sumLoc, fn.Add(fn.LoadLocal(sumLoc), v));

                        if (laneBail.IsUsed)
                        {
                            var lblCont = fn.DefineLabel();
                            fn.Jump(lblCont);
                            fn.MarkLabel(laneBail.Get());
                            fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                            fn.Jump(lblBailout.Get());
                            fn.MarkLabel(lblCont);
                        }
                    }

                    fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
                },
                fuelPerIteration: 0);
        }

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.ObjSliceWindow(arrNN, idx, 1, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                var laneBail = new LazyLabel(fn);
                var elemRaw = fn.WindowLoadObj(inWin, 0);
                fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                var elemNN = fn.CheckNotNull(elemRaw);
                var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                var v = emitter.EmitAsDouble(elemNN, schema, folded);
                fn.StoreLocal(sumLoc, fn.Add(fn.LoadLocal(sumLoc), v));

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.WindowStoreF64(outWin, 0, fn.LoadLocal(sumLoc));
        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.WindowStoreF64(outWin, 0, fn.LoadLocal(sumLoc));
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("sum_f64"));
    }

    internal static (CompiledModule Module, CompiledFunction Function) CompileObjectCountMatches<TModel>(
        MathNode folded,
        MathClassModelSchema<TModel> schema,
        MathCompileOptions options)
        where TModel : class
    {
        var mb = new IrModuleBuilder();
        var strings = new NativeStringIrHelpers(mb);
        var outBuf = new BufferId(0);
        var fn = mb.DefineFunction("count_matches", IrType.I32, IrType.ObjPtr, IrType.I64, IrType.I64);

        var arrLayout = ClrObjectLayout.GetArrayLayout<TModel>();
        var arrNN = fn.CheckNotNull(fn.ArgObj(0));
        var startIdx = fn.ToI32(fn.ArgI64(1));
        var count = fn.ToI32(fn.ArgI64(2));

        var outWin = fn.CheckBufWindow(outBuf, fn.ConstI32(0), 4, writable: true);
        var iLoc = fn.DeclareLocalI32();
        var matchLoc = fn.DeclareLocalI32();
        var bailIdxLoc = fn.DeclareLocalI32();
        fn.StoreLocal(iLoc, startIdx);
        fn.StoreLocal(matchLoc, fn.WindowLoadI32(outWin, 0));
        fn.StoreLocal(bailIdxLoc, fn.ConstI32(0));

        var lblBailout = new LazyLabel(fn);

        if (!schema.IsPolymorphic)
        {
            fn.While(
                () => fn.LeS(fn.Add(fn.LoadLocal(iLoc), fn.ConstI32(4)), count),
                () =>
                {
                    var idx = fn.LoadLocal(iLoc);
                    var inWin = fn.ObjSliceWindow(arrNN, idx, 4, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);

                    for (int lane = 0; lane < 4; lane++)
                    {
                        var laneBail = new LazyLabel(fn);
                        var elemRaw = fn.WindowLoadObj(inWin, lane * arrLayout.ElementSize);
                        fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                        var elemNN = fn.CheckNotNull(elemRaw);
                        var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                        var b = emitter.EmitAsBool(elemNN, schema, folded);
                        fn.StoreLocal(matchLoc, fn.Add(fn.LoadLocal(matchLoc), b));

                        if (laneBail.IsUsed)
                        {
                            var lblCont = fn.DefineLabel();
                            fn.Jump(lblCont);
                            fn.MarkLabel(laneBail.Get());
                            fn.StoreLocal(bailIdxLoc, lane == 0 ? idx : fn.Add(idx, fn.ConstI32(lane)));
                            fn.Jump(lblBailout.Get());
                            fn.MarkLabel(lblCont);
                        }
                    }

                    fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(4)));
                },
                fuelPerIteration: 0);
        }

        fn.While(
            () => fn.LtS(fn.LoadLocal(iLoc), count),
            () =>
            {
                var idx = fn.LoadLocal(iLoc);
                var inWin = fn.ObjSliceWindow(arrNN, idx, 1, arrLayout.LengthOffset, arrLayout.DataOffset, arrLayout.ElementSize, writable: false, allowObjLoad: true);
                var laneBail = new LazyLabel(fn);
                var elemRaw = fn.WindowLoadObj(inWin, 0);
                fn.BranchIfTrue(fn.Eq(elemRaw, fn.ConstNullObj()), laneBail.Get());
                var elemNN = fn.CheckNotNull(elemRaw);
                var emitter = new ObjectEmitter(fn, strings, null, null, laneBail, mb.AllocateTypeProfileSite);
                var b = emitter.EmitAsBool(elemNN, schema, folded);
                fn.StoreLocal(matchLoc, fn.Add(fn.LoadLocal(matchLoc), b));

                if (laneBail.IsUsed)
                {
                    var lblCont = fn.DefineLabel();
                    fn.Jump(lblCont);
                    fn.MarkLabel(laneBail.Get());
                    fn.StoreLocal(bailIdxLoc, idx);
                    fn.Jump(lblBailout.Get());
                    fn.MarkLabel(lblCont);
                }

                fn.StoreLocal(iLoc, fn.Add(idx, fn.ConstI32(1)));
            },
            fuelPerIteration: 0);

        fn.WindowStoreI32(outWin, 0, fn.LoadLocal(matchLoc));
        fn.Return(fn.ConstI32(0));

        if (lblBailout.IsUsed)
        {
            fn.MarkLabel(lblBailout.Get());
            fn.WindowStoreI32(outWin, 0, fn.LoadLocal(matchLoc));
            fn.Return(fn.Sub(fn.ConstI32(-1), fn.LoadLocal(bailIdxLoc)));
        }

        var module = CompileModule(mb, options);
        return (module, module.GetFunction("count_matches"));
    }

    // -------------------------------------------------------------------------
    // ABI Selection & Return Emission
    // -------------------------------------------------------------------------

    private static StructEvalAbi ChooseStructAbi(ModelTypeInfo resultType, bool canBailout)
    {
        if (resultType.IsNullable || resultType.Type == ModelValType.Null)
        {
            return StructEvalAbi.StatusAndBits;
        }

        return resultType.Type switch
        {
            ModelValType.Boolean => StructEvalAbi.DirectI32Bool,
            ModelValType.Number when !canBailout => StructEvalAbi.DirectF64,
            ModelValType.Integer or ModelValType.DateTime or ModelValType.Duration when !canBailout => StructEvalAbi.DirectI64,
            _ => StructEvalAbi.StatusAndBits,
        };
    }

    private static ObjectEvalAbi ChooseObjectAbi(ModelTypeInfo resultType, bool canBailout, bool hasConstStrings)
    {
        if (resultType.Type == ModelValType.String)
        {
            return (!canBailout && !hasConstStrings) ? ObjectEvalAbi.DirectStringObj : ObjectEvalAbi.SentinelObject;
        }

        if (resultType.IsNullable || resultType.Type == ModelValType.Null)
        {
            return ObjectEvalAbi.StatusAndOutBytes;
        }

        return resultType.Type switch
        {
            ModelValType.Boolean => ObjectEvalAbi.DirectI32Bool,
            ModelValType.Number when !canBailout => ObjectEvalAbi.DirectF64,
            ModelValType.Integer or ModelValType.DateTime or ModelValType.Duration when !canBailout => ObjectEvalAbi.DirectI64,
            _ => ObjectEvalAbi.StatusAndOutBytes,
        };
    }

    private static void EmitStructReturn(
        IrFunctionBuilder fn,
        StructEmitter emitter,
        MathNode folded,
        ModelTypeInfo resultType,
        StructEvalAbi abi,
        BufferId? outBuf)
    {
        switch (abi)
        {
            case StructEvalAbi.DirectF64:
                fn.Return(emitter.EmitAsDouble(folded));
                return;

            case StructEvalAbi.DirectI32Bool:
                fn.Return(emitter.EmitAsBool(folded));
                return;

            case StructEvalAbi.DirectI64:
            {
                var v = emitter.EmitValue(folded);
                fn.Return(v.IntVal!.Value);
                return;
            }

            default:
            {
                var outWin = fn.CheckBufWindow(outBuf!.Value, fn.ConstI32(0), 8, writable: true);
                var v = emitter.EmitValue(folded);
                if (v.Type == ModelValType.Null)
                {
                    fn.WindowStoreI64(outWin, 0, fn.ConstI64(0));
                    fn.Return(fn.ConstI32(0));
                    return;
                }

                ValI64 payload = v.Type switch
                {
                    ModelValType.Boolean => fn.ToI64(v.BoolVal!.Value),
                    ModelValType.Number => fn.BitCastToI64(v.FloatVal!.Value),
                    _ => v.IntVal!.Value,
                };
                fn.WindowStoreI64(outWin, 0, payload);
                if (v.IsNull is { } isNull)
                {
                    fn.Return(fn.Eq(isNull, fn.ConstI32(0)));
                }
                else
                {
                    fn.Return(fn.ConstI32(1));
                }
                return;
            }
        }
    }

    private static void EmitObjectReturn(
        IrFunctionBuilder fn,
        ObjectEmitter emitter,
        ValObj modelNN,
        MathClassModelSchemaBase schema,
        MathNode folded,
        ModelTypeInfo resultType,
        ObjectEvalAbi abi,
        BufferId? outBuf)
    {
        switch (abi)
        {
            case ObjectEvalAbi.DirectF64:
                fn.Return(emitter.EmitAsDouble(modelNN, schema, folded));
                return;

            case ObjectEvalAbi.DirectI32Bool:
                fn.Return(emitter.EmitAsBool(modelNN, schema, folded));
                return;

            case ObjectEvalAbi.DirectI64:
            {
                var v = emitter.EmitValue(modelNN, schema, folded);
                fn.Return(v.IntVal!.Value);
                return;
            }

            case ObjectEvalAbi.DirectStringObj:
            case ObjectEvalAbi.SentinelObject:
                fn.Return(emitter.EmitAsStringObj(modelNN, schema, folded));
                return;

            default:
            {
                var outWin = fn.CheckBufWindow(outBuf!.Value, fn.ConstI32(0), 8, writable: true);
                var v = emitter.EmitValue(modelNN, schema, folded);
                if (v.Type == ModelValType.Null)
                {
                    fn.WindowStoreI64(outWin, 0, fn.ConstI64(0));
                    fn.Return(fn.ConstI32(0));
                    return;
                }

                ValI64 payload = v.Type switch
                {
                    ModelValType.Boolean => fn.ToI64(v.BoolVal!.Value),
                    ModelValType.Number => fn.BitCastToI64(v.FloatVal!.Value),
                    _ => v.IntVal!.Value,
                };
                fn.WindowStoreI64(outWin, 0, payload);
                if (v.IsNull is { } isNull)
                {
                    fn.Return(fn.Eq(isNull, fn.ConstI32(0)));
                }
                else
                {
                    fn.Return(fn.ConstI32(1));
                }
                return;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Type Inference & Validation
    // -------------------------------------------------------------------------

    private static ModelValType ToModelValType(ModelScalarKind kind) => kind switch
    {
        ModelScalarKind.Bool => ModelValType.Boolean,
        ModelScalarKind.Float32 or ModelScalarKind.Float64 => ModelValType.Number,
        ModelScalarKind.DateTime => ModelValType.DateTime,
        ModelScalarKind.TimeSpan => ModelValType.Duration,
        ModelScalarKind.String => ModelValType.String,
        _ => ModelValType.Integer,
    };

    private static ModelValType ToModelValType(CalcValueKind kind) => kind switch
    {
        CalcValueKind.Null => ModelValType.Null,
        CalcValueKind.Boolean => ModelValType.Boolean,
        CalcValueKind.Integer => ModelValType.Integer,
        CalcValueKind.Number => ModelValType.Number,
        CalcValueKind.DateTime => ModelValType.DateTime,
        CalcValueKind.Duration => ModelValType.Duration,
        CalcValueKind.String => ModelValType.String,
        _ => throw new MathEvaluationException($"Unsupported value kind: {kind}."),
    };

    private static ModelTypeInfo UnifyBranchTypes(ModelTypeInfo a, ModelTypeInfo b)
    {
        if (a.Type == ModelValType.Null) return b with { IsNullable = true };
        if (b.Type == ModelValType.Null) return a with { IsNullable = true };
        if (a.Type == b.Type) return new ModelTypeInfo(a.Type, a.IsNullable || b.IsNullable);
        if (a.IsNumeric && b.IsNumeric) return new ModelTypeInfo(ModelValType.Number, a.IsNullable || b.IsNullable);

        throw new MathEvaluationException(
            $"Incompatible branch types '{a.Type}' and '{b.Type}' in typed model expression.");
    }

    private static bool TryExtractMemberPath(MathNode node, out List<string> path)
    {
        if (node is VariableNode v)
        {
            path = [v.Name];
            return true;
        }

        if (node is MemberAccessNode ma && TryExtractMemberPath(ma.Target, out path))
        {
            path.Add(ma.MemberName);
            return true;
        }

        path = null!;
        return false;
    }

    private static (MathNode Inner, AsciiCaseMode CaseMode) UnwrapCaseFold(MathNode node)
    {
        if (node is CallNode c && c.Arguments.Length == 1)
        {
            string lower = c.Name.ToLowerInvariant();
            if (lower is "tolower" or "lower") return (c.Arguments[0], AsciiCaseMode.ToLower);
            if (lower is "toupper" or "upper") return (c.Arguments[0], AsciiCaseMode.ToUpper);
        }

        return (node, AsciiCaseMode.None);
    }

    private static bool TryGetStaticString(MathNode node, out string value)
    {
        if (node is StringLiteralNode s) { value = s.Value; return true; }
        if (node is ConstantValueNode c && c.Value.Kind == CalcValueKind.String) { value = c.Value.RawString!; return true; }
        value = string.Empty;
        return false;
    }

    private static void CollectSchemaConstantStrings(
        MathClassModelSchemaBase schema,
        List<object> constObjects,
        Dictionary<string, int> map)
    {
        foreach (var m in schema.Members.Values)
        {
            if (m.Kind == ModelMemberKind.Constant && m.ConstantValue.Kind == CalcValueKind.String)
            {
                AddConstString(m.ConstantValue.RawString!, constObjects, map);
            }
            else if (m.Kind == ModelMemberKind.NestedObject && m.NestedObjectSchema is not null)
            {
                CollectSchemaConstantStrings(m.NestedObjectSchema, constObjects, map);
            }
        }

        for (int i = 0; i < schema.Variants.Count; i++)
        {
            CollectSchemaConstantStrings(schema.Variants[i].Schema, constObjects, map);
        }
    }

    private static void CollectMaterializedStrings(
        MathNode node,
        List<object> constObjects,
        Dictionary<string, int> map,
        bool needsValue)
    {
        switch (node)
        {
            case StringLiteralNode s when needsValue:
                AddConstString(s.Value, constObjects, map);
                break;

            case ConstantValueNode c when needsValue && c.Value.Kind == CalcValueKind.String:
                AddConstString(c.Value.RawString!, constObjects, map);
                break;

            case TernaryNode t:
                CollectMaterializedStrings(t.Condition, constObjects, map, needsValue: false);
                CollectMaterializedStrings(t.WhenTrue, constObjects, map, needsValue);
                CollectMaterializedStrings(t.WhenFalse, constObjects, map, needsValue);
                break;

            case BinaryNode b when b.Op == BinaryOp.NullCoalesce:
                CollectMaterializedStrings(b.Left, constObjects, map, needsValue);
                CollectMaterializedStrings(b.Right, constObjects, map, needsValue);
                break;

            case CallNode c when c.Name.Equals("if", StringComparison.OrdinalIgnoreCase) && c.Arguments.Length == 3:
                CollectMaterializedStrings(c.Arguments[0], constObjects, map, needsValue: false);
                CollectMaterializedStrings(c.Arguments[1], constObjects, map, needsValue);
                CollectMaterializedStrings(c.Arguments[2], constObjects, map, needsValue);
                break;

            case CallNode c when c.Name.Equals("coalesce", StringComparison.OrdinalIgnoreCase):
                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    CollectMaterializedStrings(c.Arguments[i], constObjects, map, needsValue);
                }
                break;
        }
    }

    private static void AddConstString(string s, List<object> constObjects, Dictionary<string, int> map)
    {
        if (!map.ContainsKey(s))
        {
            map[s] = constObjects.Count;
            constObjects.Add(s);
        }
    }

    private static ModelTypeInfo InferStructType(MathNode node, MathStructModelSchemaBase schema)
        => InferNodeType(node, structSchema: schema, classSchema: null);

    private static ModelTypeInfo InferClassType(MathNode node, MathClassModelSchemaBase schema)
    {
        if (schema.IsPolymorphic)
        {
            ModelTypeInfo? unified = null;
            for (int i = 0; i < schema.Variants.Count; i++)
            {
                var vt = InferClassType(node, schema.Variants[i].Schema);
                unified = unified is null ? vt : UnifyBranchTypes(unified.Value, vt);
            }

            return unified ?? throw new MathEvaluationException("Polymorphic schema has no registered variants.");
        }

        return InferNodeType(node, structSchema: null, classSchema: schema);
    }

    private static ModelTypeInfo ResolvePathType(
        IReadOnlyList<string> path,
        int index,
        MathStructModelSchemaBase? structSchema,
        MathClassModelSchemaBase? classSchema,
        bool inheritedNullable,
        bool allowObjectLeaf)
    {
        string name = path[index];
        bool isLast = index == path.Count - 1;

        if (structSchema is not null)
        {
            if (!structSchema.TryGetMember(name, out var m))
            {
                throw new MathEvaluationException($"Unknown struct field '{name}' (in '{string.Join('.', path)}').");
            }

            if (isLast)
            {
                return m.Kind switch
                {
                    ModelMemberKind.Scalar => new ModelTypeInfo(ToModelValType(m.ScalarKind), inheritedNullable || m.IsNullable),
                    ModelMemberKind.Constant => new ModelTypeInfo(ToModelValType(m.ConstantValue.Kind), inheritedNullable || m.ConstantValue.IsNull),
                    _ => throw new MathEvaluationException($"Struct member '{name}' is an embedded struct and must be accessed via a subfield."),
                };
            }

            if (m.Kind != ModelMemberKind.EmbeddedStruct)
            {
                throw new MathEvaluationException($"Struct member '{name}' is not a nested struct and cannot be dereferenced with '.{path[index + 1]}'.");
            }

            return ResolvePathType(path, index + 1, m.EmbeddedStructSchema!, null, inheritedNullable, allowObjectLeaf);
        }

        if (classSchema is not null)
        {
            if (classSchema.IsPolymorphic)
            {
                ModelTypeInfo? unified = null;
                for (int v = 0; v < classSchema.Variants.Count; v++)
                {
                    var vt = ResolvePathType(path, index, null, classSchema.Variants[v].Schema, inheritedNullable, allowObjectLeaf);
                    unified = unified is null ? vt : UnifyBranchTypes(unified.Value, vt);
                }
                return unified ?? throw new MathEvaluationException($"Polymorphic schema '{classSchema.ModelType.Name}' has no registered variants.");
            }

            if (!classSchema.TryGetMember(name, out var m))
            {
                throw new MathEvaluationException($"Unknown field '{name}' on model '{classSchema.ModelType.Name}' (in '{string.Join('.', path)}').");
            }

            if (isLast)
            {
                return m.Kind switch
                {
                    ModelMemberKind.Scalar => new ModelTypeInfo(ToModelValType(m.ScalarKind), inheritedNullable || m.IsNullable),
                    ModelMemberKind.Constant => new ModelTypeInfo(ToModelValType(m.ConstantValue.Kind), inheritedNullable || m.ConstantValue.IsNull),
                    ModelMemberKind.NestedObject when allowObjectLeaf => new ModelTypeInfo(ModelValType.Null, true),
                    ModelMemberKind.NestedObject => throw new MathEvaluationException($"Member '{name}' is a nested object and must be dereferenced (e.g. '{name}.property') or tested with isNull({name})."),
                    _ => throw new MathEvaluationException($"Member '{name}' is an embedded struct and must be dereferenced (e.g. '{name}.field')."),
                };
            }

            return m.Kind switch
            {
                ModelMemberKind.NestedObject => ResolvePathType(path, index + 1, null, m.NestedObjectSchema!, inheritedNullable: true, allowObjectLeaf),
                ModelMemberKind.EmbeddedStruct => ResolvePathType(path, index + 1, m.EmbeddedStructSchema!, null, inheritedNullable, allowObjectLeaf),
                _ => throw new MathEvaluationException($"Member '{name}' is a scalar field and cannot be dereferenced with '.{path[index + 1]}'."),
            };
        }

        throw new MathEvaluationException($"Cannot resolve member path '{string.Join('.', path)}'.");
    }

    private static ModelTypeInfo InferNodeType(
        MathNode node,
        MathStructModelSchemaBase? structSchema,
        MathClassModelSchemaBase? classSchema)
    {
        switch (node)
        {
            case NullLiteralNode:
                return new ModelTypeInfo(ModelValType.Null, true);
            case BooleanLiteralNode:
                return new ModelTypeInfo(ModelValType.Boolean, false);
            case IntegerLiteralNode:
                return new ModelTypeInfo(ModelValType.Integer, false);
            case NumberLiteralNode:
                return new ModelTypeInfo(ModelValType.Number, false);
            case StringLiteralNode:
                return new ModelTypeInfo(ModelValType.String, false);
            case ConstantValueNode c:
                return new ModelTypeInfo(ToModelValType(c.Value.Kind), c.Value.IsNull);

            case VariableNode or MemberAccessNode:
                if (TryExtractMemberPath(node, out var path))
                {
                    return ResolvePathType(path, 0, structSchema, classSchema, inheritedNullable: false, allowObjectLeaf: false);
                }
                throw new MathEvaluationException($"Unsupported member access target in '{node}'.");

            case UnaryNode u:
            {
                var op = InferNodeType(u.Operand, structSchema, classSchema);
                if (u.Op == UnaryOp.Not)
                {
                    return new ModelTypeInfo(ModelValType.Boolean, false);
                }
                return op.Type is ModelValType.Integer or ModelValType.Number or ModelValType.Duration
                    ? new ModelTypeInfo(op.Type, false)
                    : throw new MathEvaluationException($"Unary '-' is not valid for type '{op.Type}'.");
            }

            case BinaryNode b:
                return InferBinaryType(b, structSchema, classSchema);

            case TernaryNode t:
                _ = InferNodeType(t.Condition, structSchema, classSchema);
                return UnifyBranchTypes(
                    InferNodeType(t.WhenTrue, structSchema, classSchema),
                    InferNodeType(t.WhenFalse, structSchema, classSchema));

            case CallNode c:
                return InferCallType(c, structSchema, classSchema);

            default:
                throw new MathEvaluationException($"Unsupported AST node '{node.GetType().Name}' in typed model expression.");
        }
    }

    private static ModelTypeInfo InferBinaryType(
        BinaryNode b,
        MathStructModelSchemaBase? structSchema,
        MathClassModelSchemaBase? classSchema)
    {
        switch (b.Op)
        {
            case BinaryOp.And:
            case BinaryOp.Or:
            case BinaryOp.Xor:
            case BinaryOp.In:
                _ = InferNodeType(b.Left, structSchema, classSchema);
                _ = InferNodeType(b.Right, structSchema, classSchema);
                return new ModelTypeInfo(ModelValType.Boolean, false);

            case BinaryOp.Equal:
            case BinaryOp.NotEqual:
            {
                // Allow `nestedObj == null` and `nestedObj != null`.
                if (b.Right is NullLiteralNode && TryExtractMemberPath(b.Left, out var lp))
                {
                    _ = ResolvePathType(lp, 0, structSchema, classSchema, false, allowObjectLeaf: true);
                    return new ModelTypeInfo(ModelValType.Boolean, false);
                }
                if (b.Left is NullLiteralNode && TryExtractMemberPath(b.Right, out var rp))
                {
                    _ = ResolvePathType(rp, 0, structSchema, classSchema, false, allowObjectLeaf: true);
                    return new ModelTypeInfo(ModelValType.Boolean, false);
                }

                var (li, _) = UnwrapCaseFold(b.Left);
                var (ri, _) = UnwrapCaseFold(b.Right);
                _ = InferNodeType(li, structSchema, classSchema);
                _ = InferNodeType(ri, structSchema, classSchema);
                return new ModelTypeInfo(ModelValType.Boolean, false);
            }

            case BinaryOp.Less:
            case BinaryOp.LessOrEqual:
            case BinaryOp.Greater:
            case BinaryOp.GreaterOrEqual:
                _ = InferNodeType(b.Left, structSchema, classSchema);
                _ = InferNodeType(b.Right, structSchema, classSchema);
                return new ModelTypeInfo(ModelValType.Boolean, false);

            case BinaryOp.NullCoalesce:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if (!lt.IsNullable && lt.Type != ModelValType.Null)
                {
                    return lt;
                }
                if (lt.Type == ModelValType.Null)
                {
                    return rt;
                }
                var unified = UnifyBranchTypes(lt with { IsNullable = false }, rt);
                return unified with { IsNullable = rt.IsNullable };
            }

            case BinaryOp.Add:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if (lt.Type == ModelValType.Integer && rt.Type == ModelValType.Integer) return new(ModelValType.Integer, false);
                if (lt.IsNumeric && rt.IsNumeric) return new(ModelValType.Number, false);
                if ((lt.Type == ModelValType.DateTime && rt.Type == ModelValType.Duration)
                    || (lt.Type == ModelValType.Duration && rt.Type == ModelValType.DateTime))
                {
                    return new(ModelValType.DateTime, false);
                }
                if (lt.Type == ModelValType.Duration && rt.Type == ModelValType.Duration) return new(ModelValType.Duration, false);
                throw new MathEvaluationException($"Operator '+' is not supported for '{lt.Type}' and '{rt.Type}' in typed model compilation.");
            }

            case BinaryOp.Subtract:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if (lt.Type == ModelValType.Integer && rt.Type == ModelValType.Integer) return new(ModelValType.Integer, false);
                if (lt.IsNumeric && rt.IsNumeric) return new(ModelValType.Number, false);
                if (lt.Type == ModelValType.DateTime && rt.Type == ModelValType.Duration) return new(ModelValType.DateTime, false);
                if (lt.Type == ModelValType.DateTime && rt.Type == ModelValType.DateTime) return new(ModelValType.Duration, false);
                if (lt.Type == ModelValType.Duration && rt.Type == ModelValType.Duration) return new(ModelValType.Duration, false);
                throw new MathEvaluationException($"Operator '-' is not supported for '{lt.Type}' and '{rt.Type}'.");
            }

            case BinaryOp.Multiply:
            case BinaryOp.Modulo:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if (lt.Type == ModelValType.Integer && rt.Type == ModelValType.Integer) return new(ModelValType.Integer, false);
                if (lt.IsNumeric && rt.IsNumeric) return new(ModelValType.Number, false);
                throw new MathEvaluationException($"Operator '{b.Op}' requires numeric operands.");
            }

            case BinaryOp.Divide:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if ((lt.IsNumeric && rt.IsNumeric) || (lt.Type == ModelValType.Duration && rt.Type == ModelValType.Duration))
                {
                    return new(ModelValType.Number, false);
                }
                throw new MathEvaluationException($"Operator '/' is not supported for '{lt.Type}' and '{rt.Type}'.");
            }

            case BinaryOp.Power:
            {
                var lt = InferNodeType(b.Left, structSchema, classSchema);
                var rt = InferNodeType(b.Right, structSchema, classSchema);
                if (lt.IsNumeric && rt.IsNumeric) return new(ModelValType.Number, false);
                throw new MathEvaluationException("Operator '^' requires numeric operands.");
            }

            default:
                throw new MathEvaluationException($"Unsupported binary operator '{b.Op}'.");
        }
    }

    private static ModelTypeInfo InferCallType(
        CallNode c,
        MathStructModelSchemaBase? structSchema,
        MathClassModelSchemaBase? classSchema)
    {
        string lower = c.Name.ToLowerInvariant();
        int arity = c.Arguments.Length;

        if (lower == "if" && arity == 3)
        {
            _ = InferNodeType(c.Arguments[0], structSchema, classSchema);
            return UnifyBranchTypes(
                InferNodeType(c.Arguments[1], structSchema, classSchema),
                InferNodeType(c.Arguments[2], structSchema, classSchema));
        }

        if (lower == "coalesce" && arity >= 1)
        {
            var t = InferNodeType(c.Arguments[^1], structSchema, classSchema);
            for (int i = arity - 2; i >= 0; i--)
            {
                var cur = InferNodeType(c.Arguments[i], structSchema, classSchema);
                if (!cur.IsNullable && cur.Type != ModelValType.Null)
                {
                    t = cur;
                }
                else if (cur.Type != ModelValType.Null)
                {
                    t = UnifyBranchTypes(cur with { IsNullable = false }, t) with { IsNullable = t.IsNullable };
                }
            }
            return t;
        }

        if (lower == "isnull" && arity == 1)
        {
            if (TryExtractMemberPath(c.Arguments[0], out var path))
            {
                _ = ResolvePathType(path, 0, structSchema, classSchema, false, allowObjectLeaf: true);
            }
            else
            {
                _ = InferNodeType(c.Arguments[0], structSchema, classSchema);
            }
            return new(ModelValType.Boolean, false);
        }

        if (arity == 2 && lower is "startswith" or "endswith" or "contains")
        {
            var (sInner, _) = UnwrapCaseFold(c.Arguments[0]);
            _ = InferNodeType(sInner, structSchema, classSchema);
            _ = InferNodeType(c.Arguments[1], structSchema, classSchema);
            return new(ModelValType.Boolean, false);
        }

        if (arity == 2 && lower == "indexof")
        {
            var (sInner, _) = UnwrapCaseFold(c.Arguments[0]);
            _ = InferNodeType(sInner, structSchema, classSchema);
            _ = InferNodeType(c.Arguments[1], structSchema, classSchema);
            return new(ModelValType.Integer, false);
        }

        if (arity == 1 && lower is "length" or "len")
        {
            var (sInner, _) = UnwrapCaseFold(c.Arguments[0]);
            _ = InferNodeType(sInner, structSchema, classSchema);
            return new(ModelValType.Integer, false);
        }

        if (arity == 1 && lower == "bool")
        {
            _ = InferNodeType(c.Arguments[0], structSchema, classSchema);
            return new(ModelValType.Boolean, false);
        }

        if (arity == 1 && lower is "int" or "hour" or "minute" or "second" or "millisecond" or "dayofweek")
        {
            _ = InferNodeType(c.Arguments[0], structSchema, classSchema);
            return new(ModelValType.Integer, false);
        }

        if (arity == 1 && lower is "double" or "sqrt" or "abs" or "floor" or "ceil" or "ceiling" or "trunc" or "truncate" or "round"
            or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "sinh" or "cosh" or "tanh"
            or "exp" or "ln" or "log" or "log10" or "log2"
            or "totaldays" or "totalhours" or "totalminutes" or "totalseconds" or "totalmilliseconds")
        {
            var argT = InferNodeType(c.Arguments[0], structSchema, classSchema);
            if (lower == "abs" && argT.Type == ModelValType.Integer)
            {
                return new(ModelValType.Integer, false);
            }
            return new(ModelValType.Number, false);
        }

        if (arity == 2 && lower is "pow" or "atan2")
        {
            _ = InferNodeType(c.Arguments[0], structSchema, classSchema);
            _ = InferNodeType(c.Arguments[1], structSchema, classSchema);
            return new(ModelValType.Number, false);
        }

        if (arity == 3 && lower == "clamp")
        {
            var t0 = InferNodeType(c.Arguments[0], structSchema, classSchema);
            var t1 = InferNodeType(c.Arguments[1], structSchema, classSchema);
            var t2 = InferNodeType(c.Arguments[2], structSchema, classSchema);
            if (t0.Type == ModelValType.Integer && t1.Type == ModelValType.Integer && t2.Type == ModelValType.Integer)
            {
                return new(ModelValType.Integer, false);
            }
            return new(ModelValType.Number, false);
        }

        if (arity >= 2 && lower is "min" or "max")
        {
            bool allInt = true;
            for (int i = 0; i < arity; i++)
            {
                var at = InferNodeType(c.Arguments[i], structSchema, classSchema);
                if (at.Type != ModelValType.Integer) allInt = false;
            }
            return new(allInt ? ModelValType.Integer : ModelValType.Number, false);
        }

        throw new MathEvaluationException($"Function '{c.Name}' with {arity} argument(s) is not supported in typed model expressions.");
    }

    private static bool NodeMayBailoutForStruct(MathNode node, MathStructModelSchemaBase schema)
        => NodeMayBailoutCore(node, schema, null);

    private static bool NodeMayBailoutForClass(MathNode node, MathClassModelSchemaBase schema)
        => schema.IsPolymorphic || NodeMayBailoutCore(node, null, schema);

    private static bool NodeMayBailoutCore(MathNode node, MathStructModelSchemaBase? structSchema, MathClassModelSchemaBase? classSchema)
    {
        switch (node)
        {
            case NumberLiteralNode or IntegerLiteralNode or BooleanLiteralNode or StringLiteralNode or NullLiteralNode or ConstantValueNode:
                return false;

            case VariableNode or MemberAccessNode:
                if (TryExtractMemberPath(node, out var path))
                {
                    var ti = ResolvePathType(path, 0, structSchema, classSchema, false, allowObjectLeaf: true);
                    if (ti.Type == ModelValType.DateTime || ti.IsNullable) return true;
                    return HasPolymorphicSegment(path, classSchema);
                }
                return true;

            case UnaryNode u:
                return u.Op == UnaryOp.Negate || NodeMayBailoutCore(u.Operand, structSchema, classSchema);

            case BinaryNode b:
                if (b.Op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.Modulo)
                {
                    var lt = InferNodeType(b.Left, structSchema, classSchema);
                    var rt = InferNodeType(b.Right, structSchema, classSchema);
                    if (lt.Type is ModelValType.Integer or ModelValType.DateTime or ModelValType.Duration
                        || rt.Type is ModelValType.Integer or ModelValType.DateTime or ModelValType.Duration
                        || lt.IsNullable || rt.IsNullable)
                    {
                        return true;
                    }
                }
                return NodeMayBailoutCore(b.Left, structSchema, classSchema)
                    || NodeMayBailoutCore(b.Right, structSchema, classSchema);

            case TernaryNode t:
                return NodeMayBailoutCore(t.Condition, structSchema, classSchema)
                    || NodeMayBailoutCore(t.WhenTrue, structSchema, classSchema)
                    || NodeMayBailoutCore(t.WhenFalse, structSchema, classSchema);

            case CallNode c:
            {
                string lower = c.Name.ToLowerInvariant();
                if (lower is "tolower" or "lower" or "toupper" or "upper" or "startswith" or "endswith" or "contains" or "indexof" or "int" or "abs")
                {
                    return true;
                }
                for (int i = 0; i < c.Arguments.Length; i++)
                {
                    if (NodeMayBailoutCore(c.Arguments[i], structSchema, classSchema)) return true;
                }
                return false;
            }

            default:
                return true;
        }
    }

    private static bool HasPolymorphicSegment(IReadOnlyList<string> path, MathClassModelSchemaBase? schema)
    {
        var cur = schema;
        for (int i = 0; i < path.Count && cur is not null; i++)
        {
            if (cur.IsPolymorphic) return true;
            if (!cur.TryGetMember(path[i], out var m)) return false;
            cur = m.Kind == ModelMemberKind.NestedObject ? m.NestedObjectSchema : null;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // Shared Value Representation & IR Helpers
    // -------------------------------------------------------------------------

    private readonly record struct EmittedVal(
        ModelValType Type,
        ValI32? BoolVal = null,
        ValI64? IntVal = null,
        ValF64? FloatVal = null,
        ValObj? ObjVal = null,
        ValI32? IsNull = null);

    private static ValI64 ReadScalarIntFromWindow(IrFunctionBuilder fn, ValWindow win, int offset, ModelScalarKind kind)
        => kind switch
        {
            ModelScalarKind.UInt8 => fn.ToI64(fn.WindowLoadU8(win, offset)),
            ModelScalarKind.Int8 => fn.ToI64(fn.ShrS(fn.Shl(fn.WindowLoadU8(win, offset), fn.ConstI32(24)), fn.ConstI32(24))),
            ModelScalarKind.UInt16 => fn.ToI64(fn.WindowLoadU16(win, offset)),
            ModelScalarKind.Int16 => fn.ToI64(fn.ShrS(fn.Shl(fn.WindowLoadU16(win, offset), fn.ConstI32(16)), fn.ConstI32(16))),
            ModelScalarKind.Int32 => fn.ToI64(fn.WindowLoadI32(win, offset)),
            ModelScalarKind.UInt32 => fn.And(fn.ToI64(fn.WindowLoadI32(win, offset)), fn.ConstI64(0xFFFF_FFFFL)),
            ModelScalarKind.Int64 or ModelScalarKind.UInt64 or ModelScalarKind.TimeSpan => fn.WindowLoadI64(win, offset),
            _ => throw new MathEvaluationException($"Unexpected integer scalar kind: {kind}."),
        };

    private static ValI64 ReadScalarIntFromObj(IrFunctionBuilder fn, ValObj objNN, int offset, ModelScalarKind kind)
        => kind switch
        {
            ModelScalarKind.UInt8 => fn.ToI64(fn.ObjLoadU8(objNN, offset)),
            ModelScalarKind.Int8 => fn.ToI64(fn.ShrS(fn.Shl(fn.ObjLoadU8(objNN, offset), fn.ConstI32(24)), fn.ConstI32(24))),
            ModelScalarKind.UInt16 => fn.ToI64(fn.ObjLoadU16(objNN, offset)),
            ModelScalarKind.Int16 => fn.ToI64(fn.ShrS(fn.Shl(fn.ObjLoadU16(objNN, offset), fn.ConstI32(16)), fn.ConstI32(16))),
            ModelScalarKind.Int32 => fn.ToI64(fn.ObjLoadI32(objNN, offset)),
            ModelScalarKind.UInt32 => fn.And(fn.ToI64(fn.ObjLoadI32(objNN, offset)), fn.ConstI64(0xFFFF_FFFFL)),
            ModelScalarKind.Int64 or ModelScalarKind.UInt64 or ModelScalarKind.TimeSpan => fn.ObjLoadI64(objNN, offset),
            _ => throw new MathEvaluationException($"Unexpected integer scalar kind: {kind}."),
        };

    private static EmittedVal EmitScalarFromWindow(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseOffset,
        ModelMemberDescriptor m,
        LazyLabel bailoutLabel)
    {
        int fieldOff = baseOffset + m.ByteOffset;
        ValI32? isNull = null;
        int valOff = fieldOff;
        if (m.IsNullable)
        {
            var hasVal = fn.WindowLoadU8(win, fieldOff + m.NullableHasValueOffset);
            isNull = fn.Eq(hasVal, fn.ConstI32(0));
            valOff = fieldOff + m.NullableValueOffset;
        }

        switch (m.ScalarKind)
        {
            case ModelScalarKind.Bool:
                return new EmittedVal(ModelValType.Boolean, BoolVal: fn.Ne(fn.WindowLoadU8(win, valOff), fn.ConstI32(0)), IsNull: isNull);

            case ModelScalarKind.Float32:
                return new EmittedVal(ModelValType.Number, FloatVal: fn.ToF64(fn.WindowLoadF32(win, valOff)), IsNull: isNull);

            case ModelScalarKind.Float64:
                return new EmittedVal(ModelValType.Number, FloatVal: fn.WindowLoadF64(win, valOff), IsNull: isNull);

            case ModelScalarKind.DateTime:
            {
                var raw = fn.WindowLoadI64(win, valOff);
                if (isNull is { } nullFlag)
                {
                    fn.BranchIfTrue(fn.And(fn.Eq(nullFlag, fn.ConstI32(0)), fn.LtS(raw, fn.ConstI64(0))), bailoutLabel.Get());
                }
                else
                {
                    fn.BranchIfTrue(fn.LtS(raw, fn.ConstI64(0)), bailoutLabel.Get());
                }
                var ticks = fn.And(raw, fn.ConstI64(DateTimeTicksMask));
                return new EmittedVal(ModelValType.DateTime, IntVal: ticks, IsNull: isNull);
            }

            case ModelScalarKind.TimeSpan:
                return new EmittedVal(ModelValType.Duration, IntVal: fn.WindowLoadI64(win, valOff), IsNull: isNull);

            default:
                return new EmittedVal(ModelValType.Integer, IntVal: ReadScalarIntFromWindow(fn, win, valOff, m.ScalarKind), IsNull: isNull);
        }
    }

    private static EmittedVal EmitScalarFromObj(
        IrFunctionBuilder fn,
        ValObj objNN,
        int baseOffset,
        ModelMemberDescriptor m,
        LazyLabel bailoutLabel)
    {
        int fieldOff = baseOffset + m.ByteOffset;
        if (m.ScalarKind == ModelScalarKind.String)
        {
            var strObj = fn.ObjLoadObj(objNN, fieldOff);
            return new EmittedVal(ModelValType.String, ObjVal: strObj, IsNull: fn.Eq(strObj, fn.ConstNullObj()));
        }

        ValI32? isNull = null;
        int valOff = fieldOff;
        if (m.IsNullable)
        {
            var hasVal = fn.ObjLoadU8(objNN, fieldOff + m.NullableHasValueOffset);
            isNull = fn.Eq(hasVal, fn.ConstI32(0));
            valOff = fieldOff + m.NullableValueOffset;
        }

        switch (m.ScalarKind)
        {
            case ModelScalarKind.Bool:
                return new EmittedVal(ModelValType.Boolean, BoolVal: fn.Ne(fn.ObjLoadU8(objNN, valOff), fn.ConstI32(0)), IsNull: isNull);

            case ModelScalarKind.Float32:
                return new EmittedVal(ModelValType.Number, FloatVal: fn.ToF64(fn.ObjLoadF32(objNN, valOff)), IsNull: isNull);

            case ModelScalarKind.Float64:
                return new EmittedVal(ModelValType.Number, FloatVal: fn.ObjLoadF64(objNN, valOff), IsNull: isNull);

            case ModelScalarKind.DateTime:
            {
                var raw = fn.ObjLoadI64(objNN, valOff);
                if (isNull is { } nullFlag)
                {
                    fn.BranchIfTrue(fn.And(fn.Eq(nullFlag, fn.ConstI32(0)), fn.LtS(raw, fn.ConstI64(0))), bailoutLabel.Get());
                }
                else
                {
                    fn.BranchIfTrue(fn.LtS(raw, fn.ConstI64(0)), bailoutLabel.Get());
                }
                var ticks = fn.And(raw, fn.ConstI64(DateTimeTicksMask));
                return new EmittedVal(ModelValType.DateTime, IntVal: ticks, IsNull: isNull);
            }

            case ModelScalarKind.TimeSpan:
                return new EmittedVal(ModelValType.Duration, IntVal: fn.ObjLoadI64(objNN, valOff), IsNull: isNull);

            default:
                return new EmittedVal(ModelValType.Integer, IntVal: ReadScalarIntFromObj(fn, objNN, valOff, m.ScalarKind), IsNull: isNull);
        }
    }

    // -------------------------------------------------------------------------
    // Shared Expression Emitter Base (handles all arithmetic, temporal, boolean,
    // null-coalescing, ternary, math, and string IR cleanly for both structs & classes)
    // -------------------------------------------------------------------------

    private abstract class ModelEmitterBase
    {
        protected readonly IrFunctionBuilder _fn;
        protected readonly NativeStringIrHelpers? _strings;
        protected readonly ValWindow? _constObjsWin;
        protected readonly Dictionary<string, int>? _constStringMap;
        protected readonly LazyLabel _bailoutLabel;

        protected ModelEmitterBase(
            IrFunctionBuilder fn,
            NativeStringIrHelpers? strings,
            ValWindow? constObjsWin,
            Dictionary<string, int>? constStringMap,
            LazyLabel bailoutLabel)
        {
            _fn = fn;
            _strings = strings;
            _constObjsWin = constObjsWin;
            _constStringMap = constStringMap;
            _bailoutLabel = bailoutLabel;
        }

        protected void BailoutIf(ValI32 condition) => _fn.BranchIfTrue(condition, _bailoutLabel.Get());

        protected void BailoutIfFalse(ValI32 condition) => _fn.BranchIfFalse(condition, _bailoutLabel.Get());

        protected void BailoutAlways() => _fn.BranchIfTrue(_fn.ConstI32(1), _bailoutLabel.Get());

        protected void RequireNotNull(EmittedVal val)
        {
            if (val.Type == ModelValType.Null)
            {
                BailoutAlways();
            }
            else if (val.IsNull is { } isNull)
            {
                BailoutIf(isNull);
            }
        }

        protected abstract EmittedVal EmitMemberPath(IReadOnlyList<string> path);
        protected abstract ValI32 EmitIsNullPath(IReadOnlyList<string> path);
        protected virtual bool TryResolveSchemaConstantString(MathNode node, out string value)
        {
            value = string.Empty;
            return false;
        }

        public ValF64 EmitAsDoubleCore(MathNode node)
        {
            var v = EmitValueCore(node);
            RequireNotNull(v);
            return v.Type switch
            {
                ModelValType.Number => v.FloatVal!.Value,
                ModelValType.Integer => _fn.ToF64(v.IntVal!.Value),
                ModelValType.Boolean => _fn.ToF64(v.BoolVal!.Value),
                _ => throw new MathEvaluationException($"Cannot convert expression of type '{v.Type}' to double."),
            };
        }

        public ValI32 EmitAsBoolCore(MathNode node)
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
                case UnaryNode { Op: UnaryOp.Not } u:
                    return _fn.Eq(EmitAsBoolCore(u.Operand), _fn.ConstI32(0));

                case BinaryNode b:
                    switch (b.Op)
                    {
                        case BinaryOp.And:
                        {
                            var res = _fn.DeclareLocalI32();
                            _fn.IfElse(
                                EmitAsBoolCore(b.Left),
                                () => _fn.StoreLocal(res, EmitAsBoolCore(b.Right)),
                                () => _fn.StoreLocal(res, _fn.ConstI32(0)));
                            return _fn.LoadLocal(res);
                        }

                        case BinaryOp.Or:
                        {
                            var res = _fn.DeclareLocalI32();
                            _fn.IfElse(
                                EmitAsBoolCore(b.Left),
                                () => _fn.StoreLocal(res, _fn.ConstI32(1)),
                                () => _fn.StoreLocal(res, EmitAsBoolCore(b.Right)));
                            return _fn.LoadLocal(res);
                        }

                        case BinaryOp.Xor:
                            return _fn.Xor(EmitAsBoolCore(b.Left), EmitAsBoolCore(b.Right));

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

                case TernaryNode t:
                {
                    var res = _fn.DeclareLocalI32();
                    _fn.IfElse(
                        EmitAsBoolCore(t.Condition),
                        () => _fn.StoreLocal(res, EmitAsBoolCore(t.WhenTrue)),
                        () => _fn.StoreLocal(res, EmitAsBoolCore(t.WhenFalse)));
                    return _fn.LoadLocal(res);
                }

                case CallNode c:
                {
                    string lower = c.Name.ToLowerInvariant();
                    if (lower == "if" && c.Arguments.Length == 3)
                    {
                        var res = _fn.DeclareLocalI32();
                        _fn.IfElse(
                            EmitAsBoolCore(c.Arguments[0]),
                            () => _fn.StoreLocal(res, EmitAsBoolCore(c.Arguments[1])),
                            () => _fn.StoreLocal(res, EmitAsBoolCore(c.Arguments[2])));
                        return _fn.LoadLocal(res);
                    }

                    if (lower == "isnull" && c.Arguments.Length == 1)
                    {
                        if (TryExtractMemberPath(c.Arguments[0], out var path))
                        {
                            return EmitIsNullPath(path);
                        }
                        var v = EmitValueCore(c.Arguments[0]);
                        return v.Type == ModelValType.Null ? _fn.ConstI32(1) : (v.IsNull ?? _fn.ConstI32(0));
                    }

                    if (lower == "startswith" && c.Arguments.Length == 2)
                        return EmitStringPred(c.Arguments[0], c.Arguments[1], StringPred.StartsWith);
                    if (lower == "endswith" && c.Arguments.Length == 2)
                        return EmitStringPred(c.Arguments[0], c.Arguments[1], StringPred.EndsWith);
                    if (lower == "contains" && c.Arguments.Length == 2)
                        return EmitStringPred(c.Arguments[0], c.Arguments[1], StringPred.Contains);
                    if (lower == "bool" && c.Arguments.Length == 1)
                        return EmitIsTruthy(EmitValueCore(c.Arguments[0]));
                    break;
                }
            }

            return EmitIsTruthy(EmitValueCore(node));
        }

        private ValI32 EmitIsTruthy(EmittedVal v)
        {
            if (v.Type == ModelValType.Null) return _fn.ConstI32(0);

            ValI32 truth = v.Type switch
            {
                ModelValType.Boolean => v.BoolVal!.Value,
                ModelValType.Integer => _fn.Ne(v.IntVal!.Value, _fn.ConstI64(0)),
                ModelValType.Number => _fn.Ne(v.FloatVal!.Value, _fn.ConstF64(0.0)),
                ModelValType.String => EmitStringNonEmpty(v),
                _ => throw new MathEvaluationException($"Value of type '{v.Type}' cannot be evaluated as a boolean."),
            };

            if (v.Type == ModelValType.String)
            {
                return truth; // EmitStringNonEmpty already handles null
            }

            return v.IsNull is { } isNull
                ? _fn.And(_fn.Eq(isNull, _fn.ConstI32(0)), truth)
                : truth;
        }

        private ValI32 EmitStringNonEmpty(EmittedVal v)
        {
            var res = _fn.DeclareLocalI32();
            _fn.StoreLocal(res, _fn.ConstI32(0));
            var str = v.ObjVal!.Value;
            _fn.If(_fn.Ne(str, _fn.ConstNullObj()), () =>
            {
                var sNN = _fn.CheckNotNull(str);
                _fn.StoreLocal(res, _fn.GtS(_fn.ObjLoadI32(sNN, ClrObjectLayout.StringLengthOffset), _fn.ConstI32(0)));
            });
            return _fn.LoadLocal(res);
        }

        public ValObj EmitAsStringObjCore(MathNode node)
        {
            var v = EmitValueCore(node);
            if (v.Type == ModelValType.Null) return _fn.ConstNullObj();
            if (v.Type != ModelValType.String)
            {
                throw new MathEvaluationException($"Cannot evaluate expression of type '{v.Type}' as a string.");
            }
            return v.ObjVal!.Value;
        }

        public EmittedVal EmitValueCore(MathNode node)
        {
            switch (node)
            {
                case NullLiteralNode:
                    return new EmittedVal(ModelValType.Null, IsNull: _fn.ConstI32(1));
                case BooleanLiteralNode b:
                    return new EmittedVal(ModelValType.Boolean, BoolVal: _fn.ConstI32(b.Value ? 1 : 0));
                case IntegerLiteralNode i:
                    return new EmittedVal(ModelValType.Integer, IntVal: _fn.ConstI64(i.Value));
                case NumberLiteralNode n:
                    return new EmittedVal(ModelValType.Number, FloatVal: _fn.ConstF64(n.Value));
                case StringLiteralNode s:
                    return EmitMaterializedString(s.Value);
                case ConstantValueNode c:
                    return EmitConstantValue(c.Value);

                case VariableNode or MemberAccessNode:
                    if (TryExtractMemberPath(node, out var path))
                    {
                        return EmitMemberPath(path);
                    }
                    throw new MathEvaluationException($"Unsupported member access target in '{node}'.");

                case UnaryNode u:
                    return EmitUnary(u);

                case BinaryNode b:
                    return EmitBinary(b);

                case TernaryNode t:
                    return EmitTernary(t.Condition, t.WhenTrue, t.WhenFalse);

                case CallNode c:
                    return EmitCall(c);

                default:
                    throw new MathEvaluationException($"Unsupported AST node '{node.GetType().Name}'.");
            }
        }

        protected EmittedVal EmitConstantValue(CalcValue value) => value.Kind switch
        {
            CalcValueKind.Null => new EmittedVal(ModelValType.Null, IsNull: _fn.ConstI32(1)),
            CalcValueKind.Boolean => new EmittedVal(ModelValType.Boolean, BoolVal: _fn.ConstI32(value.RawBits != 0 ? 1 : 0)),
            CalcValueKind.Integer => new EmittedVal(ModelValType.Integer, IntVal: _fn.ConstI64(value.RawBits)),
            CalcValueKind.Number => new EmittedVal(ModelValType.Number, FloatVal: _fn.ConstF64(BitConverter.Int64BitsToDouble(value.RawBits))),
            CalcValueKind.DateTime => new EmittedVal(ModelValType.DateTime, IntVal: _fn.ConstI64(value.RawBits)),
            CalcValueKind.Duration => new EmittedVal(ModelValType.Duration, IntVal: _fn.ConstI64(value.RawBits)),
            CalcValueKind.String => EmitMaterializedString(value.RawString!),
            _ => throw new MathEvaluationException($"Unsupported constant kind: {value.Kind}."),
        };

        private EmittedVal EmitMaterializedString(string s)
        {
            if (_constObjsWin is { } win && _constStringMap is not null && _constStringMap.TryGetValue(s, out int idx))
            {
                var obj = _fn.WindowLoadObj(win, idx * ClrObjectLayout.ReferenceSize);
                return new EmittedVal(ModelValType.String, ObjVal: obj, IsNull: null);
            }

            throw new MathEvaluationException($"String literal '{s}' was not registered in the constant string table.");
        }

        private EmittedVal EmitUnary(UnaryNode u)
        {
            if (u.Op == UnaryOp.Not)
            {
                return new EmittedVal(ModelValType.Boolean, BoolVal: EmitAsBoolCore(u));
            }

            var v = EmitValueCore(u.Operand);
            RequireNotNull(v);
            switch (v.Type)
            {
                case ModelValType.Number:
                    return new EmittedVal(ModelValType.Number, FloatVal: _fn.Neg(v.FloatVal!.Value));
                case ModelValType.Integer:
                    BailoutIf(_fn.Eq(v.IntVal!.Value, _fn.ConstI64(long.MinValue)));
                    return new EmittedVal(ModelValType.Integer, IntVal: _fn.Neg(v.IntVal!.Value));
                case ModelValType.Duration:
                    BailoutIf(_fn.Eq(v.IntVal!.Value, _fn.ConstI64(long.MinValue)));
                    return new EmittedVal(ModelValType.Duration, IntVal: _fn.Neg(v.IntVal!.Value));
                default:
                    throw new MathEvaluationException($"Unary '-' is not supported for '{v.Type}'.");
            }
        }

        private EmittedVal EmitBinary(BinaryNode b)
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
                    return new EmittedVal(ModelValType.Boolean, BoolVal: EmitAsBoolCore(b));

                case BinaryOp.NullCoalesce:
                    return EmitNullCoalesce(b.Left, b.Right);

                case BinaryOp.Add:
                    return EmitAdd(EmitValueCore(b.Left), EmitValueCore(b.Right));

                case BinaryOp.Subtract:
                    return EmitSubtract(EmitValueCore(b.Left), EmitValueCore(b.Right));

                case BinaryOp.Multiply:
                    return EmitMultiply(EmitValueCore(b.Left), EmitValueCore(b.Right));

                case BinaryOp.Divide:
                    return EmitDivide(EmitValueCore(b.Left), EmitValueCore(b.Right));

                case BinaryOp.Modulo:
                    return EmitModulo(EmitValueCore(b.Left), EmitValueCore(b.Right));

                case BinaryOp.Power:
                    return new EmittedVal(ModelValType.Number, FloatVal: _fn.Pow(EmitAsDoubleCore(b.Left), EmitAsDoubleCore(b.Right)));

                default:
                    throw new MathEvaluationException($"Unsupported binary operator: {b.Op}.");
            }
        }

        private EmittedVal EmitAdd(EmittedVal l, EmittedVal r)
        {
            RequireNotNull(l);
            RequireNotNull(r);

            if (l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
            {
                var sum = _fn.Add(l.IntVal!.Value, r.IntVal!.Value);
                var ovf = _fn.LtS(_fn.And(_fn.Xor(l.IntVal.Value, sum), _fn.Xor(r.IntVal.Value, sum)), _fn.ConstI64(0));
                BailoutIf(ovf);
                return new EmittedVal(ModelValType.Integer, IntVal: sum);
            }

            if (l.Type is ModelValType.Integer or ModelValType.Number && r.Type is ModelValType.Integer or ModelValType.Number)
            {
                var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
                var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Add(fl, fr));
            }

            if ((l.Type == ModelValType.DateTime && r.Type == ModelValType.Duration)
                || (l.Type == ModelValType.Duration && r.Type == ModelValType.DateTime))
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                var sum = _fn.Add(a, b);
                BailoutIf(_fn.LtS(_fn.And(_fn.Xor(a, sum), _fn.Xor(b, sum)), _fn.ConstI64(0)));
                BailoutIf(_fn.LtS(sum, _fn.ConstI64(0)));
                BailoutIf(_fn.GtS(sum, _fn.ConstI64(MaxDateTimeTicks)));
                return new EmittedVal(ModelValType.DateTime, IntVal: sum);
            }

            if (l.Type == ModelValType.Duration && r.Type == ModelValType.Duration)
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                var sum = _fn.Add(a, b);
                BailoutIf(_fn.LtS(_fn.And(_fn.Xor(a, sum), _fn.Xor(b, sum)), _fn.ConstI64(0)));
                return new EmittedVal(ModelValType.Duration, IntVal: sum);
            }

            throw new MathEvaluationException($"Cannot add '{l.Type}' and '{r.Type}'.");
        }

        private EmittedVal EmitSubtract(EmittedVal l, EmittedVal r)
        {
            RequireNotNull(l);
            RequireNotNull(r);

            if (l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
            {
                var diff = _fn.Sub(l.IntVal!.Value, r.IntVal!.Value);
                var ovf = _fn.LtS(_fn.And(_fn.Xor(l.IntVal.Value, r.IntVal.Value), _fn.Xor(l.IntVal.Value, diff)), _fn.ConstI64(0));
                BailoutIf(ovf);
                return new EmittedVal(ModelValType.Integer, IntVal: diff);
            }

            if (l.Type is ModelValType.Integer or ModelValType.Number && r.Type is ModelValType.Integer or ModelValType.Number)
            {
                var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
                var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Sub(fl, fr));
            }

            if (l.Type == ModelValType.DateTime && r.Type == ModelValType.Duration)
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                var diff = _fn.Sub(a, b);
                BailoutIf(_fn.LtS(_fn.And(_fn.Xor(a, b), _fn.Xor(a, diff)), _fn.ConstI64(0)));
                BailoutIf(_fn.LtS(diff, _fn.ConstI64(0)));
                BailoutIf(_fn.GtS(diff, _fn.ConstI64(MaxDateTimeTicks)));
                return new EmittedVal(ModelValType.DateTime, IntVal: diff);
            }

            if (l.Type == ModelValType.DateTime && r.Type == ModelValType.DateTime)
            {
                return new EmittedVal(ModelValType.Duration, IntVal: _fn.Sub(l.IntVal!.Value, r.IntVal!.Value));
            }

            if (l.Type == ModelValType.Duration && r.Type == ModelValType.Duration)
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                var diff = _fn.Sub(a, b);
                BailoutIf(_fn.LtS(_fn.And(_fn.Xor(a, b), _fn.Xor(a, diff)), _fn.ConstI64(0)));
                return new EmittedVal(ModelValType.Duration, IntVal: diff);
            }

            throw new MathEvaluationException($"Cannot subtract '{r.Type}' from '{l.Type}'.");
        }

        private EmittedVal EmitMultiply(EmittedVal l, EmittedVal r)
        {
            RequireNotNull(l);
            RequireNotNull(r);

            if (l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                var aFits32 = _fn.Eq(_fn.ToI64(_fn.ToI32(a)), a);
                var bFits32 = _fn.Eq(_fn.ToI64(_fn.ToI32(b)), b);
                BailoutIfFalse(_fn.And(aFits32, bFits32));
                return new EmittedVal(ModelValType.Integer, IntVal: _fn.Mul(a, b));
            }

            if (l.Type is ModelValType.Integer or ModelValType.Number && r.Type is ModelValType.Integer or ModelValType.Number)
            {
                var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
                var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Mul(fl, fr));
            }

            throw new MathEvaluationException($"Cannot multiply '{l.Type}' and '{r.Type}'.");
        }

        private EmittedVal EmitDivide(EmittedVal l, EmittedVal r)
        {
            RequireNotNull(l);
            RequireNotNull(r);

            if (l.Type == ModelValType.Duration && r.Type == ModelValType.Duration)
            {
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Div(_fn.ToF64(l.IntVal!.Value), _fn.ToF64(r.IntVal!.Value)));
            }

            var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
            var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
            return new EmittedVal(ModelValType.Number, FloatVal: _fn.Div(fl, fr));
        }

        private EmittedVal EmitModulo(EmittedVal l, EmittedVal r)
        {
            RequireNotNull(l);
            RequireNotNull(r);

            if (l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
            {
                var a = l.IntVal!.Value;
                var b = r.IntVal!.Value;
                BailoutIf(_fn.Eq(b, _fn.ConstI64(0)));
                BailoutIf(_fn.And(_fn.Eq(a, _fn.ConstI64(long.MinValue)), _fn.Eq(b, _fn.ConstI64(-1))));
                return new EmittedVal(ModelValType.Integer, IntVal: _fn.RemS(a, b));
            }

            var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
            var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
            BailoutIf(_fn.Eq(fr, _fn.ConstF64(0.0)));
            var q = _fn.Div(fl, fr);
            var trunc = _fn.Select(_fn.Ge(q, _fn.ConstF64(0.0)), _fn.Floor(q), _fn.Ceil(q));
            return new EmittedVal(ModelValType.Number, FloatVal: _fn.Sub(fl, _fn.Mul(trunc, fr)));
        }

        private EmittedVal EmitNullCoalesce(MathNode leftNode, MathNode rightNode)
        {
            var l = EmitValueCore(leftNode);
            if (l.Type == ModelValType.Null)
            {
                return EmitValueCore(rightNode);
            }

            if (l.IsNull is null)
            {
                return l;
            }

            // Fast branchless path when RHS is a constant literal of matching scalar/temporal type (e.g. expiresAt ?? date('2099-01-01'))!
            if (rightNode is ConstantValueNode or IntegerLiteralNode or NumberLiteralNode or BooleanLiteralNode)
            {
                var r = EmitValueCore(rightNode);
                if (l.Type == r.Type)
                {
                    return l.Type switch
                    {
                        ModelValType.Boolean => new EmittedVal(ModelValType.Boolean, BoolVal: _fn.Select(l.IsNull.Value, r.BoolVal!.Value, l.BoolVal!.Value)),
                        ModelValType.Number => new EmittedVal(ModelValType.Number, FloatVal: _fn.Select(l.IsNull.Value, r.FloatVal!.Value, l.FloatVal!.Value)),
                        ModelValType.Integer or ModelValType.DateTime or ModelValType.Duration
                            => new EmittedVal(l.Type, IntVal: _fn.Select(l.IsNull.Value, r.IntVal!.Value, l.IntVal!.Value)),
                        _ => EmitBranchCoalesce(l, rightNode),
                    };
                }
            }

            return EmitBranchCoalesce(l, rightNode);
        }

        private EmittedVal EmitBranchCoalesce(EmittedVal l, MathNode rightNode)
        {
            // Evaluate lazily on null branch.
            ModelValType targetType = l.Type;
            bool rhsNullable = false;
            EmittedVal rVal = default;

            // Peek via short-circuit branch into typed local.
            var resNull = _fn.DeclareLocalI32();
            var resBool = _fn.DeclareLocalI32();
            var resInt = _fn.DeclareLocalI64();
            var resF64 = _fn.DeclareLocalF64();
            LocalObj? resObj = l.Type == ModelValType.String ? _fn.DeclareLocalObj() : null;

            _fn.IfElse(
                l.IsNull!.Value,
                () =>
                {
                    rVal = EmitValueCore(rightNode);
                    rhsNullable = rVal.IsNull is not null || rVal.Type == ModelValType.Null;
                    if (l.Type == ModelValType.Integer && rVal.Type == ModelValType.Number)
                    {
                        targetType = ModelValType.Number;
                    }
                    else if (l.Type == ModelValType.Number && rVal.Type == ModelValType.Integer)
                    {
                        targetType = ModelValType.Number;
                    }

                    _fn.StoreLocal(resNull, rVal.Type == ModelValType.Null ? _fn.ConstI32(1) : (rVal.IsNull ?? _fn.ConstI32(0)));
                    StoreToLocals(rVal, targetType, resBool, resInt, resF64, resObj);
                },
                () =>
                {
                    _fn.StoreLocal(resNull, _fn.ConstI32(0));
                    StoreToLocals(l, targetType, resBool, resInt, resF64, resObj);
                });

            return LoadFromLocals(targetType, rhsNullable ? _fn.LoadLocal(resNull) : null, resBool, resInt, resF64, resObj);
        }

        private EmittedVal EmitTernary(MathNode condNode, MathNode whenTrue, MathNode whenFalse)
        {
            var cond = EmitAsBoolCore(condNode);
            var resNull = _fn.DeclareLocalI32();
            var resBool = _fn.DeclareLocalI32();
            var resInt = _fn.DeclareLocalI64();
            var resF64 = _fn.DeclareLocalF64();
            LocalObj? resObj = null;

            // Pre-check if either branch can be String to declare resObj before branches.
            bool maybeString = MayBeStringNode(whenTrue) || MayBeStringNode(whenFalse);
            if (maybeString)
            {
                resObj = _fn.DeclareLocalObj();
            }

            ModelValType typeT = default, typeF = default;
            bool nullT = false, nullF = false;

            // We need to know unified type if one is Int and one is Number, so handle Int->F64 promotion cleanly:
            var trueIntTmp = _fn.DeclareLocalI64();
            var falseIntTmp = _fn.DeclareLocalI64();

            _fn.IfElse(
                cond,
                () =>
                {
                    var t = EmitValueCore(whenTrue);
                    typeT = t.Type;
                    nullT = t.IsNull is not null || t.Type == ModelValType.Null;
                    _fn.StoreLocal(resNull, t.Type == ModelValType.Null ? _fn.ConstI32(1) : (t.IsNull ?? _fn.ConstI32(0)));
                    if (t.Type == ModelValType.Integer) _fn.StoreLocal(trueIntTmp, t.IntVal!.Value);
                    StoreToLocals(t, t.Type, resBool, resInt, resF64, resObj);
                },
                () =>
                {
                    var f = EmitValueCore(whenFalse);
                    typeF = f.Type;
                    nullF = f.IsNull is not null || f.Type == ModelValType.Null;
                    _fn.StoreLocal(resNull, f.Type == ModelValType.Null ? _fn.ConstI32(1) : (f.IsNull ?? _fn.ConstI32(0)));
                    if (f.Type == ModelValType.Integer) _fn.StoreLocal(falseIntTmp, f.IntVal!.Value);
                    StoreToLocals(f, f.Type, resBool, resInt, resF64, resObj);
                });

            if (typeT == ModelValType.Integer && typeF == ModelValType.Number)
            {
                var mergedF = _fn.Select(cond, _fn.ToF64(_fn.LoadLocal(trueIntTmp)), _fn.LoadLocal(resF64));
                return new EmittedVal(ModelValType.Number, FloatVal: mergedF, IsNull: (nullT || nullF) ? _fn.LoadLocal(resNull) : null);
            }

            if (typeT == ModelValType.Number && typeF == ModelValType.Integer)
            {
                var mergedF = _fn.Select(cond, _fn.LoadLocal(resF64), _fn.ToF64(_fn.LoadLocal(falseIntTmp)));
                return new EmittedVal(ModelValType.Number, FloatVal: mergedF, IsNull: (nullT || nullF) ? _fn.LoadLocal(resNull) : null);
            }

            ModelValType unified = typeT == ModelValType.Null ? typeF : typeT;
            bool isNullable = nullT || nullF;
            return LoadFromLocals(unified, isNullable ? _fn.LoadLocal(resNull) : null, resBool, resInt, resF64, resObj);
        }

        private static bool MayBeStringNode(MathNode node) => node switch
        {
            StringLiteralNode => true,
            ConstantValueNode c => c.Value.Kind == CalcValueKind.String,
            VariableNode or MemberAccessNode or TernaryNode or BinaryNode { Op: BinaryOp.NullCoalesce } => true,
            CallNode c when c.Name.Equals("if", StringComparison.OrdinalIgnoreCase)
                || c.Name.Equals("coalesce", StringComparison.OrdinalIgnoreCase) => true,
            _ => false,
        };

        private void StoreToLocals(
            EmittedVal v,
            ModelValType targetType,
            LocalI32 resBool,
            LocalI64 resInt,
            LocalF64 resF64,
            LocalObj? resObj)
        {
            if (v.Type == ModelValType.Null)
            {
                if (resObj is { } ro) _fn.StoreLocal(ro, _fn.ConstNullObj());
                return;
            }

            switch (targetType)
            {
                case ModelValType.Boolean:
                    _fn.StoreLocal(resBool, v.BoolVal!.Value);
                    break;
                case ModelValType.Number:
                    _fn.StoreLocal(resF64, v.Type == ModelValType.Number ? v.FloatVal!.Value : _fn.ToF64(v.IntVal!.Value));
                    break;
                case ModelValType.String:
                    _fn.StoreLocal(resObj!.Value, v.ObjVal!.Value);
                    break;
                case ModelValType.Integer:
                case ModelValType.DateTime:
                case ModelValType.Duration:
                    _fn.StoreLocal(resInt, v.IntVal!.Value);
                    break;
            }
        }

        private EmittedVal LoadFromLocals(
            ModelValType type,
            ValI32? isNull,
            LocalI32 resBool,
            LocalI64 resInt,
            LocalF64 resF64,
            LocalObj? resObj) => type switch
            {
                ModelValType.Null => new EmittedVal(ModelValType.Null, IsNull: _fn.ConstI32(1)),
                ModelValType.Boolean => new EmittedVal(ModelValType.Boolean, BoolVal: _fn.LoadLocal(resBool), IsNull: isNull),
                ModelValType.Number => new EmittedVal(ModelValType.Number, FloatVal: _fn.LoadLocal(resF64), IsNull: isNull),
                ModelValType.String => new EmittedVal(ModelValType.String, ObjVal: _fn.LoadLocal(resObj!.Value), IsNull: isNull ?? _fn.Eq(_fn.LoadLocal(resObj.Value), _fn.ConstNullObj())),
                _ => new EmittedVal(type, IntVal: _fn.LoadLocal(resInt), IsNull: isNull),
            };

        private ValI32 EmitEquality(MathNode leftNode, MathNode rightNode, bool negate)
        {
            // Fast path: memberPath == null / != null (works for scalars, nullable structs, strings, AND nested objects!).
            if (rightNode is NullLiteralNode && TryExtractMemberPath(leftNode, out var lPath))
            {
                var isNull = EmitIsNullPath(lPath);
                return negate ? _fn.Eq(isNull, _fn.ConstI32(0)) : isNull;
            }

            if (leftNode is NullLiteralNode && TryExtractMemberPath(rightNode, out var rPath))
            {
                var isNull = EmitIsNullPath(rPath);
                return negate ? _fn.Eq(isNull, _fn.ConstI32(0)) : isNull;
            }

            var (lInner, lCase) = UnwrapCaseFold(leftNode);
            var (rInner, rCase) = UnwrapCaseFold(rightNode);

            ValI32 eq;
            if (_strings is not null && TryGetStaticString(rInner, out string litR) && !TryGetStaticString(lInner, out _))
            {
                eq = EmitEqualsStringLiteral(lInner, lCase, litR);
            }
            else if (_strings is not null && TryGetStaticString(lInner, out string litL) && !TryGetStaticString(rInner, out _))
            {
                eq = EmitEqualsStringLiteral(rInner, rCase, litL);
            }
            else if (_strings is not null && (lCase != AsciiCaseMode.None || rCase != AsciiCaseMode.None))
            {
                var lv = EmitValueCore(lInner);
                var rv = EmitValueCore(rInner);
                if (lCase != AsciiCaseMode.None) RequireNotNull(lv);
                if (rCase != AsciiCaseMode.None) RequireNotNull(rv);
                var res = _fn.DeclareLocalI32();
                _fn.StoreLocal(res, _fn.ConstI32(0));
                var bothNonNull = _fn.And(
                    lv.IsNull is { } ln ? _fn.Eq(ln, _fn.ConstI32(0)) : _fn.ConstI32(1),
                    rv.IsNull is { } rn ? _fn.Eq(rn, _fn.ConstI32(0)) : _fn.ConstI32(1));
                _fn.If(bothNonNull, () =>
                {
                    _fn.StoreLocal(res, _strings.EmitEqualsStringsAsciiCase(_fn, _fn.CheckNotNull(lv.ObjVal!.Value), lCase, _fn.CheckNotNull(rv.ObjVal!.Value), rCase, _bailoutLabel.Get()));
                });
                eq = _fn.LoadLocal(res);
            }
            else
            {
                var lv = EmitValueCore(leftNode);
                var rv = EmitValueCore(rightNode);
                eq = EmitGeneralEquals(lv, rv);
            }

            return negate ? _fn.Eq(eq, _fn.ConstI32(0)) : eq;
        }

        private ValI32 EmitEqualsStringLiteral(MathNode exprNode, AsciiCaseMode caseMode, string literal)
        {
            if (TryGetStaticString(exprNode, out string litExpr) || TryResolveSchemaConstantString(exprNode, out litExpr))
            {
                string folded = caseMode switch
                {
                    AsciiCaseMode.ToLower => litExpr.ToLowerInvariant(),
                    AsciiCaseMode.ToUpper => litExpr.ToUpperInvariant(),
                    _ => litExpr,
                };
                return _fn.ConstI32(string.Equals(folded, literal, StringComparison.Ordinal) ? 1 : 0);
            }

            if (exprNode is BinaryNode { Op: BinaryOp.NullCoalesce } nc)
            {
                var lv = EmitValueCore(nc.Left);
                if (lv.Type == ModelValType.Null)
                {
                    return EmitEqualsStringLiteral(nc.Right, caseMode, literal);
                }

                if (lv.IsNull is null)
                {
                    return _strings!.EmitEqualsLiteral(
                        _fn,
                        _fn.CheckNotNull(lv.ObjVal!.Value),
                        literal,
                        caseMode,
                        caseMode != AsciiCaseMode.None ? _bailoutLabel.Get() : null);
                }

                var ncRes = _fn.DeclareLocalI32();
                _fn.IfElse(
                    lv.IsNull.Value,
                    () => _fn.StoreLocal(ncRes, EmitEqualsStringLiteral(nc.Right, caseMode, literal)),
                    () => _fn.StoreLocal(
                        ncRes,
                        _strings!.EmitEqualsLiteral(
                            _fn,
                            _fn.CheckNotNull(lv.ObjVal!.Value),
                            literal,
                            caseMode,
                            caseMode != AsciiCaseMode.None ? _bailoutLabel.Get() : null)));
                return _fn.LoadLocal(ncRes);
            }

            if (exprNode is TernaryNode tn)
            {
                var tnRes = _fn.DeclareLocalI32();
                _fn.IfElse(
                    EmitAsBoolCore(tn.Condition),
                    () => _fn.StoreLocal(tnRes, EmitEqualsStringLiteral(tn.WhenTrue, caseMode, literal)),
                    () => _fn.StoreLocal(tnRes, EmitEqualsStringLiteral(tn.WhenFalse, caseMode, literal)));
                return _fn.LoadLocal(tnRes);
            }

            var v = EmitValueCore(exprNode);
            if (caseMode != AsciiCaseMode.None)
            {
                RequireNotNull(v);
                return _strings!.EmitEqualsLiteral(_fn, _fn.CheckNotNull(v.ObjVal!.Value), literal, caseMode, _bailoutLabel.Get());
            }

            if (v.IsNull is null)
            {
                return _strings!.EmitEqualsLiteral(_fn, _fn.CheckNotNull(v.ObjVal!.Value), literal, AsciiCaseMode.None, null);
            }

            var res = _fn.DeclareLocalI32();
            _fn.StoreLocal(res, _fn.ConstI32(0));
            _fn.If(_fn.Eq(v.IsNull.Value, _fn.ConstI32(0)), () =>
            {
                _fn.StoreLocal(res, _strings!.EmitEqualsLiteral(_fn, _fn.CheckNotNull(v.ObjVal!.Value), literal, AsciiCaseMode.None, null));
            });
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitGeneralEquals(EmittedVal l, EmittedVal r)
        {
            if (l.Type == ModelValType.Null && r.Type == ModelValType.Null) return _fn.ConstI32(1);
            if (l.Type == ModelValType.Null) return r.IsNull ?? _fn.ConstI32(0);
            if (r.Type == ModelValType.Null) return l.IsNull ?? _fn.ConstI32(0);

            if (l.IsNull is null && r.IsNull is null)
            {
                return EmitNonNullEquals(l, r);
            }

            var ln = l.IsNull ?? _fn.ConstI32(0);
            var rn = r.IsNull ?? _fn.ConstI32(0);
            var res = _fn.DeclareLocalI32();
            var lblDone = _fn.DefineLabel();
            var lblNotBothNull = _fn.DefineLabel();

            _fn.BranchIfFalse(_fn.And(ln, rn), lblNotBothNull);
            _fn.StoreLocal(res, _fn.ConstI32(1));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblNotBothNull);
            var lblBothNonNull = _fn.DefineLabel();
            _fn.BranchIfFalse(_fn.Or(ln, rn), lblBothNonNull);
            _fn.StoreLocal(res, _fn.ConstI32(0));
            _fn.Jump(lblDone);

            _fn.MarkLabel(lblBothNonNull);
            _fn.StoreLocal(res, EmitNonNullEquals(l, r));
            _fn.MarkLabel(lblDone);
            return _fn.LoadLocal(res);
        }

        private ValI32 EmitNonNullEquals(EmittedVal l, EmittedVal r)
        {
            if (l.Type == ModelValType.Boolean && r.Type == ModelValType.Boolean)
                return _fn.Eq(l.BoolVal!.Value, r.BoolVal!.Value);
            if (l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
                return _fn.Eq(l.IntVal!.Value, r.IntVal!.Value);
            if (l.Type == ModelValType.DateTime && r.Type == ModelValType.DateTime)
                return _fn.Eq(l.IntVal!.Value, r.IntVal!.Value);
            if (l.Type == ModelValType.Duration && r.Type == ModelValType.Duration)
                return _fn.Eq(l.IntVal!.Value, r.IntVal!.Value);
            if (l.Type is ModelValType.Integer or ModelValType.Number && r.Type is ModelValType.Integer or ModelValType.Number)
            {
                var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
                var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
                return _fn.Eq(fl, fr);
            }
            if (l.Type == ModelValType.String && r.Type == ModelValType.String && _strings is not null)
            {
                return _strings.EmitEqualsStrings(_fn, _fn.CheckNotNull(l.ObjVal!.Value), _fn.CheckNotNull(r.ObjVal!.Value));
            }

            return _fn.ConstI32(0);
        }

        private ValI32 EmitRelational(BinaryOp op, MathNode leftNode, MathNode rightNode)
        {
            var l = EmitValueCore(leftNode);
            var r = EmitValueCore(rightNode);
            RequireNotNull(l);
            RequireNotNull(r);

            if ((l.Type == ModelValType.Integer && r.Type == ModelValType.Integer)
                || (l.Type == ModelValType.DateTime && r.Type == ModelValType.DateTime)
                || (l.Type == ModelValType.Duration && r.Type == ModelValType.Duration))
            {
                return op switch
                {
                    BinaryOp.Less => _fn.LtS(l.IntVal!.Value, r.IntVal!.Value),
                    BinaryOp.LessOrEqual => _fn.LeS(l.IntVal!.Value, r.IntVal!.Value),
                    BinaryOp.Greater => _fn.GtS(l.IntVal!.Value, r.IntVal!.Value),
                    BinaryOp.GreaterOrEqual => _fn.GeS(l.IntVal!.Value, r.IntVal!.Value),
                    _ => throw new MathEvaluationException($"Unexpected relational op: {op}."),
                };
            }

            if (l.Type is ModelValType.Integer or ModelValType.Number && r.Type is ModelValType.Integer or ModelValType.Number)
            {
                var fl = l.Type == ModelValType.Number ? l.FloatVal!.Value : _fn.ToF64(l.IntVal!.Value);
                var fr = r.Type == ModelValType.Number ? r.FloatVal!.Value : _fn.ToF64(r.IntVal!.Value);
                return op switch
                {
                    BinaryOp.Less => _fn.Lt(fl, fr),
                    BinaryOp.LessOrEqual => _fn.Le(fl, fr),
                    BinaryOp.Greater => _fn.Gt(fl, fr),
                    BinaryOp.GreaterOrEqual => _fn.Ge(fl, fr),
                    _ => throw new MathEvaluationException($"Unexpected relational op: {op}."),
                };
            }

            if (l.Type == ModelValType.String && r.Type == ModelValType.String && _strings is not null)
            {
                var cmp = _strings.EmitCompareOrdinal(_fn, _fn.CheckNotNull(l.ObjVal!.Value), _fn.CheckNotNull(r.ObjVal!.Value));
                return op switch
                {
                    BinaryOp.Less => _fn.LtS(cmp, _fn.ConstI32(0)),
                    BinaryOp.LessOrEqual => _fn.LeS(cmp, _fn.ConstI32(0)),
                    BinaryOp.Greater => _fn.GtS(cmp, _fn.ConstI32(0)),
                    BinaryOp.GreaterOrEqual => _fn.GeS(cmp, _fn.ConstI32(0)),
                    _ => throw new MathEvaluationException($"Unexpected relational op: {op}."),
                };
            }

            throw new MathEvaluationException($"Cannot compare '{l.Type}' and '{r.Type}' with '{op}'.");
        }

        private enum StringPred : byte { StartsWith, EndsWith, Contains }

        private ValI32 EmitStringPred(MathNode hayNode, MathNode needleNode, StringPred kind)
        {
            if (_strings is null)
            {
                throw new MathEvaluationException("String predicates require a class model schema.");
            }

            var (hayInner, caseMode) = UnwrapCaseFold(hayNode);
            if (TryResolveSchemaConstantString(hayInner, out string constHay)
                && (TryGetStaticString(needleNode, out string constNeedle) || TryResolveSchemaConstantString(needleNode, out constNeedle)))
            {
                string foldedHay = caseMode switch
                {
                    AsciiCaseMode.ToLower => constHay.ToLowerInvariant(),
                    AsciiCaseMode.ToUpper => constHay.ToUpperInvariant(),
                    _ => constHay,
                };
                bool matched = kind switch
                {
                    StringPred.StartsWith => foldedHay.StartsWith(constNeedle, StringComparison.Ordinal),
                    StringPred.EndsWith => foldedHay.EndsWith(constNeedle, StringComparison.Ordinal),
                    _ => foldedHay.Contains(constNeedle, StringComparison.Ordinal),
                };
                return _fn.ConstI32(matched ? 1 : 0);
            }

            var hv = EmitValueCore(hayInner);
            RequireNotNull(hv);
            var hNN = _fn.CheckNotNull(hv.ObjVal!.Value);
            IrLabel? caseBail = caseMode != AsciiCaseMode.None ? _bailoutLabel.Get() : null;

            if (TryGetStaticString(needleNode, out string lit) || TryResolveSchemaConstantString(needleNode, out lit))
            {
                return kind switch
                {
                    StringPred.StartsWith => _strings.EmitStartsWithLiteral(_fn, hNN, lit, caseMode, caseBail),
                    StringPred.EndsWith => _strings.EmitEndsWithLiteral(_fn, hNN, lit, caseMode, caseBail),
                    _ => _fn.GeS(_strings.EmitIndexOfLiteral(_fn, hNN, lit, caseMode, caseBail), _fn.ConstI32(0)),
                };
            }

            var nv = EmitValueCore(needleNode);
            RequireNotNull(nv);
            var nNN = _fn.CheckNotNull(nv.ObjVal!.Value);
            return kind switch
            {
                StringPred.StartsWith => _strings.EmitStartsWithStrings(_fn, hNN, nNN, caseMode, caseBail),
                StringPred.EndsWith => _strings.EmitEndsWithStrings(_fn, hNN, nNN, caseMode, caseBail),
                _ => _fn.GeS(_strings.EmitIndexOfStrings(_fn, hNN, nNN, caseMode, caseBail), _fn.ConstI32(0)),
            };
        }

        private ValI32 EmitIn(MathNode needleNode, MathNode hayNode)
            => EmitStringPred(hayNode, needleNode, StringPred.Contains);

        private EmittedVal EmitCall(CallNode c)
        {
            string lower = c.Name.ToLowerInvariant();
            int arity = c.Arguments.Length;

            if (lower == "if" && arity == 3)
            {
                return EmitTernary(c.Arguments[0], c.Arguments[1], c.Arguments[2]);
            }

            if (lower == "coalesce" && arity >= 1)
            {
                return EmitCoalesceChain(c.Arguments, 0);
            }

            if (lower is "isnull" or "bool" or "startswith" or "endswith" or "contains")
            {
                return new EmittedVal(ModelValType.Boolean, BoolVal: EmitAsBoolCore(c));
            }

            if (lower is "length" or "len" && arity == 1)
            {
                var (inner, _) = UnwrapCaseFold(c.Arguments[0]);
                var sv = EmitValueCore(inner);
                RequireNotNull(sv);
                var sNN = _fn.CheckNotNull(sv.ObjVal!.Value);
                return new EmittedVal(ModelValType.Integer, IntVal: _fn.ToI64(_fn.ObjLoadI32(sNN, ClrObjectLayout.StringLengthOffset)));
            }

            if (lower == "indexof" && arity == 2)
            {
                var (hayInner, caseMode) = UnwrapCaseFold(c.Arguments[0]);
                var hv = EmitValueCore(hayInner);
                RequireNotNull(hv);
                var hNN = _fn.CheckNotNull(hv.ObjVal!.Value);
                IrLabel? caseBail = caseMode != AsciiCaseMode.None ? _bailoutLabel.Get() : null;
                ValI32 idx = TryGetStaticString(c.Arguments[1], out string lit)
                    ? _strings!.EmitIndexOfLiteral(_fn, hNN, lit, caseMode, caseBail)
                    : _strings!.EmitIndexOfStrings(_fn, hNN, _fn.CheckNotNull(RequireAndUnwrapString(c.Arguments[1])), caseMode, caseBail);
                return new EmittedVal(ModelValType.Integer, IntVal: _fn.ToI64(idx));
            }

            if (lower == "int" && arity == 1)
            {
                var v = EmitValueCore(c.Arguments[0]);
                RequireNotNull(v);
                return v.Type switch
                {
                    ModelValType.Integer => v,
                    ModelValType.Boolean => new EmittedVal(ModelValType.Integer, IntVal: _fn.ToI64(v.BoolVal!.Value)),
                    ModelValType.Number => EmitCheckedDoubleToInt(v.FloatVal!.Value),
                    _ => throw new MathEvaluationException($"Cannot convert '{v.Type}' to int."),
                };
            }

            if (lower == "double" && arity == 1)
            {
                return new EmittedVal(ModelValType.Number, FloatVal: EmitAsDoubleCore(c.Arguments[0]));
            }

            if (lower == "abs" && arity == 1)
            {
                var v = EmitValueCore(c.Arguments[0]);
                RequireNotNull(v);
                if (v.Type == ModelValType.Integer)
                {
                    BailoutIf(_fn.Eq(v.IntVal!.Value, _fn.ConstI64(long.MinValue)));
                    var neg = _fn.Neg(v.IntVal.Value);
                    return new EmittedVal(ModelValType.Integer, IntVal: _fn.Select(_fn.LtS(v.IntVal.Value, _fn.ConstI64(0)), neg, v.IntVal.Value));
                }
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Abs(v.FloatVal!.Value));
            }

            if (arity == 1 && lower is "totaldays" or "totalhours" or "totalminutes" or "totalseconds" or "totalmilliseconds")
            {
                var v = EmitValueCore(c.Arguments[0]);
                RequireNotNull(v);
                double divisor = lower switch
                {
                    "totaldays" => TimeSpan.TicksPerDay,
                    "totalhours" => TimeSpan.TicksPerHour,
                    "totalminutes" => TimeSpan.TicksPerMinute,
                    "totalseconds" => TimeSpan.TicksPerSecond,
                    _ => TimeSpan.TicksPerMillisecond,
                };
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Div(_fn.ToF64(v.IntVal!.Value), _fn.ConstF64(divisor)));
            }

            if (arity == 1 && lower is "hour" or "minute" or "second" or "millisecond" or "dayofweek")
            {
                var v = EmitValueCore(c.Arguments[0]);
                RequireNotNull(v);
                var ticks = v.IntVal!.Value;
                ValI64 part = lower switch
                {
                    "hour" => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerHour)), _fn.ConstI64(24)),
                    "minute" => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerMinute)), _fn.ConstI64(60)),
                    "second" => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerSecond)), _fn.ConstI64(60)),
                    "millisecond" => _fn.RemS(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerMillisecond)), _fn.ConstI64(1000)),
                    _ => _fn.RemS(_fn.Add(_fn.DivS(ticks, _fn.ConstI64(TimeSpan.TicksPerDay)), _fn.ConstI64(1)), _fn.ConstI64(7)),
                };
                return new EmittedVal(ModelValType.Integer, IntVal: part);
            }

            if (arity == 1 && lower is "sqrt" or "floor" or "ceil" or "ceiling" or "trunc" or "truncate" or "round"
                or "sin" or "cos" or "tan" or "asin" or "acos" or "atan" or "sinh" or "cosh" or "tanh"
                or "exp" or "ln" or "log" or "log10" or "log2")
            {
                var d = EmitAsDoubleCore(c.Arguments[0]);
                ValF64 res = lower switch
                {
                    "sqrt" => _fn.Sqrt(d),
                    "floor" => _fn.Floor(d),
                    "ceil" or "ceiling" => _fn.Ceil(d),
                    "trunc" or "truncate" => _fn.Select(_fn.Ge(d, _fn.ConstF64(0.0)), _fn.Floor(d), _fn.Ceil(d)),
                    "round" => EmitRoundToEven(d),
                    "sin" => _fn.Sin(d),
                    "cos" => _fn.Cos(d),
                    "tan" => _fn.Tan(d),
                    "asin" => _fn.Asin(d),
                    "acos" => _fn.Acos(d),
                    "atan" => _fn.Atan(d),
                    "sinh" => _fn.Sinh(d),
                    "cosh" => _fn.Cosh(d),
                    "tanh" => _fn.Tanh(d),
                    "exp" => _fn.Exp(d),
                    "ln" or "log" => _fn.Log(d),
                    "log10" => _fn.Log10(d),
                    _ => _fn.Log2(d),
                };
                return new EmittedVal(ModelValType.Number, FloatVal: res);
            }

            if (arity == 2 && lower is "pow" or "atan2")
            {
                var a = EmitAsDoubleCore(c.Arguments[0]);
                var b = EmitAsDoubleCore(c.Arguments[1]);
                return new EmittedVal(ModelValType.Number, FloatVal: lower == "pow" ? _fn.Pow(a, b) : _fn.Atan2(a, b));
            }

            if (arity == 3 && lower == "clamp")
            {
                var v0 = EmitValueCore(c.Arguments[0]);
                var v1 = EmitValueCore(c.Arguments[1]);
                var v2 = EmitValueCore(c.Arguments[2]);
                RequireNotNull(v0); RequireNotNull(v1); RequireNotNull(v2);
                if (v0.Type == ModelValType.Integer && v1.Type == ModelValType.Integer && v2.Type == ModelValType.Integer)
                {
                    var x = v0.IntVal!.Value;
                    var lo = v1.IntVal!.Value;
                    var hi = v2.IntVal!.Value;
                    var clamped = _fn.Select(_fn.LtS(x, lo), lo, _fn.Select(_fn.GtS(x, hi), hi, x));
                    return new EmittedVal(ModelValType.Integer, IntVal: clamped);
                }
                var fx = v0.Type == ModelValType.Number ? v0.FloatVal!.Value : _fn.ToF64(v0.IntVal!.Value);
                var flo = v1.Type == ModelValType.Number ? v1.FloatVal!.Value : _fn.ToF64(v1.IntVal!.Value);
                var fhi = v2.Type == ModelValType.Number ? v2.FloatVal!.Value : _fn.ToF64(v2.IntVal!.Value);
                return new EmittedVal(ModelValType.Number, FloatVal: _fn.Min(_fn.Max(fx, flo), fhi));
            }

            if (arity >= 2 && lower is "min" or "max")
            {
                var vals = new EmittedVal[arity];
                bool allInt = true;
                for (int i = 0; i < arity; i++)
                {
                    vals[i] = EmitValueCore(c.Arguments[i]);
                    RequireNotNull(vals[i]);
                    if (vals[i].Type != ModelValType.Integer) allInt = false;
                }

                if (allInt)
                {
                    var acc = vals[0].IntVal!.Value;
                    for (int i = 1; i < arity; i++)
                    {
                        var cur = vals[i].IntVal!.Value;
                        acc = lower == "min"
                            ? _fn.Select(_fn.LtS(cur, acc), cur, acc)
                            : _fn.Select(_fn.GtS(cur, acc), cur, acc);
                    }
                    return new EmittedVal(ModelValType.Integer, IntVal: acc);
                }
                else
                {
                    var acc = vals[0].Type == ModelValType.Number ? vals[0].FloatVal!.Value : _fn.ToF64(vals[0].IntVal!.Value);
                    for (int i = 1; i < arity; i++)
                    {
                        var cur = vals[i].Type == ModelValType.Number ? vals[i].FloatVal!.Value : _fn.ToF64(vals[i].IntVal!.Value);
                        acc = lower == "min" ? _fn.Min(acc, cur) : _fn.Max(acc, cur);
                    }
                    return new EmittedVal(ModelValType.Number, FloatVal: acc);
                }
            }

            throw new MathEvaluationException($"Unsupported function '{c.Name}'({arity}) in typed model expression.");
        }

        private EmittedVal EmitCoalesceChain(MathNode[] args, int index)
        {
            if (index == args.Length - 1) return EmitValueCore(args[index]);
            var cur = EmitValueCore(args[index]);
            if (cur.Type == ModelValType.Null) return EmitCoalesceChain(args, index + 1);
            if (cur.IsNull is null) return cur;

            var resNull = _fn.DeclareLocalI32();
            var resBool = _fn.DeclareLocalI32();
            var resInt = _fn.DeclareLocalI64();
            var resF64 = _fn.DeclareLocalF64();
            LocalObj? resObj = cur.Type == ModelValType.String ? _fn.DeclareLocalObj() : null;

            ModelValType targetType = cur.Type;
            bool nextNullable = false;
            _fn.IfElse(
                cur.IsNull.Value,
                () =>
                {
                    var next = EmitCoalesceChain(args, index + 1);
                    nextNullable = next.IsNull is not null || next.Type == ModelValType.Null;
                    if (cur.Type == ModelValType.Integer && next.Type == ModelValType.Number) targetType = ModelValType.Number;
                    _fn.StoreLocal(resNull, next.Type == ModelValType.Null ? _fn.ConstI32(1) : (next.IsNull ?? _fn.ConstI32(0)));
                    StoreToLocals(next, targetType, resBool, resInt, resF64, resObj);
                },
                () =>
                {
                    _fn.StoreLocal(resNull, _fn.ConstI32(0));
                    StoreToLocals(cur, targetType, resBool, resInt, resF64, resObj);
                });

            return LoadFromLocals(targetType, nextNullable ? _fn.LoadLocal(resNull) : null, resBool, resInt, resF64, resObj);
        }

        private ValObj RequireAndUnwrapString(MathNode node)
        {
            var v = EmitValueCore(node);
            RequireNotNull(v);
            return v.ObjVal!.Value;
        }

        private EmittedVal EmitCheckedDoubleToInt(ValF64 d)
        {
            // Check finite and within [long.MinValue, 2^63)
            BailoutIf(_fn.Ne(d, d));
            BailoutIf(_fn.Lt(d, _fn.ConstF64(-9223372036854775808.0)));
            BailoutIf(_fn.Ge(d, _fn.ConstF64(9223372036854775808.0)));
            return new EmittedVal(ModelValType.Integer, IntVal: _fn.ToI64(d));
        }

        private ValF64 EmitRoundToEven(ValF64 d)
        {
            // IEEE-754 banker's rounding (matches Math.Round(double)):
            // NaN, Infinity, or |d| >= 2^52 are already exact or non-finite.
            var absD = _fn.Abs(d);
            var passthrough = _fn.Or(_fn.Ne(d, d), _fn.Ge(absD, _fn.ConstF64(4503599627370496.0)));
            var fl = _fn.Floor(d);
            var frac = _fn.Sub(d, fl);
            var half = _fn.ConstF64(0.5);
            var up = _fn.Add(fl, _fn.ConstF64(1.0));
            var halfFl = _fn.Mul(fl, half);
            var isEven = _fn.Eq(halfFl, _fn.Floor(halfFl));
            var tieResolved = _fn.Select(isEven, fl, up);
            var rounded = _fn.Select(
                _fn.Lt(frac, half),
                fl,
                _fn.Select(_fn.Gt(frac, half), up, tieResolved));
            return _fn.Select(passthrough, d, rounded);
        }
    }

    // -------------------------------------------------------------------------
    // Phase 1 Struct Emitter
    // -------------------------------------------------------------------------

    private sealed class StructEmitter : ModelEmitterBase
    {
        private readonly MathStructModelSchemaBase _schema;
        private readonly ValWindow _win;
        private readonly int _baseOffset;

        public StructEmitter(
            IrFunctionBuilder fn,
            MathStructModelSchemaBase schema,
            ValWindow win,
            int baseOffset,
            LazyLabel bailoutLabel)
            : base(fn, strings: null, constObjsWin: null, constStringMap: null, bailoutLabel)
        {
            _schema = schema;
            _win = win;
            _baseOffset = baseOffset;
        }

        public ValF64 EmitAsDouble(MathNode node) => EmitAsDoubleCore(node);
        public ValI32 EmitAsBool(MathNode node) => EmitAsBoolCore(node);
        public EmittedVal EmitValue(MathNode node) => EmitValueCore(node);

        protected override EmittedVal EmitMemberPath(IReadOnlyList<string> path)
        {
            MathStructModelSchemaBase cur = _schema;
            int offset = _baseOffset;
            for (int i = 0; i < path.Count; i++)
            {
                if (!cur.TryGetMember(path[i], out var m))
                {
                    throw new MathEvaluationException($"Unknown struct member '{path[i]}'.");
                }

                if (i == path.Count - 1)
                {
                    return m.Kind == ModelMemberKind.Constant
                        ? EmitConstantValue(m.ConstantValue)
                        : EmitScalarFromWindow(_fn, _win, offset, m, _bailoutLabel);
                }

                offset += m.ByteOffset;
                cur = m.EmbeddedStructSchema!;
            }

            throw new MathEvaluationException("Empty member path.");
        }

        protected override ValI32 EmitIsNullPath(IReadOnlyList<string> path)
        {
            var v = EmitMemberPath(path);
            return v.Type == ModelValType.Null ? _fn.ConstI32(1) : (v.IsNull ?? _fn.ConstI32(0));
        }
    }

    // -------------------------------------------------------------------------
    // Phases 2, 3, 4 Class & Polymorphic GDV Emitter
    // -------------------------------------------------------------------------

    private sealed class ObjectEmitter : ModelEmitterBase
    {
        private readonly Func<int> _allocSiteId;
        private ValObj _rootObjNN;
        private MathClassModelSchemaBase _rootSchema = null!;

        public ObjectEmitter(
            IrFunctionBuilder fn,
            NativeStringIrHelpers strings,
            ValWindow? constObjsWin,
            Dictionary<string, int>? constStringMap,
            LazyLabel bailoutLabel,
            Func<int> allocSiteId)
            : base(fn, strings, constObjsWin, constStringMap, bailoutLabel)
        {
            _allocSiteId = allocSiteId;
        }

        public ValF64 EmitAsDouble(ValObj rootObjNN, MathClassModelSchemaBase schema, MathNode node)
        {
            if (schema.IsPolymorphic)
            {
                var res = _fn.DeclareLocalF64();
                var lblEnd = _fn.DefineLabel();
                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(rootObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(rootObjNN, variant.ExactTypeToken, lblNext);
                    var prevObj = _rootObjNN;
                    var prevSchema = _rootSchema;
                    _rootObjNN = rootObjNN;
                    _rootSchema = variant.Schema;
                    _fn.StoreLocal(res, EmitAsDoubleCore(node));
                    _rootObjNN = prevObj;
                    _rootSchema = prevSchema;
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);
                return _fn.LoadLocal(res);
            }

            _rootObjNN = rootObjNN;
            _rootSchema = schema;
            return EmitAsDoubleCore(node);
        }

        public ValI32 EmitAsBool(ValObj rootObjNN, MathClassModelSchemaBase schema, MathNode node)
        {
            if (schema.IsPolymorphic)
            {
                var res = _fn.DeclareLocalI32();
                var lblEnd = _fn.DefineLabel();
                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(rootObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(rootObjNN, variant.ExactTypeToken, lblNext);
                    var prevObj = _rootObjNN;
                    var prevSchema = _rootSchema;
                    _rootObjNN = rootObjNN;
                    _rootSchema = variant.Schema;
                    _fn.StoreLocal(res, EmitAsBoolCore(node));
                    _rootObjNN = prevObj;
                    _rootSchema = prevSchema;
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);
                return _fn.LoadLocal(res);
            }

            _rootObjNN = rootObjNN;
            _rootSchema = schema;
            return EmitAsBoolCore(node);
        }

        public ValObj EmitAsStringObj(ValObj rootObjNN, MathClassModelSchemaBase schema, MathNode node)
        {
            if (schema.IsPolymorphic)
            {
                var res = _fn.DeclareLocalObj();
                var lblEnd = _fn.DefineLabel();
                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(rootObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(rootObjNN, variant.ExactTypeToken, lblNext);
                    var prevObj = _rootObjNN;
                    var prevSchema = _rootSchema;
                    _rootObjNN = rootObjNN;
                    _rootSchema = variant.Schema;
                    _fn.StoreLocal(res, EmitAsStringObjCore(node));
                    _rootObjNN = prevObj;
                    _rootSchema = prevSchema;
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);
                return _fn.LoadLocal(res);
            }

            _rootObjNN = rootObjNN;
            _rootSchema = schema;
            return EmitAsStringObjCore(node);
        }

        public EmittedVal EmitValue(ValObj rootObjNN, MathClassModelSchemaBase schema, MathNode node)
        {
            if (schema.IsPolymorphic)
            {
                var unified = InferClassType(node, schema);
                var resNull = _fn.DeclareLocalI32();
                var resBool = _fn.DeclareLocalI32();
                var resInt = _fn.DeclareLocalI64();
                var resF64 = _fn.DeclareLocalF64();
                LocalObj? resObj = unified.Type == ModelValType.String ? _fn.DeclareLocalObj() : null;
                var lblEnd = _fn.DefineLabel();

                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(rootObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(rootObjNN, variant.ExactTypeToken, lblNext);
                    var prevObj = _rootObjNN;
                    var prevSchema = _rootSchema;
                    _rootObjNN = rootObjNN;
                    _rootSchema = variant.Schema;
                    var val = EmitValueCore(node);
                    _rootObjNN = prevObj;
                    _rootSchema = prevSchema;

                    _fn.StoreLocal(resNull, val.Type == ModelValType.Null ? _fn.ConstI32(1) : (val.IsNull ?? _fn.ConstI32(0)));
                    StorePolyResult(val, unified.Type, resBool, resInt, resF64, resObj);
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);

                return LoadPolyResult(unified, resNull, resBool, resInt, resF64, resObj);
            }

            _rootObjNN = rootObjNN;
            _rootSchema = schema;
            return EmitValueCore(node);
        }

        private void StorePolyResult(EmittedVal val, ModelValType target, LocalI32 b, LocalI64 i, LocalF64 f, LocalObj? o)
        {
            if (val.Type == ModelValType.Null)
            {
                if (o is { } ro) _fn.StoreLocal(ro, _fn.ConstNullObj());
                return;
            }
            switch (target)
            {
                case ModelValType.Boolean: _fn.StoreLocal(b, val.BoolVal!.Value); break;
                case ModelValType.Number: _fn.StoreLocal(f, val.Type == ModelValType.Number ? val.FloatVal!.Value : _fn.ToF64(val.IntVal!.Value)); break;
                case ModelValType.String: _fn.StoreLocal(o!.Value, val.ObjVal!.Value); break;
                default: _fn.StoreLocal(i, val.IntVal!.Value); break;
            }
        }

        private EmittedVal LoadPolyResult(ModelTypeInfo info, LocalI32 n, LocalI32 b, LocalI64 i, LocalF64 f, LocalObj? o)
        {
            ValI32? isNull = info.IsNullable ? _fn.LoadLocal(n) : null;
            return info.Type switch
            {
                ModelValType.Null => new EmittedVal(ModelValType.Null, IsNull: _fn.ConstI32(1)),
                ModelValType.Boolean => new EmittedVal(ModelValType.Boolean, BoolVal: _fn.LoadLocal(b), IsNull: isNull),
                ModelValType.Number => new EmittedVal(ModelValType.Number, FloatVal: _fn.LoadLocal(f), IsNull: isNull),
                ModelValType.String => new EmittedVal(ModelValType.String, ObjVal: _fn.LoadLocal(o!.Value), IsNull: isNull ?? _fn.Eq(_fn.LoadLocal(o.Value), _fn.ConstNullObj())),
                _ => new EmittedVal(info.Type, IntVal: _fn.LoadLocal(i), IsNull: isNull),
            };
        }

        protected override EmittedVal EmitMemberPath(IReadOnlyList<string> path)
            => EmitObjectPath(_rootObjNN, _rootSchema, path, 0);

        protected override ValI32 EmitIsNullPath(IReadOnlyList<string> path)
            => EmitObjectIsNullPath(_rootObjNN, _rootSchema, path, 0);

        protected override bool TryResolveSchemaConstantString(MathNode node, out string value)
        {
            if (node is VariableNode v && !_rootSchema.IsPolymorphic
                && _rootSchema.TryGetMember(v.Name, out var m)
                && m.Kind == ModelMemberKind.Constant
                && m.ConstantValue.Kind == CalcValueKind.String)
            {
                value = m.ConstantValue.RawString!;
                return true;
            }

            value = string.Empty;
            return false;
        }

        private EmittedVal EmitObjectPath(ValObj curObjNN, MathClassModelSchemaBase schema, IReadOnlyList<string> path, int index)
        {
            if (schema.IsPolymorphic)
            {
                var unified = ResolvePathType(path, index, null, schema, inheritedNullable: false, allowObjectLeaf: false);
                var resNull = _fn.DeclareLocalI32();
                var resBool = _fn.DeclareLocalI32();
                var resInt = _fn.DeclareLocalI64();
                var resF64 = _fn.DeclareLocalF64();
                LocalObj? resObj = unified.Type == ModelValType.String ? _fn.DeclareLocalObj() : null;
                var lblEnd = _fn.DefineLabel();

                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(curObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(curObjNN, variant.ExactTypeToken, lblNext);
                    var val = EmitObjectPath(curObjNN, variant.Schema, path, index);
                    _fn.StoreLocal(resNull, val.Type == ModelValType.Null ? _fn.ConstI32(1) : (val.IsNull ?? _fn.ConstI32(0)));
                    StorePolyResult(val, unified.Type, resBool, resInt, resF64, resObj);
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);
                return LoadPolyResult(unified, resNull, resBool, resInt, resF64, resObj);
            }

            if (!schema.TryGetMember(path[index], out var m))
            {
                throw new MathEvaluationException($"Unknown member '{path[index]}' on '{schema.ModelType.Name}'.");
            }

            if (index == path.Count - 1)
            {
                return m.Kind == ModelMemberKind.Constant
                    ? EmitConstantValue(m.ConstantValue)
                    : EmitScalarFromObj(_fn, curObjNN, 0, m, _bailoutLabel);
            }

            if (m.Kind == ModelMemberKind.EmbeddedStruct)
            {
                // Phase 4 zero-copy embedded struct-in-class: accumulate byte offsets and read directly from curObjNN!
                int totalOffset = m.ByteOffset;
                MathStructModelSchemaBase curStruct = m.EmbeddedStructSchema!;
                for (int j = index + 1; j < path.Count; j++)
                {
                    if (!curStruct.TryGetMember(path[j], out var sm))
                    {
                        throw new MathEvaluationException($"Unknown struct subfield '{path[j]}'.");
                    }

                    if (j == path.Count - 1)
                    {
                        return sm.Kind == ModelMemberKind.Constant
                            ? EmitConstantValue(sm.ConstantValue)
                            : EmitScalarFromObj(_fn, curObjNN, totalOffset, sm, _bailoutLabel);
                    }

                    totalOffset += sm.ByteOffset;
                    curStruct = sm.EmbeddedStructSchema!;
                }
            }

            if (m.Kind == ModelMemberKind.NestedObject)
            {
                var leafType = ResolvePathType(path, index + 1, null, m.NestedObjectSchema!, inheritedNullable: true, allowObjectLeaf: false);
                var resNull = _fn.DeclareLocalI32();
                var resBool = _fn.DeclareLocalI32();
                var resInt = _fn.DeclareLocalI64();
                var resF64 = _fn.DeclareLocalF64();
                LocalObj? resObj = leafType.Type == ModelValType.String ? _fn.DeclareLocalObj() : null;

                _fn.StoreLocal(resNull, _fn.ConstI32(1));
                if (resObj is { } ro) _fn.StoreLocal(ro, _fn.ConstNullObj());

                var childObj = _fn.ObjLoadObj(curObjNN, m.ByteOffset);
                _fn.If(_fn.Ne(childObj, _fn.ConstNullObj()), () =>
                {
                    var childNN = _fn.CheckNotNull(childObj);
                    var leafVal = EmitObjectPath(childNN, m.NestedObjectSchema!, path, index + 1);
                    _fn.StoreLocal(resNull, leafVal.Type == ModelValType.Null ? _fn.ConstI32(1) : (leafVal.IsNull ?? _fn.ConstI32(0)));
                    StorePolyResult(leafVal, leafType.Type, resBool, resInt, resF64, resObj);
                });

                return LoadPolyResult(leafType with { IsNullable = true }, resNull, resBool, resInt, resF64, resObj);
            }

            throw new MathEvaluationException($"Cannot traverse through member '{path[index]}'.");
        }

        private ValI32 EmitObjectIsNullPath(ValObj curObjNN, MathClassModelSchemaBase schema, IReadOnlyList<string> path, int index)
        {
            if (schema.IsPolymorphic)
            {
                var res = _fn.DeclareLocalI32();
                var lblEnd = _fn.DefineLabel();
                int siteId = _allocSiteId();
                _fn.ProfileTypeToken(curObjNN, siteId);
                for (int v = 0; v < schema.Variants.Count; v++)
                {
                    var variant = schema.Variants[v];
                    var lblNext = _fn.DefineLabel();
                    _fn.GuardTypeToken(curObjNN, variant.ExactTypeToken, lblNext);
                    _fn.StoreLocal(res, EmitObjectIsNullPath(curObjNN, variant.Schema, path, index));
                    _fn.Jump(lblEnd);
                    _fn.MarkLabel(lblNext);
                }

                _fn.Jump(_bailoutLabel.Get());
                _fn.MarkLabel(lblEnd);
                return _fn.LoadLocal(res);
            }

            if (!schema.TryGetMember(path[index], out var m))
            {
                throw new MathEvaluationException($"Unknown member '{path[index]}' on '{schema.ModelType.Name}'.");
            }

            if (index == path.Count - 1)
            {
                if (m.Kind == ModelMemberKind.NestedObject)
                {
                    return _fn.Eq(_fn.ObjLoadObj(curObjNN, m.ByteOffset), _fn.ConstNullObj());
                }

                if (m.Kind == ModelMemberKind.Constant)
                {
                    return _fn.ConstI32(m.ConstantValue.IsNull ? 1 : 0);
                }

                if (m.Kind == ModelMemberKind.Scalar)
                {
                    if (m.ScalarKind == ModelScalarKind.String)
                    {
                        return _fn.Eq(_fn.ObjLoadObj(curObjNN, m.ByteOffset), _fn.ConstNullObj());
                    }
                    if (m.IsNullable)
                    {
                        return _fn.Eq(_fn.ObjLoadU8(curObjNN, m.ByteOffset + m.NullableHasValueOffset), _fn.ConstI32(0));
                    }
                    return _fn.ConstI32(0);
                }

                return _fn.ConstI32(0);
            }

            if (m.Kind == ModelMemberKind.NestedObject)
            {
                var res = _fn.DeclareLocalI32();
                _fn.StoreLocal(res, _fn.ConstI32(1));
                var childObj = _fn.ObjLoadObj(curObjNN, m.ByteOffset);
                _fn.If(_fn.Ne(childObj, _fn.ConstNullObj()), () =>
                {
                    var childNN = _fn.CheckNotNull(childObj);
                    _fn.StoreLocal(res, EmitObjectIsNullPath(childNN, m.NestedObjectSchema!, path, index + 1));
                });
                return _fn.LoadLocal(res);
            }

            if (m.Kind == ModelMemberKind.EmbeddedStruct)
            {
                var val = EmitObjectPath(curObjNN, schema, path, index);
                return val.Type == ModelValType.Null ? _fn.ConstI32(1) : (val.IsNull ?? _fn.ConstI32(0));
            }

            throw new MathEvaluationException($"Cannot traverse through member '{path[index]}'.");
        }
    }

    // -------------------------------------------------------------------------
    // Zero-Reflection Managed Fallback Evaluator (for rare bailouts such as
    // non-ASCII Unicode toLower/toUpper, DateTimeKind.Local, or exact error reporting)
    // -------------------------------------------------------------------------

    internal static CalcValue EvaluateStructManaged<TStruct>(
        MathNode node,
        in TStruct model,
        MathStructModelSchemaBase schema)
        where TStruct : unmanaged
    {
        TStruct copy = model;
        var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref copy, 1));
        return EvalManagedCore(node, structBytes: bytes, structSchema: schema, obj: null, classSchema: null);
    }

    internal static CalcValue EvaluateObjectManaged(
        MathNode node,
        object model,
        MathClassModelSchemaBase schema)
    {
        ArgumentNullException.ThrowIfNull(model);
        return EvalManagedCore(node, structBytes: default, structSchema: null, obj: model, classSchema: schema);
    }

    private static CalcValue EvalManagedCore(
        MathNode node,
        ReadOnlySpan<byte> structBytes,
        MathStructModelSchemaBase? structSchema,
        object? obj,
        MathClassModelSchemaBase? classSchema)
    {
        switch (node)
        {
            case NullLiteralNode: return CalcValue.Null;
            case BooleanLiteralNode b: return CalcValue.FromBoolean(b.Value);
            case IntegerLiteralNode i: return CalcValue.FromInt64(i.Value);
            case NumberLiteralNode n: return CalcValue.FromDouble(n.Value);
            case StringLiteralNode s: return CalcValue.FromString(s.Value);
            case ConstantValueNode c: return c.Value;

            case VariableNode or MemberAccessNode:
                if (TryExtractMemberPath(node, out var path))
                {
                    return ReadManagedPath(path, 0, structBytes, structSchema, obj, classSchema);
                }
                throw new MathEvaluationException($"Unsupported member access target in '{node}'.");

            case UnaryNode u:
                return CalcOperations.EvalUnary(u.Op, EvalManagedCore(u.Operand, structBytes, structSchema, obj, classSchema));

            case BinaryNode b:
                if (b.Op == BinaryOp.And)
                {
                    var lv = EvalManagedCore(b.Left, structBytes, structSchema, obj, classSchema);
                    return lv.IsTruthy()
                        ? CalcValue.FromBoolean(EvalManagedCore(b.Right, structBytes, structSchema, obj, classSchema).IsTruthy())
                        : CalcValue.False;
                }
                if (b.Op == BinaryOp.Or)
                {
                    var lv = EvalManagedCore(b.Left, structBytes, structSchema, obj, classSchema);
                    return lv.IsTruthy()
                        ? CalcValue.True
                        : CalcValue.FromBoolean(EvalManagedCore(b.Right, structBytes, structSchema, obj, classSchema).IsTruthy());
                }
                if (b.Op == BinaryOp.NullCoalesce)
                {
                    var lv = EvalManagedCore(b.Left, structBytes, structSchema, obj, classSchema);
                    return lv.IsNull ? EvalManagedCore(b.Right, structBytes, structSchema, obj, classSchema) : lv;
                }
                if (b.Op is BinaryOp.Equal or BinaryOp.NotEqual)
                {
                    if (b.Right is NullLiteralNode && TryExtractMemberPath(b.Left, out var lp))
                    {
                        bool isNull = ReadManagedIsNull(lp, 0, structBytes, structSchema, obj, classSchema);
                        return CalcValue.FromBoolean(b.Op == BinaryOp.Equal ? isNull : !isNull);
                    }
                    if (b.Left is NullLiteralNode && TryExtractMemberPath(b.Right, out var rp))
                    {
                        bool isNull = ReadManagedIsNull(rp, 0, structBytes, structSchema, obj, classSchema);
                        return CalcValue.FromBoolean(b.Op == BinaryOp.Equal ? isNull : !isNull);
                    }
                }
                return CalcOperations.EvalBinary(
                    b.Op,
                    EvalManagedCore(b.Left, structBytes, structSchema, obj, classSchema),
                    EvalManagedCore(b.Right, structBytes, structSchema, obj, classSchema));

            case TernaryNode t:
                return EvalManagedCore(t.Condition, structBytes, structSchema, obj, classSchema).IsTruthy()
                    ? EvalManagedCore(t.WhenTrue, structBytes, structSchema, obj, classSchema)
                    : EvalManagedCore(t.WhenFalse, structBytes, structSchema, obj, classSchema);

            case CallNode c:
            {
                string lower = c.Name.ToLowerInvariant();
                if (lower == "if" && c.Arguments.Length == 3)
                {
                    return EvalManagedCore(c.Arguments[0], structBytes, structSchema, obj, classSchema).IsTruthy()
                        ? EvalManagedCore(c.Arguments[1], structBytes, structSchema, obj, classSchema)
                        : EvalManagedCore(c.Arguments[2], structBytes, structSchema, obj, classSchema);
                }
                if (lower == "coalesce" && c.Arguments.Length >= 1)
                {
                    for (int i = 0; i < c.Arguments.Length; i++)
                    {
                        var v = EvalManagedCore(c.Arguments[i], structBytes, structSchema, obj, classSchema);
                        if (!v.IsNull) return v;
                    }
                    return CalcValue.Null;
                }
                if (lower == "isnull" && c.Arguments.Length == 1 && TryExtractMemberPath(c.Arguments[0], out var ip))
                {
                    return CalcValue.FromBoolean(ReadManagedIsNull(ip, 0, structBytes, structSchema, obj, classSchema));
                }

                var args = new CalcValue[c.Arguments.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = EvalManagedCore(c.Arguments[i], structBytes, structSchema, obj, classSchema);
                }

                return CalcOperations.InvokeBuiltIn(c.Name, args);
            }

            default:
                throw new MathEvaluationException($"Unsupported AST node '{node.GetType().Name}'.");
        }
    }

    private static bool ReadManagedIsNull(
        IReadOnlyList<string> path,
        int index,
        ReadOnlySpan<byte> structBytes,
        MathStructModelSchemaBase? structSchema,
        object? obj,
        MathClassModelSchemaBase? classSchema)
    {
        if (classSchema is not null)
        {
            if (obj is null) return true;
            var active = ResolveManagedVariant(obj, classSchema);
            if (!active.TryGetMember(path[index], out var m))
            {
                throw new MathEvaluationException($"Unknown member '{path[index]}' on '{active.ModelType.Name}'.");
            }
            if (index == path.Count - 1)
            {
                if (m.Kind == ModelMemberKind.NestedObject)
                {
                    return m.ManagedObjectGetter is null
                        ? throw new MathEvaluationException($"Cannot read nested object '{path[index]}' in managed fallback.")
                        : m.ManagedObjectGetter(obj) is null;
                }
                if (m.Kind == ModelMemberKind.Constant) return m.ConstantValue.IsNull;
                return ReadManagedPath(path, index, default, null, obj, active).IsNull;
            }
            if (m.Kind == ModelMemberKind.NestedObject)
            {
                var child = m.ManagedObjectGetter!(obj);
                return child is null || ReadManagedIsNull(path, index + 1, default, null, child, m.NestedObjectSchema!);
            }
        }

        return ReadManagedPath(path, index, structBytes, structSchema, obj, classSchema).IsNull;
    }

    private static CalcValue ReadManagedPath(
        IReadOnlyList<string> path,
        int index,
        ReadOnlySpan<byte> structBytes,
        MathStructModelSchemaBase? structSchema,
        object? obj,
        MathClassModelSchemaBase? classSchema)
    {
        if (structSchema is not null)
        {
            int offset = 0;
            MathStructModelSchemaBase cur = structSchema;
            for (int i = index; i < path.Count; i++)
            {
                if (!cur.TryGetMember(path[i], out var m))
                {
                    throw new MathEvaluationException($"Unknown struct member '{path[i]}'.");
                }

                if (i == path.Count - 1)
                {
                    return m.Kind == ModelMemberKind.Constant
                        ? m.ConstantValue
                        : ReadScalarFromBytes(structBytes, offset + m.ByteOffset, m);
                }

                offset += m.ByteOffset;
                cur = m.EmbeddedStructSchema!;
            }
        }

        if (classSchema is not null)
        {
            if (obj is null) return CalcValue.Null;
            var active = ResolveManagedVariant(obj, classSchema);
            if (!active.TryGetMember(path[index], out var m))
            {
                throw new MathEvaluationException($"Unknown member '{path[index]}' on '{active.ModelType.Name}'.");
            }

            if (index == path.Count - 1)
            {
                if (m.Kind == ModelMemberKind.Constant) return m.ConstantValue;
                if (m.ManagedClassGetter is not null) return m.ManagedClassGetter(obj);
                throw new MathEvaluationException(
                    $"Field '{path[index]}' on '{active.ModelType.Name}' was bound with a raw JitField and cannot execute managed fallback (e.g. non-ASCII Unicode case folding or Local DateTime).");
            }

            if (m.Kind == ModelMemberKind.NestedObject)
            {
                var child = m.ManagedObjectGetter is not null
                    ? m.ManagedObjectGetter(obj)
                    : throw new MathEvaluationException($"Nested object '{path[index]}' cannot execute managed fallback.");
                return child is null
                    ? CalcValue.Null
                    : ReadManagedPath(path, index + 1, default, null, child, m.NestedObjectSchema!);
            }

            if (m.Kind == ModelMemberKind.EmbeddedStruct)
            {
                if (m.ManagedStructCopier is null)
                {
                    throw new MathEvaluationException($"Embedded struct '{path[index]}' cannot execute managed fallback.");
                }
                var nestedSchema = m.EmbeddedStructSchema!;
                Span<byte> buf = nestedSchema.StructByteSize <= 256
                    ? stackalloc byte[nestedSchema.StructByteSize]
                    : new byte[nestedSchema.StructByteSize];
                m.ManagedStructCopier(obj, buf);
                return ReadManagedPath(path, index + 1, buf, nestedSchema, null, null);
            }
        }

        throw new MathEvaluationException($"Cannot resolve member path '{string.Join('.', path)}'.");
    }

    private static MathClassModelSchemaBase ResolveManagedVariant(object obj, MathClassModelSchemaBase schema)
    {
        if (!schema.IsPolymorphic) return schema;
        for (int i = 0; i < schema.Variants.Count; i++)
        {
            if (schema.Variants[i].MatchesInstance(obj))
            {
                return schema.Variants[i].Schema;
            }
        }

        throw new MathEvaluationException(
            $"Runtime type '{obj.GetType().Name}' is not registered as a variant on polymorphic schema '{schema.ModelType.Name}'.");
    }

    private static CalcValue ReadScalarFromBytes(ReadOnlySpan<byte> bytes, int offset, ModelMemberDescriptor m)
    {
        int valOff = offset;
        if (m.IsNullable)
        {
            if (bytes[offset + m.NullableHasValueOffset] == 0) return CalcValue.Null;
            valOff = offset + m.NullableValueOffset;
        }

        var slice = bytes.Slice(valOff);
        return m.ScalarKind switch
        {
            ModelScalarKind.Bool => CalcValue.FromBoolean(slice[0] != 0),
            ModelScalarKind.Int8 => CalcValue.FromInt64((sbyte)slice[0]),
            ModelScalarKind.UInt8 => CalcValue.FromInt64(slice[0]),
            ModelScalarKind.Int16 => CalcValue.FromInt64(MemoryMarshal.Read<short>(slice)),
            ModelScalarKind.UInt16 => CalcValue.FromInt64(MemoryMarshal.Read<ushort>(slice)),
            ModelScalarKind.Int32 => CalcValue.FromInt64(MemoryMarshal.Read<int>(slice)),
            ModelScalarKind.UInt32 => CalcValue.FromInt64(MemoryMarshal.Read<uint>(slice)),
            ModelScalarKind.Int64 => CalcValue.FromInt64(MemoryMarshal.Read<long>(slice)),
            ModelScalarKind.UInt64 => MemoryMarshal.Read<ulong>(slice) is var u && u <= long.MaxValue
                ? CalcValue.FromInt64((long)u) : CalcValue.FromDouble(u),
            ModelScalarKind.Float32 => CalcValue.FromDouble(MemoryMarshal.Read<float>(slice)),
            ModelScalarKind.Float64 => CalcValue.FromDouble(MemoryMarshal.Read<double>(slice)),
            ModelScalarKind.DateTime => CalcValue.FromDateTime(MemoryMarshal.Read<DateTime>(slice)),
            ModelScalarKind.TimeSpan => CalcValue.FromTimeSpan(MemoryMarshal.Read<TimeSpan>(slice)),
            _ => throw new MathEvaluationException($"Unsupported scalar kind '{m.ScalarKind}' in struct."),
        };
    }
}
