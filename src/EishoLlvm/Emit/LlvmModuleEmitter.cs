using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Intrinsics;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Emit;

/// <summary>
/// Emits a deterministic textual LLVM IR (<c>.ll</c>) module for a single loaded Eisho module.
/// </summary>
public sealed class LlvmModuleEmitter
{
    private static readonly HashSet<string> EishoAllocHookNames = new(StringComparer.Ordinal)
    {
        "__eisho_alloc",
        "__eisho_dealloc",
        "__eisho_realloc",
        "__eisho_alloc_zeroed"
    };

    /// <summary>Emits the complete LLVM IR text for <paramref name="module"/> using the specified target and lowering modes.</summary>
    public string Emit(
        LoadedModule module,
        TargetSpec target,
        SysMode sysMode,
        EhMode ehMode,
        GcMode gcMode,
        List<Eil2LlvmIrDiagnostic> diagnostics,
        ModuleGraph? graph = null,
        Dictionary<string, TimeSpan>? moduleTimings = null,
        HashSet<string>? activeDefines = null,
        bool isLibraryBuild = false,
        bool internalize = false,
        bool emitReflection = false,
        bool noReflection = false)
    {
        activeDefines ??= target.BuildDefaultDefines(sysMode);
        var layout = new TargetLayoutEngine(target, module, graph);
        var neededDeclares = new HashSet<string>(StringComparer.Ordinal);
        var neededStaticGlobals = new Dictionary<string, LlvmTypeInfo>(StringComparer.Ordinal);
        var intrinsics = new LlvmIntrinsicLowerer(target, sysMode, neededDeclares, diagnostics);

        var strOrder = new List<(string Name, byte[] Bytes)>();
        var strMap = new Dictionary<string, string>(StringComparer.Ordinal);
        string InternString(string value)
        {
            if (strMap.TryGetValue(value, out string? existing))
                return existing;
            string name = $".str.{strOrder.Count}";
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            strOrder.Add((name, utf8));
            strMap[value] = name;
            return name;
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

        var vtables = new LlvmVTableEmitter(target, graph, neededDeclares, EnqueueFunc);
        vtables.CollectAll(module);

        bool usesReflection = false;
        var warnedReflectStripped = new HashSet<string>(StringComparer.Ordinal);
        var warnedReflectEmit = new HashSet<string>(StringComparer.Ordinal);

        // Resolve [RegisterGlobalAllocator] and __eisho_* allocator hook overrides across the entire ModuleGraph.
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
                    if (!fds[i].Flags.HasFlag(VarFlags.Static))
                        continue;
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
                if (!EishoAllocHookNames.Contains(sym))
                    continue;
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

        var bodyIr = new LlvmIrBuilder();

        if (registeredAllocators.Count > 1)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"Multiple [RegisterGlobalAllocator] declarations found across module graph: {string.Join(", ", registeredAllocators.Select(a => a.DisplayName))}.",
                module.ModuleName));
        }
        else if (registeredAllocators.Count == 1 && strongHooks.Count > 0)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"Cannot combine [RegisterGlobalAllocator] ('{registeredAllocators[0].DisplayName}') with strong allocator hook definitions ({string.Join(", ", strongHooks.Keys)}).",
                module.ModuleName));
        }
        else if (registeredAllocators.Count == 1)
        {
            // Suppress all weak defaults and synthesize __eisho_* trampolines directly targeting the registered static instance.
            foreach (var wList in weakHooks.Values)
            {
                foreach (var w in wList)
                    skippedWeakHookKeys.Add($"{w.Module.ModuleName}:{w.FuncRow}");
            }
            foreach (string hookSym in EishoAllocHookNames)
                emittedFuncs.Add(hookSym);

            var reg = registeredAllocators[0];
            EmitRegisteredGlobalAllocatorHooks(
                bodyIr, module, graph, layout, reg.Mod, reg.Token, reg.TypeBlob, reg.GlobalName, reg.DisplayName,
                ehMode, isLibraryBuild, neededDeclares, neededStaticGlobals, EnqueueSpec, diagnostics);
        }
        else
        {
            foreach (string hookSym in EishoAllocHookNames)
            {
                strongHooks.TryGetValue(hookSym, out var strongList);
                weakHooks.TryGetValue(hookSym, out var weakList);
                if (strongList is { Count: > 1 })
                {
                    diagnostics.Add(new Eil2LlvmIrDiagnostic(
                        DiagnosticCodes.IrVerificationFailed,
                        DiagnosticSeverity.Error,
                        $"Multiple strong definitions of allocator hook '{hookSym}' found across module graph.",
                        module.ModuleName));
                    continue;
                }
                if (strongList is { Count: 1 })
                {
                    var chosen = strongList[0];
                    if (!isLibraryBuild)
                        selectedHookLinkageOverrides[(chosen.Module, chosen.FuncRow)] = "internal ";
                    EnqueueFunc(chosen);
                    if (weakList is not null)
                    {
                        foreach (var w in weakList)
                            skippedWeakHookKeys.Add($"{w.Module.ModuleName}:{w.FuncRow}");
                    }
                }
                else if (weakList is { Count: > 0 })
                {
                    var chosen = weakList[0];
                    // Whole-graph executable builds have no downstream linker override, so promote weak defaults
                    // to internal linkage so LLVM can inline them directly into callers.
                    if (!isLibraryBuild)
                        selectedHookLinkageOverrides[(chosen.Module, chosen.FuncRow)] = "internal ";
                    EnqueueFunc(chosen);
                    for (int wi = 1; wi < weakList.Count; wi++)
                        skippedWeakHookKeys.Add($"{weakList[wi].Module.ModuleName}:{weakList[wi].FuncRow}");
                }
            }
        }

        // Emit ExternImport declarations and enqueue concrete Root functions.
        if (module.Meta.HasTable(TableId.FuncDef))
        {
            var funcs = module.Meta.FuncDefs;
            for (int i = 0; i < funcs.Length; i++)
            {
                var fd = funcs[i];
                if (fd.Flags.HasFlag(FuncFlags.Extern))
                {
                    if (IsNonTargetPlatformFunc(module, i, target))
                        continue;
                    string sym = module.GetFullFuncLlvmName(i);
                    var sig = layout.ResolveFuncSignature(i);
                    var (sigRetAttrs, sigParamAttrs) = layout.ResolveFuncLlvmAttrs(i);
                    bool isVoidRet = sig.ReturnType.IsZst || sig.ReturnType.IsNever;
                    string ret = sig.ReturnType.IsZst ? "void" : sig.ReturnType.LlvmType;
                    var ps = new List<string>(sig.ParamTypes.Length);
                    for (int pi = 0; pi < sig.ParamTypes.Length; pi++)
                    {
                        var p = sig.ParamTypes[pi];
                        if (p.IsZst) continue;
                        string pAttr = pi < sigParamAttrs.Length ? sigParamAttrs[pi] : string.Empty;
                        ps.Add(string.IsNullOrEmpty(pAttr) ? p.LlvmType : $"{p.LlvmType} {pAttr}");
                    }
                    if (sig.IsVarArgs) ps.Add("...");
                    string cc = MapCallingConv(sig.CallingConv);
                    string ccPart = string.IsNullOrEmpty(cc) ? string.Empty : cc + " ";
                    var (allocRetAttrs, allocFnAttrs) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs(sym, ehMode, sig.ReturnType.IsPointerLike, ps.Count);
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
                    string decl = $"declare {ccPart}{retAttrsPrefix}{ret} {LlvmIrBuilder.Global(sym)}({string.Join(", ", ps)}){allocFnAttrs}";
                    if (sig.ReturnType.IsNever) decl += " noreturn";
                    neededDeclares.Add(decl);
                    continue;
                }

                // Skip open generic bodies and intrinsic declarations without bodies.
                if (fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
                    continue;
                if (!module.TryGetBody(i, out var body) || body is null)
                    continue;
                if (body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric))
                    continue;

                if (skippedWeakHookKeys.Contains($"{module.ModuleName}:{i}"))
                    continue;
                EnqueueFunc(new ResolvedFunc(module, i));
            }
        }

        // Enqueue every loaded dependency's ModuleInit (e.g., StdIO static Console initialization).
        if (graph is not null)
        {
            foreach (var dep in graph.Dependencies)
            {
                if (dep.FindModuleInitFunc() is { Table: TableId.FuncDef } depInit && depInit.Row < dep.Meta.FuncDefs.Length)
                    EnqueueFunc(new ResolvedFunc(dep, (int)depInit.Row));
            }
        }

        if (moduleTimings is not null)
        {
            if (graph is not null)
            {
                foreach (var dep in graph.Dependencies)
                    moduleTimings.TryAdd(dep.ModuleName, TimeSpan.Zero);
            }
            moduleTimings.TryAdd(module.ModuleName, TimeSpan.Zero);
        }

        // Drain the cross-module reachability worklist (specializing open-generic bodies via MonomorphizerEngine).
        var mono = new MonomorphizerEngine();
        while (worklist.Count > 0)
        {
            var (rf, env) = worklist.Dequeue();
            if (!rf.Module.TryGetBody(rf.FuncRow, out var rfBody) || rfBody is null)
                continue;

            long fnStart = moduleTimings is not null ? Stopwatch.GetTimestamp() : 0;
            string emitName = env is not null && !env.IsEmpty ? env.FormatMangled(rf.LlvmName) : rf.LlvmName;
            if (rfBody.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric) || rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
            {
                var monoArgs = env is not null && !env.IsEmpty
                    ? env.MangleArgs
                    : [];
                var spec = mono.Specialize(rfBody, new MonomorphRequest
                {
                    GenericFuncToken = rf.Token,
                    GenericFuncPath = [rf.LlvmName],
                    Args = monoArgs,
                    ArgsAreTriviallyCopy = true,
                    ArgsAreTriviallyDrop = true
                }, diagnostics);
                if (spec is null)
                {
                    if (moduleTimings is not null)
                        moduleTimings[rf.Module.ModuleName] = moduleTimings.GetValueOrDefault(rf.Module.ModuleName) + Stopwatch.GetElapsedTime(fnStart);
                    continue;
                }
                rfBody = spec.ConcreteBody;
            }

            var modLayout = ReferenceEquals(rf.Module, module)
                ? layout
                : new TargetLayoutEngine(target, rf.Module, graph);
            var fnEmitter = new LlvmFunctionEmitter(
                rf.Module, modLayout, intrinsics, ehMode, gcMode, diagnostics, InternString, neededDeclares, graph, EnqueueFunc, vtables, neededStaticGlobals, EnqueueSpec, env, activeDefines,
                onReflectionReferenced: () => usesReflection = true);
            if (noReflection && rf.Row.Flags.HasFlag(FuncFlags.ReflectsReadOnly) && warnedReflectStripped.Add(emitName))
            {
                diagnostics.Add(new Eil2LlvmIrDiagnostic(
                    DiagnosticCodes.ReflectionMetadataStripped,
                    DiagnosticSeverity.Warning,
                    $"Function '{rf.Module.GetString(rf.Row.NameStr)}' requires read-only reflection metadata, which is stripped by --no-reflection.",
                    emitName));
            }
            if (rf.Row.Flags.HasFlag(FuncFlags.ReflectsEmit) && warnedReflectEmit.Add(emitName))
            {
                diagnostics.Add(new Eil2LlvmIrDiagnostic(
                    DiagnosticCodes.ReflectionEmitUnavailable,
                    DiagnosticSeverity.Warning,
                    $"Function '{rf.Module.GetString(rf.Row.NameStr)}' uses runtime reflection emit, which is unavailable in AOT/freestanding builds.",
                    emitName));
            }
            selectedHookLinkageOverrides.TryGetValue((rf.Module, rf.FuncRow), out string? linkageOverride);
            if (internalize && linkageOverride is null &&
                rf.Row.SpecialKind != SpecialFunctionKind.ModuleInit &&
                !emitName.StartsWith("__eisho_init_", StringComparison.Ordinal) &&
                emitName != "main" &&
                string.IsNullOrEmpty(LlvmFunctionEmitter.ResolveLinkageLlvmPrefix(rf.Module, rf.Token)))
            {
                linkageOverride = "internal ";
            }
            fnEmitter.EmitFunction(bodyIr, rf.FuncRow, rfBody, emitName, linkageOverride);
            if (moduleTimings is not null)
                moduleTimings[rf.Module.ModuleName] = moduleTimings.GetValueOrDefault(rf.Module.ModuleName) + Stopwatch.GetElapsedTime(fnStart);
        }

        // Assemble final module IR in deterministic order: header -> strings -> globals -> declares -> bodies.
        var outIr = new LlvmIrBuilder();
        outIr.Comment($"Generated by eil2llvmir from module '{module.ModuleName}'");
        outIr.Line($"source_filename = \"{LlvmIrBuilder.SanitizeId(module.ModuleName)}.ll\"");
        outIr.Line($"target datalayout = \"{target.DataLayout}\"");
        outIr.Line($"target triple = \"{target.Triple}\"");
        outIr.BlankLine();

        vtables.Emit(outIr, emitRttiSideTables: true);

        // Emit self-contained reflection side-tables (auto-emit on reference unless --no-reflection).
        if (!noReflection && (usesReflection || emitReflection))
        {
            var emittedGlobalsSet = new HashSet<string>(neededStaticGlobals.Keys, StringComparer.Ordinal);
            if (module.Meta.HasTable(TableId.GlobalDef))
            {
                foreach (var g in module.Meta.GlobalDefs)
                    emittedGlobalsSet.Add(LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{module.GetString(g.NameStr)}"));
            }
            var reflEmitter = new LlvmReflectionEmitter(target, graph, vtables, InternString, emittedFuncs, emittedGlobalsSet);
            reflEmitter.Emit(outIr, module);
        }
        else if (noReflection && usesReflection)
        {
            var reflEmitter = new LlvmReflectionEmitter(target, graph, vtables, InternString, emittedFuncs, []);
            reflEmitter.EmitStrippedStubs(outIr);
        }

        if (strOrder.Count > 0)
        {
            foreach (var (name, bytes) in strOrder)
            {
                int arrLen = bytes.Length + 1;
                outIr.Line($"@{name} = private unnamed_addr constant [{arrLen} x i8] {LlvmIrBuilder.FormatCStringLiteral(bytes, appendNull: true)}, align 1");
            }
            outIr.BlankLine();
        }

        var emittedLlvmGlobalNames = new HashSet<string>(StringComparer.Ordinal);
        if (module.Meta.HasTable(TableId.GlobalDef))
        {
            var globals = module.Meta.GlobalDefs;
            for (int i = 0; i < globals.Length; i++)
            {
                var g = globals[i];
                string gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{module.GetString(g.NameStr)}");
                var gTy = layout.ResolveBlobType(g.TypeBlob);
                if (gTy.IsZst) continue;
                emittedLlvmGlobalNames.Add(gName);
                string init = gTy.IsPointerLike ? "null" : (gTy.IsFloat ? (gTy.LlvmType == "fp128" ? "0xL00000000000000000000000000000000" : "0.0") : (gTy.LlvmType.StartsWith('i') ? "0" : "zeroinitializer"));
                outIr.Line($"{LlvmIrBuilder.Global(gName)} = internal global {gTy.LlvmType} {init}");
            }
            if (globals.Length > 0)
                outIr.BlankLine();
        }

        if (neededStaticGlobals.Count > 0)
        {
            var gKeys = new List<string>(neededStaticGlobals.Keys);
            gKeys.Sort(StringComparer.Ordinal);
            foreach (string gKey in gKeys)
            {
                if (!emittedLlvmGlobalNames.Add(gKey))
                    continue;
                var gTy = neededStaticGlobals[gKey];
                string init = gTy.IsPointerLike ? "null" : (gTy.IsFloat ? (gTy.LlvmType == "fp128" ? "0xL00000000000000000000000000000000" : "0.0") : (gTy.LlvmType.StartsWith('i') ? "0" : "zeroinitializer"));
                outIr.Line($"{LlvmIrBuilder.Global(gKey)} = internal global {gTy.LlvmType} {init}");
            }
            outIr.BlankLine();
        }

        if (neededDeclares.Count > 0)
        {
            var sorted = LlvmIrBuilder.Sorted(neededDeclares, StringComparer.Ordinal.Compare);
            foreach (string decl in sorted)
            {
                bool isAlreadyDefined = false;
                foreach (string fn in emittedFuncs)
                {
                    if (decl.Contains($" {LlvmIrBuilder.Global(fn)}(", StringComparison.Ordinal))
                    {
                        isAlreadyDefined = true;
                        break;
                    }
                }
                if (!isAlreadyDefined)
                    outIr.Line(decl);
            }
            outIr.BlankLine();
        }

        outIr.Raw(bodyIr.ToString());
        return outIr.ToString();
    }

    private static void EmitRegisteredGlobalAllocatorHooks(
        LlvmIrBuilder bodyIr,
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
        HashSet<string> neededDeclares,
        Dictionary<string, LlvmTypeInfo> neededStaticGlobals,
        Action<ResolvedFunc, GenericEnv?> enqueueSpec,
        List<Eil2LlvmIrDiagnostic> diagnostics)
    {
        var regLayout = ReferenceEquals(regMod, rootModule) ? rootLayout : new TargetLayoutEngine(rootLayout.Target, regMod, graph);
        var allocTy = regLayout.ResolveBlobType(typeBlob);
        if (!allocTy.IsZst && (regTok.Table != TableId.GlobalDef || !ReferenceEquals(regMod, rootModule)))
            neededStaticGlobals.TryAdd(llvmGlobal, allocTy);

        // Decode concrete nominal type (and optional generic args) of the registered allocator.
        ResolvedType allocNominal = default;
        GenericEnv? allocEnv = null;
        bool decoded = false;
        if (graph is not null)
        {
            var blobBytes = regMod.Meta.Blobs.GetBlob(typeBlob);
            int pos = 0;
            if (GenericEnv.TryDecodeOne(regMod, graph, blobBytes, ref pos, parentEnv: null, out var rta) &&
                rta.TryGetBaseNominal(out allocNominal))
            {
                decoded = true;
                if (rta.Kind == ResolvedTypeArgKind.Generic && rta.Children.Length > 0)
                    allocEnv = new GenericEnv(rta.Children);
            }
        }
        else
        {
            var blobBytes = regMod.Meta.Blobs.GetBlob(typeBlob);
            if (blobBytes.Length > 0 && (TypeSigTag)blobBytes[0] == TypeSigTag.Nominal)
            {
                int pos = 1;
                var tok = new MetaToken(VarInt.ReadUInt32(blobBytes, ref pos));
                if (tok.Table == TableId.TypeDef && tok.Row < regMod.Meta.TypeDefs.Length)
                {
                    allocNominal = new ResolvedType(regMod, (int)tok.Row);
                    decoded = true;
                }
            }
        }

        if (!decoded ||
            !GenericEnv.TryFindConcreteMethod(allocNominal, "Allocate", graph, out var allocFn) ||
            !GenericEnv.TryFindConcreteMethod(allocNominal, "Deallocate", graph, out var deallocFn))
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.IrVerificationFailed,
                DiagnosticSeverity.Error,
                $"[RegisterGlobalAllocator] target '{displayName}' must be a concrete type implementing Allocator (Allocate and Deallocate).",
                regMod.ModuleName));
            return;
        }

        bool hasAllocZeroed = GenericEnv.TryFindConcreteMethod(allocNominal, "AllocateZeroed", graph, out var allocZeroedFn);
        bool hasRealloc = GenericEnv.TryFindConcreteMethod(allocNominal, "Reallocate", graph, out var reallocFn);

        string ResolveAndEnqueue(ResolvedFunc rf)
        {
            bool isOpen = rf.Row.Flags.HasFlag(FuncFlags.IsOpenGenericBody) ||
                          (rf.Module.TryGetBody(rf.FuncRow, out var b) && b is not null && b.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
            var effEnv = isOpen && allocEnv is not null && !allocEnv.IsEmpty ? allocEnv : null;
            enqueueSpec(rf, effEnv);
            return effEnv is not null ? effEnv.FormatMangled(rf.LlvmName) : rf.LlvmName;
        }

        string allocSym = LlvmIrBuilder.Global(ResolveAndEnqueue(allocFn));
        string deallocSym = LlvmIrBuilder.Global(ResolveAndEnqueue(deallocFn));
        string? allocZeroedSym = hasAllocZeroed ? LlvmIrBuilder.Global(ResolveAndEnqueue(allocZeroedFn)) : null;
        string? reallocSym = hasRealloc ? LlvmIrBuilder.Global(ResolveAndEnqueue(reallocFn)) : null;

        string gPtr = LlvmIrBuilder.Global(llvmGlobal);
        string thisArg = allocTy.IsZst ? string.Empty : $"ptr {gPtr}, ";
        string linkPrefix = isLibraryBuild ? string.Empty : "internal ";
        string szTy = rootLayout.Target.SizeIntType;

        // __eisho_alloc
        {
            var (retA, fnA) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs("__eisho_alloc", ehMode);
            bodyIr.Line($"define {linkPrefix}{retA}ptr @__eisho_alloc({szTy} %size, {szTy} %align) alwaysinline{fnA} {{");
            bodyIr.Label("entry");
            bodyIr.Indent();
            bodyIr.Line($"%p = call ptr {allocSym}({thisArg}{szTy} %size, {szTy} %align)");
            bodyIr.Line("ret ptr %p");
            bodyIr.Dedent();
            bodyIr.Line("}");
            bodyIr.BlankLine();
        }

        // __eisho_alloc_zeroed
        {
            var (retA, fnA) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs("__eisho_alloc_zeroed", ehMode);
            bodyIr.Line($"define {linkPrefix}{retA}ptr @__eisho_alloc_zeroed({szTy} %size, {szTy} %align) alwaysinline{fnA} {{");
            bodyIr.Label("entry");
            bodyIr.Indent();
            if (allocZeroedSym is not null)
            {
                bodyIr.Line($"%p = call ptr {allocZeroedSym}({thisArg}{szTy} %size, {szTy} %align)");
                bodyIr.Line("ret ptr %p");
            }
            else
            {
                neededDeclares.Add("declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)");
                bodyIr.Line($"%p = call ptr {allocSym}({thisArg}{szTy} %size, {szTy} %align)");
                bodyIr.Line("%ok = icmp ne ptr %p, null");
                bodyIr.Line("br i1 %ok, label %zero, label %done");
                bodyIr.Dedent();
                bodyIr.Label("zero");
                bodyIr.Indent();
                bodyIr.Line($"call void @llvm.memset.p0.i64(ptr %p, i8 0, i64 %size, i1 false)");
                bodyIr.Line("br label %done");
                bodyIr.Dedent();
                bodyIr.Label("done");
                bodyIr.Indent();
                bodyIr.Line("ret ptr %p");
            }
            bodyIr.Dedent();
            bodyIr.Line("}");
            bodyIr.BlankLine();
        }

        // __eisho_dealloc
        {
            var (retA, fnA) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs("__eisho_dealloc", ehMode);
            bodyIr.Line($"define {linkPrefix}{retA}void @__eisho_dealloc(ptr %p, {szTy} %size, {szTy} %align) alwaysinline{fnA} {{");
            bodyIr.Label("entry");
            bodyIr.Indent();
            bodyIr.Line($"call void {deallocSym}({thisArg}ptr %p, {szTy} %size, {szTy} %align)");
            bodyIr.Line("ret void");
            bodyIr.Dedent();
            bodyIr.Line("}");
            bodyIr.BlankLine();
        }

        // __eisho_realloc
        {
            var (retA, fnA) = LlvmFunctionEmitter.GetEishoAllocLlvmAttrs("__eisho_realloc", ehMode);
            bodyIr.Line($"define {linkPrefix}{retA}ptr @__eisho_realloc(ptr %p, {szTy} %oldSize, {szTy} %newSize, {szTy} %align) alwaysinline{fnA} {{");
            bodyIr.Label("entry");
            bodyIr.Indent();
            if (reallocSym is not null)
            {
                bodyIr.Line($"%next = call ptr {reallocSym}({thisArg}ptr %p, {szTy} %oldSize, {szTy} %newSize, {szTy} %align)");
                bodyIr.Line("ret ptr %next");
            }
            else
            {
                neededDeclares.Add("declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)");
                bodyIr.Line("%isNull = icmp eq ptr %p, null");
                bodyIr.Line("br i1 %isNull, label %allocOnly, label %checkZero");
                bodyIr.Dedent();
                bodyIr.Label("allocOnly");
                bodyIr.Indent();
                bodyIr.Line($"%p0 = call ptr {allocSym}({thisArg}{szTy} %newSize, {szTy} %align)");
                bodyIr.Line("ret ptr %p0");
                bodyIr.Dedent();
                bodyIr.Label("checkZero");
                bodyIr.Indent();
                bodyIr.Line($"%isZero = icmp eq {szTy} %newSize, 0");
                bodyIr.Line("br i1 %isZero, label %freeOnly, label %growOrShrink");
                bodyIr.Dedent();
                bodyIr.Label("freeOnly");
                bodyIr.Indent();
                bodyIr.Line($"call void {deallocSym}({thisArg}ptr %p, {szTy} %oldSize, {szTy} %align)");
                bodyIr.Line("ret ptr null");
                bodyIr.Dedent();
                bodyIr.Label("growOrShrink");
                bodyIr.Indent();
                bodyIr.Line($"%le = icmp ule {szTy} %newSize, %oldSize");
                bodyIr.Line("br i1 %le, label %keep, label %copyGrow");
                bodyIr.Dedent();
                bodyIr.Label("keep");
                bodyIr.Indent();
                bodyIr.Line("ret ptr %p");
                bodyIr.Dedent();
                bodyIr.Label("copyGrow");
                bodyIr.Indent();
                bodyIr.Line($"%next = call ptr {allocSym}({thisArg}{szTy} %newSize, {szTy} %align)");
                bodyIr.Line("%nextOk = icmp ne ptr %next, null");
                bodyIr.Line("br i1 %nextOk, label %doCopy, label %retNext");
                bodyIr.Dedent();
                bodyIr.Label("doCopy");
                bodyIr.Indent();
                bodyIr.Line("call void @llvm.memcpy.p0.p0.i64(ptr %next, ptr %p, i64 %oldSize, i1 false)");
                bodyIr.Line($"call void {deallocSym}({thisArg}ptr %p, {szTy} %oldSize, {szTy} %align)");
                bodyIr.Line("br label %retNext");
                bodyIr.Dedent();
                bodyIr.Label("retNext");
                bodyIr.Indent();
                bodyIr.Line("ret ptr %next");
            }
            bodyIr.Dedent();
            bodyIr.Line("}");
            bodyIr.BlankLine();
        }
    }

    internal static bool IsNonTargetPlatformFunc(LoadedModule mod, int funcRow, TargetSpec target)
    {
        var fd = mod.Meta.FuncDefs[funcRow];
        if (fd.Owner.Table == TableId.Namespace)
        {
            string fullNs = mod.GetNamespacePath(fd.Owner);
            if (fullNs.StartsWith("Std.System.Platform.", StringComparison.Ordinal))
            {
                string osName = fullNs["Std.System.Platform.".Length..];
                return target.IsNonTargetPlatformStruct("Std.System.Platform", osName);
            }
            if (fullNs.StartsWith("Std.Runtime.Platform.", StringComparison.Ordinal))
            {
                string osName = fullNs["Std.Runtime.Platform.".Length..];
                return target.IsNonTargetPlatformStruct("Std.Runtime.Platform", osName);
            }
            return false;
        }
        if (fd.Owner.Table != TableId.TypeDef || fd.Owner.Row >= mod.Meta.TypeDefs.Length)
            return false;
        var td = mod.Meta.TypeDefs[(int)fd.Owner.Row];
        string ns = mod.GetNamespacePath(td.Owner);
        string typeName = mod.GetString(td.NameStr);
        return target.IsNonTargetPlatformStruct(ns, typeName);
    }

    private static string MapCallingConv(CallingConventionKind cc) => cc switch
    {
        CallingConventionKind.StdCall => "x86_stdcallcc",
        CallingConventionKind.FastCall => "x86_fastcallcc",
        CallingConventionKind.SysV64 => "x86_64_sysvcc",
        CallingConventionKind.Win64 => "win64cc",
        CallingConventionKind.VectorCall => "x86_vectorcallcc",
        _ => string.Empty
    };
}
