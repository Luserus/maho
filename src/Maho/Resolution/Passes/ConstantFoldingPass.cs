using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Maho.Syntax;

namespace Maho.Resolution.Passes;

/// <summary>
/// Evaluates compile-time constant expressions composed of literal values and immutable operations
/// before Control Flow Graph (CFG) construction and reachability analysis.
/// </summary>
internal sealed class ConstantFoldingPass : ResolutionPass
{
    [ThreadStatic]
    private static FunctionSymbol? currentFunction;
    [ThreadStatic]
    private static MethodSymbol? currentMethod;
    [ThreadStatic]
    private static int constContextDepth;
    [ThreadStatic]
    private static HashSet<BinaryExpression>? reportedWarnings;
    [ThreadStatic]
    private static HashSet<SyntaxNode>? activeInvalidConstNodes;

    /// <summary>
    /// Folds compile-time constant expressions across constant declarations, globals, fields,
    /// functions, methods, and property accessors, caching results in <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The active semantic resolution context.</param>
    public override void Resolve(ResolutionContext context) => FoldAll(context, invalidConstNodes: null);

    /// <summary>
    /// Folds compile-time constant expressions while skipping roots flagged invalid by boundary validation.
    /// </summary>
    internal static void FoldAll(ResolutionContext context, HashSet<SyntaxNode>? invalidConstNodes)
    {
        reportedWarnings = [];
        activeInvalidConstNodes = invalidConstNodes;
        try
        {
            // 0. Evaluate dedicated constants
            foreach (var constant in context.ConstantSymbols)
            {
                if (constant.Syntax?.Value is { } valExpr && activeInvalidConstNodes?.Contains(valExpr) != true)
                {
                    constContextDepth++;
                    try
                    {
                        var folded = Evaluate(valExpr, context);
                        constant.Value = folded;

                        if (constant.Syntax.Type is null && folded.Kind != ConstantValueKind.None)
                        {
                            constant.Type = folded.Kind switch
                            {
                                ConstantValueKind.Int =>
                                    TypeRef.Literal(CompileTimeLiteralKind.Int, folded.Value?.ToString() ?? "0"),
                                ConstantValueKind.Float =>
                                    TypeRef.Literal(CompileTimeLiteralKind.Float, folded.Value?.ToString() ?? "0.0"),
                                ConstantValueKind.Str =>
                                    TypeRef.Literal(CompileTimeLiteralKind.Str, folded.Value?.ToString() ?? ""),
                                ConstantValueKind.Char =>
                                    TypeRef.Literal(CompileTimeLiteralKind.Char, folded.Value?.ToString() ?? ""),
                                ConstantValueKind.Bool =>
                                    context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Bool, out var boolHandle) && boolHandle != default ? TypeRef.Resolved(boolHandle) : constant.Type,
                                _ => constant.Type
                            };
                        }
                    }
                    finally
                    {
                        constContextDepth--;
                    }
                }
            }

            // 1. Evaluate globals
            foreach (var global in context.GlobalVariableSymbols)
            {
                if (global.Syntax?.Declarator.Initializer?.Initializer is { } initExpr &&
                    activeInvalidConstNodes?.Contains(initExpr) != true)
                {
                    bool isConst = global.Flags.HasFlag(VariableFlags.Const);
                    if (isConst) constContextDepth++;
                    try { Evaluate(initExpr, context); }
                    finally { if (isConst) constContextDepth--; }
                }
            }

            // 2. Evaluate fields
            foreach (var field in context.FieldSymbols)
            {
                if (field.Syntax?.Declarator.Initializer?.Initializer is { } initExpr &&
                    activeInvalidConstNodes?.Contains(initExpr) != true)
                {
                    bool isConst = field.Flags.HasFlag(VariableFlags.Const);
                    if (isConst) constContextDepth++;
                    try { Evaluate(initExpr, context); }
                    finally { if (isConst) constContextDepth--; }
                }
            }

            // 3. Evaluate functions
            foreach (var fn in context.FunctionSymbols)
            {
                if (context.IsPhase1Staging &&
                    !fn.Flags.HasFlag(FunctionFlags.Const) &&
                    !fn.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                    !fn.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                    fn.IntrinsicConstSignature is null)
                    continue;

                if (fn.Syntax?.Body is { } body && activeInvalidConstNodes?.Contains(body) != true)
                {
                    currentFunction = fn;
                    currentMethod = null;
                    try
                    {
                        EvaluateBody(body, context);
                    }
                    finally
                    {
                        currentFunction = null;
                    }
                }
            }

            // 4. Evaluate methods
            foreach (var method in context.MethodSymbols)
            {
                if (context.IsPhase1Staging &&
                    !method.Flags.HasFlag(FunctionFlags.Const) &&
                    !method.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                    !method.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                    method.IntrinsicConstSignature is null &&
                    !(method.Parent is { } mp && context.GetTypeSymbol(mp)?.Flags.HasFlag(TypeFlags.ConstOnly) == true))
                    continue;

                if (method.Syntax?.Body is { } body && activeInvalidConstNodes?.Contains(body) != true)
                {
                    currentFunction = null;
                    currentMethod = method;
                    try
                    {
                        EvaluateBody(body, context);
                    }
                    finally
                    {
                        currentMethod = null;
                    }
                }
            }

            // 5. Evaluate properties
            foreach (var prop in context.PropertySymbols)
            {
                if (context.IsPhase1Staging &&
                    !prop.Flags.HasFlag(FunctionFlags.Const) &&
                    !prop.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                    !prop.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                    prop.IntrinsicConstSignature is null &&
                    !(prop.Parent is { } pp && context.GetTypeSymbol(pp)?.Flags.HasFlag(TypeFlags.ConstOnly) == true))
                    continue;

                if (prop.Syntax is not null)
                {
                    foreach (var acc in prop.Syntax.Body.Accessors)
                    {
                        if (acc.Body is { } body && activeInvalidConstNodes?.Contains(body) != true)
                            EvaluateBody(body, context);
                    }
                }
            }
        }
        finally
        {
            reportedWarnings = null;
            activeInvalidConstNodes = null;
            constContextDepth = 0;
        }
    }

    /// <summary>Evaluates constant subexpressions within a function or lambda body.</summary>
    private static void EvaluateBody(FunctionBody body, ResolutionContext context)
    {
        switch (body)
        {
            case FunctionBlockBody block:
                EvaluateLocals(block.Locals, context);
                break;
            case FunctionLambdaBody lambda:
                EvaluateLocals([lambda.Statement], context);
                break;
        }
    }

    /// <summary>Evaluates constant initializers and expressions across a list of local statements.</summary>
    private static void EvaluateLocals(IReadOnlyList<Local> locals, ResolutionContext context)
    {
        foreach (var local in locals)
        {
            switch (local)
            {
                case LocalExpressionStatement exprStmt:
                    Evaluate(exprStmt.Expression, context);
                    break;
                case LocalVariableDeclarationStatement varStmt:
                    if (varStmt.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                    {
                        bool isConst = varStmt.Declaration.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Const);
                        if (isConst) constContextDepth++;
                        try { Evaluate(initExpr, context); }
                        finally { if (isConst) constContextDepth--; }
                    }
                    break;
                case LocalConstantDeclaration constStmt:
                    if (constStmt.Declaration.Value is { } constValExpr)
                    {
                        constContextDepth++;
                        try { Evaluate(constValExpr, context); }
                        finally { constContextDepth--; }
                    }
                    break;
                case LocalReturnStatement retStmt:
                    if (retStmt.Statement.Expression is { } retExpr)
                        Evaluate(retExpr, context);
                    break;
                case LocalConditionalDirectiveStatement condStmt:
                    foreach (var br in condStmt.Branches)
                        EvaluateLocals(br.Statements, context);
                    break;
            }
        }
    }

    /// <summary>
    /// Evaluates <paramref name="expr"/> to a <see cref="ConstantValue"/> if possible,
    /// reading from and storing non-empty results into the context's constant cache.
    /// </summary>
    /// <param name="expr">The expression to fold.</param>
    /// <param name="context">The active semantic resolution context.</param>
    /// <returns>The folded constant value, or <see cref="ConstantValue.None"/> if not constant.</returns>
    internal static ConstantValue Evaluate(Expression expr, ResolutionContext context)
    {
        if (context.TryGetConstantValue(expr, out var cached))
            return cached;

        var type = context.GetExpressionType(expr);
        if (type is null || type.Value.IsError)
            return ConstantValue.None;

        var result = EvaluateCore(expr, context);
        if (result.Kind != ConstantValueKind.None)
            context.SetConstantValue(expr, result);

        return result;
    }

    /// <summary>
    /// Dispatches uncached constant evaluation based on expression syntax, delegating composite
    /// and <c>const</c>-block expressions to <see cref="Const.MahoConstEvaluator"/>.
    /// </summary>
    private static ConstantValue EvaluateCore(Expression expr, ResolutionContext context)
    {
        switch (expr)
        {
            case LiteralExpression lit:
                return EvaluateLiteral(lit);

            case NamedExpression named:
                if (named.Identifier.MatchingKind is MatchingKeywordKind.True)
                    return ConstantValue.FromBool(true);
                if (named.Identifier.MatchingKind is MatchingKeywordKind.False)
                    return ConstantValue.FromBool(false);

                if (context.ResolvedTree.TryGetReference(named, out var h))
                {
                    Symbol? sym = null;
                    if (h.Kind == SymbolKind.Variable)
                    {
                        if (currentFunction is not null && (int)h.ID >= 0 && (int)h.ID < currentFunction.LocalVariables.Count)
                            sym = currentFunction.LocalVariables[(int)h.ID];
                        else if (currentMethod is not null && (int)h.ID >= 0 && (int)h.ID < currentMethod.LocalVariables.Count)
                            sym = currentMethod.LocalVariables[(int)h.ID];
                    }
                    else
                    {
                        sym = context.GetSymbol(h);
                    }

                    if (sym is LocalVariableSymbol local && local.Flags.HasFlag(VariableFlags.Const))
                    {
                        if (local.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
                        {
                            constContextDepth++;
                            try { return Evaluate(initExpr, context); }
                            finally { constContextDepth--; }
                        }
                    }
                    else if (sym is FieldSymbol field && field.Flags.HasFlag(VariableFlags.Const))
                    {
                        if (field.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
                        {
                            constContextDepth++;
                            try { return Evaluate(initExpr, context); }
                            finally { constContextDepth--; }
                        }
                    }
                    else if (sym is GlobalVariableSymbol global && global.Flags.HasFlag(VariableFlags.Const))
                    {
                        if (global.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
                        {
                            constContextDepth++;
                            try { return Evaluate(initExpr, context); }
                            finally { constContextDepth--; }
                        }
                    }
                    else if (sym is ConstantSymbol constSym)
                    {
                        if (constSym.Value.Kind != ConstantValueKind.None)
                            return constSym.Value;
                        if (constSym.Syntax?.Value is { } initExpr)
                        {
                            constContextDepth++;
                            try { return Evaluate(initExpr, context); }
                            finally { constContextDepth--; }
                        }
                    }
                }
                return ConstantValue.None;

            case ParenthesizedExpression paren:
                return Evaluate(paren.Expression, context);

            case UnaryExpression unary:
                return EvaluateUnary(unary, context);

            case BinaryExpression binary:
                return EvaluateBinary(binary, context);

            case IfExpression ifExpr:
                return EvaluateIf(ifExpr, context);

            case WhileExpression whileExpr:
                Evaluate(whileExpr.Condition, context);
                Evaluate(whileExpr.Body, context);
                return ConstantValue.None;

            case TryExpression tryExpr:
                Evaluate(tryExpr.TryBlock, context);
                foreach (var catchClause in tryExpr.CatchClauses)
                    Evaluate(catchClause.Block, context);
                if (tryExpr.FinallyClause is { } finallyClause)
                    Evaluate(finallyClause.Block, context);
                return ConstantValue.None;

            case BlockExpression blockExpr:
                EvaluateLocals(blockExpr.Locals, context);
                if (blockExpr.FinalExpression is not null)
                    return Evaluate(blockExpr.FinalExpression, context);
                if (blockExpr.Locals.Count > 0 && blockExpr.Locals[^1] is LocalExpressionStatement lastEs)
                    return Evaluate(lastEs.Expression, context);
                return ConstantValue.None;

            case ConstExpression constExpr:
                if (activeInvalidConstNodes?.Contains(constExpr) == true)
                    return ConstantValue.None;
                constContextDepth++;
                try
                {
                    return new Const.MahoConstEvaluator(context, reportErrors: true).EvaluateExpression(constExpr);
                }
                finally
                {
                    constContextDepth--;
                }

            case CallExpression or ConstructorCallExpression or ObjectInitializerExpression or VariantCreationExpression or ArrayCreationExpression or CollectionExpression or TupleExpression or MemberAccessExpression or IndexExpression or GenericIndexExpression or PackIndexExpression or MatchExpression or ForExpression:
                if (activeInvalidConstNodes?.Contains(expr) == true)
                    return ConstantValue.None;
                if (constContextDepth > 0 || expr is CallExpression or ObjectInitializerExpression or VariantCreationExpression or ConstructorCallExpression)
                    return new Const.MahoConstEvaluator(context, reportErrors: constContextDepth > 0).EvaluateExpression(expr);
                return ConstantValue.None;

            default:
                return ConstantValue.None;
        }
    }

    /// <summary>Evaluates a boolean, integer, float, string, or character literal syntax node.</summary>
    private static ConstantValue EvaluateLiteral(LiteralExpression lit)
    {
        var token = lit.Literal;
        if (token.MatchingKind is MatchingKeywordKind.True) return ConstantValue.FromBool(true);
        if (token.MatchingKind is MatchingKeywordKind.False) return ConstantValue.FromBool(false);

        var text = token.ValueWithoutSuffix;

        if (token.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            if (TryParseBigInteger(text, out var bi))
                return ConstantValue.FromInt(bi);
        }
        else if (token.Kind is TokenKind.Float or TokenKind.SuffixedFloat)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return ConstantValue.FromFloat(d);
        }
        else if (token.Kind is TokenKind.String or TokenKind.SuffixedString)
        {
            var parsed = Text.LiteralEscapeParser.Parse(token);
            return ConstantValue.FromStr(parsed.DecodedValue);
        }
        else if (token.Kind is TokenKind.Char or TokenKind.SuffixedChar)
        {
            var parsed = Text.LiteralEscapeParser.Parse(token);
            if (!parsed.HasErrors &&
                parsed.ScalarCount == 1 &&
                System.Text.Rune.DecodeFromUtf16(parsed.DecodedValue, out var rune, out _) == System.Buffers.OperationStatus.Done)
            {
                return ConstantValue.FromChar((uint)rune.Value);
            }
        }

        return ConstantValue.None;
    }

    /// <summary>
    /// Parses a decimal, hexadecimal (<c>0x</c>), or binary (<c>0b</c>) integer literal text with optional underscores into a <see cref="BigInteger"/>.
    /// </summary>
    private static bool TryParseBigInteger(string text, out BigInteger val)
    {
        val = BigInteger.Zero;
        if (string.IsNullOrEmpty(text))
            return false;

        text = text.Replace("_", "");

        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = text.Substring(2);
            return BigInteger.TryParse("0" + hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
        }

        if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            var bin = text.Substring(2);
            BigInteger b = 0;
            foreach (var ch in bin)
            {
                if (ch != '0' && ch != '1') return false;
                b = (b << 1) | (ch == '1' ? 1 : 0);
            }
            val = b;
            return true;
        }

        return BigInteger.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }

    /// <summary>
    /// Pre-evaluates simple compile-time <see cref="ConstantSymbol"/> declarations (literals, unary/binary
    /// expressions, <c>nameof</c>, and references to other constants) before intrinsic discovery and
    /// declaration resolution so attributes and generic constant arguments can use <c>const</c> identifiers.
    /// </summary>
    internal static void PreEvaluateConstantSymbols(ResolutionContext context)
    {
        var prevTreePath = context.CurrentTreeFilePath;
        var visiting = new HashSet<ConstantSymbol>();
        try
        {
            foreach (var constant in context.ConstantSymbols)
            {
                if (constant.Value.Kind != ConstantValueKind.None || constant.Syntax?.Value is not { } valExpr)
                    continue;

                context.CurrentTreeFilePath = constant.Syntax.GetSource()?.FilePath;
                var scope = context.GetSyntaxScope(constant.Syntax, constant.EnclosingScope);
                visiting.Clear();
                visiting.Add(constant);
                var folded = EvaluateWithoutTypes(valExpr, scope, context, visiting);
                if (folded.Kind != ConstantValueKind.None)
                    constant.Value = folded;
            }
        }
        finally
        {
            context.CurrentTreeFilePath = prevTreePath;
        }
    }

    /// <summary>
    /// Evaluates a pure constant expression without requiring <c>ExpressionTypes</c> to be populated yet
    /// (used during intrinsic discovery, attribute evaluation, and generic/array size resolution).
    /// </summary>
    internal static ConstantValue EvaluateWithoutTypes(
        Expression expr,
        Scope scope,
        ResolutionContext context,
        HashSet<ConstantSymbol>? visiting = null,
        IReadOnlyDictionary<SymbolHandle, ConstantValue>? paramValues = null)
    {
        switch (expr)
        {
            case LiteralExpression lit:
                return EvaluateLiteral(lit);

            case ParenthesizedExpression paren:
                return EvaluateWithoutTypes(paren.Expression, scope, context, visiting, paramValues);

            case NameofExpression nameofExpr when nameofExpr.Argument is NamedExpression ne:
                return ConstantValue.FromStr(ne.Identifier.Value);

            case UnaryExpression unary:
                var operand = EvaluateWithoutTypes(unary.Operand, scope, context, visiting, paramValues);
                return EvaluateUnaryOp(unary.OperatorToken.Kind, operand);

            case BinaryExpression binary:
                var opKind = binary.OperatorToken.Kind;
                if (opKind == TokenKind.AmpersandAmpersand)
                {
                    var left = EvaluateWithoutTypes(binary.LeftExpression, scope, context, visiting, paramValues);
                    if (left.IsFalse) return ConstantValue.FromBool(false);
                    if (left.IsTrue)
                    {
                        var right = EvaluateWithoutTypes(binary.RightExpression, scope, context, visiting, paramValues);
                        return right.Kind == ConstantValueKind.Bool ? right : ConstantValue.None;
                    }
                    return ConstantValue.None;
                }
                if (opKind == TokenKind.VerticalBarVerticalBar)
                {
                    var left = EvaluateWithoutTypes(binary.LeftExpression, scope, context, visiting, paramValues);
                    if (left.IsTrue) return ConstantValue.FromBool(true);
                    if (left.IsFalse)
                    {
                        var right = EvaluateWithoutTypes(binary.RightExpression, scope, context, visiting, paramValues);
                        return right.Kind == ConstantValueKind.Bool ? right : ConstantValue.None;
                    }
                    return ConstantValue.None;
                }
                var l = EvaluateWithoutTypes(binary.LeftExpression, scope, context, visiting, paramValues);
                var r = EvaluateWithoutTypes(binary.RightExpression, scope, context, visiting, paramValues);
                return EvaluateBinaryOp(opKind, l, r, out _);

            case NamedExpression named:
                if (named.Identifier.MatchingKind is MatchingKeywordKind.True)
                    return ConstantValue.FromBool(true);
                if (named.Identifier.MatchingKind is MatchingKeywordKind.False)
                    return ConstantValue.FromBool(false);

                ConstantSymbol? constSym = null;
                if (context.ResolvedTree.TryGetReference(named, out var existingH))
                {
                    if (paramValues is not null && paramValues.TryGetValue(existingH, out var pv))
                        return pv;
                    constSym = context.GetSymbol(existingH) as ConstantSymbol;
                }
                else
                {
                    var part = new SymbolPart(named.Identifier, named is GenericNameExpression g ? g.GenericArguments.Count : 0, context.GetSyntaxContext(named));
                    var matches = scope[new SymbolName(part)];
                    if (matches.Count == 1)
                    {
                        if (matches[0] is GenericParameterSymbol gpMatch && paramValues is not null &&
                            paramValues.TryGetValue(ResolutionContext.GetHandle(gpMatch), out var gpVal))
                        {
                            return gpVal;
                        }
                        if (matches[0] is ConstantSymbol resolvedConst)
                        {
                            constSym = resolvedConst;
                            context.ResolvedTree.AddReference(named, ResolutionContext.GetHandle(resolvedConst));
                        }
                    }
                    else if (paramValues is not null)
                    {
                        foreach (var kv in paramValues)
                        {
                            if (context.GetGenericParameterSymbol(kv.Key) is { } gpByName &&
                                gpByName.Name.Text == named.Identifier.Value)
                            {
                                return kv.Value;
                            }
                        }
                    }
                }

                if (constSym is null)
                    return ConstantValue.None;
                if (constSym.Value.Kind != ConstantValueKind.None)
                    return constSym.Value;
                if (constSym.Syntax?.Value is not { } innerVal)
                    return ConstantValue.None;

                visiting ??= [];
                if (!visiting.Add(constSym))
                    return ConstantValue.None;
                try
                {
                    var innerScope = context.GetSyntaxScope(constSym.Syntax, constSym.EnclosingScope);
                    var evaluated = EvaluateWithoutTypes(innerVal, innerScope, context, visiting, paramValues);
                    if (evaluated.Kind != ConstantValueKind.None)
                        constSym.Value = evaluated;
                    return evaluated;
                }
                finally
                {
                    visiting.Remove(constSym);
                }

            default:
                return ConstantValue.None;
        }
    }

    /// <summary>Evaluates unary negation, unary plus, logical NOT, and bitwise NOT on constant operands.</summary>
    private static ConstantValue EvaluateUnary(UnaryExpression unary, ResolutionContext context) =>
        EvaluateUnaryOp(unary.OperatorToken.Kind, Evaluate(unary.Operand, context));

    private static ConstantValue EvaluateUnaryOp(TokenKind opKind, ConstantValue operand)
    {
        if (operand.Kind == ConstantValueKind.None)
            return ConstantValue.None;

        if (opKind == TokenKind.Minus)
        {
            if (operand.Kind == ConstantValueKind.Int)
                return ConstantValue.FromInt(-operand.AsInt);
            if (operand.Kind == ConstantValueKind.Float)
                return ConstantValue.FromFloat(-operand.AsFloat);
        }
        else if (opKind == TokenKind.Plus)
        {
            if (operand.Kind == ConstantValueKind.Int || operand.Kind == ConstantValueKind.Float)
                return operand;
        }
        else if (opKind == TokenKind.ExclamationMark)
        {
            if (operand.Kind == ConstantValueKind.Bool)
                return ConstantValue.FromBool(!operand.AsBool);
        }
        else if (opKind == TokenKind.Tilde)
        {
            if (operand.Kind == ConstantValueKind.Int)
                return ConstantValue.FromInt(~operand.AsInt);
        }

        return ConstantValue.None;
    }

    /// <summary>
    /// Evaluates binary arithmetic, bitwise, shift, comparison, string concatenation, and short-circuiting
    /// logical operations on constant operands, reporting division-by-zero errors or warnings as appropriate.
    /// </summary>
    private static ConstantValue EvaluateBinary(BinaryExpression binary, ResolutionContext context)
    {
        var opKind = binary.OperatorToken.Kind;

        // Logical short-circuiting:
        if (opKind == TokenKind.AmpersandAmpersand)
        {
            var left = Evaluate(binary.LeftExpression, context);
            if (left.IsFalse)
                return ConstantValue.FromBool(false);
            if (left.IsTrue)
            {
                var right = Evaluate(binary.RightExpression, context);
                return right.Kind == ConstantValueKind.Bool ? right : ConstantValue.None;
            }
            return ConstantValue.None;
        }

        if (opKind == TokenKind.VerticalBarVerticalBar)
        {
            var left = Evaluate(binary.LeftExpression, context);
            if (left.IsTrue)
                return ConstantValue.FromBool(true);
            if (left.IsFalse)
            {
                var right = Evaluate(binary.RightExpression, context);
                return right.Kind == ConstantValueKind.Bool ? right : ConstantValue.None;
            }
            return ConstantValue.None;
        }

        var l = Evaluate(binary.LeftExpression, context);
        var r = Evaluate(binary.RightExpression, context);

        var evaluated = EvaluateBinaryOp(opKind, l, r, out bool divByZero);
        if (divByZero)
        {
            if (constContextDepth > 0)
            {
                context.Diagnostics.ReportConstDivisionByZero(binary.OperatorToken.Span, binary.GetSource());
            }
            else if (reportedWarnings?.Add(binary) != false)
            {
                context.Diagnostics.ReportDivisionByZeroWarning(binary.OperatorToken.Span, binary.GetSource());
            }
        }
        return evaluated;
    }

    private static ConstantValue EvaluateBinaryOp(TokenKind opKind, ConstantValue l, ConstantValue r, out bool divByZero)
    {
        divByZero = false;
        if (l.Kind == ConstantValueKind.None || r.Kind == ConstantValueKind.None)
            return ConstantValue.None;

        if (l.Kind == ConstantValueKind.Int && r.Kind == ConstantValueKind.Int)
        {
            var li = l.AsInt;
            var ri = r.AsInt;

            if ((opKind is TokenKind.ForwardSlash or TokenKind.Percentage) && ri == 0)
            {
                divByZero = true;
                return ConstantValue.None;
            }

            return opKind switch
            {
                TokenKind.Plus => ConstantValue.FromInt(li + ri),
                TokenKind.Minus => ConstantValue.FromInt(li - ri),
                TokenKind.Asterisk => ConstantValue.FromInt(li * ri),
                TokenKind.ForwardSlash => ConstantValue.FromInt(li / ri),
                TokenKind.Percentage => ConstantValue.FromInt(li % ri),
                TokenKind.Ampersand => ConstantValue.FromInt(li & ri),
                TokenKind.VerticalBar => ConstantValue.FromInt(li | ri),
                TokenKind.Caret => ConstantValue.FromInt(li ^ ri),
                TokenKind.LessThanLessThanSigns => ConstantValue.FromInt(li << (int)ri),
                TokenKind.GreaterThanGreaterThanSigns => ConstantValue.FromInt(li >> (int)ri),
                TokenKind.EqualsEquals => ConstantValue.FromBool(li == ri),
                TokenKind.ExclamationEquals => ConstantValue.FromBool(li != ri),
                TokenKind.LessThanSign => ConstantValue.FromBool(li < ri),
                TokenKind.LessThanEquals => ConstantValue.FromBool(li <= ri),
                TokenKind.GreaterThanSign => ConstantValue.FromBool(li > ri),
                TokenKind.GreaterThanEquals => ConstantValue.FromBool(li >= ri),
                _ => ConstantValue.None
            };
        }

        if (l.Kind == ConstantValueKind.Float && r.Kind == ConstantValueKind.Float)
        {
            var lf = l.AsFloat;
            var rf = r.AsFloat;

            if ((opKind is TokenKind.ForwardSlash or TokenKind.Percentage) && rf == 0.0)
            {
                divByZero = true;
                return ConstantValue.None;
            }

            return opKind switch
            {
                TokenKind.Plus => ConstantValue.FromFloat(lf + rf),
                TokenKind.Minus => ConstantValue.FromFloat(lf - rf),
                TokenKind.Asterisk => ConstantValue.FromFloat(lf * rf),
                TokenKind.ForwardSlash => ConstantValue.FromFloat(lf / rf),
                TokenKind.Percentage => ConstantValue.FromFloat(lf % rf),
                TokenKind.EqualsEquals => ConstantValue.FromBool(lf == rf),
                TokenKind.ExclamationEquals => ConstantValue.FromBool(lf != rf),
                TokenKind.LessThanSign => ConstantValue.FromBool(lf < rf),
                TokenKind.LessThanEquals => ConstantValue.FromBool(lf <= rf),
                TokenKind.GreaterThanSign => ConstantValue.FromBool(lf > rf),
                TokenKind.GreaterThanEquals => ConstantValue.FromBool(lf >= rf),
                _ => ConstantValue.None
            };
        }

        if (l.Kind == ConstantValueKind.Bool && r.Kind == ConstantValueKind.Bool)
        {
            var lb = l.AsBool;
            var rb = r.AsBool;

            return opKind switch
            {
                TokenKind.EqualsEquals => ConstantValue.FromBool(lb == rb),
                TokenKind.ExclamationEquals => ConstantValue.FromBool(lb != rb),
                TokenKind.Ampersand => ConstantValue.FromBool(lb & rb),
                TokenKind.VerticalBar => ConstantValue.FromBool(lb | rb),
                TokenKind.Caret => ConstantValue.FromBool(lb ^ rb),
                _ => ConstantValue.None
            };
        }

        if (l.Kind == ConstantValueKind.Char && r.Kind == ConstantValueKind.Char)
        {
            var lc = l.AsChar;
            var rc = r.AsChar;

            return opKind switch
            {
                TokenKind.EqualsEquals => ConstantValue.FromBool(lc == rc),
                TokenKind.ExclamationEquals => ConstantValue.FromBool(lc != rc),
                TokenKind.LessThanSign => ConstantValue.FromBool(lc < rc),
                TokenKind.LessThanEquals => ConstantValue.FromBool(lc <= rc),
                TokenKind.GreaterThanSign => ConstantValue.FromBool(lc > rc),
                TokenKind.GreaterThanEquals => ConstantValue.FromBool(lc >= rc),
                _ => ConstantValue.None
            };
        }

        if (l.Kind == ConstantValueKind.Str && r.Kind == ConstantValueKind.Str)
        {
            var ls = l.AsStr;
            var rs = r.AsStr;

            return opKind switch
            {
                TokenKind.Plus => ConstantValue.FromStr(ls + rs),
                TokenKind.EqualsEquals => ConstantValue.FromBool(ls == rs),
                TokenKind.ExclamationEquals => ConstantValue.FromBool(ls != rs),
                _ => ConstantValue.None
            };
        }

        return ConstantValue.None;
    }

    /// <summary>Evaluates an <c>if</c> expression when its condition folds to a constant boolean.</summary>
    private static ConstantValue EvaluateIf(IfExpression ifExpr, ResolutionContext context)
    {
        var cond = Evaluate(ifExpr.Condition, context);
        if (ifExpr.IsConst)
        {
            if (cond.IsTrue)
                return Evaluate(ifExpr.ThenExpression, context);
            if (cond.IsFalse)
                return ifExpr.ElseExpression is { } ce ? Evaluate(ce.Expression, context) : ConstantValue.Unit;
            return ConstantValue.None;
        }

        var thenVal = Evaluate(ifExpr.ThenExpression, context);
        var elseVal = ifExpr.ElseExpression is { } elseExpr ? Evaluate(elseExpr.Expression, context) : ConstantValue.None;

        if (cond.IsTrue)
            return thenVal;
        if (cond.IsFalse)
            return elseVal;

        return ConstantValue.None;
    }
}
