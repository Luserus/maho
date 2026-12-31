namespace Maho.Syntax;

/// <summary> For-in (or <c>for await</c>) loop expression iterating over a collection, iterable, or async iterator. </summary>
internal sealed class ForExpression : Expression
{
    /// <summary> Optional leading <c>const</c> keyword token for compile-time <c>const for</c>. </summary>
    public Token? ConstKeyword { get; }
    /// <summary> Whether this loop was declared as a compile-time <c>const for</c>. </summary>
    public bool IsConst => ConstKeyword is not null;
    /// <summary> The for keyword token. </summary>
    public Token Keyword { get; }
    /// <summary> Optional <c>await</c> keyword token for <c>for await (...)</c>. </summary>
    public Token? AwaitKeyword { get; }
    /// <summary> Whether this loop awaits an <c>AsyncIterator</c>. </summary>
    public bool IsAwait => AwaitKeyword is not null;
    /// <summary> Opening parenthesis token. </summary>
    public Token OpenParen { get; }
    /// <summary> Optional variable declaration if declaring a new variable (e.g. <c>var i</c>). </summary>
    public VariableDeclaration? Declaration { get; }
    /// <summary> Variable expression if reusing an existing variable (e.g. <c>i</c>). </summary>
    public Expression? VariableExpression { get; }
    /// <summary> The 'in' keyword token. </summary>
    public Token InKeyword { get; }
    /// <summary> The collection expression being iterated. </summary>
    public Expression Collection { get; internal set; }
    /// <summary> Closing parenthesis token. </summary>
    public Token CloseParen { get; }
    /// <summary> Loop body expression. </summary>
    public Expression Body { get; internal set; }

    /// <summary> Creates one for-in or for-await loop expression node. </summary>
    public ForExpression(
        Token keyword,
        Token openParen,
        VariableDeclaration? declaration,
        Expression? variableExpression,
        Token inKeyword,
        Expression collection,
        Token closeParen,
        Expression body,
        Token? constKeyword = null,
        Token? awaitKeyword = null)
    {
        ConstKeyword = constKeyword;
        Keyword = keyword;
        AwaitKeyword = awaitKeyword;
        OpenParen = openParen;
        Declaration = declaration;
        VariableExpression = variableExpression;
        InKeyword = inKeyword;
        Collection = collection;
        CloseParen = closeParen;
        Body = body;
    }
}
