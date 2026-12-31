using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Base symbol representing a discovered nominal type (top-level, nested member, or local struct, class, trait, enum, or union).</summary>
internal abstract class TypeSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Type;
    public TypeKind TypeKind { get; }
    public TypeFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace { get; }
    public SymbolHandle? Parent { get; }
    public bool IsNested => Parent is not null || IsLocal;
    public bool IsLocal { get; }

    public List<TypeRef> BaseTypes { get; internal set; }
    public List<TypeRef> NegativeBases { get; internal set; }
    public List<SymbolHandle> LinearizedBases { get; internal set; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }
    public (TypeRef ReturnType, IReadOnlyList<TypeRef> ParameterTypes)? SynthesizedClosureSignature { get; internal set; }

    public TypeDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new top-level <see cref="TypeSymbol"/> with its kind, enclosing scope, optional namespace, and declaration syntax.
    /// </summary>
    protected TypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace,
                         TypeDeclaration? syntax) : base(name, enclosingScope)
    {
        TypeKind = typeKind;
        ContainingNamespace = containingNamespace;
        GenericParameters = [];
        BaseTypes = [];
        NegativeBases = [];
        LinearizedBases = [];
        Attributes = [];
        Syntax = syntax;
    }

    /// <summary>
    /// Initializes a new nested or local <see cref="TypeSymbol"/> owned by <paramref name="parent"/>.
    /// </summary>
    protected TypeSymbol(Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, bool isLocal,
                         TypeDeclaration? syntax) : base(name, enclosingScope)
    {
        TypeKind = typeKind;
        Parent = parent;
        IsLocal = isLocal;
        GenericParameters = [];
        BaseTypes = [];
        NegativeBases = [];
        LinearizedBases = [];
        Attributes = [];
        Syntax = syntax;
    }
}