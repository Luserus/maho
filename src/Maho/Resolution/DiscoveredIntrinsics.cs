using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Text;

namespace Maho.Resolution;

internal sealed class DiscoveredIntrinsics
{
    public AttributeSymbol? IntrinsicTypeAttribute { get; internal set; }
    public AttributeSymbol? IntrinsicConstTypeAttribute { get; internal set; }

    private readonly Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> intrinsics =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> constIntrinsics =
        new(StringComparer.Ordinal);

    public bool TryGet(string name, out SymbolHandle handle) => TryGetFrom(intrinsics, name, out handle);
    public bool TryGetConst(string name, out SymbolHandle handle) => TryGetFrom(constIntrinsics, name, out handle);

    private static bool TryGetFrom(
        Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> map,
        string name,
        out SymbolHandle handle)
    {
        if (map.TryGetValue(name, out var entry))
        {
            handle = entry.Handle;
            return true;
        }

        handle = default;
        return false;
    }

    public bool Contains(string name) => intrinsics.ContainsKey(name);
    public bool ContainsConst(string name) => constIntrinsics.ContainsKey(name);

    public bool TryGetIntrinsicName(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? intrinsicName)
        => TryGetIntrinsicNameFrom(intrinsics, handle, out intrinsicName);

    public bool TryGetConstIntrinsicName(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? intrinsicName)
        => TryGetIntrinsicNameFrom(constIntrinsics, handle, out intrinsicName);

    private static bool TryGetIntrinsicNameFrom(
        Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> map,
        SymbolHandle handle,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? intrinsicName)
    {
        foreach (var (key, value) in map)
        {
            if (value.Handle == handle)
            {
                intrinsicName = key;
                return true;
            }
        }

        intrinsicName = null;
        return false;
    }

    public bool TryGetDeclarationInfo(string name, out TextSpan span, out SourceText? source)
        => TryGetDeclarationInfoFrom(intrinsics, name, out span, out source);

    public bool TryGetConstDeclarationInfo(string name, out TextSpan span, out SourceText? source)
        => TryGetDeclarationInfoFrom(constIntrinsics, name, out span, out source);

    private static bool TryGetDeclarationInfoFrom(
        Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> map,
        string name,
        out TextSpan span,
        out SourceText? source)
    {
        if (map.TryGetValue(name, out var entry))
        {
            span = entry.Span;
            source = entry.Source;
            return true;
        }

        span = default;
        source = null;
        return false;
    }

    public void Register(string name, SymbolHandle handle, TextSpan span, SourceText? source) =>
        intrinsics[name] = (handle, source, span);

    public void RegisterConst(string name, SymbolHandle handle, TextSpan span, SourceText? source) =>
        constIntrinsics[name] = (handle, source, span);

    public IEnumerable<KeyValuePair<string, SymbolHandle>> All =>
        intrinsics.Select(static kv => new KeyValuePair<string, SymbolHandle>(kv.Key, kv.Value.Handle));

    public IEnumerable<KeyValuePair<string, SymbolHandle>> AllConst =>
        constIntrinsics.Select(static kv => new KeyValuePair<string, SymbolHandle>(kv.Key, kv.Value.Handle));

    public DiscoveredIntrinsics Clone()
    {
        var clone = new DiscoveredIntrinsics
        {
            IntrinsicTypeAttribute = IntrinsicTypeAttribute,
            IntrinsicConstTypeAttribute = IntrinsicConstTypeAttribute
        };

        foreach (var (key, value) in intrinsics)
            clone.intrinsics[key] = value;

        foreach (var (key, value) in constIntrinsics)
            clone.constIntrinsics[key] = value;

        return clone;
    }
}
