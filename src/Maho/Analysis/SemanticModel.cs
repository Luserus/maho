using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution;
using Maho.Resolution.ControlFlow;
using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;

namespace Maho;

/// <summary>
/// Provides semantic information and bindings for a specific <see cref="SyntaxTree"/> within a <see cref="Compilation"/>.
/// </summary>
public sealed partial class SemanticModel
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

    /// <summary>
    /// Initializes a new <see cref="SemanticModel"/> for <paramref name="syntaxTree"/> using precomputed resolution bindings.
    /// </summary>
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
            int matchingLength = int.MaxValue;
            SyntaxNode? boundaryChild = null;
            int boundaryLength = int.MaxValue;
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
                    if (matchingChild is null || span.Value.Length < matchingLength)
                    {
                        matchingChild = child;
                        matchingLength = span.Value.Length;
                    }
                    continue;
                }

                if (offset == span.Value.End &&
                    (boundaryChild is null || (span.Value.Length > 0 && (boundaryLength == 0 || span.Value.Length < boundaryLength))))
                {
                    boundaryChild = child;
                    boundaryLength = span.Value.Length;
                }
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
            if (macroSite.ProcMacroSyntax is { } pmDecl)
            {
                var pmSource = pmDecl.Name.Source ?? pmDecl.GetSource() ?? SyntaxTree.SourceText;
                var pmSpan = pmDecl.GetSpan() ?? default;
                var pmNameSpan = pmDecl.Name.GetSpan() ?? pmSpan;
                return new DefinitionLocation(
                    pmSource.FilePath ?? SyntaxTree.FilePath,
                    TextSpanInfo.FromSpan(pmSpan, pmSource),
                    TextSpanInfo.FromSpan(pmNameSpan, pmSource),
                    pmDecl.Name.Value,
                    nameof(SymbolKind.ProcMacro),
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
            : TryResolveCallParenAtPosition(node, ancestors, offset, out _, out var parenSym, out _)
                ? parenSym
                : ResolveSymbolAtNode(node, ancestors);
        if (symbol is null)
            return null;

        var defSyntax = GetSymbolDeclarationSyntax(symbol);
        var defSource = defSyntax?.GetSource();
        if (defSyntax is null && !Compilation.Context.IsDeclaredInCurrentProject(FindSymbolHandle(symbol)))
            return null;

        string? defPath = defSource?.FilePath ?? SyntaxTree.FilePath;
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
        Symbol? symbol = null;
        if (FindMacroSiteAt(line, column) is { } macroSite)
        {
            if (macroSite.ProcMacroSyntax is { } pmDecl)
                symbol = Compilation.Context.ProcMacroSymbols.FirstOrDefault(p => p.Syntax == pmDecl);
            else if (macroSite.MacroSyntax is { } mDecl)
                symbol = Compilation.Context.MacroSymbols.FirstOrDefault(m => m.Syntax == mDecl);
        }

        if (symbol is null)
        {
            var hit = FindNodeAndAncestorsAt(line, column);
            if (hit is null)
                return [];

            var (node, ancestors) = hit.Value;
            int offset = GetOffset(line, column);
            symbol = TryResolveArrowAtPosition(node, ancestors, offset, out _, out var arrowSym)
                ? arrowSym
                : TryResolveCallParenAtPosition(node, ancestors, offset, out _, out var parenSym, out _)
                    ? parenSym
                    : ResolveSymbolAtNode(node, ancestors);
            if (symbol is null)
                return [];
        }

        var targetHandle = FindSymbolHandle(symbol);
        var results = new List<ReferenceLocation>();

        var seenRefs = new HashSet<(string? FilePath, int Start, int Length)>();

        if (includeDeclaration)
        {
            var defSyntax = GetSymbolDeclarationSyntax(symbol);
            if (defSyntax != null)
            {
                var defSource = defSyntax.GetSource();
                string? defPath = defSource?.FilePath ?? SyntaxTree.FilePath;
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

            if (symbol is MacroSymbol or ProcMacroSymbol)
            {
                foreach (var site in model.MacroInvocations)
                {
                    bool matches = (symbol is MacroSymbol tm && ReferenceEquals(site.MacroSyntax, tm.Syntax)) ||
                                   (symbol is ProcMacroSymbol tpm && ReferenceEquals(site.ProcMacroSyntax, tpm.Syntax));
                    if (matches)
                        TryAddMacroSiteReference(tree, site.Span, results, seenRefs);
                }
            }
        }

        return results;
    }

    /// <summary> Records a preserved macro invocation span into <paramref name="results"/> if not already seen. </summary>
    private static void TryAddMacroSiteReference(
        SyntaxTree tree,
        TextSpan span,
        List<ReferenceLocation> results,
        HashSet<(string? FilePath, int Start, int Length)> seenRefs)
    {
        if (span.Length <= 0)
            return;

        string? filePath = tree.FilePath;
        if (!seenRefs.Add((filePath, span.Start, span.Length)))
            return;

        var spanInfo = TextSpanInfo.FromSpan(span, tree.SourceText);
        results.Add(new ReferenceLocation(filePath, spanInfo, false, GetContextLine(tree.SourceText, span)));
    }

    /// <summary>
    /// LSP CodeLens: collects visible reference counts and usage locations for declarations in this file.
    /// Counts exclude each symbol's own declaration site, matching standard IDE CodeLens behavior.
    /// </summary>
    /// <returns>Ordered list of CodeLens summaries for declarations in this syntax tree.</returns>
    public IReadOnlyList<CodeLensInfo> GetCodeLenses()
    {
        var context = Compilation.Context;
        var entries = new List<(Symbol Symbol, SymbolHandle Handle, TextSpanInfo NameSpanInfo, List<ReferenceLocation> Locations, HashSet<(string? FilePath, int Start, int Length)> SeenRefs)>();
        var indexByHandle = new Dictionary<SymbolHandle, int>();

        void AddCandidate(SymbolHandle handle, Symbol symbol)
        {
            var declSyntax = GetSymbolDeclarationSyntax(symbol);
            if (declSyntax is null || !ReferenceEquals(declSyntax.GetSource(), SyntaxTree.SourceText))
                return;

            if (GetSymbolNameSpan(symbol) is not { } nameSpan ||
                nameSpan.Length <= 0 ||
                nameSpan.Start < 0 ||
                nameSpan.End > SyntaxTree.SourceText.Length)
                return;

            if (indexByHandle.ContainsKey(handle))
                return;

            var nameSpanInfo = TextSpanInfo.FromSpan(nameSpan, SyntaxTree.SourceText);
            var seen = new HashSet<(string? FilePath, int Start, int Length)>
            {
                (SyntaxTree.FilePath, nameSpanInfo.Start, nameSpanInfo.Length)
            };

            indexByHandle[handle] = entries.Count;
            entries.Add((symbol, handle, nameSpanInfo, new List<ReferenceLocation>(), seen));
        }

        for (int i = 0; i < context.TypeSymbols.Count; i++) AddCandidate(context.MakeHandle(EishoCodec.TableId.TypeDef, i), context.TypeSymbols[i]);
        for (int i = 0; i < context.FunctionSymbols.Count; i++) AddCandidate(context.MakeHandle(EishoCodec.TableId.FuncDef, i), context.FunctionSymbols[i]);
        for (int i = 0; i < context.PropertySymbols.Count; i++) AddCandidate(context.MakeHandle(EishoCodec.TableId.PropertyDef, i), context.PropertySymbols[i]);
        for (int i = 0; i < context.MacroSymbols.Count; i++) AddCandidate(context.MakeHandle(SymbolKind.Macro, i), context.MacroSymbols[i]);
        for (int i = 0; i < context.ProcMacroSymbols.Count; i++) AddCandidate(context.MakeHandle(SymbolKind.ProcMacro, i), context.ProcMacroSymbols[i]);
        for (int i = 0; i < context.AliasSymbols.Count; i++) AddCandidate(context.MakeHandle(EishoCodec.TableId.AliasDef, i), context.AliasSymbols[i]);
        for (int i = 0; i < context.AttributeSymbols.Count; i++) AddCandidate(context.MakeHandle(EishoCodec.TableId.AttrDef, i), context.AttributeSymbols[i]);

        if (entries.Count == 0)
            return [];

        var macroIndexBySyntax = new Dictionary<SyntaxNode, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].Symbol is MacroSymbol ms)
                macroIndexBySyntax[ms.Syntax] = i;
            else if (entries[i].Symbol is ProcMacroSymbol pms)
                macroIndexBySyntax[pms.Syntax] = i;
        }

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

            if (macroIndexBySyntax.Count > 0)
            {
                foreach (var site in model.MacroInvocations)
                {
                    SyntaxNode? macroSyntax = site.MacroSyntax ?? (SyntaxNode?)site.ProcMacroSyntax;
                    if (macroSyntax is not null && macroIndexBySyntax.TryGetValue(macroSyntax, out int mIdx))
                    {
                        var entry = entries[mIdx];
                        TryAddMacroSiteReference(tree, site.Span, entry.Locations, entry.SeenRefs);
                    }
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

    /// <summary> Records a reference location for <paramref name="refNode"/> if it belongs to <paramref name="tree"/> and has not yet been seen. </summary>
    private static void TryAddNodeReference(
        SyntaxTree tree,
        SyntaxNode refNode,
        List<ReferenceLocation> results,
        HashSet<(string? FilePath, int Start, int Length)> seenRefs)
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

    /// <summary> Records a reference location for an arrow (<c>-&gt;</c>) operator invocation on <paramref name="arrowAccess"/>. </summary>
    private static void TryAddArrowReference(
        SyntaxTree tree,
        MemberAccessExpression arrowAccess,
        List<ReferenceLocation> results,
        HashSet<(string? FilePath, int Start, int Length)> seenRefs)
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
    private HoverTypeVerbosity activeParamVerbosity = HoverTypeVerbosity.Full;
    private HoverTypeVerbosity activeReturnVerbosity = HoverTypeVerbosity.Full;

    /// <summary>
    /// LSP Hover with configurable parameter and return type qualification verbosity.
    /// </summary>
    public HoverInfo? GetHover(int line, int column, HoverTypeVerbosity parameterTypeVerbosity, HoverTypeVerbosity returnTypeVerbosity)
    {
        var prevParam = activeParamVerbosity;
        var prevRet = activeReturnVerbosity;
        activeParamVerbosity = parameterTypeVerbosity;
        activeReturnVerbosity = returnTypeVerbosity;
        try
        {
            return GetHover(line, column);
        }
        finally
        {
            activeParamVerbosity = prevParam;
            activeReturnVerbosity = prevRet;
        }
    }

    public HoverInfo? GetHover(int line, int column)
    {
        if (FindMacroSiteAt(line, column) is { } macroSite)
        {
            var spanInfoMacro = TextSpanInfo.FromSpan(macroSite.Span, SyntaxTree.SourceText);
            if (macroSite.MacroSyntax is { } mDecl)
                return new HoverInfo(spanInfoMacro, $"macro ${macroSite.MacroName}", null, GetSyntaxDocumentation(mDecl));
            if (macroSite.ProcMacroSyntax is { } pmDecl)
            {
                var doc = GetSyntaxDocumentation(pmDecl);
                var pmSym = Compilation.Context.ProcMacroSymbols.FirstOrDefault(p => ReferenceEquals(p.Syntax, pmDecl));
                string sigText = pmSym is not null ? FormatProcMacroSignature(pmSym) : FormatProcMacroDeclarationHeader(pmDecl);
                return new HoverInfo(spanInfoMacro, sigText, null, doc);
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
            var arrowSubs = BuildHoverTypeSubstitutions(arrowAccess, ancestors, arrowSym);
            return new HoverInfo(arrowSpanInfo, FormatSymbolHover(arrowSym, arrowSubs), GetQualifiedSymbolType(arrowSym, arrowSubs), GetSymbolDocumentation(arrowSym));
        }

        if (TryResolveCallParenAtPosition(node, ancestors, offset, out var callParenSpan, out var callParenSym, out var callParenExpr) && callParenSym is not null)
        {
            var parenSpanInfo = TextSpanInfo.FromSpan(callParenSpan, SyntaxTree.SourceText);
            var parenSubs = BuildHoverTypeSubstitutions(callParenExpr ?? node, ancestors, callParenSym);
            return new HoverInfo(parenSpanInfo, FormatSymbolHover(callParenSym, parenSubs), GetQualifiedSymbolType(callParenSym, parenSubs), GetSymbolDocumentation(callParenSym));
        }

        // Hovering over the `with` keyword of a collection `with(...)` modifier shows the invoked CollectionWith method.
        CollectionConstructorModifier? withModNode = node is Token wt && ancestors.Count > 0 && ancestors[^1] is CollectionConstructorModifier parentWith &&
                wt.Span.Start == parentWith.WithKeyword.Span.Start && wt.Span.Length == parentWith.WithKeyword.Span.Length
            ? parentWith
            : (node is CollectionConstructorModifier wcm && offset >= wcm.WithKeyword.Span.Start && offset <= wcm.WithKeyword.Span.End ? wcm : null);
        if (withModNode is not null &&
            NodeSymbols.TryGetValue(withModNode, out var withHandle) &&
            ResolveBoundSymbol(withModNode, ancestors, withHandle) is { } withSym)
        {
            var withSpanInfo = TextSpanInfo.FromSpan(withModNode.WithKeyword.Span, SyntaxTree.SourceText);
            var withSubs = BuildHoverTypeSubstitutions(withModNode, ancestors, withSym);
            return new HoverInfo(withSpanInfo, FormatSymbolHover(withSym, withSubs), GetQualifiedSymbolType(withSym, withSubs), GetSymbolDocumentation(withSym));
        }

        // Hovering over the `new` keyword of an object/array creation shows the resolved New / ManagedNew operator function.
        ObjectCreationExpression? newExprNode = node is Token nt && ancestors.Count > 0 && ancestors[^1] is ObjectCreationExpression parentNew &&
                nt.Span.Start == parentNew.Keyword.Span.Start && nt.Span.Length == parentNew.Keyword.Span.Length
            ? parentNew
            : (node is ObjectCreationExpression oce && offset >= oce.Keyword.Span.Start && offset <= oce.Keyword.Span.End ? oce : null);
        if (newExprNode is not null &&
            Compilation.Context.ResolvedTree.TryGetAllocationOperatorReference(newExprNode, out var allocOpHandle) &&
            ResolveBoundSymbol(newExprNode, ancestors, allocOpHandle) is { } allocOpSym)
        {
            var newSpanInfo = TextSpanInfo.FromSpan(newExprNode.Keyword.Span, SyntaxTree.SourceText);
            var newSubs = BuildHoverTypeSubstitutions(newExprNode, ancestors, allocOpSym);
            return new HoverInfo(newSpanInfo, FormatSymbolHover(allocOpSym, newSubs), GetQualifiedSymbolType(allocOpSym, newSubs), GetSymbolDocumentation(allocOpSym));
        }

        // Hovering over a named argument label (e.g. `capacity` in `with(capacity: expr)` or `foo(bar: expr)`) shows that parameter.
        if (TryResolveNamedArgumentParameter(node, ancestors, offset, out var namedArgNode, out var namedParamSym) && namedParamSym is not null)
        {
            var naSpanInfo = TextSpanInfo.FromSpan(namedArgNode!.Name.Span, SyntaxTree.SourceText);
            var naSubs = BuildHoverTypeSubstitutions(namedArgNode, ancestors, namedParamSym);
            return new HoverInfo(naSpanInfo, FormatSymbolHover(namedParamSym, naSubs), GetQualifiedSymbolType(namedParamSym, naSubs), GetSymbolDocumentation(namedParamSym));
        }

        var nodeSpan = node.GetSpan() ?? default;
        var spanInfo = TextSpanInfo.FromSpan(nodeSpan, SyntaxTree.SourceText);

        if (TryResolveLiteralHover(node, ancestors, offset, out var literalHover))
            return literalHover;

        Symbol? symbol = ResolveSymbolAtNode(node, ancestors);
        if (symbol is not null)
        {
            var hoverSubs = BuildHoverTypeSubstitutions(node, ancestors, symbol);
            string display = FormatSymbolHover(symbol, hoverSubs);
            string? qualType = GetQualifiedSymbolType(symbol, hoverSubs);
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

        // Fall back to expression type hover (never show raw `<unresolved>` on namespace/incomplete prefixes)
        if (node is Expression expr && ExpressionTypes.TryGetValue(expr, out var exprType) && !exprType.IsUnresolved)
        {
            string qualType = exprType.ToQualifiedString(Compilation.Context, includeModule: true);
            return new HoverInfo(spanInfo, qualType, qualType, null);
        }

        foreach (var ancestor in ancestors.AsEnumerable().Reverse())
        {
            if (ancestor is Expression aExpr && ExpressionTypes.TryGetValue(aExpr, out var aType) && !aType.IsUnresolved)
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
    /// Excludes explicit trait-scoped operator/trait members unless explicitly viewed as that trait.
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

        // 1. Check member-access / scope-resolution / macro triggers preceding any partial identifier
        int identStart = offset;
        while (identStart > 0 && IsIdentifierByte(source[identStart - 1]))
            identStart--;

        if (TryAddMacroCompletionsAtOffset(source, identStart, offset, cursorScope, currentType, currentExtension, results, seen))
            return results;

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
                    TryResolveArrowDerefTarget(context, arrowRecvType, out var targetType))
                {
                    AddTypeMemberCompletions(targetType, isStaticAccess: false, isExplicitTraitAccess: false, currentType, currentExtension, results, seen);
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
            if (TryAddNamespaceCompletionsBefore(opEnd, cursorScope, currentType, currentExtension, inTypePosition, results, seen))
                return results;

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

        results.Sort(static (a, b) => string.CompareOrdinal(a.SortText ?? a.Label, b.SortText ?? b.Label));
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
        int offset = GetOffset(line, column);
        var hit = FindNodeAndAncestorsAt(line, column);
        var call = hit?.Ancestors.OfType<CallExpression>().LastOrDefault();
        if (call is null && hit?.Node is CallExpression ce)
            call = ce;

        var ctorCall = hit?.Ancestors.OfType<ConstructorCallExpression>().LastOrDefault();
        if (ctorCall is null && hit?.Node is ConstructorCallExpression cce)
            ctorCall = cce;

        var macroInv = hit?.Ancestors.OfType<MacroInvocationExpression>().LastOrDefault();
        if (macroInv is null && hit?.Node is MacroInvocationExpression mie)
            macroInv = mie;

        int callStart = call?.GetSpan()?.Start ?? -1;
        int ctorStart = ctorCall?.GetSpan()?.Start ?? -1;
        int bestCallStart = Math.Max(callStart, ctorStart);

        if (macroInv is not null && (bestCallStart < 0 || (macroInv.GetSpan()?.Start ?? -1) > bestCallStart))
            return TryBuildMacroSignatureHelp(macroInv, offset);

        if (TryBuildTokenMacroSignatureHelp(offset, minStartOffset: bestCallStart) is { } tokenMacroSig)
            return tokenMacroSig;

        if (ctorCall is not null && ctorStart > callStart)
        {
            if (!NodeSymbols.TryGetValue(ctorCall, out var ctorHandle))
                return null;
            var ctorSym = Compilation.Context.GetSymbol(ctorHandle);
            if (ctorSym is null)
                return null;

            int ctorActiveParam = ComputeActiveParameterIndex(ctorCall.OpenParen, ctorCall.Arguments, offset);
            return new SignatureHelpInfo([CreateSignatureItem(ctorSym, omitReceiver: true)], 0, ctorActiveParam);
        }

        if (call is null)
            return null;

        Symbol? calleeSymbol = null;
        if (NodeSymbols.TryGetValue(call, out var callHandle))
            calleeSymbol = Compilation.Context.GetSymbol(callHandle);
        else if (call.Callee is not null && NodeSymbols.TryGetValue(call.Callee, out var calleeHandle))
            calleeSymbol = Compilation.Context.GetSymbol(calleeHandle);

        if (calleeSymbol is null)
            return null;

        bool omitReceiver = ShouldOmitReceiverParameter(call, calleeSymbol);
        int activeParam = ComputeActiveParameterIndex(call.OpenParen, call.Arguments, offset);

        var sig = CreateSignatureItem(calleeSymbol, omitReceiver);
        return new SignatureHelpInfo([sig], 0, activeParam);
    }

    /// <summary> Returns whether <paramref name="call"/> supplies the receiver parameter implicitly (instance/indirect/implicit-this call). </summary>
    private bool ShouldOmitReceiverParameter(CallExpression call, Symbol calleeSymbol)
    {
        if (calleeSymbol is not FunctionSymbol m || !m.IsMethod || m.Flags.HasFlag(FunctionFlags.Static))
            return false;

        if (call.Callee is MemberAccessExpression ma && ma.Expression is not null)
        {
            if (ma.Dot.Kind != TokenKind.MinusGreaterThan &&
                NodeSymbols.TryGetValue(ma.Expression, out var recvHandle) &&
                Compilation.Context.GetSymbol(recvHandle) is TypeSymbol or AliasSymbol)
            {
                return false;
            }
            return true;
        }

        // Bare method call inside an instance method (implicit `this.Method(...)`).
        return true;
    }

    /// <summary> Computes the 0-based active argument index inside a call's parentheses at <paramref name="offset"/>. </summary>
    private int ComputeActiveParameterIndex(Token openParen, SeparatedSyntaxList<Expression> arguments, int offset)
    {
        if (SyntaxTree.Tokens is { Count: > 0 } tokens && openParen.Span.End <= offset)
        {
            int depth = 0;
            int commaCount = 0;
            bool entered = false;
            for (int i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Span.Start >= offset)
                    break;
                if (!entered)
                {
                    if (tok.Span.Start >= openParen.Span.Start && tok.Kind == TokenKind.LeftParen)
                        entered = true;
                    continue;
                }

                if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
                    depth++;
                else if (tok.Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
                {
                    if (depth == 0)
                        break;
                    depth--;
                }
                else if (depth == 0 && tok.Kind == TokenKind.Comma)
                    commaCount++;
            }

            if (entered)
                return commaCount;
        }

        int activeParam = 0;
        for (int i = 0; i < arguments.Count; i++)
        {
            var argSpan = arguments[i].GetSpan();
            if (argSpan.HasValue && offset > argSpan.Value.End)
                activeParam = i + 1;
        }
        return activeParam;
    }

    /// <summary> Resolves the procedural or declarative macro symbol invoked within <c>[macroStart..macroEnd]</c>. </summary>
    private Symbol? ResolveMacroSymbolForSpan(int macroStart, int macroEnd, string fallbackName)
    {
        var context = Compilation.Context;
        foreach (var site in MacroInvocations)
        {
            if (site.Span.Start >= macroStart && site.Span.End <= macroEnd)
            {
                if (site.ProcMacroSyntax is { } sitePm)
                {
                    if (context.ProcMacroSymbols.FirstOrDefault(p => ReferenceEquals(p.Syntax, sitePm)) is { } foundPm)
                        return foundPm;
                }
                if (site.MacroSyntax is { } siteM)
                {
                    if (context.MacroSymbols.FirstOrDefault(m => ReferenceEquals(m.Syntax, siteM)) is { } foundM)
                        return foundM;
                }
            }
        }

        return (Symbol?)context.ProcMacroSymbols.FirstOrDefault(p =>
                p.MacroKind == ProcMacroKind.Function && p.Name.Text == fallbackName)
            ?? context.MacroSymbols.FirstOrDefault(m => m.Name.Text == fallbackName);
    }

    /// <summary> Builds signature help by scanning <see cref="SyntaxTree.Tokens"/> for an enclosing <c>$Macro(...)</c> call (supports expanded or incomplete calls). </summary>
    private SignatureHelpInfo? TryBuildTokenMacroSignatureHelp(int offset, int minStartOffset)
    {
        if (SyntaxTree.Tokens is not { Count: > 0 } tokens)
            return null;

        var openStack = new List<(TokenKind Kind, int TokIndex, int CommaCount)>();
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Span.Start >= offset)
                break;

            if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
            {
                openStack.Add((tok.Kind, i, 0));
            }
            else if (tok.Span.End <= offset && tok.Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
            {
                if (openStack.Count > 0)
                    openStack.RemoveAt(openStack.Count - 1);
            }
            else if (tok.Span.End <= offset && tok.Kind == TokenKind.Comma && openStack.Count > 0)
            {
                var top = openStack[^1];
                openStack[^1] = (top.Kind, top.TokIndex, top.CommaCount + 1);
            }
        }

        for (int s = openStack.Count - 1; s >= 0; s--)
        {
            var (kind, openIdx, commaCount) = openStack[s];
            if (kind != TokenKind.LeftParen || openIdx < 2)
                continue;

            int nameIdx = openIdx - 1;
            if (tokens[nameIdx].Kind != TokenKind.Identifier)
                continue;

            string leafName = tokens[nameIdx].Value;
            int macroEnd = tokens[nameIdx].Span.End;
            int scan = nameIdx - 1;
            while (scan >= 1 && tokens[scan].Kind is TokenKind.Dot or TokenKind.ColonColon &&
                   tokens[scan - 1].Kind == TokenKind.Identifier)
            {
                scan -= 2;
            }

            if (scan < 0 || tokens[scan].Kind != TokenKind.Dollar)
                continue;

            int macroStart = tokens[scan].Span.Start;
            if (macroStart <= minStartOffset)
                continue;

            var callee = ResolveMacroSymbolForSpan(macroStart, macroEnd, leafName);
            if (callee is null)
                return null;

            return new SignatureHelpInfo([CreateSignatureItem(callee)], 0, commaCount);
        }

        return null;
    }

    /// <summary> Builds signature help for a procedural or declarative macro invocation at <paramref name="offset"/>. </summary>
    private SignatureHelpInfo? TryBuildMacroSignatureHelp(MacroInvocationExpression macroInv, int offset)
    {
        Symbol? calleeSymbol = null;
        if (NodeSymbols.TryGetValue(macroInv, out var invHandle))
            calleeSymbol = Compilation.Context.GetSymbol(invHandle);

        if (calleeSymbol is null)
        {
            int macroStart = macroInv.DollarToken.Span.Start;
            int macroEnd = macroInv.Name.GetSpan()?.End ?? macroInv.DollarToken.Span.End;
            string leafName = ExtractNameParts(macroInv.Name).LastOrDefault() ?? macroInv.Name.ToString() ?? "";
            calleeSymbol = ResolveMacroSymbolForSpan(macroStart, macroEnd, leafName);
        }

        if (calleeSymbol is null)
            return null;

        int activeParam = 0;
        int depth = 0;
        foreach (var tok in macroInv.BodyTokens)
        {
            if (tok.Span.End > offset)
                break;
            if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
                depth++;
            else if (tok.Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
                depth = Math.Max(0, depth - 1);
            else if (depth == 0 && tok.Kind == TokenKind.Comma)
                activeParam++;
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

    /// <summary> Finds the preserved macro invocation site covering the given 1-based line and column, if any. </summary>
    private ResolvedTree.MacroInvocationSite? FindMacroSiteAt(int line, int column)
    {
        if (MacroInvocations.Count == 0)
            return null;

        var lines = SyntaxTree.SourceText.Lines;
        if (line < 1 || line > lines.Length)
            return null;

        int offset = lines[line - 1].Start + Math.Max(0, column - 1);
        ResolvedTree.MacroInvocationSite? best = null;
        foreach (var site in MacroInvocations)
        {
            if (offset >= site.Span.Start && offset <= site.Span.End &&
                (best is null || site.Span.Length < best.Span.Length))
            {
                best = site;
            }
        }
        return best;
    }

    /// <summary> Returns the focused highlight span (typically the leaf identifier or operator token) for a referenced syntax node. </summary>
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
        SelfType selfT => selfT.Keyword.Span,
        SelfExpression selfE => selfE.Keyword.Span,
        GenericType gt => gt.Name.Span,
        AttributeApplication attr => attr.Name.GetSpan(),
        EnumVariantPattern evp => evp.Name.GetSpan(),
        VariablePattern vp => vp.Name.GetSpan(),
        BinaryExpression bin => bin.OperatorToken.Span,
        AssignmentExpression assign => assign.EqualsOperator.Span,
        UnaryExpression unary => unary.OperatorToken.Span,
        AsExpression asExpr => asExpr.AsKeyword.Span,
        IsExpression isExpr => isExpr.IsKeyword.Span,
        IndexExpression idx => idx.OpenBracketToken.Span,
        GenericIndexExpression genIdx => genIdx.LessThanToken.Span,
        PackIndexExpression packIdx => packIdx.OpenBracketToken.Span,
        FunctionTypeSyntax fn => fn.FuncKeyword.Span,
        TupleType tup => tup.OpenParen.Span,
        _ => null
    };

    /// <summary> Resolves the semantic <see cref="Symbol"/> associated with <paramref name="node"/> or its nearest relevant ancestor. </summary>
    private Symbol? ResolveSymbolAtNode(SyntaxNode node, List<SyntaxNode> ancestors)
    {
        if (NodeSymbols.TryGetValue(node, out var handle) &&
            ResolveBoundSymbol(node, ancestors, handle) is { } directSym)
            return directSym;

        var declared = FindDeclaredSymbol(node);
        if (declared != null)
            return declared;

        if (IsTypeSyntaxStoppingDeclarationWalk(node, ancestors) || node is CollectionExpression)
            return null;

        if (TryResolveSpeculativeTypeMemberSymbol(node, ancestors) is { } specSym)
            return specSym;

        foreach (var ancestor in ancestors.AsEnumerable().Reverse())
        {
            if (ancestor is CollectionConstructorModifier wcm &&
                !(node is Token wt && wt.Span.Start == wcm.WithKeyword.Span.Start && wt.Span.Length == wcm.WithKeyword.Span.Length))
            {
                break;
            }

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

    /// <summary> Resolves a named argument label (e.g. <c>capacity</c> in <c>with(capacity: x)</c> or <c>foo(bar: x)</c>) to its target parameter symbol. </summary>
    private bool TryResolveNamedArgumentParameter(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out NamedArgumentExpression? namedArg,
        out ParameterSymbol? paramSym)
    {
        namedArg = null;
        paramSym = null;

        int containerIdx = -1;
        if (node is Token tok && ancestors.Count >= 2 && ancestors[^1] is NamedArgumentExpression parentNamed &&
            tok.Span.Start == parentNamed.Name.Span.Start && tok.Span.Length == parentNamed.Name.Span.Length)
        {
            namedArg = parentNamed;
            containerIdx = ancestors.Count - 2;
        }
        else if (node is NamedArgumentExpression na && offset >= na.Name.Span.Start && offset <= na.Name.Span.End && ancestors.Count >= 1)
        {
            namedArg = na;
            containerIdx = ancestors.Count - 1;
        }

        if (namedArg is null || containerIdx < 0)
            return false;

        var container = ancestors[containerIdx];
        SymbolHandle callableHandle = default;
        if (container is CollectionConstructorModifier withMod)
            NodeSymbols.TryGetValue(withMod, out callableHandle);
        else if (container is CallExpression call)
        {
            if (!NodeSymbols.TryGetValue(call.Callee, out callableHandle))
                NodeSymbols.TryGetValue(call, out callableHandle);
        }
        else if (container is ConstructorCallExpression ctor)
            NodeSymbols.TryGetValue(ctor, out callableHandle);

        if (callableHandle == default)
            return false;

        var containerAncestors = containerIdx > 0 ? ancestors.GetRange(0, containerIdx) : [];
        if (ResolveBoundSymbol(container, containerAncestors, callableHandle) is not FunctionSymbol fnSym)
            return false;

        string targetName = namedArg.Name.Value;
        for (int i = 0; i < fnSym.Parameters.Count; i++)
        {
            if (Compilation.Context.GetParameterSymbol(fnSym.Parameters[i]) is { } p &&
                !p.IsReceiver &&
                string.Equals(p.Name.Text, targetName, StringComparison.Ordinal))
            {
                paramSym = p;
                return true;
            }
        }

        return false;
    }

    /// <summary> Returns whether <paramref name="node"/> is a synthetic type node for a <c>this</c> receiver parameter. </summary>
    private static bool IsSyntheticReceiverOrVarType(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors)
    {
        if (node is not SimpleType)
            return false;

        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            if (ancestors[i] is ParameterVariableDeclarator pvd)
                return pvd.IsReceiver;
            if (ancestors[i] is Parameter or VariableDeclaration or FunctionSignature or FunctionDeclaration)
                break;
        }

        return false;
    }

    /// <summary> Returns whether <paramref name="node"/> is a non-synthetic type syntax that should stop declaration ancestor fallback. </summary>
    private static bool IsTypeSyntaxStoppingDeclarationWalk(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors) =>
        node is TypeSyntax && !IsSyntheticReceiverOrVarType(node, ancestors);

    /// <summary> Returns whether walking past <paramref name="ancestor"/> would cross into an unrelated enclosing declaration. </summary>
    private static bool StopsDeclarationAncestorWalk(SyntaxNode ancestor, IReadOnlyList<SyntaxNode> allAncestors)
    {
        if (ancestor is TypeSyntax)
        {
            int idx = ((List<SyntaxNode>)allAncestors).LastIndexOf(ancestor);
            var parentSlice = idx > 0 ? allAncestors.Take(idx).ToList() : [];
            return !IsSyntheticReceiverOrVarType(ancestor, parentSlice);
        }

        return ancestor is FunctionBody or TypeBody or Expression or PatternSyntax or LocalStatement or ReturnStatement or TopLevelReturnStatement or ThrowStatement or CollectionConstructorModifier;
    }

    /// <summary> Resolves hover type information when the cursor is on a resolved type syntax node. </summary>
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

    /// <summary>
    /// Resolves a bound <see cref="SymbolHandle"/> to its <see cref="Symbol"/>, falling back to enclosing function local tables for locals.
    /// </summary>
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
                        fn.TryGetLocalVariable(handle.RowIndex, out candidate);

                    if (candidate is not null && (expectedName is null || candidate.Name.Text == expectedName))
                        return candidate;
                }
                else if (ancestors[i] is MemberPropertyDeclaration pd && FindDeclaredSymbol(pd) is PropertySymbol propSym)
                {
                    var propLocals = propSym.GetterLocalVariables.Concat(propSym.SetterLocalVariables);
                    foreach (var lvH in propLocals)
                    {
                        if (lvH.RowIndex == handle.RowIndex &&
                            Compilation.Context.GetSymbol(lvH) is LocalVariableSymbol propLocal &&
                            (expectedName is null || propLocal.Name.Text == expectedName))
                            return propLocal;
                    }
                }
            }

            foreach (var fn in Compilation.Context.FunctionSymbols)
            {
                if (fn.Syntax is null &&
                    fn.TryGetLocalVariable(handle.RowIndex, out var topLocal) &&
                    (expectedName is null || topLocal.Name.Text == expectedName))
                {
                    return topLocal;
                }
            }
        }

        return null;
    }

    /// <summary>Resolves the <see cref="SymbolHandle"/> for <paramref name="symbol"/> from its enclosing scope table.</summary>
    internal static SymbolHandle FindSymbolHandle(Symbol symbol)
    {
        foreach (var (h, s) in symbol.EnclosingScope.Symbols)
        {
            if (ReferenceEquals(s, symbol))
                return h;
        }
        return default;
    }

    /// <summary> Finds the symbol declared directly by <paramref name="node"/>, unwrapping top-level, member, and local declaration wrappers. </summary>
    private Symbol? FindDeclaredSymbol(SyntaxNode node)
    {
        var context = Compilation.Context;
        return node switch
        {
            TopLevelTypeDeclaration topType => FindDeclaredSymbol(topType.Type),
            TopLevelFunctionDeclaration topFn => FindDeclaredSymbol(topFn.Function),
            TopLevelPropertyDeclaration topProp => FindDeclaredSymbol(topProp.Property),
            TopLevelVariableDeclaration topVar => FindDeclaredSymbol(topVar.Declaration),
            TopLevelConstantDeclaration topConst => FindDeclaredSymbol(topConst.Declaration),
            TopLevelAliasDeclaration topAlias => FindDeclaredSymbol(topAlias.Alias),
            TopLevelMacroDeclaration topMacro => FindDeclaredSymbol(topMacro.Macro),
            TopLevelProcMacroDeclaration topProcMacro => FindDeclaredSymbol(topProcMacro.ProcMacro),
            TopLevelAttributeDeclaration topAttr => FindDeclaredSymbol(topAttr.Attribute),
            TopLevelExtensionDeclaration topExt => FindDeclaredSymbol(topExt.Extension),
            MemberTypeDeclaration memType => FindDeclaredSymbol(memType.Type),
            MemberFunctionDeclaration memFn => FindDeclaredSymbol(memFn.Function),
            MemberFieldDeclaration memFld => FindDeclaredSymbol(memFld.Declaration),
            MemberConstantDeclaration memConst => FindDeclaredSymbol(memConst.Declaration),
            MemberAliasDeclaration memAlias => FindDeclaredSymbol(memAlias.Alias),
            MemberMacroDeclaration memMacro => FindDeclaredSymbol(memMacro.Macro),
            MemberProcMacroDeclaration memProcMacro => FindDeclaredSymbol(memProcMacro.ProcMacro),
            MemberAttributeDeclaration memAttr => FindDeclaredSymbol(memAttr.Attribute),
            LocalTypeDeclaration localType => FindDeclaredSymbol(localType.Type),
            LocalFunctionDeclaration localFn => FindDeclaredSymbol(localFn.Function),
            LocalVariableDeclarationStatement localVar => FindDeclaredSymbol(localVar.Declaration),
            LocalConstantDeclaration localConst => FindDeclaredSymbol(localConst.Declaration),
            LocalAliasDeclaration localAlias => FindDeclaredSymbol(localAlias.Alias),
            LocalMacroDeclaration localMacro => FindDeclaredSymbol(localMacro.Macro),
            LocalProcMacroDeclaration localProcMacro => FindDeclaredSymbol(localProcMacro.ProcMacro),
            LocalAttributeDeclaration localAttr => FindDeclaredSymbol(localAttr.Attribute),
            TypeDeclaration td => context.TypeSymbols.FirstOrDefault(t => t.Syntax == td),
            FunctionDeclaration fd => context.FunctionSymbols.FirstOrDefault(f => f.Syntax == fd),
            VariableDeclaration vd => context.GlobalVariableSymbols.FirstOrDefault(g => g.Syntax == vd)
                ?? context.FieldSymbols.FirstOrDefault(f => f.Syntax == vd)
                ?? (Symbol?)context.LocalVariableSymbols.FirstOrDefault(l => l.Syntax == vd),
            ConstantDeclaration cd => context.ConstantSymbols.FirstOrDefault(c => c.Syntax == cd),
            UnionVariantDeclaration uv => context.UnionVariantSymbols.FirstOrDefault(u => u.Syntax == uv),
            MemberPropertyDeclaration pd => context.PropertySymbols.FirstOrDefault(p => p.Syntax == pd),
            EnumVariant ev => context.EnumVariantSymbols.FirstOrDefault(v => v.Syntax == ev),
            MacroDeclaration md => context.MacroSymbols.FirstOrDefault(m => m.Syntax == md),
            ProcMacroDeclaration pmd => context.ProcMacroSymbols.FirstOrDefault(m => m.Syntax == pmd),
            AliasDeclaration ad => context.AliasSymbols.FirstOrDefault(a => a.Syntax == ad),
            AttributeSignature attrSig => context.AttributeSymbols.FirstOrDefault(a => a.Syntax == attrSig),
            GenericParameterSyntax gp => context.GenericParameterSymbols.FirstOrDefault(g => g.Syntax == gp),
            ExtensionDeclaration ed => context.ExtensionSymbols.FirstOrDefault(e => e.Syntax == ed),
            Parameter p => context.ParameterSymbols.FirstOrDefault(ps => ps.Syntax == p)
            ?? (Symbol?)context.GenericParameterSymbols.FirstOrDefault(g => g.LiteralParameterSyntax == p),
            TopLevelLabelStatement or LocalLabelStatement => context.LabelSymbols.FirstOrDefault(l => l.Syntax == node),
            _ => null
        };
    }

    /// <summary> Returns the declaration <see cref="SyntaxNode"/> for <paramref name="symbol"/>, or <see langword="null"/> if synthetic. </summary>
    private static SyntaxNode? GetSymbolDeclarationSyntax(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax,
        FunctionSymbol f => f.Syntax,
        GlobalVariableSymbol g => g.Syntax,
        FieldSymbol fld => fld.Syntax,
        LocalVariableSymbol lv => lv.DeclarationNode,
        ConstantSymbol c => c.Syntax,
        PropertySymbol prop => prop.Syntax,
        EnumVariantSymbol ev => ev.Syntax,
        MacroSymbol macro => macro.Syntax,
        ProcMacroSymbol procMacro => procMacro.Syntax,
        AttributeSymbol attr => attr.Syntax,
        GenericParameterSymbol gp => gp.Syntax,
        ExtensionSymbol ext => ext.Syntax,
        ParameterSymbol p => p.Syntax,
        AliasSymbol a => a.Syntax,
        LabelSymbol lbl => lbl.Syntax,
        _ => null
    };

    /// <summary> Returns the identifier/name <see cref="TextSpan"/> within <paramref name="symbol"/>'s declaration syntax. </summary>
    private static TextSpan? GetSymbolNameSpan(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax?.Name.GetSpan(),
        FunctionSymbol f => f.Syntax?.Signature.Identifier.GetSpan(),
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
        ProcMacroSymbol procMacro => procMacro.Syntax.Name.GetSpan(),
        AttributeSymbol attr => attr.Syntax?.Name.GetSpan(),
        GenericParameterSymbol gp => gp.Syntax?.Identifier.GetSpan() ?? gp.LiteralParameterSyntax?.Declarator.Identifier.GetSpan(),
        ExtensionSymbol ext => ext.Syntax?.TargetType.GetSpan(),
        ParameterSymbol p => p.Syntax?.Declarator.Identifier.GetSpan(),
        AliasSymbol a => a.Syntax?.Name.GetSpan(),
        LabelSymbol lbl => (lbl.Syntax as LocalLabelStatement)?.Identifier.GetSpan() ?? (lbl.Syntax as TopLevelLabelStatement)?.Identifier.GetSpan(),
        _ => null
    };

    /// <summary> Gets the enclosing type or namespace display name for <paramref name="symbol"/>, if any. </summary>
    private string? GetContainerName(Symbol symbol) => symbol switch
    {
        FunctionSymbol f => f.Parent.HasValue
            ? Compilation.Context.GetSymbol(f.Parent.Value)?.Name.Text
            : (f.ContainingNamespace != null && f.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(f.ContainingNamespace, Compilation.Context.GlobalNamespace) : null),
        FieldSymbol fld => fld.Parent.HasValue ? Compilation.Context.GetSymbol(fld.Parent.Value)?.Name.Text : null,
        TypeSymbol t => t.Parent.HasValue
            ? Compilation.Context.GetSymbol(t.Parent.Value)?.Name.Text
            : (t.ContainingNamespace != null && t.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(t.ContainingNamespace, Compilation.Context.GlobalNamespace) : null),
        GlobalVariableSymbol g => g.ContainingNamespace != null && g.ContainingNamespace != Compilation.Context.GlobalNamespace ? ResolutionContext.GetNamespacePath(g.ContainingNamespace, Compilation.Context.GlobalNamespace) : null,
        ProcMacroSymbol pm => pm.ContainingSymbol.HasValue
            ? Compilation.Context.GetSymbol(pm.ContainingSymbol.Value)?.Name.Text
            : pm.ContainingNamespace != null && pm.ContainingNamespace != Compilation.Context.GlobalNamespace
                ? ResolutionContext.GetNamespacePath(pm.ContainingNamespace, Compilation.Context.GlobalNamespace)
                : null,
        _ => null
    };

    /// <summary> Extracts the trimmed source line text containing the start of <paramref name="span"/>. </summary>
    private static string? GetContextLine(SourceText text, TextSpan span)
    {
        int lineIdx = span.GetStartLine(text);
        if (lineIdx >= 0 && lineIdx < text.Lines.Length)
            return text.Lines[lineIdx].ToString().TrimEnd('\r', '\n');
        return null;
    }

    /// <summary> Converts a 1-based line and column into a clamped zero-based character offset in <see cref="SyntaxTree"/>. </summary>
    private int GetOffset(int line, int column)
    {
        var lines = SyntaxTree.SourceText.Lines;
        if (line < 1 || line > lines.Length)
            return 0;
        return Math.Min(SyntaxTree.SourceText.Length, lines[line - 1].Start + Math.Max(0, column - 1));
    }

    /// <summary> Resolves an overloaded arrow (<c>-&gt;</c>) operator symbol when <paramref name="offset"/> lies within the operator token. </summary>
    private bool TryResolveArrowAtPosition(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out MemberAccessExpression? matchedAccess,
        out Symbol? arrowSymbol)
    {
        MemberAccessExpression? CandidateAt(SyntaxNode s) =>
            s is MemberAccessExpression ma &&
            ma.Dot.Kind is TokenKind.MinusGreaterThan or TokenKind.Dot &&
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

    /// <summary> Resolves a callable <c>Invoke</c>/<c>Call</c> method when <paramref name="offset"/> is on a call's parentheses. </summary>
    private bool TryResolveCallParenAtPosition(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out TextSpan parenSpan,
        out Symbol? callableSymbol,
        out CallExpression? matchedCall)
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

        matchedCall = null;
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
                    if (Compilation.Context.GetSymbol(secH) is FunctionSymbol secMethod &&
                        secMethod.IsMethod &&
                        IsCallableInvokeMethod(secMethod))
                    {
                        parenSpan = matchedToken.Span;
                        callableSymbol = secMethod;
                        return true;
                    }
                }
            }

            if (NodeSymbols.TryGetValue(matchedCall, out var callH) &&
                Compilation.Context.GetSymbol(callH) is FunctionSymbol directMethod &&
                directMethod.IsMethod &&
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

    /// <summary> Returns whether <paramref name="method"/> represents a callable invocation method (<c>Invoke</c>, <c>Call</c>, or <c>Callable*</c>). </summary>
    private static bool IsCallableInvokeMethod(FunctionSymbol method) =>
        method.Flags.HasFlag(FunctionFlags.TraitScoped)
            ? method.ExplicitTraitName?.Last.Text is "Callable" or "CallableMut" or "CallableOnce"
            : method.Name.Text is "Invoke" or "Call";

}
