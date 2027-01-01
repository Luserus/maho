using System;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Layout;

/// <summary>Resolved LLVM IR type representation together with target byte size, alignment, and semantic flags.</summary>
public sealed record LlvmTypeInfo(
    string LlvmType,
    int Size,
    int Align,
    bool IsZst = false,
    bool IsNever = false,
    bool IsFloat = false,
    bool IsSigned = false,
    bool IsPointerLike = false,
    bool IsSlice = false,
    bool IsDyn = false,
    bool IsTrait = false)
{
    /// <summary>Returns the zero-sized <c>void</c> descriptor (optionally flagged as diverging <c>Never</c>).</summary>
    public static LlvmTypeInfo Void(bool isNever = false) => new("void", 0, 1, IsZst: true, IsNever: isNever);
}

/// <summary>Resolved LLVM function signature (return type, parameter types, calling convention, and varargs flag).</summary>
public sealed record LlvmFuncSignature(
    LlvmTypeInfo ReturnType,
    LlvmTypeInfo[] ParamTypes,
    CallingConventionKind CallingConv = CallingConventionKind.Default,
    bool IsVarArgs = false);

/// <summary>
/// Resolves Eisho metadata tokens and <c>#Blobs</c> signatures into concrete LLVM types, sizes, and alignments
/// for the selected <see cref="TargetSpec"/>.
/// </summary>
public sealed class TargetLayoutEngine
{
    private readonly TargetSpec target;
    private readonly LoadedModule module;
    private readonly ModuleGraph? graph;
    private readonly HashSet<(LoadedModule, MetaToken)> activeTypes;

    public TargetSpec Target => target;

    public LlvmTypeInfo PtrType { get; }
    public LlvmTypeInfo SizeIntType { get; }
    public LlvmTypeInfo SliceType { get; }
    public LlvmTypeInfo DynType { get; }
    public LlvmTypeInfo OptionalPtrType { get; }

    private LlvmTypeInfo? cachedOptionalTagType;

    internal LlvmTypeInfo GetDiscriminantLlvmType(DiscriminantPrim prim) => prim switch
    {
        DiscriminantPrim.I8 => new("i8", 1, 1, IsSigned: true),
        DiscriminantPrim.U8 => new("i8", 1, 1, IsSigned: false),
        DiscriminantPrim.I16 => new("i16", 2, 2, IsSigned: true),
        DiscriminantPrim.U16 => new("i16", 2, 2, IsSigned: false),
        DiscriminantPrim.I32 => new("i32", 4, 4, IsSigned: true),
        DiscriminantPrim.U32 => new("i32", 4, 4, IsSigned: false),
        DiscriminantPrim.I64 => new("i64", 8, 8, IsSigned: true),
        DiscriminantPrim.U64 => new("i64", 8, 8, IsSigned: false),
        DiscriminantPrim.I128 => new("i128", 16, 16, IsSigned: true),
        DiscriminantPrim.U128 => new("i128", 16, 16, IsSigned: false),
        DiscriminantPrim.ISize => new(Target.SizeIntType, Target.PointerBytes, Target.PointerBytes, IsSigned: true),
        DiscriminantPrim.USize => new(Target.SizeIntType, Target.PointerBytes, Target.PointerBytes, IsSigned: false),
        DiscriminantPrim.Bool => new("i1", 1, 1, IsSigned: false),
        DiscriminantPrim.Char => new("i32", 4, 4, IsSigned: false),
        _ => new("i32", 4, 4, IsSigned: false)
    };

    internal LlvmTypeInfo GetOptionalTagType()
    {
        if (cachedOptionalTagType is { } cached)
            return cached;

        static DiscriminantPrim FindOptionalPrim(LoadedModule m)
        {
            var tds = m.Meta.TypeDefs;
            for (int i = 0; i < tds.Length; i++)
            {
                if (tds[i].TypeKind != TypeKind.Enum)
                    continue;
                string n = m.GetString(tds[i].NameStr);
                if (n is "Optional" or "Std::Optional")
                    return (DiscriminantPrim)tds[i].KindFlags;
            }
            return DiscriminantPrim.Default;
        }

        var prim = FindOptionalPrim(module);
        if (prim == DiscriminantPrim.Default && graph is not null)
        {
            foreach (var m in graph.AllModules)
            {
                if (ReferenceEquals(m, module)) continue;
                prim = FindOptionalPrim(m);
                if (prim != DiscriminantPrim.Default) break;
            }
        }

        cachedOptionalTagType = GetDiscriminantLlvmType(prim);
        return cachedOptionalTagType;
    }

    public TargetLayoutEngine(TargetSpec target, LoadedModule module, ModuleGraph? graph = null, HashSet<(LoadedModule, MetaToken)>? activeTypes = null)
    {
        this.target = target;
        this.module = module;
        this.graph = graph;
        this.activeTypes = activeTypes ?? new();
        int ptrBytes = target.PointerBytes;
        PtrType = new LlvmTypeInfo("ptr", ptrBytes, ptrBytes, IsPointerLike: true);
        SizeIntType = new LlvmTypeInfo(target.SizeIntType, ptrBytes, ptrBytes, IsSigned: false);
        SliceType = new LlvmTypeInfo($"{{ ptr, {target.SizeIntType} }}", ptrBytes * 2, ptrBytes, IsSlice: true);
        DynType = new LlvmTypeInfo("{ ptr, ptr }", ptrBytes * 2, ptrBytes, IsDyn: true);
        OptionalPtrType = new LlvmTypeInfo("{ i1, ptr }", ptrBytes * 2, ptrBytes);
    }

    /// <summary>Resolves a metadata type token into its target-specific <see cref="LlvmTypeInfo"/>.</summary>
    public LlvmTypeInfo ResolveToken(MetaToken token, IReadOnlyList<LlvmTypeInfo>? genericArgInfos = null)
    {
        if (token.IsNull)
            return LlvmTypeInfo.Void();

        if (!activeTypes.Add((module, token)))
            return PtrType;
        try
        {
            return ResolveTokenCore(token, genericArgInfos);
        }
        finally
        {
            activeTypes.Remove((module, token));
        }
    }

