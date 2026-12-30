using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Emit;

/// <summary>
/// Emits 32-byte <c>%__eisho_TypeInfo</c> records, trait &amp; class vtables
/// (<c>{ type_info, drop_fn, data_offset, slot[0..] }</c>), and inverted sorted RTTI side-tables
/// (<c>@__eisho_trait_map</c> and <c>@__eisho_base_map</c>) plus pure LLVM IR binary-search helpers.
/// </summary>
public sealed class LlvmVTableEmitter
{
    public const int VTableHeaderSlots = 3; // type_info (0), drop_fn (1), data_offset (2)
    public const int DataOffsetByteOffset = 16; // offsetof(data_offset) on 64-bit

    private readonly TargetSpec target;
    private readonly ModuleGraph? graph;
    private readonly Action<ResolvedFunc>? onFuncReferenced;
    private readonly HashSet<string> neededDeclares;

    private readonly Dictionary<(LoadedModule Mod, int TypeRow), TypeInfoRecord> typeInfos = new();
    private readonly Dictionary<string, (ulong TypeId, int Size, int Align)> syntheticTypeInfos = new(StringComparer.Ordinal);
    private readonly Dictionary<(ulong TypeId, ulong TraitId), VTableRecord> traitVTables = new();
    private readonly Dictionary<(ulong TypeId, ulong BaseId), long> baseOffsets = new();
    private readonly Dictionary<(LoadedModule Mod, int TypeRow), string> classVTableSymbols = new();
    private readonly Dictionary<string, VTableRecord> emittedVTables = new(StringComparer.Ordinal);
    private readonly HashSet<string> registeredFuncSymbols = new(StringComparer.Ordinal);

    internal IReadOnlyCollection<TypeInfoRecord> TypeInfoRecords => typeInfos.Values;
    internal IReadOnlyDictionary<string, (ulong TypeId, int Size, int Align)> SyntheticTypeInfos => syntheticTypeInfos;
    internal IReadOnlyCollection<VTableRecord> VTableRecords => emittedVTables.Values;
    internal IReadOnlyDictionary<(ulong TypeId, ulong TraitId), VTableRecord> TraitVTableMap => traitVTables;
    internal IReadOnlyDictionary<(ulong TypeId, ulong BaseId), long> BaseOffsetMap => baseOffsets;

    /// <summary>Metadata record describing an emitted <c>%__eisho_TypeInfo</c> descriptor.</summary>
    public sealed record TypeInfoRecord(
        LoadedModule Module,
        int TypeRow,
        ulong TypeId,
        string Symbol,
        int Size,
        int Align,
        string? DropFnSymbol);

    /// <summary>Metadata record describing an emitted vtable (<c>[type_info, drop_fn, data_offset, slots...]</c>).</summary>
    public sealed record VTableRecord(
        string Symbol,
        string TypeInfoSymbol,
        string? DropFnSymbol,
        long DataOffset,
        ulong TypeId,
        ulong TraitId,
        IReadOnlyList<string?> MethodSymbols);

    public LlvmVTableEmitter(
        TargetSpec target,
        ModuleGraph? graph,
        HashSet<string> neededDeclares,
        Action<ResolvedFunc>? onFuncReferenced = null)
    {
        this.target = target;
        this.graph = graph;
        this.neededDeclares = neededDeclares;
        this.onFuncReferenced = onFuncReferenced;
    }

    /// <summary>Computes the stable 64-bit RTTI type identifier hash over the canonical <see cref="EilMangler"/> path of a <c>TypeDef</c> row.</summary>
    public static ulong ComputeTypeId(LoadedModule mod, int typeRow)
    {
        return EilMangler.ComputeInstHash(FormatTypeMangle(mod, typeRow));
    }

    /// <summary>Computes or resolves the 64-bit RTTI type identifier for <paramref name="typeTok"/>.</summary>
    public ulong GetTypeId(LoadedModule mod, MetaToken typeTok)
    {
        if (TryResolveTypeDef(mod, typeTok, out var rt))
            return ComputeTypeId(rt.Module, rt.TypeRow);
        string name = mod.GetTypeName(typeTok);
        return EilMangler.ComputeInstHash(EilMangler.Mangle(BuildModuleSegments(mod, name)));
    }

