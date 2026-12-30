using System;
using System.Collections.Generic;
using System.Text;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.Tables;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Emit;

/// <summary>
/// Emits self-contained, deterministic read-only reflection metadata side-tables
/// (<c>%__eisho_FieldInfo</c>, <c>%__eisho_ParamInfo</c>, <c>%__eisho_FunctionInfo</c>,
/// <c>%__eisho_GlobalInfo</c>, <c>%__eisho_TypeReflect</c>, <c>%__eisho_ModuleInfo</c>)
/// plus pure LLVM IR binary-search lookup helper <c>@__eisho_rt_find_type_reflect</c>.
/// Zero external runtime library (<c>.so</c>) is required.
/// </summary>
public sealed class LlvmReflectionEmitter
{
    private readonly TargetSpec target;
    private readonly ModuleGraph? graph;
    private readonly LlvmVTableEmitter vtables;
    private readonly Func<string, string> internString;
    private readonly HashSet<string> emittedFuncs;
    private readonly HashSet<string> emittedGlobals;

    internal TargetSpec Target => target;
    internal ModuleGraph? Graph => graph;
    internal LlvmVTableEmitter VTables => vtables;
    internal Func<string, string> InternString => internString;
    internal HashSet<string> EmittedFuncs => emittedFuncs;
    internal HashSet<string> EmittedGlobals => emittedGlobals;
    private string SizeInt => target.SizeIntType;

    public LlvmReflectionEmitter(
        TargetSpec target,
        ModuleGraph? graph,
        LlvmVTableEmitter vtables,
        Func<string, string> internString,
        HashSet<string> emittedFuncs,
        HashSet<string> emittedGlobals)
    {
        this.target = target;
        this.graph = graph;
        this.vtables = vtables;
        this.internString = internString;
        this.emittedFuncs = emittedFuncs;
        this.emittedGlobals = emittedGlobals;
    }

    private string FormatStrSlice(string value)
    {
        if (string.IsNullOrEmpty(value))
            return $"{{ ptr, {SizeInt} }} {{ ptr null, {SizeInt} 0 }}";
        string sym = internString(value);
        int byteLen = Encoding.UTF8.GetByteCount(value);
        return $"{{ ptr, {SizeInt} }} {{ ptr @{sym}, {SizeInt} {byteLen} }}";
    }

    /// <summary>Emits stub lookup definitions returning null/0 when <c>--no-reflection</c> strips side-tables.</summary>
    public void EmitStrippedStubs(LlvmIrBuilder ir)
    {
        ir.Comment("Reflection metadata stripped (--no-reflection); stub lookup helpers");
        ir.Line($"@__eisho_reflect_modules_len = internal constant {SizeInt} 0");
        ir.Line("define internal ptr @__eisho_rt_find_type_reflect(i64 %type_id) {");
        ir.Line("  ret ptr null");
        ir.Line("}");
        ir.BlankLine();
    }

