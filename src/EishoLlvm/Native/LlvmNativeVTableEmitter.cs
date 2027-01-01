using System;
using System.Collections.Generic;
using Eil2LlvmIr.Emit;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Direct <c>llvm-c</c> emitter for 32-byte <c>%__eisho_TypeInfo</c> records, trait &amp; class vtables,
/// sorted RTTI side-tables, and binary-search lookup helpers (zero textual LLVM IR).
/// </summary>
internal static class LlvmNativeVTableEmitter
{
    private static string StripAt(string sym) => sym.StartsWith('@') ? sym[1..] : sym;

    public static void DeclareGlobals(LlvmNativeBuilder nb, LlvmVTableEmitter vtables)
    {
        if (!vtables.HasAnyMetadata)
            return;

        var tiStructTy = nb.Types.TryResolveCached("%__eisho_TypeInfo", out var existingTi)
            ? existingTi
            : nb.DefineNamedStruct("__eisho_TypeInfo", [nb.I64Ty, nb.I64Ty, nb.I64Ty, nb.PtrTy]);

        foreach (var ti in vtables.TypeInfoRecords)
            nb.GetOrAddGlobal(StripAt(ti.Symbol), tiStructTy, LlvmLinkage.Internal);

        foreach (string sk in vtables.SyntheticTypeInfos.Keys)
            nb.GetOrAddGlobal(StripAt(sk), tiStructTy, LlvmLinkage.Internal);

        foreach (var vt in vtables.VTableRecords)
        {
            int slotCount = vt.MethodSymbols.Count;
            var fieldTys = new LlvmTypeRef[LlvmVTableEmitter.VTableHeaderSlots + slotCount];
            fieldTys[0] = nb.PtrTy;
            fieldTys[1] = nb.PtrTy;
            fieldTys[2] = nb.I64Ty;
            for (int s = 0; s < slotCount; s++)
                fieldTys[LlvmVTableEmitter.VTableHeaderSlots + s] = nb.PtrTy;
            var vtTy = nb.Api.StructType(nb.Context, fieldTys);
            nb.GetOrAddGlobal(StripAt(vt.Symbol), vtTy, LlvmLinkage.Internal);
        }
    }

