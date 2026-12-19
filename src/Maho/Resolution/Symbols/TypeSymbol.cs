using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Base symbol representing a discovered nominal type (struct, class, trait, enum, or union).</summary>
internal abstract class TypeSymbol : Symbol
{
    public TypeKind TypeKind { get; }
    public TypeFlags Flags { get; internal set; }
    public NamespaceTrieNode? ContainingNamespace { get; }

    public List<TypeRef> BaseTypes { get; internal set; }
    public List<SymbolHandle> LinearizedBases { get; internal set; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }
    public (TypeRef ReturnType, IReadOnlyList<TypeRef> ParameterTypes)? SynthesizedClosureSignature { get; internal set; }

    public TypeDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="TypeSymbol"/> with its kind, enclosing scope, optional namespace, and declaration syntax.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The lexical scope containing this type.</param>
    /// <param name="name">The type name and generic arity.</param>
    /// <param name="typeKind">The classification of the type (struct, class, trait, enum, etc.).</param>
    /// <param name="containingNamespace">The namespace node owning this type, or <c>null</c> if none.</param>
    /// <param name="syntax">The originating type declaration syntax node, or <c>null</c> for synthesized types.</param>
    public TypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace,
                    TypeDeclaration? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.Type;
        TypeKind = typeKind;
        ContainingNamespace = containingNamespace;
        GenericParameters = [];
        BaseTypes = [];
        LinearizedBases = [];
        Attributes = [];

        Syntax = syntax;
    }
}