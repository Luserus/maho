using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Maho.Diagnostics;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Lexes UTF-8 source bytes into tokens using <see cref="Rune"/> for non-ASCII Unicode handling. </summary>
internal sealed partial class Lexer
{
    private readonly DiagnosticsManager diagnostics;
    private readonly SourceText text;
    private int current;
    private TokenKind kind = TokenKind.NullToken;
    private readonly TokenStreamBuilder tokenBuilder;
    private readonly List<SyntaxTrivia> fileTrivia;

    /// <summary> Tokens lexed by the Lexer. </summary>
    public TokenStream Tokens { get; private set; } = TokenStream.Empty;

    /// <summary> Initializes a new instance of the Lexer class. </summary>
    public Lexer(SourceText sourceText, DiagnosticsManager diagnosticsManager)
    {
        text = sourceText;
        diagnostics = diagnosticsManager;
        tokenBuilder = new TokenStreamBuilder(Math.Max(64, sourceText.Length / 4));
        fileTrivia = [with(Math.Max(32, sourceText.Length / 8))];
    }

    /// <summary> Lexes the UTF-8 source buffer into tokens with trivia. </summary>
    public TokenStream Lex()
    {
        tokenBuilder.Clear();
        fileTrivia.Clear();
        ReadOnlySpan<byte> src = text.AsBytes();

        while (current < src.Length)
        {
            var (leadStart, leadLen) = LexTriviaInto(src);

            if (current >= src.Length)
            {
                tokenBuilder.Add(BuildToken(new TextSpan(src.Length, 0), TokenKind.EndToken, leadStart, leadLen, 0, 0, MatchingKeywordKind.None, false));
                text.AttachTriviaBuffer(fileTrivia.Count == 0 ? [] : fileTrivia.ToArray());
                Tokens = tokenBuilder.ToTokenStream(transferOwnership: true);
                return Tokens;
            }

            bool isEscapedIdentifier = src[current] == (byte)'@' && UnicodeIdentifier.IsIdentifierStart(src, current + 1, out _);
            var (span, tokKind) = LexTokenData(src);
            var (trailStart, trailLen) = LexTriviaInto(src);
            var matching = MatchingKeywordKind.None;

            if (tokKind is TokenKind.Identifier && !isEscapedIdentifier)
                matching = MatchKeywordKind(src.Slice(span.Start, span.Length));

            tokenBuilder.Add(BuildToken(span, tokKind, leadStart, leadLen, trailStart, trailLen, matching, isEscapedIdentifier));
        }

        tokenBuilder.Add(Token.FromPackedTrivia(text, new TextSpan(src.Length, 0), TokenKind.EndToken, 0UL));
        text.AttachTriviaBuffer(fileTrivia.Count == 0 ? [] : fileTrivia.ToArray());
        Tokens = tokenBuilder.ToTokenStream(transferOwnership: true);
        return Tokens;
    }

