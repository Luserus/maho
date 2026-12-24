using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace EishoCodec.IL;

/// <summary>One generic instantiation argument fed into <see cref="EilMangler"/>.</summary>
public readonly struct EilMangleArg
{
    public bool IsConst { get; init; }
    public string[] TypeSegments { get; init; }
    public byte[]? ConstBytes { get; init; }

    public static EilMangleArg Type(params string[] segments) => new() { TypeSegments = segments };

    public static EilMangleArg Const(string[] typeSegments, byte[] constBytes) => new()
    {
        IsConst = true,
        TypeSegments = typeSegments,
        ConstBytes = constBytes
    };
}

/// <summary>
/// Produces deterministic, collision-proof, cross-module-identical <c>_E...</c> symbol names
/// using Itanium-style base-36 back-reference substitution compression (<c>S_</c>, <c>S0_</c>, ...),
/// 128-bit content hashes (<c>H&lt;Hex32&gt;</c>) for constant values larger than 32 bytes,
/// and reserved non-digit tags for compiler-generated symbols (<c>G</c>, <c>P</c>, <c>C</c>, <c>D</c>, <c>O</c>, <c>L</c>, <c>Y</c>, <c>X</c>).
/// </summary>
public sealed class EilMangler
{
    public const int InlineConstThresholdBytes = 32;
    private static readonly char[] Base36 = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray();

    private readonly Dictionary<string, int> substitutions = [with(StringComparer.Ordinal)];
    private readonly StringBuilder sb = new();

    public static string Mangle(IReadOnlyList<string> pathSegments, IReadOnlyList<EilMangleArg>? genericArgs = null)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(pathSegments);
        if (genericArgs is not null)
        {
            m.sb.Append('I');
            for (int i = 0; i < genericArgs.Count; i++)
                m.WriteArg(genericArgs[i]);
            m.sb.Append('E');
        }
        return m.sb.ToString();
    }

    public static string MangleGetter(IReadOnlyList<string> ownerPath, string propertyName)
        => MangleTaggedMember(ownerPath, 'G', propertyName);

    public static string MangleSetter(IReadOnlyList<string> ownerPath, string propertyName)
        => MangleTaggedMember(ownerPath, 'P', propertyName);

    public static string MangleConstructor(IReadOnlyList<string> ownerPath, bool isStatic = false)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(ownerPath);
        m.sb.Append(isStatic ? "Cs" : "C");
        return m.sb.ToString();
    }

    public static string MangleDestructor(IReadOnlyList<string> ownerPath, bool isFinalizer = false)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(ownerPath);
        m.sb.Append(isFinalizer ? "Df" : "D");
        return m.sb.ToString();
    }

    public static string MangleOperator(IReadOnlyList<string> ownerPath, uint opOrSysId)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(ownerPath);
        m.sb.Append('O');
        m.sb.Append(opOrSysId.ToString("X4"));
        return m.sb.ToString();
    }

    public static string MangleClosure(IReadOnlyList<string> modulePath, uint closureId, bool isInvoke = false)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(modulePath);
        m.sb.Append('L');
        m.sb.Append(ToBase36(closureId));
        if (isInvoke)
            m.sb.Append('v');
        return m.sb.ToString();
    }

    /// <summary>Synthesized glue thunk tags: <c>c</c>=Copy, <c>m</c>=Move, <c>d</c>=Drop, <c>n</c>=New, <c>v</c>=VTable.</summary>
    public static string MangleGlue(IReadOnlyList<string> ownerPath, char glueKind)
    {
        if (glueKind is not ('c' or 'm' or 'd' or 'n' or 'v'))
            throw new ArgumentOutOfRangeException(nameof(glueKind), glueKind, "Expected c, m, d, n, or v.");
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(ownerPath);
        m.sb.Append('Y');
        m.sb.Append(glueKind);
        return m.sb.ToString();
    }

    /// <summary>Computes a deterministic 64-bit FNV-1a-style hash over a mangled name for <c>InstHash</c> lookup acceleration.</summary>
    public static ulong ComputeInstHash(string mangledName)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(mangledName);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(utf8, digest);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(digest[..8]);
    }

    private static string MangleTaggedMember(IReadOnlyList<string> ownerPath, char tag, string memberName)
    {
        var m = new EilMangler();
        m.sb.Append("_E");
        m.WritePath(ownerPath);
        m.sb.Append(tag);
        m.sb.Append(memberName.Length);
        m.sb.Append(memberName);
        return m.sb.ToString();
    }

    private void WritePath(IReadOnlyList<string> segments)
    {
        if (segments.Count == 0)
            return;

        // Check longest matching prefix first for maximum substitution compression.
        var prefix = new StringBuilder();
        int matchedCount = 0;
        int matchedId = -1;

        for (int i = 0; i < segments.Count; i++)
        {
            if (i > 0) prefix.Append("::");
            prefix.Append(segments[i]);
            if (substitutions.TryGetValue(prefix.ToString(), out int id))
            {
                matchedCount = i + 1;
                matchedId = id;
            }
        }

        if (matchedId >= 0)
            WriteSubstitution(matchedId);

        prefix.Clear();
        for (int i = 0; i < matchedCount; i++)
        {
            if (i > 0) prefix.Append("::");
            prefix.Append(segments[i]);
        }

        for (int i = matchedCount; i < segments.Count; i++)
        {
            string seg = segments[i];
            sb.Append(seg.Length);
            sb.Append(seg);
            if (i > 0) prefix.Append("::");
            prefix.Append(seg);
            string key = prefix.ToString();
            if (!substitutions.ContainsKey(key))
                substitutions[key] = substitutions.Count;
        }
    }

    private void WriteArg(EilMangleArg arg)
    {
        if (!arg.IsConst)
        {
            WritePath(arg.TypeSegments);
            return;
        }

        sb.Append('K');
        WritePath(arg.TypeSegments);
        byte[] bytes = arg.ConstBytes ?? [];
        if (bytes.Length <= InlineConstThresholdBytes)
        {
            sb.Append('B');
            sb.Append(bytes.Length.ToString("X2"));
            sb.Append(Convert.ToHexString(bytes));
        }
        else
        {
            // True 128-bit cryptographic digest (32 hex chars). Exact bytes live in GenericArgsBlob.
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(bytes, digest);
            sb.Append('H');
            sb.Append(Convert.ToHexString(digest[..16]));
        }
    }

    private void WriteSubstitution(int id)
    {
        sb.Append('S');
        if (id > 0)
            sb.Append(ToBase36((uint)(id - 1)));
        sb.Append('_');
    }

    private static string ToBase36(uint value)
    {
        if (value == 0) return "0";
        Span<char> buf = stackalloc char[8];
        int pos = buf.Length;
        while (value > 0)
        {
            buf[--pos] = Base36[value % 36];
            value /= 36;
        }
        return new string(buf[pos..]);
    }
}
