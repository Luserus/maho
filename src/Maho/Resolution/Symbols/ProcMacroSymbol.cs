using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary> Semantic symbol representing a declared procedural macro (<c>procmacro</c>). </summary>
internal sealed class ProcMacroSymbol : Symbol
{
    public SymbolHandle? ContainingSymbol { get; }
    public NamespaceTrieNode? ContainingNamespace { get; }
    public ProcMacroDeclaration Syntax { get; }
    public ProcMacroKind MacroKind => Syntax.MacroKind;
    public FunctionFlags Flags { get; internal set; } = FunctionFlags.Const;
    public Scope? BodyScope { get; internal set; }
    public List<SymbolHandle> GenericParameters { get; internal set; } = [];
    public List<SymbolHandle> Parameters { get; internal set; } = [];
    public TypeRef ReturnType { get; internal set; }
    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;
    public List<LocalVariableSymbol> LocalVariables { get; } = [];
    public List<SymbolHandle> Attributes { get; internal set; } = [];
    public List<string> DeriveHelpers { get; } = [];

    /// <summary> Initializes a new procedural macro symbol contained within another symbol. </summary>
    public ProcMacroSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, SymbolHandle? containingSymbol, ProcMacroDeclaration syntax)
        : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.ProcMacro;
        ContainingSymbol = containingSymbol;
        Syntax = syntax;
    }

    /// <summary> Initializes a new procedural macro symbol declared directly in a namespace. </summary>
    public ProcMacroSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace, ProcMacroDeclaration syntax)
        : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.ProcMacro;
        ContainingNamespace = containingNamespace;
        Syntax = syntax;
    }
}

