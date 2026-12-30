using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Represents a compile-time constant symbol declared at top-level, within a type, or locally.
/// Stored in a dedicated symbol table to avoid runtime data segment allocations and optimize incremental analysis.
/// </summary>
internal sealed class ConstantSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Constant;
    public VariableFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace { get; internal set; }
    public SymbolHandle Parent { get; internal set; }
    public SymbolName? ExplicitTraitName { get; internal set; }
    public bool IsTraitScoped { get; internal set; }
    public bool IsAbstract { get; internal set; }

    public List<SymbolHandle> Attributes { get; internal set; } = [];

    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;
    public ConstantValue Value { get; internal set; } = ConstantValue.None;

    public ConstantDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="ConstantSymbol"/>.
    /// </summary>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The constant name part.</param>
    /// <param name="containingNamespace">The containing namespace node, if any.</param>
    /// <param name="syntax">The declaring constant syntax node, if any.</param>
    public ConstantSymbol(
        Scope enclosingScope,
        SymbolPart name,
        NamespaceTrieNode? containingNamespace,
        ConstantDeclaration? syntax) : base(name, enclosingScope)
    {
        ContainingNamespace = containingNamespace;
        Syntax = syntax;
    }
}