    /// <summary>Computes a stable 64-bit type identifier for any lossless concrete <see cref="ResolvedTypeArg"/>.</summary>
    public ulong GetTypeArgId(ResolvedTypeArg arg)
    {
        switch (arg.Kind)
        {
            case ResolvedTypeArgKind.Nominal:
                return GetTypeId(arg.NominalType.Module, arg.NominalType.Token);
            case ResolvedTypeArgKind.Generic:
            {
                if (arg.NominalType.Module.GetTypeName(arg.NominalType.Token) is "Function" or "Std::Function" && arg.Children.Length >= 1)
                {
                    ulong retId = GetTypeArgId(arg.Children[0]);
                    ulong[] pIds = new ulong[arg.Children.Length - 1];
                    for (int i = 0; i < pIds.Length; i++)
                        pIds[i] = GetTypeArgId(arg.Children[i + 1]);
                    return LlvmReflectionEmitter.ComputeFunctionSignatureId(CallingConventionKind.Default, retId, pIds);
                }
                ulong baseId = GetTypeId(arg.NominalType.Module, arg.NominalType.Token);
                ulong[] childIds = new ulong[arg.Children.Length];
                for (int i = 0; i < childIds.Length; i++)
                    childIds[i] = GetTypeArgId(arg.Children[i]);
                return LlvmReflectionEmitter.ComputeStructuralTypeId((byte)arg.Kind, arg.IsMutable ? 1u : 0u, baseId, childIds);
            }
            case ResolvedTypeArgKind.Function:
            {
                ulong retId = arg.Element is not null ? GetTypeArgId(arg.Element) : 0;
                ulong[] pIds = new ulong[arg.Children.Length];
                for (int i = 0; i < pIds.Length; i++)
                    pIds[i] = GetTypeArgId(arg.Children[i]);
                return LlvmReflectionEmitter.ComputeFunctionSignatureId(arg.CallingConvention, retId, pIds);
            }
            case ResolvedTypeArgKind.Pointer:
            case ResolvedTypeArgKind.Reference:
            case ResolvedTypeArgKind.ManagedReference:
            case ResolvedTypeArgKind.Slice:
            case ResolvedTypeArgKind.Optional:
            {
                ulong elemId = arg.Element is not null ? GetTypeArgId(arg.Element) : 0;
                return LlvmReflectionEmitter.ComputeStructuralTypeId((byte)arg.Kind, arg.IsMutable ? 1u : 0u, elemId, []);
            }
            case ResolvedTypeArgKind.Array:
            {
                ulong elemId = arg.Element is not null ? GetTypeArgId(arg.Element) : 0;
                return LlvmReflectionEmitter.ComputeStructuralTypeId((byte)arg.Kind, arg.ArrayLength, elemId, []);
            }
            case ResolvedTypeArgKind.Tuple:
            case ResolvedTypeArgKind.Union:
            case ResolvedTypeArgKind.Dyn:
            {
                ulong[] childIds = new ulong[arg.Children.Length];
                for (int i = 0; i < childIds.Length; i++)
                    childIds[i] = GetTypeArgId(arg.Children[i]);
                return LlvmReflectionEmitter.ComputeStructuralTypeId((byte)arg.Kind, arg.IsExplicit ? 1u : 0u, 0, childIds);
            }
            default:
                return 0;
        }
    }

    /// <summary>Registers (and returns the LLVM symbol for) a synthetic <c>%__eisho_TypeInfo</c> for non-nominal types such as function pointers.</summary>
    public string GetOrCreateSyntheticTypeInfo(ResolvedTypeArg arg)
    {
        ulong id = GetTypeArgId(arg);
        string sym = $"@__eisho_ti_syn_{id:x16}";
        if (!syntheticTypeInfos.ContainsKey(sym))
        {
            int size = arg.Kind is ResolvedTypeArgKind.Function or ResolvedTypeArgKind.Pointer or ResolvedTypeArgKind.Reference or ResolvedTypeArgKind.ManagedReference
                ? target.PointerBytes
                : 0;
            int align = size > 0 ? target.PointerBytes : 1;
            syntheticTypeInfos[sym] = (id, size, align);
        }
        return sym;
    }

    /// <summary>Returns the collision-free LLVM global symbol name for a type's <c>TypeInfo</c> descriptor.</summary>
    public string GetTypeInfoSymbol(LoadedModule mod, MetaToken typeTok)
    {
        if (TryResolveTypeDef(mod, typeTok, out var rt))
            return GetOrCreateTypeInfo(rt.Module, rt.TypeRow).Symbol;
        return "@__eisho_ti_" + EilMangler.Mangle(BuildModuleSegments(mod, mod.GetTypeName(typeTok)));
    }

    /// <summary>Returns the collision-free LLVM global symbol name for a concrete type's vtable implementing <paramref name="traitType"/>.</summary>
    public string GetVTableSymbol(LoadedModule mod, MetaToken concreteType, MetaToken traitType)
    {
        if (TryResolveTypeDef(mod, concreteType, out var ct) && TryResolveTypeDef(mod, traitType, out var tr))
        {
            ulong tid = ComputeTypeId(ct.Module, ct.TypeRow);
            ulong trid = ComputeTypeId(tr.Module, tr.TypeRow);
            if (traitVTables.TryGetValue((tid, trid), out var existing))
                return existing.Symbol;
            string vtSym = "@__eisho_vt_" + FormatTraitVTableMangle(ct.Module, ct.TypeRow, tr.Module, tr.TypeRow);
            if (!emittedVTables.ContainsKey(vtSym))
            {
                var ti = GetOrCreateTypeInfo(ct.Module, ct.TypeRow);
                var rec = new VTableRecord(vtSym, ti.Symbol, ti.DropFnSymbol, 0, tid, trid, []);
                emittedVTables[vtSym] = rec;
                traitVTables[(tid, trid)] = rec;
            }
            return vtSym;
        }
        return "@__eisho_vt_" + EilMangler.Mangle(
            BuildModuleSegments(mod, mod.GetTypeName(concreteType)),
            [EilMangleArg.Type(BuildModuleSegments(mod, mod.GetTypeName(traitType)))]);
    }

