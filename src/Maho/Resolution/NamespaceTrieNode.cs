using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Node in the hierarchical namespace trie storing child namespaces and declared symbols.</summary>
internal sealed class NamespaceTrieNode
{
    public SymbolPart Name { get; set; }
    public NamespaceTrieNode? Parent { get; set; }
    public Dictionary<SymbolPart, NamespaceTrieNode> Next { get; } = [];
    public List<Symbol> Symbols { get; } = [];
    public Dictionary<SymbolPart, List<Symbol>> SymbolsByName { get; } = [];

    /// <summary>Registers <paramref name="symbol"/> in this namespace node and indexes it by arity-stripped name.</summary>
    public void RegisterSymbol(Symbol symbol)
    {
        Symbols.Add(symbol);

        var key = symbol.Name.WithoutSyntaxContext();
        if (!SymbolsByName.TryGetValue(key, out var list))
        {
            list = [];
            SymbolsByName[key] = list;
        }

        list.Add(symbol);
    }

    /// <summary>
    /// Returns symbols matching <paramref name="name"/>, falling back to variadic, defaulted, or <c>this</c>-parameterized generic types when exact arity is absent, filtered by syntax context.
    /// </summary>
    /// <param name="name">The symbol part (text, arity, and reference syntax context) to look up.</param>
    /// <param name="syntaxContexts">Optional syntax context table for hygiene-aware binder matching.</param>
    /// <returns>The matching symbols visible in the reference syntax context.</returns>
    public IReadOnlyList<Symbol> GetSymbols(SymbolPart name, SyntaxContextTable? syntaxContexts = null)
    {
        var keyPart = name.WithoutSyntaxContext();
        if (SymbolsByName.TryGetValue(keyPart, out var list))
            return FilterBySyntaxContext(list, name.SyntaxContext, syntaxContexts);

        if (keyPart.Arity > 0)
        {
            foreach (var (key, symbols) in SymbolsByName)
            {
                if (key.Text == keyPart.Text && key.Arity != keyPart.Arity)
                {
                    foreach (var sym in symbols)
                    {
                        if (Scope.GetGenericParameterSyntaxList(sym) is { Count: > 0 } gp)
                        {
                            if (gp[^1].IsVariadic && keyPart.Arity >= gp.Count - 1)
                                return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);

                            if (key.Arity > keyPart.Arity)
                            {
                                bool allDefaults = true;
                                for (int p = keyPart.Arity; p < gp.Count; p++)
                                {
                                    if (gp[p].DefaultType == null)
                                    {
                                        allDefaults = false;
                                        break;
                                    }
                                }
                                if (allDefaults)
                                    return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            foreach (var (key, symbols) in SymbolsByName)
            {
                if (key.Text != keyPart.Text)
                    continue;

                foreach (var sym in symbols)
                {
                    if (Scope.GetGenericParameterSyntaxList(sym) is { Count: > 0 } gp)
                    {
                        if (gp[^1].IsVariadic && gp.Count == 1)
                            return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);

                        bool allDefaults = true;
                        for (int p = 0; p < gp.Count; p++)
                        {
                            if (gp[p].DefaultType is null)
                            {
                                allDefaults = false;
                                break;
                            }
                        }
                        if (allDefaults)
                            return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);
                    }
                }
            }
        }

        return [];
    }

    /// <summary>
    /// Filters candidate symbols to those visible from <paramref name="referenceContext"/>, retaining only the highest-ranked binder matches.
    /// </summary>
    private static IReadOnlyList<Symbol> FilterBySyntaxContext(IReadOnlyList<Symbol> candidates, SyntaxContextId referenceContext, SyntaxContextTable? syntaxContexts)
    {
        if (candidates.Count == 0)
            return candidates;

        if (syntaxContexts is null)
        {
            List<Symbol>? exact = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].SyntaxContext == referenceContext || candidates[i].SyntaxContext.IsRoot)
                {
                    exact ??= [];
                    exact.Add(candidates[i]);
                }
            }
            return exact ?? (IReadOnlyList<Symbol>)[];
        }

        int bestRank = -1;
        List<Symbol>? filtered = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var sym = candidates[i];
            if (!syntaxContexts.TryMatchBinder(sym.SyntaxContext, referenceContext, out int rank))
                continue;

            if (rank > bestRank)
            {
                bestRank = rank;
                filtered = [sym];
            }
            else if (rank == bestRank)
            {
                filtered ??= [];
                filtered.Add(sym);
            }
        }

        return filtered ?? (IReadOnlyList<Symbol>)[];
    }

    /// <summary>
    /// Returns all <see cref="FunctionSymbol"/> and <see cref="MethodSymbol"/> entries matching <paramref name="name"/> across any arity, filtered to the highest-ranked syntax context match.
    /// </summary>
    /// <param name="name">The callable symbol identifier text.</param>
    /// <param name="referenceContext">The call-site syntax context for hygiene filtering.</param>
    /// <param name="syntaxContexts">Optional syntax context table for binder matching.</param>
    /// <returns>Matching callable symbols in the best-matching syntax context.</returns>
    public IReadOnlyList<Symbol> GetCallableSymbolsAnyArity(string name, SyntaxContextId referenceContext = default, SyntaxContextTable? syntaxContexts = null)
    {
        int bestRank = -1;
        List<Symbol>? matches = null;
        foreach (var (key, symbols) in SymbolsByName)
        {
            if (key.Text != name)
                continue;

            foreach (var sym in symbols)
            {
                if (sym is not (FunctionSymbol or MethodSymbol))
                    continue;

                if (syntaxContexts is null)
                {
                    if (sym.SyntaxContext != referenceContext && !sym.SyntaxContext.IsRoot)
                        continue;

                    matches ??= [];
                    matches.Add(sym);
                    continue;
                }

                if (!syntaxContexts.TryMatchBinder(sym.SyntaxContext, referenceContext, out int rank))
                    continue;

                if (rank > bestRank)
                {
                    bestRank = rank;
                    matches = [sym];
                }
                else if (rank == bestRank)
                {
                    matches ??= [];
                    matches.Add(sym);
                }
            }
        }
        return matches ?? (IReadOnlyList<Symbol>)[];
    }

    /// <summary>Finds the symbol in this node matching <paramref name="handle"/>, or <see langword="null"/> if absent.</summary>
    public Symbol? GetSymbol(SymbolHandle handle)
    {
        for (int i = 0; i < Symbols.Count; i++)
            if (ResolutionContext.GetHandle(Symbols[i]) == handle)
                return Symbols[i];

        return null;
    }
}