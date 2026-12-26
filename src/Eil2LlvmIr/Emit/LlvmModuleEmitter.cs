using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using EishoCodec;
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
        HashSet<string>? activeDefines = null)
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

        var bodyIr = new LlvmIrBuilder();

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
                    string ret = sig.ReturnType.IsZst ? "void" : sig.ReturnType.LlvmType;
                    var ps = new List<string>(sig.ParamTypes.Length);
                    foreach (var p in sig.ParamTypes)
                    {
                        if (!p.IsZst) ps.Add(p.LlvmType);
                    }
                    if (sig.IsVarArgs) ps.Add("...");
                    string cc = MapCallingConv(sig.CallingConv);
                    string ccPart = string.IsNullOrEmpty(cc) ? string.Empty : cc + " ";
                    string decl = $"declare {ccPart}{ret} {LlvmIrBuilder.Global(sym)}({string.Join(", ", ps)})";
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
                    ? Array.ConvertAll(env.TypeArgs, t => EilMangleArg.Type(t.Module.GetString(t.Row.NameStr)))
                    : [];
                var spec = mono.Specialize(rfBody, new MonomorphRequest
                {
                    GenericFuncToken = rf.Token,
                    GenericFuncPath = [rf.Module.ModuleName, rf.Module.GetString(rf.Row.NameStr)],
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
                rf.Module, modLayout, intrinsics, ehMode, gcMode, diagnostics, InternString, neededDeclares, graph, EnqueueFunc, vtables, neededStaticGlobals, EnqueueSpec, env, activeDefines);
            fnEmitter.EmitFunction(bodyIr, rf.FuncRow, rfBody, emitName);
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

        if (strOrder.Count > 0)
        {
            foreach (var (name, bytes) in strOrder)
            {
                int arrLen = bytes.Length + 1;
                outIr.Line($"@{name} = private unnamed_addr constant [{arrLen} x i8] {LlvmIrBuilder.FormatCStringLiteral(bytes, appendNull: true)}, align 1");
            }
            outIr.BlankLine();
        }

        if (module.Meta.HasTable(TableId.GlobalDef))
        {
            var globals = module.Meta.GlobalDefs;
            for (int i = 0; i < globals.Length; i++)
            {
                var g = globals[i];
                string gName = LlvmIrBuilder.SanitizeId($"{module.ModuleName}.{module.GetString(g.NameStr)}");
                var gTy = layout.ResolveBlobType(g.TypeBlob);
                if (gTy.IsZst) continue;
                string init = gTy.IsPointerLike ? "null" : (gTy.IsFloat ? "0.0" : (gTy.LlvmType.StartsWith('i') ? "0" : "zeroinitializer"));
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
                var gTy = neededStaticGlobals[gKey];
                string init = gTy.IsPointerLike ? "null" : (gTy.IsFloat ? "0.0" : (gTy.LlvmType.StartsWith('i') ? "0" : "zeroinitializer"));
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

    internal static bool IsNonTargetPlatformFunc(LoadedModule mod, int funcRow, TargetSpec target)
    {
        var fd = mod.Meta.FuncDefs[funcRow];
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