    private LlvmTypeInfo ResolveTokenCore(MetaToken token, IReadOnlyList<LlvmTypeInfo>? genericArgInfos = null)
    {

        if (graph is not null && graph.TryResolveIntrinsicOp(module, token, out uint gOpId))
        {
            var byId = TryMapIntrinsicType(gOpId);
            if (byId is not null)
                return byId;
        }
        else if (module.IntrinsicOpByTarget.TryGetValue(token, out uint opId))
        {
            var byId = TryMapIntrinsicType(opId);
            if (byId is not null)
                return byId;
        }

        // TypeSpec decoding (concrete generic/tuple/slice/pointer/array signatures).
        if (token.Table == TableId.TypeSpec && token.Row < module.Meta.TypeSpecs.Length)
        {
            uint blob = module.Meta.TypeSpecs[(int)token.Row].SignatureBlob;
            if (blob != 0)
                return ResolveBlobType(blob);
        }

        // Cross-module TypeRef resolution.
        if (token.Table == TableId.TypeRef && graph is not null && graph.TryResolveType(module, token, out var rt))
            return new TargetLayoutEngine(target, rt.Module, graph, activeTypes).ResolveToken(rt.Token, genericArgInfos);

        string name = module.GetTypeName(token);

        if (token.Table == TableId.TypeInst && token.Row < module.Meta.TypeInsts.Length)
        {
            var inst = module.Meta.TypeInsts[(int)token.Row];
            string defName = module.GetTypeName(inst.GenericType);
            if (defName is "Tuple" or "Std::Tuple" && IsEmptyTupleMangled(name))
                return LlvmTypeInfo.Void();
        }

        if (token.Table == TableId.TypeDef && token.Row < module.Meta.TypeDefs.Length)
        {
            var td = module.Meta.TypeDefs[(int)token.Row];
            if (td.TypeKind == TypeKind.Struct)
            {
                var fields = module.Meta.GetFieldsOfType((int)token.Row);
                if (fields.Length == 0)
                    return LlvmTypeInfo.Void();
                var fieldTypes = new List<LlvmTypeInfo>(fields.Length);
                int offset = 0;
                int maxAlign = 1;
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].Flags.HasFlag(VarFlags.Static))
                        continue;
                    var ft = ResolveBlobType(fields[i].TypeBlob, typeArgs: null, genericArgInfos: genericArgInfos);
                    if (ft.IsZst) continue;
                    int align = Math.Max(1, ft.Align);
                    offset = AlignUp(offset, align);
                    offset += ft.Size;
                    if (align > maxAlign) maxAlign = align;
                    fieldTypes.Add(ft);
                }
                if (fieldTypes.Count == 0)
                    return LlvmTypeInfo.Void();
                offset = AlignUp(offset, maxAlign);
                string body = string.Join(", ", fieldTypes.ConvertAll(f => f.LlvmType));
                return new LlvmTypeInfo($"{{ {body} }}", offset, maxAlign);
            }
            if (td.TypeKind == TypeKind.Enum)
            {
                var tagTy = GetDiscriminantLlvmType((DiscriminantPrim)td.KindFlags);
                if (name is "Optional" or "Std::Optional" && genericArgInfos is { Count: 1 })
                    return MakeTaggedPayloadLayout(genericArgInfos[0], tagTy);

                bool hasPayload = false;
                int payloadCount = 0;
                LlvmTypeInfo? singlePayloadType = null;
                int maxPayload = 0;
                int maxPayloadAlign = 1;
                var variants = module.Meta.GetVariantsOfType((int)token.Row);
                for (int i = 0; i < variants.Length; i++)
                {
                    var v = variants[i];
                    LlvmTypeInfo? pt = null;
                    if (v.VariantKind == VariantKind.EnumTuple && v.MemberCount > 0)
                    {
                        int start = (int)v.PayloadRef;
                        int count = v.MemberCount;
                        if (start >= 0 && start + count <= module.Meta.ParamDefs.Length)
                        {
                            if (count == 1)
                            {
                                pt = ResolveBlobType(module.Meta.ParamDefs[start].TypeBlob, typeArgs: null, genericArgInfos: genericArgInfos);
                            }
                            else
                            {
                                int vOff = 0;
                                int vAlign = 1;
                                for (int k = 0; k < count; k++)
                                {
                                    var ft = ResolveBlobType(module.Meta.ParamDefs[start + k].TypeBlob, typeArgs: null, genericArgInfos: genericArgInfos);
                                    if (ft.IsZst) continue;
                                    int a = Math.Max(1, ft.Align);
                                    vOff = AlignUp(vOff, a) + ft.Size;
                                    if (a > vAlign) vAlign = a;
                                }
                                pt = vOff == 0 ? LlvmTypeInfo.Void() : new LlvmTypeInfo($"[{AlignUp(vOff, vAlign)} x i8]", AlignUp(vOff, vAlign), vAlign);
                            }
                        }
                    }
                    else if (v.VariantKind == VariantKind.EnumStruct && v.MemberCount > 0)
                    {
                        int start = (int)v.PayloadRef;
                        int count = v.MemberCount;
                        if (start >= 0 && start + count <= module.Meta.FieldDefs.Length)
                        {
                            int vOff = 0;
                            int vAlign = 1;
                            for (int k = 0; k < count; k++)
                            {
                                var ft = ResolveBlobType(module.Meta.FieldDefs[start + k].TypeBlob, typeArgs: null, genericArgInfos: genericArgInfos);
                                if (ft.IsZst) continue;
                                int a = Math.Max(1, ft.Align);
                                vOff = AlignUp(vOff, a) + ft.Size;
                                if (a > vAlign) vAlign = a;
                            }
                            pt = vOff == 0 ? LlvmTypeInfo.Void() : new LlvmTypeInfo($"[{AlignUp(vOff, vAlign)} x i8]", AlignUp(vOff, vAlign), vAlign);
                        }
                    }
                    else if (v.VariantKind == VariantKind.UnionMember && v.PayloadRef != 0)
                    {
                        pt = ResolveBlobType(v.PayloadRef, typeArgs: null, genericArgInfos: genericArgInfos);
                    }

                    if (pt is { IsZst: false } validPt)
                    {
                        hasPayload = true;
                        payloadCount++;
                        singlePayloadType = validPt;
                        if (validPt.Size > maxPayload) maxPayload = validPt.Size;
                        if (validPt.Align > maxPayloadAlign) maxPayloadAlign = validPt.Align;
                    }
                    else if (v.VariantKind is VariantKind.EnumTuple or VariantKind.EnumStruct && v.MemberCount > 0)
                    {
                        hasPayload = true;
                        payloadCount++;
                    }
                }
                if (!hasPayload)
                    return tagTy;
                if (payloadCount == 1 && singlePayloadType is { } spt)
                    return MakeTaggedPayloadLayout(spt, tagTy);
                return MakeTaggedBufferLayout(tagTy, Math.Max(8, maxPayload), maxPayloadAlign);
            }
            if (td.TypeKind == TypeKind.Class)
                return PtrType;
            if (td.TypeKind == TypeKind.Trait)
                return new LlvmTypeInfo(DynType.LlvmType, DynType.Size, DynType.Align, IsDyn: true, IsTrait: true);
        }

        // Conservative fallback for opaque / unresolved types in Milestone 1-2.
        return PtrType;
    }

    /// <summary>Decodes a <c>#Blobs</c> type signature at <paramref name="blobOffset"/> into its LLVM type descriptor.</summary>
    public LlvmTypeInfo ResolveBlobType(uint blobOffset, IReadOnlyList<ResolvedTypeArg>? typeArgs = null, IReadOnlyList<LlvmTypeInfo>? genericArgInfos = null)
    {
        if (blobOffset == 0)
            return LlvmTypeInfo.Void();
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blobOffset);
            int pos = 0;
            return DecodeOne(sig, ref pos, typeArgs, genericArgInfos);
        }
        catch (InvalidDataException)
        {
            return PtrType;
        }
    }

    /// <summary>Computes the concrete LLVM layout of a lossless <see cref="ResolvedTypeArg"/>.</summary>
    public LlvmTypeInfo ResolveTypeArg(ResolvedTypeArg arg)
    {
        switch (arg.Kind)
        {
            case ResolvedTypeArgKind.Nominal:
            {
                var rt = arg.NominalType;
                return new TargetLayoutEngine(target, rt.Module, graph, activeTypes).ResolveToken(rt.Token);
            }
            case ResolvedTypeArgKind.Pointer:
            case ResolvedTypeArgKind.ManagedReference:
            case ResolvedTypeArgKind.Function:
                return PtrType;
            case ResolvedTypeArgKind.Slice:
                return SliceType;
            case ResolvedTypeArgKind.Dyn:
                return DynType;
            case ResolvedTypeArgKind.Reference:
            {
                var inner = ResolveTypeArg(arg.Element!);
                if (inner.IsSlice)
                    return SliceType;
                if (inner.IsTrait || inner.IsDyn)
                    return DynType;
                return PtrType;
            }
            case ResolvedTypeArgKind.Array:
            {
                if (arg.IsDependentArrayLength || arg.ArrayLength == 0)
                    return LlvmTypeInfo.Void();
                var elem = ResolveTypeArg(arg.Element!);
                if (elem.IsZst)
                    return LlvmTypeInfo.Void();
                return new LlvmTypeInfo($"[{arg.ArrayLength} x {elem.LlvmType}]", elem.Size * (int)arg.ArrayLength, elem.Align);
            }
            case ResolvedTypeArgKind.Tuple:
            {
                if (arg.Children.Length == 0)
                    return LlvmTypeInfo.Void();
                var elems = new List<LlvmTypeInfo>(arg.Children.Length);
                int offset = 0;
                int maxAlign = 1;
                for (int i = 0; i < arg.Children.Length; i++)
                {
                    var e = ResolveTypeArg(arg.Children[i]);
                    if (e.IsZst) continue;
                    int a = Math.Max(1, e.Align);
                    offset = AlignUp(offset, a) + e.Size;
                    if (a > maxAlign) maxAlign = a;
                    elems.Add(e);
                }
                if (elems.Count == 0)
                    return LlvmTypeInfo.Void();
                return new LlvmTypeInfo($"{{ {string.Join(", ", elems.ConvertAll(e => e.LlvmType))} }}", AlignUp(offset, maxAlign), maxAlign);
            }
            case ResolvedTypeArgKind.Optional:
                return MakeTaggedPayloadLayout(ResolveTypeArg(arg.Element!), GetOptionalTagType());
            case ResolvedTypeArgKind.Generic:
            {
                var bt = arg.NominalType;
                string baseName = bt.Module.GetTypeName(bt.Token);
                if (baseName is "Tuple" or "Std::Tuple" && arg.Children.Length == 0)
                    return LlvmTypeInfo.Void();
                if (baseName is "Slice" or "Std::Slice")
                    return SliceType;
                if (baseName is "Function" or "Std::Function")
                    return PtrType;
                LlvmTypeInfo[]? decodedArgs = arg.Children.Length > 0 ? new LlvmTypeInfo[arg.Children.Length] : null;
                for (int i = 0; i < arg.Children.Length; i++)
                    decodedArgs![i] = ResolveTypeArg(arg.Children[i]);
                return new TargetLayoutEngine(target, bt.Module, graph, activeTypes).ResolveToken(bt.Token, decodedArgs);
            }
            default:
                return PtrType;
        }
    }

    /// <summary>Extracts the pointee <see cref="LlvmTypeInfo"/> for pointer/reference/<c>Box</c>/<c>Ptr</c> signatures.</summary>
    public LlvmTypeInfo? ResolveBlobPointeeType(uint blobOffset, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        if (blobOffset == 0)
            return null;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blobOffset);
            int pos = 0;
            return DecodePointee(sig, ref pos, typeArgs);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Extracts the element <see cref="LlvmTypeInfo"/> for slice signatures.</summary>
    /// <summary> Resolves the element LLVM type of a fixed-size array (or ref/alias to array) type blob. </summary>
    public LlvmTypeInfo? ResolveBlobArrayElemType(uint blobOffset, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        if (blobOffset == 0)
            return null;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blobOffset);
            int pos = 0;
            if (pos >= sig.Length) return null;
            var tag = (TypeSigTag)sig[pos++];
            if (tag is TypeSigTag.Reference or TypeSigTag.StorageAlias)
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipOne(sig, ref pos);
                if (pos >= sig.Length) return null;
                tag = (TypeSigTag)sig[pos++];
            }
            if (tag == TypeSigTag.Array)
            {
                pos++; // lenKind
                _ = VarInt.ReadUInt32(sig, ref pos); // length
                return DecodeOne(sig, ref pos, typeArgs);
            }
        }
        catch (System.IO.InvalidDataException) { }
        return null;
    }

    public LlvmTypeInfo? ResolveBlobSliceElemType(uint blobOffset, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        if (blobOffset == 0)
            return null;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blobOffset);
            int pos = 0;
            if (pos >= sig.Length) return null;
            var tag = (TypeSigTag)sig[pos++];
            if (tag is TypeSigTag.Reference or TypeSigTag.StorageAlias)
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipOne(sig, ref pos);
                if (pos >= sig.Length) return null;
                tag = (TypeSigTag)sig[pos++];
            }
            if (tag == TypeSigTag.Slice)
                return DecodeOne(sig, ref pos, typeArgs);
            if (tag == TypeSigTag.Generic)
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                string bn = module.GetTypeName(baseTok);
                if (bn is "Slice" or "Std::Slice" && ac >= 1)
                    return DecodeOne(sig, ref pos, typeArgs);
            }
            if (tag is TypeSigTag.TypeVar or TypeSigTag.MethodVar)
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                if (typeArgs is not null && idx < (uint)typeArgs.Count)
                    return ResolveTypeArgSliceElem(typeArgs[(int)idx]);
            }
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private LlvmTypeInfo? ResolveTypeArgPointee(ResolvedTypeArg arg)
    {
        if (arg.Kind is ResolvedTypeArgKind.Pointer or ResolvedTypeArgKind.ManagedReference or ResolvedTypeArgKind.Reference)
            return ResolveTypeArg(arg.Element!);
        if (arg.Kind == ResolvedTypeArgKind.Generic && arg.Children.Length >= 1)
        {
            string bn = arg.NominalType.Module.GetTypeName(arg.NominalType.Token);
            if (bn is "Box" or "Std::Box" or "Ptr" or "Std::Ptr")
                return ResolveTypeArg(arg.Children[0]);
        }
        return null;
    }

    private LlvmTypeInfo? ResolveTypeArgSliceElem(ResolvedTypeArg arg)
    {
        if (arg.Kind == ResolvedTypeArgKind.Reference)
            arg = arg.Element!;
        if (arg.Kind == ResolvedTypeArgKind.Slice)
            return ResolveTypeArg(arg.Element!);
        if (arg.Kind == ResolvedTypeArgKind.Generic && arg.Children.Length >= 1)
        {
            string bn = arg.NominalType.Module.GetTypeName(arg.NominalType.Token);
            if (bn is "Slice" or "Std::Slice")
                return ResolveTypeArg(arg.Children[0]);
        }
        return null;
    }

    private LlvmTypeInfo? DecodePointee(ReadOnlySpan<byte> sig, ref int pos, IReadOnlyList<ResolvedTypeArg>? typeArgs)
    {
        if ((uint)pos >= (uint)sig.Length) return null;
        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Pointer:
            case TypeSigTag.ManagedReference:
                pos++;
                return DecodeOne(sig, ref pos, typeArgs);
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipOne(sig, ref pos);
                return DecodeOne(sig, ref pos, typeArgs);
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                string bn = module.GetTypeName(baseTok);
                if (bn is "Box" or "Std::Box" or "Ptr" or "Std::Ptr" && ac >= 1)
                    return DecodeOne(sig, ref pos, typeArgs);
                return null;
            }
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                if (typeArgs is not null && idx < (uint)typeArgs.Count)
                    return ResolveTypeArgPointee(typeArgs[(int)idx]);
                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>Extracts the pointee type from a function's return signature, if pointer-like.</summary>
    public LlvmTypeInfo? ResolveFuncReturnPointeeType(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        if (funcRow < 0 || funcRow >= module.Meta.FuncDefs.Length)
            return null;
        uint blob = module.Meta.FuncDefs[funcRow].SignatureBlob;
        if (blob == 0)
            return null;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            if (pos >= sig.Length || (TypeSigTag)sig[pos++] != TypeSigTag.Function)
                return null;
            pos++; // abi
            uint pc = VarInt.ReadUInt32(sig, ref pos);
            for (uint i = 0; i < pc; i++) SkipOne(sig, ref pos);
            return DecodePointee(sig, ref pos, typeArgs);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Maps parameter indices to their pointee types for pointer-like parameters.</summary>
    public Dictionary<uint, LlvmTypeInfo> ResolveFuncParamPointeeTypes(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        var result = new Dictionary<uint, LlvmTypeInfo>();
        if (funcRow < 0 || funcRow >= module.Meta.FuncDefs.Length)
            return result;
        uint blob = module.Meta.FuncDefs[funcRow].SignatureBlob;
        if (blob == 0)
            return result;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            if (pos >= sig.Length || (TypeSigTag)sig[pos++] != TypeSigTag.Function)
                return result;
            pos++; // abi
            uint pc = VarInt.ReadUInt32(sig, ref pos);
            for (uint i = 0; i < pc; i++)
            {
                int saved = pos;
                var pt = DecodePointee(sig, ref pos, typeArgs);
                if (pt is not null && !pt.IsZst)
                    result[i] = pt;
                pos = saved;
                SkipOne(sig, ref pos);
            }
        }
        catch (InvalidDataException) { }
        return result;
    }

    /// <summary>Extracts the element type from a function's return slice signature, if applicable.</summary>
    public LlvmTypeInfo? ResolveFuncReturnSliceElemType(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        if (funcRow < 0 || funcRow >= module.Meta.FuncDefs.Length)
            return null;
        uint blob = module.Meta.FuncDefs[funcRow].SignatureBlob;
        if (blob == 0)
            return null;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            if (pos >= sig.Length || (TypeSigTag)sig[pos++] != TypeSigTag.Function)
                return null;
            pos++; // abi
            uint pc = VarInt.ReadUInt32(sig, ref pos);
            for (uint i = 0; i < pc; i++) SkipOne(sig, ref pos);
            if (pos >= sig.Length) return null;
            var tag = (TypeSigTag)sig[pos++];
            if (tag is TypeSigTag.Reference or TypeSigTag.StorageAlias)
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipOne(sig, ref pos);
                if (pos >= sig.Length) return null;
                tag = (TypeSigTag)sig[pos++];
            }
            if (tag == TypeSigTag.Slice)
                return DecodeOne(sig, ref pos, typeArgs);
            if (tag == TypeSigTag.Generic)
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                if (module.GetTypeName(baseTok) is "Slice" or "Std::Slice" && ac >= 1)
                    return DecodeOne(sig, ref pos, typeArgs);
            }
            if (tag is TypeSigTag.TypeVar or TypeSigTag.MethodVar)
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                if (typeArgs is not null && idx < (uint)typeArgs.Count)
                    return ResolveTypeArgSliceElem(typeArgs[(int)idx]);
            }
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Returns parameter indices that pass a thin reference (<c>ptr</c>) directly.</summary>
    public HashSet<uint> GetThinRefParamIndices(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        var result = new HashSet<uint>();
        if (funcRow < 0 || funcRow >= module.Meta.FuncDefs.Length)
            return result;
        uint blob = module.Meta.FuncDefs[funcRow].SignatureBlob;
        if (blob == 0)
            return result;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            if (pos >= sig.Length || (TypeSigTag)sig[pos++] != TypeSigTag.Function)
                return result;
            pos++; // abi
            uint pc = VarInt.ReadUInt32(sig, ref pos);
            for (uint i = 0; i < pc; i++)
            {
                if ((uint)pos >= (uint)sig.Length) break;
                var tag = (TypeSigTag)sig[pos];
                if (tag is TypeSigTag.Reference or TypeSigTag.StorageAlias)
                {
                    var ty = DecodeOne(sig, ref pos, typeArgs);
                    if (ty.IsPointerLike)
                        result.Add(i);
                }
                else
                {
                    SkipOne(sig, ref pos);
                }
            }
        }
        catch (InvalidDataException) { }
        return result;
    }

    /// <summary>Decodes a <c>FuncDef</c> row's signature blob into a concrete <see cref="LlvmFuncSignature"/>.</summary>
    public LlvmFuncSignature ResolveFuncSignature(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        var fd = module.Meta.FuncDefs[funcRow];
        bool isVarArgs = fd.Flags.HasFlag(FuncFlags.VarArgs);
        if (fd.SignatureBlob == 0)
            return new LlvmFuncSignature(LlvmTypeInfo.Void(), [], fd.CallingConvention, isVarArgs);

        try
        {
            var sig = module.Meta.Blobs.GetBlob(fd.SignatureBlob);
            int pos = 0;
            var tag = (TypeSigTag)sig[pos++];
            if (tag != TypeSigTag.Function)
            {
                pos = 0;
                var retOnly = DecodeOne(sig, ref pos, typeArgs);
                return new LlvmFuncSignature(retOnly, [], fd.CallingConvention, isVarArgs);
            }

            var abi = (CallingConventionKind)sig[pos++];
            uint paramCount = VarInt.ReadUInt32(sig, ref pos);
            var paramTypes = new LlvmTypeInfo[paramCount];
            MetaToken ownerTok = fd.Owner.Table == TableId.TypeDef ? fd.Owner : MetaToken.Null;
            for (uint i = 0; i < paramCount; i++)
                paramTypes[i] = DecodeOne(sig, ref pos, typeArgs, ownerToken: ownerTok);
            // Instance methods owned by Str / Slice (or extensions targeting Str / Slice) receive `this&`
            // as a thin pointer to the { ptr, len } fat slice (matching IlLowerer's borrow.shared $0).
            // Free functions (like SliceWriteUninit(buf: T[] mut&, ...)) and non-receiver params pass { ptr, len } by value.
            if (!fd.Flags.HasFlag(FuncFlags.Static) &&
                fd.Flags.HasFlag(FuncFlags.HasBody) &&
                paramCount > 0 &&
                paramTypes[0].IsSlice &&
                IsStrOrSliceOwner(fd.Owner))
            {
                paramTypes[0] = PtrType;
            }
            var retType = DecodeOne(sig, ref pos, typeArgs, ownerToken: ownerTok);
            return new LlvmFuncSignature(retType, paramTypes, abi == CallingConventionKind.Default ? fd.CallingConvention : abi, isVarArgs);
        }
        catch (InvalidDataException)
        {
            return new LlvmFuncSignature(LlvmTypeInfo.Void(), [], fd.CallingConvention, isVarArgs);
        }
    }

    private bool IsStrOrSliceOwner(MetaToken owner)
    {
        string ownerName = owner.Table == TableId.TypeDef
            ? module.GetTypeName(owner)
            : (owner.Table == TableId.ExtensionDef && owner.Row < module.Meta.ExtensionDefs.Length
                ? module.GetTypeName(module.Meta.ExtensionDefs[(int)owner.Row].TargetTypeToken)
                : string.Empty);
        return ownerName is "Str" or "Slice" or "Std::Str" or "Std::Slice";
    }

    /// <summary>
    /// Computes LLVM parameter and return attributes for a <c>FuncDef</c> signature:
    /// safe thin references (<c>Reference</c> or safe <c>StorageAlias</c> lowered to <c>ptr</c>)
    /// receive <c>noundef nonnull</c>, plus <c>align A</c> / <c>dereferenceable(S)</c> when the pointee
    /// layout is concrete. Raw pointers, unsafe aliases, and fat aggregates never receive <c>nonnull</c>.
    /// </summary>
    public (string RetAttrs, string[] ParamAttrs) ResolveFuncLlvmAttrs(int funcRow, IReadOnlyList<ResolvedTypeArg>? typeArgs = null)
    {
        var fd = module.Meta.FuncDefs[funcRow];
        if (fd.SignatureBlob == 0)
            return (string.Empty, []);

        try
        {
            var sig = module.Meta.Blobs.GetBlob(fd.SignatureBlob);
            int pos = 0;
            var tag = (TypeSigTag)sig[pos++];
            if (tag != TypeSigTag.Function)
            {
                string retOnly = FormatSafeRefAttrs(sig, 0, typeArgs, MetaToken.Null, isStrOrSliceReceiver: false);
                return (retOnly, []);
            }

            pos++; // abi
            uint paramCount = VarInt.ReadUInt32(sig, ref pos);
            var paramAttrs = new string[paramCount];
            MetaToken ownerTok = fd.Owner.Table == TableId.TypeDef ? fd.Owner : MetaToken.Null;
            bool mayBeSliceReceiver =
                !fd.Flags.HasFlag(FuncFlags.Static) &&
                fd.Flags.HasFlag(FuncFlags.HasBody) &&
                IsStrOrSliceOwner(fd.Owner);

            for (uint i = 0; i < paramCount; i++)
            {
                int start = pos;
                SkipOne(sig, ref pos);
                paramAttrs[i] = FormatSafeRefAttrs(sig, start, typeArgs, ownerTok, isStrOrSliceReceiver: mayBeSliceReceiver && i == 0);
            }

            string retAttrs = FormatSafeRefAttrs(sig, pos, typeArgs, ownerTok, isStrOrSliceReceiver: false);
            return (retAttrs, paramAttrs);
        }
        catch (InvalidDataException)
        {
            return (string.Empty, []);
        }
    }

    private string FormatSafeRefAttrs(ReadOnlySpan<byte> sig, int startPos, IReadOnlyList<ResolvedTypeArg>? typeArgs, MetaToken ownerToken, bool isStrOrSliceReceiver)
    {
        int pos = startPos;
        while ((uint)pos < (uint)sig.Length)
        {
            var peek = (TypeSigTag)sig[pos];
            if (peek == TypeSigTag.Alias)
            {
                pos++;
                _ = VarInt.ReadUInt32(sig, ref pos);
                continue;
            }
            if (peek == TypeSigTag.Untagged)
            {
                pos++;
                continue;
            }
            break;
        }

        if ((uint)pos >= (uint)sig.Length)
            return string.Empty;

        var tag = (TypeSigTag)sig[pos++];
        if (tag is not (TypeSigTag.Reference or TypeSigTag.StorageAlias))
            return string.Empty;

        if ((uint)pos >= (uint)sig.Length)
            return string.Empty;

        byte flags = sig[pos++];
        // Unsafe pointer aliases (*T / **T) are raw pointers and may legally be null.
        if (tag == TypeSigTag.StorageAlias && (flags & 4) != 0)
            return string.Empty;
        if ((flags & 2) != 0)
            SkipOne(sig, ref pos); // lifetime

        int innerStart = pos;
        bool isConcrete = IsTypeSigConcrete(sig, ref pos, typeArgs);
        int decodePos = innerStart;
        var inner = DecodeOne(sig, ref decodePos, typeArgs, ownerToken: ownerToken);

        if (inner.IsSlice)
        {
            if (!isStrOrSliceReceiver)
                return string.Empty;
            string alignPart = SliceType.Align > 1 ? $" align {SliceType.Align}" : string.Empty;
            string derefPart = SliceType.Size > 0 ? $" dereferenceable({SliceType.Size})" : string.Empty;
            return $"noundef nonnull{alignPart}{derefPart}";
        }
        if (inner.IsTrait || inner.IsDyn)
            return string.Empty;

        if (!isConcrete)
            return "noundef nonnull";

        string res = "noundef nonnull";
        if (inner.Align > 1)
            res += $" align {inner.Align}";
        if (!inner.IsZst && inner.Size > 0)
            res += $" dereferenceable({inner.Size})";
        return res;
    }

    private static bool IsTypeSigConcrete(ReadOnlySpan<byte> sig, ref int pos, IReadOnlyList<ResolvedTypeArg>? typeArgs)
    {
        if ((uint)pos >= (uint)sig.Length)
            return false;

        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return true;
            case TypeSigTag.Pointer:
            case TypeSigTag.ManagedReference:
                pos++; // flags
                SkipOne(sig, ref pos);
                return true;
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0)
                    SkipOne(sig, ref pos);
                SkipOne(sig, ref pos);
                return true;
            }
            case TypeSigTag.Slice:
                SkipOne(sig, ref pos);
                return true;
            case TypeSigTag.Array:
                pos++; // lenKind
                _ = VarInt.ReadUInt32(sig, ref pos);
                return IsTypeSigConcrete(sig, ref pos, typeArgs);
            case TypeSigTag.Tuple:
            {
                uint count = VarInt.ReadUInt32(sig, ref pos);
                bool ok = true;
                for (uint i = 0; i < count; i++)
                    ok &= IsTypeSigConcrete(sig, ref pos, typeArgs);
                return ok;
            }
            case TypeSigTag.Generic:
            {
                _ = VarInt.ReadUInt32(sig, ref pos);
                uint argCount = VarInt.ReadUInt32(sig, ref pos);
                bool ok = true;
                for (uint i = 0; i < argCount; i++)
                    ok &= IsTypeSigConcrete(sig, ref pos, typeArgs);
                return ok;
            }
            case TypeSigTag.Function:
            {
                pos++; // abi
                uint paramCount = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < paramCount; i++)
                    SkipOne(sig, ref pos);
                SkipOne(sig, ref pos);
                return true;
            }
            case TypeSigTag.Dyn:
            {
                pos++; // flags
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++)
                    SkipOne(sig, ref pos);
                return true;
            }
            case TypeSigTag.LifetimeVar:
            {
                var lk = (LifetimeKind)sig[pos++];
                if (lk is LifetimeKind.Param or LifetimeKind.Elided)
                    _ = VarInt.ReadUInt32(sig, ref pos);
                return true;
            }
            case TypeSigTag.Literal:
            {
                pos++;
                uint len = VarInt.ReadUInt32(sig, ref pos);
                pos += (int)len;
                return true;
            }
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                return typeArgs is not null && idx < (uint)typeArgs.Count;
            }
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return IsTypeSigConcrete(sig, ref pos, typeArgs);
            case TypeSigTag.Untagged:
            case TypeSigTag.Optional:
                return IsTypeSigConcrete(sig, ref pos, typeArgs);
            case TypeSigTag.FieldVar:
            case TypeSigTag.DerivedSelf:
            case TypeSigTag.ConstExprRef:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return false;
            default:
                return false;
        }
    }

    private int GetOwnerGenericParamCount(MetaToken ownerToken)
    {
        if (ownerToken.Table == TableId.TypeDef && ownerToken.Row + 1 < (uint)module.Meta.TypeDefs.Length)
        {
            uint start = module.Meta.TypeDefs[(int)ownerToken.Row].FirstGenericParam;
            uint end = module.Meta.TypeDefs[(int)ownerToken.Row + 1].FirstGenericParam;
            return end > start ? (int)(end - start) : 0;
        }
        return 0;
    }

    private LlvmTypeInfo DecodeOne(ReadOnlySpan<byte> sig, ref int pos, IReadOnlyList<ResolvedTypeArg>? typeArgs = null, IReadOnlyList<LlvmTypeInfo>? genericArgInfos = null, MetaToken ownerToken = default)
    {
        if ((uint)pos >= (uint)sig.Length)
            return LlvmTypeInfo.Void();

        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
            {
                var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                if (!ownerToken.IsNull && tok == ownerToken && typeArgs is { Count: > 0 })
                {
                    int ownerGpCount = GetOwnerGenericParamCount(ownerToken);
                    int take = ownerGpCount > 0 && ownerGpCount < typeArgs.Count ? ownerGpCount : typeArgs.Count;
                    var ownerArgs = new LlvmTypeInfo[take];
                    for (int i = 0; i < take; i++)
                        ownerArgs[i] = ResolveTypeArg(typeArgs[i]);
                    return ResolveToken(tok, ownerArgs);
                }
                return ResolveToken(tok);
            }
            case TypeSigTag.Pointer:
            {
                pos++; // flags
                SkipOne(sig, ref pos);
                return PtrType;
            }
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0)
                    SkipOne(sig, ref pos); // lifetime
                var inner = DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
                // Unsafe pointer aliases (*T / **T) are always thin pointers; safe &T / &&T match Reference ABI.
                if (tag == TypeSigTag.StorageAlias && (flags & 4) != 0)
                    return PtrType;
                // Maho Str& and T[]& are fat slices { ptr, len }; Trait& / Trait mut& are dyn fat pointers { ptr, ptr }.
                if (inner.IsSlice)
                    return SliceType;
                if (inner.IsTrait || inner.IsDyn)
                    return DynType;
                return PtrType;
            }
            case TypeSigTag.ManagedReference:
            {
                pos++;
                SkipOne(sig, ref pos);
                return PtrType;
            }
            case TypeSigTag.Slice:
            {
                SkipOne(sig, ref pos);
                return SliceType;
            }
            case TypeSigTag.Array:
            {
                pos++; // lenKind
                uint len = VarInt.ReadUInt32(sig, ref pos);
                var elem = DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
                if (elem.IsZst || len == 0)
                    return LlvmTypeInfo.Void();
                return new LlvmTypeInfo($"[{len} x {elem.LlvmType}]", elem.Size * (int)len, elem.Align);
            }
            case TypeSigTag.Tuple:
            {
                uint count = VarInt.ReadUInt32(sig, ref pos);
                if (count == 0)
                    return LlvmTypeInfo.Void();
                var elems = new List<LlvmTypeInfo>((int)count);
                int offset = 0;
                int maxAlign = 1;
                for (uint i = 0; i < count; i++)
                {
                    var e = DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
                    if (e.IsZst) continue;
                    int a = Math.Max(1, e.Align);
                    offset = AlignUp(offset, a) + e.Size;
                    if (a > maxAlign) maxAlign = a;
                    elems.Add(e);
                }
                if (elems.Count == 0)
                    return LlvmTypeInfo.Void();
                return new LlvmTypeInfo($"{{ {string.Join(", ", elems.ConvertAll(e => e.LlvmType))} }}", AlignUp(offset, maxAlign), maxAlign);
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint argCount = VarInt.ReadUInt32(sig, ref pos);
                LlvmTypeInfo[]? decodedArgs = argCount > 0 ? new LlvmTypeInfo[argCount] : null;
                for (uint i = 0; i < argCount; i++)
                {
                    var argTy = DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
                    decodedArgs![i] = argTy;
                }
                string baseName = module.GetTypeName(baseTok);
                if (baseName is "Tuple" or "Std::Tuple")
                {
                    if (argCount == 0)
                        return LlvmTypeInfo.Void();
                    if (argCount == 1 && decodedArgs![0].LlvmType.StartsWith("{ ") && decodedArgs[0].LlvmType.EndsWith(" }"))
                        return decodedArgs[0];
                    var nonZst = new List<LlvmTypeInfo>(decodedArgs!.Length);
                    int tOff = 0;
                    int tAlign = 1;
                    foreach (var e in decodedArgs)
                    {
                        if (e.IsZst) continue;
                        int a = Math.Max(1, e.Align);
                        tOff = AlignUp(tOff, a) + e.Size;
                        if (a > tAlign) tAlign = a;
                        nonZst.Add(e);
                    }
                    if (nonZst.Count == 0)
                        return LlvmTypeInfo.Void();
                    return new LlvmTypeInfo($"{{ {string.Join(", ", nonZst.ConvertAll(e => e.LlvmType))} }}", AlignUp(tOff, tAlign), tAlign);
                }
                if (baseName is "Slice" or "Std::Slice")
                    return SliceType;
                if (baseName is "Function" or "Std::Function")
                    return PtrType;
                return ResolveToken(baseTok, decodedArgs);
            }
            case TypeSigTag.Function:
            {
                pos++; // abi
                uint paramCount = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < paramCount; i++)
                    SkipOne(sig, ref pos);
                SkipOne(sig, ref pos);
                return PtrType;
            }
            case TypeSigTag.LifetimeVar:
            {
                var lk = (LifetimeKind)sig[pos++];
                if (lk is LifetimeKind.Param or LifetimeKind.Elided)
                    _ = VarInt.ReadUInt32(sig, ref pos);
                return LlvmTypeInfo.Void();
            }
            case TypeSigTag.TypeVar:
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                if (genericArgInfos is not null && idx < (uint)genericArgInfos.Count)
                    return genericArgInfos[(int)idx];
                if (typeArgs is not null && idx < (uint)typeArgs.Count)
                    return ResolveTypeArg(typeArgs[(int)idx]);
                return PtrType;
            }
            case TypeSigTag.MethodVar:
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                uint combined = (uint)GetOwnerGenericParamCount(ownerToken) + idx;
                if (genericArgInfos is not null && combined < (uint)genericArgInfos.Count)
                    return genericArgInfos[(int)combined];
                if (typeArgs is not null && combined < (uint)typeArgs.Count)
                    return ResolveTypeArg(typeArgs[(int)combined]);
                if (genericArgInfos is not null && idx < (uint)genericArgInfos.Count)
                    return genericArgInfos[(int)idx];
                if (typeArgs is not null && idx < (uint)typeArgs.Count)
                    return ResolveTypeArg(typeArgs[(int)idx]);
                return PtrType;
            }
            case TypeSigTag.FieldVar:
            case TypeSigTag.DerivedSelf:
            case TypeSigTag.ConstExprRef:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return PtrType;
            case TypeSigTag.Literal:
            {
                pos++; // literal kind
                uint len = VarInt.ReadUInt32(sig, ref pos);
                pos += (int)len;
                return LlvmTypeInfo.Void();
            }
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
            case TypeSigTag.Untagged:
                return DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken);
            case TypeSigTag.Dyn:
            {
                pos++; // flags
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++)
                    SkipOne(sig, ref pos);
                return DynType;
            }
            case TypeSigTag.Optional:
                return MakeTaggedPayloadLayout(DecodeOne(sig, ref pos, typeArgs, genericArgInfos, ownerToken), GetOptionalTagType());
            default:
                return PtrType;
        }
    }

    internal static LlvmTypeInfo MakeTaggedBufferLayout(LlvmTypeInfo tagTy, int payloadSize, int payloadAlign)
    {
        int pAlign = payloadAlign >= 8 ? 8 : (payloadAlign >= 4 ? 4 : (payloadAlign >= 2 ? 2 : 1));
        int tAlign = Math.Max(1, tagTy.Align);
        int align = Math.Max(tAlign, pAlign);
        int payOff = AlignUp(tagTy.Size, pAlign);
        int paddedPayload = AlignUp(Math.Max(pAlign, payloadSize), pAlign);
        int unitCount = paddedPayload / pAlign;
        string unitTy = pAlign switch
        {
            8 => "i64",
            4 => "i32",
            2 => "i16",
            _ => "i8"
        };
        return new LlvmTypeInfo($"{{ {tagTy.LlvmType}, [{unitCount} x {unitTy}] }}", AlignUp(payOff + paddedPayload, align), align);
    }

    internal static LlvmTypeInfo MakeTaggedPayloadLayout(LlvmTypeInfo elem, LlvmTypeInfo tagTy)
    {
        int tAlign = Math.Max(1, tagTy.Align);
        if (!elem.IsZst && elem.Size > 0 &&
            (elem.LlvmType is "i1" or "i8" or "i16" or "i32" or "i64" or "float" or "double" or "ptr"))
        {
            int eAlign = Math.Max(1, elem.Align);
            int align = Math.Max(tAlign, eAlign);
            int payOff = AlignUp(tagTy.Size, eAlign);
            return new LlvmTypeInfo($"{{ {tagTy.LlvmType}, {elem.LlvmType} }}", AlignUp(payOff + elem.Size, align), align);
        }
        int rawSize = elem.IsZst ? 0 : elem.Size;
        int rawAlign = elem.IsZst ? 1 : Math.Max(1, elem.Align);
        return MakeTaggedBufferLayout(tagTy, Math.Max(8, rawSize), rawAlign);
    }

    private static void SkipOne(ReadOnlySpan<byte> sig, ref int pos)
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
                SkipOne(sig, ref pos);
                break;
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipOne(sig, ref pos);
                SkipOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Slice:
            case TypeSigTag.Optional:
            case TypeSigTag.Untagged:
                SkipOne(sig, ref pos);
                break;
            case TypeSigTag.Array:
                pos++;
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipOne(sig, ref pos);
                break;
            case TypeSigTag.Tuple:
            case TypeSigTag.Union:
            {
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++) SkipOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Dyn:
            {
                pos++;
                uint c = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < c; i++) SkipOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Function:
            {
                pos++;
                uint pc = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < pc; i++) SkipOne(sig, ref pos);
                SkipOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Generic:
            {
                _ = VarInt.ReadUInt32(sig, ref pos);
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < ac; i++) SkipOne(sig, ref pos);
                break;
            }
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipOne(sig, ref pos);
                break;
            case TypeSigTag.Literal:
            {
                pos++; // literal kind
                uint len = VarInt.ReadUInt32(sig, ref pos);
                pos += (int)len;
                break;
            }
            default:
                break;
        }
    }

    private LlvmTypeInfo? TryMapIntrinsicType(uint opId) => opId switch
    {
        EilIntrinsicOps.TypeNever => LlvmTypeInfo.Void(isNever: true),
        EilIntrinsicOps.TypeBool => new LlvmTypeInfo("i1", 1, 1),
        EilIntrinsicOps.TypeI8 => new LlvmTypeInfo("i8", 1, 1, IsSigned: true),
        EilIntrinsicOps.TypeU8 => new LlvmTypeInfo("i8", 1, 1, IsSigned: false),
        EilIntrinsicOps.TypeI16 => new LlvmTypeInfo("i16", 2, 2, IsSigned: true),
        EilIntrinsicOps.TypeU16 => new LlvmTypeInfo("i16", 2, 2, IsSigned: false),
        EilIntrinsicOps.TypeI32 => new LlvmTypeInfo("i32", 4, 4, IsSigned: true),
        EilIntrinsicOps.TypeU32 => new LlvmTypeInfo("i32", 4, 4, IsSigned: false),
        EilIntrinsicOps.TypeChar => new LlvmTypeInfo("i32", 4, 4, IsSigned: false),
        EilIntrinsicOps.TypeI64 => new LlvmTypeInfo("i64", 8, 8, IsSigned: true),
        EilIntrinsicOps.TypeU64 => new LlvmTypeInfo("i64", 8, 8, IsSigned: false),
        EilIntrinsicOps.TypeI128 => new LlvmTypeInfo("i128", 16, 16, IsSigned: true),
        EilIntrinsicOps.TypeU128 => new LlvmTypeInfo("i128", 16, 16, IsSigned: false),
        EilIntrinsicOps.TypeISize => new LlvmTypeInfo(target.SizeIntType, target.PointerBytes, target.PointerBytes, IsSigned: true),
        EilIntrinsicOps.TypeUSize => SizeIntType,
        EilIntrinsicOps.TypeF16 => new LlvmTypeInfo("half", 2, 2, IsFloat: true),
        EilIntrinsicOps.TypeF32 => new LlvmTypeInfo("float", 4, 4, IsFloat: true),
        EilIntrinsicOps.TypeF64 => new LlvmTypeInfo("double", 8, 8, IsFloat: true),
        EilIntrinsicOps.TypeF128 => new LlvmTypeInfo("fp128", 16, 16, IsFloat: true),
        EilIntrinsicOps.TypeStr => SliceType,
        EilIntrinsicOps.TypeSlice => SliceType,
        _ => null
    };

    private static bool IsEmptyTupleMangled(string mangled)
        => mangled.EndsWith("TupleIE", StringComparison.Ordinal) || mangled is "()" or "Unit" or "Tuple<>";

    public static int AlignUp(int value, int align)
        => align <= 1 ? value : (value + align - 1) & ~(align - 1);
}
