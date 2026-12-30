using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>Declaration-site variance modifier on a generic type parameter.</summary>
internal enum GenericParameterVariance : byte
{
    Invariant = 0,
    Covariant = 1,
    Contravariant = 2
}

/// <summary>One declared generic parameter, optionally variadic or constrained to a compile-time value kind.</summary>
internal sealed class GenericParameterSyntax : CompositeSyntaxNode
{
    public Token? VarianceToken { get; }
    public GenericParameterVariance Variance { get; }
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
        TypeSyntax? constantType = null,
        Token? varianceToken = null,
        GenericParameterVariance variance = GenericParameterVariance.Invariant)
    {
        VarianceToken = varianceToken;
        Variance = variance;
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