namespace Maho.Syntax;

/// <summary>
/// Static dispatch type qualification expression: &lt;TargetType as TraitType&gt;.
/// Allows static trait dispatch such as `&lt;Int32 as Add&gt;.Add(a, b)`.
/// </summary>
internal sealed class TypeAsExpression : Expression
{
    public Token LessThan { get; }
    public TypeSyntax TargetType { get; }
    public Token AsKeyword { get; }
    public TypeSyntax TraitType { get; }
    public Token GreaterThan { get; }

    /// <summary> Creates one static-dispatch type-qualification expression node. </summary>
    public TypeAsExpression(Token lessThan, TypeSyntax targetType, Token asKeyword, TypeSyntax traitType, Token greaterThan)
    {
        LessThan = lessThan;
        TargetType = targetType;
        AsKeyword = asKeyword;
        TraitType = traitType;
        GreaterThan = greaterThan;
    }
}

