namespace Maho.Syntax;

/// <summary>
/// A compile-time <c>const { ... }</c> expression supplied as a generic argument
/// (for <c>&lt;N : int&gt;</c>, <c>&lt;V : const&gt;</c>, or <c>&lt;V : const P&gt;</c>).
/// </summary>
internal sealed class ConstGenericArgument : TypeSyntax
{
    public ConstExpression Expression { get; }

    public ConstGenericArgument(ConstExpression expression)
    {
        Expression = expression;
    }
}

