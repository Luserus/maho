namespace Maho.Syntax;

/// <summary> Represents the <c>self</c> type keyword referring to the enclosing or implementing type. </summary>
internal sealed class SelfType : TypeSyntax
{
    /// <summary> The <c>self</c> keyword token. </summary>
    public Token Keyword { get; }

    /// <summary> Initializes a <c>self</c> type syntax node. </summary>
    /// <param name="keyword">The <c>self</c> token.</param>
    public SelfType(Token keyword) => Keyword = keyword;
}

