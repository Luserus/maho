using System;
using System.Collections.Generic;
using System.Numerics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Const;

/// <summary>
/// Typed C# callback invoked directly by <see cref="MahoConstEvaluator"/> when executing
/// a compiler-backed <c>[IntrinsicConstFunc]</c> or built-in <c>[IntrinsicFunction]</c> hook.
/// </summary>
internal delegate ConstVal ConstIntrinsicDelegate(
    MahoConstEvaluator evaluator,
    ConstCell? receiverCell,
    IReadOnlyList<ConstVal> args,
    SyntaxNode callSite);

/// <summary>
/// Signature contract and direct handler binding registered once for a built-in compile-time intrinsic.
/// </summary>
internal sealed record ConstIntrinsicContract(
    string Signature,
    bool ExpectsReceiver,
    int MinArgs,
    int MaxArgs,
    ConstIntrinsicDelegate Handler);

/// <summary>
/// Central registry of compiler-backed compile-time intrinsic handlers (<c>[IntrinsicConstFunc]</c>)
/// and constant-evaluatable runtime primitive intrinsics (<c>[IntrinsicFunction]</c>).
/// Zero reflection: contracts are bound to <see cref="SymbolHandle"/> during intrinsic discovery.
/// </summary>
internal static class BuiltinConstIntrinsics
{
    public static readonly IReadOnlyDictionary<string, ConstIntrinsicContract> ConstHooks =
        new Dictionary<string, ConstIntrinsicContract>(StringComparer.Ordinal)
        {
            ["TokenStream.Empty()"] = new(
                "TokenStream.Empty()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.TokenStream([])),

            ["TokenStream.Push(TokenTree)"] = new(
                "TokenStream.Push(TokenTree)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                PushToTokenStream),

            ["TokenStream.PushStream(TokenStream)"] = new(
                "TokenStream.PushStream(TokenStream)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                PushToTokenStream),

            ["TokenStream.Trees()"] = new(
                "TokenStream.Trees()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenStream || recv.Tokens is null)
                        return ConstVal.NoneVal;

                    var trees = MahoConstEvaluator.BuildTokenTrees(recv.Tokens);
                    var cells = new List<ConstCell>(trees.Count);
                    foreach (var t in trees)
                        cells.Add(new ConstCell(ConstVal.TokenTree(t)));
                    return ConstVal.Array(cells, KnownIntrinsics.ConstTokenTree);
                }),

            ["TokenStream.Len()"] = new(
                "TokenStream.Len()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenStream
                        ? ConstVal.Int(recv.Tokens?.Count ?? 0)
                        : ConstVal.NoneVal;
                }),

            ["TokenStream.ToString()"] = new(
                "TokenStream.ToString()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenStream
                        ? ConstVal.Str(MahoConstEvaluator.RenderTokenList(recv.Tokens))
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.IsIdent()"] = new(
                "TokenTree.IsIdent()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenTree && recv.Tree is not null
                        ? ConstVal.Bool(recv.Tree.SingleToken?.Kind is TokenKind.Identifier)
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.IsLiteral()"] = new(
                "TokenTree.IsLiteral()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenTree || recv.Tree is null)
                        return ConstVal.NoneVal;
                    var k = recv.Tree.SingleToken?.Kind;
                    return ConstVal.Bool(k is TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
                        or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar);
                }),

            ["TokenTree.ToString()"] = new(
                "TokenTree.ToString()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenTree && recv.Tree is not null
                        ? ConstVal.Str(recv.Tree.SingleToken?.Value ?? MahoConstEvaluator.RenderTokenList(recv.Tree.GroupTokens))
                        : ConstVal.NoneVal;
                }),

