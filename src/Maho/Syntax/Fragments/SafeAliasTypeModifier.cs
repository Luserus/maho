namespace Maho.Syntax;

/// <summary>
/// Prefix modifier for safe storage aliases (<c>&amp;Type</c>, <c>mut &amp;Type</c>, <c>out &amp;Type</c>) and rvalue references (<c>&amp;&amp;Type</c>, <c>mut &amp;&amp;Type</c>).
/// </summary>
internal sealed class SafeAliasTypeModifier : PrefixTypeModifier
{
    public Token AmpersandToken { get; }
    public Token? MutToken { get; }
    public Token? OutToken { get; }
    public Token? Lifetime { get; }
    public bool IsMutable => MutToken is not null || OutToken is not null;
    public bool IsOut => OutToken is not null;
    public bool IsRValue { get; }

    /// <summary> Initializes a new safe storage alias or rvalue reference prefix modifier. </summary>
    public SafeAliasTypeModifier(Token ampersandToken, Token? mutToken = null, Token? lifetime = null, bool isRValue = false, Token? outToken = null) : base(PrefixTypeModifierKind.SafeAlias)
    {
        AmpersandToken = ampersandToken;
        MutToken = mutToken;
        OutToken = outToken;
        Lifetime = lifetime;
        IsRValue = isRValue;
    }
}

