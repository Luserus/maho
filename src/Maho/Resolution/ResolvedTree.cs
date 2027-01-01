using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Maintains AST syntax-to-symbol resolution references and bindings across compilation passes.
/// </summary>
internal sealed class ResolvedTree
{
    private readonly System.Threading.Lock gate = new();
    internal bool IsParallel;

    private readonly Dictionary<SyntaxNode, SymbolHandle> references = [];
    private readonly Dictionary<SyntaxNode, List<SymbolHandle>> secondaryReferences = [];
    private readonly Dictionary<MemberAccessExpression, SymbolHandle> arrowOperatorReferences = [];
    private readonly Dictionary<MemberAccessExpression, List<ArrowHopInfo>> arrowOperatorHops = [];
    private readonly Dictionary<MemberAccessExpression, TypeRef> arrowTargetTypes = [];
    private readonly Dictionary<SyntaxNode, SymbolHandle> allocationOperatorReferences = [];
    private readonly Dictionary<SyntaxNode, TraitConformance> conformances = [];
    private readonly Dictionary<TypeSyntax, TypeRef> resolvedTypes = [];
    private readonly Dictionary<MemberAccessExpression, int> tupleElementAccesses = [];
    private readonly Dictionary<PackIndexExpression, (FieldSymbol Field, int? ConcreteIndex, SymbolHandle? IndexParamHandle)> packIndexAccesses = [];
    private readonly Dictionary<SyntaxNode, (FunctionSymbol Method, bool IsSetter, TypeRef ValueType)> genericIndexOperators = [];
    private readonly Dictionary<IndexExpression, List<TypeRef>> indexCallTypeArguments = [];
    private readonly Dictionary<IfExpression, bool> constIfBranchDecisions = [];
    private readonly Dictionary<ForExpression, IReadOnlyList<ConstantValue>> constForElements = [];
    private readonly Dictionary<ForExpression, ForLoopLoweringInfo> forLoopInfos = [];
    private readonly Dictionary<RangePattern, (SymbolHandle GeMethod, SymbolHandle HiMethod)> rangePatternOps = [];
    private readonly Dictionary<IsExpression, IsCheckInfo> isCheckInfos = [];
    private readonly HashSet<Expression> whenInitOnlyCoercions = [];

    /// <summary>Records resolved <c>&gt;=</c> and <c>&lt;=</c>/<c>&lt;</c> operator methods for a range pattern.</summary>
    public void SetRangePatternOps(RangePattern rangePattern, SymbolHandle geMethod, SymbolHandle hiMethod)
    {
        if (IsParallel) { lock (gate) rangePatternOps[rangePattern] = (geMethod, hiMethod); return; }
        rangePatternOps[rangePattern] = (geMethod, hiMethod);
    }

    /// <summary>Attempts to retrieve resolved <c>&gt;=</c> and <c>&lt;=</c>/<c>&lt;</c> operator methods for a range pattern.</summary>
    public bool TryGetRangePatternOps(RangePattern rangePattern, out (SymbolHandle GeMethod, SymbolHandle HiMethod) ops)
    {
        if (IsParallel) { lock (gate) return rangePatternOps.TryGetValue(rangePattern, out ops); }
        return rangePatternOps.TryGetValue(rangePattern, out ops);
    }

    /// <summary>Resolved semantic and lowering info for an <c>is</c> expression.</summary>
    internal sealed record IsCheckInfo(
        TypeRef TargetType,
        bool? StaticResult,
        TypeRef BindingType,
        SymbolHandle BindingHandle = default,
        SymbolHandle MetadataFieldHandle = default,
        bool IsDerefValueBinding = false,
        bool KeepFatMetadata = false);

    public void SetIsCheckInfo(IsExpression isExpr, IsCheckInfo info)
    {
        if (IsParallel) { lock (gate) isCheckInfos[isExpr] = info; return; }
        isCheckInfos[isExpr] = info;
    }

    public bool TryGetIsCheckInfo(IsExpression isExpr, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IsCheckInfo? info)
    {
        if (IsParallel) { lock (gate) return isCheckInfos.TryGetValue(isExpr, out info); }
        return isCheckInfos.TryGetValue(isExpr, out info);
    }

