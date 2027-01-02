using System;
using System.Collections.Generic;
using System.Globalization;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Intrinsics;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Native;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Emit;

/// <summary>
/// Lowers a decoded concrete <see cref="EilBody"/> into textual LLVM IR.
/// Respects the 3-sigil EIL slot layout: <c>$0..$(ParamCount-1)</c> parameters,
/// <c>$ParamCount..$(NamedVarCount-1)</c> declared locals/drop flags (entry-block <c>alloca</c>),
/// and <c>%0..$(TempCount-1)</c> temporaries (SSA directly when single-write &amp; block-local, otherwise entry-block <c>alloca</c>).
/// </summary>
public sealed class LlvmFunctionEmitter
{
    private readonly LoadedModule module;
    private readonly ModuleGraph? graph;
    private readonly TargetLayoutEngine layout;
    private readonly LlvmIntrinsicLowerer intrinsics;
    private readonly EhMode ehMode;
    private readonly GcMode gcMode;
    private readonly List<Eil2LlvmIrDiagnostic> diagnostics;
    private readonly Func<string, string> internStringLiteral;
    private readonly HashSet<string> neededDeclares;
    private readonly Action<ResolvedFunc>? onFuncReferenced;
    private readonly LlvmVTableEmitter? vtables;
    private readonly Dictionary<string, LlvmTypeInfo>? neededStaticGlobals;
    private readonly Action<ResolvedFunc, GenericEnv?>? onSpecReferenced;
    private readonly GenericEnv? genericEnv;
    private readonly HashSet<string> activeDefines;
    private readonly Action? onReflectionReferenced;
    private readonly List<string> hoistedEntryAllocas = [];

    private void EmitEntryAlloca(string name, string llvmType, int align = 0)
    {
        hoistedEntryAllocas.Add(align > 0
            ? $"  {name} = alloca {llvmType}, align {align}\n"
            : $"  {name} = alloca {llvmType}\n");
    }

    public LlvmFunctionEmitter(
        LoadedModule module,
        TargetLayoutEngine layout,
        LlvmIntrinsicLowerer intrinsics,
        EhMode ehMode,
        GcMode gcMode,
        List<Eil2LlvmIrDiagnostic> diagnostics,
        Func<string, string> internStringLiteral,
        HashSet<string> neededDeclares,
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
        this.internStringLiteral = internStringLiteral;
        this.neededDeclares = neededDeclares;
        this.onFuncReferenced = onFuncReferenced;
        this.vtables = vtables;
        this.neededStaticGlobals = neededStaticGlobals;
        this.onSpecReferenced = onSpecReferenced;
        this.genericEnv = genericEnv;
        this.activeDefines = activeDefines ?? layout.Target.BuildDefaultDefines(intrinsics.SysMode);
        this.onReflectionReferenced = onReflectionReferenced;
    }

    internal HashSet<uint> currentThinRefParams = [];
    internal HashSet<uint> currentDirectRefVars = [];
    internal HashSet<uint> currentPtrToThinPtrVars = [];
    internal bool TryResolvePlaceFieldTypeArg(EilPlace place, out ResolvedTypeArg resolved)
    {
        resolved = null!;
        if (graph is null || place.Projections is not { Length: > 0 } projs)
            return false;
        var last = projs[^1];
        if (last.Kind is not (EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec))
            return false;

        LoadedModule fieldMod;
        uint typeBlob;
        if (graph.TryResolveField(module, last.Token, out var rf))
        {
            fieldMod = rf.Module;
            typeBlob = rf.Row.TypeBlob;
        }
        else if (last.Token.Table == TableId.FieldDef && last.Token.Row < module.Meta.FieldDefs.Length)
        {
            fieldMod = module;
            typeBlob = module.Meta.FieldDefs[(int)last.Token.Row].TypeBlob;
        }
        else
        {
            return false;
        }

        if (typeBlob == 0)
            return false;
        var sig = fieldMod.Meta.Blobs.GetBlob(typeBlob);
        int pos = 0;
        return GenericEnv.TryDecodeOne(fieldMod, graph, sig, ref pos, genericEnv, out resolved);
    }

    internal Dictionary<uint, LlvmTypeInfo> currentSlotPointeeTypes = [];
    internal Dictionary<uint, LlvmTypeInfo> currentSlotSliceElemTypes = [];
    internal Dictionary<uint, LlvmTypeInfo> currentSlotArrayElemTypes = [];
    internal Dictionary<uint, uint> currentSlotTypeBlobs = [];
    internal Dictionary<uint, ResolvedTypeArg> currentSlotResolvedTypes = [];

