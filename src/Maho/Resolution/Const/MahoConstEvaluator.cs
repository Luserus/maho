using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Maho.Diagnostics;
using Maho.Resolution.Macros;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Const;

internal sealed class ConstCell
{
    private ConstVal value;
    private TokenStreamBuilder? tokenBuilder;

    /// <summary>Gets or sets the compile-time value stored in this cell, freezing any pending token-stream builder.</summary>
    public ConstVal Value
    {
        get
        {
            if (tokenBuilder is not null)
            {
                value = ConstVal.TokenStream(tokenBuilder.ToTokenStream(transferOwnership: true));
                tokenBuilder = null;
            }
            return value;
        }
        set
        {
            tokenBuilder = null;
            this.value = value;
        }
    }

    /// <summary>Initializes a mutable cell holding a compile-time value.</summary>
    public ConstCell(ConstVal value) => this.value = value;

    /// <summary>Follows any <see cref="ConstValKind.CellRef"/> indirections to the underlying target storage cell.</summary>
    public ConstCell DerefCell()
    {
        var current = this;
        while (current.Value.Kind == ConstValKind.CellRef && current.Value.CellRef is not null)
            current = current.Value.CellRef;
        return current;
    }

    /// <summary>
    /// Ensures this cell holds an exclusive writable <see cref="TokenStreamBuilder"/> seeded from its current <see cref="TokenStream"/>,
    /// invalidating any frozen snapshot until the next read.
    /// </summary>
    internal bool TryGetMutableTokenBuilder(out TokenStreamBuilder builder)
    {
        if (tokenBuilder is not null)
        {
            builder = tokenBuilder;
            return true;
        }

        if (value.Kind == ConstValKind.TokenStream)
        {
            var existing = value.Tokens;
            tokenBuilder = new TokenStreamBuilder(Math.Max(existing.Count, 16));
            tokenBuilder.AddRange(existing);
            value = ConstVal.TokenStream(TokenStream.Empty);
            builder = tokenBuilder;
            return true;
        }

        builder = null!;
        return false;
    }
}

internal enum ConstValKind : byte
{
    None,
    Unit,
    Bool,
    Int,
    Float,
    Float128,
    Char,
    Str,
    Struct,
    Array,
    Tuple,
    TokenStream,
    TokenTree,
    MacroSpan,
    MacroIdent,
    MacroDelimiter,
    DiagnosticBuilder,
    CellRef
}

internal readonly record struct ConstSpanValue(TextSpan Span, SourceText? Source, SyntaxContextId Context);

internal sealed record ConstTokenTreeValue(
    Token? SingleToken,
    TokenKind GroupDelimiter = TokenKind.NullToken,
    TokenStream? GroupTokens = null)
{
    public bool IsGroup => GroupTokens.HasValue;

    /// <summary> Flattens this token tree into an immutable <see cref="TokenStream"/>, wrapping group tokens in matching delimiters. </summary>
    public TokenStream FlattenTokens(SourceText fallbackSource)
    {
        if (SingleToken is not null)
            return TokenStream.Single(SingleToken);

        var inner = GroupTokens ?? TokenStream.Empty;
        var builder = new TokenStreamBuilder(inner.Count + 2);
        if (GroupDelimiter == TokenKind.LeftParen)
            builder.Add(new Token(fallbackSource, default, TokenKind.LeftParen, [], []));
        else if (GroupDelimiter == TokenKind.LeftBracket)
            builder.Add(new Token(fallbackSource, default, TokenKind.LeftBracket, [], []));
        else if (GroupDelimiter == TokenKind.LeftBrace)
            builder.Add(new Token(fallbackSource, default, TokenKind.LeftBrace, [], []));

        builder.AddRange(inner);

        if (GroupDelimiter == TokenKind.LeftParen)
            builder.Add(new Token(fallbackSource, default, TokenKind.RightParen, [], []));
        else if (GroupDelimiter == TokenKind.LeftBracket)
            builder.Add(new Token(fallbackSource, default, TokenKind.RightBracket, [], []));
        else if (GroupDelimiter == TokenKind.LeftBrace)
            builder.Add(new Token(fallbackSource, default, TokenKind.RightBrace, [], []));

        return builder.ToTokenStream(transferOwnership: true);
    }
}

internal sealed class ConstDiagBuilderValue
{
    public DiagnosticKind Kind { get; }
    public string Code { get; }
    public string Message { get; }
    public ConstSpanValue Span { get; }
    public IReadOnlyList<(ConstSpanValue Span, string? Message, DiagnosticLabelStyle Style)> Labels { get; }
    public IReadOnlyList<(string Message, ConstSpanValue? Span)> Notes { get; }
    public IReadOnlyList<(string Message, ConstSpanValue? Span)> Helps { get; }
    public IReadOnlyList<(string Description, ConstSpanValue Span, string Replacement, SuggestionApplicability Applicability)> Suggestions { get; }

    /// <summary> Initializes a staged diagnostic builder value for a procedural macro or const hook. </summary>
    public ConstDiagBuilderValue(
        string message,
        bool isWarning,
        ConstSpanValue span,
        DiagnosticKind? kind = null,
        string? code = null,
        IReadOnlyList<(ConstSpanValue Span, string? Message, DiagnosticLabelStyle Style)>? labels = null,
        IReadOnlyList<(string Message, ConstSpanValue? Span)>? notes = null,
        IReadOnlyList<(string Message, ConstSpanValue? Span)>? helps = null,
        IReadOnlyList<(string Description, ConstSpanValue Span, string Replacement, SuggestionApplicability Applicability)>? suggestions = null)
    {
        Kind = kind ?? (isWarning ? DiagnosticKind.Warning : DiagnosticKind.Error);
        Code = code ?? (Kind switch
        {
            DiagnosticKind.Warning => "MH0607",
            DiagnosticKind.Info => "MH0609",
            _ => "MH0606"
        });
        Message = message;
        Span = span;
        Labels = labels ?? [];
        Notes = notes ?? [];
        Helps = helps ?? [];
        Suggestions = suggestions ?? [];
    }

    public bool IsWarning => Kind == DiagnosticKind.Warning;

    /// <summary> Returns a copy with an overridden diagnostic code. </summary>
    public ConstDiagBuilderValue WithCode(string code) =>
        new(Message, IsWarning, Span, Kind, code, Labels, Notes, Helps, Suggestions);

    /// <summary> Returns a copy with an appended primary or secondary label. </summary>
    public ConstDiagBuilderValue WithLabel(ConstSpanValue span, string? message, DiagnosticLabelStyle style)
    {
        var next = new List<(ConstSpanValue, string?, DiagnosticLabelStyle)>(Labels) { (span, message, style) };
        return new(Message, IsWarning, Span, Kind, Code, next, Notes, Helps, Suggestions);
    }

    /// <summary> Returns a copy with an appended contextual note. </summary>
    public ConstDiagBuilderValue WithNote(string message, ConstSpanValue? span = null)
    {
        var next = new List<(string, ConstSpanValue?)>(Notes) { (message, span) };
        return new(Message, IsWarning, Span, Kind, Code, Labels, next, Helps, Suggestions);
    }

    /// <summary> Returns a copy with an appended help message. </summary>
    public ConstDiagBuilderValue WithHelp(string message, ConstSpanValue? span = null)
    {
        var next = new List<(string, ConstSpanValue?)>(Helps) { (message, span) };
        return new(Message, IsWarning, Span, Kind, Code, Labels, Notes, next, Suggestions);
    }

    /// <summary> Returns a copy with an appended code-fix suggestion. </summary>
    public ConstDiagBuilderValue WithSuggestion(
        string description,
        ConstSpanValue span,
        string replacement,
        SuggestionApplicability applicability = SuggestionApplicability.MachineApplicable)
    {
        var next = new List<(string, ConstSpanValue, string, SuggestionApplicability)>(Suggestions)
        {
            (description, span, replacement, applicability)
        };
        return new(Message, IsWarning, Span, Kind, Code, Labels, Notes, Helps, next);
    }
}

internal sealed class ConstVal
{
    public static readonly ConstVal NoneVal = new(ConstValKind.None);
    public static readonly ConstVal UnitVal = new(ConstValKind.Unit);

    public ConstValKind Kind { get; }
    public bool BoolVal { get; }
    public BigInteger IntVal { get; }
    public double FloatVal { get; }
    public UInt128 FloatBits128 { get; }
    public uint CharVal { get; }
    public string StrVal { get; } = string.Empty;
    public Dictionary<string, ConstCell>? StructFields { get; }
    public string? TypeName { get; }
    public List<ConstCell>? Elements { get; }
    public TokenStream Tokens { get; }
    public ConstTokenTreeValue? Tree { get; }
    public ConstSpanValue? SpanVal { get; }
    public Token? IdentToken { get; }
    public TokenKind DelimiterVal { get; }
    public ConstDiagBuilderValue? DiagVal { get; }
    public ConstCell? CellRef { get; }

    /// <summary> Initializes a <see cref="ConstVal"/> sentinel with only a kind tag. </summary>
    private ConstVal(ConstValKind kind) => Kind = kind;

    /// <summary> Initializes a <see cref="ConstVal"/> with the specified kind and typed payload. </summary>
    private ConstVal(ConstValKind kind, bool b = false, BigInteger? i = null, double f = 0.0, UInt128 f128 = default, uint c = 0, string? s = null,
        Dictionary<string, ConstCell>? fields = null, string? typeName = null, List<ConstCell>? elements = null,
        TokenStream tokens = default, ConstTokenTreeValue? tree = null, ConstSpanValue? span = null,
        Token? identToken = null, TokenKind delim = TokenKind.NullToken, ConstDiagBuilderValue? diag = null, ConstCell? cellRef = null)
    {
        Kind = kind;
        BoolVal = b;
        IntVal = i ?? BigInteger.Zero;
        FloatVal = f;
        FloatBits128 = f128;
        CharVal = c;
        StrVal = s ?? string.Empty;
        StructFields = fields;
        TypeName = typeName;
        Elements = elements;
        Tokens = tokens;
        Tree = tree;
        SpanVal = span;
        IdentToken = identToken;
        DelimiterVal = delim;
        DiagVal = diag;
        CellRef = cellRef;
    }

    /// <summary> Creates a boolean compile-time value. </summary>
    public static ConstVal Bool(bool v) => new(ConstValKind.Bool, b: v);
    /// <summary> Creates an integer compile-time value. </summary>
    public static ConstVal Int(BigInteger v) => new(ConstValKind.Int, i: v);
    /// <summary> Creates a floating-point compile-time value. </summary>
    public static ConstVal Float(double v) => new(ConstValKind.Float, f: v);
    /// <summary> Creates a 128-bit IEEE-754 floating-point compile-time value preserving exact bit pattern. </summary>
    public static ConstVal Float128Bits(UInt128 bits) => new(ConstValKind.Float128, f128: bits);
    /// <summary> Creates a Unicode scalar character compile-time value. </summary>
    public static ConstVal Char(uint v) => new(ConstValKind.Char, c: v);
    /// <summary> Creates a string compile-time value. </summary>
    public static ConstVal Str(string v) => new(ConstValKind.Str, s: v);
    /// <summary> Creates a mutable struct compile-time value from its field cells. </summary>
    public static ConstVal Struct(string? typeName, Dictionary<string, ConstCell> fields) =>
        new(ConstValKind.Struct, fields: fields, typeName: typeName);
    /// <summary> Creates a mutable array compile-time value from its element cells. </summary>
    public static ConstVal Array(List<ConstCell> elements, string? typeName = null) =>
        new(ConstValKind.Array, elements: elements, typeName: typeName);
    /// <summary> Creates a tuple compile-time value from its element cells. </summary>
    public static ConstVal Tuple(List<ConstCell> elements) =>
        new(ConstValKind.Tuple, elements: elements);
    /// <summary> Creates a token-stream compile-time value. </summary>
    public static ConstVal TokenStream(TokenStream tokens) =>
        new(ConstValKind.TokenStream, tokens: tokens);
    /// <summary> Creates a token-tree compile-time value. </summary>
    public static ConstVal TokenTree(ConstTokenTreeValue tree) =>
        new(ConstValKind.TokenTree, tree: tree);
    /// <summary> Creates a macro span compile-time value. </summary>
    public static ConstVal MacroSpan(ConstSpanValue span) =>
        new(ConstValKind.MacroSpan, span: span);
    /// <summary> Creates a macro identifier compile-time value. </summary>
    public static ConstVal MacroIdent(Token token) =>
        new(ConstValKind.MacroIdent, identToken: token);
    /// <summary> Creates a macro delimiter compile-time value. </summary>
    public static ConstVal MacroDelimiter(TokenKind kind) =>
        new(ConstValKind.MacroDelimiter, delim: kind);
    /// <summary> Creates a diagnostic-builder compile-time value. </summary>
    public static ConstVal DiagnosticBuilder(ConstDiagBuilderValue diag) =>
        new(ConstValKind.DiagnosticBuilder, diag: diag);
    /// <summary> Creates a cell-reference value pointing to an existing mutable storage cell. </summary>
    public static ConstVal Ref(ConstCell cell) =>
        new(ConstValKind.CellRef, cellRef: cell);

