namespace Maho.Syntax;

/// <summary> Enumerates the supported prefix modifier shapes for types. </summary>
internal enum PrefixTypeModifierKind
{
    SafeAlias,
    UnsafeAlias,
    ManagedReference,
    Untagged,
    Dyn,
    Some
}