    /// <summary>Resolved lowering metadata for a runtime <c>for</c> loop over <c>Iterable</c>/<c>Iterator</c>.</summary>
    internal sealed record ForLoopLoweringInfo(
        SymbolHandle IterateMethod,
        SymbolHandle NextMethod,
        TypeRef IteratorType,
        TypeRef ItemType,
        IReadOnlyList<TypeRef>? IterateTypeArgs = null,
        IReadOnlyList<TypeRef>? NextTypeArgs = null);

    /// <summary>Pre-sizes core binding dictionaries to avoid repeated resize copies on large projects.</summary>
    internal void EnsureCapacity(int estimatedNodes)
    {
        if (estimatedNodes <= 0)
            return;
        references.EnsureCapacity(estimatedNodes);
        resolvedTypes.EnsureCapacity(estimatedNodes / 2);
    }

    /// <summary>Records resolved <c>Iterable</c>/<c>Iterator</c> dispatch metadata for a runtime <c>for</c> loop.</summary>
    public void SetForLoopInfo(ForExpression forExpr, ForLoopLoweringInfo info)
    {
        if (IsParallel) { lock (gate) forLoopInfos[forExpr] = info; return; }
        forLoopInfos[forExpr] = info;
    }

    /// <summary>Attempts to retrieve resolved <c>Iterable</c>/<c>Iterator</c> dispatch metadata for a runtime <c>for</c> loop.</summary>
    public bool TryGetForLoopInfo(ForExpression forExpr, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ForLoopLoweringInfo? info)
    {
        if (IsParallel) { lock (gate) return forLoopInfos.TryGetValue(forExpr, out info); }
        return forLoopInfos.TryGetValue(forExpr, out info);
    }

    /// <summary> Gets all syntax-to-symbol bindings registered in this tree. </summary>
    public IReadOnlyDictionary<SyntaxNode, SymbolHandle> References => references;

    /// <summary> Gets supplemental operator/cast/syntax-type symbol bindings per AST node. </summary>
    public IReadOnlyDictionary<SyntaxNode, List<SymbolHandle>> SecondaryReferences => secondaryReferences;

    /// <summary> Gets all <c>-&gt;</c> indirect member access operator bindings mapped to their resolved <c>Arrow</c> method. </summary>
    public IReadOnlyDictionary<MemberAccessExpression, SymbolHandle> ArrowOperatorReferences => arrowOperatorReferences;

    /// <summary> Gets all allocation operator (<c>New</c>) bindings registered on object creation nodes. </summary>
    public IReadOnlyDictionary<SyntaxNode, SymbolHandle> AllocationOperatorReferences => allocationOperatorReferences;

    /// <summary> Gets all syntax-to-conformance bindings registered in this tree. </summary>
    public IReadOnlyDictionary<SyntaxNode, TraitConformance> Conformances => conformances;

    /// <summary> Gets all resolved type syntax annotations mapped to their semantic <see cref="TypeRef"/>. </summary>
    public IReadOnlyDictionary<TypeSyntax, TypeRef> ResolvedTypes => resolvedTypes;

    internal System.Action<SyntaxNode, SymbolHandle>? OnReferenceAdded;

    /// <summary> Records the 0-based element index accessed by a tuple member lookup (<c>.item1</c> or named field). </summary>
    public void AddTupleElementAccess(MemberAccessExpression access, int elementIndex)
    {
        if (IsParallel) { lock (gate) tupleElementAccesses[access] = elementIndex; return; }
        tupleElementAccesses[access] = elementIndex;
    }

    /// <summary> Attempts to retrieve the 0-based tuple element index accessed by <paramref name="access"/>. </summary>
    public bool TryGetTupleElementAccess(MemberAccessExpression access, out int elementIndex)
    {
        if (IsParallel) { lock (gate) return tupleElementAccesses.TryGetValue(access, out elementIndex); }
        return tupleElementAccesses.TryGetValue(access, out elementIndex);
    }

