namespace Maho.Syntax;

/// <summary> Pattern matching a field inside a struct variant pattern, e.g. <c>x</c> or <c>x: pattern</c>. </summary>
internal sealed class FieldPatternSyntax : CompositeSyntaxNode
{
    public NamedSyntax FieldName { get; }
    public Token? ColonToken { get; }
    public PatternSyntax Pattern { get; }

    /// <summary> Creates a field pattern matching <paramref name="fieldName"/> against <paramref name="pattern"/>. </summary>
    public FieldPatternSyntax(NamedSyntax fieldName, Token? colonToken, PatternSyntax pattern)
    {
        FieldName = fieldName;
        ColonToken = colonToken;
        Pattern = pattern;
    }
}

