namespace Maho.Syntax;

/// <summary> Object-creation expression for array construction. </summary>
internal sealed class ArrayCreationExpression : ObjectCreationExpression
{
    /// <summary> Opening angle bracket for allocation generic arguments, if any. </summary>
    public Token? AllocationLessThan { get; }
    /// <summary> Allocation generic arguments, if any (e.g. new&lt;Arena&gt;). </summary>
    public SeparatedSyntaxList<TypeSyntax>? AllocationTypeArguments { get; }
    /// <summary> Closing angle bracket for allocation generic arguments, if any. </summary>
    public Token? AllocationGreaterThan { get; }
    /// <summary> Opening parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationOpenParen { get; }
    /// <summary> Allocation arguments, if any (e.g. new(pool) or new&lt;Arena&gt;(pool)). </summary>
    public SeparatedSyntaxList<Expression>? AllocationArguments { get; internal set; }
    /// <summary> Closing parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationCloseParen { get; }

    /// <summary> Element type being created. </summary>
    public TypeSyntax Type { get; }
    /// <summary> Opening bracket token. </summary>
    public Token LeftBracket { get; }
    /// <summary> Optional size expressions for fixed-size arrays. </summary>
    public SeparatedSyntaxList<Expression> Sizes { get; internal set; }
    /// <summary> Primary size expression (first dimension), if fixed-size. </summary>
    public Expression? Size => Sizes.Count > 0 ? Sizes[0] : null;
    /// <summary> Closing bracket token. </summary>
    public Token RightBracket { get; }
    /// <summary> Optional type initializer. </summary>
    public TypeInitializer? Initializer { get; }
    /// <summary> Optional object initializer clause. </summary>
    public ObjectWithClause? WithClause { get; }

    /// <summary> Creates one array creation expression node. </summary>
    public ArrayCreationExpression(
        Token keyword,
        ObjectCreationKind kind,
        TypeSyntax type,
        Token leftBracket,
        Expression? size,
        Token rightBracket,
        TypeInitializer? initializer,
        ObjectWithClause? withClause,
        SeparatedSyntaxList<Expression>? sizes = null,
        Token? allocationLessThan = null,
        SeparatedSyntaxList<TypeSyntax>? allocationTypeArguments = null,
        Token? allocationGreaterThan = null,
        Token? allocationOpenParen = null,
        SeparatedSyntaxList<Expression>? allocationArguments = null,
        Token? allocationCloseParen = null) : base(keyword, kind)
    {
        AllocationLessThan = allocationLessThan;
        AllocationTypeArguments = allocationTypeArguments;
        AllocationGreaterThan = allocationGreaterThan;
        AllocationOpenParen = allocationOpenParen;
        AllocationArguments = allocationArguments;
        AllocationCloseParen = allocationCloseParen;
        Type = type;
        LeftBracket = leftBracket;
        Sizes = sizes ?? (size is not null ? new SeparatedSyntaxList<Expression>([size]) : new SeparatedSyntaxList<Expression>([]));
        RightBracket = rightBracket;
        Initializer = initializer;
        WithClause = withClause;
    }
}