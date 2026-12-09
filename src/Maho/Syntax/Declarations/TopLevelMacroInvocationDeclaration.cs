namespace Maho.Syntax;

/// <summary> Top-level macro invocation declaration (e.g. '$SomeMacro(args);' or '$SomeMixin;'). </summary>
internal sealed class TopLevelMacroInvocationDeclaration : TopLevelDeclaration
{
    /// <summary> The macro invocation expression. </summary>
    public MacroInvocationExpression Invocation { get; }

    /// <summary> The optional terminating semicolon token. </summary>
    public Token? Semicolon { get; }

    /// <summary> Creates one top-level macro invocation declaration node. </summary>
    public TopLevelMacroInvocationDeclaration(MacroInvocationExpression invocation, Token? semicolon)
    {
        Invocation = invocation;
        Semicolon = semicolon;
    }
}
