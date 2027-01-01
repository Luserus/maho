namespace Maho.Syntax;

/// <summary> Reference postfix type modifier (<c>T&amp;</c>, <c>T mut&amp;</c>, or <c>T out&amp;</c>). </summary>
internal sealed class ReferenceTypeModifier : PostfixTypeModifier
{
    /// <summary> Optional <c>mut</c> token for mutable references (<c>T mut&amp;</c>). </summary>
    public Token? MutToken { get; }

    /// <summary> Optional <c>out</c> token for out references (<c>T out&amp;</c>). </summary>
    public Token? OutToken { get; }

    /// <summary> Ampersand token <c>&amp;</c>. </summary>
    public Token Ampersand { get; }

    /// <summary> Optional explicit lifetime annotation (<c>'a</c> in <c>T&amp;'a</c>). </summary>
    public Token? Lifetime { get; }

    /// <summary> Gets whether this is a mutable reference (<c>T mut&amp;</c> or <c>T out&amp;</c>). </summary>
    public bool IsMutable => MutToken is not null || OutToken is not null;

    /// <summary> Gets whether this is a write-first out reference (<c>T out&amp;</c>). </summary>
    public bool IsOut => OutToken is not null;

    /// <summary> Creates one reference modifier node. </summary>
    public ReferenceTypeModifier(Token ampersand, Token? mutToken = null, Token? lifetime = null, Token? outToken = null) : base(PostfixTypeModifierKind.Reference)
    {
        Ampersand = ampersand;
        MutToken = mutToken;
        OutToken = outToken;
        Lifetime = lifetime;
    }
}
