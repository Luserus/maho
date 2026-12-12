using System.Collections.Generic;

namespace Maho.Syntax;

internal sealed class EnumUnitVariant : EnumVariant
{
    /// <summary> Initializes a new <see cref="EnumUnitVariant"/> node with <see cref="EnumVariantKind.Unit"/> and optional explicit discriminant. </summary>
    public EnumUnitVariant(IReadOnlyList<AttributeListSyntax> attributes, NamedSyntax name, Token? equalsToken, Expression? explicitValue)
        : base(attributes, name, EnumVariantKind.Unit, equalsToken, explicitValue)
    {
    }
}

