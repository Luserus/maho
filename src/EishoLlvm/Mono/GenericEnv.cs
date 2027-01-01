using System;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Mono;

/// <summary>
/// Concrete per-instantiation generic type argument environment for a specialized function body.
/// Decodes <c>MethodSpec.InstantiationBlob</c> losslessly with substitution of parent <c>!T0..</c> / <c>!M0..</c> parameters.
/// </summary>
public sealed class GenericEnv
{
    public ResolvedTypeArg[] TypeArgs { get; }
    public EilMangleArg[] MangleArgs { get; }
    public string LlvmSuffix { get; }
    public int OwnerGenericParamCount { get; init; }

    public bool IsEmpty => TypeArgs.Length == 0;

    public GenericEnv(ResolvedTypeArg[] typeArgs)
    {
        TypeArgs = typeArgs;
        if (typeArgs.Length == 0)
        {
            MangleArgs = [];
            LlvmSuffix = string.Empty;
        }
        else
        {
            MangleArgs = new EilMangleArg[typeArgs.Length];
            for (int i = 0; i < typeArgs.Length; i++)
                MangleArgs[i] = typeArgs[i].ToMangleArg();
            // Produces exact Itanium-style "I<len-prefixed-type-args>E" (no hash truncation, preserves namespaces and wrappers).
            string full = EilMangler.Mangle([], MangleArgs);
            LlvmSuffix = full[2..]; // strip leading "_E" so it appends directly as valid EilMangler syntax
        }
    }

    public GenericEnv(ResolvedType[] typeArgs)
        : this(Array.ConvertAll(typeArgs, ResolvedTypeArg.Nominal))
    {
    }

    /// <summary>Appends this instantiation's exact <see cref="EilMangler"/> generic argument suffix to <paramref name="baseLlvmName"/>.</summary>
    public string FormatMangled(string baseLlvmName) => baseLlvmName + LlvmSuffix;

    /// <summary>
    /// Decodes a <c>MethodSpec</c>'s <c>InstantiationBlob</c> into a concrete <see cref="GenericEnv"/>,
    /// substituting any <c>TypeVar</c> / <c>MethodVar</c> indices from <paramref name="parentEnv"/>.
    /// Returns <c>null</c> if the token is not a <c>MethodSpec</c> or if no arguments are concrete.
    /// </summary>
    public static GenericEnv? DecodeMethodSpec(
        LoadedModule module,
        ModuleGraph? graph,
        MetaToken methodSpecTok,
        GenericEnv? parentEnv)
    {
        if (methodSpecTok.Table != TableId.MethodSpec || methodSpecTok.Row >= module.Meta.MethodSpecs.Length)
            return null;
        if (graph is null)
            return null;

        uint blob = module.Meta.MethodSpecs[(int)methodSpecTok.Row].InstantiationBlob;
        if (blob == 0)
            return null;

        var args = new List<ResolvedTypeArg>();
        bool anyConcrete = false;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            while (pos < sig.Length)
            {
                if (TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var arg))
                {
                    args.Add(arg);
                    anyConcrete = true;
                }
                else
                {
                    // Stop keeping a half-bound env if an argument couldn't be resolved concretely.
                    return null;
                }
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }

        int ownerGpCount = 0;
        var methodTok = module.Meta.MethodSpecs[(int)methodSpecTok.Row].MethodToken;
        if (methodTok.Table == TableId.FuncDef && methodTok.Row < module.Meta.FuncDefs.Length)
        {
            var ownerTok = module.Meta.FuncDefs[(int)methodTok.Row].Owner;
            if (ownerTok.Table == TableId.TypeDef && ownerTok.Row + 1 < (uint)module.Meta.TypeDefs.Length)
            {
                uint start = module.Meta.TypeDefs[(int)ownerTok.Row].FirstGenericParam;
                uint end = module.Meta.TypeDefs[(int)ownerTok.Row + 1].FirstGenericParam;
                if (end > start)
                    ownerGpCount = (int)(end - start);
            }
        }

