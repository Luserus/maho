using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Maintains AST syntax-to-symbol resolution references and bindings across compilation passes.
/// </summary>
internal sealed class ResolvedTree
{
    private readonly Dictionary<SyntaxNode, SymbolHandle> references = [];
    private readonly Dictionary<SyntaxNode, List<SymbolHandle>> secondaryReferences = [];
    private readonly Dictionary<MemberAccessExpression, SymbolHandle> arrowOperatorReferences = [];
    private readonly Dictionary<SyntaxNode, SymbolHandle> allocationOperatorReferences = [];
    private readonly Dictionary<SyntaxNode, InterfaceConformance> conformances = [];
    private readonly Dictionary<TypeSyntax, TypeRef> resolvedTypes = [];

    /// <summary> Gets all syntax-to-symbol bindings registered in this tree. </summary>
    public IReadOnlyDictionary<SyntaxNode, SymbolHandle> References => references;

    /// <summary> Gets supplemental operator/cast/syntax-type symbol bindings per AST node. </summary>
    public IReadOnlyDictionary<SyntaxNode, List<SymbolHandle>> SecondaryReferences => secondaryReferences;

    /// <summary> Gets all <c>-&gt;</c> indirect member access operator bindings mapped to their resolved <c>Arrow</c> method. </summary>
    public IReadOnlyDictionary<MemberAccessExpression, SymbolHandle> ArrowOperatorReferences => arrowOperatorReferences;

    /// <summary> Gets all allocation operator (<c>New</c>) bindings registered on object creation nodes. </summary>
    public IReadOnlyDictionary<SyntaxNode, SymbolHandle> AllocationOperatorReferences => allocationOperatorReferences;

    /// <summary> Gets all syntax-to-conformance bindings registered in this tree. </summary>
    public IReadOnlyDictionary<SyntaxNode, InterfaceConformance> Conformances => conformances;

    /// <summary> Gets all resolved type syntax annotations mapped to their semantic <see cref="TypeRef"/>. </summary>
    public IReadOnlyDictionary<TypeSyntax, TypeRef> ResolvedTypes => resolvedTypes;

    internal System.Action<SyntaxNode, SymbolHandle>? OnReferenceAdded;

    /// <summary> Associates an AST node with its resolved symbol handle. </summary>
    public void AddReference(SyntaxNode syntax, SymbolHandle symbol)
    {
        references[syntax] = symbol;
        OnReferenceAdded?.Invoke(syntax, symbol);
    }

    /// <summary> Associates a supplemental symbol reference (e.g., implicit cast or syntax type intrinsic) with an AST node without overwriting its primary binding. </summary>
    public void AddSecondaryReference(SyntaxNode syntax, SymbolHandle symbol)
    {
        if (symbol == default)
            return;

        if (!secondaryReferences.TryGetValue(syntax, out var list))
        {
            list = [];
            secondaryReferences[syntax] = list;
        }

        if (!list.Contains(symbol))
            list.Add(symbol);
    }

    /// <summary> Associates an object creation node with its resolved <c>New</c> operator symbol. </summary>
    public void AddAllocationOperatorReference(SyntaxNode syntax, SymbolHandle symbol) => allocationOperatorReferences[syntax] = symbol;

    /// <summary> Associates an indirect member access node (<c>-&gt;</c>) with its resolved <c>Arrow</c> method. </summary>
    public void AddArrowOperatorReference(MemberAccessExpression access, SymbolHandle symbol) => arrowOperatorReferences[access] = symbol;

    /// <summary> Attempts to retrieve the resolved <c>Arrow</c> method handle for a <c>-&gt;</c> member access. </summary>
    public bool TryGetArrowOperatorReference(MemberAccessExpression access, out SymbolHandle symbol) => arrowOperatorReferences.TryGetValue(access, out symbol);

    /// <summary> Attempts to retrieve the resolved allocation operator handle for an object creation node. </summary>
    public bool TryGetAllocationOperatorReference(SyntaxNode syntax, out SymbolHandle symbol) => allocationOperatorReferences.TryGetValue(syntax, out symbol);

    /// <summary> Attempts to retrieve the resolved symbol handle for a given AST node. </summary>
    public bool TryGetReference(SyntaxNode syntax, out SymbolHandle symbol) => references.TryGetValue(syntax, out symbol);

    /// <summary> Associates an AST node (cast, call, return, or generic argument) with its selected interface conformance. </summary>
    public void AddConformance(SyntaxNode syntax, InterfaceConformance conformance) => conformances[syntax] = conformance;

    /// <summary> Attempts to retrieve the selected interface conformance for a given AST node. </summary>
    public bool TryGetConformance(SyntaxNode syntax, out InterfaceConformance? conformance) => conformances.TryGetValue(syntax, out conformance);