    /// <summary>Emits complete sorted reflection side-tables covering <paramref name="rootModule"/> and all loaded dependencies.</summary>
    public void Emit(LlvmIrBuilder ir, LoadedModule rootModule)
    {
        var allMods = BuildOrderedModules(rootModule);
        var sliceTy = $"{{ ptr, {SizeInt} }}";

        ir.Comment("Eisho self-contained reflection metadata side-tables");
        ir.Line($"%__eisho_FieldInfo = type {{ {sliceTy}, {SizeInt}, i32, i64 }}");
        ir.Line($"%__eisho_ParamInfo = type {{ {sliceTy}, i32, i64 }}");
        ir.Line($"%__eisho_FunctionInfo = type {{ {sliceTy}, i64, {sliceTy}, {SizeInt}, i64, i64 }}");
        ir.Line($"%__eisho_GlobalInfo = type {{ {sliceTy}, {sliceTy}, i32, i64, {SizeInt} }}");
        ir.Line($"%__eisho_TypeReflect = type {{ i64, ptr, {sliceTy}, {sliceTy}, {sliceTy}, i8, {sliceTy}, {sliceTy} }}");
        ir.Line($"%__eisho_ModuleInfo = type {{ {sliceTy}, {sliceTy}, {sliceTy}, i32, {sliceTy}, {sliceTy}, {sliceTy}, i64, i64 }}");
        ir.BlankLine();

        var typeReflectEntries = new List<(ulong TypeId, string EntryIr)>();
        var moduleEntries = new List<string>(allMods.Count);

        foreach (var mod in allMods)
        {
            string modSan = LlvmIrBuilder.SanitizeId(mod.ModuleName);
            var modLayout = new TargetLayoutEngine(target, mod, graph);
            var modTypeInfoConsts = new List<string>();
            var modFreeFuncConsts = new List<string>();
            var modGlobalConsts = new List<string>();

            // Types in this module.
            if (mod.Meta.HasTable(TableId.TypeDef))
            {
                var tds = mod.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
                bool hasTypeSent = tds.Length > mod.Meta.TypeDefs.Length;
                for (int i = 0; i < mod.Meta.TypeDefs.Length; i++)
                {
                    var td = tds[i];
                    if (td.TypeKind == TypeKind.Trait || td.Flags.HasFlag(TypeFlags.IsGenericDef))
                        continue;

                    if (!vtables.TryGetTypeInfo(mod, i, out var tiRec))
                        continue;

                    string dropVal = tiRec.DropFnSymbol is null ? "null" : LlvmIrBuilder.Global(tiRec.DropFnSymbol);
                    modTypeInfoConsts.Add($"%__eisho_TypeInfo {{ i64 {unchecked((long)tiRec.TypeId)}, i64 {tiRec.Size}, i64 {tiRec.Align}, ptr {dropVal} }}");

                    string shortName = mod.GetString(td.NameStr);
                    string nsName = ResolveNamespaceName(mod, td.Owner);
                    string fullName = string.IsNullOrEmpty(nsName) ? shortName : $"{nsName}.{shortName}";
                    string typeTag = LlvmIrBuilder.SanitizeId($"{mod.ModuleName}_{i}_{shortName}");

                    // Fields.
                    var fieldConsts = EmitFieldsForType(mod, modLayout, i, hasTypeSent ? tds[i + 1] : default, hasTypeSent);
                    string fieldsSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rf_{typeTag}", "%__eisho_FieldInfo", fieldConsts, sliceTy);

                    // Methods.
                    var methodConsts = EmitMethodsForType(ir, mod, i, typeTag, sliceTy);
                    string methodsSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rm_{typeTag}", "%__eisho_FunctionInfo", methodConsts, sliceTy);

                    byte kindByte = (byte)td.TypeKind;
                    string entry = $"%__eisho_TypeReflect {{ i64 {unchecked((long)tiRec.TypeId)}, ptr {tiRec.Symbol}, {FormatStrSlice(shortName)}, {FormatStrSlice(fullName)}, {FormatStrSlice(nsName)}, i8 {kindByte}, {fieldsSliceIr}, {methodsSliceIr} }}";
                    typeReflectEntries.Add((tiRec.TypeId, entry));
                }
            }

            // Module free functions.
            if (mod.Meta.HasTable(TableId.FuncDef))
            {
                var funcs = mod.Meta.GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
                bool hasFuncSent = funcs.Length > mod.Meta.FuncDefs.Length;
                for (int i = 0; i < mod.Meta.FuncDefs.Length; i++)
                {
                    var fd = funcs[i];
                    if (fd.Owner.Table != TableId.Namespace)
                        continue;
                    if (fd.Flags.HasFlag(FuncFlags.IsGenericDef) || fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
                        continue;
                    uint pEnd = hasFuncSent ? funcs[i + 1].FirstParam : (uint)mod.Meta.ParamDefs.Length;
                    string fnTag = LlvmIrBuilder.SanitizeId($"{modSan}_f_{i}");
                    modFreeFuncConsts.Add(EmitFunctionInfoConst(ir, mod, i, fd, pEnd, fnTag, sliceTy));
                }
            }

            // Module globals.
            if (mod.Meta.HasTable(TableId.GlobalDef))
            {
                var globals = mod.Meta.GlobalDefs;
                for (int i = 0; i < globals.Length; i++)
                {
                    var g = globals[i];
                    string gName = mod.GetString(g.NameStr);
                    string gNs = ResolveNamespaceByRow(mod, g.NamespaceRow);
                    string llvmGlobal = LlvmIrBuilder.SanitizeId($"{mod.ModuleName}.{gName}");
                    string addrIr = emittedGlobals.Contains(llvmGlobal)
                        ? $"{SizeInt} ptrtoint (ptr {LlvmIrBuilder.Global(llvmGlobal)} to {SizeInt})"
                        : $"{SizeInt} 0";
                    ulong gTypeId = ResolveBlobTypeId(mod, g.TypeBlob);
                    modGlobalConsts.Add($"%__eisho_GlobalInfo {{ {FormatStrSlice(gName)}, {FormatStrSlice(gNs)}, i32 {unchecked((int)(uint)g.Flags)}, i64 {unchecked((long)gTypeId)}, {addrIr} }}");
                }
            }

            string typesSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rmod_types_{modSan}", "%__eisho_TypeInfo", modTypeInfoConsts, sliceTy);
            string funcsSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rmod_funcs_{modSan}", "%__eisho_FunctionInfo", modFreeFuncConsts, sliceTy);
            string globalsSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rmod_globals_{modSan}", "%__eisho_GlobalInfo", modGlobalConsts, sliceTy);

            string modVer = string.Empty;
            string modTriple = target.Triple;
            uint abiVer = 0;
            if (mod.Meta.HasTable(TableId.ModuleDef) && mod.Meta.ModuleDefs.Length > 0)
            {
                var md = mod.Meta.ModuleDefs[0];
                modVer = mod.GetString(md.ModuleVersionStr);
                string t = mod.GetString(md.TargetTripleStr);
                if (!string.IsNullOrEmpty(t)) modTriple = t;
                abiVer = md.AbiVersion;
            }

            var (gidLo, gidHi) = mod.GetGlobalId();
            moduleEntries.Add($"%__eisho_ModuleInfo {{ {FormatStrSlice(mod.ModuleName)}, {FormatStrSlice(modVer)}, {FormatStrSlice(modTriple)}, i32 {unchecked((int)abiVer)}, {typesSliceIr}, {funcsSliceIr}, {globalsSliceIr}, i64 {unchecked((long)gidLo)}, i64 {unchecked((long)gidHi)} }}");
        }

        // Deduplicate & sort TypeReflect entries by type_id for binary search.
        typeReflectEntries.Sort(static (a, b) => a.TypeId.CompareTo(b.TypeId));
        var dedupedTypes = new List<(ulong TypeId, string EntryIr)>(typeReflectEntries.Count);
        for (int i = 0; i < typeReflectEntries.Count; i++)
        {
            if (i > 0 && typeReflectEntries[i].TypeId == typeReflectEntries[i - 1].TypeId)
                continue;
            dedupedTypes.Add(typeReflectEntries[i]);
        }

        ir.Line($"@__eisho_reflect_type_map_len = internal constant {SizeInt} {dedupedTypes.Count}");
        if (dedupedTypes.Count > 0)
        {
            ir.Line($"@__eisho_reflect_type_map = internal constant [{dedupedTypes.Count} x %__eisho_TypeReflect] [");
            for (int i = 0; i < dedupedTypes.Count; i++)
            {
                string comma = i + 1 < dedupedTypes.Count ? "," : string.Empty;
                ir.Line($"  {dedupedTypes[i].EntryIr}{comma}");
            }
            ir.Line("]");
        }
        else
        {
            ir.Line("@__eisho_reflect_type_map = internal constant [0 x %__eisho_TypeReflect] zeroinitializer");
        }
        ir.BlankLine();

        ir.Line($"@__eisho_reflect_modules_len = internal constant {SizeInt} {moduleEntries.Count}");
        if (moduleEntries.Count > 0)
        {
            ir.Line($"@__eisho_reflect_modules = internal constant [{moduleEntries.Count} x %__eisho_ModuleInfo] [");
            for (int i = 0; i < moduleEntries.Count; i++)
            {
                string comma = i + 1 < moduleEntries.Count ? "," : string.Empty;
                ir.Line($"  {moduleEntries[i]}{comma}");
            }
            ir.Line("]");
        }
        else
        {
            ir.Line("@__eisho_reflect_modules = internal constant [0 x %__eisho_ModuleInfo] zeroinitializer");
        }
        ir.BlankLine();

        // Export root module descriptor & optional shutdown hook pointer for dlopen/dlsym discovery.
        if (moduleEntries.Count > 0)
        {
            ir.Line("@__eisho_module_info = constant ptr @__eisho_reflect_modules");
            ir.Line("@__eisho_module_shutdown = constant ptr null");
            ir.BlankLine();
        }

        EmitFindTypeReflectHelper(ir, dedupedTypes.Count);
    }

    internal List<LoadedModule> BuildOrderedModules(LoadedModule rootModule)
    {
        var list = new List<LoadedModule> { rootModule };
        if (graph is not null)
        {
            foreach (var dep in graph.Dependencies)
            {
                if (!ReferenceEquals(dep, rootModule))
                    list.Add(dep);
            }
        }
        return list;
    }

    private List<string> EmitFieldsForType(LoadedModule mod, TargetLayoutEngine modLayout, int typeRow, TypeDefRow nextTd, bool hasSent)
    {
        var result = new List<string>();
        if (!mod.Meta.HasTable(TableId.FieldDef))
            return result;

        var fields = mod.Meta.GetFieldsOfType(typeRow);
        if (fields.Length == 0)
            return result;

        var td = mod.Meta.TypeDefs[typeRow];
        int firstField = (int)td.FirstField;
        int curOff = 0;
        for (int i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            int fieldRow = firstField + i;
            ulong offset = f.ByteOffset;
            if (!f.Flags.HasFlag(VarFlags.Static))
            {
                var fieldTok = MetaToken.Make(TableId.FieldDef, (uint)fieldRow);
                if (TryFindFieldOffset(mod, fieldTok, out uint precomputed))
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
            string fName = mod.GetString(f.NameStr);
            ulong fTypeId = ResolveBlobTypeId(mod, f.TypeBlob);
            result.Add($"%__eisho_FieldInfo {{ {FormatStrSlice(fName)}, {SizeInt} {offset}, i32 {unchecked((int)(uint)f.Flags)}, i64 {unchecked((long)fTypeId)} }}");
        }
        return result;
    }

    private List<string> EmitMethodsForType(LlvmIrBuilder ir, LoadedModule mod, int typeRow, string typeTag, string sliceTy)
    {
        var result = new List<string>();
        if (!mod.Meta.HasTable(TableId.FuncDef))
            return result;

        var td = mod.Meta.TypeDefs[typeRow];
        var methods = mod.Meta.GetMethodsOfType(typeRow);
        if (methods.Length == 0)
            return result;

        var funcs = mod.Meta.GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
        bool hasFuncSent = funcs.Length > mod.Meta.FuncDefs.Length;
        for (int i = 0; i < methods.Length; i++)
        {
            int funcRow = (int)td.FirstMethod + i;
            var fd = methods[i];
            if (fd.Flags.HasFlag(FuncFlags.IsGenericDef) || fd.Flags.HasFlag(FuncFlags.IsOpenGenericBody))
                continue;
            uint pEnd = hasFuncSent && funcRow + 1 < funcs.Length ? funcs[funcRow + 1].FirstParam : (uint)mod.Meta.ParamDefs.Length;
            result.Add(EmitFunctionInfoConst(ir, mod, funcRow, fd, pEnd, $"{typeTag}_m_{i}", sliceTy));
        }
        return result;
    }

    private string EmitFunctionInfoConst(LlvmIrBuilder ir, LoadedModule mod, int funcRow, FuncDefRow fd, uint paramEnd, string tag, string sliceTy)
    {
        var paramConsts = new List<string>();
        if (mod.Meta.HasTable(TableId.ParamDef))
        {
            uint start = fd.FirstParam;
            uint end = Math.Min(paramEnd, (uint)mod.Meta.ParamDefs.Length);
            for (uint p = start; p < end; p++)
            {
                var pr = mod.Meta.ParamDefs[(int)p];
                string pName = mod.GetString(pr.NameStr);
                ulong pTypeId = ResolveBlobTypeId(mod, pr.TypeBlob);
                paramConsts.Add($"%__eisho_ParamInfo {{ {FormatStrSlice(pName)}, i32 {unchecked((int)(uint)pr.Flags)}, i64 {unchecked((long)pTypeId)} }}");
            }
        }
        string paramsSliceIr = EmitArrayAndSlice(ir, $"@__eisho_rp_{tag}", "%__eisho_ParamInfo", paramConsts, sliceTy);
        string fnName = mod.GetString(fd.NameStr);
        string llvmName = mod.GetFullFuncLlvmName(funcRow);
        string addrIr = emittedFuncs.Contains(llvmName)
            ? $"{SizeInt} ptrtoint (ptr {LlvmIrBuilder.Global(llvmName)} to {SizeInt})"
            : $"{SizeInt} 0";
        ulong cleanFlags = (ulong)fd.Flags;
        var (retTypeId, sigId) = ResolveFunctionSignatureIds(mod, fd);
        return $"%__eisho_FunctionInfo {{ {FormatStrSlice(fnName)}, i64 {unchecked((long)cleanFlags)}, {paramsSliceIr}, {addrIr}, i64 {unchecked((long)retTypeId)}, i64 {unchecked((long)sigId)} }}";
    }

    private string EmitArrayAndSlice(LlvmIrBuilder ir, string sym, string elemType, List<string> items, string sliceTy)
    {
        if (items.Count == 0)
            return $"{sliceTy} {{ ptr null, {SizeInt} 0 }}";

        ir.Line($"{sym} = internal constant [{items.Count} x {elemType}] [");
        for (int i = 0; i < items.Count; i++)
        {
            string comma = i + 1 < items.Count ? "," : string.Empty;
            ir.Line($"  {items[i]}{comma}");
        }
        ir.Line("]");
        return $"{sliceTy} {{ ptr {sym}, {SizeInt} {items.Count} }}";
    }

    internal static bool TryFindFieldOffset(LoadedModule mod, MetaToken fieldTok, out uint offset)
    {
        offset = 0;
        if (!mod.Meta.HasTable(TableId.FieldLayout))
            return false;
        var rows = mod.Meta.FieldLayouts;
        int lo = 0, hi = rows.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = rows[mid].FieldToken.CompareTo(fieldTok);
            if (cmp == 0)
            {
                offset = rows[mid].ByteOffset;
                return true;
            }
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return false;
    }

    /// <summary>Computes a deterministic 64-bit canonical ID for a function pointer signature.</summary>
    public static ulong ComputeFunctionSignatureId(CallingConventionKind abi, ulong returnTypeId, ReadOnlySpan<ulong> paramTypeIds)
    {
        Span<byte> buf = stackalloc byte[1 + 8 + 4 + paramTypeIds.Length * 8];
        buf[0] = (byte)abi;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(1, 8), returnTypeId);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(9, 4), paramTypeIds.Length);
        int off = 13;
        for (int i = 0; i < paramTypeIds.Length; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(off, 8), paramTypeIds[i]);
            off += 8;
        }
        return EishoFormat.ComputeHash64(buf, 0xD1B5_4A32_D192_ED03UL);
    }

    /// <summary>Computes a deterministic 64-bit canonical ID for a structural type wrapper (reference, pointer, slice, tuple, array, etc.).</summary>
    public static ulong ComputeStructuralTypeId(byte kind, uint flagsOrLen, ulong primaryId, ReadOnlySpan<ulong> childIds)
    {
        Span<byte> buf = stackalloc byte[1 + 4 + 8 + 4 + childIds.Length * 8];
        buf[0] = kind;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(1, 4), flagsOrLen);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(5, 8), primaryId);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(13, 4), childIds.Length);
        int off = 17;
        for (int i = 0; i < childIds.Length; i++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(off, 8), childIds[i]);
            off += 8;
        }
        return EishoFormat.ComputeHash64(buf, 0x9E37_79B9_7F4A_7C15UL);
    }

    internal (ulong ReturnTypeId, ulong SignatureId) ResolveFunctionSignatureIds(LoadedModule mod, FuncDefRow fd)
    {
        if (fd.SignatureBlob == 0)
            return (0, 0);
        try
        {
            var sig = mod.Meta.Blobs.GetBlob(fd.SignatureBlob);
            int pos = 0;
            if (pos >= sig.Length || (TypeSigTag)sig[pos++] != TypeSigTag.Function)
                return (0, 0);
            var abi = (CallingConventionKind)sig[pos++];
            uint pc = VarInt.ReadUInt32(sig, ref pos);
            ulong[] paramIds = pc > 0 ? new ulong[pc] : [];
            for (uint i = 0; i < pc; i++)
                paramIds[i] = ResolveSigTypeIdOne(mod, sig, ref pos);
            ulong retId = ResolveSigTypeIdOne(mod, sig, ref pos);
            return (retId, ComputeFunctionSignatureId(abi, retId, paramIds));
        }
        catch (System.IO.InvalidDataException)
        {
            return (0, 0);
        }
    }

    private ulong ResolveSigTypeIdOne(LoadedModule mod, ReadOnlySpan<byte> sig, ref int pos)
    {
        if ((uint)pos >= (uint)sig.Length)
            return 0;
        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
                return vtables.GetTypeId(mod, new MetaToken(VarInt.ReadUInt32(sig, ref pos)));
            case TypeSigTag.Pointer:
            case TypeSigTag.ManagedReference:
            {
                bool isMut = (sig[pos++] & 1) != 0;
                ulong elem = ResolveSigTypeIdOne(mod, sig, ref pos);
                byte kind = tag == TypeSigTag.Pointer ? (byte)1 : (byte)3; // matches ResolvedTypeArgKind
                return ComputeStructuralTypeId(kind, isMut ? 1u : 0u, elem, []);
            }
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0)
                    SkipSigOne(sig, ref pos);
                ulong elem = ResolveSigTypeIdOne(mod, sig, ref pos);
                bool isUnsafe = tag == TypeSigTag.StorageAlias && (flags & 4) != 0;
                byte kind = isUnsafe ? (byte)1 : (byte)2; // Pointer : Reference
                return ComputeStructuralTypeId(kind, (flags & 1) != 0 ? 1u : 0u, elem, []);
            }
            case TypeSigTag.Slice:
            {
                ulong elem = ResolveSigTypeIdOne(mod, sig, ref pos);
                return ComputeStructuralTypeId(4, 0, elem, []);
            }
            case TypeSigTag.Optional:
            {
                ulong elem = ResolveSigTypeIdOne(mod, sig, ref pos);
                return ComputeStructuralTypeId(6, 0, elem, []);
            }
            case TypeSigTag.Array:
            {
                pos++; // lenKind
                uint len = VarInt.ReadUInt32(sig, ref pos);
                ulong elem = ResolveSigTypeIdOne(mod, sig, ref pos);
                return ComputeStructuralTypeId(5, len, elem, []);
            }
            case TypeSigTag.Tuple:
            case TypeSigTag.Union:
            {
                uint c = VarInt.ReadUInt32(sig, ref pos);
                ulong[] kids = c > 0 ? new ulong[c] : [];
                for (uint i = 0; i < c; i++)
                    kids[i] = ResolveSigTypeIdOne(mod, sig, ref pos);
                return ComputeStructuralTypeId(tag == TypeSigTag.Tuple ? (byte)7 : (byte)8, 0, 0, kids);
            }
            case TypeSigTag.Function:
            {
                var abi = (CallingConventionKind)sig[pos++];
                uint pc = VarInt.ReadUInt32(sig, ref pos);
                ulong[] pIds = pc > 0 ? new ulong[pc] : [];
                for (uint i = 0; i < pc; i++)
                    pIds[i] = ResolveSigTypeIdOne(mod, sig, ref pos);
                ulong rId = ResolveSigTypeIdOne(mod, sig, ref pos);
                return ComputeFunctionSignatureId(abi, rId, pIds);
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                ulong[] aIds = ac > 0 ? new ulong[ac] : [];
                for (uint i = 0; i < ac; i++)
                    aIds[i] = ResolveSigTypeIdOne(mod, sig, ref pos);
                if (mod.GetTypeName(baseTok) is "Function" or "Std::Function" && aIds.Length >= 1)
                    return ComputeFunctionSignatureId(CallingConventionKind.Default, aIds[0], aIds.AsSpan(1));
                return ComputeStructuralTypeId(11, 0, vtables.GetTypeId(mod, baseTok), aIds);
            }
            default:
                pos--;
                SkipSigOne(sig, ref pos);
                return 0;
        }
    }

    private static void SkipSigOne(ReadOnlySpan<byte> sig, ref int pos)
    {
        if ((uint)pos >= (uint)sig.Length) return;
        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
            case TypeSigTag.FieldVar:
            case TypeSigTag.DerivedSelf:
            case TypeSigTag.ConstExprRef:
                _ = VarInt.ReadUInt32(sig, ref pos);
                break;
            case TypeSigTag.LifetimeVar:
            {
                var lk = (LifetimeKind)sig[pos++];
                if (lk is LifetimeKind.Param or LifetimeKind.Elided)
                    _ = VarInt.ReadUInt32(sig, ref pos);
                break;
            }
            case TypeSigTag.Pointer:
            case TypeSigTag.ManagedReference:
                pos++;
                SkipSigOne(sig, ref pos);
                break;
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipSigOne(sig, ref pos);
                SkipSigOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Slice:
            case TypeSigTag.Optional:
            case TypeSigTag.Untagged:
                SkipSigOne(sig, ref pos);
                break;
            case TypeSigTag.Array:
                pos++;
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipSigOne(sig, ref pos);
                break;
            case TypeSigTag.Tuple:
            case TypeSigTag.Union:
            {
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++) SkipSigOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Dyn:
            {
                pos++;
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++) SkipSigOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Function:
            {
                pos++;
                uint pc = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < pc; i++) SkipSigOne(sig, ref pos);
                SkipSigOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Generic:
            {
                _ = VarInt.ReadUInt32(sig, ref pos);
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < ac; i++) SkipSigOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipSigOne(sig, ref pos);
                break;
            case TypeSigTag.Literal:
                pos++;
                pos += (int)VarInt.ReadUInt32(sig, ref pos);
                break;
        }
    }

    internal ulong ResolveBlobTypeId(LoadedModule mod, uint blobOffset)
    {
        if (blobOffset == 0)
            return 0;
        var bytes = mod.Meta.Blobs.GetBlob(blobOffset);
        if (bytes.Length == 0)
            return 0;
        int pos = 0;
        return ResolveSigTypeIdOne(mod, bytes, ref pos);
    }

    internal static string ResolveNamespaceName(LoadedModule mod, MetaToken owner)
    {
        if (owner.Table == TableId.Namespace)
            return ResolveNamespaceByRow(mod, owner.Row);
        if (owner.Table == TableId.TypeDef && owner.Row < mod.Meta.TypeDefs.Length)
        {
            var parentTd = mod.Meta.TypeDefs[(int)owner.Row];
            string parentNs = ResolveNamespaceName(mod, parentTd.Owner);
            string parentName = mod.GetString(parentTd.NameStr);
            return string.IsNullOrEmpty(parentNs) ? parentName : $"{parentNs}.{parentName}";
        }
        return string.Empty;
    }

    internal static string ResolveNamespaceByRow(LoadedModule mod, uint nsRow)
    {
        if (!mod.Meta.HasTable(TableId.Namespace) || nsRow >= mod.Meta.Namespaces.Length)
            return string.Empty;
        var parts = new List<string>();
        uint cur = nsRow;
        int guard = 0;
        while (cur < mod.Meta.Namespaces.Length && guard++ < 32)
        {
            var ns = mod.Meta.Namespaces[(int)cur];
            string seg = mod.GetString(ns.NameStr);
            if (!string.IsNullOrEmpty(seg))
                parts.Add(seg);
            if (ns.ParentNs == EishoFormat.NoneIndex || ns.ParentNs == cur)
                break;
            cur = ns.ParentNs;
        }
        parts.Reverse();
        return string.Join('.', parts);
    }

    private void EmitFindTypeReflectHelper(LlvmIrBuilder ir, int count)
    {
        ir.Line("define internal ptr @__eisho_rt_find_type_reflect(i64 %type_id) {");
        if (count == 0)
        {
            ir.Line("  ret ptr null");
            ir.Line("}");
            ir.BlankLine();
            return;
        }
        ir.Line("entry:");
        ir.Line($"  %len = load {SizeInt}, ptr @__eisho_reflect_type_map_len, align {target.PointerBytes}");
        ir.Line("  br label %loop");
        ir.Line("loop:");
        ir.Line($"  %lo = phi {SizeInt} [ 0, %entry ], [ %next_lo, %go_right ], [ %lo, %go_left ]");
        ir.Line($"  %hi = phi {SizeInt} [ %len, %entry ], [ %hi, %go_right ], [ %mid, %go_left ]");
        ir.Line($"  %done = icmp uge {SizeInt} %lo, %hi");
        ir.Line("  br i1 %done, label %not_found, label %check");
        ir.Line("check:");
        ir.Line($"  %diff = sub {SizeInt} %hi, %lo");
        ir.Line($"  %half = lshr {SizeInt} %diff, 1");
        ir.Line($"  %mid = add {SizeInt} %lo, %half");
        ir.Line($"  %ep = getelementptr inbounds %__eisho_TypeReflect, ptr @__eisho_reflect_type_map, {SizeInt} %mid");
        ir.Line("  %kp = getelementptr inbounds %__eisho_TypeReflect, ptr %ep, i32 0, i32 0");
        ir.Line("  %k = load i64, ptr %kp, align 8");
        ir.Line("  %hit = icmp eq i64 %k, %type_id");
        ir.Line("  br i1 %hit, label %found, label %cmp");
        ir.Line("cmp:");
        ir.Line("  %lt = icmp ult i64 %k, %type_id");
        ir.Line("  br i1 %lt, label %go_right, label %go_left");
        ir.Line("go_right:");
        ir.Line($"  %next_lo = add {SizeInt} %mid, 1");
        ir.Line("  br label %loop");
        ir.Line("go_left:");
        ir.Line("  br label %loop");
        ir.Line("found:");
        ir.Line("  ret ptr %ep");
        ir.Line("not_found:");
        ir.Line("  ret ptr null");
        ir.Line("}");
        ir.BlankLine();
    }
}
