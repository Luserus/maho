using System;
using System.Collections.Generic;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

/// <summary>
/// Baseline Phase-3 <see cref="IProcMacroEvaluator"/> supporting <c>TokenStream</c> parameter binding,
/// local <c>TokenStream</c> variables, <c>+</c> stream concatenation, and hygienic <c>$Quote</c> / <c>$Concat</c>
/// interpolation prior to full Phase-4 VM execution.
/// </summary>
internal sealed class BaselineProcMacroEvaluator : IProcMacroEvaluator
{
    private readonly MacroExpander expander;

    public BaselineProcMacroEvaluator(MacroExpander expander)
    {
        this.expander = expander;
    }

    public List<Token>? EvaluateProcMacro(
        ProcMacroDeclaration procMacro,
        IReadOnlyList<IReadOnlyList<Token>> arguments,
        ExpansionOrigin origin,
        SourceText callSource,
        DiagnosticsManager diagnostics)
    {
        var env = new Dictionary<string, List<Token>>(StringComparer.Ordinal);
        BindParameters(procMacro, arguments, env);

        return procMacro.Body switch
        {
            FunctionLambdaBody lambdaBody => EvaluateStatement(lambdaBody.Statement, env, procMacro, callSource),
            FunctionBlockBody blockBody => EvaluateBlock(blockBody.Locals, null, env, procMacro, callSource),
            _ => null
        };
    }

    private static void BindParameters(
        ProcMacroDeclaration procMacro,
        IReadOnlyList<IReadOnlyList<Token>> arguments,
        Dictionary<string, List<Token>> env)
    {
        int paramCount = procMacro.Parameters.Count;
        if (procMacro.MacroKind == ProcMacroKind.Attribute && paramCount == 1 && arguments.Count == 2)
        {
            string name = procMacro.Parameters[0].Declarator.Identifier.ToString() ?? "item";
            env[name] = [.. arguments[1]];
            return;
        }

        for (int i = 0; i < paramCount; i++)
        {
            string name = procMacro.Parameters[i].Declarator.Identifier.ToString() ?? $"arg{i}";
            IReadOnlyList<Token> val = i < arguments.Count ? arguments[i] : [];
            env[name] = [.. val];
        }
    }

    private List<Token>? EvaluateBlock(
        IReadOnlyList<Local> locals,
        Expression? finalExpr,
        Dictionary<string, List<Token>> env,
        ProcMacroDeclaration procMacro,
        SourceText callSource)
    {
        foreach (var local in locals)
        {
            if (local is LocalVariableDeclarationStatement varStmt)
            {
                string varName = varStmt.Declaration.Declarator.Identifier.ToString() ?? "";
                if (!string.IsNullOrEmpty(varName) && varStmt.Declaration.Declarator.Initializer is { } init)
                {
                    if (EvaluateExpression(init.Initializer, env, procMacro, callSource) is { } val)
                        env[varName] = val;
                }
            }
            else if (local is LocalReturnStatement)
            {
                return EvaluateStatement(local, env, procMacro, callSource);
            }
            else if (local is LocalExpressionStatement exprStmt && exprStmt.IsFinalExpression)
            {
                return EvaluateExpression(exprStmt.Expression, env, procMacro, callSource);
            }
        }

        if (finalExpr is not null)
            return EvaluateExpression(finalExpr, env, procMacro, callSource);

        return null;
    }

    private List<Token>? EvaluateStatement(
        Local stmt,
        Dictionary<string, List<Token>> env,
        ProcMacroDeclaration procMacro,
        SourceText callSource)
    {
        return stmt switch
        {
            LocalReturnStatement ret when ret.Statement.Expression is not null =>
                EvaluateExpression(ret.Statement.Expression, env, procMacro, callSource),
            LocalExpressionStatement exprStmt =>
                EvaluateExpression(exprStmt.Expression, env, procMacro, callSource),
            _ => null
        };
    }

