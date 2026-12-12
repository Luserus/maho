using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>One declared generic parameter, optionally variadic or constrained to a compile-time value kind.</summary>
internal sealed class GenericParameterSyntax : SyntaxNode
{
    public Token Identifier { get; }
    public IReadOnlyList<Token> Ellipsis { get; }
    public Token? Colon { get; }
    public Token? ValueKindToken { get; }
    public GenericParameterKind Kind { get; }
    public TypeSyntax? ConstantType { get; }
    public Token? EqualsToken { get; }
    public TypeSyntax? DefaultType { get; }
    public IReadOnlyList<Token> OutlivesLifetimes { get; }
    public bool IsVariadic => Ellipsis.Count != 0;

    /// <summary> Initializes a new <see cref="GenericParameterSyntax"/> node, defaulting <see cref="OutlivesLifetimes"/> to an empty list when omitted. </summary>
    public GenericParameterSyntax(
        Token identifier,
        IReadOnlyList<Token> ellipsis,
        Token? colon,
        Token? valueKindToken,
        GenericParameterKind kind,
        Token? equalsToken = null,
        TypeSyntax? defaultType = null,
        IReadOnlyList<Token>? outlivesLifetimes = null,
        TypeSyntax? constantType = null)
    {
        Identifier = identifier;
        Ellipsis = ellipsis;
        Colon = colon;
        ValueKindToken = valueKindToken;
        Kind = kind;
        ConstantType = constantType;
        EqualsToken = equalsToken;
        DefaultType = defaultType;
        OutlivesLifetimes = outlivesLifetimes ?? [];
    }
}