    /// <summary> Records resolved variadic field pack indexing metadata (<c>expr.item...[N]</c>). </summary>
    public void AddPackIndexAccess(PackIndexExpression expr, FieldSymbol field, int? concreteIndex, SymbolHandle? indexParamHandle)
    {
        if (IsParallel) { lock (gate) packIndexAccesses[expr] = (field, concreteIndex, indexParamHandle); return; }
        packIndexAccesses[expr] = (field, concreteIndex, indexParamHandle);
    }

    /// <summary> Attempts to retrieve resolved variadic field pack indexing metadata for <paramref name="expr"/>. </summary>
    public bool TryGetPackIndexAccess(PackIndexExpression expr, out (FieldSymbol Field, int? ConcreteIndex, SymbolHandle? IndexParamHandle) info)
    {
        if (IsParallel) { lock (gate) return packIndexAccesses.TryGetValue(expr, out info); }
        return packIndexAccesses.TryGetValue(expr, out info);
    }

    /// <summary> Records resolved generic type arguments for an overloaded <c>IndexerGetter</c> call. </summary>
    public void AddIndexCallTypeArguments(IndexExpression index, List<TypeRef> typeArgs)
    {
        if (IsParallel) { lock (gate) indexCallTypeArguments[index] = typeArgs; return; }
        indexCallTypeArguments[index] = typeArgs;
    }

    /// <summary> Attempts to retrieve resolved generic type arguments for an overloaded <c>IndexerGetter</c> call. </summary>
    public bool TryGetIndexCallTypeArguments(IndexExpression index, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<TypeRef>? typeArgs)
    {
        if (IsParallel) { lock (gate) return indexCallTypeArguments.TryGetValue(index, out typeArgs); }
        return indexCallTypeArguments.TryGetValue(index, out typeArgs);
    }

    /// <summary> Records the resolved <c>GenericGet</c>/<c>GenericGetMut</c>/<c>GenericSet</c> operator info for a postfix <c>&lt;...&gt;</c> expression. </summary>
    public void AddGenericIndexOperator(SyntaxNode site, FunctionSymbol method, bool isSetter, TypeRef valueType)
    {
        if (IsParallel) { lock (gate) genericIndexOperators[site] = (method, isSetter, valueType); return; }
        genericIndexOperators[site] = (method, isSetter, valueType);
    }

    /// <summary> Attempts to retrieve the resolved generic indexer operator info for <paramref name="site"/>. </summary>
    public bool TryGetGenericIndexOperator(SyntaxNode site, out (FunctionSymbol Method, bool IsSetter, TypeRef ValueType) info)
    {
        if (IsParallel) { lock (gate) return genericIndexOperators.TryGetValue(site, out info); }
        return genericIndexOperators.TryGetValue(site, out info);
    }

    /// <summary> Attempts to retrieve the resolved <c>GenericSet</c> operator info for <paramref name="site"/>. </summary>
    public bool TryGetGenericSetterMethod(SyntaxNode site, out (FunctionSymbol Method, TypeRef ValueType) info)
    {
        if (IsParallel)
        {
            lock (gate)
            {
                if (genericIndexOperators.TryGetValue(site, out var entry) && entry.IsSetter)
                {
                    info = (entry.Method, entry.ValueType);
                    return true;
                }
                info = default;
                return false;
            }
        }
        if (genericIndexOperators.TryGetValue(site, out var e) && e.IsSetter)
        {
            info = (e.Method, e.ValueType);
            return true;
        }
        info = default;
        return false;
    }

    /// <summary> Records the statically chosen branch (<see langword="true"/> = then, <see langword="false"/> = else) for a concrete <c>const if</c>. </summary>
    public void SetConstIfBranchDecision(IfExpression ifExpr, bool thenTaken)
    {
        if (IsParallel) { lock (gate) constIfBranchDecisions[ifExpr] = thenTaken; return; }
        constIfBranchDecisions[ifExpr] = thenTaken;
    }

    /// <summary> Attempts to retrieve the compile-time chosen branch for a concrete <c>const if</c>. </summary>
    public bool TryGetConstIfBranchDecision(IfExpression ifExpr, out bool thenTaken)
    {
        if (IsParallel) { lock (gate) return constIfBranchDecisions.TryGetValue(ifExpr, out thenTaken); }
        return constIfBranchDecisions.TryGetValue(ifExpr, out thenTaken);
    }

