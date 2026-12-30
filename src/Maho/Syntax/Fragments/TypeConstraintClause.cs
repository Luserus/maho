namespace Maho.Syntax;

internal sealed class TypeConstraintClause : CompositeSyntaxNode
{
    public Token Keyword { get; }
    public SimpleName? GenericParameter { get; }
    public Token? Colon { get; }
    public SeparatedSyntaxList<TypeConstraint> Constraints { get; }
    public bool IsValueClause => Colon is null;

    /// <summary> Initializes a new generic type, lifetime, or value constraint clause node. </summary>
    public TypeConstraintClause(Token keyword, SimpleName? genericParameter, Token? colon, SeparatedSyntaxList<TypeConstraint> constraints)
    {
        Keyword = keyword;
        GenericParameter = genericParameter;
        Colon = colon;
        Constraints = constraints;
    }
}