namespace Maho.Resolution;

/// <summary>Represents the kind of a compiler-constructed special semantic type.</summary>
internal enum SemanticTypeKind : byte
{
    Pointer,
    Reference,
    ManagedReference,
    Slice,
    Array,
    Optional,
    Tuple,
    Union,
    Untagged,
    Dyn,
    Opaque,
    Function,
    Literal,
    Generic,
    Alias,
    Conformance,
    DerivedSelf,
    Lifetime,
    PackIndex,
    Self,
    Projection,
    Forall
}
