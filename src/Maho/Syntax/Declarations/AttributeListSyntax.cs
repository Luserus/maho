namespace Maho.Syntax;

/// <summary> One bracketed list of attribute applications attached to a declaration or module. </summary>
internal sealed class AttributeListSyntax : CompositeSyntaxNode
{
    /// <summary> Opening bracket token. </summary>
    public Token OpenBracket { get; }
    /// <summary> Optional contextual target token (e.g. <c>module</c> in <c>[module: ...]</c> or <c>field</c> in <c>[field: ...]</c>). </summary>
    public Token? TargetToken { get; }
    /// <summary> Optional colon token following <see cref="TargetToken"/>. </summary>
    public Token? ColonToken { get; }
    /// <summary> Applied attributes in source order. </summary>
    public SeparatedSyntaxList<AttributeApplication> Attributes { get; }
    /// <summary> Closing bracket token. </summary>
    public Token CloseBracket { get; }
    /// <summary> Whether this attribute list targets the entire module (<c>[module: ...]</c>). </summary>
    public bool IsModuleTarget => TargetToken?.Value == "module";
    /// <summary> Whether this attribute list targets a property's backing field (<c>[field: ...]</c>). </summary>
    public bool IsFieldTarget => TargetToken?.MatchingKind == MatchingKeywordKind.Field;

    /// <summary> Creates one parsed attribute list. </summary>
    public AttributeListSyntax(Token openBracket, SeparatedSyntaxList<AttributeApplication> attributes, Token closeBracket, Token? targetToken = null, Token? colonToken = null)
    {
        OpenBracket = openBracket;
        TargetToken = targetToken;
        ColonToken = colonToken;
        Attributes = attributes;
        CloseBracket = closeBracket;
    }
}