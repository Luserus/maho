namespace Maho.Syntax;

/// <summary>A lifetime token (<c>'a</c>, <c>'static</c>, or <c>'_</c>) used as a generic argument.</summary>
internal sealed class LifetimeTypeSyntax : TypeSyntax
{
    /// <summary>The lifetime token.</summary>
    public Token Lifetime { get; }

    /// <summary>Creates one lifetime generic-argument syntax node.</summary>
    public LifetimeTypeSyntax(Token lifetime) => Lifetime = lifetime;

    /// <inheritdoc/>
    public override string ToString() => Lifetime.Value;
}

