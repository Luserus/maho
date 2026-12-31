using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Maho.Diagnostics;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Parses the program tokens into Syntax Tree. </summary>
internal sealed partial class Parser
{
    /// <summary> Trie node used to recognize multi-token operator sequences during Pratt parsing. </summary>
    private sealed class OperatorTrieNode
    {
        /// <summary> Outgoing operator-sequence edges keyed by the token's source character. </summary>
        public Dictionary<char, OperatorTrieNode> Next { get; } = [];
        /// <summary> Concrete operator kind represented at this trie node when one sequence ends here. </summary>
        public TokenKind? Kind { get; set; } = null;
    }

    /// <summary> Binding-power metadata for one operator token inside the Pratt parser table. </summary>
    private readonly struct OperatorEntry
    {
        /// <summary> Token kind this table entry describes. </summary>
        public TokenKind Kind { get; }
        /// <summary> Role flags indicating whether the operator is legal in prefix/infix/postfix positions. </summary>
        public OperatorRole Role { get; }
        /// <summary> Left binding power used when the operator appears after an already-parsed expression. </summary>
        public int LeftBindingPower { get; }
        /// <summary> Right binding power used while parsing the operator's operand or right-hand side. </summary>
        public int RightBindingPower { get; }

        /// <summary> Right binding power used while parsing a prefix operator's operand. </summary>
        public int PrefixBindingPower { get; }

        /// <summary> Indicates whether the operator can begin a prefix expression. </summary>
        public bool IsPrefix => (Role & OperatorRole.Prefix) != 0;
        /// <summary> Indicates whether the operator can appear between two expressions. </summary>
        public bool IsInfix => (Role & OperatorRole.Infix) != 0;
        /// <summary> Indicates whether the operator can trail an already-parsed expression. </summary>
        public bool IsPostfix => (Role & OperatorRole.Postfix) != 0;

        /// <summary> Creates one operator-table entry with its role and binding powers. </summary>
        public OperatorEntry(TokenKind kind, OperatorRole role, int lbp, int rbp, int prefixBp = 85)
        {
            Kind = kind;
            Role = role;
            LeftBindingPower = lbp;
            RightBindingPower = rbp;
            PrefixBindingPower = prefixBp;
        }
    }

    /// <summary> Role flags used to describe how one token kind behaves in expression parsing. </summary>
    [Flags]
    private enum OperatorRole : byte
    {
        None = 0,
        Prefix = 1,
        Infix = 2,
        Postfix = 4
    }

    /// <summary> Returns the value and combined form of combined operator token types. </summary>
    /// <returns> The string value and TokenKind of the combined operators. </returns>
    private static readonly (string Value, TokenKind Kind)[] OperatorDefinitions = [
        ("::", TokenKind.ColonColon),
        ("<<<", TokenKind.LessThanLessThanLessThanSigns),
        ("...", TokenKind.DotDotDot),
        ("..=", TokenKind.DotDotEquals),
        ("..", TokenKind.DotDot),
        ("==", TokenKind.EqualsEquals),
        ("!=", TokenKind.ExclamationEquals),
        ("=>", TokenKind.EqualsGreaterThan),
        ("<<=", TokenKind.LessThanLessThanEquals),
        (">>=", TokenKind.GreaterThanGreaterThanEquals),
        ("<<", TokenKind.LessThanLessThanSigns),
        (">>", TokenKind.GreaterThanGreaterThanSigns),
        ("<=", TokenKind.LessThanEquals),
        (">=", TokenKind.GreaterThanEquals),
        ("&&", TokenKind.AmpersandAmpersand),
        ("||", TokenKind.VerticalBarVerticalBar),
        ("+=", TokenKind.PlusEquals),
        ("-=", TokenKind.MinusEquals),
        ("*=", TokenKind.AsteriskEquals),
        ("/=", TokenKind.ForwardSlashEquals),
        ("%=", TokenKind.PercentageEquals),
        ("&=", TokenKind.AmpersandEquals),
        ("|=", TokenKind.VerticalBarEquals),
        ("^=", TokenKind.CaretEquals),
        ("->", TokenKind.MinusGreaterThan),
        ("+", TokenKind.Plus),
        ("-", TokenKind.Minus),
        ("*", TokenKind.Asterisk),
        ("/", TokenKind.ForwardSlash),
        ("%", TokenKind.Percentage),
        ("&", TokenKind.Ampersand),
        ("|", TokenKind.VerticalBar),
        ("<", TokenKind.LessThanSign),
        (">", TokenKind.GreaterThanSign),
        ("?", TokenKind.QuestionMark),
        ("=", TokenKind.Equals),
        ("!", TokenKind.ExclamationMark),
        ("~", TokenKind.Tilde),
        ("^", TokenKind.Caret)
    ];

