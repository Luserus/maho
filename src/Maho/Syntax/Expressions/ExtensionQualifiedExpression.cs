using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>
/// A selective extension namespace qualification expression:
/// <c>ob.&lt;extension Std.Text, Other.Text&gt;.Member</c> or <c>ob.&lt;extension Std.Text&gt;.&lt;Trait&gt;.Member</c>.
/// </summary>
internal sealed class ExtensionQualifiedExpression : Expression
{
    public Expression Target { get; }
    public Token Dot { get; }
    public Token LessThan { get; }
    public Token ExtensionKeyword { get; }
    public IReadOnlyList<NamedSyntax> Namespaces { get; }
    public Token GreaterThan { get; }

    public ExtensionQualifiedExpression(
        Expression target,
        Token dot,
        Token lessThan,
        Token extensionKeyword,
        IReadOnlyList<NamedSyntax> namespaces,
        Token greaterThan)
    {
        Target = target;
        Dot = dot;
        LessThan = lessThan;
        ExtensionKeyword = extensionKeyword;
        Namespaces = namespaces;
        GreaterThan = greaterThan;
    }
}