    /// <summary> Associates a resolved <see cref="TypeSyntax"/> node with its semantic <see cref="TypeRef"/>. </summary>
    public void AddResolvedType(TypeSyntax syntax, TypeRef type, bool overwrite = true)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred)
            return;

        if (overwrite || !resolvedTypes.ContainsKey(syntax))
            resolvedTypes[syntax] = type;
    }

    /// <summary> Attempts to retrieve the resolved semantic <see cref="TypeRef"/> for a <see cref="TypeSyntax"/> node. </summary>
    public bool TryGetResolvedType(TypeSyntax syntax, out TypeRef type) => resolvedTypes.TryGetValue(syntax, out type);

    /// <summary> Removes the symbol reference associated with an AST node. </summary>
    public void RemoveReference(SyntaxNode syntax)
    {
        references.Remove(syntax);
        secondaryReferences.Remove(syntax);
        if (syntax is MemberAccessExpression ma)
            arrowOperatorReferences.Remove(ma);
        allocationOperatorReferences.Remove(syntax);
        conformances.Remove(syntax);
    }

    public sealed record LambdaCaptureInfo(Symbol Symbol, bool IsMutable, bool IsMove = false);
    public sealed record LambdaAnalysisEntry(LambdaExpression Lambda, Scope Scope, SymbolHandle ContainingFunction);
    public sealed record BoundMethodClosureInfo(MethodSymbol Method, ReceiverKind ReceiverKind, TypeRef ReceiverType, SymbolHandle ClosureTypeHandle);
    public sealed record InheritedMethodSpecialization(MethodSymbol Method, TypeRef EffectiveSelfType);
    public sealed record MacroInvocationSite(Maho.Text.TextSpan Span, string MacroName, MacroDeclaration? MacroSyntax, LiteralMacroDeclaration? LiteralMacroSyntax, bool IsLiteralSuffix = false);

    private readonly Dictionary<LambdaExpression, List<LambdaCaptureInfo>> lambdaCaptures = new();
    private readonly Dictionary<LambdaExpression, TypeRef> lambdaClosureTypes = new();
    private readonly Dictionary<MemberAccessExpression, BoundMethodClosureInfo> boundMethodClosures = new();
    private readonly Dictionary<MemberAccessExpression, InheritedMethodSpecialization> inheritedMethodSpecializations = new();
    private readonly HashSet<MemberAccessExpression> boundMethodCalls = [];
    private readonly HashSet<CallExpression> unboundTypeMethodCalls = [];
    private readonly List<LambdaAnalysisEntry> resolvedLambdas = [];
    private readonly HashSet<LambdaExpression> resolvedLambdaSet = new();

    public IReadOnlyList<LambdaAnalysisEntry> ResolvedLambdas => resolvedLambdas;

    public void AddResolvedLambda(LambdaExpression lambda, Scope scope, SymbolHandle containingFunction)
    {
        if (resolvedLambdaSet.Add(lambda))
            resolvedLambdas.Add(new LambdaAnalysisEntry(lambda, scope, containingFunction));
    }

    public void SetLambdaCaptures(LambdaExpression lambda, List<LambdaCaptureInfo> captures)
    {
        lambdaCaptures[lambda] = captures;
    }

    public bool TryGetLambdaCaptures(LambdaExpression lambda, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<LambdaCaptureInfo>? captures) =>
        lambdaCaptures.TryGetValue(lambda, out captures);

    public void SetLambdaClosureType(LambdaExpression lambda, TypeRef closureType) => lambdaClosureTypes[lambda] = closureType;

    public bool TryGetLambdaClosureType(LambdaExpression lambda, out TypeRef closureType) =>
        lambdaClosureTypes.TryGetValue(lambda, out closureType);

    public void SetBoundMethodClosure(MemberAccessExpression access, BoundMethodClosureInfo info) => boundMethodClosures[access] = info;

    public bool TryGetBoundMethodClosure(MemberAccessExpression access, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BoundMethodClosureInfo? info) =>
        boundMethodClosures.TryGetValue(access, out info);

    public void SetInheritedMethodSpecialization(MemberAccessExpression access, InheritedMethodSpecialization spec) => inheritedMethodSpecializations[access] = spec;

    public bool TryGetInheritedMethodSpecialization(MemberAccessExpression access, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InheritedMethodSpecialization? spec) =>
        inheritedMethodSpecializations.TryGetValue(access, out spec);

    public void MarkBoundMethodCall(MemberAccessExpression access) => boundMethodCalls.Add(access);

    public bool IsBoundMethodCall(MemberAccessExpression access) => boundMethodCalls.Contains(access);

    public void MarkUnboundTypeMethodCall(CallExpression call) => unboundTypeMethodCalls.Add(call);

    public bool IsUnboundTypeMethodCall(CallExpression call) => unboundTypeMethodCalls.Contains(call);

    /// <summary> Clears all resolved syntax-to-symbol bindings. </summary>
    public void Clear()
    {
        references.Clear();
        secondaryReferences.Clear();
        allocationOperatorReferences.Clear();
        conformances.Clear();
        resolvedTypes.Clear();
        lambdaCaptures.Clear();
        lambdaClosureTypes.Clear();
        boundMethodClosures.Clear();
        inheritedMethodSpecializations.Clear();
        boundMethodCalls.Clear();
        unboundTypeMethodCalls.Clear();
        resolvedLambdas.Clear();
        resolvedLambdaSet.Clear();
    }
}