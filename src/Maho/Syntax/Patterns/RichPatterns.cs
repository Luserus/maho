namespace Maho.Syntax;

/// <summary>An alternative pattern combinator: <c>Left or Right</c>.</summary>
internal sealed class OrPattern : PatternSyntax
{
    public PatternSyntax Left { get; }
    public Token OrKeyword { get; }
    public PatternSyntax Right { get; }

    public OrPattern(PatternSyntax left, Token orKeyword, PatternSyntax right)
    {
        Left = left;
        OrKeyword = orKeyword;
        Right = right;
    }
}

/// <summary>A conjunctive pattern combinator: <c>Left and Right</c>.</summary>
internal sealed class AndPattern : PatternSyntax
{
    public PatternSyntax Left { get; }
    public Token AndKeyword { get; }
    public PatternSyntax Right { get; }

    public AndPattern(PatternSyntax left, Token andKeyword, PatternSyntax right)
    {
        Left = left;
        AndKeyword = andKeyword;
        Right = right;
    }
}

/// <summary>A negated pattern combinator: <c>not Inner</c>.</summary>
internal sealed class NotPattern : PatternSyntax
{
    public Token NotKeyword { get; }
    public PatternSyntax Inner { get; }

    public NotPattern(Token notKeyword, PatternSyntax inner)
    {
        NotKeyword = notKeyword;
        Inner = inner;
    }
}

/// <summary>A range pattern: <c>lo..=hi</c> (inclusive) or <c>lo..hi</c> (exclusive).</summary>
internal sealed class RangePattern : PatternSyntax
{
    public LiteralExpression Start { get; }
    public Token RangeToken { get; }
    public LiteralExpression End { get; }
    public bool IsInclusive { get; }

    public RangePattern(LiteralExpression start, Token rangeToken, LiteralExpression end, bool isInclusive)
    {
        Start = start;
        RangeToken = rangeToken;
        End = end;
        IsInclusive = isInclusive;
    }
}

/// <summary>A slice or fixed-array pattern: <c>[a, b]</c>, <c>[head, tail...]</c>, <c>[first, ..., last]</c>.</summary>
internal sealed class SlicePattern : PatternSyntax
{
    public Token OpenBracket { get; }
    public SeparatedSyntaxList<PatternSyntax> Elements { get; }
    public Token CloseBracket { get; }

    public SlicePattern(Token openBracket, SeparatedSyntaxList<PatternSyntax> elements, Token closeBracket)
    {
        OpenBracket = openBracket;
        Elements = elements;
        CloseBracket = closeBracket;
    }
}

/// <summary>A tuple destructuring pattern: <c>(a, b)</c> or <c>(a, rest...)</c> / <c>(a, ...)</c>.</summary>
internal sealed class TuplePattern : PatternSyntax
{
    public Token OpenParen { get; }
    public SeparatedSyntaxList<PatternSyntax> Elements { get; }
    public Token CloseParen { get; }

    public TuplePattern(Token openParen, SeparatedSyntaxList<PatternSyntax> elements, Token closeParen)
    {
        OpenParen = openParen;
        Elements = elements;
        CloseParen = closeParen;
    }
}

/// <summary>A rest pattern inside a slice/array/tuple pattern: postfix <c>tail...</c> or standalone <c>...</c>.</summary>
internal sealed class RestPattern : PatternSyntax
{
    public SimpleName? Binding { get; }
    public Token EllipsisToken { get; }

    public RestPattern(SimpleName? binding, Token ellipsisToken)
    {
        Binding = binding;
        EllipsisToken = ellipsisToken;
    }
}

