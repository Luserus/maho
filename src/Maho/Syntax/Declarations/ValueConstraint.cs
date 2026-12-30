namespace Maho.Syntax;

/// <summary> A compile-time boolean expression constraint inside a <c>where</c> clause (e.g. <c>where N >= 0, D >= 1</c>). </summary>
internal sealed class ValueConstraint : TypeConstraint
{
    public Expression Expression { get; }

    public ValueConstraint(Expression expression) => Expression = expression;
}

