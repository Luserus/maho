namespace Maho.Resolution;

/// <summary>Discriminates the payload stored in a <see cref="ConstantValue"/>.</summary>
public enum ConstantValueKind : byte
{
    None,
    Unit,
    Bool,
    Int,
    Float,
    Char,
    Str,
    Aggregate
}
