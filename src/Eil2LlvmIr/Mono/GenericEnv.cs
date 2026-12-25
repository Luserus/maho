using System;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Mono;

/// <summary>
/// Concrete per-instantiation generic type argument environment for a specialized function body.
/// Decodes <c>MethodSpec.InstantiationBlob</c> with substitution of parent <c>!T0..</c> / <c>!M0..</c> parameters.
/// </summary>
public sealed class GenericEnv
{
    public ResolvedType[] TypeArgs { get; }
    public string LlvmSuffix { get; }

    public bool IsEmpty => TypeArgs.Length == 0;

    public GenericEnv(ResolvedType[] typeArgs)
    {
        TypeArgs = typeArgs;
        if (typeArgs.Length == 0)
        {
            LlvmSuffix = string.Empty;
        }
        else
        {
            var mangleArgs = new EilMangleArg[typeArgs.Length];
            for (int i = 0; i < typeArgs.Length; i++)
                mangleArgs[i] = EilMangleArg.Type(BuildTypeSegments(typeArgs[i]));
            // Produces exact Itanium-style "I<len-prefixed-type-args>E" (no hash truncation, preserves namespaces).
            string full = EilMangler.Mangle([], mangleArgs);
            LlvmSuffix = full[2..]; // strip leading "_E" so it appends directly as valid EilMangler syntax
        }
    }

    private static string[] BuildTypeSegments(ResolvedType rt)
    {
        var segs = new List<string> { rt.Module.GetIdentitySegment() };
        string ns = rt.Module.GetNamespacePath(rt.Row.Owner);
        if (!string.IsNullOrEmpty(ns))
        {
            foreach (string part in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                segs.Add(part);
        }
        string typeName = rt.Module.GetString(rt.Row.NameStr);
        if (!string.IsNullOrEmpty(typeName))
            segs.Add(typeName);
        return [.. segs];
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

        var args = new List<ResolvedType>();
        bool anyConcrete = false;
        try
        {
            var sig = module.Meta.Blobs.GetBlob(blob);
            int pos = 0;
            while (pos < sig.Length)
            {
                if (TryDecodeOne(module, graph, sig, ref pos, parentEnv, out var rt))
                {
                    args.Add(rt);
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

        return anyConcrete && args.Count > 0 ? new GenericEnv([.. args]) : null;
    }

    private static bool TryDecodeOne(
        LoadedModule module,
        ModuleGraph graph,
        ReadOnlySpan<byte> sig,
        ref int pos,
        GenericEnv? parentEnv,
        out ResolvedType resolved)
    {
        resolved = default;
        if ((uint)pos >= (uint)sig.Length)
            return false;

        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
            {
                var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                return graph.TryResolveType(module, tok, out resolved);
            }
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
            {
                uint idx = VarInt.ReadUInt32(sig, ref pos);
                if (parentEnv is not null && idx < (uint)parentEnv.TypeArgs.Length)
                {
                    resolved = parentEnv.TypeArgs[idx];
                    return true;
                }
                return false;
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint ac = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < ac; i++)
                    SkipTypeSig(sig, ref pos);
                return graph.TryResolveType(module, baseTok, out resolved);
            }
            case TypeSigTag.Pointer:
            case TypeSigTag.ManagedReference:
            {
                pos++;
                return TryDecodeOne(module, graph, sig, ref pos, parentEnv, out resolved);
            }
            case TypeSigTag.Reference:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0) SkipTypeSig(sig, ref pos);
                return TryDecodeOne(module, graph, sig, ref pos, parentEnv, out resolved);
            }
            default:
                SkipTypeSig(sig, ref pos);
                return false;
        }
    }

    private static void SkipTypeSig(ReadOnlySpan<byte> sig, ref int pos)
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
                _ = VarInt.ReadUInt32(sig, ref pos);
                SkipTypeSig(sig, ref pos);
                break;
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
        var layout = new TargetLayoutEngine(target, arg.Module, graph);
        var info = layout.ResolveToken(arg.Token);
        size = info.IsZst ? 0 : info.Size;
        align = Math.Max(1, info.Align);
        return true;
    }

    /// <summary>
    /// Attempts to statically resolve a generic trait-bound method call (e.g. <c>Allocator.Allocate</c>,
    /// <c>Hashable.Hash</c>, <c>Equatable.Equals</c>) to a concrete method on a type argument in this environment.
    /// </summary>
    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, out ResolvedFunc concrete)
        => TryResolveTraitMethod(traitMethod, graph: null, out concrete);

    public bool TryResolveTraitMethod(ResolvedFunc traitMethod, ModuleGraph? graph, out ResolvedFunc concrete)
    {
        concrete = default;
        if (TypeArgs.Length == 0)
            return false;

        string methodName = traitMethod.Module.GetString(traitMethod.Row.NameStr);
        string traitName = traitMethod.Row.Owner.Table == TableId.TypeDef
            ? traitMethod.Module.GetTypeName(traitMethod.Row.Owner)
            : string.Empty;

        // Check in priority order: allocator methods search from last arg backwards (T, [V], A),
        // hash/eq/copy/drop methods search from first arg forwards.
        bool searchFromEnd = traitName is "Allocator" || methodName is "Allocate" or "Deallocate" or "Reallocate";
        if (searchFromEnd)
        {
            for (int i = TypeArgs.Length - 1; i >= 0; i--)
            {
                if (TryFindConcreteMethod(TypeArgs[i], methodName, graph, out concrete))
                    return true;
            }
        }
        else
        {
            for (int i = 0; i < TypeArgs.Length; i++)
            {
                if (TryFindConcreteMethod(TypeArgs[i], methodName, graph, out concrete))
                    return true;
            }
        }
        return false;
    }

    private static bool TryFindConcreteMethod(ResolvedType concreteType, string methodName, ModuleGraph? graph, out ResolvedFunc concrete)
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
                foreach (var mod in graph.AllModules)
                {
                    if (mod.ExtensionMethodsByTargetName.TryGetValue((typeName, methodName), out var extRows) && extRows.Count > 0)
                    {
                        foreach (int r in extRows)
                        {
                            if (mod.TryGetBody(r, out var body) && body is not null)
                            {
                                concrete = new ResolvedFunc(mod, r);
                                return true;
                            }
                        }
                        concrete = new ResolvedFunc(mod, extRows[0]);
                        return true;
                    }
                }
            }
        }
        return false;
    }
}

