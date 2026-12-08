namespace Maho.Syntax;

/// <summary>
/// Explicit compile-time literal type syntax (<c>const int</c>, <c>const float</c>, <c>const str</c>, <c>const char</c>),
/// valid on <c>const func</c> / <c>procmacro</c> return types and as instance fields of <c>const</c> types.
/// </summary>
internal sealed class ConstLiteralType : TypeSyntax
{
    public Token ConstKeyword { get; }
    public Token LiteralKeyword { get; }

    public ConstLiteralType(Token constKeyword, Token literalKeyword)
    {
        ConstKeyword = constKeyword;
        LiteralKeyword = literalKeyword;
    }
}

