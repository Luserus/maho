namespace Maho.Syntax;

/// <summary> Local macro invocation declaration within a block or statement body (e.g. '$swap(a, b);'). </summary>
internal sealed class LocalMacroInvocationDeclaration : LocalDeclaration
{
    /// <summary> The macro invocation expression. </summary>
    public MacroInvocationExpression Invocation { get; }

    /// <summary> The optional terminating semicolon token. </summary>
    public Token? Semicolon { get; }

    /// <summary> Initializes a new <see cref="LocalMacroInvocationDeclaration"/> node from a macro invocation expression and optional semicolon. </summary>
    public LocalMacroInvocationDeclaration(MacroInvocationExpression invocation, Token? semicolon)
    {
        Invocation = invocation;
        Semicolon = semicolon;
    }
}
