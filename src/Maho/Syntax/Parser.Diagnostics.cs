using System;
using Maho.Diagnostics;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Parsing diagnostics and recovery helpers. </summary>
internal sealed partial class Parser
{
    /// <summary> Treats closing delimiters as a distinct recovery class so missing-token spans stay sensible. </summary>
    private static bool IsClosingToken(TokenKind kind) =>
        kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace or TokenKind.GreaterThanSign;

    /// <summary> Converts the current token into a deferred diagnostic display value. </summary>
    private DiagnosticText GetTokenDisplay(Token token)
    {
        if (token.Kind is TokenKind.EndToken)
            return DiagnosticText.EndOfFile;
        if (token.Kind is TokenKind.MissingToken)
            return DiagnosticText.MissingToken;

        var tokenSource = token.Source ?? text;

        if (current < tokenLength && token == CurrentToken)
        {
            var (_, combinedLength) = GetCombinedOperatorData();
            if (combinedLength > 1)
            {
                var lastToken = Peek(combinedLength - 1);
                if ((lastToken.Source ?? text) == tokenSource)
                    return DiagnosticText.SourceSpan(tokenSource, new TextSpan(token.Span.Start, lastToken.Span.End - token.Span.Start));
            }
        }

        return DiagnosticText.SourceSpan(tokenSource, token.Span);
    }

    /// <summary> Synthesizes a zero-width missing token at the current cursor position. </summary>
    private Token CreateMissingToken() => CreateMissingTokenAt(CurrentToken.Span.Start);

    /// <summary> Creates a synthetic missing token at a chosen source position. </summary>
    private Token CreateMissingTokenAt(int position, SourceText? source = null) => new(source ?? text, new TextSpan(position, 0), TokenKind.MissingToken, [], []);

