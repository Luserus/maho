namespace Maho.Syntax;

/// <summary> Object-creation expression for constructor invocation. </summary>
internal sealed class ConstructorCallExpression : ObjectCreationExpression
{
    /// <summary> Opening parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationOpenParen { get; }
    /// <summary> Allocation arguments, if any (e.g. new(pool)). </summary>
    public SeparatedSyntaxList<Expression>? AllocationArguments { get; internal set; }
    /// <summary> Closing parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationCloseParen { get; }

    /// <summary> Constructed type syntax. </summary>
    public TypeSyntax Type { get; }
    /// <summary> Opening parenthesis token. </summary>
    public Token OpenParen { get; }
    /// <summary> Constructor arguments. </summary>
    public SeparatedSyntaxList<Expression> Arguments { get; internal set; }
    /// <summary> Closing parenthesis token. </summary>
    public Token CloseParen { get; }
    /// <summary> Optional object initializer clause. </summary>
    public ObjectWithClause? WithClause { get; }

    /// <summary> Optional <c>await</c> keyword in <c>(await new) T(...)</c> awaiting the allocation step. </summary>
    public Token? NewAwaitKeyword { get; }
    /// <summary> Optional <c>await</c> keyword in <c>new await T(...)</c> awaiting the constructor step. </summary>
    public Token? CtorAwaitKeyword { get; }
    /// <summary> Indicates bare <c>new T;</c> allocation returning uninitialized storage without invoking <c>Constructor.Init</c>. </summary>
    public bool IsUninit { get; }

    /// <summary> Full constructor for constructor-call expression node with allocation arguments. </summary>
    public ConstructorCallExpression(
        Token keyword,
        ObjectCreationKind kind,
        Token? allocationOpenParen,
        SeparatedSyntaxList<Expression>? allocationArguments,
        Token? allocationCloseParen,
        TypeSyntax type,
        Token openParen,
        SeparatedSyntaxList<Expression> arguments,
        Token closeParen,
        ObjectWithClause? withClause,
        Token? newAwaitKeyword = null,
        Token? ctorAwaitKeyword = null,
        bool isUninit = false)
        : base(keyword, kind)
    {
        AllocationOpenParen = allocationOpenParen;
        AllocationArguments = allocationArguments;
        AllocationCloseParen = allocationCloseParen;
        Type = type;
        OpenParen = openParen;
        Arguments = arguments;
        CloseParen = closeParen;
        WithClause = withClause;
        NewAwaitKeyword = newAwaitKeyword;
        CtorAwaitKeyword = ctorAwaitKeyword;
        IsUninit = isUninit;
    }

    /// <summary> Creates one constructor-call expression node without allocation arguments. </summary>
    public ConstructorCallExpression(
        Token keyword,
        ObjectCreationKind kind,
        TypeSyntax type,
        Token openParen,
        SeparatedSyntaxList<Expression> arguments,
        Token closeParen,
        ObjectWithClause? withClause)
        : this(keyword, kind, null, null, null, type, openParen, arguments, closeParen, withClause)
    {
    }
}
