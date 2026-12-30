using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Base node for boolean expressions in <c>#if</c> / <c>#elif</c> directives. </summary>
internal abstract class ConditionalCondition : CompositeSyntaxNode;

/// <summary> References a boolean conditional symbol (e.g. <c>LINUX</c>, <c>WINDOWS</c>, <c>DEBUG</c>). </summary>
internal sealed class SymbolConditionalCondition(Token name) : ConditionalCondition
{
    public Token Name { get; } = name;
}

/// <summary> Boolean literal <c>true</c> or <c>false</c> in a conditional directive expression. </summary>
internal sealed class LiteralConditionalCondition(Token literal, bool value) : ConditionalCondition
{
    public Token Literal { get; } = literal;
    public bool Value { get; } = value;
}

/// <summary> Logical negation (<c>!expr</c>) in a conditional directive expression. </summary>
internal sealed class NotConditionalCondition(Token operatorToken, ConditionalCondition operand) : ConditionalCondition
{
    public Token OperatorToken { get; } = operatorToken;
    public ConditionalCondition Operand { get; } = operand;
}

/// <summary> Logical conjunction/disjunction (<c>lhs &amp;&amp; rhs</c>, <c>lhs || rhs</c>) in a conditional directive expression. </summary>
internal sealed class BinaryConditionalCondition(ConditionalCondition left, Token operatorToken, ConditionalCondition right) : ConditionalCondition
{
    public ConditionalCondition Left { get; } = left;
    public Token OperatorToken { get; } = operatorToken;
    public ConditionalCondition Right { get; } = right;
}

/// <summary> Parenthesized conditional directive expression (<c>(expr)</c>). </summary>
internal sealed class ParenConditionalCondition(Token leftParen, ConditionalCondition inner, Token rightParen) : ConditionalCondition
{
    public Token LeftParen { get; } = leftParen;
    public ConditionalCondition Inner { get; } = inner;
    public Token RightParen { get; } = rightParen;
}

/// <summary> One <c>#if</c>, <c>#elif</c>, or <c>#else</c> branch inside a <see cref="LocalConditionalDirectiveStatement"/>. </summary>
internal sealed class ConditionalDirectiveBranch(
    Token hashToken,
    Token keyword,
    ConditionalCondition? condition,
    IReadOnlyList<LocalStatement> statements) : CompositeSyntaxNode
{
    public Token HashToken { get; } = hashToken;
    public Token Keyword { get; } = keyword;
    /// <summary> Branch predicate; <see langword="null"/> for <c>#else</c>. </summary>
    public ConditionalCondition? Condition { get; } = condition;
    public IReadOnlyList<LocalStatement> Statements { get; } = statements;
}

/// <summary>
/// Statement-level C#-style conditional compilation directive (<c>#if ... #elif ... #else ... #endif</c>).
/// All branches are parsed, resolved, type-checked, and lowered by <c>mahoc</c>; branch selection
/// for target/build symbols is deferred to <c>eil2llvmir</c> via <c>target.defined</c>.
/// </summary>
internal sealed class LocalConditionalDirectiveStatement(
    IReadOnlyList<ConditionalDirectiveBranch> branches,
    Token endHashToken,
    Token endIfKeyword) : LocalStatement
{
    public IReadOnlyList<ConditionalDirectiveBranch> Branches { get; } = branches;
    public Token EndHashToken { get; } = endHashToken;
    public Token EndIfKeyword { get; } = endIfKeyword;
}