    public static void Emit(LlvmNativeBuilder nb, LlvmVTableEmitter vtables, bool emitRttiSideTables = true)
    {
        if (!vtables.HasAnyMetadata)
            return;

        var api = nb.Api;
        var ctx = nb.Context;
        var mod = nb.Module;
        var i64 = nb.I64Ty;
        var ptr = nb.PtrTy;

        var tiStructTy = nb.Types.TryResolveCached("%__eisho_TypeInfo", out var existingTi)
            ? existingTi
            : nb.DefineNamedStruct("__eisho_TypeInfo", [i64, i64, i64, ptr]);

        // Declare/define all TypeInfo constants in deterministic order.
        var sortedTis = new List<LlvmVTableEmitter.TypeInfoRecord>(vtables.TypeInfoRecords);
        sortedTis.Sort(static (a, b) => string.CompareOrdinal(a.Symbol, b.Symbol));

        LlvmValueRef ResolveFuncPtr(string? fnSym)
        {
            if (fnSym is null)
                return api.ConstNull(ptr);
            string name = StripAt(fnSym);
            var existing = api.GetNamedFunction(mod, name);
            if (!existing.IsNull) return existing;
            var stubTy = api.FunctionType(nb.VoidTy, []);
            return api.AddFunction(mod, name, stubTy);
        }

        foreach (var ti in sortedTis)
        {
            var init = api.ConstNamedStruct(tiStructTy, [
                api.ConstInt(i64, ti.TypeId),
                api.ConstInt(i64, (ulong)ti.Size),
                api.ConstInt(i64, (ulong)ti.Align),
                ResolveFuncPtr(ti.DropFnSymbol)
            ]);
            nb.DefineGlobalConst(StripAt(ti.Symbol), tiStructTy, init, LlvmLinkage.Internal);
        }

        if (vtables.SyntheticTypeInfos.Count > 0)
        {
            var synKeys = new List<string>(vtables.SyntheticTypeInfos.Keys);
            synKeys.Sort(StringComparer.Ordinal);
            foreach (string sk in synKeys)
            {
                var (sid, ssize, salign) = vtables.SyntheticTypeInfos[sk];
                var init = api.ConstNamedStruct(tiStructTy, [
                    api.ConstInt(i64, sid),
                    api.ConstInt(i64, (ulong)ssize),
                    api.ConstInt(i64, (ulong)salign),
                    api.ConstNull(ptr)
                ]);
                nb.DefineGlobalConst(StripAt(sk), tiStructTy, init, LlvmLinkage.Internal);
            }
        }

        // Emit vtables in deterministic order.
        var sortedVts = new List<LlvmVTableEmitter.VTableRecord>(vtables.VTableRecords);
        sortedVts.Sort(static (a, b) => string.CompareOrdinal(a.Symbol, b.Symbol));
        foreach (var vt in sortedVts)
        {
            int slotCount = vt.MethodSymbols.Count;
            var fieldTys = new LlvmTypeRef[LlvmVTableEmitter.VTableHeaderSlots + slotCount];
            var fieldVals = new LlvmValueRef[LlvmVTableEmitter.VTableHeaderSlots + slotCount];
            fieldTys[0] = ptr;
            fieldTys[1] = ptr;
            fieldTys[2] = i64;
            fieldVals[0] = nb.GetOrAddGlobal(StripAt(vt.TypeInfoSymbol), tiStructTy, LlvmLinkage.Internal);
            fieldVals[1] = ResolveFuncPtr(vt.DropFnSymbol);
            fieldVals[2] = api.ConstInt(i64, unchecked((ulong)vt.DataOffset));
            for (int s = 0; s < slotCount; s++)
            {
                fieldTys[LlvmVTableEmitter.VTableHeaderSlots + s] = ptr;
                fieldVals[LlvmVTableEmitter.VTableHeaderSlots + s] = ResolveFuncPtr(vt.MethodSymbols[s]);
            }
            var vtTy = api.StructType(ctx, fieldTys);
            var vtInit = api.ConstStruct(ctx, fieldVals);
            nb.DefineGlobalConst(StripAt(vt.Symbol), vtTy, vtInit, LlvmLinkage.Internal);
        }

        if (!emitRttiSideTables)
            return;

        // Inverted sorted trait map: (type_id, trait_id) -> vtable*
        if (vtables.TraitVTableMap.Count > 0)
        {
            var entries = new List<((ulong TypeId, ulong TraitId) Key, LlvmVTableEmitter.VTableRecord Vt)>(vtables.TraitVTableMap.Count);
            foreach (var kv in vtables.TraitVTableMap)
                entries.Add((kv.Key, kv.Value));
            entries.Sort(static (a, b) =>
            {
                int cmp = a.Key.TypeId.CompareTo(b.Key.TypeId);
                return cmp != 0 ? cmp : a.Key.TraitId.CompareTo(b.Key.TraitId);
            });

            var entryTy = api.StructType(ctx, [i64, i64, ptr]);
            var elemVals = new LlvmValueRef[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var ((tid, trid), vt) = entries[i];
                var vtGlobal = api.GetNamedGlobal(mod, StripAt(vt.Symbol));
                elemVals[i] = api.ConstStruct(ctx, [api.ConstInt(i64, tid), api.ConstInt(i64, trid), vtGlobal]);
            }
            var arrTy = api.ArrayType(entryTy, (ulong)entries.Count);
            var lenGlobal = nb.DefineGlobalConst("__eisho_trait_map_len", i64, api.ConstInt(i64, (ulong)entries.Count), LlvmLinkage.Internal);
            var mapGlobal = nb.DefineGlobalConst("__eisho_trait_map", arrTy, api.ConstArray(entryTy, elemVals), LlvmLinkage.Internal);
            EmitPairBinarySearchHelper(nb, "__eisho_rt_find_trait", entryTy, lenGlobal, mapGlobal, ptr, api.ConstNull(ptr));
        }

        // Inverted sorted base map: (derived_type_id, base_type_id) -> byte_offset
        if (vtables.BaseOffsetMap.Count > 0)
        {
            var entries = new List<((ulong TypeId, ulong BaseId) Key, long Offset)>(vtables.BaseOffsetMap.Count);
            foreach (var kv in vtables.BaseOffsetMap)
                entries.Add((kv.Key, kv.Value));
            entries.Sort(static (a, b) =>
            {
                int cmp = a.Key.TypeId.CompareTo(b.Key.TypeId);
                return cmp != 0 ? cmp : a.Key.BaseId.CompareTo(b.Key.BaseId);
            });

            var entryTy = api.StructType(ctx, [i64, i64, i64]);
            var elemVals = new LlvmValueRef[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var ((did, bid), off) = entries[i];
                elemVals[i] = api.ConstStruct(ctx, [api.ConstInt(i64, did), api.ConstInt(i64, bid), api.ConstInt(i64, unchecked((ulong)off))]);
            }
            var arrTy = api.ArrayType(entryTy, (ulong)entries.Count);
            var lenGlobal = nb.DefineGlobalConst("__eisho_base_map_len", i64, api.ConstInt(i64, (ulong)entries.Count), LlvmLinkage.Internal);
            var mapGlobal = nb.DefineGlobalConst("__eisho_base_map", arrTy, api.ConstArray(entryTy, elemVals), LlvmLinkage.Internal);
            EmitPairBinarySearchHelper(nb, "__eisho_rt_base_offset", entryTy, lenGlobal, mapGlobal, i64, api.ConstInt(i64, unchecked((ulong)-1L), signExtend: true));
        }
    }

