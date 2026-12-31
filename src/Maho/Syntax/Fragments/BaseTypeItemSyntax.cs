using EishoCodec;

namespace Maho.Syntax;

/// <summary> Represents a single entry in a type or extension base clause with an optional visibility modifier and polarity. </summary>
internal sealed class BaseTypeItemSyntax : CompositeSyntaxNode
{
    /// <summary> Optional accessibility modifier (<c>public</c>, <c>internal</c>, <c>private</c>, or <c>protected</c>). </summary>
    public Token? VisibilityModifier { get; }

    /// <summary> Optional <c>unsafe</c> modifier scoping impl-site safety strictly to this conformance. </summary>
    public Token? UnsafeModifier { get; }

    /// <summary> Optional polarity modifier token (<c>!</c> for negative impls, or invalid <c>?</c> for diagnostics). </summary>
    public Token? PolarityToken { get; }

    /// <summary> Polarity of the base or trait implementation entry. </summary>
    public TraitBoundPolarity Polarity { get; }

    /// <summary> The base class or implemented trait type. </summary>
    public TypeSyntax Type { get; }

    /// <summary> Initializes a new base type entry node. </summary>
    public BaseTypeItemSyntax(
        Token? visibilityModifier,
        TypeSyntax type,
        Token? polarityToken = null,
        TraitBoundPolarity polarity = TraitBoundPolarity.Positive,
        Token? unsafeModifier = null)
    {
        VisibilityModifier = visibilityModifier;
        UnsafeModifier = unsafeModifier;
        Type = type;
        PolarityToken = polarityToken;
        Polarity = polarity;
    }
}

