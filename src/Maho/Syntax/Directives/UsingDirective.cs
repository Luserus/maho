namespace Maho.Syntax;

/// <summary>Declares a using directive that imports a namespace into the current scope.</summary>
internal sealed class UsingDirective : Directive
{
    public Token? GlobalKeyword { get; }
    public Token Keyword { get; }
    public NamedSyntax Namespace { get; }
    public Token Semicolon { get; }
    public bool IsGlobal => GlobalKeyword is not null;

    /// <summary> Creates one <c>using</c> (or <c>global using</c>) directive node. </summary>
    public UsingDirective(Token keyword, NamedSyntax @namespace, Token semicolon, Token? globalKeyword = null)
    {
        GlobalKeyword = globalKeyword;
        Keyword = keyword;
        Namespace = @namespace;
        Semicolon = semicolon;
    }
}