    /// <summary> Records the statically unrolled element sequence evaluated for a concrete <c>const for</c> loop. </summary>
    public void SetConstForElements(ForExpression forExpr, IReadOnlyList<ConstantValue> elements)
    {
        if (IsParallel) { lock (gate) constForElements[forExpr] = elements; return; }
        constForElements[forExpr] = elements;
    }

    /// <summary> Attempts to retrieve the statically unrolled elements recorded for a concrete <c>const for</c> loop. </summary>
    public bool TryGetConstForElements(ForExpression forExpr, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<ConstantValue>? elements)
    {
        if (IsParallel) { lock (gate) return constForElements.TryGetValue(forExpr, out elements); }
        return constForElements.TryGetValue(forExpr, out elements);
    }

    /// <summary> Associates an AST node with its resolved symbol handle. </summary>
    public void AddReference(SyntaxNode syntax, SymbolHandle symbol)
    {
        if (IsParallel)
        {
            lock (gate)
            {
                references[syntax] = symbol;
            }
            OnReferenceAdded?.Invoke(syntax, symbol);
            return;
        }
        references[syntax] = symbol;
        OnReferenceAdded?.Invoke(syntax, symbol);
    }

    /// <summary> Associates a supplemental symbol reference (e.g., implicit cast or syntax type intrinsic) with an AST node without overwriting its primary binding. </summary>
    public void AddSecondaryReference(SyntaxNode syntax, SymbolHandle symbol)
    {
        if (symbol == default)
            return;

        if (IsParallel)
        {
            lock (gate)
            {
                if (!secondaryReferences.TryGetValue(syntax, out var plist))
                {
                    plist = [];
                    secondaryReferences[syntax] = plist;
                }
                if (!plist.Contains(symbol))
                    plist.Add(symbol);
            }
            return;
        }

        if (!secondaryReferences.TryGetValue(syntax, out var list))
        {
            list = [];
            secondaryReferences[syntax] = list;
        }

        if (!list.Contains(symbol))
            list.Add(symbol);
    }

    /// <summary> Associates an object creation node with its resolved <c>New</c> operator symbol. </summary>
    public void AddAllocationOperatorReference(SyntaxNode syntax, SymbolHandle symbol)
    {
        if (IsParallel) { lock (gate) allocationOperatorReferences[syntax] = symbol; return; }
        allocationOperatorReferences[syntax] = symbol;
    }

    /// <summary> Associates an indirect member access node (<c>-&gt;</c> or auto-deref <c>.</c>) with its resolved <c>Arrow</c> method. </summary>
    public void AddArrowOperatorReference(MemberAccessExpression access, SymbolHandle symbol)
    {
        if (IsParallel) { lock (gate) arrowOperatorReferences[access] = symbol; return; }
        arrowOperatorReferences[access] = symbol;
    }

    /// <summary> Records all <c>Arrow</c>/<c>ArrowMut</c> hops and final raw target indirection type for <paramref name="access"/>. </summary>
    public void SetArrowOperatorHops(MemberAccessExpression access, IReadOnlyList<ArrowHopInfo> hops, TypeRef finalRawTargetType)
    {
        if (hops.Count == 0)
            return;

        if (IsParallel)
        {
            lock (gate)
            {
                arrowOperatorHops[access] = [.. hops];
                arrowTargetTypes[access] = finalRawTargetType;
                arrowOperatorReferences[access] = hops[^1].OperatorHandle;
            }
            return;
        }

        arrowOperatorHops[access] = [.. hops];
        arrowTargetTypes[access] = finalRawTargetType;
        arrowOperatorReferences[access] = hops[^1].OperatorHandle;
    }

    /// <summary> Removes any recorded indirect-member-access hops and target type metadata for <paramref name="access"/>. </summary>
    public void ClearArrowOperatorHops(MemberAccessExpression access)
    {
        if (IsParallel)
        {
            lock (gate)
            {
                arrowOperatorReferences.Remove(access);
                arrowOperatorHops.Remove(access);
                arrowTargetTypes.Remove(access);
            }
            return;
        }
        arrowOperatorReferences.Remove(access);
        arrowOperatorHops.Remove(access);
        arrowTargetTypes.Remove(access);
    }

