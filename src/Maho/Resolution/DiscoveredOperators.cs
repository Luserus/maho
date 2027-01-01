using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Represents a discovered operator method declaration found on an operator trait.
/// </summary>
/// <param name="Kind">The operator classification kind.</param>
/// <param name="TraitHandle">The handle of the enclosing operator trait.</param>
/// <param name="MethodHandle">The handle of the operator method itself.</param>
/// <param name="Span">Source text span of the operator declaration.</param>
/// <param name="Source">Source text where the operator is declared.</param>
internal readonly record struct DiscoveredOperatorMethod(
    OperatorKind Kind,
    SymbolHandle TraitHandle,
    SymbolHandle MethodHandle,
    TextSpan Span,
    SourceText? Source)
{
    /// <summary>Gets the canonical canonical name of this operator kind.</summary>
    public string FullName => KnownIntrinsics.GetOperatorName(Kind);
}

/// <summary>
/// Thread-safe registry that stores all discovered operator trait methods across the compilation.
/// Populated during <see cref="Passes.IntrinsicDiscoveryPass"/> and queried during expression resolution.
/// </summary>
internal sealed class DiscoveredOperators
{
    /// <summary>The symbol handle of the <c>[OperatorFunction]</c> attribute.</summary>
    public AttributeSymbol? OperatorFunctionAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[IntrinsicFunction]</c> attribute.</summary>
    public AttributeSymbol? IntrinsicFunctionAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[IntrinsicProperty]</c> attribute.</summary>
    public AttributeSymbol? IntrinsicPropertyAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[IntrinsicMacro]</c> attribute.</summary>
    public AttributeSymbol? IntrinsicMacroAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[DeriveHelper]</c> attribute.</summary>
    public AttributeSymbol? DeriveHelperAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[IntrinsicConstFunc]</c> attribute.</summary>
    public AttributeSymbol? IntrinsicConstFuncAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[IntrinsicConstProperty]</c> attribute.</summary>
    public AttributeSymbol? IntrinsicConstPropertyAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[CallingConvention]</c> intrinsic attribute.</summary>
    public AttributeSymbol? CallingConventionAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[Export]</c> intrinsic attribute.</summary>
    public AttributeSymbol? ExportAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[Import]</c> intrinsic attribute.</summary>
    public AttributeSymbol? ImportAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[ReflectsReadOnly]</c> intrinsic attribute.</summary>
    public AttributeSymbol? ReflectsReadOnlyAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[ReflectsEmit]</c> intrinsic attribute.</summary>
    public AttributeSymbol? ReflectsEmitAttribute { get; internal set; }

    /// <summary>The symbol handle of the <c>[MustUse]</c> intrinsic attribute.</summary>
    public AttributeSymbol? MustUseAttribute { get; internal set; }

    private readonly Dictionary<SymbolHandle, string> constFunctions = [];
    private readonly Dictionary<SymbolHandle, Const.ConstIntrinsicContract> boundConstContracts = [];
    private readonly Dictionary<SymbolHandle, IntrinsicPropertyKind> intrinsicProperties = [];
    private readonly Dictionary<SymbolHandle, IntrinsicFunctionKind> intrinsicFunctions = [];
    private readonly Dictionary<SymbolHandle, IntrinsicMacroKind> intrinsicMacros = [];

    /// <summary>Registers the intrinsic signature string for a compile-time const intrinsic function.</summary>
    public void RegisterConstFunc(SymbolHandle handle, string signature) =>
        constFunctions[handle] = signature;

    /// <summary>
    /// Registers a compile-time const intrinsic function signature together with its bound contract.
    /// </summary>
    /// <param name="handle">The symbol handle of the intrinsic const function.</param>
    /// <param name="signature">The intrinsic signature string from <c>[IntrinsicConstFunc]</c>.</param>
    /// <param name="contract">The resolved const intrinsic contract.</param>
    public void BindConstFunc(SymbolHandle handle, string signature, Const.ConstIntrinsicContract contract)
    {
        constFunctions[handle] = signature;
        boundConstContracts[handle] = contract;
    }