        return anyConcrete && args.Count > 0 ? new GenericEnv([.. args]) { OwnerGenericParamCount = ownerGpCount } : null;
    }

    /// <summary>
    /// Decodes a single EIL type signature from <paramref name="sig"/> at <paramref name="pos"/> into a lossless
    /// <see cref="ResolvedTypeArg"/>, substituting any <c>TypeVar</c> / <c>MethodVar</c> indices from <paramref name="parentEnv"/>.
    /// </summary>
    internal static bool TryDecodeOne(
        LoadedModule module,
        ModuleGraph graph,
        ReadOnlySpan<byte> sig,
        ref int pos,
        GenericEnv? parentEnv,
        out ResolvedTypeArg resolved)
    {
        resolved = null!;
        if ((uint)pos >= (uint)sig.Length)
            return false;

        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
                {
                    var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                    if (!graph.TryResolveType(module, tok, out var rt))
                        return false;
                    resolved = ResolvedTypeArg.Nominal(rt);
                    return true;
                }
            case TypeSigTag.TypeVar:
                {
                    uint idx = VarInt.ReadUInt32(sig, ref pos);
                    if (parentEnv is not null && idx < (uint)parentEnv.TypeArgs.Length)
                    {
                        resolved = parentEnv.TypeArgs[idx];
                        return true;
                    }
                    return false;
                }
            case TypeSigTag.MethodVar:
                {
                    uint idx = VarInt.ReadUInt32(sig, ref pos);
                    if (parentEnv is not null)
                    {
                        uint combined = (uint)Math.Max(0, parentEnv.OwnerGenericParamCount) + idx;
                        if (combined < (uint)parentEnv.TypeArgs.Length)
                        {
                            resolved = parentEnv.TypeArgs[combined];
                            return true;
                        }
                        if (idx < (uint)parentEnv.TypeArgs.Length)
                        {
                            resolved = parentEnv.TypeArgs[idx];
                            return true;
                        }
                    }
                    return false;
                }
            case TypeSigTag.Generic:
                {
                    var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                    uint ac = VarInt.ReadUInt32(sig, ref pos);
                    if (!graph.TryResolveType(module, baseTok, out var baseType))
                    {
                        for (uint i = 0; i < ac; i++)
                            SkipTypeSig(sig, ref pos);
                        return false;
                    }
                    var gArgs = ac > 0 ? new ResolvedTypeArg[ac] : [];
                    bool ok = true;
                    for (uint i = 0; i < ac; i++)
                    {
                        if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var ga))
                            ok = false;
                        else
                            gArgs[i] = ga;
                    }
                    if (!ok) return false;
                    resolved = ResolvedTypeArg.Generic(baseType, gArgs);
                    return true;
                }
            case TypeSigTag.Pointer:
                {
                    byte flags = sig[pos++];
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.Pointer(elem, isMutable: (flags & 1) != 0);
                    return true;
                }
            case TypeSigTag.ManagedReference:
                {
                    byte flags = sig[pos++];
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.ManagedReference(elem, isMutable: (flags & 1) != 0);
                    return true;
                }
            case TypeSigTag.Reference:
                {
                    byte flags = sig[pos++];
                    if ((flags & 2) != 0) SkipTypeSig(sig, ref pos);
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.Reference(elem, isMutable: (flags & 1) != 0);
                    return true;
                }
            case TypeSigTag.StorageAlias:
                {
                    byte flags = sig[pos++];
                    if ((flags & 2) != 0) SkipTypeSig(sig, ref pos);
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = (flags & 4) != 0
                        ? ResolvedTypeArg.Pointer(elem, isMutable: (flags & 1) != 0)
                        : ResolvedTypeArg.Reference(elem, isMutable: (flags & 1) != 0);
                    return true;
                }
            case TypeSigTag.Slice:
                {
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.Slice(elem);
                    return true;
                }
            case TypeSigTag.Optional:
                {
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.Optional(elem);
                    return true;
                }
            case TypeSigTag.Array:
                {
                    byte lenKind = sig[pos++];
                    uint len = VarInt.ReadUInt32(sig, ref pos);
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var elem))
                        return false;
                    resolved = ResolvedTypeArg.Array(elem, len, isDependent: lenKind != 0);
                    return true;
                }
            case TypeSigTag.Tuple:
                {
                    uint count = VarInt.ReadUInt32(sig, ref pos);
                    var elems = count > 0 ? new ResolvedTypeArg[count] : [];
                    bool ok = true;
                    for (uint i = 0; i < count; i++)
                    {
                        if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var e))
                            ok = false;
                        else
                            elems[i] = e;
                    }
                    if (!ok) return false;
                    resolved = ResolvedTypeArg.Tuple(elems);
                    return true;
                }
            case TypeSigTag.Union:
                {
                    uint count = VarInt.ReadUInt32(sig, ref pos);
                    var elems = count > 0 ? new ResolvedTypeArg[count] : [];
                    bool ok = true;
                    for (uint i = 0; i < count; i++)
                    {
                        if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var e))
                            ok = false;
                        else
                            elems[i] = e;
                    }
                    if (!ok) return false;
                    resolved = ResolvedTypeArg.Union(elems);
                    return true;
                }
            case TypeSigTag.Dyn:
                {
                    byte flags = sig[pos++];
                    uint count = VarInt.ReadUInt32(sig, ref pos);
                    var traits = count > 0 ? new ResolvedTypeArg[count] : [];
                    bool ok = true;
                    for (uint i = 0; i < count; i++)
                    {
                        if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var t))
                            ok = false;
                        else
                            traits[i] = t;
                    }
                    if (!ok) return false;
                    resolved = ResolvedTypeArg.Dyn(traits, isExplicit: (flags & 1) != 0);
                    return true;
                }
            case TypeSigTag.Function:
                {
                    var abi = (CallingConventionKind)sig[pos++];
                    uint paramCount = VarInt.ReadUInt32(sig, ref pos);
                    var ps = paramCount > 0 ? new ResolvedTypeArg[paramCount] : [];
                    bool ok = true;
                    for (uint i = 0; i < paramCount; i++)
                    {
                        if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var p))
                            ok = false;
                        else
                            ps[i] = p;
                    }
                    if (!TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var ret) || !ok)
                        return false;
                    resolved = ResolvedTypeArg.Function(abi, ps, ret);
                    return true;
                }
            case TypeSigTag.Untagged:
                return TryDecodeOne(module, graph, sig, ref pos, parentEnv, out resolved);
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return TryDecodeOne(module, graph, sig, ref pos, parentEnv, out resolved);
            case TypeSigTag.LifetimeVar:
                {
                    var lk = (LifetimeKind)sig[pos++];
                    if (lk is LifetimeKind.Param or LifetimeKind.Elided)
                        _ = VarInt.ReadUInt32(sig, ref pos);
                    // Lifetimes are erased/zero-sized at LLVM lowering time; preserve slot so enclosing generic args still decode.
                    resolved = ResolvedTypeArg.Tuple([]);
                    return true;
                }
            case TypeSigTag.ConstExprRef:
                {
                    uint row = VarInt.ReadUInt32(sig, ref pos);
                    resolved = ResolvedTypeArg.Literal(0, row.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return true;
                }
            case TypeSigTag.Literal:
                {
                    byte litKind = sig[pos++];
                    uint len = VarInt.ReadUInt32(sig, ref pos);
                    if (pos + len > sig.Length)
                        return false;
                    string rawText = System.Text.Encoding.UTF8.GetString(sig.Slice(pos, (int)len));
                    pos += (int)len;
                    resolved = ResolvedTypeArg.Literal(litKind, rawText);
                    return true;
                }
            default:
                SkipTypeSig(sig, ref pos);
                return false;
        }
    }

    internal static void SkipTypeSig(ReadOnlySpan<byte> sig, ref int pos)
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
                SkipTypeSig(sig, ref pos);
                break;
            case TypeSigTag.Reference:
            case TypeSigTag.StorageAlias:
                {
                    byte flags = sig[pos++];
                    if ((flags & 2) != 0) SkipTypeSig(sig, ref pos);
                    SkipTypeSig(sig, ref pos);
                    break;
                }
            case TypeSigTag.Slice:
            case TypeSigTag.Optional:
            case TypeSigTag.Untagged:
                SkipTypeSig(sig, ref pos);
                break;
            case TypeSigTag.Array:
                pos++;
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipTypeSig(sig, ref pos);
                break;
            case TypeSigTag.Tuple:
            case TypeSigTag.Union:
                {
                    uint c = VarInt.ReadUInt32(sig, ref pos);
                    for (uint i = 0; i < c; i++) SkipTypeSig(sig, ref pos);
                    break;
                }
            case TypeSigTag.Dyn:
                {
                    pos++;
                    uint c = VarInt.ReadUInt32(sig, ref pos);
                    for (uint i = 0; i < c; i++) SkipTypeSig(sig, ref pos);
                    break;
                }
            case TypeSigTag.Function:
                {
                    pos++;
                    uint pc = VarInt.ReadUInt32(sig, ref pos);
                    for (uint i = 0; i < pc; i++) SkipTypeSig(sig, ref pos);
                    SkipTypeSig(sig, ref pos);
                    break;
                }
            case TypeSigTag.Generic:
                {
                    _ = VarInt.ReadUInt32(sig, ref pos);
                    uint ac = VarInt.ReadUInt32(sig, ref pos);
                    for (uint i = 0; i < ac; i++) SkipTypeSig(sig, ref pos);
                    break;
                }
            case TypeSigTag.Alias:
            case TypeSigTag.Conformance:
            case TypeSigTag.PackIndex:
                if (tag == TypeSigTag.Alias)
                {
                    _ = VarInt.ReadUInt32(sig, ref pos);
                    SkipTypeSig(sig, ref pos);
                }
                else
                {
                    SkipTypeSig(sig, ref pos);
                    _ = VarInt.ReadUInt32(sig, ref pos);
                }
                break;
            case TypeSigTag.Projection:
                SkipTypeSig(sig, ref pos);
                SkipTypeSig(sig, ref pos);
                _ = VarInt.ReadUInt32(sig, ref pos);
                break;
            case TypeSigTag.Literal:
                {
                    pos++; // literal kind
                    uint len = VarInt.ReadUInt32(sig, ref pos);
                    pos += (int)len;
                    break;
                }
        }
    }

    /// <summary>
    /// Computes exact <c>(size, align)</c> for <c>StdCore.Metadata.SizeOf/AlignOf</c> on <c>TypeArgs[0]</c>.
    /// </summary>
    public bool TryGetMetadataSizeAlign(TargetSpec target, ModuleGraph? graph, out int size, out int align)
    {
        size = target.PointerBytes;
        align = target.PointerBytes;
        if (TypeArgs.Length == 0)
            return false;
        var arg = TypeArgs[0];
        var anchorMod = arg.TryGetBaseNominal(out var baseNom) ? baseNom.Module : null;
        if (anchorMod is null && graph is not null)
        {
            foreach (var m in graph.AllModules)
            {
                anchorMod = m;
                break;
            }
        }
        if (anchorMod is null)
            return false;
        var layout = new TargetLayoutEngine(target, anchorMod, graph);
        var info = layout.ResolveTypeArg(arg);
        size = info.IsZst ? 0 : info.Size;
        align = Math.Max(1, info.Align);
        return true;
    }

    /// <summary>
    /// Attempts to statically resolve a generic trait-bound method call (e.g. <c>Allocator.Allocate</c>,
    /// <c>Hashable.Hash</c>, <c>Equatable.Equals</c>) to a concrete method on a type argument in this environment.
    /// </summary>
    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, out ResolvedFunc concrete)
        => TryResolveTraitMethod(traitMethod, graph: null, out concrete, out _);

    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, ModuleGraph? graph, out ResolvedFunc concrete)
        => TryResolveTraitMethod(traitMethod, graph, out concrete, out _);

    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, ModuleGraph? graph, out ResolvedFunc concrete, out GenericEnv? concreteEnv)
        => TryResolveTraitMethod(traitMethod, graph, receiverHint: null, out concrete, out concreteEnv);

    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, ModuleGraph? graph, ResolvedTypeArg? receiverHint, out ResolvedFunc concrete, out GenericEnv? concreteEnv)
    {
        concrete = default;
        concreteEnv = null;

        string methodName = traitMethod.Module.GetString(traitMethod.Row.NameStr);
        string traitName = traitMethod.Row.Owner.Table == TableId.TypeDef
            ? traitMethod.Module.GetTypeName(traitMethod.Row.Owner)
            : string.Empty;

        // Prefer the exact concrete receiver field/variable type when known (disambiguates Range<NUInt, Index<NUInt, true>>).
        if (receiverHint is not null &&
            receiverHint.TryGetBaseNominal(out var hintNom) &&
            TryFindConcreteMethod(hintNom, methodName, graph, receiverHint, out concrete))
        {
            if (receiverHint.Kind == ResolvedTypeArgKind.Generic && receiverHint.Children.Length > 0)
                concreteEnv = new GenericEnv(receiverHint.Children);
            return true;
        }

        if (TypeArgs.Length == 0)
            return false;

        // Check in priority order: allocator methods search from last arg backwards (T, [V], A),
        // hash/eq/copy/drop methods search from first arg forwards.
        bool searchFromEnd = traitName is "Allocator" || methodName is "Allocate" or "Deallocate" or "Reallocate";
        if (searchFromEnd)
        {
            for (int i = TypeArgs.Length - 1; i >= 0; i--)
            {
                if (TypeArgs[i].TryGetBaseNominal(out var nom) && TryFindConcreteMethod(nom, methodName, graph, TypeArgs[i], out concrete))
                {
                    if (TypeArgs[i].Kind == ResolvedTypeArgKind.Generic && TypeArgs[i].Children.Length > 0)
                        concreteEnv = new GenericEnv(TypeArgs[i].Children);
                    return true;
                }
            }
        }
        else
        {
            for (int i = 0; i < TypeArgs.Length; i++)
            {
                if (TypeArgs[i].TryGetBaseNominal(out var nom) && TryFindConcreteMethod(nom, methodName, graph, TypeArgs[i], out concrete))
                {
                    if (TypeArgs[i].Kind == ResolvedTypeArgKind.Generic && TypeArgs[i].Children.Length > 0)
                        concreteEnv = new GenericEnv(TypeArgs[i].Children);
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool TryFindConcreteMethod(ResolvedType concreteType, string methodName, ModuleGraph? graph, out ResolvedFunc concrete)
        => TryFindConcreteMethod(concreteType, methodName, graph, concreteArg: null, out concrete);

    internal static bool TryFindConcreteMethod(ResolvedType concreteType, string methodName, ModuleGraph? graph, ResolvedTypeArg? concreteArg, out ResolvedFunc concrete)
    {
        concrete = default;
        if (concreteType.Row.TypeKind == TypeKind.Trait)
            return false;
        if (concreteType.Module.MethodRowsByOwnerName.TryGetValue((concreteType.TypeRow, methodName), out var rows) && rows.Count > 0)
        {
            // Prefer a method with an actual body if multiple overloads exist.
            foreach (int r in rows)
            {
                if (concreteType.Module.TryGetBody(r, out var body) && body is not null)
                {
                    concrete = new ResolvedFunc(concreteType.Module, r);
                    return true;
                }
            }
            concrete = new ResolvedFunc(concreteType.Module, rows[0]);
            return true;
        }
        if (graph is not null)
        {
            string typeName = concreteType.Module.GetTypeName(concreteType.Token);
            if (!string.IsNullOrEmpty(typeName))
            {
                int fallbackModIdx = -1;
                int fallbackRow = -1;
                LoadedModule? fallbackMod = null;
                foreach (var mod in graph.AllModules)
                {
                    if (mod.ExtensionMethodsByTargetName.TryGetValue((typeName, methodName), out var extRows) && extRows.Count > 0)
                    {
                        foreach (int r in extRows)
                        {
                            var fd = mod.Meta.FuncDefs[r];
                            bool exactMatch = concreteArg is null || fd.Owner.Table != TableId.ExtensionDef ||
                                ExtensionTargetMatches(mod, graph, (int)fd.Owner.Row, concreteArg);
                            bool hasBody = mod.TryGetBody(r, out var body) && body is not null;
                            if (exactMatch && hasBody)
                            {
                                concrete = new ResolvedFunc(mod, r);
                                return true;
                            }
                            if (exactMatch && fallbackMod is null)
                            {
                                fallbackMod = mod;
                                fallbackRow = r;
                                fallbackModIdx = 0;
                            }
                        }
                    }
                }
                if (fallbackMod is not null && fallbackModIdx >= 0)
                {
                    concrete = new ResolvedFunc(fallbackMod, fallbackRow);
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Checks whether an <c>ExtensionDef</c>'s <c>TargetTypeBlob</c> matches <paramref name="concreteArg"/>,
    /// distinguishing specialized extensions like <c>Index&lt;NUInt, false&gt;</c> vs <c>Index&lt;NUInt, true&gt;</c>
    /// while treating <c>TypeVar</c> parameters in open extensions as wildcards.
    /// </summary>
    private static bool ExtensionTargetMatches(LoadedModule mod, ModuleGraph graph, int extRow, ResolvedTypeArg concreteArg)
    {
        if ((uint)extRow >= (uint)mod.Meta.ExtensionDefs.Length)
            return false;
        uint blob = mod.Meta.ExtensionDefs[extRow].TargetTypeBlob;
        if (blob == 0)
            return true;
        var sig = mod.Meta.Blobs.GetBlob(blob);
        int pos = 0;
        return SigMatchesArg(mod, graph, sig, ref pos, concreteArg);
    }

    private static bool SigMatchesArg(LoadedModule mod, ModuleGraph graph, ReadOnlySpan<byte> sig, ref int pos, ResolvedTypeArg arg)
    {
        if ((uint)pos >= (uint)sig.Length)
            return false;
        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return true;
            case TypeSigTag.Alias:
                _ = VarInt.ReadUInt32(sig, ref pos);
                return SigMatchesArg(mod, graph, sig, ref pos, arg);
            case TypeSigTag.Untagged:
                return SigMatchesArg(mod, graph, sig, ref pos, arg);
            case TypeSigTag.Nominal:
            {
                var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                if (!graph.TryResolveType(mod, tok, out var rt))
                    return false;
                return arg.Kind == ResolvedTypeArgKind.Nominal &&
                       string.Equals(rt.Module.GetTypeName(rt.Token), arg.NominalType.Module.GetTypeName(arg.NominalType.Token), StringComparison.Ordinal);
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                if (!graph.TryResolveType(mod, baseTok, out var baseRt) ||
                    arg.Kind != ResolvedTypeArgKind.Generic ||
                    arg.Children.Length != (int)ac ||
                    !string.Equals(baseRt.Module.GetTypeName(baseRt.Token), arg.NominalType.Module.GetTypeName(arg.NominalType.Token), StringComparison.Ordinal))
                {
                    for (uint i = 0; i < ac; i++)
                        SkipTypeSig(sig, ref pos);
                    return false;
                }
                bool ok = true;
                for (uint i = 0; i < ac; i++)
                {
                    if (!SigMatchesArg(mod, graph, sig, ref pos, arg.Children[i]))
                        ok = false;
                }
                return ok;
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
                byte litKind = sig[pos++];
                uint len = VarInt.ReadUInt32(sig, ref pos);
                if (pos + len > sig.Length)
                    return false;
                string raw = System.Text.Encoding.UTF8.GetString(sig.Slice(pos, (int)len));
                pos += (int)len;
                return arg.Kind == ResolvedTypeArgKind.Literal &&
                       arg.LiteralKind == litKind &&
                       string.Equals(arg.LiteralText, raw, StringComparison.Ordinal);
            }
            default:
                pos--;
                SkipTypeSig(sig, ref pos);
                return false;
        }
    }
}