            ["MacroSpan.CallSite()"] = new(
                "MacroSpan.CallSite()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, _, _, callSite) => eval.CreateCallSiteSpanValue(callSite)),

            ["MacroSpan.DefSite()"] = new(
                "MacroSpan.DefSite()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, _, _, callSite) => eval.CreateDefSiteSpanValue(callSite)),

            ["MacroSpan.MixedSite()"] = new(
                "MacroSpan.MixedSite()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, _, _, callSite) => eval.CreateCallSiteSpanValue(callSite)),

            ["MacroSpan.Error(Str&)"] = new(
                "MacroSpan.Error(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, isWarning: false)),

            ["MacroSpan.Warning(Str&)"] = new(
                "MacroSpan.Warning(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, isWarning: true)),

            ["DiagnosticBuilder.Emit()"] = new(
                "DiagnosticBuilder.Emit()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.DiagnosticBuilder || recv.DiagVal is not { } diag)
                        return ConstVal.NoneVal;
                    eval.EmitMacroDiagnostic(diag);
                    return ConstVal.UnitVal;
                }),

            ["MacroIdent.New(Str&, MacroSpan)"] = new(
                "MacroIdent.New(Str&, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 1,
                MaxArgs: 2,
                static (eval, _, args, _) =>
                {
                    if (args.Count < 1 || args[0].Deref().Kind != ConstValKind.Str)
                        return ConstVal.NoneVal;

                    string name = args[0].Deref().StrVal;
                    var spanVal = args.Count >= 2 && args[1].Deref().Kind == ConstValKind.MacroSpan && args[1].Deref().SpanVal is { } sv
                        ? sv
                        : new ConstSpanValue(default, null, SyntaxContextId.Root);
                    var tok = new Token(new SourceText(name), new TextSpan(0, name.Length), TokenKind.Identifier, [], []);
                    if (!spanVal.Context.IsRoot)
                        eval.RegisterTokenSyntaxContext(tok, spanVal.Context);
                    return ConstVal.MacroIdent(tok);
                }),

            ["MacroIdent.ToString()"] = new(
                "MacroIdent.ToString()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroIdent && recv.IdentToken is { } tok
                        ? ConstVal.Str(tok.Value)
                        : ConstVal.NoneVal;
                }),
        };

    public static readonly IReadOnlyDictionary<string, ConstIntrinsicDelegate> RuntimeConstHooks =
        new Dictionary<string, ConstIntrinsicDelegate>(StringComparer.Ordinal)
        {
            ["Int32.Add(Int32, Int32)"] = static (eval, recvCell, args, site) => EvalInt32Binary(eval, recvCell, args, site, static (a, b) => a + b),
            ["Int32.Subtract(Int32, Int32)"] = static (eval, recvCell, args, site) => EvalInt32Binary(eval, recvCell, args, site, static (a, b) => a - b),
            ["Int32.Multiply(Int32, Int32)"] = static (eval, recvCell, args, site) => EvalInt32Binary(eval, recvCell, args, site, static (a, b) => a * b),
            ["Int32.UnaryNegation(Int32)"] = static (eval, recvCell, args, site) =>
            {
                var recv = recvCell?.Value.Deref() ?? ConstVal.NoneVal;
                if (recv.Kind != ConstValKind.Int || args.Count != 0)
                    return ConstVal.NoneVal;
                var neg = -recv.IntVal;
                return eval.CheckInt32ConstRange(neg, site) ? ConstVal.Int(neg) : ConstVal.NoneVal;
            },
            ["Str.Concat(Str, Str)"] = static (_, recvCell, args, _) =>
            {
                var recv = recvCell?.Value.Deref() ?? ConstVal.NoneVal;
                return recv.Kind == ConstValKind.Str && args.Count == 1 && args[0].Deref().Kind == ConstValKind.Str
                    ? ConstVal.Str(recv.StrVal + args[0].Deref().StrVal)
                    : ConstVal.NoneVal;
            },
            ["Str.Equals(Str, Str)"] = static (_, recvCell, args, _) =>
            {
                var recv = recvCell?.Value.Deref() ?? ConstVal.NoneVal;
                return recv.Kind == ConstValKind.Str && args.Count == 1 && args[0].Deref().Kind == ConstValKind.Str
                    ? ConstVal.Bool(string.Equals(recv.StrVal, args[0].Deref().StrVal, StringComparison.Ordinal))
                    : ConstVal.NoneVal;
            },
        };

    public static bool TryGetConstHook(string signature, out ConstIntrinsicContract? contract) =>
        ConstHooks.TryGetValue(signature, out contract);

    public static bool TryGetRuntimeConstHook(string signature, out ConstIntrinsicDelegate? handler) =>
        RuntimeConstHooks.TryGetValue(signature, out handler);

    private static ConstVal PushToTokenStream(
        MahoConstEvaluator eval,
        ConstCell? receiverCell,
        IReadOnlyList<ConstVal> args,
        SyntaxNode callSite)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.TokenStream || recv.Tokens is null || args.Count != 1)
            return ConstVal.NoneVal;

        var arg = args[0].Deref();
        if (arg.Kind == ConstValKind.TokenTree && arg.Tree is not null)
            recv.Tokens.AddRange(arg.Tree.FlattenTokens(eval.GetEffectiveSource(callSite)));
        else if (arg.Kind == ConstValKind.TokenStream && arg.Tokens is not null)
            recv.Tokens.AddRange(arg.Tokens);
        else if (arg.Kind == ConstValKind.MacroIdent && arg.IdentToken is not null)
            recv.Tokens.Add(arg.IdentToken);
        else
            return ConstVal.NoneVal;

        return ConstVal.UnitVal;
    }

    private static ConstVal CreateDiagnosticBuilder(ConstCell? receiverCell, IReadOnlyList<ConstVal> args, bool isWarning)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } span || args.Count != 1)
            return ConstVal.NoneVal;
        var msg = args[0].Deref();
        return msg.Kind == ConstValKind.Str
            ? ConstVal.DiagnosticBuilder(new ConstDiagBuilderValue(msg.StrVal, isWarning, span))
            : ConstVal.NoneVal;
    }

    private static ConstVal EvalInt32Binary(
        MahoConstEvaluator eval,
        ConstCell? recvCell,
        IReadOnlyList<ConstVal> args,
        SyntaxNode site,
        Func<BigInteger, BigInteger, BigInteger> op)
    {
        var recv = recvCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.Int || args.Count != 1)
            return ConstVal.NoneVal;
        var rhs = args[0].Deref();
        if (rhs.Kind != ConstValKind.Int)
            return ConstVal.NoneVal;
        var res = op(recv.IntVal, rhs.IntVal);
        return eval.CheckInt32ConstRange(res, site) ? ConstVal.Int(res) : ConstVal.NoneVal;
    }
}

