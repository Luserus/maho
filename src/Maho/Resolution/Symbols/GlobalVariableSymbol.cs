using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class GlobalVariableSymbol : Symbol
{
    public VariableFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace;

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }

    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;

    public VariableDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="GlobalVariableSymbol"/>.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The global variable name part.</param>
    /// <param name="containingNamespace">The containing namespace node, if any.</param>
    /// <param name="syntax">The declaring variable syntax node, if any.</param>
    public GlobalVariableSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace,
                                VariableDeclaration? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.GlobalVariable;
        ContainingNamespace = containingNamespace;
        GenericParameters = [];
        Attributes = [];
        Syntax = syntax;
    }
}