using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

internal enum MacroAccessibility : byte
{
    Private,
    Internal,
    Public
}

internal interface IScopedMacroEntry
{
    string NamespacePath { get; }
    MacroAccessibility Accessibility { get; }
    SourceText Source { get; }
    bool IsExternalProject { get; }
    int ProjectId { get; }
    bool IsGlobalVisible { get; }
    string? ProjectName { get; }
}

internal sealed record MacroEntry(
    MacroDeclaration Declaration,
    string NamespacePath,
    MacroAccessibility Accessibility,
    SourceText Source,
    bool IsExternalProject,
    int ProjectId,
    bool IsGlobalVisible,
    string? ProjectName) : IScopedMacroEntry;

internal sealed record ProcMacroEntry(
    ProcMacroDeclaration Declaration,
    string NamespacePath,
    MacroAccessibility Accessibility,
    SourceText Source,
    bool IsExternalProject,
    int ProjectId,
    bool IsGlobalVisible,
    string? ProjectName) : IScopedMacroEntry;

internal readonly record struct MacroUsingImport(string NamespacePath, int? TargetProjectId);

internal sealed class MacroLookupScope
{
    public string NamespacePath { get; }
    public IReadOnlyList<MacroUsingImport> UsingNamespaces { get; }
    public IReadOnlyList<(int ProjectId, string AliasName)> ExternUsings { get; }
    public IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>> LocalScopes { get; }
    public IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>> LocalProcScopes { get; }
    public IReadOnlyDictionary<string, ModuleSymbol>? ExternAliasesByName { get; }
    public SourceText Source { get; }

    /// <summary>
    /// Initializes a macro lookup scope with enclosing namespace, imports, and local macro scopes.
    /// </summary>
    /// <param name="namespacePath">The enclosing dot-separated namespace path.</param>
    /// <param name="usingNamespaces">Active <c>using</c> namespace imports.</param>
    /// <param name="externUsings">Active <c>extern alias</c> project ids and aliases.</param>
    /// <param name="localScopes">Stack of local declarative macro scopes, innermost last.</param>
    /// <param name="source">The source text where the lookup originates.</param>
    /// <param name="localProcScopes">Optional stack of local procedural macro scopes, innermost last.</param>
    /// <param name="externAliasesByName">Optional compilation-wide extern alias bindings.</param>
    public MacroLookupScope(
        string namespacePath,
        IReadOnlyList<MacroUsingImport> usingNamespaces,
        IReadOnlyList<(int ProjectId, string AliasName)> externUsings,
        IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>> localScopes,
        SourceText source,
        IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>>? localProcScopes = null,
        IReadOnlyDictionary<string, ModuleSymbol>? externAliasesByName = null)
    {
        NamespacePath = namespacePath;
        UsingNamespaces = usingNamespaces;
        ExternUsings = externUsings;
        LocalScopes = localScopes;
        LocalProcScopes = localProcScopes ?? [];
        ExternAliasesByName = externAliasesByName;
        Source = source;
    }

    /// <summary>Creates an empty lookup scope with no namespace, imports, or local scopes.</summary>
    public static MacroLookupScope Empty(SourceText source) =>
        new("", [], [], [], source, [], null);
}

internal enum MacroLookupStatus : byte
{
    Found,
    NotFound,
    Inaccessible
}

/// <summary>
/// Namespace-, visibility-, and import-aware lookup index for declarative, procedural,
/// and intrinsic macros across current syntax trees and referenced projects.
/// </summary>
internal sealed class MacroScopeIndex
{
    private readonly Dictionary<string, List<MacroEntry>> byName = new(StringComparer.Ordinal);
    private readonly Dictionary<(ProcMacroKind Kind, string Name), List<ProcMacroEntry>> procByKey = [];
    private readonly Dictionary<(LiteralMacroKind Kind, string Suffix), LiteralMacroDeclaration> literalMacros = [];

