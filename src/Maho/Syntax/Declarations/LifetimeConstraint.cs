namespace Maho.Syntax;

/// <summary>An outlives lifetime constraint inside a <c>where</c> clause (e.g. <c>'a</c> in <c>where T : 'a</c> or <c>where 'a : 'b</c>).</summary>
internal sealed class LifetimeConstraint : TypeConstraint
{
    /// <summary>The required outlives lifetime token.</summary>
    public Token Lifetime { get; }

    /// <summary>Creates one lifetime outlives constraint.</summary>
    public LifetimeConstraint(Token lifetime) => Lifetime = lifetime;
}

