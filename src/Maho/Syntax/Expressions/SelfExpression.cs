namespace Maho.Syntax;

/// <summary> Represents the <c>self</c> keyword in a type-valued expression position (e.g. <c>self.Make()</c> or <c>self.a = val</c>). </summary>
internal sealed class SelfExpression : Expression
{
    /// <summary> The <c>self</c> keyword token. </summary>
    public Token Keyword { get; }

    /// <summary> Initializes a <c>self</c> expression node. </summary>
    /// <param name="keyword">The <c>self</c> token.</param>
    public SelfExpression(Token keyword) => Keyword = keyword;
}