    /// <summary>Lowers an EIL <paramref name="body"/> for <paramref name="funcRow"/> into an LLVM IR <c>define</c> block.</summary>
    public void EmitFunction(LlvmIrBuilder ir, int funcRow, EilBody body, string? overrideLlvmName = null, string? linkageOverride = null)
    {
        var fd = module.Meta.FuncDefs[funcRow];
        string llvmName = string.IsNullOrEmpty(overrideLlvmName) ? module.GetFullFuncLlvmName(funcRow) : overrideLlvmName;
        string ctx = $"{module.ModuleName}::{module.GetString(fd.NameStr)}";
        var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;
        currentThinRefParams = layout.GetThinRefParamIndices(funcRow, typeArgs);
        currentDirectRefVars = [];
        currentPtrToThinPtrVars = [];
        currentSlotPointeeTypes = [];
        currentSlotSliceElemTypes = [];
        currentSlotArrayElemTypes = [];
        currentSlotTypeBlobs = [];
        currentSlotResolvedTypes = [];

        if (body.Header.Flags.HasFlag(EilBodyFlags.HasGcOps) && gcMode == GcMode.None)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.GcDisabled,
                DiagnosticSeverity.Error,
                "Function contains GC operations but --gc=none was specified.",
                ctx));
            return;
        }

        var sig = layout.ResolveFuncSignature(funcRow, typeArgs);
        var (sigRetAttrs, sigParamAttrs) = layout.ResolveFuncLlvmAttrs(funcRow, typeArgs);
        bool isModuleInit = fd.SpecialKind == SpecialFunctionKind.ModuleInit;
        bool isVoidRet = isModuleInit || sig.ReturnType.IsZst || sig.ReturnType.IsNever;
        string retLlvm = isVoidRet ? "void" : sig.ReturnType.LlvmType;

        // Build LLVM parameter list (omitting ZST parameters).
        var paramDecls = new List<string>();
        var paramSlotToArg = new Dictionary<uint, (string Name, LlvmTypeInfo Type)>();
        for (int p = 0; p < body.Header.ParamCount; p++)
        {
            var pt = p < sig.ParamTypes.Length ? sig.ParamTypes[p] : layout.PtrType;
            if (pt.IsZst) continue;
            string argName = $"%arg_{p}";
            string pAttr = p < sigParamAttrs.Length ? sigParamAttrs[p] : string.Empty;
            paramDecls.Add(string.IsNullOrEmpty(pAttr) ? $"{pt.LlvmType} {argName}" : $"{pt.LlvmType} {pAttr} {argName}");
            paramSlotToArg[(uint)p] = (argName, pt);
        }

        if (isModuleInit)
        {
            ir.Line($"@__eisho_init_done_{LlvmIrBuilder.SanitizeId(module.ModuleName)} = internal global i1 false, align 1");
        }

        string attrs = sig.ReturnType.IsNever ? " noreturn" : string.Empty;
        var fnTok = MetaToken.Make(TableId.FuncDef, (uint)funcRow);
        attrs += ResolveInlineLlvmAttr(module, fnTok);
        var (allocRetAttrs, allocFnAttrs) = GetEishoAllocLlvmAttrs(llvmName, ehMode, sig.ReturnType.IsPointerLike, paramDecls.Count);
        attrs += allocFnAttrs;
        if (ehMode == EhMode.Abort && !attrs.Contains("nounwind", StringComparison.Ordinal))
            attrs += " nounwind";
        string retAttrsPrefix = string.Empty;
        if (!isVoidRet)
        {
            string allocRetTrim = allocRetAttrs.Trim();
            if (allocRetTrim.Length > 0 && sigRetAttrs.Length > 0)
                retAttrsPrefix = $"{allocRetTrim} {sigRetAttrs} ";
            else if (allocRetTrim.Length > 0)
                retAttrsPrefix = $"{allocRetTrim} ";
            else if (sigRetAttrs.Length > 0)
                retAttrsPrefix = $"{sigRetAttrs} ";
        }
        string linkagePrefix = linkageOverride ?? ResolveLinkageLlvmPrefix(module, fnTok);
        ir.Line($"define {linkagePrefix}{retAttrsPrefix}{retLlvm} {LlvmIrBuilder.Global(llvmName)}({string.Join(", ", paramDecls)}){attrs} {{");

        // Non-target OS methods inside Std.Runtime.Platform.<OS> compile to a trap/abort stub.
        if (LlvmModuleEmitter.IsNonTargetPlatformFunc(module, funcRow, layout.Target))
        {
            neededDeclares.Add("declare void @__eisho_rt_abort() noreturn");
            ir.Label("entry");
            ir.Indent();
            ir.Line("call void @__eisho_rt_abort()");
            ir.Line("unreachable");
            ir.Dedent();
            ir.Line("}");
            ir.BlankLine();
            return;
        }

        // Analyze slots to decide which ones need entry-block allocas vs direct SSA values.
        var slotInfo = AnalyzeSlots(body);
        var reachableBlocks = ComputeReachableBlocks(body, activeDefines, out var constTargetBools);
        var slotType = new Dictionary<uint, LlvmTypeInfo>();
        var ssaValues = new Dictionary<uint, (string Value, LlvmTypeInfo Type)>();
        int tempCounter = 0;
        string NextTemp() => $"%t{tempCounter++}";

        // Assign initial known types to params.
        foreach (var (slot, (_, pt)) in paramSlotToArg)
            slotType[slot] = pt;

        // Infer types and minimum byte sizes for slots from LocalVarDef metadata and instructions.
        var minSlotBytes = new Dictionary<uint, int>();
        InferSlotTypes(body, funcRow, slotType, minSlotBytes, sig.ReturnType);

        // Entry block: allocas + param spills + optional ModuleInit idempotency guard.
        ir.Label("entry");
        ir.Indent();
        foreach (uint slot in slotInfo.NeedsAlloca)
        {
            if (slot < body.Header.ParamCount && !paramSlotToArg.ContainsKey(slot))
            {
                slotType[slot] = LlvmTypeInfo.Void();
                continue;
            }
            var ty = slotType.TryGetValue(slot, out var t) ? t : InferDefaultSlotType(slotInfo, slot);
            if (ty.IsZst)
            {
                if (slot < body.Header.ParamCount)
                    continue;
                ty = layout.PtrType;
            }
            string allocaName = SlotAllocaName(body.Header, slot);
            if (minSlotBytes.TryGetValue(slot, out int minBytes) && minBytes > ty.Size)
            {
                ir.Line($"{allocaName} = alloca [{minBytes} x i8], align 8");
                if (!slotInfo.DropFlags.Contains(slot) && !paramSlotToArg.ContainsKey(slot) && !slotInfo.UndefInitSlots.Contains(slot))
                {
                    neededDeclares.Add("declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)");
                    ir.Line($"call void @llvm.memset.p0.i64(ptr {allocaName}, i8 0, i64 {minBytes}, i1 false)");
                }
            }
            else
            {
                ir.Line($"{allocaName} = alloca {ty.LlvmType}");
                if (!slotInfo.DropFlags.Contains(slot) && !paramSlotToArg.ContainsKey(slot) && !slotInfo.UndefInitSlots.Contains(slot))
                    ir.Line($"store {ty.LlvmType} {DefaultValue(ty)}, ptr {allocaName}");
            }
            if (slotInfo.DropFlags.Contains(slot))
                ir.Line($"store i1 false, ptr {allocaName}");
            if (paramSlotToArg.TryGetValue(slot, out var pArg))
                ir.Line($"store {pArg.Type.LlvmType} {pArg.Name}, ptr {allocaName}");
        }

        hoistedEntryAllocas.Clear();
        int entryAllocaInsertPos = ir.Length;

        if (isModuleInit)
        {
            string guard = $"@__eisho_init_done_{LlvmIrBuilder.SanitizeId(module.ModuleName)}";
            ir.Line($"%init_done = load i1, ptr {guard}, align 1");
            ir.Line("br i1 %init_done, label %init_skip, label %init_run");
            ir.Dedent();
            ir.Label("init_skip");
            ir.Indent();
            ir.Line("ret void");
            ir.Dedent();
            ir.Label("init_run");
            ir.Indent();
            ir.Line($"store i1 true, ptr {guard}, align 1");
        }

        if (body.Blocks.Count > 0)
            ir.Line("br label %bb0");
        else
            ir.Line(isVoidRet ? "ret void" : $"ret {sig.ReturnType.LlvmType} {DefaultValue(sig.ReturnType)}");
        ir.Dedent();

        // Emit each reachable EIL basic block (dead #if/target.defined branches are pruned before lowering calls).
        foreach (var blk in body.Blocks)
        {
            if (!reachableBlocks.Contains(blk.Index))
                continue;
            ir.Label($"bb{blk.Index}");
            ir.Indent();
            bool terminated = false;
            foreach (var inst in blk.Instructions)
            {
                if (terminated)
                    break;
                if (inst.OpCode == EilOpCode.BrIf && TryEvalConstBool(inst.Operands[0], constTargetBools, out bool taken))
                {
                    ir.Line($"br label %bb{(taken ? inst.TargetBb : inst.ElseBb)}");
                    terminated = true;
                    break;
                }
                terminated = EmitInstruction(
                    ir, body.Header, inst, sig, isVoidRet, slotInfo, slotType, ssaValues, NextTemp, ctx);
            }
            if (!terminated)
                ir.Line("unreachable");
            ir.Dedent();
        }

        if (hoistedEntryAllocas.Count > 0)
            ir.InsertAt(entryAllocaInsertPos, string.Concat(hoistedEntryAllocas));

        ir.Line("}");
        ir.BlankLine();
    }

    private bool EmitInstruction(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilInstruction inst,
        LlvmFuncSignature curSig,
        bool isVoidRet,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp,
        string ctx)
    {
        switch (inst.OpCode)
        {
            case EilOpCode.DynMake:
            {
                var (dataVal, dataTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (!dataTy.IsPointerLike)
                {
                    if (dataTy.LlvmType == "{ ptr }")
                    {
                        string unwrapped = nextTemp();
                        ir.Line($"{unwrapped} = extractvalue {{ ptr }} {dataVal}, 0");
                        dataVal = unwrapped;
                    }
                    else if (dataTy.LlvmType == layout.SizeIntType.LlvmType || dataTy.LlvmType == "i64")
                    {
                        string asPtr = nextTemp();
                        ir.Line($"{asPtr} = inttoptr {dataTy.LlvmType} {dataVal} to ptr");
                        dataVal = asPtr;
                    }
                    else if (!dataTy.IsZst)
                    {
                        string spill = nextTemp();
                        EmitEntryAlloca(spill, dataTy.LlvmType, Math.Max(1, dataTy.Align));
                        ir.Line($"store {dataTy.LlvmType} {dataVal}, ptr {spill}, align {Math.Max(1, dataTy.Align)}");
                        dataVal = spill;
                    }
                    else
                    {
                        dataVal = "null";
                    }
                }
                string vtSym = vtables is not null
                    ? vtables.GetVTableSymbol(module, inst.Token, inst.SecondaryToken)
                    : "@__eisho_vt_unknown";
                string d0 = nextTemp();
                string d1 = nextTemp();
                ir.Line($"{d0} = insertvalue {layout.DynType.LlvmType} poison, ptr {dataVal}, 0");
                ir.Line($"{d1} = insertvalue {layout.DynType.LlvmType} {d0}, ptr {vtSym}, 1");
                StoreToPlace(ir, hdr, inst.Dst, d1, layout.DynType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.DynData:
            {
                var (fatVal, fatTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string dataPtr = ExtractDynField(ir, fatVal, fatTy, 0, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, dataPtr, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.DynVTable:
            {
                var (fatVal, fatTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string vtPtr = ExtractDynField(ir, fatVal, fatTy, 1, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, vtPtr, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CallDyn:
            {
                if (inst.Operands.Length == 0)
                    return false;
                var (fatVal, fatTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var extraArgs = new List<(string Value, LlvmTypeInfo Type)>(inst.Operands.Length - 1);
                for (int i = 1; i < inst.Operands.Length; i++)
                    extraArgs.Add(EvalOperand(ir, hdr, inst.Operands[i], slotInfo, slotType, ssaValues, nextTemp));
                var retTy = ResolveTraitMethodReturnType(inst.Token, inst.Slot);
                EmitDynCallCore(ir, hdr, inst.Dst, fatVal, fatTy, inst.Token, inst.Slot, extraArgs, retTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CallVirt:
            {
                if (inst.Operands.Length == 0)
                    return false;
                var (objVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var extraArgs = new List<(string Value, LlvmTypeInfo Type)>(inst.Operands.Length - 1);
                for (int i = 1; i < inst.Operands.Length; i++)
                    extraArgs.Add(EvalOperand(ir, hdr, inst.Operands[i], slotInfo, slotType, ssaValues, nextTemp));
                var retTy = ResolveTraitMethodReturnType(inst.Token, inst.Slot);
                // Primary class vtable pointer sits at offset 0 of the class object header.
                string vtPtr = nextTemp();
                ir.Line($"{vtPtr} = load ptr, ptr {objVal}, align {layout.Target.PointerBytes}");
                EmitVTableSlotCall(ir, hdr, inst.Dst, objVal, vtPtr, inst.Slot, extraArgs, retTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CastUpcast:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (valTy.IsDyn || valTy.LlvmType == "{ ptr, ptr }")
                {
                    // dyn SubTrait -> dyn SuperTrait: preserve data pointer, swap vtable pointer when concrete known.
                    StoreToPlace(ir, hdr, inst.Dst, val, layout.DynType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                // class -> base class: adjust by base_offset (0 for primary base).
                long offset = 0;
                if (inst.Operands[0].Kind != EilOperandKind.Const && vtables is not null)
                    _ = vtables.TryGetBaseOffset(module, MetaToken.Null, inst.Token, out offset);
                if (offset != 0)
                {
                    string adj = nextTemp();
                    ir.Line($"{adj} = getelementptr inbounds i8, ptr {val}, i64 {offset}");
                    StoreToPlace(ir, hdr, inst.Dst, adj, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                }
                else
                {
                    StoreToPlace(ir, hdr, inst.Dst, val, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.CastIsType:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string hit = EmitIsTypeCheck(ir, val, valTy, inst.Token, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, hit, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CastDowncast:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string dataPtr = (valTy.IsDyn || valTy.LlvmType == "{ ptr, ptr }")
                    ? ExtractDynField(ir, val, valTy, 0, nextTemp)
                    : val;
                if (inst.Flags == 0)
                {
                    // Unchecked downcast: return raw data pointer directly.
                    StoreToPlace(ir, hdr, inst.Dst, dataPtr, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                // Checked downcast: return Optional<T> ({ i1, ptr }), never traps.
                string hit = EmitIsTypeCheck(ir, val, valTy, inst.Token, nextTemp);
                string optData = nextTemp();
                string s0 = nextTemp();
                string s1 = nextTemp();
                ir.Line($"{optData} = select i1 {hit}, ptr {dataPtr}, ptr null");
                ir.Line($"{s0} = insertvalue {layout.OptionalPtrType.LlvmType} zeroinitializer, i1 {hit}, 0");
                ir.Line($"{s1} = insertvalue {layout.OptionalPtrType.LlvmType} {s0}, ptr {optData}, 1");
                StoreToPlace(ir, hdr, inst.Dst, s1, layout.OptionalPtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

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
                ir.Line("unreachable");
                return true;

            case EilOpCode.Trap:
                neededDeclares.Add("declare void @__eisho_rt_abort() noreturn");
                ir.Line($"call void @__eisho_rt_abort() ; trap {(EilTrapReason)inst.Flags}");
                ir.Line("unreachable");
                return true;

            case EilOpCode.Throw:
            case EilOpCode.Rethrow:
            case EilOpCode.Resume:
                if (ehMode == EhMode.Abort)
                {
                    neededDeclares.Add("declare void @__eisho_rt_abort() noreturn");
                    ir.Line("call void @__eisho_rt_abort()");
                    ir.Line("unreachable");
                    return true;
                }
                diagnostics.Add(new Eil2LlvmIrDiagnostic(
                    DiagnosticCodes.EhUnsupported,
                    DiagnosticSeverity.Error,
                    $"EH mode '{ehMode}' is not yet implemented for '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}'.",
                    ctx));
                ir.Line("unreachable");
                return true;

            case EilOpCode.DropFlagSet:
            {
                if (slotInfo.NeedsAlloca.Contains(inst.VarIndex))
                {
                    string p = SlotAllocaName(hdr, inst.VarIndex);
                    ir.Line($"store i1 {(inst.Flags != 0 ? 1 : 0)}, ptr {p}");
                }
                return false;
            }

            case EilOpCode.Drop:
            case EilOpCode.DropAuto:
            {
                TryEmitDropForPlace(ir, hdr, inst.TargetPlace, slotInfo, nextTemp);
                return false;
            }

            case EilOpCode.DropCond:
            {
                if (inst.VarIndex != EishoFormat.NoneIndex && slotInfo.NeedsAlloca.Contains(inst.VarIndex))
                {
                    if (CanEmitDropForPlace(inst.TargetPlace))
                    {
                        string flagPtr = SlotAllocaName(hdr, inst.VarIndex);
                        string flagVal = nextTemp();
                        ir.Line($"{flagVal} = load i1, ptr {flagPtr}");
                        string id = nextTemp().TrimStart('%');
                        string dropLbl = $"drop_run_{id}";
                        string skipLbl = $"drop_skip_{id}";
                        ir.Line($"br i1 {flagVal}, label %{dropLbl}, label %{skipLbl}");
                        ir.Label(dropLbl);
                        ir.Line($"store i1 false, ptr {flagPtr}");
                        TryEmitDropForPlace(ir, hdr, inst.TargetPlace, slotInfo, nextTemp);
                        ir.Line($"br label %{skipLbl}");
                        ir.Label(skipLbl);
                    }
                }
                else
                {
                    TryEmitDropForPlace(ir, hdr, inst.TargetPlace, slotInfo, nextTemp);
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
                    string elemAddr = ComputePlaceAddress(ir, hdr, inst.Operands[0].Place, slotInfo, slotType, ssaValues, nextTemp);
                    string loadedElem = nextTemp();
                    ir.Line($"{loadedElem} = load {dstElemTy.LlvmType}, ptr {elemAddr}");
                    StoreToPlace(ir, hdr, inst.Dst, loadedElem, dstElemTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                var (val, valType) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (!valType.IsZst)
                    StoreToPlace(ir, hdr, inst.Dst, val, valType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.BorrowShared:
            case EilOpCode.BorrowMut:
            case EilOpCode.Reborrow:
            {
                if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                    (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                    currentThinRefParams.Contains(inst.TargetPlace.VarIndex))
                {
                    // Target is already a thin T&/T mut& pointer parameter: load the T* directly (never &%var_0!).
                    var (refVal, _) = EvalOperand(ir, hdr, EilOperand.Copy(inst.TargetPlace), slotInfo, slotType, ssaValues, nextTemp);
                    StoreToPlace(ir, hdr, inst.Dst, refVal, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                    if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                        currentDirectRefVars.Add(inst.Dst.VarIndex);
                    return false;
                }
                string addr = ComputePlaceAddress(ir, hdr, inst.TargetPlace, slotInfo, slotType, ssaValues, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, addr, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                        (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                        slotType.TryGetValue(inst.TargetPlace.VarIndex, out var targetSlotTy) &&
                        targetSlotTy.IsPointerLike)
                    {
                        currentPtrToThinPtrVars.Add(inst.Dst.VarIndex);
                    }
                    else
                    {
                        currentPtrToThinPtrVars.Remove(inst.Dst.VarIndex);
                    }
                    if (TryResolvePlaceFieldTypeArg(inst.TargetPlace, out var borrowedFieldArg))
                        currentSlotResolvedTypes[inst.Dst.VarIndex] = borrowedFieldArg;
                    else if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                             (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0) &&
                             currentSlotResolvedTypes.TryGetValue(inst.TargetPlace.VarIndex, out var targetArg))
                        currentSlotResolvedTypes[inst.Dst.VarIndex] = targetArg;
                    else
                        currentSlotResolvedTypes.Remove(inst.Dst.VarIndex);
                }
                return false;
            }
            case EilOpCode.AddrOf:
            {
                string addr = ComputePlaceAddress(ir, hdr, inst.TargetPlace, slotInfo, slotType, ssaValues, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, addr, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.Br:
                ir.Line($"br label %bb{inst.TargetBb}");
                return true;

            case EilOpCode.BrIf:
            {
                var (condVal, condType) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string condBool = condType.LlvmType == "i1" ? condVal : EmitToBool(ir, condVal, condType.LlvmType, nextTemp);
                ir.Line($"br i1 {condBool}, label %bb{inst.TargetBb}, label %bb{inst.ElseBb}");
                return true;
            }

            case EilOpCode.Switch:
            {
                var (val, ty) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string intTy = ty.LlvmType.StartsWith('i') ? ty.LlvmType : "i32";
                ir.Line($"switch {intTy} {val}, label %bb{inst.TargetBb} [");
                ir.Indent();
                foreach (var (caseVal, targetBb) in inst.SwitchCases)
                    ir.Line($"{intTy} {caseVal}, label %bb{targetBb}");
                ir.Dedent();
                ir.Line("]");
                return true;
            }

            case EilOpCode.Select:
            {
                var (cVal, cTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (tVal, tTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                var (fVal, _) = EvalOperand(ir, hdr, inst.Operands[2], slotInfo, slotType, ssaValues, nextTemp);
                string cBool = cTy.LlvmType == "i1" ? cVal : EmitToBool(ir, cVal, cTy.LlvmType, nextTemp);
                string res = nextTemp();
                ir.Line($"{res} = select i1 {cBool}, {tTy.LlvmType} {tVal}, {tTy.LlvmType} {fVal}");
                StoreToPlace(ir, hdr, inst.Dst, res, tTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.Ret:
            {
                if (isVoidRet)
                {
                    ir.Line("ret void");
                    return true;
                }
                var (retVal, retTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (retTy.IsZst)
                {
                    ir.Line($"ret {curSig.ReturnType.LlvmType} {DefaultValue(curSig.ReturnType)}");
                    return true;
                }
                if (retTy.LlvmType != curSig.ReturnType.LlvmType)
                {
                    string expected = curSig.ReturnType.LlvmType;
                    if (expected == $"{{ {retTy.LlvmType} }}")
                    {
                        string wrapped = nextTemp();
                        ir.Line($"{wrapped} = insertvalue {expected} undef, {retTy.LlvmType} {retVal}, 0");
                        retVal = wrapped;
                    }
                    else if (retTy.LlvmType == $"{{ {expected} }}")
                    {
                        string unwrapped = nextTemp();
                        ir.Line($"{unwrapped} = extractvalue {retTy.LlvmType} {retVal}, 0");
                        retVal = unwrapped;
                    }
                    else if (LlvmFunctionEmitter.TryParseTaggedEnum(retTy, out string retTagTy, out _, out _, out _, out _, out _) &&
                             expected is "i8" or "i16" or "i32" or "i64")
                    {
                        string disc = nextTemp();
                        ir.Line($"{disc} = extractvalue {retTy.LlvmType} {retVal}, 0");
                        retVal = expected == retTagTy ? disc : EmitIntCoerce(ir, disc, retTagTy, expected, nextTemp);
                    }
                    else if (TryConvertTaggedEnumLayout(ir, retVal, retTy, curSig.ReturnType, nextTemp, out string convertedRet))
                    {
                        retVal = convertedRet;
                    }
                    else if (retTy.LlvmType.StartsWith('i') && expected.StartsWith('i'))
                    {
                        retVal = EmitIntCoerce(ir, retVal, retTy.LlvmType, expected, nextTemp);
                    }
                    else if (retTy.IsPointerLike && expected.StartsWith('i'))
                    {
                        string cast = nextTemp();
                        ir.Line($"{cast} = ptrtoint ptr {retVal} to {expected}");
                        retVal = cast;
                    }
                    else if (expected == "ptr" && retTy.LlvmType.StartsWith('i'))
                    {
                        string cast = nextTemp();
                        ir.Line($"{cast} = inttoptr {retTy.LlvmType} {retVal} to ptr");
                        retVal = cast;
                    }
                    else if (LlvmFunctionEmitter.TryParseTaggedEnum(retTy, out _, out _, out bool retIsRaw, out _, out _, out _) && retIsRaw &&
                             LlvmFunctionEmitter.TryParseTaggedEnum(curSig.ReturnType, out _, out _, out bool expIsRaw, out _, out _, out _) && expIsRaw)
                    {
                        int bufSize = Math.Max(retTy.Size, curSig.ReturnType.Size);
                        int bufAlign = Math.Max(retTy.Align, curSig.ReturnType.Align);
                        string tmpBuf = nextTemp();
                        EmitEntryAlloca(tmpBuf, $"[{bufSize} x i8]", bufAlign);
                        ir.Line($"store {expected} zeroinitializer, ptr {tmpBuf}");
                        ir.Line($"store {retTy.LlvmType} {retVal}, ptr {tmpBuf}");
                        string resized = nextTemp();
                        ir.Line($"{resized} = load {expected}, ptr {tmpBuf}");
                        retVal = resized;
                    }
                    else
                    {
                        ir.Line($"ret {curSig.ReturnType.LlvmType} {DefaultValue(curSig.ReturnType)}");
                        return true;
                    }
                }
                ir.Line($"ret {curSig.ReturnType.LlvmType} {retVal}");
                return true;
            }

            case EilOpCode.AggStruct:
            case EilOpCode.AggTuple:
            {
                var resolvedTy = layout.ResolveToken(inst.Token);
                if (inst.Operands.Length == 0 && resolvedTy.IsZst)
                    return false;

                var nonZstOps = new List<(string Value, LlvmTypeInfo Type)>(inst.Operands.Length);
                for (int i = 0; i < inst.Operands.Length; i++)
                {
                    var evaluated = EvalOperand(ir, hdr, inst.Operands[i], slotInfo, slotType, ssaValues, nextTemp);
                    if (!evaluated.Type.IsZst)
                        nonZstOps.Add(evaluated);
                }

                if (nonZstOps.Count == 0)
                {
                    var zTy = resolvedTy.IsZst ? LlvmTypeInfo.Void() : resolvedTy;
                    if (inst.Dst.RootKind == EilPlaceRootKind.Var &&
                        (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                        !slotInfo.NeedsAlloca.Contains(inst.Dst.VarIndex))
                    {
                        ssaValues[inst.Dst.VarIndex] = (zTy.IsZst ? "undef" : DefaultValue(zTy), zTy);
                    }
                    else if (!zTy.IsZst)
                    {
                        StoreToPlace(ir, hdr, inst.Dst, DefaultValue(zTy), zTy, slotInfo, slotType, ssaValues, nextTemp);
                    }
                    return false;
                }

                // Construct the exact concrete LLVM struct type from non-ZST operands (handles generic tuples/structs).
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

                string cur = "undef";
                for (int i = 0; i < nonZstOps.Count; i++)
                {
                    var (ev, et) = nonZstOps[i];
                    string next = nextTemp();
                    ir.Line($"{next} = insertvalue {aggTy.LlvmType} {cur}, {et.LlvmType} {ev}, {i}");
                    cur = next;
                }
                StoreToPlace(ir, hdr, inst.Dst, cur, aggTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggSlice:
            {
                var (ptrVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (lenVal, lenTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                string s0 = nextTemp();
                string s1 = nextTemp();
                ir.Line($"{s0} = insertvalue {layout.SliceType.LlvmType} poison, ptr {ptrVal}, 0");
                string szLen = lenTy.LlvmType == layout.Target.SizeIntType ? lenVal : lenVal;
                ir.Line($"{s1} = insertvalue {layout.SliceType.LlvmType} {s0}, {layout.Target.SizeIntType} {szLen}, 1");
                StoreToPlace(ir, hdr, inst.Dst, s1, layout.SliceType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggSlicePtr:
            {
                var (sv, st) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string p;
                if (st.IsSlice || st.LlvmType == layout.SliceType.LlvmType)
                {
                    p = nextTemp();
                    ir.Line($"{p} = extractvalue {layout.SliceType.LlvmType} {sv}, 0");
                }
                else if (st.IsPointerLike)
                {
                    string s = nextTemp();
                    ir.Line($"{s} = load {layout.SliceType.LlvmType}, ptr {sv}, align {layout.Target.PointerBytes}");
                    p = nextTemp();
                    ir.Line($"{p} = extractvalue {layout.SliceType.LlvmType} {s}, 0");
                }
                else
                {
                    p = nextTemp();
                    ir.Line($"{p} = inttoptr {st.LlvmType} {sv} to ptr");
                }
                StoreToPlace(ir, hdr, inst.Dst, p, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggSliceLen:
            {
                var (sv, st) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string l;
                if (st.IsSlice || st.LlvmType == layout.SliceType.LlvmType)
                {
                    l = nextTemp();
                    ir.Line($"{l} = extractvalue {layout.SliceType.LlvmType} {sv}, 1");
                }
                else if (st.IsPointerLike)
                {
                    string s = nextTemp();
                    ir.Line($"{s} = load {layout.SliceType.LlvmType}, ptr {sv}, align {layout.Target.PointerBytes}");
                    l = nextTemp();
                    ir.Line($"{l} = extractvalue {layout.SliceType.LlvmType} {s}, 1");
                }
                else
                {
                    l = CoerceIntSimple(ir, sv, st.LlvmType, layout.Target.SizeIntType, nextTemp);
                }
                StoreToPlace(ir, hdr, inst.Dst, l, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggArray:
            {
                var aggTy = layout.ResolveToken(inst.Token);
                if (aggTy.IsZst)
                    return false;
                string cur = "undef";
                for (int i = 0; i < inst.Operands.Length; i++)
                {
                    var (ev, et) = EvalOperand(ir, hdr, inst.Operands[i], slotInfo, slotType, ssaValues, nextTemp);
                    if (et.IsZst) continue;
                    string next = nextTemp();
                    ir.Line($"{next} = insertvalue {aggTy.LlvmType} {cur}, {et.LlvmType} {ev}, {i}");
                    cur = next;
                }
                StoreToPlace(ir, hdr, inst.Dst, cur, aggTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggArrayWith:
            {
                if (inst.Operands.Length < 2)
                    return false;
                var (fillVal, fillTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var arrTy = layout.ResolveToken(inst.Token);
                if (arrTy.IsZst)
                    return false;
                int total = inst.Operands[1].Kind == EilOperandKind.Const
                    ? (int)Math.Max(0, inst.Operands[1].Const.IntValue)
                    : 0;
                int prefixCount = inst.Operands.Length - 2;
                string llvmArr = arrTy.LlvmType.StartsWith('[') ? arrTy.LlvmType : $"[{total} x {fillTy.LlvmType}]";
                var fullTy = arrTy.LlvmType.StartsWith('[') ? arrTy : new LlvmTypeInfo(llvmArr, fillTy.Size * total, fillTy.Align);
                if (total == 0)
                    return false;

                bool fillIsUndef = fillVal == "undef";
                if (fillIsUndef || total <= 16)
                {
                    string cur = "undef";
                    int initPrefix = Math.Min(prefixCount, total);
                    for (int i = 0; i < initPrefix; i++)
                    {
                        var (ev, et) = EvalOperand(ir, hdr, inst.Operands[i + 2], slotInfo, slotType, ssaValues, nextTemp);
                        if (et.IsZst) continue;
                        string next = nextTemp();
                        ir.Line($"{next} = insertvalue {llvmArr} {cur}, {et.LlvmType} {ev}, {i}");
                        cur = next;
                    }
                    if (!fillIsUndef)
                    {
                        for (int i = initPrefix; i < total; i++)
                        {
                            string next = nextTemp();
                            ir.Line($"{next} = insertvalue {llvmArr} {cur}, {fillTy.LlvmType} {fillVal}, {i}");
                            cur = next;
                        }
                    }
                    StoreToPlace(ir, hdr, inst.Dst, cur, fullTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }

                // Large array with explicit prefix [0..k) and fill tail [k..total): single-init each slot.
                string bufPtr;
                bool isDirectAlloca = inst.Dst.RootKind == EilPlaceRootKind.Var &&
                                      (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                                      slotInfo.NeedsAlloca.Contains(inst.Dst.VarIndex);
                if (isDirectAlloca)
                {
                    bufPtr = SlotAllocaName(hdr, inst.Dst.VarIndex);
                }
                else
                {
                    bufPtr = nextTemp();
                    EmitEntryAlloca(bufPtr, llvmArr);
                }
                int k = Math.Min(prefixCount, total);
                for (int i = 0; i < k; i++)
                {
                    var (ev, et) = EvalOperand(ir, hdr, inst.Operands[i + 2], slotInfo, slotType, ssaValues, nextTemp);
                    if (et.IsZst) continue;
                    string ep = nextTemp();
                    ir.Line($"{ep} = getelementptr inbounds {et.LlvmType}, ptr {bufPtr}, i64 {i}");
                    ir.Line($"store {et.LlvmType} {ev}, ptr {ep}");
                }
                if (k < total)
                {
                    string idxPtr = nextTemp();
                    EmitEntryAlloca(idxPtr, "i64");
                    ir.Line($"store i64 {k}, ptr {idxPtr}");
                    string id = nextTemp().TrimStart('%');
                    string condLbl = $"arr_with_cond_{id}";
                    string bodyLbl = $"arr_with_body_{id}";
                    string doneLbl = $"arr_with_done_{id}";
                    ir.Line($"br label %{condLbl}");
                    ir.Line($"{condLbl}:");
                    string curIdx = nextTemp();
                    ir.Line($"{curIdx} = load i64, ptr {idxPtr}");
                    string cmp = nextTemp();
                    ir.Line($"{cmp} = icmp ult i64 {curIdx}, {total}");
                    ir.Line($"br i1 {cmp}, label %{bodyLbl}, label %{doneLbl}");
                    ir.Line($"{bodyLbl}:");
                    string elemPtr = nextTemp();
                    ir.Line($"{elemPtr} = getelementptr inbounds {fillTy.LlvmType}, ptr {bufPtr}, i64 {curIdx}");
                    ir.Line($"store {fillTy.LlvmType} {fillVal}, ptr {elemPtr}");
                    string nextIdx = nextTemp();
                    ir.Line($"{nextIdx} = add i64 {curIdx}, 1");
                    ir.Line($"store i64 {nextIdx}, ptr {idxPtr}");
                    ir.Line($"br label %{condLbl}");
                    ir.Line($"{doneLbl}:");
                }
                if (!isDirectAlloca)
                {
                    string loaded = nextTemp();
                    ir.Line($"{loaded} = load {llvmArr}, ptr {bufPtr}");
                    StoreToPlace(ir, hdr, inst.Dst, loaded, fullTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.AggArrayRepeat:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var arrTy = layout.ResolveToken(inst.Token);
                if (arrTy.IsZst)
                    return false;
                int count = inst.Operands.Length >= 2 && inst.Operands[1].Kind == EilOperandKind.Const
                    ? (int)Math.Max(0, inst.Operands[1].Const.IntValue)
                    : 1;
                string llvmArr = arrTy.LlvmType.StartsWith('[') ? arrTy.LlvmType : $"[{count} x {valTy.LlvmType}]";
                var fullTy = arrTy.LlvmType.StartsWith('[') ? arrTy : new LlvmTypeInfo(llvmArr, valTy.Size * count, valTy.Align);
                if (val == "undef" || count == 0)
                {
                    StoreToPlace(ir, hdr, inst.Dst, "undef", fullTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (count <= 16)
                {
                    string cur = "undef";
                    for (int i = 0; i < count; i++)
                    {
                        string next = nextTemp();
                        ir.Line($"{next} = insertvalue {llvmArr} {cur}, {valTy.LlvmType} {val}, {i}");
                        cur = next;
                    }
                    StoreToPlace(ir, hdr, inst.Dst, cur, fullTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }

                // Loop fill for large fixed-size arrays (avoids any hardcoded unroll cap or huge IR).
                string bufPtr;
                bool isDirectAlloca = inst.Dst.RootKind == EilPlaceRootKind.Var &&
                                      (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                                      slotInfo.NeedsAlloca.Contains(inst.Dst.VarIndex);
                if (isDirectAlloca)
                {
                    bufPtr = SlotAllocaName(hdr, inst.Dst.VarIndex);
                }
                else
                {
                    bufPtr = nextTemp();
                    EmitEntryAlloca(bufPtr, llvmArr);
                }
                string idxPtr = nextTemp();
                EmitEntryAlloca(idxPtr, "i64");
                ir.Line($"store i64 0, ptr {idxPtr}");
                string id = nextTemp().TrimStart('%');
                string condLbl = $"arr_fill_cond_{id}";
                string bodyLbl = $"arr_fill_body_{id}";
                string doneLbl = $"arr_fill_done_{id}";
                ir.Line($"br label %{condLbl}");
                ir.Line($"{condLbl}:");
                string curIdx = nextTemp();
                ir.Line($"{curIdx} = load i64, ptr {idxPtr}");
                string cmp = nextTemp();
                ir.Line($"{cmp} = icmp ult i64 {curIdx}, {count}");
                ir.Line($"br i1 {cmp}, label %{bodyLbl}, label %{doneLbl}");
                ir.Line($"{bodyLbl}:");
                string elemPtr = nextTemp();
                ir.Line($"{elemPtr} = getelementptr inbounds {valTy.LlvmType}, ptr {bufPtr}, i64 {curIdx}");
                ir.Line($"store {valTy.LlvmType} {val}, ptr {elemPtr}");
                string nextIdx = nextTemp();
                ir.Line($"{nextIdx} = add i64 {curIdx}, 1");
                ir.Line($"store i64 {nextIdx}, ptr {idxPtr}");
                ir.Line($"br label %{condLbl}");
                ir.Line($"{doneLbl}:");
                if (!isDirectAlloca)
                {
                    string loaded = nextTemp();
                    ir.Line($"{loaded} = load {llvmArr}, ptr {bufPtr}");
                    StoreToPlace(ir, hdr, inst.Dst, loaded, fullTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.AggUntagged:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, val, valTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggFnPtr:
            {
                string sym = ResolveCalleeSymbol(inst.Token);
                StoreToPlace(ir, hdr, inst.Dst, LlvmIrBuilder.Global(sym), layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggClosure:
            {
                string fnSym = ResolveCalleeSymbol(inst.Token);
                string envPtr = "null";
                if (inst.Operands.Length > 0)
                {
                    var (ev, et) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                    envPtr = et.IsPointerLike ? ev : "null";
                }
                var closureTy = new LlvmTypeInfo("{ ptr, ptr }", layout.Target.PointerBytes * 2, layout.Target.PointerBytes);
                string c0 = nextTemp();
                string c1 = nextTemp();
                ir.Line($"{c0} = insertvalue {{ ptr, ptr }} poison, ptr {LlvmIrBuilder.Global(fnSym)}, 0");
                ir.Line($"{c1} = insertvalue {{ ptr, ptr }} {c0}, ptr {envPtr}, 1");
                StoreToPlace(ir, hdr, inst.Dst, c1, closureTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CallIndirect:
            {
                var (fnVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (fnVal == "undef" || fnVal == "null")
                {
                    ir.Line($"; indirect call to {fnVal} skipped");
                    return false;
                }
                var callArgs = new List<string>(Math.Max(0, inst.Operands.Length - 1));
                for (int i = 1; i < inst.Operands.Length; i++)
                {
                    var (av, at) = EvalOperand(ir, hdr, inst.Operands[i], slotInfo, slotType, ssaValues, nextTemp);
                    if (!at.IsZst) callArgs.Add($"{at.LlvmType} {av}");
                }
                var fnSigTy = layout.ResolveToken(inst.Token);
                if (fnSigTy.IsZst)
                {
                    ir.Line($"call void {fnVal}({string.Join(", ", callArgs)})");
                }
                else
                {
                    string res = nextTemp();
                    ir.Line($"{res} = call {fnSigTy.LlvmType} {fnVal}({string.Join(", ", callArgs)})");
                    StoreToPlace(ir, hdr, inst.Dst, res, fnSigTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.AllocStack:
            {
                var elemTy = layout.ResolveToken(inst.Token);
                string llvmElem = elemTy.IsZst ? "i8" : elemTy.LlvmType;
                string cntStr = "1";
                if (inst.Operands.Length > 0)
                {
                    var (cv, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                    cntStr = cv;
                }
                string p = nextTemp();
                if (ulong.TryParse(cntStr, out _))
                    EmitEntryAlloca(p, $"{llvmElem}, {layout.Target.SizeIntType} {cntStr}");
                else
                    ir.Line($"{p} = alloca {llvmElem}, {layout.Target.SizeIntType} {cntStr}");
                StoreToPlace(ir, hdr, inst.Dst, p, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.MemCopy:
            case EilOpCode.MemMove:
            {
                bool isMove = inst.OpCode == EilOpCode.MemMove;
                string intrinsic = isMove ? "@llvm.memmove.p0.p0.i64" : "@llvm.memcpy.p0.p0.i64";
                neededDeclares.Add($"declare void {intrinsic}(ptr, ptr, i64, i1)");
                var (dstP, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (srcP, _) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                var (len, lenTy) = EvalOperand(ir, hdr, inst.Operands[2], slotInfo, slotType, ssaValues, nextTemp);
                string len64 = lenTy.LlvmType == "i64" ? len : CoerceIntSimple(ir, len, lenTy.LlvmType, "i64", nextTemp);
                ir.Line($"call void {intrinsic}(ptr {dstP}, ptr {srcP}, i64 {len64}, i1 {((inst.Flags & 1) != 0 ? "true" : "false")})");
                return false;
            }

            case EilOpCode.MemFill:
            {
                neededDeclares.Add("declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)");
                var (dstP, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                var (len, lenTy) = EvalOperand(ir, hdr, inst.Operands[2], slotInfo, slotType, ssaValues, nextTemp);
                string val8 = valTy.LlvmType == "i8" ? val : CoerceIntSimple(ir, val, valTy.LlvmType, "i8", nextTemp);
                string len64 = lenTy.LlvmType == "i64" ? len : CoerceIntSimple(ir, len, lenTy.LlvmType, "i64", nextTemp);
                ir.Line($"call void @llvm.memset.p0.i64(ptr {dstP}, i8 {val8}, i64 {len64}, i1 false)");
                return false;
            }

            case EilOpCode.MemFence:
                ir.Line($"fence {MapAtomicOrder((EilMemoryOrder)inst.Flags)}");
                return false;

            case EilOpCode.AtomicLoadStore:
            {
                bool isStore = (inst.Flags & 1) != 0;
                string ord = MapAtomicOrder((EilMemoryOrder)(inst.Flags >> 1));
                if (!isStore)
                {
                    var (ptrVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                    var ty = slotType.TryGetValue(inst.Dst.VarIndex, out var dt) ? dt : new LlvmTypeInfo("i64", 8, 8);
                    string res = nextTemp();
                    ir.Line($"{res} = load atomic {ty.LlvmType}, ptr {ptrVal} {ord}, align {Math.Max(1, ty.Align)}");
                    StoreToPlace(ir, hdr, inst.Dst, res, ty, slotInfo, slotType, ssaValues, nextTemp);
                }
                else
                {
                    var (ptrVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                    var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                    ir.Line($"store atomic {valTy.LlvmType} {val}, ptr {ptrVal} {ord}, align {Math.Max(1, valTy.Align)}");
                }
                return false;
            }

            case EilOpCode.AtomicRmwCas:
            {
                var aop = (EilAtomicOp)(inst.Flags & 0x0F);
                string ord = MapAtomicOrder((EilMemoryOrder)(inst.Flags >> 4));
                var (ptrVal, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                if (aop == EilAtomicOp.Cas && inst.Operands.Length >= 3)
                {
                    var (exp, _) = EvalOperand(ir, hdr, inst.Operands[2], slotInfo, slotType, ssaValues, nextTemp);
                    string res = nextTemp();
                    string oldV = nextTemp();
                    ir.Line($"{res} = cmpxchg ptr {ptrVal}, {valTy.LlvmType} {exp}, {valTy.LlvmType} {val} {ord} {ord}");
                    ir.Line($"{oldV} = extractvalue {{ {valTy.LlvmType}, i1 }} {res}, 0");
                    StoreToPlace(ir, hdr, inst.Dst, oldV, valTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                else
                {
                    string opName = aop switch
                    {
                        EilAtomicOp.Add => "add",
                        EilAtomicOp.Sub => "sub",
                        EilAtomicOp.And => "and",
                        EilAtomicOp.Or => "or",
                        EilAtomicOp.Xor => "xor",
                        EilAtomicOp.Min => "min",
                        EilAtomicOp.Max => "max",
                        _ => "xchg"
                    };
                    string res = nextTemp();
                    ir.Line($"{res} = atomicrmw {opName} ptr {ptrVal}, {valTy.LlvmType} {val} {ord}");
                    StoreToPlace(ir, hdr, inst.Dst, res, valTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.PtrOffset:
            {
                var (basePtr, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (idxVal, idxTy) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                var elemTy = layout.ResolveToken(inst.Token);
                string gepTy = elemTy.IsZst ? "i8" : elemTy.LlvmType;
                string res = nextTemp();
                ir.Line($"{res} = getelementptr inbounds {gepTy}, ptr {basePtr}, {idxTy.LlvmType} {idxVal}");
                StoreToPlace(ir, hdr, inst.Dst, res, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.PtrDiff:
            {
                var (p1, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var (p2, _) = EvalOperand(ir, hdr, inst.Operands[1], slotInfo, slotType, ssaValues, nextTemp);
                var elemTy = layout.ResolveToken(inst.Token);
                int stride = Math.Max(1, elemTy.Size);
                string i1 = nextTemp();
                string i2 = nextTemp();
                string diff = nextTemp();
                ir.Line($"{i1} = ptrtoint ptr {p1} to {layout.Target.SizeIntType}");
                ir.Line($"{i2} = ptrtoint ptr {p2} to {layout.Target.SizeIntType}");
                ir.Line($"{diff} = sub {layout.Target.SizeIntType} {i1}, {i2}");
                if (stride > 1)
                {
                    string q = nextTemp();
                    ir.Line($"{q} = sdiv {layout.Target.SizeIntType} {diff}, {stride}");
                    StoreToPlace(ir, hdr, inst.Dst, q, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                }
                else
                {
                    StoreToPlace(ir, hdr, inst.Dst, diff, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.OptSome:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var optTy = new LlvmTypeInfo($"{{ i1, {valTy.LlvmType} }}", 8 + valTy.Size, Math.Max(1, valTy.Align));
                string s0 = nextTemp();
                string s1 = nextTemp();
                ir.Line($"{s0} = insertvalue {optTy.LlvmType} zeroinitializer, i1 true, 0");
                ir.Line($"{s1} = insertvalue {optTy.LlvmType} {s0}, {valTy.LlvmType} {val}, 1");
                StoreToPlace(ir, hdr, inst.Dst, s1, optTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.OptIsSome:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string res = nextTemp();
                if (valTy.LlvmType.StartsWith("{ i1,", StringComparison.Ordinal))
                    ir.Line($"{res} = extractvalue {valTy.LlvmType} {val}, 0");
                else if (valTy.IsPointerLike)
                    ir.Line($"{res} = icmp ne ptr {val}, null");
                else
                    ir.Line($"{res} = icmp ne {valTy.LlvmType} {val}, 0");
                StoreToPlace(ir, hdr, inst.Dst, res, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.OptUnwrap:
            {
                var (val, valTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                if (valTy.LlvmType.StartsWith("{ i1,", StringComparison.Ordinal))
                {
                    string res = nextTemp();
                    ir.Line($"{res} = extractvalue {valTy.LlvmType} {val}, 1");
                    StoreToPlace(ir, hdr, inst.Dst, res, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                }
                else
                {
                    StoreToPlace(ir, hdr, inst.Dst, val, valTy, slotInfo, slotType, ssaValues, nextTemp);
                }
                return false;
            }

            case EilOpCode.TypeOffsetOf:
                StoreToPlace(ir, hdr, inst.Dst, "0", layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                return false;

            case EilOpCode.TypeTraitQuery:
                StoreToPlace(ir, hdr, inst.Dst, "true", new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return false;

            case EilOpCode.TargetDefined:
            {
                string sym = module.GetUserString(inst.UserStringOffset);
                bool defined = activeDefines.Contains(sym);
                StoreToPlace(ir, hdr, inst.Dst, defined ? "true" : "false", new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.TypeToken:
            case EilOpCode.FuncToken:
            case EilOpCode.FieldToken:
                StoreToPlace(ir, hdr, inst.Dst, inst.Token.Raw.ToString(CultureInfo.InvariantCulture), new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, ssaValues, nextTemp);
                return false;

            case EilOpCode.Call:
            case EilOpCode.CallExtern:
            case EilOpCode.TailCall:
                return EmitCall(ir, hdr, inst, slotInfo, slotType, ssaValues, nextTemp, ctx);

            case EilOpCode.TypeSizeOf:
            {
                var t = layout.ResolveToken(inst.Token);
                StoreToPlace(ir, hdr, inst.Dst, t.Size.ToString(CultureInfo.InvariantCulture), layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }
            case EilOpCode.TypeAlignOf:
            case EilOpCode.TypeStrideOf:
            {
                var t = layout.ResolveToken(inst.Token);
                StoreToPlace(ir, hdr, inst.Dst, t.Align.ToString(CultureInfo.InvariantCulture), layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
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
                        string tag = nextTemp();
                        ir.Line($"{tag} = extractvalue {sv.Type.LlvmType} {sv.Value}, 0");
                        if (TryParseTaggedEnum(sv.Type, out string tagLlvm, out _, out _, out _, out _, out _) && tagLlvm != "i32")
                        {
                            string z = nextTemp();
                            ir.Line($"{z} = zext {tagLlvm} {tag} to i32");
                            tag = z;
                        }
                        else if (sv.Type.LlvmType.StartsWith("{ i1,", StringComparison.Ordinal))
                        {
                            string z = nextTemp();
                            ir.Line($"{z} = zext i1 {tag} to i32");
                            tag = z;
                        }
                        StoreToPlace(ir, hdr, inst.Dst, tag, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, ssaValues, nextTemp);
                        return false;
                    }
                    if (!sv.Type.IsPointerLike)
                    {
                        string tag = sv.Type.LlvmType == "i32"
                            ? sv.Value
                            : CoerceIntSimple(ir, sv.Value, sv.Type.LlvmType, "i32", nextTemp);
                        StoreToPlace(ir, hdr, inst.Dst, tag, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, ssaValues, nextTemp);
                        return false;
                    }
                }
                string addr = ComputePlaceAddress(ir, hdr, inst.TargetPlace, slotInfo, slotType, ssaValues, nextTemp);
                var targetTy = ResolvePlaceType(inst.TargetPlace, slotType);
                string loadTagTy = "i32";
                if (TryParseTaggedEnum(targetTy, out string parsedTagTy, out _, out _, out _, out _, out _))
                    loadTagTy = parsedTagTy;
                else if (targetTy.LlvmType is "i1" or "i8" or "i16" or "i32" or "i64" or "i128")
                    loadTagTy = targetTy.LlvmType;
                string tagVal = nextTemp();
                ir.Line($"{tagVal} = load {loadTagTy}, ptr {addr}");
                if (loadTagTy != "i32")
                {
                    tagVal = CoerceIntSimple(ir, tagVal, loadTagTy, "i32", nextTemp);
                }
                StoreToPlace(ir, hdr, inst.Dst, tagVal, new LlvmTypeInfo("i32", 4, 4), slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.AggDiscriminantSet:
            {
                string addr = ComputePlaceAddress(ir, hdr, inst.TargetPlace, slotInfo, slotType, ssaValues, nextTemp);
                uint disc = 0;
                if (inst.Token.Table == TableId.VariantDef && inst.Token.Row < module.Meta.VariantDefs.Length)
                    disc = module.Meta.VariantDefs[(int)inst.Token.Row].DiscriminantOrIndex;
                var tagTy = ResolveEnumTagType(inst.Token);
                ir.Line($"store {tagTy.LlvmType} {disc}, ptr {addr}");
                return false;
            }

            case EilOpCode.AggVariant:
            {
                uint disc = ResolveVariantDiscriminant(inst.Token);
                if (inst.Operands.Length == 0 && TryResolveScalarEnumType(inst.Token, out var scalarTy))
                {
                    StoreToPlace(ir, hdr, inst.Dst, disc.ToString(CultureInfo.InvariantCulture), scalarTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                var tagTy = ResolveEnumTagType(inst.Token);
                (string Value, LlvmTypeInfo Type)? payload = null;
                int payloadBytes = 8;
                int payloadAlign = 1;
                if (inst.Operands.Length > 0)
                {
                    var evaluated = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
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
                    TryParseTaggedEnum(knownDstTy, out string dstTagTy, out string dstPayTy, out bool dstIsRaw, out int dstTagSize, out int dstPayOff, out int dstPayAlign))
                {
                    if (!dstIsRaw)
                    {
                        if (payload is null || payload.Value.Type.IsZst || payload.Value.Type.LlvmType == dstPayTy)
                        {
                            string curTyped = nextTemp();
                            ir.Line($"{curTyped} = insertvalue {knownDstTy.LlvmType} zeroinitializer, {dstTagTy} {disc}, 0");
                            if (payload is { } tpVal && !tpVal.Type.IsZst && tpVal.Type.Size > 0)
                            {
                                string withPay = nextTemp();
                                ir.Line($"{withPay} = insertvalue {knownDstTy.LlvmType} {curTyped}, {tpVal.Type.LlvmType} {tpVal.Value}, 1");
                                curTyped = withPay;
                            }
                            StoreToPlace(ir, hdr, inst.Dst, curTyped, knownDstTy, slotInfo, slotType, ssaValues, nextTemp);
                            return false;
                        }
                    }
                    else if (knownDstTy.Size >= vTy.Size && dstPayOff >= dstTagSize && dstPayAlign >= payloadAlign)
                    {
                        vTy = knownDstTy;
                    }
                }
                TryParseTaggedEnum(vTy, out string vTagTy, out _, out _, out _, out int vPayOff, out int vPayAlign);
                string cur = nextTemp();
                ir.Line($"{cur} = insertvalue {vTy.LlvmType} zeroinitializer, {vTagTy} {disc}, 0");
                if (payload is { } pVal && !pVal.Type.IsZst && pVal.Type.Size > 0)
                {
                    int availBytes = vTy.Size - vPayOff;
                    if (availBytes > 0)
                    {
                        string tmpBuf = nextTemp();
                        string payPtr = nextTemp();
                        EmitEntryAlloca(tmpBuf, vTy.LlvmType, vTy.Align);
                        ir.Line($"store {vTy.LlvmType} {cur}, ptr {tmpBuf}");
                        ir.Line($"{payPtr} = getelementptr inbounds i8, ptr {tmpBuf}, i64 {vPayOff}");
                        if (pVal.Type.Size <= availBytes)
                        {
                            int storeAlign = Math.Min(vPayAlign, Math.Max(1, pVal.Type.Align));
                            ir.Line($"store {pVal.Type.LlvmType} {pVal.Value}, ptr {payPtr}, align {storeAlign}");
                        }
                        else
                        {
                            string pBuf = nextTemp();
                            EmitEntryAlloca(pBuf, pVal.Type.LlvmType, pVal.Type.Align);
                            ir.Line($"store {pVal.Type.LlvmType} {pVal.Value}, ptr {pBuf}");
                            neededDeclares.Add("declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)");
                            ir.Line($"call void @llvm.memcpy.p0.p0.i64(ptr {payPtr}, ptr {pBuf}, i64 {availBytes}, i1 false)");
                        }
                        string reloaded = nextTemp();
                        ir.Line($"{reloaded} = load {vTy.LlvmType}, ptr {tmpBuf}");
                        cur = reloaded;
                    }
                }
                StoreToPlace(ir, hdr, inst.Dst, cur, vTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CmpIsNull:
            {
                var (val, ty) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string res = nextTemp();
                ir.Line(ty.IsPointerLike
                    ? $"{res} = icmp eq ptr {val}, null"
                    : $"{res} = icmp eq {ty.LlvmType} {val}, 0");
                StoreToPlace(ir, hdr, inst.Dst, res, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CastPtr:
            {
                var (val, _) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                StoreToPlace(ir, hdr, inst.Dst, val, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CastPtrInt:
            {
                var (val, ty) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                string res = nextTemp();
                if (ty.IsPointerLike)
                    ir.Line($"{res} = ptrtoint ptr {val} to {layout.Target.SizeIntType}");
                else
                    ir.Line($"{res} = inttoptr {ty.LlvmType} {val} to ptr");
                var outTy = ty.IsPointerLike ? layout.SizeIntType : layout.PtrType;
                StoreToPlace(ir, hdr, inst.Dst, res, outTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            case EilOpCode.CastBit:
            {
                var (val, srcTy) = EvalOperand(ir, hdr, inst.Operands[0], slotInfo, slotType, ssaValues, nextTemp);
                var dstTy = layout.ResolveToken(inst.Token);
                if (srcTy.LlvmType == dstTy.LlvmType)
                {
                    StoreToPlace(ir, hdr, inst.Dst, val, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                string res = nextTemp();
                if (srcTy.LlvmType.StartsWith('i') && dstTy.LlvmType.StartsWith('i'))
                {
                    if (dstTy.Size > srcTy.Size)
                        ir.Line($"{res} = {(srcTy.IsSigned ? "sext" : "zext")} {srcTy.LlvmType} {val} to {dstTy.LlvmType}");
                    else
                        ir.Line($"{res} = trunc {srcTy.LlvmType} {val} to {dstTy.LlvmType}");
                }
                else if (srcTy.IsPointerLike && dstTy.LlvmType.StartsWith('i'))
                {
                    ir.Line($"{res} = ptrtoint ptr {val} to {dstTy.LlvmType}");
                }
                else if (srcTy.LlvmType.StartsWith('i') && dstTy.IsPointerLike)
                {
                    ir.Line($"{res} = inttoptr {srcTy.LlvmType} {val} to ptr");
                }
                else
                {
                    ir.Line($"{res} = bitcast {srcTy.LlvmType} {val} to {dstTy.LlvmType}");
                }
                StoreToPlace(ir, hdr, inst.Dst, res, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }

            default:
                diagnostics.Add(new Eil2LlvmIrDiagnostic(
                    DiagnosticCodes.UnsupportedOpcode,
                    DiagnosticSeverity.Error,
                    $"Opcode '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}' is not yet implemented in Milestone 1.",
                    ctx));
                ir.Line($"; unimplemented opcode: {EilOpCodeInfo.GetMnemonic(inst.OpCode)}");
                return false;
        }
    }

    private bool EmitCall(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilInstruction inst,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp,
        string ctx)
    {
        var args = new List<(string Value, LlvmTypeInfo Type)>(inst.Operands.Length);
        foreach (var op in inst.Operands)
        {
            var evaluated = EvalOperand(ir, hdr, op, slotInfo, slotType, ssaValues, nextTemp);
            if (!evaluated.Type.IsZst)
                args.Add(evaluated);
        }

        // 1. Intercept IntrinsicBinding calls (same-module or resolved cross-module).
        uint opId = EilIntrinsicOps.None;
        bool isIntrinsic = graph is not null
            ? graph.TryResolveIntrinsicOp(module, inst.Token, out opId)
            : module.IntrinsicOpByTarget.TryGetValue(inst.Token, out opId) && opId != EilIntrinsicOps.None;
        if (isIntrinsic)
        {
            LlvmTypeInfo retTy = layout.PtrType;
            LlvmFuncSignature? irfSig = null;
            LlvmTypeInfo? irfOwnerType = null;
            if (graph is not null && graph.TryResolveFunc(module, inst.Token, out var irf))
            {
                var irfLayout = new TargetLayoutEngine(layout.Target, irf.Module, graph);
                irfSig = irfLayout.ResolveFuncSignature(irf.FuncRow);
                retTy = irfSig.ReturnType;
                if (irf.Row.Owner.Table == TableId.TypeDef)
                    irfOwnerType = irfLayout.ResolveToken(irf.Row.Owner);
            }
            else if (inst.Token.Table == TableId.FuncDef && inst.Token.Row < module.Meta.FuncDefs.Length)
            {
                irfSig = layout.ResolveFuncSignature((int)inst.Token.Row);
                retTy = irfSig.ReturnType;
                var fdOwner = module.Meta.FuncDefs[(int)inst.Token.Row].Owner;
                if (fdOwner.Table == TableId.TypeDef)
                    irfOwnerType = layout.ResolveToken(fdOwner);
            }

            CoerceBinaryIntrinsicArgs(ir, opId, args, irfSig, irfOwnerType, nextTemp);

            bool isNever = retTy.IsNever || opId is EilIntrinsicOps.SysExit or EilIntrinsicOps.SysTrap;
            if (retTy.IsZst && opId is >= EilIntrinsicOps.IEq and <= EilIntrinsicOps.PtrGe)
                retTy = new LlvmTypeInfo("i1", 1, 1, IsSigned: false);
            string? dstTmp = retTy.IsZst || isNever ? null : nextTemp();
            if (intrinsics.TryEmitCall(ir, opId, dstTmp, retTy, args, nextTemp, ctx, out var emittedTy))
            {
                if (isNever)
                    return true;
                if (dstTmp is not null)
                    StoreToPlace(ir, hdr, inst.Dst, dstTmp, emittedTy, slotInfo, slotType, ssaValues, nextTemp);
                return false;
            }
        }

        // 2. Direct call to FuncDef (same-module or resolved across ModuleGraph), with MethodSpec specialization.
        string calleeName;
        LlvmFuncSignature calleeSig;
        if (graph is not null && graph.TryResolveFunc(module, inst.Token, out var rf, args.Count))
        {
            var calleeEnv = GenericEnv.DecodeMethodSpec(module, graph, inst.Token, genericEnv);
            var effEnv = calleeEnv ?? genericEnv;

            // Inline zero-body core/runtime intrinsics (Reference.Arrow, Slice.FromRawParts, PtrByteOffset, Metadata.SizeOf/AlignOf).
            if (rf.Row.Flags.HasFlag(FuncFlags.Intrinsic) && !rf.Module.TryGetBody(rf.FuncRow, out _))
            {
                string fnSimple = rf.Module.GetString(rf.Row.NameStr);
                string ownerSimple = rf.Row.Owner.Table == TableId.TypeDef ? rf.Module.GetTypeName(rf.Row.Owner) : string.Empty;
                if (ownerSimple == "Metadata" && fnSimple is "SizeOf" or "AlignOf" or "Size" or "Align" &&
                    effEnv is not null)
                {
                    if (effEnv.TryGetMetadataSizeAlign(layout.Target, graph, out int metaSize, out int metaAlign))
                    {
                        int val = fnSimple is "SizeOf" or "Size" ? metaSize : metaAlign;
                        StoreToPlace(ir, hdr, inst.Dst, val.ToString(CultureInfo.InvariantCulture), layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                        return false;
                    }
                    if (fnSimple is "Size" or "Align" && args.Count >= 1 && effEnv.TypeArgs.Length > 0 &&
                        effEnv.TypeArgs[0].TryGetBaseNominal(out var metaNom) && metaNom.Row.TypeKind == TypeKind.Trait)
                    {
                        // Fat pointer { data, vtable } -> vtable[0] (%__eisho_TypeInfo) -> size@8 / align@16.
                        string fatLoaded = args[0].Type.LlvmType == layout.DynType.LlvmType
                            ? args[0].Value
                            : nextTemp();
                        if (args[0].Type.LlvmType != layout.DynType.LlvmType)
                            ir.Line($"{fatLoaded} = load {layout.DynType.LlvmType}, ptr {args[0].Value}");
                        string vtPtr = ExtractDynField(ir, fatLoaded, layout.DynType, 1, nextTemp);
                        string tiPtr = nextTemp();
                        ir.Line($"{tiPtr} = load ptr, ptr {vtPtr}");
                        int fieldOff = fnSimple == "Size" ? 8 : 16;
                        string fPtr = nextTemp();
                        ir.Line($"{fPtr} = getelementptr inbounds i8, ptr {tiPtr}, i64 {fieldOff}");
                        string fVal = nextTemp();
                        ir.Line($"{fVal} = load {layout.SizeIntType.LlvmType}, ptr {fPtr}");
                        StoreToPlace(ir, hdr, inst.Dst, fVal, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                        return false;
                    }
                }
                if ((ownerSimple == "TypeInfo" && fnSimple == "Of") || fnSimple == "GetTypeInfo")
                {
                    string? tiPtrVal = null;
                    if (args.Count >= 1 && (args[0].Type.IsDyn || args[0].Type.LlvmType == layout.DynType.LlvmType))
                    {
                        string vtPtr = ExtractDynField(ir, args[0].Value, layout.DynType, 1, nextTemp);
                        string tiPtr = nextTemp();
                        ir.Line($"{tiPtr} = load ptr, ptr {vtPtr}, align {layout.Target.PointerBytes}");
                        tiPtrVal = tiPtr;
                    }
                    else
                    {
                        bool recvIsClass = effEnv is { TypeArgs.Length: > 0 } &&
                            effEnv.TypeArgs[0].TryGetBaseNominal(out var tiNom) &&
                            tiNom.Row.TypeKind == TypeKind.Class;
                        if (fnSimple == "GetTypeInfo" && args.Count >= 1 && recvIsClass && args[0].Type.IsPointerLike)
                        {
                            string vtPtr = nextTemp();
                            ir.Line($"{vtPtr} = load ptr, ptr {args[0].Value}, align {layout.Target.PointerBytes}");
                            string tiPtr = nextTemp();
                            ir.Line($"{tiPtr} = load ptr, ptr {vtPtr}, align {layout.Target.PointerBytes}");
                            tiPtrVal = tiPtr;
                        }
                        else if (vtables is not null && effEnv is { TypeArgs.Length: > 0 })
                        {
                            if (effEnv.TypeArgs[0].TryGetBaseNominal(out var staticNom) &&
                                effEnv.TypeArgs[0].Kind == ResolvedTypeArgKind.Nominal)
                            {
                                tiPtrVal = vtables.GetTypeInfoSymbol(staticNom.Module, staticNom.Token);
                            }
                            else
                            {
                                tiPtrVal = vtables.GetOrCreateSyntheticTypeInfo(effEnv.TypeArgs[0]);
                            }
                        }
                    }

                    // TypeInfo.Of<T>() / GetTypeInfo() return TypeInfo&'static (direct .rodata pointer, zero 32-byte copy).
                    StoreToPlace(ir, hdr, inst.Dst, tiPtrVal ?? "null", layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (TryEmitReflectionIntrinsic(ir, hdr, inst, fnSimple, args, slotInfo, slotType, ssaValues, nextTemp))
                    return false;
                if (TryEmitAtomicIntrinsic(ir, hdr, inst, fnSimple, args, slotInfo, slotType, ssaValues, nextTemp))
                    return false;
                if (fnSimple is "Arrow" or "ArrowMut" && args.Count >= 1)
                {
                    bool srcIsDirect = inst.Operands.Length > 0 &&
                                       inst.Operands[0].Kind != EilOperandKind.Const &&
                                       inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                       currentDirectRefVars.Contains(inst.Operands[0].Place.VarIndex);
                    bool srcIsPtrToThinPtr = inst.Operands.Length > 0 &&
                                             inst.Operands[0].Kind != EilOperandKind.Const &&
                                             inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                             currentPtrToThinPtrVars.Contains(inst.Operands[0].Place.VarIndex);
                    bool isRawIndirection = ownerSimple is "Pointer" or "MutablePointer" ||
                                            (ownerSimple is "Reference" or "MutableReference" or "OutReference" && srcIsPtrToThinPtr);
                    if (!srcIsDirect && isRawIndirection && args[0].Type.IsPointerLike)
                    {
                        string derefVal = nextTemp();
                        ir.Line($"{derefVal} = load ptr, ptr {args[0].Value}");
                        StoreToPlace(ir, hdr, inst.Dst, derefVal, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                        if (inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                            currentDirectRefVars.Add(inst.Dst.VarIndex);
                        return false;
                    }
                    StoreToPlace(ir, hdr, inst.Dst, args[0].Value, args[0].Type, slotInfo, slotType, ssaValues, nextTemp);
                    if (srcIsDirect && inst.Dst.RootKind == EilPlaceRootKind.Var && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                        currentDirectRefVars.Add(inst.Dst.VarIndex);
                    return false;
                }
                if (fnSimple is "FromRawParts" or "FromRawPartsMut" && args.Count >= 2)
                {
                    string len64 = CoerceIntSimple(ir, args[1].Value, args[1].Type.LlvmType, layout.Target.SizeIntType, nextTemp);
                    string s0 = nextTemp();
                    string s1 = nextTemp();
                    ir.Line($"{s0} = insertvalue {layout.SliceType.LlvmType} poison, ptr {args[0].Value}, 0");
                    ir.Line($"{s1} = insertvalue {layout.SliceType.LlvmType} {s0}, {layout.Target.SizeIntType} {len64}, 1");
                    StoreToPlace(ir, hdr, inst.Dst, s1, layout.SliceType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (fnSimple is "PtrByteOffset" or "PtrByteOffsetMut" && args.Count >= 2)
                {
                    string off = CoerceIntSimple(ir, args[1].Value, args[1].Type.LlvmType, layout.Target.SizeIntType, nextTemp);
                    string p = nextTemp();
                    ir.Line($"{p} = getelementptr inbounds i8, ptr {args[0].Value}, {layout.Target.SizeIntType} {off}");
                    StoreToPlace(ir, hdr, inst.Dst, p, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (fnSimple is "PtrFromAddress" or "PtrFromAddressMut" && args.Count >= 1)
                {
                    string addrInt = CoerceIntSimple(ir, args[0].Value, args[0].Type.LlvmType, layout.Target.SizeIntType, nextTemp);
                    string p = nextTemp();
                    if (args[0].Type.IsPointerLike)
                        ir.Line($"{p} = select i1 true, ptr {args[0].Value}, ptr {args[0].Value}");
                    else
                        ir.Line($"{p} = inttoptr {layout.Target.SizeIntType} {addrInt} to ptr");
                    StoreToPlace(ir, hdr, inst.Dst, p, layout.PtrType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (fnSimple == "Uninit")
                {
                    var retTy = inst.Dst.RootKind == EilPlaceRootKind.Var && slotType.TryGetValue(inst.Dst.VarIndex, out var rt) ? rt : layout.PtrType;
                    if (!retTy.IsZst)
                        StoreToPlace(ir, hdr, inst.Dst, "undef", retTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (fnSimple == "WriteUninit" && args.Count >= 2)
                {
                    if (!args[1].Type.IsZst)
                        ir.Line($"store {args[1].Type.LlvmType} {args[1].Value}, ptr {args[0].Value}");
                    return false;
                }
                if (fnSimple == "PtrRead" && args.Count >= 1)
                {
                    var retTy = inst.Dst.RootKind == EilPlaceRootKind.Var && slotType.TryGetValue(inst.Dst.VarIndex, out var rt) ? rt : layout.PtrType;
                    if (!retTy.IsZst)
                    {
                        string v = nextTemp();
                        ir.Line($"{v} = load {retTy.LlvmType}, ptr {args[0].Value}");
                        StoreToPlace(ir, hdr, inst.Dst, v, retTy, slotInfo, slotType, ssaValues, nextTemp);
                    }
                    return false;
                }
                if (fnSimple is "ReinterpAs" or "Transmute" && args.Count == 1)
                {
                    var srcTy = args[0].Type;
                    LlvmTypeInfo dstTy = srcTy;
                    if (inst.Dst.RootKind == EilPlaceRootKind.Var &&
                        (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                        slotType.TryGetValue(inst.Dst.VarIndex, out var rt))
                    {
                        dstTy = rt;
                    }
                    else if (effEnv is { TypeArgs.Length: >= 2 })
                    {
                        dstTy = layout.ResolveTypeArg(effEnv.TypeArgs[1]);
                    }

                    if (srcTy.IsZst || dstTy.IsZst)
                    {
                        if (srcTy.IsZst != dstTy.IsZst)
                        {
                            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                                DiagnosticCodes.IrVerificationFailed,
                                DiagnosticSeverity.Error,
                                $"'{fnSimple}' cannot reinterpret between zero-sized type '{srcTy.LlvmType}' and '{dstTy.LlvmType}' ({dstTy.Size} bytes).",
                                ctx));
                        }
                        return false;
                    }

                    if (srcTy.LlvmType == dstTy.LlvmType || (srcTy.IsPointerLike && dstTy.IsPointerLike))
                    {
                        StoreToPlace(ir, hdr, inst.Dst, args[0].Value, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                        return false;
                    }

                    if (srcTy.Size != dstTy.Size)
                    {
                        diagnostics.Add(new Eil2LlvmIrDiagnostic(
                            DiagnosticCodes.IrVerificationFailed,
                            DiagnosticSeverity.Error,
                            $"'{fnSimple}' size mismatch: cannot reinterpret '{srcTy.LlvmType}' ({srcTy.Size} bytes) as '{dstTy.LlvmType}' ({dstTy.Size} bytes).",
                            ctx));
                        return false;
                    }

                    string v = nextTemp();
                    if (IsDirectBitcastScalar(srcTy.LlvmType) && IsDirectBitcastScalar(dstTy.LlvmType))
                    {
                        ir.Line($"{v} = bitcast {srcTy.LlvmType} {args[0].Value} to {dstTy.LlvmType}");
                    }
                    else if (fnSimple == "ReinterpAs" && srcTy.IsPointerLike && dstTy.LlvmType.StartsWith('i'))
                    {
                        ir.Line($"{v} = ptrtoint ptr {args[0].Value} to {dstTy.LlvmType}");
                    }
                    else if (fnSimple == "ReinterpAs" && srcTy.LlvmType.StartsWith('i') && dstTy.IsPointerLike)
                    {
                        ir.Line($"{v} = inttoptr {srcTy.LlvmType} {args[0].Value} to ptr");
                    }
                    else
                    {
                        string tmp = nextTemp();
                        EmitEntryAlloca(tmp, srcTy.LlvmType);
                        ir.Line($"store {srcTy.LlvmType} {args[0].Value}, ptr {tmp}");
                        ir.Line($"{v} = load {dstTy.LlvmType}, ptr {tmp}");
                    }
                    StoreToPlace(ir, hdr, inst.Dst, v, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
                if (fnSimple == "DropInPlace")
                {
                    if (args.Count >= 1 && effEnv is { TypeArgs.Length: > 0 })
                    {
                        var targetArg = effEnv.TypeArgs[0];
                        if (targetArg.TryGetBaseNominal(out var targetNom) && targetNom.Row.TypeKind == TypeKind.Trait)
                        {
                            // Fat pointer drop via vtable header slot 1 (drop_fn).
                            string fatVal = args[0].Value;
                            var fatTy = args[0].Type;
                            string dataPtr = fatTy.LlvmType == layout.DynType.LlvmType
                                ? ExtractDynField(ir, fatVal, fatTy, 0, nextTemp)
                                : nextTemp();
                            string vtPtr = fatTy.LlvmType == layout.DynType.LlvmType
                                ? ExtractDynField(ir, fatVal, fatTy, 1, nextTemp)
                                : nextTemp();
                            if (fatTy.LlvmType != layout.DynType.LlvmType)
                            {
                                string loadedFat = nextTemp();
                                ir.Line($"{loadedFat} = load {layout.DynType.LlvmType}, ptr {fatVal}");
                                dataPtr = ExtractDynField(ir, loadedFat, layout.DynType, 0, nextTemp);
                                vtPtr = ExtractDynField(ir, loadedFat, layout.DynType, 1, nextTemp);
                            }
                            string vtNotNull = nextTemp();
                            ir.Line($"{vtNotNull} = icmp ne ptr {vtPtr}, null");
                            string lblId = nextTemp().TrimStart('%');
                            string checkLbl = $"dtor_chk_{lblId}";
                            string callLbl = $"dtor_call_{lblId}";
                            string doneLbl = $"dtor_done_{lblId}";
                            ir.Line($"br i1 {vtNotNull}, label %{checkLbl}, label %{doneLbl}");
                            ir.Label(checkLbl);
                            string dropSlot = nextTemp();
                            ir.Line($"{dropSlot} = getelementptr inbounds ptr, ptr {vtPtr}, i64 1");
                            string dropFn = nextTemp();
                            ir.Line($"{dropFn} = load ptr, ptr {dropSlot}");
                            string fnNotNull = nextTemp();
                            ir.Line($"{fnNotNull} = icmp ne ptr {dropFn}, null");
                            ir.Line($"br i1 {fnNotNull}, label %{callLbl}, label %{doneLbl}");
                            ir.Label(callLbl);
                            ir.Line($"call void {dropFn}(ptr {dataPtr})");
                            ir.Line($"br label %{doneLbl}");
                            ir.Label(doneLbl);
                        }
                        else
                        {
                            TryEmitDropForResolvedType(ir, args[0].Value, targetArg, nextTemp);
                        }
                    }
                    return false;
                }
                if (fnSimple is "MemoryCopy" or "MemoryMove" && args.Count >= 3)
                {
                    string intrinsic = fnSimple == "MemoryMove" ? "@llvm.memmove.p0.p0.i64" : "@llvm.memcpy.p0.p0.i64";
                    neededDeclares.Add($"declare void {intrinsic}(ptr, ptr, i64, i1)");
                    string len64 = args[2].Type.LlvmType == "i64" ? args[2].Value : CoerceIntSimple(ir, args[2].Value, args[2].Type.LlvmType, "i64", nextTemp);
                    ir.Line($"call void {intrinsic}(ptr {args[0].Value}, ptr {args[1].Value}, i64 {len64}, i1 false)");
                    return false;
                }
                if (fnSimple == "MemorySet" && args.Count >= 3)
                {
                    neededDeclares.Add("declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)");
                    string val8 = args[1].Type.LlvmType == "i8" ? args[1].Value : CoerceIntSimple(ir, args[1].Value, args[1].Type.LlvmType, "i8", nextTemp);
                    string len64 = args[2].Type.LlvmType == "i64" ? args[2].Value : CoerceIntSimple(ir, args[2].Value, args[2].Type.LlvmType, "i64", nextTemp);
                    ir.Line($"call void @llvm.memset.p0.i64(ptr {args[0].Value}, i8 {val8}, i64 {len64}, i1 false)");
                    return false;
                }
            }

            // Static trait-bound dispatch (e.g. Allocator.Allocate / Hashable.Hash / Equatable.Equals inside a specialized body),
            // falling through to dynamic vtable dispatch for true dyn Trait fat pointers (e.g. Console.Out: Writer mut&).
            if (rf.Row.Owner.Table == TableId.TypeDef &&
                rf.Row.Owner.Row < rf.Module.Meta.TypeDefs.Length &&
                rf.Module.Meta.TypeDefs[(int)rf.Row.Owner.Row].TypeKind == TypeKind.Trait)
            {
                bool resolvedStatic = false;
                ResolvedTypeArg? receiverHint = null;
                if (inst.Operands.Length > 0 &&
                    inst.Operands[0].Kind is EilOperandKind.Copy or EilOperandKind.Move &&
                    inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                    (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                    currentSlotResolvedTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var hintArg))
                {
                    receiverHint = hintArg;
                }
                if ((effEnv is not null || receiverHint is not null) &&
                    (effEnv ?? new GenericEnv(Array.Empty<ResolvedTypeArg>())).TryResolveTraitMethod(rf, graph, receiverHint, out var concreteTraitImpl, out var concreteTraitEnv))
                {
                    rf = concreteTraitImpl;
                    if (concreteTraitEnv is not null)
                        calleeEnv = concreteTraitEnv;
                    resolvedStatic = true;

                    // If the resolved concrete trait impl is itself an intrinsic (e.g. Int32.LessThan from RangeIterator<T>),
                    // emit it inline instead of calling a nonexistent symbol.
                    if (graph.TryResolveIntrinsicOp(rf.Module, rf.Token, out uint traitOpId))
                    {
                        var traitLayout = new TargetLayoutEngine(layout.Target, rf.Module, graph);
                        var traitSig = traitLayout.ResolveFuncSignature(rf.FuncRow);
                        LlvmTypeInfo? traitOwnerType = rf.Row.Owner.Table == TableId.TypeDef ? traitLayout.ResolveToken(rf.Row.Owner) : null;
                        CoerceBinaryIntrinsicArgs(ir, traitOpId, args, traitSig, traitOwnerType, nextTemp);
                        LlvmTypeInfo traitRetTy = traitSig.ReturnType;
                        bool traitIsNever = traitRetTy.IsNever || traitOpId is EilIntrinsicOps.SysExit or EilIntrinsicOps.SysTrap;
                        string? traitDstTmp = traitRetTy.IsZst || traitIsNever ? null : nextTemp();
                        if (intrinsics.TryEmitCall(ir, traitOpId, traitDstTmp, traitRetTy, args, nextTemp, ctx, out var traitEmittedTy))
                        {
                            if (traitIsNever)
                                return true;
                            if (traitDstTmp is not null)
                                StoreToPlace(ir, hdr, inst.Dst, traitDstTmp, traitEmittedTy, slotInfo, slotType, ssaValues, nextTemp);
                            return false;
                        }
                    }
                }
                if (!resolvedStatic)
                {
                    // Static fast path: invoking Callable / CallableMut / CallableOnce on a concrete Function<...> pointer.
                    string traitOwnerName = rf.Row.Owner.Table == TableId.TypeDef ? rf.Module.GetTypeName(rf.Row.Owner) : string.Empty;
                    if (args.Count > 0 && args[0].Type.IsPointerLike && !args[0].Type.IsDyn &&
                        traitOwnerName is "Callable" or "CallableMut" or "CallableOnce" or "Std::Callable" or "Std::CallableMut" or "Std::CallableOnce")
                    {
                        var fnHint = receiverHint is { Kind: ResolvedTypeArgKind.Function }
                            ? receiverHint
                            : (effEnv is not null ? Array.Find(effEnv.TypeArgs, a => a.Kind == ResolvedTypeArgKind.Function) : null);
                        if (fnHint is not null)
                        {
                            var fnRetTy = fnHint.Element is not null ? layout.ResolveTypeArg(fnHint.Element) : LlvmTypeInfo.Void();
                            var callArgs = new List<string>(Math.Max(0, args.Count - 1));
                            for (int i = 1; i < args.Count; i++)
                            {
                                if (!args[i].Type.IsZst)
                                    callArgs.Add($"{args[i].Type.LlvmType} {args[i].Value}");
                            }
                            if (fnRetTy.IsZst)
                                ir.Line($"call void {args[0].Value}({string.Join(", ", callArgs)})");
                            else
                            {
                                string callRes = nextTemp();
                                ir.Line($"{callRes} = call {fnRetTy.LlvmType} {args[0].Value}({string.Join(", ", callArgs)})");
                                StoreToPlace(ir, hdr, inst.Dst, callRes, fnRetTy, slotInfo, slotType, ssaValues, nextTemp);
                            }
                            return false;
                        }
                    }

                    if (vtables is null || args.Count == 0)
                    {
                        diagnostics.Add(new Eil2LlvmIrDiagnostic(
                            DiagnosticCodes.DynamicFeatureDeferred,
                            DiagnosticSeverity.Error,
                            $"Dynamic trait dispatch call '{rf.LlvmName}' requires vtable emitter and receiver argument.",
                            ctx));
                        ir.Line($"; deferred dynamic trait dispatch: {rf.LlvmName}");
                        return false;
                    }
                    int slot = vtables.ResolveTraitSlot(rf.Module, rf.Token);
                    var tLayout = new TargetLayoutEngine(layout.Target, rf.Module, graph);
                    var tSig = tLayout.ResolveFuncSignature(rf.FuncRow);
                    var restArgs = args.GetRange(1, args.Count - 1);
                    EmitDynCallCore(ir, hdr, inst.Dst, args[0].Value, args[0].Type, rf.Row.Owner, slot, restArgs, tSig.ReturnType, slotInfo, slotType, ssaValues, nextTemp);
                    return false;
                }
            }

            bool ownerIsGenericType = rf.Row.Owner.Table == TableId.TypeDef &&
                                      rf.Row.Owner.Row < rf.Module.Meta.TypeDefs.Length &&
                                      rf.Module.Meta.TypeDefs[(int)rf.Row.Owner.Row].Flags.HasFlag(TypeFlags.IsGenericDef);
            bool isOpenTarget = rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                                rf.Row.Owner.Table == TableId.ExtensionDef ||
                                ownerIsGenericType ||
                                (rf.Module.TryGetBody(rf.FuncRow, out var targetBody) && targetBody is not null && targetBody.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
            var callSpecEnv = isOpenTarget && calleeEnv is not null && !calleeEnv.IsEmpty ? calleeEnv : null;
            calleeName = callSpecEnv is not null ? callSpecEnv.FormatMangled(rf.LlvmName) : rf.LlvmName;
            var defLayout = new TargetLayoutEngine(layout.Target, rf.Module, graph);
            calleeSig = defLayout.ResolveFuncSignature(rf.FuncRow, callSpecEnv?.TypeArgs);
            bool willEmitBody = false;
            if (!rf.Row.Flags.HasFlag(FuncFlags.Extern) &&
                rf.Module.TryGetBody(rf.FuncRow, out var depBody) &&
                depBody is not null)
            {
                if (onSpecReferenced is not null)
                    onSpecReferenced(rf, callSpecEnv);
                else
                    onFuncReferenced?.Invoke(rf);
                willEmitBody = true;
            }

            if (!willEmitBody)
            {
                string declRet = calleeSig.ReturnType.IsZst || calleeSig.ReturnType.IsNever ? "void" : calleeSig.ReturnType.LlvmType;
                var declParams = new List<string>(args.Count);
                foreach (var (_, t) in args)
                    declParams.Add(t.LlvmType);
                string declPrefix = $"declare {declRet} {LlvmIrBuilder.Global(calleeName)}(";
                if (!HasDeclareForSymbol(LlvmIrBuilder.Global(calleeName)))
                {
                    string decl = $"{declPrefix}{string.Join(", ", declParams)})";
                    if (calleeSig.ReturnType.IsNever) decl += " noreturn";
                    neededDeclares.Add(decl);
                }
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
            var declParams = new List<string>(args.Count);
            foreach (var (_, t) in args)
                declParams.Add(t.LlvmType);
            if (!HasDeclareForSymbol(LlvmIrBuilder.Global(calleeName)))
                neededDeclares.Add($"declare void {LlvmIrBuilder.Global(calleeName)}({string.Join(", ", declParams)})");
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.UnresolvedToken,
                DiagnosticSeverity.Warning,
                $"Unresolved call target '{inst.Token.ToNamedString()}' lowered as extern declaration.",
                ctx));
        }

        var llvmArgs = new List<string>(args.Count);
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
                if (TryParseTaggedEnum(t, out string tTagTy, out _, out _, out _, out _, out _) && expTy.LlvmType is "i8" or "i16" or "i32" or "i64")
                {
                    string disc = nextTemp();
                    ir.Line($"{disc} = extractvalue {t.LlvmType} {v}, 0");
                    v = expTy.LlvmType == tTagTy ? disc : EmitIntCoerce(ir, disc, tTagTy, expTy.LlvmType, nextTemp);
                    t = expTy;
                }
                else if (t.LlvmType.StartsWith('i') && expTy.LlvmType.StartsWith('i') && t.LlvmType != expTy.LlvmType)
                {
                    v = EmitIntCoerce(ir, v, t.LlvmType, expTy.LlvmType, nextTemp);
                    t = expTy;
                }
                else if (t.IsSlice && expTy.IsPointerLike)
                {
                    // Str / Slice instance receivers take `ptr` to `{ ptr, len }` while non-receiver `Str&` params pass `{ ptr, len }` by value.
                    string spill = nextTemp();
                    EmitEntryAlloca(spill, t.LlvmType, Math.Max(1, t.Align));
                    ir.Line($"store {t.LlvmType} {v}, ptr {spill}, align {Math.Max(1, t.Align)}");
                    v = spill;
                    t = expTy;
                }
                else if (t.IsPointerLike && expTy.IsSlice)
                {
                    string loaded = nextTemp();
                    ir.Line($"{loaded} = load {expTy.LlvmType}, ptr {v}, align {Math.Max(1, expTy.Align)}");
                    v = loaded;
                    t = expTy;
                }
                sigIdx++;
            }
            llvmArgs.Add($"{t.LlvmType} {v}");
        }

        bool isVoid = calleeSig.ReturnType.IsZst || calleeSig.ReturnType.IsNever;
        string retTypeStr = isVoid ? "void" : calleeSig.ReturnType.LlvmType;
        string callPrefix = inst.OpCode == EilOpCode.TailCall ? "tail call" : "call";
        if (isVoid)
        {
            ir.Line($"{callPrefix} void {LlvmIrBuilder.Global(calleeName)}({string.Join(", ", llvmArgs)})");
            if (calleeSig.ReturnType.IsNever)
            {
                ir.Line("unreachable");
                return true;
            }
            if (inst.OpCode == EilOpCode.TailCall)
            {
                ir.Line("ret void");
                return true;
            }
        }
        else
        {
            string res = nextTemp();
            ir.Line($"{res} = {callPrefix} {retTypeStr} {LlvmIrBuilder.Global(calleeName)}({string.Join(", ", llvmArgs)})");
            if (inst.OpCode == EilOpCode.TailCall)
            {
                ir.Line($"ret {retTypeStr} {res}");
                return true;
            }
            StoreToPlace(ir, hdr, inst.Dst, res, calleeSig.ReturnType, slotInfo, slotType, ssaValues, nextTemp);
        }

        return false;
    }

    private (string Value, LlvmTypeInfo Type) EvalOperand(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilOperand op,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        if (op.Kind == EilOperandKind.Const)
            return EvalConst(ir, op.Const, nextTemp);

        var place = op.Place;
        if (place.RootKind == EilPlaceRootKind.Var && (place.Projections is null || place.Projections.Length == 0))
        {
            if (ssaValues.TryGetValue(place.VarIndex, out var ssa))
                return ssa;
            var ty = slotType.TryGetValue(place.VarIndex, out var st) ? st : layout.PtrType;
            if (ty.IsZst || !slotInfo.NeedsAlloca.Contains(place.VarIndex))
                return ("undef", ty);
            string loaded = nextTemp();
            ir.Line($"{loaded} = load {ty.LlvmType}, ptr {SlotAllocaName(hdr, place.VarIndex)}");
            return (loaded, ty);
        }

        // Intercept Pointer.address (both `p.address` and `deref_ptr(p).address`) -> ptrtoint (never dereference!).
        if (place.Projections is { Length: > 0 } pArr &&
            pArr[^1].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
            IsPointerAddressField(pArr[^1].Token))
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
            var (baseVal, baseTy) = EvalOperand(ir, hdr, EilOperand.Copy(basePlace), slotInfo, slotType, ssaValues, nextTemp);
            string pInt = nextTemp();
            if (baseTy.IsPointerLike)
                ir.Line($"{pInt} = ptrtoint ptr {baseVal} to {layout.Target.SizeIntType}");
            else if (baseTy.IsSlice)
            {
                string bp = nextTemp();
                ir.Line($"{bp} = extractvalue {baseTy.LlvmType} {baseVal}, 0");
                ir.Line($"{pInt} = ptrtoint ptr {bp} to {layout.Target.SizeIntType}");
            }
            else
                ir.Line($"{pInt} = add {layout.Target.SizeIntType} 0, 0");
            return (pInt, layout.SizeIntType);
        }

        string addr = ComputePlaceAddress(ir, hdr, place, slotInfo, slotType, ssaValues, nextTemp);
        var pTy = ResolvePlaceType(place, slotType);
        if (pTy.IsZst)
            return ("undef", pTy);
        string val = nextTemp();
        ir.Line($"{val} = load {pTy.LlvmType}, ptr {addr}");
        return (val, pTy);
    }

    internal void ResolvePlacePrefixSliceInfo(
        EilPlace place,
        int indexProjPos,
        Dictionary<uint, LlvmTypeInfo> slotType,
        out bool isSlice,
        out LlvmTypeInfo? elemTy)
    {
        isSlice = false;
        elemTy = null;
        if (indexProjPos <= 0 || place.Projections is null)
        {
            if (place.RootKind == EilPlaceRootKind.Var)
            {
                if (slotType.TryGetValue(place.VarIndex, out var baseSt) && baseSt.IsSlice)
                    isSlice = true;
                if (currentSlotSliceElemTypes.TryGetValue(place.VarIndex, out var et) && !et.IsZst)
                {
                    elemTy = et;
                    isSlice = true;
                }
                else if (currentSlotArrayElemTypes.TryGetValue(place.VarIndex, out var aet) && !aet.IsZst)
                {
                    elemTy = aet;
                    isSlice = false;
                }
                else if (slotType.TryGetValue(place.VarIndex, out var arrSt) && arrSt.LlvmType.StartsWith('[') && arrSt.LlvmType.EndsWith(']'))
                {
                    int xPos = arrSt.LlvmType.IndexOf(" x ", StringComparison.Ordinal);
                    if (xPos > 1)
                    {
                        string inner = arrSt.LlvmType[(xPos + 3)..^1].Trim();
                        elemTy = inner switch
                        {
                            "i1" => new LlvmTypeInfo("i1", 1, 1),
                            "i8" => new LlvmTypeInfo("i8", 1, 1),
                            "i16" => new LlvmTypeInfo("i16", 2, 2, IsSigned: true),
                            "i32" => new LlvmTypeInfo("i32", 4, 4, IsSigned: true),
                            "i64" => new LlvmTypeInfo("i64", 8, 8, IsSigned: true),
                            "float" => new LlvmTypeInfo("float", 4, 4),
                            "double" => new LlvmTypeInfo("double", 8, 8),
                            "ptr" => layout.PtrType,
                            _ => null
                        };
                        isSlice = false;
                    }
                }
            }
            else
            {
                uint gBlob = 0;
                if (place.GlobalToken.Table == TableId.GlobalDef && place.GlobalToken.Row < module.Meta.GlobalDefs.Length)
                    gBlob = module.Meta.GlobalDefs[(int)place.GlobalToken.Row].TypeBlob;
                else if (place.GlobalToken.Table == TableId.FieldDef && place.GlobalToken.Row < module.Meta.FieldDefs.Length)
                    gBlob = module.Meta.FieldDefs[(int)place.GlobalToken.Row].TypeBlob;

                if (gBlob != 0)
                {
                    if (layout.ResolveBlobSliceElemType(gBlob) is { IsZst: false } gse)
                    {
                        elemTy = gse;
                        isSlice = true;
                    }
                    else if (layout.ResolveBlobArrayElemType(gBlob) is { IsZst: false } gae)
                    {
                        elemTy = gae;
                        isSlice = false;
                    }
                }
            }
            return;
        }

        var prev = place.Projections[indexProjPos - 1];
        if (prev.Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec)
        {
            if (TryResolveFieldProjectionType(place, indexProjPos - 1, out var fieldTy, out var se))
            {
                isSlice = fieldTy.IsSlice;
                elemTy = se;
            }
            return;
        }

        if (prev.Kind is EilPlaceProjKind.DerefRef or EilPlaceProjKind.DerefPtr)
        {
            if (indexProjPos == 1 && place.RootKind == EilPlaceRootKind.Var)
            {
                if (currentSlotPointeeTypes.TryGetValue(place.VarIndex, out var pt) && pt.IsSlice)
                    isSlice = true;
                if (currentSlotSliceElemTypes.TryGetValue(place.VarIndex, out var et) && !et.IsZst)
                    elemTy = et;
                return;
            }
            if (indexProjPos >= 2 &&
                place.Projections[indexProjPos - 2].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
                TryResolveFieldProjectionType(place, indexProjPos - 2, out var fieldTy, out var se))
            {
                isSlice = fieldTy.IsSlice;
                elemTy = se;
            }
        }
    }

    internal bool TryResolveFieldProjectionType(
        EilPlace place,
        int fieldProjIdx,
        out LlvmTypeInfo fieldTy,
        out LlvmTypeInfo? sliceElemTy)
    {
        fieldTy = LlvmTypeInfo.Void();
        sliceElemTy = null;
        if (place.Projections is null || fieldProjIdx < 0 || fieldProjIdx >= place.Projections.Length)
            return false;
        var fProj = place.Projections[fieldProjIdx];
        if (fProj.Kind is not (EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec))
            return false;

        var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;
        if (TryGetOwnerTypeArgs(place, fieldProjIdx) is { Length: > 0 } ownerArgs)
            typeArgs = ownerArgs;

        if (graph is not null && graph.TryResolveField(module, fProj.Token, out var rf))
        {
            var rfLayout = ReferenceEquals(rf.Module, module) ? layout : new TargetLayoutEngine(layout.Target, rf.Module, graph);
            fieldTy = rfLayout.ResolveBlobType(rf.Row.TypeBlob, typeArgs);
            if (rfLayout.ResolveBlobSliceElemType(rf.Row.TypeBlob, typeArgs) is { IsZst: false } se)
                sliceElemTy = se;
            return true;
        }
        if (fProj.Token.Table == TableId.FieldDef && fProj.Token.Row < module.Meta.FieldDefs.Length)
        {
            uint blob = module.Meta.FieldDefs[(int)fProj.Token.Row].TypeBlob;
            fieldTy = layout.ResolveBlobType(blob, typeArgs);
            if (layout.ResolveBlobSliceElemType(blob, typeArgs) is { IsZst: false } se)
                sliceElemTy = se;
            return true;
        }
        return false;
    }

    internal bool IsPointerAddressField(MetaToken tok)
    {
        if (tok.Table == TableId.FieldDef && tok.Row < module.Meta.FieldDefs.Length)
        {
            if (module.GetString(module.Meta.FieldDefs[(int)tok.Row].NameStr) != "address")
                return false;
            if (graph is not null && graph.TryResolveField(module, tok, out var rf) && rf.OwnerTypeRow >= 0 && rf.OwnerTypeRow < rf.Module.Meta.TypeDefs.Length)
            {
                string ownerName = rf.Module.GetTypeName(MetaToken.Make(TableId.TypeDef, (uint)rf.OwnerTypeRow));
                return ownerName is "Pointer" or "MutPointer" or "Reference" or "MutReference" or "OutReference" or "Function" or "Method"
                    or "Std::Pointer" or "Std::MutPointer" or "Std::Reference" or "Std::MutReference" or "Std::Function" or "Std::Method";
            }
            return false;
        }
        if (tok.Table == TableId.MemberRef && tok.Row < module.Meta.MemberRefs.Length)
        {
            var mr = module.Meta.MemberRefs[(int)tok.Row];
            if (module.GetString(mr.NameStr) != "address")
                return false;
            if (graph is not null && graph.TryResolveField(module, tok, out var rf) && rf.OwnerTypeRow >= 0 && rf.OwnerTypeRow < rf.Module.Meta.TypeDefs.Length)
            {
                string ownerName = rf.Module.GetTypeName(MetaToken.Make(TableId.TypeDef, (uint)rf.OwnerTypeRow));
                return ownerName is "Pointer" or "MutPointer" or "Reference" or "MutReference" or "OutReference" or "Function" or "Method"
                    or "Std::Pointer" or "Std::MutPointer" or "Std::Reference" or "Std::MutReference" or "Std::Function" or "Std::Method";
            }
            return false;
        }
        return false;
    }

    internal LlvmTypeInfo ResolvePlaceType(EilPlace place, Dictionary<uint, LlvmTypeInfo> slotType)
    {
        if (place.Projections is { Length: > 0 } projs)
        {
            var last = projs[^1];
            if (last.Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec)
            {
                var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;
                if (place.RootKind == EilPlaceRootKind.Var &&
                    TryGetOwnerTypeArgs(place, projs.Length - 1) is { Length: > 0 } ownerArgs)
                {
                    typeArgs = ownerArgs;
                }
                if (graph is not null && graph.TryResolveField(module, last.Token, out var rf))
                {
                    var rfLayout = ReferenceEquals(rf.Module, module) ? layout : new TargetLayoutEngine(layout.Target, rf.Module, graph);
                    return rfLayout.ResolveBlobType(rf.Row.TypeBlob, typeArgs);
                }
                if (last.Token.Table == TableId.FieldDef && last.Token.Row < module.Meta.FieldDefs.Length)
                    return layout.ResolveBlobType(module.Meta.FieldDefs[(int)last.Token.Row].TypeBlob, typeArgs);
            }
            if (last.Kind is EilPlaceProjKind.DerefRef or EilPlaceProjKind.DerefPtr)
            {
                if (projs.Length >= 2 &&
                    projs[^2].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
                    TryResolveFieldProjectionType(place, projs.Length - 2, out var prevFieldTy, out _) &&
                    prevFieldTy.IsSlice)
                    return layout.SliceType;
                if (place.RootKind == EilPlaceRootKind.Var &&
                    currentSlotPointeeTypes.TryGetValue(place.VarIndex, out var pt) &&
                    !pt.IsZst)
                    return pt;
                return layout.PtrType;
            }
            if (last.Kind == EilPlaceProjKind.Index)
            {
                ResolvePlacePrefixSliceInfo(place, projs.Length - 1, slotType, out bool isSlice, out var elemTy);
                if (elemTy is { IsZst: false })
                    return elemTy;
                if (isSlice)
                    return new LlvmTypeInfo("i8", 1, 1);
                return layout.PtrType;
            }
            if (last.Kind == EilPlaceProjKind.Variant)
                return layout.PtrType;
            if (projs.Length == 1 &&
                last.Kind == EilPlaceProjKind.TupleElem &&
                place.RootKind == EilPlaceRootKind.Var &&
                slotType.TryGetValue(place.VarIndex, out var tupTy) &&
                tupTy.LlvmType.StartsWith("{ ") && tupTy.LlvmType.EndsWith(" }"))
            {
                var elemParts = SplitTopLevelTupleTypes(tupTy.LlvmType[2..^2]);
                if (last.Index < (uint)elemParts.Count)
                {
                    string ep = elemParts[(int)last.Index];
                    if (ep == "i32") return new LlvmTypeInfo("i32", 4, 4, IsSigned: true);
                    if (ep == "i64") return new LlvmTypeInfo("i64", 8, 8, IsSigned: true);
                    if (ep == "i8") return new LlvmTypeInfo("i8", 1, 1);
                    if (ep == "i1") return new LlvmTypeInfo("i1", 1, 1);
                    if (ep == "ptr") return layout.PtrType;
                    if (ep == layout.SliceType.LlvmType) return layout.SliceType;
                }
            }
        }

        if (place.RootKind == EilPlaceRootKind.Global)
        {
            if (place.GlobalToken.Table == TableId.FieldDef && place.GlobalToken.Row < module.Meta.FieldDefs.Length)
            {
                var ft = layout.ResolveBlobType(module.Meta.FieldDefs[(int)place.GlobalToken.Row].TypeBlob);
                if (!ft.IsZst) return ft;
            }
            if (place.GlobalToken.Table == TableId.GlobalDef && place.GlobalToken.Row < module.Meta.GlobalDefs.Length)
            {
                var gt = layout.ResolveBlobType(module.Meta.GlobalDefs[(int)place.GlobalToken.Row].TypeBlob);
                if (!gt.IsZst) return gt;
            }
            return layout.PtrType;
        }

        return slotType.TryGetValue(place.VarIndex, out var t) ? t : layout.PtrType;
    }

    private static List<string> SplitTopLevelTupleTypes(string inner)
    {
        var parts = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '{' or '[' or '<') depth++;
            else if (c is '}' or ']' or '>') depth--;
            else if (c == ',' && depth == 0)
            {
                parts.Add(inner[start..i].Trim());
                start = i + 1;
            }
        }
        if (start < inner.Length)
            parts.Add(inner[start..].Trim());
        return parts;
    }

    private (string Value, LlvmTypeInfo Type) EvalConst(LlvmIrBuilder ir, EilConst c, Func<string> nextTemp)
    {
        switch (c.Kind)
        {
            case EilConstKind.Int:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst)
                    return ("undef", ty);
                if (ty.LlvmType == "i1")
                    return (c.IntValue != 0 ? "true" : "false", ty);
                return (c.IntValue.ToString(CultureInfo.InvariantCulture), ty);
            }
            case EilConstKind.Float:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (c.FloatWidth == 16)
                {
                    string qTmp = nextTemp();
                    ir.Line($"{qTmp} = bitcast i128 {c.FloatBits128.ToString(CultureInfo.InvariantCulture)} to fp128");
                    return (qTmp, new LlvmTypeInfo("fp128", 16, 16));
                }
                if (ty.LlvmType == "fp128")
                {
                    string dLit = LlvmIrBuilder.FormatFloatConst(c.FloatValue, 8);
                    string ext = nextTemp();
                    ir.Line($"{ext} = fpext double {dLit} to fp128");
                    return (ext, ty);
                }
                int w = c.FloatWidth is 2 or 4 or 8 ? c.FloatWidth : (ty.Size is 2 or 4 or 8 ? ty.Size : 8);
                return (LlvmIrBuilder.FormatFloatConst(c.FloatValue, w), ty);
            }
            case EilConstKind.Str:
            {
                string text = module.GetUserString(c.UserStringOffset);
                string globalName = internStringLiteral(text);
                int byteLen = System.Text.Encoding.UTF8.GetByteCount(text);
                string s0 = nextTemp();
                string s1 = nextTemp();
                ir.Line($"{s0} = insertvalue {layout.SliceType.LlvmType} poison, ptr {LlvmIrBuilder.Global(globalName)}, 0");
                ir.Line($"{s1} = insertvalue {layout.SliceType.LlvmType} {s0}, {layout.Target.SizeIntType} {byteLen}, 1");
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
                            return (cd.InlineOrConstRow != 0 ? "true" : "false", ty);
                        long signedVal = unchecked((int)cd.InlineOrConstRow);
                        if (ty.LlvmType.StartsWith('i'))
                            return (signedVal.ToString(CultureInfo.InvariantCulture), ty);
                        return (signedVal.ToString(CultureInfo.InvariantCulture), new LlvmTypeInfo("i64", 8, 8));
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
                                return (bi.ToString(CultureInfo.InvariantCulture), intTy);
                            }
                            case EishoCodec.ConstantValueKind.Float:
                            {
                                var bytes = cMod.Meta.Blobs.GetBlob(cv.PayloadBlobOrDataOff);
                                double dv = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                                int w = ty.Size is 2 or 4 or 8 ? ty.Size : 8;
                                return (LlvmIrBuilder.FormatFloatConst(dv, w), ty.LlvmType is "half" or "float" or "double" ? ty : new LlvmTypeInfo("double", 8, 8));
                            }
                            case EishoCodec.ConstantValueKind.Float128:
                            {
                                var bytes = cMod.Meta.Blobs.GetBlob(cv.PayloadBlobOrDataOff);
                                UInt128 bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(bytes);
                                string qTmp = nextTemp();
                                ir.Line($"{qTmp} = bitcast i128 {bits.ToString(CultureInfo.InvariantCulture)} to fp128");
                                return (qTmp, new LlvmTypeInfo("fp128", 16, 16));
                            }
                            case EishoCodec.ConstantValueKind.Str:
                            {
                                string text = cMod.GetUserString(cv.PayloadBlobOrDataOff);
                                string globalName = internStringLiteral(text);
                                int byteLen = System.Text.Encoding.UTF8.GetByteCount(text);
                                string s0 = nextTemp();
                                string s1 = nextTemp();
                                ir.Line($"{s0} = insertvalue {layout.SliceType.LlvmType} poison, ptr {LlvmIrBuilder.Global(globalName)}, 0");
                                ir.Line($"{s1} = insertvalue {layout.SliceType.LlvmType} {s0}, {layout.Target.SizeIntType} {byteLen}, 1");
                                return (s1, layout.SliceType);
                            }
                        }
                    }
                }
                return ("null", layout.PtrType);
            }
            case EilConstKind.Null:
            case EilConstKind.Init:
            {
                var ty = layout.ResolveToken(c.TypeToken);
                if (ty.IsZst || (c.Kind == EilConstKind.Init && c.InitKind == EilConstInitKind.Undef))
                    return ("undef", ty);
                return (DefaultValue(ty), ty);
            }
            default:
                return ("null", layout.PtrType);
        }
    }

    private void StoreToPlace(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilPlace dst,
        string val,
        LlvmTypeInfo valType,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        if (valType.IsZst)
            return;
            if (dst.RootKind == EilPlaceRootKind.Var && (dst.Projections is null || dst.Projections.Length == 0))
            {
                var existing = slotType.TryGetValue(dst.VarIndex, out var et) ? et : valType;
                if (slotInfo.NeedsAlloca.Contains(dst.VarIndex))
                {
                    if (val == "undef")
                        return;
                    if (val == "null" && !existing.IsPointerLike)
                    {
                        ir.Line($"store {existing.LlvmType} {DefaultValue(existing)}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                        return;
                    }
                    if (existing.LlvmType != valType.LlvmType && valType.IsPointerLike && existing.LlvmType.StartsWith('{'))
                    {
                        if (existing.IsSlice && val != "null")
                        {
                            string loadedSlice = nextTemp();
                            ir.Line($"{loadedSlice} = load {existing.LlvmType}, ptr {val}");
                            ir.Line($"store {existing.LlvmType} {loadedSlice}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                            return;
                        }
                        ir.Line($"store {existing.LlvmType} {DefaultValue(existing)}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                        return;
                    }
                    // Coerce narrower integer constants to match declared alloca width (e.g. i32 0 -> i64 0 for NUInt).
                    if (existing.LlvmType.StartsWith('i') && valType.LlvmType.StartsWith('i') && existing.Size > valType.Size)
                    {
                        string widened = CoerceIntSimple(ir, val, valType.LlvmType, existing.LlvmType, nextTemp);
                        ir.Line($"store {existing.LlvmType} {widened}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                        return;
                    }
                    // Convert between raw byte-array enum carrier { i32, [N x i8] } (payload@4) and typed { i32, T } (payload@AlignUp(4, align)).
                    if (existing.LlvmType != valType.LlvmType &&
                        TryConvertTaggedEnumLayout(ir, val, valType, existing, nextTemp, out string convertedEnum))
                    {
                        ir.Line($"store {existing.LlvmType} {convertedEnum}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                        return;
                    }
                    // Never shrink a declared/wider slot type (prevents stack overwrite from 12B Result / 8B i64 stores).
                    if (valType.Size > existing.Size)
                        ir.Line($"store {existing.LlvmType} {DefaultValue(existing)}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                    else
                        ir.Line($"store {valType.LlvmType} {val}, ptr {SlotAllocaName(hdr, dst.VarIndex)}");
                    return;
                }
                slotType[dst.VarIndex] = valType;
                ssaValues[dst.VarIndex] = (val, valType);
                return;
            }
        if (dst.Projections is { Length: > 0 })
        {
            var dstPlaceTy = ResolvePlaceType(dst, slotType);
            if (dstPlaceTy.IsZst)
                return;
            string dstAddr = ComputePlaceAddress(ir, hdr, dst, slotInfo, slotType, ssaValues, nextTemp);
            if (valType.IsPointerLike && dstPlaceTy.IsSlice && val != "null")
            {
                string loadedSlice = nextTemp();
                ir.Line($"{loadedSlice} = load {dstPlaceTy.LlvmType}, ptr {val}");
                ir.Line($"store {dstPlaceTy.LlvmType} {loadedSlice}, ptr {dstAddr}");
                return;
            }
            if (dstPlaceTy.LlvmType != valType.LlvmType &&
                TryConvertTaggedEnumLayout(ir, val, valType, dstPlaceTy, nextTemp, out string convertedProj))
            {
                ir.Line($"store {dstPlaceTy.LlvmType} {convertedProj}, ptr {dstAddr}");
                return;
            }
            ir.Line($"store {valType.LlvmType} {val}, ptr {dstAddr}");
            return;
        }
        string addr = ComputePlaceAddress(ir, hdr, dst, slotInfo, slotType, ssaValues, nextTemp);
        ir.Line($"store {valType.LlvmType} {val}, ptr {addr}");
    }

    internal static bool TryParseTypedTaggedEnum(LlvmTypeInfo ty, out string elemLlvmType)
    {
        if (TryParseTaggedEnum(ty, out _, out elemLlvmType, out bool isRaw, out _, out _, out _) && !isRaw)
            return true;
        elemLlvmType = string.Empty;
        return false;
    }

    internal static bool TryParseTaggedEnum(
        LlvmTypeInfo ty,
        out string tagLlvmType,
        out string payloadLlvmType,
        out bool isRawBuffer,
        out int tagSize,
        out int payloadOffset,
        out int payloadAlign)
    {
        tagLlvmType = string.Empty;
        payloadLlvmType = string.Empty;
        isRawBuffer = false;
        tagSize = 0;
        payloadOffset = 0;
        payloadAlign = 1;

        string s = ty.LlvmType;
        if (!s.StartsWith("{ ", StringComparison.Ordinal) || !s.EndsWith(" }", StringComparison.Ordinal))
            return false;

        int comma = s.IndexOf(", ", 2, StringComparison.Ordinal);
        if (comma < 0)
            return false;

        string tag = s[2..comma];
        int tagSz = tag switch
        {
            "i1" => 1,
            "i8" => 1,
            "i16" => 2,
            "i32" => 4,
            "i64" => 8,
            "i128" => 16,
            _ => 0
        };
        if (tagSz == 0)
            return false;

        string pay = s[(comma + 2)..^2].Trim();
        if (pay.IndexOf(',') >= 0)
            return false;

        int pAlign;
        if (pay.StartsWith('[') && pay.EndsWith(']'))
        {
            int xIdx = pay.IndexOf(" x ", StringComparison.Ordinal);
            if (xIdx < 0)
                return false;
            string unit = pay[(xIdx + 3)..^1].Trim();
            pAlign = unit switch
            {
                "i8" => 1,
                "i16" => 2,
                "i32" => 4,
                "i64" => 8,
                _ => 0
            };
            if (pAlign == 0)
                return false;
            isRawBuffer = true;
        }
        else if (pay is "i1" or "i8" or "i16" or "i32" or "i64" or "float" or "double" or "ptr")
        {
            pAlign = pay switch
            {
                "i1" or "i8" => 1,
                "i16" => 2,
                "i32" or "float" => 4,
                _ => 8
            };
        }
        else
        {
            return false;
        }

        tagLlvmType = tag;
        payloadLlvmType = pay;
        tagSize = tagSz;
        payloadAlign = pAlign;
        payloadOffset = TargetLayoutEngine.AlignUp(tagSz, pAlign);
        return true;
    }

    private bool TryConvertTaggedEnumLayout(
        LlvmIrBuilder ir,
        string val,
        LlvmTypeInfo srcTy,
        LlvmTypeInfo dstTy,
        Func<string> nextTemp,
        out string result)
    {
        if (!TryParseTaggedEnum(srcTy, out string srcTag, out string srcPay, out bool srcIsRaw, out _, out int srcPayOff, out int srcPayAlign) ||
            !TryParseTaggedEnum(dstTy, out string dstTag, out string dstPay, out bool dstIsRaw, out _, out int dstPayOff, out int dstPayAlign))
        {
            result = string.Empty;
            return false;
        }

        if (srcIsRaw && !dstIsRaw)
        {
            string tmp = nextTemp();
            EmitEntryAlloca(tmp, srcTy.LlvmType, srcTy.Align);
            ir.Line($"store {srcTy.LlvmType} {val}, ptr {tmp}");
            string disc = nextTemp();
            ir.Line($"{disc} = load {srcTag}, ptr {tmp}");
            if (srcTag != dstTag)
                disc = EmitIntCoerce(ir, disc, srcTag, dstTag, nextTemp);
            string payPtr = nextTemp();
            ir.Line($"{payPtr} = getelementptr inbounds i8, ptr {tmp}, i64 {srcPayOff}");
            string payVal = nextTemp();
            ir.Line($"{payVal} = load {dstPay}, ptr {payPtr}, align {Math.Min(srcPayAlign, dstPayAlign)}");
            string out0 = nextTemp();
            ir.Line($"{out0} = insertvalue {dstTy.LlvmType} zeroinitializer, {dstTag} {disc}, 0");
            string out1 = nextTemp();
            ir.Line($"{out1} = insertvalue {dstTy.LlvmType} {out0}, {dstPay} {payVal}, 1");
            result = out1;
            return true;
        }

        if (dstIsRaw && !srcIsRaw)
        {
            string disc = nextTemp();
            ir.Line($"{disc} = extractvalue {srcTy.LlvmType} {val}, 0");
            if (srcTag != dstTag)
                disc = EmitIntCoerce(ir, disc, srcTag, dstTag, nextTemp);
            string payVal = nextTemp();
            ir.Line($"{payVal} = extractvalue {srcTy.LlvmType} {val}, 1");
            string tmp = nextTemp();
            EmitEntryAlloca(tmp, dstTy.LlvmType, dstTy.Align);
            ir.Line($"store {dstTy.LlvmType} zeroinitializer, ptr {tmp}");
            ir.Line($"store {dstTag} {disc}, ptr {tmp}");
            string payPtr = nextTemp();
            ir.Line($"{payPtr} = getelementptr inbounds i8, ptr {tmp}, i64 {dstPayOff}");
            ir.Line($"store {srcPay} {payVal}, ptr {payPtr}, align {Math.Min(srcPayAlign, dstPayAlign)}");
            string loaded = nextTemp();
            ir.Line($"{loaded} = load {dstTy.LlvmType}, ptr {tmp}");
            result = loaded;
            return true;
        }

        if (srcIsRaw && dstIsRaw)
        {
            string srcTmp = nextTemp();
            EmitEntryAlloca(srcTmp, srcTy.LlvmType, srcTy.Align);
            ir.Line($"store {srcTy.LlvmType} {val}, ptr {srcTmp}");
            string disc = nextTemp();
            ir.Line($"{disc} = load {srcTag}, ptr {srcTmp}");
            if (srcTag != dstTag)
                disc = EmitIntCoerce(ir, disc, srcTag, dstTag, nextTemp);
            string dstTmp = nextTemp();
            EmitEntryAlloca(dstTmp, dstTy.LlvmType, dstTy.Align);
            ir.Line($"store {dstTy.LlvmType} zeroinitializer, ptr {dstTmp}");
            ir.Line($"store {dstTag} {disc}, ptr {dstTmp}");
            int copyBytes = Math.Min(srcTy.Size - srcPayOff, dstTy.Size - dstPayOff);
            if (copyBytes > 0)
            {
                string srcPayPtr = nextTemp();
                string dstPayPtr = nextTemp();
                ir.Line($"{srcPayPtr} = getelementptr inbounds i8, ptr {srcTmp}, i64 {srcPayOff}");
                ir.Line($"{dstPayPtr} = getelementptr inbounds i8, ptr {dstTmp}, i64 {dstPayOff}");
                ir.Line($"call void @llvm.memcpy.p0.p0.i64(ptr {dstPayPtr}, ptr {srcPayPtr}, i64 {copyBytes}, i1 false)");
            }
            string loaded = nextTemp();
            ir.Line($"{loaded} = load {dstTy.LlvmType}, ptr {dstTmp}");
            result = loaded;
            return true;
        }

        result = string.Empty;
        return false;
    }

    private string ComputePlaceAddress(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilPlace place,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        string addr;
        LlvmTypeInfo rootTy = layout.PtrType;
        if (place.RootKind == EilPlaceRootKind.Var)
        {
            if (slotType.TryGetValue(place.VarIndex, out var vt))
                rootTy = vt;
            if (slotType.TryGetValue(place.VarIndex, out vt) && vt.IsZst)
                addr = "null";
            else if (slotInfo.NeedsAlloca.Contains(place.VarIndex))
                addr = SlotAllocaName(hdr, place.VarIndex);
            else if (ssaValues.TryGetValue(place.VarIndex, out var sv))
                addr = sv.Value;
            else
                addr = "null";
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
            addr = LlvmIrBuilder.Global(gName);
        }

        if (place.Projections is null)
            return addr;

        bool skipFirstDeref = place.RootKind == EilPlaceRootKind.Var && currentDirectRefVars.Contains(place.VarIndex);
        for (int projIdx = 0; projIdx < place.Projections.Length; projIdx++)
        {
            var proj = place.Projections[projIdx];
            switch (proj.Kind)
            {
                case EilPlaceProjKind.DerefRef:
                case EilPlaceProjKind.DerefPtr:
                {
                    if (skipFirstDeref)
                    {
                        skipFirstDeref = false;
                        // For direct ref vars, load the T* from the alloca once (or use SSA value directly).
                        if (slotInfo.NeedsAlloca.Contains(place.VarIndex))
                        {
                            string next = nextTemp();
                            ir.Line($"{next} = load ptr, ptr {addr}");
                            addr = next;
                        }
                        break;
                    }
                    if (projIdx == 0 && rootTy.IsSlice)
                    {
                        // Fat slice references (Str& / T[]&) are stored inline as { ptr, len };
                        // dereferencing keeps addr pointing at that inline header instead of loading .ptr.
                        break;
                    }
                    if (projIdx > 0 &&
                        place.Projections[projIdx - 1].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec &&
                        TryResolveFieldProjectionType(place, projIdx - 1, out var prevFieldTy, out _) &&
                        prevFieldTy.IsSlice)
                    {
                        // Fat slice references (Str& / T[]&) are stored inline as { ptr, len };
                        // dereferencing keeps addr pointing at that inline header.
                        break;
                    }
                    string nextD = nextTemp();
                    ir.Line($"{nextD} = load ptr, ptr {addr}");
                    addr = nextD;
                    break;
                }
                case EilPlaceProjKind.Field:
                case EilPlaceProjKind.FieldSpec:
                {
                    int byteOffset = ComputeFieldByteOffset(proj.Token, TryGetOwnerTypeArgs(place, projIdx));
                    string next = nextTemp();
                    ir.Line($"{next} = getelementptr inbounds i8, ptr {addr}, i64 {byteOffset}");
                    addr = next;
                    break;
                }
                case EilPlaceProjKind.TupleElem:
                {
                    if (projIdx == 0 &&
                        place.RootKind == EilPlaceRootKind.Var &&
                        slotType.TryGetValue(place.VarIndex, out var tupTy) &&
                        tupTy.LlvmType.StartsWith("{ ") && tupTy.LlvmType.EndsWith(" }"))
                    {
                        string next = nextTemp();
                        ir.Line($"{next} = getelementptr inbounds {tupTy.LlvmType}, ptr {addr}, i32 0, i32 {proj.Index}");
                        addr = next;
                        break;
                    }
                    string nextFallback = nextTemp();
                    ir.Line($"{nextFallback} = getelementptr inbounds i8, ptr {addr}, i64 {proj.Index * (uint)layout.Target.PointerBytes}");
                    addr = nextFallback;
                    break;
                }
                case EilPlaceProjKind.Index:
                {
                    if (proj.IndexOperand is not null)
                    {
                        var (iv, it) = EvalOperand(ir, hdr, proj.IndexOperand, slotInfo, slotType, ssaValues, nextTemp);
                        string idx64 = it.LlvmType == layout.Target.SizeIntType
                            ? iv
                            : CoerceIntSimple(ir, iv, it.LlvmType, layout.Target.SizeIntType, nextTemp);
                        ResolvePlacePrefixSliceInfo(place, projIdx, slotType, out bool isSliceBase, out var elemInfo);
                        string dataPtr = addr;
                        if (isSliceBase)
                        {
                            bool needLoadSlice = projIdx > 0 || place.RootKind != EilPlaceRootKind.Var || slotInfo.NeedsAlloca.Contains(place.VarIndex);
                            string sliceHdr = needLoadSlice ? nextTemp() : addr;
                            if (needLoadSlice)
                                ir.Line($"{sliceHdr} = load {layout.SliceType.LlvmType}, ptr {addr}");
                            dataPtr = nextTemp();
                            ir.Line($"{dataPtr} = extractvalue {layout.SliceType.LlvmType} {sliceHdr}, 0");
                        }
                        string elemLlvm = elemInfo is { IsZst: false }
                            ? elemInfo.LlvmType
                            : (isSliceBase ? "i8" : "ptr");
                        string next = nextTemp();
                        ir.Line($"{next} = getelementptr inbounds {elemLlvm}, ptr {dataPtr}, {layout.Target.SizeIntType} {idx64}");
                        addr = next;
                    }
                    break;
                }
                case EilPlaceProjKind.Variant:
                {
                    int payloadOffset = 4;
                    if (place.RootKind == EilPlaceRootKind.Var &&
                        slotType.TryGetValue(place.VarIndex, out var vt) &&
                        TryParseTaggedEnum(vt, out _, out _, out _, out _, out int parsedPayOff, out _))
                    {
                        payloadOffset = parsedPayOff;
                    }
                    string next = nextTemp();
                    ir.Line($"{next} = getelementptr inbounds i8, ptr {addr}, i64 {payloadOffset}");
                    addr = next;
                    break;
                }
            }
        }
        return addr;
    }

    internal bool TryResolveEnumOwner(MetaToken variantTok, out LoadedModule ownerMod, out MetaToken ownerTok)
    {
        ownerTok = MetaToken.Null;
        ownerMod = module;
        if (variantTok.Table == TableId.VariantDef && variantTok.Row < module.Meta.VariantDefs.Length)
        {
            uint vRow = variantTok.Row;
            var tds = module.Meta.TypeDefs;
            for (int ti = 0; ti < tds.Length; ti++)
            {
                if (tds[ti].TypeKind != EishoCodec.TypeKind.Enum)
                    continue;
                uint first = tds[ti].FirstVariant;
                uint end = ti + 1 < tds.Length ? tds[ti + 1].FirstVariant : (uint)module.Meta.VariantDefs.Length;
                if (vRow >= first && vRow < end)
                {
                    ownerTok = MetaToken.Make(TableId.TypeDef, (uint)ti);
                    return true;
                }
            }
        }
        else if (variantTok.Table == TableId.MemberRef && variantTok.Row < module.Meta.MemberRefs.Length && graph is not null)
        {
            var mr = module.Meta.MemberRefs[(int)variantTok.Row];
            if (graph.TryResolveType(module, mr.Parent, out var rt))
            {
                ownerMod = rt.Module;
                ownerTok = rt.Token;
                return ownerTok.Table == TableId.TypeDef && ownerTok.Row < ownerMod.Meta.TypeDefs.Length;
            }
        }
        return false;
    }

    internal LlvmTypeInfo ResolveEnumTagType(MetaToken variantTok)
    {
        if (TryResolveEnumOwner(variantTok, out var ownerMod, out var ownerTok))
        {
            var td = ownerMod.Meta.TypeDefs[(int)ownerTok.Row];
            if (td.TypeKind == EishoCodec.TypeKind.Enum)
                return layout.GetDiscriminantLlvmType((DiscriminantPrim)td.KindFlags);
        }
        return new LlvmTypeInfo("i32", 4, 4, IsSigned: false);
    }

    internal bool TryResolveScalarEnumType(MetaToken variantTok, out LlvmTypeInfo scalarTy)
    {
        if (TryResolveEnumOwner(variantTok, out var ownerMod, out var ownerTok))
        {
            var td = ownerMod.Meta.TypeDefs[(int)ownerTok.Row];
            if (td.TypeKind == EishoCodec.TypeKind.Enum)
            {
                var modLayout = ReferenceEquals(ownerMod, module) ? layout : new TargetLayoutEngine(layout.Target, ownerMod, graph);
                var resolved = modLayout.ResolveToken(ownerTok);
                if (resolved.LlvmType is "i1" or "i8" or "i16" or "i32" or "i64" or "i128")
                {
                    scalarTy = resolved;
                    return true;
                }
            }
        }
        scalarTy = default!;
        return false;
    }

    internal static (string RetAttrs, string FnAttrs) GetEishoAllocLlvmAttrs(string llvmName, EhMode ehMode, bool returnsPtr = true, int paramCount = 4)
    {
        string nw = ehMode == EhMode.Abort ? " nounwind" : string.Empty;
        string noalias = returnsPtr ? "noalias " : string.Empty;
        return llvmName switch
        {
            "__eisho_alloc" when returnsPtr && paramCount >= 2 => (noalias, $" allockind(\"alloc,uninitialized,aligned\") allocsize(0){nw}"),
            "__eisho_alloc_zeroed" when returnsPtr && paramCount >= 2 => (noalias, $" allockind(\"alloc,zeroed,aligned\") allocsize(0){nw}"),
            "__eisho_dealloc" when paramCount >= 1 => (string.Empty, $" allockind(\"free\"){nw}"),
            "__eisho_realloc" when returnsPtr && paramCount >= 3 => (string.Empty, $" allockind(\"realloc,aligned\") allocsize(2){nw}"),
            _ => (string.Empty, string.Empty)
        };
    }

    internal static string GetCustomAttributeName(LoadedModule module, MetaToken attrTok)
        => attrTok.Table switch
        {
            TableId.AttrDef when attrTok.Row < module.Meta.AttrDefs.Length => module.GetString(module.Meta.AttrDefs[(int)attrTok.Row].NameStr),
            TableId.MemberRef when attrTok.Row < module.Meta.MemberRefs.Length => module.GetString(module.Meta.MemberRefs[(int)attrTok.Row].NameStr),
            _ => module.GetTypeName(attrTok)
        };

    internal static bool HasCustomAttribute(LoadedModule module, MetaToken targetTok, string expectedName)
    {
        if (!module.Meta.HasTable(TableId.CustomAttribute))
            return false;
        var attrs = module.Meta.CustomAttributes;
        for (int i = 0; i < attrs.Length; i++)
        {
            if (attrs[i].Target == targetTok &&
                string.Equals(GetCustomAttributeName(module, attrs[i].AttrToken), expectedName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static string ResolveLinkageLlvmPrefix(LoadedModule module, MetaToken funcTok)
    {
        if (!TryReadEnumAttributeArg(module, funcTok, "Linkage", out uint kindVal))
            return string.Empty;

        return kindVal switch
        {
            1 => "internal ",
            2 => "weak ",
            3 => "linkonce_odr ",
            _ => string.Empty
        };
    }

    internal static bool IsWeakLinkage(LoadedModule module, MetaToken funcTok)
        => TryReadEnumAttributeArg(module, funcTok, "Linkage", out uint kindVal) && kindVal == 2;

    internal static string ResolveInlineLlvmAttr(LoadedModule module, MetaToken funcTok)
    {
        if (!TryReadEnumAttributeArg(module, funcTok, "Inline", out uint modeVal))
            return string.Empty;

        return modeVal switch
        {
            1 => " inlinehint",
            2 => " alwaysinline",
            3 => " noinline",
            _ => string.Empty
        };
    }

    private static bool TryReadEnumAttributeArg(LoadedModule module, MetaToken targetTok, string expectedName, out uint value)
    {
        value = 0;
        if (!module.Meta.HasTable(TableId.CustomAttribute))
            return false;

        var attrs = module.Meta.CustomAttributes;
        for (int i = 0; i < attrs.Length; i++)
        {
            var row = attrs[i];
            if (row.Target != targetTok)
                continue;

            string attrName = GetCustomAttributeName(module, row.AttrToken);
            if (!string.Equals(attrName, expectedName, StringComparison.Ordinal))
                continue;

            var blob = module.Meta.Blobs.GetBlob(row.ValueBlob);
            if (blob.Length == 0)
                return false;

            var decoded = EishoCodec.Heaps.CustomAttributeCodec.Decode(blob);
            if (decoded.PositionalArgs.Count == 0)
                return false;

            var arg = decoded.PositionalArgs[0];
            if (arg.Tag == EishoCodec.Heaps.AttrValueTag.Enum && arg.Value is EishoCodec.Heaps.AttrTypedValue inner)
                arg = inner;

            uint? parsed = arg.Tag switch
            {
                EishoCodec.Heaps.AttrValueTag.U32 when arg.Value is uint u => u,
                EishoCodec.Heaps.AttrValueTag.I32 when arg.Value is int iv => unchecked((uint)iv),
                EishoCodec.Heaps.AttrValueTag.U64 when arg.Value is ulong ul => (uint)ul,
                EishoCodec.Heaps.AttrValueTag.I64 when arg.Value is long l => unchecked((uint)l),
                EishoCodec.Heaps.AttrValueTag.U8 when arg.Value is byte bv => bv,
                EishoCodec.Heaps.AttrValueTag.I8 when arg.Value is sbyte sb => unchecked((uint)sb),
                _ => null
            };
            if (parsed is uint p)
            {
                value = p;
                return true;
            }
            return false;
        }

        return false;
    }

    internal static bool IsDirectBitcastScalar(string llvmType) =>
        llvmType is "i1" or "i8" or "i16" or "i32" or "i64" or "i128" or "half" or "float" or "double" or "fp128";

    private static string EmitIntCoerce(LlvmIrBuilder ir, string val, string fromTy, string toTy, Func<string> nextTemp)
    {
        if (fromTy == toTy) return val;
        if (int.TryParse(fromTy.AsSpan(1), out int fromBits) && int.TryParse(toTy.AsSpan(1), out int toBits))
        {
            string res = nextTemp();
            if (fromBits > toBits)
                ir.Line($"{res} = trunc {fromTy} {val} to {toTy}");
            else
                ir.Line($"{res} = sext {fromTy} {val} to {toTy}");
            return res;
        }
        return val;
    }

    internal uint ResolveVariantDiscriminant(MetaToken token)
    {
        if (token.Table == TableId.VariantDef && token.Row < module.Meta.VariantDefs.Length)
            return module.Meta.VariantDefs[(int)token.Row].DiscriminantOrIndex;
        if (token.Table == TableId.MemberRef && token.Row < module.Meta.MemberRefs.Length && graph is not null)
        {
            var mr = module.Meta.MemberRefs[(int)token.Row];
            string vName = module.GetString(mr.NameStr);
            if (graph.TryResolveType(module, mr.Parent, out var ownerType))
            {
                var variants = ownerType.Module.Meta.GetVariantsOfType(ownerType.TypeRow);
                for (int i = 0; i < variants.Length; i++)
                {
                    if (ownerType.Module.GetString(variants[i].NameStr) == vName)
                        return variants[i].DiscriminantOrIndex;
                }
            }
        }
        return 0;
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

    private bool HasDeclareForSymbol(string globalSym)
    {
        string needle = $" {globalSym}(";
        foreach (string d in neededDeclares)
        {
            if (d.Contains(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal bool CanEmitDropForPlace(EilPlace place)
    {
        if (place.RootKind != EilPlaceRootKind.Var || (place.Projections is { Length: > 0 }))
            return false;
        if (!currentSlotTypeBlobs.TryGetValue(place.VarIndex, out uint blob) || blob == 0)
            return false;
        return TryResolveResolvedTypeFromBlob(blob, out var resolved) && NeedsDrop(resolved);
    }

    private void TryEmitDropForPlace(LlvmIrBuilder ir, EilBodyHeader hdr, EilPlace place, SlotAnalysis slotInfo, Func<string> nextTemp)
    {
        if (place.Projections is { Length: >= 1 } projs && projs[^1].Kind == EilPlaceProjKind.Field)
        {
            var lastFieldTok = projs[^1].Token;
            if (lastFieldTok.Table == TableId.FieldDef && lastFieldTok.Row < module.Meta.FieldDefs.Length)
            {
                uint fBlob = module.Meta.FieldDefs[(int)lastFieldTok.Row].TypeBlob;
                if (fBlob != 0 && TryResolveResolvedTypeFromBlob(fBlob, out var fResolved) && NeedsDrop(fResolved))
                {
                    string fAddr = ComputePlaceAddress(ir, hdr, place, slotInfo, new Dictionary<uint, LlvmTypeInfo>(), new Dictionary<uint, (string Value, LlvmTypeInfo Type)>(), nextTemp);
                    TryEmitDropForResolvedType(ir, fAddr, fResolved, nextTemp);
                }
            }
            return;
        }
        if (place.RootKind != EilPlaceRootKind.Var || (place.Projections is { Length: > 0 }))
            return;
        if (!slotInfo.NeedsAlloca.Contains(place.VarIndex))
            return;
        if (!currentSlotTypeBlobs.TryGetValue(place.VarIndex, out uint blob) || blob == 0)
            return;
        if (!TryResolveResolvedTypeFromBlob(blob, out var resolved) || !NeedsDrop(resolved))
            return;

        string ptrVal = SlotAllocaName(hdr, place.VarIndex);
        TryEmitDropForResolvedType(ir, ptrVal, resolved, nextTemp);
    }

    internal bool NeedsDrop(ResolvedTypeArg type, HashSet<string>? visiting = null)
    {
        if (type.IsTriviallyDrop)
            return false;

        if (type.Kind is ResolvedTypeArgKind.Nominal or ResolvedTypeArgKind.Generic)
        {
            if (graph is null || !type.TryGetBaseNominal(out var nom))
                return false;
            if (nom.Row.TypeKind == TypeKind.Trait)
                return false;
            if (TryFindDropMethod(nom, out _))
                return true;
            if (nom.Row.TypeKind != TypeKind.Struct)
                return false;

            visiting ??= new HashSet<string>(StringComparer.Ordinal);
            string key = string.Join('.', type.ToMangleArg().TypeSegments);
            if (!visiting.Add(key))
                return false;
            try
            {
                var dropEnv = type.Kind == ResolvedTypeArgKind.Generic && type.Children.Length > 0
                    ? new GenericEnv(type.Children)
                    : null;
                foreach (var (_, fieldArg) in GetStructFieldsWithOffsets(nom, dropEnv))
                {
                    if (NeedsDrop(fieldArg, visiting))
                        return true;
                }
                return false;
            }
            finally
            {
                visiting.Remove(key);
            }
        }

        if (type.Kind == ResolvedTypeArgKind.Tuple)
        {
            foreach (var child in type.Children)
            {
                if (NeedsDrop(child, visiting))
                    return true;
            }
            return false;
        }

        return false;
    }

    internal List<(int ByteOffset, ResolvedTypeArg FieldType)> GetStructFieldsWithOffsets(ResolvedType nom, GenericEnv? dropEnv)
    {
        var result = new List<(int, ResolvedTypeArg)>();
        if (graph is null || !nom.Module.Meta.HasTable(TableId.TypeDef) || !nom.Module.Meta.HasTable(TableId.FieldDef))
            return result;
        if (nom.TypeRow < 0 || nom.TypeRow >= nom.Module.Meta.TypeDefs.Length)
            return result;

        var types = nom.Module.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        bool hasSent = types.Length > nom.Module.Meta.TypeDefs.Length;
        uint start = types[nom.TypeRow].FirstField;
        uint end = hasSent ? types[nom.TypeRow + 1].FirstField : (uint)nom.Module.Meta.FieldDefs.Length;
        if (start >= end || end > (uint)nom.Module.Meta.FieldDefs.Length)
            return result;

        var defLayout = ReferenceEquals(nom.Module, module) ? layout : new TargetLayoutEngine(layout.Target, nom.Module, graph);
        var typeArgs = dropEnv is not null && !dropEnv.IsEmpty ? dropEnv.TypeArgs : null;
        int offset = nom.Row.TypeKind == TypeKind.Class ? layout.Target.PointerBytes * 2 : 0;

        for (uint r = start; r < end; r++)
        {
            var f = nom.Module.Meta.FieldDefs[(int)r];
            if (f.Flags.HasFlag(VarFlags.Static))
                continue;
            var ft = defLayout.ResolveBlobType(f.TypeBlob, typeArgs);
            int fieldOffset = offset;
            if (!ft.IsZst)
            {
                int align = Math.Max(1, ft.Align);
                fieldOffset = TargetLayoutEngine.AlignUp(offset, align);
                offset = fieldOffset + ft.Size;
            }

            try
            {
                var sig = nom.Module.Meta.Blobs.GetBlob(f.TypeBlob);
                int pos = 0;
                if (GenericEnv.TryDecodeOne(nom.Module, graph, sig, ref pos, dropEnv, out var fieldArg))
                    result.Add((fieldOffset, fieldArg));
            }
            catch (System.IO.InvalidDataException)
            {
            }
        }
        return result;
    }

    private void TryEmitDropForResolvedType(LlvmIrBuilder ir, string ptrVal, ResolvedTypeArg resolvedType, Func<string> nextTemp, HashSet<string>? visiting = null)
    {
        if (resolvedType.IsTriviallyDrop)
            return;

        if (resolvedType.Kind is ResolvedTypeArgKind.Nominal or ResolvedTypeArgKind.Generic)
        {
            if (!resolvedType.TryGetBaseNominal(out var nom) || nom.Row.TypeKind == TypeKind.Trait)
                return;

            visiting ??= new HashSet<string>(StringComparer.Ordinal);
            string key = string.Join('.', resolvedType.ToMangleArg().TypeSegments);
            if (!visiting.Add(key))
                return;
            try
            {
                var dropEnv = resolvedType.Kind == ResolvedTypeArgKind.Generic && resolvedType.Children.Length > 0
                    ? new GenericEnv(resolvedType.Children)
                    : null;

                // Rust drop order: invoke T's own Destructor.Drop first, then recursively drop fields in reverse order.
                if (TryFindDropMethod(nom, out var dropFunc))
                    EmitDropCall(ir, ptrVal, dropFunc, dropEnv);

                // Synthesized generator state machines guard their own live owning fields via __init_ flags inside Drop().
                if (nom.Module.GetString(nom.Row.NameStr).EndsWith("$StateMachine", StringComparison.Ordinal))
                    return;

                if (graph is not null && nom.Row.TypeKind == TypeKind.Struct)
                {
                    var fields = GetStructFieldsWithOffsets(nom, dropEnv);
                    for (int i = fields.Count - 1; i >= 0; i--)
                    {
                        var (byteOffset, fieldArg) = fields[i];
                        if (!NeedsDrop(fieldArg, visiting))
                            continue;
                        string fieldPtr = ptrVal;
                        if (byteOffset != 0)
                        {
                            fieldPtr = nextTemp();
                            ir.Line($"{fieldPtr} = getelementptr inbounds i8, ptr {ptrVal}, i64 {byteOffset}");
                        }
                        TryEmitDropForResolvedType(ir, fieldPtr, fieldArg, nextTemp, visiting);
                    }
                }
            }
            finally
            {
                visiting.Remove(key);
            }
            return;
        }

        if (resolvedType.Kind == ResolvedTypeArgKind.Tuple && resolvedType.Children.Length > 0)
        {
            var offsets = new int[resolvedType.Children.Length];
            int offset = 0;
            for (int i = 0; i < resolvedType.Children.Length; i++)
            {
                var elemTy = layout.ResolveTypeArg(resolvedType.Children[i]);
                if (elemTy.IsZst)
                {
                    offsets[i] = offset;
                    continue;
                }
                int align = Math.Max(1, elemTy.Align);
                offset = TargetLayoutEngine.AlignUp(offset, align);
                offsets[i] = offset;
                offset += elemTy.Size;
            }
            for (int i = resolvedType.Children.Length - 1; i >= 0; i--)
            {
                var elemArg = resolvedType.Children[i];
                if (!NeedsDrop(elemArg, visiting))
                    continue;
                string elemPtr = ptrVal;
                if (offsets[i] != 0)
                {
                    elemPtr = nextTemp();
                    ir.Line($"{elemPtr} = getelementptr inbounds i8, ptr {ptrVal}, i64 {offsets[i]}");
                }
                TryEmitDropForResolvedType(ir, elemPtr, elemArg, nextTemp, visiting);
            }
        }
    }

    private void EmitDropCall(LlvmIrBuilder ir, string ptrVal, ResolvedFunc dropFunc, GenericEnv? dropEnv)
    {
        bool isOpen = dropFunc.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                      (dropFunc.Module.TryGetBody(dropFunc.FuncRow, out var db) && db is not null && db.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
        var effDropEnv = isOpen && dropEnv is not null && !dropEnv.IsEmpty ? dropEnv : null;
        string sym = effDropEnv is not null ? effDropEnv.FormatMangled(dropFunc.LlvmName) : dropFunc.LlvmName;
        if (onSpecReferenced is not null)
            onSpecReferenced(dropFunc, effDropEnv);
        else
            onFuncReferenced?.Invoke(dropFunc);
        ir.Line($"call void {LlvmIrBuilder.Global(sym)}(ptr {ptrVal})");
    }

    internal bool TryResolveResolvedTypeFromBlob(uint blob, out ResolvedTypeArg resolved)
    {
        resolved = null!;
        if (graph is null || blob == 0)
            return false;

        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            return GenericEnv.TryDecodeOne(module, graph, sig, ref pos, genericEnv, out resolved);
        }
        catch (System.IO.InvalidDataException)
        {
            return false;
        }
    }

    internal static bool TryFindDropMethod(ResolvedType type, out ResolvedFunc dropFunc)
    {
        dropFunc = default;
        if (type.Row.TypeKind == TypeKind.Trait)
            return false;
        if (!type.Module.MethodRowsByOwnerName.TryGetValue((type.TypeRow, "Drop"), out var rows) || rows.Count == 0)
            return false;
        foreach (int r in rows)
        {
            if (type.Module.TryGetBody(r, out var body) && body is not null)
            {
                dropFunc = new ResolvedFunc(type.Module, r);
                return true;
            }
        }
        return false;
    }

    internal static LlvmAtomicOrdering MapAtomicOrderNative(EilMemoryOrder order) => order switch
    {
        EilMemoryOrder.Relaxed => LlvmAtomicOrdering.Monotonic,
        EilMemoryOrder.Acquire => LlvmAtomicOrdering.Acquire,
        EilMemoryOrder.Release => LlvmAtomicOrdering.Release,
        EilMemoryOrder.AcqRel => LlvmAtomicOrdering.AcquireRelease,
        EilMemoryOrder.SeqCst => LlvmAtomicOrdering.SequentiallyConsistent,
        _ => LlvmAtomicOrdering.SequentiallyConsistent
    };

    private static string MapAtomicOrder(EilMemoryOrder order) => order switch
    {
        EilMemoryOrder.Acquire => "acquire",
        EilMemoryOrder.Release => "release",
        EilMemoryOrder.AcqRel => "acq_rel",
        EilMemoryOrder.SeqCst => "seq_cst",
        _ => "monotonic"
    };

    private static void CoerceBinaryIntrinsicArgs(
        LlvmIrBuilder ir,
        uint opId,
        List<(string Value, LlvmTypeInfo Type)> args,
        LlvmFuncSignature? sig,
        LlvmTypeInfo? ownerType,
        Func<string> nextTemp)
    {
        if (args.Count < 2)
            return;

        bool isUnsigned = opId is EilIntrinsicOps.DivU or EilIntrinsicOps.RemU
                              or EilIntrinsicOps.DivAssignU or EilIntrinsicOps.RemAssignU
                              or EilIntrinsicOps.ULt or EilIntrinsicOps.ULe
                              or EilIntrinsicOps.UGt or EilIntrinsicOps.UGe
                              or EilIntrinsicOps.ShrL or EilIntrinsicOps.ShrLAssign
                          || (ownerType is { IsSigned: false, IsFloat: false } &&
                              ownerType.LlvmType.StartsWith('i'));

        // Compound assignment: coerce rhs (args[1]) to the target pointee (owner) element type,
        // falling back to the declared rhs parameter type if owner type is unavailable.
        if (LlvmIntrinsicLowerer.IsCompoundAssignOp(opId))
        {
            LlvmTypeInfo? targetTy = ownerType is { IsZst: false } &&
                                     (ownerType.IsFloat || ownerType.LlvmType.StartsWith('i'))
                ? ownerType
                : (sig is not null && sig.ParamTypes.Length >= 2 && !sig.ParamTypes[1].IsZst ? sig.ParamTypes[1] : null);
            if (targetTy is not null)
                args[1] = CoerceNumericArg(ir, args[1], targetTy, isUnsigned, nextTemp);
            return;
        }

        if (!LlvmIntrinsicLowerer.IsBinaryNumericOp(opId))
            return;

        var lhs = args[0];
        var rhs = args[1];
        if (lhs.Type.LlvmType == rhs.Type.LlvmType)
            return;

        // Shifts always preserve the LHS width.
        var commonTy = opId is EilIntrinsicOps.Shl or EilIntrinsicOps.ShrL or EilIntrinsicOps.ShrA
            ? lhs.Type
            : (lhs.Type.Size >= rhs.Type.Size ? lhs.Type : rhs.Type);

        if (LlvmIntrinsicLowerer.IsFloatOp(opId))
        {
            if (lhs.Type.IsFloat && rhs.Type.IsFloat)
            {
                args[0] = CoerceNumericArg(ir, lhs, commonTy, isUnsigned: false, nextTemp);
                args[1] = CoerceNumericArg(ir, rhs, commonTy, isUnsigned: false, nextTemp);
            }
            return;
        }

        if (lhs.Type.LlvmType.StartsWith('i') && rhs.Type.LlvmType.StartsWith('i'))
        {
            args[0] = CoerceNumericArg(ir, lhs, commonTy, isUnsigned, nextTemp);
            args[1] = CoerceNumericArg(ir, rhs, commonTy, isUnsigned, nextTemp);
        }
    }

    private static (string Value, LlvmTypeInfo Type) CoerceNumericArg(
        LlvmIrBuilder ir,
        (string Value, LlvmTypeInfo Type) arg,
        LlvmTypeInfo targetTy,
        bool isUnsigned,
        Func<string> nextTemp)
    {
        if (arg.Type.LlvmType == targetTy.LlvmType)
            return arg;

        if (arg.Type.LlvmType.StartsWith('i') && targetTy.LlvmType.StartsWith('i'))
        {
            string val = isUnsigned
                ? CoerceIntSimple(ir, arg.Value, arg.Type.LlvmType, targetTy.LlvmType, nextTemp)
                : EmitIntCoerce(ir, arg.Value, arg.Type.LlvmType, targetTy.LlvmType, nextTemp);
            return (val, targetTy);
        }

        if (arg.Type.IsFloat && targetTy.IsFloat)
        {
            string castTmp = nextTemp();
            ir.Line(targetTy.Size > arg.Type.Size
                ? $"{castTmp} = fpext {arg.Type.LlvmType} {arg.Value} to {targetTy.LlvmType}"
                : $"{castTmp} = fptrunc {arg.Type.LlvmType} {arg.Value} to {targetTy.LlvmType}");
            return (castTmp, targetTy);
        }

        return arg;
    }

    private static string CoerceIntSimple(LlvmIrBuilder ir, string value, string fromType, string toType, Func<string> nextTemp)
    {
        if (fromType == toType || !fromType.StartsWith('i') || !toType.StartsWith('i'))
            return value;
        int fromBits = int.Parse(fromType[1..]);
        int toBits = int.Parse(toType[1..]);
        string tmp = nextTemp();
        ir.Line(toBits > fromBits
            ? $"{tmp} = zext {fromType} {value} to {toType}"
            : $"{tmp} = trunc {fromType} {value} to {toType}");
        return tmp;
    }

    private string ExtractDynField(LlvmIrBuilder ir, string fatVal, LlvmTypeInfo fatTy, int fieldIndex, Func<string> nextTemp)
    {
        string loadedFat = fatVal;
        if (!fatTy.IsDyn && fatTy.LlvmType != layout.DynType.LlvmType)
        {
            loadedFat = nextTemp();
            ir.Line($"{loadedFat} = load {layout.DynType.LlvmType}, ptr {fatVal}, align {layout.Target.PointerBytes}");
        }
        string res = nextTemp();
        ir.Line($"{res} = extractvalue {layout.DynType.LlvmType} {loadedFat}, {fieldIndex}");
        return res;
    }

    private void EmitDynCallCore(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilPlace dst,
        string fatVal,
        LlvmTypeInfo fatTy,
        MetaToken traitTok,
        int slot,
        List<(string Value, LlvmTypeInfo Type)> extraArgs,
        LlvmTypeInfo retTy,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        string loadedFat = fatVal;
        if (!fatTy.IsDyn && fatTy.LlvmType != layout.DynType.LlvmType)
        {
            loadedFat = nextTemp();
            ir.Line($"{loadedFat} = load {layout.DynType.LlvmType}, ptr {fatVal}, align {layout.Target.PointerBytes}");
        }
        string dataPtr = nextTemp();
        string vtPtr = nextTemp();
        ir.Line($"{dataPtr} = extractvalue {layout.DynType.LlvmType} {loadedFat}, 0");
        ir.Line($"{vtPtr} = extractvalue {layout.DynType.LlvmType} {loadedFat}, 1");

        // Resolve secondary trait vtable dynamically for multi-bound trait objects `(A + B)&`.
        if (vtables is not null && vtables.HasTraitMap && !traitTok.IsNull)
        {
            ulong targetTraitId = vtables.GetTypeId(module, traitTok);
            if (targetTraitId != 0)
            {
                string tiPtr = nextTemp();
                string actualId = nextTemp();
                string foundVt = nextTemp();
                string hasFound = nextTemp();
                string selVt = nextTemp();
                ir.Line($"{tiPtr} = load ptr, ptr {vtPtr}, align {layout.Target.PointerBytes}");
                ir.Line($"{actualId} = load i64, ptr {tiPtr}, align 8");
                ir.Line($"{foundVt} = call ptr @__eisho_rt_find_trait(i64 {actualId}, i64 {unchecked((long)targetTraitId)})");
                ir.Line($"{hasFound} = icmp ne ptr {foundVt}, null");
                ir.Line($"{selVt} = select i1 {hasFound}, ptr {foundVt}, ptr {vtPtr}");
                vtPtr = selVt;
            }
        }

        // Apply vtable header data_offset (+0x10 on 64-bit) to recover true object start.
        string offPtr = nextTemp();
        string offVal = nextTemp();
        string selfPtr = nextTemp();
        ir.Line($"{offPtr} = getelementptr inbounds i8, ptr {vtPtr}, i64 {LlvmVTableEmitter.DataOffsetByteOffset}");
        ir.Line($"{offVal} = load i64, ptr {offPtr}, align 8");
        ir.Line($"{selfPtr} = getelementptr inbounds i8, ptr {dataPtr}, i64 {offVal}");

        EmitVTableSlotCall(ir, hdr, dst, selfPtr, vtPtr, slot, extraArgs, retTy, slotInfo, slotType, ssaValues, nextTemp);
    }

    private void EmitVTableSlotCall(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilPlace dst,
        string selfPtr,
        string vtPtr,
        int slot,
        List<(string Value, LlvmTypeInfo Type)> extraArgs,
        LlvmTypeInfo retTy,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        int rawSlot = LlvmVTableEmitter.VTableHeaderSlots + slot;
        string slotPtr = nextTemp();
        string fnPtr = nextTemp();
        ir.Line($"{slotPtr} = getelementptr inbounds ptr, ptr {vtPtr}, i64 {rawSlot}");
        ir.Line($"{fnPtr} = load ptr, ptr {slotPtr}, align {layout.Target.PointerBytes}");

        var callArgs = new List<string>(extraArgs.Count + 1) { $"ptr {selfPtr}" };
        foreach (var (v, t) in extraArgs)
            callArgs.Add($"{t.LlvmType} {v}");

        if (retTy.IsZst || retTy.IsNever)
        {
            ir.Line($"call void {fnPtr}({string.Join(", ", callArgs)})");
            if (retTy.IsNever)
                ir.Line("unreachable");
        }
        else
        {
            string res = nextTemp();
            ir.Line($"{res} = call {retTy.LlvmType} {fnPtr}({string.Join(", ", callArgs)})");
            StoreToPlace(ir, hdr, dst, res, retTy, slotInfo, slotType, ssaValues, nextTemp);
        }
    }

    private string EmitIsTypeCheck(LlvmIrBuilder ir, string val, LlvmTypeInfo valTy, MetaToken targetTok, Func<string> nextTemp)
    {
        string vtPtr;
        if (valTy.IsDyn || valTy.LlvmType == layout.DynType.LlvmType)
        {
            vtPtr = ExtractDynField(ir, val, valTy, 1, nextTemp);
        }
        else
        {
            vtPtr = nextTemp();
            ir.Line($"{vtPtr} = load ptr, ptr {val}, align {layout.Target.PointerBytes}");
        }
        string tiPtr = nextTemp();
        string actualId = nextTemp();
        ir.Line($"{tiPtr} = load ptr, ptr {vtPtr}, align {layout.Target.PointerBytes}");
        ir.Line($"{actualId} = load i64, ptr {tiPtr}, align 8");

        ulong targetId = vtables is not null ? vtables.GetTypeId(module, targetTok) : 0;
        string exact = nextTemp();
        ir.Line($"{exact} = icmp eq i64 {actualId}, {unchecked((long)targetId)}");

        if (vtables is null)
            return exact;

        bool targetIsTrait = false;
        if (graph is not null && graph.TryResolveType(module, targetTok, out var rt))
            targetIsTrait = rt.Row.TypeKind == TypeKind.Trait;
        else if (targetTok.Table == TableId.TypeDef && targetTok.Row < module.Meta.TypeDefs.Length)
            targetIsTrait = module.Meta.TypeDefs[(int)targetTok.Row].TypeKind == TypeKind.Trait;

        if (targetIsTrait && vtables.HasTraitMap)
        {
            string foundVt = nextTemp();
            string isTrait = nextTemp();
            string hit = nextTemp();
            ir.Line($"{foundVt} = call ptr @__eisho_rt_find_trait(i64 {actualId}, i64 {unchecked((long)targetId)})");
            ir.Line($"{isTrait} = icmp ne ptr {foundVt}, null");
            ir.Line($"{hit} = or i1 {exact}, {isTrait}");
            return hit;
        }
        if (vtables.HasBaseMap)
        {
            string baseOff = nextTemp();
            string isBase = nextTemp();
            string hit = nextTemp();
            ir.Line($"{baseOff} = call i64 @__eisho_rt_base_offset(i64 {actualId}, i64 {unchecked((long)targetId)})");
            ir.Line($"{isBase} = icmp sge i64 {baseOff}, 0");
            ir.Line($"{hit} = or i1 {exact}, {isBase}");
            return hit;
        }
        return exact;
    }

    internal LlvmTypeInfo ResolveTraitMethodReturnType(MetaToken ownerTok, ushort slot)
    {
        LoadedModule defMod = module;
        int typeRow = -1;
        if (graph is not null && graph.TryResolveType(module, ownerTok, out var rt))
        {
            defMod = rt.Module;
            typeRow = rt.TypeRow;
        }
        else if (ownerTok.Table == TableId.TypeDef && ownerTok.Row < module.Meta.TypeDefs.Length)
        {
            typeRow = (int)ownerTok.Row;
        }

        if (typeRow >= 0 && typeRow < defMod.Meta.TypeDefs.Length)
        {
            var td = defMod.Meta.TypeDefs[typeRow];
            var methods = defMod.Meta.GetMethodsOfType(typeRow);
            int curSlot = 0;
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i].Flags.HasFlag(FuncFlags.Static))
                    continue;
                int fRow = (int)td.FirstMethod + i;
                var fTok = MetaToken.Make(TableId.FuncDef, (uint)fRow);
                int mSlot = defMod.Meta.TryFindDispatchInfo(fTok, out var di) ? di.VTableSlot : curSlot;
                if (mSlot == slot)
                    return new TargetLayoutEngine(layout.Target, defMod, graph).ResolveFuncSignature(fRow).ReturnType;
                curSlot = Math.Max(curSlot, mSlot + 1);
            }
        }
        return layout.PtrType;
    }

    internal static string SlotAllocaName(EilBodyHeader hdr, uint slot)
    {
        ushort namedEnd = hdr.NamedVarCount;
        return slot < namedEnd ? $"%var_{slot}" : $"%tmp_{slot - namedEnd}";
    }

    private static string EmitToBool(LlvmIrBuilder ir, string val, string ty, Func<string> nextTemp)
    {
        string res = nextTemp();
        ir.Line(ty == "ptr"
            ? $"{res} = icmp ne ptr {val}, null"
            : $"{res} = icmp ne {ty} {val}, 0");
        return res;
    }

    private static string DefaultValue(LlvmTypeInfo ty)
    {
        if (ty.IsPointerLike) return "null";
        if (ty.IsFloat) return ty.LlvmType == "fp128" ? "0xL00000000000000000000000000000000" : "0.0";
        if (ty.LlvmType.StartsWith('i')) return "0";
        return "zeroinitializer";
    }

    internal LlvmTypeInfo InferDefaultSlotType(SlotAnalysis info, uint slot)
        => info.DropFlags.Contains(slot) ? new LlvmTypeInfo("i1", 1, 1) : layout.PtrType;

    internal ResolvedTypeArg[]? TryGetOwnerTypeArgs(EilPlace place, int fieldProjIdx)
    {
        if (place.RootKind != EilPlaceRootKind.Var)
            return null;
        if (fieldProjIdx > 0 &&
            !(fieldProjIdx == 1 && place.Projections is { Length: > 0 } ps && ps[0].Kind is EilPlaceProjKind.DerefRef or EilPlaceProjKind.DerefPtr))
        {
            return null;
        }

        ResolvedTypeArg? resolved = null;
        if (currentSlotResolvedTypes.TryGetValue(place.VarIndex, out var ownerResolved))
        {
            resolved = ownerResolved;
        }
        else if (currentSlotTypeBlobs.TryGetValue(place.VarIndex, out uint ownerBlob) &&
                 ownerBlob != 0 &&
                 TryResolveResolvedTypeFromBlob(ownerBlob, out var ownerFromBlob))
        {
            resolved = ownerFromBlob;
        }

        while (resolved is { Kind: ResolvedTypeArgKind.Reference or ResolvedTypeArgKind.ManagedReference or ResolvedTypeArgKind.Pointer, Element: not null })
        {
            resolved = resolved.Element;
        }

        return resolved is { Kind: ResolvedTypeArgKind.Generic, Children.Length: > 0 }
            ? resolved.Children
            : null;
    }

    internal int ComputeFieldByteOffset(MetaToken fieldTok, ResolvedTypeArg[]? ownerTypeArgs = null)
    {
        var defMod = module;
        int targetRow;
        int ownerRow = -1;

        if (graph is not null && graph.TryResolveField(module, fieldTok, out var rf))
        {
            defMod = rf.Module;
            targetRow = rf.FieldRow;
            ownerRow = rf.OwnerTypeRow;
        }
        else if (fieldTok.Table == TableId.FieldDef && fieldTok.Row < module.Meta.FieldDefs.Length)
        {
            targetRow = (int)fieldTok.Row;
        }
        else
        {
            return 0;
        }

        if (!defMod.Meta.HasTable(TableId.TypeDef))
            return 0;

        var types = defMod.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        bool hasSent = types.Length > defMod.Meta.TypeDefs.Length;
        if (ownerRow < 0)
        {
            for (int t = 0; t < defMod.Meta.TypeDefs.Length; t++)
            {
                uint s = types[t].FirstField;
                uint e = hasSent ? types[t + 1].FirstField : (uint)defMod.Meta.FieldDefs.Length;
                if ((uint)targetRow >= s && (uint)targetRow < e)
                {
                    ownerRow = t;
                    break;
                }
            }
        }
        if (ownerRow < 0 || ownerRow >= defMod.Meta.TypeDefs.Length)
            return 0;

        uint start = types[ownerRow].FirstField;
        var defLayout = ReferenceEquals(defMod, module) ? layout : new TargetLayoutEngine(layout.Target, defMod, graph);
        var typeArgs = ownerTypeArgs is { Length: > 0 }
            ? ownerTypeArgs
            : (genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null);
        int offset = types[ownerRow].TypeKind == TypeKind.Class ? layout.Target.PointerBytes * 2 : 0;
        for (uint r = start; r < (uint)targetRow; r++)
        {
            var f = defMod.Meta.FieldDefs[(int)r];
            if (f.Flags.HasFlag(VarFlags.Static))
                continue;
            var ft = defLayout.ResolveBlobType(f.TypeBlob, typeArgs);
            if (ft.IsZst) continue;
            int align = Math.Max(1, ft.Align);
            offset = TargetLayoutEngine.AlignUp(offset, align) + ft.Size;
        }
        var tf = defLayout.ResolveBlobType(defMod.Meta.FieldDefs[targetRow].TypeBlob, typeArgs);
        return TargetLayoutEngine.AlignUp(offset, Math.Max(1, tf.Align));
    }

    internal void InferSlotTypes(EilBody body, int funcRow, Dictionary<uint, LlvmTypeInfo> slotType, Dictionary<uint, int> minSlotBytes, LlvmTypeInfo returnType)
    {
        void BumpSize(uint varIdx, int bytes)
        {
            if (bytes <= 0) return;
            if (!minSlotBytes.TryGetValue(varIdx, out int cur) || bytes > cur)
                minSlotBytes[varIdx] = bytes;
        }

        var typeArgs = genericEnv is not null && !genericEnv.IsEmpty ? genericEnv.TypeArgs : null;

        // Seed parameter pointee types (and resolved owner types) so deref_ref($param) and generic field offsets use exact widths.
        if (funcRow >= 0 && funcRow < module.Meta.FuncDefs.Length)
        {
            foreach (var (pSlot, pPt) in layout.ResolveFuncParamPointeeTypes(funcRow, typeArgs))
                currentSlotPointeeTypes[pSlot] = pPt;

            if (graph is not null)
            {
                uint sigBlob = module.Meta.FuncDefs[funcRow].SignatureBlob;
                if (sigBlob != 0)
                {
                    try
                    {
                        var sig = module.Meta.Blobs.GetBlob(sigBlob);
                        int pos = 0;
                        if (pos < sig.Length && (TypeSigTag)sig[pos++] == TypeSigTag.Function)
                        {
                            pos++; // abi
                            uint pc = VarInt.ReadUInt32(sig, ref pos);
                            for (uint i = 0; i < pc; i++)
                            {
                                if (!GenericEnv.TryDecodeOne(module, graph, sig, ref pos, genericEnv, out var pArg))
                                    break;
                                while (pArg is { Kind: ResolvedTypeArgKind.Reference or ResolvedTypeArgKind.ManagedReference or ResolvedTypeArgKind.Pointer, Element: not null })
                                {
                                    pArg = pArg.Element;
                                }
                                currentSlotResolvedTypes[i] = pArg;
                            }
                        }
                    }
                    catch (System.IO.InvalidDataException) { }
                }
            }
        }

        // Seed exact declared local types (plus pointee / slice-element metadata) from FunctionBody.FirstLocalVar -> LocalVarDef.
        if (funcRow >= 0 && funcRow < module.Meta.FuncDefs.Length)
        {
            var fd = module.Meta.FuncDefs[funcRow];
            if (fd.BodyRow != EishoFormat.NoneIndex && fd.BodyRow < module.Meta.FunctionBodies.Length)
            {
                var fb = module.Meta.FunctionBodies[(int)fd.BodyRow];
                if (fb.FirstLocalVar != EishoFormat.NoneIndex && module.Meta.HasTable(TableId.LocalVarDef))
                {
                    uint localCount = (uint)Math.Max(0, body.Header.NamedVarCount - body.Header.ParamCount);
                    var lvds = module.Meta.LocalVarDefs;
                    for (uint i = 0; i < localCount; i++)
                    {
                        uint idx = fb.FirstLocalVar + i;
                        if (idx >= (uint)lvds.Length) break;
                        uint blob = lvds[(int)idx].TypeBlob;
                        if (blob == 0) continue;
                        uint slot = (uint)body.Header.ParamCount + i;
                        currentSlotTypeBlobs[slot] = blob;
                        var lt = layout.ResolveBlobType(blob, typeArgs);
                        if (!lt.IsZst)
                            slotType[slot] = lt;
                        if (layout.ResolveBlobPointeeType(blob, typeArgs) is { IsZst: false } pt)
                            currentSlotPointeeTypes[slot] = pt;
                        if (layout.ResolveBlobSliceElemType(blob, typeArgs) is { IsZst: false } se)
                            currentSlotSliceElemTypes[slot] = se;
                        if (layout.ResolveBlobArrayElemType(blob, typeArgs) is { IsZst: false } ae)
                            currentSlotArrayElemTypes[slot] = ae;
                    }
                }
            }
        }

        for (int pass = 0; pass < 4; pass++)
        foreach (var blk in body.Blocks)
        {
            foreach (var inst in blk.Instructions)
            {
                if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign or EilOpCode.AssignRaw
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0)
                    && inst.Operands.Length > 0
                    && inst.Operands[0].Kind != EilOperandKind.Const
                    && inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var
                    && (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0)
                    && slotType.TryGetValue(inst.Operands[0].Place.VarIndex, out var srcSlotTy)
                    && !srcSlotTy.IsZst)
                {
                    if (srcSlotTy.Size > (slotType.TryGetValue(inst.Dst.VarIndex, out var curDstTy) ? curDstTy.Size : -1))
                        slotType[inst.Dst.VarIndex] = srcSlotTy;
                    if (currentSlotPointeeTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var srcPt))
                        currentSlotPointeeTypes.TryAdd(inst.Dst.VarIndex, srcPt);
                    if (currentSlotSliceElemTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var srcSe))
                        currentSlotSliceElemTypes.TryAdd(inst.Dst.VarIndex, srcSe);
                    if (currentSlotTypeBlobs.TryGetValue(inst.Operands[0].Place.VarIndex, out uint srcBlob) && srcBlob != 0)
                        currentSlotTypeBlobs.TryAdd(inst.Dst.VarIndex, srcBlob);
                    if (currentSlotResolvedTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var srcResolved))
                        currentSlotResolvedTypes.TryAdd(inst.Dst.VarIndex, srcResolved);
                }
                if (inst.OpCode is EilOpCode.CallDyn or EilOpCode.CallVirt
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    var rt = ResolveTraitMethodReturnType(inst.Token, inst.Slot);
                    if (!rt.IsZst)
                        slotType[inst.Dst.VarIndex] = rt;
                }
                if (inst.OpCode == EilOpCode.Ret && !returnType.IsZst &&
                    inst.Operands.Length > 0 && inst.Operands[0].Kind != EilOperandKind.Const &&
                    inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                    (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0))
                {
                    slotType[inst.Operands[0].Place.VarIndex] = returnType;
                }

                if (inst.OpCode == EilOpCode.DropFlagSet)
                    slotType[inst.VarIndex] = new LlvmTypeInfo("i1", 1, 1);

                if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign or EilOpCode.AssignRaw
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0)
                    && inst.Operands.Length > 0
                    && inst.Operands[0].Kind == EilOperandKind.Const)
                {
                    var ct = layout.ResolveToken(inst.Operands[0].Const.TypeToken);
                    if (!ct.IsZst)
                        // Never shrink a wider slot type from LocalVarDef (e.g. NUInt i64 assigned const.int i32 0).
                    if (!slotType.TryGetValue(inst.Dst.VarIndex, out var prevTy) || ct.Size >= prevTy.Size)
                        slotType[inst.Dst.VarIndex] = ct;
                }
                else if (inst.OpCode is EilOpCode.Call or EilOpCode.CallExtern
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    if (inst.Token.Table == TableId.FuncDef && inst.Token.Row < module.Meta.FuncDefs.Length)
                    {
                        var callArgs = (int)inst.Token.Row == funcRow ? typeArgs : null;
                        var rt = layout.ResolveFuncSignature((int)inst.Token.Row, callArgs).ReturnType;
                        var selfRf = new ResolvedFunc(module, (int)inst.Token.Row);
                        if (graph is not null && genericEnv is not null)
                        {
                            if (selfRf.Row.Owner.Table == TableId.TypeDef &&
                                selfRf.Row.Owner.Row < selfRf.Module.Meta.TypeDefs.Length &&
                                selfRf.Module.Meta.TypeDefs[(int)selfRf.Row.Owner.Row].TypeKind == TypeKind.Trait)
                            {
                                ResolvedTypeArg? receiverHint = null;
                                if (inst.Operands.Length > 0 &&
                                    inst.Operands[0].Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove &&
                                    inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                    (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                                    currentSlotResolvedTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var hintArg))
                                {
                                    receiverHint = hintArg;
                                }
                                if (genericEnv.TryResolveTraitMethod(selfRf, graph, receiverHint, out var concreteImpl, out var concreteTraitEnv))
                                {
                                    var cLayout = new TargetLayoutEngine(layout.Target, concreteImpl.Module, graph);
                                    rt = cLayout.ResolveFuncSignature(concreteImpl.FuncRow, concreteTraitEnv?.TypeArgs).ReturnType;
                                }
                            }
                        }
                        if (!rt.IsZst && (!slotType.TryGetValue(inst.Dst.VarIndex, out var p) || rt.Size >= p.Size))
                            slotType[inst.Dst.VarIndex] = rt;
                        if (layout.ResolveFuncReturnPointeeType((int)inst.Token.Row, callArgs) is { IsZst: false } rpt)
                            currentSlotPointeeTypes[inst.Dst.VarIndex] = rpt;
                        if (layout.ResolveFuncReturnSliceElemType((int)inst.Token.Row, callArgs) is { IsZst: false } rse)
                            currentSlotSliceElemTypes[inst.Dst.VarIndex] = rse;
                        if (selfRf.Row.Flags.HasFlag(FuncFlags.Intrinsic) &&
                            selfRf.Module.GetString(selfRf.Row.NameStr) is "Arrow" or "ArrowMut" &&
                            inst.Operands.Length > 0 &&
                            inst.Operands[0].Kind != EilOperandKind.Const &&
                            inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                            (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0))
                        {
                            uint srcVar = inst.Operands[0].Place.VarIndex;
                            if (currentSlotResolvedTypes.TryGetValue(srcVar, out var srcResolved))
                                currentSlotResolvedTypes.TryAdd(inst.Dst.VarIndex, srcResolved);
                            if (currentSlotTypeBlobs.TryGetValue(srcVar, out uint srcBlob) && srcBlob != 0)
                                currentSlotTypeBlobs.TryAdd(inst.Dst.VarIndex, srcBlob);
                            if (currentSlotPointeeTypes.TryGetValue(srcVar, out var srcPt))
                                currentSlotPointeeTypes.TryAdd(inst.Dst.VarIndex, srcPt);
                            if (currentSlotSliceElemTypes.TryGetValue(srcVar, out var srcSe))
                                currentSlotSliceElemTypes.TryAdd(inst.Dst.VarIndex, srcSe);
                        }
                    }
                    else if (graph is not null && graph.TryResolveFunc(module, inst.Token, out var rfSig))
                    {
                        var calleeEnv = GenericEnv.DecodeMethodSpec(module, graph, inst.Token, genericEnv);
                        var effInferEnv = calleeEnv ?? genericEnv;
                        if (rfSig.Row.Owner.Table == TableId.TypeDef &&
                            rfSig.Row.Owner.Row < rfSig.Module.Meta.TypeDefs.Length &&
                            rfSig.Module.Meta.TypeDefs[(int)rfSig.Row.Owner.Row].TypeKind == TypeKind.Trait)
                        {
                            ResolvedTypeArg? receiverHint = null;
                            if (inst.Operands.Length > 0 &&
                                inst.Operands[0].Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove &&
                                inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                                currentSlotResolvedTypes.TryGetValue(inst.Operands[0].Place.VarIndex, out var hintArg))
                            {
                                receiverHint = hintArg;
                            }
                            if ((effInferEnv is not null || receiverHint is not null) &&
                                (effInferEnv ?? new GenericEnv(Array.Empty<ResolvedTypeArg>())).TryResolveTraitMethod(rfSig, graph, receiverHint, out var concreteImpl, out var concreteTraitEnv))
                            {
                                rfSig = concreteImpl;
                                calleeEnv = concreteTraitEnv;
                            }
                        }
                        // Only fall back to caller genericEnv when calling the same generic function (never leak caller's R into RangeBounds<T>.ResolveRange!).
                        var cArgs = calleeEnv is not null
                            ? calleeEnv.TypeArgs
                            : (rfSig.Module == module && rfSig.FuncRow == funcRow ? genericEnv?.TypeArgs : null);
                        var rLayout = new TargetLayoutEngine(layout.Target, rfSig.Module, graph);
                        var rt = rLayout.ResolveFuncSignature(rfSig.FuncRow, cArgs).ReturnType;
                        if (!rt.IsZst && (!slotType.TryGetValue(inst.Dst.VarIndex, out var p) || rt.Size >= p.Size))
                            slotType[inst.Dst.VarIndex] = rt;
                        if (rLayout.ResolveFuncReturnPointeeType(rfSig.FuncRow, cArgs) is { IsZst: false } rpt)
                            currentSlotPointeeTypes[inst.Dst.VarIndex] = rpt;
                        if (rLayout.ResolveFuncReturnSliceElemType(rfSig.FuncRow, cArgs) is { IsZst: false } rse)
                            currentSlotSliceElemTypes[inst.Dst.VarIndex] = rse;
                        if (rfSig.Row.Flags.HasFlag(FuncFlags.Intrinsic) &&
                            rfSig.Module.GetString(rfSig.Row.NameStr) is "Arrow" or "ArrowMut" &&
                            inst.Operands.Length > 0 &&
                            inst.Operands[0].Kind != EilOperandKind.Const &&
                            inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                            (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0))
                        {
                            uint srcVar = inst.Operands[0].Place.VarIndex;
                            if (currentSlotResolvedTypes.TryGetValue(srcVar, out var srcResolved))
                                currentSlotResolvedTypes.TryAdd(inst.Dst.VarIndex, srcResolved);
                            if (currentSlotTypeBlobs.TryGetValue(srcVar, out uint srcBlob) && srcBlob != 0)
                                currentSlotTypeBlobs.TryAdd(inst.Dst.VarIndex, srcBlob);
                            if (currentSlotPointeeTypes.TryGetValue(srcVar, out var srcPt))
                                currentSlotPointeeTypes.TryAdd(inst.Dst.VarIndex, srcPt);
                            if (currentSlotSliceElemTypes.TryGetValue(srcVar, out var srcSe))
                                currentSlotSliceElemTypes.TryAdd(inst.Dst.VarIndex, srcSe);
                        }
                    }
                }
                else if (inst.OpCode is EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
                    && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.PtrType;
                    if (inst.TargetPlace.RootKind == EilPlaceRootKind.Var &&
                        (inst.TargetPlace.Projections is null || inst.TargetPlace.Projections.Length == 0))
                    {
                        if (currentSlotResolvedTypes.TryGetValue(inst.TargetPlace.VarIndex, out var targetResolved))
                            currentSlotResolvedTypes.TryAdd(inst.Dst.VarIndex, targetResolved);
                        if (currentSlotTypeBlobs.TryGetValue(inst.TargetPlace.VarIndex, out uint targetBlob) && targetBlob != 0)
                            currentSlotTypeBlobs.TryAdd(inst.Dst.VarIndex, targetBlob);
                    }
                }
                else if (inst.OpCode is EilOpCode.AggStruct or EilOpCode.AggTuple
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                {
                    var st = layout.ResolveToken(inst.Token);
                    if (st.IsZst && inst.Operands.Length > 0)
                    {
                        var elemInfos = new List<string>(inst.Operands.Length);
                        int totalSz = 0;
                        int maxAl = 1;
                        foreach (var op in inst.Operands)
                        {
                            LlvmTypeInfo et = op.Kind == EilOperandKind.Const
                                ? layout.ResolveToken(op.Const.TypeToken)
                                : ResolvePlaceType(op.Place, slotType);
                            if (et.IsZst) continue;
                            int al = Math.Max(1, et.Align);
                            totalSz = TargetLayoutEngine.AlignUp(totalSz, al) + et.Size;
                            if (al > maxAl) maxAl = al;
                            elemInfos.Add(et.LlvmType);
                        }
                        if (elemInfos.Count > 0)
                            st = new LlvmTypeInfo($"{{ {string.Join(", ", elemInfos)} }}", TargetLayoutEngine.AlignUp(totalSz, maxAl), maxAl);
                    }
                    if (!st.IsZst)
                        slotType[inst.Dst.VarIndex] = st;
                    if (inst.Token.Table == TableId.TypeSpec && inst.Token.Row < module.Meta.TypeSpecs.Length)
                    {
                        uint tsBlob = module.Meta.TypeSpecs[(int)inst.Token.Row].SignatureBlob;
                        if (tsBlob != 0)
                            currentSlotTypeBlobs[inst.Dst.VarIndex] = tsBlob;
                    }
                }
                else if (inst.OpCode == EilOpCode.AggVariant && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    LlvmTypeInfo? singlePay = null;
                    int payloadBytes = 8;
                    int payloadAlign = 1;
                    if (inst.Operands.Length > 0 && inst.Operands[0].Kind != EilOperandKind.Const)
                    {
                        var payTy = ResolvePlaceType(inst.Operands[0].Place, slotType);
                        if (!payTy.IsZst)
                        {
                            singlePay = payTy;
                            if (payTy.Size > payloadBytes)
                                payloadBytes = payTy.Size;
                            if (payTy.Align > payloadAlign)
                                payloadAlign = payTy.Align;
                        }
                    }
                    var cand = inst.Operands.Length == 1 && singlePay is { } sp
                        ? TargetLayoutEngine.MakeTaggedPayloadLayout(sp, ResolveEnumTagType(inst.Token))
                        : TargetLayoutEngine.MakeTaggedBufferLayout(ResolveEnumTagType(inst.Token), payloadBytes, payloadAlign);
                    if (!slotType.TryGetValue(inst.Dst.VarIndex, out var curSlotTy) ||
                        (TryParseTaggedEnum(curSlotTy, out _, out _, out bool curIsRaw, out _, out _, out _) && curIsRaw && cand.Size > curSlotTy.Size))
                    {
                        slotType[inst.Dst.VarIndex] = cand;
                    }
                }
                else if (inst.OpCode is EilOpCode.AggSlicePtr or EilOpCode.PtrOffset
                    && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.PtrType;
                }
                else if (inst.OpCode is EilOpCode.AggSliceLen or EilOpCode.PtrDiff
                    && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.SizeIntType;
                }
                else if (inst.OpCode == EilOpCode.AggSlice && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.SliceType;
                }
                else if (inst.OpCode == EilOpCode.DynMake && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.DynType;
                }
                else if (inst.OpCode is EilOpCode.DynData or EilOpCode.DynVTable && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = layout.PtrType;
                }
                else if (inst.OpCode == EilOpCode.CastIsType && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = new LlvmTypeInfo("i1", 1, 1);
                }
                else if (inst.OpCode == EilOpCode.CastDowncast && inst.Dst.RootKind == EilPlaceRootKind.Var)
                {
                    slotType[inst.Dst.VarIndex] = inst.Flags != 0 ? layout.OptionalPtrType : layout.PtrType;
                }
            }
        }

        // Second pass for AssignInit/Assign from AggStruct/AggTuple temps whose slotType was populated above.
        foreach (var blk in body.Blocks)
        {
            foreach (var inst in blk.Instructions)
            {
                if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign or EilOpCode.AssignRaw
                    && inst.Dst.RootKind == EilPlaceRootKind.Var
                    && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0)
                    && inst.Operands.Length > 0
                    && inst.Operands[0].Kind != EilOperandKind.Const
                    && inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var
                    && (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0)
                    && slotType.TryGetValue(inst.Operands[0].Place.VarIndex, out var srcSlotTy2)
                    && !srcSlotTy2.IsZst
                    && (!slotType.TryGetValue(inst.Dst.VarIndex, out var dstSlotTy2) ||
                        srcSlotTy2.Size > dstSlotTy2.Size ||
                        (dstSlotTy2.LlvmType == "ptr" && srcSlotTy2.LlvmType.StartsWith("{ "))))
                {
                    slotType[inst.Dst.VarIndex] = srcSlotTy2;
                }
            }
        }

        // Ensure any direct field projection on a root var has enough alloca bytes to hold the field.
        // Run after slot type/blob inference finishes so generic owner type args are known before computing offsets.
        foreach (var blk in body.Blocks)
        {
            foreach (var inst in blk.Instructions)
            {
                if (inst.Dst.RootKind == EilPlaceRootKind.Var &&
                    inst.Dst.Projections is { Length: > 0 } projs &&
                    projs[0].Kind is EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec)
                {
                    var dstOwnerArgs = TryGetOwnerTypeArgs(inst.Dst, 0);
                    int off = ComputeFieldByteOffset(projs[0].Token, dstOwnerArgs);
                    var effFieldArgs = dstOwnerArgs ?? typeArgs;
                    int fSz = 8;
                    if (graph is not null && graph.TryResolveField(module, projs[0].Token, out var rfd))
                    {
                        var rfdLayout = ReferenceEquals(rfd.Module, module) ? layout : new TargetLayoutEngine(layout.Target, rfd.Module, graph);
                        var ft = rfdLayout.ResolveBlobType(rfd.Row.TypeBlob, effFieldArgs);
                        if (!ft.IsZst) fSz = ft.Size;
                    }
                    else if (projs[0].Token.Table == TableId.FieldDef && projs[0].Token.Row < module.Meta.FieldDefs.Length)
                    {
                        var ft = layout.ResolveBlobType(module.Meta.FieldDefs[(int)projs[0].Token.Row].TypeBlob, effFieldArgs);
                        if (!ft.IsZst) fSz = ft.Size;
                    }
                    BumpSize(inst.Dst.VarIndex, off + fSz);
                    if (inst.Operands.Length > 0 && inst.Operands[0].Kind != EilOperandKind.Const &&
                        inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var)
                    {
                        var srcTy = ResolvePlaceType(inst.Operands[0].Place, slotType);
                        if (!srcTy.IsZst)
                            BumpSize(inst.Dst.VarIndex, off + srcTy.Size);
                    }
                }
            }
        }
    }

    internal sealed class SlotAnalysis
    {
        public HashSet<uint> NeedsAlloca { get; } = [];
        public HashSet<uint> DropFlags { get; } = [];
        public HashSet<uint> UndefInitSlots { get; } = [];
    }

    internal SlotAnalysis AnalyzeSlots(EilBody body)
    {
        var analysis = new SlotAnalysis();
        ushort namedEnd = body.Header.NamedVarCount;
        var writeCount = new Dictionary<uint, int>();
        var writeBlock = new Dictionary<uint, uint>();
        var readOutsideBlock = new HashSet<uint>();
        var addrTaken = new HashSet<uint>();

        // Parameters and declared locals ($N) always get entry-block allocas.
        for (uint s = 0; s < namedEnd; s++)
            analysis.NeedsAlloca.Add(s);

        foreach (var blk in body.Blocks)
        {
            foreach (var inst in blk.Instructions)
            {
                if (inst.OpCode is EilOpCode.DropFlagSet or EilOpCode.DropCond)
                {
                    analysis.DropFlags.Add(inst.VarIndex);
                    analysis.NeedsAlloca.Add(inst.VarIndex);
                }
                if (inst.OpCode is EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
                    or EilOpCode.AggDiscriminant or EilOpCode.AggDiscriminantSet
                    && inst.TargetPlace.RootKind == EilPlaceRootKind.Var)
                {
                    addrTaken.Add(inst.TargetPlace.VarIndex);
                }

                if (inst.Dst.RootKind == EilPlaceRootKind.Var && HasDstWrite(inst.OpCode))
                {
                    uint v = inst.Dst.VarIndex;
                    bool isFirstWrite = !writeCount.ContainsKey(v);
                    writeCount[v] = writeCount.TryGetValue(v, out int c) ? c + 1 : 1;
                    writeBlock[v] = blk.Index;
                    if (isFirstWrite && (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0))
                    {
                        if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign &&
                            inst.Operands.Length == 1 &&
                            inst.Operands[0].Kind == EilOperandKind.Const &&
                            inst.Operands[0].Const.Kind == EilConstKind.Init &&
                            inst.Operands[0].Const.InitKind == EilConstInitKind.Undef)
                        {
                            analysis.UndefInitSlots.Add(v);
                        }
                        else if (inst.OpCode == EilOpCode.AggArrayWith)
                        {
                            analysis.UndefInitSlots.Add(v);
                        }
                        else if (inst.OpCode == EilOpCode.Call &&
                                 graph is not null &&
                                 graph.TryResolveFunc(module, inst.Token, out var rfU) &&
                                 rfU.Row.Flags.HasFlag(FuncFlags.Intrinsic) &&
                                 rfU.Module.GetString(rfU.Row.NameStr) == "Uninit")
                        {
                            analysis.UndefInitSlots.Add(v);
                        }
                        else if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign &&
                                 inst.Operands.Length == 1 &&
                                 inst.Operands[0].Kind is EilOperandKind.Move or EilOperandKind.Copy or EilOperandKind.CopyOrMove &&
                                 inst.Operands[0].Place.RootKind == EilPlaceRootKind.Var &&
                                 (inst.Operands[0].Place.Projections is null || inst.Operands[0].Place.Projections.Length == 0) &&
                                 analysis.UndefInitSlots.Contains(inst.Operands[0].Place.VarIndex))
                        {
                            analysis.UndefInitSlots.Add(v);
                        }
                    }
                }

                foreach (var op in inst.Operands)
                {
                    if (op.Kind != EilOperandKind.Const && op.Place.RootKind == EilPlaceRootKind.Var)
                    {
                        uint v = op.Place.VarIndex;
                        if (op.Place.Projections is { Length: > 0 })
                            addrTaken.Add(v);
                        if (writeBlock.TryGetValue(v, out uint wb) && wb != blk.Index)
                            readOutsideBlock.Add(v);
                        else if (!writeBlock.ContainsKey(v))
                            readOutsideBlock.Add(v);
                    }
                }
            }
        }

        // Any temp (%N) that is address-taken, multi-written, or read across basic blocks gets an entry-block alloca.
        for (uint s = namedEnd; s < body.Header.VarCount; s++)
        {
            bool multiWrite = writeCount.TryGetValue(s, out int wc) && wc > 1;
            if (addrTaken.Contains(s) || multiWrite || readOutsideBlock.Contains(s))
                analysis.NeedsAlloca.Add(s);
        }
        return analysis;
    }

    private static bool HasDstWrite(EilOpCode op) => op is
        EilOpCode.AssignInit or EilOpCode.Assign or EilOpCode.AssignRaw
        or EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
        or EilOpCode.Select or EilOpCode.Call or EilOpCode.CallExtern or EilOpCode.CallVirt or EilOpCode.CallDyn or EilOpCode.CallIndirect
        or EilOpCode.AggStruct or EilOpCode.AggTuple or EilOpCode.AggArray or EilOpCode.AggArrayRepeat or EilOpCode.AggArrayWith
        or EilOpCode.AggVariant or EilOpCode.AggDiscriminant or EilOpCode.AggSlice or EilOpCode.AggSlicePtr or EilOpCode.AggSliceLen
        or EilOpCode.AggUntagged or EilOpCode.AggClosure or EilOpCode.AggFnPtr
        or EilOpCode.AllocStack or EilOpCode.AtomicLoadStore or EilOpCode.AtomicRmwCas
        or EilOpCode.PtrOffset or EilOpCode.PtrDiff or EilOpCode.OptSome or EilOpCode.OptIsSome or EilOpCode.OptUnwrap
        or EilOpCode.CastBit or EilOpCode.CastPtr or EilOpCode.CastPtrInt or EilOpCode.CastUpcast
        or EilOpCode.CastIsType or EilOpCode.CastDowncast or EilOpCode.DynMake or EilOpCode.DynData or EilOpCode.DynVTable
        or EilOpCode.CmpIsNull
        or EilOpCode.TypeSizeOf or EilOpCode.TypeAlignOf or EilOpCode.TypeStrideOf or EilOpCode.TypeOffsetOf or EilOpCode.TypeTraitQuery or EilOpCode.TargetDefined
        or EilOpCode.TypeToken or EilOpCode.FuncToken or EilOpCode.FieldToken;

    internal static bool TryEvalConstBool(EilOperand op, Dictionary<uint, bool> constBools, out bool value)
    {
        if (op.Kind == EilOperandKind.Const && op.Const.Kind == EilConstKind.Int)
        {
            value = op.Const.IntValue != 0;
            return true;
        }
        if (op.Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove &&
            op.Place.RootKind == EilPlaceRootKind.Var &&
            (op.Place.Projections is null || op.Place.Projections.Length == 0) &&
            constBools.TryGetValue(op.Place.VarIndex, out value))
        {
            return true;
        }
        value = false;
        return false;
    }

    internal HashSet<uint> ComputeReachableBlocks(EilBody body, HashSet<string> defines, out Dictionary<uint, bool> constBools)
    {
        var byIdx = new Dictionary<uint, EilBlock>(body.Blocks.Count);
        var writeCount = new Dictionary<uint, int>();
        var addrTaken = new HashSet<uint>();
        foreach (var blk in body.Blocks)
        {
            byIdx[blk.Index] = blk;
            foreach (var inst in blk.Instructions)
            {
                if (inst.OpCode is EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
                    && inst.TargetPlace.RootKind == EilPlaceRootKind.Var)
                {
                    addrTaken.Add(inst.TargetPlace.VarIndex);
                }
                if (!HasDstWrite(inst.OpCode) || inst.Dst.RootKind != EilPlaceRootKind.Var || inst.Dst.Projections is { Length: > 0 })
                    continue;
                uint s = inst.Dst.VarIndex;
                writeCount[s] = writeCount.GetValueOrDefault(s) + 1;
            }
        }

        ushort namedEnd = body.Header.NamedVarCount;
        // Reachability + constant-boolean propagation (handles TargetDefined, !, &&, || temps only).
        // Never constant-fold user variables (< namedEnd) or address-taken slots mutated via pointers.
        constBools = new Dictionary<uint, bool>();
        var reachable = new HashSet<uint>();
        if (body.Blocks.Count == 0)
            return reachable;

        bool changed = true;
        while (changed)
        {
            changed = false;
            var newReachable = new HashSet<uint>();
            var q = new Queue<uint>();
            newReachable.Add(0);
            q.Enqueue(0);
            while (q.Count > 0)
            {
                uint idx = q.Dequeue();
                if (!byIdx.TryGetValue(idx, out var blk))
                    continue;
                foreach (var inst in blk.Instructions)
                {
                    if (inst.Dst.RootKind == EilPlaceRootKind.Var &&
                        (inst.Dst.Projections is null || inst.Dst.Projections.Length == 0) &&
                        inst.Dst.VarIndex >= namedEnd &&
                        !addrTaken.Contains(inst.Dst.VarIndex) &&
                        writeCount.GetValueOrDefault(inst.Dst.VarIndex) == 1)
                    {
                        uint s = inst.Dst.VarIndex;
                        if (inst.OpCode == EilOpCode.TargetDefined)
                        {
                            bool v = defines.Contains(module.GetUserString(inst.UserStringOffset));
                            if (!constBools.ContainsKey(s)) { constBools[s] = v; changed = true; }
                        }
                        else if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign &&
                                 inst.Operands.Length > 0 &&
                                 TryEvalConstBool(inst.Operands[0], constBools, out bool v))
                        {
                            if (!constBools.ContainsKey(s)) { constBools[s] = v; changed = true; }
                        }
                    }

                    if (inst.OpCode == EilOpCode.Br)
                    {
                        if (newReachable.Add(inst.TargetBb)) q.Enqueue(inst.TargetBb);
                        break;
                    }
                    if (inst.OpCode == EilOpCode.BrIf)
                    {
                        if (TryEvalConstBool(inst.Operands[0], constBools, out bool taken))
                        {
                            uint tgt = taken ? inst.TargetBb : inst.ElseBb;
                            if (newReachable.Add(tgt)) q.Enqueue(tgt);
                        }
                        else
                        {
                            if (newReachable.Add(inst.TargetBb)) q.Enqueue(inst.TargetBb);
                            if (newReachable.Add(inst.ElseBb)) q.Enqueue(inst.ElseBb);
                        }
                        break;
                    }
                    if (inst.OpCode == EilOpCode.Switch)
                    {
                        if (newReachable.Add(inst.TargetBb)) q.Enqueue(inst.TargetBb);
                        foreach (var (_, tgt) in inst.SwitchCases)
                            if (newReachable.Add(tgt)) q.Enqueue(tgt);
                        break;
                    }
                    if (EilOpCodeInfo.IsTerminator(inst.OpCode))
                        break;
                }
            }
            // Wait: also resolve any merge-slot written ONLY on reachable blocks (e.g. !, &&, || result temp).
            if (!changed)
            {
                var reachWrites = new Dictionary<uint, (int Count, bool AllSame, bool Val)>();
                foreach (uint idx in newReachable)
                {
                    if (!byIdx.TryGetValue(idx, out var blk))
                        continue;
                    foreach (var inst in blk.Instructions)
                    {
                        if (!HasDstWrite(inst.OpCode) || inst.Dst.RootKind != EilPlaceRootKind.Var || inst.Dst.Projections is { Length: > 0 })
                            continue;
                        uint s = inst.Dst.VarIndex;
                        if (s < namedEnd || addrTaken.Contains(s) || constBools.ContainsKey(s))
                            continue;
                        if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign &&
                            inst.Operands.Length > 0 &&
                            TryEvalConstBool(inst.Operands[0], constBools, out bool v))
                        {
                            if (!reachWrites.TryGetValue(s, out var rw))
                                reachWrites[s] = (1, true, v);
                            else
                                reachWrites[s] = (rw.Count + 1, rw.AllSame && rw.Val == v, rw.Val);
                        }
                        else
                        {
                            reachWrites[s] = (999, false, false);
                        }
                    }
                }
                foreach (var (s, rw) in reachWrites)
                {
                    if (rw.AllSame && rw.Count == 1)
                    {
                        constBools[s] = rw.Val;
                        changed = true;
                    }
                }
            }
            reachable = newReachable;
        }
        return reachable;
    }

    private int reflLabelCounter;

    private bool TryEmitReflectionIntrinsic(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilInstruction inst,
        string fnSimple,
        List<(string Value, LlvmTypeInfo Type)> args,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        if (!fnSimple.StartsWith("Reflection", StringComparison.Ordinal))
            return false;

        string sizeTy = layout.SizeIntType.LlvmType;
        switch (fnSimple)
        {
            case "ReflectionModuleCount":
            {
                onReflectionReferenced?.Invoke();
                string cnt = nextTemp();
                ir.Line($"{cnt} = load {sizeTy}, ptr @__eisho_reflect_modules_len, align {layout.Target.PointerBytes}");
                StoreToPlace(ir, hdr, inst.Dst, cnt, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
                return true;
            }
            case "ReflectionModuleInfoPtrAt" when args.Count >= 1:
            {
                onReflectionReferenced?.Invoke();
                int lid = reflLabelCounter++;
                string hitBb = $"refl.mhit.{lid}";
                string missBb = $"refl.mmiss.{lid}";
                string doneBb = $"refl.mdone.{lid}";
                string idx = args[0].Value;
                string len = nextTemp();
                ir.Line($"{len} = load {sizeTy}, ptr @__eisho_reflect_modules_len, align {layout.Target.PointerBytes}");
                string inBounds = nextTemp();
                ir.Line($"{inBounds} = icmp ult {sizeTy} {idx}, {len}");
                ir.Line($"br i1 {inBounds}, label %{hitBb}, label %{missBb}");
                ir.Line($"{hitBb}:");
                string gep = nextTemp();
                ir.Line($"{gep} = getelementptr inbounds %__eisho_ModuleInfo, ptr @__eisho_reflect_modules, {sizeTy} {idx}");
                string asInt = nextTemp();
                ir.Line($"{asInt} = ptrtoint ptr {gep} to {sizeTy}");
                ir.Line($"br label %{doneBb}");
                ir.Line($"{missBb}:");
                ir.Line($"br label %{doneBb}");
                ir.Line($"{doneBb}:");
                string res = nextTemp();
                ir.Line($"{res} = phi {sizeTy} [ {asInt}, %{hitBb} ], [ 0, %{missBb} ]");
                StoreToPlace(ir, hdr, inst.Dst, res, layout.SizeIntType, slotInfo, slotType, ssaValues, nextTemp);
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
                if (args.Count < 1)
                    return false;
                onReflectionReferenced?.Invoke();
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
                LlvmTypeInfo dstTy = isKind
                    ? new LlvmTypeInfo("i8", 1, 1, IsSigned: false)
                    : isOptType
                        ? optTypeLayout
                        : layout.SliceType;
                string missVal = isKind
                    ? "0"
                    : isOptType
                        ? $"{{ {optTagTy.LlvmType} 1, ptr null }}"
                        : "zeroinitializer";

                int lid = reflLabelCounter++;
                string hitBb = $"refl.hit.{lid}";
                string missBb = $"refl.miss.{lid}";
                string doneBb = $"refl.done.{lid}";

                string rec = nextTemp();
                ir.Line($"{rec} = call ptr @__eisho_rt_find_type_reflect(i64 {args[0].Value})");
                string isHit = nextTemp();
                ir.Line($"{isHit} = icmp ne ptr {rec}, null");
                ir.Line($"br i1 {isHit}, label %{hitBb}, label %{missBb}");

                ir.Line($"{hitBb}:");
                string fp = nextTemp();
                ir.Line($"{fp} = getelementptr inbounds %__eisho_TypeReflect, ptr {rec}, i32 0, i32 {fieldIdx}");
                string hitVal;
                if (isOptType)
                {
                    string tiPtr = nextTemp();
                    ir.Line($"{tiPtr} = load ptr, ptr {fp}, align {layout.Target.PointerBytes}");
                    string opt0 = nextTemp();
                    ir.Line($"{opt0} = insertvalue {optTypeLayout.LlvmType} {{ {optTagTy.LlvmType} 0, ptr null }}, ptr {tiPtr}, 1");
                    hitVal = opt0;
                }
                else
                {
                    string loaded = nextTemp();
                    int align = isKind ? 1 : layout.Target.PointerBytes;
                    ir.Line($"{loaded} = load {dstTy.LlvmType}, ptr {fp}, align {align}");
                    hitVal = loaded;
                }
                ir.Line($"br label %{doneBb}");

                ir.Line($"{missBb}:");
                ir.Line($"br label %{doneBb}");

                ir.Line($"{doneBb}:");
                string res = nextTemp();
                ir.Line($"{res} = phi {dstTy.LlvmType} [ {hitVal}, %{hitBb} ], [ {missVal}, %{missBb} ]");
                StoreToPlace(ir, hdr, inst.Dst, res, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                return true;
            }
            default:
                return false;
        }
    }

    private bool TryEmitAtomicIntrinsic(
        LlvmIrBuilder ir,
        EilBodyHeader hdr,
        EilInstruction inst,
        string fnSimple,
        List<(string Value, LlvmTypeInfo Type)> args,
        SlotAnalysis slotInfo,
        Dictionary<uint, LlvmTypeInfo> slotType,
        Dictionary<uint, (string Value, LlvmTypeInfo Type)> ssaValues,
        Func<string> nextTemp)
    {
        static string MapOrder(string raw, bool isRmw = false) => raw switch
        {
            "0" => "monotonic",
            "1" => isRmw ? "acquire" : "acquire",
            "2" => isRmw ? "release" : "release",
            "3" => isRmw ? "acq_rel" : "acq_rel",
            _ => "seq_cst"
        };

        switch (fnSimple)
        {
            case "AtomicFence":
            {
                string ord = args.Count >= 1 ? MapOrder(args[0].Value) : "seq_cst";
                if (ord == "monotonic") ord = "acquire";
                ir.Line($"fence {ord}");
                return true;
            }
            case "AtomicFetchAdd" when args.Count >= 3:
            case "AtomicFetchSub" when args.Count >= 3:
            case "AtomicFetchAnd" when args.Count >= 3:
            case "AtomicFetchOr" when args.Count >= 3:
            case "AtomicFetchXor" when args.Count >= 3:
            case "AtomicExchange" when args.Count >= 3:
            {
                string op = fnSimple switch
                {
                    "AtomicFetchAdd" => "add",
                    "AtomicFetchSub" => "sub",
                    "AtomicFetchAnd" => "and",
                    "AtomicFetchOr" => "or",
                    "AtomicFetchXor" => "xor",
                    _ => "xchg"
                };
                var valTy = args[1].Type;
                string ord = MapOrder(args[2].Value, isRmw: true);
                string dst = nextTemp();
                ir.Line($"{dst} = atomicrmw {op} ptr {args[0].Value}, {valTy.LlvmType} {args[1].Value} {ord}, align {Math.Max(1, valTy.Align)}");
                StoreToPlace(ir, hdr, inst.Dst, dst, valTy, slotInfo, slotType, ssaValues, nextTemp);
                return true;
            }
            case "AtomicLoad" when args.Count >= 2:
            {
                var dstTy = slotType.TryGetValue(inst.Dst.VarIndex, out var st) ? st : layout.SizeIntType;
                string ord = MapOrder(args[1].Value);
                if (ord is "release" or "acq_rel") ord = "acquire";
                string dst = nextTemp();
                ir.Line($"{dst} = load atomic {dstTy.LlvmType}, ptr {args[0].Value} {ord}, align {Math.Max(1, dstTy.Align)}");
                StoreToPlace(ir, hdr, inst.Dst, dst, dstTy, slotInfo, slotType, ssaValues, nextTemp);
                return true;
            }
            case "AtomicStore" when args.Count >= 3:
            {
                var valTy = args[1].Type;
                string ord = MapOrder(args[2].Value);
                if (ord is "acquire" or "acq_rel") ord = "release";
                ir.Line($"store atomic {valTy.LlvmType} {args[1].Value}, ptr {args[0].Value} {ord}, align {Math.Max(1, valTy.Align)}");
                return true;
            }
            case "AtomicCompareExchange" when args.Count >= 5:
            {
                var valTy = args[2].Type;
                int align = Math.Max(1, valTy.Align);
                string succOrd = MapOrder(args[3].Value, isRmw: true);
                string failOrd = MapOrder(args[4].Value);
                if (failOrd is "release") failOrd = "monotonic";
                else if (failOrd is "acq_rel") failOrd = "acquire";
                string expVal = nextTemp();
                ir.Line($"{expVal} = load {valTy.LlvmType}, ptr {args[1].Value}, align {align}");
                string pair = nextTemp();
                ir.Line($"{pair} = cmpxchg ptr {args[0].Value}, {valTy.LlvmType} {expVal}, {valTy.LlvmType} {args[2].Value} {succOrd} {failOrd}, align {align}");
                string oldVal = nextTemp();
                ir.Line($"{oldVal} = extractvalue {{ {valTy.LlvmType}, i1 }} {pair}, 0");
                string ok = nextTemp();
                ir.Line($"{ok} = extractvalue {{ {valTy.LlvmType}, i1 }} {pair}, 1");
                ir.Line($"store {valTy.LlvmType} {oldVal}, ptr {args[1].Value}, align {align}");
                StoreToPlace(ir, hdr, inst.Dst, ok, new LlvmTypeInfo("i1", 1, 1), slotInfo, slotType, ssaValues, nextTemp);
                return true;
            }
            default:
                return false;
        }
    }
}

