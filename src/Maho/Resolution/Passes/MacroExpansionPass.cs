using System;
using System.Collections.Generic;
using Maho.Diagnostics;
using Maho.Resolution.Macros;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Resolution pass that expands all macro invocations across the syntax tree,
/// resolving namespace/visibility-scoped declarative macros, statement/member/top-level unrolling,
/// literal suffix macros, and complete nested AST expressions.
/// </summary>
internal sealed class MacroExpansionPass : ResolutionPass
{
    /// <summary>
    /// Collects declarative, literal, and procedural macros across current and referenced trees and iteratively expands macro invocations until fixed point or recursion limit.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        var macroTable = new Dictionary<SymbolPart, MacroDeclaration>();
        var literalMacroTable = new Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration>();
        var intrinsicMacroAttrNames = new HashSet<string>(StringComparer.Ordinal);
        var scopeIndex = new MacroScopeIndex();

        if (context.DiscoveredOperators.IntrinsicMacroAttribute is { } discMacroAttr)
            intrinsicMacroAttrNames.Add(discMacroAttr.Name.Text);

        foreach (var macroSymbol in context.MacroSymbols)
        {
            if (macroSymbol.Syntax is not null)
                macroTable[macroSymbol.Name] = macroSymbol.Syntax;
        }

        foreach (var tree in context.SyntaxTrees)
        {
            var src = tree.FilePath != "<single-file>"
                ? tree.SourceText
                : (tree.Root.GetSource() ?? (tree.Root.Members.Count > 0 ? tree.Root.Members[0].GetSource() : null) ?? tree.SourceText);
            scopeIndex.AddCompilationUnit(tree.Root, src, isExternalProject: false, projectName: context.ModuleName);
            CollectMacros(tree.Root.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
        }

        foreach (var project in context.ReferencedProjects)
        {
            if (project.DiscoveredOperators.IntrinsicMacroAttribute is { } projMacroAttr)
                intrinsicMacroAttrNames.Add(projMacroAttr.Name.Text);

            foreach (var tree in project.SyntaxTrees)
            {
                var src = tree.FilePath != "<single-file>"
                    ? tree.SourceText
                    : (tree.Root.GetSource() ?? (tree.Root.Members.Count > 0 ? tree.Root.Members[0].GetSource() : null) ?? tree.SourceText);
                scopeIndex.AddCompilationUnit(tree.Root, src, isExternalProject: true, projectName: project.ModuleName);
                CollectMacros(tree.Root.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            }
        }

        ulong recursionLimit = context.Options?.MacroRecursionLimit ?? 128;
        var expander = new MacroExpander(context.Diagnostics, recursionLimit, macroTable, context, intrinsicMacroAttrNames, scopeIndex, context.ProcMacroEvaluator);
        if (context.ProcMacroEvaluator is Const.MahoConstEvaluator mce)
            mce.SetActiveExpander(expander);

        ulong currentDepth = 0;
        bool anyExpanded;

        do
        {
            anyExpanded = false;

            if (recursionLimit > 0 && currentDepth > recursionLimit)
                break;

            foreach (var tree in context.SyntaxTrees)
            {
                var root = tree.Root;
                var sourceText = tree.FilePath != "<single-file>"
                    ? tree.SourceText
                    : (root.GetSource() ?? (root.Members.Count > 0 ? root.Members[0].GetSource() : null) ?? tree.SourceText);

                context.CurrentTreeFilePath = tree.FilePath;
                var topScope = new MacroLookupScope(
                    "",
                    [],
                    [],
                    [],
                    sourceText);
                if (ExpandCompilationUnit(root, expander, literalMacroTable, currentDepth, sourceText, topScope))
                {
                    tree.WasMacroExpanded = true;
                    anyExpanded = true;
                }
            }
            context.CurrentTreeFilePath = null;

            if (anyExpanded)
                currentDepth++;

        } while (anyExpanded);
    }

    /// <summary>
    /// Recursively collects macro, literal-macro, and <c>[IntrinsicMacro]</c> declarations from top-level members.
    /// </summary>
    private static void CollectMacros(
        IEnumerable<TopLevel> members,
        Dictionary<SymbolPart, MacroDeclaration> macroTable,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        HashSet<string> intrinsicMacroAttrNames)
    {
        foreach (var member in members)
        {
            if (member is TopLevelLiteralMacroDeclaration litDecl)
                literalMacroTable[(litDecl.LiteralMacro.LiteralKind, litDecl.LiteralMacro.Suffix.Value)] = litDecl.LiteralMacro;
            else if (member is TopLevelMacroDeclaration macroDecl)
                macroTable[new SymbolPart(macroDecl.Macro.Name)] = macroDecl.Macro;
            else if (member is TopLevelAttributeDeclaration attrDecl && IsIntrinsicMacroAttributeDecl(attrDecl.Attribute))
                intrinsicMacroAttrNames.Add(GetLastNameSegment(attrDecl.Attribute.Name));
            else if (member is TopLevelBlockDeclaration topBlock)
                CollectMacros(topBlock.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (member is NamespaceDeclaration ns && ns.Body is NamespaceBlockBody nsBody)
                CollectMacros(nsBody.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (member is TopLevelTypeDeclaration typeDecl && typeDecl.Type.Body is TypeBlockBody body)
                CollectMemberMacros(body.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (member is TopLevelFunctionDeclaration funcDecl && funcDecl.Function.Body is FunctionBlockBody funcBody)
                CollectLocalMacros(funcBody.Locals, macroTable, literalMacroTable, intrinsicMacroAttrNames);
        }
    }

    /// <summary>
    /// Recursively collects macro, literal-macro, and <c>[IntrinsicMacro]</c> declarations from type members.
    /// </summary>
    private static void CollectMemberMacros(
        IEnumerable<Member> members,
        Dictionary<SymbolPart, MacroDeclaration> macroTable,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        HashSet<string> intrinsicMacroAttrNames)
    {
        foreach (var member in members)
        {
            if (member is MemberLiteralMacroDeclaration litDecl)
                literalMacroTable[(litDecl.LiteralMacro.LiteralKind, litDecl.LiteralMacro.Suffix.Value)] = litDecl.LiteralMacro;
            else if (member is MemberMacroDeclaration innerMacro)
                macroTable[new SymbolPart(innerMacro.Macro.Name)] = innerMacro.Macro;
            else if (member is MemberAttributeDeclaration attrDecl && IsIntrinsicMacroAttributeDecl(attrDecl.Attribute))
                intrinsicMacroAttrNames.Add(GetLastNameSegment(attrDecl.Attribute.Name));
            else if (member is MemberTypeDeclaration innerType && innerType.Type.Body is TypeBlockBody innerBody)
                CollectMemberMacros(innerBody.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (member is MemberFunctionDeclaration methodDecl && methodDecl.Function.Body is FunctionBlockBody methodBody)
                CollectLocalMacros(methodBody.Locals, macroTable, literalMacroTable, intrinsicMacroAttrNames);
        }
    }

    /// <summary>
    /// Recursively collects macro, literal-macro, and <c>[IntrinsicMacro]</c> declarations from local statements and nested blocks.
    /// </summary>
    private static void CollectLocalMacros(
        IEnumerable<Local> locals,
        Dictionary<SymbolPart, MacroDeclaration> macroTable,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        HashSet<string> intrinsicMacroAttrNames)
    {
        foreach (var local in locals)
        {
            if (local is LocalLiteralMacroDeclaration litDecl)
                literalMacroTable[(litDecl.LiteralMacro.LiteralKind, litDecl.LiteralMacro.Suffix.Value)] = litDecl.LiteralMacro;
            else if (local is LocalMacroDeclaration localMacro)
                macroTable[new SymbolPart(localMacro.Macro.Name)] = localMacro.Macro;
            else if (local is LocalAttributeDeclaration attrDecl && IsIntrinsicMacroAttributeDecl(attrDecl.Attribute))
                intrinsicMacroAttrNames.Add(GetLastNameSegment(attrDecl.Attribute.Name));
            else if (local is LocalExpressionStatement exprStmt && exprStmt.Expression is BlockExpression block)
                CollectLocalMacros(block.Locals, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (local is LocalExpressionStatement constStmt && constStmt.Expression is ConstExpression constExpr)
                CollectLocalMacros(constExpr.Body.Locals, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (local is LocalFunctionDeclaration localFunc && localFunc.Function.Body is FunctionBlockBody funcBody)
                CollectLocalMacros(funcBody.Locals, macroTable, literalMacroTable, intrinsicMacroAttrNames);
            else if (local is LocalTypeDeclaration localType && localType.Type.Body is TypeBlockBody typeBody)
                CollectMemberMacros(typeBody.Members, macroTable, literalMacroTable, intrinsicMacroAttrNames);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="sig"/> declares the <c>intrinsic</c> <c>IntrinsicMacro</c> attribute.
    /// </summary>
    private static bool IsIntrinsicMacroAttributeDecl(AttributeSignature sig)
    {
        foreach (var mod in sig.Modifiers)
        {
            if (mod.MatchingKind is MatchingKeywordKind.Intrinsic &&
                GetLastNameSegment(sig.Name) == KnownIntrinsics.IntrinsicMacroAttribute)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns the rightmost identifier segment text of a possibly qualified <see cref="NamedSyntax"/>.
    /// </summary>
    private static string GetLastNameSegment(NamedSyntax name) => name switch
    {
        QualifiedName q when q.Parts.Count > 0 => GetLastNameSegment(q.Parts[^1]),
        ScopeQualifiedName sq => GetLastNameSegment(sq.MemberName),
        _ => name.ToString() ?? string.Empty
    };

    /// <summary>
    /// Builds a child <see cref="MacroLookupScope"/> incorporating <c>using</c> and <c>extern using</c> directives from top-level members.
    /// </summary>
    private static MacroLookupScope PushDirectivesFromTopLevels(IReadOnlyList<TopLevel> members, string nsPath, MacroLookupScope parent)
    {
        List<string>? usings = null;
        List<(string ProjectName, string AliasName)>? externUsings = null;

        foreach (var m in members)
        {
            if (m is TopLevelUsingDirective u && u.Directive.Namespace is { } ns)
            {
                usings ??= [.. parent.UsingNamespaces];
                usings.Add(ns.ToString() ?? "");
            }
            else if (m is TopLevelExternUsingDirective eu)
            {
                externUsings ??= [.. parent.ExternUsings];
                string aliasText = eu.Directive.AliasName.ToString() ?? "";
                externUsings.Add((aliasText, aliasText));
            }
        }

        if (nsPath == parent.NamespacePath && usings is null && externUsings is null)
            return parent;

        return new MacroLookupScope(
            nsPath,
            usings ?? parent.UsingNamespaces,
            externUsings ?? parent.ExternUsings,
            parent.LocalScopes,
            parent.Source);
    }

    /// <summary>
    /// Builds a child <see cref="MacroLookupScope"/> incorporating <c>using</c> directives and local macro/proc-macro declarations from type members.
    /// </summary>
    private static MacroLookupScope PushMemberScope(IReadOnlyList<Member> members, MacroLookupScope parent)
    {
        List<string>? usings = null;
        List<(string, string)>? externUsings = null;
        Dictionary<string, MacroDeclaration>? locals = null;
        Dictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>? procLocals = null;

        foreach (var m in members)
        {
            if (m is MemberUsingDirective u && u.Directive.Namespace is { } ns)
            {
                usings ??= [.. parent.UsingNamespaces];
                usings.Add(ns.ToString() ?? "");
            }
            else if (m is MemberExternUsingDirective eu)
            {
                externUsings ??= [.. parent.ExternUsings];
                string aliasText = eu.Directive.AliasName.ToString() ?? "";
                externUsings.Add((aliasText, aliasText));
            }
            else if (m is MemberMacroDeclaration mac)
            {
                locals ??= new Dictionary<string, MacroDeclaration>(StringComparer.Ordinal);
                locals[mac.Macro.Name.Value] = mac.Macro;
            }
            else if (m is MemberProcMacroDeclaration pmac)
            {
                procLocals ??= [];
                procLocals[(pmac.ProcMacro.MacroKind, pmac.ProcMacro.Name.Value)] = pmac.ProcMacro;
            }
        }

        if (usings is null && externUsings is null && locals is null && procLocals is null)
            return parent;

        var localScopes = locals is not null
            ? (IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>>)[.. parent.LocalScopes, locals]
            : parent.LocalScopes;
        var localProcScopes = procLocals is not null
            ? (IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>>)[.. parent.LocalProcScopes, procLocals]
            : parent.LocalProcScopes;
        return new MacroLookupScope(
            parent.NamespacePath,
            usings ?? parent.UsingNamespaces,
            externUsings ?? parent.ExternUsings,
            localScopes,
            parent.Source,
            localProcScopes);
    }

    /// <summary>
    /// Builds a child <see cref="MacroLookupScope"/> incorporating <c>using</c> directives and local macro/proc-macro declarations from local statements.
    /// </summary>
    private static MacroLookupScope PushLocalScope(IReadOnlyList<Local> localsList, MacroLookupScope parent)
    {
        List<string>? usings = null;
        List<(string, string)>? externUsings = null;
        Dictionary<string, MacroDeclaration>? locals = null;
        Dictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>? procLocals = null;

        foreach (var l in localsList)
        {
            if (l is LocalUsingDirective u && u.Directive.Namespace is { } ns)
            {
                usings ??= [.. parent.UsingNamespaces];
                usings.Add(ns.ToString() ?? "");
            }
            else if (l is LocalExternUsingDirective eu)
            {
                externUsings ??= [.. parent.ExternUsings];
                string aliasText = eu.Directive.AliasName.ToString() ?? "";
                externUsings.Add((aliasText, aliasText));
            }
            else if (l is LocalMacroDeclaration mac)
            {
                locals ??= new Dictionary<string, MacroDeclaration>(StringComparer.Ordinal);
                locals[mac.Macro.Name.Value] = mac.Macro;
            }
            else if (l is LocalProcMacroDeclaration pmac)
            {
                procLocals ??= [];
                procLocals[(pmac.ProcMacro.MacroKind, pmac.ProcMacro.Name.Value)] = pmac.ProcMacro;
            }
        }

        if (usings is null && externUsings is null && locals is null && procLocals is null)
            return parent;

        var localScopes = locals is not null
            ? (IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>>)[.. parent.LocalScopes, locals]
            : parent.LocalScopes;
        var localProcScopes = procLocals is not null
            ? (IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>>)[.. parent.LocalProcScopes, procLocals]
            : parent.LocalProcScopes;
        return new MacroLookupScope(
            parent.NamespacePath,
            usings ?? parent.UsingNamespaces,
            externUsings ?? parent.ExternUsings,
            localScopes,
            parent.Source,
            localProcScopes);
    }

    /// <summary>
    /// Expands all macro invocations within a <see cref="CompilationUnit"/> and updates its members if any expansion occurred.
    /// </summary>
    private static bool ExpandCompilationUnit(CompilationUnit unit, MacroExpander expander, Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable, ulong currentDepth, SourceText sourceText, MacroLookupScope parentScope)
    {
        var scope = PushDirectivesFromTopLevels(unit.Members, "", parentScope);
        if (ExpandTopLevels(unit.Members, expander, literalMacroTable, currentDepth, sourceText, scope, out var newMembers))
        {
            unit.Members = newMembers;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Expands macro invocations, attribute macros, and nested declarations across a list of top-level nodes.
    /// </summary>
    private static bool ExpandTopLevels(
        IReadOnlyList<TopLevel> members,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope,
        out List<TopLevel> newMembers)
    {
        bool changed = false;
        newMembers = [];
        MacroLookupScope activeScope = scope;

        foreach (var member in members)
        {
            if (member is NamespaceDeclaration nsFile && nsFile.Body is NamespaceEmptyBody)
            {
                string nextNs = MacroScopeIndex.CombineNamespace(activeScope.NamespacePath, nsFile.Name.ToString() ?? "");
                activeScope = new MacroLookupScope(nextNs, activeScope.UsingNamespaces, activeScope.ExternUsings, activeScope.LocalScopes, activeScope.Source);
                newMembers.Add(member);
            }
            else if (member is TopLevelMacroInvocationDeclaration inv)
            {
                var expanded = expander.ExpandTopLevel(inv.Invocation, currentDepth, inv.ExpansionOrigin, sourceText, activeScope);

                if (expanded.Count == 1 && expanded[0] is TopLevelMacroInvocationDeclaration unexp && ReferenceEquals(unexp.Invocation, inv.Invocation))
                    newMembers.Add(member);
                else
                {
                    newMembers.AddRange(expanded);
                    changed = true;
                }
            }
            else if (LosslessAttributeExtractor.TryExtractFromTopLevel(member, sourceText, out var extracted))
            {
                if (expander.TryExpandAttributeTopLevel(member, extracted!, sourceText, activeScope, out var expandedTopLevels))
                {
                    newMembers.AddRange(expandedTopLevels);
                    changed = true;
                }
                else
                {
                    newMembers.Add(member);
                }
            }
            else if (member is TopLevelProcMacroDeclaration topProc)
            {
                if (ExpandFunctionBody(topProc.ProcMacro.Body, expander, literalMacroTable, currentDepth, sourceText, activeScope))
                    changed = true;
                newMembers.Add(member);
            }
            else if (member is NamespaceDeclaration ns && ns.Body is NamespaceBlockBody nsBody)
            {
                string nextNs = MacroScopeIndex.CombineNamespace(activeScope.NamespacePath, ns.Name.ToString() ?? "");
                var nsScope = PushDirectivesFromTopLevels(nsBody.Members, nextNs, activeScope);
                if (ExpandTopLevels(nsBody.Members, expander, literalMacroTable, currentDepth, sourceText, nsScope, out var expandedNsMembers))
                {
                    nsBody.Members = expandedNsMembers;
                    changed = true;
                }

                newMembers.Add(member);
            }
            else if (member is TopLevelTypeDeclaration typeDecl)
            {
                if (ExpandTypeDeclaration(typeDecl.Type, expander, literalMacroTable, currentDepth, sourceText, activeScope))
                    changed = true;

                newMembers.Add(member);
            }
            else if (member is TopLevelFunctionDeclaration funcDecl)
            {
                if (ExpandFunctionBody(funcDecl.Function.Body, expander, literalMacroTable, currentDepth, sourceText, activeScope))
                    changed = true;

                newMembers.Add(member);
            }
            else if (member is TopLevelConstantDeclaration constDecl)
            {
                var newVal = ExpandExpression(constDecl.Declaration.Value, expander, literalMacroTable, currentDepth, sourceText, activeScope, ref changed);
                if (!ReferenceEquals(newVal, constDecl.Declaration.Value))
                    constDecl.Declaration.Value = newVal;

                newMembers.Add(member);
            }
            else if (member is TopLevelVariableDeclaration varDecl)
            {
                if (varDecl.Declaration.Declarator.Initializer is { } init)
                {
                    var newInit = ExpandExpression(init.Initializer, expander, literalMacroTable, currentDepth, sourceText, activeScope, ref changed);
                    if (!ReferenceEquals(newInit, init.Initializer))
                        init.Initializer = newInit;
                }

                newMembers.Add(member);
            }
            else if (member is TopLevelBlockDeclaration block)
            {
                var blockScope = PushDirectivesFromTopLevels(block.Members, activeScope.NamespacePath, activeScope);
                if (ExpandTopLevelBlock(block, expander, literalMacroTable, currentDepth, sourceText, blockScope))
                    changed = true;

                newMembers.Add(member);
            }
            else if (member is TopLevelStatement stmt)
            {
                if (ExpandTopLevelStatement(stmt, expander, literalMacroTable, currentDepth, sourceText, activeScope))
                    changed = true;

                newMembers.Add(member);
            }
            else
                newMembers.Add(member);
        }

        return changed;
    }

    /// <summary>
    /// Expands macro invocations inside a type declaration's block body.
    /// </summary>
    private static bool ExpandTypeDeclaration(
        TypeDeclaration type,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope parentScope)
    {
        if (type.Body is not TypeBlockBody body)
            return false;

        var typeScope = PushMemberScope(body.Members, parentScope);
        bool changed = ExpandMembersList(body.Members, expander, literalMacroTable, currentDepth, sourceText, typeScope, out var newMembers);

        if (changed)
            body.Members = newMembers;

        return changed;
    }

    /// <summary>
    /// Expands macro invocations, attribute macros, and member expressions across a type's member list.
    /// </summary>
    private static bool ExpandMembersList(
        IReadOnlyList<Member> members,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope,
        out List<Member> newMembers)
    {
        bool changed = false;
        newMembers = [];

        foreach (var member in members)
        {
            if (member is MemberMacroInvocationDeclaration inv)
            {
                var expanded = expander.ExpandMember(inv.Invocation, currentDepth, inv.ExpansionOrigin, sourceText, scope);

                if (expanded.Count == 1 && expanded[0] is MemberMacroInvocationDeclaration unexp && ReferenceEquals(unexp.Invocation, inv.Invocation))
                    newMembers.Add(member);
                else
                {
                    newMembers.AddRange(expanded);
                    changed = true;
                }
            }
            else if (LosslessAttributeExtractor.TryExtractFromMember(member, sourceText, out var extracted))
            {
                if (expander.TryExpandAttributeMember(member, extracted!, sourceText, scope, out var expandedMembers))
                {
                    newMembers.AddRange(expandedMembers);
                    changed = true;
                }
                else
                {
                    newMembers.Add(member);
                }
            }
            else if (member is MemberProcMacroDeclaration memProc)
            {
                if (ExpandFunctionBody(memProc.ProcMacro.Body, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;
                newMembers.Add(member);
            }
            else if (member is MemberBlockDeclaration memBlock)
            {
                var subScope = PushMemberScope(memBlock.Members, scope);
                if (ExpandMembersList(memBlock.Members, expander, literalMacroTable, currentDepth, sourceText, subScope, out var expandedBlockMembers))
                {
                    memBlock.Members = expandedBlockMembers;
                    changed = true;
                }
                newMembers.Add(member);
            }
            else if (member is MemberTypeDeclaration nestedType)
            {
                if (ExpandTypeDeclaration(nestedType.Type, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;

                newMembers.Add(member);
            }
            else if (member is MemberFunctionDeclaration method)
            {
                if (ExpandFunctionBody(method.Function.Body, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;

                newMembers.Add(member);
            }
            else if (member is MemberConstantDeclaration constDecl)
            {
                var newVal = ExpandExpression(constDecl.Declaration.Value, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newVal, constDecl.Declaration.Value))
                    constDecl.Declaration.Value = newVal;

                newMembers.Add(member);
            }
            else if (member is MemberFieldDeclaration fieldDecl)
            {
                if (fieldDecl.Declaration.Declarator.Initializer is { } init)
                {
                    var newInit = ExpandExpression(init.Initializer, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(newInit, init.Initializer))
                        init.Initializer = newInit;
                }

                newMembers.Add(member);
            }
            else if (member is MemberPropertyDeclaration propDecl)
            {
                foreach (var acc in propDecl.Body.Accessors)
                {
                    if (ExpandFunctionBody(acc.Body, expander, literalMacroTable, currentDepth, sourceText, scope))
                        changed = true;
                }

                newMembers.Add(member);
            }
            else
                newMembers.Add(member);
        }

        return changed;
    }

    /// <summary>
    /// Expands macro invocations within a function's lambda or block body.
    /// </summary>
    private static bool ExpandFunctionBody(
        FunctionBody body,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope parentScope)
    {
        if (body is FunctionLambdaBody lambdaBody)
        {
            return ExpandLocal(lambdaBody.Statement, expander, literalMacroTable, currentDepth, sourceText, parentScope);
        }

        if (body is not FunctionBlockBody blockBody)
            return false;

        var fnScope = PushLocalScope(blockBody.Locals, parentScope);
        bool changed = ExpandLocalsList(blockBody.Locals, expander, literalMacroTable, currentDepth, sourceText, fnScope, out var newLocals);

        if (changed)
            blockBody.Locals = newLocals;

        return changed;
    }

    /// <summary>
    /// Expands statement-level, expression-level, and attribute macro invocations across a list of local statements.
    /// </summary>
    private static bool ExpandLocalsList(
        IReadOnlyList<Local> locals,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope,
        out List<Local> newLocals)
    {
        bool changed = false;
        newLocals = [];

        foreach (var local in locals)
        {
            if (local is LocalMacroInvocationDeclaration inv)
            {
                var expanded = expander.ExpandStatement(inv.Invocation, currentDepth, inv.ExpansionOrigin, sourceText, scope);

                if (expanded.Count == 1 && expanded[0] is LocalMacroInvocationDeclaration unexp && ReferenceEquals(unexp.Invocation, inv.Invocation))
                    newLocals.Add(local);
                else
                {
                    newLocals.AddRange(expanded);
                    changed = true;
                }
            }
            else if (local is LocalExpressionStatement exprStmt && exprStmt.Expression is MacroInvocationExpression invExpr)
            {
                var expanded = expander.ExpandStatement(invExpr, currentDepth, exprStmt.ExpansionOrigin, sourceText, scope);

                if (expanded.Count == 1 && expanded[0] is LocalMacroInvocationDeclaration unexp && ReferenceEquals(unexp.Invocation, invExpr))
                    newLocals.Add(local);
                else
                {
                    newLocals.AddRange(expanded);
                    changed = true;
                }
            }
            else if (LosslessAttributeExtractor.TryExtractFromLocal(local, sourceText, out var extracted))
            {
                if (expander.TryExpandAttributeLocal(local, extracted!, sourceText, scope, out var expandedLocals))
                {
                    newLocals.AddRange(expandedLocals);
                    changed = true;
                }
                else
                {
                    newLocals.Add(local);
                }
            }
            else if (local is LocalProcMacroDeclaration localProc)
            {
                if (ExpandFunctionBody(localProc.ProcMacro.Body, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;
                newLocals.Add(local);
            }
            else
            {
                if (ExpandLocal(local, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;

                newLocals.Add(local);
            }
        }

        return changed;
    }

    /// <summary>
    /// Expands macro invocations inside a <see cref="TopLevelBlockDeclaration"/>.
    /// </summary>
    private static bool ExpandTopLevelBlock(
        TopLevelBlockDeclaration block,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope)
    {
        if (ExpandTopLevels(block.Members, expander, literalMacroTable, currentDepth, sourceText, scope, out var newMembers))
        {
            block.Members = newMembers;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Expands expressions and nested declarations within a single non-macro local statement.
    /// </summary>
    private static bool ExpandLocal(
        Local local,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope)
    {
        bool changed = false;

        switch (local)
        {
            case LocalVariableDeclarationStatement varDecl:
                if (varDecl.Declaration.Declarator.Initializer is { } init)
                {
                    var newExpr = ExpandExpression(init.Initializer, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(newExpr, init.Initializer))
                        init.Initializer = newExpr;
                }
                break;

            case LocalConstantDeclaration constDecl:
            {
                var newExpr = ExpandExpression(constDecl.Declaration.Value, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, constDecl.Declaration.Value))
                    constDecl.Declaration.Value = newExpr;
                break;
            }

            case LocalFunctionDeclaration localFn:
                if (ExpandFunctionBody(localFn.Function.Body, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;
                break;

            case LocalTypeDeclaration localType:
                if (ExpandTypeDeclaration(localType.Type, expander, literalMacroTable, currentDepth, sourceText, scope))
                    changed = true;
                break;

            case LocalReturnStatement retStmt when retStmt.Statement.Expression is not null:
            {
                var newExpr = ExpandExpression(retStmt.Statement.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, retStmt.Statement.Expression))
                    retStmt.Statement.Expression = newExpr;
                break;
            }

            case LocalYieldStatement yieldStmt when yieldStmt.Expression is not null:
            {
                var newExpr = ExpandExpression(yieldStmt.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, yieldStmt.Expression))
                    yieldStmt.Expression = newExpr;
                break;
            }

            case LocalThrowStatement throwStmt when throwStmt.Statement.Expression is not null:
            {
                var newExpr = ExpandExpression(throwStmt.Statement.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, throwStmt.Statement.Expression))
                    throwStmt.Statement.Expression = newExpr;
                break;
            }

            case LocalExpressionStatement exprStmt when exprStmt.Expression is not MacroInvocationExpression:
            {
                var newExpr = ExpandExpression(exprStmt.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, exprStmt.Expression))
                    exprStmt.Expression = newExpr;
                break;
            }
        }

        return changed;
    }

    /// <summary>
    /// Expands expressions within a single top-level statement.
    /// </summary>
    private static bool ExpandTopLevelStatement(
        TopLevelStatement stmt,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope)
    {
        bool changed = false;

        switch (stmt)
        {
            case TopLevelExpressionStatement exprStmt:
            {
                var newExpr = ExpandExpression(exprStmt.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, exprStmt.Expression))
                    exprStmt.Expression = newExpr;
                break;
            }
            case TopLevelReturnStatement retStmt when retStmt.Statement.Expression is not null:
            {
                var newExpr = ExpandExpression(retStmt.Statement.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, retStmt.Statement.Expression))
                    retStmt.Statement.Expression = newExpr;
                break;
            }
            case TopLevelThrowStatement throwStmt when throwStmt.Statement.Expression is not null:
            {
                var newExpr = ExpandExpression(throwStmt.Statement.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(newExpr, throwStmt.Statement.Expression))
                    throwStmt.Statement.Expression = newExpr;
                break;
            }
        }

        return changed;
    }

    /// <summary>
    /// Expands each expression in a <see cref="SeparatedSyntaxList{Expression}"/> and returns a new list if any element changed.
    /// </summary>
    private static SeparatedSyntaxList<Expression> ExpandSeparatedExpressions(
        SeparatedSyntaxList<Expression> list,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope,
        ref bool changed,
        out bool listChanged)
    {
        listChanged = false;
        if (list.Count == 0)
            return list;

        var newElements = new List<SyntaxNode>();
        for (int i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var expanded = ExpandExpression(item, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
            if (!ReferenceEquals(expanded, item))
                listChanged = true;

            newElements.Add(expanded);
            if (list.GetSeparator(i) is { } sep)
                newElements.Add(sep);
        }

        return listChanged ? new SeparatedSyntaxList<Expression>(newElements) : list;
    }

    /// <summary>
    /// Recursively expands suffixed literal macros, expression macro invocations, and child subexpressions within <paramref name="expr"/>.
    /// </summary>
    private static Expression ExpandExpression(
        Expression expr,
        MacroExpander expander,
        Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacroTable,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope scope,
        ref bool changed)
    {
        if (expr is LiteralExpression lit && lit.Literal.HasSuffix && lit.Literal.Suffix is { } suffix)
        {
            LiteralMacroKind? kind = lit.Literal.Kind switch
            {
                TokenKind.SuffixedInteger => LiteralMacroKind.Int,
                TokenKind.SuffixedFloat => LiteralMacroKind.Float,
                TokenKind.SuffixedString => LiteralMacroKind.Str,
                TokenKind.SuffixedChar => LiteralMacroKind.Char,
                _ => null
            };

            if (kind is not null && literalMacroTable.TryGetValue((kind.Value, suffix), out var literalMacro))
            {
                TokenKind unsuffixedKind = kind.Value switch
                {
                    LiteralMacroKind.Int => TokenKind.Integer,
                    LiteralMacroKind.Float => TokenKind.Float,
                    LiteralMacroKind.Str => TokenKind.String,
                    LiteralMacroKind.Char => TokenKind.Char,
                    _ => TokenKind.Integer
                };

                var unsuffixedToken = new Token(
                    lit.Literal.Source,
                    lit.Literal.Span,
                    unsuffixedKind,
                    lit.Literal.LeadingTrivia,
                    lit.Literal.TrailingTrivia,
                    MatchingKeywordKind.None,
                    lit.Literal.ValueWithoutSuffix);

                var litSource = lit.Literal.Source ?? lit.GetSource();
                if (litSource is not null)
                {
                    int sufStart = Math.Max(lit.Literal.Span.Start, lit.Literal.Span.End - suffix.Length);
                    var suffixTextSpan = TextSpan.FromBounds(sufStart, lit.Literal.Span.End);
                    expander.Context?.RecordMacroInvocationSite(
                        litSource,
                        new ResolvedTree.MacroInvocationSite(suffixTextSpan, suffix, null, literalMacro, IsLiteralSuffix: true));
                }
                var expanded = expander.ExpandLiteralMacro(lit, unsuffixedToken, literalMacro, sourceText);
                changed = true;
                return expanded;
            }
        }

        if (expr is MacroInvocationExpression inv)
        {
            var expanded = expander.ExpandExpression(inv, currentDepth, inv.ExpansionOrigin, sourceText, scope);
            if (!ReferenceEquals(expanded, inv))
                changed = true;
            return expanded;
        }

        switch (expr)
        {
            case BinaryExpression bin:
            {
                var left = ExpandExpression(bin.LeftExpression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(left, bin.LeftExpression)) bin.LeftExpression = left;

                var right = ExpandExpression(bin.RightExpression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(right, bin.RightExpression)) bin.RightExpression = right;
                return bin;
            }

            case AssignmentExpression assign:
            {
                var rhs = ExpandExpression(assign.RhsExpression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(rhs, assign.RhsExpression)) assign.RhsExpression = rhs;
                return assign;
            }

            case UnaryExpression unary:
            {
                var operand = ExpandExpression(unary.Operand, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(operand, unary.Operand)) unary.Operand = operand;
                return unary;
            }

            case ParenthesizedExpression paren:
            {
                var inner = ExpandExpression(paren.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(inner, paren.Expression)) paren.Expression = inner;
                return paren;
            }

            case NameofExpression nameofExpr:
            {
                var inner = ExpandExpression(nameofExpr.Argument, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(inner, nameofExpr.Argument)) nameofExpr.Argument = inner;
                return nameofExpr;
            }

            case CallExpression call:
            {
                var callee = ExpandExpression(call.Callee, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(callee, call.Callee)) call.Callee = callee;

                var expandedArgs = ExpandSeparatedExpressions(call.Arguments, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool argsChanged);
                if (argsChanged) call.Arguments = expandedArgs;
                return call;
            }

            case MemberAccessExpression access:
            {
                var inner = ExpandExpression(access.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(inner, access.Expression)) access.Expression = inner;
                return access;
            }

            case IndexExpression index:
            {
                var target = ExpandExpression(index.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(target, index.Expression)) index.Expression = target;

                var args = ExpandSeparatedExpressions(index.Arguments, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool argsChanged);
                if (argsChanged) index.Arguments = args;
                return index;
            }

            case AsExpression asExpr:
            {
                var inner = ExpandExpression(asExpr.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(inner, asExpr.Expression)) asExpr.Expression = inner;
                return asExpr;
            }

            case TupleExpression tuple:
            {
                var args = ExpandSeparatedExpressions(tuple.Arguments, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool argsChanged);
                if (argsChanged) tuple.Arguments = args;
                return tuple;
            }

            case CollectionExpression col:
            {
                var items = ExpandSeparatedExpressions(col.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool itemsChanged);
                if (itemsChanged) col.Expressions = items;

                foreach (var mod in col.Modifiers)
                {
                    if (mod is CollectionConstructorModifier ctorMod)
                    {
                        var modArgs = ExpandSeparatedExpressions(ctorMod.Arguments, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool modChanged);
                        if (modChanged) ctorMod.Arguments = modArgs;
                    }
                }
                return col;
            }

            case ArrayCreationExpression arr:
            {
                if (arr.AllocationArguments is { } arrAllocArgs)
                {
                    var allocArgs = ExpandSeparatedExpressions(arrAllocArgs, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool allocChanged);
                    if (allocChanged) arr.AllocationArguments = allocArgs;
                }
                var sizes = ExpandSeparatedExpressions(arr.Sizes, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool sizesChanged);
                if (sizesChanged) arr.Sizes = sizes;
                if (arr.Initializer is not null)
                {
                    var initExprs = ExpandSeparatedExpressions(arr.Initializer.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool initChanged);
                    if (initChanged) arr.Initializer.Expressions = initExprs;
                }
                if (arr.WithClause is not null)
                {
                    var withExprs = ExpandSeparatedExpressions(arr.WithClause.Initializer.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool withChanged);
                    if (withChanged) arr.WithClause.Initializer.Expressions = withExprs;
                }
                return arr;
            }

            case ConstructorCallExpression ctor:
            {
                if (ctor.AllocationArguments is { } ctorAllocArgs)
                {
                    var allocArgs = ExpandSeparatedExpressions(ctorAllocArgs, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool allocChanged);
                    if (allocChanged) ctor.AllocationArguments = allocArgs;
                }
                var args = ExpandSeparatedExpressions(ctor.Arguments, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool argsChanged);
                if (argsChanged) ctor.Arguments = args;
                if (ctor.WithClause is not null)
                {
                    var withExprs = ExpandSeparatedExpressions(ctor.WithClause.Initializer.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool withChanged);
                    if (withChanged) ctor.WithClause.Initializer.Expressions = withExprs;
                }
                return ctor;
            }

            case ObjectInitializerExpression objInit:
            {
                if (objInit.AllocationArguments is { } objInitAllocArgs)
                {
                    var allocArgs = ExpandSeparatedExpressions(objInitAllocArgs, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool allocChanged);
                    if (allocChanged) objInit.AllocationArguments = allocArgs;
                }
                var initExprs = ExpandSeparatedExpressions(objInit.Initializer.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool initChanged);
                if (initChanged) objInit.Initializer.Expressions = initExprs;
                return objInit;
            }

            case VariantCreationExpression variant:
            {
                var target = ExpandExpression(variant.Target, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(target, variant.Target)) variant.Target = target;
                var initExprs = ExpandSeparatedExpressions(variant.Initializer.Expressions, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool initChanged);
                if (initChanged) variant.Initializer.Expressions = initExprs;
                return variant;
            }

            case MultiTermExpression multiTerm:
            {
                var terms = ExpandSeparatedExpressions(multiTerm.Terms, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed, out bool termsChanged);
                if (termsChanged) multiTerm.Terms = terms;
                return multiTerm;
            }

            case IfExpression ifExpr:
            {
                if (ifExpr.Declaration?.Declarator.Initializer is { } ifInit)
                {
                    var newInit = ExpandExpression(ifInit.Initializer, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(newInit, ifInit.Initializer)) ifInit.Initializer = newInit;
                }
                var cond = ExpandExpression(ifExpr.Condition, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(cond, ifExpr.Condition)) ifExpr.Condition = cond;

                var thenExpr = ExpandExpression(ifExpr.ThenExpression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(thenExpr, ifExpr.ThenExpression)) ifExpr.ThenExpression = thenExpr;

                if (ifExpr.ElseExpression is { } elseExpr)
                {
                    var elseBody = ExpandExpression(elseExpr.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(elseBody, elseExpr.Expression)) elseExpr.Expression = elseBody;
                }
                return ifExpr;
            }

            case WhileExpression whileExpr:
            {
                if (whileExpr.Declaration?.Declarator.Initializer is { } wInit)
                {
                    var newInit = ExpandExpression(wInit.Initializer, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(newInit, wInit.Initializer)) wInit.Initializer = newInit;
                }
                var cond = ExpandExpression(whileExpr.Condition, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(cond, whileExpr.Condition)) whileExpr.Condition = cond;

                var body = ExpandExpression(whileExpr.Body, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(body, whileExpr.Body)) whileExpr.Body = body;
                return whileExpr;
            }

            case ForExpression forExpr:
            {
                var col = ExpandExpression(forExpr.Collection, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(col, forExpr.Collection)) forExpr.Collection = col;

                var body = ExpandExpression(forExpr.Body, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(body, forExpr.Body)) forExpr.Body = body;
                return forExpr;
            }

            case MatchExpression matchExpr:
            {
                var target = ExpandExpression(matchExpr.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(target, matchExpr.Expression)) matchExpr.Expression = target;

                foreach (var arm in matchExpr.Arms)
                {
                    var armBody = ExpandExpression(arm.Expression, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                    if (!ReferenceEquals(armBody, arm.Expression)) arm.Expression = armBody;
                }
                return matchExpr;
            }

            case TryExpression tryExpr:
            {
                if (ExpandExpression(tryExpr.TryBlock, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed) is BlockExpression tb &&
                    !ReferenceEquals(tb, tryExpr.TryBlock))
                    tryExpr.TryBlock = tb;

                foreach (var c in tryExpr.CatchClauses)
                {
                    if (ExpandExpression(c.Block, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed) is BlockExpression cb &&
                        !ReferenceEquals(cb, c.Block))
                        c.Block = cb;
                }

                if (tryExpr.FinallyClause is { } fin &&
                    ExpandExpression(fin.Block, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed) is BlockExpression fb &&
                    !ReferenceEquals(fb, fin.Block))
                    fin.Block = fb;
                return tryExpr;
            }

            case LambdaExpression lambda:
            {
                var body = ExpandExpression(lambda.Body, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed);
                if (!ReferenceEquals(body, lambda.Body)) lambda.Body = body;
                return lambda;
            }

            case ConstExpression constExpr:
            {
                if (ExpandExpression(constExpr.Body, expander, literalMacroTable, currentDepth, sourceText, scope, ref changed) is BlockExpression newBody &&
                    !ReferenceEquals(newBody, constExpr.Body))
                {
                    return new ConstExpression(constExpr.ConstKeyword, newBody)
                    {
                        ExpansionOrigin = constExpr.ExpansionOrigin
                    };
                }
                return constExpr;
            }

            case BlockExpression block:
            {
                var blockScope = PushLocalScope(block.Locals, scope);
                bool localsChanged = ExpandLocalsList(block.Locals, expander, literalMacroTable, currentDepth, sourceText, blockScope, out var newLocals);
                if (localsChanged)
                    changed = true;

                Expression? newFinal = block.FinalExpression;
                if (block.FinalExpression is not null)
                    newFinal = ExpandExpression(block.FinalExpression, expander, literalMacroTable, currentDepth, sourceText, blockScope, ref changed);

                if (localsChanged || !ReferenceEquals(newFinal, block.FinalExpression))
                {
                    changed = true;
                    return new BlockExpression(block.Attributes, block.Modifiers, block.OpenBrace, newLocals, newFinal, block.CloseBrace)
                    {
                        ExpansionOrigin = block.ExpansionOrigin
                    };
                }
                return block;
            }

            default:
                return expr;
        }
    }
}
