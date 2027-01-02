using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Symbol representing a property declaration with optional backing field and getter/setter accessors.</summary>
internal sealed class PropertySymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Property;
    public bool HasBacking { get; internal set; }
    public SymbolHandle? Parent { get; }
    public NamespaceTrieNode? ContainingNamespace { get; internal set; }
    public SymbolName? ExplicitTraitName { get; internal set; }
    public FunctionFlags Flags { get; internal set; }
    public Accessibility ExtensionAccessibility { get; internal set; } = Accessibility.Private;
    public SymbolHandle? BackingField { get; internal set; }
    public string? IntrinsicSignature { get; internal set; }
    public string? IntrinsicConstSignature { get; internal set; }

    public SymbolHandle? GetterReceiver { get; internal set; }
    public SymbolHandle? SetterReceiver { get; internal set; }
    public SymbolHandle? SetterValueParameter { get; internal set; }

    public FunctionFlags GetterFlags { get; internal set; }
    public FunctionFlags SetterFlags { get; internal set; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }
    public List<SymbolHandle> GetterAttributes { get; internal set; }
    public List<SymbolHandle> SetterAttributes { get; internal set; }

    public List<SymbolHandle> GetterLocalVariables { get; internal set; }
    public List<SymbolHandle> GetterLocalFunctions { get; internal set; }
    public List<SymbolHandle> GetterLocalTypes { get; internal set; }

    public List<SymbolHandle> SetterLocalVariables { get; internal set; }
    public List<SymbolHandle> SetterLocalFunctions { get; internal set; }
    public List<SymbolHandle> SetterLocalTypes { get; internal set; }
    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;

    public MemberPropertyDeclaration? Syntax { get; }

    /// <summary> Initializes a new property symbol with <see cref="SymbolKind.Property"/> and empty accessor member lists. </summary>
    public PropertySymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, bool hasBacking,
                        MemberPropertyDeclaration? syntax) : base(name, enclosingScope)
    {
        Parent = parent;
        HasBacking = hasBacking;
        GenericParameters = [];
        Attributes = [];
        GetterAttributes = [];
        SetterAttributes = [];
        GetterLocalVariables = [];
        GetterLocalFunctions = [];
        GetterLocalTypes = [];
        SetterLocalVariables = [];
        SetterLocalFunctions = [];
        SetterLocalTypes = [];
        Syntax = syntax;
    }
}