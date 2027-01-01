using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>Registry of discovered <c>[IntrinsicType]</c> and <c>[IntrinsicConstType]</c> declarations indexed by name and enum kind.</summary>
internal sealed class DiscoveredIntrinsics
{
    public AttributeSymbol? IntrinsicTypeAttribute { get; internal set; }
    public AttributeSymbol? IntrinsicConstTypeAttribute { get; internal set; }

    private readonly Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> intrinsics =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, (SymbolHandle Handle, SourceText? Source, TextSpan Span)> constIntrinsics =
        new(StringComparer.Ordinal);

    private readonly SymbolHandle[] handlesByKind = new SymbolHandle[(int)IntrinsicTypeKind.CheckedSteppingRangeInclusive + 1];
    private readonly Dictionary<SymbolHandle, IntrinsicTypeKind> kindByHandle = [];
    private readonly SymbolHandle[] constHandlesByKind = new SymbolHandle[(int)IntrinsicConstTypeKind.Target + 1];
    private readonly Dictionary<SymbolHandle, IntrinsicConstTypeKind> constKindByHandle = [];

    /// <summary>Attempts to retrieve the symbol handle for a non-const intrinsic type by enum kind in O(1) without strings.</summary>
    public bool TryGet(IntrinsicTypeKind kind, out SymbolHandle handle)
    {
        int idx = (int)kind;
        if ((uint)idx < (uint)handlesByKind.Length && handlesByKind[idx] != default)
        {
            handle = handlesByKind[idx];
            return true;
        }

        handle = default;
        return false;
    }

    /// <summary>Attempts to retrieve the <see cref="IntrinsicTypeKind"/> registered for <paramref name="handle"/> without string materialization.</summary>
    public bool TryGetKind(SymbolHandle handle, out IntrinsicTypeKind kind) =>
        kindByHandle.TryGetValue(handle, out kind);

    /// <summary>Determines whether <paramref name="handle"/> is registered as a non-const intrinsic type.</summary>
    public bool IsIntrinsicType(SymbolHandle handle) =>
        kindByHandle.ContainsKey(handle);

    /// <summary>Attempts to retrieve the symbol handle for a compile-time const intrinsic type by enum kind in O(1) without strings.</summary>
    public bool TryGetConst(IntrinsicConstTypeKind kind, out SymbolHandle handle)
    {
        int idx = (int)kind;
        if ((uint)idx < (uint)constHandlesByKind.Length && constHandlesByKind[idx] != default)
        {
            handle = constHandlesByKind[idx];
            return true;
        }

        handle = default;
        return false;
    }

    /// <summary>Attempts to retrieve the <see cref="IntrinsicConstTypeKind"/> registered for <paramref name="handle"/>.</summary>
    public bool TryGetConstKind(SymbolHandle handle, out IntrinsicConstTypeKind kind) =>
        constKindByHandle.TryGetValue(handle, out kind);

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
    public void Register(string name, SymbolHandle handle, TextSpan span, SourceText? source)
    {
        intrinsics[name] = (handle, source, span);
        if (KnownIntrinsics.TryGetIntrinsicTypeKind(name.AsSpan(), out var kind) && kind != IntrinsicTypeKind.None)
        {
            handlesByKind[(int)kind] = handle;
            kindByHandle[handle] = kind;
        }
    }

    /// <summary>
    /// Registers a compile-time const intrinsic type mapping with its declaration location.
    /// </summary>
    /// <param name="name">The const intrinsic type name.</param>
    /// <param name="handle">The resolved symbol handle for the type.</param>
    /// <param name="span">The source text span of the intrinsic declaration.</param>
    /// <param name="source">The source text containing the declaration, if available.</param>
    public void RegisterConst(string name, SymbolHandle handle, TextSpan span, SourceText? source)
    {
        constIntrinsics[name] = (handle, source, span);
        if (KnownIntrinsics.TryGetIntrinsicConstTypeKind(name.AsSpan(), out var kind) && kind != IntrinsicConstTypeKind.None)
        {
            constHandlesByKind[(int)kind] = handle;
            constKindByHandle[handle] = kind;
        }
    }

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

        Array.Copy(handlesByKind, clone.handlesByKind, handlesByKind.Length);
        foreach (var (key, value) in kindByHandle)
            clone.kindByHandle[key] = value;

        Array.Copy(constHandlesByKind, clone.constHandlesByKind, constHandlesByKind.Length);
        foreach (var (key, value) in constKindByHandle)
            clone.constKindByHandle[key] = value;

        return clone;
    }
}