    /// <summary> Attempts to retrieve the resolved <c>Arrow</c> method handle for a <c>-&gt;</c> or auto-deref <c>.</c> member access. </summary>
    public bool TryGetArrowOperatorReference(MemberAccessExpression access, out SymbolHandle symbol)
    {
        if (IsParallel) { lock (gate) return arrowOperatorReferences.TryGetValue(access, out symbol); }
        return arrowOperatorReferences.TryGetValue(access, out symbol);
    }

    /// <summary> Attempts to retrieve the ordered <c>Arrow</c>/<c>ArrowMut</c> hops traversed for <paramref name="access"/>. </summary>
    public bool TryGetArrowOperatorHops(MemberAccessExpression access, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<ArrowHopInfo>? hops)
    {
        if (IsParallel) { lock (gate) return arrowOperatorHops.TryGetValue(access, out hops); }
        return arrowOperatorHops.TryGetValue(access, out hops);
    }

    /// <summary> Attempts to retrieve the final raw indirection type returned by the last <c>Arrow</c>/<c>ArrowMut</c> hop on <paramref name="access"/>. </summary>
    public bool TryGetArrowTargetType(MemberAccessExpression access, out TypeRef targetType)
    {
        if (IsParallel) { lock (gate) return arrowTargetTypes.TryGetValue(access, out targetType); }
        return arrowTargetTypes.TryGetValue(access, out targetType);
    }

    /// <summary> Describes a single <c>Arrow</c> or <c>ArrowMut</c> dereference step on a member access expression. </summary>
    internal readonly record struct ArrowHopInfo(TypeRef WrapperType, SymbolHandle OperatorHandle, TypeRef RawReturnType);

    /// <summary> Attempts to retrieve the resolved allocation operator handle for an object creation node. </summary>
    public bool TryGetAllocationOperatorReference(SyntaxNode syntax, out SymbolHandle symbol)
    {
        if (IsParallel) { lock (gate) return allocationOperatorReferences.TryGetValue(syntax, out symbol); }
        return allocationOperatorReferences.TryGetValue(syntax, out symbol);
    }

    /// <summary> Attempts to retrieve the resolved symbol handle for a given AST node. </summary>
    public bool TryGetReference(SyntaxNode syntax, out SymbolHandle symbol)
    {
        if (IsParallel) { lock (gate) return references.TryGetValue(syntax, out symbol); }
        return references.TryGetValue(syntax, out symbol);
    }

    /// <summary> Associates an AST node (cast, call, return, or generic argument) with its selected trait conformance. </summary>
    public void AddConformance(SyntaxNode syntax, TraitConformance conformance)
    {
        if (IsParallel) { lock (gate) conformances[syntax] = conformance; return; }
        conformances[syntax] = conformance;
    }

    /// <summary> Attempts to retrieve the selected trait conformance for a given AST node. </summary>
    public bool TryGetConformance(SyntaxNode syntax, out TraitConformance? conformance)
    {
        if (IsParallel) { lock (gate) return conformances.TryGetValue(syntax, out conformance); }
        return conformances.TryGetValue(syntax, out conformance);
    }

