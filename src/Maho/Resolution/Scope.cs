using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class Scope
{
    public Scope? Parent { get; }
    public Dictionary<SymbolHandle, Symbol> Symbols { get; }
    public Dictionary<SymbolPart, List<SymbolEntry>> SymbolsByName { get; }
    private Dictionary<SymbolPart, List<SymbolEntry>>? callablesByName;
    private bool hasFallbackGeneric;

    /// <summary>Indexes <paramref name="entry"/> in <see cref="SymbolsByName"/> and maintains fast-path lookup metadata.</summary>
    internal void RegisterSymbolByName(SymbolPart key, SymbolEntry entry)
    {
        ref var symbols = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(SymbolsByName, key, out _);
        symbols ??= [];
        symbols.Add(entry);

        if (!hasFallbackGeneric && HasFallbackGenericParams(entry.Symbol))
            hasFallbackGeneric = true;

        if (entry.Symbol is FunctionSymbol)
        {
            callablesByName ??= new(SymbolPart.NameOnlyComparer.Instance);
            ref var cList = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(callablesByName, key, out _);
            cList ??= [];
            cList.Add(entry);
        }
    }

    internal static bool HasFallbackGenericParams(Symbol symbol)
    {
        if (GetGenericParameterSyntaxList(symbol) is not { Count: > 0 } gp)
            return false;
        if (gp[^1].IsVariadic)
            return true;
        for (int i = 0; i < gp.Count; i++)
        {
            if (gp[i].DefaultType is not null)
                return true;
        }
        return false;
    }

    public Dictionary<SymbolHandle, Scope> ChildScopes { get; }

    /// <summary> Scopes imported from referenced projects or external modules. </summary>
    public List<Scope> ImportedScopes { get; } = [];

    /// <summary> Namespaces imported into this scope via using directives. </summary>
    public List<NamespaceTrieNode> UsingNamespaces { get; } = [];

    /// <summary> Selective extension imports (<c>using extension Ns for Type;</c>) active in this scope. </summary>
    public List<(NamespaceTrieNode Namespace, Maho.Syntax.TypeSyntax? TargetTypeSyntax)> ExtensionImports { get; } = [];

    /// <summary> Returns the dotted full name of the innermost enclosing namespace, or <c>null</c> at global root. </summary>
    internal string? GetNamespacePath()
    {
        for (Scope? curr = this; curr is not null; curr = curr.Parent)
        {
            if (curr.EnclosingNamespaces.Count > 0)
            {
                var node = curr.EnclosingNamespaces[0];
                var parts = new List<string>();
                for (NamespaceTrieNode? n = node; n is not null && n.Parent is not null; n = n.Parent)
                    parts.Add(n.Name.Text);
                parts.Reverse();
                return parts.Count > 0 ? string.Join(".", parts) : null;
            }
        }
        return null;
    }

    /// <summary>
    /// Enclosing declared namespaces for this scope ordered innermost-to-outermost (e.g. <c>[A.B.C, A.B, A]</c>).
    /// Searched hierarchically so inner namespaces shadow outer ones, matching C# namespace lookup rules.
    /// </summary>
    public List<NamespaceTrieNode> EnclosingNamespaces { get; } = [];

    /// <summary> Records <paramref name="ns"/> and all of its non-root ancestor namespaces in innermost-to-outermost order. </summary>
    internal void AddEnclosingNamespaceChain(NamespaceTrieNode ns)
    {
        for (NamespaceTrieNode? curr = ns; curr is not null && curr.Parent is not null; curr = curr.Parent)
        {
            if (!EnclosingNamespaces.Contains(curr))
                EnclosingNamespaces.Add(curr);
        }
    }

    private void RecordUsingHit(NamespaceTrieNode ns)
    {
        var ctx = OwnerContext ?? Parent?.GetOwnerContext();
        ctx?.MarkUsingNamespaceUsed(this, ns);
    }

    /// <summary> External module aliases brought into this lexical scope via <c>extern using &lt;Alias&gt;;</c>. </summary>
    public Dictionary<string, ModuleSymbol> ExternModuleAliases { get; } = new(System.StringComparer.Ordinal);

    /// <summary> Walks the lexical scope chain to look up an external module alias declared via <c>extern using</c>. </summary>
    public bool TryLookupExternAlias(string alias, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ModuleSymbol? module)
    {
        for (var current = this; current != null; current = current.Parent)
        {
            if (current.ExternModuleAliases.TryGetValue(alias, out module))
                return true;
        }
        module = null;
        return false;
    }

    private NamespaceTrieNode? globalNamespace;

    /// <summary> Root namespace trie node for namespace navigation. </summary>
    public NamespaceTrieNode? GlobalNamespace
    {
        get => globalNamespace ?? Parent?.GlobalNamespace;
        set => globalNamespace = value;
    }

    public static Scope GlobalScope { get; } = new Scope(null);

    /// <summary>
    /// Removes discovered local variables and labels from this callable scope (while keeping parameters and
    /// generic parameters intact) so a body can be incrementally re-discovered.
    /// </summary>
    internal void ClearBodyLocals()
    {
        List<SymbolHandle>? toRemove = null;
        foreach (var (handle, sym) in Symbols)
        {
            if (sym.Kind is SymbolKind.Variable or SymbolKind.Label)
            {
                toRemove ??= [];
                toRemove.Add(handle);
            }
        }
        if (toRemove is null)
            return;

        foreach (var handle in toRemove)
        {
            var sym = Symbols[handle];
            Symbols.Remove(handle);
            if (SymbolsByName.TryGetValue(sym.Name, out var list))
            {
                list.Remove(new SymbolEntry(handle, sym));
                if (list.Count == 0)
                    SymbolsByName.Remove(sym.Name);
            }
        }
    }

    /// <summary> Owning declaration symbol handle bound to this scope, if any. </summary>
    internal SymbolHandle? OwnerSymbol { get; set; }

    /// <summary> Indicates whether this scope is a sink scope for throwaway symbols. </summary>
    public bool IsSink { get; set; }

    /// <summary> Owning resolution context providing mark-set hygiene and definition-site scope lookup. </summary>
    internal ResolutionContext? OwnerContext { get; set; }

    /// <summary> Retrieves the <see cref="SyntaxContextTable"/> from the nearest owning <see cref="ResolutionContext"/>. </summary>
    internal SyntaxContextTable? GetSyntaxContexts() =>
        OwnerContext?.SyntaxContexts ?? Parent?.GetSyntaxContexts();

    /// <summary> Retrieves the nearest owning <see cref="ResolutionContext"/> along the parent scope chain. </summary>
    internal ResolutionContext? GetOwnerContext() =>
        OwnerContext ?? Parent?.GetOwnerContext();

    /// <summary>
    /// Initializes a new lexical <see cref="Scope"/>, inheriting sink status from its parent scope if present.
    /// </summary>
    /// <param name="parent">The enclosing parent scope, or <see langword="null"/> for a root scope.</param>
    public Scope(Scope? parent)
    {
        Parent = parent;
        OwnerContext = parent?.OwnerContext;
        IsSink = parent?.IsSink ?? false;
        Symbols = [];
        SymbolsByName = [];
        ChildScopes = [];
    }

    /// <summary>
    /// Searches this scope, its enclosing parent scopes, and imported module scopes for the child scope associated with <paramref name="handle"/>.
    /// </summary>
    /// <param name="handle">The symbol handle whose child scope is requested.</param>
    /// <returns>The matching child <see cref="Scope"/>, or <see langword="null"/> if none is found.</returns>
    public Scope? GetChildScope(SymbolHandle handle)
    {
        for (var current = this; current != null; current = current.Parent)
        {
            if (current.ChildScopes.TryGetValue(handle, out var scope))
                return scope;

            for (int i = 0; i < current.ImportedScopes.Count; i++)
            {
                var imported = current.ImportedScopes[i].GetChildScope(handle);

                if (imported is not null)
                    return imported;
            }
        }

        return null;
    }

    /// <summary> Looks up symbols declared directly in this scope matching <paramref name="name"/> and its macro hygiene context. </summary>
    public IReadOnlyList<SymbolEntry> GetLocalSymbols(SymbolPart name) =>
        GetLocalSymbols(name, name.SyntaxContext, sameMacroOnly: false, excludeCallSiteLocals: false);

    /// <summary>
    /// Looks up symbols declared directly in this scope matching <paramref name="name"/>, including generic types with variadic, defaulted, or <c>This</c>-only parameters, filtered by macro hygiene.
    /// </summary>
    /// <param name="name">The symbol part containing text and arity.</param>
    /// <param name="referenceContext">The syntax context at the reference site.</param>
    /// <param name="sameMacroOnly">If <see langword="true"/>, only matches binders from the same macro expansion.</param>
    /// <param name="excludeCallSiteLocals">If <see langword="true"/>, excludes locals, parameters, labels, and local constants.</param>
    /// <returns>A list of matching local symbol entries.</returns>
    private IReadOnlyList<SymbolEntry> GetLocalSymbols(
        SymbolPart name,
        SyntaxContextId referenceContext,
        bool sameMacroOnly,
        bool excludeCallSiteLocals)
    {
        var syntaxContexts = GetSyntaxContexts();
        var keyPart = name.WithoutSyntaxContext();

        if (SymbolsByName.TryGetValue(keyPart, out var symbols))
            return FilterLocalCandidates(symbols, referenceContext, syntaxContexts, sameMacroOnly, excludeCallSiteLocals);

        if (!hasFallbackGeneric)
            return [];

        foreach (var (key, list) in SymbolsByName)
        {
            if (!key.MatchesName(keyPart))
                continue;

            foreach (var entry in list)
            {
                var gp = GetGenericParameterSyntaxList(entry.Symbol);
                if (gp is not { Count: > 0 } gpList)
                    continue;

                if (keyPart.Arity > 0)
                {
                    if (key.Arity == keyPart.Arity)
                        continue;

                    if (gpList[^1].IsVariadic && keyPart.Arity >= gpList.Count - 1)
                        return FilterLocalCandidates(list, referenceContext, syntaxContexts, sameMacroOnly, excludeCallSiteLocals);

                    if (key.Arity > keyPart.Arity)
                    {
                        bool allDefaults = true;
                        for (int p = keyPart.Arity; p < gpList.Count; p++)
                        {
                            if (gpList[p].DefaultType is null)
                            {
                                allDefaults = false;
                                break;
                            }
                        }
                        if (allDefaults)
                            return FilterLocalCandidates(list, referenceContext, syntaxContexts, sameMacroOnly, excludeCallSiteLocals);
                    }
                }
                else
                {
                    if (gpList[^1].IsVariadic && gpList.Count == 1)
                        return FilterLocalCandidates(list, referenceContext, syntaxContexts, sameMacroOnly, excludeCallSiteLocals);

                    bool allDefaults = true;
                    for (int p = 0; p < gpList.Count; p++)
                    {
                        if (gpList[p].DefaultType is null)
                        {
                            allDefaults = false;
                            break;
                        }
                    }
                    if (allDefaults)
                        return FilterLocalCandidates(list, referenceContext, syntaxContexts, sameMacroOnly, excludeCallSiteLocals);
                }
            }
        }

        return [];
    }

    /// <summary> Extracts the declared syntax generic parameter list for a type, nested type, function, or method symbol. </summary>
    internal static SeparatedSyntaxList<GenericParameterSyntax>? GetGenericParameterSyntaxList(Symbol sym) => sym switch
    {
        TypeSymbol ts when ts.Syntax?.Name is GenericName gn => gn.GenericParameters,
        FunctionSymbol fs when fs.Syntax?.Signature.Identifier is GenericName fgn => fgn.GenericParameters,
        _ => (SeparatedSyntaxList<GenericParameterSyntax>?)null
    };

    /// <summary> Returns <see langword="true"/> if <paramref name="sym"/> is a call-site local binding (local variable, parameter, label, or local constant). </summary>
    private static bool IsCallSiteLocalSymbol(Symbol sym) =>
        sym is LocalVariableSymbol or ParameterSymbol or LabelSymbol ||
        (sym is ConstantSymbol c && c.Parent != default);

    /// <summary>
    /// Filters candidate symbols by hygiene compatibility with <paramref name="referenceContext"/>, keeping only the highest-ranked matches.
    /// </summary>
    private static IReadOnlyList<SymbolEntry> FilterLocalCandidates(
        List<SymbolEntry> candidates,
        SyntaxContextId referenceContext,
        SyntaxContextTable? syntaxContexts,
        bool sameMacroOnly,
        bool excludeCallSiteLocals)
    {
        int count = candidates.Count;
        if (count == 0)
            return candidates;

        if (syntaxContexts is null)
        {
            if (sameMacroOnly)
                return [];

            if (count == 1)
            {
                var entry = candidates[0];
                if (excludeCallSiteLocals && IsCallSiteLocalSymbol(entry.Symbol))
                    return [];
                var sc = entry.Symbol.SyntaxContext;
                return sc == referenceContext || sc.IsRoot ? candidates : [];
            }

            bool allMatch = true;
            for (int i = 0; i < count; i++)
            {
                var entry = candidates[i];
                if ((excludeCallSiteLocals && IsCallSiteLocalSymbol(entry.Symbol)) ||
                    (entry.Symbol.SyntaxContext != referenceContext && !entry.Symbol.SyntaxContext.IsRoot))
                {
                    allMatch = false;
                    break;
                }
            }
            if (allMatch)
                return candidates;

            List<SymbolEntry>? exact = null;
            for (int i = 0; i < count; i++)
            {
                var entry = candidates[i];
                if (excludeCallSiteLocals && IsCallSiteLocalSymbol(entry.Symbol))
                    continue;
                if (entry.Symbol.SyntaxContext == referenceContext || entry.Symbol.SyntaxContext.IsRoot)
                {
                    exact ??= new List<SymbolEntry>(count);
                    exact.Add(entry);
                }
            }
            return exact ?? (IReadOnlyList<SymbolEntry>)[];
        }

        if (count == 1)
        {
            var entry = candidates[0];
            if (excludeCallSiteLocals && IsCallSiteLocalSymbol(entry.Symbol))
                return [];
            bool ok = sameMacroOnly
                ? syntaxContexts.IsSameMacroExpansionMatch(entry.Symbol.SyntaxContext, referenceContext, out _)
                : syntaxContexts.TryMatchBinder(entry.Symbol.SyntaxContext, referenceContext, out _);
            return ok ? candidates : [];
        }

        int bestRank = -1;
        List<SymbolEntry>? filtered = null;
        for (int i = 0; i < count; i++)
        {
            var entry = candidates[i];
            if (excludeCallSiteLocals && IsCallSiteLocalSymbol(entry.Symbol))
                continue;

            int rank;
            bool matched = sameMacroOnly
                ? syntaxContexts.IsSameMacroExpansionMatch(entry.Symbol.SyntaxContext, referenceContext, out rank)
                : syntaxContexts.TryMatchBinder(entry.Symbol.SyntaxContext, referenceContext, out rank);
            if (!matched)
                continue;

            if (rank > bestRank)
            {
                bestRank = rank;
                filtered = [entry];
            }
            else if (rank == bestRank)
            {
                filtered ??= [];
                filtered.Add(entry);
            }
        }

        return filtered ?? (IReadOnlyList<SymbolEntry>)[];
    }

    /// <summary> Looks up all function or method symbols declared directly in this scope matching <paramref name="name"/> regardless of generic arity. </summary>
    public IReadOnlyList<SymbolEntry> GetLocalCallableSymbolsAnyArity(string name, SyntaxContextId syntaxContext = default) =>
        GetLocalCallableSymbolsAnyArity(name, syntaxContext, sameMacroOnly: false, excludeCallSiteLocals: false);

    /// <summary>
    /// Looks up function or method symbols declared directly in this scope matching <paramref name="name"/> across all arities, filtered by macro hygiene.
    /// </summary>
    private IReadOnlyList<SymbolEntry> GetLocalCallableSymbolsAnyArity(
        string name,
        SyntaxContextId referenceContext,
        bool sameMacroOnly,
        bool excludeCallSiteLocals)
    {
        if (callablesByName is null || callablesByName.Count == 0)
            return [];

        if (!NamespaceTrieNode.TryGetCallablesByName(callablesByName, name, out var list))
            return [];

        return FilterLocalCandidates(list, referenceContext, GetSyntaxContexts(), sameMacroOnly, excludeCallSiteLocals);
    }

    /// <summary> Resolves the lexical scope of the macro definition site associated with <paramref name="syntaxContext"/>, if any. </summary>
    private Scope? TryResolveDefinitionScope(SyntaxContextId syntaxContext)
    {
        var syntaxContexts = GetSyntaxContexts();
        if (syntaxContexts?.GetDefinitionNode(syntaxContext) is not { } defNode)
            return null;

        return GetOwnerContext()?.ResolveSyntaxScope(defNode);
    }

    /// <summary>
    /// Searches lexical scopes, <c>using</c> namespaces, and imported module scopes starting from <paramref name="startScope"/>.
    /// </summary>
    private IReadOnlyList<SymbolEntry> LookupNonMacroInScopeChain(Scope startScope, SymbolPart name, bool typesOnly, bool excludeCallSiteLocals)
    {
        var syntaxContexts = GetSyntaxContexts();

        // 1. Lexical enclosing scopes
        for (var current = startScope; current != null; current = current.Parent)
        {
            var locals = current.GetLocalSymbols(name, name.SyntaxContext, sameMacroOnly: false, excludeCallSiteLocals);
            var filtered = FilterTypesOnly(locals, typesOnly);
            if (filtered.Count != 0)
                return filtered;
        }

        // 2. Enclosing namespaces (innermost first), explicit using directives, then outer enclosing namespaces (A.B, A)
        for (var current = startScope; current != null; current = current.Parent)
        {
            if (current.EnclosingNamespaces.Count > 0)
            {
                var innerMatches = FilterTypesOnly(current.EnclosingNamespaces[0].GetSymbols(name, syntaxContexts), typesOnly);
                if (innerMatches.Count != 0)
                    return innerMatches;
            }

            if (current.UsingNamespaces.Count != 0)
            {
                List<SymbolEntry>? found = null;
                for (int i = 0; i < current.UsingNamespaces.Count; i++)
                {
                    var usingNs = current.UsingNamespaces[i];
                    var matches = FilterTypesOnly(usingNs.GetSymbols(name, syntaxContexts), typesOnly);
                    if (matches.Count != 0)
                    {
                        current.RecordUsingHit(usingNs);
                        found ??= [];
                        for (int j = 0; j < matches.Count; j++)
                            found.Add(matches[j]);
                    }
                }
                if (found != null)
                    return found;
            }

            for (int i = 1; i < current.EnclosingNamespaces.Count; i++)
            {
                var outerMatches = FilterTypesOnly(current.EnclosingNamespaces[i].GetSymbols(name, syntaxContexts), typesOnly);
                if (outerMatches.Count != 0)
                    return outerMatches;
            }
        }

        // 3. External imports
        for (var current = startScope; current != null; current = current.Parent)
        {
            if (current.ImportedScopes.Count != 0)
            {
                List<SymbolEntry>? imported = null;
                for (int i = 0; i < current.ImportedScopes.Count; i++)
                {
                    var matches = FilterTypesOnly(
                        current.ImportedScopes[i].GetLocalSymbols(name, name.SyntaxContext, sameMacroOnly: false, excludeCallSiteLocals: true),
                        typesOnly);
                    if (matches.Count != 0)
                    {
                        imported ??= [];
                        for (int j = 0; j < matches.Count; j++)
                        {
                            if (!imported.Contains(matches[j]))
                                imported.Add(matches[j]);
                        }
                    }
                }
                if (imported != null)
                    return imported;
            }
        }

        return [];
    }

    /// <summary> Filters a symbol list to type symbols when <paramref name="typesOnly"/> is <see langword="true"/>. </summary>
    private static IReadOnlyList<SymbolEntry> FilterTypesOnly(IReadOnlyList<SymbolEntry> symbols, bool typesOnly)
    {
        if (!typesOnly || symbols.Count == 0)
            return symbols;

        List<SymbolEntry>? types = null;
        for (int i = 0; i < symbols.Count; i++)
        {
            if (IsTypeSymbol(symbols[i].Symbol))
            {
                types ??= [];
                types.Add(symbols[i]);
            }
        }
        return types ?? (IReadOnlyList<SymbolEntry>)[];
    }

    /// <summary> Returns <see langword="true"/> if <paramref name="s"/> represents a type, nested type, generic parameter, or alias. </summary>
    private static bool IsTypeSymbol(Symbol s) =>
        s is TypeSymbol or GenericParameterSymbol or AliasSymbol;

    /// <summary> Resolves type symbols visible from this scope matching <paramref name="name"/> using macro hygiene rules. </summary>
    public IReadOnlyList<SymbolEntry> GetTypeSymbols(SymbolPart name) =>
        ResolveSymbolsByHygiene(name, typesOnly: true);

    /// <summary>
    /// Resolves a possibly qualified type <see cref="SymbolName"/> starting from <paramref name="scope"/>, traversing nested types and namespaces.
    /// </summary>
    /// <param name="scope">The starting lexical scope.</param>
    /// <param name="name">The qualified or simple type name to resolve.</param>
    /// <returns>The matching type symbol entries, or an empty list if unresolved.</returns>
    public static IReadOnlyList<SymbolEntry> ResolveType(Scope scope, SymbolName name)
    {
        if (name.Count == 0)
            return [];

        // First component: lexical type lookup.
        var start = scope.GetTypeSymbols(name[0]);

        if (start.Count == 0)
        {
            var nsNodes = ResolveNamespaces(scope, name[0]);
            for (int i = 0; i < nsNodes.Count; i++)
            {
                var found = ResolveInNamespace(scope, nsNodes[i], name, 1).Where(static e => IsTypeSymbol(e.Symbol)).ToList();
                if (found.Count > 0)
                    return found;
            }

            return [];
        }

        for (int i = 0; i < name.Count - 1; i++)
        {
            var entry = start[0];
            var child = scope.GetChildScope(entry.Handle) ?? entry.Symbol.EnclosingScope?.GetChildScope(entry.Handle);

            if (child is null)
                return [];

            scope = child;

            // Remaining components: local lookup filtered to types.
            start = scope.GetLocalSymbols(name[i + 1]).Where(static e => IsTypeSymbol(e.Symbol)).ToList();

            if (start.Count == 0)
                return [];
        }

        return start;
    }

    /// <summary> Resolves a possibly qualified type <see cref="SymbolName"/> starting from this scope. </summary>
    public IReadOnlyList<SymbolEntry> ResolveType(SymbolName name) => ResolveType(this, name);

    /// <summary> Resolves all symbols visible from this scope matching <paramref name="name"/> using macro hygiene rules. </summary>
    public IReadOnlyList<SymbolEntry> GetSymbols(SymbolPart name) =>
        ResolveSymbolsByHygiene(name, typesOnly: false);

    /// <summary>
    /// Resolves <paramref name="name"/> using three-phase macro hygiene: same-macro call-site binders, macro definition-site scope chain, and semi-transparent call-site fallback.
    /// </summary>
    private IReadOnlyList<SymbolEntry> ResolveSymbolsByHygiene(SymbolPart name, bool typesOnly)
    {
        var defScope = TryResolveDefinitionScope(name.SyntaxContext);
        if (defScope is not null)
        {
            // 1. Same-macro/nested-macro binders in call-site enclosing chain (locals, private helpers, same-expansion public decls)
            for (var current = this; current != null; current = current.Parent)
            {
                var macroLocals = FilterTypesOnly(
                    current.GetLocalSymbols(name, name.SyntaxContext, sameMacroOnly: true, excludeCallSiteLocals: false),
                    typesOnly);
                if (macroLocals.Count != 0)
                    return macroLocals;
            }

            // 2. Macro definition-site lexical + using + imported resolution
            var defMatches = LookupNonMacroInScopeChain(defScope, name, typesOnly, excludeCallSiteLocals: false);
            if (defMatches.Count != 0)
                return defMatches;

            // 3. Semi-transparent call-site fallback excluding caller locals/params/labels
            return LookupNonMacroInScopeChain(this, name, typesOnly, excludeCallSiteLocals: true);
        }

        return LookupNonMacroInScopeChain(this, name, typesOnly, excludeCallSiteLocals: false);
    }

    /// <summary>
    /// Resolves callable symbols (<see cref="FunctionSymbol"/> or <see cref="FunctionSymbol"/>) visible from this scope matching <paramref name="name"/> across all arities using macro hygiene.
    /// </summary>
    public IReadOnlyList<SymbolEntry> GetCallableSymbolsAnyArity(string name, SyntaxContextId syntaxContext = default)
    {
        var syntaxContexts = GetSyntaxContexts();
        var defScope = TryResolveDefinitionScope(syntaxContext);
        if (defScope is not null)
        {
            for (var current = this; current != null; current = current.Parent)
            {
                var macroLocals = current.GetLocalCallableSymbolsAnyArity(name, syntaxContext, sameMacroOnly: true, excludeCallSiteLocals: false);
                if (macroLocals.Count != 0)
                    return macroLocals;
            }

            var defMatches = LookupCallableAnyArityInScopeChain(defScope, name, syntaxContext, syntaxContexts, excludeCallSiteLocals: false);
            if (defMatches.Count != 0)
                return defMatches;

            return LookupCallableAnyArityInScopeChain(this, name, syntaxContext, syntaxContexts, excludeCallSiteLocals: true);
        }

        return LookupCallableAnyArityInScopeChain(this, name, syntaxContext, syntaxContexts, excludeCallSiteLocals: false);
    }

    /// <summary>
    /// Searches lexical scopes, <c>using</c> namespaces, and imported module scopes for callable symbols matching <paramref name="name"/> across any arity.
    /// </summary>
    private static IReadOnlyList<SymbolEntry> LookupCallableAnyArityInScopeChain(
        Scope startScope,
        string name,
        SyntaxContextId syntaxContext,
        SyntaxContextTable? syntaxContexts,
        bool excludeCallSiteLocals)
    {
        for (var current = startScope; current != null; current = current.Parent)
        {
            var locals = current.GetLocalCallableSymbolsAnyArity(name, syntaxContext, sameMacroOnly: false, excludeCallSiteLocals);
            if (locals.Count != 0)
                return locals;
        }

        for (var current = startScope; current != null; current = current.Parent)
        {
            if (current.EnclosingNamespaces.Count > 0)
            {
                var innerMatches = current.EnclosingNamespaces[0].GetCallableSymbolsAnyArity(name, syntaxContext, syntaxContexts);
                if (innerMatches.Count != 0)
                    return innerMatches;
            }

            if (current.UsingNamespaces.Count != 0)
            {
                List<SymbolEntry>? found = null;
                for (int i = 0; i < current.UsingNamespaces.Count; i++)
                {
                    var usingNs = current.UsingNamespaces[i];
                    var matches = usingNs.GetCallableSymbolsAnyArity(name, syntaxContext, syntaxContexts);
                    if (matches.Count != 0)
                    {
                        current.RecordUsingHit(usingNs);
                        found ??= [];
                        found.AddRange(matches);
                    }
                }
                if (found != null)
                    return found;
            }

            for (int i = 1; i < current.EnclosingNamespaces.Count; i++)
            {
                var outerMatches = current.EnclosingNamespaces[i].GetCallableSymbolsAnyArity(name, syntaxContext, syntaxContexts);
                if (outerMatches.Count != 0)
                    return outerMatches;
            }
        }

        for (var current = startScope; current != null; current = current.Parent)
        {
            if (current.ImportedScopes.Count != 0)
            {
                List<SymbolEntry>? imported = null;
                for (int i = 0; i < current.ImportedScopes.Count; i++)
                {
                    var matches = current.ImportedScopes[i].GetLocalCallableSymbolsAnyArity(name, syntaxContext);
                    for (int j = 0; j < matches.Count; j++)
                    {
                        imported ??= [];
                        if (!imported.Contains(matches[j]))
                            imported.Add(matches[j]);
                    }
                }
                if (imported != null)
                    return imported;
            }
        }

        return [];
    }

    /// <summary>
    /// Looks up a symbol by its <see cref="SymbolHandle"/> across this scope chain, <c>using</c> namespaces, and imported module scopes.
    /// </summary>
    /// <param name="handle">The symbol handle to resolve.</param>
    /// <returns>The matching <see cref="Symbol"/>, or <see langword="null"/> if not found.</returns>
    public Symbol? GetSymbol(SymbolHandle handle)
    {
        for (var current = this; current != null; current = current.Parent)
        {
            if (current.Symbols.TryGetValue(handle, out var symbol))
                return symbol;
        }

        for (var current = this; current != null; current = current.Parent)
        {
            for (int i = 0; i < current.EnclosingNamespaces.Count; i++)
            {
                var nsSymbol = current.EnclosingNamespaces[i].GetSymbol(handle);
                if (nsSymbol != null)
                    return nsSymbol;
            }

            for (int i = 0; i < current.UsingNamespaces.Count; i++)
            {
                var usingNs = current.UsingNamespaces[i];
                var nsSymbol = usingNs.GetSymbol(handle);

                if (nsSymbol != null)
                {
                    current.RecordUsingHit(usingNs);
                    return nsSymbol;
                }
            }
        }

        for (var current = this; current != null; current = current.Parent)
        {
            for (int i = 0; i < current.ImportedScopes.Count; i++)
            {
                var importedSymbol = current.ImportedScopes[i].GetSymbol(handle);

                if (importedSymbol != null)
                    return importedSymbol;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a possibly qualified <see cref="SymbolName"/> starting from <paramref name="scope"/>, falling back to namespace traversal if the leading part is not lexically bound.
    /// </summary>
    /// <param name="scope">The starting lexical scope.</param>
    /// <param name="name">The symbol name path to resolve.</param>
    /// <returns>The resolved symbols, or an empty list if none match.</returns>
    public static IReadOnlyList<SymbolEntry> Resolve(Scope scope, SymbolName name)
    {
        if (name.Count == 0)
            return [];

        // First component: lexical lookup.
        var start = scope[name[0]];

        if (start.Count == 0)
        {
            // Check if name begins with a namespace (e.g. Std.Int32 or IO.Console under `using Std;`)
            var nsNodes = ResolveNamespaces(scope, name[0]);
            for (int i = 0; i < nsNodes.Count; i++)
            {
                var found = ResolveInNamespace(scope, nsNodes[i], name, 1);
                if (found.Count > 0)
                    return found;
            }

            return [];
        }

        for (int i = 0; i < name.Count - 1; i++)
        {
            var entry = start[0];
            var child = scope.GetChildScope(entry.Handle) ?? entry.Symbol.EnclosingScope?.GetChildScope(entry.Handle);

            if (child is null)
                return [];

            scope = child;

            // Remaining components: local lookup.
            start = scope.GetLocalSymbols(name[i + 1]);

            if (start.Count == 0)
                return [];
        }

        return start;
    }

    /// <summary> Resolves a leading namespace segment from the macro definition scope (if any) or the call-site scope chain. </summary>
    internal static NamespaceTrieNode? ResolveNamespace(Scope scope, SymbolPart name)
    {
        var nodes = ResolveNamespaces(scope, name);
        return nodes.Count > 0 ? nodes[0] : null;
    }

    /// <summary> Resolves all candidate leading namespace nodes matching <paramref name="name"/> across <c>using</c> namespaces and the global root. </summary>
    internal static List<NamespaceTrieNode> ResolveNamespaces(Scope scope, SymbolPart name)
    {
        var key = name.WithoutSyntaxContext();
        var result = new List<NamespaceTrieNode>();

        var defScope = scope.TryResolveDefinitionScope(name.SyntaxContext);
        if (defScope is not null)
        {
            CollectNamespacesInChain(defScope, key, result);
            if (result.Count > 0)
                return result;
        }

        CollectNamespacesInChain(scope, key, result);
        return result;
    }

    /// <summary> Collects distinct child namespace nodes in enclosing namespaces, <c>using</c> namespaces along the scope chain, and in the root global namespace. </summary>
    private static void CollectNamespacesInChain(Scope scope, SymbolPart key, List<NamespaceTrieNode> result)
    {
        // 1. Check enclosing namespaces (innermost first) and namespaces imported via using directives
        for (var current = scope; current != null; current = current.Parent)
        {
            for (int i = 0; i < current.EnclosingNamespaces.Count; i++)
            {
                if (current.EnclosingNamespaces[i].Next.TryGetValue(key, out var encChildNs) && !result.Contains(encChildNs))
                    result.Add(encChildNs);
            }

            for (int i = 0; i < current.UsingNamespaces.Count; i++)
            {
                var usingNs = current.UsingNamespaces[i];
                if (usingNs.Next.TryGetValue(key, out var childNs) && !result.Contains(childNs))
                {
                    current.RecordUsingHit(usingNs);
                    result.Add(childNs);
                }
            }
        }

        // 2. Check root namespace
        if (scope.GlobalNamespace != null && scope.GlobalNamespace.Next.TryGetValue(key, out var rootNs) && !result.Contains(rootNs))
            result.Add(rootNs);
    }

    /// <summary>
    /// Traverses nested namespace nodes and nested type scopes to resolve the remaining components of <paramref name="name"/> starting at <paramref name="index"/>.
    /// </summary>
    private static IReadOnlyList<SymbolEntry> ResolveInNamespace(Scope scope, NamespaceTrieNode nsNode, SymbolName name, int index)
    {
        var syntaxContexts = scope.GetSyntaxContexts();
        while (index < name.Count)
        {
            var currentPart = name[index];
            var keyPart = currentPart.WithoutSyntaxContext();

            // If not the last component and matches a child namespace, traverse deeper
            if (index < name.Count - 1 && nsNode.Next.TryGetValue(keyPart, out var nextNs))
            {
                nsNode = nextNs;
                index++;
                continue;
            }

            // Otherwise, look up symbol in the namespace
            var symbols = nsNode.GetSymbols(currentPart, syntaxContexts);
            if (symbols.Count == 0)
                return [];

            if (index == name.Count - 1)
                return symbols;

            // More components follow (e.g. Type.NestedType)
            var entry = symbols[0];
            var childScope = scope.GetChildScope(entry.Handle) ?? entry.Symbol.EnclosingScope?.GetChildScope(entry.Handle);

            if (childScope is null)
                return [];

            scope = childScope;
            index++;
            var nextSymbols = scope.GetLocalSymbols(name[index]);

            if (nextSymbols.Count == 0)
                return [];

            for (int i = index; i < name.Count - 1; i++)
            {
                var nextEntry = nextSymbols[0];
                var nextChild = scope.GetChildScope(nextEntry.Handle) ?? nextEntry.Symbol.EnclosingScope?.GetChildScope(nextEntry.Handle);

                if (nextChild is null)
                    return [];

                scope = nextChild;
                nextSymbols = scope.GetLocalSymbols(name[i + 1]);

                if (nextSymbols.Count == 0)
                    return [];
            }

            return nextSymbols;
        }

        return [];
    }

    /// <summary>
    /// Checks whether a namespace-qualified symbol reference can drop one or more leading qualifier segments
    /// in <paramref name="scope"/> while still resolving unambiguously to <paramref name="resolvedHandle"/>.
    /// </summary>
    internal static bool TryFindSimplifiedName(
        Scope scope,
        IReadOnlyList<SymbolPart> qualifierParts,
        SymbolPart leafPart,
        SymbolHandle resolvedHandle,
        bool typesOnly,
        out int redundantSegmentCount,
        out string simplifiedName)
    {
        redundantSegmentCount = 0;
        simplifiedName = string.Empty;
        if (qualifierParts.Count == 0 || !leafPart.SyntaxContext.IsRoot)
            return false;

        // Try dropping the longest prefix first (e.g. Std.IO.Console -> Console, then IO.Console).
        for (int drop = qualifierParts.Count; drop >= 1; drop--)
        {
            int remain = qualifierParts.Count - drop;
            var candidateParts = new SymbolPart[remain + 1];
            for (int i = 0; i < remain; i++)
                candidateParts[i] = qualifierParts[drop + i];
            candidateParts[remain] = leafPart;

            var candidateName = new SymbolName(candidateParts);
            var matches = typesOnly ? ResolveType(scope, candidateName) : Resolve(scope, candidateName);
            if (matches.Count == 0)
                continue;

            bool allSame = true;
            for (int i = 0; i < matches.Count; i++)
            {
                if (matches[i].Handle != resolvedHandle)
                {
                    allSame = false;
                    break;
                }
            }
            if (!allSame)
                continue;

            redundantSegmentCount = drop;
            var partsText = new string[candidateParts.Length];
            for (int i = 0; i < candidateParts.Length; i++)
                partsText[i] = candidateParts[i].Text;
            simplifiedName = string.Join('.', partsText);
            return true;
        }

        return false;
    }

    public Symbol? this[SymbolHandle handle] => GetSymbol(handle);

    public IReadOnlyList<SymbolEntry> this[SymbolPart name] => GetSymbols(name);

    public IReadOnlyList<SymbolEntry> this[SymbolName name] => Resolve(this, name);
}