namespace Maho.Syntax;

/// <summary>
/// Prefix modifier for unsafe storage aliases (<c>*Type</c>, <c>mut *Type</c>) and raw rvalue references (<c>**Type</c>, <c>mut **Type</c>).
/// </summary>
internal sealed class UnsafeAliasTypeModifier : PrefixTypeModifier
{
    public Token AsteriskToken { get; }
    public Token? SecondAsteriskToken { get; }
    public Token? MutToken { get; }
    public bool IsMutable => MutToken is not null;
    public bool IsRValue { get; }

    /// <summary> Initializes a new unsafe storage alias or raw rvalue reference prefix modifier. </summary>
    public UnsafeAliasTypeModifier(Token asteriskToken, Token? mutToken = null, bool isRValue = false, Token? secondAsteriskToken = null) : base(PrefixTypeModifierKind.UnsafeAlias)
    {
        AsteriskToken = asteriskToken;
        SecondAsteriskToken = secondAsteriskToken;
        MutToken = mutToken;
        IsRValue = isRValue;
    }
}