    private static void EmitPairBinarySearchHelper(
        LlvmNativeBuilder nb,
        string fnName,
        LlvmTypeRef entryTy,
        LlvmValueRef lenGlobal,
        LlvmValueRef mapGlobal,
        LlvmTypeRef retTy,
        LlvmValueRef notFoundVal)
    {
        var api = nb.Api;
        var ctx = nb.Context;
        var b = nb.Builder;
        var i32 = nb.I32Ty;
        var i64 = nb.I64Ty;

        var (fn, _) = nb.GetOrAddFunction(fnName, retTy, [i64, i64]);
        api.SetLinkage(fn, LlvmLinkage.Internal);
        var key0Arg = api.GetParam(fn, 0);
        var key1Arg = api.GetParam(fn, 1);

        var bbEntry = api.AppendBasicBlock(ctx, fn, "entry");
        var bbLoop = api.AppendBasicBlock(ctx, fn, "loop");
        var bbCheck = api.AppendBasicBlock(ctx, fn, "check");
        var bbCmp = api.AppendBasicBlock(ctx, fn, "cmp");
        var bbRight = api.AppendBasicBlock(ctx, fn, "go_right");
        var bbLeft = api.AppendBasicBlock(ctx, fn, "go_left");
        var bbFound = api.AppendBasicBlock(ctx, fn, "found");
        var bbNotFound = api.AppendBasicBlock(ctx, fn, "not_found");

        var c0 = api.ConstInt(i64, 0);
        var c1 = api.ConstInt(i64, 1);
        var i32_0 = api.ConstInt(i32, 0);
        var i32_1 = api.ConstInt(i32, 1);
        var i32_2 = api.ConstInt(i32, 2);

        api.PositionAtEnd(b, bbEntry);
        var len = api.BuildLoad(b, i64, lenGlobal, "len");
        api.SetAlignment(len, 8);
        api.BuildBr(b, bbLoop);

        api.PositionAtEnd(b, bbLoop);
        var lo = api.BuildPhi(b, i64, "lo");
        var hi = api.BuildPhi(b, i64, "hi");
        var done = api.BuildICmp(b, LlvmIntPredicate.Uge, lo, hi, "done");
        api.BuildCondBr(b, done, bbNotFound, bbCheck);

        api.PositionAtEnd(b, bbCheck);
        var diff = api.BuildSub(b, hi, lo, "diff");
        var half = api.BuildLShr(b, diff, c1, "half");
        var mid = api.BuildAdd(b, lo, half, "mid");
        var ep = api.BuildInBoundsGEP(b, entryTy, mapGlobal, [mid], "ep");
        var k0p = api.BuildInBoundsGEP(b, entryTy, ep, [c0, i32_0], "k0p");
        var k0 = api.BuildLoad(b, i64, k0p, "k0");
        api.SetAlignment(k0, 8);
        var k1p = api.BuildInBoundsGEP(b, entryTy, ep, [c0, i32_1], "k1p");
        var k1 = api.BuildLoad(b, i64, k1p, "k1");
        api.SetAlignment(k1, 8);
        var eq0 = api.BuildICmp(b, LlvmIntPredicate.Eq, k0, key0Arg, "eq0");
        var eq1 = api.BuildICmp(b, LlvmIntPredicate.Eq, k1, key1Arg, "eq1");
        var hit = api.BuildAnd(b, eq0, eq1, "hit");
        api.BuildCondBr(b, hit, bbFound, bbCmp);

        api.PositionAtEnd(b, bbCmp);
        var lt0 = api.BuildICmp(b, LlvmIntPredicate.Ult, k0, key0Arg, "lt0");
        var lt1 = api.BuildICmp(b, LlvmIntPredicate.Ult, k1, key1Arg, "lt1");
        var eq0Lt1 = api.BuildAnd(b, eq0, lt1, "eq0_lt1");
        var goR = api.BuildOr(b, lt0, eq0Lt1, "go_r");
        api.BuildCondBr(b, goR, bbRight, bbLeft);

        api.PositionAtEnd(b, bbRight);
        var nextLo = api.BuildAdd(b, mid, c1, "next_lo");
        api.BuildBr(b, bbLoop);

        api.PositionAtEnd(b, bbLeft);
        api.BuildBr(b, bbLoop);

        api.AddIncoming(lo, [c0, nextLo, lo], [bbEntry, bbRight, bbLeft]);
        api.AddIncoming(hi, [len, hi, mid], [bbEntry, bbRight, bbLeft]);

        api.PositionAtEnd(b, bbFound);
        var vp = api.BuildInBoundsGEP(b, entryTy, ep, [c0, i32_2], "vp");
        var v = api.BuildLoad(b, retTy, vp, "v");
        api.SetAlignment(v, 8);
        api.BuildRet(b, v);

        api.PositionAtEnd(b, bbNotFound);
        api.BuildRet(b, notFoundVal);
    }
}

