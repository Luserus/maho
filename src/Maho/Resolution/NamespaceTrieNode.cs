using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class NamespaceTrieNode
{
    public SymbolPart Name { get; set; }
    public NamespaceTrieNode? Parent { get; set; }
    public Dictionary<SymbolPart, NamespaceTrieNode> Next { get; } = [];
    public List<Symbol> Symbols { get; } = [];
    public Dictionary<SymbolPart, List<Symbol>> SymbolsByName { get; } = [];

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
                        if (sym is TypeSymbol ts && ts.Syntax?.Name is GenericName gn && gn.GenericParameters is { Count: > 0 } gp)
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
                    if (sym is TypeSymbol ts && ts.Syntax?.Name is GenericName gn && gn.GenericParameters is { Count: > 0 } gp)
                    {
                        if (gp[^1].IsVariadic && gp.Count == 1)
                            return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);

                        bool allThis = true;
                        for (int p = 0; p < gp.Count; p++)
                        {
                            if (gp[p].Kind is not GenericParameterKind.This)
                            {
                                allThis = false;
                                break;
                            }
                        }
                        if (allThis)
                            return FilterBySyntaxContext(symbols, name.SyntaxContext, syntaxContexts);
                    }
                }
            }
        }

        return [];
    }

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

    public Symbol? GetSymbol(SymbolHandle handle)
    {
        for (int i = 0; i < Symbols.Count; i++)
            if (ResolutionContext.GetHandle(Symbols[i]) == handle)
                return Symbols[i];

        return null;
    }
}