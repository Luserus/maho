namespace Maho.Syntax;

/// <summary>Declares a using directive that imports a namespace (or selective extensions via <c>using extension Ns for Type;</c>) into the current scope.</summary>
internal sealed class UsingDirective : Directive
{
    public Token? GlobalKeyword { get; }
    public Token Keyword { get; }
    public Token? ExtensionKeyword { get; }
    public NamedSyntax Namespace { get; }
    public Token? ForKeyword { get; }
    public TypeSyntax? TargetType { get; }
    public Token Semicolon { get; }
    public bool IsGlobal => GlobalKeyword is not null;
    public bool IsExtensionImport => ExtensionKeyword is not null;

    /// <summary> Creates one <c>using</c>, <c>global using</c>, or <c>using extension Ns for Type;</c> directive node. </summary>
    public UsingDirective(
        Token keyword,
        NamedSyntax @namespace,
        Token semicolon,
        Token? globalKeyword = null,
        Token? extensionKeyword = null,
        Token? forKeyword = null,
        TypeSyntax? targetType = null)
    {
        GlobalKeyword = globalKeyword;
        Keyword = keyword;
        ExtensionKeyword = extensionKeyword;
        Namespace = @namespace;
        ForKeyword = forKeyword;
        TargetType = targetType;
        Semicolon = semicolon;
    }
}
