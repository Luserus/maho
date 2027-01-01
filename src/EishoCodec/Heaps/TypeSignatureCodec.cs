using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EishoCodec.Heaps;

/// <summary>
/// Single-byte tags used inside <c>#Blobs</c> type signatures.
/// All concrete/intrinsic types (including <c>Tuple&lt;&gt;</c>, <c>Never</c>, <c>bool</c>, and scalars)
/// are encoded strictly as <see cref="Nominal"/> metadata table tokens.
/// </summary>
public enum TypeSigTag : byte
{
    End = 0x00,

    Nominal = 0x20,
    TypeVar = 0x21,
    MethodVar = 0x22,
    FieldVar = 0x23,
    LifetimeVar = 0x24,
    Self = 0x25,
    DerivedSelf = 0x26,

    Pointer = 0x30,
    Reference = 0x31,
    ManagedReference = 0x32,
    Slice = 0x33,
    Array = 0x34,
    Optional = 0x35,
    Tuple = 0x36,
    Union = 0x37,
    Untagged = 0x38,
    Dyn = 0x39,
    Function = 0x3A,
    Generic = 0x3B,
    Alias = 0x3C,
    Conformance = 0x3D,
    Projection = 0x3E,
    Literal = 0x3F,
    PackIndex = 0x40,
    ConstExprRef = 0x41,
    StorageAlias = 0x42
}

/// <summary>Encodes Eisho type signatures into raw bytes for storage in <c>#Blobs</c>.</summary>
public sealed class TypeSignatureEncoder
{
    private readonly List<byte> buffer = [];

