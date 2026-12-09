using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class AttributeSymbol : Symbol
{
    public AttributeFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace { get; }

    public List<SymbolHandle> Attributes { get; internal set; }

    public List<SymbolHandle> Parameters { get; internal set; }
    public AttributeSignature? Syntax { get; }

    /// <summary>
    /// Initializes a new top-level <see cref="AttributeSymbol"/>.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="name">The attribute name part.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="containingNamespace">The containing namespace node, if any.</param>
    /// <param name="syntax">The declaring attribute signature syntax, if any.</param>
    public AttributeSymbol(SymbolID id, SymbolPart name, Scope enclosingScope, NamespaceTrieNode? containingNamespace, AttributeSignature? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.Attribute;
        Attributes = [];
        ContainingNamespace = containingNamespace;
        Parameters = [];
        Syntax = syntax;
    }
}