    /// <summary>Returns the collision-free LLVM global symbol name for a class's primary vtable.</summary>
    public string GetClassVTableSymbol(LoadedModule mod, MetaToken classType)
    {
        if (TryResolveTypeDef(mod, classType, out var ct) && classVTableSymbols.TryGetValue((ct.Module, ct.TypeRow), out var sym))
            return sym;
        return "@__eisho_vt_" + EilMangler.Mangle(BuildModuleSegments(mod, mod.GetTypeName(classType)));
    }

    /// <summary>Looks up the byte offset of a base subobject within <paramref name="derivedTok"/>.</summary>
    public bool TryGetBaseOffset(LoadedModule mod, MetaToken derivedTok, MetaToken baseTok, out long offset)
    {
        offset = 0;
        if (!TryResolveTypeDef(mod, derivedTok, out var d) || !TryResolveTypeDef(mod, baseTok, out var b))
            return false;
        return baseOffsets.TryGetValue((ComputeTypeId(d.Module, d.TypeRow), ComputeTypeId(b.Module, b.TypeRow)), out offset);
    }

    /// <summary>Resolves the zero-based virtual dispatch slot index for a trait member token.</summary>
    public int ResolveTraitSlot(LoadedModule mod, MetaToken traitMemberTok)
    {
        if (graph is not null && graph.TryResolveFunc(mod, traitMemberTok, out var rf))
        {
            if (rf.Module.Meta.TryFindDispatchInfo(rf.Token, out var di))
                return di.VTableSlot;
            if (rf.Row.Owner.Table == TableId.TypeDef)
            {
                var methods = rf.Module.Meta.GetMethodsOfType((int)rf.Row.Owner.Row);
                var td = rf.Module.Meta.TypeDefs[(int)rf.Row.Owner.Row];
                int slot = 0;
                for (int i = 0; i < methods.Length; i++)
                {
                    if ((int)td.FirstMethod + i == rf.FuncRow)
                        return slot;
                    if (!methods[i].Flags.HasFlag(FuncFlags.Static))
                        slot++;
                }
            }
        }
        else if (traitMemberTok.Table == TableId.FuncDef && traitMemberTok.Row < mod.Meta.FuncDefs.Length)
        {
            if (mod.Meta.TryFindDispatchInfo(traitMemberTok, out var di))
                return di.VTableSlot;
        }
        return 0;
    }

    /// <summary>Collects all TypeInfos, trait vtables, class vtables, and base offsets across the root module and loaded deps.</summary>
    public void CollectAll(LoadedModule rootModule)
    {
        IEnumerable<LoadedModule> mods = graph is not null ? graph.AllModules : [rootModule];
        foreach (var mod in mods)
        {
            if (!mod.Meta.HasTable(TableId.TypeDef))
                continue;

            for (int i = 0; i < mod.Meta.TypeDefs.Length; i++)
            {
                var td = mod.Meta.TypeDefs[i];
                if (td.TypeKind == TypeKind.Trait)
                    continue;
                if (td.Flags.HasFlag(TypeFlags.IsGenericDef))
                    continue;
                GetOrCreateTypeInfo(mod, i);

                if (td.TypeKind == TypeKind.Class)
                    CollectClassVTable(mod, i);
            }

            // Collect trait vtables from TraitConformance + ConformanceMemberMap.
            if (mod.Meta.HasTable(TableId.TraitConformance))
            {
                var tcs = mod.Meta.GetTableWithSentinel<TraitConformanceRow>(TableId.TraitConformance);
                bool hasSent = tcs.Length > mod.Meta.TraitConformances.Length;
                for (int i = 0; i < mod.Meta.TraitConformances.Length; i++)
                {
                    var tc = tcs[i];
                    if (tc.Flags.HasFlag(TraitConformanceFlags.IsCompilerSynthesized))
                        continue;

                    if (!TryResolveTraitConformanceTarget(mod, tc, out var concrete))
                        continue;
                    if (!TryResolveTypeDef(mod, tc.TraitToken, out var trait))
                        continue;
                    if (trait.Row.TypeKind != TypeKind.Trait)
                        continue;

                    uint mapStart = tc.FirstMemberMap;
                    uint mapEnd = hasSent ? tcs[i + 1].FirstMemberMap : mapStart;
                    CollectTraitVTable(mod, tc, concrete, trait, mapStart, mapEnd);
                }
            }

            // Collect explicit VTableLayout rows when present (overrides/supplements).
            if (mod.Meta.HasTable(TableId.VTableLayout))
            {
                for (int i = 0; i < mod.Meta.VTableLayouts.Length; i++)
                {
                    var vl = mod.Meta.VTableLayouts[i];
                    if (!TryResolveTypeDef(mod, vl.OwnerType, out var owner))
                        continue;
                    if (!TryResolveTypeDef(mod, vl.TraitToken, out var trait))
                        continue;
                    CollectFromVTableLayout(mod, vl, owner, trait);
                }
            }

            // Collect flattened inheritance map from LinearizedBase (0x26).
            if (mod.Meta.HasTable(TableId.LinearizedBase))
            {
                for (int i = 0; i < mod.Meta.LinearizedBases.Length; i++)
                {
                    var lb = mod.Meta.LinearizedBases[i];
                    if (!TryResolveTypeDef(mod, lb.TypeToken, out var derived))
                        continue;
                    if (!TryResolveTypeDef(mod, lb.BaseToken, out var @base))
                        continue;
                    ulong did = ComputeTypeId(derived.Module, derived.TypeRow);
                    ulong bid = ComputeTypeId(@base.Module, @base.TypeRow);
                    // Primary / self base offset is 0; multi-base subobject offsets will be computed when class layouts carry subobject fields.
                    baseOffsets.TryAdd((did, bid), 0);
                }
            }
        }
    }

