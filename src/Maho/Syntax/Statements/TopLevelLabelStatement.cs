namespace Maho.Syntax;

/// <summary>A label in a pragma-enabled top-level statement body.</summary>
internal sealed class TopLevelLabelStatement : TopLevelStatement
{
    public Token Identifier { get; }
    public Token Colon { get; }

    /// <summary> Creates a top-level label statement for <paramref name="identifier"/>. </summary>
    public TopLevelLabelStatement(Token identifier, Token colon)
    {
        Identifier = identifier;
        Colon = colon;
    }
}
