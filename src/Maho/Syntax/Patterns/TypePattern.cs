namespace Maho.Syntax;

/// <summary> Pattern matching a type in a union or type check, e.g. <c>a: A</c>, <c>mut a: A</c>, <c>_: A</c>, or <c>A</c>. </summary>
internal sealed class TypePattern : PatternSyntax
{
    public Token? MutKeyword { get; }
    public NamedSyntax? Variable { get; }
    public Token? ColonToken { get; }
    public TypeSyntax Type { get; }

    /// <summary> Creates a type pattern matching <paramref name="type"/> and optionally binding <paramref name="variable"/>. </summary>
    public TypePattern(TypeSyntax type, NamedSyntax? variable = null, Token? colonToken = null, Token? mutKeyword = null)
    {
        MutKeyword = mutKeyword;
        Variable = variable;
        ColonToken = colonToken;
        Type = type;
    }
}

