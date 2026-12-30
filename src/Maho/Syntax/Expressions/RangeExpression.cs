namespace Maho.Syntax;

/// <summary> Represents a range expression (<c>start..end</c>, <c>start..=end</c>, <c>start..</c>, <c>..end</c>, <c>..=end</c>, <c>..</c>) or an unparenthesized stepping range (<c>s..e..step</c>, <c>s..=e..step</c>, <c>..e..step</c>, <c>..=e..step</c>). </summary>
internal sealed class RangeExpression : Expression
{
    /// <summary> Optional lower-bound expression (null for <c>..end</c>, <c>..=end</c>, <c>..</c>, <c>..e..step</c>, <c>..=e..step</c>). </summary>
    public Expression? Start { get; internal set; }
    /// <summary> The <c>..</c> or <c>..=</c> operator token. </summary>
    public Token DotDotToken { get; }
    /// <summary> Optional upper-bound expression (null for <c>start..</c> and <c>..</c>). </summary>
    public Expression? End { get; internal set; }
    /// <summary> Indicates whether the upper bound is inclusive (<c>..=</c>). </summary>
    public bool IsInclusive { get; }
    /// <summary> Optional second <c>..</c> operator token for unparenthesized stepping ranges. </summary>
    public Token? StepDotDotToken { get; }
    /// <summary> Optional step expression for unparenthesized stepping ranges. </summary>
    public Expression? Step { get; internal set; }

    /// <summary> Indicates whether this range includes an explicit step clause. </summary>
    public bool HasStep => Step is not null;

    /// <summary> Initializes a <see cref="RangeExpression"/> node. </summary>
    public RangeExpression(
        Expression? start,
        Token dotDotToken,
        Expression? end,
        bool isInclusive,
        Token? stepDotDotToken = null,
        Expression? step = null)
    {
        Start = start;
        DotDotToken = dotDotToken;
        End = end;
        IsInclusive = isInclusive;
        StepDotDotToken = stepDotDotToken;
        Step = step;
    }
}

