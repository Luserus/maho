using System;
using System.Collections.Generic;
using System.Text;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Graph;

namespace Eil2LlvmIr.Mono;

/// <summary>Structural kind of a lossless concrete generic type argument.</summary>
public enum ResolvedTypeArgKind : byte
{
    Nominal,
    Pointer,
    Reference,
    ManagedReference,
    Slice,
    Array,
    Optional,
    Tuple,
    Union,
    Dyn,
    Function,
    Generic,
    Literal
}

/// <summary>
/// Lossless concrete representation of a generic instantiation argument decoded from an EIL
/// <c>MethodSpec.InstantiationBlob</c>. Preserves pointer, reference, slice, array, tuple,
/// optional, union, dyn, function, and nested generic structure across module boundaries.
/// </summary>
public sealed class ResolvedTypeArg
{
    public ResolvedTypeArgKind Kind { get; }
    public ResolvedType NominalType { get; }
    public ResolvedTypeArg? Element { get; }
    public ResolvedTypeArg[] Children { get; }
    public bool IsMutable { get; }
    public bool IsExplicit { get; }
    public bool IsDependentArrayLength { get; }
    public uint ArrayLength { get; }
    public CallingConventionKind CallingConvention { get; }
    public byte LiteralKind { get; }
    public string LiteralText { get; }

    private ResolvedTypeArg(
        ResolvedTypeArgKind kind,
        ResolvedType nominalType = default,
        ResolvedTypeArg? element = null,
        ResolvedTypeArg[]? children = null,
        bool isMutable = false,
        bool isExplicit = false,
        bool isDependentArrayLength = false,
        uint arrayLength = 0,
        CallingConventionKind callingConvention = CallingConventionKind.Default,
        byte literalKind = 0,
        string literalText = "")
    {
        Kind = kind;
        NominalType = nominalType;
        Element = element;
        Children = children ?? [];
        IsMutable = isMutable;
        IsExplicit = isExplicit;
        IsDependentArrayLength = isDependentArrayLength;
        ArrayLength = arrayLength;
        CallingConvention = callingConvention;
        LiteralKind = literalKind;
        LiteralText = literalText;
    }

    public static ResolvedTypeArg Nominal(ResolvedType type) => new(ResolvedTypeArgKind.Nominal, nominalType: type);
    public static ResolvedTypeArg Pointer(ResolvedTypeArg elem, bool isMutable) => new(ResolvedTypeArgKind.Pointer, element: elem, isMutable: isMutable);
    public static ResolvedTypeArg Reference(ResolvedTypeArg elem, bool isMutable) => new(ResolvedTypeArgKind.Reference, element: elem, isMutable: isMutable);
    public static ResolvedTypeArg ManagedReference(ResolvedTypeArg elem, bool isMutable) => new(ResolvedTypeArgKind.ManagedReference, element: elem, isMutable: isMutable);
    public static ResolvedTypeArg Slice(ResolvedTypeArg elem) => new(ResolvedTypeArgKind.Slice, element: elem);
    public static ResolvedTypeArg Array(ResolvedTypeArg elem, uint length, bool isDependent = false) => new(ResolvedTypeArgKind.Array, element: elem, arrayLength: length, isDependentArrayLength: isDependent);
    public static ResolvedTypeArg Optional(ResolvedTypeArg elem) => new(ResolvedTypeArgKind.Optional, element: elem);
    public static ResolvedTypeArg Tuple(ResolvedTypeArg[] elems) => new(ResolvedTypeArgKind.Tuple, children: elems);
    public static ResolvedTypeArg Union(ResolvedTypeArg[] constituents) => new(ResolvedTypeArgKind.Union, children: constituents);
    public static ResolvedTypeArg Dyn(ResolvedTypeArg[] traits, bool isExplicit) => new(ResolvedTypeArgKind.Dyn, children: traits, isExplicit: isExplicit);
    public static ResolvedTypeArg Function(CallingConventionKind abi, ResolvedTypeArg[] parameters, ResolvedTypeArg returnType) => new(ResolvedTypeArgKind.Function, element: returnType, children: parameters, callingConvention: abi);
    public static ResolvedTypeArg Generic(ResolvedType baseType, ResolvedTypeArg[] args) => new(ResolvedTypeArgKind.Generic, nominalType: baseType, children: args);
    public static ResolvedTypeArg Literal(byte kind, string rawText) => new(ResolvedTypeArgKind.Literal, literalKind: kind, literalText: rawText);

    public bool IsNominal => Kind == ResolvedTypeArgKind.Nominal;

    public bool IsTriviallyDrop => Kind is
        ResolvedTypeArgKind.Pointer or
        ResolvedTypeArgKind.Reference or
        ResolvedTypeArgKind.ManagedReference or
        ResolvedTypeArgKind.Slice or
        ResolvedTypeArgKind.Function or
        ResolvedTypeArgKind.Dyn;

