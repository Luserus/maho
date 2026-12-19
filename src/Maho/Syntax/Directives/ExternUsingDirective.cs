namespace Maho.Syntax;

/// <summary> Declares an <c>extern alias &lt;Alias&gt;;</c> directive importing a disambiguated external module alias. </summary>
internal sealed class ExternUsingDirective : Directive
{
    public Token ExternKeyword { get; }
    public Token AliasKeyword { get; }
    public NamedSyntax AliasName { get; }
    public Token Semicolon { get; }

    /// <summary> Creates one <c>extern alias</c> directive node. </summary>
    public ExternUsingDirective(Token externKeyword, Token aliasKeyword, NamedSyntax aliasName, Token semicolon)
    {
        ExternKeyword = externKeyword;
        AliasKeyword = aliasKeyword;
        AliasName = aliasName;
        Semicolon = semicolon;
    }
}

