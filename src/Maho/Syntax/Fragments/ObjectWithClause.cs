namespace Maho.Syntax;

/// <summary> Object-style <c>with</c> initializer clause for creation expressions. </summary>
internal sealed class ObjectWithClause : CompositeSyntaxNode
{
    /// <summary> With keyword token. </summary>
    public Token WithKeyword { get; }
    /// <summary> Initializer body after the with keyword. </summary>
    public TypeInitializer Initializer { get; }

    /// <summary> Creates one object-style with clause. </summary>
    public ObjectWithClause(Token withKeyword, TypeInitializer initializer)
    {
        WithKeyword = withKeyword;
        Initializer = initializer;
    }
}