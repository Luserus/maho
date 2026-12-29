using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Node in the hierarchical namespace trie storing child namespaces and declared symbols.</summary>
internal sealed class NamespaceTrieNode
{
    public SymbolPart Name { get; set; }
    public NamespaceTrieNode? Parent { get; set; }
    public Dictionary<SymbolPart, NamespaceTrieNode> Next { get; } = [];
    public List<SymbolEntry> Symbols { get; } = [];
    public Dictionary<SymbolPart, List<SymbolEntry>> SymbolsByName { get; } = [];

    /// <summary>Registers <paramref name="handle"/> and <paramref name="symbol"/> in this namespace node and indexes it by arity-stripped name.</summary>
    public void RegisterSymbol(SymbolHandle handle, Symbol symbol)
    {
        var entry = new SymbolEntry(handle, symbol);
        Symbols.Add(entry);

        var key = symbol.Name.WithoutSyntaxContext();
        if (!SymbolsByName.TryGetValue(key, out var list))
        {
            list = [];
            SymbolsByName[key] = list;
        }

        list.Add(entry);
    }

    /// <summary>Removes the entry matching <paramref name="handle"/> from this namespace node.</summary>
    public void RemoveSymbol(SymbolHandle handle, SymbolPart name)
    {
        for (int i = Symbols.Count - 1; i >= 0; i--)
        {
            if (Symbols[i].Handle == handle)
            {
                Symbols.RemoveAt(i);
                break;
            }
        }

        var key = name.WithoutSyntaxContext();
        if (SymbolsByName.TryGetValue(key, out var list))
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Handle == handle)
                {
                    list.RemoveAt(i);
                    break;
                }
            }
            if (list.Count == 0)
                SymbolsByName.Remove(key);
        }
    }

    /// <summary>
    /// Returns symbols matching <paramref name="name"/>, falling back to variadic, defaulted, or <c>this</c>-parameterized generic types when exact arity is absent, filtered by syntax context.
    /// </summary>
    /// <param name="name">The symbol part (text, arity, and reference syntax context) to look up.</param>
    /// <param name="syntaxContexts">Optional syntax context table for hygiene-aware binder matching.</param>
    /// <returns>The matching symbol entries visible in the reference syntax context.</returns>
    public IReadOnlyList<SymbolEntry> GetSymbols(SymbolPart name, SyntaxContextTable? syntaxContexts = null)
    {
        var keyPart = name.WithoutSyntaxContext();
        if (SymbolsByName.TryGetValue(keyPart, out var list))
            return FilterBySyntaxContext(list, name.SyntaxContext, syntaxContexts);

        if (keyPart.Arity > 0)
        {
            foreach (var (key, entries) in SymbolsByName)
            {
                if (key.Text == keyPart.Text && key.Arity != keyPart.Arity)
                {
                    foreach (var entry in entries)
                    {
                        if (Scope.GetGenericParameterSyntaxList(entry.Symbol) is { Count: > 0 } gp)
                        {
                            if (gp[^1].IsVariadic && keyPart.Arity >= gp.Count - 1)
                                return FilterBySyntaxContext(entries, name.SyntaxContext, syntaxContexts);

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
                                    return FilterBySyntaxContext(entries, name.SyntaxContext, syntaxContexts);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            foreach (var (key, entries) in SymbolsByName)
            {
                if (key.Text != keyPart.Text)
                    continue;

                foreach (var entry in entries)
                {
                    if (Scope.GetGenericParameterSyntaxList(entry.Symbol) is { Count: > 0 } gp)
                    {
                        if (gp[^1].IsVariadic && gp.Count == 1)
                            return FilterBySyntaxContext(entries, name.SyntaxContext, syntaxContexts);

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
                            return FilterBySyntaxContext(entries, name.SyntaxContext, syntaxContexts);
                    }
                }
            }
        }

        return [];
    }

    /// <summary>
    /// Filters candidate symbols to those visible from <paramref name="referenceContext"/>, retaining only the highest-ranked binder matches.
    /// </summary>
    private static IReadOnlyList<SymbolEntry> FilterBySyntaxContext(IReadOnlyList<SymbolEntry> candidates, SyntaxContextId referenceContext, SyntaxContextTable? syntaxContexts)
    {
        if (candidates.Count == 0)
            return candidates;

        if (syntaxContexts is null)
        {
            List<SymbolEntry>? exact = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Symbol.SyntaxContext == referenceContext || candidates[i].Symbol.SyntaxContext.IsRoot)
                {
                    exact ??= [];
                    exact.Add(candidates[i]);
                }
            }
            return exact ?? (IReadOnlyList<SymbolEntry>)[];
        }

        int bestRank = -1;
        List<SymbolEntry>? filtered = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var entry = candidates[i];
            if (!syntaxContexts.TryMatchBinder(entry.Symbol.SyntaxContext, referenceContext, out int rank))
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

    /// <summary>
    /// Returns all <see cref="FunctionSymbol"/> entries matching <paramref name="name"/> across any arity, filtered to the highest-ranked syntax context match.
    /// </summary>
    /// <param name="name">The callable symbol identifier text.</param>
    /// <param name="referenceContext">The call-site syntax context for hygiene filtering.</param>
    /// <param name="syntaxContexts">Optional syntax context table for binder matching.</param>
    /// <returns>Matching callable symbol entries in the best-matching syntax context.</returns>
    public IReadOnlyList<SymbolEntry> GetCallableSymbolsAnyArity(string name, SyntaxContextId referenceContext = default, SyntaxContextTable? syntaxContexts = null)
    {
        int bestRank = -1;
        List<SymbolEntry>? matches = null;
        foreach (var (key, entries) in SymbolsByName)
        {
            if (key.Text != name)
                continue;

            foreach (var entry in entries)
            {
                if (entry.Symbol is not FunctionSymbol)
                    continue;

                if (syntaxContexts is null)
                {
                    if (entry.Symbol.SyntaxContext != referenceContext && !entry.Symbol.SyntaxContext.IsRoot)
                        continue;

                    matches ??= [];
                    matches.Add(entry);
                    continue;
                }

                if (!syntaxContexts.TryMatchBinder(entry.Symbol.SyntaxContext, referenceContext, out int rank))
                    continue;

                if (rank > bestRank)
                {
                    bestRank = rank;
                    matches = [entry];
                }
                else if (rank == bestRank)
                {
                    matches ??= [];
                    matches.Add(entry);
                }
            }
        }
        return matches ?? (IReadOnlyList<SymbolEntry>)[];
    }

    /// <summary>Finds the symbol in this node matching <paramref name="handle"/>, or <see langword="null"/> if absent.</summary>
    public Symbol? GetSymbol(SymbolHandle handle)
    {
        for (int i = 0; i < Symbols.Count; i++)
            if (Symbols[i].Handle == handle)
                return Symbols[i].Symbol;

        return null;
    }
}
