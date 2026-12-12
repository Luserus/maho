namespace Maho.Syntax;

/// <summary> In-place struct variant creation expression, e.g. <c>E.C { x = val }</c>. </summary>
internal sealed class VariantCreationExpression : Expression
{
    public Expression Target { get; internal set; }
    public TypeInitializer Initializer { get; }

    /// <summary> Initializes a new variant creation expression node. </summary>
    public VariantCreationExpression(Expression target, TypeInitializer initializer)
    {
        Target = target;
        Initializer = initializer;
    }
}

