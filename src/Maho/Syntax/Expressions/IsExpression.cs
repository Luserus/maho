namespace Maho.Syntax;

/// <summary> Runtime/static type-check expression using the contextual 'is' keyword, e.g. <c>expr is Type</c> or <c>expr is Type name</c>. </summary>
internal sealed class IsExpression : Expression
{
    /// <summary> Expression being tested. </summary>
    public Expression Expression { get; internal set; }
    /// <summary> The 'is' contextual keyword token. </summary>
    public Token IsKeyword { get; }
    /// <summary> Target type syntax. </summary>
    public TypeSyntax Type { get; }
    /// <summary> Optional binding identifier introduced on a successful match (e.g. <c>if (x is Derived d)</c>). </summary>
    public Token? PatternBinding { get; }

    /// <summary> Creates one 'is' type-check expression node. </summary>
    public IsExpression(Expression expression, Token isKeyword, TypeSyntax type, Token? patternBinding = null)
    {
        Expression = expression;
        IsKeyword = isKeyword;
        Type = type;
        PatternBinding = patternBinding;
    }
}

