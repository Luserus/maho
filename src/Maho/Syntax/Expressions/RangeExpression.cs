namespace Maho.Syntax;

/// <summary> Represents a range expression (<c>start..end</c>, <c>start..=end</c>, <c>start..</c>, <c>start..^</c>, <c>start..=^</c>, <c>..end</c>, <c>..=end</c>, <c>..</c>) or an unparenthesized stepping range (<c>s..e..step</c>, <c>s..=e..step</c>, <c>s..e..=step</c>, <c>s..=e..=step</c>, <c>..e..step</c>, <c>..=e..step</c>). </summary>
internal sealed class RangeExpression : Expression
{
    /// <summary> Optional lower-bound expression (null for <c>..end</c>, <c>..=end</c>, <c>..</c>, <c>..e..step</c>, <c>..=e..step</c>). </summary>
    public Expression? Start { get; internal set; }
    /// <summary> The <c>..</c> or <c>..=</c> operator token. </summary>
    public Token DotDotToken { get; }
    /// <summary> Optional upper-bound expression (null for <c>start..</c>, <c>start..^</c>, <c>start..=^</c>, and <c>..</c>). </summary>
    public Expression? End { get; internal set; }
    /// <summary> Indicates whether the upper bound is inclusive (<c>..=</c>). </summary>
    public bool IsInclusive { get; }
    /// <summary> Optional second <c>..</c> (unchecked) or <c>..=</c> (checked) operator token for unparenthesized stepping ranges. </summary>
    public Token? StepDotDotToken { get; }
    /// <summary> Optional step expression for unparenthesized stepping ranges. </summary>
    public Expression? Step { get; internal set; }
    /// <summary> Optional trailing <c>^</c> token opting into overflow-checked open-ended iteration (<c>start..^</c>, <c>start..=^</c>). </summary>
    public Token? CheckedEndToken { get; }

    /// <summary> Indicates whether this range includes an explicit step clause. </summary>
    public bool HasStep => Step is not null;

    /// <summary> Indicates whether this range opts into overflow-checked iteration (<c>start..^</c>, <c>start..=^</c>, or <c>..=step</c>). </summary>
    public bool IsChecked => CheckedEndToken is not null || StepDotDotToken?.Kind is TokenKind.DotDotEquals;

    /// <summary> Initializes a <see cref="RangeExpression"/> node. </summary>
    public RangeExpression(
        Expression? start,
        Token dotDotToken,
        Expression? end,
        bool isInclusive,
        Token? stepDotDotToken = null,
        Expression? step = null,
        Token? checkedEndToken = null)
    {
        Start = start;
        DotDotToken = dotDotToken;
        End = end;
        IsInclusive = isInclusive;
        StepDotDotToken = stepDotDotToken;
        Step = step;
        CheckedEndToken = checkedEndToken;
    }
}

