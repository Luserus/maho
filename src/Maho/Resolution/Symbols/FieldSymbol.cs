using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class FieldSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Field;
    public VariableFlags Flags { get; internal set; }
    public Accessibility DirectAccessibility { get; internal set; } = Accessibility.Private;
    public Accessibility ExtensionAccessibility { get; internal set; } = Accessibility.Private;
    public SymbolHandle? Parent { get; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }
    /// <summary> <c>[field: ...]</c> attribute lists forwarded from a property declaration onto its synthesized backing field. </summary>
    public List<AttributeListSyntax>? BackingFieldAttributeLists { get; internal set; }

    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;

    /// <summary> Whether this field declares a variadic field pack (<c>item...: TPack...;</c>). </summary>
    public bool IsVariadicPack { get; internal set; }

    public VariableDeclaration? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="FieldSymbol"/> declared on a type or enum variant.
    /// </summary>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The field name part.</param>
    /// <param name="parent">The handle of the containing type or variant symbol, if any.</param>
    /// <param name="syntax">The declaring variable syntax node, if any.</param>
    public FieldSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, VariableDeclaration? syntax)
    : base(name, enclosingScope)
    {
        Parent = parent;
        GenericParameters = [];
        Attributes = [];
        Syntax = syntax;
    }
}