    /// <summary> Picks the span to attach to a missing-token diagnostic. </summary>
    private TextSpan GetMissingTokenDiagnosticSpan(MissingTokenAnchor anchor) =>
        anchor switch
        {
            MissingTokenAnchor.BeforeCurrent => CurrentToken.Span,
            MissingTokenAnchor.AfterPrevious => new TextSpan(PreviousToken.Span.End, 0),
            _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, "unhandled missing token anchor.")
        };

    /// <summary> Computes where a synthetic missing token should be inserted. </summary>
    private int GetMissingTokenPosition(MissingTokenAnchor anchor) =>
        anchor switch
        {
            MissingTokenAnchor.BeforeCurrent => CurrentToken.Span.Start,
            MissingTokenAnchor.AfterPrevious => PreviousToken.Span.End,
            _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, "unhandled missing token anchor.")
        };

    /// <summary> Chooses the cleaner anchor for a missing token or delimiter based on token layout. </summary>
    private MissingTokenAnchor GetEffectiveAnchor(MissingTokenAnchor anchor, bool isClosingToken = false)
    {
        if (current <= 0 || CurrentToken.Kind is TokenKind.EndToken)
            return anchor;

        if (!isClosingToken && anchor is MissingTokenAnchor.BeforeCurrent)
            return MissingTokenAnchor.BeforeCurrent;

        var currentSource = CurrentToken.Source ?? text;
        var previousSource = PreviousToken.Source ?? text;
        if (currentSource != previousSource)
            return anchor;

        int currentLine = currentSource.GetLineIndex(CurrentToken.Span.Start);
        int previousLine = previousSource.GetLineIndex(PreviousToken.Span.End);

        return currentLine > previousLine
            ? MissingTokenAnchor.AfterPrevious
            : MissingTokenAnchor.BeforeCurrent;
    }

    /// <summary> Recovers by consuming one token when the stream is not already at a recovery boundary. </summary>
    private Token RecoverWithMissingToken()
    {
        if (!IsRecoveryBoundary(CurrentToken.Kind))
            Consume();

        return CreateMissingToken();
    }

    /// <summary>
    /// Resolves the source text owning <paramref name="diagnosticSpan"/> and an optional unexpected-token span on a later line.
    /// </summary>
    private (SourceText DiagSource, TextSpan? UnexpectedSpan) ResolveDiagnosticSourceAndUnexpectedSpan(TextSpan diagnosticSpan)
    {
        var currentSource = CurrentToken.Source ?? text;
        var previousSource = PreviousToken.Source ?? text;
        var diagSource = currentSource == previousSource || diagnosticSpan.Equals(CurrentToken.Span)
            ? currentSource
            : previousSource;

        TextSpan? unexpectedSpan = null;
        if (CurrentToken.Kind is not TokenKind.EndToken &&
            CurrentToken.Span.Length > 0 &&
            currentSource == diagSource &&
            (uint)CurrentToken.Span.Start <= (uint)diagSource.Length &&
            (uint)diagnosticSpan.Start <= (uint)diagSource.Length &&
            diagSource.GetLineIndex(CurrentToken.Span.Start) != diagSource.GetLineIndex(diagnosticSpan.Start))
        {
            unexpectedSpan = CurrentToken.Span;
        }

        return (diagSource, unexpectedSpan);
    }

    /// <summary> Expects one token kind and reports a targeted diagnostic when recovery is needed. </summary>
    private Token ExpectToken(TokenKind expectedKind, string expectedText, string? context = null, MissingTokenAnchor anchor = MissingTokenAnchor.BeforeCurrent)
    {
        if (CurrentToken.Kind == expectedKind)
            return Consume();

        MissingTokenAnchor effectiveAnchor = GetEffectiveAnchor(anchor, IsClosingToken(expectedKind));
        TextSpan diagnosticSpan = GetMissingTokenDiagnosticSpan(effectiveAnchor);
        int missingTokenPosition = GetMissingTokenPosition(effectiveAnchor);
        var (diagSource, unexpectedSpan) = ResolveDiagnosticSourceAndUnexpectedSpan(diagnosticSpan);

        diagnostics.ReportExpectedToken(diagnosticSpan, expectedText, GetTokenDisplay(CurrentToken), context, source: diagSource, unexpectedSpan: unexpectedSpan);

        return CreateMissingTokenAt(missingTokenPosition, diagSource);
    }

    /// <summary> Expects an identifier token and recovers with a synthetic placeholder if needed. </summary>
    private Token ExpectIdentifierToken(string? context = null, bool validateDeclarationName = false)
    {
        if (CurrentToken.Kind is TokenKind.Identifier &&
            (!validateDeclarationName || CanBeDeclaredIdentifier(CurrentToken.MatchingKind)))
            return Consume();

        diagnostics.ReportExpectedIdentifier(CurrentToken.Span, GetTokenDisplay(CurrentToken), context, CurrentToken.Source);
        return RecoverWithMissingToken();
    }

    /// <summary> Constructs a missing expression node and reports the appropriate diagnostic. </summary>
    private Expression CreateMissingExpression(string? context = null, MissingTokenAnchor anchor = MissingTokenAnchor.BeforeCurrent)
    {
        MissingTokenAnchor effectiveAnchor = GetEffectiveAnchor(anchor);
        TextSpan diagnosticSpan = GetMissingTokenDiagnosticSpan(effectiveAnchor);
        var (diagSource, unexpectedSpan) = ResolveDiagnosticSourceAndUnexpectedSpan(diagnosticSpan);

        diagnostics.ReportExpectedExpression(diagnosticSpan, GetTokenDisplay(CurrentToken), context, source: diagSource, unexpectedSpan: unexpectedSpan);

        if (effectiveAnchor is MissingTokenAnchor.BeforeCurrent)
            return new LiteralExpression(RecoverWithMissingToken());

        return new LiteralExpression(CreateMissingTokenAt(GetMissingTokenPosition(effectiveAnchor), diagSource));
    }

    /// <summary> Parses an expression or synthesizes a missing one when parsing cannot continue. </summary>
    private Expression ParseExpectedExpression(string? context = null, MissingTokenAnchor anchor = MissingTokenAnchor.BeforeCurrent, int minBindingPower = 0, bool stopAfterBlock = false) =>
        CanStartExpression() ? ParseExpression(minBindingPower, stopAfterBlock) : CreateMissingExpression(context, anchor);

    /// <summary> Returns a diagnostic context phrase for an object creation keyword. </summary>
    private static string GetObjectCreationContext(MatchingKeywordKind keywordKind) => keywordKind switch
    {
        MatchingKeywordKind.New => "after 'new'",
        _ => "after the object creation keyword"
    };
}