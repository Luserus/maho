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
    string? ProjectName { get; }
}

internal sealed record MacroEntry(
    MacroDeclaration Declaration,
    string NamespacePath,
    MacroAccessibility Accessibility,
    SourceText Source,
    bool IsExternalProject,
    string? ProjectName) : IScopedMacroEntry;

internal sealed record ProcMacroEntry(
    ProcMacroDeclaration Declaration,
    string NamespacePath,
    MacroAccessibility Accessibility,
    SourceText Source,
    bool IsExternalProject,
    string? ProjectName) : IScopedMacroEntry;

internal sealed class MacroLookupScope
{
    public string NamespacePath { get; }
    public IReadOnlyList<string> UsingNamespaces { get; }
    public IReadOnlyList<(string ProjectName, string AliasName)> ExternUsings { get; }
    public IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>> LocalScopes { get; }
    public IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>> LocalProcScopes { get; }
    public SourceText Source { get; }

    public MacroLookupScope(
        string namespacePath,
        IReadOnlyList<string> usingNamespaces,
        IReadOnlyList<(string ProjectName, string AliasName)> externUsings,
        IReadOnlyList<IReadOnlyDictionary<string, MacroDeclaration>> localScopes,
        SourceText source,
        IReadOnlyList<IReadOnlyDictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>>? localProcScopes = null)
    {
        NamespacePath = namespacePath;
        UsingNamespaces = usingNamespaces;
        ExternUsings = externUsings;
        LocalScopes = localScopes;
        LocalProcScopes = localProcScopes ?? [];
        Source = source;
    }

    public static MacroLookupScope Empty(SourceText source) =>
        new("", [], [], [], source, []);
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

    public void AddCompilationUnit(CompilationUnit unit, SourceText source, bool isExternalProject, string? projectName)
    {
        IndexTopLevels(unit.Members, "", source, isExternalProject, projectName);
    }

