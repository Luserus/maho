namespace Maho.Syntax;

/// <summary> Pattern that binds an expression to a variable name, e.g. <c>x</c> or <c>mut x</c>. </summary>
internal sealed class VariablePattern : PatternSyntax
{
    public Token? MutKeyword { get; }
    public NamedSyntax Name { get; }

    /// <summary> Creates a variable-binding pattern for <paramref name="name"/>. </summary>
    public VariablePattern(NamedSyntax name, Token? mutKeyword = null)
    {
        MutKeyword = mutKeyword;
        Name = name;
    }
}