    /// <summary> Follows one level of <see cref="ConstValKind.CellRef"/> indirection if present. </summary>
    public ConstVal Deref() => Kind == ConstValKind.CellRef && CellRef is not null ? CellRef.Value : this;

    /// <summary> Converts this evaluator value into an immutable <see cref="ConstantValue"/>, or <see cref="ConstantValue.None"/> if non-representable. </summary>
    public ConstantValue ToConstantValue()
    {
        var v = Deref();
        switch (v.Kind)
        {
            case ConstValKind.Unit: return ConstantValue.Unit;
            case ConstValKind.Bool: return ConstantValue.FromBool(v.BoolVal);
            case ConstValKind.Int: return ConstantValue.FromInt(v.IntVal);
            case ConstValKind.Float: return ConstantValue.FromFloat(v.FloatVal);
            case ConstValKind.Float128: return ConstantValue.FromFloat128Bits(v.FloatBits128);
            case ConstValKind.Char: return ConstantValue.FromChar(v.CharVal);
            case ConstValKind.Str: return ConstantValue.FromStr(v.StrVal);
            case ConstValKind.Struct when v.StructFields is not null:
                {
                    var dict = new Dictionary<string, ConstantValue>(StringComparer.Ordinal);
                    foreach (var (k, cell) in v.StructFields)
                    {
                        var cv = cell.Value.ToConstantValue();
                        if (cv.Kind == ConstantValueKind.None)
                            return ConstantValue.None;
                        dict[k] = cv;
                    }
                    return ConstantValue.FromStruct(v.TypeName, dict);
                }
            case ConstValKind.Array or ConstValKind.Tuple when v.Elements is not null:
                {
                    var elems = new List<ConstantValue>(v.Elements.Count);
                    foreach (var cell in v.Elements)
                    {
                        var cv = cell.Value.ToConstantValue();
                        if (cv.Kind == ConstantValueKind.None)
                            return ConstantValue.None;
                        elems.Add(cv);
                    }
                    return ConstantValue.FromSequence(v.Kind == ConstValKind.Tuple ? "Tuple" : "Array", elems);
                }
            default:
                return ConstantValue.None;
        }
    }

    /// <summary> Converts an immutable <see cref="ConstantValue"/> into a mutable <see cref="ConstVal"/> for evaluation. </summary>
    public static ConstVal FromConstantValue(ConstantValue cv) => cv.Kind switch
    {
        ConstantValueKind.Unit => UnitVal,
        ConstantValueKind.Bool => Bool(cv.AsBool),
        ConstantValueKind.Int => Int(cv.AsInt),
        ConstantValueKind.Float => Float(cv.AsFloat),
        ConstantValueKind.Float128 => Float128Bits(cv.AsFloat128Bits),
        ConstantValueKind.Char => Char(cv.AsChar),
        ConstantValueKind.Str => Str(cv.AsStr),
        ConstantValueKind.Aggregate when cv.AsAggregate.Fields is { } fields =>
            Struct(cv.AsAggregate.TypeName, fields.ToDictionary(kv => kv.Key, kv => new ConstCell(FromConstantValue(kv.Value)), StringComparer.Ordinal)),
        ConstantValueKind.Aggregate when cv.AsAggregate.Elements is { } elems =>
            elems.Select(e => new ConstCell(FromConstantValue(e))).ToList() is var list
                ? (cv.AsAggregate.TypeName == "Tuple" ? Tuple(list) : Array(list))
                : NoneVal,
        _ => NoneVal
    };
}

/// <summary>
/// Unified, step- and recursion-budgeted compile-time evaluator powering <c>procmacro</c>s,
/// <c>const func</c> CTFE, <c>ConstExpression</c> (<c>const { ... }</c>), constant initializers,
/// and namespace-agnostic <c>[IntrinsicConstType]</c>/<c>[IntrinsicConstFunc]</c> host dispatch.
/// </summary>
internal sealed partial class MahoConstEvaluator : IProcMacroEvaluator
{
    private readonly ResolutionContext context;
    private ResolutionContext activeContext;
    private DiagnosticsManager diagnostics;
    private MacroExpander? activeExpander;
    private readonly int maxSteps;
    private readonly int maxCallDepth;
    private bool reportErrors;

    private int remainingSteps;
    private int callDepth;
    private bool aborted;
    private SourceText? currentSource;
    private ExpansionOrigin? activeOrigin;

    /// <summary> Sets the active <see cref="MacroExpander"/> used for nested quote token cloning and intrinsic macro expansion. </summary>
    internal void SetActiveExpander(MacroExpander expander) => activeExpander = expander;

    private enum FlowControl : byte { None, Return, Break, Continue }

    private sealed class EvalEnv
    {
        public Dictionary<string, ConstCell> Locals { get; } = new(StringComparer.Ordinal);
        public Dictionary<SymbolHandle, ConstCell> Symbols { get; } = [];
        public EvalEnv? Parent { get; }
        public ConstCell? ThisCell { get; }

        /// <summary> Initializes a lexical evaluation scope with an optional parent scope and <c>this</c> receiver cell. </summary>
        public EvalEnv(EvalEnv? parent = null, ConstCell? thisCell = null)
        {
            Parent = parent;
            ThisCell = thisCell;
        }

        /// <summary> Looks up a variable cell by symbol handle or fallback name across the lexical scope chain. </summary>
        public bool TryGetCell(SymbolHandle handle, string? name, out ConstCell cell)
        {
            for (var env = this; env is not null; env = env.Parent)
            {
                if (handle != default && env.Symbols.TryGetValue(handle, out cell!))
                    return true;
                if (!string.IsNullOrEmpty(name) && env.Locals.TryGetValue(name, out cell!))
                    return true;
            }
            cell = null!;
            return false;
        }

        /// <summary> Finds the nearest enclosing <c>this</c> receiver cell in the scope chain. </summary>
        public ConstCell? FindThisCell()
        {
            for (var env = this; env is not null; env = env.Parent)
            {
                if (env.ThisCell is not null)
                    return env.ThisCell;
            }
            return null;
        }

        /// <summary> Binds a variable cell in the current scope by both symbol handle and identifier name. </summary>
        public void SetBinding(SymbolHandle handle, string name, ConstCell cell)
        {
            if (handle != default)
                Symbols[handle] = cell;
            if (!string.IsNullOrEmpty(name))
                Locals[name] = cell;
        }
    }

    /// <summary>
    /// Initializes a compile-time evaluator bound to a resolution context and step/recursion budgets.
    /// </summary>
    /// <param name="context">Resolution context providing symbols, resolved tree references, and intrinsics.</param>
    /// <param name="diagnostics">Optional diagnostic sink; defaults to <see cref="ResolutionContext.Diagnostics"/>.</param>
    /// <param name="activeExpander">Optional macro expander for quote hygiene and nested intrinsic token macros.</param>
    /// <param name="maxSteps">Maximum evaluation steps permitted per top-level evaluation.</param>
    /// <param name="maxCallDepth">Maximum nested <c>const</c> call stack depth permitted.</param>
    /// <param name="reportErrors">Whether evaluation failures such as integer overflow emit diagnostics.</param>
    public MahoConstEvaluator(
        ResolutionContext context,
        DiagnosticsManager? diagnostics = null,
        MacroExpander? activeExpander = null,
        int maxSteps = 100_000,
        int maxCallDepth = 256,
        bool reportErrors = true)
    {
        this.context = context;
        this.activeContext = context;
        this.diagnostics = diagnostics ?? context.Diagnostics;
        this.activeExpander = activeExpander;
        this.maxSteps = maxSteps;
        this.maxCallDepth = maxCallDepth;
        this.reportErrors = reportErrors;
    }

    /// <summary>
    /// Evaluates a constant expression under an empty environment and returns the resulting <see cref="ConstantValue"/>.
    /// </summary>
    /// <param name="expr">The expression AST node to evaluate.</param>
    /// <returns>The evaluated constant value, or <see cref="ConstantValue.None"/> if evaluation failed or aborted.</returns>
    public ConstantValue EvaluateExpression(Expression expr)
    {
        ResetBudget();
        var env = new EvalEnv();
        var val = EvalExpr(expr, env, out _);
        return aborted ? ConstantValue.None : val.ToConstantValue();
    }

    /// <summary>
    /// Executes a procedural macro with raw argument token streams and returns its emitted replacement tokens.
    /// </summary>
    /// <param name="procMacro">The procedural macro declaration to execute.</param>
    /// <param name="arguments">Argument token streams passed to the procedural macro parameters.</param>
    /// <param name="origin">Expansion origin metadata providing call-site and definition-site spans.</param>
    /// <param name="callSource">Source buffer of the macro invocation site.</param>
    /// <param name="diagSink">Diagnostic sink receiving macro-emitted and evaluator errors.</param>
    /// <returns>The generated token stream, or <c>null</c> if execution aborted or did not yield a <c>TokenStream</c>.</returns>
    public TokenStream? EvaluateProcMacro(
        ProcMacroDeclaration procMacro,
        IReadOnlyList<TokenStream> arguments,
        ExpansionOrigin origin,
        SourceText callSource,
        DiagnosticsManager diagSink)
    {
        var prevDiagnostics = diagnostics;
        diagnostics = diagSink;
        try
        {
            ResetBudget();
            activeOrigin = origin;
            currentSource = procMacro.GetSource() ?? callSource;

            var (resolvedSymbol, ownerCtx) = FindProcMacroSymbolWithContext(procMacro);
            var prevActiveContext = activeContext;
            activeContext = ownerCtx;
            try
            {
                var effectiveDecl = resolvedSymbol?.Syntax ?? procMacro;
                currentSource = effectiveDecl.GetSource() ?? callSource;
                var env = new EvalEnv();

                if (effectiveDecl.MacroKind == ProcMacroKind.Attribute && effectiveDecl.Parameters.Count == 1 && arguments.Count == 2)
                {
                    BindProcParam(env, effectiveDecl, resolvedSymbol, 0, arguments[1]);
                }
                else
                {
                    for (int i = 0; i < effectiveDecl.Parameters.Count; i++)
                    {
                        var argTokens = i < arguments.Count ? arguments[i] : TokenStream.Empty;
                        BindProcParam(env, effectiveDecl, resolvedSymbol, i, argTokens);
                    }
                }

                ConstVal result = EvaluateBody(effectiveDecl.Body, env);
                if (aborted)
                    return null;

                var unwrapped = result.Deref();
                return unwrapped.Kind == ConstValKind.TokenStream ? unwrapped.Tokens : null;
            }
            finally
            {
                activeContext = prevActiveContext;
            }
        }
        finally
        {
            diagnostics = prevDiagnostics;
        }
    }

    /// <summary> Resolves the <see cref="ProcMacroSymbol"/> matching a procedural macro AST declaration across current and referenced projects. </summary>
    private (ProcMacroSymbol? Symbol, ResolutionContext Owner) FindProcMacroSymbolWithContext(ProcMacroDeclaration decl)
    {
        foreach (var sym in context.ProcMacroSymbols)
        {
            if (ReferenceEquals(sym.Syntax, decl))
                return (sym, context);
        }
        foreach (var proj in context.ReferencedProjects)
        {
            foreach (var sym in proj.ProcMacroSymbols)
            {
                if (ReferenceEquals(sym.Syntax, decl))
                    return (sym, proj);
            }
        }
        // Phase-1 re-parsed syntax trees allocate fresh ProcMacroDeclaration instances with identical kind/name/span.
        foreach (var sym in context.ProcMacroSymbols)
        {
            if (sym.MacroKind == decl.MacroKind &&
                sym.Syntax.Name.Span.Start == decl.Name.Span.Start &&
                sym.Syntax.Name.Span.Length == decl.Name.Span.Length &&
                sym.Name.MatchesText(decl.Name.AsSpan()))
                return (sym, context);
        }
        foreach (var proj in context.ReferencedProjects)
        {
            foreach (var sym in proj.ProcMacroSymbols)
            {
                if (sym.MacroKind == decl.MacroKind &&
                    sym.Syntax.Name.Span.Start == decl.Name.Span.Start &&
                    sym.Syntax.Name.Span.Length == decl.Name.Span.Length &&
                    sym.Name.MatchesText(decl.Name.AsSpan()))
                    return (sym, proj);
            }
        }
        return (null, context);
    }

