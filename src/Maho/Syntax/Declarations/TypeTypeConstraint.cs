using EishoCodec;

namespace Maho.Syntax;

internal sealed class TypeTypeConstraint : TypeConstraint
{
    public Token? PolarityToken { get; }
    public TraitBoundPolarity Polarity { get; }
    public TypeSyntax Type { get; }

    /// <summary> Creates one type constraint node requiring, relaxing (<c>?Trait</c>), or negating (<c>!Trait</c>) a base or trait type. </summary>
    public TypeTypeConstraint(TypeSyntax type, Token? polarityToken = null, TraitBoundPolarity polarity = TraitBoundPolarity.Positive)
    {
        Type = type;
        PolarityToken = polarityToken;
        Polarity = polarity;
    }
}