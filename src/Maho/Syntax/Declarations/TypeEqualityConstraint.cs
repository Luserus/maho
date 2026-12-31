namespace Maho.Syntax;

/// <summary>A type-equality constraint inside a <c>where</c> clause (e.g. <c>where A.Item is B.Item</c>).</summary>
internal sealed class TypeEqualityConstraint : TypeConstraint
{
    public TypeSyntax LeftType { get; }
    public Token IsKeyword { get; }
    public TypeSyntax RightType { get; }

    /// <summary>Creates a <c>LeftType is RightType</c> associated-type equality constraint.</summary>
    public TypeEqualityConstraint(TypeSyntax leftType, Token isKeyword, TypeSyntax rightType)
    {
        LeftType = leftType;
        IsKeyword = isKeyword;
        RightType = rightType;
    }
}