    /// <summary> Binds one procedural macro parameter in <paramref name="env"/> as a <c>TokenStream</c> cell. </summary>
    private static void BindProcParam(EvalEnv env, ProcMacroDeclaration decl, ProcMacroSymbol? sym, int idx, TokenStream argTokens)
    {
        string paramName = decl.Parameters[idx].Declarator.Identifier.ToString() ?? $"arg{idx}";
        SymbolHandle handle = sym is not null && idx < sym.Parameters.Count ? sym.Parameters[idx] : default;
        env.SetBinding(handle, paramName, new ConstCell(ConstVal.TokenStream(argTokens)));
    }

    /// <summary> Resets step budget, call depth, and abort state prior to a fresh top-level evaluation. </summary>
    private void ResetBudget()
    {
        remainingSteps = maxSteps;
        callDepth = 0;
        aborted = false;
    }

    /// <summary> Consumes one execution step, aborting with a diagnostic if the step budget is exhausted. </summary>
    private bool Step(SyntaxNode? node = null)
    {
        if (aborted)
            return false;

        if (--remainingSteps <= 0)
        {
            aborted = true;
            diagnostics.ReportInvalidConstExpression(
                node?.GetSpan() ?? default,
                $"compile-time evaluation exceeded step limit ({maxSteps})",
                node?.GetSource() ?? currentSource);
            return false;
        }

        return true;
    }

    /// <summary> Evaluates a function block or lambda body in <paramref name="env"/>. </summary>
    private ConstVal EvaluateBody(FunctionBody body, EvalEnv env)
    {
        FlowControl flow = FlowControl.None;
        ConstVal val = body switch
        {
            FunctionBlockBody block => EvalBlockLocals(block.Locals, null, env, out flow),
            FunctionLambdaBody lambda => EvalLocal(lambda.Statement, env, out flow),
            _ => ConstVal.NoneVal
        };
        return flow == FlowControl.Return ? val : (val.Kind == ConstValKind.None ? ConstVal.UnitVal : val);
    }

    /// <summary> Evaluates a sequence of block statements and an optional trailing expression in <paramref name="env"/>. </summary>
    private ConstVal EvalBlockLocals(IReadOnlyList<Local> locals, Expression? finalExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        ConstVal last = ConstVal.UnitVal;

        foreach (var local in locals)
        {
            if (!Step(local))
                return ConstVal.NoneVal;

            last = EvalLocal(local, env, out flow);
            if (aborted || flow != FlowControl.None)
                return last;
        }

        if (finalExpr is not null)
        {
            var f = EvalExpr(finalExpr, env, out flow);
            return f;
        }

        return last;
    }

    /// <summary> Evaluates a single local statement or declaration and updates control-flow status. </summary>
    private ConstVal EvalLocal(Local local, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        switch (local)
        {
            case LocalVariableDeclarationStatement varDecl:
                {
                    ConstVal initVal = varDecl.Declaration.Declarator.Initializer is { } init
                        ? EvalExpr(init.Initializer, env, out flow).Deref()
                        : ConstVal.UnitVal;
                    if (aborted || flow != FlowControl.None)
                        return initVal;

                    var symHandle = context.ResolvedTree.TryGetReference(varDecl.Declaration, out var h) ? h : default;
                    string name = varDecl.Declaration.Declarator.Identifier.ToString() ?? "";
                    env.SetBinding(symHandle, name, new ConstCell(initVal));
                    return ConstVal.UnitVal;
                }

            case LocalConstantDeclaration constDecl:
                {
                    if (constDecl.Declaration.Value is not { } constValExpr)
                        return ConstVal.UnitVal;
                    var initVal = EvalExpr(constValExpr, env, out flow).Deref();
                    if (aborted || flow != FlowControl.None)
                        return initVal;

                    var symHandle = context.ResolvedTree.TryGetReference(constDecl.Declaration, out var h) ? h : default;
                    string name = constDecl.Declaration.Identifier.ToString() ?? "";
                    env.SetBinding(symHandle, name, new ConstCell(initVal));
                    return ConstVal.UnitVal;
                }

            case LocalReturnStatement retStmt:
                {
                    ConstVal retVal = retStmt.Statement.Expression is { } re
                        ? EvalExpr(re, env, out _).Deref()
                        : ConstVal.UnitVal;
                    flow = FlowControl.Return;
                    return retVal;
                }

            case LocalExpressionStatement exprStmt:
                {
                    if (exprStmt.Expression is NamedExpression { Identifier.MatchingKind: MatchingKeywordKind.Break })
                    {
                        flow = FlowControl.Break;
                        return ConstVal.UnitVal;
                    }
                    var v = EvalExpr(exprStmt.Expression, env, out flow);
                    if (exprStmt.IsFinalExpression && !aborted)
                        return v.Deref();
                    return v;
                }
        }

        return ConstVal.UnitVal;
    }

    /// <summary> Evaluates an expression AST node at compile time. </summary>
    private ConstVal EvalExpr(Expression expr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        if (!Step(expr))
            return ConstVal.NoneVal;

        switch (expr)
        {
            case LiteralExpression lit:
                return ConstVal.FromConstantValue(EvaluateLiteralScalar(lit));

            case ParenthesizedExpression paren:
                return EvalExpr(paren.Expression, env, out flow);

            case ConstExpression constExpr:
                {
                    bool prevReport = reportErrors;
                    reportErrors = true;
                    try { return EvalBlockLocals(constExpr.Body.Locals, constExpr.Body.FinalExpression, new EvalEnv(env), out flow).Deref(); }
                    finally { reportErrors = prevReport; }
                }

            case BlockExpression blockExpr:
                return EvalBlockLocals(blockExpr.Locals, blockExpr.FinalExpression, new EvalEnv(env), out flow);

            case NamedExpression named:
                return EvalNamed(named, env);

            case UnaryExpression unary:
                return EvalUnary(unary, env, out flow);

            case BinaryExpression bin:
                return EvalBinary(bin, env, out flow);

            case AssignmentExpression assign:
                return EvalAssignment(assign, env, out flow);

            case IfExpression ifExpr:
                return EvalIf(ifExpr, env, out flow);

            case WhileExpression whileExpr:
                return EvalWhile(whileExpr, env, out flow);

            case ForExpression forExpr:
                return EvalFor(forExpr, env, out flow);

            case MatchExpression matchExpr:
                return EvalMatch(matchExpr, env, out flow);

            case TupleExpression tuple:
                {
                    var items = new List<ConstCell>(tuple.Arguments.Count);
                    foreach (var a in tuple.Arguments)
                    {
                        items.Add(new ConstCell(EvalExpr(a, env, out flow).Deref()));
                        if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
                    }
                    return ConstVal.Tuple(items);
                }

            case ArrayCreationExpression arrCreate:
                return EvalArrayCreation(arrCreate, env, out flow);

            case CollectionExpression col:
                {
                    var items = new List<ConstCell>(col.Expressions.Count);
                    foreach (var e in col.Expressions)
                    {
                        items.Add(new ConstCell(EvalExpr(e, env, out flow).Deref()));
                        if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
                    }
                    return ConstVal.Array(items);
                }

            case ObjectInitializerExpression objInit:
                return EvalStructInitializer(objInit, objInit.Type.ToString() ?? string.Empty, objInit.Initializer, env, out flow);

            case VariantCreationExpression variantCreate:
                return EvalStructInitializer(variantCreate, variantCreate.Target.ToString() ?? string.Empty, variantCreate.Initializer, env, out flow);

            case ConstructorCallExpression ctorCall:
                return EvalConstructorCall(ctorCall, env, out flow);

            case MemberAccessExpression access:
                return EvalMemberAccess(access, env, out flow);

            case IndexExpression indexExpr:
                return EvalIndex(indexExpr, env, out flow);

            case GenericIndexExpression genIndexExpr:
                return EvalGenericIndex(genIndexExpr, env, out flow);

            case PackIndexExpression packIndexExpr:
                return EvalPackIndex(packIndexExpr, env, out flow);

            case CallExpression call:
                return EvalCall(call, env, out flow);

            case MacroInvocationExpression macroInv:
                return EvalMacroInvocation(macroInv, env, out flow);

            case DefaultExpression defExpr:
                return EvalDefault(defExpr);

            default:
                return ConstVal.NoneVal;
        }
    }