    public bool HasAnyMetadata => typeInfos.Count > 0 || syntheticTypeInfos.Count > 0 || traitVTables.Count > 0 || emittedVTables.Count > 0;
    public bool HasTraitMap => traitVTables.Count > 0;
    public bool HasBaseMap => baseOffsets.Count > 0;
    public IReadOnlyCollection<TypeInfoRecord> TypeInfos => typeInfos.Values;

    public bool TryGetTypeInfo(LoadedModule mod, int typeRow, out TypeInfoRecord rec) =>
        typeInfos.TryGetValue((mod, typeRow), out rec!);

    /// <summary>Emits <c>%__eisho_TypeInfo</c>, all TypeInfo constants, vtables, and (optionally) sorted RTTI side-tables + lookup helpers.</summary>
    public void Emit(LlvmIrBuilder ir, bool emitRttiSideTables = true)
    {
        if (!HasAnyMetadata)
            return;

        ir.Comment("Eisho RTTI TypeInfo & VTable metadata (32-byte TypeInfo, inverted side-tables)");
        ir.Line("%__eisho_TypeInfo = type { i64, i64, i64, ptr }");
        ir.BlankLine();

        // Emit TypeInfo constants in deterministic symbol order.
        var sortedTis = new List<TypeInfoRecord>(typeInfos.Values);
        sortedTis.Sort(static (a, b) => string.CompareOrdinal(a.Symbol, b.Symbol));
        foreach (var ti in sortedTis)
        {
            string dropVal = ti.DropFnSymbol is null ? "null" : LlvmIrBuilder.Global(ti.DropFnSymbol);
            ir.Line($"{ti.Symbol} = internal constant %__eisho_TypeInfo {{ i64 {unchecked((long)ti.TypeId)}, i64 {ti.Size}, i64 {ti.Align}, ptr {dropVal} }}");
        }
        if (syntheticTypeInfos.Count > 0)
        {
            var synKeys = new List<string>(syntheticTypeInfos.Keys);
            synKeys.Sort(StringComparer.Ordinal);
            foreach (string sk in synKeys)
            {
                var (sid, ssize, salign) = syntheticTypeInfos[sk];
                ir.Line($"{sk} = internal constant %__eisho_TypeInfo {{ i64 {unchecked((long)sid)}, i64 {ssize}, i64 {salign}, ptr null }}");
            }
        }
        if (sortedTis.Count > 0 || syntheticTypeInfos.Count > 0)
            ir.BlankLine();

        // Emit vtables in deterministic symbol order.
        var sortedVts = new List<VTableRecord>(emittedVTables.Values);
        sortedVts.Sort(static (a, b) => string.CompareOrdinal(a.Symbol, b.Symbol));
        foreach (var vt in sortedVts)
        {
            int slotCount = vt.MethodSymbols.Count;
            var typeFields = new List<string>(VTableHeaderSlots + slotCount) { "ptr", "ptr", "i64" };
            var valFields = new List<string>(VTableHeaderSlots + slotCount)
            {
                $"ptr {vt.TypeInfoSymbol}",
                vt.DropFnSymbol is null ? "ptr null" : $"ptr {LlvmIrBuilder.Global(vt.DropFnSymbol)}",
                $"i64 {vt.DataOffset}"
            };
            for (int s = 0; s < slotCount; s++)
            {
                typeFields.Add("ptr");
                string? m = vt.MethodSymbols[s];
                valFields.Add(m is null ? "ptr null" : $"ptr {LlvmIrBuilder.Global(m)}");
            }
            string structTy = $"{{ {string.Join(", ", typeFields)} }}";
            ir.Line($"{vt.Symbol} = internal constant {structTy} {{ {string.Join(", ", valFields)} }}");
        }
        if (sortedVts.Count > 0)
            ir.BlankLine();

        if (!emitRttiSideTables)
            return;

        // Inverted sorted trait map: (type_id, trait_id) -> vtable*
        if (traitVTables.Count > 0)
        {
            var entries = new List<((ulong TypeId, ulong TraitId) Key, VTableRecord Vt)>(traitVTables.Count);
            foreach (var kv in traitVTables)
                entries.Add((kv.Key, kv.Value));
            entries.Sort(static (a, b) =>
            {
                int cmp = a.Key.TypeId.CompareTo(b.Key.TypeId);
                return cmp != 0 ? cmp : a.Key.TraitId.CompareTo(b.Key.TraitId);
            });

            ir.Line($"@__eisho_trait_map_len = internal constant i64 {entries.Count}");
            ir.Line($"@__eisho_trait_map = internal constant [{entries.Count} x {{ i64, i64, ptr }}] [");
            for (int i = 0; i < entries.Count; i++)
            {
                var ((tid, trid), vt) = entries[i];
                string comma = i + 1 < entries.Count ? "," : string.Empty;
                ir.Line($"  {{ i64, i64, ptr }} {{ i64 {unchecked((long)tid)}, i64 {unchecked((long)trid)}, ptr {vt.Symbol} }}{comma}");
            }
            ir.Line("]");
            ir.BlankLine();
            EmitFindTraitHelper(ir);
        }

        // Inverted sorted base map: (derived_type_id, base_type_id) -> byte_offset
        if (baseOffsets.Count > 0)
        {
            var entries = new List<((ulong TypeId, ulong BaseId) Key, long Offset)>(baseOffsets.Count);
            foreach (var kv in baseOffsets)
                entries.Add((kv.Key, kv.Value));
            entries.Sort(static (a, b) =>
            {
                int cmp = a.Key.TypeId.CompareTo(b.Key.TypeId);
                return cmp != 0 ? cmp : a.Key.BaseId.CompareTo(b.Key.BaseId);
            });

            ir.Line($"@__eisho_base_map_len = internal constant i64 {entries.Count}");
            ir.Line($"@__eisho_base_map = internal constant [{entries.Count} x {{ i64, i64, i64 }}] [");
            for (int i = 0; i < entries.Count; i++)
            {
                var ((did, bid), off) = entries[i];
                string comma = i + 1 < entries.Count ? "," : string.Empty;
                ir.Line($"  {{ i64, i64, i64 }} {{ i64 {unchecked((long)did)}, i64 {unchecked((long)bid)}, i64 {off} }}{comma}");
            }
            ir.Line("]");
            ir.BlankLine();
            EmitBaseOffsetHelper(ir);
        }
    }

