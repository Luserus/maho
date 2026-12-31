namespace Maho.Resolution;

/// <summary>Represents the semantic state of a type reference in the compiler.</summary>
internal enum TypeRefKind : byte
{
    /// <summary>The type reference has not yet been processed by the resolution pass.</summary>
    Unresolved = 0,
    /// <summary>The type reference is omitted or 'var', pending expression-level type inference.</summary>
    Inferred,
    /// <summary>A per-body type inference variable (<c>?T_i</c>) allocated by <c>InferenceContext</c>.</summary>
    TypeVar,
    /// <summary>The type reference failed to resolve or is syntactically invalid.</summary>
    Error,
    /// <summary>The type reference was successfully resolved to a concrete symbol.</summary>
    Resolved,
    /// <summary>Pointer type (<c>T*</c>).</summary>
    Pointer,
    /// <summary>Reference type (<c>T&amp;</c>).</summary>
    Reference,
    /// <summary>Managed interior reference type (<c>ref T</c> or <c>ref mut T</c>).</summary>
    ManagedReference,
    /// <summary>Dynamically sized slice type (<c>T[]</c>, <c>T[,]</c>).</summary>
    Slice,
    /// <summary>Fixed-size inline array type (<c>T[size]</c>).</summary>
    Array,
    /// <summary>Optional type (<c>T?</c>).</summary>
    Optional,
    /// <summary>Tuple type (<c>(T1, T2)</c>).</summary>
    Tuple,
    /// <summary>Union type (<c>(T1 | T2)</c>).</summary>
    Union,
    /// <summary>Untagged sum type modifier (<c>untagged T</c>).</summary>
    Untagged,
    /// <summary>Dynamic existential type modifier (<c>dyn T</c>).</summary>
    Dyn,
    /// <summary>Return-position-only opaque concrete type modifier (<c>some Trait</c>).</summary>
    Opaque,
    /// <summary>Function pointer type (<c>func(params) -&gt; ReturnType</c>).</summary>
    Function,
    /// <summary>Compile-time literal type (uncollapsed integer, float, string, or char literal).</summary>
    Literal,
    /// <summary>Never / bottom type (<c>Std.Never</c>).</summary>
    Never,
    /// <summary>Storage alias type (<c>ref T</c> or <c>mut ref T</c>).</summary>
    Alias,
    /// <summary>Lifetime argument (<c>'a</c>, <c>'static</c>).</summary>
    Lifetime,
    /// <summary>Variadic pack element index type (<c>TElements...[N]</c>).</summary>
    PackIndex,
    /// <summary>Implementing/enclosing <c>self</c> type inside an trait signature.</summary>
    Self,
    /// <summary>Associated type projection (<c>T.Item</c>, <c>self.Item&lt;'a&gt;</c>, or <c>(T as Iface).Item</c>).</summary>
    AssociatedTypeProjection
}
