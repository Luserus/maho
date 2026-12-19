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
    /// <summary> Whether this alias was declared in source with <c>global alias</c> (compilation-wide scope, reports unresolved targets). </summary>
    public bool IsSourceGlobalAlias { get; internal set; }
    /// <summary> Whether this alias is an abstract associated type declaration inside an trait (<c>alias Item;</c>). </summary>
    public bool IsAbstractAssociatedType { get; internal set; }
    /// <summary> Optional explicit trait qualification when implementing an associated type (<c>alias Iface.Item = ...;</c>). </summary>
    public SymbolName? ExplicitTraitName { get; internal set; }
    /// <summary> Trait or sizedness bounds declared on an abstract associated type (<c>alias Item : Sized, Copy;</c>). </summary>
    public List<TypeRef> AssociatedBounds { get; internal set; } = [];
    /// <summary> Lifetimes that the enclosing <c>self</c> type must outlive (<c>where self : 'a</c>). </summary>
    public List<LifetimeRef> SelfOutlivesLifetimes { get; } = [];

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