    private static void EmitFindTraitHelper(LlvmIrBuilder ir)
    {
        ir.Line("define internal ptr @__eisho_rt_find_trait(i64 %type_id, i64 %trait_id) {");
        ir.Line("entry:");
        ir.Line("  %len = load i64, ptr @__eisho_trait_map_len, align 8");
        ir.Line("  br label %loop");
        ir.Line("loop:");
        ir.Line("  %lo = phi i64 [ 0, %entry ], [ %next_lo, %go_right ], [ %lo, %go_left ]");
        ir.Line("  %hi = phi i64 [ %len, %entry ], [ %hi, %go_right ], [ %mid, %go_left ]");
        ir.Line("  %done = icmp uge i64 %lo, %hi");
        ir.Line("  br i1 %done, label %not_found, label %check");
        ir.Line("check:");
        ir.Line("  %diff = sub i64 %hi, %lo");
        ir.Line("  %half = lshr i64 %diff, 1");
        ir.Line("  %mid = add i64 %lo, %half");
        ir.Line("  %ep = getelementptr inbounds { i64, i64, ptr }, ptr @__eisho_trait_map, i64 %mid");
        ir.Line("  %k0p = getelementptr inbounds { i64, i64, ptr }, ptr %ep, i64 0, i32 0");
        ir.Line("  %k0 = load i64, ptr %k0p, align 8");
        ir.Line("  %k1p = getelementptr inbounds { i64, i64, ptr }, ptr %ep, i64 0, i32 1");
        ir.Line("  %k1 = load i64, ptr %k1p, align 8");
        ir.Line("  %eq0 = icmp eq i64 %k0, %type_id");
        ir.Line("  %eq1 = icmp eq i64 %k1, %trait_id");
        ir.Line("  %hit = and i1 %eq0, %eq1");
        ir.Line("  br i1 %hit, label %found, label %cmp");
        ir.Line("cmp:");
        ir.Line("  %lt0 = icmp ult i64 %k0, %type_id");
        ir.Line("  %lt1 = icmp ult i64 %k1, %trait_id");
        ir.Line("  %eq0_lt1 = and i1 %eq0, %lt1");
        ir.Line("  %go_r = or i1 %lt0, %eq0_lt1");
        ir.Line("  br i1 %go_r, label %go_right, label %go_left");
        ir.Line("go_right:");
        ir.Line("  %next_lo = add i64 %mid, 1");
        ir.Line("  br label %loop");
        ir.Line("go_left:");
        ir.Line("  br label %loop");
        ir.Line("found:");
        ir.Line("  %vp = getelementptr inbounds { i64, i64, ptr }, ptr %ep, i64 0, i32 2");
        ir.Line("  %v = load ptr, ptr %vp, align 8");
        ir.Line("  ret ptr %v");
        ir.Line("not_found:");
        ir.Line("  ret ptr null");
        ir.Line("}");
        ir.BlankLine();
    }

