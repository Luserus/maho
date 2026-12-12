namespace Maho.Syntax;

/// <summary> Wildcard pattern (<c>_</c>). </summary>
internal sealed class WildcardPattern : PatternSyntax
{
    public Token Underscore { get; }

    /// <summary> Creates a wildcard pattern from the <c>_</c> token. </summary>
    public WildcardPattern(Token underscore)
    {
        Underscore = underscore;
    }
}

