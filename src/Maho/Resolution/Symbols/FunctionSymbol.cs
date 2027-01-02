using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Unified symbol representing a free function, member method, extension method, constructor, trait method, or local function.</summary>
internal sealed class FunctionSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Function;
    public SpecialFunctionKind SpecialKind { get; internal set; }
    public FunctionFlags Flags { get; internal set; }
    public Accessibility ExtensionAccessibility { get; internal set; } = Accessibility.Private;

    public NamespaceTrieNode? ContainingNamespace { get; }
    public SymbolHandle? Parent { get; }
    public bool IsLocal { get; }
    public bool IsMethod => Parent is not null && !IsLocal;
    public bool IsFreeFunction => Parent is null && !IsLocal;
    public SymbolName? ExplicitTraitName { get; internal set; }

    public IReadOnlyList<SymbolHandle> GenericParameters { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }

    public List<SymbolHandle> Parameters { get; internal set; }
    public List<LocalVariableSymbol> LocalVariables { get; internal set; }
    public List<SymbolHandle> LocalFunctions { get; internal set; }
    public List<SymbolHandle> LocalTypes { get; internal set; }

    public TypeRef ReturnType { get; internal set; } = TypeRef.Unresolved;
    public TypeRef Type { get; internal set; } = TypeRef.Unresolved;
    /// <summary>
    /// Gets or sets the intrinsic member signature descriptor specified in the <c>[IntrinsicFunction("...")]</c> attribute,
    /// such as <c>"Int32.Add(Int32, Int32)"</c> or <c>"Int32.&lt;i32&gt;"</c>.
    /// </summary>
    public string? IntrinsicSignature { get; internal set; }
    /// <summary> Gets or sets the compile-time intrinsic signature specified via <c>[IntrinsicConstFunc("...")]</c>. </summary>
    public string? IntrinsicConstSignature { get; internal set; }
    /// <summary> Gets or sets the literal suffix extracted once during intrinsic discovery (e.g. <c>i32</c> from <c>"Int32.&lt;i32&gt;"</c>). </summary>
    public string? LiteralSuffix { get; internal set; }
    /// <summary> Gets or sets the explicit exported C/linker symbol name from <c>[Export("...")]</c>. </summary>
    public string? ExportSymbol { get; internal set; }
    /// <summary> Gets or sets the reason string from <c>[MustUse("...")]</c> (<c>""</c> when marked without a message; <see langword="null"/> when not marked). </summary>
    public string? MustUseReason { get; internal set; }
    /// <summary> Lifetimes that the enclosing <c>self</c> type must outlive (<c>where self : 'a</c>). </summary>
    public List<LifetimeRef> SelfOutlivesLifetimes { get; } = [];
    /// <summary> Gets or sets the calling convention parsed from <c>[CallingConvention(CallingAbi.*)]</c>. </summary>
    public CallingConventionKind CallingConvention { get; internal set; }

    public FunctionDeclaration? Syntax { get; internal set; }

    public LocalVariableSymbol this[int index] => LocalVariables[index];
    public LocalVariableSymbol this[SymbolHandle handle] => LocalVariables[handle.RowIndex];

    /// <summary> Attempts to retrieve a local variable symbol by its zero-based local index. </summary>
    public bool TryGetLocalVariable(int index, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LocalVariableSymbol? symbol)
    {
        if (index >= 0 && index < LocalVariables.Count)
        {
            symbol = LocalVariables[index];
            return true;
        }

        symbol = null;
        return false;
    }

    /// <summary> Initializes a new top-level or namespace-scoped <see cref="FunctionSymbol"/>. </summary>
    public FunctionSymbol(Scope enclosingScope, SymbolPart name, NamespaceTrieNode? containingNamespace,
                          FunctionDeclaration? syntax) : base(name, enclosingScope)
    {
        ContainingNamespace = containingNamespace;
        GenericParameters = [];
        Attributes = [];
        Parameters = [];
        LocalVariables = [];
        LocalFunctions = [];
        LocalTypes = [];
        Syntax = syntax;
    }

    /// <summary> Initializes a new member method or local function <see cref="FunctionSymbol"/> owned by <paramref name="parent"/>. </summary>
    public FunctionSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? parent, bool isLocal,
                          FunctionDeclaration? syntax) : base(name, enclosingScope)
    {
        Parent = parent;
        IsLocal = isLocal;
        GenericParameters = [];
        Attributes = [];
        Parameters = [];
        LocalVariables = [];
        LocalFunctions = [];
        LocalTypes = [];
        Syntax = syntax;
    }
}
