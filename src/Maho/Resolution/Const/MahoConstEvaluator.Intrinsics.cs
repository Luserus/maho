using System;
using System.Collections.Generic;
using System.Numerics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Const;

internal sealed partial class MahoConstEvaluator
{
    /// <summary> Evaluates a compile-time property getter on a receiver cell, handling bound const property hooks, intrinsic length properties, and user getters. </summary>
    private ConstVal EvalPropertyGet(PropertySymbol prop, ConstCell receiverCell, SyntaxNode site)
    {
        var propHandle = ResolutionContext.FindHandleInScope(prop);
        if (propHandle != default &&
            context.DiscoveredOperators.TryGetBoundConstContract(propHandle, out var boundContract))
        {
            return boundContract.Handler(this, receiverCell, [], site);
        }

        if (propHandle != default &&
            context.DiscoveredOperators.TryGetIntrinsicPropertyKind(propHandle, out var propKind))
        {
            var recv = receiverCell.Value.Deref();
            return propKind switch
            {
                IntrinsicPropertyKind.StrLength when recv.Kind == ConstValKind.Str => ConstVal.Int(recv.StrVal.Length),
                IntrinsicPropertyKind.SliceLength when recv.Kind is ConstValKind.Array or ConstValKind.Tuple => ConstVal.Int(recv.Elements?.Count ?? 0),
                IntrinsicPropertyKind.ArrayLength when recv.Kind is ConstValKind.Array or ConstValKind.Tuple => ConstVal.Int(recv.Elements?.Count ?? 0),
                _ => ConstVal.NoneVal
            };
        }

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

    /// <summary> Creates a <c>MacroSpan</c> value pointing to the macro call site with definition-site opaque hygiene context. </summary>
    internal ConstVal CreateMixedSiteSpanValue(SyntaxNode callSite)
    {
        var defContext = context.SyntaxContexts.AllocateExpansionId() is int eid && eid != 0
            ? context.SyntaxContexts.PushExpansion(SyntaxContextId.Root, eid, (SyntaxNode?)null, isOpaque: true)
            : SyntaxContextId.Root;
        return ConstVal.MacroSpan(new ConstSpanValue(
            activeOrigin?.InvocationSpan ?? callSite.GetSpan() ?? default,
            activeOrigin?.InvocationSource ?? currentSource,
            defContext));
    }

    /// <summary> Reports an aborted const evaluation error at <paramref name="site"/> from a built-in const hook. </summary>
    internal void ReportHookError(SyntaxNode site, string message)
    {
        aborted = true;
        diagnostics.ReportInvalidConstExpression(
            site.GetSpan() ?? default,
            message,
            site.GetSource() ?? currentSource);
    }

    /// <summary> Emits a compile-time error, warning, or info diagnostic constructed by a procedural macro or const hook. </summary>
    internal void EmitMacroDiagnostic(ConstDiagBuilderValue diag)
    {
        var primarySource = diag.Span.Source ?? currentSource;
        var builder = diag.Kind switch
        {
            Maho.Diagnostics.DiagnosticKind.Warning => diagnostics.BuildWarning(diag.Code, diag.Message, diag.Span.Span, primarySource),
            Maho.Diagnostics.DiagnosticKind.Info => diagnostics.BuildInfo(diag.Code, diag.Message, diag.Span.Span, primarySource),
            _ => diagnostics.BuildError(diag.Code, diag.Message, diag.Span.Span, primarySource)
        };

        if (activeOrigin is not null)
            builder.WithExpansionOrigin(activeOrigin);

        if (diag.Labels.Count == 0)
        {
            builder.WithPrimaryLabel(diag.Span.Span, diag.Message, primarySource);
        }
        else
        {
            foreach (var (lblSpan, lblMsg, style) in diag.Labels)
                builder.WithLabel(new Maho.Diagnostics.DiagnosticLabel(lblSpan.Span, lblMsg, style, lblSpan.Source ?? primarySource));
        }

        foreach (var (noteMsg, noteSpan) in diag.Notes)
            builder.WithNote(noteMsg, noteSpan?.Source ?? primarySource, noteSpan?.Span);

        foreach (var (helpMsg, helpSpan) in diag.Helps)
            builder.WithHelp(helpMsg, helpSpan?.Source ?? primarySource, helpSpan?.Span);

        foreach (var (desc, sugSpan, replacement, app) in diag.Suggestions)
            builder.WithSuggestion(desc, sugSpan.Span, replacement, sugSpan.Source ?? primarySource, app);

        builder.Report();
    }

    /// <summary> Returns the resolved macro hygiene context associated with <paramref name="token"/>. </summary>
    internal SyntaxContextId GetTokenSyntaxContext(Token token) =>
        context.GetSyntaxContext(token);

    /// <summary> Associates a synthesized token with the specified macro hygiene syntax context. </summary>
    internal void RegisterTokenSyntaxContext(Token token, SyntaxContextId syntaxContext) =>
        context.RegisterSyntaxContext(token, syntaxContext);

    /// <summary>
    /// Groups a flat token sequence into balanced <see cref="ConstTokenTreeValue"/> nodes for parentheses, brackets, and braces.
    /// </summary>
    /// <param name="tokens">Flat token stream to structure into token trees.</param>
    /// <returns>The top-level list of single-token leaves and delimiter-grouped token trees.</returns>
    internal static List<ConstTokenTreeValue> BuildTokenTrees(TokenStream tokens)
    {
        var trees = new List<ConstTokenTreeValue>();
        int i = 0;
        while (i < tokens.Count)
        {
            var tok = tokens[i];
            if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
            {
                if (tokens.TryFindMatchingDelimiter(i, out int closeIndex))
                {
                    trees.Add(new ConstTokenTreeValue(null, tok.Kind, tokens.Slice(i + 1, closeIndex - i - 1)));
                    i = closeIndex + 1;
                }
                else
                {
                    trees.Add(new ConstTokenTreeValue(null, tok.Kind, tokens.Slice(i + 1)));
                    i = tokens.Count;
                }
                continue;
            }

            trees.Add(new ConstTokenTreeValue(tok));
            i++;
        }
        return trees;
    }

    /// <summary> Evaluates safe <c>const Std.Memory.Transmute&lt;TSrc, TDst&gt;</c> for equal-width integer/float scalar pairs. </summary>
    private ConstVal EvalTransmute(List<ConstVal> args, SyntaxNode callSite)
    {
        if (args.Count != 1 || callSite is not CallExpression call)
            return ConstVal.NoneVal;

        var (srcType, dstType) = KnownIntrinsics.ResolveTransmuteCallTypes(call, activeContext);
        if (!KnownIntrinsics.IsValidTransmutePair(
                srcType,
                dstType,
                activeContext,
                out int bits,
                out bool srcIsFloat,
                out _,
                out bool dstIsFloat,
                out bool dstIsSigned))
        {
            return ConstVal.NoneVal;
        }

        var val = args[0].Deref();
        if (bits == 128 && (srcIsFloat || dstIsFloat))
        {
            if (srcIsFloat && val.Kind != ConstValKind.Float128)
                return ConstVal.NoneVal;
            if (!srcIsFloat && val.Kind != ConstValKind.Int)
                return ConstVal.NoneVal;
            UInt128 raw = srcIsFloat
                ? val.FloatBits128
                : unchecked((UInt128)val.IntVal);
            return dstIsFloat
                ? ConstVal.Float128Bits(raw)
                : ConstVal.Int(dstIsSigned ? (BigInteger)(Int128)raw : (BigInteger)raw);
        }

        if (srcIsFloat && val.Kind != ConstValKind.Float)
            return ConstVal.NoneVal;
        if (!srcIsFloat && val.Kind != ConstValKind.Int)
            return ConstVal.NoneVal;

        switch (bits)
        {
            case 8:
            {
                byte raw = unchecked((byte)(val.IntVal & 0xFF));
                return ConstVal.Int(dstIsSigned ? (sbyte)raw : raw);
            }
            case 16:
            {
                ushort raw = srcIsFloat
                    ? BitConverter.HalfToUInt16Bits((Half)val.FloatVal)
                    : unchecked((ushort)(val.IntVal & 0xFFFF));
                return dstIsFloat
                    ? ConstVal.Float((double)BitConverter.UInt16BitsToHalf(raw))
                    : ConstVal.Int(dstIsSigned ? (short)raw : raw);
            }
            case 32:
            {
                uint raw = srcIsFloat
                    ? BitConverter.SingleToUInt32Bits((float)val.FloatVal)
                    : unchecked((uint)(val.IntVal & 0xFFFFFFFF));
                return dstIsFloat
                    ? ConstVal.Float(BitConverter.UInt32BitsToSingle(raw))
                    : ConstVal.Int(dstIsSigned ? (int)raw : raw);
            }
            case 64:
            {
                ulong raw = srcIsFloat
                    ? BitConverter.DoubleToUInt64Bits(val.FloatVal)
                    : unchecked((ulong)(val.IntVal & ulong.MaxValue));
                return dstIsFloat
                    ? ConstVal.Float(BitConverter.UInt64BitsToDouble(raw))
                    : ConstVal.Int(dstIsSigned ? (long)raw : raw);
            }
            case 128:
            {
                BigInteger mask = (BigInteger.One << 128) - BigInteger.One;
                BigInteger raw = val.IntVal & mask;
                if (dstIsSigned && (raw >> 127) != 0)
                    raw -= BigInteger.One << 128;
                return ConstVal.Int(raw);
            }
            default:
                return ConstVal.NoneVal;
        }
    }

    /// <summary> Renders a token stream back into source text, preserving spacing where trivia was present. </summary>
    internal static string RenderTokenList(TokenStream tokens) =>
        tokens.ToSourceString();
}

