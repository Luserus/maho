namespace Maho.Syntax;

/// <summary>A higher-ranked lifetime quantifier type or trait bound (<c>for&lt;'a, 'b&gt; Type</c>).</summary>
internal sealed class ForallLifetimeTypeSyntax : TypeSyntax
{
    public Token ForKeyword { get; }
    public Token LessThan { get; }
    public SeparatedSyntaxList<LifetimeTypeSyntax> Lifetimes { get; }
    public Token GreaterThan { get; }
    public TypeSyntax InnerType { get; }

    /// <summary>Creates a <c>for&lt;'a, ...&gt; InnerType</c> AST node.</summary>
    public ForallLifetimeTypeSyntax(
        Token forKeyword,
        Token lessThan,
        SeparatedSyntaxList<LifetimeTypeSyntax> lifetimes,
        Token greaterThan,
        TypeSyntax innerType)
    {
        ForKeyword = forKeyword;
        LessThan = lessThan;
        Lifetimes = lifetimes;
        GreaterThan = greaterThan;
        InnerType = innerType;
    }
}

