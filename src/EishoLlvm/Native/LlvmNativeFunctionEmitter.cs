using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Intrinsics;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Direct <c>llvm-c</c> function body emitter lowering decoded <see cref="EilBody"/> directly
/// via <see cref="LlvmCApi"/> with zero textual LLVM IR serialization. Reuses all pure slot,
/// reachability, layout, and type-inference logic from <see cref="LlvmFunctionEmitter"/>.
/// </summary>
internal sealed class LlvmNativeFunctionEmitter
{
    private readonly LoadedModule module;
    private readonly ModuleGraph? graph;
    private readonly TargetLayoutEngine layout;
    private readonly LlvmFunctionEmitter analyzer;
    private readonly LlvmNativeIntrinsicLowerer intrinsics;
    private readonly EhMode ehMode;
    private readonly GcMode gcMode;
    private readonly List<Eil2LlvmIrDiagnostic> diagnostics;
    private readonly Func<string, string> internString;
    private readonly Func<string, LlvmValueRef> getOrAddStrGlobal;
    private readonly Action<ResolvedFunc>? onFuncReferenced;
    private readonly Action<ResolvedFunc, GenericEnv?>? onSpecReferenced;
    private readonly LlvmVTableEmitter? vtables;
    private readonly Dictionary<string, LlvmTypeInfo>? neededStaticGlobals;
    private readonly GenericEnv? genericEnv;
    private readonly HashSet<string> activeDefines;
    private readonly Action? onReflectionReferenced;
    private readonly HashSet<string> definedFuncs;
    private LlvmBasicBlockRef currentEntryBb;

    private LlvmValueRef BuildEntryAlloca(LlvmNativeBuilder nb, LlvmTypeRef ty, uint align = 0, string name = "")
    {
        var api = nb.Api;
        var b = nb.Builder;
        var savedBb = api.GetInsertBlock(b);
        LlvmValueRef alloca;
        if (!currentEntryBb.IsNull && savedBb != currentEntryBb)
        {
            var firstInst = api.GetFirstInstruction(currentEntryBb);
            if (!firstInst.IsNull)
                api.PositionBefore(b, firstInst);
            else
                api.PositionAtEnd(b, currentEntryBb);
            alloca = api.BuildAlloca(b, ty, name);
            if (align > 0) api.SetAlignment(alloca, align);
            api.PositionAtEnd(b, savedBb);
            return alloca;
        }
        alloca = api.BuildAlloca(b, ty, name);
        if (align > 0) api.SetAlignment(alloca, align);
        return alloca;
    }

    public LlvmNativeFunctionEmitter(
        LoadedModule module,
        TargetLayoutEngine layout,
        LlvmNativeIntrinsicLowerer intrinsics,
        EhMode ehMode,
        GcMode gcMode,
        List<Eil2LlvmIrDiagnostic> diagnostics,
        Func<string, string> internString,
        Func<string, LlvmValueRef> getOrAddStrGlobal,
        HashSet<string> definedFuncs,
        ModuleGraph? graph = null,
        Action<ResolvedFunc>? onFuncReferenced = null,
        LlvmVTableEmitter? vtables = null,
        Dictionary<string, LlvmTypeInfo>? neededStaticGlobals = null,
        Action<ResolvedFunc, GenericEnv?>? onSpecReferenced = null,
        GenericEnv? genericEnv = null,
        HashSet<string>? activeDefines = null,
        Action? onReflectionReferenced = null)
    {
        this.module = module;
        this.graph = graph;
        this.layout = layout;
        this.intrinsics = intrinsics;
        this.ehMode = ehMode;
        this.gcMode = gcMode;
        this.diagnostics = diagnostics;
        this.internString = internString;
        this.getOrAddStrGlobal = getOrAddStrGlobal;
        this.definedFuncs = definedFuncs;
        this.onFuncReferenced = onFuncReferenced;
        this.vtables = vtables;
        this.neededStaticGlobals = neededStaticGlobals;
        this.onSpecReferenced = onSpecReferenced;
        this.genericEnv = genericEnv;
        this.activeDefines = activeDefines ?? layout.Target.BuildDefaultDefines(intrinsics.SysMode);
        this.onReflectionReferenced = onReflectionReferenced;

        var dummyIntr = new LlvmIntrinsicLowerer(layout.Target, intrinsics.SysMode, [], diagnostics);
        analyzer = new LlvmFunctionEmitter(
            module, layout, dummyIntr, ehMode, gcMode, diagnostics, internString, [],
            graph, onFuncReferenced, vtables, neededStaticGlobals, onSpecReferenced, genericEnv, this.activeDefines, onReflectionReferenced);
    }

    private static string StripAt(string sym) => sym.StartsWith('@') ? sym[1..] : sym;

    public LlvmValueRef DeclareFunctionSignature(LlvmNativeBuilder nb, int funcRow, string? overrideLlvmName = null, string? linkageOverride = null)
    {
        var fd = module.Meta.FuncDefs[funcRow];
        string llvmName = string.IsNullOrEmpty(overrideLlvmName) ? module.GetFullFuncLlvmName(funcRow) : overrideLlvmName;
        var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;
        var sig = layout.ResolveFuncSignature(funcRow, typeArgs);
        var (sigRetAttrs, sigParamAttrs) = layout.ResolveFuncLlvmAttrs(funcRow, typeArgs);

        bool isModuleInit = fd.SpecialKind == SpecialFunctionKind.ModuleInit;
        bool isVoidRet = isModuleInit || sig.ReturnType.IsZst || sig.ReturnType.IsNever;
        var retTy = isVoidRet ? nb.VoidTy : nb.Types.Resolve(sig.ReturnType.LlvmType);

        var pTypes = new List<LlvmTypeRef>(sig.ParamTypes.Length);
        var pAttrs = new List<string>(sig.ParamTypes.Length);
        for (int p = 0; p < sig.ParamTypes.Length; p++)
        {
            if (sig.ParamTypes[p].IsZst) continue;
            pTypes.Add(nb.Types.Resolve(sig.ParamTypes[p].LlvmType));
            pAttrs.Add(p < sigParamAttrs.Length ? sigParamAttrs[p] : string.Empty);
        }

        var cc = LlvmNativeTypeResolver.MapCallingConv(sig.CallingConv);
        var (fn, _) = nb.GetOrAddFunction(llvmName, retTy, pTypes.ToArray(), sig.IsVarArgs, cc);

        var fnTok = MetaToken.Make(TableId.FuncDef, (uint)funcRow);
        string linkagePrefix = linkageOverride ?? LlvmFunctionEmitter.ResolveLinkageLlvmPrefix(module, fnTok);
        if (!string.IsNullOrEmpty(linkagePrefix))
            nb.Api.SetLinkage(fn, LlvmNativeBuilder.ParseLinkage(linkagePrefix));

        if (!isVoidRet && !string.IsNullOrEmpty(sigRetAttrs))
            nb.AttachAttrString(fn, 0, sigRetAttrs);

        for (int i = 0; i < pAttrs.Count; i++)
        {
            if (!string.IsNullOrEmpty(pAttrs[i]))
                nb.AttachAttrString(fn, (uint)(i + 1), pAttrs[i]);
        }

        if (sig.ReturnType.IsNever)
            nb.AttachAttrString(fn, uint.MaxValue, "noreturn");

        string inlineAttr = LlvmFunctionEmitter.ResolveInlineLlvmAttr(module, fnTok);
        if (!string.IsNullOrEmpty(inlineAttr))
            nb.AttachAttrString(fn, uint.MaxValue, inlineAttr);

        var (allocRetAttrs, allocFnAttrs) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs(llvmName, ehMode, sig.ReturnType.IsPointerLike, pTypes.Count);
        if (!isVoidRet && !string.IsNullOrEmpty(allocRetAttrs))
            nb.AttachAttrString(fn, 0, allocRetAttrs);
        if (!string.IsNullOrEmpty(allocFnAttrs))
            nb.AttachAttrString(fn, uint.MaxValue, allocFnAttrs);

        if (ehMode == EhMode.Abort && !allocFnAttrs.Contains("nounwind", StringComparison.Ordinal))
            nb.AttachAttrString(fn, uint.MaxValue, "nounwind");

        return fn;
    }

