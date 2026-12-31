namespace Maho.Syntax;

/// <summary>An associated-type binding inside a trait generic argument list (e.g. <c>Iterator&lt;Item = int32&gt;</c>).</summary>
internal sealed class AssociatedTypeBindingSyntax : TypeSyntax
{
    public Token Name { get; }
    public Token EqualsToken { get; }
    public TypeSyntax Type { get; }

    /// <summary>Creates a named associated-type binding <c>Name = Type</c>.</summary>
    public AssociatedTypeBindingSyntax(Token name, Token equalsToken, TypeSyntax type)
    {
        Name = name;
        EqualsToken = equalsToken;
        Type = type;
    }
}

