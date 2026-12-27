namespace Maho.Syntax;

/// <summary> Opaque return-position prefix type modifier (<c>some Trait</c>). </summary>
internal sealed class SomeTypeModifier : PrefixTypeModifier
{
    /// <summary> <c>some</c> keyword token. </summary>
    public Token SomeKeyword { get; }

    /// <summary> Creates one <c>some</c> opaque return type modifier node. </summary>
    public SomeTypeModifier(Token someKeyword) : base(PrefixTypeModifierKind.Some)
    {
        SomeKeyword = someKeyword;
    }
}

