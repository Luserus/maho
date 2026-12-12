using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class EnumVariantSymbol : Symbol
{
    public EnumVariantKind VariantKind { get; }
    public SymbolHandle ContainingType { get; }
    public EnumVariant? Syntax { get; }
    public List<SymbolHandle> Parameters { get; internal set; }
    public List<SymbolHandle> Fields { get; internal set; }
    public Expression? ExplicitValue { get; }
    public int DiscriminantValue { get; internal set; }

    /// <summary>
    /// Initializes a new <see cref="EnumVariantSymbol"/> belonging to an enum type.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The variant name part.</param>
    /// <param name="variantKind">The structural kind of the enum variant (unit, tuple, or struct).</param>
    /// <param name="containingType">The handle of the declaring enum type.</param>
    /// <param name="syntax">The declaring enum variant syntax node, if any.</param>
    /// <param name="explicitValue">The explicit discriminant expression, if specified.</param>
    public EnumVariantSymbol(
        SymbolID id,
        Scope enclosingScope,
        SymbolPart name,
        EnumVariantKind variantKind,
        SymbolHandle containingType,
        EnumVariant? syntax,
        Expression? explicitValue = null)
        : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.EnumVariant;
        VariantKind = variantKind;
        ContainingType = containingType;
        Syntax = syntax;
        ExplicitValue = explicitValue;
        Parameters = [];
        Fields = [];
    }
}

