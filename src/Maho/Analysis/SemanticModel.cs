using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution;
using Maho.Resolution.ControlFlow;
using Maho.Resolution.Ownership;
using Maho.Resolution.Passes;
using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;

namespace Maho;

/// <summary>
/// Provides semantic information and bindings for a specific <see cref="SyntaxTree"/> within a <see cref="Compilation"/>.
/// </summary>
public sealed class SemanticModel
{
    /// <summary> Gets the parent <see cref="Compilation"/> owning this semantic model. </summary>
    public Compilation Compilation { get; }

    /// <summary> Gets the <see cref="SyntaxTree"/> for which this semantic model provides bindings. </summary>
    public SyntaxTree SyntaxTree { get; }

    internal Dictionary<SyntaxNode, SymbolHandle> NodeSymbols { get; }
    internal Dictionary<SyntaxNode, List<SymbolHandle>> SecondaryReferences { get; }
    internal Dictionary<MemberAccessExpression, SymbolHandle> ArrowOperatorReferences { get; }
    internal Dictionary<Expression, TypeRef> ExpressionTypes { get; }
    internal Dictionary<LiteralExpression, ResolvedLiteralInfo> LiteralInfos { get; }
    internal Dictionary<SymbolHandle, ControlFlowGraph> ControlFlowGraphs { get; }
    internal List<ResolvedTree.MacroInvocationSite> MacroInvocations { get; }

    /// <summary> Gets the syntax and semantic diagnostics reported for this syntax tree. </summary>
    public IReadOnlyList<DiagnosticInfo> Diagnostics => SyntaxTree.Diagnostics;

    internal SemanticModel(
        Compilation compilation,
        SyntaxTree syntaxTree,
        Dictionary<SyntaxNode, SymbolHandle> nodeSymbols,
        Dictionary<Expression, TypeRef> expressionTypes,
        Dictionary<LiteralExpression, ResolvedLiteralInfo> literalInfos,
        Dictionary<SymbolHandle, ControlFlowGraph> controlFlowGraphs,
        List<ResolvedTree.MacroInvocationSite>? macroInvocations = null,
        Dictionary<MemberAccessExpression, SymbolHandle>? arrowOperatorReferences = null,
        Dictionary<SyntaxNode, List<SymbolHandle>>? secondaryReferences = null)
    {
        Compilation = compilation;
        SyntaxTree = syntaxTree;
        NodeSymbols = nodeSymbols;
        ExpressionTypes = expressionTypes;
        LiteralInfos = literalInfos;
        ControlFlowGraphs = controlFlowGraphs;
        MacroInvocations = macroInvocations ?? [];
        if (arrowOperatorReferences is not null)
        {
            ArrowOperatorReferences = arrowOperatorReferences;
        }
        else
        {
            ArrowOperatorReferences = [];
            foreach (var (ma, symH) in compilation.Context.ResolvedTree.ArrowOperatorReferences)
            {
                var src = ma.GetSource();
                if (src is null || ReferenceEquals(src, syntaxTree.SourceText))
                    ArrowOperatorReferences[ma] = symH;
            }
        }
        if (secondaryReferences is not null)
        {
            SecondaryReferences = secondaryReferences;
        }
        else
        {
            SecondaryReferences = [];
            foreach (var (secNode, symList) in compilation.Context.ResolvedTree.SecondaryReferences)
            {
                var src = secNode.GetSource();
                if (src is null || ReferenceEquals(src, syntaxTree.SourceText))
                    SecondaryReferences[secNode] = [.. symList];
            }
        }
    }

    /// <summary> Gets the resolved symbol for an AST node within this tree. </summary>
    internal Symbol? GetSymbol(SyntaxNode node)
    {
        if (NodeSymbols.TryGetValue(node, out var handle))
            return Compilation.Context.GetSymbol(handle);

        return FindDeclaredSymbol(node);
    }

    /// <summary> Gets the semantic type of an expression within this tree. </summary>
    internal TypeRef? GetTypeInfo(Expression expr) =>
        ExpressionTypes.TryGetValue(expr, out var type) ? type : null;

    /// <summary> Gets the decoded literal payload, scalar count, and escape spans for a quoted literal expression. </summary>
    internal ResolvedLiteralInfo? GetLiteralInfo(LiteralExpression literal) =>
        LiteralInfos.TryGetValue(literal, out var info) ? info : null;

    /// <summary> Gets the control flow graph for a function declared in this tree. </summary>
    internal ControlFlowGraph? GetControlFlowGraph(SymbolHandle functionHandle) =>
        ControlFlowGraphs.TryGetValue(functionHandle, out var cfg) ? cfg : null;

    /// <summary>
    /// Finds the innermost syntax node and its chain of ancestor nodes at the given 1-based line and column.
    /// </summary>
    internal (SyntaxNode Node, List<SyntaxNode> Ancestors)? FindNodeAndAncestorsAt(int line, int column)
    {
        var lines = SyntaxTree.SourceText.Lines;
        if (line < 1 || line > lines.Length)
            return null;

        var lineObj = lines[line - 1];
        int offset = lineObj.Start + Math.Max(0, column - 1);
        if (offset > SyntaxTree.SourceText.Length)
            offset = SyntaxTree.SourceText.Length;

        var ancestors = new List<SyntaxNode>();
        SyntaxNode current = SyntaxTree.Root;

        while (true)
        {
            SyntaxNode? matchingChild = null;
            SyntaxNode? boundaryChild = null;
            foreach (var (_, child) in SyntaxSpan.GetChildren(current))
            {
                var childSource = child.GetSource();
                if (childSource is not null && !ReferenceEquals(childSource, SyntaxTree.SourceText))
                    continue;

                var span = child.GetSpan();
                if (!span.HasValue)
                    continue;

                if (offset >= span.Value.Start && offset < span.Value.End)
                {
                    matchingChild = child;
                    break;
                }

                if (boundaryChild is null && offset == span.Value.End)
                    boundaryChild = child;
            }

            matchingChild ??= boundaryChild;
            if (matchingChild is null)
                break;

            ancestors.Add(current);
            current = matchingChild;
        }

        return (current, ancestors);
    }

    /// <summary>
    /// LSP Go-to-Definition: resolves the definition location for the symbol at the given 1-based line and column.
    /// </summary>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>A <see cref="DefinitionLocation"/> if resolved; otherwise <see langword="null"/>.</returns>
    public DefinitionLocation? FindDefinition(int line, int column)
    {
        if (FindMacroSiteAt(line, column) is { } macroSite)
        {
            if (macroSite.MacroSyntax is { } macroDecl)
            {
                var macroSource = macroDecl.Name.Source ?? macroDecl.GetSource() ?? SyntaxTree.SourceText;
                var macroSpan = macroDecl.GetSpan() ?? default;
                var macroNameSpan = macroDecl.Name.GetSpan() ?? macroSpan;
                return new DefinitionLocation(
                    macroSource.FilePath ?? SyntaxTree.FilePath,
                    TextSpanInfo.FromSpan(macroSpan, macroSource),
                    TextSpanInfo.FromSpan(macroNameSpan, macroSource),
                    macroDecl.Name.Value,
                    nameof(SymbolKind.Macro),
                    null);
            }
            if (macroSite.LiteralMacroSyntax is { } litDecl)
            {
                var litSource = litDecl.Suffix.Source ?? litDecl.GetSource() ?? SyntaxTree.SourceText;
                var litSpan = litDecl.GetSpan() ?? default;
                var litNameSpan = litDecl.Suffix.GetSpan() ?? litSpan;
                return new DefinitionLocation(
                    litSource.FilePath ?? SyntaxTree.FilePath,
                    TextSpanInfo.FromSpan(litSpan, litSource),
                    TextSpanInfo.FromSpan(litNameSpan, litSource),
                    litDecl.Suffix.Value,
                    nameof(SymbolKind.Macro),
                    null);
            }
        }

        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is null)
            return null;

        var (node, ancestors) = hit.Value;
        int offset = GetOffset(line, column);
        Symbol? symbol = TryResolveArrowAtPosition(node, ancestors, offset, out _, out var arrowSym)
            ? arrowSym
            : TryResolveCallParenAtPosition(node, ancestors, offset, out _, out var parenSym)
                ? parenSym
                : ResolveSymbolAtNode(node, ancestors);
        if (symbol is null)
            return null;

        var defSyntax = GetSymbolDeclarationSyntax(symbol);
        var defSource = defSyntax?.GetSource();
        string defPath = defSource?.FilePath ?? SyntaxTree.FilePath;
        var defSpan = defSyntax?.GetSpan() ?? default;
        var nameSpan = GetSymbolNameSpan(symbol) ?? defSpan;

        var spanInfo = TextSpanInfo.FromSpan(defSpan, defSource ?? SyntaxTree.SourceText);
        var selInfo = TextSpanInfo.FromSpan(nameSpan, defSource ?? SyntaxTree.SourceText);
        string? containerName = GetContainerName(symbol);

