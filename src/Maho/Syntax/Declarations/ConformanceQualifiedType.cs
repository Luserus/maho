namespace Maho.Syntax;

/// <summary> Generic type argument pairing a concrete type with an explicit interface conformance (<c>Type as Interface</c>). </summary>
internal sealed class ConformanceQualifiedType : TypeSyntax
{
    /// <summary> Target concrete or generic type argument. </summary>
    public TypeSyntax TargetType { get; }

    /// <summary> The <c>as</c> contextual keyword separating type and interface conformance. </summary>
    public Token AsKeyword { get; }

    /// <summary> Disambiguated interface conformance type. </summary>
    public TypeSyntax InterfaceType { get; }

    /// <summary>Initializes a conformance-qualified type argument syntax node (<c>Type as Interface</c>).</summary>
    /// <param name="targetType">The concrete or generic target type.</param>
    /// <param name="asKeyword">The <c>as</c> contextual keyword token.</param>
    /// <param name="interfaceType">The disambiguated interface conformance type.</param>
    public ConformanceQualifiedType(TypeSyntax targetType, Token asKeyword, TypeSyntax interfaceType)
    {
        TargetType = targetType;
        AsKeyword = asKeyword;
        InterfaceType = interfaceType;
    }
}