    private void IndexTopLevels(
        IReadOnlyList<TopLevel> members,
        string currentNs,
        SourceText source,
        bool isExternalProject,
        string? projectName)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case TopLevelMacroDeclaration macroDecl:
                    Register(macroDecl.Macro, currentNs, source, isExternalProject, projectName, isTopLevel: true);
                    break;
                case TopLevelProcMacroDeclaration procDecl:
                    RegisterProcMacro(procDecl.ProcMacro, currentNs, source, isExternalProject, projectName, isTopLevel: true);
                    break;
                case TopLevelLiteralMacroDeclaration litDecl:
                    literalMacros[(litDecl.LiteralMacro.LiteralKind, litDecl.LiteralMacro.Suffix.Value)] = litDecl.LiteralMacro;
                    break;
                case TopLevelBlockDeclaration block:
                    IndexTopLevels(block.Members, currentNs, source, isExternalProject, projectName);
                    break;
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nsBody:
                {
                    string nextNs = CombineNamespace(currentNs, ns.Name.ToString() ?? "");
                    IndexTopLevels(nsBody.Members, nextNs, source, isExternalProject, projectName);
                    break;
                }
                case NamespaceDeclaration nsEmpty when nsEmpty.Body is NamespaceEmptyBody:
                    currentNs = CombineNamespace(currentNs, nsEmpty.Name.ToString() ?? "");
                    break;
            }
        }
    }

    public void Register(
        MacroDeclaration declaration,
        string namespacePath,
        SourceText source,
        bool isExternalProject,
        string? projectName,
        bool isTopLevel)
    {
        var acc = ResolveMacroAccessibility(declaration.Modifiers, isTopLevel);
        var entry = new MacroEntry(declaration, namespacePath, acc, source, isExternalProject, projectName);
        if (!byName.TryGetValue(declaration.Name.Value, out var list))
        {
            list = [];
            byName[declaration.Name.Value] = list;
        }
        list.Add(entry);
    }

    public void RegisterProcMacro(
        ProcMacroDeclaration declaration,
        string namespacePath,
        SourceText source,
        bool isExternalProject,
        string? projectName,
        bool isTopLevel)
    {
        var acc = ResolveMacroAccessibility(declaration.Modifiers, isTopLevel);
        var entry = new ProcMacroEntry(declaration, namespacePath, acc, source, isExternalProject, projectName);
        var key = (declaration.MacroKind, declaration.Name.Value);
        if (!procByKey.TryGetValue(key, out var list))
        {
            list = [];
            procByKey[key] = list;
        }
        list.Add(entry);
    }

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
                        new MacroEntry(localDecl, lookupScope.NamespacePath, MacroAccessibility.Private, localDecl.Name.Source ?? lookupScope.Source, false, null),
                        null);
                }
            }
        }

        if (!byName.TryGetValue(targetName, out var candidates) || candidates.Count == 0)
            return (MacroLookupStatus.NotFound, null, null);

        return LookupInCandidates(candidates, name, lookupScope);
    }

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
                        new ProcMacroEntry(localDecl, lookupScope.NamespacePath, MacroAccessibility.Private, localDecl.Name.Source ?? lookupScope.Source, false, null),
                        null);
                }
            }
        }

        if (!procByKey.TryGetValue((kind, targetName), out var candidates) || candidates.Count == 0)
            return (MacroLookupStatus.NotFound, null, null);

        return LookupInCandidates(candidates, name, lookupScope);
    }

    private static (MacroLookupStatus Status, TEntry? Entry, string? ProjectName) LookupInCandidates<TEntry>(
        List<TEntry> candidates,
        NamedSyntax name,
        MacroLookupScope lookupScope) where TEntry : class, IScopedMacroEntry
    {
        // Scope-qualified invocation: Mod::Ns.macro or global::Ns.macro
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
                    if (c.IsExternalProject || !string.Equals(c.NamespacePath, memberNs, StringComparison.Ordinal))
                        continue;
                    if (IsAccessible(c, lookupScope))
                        return (MacroLookupStatus.Found, c, null);
                    sawInaccessible = true;
                }
                return sawInaccessible ? (MacroLookupStatus.Inaccessible, null, null) : (MacroLookupStatus.NotFound, null, null);
            }

            string? resolvedProject = null;
            foreach (var (projName, aliasName) in lookupScope.ExternUsings)
            {
                if (string.Equals(aliasName, qualifier, StringComparison.Ordinal) ||
                    string.Equals(projName, qualifier, StringComparison.Ordinal))
                {
                    resolvedProject = projName;
                    break;
                }
            }
            resolvedProject ??= qualifier;

            foreach (var c in candidates)
            {
                if (!c.IsExternalProject)
                    continue;
                if (!string.Equals(c.ProjectName, resolvedProject, StringComparison.Ordinal))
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
                    if (!string.Equals(c.NamespacePath, nsToCheck, StringComparison.Ordinal))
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

        // b) Active `using Ns;` namespaces
        foreach (string importedNs in lookupScope.UsingNamespaces)
        {
            foreach (var c in candidates)
            {
                if (!string.Equals(c.NamespacePath, importedNs, StringComparison.Ordinal))
                    continue;
                if (IsAccessible(c, lookupScope))
                    return (MacroLookupStatus.Found, c, c.ProjectName);
                sawInacc = true;
                inacProj ??= c.ProjectName;
            }
        }

        // c) Global namespace of referenced projects (`extern using` imported)
        foreach (var c in candidates)
        {
            if (c.IsExternalProject && c.NamespacePath.Length == 0)
            {
                if (c.Accessibility == MacroAccessibility.Public)
                    return (MacroLookupStatus.Found, c, c.ProjectName);
                sawInacc = true;
                inacProj ??= c.ProjectName;
            }
        }

        return sawInacc ? (MacroLookupStatus.Inaccessible, null, inacProj) : (MacroLookupStatus.NotFound, null, null);
    }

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

    public static string CombineNamespace(string parent, string child)
    {
        if (string.IsNullOrEmpty(parent))
            return child;
        if (string.IsNullOrEmpty(child))
            return parent;
        return $"{parent}.{child}";
    }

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

    public static string GetLastSegmentName(NamedSyntax name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        ScopeQualifiedName sq => GetLastSegmentName(sq.MemberName),
        QualifiedName q when q.Parts.Count > 0 => GetLastSegmentName(q.Parts[^1]),
        _ => name.ToString() ?? string.Empty
    };

    private static string GetQualifierNamespacePath(NamedSyntax name)
    {
        if (name is QualifiedName q && q.Parts.Count > 1)
        {
            return string.Join('.', q.Parts.Take(q.Parts.Count - 1).Select(p => p.ToString()));
        }
        return string.Empty;
    }
}