    private static void EmitBaseOffsetHelper(LlvmIrBuilder ir)
    {
        ir.Line("define internal i64 @__eisho_rt_base_offset(i64 %derived_id, i64 %base_id) {");
        ir.Line("entry:");
        ir.Line("  %len = load i64, ptr @__eisho_base_map_len, align 8");
        ir.Line("  br label %loop");
        ir.Line("loop:");
        ir.Line("  %lo = phi i64 [ 0, %entry ], [ %next_lo, %go_right ], [ %lo, %go_left ]");
        ir.Line("  %hi = phi i64 [ %len, %entry ], [ %hi, %go_right ], [ %mid, %go_left ]");
        ir.Line("  %done = icmp uge i64 %lo, %hi");
        ir.Line("  br i1 %done, label %not_found, label %check");
        ir.Line("check:");
        ir.Line("  %diff = sub i64 %hi, %lo");
        ir.Line("  %half = lshr i64 %diff, 1");
        ir.Line("  %mid = add i64 %lo, %half");
        ir.Line("  %ep = getelementptr inbounds { i64, i64, i64 }, ptr @__eisho_base_map, i64 %mid");
        ir.Line("  %k0p = getelementptr inbounds { i64, i64, i64 }, ptr %ep, i64 0, i32 0");
        ir.Line("  %k0 = load i64, ptr %k0p, align 8");
        ir.Line("  %k1p = getelementptr inbounds { i64, i64, i64 }, ptr %ep, i64 0, i32 1");
        ir.Line("  %k1 = load i64, ptr %k1p, align 8");
        ir.Line("  %eq0 = icmp eq i64 %k0, %derived_id");
        ir.Line("  %eq1 = icmp eq i64 %k1, %base_id");
        ir.Line("  %hit = and i1 %eq0, %eq1");
        ir.Line("  br i1 %hit, label %found, label %cmp");
        ir.Line("cmp:");
        ir.Line("  %lt0 = icmp ult i64 %k0, %derived_id");
        ir.Line("  %lt1 = icmp ult i64 %k1, %base_id");
        ir.Line("  %eq0_lt1 = and i1 %eq0, %lt1");
        ir.Line("  %go_r = or i1 %lt0, %eq0_lt1");
        ir.Line("  br i1 %go_r, label %go_right, label %go_left");
        ir.Line("go_right:");
        ir.Line("  %next_lo = add i64 %mid, 1");
        ir.Line("  br label %loop");
        ir.Line("go_left:");
        ir.Line("  br label %loop");
        ir.Line("found:");
        ir.Line("  %vp = getelementptr inbounds { i64, i64, i64 }, ptr %ep, i64 0, i32 2");
        ir.Line("  %v = load i64, ptr %vp, align 8");
        ir.Line("  ret i64 %v");
        ir.Line("not_found:");
        ir.Line("  ret i64 -1");
        ir.Line("}");
        ir.BlankLine();
    }

    private TypeInfoRecord GetOrCreateTypeInfo(LoadedModule mod, int typeRow)
    {
        if (typeInfos.TryGetValue((mod, typeRow), out var existing))
            return existing;

        var layout = new TargetLayoutEngine(target, mod, graph);
        var tok = MetaToken.Make(TableId.TypeDef, (uint)typeRow);
        var ty = layout.ResolveToken(tok);
        int size = ty.IsZst ? 0 : ty.Size;
        int align = Math.Max(1, ty.Align);
        ulong typeId = ComputeTypeId(mod, typeRow);
        string sym = "@__eisho_ti_" + FormatTypeMangle(mod, typeRow);
        string? dropFn = FindDropFuncSymbol(mod, typeRow);

        var rec = new TypeInfoRecord(mod, typeRow, typeId, sym, size, align, dropFn);
        typeInfos[(mod, typeRow)] = rec;
        return rec;
    }