    /// <summary>Registers a classified built-in intrinsic property kind by symbol handle.</summary>
    public void RegisterIntrinsicProperty(SymbolHandle handle, IntrinsicPropertyKind kind) =>
        intrinsicProperties[handle] = kind;

    /// <summary>Attempts to retrieve the classified intrinsic property kind for <paramref name="handle"/>.</summary>
    public bool TryGetIntrinsicPropertyKind(SymbolHandle handle, out IntrinsicPropertyKind kind) =>
        intrinsicProperties.TryGetValue(handle, out kind);

    /// <summary>Registers a classified built-in intrinsic function kind by symbol handle.</summary>
    public void RegisterIntrinsicFunction(SymbolHandle handle, IntrinsicFunctionKind kind) =>
        intrinsicFunctions[handle] = kind;

    /// <summary>Attempts to retrieve the classified intrinsic function kind for <paramref name="handle"/>.</summary>
    public bool TryGetIntrinsicFunctionKind(SymbolHandle handle, out IntrinsicFunctionKind kind) =>
        intrinsicFunctions.TryGetValue(handle, out kind);

    /// <summary>Registers a classified intrinsic macro kind by symbol handle.</summary>
    public void RegisterIntrinsicMacro(SymbolHandle handle, IntrinsicMacroKind kind) =>
        intrinsicMacros[handle] = kind;

    /// <summary>Attempts to retrieve the classified intrinsic macro kind for <paramref name="handle"/>.</summary>
    public bool TryGetIntrinsicMacroKind(SymbolHandle handle, out IntrinsicMacroKind kind) =>
        intrinsicMacros.TryGetValue(handle, out kind);

    /// <summary>Attempts to retrieve the registered const intrinsic signature for the given symbol handle.</summary>
    public bool TryGetConstFuncSignature(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? signature) =>
        constFunctions.TryGetValue(handle, out signature);

    /// <summary>Determines whether <paramref name="handle"/> has a registered const intrinsic contract.</summary>
    public bool HasBoundConstContract(SymbolHandle handle) =>
        boundConstContracts.ContainsKey(handle);

    /// <summary>Attempts to retrieve the bound const intrinsic contract for the given symbol handle.</summary>
    public bool TryGetBoundConstContract(SymbolHandle handle, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Const.ConstIntrinsicContract? contract) =>
        boundConstContracts.TryGetValue(handle, out contract);

    internal IEnumerable<KeyValuePair<SymbolHandle, IntrinsicPropertyKind>> AllIntrinsicProperties => intrinsicProperties;
    internal IEnumerable<KeyValuePair<SymbolHandle, IntrinsicFunctionKind>> AllIntrinsicFunctions => intrinsicFunctions;
    internal IEnumerable<KeyValuePair<SymbolHandle, IntrinsicMacroKind>> AllIntrinsicMacros => intrinsicMacros;

    private readonly Dictionary<OperatorKind, List<DiscoveredOperatorMethod>> operatorsByKind = [];

    /// <summary>
    /// Registers a discovered operator method by its classified <see cref="OperatorKind"/>.
    /// </summary>
    public void Register(OperatorKind kind, SymbolHandle traitHandle, SymbolHandle methodHandle, TextSpan span, SourceText? source)
    {
        if (!operatorsByKind.TryGetValue(kind, out var list))
        {
            list = [];
            operatorsByKind[kind] = list;
        }

        for (int i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            if (existing.TraitHandle == traitHandle && existing.MethodHandle == methodHandle)
                return;
        }

        list.Add(new DiscoveredOperatorMethod(kind, traitHandle, methodHandle, span, source));
    }

    /// <summary>
    /// Registers a discovered operator method by its string name (e.g. "Addition", "Callable").
    /// </summary>
    public void Register(string fullName, SymbolHandle traitHandle, SymbolHandle methodHandle, TextSpan span, SourceText? source)
    {
        if (KnownIntrinsics.TryGetOperatorKind(fullName, out var kind))
            Register(kind, traitHandle, methodHandle, span, source);
    }

