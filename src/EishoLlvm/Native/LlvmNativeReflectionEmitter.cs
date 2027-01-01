using System;
using System.Collections.Generic;
using System.Text;
using EishoCodec;
using EishoCodec.Tables;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Direct <c>llvm-c</c> emitter for self-contained read-only reflection metadata side-tables
/// and binary-search lookup helper <c>@__eisho_rt_find_type_reflect</c> (zero textual LLVM IR).
/// </summary>
internal static class LlvmNativeReflectionEmitter
{
    private static string StripAt(string sym) => sym.StartsWith('@') ? sym[1..] : sym;

    public static void EmitStrippedStubs(LlvmNativeBuilder nb, LlvmReflectionEmitter refl)
    {
        var api = nb.Api;
        var ctx = nb.Context;
        var sizeTy = nb.Types.Resolve(refl.Target.SizeIntType);
        nb.DefineGlobalConst("__eisho_reflect_modules_len", sizeTy, api.ConstInt(sizeTy, 0), LlvmLinkage.Internal);
        var (fn, _) = nb.GetOrAddFunction("__eisho_rt_find_type_reflect", nb.PtrTy, [nb.I64Ty]);
        api.SetLinkage(fn, LlvmLinkage.Internal);
        api.PositionAtEnd(nb.Builder, api.AppendBasicBlock(ctx, fn, "entry"));
        api.BuildRet(nb.Builder, api.ConstNull(nb.PtrTy));
    }

    public static void DefineStructTypes(LlvmNativeBuilder nb, string sizeIntType)
    {
        var i8 = nb.I8Ty;
        var i32 = nb.I32Ty;
        var i64 = nb.I64Ty;
        var ptr = nb.PtrTy;
        var sizeTy = nb.Types.Resolve(sizeIntType);
        var sliceTy = nb.Api.StructType(nb.Context, [ptr, sizeTy]);

        if (!nb.Types.TryResolveCached("%__eisho_TypeInfo", out _))
            nb.DefineNamedStruct("__eisho_TypeInfo", [i64, i64, i64, ptr]);
        if (!nb.Types.TryResolveCached("%__eisho_FieldInfo", out _))
            nb.DefineNamedStruct("__eisho_FieldInfo", [sliceTy, sizeTy, i32, i64]);
        if (!nb.Types.TryResolveCached("%__eisho_ParamInfo", out _))
            nb.DefineNamedStruct("__eisho_ParamInfo", [sliceTy, i32, i64]);
        if (!nb.Types.TryResolveCached("%__eisho_FunctionInfo", out _))
            nb.DefineNamedStruct("__eisho_FunctionInfo", [sliceTy, i64, sliceTy, sizeTy, i64, i64]);
        if (!nb.Types.TryResolveCached("%__eisho_GlobalInfo", out _))
            nb.DefineNamedStruct("__eisho_GlobalInfo", [sliceTy, sliceTy, i32, i64, sizeTy]);
        if (!nb.Types.TryResolveCached("%__eisho_TypeReflect", out _))
            nb.DefineNamedStruct("__eisho_TypeReflect", [i64, ptr, sliceTy, sliceTy, sliceTy, i8, sliceTy, sliceTy]);
        if (!nb.Types.TryResolveCached("%__eisho_ModuleInfo", out _))
            nb.DefineNamedStruct("__eisho_ModuleInfo", [sliceTy, sliceTy, sliceTy, i32, sliceTy, sliceTy, sliceTy, i64, i64]);
    }