    public void EmitFunction(LlvmNativeBuilder nb, int funcRow, EilBody body, string? overrideLlvmName = null, string? linkageOverride = null)
    {
        var api = nb.Api;
        var ctx = nb.Context;
        var b = nb.Builder;
        var fd = module.Meta.FuncDefs[funcRow];
        string llvmName = string.IsNullOrEmpty(overrideLlvmName) ? module.GetFullFuncLlvmName(funcRow) : overrideLlvmName;
        string diagCtx = $"{module.ModuleName}::{module.GetString(fd.NameStr)}";
        var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;

        analyzer.currentThinRefParams = layout.GetThinRefParamIndices(funcRow, typeArgs);
        analyzer.currentDirectRefVars = [];
        analyzer.currentPtrToThinPtrVars = [];
        analyzer.currentSlotPointeeTypes = [];
        analyzer.currentSlotSliceElemTypes = [];
        analyzer.currentSlotArrayElemTypes = [];
        analyzer.currentSlotTypeBlobs = [];
        analyzer.currentSlotResolvedTypes = [];

        if (body.Header.Flags.HasFlag(EilBodyFlags.HasGcOps) && gcMode == GcMode.None)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.GcDisabled, DiagnosticSeverity.Error,
                "Function contains GC operations but --gc=none was specified.", diagCtx));
            return;
        }

        var sig = layout.ResolveFuncSignature(funcRow, typeArgs);
        bool isModuleInit = fd.SpecialKind == SpecialFunctionKind.ModuleInit;
        bool isVoidRet = isModuleInit || sig.ReturnType.IsZst || sig.ReturnType.IsNever;

        var fn = DeclareFunctionSignature(nb, funcRow, llvmName, linkageOverride);
        // Handle non-target OS stub
        if (LlvmModuleEmitter.IsNonTargetPlatformFunc(module, funcRow, layout.Target))
        {
            var (abortFn, abortTy) = GetAbortFn(nb);
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            api.BuildCall(b, abortTy, abortFn, []);
            api.BuildUnreachable(b);
            return;
        }

        // Map EIL param indices -> LLVM arg handles (skipping ZST params).
        var paramSlotToArg = new Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)>();
        uint llvmArgIdx = 0;
        for (int p = 0; p < body.Header.ParamCount; p++)
        {
            var pt = p < sig.ParamTypes.Length ? sig.ParamTypes[p] : layout.PtrType;
            if (pt.IsZst) continue;
            paramSlotToArg[(uint)p] = (api.GetParam(fn, llvmArgIdx++), pt);
        }

        var slotInfo = analyzer.AnalyzeSlots(body);
        var reachableBlocks = analyzer.ComputeReachableBlocks(body, activeDefines, out var constTargetBools);
        var slotType = new Dictionary<uint, LlvmTypeInfo>();
        var slotAllocas = new Dictionary<uint, LlvmValueRef>();
        var ssaValues = new Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)>();

        foreach (var (slot, (_, pt)) in paramSlotToArg)
            slotType[slot] = pt;

        var minSlotBytes = new Dictionary<uint, int>();
        analyzer.InferSlotTypes(body, funcRow, slotType, minSlotBytes, sig.ReturnType);

        // Pre-create entry + all reachable basic blocks.
        var bbEntry = api.AppendBasicBlock(ctx, fn, "entry");
        currentEntryBb = bbEntry;
        var blocks = new Dictionary<uint, LlvmBasicBlockRef>(body.Blocks.Count);
        foreach (var blk in body.Blocks)
        {
            if (reachableBlocks.Contains(blk.Index))
                blocks[blk.Index] = api.AppendBasicBlock(ctx, fn, $"bb{blk.Index}");
        }

        api.PositionAtEnd(b, bbEntry);
        foreach (uint slot in slotInfo.NeedsAlloca)
        {
            if (slot < body.Header.ParamCount && !paramSlotToArg.ContainsKey(slot))
            {
                slotType[slot] = LlvmTypeInfo.Void();
                continue;
            }
            var ty = slotType.TryGetValue(slot, out var t) ? t : analyzer.InferDefaultSlotType(slotInfo, slot);
            if (ty.IsZst)
            {
                if (slot < body.Header.ParamCount) continue;
                ty = layout.PtrType;
            }
            string allocaName = LlvmFunctionEmitter.SlotAllocaName(body.Header, slot).TrimStart('%');
            LlvmValueRef alloca;
            if (minSlotBytes.TryGetValue(slot, out int minBytes) && minBytes > ty.Size)
            {
                var bufTy = api.ArrayType(nb.I8Ty, (ulong)minBytes);
                alloca = api.BuildAlloca(b, bufTy, allocaName);
                api.SetAlignment(alloca, 8);
                if (!slotInfo.DropFlags.Contains(slot) && !paramSlotToArg.ContainsKey(slot) && !slotInfo.UndefInitSlots.Contains(slot))
                {
                    var (memsetFn, memsetTy) = GetMemsetFn(nb);
                    api.BuildCall(b, memsetTy, memsetFn, [alloca, api.ConstInt(nb.I8Ty, 0), api.ConstInt(nb.I64Ty, (ulong)minBytes), api.ConstInt(nb.I1Ty, 0)]);
                }
            }
            else
            {
                var llvmTy = nb.Types.Resolve(ty.LlvmType);
                alloca = api.BuildAlloca(b, llvmTy, allocaName);
                if (!slotInfo.DropFlags.Contains(slot) && !paramSlotToArg.ContainsKey(slot) && !slotInfo.UndefInitSlots.Contains(slot))
                    api.BuildStore(b, api.ConstNull(llvmTy), alloca);
            }
            if (slotInfo.DropFlags.Contains(slot))
                api.BuildStore(b, api.ConstInt(nb.I1Ty, 0), alloca);
            if (paramSlotToArg.TryGetValue(slot, out var pArg))
                api.BuildStore(b, pArg.Value, alloca);
            slotAllocas[slot] = alloca;
        }

        if (isModuleInit)
        {
            string guardName = $"__eisho_init_done_{LlvmIrBuilder.SanitizeId(module.ModuleName)}";
            var guard = nb.DefineGlobalVar(guardName, nb.I1Ty, api.ConstInt(nb.I1Ty, 0), LlvmLinkage.Internal, align: 1);
            var done = api.BuildLoad(b, nb.I1Ty, guard, "init_done");
            api.SetAlignment(done, 1);
            var bbSkip = api.AppendBasicBlock(ctx, fn, "init_skip");
            var bbRun = api.AppendBasicBlock(ctx, fn, "init_run");
            api.BuildCondBr(b, done, bbSkip, bbRun);

            api.PositionAtEnd(b, bbSkip);
            api.BuildRetVoid(b);

            api.PositionAtEnd(b, bbRun);
            api.BuildStore(b, api.ConstInt(nb.I1Ty, 1), guard);
        }

        if (body.Blocks.Count > 0 && blocks.TryGetValue(body.Blocks[0].Index, out var firstBb))
            api.BuildBr(b, firstBb);
        else if (isVoidRet)
            api.BuildRetVoid(b);
        else
            api.BuildRet(b, api.ConstNull(nb.Types.Resolve(sig.ReturnType.LlvmType)));

        foreach (var blk in body.Blocks)
        {
            if (!blocks.TryGetValue(blk.Index, out var llvmBb))
                continue;
            api.PositionAtEnd(b, llvmBb);
            bool terminated = false;
            foreach (var inst in blk.Instructions)
            {
                if (terminated) break;
                if (inst.OpCode == EilOpCode.BrIf && LlvmFunctionEmitter.TryEvalConstBool(inst.Operands[0], constTargetBools, out bool taken))
                {
                    if (blocks.TryGetValue(taken ? inst.TargetBb : inst.ElseBb, out var tBb))
                        api.BuildBr(b, tBb);
                    else
                        api.BuildUnreachable(b);
                    terminated = true;
                    break;
                }
                terminated = EmitInstruction(nb, fn, inst, sig, isVoidRet, slotInfo, slotType, slotAllocas, ssaValues, blocks, diagCtx);
            }
            if (!terminated && !api.BlockHasTerminator(api.GetInsertBlock(b)))
                api.BuildUnreachable(b);
        }
    }

    private bool EmitInstruction(
        LlvmNativeBuilder nb,
        LlvmValueRef fn,
        EilInstruction inst,
        LlvmFuncSignature curSig,
        bool isVoidRet,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues,
        Dictionary<uint, LlvmBasicBlockRef> blocks,
        string diagCtx)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;

        switch (inst.OpCode)
        {
            case EilOpCode.Nop:
            case EilOpCode.VarLive:
            case EilOpCode.VarDead:
            case EilOpCode.BorrowEnd:
            case EilOpCode.HintBranch:
            case EilOpCode.HintInline:
            case EilOpCode.HintGcSafe:
            case EilOpCode.DebugLoc:
            case EilOpCode.AssertInit:
            case EilOpCode.Assume:
                return false;

            case EilOpCode.Unreachable:
                api.BuildUnreachable(b);
                return true;

            case EilOpCode.Trap:
            case EilOpCode.Throw:
            case EilOpCode.Rethrow:
            case EilOpCode.Resume:
            {
                var (abortFn, abortTy) = GetAbortFn(nb);
                api.BuildCall(b, abortTy, abortFn, []);
                api.BuildUnreachable(b);
                return true;
            }

            case EilOpCode.Br:
                api.BuildBr(b, blocks[inst.TargetBb]);
                return true;

            case EilOpCode.BrIf:
            {
                var (cVal, cTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var cBool = EmitToBool(nb, cVal, cTy);
                api.BuildCondBr(b, cBool, blocks[inst.TargetBb], blocks[inst.ElseBb]);
                return true;
            }

            case EilOpCode.Switch:
            {
                var (val, vTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var intTy = api.TypeOf(val);
                var sw = api.BuildSwitch(b, val, blocks[inst.TargetBb], (uint)inst.SwitchCases.Length);
                foreach (var (caseVal, targetBb) in inst.SwitchCases)
                    api.AddCase(sw, api.ConstInt(intTy, unchecked((ulong)caseVal)), blocks[targetBb]);
                return true;
            }

            case EilOpCode.Select:
            {
                var (cVal, cTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var cBool = EmitToBool(nb, cVal, cTy);
                var (tVal, tTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var (fVal, _) = EvalOperand(nb, inst.Operands[2], slotInfo, slotType, slotAllocas, ssaValues);
                var res = api.BuildSelect(b, cBool, tVal, fVal);
                StoreToPlace(nb, inst.Dst, res, tTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.Ret:
            {
                if (isVoidRet || inst.Operands.Length == 0)
                {
                    api.BuildRetVoid(b);
                    return true;
                }
                var (retVal, retTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var expLlvmTy = nb.Types.Resolve(curSig.ReturnType.LlvmType);
                retVal = CoerceValueToType(nb, retVal, retTy, curSig.ReturnType, expLlvmTy);
                api.BuildRet(b, retVal);
                return true;
            }

            case EilOpCode.DropFlagSet:
            {
                if (slotAllocas.TryGetValue(inst.VarIndex, out var flagPtr))
                    api.BuildStore(b, api.ConstInt(nb.I1Ty, inst.Flags != 0 ? 1UL : 0UL), flagPtr);
                return false;
            }

            case EilOpCode.Drop:
            case EilOpCode.DropAuto:
                TryEmitDropForPlace(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.DropCond:
            {
                if (slotAllocas.TryGetValue(inst.VarIndex, out var flagPtr) && analyzer.CanEmitDropForPlace(inst.TargetPlace))
                {
                    var flagVal = api.BuildLoad(b, nb.I1Ty, flagPtr);
                    var bbDrop = api.AppendBasicBlock(ctx, fn, "drop_run");
                    var bbSkip = api.AppendBasicBlock(ctx, fn, "drop_skip");
                    api.BuildCondBr(b, flagVal, bbDrop, bbSkip);

                    api.PositionAtEnd(b, bbDrop);
                    TryEmitDropForPlace(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                    api.BuildStore(b, api.ConstInt(nb.I1Ty, 0), flagPtr);
                    api.BuildBr(b, bbSkip);

                    api.PositionAtEnd(b, bbSkip);
                }
                return false;
            }

            case EilOpCode.AssignInit:
            case EilOpCode.Assign:
            case EilOpCode.AssignRaw:
            {
                if (inst.Operands.Length > 0 &&
                    inst.Operands[0].Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove &&
                    inst.Operands[0].Place.Projections is { Length: >= 1 } srcProjs &&
                    (srcProjs[^1].Kind == EilPlaceProjKind.Variant ||
                     (srcProjs.Length >= 2 && srcProjs[^1].Kind == EilPlaceProjKind.TupleElem && srcProjs[^2].Kind == EilPlaceProjKind.Variant)) &&
                    inst.Dst.RootKind == EilPlaceRootKind.Var &&
                    (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                    slotType.TryGetValue(inst.Dst.VarIndex, out var dstElemTy) &&
                    !dstElemTy.IsZst)
                {
                    var elemAddr = ComputePlaceAddress(nb, inst.Operands[0].Place, slotInfo, slotType, slotAllocas, ssaValues);
                    var loadedElem = api.BuildLoad(b, nb.Types.Resolve(dstElemTy.LlvmType), elemAddr);
                    StoreToPlace(nb, inst.Dst, loadedElem, dstElemTy, slotInfo, slotType, slotAllocas, ssaValues);
                    return false;
                }
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (valTy.IsZst)
                    return false;
                // Propagate slice/direct-ref tracking metadata identical to textual emitter.
                if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    if (inst.Operands[0].Kind != EilOperandKind.Const &&
                        inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                        (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                        analyzer.currentDirectRefVars.Contains(inst.Operands[0].Place.VarIndex))
                    {
                        analyzer.currentDirectRefVars.Add(inst.Dst.VarIndex);
                    }
                    else
                    {
                        analyzer.currentDirectRefVars.Remove(inst.Dst.VarIndex);
                    }
                }
                StoreToPlace(nb, inst.Dst, val, valTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.BorrowShared:
            case EilOpCode.BorrowMut:
            case EilOpCode.Reborrow:
            {
                if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                    (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                    analyzer.currentThinRefParams.Contains(inst.TargetPlace.VarIndex))
                {
                    var (refVal, _) = EvalOperand(nb, EilOperand.Copy(inst.TargetPlace), slotInfo, slotType, slotAllocas, ssaValues);
                    StoreToPlace(nb, inst.Dst, refVal, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                    if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                        analyzer.currentDirectRefVars.Add(inst.Dst.VarIndex);
                    return false;
                }
                var addr = ComputePlaceAddress(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                StoreToPlace(nb, inst.Dst, addr, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                        (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                        slotType.TryGetValue(inst.TargetPlace.VarIndex, out var tSlotTy) && tSlotTy.IsPointerLike)
                        analyzer.currentPtrToThinPtrVars.Add(inst.Dst.VarIndex);
                    else
                        analyzer.currentPtrToThinPtrVars.Remove(inst.Dst.VarIndex);

                    if (analyzer.TryResolvePlaceFieldTypeArg(inst.TargetPlace, out var borrowedFieldArg))
                        analyzer.currentSlotResolvedTypes[inst.Dst.VarIndex] = borrowedFieldArg;
                    else if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                             (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                             analyzer.currentSlotResolvedTypes.TryGetValue(inst.TargetPlace.VarIndex, out var targetArg))
                        analyzer.currentSlotResolvedTypes[inst.Dst.VarIndex] = targetArg;
                    else
                        analyzer.currentSlotResolvedTypes.Remove(inst.Dst.VarIndex);
                }
                return false;
            }

            case EilOpCode.AddrOf:
            {
                var addr = ComputePlaceAddress(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                StoreToPlace(nb, inst.Dst, addr, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.DynMake:
            {
                var (dataVal, dataTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (!dataTy.IsPointerLike)
                {
                    if (dataTy.LlvmType == "{ ptr }")
                        dataVal = api.BuildExtractValue(b, dataVal, 0);
                    else if (dataTy.LlvmType == layout.SizeIntType.LlvmType || dataTy.LlvmType == "i64")
                        dataVal = api.BuildIntToPtr(b, dataVal, nb.PtrTy);
                    else if (!dataTy.IsZst)
                    {
                        var spill = BuildEntryAlloca(nb, nb.Types.Resolve(dataTy.LlvmType), (uint)Math.Max(1, dataTy.Align));
                        api.BuildStore(b, dataVal, spill);
                        dataVal = spill;
                    }
                    else
                    {
                        dataVal = api.ConstNull(nb.PtrTy);
                    }
                }
                string vtSym = vtables is not null
                    ? StripAt(vtables.GetVTableSymbol(module, inst.Token, inst.SecondaryToken))
                    : "__eisho_vt_unknown";
                var vtPtr = nb.GetOrAddGlobal(vtSym, nb.PtrTy, LlvmLinkage.Internal);
                var dynTy = nb.Types.Resolve(layout.DynType.LlvmType);
                var d0 = api.BuildInsertValue(b, api.GetPoison(dynTy), dataVal, 0);
                var d1 = api.BuildInsertValue(b, d0, vtPtr, 1);
                StoreToPlace(nb, inst.Dst, d1, layout.DynType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.DynData:
            {
                var (fatVal, fatTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var dataPtr = ExtractDynField(nb, fatVal, fatTy, 0);
                StoreToPlace(nb, inst.Dst, dataPtr, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.DynVTable:
            {
                var (fatVal, fatTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var vtPtr = ExtractDynField(nb, fatVal, fatTy, 1);
                StoreToPlace(nb, inst.Dst, vtPtr, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CallDyn:
            {
                var (fatVal, fatTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var callArgs = EvalOperands(nb, inst.Operands, 1, slotInfo, slotType, slotAllocas, ssaValues);
                var retTy = analyzer.ResolveTraitMethodReturnType(inst.Token, inst.Slot);
                EmitDynCallCore(nb, fatVal, fatTy, inst.Token, inst.Slot, callArgs, retTy, inst.Dst, slotInfo, slotType, slotAllocas, ssaValues);
                return retTy.IsNever;
            }

            case EilOpCode.CallVirt:
            {
                var (objVal, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var vtPtr = api.BuildLoad(b, nb.PtrTy, objVal);
                api.SetAlignment(vtPtr, (uint)layout.Target.PointerBytes);
                var callArgs = EvalOperands(nb, inst.Operands, 1, slotInfo, slotType, slotAllocas, ssaValues);
                var retTy = analyzer.ResolveTraitMethodReturnType(inst.Token, inst.Slot);
                EmitVTableSlotCall(nb, objVal, vtPtr, inst.Slot, callArgs, retTy, inst.Dst, slotInfo, slotType, slotAllocas, ssaValues);
                return retTy.IsNever;
            }

            case EilOpCode.CastUpcast:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (valTy.IsDyn)
                {
                    StoreToPlace(nb, inst.Dst, val, layout.DynType, slotInfo, slotType, slotAllocas, ssaValues);
                    return false;
                }
                long offset = 0;
                if (inst.Operands[0].Kind != EilOperandKind.Const && vtables is not null)
                    _ = vtables.TryGetBaseOffset(module, MetaToken.Null, inst.Token, out offset);
                if (offset > 0 && valTy.IsPointerLike)
                    val = api.BuildInBoundsGEP(b, nb.I8Ty, val, [api.ConstInt(nb.I64Ty, (ulong)offset)]);
                StoreToPlace(nb, inst.Dst, val, valTy.IsPointerLike ? layout.PtrType : valTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CastIsType:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var hit = EmitIsTypeCheck(nb, val, valTy, inst.Token);
                StoreToPlace(nb, inst.Dst, hit, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CastDowncast:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var hit = EmitIsTypeCheck(nb, val, valTy, inst.Token);
                var dataPtr = valTy.IsDyn ? ExtractDynField(nb, val, valTy, 0) : val;
                var optData = api.BuildSelect(b, hit, dataPtr, api.ConstNull(nb.PtrTy));
                var optTy = nb.Types.Resolve(layout.OptionalPtrType.LlvmType);
                var s0 = api.BuildInsertValue(b, api.ConstNull(optTy), hit, 0);
                var s1 = api.BuildInsertValue(b, s0, optData, 1);
                StoreToPlace(nb, inst.Dst, s1, layout.OptionalPtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggStruct:
            case EilOpCode.AggTuple:
            {
                var resolvedTy = layout.ResolveToken(inst.Token);
                if (inst.Operands.Length == 0 && resolvedTy.IsZst)
                    return false;

                var nonZstOps = new List<(LlvmValueRef Value, LlvmTypeInfo Type)>(inst.Operands.Length);
                for (int i = 0; i < inst.Operands.Length; i++)
                {
                    var evaluated = EvalOperand(nb, inst.Operands[i], slotInfo, slotType, slotAllocas, ssaValues);
                    if (!evaluated.Type.IsZst)
                        nonZstOps.Add(evaluated);
                }

                if (nonZstOps.Count == 0)
                {
                    var zTy = resolvedTy.IsZst ? LlvmTypeInfo.Void() : resolvedTy;
                    if (!zTy.IsZst)
                        StoreToPlace(nb, inst.Dst, api.ConstNull(nb.Types.Resolve(zTy.LlvmType)), zTy, slotInfo, slotType, slotAllocas, ssaValues);
                    return false;
                }

                int totalSize = 0;
                int maxAlign = 1;
                var fieldTypes = new List<string>(nonZstOps.Count);
                foreach (var (_, et) in nonZstOps)
                {
                    int align = Math.Max(1, et.Align);
                    totalSize = TargetLayoutEngine.AlignUp(totalSize, align) + et.Size;
                    if (align > maxAlign) maxAlign = align;
                    fieldTypes.Add(et.LlvmType);
                }
                var aggTy = new LlvmTypeInfo($"{{ {string.Join(", ", fieldTypes)} }}", TargetLayoutEngine.AlignUp(totalSize, maxAlign), maxAlign);
                var llvmAggTy = nb.Types.Resolve(aggTy.LlvmType);
                var cur = api.GetUndef(llvmAggTy);
                for (int i = 0; i < nonZstOps.Count; i++)
                    cur = api.BuildInsertValue(b, cur, nonZstOps[i].Value, (uint)i);
                StoreToPlace(nb, inst.Dst, cur, aggTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggSlice:
            {
                var (pVal, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var (lVal, lTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);
                var szLen = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, lVal, lTy, sizeTy);
                var sliceTy = nb.Types.Resolve(layout.SliceType.LlvmType);
                var s0 = api.BuildInsertValue(b, api.GetPoison(sliceTy), pVal, 0);
                var s1 = api.BuildInsertValue(b, s0, szLen, 1);
                StoreToPlace(nb, inst.Dst, s1, layout.SliceType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggSlicePtr:
            {
                var (sv, st) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                LlvmValueRef p;
                if (st.IsSlice)
                    p = api.BuildExtractValue(b, sv, 0);
                else if (st.IsPointerLike)
                {
                    var loaded = api.BuildLoad(b, nb.Types.Resolve(layout.SliceType.LlvmType), sv);
                    api.SetAlignment(loaded, (uint)layout.Target.PointerBytes);
                    p = api.BuildExtractValue(b, loaded, 0);
                }
                else
                    p = api.BuildIntToPtr(b, sv, nb.PtrTy);
                StoreToPlace(nb, inst.Dst, p, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggSliceLen:
            {
                var (sv, st) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                LlvmValueRef l;
                if (st.IsSlice)
                    l = api.BuildExtractValue(b, sv, 1);
                else if (st.IsPointerLike)
                {
                    var loaded = api.BuildLoad(b, nb.Types.Resolve(layout.SliceType.LlvmType), sv);
                    api.SetAlignment(loaded, (uint)layout.Target.PointerBytes);
                    l = api.BuildExtractValue(b, loaded, 1);
                }
                else
                    l = api.ConstInt(nb.Types.Resolve(layout.Target.SizeIntType), 0);
                StoreToPlace(nb, inst.Dst, l, layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggArray:
            case EilOpCode.AggArrayWith:
            case EilOpCode.AggArrayRepeat:
                EmitArrayAggregate(nb, fn, inst, slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.AggUntagged:
            {
                var (ev, eTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                StoreToPlace(nb, inst.Dst, ev, eTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggFnPtr:
            {
                var fnRef = GetOrDeclareCallee(nb, inst.Token);
                StoreToPlace(nb, inst.Dst, fnRef, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggClosure:
            {
                var fnRef = GetOrDeclareCallee(nb, inst.Token);
                var envPtr = inst.Operands.Length > 0
                    ? EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues).Value
                    : api.ConstNull(nb.PtrTy);
                var clTy = api.StructType(ctx, [nb.PtrTy, nb.PtrTy]);
                var c0 = api.BuildInsertValue(b, api.GetPoison(clTy), fnRef, 0);
                var c1 = api.BuildInsertValue(b, c0, envPtr, 1);
                StoreToPlace(nb, inst.Dst, c1, new LlvmTypeInfo("{ ptr, ptr }", layout.Target.PointerBytes * 2, layout.Target.PointerBytes), slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CallIndirect:
            {
                var (fnVal, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var callArgs = EvalOperands(nb, inst.Operands, 1, slotInfo, slotType, slotAllocas, ssaValues);
                var retTy = layout.ResolveToken(inst.Token);
                var pTypes = new List<LlvmTypeRef>(callArgs.Count);
                var pVals = new List<LlvmValueRef>(callArgs.Count);
                foreach (var (av, at) in callArgs)
                {
                    if (at.IsZst) continue;
                    pTypes.Add(api.TypeOf(av));
                    pVals.Add(av);
                }
                var llvmRetTy = retTy.IsZst || retTy.IsNever ? nb.VoidTy : nb.Types.Resolve(retTy.LlvmType);
                var fnTy = api.FunctionType(llvmRetTy, pTypes.ToArray());
                var res = api.BuildCall(b, fnTy, fnVal, pVals.ToArray());
                if (retTy.IsNever)
                {
                    api.BuildUnreachable(b);
                    return true;
                }
                if (!retTy.IsZst)
                    StoreToPlace(nb, inst.Dst, res, retTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AllocStack:
            {
                var t = layout.ResolveToken(inst.Token);
                var bufTy = api.ArrayType(nb.I8Ty, (ulong)Math.Max(1, t.Size));
                var alloca = BuildEntryAlloca(nb, bufTy, (uint)Math.Max(1, t.Align));
                StoreToPlace(nb, inst.Dst, alloca, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.MemCopy:
            case EilOpCode.MemMove:
            {
                var (dst, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var (src, _) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var (len, lenTy) = EvalOperand(nb, inst.Operands[2], slotInfo, slotType, slotAllocas, ssaValues);
                var len64 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, len, lenTy, nb.I64Ty);
                var (mFn, mTy) = inst.OpCode == EilOpCode.MemMove ? GetMemmoveFn(nb) : GetMemcpyFn(nb);
                api.BuildCall(b, mTy, mFn, [dst, src, len64, api.ConstInt(nb.I1Ty, 0)]);
                return false;
            }

            case EilOpCode.MemFill:
            {
                var (dst, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var (val, valTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var (len, lenTy) = EvalOperand(nb, inst.Operands[2], slotInfo, slotType, slotAllocas, ssaValues);
                var val8 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, val, valTy, nb.I8Ty);
                var len64 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, len, lenTy, nb.I64Ty);
                var (mFn, mTy) = GetMemsetFn(nb);
                api.BuildCall(b, mTy, mFn, [dst, val8, len64, api.ConstInt(nb.I1Ty, 0)]);
                return false;
            }

            case EilOpCode.MemFence:
                api.BuildFence(b, LlvmFunctionEmitter.MapAtomicOrderNative((EilMemoryOrder)inst.Flags));
                return false;

            case EilOpCode.AtomicLoadStore:
            {
                bool isStore = (inst.Flags & 1) != 0;
                var ord = LlvmFunctionEmitter.MapAtomicOrderNative((EilMemoryOrder)(inst.Flags >> 1));
                var (ptrVal, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (isStore && inst.Operands.Length >= 2)
                {
                    var (val, valTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                    var st = api.BuildStore(b, val, ptrVal);
                    api.SetOrdering(st, ord);
                    api.SetAlignment(st, (uint)Math.Max(1, valTy.Align));
                }
                else
                {
                    var dTy = analyzer.ResolvePlaceType(inst.Dst, slotType);
                    var ld = api.BuildLoad(b, nb.Types.Resolve(dTy.LlvmType), ptrVal);
                    api.SetOrdering(ld, ord);
                    api.SetAlignment(ld, (uint)Math.Max(1, dTy.Align));
                    StoreToPlace(nb, inst.Dst, ld, dTy, slotInfo, slotType, slotAllocas, ssaValues);
                }
                return false;
            }

            case EilOpCode.AtomicRmwCas:
            {
                var aop = (EilAtomicOp)(inst.Flags & 0x0F);
                var ord = LlvmFunctionEmitter.MapAtomicOrderNative((EilMemoryOrder)(inst.Flags >> 4));
                var (ptrVal, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (aop == EilAtomicOp.Cas && inst.Operands.Length >= 3)
                {
                    var (cmpVal, valTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                    var (newVal, _) = EvalOperand(nb, inst.Operands[2], slotInfo, slotType, slotAllocas, ssaValues);
                    var failOrd = ord == LlvmAtomicOrdering.AcquireRelease ? LlvmAtomicOrdering.Acquire : ord;
                    var pair = api.BuildCmpXchg(b, ptrVal, cmpVal, newVal, ord, failOrd);
                    var oldVal = api.BuildExtractValue(b, pair, 0);
                    StoreToPlace(nb, inst.Dst, oldVal, valTy, slotInfo, slotType, slotAllocas, ssaValues);
                }
                else
                {
                    var (val, valTy) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                    var op = aop switch
                    {
                        EilAtomicOp.Add => LlvmAtomicRmwBinOp.Add,
                        EilAtomicOp.Sub => LlvmAtomicRmwBinOp.Sub,
                        EilAtomicOp.And => LlvmAtomicRmwBinOp.And,
                        EilAtomicOp.Or => LlvmAtomicRmwBinOp.Or,
                        EilAtomicOp.Xor => LlvmAtomicRmwBinOp.Xor,
                        EilAtomicOp.Min => LlvmAtomicRmwBinOp.Min,
                        EilAtomicOp.Max => LlvmAtomicRmwBinOp.Max,
                        _ => LlvmAtomicRmwBinOp.Xchg
                    };
                    var res = api.BuildAtomicRmw(b, op, ptrVal, val, ord);
                    StoreToPlace(nb, inst.Dst, res, valTy, slotInfo, slotType, slotAllocas, ssaValues);
                }
                return false;
            }

            case EilOpCode.PtrOffset:
            {
                var (basePtr, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var (idxVal, _) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var elemTy = layout.ResolveToken(inst.Token);
                var gepTy = elemTy.IsZst ? nb.I8Ty : nb.Types.Resolve(elemTy.LlvmType);
                var res = api.BuildInBoundsGEP(b, gepTy, basePtr, [idxVal]);
                StoreToPlace(nb, inst.Dst, res, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.PtrDiff:
            {
                var (p1, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var (p2, _) = EvalOperand(nb, inst.Operands[1], slotInfo, slotType, slotAllocas, ssaValues);
                var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);
                var i1 = api.BuildPtrToInt(b, p1, sizeTy);
                var i2 = api.BuildPtrToInt(b, p2, sizeTy);
                var diff = api.BuildSub(b, i1, i2);
                int stride = Math.Max(1, layout.ResolveToken(inst.Token).Size);
                if (stride > 1)
                    diff = api.BuildSDiv(b, diff, api.ConstInt(sizeTy, (ulong)stride));
                StoreToPlace(nb, inst.Dst, diff, layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.OptSome:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var optTy = new LlvmTypeInfo($"{{ i1, {valTy.LlvmType} }}", 8 + valTy.Size, Math.Max(1, valTy.Align));
                var llvmOptTy = api.StructType(ctx, [nb.I1Ty, nb.Types.Resolve(valTy.LlvmType)]);
                var s0 = api.BuildInsertValue(b, api.ConstNull(llvmOptTy), api.ConstInt(nb.I1Ty, 1), 0);
                var s1 = api.BuildInsertValue(b, s0, val, 1);
                StoreToPlace(nb, inst.Dst, s1, optTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.OptIsSome:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                LlvmValueRef res;
                if (valTy.LlvmType.StartsWith("{ i1,", StringComparison.Ordinal))
                    res = api.BuildExtractValue(b, val, 0);
                else if (valTy.IsPointerLike)
                    res = api.BuildICmp(b, LlvmIntPredicate.Ne, val, api.ConstNull(nb.PtrTy));
                else
                    res = api.BuildICmp(b, LlvmIntPredicate.Ne, val, api.ConstNull(api.TypeOf(val)));
                StoreToPlace(nb, inst.Dst, res, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.OptUnwrap:
            {
                var (val, valTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                if (valTy.LlvmType.StartsWith("{ i1,", StringComparison.Ordinal))
                    StoreToPlace(nb, inst.Dst, api.BuildExtractValue(b, val, 1), layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                else
                    StoreToPlace(nb, inst.Dst, val, valTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.TypeOffsetOf:
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.Types.Resolve(layout.Target.SizeIntType), 0), layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.TypeTraitQuery:
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.I1Ty, 1), new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.TargetDefined:
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.I1Ty, activeDefines.Contains(module.GetUserString(inst.UserStringOffset)) ? 1UL : 0UL), new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.TypeToken:
            case EilOpCode.FuncToken:
            case EilOpCode.FieldToken:
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.I32Ty, inst.Token.Raw), new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, slotAllocas, ssaValues);
                return false;

            case EilOpCode.TypeSizeOf:
            {
                var t = layout.ResolveToken(inst.Token);
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.Types.Resolve(layout.Target.SizeIntType), (ulong)t.Size), layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.TypeAlignOf:
            case EilOpCode.TypeStrideOf:
            {
                var t = layout.ResolveToken(inst.Token);
                StoreToPlace(nb, inst.Dst, api.ConstInt(nb.Types.Resolve(layout.Target.SizeIntType), (ulong)t.Align), layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggDiscriminant:
            {
                if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                    (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                    !slotInfo.NeedsAlloca.Contains(inst.TargetPlace.VarIndex) &&
                    ssaValues.TryGetValue(inst.TargetPlace.VarIndex, out var sv))
                {
                    if (sv.Type.LlvmType.StartsWith('{'))
                    {
                        var tag = api.BuildExtractValue(b, sv.Value, 0);
                        if (api.GetTypeKind(api.TypeOf(tag)) == LlvmTypeKind.Integer && api.GetIntTypeWidth(api.TypeOf(tag)) != 32)
                            tag = api.BuildZExt(b, tag, nb.I32Ty);
                        StoreToPlace(nb, inst.Dst, tag, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, slotAllocas, ssaValues);
                        return false;
                    }
                    if (!sv.Type.IsPointerLike)
                    {
                        var tag = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, sv.Value, nb.I32Ty);
                        StoreToPlace(nb, inst.Dst, tag, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, slotAllocas, ssaValues);
                        return false;
                    }
                }
                var addr = ComputePlaceAddress(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                var targetTy = analyzer.ResolvePlaceType(inst.TargetPlace, slotType);
                var loadTagLlvmTy = nb.I32Ty;
                if (LlvmFunctionEmitter.TryParseTaggedEnum(targetTy, out string parsedTagTy, out _, out _, out _, out _, out _))
                    loadTagLlvmTy = nb.Types.Resolve(parsedTagTy);
                else if (targetTy.LlvmType is "i1" or "i8" or "i16" or "i32" or "i64" or "i128")
                    loadTagLlvmTy = nb.Types.Resolve(targetTy.LlvmType);
                var tagVal = api.BuildLoad(b, loadTagLlvmTy, addr);
                if (loadTagLlvmTy != nb.I32Ty)
                    tagVal = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, tagVal, nb.I32Ty);
                StoreToPlace(nb, inst.Dst, tagVal, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.AggDiscriminantSet:
            {
                var addr = ComputePlaceAddress(nb, inst.TargetPlace, slotInfo, slotType, slotAllocas, ssaValues);
                uint disc = inst.Token.Table == TableId.VariantDef && inst.Token.Row < module.Meta.VariantDefs.Length
                    ? module.Meta.VariantDefs[(int)inst.Token.Row].DiscriminantOrIndex
                    : 0;
                var tagTy = analyzer.ResolveEnumTagType(inst.Token);
                api.BuildStore(b, api.ConstInt(nb.Types.Resolve(tagTy.LlvmType), disc), addr);
                return false;
            }

            case EilOpCode.AggVariant:
            {
                uint disc = analyzer.ResolveVariantDiscriminant(inst.Token);
                if (inst.Operands.Length == 0 && analyzer.TryResolveScalarEnumType(inst.Token, out var scalarTy))
                {
                    StoreToPlace(nb, inst.Dst, api.ConstInt(nb.Types.Resolve(scalarTy.LlvmType), disc), scalarTy, slotInfo, slotType, slotAllocas, ssaValues);
                    return false;
                }
                var tagTy = analyzer.ResolveEnumTagType(inst.Token);
                (LlvmValueRef Value, LlvmTypeInfo Type)? payload = null;
                int payloadBytes = 8;
                int payloadAlign = 1;
                if (inst.Operands.Length > 0)
                {
                    var evaluated = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                    payload = evaluated;
                    if (!evaluated.Type.IsZst && evaluated.Type.Size > payloadBytes)
                        payloadBytes = evaluated.Type.Size;
                    if (!evaluated.Type.IsZst && evaluated.Type.Align > payloadAlign)
                        payloadAlign = evaluated.Type.Align;
                }
                var vTy = inst.Operands.Length == 1 && payload is { Type.IsZst: false } singlePay
                    ? TargetLayoutEngine.MakeTaggedPayloadLayout(singlePay.Type, tagTy)
                    : TargetLayoutEngine.MakeTaggedBufferLayout(tagTy, payloadBytes, payloadAlign);
                if (inst.Dst.RootKind == EilPlaceRootKind.Var &&
                    (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                    slotType.TryGetValue(inst.Dst.VarIndex, out var knownDstTy) &&
                    LlvmFunctionEmitter.TryParseTaggedEnum(knownDstTy, out string dstTagTy, out _, out bool dstIsRaw, out int dstTagSize, out int dstPayOff, out int dstPayAlign))
                {
                    if (dstIsRaw && knownDstTy.Size >= vTy.Size && dstPayOff >= dstTagSize && dstPayAlign >= payloadAlign)
                        vTy = knownDstTy;
                    else if (!dstIsRaw)
                    {
                        var llvmTyped = nb.Types.Resolve(knownDstTy.LlvmType);
                        var tv = api.BuildInsertValue(b, api.ConstNull(llvmTyped), api.ConstInt(nb.Types.Resolve(dstTagTy), disc), 0);
                        if (payload is { } pv && !pv.Type.IsZst)
                            tv = api.BuildInsertValue(b, tv, pv.Value, 1);
                        StoreToPlace(nb, inst.Dst, tv, knownDstTy, slotInfo, slotType, slotAllocas, ssaValues);
                        return false;
                    }
                }
                LlvmFunctionEmitter.TryParseTaggedEnum(vTy, out string vTagTy, out _, out _, out _, out int vPayOff, out int vPayAlign);
                var llvmVTy = nb.Types.Resolve(vTy.LlvmType);
                var cur = api.BuildInsertValue(b, api.ConstNull(llvmVTy), api.ConstInt(nb.Types.Resolve(vTagTy), disc), 0);
                if (payload is { } pVal && !pVal.Type.IsZst && pVal.Type.Size > 0)
                {
                    int availBytes = vTy.Size - vPayOff;
                    if (availBytes > 0)
                    {
                        var tmp = BuildEntryAlloca(nb, llvmVTy, (uint)Math.Max(1, vTy.Align));
                        api.BuildStore(b, cur, tmp);
                        var payPtr = api.BuildInBoundsGEP(b, nb.I8Ty, tmp, [api.ConstInt(nb.I64Ty, (ulong)vPayOff)]);
                        if (pVal.Type.Size <= availBytes)
                        {
                            var paySt = api.BuildStore(b, pVal.Value, payPtr);
                            api.SetAlignment(paySt, (uint)Math.Min(vPayAlign, Math.Max(1, pVal.Type.Align)));
                        }
                        else
                        {
                            var pBuf = BuildEntryAlloca(nb, api.TypeOf(pVal.Value), (uint)Math.Max(1, pVal.Type.Align));
                            api.BuildStore(b, pVal.Value, pBuf);
                            var (mcFn, mcTy) = GetMemcpyFn(nb);
                            api.BuildCall(b, mcTy, mcFn, [payPtr, pBuf, api.ConstInt(nb.I64Ty, (ulong)availBytes), api.ConstInt(nb.I1Ty, 0)]);
                        }
                        cur = api.BuildLoad(b, llvmVTy, tmp);
                    }
                }
                StoreToPlace(nb, inst.Dst, cur, vTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CmpIsNull:
            {
                var (val, ty) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var res = ty.IsPointerLike
                    ? api.BuildICmp(b, LlvmIntPredicate.Eq, val, api.ConstNull(nb.PtrTy))
                    : api.BuildICmp(b, LlvmIntPredicate.Eq, val, api.ConstNull(api.TypeOf(val)));
                StoreToPlace(nb, inst.Dst, res, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CastPtr:
            {
                var (val, _) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                StoreToPlace(nb, inst.Dst, val, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CastPtrInt:
            {
                var (val, ty) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);
                if (ty.IsPointerLike)
                    StoreToPlace(nb, inst.Dst, api.BuildPtrToInt(b, val, sizeTy), layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                else
                    StoreToPlace(nb, inst.Dst, api.BuildIntToPtr(b, val, nb.PtrTy), layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.CastBit:
            {
                var (val, srcTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
                var dstTy = layout.ResolveToken(inst.Token);
                var llvmDst = nb.Types.Resolve(dstTy.LlvmType);
                var res = CoerceValueToType(nb, val, srcTy, dstTy, llvmDst);
                StoreToPlace(nb, inst.Dst, res, dstTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }

            case EilOpCode.Call:
            case EilOpCode.CallExtern:
            case EilOpCode.TailCall:
                return EmitCall(nb, fn, inst, slotInfo, slotType, slotAllocas, ssaValues, diagCtx);

            default:
                diagnostics.Add(new Eil2LlvmIrDiagnostic(
                    DiagnosticCodes.IrVerificationFailed, DiagnosticSeverity.Warning,
                    $"Unimplemented opcode '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}' in native emitter.", diagCtx));
                return false;
        }
    }

    private void EmitArrayAggregate(
        LlvmNativeBuilder nb,
        LlvmValueRef fn,
        EilInstruction inst,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;
        var arrTy = !inst.Token.IsNull ? layout.ResolveToken(inst.Token) : LlvmTypeInfo.Void();
        if (arrTy.IsZst || !arrTy.LlvmType.StartsWith('['))
            arrTy = analyzer.ResolvePlaceType(inst.Dst, slotType);
        if (arrTy.IsZst || !arrTy.LlvmType.StartsWith('['))
            return;

        int xIdx = arrTy.LlvmType.IndexOf(" x ", StringComparison.Ordinal);
        if (xIdx <= 1 || !int.TryParse(arrTy.LlvmType.AsSpan(1, xIdx - 1).Trim(), out int total) || total <= 0)
            return;

        var llvmArrTy = nb.Types.Resolve(arrTy.LlvmType);
        if (inst.OpCode == EilOpCode.AggArrayRepeat && inst.Operands.Length >= 1)
        {
            var (fillVal, fillTy) = EvalOperand(nb, inst.Operands[0], slotInfo, slotType, slotAllocas, ssaValues);
            if (fillTy.IsZst) return;
            if (total <= 16)
            {
                var cur = api.GetUndef(llvmArrTy);
                for (uint i = 0; i < (uint)total; i++)
                    cur = api.BuildInsertValue(b, cur, fillVal, i);
                StoreToPlace(nb, inst.Dst, cur, arrTy, slotInfo, slotType, slotAllocas, ssaValues);
                return;
            }
            var bufPtr = BuildEntryAlloca(nb, llvmArrTy);
            var elemTy = nb.Types.Resolve(fillTy.LlvmType);
            EmitFillLoop(nb, fn, bufPtr, elemTy, fillVal, 0, total);
            StoreToPlace(nb, inst.Dst, api.BuildLoad(b, llvmArrTy, bufPtr), arrTy, slotInfo, slotType, slotAllocas, ssaValues);
            return;
        }

        int explicitCount = inst.OpCode == EilOpCode.AggArrayWith ? Math.Max(0, inst.Operands.Length - 1) : inst.Operands.Length;
        bool hasFill = inst.OpCode == EilOpCode.AggArrayWith && inst.Operands.Length > 0;
        var (withVal, withTy) = hasFill
            ? EvalOperand(nb, inst.Operands[^1], slotInfo, slotType, slotAllocas, ssaValues)
            : (default, LlvmTypeInfo.Void());

        if (total <= 16)
        {
            var cur = api.GetUndef(llvmArrTy);
            for (int i = 0; i < Math.Min(explicitCount, total); i++)
            {
                var (ev, et) = EvalOperand(nb, inst.Operands[i], slotInfo, slotType, slotAllocas, ssaValues);
                if (!et.IsZst)
                    cur = api.BuildInsertValue(b, cur, ev, (uint)i);
            }
            if (hasFill && !withTy.IsZst)
            {
                for (int i = explicitCount; i < total; i++)
                    cur = api.BuildInsertValue(b, cur, withVal, (uint)i);
            }
            StoreToPlace(nb, inst.Dst, cur, arrTy, slotInfo, slotType, slotAllocas, ssaValues);
            return;
        }

        var arrBuf = BuildEntryAlloca(nb, llvmArrTy);
        for (int i = 0; i < Math.Min(explicitCount, total); i++)
        {
            var (ev, et) = EvalOperand(nb, inst.Operands[i], slotInfo, slotType, slotAllocas, ssaValues);
            if (!et.IsZst)
            {
                var ep = api.BuildInBoundsGEP(b, nb.Types.Resolve(et.LlvmType), arrBuf, [api.ConstInt(nb.I64Ty, (ulong)i)]);
                api.BuildStore(b, ev, ep);
            }
        }
        if (hasFill && !withTy.IsZst && explicitCount < total)
            EmitFillLoop(nb, fn, arrBuf, nb.Types.Resolve(withTy.LlvmType), withVal, explicitCount, total);
        StoreToPlace(nb, inst.Dst, api.BuildLoad(b, llvmArrTy, arrBuf), arrTy, slotInfo, slotType, slotAllocas, ssaValues);
    }

    private void EmitFillLoop(LlvmNativeBuilder nb, LlvmValueRef fn, LlvmValueRef bufPtr, LlvmTypeRef elemTy, LlvmValueRef fillVal, int startIdx, int total)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;
        var idxPtr = BuildEntryAlloca(nb, nb.I64Ty);
        api.BuildStore(b, api.ConstInt(nb.I64Ty, (ulong)startIdx), idxPtr);
        var bbCond = api.AppendBasicBlock(ctx, fn, "arr_cond");
        var bbBody = api.AppendBasicBlock(ctx, fn, "arr_body");
        var bbDone = api.AppendBasicBlock(ctx, fn, "arr_done");
        api.BuildBr(b, bbCond);

        api.PositionAtEnd(b, bbCond);
        var cur = api.BuildLoad(b, nb.I64Ty, idxPtr);
        var cmp = api.BuildICmp(b, LlvmIntPredicate.Ult, cur, api.ConstInt(nb.I64Ty, (ulong)total));
        api.BuildCondBr(b, cmp, bbBody, bbDone);

        api.PositionAtEnd(b, bbBody);
        var ep = api.BuildInBoundsGEP(b, elemTy, bufPtr, [cur]);
        api.BuildStore(b, fillVal, ep);
        api.BuildStore(b, api.BuildAdd(b, cur, api.ConstInt(nb.I64Ty, 1)), idxPtr);
        api.BuildBr(b, bbCond);

        api.PositionAtEnd(b, bbDone);
    }

    private bool EmitCall(
        LlvmNativeBuilder nb,
        LlvmValueRef fn,
        EilInstruction inst,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues,
        string diagCtx)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var args = EvalOperands(nb, inst.Operands, 0, slotInfo, slotType, slotAllocas, ssaValues);

        // 1. Canonical IntrinsicBinding op
        uint opId = EilIntrinsicOps.None;
        bool isIntrinsic = graph is not null
            ? graph.TryResolveIntrinsicOp(module, inst.Token, out opId)
            : module.IntrinsicOpByTarget.TryGetValue(inst.Token, out opId) && opId != EilIntrinsicOps.None;
        if (isIntrinsic && opId != EilIntrinsicOps.None)
        {
            var retTy = analyzer.ResolvePlaceType(inst.Dst, slotType);
            if (graph is not null && graph.TryResolveFunc(module, inst.Token, out var intrRf, args.Count))
            {
                var iLayout = new TargetLayoutEngine(layout.Target, intrRf.Module, graph);
                var iSig = iLayout.ResolveFuncSignature(intrRf.FuncRow);
                retTy = iSig.ReturnType;
                CoerceBinaryIntrinsicArgs(nb, opId, args, iSig);
            }
            bool isNever = retTy.IsNever || opId is EilIntrinsicOps.SysExit or EilIntrinsicOps.SysTrap;
            if (intrinsics.TryEmitCall(nb, opId, !retTy.IsZst && !isNever, retTy, args, diagCtx, out var resVal, out var emittedTy))
            {
                if (isNever) return true;
                if (!retTy.IsZst && !resVal.IsNull)
                    StoreToPlace(nb, inst.Dst, resVal, emittedTy, slotInfo, slotType, slotAllocas, ssaValues);
                return false;
            }
        }

        // 2. Direct FuncDef resolution + zero-body compiler intrinsics
        string calleeName;
        LlvmFuncSignature calleeSig;
        if (graph is not null && graph.TryResolveFunc(module, inst.Token, out var rf, args.Count))
        {
            var calleeEnv = GenericEnv.DecodeMethodSpec(module, graph, inst.Token, genericEnv);
            var effEnv = calleeEnv ?? genericEnv;

            if (rf.Row.Flags.HasFlag(FuncFlags.Intrinsic) && !rf.Module.TryGetBody(rf.FuncRow, out _))
            {
                string fnSimple = rf.Module.GetString(rf.Row.NameStr);
                string ownerSimple = rf.Row.Owner.Table == TableId.TypeDef ? rf.Module.GetTypeName(rf.Row.Owner) : string.Empty;
                if (TryEmitZeroBodyIntrinsic(nb, fn, inst, fnSimple, ownerSimple, effEnv, args, slotInfo, slotType, slotAllocas, ssaValues))
                    return false;
            }

            if (rf.Row.Owner.Table == TableId.TypeDef &&
                rf.Row.Owner.Row < rf.Module.Meta.TypeDefs.Length &&
                rf.Module.Meta.TypeDefs[(int)rf.Row.Owner.Row].TypeKind == TypeKind.Trait)
            {
                bool resolvedStatic = false;
                ResolvedTypeArg? recvHint = null;
                if (inst.Operands.Length > 0 &&
                    inst.Operands[0].Kind is EilOperandKind.Copy or EilOperandKind.Move &&
                    inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                    (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                    analyzer.currentSlotResolvedTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var hint))
                {
                    recvHint = hint;
                }
                if ((effEnv is not null || recvHint is not null) &&
                    (effEnv ?? new GenericEnv(Array.Empty<ResolvedTypeArg>())).TryResolveTraitMethod(rf, graph, recvHint, out var implRf, out var implEnv))
                {
                    rf = implRf;
                    if (implEnv is not null) calleeEnv = implEnv;
                    resolvedStatic = true;
                    if (graph.TryResolveIntrinsicOp(rf.Module, rf.Token, out uint traitOpId))
                    {
                        var tLayout = new TargetLayoutEngine(layout.Target, rf.Module, graph);
                        var tSig = tLayout.ResolveFuncSignature(rf.FuncRow);
                        CoerceBinaryIntrinsicArgs(nb, traitOpId, args, tSig);
                        bool tNever = tSig.ReturnType.IsNever || traitOpId is EilIntrinsicOps.SysExit or EilIntrinsicOps.SysTrap;
                        if (intrinsics.TryEmitCall(nb, traitOpId, !tSig.ReturnType.IsZst && !tNever, tSig.ReturnType, args, diagCtx, out var tRes, out var tEmitted))
                        {
                            if (tNever) return true;
                            if (!tSig.ReturnType.IsZst && !tRes.IsNull)
                                StoreToPlace(nb, inst.Dst, tRes, tEmitted, slotInfo, slotType, slotAllocas, ssaValues);
                            return false;
                        }
                    }
                }
                if (!resolvedStatic && args.Count > 0 && args[0].Type.IsPointerLike && !args[0].Type.IsDyn)
                {
                    string traitOwnerName = rf.Row.Owner.Table == TableId.TypeDef ? rf.Module.GetTypeName(rf.Row.Owner) : string.Empty;
                    if (traitOwnerName is "Callable" or "CallableMut" or "CallableOnce" or "Std::Callable" or "Std::CallableMut" or "Std::CallableOnce")
                    {
                        var fnHint = recvHint is { Kind: ResolvedTypeArgKind.Function }
                            ? recvHint
                            : (effEnv is not null ? Array.Find(effEnv.TypeArgs, a => a.Kind == ResolvedTypeArgKind.Function) : null);
                        if (fnHint is not null)
                        {
                            var fnRetTy = fnHint.Element is not null ? layout.ResolveTypeArg(fnHint.Element) : LlvmTypeInfo.Void();
                            var pTypes = new List<LlvmTypeRef>(Math.Max(0, args.Count - 1));
                            var pVals = new List<LlvmValueRef>(Math.Max(0, args.Count - 1));
                            for (int i = 1; i < args.Count; i++)
                            {
                                if (args[i].Type.IsZst) continue;
                                pTypes.Add(api.TypeOf(args[i].Value));
                                pVals.Add(args[i].Value);
                            }
                            var llvmRetTy = fnRetTy.IsZst || fnRetTy.IsNever ? nb.VoidTy : nb.Types.Resolve(fnRetTy.LlvmType);
                            var fnTy = api.FunctionType(llvmRetTy, pTypes.ToArray());
                            var res = api.BuildCall(b, fnTy, args[0].Value, pVals.ToArray());
                            if (fnRetTy.IsNever)
                            {
                                api.BuildUnreachable(b);
                                return true;
                            }
                            if (!fnRetTy.IsZst)
                                StoreToPlace(nb, inst.Dst, res, fnRetTy, slotInfo, slotType, slotAllocas, ssaValues);
                            return false;
                        }
                    }
                }
                if (!resolvedStatic && vtables is not null && args.Count > 0)
                {
                    int slot = vtables.ResolveTraitSlot(rf.Module, rf.Token);
                    var tLayout = new TargetLayoutEngine(layout.Target, rf.Module, graph);
                    var tSig = tLayout.ResolveFuncSignature(rf.FuncRow, effEnv?.TypeArgs);
                    EmitDynCallCore(nb, args[0].Value, args[0].Type, rf.Row.Owner, slot, args.Count > 1 ? args.GetRange(1, args.Count - 1) : [], tSig.ReturnType, inst.Dst, slotInfo, slotType, slotAllocas, ssaValues);
                    return tSig.ReturnType.IsNever;
                }
            }

            var rfLayout = ReferenceEquals(rf.Module, module) ? layout : new TargetLayoutEngine(layout.Target, rf.Module, graph);
            bool ownerIsGenericType = rf.Row.Owner.Table == TableId.TypeDef &&
                                      rf.Row.Owner.Row < rf.Module.Meta.TypeDefs.Length &&
                                      rf.Module.Meta.TypeDefs[(int)rf.Row.Owner.Row].Flags.HasFlag(TypeFlags.IsGenericDef);
            bool isOpenTarget = rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                                rf.Row.Owner.Table == TableId.ExtensionDef ||
                                ownerIsGenericType ||
                                (rf.Module.TryGetBody(rf.FuncRow, out var rfBody) && rfBody is not null && rfBody.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
            var callSpecEnv = isOpenTarget && calleeEnv is not null && !calleeEnv.IsEmpty ? calleeEnv : null;
            calleeName = callSpecEnv is not null ? callSpecEnv.FormatMangled(rf.LlvmName) : rf.LlvmName;
            calleeSig = rfLayout.ResolveFuncSignature(rf.FuncRow, callSpecEnv?.TypeArgs);

            if (!rf.Row.Flags.HasFlag(FuncFlags.Extern) && rf.Module.TryGetBody(rf.FuncRow, out _))
            {
                if (callSpecEnv is not null && !callSpecEnv.IsEmpty && onSpecReferenced is not null)
                    onSpecReferenced(rf, callSpecEnv);
                else
                    onFuncReferenced?.Invoke(rf);
            }
        }
        else if (inst.Token.Table == TableId.FuncDef && inst.Token.Row < module.Meta.FuncDefs.Length)
        {
            calleeName = module.GetFullFuncLlvmName((int)inst.Token.Row);
            calleeSig = layout.ResolveFuncSignature((int)inst.Token.Row);
        }
        else
        {
            calleeName = LlvmIrBuilder.SanitizeId(module.GetFuncName(inst.Token));
            calleeSig = new LlvmFuncSignature(LlvmTypeInfo.Void(), []);
        }

        // Build call argument list with ABI coercions.
        var llvmArgs = new List<LlvmValueRef>(args.Count);
        var llvmParamTys = new List<LlvmTypeRef>(args.Count);
        int sigIdx = 0;
        for (int ai = 0; ai < args.Count; ai++)
        {
            var (v, t) = args[ai];
            while (sigIdx < calleeSig.ParamTypes.Length && calleeSig.ParamTypes[sigIdx].IsZst)
                sigIdx++;
            if (calleeSig.ParamTypes.Length > 0 && !calleeSig.IsVarArgs && sigIdx >= calleeSig.ParamTypes.Length)
                break;
            if (sigIdx < calleeSig.ParamTypes.Length)
            {
                var expTy = calleeSig.ParamTypes[sigIdx];
                if (LlvmFunctionEmitter.TryParseTaggedEnum(t, out _, out _, out _, out _, out _, out _) && expTy.LlvmType is "i8" or "i16" or "i32" or "i64")
                {
                    v = api.BuildExtractValue(b, v, 0);
                    v = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, v, nb.Types.Resolve(expTy.LlvmType));
                    t = expTy;
                }
                else if (t.LlvmType.StartsWith('i') && expTy.LlvmType.StartsWith('i') && t.LlvmType != expTy.LlvmType)
                {
                    v = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, v, nb.Types.Resolve(expTy.LlvmType));
                    t = expTy;
                }
                else if (t.IsSlice && expTy.IsPointerLike)
                {
                    var spill = BuildEntryAlloca(nb, nb.Types.Resolve(t.LlvmType), (uint)Math.Max(1, t.Align));
                    api.BuildStore(b, v, spill);
                    v = spill;
                    t = expTy;
                }
                else if (t.IsPointerLike && expTy.IsSlice)
                {
                    v = api.BuildLoad(b, nb.Types.Resolve(expTy.LlvmType), v);
                    t = expTy;
                }
                sigIdx++;
            }
            llvmArgs.Add(v);
            llvmParamTys.Add(api.TypeOf(v));
        }

        bool isVoid = calleeSig.ReturnType.IsZst || calleeSig.ReturnType.IsNever;
        var retLlvmTy = isVoid ? nb.VoidTy : nb.Types.Resolve(calleeSig.ReturnType.LlvmType);
        var (calleeFn, calleeFnTy) = nb.GetOrAddFunction(calleeName, retLlvmTy, llvmParamTys.ToArray(), calleeSig.IsVarArgs, LlvmNativeTypeResolver.MapCallingConv(calleeSig.CallingConv));
        var callInst = api.BuildCall(b, calleeFnTy, calleeFn, llvmArgs.ToArray());
        if (inst.OpCode == EilOpCode.TailCall)
            api.SetTailCall(callInst, true);

        if (calleeSig.ReturnType.IsNever)
        {
            api.BuildUnreachable(b);
            return true;
        }
        if (isVoid)
        {
            if (inst.OpCode == EilOpCode.TailCall)
            {
                api.BuildRetVoid(b);
                return true;
            }
            return false;
        }
        if (inst.OpCode == EilOpCode.TailCall)
        {
            api.BuildRet(b, callInst);
            return true;
        }
        StoreToPlace(nb, inst.Dst, callInst, calleeSig.ReturnType, slotInfo, slotType, slotAllocas, ssaValues);
        return false;
    }

    private bool TryEmitZeroBodyIntrinsic(
        LlvmNativeBuilder nb,
        LlvmValueRef fn,
        EilInstruction inst,
        string fnSimple,
        string ownerSimple,
        GenericEnv? effEnv,
        List<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;
        var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);

        if (ownerSimple == "Metadata" && fnSimple is "SizeOf" or "AlignOf" or "Size" or "Align" && effEnv is not null)
        {
            if (effEnv.TryGetMetadataSizeAlign(layout.Target, graph, out int metaSize, out int metaAlign))
            {
                int val = fnSimple is "SizeOf" or "Size" ? metaSize : metaAlign;
                StoreToPlace(nb, inst.Dst, api.ConstInt(sizeTy, (ulong)val), layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            if (fnSimple is "Size" or "Align" && args.Count >= 1 && effEnv.TypeArgs.Length > 0 &&
                effEnv.TypeArgs[0].TryGetBaseNominal(out var metaNom) && metaNom.Row.TypeKind == TypeKind.Trait)
            {
                var fat = args[0].Type.LlvmType == layout.DynType.LlvmType
                    ? args[0].Value
                    : api.BuildLoad(b, nb.Types.Resolve(layout.DynType.LlvmType), args[0].Value);
                var vtPtr = ExtractDynField(nb, fat, layout.DynType, 1);
                var tiPtr = api.BuildLoad(b, nb.PtrTy, vtPtr);
                var fPtr = api.BuildInBoundsGEP(b, nb.I8Ty, tiPtr, [api.ConstInt(nb.I64Ty, fnSimple == "Size" ? 8UL : 16UL)]);
                var fVal = api.BuildLoad(b, sizeTy, fPtr);
                StoreToPlace(nb, inst.Dst, fVal, layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
        }

        if ((ownerSimple == "TypeInfo" && fnSimple == "Of") || fnSimple == "GetTypeInfo")
        {
            var tiPtrVal = api.ConstNull(nb.PtrTy);
            if (args.Count >= 1 && (args[0].Type.IsDyn || args[0].Type.LlvmType == layout.DynType.LlvmType))
            {
                var vtPtr = ExtractDynField(nb, args[0].Value, layout.DynType, 1);
                tiPtrVal = api.BuildLoad(b, nb.PtrTy, vtPtr);
                api.SetAlignment(tiPtrVal, (uint)layout.Target.PointerBytes);
            }
            else if (fnSimple == "GetTypeInfo" && args.Count >= 1 && args[0].Type.IsPointerLike &&
                     effEnv is { TypeArgs.Length: > 0 } &&
                     effEnv.TypeArgs[0].TryGetBaseNominal(out var tiNom) && tiNom.Row.TypeKind == TypeKind.Class)
            {
                var vtPtr = api.BuildLoad(b, nb.PtrTy, args[0].Value);
                api.SetAlignment(vtPtr, (uint)layout.Target.PointerBytes);
                tiPtrVal = api.BuildLoad(b, nb.PtrTy, vtPtr);
                api.SetAlignment(tiPtrVal, (uint)layout.Target.PointerBytes);
            }
            else if (vtables is not null && effEnv is { TypeArgs.Length: > 0 })
            {
                string? sym = effEnv.TypeArgs[0].TryGetBaseNominal(out var staticNom) && effEnv.TypeArgs[0].Kind == ResolvedTypeArgKind.Nominal
                    ? vtables.GetTypeInfoSymbol(staticNom.Module, staticNom.Token)
                    : vtables.GetOrCreateSyntheticTypeInfo(effEnv.TypeArgs[0]);
                if (sym is not null)
                {
                    var tiStructTy = nb.Types.TryResolveCached("%__eisho_TypeInfo", out var exTi)
                        ? exTi
                        : nb.DefineNamedStruct("__eisho_TypeInfo", [nb.I64Ty, nb.I64Ty, nb.I64Ty, nb.PtrTy]);
                    tiPtrVal = nb.GetOrAddGlobal(StripAt(sym), tiStructTy, LlvmLinkage.Internal);
                }
            }
            StoreToPlace(nb, inst.Dst, tiPtrVal, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (TryEmitReflectionIntrinsic(nb, fn, inst, fnSimple, args, slotInfo, slotType, slotAllocas, ssaValues))
            return true;
        if (TryEmitAtomicIntrinsic(nb, inst, fnSimple, args, slotInfo, slotType, slotAllocas, ssaValues))
            return true;

        if (fnSimple is "Arrow" or "ArrowMut" && args.Count >= 1)
        {
            bool srcIsDirect = inst.Operands.Length > 0 && inst.Operands[0].Kind != EilOperandKind.Const &&
                               inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                               analyzer.currentDirectRefVars.Contains(inst.Operands[0].Place.VarIndex);
            bool srcIsPtrToThin = inst.Operands.Length > 0 && inst.Operands[0].Kind != EilOperandKind.Const &&
                                  inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                  analyzer.currentPtrToThinPtrVars.Contains(inst.Operands[0].Place.VarIndex);
            bool isRawIndir = ownerSimple is "Pointer" or "MutablePointer" || (ownerSimple is "Reference" or "MutableReference" or "OutReference" && srcIsPtrToThin);
            if (!srcIsDirect && isRawIndir && args[0].Type.IsPointerLike)
            {
                var derefVal = api.BuildLoad(b, nb.PtrTy, args[0].Value);
                StoreToPlace(nb, inst.Dst, derefVal, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
                if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                    analyzer.currentDirectRefVars.Add(inst.Dst.VarIndex);
                return true;
            }
            StoreToPlace(nb, inst.Dst, args[0].Value, args[0].Type, slotInfo, slotType, slotAllocas, ssaValues);
            if (srcIsDirect && inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                analyzer.currentDirectRefVars.Add(inst.Dst.VarIndex);
            return true;
        }

        if (fnSimple is "FromRawParts" or "FromRawPartsMut" && args.Count >= 2)
        {
            var lenSz = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[1].Value, args[1].Type, sizeTy);
            var sTy = nb.Types.Resolve(layout.SliceType.LlvmType);
            var s0 = api.BuildInsertValue(b, api.GetPoison(sTy), args[0].Value, 0);
            var s1 = api.BuildInsertValue(b, s0, lenSz, 1);
            StoreToPlace(nb, inst.Dst, s1, layout.SliceType, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple is "PtrByteOffset" or "PtrByteOffsetMut" && args.Count >= 2)
        {
            var off = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[1].Value, args[1].Type, sizeTy);
            StoreToPlace(nb, inst.Dst, api.BuildInBoundsGEP(b, nb.I8Ty, args[0].Value, [off]), layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple is "PtrFromAddress" or "PtrFromAddressMut" && args.Count >= 1)
        {
            var p = args[0].Type.IsPointerLike
                ? args[0].Value
                : api.BuildIntToPtr(b, LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[0].Value, args[0].Type, sizeTy), nb.PtrTy);
            StoreToPlace(nb, inst.Dst, p, layout.PtrType, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple == "Uninit")
        {
            var retTy = inst.Dst.RootKind == EilPlaceRootKind.Var && slotType.TryGetValue(inst.Dst.VarIndex, out var rt) ? rt : layout.PtrType;
            if (!retTy.IsZst)
                StoreToPlace(nb, inst.Dst, api.GetUndef(nb.Types.Resolve(retTy.LlvmType)), retTy, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple == "WriteUninit" && args.Count >= 2)
        {
            if (!args[1].Type.IsZst)
                api.BuildStore(b, args[1].Value, args[0].Value);
            return true;
        }

        if (fnSimple == "PtrRead" && args.Count >= 1)
        {
            var retTy = analyzer.ResolvePlaceType(inst.Dst, slotType);
            if (!retTy.IsZst)
                StoreToPlace(nb, inst.Dst, api.BuildLoad(b, nb.Types.Resolve(retTy.LlvmType), args[0].Value), retTy, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple is "ReinterpAs" or "Transmute" && args.Count == 1)
        {
            var dstTy = analyzer.ResolvePlaceType(inst.Dst, slotType);
            if (!dstTy.IsZst)
                StoreToPlace(nb, inst.Dst, CoerceValueToType(nb, args[0].Value, args[0].Type, dstTy, nb.Types.Resolve(dstTy.LlvmType)), dstTy, slotInfo, slotType, slotAllocas, ssaValues);
            return true;
        }

        if (fnSimple == "DropInPlace" && args.Count >= 1 && effEnv is { TypeArgs.Length: > 0 })
        {
            TryEmitDropForResolvedType(nb, args[0].Value, effEnv.TypeArgs[0], []);
            return true;
        }

        if (fnSimple is "MemoryCopy" or "MemoryMove" && args.Count >= 3)
        {
            var len64 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[2].Value, args[2].Type, nb.I64Ty);
            var (mFn, mTy) = fnSimple == "MemoryMove" ? GetMemmoveFn(nb) : GetMemcpyFn(nb);
            api.BuildCall(b, mTy, mFn, [args[0].Value, args[1].Value, len64, api.ConstInt(nb.I1Ty, 0)]);
            return true;
        }

        if (fnSimple == "MemorySet" && args.Count >= 3)
        {
            var val8 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[1].Value, args[1].Type, nb.I8Ty);
            var len64 = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[2].Value, args[2].Type, nb.I64Ty);
            var (mFn, mTy) = GetMemsetFn(nb);
            api.BuildCall(b, mTy, mFn, [args[0].Value, val8, len64, api.ConstInt(nb.I1Ty, 0)]);
            return true;
        }

        return false;
    }

    private bool TryEmitReflectionIntrinsic(
        LlvmNativeBuilder nb,
        LlvmValueRef fn,
        EilInstruction inst,
        string fnSimple,
        List<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        if (!fnSimple.StartsWith("Reflection", StringComparison.Ordinal))
            return false;

        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;
        var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);
        onReflectionReferenced?.Invoke();

        switch (fnSimple)
        {
            case "ReflectionModuleCount":
            {
                var lenG = nb.GetOrAddGlobal("__eisho_reflect_modules_len", sizeTy, LlvmLinkage.Internal);
                var cnt = api.BuildLoad(b, sizeTy, lenG);
                api.SetAlignment(cnt, (uint)layout.Target.PointerBytes);
                StoreToPlace(nb, inst.Dst, cnt, layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            case "ReflectionModuleInfoPtrAt" when args.Count >= 1:
            {
                var idx = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[0].Value, args[0].Type, sizeTy);
                var lenG = nb.GetOrAddGlobal("__eisho_reflect_modules_len", sizeTy, LlvmLinkage.Internal);
                var modsG = nb.GetOrAddGlobal("__eisho_reflect_modules", nb.PtrTy, LlvmLinkage.Internal);
                var len = api.BuildLoad(b, sizeTy, lenG);
                api.SetAlignment(len, (uint)layout.Target.PointerBytes);
                var inBounds = api.BuildICmp(b, LlvmIntPredicate.Ult, idx, len);
                var bbHit = api.AppendBasicBlock(ctx, fn, "rmod_hit");
                var bbMiss = api.AppendBasicBlock(ctx, fn, "rmod_miss");
                var bbDone = api.AppendBasicBlock(ctx, fn, "rmod_done");
                api.BuildCondBr(b, inBounds, bbHit, bbMiss);

                api.PositionAtEnd(b, bbHit);
                var modTy = nb.Types.Resolve("%__eisho_ModuleInfo");
                var gep = api.BuildInBoundsGEP(b, modTy, modsG, [idx]);
                var asInt = api.BuildPtrToInt(b, gep, sizeTy);
                api.BuildBr(b, bbDone);

                api.PositionAtEnd(b, bbMiss);
                api.BuildBr(b, bbDone);

                api.PositionAtEnd(b, bbDone);
                var phi = api.BuildPhi(b, sizeTy);
                api.AddIncoming(phi, [asInt, api.ConstInt(sizeTy, 0)], [bbHit, bbMiss]);
                StoreToPlace(nb, inst.Dst, phi, layout.SizeIntType, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            case "ReflectionLookupName":
            case "ReflectionLookupFullName":
            case "ReflectionLookupNamespace":
            case "ReflectionLookupKind":
            case "ReflectionLookupFields":
            case "ReflectionLookupMethods":
            case "ReflectionLookupTypeById":
            {
                if (args.Count < 1) return false;
                int fieldIdx = fnSimple switch
                {
                    "ReflectionLookupTypeById" => 1,
                    "ReflectionLookupName" => 2,
                    "ReflectionLookupFullName" => 3,
                    "ReflectionLookupNamespace" => 4,
                    "ReflectionLookupKind" => 5,
                    "ReflectionLookupFields" => 6,
                    _ => 7
                };
                bool isKind = fnSimple == "ReflectionLookupKind";
                bool isOptType = fnSimple == "ReflectionLookupTypeById";
                var optTagTy = layout.GetOptionalTagType();
                var optTypeLayout = TargetLayoutEngine.MakeTaggedPayloadLayout(layout.PtrType, optTagTy);
                var dstTy = isKind
                    ? new LlvmTypeInfo("i8", 1, 1)
                    : isOptType
                        ? optTypeLayout
                        : layout.SliceType;
                var llvmDstTy = nb.Types.Resolve(dstTy.LlvmType);
                var (findFn, findTy) = nb.GetOrAddFunction("__eisho_rt_find_type_reflect", nb.PtrTy, [nb.I64Ty]);
                var rec = api.BuildCall(b, findTy, findFn, [LlvmNativeIntrinsicLowerer.CoerceToInt(nb, args[0].Value, args[0].Type, nb.I64Ty)]);
                var isHit = api.BuildICmp(b, LlvmIntPredicate.Ne, rec, api.ConstNull(nb.PtrTy));
                var bbHit = api.AppendBasicBlock(ctx, fn, "refl_hit");
                var bbMiss = api.AppendBasicBlock(ctx, fn, "refl_miss");
                var bbDone = api.AppendBasicBlock(ctx, fn, "refl_done");
                api.BuildCondBr(b, isHit, bbHit, bbMiss);

                api.PositionAtEnd(b, bbHit);
                var trTy = nb.Types.Resolve("%__eisho_TypeReflect");
                var fp = api.BuildInBoundsGEP(b, trTy, rec, [api.ConstInt(nb.I32Ty, 0), api.ConstInt(nb.I32Ty, (ulong)fieldIdx)]);
                LlvmValueRef hitVal;
                if (isOptType)
                {
                    var tiPtr = api.BuildLoad(b, nb.PtrTy, fp);
                    api.SetAlignment(tiPtr, (uint)layout.Target.PointerBytes);
                    hitVal = api.BuildInsertValue(b, api.ConstNull(llvmDstTy), tiPtr, 1);
                }
                else
                {
                    hitVal = api.BuildLoad(b, llvmDstTy, fp);
                    api.SetAlignment(hitVal, (uint)(isKind ? 1 : layout.Target.PointerBytes));
                }
                api.BuildBr(b, bbDone);

                api.PositionAtEnd(b, bbMiss);
                var missVal = isOptType
                    ? api.BuildInsertValue(b, api.ConstNull(llvmDstTy), api.ConstInt(nb.Types.Resolve(optTagTy.LlvmType), 1), 0)
                    : api.ConstNull(llvmDstTy);
                api.BuildBr(b, bbDone);

                api.PositionAtEnd(b, bbDone);
                var phi = api.BuildPhi(b, llvmDstTy);
                api.AddIncoming(phi, [hitVal, missVal], [bbHit, bbMiss]);
                StoreToPlace(nb, inst.Dst, phi, dstTy, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            default:
                return false;
        }
    }

    private List<(LlvmValueRef Value, LlvmTypeInfo Type)> EvalOperands(
        LlvmNativeBuilder nb,
        EilOperand[] ops,
        int start,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var list = new List<(LlvmValueRef, LlvmTypeInfo)>(Math.Max(0, ops.Length - start));
        for (int i = start; i < ops.Length; i++)
            list.Add(EvalOperand(nb, ops[i], slotInfo, slotType, slotAllocas, ssaValues));
        return list;
    }

    private (LlvmValueRef Value, LlvmTypeInfo Type) EvalOperand(
        LlvmNativeBuilder nb,
        EilOperand op,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        if (op.Kind == EilOperandKind.Const)
            return EvalConst(nb, op.Const);

        var place = op.Place;
        if (place.RootKind == EilPlaceRootKind.Var && (place.Projections is null || place.Projections.Length == 0))
        {
            if (ssaValues.TryGetValue(place.VarIndex, out var ssa))
                return ssa;
            var ty = slotType.TryGetValue(place.VarIndex, out var st) ? st : layout.PtrType;
            if (ty.IsZst || !slotAllocas.TryGetValue(place.VarIndex, out var alloca))
                return (api.GetUndef(ty.IsZst ? nb.I8Ty : nb.Types.Resolve(ty.LlvmType)), ty);
            return (api.BuildLoad(b, nb.Types.Resolve(ty.LlvmType), alloca), ty);
        }

        // Intercept Pointer.address -> ptrtoint (never dereference!)
        if (place.Projections is { Length: > 0 } pArr &&
            pArr[^1].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
            analyzer.IsPointerAddressField(pArr[^1].Token))
        {
            int stripLen = pArr.Length - 1;
            if (stripLen > 0 && pArr[stripLen - 1].Kind is EilPlaceProjKind.DerefPtr or EilPlaceProjKind.DerefRef)
                stripLen--;
            var basePlace = new EilPlace
            {
                RootKind = place.RootKind,
                VarIndex = place.VarIndex,
                GlobalToken = place.GlobalToken,
                Projections = stripLen == 0 ? [] : pArr[..stripLen]
            };
            var (baseVal, baseTy) = EvalOperand(nb, EilOperand.Copy(basePlace), slotInfo, slotType, slotAllocas, ssaValues);
            var sizeTy = nb.Types.Resolve(layout.Target.SizeIntType);
            if (baseTy.IsPointerLike)
                return (api.BuildPtrToInt(b, baseVal, sizeTy), layout.SizeIntType);
            if (baseTy.IsSlice)
                return (api.BuildPtrToInt(b, api.BuildExtractValue(b, baseVal, 0), sizeTy), layout.SizeIntType);
            return (api.ConstInt(sizeTy, 0), layout.SizeIntType);
        }

        var addr = ComputePlaceAddress(nb, place, slotInfo, slotType, slotAllocas, ssaValues);
        var pTy = analyzer.ResolvePlaceType(place, slotType);
        if (pTy.IsZst)
            return (api.GetUndef(nb.I8Ty), pTy);
        return (api.BuildLoad(b, nb.Types.Resolve(pTy.LlvmType), addr), pTy);
    }

    private (LlvmValueRef Value, LlvmTypeInfo Type) EvalConst(LlvmNativeBuilder nb, EilConst c)
    {
        var api = nb.Api;
        switch (c.Kind)
        {
            case EilConstKind.Null:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst) return (api.GetUndef(nb.I8Ty), ty);
                return (api.ConstNull(nb.Types.Resolve(ty.LlvmType)), ty);
            }
            case EilConstKind.Int:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst) return (api.GetUndef(nb.I8Ty), ty);
                var llvmTy = nb.Types.Resolve(ty.LlvmType);
                if (ty.IsPointerLike)
                    return (api.ConstIntToPtr(api.ConstInt(nb.I64Ty, unchecked((ulong)c.IntValue)), nb.PtrTy), ty);
                if (ty.IsFloat)
                    return (api.ConstReal(llvmTy, c.IntValue), ty);
                return (api.ConstInt(llvmTy, unchecked((ulong)c.IntValue)), ty);
            }
            case EilConstKind.Float:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst) return (api.GetUndef(nb.I8Ty), ty);
                if (c.FloatWidth == 16)
                {
                    ulong lo = (ulong)(c.FloatBits128 & ulong.MaxValue);
                    ulong hi = (ulong)(c.FloatBits128 >> 64);
                    var i128Val = api.ConstInt128(nb.I128Ty, lo, hi);
                    return (api.BuildBitCast(nb.Builder, i128Val, nb.F128Ty), new LlvmTypeInfo("fp128", 16, 16));
                }
                var llvmTy = nb.Types.Resolve(ty.LlvmType);
                if (ty.LlvmType == "fp128")
                    return (api.BuildFPExt(nb.Builder, api.ConstReal(nb.F64Ty, c.FloatValue), nb.F128Ty), ty);
                return (api.ConstReal(llvmTy, c.FloatValue), ty);
            }
            case EilConstKind.Str:
            {
                string str = module.GetUserString(c.UserStringOffset);
                string sym = internString(str);
                var g = getOrAddStrGlobal(sym);
                int byteLen = System.Text.Encoding.UTF8.GetByteCount(str);
                var sTy = nb.Types.Resolve(layout.SliceType.LlvmType);
                var szTy = nb.Types.Resolve(layout.Target.SizeIntType);
                var s0 = api.BuildInsertValue(nb.Builder, api.GetPoison(sTy), g, 0);
                var s1 = api.BuildInsertValue(nb.Builder, s0, api.ConstInt(szTy, (ulong)byteLen), 1);
                return (s1, layout.SliceType);
            }
            case EilConstKind.Def:
            {
                LoadedModule cMod = module;
                int cRow = -1;
                if (graph is not null && graph.TryResolveConst(module, c.ConstToken, out var rc, genericEnv))
                {
                    cMod = rc.Module;
                    cRow = rc.ConstRow;
                }
                else if (c.ConstToken.Table == TableId.ConstDef &&
                         module.Meta.HasTable(TableId.ConstDef) &&
                         c.ConstToken.Row < module.Meta.ConstDefs.Length)
                {
                    cRow = (int)c.ConstToken.Row;
                }
                if (cRow >= 0 && cMod.Meta.HasTable(TableId.ConstDef) && cRow < cMod.Meta.ConstDefs.Length)
                {
                    var cd = cMod.Meta.ConstDefs[cRow];
                    var cLayout = ReferenceEquals(cMod, module) ? layout : new TargetLayoutEngine(layout.Target, cMod, graph);
                    var ty = cd.TypeBlob != 0 ? cLayout.ResolveBlobType(cd.TypeBlob, genericEnv?.TypeArgs) : new LlvmTypeInfo("i64", 8, 8);
                    if (ty.IsZst)
                        ty = new LlvmTypeInfo("i64", 8, 8);
                    if (cd.Flags.HasFlag(VarFlags.IsInlineScalar))
                    {
                        if (ty.LlvmType == "i1")
                            return (api.ConstInt(nb.I1Ty, cd.InlineOrConstRow != 0 ? 1UL : 0UL), ty);
                        long signedVal = unchecked((int)cd.InlineOrConstRow);
                        if (ty.LlvmType.StartsWith('i'))
                            return (api.ConstInt(nb.Types.Resolve(ty.LlvmType), unchecked((ulong)signedVal)), ty);
                        return (api.ConstInt(nb.I64Ty, unchecked((ulong)signedVal)), new LlvmTypeInfo("i64", 8, 8));
                    }
                    if (cMod.Meta.HasTable(TableId.ConstValue) &&
                        cd.InlineOrConstRow < cMod.Meta.ConstValues.Length)
                    {
                        var cv = cMod.Meta.ConstValues[(int)cd.InlineOrConstRow];
                        switch (cv.Kind)
                        {
                            case EishoCodec.ConstantValueKind.Int:
                            {
                                var bytes = cMod.Meta.Blobs.GetBlob(cv.PayloadBlobOrDataOff);
                                var bi = new System.Numerics.BigInteger(bytes, isUnsigned: false, isBigEndian: false);
                                var intTy = ty.LlvmType.StartsWith('i') ? ty : new LlvmTypeInfo("i64", 8, 8);
                                if (intTy.LlvmType == "i128")
                                {
                                    var u128 = unchecked((UInt128)bi);
                                    return (api.ConstInt128(nb.I128Ty, (ulong)(u128 & ulong.MaxValue), (ulong)(u128 >> 64)), intTy);
                                }
                                ulong low64 = (ulong)(bi & ulong.MaxValue);
                                return (api.ConstInt(nb.Types.Resolve(intTy.LlvmType), low64), intTy);
                            }
                            case EishoCodec.ConstantValueKind.Float:
                            {
                                var bytes = cMod.Meta.Blobs.GetBlob(cv.PayloadBlobOrDataOff);
                                double dv = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                                var fltTy = ty.LlvmType is "half" or "float" or "double" ? ty : new LlvmTypeInfo("double", 8, 8);
                                return (api.ConstReal(nb.Types.Resolve(fltTy.LlvmType), dv), fltTy);
                            }
                            case EishoCodec.ConstantValueKind.Float128:
                            {
                                var bytes = cMod.Meta.Blobs.GetBlob(cv.PayloadBlobOrDataOff);
                                UInt128 bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(bytes);
                                var i128Val = api.ConstInt128(nb.I128Ty, (ulong)(bits & ulong.MaxValue), (ulong)(bits >> 64));
                                return (api.BuildBitCast(nb.Builder, i128Val, nb.F128Ty), new LlvmTypeInfo("fp128", 16, 16));
                            }
                            case EishoCodec.ConstantValueKind.Str:
                            {
                                string text = cMod.GetUserString(cv.PayloadBlobOrDataOff);
                                string sym = internString(text);
                                var g = getOrAddStrGlobal(sym);
                                int byteLen = System.Text.Encoding.UTF8.GetByteCount(text);
                                var sTy = nb.Types.Resolve(layout.SliceType.LlvmType);
                                var szTy = nb.Types.Resolve(layout.Target.SizeIntType);
                                var s0 = api.BuildInsertValue(nb.Builder, api.GetPoison(sTy), g, 0);
                                var s1 = api.BuildInsertValue(nb.Builder, s0, api.ConstInt(szTy, (ulong)byteLen), 1);
                                return (s1, layout.SliceType);
                            }
                        }
                    }
                }
                return (api.ConstNull(nb.PtrTy), layout.PtrType);
            }
            case EilConstKind.Init:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst) return (api.GetUndef(nb.I8Ty), ty);
                var llvmTy = nb.Types.Resolve(ty.LlvmType);
                if (c.InitKind == EilConstInitKind.Undef)
                    return (api.GetUndef(llvmTy), ty);
                return (api.ConstNull(llvmTy), ty);
            }
            default:
                return (api.ConstNull(nb.PtrTy), layout.PtrType);
        }
    }

    private void StoreToPlace(
        LlvmNativeBuilder nb,
        EilPlace dst,
        LlvmValueRef val,
        LlvmTypeInfo valTy,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        if (valTy.IsZst) return;
        var api = nb.Api;
        var b = nb.Builder;

        if (dst.RootKind == EilPlaceRootKind.Var && (dst.Projections is null || dst.Projections.Length == 0))
        {
            var existing = slotType.TryGetValue(dst.VarIndex, out var et) ? et : valTy;
            if (slotAllocas.TryGetValue(dst.VarIndex, out var alloca))
            {
                if (existing.IsZst) return;
                if (existing.LlvmType != valTy.LlvmType)
                {
                    if ((existing.IsSlice || existing.IsDyn) && valTy.IsPointerLike)
                    {
                        val = api.BuildLoad(b, nb.Types.Resolve(existing.LlvmType), val);
                        valTy = existing;
                    }
                    else
                    {
                        val = CoerceValueToType(nb, val, valTy, existing, nb.Types.Resolve(existing.LlvmType));
                        valTy = existing;
                    }
                }
                api.BuildStore(b, val, alloca);
                return;
            }
            slotType[dst.VarIndex] = valTy;
            ssaValues[dst.VarIndex] = (val, valTy);
            return;
        }

        if (dst.Projections is { Length: > 0 })
        {
            var dstPlaceTy = analyzer.ResolvePlaceType(dst, slotType);
            if (dstPlaceTy.IsZst)
                return;
            var dstAddr = ComputePlaceAddress(nb, dst, slotInfo, slotType, slotAllocas, ssaValues);
            if (valTy.IsPointerLike && dstPlaceTy.IsSlice)
            {
                var loadedSlice = api.BuildLoad(b, nb.Types.Resolve(dstPlaceTy.LlvmType), val);
                api.BuildStore(b, loadedSlice, dstAddr);
                return;
            }
            if (dstPlaceTy.LlvmType != valTy.LlvmType &&
                TryConvertTaggedEnumLayout(nb, val, valTy, dstPlaceTy, nb.Types.Resolve(dstPlaceTy.LlvmType), out var convertedProj))
            {
                api.BuildStore(b, convertedProj, dstAddr);
                return;
            }
            api.BuildStore(b, val, dstAddr);
            return;
        }

        var addr = ComputePlaceAddress(nb, dst, slotInfo, slotType, slotAllocas, ssaValues);
        api.BuildStore(b, val, addr);
    }

    private LlvmValueRef ComputePlaceAddress(
        LlvmNativeBuilder nb,
        EilPlace place,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        LlvmValueRef addr;
        LlvmTypeInfo rootTy = layout.PtrType;

        if (place.RootKind == EilPlaceRootKind.Var)
        {
            if (slotType.TryGetValue(place.VarIndex, out var vt))
                rootTy = vt;
            if (slotType.TryGetValue(place.VarIndex, out vt) && vt.IsZst)
                addr = api.ConstNull(nb.PtrTy);
            else if (slotAllocas.TryGetValue(place.VarIndex, out var alloca))
                addr = alloca;
            else if (ssaValues.TryGetValue(place.VarIndex, out var sv))
                addr = sv.Value;
            else
                addr = api.ConstNull(nb.PtrTy);
        }
        else
        {
            string gName;
            LlvmTypeInfo gTy = layout.PtrType;
            if (place.GlobalToken.Table == TableId.GlobalDef && place.GlobalToken.Row < module.Meta.GlobalDefs.Length)
            {
                gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{module.GetString(module.Meta.GlobalDefs[(int)place.GlobalToken.Row].NameStr)}");
                gTy = layout.ResolveBlobType(module.Meta.GlobalDefs[(int)place.GlobalToken.Row].TypeBlob);
                neededStaticGlobals?.TryAdd(gName, gTy);
            }
            else if (place.GlobalToken.Table == TableId.FieldDef && place.GlobalToken.Row < module.Meta.FieldDefs.Length)
            {
                var fd = module.Meta.FieldDefs[(int)place.GlobalToken.Row];
                gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.__sf_{place.GlobalToken.Row}_{module.GetString(fd.NameStr)}");
                var resolved = layout.ResolveBlobType(fd.TypeBlob);
                if (!resolved.IsZst) gTy = resolved;
                neededStaticGlobals?.TryAdd(gName, gTy);
            }
            else
            {
                gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{place.GlobalToken.ToNamedString()}");
                neededStaticGlobals?.TryAdd(gName, gTy);
            }
            rootTy = gTy;
            addr = nb.GetOrAddGlobal(gName, nb.Types.Resolve(gTy.LlvmType), LlvmLinkage.Internal);
        }

        if (place.Projections is null)
            return addr;

        bool skipFirstDeref = place.RootKind == EilPlaceRootKind.Var && analyzer.currentDirectRefVars.Contains(place.VarIndex);
        for (int projIdx = 0; projIdx < place.Projections.Length; projIdx++)
        {
            var proj = place.Projections[projIdx];
            switch (proj.Kind)
            {
                case EilPlaceProjKind.DerefRef:
                case EilPlaceProjKind.DerefPtr:
                    if (skipFirstDeref)
                    {
                        skipFirstDeref = false;
                        if (slotAllocas.ContainsKey(place.VarIndex))
                            addr = api.BuildLoad(b, nb.PtrTy, addr);
                        break;
                    }
                    if (projIdx == 0 && rootTy.IsSlice)
                        break;
                    if (projIdx > 0 &&
                        place.Projections[projIdx - 1].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
                        analyzer.TryResolveFieldProjectionType(place, projIdx - 1, out var prevFieldTy, out _) &&
                        prevFieldTy.IsSlice)
                        break;
                    addr = api.BuildLoad(b, nb.PtrTy, addr);
                    break;

                case EilPlaceProjKind.Field:
                case EilPlaceProjKind.FieldSpec:
                {
                    int byteOff = analyzer.ComputeFieldByteOffset(proj.Token, analyzer.TryGetOwnerTypeArgs(place, projIdx));
                    addr = api.BuildInBoundsGEP(b, nb.I8Ty, addr, [api.ConstInt(nb.I64Ty, (ulong)byteOff)]);
                    break;
                }

                case EilPlaceProjKind.Index:
                {
                    if (proj.IndexOperand is not null)
                    {
                        var (idxVal, idxTy) = EvalOperand(nb, proj.IndexOperand, slotInfo, slotType, slotAllocas, ssaValues);
                        var szIdx = LlvmNativeIntrinsicLowerer.CoerceToInt(nb, idxVal, idxTy, nb.Types.Resolve(layout.Target.SizeIntType));
                        analyzer.ResolvePlacePrefixSliceInfo(place, projIdx, slotType, out bool isSlice, out var elemTy);
                        var basePtr = isSlice
                            ? api.BuildExtractValue(b, api.BuildLoad(b, nb.Types.Resolve(layout.SliceType.LlvmType), addr), 0)
                            : addr;
                        var gepTy = elemTy is { IsZst: false } ? nb.Types.Resolve(elemTy.LlvmType) : nb.I8Ty;
                        addr = api.BuildInBoundsGEP(b, gepTy, basePtr, [szIdx]);
                    }
                    break;
                }

                case EilPlaceProjKind.TupleElem:
                {
                    if (projIdx == 0 &&
                        place.RootKind == EilPlaceRootKind.Var &&
                        slotType.TryGetValue(place.VarIndex, out var tupTy) &&
                        tupTy.LlvmType.StartsWith("{ ") && tupTy.LlvmType.EndsWith(" }"))
                    {
                        addr = api.BuildInBoundsGEP(
                            b,
                            nb.Types.Resolve(tupTy.LlvmType),
                            addr,
                            [api.ConstInt(nb.I32Ty, 0), api.ConstInt(nb.I32Ty, proj.Index)]);
                        break;
                    }
                    addr = api.BuildInBoundsGEP(b, nb.I8Ty, addr, [api.ConstInt(nb.I64Ty, proj.Index * (uint)layout.Target.PointerBytes)]);
                    break;
                }

                case EilPlaceProjKind.Variant:
                {
                    int payloadOffset = 4;
                    if (place.RootKind == EilPlaceRootKind.Var &&
                        slotType.TryGetValue(place.VarIndex, out var vt) &&
                        LlvmFunctionEmitter.TryParseTaggedEnum(vt, out _, out _, out _, out _, out int parsedPayOff, out _))
                    {
                        payloadOffset = parsedPayOff;
                    }
                    addr = api.BuildInBoundsGEP(b, nb.I8Ty, addr, [api.ConstInt(nb.I64Ty, (ulong)payloadOffset)]);
                    break;
                }
            }
        }
        return addr;
    }

    private LlvmValueRef CoerceValueToType(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeInfo srcTy, LlvmTypeInfo dstTy, LlvmTypeRef llvmDst)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var llvmSrc = api.TypeOf(val);
        if (llvmSrc == llvmDst)
            return val;

        var sk = api.GetTypeKind(llvmSrc);
        var dk = api.GetTypeKind(llvmDst);
        if (sk == LlvmTypeKind.Pointer && dk == LlvmTypeKind.Integer)
            return api.BuildPtrToInt(b, val, llvmDst);
        if (sk == LlvmTypeKind.Integer && dk == LlvmTypeKind.Pointer)
            return api.BuildIntToPtr(b, val, llvmDst);
        if (sk == LlvmTypeKind.Integer && dk == LlvmTypeKind.Integer)
            return LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, val, llvmDst);
        if (LlvmFunctionEmitter.IsDirectBitcastScalar(srcTy.LlvmType) && LlvmFunctionEmitter.IsDirectBitcastScalar(dstTy.LlvmType))
            return api.BuildBitCast(b, val, llvmDst);
        if (srcTy.LlvmType == "{ ptr }" && dk == LlvmTypeKind.Pointer)
            return api.BuildExtractValue(b, val, 0);
        if (dstTy.LlvmType == "{ ptr }" && sk == LlvmTypeKind.Pointer)
            return api.BuildInsertValue(b, api.GetUndef(llvmDst), val, 0);
        if (TryConvertTaggedEnumLayout(nb, val, srcTy, dstTy, llvmDst, out var convertedEnum))
            return convertedEnum;

        // Safe bit-preserving fallback via stack slot (e.g. struct reinterp).
        var tmp = BuildEntryAlloca(nb, api.ArrayType(nb.I8Ty, (ulong)Math.Max(8, Math.Max(srcTy.Size, dstTy.Size))), 8);
        api.BuildStore(b, api.ConstNull(llvmDst), tmp);
        api.BuildStore(b, val, tmp);
        return api.BuildLoad(b, llvmDst, tmp);
    }

    private bool TryConvertTaggedEnumLayout(
        LlvmNativeBuilder nb,
        LlvmValueRef val,
        LlvmTypeInfo srcTy,
        LlvmTypeInfo dstTy,
        LlvmTypeRef llvmDst,
        out LlvmValueRef result)
    {
        var api = nb.Api;
        var b = nb.Builder;
        if (!LlvmFunctionEmitter.TryParseTaggedEnum(srcTy, out string srcTag, out _, out bool srcIsRaw, out _, out int srcPayOff, out int srcPayAlign) ||
            !LlvmFunctionEmitter.TryParseTaggedEnum(dstTy, out string dstTag, out string dstPay, out bool dstIsRaw, out _, out int dstPayOff, out int dstPayAlign))
        {
            result = default;
            return false;
        }

        var llvmSrcTag = nb.Types.Resolve(srcTag);
        var llvmDstTag = nb.Types.Resolve(dstTag);

        if (srcIsRaw && !dstIsRaw)
        {
            var srcLlvmTy = nb.Types.Resolve(srcTy.LlvmType);
            var tmp = BuildEntryAlloca(nb, srcLlvmTy, (uint)Math.Max(1, srcTy.Align));
            api.BuildStore(b, val, tmp);
            var disc = api.BuildLoad(b, llvmSrcTag, tmp);
            if (srcTag != dstTag)
                disc = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, disc, llvmDstTag);
            var payPtr = api.BuildInBoundsGEP(b, nb.I8Ty, tmp, [api.ConstInt(nb.I64Ty, (ulong)srcPayOff)]);
            var payVal = api.BuildLoad(b, nb.Types.Resolve(dstPay), payPtr);
            api.SetAlignment(payVal, (uint)Math.Min(srcPayAlign, dstPayAlign));
            var out0 = api.BuildInsertValue(b, api.ConstNull(llvmDst), disc, 0);
            result = api.BuildInsertValue(b, out0, payVal, 1);
            return true;
        }

        if (dstIsRaw && !srcIsRaw)
        {
            var disc = api.BuildExtractValue(b, val, 0);
            if (srcTag != dstTag)
                disc = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, disc, llvmDstTag);
            var payVal = api.BuildExtractValue(b, val, 1);
            var tmp = BuildEntryAlloca(nb, llvmDst, (uint)Math.Max(1, dstTy.Align));
            api.BuildStore(b, api.ConstNull(llvmDst), tmp);
            api.BuildStore(b, disc, tmp);
            var payPtr = api.BuildInBoundsGEP(b, nb.I8Ty, tmp, [api.ConstInt(nb.I64Ty, (ulong)dstPayOff)]);
            var paySt = api.BuildStore(b, payVal, payPtr);
            api.SetAlignment(paySt, (uint)Math.Min(srcPayAlign, dstPayAlign));
            result = api.BuildLoad(b, llvmDst, tmp);
            return true;
        }

        if (srcIsRaw && dstIsRaw)
        {
            var srcLlvmTy = nb.Types.Resolve(srcTy.LlvmType);
            var srcTmp = BuildEntryAlloca(nb, srcLlvmTy, (uint)Math.Max(1, srcTy.Align));
            api.BuildStore(b, val, srcTmp);
            var disc = api.BuildLoad(b, llvmSrcTag, srcTmp);
            if (srcTag != dstTag)
                disc = LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, disc, llvmDstTag);
            var dstTmp = BuildEntryAlloca(nb, llvmDst, (uint)Math.Max(1, dstTy.Align));
            api.BuildStore(b, api.ConstNull(llvmDst), dstTmp);
            api.BuildStore(b, disc, dstTmp);
            int copyBytes = Math.Min(srcTy.Size - srcPayOff, dstTy.Size - dstPayOff);
            if (copyBytes > 0)
            {
                var srcPayPtr = api.BuildInBoundsGEP(b, nb.I8Ty, srcTmp, [api.ConstInt(nb.I64Ty, (ulong)srcPayOff)]);
                var dstPayPtr = api.BuildInBoundsGEP(b, nb.I8Ty, dstTmp, [api.ConstInt(nb.I64Ty, (ulong)dstPayOff)]);
                var (mcFn, mcTy) = nb.GetOrAddFunction("llvm.memcpy.p0.p0.i64", nb.VoidTy, [nb.PtrTy, nb.PtrTy, nb.I64Ty, nb.I1Ty]);
                api.BuildCall(b, mcTy, mcFn, [dstPayPtr, srcPayPtr, api.ConstInt(nb.I64Ty, (ulong)copyBytes), api.ConstInt(nb.I1Ty, 0)]);
            }
            result = api.BuildLoad(b, llvmDst, dstTmp);
            return true;
        }

        result = default;
        return false;
    }

    private LlvmValueRef EmitToBool(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeInfo ty)
    {
        var api = nb.Api;
        var vTy = api.TypeOf(val);
        if (vTy == nb.I1Ty) return val;
        if (api.GetTypeKind(vTy) == LlvmTypeKind.Pointer)
            return api.BuildICmp(nb.Builder, LlvmIntPredicate.Ne, val, api.ConstNull(nb.PtrTy));
        return api.BuildICmp(nb.Builder, LlvmIntPredicate.Ne, val, api.ConstNull(vTy));
    }

    private LlvmValueRef ExtractDynField(LlvmNativeBuilder nb, LlvmValueRef fatVal, LlvmTypeInfo fatTy, uint fieldIndex)
    {
        var api = nb.Api;
        var loaded = fatTy.IsDyn ? fatVal : api.BuildLoad(nb.Builder, nb.Types.Resolve(layout.DynType.LlvmType), fatVal);
        return api.BuildExtractValue(nb.Builder, loaded, fieldIndex);
    }

    private void EmitDynCallCore(
        LlvmNativeBuilder nb,
        LlvmValueRef fatVal,
        LlvmTypeInfo fatTy,
        MetaToken traitTok,
        int slot,
        List<(LlvmValueRef Value, LlvmTypeInfo Type)> extraArgs,
        LlvmTypeInfo retTy,
        EilPlace dst,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var loaded = fatTy.IsDyn ? fatVal : api.BuildLoad(b, nb.Types.Resolve(layout.DynType.LlvmType), fatVal);
        var dataPtr = api.BuildExtractValue(b, loaded, 0);
        var vtPtr = api.BuildExtractValue(b, loaded, 1);
        if (vtables is not null && vtables.HasTraitMap && !traitTok.IsNull)
        {
            ulong targetTraitId = vtables.GetTypeId(module, traitTok);
            if (targetTraitId != 0)
            {
                var tiPtr = api.BuildLoad(b, nb.PtrTy, vtPtr);
                api.SetAlignment(tiPtr, (uint)layout.Target.PointerBytes);
                var actualId = api.BuildLoad(b, nb.I64Ty, tiPtr);
                api.SetAlignment(actualId, 8);
                var (findFn, findTy) = nb.GetOrAddFunction("__eisho_rt_find_trait", nb.PtrTy, [nb.I64Ty, nb.I64Ty]);
                var foundVt = api.BuildCall(b, findTy, findFn, [actualId, api.ConstInt(nb.I64Ty, targetTraitId)]);
                var hasFound = api.BuildICmp(b, LlvmIntPredicate.Ne, foundVt, api.ConstNull(nb.PtrTy));
                vtPtr = api.BuildSelect(b, hasFound, foundVt, vtPtr);
            }
        }
        var offPtr = api.BuildInBoundsGEP(b, nb.I8Ty, vtPtr, [api.ConstInt(nb.I64Ty, (ulong)LlvmVTableEmitter.DataOffsetByteOffset)]);
        var offVal = api.BuildLoad(b, nb.I64Ty, offPtr);
        var selfPtr = api.BuildInBoundsGEP(b, nb.I8Ty, dataPtr, [offVal]);
        EmitVTableSlotCall(nb, selfPtr, vtPtr, slot, extraArgs, retTy, dst, slotInfo, slotType, slotAllocas, ssaValues);
    }

    private void EmitVTableSlotCall(
        LlvmNativeBuilder nb,
        LlvmValueRef selfPtr,
        LlvmValueRef vtPtr,
        int slot,
        List<(LlvmValueRef Value, LlvmTypeInfo Type)> extraArgs,
        LlvmTypeInfo retTy,
        EilPlace dst,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        var api = nb.Api;
        var b = nb.Builder;
        int rawSlot = LlvmVTableEmitter.VTableHeaderSlots + slot;
        var slotPtr = api.BuildInBoundsGEP(b, nb.PtrTy, vtPtr, [api.ConstInt(nb.I64Ty, (ulong)rawSlot)]);
        var fnPtr = api.BuildLoad(b, nb.PtrTy, slotPtr);
        api.SetAlignment(fnPtr, (uint)layout.Target.PointerBytes);

        var pTypes = new List<LlvmTypeRef>(extraArgs.Count + 1) { nb.PtrTy };
        var pVals = new List<LlvmValueRef>(extraArgs.Count + 1) { selfPtr };
        foreach (var (av, at) in extraArgs)
        {
            if (at.IsZst) continue;
            pTypes.Add(api.TypeOf(av));
            pVals.Add(av);
        }
        bool isVoid = retTy.IsZst || retTy.IsNever;
        var fnTy = api.FunctionType(isVoid ? nb.VoidTy : nb.Types.Resolve(retTy.LlvmType), pTypes.ToArray());
        var res = api.BuildCall(b, fnTy, fnPtr, pVals.ToArray());
        if (retTy.IsNever)
            api.BuildUnreachable(b);
        else if (!isVoid)
            StoreToPlace(nb, dst, res, retTy, slotInfo, slotType, slotAllocas, ssaValues);
    }

    private LlvmValueRef EmitIsTypeCheck(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeInfo valTy, MetaToken targetTok)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var vtPtr = valTy.IsDyn
            ? ExtractDynField(nb, val, valTy, 1)
            : api.BuildLoad(b, nb.PtrTy, val);
        var tiPtr = api.BuildLoad(b, nb.PtrTy, vtPtr);
        var actualId = api.BuildLoad(b, nb.I64Ty, tiPtr);
        ulong targetId = vtables is not null ? vtables.GetTypeId(module, targetTok) : 0;
        var exact = api.BuildICmp(b, LlvmIntPredicate.Eq, actualId, api.ConstInt(nb.I64Ty, targetId));
        var (findTrait, findTraitTy) = nb.GetOrAddFunction("__eisho_rt_find_trait", nb.PtrTy, [nb.I64Ty, nb.I64Ty]);
        var foundVt = api.BuildCall(b, findTraitTy, findTrait, [actualId, api.ConstInt(nb.I64Ty, targetId)]);
        var isTrait = api.BuildICmp(b, LlvmIntPredicate.Ne, foundVt, api.ConstNull(nb.PtrTy));
        return api.BuildOr(b, exact, isTrait);
    }

    private void TryEmitDropForPlace(
        LlvmNativeBuilder nb,
        EilPlace place,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        if (place.RootKind != EilPlaceRootKind.Var || !analyzer.currentSlotTypeBlobs.TryGetValue(place.VarIndex, out uint blob) || blob == 0)
            return;
        if (!analyzer.TryResolveResolvedTypeFromBlob(blob, out var rta) || !analyzer.NeedsDrop(rta))
            return;
        var addr = ComputePlaceAddress(nb, place, slotInfo, slotType, slotAllocas, ssaValues);
        TryEmitDropForResolvedType(nb, addr, rta, []);
    }

    private void TryEmitDropForResolvedType(LlvmNativeBuilder nb, LlvmValueRef ptrVal, ResolvedTypeArg rta, HashSet<string> visiting)
    {
        if (graph is null || !rta.TryGetBaseNominal(out var nom))
            return;
        string key = string.Join('.', rta.ToMangleArg().TypeSegments);
        if (!visiting.Add(key)) return;
        try
        {
            var dropEnv = rta.Kind == ResolvedTypeArgKind.Generic && rta.Children.Length > 0 ? new GenericEnv(rta.Children) : null;
            if (LlvmFunctionEmitter.TryFindDropMethod(nom, out var dropFunc))
            {
                bool isOpen = dropFunc.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                              (dropFunc.Module.TryGetBody(dropFunc.FuncRow, out var db) && db is not null && db.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
                var effEnv = isOpen ? dropEnv : null;
                string dropName = effEnv is not null && !effEnv.IsEmpty ? effEnv.FormatMangled(dropFunc.LlvmName) : dropFunc.LlvmName;
                if (effEnv is not null && !effEnv.IsEmpty && onSpecReferenced is not null)
                    onSpecReferenced(dropFunc, effEnv);
                else
                    onFuncReferenced?.Invoke(dropFunc);
                var (fn, fnTy) = nb.GetOrAddFunction(dropName, nb.VoidTy, [nb.PtrTy]);
                nb.Api.BuildCall(nb.Builder, fnTy, fn, [ptrVal]);
            }
            var fields = analyzer.GetStructFieldsWithOffsets(nom, dropEnv);
            for (int i = fields.Count - 1; i >= 0; i--)
            {
                var (off, fTy) = fields[i];
                if (!analyzer.NeedsDrop(fTy)) continue;
                var fPtr = off == 0
                    ? ptrVal
                    : nb.Api.BuildInBoundsGEP(nb.Builder, nb.I8Ty, ptrVal, [nb.Api.ConstInt(nb.I64Ty, (ulong)off)]);
                TryEmitDropForResolvedType(nb, fPtr, fTy, visiting);
            }
        }
        finally
        {
            visiting.Remove(key);
        }
    }

    private void CoerceBinaryIntrinsicArgs(LlvmNativeBuilder nb, uint opId, List<(LlvmValueRef Value, LlvmTypeInfo Type)> args, LlvmFuncSignature sig)
    {
        if (args.Count < 2 || LlvmIntrinsicLowerer.IsFloatOp(opId)) return;
        var t0 = args[0].Type;
        var t1 = args[1].Type;
        if (t0.LlvmType == t1.LlvmType || !t0.LlvmType.StartsWith('i') || !t1.LlvmType.StartsWith('i')) return;
        var target = t0.Size >= t1.Size ? t0 : t1;
        var llvmTarget = nb.Types.Resolve(target.LlvmType);
        if (args[0].Type.LlvmType != target.LlvmType)
            args[0] = (LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, args[0].Value, llvmTarget), target);
        if (args[1].Type.LlvmType != target.LlvmType)
            args[1] = (LlvmNativeIntrinsicLowerer.CoerceIntWidth(nb, args[1].Value, llvmTarget), target);
    }

    private bool TryEmitAtomicIntrinsic(
        LlvmNativeBuilder nb,
        EilInstruction inst,
        string fnSimple,
        List<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        LlvmFunctionEmitter.SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, LlvmValueRef> slotAllocas,
        Dictionary<uint, (LlvmValueRef Value, LlvmTypeInfo Type)> ssaValues)
    {
        static LlvmAtomicOrdering MapOrder(long raw) => raw switch
        {
            0 => LlvmAtomicOrdering.Monotonic,
            1 => LlvmAtomicOrdering.Acquire,
            2 => LlvmAtomicOrdering.Release,
            3 => LlvmAtomicOrdering.AcquireRelease,
            _ => LlvmAtomicOrdering.SequentiallyConsistent
        };
        long ReadConstOrder(int opIdx) =>
            opIdx < inst.Operands.Length && inst.Operands[opIdx].Kind == EilOperandKind.Const && inst.Operands[opIdx].Const.Kind == EilConstKind.Int
                ? inst.Operands[opIdx].Const.IntValue
                : 4;

        var api = nb.Api;
        var b = nb.Builder;
        switch (fnSimple)
        {
            case "AtomicFence":
            {
                var ord = args.Count >= 1 ? MapOrder(ReadConstOrder(0)) : LlvmAtomicOrdering.SequentiallyConsistent;
                if (ord == LlvmAtomicOrdering.Monotonic) ord = LlvmAtomicOrdering.Acquire;
                api.BuildFence(b, ord);
                return true;
            }
            case "AtomicFetchAdd" when args.Count >= 3:
            case "AtomicFetchSub" when args.Count >= 3:
            case "AtomicFetchAnd" when args.Count >= 3:
            case "AtomicFetchOr" when args.Count >= 3:
            case "AtomicFetchXor" when args.Count >= 3:
            case "AtomicExchange" when args.Count >= 3:
            {
                var op = fnSimple switch
                {
                    "AtomicFetchAdd" => LlvmAtomicRmwBinOp.Add,
                    "AtomicFetchSub" => LlvmAtomicRmwBinOp.Sub,
                    "AtomicFetchAnd" => LlvmAtomicRmwBinOp.And,
                    "AtomicFetchOr" => LlvmAtomicRmwBinOp.Or,
                    "AtomicFetchXor" => LlvmAtomicRmwBinOp.Xor,
                    _ => LlvmAtomicRmwBinOp.Xchg
                };
                var valTy = args[1].Type;
                var ord = MapOrder(ReadConstOrder(2));
                var rmw = api.BuildAtomicRmw(b, op, args[0].Value, args[1].Value, ord);
                StoreToPlace(nb, inst.Dst, rmw, valTy, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            case "AtomicLoad" when args.Count >= 2:
            {
                var dstTy = slotType.TryGetValue(inst.Dst.VarIndex, out var st) ? st : layout.SizeIntType;
                var ord = MapOrder(ReadConstOrder(1));
                if (ord is LlvmAtomicOrdering.Release or LlvmAtomicOrdering.AcquireRelease) ord = LlvmAtomicOrdering.Acquire;
                var ld = api.BuildLoad(b, nb.Types.Resolve(dstTy.LlvmType), args[0].Value);
                api.SetOrdering(ld, ord);
                api.SetAlignment(ld, (uint)Math.Max(1, dstTy.Align));
                StoreToPlace(nb, inst.Dst, ld, dstTy, slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            case "AtomicStore" when args.Count >= 3:
            {
                var valTy = args[1].Type;
                var ord = MapOrder(ReadConstOrder(2));
                if (ord is LlvmAtomicOrdering.Acquire or LlvmAtomicOrdering.AcquireRelease) ord = LlvmAtomicOrdering.Release;
                var st = api.BuildStore(b, args[1].Value, args[0].Value);
                api.SetOrdering(st, ord);
                api.SetAlignment(st, (uint)Math.Max(1, valTy.Align));
                return true;
            }
            case "AtomicCompareExchange" when args.Count >= 5:
            {
                var valTy = args[2].Type;
                uint align = (uint)Math.Max(1, valTy.Align);
                var succOrd = MapOrder(ReadConstOrder(3));
                var failOrd = MapOrder(ReadConstOrder(4));
                if (failOrd == LlvmAtomicOrdering.Release) failOrd = LlvmAtomicOrdering.Monotonic;
                else if (failOrd == LlvmAtomicOrdering.AcquireRelease) failOrd = LlvmAtomicOrdering.Acquire;
                var expVal = api.BuildLoad(b, nb.Types.Resolve(valTy.LlvmType), args[1].Value);
                api.SetAlignment(expVal, align);
                var pair = api.BuildCmpXchg(b, args[0].Value, expVal, args[2].Value, succOrd, failOrd);
                var oldVal = api.BuildExtractValue(b, pair, 0);
                var ok = api.BuildExtractValue(b, pair, 1);
                var stOld = api.BuildStore(b, oldVal, args[1].Value);
                api.SetAlignment(stOld, align);
                StoreToPlace(nb, inst.Dst, ok, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, slotAllocas, ssaValues);
                return true;
            }
            default:
                return false;
        }
    }

    private LlvmValueRef GetOrDeclareCallee(LlvmNativeBuilder nb, MetaToken token)
    {
        string sym = ResolveCalleeSymbol(token);
        var existing = nb.Api.GetNamedFunction(nb.Module, sym);
        if (!existing.IsNull)
            return existing;

        LoadedModule targetMod = module;
        int funcRow = -1;
        if (graph is not null && graph.TryResolveFunc(module, token, out var rf))
        {
            targetMod = rf.Module;
            funcRow = rf.FuncRow;
        }
        else if (token.Table == TableId.FuncDef && token.Row < module.Meta.FuncDefs.Length)
        {
            funcRow = (int)token.Row;
        }

        if (funcRow >= 0)
        {
            var tLayout = ReferenceEquals(targetMod, module) ? layout : new TargetLayoutEngine(layout.Target, targetMod, graph);
            var sig = tLayout.ResolveFuncSignature(funcRow);
            var retTy = sig.ReturnType.IsZst || sig.ReturnType.IsNever ? nb.VoidTy : nb.Types.Resolve(sig.ReturnType.LlvmType);
            var pTys = new List<LlvmTypeRef>(sig.ParamTypes.Length);
            for (int i = 0; i < sig.ParamTypes.Length; i++)
            {
                if (!sig.ParamTypes[i].IsZst)
                    pTys.Add(nb.Types.Resolve(sig.ParamTypes[i].LlvmType));
            }
            var (fn, _) = nb.GetOrAddFunction(sym, retTy, pTys.ToArray(), sig.IsVarArgs, LlvmNativeTypeResolver.MapCallingConv(sig.CallingConv));
            return fn;
        }

        return nb.Api.AddFunction(nb.Module, sym, nb.Api.FunctionType(nb.VoidTy, []));
    }

    private string ResolveCalleeSymbol(MetaToken token)
    {
        if (graph is not null && graph.TryResolveFunc(module, token, out var rf))
        {
            if (onFuncReferenced is not null && !rf.Row.Flags.HasFlag(FuncFlags.Extern) && rf.Module.TryGetBody(rf.FuncRow, out var b) && b is not null)
                onFuncReferenced(rf);
            return rf.LlvmName;
        }
        if (token.Table == TableId.FuncDef && token.Row < module.Meta.FuncDefs.Length)
        {
            var rfLocal = new ResolvedFunc(module, (int)token.Row);
            if (onFuncReferenced is not null && !rfLocal.Row.Flags.HasFlag(FuncFlags.Extern) && module.TryGetBody(rfLocal.FuncRow, out var b) && b is not null)
                onFuncReferenced(rfLocal);
            return module.GetFullFuncLlvmName((int)token.Row);
        }
        return LlvmIrBuilder.SanitizeId(module.GetFuncName(token));
    }

    private static (LlvmValueRef Fn, LlvmTypeRef Ty) GetAbortFn(LlvmNativeBuilder nb)
    {
        var (fn, ty) = nb.GetOrAddFunction("__eisho_rt_abort", nb.VoidTy, []);
        nb.Api.AddAttrAtIndex(fn, uint.MaxValue, nb.Api.CreateEnumAttr(nb.Context, "noreturn"));
        return (fn, ty);
    }

    private static (LlvmValueRef Fn, LlvmTypeRef Ty) GetMemcpyFn(LlvmNativeBuilder nb)
        => nb.GetOrAddFunction("llvm.memcpy.p0.p0.i64", nb.VoidTy, [nb.PtrTy, nb.PtrTy, nb.I64Ty, nb.I1Ty]);

    private static (LlvmValueRef Fn, LlvmTypeRef Ty) GetMemmoveFn(LlvmNativeBuilder nb)
        => nb.GetOrAddFunction("llvm.memmove.p0.p0.i64", nb.VoidTy, [nb.PtrTy, nb.PtrTy, nb.I64Ty, nb.I1Ty]);

    private static (LlvmValueRef Fn, LlvmTypeRef Ty) GetMemsetFn(LlvmNativeBuilder nb)
        => nb.GetOrAddFunction("llvm.memset.p0.i64", nb.VoidTy, [nb.PtrTy, nb.I8Ty, nb.I64Ty, nb.I1Ty]);
}
