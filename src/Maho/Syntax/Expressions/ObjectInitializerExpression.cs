namespace Maho.Syntax;

/// <summary> Object-creation expression using direct field initialization without calling a constructor (e.g. <c>new T { x = 1, y = 2 }</c>). </summary>
internal sealed class ObjectInitializerExpression : ObjectCreationExpression
{
    /// <summary> Opening parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationOpenParen { get; }
    /// <summary> Allocation arguments, if any. </summary>
    public SeparatedSyntaxList<Expression>? AllocationArguments { get; internal set; }
    /// <summary> Closing parenthesis for allocation arguments, if any. </summary>
    public Token? AllocationCloseParen { get; }

    /// <summary> Target type syntax being initialized. </summary>
    public TypeSyntax Type { get; }
    /// <summary> Brace-enclosed direct field assignments. </summary>
    public TypeInitializer Initializer { get; }

    /// <summary> Creates one object-initializer expression node with optional allocation arguments. </summary>
    public ObjectInitializerExpression(
        Token keyword,
        ObjectCreationKind kind,
        Token? allocationOpenParen,
        SeparatedSyntaxList<Expression>? allocationArguments,
        Token? allocationCloseParen,
        TypeSyntax type,
        TypeInitializer initializer)
        : base(keyword, kind)
    {
        AllocationOpenParen = allocationOpenParen;
        AllocationArguments = allocationArguments;
        AllocationCloseParen = allocationCloseParen;
        Type = type;
        Initializer = initializer;
    }
}