        return new DefinitionLocation(
            defPath,
            spanInfo,
            selInfo,
            symbol.Name.Text,
            symbol.Kind.ToString(),
            containerName);
    }

    /// <summary>
    /// LSP Find-All-References: finds all references across the compilation to the symbol at the given 1-based line and column.
    /// </summary>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <param name="includeDeclaration">Whether to include the symbol's declaration in the results.</param>
    /// <returns>A list of reference locations matching the symbol.</returns>
    public IReadOnlyList<ReferenceLocation> FindReferences(int line, int column, bool includeDeclaration = true)
    {
        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is null)
            return [];

        var (node, ancestors) = hit.Value;
        int offset = GetOffset(line, column);
        Symbol? symbol = TryResolveArrowAtPosition(node, ancestors, offset, out _, out var arrowSym)
            ? arrowSym
            : TryResolveCallParenAtPosition(node, ancestors, offset, out _, out var parenSym)
                ? parenSym
                : ResolveSymbolAtNode(node, ancestors);
        if (symbol is null)
            return [];

        var targetHandle = ResolutionContext.GetHandle(symbol);
        var results = new List<ReferenceLocation>();

        var seenRefs = new HashSet<(string FilePath, int Start, int Length)>();

        if (includeDeclaration)
        {
            var defSyntax = GetSymbolDeclarationSyntax(symbol);
            if (defSyntax != null)
            {
                var defSource = defSyntax.GetSource();
                string defPath = defSource?.FilePath ?? SyntaxTree.FilePath;
                var defSpan = GetSymbolNameSpan(symbol) ?? defSyntax.GetSpan() ?? default;
                var spanInfo = TextSpanInfo.FromSpan(defSpan, defSource ?? SyntaxTree.SourceText);
                string? contextLine = GetContextLine(defSource ?? SyntaxTree.SourceText, defSpan);
                if (seenRefs.Add((defPath, spanInfo.Start, spanInfo.Length)))
                    results.Add(new ReferenceLocation(defPath, spanInfo, true, contextLine));
            }
        }

        TextSpan? localParentSpan = null;
        SourceText? localParentSource = null;
        if (symbol is LocalVariableSymbol targetLocal &&
            targetLocal.Parent is { } targetLocalParentH &&
            Compilation.Context.GetSymbol(targetLocalParentH) is { } targetLocalParentSym &&
            GetSymbolDeclarationSyntax(targetLocalParentSym) is { } targetLocalParentSyntax)
        {
            localParentSpan = targetLocalParentSyntax.GetSpan();
            localParentSource = targetLocalParentSyntax.GetSource();
        }

        foreach (var tree in Compilation.SyntaxTrees)
        {
            var model = Compilation.GetSemanticModel(tree);
            if (model is null)
                continue;

            foreach (var (refNode, boundHandle) in model.NodeSymbols)
            {
                if (boundHandle == targetHandle)
                {
                    var refSource = refNode.GetSource();
                    if (localParentSpan is { } pSpan)
                    {
                        if ((localParentSource is not null && !ReferenceEquals(refSource ?? tree.SourceText, localParentSource)) ||
                            refNode.GetSpan() is not { } nodeSpan ||
                            nodeSpan.Start < pSpan.Start || nodeSpan.End > pSpan.End)
                            continue;
                    }

                    TryAddNodeReference(tree, refNode, results, seenRefs);
                }
            }

            foreach (var (secNode, secHandles) in model.SecondaryReferences)
            {
                foreach (var secHandle in secHandles)
                {
                    if (secHandle == targetHandle)
                    {
                        TryAddNodeReference(tree, secNode, results, seenRefs);
                        break;
                    }
                }
            }

            foreach (var (arrowAccess, arrowBoundHandle) in model.ArrowOperatorReferences)
            {
                if (arrowBoundHandle == targetHandle)
                    TryAddArrowReference(tree, arrowAccess, results, seenRefs);
            }
        }

        return results;
    }

    /// <summary>
    /// LSP CodeLens: collects visible reference counts and usage locations for declarations in this file.
    /// Counts exclude each symbol's own declaration site, matching standard IDE CodeLens behavior.
    /// </summary>
    /// <returns>Ordered list of CodeLens summaries for declarations in this syntax tree.</returns>
    public IReadOnlyList<CodeLensInfo> GetCodeLenses()
    {
        var context = Compilation.Context;
        var entries = new List<(Symbol Symbol, SymbolHandle Handle, TextSpanInfo NameSpanInfo, List<ReferenceLocation> Locations, HashSet<(string FilePath, int Start, int Length)> SeenRefs)>();
        var indexByHandle = new Dictionary<SymbolHandle, int>();

        void AddCandidate(Symbol symbol)
        {
            var declSyntax = GetSymbolDeclarationSyntax(symbol);
            if (declSyntax is null || !ReferenceEquals(declSyntax.GetSource(), SyntaxTree.SourceText))
                return;

            if (GetSymbolNameSpan(symbol) is not { } nameSpan ||
                nameSpan.Length <= 0 ||
                nameSpan.Start < 0 ||
                nameSpan.End > SyntaxTree.SourceText.Length)
                return;

            var handle = ResolutionContext.GetHandle(symbol);
            if (indexByHandle.ContainsKey(handle))
                return;

            var nameSpanInfo = TextSpanInfo.FromSpan(nameSpan, SyntaxTree.SourceText);
            var seen = new HashSet<(string FilePath, int Start, int Length)>
            {
                (SyntaxTree.FilePath, nameSpanInfo.Start, nameSpanInfo.Length)
            };

            indexByHandle[handle] = entries.Count;
            entries.Add((symbol, handle, nameSpanInfo, new List<ReferenceLocation>(), seen));
        }

        foreach (var sym in context.TypeSymbols) AddCandidate(sym);
        foreach (var sym in context.NestedTypeSymbols) AddCandidate(sym);
        foreach (var sym in context.FunctionSymbols) AddCandidate(sym);
        foreach (var sym in context.MethodSymbols) AddCandidate(sym);
        foreach (var sym in context.PropertySymbols) AddCandidate(sym);
        foreach (var sym in context.MacroSymbols) AddCandidate(sym);
        foreach (var sym in context.AliasSymbols) AddCandidate(sym);
        foreach (var sym in context.AttributeSymbols) AddCandidate(sym);
        foreach (var sym in context.NestedAttributeSymbols) AddCandidate(sym);

        if (entries.Count == 0)
            return [];

        foreach (var tree in Compilation.SyntaxTrees)
        {
            var model = Compilation.GetSemanticModel(tree);
            if (model is null)
                continue;

            void RecordNodeMatch(SyntaxNode refNode, SymbolHandle boundHandle)
            {
                if (indexByHandle.TryGetValue(boundHandle, out int directIdx))
                {
                    var entry = entries[directIdx];
                    TryAddNodeReference(tree, refNode, entry.Locations, entry.SeenRefs);
                }
            }

            foreach (var (refNode, boundHandle) in model.NodeSymbols)
                RecordNodeMatch(refNode, boundHandle);

            foreach (var (secNode, secHandles) in model.SecondaryReferences)
            {
                foreach (var secHandle in secHandles)
                    RecordNodeMatch(secNode, secHandle);
            }

            foreach (var (arrowAccess, arrowBoundHandle) in model.ArrowOperatorReferences)
            {
                if (indexByHandle.TryGetValue(arrowBoundHandle, out int directIdx))
                {
                    var entry = entries[directIdx];
                    TryAddArrowReference(tree, arrowAccess, entry.Locations, entry.SeenRefs);
                }
            }
        }

        var lenses = new List<CodeLensInfo>(entries.Count);
        foreach (var entry in entries)
        {
            int count = entry.Locations.Count;
            string title = count == 1 ? "1 reference" : $"{count} references";
            lenses.Add(new CodeLensInfo(entry.NameSpanInfo, entry.NameSpanInfo, title, entry.Locations));
        }

        lenses.Sort(static (a, b) =>
        {
            int lineCmp = a.Span.StartLocation.Line.CompareTo(b.Span.StartLocation.Line);
            return lineCmp != 0 ? lineCmp : a.Span.StartLocation.Column.CompareTo(b.Span.StartLocation.Column);
        });

        return lenses;
    }

    private static void TryAddNodeReference(
        SyntaxTree tree,
        SyntaxNode refNode,
        List<ReferenceLocation> results,
        HashSet<(string FilePath, int Start, int Length)> seenRefs)
    {
        var refSource = refNode.GetSource();
        if (refSource is not null && !ReferenceEquals(refSource, tree.SourceText))
            return;

        var span = GetReferenceHighlightSpan(refNode) ?? refNode.GetSpan() ?? default;
        var spanInfo = TextSpanInfo.FromSpan(span, tree.SourceText);
        string? contextLine = GetContextLine(tree.SourceText, span);
        if (seenRefs.Add((tree.FilePath, spanInfo.Start, spanInfo.Length)))
            results.Add(new ReferenceLocation(tree.FilePath, spanInfo, false, contextLine));
    }

    private static void TryAddArrowReference(
        SyntaxTree tree,
        MemberAccessExpression arrowAccess,
        List<ReferenceLocation> results,
        HashSet<(string FilePath, int Start, int Length)> seenRefs)
    {
        var refSource = arrowAccess.GetSource();
        if (refSource is not null && !ReferenceEquals(refSource, tree.SourceText))
            return;

        var dotSpan = arrowAccess.Dot.Span;
        var spanInfo = TextSpanInfo.FromSpan(dotSpan, tree.SourceText);
        string? contextLine = GetContextLine(tree.SourceText, dotSpan);
        if (seenRefs.Add((tree.FilePath, spanInfo.Start, spanInfo.Length)))
            results.Add(new ReferenceLocation(tree.FilePath, spanInfo, false, contextLine));
    }

    /// <summary>
    /// LSP Hover: gets hover tooltip information for the symbol or expression at the given 1-based line and column.
    /// </summary>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>Hover tooltip information, or <see langword="null"/> if no symbol or typed expression is found at the position.</returns>
    public HoverInfo? GetHover(int line, int column)
    {
        if (FindMacroSiteAt(line, column) is { } macroSite)
        {
            var spanInfoMacro = TextSpanInfo.FromSpan(macroSite.Span, SyntaxTree.SourceText);
            if (macroSite.MacroSyntax is { } mDecl)
            {
                string? doc = null;
                if (mDecl.MacroKeyword.LeadingTrivia is { Length: > 0 } trivia)
                {
                    var src = mDecl.GetSource() ?? mDecl.MacroKeyword.Source ?? SyntaxTree.SourceText;
                    var docLines = trivia
                        .Where(tr => tr.Kind == SyntaxTriviaKind.SingleLineComment || tr.Kind == SyntaxTriviaKind.MultiLineComment)
                        .Select(tr => src.ToString(tr.Span).TrimStart('/', '*', ' '))
                        .ToList();
                    if (docLines.Count > 0)
                        doc = string.Join(Environment.NewLine, docLines);
                }
                return new HoverInfo(spanInfoMacro, $"macro ${macroSite.MacroName}", null, doc);
            }
            if (macroSite.LiteralMacroSyntax is not null)
                return new HoverInfo(spanInfoMacro, $"literal macro {macroSite.MacroName}", null, null);
        }

        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is null)
            return null;

        var (node, ancestors) = hit.Value;
        int offset = GetOffset(line, column);
        if (TryResolveArrowAtPosition(node, ancestors, offset, out var arrowAccess, out var arrowSym) && arrowSym is not null)
        {
            var arrowSpanInfo = TextSpanInfo.FromSpan(arrowAccess!.Dot.Span, SyntaxTree.SourceText);
            return new HoverInfo(arrowSpanInfo, FormatSymbolHover(arrowSym), GetQualifiedSymbolType(arrowSym), GetSymbolDocumentation(arrowSym));
        }

        if (TryResolveCallParenAtPosition(node, ancestors, offset, out var callParenSpan, out var callParenSym) && callParenSym is not null)
        {
            var parenSpanInfo = TextSpanInfo.FromSpan(callParenSpan, SyntaxTree.SourceText);
            return new HoverInfo(parenSpanInfo, FormatSymbolHover(callParenSym), GetQualifiedSymbolType(callParenSym), GetSymbolDocumentation(callParenSym));
        }

        var nodeSpan = node.GetSpan() ?? default;
        var spanInfo = TextSpanInfo.FromSpan(nodeSpan, SyntaxTree.SourceText);

        if (TryResolveLiteralHover(node, ancestors, offset, out var literalHover))
            return literalHover;

        Symbol? symbol = ResolveSymbolAtNode(node, ancestors);
        if (symbol is not null)
        {
            string display = FormatSymbolHover(symbol);
            string? qualType = GetQualifiedSymbolType(symbol);
            string? doc = GetSymbolDocumentation(symbol);
            return new HoverInfo(spanInfo, display, qualType, doc);
        }

        // Hovering over the 'return' keyword itself: show () only for bare `return;`, never for `return <expr>;`
        ReturnStatement? returnStmt = node switch
        {
            ReturnStatement r => r,
            LocalReturnStatement lr => lr.Statement,
            TopLevelReturnStatement tr => tr.Statement,
            Token tok when ancestors.Count > 0 && ancestors[^1] is ReturnStatement parentRet &&
                tok.Span.Start == parentRet.Keyword.Span.Start && tok.Span.Length == parentRet.Keyword.Span.Length => parentRet,
            _ => null
        };
        if (returnStmt is not null)
        {
            if (returnStmt.Expression is not null)
                return null;

            var kwSpan = TextSpanInfo.FromSpan(returnStmt.Keyword.Span, SyntaxTree.SourceText);
            string unitDisplay = FormatHoverType(TypeRef.EmptyTuple);
            return new HoverInfo(kwSpan, unitDisplay, unitDisplay, null);
        }

        if (TryResolveScopeOrNamespaceHover(node, ancestors, offset) is { } scopedHover)
            return scopedHover;

        if (TryResolveTypeSyntaxHover(node, ancestors) is { } typeHover)
            return typeHover;

        // Fall back to expression type hover
        if (node is Expression expr && ExpressionTypes.TryGetValue(expr, out var exprType))
        {
            string qualType = exprType.ToQualifiedString(Compilation.Context, includeModule: true);
            return new HoverInfo(spanInfo, qualType, qualType, null);
        }

        foreach (var ancestor in ancestors.AsEnumerable().Reverse())
        {
            if (ancestor is Expression aExpr && ExpressionTypes.TryGetValue(aExpr, out var aType))
            {
                string qualType = aType.ToQualifiedString(Compilation.Context, includeModule: true);
                return new HoverInfo(spanInfo, qualType, qualType, null);
            }
        }

        return null;
    }

    /// <summary>
    /// LSP Document Symbols: retrieves hierarchical symbols for the document outline.
    /// </summary>
    /// <returns>A hierarchical outline list of document symbols.</returns>
    public IReadOnlyList<DocumentSymbolInfo> GetDocumentSymbols()
    {
        var results = new List<DocumentSymbolInfo>();
        ExtractDocumentSymbols(SyntaxTree.Root.Members, results);
        return results;
    }

    /// <summary>
    /// LSP Completions: provides scoped, visibility-aware completion items at the given 1-based line and column.
    /// Excludes explicit interface-scoped operator/interface members unless explicitly viewed as that interface.
    /// </summary>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>A list of completion suggestions.</returns>
    public IReadOnlyList<CompletionItemInfo> GetCompletions(int line, int column)
    {
        var results = new List<CompletionItemInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var context = Compilation.Context;
        var source = SyntaxTree.SourceText;
        var lines = source.Lines;

        int offset = line >= 1 && line <= lines.Length
            ? Math.Clamp(lines[line - 1].Start + Math.Max(0, column - 1), 0, source.Length)
            : 0;

        var (cursorScope, currentType, currentExtension, inTypePosition, isStaticContext) = ResolveCursorContext(line, column, offset);

        // 1. Check member-access / scope-resolution trigger preceding any partial identifier
        int identStart = offset;
        while (identStart > 0 && IsIdentifierChar(source[identStart - 1]))
            identStart--;

        int opEnd = identStart - 1;
        while (opEnd >= 0 && (source[opEnd] == ' ' || source[opEnd] == '\t'))
            opEnd--;

        if (opEnd >= 1 && source[opEnd] == ':' && source[opEnd - 1] == ':')
        {
            AddScopeResolutionCompletions(opEnd - 1, currentType, currentExtension, results, seen);
            return results;
        }

        if (opEnd >= 1 && source[opEnd] == '>' && source[opEnd - 1] == '-')
        {
            if (!IsReturnArrowAtOffset(opEnd - 1))
            {
                if (TryResolveMemberReceiverBefore(opEnd - 1, cursorScope, currentType, currentExtension, out var arrowRecvType, out _, out _) &&
                    ExpressionResolutionPass.TryResolveIndirectTargetType(context, arrowRecvType, out var targetType))
                {
                    AddTypeMemberCompletions(targetType, isStaticAccess: false, isExplicitInterfaceAccess: false, currentType, currentExtension, results, seen);
                }
                return results;
            }
        }
        else if (opEnd >= 0 && source[opEnd] == '>' && identStart == offset)
        {
            // Triggered right after comparison '>' (not '->'): do not spam scope completions.
            return results;
        }
        else if (opEnd >= 0 && source[opEnd] == '.' && (opEnd == 0 || source[opEnd - 1] != '.'))
        {
            if (TryResolveNamespaceBefore(opEnd, cursorScope, out var modNs, out var nsNode))
            {
                AddNamespaceCompletions(modNs ?? context, nsNode, currentType, currentExtension, inTypePosition, results, seen);
                return results;
            }

            if (TryResolveMemberReceiverBefore(opEnd, cursorScope, currentType, currentExtension, out var recvType, out bool isStaticAccess, out bool isExplicitIface))
            {
                AddTypeMemberCompletions(recvType, isStaticAccess, isExplicitIface, currentType, currentExtension, results, seen);
                return results;
            }

            return results;
        }

        // 2. Scope & identifier completions (variables, parameters, enclosing members, active namespaces, types, keywords)
        if (!inTypePosition)
        {
            AddLexicalScopeCompletions(cursorScope, offset, isStaticContext, currentType, currentExtension, results, seen);
            if (currentType is not null || currentExtension is not null)
                AddEnclosingTypeCompletions(currentType, currentExtension, isStaticContext, results, seen);
        }

        AddActiveNamespaceAndTypeCompletions(cursorScope, currentType, currentExtension, includeValues: !inTypePosition, results, seen);
        AddCompletionKeywords(inTypePosition, results, seen);

        return results;
    }

    /// <summary>
    /// LSP Signature Help: provides signature help and active parameter index for a call at the given line/column.
    /// </summary>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>Signature help information for the active parameter and signatures, or <see langword="null"/> if not in a call.</returns>
    public SignatureHelpInfo? GetSignatureHelp(int line, int column)
    {
        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is null)
            return null;

        var call = hit.Value.Ancestors.OfType<CallExpression>().LastOrDefault();
        if (call is null && hit.Value.Node is CallExpression ce)
            call = ce;

        if (call is null)
            return null;

        Symbol? calleeSymbol = null;
        if (NodeSymbols.TryGetValue(call, out var callHandle))
            calleeSymbol = Compilation.Context.GetSymbol(callHandle);
        else if (call.Callee is not null && NodeSymbols.TryGetValue(call.Callee, out var calleeHandle))
            calleeSymbol = Compilation.Context.GetSymbol(calleeHandle);

        if (calleeSymbol is null)
            return null;

        int activeParam = 0;
        int offset = SyntaxTree.SourceText.Lines[line - 1].Start + Math.Max(0, column - 1);
        if (call.Arguments.Count != 0)
        {
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                var argSpan = call.Arguments[i].GetSpan();
                if (argSpan.HasValue && offset > argSpan.Value.End)
                    activeParam = i + 1;
            }
        }

        var sig = CreateSignatureItem(calleeSymbol);
        return new SignatureHelpInfo([sig], 0, activeParam);
    }

    /// <summary>
    /// LSP Semantic Tokens: generates non-overlapping, single-line semantic classification tokens for the entire syntax tree,
    /// covering declarations, resolved symbol references, macros, attributes, contextual keywords, operators, comments,
    /// numbers, and quoted literals with split <c>"escapeSequence"</c> spans.
    /// </summary>
    /// <returns>A list of classified semantic highlighting tokens ordered by line and column.</returns>
    public IReadOnlyList<SemanticTokenInfo> GetSemanticTokens() =>
        new SemanticTokenClassifier(this).Classify();

    // --- Private Helpers ---

    private ResolvedTree.MacroInvocationSite? FindMacroSiteAt(int line, int column)
    {
        if (MacroInvocations.Count == 0)
            return null;

        var lines = SyntaxTree.SourceText.Lines;
        if (line < 1 || line > lines.Length)
            return null;

        int offset = lines[line - 1].Start + Math.Max(0, column - 1);
        foreach (var site in MacroInvocations)
        {
            if (offset >= site.Span.Start && offset <= site.Span.End)
                return site;
        }
        return null;
    }

    private static TextSpan? GetReferenceHighlightSpan(SyntaxNode refNode) => refNode switch
    {
        CallExpression call => call.Callee switch
        {
            IdentifierNameExpression id => id.Identifier.Span,
            GenericNameExpression gen => gen.Identifier.Span,
            MemberAccessExpression ma => ma.Identifier.Span,
            ScopeResolutionExpression sr => GetReferenceHighlightSpan(sr.Member),
            _ => call.Callee.GetSpan()
        },
        MemberAccessExpression access => access.Identifier.Span,
        ScopeResolutionExpression scope => GetReferenceHighlightSpan(scope.Member),
        IdentifierNameExpression id => id.Identifier.Span,
        GenericNameExpression gen => gen.Identifier.Span,
        SimpleType st => st.Name.Span,
        GenericType gt => gt.Name.Span,
        AttributeApplication attr => attr.Name.GetSpan(),
        EnumVariantPattern evp => evp.Name.GetSpan(),
        VariablePattern vp => vp.Name.GetSpan(),
        BinaryExpression bin => bin.OperatorToken.Span,
        AssignmentExpression assign => assign.EqualsOperator.Span,
        UnaryExpression unary => unary.OperatorToken.Span,
        AsExpression asExpr => asExpr.AsKeyword.Span,
        IndexExpression idx => idx.OpenBracketToken.Span,
        FunctionTypeSyntax fn => fn.FuncKeyword.Span,
        TupleType tup => tup.OpenParen.Span,
        UniformTupleType utup => utup.OpenParen.Span,
        _ => null
    };

    private Symbol? ResolveSymbolAtNode(SyntaxNode node, List<SyntaxNode> ancestors)
    {
        if (NodeSymbols.TryGetValue(node, out var handle) &&
            ResolveBoundSymbol(node, ancestors, handle) is { } directSym)
            return directSym;

        var declared = FindDeclaredSymbol(node);
        if (declared != null)
            return declared;

        if (IsTypeSyntaxStoppingDeclarationWalk(node, ancestors))
            return null;

        if (TryResolveSpeculativeTypeMemberSymbol(node, ancestors) is { } specSym)
            return specSym;

        foreach (var ancestor in ancestors.AsEnumerable().Reverse())
        {
            if (NodeSymbols.TryGetValue(ancestor, out handle) &&
                ResolveBoundSymbol(ancestor, ancestors, handle) is { } ancestorSym)
                return ancestorSym;

            if (StopsDeclarationAncestorWalk(ancestor, ancestors))
                break;

            declared = FindDeclaredSymbol(ancestor);
            if (declared != null)
                return declared;
        }

        return null;
    }

    private static bool IsSyntheticReceiverOrVarType(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors)
    {
        if (node is not SimpleType st)
            return false;

        if (st.Name.MatchingKind is MatchingKeywordKind.Var)
            return true;

        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            if (ancestors[i] is ParameterVariableDeclarator pvd)
                return pvd.IsReceiver;
            if (ancestors[i] is Parameter or VariableDeclaration or FunctionSignature or FunctionDeclaration)
                break;
        }

        return false;
    }

    private static bool IsTypeSyntaxStoppingDeclarationWalk(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors) =>
        node is TypeSyntax && !IsSyntheticReceiverOrVarType(node, ancestors);

    private static bool StopsDeclarationAncestorWalk(SyntaxNode ancestor, IReadOnlyList<SyntaxNode> allAncestors)
    {
        if (ancestor is TypeSyntax)
        {
            int idx = ((List<SyntaxNode>)allAncestors).LastIndexOf(ancestor);
            var parentSlice = idx > 0 ? allAncestors.Take(idx).ToList() : [];
            return !IsSyntheticReceiverOrVarType(ancestor, parentSlice);
        }

        return ancestor is FunctionBody or TypeBody or Expression or PatternSyntax or LocalStatement or ReturnStatement or TopLevelReturnStatement or ThrowStatement;
    }

    private HoverInfo? TryResolveTypeSyntaxHover(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors)
    {
        TypeSyntax? targetTypeSyntax = node as TypeSyntax;
        if (targetTypeSyntax is null)
        {
            for (int i = ancestors.Count - 1; i >= 0; i--)
            {
                if (ancestors[i] is TypeSyntax ts)
                {
                    targetTypeSyntax = ts;
                    break;
                }

                if (ancestors[i] is Expression or LocalStatement or FunctionSignature or FunctionDeclaration or VariableDeclaration or Parameter)
                    break;
            }
        }

        if (targetTypeSyntax is null || IsSyntheticReceiverOrVarType(targetTypeSyntax, ancestors))
            return null;

        TypeRef resolvedType;
        if (!Compilation.Context.ResolvedTree.TryGetResolvedType(targetTypeSyntax, out resolvedType))
        {
            if (targetTypeSyntax is TupleType { Elements.Count: 0 })
                resolvedType = TypeRef.EmptyTuple;
            else
                return null;
        }

        if (resolvedType.IsError || resolvedType.IsUnresolved || resolvedType.IsInferred)
            return null;

        var typeSpan = TextSpanInfo.FromSpan(targetTypeSyntax.GetSpan() ?? node.GetSpan() ?? default, SyntaxTree.SourceText);
        string formatted = FormatHoverType(resolvedType);
        return new HoverInfo(typeSpan, formatted, formatted, null);
    }

    private Symbol? ResolveBoundSymbol(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors, SymbolHandle handle)
    {
        if (Compilation.Context.GetSymbol(handle) is { } sym)
            return sym;

        if (handle.Kind == SymbolKind.Variable)
        {
            string? expectedName = (node as NamedExpression)?.Identifier.Value;
            for (int i = ancestors.Count - 1; i >= 0; i--)
            {
                if (ancestors[i] is FunctionDeclaration fd && FindDeclaredSymbol(fd) is { } fnOrMethod)
                {
                    LocalVariableSymbol? candidate = null;
                    if (fnOrMethod is FunctionSymbol fn)
                        fn.TryGetLocalVariable(handle.ID, out candidate);
                    else if (fnOrMethod is MethodSymbol ms)
                        ms.TryGetLocalVariable(handle.ID, out candidate);

                    if (candidate is not null && (expectedName is null || candidate.Name.Text == expectedName))
                        return candidate;
                }
            }

            foreach (var fn in Compilation.Context.FunctionSymbols)
            {
                if (fn.Syntax is null &&
                    fn.TryGetLocalVariable(handle.ID, out var topLocal) &&
                    (expectedName is null || topLocal.Name.Text == expectedName))
                {
                    return topLocal;
                }
            }
        }

        return null;
    }

    private Symbol? FindDeclaredSymbol(SyntaxNode node)
    {
        var context = Compilation.Context;
        return node switch
        {
            TopLevelTypeDeclaration topType => FindDeclaredSymbol(topType.Type),
            TopLevelFunctionDeclaration topFn => FindDeclaredSymbol(topFn.Function),
            TopLevelVariableDeclaration topVar => FindDeclaredSymbol(topVar.Declaration),
            TopLevelConstantDeclaration topConst => FindDeclaredSymbol(topConst.Declaration),
            TopLevelAliasDeclaration topAlias => FindDeclaredSymbol(topAlias.Alias),
            TopLevelMacroDeclaration topMacro => FindDeclaredSymbol(topMacro.Macro),
            TopLevelAttributeDeclaration topAttr => FindDeclaredSymbol(topAttr.Attribute),
            TopLevelExtensionDeclaration topExt => FindDeclaredSymbol(topExt.Extension),
            MemberTypeDeclaration memType => FindDeclaredSymbol(memType.Type),
            MemberFunctionDeclaration memFn => FindDeclaredSymbol(memFn.Function),
            MemberFieldDeclaration memFld => FindDeclaredSymbol(memFld.Declaration),
            MemberConstantDeclaration memConst => FindDeclaredSymbol(memConst.Declaration),
            MemberAliasDeclaration memAlias => FindDeclaredSymbol(memAlias.Alias),
            MemberMacroDeclaration memMacro => FindDeclaredSymbol(memMacro.Macro),
            MemberAttributeDeclaration memAttr => FindDeclaredSymbol(memAttr.Attribute),
            LocalTypeDeclaration localType => FindDeclaredSymbol(localType.Type),
            LocalFunctionDeclaration localFn => FindDeclaredSymbol(localFn.Function),
            LocalVariableDeclarationStatement localVar => FindDeclaredSymbol(localVar.Declaration),
            LocalConstantDeclaration localConst => FindDeclaredSymbol(localConst.Declaration),
            LocalAliasDeclaration localAlias => FindDeclaredSymbol(localAlias.Alias),
            LocalMacroDeclaration localMacro => FindDeclaredSymbol(localMacro.Macro),
            LocalAttributeDeclaration localAttr => FindDeclaredSymbol(localAttr.Attribute),
            TypeDeclaration td => context.TypeSymbols.FirstOrDefault(t => t.Syntax == td)
                ?? (Symbol?)context.NestedTypeSymbols.FirstOrDefault(nt => nt.Syntax == td),
            FunctionDeclaration fd => context.FunctionSymbols.FirstOrDefault(f => f.Syntax == fd)
                ?? (Symbol?)context.MethodSymbols.FirstOrDefault(m => m.Syntax == fd),
            VariableDeclaration vd => context.GlobalVariableSymbols.FirstOrDefault(g => g.Syntax == vd)
                ?? context.FieldSymbols.FirstOrDefault(f => f.Syntax == vd)
                ?? (Symbol?)context.LocalVariableSymbols.FirstOrDefault(l => l.Syntax == vd),
            ConstantDeclaration cd => context.ConstantSymbols.FirstOrDefault(c => c.Syntax == cd),
            MemberPropertyDeclaration pd => context.PropertySymbols.FirstOrDefault(p => p.Syntax == pd),
            EnumVariant ev => context.EnumVariantSymbols.FirstOrDefault(v => v.Syntax == ev),
            MacroDeclaration md => context.MacroSymbols.FirstOrDefault(m => m.Syntax == md),
            AliasDeclaration ad => context.AliasSymbols.FirstOrDefault(a => a.Syntax == ad),
            AttributeSignature attrSig => context.AttributeSymbols.FirstOrDefault(a => a.Syntax == attrSig)
                ?? (Symbol?)context.NestedAttributeSymbols.FirstOrDefault(na => na.Syntax == attrSig),
            GenericParameterSyntax gp => context.GenericParameterSymbols.FirstOrDefault(g => g.Syntax == gp),
            ExtensionDeclaration ed => context.ExtensionSymbols.FirstOrDefault(e => e.Syntax == ed),
            Parameter p => context.ParameterSymbols.FirstOrDefault(ps => ps.Syntax == p)
            ?? (Symbol?)context.GenericParameterSymbols.FirstOrDefault(g => g.LiteralParameterSyntax == p),
            TopLevelLabelStatement or LocalLabelStatement => context.LabelSymbols.FirstOrDefault(l => l.Syntax == node),
            _ => null
        };
    }

    private static SyntaxNode? GetSymbolDeclarationSyntax(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax,
        NestedTypeSymbol nt => nt.Syntax,
        FunctionSymbol f => f.Syntax,
        MethodSymbol m => m.Syntax,
        GlobalVariableSymbol g => g.Syntax,
        FieldSymbol fld => fld.Syntax,
        LocalVariableSymbol lv => lv.DeclarationNode,
        ConstantSymbol c => c.Syntax,
        PropertySymbol prop => prop.Syntax,
        EnumVariantSymbol ev => ev.Syntax,
        MacroSymbol macro => macro.Syntax,
        AttributeSymbol attr => attr.Syntax,
        NestedAttributeSymbol nattr => nattr.Syntax,
        GenericParameterSymbol gp => gp.Syntax,
        ExtensionSymbol ext => ext.Syntax,
        ParameterSymbol p => p.Syntax,
        AliasSymbol a => a.Syntax,
        LabelSymbol lbl => lbl.Syntax,
        _ => null
    };

    private static TextSpan? GetSymbolNameSpan(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax?.Name.GetSpan(),
        NestedTypeSymbol nt => nt.Syntax?.Name.GetSpan(),
        FunctionSymbol f => f.Syntax?.Signature.Identifier.GetSpan(),
        MethodSymbol m => m.Syntax?.Signature.Identifier.GetSpan(),
        GlobalVariableSymbol g => g.Syntax?.Declarator.Identifier.GetSpan(),
        FieldSymbol fld => fld.Syntax?.Declarator.Identifier.GetSpan(),
        LocalVariableSymbol lv => lv.Syntax?.Declarator.Identifier.GetSpan()
            ?? (lv.DeclarationNode as VariablePattern)?.Name.GetSpan()
            ?? (lv.DeclarationNode as EnumVariantPattern)?.Name.GetSpan()
            ?? lv.DeclarationNode?.GetSpan(),
        ConstantSymbol c => c.Syntax?.Identifier.GetSpan(),
        PropertySymbol prop => prop.Syntax?.Identifier.GetSpan(),
        EnumVariantSymbol ev => ev.Syntax?.Name.GetSpan(),
        MacroSymbol macro => macro.Syntax.Name.GetSpan(),
        AttributeSymbol attr => attr.Syntax?.Name.GetSpan(),
        NestedAttributeSymbol nattr => nattr.Syntax?.Name.GetSpan(),
        GenericParameterSymbol gp => gp.Syntax?.Identifier.GetSpan() ?? gp.LiteralParameterSyntax?.Declarator.Identifier.GetSpan(),
        ExtensionSymbol ext => ext.Syntax?.TargetType.GetSpan(),
        ParameterSymbol p => p.Syntax?.Declarator.Identifier.GetSpan(),
        AliasSymbol a => a.Syntax?.Name.GetSpan(),
        LabelSymbol lbl => (lbl.Syntax as LocalLabelStatement)?.Identifier.GetSpan() ?? (lbl.Syntax as TopLevelLabelStatement)?.Identifier.GetSpan(),
        _ => null
    };

    private string? GetContainerName(Symbol symbol) => symbol switch
    {
        NestedTypeSymbol nt => nt.Parent.HasValue ? Compilation.Context.GetSymbol(nt.Parent.Value)?.Name.Text : null,
        MethodSymbol m => m.Parent.HasValue ? Compilation.Context.GetSymbol(m.Parent.Value)?.Name.Text : null,
        FieldSymbol fld => fld.Parent.HasValue ? Compilation.Context.GetSymbol(fld.Parent.Value)?.Name.Text : null,
        TypeSymbol t => t.ContainingNamespace != null && t.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(t.ContainingNamespace, Compilation.Context.GlobalNamespace) : null,
        FunctionSymbol f => f.ContainingNamespace != null && f.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(f.ContainingNamespace, Compilation.Context.GlobalNamespace) : null,
        GlobalVariableSymbol g => g.ContainingNamespace != null && g.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(g.ContainingNamespace, Compilation.Context.GlobalNamespace) : null,
        _ => null
    };

    private static string? GetContextLine(SourceText text, TextSpan span)
    {
        int lineIdx = span.GetStartLine(text);
        if (lineIdx >= 0 && lineIdx < text.Lines.Length)
            return text.Lines[lineIdx].ToString().TrimEnd('\r', '\n');
        return null;
    }

    private int GetOffset(int line, int column)
    {
        var lines = SyntaxTree.SourceText.Lines;
        if (line < 1 || line > lines.Length)
            return 0;
        return Math.Min(SyntaxTree.SourceText.Length, lines[line - 1].Start + Math.Max(0, column - 1));
    }

    private bool TryResolveArrowAtPosition(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out MemberAccessExpression? matchedAccess,
        out Symbol? arrowSymbol)
    {
        MemberAccessExpression? CandidateAt(SyntaxNode s) =>
            s is MemberAccessExpression ma &&
            ma.Dot.Kind == TokenKind.MinusGreaterThan &&
            offset >= ma.Dot.Span.Start &&
            offset < ma.Dot.Span.End
                ? ma
                : null;

        matchedAccess = CandidateAt(node);
        if (matchedAccess is null)
        {
            foreach (var ancestor in ancestors.AsEnumerable().Reverse())
            {
                matchedAccess = CandidateAt(ancestor);
                if (matchedAccess is not null)
                    break;
            }
        }

        if (matchedAccess is not null && ArrowOperatorReferences.TryGetValue(matchedAccess, out var arrowH))
        {
            arrowSymbol = Compilation.Context.GetSymbol(arrowH);
            return arrowSymbol is not null;
        }

        arrowSymbol = null;
        return false;
    }

    private bool TryResolveCallParenAtPosition(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out TextSpan parenSpan,
        out Symbol? callableSymbol)
    {
        Token? MatchParen(CallExpression c)
        {
            var src = c.GetSource();
            if (src is not null && !ReferenceEquals(src, SyntaxTree.SourceText))
                return null;
            if (offset >= c.OpenParen.Span.Start && offset < c.OpenParen.Span.End)
                return c.OpenParen;
            if (offset >= c.CloseParen.Span.Start && offset < c.CloseParen.Span.End)
                return c.CloseParen;
            return null;
        }

        CallExpression? matchedCall = null;
        Token? matchedToken = null;
        if (node is CallExpression directCall && MatchParen(directCall) is { } directTok)
        {
            matchedCall = directCall;
            matchedToken = directTok;
        }
        else
        {
            for (int i = ancestors.Count - 1; i >= 0; i--)
            {
                if (ancestors[i] is CallExpression ancestorCall && MatchParen(ancestorCall) is { } ancTok)
                {
                    matchedCall = ancestorCall;
                    matchedToken = ancTok;
                    break;
                }
            }
        }

        if (matchedCall is not null && matchedToken is not null)
        {
            if (SecondaryReferences.TryGetValue(matchedCall, out var secHandles))
            {
                foreach (var secH in secHandles)
                {
                    if (Compilation.Context.GetSymbol(secH) is MethodSymbol secMethod &&
                        IsCallableInvokeMethod(secMethod))
                    {
                        parenSpan = matchedToken.Span;
                        callableSymbol = secMethod;
                        return true;
                    }
                }
            }

            if (NodeSymbols.TryGetValue(matchedCall, out var callH) &&
                Compilation.Context.GetSymbol(callH) is MethodSymbol directMethod &&
                IsCallableInvokeMethod(directMethod))
            {
                parenSpan = matchedToken.Span;
                callableSymbol = directMethod;
                return true;
            }
        }

        parenSpan = default;
        callableSymbol = null;
        return false;
    }

    private static bool IsCallableInvokeMethod(MethodSymbol method) =>
        method.Flags.HasFlag(FunctionFlags.InterfaceScoped)
            ? method.ExplicitInterfaceName?.Last.Text is "Callable" or "CallableMut" or "CallableOnce"
            : method.Name.Text is "Invoke" or "Call";

    private string FormatSymbolHover(Symbol symbol)
    {
        var ctx = Compilation.Context;
        return symbol switch
        {
            FunctionSymbol f => FormatCallableHover(f, f.GenericParameters, f.Parameters, f.ReturnType, f.Flags.HasFlag(FunctionFlags.Literal)),
            MethodSymbol m => FormatCallableHover(m, m.GenericParameters, m.Parameters, m.ReturnType, m.Flags.HasFlag(FunctionFlags.Literal)),
            TypeSymbol t => t.SynthesizedClosureSignature is { } sig
                ? $"(closure) closure({string.Join(", ", sig.ParameterTypes.Select(FormatHoverType))}) -> {FormatHoverType(sig.ReturnType)}"
                : $"{t.TypeKind.ToString().ToLowerInvariant()} {ResolutionContext.GetQualifiedSymbolName(t, ctx, includeModule: true)}{FormatGenericParameterList(t.GenericParameters)}{FormatWhereClauses(t.GenericParameters)}",
            NestedTypeSymbol nt => $"{nt.TypeKind.ToString().ToLowerInvariant()} {ResolutionContext.GetQualifiedSymbolName(nt, ctx, includeModule: true)}{FormatGenericParameterList(nt.GenericParameters)}{FormatWhereClauses(nt.GenericParameters)}",
            GlobalVariableSymbol g => $"(global) {FormatVariableDeclaration(g.Flags, g.Type, ResolutionContext.GetQualifiedSymbolName(g, ctx, includeModule: true))}",
            LocalVariableSymbol lv => $"(local) {FormatVariableDeclaration(lv.Flags, lv.Type, lv.Name.Text)}",
            ConstantSymbol c => $"(constant) {FormatHoverType(c.Type)} {ResolutionContext.GetQualifiedSymbolName(c, ctx, includeModule: true)}",
            FieldSymbol fld => $"(field) {FormatVariableDeclaration(fld.Flags, fld.Type, ResolutionContext.GetQualifiedSymbolName(fld, ctx, includeModule: true))}",
            ParameterSymbol p => $"(parameter) {FormatParameterDeclaration(p, includeReceiverType: true)}",
            PropertySymbol prop => $"(property) {FormatHoverType(prop.Type)} {ResolutionContext.GetQualifiedSymbolName(prop, ctx, includeModule: true)}",
            EnumVariantSymbol ev => $"(variant) {ResolutionContext.GetQualifiedSymbolName(ev, ctx, includeModule: true)}",
            MacroSymbol macro => $"(macro) ${macro.Name.Text}",
            GenericParameterSymbol gp => FormatGenericParameterHover(gp),
            AttributeSymbol attr => $"attribute {ResolutionContext.GetQualifiedSymbolName(attr, ctx, includeModule: true)}",
            NestedAttributeSymbol nattr => $"attribute {ResolutionContext.GetQualifiedSymbolName(nattr, ctx, includeModule: true)}",
            ExtensionSymbol ext => $"extension{FormatGenericParameterList(ext.GenericParameters)} {FormatHoverType(ext.TargetTypeRef)}{FormatWhereClauses(ext.GenericParameters)}",
            AliasSymbol a => $"alias {ResolutionContext.GetAliasDeclarationQualifiedName(a, ctx, includeModule: true)}{FormatGenericParameterList(a.GenericParameters)}{FormatWhereClauses(a.GenericParameters)} = {FormatHoverType(a.Target)}",
            LabelSymbol lbl => $"(label) {lbl.Name.Text}",
            _ => symbol.Name.Text
        };
    }

    private string FormatCallableHover(
        Symbol callable,
        IReadOnlyList<SymbolHandle> gpHandles,
        IReadOnlyList<SymbolHandle> paramHandles,
        TypeRef returnType,
        bool isLiteral)
    {
        string kw = isLiteral ? "literal" : "func";
        string qualName = ResolutionContext.GetQualifiedSymbolName(callable, Compilation.Context, includeModule: true);
        return $"{kw} {qualName}{FormatGenericParameterList(gpHandles)}({FormatParameterList(paramHandles)}) -> {FormatHoverType(returnType)}{FormatWhereClauses(gpHandles)}";
    }

    private bool TryResolveLiteralHover(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out HoverInfo? hover)
    {
        LiteralExpression? litExpr = node as LiteralExpression
            ?? (ancestors.Count > 0 ? ancestors[^1] as LiteralExpression : null);
        if (litExpr is null)
        {
            hover = null;
            return false;
        }

        int suffixLen = litExpr.HasSuffix ? litExpr.Literal.GetSuffixSpan().Length : 0;
        if (suffixLen > 0 && suffixLen <= litExpr.Literal.Span.Length)
        {
            var suffixSpan = new TextSpan(litExpr.Literal.Span.End - suffixLen, suffixLen);
            if (offset >= suffixSpan.Start && offset <= litExpr.Literal.Span.End)
            {
                if (NodeSymbols.TryGetValue(litExpr, out var litSymH) &&
                    ResolveBoundSymbol(litExpr, ancestors, litSymH) is { } suffixSym)
                {
                    hover = new HoverInfo(
                        TextSpanInfo.FromSpan(suffixSpan, SyntaxTree.SourceText),
                        FormatSymbolHover(suffixSym),
                        GetQualifiedSymbolType(suffixSym),
                        GetSymbolDocumentation(suffixSym));
                    return true;
                }

                hover = null;
                return true;
            }
        }

        var valueSpan = suffixLen > 0 && suffixLen <= litExpr.Literal.Span.Length
            ? new TextSpan(litExpr.Literal.Span.Start, litExpr.Literal.Span.Length - suffixLen)
            : litExpr.Literal.Span;

        if (ExpressionTypes.TryGetValue(litExpr, out var litType) &&
            !litType.IsError &&
            !litType.IsUnresolved &&
            !litType.IsInferred)
        {
            string formatted = FormatHoverType(litType);
            hover = new HoverInfo(
                TextSpanInfo.FromSpan(valueSpan, SyntaxTree.SourceText),
                formatted,
                formatted,
                null);
            return true;
        }

        hover = null;
        return true;
    }

    private string FormatHoverType(TypeRef type)
    {
        if (type.SpecialType is FunctionSemanticType { IsDelegate: false } fn)
            return $"func({string.Join(", ", fn.ParameterTypes.Select(FormatHoverType))}) -> {FormatHoverType(fn.ReturnType)}";

        return type.ToQualifiedString(Compilation.Context, includeModule: true);
    }

    private string FormatGenericParameterList(IReadOnlyList<SymbolHandle> genericParameterHandles)
    {
        if (genericParameterHandles.Count == 0)
            return string.Empty;

        var parts = new List<string>(genericParameterHandles.Count);
        foreach (var gpH in genericParameterHandles)
        {
            if (Compilation.Context.GetGenericParameterSymbol(gpH) is { } gp)
                parts.Add(FormatGenericParameterSignature(gp));
        }
        return parts.Count > 0 ? $"<{string.Join(", ", parts)}>" : string.Empty;
    }

    private string FormatGenericParameterSignature(GenericParameterSymbol gp)
    {
        var sb = new System.Text.StringBuilder();
        if (gp.ParameterKind == GenericParameterKind.This)
            sb.Append("this ");
        sb.Append(gp.Name.Text);
        if (gp.ParameterKind == GenericParameterKind.Integer)
            sb.Append(" : int");
        else if (gp.ParameterKind == GenericParameterKind.Float)
            sb.Append(" : float");
        else if (gp.ParameterKind == GenericParameterKind.Str)
            sb.Append(" : str");
        else if (gp.ParameterKind == GenericParameterKind.Char)
            sb.Append(" : char");
        if (gp.IsVariadic)
            sb.Append("...");
        if (gp.HasSelfDefault)
            sb.Append(" = this");
        else if (gp.DefaultType is { } dt && !dt.IsError && !dt.IsUnresolved)
            sb.Append(" = ").Append(FormatHoverType(dt));
        return sb.ToString();
    }

    private string FormatGenericParameterHover(GenericParameterSymbol gp)
    {
        string clause = FormatWhereClauseForParameter(gp);
        string sig = FormatGenericParameterSignature(gp);
        return string.IsNullOrEmpty(clause)
            ? $"(type parameter) {sig}"
            : $"(type parameter) {sig} {clause}";
    }

    private string FormatWhereClauses(IReadOnlyList<SymbolHandle> genericParameterHandles)
    {
        if (genericParameterHandles.Count == 0)
            return string.Empty;

        var clauses = new List<string>();
        foreach (var gpH in genericParameterHandles)
        {
            if (Compilation.Context.GetGenericParameterSymbol(gpH) is not { } gp)
                continue;
            string single = FormatWhereClauseForParameter(gp);
            if (!string.IsNullOrEmpty(single))
                clauses.Add(single);
        }
        return clauses.Count > 0 ? " " + string.Join(" ", clauses) : string.Empty;
    }

    private string FormatWhereClauseForParameter(GenericParameterSymbol gp)
    {
        var constraints = gp.Constraints
            .Where(c => !c.IsError && !c.IsUnresolved)
            .Select(FormatHoverType)
            .ToList();
        return constraints.Count > 0
            ? $"where {gp.Name.Text} : {string.Join(", ", constraints)}"
            : string.Empty;
    }

    private string FormatVariableDeclaration(VariableFlags flags, TypeRef type, string name)
    {
        var prefix = new List<string>();
        if (flags.HasFlag(VariableFlags.Static))
            prefix.Add("static");
        if (flags.HasFlag(VariableFlags.Mut) && type.SpecialType is not AliasSemanticType { IsMutable: true })
            prefix.Add("mut");
        string modifiers = prefix.Count > 0 ? string.Join(" ", prefix) + " " : string.Empty;
        return $"{modifiers}{FormatHoverType(type)} {name}";
    }

    private string FormatParameterList(IReadOnlyList<SymbolHandle> parameterHandles) =>
        string.Join(", ", parameterHandles
            .Select(Compilation.Context.GetParameterSymbol)
            .Where(p => p != null)
            .Select(p => FormatParameterDeclaration(p!, includeReceiverType: false)));

    private string FormatParameterDeclaration(ParameterSymbol p, bool includeReceiverType)
    {
        if (p.IsReceiver)
        {
            if (includeReceiverType)
                return $"{FormatHoverType(p.Type)} this";

            return p.ReceiverKind switch
            {
                ReceiverKind.Value => "this",
                ReceiverKind.Reference => "this&",
                ReceiverKind.MutReference => "this mut&",
                ReceiverKind.Pointer => "this*",
                ReceiverKind.MutPointer => "this mut*",
                ReceiverKind.Alias => "&this",
                ReceiverKind.MutAlias => "mut &this",
                ReceiverKind.UnsafeAlias => "*this",
                ReceiverKind.MutUnsafeAlias => "mut *this",
                _ => "this"
            };
        }

        return $"{FormatHoverType(p.Type)} {p.Name.Text}";
    }

    private string? GetQualifiedSymbolType(Symbol symbol) => symbol switch
    {
        FunctionSymbol f => FormatFunctionFirstClassType(f.ReturnType, f.Parameters, f.EnclosingScope, isDelegate: false),
        MethodSymbol m => FormatFunctionFirstClassType(m.ReturnType, m.Parameters, m.EnclosingScope, isDelegate: !m.Flags.HasFlag(FunctionFlags.Static)),
        TypeSymbol t => t.SynthesizedClosureSignature is { } sig
            ? $"closure({string.Join(", ", sig.ParameterTypes.Select(pt => pt.ToQualifiedString(Compilation.Context, includeModule: true)))}) -> {sig.ReturnType.ToQualifiedString(Compilation.Context, includeModule: true)}"
            : ResolutionContext.GetQualifiedSymbolName(t, Compilation.Context, includeModule: true),
        NestedTypeSymbol nt => ResolutionContext.GetQualifiedSymbolName(nt, Compilation.Context, includeModule: true),
        GlobalVariableSymbol g => FormatValueSymbolQualifiedType(g.Type, g.EnclosingScope),
        LocalVariableSymbol lv => FormatValueSymbolQualifiedType(lv.Type, lv.EnclosingScope),
        ConstantSymbol c => c.Type.ToQualifiedString(Compilation.Context, includeModule: true),
        FieldSymbol fld => FormatValueSymbolQualifiedType(fld.Type, fld.EnclosingScope),
        ParameterSymbol p => FormatValueSymbolQualifiedType(p.Type, p.EnclosingScope),
        PropertySymbol prop => FormatValueSymbolQualifiedType(prop.Type, prop.EnclosingScope),
        EnumVariantSymbol ev => ev.ContainingType != default
            ? ResolutionContext.GetQualifiedSymbolName(ev.ContainingType, Compilation.Context, includeModule: true)
            : null,
        _ => null
    };

    private string FormatValueSymbolQualifiedType(TypeRef type, Scope scope)
    {
        if (type.SpecialType is FunctionSemanticType fn)
            return FormatFunctionFirstClassType(fn.ReturnType, fn.ParameterTypes, scope, fn.IsDelegate);

        return type.ToQualifiedString(Compilation.Context, includeModule: true);
    }

    private string FormatFunctionFirstClassType(TypeRef returnType, IReadOnlyList<SymbolHandle> parameterHandles, Scope scope, bool isDelegate)
    {
        var paramTypes = new List<TypeRef>(parameterHandles.Count);
        foreach (var pH in parameterHandles)
        {
            if (Compilation.Context.GetParameterSymbol(pH) is { } p)
                paramTypes.Add(p.Type);
        }

        return FormatFunctionFirstClassType(returnType, paramTypes, scope, isDelegate);
    }

    private string FormatFunctionFirstClassType(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes, Scope scope, bool isDelegate)
    {
        var ctx = Compilation.Context;
        string intrinsicName = isDelegate ? KnownIntrinsics.Delegate : KnownIntrinsics.Function;
        string fnTypeName = (ctx.DiscoveredIntrinsics.TryGet(intrinsicName, out var fnH))
            ? ResolutionContext.GetQualifiedSymbolName(fnH, ctx, includeModule: true)
            : intrinsicName;

        var args = new List<string>(1 + parameterTypes.Count)
        {
            returnType.ToQualifiedString(ctx, includeModule: true)
        };
        foreach (var paramType in parameterTypes)
            args.Add(paramType.ToQualifiedString(ctx, includeModule: true));

        return $"{fnTypeName}<{string.Join(", ", args)}>";
    }

    private static string? GetSymbolDocumentation(Symbol symbol)
    {
        var syntax = GetSymbolDeclarationSyntax(symbol);
        if (syntax == null)
            return null;

        var token = SyntaxSpan.GetFirstToken(syntax);
        if (token != null && token.LeadingTrivia != null && token.LeadingTrivia.Length > 0)
        {
            var source = syntax.GetSource() ?? token.Source;
            var docLines = token.LeadingTrivia
                .Where(tr => tr.Kind == SyntaxTriviaKind.SingleLineComment || tr.Kind == SyntaxTriviaKind.MultiLineComment)
                .Select(tr => source.ToString(tr.Span).TrimStart('/', '*', ' '))
                .ToList();

            if (docLines.Count > 0)
                return string.Join(Environment.NewLine, docLines);
        }

        return null;
    }

    private static string GetNameText(NamedSyntax? name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        QualifiedName q => string.Join(".", q.Parts.Select(GetNameText)),
        _ => name?.ToString() ?? string.Empty
    };

    /// <summary>
    /// Creates a document symbol only when it has a non-empty name (or falls back for containers with valid children)
    /// and clamps selection spans inside the enclosing range for LSP compliance during incomplete edits.
    /// </summary>
    private DocumentSymbolInfo? TryCreateDocumentSymbol(
        string? name,
        string kind,
        TextSpan span,
        TextSpan selectionSpan,
        string? detail = null,
        List<DocumentSymbolInfo>? children = null)
    {
        bool hasChildren = children is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(name))
        {
            if (!hasChildren)
                return null;
            name = "<unnamed>";
        }

        if (selectionSpan.Start < span.Start || selectionSpan.End > span.End)
            selectionSpan = span;

        return new DocumentSymbolInfo(
            name,
            kind,
            TextSpanInfo.FromSpan(span, SyntaxTree.SourceText),
            TextSpanInfo.FromSpan(selectionSpan, SyntaxTree.SourceText),
            detail,
            hasChildren ? children : null);
    }

    private void AddDocumentSymbol(
        List<DocumentSymbolInfo> results,
        string? name,
        string kind,
        TextSpan span,
        TextSpan selectionSpan,
        string? detail = null,
        List<DocumentSymbolInfo>? children = null)
    {
        if (TryCreateDocumentSymbol(name, kind, span, selectionSpan, detail, children) is { } sym)
            results.Add(sym);
    }

    private void ExtractDocumentSymbols(IEnumerable<TopLevel> members, List<DocumentSymbolInfo> results)
    {
        foreach (var member in members)
        {
            if (member.GetSource() is { } memSrc && !ReferenceEquals(memSrc, SyntaxTree.SourceText))
                continue;

            switch (member)
            {
                case NamespaceDeclaration nsDecl:
                    {
                        var span = nsDecl.GetSpan() ?? default;
                        var nameSpan = nsDecl.Name.GetSpan() ?? span;
                        var children = new List<DocumentSymbolInfo>();
                        if (nsDecl.Body is NamespaceBlockBody nsBlock)
                            ExtractDocumentSymbols(nsBlock.Members, children);
                        AddDocumentSymbol(results, GetNameText(nsDecl.Name), "namespace", span, nameSpan, null, children);
                        break;
                    }
                case TopLevelTypeDeclaration topType:
                    {
                        if (BuildTypeDocumentSymbol(topType.Type) is { } typeSym)
                            results.Add(typeSym);
                        break;
                    }
                case TopLevelFunctionDeclaration topFn:
                    {
                        var fn = topFn.Function;
                        var span = fn.GetSpan() ?? default;
                        var nameSpan = fn.Signature.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(fn.Signature.Identifier), "function", span, nameSpan, fn.Signature.ReturnType?.ToString());
                        break;
                    }
                case TopLevelVariableDeclaration topVar:
                    {
                        var varDecl = topVar.Declaration;
                        var span = varDecl.GetSpan() ?? default;
                        var nameSpan = varDecl.Declarator.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(varDecl.Declarator.Identifier), "variable", span, nameSpan, varDecl.Type.ToString());
                        break;
                    }
                case TopLevelConstantDeclaration topConst:
                    {
                        var cd = topConst.Declaration;
                        var span = cd.GetSpan() ?? default;
                        var nameSpan = cd.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(cd.Identifier), "constant", span, nameSpan, cd.Type?.ToString());
                        break;
                    }
                case TopLevelMacroDeclaration topMacro:
                    {
                        var md = topMacro.Macro;
                        var span = md.GetSpan() ?? default;
                        var nameSpan = md.Name.GetSpan() ?? span;
                        var macroName = string.IsNullOrWhiteSpace(md.Name.Value) ? string.Empty : "$" + md.Name.Value;
                        AddDocumentSymbol(results, macroName, "macro", span, nameSpan);
                        break;
                    }
                case TopLevelAliasDeclaration topAlias:
                    {
                        var ad = topAlias.Alias;
                        var span = ad.GetSpan() ?? default;
                        var nameSpan = ad.Name.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(ad.Name), "type", span, nameSpan, ad.Target.ToString());
                        break;
                    }
                case TopLevelExtensionDeclaration topExt:
                    {
                        var ed = topExt.Extension;
                        var span = ed.GetSpan() ?? default;
                        var nameSpan = ed.TargetType.GetSpan() ?? span;
                        var children = new List<DocumentSymbolInfo>();
                        ExtractTypeBodyMembers(ed.Body, children);
                        var targetText = ed.TargetType.ToString();
                        var extName = string.IsNullOrWhiteSpace(targetText) ? string.Empty : $"extension {targetText}";
                        AddDocumentSymbol(results, extName, "struct", span, nameSpan, null, children);
                        break;
                    }
            }
        }
    }

    private DocumentSymbolInfo? BuildTypeDocumentSymbol(TypeDeclaration td)
    {
        var span = td.GetSpan() ?? default;
        var nameSpan = td.Name.GetSpan() ?? span;
        var children = new List<DocumentSymbolInfo>();
        ExtractTypeBodyMembers(td.Body, children);

        return TryCreateDocumentSymbol(
            GetNameText(td.Name),
            td.Kind.ToString().ToLowerInvariant(),
            span,
            nameSpan,
            null,
            children);
    }

    private void ExtractTypeBodyMembers(TypeBody body, List<DocumentSymbolInfo> children)
    {
        if (body is TypeEnumBody enumBody)
        {
            foreach (var variant in enumBody.Variants)
            {
                var vSpan = variant.GetSpan() ?? default;
                var vNameSpan = variant.Name.GetSpan() ?? vSpan;
                AddDocumentSymbol(children, GetNameText(variant.Name), "enumMember", vSpan, vNameSpan);
            }
            ExtractMemberListSymbols(enumBody.Members, children);
        }
        else if (body is TypeBlockBody block)
        {
            ExtractMemberListSymbols(block.Members, children);
        }
    }

    private void ExtractMemberListSymbols(IEnumerable<Member> members, List<DocumentSymbolInfo> children)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case MemberTypeDeclaration memType:
                    if (BuildTypeDocumentSymbol(memType.Type) is { } nestedSym)
                        children.Add(nestedSym);
                    break;
                case MemberFunctionDeclaration memFn:
                    {
                        var fn = memFn.Function;
                        var mSpan = fn.GetSpan() ?? default;
                        var mNameSpan = fn.Signature.Identifier.GetSpan() ?? mSpan;
                        AddDocumentSymbol(children, GetNameText(fn.Signature.Identifier), "method", mSpan, mNameSpan, fn.Signature.ReturnType?.ToString());
                        break;
                    }
                case MemberFieldDeclaration memFld:
                    {
                        var fld = memFld.Declaration;
                        var fSpan = fld.GetSpan() ?? default;
                        var fNameSpan = fld.Declarator.Identifier.GetSpan() ?? fSpan;
                        AddDocumentSymbol(children, GetNameText(fld.Declarator.Identifier), "field", fSpan, fNameSpan, fld.Type.ToString());
                        break;
                    }
                case MemberPropertyDeclaration memProp:
                    {
                        var pSpan = memProp.GetSpan() ?? default;
                        var pNameSpan = memProp.Identifier.GetSpan() ?? pSpan;
                        AddDocumentSymbol(children, GetNameText(memProp.Identifier), "property", pSpan, pNameSpan, memProp.Type.ToString());
                        break;
                    }
                case MemberConstantDeclaration memConst:
                    {
                        var cd = memConst.Declaration;
                        var cSpan = cd.GetSpan() ?? default;
                        var cNameSpan = cd.Identifier.GetSpan() ?? cSpan;
                        AddDocumentSymbol(children, GetNameText(cd.Identifier), "constant", cSpan, cNameSpan, cd.Type?.ToString());
                        break;
                    }
            }
        }
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private (int Line, int Column) GetLineCol(int offset)
    {
        var text = SyntaxTree.SourceText;
        int clamped = Math.Clamp(offset, 0, text.Length);
        int line = text.GetLineIndex(clamped) + 1;
        int col = clamped - text.Lines[line - 1].Start + 1;
        return (line, col);
    }

    private (Scope Scope, SymbolHandle? CurrentType, ExtensionSymbol? CurrentExtension, bool InTypePosition, bool IsStaticContext)
        ResolveCursorContext(int line, int column, int offset)
    {
        var context = Compilation.Context;
        var fileScope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        Scope scope = fileScope;
        SymbolHandle enclosingSym = default;
        bool inTypePos = false;
        bool isStatic = true;

        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is not null)
        {
            var chain = new List<SyntaxNode>(hit.Value.Ancestors.Count + 1);
            chain.AddRange(hit.Value.Ancestors);
            chain.Add(hit.Value.Node);

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var node = chain[i];
                if (ReferenceEquals(scope, fileScope))
                {
                    scope = context.GetSyntaxScope(node, scope);
                    if (ReferenceEquals(scope, fileScope) && node is FunctionDeclaration fd)
                        scope = context.GetSyntaxScope(fd.Body, scope);
                }

                if (enclosingSym == default && FindDeclaredSymbol(node) is { } declSym)
                {
                    if (declSym is FunctionSymbol or MethodSymbol or PropertySymbol or TypeSymbol or NestedTypeSymbol or ExtensionSymbol)
                    {
                        enclosingSym = ResolutionContext.GetHandle(declSym);
                        isStatic = declSym switch
                        {
                            MethodSymbol m => m.Flags.HasFlag(FunctionFlags.Static),
                            PropertySymbol p => p.Flags.HasFlag(FunctionFlags.Static),
                            _ => true
                        };
                    }
                }

                if (node is TypeSyntax or TypeConstraint && !IsSpeculativeStatementStartType(node, chain, i))
                    inTypePos = true;
            }
        }

        // Also check lexical tokens immediately preceding cursor for incomplete declarations/type positions (e.g. 'Int32 ' -> identifier, '-> ' or ': ' -> type)
        if (!inTypePos && offset > 0)
            inTypePos = LooksLikeTypeAnnotationPosition(offset);

        VisibilityAnalysisPass.ResolveEnclosingContext(context, enclosingSym, out var curType, out var curExt);
        return (scope, curType, curExt, inTypePos, isStatic);
    }

    private bool IsSpeculativeStatementStartType(SyntaxNode node, IReadOnlyList<SyntaxNode> chain, int nodeIndex)
    {
        if (node is not TypeSyntax)
            return false;

        for (int j = nodeIndex - 1; j >= 0; j--)
        {
            if (chain[j] is LocalVariableDeclarationStatement localDecl)
                return IsSpeculativeUnclosedVarDecl(localDecl.Declaration, localDecl.Semicolon);

            if (chain[j] is TopLevelVariableDeclaration topVar)
                return IsSpeculativeUnclosedVarDecl(topVar.Declaration, topVar.Semicolon);

            if (chain[j] is FunctionDeclaration or TypeDeclaration or Parameter)
                return false;
        }

        return false;
    }

    private bool IsSpeculativeUnclosedVarDecl(VariableDeclaration vd, Token semicolon)
    {
        if (vd.Modifiers.Count > 0)
            return false;
        if (semicolon.Kind == TokenKind.MissingToken)
            return true;
        if (vd.Type.GetSpan() is { } tSpan && vd.Declarator.GetSpan() is { } dSpan)
        {
            var src = SyntaxTree.SourceText;
            return src.GetLineIndex(Math.Clamp(tSpan.End, 0, src.Length)) < src.GetLineIndex(Math.Clamp(dSpan.Start, 0, src.Length));
        }
        return false;
    }

    private bool LooksLikeTypeAnnotationPosition(int offset)
    {
        var text = SyntaxTree.SourceText;
        int pos = offset - 1;
        while (pos >= 0 && IsIdentifierChar(text[pos]))
            pos--;
        while (pos >= 0 && (text[pos] == ' ' || text[pos] == '\t'))
            pos--;
        if (pos >= 1 && text[pos] == '>' && text[pos - 1] == '-')
            return IsReturnArrowAtOffset(pos - 1);
        return false;
    }

    private bool IsReturnArrowAtOffset(int arrowStartOffset)
    {
        var (ln, col) = GetLineCol(arrowStartOffset + 1);
        var hit = FindNodeAndAncestorsAt(ln, col);
        if (hit is null)
            return false;

        foreach (var node in hit.Value.Ancestors.Prepend(hit.Value.Node))
        {
            if (node is FunctionSignature sig && sig.ArrowToken is { } arr &&
                arr.Span.Start <= arrowStartOffset && arrowStartOffset < arr.Span.End)
                return true;
            if (node is FunctionTypeSyntax fts && fts.ArrowToken is { } ftArr &&
                ftArr.Span.Start <= arrowStartOffset && arrowStartOffset < ftArr.Span.End)
                return true;
        }
        return false;
    }

    private void AddScopeResolutionCompletions(
        int colonColonStart,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        string? qualifier = ReadIdentifierBefore(colonColonStart);
        if (string.IsNullOrEmpty(qualifier))
            return;

        var context = Compilation.Context;
        foreach (var mod in ResolveCompletionModuleTargets(context, qualifier))
            AddNamespaceCompletions(mod, mod.GlobalNamespace, currentType, currentExtension, typesOnly: false, results, seen);
    }

    private string? ReadIdentifierBefore(int offset)
    {
        var text = SyntaxTree.SourceText;
        int end = offset;
        while (end > 0 && (text[end - 1] == ' ' || text[end - 1] == '\t'))
            end--;
        int start = end;
        while (start > 0 && IsIdentifierChar(text[start - 1]))
            start--;
        return start < end ? text.ToString(new TextSpan(start, end - start)) : null;
    }

    private bool TryResolveNamespaceBefore(
        int dotOffset,
        Scope scope,
        out ResolutionContext? targetModule,
        out NamespaceTrieNode nsNode)
    {
        targetModule = null;
        nsNode = null!;

        var chain = ReadQualifiedIdentifierChainBefore(dotOffset, out string? modQualifier);
        if (chain.Count == 0)
            return false;

        var context = Compilation.Context;
        if (modQualifier is not null)
        {
            foreach (var mod in ResolveCompletionModuleTargets(context, modQualifier))
            {
                if (WalkNamespaceNode(mod.GlobalNamespace, chain) is { } found &&
                    ResolutionContext.HasOwnedSymbolsInSubtree(found, mod.ProjectId))
                {
                    targetModule = mod;
                    nsNode = found;
                    return true;
                }
            }
            return false;
        }

        foreach (var mod in GetAllSearchModules(context))
        {
            if (WalkNamespaceNode(mod.GlobalNamespace, chain) is { } globalFound)
            {
                targetModule = mod;
                nsNode = globalFound;
                return true;
            }
        }

        foreach (var dir in GetActiveSearchNamespaces().Skip(1))
        {
            if (WalkNamespaceNode(dir, chain) is { } subFound)
            {
                targetModule = context;
                nsNode = subFound;
                return true;
            }
        }

        return false;
    }

    private static NamespaceTrieNode? WalkNamespaceNode(NamespaceTrieNode root, IReadOnlyList<string> parts)
    {
        var cur = root;
        foreach (var part in parts)
        {
            if (!cur.Next.TryGetValue(new SymbolPart(part), out var next))
                return null;
            cur = next;
        }
        return cur;
    }

    private List<(string Name, bool FollowsArrow)> ReadMemberAccessChainBefore(int opOffset, out string? moduleQualifier)
    {
        moduleQualifier = null;
        var text = SyntaxTree.SourceText;
        var parts = new List<(string Name, bool FollowsArrow)>();
        int pos = opOffset;

        while (true)
        {
            while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                pos--;
            if (pos > 0 && text[pos - 1] == '>')
            {
                int depth = 1;
                pos--;
                while (pos > 0 && depth > 0)
                {
                    pos--;
                    if (text[pos] == '>') depth++;
                    else if (text[pos] == '<') depth--;
                }
                while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                    pos--;
            }
            int end = pos;
            while (pos > 0 && IsIdentifierChar(text[pos - 1]))
                pos--;
            if (pos == end)
                break;

            string ident = text.ToString(new TextSpan(pos, end - pos));
            int sepEnd = pos;
            while (sepEnd > 0 && (text[sepEnd - 1] == ' ' || text[sepEnd - 1] == '\t'))
                sepEnd--;
            if (sepEnd >= 2 && text[sepEnd - 1] == ':' && text[sepEnd - 2] == ':')
            {
                parts.Add((ident, false));
                moduleQualifier = ReadIdentifierBefore(sepEnd - 2);
                break;
            }
            if (sepEnd >= 2 && text[sepEnd - 1] == '>' && text[sepEnd - 2] == '-')
            {
                parts.Add((ident, true));
                pos = sepEnd - 2;
                continue;
            }
            if (sepEnd >= 1 && text[sepEnd - 1] == '.')
            {
                parts.Add((ident, false));
                pos = sepEnd - 1;
                continue;
            }

            parts.Add((ident, false));
            break;
        }

        parts.Reverse();
        return parts;
    }

    private List<string> ReadQualifiedIdentifierChainBefore(int dotOffset, out string? moduleQualifier)
    {
        var chain = ReadMemberAccessChainBefore(dotOffset, out moduleQualifier);
        return chain.Select(c => c.Name).ToList();
    }

    private bool TryResolveMemberReceiverBefore(
        int opOffset,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out TypeRef receiverType,
        out bool isStaticAccess,
        out bool isExplicitInterfaceAccess)
    {
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;
        isExplicitInterfaceAccess = false;

        int probeOffset = opOffset - 1;
        while (probeOffset >= 0 && (SyntaxTree.SourceText[probeOffset] == ' ' || SyntaxTree.SourceText[probeOffset] == '\t'))
            probeOffset--;
        if (probeOffset < 0)
            return false;

        var (ln, col) = GetLineCol(probeOffset);
        var hit = FindNodeAndAncestorsAt(ln, col);
        if (hit is not null)
        {
            Expression? receiver = null;
            var mae = hit.Value.Ancestors.Prepend(hit.Value.Node)
                .OfType<MemberAccessExpression>()
                .FirstOrDefault(m => m.Dot.Span.Start == opOffset);
            if (mae is not null)
                receiver = mae.Expression;
            else
                receiver = hit.Value.Ancestors.Prepend(hit.Value.Node).OfType<Expression>()
                    .FirstOrDefault(e => e.GetSpan() is { } sp && sp.End <= opOffset);

            if (receiver is TypeAsExpression typeAs &&
                ExpressionTypes.TryGetValue(typeAs, out var ifaceType))
            {
                receiverType = ifaceType;
                isStaticAccess = false;
                isExplicitInterfaceAccess = true;
                return true;
            }

            if (receiver is TypeExpression typeExpr &&
                ExpressionTypes.TryGetValue(typeExpr, out var explicitType))
            {
                receiverType = explicitType;
                isStaticAccess = true;
                return true;
            }

            if (receiver is not null)
            {
                if (NodeSymbols.TryGetValue(receiver, out var symH) &&
                    Compilation.Context.GetSymbol(symH) is TypeSymbol or NestedTypeSymbol or AliasSymbol)
                {
                    receiverType = ExpressionTypes.TryGetValue(receiver, out var staticTyped) && !staticTyped.IsUnresolved && !staticTyped.IsError
                        ? staticTyped
                        : TypeRef.Resolved(symH);
                    isStaticAccess = true;
                    return true;
                }

                if (ExpressionTypes.TryGetValue(receiver, out var exprType) &&
                    !exprType.IsUnresolved && !exprType.IsError && !exprType.IsInferred && !exprType.IsLiteral)
                {
                    receiverType = exprType;
                    isStaticAccess = receiver is NamedExpression ne && ne.Identifier.MatchingKind is not MatchingKeywordKind.This &&
                        exprType.Handle is { } eh && Compilation.Context.GetTypeSymbol(eh)?.Name.Text == ne.Identifier.Value;
                    return true;
                }

                if (receiver is LiteralExpression litExpr &&
                    TryResolveLiteralCompletionReceiverType(
                        litExpr.Literal.Kind is TokenKind.Float ? CompileTimeLiteralKind.Float
                            : litExpr.Literal.Kind is TokenKind.String ? CompileTimeLiteralKind.Str
                            : litExpr.Literal.Kind is TokenKind.Char ? CompileTimeLiteralKind.Char
                            : CompileTimeLiteralKind.Int,
                        opOffset,
                        hit.Value.Ancestors,
                        cursorScope,
                        out var litReceiverType))
                {
                    receiverType = litReceiverType;
                    isStaticAccess = false;
                    return true;
                }
            }
        }

        if (TryLexLiteralKindBefore(probeOffset, out var lexicalLitKind) &&
            TryResolveLiteralCompletionReceiverType(
                lexicalLitKind,
                opOffset,
                hit?.Ancestors,
                cursorScope,
                out var lexLitReceiverType))
        {
            receiverType = lexLitReceiverType;
            isStaticAccess = false;
            return true;
        }

        // Lexical fallback when AST did not bind incomplete member access (e.g. 'Int32.', 'list.', or 'map.entries.')
        var memberChain = ReadMemberAccessChainBefore(opOffset, out string? modQualifier);
        if (memberChain.Count == 0)
            return false;

        if (!memberChain.Any(c => c.FollowsArrow) &&
            TryResolveTypeByChain(memberChain.Select(c => c.Name).ToList(), modQualifier, cursorScope, currentType, currentExtension, out var resolvedStaticType))
        {
            // Prefer local value/variable binding if root is a local/parameter in single-hop or instance chain
            if (modQualifier is not null || !TryResolveRootValueReceiver(memberChain[0].Name, cursorScope, currentType, currentExtension, out _, out _, out _))
            {
                receiverType = resolvedStaticType;
                isStaticAccess = true;
                return true;
            }
        }

        if (modQualifier is null && TryResolveValueMemberChain(memberChain, cursorScope, currentType, currentExtension, out _, out receiverType, out isStaticAccess))
            return true;

        return false;
    }

    private Symbol? TryResolveSpeculativeTypeMemberSymbol(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors)
    {
        SimpleType? targetSimple = node as SimpleType;
        if (targetSimple is null && node is Token && ancestors.Count > 0 && ancestors[^1] is SimpleType parentSimple)
            targetSimple = parentSimple;
        if (targetSimple is null)
            return null;

        int simpleIdx = ancestors.Count;
        for (int k = ancestors.Count - 1; k >= 0; k--)
        {
            if (ReferenceEquals(ancestors[k], targetSimple))
            {
                simpleIdx = k;
                break;
            }
        }

        bool inUnresolvedVarDeclType = false;
        var qualifiedChain = new List<(string Name, bool FollowsArrow)>();
        TypeSyntax prevNode = targetSimple;

        for (int i = simpleIdx - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (anc is QualifiedType qt)
            {
                if (ReferenceEquals(qt.Right, prevNode))
                {
                    CollectQualifiedLeftParts(qt.Left, qualifiedChain);
                    prevNode = qt;
                    continue;
                }
                if (ReferenceEquals(qt.Left, prevNode))
                {
                    prevNode = qt;
                    continue;
                }
            }

            if (anc is VariableDeclaration vd && ReferenceEquals(vd.Type, prevNode))
            {
                if (i - 1 >= 0 && ancestors[i - 1] is LocalVariableDeclarationStatement or TopLevelVariableDeclaration)
                {
                    inUnresolvedVarDeclType = !NodeSymbols.ContainsKey(prevNode) &&
                        !NodeSymbols.ContainsKey(targetSimple);
                }
            }
            break;
        }

        if (!inUnresolvedVarDeclType)
            return null;

        qualifiedChain.Add((targetSimple.Name.Value, false));

        var context = Compilation.Context;
        Scope scope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        var rootScope = scope;
        SymbolHandle enclosingSym = default;
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (ReferenceEquals(scope, rootScope))
                scope = context.GetSyntaxScope(anc, scope);
            if (enclosingSym == default && FindDeclaredSymbol(anc) is { } decl &&
                decl is FunctionSymbol or MethodSymbol or PropertySymbol or TypeSymbol or NestedTypeSymbol or ExtensionSymbol)
            {
                enclosingSym = ResolutionContext.GetHandle(decl);
            }
        }

        VisibilityAnalysisPass.ResolveEnclosingContext(context, enclosingSym, out var curType, out var curExt);
        return TryResolveValueMemberChain(qualifiedChain, scope, curType, curExt, out var resolvedSym, out _, out _)
            ? resolvedSym
            : null;
    }

    private static void CollectQualifiedLeftParts(TypeSyntax left, List<(string Name, bool FollowsArrow)> parts)
    {
        if (left is QualifiedType qt)
        {
            CollectQualifiedLeftParts(qt.Left, parts);
            CollectQualifiedLeftParts(qt.Right, parts);
        }
        else if (left is SimpleType st)
        {
            parts.Add((st.Name.Value, false));
        }
    }

    private bool TryResolveValueMemberChain(
        IReadOnlyList<(string Name, bool FollowsArrow)> memberChain,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? lastSymbol,
        out TypeRef receiverType,
        out bool isStaticAccess)
    {
        lastSymbol = null;
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;

        if (memberChain.Count == 0 ||
            !TryResolveRootValueReceiver(memberChain[0].Name, cursorScope, currentType, currentExtension, out lastSymbol, out var curType, out bool curStatic))
        {
            return false;
        }

        for (int i = 1; i < memberChain.Count; i++)
        {
            var (segName, followsArrow) = memberChain[i];
            if (followsArrow)
            {
                if (!ExpressionResolutionPass.TryResolveIndirectTargetType(Compilation.Context, curType, out curType))
                    return false;
                curStatic = false;
            }

            if (!TryResolveMemberTypeOn(curType, curStatic, segName, currentType, currentExtension, out lastSymbol, out var nextType, out bool nextStatic))
                return false;

            curType = nextType;
            curStatic = nextStatic;
        }

        receiverType = curType;
        isStaticAccess = curStatic;
        return true;
    }

    private bool TryResolveRootValueReceiver(
        string ident,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? rootSymbol,
        out TypeRef receiverType,
        out bool isStaticAccess)
    {
        rootSymbol = null;
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;

        if (ident == "this" && currentType is { } ct)
        {
            rootSymbol = Compilation.Context.GetSymbol(ct);
            receiverType = TypeRef.Resolved(ct);
            return true;
        }

        var part = new SymbolPart(ident);
        for (Scope? s = cursorScope; s is not null; s = s.Parent)
        {
            foreach (var sym in s.GetLocalSymbols(part))
            {
                if (sym is TypeSymbol or NestedTypeSymbol or AliasSymbol)
                    continue;
                if (TryGetSymbolValueType(sym, out var valType))
                {
                    rootSymbol = sym;
                    receiverType = valType;
                    return true;
                }
            }
        }

        if (currentType is { } enclosingTypeH &&
            Compilation.Context.GetSymbol(enclosingTypeH) is { } ownerSym)
        {
            var ownerScope = ownerSym.EnclosingScope.GetChildScope(enclosingTypeH) ?? ownerSym.EnclosingScope;
            foreach (var memSym in ownerScope.GetLocalSymbols(part))
            {
                if (VisibilityAnalysisPass.IsSymbolAccessibleFrom(Compilation.Context, memSym, currentType, currentExtension) &&
                    TryGetSymbolValueType(memSym, out var memType))
                {
                    rootSymbol = memSym;
                    receiverType = memType;
                    isStaticAccess = memSym is FieldSymbol fld ? fld.Flags.HasFlag(VariableFlags.Static)
                        : memSym is PropertySymbol prop && prop.Flags.HasFlag(FunctionFlags.Static);
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryResolveMemberTypeOn(
        TypeRef ownerType,
        bool isStaticAccess,
        string memberName,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? memberSymbol,
        out TypeRef memberType,
        out bool memberIsStatic,
        HashSet<SymbolHandle>? visitedTypes = null)
    {
        memberSymbol = null;
        memberType = TypeRef.Unresolved;
        memberIsStatic = false;
        var context = Compilation.Context;

        ownerType = UnwrapForMemberCompletion(ownerType);
        if (ownerType.IsError || ownerType.IsUnresolved)
            return false;

        if (!isStaticAccess && ownerType.SpecialType is ReferenceSemanticType or PointerSemanticType)
        {
            string req = ownerType.SpecialType switch
            {
                ReferenceSemanticType r => r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference,
                PointerSemanticType p => p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer,
                _ => KnownIntrinsics.Reference
            };
            if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                ownerType = TypeRef.Resolved(refH);
        }

        var handle = context.GetType(ownerType);
        if (!handle.HasValue)
            return false;

        visitedTypes ??= [];
        var unwrappedH = context.UnwrapAlias(handle.Value);
        if (!visitedTypes.Add(unwrappedH))
            return false;

        var ownerSym = context.GetSymbol(unwrappedH);
        if (ownerSym is null)
            return false;

        var typeArgs = BuildGenericSubstitutionsForType(ownerSym, ownerType);
        var ownerScope = ownerSym.EnclosingScope.GetChildScope(unwrappedH) ?? ownerSym.EnclosingScope;

        foreach (var sym in ownerScope.GetLocalSymbols(new SymbolPart(memberName)))
        {
            if (TryExtractMemberType(sym, isStaticAccess, currentType, currentExtension, typeArgs, out memberType, out memberIsStatic))
            {
                memberSymbol = sym;
                return true;
            }
        }

        IReadOnlyList<TypeRef> baseTypes = ownerSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };
        foreach (var baseType in baseTypes)
        {
            if (baseType.Handle is { } bh && TypeRef.IsInterfaceHandle(context.UnwrapAlias(bh), context))
                continue;
            var subBase = typeArgs.Count > 0 ? baseType.Substitute(typeArgs) : baseType;
            if (TryResolveMemberTypeOn(subBase, isStaticAccess, memberName, currentType, currentExtension, out memberSymbol, out memberType, out memberIsStatic, visitedTypes))
                return true;
        }

        foreach (var ext in context.ExtensionSymbols)
        {
            if (ext.Accessibility == Accessibility.Internal && !context.IsDeclaredInCurrentProject(ResolutionContext.GetHandle(ext)))
                continue;
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;

            var extArgs = new Dictionary<SymbolHandle, TypeRef>();
            bool matched = ExpressionResolutionPass.TryUnifyExtensionTarget(context, ext.TargetTypeRef, ownerType, ext.GenericParameters, extArgs) ||
                           (isStaticAccess && ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == unwrappedH);
            if (!matched)
                continue;

            foreach (var sym in ext.Scope.GetLocalSymbols(new SymbolPart(memberName)))
            {
                if (TryExtractMemberType(sym, isStaticAccess, currentType, currentExtension, extArgs, out memberType, out memberIsStatic))
                {
                    memberSymbol = sym;
                    return true;
                }
            }
        }

        if (!isStaticAccess && new Maho.Resolution.Ownership.OwnershipTypeClassifier(context).IsOwningIndirection(ownerType, out var pointeeType))
        {
            if (TryResolveMemberTypeOn(pointeeType, isStaticAccess: false, memberName, currentType, currentExtension, out memberSymbol, out memberType, out memberIsStatic, visitedTypes))
                return true;
        }

        return false;
    }

    private bool TryExtractMemberType(
        Symbol sym,
        bool isStaticAccess,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        out TypeRef memberType,
        out bool memberIsStatic)
    {
        memberType = TypeRef.Unresolved;
        memberIsStatic = false;
        var context = Compilation.Context;

        if (sym is FieldSymbol f && f.Flags.HasFlag(VariableFlags.Static) == isStaticAccess &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, f, currentType, currentExtension))
        {
            memberType = typeArgs.Count > 0 ? f.Type.Substitute(typeArgs) : f.Type;
            return !memberType.IsError && !memberType.IsUnresolved;
        }

        if (sym is PropertySymbol p &&
            !p.Flags.HasFlag(FunctionFlags.InterfaceScoped) && p.ExplicitInterfaceName is null &&
            p.Flags.HasFlag(FunctionFlags.Static) == isStaticAccess &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, p, currentType, currentExtension))
        {
            memberType = typeArgs.Count > 0 ? p.Type.Substitute(typeArgs) : p.Type;
            return !memberType.IsError && !memberType.IsUnresolved;
        }

        if (isStaticAccess && sym is NestedTypeSymbol nt &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, nt, currentType, currentExtension))
        {
            memberType = TypeRef.Resolved(ResolutionContext.GetHandle(nt));
            memberIsStatic = true;
            return true;
        }

        return false;
    }

    private bool TryResolveTypeByChain(
        IReadOnlyList<string> chain,
        string? modQualifier,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out TypeRef typeRef)
    {
        typeRef = TypeRef.Unresolved;
        var context = Compilation.Context;

        if (modQualifier is not null)
        {
            foreach (var mod in ResolveCompletionModuleTargets(context, modQualifier))
            {
                var parts = chain.Select(c => new SymbolPart(c)).ToArray();
                var hits = mod.GlobalScope.ResolveType(new SymbolName(parts));
                if (hits.Count == 0 && chain.Count > 1)
                {
                    var ns = WalkNamespaceNode(mod.GlobalNamespace, chain.Take(chain.Count - 1).ToList());
                    if (ns is not null)
                        hits = ns.GetSymbols(new SymbolPart(chain[^1])).Where(s => s.ProjectId == mod.ProjectId).ToList();
                }
                if (hits.Count > 0)
                {
                    var target = UnwrapAliasSymbol(hits[0]);
                    typeRef = TypeRef.Resolved(ResolutionContext.GetHandle(target));
                    return true;
                }
            }
            return false;
        }

        if (chain.Count == 1)
        {
            var part = new SymbolPart(chain[0]);
            foreach (var sym in cursorScope.GetTypeSymbols(part))
            {
                if (sym is TypeSymbol or NestedTypeSymbol or AliasSymbol &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                {
                    typeRef = TypeRef.Resolved(ResolutionContext.GetHandle(UnwrapAliasSymbol(sym)));
                    return true;
                }
            }

            foreach (var ns in GetActiveSearchNamespaces())
            {
                foreach (var sym in ns.GetSymbols(part))
                {
                    if (sym is TypeSymbol or NestedTypeSymbol or AliasSymbol &&
                        VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    {
                        typeRef = TypeRef.Resolved(ResolutionContext.GetHandle(UnwrapAliasSymbol(sym)));
                        return true;
                    }
                }
            }

            foreach (var mod in GetAllSearchModules(context))
            {
                foreach (var sym in mod.GlobalScope.GetLocalSymbols(part))
                {
                    if (sym is TypeSymbol or NestedTypeSymbol or AliasSymbol &&
                        VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    {
                        typeRef = TypeRef.Resolved(ResolutionContext.GetHandle(UnwrapAliasSymbol(sym)));
                        return true;
                    }
                }
            }
        }
        else
        {
            var prefixParts = chain.Take(chain.Count - 1).ToList();
            var leafPart = new SymbolPart(chain[^1]);
            foreach (var mod in GetAllSearchModules(context))
            {
                var ns = WalkNamespaceNode(mod.GlobalNamespace, prefixParts);
                if (ns is not null)
                {
                    foreach (var sym in ns.GetSymbols(leafPart))
                    {
                        if (sym is TypeSymbol or NestedTypeSymbol or AliasSymbol &&
                            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                        {
                            typeRef = TypeRef.Resolved(ResolutionContext.GetHandle(UnwrapAliasSymbol(sym)));
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private Symbol UnwrapAliasSymbol(Symbol sym)
    {
        if (sym is AliasSymbol al && al.Target.Handle is { } th && Compilation.Context.GetSymbol(th) is { } target)
            return UnwrapAliasSymbol(target);
        return sym;
    }

    private static bool TryGetSymbolValueType(Symbol sym, out TypeRef type)
    {
        switch (sym)
        {
            case LocalVariableSymbol lv: type = lv.Type; return !type.IsUnresolved && !type.IsError;
            case ParameterSymbol p: type = p.Type; return !type.IsUnresolved && !type.IsError;
            case FieldSymbol f: type = f.Type; return !type.IsUnresolved && !type.IsError;
            case PropertySymbol prop: type = prop.Type; return !type.IsUnresolved && !type.IsError;
            case GlobalVariableSymbol g: type = g.Type; return !type.IsUnresolved && !type.IsError;
            case ConstantSymbol c: type = c.Type; return !type.IsUnresolved && !type.IsError;
            default: type = TypeRef.Unresolved; return false;
        }
    }

    private void AddNamespaceCompletions(
        ResolutionContext moduleContext,
        NamespaceTrieNode nsNode,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool typesOnly,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        foreach (var (part, childNs) in nsNode.Next)
        {
            if (ResolutionContext.HasOwnedSymbolsInSubtree(childNs, moduleContext.ProjectId) && seen.Add(part.Text))
                results.Add(new CompletionItemInfo(part.Text, "namespace", $"namespace {part.Text}"));
        }

        foreach (var sym in nsNode.Symbols)
        {
            if (sym.ProjectId != moduleContext.ProjectId)
                continue;
            if (typesOnly && sym is not (TypeSymbol or NestedTypeSymbol or AliasSymbol))
                continue;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(Compilation.Context, sym, currentType, currentExtension))
                continue;

            AddSymbolCompletionItem(sym, null, results, seen);
        }
    }

    private void AddTypeMemberCompletions(
        TypeRef type,
        bool isStaticAccess,
        bool isExplicitInterfaceAccess,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen,
        HashSet<SymbolHandle>? visitedTypes = null)
    {
        var context = Compilation.Context;
        type = UnwrapForMemberCompletion(type);
        if (type.IsError || type.IsUnresolved)
            return;

        if (!isStaticAccess && !isExplicitInterfaceAccess &&
            type.SpecialType is ReferenceSemanticType or PointerSemanticType)
        {
            string req = type.SpecialType switch
            {
                ReferenceSemanticType r => r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference,
                PointerSemanticType p => p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer,
                _ => KnownIntrinsics.Reference
            };
            if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                type = TypeRef.Resolved(refH);
        }

        var handle = context.GetType(type);
        if (!handle.HasValue)
            return;

        visitedTypes ??= [];
        var unwrappedH = context.UnwrapAlias(handle.Value);
        if (!visitedTypes.Add(unwrappedH))
            return;

        var ownerSym = context.GetSymbol(unwrappedH);
        if (ownerSym is null)
            return;

        bool isInterfaceOwner = ownerSym is TypeSymbol { TypeKind: Resolution.TypeKind.Interface }
            or NestedTypeSymbol { TypeKind: Resolution.TypeKind.Interface };
        bool allowInterfaceMethods = isExplicitInterfaceAccess || isInterfaceOwner || unwrappedH.Kind == SymbolKind.GenericParameter;

        var typeArgs = BuildGenericSubstitutionsForType(ownerSym, type);
        var ownerScope = ownerSym.EnclosingScope.GetChildScope(unwrappedH) ?? ownerSym.EnclosingScope;

        foreach (var sym in ownerScope.Symbols.Values)
            AddMemberSymbolCompletion(sym, isStaticAccess, allowInterfaceMethods, currentType, currentExtension, typeArgs, results, seen);

        // Include enum variants directly owned by enum / sum types on static type access
        if (isStaticAccess)
        {
            foreach (var ev in context.EnumVariantSymbols)
            {
                if (context.UnwrapAlias(ev.ContainingType) == unwrappedH &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, ev, currentType, currentExtension) &&
                    seen.Add(ev.Name.Text))
                {
                    string detail;
                    if (ev.Parameters.Count > 0)
                    {
                        var payload = ev.Parameters
                            .Select(h => context.GetParameterSymbol(h))
                            .Where(p => p is not null)
                            .Select(p => SubstituteAndFormat(p!.Type, typeArgs));
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text}({string.Join(", ", payload)})";
                    }
                    else if (ev.Fields.Count > 0)
                    {
                        var fields = ev.Fields
                            .Select(h => context.GetFieldSymbol(h))
                            .Where(f => f is not null)
                            .Select(f => $"{SubstituteAndFormat(f!.Type, typeArgs)} {f.Name.Text}");
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text} {{ {string.Join(", ", fields)} }}";
                    }
                    else
                    {
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text}";
                    }
                    results.Add(new CompletionItemInfo(ev.Name.Text, "enumMember", detail, GetSymbolDocumentation(ev)));
                }
            }
        }

        // Base types (skip interface bases on concrete types unless viewing explicitly as interface)
        IReadOnlyList<TypeRef> baseTypes = ownerSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };
        foreach (var baseType in baseTypes)
        {
            if (baseType.Handle is { } bh &&
                TypeRef.IsInterfaceHandle(context.UnwrapAlias(bh), context) &&
                !isExplicitInterfaceAccess &&
                !isInterfaceOwner &&
                unwrappedH.Kind != SymbolKind.GenericParameter)
            {
                continue;
            }

            var subBase = typeArgs.Count > 0 ? baseType.Substitute(typeArgs) : baseType;
            AddTypeMemberCompletions(subBase, isStaticAccess, isExplicitInterfaceAccess, currentType, currentExtension, results, seen, visitedTypes);
        }

        // Matching extensions (filtered by extension visibility & explicit-interface hiding)
        if (!isExplicitInterfaceAccess)
        {
            foreach (var ext in context.ExtensionSymbols)
            {
                if (ext.Accessibility == Accessibility.Internal && !context.IsDeclaredInCurrentProject(ResolutionContext.GetHandle(ext)))
                    continue;
                if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                    continue;

                var extArgs = new Dictionary<SymbolHandle, TypeRef>();
                bool matched = ExpressionResolutionPass.TryUnifyExtensionTarget(context, ext.TargetTypeRef, type, ext.GenericParameters, extArgs) ||
                               (isStaticAccess && ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == unwrappedH);
                if (!matched)
                    continue;

                var extScope = ext.Scope;
                foreach (var sym in extScope.Symbols.Values)
                    AddMemberSymbolCompletion(sym, isStaticAccess, allowInterfaceMethods: false, currentType, currentExtension, extArgs, results, seen);
            }
        }

        // Owning indirection dereference forwarding (e.g. Box<T> exposing T's non-InterfaceScoped instance members)
        if (!isStaticAccess && !isExplicitInterfaceAccess &&
            new OwnershipTypeClassifier(context).IsOwningIndirection(type, out var pointeeType))
        {
            AddTypeMemberCompletions(pointeeType, isStaticAccess: false, isExplicitInterfaceAccess: false, currentType, currentExtension, results, seen, visitedTypes);
        }
    }

    private static TypeRef UnwrapForMemberCompletion(TypeRef type)
    {
        while (type.SpecialType is AliasSemanticType or DynSemanticType or UntaggedSemanticType ||
               type.Kind == TypeRefKind.Untagged)
        {
            if (type.SpecialType is AliasSemanticType al)
                type = al.TargetType;
            else if (type.SpecialType is DynSemanticType dyn)
                type = dyn.TargetType;
            else if (type.SpecialType is UntaggedSemanticType unt)
                type = unt.InnerType;
            else
                break;
        }
        return type;
    }

    private static Dictionary<SymbolHandle, TypeRef> BuildGenericSubstitutionsForType(Symbol ownerSym, TypeRef type)
    {
        var subs = new Dictionary<SymbolHandle, TypeRef>();
        IReadOnlyList<SymbolHandle> gpHandles = ownerSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            NestedTypeSymbol nts => nts.GenericParameters,
            _ => []
        };
        if (gpHandles.Count == 0)
            return subs;

        IReadOnlyList<TypeRef>? args = type.SpecialType switch
        {
            GenericSemanticType gst => gst.TypeArguments,
            OptionalSemanticType opt => [opt.ElementType],
            SliceSemanticType sl => [sl.ElementType],
            ArraySemanticType arr => [arr.ElementType],
            PointerSemanticType ptr => [ptr.ElementType],
            ReferenceSemanticType r => [r.ElementType],
            _ => null
        };
        if (args is null)
            return subs;

        for (int i = 0; i < gpHandles.Count && i < args.Count; i++)
            subs[gpHandles[i]] = args[i];
        return subs;
    }

    private void AddMemberSymbolCompletion(
        Symbol sym,
        bool isStaticAccess,
        bool allowInterfaceMethods,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;

        if (sym is MethodSymbol m)
        {
            if (m.Name.Text == "Construct")
                return;
            if (!allowInterfaceMethods && (m.Flags.HasFlag(FunctionFlags.InterfaceScoped) || m.ExplicitInterfaceName is not null))
                return;
            if (m.Flags.HasFlag(FunctionFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, m, currentType, currentExtension))
                return;

            AddMethodCompletionItem(m, typeArgs, results, seen);
            return;
        }

        if (sym is PropertySymbol p)
        {
            if (!allowInterfaceMethods && (p.Flags.HasFlag(FunctionFlags.InterfaceScoped) || p.ExplicitInterfaceName is not null))
                return;
            if (p.Flags.HasFlag(FunctionFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, p, currentType, currentExtension))
                return;

            if (seen.Add(p.Name.Text))
                results.Add(new CompletionItemInfo(p.Name.Text, "property", SubstituteAndFormat(p.Type, typeArgs), GetSymbolDocumentation(p)));
            return;
        }

        if (sym is FieldSymbol f)
        {
            if (f.Flags.HasFlag(VariableFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, f, currentType, currentExtension))
                return;

            if (seen.Add(f.Name.Text))
                results.Add(new CompletionItemInfo(f.Name.Text, "field", SubstituteAndFormat(f.Type, typeArgs), GetSymbolDocumentation(f)));
            return;
        }

        if (isStaticAccess && sym is ConstantSymbol or NestedTypeSymbol or EnumVariantSymbol)
        {
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                return;

            AddSymbolCompletionItem(sym, typeArgs, results, seen);
        }
    }

    private void AddMethodCompletionItem(
        MethodSymbol m,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        if (!seen.Add(m.Name.Text))
            return;

        var paramParts = new List<string>(m.Parameters.Count);
        foreach (var pH in m.Parameters)
        {
            if (context.GetParameterSymbol(pH) is not { } p)
                continue;
            if (p.IsReceiver)
                continue;
            paramParts.Add($"{SubstituteAndFormat(p.Type, typeArgs)} {p.Name.Text}");
        }

        string detail = $"func {m.Name.Text}({string.Join(", ", paramParts)}) -> {SubstituteAndFormat(m.ReturnType, typeArgs)}";
        results.Add(new CompletionItemInfo(m.Name.Text, "method", detail, GetSymbolDocumentation(m)));
    }

    private void AddLexicalScopeCompletions(
        Scope cursorScope,
        int cursorOffset,
        bool isStaticContext,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        var fileScope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        if (ReferenceEquals(cursorScope, fileScope))
        {
            foreach (var fn in context.FunctionSymbols)
            {
                if (fn.Syntax is null && ReferenceEquals(fn.EnclosingScope, fileScope) &&
                    fileScope.GetChildScope(ResolutionContext.GetHandle(fn)) is { } topMainScope)
                {
                    CollectScopeLocals(topMainScope, cursorOffset, results, seen);
                }
            }
        }

        for (Scope? s = cursorScope; s is not null && !ReferenceEquals(s, context.GlobalScope); s = s.Parent)
            CollectScopeLocals(s, cursorOffset, results, seen);

        if (!isStaticContext && (currentType is not null || currentExtension is not null) && seen.Add("this"))
            results.Add(new CompletionItemInfo("this", "keyword", "this"));
    }

    private void CollectScopeLocals(Scope s, int cursorOffset, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        foreach (var sym in s.Symbols.Values)
        {
            if (sym is LocalVariableSymbol lv)
            {
                if (lv.Name.Text == "_")
                    continue;
                var declSource = lv.DeclarationNode?.GetSource() ?? lv.Syntax?.GetSource();
                var declSpan = lv.Syntax?.Declarator.GetSpan() ?? lv.DeclarationNode?.GetSpan() ?? lv.Syntax?.GetSpan();
                if (declSpan.HasValue && ReferenceEquals(declSource, SyntaxTree.SourceText))
                {
                    if (declSpan.Value.Start > cursorOffset)
                        continue;
                    if (lv.Syntax?.Declarator.Initializer?.GetSpan() is { } initSpan &&
                        initSpan.Start <= cursorOffset && cursorOffset <= initSpan.End)
                    {
                        continue;
                    }
                }
                AddSymbolCompletionItem(lv, null, results, seen);
            }
            else if (sym is ParameterSymbol p)
            {
                if (p.IsReceiver)
                    continue;
                AddSymbolCompletionItem(p, null, results, seen);
            }
            else if (sym is ConstantSymbol c && c.Parent != default)
            {
                AddSymbolCompletionItem(c, null, results, seen);
            }
        }
    }

    private void AddEnclosingTypeCompletions(
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool isStaticContext,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        if (currentExtension is not null)
        {
            foreach (var gpH in currentExtension.GenericParameters)
            {
                if (context.GetGenericParameterSymbol(gpH) is { } gp && seen.Add(gp.Name.Text))
                    results.Add(new CompletionItemInfo(gp.Name.Text, "typeParameter", gp.Name.Text));
            }
        }

        if (currentType is not { } th)
            return;

        if (context.GetSymbol(th) is TypeSymbol ts)
        {
            foreach (var gpH in ts.GenericParameters)
            {
                if (context.GetGenericParameterSymbol(gpH) is { } gp && seen.Add(gp.Name.Text))
                    results.Add(new CompletionItemInfo(gp.Name.Text, "typeParameter", gp.Name.Text));
            }
        }
        else if (context.GetSymbol(th) is NestedTypeSymbol nts)
        {
            foreach (var gpH in nts.GenericParameters)
            {
                if (context.GetGenericParameterSymbol(gpH) is { } gp && seen.Add(gp.Name.Text))
                    results.Add(new CompletionItemInfo(gp.Name.Text, "typeParameter", gp.Name.Text));
            }
        }

        var typeRef = TypeRef.Resolved(th);
        if (!isStaticContext)
            AddTypeMemberCompletions(typeRef, isStaticAccess: false, isExplicitInterfaceAccess: false, currentType, currentExtension, results, seen);
        AddTypeMemberCompletions(typeRef, isStaticAccess: true, isExplicitInterfaceAccess: false, currentType, currentExtension, results, seen);
    }

    private void AddActiveNamespaceAndTypeCompletions(
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool includeValues,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;

        foreach (var ns in GetActiveSearchNamespaces())
        {
            foreach (var sym in ns.Symbols)
            {
                if (!includeValues && sym is not (TypeSymbol or NestedTypeSymbol or AliasSymbol or GenericParameterSymbol))
                    continue;
                if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    continue;
                AddSymbolCompletionItem(sym, null, results, seen);
            }
        }

        // Also include accessible top-level symbols & child namespaces from current and referenced modules
        foreach (var mod in GetAllSearchModules(context))
        {
            foreach (var sym in mod.GlobalScope.Symbols.Values)
            {
                if (!includeValues && sym is not (TypeSymbol or NestedTypeSymbol or AliasSymbol))
                    continue;
                if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    continue;
                AddSymbolCompletionItem(sym, null, results, seen);
            }

            foreach (var (part, childNs) in mod.GlobalNamespace.Next)
            {
                if (ResolutionContext.HasOwnedSymbolsInSubtree(childNs, mod.ProjectId) && seen.Add(part.Text))
                    results.Add(new CompletionItemInfo(part.Text, "namespace", $"namespace {part.Text}"));
            }
        }

        if (!string.IsNullOrEmpty(context.ModuleName) && seen.Add(context.ModuleName))
            results.Add(new CompletionItemInfo(context.ModuleName, "module", $"module {context.ModuleName}"));

        foreach (var aliasName in context.ExternAliasesByName.Keys)
        {
            if (seen.Add(aliasName))
                results.Add(new CompletionItemInfo(aliasName, "module", $"extern {aliasName}"));
        }

        foreach (var modName in context.ModulesByName.Keys)
        {
            if (seen.Add(modName))
                results.Add(new CompletionItemInfo(modName, "module", $"module {modName}"));
        }

        // Local type / generic parameters in enclosing scopes (e.g. generic function type parameters <T>)
        for (Scope? s = cursorScope; s is not null && !ReferenceEquals(s, context.GlobalScope); s = s.Parent)
        {
            foreach (var sym in s.Symbols.Values)
            {
                if (sym is GenericParameterSymbol or TypeSymbol or NestedTypeSymbol or AliasSymbol &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                {
                    AddSymbolCompletionItem(sym, null, results, seen);
                }
            }
        }
    }

    private static IEnumerable<ResolutionContext> GetAllSearchModules(ResolutionContext root) =>
        root.GetAllModules();

    private static IEnumerable<ResolutionContext> ResolveCompletionModuleTargets(ResolutionContext context, string qualifier)
    {
        if (string.Equals(qualifier, "global", StringComparison.Ordinal))
            return context.GetAllModules();

        var matches = new List<ResolutionContext>();
        if (context.ExternAliasesByName.TryGetValue(qualifier, out var extMod))
        {
            matches.Add(extMod.SourceContext);
            return matches;
        }

        if (!string.IsNullOrEmpty(context.ModuleName) && string.Equals(qualifier, context.ModuleName, StringComparison.Ordinal))
            matches.Add(context);

        if (context.ModulesByName.TryGetValue(qualifier, out var namedMods))
            matches.AddRange(namedMods.Select(m => m.SourceContext));

        return matches;
    }

    private IEnumerable<NamespaceTrieNode> GetActiveSearchNamespaces()
    {
        var context = Compilation.Context;
        var searchMods = GetAllSearchModules(context).ToList();
        var yieldSet = new HashSet<NamespaceTrieNode>();

        foreach (var mod in searchMods)
        {
            if (yieldSet.Add(mod.GlobalNamespace))
                yield return mod.GlobalNamespace;
        }

        if (SyntaxTree.Root is CompilationUnit unit)
        {
            foreach (var usingDir in unit.Usings)
            {
                var parts = ExtractNameParts(usingDir.Namespace);
                foreach (var mod in searchMods)
                {
                    if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } usedNs && yieldSet.Add(usedNs))
                        yield return usedNs;
                }
            }
            foreach (var member in unit.Members)
            {
                if (member is NamespaceDeclaration nsDecl)
                {
                    var parts = ExtractNameParts(nsDecl.Name);
                    foreach (var mod in searchMods)
                    {
                        if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } fileNs && yieldSet.Add(fileNs))
                            yield return fileNs;
                    }
                }
            }
        }
    }

    private static List<string> ExtractNameParts(NamedSyntax name) => name switch
    {
        SimpleName sn => [sn.Name.Value],
        GenericName gn => [gn.Name.Value],
        QualifiedName qn => qn.Parts.SelectMany(ExtractNameParts).ToList(),
        ScopeQualifiedName sqn => ExtractNameParts(sqn.MemberName),
        _ => []
    };

    private static void AddCompletionKeywords(bool inTypePosition, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        string[] keywords = inTypePosition
            ? ["mut", "dyn", "derived", "func", "global"]
            : [
                "func", "struct", "class", "interface", "enum", "union", "extension", "alias", "const",
                "if", "else", "match", "return", "yield", "let", "mut", "var", "global",
                "while", "for", "in", "break", "continue", "using", "namespace",
                "new", "as", "where", "public", "private", "internal", "protected", "static",
                "true", "false", "null"
            ];

        foreach (var kw in keywords)
        {
            if (seen.Add(kw))
                results.Add(new CompletionItemInfo(kw, "keyword", "keyword"));
        }
    }

    private void AddSymbolCompletionItem(
        Symbol sym,
        Dictionary<SymbolHandle, TypeRef>? typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        if (sym is MethodSymbol m)
        {
            AddMethodCompletionItem(m, typeArgs ?? [], results, seen);
            return;
        }

        string label = sym.Name.Text;
        if (string.IsNullOrEmpty(label) || !seen.Add(label))
            return;

        var context = Compilation.Context;
        string? doc = GetSymbolDocumentation(sym);

        switch (sym)
        {
            case FunctionSymbol f:
                {
                    var pStr = string.Join(", ", f.Parameters
                        .Select(h => context.GetParameterSymbol(h))
                        .Where(p => p is not null)
                        .Select(p => $"{p!.Type.ToDisplayString(context)} {p.Name.Text}"));
                    results.Add(new CompletionItemInfo(label, "function", $"func {label}({pStr}) -> {f.ReturnType.ToDisplayString(context)}", doc));
                    break;
                }
            case TypeSymbol t:
                if (t.SynthesizedClosureSignature is not null)
                    return;
                results.Add(new CompletionItemInfo(label, TypeKindToCompletionKind(t.TypeKind), ResolutionContext.GetQualifiedSymbolName(t, context, includeModule: true), doc));
                break;
            case NestedTypeSymbol nt:
                results.Add(new CompletionItemInfo(label, TypeKindToCompletionKind(nt.TypeKind), ResolutionContext.GetQualifiedSymbolName(nt, context, includeModule: true), doc));
                break;
            case AliasSymbol a:
                results.Add(new CompletionItemInfo(label, "struct", a.Target.ToDisplayString(context), doc));
                break;
            case GenericParameterSymbol gp:
                results.Add(new CompletionItemInfo(label, "typeParameter", label, doc));
                break;
            case LocalVariableSymbol lv:
                results.Add(new CompletionItemInfo(label, "variable", lv.Type.ToDisplayString(context), doc));
                break;
            case ParameterSymbol p:
                results.Add(new CompletionItemInfo(label, "variable", p.Type.ToDisplayString(context), doc));
                break;
            case GlobalVariableSymbol g:
                results.Add(new CompletionItemInfo(label, "variable", g.Type.ToDisplayString(context), doc));
                break;
            case ConstantSymbol c:
                results.Add(new CompletionItemInfo(label, "constant", c.Type.ToDisplayString(context), doc));
                break;
            case FieldSymbol fld:
                results.Add(new CompletionItemInfo(label, "field", SubstituteAndFormat(fld.Type, typeArgs), doc));
                break;
            case PropertySymbol prop:
                results.Add(new CompletionItemInfo(label, "property", SubstituteAndFormat(prop.Type, typeArgs), doc));
                break;
            case EnumVariantSymbol ev:
                results.Add(new CompletionItemInfo(label, "enumMember", label, doc));
                break;
        }
    }

    private static string TypeKindToCompletionKind(Resolution.TypeKind kind) => kind switch
    {
        Resolution.TypeKind.Class => "class",
        Resolution.TypeKind.Interface => "interface",
        Resolution.TypeKind.Enum => "enum",
        Resolution.TypeKind.Union => "union",
        _ => "struct"
    };

    private string SubstituteAndFormat(TypeRef type, Dictionary<SymbolHandle, TypeRef>? typeArgs)
    {
        var effective = typeArgs is { Count: > 0 } ? type.Substitute(typeArgs) : type;
        return effective.ToDisplayString(Compilation.Context);
    }

    private SignatureItemInfo CreateSignatureItem(Symbol symbol)
    {
        var parameters = new List<ParameterItemInfo>();
        string label = symbol.Name.Text;

        if (symbol is FunctionSymbol f)
        {
            foreach (var h in f.Parameters)
            {
                if (Compilation.Context.GetParameterSymbol(h) is { } p)
                    parameters.Add(new ParameterItemInfo($"{p.Name.Text}: {p.Type.ToDisplayString(Compilation.Context)}", null));
            }
            label = $"func {f.Name.Text}({string.Join(", ", parameters.Select(p => p.Label))}) -> {f.ReturnType.ToDisplayString(Compilation.Context)}";
        }
        else if (symbol is MethodSymbol m)
        {
            foreach (var h in m.Parameters)
            {
                if (Compilation.Context.GetParameterSymbol(h) is { } p)
                    parameters.Add(new ParameterItemInfo($"{p.Name.Text}: {p.Type.ToDisplayString(Compilation.Context)}", null));
            }
            label = $"func {m.Name.Text}({string.Join(", ", parameters.Select(p => p.Label))}) -> {m.ReturnType.ToDisplayString(Compilation.Context)}";
        }

        return new SignatureItemInfo(label, null, parameters);
    }

    private HoverInfo? TryResolveScopeOrNamespaceHover(SyntaxNode node, List<SyntaxNode> ancestors, int offset)
    {
        var context = Compilation.Context;

        // 1. Qualifier token in ScopeResolutionExpression or ScopeQualifiedType (global::, extern::, OtherModule::)
        Token? qualifier = null;
        if (node is ScopeResolutionExpression sr && offset >= sr.Qualifier.Span.Start && offset <= sr.Qualifier.Span.End)
            qualifier = sr.Qualifier;
        else if (node is ScopeQualifiedType sq && offset >= sq.Qualifier.Span.Start && offset <= sq.Qualifier.Span.End)
            qualifier = sq.Qualifier;
        else if (node is Token tok && ancestors.Count > 0)
        {
            if (ancestors[^1] is ScopeResolutionExpression srAnc && tok.Span.Equals(srAnc.Qualifier.Span))
                qualifier = srAnc.Qualifier;
            else if (ancestors[^1] is ScopeQualifiedType sqAnc && tok.Span.Equals(sqAnc.Qualifier.Span))
                qualifier = sqAnc.Qualifier;
        }

        if (qualifier is { } q)
        {
            var qSpan = TextSpanInfo.FromSpan(q.Span, SyntaxTree.SourceText);
            if (q.MatchingKind == MatchingKeywordKind.Global)
                return new HoverInfo(qSpan, "global", null, null);
            if (context.ExternAliasesByName.TryGetValue(q.Value, out var extMod))
                return new HoverInfo(qSpan, $"extern {q.Value} -> module {extMod.SourceContext.ModuleName}", null, null);
            if ((!string.IsNullOrEmpty(context.ModuleName) && string.Equals(q.Value, context.ModuleName, StringComparison.Ordinal)) ||
                (context.ModulesByName.TryGetValue(q.Value, out var namedMods) && namedMods.Count > 0))
            {
                return new HoverInfo(qSpan, $"module {q.Value}", null, null);
            }
            return null;
        }

        // 2. Namespace identifier in ScopeResolutionExpression, MemberAccessExpression, QualifiedName, QualifiedType, or UsingDirective
        Token? identTok = node switch
        {
            IdentifierNameExpression ine => ine.Identifier,
            NamedExpression ne => ne.Identifier,
            SimpleName sn => sn.Name,
            SimpleType st => st.Name,
            Token t when t.Kind == TokenKind.Identifier => t,
            _ => null
        };
        if (identTok is not { } idTok)
            return null;

        var parts = new List<string>();
        string? explicitModQualifier = null;
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            if (ancestors[i] is ScopeResolutionExpression srAnc)
            {
                explicitModQualifier = srAnc.Qualifier.Value;
                break;
            }
            if (ancestors[i] is ScopeQualifiedType sqAnc)
            {
                explicitModQualifier = sqAnc.Qualifier.Value;
                break;
            }
            if (ancestors[i] is MemberAccessExpression or QualifiedName or QualifiedType or UsingDirective or NamespaceDeclaration)
                continue;
            break;
        }

        int probeEnd = idTok.Span.End;
        var text = SyntaxTree.SourceText;
        int pos = idTok.Span.Start;
        parts.Add(idTok.Value);
        while (pos > 0)
        {
            while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                pos--;
            if (pos >= 2 && text[pos - 1] == ':' && text[pos - 2] == ':')
            {
                if (ReadIdentifierBefore(pos - 2) is { } modQ)
                    explicitModQualifier ??= modQ;
                break;
            }
            if (pos > 0 && text[pos - 1] == '.')
            {
                pos--;
                if (ReadIdentifierBefore(pos) is { } prevId)
                {
                    parts.Add(prevId);
                    while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                        pos--;
                    pos -= prevId.Length;
                    continue;
                }
            }
            break;
        }
        parts.Reverse();

        if (parts.Count == 0 || probeEnd == 0)
            return null;

        IEnumerable<ResolutionContext> searchMods = !string.IsNullOrEmpty(explicitModQualifier)
            ? ResolveCompletionModuleTargets(context, explicitModQualifier)
            : GetAllSearchModules(context);

        foreach (var mod in searchMods)
        {
            if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } found &&
                ResolutionContext.HasOwnedSymbolsInSubtree(found, mod.ProjectId))
            {
                string nsPath = string.Join(".", parts);
                string display = mod.ProjectId != context.ProjectId
                    ? $"namespace {mod.ModuleName}::{nsPath}"
                    : $"namespace {nsPath}";
                return new HoverInfo(TextSpanInfo.FromSpan(idTok.Span, text), display, null, null);
            }
        }

        return null;
    }

    private bool TryLexLiteralKindBefore(int probeOffset, out CompileTimeLiteralKind kind)
    {
        kind = CompileTimeLiteralKind.Int;
        var text = SyntaxTree.SourceText;
        if (probeOffset < 0 || probeOffset >= text.Length)
            return false;

        char last = text[probeOffset];
        if (last == '"')
        {
            int backslashes = 0;
            int j = probeOffset - 1;
            while (j >= 0 && text[j] == '\\')
            {
                backslashes++;
                j--;
            }
            if (backslashes % 2 == 0)
            {
                kind = CompileTimeLiteralKind.Str;
                return true;
            }
            return false;
        }

        if (last == '\'')
        {
            kind = CompileTimeLiteralKind.Char;
            return true;
        }

        if (!char.IsAsciiDigit(last))
            return false;

        int i = probeOffset;
        bool hasInternalDot = false;
        while (i > 0)
        {
            char prev = text[i - 1];
            if (char.IsAsciiDigit(prev) || prev == '_' || prev is 'x' or 'X' or 'b' or 'B' or 'o' or 'O' ||
                (prev >= 'a' && prev <= 'f') || (prev >= 'A' && prev <= 'F'))
            {
                i--;
            }
            else if (prev == '.' && i - 2 >= 0 && char.IsAsciiDigit(text[i - 2]))
            {
                hasInternalDot = true;
                i--;
            }
            else
            {
                break;
            }
        }

        if (i > 0 && IsIdentifierChar(text[i - 1]))
            return false;

        kind = hasInternalDot ? CompileTimeLiteralKind.Float : CompileTimeLiteralKind.Int;
        return true;
    }

    private bool TryResolveLiteralCompletionReceiverType(
        CompileTimeLiteralKind litKind,
        int opOffset,
        IReadOnlyList<SyntaxNode>? ancestors,
        Scope cursorScope,
        out TypeRef receiverType)
    {
        var context = Compilation.Context;

        if (ancestors is not null)
        {
            TypeRef? contextualType = FindContextualExpectedTypeForLiteral(ancestors, opOffset, cursorScope);
            if (contextualType is { } ct && !ct.IsError && !ct.IsUnresolved && !ct.IsInferred && !ct.IsLiteral)
            {
                if (litKind == CompileTimeLiteralKind.Str && ct.SpecialType is ReferenceSemanticType r &&
                    context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Str, out var strH) &&
                    r.ElementType.Handle is { } rH && context.UnwrapAlias(rH) == strH)
                {
                    receiverType = TypeRef.Resolved(strH);
                    return true;
                }

                if (IsLiteralKindCompatibleForCompletion(litKind, ct))
                {
                    receiverType = ct;
                    return true;
                }
            }
        }

        string defaultIntrinsic = litKind switch
        {
            CompileTimeLiteralKind.Float => KnownIntrinsics.Float64,
            CompileTimeLiteralKind.Str => KnownIntrinsics.Str,
            CompileTimeLiteralKind.Char => KnownIntrinsics.Char,
            _ => KnownIntrinsics.Int32
        };

        if (context.DiscoveredIntrinsics.TryGet(defaultIntrinsic, out var defHandle))
        {
            receiverType = TypeRef.Resolved(defHandle);
            return true;
        }

        receiverType = TypeRef.Unresolved;
        return false;
    }

    private TypeRef? FindContextualExpectedTypeForLiteral(IReadOnlyList<SyntaxNode> ancestors, int opOffset, Scope cursorScope)
    {
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (anc is VariableDeclaration vd &&
                vd.Declarator.Initializer is { } init &&
                init.GetSpan() is { } initSpan && opOffset >= initSpan.Start)
            {
                if (FindDeclaredSymbol(vd) is { } declSym && TryGetSymbolValueType(declSym, out var symT) && !symT.IsInferred && !symT.IsLiteral)
                    return symT;
                if (NodeSymbols.TryGetValue(vd.Type, out var typeH))
                    return TypeRef.Resolved(typeH);
            }
            else if (anc is AssignmentExpression assign &&
                assign.RhsExpression.GetSpan() is { } rhsSpan && opOffset >= rhsSpan.Start &&
                ExpressionTypes.TryGetValue(assign.LhsExpression, out var lhsType))
            {
                return lhsType;
            }
            else if (anc is FunctionDeclaration fnDecl && FindDeclaredSymbol(fnDecl) is { } fnSym)
            {
                bool inReturn = ancestors.Skip(i + 1).Any(a => a is ReturnStatement or LocalReturnStatement or TopLevelReturnStatement);
                if (inReturn)
                {
                    return fnSym switch
                    {
                        FunctionSymbol f => f.ReturnType,
                        MethodSymbol m => m.ReturnType,
                        _ => null
                    };
                }
            }
        }
        return null;
    }

    private bool IsLiteralKindCompatibleForCompletion(CompileTimeLiteralKind litKind, TypeRef targetType) =>
        ExpressionResolutionPass.GetMatchingLiteralMethods(Compilation.Context, targetType, litKind).Count > 0;
}
