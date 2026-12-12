namespace Maho.Syntax;

/// <summary>
/// Explicit compile-time literal type syntax (<c>const int</c>, <c>const float</c>, <c>const str</c>, <c>const char</c>),
/// valid on <c>const func</c> / <c>procmacro</c> return types and as instance fields of <c>const</c> types.
/// </summary>
internal sealed class ConstLiteralType : TypeSyntax
{
    public Token ConstKeyword { get; }
    public Token LiteralKeyword { get; }

    /// <summary>Initializes a compile-time literal type syntax node (e.g. <c>const int</c>).</summary>
    /// <param name="constKeyword">The leading <c>const</c> keyword token.</param>
    /// <param name="literalKeyword">The literal type keyword token (<c>int</c>, <c>float</c>, <c>str</c>, or <c>char</c>).</param>
    public ConstLiteralType(Token constKeyword, Token literalKeyword)
    {
        ConstKeyword = constKeyword;
        LiteralKeyword = literalKeyword;
    }
}