    /// <summary>
    /// Indexes all top-level declarative, procedural, and literal macro declarations in <paramref name="unit"/>.
    /// </summary>
    /// <param name="unit">The compilation unit to traverse.</param>
    /// <param name="source">The source text defining the compilation unit.</param>
    /// <param name="isExternalProject">Whether the compilation unit belongs to a referenced external project.</param>
    /// <param name="projectId">Owning project identifier.</param>
    /// <param name="isGlobalVisible">Whether the project is exposed in global/unqualified lookup.</param>
    /// <param name="projectName">The external project name, if <paramref name="isExternalProject"/> is true.</param>
    public void AddCompilationUnit(CompilationUnit unit, SourceText source, bool isExternalProject, int projectId, bool isGlobalVisible, string? projectName)
    {
        IndexTopLevels(unit.Members, "", source, isExternalProject, projectId, isGlobalVisible, projectName);
    }

    /// <summary>
    /// Recursively traverses top-level members and namespace declarations to register macros under their enclosing namespace.
    /// </summary>
    private void IndexTopLevels(
        IReadOnlyList<TopLevel> members,
        string currentNs,
        SourceText source,
        bool isExternalProject,
        int projectId,
        bool isGlobalVisible,
        string? projectName)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case TopLevelMacroDeclaration macroDecl:
                    Register(macroDecl.Macro, currentNs, source, isExternalProject, projectId, isGlobalVisible, projectName, isTopLevel: true);
                    break;
                case TopLevelProcMacroDeclaration procDecl:
                    RegisterProcMacro(procDecl.ProcMacro, currentNs, source, isExternalProject, projectId, isGlobalVisible, projectName, isTopLevel: true);
                    break;
                case TopLevelLiteralMacroDeclaration litDecl:
                    if (!isExternalProject || isGlobalVisible)
                        literalMacros[(litDecl.LiteralMacro.LiteralKind, litDecl.LiteralMacro.Suffix.Value)] = litDecl.LiteralMacro;
                    break;
                case TopLevelBlockDeclaration block:
                    IndexTopLevels(block.Members, currentNs, source, isExternalProject, projectId, isGlobalVisible, projectName);
                    break;
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nsBody:
                {
                    string nextNs = CombineNamespace(currentNs, ns.Name.ToString() ?? "");
                    IndexTopLevels(nsBody.Members, nextNs, source, isExternalProject, projectId, isGlobalVisible, projectName);
                    break;
                }
                case NamespaceDeclaration nsEmpty when nsEmpty.Body is NamespaceEmptyBody:
                    currentNs = CombineNamespace(currentNs, nsEmpty.Name.ToString() ?? "");
                    break;
            }
        }
    }

    /// <summary>
    /// Registers a declarative macro declaration under its resolved accessibility and namespace path.
    /// </summary>
    public void Register(
        MacroDeclaration declaration,
        string namespacePath,
        SourceText source,
        bool isExternalProject,
        int projectId,
        bool isGlobalVisible,
        string? projectName,
        bool isTopLevel)
    {
        var acc = ResolveMacroAccessibility(declaration.Modifiers, isTopLevel);
        var entry = new MacroEntry(declaration, namespacePath, acc, source, isExternalProject, projectId, isGlobalVisible, projectName);
        if (!byName.TryGetValue(declaration.Name.Value, out var list))
        {
            list = [];
            byName[declaration.Name.Value] = list;
        }
        list.Add(entry);
    }

    /// <summary>
    /// Registers a procedural macro declaration keyed by its kind and name under its resolved accessibility.
    /// </summary>
    public void RegisterProcMacro(
        ProcMacroDeclaration declaration,
        string namespacePath,
        SourceText source,
        bool isExternalProject,
        int projectId,
        bool isGlobalVisible,
        string? projectName,
        bool isTopLevel)
    {
        var acc = ResolveMacroAccessibility(declaration.Modifiers, isTopLevel);
        var entry = new ProcMacroEntry(declaration, namespacePath, acc, source, isExternalProject, projectId, isGlobalVisible, projectName);
        var key = (declaration.MacroKind, declaration.Name.Value);
        if (!procByKey.TryGetValue(key, out var list))
        {
            list = [];
            procByKey[key] = list;
        }
        list.Add(entry);
    }

    /// <summary>
    /// Looks up a declarative macro by name using local scopes, enclosing namespaces, imports, and external projects.
    /// </summary>
    /// <param name="name">The invoked macro name syntax.</param>
    /// <param name="lookupScope">The call-site lookup scope, or <see langword="null"/> for an unconstrained name match.</param>
    /// <returns>The lookup status, matched <see cref="MacroEntry"/> when found, and owning external project name if applicable.</returns>
    public (MacroLookupStatus Status, MacroEntry? Entry, string? ProjectName) Lookup(
        NamedSyntax name,
        MacroLookupScope? lookupScope)
    {
        string targetName = GetLastSegmentName(name);
        if (lookupScope is null)
        {
            if (byName.TryGetValue(targetName, out var list) && list.Count > 0)
                return (MacroLookupStatus.Found, list[0], null);
            return (MacroLookupStatus.NotFound, null, null);
        }

        if (name is SimpleName)
        {
            for (int i = lookupScope.LocalScopes.Count - 1; i >= 0; i--)
            {
                if (lookupScope.LocalScopes[i].TryGetValue(targetName, out var localDecl))
                {
                    return (
                        MacroLookupStatus.Found,
                        new MacroEntry(localDecl, lookupScope.NamespacePath, MacroAccessibility.Private, localDecl.Name.Source ?? lookupScope.Source, false, 0, true, null),
                        null);
                }
            }
        }

        if (!byName.TryGetValue(targetName, out var candidates) || candidates.Count == 0)
            return (MacroLookupStatus.NotFound, null, null);

        return LookupInCandidates(candidates, name, lookupScope);
    }

    /// <summary>
    /// Looks up a procedural macro of the given <paramref name="kind"/> using local scopes, enclosing namespaces, imports, and external projects.
    /// </summary>
    /// <param name="name">The invoked macro name syntax.</param>
    /// <param name="kind">The procedural macro kind to match.</param>
    /// <param name="lookupScope">The call-site lookup scope, or <see langword="null"/> for an unconstrained name match.</param>
    /// <returns>The lookup status, matched <see cref="ProcMacroEntry"/> when found, and owning external project name if applicable.</returns>
    public (MacroLookupStatus Status, ProcMacroEntry? Entry, string? ProjectName) LookupProcMacro(
        NamedSyntax name,
        ProcMacroKind kind,
        MacroLookupScope? lookupScope)
    {
        string targetName = GetLastSegmentName(name);
        if (lookupScope is null)
        {
            if (procByKey.TryGetValue((kind, targetName), out var list) && list.Count > 0)
                return (MacroLookupStatus.Found, list[0], null);
            return (MacroLookupStatus.NotFound, null, null);
        }

        if (name is SimpleName)
        {
            for (int i = lookupScope.LocalProcScopes.Count - 1; i >= 0; i--)
            {
                if (lookupScope.LocalProcScopes[i].TryGetValue((kind, targetName), out var localDecl))
                {
                    return (
                        MacroLookupStatus.Found,
                        new ProcMacroEntry(localDecl, lookupScope.NamespacePath, MacroAccessibility.Private, localDecl.Name.Source ?? lookupScope.Source, false, 0, true, null),
                        null);
                }
            }
        }

        if (!procByKey.TryGetValue((kind, targetName), out var candidates) || candidates.Count == 0)
            return (MacroLookupStatus.NotFound, null, null);

        return LookupInCandidates(candidates, name, lookupScope);
    }

    /// <summary>
    /// Matches candidate macro entries against a scope-qualified, dot-qualified, or unqualified name while enforcing visibility.
    /// </summary>
    private static (MacroLookupStatus Status, TEntry? Entry, string? ProjectName) LookupInCandidates<TEntry>(
        List<TEntry> candidates,
        NamedSyntax name,
        MacroLookupScope lookupScope) where TEntry : class, IScopedMacroEntry
    {
        // Scope-qualified invocation: Alias::Ns.macro or global::Ns.macro
        if (name is ScopeQualifiedName sqn)
        {
            string qualifier = sqn.Qualifier.Value;
            string memberNs = GetQualifierNamespacePath(sqn.MemberName);
            bool sawInaccessible = false;
            string? deniedProject = null;

            if (sqn.Qualifier.MatchingKind is MatchingKeywordKind.Global)
            {
                foreach (var c in candidates)
                {
                    if ((c.IsExternalProject && !c.IsGlobalVisible) || !string.Equals(c.NamespacePath, memberNs, StringComparison.Ordinal))
                        continue;
                    if (IsAccessible(c, lookupScope))
                        return (MacroLookupStatus.Found, c, c.IsExternalProject ? c.ProjectName : null);
                    sawInaccessible = true;
                    deniedProject ??= c.ProjectName;
                }
                return sawInaccessible ? (MacroLookupStatus.Inaccessible, null, deniedProject) : (MacroLookupStatus.NotFound, null, null);
            }

            int? targetProjectId = null;
            for (int i = lookupScope.ExternUsings.Count - 1; i >= 0; i--)
            {
                var (projId, aliasName) = lookupScope.ExternUsings[i];
                if (string.Equals(aliasName, qualifier, StringComparison.Ordinal))
                {
                    targetProjectId = projId;
                    break;
                }
            }
            if (targetProjectId is null)
                return (MacroLookupStatus.NotFound, null, null);

            foreach (var c in candidates)
            {
                if (!c.IsExternalProject || c.ProjectId != targetProjectId.Value)
                    continue;
                if (!string.Equals(c.NamespacePath, memberNs, StringComparison.Ordinal))
                    continue;
                if (c.Accessibility == MacroAccessibility.Public)
                    return (MacroLookupStatus.Found, c, c.ProjectName);
                sawInaccessible = true;
                deniedProject = c.ProjectName;
            }
            return sawInaccessible ? (MacroLookupStatus.Inaccessible, null, deniedProject) : (MacroLookupStatus.NotFound, null, null);
        }

        // Dot-qualified invocation: Ns.Sub.macro (checked relative to current namespace then root)
        if (name is QualifiedName qn)
        {
            string relPath = GetQualifierNamespacePath(qn);
            string absCandidate = CombineNamespace(lookupScope.NamespacePath, relPath);
            bool sawInaccessible = false;
            string? deniedProject = null;

            foreach (string nsToCheck in new[] { absCandidate, relPath })
            {
                foreach (var c in candidates)
                {
                    if ((c.IsExternalProject && !c.IsGlobalVisible) || !string.Equals(c.NamespacePath, nsToCheck, StringComparison.Ordinal))
                        continue;
                    if (IsAccessible(c, lookupScope))
                        return (MacroLookupStatus.Found, c, c.ProjectName);
                    sawInaccessible = true;
                    deniedProject ??= c.ProjectName;
                }
            }

            return sawInaccessible ? (MacroLookupStatus.Inaccessible, null, deniedProject) : (MacroLookupStatus.NotFound, null, null);
        }

        // Unqualified SimpleName:
        // a) Walk current namespace outward (A.B -> A -> "") in current compilation
        bool sawInacc = false;
        string? inacProj = null;
        string nsProbe = lookupScope.NamespacePath;
        while (true)
        {
            foreach (var c in candidates)
            {
                if (!c.IsExternalProject && string.Equals(c.NamespacePath, nsProbe, StringComparison.Ordinal))
                {
                    if (IsAccessible(c, lookupScope))
                        return (MacroLookupStatus.Found, c, null);
                    sawInacc = true;
                }
            }

            if (nsProbe.Length == 0)
                break;

            int lastDot = nsProbe.LastIndexOf('.');
            nsProbe = lastDot >= 0 ? nsProbe[..lastDot] : "";
        }

        // b) Active `using Ns;` and `using Alias::Ns;` namespaces
        foreach (var imp in lookupScope.UsingNamespaces)
        {
            foreach (var c in candidates)
            {
                if (!string.Equals(c.NamespacePath, imp.NamespacePath, StringComparison.Ordinal))
                    continue;
                if (imp.TargetProjectId is { } targetId)
                {
                    if (!c.IsExternalProject || c.ProjectId != targetId)
                        continue;
                }
                else if (c.IsExternalProject && !c.IsGlobalVisible)
                {
                    continue;
                }

                if (IsAccessible(c, lookupScope))
                    return (MacroLookupStatus.Found, c, c.ProjectName);
                sawInacc = true;
                inacProj ??= c.ProjectName;
            }
        }

        // c) Global namespace of global-visible referenced projects
        foreach (var c in candidates)
        {
            if (c.IsExternalProject && c.IsGlobalVisible && c.NamespacePath.Length == 0)
            {
                if (c.Accessibility == MacroAccessibility.Public)
                    return (MacroLookupStatus.Found, c, c.ProjectName);
                sawInacc = true;
                inacProj ??= c.ProjectName;
            }
        }

        return sawInacc ? (MacroLookupStatus.Inaccessible, null, inacProj) : (MacroLookupStatus.NotFound, null, null);
    }

    /// <summary>
    /// Determines whether <paramref name="entry"/> is visible from <paramref name="scope"/> based on accessibility, project boundary, and source file.
    /// </summary>
    private static bool IsAccessible(IScopedMacroEntry entry, MacroLookupScope scope)
    {
        if (entry.Accessibility == MacroAccessibility.Public)
            return true;
        if (entry.IsExternalProject)
            return false;
        if (entry.Accessibility == MacroAccessibility.Internal)
            return true;

        return ReferenceEquals(entry.Source, scope.Source);
    }

    /// <summary>Combines a parent namespace path and child namespace segment with a dot separator.</summary>
    public static string CombineNamespace(string parent, string child)
    {
        if (string.IsNullOrEmpty(parent))
            return child;
        if (string.IsNullOrEmpty(child))
            return parent;
        return $"{parent}.{child}";
    }

    /// <summary>
    /// Resolves macro accessibility from modifier tokens, defaulting to internal at top level and private in nested scopes.
    /// </summary>
    public static MacroAccessibility ResolveMacroAccessibility(IReadOnlyList<Token> modifiers, bool isTopLevel)
    {
        foreach (var mod in modifiers)
        {
            if (mod.MatchingKind == MatchingKeywordKind.Public) return MacroAccessibility.Public;
            if (mod.MatchingKind == MatchingKeywordKind.Internal) return MacroAccessibility.Internal;
            if (mod.MatchingKind == MatchingKeywordKind.Private) return MacroAccessibility.Private;
        }
        return isTopLevel ? MacroAccessibility.Internal : MacroAccessibility.Private;
    }

    /// <summary>Extracts the terminal identifier text from a simple, generic, qualified, or scope-qualified name.</summary>
    public static string GetLastSegmentName(NamedSyntax name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        ScopeQualifiedName sq => GetLastSegmentName(sq.MemberName),
        QualifiedName q when q.Parts.Count > 0 => GetLastSegmentName(q.Parts[^1]),
        _ => name.ToString() ?? string.Empty
    };

    /// <summary>Extracts the dot-separated qualifier namespace prefix from a qualified name, or an empty string if unqualified.</summary>
    private static string GetQualifierNamespacePath(NamedSyntax name)
    {
        if (name is QualifiedName q && q.Parts.Count > 1)
        {
            return string.Join('.', q.Parts.Take(q.Parts.Count - 1).Select(p => p.ToString()));
        }
        return string.Empty;
    }
}