    public void Clear() => buffer.Clear();
    public byte[] ToBytes() => [.. buffer];
    public ReadOnlySpan<byte> AsSpan() => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffer);

    public TypeSignatureEncoder Nominal(MetaToken token)
    {
        buffer.Add((byte)TypeSigTag.Nominal);
        VarInt.WriteUInt32(buffer, token.Raw);
        return this;
    }

    public TypeSignatureEncoder TypeVar(uint index)
    {
        buffer.Add((byte)TypeSigTag.TypeVar);
        VarInt.WriteUInt32(buffer, index);
        return this;
    }

    public TypeSignatureEncoder MethodVar(uint index)
    {
        buffer.Add((byte)TypeSigTag.MethodVar);
        VarInt.WriteUInt32(buffer, index);
        return this;
    }

    public TypeSignatureEncoder FieldVar(uint index)
    {
        buffer.Add((byte)TypeSigTag.FieldVar);
        VarInt.WriteUInt32(buffer, index);
        return this;
    }

    public TypeSignatureEncoder LifetimeVar(LifetimeKind kind, uint index = 0)
    {
        buffer.Add((byte)TypeSigTag.LifetimeVar);
        buffer.Add((byte)kind);
        if (kind is LifetimeKind.Param or LifetimeKind.Elided)
            VarInt.WriteUInt32(buffer, index);
        return this;
    }

    public TypeSignatureEncoder Self()
    {
        buffer.Add((byte)TypeSigTag.Self);
        return this;
    }

    public TypeSignatureEncoder DerivedSelf(uint depth)
    {
        buffer.Add((byte)TypeSigTag.DerivedSelf);
        VarInt.WriteUInt32(buffer, depth);
        return this;
    }

    public TypeSignatureEncoder Pointer(bool isMutable, Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Pointer);
        buffer.Add((byte)(isMutable ? 1 : 0));
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Reference(bool isMutable, LifetimeKind lifetime, uint lifetimeIndex, Action<TypeSignatureEncoder> elem, bool isOut = false)
    {
        bool hasLifetime = lifetime != LifetimeKind.None;
        buffer.Add((byte)TypeSigTag.Reference);
        buffer.Add((byte)(((isMutable || isOut) ? 1 : 0) | (hasLifetime ? 2 : 0) | (isOut ? 4 : 0)));
        if (hasLifetime)
            LifetimeVar(lifetime, lifetimeIndex);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder StorageAlias(bool isMutable, bool isUnsafe, bool isRValue, LifetimeKind lifetime, uint lifetimeIndex, Action<TypeSignatureEncoder> elem, bool isOut = false)
    {
        bool hasLifetime = lifetime != LifetimeKind.None;
        byte flags = (byte)(
            ((isMutable || isOut) ? 1 : 0) |
            (hasLifetime ? 2 : 0) |
            (isUnsafe ? 4 : 0) |
            (isRValue ? 8 : 0) |
            (isOut ? 16 : 0));
        buffer.Add((byte)TypeSigTag.StorageAlias);
        buffer.Add(flags);
        if (hasLifetime)
            LifetimeVar(lifetime, lifetimeIndex);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder ManagedReference(bool isMutable, Action<TypeSignatureEncoder> elem, bool isOut = false)
    {
        buffer.Add((byte)TypeSigTag.ManagedReference);
        buffer.Add((byte)(((isMutable || isOut) ? 1 : 0) | (isOut ? 2 : 0)));
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Slice(Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Slice);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Array(uint length, Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Array);
        buffer.Add(0); // 0 = literal length
        VarInt.WriteUInt32(buffer, length);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder ArrayDependent(uint constExprTemplateRow, Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Array);
        buffer.Add(1); // 1 = ConstExprTemplate row
        VarInt.WriteUInt32(buffer, constExprTemplateRow);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Optional(Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Optional);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Tuple(IReadOnlyList<Action<TypeSignatureEncoder>> elements)
    {
        buffer.Add((byte)TypeSigTag.Tuple);
        VarInt.WriteUInt32(buffer, (uint)elements.Count);
        foreach (var e in elements)
            e(this);
        return this;
    }

    public TypeSignatureEncoder Union(IReadOnlyList<Action<TypeSignatureEncoder>> constituents)
    {
        buffer.Add((byte)TypeSigTag.Union);
        VarInt.WriteUInt32(buffer, (uint)constituents.Count);
        foreach (var c in constituents)
            c(this);
        return this;
    }

    public TypeSignatureEncoder Untagged(Action<TypeSignatureEncoder> elem)
    {
        buffer.Add((byte)TypeSigTag.Untagged);
        elem(this);
        return this;
    }

    public TypeSignatureEncoder Dyn(bool isExplicit, IReadOnlyList<Action<TypeSignatureEncoder>> traits)
    {
        buffer.Add((byte)TypeSigTag.Dyn);
        buffer.Add((byte)(isExplicit ? 1 : 0));
        VarInt.WriteUInt32(buffer, (uint)traits.Count);
        foreach (var t in traits)
            t(this);
        return this;
    }

    public TypeSignatureEncoder Function(CallingConventionKind abi, IReadOnlyList<Action<TypeSignatureEncoder>> parameters, Action<TypeSignatureEncoder> returnType)
    {
        buffer.Add((byte)TypeSigTag.Function);
        buffer.Add((byte)abi);
        VarInt.WriteUInt32(buffer, (uint)parameters.Count);
        foreach (var p in parameters)
            p(this);
        returnType(this);
        return this;
    }

    public TypeSignatureEncoder Generic(MetaToken baseToken, IReadOnlyList<Action<TypeSignatureEncoder>> args)
    {
        buffer.Add((byte)TypeSigTag.Generic);
        VarInt.WriteUInt32(buffer, baseToken.Raw);
        VarInt.WriteUInt32(buffer, (uint)args.Count);
        foreach (var a in args)
            a(this);
        return this;
    }

    public TypeSignatureEncoder Alias(MetaToken aliasToken, Action<TypeSignatureEncoder> target)
    {
        buffer.Add((byte)TypeSigTag.Alias);
        VarInt.WriteUInt32(buffer, aliasToken.Raw);
        target(this);
        return this;
    }

    public TypeSignatureEncoder Conformance(Action<TypeSignatureEncoder> target, MetaToken traitToken)
    {
        buffer.Add((byte)TypeSigTag.Conformance);
        target(this);
        VarInt.WriteUInt32(buffer, traitToken.Raw);
        return this;
    }

    public TypeSignatureEncoder Projection(Action<TypeSignatureEncoder> target, Action<TypeSignatureEncoder> trait, MetaToken assocAliasToken)
    {
        buffer.Add((byte)TypeSigTag.Projection);
        target(this);
        trait(this);
        VarInt.WriteUInt32(buffer, assocAliasToken.Raw);
        return this;
    }

    public TypeSignatureEncoder Literal(byte literalKind, ReadOnlySpan<byte> payload)
    {
        buffer.Add((byte)TypeSigTag.Literal);
        buffer.Add(literalKind);
        VarInt.WriteUInt32(buffer, (uint)payload.Length);
        buffer.AddRange(payload);
        return this;
    }

    public TypeSignatureEncoder PackIndex(Action<TypeSignatureEncoder> pack, uint index)
    {
        buffer.Add((byte)TypeSigTag.PackIndex);
        pack(this);
        VarInt.WriteUInt32(buffer, index);
        return this;
    }

    public TypeSignatureEncoder ConstExprRef(uint constExprTemplateRow)
    {
        buffer.Add((byte)TypeSigTag.ConstExprRef);
        VarInt.WriteUInt32(buffer, constExprTemplateRow);
        return this;
    }
}

/// <summary>Human-readable formatter and structural validator for encoded <c>#Blobs</c> type signatures.</summary>
public static class TypeSignatureFormatter
{
    public static string Format(ReadOnlySpan<byte> sig, Func<MetaToken, string>? tokenResolver = null)
    {
        if (sig.IsEmpty)
            return "<empty>";
        int pos = 0;
        var sb = new StringBuilder();
        FormatOne(sig, ref pos, sb, tokenResolver, depth: 0);
        return sb.ToString();
    }

    /// <summary>Formats a sequence of back-to-back encoded type signatures (e.g. a <c>MethodSpec</c> instantiation blob).</summary>
    public static string FormatTypeArgList(ReadOnlySpan<byte> sig, Func<MetaToken, string>? tokenResolver = null)
    {
        if (sig.IsEmpty)
            return string.Empty;
        int pos = 0;
        var sb = new StringBuilder();
        int count = 0;
        while (pos < sig.Length)
        {
            if (count > 0) sb.Append(", ");
            FormatOne(sig, ref pos, sb, tokenResolver, depth: 0);
            count++;
        }
        return sb.ToString();
    }

    /// <summary>Extracts and formats the return type of a <see cref="TypeSigTag.Function"/> signature blob.</summary>
    public static string? FormatFunctionReturnType(ReadOnlySpan<byte> sig, Func<MetaToken, string>? tokenResolver = null)
    {
        if (sig.IsEmpty || (TypeSigTag)sig[0] != TypeSigTag.Function)
            return null;
        try
        {
            int pos = 2; // skip Function tag + CallingConvention byte
            if (pos >= sig.Length)
                return null;
            uint paramCount = VarInt.ReadUInt32(sig, ref pos);
            var discard = new StringBuilder();
            for (uint i = 0; i < paramCount; i++)
                FormatOne(sig, ref pos, discard, tokenResolver, depth: 0);
            var retSb = new StringBuilder();
            FormatOne(sig, ref pos, retSb, tokenResolver, depth: 0);
            return retSb.ToString();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static bool Validate(ReadOnlySpan<byte> sig)
    {
        if (sig.IsEmpty)
            return false;
        try
        {
            int pos = 0;
            FormatOne(sig, ref pos, new StringBuilder(), null, depth: 0);
            return pos == sig.Length;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static void FormatOne(ReadOnlySpan<byte> sig, ref int pos, StringBuilder sb, Func<MetaToken, string>? tokenResolver, int depth)
    {
        if (depth > 128)
            throw new InvalidDataException("Type signature nesting depth exceeded.");
        if ((uint)pos >= (uint)sig.Length)
            throw new InvalidDataException("Truncated type signature.");

        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Self: sb.Append("Self"); break;

            case TypeSigTag.Nominal:
            {
                var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                sb.Append(tokenResolver?.Invoke(tok) ?? tok.ToNamedString());
                break;
            }
            case TypeSigTag.TypeVar:
                sb.Append($"!T{VarInt.ReadUInt32(sig, ref pos)}");
                break;
            case TypeSigTag.MethodVar:
                sb.Append($"!M{VarInt.ReadUInt32(sig, ref pos)}");
                break;
            case TypeSigTag.FieldVar:
                sb.Append($"!F{VarInt.ReadUInt32(sig, ref pos)}");
                break;
            case TypeSigTag.LifetimeVar:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated lifetime kind.");
                var lk = (LifetimeKind)sig[pos++];
                if (lk == LifetimeKind.Static) sb.Append("'static");
                else if (lk == LifetimeKind.Param) sb.Append($"'a{VarInt.ReadUInt32(sig, ref pos)}");
                else if (lk == LifetimeKind.Elided) sb.Append($"'_{VarInt.ReadUInt32(sig, ref pos)}");
                else if (lk == LifetimeKind.Inferred) sb.Append("'_");
                else sb.Append("'none");
                break;
            }
            case TypeSigTag.DerivedSelf:
                sb.Append($"derived(depth={VarInt.ReadUInt32(sig, ref pos)}) Self");
                break;
            case TypeSigTag.Pointer:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated pointer flags.");
                bool isMut = (sig[pos++] & 1) != 0;
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append(isMut ? " mut*" : "*");
                break;
            }
            case TypeSigTag.Reference:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated reference flags.");
                byte flags = sig[pos++];
                bool isMut = (flags & 1) != 0;
                bool hasLt = (flags & 2) != 0;
                bool isOut = (flags & 4) != 0;
                string ltText = string.Empty;
                if (hasLt)
                {
                    var ltSb = new StringBuilder();
                    FormatOne(sig, ref pos, ltSb, tokenResolver, depth + 1);
                    ltText = ltSb.ToString();
                }
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append(isOut ? " out&" : (isMut ? " mut&" : "&"));
                if (hasLt) sb.Append(ltText);
                break;
            }
            case TypeSigTag.StorageAlias:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated storage alias flags.");
                byte flags = sig[pos++];
                bool isMut = (flags & 1) != 0;
                bool hasLt = (flags & 2) != 0;
                bool isUnsafe = (flags & 4) != 0;
                bool isRValue = (flags & 8) != 0;
                bool isOut = (flags & 16) != 0;
                string ltText = string.Empty;
                if (hasLt)
                {
                    var ltSb = new StringBuilder();
                    FormatOne(sig, ref pos, ltSb, tokenResolver, depth + 1);
                    ltText = ltSb.ToString();
                }
                string op = (isUnsafe, isRValue) switch
                {
                    (true, true) => "**",
                    (true, false) => "*",
                    (false, true) => "&&",
                    (false, false) => "&"
                };
                if (isOut) sb.Append("out ");
                else if (isMut) sb.Append("mut ");
                sb.Append(op);
                if (hasLt) sb.Append(ltText).Append(' ');
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                break;
            }
            case TypeSigTag.ManagedReference:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated managed ref flags.");
                byte flags = sig[pos++];
                bool isMut = (flags & 1) != 0;
                bool isOut = (flags & 2) != 0;
                sb.Append(isOut ? "out " : (isMut ? "ref mut " : "ref "));
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                break;
            }
            case TypeSigTag.Slice:
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append("[]");
                break;
            case TypeSigTag.Array:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated array kind.");
                byte lenKind = sig[pos++];
                uint lenVal = VarInt.ReadUInt32(sig, ref pos);
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append(lenKind == 0 ? $"[{lenVal}]" : $"[const#{lenVal}]");
                break;
            }
            case TypeSigTag.Optional:
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append('?');
                break;
            case TypeSigTag.Tuple:
            {
                uint count = VarInt.ReadUInt32(sig, ref pos);
                sb.Append('(');
                for (uint i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                }
                sb.Append(')');
                break;
            }
            case TypeSigTag.Union:
            {
                uint count = VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(" | ");
                    FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                }
                break;
            }
            case TypeSigTag.Untagged:
                sb.Append("untagged ");
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                break;
            case TypeSigTag.Dyn:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated dyn flags.");
                bool isExplicit = (sig[pos++] & 1) != 0;
                uint count = VarInt.ReadUInt32(sig, ref pos);
                sb.Append(isExplicit ? "dyn " : "dyn~ ");
                for (uint i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(" + ");
                    FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                }
                break;
            }
            case TypeSigTag.Function:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated function abi.");
                var abi = (CallingConventionKind)sig[pos++];
                uint paramCount = VarInt.ReadUInt32(sig, ref pos);
                if (abi != CallingConventionKind.Default)
                    sb.Append($"extern({abi}) ");
                sb.Append("fn(");
                for (uint i = 0; i < paramCount; i++)
                {
                    if (i > 0) sb.Append(", ");
                    FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                }
                sb.Append(") -> ");
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                break;
            }
            case TypeSigTag.Generic:
            {
                var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                uint argCount = VarInt.ReadUInt32(sig, ref pos);
                sb.Append(tokenResolver?.Invoke(baseTok) ?? baseTok.ToNamedString());
                sb.Append('<');
                for (uint i = 0; i < argCount; i++)
                {
                    if (i > 0) sb.Append(", ");
                    FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                }
                sb.Append('>');
                break;
            }
            case TypeSigTag.Alias:
            {
                var aliasTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                sb.Append("alias ");
                sb.Append(tokenResolver?.Invoke(aliasTok) ?? aliasTok.ToNamedString());
                sb.Append('=');
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                break;
            }
            case TypeSigTag.Conformance:
            {
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                var traitTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                sb.Append(": ");
                sb.Append(tokenResolver?.Invoke(traitTok) ?? traitTok.ToNamedString());
                break;
            }
            case TypeSigTag.Projection:
            {
                sb.Append('<');
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append(" as ");
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append(">::");
                var assocTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                sb.Append(tokenResolver?.Invoke(assocTok) ?? assocTok.ToNamedString());
                break;
            }
            case TypeSigTag.Literal:
            {
                if ((uint)pos >= (uint)sig.Length) throw new InvalidDataException("Truncated literal kind.");
                byte kind = sig[pos++];
                uint len = VarInt.ReadUInt32(sig, ref pos);
                if ((ulong)pos + len > (ulong)sig.Length) throw new InvalidDataException("Truncated literal payload.");
                sb.Append($"lit(k={kind}, len={len})");
                pos += (int)len;
                break;
            }
            case TypeSigTag.PackIndex:
                FormatOne(sig, ref pos, sb, tokenResolver, depth + 1);
                sb.Append($"[{VarInt.ReadUInt32(sig, ref pos)}]");
                break;
            case TypeSigTag.ConstExprRef:
                sb.Append($"constExpr#{VarInt.ReadUInt32(sig, ref pos)}");
                break;
            default:
                throw new InvalidDataException($"Unknown type signature tag 0x{(byte)tag:X2}.");
        }
    }
}

