using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Direct <c>llvm-c</c> equivalent of <see cref="LlvmModuleEmitter"/>.
/// Builds the complete root module (vtables, RTTI, reflection, strings, globals, externs,
/// allocator hooks, and all reachable/specialized function bodies) directly in memory
/// via <see cref="LlvmCApi"/> with zero textual LLVM IR serialization.
/// </summary>
internal static class LlvmNativeModuleEmitter
{
    private static readonly HashSet<string> EishoAllocHookNames = new(StringComparer.Ordinal)
    {
        "__eisho_alloc",
        "__eisho_dealloc",
        "__eisho_realloc",
        "__eisho_alloc_zeroed"
    };

    public static LlvmModuleRef Build(
        LlvmCApi api,
        LlvmContextRef ctx,
        LoadedModule module,
        TargetSpec target,
        SysMode sysMode,
        EhMode ehMode,
        GcMode gcMode,
        List<Eil2LlvmIrDiagnostic> diagnostics,
        ModuleGraph? graph = null,
        HashSet<string>? activeDefines = null,
        bool isLibraryBuild = false,
        bool internalize = false,
        bool emitReflection = false,
        bool noReflection = false)
    {
        activeDefines ??= target.BuildDefaultDefines(sysMode);
        using var nb = new LlvmNativeBuilder(api, ctx, module.ModuleName, target, ownsContext: false);
        var layout = new TargetLayoutEngine(target, module, graph);
        var neededStaticGlobals = new Dictionary<string, LlvmTypeInfo>(StringComparer.Ordinal);
        var intrinsics = new LlvmNativeIntrinsicLowerer(target, sysMode, diagnostics);

        var strOrder = new List<(string Name, byte[] Bytes)>();
        var strMap = new Dictionary<string, string>(StringComparer.Ordinal);
        string InternString(string value)
        {
            if (strMap.TryGetValue(value, out string? existing))
                return existing;
            string name = $".str.{strOrder.Count}";
            strOrder.Add((name, Encoding.UTF8.GetBytes(value)));
            strMap[value] = name;
            return name;
        }

        LlvmValueRef GetOrAddStrGlobal(string name)
        {
            var existing = api.GetNamedGlobal(nb.Module, name);
            if (!existing.IsNull) return existing;
            foreach (var (sName, bytes) in strOrder)
            {
                if (sName == name)
                    return nb.DefineStringConstant(sName, bytes, appendNull: true);
            }
            return api.ConstNull(nb.PtrTy);
        }

        var worklist = new Queue<(ResolvedFunc Func, GenericEnv? Env)>();
        var emittedFuncs = new HashSet<string>(StringComparer.Ordinal);
        void EnqueueFunc(ResolvedFunc rf) => EnqueueSpec(rf, null);
        void EnqueueSpec(ResolvedFunc rf, GenericEnv? env)
        {
            string key = env is not null && !env.IsEmpty ? env.FormatMangled(rf.LlvmName) : rf.LlvmName;
            if (emittedFuncs.Add(key))
                worklist.Enqueue((rf, env));
        }

        var dummyDeclares = new HashSet<string>(StringComparer.Ordinal);
        var vtables = new LlvmVTableEmitter(target, graph, dummyDeclares, EnqueueFunc);
        vtables.CollectAll(module);

        bool usesReflection = false;
        var skippedWeakHookKeys = new HashSet<string>(StringComparer.Ordinal);
        var selectedHookLinkageOverrides = new Dictionary<(LoadedModule, int), string>();
        var allMods = graph is not null ? graph.AllModules : (IReadOnlyList<LoadedModule>)[module];
        var strongHooks = new Dictionary<string, List<ResolvedFunc>>(StringComparer.Ordinal);
        var weakHooks = new Dictionary<string, List<ResolvedFunc>>(StringComparer.Ordinal);
        var registeredAllocators = new List<(LoadedModule Mod, MetaToken Token, uint TypeBlob, string GlobalName, string DisplayName)>();

        foreach (var mod in allMods)
        {
            if (mod.Meta.HasTable(TableId.GlobalDef))
            {
                var gds = mod.Meta.GlobalDefs;
                for (int i = 0; i < gds.Length; i++)
                {
                    var gTok = MetaToken.Make(TableId.GlobalDef, (uint)i);
                    if (!LlvmFunctionEmitter.HasCustomAttribute(mod, gTok, "RegisterGlobalAllocator"))
                        continue;
                    string gNameStr = mod.GetString(gds[i].NameStr);
                    string llvmGlobal = LlvmIrBuilder.SanitizeId($"{mod.ModuleName}.{gNameStr}");
                    registeredAllocators.Add((mod, gTok, gds[i].TypeBlob, llvmGlobal, $"{mod.ModuleName}.{gNameStr}"));
                }
            }
            if (mod.Meta.HasTable(TableId.FieldDef))
            {
                var fds = mod.Meta.FieldDefs;
                for (int i = 0; i < fds.Length; i++)
                {
                    if (!fds[i].Flags.HasFlag(VarFlags.Static)) continue;
                    var fTok = MetaToken.Make(TableId.FieldDef, (uint)i);
                    if (!LlvmFunctionEmitter.HasCustomAttribute(mod, fTok, "RegisterGlobalAllocator"))
                        continue;
                    string fNameStr = mod.GetString(fds[i].NameStr);
                    string llvmGlobal = LlvmIrBuilder.SanitizeId($"{mod.ModuleName}.__sf_{i}_{fNameStr}");
                    registeredAllocators.Add((mod, fTok, fds[i].TypeBlob, llvmGlobal, $"{mod.ModuleName}.{fNameStr}"));
                }
            }
            if (!mod.Meta.HasTable(TableId.FuncDef)) continue;
            var fnDefs = mod.Meta.FuncDefs;
            for (int i = 0; i < fnDefs.Length; i++)
            {
                var fd = fnDefs[i];
                if (fd.Flags.HasFlag(FuncFlags.Extern) || !mod.TryGetBody(i, out var hb) || hb is null)
                    continue;
                string sym = mod.GetFullFuncLlvmName(i);
                if (!EishoAllocHookNames.Contains(sym)) continue;
                bool isWeak = LlvmFunctionEmitter.IsWeakLinkage(mod, MetaToken.Make(TableId.FuncDef, (uint)i));
                var map = isWeak ? weakHooks : strongHooks;
                if (!map.TryGetValue(sym, out var list))
                {
                    list = [];
                    map[sym] = list;
                }
                list.Add(new ResolvedFunc(mod, i));
            }
        }

        if (registeredAllocators.Count == 1 && strongHooks.Count == 0)
        {
            foreach (var wList in weakHooks.Values)
            {
                foreach (var w in wList)
                    skippedWeakHookKeys.Add($"{w.Module.ModuleName}:{w.FuncRow}");
            }
            foreach (string hookSym in EishoAllocHookNames)
                emittedFuncs.Add(hookSym);

            var reg = registeredAllocators[0];
            EmitRegisteredGlobalAllocatorHooks(
                nb, module, graph, layout, reg.Mod, reg.Token, reg.TypeBlob, reg.GlobalName, reg.DisplayName,
                ehMode, isLibraryBuild, neededStaticGlobals, EnqueueSpec, diagnostics);
        }
        else if (registeredAllocators.Count == 0)
        {
            foreach (string hookSym in EishoAllocHookNames)
            {
                strongHooks.TryGetValue(hookSym, out var strongList);
                weakHooks.TryGetValue(hookSym, out var weakList);
                if (strongList is { Count: 1 })
                {
                    var chosen = strongList[0];
                    if (!isLibraryBuild)
                        selectedHookLinkageOverrides[(chosen.Module, chosen.FuncRow)] = "internal ";
                    EnqueueFunc(chosen);
                    if (weakList is not null)
                        foreach (var w in weakList)
                            skippedWeakHookKeys.Add($"{w.Module.ModuleName}:{w.FuncRow}");
                }
                else if (weakList is { Count: > 0 })
                {
                    var chosen = weakList[0];
                    if (!isLibraryBuild)
                        selectedHookLinkageOverrides[(chosen.Module, chosen.FuncRow)] = "internal ";
                    EnqueueFunc(chosen);
                    for (int wi = 1; wi < weakList.Count; wi++)
                        skippedWeakHookKeys.Add($"{weakList[wi].Module.ModuleName}:{weakList[wi].FuncRow}");
                }
            }
        }

        // Pre-declare root extern functions and enqueue concrete root functions.
        if (module.Meta.HasTable(TableId.FuncDef))
        {
            var funcs = module.Meta.FuncDefs;
            for (int i = 0; i < funcs.Length; i++)
            {
                var fd = funcs[i];
                if (fd.Flags.HasFlag(FuncFlags.Extern))
                {
                    if (LlvmModuleEmitter.IsNonTargetPlatformFunc(module, i, target))
                        continue;
                    var sig = layout.ResolveFuncSignature(i);
                    var (sigRetAttrs, sigParamAttrs) = layout.ResolveFuncLlvmAttrs(i);
                    bool isVoidRet = sig.ReturnType.IsZst || sig.ReturnType.IsNever;
                    var retTy = sig.ReturnType.IsZst ? nb.VoidTy : nb.Types.Resolve(sig.ReturnType.LlvmType);
                    var pTypes = new List<LlvmTypeRef>(sig.ParamTypes.Length);
                    var pAttrs = new List<string>(sig.ParamTypes.Length);
                    for (int pi = 0; pi < sig.ParamTypes.Length; pi++)
                    {
                        if (sig.ParamTypes[pi].IsZst) continue;
                        pTypes.Add(nb.Types.Resolve(sig.ParamTypes[pi].LlvmType));
                        pAttrs.Add(pi < sigParamAttrs.Length ? sigParamAttrs[pi] : string.Empty);
                    }
                    string sym = module.GetFullFuncLlvmName(i);
                    var (fn, _) = nb.GetOrAddFunction(sym, retTy, pTypes.ToArray(), sig.IsVarArgs, LlvmNativeTypeResolver.MapCallingConv(sig.CallingConv));
                    if (!isVoidRet && !string.IsNullOrEmpty(sigRetAttrs))
                        nb.AttachAttrString(fn, 0, sigRetAttrs);
                    for (int pi = 0; pi < pAttrs.Count; pi++)
                    {
                        if (!string.IsNullOrEmpty(pAttrs[pi]))
                            nb.AttachAttrString(fn, (uint)(pi + 1), pAttrs[pi]);
                    }
                    var (allocRet, allocFn) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs(sym, ehMode, sig.ReturnType.IsPointerLike, pTypes.Count);
                    if (!isVoidRet && !string.IsNullOrEmpty(allocRet)) nb.AttachAttrString(fn, 0, allocRet);
                    if (!string.IsNullOrEmpty(allocFn)) nb.AttachAttrString(fn, uint.MaxValue, allocFn);
                    if (sig.ReturnType.IsNever) nb.AttachAttrString(fn, uint.MaxValue, "noreturn");
                    continue;
                }

                if (fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody)) continue;
                if (!module.TryGetBody(i, out var body) || body is null) continue;
                if (body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric)) continue;
                if (skippedWeakHookKeys.Contains($"{module.ModuleName}:{i}")) continue;
                EnqueueFunc(new ResolvedFunc(module, i));
            }
        }

        if (graph is not null)
        {
            foreach (var dep in graph.Dependencies)
            {
                if (dep.FindModuleInitFunc() is { Table: TableId.FuncDef } depInit && depInit.Row < dep.Meta.FuncDefs.Length)
                    EnqueueFunc(new ResolvedFunc(dep, (int)depInit.Row));
            }
        }

        // Define root globals before lowering bodies so references have exact LLVM types.
        var emittedGlobals = new HashSet<string>(StringComparer.Ordinal);
        if (module.Meta.HasTable(TableId.GlobalDef))
        {
            var globals = module.Meta.GlobalDefs;
            for (int i = 0; i < globals.Length; i++)
            {
                var g = globals[i];
                string gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{module.GetString(g.NameStr)}");
                var gTy = layout.ResolveBlobType(g.TypeBlob);
                if (gTy.IsZst) continue;
                emittedGlobals.Add(gName);
                var llvmTy = nb.Types.Resolve(gTy.LlvmType);
                nb.DefineGlobalVar(gName, llvmTy, api.ConstNull(llvmTy), LlvmLinkage.Internal);
            }
        }

        // Pre-emit vtables & TypeInfos so bodies referencing @__eisho_ti_* / @__eisho_vt_* resolve cleanly.
        // Forward-declare vtable/TypeInfo globals & reflection struct layouts before lowering bodies.
        LlvmNativeVTableEmitter.DeclareGlobals(nb, vtables);
        LlvmNativeReflectionEmitter.DefineStructTypes(nb, target.SizeIntType);

        // Drain the reachability + monomorphization worklist directly into llvm-c.
        var mono = new MonomorphizerEngine();
        while (worklist.Count > 0)
        {
            var (rf, env) = worklist.Dequeue();
            if (!rf.Module.TryGetBody(rf.FuncRow, out var rfBody) || rfBody is null)
                continue;

            string emitName = env is not null && !env.IsEmpty ? env.FormatMangled(rf.LlvmName) : rf.LlvmName;
            if (rfBody.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric) || rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
            {
                var spec = mono.Specialize(rfBody, new MonomorphRequest
                {
                    GenericFuncToken = rf.Token,
                    GenericFuncPath = [rf.LlvmName],
                    Args = env is not null && !env.IsEmpty ? env.MangleArgs : [],
                    ArgsAreTriviallyCopy = true,
                    ArgsAreTriviallyDrop = true
                }, diagnostics);
                if (spec is null) continue;
                rfBody = spec.ConcreteBody;
            }

            var modLayout = ReferenceEquals(rf.Module, module) ? layout : new TargetLayoutEngine(target, rf.Module, graph);
            selectedHookLinkageOverrides.TryGetValue((rf.Module, rf.FuncRow), out string? linkageOverride);
            if (internalize && linkageOverride is null &&
                rf.Row.SpecialKind != SpecialFunctionKind.ModuleInit &&
                !emitName.StartsWith("__eisho_init_", StringComparison.Ordinal) &&
                emitName != "main" &&
                string.IsNullOrEmpty(LlvmFunctionEmitter.ResolveLinkageLlvmPrefix(rf.Module, rf.Token)))
            {
                linkageOverride = "internal ";
            }

            var fnEmitter = new LlvmNativeFunctionEmitter(
                rf.Module, modLayout, intrinsics, ehMode, gcMode, diagnostics,
                InternString, GetOrAddStrGlobal, emittedFuncs, graph, EnqueueFunc, vtables,
                neededStaticGlobals, EnqueueSpec, env, activeDefines,
                onReflectionReferenced: () => usesReflection = true);
            fnEmitter.EmitFunction(nb, rf.FuncRow, rfBody, emitName, linkageOverride);
        }

        // Define any lazily discovered static globals.
        foreach (var (gKey, gTy) in neededStaticGlobals)
        {
            if (!emittedGlobals.Add(gKey) || gTy.IsZst) continue;
            var llvmTy = nb.Types.Resolve(gTy.LlvmType);
            nb.DefineGlobalVar(gKey, llvmTy, api.ConstNull(llvmTy), LlvmLinkage.Internal);
        }

        // Define all interned string constants.
        foreach (var (sName, bytes) in strOrder)
        {
            if (api.GetNamedGlobal(nb.Module, sName).IsNull)
                nb.DefineStringConstant(sName, bytes, appendNull: true);
        }

        // Now that all reachable functions are declared with real signatures, populate TypeInfo/VTable/RTTI constants.
        LlvmNativeVTableEmitter.Emit(nb, vtables, emitRttiSideTables: true);

        // Emit self-contained reflection side-tables (auto-emit on reference unless --no-reflection).
        if (!noReflection && (usesReflection || emitReflection))
        {
            var reflEmitter = new LlvmReflectionEmitter(target, graph, vtables, InternString, emittedFuncs, emittedGlobals);
            LlvmNativeReflectionEmitter.Emit(nb, reflEmitter, module, GetOrAddStrGlobal);
            // Ensure any strings interned by reflection metadata are materialized.
            foreach (var (sName, bytes) in strOrder)
            {
                if (api.GetNamedGlobal(nb.Module, sName).IsNull)
                    nb.DefineStringConstant(sName, bytes, appendNull: true);
            }
        }
        else if (noReflection && usesReflection)
        {
            var reflEmitter = new LlvmReflectionEmitter(target, graph, vtables, InternString, emittedFuncs, []);
            LlvmNativeReflectionEmitter.EmitStrippedStubs(nb, reflEmitter);
        }

        return nb.DetachModule();
    }

    private static void EmitRegisteredGlobalAllocatorHooks(
        LlvmNativeBuilder nb,
        LoadedModule rootModule,
        ModuleGraph? graph,
        TargetLayoutEngine rootLayout,
        LoadedModule regMod,
        MetaToken regTok,
        uint typeBlob,
        string llvmGlobal,
        string displayName,
        EhMode ehMode,
        bool isLibraryBuild,
        Dictionary<string, LlvmTypeInfo> neededStaticGlobals,
        Action<ResolvedFunc, GenericEnv?> enqueueSpec,
        List<Eil2LlvmIrDiagnostic> diagnostics)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var ctx = nb.Context;
        var regLayout = ReferenceEquals(regMod, rootModule) ? rootLayout : new TargetLayoutEngine(rootLayout.Target, regMod, graph);
        var allocTy = regLayout.ResolveBlobType(typeBlob);
        if (!allocTy.IsZst && (regTok.Table != TableId.GlobalDef || !ReferenceEquals(regMod, rootModule)))
            neededStaticGlobals.TryAdd(llvmGlobal, allocTy);

        ResolvedType allocNominal = default;
        GenericEnv? allocEnv = null;
        bool decoded = false;
        var blobBytes = regMod.Meta.Blobs.GetBlob(typeBlob);
        if (graph is not null)
        {
            int pos = 0;
            if (GenericEnv.TryDecodeOne(regMod, graph, blobBytes, ref pos, parentEnv: null, out var rta) &&
                rta.TryGetBaseNominal(out allocNominal))
            {
                decoded = true;
                if (rta.Kind == ResolvedTypeArgKind.Generic && rta.Children.Length > 0)
                    allocEnv = new GenericEnv(rta.Children);
            }
        }
        if (!decoded ||
            !GenericEnv.TryFindConcreteMethod(allocNominal, "Allocate", graph, out var allocFn) ||
            !GenericEnv.TryFindConcreteMethod(allocNominal, "Deallocate", graph, out var deallocFn))
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed, DiagnosticSeverity.Error,
                $"[RegisterGlobalAllocator] target '{displayName}' must implement Allocator.", regMod.ModuleName));
            return;
        }

        string ResolveAndEnqueue(ResolvedFunc rf)
        {
            bool isOpen = rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                          (rf.Module.TryGetBody(rf.FuncRow, out var bd) && bd is not null && bd.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
            var effEnv = isOpen && allocEnv is not null && !allocEnv.IsEmpty ? allocEnv : null;
            enqueueSpec(rf, effEnv);
            return effEnv is not null ? effEnv.FormatMangled(rf.LlvmName) : rf.LlvmName;
        }

        var szTy = nb.Types.Resolve(rootLayout.Target.SizeIntType);
        var ptr = nb.PtrTy;
        var gPtr = allocTy.IsZst ? default : nb.GetOrAddGlobal(llvmGlobal, nb.Types.Resolve(allocTy.LlvmType), LlvmLinkage.Internal);
        var linkage = isLibraryBuild ? LlvmLinkage.External : LlvmLinkage.Internal;
        var alwaysInline = api.CreateEnumAttr(ctx, "alwaysinline");

        LlvmTypeRef[] CallParams(params LlvmTypeRef[] rest)
        {
            if (allocTy.IsZst) return rest;
            var arr = new LlvmTypeRef[rest.Length + 1];
            arr[0] = ptr;
            rest.CopyTo(arr, 1);
            return arr;
        }

        LlvmValueRef[] CallArgs(params LlvmValueRef[] rest)
        {
            if (allocTy.IsZst) return rest;
            var arr = new LlvmValueRef[rest.Length + 1];
            arr[0] = gPtr;
            rest.CopyTo(arr, 1);
            return arr;
        }

        var (allocTargetFn, allocTargetTy) = nb.GetOrAddFunction(ResolveAndEnqueue(allocFn), ptr, CallParams(szTy, szTy));
        var (deallocTargetFn, deallocTargetTy) = nb.GetOrAddFunction(ResolveAndEnqueue(deallocFn), nb.VoidTy, CallParams(ptr, szTy, szTy));

        void ApplyHookAttrs(LlvmValueRef fn, string sym, bool returnsPtr, int pCount)
        {
            api.SetLinkage(fn, linkage);
            api.AddAttrAtIndex(fn, uint.MaxValue, alwaysInline);
            var (retA, fnA) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs(sym, ehMode, returnsPtr, pCount);
            if (!string.IsNullOrEmpty(retA)) nb.AttachAttrString(fn, 0, retA);
            if (!string.IsNullOrEmpty(fnA)) nb.AttachAttrString(fn, uint.MaxValue, fnA);
        }

        // __eisho_alloc
        {
            var (fn, _) = nb.GetOrAddFunction("__eisho_alloc", ptr, [szTy, szTy]);
            ApplyHookAttrs(fn, "__eisho_alloc", true, 2);
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            api.BuildRet(b, api.BuildCall(b, allocTargetTy, allocTargetFn, CallArgs(api.GetParam(fn, 0), api.GetParam(fn, 1))));
        }

        // __eisho_alloc_zeroed
        {
            var (fn, _) = nb.GetOrAddFunction("__eisho_alloc_zeroed", ptr, [szTy, szTy]);
            ApplyHookAttrs(fn, "__eisho_alloc_zeroed", true, 2);
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            if (GenericEnv.TryFindConcreteMethod(allocNominal, "AllocateZeroed", graph, out var azFn))
            {
                var (tFn, tTy) = nb.GetOrAddFunction(ResolveAndEnqueue(azFn), ptr, CallParams(szTy, szTy));
                api.BuildRet(b, api.BuildCall(b, tTy, tFn, CallArgs(api.GetParam(fn, 0), api.GetParam(fn, 1))));
            }
            else
            {
                var (memsetFn, memsetTy) = nb.GetOrAddFunction("llvm.memset.p0.i64", nb.VoidTy, [ptr, nb.I8Ty, nb.I64Ty, nb.I1Ty]);
                var p = api.BuildCall(b, allocTargetTy, allocTargetFn, CallArgs(api.GetParam(fn, 0), api.GetParam(fn, 1)));
                var ok = api.BuildICmp(b, LlvmIntPredicate.Ne, p, api.ConstNull(ptr));
                var bbZero = api.AppendBasicBlock(ctx, fn, "zero");
                var bbDone = api.AppendBasicBlock(ctx, fn, "done");
                api.BuildCondBr(b, ok, bbZero, bbDone);
                api.PositionAtEnd(b, bbZero);
                api.BuildCall(b, memsetTy, memsetFn, [p, api.ConstInt(nb.I8Ty, 0), api.GetParam(fn, 0), api.ConstInt(nb.I1Ty, 0)]);
                api.BuildBr(b, bbDone);
                api.PositionAtEnd(b, bbDone);
                api.BuildRet(b, p);
            }
        }

        // __eisho_dealloc
        {
            var (fn, _) = nb.GetOrAddFunction("__eisho_dealloc", nb.VoidTy, [ptr, szTy, szTy]);
            ApplyHookAttrs(fn, "__eisho_dealloc", false, 3);
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            api.BuildCall(b, deallocTargetTy, deallocTargetFn, CallArgs(api.GetParam(fn, 0), api.GetParam(fn, 1), api.GetParam(fn, 2)));
            api.BuildRetVoid(b);
        }

        // __eisho_realloc
        {
            var (fn, _) = nb.GetOrAddFunction("__eisho_realloc", ptr, [ptr, szTy, szTy, szTy]);
            ApplyHookAttrs(fn, "__eisho_realloc", true, 4);
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            if (GenericEnv.TryFindConcreteMethod(allocNominal, "Reallocate", graph, out var rFn))
            {
                var (tFn, tTy) = nb.GetOrAddFunction(ResolveAndEnqueue(rFn), ptr, CallParams(ptr, szTy, szTy, szTy));
                api.BuildRet(b, api.BuildCall(b, tTy, tFn, CallArgs(api.GetParam(fn, 0), api.GetParam(fn, 1), api.GetParam(fn, 2), api.GetParam(fn, 3))));
            }
            else
            {
                var (memcpyFn, memcpyTy) = nb.GetOrAddFunction("llvm.memcpy.p0.p0.i64", nb.VoidTy, [ptr, ptr, nb.I64Ty, nb.I1Ty]);
                var pArg = api.GetParam(fn, 0);
                var oldSz = api.GetParam(fn, 1);
                var newSz = api.GetParam(fn, 2);
                var alignArg = api.GetParam(fn, 3);
                var bbAllocOnly = api.AppendBasicBlock(ctx, fn, "allocOnly");
                var bbCheckZero = api.AppendBasicBlock(ctx, fn, "checkZero");
                var bbFreeOnly = api.AppendBasicBlock(ctx, fn, "freeOnly");
                var bbGrowOrShrink = api.AppendBasicBlock(ctx, fn, "growOrShrink");
                var bbKeep = api.AppendBasicBlock(ctx, fn, "keep");
                var bbCopyGrow = api.AppendBasicBlock(ctx, fn, "copyGrow");
                var bbDoCopy = api.AppendBasicBlock(ctx, fn, "doCopy");
                var bbRetNext = api.AppendBasicBlock(ctx, fn, "retNext");

                api.BuildCondBr(b, api.BuildICmp(b, LlvmIntPredicate.Eq, pArg, api.ConstNull(ptr)), bbAllocOnly, bbCheckZero);
                api.PositionAtEnd(b, bbAllocOnly);
                api.BuildRet(b, api.BuildCall(b, allocTargetTy, allocTargetFn, CallArgs(newSz, alignArg)));

                api.PositionAtEnd(b, bbCheckZero);
                api.BuildCondBr(b, api.BuildICmp(b, LlvmIntPredicate.Eq, newSz, api.ConstInt(szTy, 0)), bbFreeOnly, bbGrowOrShrink);

                api.PositionAtEnd(b, bbFreeOnly);
                api.BuildCall(b, deallocTargetTy, deallocTargetFn, CallArgs(pArg, oldSz, alignArg));
                api.BuildRet(b, api.ConstNull(ptr));

                api.PositionAtEnd(b, bbGrowOrShrink);
                api.BuildCondBr(b, api.BuildICmp(b, LlvmIntPredicate.Ule, newSz, oldSz), bbKeep, bbCopyGrow);

                api.PositionAtEnd(b, bbKeep);
                api.BuildRet(b, pArg);

                api.PositionAtEnd(b, bbCopyGrow);
                var next = api.BuildCall(b, allocTargetTy, allocTargetFn, CallArgs(newSz, alignArg));
                api.BuildCondBr(b, api.BuildICmp(b, LlvmIntPredicate.Ne, next, api.ConstNull(ptr)), bbDoCopy, bbRetNext);

                api.PositionAtEnd(b, bbDoCopy);
                api.BuildCall(b, memcpyTy, memcpyFn, [next, pArg, oldSz, api.ConstInt(nb.I1Ty, 0)]);
                api.BuildCall(b, deallocTargetTy, deallocTargetFn, CallArgs(pArg, oldSz, alignArg));
                api.BuildBr(b, bbRetNext);

                api.PositionAtEnd(b, bbRetNext);
                api.BuildRet(b, next);
            }
        }
    }
}

