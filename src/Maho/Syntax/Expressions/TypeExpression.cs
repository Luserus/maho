namespace Maho.Syntax;

/// <summary>
/// Explicit type expression: &lt;TypeSyntax&gt;, allowing composite or postfix-modified types
/// such as <c>&lt;Box&lt;T&gt;?&gt;.StaticFunc</c> or <c>&lt;Int32?&gt;.None</c> to appear
/// unambiguously as expressions (for example, static member receivers).
/// </summary>
internal sealed class TypeExpression : Expression
{
    public Token LessThan { get; }
    public TypeSyntax Type { get; }
    public Token GreaterThan { get; }

    /// <summary> Initializes a new explicit type expression node. </summary>
    public TypeExpression(Token lessThan, TypeSyntax type, Token greaterThan)
    {
        LessThan = lessThan;
        Type = type;
        GreaterThan = greaterThan;
    }
}