    private List<Token>? EvaluateExpression(
        Expression expr,
        Dictionary<string, List<Token>> env,
        ProcMacroDeclaration procMacro,
        SourceText callSource)
    {
        switch (expr)
        {
            case NamedExpression named:
            {
                string name = named.Identifier.Value;
                return env.TryGetValue(name, out var bound) ? [.. bound] : null;
            }

            case ParenthesizedExpression paren:
                return EvaluateExpression(paren.Expression, env, procMacro, callSource);

            case BinaryExpression bin when bin.OperatorToken.Kind is TokenKind.Plus:
            {
                var left = EvaluateExpression(bin.LeftExpression, env, procMacro, callSource);
                var right = EvaluateExpression(bin.RightExpression, env, procMacro, callSource);
                if (left is null || right is null)
                    return null;
                var merged = new List<Token>(left.Count + right.Count);
                merged.AddRange(left);
                merged.AddRange(right);
                return merged;
            }

            case BlockExpression block:
                return EvaluateBlock(block.Locals, block.FinalExpression, new Dictionary<string, List<Token>>(env, StringComparer.Ordinal), procMacro, callSource);

            case MacroInvocationExpression macroInv:
                return EvaluateQuoteInvocation(macroInv, env, procMacro, callSource);
        }

        return null;
    }

    private List<Token>? EvaluateQuoteInvocation(
        MacroInvocationExpression macroInv,
        Dictionary<string, List<Token>> env,
        ProcMacroDeclaration procMacro,
        SourceText callSource)
    {
        if (!expander.TryResolveIntrinsicMacroKind(macroInv.Name, out var intrinsicKind) ||
            intrinsicKind is not ("Quote" or "QuoteSpanned"))
        {
            return null;
        }

        IReadOnlyList<Token> quoteTokens;
        if (intrinsicKind == "QuoteSpanned" && macroInv.BodyTokens.Count > 0)
        {
            // Support $QuoteSpanned(span, { ... }) or $QuoteSpanned { ... }
            int braceIdx = -1;
            for (int i = 0; i < macroInv.BodyTokens.Count; i++)
            {
                if (macroInv.BodyTokens[i].Kind is TokenKind.LeftBrace)
                {
                    braceIdx = i;
                    break;
                }
            }
            if (braceIdx >= 0 && macroInv.BodyTokens[^1].Kind is TokenKind.RightBrace && macroInv.BodyTokens.Count - 1 > braceIdx)
            {
                var sliced = new List<Token>(macroInv.BodyTokens.Count - braceIdx - 2);
                for (int k = braceIdx + 1; k < macroInv.BodyTokens.Count - 1; k++)
                    sliced.Add(macroInv.BodyTokens[k]);
                quoteTokens = sliced;
            }
            else
            {
                quoteTokens = macroInv.BodyTokens;
            }
        }
        else
        {
            quoteTokens = macroInv.BodyTokens;
        }

        int expansionId = expander.Context?.SyntaxContexts.AllocateExpansionId() ?? 0;
        var templateContext = expander.Context is not null && expansionId != 0
            ? expander.Context.SyntaxContexts.PushExpansion(
                expander.Context.GetSyntaxContext(procMacro),
                expansionId,
                (SyntaxNode?)null,
                isOpaque: true)
            : SyntaxContextId.Root;

        var templateTokensSet = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        var substituted = new List<Token>(quoteTokens.Count);

        for (int i = 0; i < quoteTokens.Count; i++)
        {
            var tok = quoteTokens[i];
            if (tok.Kind is TokenKind.Dollar && i + 1 < quoteTokens.Count && quoteTokens[i + 1].Kind is TokenKind.Identifier)
            {
                string varName = quoteTokens[i + 1].Value;
                if (env.TryGetValue(varName, out var valTokens))
                {
                    substituted.AddRange(valTokens);
                    i++;
                    continue;
                }
            }

            substituted.Add(expander.CloneTemplateTokenForQuote(tok, expansionId, templateContext, templateTokensSet));
        }

        return expander.ExpandIntrinsicTokenMacrosForQuote(substituted, templateTokensSet, templateContext, callSource);
    }
}
