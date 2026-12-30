using System;
using System.Collections.Generic;
using EishoCodec;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Resolves Eisho's LLVM type descriptor strings (e.g. <c>i64</c>, <c>ptr</c>, <c>{ ptr, i64 }</c>,
/// <c>[16 x i8]</c>, <c>%__eisho_TypeInfo</c>) into native <see cref="LlvmTypeRef"/> handles.
/// </summary>
internal sealed class LlvmNativeTypeResolver
{
    private readonly LlvmCApi api;
    private readonly LlvmContextRef ctx;
    private readonly Dictionary<string, LlvmTypeRef> cache = new(StringComparer.Ordinal);

    public LlvmNativeTypeResolver(LlvmCApi api, LlvmContextRef ctx)
    {
        this.api = api;
        this.ctx = ctx;
    }

    public void RegisterNamed(string name, LlvmTypeRef type)
    {
        string key = name.StartsWith('%') ? name : "%" + name;
        cache[key] = type;
    }

    public bool TryResolveCached(string typeSpec, out LlvmTypeRef type)
        => cache.TryGetValue(typeSpec.Trim(), out type);

    public LlvmTypeRef Resolve(string typeSpec)
    {
        string s = typeSpec.Trim();
        if (cache.TryGetValue(s, out var cached))
            return cached;

        var resolved = ParseType(s);
        cache[s] = resolved;
        return resolved;
    }

    private LlvmTypeRef ParseType(string s)
    {
        switch (s)
        {
            case "void": return api.VoidType(ctx);
            case "i1": return api.Int1Type(ctx);
            case "i8": return api.Int8Type(ctx);
            case "i16": return api.Int16Type(ctx);
            case "i32": return api.Int32Type(ctx);
            case "i64": return api.Int64Type(ctx);
            case "i128": return api.Int128Type(ctx);
            case "half": return api.HalfType(ctx);
            case "float": return api.FloatType(ctx);
            case "double": return api.DoubleType(ctx);
            case "fp128": return api.FP128Type(ctx);
            case "ptr": return api.PtrType(ctx);
        }

        if (s.StartsWith('i') && uint.TryParse(s.AsSpan(1), out uint bits) && bits > 0)
            return api.IntType(ctx, bits);

        if (s.StartsWith('[') && s.EndsWith(']'))
        {
            int xIdx = s.IndexOf(" x ", StringComparison.Ordinal);
            if (xIdx > 1 && ulong.TryParse(s.AsSpan(1, xIdx - 1).Trim(), out ulong count))
            {
                var elem = Resolve(s[(xIdx + 3)..^1]);
                return api.ArrayType(elem, count);
            }
        }

        if (s.StartsWith("<{", StringComparison.Ordinal) && s.EndsWith("}>", StringComparison.Ordinal))
        {
            var elems = SplitTopLevel(s[2..^2]);
            var types = new LlvmTypeRef[elems.Count];
            for (int i = 0; i < elems.Count; i++)
                types[i] = Resolve(elems[i]);
            return api.StructType(ctx, types, packed: true);
        }

        if (s.StartsWith('{') && s.EndsWith('}'))
        {
            string inner = s[1..^1].Trim();
            if (inner.Length == 0)
                return api.StructType(ctx, []);
            var elems = SplitTopLevel(inner);
            var types = new LlvmTypeRef[elems.Count];
            for (int i = 0; i < elems.Count; i++)
                types[i] = Resolve(elems[i]);
            return api.StructType(ctx, types, packed: false);
        }

        if (s.StartsWith('%'))
            return api.CreateNamedStruct(ctx, s[1..]);

        return api.PtrType(ctx);
    }

    private static List<string> SplitTopLevel(string inner)
    {
        var result = new List<string>();
        int depth = 0;
        int start = 0;
        for (int i = 0; i < inner.Length; i++)
        {
            char c = inner[i];
            if (c is '{' or '[' or '(') depth++;
            else if (c is '}' or ']' or ')') depth--;
            else if (c == ',' && depth == 0)
            {
                string part = inner[start..i].Trim();
                if (part.Length > 0) result.Add(part);
                start = i + 1;
            }
        }
        string tail = inner[start..].Trim();
        if (tail.Length > 0) result.Add(tail);
        return result;
    }

    public static LlvmCallConv MapCallingConv(CallingConventionKind cc) => cc switch
    {
        CallingConventionKind.StdCall => LlvmCallConv.X86StdCall,
        CallingConventionKind.FastCall => LlvmCallConv.X86FastCall,
        CallingConventionKind.SysV64 => LlvmCallConv.X86_64SysV,
        CallingConventionKind.Win64 => LlvmCallConv.Win64,
        CallingConventionKind.VectorCall => LlvmCallConv.X86VectorCall,
        _ => LlvmCallConv.C
    };
}
