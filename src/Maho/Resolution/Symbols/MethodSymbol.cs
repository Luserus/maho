using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Base symbol for member, extension, constructor, and trait methods.</summary>
internal abstract class MethodSymbol : Symbol
{
    public SpecialFunctionKind SpecialKind { get; internal set; }
    public FunctionFlags Flags { get; internal set; }
    public SymbolHandle? Parent { get; }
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

    /// <summary> Lifetimes that the enclosing <c>self</c> type must outlive (<c>where self : 'a</c>). </summary>
    public List<LifetimeRef> SelfOutlivesLifetimes { get; } = [];
    /// <summary> Gets or sets the calling convention parsed from <c>[CallingConvention(CallingAbi.*)]</c>. </summary>
    public CallingConventionKind CallingConvention { get; internal set; }

    public FunctionDeclaration? Syntax { get; internal set; }

    public LocalVariableSymbol this[int index] => LocalVariables[index];
    public LocalVariableSymbol this[SymbolID id] => LocalVariables[(int)id];
    public LocalVariableSymbol this[SymbolHandle handle] => LocalVariables[(int)handle.ID];

    /// <summary> Attempts to retrieve a local variable by its zero-based index in <see cref="LocalVariables"/>. </summary>
    /// <param name="index">The zero-based index of the local variable.</param>
    /// <param name="symbol">When this method returns <see langword="true"/>, contains the local variable symbol; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="index"/> is within bounds; otherwise <see langword="false"/>.</returns>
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

    /// <summary> Attempts to retrieve a local variable by its <see cref="SymbolID"/>. </summary>
    /// <param name="id">The identifier of the local variable.</param>
    /// <param name="symbol">When this method returns <see langword="true"/>, contains the local variable symbol; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a local variable exists for <paramref name="id"/>; otherwise <see langword="false"/>.</returns>
    public bool TryGetLocalVariable(SymbolID id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out LocalVariableSymbol? symbol) =>
        TryGetLocalVariable((int)id, out symbol);

    /// <summary> Initializes a new method symbol with <see cref="SymbolKind.Method"/> and empty member collections. </summary>
    protected MethodSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.Method;
        Parent = parent;
        GenericParameters = [];
        Attributes = [];
        Parameters = [];
        LocalVariables = [];
        LocalFunctions = [];
        LocalTypes = [];
        Syntax = syntax;
    }
}