    private void CollectClassVTable(LoadedModule mod, int typeRow)
    {
        var ti = GetOrCreateTypeInfo(mod, typeRow);
        string vtSym = "@__eisho_vt_" + FormatTypeMangle(mod, typeRow);
        var td = mod.Meta.TypeDefs[typeRow];
        var methods = mod.Meta.GetMethodsOfType(typeRow);
        var slots = new Dictionary<int, string>();
        int maxSlot = -1;
        int nextFallbackSlot = 0;

        for (int i = 0; i < methods.Length; i++)
        {
            if (methods[i].Flags.HasFlag(FuncFlags.Static))
                continue;
            int funcRow = (int)td.FirstMethod + i;
            var fTok = MetaToken.Make(TableId.FuncDef, (uint)funcRow);
            int slot = mod.Meta.TryFindDispatchInfo(fTok, out var di) ? di.VTableSlot : nextFallbackSlot;
            nextFallbackSlot = Math.Max(nextFallbackSlot, slot + 1);
            var rf = new ResolvedFunc(mod, funcRow);
            if (RegisterReferencedFunc(rf))
                slots[slot] = rf.LlvmName;
            if (slot > maxSlot) maxSlot = slot;
        }

        var slotList = BuildSlotList(slots, maxSlot);
        emittedVTables[vtSym] = new VTableRecord(vtSym, ti.Symbol, ti.DropFnSymbol, 0, ti.TypeId, 0, slotList);
        classVTableSymbols[(mod, typeRow)] = vtSym;
    }

    private void CollectTraitVTable(
        LoadedModule mapMod,
        TraitConformanceRow tc,
        ResolvedType concrete,
        ResolvedType trait,
        uint mapStart,
        uint mapEnd)
    {
        var ti = GetOrCreateTypeInfo(concrete.Module, concrete.TypeRow);
        ulong traitId = ComputeTypeId(trait.Module, trait.TypeRow);
        string vtSym = "@__eisho_vt_" + FormatTraitVTableMangle(concrete.Module, concrete.TypeRow, trait.Module, trait.TypeRow);

        var slots = new Dictionary<int, string>();
        int maxSlot = -1;
        string? dropSym = ti.DropFnSymbol;

        var maps = mapMod.Meta.ConformanceMemberMaps;
        uint clampedEnd = Math.Min(mapEnd, (uint)maps.Length);
        for (uint m = mapStart; m < clampedEnd; m++)
        {
            var entry = maps[(int)m];
            string traitMemberName = mapMod.GetFuncName(entry.TraitMemberToken);
            if (traitMemberName == "Drop")
            {
                if (TryResolveFuncDef(mapMod, entry.ConcreteMemberToken, out var dropRf) && RegisterReferencedFunc(dropRf))
                    dropSym = dropRf.LlvmName;
                continue;
            }

            if (!TryResolveFuncDef(mapMod, entry.ConcreteMemberToken, out var implRf))
                continue;
            int slot = ResolveTraitSlot(mapMod, entry.TraitMemberToken);
            if (RegisterReferencedFunc(implRf))
                slots[slot] = implRf.LlvmName;
            if (slot > maxSlot) maxSlot = slot;
        }

        var slotList = BuildSlotList(slots, maxSlot);
        var rec = new VTableRecord(vtSym, ti.Symbol, dropSym, 0, ti.TypeId, traitId, slotList);
        emittedVTables[vtSym] = rec;
        traitVTables[(ti.TypeId, traitId)] = rec;
    }

