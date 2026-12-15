namespace Maho.Syntax;

/// <summary>
/// Prefix modifier for GC-aware managed interior references (<c>ref T</c> or <c>ref mut T</c>).
/// </summary>
internal sealed class ManagedReferenceTypeModifier : PrefixTypeModifier
{
    public Token RefToken { get; }
    public Token? MutToken { get; }
    public bool IsMutable => MutToken is not null;

    /// <summary> Initializes a new managed interior reference prefix modifier. </summary>
    public ManagedReferenceTypeModifier(Token refToken, Token? mutToken = null) : base(PrefixTypeModifierKind.ManagedReference)
    {
        RefToken = refToken;
        MutToken = mutToken;
    }
}

