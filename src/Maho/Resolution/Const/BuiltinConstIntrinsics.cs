using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Maho.Diagnostics;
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
                static (_, _, _, _) => ConstVal.TokenStream(TokenStream.Empty)),

            ["TokenStream.Constructor()"] = new(
                "TokenStream.Constructor()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.TokenStream(TokenStream.Empty)),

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

            ["TokenStream.Add(TokenStream)"] = new(
                "TokenStream.Add(TokenStream)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var rhs = args[0].Deref();
                    return recv.Kind == ConstValKind.TokenStream && rhs.Kind == ConstValKind.TokenStream
                        ? ConstVal.TokenStream(recv.Tokens.Concat(rhs.Tokens))
                        : ConstVal.NoneVal;
                }),

            ["TokenStream.Get(Int32)"] = new(
                "TokenStream.Get(Int32)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (eval, receiverCell, args, site) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var idxVal = args[0].Deref();
                    if (recv.Kind != ConstValKind.TokenStream || idxVal.Kind != ConstValKind.Int)
                        return ConstVal.NoneVal;
                    var trees = MahoConstEvaluator.BuildTokenTrees(recv.Tokens);
                    int idx = (int)idxVal.IntVal;
                    if (idx < 0 || idx >= trees.Count)
                    {
                        eval.ReportHookError(site, $"TokenStream index {idx} out of bounds (length {trees.Count})");
                        return ConstVal.NoneVal;
                    }
                    return ConstVal.TokenTree(trees[idx]);
                }),

            ["TokenStream.Slice(Int32, Int32)"] = new(
                "TokenStream.Slice(Int32, Int32)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (eval, receiverCell, args, site) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var startVal = args[0].Deref();
                    var lenVal = args[1].Deref();
                    if (recv.Kind != ConstValKind.TokenStream || startVal.Kind != ConstValKind.Int || lenVal.Kind != ConstValKind.Int)
                        return ConstVal.NoneVal;
                    int start = (int)startVal.IntVal;
                    int len = (int)lenVal.IntVal;
                    if (start < 0 || len < 0 || start + len > recv.Tokens.Count)
                    {
                        eval.ReportHookError(site, $"TokenStream slice [{start}..{start + len}] out of bounds (length {recv.Tokens.Count})");
                        return ConstVal.NoneVal;
                    }
                    return ConstVal.TokenStream(recv.Tokens.Slice(start, len));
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
                        ? ConstVal.Str(recv.Tokens.ToSourceString())
                        : ConstVal.NoneVal;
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
                        ? ConstVal.Str(recv.Tree.SingleToken?.Value ?? (recv.Tree.GroupTokens?.ToSourceString() ?? string.Empty))
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.Ident(MacroIdent)"] = new(
                "TokenTree.Ident(MacroIdent)",
                ExpectsReceiver: false,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, _, args, _) =>
                {
                    var arg = args[0].Deref();
                    return arg.Kind == ConstValKind.MacroIdent && arg.IdentToken is { } tok
                        ? ConstVal.TokenTree(new ConstTokenTreeValue(tok))
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.Punct(Char, MacroSpan)"] = new(
                "TokenTree.Punct(Char, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 1,
                MaxArgs: 2,
                static (eval, _, args, _) =>
                {
                    var chVal = args[0].Deref();
                    if (chVal.Kind != ConstValKind.Char || !TryMapPunctChar((char)chVal.CharVal, out var kind))
                        return ConstVal.NoneVal;
                    var spanVal = args.Count >= 2 && args[1].Deref().Kind == ConstValKind.MacroSpan && args[1].Deref().SpanVal is { } sv
                        ? sv
                        : new ConstSpanValue(default, null, SyntaxContextId.Root);
                    string text = ((char)chVal.CharVal).ToString();
                    var tok = new Token(new SourceText(text), new TextSpan(0, text.Length), kind, [], []);
                    if (!spanVal.Context.IsRoot)
                        eval.RegisterTokenSyntaxContext(tok, spanVal.Context);
                    return ConstVal.TokenTree(new ConstTokenTreeValue(tok));
                }),

            ["TokenTree.LiteralStr(Str&, MacroSpan)"] = new(
                "TokenTree.LiteralStr(Str&, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 1,
                MaxArgs: 2,
                static (eval, _, args, _) =>
                {
                    var sVal = args[0].Deref();
                    if (sVal.Kind != ConstValKind.Str)
                        return ConstVal.NoneVal;
                    var spanVal = args.Count >= 2 && args[1].Deref().Kind == ConstValKind.MacroSpan && args[1].Deref().SpanVal is { } sv
                        ? sv
                        : new ConstSpanValue(default, null, SyntaxContextId.Root);
                    string escaped = "\"" + sVal.StrVal.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";
                    var tok = new Token(new SourceText(escaped), new TextSpan(0, escaped.Length), TokenKind.String, [], []);
                    if (!spanVal.Context.IsRoot)
                        eval.RegisterTokenSyntaxContext(tok, spanVal.Context);
                    return ConstVal.TokenTree(new ConstTokenTreeValue(tok));
                }),

            ["TokenTree.LiteralInt(Int64, MacroSpan)"] = new(
                "TokenTree.LiteralInt(Int64, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 1,
                MaxArgs: 2,
                static (eval, _, args, _) =>
                {
                    var iVal = args[0].Deref();
                    if (iVal.Kind != ConstValKind.Int)
                        return ConstVal.NoneVal;
                    var spanVal = args.Count >= 2 && args[1].Deref().Kind == ConstValKind.MacroSpan && args[1].Deref().SpanVal is { } sv
                        ? sv
                        : new ConstSpanValue(default, null, SyntaxContextId.Root);
                    string text = iVal.IntVal.ToString();
                    var tok = new Token(new SourceText(text), new TextSpan(0, text.Length), TokenKind.Integer, [], []);
                    if (!spanVal.Context.IsRoot)
                        eval.RegisterTokenSyntaxContext(tok, spanVal.Context);
                    return ConstVal.TokenTree(new ConstTokenTreeValue(tok));
                }),

            ["TokenTree.Group(MacroDelimiter, TokenStream, MacroSpan)"] = new(
                "TokenTree.Group(MacroDelimiter, TokenStream, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 2,
                MaxArgs: 3,
                static (_, _, args, _) =>
                {
                    var delim = args[0].Deref();
                    var stream = args[1].Deref();
                    if (delim.Kind != ConstValKind.MacroDelimiter || stream.Kind != ConstValKind.TokenStream)
                        return ConstVal.NoneVal;
                    return ConstVal.TokenTree(new ConstTokenTreeValue(null, delim.DelimiterVal, stream.Tokens));
                }),

            ["MacroDelimiter.Parenthesis()"] = new(
                "MacroDelimiter.Parenthesis()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.MacroDelimiter(TokenKind.LeftParen)),

            ["MacroDelimiter.Bracket()"] = new(
                "MacroDelimiter.Bracket()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.MacroDelimiter(TokenKind.LeftBracket)),

            ["MacroDelimiter.Brace()"] = new(
                "MacroDelimiter.Brace()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.MacroDelimiter(TokenKind.LeftBrace)),

            ["MacroDelimiter.None()"] = new(
                "MacroDelimiter.None()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.MacroDelimiter(TokenKind.NullToken)),

            ["MacroDelimiter.Equality(MacroDelimiter)"] = new(
                "MacroDelimiter.Equality(MacroDelimiter)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var l = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var r = args[0].Deref();
                    return l.Kind == ConstValKind.MacroDelimiter && r.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(l.DelimiterVal == r.DelimiterVal)
                        : ConstVal.NoneVal;
                }),

            ["MacroDelimiter.Inequality(MacroDelimiter)"] = new(
                "MacroDelimiter.Inequality(MacroDelimiter)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var l = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var r = args[0].Deref();
                    return l.Kind == ConstValKind.MacroDelimiter && r.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(l.DelimiterVal != r.DelimiterVal)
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
                static (eval, _, _, callSite) => eval.CreateMixedSiteSpanValue(callSite)),

            ["MacroSpan.Join(MacroSpan)"] = new(
                "MacroSpan.Join(MacroSpan)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var other = args[0].Deref();
                    if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } ls ||
                        other.Kind != ConstValKind.MacroSpan || other.SpanVal is not { } rs)
                        return ConstVal.NoneVal;
                    if (ls.Source is not null && rs.Source is not null && !ReferenceEquals(ls.Source, rs.Source))
                        return ConstVal.MacroSpan(ls);
                    var joined = TextSpan.FromBounds(Math.Min(ls.Span.Start, rs.Span.Start), Math.Max(ls.Span.End, rs.Span.End));
                    return ConstVal.MacroSpan(new ConstSpanValue(joined, ls.Source ?? rs.Source, ls.Context));
                }),

            ["MacroSpan.ResolvedAt(MacroSpan)"] = new(
                "MacroSpan.ResolvedAt(MacroSpan)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var other = args[0].Deref();
                    if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } ls ||
                        other.Kind != ConstValKind.MacroSpan || other.SpanVal is not { } rs)
                        return ConstVal.NoneVal;
                    return ConstVal.MacroSpan(new ConstSpanValue(ls.Span, ls.Source, rs.Context));
                }),

            ["MacroSpan.Equality(MacroSpan)"] = new(
                "MacroSpan.Equality(MacroSpan)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var other = args[0].Deref();
                    return recv.Kind == ConstValKind.MacroSpan && other.Kind == ConstValKind.MacroSpan
                        ? ConstVal.Bool(recv.SpanVal == other.SpanVal)
                        : ConstVal.NoneVal;
                }),

            ["MacroSpan.Inequality(MacroSpan)"] = new(
                "MacroSpan.Inequality(MacroSpan)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var other = args[0].Deref();
                    return recv.Kind == ConstValKind.MacroSpan && other.Kind == ConstValKind.MacroSpan
                        ? ConstVal.Bool(recv.SpanVal != other.SpanVal)
                        : ConstVal.NoneVal;
                }),

            ["MacroSpan.Error(Str&)"] = new(
                "MacroSpan.Error(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Error)),

            ["MacroSpan.Warning(Str&)"] = new(
                "MacroSpan.Warning(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Warning)),

            ["MacroSpan.Info(Str&)"] = new(
                "MacroSpan.Info(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Info)),

            ["MacroSpan.BuildError(Str&)"] = new(
                "MacroSpan.BuildError(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Error)),

            ["MacroSpan.BuildError(Str&, Str&)"] = new(
                "MacroSpan.BuildError(Str&, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) => CreateCodedDiagnosticBuilder(receiverCell, args, DiagnosticKind.Error)),

            ["MacroSpan.BuildWarning(Str&)"] = new(
                "MacroSpan.BuildWarning(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Warning)),

            ["MacroSpan.BuildWarning(Str&, Str&)"] = new(
                "MacroSpan.BuildWarning(Str&, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) => CreateCodedDiagnosticBuilder(receiverCell, args, DiagnosticKind.Warning)),

            ["MacroSpan.BuildInfo(Str&)"] = new(
                "MacroSpan.BuildInfo(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) => CreateDiagnosticBuilder(receiverCell, args, DiagnosticKind.Info)),

            ["MacroSpan.BuildInfo(Str&, Str&)"] = new(
                "MacroSpan.BuildInfo(Str&, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) => CreateCodedDiagnosticBuilder(receiverCell, args, DiagnosticKind.Info)),

            ["DiagnosticBuilder.BuildError(Str&, Str&, MacroSpan)"] = new(
                "DiagnosticBuilder.BuildError(Str&, Str&, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 3,
                MaxArgs: 3,
                static (_, _, args, _) => CreateStaticDiagnosticBuilder(args, DiagnosticKind.Error)),

            ["DiagnosticBuilder.BuildWarning(Str&, Str&, MacroSpan)"] = new(
                "DiagnosticBuilder.BuildWarning(Str&, Str&, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 3,
                MaxArgs: 3,
                static (_, _, args, _) => CreateStaticDiagnosticBuilder(args, DiagnosticKind.Warning)),

            ["DiagnosticBuilder.BuildInfo(Str&, Str&, MacroSpan)"] = new(
                "DiagnosticBuilder.BuildInfo(Str&, Str&, MacroSpan)",
                ExpectsReceiver: false,
                MinArgs: 3,
                MaxArgs: 3,
                static (_, _, args, _) => CreateStaticDiagnosticBuilder(args, DiagnosticKind.Info)),

            ["DiagnosticBuilder.WithCode(Str&)"] = new(
                "DiagnosticBuilder.WithCode(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var codeArg = args[0].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag && codeArg.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithCode(codeArg.StrVal))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.WithPrimaryLabel(MacroSpan, Str&)"] = new(
                "DiagnosticBuilder.WithPrimaryLabel(MacroSpan, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) => AddDiagnosticLabel(receiverCell, args, DiagnosticLabelStyle.Primary)),

            ["DiagnosticBuilder.WithSecondaryLabel(MacroSpan, Str&)"] = new(
                "DiagnosticBuilder.WithSecondaryLabel(MacroSpan, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) => AddDiagnosticLabel(receiverCell, args, DiagnosticLabelStyle.Secondary)),

            ["DiagnosticBuilder.WithNote(Str&)"] = new(
                "DiagnosticBuilder.WithNote(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var msg = args[0].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag && msg.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithNote(msg.StrVal))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.WithNoteAt(MacroSpan, Str&)"] = new(
                "DiagnosticBuilder.WithNoteAt(MacroSpan, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var sp = args[0].Deref();
                    var msg = args[1].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag &&
                           sp.Kind == ConstValKind.MacroSpan && sp.SpanVal is { } sv && msg.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithNote(msg.StrVal, sv))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.WithHelp(Str&)"] = new(
                "DiagnosticBuilder.WithHelp(Str&)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var msg = args[0].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag && msg.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithHelp(msg.StrVal))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.WithHelpAt(MacroSpan, Str&)"] = new(
                "DiagnosticBuilder.WithHelpAt(MacroSpan, Str&)",
                ExpectsReceiver: true,
                MinArgs: 2,
                MaxArgs: 2,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var sp = args[0].Deref();
                    var msg = args[1].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag &&
                           sp.Kind == ConstValKind.MacroSpan && sp.SpanVal is { } sv && msg.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithHelp(msg.StrVal, sv))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.WithSuggestion(Str&, MacroSpan, Str&)"] = new(
                "DiagnosticBuilder.WithSuggestion(Str&, MacroSpan, Str&)",
                ExpectsReceiver: true,
                MinArgs: 3,
                MaxArgs: 3,
                static (_, receiverCell, args, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var desc = args[0].Deref();
                    var sp = args[1].Deref();
                    var rep = args[2].Deref();
                    return recv.Kind == ConstValKind.DiagnosticBuilder && recv.DiagVal is { } diag &&
                           desc.Kind == ConstValKind.Str &&
                           sp.Kind == ConstValKind.MacroSpan && sp.SpanVal is { } sv &&
                           rep.Kind == ConstValKind.Str
                        ? ConstVal.DiagnosticBuilder(diag.WithSuggestion(desc.StrVal, sv, rep.StrVal))
                        : ConstVal.NoneVal;
                }),

            ["DiagnosticBuilder.Emit()"] = new(
                "DiagnosticBuilder.Emit()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                EmitDiagnosticBuilder),

            ["DiagnosticBuilder.Report()"] = new(
                "DiagnosticBuilder.Report()",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                EmitDiagnosticBuilder),

            ["MacroIdent.Constructor(Str&, MacroSpan)"] = new(
                "MacroIdent.Constructor(Str&, MacroSpan)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 2,
                CreateMacroIdent),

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

            ["MacroIdent.Equality(MacroIdent)"] = new(
                "MacroIdent.Equality(MacroIdent)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var l = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var r = args[0].Deref();
                    return l.Kind == ConstValKind.MacroIdent && r.Kind == ConstValKind.MacroIdent
                        ? ConstVal.Bool(string.Equals(l.IdentToken?.Value, r.IdentToken?.Value, StringComparison.Ordinal))
                        : ConstVal.NoneVal;
                }),

            ["MacroIdent.Inequality(MacroIdent)"] = new(
                "MacroIdent.Inequality(MacroIdent)",
                ExpectsReceiver: true,
                MinArgs: 1,
                MaxArgs: 1,
                static (_, receiverCell, args, _) =>
                {
                    var l = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    var r = args[0].Deref();
                    return l.Kind == ConstValKind.MacroIdent && r.Kind == ConstValKind.MacroIdent
                        ? ConstVal.Bool(!string.Equals(l.IdentToken?.Value, r.IdentToken?.Value, StringComparison.Ordinal))
                        : ConstVal.NoneVal;
                }),

            ["Target.Os()"] = new(
                "Target.Os()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.Str(
                    RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
                    : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos"
                    : "linux")),

            ["Target.Arch()"] = new(
                "Target.Arch()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.Str(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant())),

            ["Target.PointerWidth()"] = new(
                "Target.PointerWidth()",
                ExpectsReceiver: false,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, _, _, _) => ConstVal.Int(IntPtr.Size * 8)),
        };

    /// <summary> Looks up a built-in compile-time intrinsic contract by its canonical signature. </summary>
    public static bool TryGetConstHook(string signature, out ConstIntrinsicContract? contract) =>
        ConstHooks.TryGetValue(signature, out contract);

    public static readonly IReadOnlyDictionary<string, ConstIntrinsicContract> ConstPropertyHooks =
        new Dictionary<string, ConstIntrinsicContract>(StringComparer.Ordinal)
        {
            ["TokenStream.Len"] = new(
                "TokenStream.Len",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenStream
                        ? ConstVal.Int(recv.Tokens.Count)
                        : ConstVal.NoneVal;
                }),

            ["TokenStream.Trees"] = new(
                "TokenStream.Trees",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenStream)
                        return ConstVal.NoneVal;

                    var trees = MahoConstEvaluator.BuildTokenTrees(recv.Tokens);
                    var cells = new List<ConstCell>(trees.Count);
                    foreach (var t in trees)
                        cells.Add(new ConstCell(ConstVal.TokenTree(t)));
                    return ConstVal.Array(cells, KnownIntrinsics.ConstTokenTree);
                }),

            ["TokenStream.IsEmpty"] = new(
                "TokenStream.IsEmpty",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenStream
                        ? ConstVal.Bool(recv.Tokens.Count == 0)
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.IsIdent"] = new(
                "TokenTree.IsIdent",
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

            ["TokenTree.IsLiteral"] = new(
                "TokenTree.IsLiteral",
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

            ["TokenTree.IsGroup"] = new(
                "TokenTree.IsGroup",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenTree && recv.Tree is not null
                        ? ConstVal.Bool(recv.Tree.IsGroup)
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.IsPunct"] = new(
                "TokenTree.IsPunct",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenTree || recv.Tree is null)
                        return ConstVal.NoneVal;
                    var tok = recv.Tree.SingleToken;
                    if (tok is null)
                        return ConstVal.Bool(false);
                    bool isIdentOrLit = tok.Kind is TokenKind.Identifier
                        or TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
                        or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar;
                    return ConstVal.Bool(!isIdentOrLit);
                }),

            ["TokenTree.StringValue"] = new(
                "TokenTree.StringValue",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenTree || recv.Tree is null)
                        return ConstVal.NoneVal;
                    if (recv.Tree.SingleToken is { } tok)
                    {
                        if (tok.Kind is TokenKind.String or TokenKind.SuffixedString)
                            return ConstVal.Str(Macros.MacroExpander.UnquoteStringLiteral(tok.Value));
                        return ConstVal.Str(tok.Value);
                    }
                    return ConstVal.Str(recv.Tree.GroupTokens?.ToSourceString() ?? string.Empty);
                }),

            ["TokenTree.Delimiter"] = new(
                "TokenTree.Delimiter",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.TokenTree && recv.Tree is not null
                        ? ConstVal.MacroDelimiter(recv.Tree.GroupDelimiter)
                        : ConstVal.NoneVal;
                }),

            ["TokenTree.Stream"] = new(
                "TokenTree.Stream",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenTree || recv.Tree is null)
                        return ConstVal.NoneVal;
                    if (recv.Tree.IsGroup)
                        return ConstVal.TokenStream(recv.Tree.GroupTokens ?? TokenStream.Empty);
                    return recv.Tree.SingleToken is { } st
                        ? ConstVal.TokenStream(TokenStream.Single(st))
                        : ConstVal.TokenStream(TokenStream.Empty);
                }),

            ["TokenTree.Span"] = new(
                "TokenTree.Span",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.TokenTree || recv.Tree is null)
                        return ConstVal.NoneVal;
                    if (recv.Tree.SingleToken is { } tok)
                        return ConstVal.MacroSpan(new ConstSpanValue(tok.Span, tok.Source, eval.GetTokenSyntaxContext(tok)));
                    if (recv.Tree.GroupTokens is { Count: > 0 } gt)
                    {
                        var first = gt[0];
                        var last = gt[gt.Count - 1];
                        var sp = TextSpan.FromBounds(first.Span.Start, last.Span.End);
                        return ConstVal.MacroSpan(new ConstSpanValue(sp, first.Source, eval.GetTokenSyntaxContext(first)));
                    }
                    return ConstVal.MacroSpan(new ConstSpanValue(default, null, SyntaxContextId.Root));
                }),

            ["MacroDelimiter.IsParenthesis"] = new(
                "MacroDelimiter.IsParenthesis",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(recv.DelimiterVal == TokenKind.LeftParen)
                        : ConstVal.NoneVal;
                }),

            ["MacroDelimiter.IsBracket"] = new(
                "MacroDelimiter.IsBracket",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(recv.DelimiterVal == TokenKind.LeftBracket)
                        : ConstVal.NoneVal;
                }),

            ["MacroDelimiter.IsBrace"] = new(
                "MacroDelimiter.IsBrace",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(recv.DelimiterVal == TokenKind.LeftBrace)
                        : ConstVal.NoneVal;
                }),

            ["MacroDelimiter.IsNone"] = new(
                "MacroDelimiter.IsNone",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroDelimiter
                        ? ConstVal.Bool(recv.DelimiterVal == TokenKind.NullToken)
                        : ConstVal.NoneVal;
                }),

            ["MacroIdent.Span"] = new(
                "MacroIdent.Span",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (eval, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroIdent && recv.IdentToken is { } tok
                        ? ConstVal.MacroSpan(new ConstSpanValue(tok.Span, tok.Source, eval.GetTokenSyntaxContext(tok)))
                        : ConstVal.NoneVal;
                }),

            ["MacroSpan.File"] = new(
                "MacroSpan.File",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } sv)
                        return ConstVal.NoneVal;
                    return ConstVal.Str(sv.Source?.FilePath ?? "<single-file>");
                }),

            ["MacroSpan.Line"] = new(
                "MacroSpan.Line",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } sv)
                        return ConstVal.NoneVal;
                    int line = sv.Source is not null ? TextSpanInfo.FromSpan(sv.Span, sv.Source).StartLocation.Line : 0;
                    return ConstVal.Int(line);
                }),

            ["MacroSpan.Column"] = new(
                "MacroSpan.Column",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } sv)
                        return ConstVal.NoneVal;
                    int col = sv.Source is not null ? TextSpanInfo.FromSpan(sv.Span, sv.Source).StartLocation.Column : 0;
                    return ConstVal.Int(col);
                }),

            ["MacroSpan.StartOffset"] = new(
                "MacroSpan.StartOffset",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroSpan && recv.SpanVal is { } sv
                        ? ConstVal.Int(sv.Span.Start)
                        : ConstVal.NoneVal;
                }),

            ["MacroSpan.EndOffset"] = new(
                "MacroSpan.EndOffset",
                ExpectsReceiver: true,
                MinArgs: 0,
                MaxArgs: 0,
                static (_, receiverCell, _, _) =>
                {
                    var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
                    return recv.Kind == ConstValKind.MacroSpan && recv.SpanVal is { } sv
                        ? ConstVal.Int(sv.Span.End)
                        : ConstVal.NoneVal;
                }),
        };

    /// <summary> Looks up a built-in compile-time intrinsic property contract by its canonical signature. </summary>
    public static bool TryGetConstPropertyHook(string signature, out ConstIntrinsicContract? contract) =>
        ConstPropertyHooks.TryGetValue(signature, out contract);

    /// <summary> Appends a <c>TokenTree</c>, <c>TokenStream</c>, or <c>MacroIdent</c> argument to a receiver <c>TokenStream</c>. </summary>
    private static ConstVal PushToTokenStream(
        MahoConstEvaluator eval,
        ConstCell? receiverCell,
        IReadOnlyList<ConstVal> args,
        SyntaxNode callSite)
    {
        if (receiverCell is null || args.Count != 1)
            return ConstVal.NoneVal;

        var targetCell = receiverCell.DerefCell();
        if (!targetCell.TryGetMutableTokenBuilder(out var builder))
            return ConstVal.NoneVal;

        var arg = args[0].Deref();
        if (arg.Kind == ConstValKind.TokenTree && arg.Tree is not null)
            builder.AddRange(arg.Tree.FlattenTokens(eval.GetEffectiveSource(callSite)));
        else if (arg.Kind == ConstValKind.TokenStream)
            builder.AddRange(arg.Tokens);
        else if (arg.Kind == ConstValKind.MacroIdent && arg.IdentToken is not null)
            builder.Add(arg.IdentToken);
        else
            return ConstVal.NoneVal;

        return ConstVal.UnitVal;
    }

    /// <summary> Constructs a <c>DiagnosticBuilder</c> value bound to the receiver <c>MacroSpan</c> and message argument. </summary>
    private static ConstVal CreateDiagnosticBuilder(ConstCell? receiverCell, IReadOnlyList<ConstVal> args, DiagnosticKind kind)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } span || args.Count != 1)
            return ConstVal.NoneVal;
        var msg = args[0].Deref();
        return msg.Kind == ConstValKind.Str
            ? ConstVal.DiagnosticBuilder(new ConstDiagBuilderValue(msg.StrVal, kind == DiagnosticKind.Warning, span, kind))
            : ConstVal.NoneVal;
    }

    /// <summary> Constructs a coded <c>DiagnosticBuilder</c> value bound to the receiver <c>MacroSpan</c>, code, and message arguments. </summary>
    private static ConstVal CreateCodedDiagnosticBuilder(ConstCell? receiverCell, IReadOnlyList<ConstVal> args, DiagnosticKind kind)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.MacroSpan || recv.SpanVal is not { } span || args.Count != 2)
            return ConstVal.NoneVal;
        var code = args[0].Deref();
        var msg = args[1].Deref();
        return code.Kind == ConstValKind.Str && msg.Kind == ConstValKind.Str
            ? ConstVal.DiagnosticBuilder(new ConstDiagBuilderValue(msg.StrVal, kind == DiagnosticKind.Warning, span, kind, code.StrVal))
            : ConstVal.NoneVal;
    }

    /// <summary> Constructs a static coded <c>DiagnosticBuilder</c> value from code, message, and <c>MacroSpan</c>. </summary>
    private static ConstVal CreateStaticDiagnosticBuilder(IReadOnlyList<ConstVal> args, DiagnosticKind kind)
    {
        if (args.Count != 3)
            return ConstVal.NoneVal;
        var code = args[0].Deref();
        var msg = args[1].Deref();
        var sp = args[2].Deref();
        return code.Kind == ConstValKind.Str && msg.Kind == ConstValKind.Str && sp.Kind == ConstValKind.MacroSpan && sp.SpanVal is { } span
            ? ConstVal.DiagnosticBuilder(new ConstDiagBuilderValue(msg.StrVal, kind == DiagnosticKind.Warning, span, kind, code.StrVal))
            : ConstVal.NoneVal;
    }

    /// <summary> Returns a copy of the receiver <c>DiagnosticBuilder</c> with a primary or secondary label attached. </summary>
    private static ConstVal AddDiagnosticLabel(ConstCell? receiverCell, IReadOnlyList<ConstVal> args, DiagnosticLabelStyle style)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.DiagnosticBuilder || recv.DiagVal is not { } diag || args.Count != 2)
            return ConstVal.NoneVal;
        var sp = args[0].Deref();
        var msg = args[1].Deref();
        return sp.Kind == ConstValKind.MacroSpan && sp.SpanVal is { } sv && msg.Kind == ConstValKind.Str
            ? ConstVal.DiagnosticBuilder(diag.WithLabel(sv, msg.StrVal, style))
            : ConstVal.NoneVal;
    }

    /// <summary> Emits a staged <c>DiagnosticBuilder</c> through the active evaluator's diagnostics manager. </summary>
    private static ConstVal EmitDiagnosticBuilder(MahoConstEvaluator eval, ConstCell? receiverCell, IReadOnlyList<ConstVal> args, SyntaxNode callSite)
    {
        var recv = receiverCell?.Value.Deref() ?? ConstVal.NoneVal;
        if (recv.Kind != ConstValKind.DiagnosticBuilder || recv.DiagVal is not { } diag)
            return ConstVal.NoneVal;
        eval.EmitMacroDiagnostic(diag);
        return ConstVal.UnitVal;
    }

    /// <summary> Creates a <c>MacroIdent</c> token value from a name string and optional span hygiene context. </summary>
    private static ConstVal CreateMacroIdent(MahoConstEvaluator eval, ConstCell? receiverCell, IReadOnlyList<ConstVal> args, SyntaxNode callSite)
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
    }

    /// <summary> Maps a single ASCII punctuation character into its Maho lexer <see cref="TokenKind"/>. </summary>
    private static bool TryMapPunctChar(char ch, out TokenKind kind)
    {
        kind = ch switch
        {
            '+' => TokenKind.Plus,
            '-' => TokenKind.Minus,
            '*' => TokenKind.Asterisk,
            '/' => TokenKind.ForwardSlash,
            '%' => TokenKind.Percentage,
            '&' => TokenKind.Ampersand,
            '|' => TokenKind.VerticalBar,
            '^' => TokenKind.Caret,
            '~' => TokenKind.Tilde,
            '!' => TokenKind.ExclamationMark,
            '=' => TokenKind.Equals,
            '<' => TokenKind.LessThanSign,
            '>' => TokenKind.GreaterThanSign,
            '?' => TokenKind.QuestionMark,
            ':' => TokenKind.Colon,
            ';' => TokenKind.Semicolon,
            ',' => TokenKind.Comma,
            '.' => TokenKind.Dot,
            '$' => TokenKind.Dollar,
            '#' => TokenKind.Octothorpe,
            '@' => TokenKind.AtSymbol,
            _ => TokenKind.NullToken
        };
        return kind != TokenKind.NullToken;
    }
}

