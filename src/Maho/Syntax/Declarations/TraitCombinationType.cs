using System.Collections.Generic;
using EishoCodec;

namespace Maho.Syntax;

/// <summary>Represents one additional bound (<c>+ Send</c> or <c>+ !Managed</c>) inside a <see cref="TraitCombinationType"/>.</summary>
internal readonly record struct AdditionalTraitBound(
    Token PlusToken,
    Token? PolarityToken,
    TraitBoundPolarity Polarity,
    TypeSyntax Type);

/// <summary>
/// Represents a parenthesized multi-bound trait combination such as <c>(Display + Send)</c> or
/// <c>(Display + !Managed)</c>, used behind metadata-carrying indirection (<c>&amp;</c>, <c>mut&amp;</c>, <c>Box&lt;...&gt;</c>, <c>ref</c>).
/// </summary>
internal sealed class TraitCombinationType : TypeSyntax
{
    public Token OpenParen { get; }
    public TypeSyntax PrimaryType { get; }
    public IReadOnlyList<AdditionalTraitBound> AdditionalBounds { get; }
    public Token CloseParen { get; }

    public TraitCombinationType(
        Token openParen,
        TypeSyntax primaryType,
        IReadOnlyList<AdditionalTraitBound> additionalBounds,
        Token closeParen)
    {
        OpenParen = openParen;
        PrimaryType = primaryType;
        AdditionalBounds = additionalBounds;
        CloseParen = closeParen;
    }
}

