using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LocalVariableSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Variable;
    public VariableFlags Flags { get; internal set; }
    public SymbolHandle? Parent { get; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }

    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;

    public VariableDeclaration? Syntax { get; }
    public SyntaxNode? DeclarationNode { get; internal set; }

    /// <summary> Initializes a new local variable symbol with <see cref="SymbolKind.Variable"/>. </summary>
    public LocalVariableSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent,
                                VariableDeclaration? syntax) : base(name, enclosingScope)
    {
        Parent = parent;
        GenericParameters = [];
        Attributes = [];
        Syntax = syntax;
        DeclarationNode = syntax;
    }
}