    public bool TryGetNominal(out ResolvedType resolved)
    {
        if (Kind == ResolvedTypeArgKind.Nominal)
        {
            resolved = NominalType;
            return true;
        }
        resolved = default;
        return false;
    }

    /// <summary>Returns the nominal definition for plain nominal or generic instantiations (never unwrapping pointers/refs).</summary>
    public bool TryGetBaseNominal(out ResolvedType resolved)
    {
        if (Kind is ResolvedTypeArgKind.Nominal or ResolvedTypeArgKind.Generic)
        {
            resolved = NominalType;
            return true;
        }
        resolved = default;
        return false;
    }

    /// <summary>Builds a deterministic, collision-proof <see cref="EilMangleArg"/> preserving all wrapper and nested generic structure.</summary>
    public EilMangleArg ToMangleArg()
    {
        if (Kind == ResolvedTypeArgKind.Nominal)
            return EilMangleArg.Type(BuildTypeSegments(NominalType));

        var sb = new StringBuilder();
        sb.Append('$'); // distinguishes structured/wrapped args from plain nominal module identity segments
        WriteCanonicalKey(sb);
        return EilMangleArg.Type(sb.ToString());
    }

    private void WriteCanonicalKey(StringBuilder sb)
    {
        switch (Kind)
        {
            case ResolvedTypeArgKind.Nominal:
            {
                string[] segs = BuildTypeSegments(NominalType);
                sb.Append('N');
                for (int i = 0; i < segs.Length; i++)
                {
                    sb.Append(segs[i].Length);
                    sb.Append(segs[i]);
                }
                sb.Append('E');
                break;
            }
            case ResolvedTypeArgKind.Pointer:
                sb.Append(IsMutable ? "Pm" : "P");
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Reference:
                sb.Append(IsMutable ? "Rm" : "R");
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.ManagedReference:
                sb.Append(IsMutable ? "Mm" : "M");
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Slice:
                sb.Append('S');
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Optional:
                sb.Append('O');
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Array:
                sb.Append(IsDependentArrayLength ? "Ad" : "A");
                sb.Append(ArrayLength);
                sb.Append('_');
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Tuple:
                sb.Append('T');
                sb.Append(Children.Length);
                sb.Append('_');
                for (int i = 0; i < Children.Length; i++)
                    Children[i].WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Union:
                sb.Append('U');
                sb.Append(Children.Length);
                sb.Append('_');
                for (int i = 0; i < Children.Length; i++)
                    Children[i].WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Dyn:
                sb.Append(IsExplicit ? "De" : "D");
                sb.Append(Children.Length);
                sb.Append('_');
                for (int i = 0; i < Children.Length; i++)
                    Children[i].WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Function:
                sb.Append('F');
                sb.Append((byte)CallingConvention);
                sb.Append('_');
                sb.Append(Children.Length);
                sb.Append('_');
                for (int i = 0; i < Children.Length; i++)
                    Children[i].WriteCanonicalKey(sb);
                Element!.WriteCanonicalKey(sb);
                break;
            case ResolvedTypeArgKind.Generic:
            {
                string[] segs = BuildTypeSegments(NominalType);
                sb.Append('G');
                for (int i = 0; i < segs.Length; i++)
                {
                    sb.Append(segs[i].Length);
                    sb.Append(segs[i]);
                }
                sb.Append('I');
                for (int i = 0; i < Children.Length; i++)
                    Children[i].WriteCanonicalKey(sb);
                sb.Append('E');
                break;
            }
            case ResolvedTypeArgKind.Literal:
                sb.Append('L');
                sb.Append(LiteralKind);
                sb.Append('_');
                sb.Append(LiteralText.Length);
                sb.Append(LiteralText);
                break;
        }
    }

    internal static string[] BuildTypeSegments(ResolvedType rt)
    {
        var segs = new List<string> { rt.Module.GetIdentitySegment() };
        var chain = new List<string>();
        MetaToken owner = rt.Token;
        int guard = 0;
        while (owner.Table == TableId.TypeDef && owner.Row < rt.Module.Meta.TypeDefs.Length && guard++ < 16)
        {
            var td = rt.Module.Meta.TypeDefs[(int)owner.Row];
            string tName = rt.Module.GetString(td.NameStr);
            if (!string.IsNullOrEmpty(tName))
                chain.Add(tName);
            owner = td.Owner;
        }
        string ns = rt.Module.GetNamespacePath(owner);
        if (!string.IsNullOrEmpty(ns))
        {
            foreach (string part in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                segs.Add(part);
        }
        for (int i = chain.Count - 1; i >= 0; i--)
            segs.Add(chain[i]);
        return [.. segs];
    }
}
