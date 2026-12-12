using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class AliasSymbol : Symbol
{
    public SymbolHandle? ContainingSymbol { get; }
    public NamespaceTrieNode? ContainingNamespace { get; }
    public ulong Flags { get; internal set; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public TypeRef Target { get; internal set; } = TypeRef.Unresolved;
    public bool HasCompatibleConstraints { get; internal set; } = true;
    public bool IsGlobalAlias { get; internal set; }

    public AliasDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new nested or member <see cref="AliasSymbol"/> contained within a parent symbol.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The symbol name part.</param>
    /// <param name="containingSymbol">The handle of the containing type or member symbol, if any.</param>
    /// <param name="syntax">The declaring alias syntax node, if any.</param>
    public AliasSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, AliasDeclaration? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.Alias;
        ContainingSymbol = containingSymbol;
        GenericParameters = [];
        Syntax = syntax;
    }

    /// <summary>
    /// Initializes a new namespace-scoped <see cref="AliasSymbol"/>.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The symbol name part.</param>
    /// <param name="containingNamespace">The containing namespace node, if any.</param>
    /// <param name="syntax">The declaring alias syntax node, if any.</param>
    public AliasSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, AliasDeclaration? syntax) : base(id, name, enclosingScope)
    {

        Kind = SymbolKind.Alias;
        ContainingNamespace = containingNamespace;
        GenericParameters = [];
        Syntax = syntax;
    }
}