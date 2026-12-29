using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class AttributeSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Attribute;
    public AttributeFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace { get; }
    public SymbolHandle? Parent { get; }
    public bool IsNested => Parent is not null || IsLocal;
    public bool IsLocal { get; }

    public List<SymbolHandle> Attributes { get; internal set; }

    public List<SymbolHandle> Parameters { get; internal set; }
    public AttributeSignature? Syntax { get; }

    /// <summary> Initializes a new top-level <see cref="AttributeSymbol"/>. </summary>
    public AttributeSymbol(SymbolPart name, Scope enclosingScope, NamespaceTrieNode? containingNamespace, AttributeSignature? syntax) : base(name, enclosingScope)
    {
        Attributes = [];
        ContainingNamespace = containingNamespace;
        Parameters = [];
        Syntax = syntax;
    }

    /// <summary> Initializes a new nested or local <see cref="AttributeSymbol"/> owned by <paramref name="parent"/>. </summary>
    public AttributeSymbol(SymbolPart name, Scope enclosingScope, SymbolHandle? parent, bool isLocal, AttributeSignature? syntax) : base(name, enclosingScope)
    {
        Parent = parent;
        IsLocal = isLocal;
        Attributes = [];
        Parameters = [];
        Syntax = syntax;
    }
}