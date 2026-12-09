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

    /// <summary>Attempts to retrieve the symbol handle for a non-const intrinsic type by name.</summary>
    public bool TryGet(string name, out SymbolHandle handle) => TryGetFrom(intrinsics, name, out handle);
    /// <summary>Attempts to retrieve the symbol handle for a compile-time const intrinsic type by name.</summary>
    public bool TryGetConst(string name, out SymbolHandle handle) => TryGetFrom(constIntrinsics, name, out handle);

    /// <summary>Looks up a symbol handle by name in the specified intrinsic map.</summary>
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

    /// <summary>Determines whether a non-const intrinsic type with the specified name is registered.</summary>
    public bool Contains(string name) => intrinsics.ContainsKey(name);
    /// <summary>Determines whether a compile-time const intrinsic type with the specified name is registered.</summary>
    public bool ContainsConst(string name) => constIntrinsics.ContainsKey(name);

    /// <summary>Attempts to find the registered non-const intrinsic name associated with the given symbol handle.</summary>
    public bool TryGetIntrinsicName(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? intrinsicName)
        => TryGetIntrinsicNameFrom(intrinsics, handle, out intrinsicName);

    /// <summary>Attempts to find the registered const intrinsic name associated with the given symbol handle.</summary>
    public bool TryGetConstIntrinsicName(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? intrinsicName)
        => TryGetIntrinsicNameFrom(constIntrinsics, handle, out intrinsicName);

    /// <summary>Searches an intrinsic map for the name registered for the specified symbol handle.</summary>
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

    /// <summary>Attempts to retrieve the declaration span and source text for a non-const intrinsic type.</summary>
    public bool TryGetDeclarationInfo(string name, out TextSpan span, out SourceText? source)
        => TryGetDeclarationInfoFrom(intrinsics, name, out span, out source);

    /// <summary>Attempts to retrieve the declaration span and source text for a compile-time const intrinsic type.</summary>
    public bool TryGetConstDeclarationInfo(string name, out TextSpan span, out SourceText? source)
        => TryGetDeclarationInfoFrom(constIntrinsics, name, out span, out source);

    /// <summary>Looks up the declaration span and source text for an intrinsic name in the specified map.</summary>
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

    /// <summary>
    /// Registers a non-const intrinsic type mapping with its declaration location.
    /// </summary>
    /// <param name="name">The intrinsic type name.</param>
    /// <param name="handle">The resolved symbol handle for the type.</param>
    /// <param name="span">The source text span of the intrinsic declaration.</param>
    /// <param name="source">The source text containing the declaration, if available.</param>
    public void Register(string name, SymbolHandle handle, TextSpan span, SourceText? source) =>
        intrinsics[name] = (handle, source, span);

    /// <summary>
    /// Registers a compile-time const intrinsic type mapping with its declaration location.
    /// </summary>
    /// <param name="name">The const intrinsic type name.</param>
    /// <param name="handle">The resolved symbol handle for the type.</param>
    /// <param name="span">The source text span of the intrinsic declaration.</param>
    /// <param name="source">The source text containing the declaration, if available.</param>
    public void RegisterConst(string name, SymbolHandle handle, TextSpan span, SourceText? source) =>
        constIntrinsics[name] = (handle, source, span);

    public IEnumerable<KeyValuePair<string, SymbolHandle>> All =>
        intrinsics.Select(static kv => new KeyValuePair<string, SymbolHandle>(kv.Key, kv.Value.Handle));

    public IEnumerable<KeyValuePair<string, SymbolHandle>> AllConst =>
        constIntrinsics.Select(static kv => new KeyValuePair<string, SymbolHandle>(kv.Key, kv.Value.Handle));

    /// <summary>Creates a shallow copy of this intrinsic registry for isolated downstream context branching.</summary>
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
