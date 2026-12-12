namespace Maho.Syntax;

internal sealed class TypeTypeConstraint : TypeConstraint
{
    public TypeSyntax Type { get; }

    /// <summary> Creates one type constraint node requiring a base or interface type. </summary>
    public TypeTypeConstraint(TypeSyntax type) => Type = type;
}