    private void CollectFromVTableLayout(LoadedModule mod, VTableLayoutRow vl, ResolvedType owner, ResolvedType trait)
    {
        if (vl.SlotBlob == 0)
            return;
        var bytes = mod.Meta.Blobs.GetBlob(vl.SlotBlob);
        if (bytes.Length == 0 || (bytes.Length % 4) != 0)
            return;

        var ti = GetOrCreateTypeInfo(owner.Module, owner.TypeRow);
        ulong traitId = ComputeTypeId(trait.Module, trait.TypeRow);
        string vtSym = "@__eisho_vt_" + FormatTraitVTableMangle(owner.Module, owner.TypeRow, trait.Module, trait.TypeRow);

        int count = bytes.Length / 4;
        var slotList = new List<string?>(count);
        for (int i = 0; i < count; i++)
        {
            var tok = new MetaToken(BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4)));
            if (TryResolveFuncDef(mod, tok, out var rf) && RegisterReferencedFunc(rf))
                slotList.Add(rf.LlvmName);
            else
                slotList.Add(null);
        }

        var rec = new VTableRecord(vtSym, ti.Symbol, ti.DropFnSymbol, 0, ti.TypeId, traitId, slotList);
        emittedVTables[vtSym] = rec;
        traitVTables[(ti.TypeId, traitId)] = rec;
    }

    private bool RegisterReferencedFunc(ResolvedFunc rf)
    {
        if (rf.Row.Flags.HasFlag(FuncFlags.Extern))
        {
            if (registeredFuncSymbols.Add(rf.LlvmName))
                neededDeclares.Add($"declare void {LlvmIrBuilder.Global(rf.LlvmName)}()");
            return true;
        }
        if (rf.Module.TryGetBody(rf.FuncRow, out var body) && body is not null)
        {
            // Skip open-generic bodies (e.g. extension<I> Str : IndexerGetter<I, ...>); concrete calls monomorphize separately.
            if (body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric))
                return false;
            if (registeredFuncSymbols.Add(rf.LlvmName))
                onFuncReferenced?.Invoke(rf);
            return true;
        }
        // Bodyless intrinsic or abstract trait method — do not emit an undefined extern reference in vtables.
        return false;
    }

    private string? FindDropFuncSymbol(LoadedModule mod, int typeRow)
    {
        var td = mod.Meta.TypeDefs[typeRow];
        var ownerTok = MetaToken.Make(TableId.TypeDef, (uint)typeRow);
        var methods = mod.Meta.GetMethodsOfType(typeRow);
        for (int i = 0; i < methods.Length; i++)
        {
            if (methods[i].Owner != ownerTok)
                continue;
            if (mod.GetString(methods[i].NameStr) == "Drop" && !methods[i].Flags.HasFlag(FuncFlags.Static))
            {
                int funcRow = (int)td.FirstMethod + i;
                var rf = new ResolvedFunc(mod, funcRow);
                return RegisterReferencedFunc(rf) ? rf.LlvmName : null;
            }
        }
        return null;
    }

    private bool TryResolveTraitConformanceTarget(LoadedModule mod, TraitConformanceRow tc, out ResolvedType targetType)
    {
        targetType = default;
        if (tc.TargetTypeBlob == 0)
            return false;
        try
        {
            var sig = mod.Meta.Blobs.GetBlob(tc.TargetTypeBlob);
            int pos = 0;
            if (pos >= sig.Length) return false;
            var tag = (TypeSigTag)sig[pos++];
            if (tag == TypeSigTag.Nominal)
            {
                var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                return TryResolveTypeDef(mod, tok, out targetType);
            }
        }
        catch (InvalidDataException) { }
        return false;
    }

    private bool TryResolveTypeDef(LoadedModule mod, MetaToken tok, out ResolvedType resolved)
    {
        resolved = default;
        if (tok.IsNull) return false;
        if (tok.Table == TableId.TypeDef && tok.Row < mod.Meta.TypeDefs.Length)
        {
            resolved = new ResolvedType(mod, (int)tok.Row);
            return true;
        }
        if (graph is not null && graph.TryResolveType(mod, tok, out resolved))
            return true;
        return false;
    }

    private bool TryResolveFuncDef(LoadedModule mod, MetaToken tok, out ResolvedFunc resolved)
    {
        resolved = default;
        if (tok.IsNull) return false;
        if (tok.Table == TableId.FuncDef && tok.Row < mod.Meta.FuncDefs.Length)
        {
            resolved = new ResolvedFunc(mod, (int)tok.Row);
            return true;
        }
        if (graph is not null && graph.TryResolveFunc(mod, tok, out resolved))
            return true;
        return false;
    }

    private static List<string?> BuildSlotList(Dictionary<int, string> slots, int maxSlot)
    {
        if (maxSlot < 0)
            return [];
        var list = new List<string?>(maxSlot + 1);
        for (int s = 0; s <= maxSlot; s++)
            list.Add(slots.TryGetValue(s, out string? m) ? m : null);
        return list;
    }

    private static string[] BuildModuleSegments(LoadedModule mod, string typeName)
    {
        string idSeg = mod.GetIdentitySegment();
        return string.IsNullOrEmpty(typeName) ? [idSeg] : [idSeg, typeName];
    }

    private static string[] BuildTypeSegments(LoadedModule mod, int typeRow)
    {
        var segs = new List<string> { mod.GetIdentitySegment() };
        if (typeRow >= 0 && typeRow < mod.Meta.TypeDefs.Length)
        {
            var chain = new List<string>();
            MetaToken owner = MetaToken.Make(TableId.TypeDef, (uint)typeRow);
            int guard = 0;
            while (owner.Table == TableId.TypeDef && owner.Row < mod.Meta.TypeDefs.Length && guard++ < 16)
            {
                var td = mod.Meta.TypeDefs[(int)owner.Row];
                string tName = mod.GetString(td.NameStr);
                if (!string.IsNullOrEmpty(tName))
                    chain.Add(tName);
                owner = td.Owner;
            }
            string ns = mod.GetNamespacePath(owner);
            if (!string.IsNullOrEmpty(ns))
            {
                foreach (string part in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                    segs.Add(part);
            }
            for (int i = chain.Count - 1; i >= 0; i--)
                segs.Add(chain[i]);
        }
        else
        {
            segs.Add($"Type{typeRow}");
        }
        return [.. segs];
    }

    private static string FormatTypeMangle(LoadedModule mod, int typeRow)
        => EilMangler.Mangle(BuildTypeSegments(mod, typeRow));

    private static string FormatTraitVTableMangle(LoadedModule concreteMod, int concreteRow, LoadedModule traitMod, int traitRow)
        => EilMangler.Mangle(BuildTypeSegments(concreteMod, concreteRow), [EilMangleArg.Type(BuildTypeSegments(traitMod, traitRow))]);
}