    /// <summary>
    /// Attempts to retrieve all registered operator methods for the given <paramref name="kind"/>.
    /// </summary>
    public bool TryGetOperators(OperatorKind kind, out List<DiscoveredOperatorMethod> methods)
    {
        if (operatorsByKind.TryGetValue(kind, out var list))
        {
            methods = list;
            return true;
        }

        methods = EmptyOperators;
        return false;
    }

    /// <summary>
    /// Attempts to retrieve all registered operator methods for the given canonical operator name.
    /// </summary>
    public bool TryGetOperators(string fullName, out List<DiscoveredOperatorMethod> methods)
    {
        if (KnownIntrinsics.TryGetOperatorKind(fullName, out var kind))
            return TryGetOperators(kind, out methods);

        methods = EmptyOperators;
        return false;
    }

    private static readonly List<DiscoveredOperatorMethod> EmptyOperators = [];

    /// <summary>Gets all registered operator methods for the specified kind, or empty list if none.</summary>
    public List<DiscoveredOperatorMethod> GetOperators(OperatorKind kind) =>
        operatorsByKind.TryGetValue(kind, out var list) ? list : EmptyOperators;

    /// <summary>Gets all registered operator methods for the specified name, or empty list if none.</summary>
    public List<DiscoveredOperatorMethod> GetOperators(string fullName) =>
        KnownIntrinsics.TryGetOperatorKind(fullName, out var kind) ? GetOperators(kind) : EmptyOperators;

    /// <summary>Enumerates all registered operators grouped by kind.</summary>
    public IEnumerable<KeyValuePair<OperatorKind, IReadOnlyList<DiscoveredOperatorMethod>>> AllByKind =>
        operatorsByKind.Select(static kv => new KeyValuePair<OperatorKind, IReadOnlyList<DiscoveredOperatorMethod>>(kv.Key, kv.Value));

    /// <summary>Enumerates all registered operators grouped by canonical name.</summary>
    public IEnumerable<KeyValuePair<string, IReadOnlyList<DiscoveredOperatorMethod>>> All =>
        operatorsByKind.Select(static kv => new KeyValuePair<string, IReadOnlyList<DiscoveredOperatorMethod>>(KnownIntrinsics.GetOperatorName(kv.Key), kv.Value));

    /// <summary>Creates a deep copy of this operator registry for isolated downstream context branching.</summary>
    public DiscoveredOperators Clone()
    {
        var clone = new DiscoveredOperators
        {
            OperatorFunctionAttribute = OperatorFunctionAttribute,
            IntrinsicFunctionAttribute = IntrinsicFunctionAttribute,
            IntrinsicPropertyAttribute = IntrinsicPropertyAttribute,
            IntrinsicMacroAttribute = IntrinsicMacroAttribute,
            DeriveHelperAttribute = DeriveHelperAttribute,
            IntrinsicConstFuncAttribute = IntrinsicConstFuncAttribute,
            IntrinsicConstPropertyAttribute = IntrinsicConstPropertyAttribute,
            CallingConventionAttribute = CallingConventionAttribute,
            ExportAttribute = ExportAttribute,
            ImportAttribute = ImportAttribute,
            ReflectsReadOnlyAttribute = ReflectsReadOnlyAttribute,
            ReflectsEmitAttribute = ReflectsEmitAttribute,
            MustUseAttribute = MustUseAttribute
        };

        foreach (var (key, value) in operatorsByKind)
            clone.operatorsByKind[key] = [.. value];

        foreach (var (key, value) in constFunctions)
            clone.constFunctions[key] = value;

        foreach (var (key, value) in boundConstContracts)
            clone.boundConstContracts[key] = value;

        foreach (var (key, value) in intrinsicProperties)
            clone.intrinsicProperties[key] = value;

        foreach (var (key, value) in intrinsicFunctions)
            clone.intrinsicFunctions[key] = value;

        foreach (var (key, value) in intrinsicMacros)
            clone.intrinsicMacros[key] = value;

        return clone;
    }
}