    /// <summary> Associates a resolved <see cref="TypeSyntax"/> node with its semantic <see cref="TypeRef"/>. </summary>
    public void AddResolvedType(TypeSyntax syntax, TypeRef type, bool overwrite = true)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred)
            return;

        if (IsParallel)
        {
            lock (gate)
            {
                if (overwrite || !resolvedTypes.ContainsKey(syntax))
                    resolvedTypes[syntax] = type;
            }
            return;
        }

        if (overwrite || !resolvedTypes.ContainsKey(syntax))
            resolvedTypes[syntax] = type;
    }

    /// <summary> Attempts to retrieve the resolved semantic <see cref="TypeRef"/> for a <see cref="TypeSyntax"/> node. </summary>
    public bool TryGetResolvedType(TypeSyntax syntax, out TypeRef type)
    {
        if (IsParallel) { lock (gate) return resolvedTypes.TryGetValue(syntax, out type); }
        return resolvedTypes.TryGetValue(syntax, out type);
    }

    /// <summary> Removes the symbol reference associated with an AST node. </summary>
    public void RemoveReference(SyntaxNode syntax)
    {
        if (IsParallel)
        {
            lock (gate)
                RemoveReferenceCore(syntax);
            return;
        }
        RemoveReferenceCore(syntax);
    }

    private void RemoveReferenceCore(SyntaxNode syntax)
    {
        references.Remove(syntax);
        secondaryReferences.Remove(syntax);
        if (syntax is MemberAccessExpression ma)
        {
            arrowOperatorReferences.Remove(ma);
            arrowOperatorHops.Remove(ma);
            arrowTargetTypes.Remove(ma);
        }
        allocationOperatorReferences.Remove(syntax);
        conformances.Remove(syntax);
    }

    /// <summary>Describes a symbol captured by a lambda closure, including mutability and move semantics.</summary>
    public sealed record LambdaCaptureInfo(Symbol Symbol, bool IsMutable, bool IsMove = false);
    /// <summary>Records a resolved lambda expression alongside its lexical scope and enclosing callable handle.</summary>
    public sealed record LambdaAnalysisEntry(LambdaExpression Lambda, Scope Scope, SymbolHandle ContainingFunction);
    /// <summary>Records metadata for a bound instance-method closure synthesized from a member access expression.</summary>
    public sealed record BoundMethodClosureInfo(FunctionSymbol Method, ReceiverKind ReceiverKind, TypeRef ReceiverType, SymbolHandle ClosureTypeHandle);
    /// <summary>Tracks an inherited method specialized against a derived receiver's effective <c>Self</c> type.</summary>
    public sealed record InheritedMethodSpecialization(FunctionSymbol Method, TypeRef EffectiveSelfType);
    /// <summary>Records an expanded declarative, literal, or procedural macro invocation site preserved for tooling and navigation.</summary>
    public sealed record MacroInvocationSite(
        Maho.Text.TextSpan Span,
        string MacroName,
        MacroDeclaration? MacroSyntax,
        LiteralMacroDeclaration? LiteralMacroSyntax,
        bool IsLiteralSuffix = false,
        ProcMacroDeclaration? ProcMacroSyntax = null);

    private readonly Dictionary<LambdaExpression, List<LambdaCaptureInfo>> lambdaCaptures = new();
    private readonly Dictionary<LambdaExpression, TypeRef> lambdaClosureTypes = new();
    private readonly Dictionary<MemberAccessExpression, BoundMethodClosureInfo> boundMethodClosures = new();
    private readonly Dictionary<MemberAccessExpression, InheritedMethodSpecialization> inheritedMethodSpecializations = new();
    private readonly HashSet<MemberAccessExpression> boundMethodCalls = [];
    private readonly HashSet<CallExpression> unboundTypeMethodCalls = [];
    private readonly List<LambdaAnalysisEntry> resolvedLambdas = [];
    private readonly HashSet<LambdaExpression> resolvedLambdaSet = new();

    public IReadOnlyList<LambdaAnalysisEntry> ResolvedLambdas => resolvedLambdas;

    /// <summary> Records a resolved lambda expression with its enclosing scope and containing function for closure analysis. </summary>
    public void AddResolvedLambda(LambdaExpression lambda, Scope scope, SymbolHandle containingFunction)
    {
        if (IsParallel)
        {
            lock (gate)
            {
                if (resolvedLambdaSet.Add(lambda))
                    resolvedLambdas.Add(new LambdaAnalysisEntry(lambda, scope, containingFunction));
            }
            return;
        }
        if (resolvedLambdaSet.Add(lambda))
            resolvedLambdas.Add(new LambdaAnalysisEntry(lambda, scope, containingFunction));
    }

    /// <summary> Stores the resolved capture list for a lambda expression. </summary>
    public void SetLambdaCaptures(LambdaExpression lambda, List<LambdaCaptureInfo> captures)
    {
        if (IsParallel) { lock (gate) lambdaCaptures[lambda] = captures; return; }
        lambdaCaptures[lambda] = captures;
    }

    /// <summary> Attempts to retrieve the resolved capture list for a lambda expression. </summary>
    public bool TryGetLambdaCaptures(LambdaExpression lambda, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<LambdaCaptureInfo>? captures)
    {
        if (IsParallel) { lock (gate) return lambdaCaptures.TryGetValue(lambda, out captures); }
        return lambdaCaptures.TryGetValue(lambda, out captures);
    }

    /// <summary> Associates a lambda expression with its synthesized anonymous closure type. </summary>
    public void SetLambdaClosureType(LambdaExpression lambda, TypeRef closureType)
    {
        if (IsParallel) { lock (gate) lambdaClosureTypes[lambda] = closureType; return; }
        lambdaClosureTypes[lambda] = closureType;
    }

    /// <summary> Attempts to retrieve the synthesized closure type for a lambda expression. </summary>
    public bool TryGetLambdaClosureType(LambdaExpression lambda, out TypeRef closureType)
    {
        if (IsParallel) { lock (gate) return lambdaClosureTypes.TryGetValue(lambda, out closureType); }
        return lambdaClosureTypes.TryGetValue(lambda, out closureType);
    }

    /// <summary> Associates a bound method reference expression with its closure-lowering descriptor. </summary>
    public void SetBoundMethodClosure(MemberAccessExpression access, BoundMethodClosureInfo info)
    {
        if (IsParallel) { lock (gate) boundMethodClosures[access] = info; return; }
        boundMethodClosures[access] = info;
    }

    /// <summary> Attempts to retrieve the bound-method closure descriptor for a member access expression. </summary>
    public bool TryGetBoundMethodClosure(MemberAccessExpression access, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BoundMethodClosureInfo? info)
    {
        if (IsParallel) { lock (gate) return boundMethodClosures.TryGetValue(access, out info); }
        return boundMethodClosures.TryGetValue(access, out info);
    }

    /// <summary> Records specialization info for an inherited <c>derived Self</c> method accessed through a subclass. </summary>
    public void SetInheritedMethodSpecialization(MemberAccessExpression access, InheritedMethodSpecialization spec)
    {
        if (IsParallel) { lock (gate) inheritedMethodSpecializations[access] = spec; return; }
        inheritedMethodSpecializations[access] = spec;
    }

    /// <summary> Attempts to retrieve inherited <c>derived Self</c> specialization info for a member access expression. </summary>
    public bool TryGetInheritedMethodSpecialization(MemberAccessExpression access, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InheritedMethodSpecialization? spec)
    {
        if (IsParallel) { lock (gate) return inheritedMethodSpecializations.TryGetValue(access, out spec); }
        return inheritedMethodSpecializations.TryGetValue(access, out spec);
    }

    /// <summary> Marks a member access expression as a direct bound method call site (not an escaping method value). </summary>
    public void MarkBoundMethodCall(MemberAccessExpression access)
    {
        if (IsParallel) { lock (gate) boundMethodCalls.Add(access); return; }
        boundMethodCalls.Add(access);
    }

    /// <summary> Returns <see langword="true"/> if the member access expression is directly invoked as a bound method call. </summary>
    public bool IsBoundMethodCall(MemberAccessExpression access)
    {
        if (IsParallel) { lock (gate) return boundMethodCalls.Contains(access); }
        return boundMethodCalls.Contains(access);
    }

    /// <summary> Marks a call expression as invoking an unbound type-qualified method (e.g. <c>Type.Method(obj, ...)</c>). </summary>
    public void MarkUnboundTypeMethodCall(CallExpression call)
    {
        if (IsParallel) { lock (gate) unboundTypeMethodCalls.Add(call); return; }
        unboundTypeMethodCalls.Add(call);
    }

    /// <summary> Returns <see langword="true"/> if the call expression invokes an unbound type-qualified method. </summary>
    public bool IsUnboundTypeMethodCall(CallExpression call)
    {
        if (IsParallel) { lock (gate) return unboundTypeMethodCalls.Contains(call); }
        return unboundTypeMethodCalls.Contains(call);
    }

    /// <summary> Removes all resolved bindings whose syntax node originates from <paramref name="source"/> within <paramref name="bodySpan"/>. </summary>
    public void RemoveInSpan(Maho.Text.SourceText source, Maho.Text.TextSpan bodySpan)
    {
        RemoveWhere(references, source, bodySpan);
        RemoveWhere(secondaryReferences, source, bodySpan);
        RemoveWhere(arrowOperatorReferences, source, bodySpan);
        RemoveWhere(arrowOperatorHops, source, bodySpan);
        RemoveWhere(arrowTargetTypes, source, bodySpan);
        RemoveWhere(allocationOperatorReferences, source, bodySpan);
        RemoveWhere(conformances, source, bodySpan);
        RemoveWhere(resolvedTypes, source, bodySpan);
        RemoveWhere(tupleElementAccesses, source, bodySpan);
        RemoveWhere(packIndexAccesses, source, bodySpan);
        RemoveWhere(genericIndexOperators, source, bodySpan);
        RemoveWhere(constIfBranchDecisions, source, bodySpan);
        RemoveWhere(constForElements, source, bodySpan);
        RemoveWhere(inheritedMethodSpecializations, source, bodySpan);
        RemoveSetWhere(boundMethodCalls, source, bodySpan);
        RemoveSetWhere(unboundTypeMethodCalls, source, bodySpan);
    }

    private static bool IsInSpan(SyntaxNode node, Maho.Text.SourceText source, Maho.Text.TextSpan bodySpan) =>
        ReferenceEquals(node.GetSource(), source) &&
        node.GetSpan() is { } span &&
        span.Start >= bodySpan.Start &&
        span.End <= bodySpan.End;

    private static void RemoveWhere<TKey, TValue>(Dictionary<TKey, TValue> dict, Maho.Text.SourceText source, Maho.Text.TextSpan bodySpan)
        where TKey : SyntaxNode
    {
        if (dict.Count == 0)
            return;

        List<TKey>? toRemove = null;
        foreach (var key in dict.Keys)
        {
            if (IsInSpan(key, source, bodySpan))
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                dict.Remove(key);
        }
    }

    private static void RemoveSetWhere<TKey>(HashSet<TKey> set, Maho.Text.SourceText source, Maho.Text.TextSpan bodySpan)
        where TKey : SyntaxNode
    {
        if (set.Count == 0)
            return;

        List<TKey>? toRemove = null;
        foreach (var key in set)
        {
            if (IsInSpan(key, source, bodySpan))
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                set.Remove(key);
        }
    }

    /// <summary> Clears all resolved syntax-to-symbol bindings. </summary>
    /// <summary>Marks an expression as subject to a <c>[WhenInitOnly]</c> implicit coercion requiring initialization proof in <c>MoveAnalysis</c>.</summary>
    public void MarkWhenInitOnlyCoercion(Expression expr)
    {
        if (IsParallel) { lock (gate) whenInitOnlyCoercions.Add(expr); return; }
        whenInitOnlyCoercions.Add(expr);
    }

    /// <summary>Returns whether <paramref name="expr"/> requires a <c>[WhenInitOnly]</c> initialization proof.</summary>
    public bool RequiresWhenInitOnlyProof(Expression expr)
    {
        if (IsParallel) { lock (gate) return whenInitOnlyCoercions.Contains(expr); }
        return whenInitOnlyCoercions.Contains(expr);
    }

    public void Clear()
    {
        references.Clear();
        secondaryReferences.Clear();
        arrowOperatorReferences.Clear();
        arrowOperatorHops.Clear();
        arrowTargetTypes.Clear();
        allocationOperatorReferences.Clear();
        conformances.Clear();
        resolvedTypes.Clear();
        tupleElementAccesses.Clear();
        packIndexAccesses.Clear();
        genericIndexOperators.Clear();
        constIfBranchDecisions.Clear();
        constForElements.Clear();
        lambdaCaptures.Clear();
        lambdaClosureTypes.Clear();
        boundMethodClosures.Clear();
        inheritedMethodSpecializations.Clear();
        boundMethodCalls.Clear();
        unboundTypeMethodCalls.Clear();
        resolvedLambdas.Clear();
        resolvedLambdaSet.Clear();
        whenInitOnlyCoercions.Clear();
    }
}