    private static readonly Dictionary<TokenKind, OperatorEntry> operatorTable = new()
    {
        { TokenKind.Plus, new OperatorEntry(TokenKind.Plus, OperatorRole.Prefix | OperatorRole.Infix, 70, 71) },
        { TokenKind.Minus, new OperatorEntry(TokenKind.Minus, OperatorRole.Prefix | OperatorRole.Infix, 70, 71) },
        { TokenKind.Asterisk, new OperatorEntry(TokenKind.Asterisk, OperatorRole.Prefix | OperatorRole.Infix, 60, 61) },
        { TokenKind.ForwardSlash, new OperatorEntry(TokenKind.ForwardSlash, OperatorRole.Infix, 60, 61) },
        { TokenKind.Percentage, new OperatorEntry(TokenKind.Percentage, OperatorRole.Infix, 60, 61) },
        { TokenKind.EqualsEquals, new OperatorEntry(TokenKind.EqualsEquals, OperatorRole.Infix, 35, 36) },
        { TokenKind.ExclamationEquals, new OperatorEntry(TokenKind.ExclamationEquals, OperatorRole.Infix, 35, 36) },
        { TokenKind.LessThanSign, new OperatorEntry(TokenKind.LessThanSign, OperatorRole.Infix, 40, 41) },
        { TokenKind.LessThanEquals, new OperatorEntry(TokenKind.LessThanEquals, OperatorRole.Infix, 40, 41) },
        { TokenKind.GreaterThanSign, new OperatorEntry(TokenKind.GreaterThanSign, OperatorRole.Infix, 40, 41) },
        { TokenKind.GreaterThanEquals, new OperatorEntry(TokenKind.GreaterThanEquals, OperatorRole.Infix, 40, 41) },
        { TokenKind.AmpersandAmpersand, new OperatorEntry(TokenKind.AmpersandAmpersand, OperatorRole.Infix, 25, 26) },
        { TokenKind.VerticalBarVerticalBar, new OperatorEntry(TokenKind.VerticalBarVerticalBar, OperatorRole.Infix, 20, 21) },
        { TokenKind.Equals, new OperatorEntry(TokenKind.Equals, OperatorRole.Infix, 10, 9) }, // Right associative

        // NEW: Prefix-only unary operators
        { TokenKind.ExclamationMark, new OperatorEntry(TokenKind.ExclamationMark, OperatorRole.Prefix | OperatorRole.Postfix, 85, 86) },
        { TokenKind.Tilde, new OperatorEntry(TokenKind.Tilde, OperatorRole.Prefix, 85, 86) },

        // NEW: Postfix-only operators
        { TokenKind.QuestionMark, new OperatorEntry(TokenKind.QuestionMark, OperatorRole.Postfix, 85, 86) },

        // NEW: Bitwise operators
        { TokenKind.Ampersand, new OperatorEntry(TokenKind.Ampersand, OperatorRole.Prefix | OperatorRole.Infix, 50, 51) },
        { TokenKind.VerticalBar, new OperatorEntry(TokenKind.VerticalBar, OperatorRole.Infix, 45, 46) },
        { TokenKind.Caret, new OperatorEntry(TokenKind.Caret, OperatorRole.Prefix | OperatorRole.Infix, 48, 49, prefixBp: 85) },
        { TokenKind.DotDot, new OperatorEntry(TokenKind.DotDot, OperatorRole.Prefix | OperatorRole.Infix | OperatorRole.Postfix, 42, 43, prefixBp: 43) },
        { TokenKind.DotDotEquals, new OperatorEntry(TokenKind.DotDotEquals, OperatorRole.Prefix | OperatorRole.Infix, 42, 43, prefixBp: 43) },

        // NEW: Shift operators
        { TokenKind.LessThanLessThanSigns, new OperatorEntry(TokenKind.LessThanLessThanSigns, OperatorRole.Infix, 55, 56) },
        { TokenKind.GreaterThanGreaterThanSigns, new OperatorEntry(TokenKind.GreaterThanGreaterThanSigns, OperatorRole.Infix, 55, 56) },

        // NEW: Arrow (member dereference access)
        { TokenKind.MinusGreaterThan, new OperatorEntry(TokenKind.MinusGreaterThan, OperatorRole.Infix, 90, 91) },

        // NEW: Compound assignment (right-associative like =)
        { TokenKind.PlusEquals, new OperatorEntry(TokenKind.PlusEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.MinusEquals, new OperatorEntry(TokenKind.MinusEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.AsteriskEquals, new OperatorEntry(TokenKind.AsteriskEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.ForwardSlashEquals, new OperatorEntry(TokenKind.ForwardSlashEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.PercentageEquals, new OperatorEntry(TokenKind.PercentageEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.AmpersandEquals, new OperatorEntry(TokenKind.AmpersandEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.VerticalBarEquals, new OperatorEntry(TokenKind.VerticalBarEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.CaretEquals, new OperatorEntry(TokenKind.CaretEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.LessThanLessThanEquals, new OperatorEntry(TokenKind.LessThanLessThanEquals, OperatorRole.Infix, 10, 9) },
        { TokenKind.GreaterThanGreaterThanEquals, new OperatorEntry(TokenKind.GreaterThanGreaterThanEquals, OperatorRole.Infix, 10, 9) },
    };

    private static readonly OperatorTrieNode operatorTrie;
    private DiagnosticsManager diagnostics;
    private SourceText text;
    /// <summary> Backing token array for the active stream. </summary>
    private Token[] tokenBuffer = [];
    /// <summary> Start offset of the active slice within <see cref="tokenBuffer"/>. </summary>
    private int tokenStart;
    /// <summary> Number of tokens in the active slice. </summary>
    private int tokenLength;
    /// <summary> Sentinel end token returned when <see cref="TokenAt"/> reads at or past <see cref="tokenLength"/>. </summary>
    private Token eofSentinel = null!;
    /// <summary> Current index of Token being read from the token stream. </summary>
    private int current;
    /// <summary> Current Token being read from the token stream. </summary>
    private Token CurrentToken => TokenAt(current);
    /// <summary> Most recently consumed token, or the first token before any consumption has happened. </summary>
    private Token PreviousToken => current > 0 ? TokenAt(current - 1) : TokenAt(0);

    /// <summary> Returns the token at <paramref name="index"/> within the active stream slice, or <see cref="eofSentinel"/> past the end. </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token TokenAt(int index) =>
        (uint)index < (uint)tokenLength
            ? tokenBuffer[tokenStart + index]
            : eofSentinel;

    /// <summary> Parsed root produced by the last successful call to <see cref="Parse"/>. </summary>
    public CompilationUnit Root { get; private set; } = null!;

    /// <summary> Indicates whether the current token is one of the ordinary declaration modifiers recognized by the grammar. </summary>
    private bool IsCurrentTokenRegularModifier => CurrentToken.MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Extern or
                                                   MatchingKeywordKind.Protected or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.Virtual or MatchingKeywordKind.Override or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Static or MatchingKeywordKind.Partial or
                                                   MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly or MatchingKeywordKind.Mut or MatchingKeywordKind.Readonly or MatchingKeywordKind.Ext ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Global && !LooksLikeColonColonAt(1)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Untagged && IsUntaggedDeclarationModifierAt(current)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Managed && IsManagedDeclarationModifierAt(current)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Auto && IsAutoDeclarationModifierAt(current)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Async && IsAsyncDeclarationModifierAt(current)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.Const && IsConstDeclarationModifierAt(current)) ||
                                                   (CurrentToken.MatchingKind is MatchingKeywordKind.ConstOnly && IsConstOnlyDeclarationModifierAt(current));
    /// <summary> Indicates whether the current token is the contextual <c>intrinsic</c> modifier for an attribute declaration. </summary>
    private bool IsCurrentTokenIntrinsicAttributeModifier => CurrentToken.MatchingKind is MatchingKeywordKind.Intrinsic && IsIntrinsicAttributeModifierAt(current);
    /// <summary> Indicates whether the current token is one of the declaration modifiers recognized by the grammar. </summary>
    private bool IsCurrentTokenModifier => IsCurrentTokenRegularModifier || IsCurrentTokenIntrinsicAttributeModifier;
    /// <summary> Indicates whether the current token starts a bracketed attribute list. </summary>
    private bool IsCurrentTokenAttributeListStart => CurrentToken.Kind is TokenKind.LeftBracket;
    /// <summary> Indicates whether the current token can begin a type declaration. </summary>
    private bool IsCurrentTokenTypeDeclarationStart => CurrentToken.MatchingKind is MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or MatchingKeywordKind.Union or MatchingKeywordKind.Trait;
    /// <summary> Indicates whether a matching keyword kind is permitted as a type identifier. </summary>
    private static bool CanBeTypeIdentifier(MatchingKeywordKind matchingKind) =>
        matchingKind is not MatchingKeywordKind.New
        and not MatchingKeywordKind.Operator
        and not MatchingKeywordKind.If and not MatchingKeywordKind.While and not MatchingKeywordKind.For
        and not MatchingKeywordKind.Match
        and not MatchingKeywordKind.Return and not MatchingKeywordKind.Goto
        and not MatchingKeywordKind.Throw
        and not MatchingKeywordKind.Try and not MatchingKeywordKind.Catch and not MatchingKeywordKind.Finally
        and not MatchingKeywordKind.True and not MatchingKeywordKind.False
        and not MatchingKeywordKind.Default and not MatchingKeywordKind.This and not MatchingKeywordKind.Self
        and not MatchingKeywordKind.Func
        and not MatchingKeywordKind.Struct and not MatchingKeywordKind.Class
        and not MatchingKeywordKind.Enum and not MatchingKeywordKind.Union and not MatchingKeywordKind.Trait
        and not MatchingKeywordKind.Macro and not MatchingKeywordKind.ProcMacro and not MatchingKeywordKind.Attribute
        and not MatchingKeywordKind.Dyn and not MatchingKeywordKind.Untagged
        and not MatchingKeywordKind.Mut and not MatchingKeywordKind.Readonly and not MatchingKeywordKind.Ext and not MatchingKeywordKind.Extension
        and not MatchingKeywordKind.Let;

    /// <summary>
    /// Indicates whether a matching keyword kind is permitted as an unescaped declared identifier
    /// in the current lexical context (for example disallowing <c>this</c> inside receiver-accepting functions).
    /// </summary>
    private bool CanBeDeclaredIdentifier(MatchingKeywordKind matchingKind) =>
        !(inReceiverFunction && matchingKind is MatchingKeywordKind.This) &&
        matchingKind is not MatchingKeywordKind.New
        and not MatchingKeywordKind.If and not MatchingKeywordKind.While and not MatchingKeywordKind.For
        and not MatchingKeywordKind.Match
        and not MatchingKeywordKind.Return and not MatchingKeywordKind.Goto
        and not MatchingKeywordKind.Throw
        and not MatchingKeywordKind.Try and not MatchingKeywordKind.Catch and not MatchingKeywordKind.Finally
        and not MatchingKeywordKind.True and not MatchingKeywordKind.False
        and not MatchingKeywordKind.Default and not MatchingKeywordKind.Self
        and not MatchingKeywordKind.Func
        and not MatchingKeywordKind.Struct and not MatchingKeywordKind.Class
        and not MatchingKeywordKind.Enum and not MatchingKeywordKind.Union and not MatchingKeywordKind.Trait
        and not MatchingKeywordKind.Macro and not MatchingKeywordKind.ProcMacro and not MatchingKeywordKind.Attribute
        and not MatchingKeywordKind.Let;

    /// <summary> Tests whether <c>untagged</c> at a given token index is acting as a declaration modifier rather than a type modifier. </summary>
    private bool IsUntaggedDeclarationModifierAt(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind is not MatchingKeywordKind.Untagged)
            return false;

        int probe = tokenIndex + 1;

        while (probe < tokenLength)
        {
            var tok = TokenAt(probe);
            MatchingKeywordKind kind = tok.MatchingKind;

            // Declaration starts that untagged could modify
            if (kind is MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or MatchingKeywordKind.Union or MatchingKeywordKind.Trait or
                MatchingKeywordKind.Func or MatchingKeywordKind.Attribute or MatchingKeywordKind.Macro or MatchingKeywordKind.ProcMacro or MatchingKeywordKind.Literal or MatchingKeywordKind.Let)
                return true;

            // Receiver parameter starts: this, &this, &'a this, *this, mut &this, mut &'a this, mut *this
            if (kind is MatchingKeywordKind.This)
                return true;
            if (tok.Kind is TokenKind.Ampersand && probe + 1 < tokenLength &&
                (TokenAt(probe + 1).MatchingKind is MatchingKeywordKind.This ||
                 (TokenAt(probe + 1).Kind is TokenKind.Lifetime && probe + 2 < tokenLength && TokenAt(probe + 2).MatchingKind is MatchingKeywordKind.This)))
                return true;
            if (tok.Kind is TokenKind.Asterisk && probe + 1 < tokenLength && TokenAt(probe + 1).MatchingKind is MatchingKeywordKind.This)
                return true;
            if (kind is MatchingKeywordKind.Mut && probe + 2 < tokenLength &&
                (TokenAt(probe + 1).Kind is TokenKind.Ampersand or TokenKind.Asterisk) &&
                (TokenAt(probe + 2).MatchingKind is MatchingKeywordKind.This ||
                 (TokenAt(probe + 1).Kind is TokenKind.Ampersand && TokenAt(probe + 2).Kind is TokenKind.Lifetime && probe + 3 < tokenLength && TokenAt(probe + 3).MatchingKind is MatchingKeywordKind.This)))
                return true;

            // Other modifiers that might follow untagged in a modifier list
            if (kind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Extern or MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly or
                MatchingKeywordKind.Protected or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Static or MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Partial or MatchingKeywordKind.Mut or MatchingKeywordKind.Readonly or MatchingKeywordKind.Managed)
            {
                probe++;
                continue;
            }

            return false;
        }

        return false;
    }

    /// <summary> Tests whether <c>intrinsic</c> at a given token index is acting as an attribute-only modifier. </summary>
    private bool IsIntrinsicAttributeModifierAt(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind is not MatchingKeywordKind.Intrinsic)
            return false;

        int probe = tokenIndex + 1;

        while (probe < tokenLength)
        {
            MatchingKeywordKind kind = TokenAt(probe).MatchingKind;

            if (kind is MatchingKeywordKind.Attribute)
                return true;

            if (kind is MatchingKeywordKind.Intrinsic or MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Extern or MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly or
                MatchingKeywordKind.Protected or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Static or MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Partial)
            {
                probe++;
                continue;
            }

            return false;
        }

        return false;
    }

    /// <summary> Tests whether <c>const</c> at <paramref name="tokenIndex"/> acts as a declaration modifier. </summary>
    private bool IsConstDeclarationModifierAt(int tokenIndex) =>
        IsLeadingModifierBeforeDeclarationAt(tokenIndex, MatchingKeywordKind.Const, includeOperator: false);

    /// <summary> Tests whether <c>constonly</c> at <paramref name="tokenIndex"/> acts as a declaration modifier. </summary>
    private bool IsConstOnlyDeclarationModifierAt(int tokenIndex) =>
        IsLeadingModifierBeforeDeclarationAt(tokenIndex, MatchingKeywordKind.ConstOnly, includeOperator: true);

    /// <summary> Tests whether <c>async</c> at <paramref name="tokenIndex"/> acts as a function/method modifier. </summary>
    private bool IsAsyncDeclarationModifierAt(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind is not MatchingKeywordKind.Async)
            return false;

        int probe = tokenIndex + 1;
        while (probe < tokenLength)
        {
            MatchingKeywordKind kind = TokenAt(probe).MatchingKind;
            if (kind is MatchingKeywordKind.Func)
                return true;
            if (kind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or
                MatchingKeywordKind.Protected or MatchingKeywordKind.Static or MatchingKeywordKind.Virtual or
                MatchingKeywordKind.Override or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Unsafe or
                MatchingKeywordKind.UnsafeOnly or MatchingKeywordKind.Partial)
            {
                probe++;
                continue;
            }
            return false;
        }
        return false;
    }

    /// <summary> Tests whether <c>managed</c> at <paramref name="tokenIndex"/> acts as a type declaration modifier. </summary>
    private bool IsAutoDeclarationModifierAt(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind is not MatchingKeywordKind.Auto)
            return false;

        int probe = tokenIndex + 1;
        while (probe < tokenLength)
        {
            MatchingKeywordKind kind = TokenAt(probe).MatchingKind;
            if (kind is MatchingKeywordKind.Trait)
                return true;
            if (kind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or
                MatchingKeywordKind.Protected or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or
                MatchingKeywordKind.NonInherit or MatchingKeywordKind.Unsafe or MatchingKeywordKind.Managed or
                MatchingKeywordKind.Partial)
            {
                probe++;
                continue;
            }
            return false;
        }
        return false;
    }

    private bool IsManagedDeclarationModifierAt(int tokenIndex)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind is not MatchingKeywordKind.Managed)
            return false;

        int probe = tokenIndex + 1;
        while (probe < tokenLength)
        {
            MatchingKeywordKind kind = TokenAt(probe).MatchingKind;

            if (kind is MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or
                MatchingKeywordKind.Union or MatchingKeywordKind.Trait)
                return true;

            if (kind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or
                MatchingKeywordKind.Protected or MatchingKeywordKind.Static or MatchingKeywordKind.Unsealed or
                MatchingKeywordKind.Closed or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Unsafe or
                MatchingKeywordKind.UnsafeOnly or MatchingKeywordKind.Partial or MatchingKeywordKind.ConstOnly or
                MatchingKeywordKind.Untagged or MatchingKeywordKind.Managed)
            {
                probe++;
                continue;
            }

            return false;
        }

        return false;
    }

    /// <summary> Tests whether a leading keyword modifier at <paramref name="tokenIndex"/> precedes a compatible declaration. </summary>
    private bool IsLeadingModifierBeforeDeclarationAt(int tokenIndex, MatchingKeywordKind expectedKind, bool includeOperator)
    {
        if (tokenIndex < 0 || tokenIndex >= tokenLength || TokenAt(tokenIndex).MatchingKind != expectedKind)
            return false;

        int probe = tokenIndex + 1;
        while (probe < tokenLength)
        {
            MatchingKeywordKind kind = TokenAt(probe).MatchingKind;

            if (kind is MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or
                MatchingKeywordKind.Union or MatchingKeywordKind.Trait or MatchingKeywordKind.Attribute or
                MatchingKeywordKind.Extension or MatchingKeywordKind.Literal or MatchingKeywordKind.Macro or MatchingKeywordKind.ProcMacro ||
                kind is MatchingKeywordKind.Get or MatchingKeywordKind.Set ||
                (includeOperator && kind is MatchingKeywordKind.Operator))
            {
                return true;
            }

            if (kind is MatchingKeywordKind.Func && probe + 1 < tokenLength && TokenAt(probe + 1).Kind is not TokenKind.LeftParen)
                return true;

            if (kind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Public or MatchingKeywordKind.Private or
                MatchingKeywordKind.Internal or MatchingKeywordKind.Extern or MatchingKeywordKind.Intrinsic or
                MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly or MatchingKeywordKind.Protected or
                MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.Virtual or
                MatchingKeywordKind.Override or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Static or
                MatchingKeywordKind.Partial or MatchingKeywordKind.Readonly or MatchingKeywordKind.Ext or MatchingKeywordKind.Global or
                MatchingKeywordKind.Untagged or MatchingKeywordKind.Managed)
            {
                probe++;
                continue;
            }

            return LooksLikePropertyAfterModifiersAt(probe);
        }

        return false;
    }

    /// <summary> Speculatively tests whether tokens starting at <paramref name="probe"/> form a property header (<c>Ident: Type {</c>). </summary>
    private bool LooksLikePropertyAfterModifiersAt(int probe)
    {
        int savedLookahead = lookaheadCurrent;
        try
        {
            lookaheadCurrent = probe;
            var (_, nameSuccess) = LookaheadParseNamedSyntax();
            if (!nameSuccess || LookaheadCurrentToken.Kind is not TokenKind.Colon)
                return false;

            LookaheadConsume(); // ':'
            var (_, typeSuccess, _) = LookaheadParseTypeSyntax();
            return typeSuccess && LookaheadCurrentToken.Kind is TokenKind.LeftBrace;
        }
        finally
        {
            lookaheadCurrent = savedLookahead;
        }
    }

    /// <summary> Controls whether statement parsing should allow a trailing expression result. </summary>
    private enum StatementParseMode : byte
    {
        Normal,
        AllowFinalExpression,
        FunctionBody
    }

    /// <summary> Chooses which source location to use when synthesizing a missing token. </summary>
    private enum MissingTokenAnchor : byte
    {
        BeforeCurrent,
        AfterPrevious
    }

    /// <summary> Builds the shared operator trie once for the parser type. </summary>
    static Parser() => operatorTrie = BuildOperatorTrie();

    private bool allowImplicitTopLevel;
    private bool containsMacroSyntax;
    private bool inReceiverFunction;
    private bool inConstType;

    /// <summary> Checks whether a matching keyword kind represents a literal type keyword (<c>int</c>, <c>float</c>, <c>str</c>, or <c>char</c>). </summary>
    private static bool IsLiteralTypeKeyword(MatchingKeywordKind kind) =>
        kind is MatchingKeywordKind.Int or MatchingKeywordKind.Float or MatchingKeywordKind.Str or MatchingKeywordKind.Char;

    /// <summary> Checks whether the modifier list contains a <c>static</c> modifier. </summary>
    private static bool HasStaticModifier(IReadOnlyList<Token> modifiers)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind is MatchingKeywordKind.Static)
                return true;
        }
        return false;
    }

    /// <summary> Checks whether the modifier list contains a <c>const</c> or <c>constonly</c> modifier. </summary>
    private static bool HasConstModifier(IReadOnlyList<Token> modifiers)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly)
                return true;
        }
        return false;
    }

    /// <summary> Creates a parser over one token stream and shared diagnostics sink. </summary>
    public Parser(SourceText text, DiagnosticsManager diagnostics, bool allowImplicitTopLevel = false)
    {
        this.text = text;
        this.diagnostics = diagnostics;
        this.allowImplicitTopLevel = allowImplicitTopLevel;
    }

    /// <summary> Rebinds this parser instance to a new source buffer and diagnostics manager for pooled fragment parsing. </summary>
    internal void Reset(SourceText text, DiagnosticsManager diagnostics, bool allowImplicitTopLevel = false)
    {
        this.text = text;
        this.diagnostics = diagnostics;
        this.allowImplicitTopLevel = allowImplicitTopLevel;
        tokenBuffer = [];
        tokenStart = 0;
        tokenLength = 0;
        eofSentinel = null!;
        current = 0;
        lookaheadCurrent = 0;
        containsMacroSyntax = false;
        inReceiverFunction = false;
        inConstType = false;
    }

    /// <summary> Parses the token stream into a compilation unit syntax tree. </summary>
    /// <param name="tokens"> The token stream to parse. </param>
    public CompilationUnit Parse(TokenStream tokens)
    {
        SetInput(tokens);
        containsMacroSyntax = false;
        inReceiverFunction = false;
        inConstType = false;

        var compilationUnit = ParseCompilationUnit();
        Root = compilationUnit;

        return compilationUnit;
    }

    /// <summary> Binds the active parser cursors directly onto a cleaned <see cref="TokenStream"/> slice without copying. </summary>
    private void SetInput(TokenStream stream)
    {
        var clean = stream.WithoutBadTokens();
        clean.DeconstructRaw(out tokenBuffer, out tokenStart, out tokenLength, out var flags);
        current = 0;
        lookaheadCurrent = 0;

        if ((flags & TokenStreamFlags.EndsWithEndToken) != 0 && tokenLength > 0)
        {
            eofSentinel = tokenBuffer[tokenStart + tokenLength - 1];
        }
        else if (tokenLength > 0)
        {
            var last = tokenBuffer[tokenStart + tokenLength - 1];
            eofSentinel = new Token(last.Source ?? text, new TextSpan(last.Span.End, 0), TokenKind.EndToken, [], []);
        }
        else
        {
            eofSentinel = new Token(text, new TextSpan(text.Length, 0), TokenKind.EndToken, [], []);
        }
    }

    /// <summary> Parses a standalone token slice as a single expression. </summary>
    internal Expression ParseExpressionSnippet(TokenStream tokens)
    {
        SetInput(tokens);
        return ParseExpression();
    }

    /// <summary> Parses a standalone token slice into a synthetic <see cref="BlockExpression"/>, allowing a trailing expression without a semicolon. </summary>
    internal BlockExpression ParseBlockExpressionSnippet(TokenStream tokens)
    {
        SetInput(tokens);
        var locals = new List<Local>();
        Expression? finalExpression = null;

        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            var start = current;
            var local = ParseLocal(StatementParseMode.AllowFinalExpression);

            if (local is LocalExpressionStatement expressionStatement && expressionStatement.IsFinalExpression)
            {
                finalExpression = expressionStatement.Expression;
                break;
            }

            locals.Add(local);
            RecoverLocalIfStalled(start);
        }

        var openBrace = new Token(text, default, TokenKind.LeftBrace, [], []);
        var closeBrace = new Token(text, default, TokenKind.RightBrace, [], []);
        return new BlockExpression(openBrace, locals, finalExpression, closeBrace);
    }

    /// <summary> Parses a standalone token slice into a list of local statements and declarations. </summary>
    internal List<Local> ParseStatementsSnippet(TokenStream tokens)
    {
        SetInput(tokens);
        List<Local> locals = [];
        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            var start = current;
            var local = ParseLocal(StatementParseMode.AllowFinalExpression);
            locals.Add(local);
            RecoverLocalIfStalled(start);
        }
        return locals;
    }

    /// <summary> Parses a standalone token slice into a list of type member declarations. </summary>
    internal List<Member> ParseMembersSnippet(TokenStream tokens)
    {
        SetInput(tokens);
        List<Member> members = [];
        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            int start = current;
            members.Add(ParseMember());
            RecoverMemberIfStalled(start);
        }
        return members;
    }

    /// <summary> Parses a standalone token slice into a list of top-level items. </summary>
    internal List<TopLevel> ParseTopLevelsSnippet(TokenStream tokens)
    {
        SetInput(tokens);
        List<TopLevel> topLevels = [];
        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            int start = current;
            topLevels.Add(ParseTopLevel(allowImplicitTopLevel));
            RecoverTopLevelIfStalled(start);
        }
        return topLevels;
    }

    /// <summary>
    /// Attempts to parse a macro fragment of the specified <paramref name="kind"/> from <paramref name="slice"/>.
    /// </summary>
    /// <param name="kind">Macro parameter fragment kind to parse.</param>
    /// <param name="slice">Candidate token slice to parse from index 0.</param>
    /// <returns>Whether parsing succeeded without diagnostics and the number of tokens consumed.</returns>
    internal (bool Success, int ConsumedCount) TryParseMacroFragment(MacroParameterKind kind, TokenStream slice)
    {
        if (slice.Count == 0)
            return (false, 0);

        SetInput(slice);

        switch (kind)
        {
            case MacroParameterKind.Expression:
                _ = ParseExpression();
                break;
            case MacroParameterKind.Type:
                _ = ParseTypeSyntax();
                break;
            case MacroParameterKind.Statement:
                _ = ParseLocal(StatementParseMode.AllowFinalExpression);
                break;
            case MacroParameterKind.Block:
                if (CurrentToken.Kind is not TokenKind.LeftBrace)
                    return (false, 0);
                _ = ParseBlockExpression();
                break;
            case MacroParameterKind.Pattern:
                _ = ParsePattern();
                break;
            case MacroParameterKind.Path:
                if (CurrentToken.Kind is not TokenKind.Identifier)
                    return (false, 0);
                _ = ParseNamedSyntax(allowQualified: true, allowGenericName: true);
                break;
            case MacroParameterKind.Attribute:
                if (CurrentToken.Kind is not TokenKind.LeftBracket)
                    return (false, 0);
                _ = ParseAttributeList();
                break;
            default:
                return (false, 0);
        }

        int consumed = Math.Min(current, tokenLength);
        return (diagnostics.Diagnostics.Count == 0 && consumed > 0, consumed);
    }

    /// <summary> Recognizes token kinds that can stand in for literal expressions during parsing. </summary>
    private static bool IsLiteralTokenKind(TokenKind kind) =>
        kind is TokenKind.Integer or TokenKind.Float or TokenKind.Char or TokenKind.String
             or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedChar or TokenKind.SuffixedString;

    /// <summary> Returns whether the parser is positioned at a <c>[module: ...]</c> attribute list. </summary>
    private bool IsModuleAttributeListStart() =>
        CurrentToken.Kind is TokenKind.LeftBracket &&
        Peek().Kind is TokenKind.Identifier &&
        Peek().Value == "module" &&
        Peek(2).Kind is TokenKind.Colon;

    /// <summary> Parses the full compilation unit until the synthetic end token is reached. </summary>
    private CompilationUnit ParseCompilationUnit()
    {
        var directives = new List<Directive>();
        var moduleAttributes = new List<AttributeListSyntax>();
        bool topLevelStatementsEnabled = allowImplicitTopLevel;
        var topLevels = new List<TopLevel>();

        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            if (IsModuleAttributeListStart())
            {
                var modAttr = ParseAttributeList();
                moduleAttributes.Add(modAttr);
                if (topLevels.Count > 0)
                    diagnostics.ReportModuleAttributePlacement(modAttr.OpenBracket.Span, "module attributes must appear before any declarations");
                continue;
            }

            if (CurrentToken.Kind is TokenKind.Octothorpe || IsUsingDirective() || IsExternUsingDirective())
            {
                var parsedDirectives = ParseDirectives(out bool enabled, topLevelStatementsEnabled);
                directives.AddRange(parsedDirectives);
                topLevelStatementsEnabled = enabled;
                continue;
            }

            var start = current;
            var topLevel = ParseTopLevel(topLevelStatementsEnabled);
            topLevels.Add(topLevel);
            RecoverTopLevelIfStalled(start);
        }

        var eofToken = Consume();

        return new CompilationUnit(directives, topLevels, eofToken, topLevelStatementsEnabled, containsMacroSyntax, moduleAttributes);
    }

    /// <summary> Builds the operator trie used by combined-operator lookups. </summary>
    private static OperatorTrieNode BuildOperatorTrie()
    {
        var root = new OperatorTrieNode();

        foreach (var (value, kind) in OperatorDefinitions)
        {
            var node = root;

            foreach (char ch in value)
            {
                if (!node.Next.ContainsKey(ch))
                    node.Next[ch] = new OperatorTrieNode();

                node = node.Next[ch];
            }

            node.Kind = kind;
        }

        return root;
    }

    /// <summary> Checks whether the current token sequence begins a contextual <c>alias</c> declaration. </summary>
    private bool IsAliasDeclarationStart() =>
        CurrentToken.MatchingKind is MatchingKeywordKind.Alias &&
        Peek().Kind is TokenKind.Identifier &&
        CanBeDeclaredIdentifier(Peek().MatchingKind);

    /// <summary> Parses the next top-level construct based on the current token's grammar role. </summary>
    private TopLevel ParseTopLevel(bool topLevelStatementsEnabled)
    {
        if (IsExternUsingDirective())
            return new TopLevelExternUsingDirective(ParseExternUsingDirective());

        if (IsUsingDirective())
            return new TopLevelUsingDirective(ParseUsingDirective());
        else if (IsAliasDeclarationStart())
            return ParseTopLevelDeclaration(topLevelStatementsEnabled);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Namespace)
            return ParseNamespaceDeclaration(topLevelStatementsEnabled);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Macro or MatchingKeywordKind.ProcMacro)
            return ParseTopLevelDeclaration(topLevelStatementsEnabled);
        else if (CurrentToken.Kind is TokenKind.Dollar)
            return ParseTopLevelMacroInvocationDeclaration();
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Global && Peek().Kind is TokenKind.LeftBrace)
        {
            var attachedKeyword = Consume();
            return ParseTopLevelBlock(attachedKeyword, topLevelStatementsEnabled);
        }
        else if (CurrentToken.Kind is TokenKind.LeftBrace)
            return ParseTopLevelBlock(null, topLevelStatementsEnabled);
        else if (LooksLikeAttributeListInStatement() || IsCurrentTokenModifier || IsCurrentTokenTypeDeclarationStart ||
                 CurrentToken.MatchingKind is MatchingKeywordKind.Let or MatchingKeywordKind.Attribute or MatchingKeywordKind.Literal or MatchingKeywordKind.Extension ||
                 (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is not TokenKind.LeftParen) ||
                 (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is not TokenKind.LeftBrace && Peek().MatchingKind is not (MatchingKeywordKind.If or MatchingKeywordKind.For)))
            return ParseTopLevelDeclaration(topLevelStatementsEnabled);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.If or MatchingKeywordKind.While or MatchingKeywordKind.Return or MatchingKeywordKind.Goto ||
                 (CurrentToken.Kind is TokenKind.Identifier && Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1)))
            return ParseTopLevelStatementWithValidation(topLevelStatementsEnabled);

        return ParseTopLevelStatementWithValidation(topLevelStatementsEnabled);
    }

    /// <summary> Parses the next member declaration inside a type body. </summary>
    private Member ParseMember(IReadOnlyList<AttributeListSyntax>? initialAttributes = null)
    {
        if (IsExternUsingDirective())
            return new MemberExternUsingDirective(ParseExternUsingDirective());

        if (IsUsingDirective())
            return new MemberUsingDirective(ParseUsingDirective());

        if (CurrentToken.Kind is TokenKind.Dollar)
            return ParseMemberMacroInvocationDeclaration();

        if (CurrentToken.Kind is TokenKind.LeftBrace)
            return ParseMemberBlockDeclaration(null);

        IReadOnlyList<AttributeListSyntax> attributes;
        if (initialAttributes is not null && initialAttributes.Count > 0)
        {
            var parsed = ParseAttributeLists();
            if (parsed.Count > 0)
                attributes = [.. initialAttributes, .. parsed];
            else
                attributes = initialAttributes;
        }
        else
        {
            attributes = ParseAttributeLists();
        }
        var modifiers = ParseModifiers();

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Literal)
            return new MemberFunctionDeclaration(ParseLiteralFunctionDeclaration(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Macro)
            return new MemberMacroDeclaration(ParseMacroDeclaration(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.ProcMacro)
            return new MemberProcMacroDeclaration(ParseProcMacroDeclaration(attributes, modifiers));
        else if (CurrentToken.Kind is TokenKind.Dollar)
            return ParseMemberMacroInvocationDeclaration();
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Attribute)
            return ParseMemberAttributeDeclaration(attributes, modifiers);
        else if (IsCurrentTokenTypeDeclarationStart)
            return ParseMemberTypeDeclaration(attributes, modifiers);
        else if (IsAliasDeclarationStart())
            return ParseMemberAliasDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is not TokenKind.LeftParen)
            return new MemberFunctionDeclaration(ParseFunction(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is not TokenKind.LeftBrace)
            return ParseMemberConstantDeclaration(attributes, modifiers);
        else
            return ParseMemberFieldOrPropertyDeclaration(attributes, modifiers);
    }

    /// <summary> Parses the next local construct inside a block or function body. </summary>
    private Local ParseLocal(StatementParseMode parseMode = StatementParseMode.Normal)
    {
        if (IsExternUsingDirective())
            return new LocalExternUsingDirective(ParseExternUsingDirective());

        if (IsUsingDirective())
            return new LocalUsingDirective(ParseUsingDirective());

        if (CurrentToken.Kind is TokenKind.Dollar)
            return ParseLocalMacroInvocationDeclaration();

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Macro)
            return ParseLocalMacroDeclaration([], []);

        if (CurrentToken.MatchingKind is MatchingKeywordKind.ProcMacro)
            return ParseLocalProcMacroDeclaration([], []);

        if (CurrentToken.MatchingKind is MatchingKeywordKind.If or MatchingKeywordKind.While or MatchingKeywordKind.Return or MatchingKeywordKind.Goto)
            return ParseLocalStatement(parseMode);

        if (LooksLikeAttributeListInStatement() || IsCurrentTokenModifier || IsCurrentTokenTypeDeclarationStart ||
            IsAliasDeclarationStart() ||
            CurrentToken.MatchingKind is MatchingKeywordKind.Let or MatchingKeywordKind.Attribute or MatchingKeywordKind.Literal ||
            (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is not TokenKind.LeftParen) ||
            (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is not TokenKind.LeftBrace && Peek().MatchingKind is not (MatchingKeywordKind.If or MatchingKeywordKind.For)))
            return ParseLocalDeclaration(parseMode);

        return ParseLocalStatement(parseMode);
    }

    /// <summary> Parses a comma-separated generic-argument list up to the closing <c>&gt;</c>. </summary>
    private SeparatedSyntaxList<TypeSyntax> ParseGenericArgumentList()
    {
        var nodesAndSeparators = new List<SyntaxNode>();

        while (CurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            nodesAndSeparators.Add(ParseGenericArgument());

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        return new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators);
    }

    /// <summary>Parses either a type argument, a <c>Type as Trait</c> conformance argument, or a compile-time expression argument.</summary>
    private TypeSyntax ParseGenericArgument()
    {
        if (IsLiteralTokenKind(CurrentToken.Kind) || CurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
            return new LiteralGenericArgument(new LiteralExpression(Consume()));

        if (CurrentToken.Kind is TokenKind.Minus &&
            Peek().Kind is TokenKind.Integer or TokenKind.Float or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
        {
            var minusTok = Consume();
            var litTok = Consume();
            var combinedSpan = new TextSpan(minusTok.Span.Start, litTok.Span.End - minusTok.Span.Start);
            var negTok = Token.Create(litTok.Source, combinedSpan, litTok.Kind, minusTok.LeadingTrivia, litTok.TrailingTrivia, litTok.MatchingKind, "-" + litTok.Value, litTok.IsEscapedIdentifier);
            return new LiteralGenericArgument(new LiteralExpression(negTok));
        }

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is TokenKind.LeftBrace)
            return new ConstGenericArgument(ParseConstExpression());

        if (CurrentToken.Kind is TokenKind.Lifetime)
            return new LifetimeTypeSyntax(Consume());

        if (CurrentToken.Kind is TokenKind.Identifier &&
            CurrentToken.MatchingKind is not MatchingKeywordKind.Self &&
            Peek().Kind is TokenKind.Equals)
        {
            var name = Consume();
            var eq = Consume();
            var boundType = ParseTypeSyntax();
            return new AssociatedTypeBindingSyntax(name, eq, boundType);
        }

        if (CurrentToken.Kind is TokenKind.Identifier &&
            CurrentToken.MatchingKind is not MatchingKeywordKind.Self &&
            Peek().Kind is TokenKind.Comma or TokenKind.GreaterThanSign)
            return new NamedExpressionGenericArgument(new IdentifierNameExpression(Consume()));

        var type = ParseTypeSyntax();

        if (CurrentToken.MatchingKind is MatchingKeywordKind.As)
        {
            var asKeyword = Consume();
            var traitType = ParseTypeSyntax();
            return new ConformanceQualifiedType(type, asKeyword, traitType);
        }

        return type;
    }

    /// <summary> Parses one complete generic argument clause, including the surrounding angle brackets. </summary>
    private (Token LessThan, SeparatedSyntaxList<TypeSyntax> GenericArguments, Token GreaterThan) ParseGenerics()
    {
        var lessThan = Consume();
        var genericArguments = ParseGenericArgumentList();
        var greaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close the generic argument list");

        return (lessThan, genericArguments, greaterThan);
    }

    /// <summary> Advances one step through the operator trie using the leading source character of <paramref name="token"/>. </summary>
    private static bool TryStepOperatorTrie(Token token, SourceText fallbackText, OperatorTrieNode currentNode, out OperatorTrieNode nextNode)
    {
        nextNode = null!;
        if (token.Span.Length == 0 ||
            token.Kind is TokenKind.LeftParen or TokenKind.RightParen or TokenKind.LeftBracket or TokenKind.RightBracket
                or TokenKind.LeftBrace or TokenKind.RightBrace or TokenKind.Semicolon or TokenKind.Comma
                or TokenKind.Identifier or TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
                or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar
                or TokenKind.MissingToken or TokenKind.BadToken)
        {
            return false;
        }

        var tokenSource = token.Source ?? fallbackText;
        if ((uint)token.Span.Start >= (uint)tokenSource.Length || !currentNode.Next.TryGetValue((char)tokenSource[token.Span.Start], out var matched))
            return false;

        nextNode = matched;
        return true;
    }

    /// <summary> Returns the length and combined form of combined operator token types. </summary>
    /// <returns> The length and TokenKind of the combined operators. </returns>
    private (TokenKind Kind, int Length) GetCombinedOperatorData()
    {
        var node = operatorTrie;
        int length = 0;
        TokenKind? foundKind = null;

        Token? prevToken = null;

        // Read ahead using Peek(i), character by character
        for (int i = 0; ; i++)
        {
            var token = Peek(i);

            if (token.Kind is TokenKind.EndToken)
                break; // end of tokens

            var tokenSource = token.Source ?? text;

            if (prevToken is not null && ((prevToken.Source ?? text) != tokenSource ||
                                          prevToken.Span.End != token.Span.Start ||
                                          prevToken.HasTrailingTrivia ||
                                          token.HasLeadingTrivia))
                break; // trivia or source boundary between operator characters

            if (!TryStepOperatorTrie(token, text, node, out node))
                break; // no further match

            length = i + 1;
            foundKind = node.Kind;
            prevToken = token;
        }

        return (foundKind ?? TokenKind.NullToken, length);
    }

    /// <summary> Consumes one logical operator token, combining adjacent raw tokens when necessary. </summary>
    private Token ConsumeOperator()
    {
        var (kind, length) = GetCombinedOperatorData();

        Token first = default!;
        Token token = default!;

        if (length == 0)
            return new Token(CurrentToken.Source ?? text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.NullToken, [], []);

        for (int i = 0; i < length; i++)
        {
            token = Consume();

            if (i == 0)
                first = token;
        }

        Token last = token;

        return Token.CreateMerged(first.Source ?? text, new TextSpan(first.Span.Start, last.Span.End - first.Span.Start), kind, first, last);
    }

    /// <summary> Parses a top-level statement, reporting a diagnostic when top-level statements are not enabled by a pragma. </summary>
    private TopLevelStatement ParseTopLevelStatementWithValidation(bool topLevelStatementsEnabled)
    {
        if (!topLevelStatementsEnabled)
            diagnostics.ReportTopLevelPragmaRequired(CurrentToken.Span, CurrentToken.Source);

        return ParseTopLevelStatement();
    }

    /// <summary> Peek ahead in the tokens list by specified offset. </summary>
    /// <param name="offset"> Offset by which to peek ahead. By default, it is 1. </param>
    /// <returns> Token at the index peeked. Returns last token from the list if the offset added to current index exceeds the token list count. </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token Peek(int offset = 1) => TokenAt(current + offset);

    /// <summary> Consumes the current token and moves the current index ahead by 1. </summary>
    /// <returns> The token consumed. </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Token Consume()
    {
        var currentToken = CurrentToken;
        current++;

        return currentToken;
    }
}