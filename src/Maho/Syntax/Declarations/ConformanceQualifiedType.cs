namespace Maho.Syntax;

/// <summary> Generic type argument pairing a concrete type with an explicit trait conformance (<c>Type as Trait</c>). </summary>
internal sealed class ConformanceQualifiedType : TypeSyntax
{
    /// <summary> Target concrete or generic type argument. </summary>
    public TypeSyntax TargetType { get; }

    /// <summary> The <c>as</c> contextual keyword separating type and trait conformance. </summary>
    public Token AsKeyword { get; }

    /// <summary> Disambiguated trait conformance type. </summary>
    public TypeSyntax TraitType { get; }

    /// <summary>Initializes a conformance-qualified type argument syntax node (<c>Type as Trait</c>).</summary>
    /// <param name="targetType">The concrete or generic target type.</param>
    /// <param name="asKeyword">The <c>as</c> contextual keyword token.</param>
    /// <param name="traitType">The disambiguated trait conformance type.</param>
    public ConformanceQualifiedType(TypeSyntax targetType, Token asKeyword, TypeSyntax traitType)
    {
        TargetType = targetType;
        AsKeyword = asKeyword;
        TraitType = traitType;
    }
}

