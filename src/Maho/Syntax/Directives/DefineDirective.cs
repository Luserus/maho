namespace Maho.Syntax;

/// <summary>
/// File-level C#-style boolean conditional symbol directive (<c>#define IDENT</c> or <c>#undef IDENT</c>).
/// Defines/undefines a symbol for deferred <c>#if</c>/<c>#elif</c> evaluation with no macro/text substitution.
/// </summary>
internal sealed class DefineDirective : Directive
{
    /// <summary> The leading <c>#</c> token. </summary>
    public Token HashToken { get; }
    /// <summary> The <c>define</c> or <c>undef</c> identifier token. </summary>
    public Token Keyword { get; }
    /// <summary> The symbol identifier being defined or undefined. </summary>
    public Token Name { get; }
    /// <summary> <see langword="true"/> for <c>#undef</c>; <see langword="false"/> for <c>#define</c>. </summary>
    public bool IsUndef { get; }

    /// <summary> Creates a parsed <c>#define</c> or <c>#undef</c> directive. </summary>
    public DefineDirective(Token hashToken, Token keyword, Token name, bool isUndef)
    {
        HashToken = hashToken;
        Keyword = keyword;
        Name = name;
        IsUndef = isUndef;
    }
}