    private Token BuildToken(
        TextSpan span,
        TokenKind tokKind,
        int leadStart,
        int leadLen,
        int trailStart,
        int trailLen,
        MatchingKeywordKind matching,
        bool isEscapedIdentifier)
    {
        if (leadLen <= Token.MaxPackedTriviaLength &&
            trailLen <= Token.MaxPackedTriviaLength &&
            (leadLen == 0 || leadStart <= Token.MaxPackedTriviaStart) &&
            (trailLen == 0 || trailStart <= Token.MaxPackedTriviaStart))
        {
            ulong packed = Token.PackTrivia(leadLen == 0 ? 0 : leadStart, leadLen, trailLen == 0 ? 0 : trailStart, trailLen);
            return Token.FromPackedTrivia(text, span, tokKind, packed, matching, isEscapedIdentifier);
        }

        var lead = leadLen == 0 ? [] : fileTrivia.GetRange(leadStart, leadLen).ToArray();
        var trail = trailLen == 0 ? [] : fileTrivia.GetRange(trailStart, trailLen).ToArray();
        return Token.Create(text, span, tokKind, lead, trail, matching, customValue: null, isEscapedIdentifier: isEscapedIdentifier);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte CurrentByte(ReadOnlySpan<byte> src) => (uint)current < (uint)src.Length ? src[current] : (byte)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte Peek(ReadOnlySpan<byte> src, int offset = 1)
    {
        int idx = current + offset;
        return (uint)idx < (uint)src.Length ? src[idx] : (byte)0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigit(byte b) => (uint)(b - (byte)'0') <= 9u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiHexDigit(byte b) =>
        (uint)(b - (byte)'0') <= 9u || (uint)((b | 0x20) - (byte)'a') <= 5u;

    /// <summary> Lexes one token from <paramref name="src"/> starting at <see cref="current"/>. </summary>
    private (TextSpan Span, TokenKind kind) LexTokenData(ReadOnlySpan<byte> src)
    {
        int start = current;
        byte cur = CurrentByte(src);

        if (cur == (byte)'@' && UnicodeIdentifier.IsIdentifierStart(src, current + 1, out _))
        {
            current++; // skip '@'
            int idStart = current;

            while (UnicodeIdentifier.IsIdentifierContinue(src, current, out int advance))
                current += advance;

            kind = TokenKind.Identifier;
            return (new TextSpan(idStart, current - idStart), kind);
        }
        else if (UnicodeIdentifier.IsIdentifierStart(src, current, out int startLen))
        {
            kind = TokenKind.Identifier;
            current += startLen;

            while (UnicodeIdentifier.IsIdentifierContinue(src, current, out int continueLen))
                current += continueLen;
        }
        else if (IsAsciiDigit(cur))
        {
            if (cur == (byte)'0' && (Peek(src, 1) is (byte)'b' or (byte)'B') &&
                (Peek(src, 2) is (byte)'0' or (byte)'1' || (Peek(src, 2) == (byte)'_' && Peek(src, 3) is (byte)'0' or (byte)'1')))
            {
                kind = TokenKind.Integer;
                current += 2;

                while (CurrentByte(src) is (byte)'0' or (byte)'1' or (byte)'_')
                    current++;

                if (ScanNumericSuffix(src))
                    kind = TokenKind.SuffixedInteger;
            }
            else if (cur == (byte)'0' && (Peek(src, 1) is (byte)'x' or (byte)'X') &&
                (IsAsciiHexDigit(Peek(src, 2)) || (Peek(src, 2) == (byte)'_' && IsAsciiHexDigit(Peek(src, 3)))))
            {
                kind = TokenKind.Integer;
                current += 2;

                while (IsAsciiHexDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                    current++;

                if (ScanNumericSuffix(src))
                    kind = TokenKind.SuffixedInteger;
            }
            else
            {
                kind = TokenKind.Integer;

                while (IsAsciiDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                    current++;

                if (CurrentByte(src) == (byte)'.' && IsAsciiDigit(Peek(src, 1)))
                {
                    kind = TokenKind.Float;
                    current++;

                    while (IsAsciiDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                        current++;
                }

                if (IsExponentStart(src))
                {
                    kind = TokenKind.Float;
                    current++;

                    if (CurrentByte(src) is (byte)'+' or (byte)'-')
                        current++;

                    while (IsAsciiDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                        current++;
                }

                if (ScanNumericSuffix(src))
                    kind = kind == TokenKind.Float ? TokenKind.SuffixedFloat : TokenKind.SuffixedInteger;
            }

            return (new TextSpan(start, current - start), kind);
        }
        else if (cur < 0x80 && AsciiOperators[cur] is var opKind && opKind != TokenKind.NullToken)
        {
            if (opKind is TokenKind.SingleQuote)
            {
                if (UnicodeIdentifier.IsIdentifierStart(src, current + 1, out int idStartLen))
                {
                    int probe = current + 1 + idStartLen;
                    while (UnicodeIdentifier.IsIdentifierContinue(src, probe, out int adv))
                        probe += adv;

                    if (probe >= src.Length || src[probe] is not ((byte)'\'' or (byte)'\\'))
                    {
                        current = probe;
                        kind = TokenKind.Lifetime;
                        return (new TextSpan(start, current - start), kind);
                    }
                }

                return LexQuotedLiteral(src, start, (byte)'\'', TokenKind.Char);
            }
            else if (opKind is TokenKind.DoubleQuote)
            {
                return LexQuotedLiteral(src, start, (byte)'"', TokenKind.String);
            }
            else if (opKind is TokenKind.Dot && IsAsciiDigit(Peek(src)) && !(current > 0 && src[current - 1] == (byte)'.'))
            {
                kind = TokenKind.Float;
                current++;

                while (IsAsciiDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                    current++;

                if (IsExponentStart(src))
                {
                    kind = TokenKind.Float;
                    current++;

                    if (CurrentByte(src) is (byte)'+' or (byte)'-')
                        current++;

                    while (IsAsciiDigit(CurrentByte(src)) || CurrentByte(src) == (byte)'_')
                        current++;
                }

                if (ScanNumericSuffix(src))
                    kind = TokenKind.SuffixedFloat;

                return (new TextSpan(start, current - start), kind);
            }
            else
            {
                kind = opKind;
                current++;
            }
        }
        else if (cur >= 0x80)
        {
            var status = Rune.DecodeFromUtf8(src[current..], out _, out int consumed);
            int len = Math.Max(1, consumed);
            kind = TokenKind.BadToken;
            if (status == OperationStatus.Done)
                ReportBadToken(start, len);
            else
                ReportInvalidUtf8(start, len);
            current += len;
        }
        else
        {
            kind = TokenKind.BadToken;
            ReportBadToken(start, 1);
            current++;
        }

        return (new TextSpan(start, current - start), kind);
    }

    /// <summary>
    /// Lexes a quoted literal over UTF-8 bytes, validating UTF-8 sequences and counting Unicode <see cref="Rune"/> scalars.
    /// </summary>
    private (TextSpan Span, TokenKind Kind) LexQuotedLiteral(ReadOnlySpan<byte> src, int start, byte terminator, TokenKind tokenKind)
    {
        kind = tokenKind;
        current++; // opening quote
        int characterCount = 0;

        while (true)
        {
            if (current >= src.Length)
            {
                ReportUnterminatedLiteral(start, tokenKind);
                return (new TextSpan(start, current - start), tokenKind);
            }

            byte b = src[current];
            if (b is (byte)'\r' or (byte)'\n')
            {
                ReportUnterminatedLiteral(start, tokenKind);
                return (new TextSpan(start, current - start), tokenKind);
            }

            if (b == terminator)
            {
                current++;

                if (tokenKind is TokenKind.Char)
                    ReportCharacterLiteralLength(start, characterCount);

                if (UnicodeIdentifier.IsIdentifierStart(src, current, out int suffixStartLen))
                {
                    current += suffixStartLen;
                    while (UnicodeIdentifier.IsIdentifierContinue(src, current, out int continueLen))
                        current += continueLen;

                    kind = tokenKind == TokenKind.Char ? TokenKind.SuffixedChar : TokenKind.SuffixedString;
                    return (new TextSpan(start, current - start), kind);
                }

                return (new TextSpan(start, current - start), tokenKind);
            }

            if (b == (byte)'\\')
            {
                current++;

                if (current >= src.Length || src[current] is (byte)'\r' or (byte)'\n')
                {
                    ReportUnterminatedLiteral(start, tokenKind);
                    return (new TextSpan(start, current - start), tokenKind);
                }

                if (src[current] < 0x80)
                {
                    current++;
                }
                else
                {
                    var escStatus = Rune.DecodeFromUtf8(src[current..], out _, out int escConsumed);
                    int escLen = Math.Max(1, escConsumed);
                    if (escStatus != OperationStatus.Done)
                        ReportInvalidUtf8(current, escLen);
                    current += escLen;
                }

                characterCount++;
                continue;
            }

            if (b < 0x80)
            {
                current++;
            }
            else
            {
                var status = Rune.DecodeFromUtf8(src[current..], out _, out int consumed);
                int len = Math.Max(1, consumed);
                if (status != OperationStatus.Done)
                    ReportInvalidUtf8(current, len);
                current += len;
            }

            characterCount++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsExponentStart(ReadOnlySpan<byte> src)
    {
        if (CurrentByte(src) is not ((byte)'e' or (byte)'E'))
            return false;

        byte p1 = Peek(src, 1);
        if (IsAsciiDigit(p1) || (p1 == (byte)'_' && IsAsciiDigit(Peek(src, 2))))
            return true;

        if (p1 is (byte)'+' or (byte)'-')
        {
            byte p2 = Peek(src, 2);
            return IsAsciiDigit(p2) || (p2 == (byte)'_' && IsAsciiDigit(Peek(src, 3)));
        }

        return false;
    }

    private bool ScanNumericSuffix(ReadOnlySpan<byte> src)
    {
        if (UnicodeIdentifier.IsIdentifierStart(src, current, out int startLen))
        {
            if (CurrentByte(src) == (byte)'_' && !UnicodeIdentifier.IsIdentifierContinue(src, current + 1, out _))
                return false;

            current += startLen;
            while (UnicodeIdentifier.IsIdentifierContinue(src, current, out int continueLen))
                current += continueLen;

            return true;
        }

        return false;
    }

    /// <summary> Lexes leading/trailing whitespace and comments over UTF-8 bytes into <see cref="fileTrivia"/>. </summary>
    private (int Start, int Length) LexTriviaInto(ReadOnlySpan<byte> src)
    {
        int baseIndex = fileTrivia.Count;
        var tokenKind = kind;

        while (current < src.Length)
        {
            SyntaxTriviaKind triviaKind;
            int start = current;
            byte cur = src[current];

            if (cur == (byte)' ')
            {
                current++;
                triviaKind = SyntaxTriviaKind.Whitespace;
                tokenKind = TokenKind.Whitespace;

                while (current < src.Length && src[current] == (byte)' ')
                    current++;

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else if (cur == (byte)'\t')
            {
                current++;
                triviaKind = SyntaxTriviaKind.Whitespace;
                tokenKind = TokenKind.Tabspace;

                while (current < src.Length && src[current] == (byte)'\t')
                    current++;

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else if (cur == (byte)'\n')
            {
                current++;
                triviaKind = SyntaxTriviaKind.EndOfLine;
                tokenKind = TokenKind.Newline;

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else if (cur == (byte)'\r' && Peek(src) == (byte)'\n')
            {
                current += 2;
                triviaKind = SyntaxTriviaKind.EndOfLine;
                tokenKind = TokenKind.Newline;

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else if (cur == (byte)'/' && Peek(src) == (byte)'/')
            {
                current += 2;
                triviaKind = SyntaxTriviaKind.SingleLineComment;
                tokenKind = TokenKind.SingleLineComment;

                while (current < src.Length)
                {
                    byte cb = src[current];
                    if (cb is (byte)'\r' or (byte)'\n')
                        break;

                    if (cb < 0x80)
                    {
                        current++;
                    }
                    else
                    {
                        var status = Rune.DecodeFromUtf8(src[current..], out _, out int consumed);
                        int len = Math.Max(1, consumed);
                        if (status != OperationStatus.Done)
                            ReportInvalidUtf8(current, len);
                        current += len;
                    }
                }

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else if (cur == (byte)'/' && Peek(src) == (byte)'*')
            {
                current += 2;
                triviaKind = SyntaxTriviaKind.MultiLineComment;
                tokenKind = TokenKind.MultiLineComment;

                while (true)
                {
                    if (current >= src.Length)
                    {
                        ReportUnterminatedMultiLineComment(start);
                        break;
                    }

                    byte cb = src[current];
                    if (cb == (byte)'*' && Peek(src) == (byte)'/')
                    {
                        current += 2;
                        break;
                    }

                    if (cb < 0x80)
                    {
                        current++;
                    }
                    else
                    {
                        var status = Rune.DecodeFromUtf8(src[current..], out _, out int consumed);
                        int len = Math.Max(1, consumed);
                        if (status != OperationStatus.Done)
                            ReportInvalidUtf8(current, len);
                        current += len;
                    }
                }

                fileTrivia.Add(new(triviaKind, new TextSpan(start, current - start)));
            }
            else
            {
                break;
            }
        }

        kind = tokenKind;
        return (baseIndex, fileTrivia.Count - baseIndex);
    }

    /// <summary> Maps a UTF-8 identifier span to its contextual keyword classification without allocating. </summary>
    private static MatchingKeywordKind MatchKeywordKind(ReadOnlySpan<byte> identifier) => identifier.Length switch
    {
        2 when identifier.SequenceEqual("if"u8) => MatchingKeywordKind.If,
        2 when identifier.SequenceEqual("as"u8) => MatchingKeywordKind.As,
        2 when identifier.SequenceEqual("is"u8) => MatchingKeywordKind.Is,
        2 when identifier.SequenceEqual("in"u8) => MatchingKeywordKind.In,
        3 when identifier.SequenceEqual("out"u8) => MatchingKeywordKind.Out,
        3 when identifier.SequenceEqual("for"u8) => MatchingKeywordKind.For,
        3 when identifier.SequenceEqual("get"u8) => MatchingKeywordKind.Get,
        3 when identifier.SequenceEqual("new"u8) => MatchingKeywordKind.New,
        3 when identifier.SequenceEqual("set"u8) => MatchingKeywordKind.Set,
        3 when identifier.SequenceEqual("let"u8) => MatchingKeywordKind.Let,
        3 when identifier.SequenceEqual("mut"u8) => MatchingKeywordKind.Mut,
        3 when identifier.SequenceEqual("dyn"u8) => MatchingKeywordKind.Dyn,
        3 when identifier.SequenceEqual("int"u8) => MatchingKeywordKind.Int,
        3 when identifier.SequenceEqual("ref"u8) => MatchingKeywordKind.Ref,
        3 when identifier.SequenceEqual("str"u8) => MatchingKeywordKind.Str,
        3 when identifier.SequenceEqual("try"u8) => MatchingKeywordKind.Try,
        3 when identifier.SequenceEqual("ext"u8) => MatchingKeywordKind.Ext,
        3 when identifier.SequenceEqual("any"u8) => MatchingKeywordKind.Any,
        4 when identifier.SequenceEqual("auto"u8) => MatchingKeywordKind.Auto,
        4 when identifier.SequenceEqual("goto"u8) => MatchingKeywordKind.Goto,
        4 when identifier.SequenceEqual("else"u8) => MatchingKeywordKind.Else,
        4 when identifier.SequenceEqual("enum"u8) => MatchingKeywordKind.Enum,
        4 when identifier.SequenceEqual("char"u8) => MatchingKeywordKind.Char,
        4 when identifier.SequenceEqual("with"u8) => MatchingKeywordKind.With,
        4 when identifier.SequenceEqual("expr"u8) => MatchingKeywordKind.Expr,
        4 when identifier.SequenceEqual("type"u8) => MatchingKeywordKind.Type,
        4 when identifier.SequenceEqual("stmt"u8) => MatchingKeywordKind.Stmt,
        4 when identifier.SequenceEqual("true"u8) => MatchingKeywordKind.True,
        4 when identifier.SequenceEqual("this"u8) => MatchingKeywordKind.This,
        4 when identifier.SequenceEqual("self"u8) => MatchingKeywordKind.Self,
        4 when identifier.SequenceEqual("func"u8) => MatchingKeywordKind.Func,
        4 when identifier.SequenceEqual("some"u8) => MatchingKeywordKind.Some,
        5 when identifier.SequenceEqual("false"u8) => MatchingKeywordKind.False,
        5 when identifier.SequenceEqual("ident"u8) => MatchingKeywordKind.Ident,
        5 when identifier.SequenceEqual("token"u8) => MatchingKeywordKind.Token,
        5 when identifier.SequenceEqual("while"u8) => MatchingKeywordKind.While,
        5 when identifier.SequenceEqual("using"u8) => MatchingKeywordKind.Using,
        5 when identifier.SequenceEqual("alias"u8) => MatchingKeywordKind.Alias,
        5 when identifier.SequenceEqual("yield"u8) => MatchingKeywordKind.Yield,
        5 when identifier.SequenceEqual("async"u8) => MatchingKeywordKind.Async,
        5 when identifier.SequenceEqual("await"u8) => MatchingKeywordKind.Await,
        5 when identifier.SequenceEqual("break"u8) => MatchingKeywordKind.Break,
        5 when identifier.SequenceEqual("throw"u8) => MatchingKeywordKind.Throw,
        5 when identifier.SequenceEqual("catch"u8) => MatchingKeywordKind.Catch,
        5 when identifier.SequenceEqual("float"u8) => MatchingKeywordKind.Float,
        5 when identifier.SequenceEqual("class"u8) => MatchingKeywordKind.Class,
        5 when identifier.SequenceEqual("union"u8) => MatchingKeywordKind.Union,
        5 when identifier.SequenceEqual("trait"u8) => MatchingKeywordKind.Trait,
        5 when identifier.SequenceEqual("where"u8) => MatchingKeywordKind.Where,
        5 when identifier.SequenceEqual("const"u8) => MatchingKeywordKind.Const,
        5 when identifier.SequenceEqual("macro"u8) => MatchingKeywordKind.Macro,
        5 when identifier.SequenceEqual("match"u8) => MatchingKeywordKind.Match,
        5 when identifier.SequenceEqual("field"u8) => MatchingKeywordKind.Field,
        5 when identifier.SequenceEqual("value"u8) => MatchingKeywordKind.Value,
        6 when identifier.SequenceEqual("nameof"u8) => MatchingKeywordKind.Nameof,
        6 when identifier.SequenceEqual("tokens"u8) => MatchingKeywordKind.Tokens,
        6 when identifier.SequenceEqual("global"u8) => MatchingKeywordKind.Global,
        6 when identifier.SequenceEqual("return"u8) => MatchingKeywordKind.Return,
        6 when identifier.SequenceEqual("public"u8) => MatchingKeywordKind.Public,
        6 when identifier.SequenceEqual("extern"u8) => MatchingKeywordKind.Extern,
        6 when identifier.SequenceEqual("struct"u8) => MatchingKeywordKind.Struct,
        6 when identifier.SequenceEqual("static"u8) => MatchingKeywordKind.Static,
        6 when identifier.SequenceEqual("unsafe"u8) => MatchingKeywordKind.Unsafe,
        6 when identifier.SequenceEqual("closed"u8) => MatchingKeywordKind.Closed,
        6 when identifier.SequenceEqual("prefix"u8) => MatchingKeywordKind.Prefix,
        4 when identifier.SequenceEqual("auto"u8) => MatchingKeywordKind.Auto,
        6 when identifier.SequenceEqual("derive"u8) => MatchingKeywordKind.Derive,
        7 when identifier.SequenceEqual("partial"u8) => MatchingKeywordKind.Partial,
        7 when identifier.SequenceEqual("default"u8) => MatchingKeywordKind.Default,
        7 when identifier.SequenceEqual("private"u8) => MatchingKeywordKind.Private,
        7 when identifier.SequenceEqual("virtual"u8) => MatchingKeywordKind.Virtual,
        7 when identifier.SequenceEqual("managed"u8) => MatchingKeywordKind.Managed,
        7 when identifier.SequenceEqual("postfix"u8) => MatchingKeywordKind.Postfix,
        7 when identifier.SequenceEqual("literal"u8) => MatchingKeywordKind.Literal,
        7 when identifier.SequenceEqual("finally"u8) => MatchingKeywordKind.Finally,
        8 when identifier.SequenceEqual("unsealed"u8) => MatchingKeywordKind.Unsealed,
        8 when identifier.SequenceEqual("internal"u8) => MatchingKeywordKind.Internal,
        8 when identifier.SequenceEqual("operator"u8) => MatchingKeywordKind.Operator,
        8 when identifier.SequenceEqual("untagged"u8) => MatchingKeywordKind.Untagged,
        8 when identifier.SequenceEqual("override"u8) => MatchingKeywordKind.Override,
        8 when identifier.SequenceEqual("readonly"u8) => MatchingKeywordKind.Readonly,
        9 when identifier.SequenceEqual("intrinsic"u8) => MatchingKeywordKind.Intrinsic,
        9 when identifier.SequenceEqual("attribute"u8) => MatchingKeywordKind.Attribute,
        9 when identifier.SequenceEqual("protected"u8) => MatchingKeywordKind.Protected,
        9 when identifier.SequenceEqual("namespace"u8) => MatchingKeywordKind.Namespace,
        9 when identifier.SequenceEqual("extension"u8) => MatchingKeywordKind.Extension,
        9 when identifier.SequenceEqual("procmacro"u8) => MatchingKeywordKind.ProcMacro,
        9 when identifier.SequenceEqual("constonly"u8) => MatchingKeywordKind.ConstOnly,
        10 when identifier.SequenceEqual("unsafeonly"u8) => MatchingKeywordKind.UnsafeOnly,
        10 when identifier.SequenceEqual("noninherit"u8) => MatchingKeywordKind.NonInherit,
        _ => MatchingKeywordKind.None,
    };

    private static readonly TokenKind[] AsciiOperators = BuildAsciiOperators();

    private static TokenKind[] BuildAsciiOperators()
    {
        var table = new TokenKind[128];
        table['!'] = TokenKind.ExclamationMark;
        table['"'] = TokenKind.DoubleQuote;
        table['#'] = TokenKind.Octothorpe;
        table['%'] = TokenKind.Percentage;
        table['&'] = TokenKind.Ampersand;
        table['|'] = TokenKind.VerticalBar;
        table['\''] = TokenKind.SingleQuote;
        table['('] = TokenKind.LeftParen;
        table[')'] = TokenKind.RightParen;
        table['*'] = TokenKind.Asterisk;
        table['+'] = TokenKind.Plus;
        table[','] = TokenKind.Comma;
        table['-'] = TokenKind.Minus;
        table['.'] = TokenKind.Dot;
        table['/'] = TokenKind.ForwardSlash;
        table[':'] = TokenKind.Colon;
        table[';'] = TokenKind.Semicolon;
        table['<'] = TokenKind.LessThanSign;
        table['='] = TokenKind.Equals;
        table['>'] = TokenKind.GreaterThanSign;
        table['?'] = TokenKind.QuestionMark;
        table['@'] = TokenKind.AtSymbol;
        table['['] = TokenKind.LeftBracket;
        table['\\'] = TokenKind.BackwardSlash;
        table[']'] = TokenKind.RightBracket;
        table['^'] = TokenKind.Caret;
        table['`'] = TokenKind.Backtick;
        table['{'] = TokenKind.LeftBrace;
        table['}'] = TokenKind.RightBrace;
        table['~'] = TokenKind.Tilde;
        table['$'] = TokenKind.Dollar;
        return table;
    }
}
