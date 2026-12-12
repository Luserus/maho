using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Tuple of names used as a declarator in tuple variable declarations, e.g. <c>Type (a, b, c);</c>. </summary>
internal sealed class TupleName : NamedSyntax
{
    /// <summary> Opening parenthesis token. </summary>
    public Token OpenParen { get; }

    /// <summary> Comma-separated names in the tuple. </summary>
    public SeparatedSyntaxList<NamedSyntax> Elements { get; }

    /// <summary> Optional per-element binding modifiers (e.g. <c>mut</c>) aligned with <see cref="Elements"/>. </summary>
    public IReadOnlyList<Token?>? MutKeywords { get; }

    /// <summary> Closing parenthesis token. </summary>
    public Token CloseParen { get; }

    /// <summary> Creates one tuple name node. </summary>
    public TupleName(Token openParen, SeparatedSyntaxList<NamedSyntax> elements, Token closeParen, IReadOnlyList<Token?>? mutKeywords = null)
    {
        OpenParen = openParen;
        Elements = elements;
        MutKeywords = mutKeywords;
        CloseParen = closeParen;
    }

    /// <summary> Returns the optional <c>mut</c> keyword attached to element <paramref name="index"/>. </summary>
    public Token? GetMutKeyword(int index)
        => MutKeywords is not null && index >= 0 && index < MutKeywords.Count ? MutKeywords[index] : null;
}
