namespace Maho.Syntax;

/// <summary>
/// Prefix modifier for GC-aware managed interior references (<c>ref T</c>, <c>ref mut T</c>, or <c>out T</c>).
/// </summary>
internal sealed class ManagedReferenceTypeModifier : PrefixTypeModifier
{
    public Token RefToken { get; }
    public Token? MutToken { get; }
    public Token? OutToken { get; }
    public bool IsMutable => MutToken is not null || OutToken is not null;
    public bool IsOut => OutToken is not null;

    /// <summary> Initializes a new managed interior reference prefix modifier. </summary>
    public ManagedReferenceTypeModifier(Token refToken, Token? mutToken = null, Token? outToken = null) : base(PrefixTypeModifierKind.ManagedReference)
    {
        RefToken = refToken;
        MutToken = mutToken;
        OutToken = outToken;
    }
}

