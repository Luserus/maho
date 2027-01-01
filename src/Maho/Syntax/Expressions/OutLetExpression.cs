namespace Maho.Syntax;

/// <summary>
/// Inline <c>out let</c> call-argument declaration (<c>out let [mut] x[: T]</c>, <c>&amp;out let [mut] x[: T]</c>, or <c>out let _</c>).
/// Declares the variable in the enclosing statement scope and binds it as an out argument.
/// </summary>
internal sealed class OutLetExpression : Expression
{
    public Token? AmpersandToken { get; }
    public Token OutToken { get; }
    public Token LetToken { get; }
    public Token? MutToken { get; }
    public Token Identifier { get; }
    public Token? ColonToken { get; }
    public TypeSyntax? ExplicitType { get; }
    public bool IsDiscard => Identifier.Value == "_";
    public bool IsMutable => MutToken is not null;
    public bool HasAddressOf => AmpersandToken is not null;

    public OutLetExpression(
        Token? ampersandToken,
        Token outToken,
        Token letToken,
        Token? mutToken,
        Token identifier,
        Token? colonToken = null,
        TypeSyntax? explicitType = null)
    {
        AmpersandToken = ampersandToken;
        OutToken = outToken;
        LetToken = letToken;
        MutToken = mutToken;
        Identifier = identifier;
        ColonToken = colonToken;
        ExplicitType = explicitType;
    }
}

