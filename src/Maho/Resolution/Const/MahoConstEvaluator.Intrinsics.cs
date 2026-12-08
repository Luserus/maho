using System;
using System.Collections.Generic;
using System.Numerics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Const;

internal sealed partial class MahoConstEvaluator
{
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

    internal bool TryInvokeRuntimeConstFunc(
        string signature,
        ConstCell? receiverCell,
        List<ConstVal> args,
        SyntaxNode callSite,
        out ConstVal result)
    {
        if (BuiltinConstIntrinsics.TryGetRuntimeConstHook(signature, out var handler) && handler is not null)
        {
            result = handler(this, receiverCell, args, callSite);
            return result.Kind != ConstValKind.None;
        }

        result = ConstVal.NoneVal;
        return false;
    }

    internal SourceText GetEffectiveSource(SyntaxNode node) =>
        node.GetSource() ?? currentSource ?? new SourceText(string.Empty);

    internal ConstVal CreateCallSiteSpanValue(SyntaxNode callSite) =>
        ConstVal.MacroSpan(new ConstSpanValue(
            activeOrigin?.InvocationSpan ?? callSite.GetSpan() ?? default,
            activeOrigin?.InvocationSource ?? currentSource,
            SyntaxContextId.Root));

    internal ConstVal CreateDefSiteSpanValue(SyntaxNode callSite) =>
        ConstVal.MacroSpan(new ConstSpanValue(
            activeOrigin?.DefinitionSpan ?? callSite.GetSpan() ?? default,
            activeOrigin?.DefinitionSource ?? currentSource,
            context.SyntaxContexts.AllocateExpansionId() is int eid && eid != 0
                ? context.SyntaxContexts.PushExpansion(SyntaxContextId.Root, eid, (SyntaxNode?)null, isOpaque: true)
                : SyntaxContextId.Root));

    internal void EmitMacroDiagnostic(ConstDiagBuilderValue diag)
    {
        if (diag.IsWarning)
            diagnostics.ReportMacroCompileWarning(diag.Span.Span, diag.Message, diag.Span.Source ?? currentSource);
        else
            diagnostics.ReportMacroCompileError(diag.Span.Span, diag.Message, diag.Span.Source ?? currentSource);
    }

    internal void RegisterTokenSyntaxContext(Token token, SyntaxContextId syntaxContext) =>
        context.RegisterSyntaxContext(token, syntaxContext);

    internal bool CheckInt32ConstRange(BigInteger value, SyntaxNode site) =>
        CheckFixedWidthIntRange(
            value,
            context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Int32, out var ih) ? TypeRef.Resolved(ih) : null,
            site.GetSpan() ?? default,
            site.GetSource());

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

