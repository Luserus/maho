using System;
using System.Collections.Generic;
using System.Numerics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Const;

internal sealed partial class MahoConstEvaluator
{
    /// <summary> Evaluates a compile-time property getter on a receiver cell, handling intrinsic length properties and user getters. </summary>
    private ConstVal EvalPropertyGet(PropertySymbol prop, ConstCell receiverCell, SyntaxNode site)
    {
        string? sig = prop.IntrinsicSignature;
        if (sig is null)
        {
            var getAcc = prop.Syntax?.Body.Accessors;
            if (getAcc is not null)
            {
                foreach (var acc in getAcc)
                {
                    if (acc.Kind == PropertyAccessorKind.Get && acc.Body is { } gb && gb is not FunctionEmptyBody)
                        return EvaluateBody(gb, new EvalEnv(null, receiverCell));
                }
            }
            return ConstVal.NoneVal;
        }

        var recv = receiverCell.Value.Deref();
        return sig switch
        {
            "Str.Length" when recv.Kind == ConstValKind.Str => ConstVal.Int(recv.StrVal.Length),
            "Slice.Length" when recv.Kind is ConstValKind.Array or ConstValKind.Tuple => ConstVal.Int(recv.Elements?.Count ?? 0),
            "Array.Length" when recv.Kind is ConstValKind.Array or ConstValKind.Tuple => ConstVal.Int(recv.Elements?.Count ?? 0),
            _ => ConstVal.NoneVal
        };
    }

    /// <summary> Returns the source buffer associated with <paramref name="node"/>, falling back to the active source. </summary>
    internal SourceText GetEffectiveSource(SyntaxNode node) =>
        node.GetSource() ?? currentSource ?? new SourceText(string.Empty);

    /// <summary> Creates a <c>MacroSpan</c> value pointing to the macro call site with root hygiene context. </summary>
    internal ConstVal CreateCallSiteSpanValue(SyntaxNode callSite) =>
        ConstVal.MacroSpan(new ConstSpanValue(
            activeOrigin?.InvocationSpan ?? callSite.GetSpan() ?? default,
            activeOrigin?.InvocationSource ?? currentSource,
            SyntaxContextId.Root));

    /// <summary> Creates a <c>MacroSpan</c> value pointing to the macro definition site with a fresh opaque hygiene context. </summary>
    internal ConstVal CreateDefSiteSpanValue(SyntaxNode callSite) =>
        ConstVal.MacroSpan(new ConstSpanValue(
            activeOrigin?.DefinitionSpan ?? callSite.GetSpan() ?? default,
            activeOrigin?.DefinitionSource ?? currentSource,
            context.SyntaxContexts.AllocateExpansionId() is int eid && eid != 0
                ? context.SyntaxContexts.PushExpansion(SyntaxContextId.Root, eid, (SyntaxNode?)null, isOpaque: true)
                : SyntaxContextId.Root));

    /// <summary> Emits a compile-time error or warning diagnostic constructed by a procedural macro. </summary>
    internal void EmitMacroDiagnostic(ConstDiagBuilderValue diag)
    {
        if (diag.IsWarning)
            diagnostics.ReportMacroCompileWarning(diag.Span.Span, diag.Message, diag.Span.Source ?? currentSource);
        else
            diagnostics.ReportMacroCompileError(diag.Span.Span, diag.Message, diag.Span.Source ?? currentSource);
    }

    /// <summary> Associates a synthesized token with the specified macro hygiene syntax context. </summary>
    internal void RegisterTokenSyntaxContext(Token token, SyntaxContextId syntaxContext) =>
        context.RegisterSyntaxContext(token, syntaxContext);

    /// <summary>
    /// Groups a flat token sequence into balanced <see cref="ConstTokenTreeValue"/> nodes for parentheses, brackets, and braces.
    /// </summary>
    /// <param name="tokens">Flat list of tokens to structure into token trees.</param>
    /// <returns>The top-level list of single-token leaves and delimiter-grouped token trees.</returns>
    internal static List<ConstTokenTreeValue> BuildTokenTrees(IReadOnlyList<Token> tokens)
    {
        var trees = new List<ConstTokenTreeValue>();
        int i = 0;
        while (i < tokens.Count)
        {
            var tok = tokens[i];
            if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
            {
                TokenKind closeKind = tok.Kind switch
                {
                    TokenKind.LeftParen => TokenKind.RightParen,
                    TokenKind.LeftBracket => TokenKind.RightBracket,
                    _ => TokenKind.RightBrace
                };
                int depth = 1;
                var inner = new List<Token>();
                i++;
                while (i < tokens.Count && depth > 0)
                {
                    if (tokens[i].Kind == tok.Kind) depth++;
                    else if (tokens[i].Kind == closeKind)
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    inner.Add(tokens[i]);
                    i++;
                }
                trees.Add(new ConstTokenTreeValue(null, tok.Kind, inner));
                continue;
            }

            trees.Add(new ConstTokenTreeValue(tok));
            i++;
        }
        return trees;
    }

    /// <summary> Renders a list of tokens back into source text, preserving spacing where trivia was present. </summary>
    internal static string RenderTokenList(IReadOnlyList<Token>? tokens)
    {
        if (tokens is null || tokens.Count == 0)
            return string.Empty;

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < tokens.Count; i++)
        {
            if (i > 0 && (tokens[i - 1].TrailingTrivia.Length > 0 || tokens[i].LeadingTrivia.Length > 0))
                sb.Append(' ');
            sb.Append(tokens[i].Value);
        }
        return sb.ToString();
    }
}