    /// <summary> Evaluates an identifier or literal keyword expression, consulting locals, <c>this</c>, and constant symbols. </summary>
    private ConstVal EvalNamed(NamedExpression named, EvalEnv env)
    {
        if (named.Identifier.MatchingKind is MatchingKeywordKind.True) return ConstVal.Bool(true);
        if (named.Identifier.MatchingKind is MatchingKeywordKind.False) return ConstVal.Bool(false);
        if (named.Identifier.MatchingKind is MatchingKeywordKind.This)
            return env.FindThisCell() is { } tc ? tc.Value : ConstVal.NoneVal;

        string varName = named.Identifier.Value;
        activeContext.ResolvedTree.TryGetReference(named, out var handle);

        if (env.TryGetCell(handle, varName, out var cell))
            return cell.Value;

        if (handle != default)
        {
            var sym = activeContext.GetSymbol(handle);
            switch (sym)
            {
                case ConstantSymbol constSym:
                    if (constSym.Value.Kind != ConstantValueKind.None)
                        return ConstVal.FromConstantValue(constSym.Value);
                    if (constSym.Syntax?.Value is { } valExpr)
                    {
                        var computed = EvalExpr(valExpr, new EvalEnv(), out _).Deref();
                        var cv = computed.ToConstantValue();
                        if (cv.Kind != ConstantValueKind.None)
                            constSym.Value = cv;
                        return computed;
                    }
                    break;

                case FieldSymbol fldSym when fldSym.Flags.HasFlag(VariableFlags.Const) && fldSym.Syntax?.Declarator.Initializer?.Initializer is { } fi:
                    return EvalExpr(fi, new EvalEnv(), out _).Deref();

                case GlobalVariableSymbol globSym when globSym.Flags.HasFlag(VariableFlags.Const) && globSym.Syntax?.Declarator.Initializer?.Initializer is { } gi:
                    return EvalExpr(gi, new EvalEnv(), out _).Deref();

                case GenericParameterSymbol gpSym when gpSym.Syntax?.DefaultType is ConstGenericArgument cga:
                    return EvalExpr(cga.Expression, new EvalEnv(), out _).Deref();

                case GenericParameterSymbol gpSym when gpSym.Syntax?.DefaultType is LiteralGenericArgument lga:
                    return ConstVal.FromConstantValue(EvaluateLiteralScalar(lga.Expression));
            }
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Resolves an assignable expression to its underlying mutable <see cref="ConstCell"/>, or <c>null</c> if non-addressable. </summary>
    private ConstCell? EvalLValueCell(Expression lhs, EvalEnv env)
    {
        switch (lhs)
        {
            case NamedExpression named:
                {
                    if (named.Identifier.MatchingKind is MatchingKeywordKind.This)
                        return env.FindThisCell();

                    activeContext.ResolvedTree.TryGetReference(named, out var handle);
                    return env.TryGetCell(handle, named.Identifier.Value, out var cell) ? cell : null;
                }

            case ParenthesizedExpression paren:
                return EvalLValueCell(paren.Expression, env);

            case MemberAccessExpression access:
                {
                    var targetCell = EvalLValueCell(access.Expression, env);
                    if (targetCell is null)
                    {
                        var val = EvalExpr(access.Expression, env, out _);
                        targetCell = val.Kind == ConstValKind.CellRef && val.CellRef is not null
                            ? val.CellRef
                            : new ConstCell(val.Deref());
                    }

                    if (!TryAdvanceConstCellThroughArrowHops(access, ref targetCell, out _))
                        return null;

                    var target = targetCell.Value.Deref();
                    if (target.Kind == ConstValKind.Struct && target.StructFields is { } fields)
                    {
                        string fieldName = access.Identifier.Value;
                        if (!fields.TryGetValue(fieldName, out var fc))
                        {
                            fc = new ConstCell(ConstVal.UnitVal);
                            fields[fieldName] = fc;
                        }
                        return fc;
                    }
                    if (target.Kind is ConstValKind.Tuple && target.Elements is { } tupElems &&
                        context.ResolvedTree.TryGetTupleElementAccess(access, out int resolvedTupIdx) &&
                        resolvedTupIdx >= 0 && resolvedTupIdx < tupElems.Count)
                    {
                        return tupElems[resolvedTupIdx];
                    }
                    if (target.Kind is ConstValKind.Tuple or ConstValKind.Array && target.Elements is { } elems &&
                        int.TryParse(access.Identifier.Value, out int tupIdx) && tupIdx >= 0 && tupIdx < elems.Count)
                    {
                        return elems[tupIdx];
                    }
                    return null;
                }

            case IndexExpression indexExpr when indexExpr.Arguments.Count == 1:
                {
                    var target = (EvalLValueCell(indexExpr.Expression, env)?.Value ?? EvalExpr(indexExpr.Expression, env, out _)).Deref();
                    var idxVal = EvalExpr(indexExpr.Arguments[0], env, out _).Deref();
                    if (target.Kind is ConstValKind.Array or ConstValKind.Tuple && target.Elements is { } elems && idxVal.Kind == ConstValKind.Int)
                    {
                        if (idxVal.IntVal >= 0 && idxVal.IntVal < elems.Count)
                            return elems[(int)idxVal.IntVal];

                        aborted = true;
                        diagnostics.ReportInvalidConstExpression(
                            indexExpr.GetSpan() ?? default,
                            $"index {idxVal.IntVal} is out of bounds for length {elems.Count}",
                            indexExpr.GetSource() ?? currentSource);
                    }
                    return null;
                }

            case GenericIndexExpression genIdx when genIdx.Arguments.Count == 1 && genIdx.Arguments[0] is LiteralGenericArgument litArg:
                {
                    var target = (EvalLValueCell(genIdx.Expression, env)?.Value ?? EvalExpr(genIdx.Expression, env, out _)).Deref();
                    if (target.Kind == ConstValKind.Tuple && target.Elements is { } elems &&
                        int.TryParse(litArg.Expression.Literal.ValueWithoutSuffix, out int tupIdx) &&
                        tupIdx >= 0 && tupIdx < elems.Count)
                    {
                        return elems[tupIdx];
                    }
                    return null;
                }

            case PackIndexExpression packIdx when packIdx.Expression is MemberAccessExpression mae:
                {
                    var target = (EvalLValueCell(mae.Expression, env)?.Value ?? EvalExpr(mae.Expression, env, out _)).Deref();
                    var idxVal = EvalExpr(packIdx.IndexExpression, env, out _).Deref();
                    if (target.Kind == ConstValKind.Tuple && target.Elements is { } elems && idxVal.Kind == ConstValKind.Int &&
                        idxVal.IntVal >= 0 && idxVal.IntVal < elems.Count)
                    {
                        return elems[(int)idxVal.IntVal];
                    }
                    return null;
                }
        }

        return null;
    }

    /// <summary> Evaluates a simple or compound assignment expression against an addressable target cell. </summary>
    private ConstVal EvalAssignment(AssignmentExpression assign, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var rhs = EvalExpr(assign.RhsExpression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || rhs.Kind == ConstValKind.None)
            return ConstVal.NoneVal;

        if (assign.EqualsOperator.Kind == TokenKind.Equals &&
            context.ResolvedTree.TryGetGenericIndexOperator(assign.LhsExpression, out var genSetInfo) &&
            genSetInfo.IsSetter)
        {
            Expression? recvExpr = assign.LhsExpression switch
            {
                GenericIndexExpression gi => gi.Expression,
                MemberAccessExpression mae => mae.Expression,
                _ => null
            };
            ConstCell? recvCell = recvExpr is not null
                ? EvalLValueCell(recvExpr, env)
                : (assign.LhsExpression is GenericNameExpression gNamed &&
                   context.ResolvedTree.TryGetReference(gNamed, out var valH) &&
                   env.TryGetCell(valH, gNamed.Identifier.Value, out var namedCell)
                    ? namedCell
                    : null);
            if (recvCell is not null &&
                (genSetInfo.Method.Flags.HasFlag(FunctionFlags.Const) || genSetInfo.Method.IntrinsicConstSignature is not null))
            {
                InvokeResolvedCallable(genSetInfo.Method, recvCell, [rhs], assign, out flow);
                return ConstVal.UnitVal;
            }
            return ConstVal.NoneVal;
        }

        var cell = EvalLValueCell(assign.LhsExpression, env);
        if (cell is null)
            return ConstVal.NoneVal;

        TokenKind op = assign.EqualsOperator.Kind;
        if (op == TokenKind.Equals)
        {
            cell.Value = rhs;
            return ConstVal.UnitVal;
        }

        TokenKind? binOp = op switch
        {
            TokenKind.PlusEquals => TokenKind.Plus,
            TokenKind.MinusEquals => TokenKind.Minus,
            TokenKind.AsteriskEquals => TokenKind.Asterisk,
            TokenKind.ForwardSlashEquals => TokenKind.ForwardSlash,
            TokenKind.PercentageEquals => TokenKind.Percentage,
            TokenKind.AmpersandEquals => TokenKind.Ampersand,
            TokenKind.VerticalBarEquals => TokenKind.VerticalBar,
            TokenKind.CaretEquals => TokenKind.Caret,
            TokenKind.LessThanLessThanEquals => TokenKind.LessThanLessThanSigns,
            TokenKind.GreaterThanGreaterThanEquals => TokenKind.GreaterThanGreaterThanSigns,
            _ => null
        };

        if (binOp is null)
            return ConstVal.NoneVal;

        var updated = ApplyBinaryOp(binOp.Value, cell.Value.Deref(), rhs, assign, context.GetExpressionType(assign.LhsExpression));
        if (updated.Kind == ConstValKind.None && !aborted)
        {
            if (TryInvokeResolvedOperator(assign, cell, cell.Value.Deref(), rhs, out var overloadedUpdated, out flow))
            {
                if (aborted || flow != FlowControl.None)
                    return ConstVal.NoneVal;
                // Explicit *Assignment operator methods mutate `cell` in-place via `this mut&` and return Unit.
                if (overloadedUpdated.Kind == ConstValKind.Unit)
                    return ConstVal.UnitVal;
                updated = overloadedUpdated;
            }
        }

        if (aborted || flow != FlowControl.None || updated.Kind == ConstValKind.None)
            return ConstVal.NoneVal;

        cell.Value = updated;
        return ConstVal.UnitVal;
    }

    /// <summary> Evaluates a unary prefix or postfix expression, including address-of, dereference, increment/decrement, and operator overloads. </summary>
    private ConstVal EvalUnary(UnaryExpression unary, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var op = unary.OperatorToken.Kind;

        if (op == TokenKind.Ampersand)
        {
            var cell = EvalLValueCell(unary.Operand, env);
            if (cell is not null)
                return ConstVal.Ref(cell);
            var tmp = EvalExpr(unary.Operand, env, out flow).Deref();
            return ConstVal.Ref(new ConstCell(tmp));
        }

        if (op == TokenKind.Asterisk)
        {
            return EvalExpr(unary.Operand, env, out flow).Deref();
        }

        var operand = EvalExpr(unary.Operand, env, out flow).Deref();
        if (operand.Kind == ConstValKind.None) return ConstVal.NoneVal;

        switch (op)
        {
            case TokenKind.Minus when operand.Kind == ConstValKind.Int:
                {
                    var neg = -operand.IntVal;
                    if (!CheckFixedWidthIntRange(neg, context.GetExpressionType(unary), unary.OperatorToken.Span, unary.GetSource()))
                        return ConstVal.NoneVal;
                    return ConstVal.Int(neg);
                }
            case TokenKind.Minus when operand.Kind == ConstValKind.Float:
                return ConstVal.Float(-operand.FloatVal);
            case TokenKind.Plus when operand.Kind is ConstValKind.Int or ConstValKind.Float:
                return operand;
            case TokenKind.ExclamationMark when operand.Kind == ConstValKind.Bool:
                return ConstVal.Bool(!operand.BoolVal);
            case TokenKind.Tilde when operand.Kind == ConstValKind.Int:
                return ConstVal.Int(~operand.IntVal);
        }

        if (TryInvokeResolvedOperator(unary, EvalLValueCell(unary.Operand, env), operand, null, out var overloadedUnary, out flow))
            return overloadedUnary;

        return ConstVal.NoneVal;
    }

    /// <summary> Evaluates a binary expression with short-circuiting logical operators, scalar folding, or overloaded operator dispatch. </summary>
    private ConstVal EvalBinary(BinaryExpression bin, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var op = bin.OperatorToken.Kind;

        if (op == TokenKind.AmpersandAmpersand)
        {
            var l = EvalExpr(bin.LeftExpression, env, out flow).Deref();
            if (l.Kind == ConstValKind.Bool && !l.BoolVal) return ConstVal.Bool(false);
            if (l.Kind == ConstValKind.Bool && l.BoolVal) return EvalExpr(bin.RightExpression, env, out flow).Deref();
            return ConstVal.NoneVal;
        }

        if (op == TokenKind.VerticalBarVerticalBar)
        {
            var l = EvalExpr(bin.LeftExpression, env, out flow).Deref();
            if (l.Kind == ConstValKind.Bool && l.BoolVal) return ConstVal.Bool(true);
            if (l.Kind == ConstValKind.Bool && !l.BoolVal) return EvalExpr(bin.RightExpression, env, out flow).Deref();
            return ConstVal.NoneVal;
        }

        var left = EvalExpr(bin.LeftExpression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || left.Kind == ConstValKind.None)
            return ConstVal.NoneVal;

        var right = EvalExpr(bin.RightExpression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || right.Kind == ConstValKind.None)
            return ConstVal.NoneVal;

        var scalarResult = ApplyBinaryOp(op, left, right, bin, context.GetExpressionType(bin));
        if (scalarResult.Kind != ConstValKind.None || aborted)
            return scalarResult;

        return TryInvokeResolvedOperator(bin, EvalLValueCell(bin.LeftExpression, env), left, right, out var overloadedBin, out flow)
            ? overloadedBin
            : ConstVal.NoneVal;
    }

    /// <summary> Applies a built-in binary operator to scalar or token-stream operands, checking division by zero and fixed-width integer range. </summary>
    private ConstVal ApplyBinaryOp(TokenKind op, ConstVal left, ConstVal right, SyntaxNode site, TypeRef? resultType)
    {
        if (left.Kind == ConstValKind.Int && right.Kind == ConstValKind.Int)
        {
            var li = left.IntVal;
            var ri = right.IntVal;
            if ((op is TokenKind.ForwardSlash or TokenKind.Percentage) && ri == 0)
            {
                aborted = true;
                diagnostics.ReportConstDivisionByZero(site.GetSpan() ?? default, site.GetSource() ?? currentSource);
                return ConstVal.NoneVal;
            }

            switch (op)
            {
                case TokenKind.EqualsEquals: return ConstVal.Bool(li == ri);
                case TokenKind.ExclamationEquals: return ConstVal.Bool(li != ri);
                case TokenKind.LessThanSign: return ConstVal.Bool(li < ri);
                case TokenKind.LessThanEquals: return ConstVal.Bool(li <= ri);
                case TokenKind.GreaterThanSign: return ConstVal.Bool(li > ri);
                case TokenKind.GreaterThanEquals: return ConstVal.Bool(li >= ri);
            }

            BigInteger? arith = op switch
            {
                TokenKind.Plus => li + ri,
                TokenKind.Minus => li - ri,
                TokenKind.Asterisk => li * ri,
                TokenKind.ForwardSlash => li / ri,
                TokenKind.Percentage => li % ri,
                TokenKind.Ampersand => li & ri,
                TokenKind.VerticalBar => li | ri,
                TokenKind.Caret => li ^ ri,
                TokenKind.LessThanLessThanSigns => li << (int)ri,
                TokenKind.GreaterThanGreaterThanSigns => li >> (int)ri,
                _ => null
            };
            if (arith is { } res)
            {
                if (!CheckFixedWidthIntRange(res, resultType, site.GetSpan() ?? default, site.GetSource()))
                    return ConstVal.NoneVal;
                return ConstVal.Int(res);
            }
        }

        if (left.Kind == ConstValKind.Float && right.Kind == ConstValKind.Float)
        {
            var lf = left.FloatVal;
            var rf = right.FloatVal;
            if ((op is TokenKind.ForwardSlash or TokenKind.Percentage) && rf == 0.0)
            {
                aborted = true;
                diagnostics.ReportConstDivisionByZero(site.GetSpan() ?? default, site.GetSource() ?? currentSource);
                return ConstVal.NoneVal;
            }
            return op switch
            {
                TokenKind.Plus => ConstVal.Float(lf + rf),
                TokenKind.Minus => ConstVal.Float(lf - rf),
                TokenKind.Asterisk => ConstVal.Float(lf * rf),
                TokenKind.ForwardSlash => ConstVal.Float(lf / rf),
                TokenKind.Percentage => ConstVal.Float(lf % rf),
                TokenKind.EqualsEquals => ConstVal.Bool(lf == rf),
                TokenKind.ExclamationEquals => ConstVal.Bool(lf != rf),
                TokenKind.LessThanSign => ConstVal.Bool(lf < rf),
                TokenKind.LessThanEquals => ConstVal.Bool(lf <= rf),
                TokenKind.GreaterThanSign => ConstVal.Bool(lf > rf),
                TokenKind.GreaterThanEquals => ConstVal.Bool(lf >= rf),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.Bool && right.Kind == ConstValKind.Bool)
        {
            return op switch
            {
                TokenKind.EqualsEquals => ConstVal.Bool(left.BoolVal == right.BoolVal),
                TokenKind.ExclamationEquals => ConstVal.Bool(left.BoolVal != right.BoolVal),
                TokenKind.Ampersand => ConstVal.Bool(left.BoolVal & right.BoolVal),
                TokenKind.VerticalBar => ConstVal.Bool(left.BoolVal | right.BoolVal),
                TokenKind.Caret => ConstVal.Bool(left.BoolVal ^ right.BoolVal),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.Char && right.Kind == ConstValKind.Char)
        {
            return op switch
            {
                TokenKind.EqualsEquals => ConstVal.Bool(left.CharVal == right.CharVal),
                TokenKind.ExclamationEquals => ConstVal.Bool(left.CharVal != right.CharVal),
                TokenKind.LessThanSign => ConstVal.Bool(left.CharVal < right.CharVal),
                TokenKind.LessThanEquals => ConstVal.Bool(left.CharVal <= right.CharVal),
                TokenKind.GreaterThanSign => ConstVal.Bool(left.CharVal > right.CharVal),
                TokenKind.GreaterThanEquals => ConstVal.Bool(left.CharVal >= right.CharVal),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.Str && right.Kind == ConstValKind.Str)
        {
            return op switch
            {
                TokenKind.Plus => ConstVal.Str(left.StrVal + right.StrVal),
                TokenKind.EqualsEquals => ConstVal.Bool(string.Equals(left.StrVal, right.StrVal, StringComparison.Ordinal)),
                TokenKind.ExclamationEquals => ConstVal.Bool(!string.Equals(left.StrVal, right.StrVal, StringComparison.Ordinal)),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.TokenStream && right.Kind == ConstValKind.TokenStream && op == TokenKind.Plus)
            return ConstVal.TokenStream(left.Tokens.Concat(right.Tokens));

        if (left.Kind == ConstValKind.MacroDelimiter && right.Kind == ConstValKind.MacroDelimiter)
        {
            return op switch
            {
                TokenKind.EqualsEquals => ConstVal.Bool(left.DelimiterVal == right.DelimiterVal),
                TokenKind.ExclamationEquals => ConstVal.Bool(left.DelimiterVal != right.DelimiterVal),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.MacroIdent && right.Kind == ConstValKind.MacroIdent)
        {
            return op switch
            {
                TokenKind.EqualsEquals => ConstVal.Bool(string.Equals(left.IdentToken?.Value, right.IdentToken?.Value, StringComparison.Ordinal)),
                TokenKind.ExclamationEquals => ConstVal.Bool(!string.Equals(left.IdentToken?.Value, right.IdentToken?.Value, StringComparison.Ordinal)),
                _ => ConstVal.NoneVal
            };
        }

        if (left.Kind == ConstValKind.MacroSpan && right.Kind == ConstValKind.MacroSpan &&
            left.SpanVal is { } ls && right.SpanVal is { } rs)
        {
            return op switch
            {
                TokenKind.EqualsEquals => ConstVal.Bool(ls == rs),
                TokenKind.ExclamationEquals => ConstVal.Bool(ls != rs),
                _ => ConstVal.NoneVal
            };
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Verifies that an integer result fits within the resolved fixed-width intrinsic integer type, aborting on overflow. </summary>
    private bool CheckFixedWidthIntRange(BigInteger value, TypeRef? targetType, TextSpan span, SourceText? source)
    {
        if (targetType is not { IsResolved: true } tr || tr.IsLiteral || tr.Handle is not { } handle)
            return true;

        var unwrapped = context.UnwrapAlias(handle);
        if (!context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intKind))
            return true;

        bool ok = intKind switch
        {
            IntrinsicTypeKind.Int8 => value >= sbyte.MinValue && value <= sbyte.MaxValue,
            IntrinsicTypeKind.UInt8 => value >= 0 && value <= byte.MaxValue,
            IntrinsicTypeKind.Int16 => value >= short.MinValue && value <= short.MaxValue,
            IntrinsicTypeKind.UInt16 => value >= 0 && value <= ushort.MaxValue,
            IntrinsicTypeKind.Int32 => value >= int.MinValue && value <= int.MaxValue,
            IntrinsicTypeKind.UInt32 => value >= 0 && value <= uint.MaxValue,
            IntrinsicTypeKind.Int64 or IntrinsicTypeKind.NInt => value >= long.MinValue && value <= long.MaxValue,
            IntrinsicTypeKind.UInt64 or IntrinsicTypeKind.NUInt => value >= 0 && value <= ulong.MaxValue,
            IntrinsicTypeKind.Int128 => value >= (BigInteger)Int128.MinValue && value <= (BigInteger)Int128.MaxValue,
            IntrinsicTypeKind.UInt128 => value >= 0 && value <= (BigInteger)UInt128.MaxValue,
            _ => true
        };

        if (!ok)
        {
            aborted = true;
            if (reportErrors)
            {
                diagnostics.ReportInvalidConstExpression(
                    span,
                    $"integer overflow in 'const' evaluation: value {value} does not fit in '{KnownIntrinsics.GetIntrinsicTypeName(intKind)}'",
                    source ?? currentSource);
            }
        }

        return ok;
    }

    /// <summary> Evaluates an <c>if</c> expression (with optional declaration) and executes the matching branch. </summary>
    private ConstVal EvalIf(IfExpression ifExpr, EvalEnv env, out FlowControl flow)
    {
        var ifScope = new EvalEnv(env);
        if (ifExpr.Declaration is { } decl && decl.Declarator.Initializer is { } init)
        {
            var iv = EvalExpr(init.Initializer, ifScope, out flow).Deref();
            if (aborted || flow != FlowControl.None) return iv;
            var h = activeContext.ResolvedTree.TryGetReference(decl, out var symH) ? symH : default;
            ifScope.SetBinding(h, decl.Declarator.Identifier.ToString() ?? "", new ConstCell(iv));
        }

        var cond = EvalExpr(ifExpr.Condition, ifScope, out flow).Deref();
        if (aborted || flow != FlowControl.None || cond.Kind != ConstValKind.Bool)
            return ConstVal.NoneVal;

        if (cond.BoolVal)
            return EvalExpr(ifExpr.ThenExpression, ifScope, out flow);

        return ifExpr.ElseExpression is { } elseExpr
            ? EvalExpr(elseExpr.Expression, ifScope, out flow)
            : ConstVal.UnitVal;
    }

    /// <summary> Evaluates a <c>while</c> loop expression within the step budget until its condition is false or control breaks/returns. </summary>
    private ConstVal EvalWhile(WhileExpression whileExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var loopScope = new EvalEnv(env);
        if (whileExpr.Declaration is { } decl && decl.Declarator.Initializer is { } init)
        {
            var iv = EvalExpr(init.Initializer, loopScope, out flow).Deref();
            if (aborted || flow != FlowControl.None) return iv;
            var h = activeContext.ResolvedTree.TryGetReference(decl, out var symH) ? symH : default;
            loopScope.SetBinding(h, decl.Declarator.Identifier.ToString() ?? "", new ConstCell(iv));
        }

        while (Step(whileExpr))
        {
            var cond = EvalExpr(whileExpr.Condition, loopScope, out flow).Deref();
            if (aborted || flow != FlowControl.None || cond.Kind != ConstValKind.Bool)
                return ConstVal.NoneVal;
            if (!cond.BoolVal)
                break;

            var bodyVal = EvalExpr(whileExpr.Body, loopScope, out var bodyFlow);
            if (aborted) return ConstVal.NoneVal;
            if (bodyFlow == FlowControl.Return) { flow = FlowControl.Return; return bodyVal; }
            if (bodyFlow == FlowControl.Break) break;
        }

        return ConstVal.UnitVal;
    }

    /// <summary> Evaluates a <c>for</c> loop over an array, tuple, or token stream. </summary>
    private ConstVal EvalFor(ForExpression forExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var col = EvalExpr(forExpr.Collection, env, out flow).Deref();
        if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;

        IReadOnlyList<ConstCell>? items = col.Kind switch
        {
            ConstValKind.Array or ConstValKind.Tuple => col.Elements,
            ConstValKind.TokenStream =>
                BuildTokenTrees(col.Tokens).Select(t => new ConstCell(ConstVal.TokenTree(t))).ToList(),
            _ => null
        };
        if (items is null) return ConstVal.NoneVal;

        string loopVarName = forExpr.Declaration?.Declarator.Identifier.ToString()
            ?? (forExpr.VariableExpression is NamedExpression vn ? vn.Identifier.Value : "");
        SymbolHandle loopVarHandle = default;
        if (forExpr.Declaration is not null && context.ResolvedTree.TryGetReference(forExpr.Declaration, out var dh))
            loopVarHandle = dh;
        else if (forExpr.VariableExpression is not null && context.ResolvedTree.TryGetReference(forExpr.VariableExpression, out var vh))
            loopVarHandle = vh;

        foreach (var itemCell in items)
        {
            if (!Step(forExpr)) return ConstVal.NoneVal;
            var iterScope = new EvalEnv(env);
            iterScope.SetBinding(loopVarHandle, loopVarName, itemCell);
            var bodyVal = EvalExpr(forExpr.Body, iterScope, out var bodyFlow);
            if (aborted) return ConstVal.NoneVal;
            if (bodyFlow == FlowControl.Return) { flow = FlowControl.Return; return bodyVal; }
            if (bodyFlow == FlowControl.Break) break;
        }

        return ConstVal.UnitVal;
    }

    /// <summary> Evaluates a <c>match</c> expression against its arms in order (including guards and Phase 6 patterns) and returns the first matching arm's value. </summary>
    private ConstVal EvalMatch(MatchExpression matchExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var scrutinee = EvalExpr(matchExpr.Expression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || scrutinee.Kind == ConstValKind.None)
            return ConstVal.NoneVal;

        foreach (var arm in matchExpr.Arms)
        {
            var armScope = new EvalEnv(env);
            if (!TryBindPattern(arm.Pattern, scrutinee, armScope))
                continue;

            if (arm.GuardExpression is not null)
            {
                var guardVal = EvalExpr(arm.GuardExpression, armScope, out flow).Deref();
                if (aborted || flow != FlowControl.None)
                    return ConstVal.NoneVal;
                if (guardVal.Kind != ConstValKind.Bool || !guardVal.BoolVal)
                    continue;
            }

            return EvalExpr(arm.Expression, armScope, out flow);
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Attempts to match a value against any Phase 6 pattern and bind variables in <paramref name="env"/>. </summary>
    private bool TryBindPattern(PatternSyntax pattern, ConstVal value, EvalEnv env)
    {
        switch (pattern)
        {
            case WildcardPattern:
                return true;

            case RestPattern rp:
                if (rp.Binding is not null)
                {
                    var h = context.ResolvedTree.TryGetReference(rp, out var rh) ? rh : default;
                    env.SetBinding(h, rp.Binding.Name.Value, new ConstCell(value));
                }
                return true;

            case VariablePattern vp:
                {
                    var h = context.ResolvedTree.TryGetReference(vp, out var vh) ? vh : default;
                    env.SetBinding(h, vp.Name.ToString() ?? "", new ConstCell(value));
                    return true;
                }

            case EnumVariantPattern ev when ev.TypeQualifier is null && ev.SubPatterns is null && ev.FieldPatterns is null:
                {
                    if (context.ResolvedTree.TryGetReference(ev, out var evH) && evH.Kind == SymbolKind.EnumVariant)
                        return false;
                    var bindH = context.ResolvedTree.TryGetReference(ev, out var vh) ? vh : default;
                    env.SetBinding(bindH, ev.Name.ToString() ?? "", new ConstCell(value));
                    return true;
                }

            case LiteralPattern lp:
                {
                    var pv = EvalExpr(lp.Literal, env, out _).Deref();
                    return pv.ToConstantValue().Equals(value.ToConstantValue()) && pv.Kind != ConstValKind.None;
                }

            case RangePattern rng:
                {
                    var lo = EvalExpr(rng.Start, env, out _).Deref();
                    var hi = EvalExpr(rng.End, env, out _).Deref();
                    if (lo.Kind == ConstValKind.Int && hi.Kind == ConstValKind.Int && value.Kind == ConstValKind.Int)
                        return value.IntVal >= lo.IntVal && (rng.IsInclusive ? value.IntVal <= hi.IntVal : value.IntVal < hi.IntVal);
                    if (lo.Kind == ConstValKind.Char && hi.Kind == ConstValKind.Char && value.Kind == ConstValKind.Char)
                        return value.CharVal >= lo.CharVal && (rng.IsInclusive ? value.CharVal <= hi.CharVal : value.CharVal < hi.CharVal);
                    if (lo.Kind == ConstValKind.Float && hi.Kind == ConstValKind.Float && value.Kind == ConstValKind.Float)
                        return value.FloatVal >= lo.FloatVal && (rng.IsInclusive ? value.FloatVal <= hi.FloatVal : value.FloatVal < hi.FloatVal);
                    return false;
                }

            case OrPattern orPat:
                {
                    var leftScope = new EvalEnv(env);
                    if (TryBindPattern(orPat.Left, value, leftScope))
                        return TryBindPattern(orPat.Left, value, env);
                    return TryBindPattern(orPat.Right, value, env);
                }

            case AndPattern andPat:
                return TryBindPattern(andPat.Left, value, env) &&
                       TryBindPattern(andPat.Right, value, env);

            case NotPattern notPat:
                return !TryBindPattern(notPat.Inner, value, new EvalEnv(env));

            case SlicePattern slicePat when value.Kind is ConstValKind.Array or ConstValKind.Tuple && value.Elements is { } elems:
                return TryBindSequencePattern(slicePat.Elements, elems, env, allowSliceRest: true);

            case TuplePattern tupPat when value.Kind is ConstValKind.Tuple && value.Elements is { } elems:
                return TryBindSequencePattern(tupPat.Elements, elems, env, allowSliceRest: false);

            default:
                return false;
        }
    }

    private bool TryBindSequencePattern(
        SeparatedSyntaxList<PatternSyntax> patterns,
        List<ConstCell> elems,
        EvalEnv env,
        bool allowSliceRest)
    {
        int restIdx = -1;
        for (int i = 0; i < patterns.Count; i++)
        {
            if (patterns[i] is RestPattern)
            {
                if (restIdx >= 0) return false;
                restIdx = i;
            }
        }

        if (restIdx < 0)
        {
            if (elems.Count != patterns.Count) return false;
            for (int i = 0; i < patterns.Count; i++)
            {
                if (!TryBindPattern(patterns[i], elems[i].Value.Deref(), env))
                    return false;
            }
            return true;
        }

        int prefixLen = restIdx;
        int suffixLen = patterns.Count - restIdx - 1;
        if (elems.Count < prefixLen + suffixLen)
            return false;

        for (int i = 0; i < prefixLen; i++)
        {
            if (!TryBindPattern(patterns[i], elems[i].Value.Deref(), env))
                return false;
        }

        if (allowSliceRest && patterns[restIdx] is RestPattern rp && rp.Binding is not null)
        {
            int restCount = elems.Count - prefixLen - suffixLen;
            var sliceItems = new List<ConstCell>(restCount);
            for (int i = 0; i < restCount; i++)
                sliceItems.Add(elems[prefixLen + i]);
            var h = context.ResolvedTree.TryGetReference(rp, out var rh) ? rh : default;
            env.SetBinding(h, rp.Binding.Name.Value, new ConstCell(ConstVal.Array(sliceItems)));
        }

        for (int i = 0; i < suffixLen; i++)
        {
            int elemIdx = elems.Count - suffixLen + i;
            if (!TryBindPattern(patterns[restIdx + 1 + i], elems[elemIdx].Value.Deref(), env))
                return false;
        }
        return true;
    }

    /// <summary> Evaluates an array creation expression from an explicit element initializer or single constant size. </summary>
    private ConstVal EvalArrayCreation(ArrayCreationExpression arrCreate, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        if (arrCreate.Initializer is { } init)
        {
            var items = new List<ConstCell>(init.Expressions.Count);
            foreach (var expr in init.Expressions)
            {
                items.Add(new ConstCell(EvalExpr(expr, env, out flow).Deref()));
                if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
            }
            return ConstVal.Array(items);
        }

        if (arrCreate.Sizes.Count == 1)
        {
            var sizeVal = EvalExpr(arrCreate.Sizes[0], env, out flow).Deref();
            if (sizeVal.Kind == ConstValKind.Int && sizeVal.IntVal >= 0 && sizeVal.IntVal <= 65536)
            {
                int count = (int)sizeVal.IntVal;
                var elemDefault = DefaultValueForType(context.GetExpressionType(arrCreate) is { SpecialType: ArraySemanticType arr } ? arr.ElementType : TypeRef.EmptyTuple);
                var items = new List<ConstCell>(count);
                for (int i = 0; i < count; i++)
                    items.Add(new ConstCell(elemDefault));
                return ConstVal.Array(items);
            }
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Evaluates a struct or variant object initializer, populating default field values before applying explicit assignments. </summary>
    private ConstVal EvalStructInitializer(Expression site, string fallbackTypeName, TypeInitializer initializer, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var fields = new Dictionary<string, ConstCell>(StringComparer.Ordinal);
        var typeName = fallbackTypeName;

        var exprType = context.GetExpressionType(site);
        if (exprType?.Handle is { } tHandle && context.GetSymbol(context.UnwrapAlias(tHandle)) is { } ownerSym &&
            TryGetStructFields(ownerSym, out var ownerName, out var ownerFields))
        {
            typeName = ownerName;
            foreach (var fh in ownerFields)
            {
                if (context.GetFieldSymbol(fh) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                {
                    var def = fs.Syntax?.Declarator.Initializer?.Initializer is { } fi
                        ? EvalExpr(fi, new EvalEnv(), out _).Deref()
                        : DefaultValueForType(fs.Type);
                    fields[fs.Name.Text] = new ConstCell(def);
                }
            }
        }

        foreach (var entry in initializer.Expressions)
        {
            if (entry is AssignmentExpression assign && assign.LhsExpression is NamedExpression lhsNamed)
            {
                var val = EvalExpr(assign.RhsExpression, env, out flow).Deref();
                if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
                fields[lhsNamed.Identifier.Value] = new ConstCell(val);
            }
        }

        return ConstVal.Struct(typeName, fields);
    }

    /// <summary> Evaluates a constructor call expression by initializing default struct storage and invoking the resolved constructor. </summary>
    private ConstVal EvalConstructorCall(ConstructorCallExpression ctorCall, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        if (context.ResolvedTree.TryGetReference(ctorCall, out var ctorHandle) && context.GetSymbol(ctorHandle) is FunctionSymbol ctorMethod)
        {
            var args = new List<ConstVal>(ctorCall.Arguments.Count);
            foreach (var a in ctorCall.Arguments)
            {
                args.Add(EvalExpr(a, env, out flow).Deref());
                if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
            }

            var instance = DefaultValueForType(context.GetExpressionType(ctorCall) ?? TypeRef.EmptyTuple);
            if (instance.Kind != ConstValKind.Struct)
                instance = ConstVal.Struct(ctorCall.Type.ToString(), new Dictionary<string, ConstCell>(StringComparer.Ordinal));

            var thisCell = new ConstCell(instance);
            var ctorResult = InvokeResolvedCallable(ctorMethod, thisCell, args, ctorCall, out flow);
            return ctorResult.Kind is not ConstValKind.None and not ConstValKind.Unit
                ? ctorResult
                : thisCell.Value;
        }
        return ConstVal.NoneVal;
    }

    /// <summary> Evaluates a member access expression for <c>const</c> fields, properties, struct fields, or tuple/array elements. </summary>
    private ConstVal EvalMemberAccess(MemberAccessExpression access, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        if (context.ResolvedTree.TryGetArrowOperatorHops(access, out _))
        {
            var recvCell = EvalLValueCell(access.Expression, env) ?? new ConstCell(EvalExpr(access.Expression, env, out flow).Deref());
            if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;

            if (!TryAdvanceConstCellThroughArrowHops(access, ref recvCell, out flow))
                return ConstVal.NoneVal;

            if (context.ResolvedTree.TryGetReference(access, out var arrowMemH) &&
                context.GetSymbol(arrowMemH) is PropertySymbol arrowProp &&
                (arrowProp.IntrinsicConstSignature is not null || arrowProp.IntrinsicSignature is not null || arrowProp.Syntax is not null))
            {
                return EvalPropertyGet(arrowProp, recvCell, access);
            }

            var derefVal = recvCell.Value.Deref();
            if (derefVal.Kind == ConstValKind.Struct && derefVal.StructFields is { } derefFields &&
                derefFields.TryGetValue(access.Identifier.Value, out var derefFieldCell))
            {
                return derefFieldCell.Value;
            }
            return ConstVal.NoneVal;
        }

        if (activeContext.ResolvedTree.TryGetReference(access, out var memHandle))
        {
            var memSym = activeContext.GetSymbol(memHandle);
            if (memSym is ConstantSymbol cs)
            {
                if (cs.Value.Kind != ConstantValueKind.None)
                    return ConstVal.FromConstantValue(cs.Value);
                if (cs.Syntax?.Value is { } cVal)
                    return EvalExpr(cVal, new EvalEnv(), out flow).Deref();
                return ConstVal.NoneVal;
            }
            if (memSym is FieldSymbol fs && fs.Flags.HasFlag(VariableFlags.Const) && fs.Syntax?.Declarator.Initializer?.Initializer is { } fi)
                return EvalExpr(fi, new EvalEnv(), out flow).Deref();
            if (memSym is PropertySymbol ps && (ps.IntrinsicConstSignature is not null || ps.IntrinsicSignature is not null || ps.Syntax is not null))
            {
                var recvCell = EvalLValueCell(access.Expression, env) ?? new ConstCell(EvalExpr(access.Expression, env, out flow).Deref());
                if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
                return EvalPropertyGet(ps, recvCell, access);
            }
        }

        var recv = EvalExpr(access.Expression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;

        if (recv.Kind == ConstValKind.Struct && recv.StructFields is { } fields &&
            fields.TryGetValue(access.Identifier.Value, out var cell))
        {
            return cell.Value;
        }

        if (recv.Kind is ConstValKind.Tuple && recv.Elements is { } tupElems &&
            context.ResolvedTree.TryGetTupleElementAccess(access, out int resolvedTupIdx) &&
            resolvedTupIdx >= 0 && resolvedTupIdx < tupElems.Count)
        {
            return tupElems[resolvedTupIdx].Value;
        }

        if (recv.Kind is ConstValKind.Tuple or ConstValKind.Array && recv.Elements is { } elems &&
            int.TryParse(access.Identifier.Value, out int idx) && idx >= 0 && idx < elems.Count)
        {
            return elems[idx].Value;
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Applies any recorded <c>Arrow</c>/<c>ArrowMut</c> hops for <paramref name="access"/> to advance <paramref name="cell"/>. </summary>
    private bool TryAdvanceConstCellThroughArrowHops(MemberAccessExpression access, ref ConstCell cell, out FlowControl flow)
    {
        flow = FlowControl.None;
        if (!context.ResolvedTree.TryGetArrowOperatorHops(access, out var hops))
            return true;

        foreach (var hop in hops)
        {
            if (context.GetFunctionSymbol(hop.OperatorHandle) is { } arrowMethod)
            {
                if (context.DiscoveredOperators.TryGetIntrinsicFunctionKind(hop.OperatorHandle, out var arrowKind) &&
                    arrowKind is IntrinsicFunctionKind.ReferenceArrow or IntrinsicFunctionKind.MutableReferenceArrow or IntrinsicFunctionKind.OutReferenceArrow)
                {
                    if (cell.Value.Kind == ConstValKind.CellRef && cell.Value.CellRef is not null)
                        cell = cell.Value.CellRef;
                    continue;
                }

                var arrowRes = InvokeResolvedCallable(arrowMethod, cell, [], access, out flow);
                if (aborted || flow != FlowControl.None || arrowRes.Kind == ConstValKind.None)
                    return false;
                cell = arrowRes.Kind == ConstValKind.CellRef && arrowRes.CellRef is not null
                    ? arrowRes.CellRef
                    : new ConstCell(arrowRes.Deref());
            }
        }
        return true;
    }

    /// <summary> Evaluates an indexing expression on an array, tuple, or overloaded indexer operator, aborting on out-of-bounds access. </summary>
    private ConstVal EvalIndex(IndexExpression indexExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var recv = EvalExpr(indexExpr.Expression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || indexExpr.Arguments.Count != 1)
            return ConstVal.NoneVal;

        var idxVal = EvalExpr(indexExpr.Arguments[0], env, out flow).Deref();
        if (aborted || flow != FlowControl.None || idxVal.Kind != ConstValKind.Int)
            return ConstVal.NoneVal;

        if (recv.Kind is ConstValKind.Array or ConstValKind.Tuple && recv.Elements is { } elems)
        {
            if (idxVal.IntVal >= 0 && idxVal.IntVal < elems.Count)
                return elems[(int)idxVal.IntVal].Value;

            aborted = true;
            diagnostics.ReportInvalidConstExpression(
                indexExpr.GetSpan() ?? default,
                $"index {idxVal.IntVal} out of bounds for length {elems.Count}",
                indexExpr.GetSource() ?? currentSource);
            return ConstVal.NoneVal;
        }

        if (TryInvokeResolvedOperator(indexExpr, EvalLValueCell(indexExpr.Expression, env), recv, idxVal, out var overloadedIdx, out flow))
            return overloadedIdx;

        return ConstVal.NoneVal;
    }

    /// <summary> Evaluates a postfix generic index expression (<c>expr&lt;Args...&gt;</c>) via <c>GenericGet</c>/<c>GenericGetMut</c> or tuple element lookup. </summary>
    private ConstVal EvalGenericIndex(GenericIndexExpression genIndexExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var recvCell = EvalLValueCell(genIndexExpr.Expression, env);
        var recv = (recvCell?.Value ?? EvalExpr(genIndexExpr.Expression, env, out flow)).Deref();
        if (aborted || flow != FlowControl.None)
            return ConstVal.NoneVal;

        if (context.ResolvedTree.TryGetGenericIndexOperator(genIndexExpr, out var opInfo) &&
            !opInfo.IsSetter &&
            (opInfo.Method.Flags.HasFlag(FunctionFlags.Const) || opInfo.Method.IntrinsicConstSignature is not null))
        {
            return InvokeResolvedCallable(opInfo.Method, recvCell ?? new ConstCell(recv), [], genIndexExpr, out flow);
        }

        if (recv.Kind == ConstValKind.Tuple && recv.Elements is { } elems &&
            genIndexExpr.Arguments.Count == 1 &&
            genIndexExpr.Arguments[0] is LiteralGenericArgument lit &&
            int.TryParse(lit.Expression.Literal.ValueWithoutSuffix, out int tupIdx) &&
            tupIdx >= 0 && tupIdx < elems.Count)
        {
            return elems[tupIdx].Value;
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Evaluates a variadic field pack indexing expression (<c>expr.item...[N]</c>) in const evaluation. </summary>
    private ConstVal EvalPackIndex(PackIndexExpression packIndexExpr, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        var idxVal = EvalExpr(packIndexExpr.IndexExpression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None || idxVal.Kind != ConstValKind.Int)
            return ConstVal.NoneVal;

        if (packIndexExpr.Expression is MemberAccessExpression mae)
        {
            var recv = EvalExpr(mae.Expression, env, out flow).Deref();
            if (aborted || flow != FlowControl.None)
                return ConstVal.NoneVal;

            if (recv.Kind == ConstValKind.Tuple && recv.Elements is { } tupElems &&
                idxVal.IntVal >= 0 && idxVal.IntVal < tupElems.Count)
            {
                return tupElems[(int)idxVal.IntVal].Value;
            }
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Attempts to invoke an overloaded operator method resolved for <paramref name="site"/> if it is <c>const</c> or intrinsic. </summary>
    private bool TryInvokeResolvedOperator(
        SyntaxNode site,
        ConstCell? lhsCell,
        ConstVal lhsVal,
        ConstVal? rhsVal,
        out ConstVal result,
        out FlowControl flow)
    {
        result = ConstVal.NoneVal;
        flow = FlowControl.None;

        if (!context.ResolvedTree.TryGetReference(site, out var opHandle))
            return false;

        if (context.GetSymbol(opHandle) is not FunctionSymbol opMethod)
            return false;

        bool isConstOrHook = opMethod.Flags.HasFlag(FunctionFlags.Const) || opMethod.IntrinsicConstSignature is not null;
        if (!isConstOrHook)
            return false;

        bool expectsReceiver = !opMethod.Flags.HasFlag(FunctionFlags.Static);
        ConstCell? recvCell = expectsReceiver ? (lhsCell ?? new ConstCell(lhsVal)) : null;
        var args = new List<ConstVal>(2);
        if (!expectsReceiver)
            args.Add(lhsVal);
        if (rhsVal is not null)
            args.Add(rhsVal);

        result = InvokeResolvedCallable(opMethod, recvCell, args, site, out flow);
        return result.Kind != ConstValKind.None;
    }

    /// <summary> Evaluates a function or method call expression and invokes the resolved callable. </summary>
    private ConstVal EvalCall(CallExpression call, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        ConstCell? receiverCell = null;
        Symbol? calleeSym = null;

        if (call.Callee is MemberAccessExpression builtinAccess &&
            context.GetExpressionType(builtinAccess.Expression) is { IsLiteral: true } builtinRecvType &&
            KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(
                builtinRecvType.AsLiteral!.LiteralKind,
                builtinAccess.Identifier.AsSpan(),
                out _))
        {
            return EvalBuiltInConstLiteralMethod(builtinAccess, env, out flow);
        }

        if (activeContext.ResolvedTree.TryGetReference(call, out var callHandle))
            calleeSym = activeContext.GetSymbol(callHandle);
        else if (call.Callee is MemberAccessExpression ma && activeContext.ResolvedTree.TryGetReference(ma, out var maHandle))
            calleeSym = activeContext.GetSymbol(maHandle);
        else if (call.Callee is NamedExpression && activeContext.ResolvedTree.TryGetReference(call.Callee, out var neHandle))
            calleeSym = activeContext.GetSymbol(neHandle);

        if (calleeSym is null && call.Callee is MemberAccessExpression fallbackBuiltinAccess)
        {
            return EvalBuiltInConstLiteralMethod(fallbackBuiltinAccess, env, out flow);
        }

        if (call.Callee is MemberAccessExpression memAccess && calleeSym is FunctionSymbol methodSym && !methodSym.Flags.HasFlag(FunctionFlags.Static))
        {
            receiverCell = EvalLValueCell(memAccess.Expression, env)
                ?? new ConstCell(EvalExpr(memAccess.Expression, env, out flow).Deref());
            if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
        }

        var args = new List<ConstVal>(call.Arguments.Count);
        foreach (var a in call.Arguments)
        {
            args.Add(EvalExpr(a, env, out flow).Deref());
            if (aborted || flow != FlowControl.None) return ConstVal.NoneVal;
        }

        return InvokeResolvedCallable(calleeSym, receiverCell, args, call, out flow, env);
    }

    /// <summary> Evaluates a built-in compile-time method call on an unconstrained literal receiver (e.g. <c>42.ToConstStr()</c>). </summary>
    private ConstVal EvalBuiltInConstLiteralMethod(MemberAccessExpression access, EvalEnv env, out FlowControl flow)
    {
        var recv = EvalExpr(access.Expression, env, out flow).Deref();
        if (aborted || flow != FlowControl.None)
            return ConstVal.NoneVal;

        if (access.Identifier.Matches("ToConstStr"))
        {
            return recv.Kind switch
            {
                ConstValKind.Int => ConstVal.Str(recv.IntVal.ToString()),
                ConstValKind.Float => ConstVal.Str(recv.FloatVal.ToString(CultureInfo.InvariantCulture)),
                ConstValKind.Char => ConstVal.Str(new System.Text.Rune(recv.CharVal).ToString()),
                ConstValKind.Str => ConstVal.Str(recv.StrVal),
                ConstValKind.Bool => ConstVal.Str(recv.BoolVal ? "true" : "false"),
                _ => ConstVal.NoneVal
            };
        }

        return ConstVal.NoneVal;
    }

    /// <summary> Dispatches a resolved function, method, or procedural macro via bound intrinsic contracts or <c>const</c> body execution. </summary>
    private ConstVal InvokeResolvedCallable(
        Symbol? calleeSym,
        ConstCell? receiverCell,
        List<ConstVal> args,
        SyntaxNode callSite,
        out FlowControl flow,
        EvalEnv? callerEnv = null)
    {
        flow = FlowControl.None;
        if (calleeSym is null)
            return ConstVal.NoneVal;

        var symHandle = ResolutionContext.FindHandleInScope(calleeSym);
        if (symHandle != default &&
            context.DiscoveredOperators.TryGetBoundConstContract(symHandle, out var boundContract))
        {
            return boundContract.Handler(this, receiverCell, args, callSite);
        }

        if (symHandle != default &&
            context.DiscoveredOperators.TryGetIntrinsicFunctionKind(symHandle, out var intrFnKind) &&
            intrFnKind == IntrinsicFunctionKind.Transmute)
        {
            return EvalTransmute(args, callSite);
        }

        if (calleeSym is FunctionSymbol fnSym)
        {
            if (!fnSym.Flags.HasFlag(FunctionFlags.Const) || fnSym.Syntax?.Body is not { } fnBody)
                return ConstVal.NoneVal;

            return InvokeFunctionBody(fnSym.Parameters, fnSym.GenericParameters, fnBody, fnSym.IsFreeFunction ? null : receiverCell, args, callSite, callerEnv);
        }

        if (calleeSym is ProcMacroSymbol pmSym && pmSym.Syntax.Body is { } pmBody)
            return InvokeFunctionBody(pmSym.Parameters, pmSym.GenericParameters, pmBody, null, args, callSite, callerEnv);

        return ConstVal.NoneVal;
    }

    /// <summary> Executes a <c>const</c> function or method body with bound generic arguments/defaults, parameter values, and recursion depth tracking. </summary>
    private ConstVal InvokeFunctionBody(
        IReadOnlyList<SymbolHandle> paramHandles,
        IReadOnlyList<SymbolHandle> genericHandles,
        FunctionBody body,
        ConstCell? thisCell,
        List<ConstVal> args,
        SyntaxNode callSite,
        EvalEnv? callerEnv = null)
    {
        if (callDepth >= maxCallDepth)
        {
            aborted = true;
            diagnostics.ReportInvalidConstExpression(
                callSite.GetSpan() ?? default,
                $"recursion limit ({maxCallDepth}) exceeded in 'const' evaluation",
                callSite.GetSource() ?? currentSource);
            return ConstVal.NoneVal;
        }

        callDepth++;
        try
        {
            var fnEnv = new EvalEnv(null, thisCell);
            for (int g = 0; g < genericHandles.Count; g++)
            {
                if (context.GetGenericParameterSymbol(genericHandles[g]) is { } gp)
                {
                    if (gp.Syntax?.DefaultType is ConstGenericArgument cga)
                        fnEnv.SetBinding(genericHandles[g], gp.Name.Text, new ConstCell(EvalExpr(cga.Expression, new EvalEnv(), out _).Deref()));
                    else if (gp.Syntax?.DefaultType is LiteralGenericArgument lga)
                        fnEnv.SetBinding(genericHandles[g], gp.Name.Text, new ConstCell(ConstVal.FromConstantValue(EvaluateLiteralScalar(lga.Expression))));
                }
            }

            if (genericHandles.Count > 0 && TryGetCallGenericArguments(callSite) is { Count: > 0 } explicitGenArgs)
            {
                var argEvalEnv = callerEnv ?? new EvalEnv();
                int gpIdx = 0;
                for (int a = 0; a < explicitGenArgs.Count && gpIdx < genericHandles.Count; a++)
                {
                    var argSyntax = explicitGenArgs[a];
                    bool argIsLifetime = argSyntax is LifetimeTypeSyntax;
                    while (gpIdx < genericHandles.Count &&
                           !argIsLifetime &&
                           context.GetGenericParameterSymbol(genericHandles[gpIdx]) is { ParameterKind: GenericParameterKind.Lifetime })
                    {
                        gpIdx++;
                    }
                    if (gpIdx >= genericHandles.Count)
                        break;

                    if (context.GetGenericParameterSymbol(genericHandles[gpIdx]) is { } gp)
                    {
                        var val = EvalGenericValueArgument(argSyntax, argEvalEnv);
                        if (val.Kind != ConstValKind.None)
                            fnEnv.SetBinding(genericHandles[gpIdx], gp.Name.Text, new ConstCell(val));
                    }
                    gpIdx++;
                }
            }

            int argIdx = 0;
            for (int i = 0; i < paramHandles.Count; i++)
            {
                var pSym = context.GetParameterSymbol(paramHandles[i]);
                if (pSym is null) continue;
                if (pSym.Syntax?.Declarator.IsReceiver == true)
                    continue;
                var val = argIdx < args.Count ? args[argIdx++] : ConstVal.UnitVal;
                fnEnv.SetBinding(paramHandles[i], pSym.Name.Text, new ConstCell(val));
            }

            return EvaluateBody(body, fnEnv).Deref();
        }
        finally
        {
            callDepth--;
        }
    }

    private static SeparatedSyntaxList<TypeSyntax>? TryGetCallGenericArguments(SyntaxNode callSite)
    {
        if (callSite is not CallExpression call)
            return null;

        return call.Callee switch
        {
            GenericNameExpression gName => gName.GenericArguments,
            ScopeResolutionExpression { Member: GenericNameExpression srGen } => srGen.GenericArguments,
            MemberAccessExpression { GenericArguments: { Count: > 0 } memGen } => memGen,
            _ => null
        };
    }

    private ConstVal EvalGenericValueArgument(TypeSyntax argSyntax, EvalEnv callerEnv) =>
        argSyntax switch
        {
            LiteralGenericArgument lga => ConstVal.FromConstantValue(EvaluateLiteralScalar(lga.Expression)),
            ConstGenericArgument cga => EvalExpr(cga.Expression, callerEnv, out _).Deref(),
            NamedExpressionGenericArgument nega => EvalExpr(nega.Expression, callerEnv, out _).Deref(),
            _ => ConstVal.NoneVal
        };

    /// <summary> Evaluates an intrinsic <c>$Quote</c> or <c>$QuoteSpanned</c> macro invocation with <c>$var</c> interpolation. </summary>
    private ConstVal EvalMacroInvocation(MacroInvocationExpression macroInv, EvalEnv env, out FlowControl flow)
    {
        flow = FlowControl.None;
        SymbolHandle macroHandle = default;
        if (context.ResolvedTree.TryGetReference(macroInv, out var invHandle))
            macroHandle = invHandle;
        else if (context.ResolvedTree.TryGetReference(macroInv.Name, out var nameHandle))
            macroHandle = nameHandle;
        else
            macroHandle = FindIntrinsicMacroHandleByName(macroInv.Name);

        if (macroHandle == default ||
            !context.DiscoveredOperators.TryGetIntrinsicMacroKind(macroHandle, out var kind))
            return ConstVal.NoneVal;

        if (kind is IntrinsicMacroKind.Quote or IntrinsicMacroKind.QuoteSpanned)
        {
            var rawTokens = macroInv.BodyTokens;
            if (kind == IntrinsicMacroKind.QuoteSpanned && rawTokens.Count > 0)
            {
                int braceIdx = -1;
                for (int i = 0; i < rawTokens.Count; i++)
                    if (rawTokens[i].Kind is TokenKind.LeftBrace) { braceIdx = i; break; }
                if (braceIdx >= 0 && rawTokens[^1].Kind is TokenKind.RightBrace && rawTokens.Count - 1 > braceIdx)
                    rawTokens = rawTokens.Slice(braceIdx + 1, rawTokens.Count - braceIdx - 2);
            }

            int expansionId = context.SyntaxContexts.AllocateExpansionId();
            var templateCtx = expansionId != 0
                ? context.SyntaxContexts.PushExpansion(SyntaxContextId.Root, expansionId, (SyntaxNode?)null, isOpaque: true)
                : SyntaxContextId.Root;
            var templateTokensSet = new HashSet<Token>(ReferenceEqualityComparer.Instance);
            var outBuilder = new TokenStreamBuilder(rawTokens.Count);

            for (int i = 0; i < rawTokens.Count; i++)
            {
                var tok = rawTokens[i];
                if (tok.Kind is TokenKind.Dollar && i + 1 < rawTokens.Count && rawTokens[i + 1].Kind is TokenKind.Identifier)
                {
                    string varName = rawTokens[i + 1].Value;
                    if (env.TryGetCell(default, varName, out var cell))
                    {
                        var val = cell.Value.Deref();
                        AppendInterpolatedConstVal(outBuilder, val, tok.Source ?? currentSource ?? new SourceText(""));
                        i++;
                        continue;
                    }
                }

                if (activeExpander is not null)
                    outBuilder.Add(activeExpander.CloneTemplateTokenForQuote(tok, expansionId, templateCtx, templateTokensSet));
                else
                    outBuilder.Add(CloneTokenSimple(tok, expansionId, templateCtx, templateTokensSet));
            }

            var outTokens = outBuilder.ToTokenStream(transferOwnership: true);
            if (activeExpander is not null)
                outTokens = activeExpander.ExpandIntrinsicTokenMacrosForQuote(outTokens, templateTokensSet, templateCtx, currentSource ?? new SourceText(""));

            return ConstVal.TokenStream(outTokens);
        }

        return ConstVal.NoneVal;
    }

    private SymbolHandle FindIntrinsicMacroHandleByName(NamedSyntax nameSyntax)
    {
        Token? nameToken = nameSyntax switch
        {
            SimpleName s => s.Name,
            QualifiedName q when q.Parts.Count > 0 && q.Parts[^1] is SimpleName sn => sn.Name,
            ScopeQualifiedName sq when sq.MemberName is SimpleName sqn => sqn.Name,
            _ => null
        };
        if (nameToken is null)
            return default;

        var span = nameToken.AsSpan();
        for (int mi = 0; mi < context.MacroSymbols.Count; mi++)
        {
            var m = context.MacroSymbols[mi];
            var mh = context.MakeHandle(SymbolKind.Macro, mi);
            if (m.Name.MatchesText(span) && context.DiscoveredOperators.TryGetIntrinsicMacroKind(mh, out _))
                return mh;
        }
        foreach (var proj in context.ReferencedProjects)
        {
            for (int mi = 0; mi < proj.MacroSymbols.Count; mi++)
            {
                var m = proj.MacroSymbols[mi];
                var mh = proj.MakeHandle(SymbolKind.Macro, mi);
                if (m.Name.MatchesText(span) && context.DiscoveredOperators.TryGetIntrinsicMacroKind(mh, out _))
                    return mh;
            }
        }
        return default;
    }

    /// <summary> Appends tokens representing an interpolated compile-time value to a quote output stream. </summary>
    private void AppendInterpolatedConstVal(TokenStreamBuilder output, ConstVal val, SourceText fallbackSrc)
    {
        switch (val.Kind)
        {
            case ConstValKind.TokenStream:
                output.AddRange(val.Tokens);
                break;
            case ConstValKind.TokenTree when val.Tree is not null:
                output.AddRange(val.Tree.FlattenTokens(fallbackSrc));
                break;
            case ConstValKind.MacroIdent when val.IdentToken is not null:
                output.Add(val.IdentToken);
                break;
            case ConstValKind.Int:
                {
                    string s = val.IntVal.ToString();
                    output.Add(new Token(new SourceText(s), new TextSpan(0, s.Length), TokenKind.Integer, [], []));
                    break;
                }
            case ConstValKind.Bool:
                {
                    string s = val.BoolVal ? "true" : "false";
                    output.Add(new Token(new SourceText(s), new TextSpan(0, s.Length), TokenKind.Identifier, [], [], val.BoolVal ? MatchingKeywordKind.True : MatchingKeywordKind.False));
                    break;
                }
            case ConstValKind.Str:
                {
                    string quoted = $"\"{val.StrVal.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
                    output.Add(new Token(new SourceText(quoted), new TextSpan(0, quoted.Length), TokenKind.String, [], []));
                    break;
                }
        }
    }

    /// <summary> Clones a quote template token and attaches an opaque hygiene expansion context when <paramref name="expansionId"/> is non-zero. </summary>
    private Token CloneTokenSimple(Token token, int expansionId, SyntaxContextId templateContext, HashSet<Token> set)
    {
        var cloned = token.Clone();
        if (expansionId != 0)
        {
            var baseCtx = context.GetSyntaxContext(token);
            context.RegisterSyntaxContext(cloned, baseCtx.IsRoot ? templateContext : context.SyntaxContexts.PushExpansion(baseCtx, expansionId, (SyntaxNode?)null, isOpaque: true));
        }
        set.Add(cloned);
        return cloned;
    }

    /// <summary> Produces the compile-time zero/default value for a resolved primitive or product type. </summary>
    private ConstVal DefaultValueForType(TypeRef type)
    {
        if (type.IsEmptyTuple) return ConstVal.UnitVal;
        if (type.IsResolved && type.Handle is { } h)
        {
            var unwrapped = context.UnwrapAlias(h);
            if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intrinsicKind))
            {
                if (KnownIntrinsics.IsIntegerKind(intrinsicKind)) return ConstVal.Int(BigInteger.Zero);
                if (KnownIntrinsics.IsFloatKind(intrinsicKind)) return ConstVal.Float(0.0);
                if (intrinsicKind == IntrinsicTypeKind.Bool) return ConstVal.Bool(false);
                if (intrinsicKind == IntrinsicTypeKind.Char) return ConstVal.Char(0);
                if (intrinsicKind == IntrinsicTypeKind.Str) return ConstVal.Str(string.Empty);
            }

            if (context.GetSymbol(unwrapped) is { } ownerSym && TryGetStructFields(ownerSym, out var ownerName, out var ownerFields))
            {
                var fields = new Dictionary<string, ConstCell>(StringComparer.Ordinal);
                foreach (var fh in ownerFields)
                {
                    if (context.GetFieldSymbol(fh) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                        fields[fs.Name.Text] = new ConstCell(DefaultValueForType(fs.Type));
                }
                return ConstVal.Struct(ownerName, fields);
            }
        }
        return ConstVal.UnitVal;
    }

    /// <summary> Extracts the type name and field handles from a product type symbol. </summary>
    private static bool TryGetStructFields(Symbol sym, out string name, out IReadOnlyList<SymbolHandle> fields)
    {
        switch (sym)
        {
            case ProductTypeSymbol pts:
                name = pts.Name.Text;
                fields = pts.Fields;
                return true;
            default:
                name = sym.Name.Text;
                fields = [];
                return false;
        }
    }

    /// <summary> Evaluates a <c>default</c> expression using its resolved expression type. </summary>
    private ConstVal EvalDefault(DefaultExpression defExpr)
    {
        var type = context.GetExpressionType(defExpr) ?? TypeRef.EmptyTuple;
        return DefaultValueForType(type);
    }

    /// <summary> Parses and decodes a scalar literal expression (bool, integer, float, string, or char) into a <see cref="ConstantValue"/>. </summary>
    internal static ConstantValue EvaluateLiteralScalar(LiteralExpression lit)
    {
        var token = lit.Literal;
        if (token.MatchingKind is MatchingKeywordKind.True) return ConstantValue.FromBool(true);
        if (token.MatchingKind is MatchingKeywordKind.False) return ConstantValue.FromBool(false);
        var text = token.ValueWithoutSuffix;

        if (token.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            if (TryParseBigInt(text, out var bi))
                return ConstantValue.FromInt(bi);
        }
        else if (token.Kind is TokenKind.Float or TokenKind.SuffixedFloat)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return ConstantValue.FromFloat(d);
        }
        else if (token.Kind is TokenKind.String or TokenKind.SuffixedString)
        {
            return ConstantValue.FromStr(LiteralEscapeParser.Parse(token).DecodedValue);
        }
        else if (token.Kind is TokenKind.Char or TokenKind.SuffixedChar)
        {
            var parsed = LiteralEscapeParser.Parse(token);
            if (!parsed.HasErrors && parsed.ScalarCount == 1 &&
                System.Text.Rune.DecodeFromUtf16(parsed.DecodedValue, out var rune, out _) == System.Buffers.OperationStatus.Done)
                return ConstantValue.FromChar((uint)rune.Value);
        }
        return ConstantValue.None;
    }

    /// <summary> Parses decimal, hexadecimal (<c>0x</c>), or binary (<c>0b</c>) integer literal text with optional underscore separators. </summary>
    private static bool TryParseBigInt(string text, out BigInteger val)
    {
        val = BigInteger.Zero;
        if (string.IsNullOrEmpty(text)) return false;
        text = text.Replace("_", "");
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return BigInteger.TryParse("0" + text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
        if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            BigInteger b = 0;
            foreach (var ch in text[2..])
            {
                if (ch != '0' && ch != '1') return false;
                b = (b << 1) | (ch == '1' ? 1 : 0);
            }
            val = b;
            return true;
        }
        return BigInteger.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out val);
    }
}