    public static void Emit(LlvmNativeBuilder nb, LlvmReflectionEmitter refl, LoadedModule rootModule, Func<string, LlvmValueRef> getOrAddStrGlobal)
    {
        var api = nb.Api;
        var ctx = nb.Context;
        var mod = nb.Module;
        var i8 = nb.I8Ty;
        var i32 = nb.I32Ty;
        var i64 = nb.I64Ty;
        var ptr = nb.PtrTy;
        var sizeTy = nb.Types.Resolve(refl.Target.SizeIntType);
        var sliceTy = api.StructType(ctx, [ptr, sizeTy]);

        LlvmValueRef MakeStrSlice(string value)
        {
            if (string.IsNullOrEmpty(value))
                return api.ConstStruct(ctx, [api.ConstNull(ptr), api.ConstInt(sizeTy, 0)]);
            string sym = refl.InternString(value);
            var strGlobal = getOrAddStrGlobal(sym);
            int byteLen = Encoding.UTF8.GetByteCount(value);
            return api.ConstStruct(ctx, [strGlobal, api.ConstInt(sizeTy, (ulong)byteLen)]);
        }

        LlvmValueRef EmitArrayAndSlice(string name, LlvmTypeRef elemTy, List<LlvmValueRef> items)
        {
            if (items.Count == 0)
                return api.ConstStruct(ctx, [api.ConstNull(ptr), api.ConstInt(sizeTy, 0)]);
            var arrTy = api.ArrayType(elemTy, (ulong)items.Count);
            var g = nb.DefineGlobalConst(StripAt(name), arrTy, api.ConstArray(elemTy, items.ToArray()), LlvmLinkage.Internal);
            return api.ConstStruct(ctx, [g, api.ConstInt(sizeTy, (ulong)items.Count)]);
        }

        DefineStructTypes(nb, refl.Target.SizeIntType);
        var tiStructTy = nb.Types.Resolve("%__eisho_TypeInfo");
        var fieldInfoTy = nb.Types.Resolve("%__eisho_FieldInfo");
        var paramInfoTy = nb.Types.Resolve("%__eisho_ParamInfo");
        var funcInfoTy = nb.Types.Resolve("%__eisho_FunctionInfo");
        var globalInfoTy = nb.Types.Resolve("%__eisho_GlobalInfo");
        var typeReflectTy = nb.Types.Resolve("%__eisho_TypeReflect");
        var moduleInfoTy = nb.Types.Resolve("%__eisho_ModuleInfo");

        LlvmValueRef ResolveFuncAddr(string llvmName)
        {
            if (!refl.EmittedFuncs.Contains(llvmName))
                return api.ConstInt(sizeTy, 0);
            var fn = api.GetNamedFunction(mod, llvmName);
            if (fn.IsNull)
                return api.ConstInt(sizeTy, 0);
            return api.ConstPtrToInt(fn, sizeTy);
        }

        LlvmValueRef EmitFuncInfo(LoadedModule m, int funcRow, FuncDefRow fd, uint paramEnd, string tag)
        {
            var paramConsts = new List<LlvmValueRef>();
            if (m.Meta.HasTable(TableId.ParamDef))
            {
                uint start = fd.FirstParam;
                uint end = Math.Min(paramEnd, (uint)m.Meta.ParamDefs.Length);
                for (uint p = start; p < end; p++)
                {
                    var pr = m.Meta.ParamDefs[(int)p];
                    ulong pTypeId = refl.ResolveBlobTypeId(m, pr.TypeBlob);
                    paramConsts.Add(api.ConstNamedStruct(paramInfoTy, [
                        MakeStrSlice(m.GetString(pr.NameStr)),
                        api.ConstInt(i32, (uint)pr.Flags),
                        api.ConstInt(i64, pTypeId)
                    ]));
                }
            }
            var paramsSlice = EmitArrayAndSlice($"__eisho_rp_{tag}", paramInfoTy, paramConsts);
            string fnName = m.GetString(fd.NameStr);
            string llvmName = m.GetFullFuncLlvmName(funcRow);
            var (retTypeId, sigId) = refl.ResolveFunctionSignatureIds(m, fd);
            return api.ConstNamedStruct(funcInfoTy, [
                MakeStrSlice(fnName),
                api.ConstInt(i64, (ulong)fd.Flags),
                paramsSlice,
                ResolveFuncAddr(llvmName),
                api.ConstInt(i64, retTypeId),
                api.ConstInt(i64, sigId)
            ]);
        }

        var allMods = refl.BuildOrderedModules(rootModule);
        var typeReflectEntries = new List<(ulong TypeId, LlvmValueRef Entry)>();
        var moduleEntries = new List<LlvmValueRef>(allMods.Count);

        foreach (var m in allMods)
        {
            string modSan = LlvmIrBuilder.SanitizeId(m.ModuleName);
            var modLayout = new TargetLayoutEngine(refl.Target, m, refl.Graph);
            var modTypeInfoConsts = new List<LlvmValueRef>();
            var modFreeFuncConsts = new List<LlvmValueRef>();
            var modGlobalConsts = new List<LlvmValueRef>();

            if (m.Meta.HasTable(TableId.TypeDef))
            {
                var tds = m.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
                for (int i = 0; i < m.Meta.TypeDefs.Length; i++)
                {
                    var td = tds[i];
                    if (td.TypeKind == TypeKind.Trait || td.Flags.HasFlag(TypeFlags.IsGenericDef))
                        continue;
                    if (!refl.VTables.TryGetTypeInfo(m, i, out var tiRec))
                        continue;

                    var dropPtr = tiRec.DropFnSymbol is null
                        ? api.ConstNull(ptr)
                        : (api.GetNamedFunction(mod, StripAt(tiRec.DropFnSymbol)) is { IsNull: false } dfn ? dfn : api.ConstNull(ptr));
                    modTypeInfoConsts.Add(api.ConstNamedStruct(tiStructTy, [
                        api.ConstInt(i64, tiRec.TypeId),
                        api.ConstInt(i64, (ulong)tiRec.Size),
                        api.ConstInt(i64, (ulong)tiRec.Align),
                        dropPtr
                    ]));

                    string shortName = m.GetString(td.NameStr);
                    string nsName = LlvmReflectionEmitter.ResolveNamespaceName(m, td.Owner);
                    string fullName = string.IsNullOrEmpty(nsName) ? shortName : $"{nsName}.{shortName}";
                    string typeTag = LlvmIrBuilder.SanitizeId($"{m.ModuleName}_{i}_{shortName}");

                    var fieldConsts = new List<LlvmValueRef>();
                    if (m.Meta.HasTable(TableId.FieldDef))
                    {
                        var fields = m.Meta.GetFieldsOfType(i);
                        int firstField = (int)td.FirstField;
                        int curOff = 0;
                        for (int fi = 0; fi < fields.Length; fi++)
                        {
                            var f = fields[fi];
                            int fieldRow = firstField + fi;
                            ulong offset = f.ByteOffset;
                            if (!f.Flags.HasFlag(VarFlags.Static))
                            {
                                var fieldTok = MetaToken.Make(TableId.FieldDef, (uint)fieldRow);
                                if (LlvmReflectionEmitter.TryFindFieldOffset(m, fieldTok, out uint precomputed))
                                {
                                    offset = precomputed;
                                }
                                else
                                {
                                    var fTy = modLayout.ResolveBlobType(f.TypeBlob);
                                    if (!fTy.IsZst)
                                    {
                                        int a = Math.Max(1, fTy.Align);
                                        curOff = (curOff + a - 1) / a * a;
                                        offset = (ulong)curOff;
                                        curOff += fTy.Size;
                                    }
                                }
                            }
                            ulong fTypeId = refl.ResolveBlobTypeId(m, f.TypeBlob);
                            fieldConsts.Add(api.ConstNamedStruct(fieldInfoTy, [
                                MakeStrSlice(m.GetString(f.NameStr)),
                                api.ConstInt(sizeTy, offset),
                                api.ConstInt(i32, (uint)f.Flags),
                                api.ConstInt(i64, fTypeId)
                            ]));
                        }
                    }
                    var fieldsSlice = EmitArrayAndSlice($"__eisho_rf_{typeTag}", fieldInfoTy, fieldConsts);

                    var methodConsts = new List<LlvmValueRef>();
                    if (m.Meta.HasTable(TableId.FuncDef))
                    {
                        var methods = m.Meta.GetMethodsOfType(i);
                        var funcs = m.Meta.GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
                        bool hasFuncSent = funcs.Length > m.Meta.FuncDefs.Length;
                        for (int mi = 0; mi < methods.Length; mi++)
                        {
                            int funcRow = (int)td.FirstMethod + mi;
                            var fd = methods[mi];
                            if (fd.Flags.HasFlag(FuncFlags.IsGenericDef) || fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
                                continue;
                            uint pEnd = hasFuncSent && funcRow + 1 < funcs.Length ? funcs[funcRow + 1].FirstParam : (uint)m.Meta.ParamDefs.Length;
                            methodConsts.Add(EmitFuncInfo(m, funcRow, fd, pEnd, $"{typeTag}_m_{mi}"));
                        }
                    }
                    var methodsSlice = EmitArrayAndSlice($"__eisho_rm_{typeTag}", funcInfoTy, methodConsts);

                    var tiPtrGlobal = nb.GetOrAddGlobal(StripAt(tiRec.Symbol), tiStructTy, LlvmLinkage.Internal);
                    typeReflectEntries.Add((tiRec.TypeId, api.ConstNamedStruct(typeReflectTy, [
                        api.ConstInt(i64, tiRec.TypeId),
                        tiPtrGlobal,
                        MakeStrSlice(shortName),
                        MakeStrSlice(fullName),
                        MakeStrSlice(nsName),
                        api.ConstInt(i8, (byte)td.TypeKind),
                        fieldsSlice,
                        methodsSlice
                    ])));
                }
            }

            if (m.Meta.HasTable(TableId.FuncDef))
            {
                var funcs = m.Meta.GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
                bool hasFuncSent = funcs.Length > m.Meta.FuncDefs.Length;
                for (int i = 0; i < m.Meta.FuncDefs.Length; i++)
                {
                    var fd = funcs[i];
                    if (fd.Owner.Table != TableId.Namespace)
                        continue;
                    if (fd.Flags.HasFlag(FuncFlags.IsGenericDef) || fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
                        continue;
                    uint pEnd = hasFuncSent ? funcs[i + 1].FirstParam : (uint)m.Meta.ParamDefs.Length;
                    string fnTag = LlvmIrBuilder.SanitizeId($"{modSan}_f_{i}");
                    modFreeFuncConsts.Add(EmitFuncInfo(m, i, fd, pEnd, fnTag));
                }
            }

            if (m.Meta.HasTable(TableId.GlobalDef))
            {
                var globals = m.Meta.GlobalDefs;
                for (int i = 0; i < globals.Length; i++)
                {
                    var g = globals[i];
                    string gName = m.GetString(g.NameStr);
                    string gNs = LlvmReflectionEmitter.ResolveNamespaceByRow(m, g.NamespaceRow);
                    string llvmGlobal = LlvmIrBuilder.SanitizeId($"{m.ModuleName}.{gName}");
                    var addrVal = api.ConstInt(sizeTy, 0);
                    if (refl.EmittedGlobals.Contains(llvmGlobal))
                    {
                        var gg = api.GetNamedGlobal(mod, llvmGlobal);
                        if (!gg.IsNull) addrVal = api.ConstPtrToInt(gg, sizeTy);
                    }
                    ulong gTypeId = refl.ResolveBlobTypeId(m, g.TypeBlob);
                    modGlobalConsts.Add(api.ConstNamedStruct(globalInfoTy, [
                        MakeStrSlice(gName),
                        MakeStrSlice(gNs),
                        api.ConstInt(i32, (uint)g.Flags),
                        api.ConstInt(i64, gTypeId),
                        addrVal
                    ]));
                }
            }

            var typesSlice = EmitArrayAndSlice($"__eisho_rmod_types_{modSan}", tiStructTy, modTypeInfoConsts);
            var funcsSlice = EmitArrayAndSlice($"__eisho_rmod_funcs_{modSan}", funcInfoTy, modFreeFuncConsts);
            var globalsSlice = EmitArrayAndSlice($"__eisho_rmod_globals_{modSan}", globalInfoTy, modGlobalConsts);

            string modVer = string.Empty;
            string modTriple = refl.Target.Triple;
            uint abiVer = 0;
            if (m.Meta.HasTable(TableId.ModuleDef) && m.Meta.ModuleDefs.Length > 0)
            {
                var md = m.Meta.ModuleDefs[0];
                modVer = m.GetString(md.ModuleVersionStr);
                string t = m.GetString(md.TargetTripleStr);
                if (!string.IsNullOrEmpty(t)) modTriple = t;
                abiVer = md.AbiVersion;
            }
            var (gidLo, gidHi) = m.GetGlobalId();
            moduleEntries.Add(api.ConstNamedStruct(moduleInfoTy, [
                MakeStrSlice(m.ModuleName),
                MakeStrSlice(modVer),
                MakeStrSlice(modTriple),
                api.ConstInt(i32, abiVer),
                typesSlice,
                funcsSlice,
                globalsSlice,
                api.ConstInt(i64, gidLo),
                api.ConstInt(i64, gidHi)
            ]));
        }

        typeReflectEntries.Sort(static (a, b) => a.TypeId.CompareTo(b.TypeId));
        var deduped = new List<LlvmValueRef>(typeReflectEntries.Count);
        for (int i = 0; i < typeReflectEntries.Count; i++)
        {
            if (i > 0 && typeReflectEntries[i].TypeId == typeReflectEntries[i - 1].TypeId)
                continue;
            deduped.Add(typeReflectEntries[i].Entry);
        }

        var typeMapLenG = nb.DefineGlobalConst("__eisho_reflect_type_map_len", sizeTy, api.ConstInt(sizeTy, (ulong)deduped.Count), LlvmLinkage.Internal);
        var typeMapArrTy = api.ArrayType(typeReflectTy, (ulong)deduped.Count);
        var typeMapInit = deduped.Count > 0 ? api.ConstArray(typeReflectTy, deduped.ToArray()) : api.ConstNull(typeMapArrTy);
        var typeMapG = nb.DefineGlobalConst("__eisho_reflect_type_map", typeMapArrTy, typeMapInit, LlvmLinkage.Internal);

        nb.DefineGlobalConst("__eisho_reflect_modules_len", sizeTy, api.ConstInt(sizeTy, (ulong)moduleEntries.Count), LlvmLinkage.Internal);
        var modArrTy = api.ArrayType(moduleInfoTy, (ulong)moduleEntries.Count);
        var modInit = moduleEntries.Count > 0 ? api.ConstArray(moduleInfoTy, moduleEntries.ToArray()) : api.ConstNull(modArrTy);
        var modArrG = nb.DefineGlobalConst("__eisho_reflect_modules", modArrTy, modInit, LlvmLinkage.Internal);

        if (moduleEntries.Count > 0)
        {
            nb.DefineGlobalConst("__eisho_module_info", ptr, modArrG, LlvmLinkage.External);
            nb.DefineGlobalConst("__eisho_module_shutdown", ptr, api.ConstNull(ptr), LlvmLinkage.External);
        }

        EmitFindTypeReflectHelper(nb, typeReflectTy, typeMapLenG, typeMapG, sizeTy, deduped.Count);
    }

    private static void EmitFindTypeReflectHelper(
        LlvmNativeBuilder nb,
        LlvmTypeRef typeReflectTy,
        LlvmValueRef lenGlobal,
        LlvmValueRef mapGlobal,
        LlvmTypeRef sizeTy,
        int count)
    {
        var api = nb.Api;
        var ctx = nb.Context;
        var b = nb.Builder;
        var i32 = nb.I32Ty;
        var i64 = nb.I64Ty;
        var ptr = nb.PtrTy;

        var (fn, _) = nb.GetOrAddFunction("__eisho_rt_find_type_reflect", ptr, [i64]);
        api.SetLinkage(fn, LlvmLinkage.Internal);
        if (count == 0)
        {
            api.PositionAtEnd(b, api.AppendBasicBlock(ctx, fn, "entry"));
            api.BuildRet(b, api.ConstNull(ptr));
            return;
        }

        var typeIdArg = api.GetParam(fn, 0);
        var bbEntry = api.AppendBasicBlock(ctx, fn, "entry");
        var bbLoop = api.AppendBasicBlock(ctx, fn, "loop");
        var bbCheck = api.AppendBasicBlock(ctx, fn, "check");
        var bbCmp = api.AppendBasicBlock(ctx, fn, "cmp");
        var bbRight = api.AppendBasicBlock(ctx, fn, "go_right");
        var bbLeft = api.AppendBasicBlock(ctx, fn, "go_left");
        var bbFound = api.AppendBasicBlock(ctx, fn, "found");
        var bbNotFound = api.AppendBasicBlock(ctx, fn, "not_found");

        var c0 = api.ConstInt(sizeTy, 0);
        var c1 = api.ConstInt(sizeTy, 1);
        var i32_0 = api.ConstInt(i32, 0);

        api.PositionAtEnd(b, bbEntry);
        var len = api.BuildLoad(b, sizeTy, lenGlobal, "len");
        api.SetAlignment(len, (uint)Math.Max(1, sizeTy == i64 ? 8 : 4));
        api.BuildBr(b, bbLoop);

        api.PositionAtEnd(b, bbLoop);
        var lo = api.BuildPhi(b, sizeTy, "lo");
        var hi = api.BuildPhi(b, sizeTy, "hi");
        var done = api.BuildICmp(b, LlvmIntPredicate.Uge, lo, hi, "done");
        api.BuildCondBr(b, done, bbNotFound, bbCheck);

        api.PositionAtEnd(b, bbCheck);
        var diff = api.BuildSub(b, hi, lo, "diff");
        var half = api.BuildLShr(b, diff, c1, "half");
        var mid = api.BuildAdd(b, lo, half, "mid");
        var ep = api.BuildInBoundsGEP(b, typeReflectTy, mapGlobal, [mid], "ep");
        var kp = api.BuildInBoundsGEP(b, typeReflectTy, ep, [i32_0, i32_0], "kp");
        var k = api.BuildLoad(b, i64, kp, "k");
        api.SetAlignment(k, 8);
        var hit = api.BuildICmp(b, LlvmIntPredicate.Eq, k, typeIdArg, "hit");
        api.BuildCondBr(b, hit, bbFound, bbCmp);

        api.PositionAtEnd(b, bbCmp);
        var lt = api.BuildICmp(b, LlvmIntPredicate.Ult, k, typeIdArg, "lt");
        api.BuildCondBr(b, lt, bbRight, bbLeft);

        api.PositionAtEnd(b, bbRight);
        var nextLo = api.BuildAdd(b, mid, c1, "next_lo");
        api.BuildBr(b, bbLoop);

        api.PositionAtEnd(b, bbLeft);
        api.BuildBr(b, bbLoop);

        api.AddIncoming(lo, [c0, nextLo, lo], [bbEntry, bbRight, bbLeft]);
        api.AddIncoming(hi, [len, hi, mid], [bbEntry, bbRight, bbLeft]);

        api.PositionAtEnd(b, bbFound);
        api.BuildRet(b, ep);

        api.PositionAtEnd(b, bbNotFound);
        api.BuildRet(b, api.ConstNull(ptr));
    }
}
