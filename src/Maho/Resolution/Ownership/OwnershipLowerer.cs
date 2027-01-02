using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Lowers resolved source bodies into ordered storage operations.  This phase deliberately does
/// not perform diagnostics: a body remains useful to later analyses even if typing already found
/// source errors.
/// </summary>
internal sealed class OwnershipLowerer
{
    private readonly ResolutionContext context;
    private readonly OwnershipTypeClassifier ownership;
    private readonly Dictionary<SymbolPart, OwnershipBlock> labels = new(SymbolPart.NameOnlyComparer.Instance);
    // Safe alias/reference locals unwrap directly to their target referent place (`aliasReferents`).
    // Delegates and non-owning borrow-holding composites retain their own storage identity while
    // tracking captured/borrowed places separately in `borrowReferents` and `body.ReferentMap`.
    private readonly Dictionary<Symbol, Place> aliasReferents = [];
    private readonly Dictionary<Symbol, List<(Place Referent, BorrowKind Kind)>> borrowReferents = [];
    private readonly HashSet<SyntaxNode> returnLeafExpressions = [];
    private readonly Stack<List<Symbol>> scopes = [];
    private readonly Dictionary<VariableDeclaration, List<LocalVariableSymbol>> localsByDeclaration = [];
    private bool localsIndexPopulated;
    private OwnershipBody body = null!;
    private OwnershipBlock current = null!;
    private ParameterSymbol? receiverParameter;
    private int nextBlockId;

    private readonly List<LifetimeRef> retLifetimeScratch = [];
    private readonly List<LifetimeRef> paramLifetimeScratch = [];

    /// <summary>Records the borrowed referent places owned by <paramref name="owner"/> both locally and on the ownership body.</summary>
    private void SetKnownReferents(Symbol owner, List<(Place Referent, BorrowKind Kind)> referents, bool cloneList = true)
    {
        borrowReferents[owner] = referents;
        body.ReferentMap[owner] = cloneList ? [.. referents] : referents;
    }

    /// <summary>Removes any tracked alias and composite borrow referent mappings for <paramref name="owner"/>.</summary>
    private void ClearKnownReferents(Symbol owner)
    {
        aliasReferents.Remove(owner);
        borrowReferents.Remove(owner);
        body.ReferentMap.Remove(owner);
    }

    /// <summary>Initializes an ownership lowerer bound to <paramref name="context"/>.</summary>
    public OwnershipLowerer(ResolutionContext context, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
    }

    /// <summary>Allocates and registers a synthetic temporary storage root for materializing an rvalue borrow target.</summary>
    private Place CreateTemporaryPlace(Expression expression, TypeRef type, Scope scope)
    {
        var tempSym = new TemporaryStorageSymbol(scope, type);
        var place = new Place(tempSym);
        body.RegisterPlace(tempSym, type);
        return place;
    }

    /// <summary>
    /// Produces one fresh ownership CFG for a resolved callable body.
    /// </summary>
    /// <remarks>
    /// This resets all state that is callable-local: labels, safe-alias provenance, lexical scope
    /// frames, receiver identity, and block numbering. Parameters are modeled as already assigned;
    /// locals are modeled only when their declarations are encountered.
    /// </remarks>
    public OwnershipBody Lower(FunctionBody syntax, Scope scope, SymbolHandle containingSymbol)
    {
        BeginBodyLowering(containingSymbol);
        body.RootSyntax = syntax;
        BeginScope();
        RegisterParameters(containingSymbol);
        if (syntax is FunctionBlockBody block)
        {
            PredeclareLabels(block.Locals);
            LowerLocals(block.Locals, scope);
        }
        else if (syntax is FunctionLambdaBody lambda)
        {
            LowerLocal(lambda.Statement, scope);
        }

        EndScope();
        ConnectFallthroughToExit(current);
        return body;
    }

    /// <summary>
    /// Produces one fresh ownership CFG for a property getter or setter body using its synthesized
    /// receiver parameter when available.
    /// </summary>
    public OwnershipBody LowerPropertyAccessor(PropertySymbol property, PropertyAccessorDeclaration accessor, Scope scope)
    {
        var propHandle = ResolutionContext.FindHandleInScope(property);
        BeginBodyLowering(propHandle);
        body.RootSyntax = accessor;
        BeginScope();

        SymbolHandle? recvHandle = accessor.Kind == PropertyAccessorKind.Set ? property.SetterReceiver : property.GetterReceiver;
        if (recvHandle is { } rh && context.GetParameterSymbol(rh) is { } recvParam)
        {
            receiverParameter = recvParam;
            body.RegisterPlace(recvParam, recvParam.Type);
            scopes.Peek().Add(recvParam);
            Emit(OwnershipStatementKind.StorageLive, new Place(recvParam), recvParam.Syntax?.GetSpan() ?? default, recvParam.Syntax?.GetSource());
            Emit(OwnershipStatementKind.Assign, new Place(recvParam), recvParam.Syntax?.GetSpan() ?? default, recvParam.Syntax?.GetSource());
        }

        if (accessor.Kind == PropertyAccessorKind.Set && property.SetterValueParameter is { } valH && context.GetParameterSymbol(valH) is { } valParam)
        {
            body.RegisterPlace(valParam, valParam.Type);
            scopes.Peek().Add(valParam);
            Emit(OwnershipStatementKind.StorageLive, new Place(valParam), default, null);
            Emit(OwnershipStatementKind.Assign, new Place(valParam), default, null);
        }

        if (accessor.Body is FunctionBlockBody block)
        {
            PredeclareLabels(block.Locals);
            LowerLocals(block.Locals, scope);
        }
        else if (accessor.Body is FunctionLambdaBody lambda)
        {
            LowerLocal(lambda.Statement, scope);
        }

        EndScope();
        ConnectFallthroughToExit(current);
        return body;
    }

    /// <summary>
    /// Produces one fresh ownership CFG for a global variable initializer expression so borrow,
    /// move, and lifetime checks apply uniformly at module scope.
    /// </summary>
    public OwnershipBody LowerGlobalInitializer(GlobalVariableSymbol global, Expression initializer, Scope scope)
    {
        var globalHandle = ResolutionContext.FindHandleInScope(global);
        BeginBodyLowering(globalHandle);
        body.RootSyntax = initializer;
        BeginScope();

        body.RegisterPlace(global, global.Type);
        scopes.Peek().Add(global);
        Emit(OwnershipStatementKind.StorageLive, new Place(global), global.Syntax?.GetSpan() ?? default, global.Syntax?.GetSource(), origin: global.Syntax);
        LowerValueForDestination(initializer, global.Type, scope);
        Emit(OwnershipStatementKind.Assign, new Place(global), global.Syntax?.GetSpan() ?? default, global.Syntax?.GetSource(), origin: global.Syntax);
        EmitOwnedReferentsAfterAssign(initializer, global, scope);

        EndScope();
        ConnectFallthroughToExit(current);
        return body;
    }

    /// <summary>
    /// Produces one fresh ownership CFG for a resolved lambda body so move, borrow, and return
    /// escape checks cover inline closures uniformly alongside named functions.
    /// </summary>
    public OwnershipBody LowerLambda(LambdaExpression lambda, Scope lambdaScope, SymbolHandle containingFunction)
    {
        BeginBodyLowering(containingFunction);
        BeginScope();

        foreach (var pSyntax in lambda.Parameters)
        {
            var paramPart = ResolutionContext.GetSymbolName(pSyntax.Identifier).Last;
            ParameterSymbol? paramSymbol = null;
            foreach (var entry in lambdaScope[paramPart])
            {
                if (entry.Symbol is ParameterSymbol ps)
                {
                    paramSymbol = ps;
                    break;
                }
            }
            if (paramSymbol is not null)
            {
                body.RegisterPlace(paramSymbol, paramSymbol.Type);
                scopes.Peek().Add(paramSymbol);
                Emit(OwnershipStatementKind.StorageLive, new Place(paramSymbol), pSyntax.GetSpan() ?? default, pSyntax.GetSource());
                Emit(OwnershipStatementKind.Assign, new Place(paramSymbol), pSyntax.GetSpan() ?? default, pSyntax.GetSource());
            }
        }

        if (context.ResolvedTree.TryGetLambdaCaptures(lambda, out var captures))
        {
            foreach (var cap in captures)
            {
                TypeRef capType = cap.Symbol switch
                {
                    LocalVariableSymbol lv => lv.Type,
                    ParameterSymbol pv => pv.Type,
                    _ => TypeRef.Unresolved
                };
                if (!capType.IsUnresolved && !body.PlaceTypes.ContainsKey(cap.Symbol))
                {
                    body.RegisterPlace(cap.Symbol, capType);
                    Emit(OwnershipStatementKind.StorageLive, new Place(cap.Symbol), GetSymbolSpan(cap.Symbol), GetSymbolSource(cap.Symbol));
                    Emit(OwnershipStatementKind.Assign, new Place(cap.Symbol), GetSymbolSpan(cap.Symbol), GetSymbolSource(cap.Symbol));
                }
            }
        }

        if (lambda.Body is BlockExpression blockBody)
        {
            body.RootSyntax = blockBody;
            var innerScope = context.GetSyntaxScope(blockBody, lambdaScope);
            PredeclareLabels(blockBody.Locals);
            LowerLocals(blockBody.Locals, innerScope);
            if (blockBody.FinalExpression is { } finalExpr)
                LowerValue(finalExpr, innerScope);
            EndScope();
        }
        else
        {
            body.RootSyntax = lambda.Body;
            LowerValue(lambda.Body, lambdaScope);
            EmitBorrowOriginsForExpression(lambda.Body, lambdaScope, lambda.Body);
            EndScope();
            current.Terminator = OwnershipTerminator.Return(lambda.Body);
            current.AddSuccessor(body.Exit);
            current = AddBlock();
        }

        ConnectFallthroughToExit(current);
        return body;
    }

    /// <summary>Resets per-body lowering state and creates fresh entry and exit CFG blocks.</summary>
    private void BeginBodyLowering(SymbolHandle containingSymbol)
    {
        labels.Clear();
        aliasReferents.Clear();
        borrowReferents.Clear();
        returnLeafExpressions.Clear();
        scopes.Clear();
        localsByDeclaration.Clear();
        localsIndexPopulated = false;
        receiverParameter = null;
        nextBlockId = 0;

        var entry = NewBlock();
        var exit = NewBlock();
        body = new OwnershipBody(containingSymbol, entry, exit);
        body.Blocks.Add(entry);
        body.Blocks.Add(exit);
        current = entry;
        IndexLocalsForBody(containingSymbol);
    }

    private void IndexLocalsForBody(SymbolHandle containingSymbol)
    {
        void AddLocal(LocalVariableSymbol local)
        {
            if (local.Syntax is not { } decl)
                return;
            if (!localsByDeclaration.TryGetValue(decl, out var list))
            {
                list = [];
                localsByDeclaration[decl] = list;
            }
            list.Add(local);
        }

        switch (context.GetSymbol(containingSymbol))
        {
            case FunctionSymbol fn:
                for (int i = 0; i < fn.LocalVariables.Count; i++)
                    AddLocal(fn.LocalVariables[i]);
                localsIndexPopulated = true;
                break;
            case ProcMacroSymbol pm:
                for (int i = 0; i < pm.LocalVariables.Count; i++)
                    AddLocal(pm.LocalVariables[i]);
                localsIndexPopulated = true;
                break;
            case PropertySymbol prop:
                for (int i = 0; i < prop.GetterLocalVariables.Count; i++)
                    if (context.GetSymbol(prop.GetterLocalVariables[i]) is LocalVariableSymbol gv)
                        AddLocal(gv);
                for (int i = 0; i < prop.SetterLocalVariables.Count; i++)
                    if (context.GetSymbol(prop.SetterLocalVariables[i]) is LocalVariableSymbol sv)
                        AddLocal(sv);
                localsIndexPopulated = true;
                break;
        }
    }

    /// <summary>Instantiates a new detached <see cref="OwnershipBlock"/> with the next sequential block ID.</summary>
    private OwnershipBlock NewBlock() => new(nextBlockId++);

    /// <summary>Creates a new <see cref="OwnershipBlock"/> and appends it to the current body's block list.</summary>
    private OwnershipBlock AddBlock()
    {
        var block = NewBlock();
        body.Blocks.Add(block);
        return block;
    }

    /// <summary>
    /// Makes every declared parameter a root place and initializes it at CFG entry.
    /// </summary>
    /// <remarks>
    /// Callers cannot enter a callable without providing its parameters, so each parameter gets a
    /// <c>StorageLive</c> followed by <c>Assign</c>. The explicit receiver is retained separately
    /// so source <c>this</c> resolves to this exact storage symbol rather than a synthetic pointer.
    /// </remarks>
    private void RegisterParameters(SymbolHandle containingSymbol)
    {
        IReadOnlyList<SymbolHandle> parameters = context.GetSymbol(containingSymbol) switch
        {
            FunctionSymbol function => function.Parameters,
            _ => []
        };

        foreach (var handle in parameters)
        {
            if (context.GetParameterSymbol(handle) is not { } parameter)
                continue;

            if (parameter.IsReceiver)
                receiverParameter = parameter;

            bool isOutParam = IsOutType(parameter.Type) ||
                parameter.ReceiverKind is ReceiverKind.OutReference or ReceiverKind.OutAlias or ReceiverKind.OutManagedReference;
            body.RegisterPlace(parameter, parameter.Type);
            scopes.Peek().Add(parameter);
            Emit(OwnershipStatementKind.StorageLive, new Place(parameter), parameter.Syntax?.GetSpan() ?? default, parameter.Syntax?.GetSource());
            if (isOutParam)
                body.OutParameters.Add(parameter);
            else
                Emit(OwnershipStatementKind.Assign, new Place(parameter), parameter.Syntax?.GetSpan() ?? default, parameter.Syntax?.GetSource());
        }

        if (receiverParameter is not null &&
            body.OutParameters.Contains(receiverParameter) &&
            context.GetSymbol(containingSymbol) is FunctionSymbol { Syntax.Signature.BaseClause.Initializers: { Count: > 0 } baseInits })
        {
            for (int bi = 0; bi < baseInits.Count; bi++)
            {
                var baseInit = baseInits[bi];
                if (!context.ResolvedTree.TryGetResolvedType(baseInit.BaseType, out var baseType) ||
                    baseType.Handle is not { } baseHandle)
                    continue;
                var baseFields = OwnershipTypeClassifier.GetAllObjectFields(context, baseHandle);
                for (int fi = 0; fi < baseFields.Count; fi++)
                {
                    Emit(
                        OwnershipStatementKind.Assign,
                        new Place(receiverParameter).ProjectField(baseFields[fi]),
                        baseInit.GetSpan() ?? default,
                        baseInit.GetSource(),
                        origin: baseInit);
                }
            }
        }
    }

    internal static bool IsOutType(TypeRef type) => TypeRef.UnwrapDyn(type).SpecialType switch
    {
        ReferenceSemanticType { IsOut: true } => true,
        ManagedReferenceSemanticType { IsOut: true } => true,
        AliasSemanticType { IsOut: true } => true,
        _ => false
    };

    /// <summary>Allocates every label block before lowering statements so forward gotos can target it.</summary>
    private void PredeclareLabels(IReadOnlyList<Local> locals)
    {
        foreach (var local in locals)
        {
            if (local is LocalLabelStatement label)
                labels.TryAdd(new SymbolPart(label.Identifier), AddBlock());
        }
    }

    /// <summary>Lowers a sequence of local statements in source order.</summary>
    private void LowerLocals(IReadOnlyList<Local> locals, Scope scope)
    {
        foreach (var local in locals)
            LowerLocal(local, scope);
    }

    /// <summary>
    /// Lowers one statement-like local syntax node, splitting the current block at control-flow
    /// boundaries such as return, goto, and labels.
    /// </summary>
    private void LowerLocal(Local local, Scope scope)
    {
        switch (local)
        {
            case LocalConditionalDirectiveStatement condStmt:
            {
                var entry = current;
                var merge = AddBlock();
                bool hasElse = false;
                OwnershipBlock? firstBranch = null;
                foreach (var br in condStmt.Branches)
                {
                    if (br.Condition is null)
                        hasElse = true;
                    Scope branchScope = context.GetSyntaxScope(br, scope);
                    var brEntry = AddBlock();
                    firstBranch ??= brEntry;
                    entry.AddSuccessor(brEntry);
                    current = brEntry;
                    BeginScope();
                    foreach (var inner in br.Statements)
                        LowerLocal(inner, branchScope);
                    EndScope();
                    ConnectFallthrough(current, merge);
                }
                if (!hasElse)
                    ConnectFallthrough(entry, merge);
                if (firstBranch is not null)
                    entry.Terminator = OwnershipTerminator.Branch(firstBranch);
                current = merge;
                break;
            }

            case LocalVariableDeclarationStatement declaration:
                LowerDeclaration(declaration.Declaration, scope);
                break;

            case LocalExpressionStatement expression:
                if (expression.Expression is IfExpression conditional)
                    LowerIf(conditional, scope);
                else if (expression.Expression is WhileExpression loop)
                    LowerWhile(loop, scope);
                else if (expression.Expression is ForExpression forExpr)
                    LowerFor(forExpr, scope);
                else if (expression.Expression is TryExpression tryExpr)
                    LowerTry(tryExpr, scope);
                else
                    LowerValue(expression.Expression, scope);
                break;

            case LocalYieldStatement yieldStmt:
                if (yieldStmt.Expression is not null)
                    LowerValue(yieldStmt.Expression, scope);
                break;

            case LocalReturnStatement returned:
                if (returned.Statement.Expression is { } value)
                {
                    LowerReturnValue(value, scope);
                    EmitBorrowOriginsForExpression(value, scope, value);
                }
                ExitAllScopes();
                current.Terminator = OwnershipTerminator.Return(returned.Statement.Expression);
                current.AddSuccessor(body.Exit);
                current = AddBlock();
                break;

            case LocalThrowStatement thrown:
                if (thrown.Statement.Expression is { } thrownVal)
                {
                    LowerValue(thrownVal, scope);
                    EmitBorrowOriginsForExpression(thrownVal, scope, thrownVal);
                }
                ExitAllScopes();
                current.Terminator = OwnershipTerminator.Throw(thrown.Statement.Expression);
                current.AddSuccessor(body.Exit);
                current = AddBlock();
                break;

            case LocalGotoStatement jump:
                if (labels.TryGetValue(new SymbolPart(jump.Identifier), out var target))
                {
                    current.Terminator = OwnershipTerminator.Branch(target);
                    current.AddSuccessor(target);
                }
                current = AddBlock();
                break;

            case LocalLabelStatement label when labels.TryGetValue(new SymbolPart(label.Identifier), out var tgt):
                ConnectFallthrough(current, tgt);
                current = tgt;
                break;
        }
    }

    /// <summary>
    /// Adds storage for a local declaration and lowers its initializer.
    /// </summary>
    /// <remarks>
    /// A safe alias/reference initializer is special: the alias handle is assigned first and then
    /// its named loan begins. That ordering is required for non-lexical liveness to regard the loan
    /// as live only after the declaration has completed.
    /// </remarks>
    private void LowerDeclaration(VariableDeclaration declaration, Scope scope)
    {
        foreach (var local in GetDeclaredLocals(declaration))
        {
            var place = new Place(local);
            body.RegisterPlace(local, local.Type);
            scopes.Peek().Add(local);
            Emit(OwnershipStatementKind.StorageLive, place, declaration.GetSpan() ?? default, declaration.GetSource(), origin: declaration);
        }

        if (declaration.Declarator.Initializer?.Initializer is { } initializer)
        {
            foreach (var local in GetDeclaredLocals(declaration))
            {
                if (TryGetDeclarationBorrow(initializer, scope, local.Type, out var borrowed, out var borrowKind))
                {
                    // The binding is initialized before its named loan becomes live.  This keeps
                    // holder liveness precise: the loan begins at the declaration's completed
                    // program point and ends after the holder's last use.
                    EmitBorrowedBindingWithInnerReferents(
                        initializer,
                        borrowed,
                        borrowKind,
                        local,
                        declaration.GetSource(),
                        declaration.Declarator.Identifier.GetSpan() ?? default,
                        scope,
                        emitAssignBeforeBorrow: true);
                }
                else
                {
                    LowerValueForDestination(initializer, local.Type, scope);
                    Emit(OwnershipStatementKind.Assign, new Place(local), declaration.Declarator.Identifier.GetSpan() ?? default, declaration.GetSource(), origin: declaration);
                    EmitOwnedReferentsAfterAssign(initializer, local, scope);
                }
            }
        }
    }

    private bool ImplementsPureDeref(TypeRef type)
    {
        if (!context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.PureDeref, out var pureH))
            return false;
        var solver = new Inference.TraitSolver(context);
        return solver.ProvePositive(type, pureH) == Inference.TraitSolveStatus.Satisfied;
    }

    /// <summary>Returns all <see cref="LocalVariableSymbol"/> instances bound to <paramref name="declaration"/> in O(1).</summary>
    private IReadOnlyList<LocalVariableSymbol> GetDeclaredLocals(VariableDeclaration declaration)
    {
        if (localsByDeclaration.TryGetValue(declaration, out var list))
            return list;

        if (localsIndexPopulated)
            return [];

        List<LocalVariableSymbol>? found = null;
        foreach (var local in context.LocalVariableSymbols)
        {
            if (ReferenceEquals(local.Syntax, declaration))
                (found ??= []).Add(local);
        }
        return found ?? (IReadOnlyList<LocalVariableSymbol>)[];
    }

    /// <summary>
    /// Recognizes declaration forms that create a persistent safe loan instead of consuming an
    /// initializer as a value.
    /// </summary>
    /// <remarks>
    /// Alias declarations borrow an existing place directly. Reference declarations must spell
    /// address-of. Unsafe aliases and raw pointers deliberately do not enter safe-loan analysis.
    /// </remarks>
    private bool TryGetDeclarationBorrow(Expression initializer, Scope scope, TypeRef targetType, out Place borrowed, out BorrowKind borrowKind)
    {
        borrowed = default;
        borrowKind = BorrowKind.Shared;

        var unwrappedTarget = TypeRef.UnwrapDyn(targetType);
        if (unwrappedTarget.SpecialType is AliasSemanticType { IsUnsafe: false } alias)
        {
            if (IsStaticStorageExpression(initializer))
                return false;

            if (TryGetPlace(initializer, scope, out borrowed))
            {
                borrowKind = alias.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared;
                return true;
            }
            if (IsTemporaryExpression(initializer))
            {
                borrowed = CreateTemporaryPlace(initializer, context.GetRequiredExpressionType(initializer), scope);
                borrowKind = alias.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared;
                return true;
            }
            return false;
        }

        if (unwrappedTarget.SpecialType is ReferenceSemanticType reference && initializer is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } address)
        {
            if (TryGetPlace(address.Operand, scope, out borrowed))
            {
                borrowKind = reference.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared;
                return true;
            }
            if (IsTemporaryExpression(address.Operand))
            {
                borrowed = CreateTemporaryPlace(address.Operand, context.GetRequiredExpressionType(address.Operand), scope);
                borrowKind = reference.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared;
                return true;
            }
            return false;
        }

        return false;
    }

    /// <summary>
    /// Emits storage initialization (when borrowing a temporary), optional pre-borrow assignment, and
    /// <see cref="OwnershipStatementKind.Borrow"/> statements for <paramref name="loanOwner"/> and any inner captured referents.
    /// </summary>
    private void EmitBorrowedBindingWithInnerReferents(
        Expression sourceExpr,
        Place borrowed,
        BorrowKind borrowKind,
        Symbol loanOwner,
        SourceText? assignSource,
        TextSpan assignSpan,
        Scope scope,
        bool emitAssignBeforeBorrow)
    {
        borrowed = ResolveKnownReferent(borrowed);
        List<(Place Referent, BorrowKind Kind)> innerRefs = [];
        bool hasTemporaryAddress = sourceExpr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addr &&
                                   !TryGetPlace(addr.Operand, scope, out _);
        if (hasTemporaryAddress && sourceExpr is UnaryExpression addrUnary)
        {
            var tempSpan = addrUnary.Operand.GetSpan() ?? default;
            var tempSource = addrUnary.Operand.GetSource();
            Emit(OwnershipStatementKind.StorageLive, borrowed, tempSpan, tempSource, origin: sourceExpr);
            LowerValue(addrUnary.Operand, scope);
            Emit(OwnershipStatementKind.Assign, borrowed, tempSpan, tempSource, origin: sourceExpr);
            TryCollectSafeBorrowReferents(addrUnary.Operand, scope, innerRefs);
        }
        else if (borrowed.Root is TemporaryStorageSymbol)
        {
            var tempSpan = sourceExpr.GetSpan() ?? default;
            var tempSource = sourceExpr.GetSource();
            Emit(OwnershipStatementKind.StorageLive, borrowed, tempSpan, tempSource, origin: sourceExpr);
            LowerValue(sourceExpr, scope);
            Emit(OwnershipStatementKind.Assign, borrowed, tempSpan, tempSource, origin: sourceExpr);
            TryCollectSafeBorrowReferents(sourceExpr, scope, innerRefs);
        }

        if (emitAssignBeforeBorrow)
            Emit(OwnershipStatementKind.Assign, new Place(loanOwner), assignSpan, assignSource, origin: sourceExpr);

        var span = sourceExpr.GetSpan() ?? default;
        var source = sourceExpr.GetSource();
        Emit(OwnershipStatementKind.Borrow, borrowed, span, source, borrowKind: borrowKind, loanOwner: loanOwner, origin: sourceExpr);
        aliasReferents[loanOwner] = borrowed;

        foreach (var (innerRef, innerKind) in innerRefs)
            Emit(OwnershipStatementKind.Borrow, ResolveKnownReferent(innerRef), span, source, borrowKind: innerKind, loanOwner: loanOwner, origin: sourceExpr);

        if (emitAssignBeforeBorrow)
            return;

        if (innerRefs.Count > 0)
        {
            var refs = new List<(Place, BorrowKind)>(1 + innerRefs.Count) { (borrowed, borrowKind) };
            for (int ri = 0; ri < innerRefs.Count; ri++)
                refs.Add((ResolveKnownReferent(innerRefs[ri].Referent), innerRefs[ri].Kind));
            SetKnownReferents(loanOwner, refs);
        }
        else
        {
            SetKnownReferents(loanOwner, [(borrowed, borrowKind)]);
        }
    }

    /// <summary>
    /// Determines whether <paramref name="expr"/> refers to static storage (<c>nameof</c>, unsuffixed string literals,
    /// <c>'static</c> suffixed strings, constants, immutable globals, or borrows thereof).
    /// </summary>
    private bool IsStaticStorageExpression(Expression expr)
    {
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        if (expr is NameofExpression)
            return true;

        if (expr is LiteralExpression lit)
        {
            if (lit.Literal.Kind == TokenKind.String)
                return true;
            if (lit.Literal.Kind == TokenKind.SuffixedString && context.GetExpressionType(lit) is { } litType)
                return HasOnlyStaticBorrows(litType);
            return false;
        }

        if (expr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addr)
        {
            Expression inner = addr.Operand;
            while (inner is ParenthesizedExpression p2)
                inner = p2.Expression;
            if (context.ResolvedTree.TryGetReference(inner, out var h))
            {
                var sym = context.GetSymbol(h);
                if (sym is ConstantSymbol || (sym is GlobalVariableSymbol g && !g.Flags.HasFlag(VariableFlags.Mut)))
                    return true;
            }
            return IsStaticStorageExpression(addr.Operand);
        }

        if (context.ResolvedTree.TryGetReference(expr, out var refH))
        {
            var sym = context.GetSymbol(refH);
            if (sym is ConstantSymbol || (sym is GlobalVariableSymbol g && !g.Flags.HasFlag(VariableFlags.Mut)))
                return true;
        }

        return false;
    }

    private static bool HasOnlyStaticBorrows(TypeRef type) =>
        ResolutionContext.HasOnlyExplicitStaticLifetimes(type);

    /// <summary>Determines whether <paramref name="expr"/> is an rvalue expression requiring temporary storage when borrowed.</summary>
    private static bool IsTemporaryExpression(Expression expr)
    {
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        return expr is LiteralExpression or BinaryExpression or CallExpression or TupleExpression or ObjectCreationExpression or DefaultExpression or LambdaExpression or MemberAccessExpression;
    }

    /// <summary>
    /// Follows safe-alias provenance to the original storage place for a reborrow.
    /// </summary>
    /// <remarks>
    /// Without this normalization, borrowing <c>first</c> in <c>&amp;T second = first</c> would
    /// incorrectly loan the alias handle's stack slot. The visited set also protects malformed or
    /// cyclic provenance from making lowering loop forever.
    /// </remarks>
    private Place ResolveKnownReferent(Place place)
    {
        var seen = new HashSet<Symbol>();
        while (seen.Add(place.Root) && aliasReferents.TryGetValue(place.Root, out var referent))
            place = new Place(referent.Root, [.. referent.Projections, .. place.Projections]);
        return place;
    }

    /// <summary>Builds then, else, and merge blocks for an if expression and lowers both arms.</summary>
    private void LowerIf(IfExpression expression, Scope scope)
    {
        if (expression.Declaration is not null)
            LowerDeclaration(expression.Declaration, scope);
        LowerValue(expression.Condition, scope);

        if (context.ResolvedTree.TryGetConstIfBranchDecision(expression, out bool constIfTaken))
        {
            if (constIfTaken)
                LowerBranchExpression(expression.ThenExpression, scope);
            else if (expression.ElseExpression is { } takenElse)
                LowerBranchExpression(takenElse.Expression, scope);
            return;
        }

        var thenBlock = AddBlock();
        var elseBlock = AddBlock();
        var merge = AddBlock();
        current.Terminator = OwnershipTerminator.Conditional(expression.Condition, thenBlock, elseBlock);
        current.AddSuccessor(thenBlock);
        current.AddSuccessor(elseBlock);

        current = thenBlock;
        LowerBranchExpression(expression.ThenExpression, scope);
        ConnectFallthrough(current, merge);

        current = elseBlock;
        if (expression.ElseExpression is { } otherwise)
            LowerBranchExpression(otherwise.Expression, scope);
        ConnectFallthrough(current, merge);

        current = merge;
    }

    /// <summary>
    /// Builds a loop header, body, and exit block, with the body fallthrough forming the back edge.
    /// </summary>
    private void LowerWhile(WhileExpression expression, Scope scope)
    {
        if (expression.Declaration is not null)
            LowerDeclaration(expression.Declaration, scope);

        var header = AddBlock();
        var loopBody = AddBlock();
        var exit = AddBlock();
        ConnectFallthrough(current, header);

        current = header;
        LowerValue(expression.Condition, scope);
        current.Terminator = OwnershipTerminator.Conditional(expression.Condition, loopBody, exit);
        current.AddSuccessor(loopBody);
        current.AddSuccessor(exit);

        current = loopBody;
        LowerBranchExpression(expression.Body, scope);
        ConnectFallthrough(current, header);
        current = exit;
    }

    /// <summary>Lowers a <c>for</c> loop by borrowing the collection across the header/body/exit blocks and releasing it after the loop.</summary>
    private void LowerFor(ForExpression expression, Scope scope)
    {
        var forScope = context.GetSyntaxScope(expression, scope);
        LowerPlaceEvaluation(expression.Collection, scope);

        Place? collectionBorrowPlace = null;
        var colSpan = expression.Collection.GetSpan() ?? expression.Keyword.Span;
        var colSource = expression.Collection.GetSource() ?? expression.GetSource();
        if (TryGetPlace(expression.Collection, scope, out var colPlace))
        {
            var resolvedColPlace = ResolveKnownReferent(colPlace);
            collectionBorrowPlace = CreateTemporaryPlace(expression.Collection, context.GetRequiredExpressionType(expression.Collection), forScope);
            Emit(OwnershipStatementKind.StorageLive, collectionBorrowPlace.Value, colSpan, colSource, origin: expression.Collection);
            Emit(OwnershipStatementKind.Assign, collectionBorrowPlace.Value, colSpan, colSource, origin: expression.Collection);
            Emit(OwnershipStatementKind.Borrow, resolvedColPlace, colSpan, colSource, borrowKind: BorrowKind.Shared, loanOwner: collectionBorrowPlace.Value.Root, origin: expression.Collection);
        }

        if (expression.Declaration is not null)
            LowerDeclaration(expression.Declaration, forScope);

        var header = AddBlock();
        var loopBody = AddBlock();
        var exit = AddBlock();
        ConnectFallthrough(current, header);

        current = header;
        current.Terminator = OwnershipTerminator.Conditional(expression.Collection, loopBody, exit);
        current.AddSuccessor(loopBody);
        current.AddSuccessor(exit);

        current = loopBody;
        if (expression.Declaration is not null)
        {
            foreach (var local in GetDeclaredLocals(expression.Declaration))
            {
                Emit(OwnershipStatementKind.Assign, new Place(local), expression.Declaration.GetSpan() ?? default, expression.GetSource(), origin: expression.Declaration);
            }
        }
        if (expression.VariableExpression is { } varExpr && TryGetPlace(varExpr, scope, out var place))
        {
            Emit(OwnershipStatementKind.Assign, place, varExpr.GetSpan() ?? default, varExpr.GetSource(), origin: varExpr);
        }

        LowerBranchExpression(expression.Body, forScope);
        ConnectFallthrough(current, header);
        current = exit;

        if (collectionBorrowPlace is { } cbPlace)
        {
            Emit(OwnershipStatementKind.Use, cbPlace, colSpan, colSource, OwnershipUseKind.Read, origin: expression.Collection);
            Emit(OwnershipStatementKind.StorageDead, cbPlace, colSpan, colSource, origin: expression.Collection);
        }
    }

    /// <summary>Lowers a <c>try</c>/<c>catch</c>/<c>finally</c> expression into CFG blocks with exception edges to each catch handler.</summary>
    private void LowerTry(TryExpression tryExpr, Scope scope)
    {
        var tryBlock = AddBlock();
        var mergeBlock = AddBlock();
        var finallyBlock = tryExpr.FinallyClause is not null ? AddBlock() : mergeBlock;

        ConnectFallthrough(current, tryBlock);
        current = tryBlock;

        LowerBranchExpression(tryExpr.TryBlock, scope);
        ConnectFallthrough(current, finallyBlock);

        foreach (var catchClause in tryExpr.CatchClauses)
        {
            var catchScope = context.GetSyntaxScope(catchClause, scope);
            var catchEntry = AddBlock();
            tryBlock.AddSuccessor(catchEntry);
            current = catchEntry;

            BeginScope();
            if (catchClause.VariableIdentifier is { } varId && varId.Value != "_")
            {
                var varPart = new SymbolPart(varId.Value);
                if (catchScope.SymbolsByName.TryGetValue(varPart, out var symList) && symList.Count > 0 && symList[0].Symbol is LocalVariableSymbol local)
                {
                    var place = new Place(local);
                    body.RegisterPlace(local, local.Type);
                    scopes.Peek().Add(local);
                    Emit(OwnershipStatementKind.StorageLive, place, varId.Span, catchClause.GetSource());
                    Emit(OwnershipStatementKind.Assign, place, varId.Span, catchClause.GetSource(), origin: catchClause);
                }
            }

            LowerBranchExpression(catchClause.Block, catchScope);
            EndScope();
            ConnectFallthrough(current, finallyBlock);
        }

        if (tryExpr.FinallyClause is { } finallyClause)
        {
            current = finallyBlock;
            LowerBranchExpression(finallyClause.Block, scope);
            ConnectFallthrough(current, mergeBlock);
        }

        current = mergeBlock;
    }

    /// <summary>
    /// Lowers an expression used as a control-flow branch, preserving block-local lexical scope
    /// when the branch is a block expression.
    /// </summary>
    private void LowerBranchExpression(Expression expression, Scope scope)
    {
        if (expression is ConstExpression constExpr)
            expression = constExpr.Body;

        if (expression is BlockExpression block)
        {
            var blockScope = context.GetSyntaxScope(block, scope);
            BeginScope();
            LowerLocals(block.Locals, blockScope);
            if (block.FinalExpression is { } final)
                LowerValue(final, blockScope);
            EndScope();
            return;
        }

        if (expression is IfExpression conditional)
        {
            LowerIf(conditional, scope);
            return;
        }

        if (expression is WhileExpression loop)
        {
            LowerWhile(loop, scope);
            return;
        }

        if (expression is ForExpression forExpr)
        {
            LowerFor(forExpr, scope);
            return;
        }

        if (expression is TryExpression tryExpr)
        {
            LowerTry(tryExpr, scope);
            return;
        }

        LowerValue(expression, scope);
    }

    /// <summary>
    /// Lowers evaluation effects of an expression in source order.
    /// </summary>
    /// <remarks>
    /// A recognized place becomes one Copy/Move/Read operation. Other expressions recursively
    /// lower only their ownership-relevant children; type resolution has already validated their
    /// operators and conversions.
    /// </remarks>
    private void LowerValue(Expression expression, Scope scope)
    {
        if (TryGetPlace(expression, scope, out var place))
        {
            var useKind = GetUseKind(expression, place);
            Emit(OwnershipStatementKind.Use, place, expression.GetSpan() ?? default, expression.GetSource(), useKind, origin: expression);
            return;
        }

        switch (expression)
        {
            case ParenthesizedExpression parenthesized:
                LowerValue(parenthesized.Expression, scope);
                break;

            case AssignmentExpression assignment:
                LowerAssignment(assignment, scope);
                break;

            case AsExpression asExpr:
                LowerValue(asExpr.Expression, scope);
                break;

            case IsExpression isExpr:
                LowerValue(isExpr.Expression, scope);
                break;

            case UnaryExpression unary when unary.OperatorToken.Kind == TokenKind.Ampersand:
                {
                    var uType = TypeRef.UnwrapDyn(context.GetRequiredExpressionType(unary)).SpecialType;
                    if (unary.IsOutAddressOf || uType is ReferenceSemanticType { IsOut: true } or AliasSemanticType { IsOut: true })
                        EmitEphemeralOutBorrow(unary.Operand, unary, scope);
                    else
                        EmitEphemeralBorrow(unary.Operand, unary, uType is ReferenceSemanticType { IsMutable: true }, scope);
                    break;
                }

            case UnaryExpression unary when unary.IsOutManagedReference:
                EmitEphemeralOutBorrow(unary.Operand, unary, scope);
                break;

            case UnaryExpression unary:
                LowerUnaryOperator(unary, scope);
                break;

            case FromEndExpression fromEnd:
                LowerValue(fromEnd.Operand, scope);
                break;

            case RangeExpression range:
                if (range.Start is not null) LowerValue(range.Start, scope);
                if (range.End is not null) LowerValue(range.End, scope);
                if (range.Step is not null) LowerValue(range.Step, scope);
                break;

            case BinaryExpression binary:
                LowerBinaryOperator(binary, scope);
                break;

            case CallExpression call:
                LowerCall(call, scope);
                break;

            case MemberAccessExpression member:
                if (context.ResolvedTree.TryGetBoundMethodClosure(member, out var boundInfo) &&
                    boundInfo.ReceiverKind == ReceiverKind.Value)
                {
                    LowerValueForDestination(member.Expression, boundInfo.ReceiverType, scope);
                }
                else
                {
                    LowerPlaceEvaluation(member.Expression, scope);
                }
                break;

            case LambdaExpression lambda:
                if (context.ResolvedTree.TryGetLambdaCaptures(lambda, out var lambdaCaps))
                {
                    foreach (var cap in lambdaCaps)
                    {
                        if (cap.IsMove && IsStorageSymbol(cap.Symbol))
                        {
                            Emit(
                                OwnershipStatementKind.Use,
                                new Place(cap.Symbol),
                                lambda.GetSpan() ?? default,
                                lambda.GetSource(),
                                OwnershipUseKind.Move,
                                origin: lambda);
                        }
                    }
                }
                break;

            case IndexExpression index:
                LowerPlaceEvaluation(index.Expression, scope);
                foreach (var arg in index.Arguments)
                    LowerValue(arg, scope);
                break;

            case GenericIndexExpression genIndex:
                LowerPlaceEvaluation(genIndex.Expression, scope);
                break;

            case PackIndexExpression packIndex:
                LowerPlaceEvaluation(packIndex.Expression, scope);
                LowerValue(packIndex.IndexExpression, scope);
                break;

            case TupleExpression tuple:
                foreach (var element in tuple.Arguments)
                    LowerValue(element, scope);
                break;

            case CollectionExpression collection:
                foreach (var element in collection.Expressions)
                    LowerValue(element, scope);
                break;

            case MultiTermExpression multiTerm:
                foreach (var term in multiTerm.Terms)
                    LowerValue(term, scope);
                break;

            case DefaultExpression:
                // Default zero/identity initialization does not read or move any existing places.
                break;

            case ObjectInitializerExpression objInit:
                if (objInit.AllocationArguments is { } objAllocArgs)
                    LowerCallArguments(objAllocArgs, GetAllocationOperatorParameters(objInit), scope);
                LowerInitializerEntries(objInit.Initializer, scope);
                break;

            case ConstructorCallExpression ctor:
                if (ctor.AllocationArguments is { } ctorAllocArgs)
                    LowerCallArguments(ctorAllocArgs, GetAllocationOperatorParameters(ctor), scope);
                IReadOnlyList<ParameterSymbol> ctorParams = GetConstructorParameters(ctor);
                LowerCallArguments(ctor.Arguments, ctorParams, scope);
                if (ctor.WithClause is { } withClause)
                    LowerInitializerEntries(withClause.Initializer, scope);
                break;

            case ConstExpression constExpr:
                LowerBranchExpression(constExpr.Body, scope);
                break;

            case BlockExpression block:
                LowerBranchExpression(block, scope);
                break;

            case IfExpression conditional:
                LowerIf(conditional, scope);
                break;

            case WhileExpression loop:
                LowerWhile(loop, scope);
                break;

            case ForExpression forExpr:
                LowerFor(forExpr, scope);
                break;

            case TryExpression tryExpr:
                LowerTry(tryExpr, scope);
                break;
        }
    }

    /// <summary>
    /// Lowers an expression that supplies a concrete destination value rather than merely being
    /// evaluated for its own type.
    /// </summary>
    /// <remarks>
    /// Safe aliases and reference dereferences denote the referent, even though their expression
    /// type is handle-like. Assigning <c>&amp;T</c> or the result of <c>*Reference&lt;T&gt;</c> to
    /// <c>T</c> therefore consumes/copies the referent according to <paramref name="destination"/>,
    /// not the alias/reference handle. This is the destination-boundary implicit dereference rule;
    /// standalone alias evaluation still evaluates only its handle.
    /// </remarks>
    private void LowerReturnValue(Expression expression, Scope scope)
    {
        CollectReturnLeafExpressions(expression);
        LowerValueForDestination(expression, GetContainingReturnType(), scope, isReturnUse: returnLeafExpressions.Count > 0 && returnLeafExpressions.Contains(expression));
    }

    /// <summary>Collects place-like leaf expressions flowing directly into a return value so move analysis can mark them as return uses.</summary>
    private void CollectReturnLeafExpressions(Expression expr)
    {
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;

        if (expr is IfExpression ifExpr)
        {
            CollectReturnLeafExpressions(ifExpr.ThenExpression);
            if (ifExpr.ElseExpression is { } elseBranch)
                CollectReturnLeafExpressions(elseBranch.Expression);
            return;
        }

        if (expr is ConstExpression constExpr && constExpr.Body.FinalExpression is { } constFinal)
        {
            CollectReturnLeafExpressions(constFinal);
            return;
        }

        if (expr is BlockExpression blockExpr && blockExpr.FinalExpression is { } finalExpr)
        {
            CollectReturnLeafExpressions(finalExpr);
            return;
        }

        if (expr is NamedExpression or MemberAccessExpression or IndexExpression or GenericIndexExpression or PackIndexExpression)
            returnLeafExpressions.Add(expr);
    }

    /// <summary>Returns the resolved return type of the containing callable, or <see cref="TypeRef.Unresolved"/> if unavailable.</summary>
    private TypeRef GetContainingReturnType() => context.GetSymbol(body.ContainingSymbol) switch
    {
        FunctionSymbol fn => fn.ReturnType,
        _ => TypeRef.Unresolved
    };

    /// <summary>
    /// Lowers <paramref name="expression"/> when assigned or passed to a concrete <paramref name="destination"/> type,
    /// materializing safe aliases/references as copies and classifying owned values as copy or move.
    /// </summary>
    private void LowerValueForDestination(Expression expression, TypeRef destination, Scope scope, bool isReturnUse = false)
    {
        isReturnUse = isReturnUse || (returnLeafExpressions.Count > 0 && returnLeafExpressions.Contains(expression));
        bool requiresInitProof = context.ResolvedTree.RequiresWhenInitOnlyProof(expression);
        if (IsOwnedValueDestination(destination) && TryGetPlace(expression, scope, out var place))
        {
            place = ResolveKnownReferent(place);
            TypeRef sourceType = context.GetRequiredExpressionType(expression);
            bool isAliasMaterialization = TypeRef.UnwrapDyn(sourceType).SpecialType is AliasSemanticType or ReferenceSemanticType;
            OwnershipUseKind useKind;
            if (isAliasMaterialization)
            {
                // Alias-to-value syntax is always a copy of the referent, never a hidden move.
                // A move-only referent therefore needs a focused diagnostic rather than silently
                // consuming storage that the alias promises to keep referring to.
                useKind = OwnershipUseKind.Copy;
                TypeRef materializedType = destination.Handle is { Kind: SymbolKind.GenericParameter }
                    ? TypeRef.UnwrapDyn(sourceType).SpecialType switch
                    {
                        AliasSemanticType a => a.TargetType,
                        ReferenceSemanticType r => r.ElementType,
                        _ => destination
                    }
                    : destination;
                if (ownership.Classify(materializedType) == OwnershipKind.Move)
                    context.Diagnostics.ReportCannotCopyMoveOnlyAlias(expression.GetSpan() ?? default, place.Root.Name.Text, expression.GetSource());
            }
            else
            {
                TypeRef classificationType = !sourceType.IsError && !sourceType.IsUnresolved && !sourceType.IsInferred && !sourceType.IsLiteral &&
                    (destination.Handle is { Kind: SymbolKind.GenericParameter } || ownership.Classify(sourceType) == OwnershipKind.Move)
                    ? sourceType
                    : destination;
                useKind = ownership.Classify(classificationType) == OwnershipKind.Copy
                    ? OwnershipUseKind.Copy
                    : OwnershipUseKind.Move;
            }
            Emit(OwnershipStatementKind.Use, place, expression.GetSpan() ?? default, expression.GetSource(), useKind, origin: expression, isReturnUse: isReturnUse, requiresInitProof: requiresInitProof);
            return;
        }

        if (requiresInitProof)
            context.Diagnostics.ReportWhenInitOnlyUnproven(expression.GetSpan() ?? default, expression.ToString() ?? "<value>", expression.GetSource());

        LowerValue(expression, scope);
    }

    /// <summary>
    /// Determines whether a destination expects an owned value, which activates implicit alias
    /// materialization at the assignment boundary.
    /// </summary>
    /// <remarks>
    /// Reference, alias, and pointer destinations retain their handle semantics. Their declarations
    /// are handled by <see cref="TryGetDeclarationBorrow"/> or ordinary handle assignment instead.
    /// </remarks>
    private static bool IsOwnedValueDestination(TypeRef type) => TypeRef.UnwrapDyn(type).SpecialType is not (AliasSemanticType or ReferenceSemanticType or PointerSemanticType);

    /// <summary>
    /// Lowers assignment while avoiding a false read of a directly assigned field/place.
    /// </summary>
    /// <remarks>
    /// The special treatment permits construction patterns such as <c>T value; value.x = ...;</c>.
    /// Index bases and indices remain genuine reads and are lowered before the right-hand side.
    /// </remarks>
    private void LowerAssignment(AssignmentExpression assignment, Scope scope)
    {
        // Writing a field is permitted while its aggregate is being initialized.  Treating the
        // LHS as a read would reject the standard construction pattern `T value; value.x = …`.
        // Index expressions still evaluate their base and index because those are genuine reads.
        if (assignment.LhsExpression is IndexExpression index)
        {
            LowerPlaceEvaluation(index.Expression, scope);
            LowerValue(index.Index, scope);
        }
        else if (assignment.LhsExpression is GenericIndexExpression genIndex)
        {
            LowerPlaceEvaluation(genIndex.Expression, scope);
        }
        else if (assignment.LhsExpression is PackIndexExpression packIndex)
        {
            LowerPlaceEvaluation(packIndex.Expression, scope);
            LowerValue(packIndex.IndexExpression, scope);
        }
        else if (!TryGetPlace(assignment.LhsExpression, scope, out _))
        {
            LowerPlaceEvaluation(assignment.LhsExpression, scope);
        }
        TypeRef destination = context.GetRequiredExpressionType(assignment.LhsExpression);
        LowerValueForDestination(assignment.RhsExpression, destination, scope);
        if (TryGetPlace(assignment.LhsExpression, scope, out var target))
        {
            Emit(OwnershipStatementKind.Assign, target, assignment.LhsExpression.GetSpan() ?? default, assignment.GetSource(), origin: assignment);
            var unwrappedDest = TypeRef.UnwrapDyn(destination);
            if (target.Projections.Count == 0 && unwrappedDest.SpecialType is not AliasSemanticType)
            {
                ClearKnownReferents(target.Root);
                if (unwrappedDest.SpecialType is ReferenceSemanticType &&
                    TryGetDeclarationBorrow(assignment.RhsExpression, scope, destination, out var borrowed, out var borrowKind))
                {
                    EmitBorrowedBindingWithInnerReferents(
                        assignment.RhsExpression,
                        borrowed,
                        borrowKind,
                        target.Root,
                        assignment.GetSource(),
                        assignment.LhsExpression.GetSpan() ?? default,
                        scope,
                        emitAssignBeforeBorrow: false);
                }
                else
                {
                    EmitOwnedReferentsAfterAssign(assignment.RhsExpression, target.Root, scope);
                }
            }
        }
        else if (context.ResolvedTree.TryGetReference(assignment.LhsExpression, out var lhsH) &&
                 context.GetSymbol(lhsH) is GlobalVariableSymbol globalTarget)
        {
            Emit(OwnershipStatementKind.Assign, new Place(globalTarget), assignment.LhsExpression.GetSpan() ?? default, assignment.GetSource(), origin: assignment);
        }
    }

    /// <summary>
    /// Lowers a call after consulting its resolved parameter list to distinguish by-value uses from
    /// safe-reference/alias arguments.
    /// </summary>
    /// <remarks>
    /// A place passed to a safe-borrow parameter becomes an unowned, ephemeral <c>Borrow</c> that
    /// expires after this statement. All other arguments are lowered as ordinary value expressions.
    /// </remarks>
    private void LowerCall(CallExpression call, Scope scope)
    {
        IReadOnlyList<ParameterSymbol> parameters = GetCallParameters(call);
        Place? twoPhaseRecvPlace = null;
        Place? twoPhaseOwner = null;
        TextSpan twoPhaseSpan = default;
        SourceText? twoPhaseSource = null;
        SyntaxNode? twoPhaseOrigin = null;

        if (context.ResolvedTree.TryGetReference(call, out var callOpHandle) &&
            context.GetSymbol(callOpHandle) is FunctionSymbol callOpMethod &&
            callOpMethod.Parameters.Count > 0 &&
            context.GetParameterSymbol(callOpMethod.Parameters[0]) is { IsReceiver: true } opRecv)
        {
            if (opRecv.ReceiverKind == ReceiverKind.Value)
                LowerValueForDestination(call.Callee, opRecv.Type, scope);
            else
                EmitEphemeralBorrow(call.Callee, call.Callee, opRecv.ReceiverKind is ReceiverKind.MutReference or ReceiverKind.MutManagedReference, scope);
        }
        else if (call.Callee is MemberAccessExpression member)
        {
            if (!context.ResolvedTree.IsUnboundTypeMethodCall(call))
            {
                var exprType = context.GetExpressionType(member.Expression) ?? TypeRef.Unresolved;
                bool isRawPtrDeref = TypeRef.UnwrapDyn(exprType).SpecialType is PointerSemanticType;
                if (!isRawPtrDeref &&
                    context.ResolvedTree.TryGetReference(member, out var mHandle) &&
                    context.GetSymbol(mHandle) is FunctionSymbol calledMethod &&
                    !calledMethod.Flags.HasFlag(FunctionFlags.Static) &&
                    calledMethod.Parameters.Count > 0 &&
                    context.GetParameterSymbol(calledMethod.Parameters[0]) is { IsReceiver: true } recvParam)
                {
                    if (recvParam.ReceiverKind == ReceiverKind.Value)
                    {
                        var concreteRecvType = (!exprType.IsError && !exprType.IsUnresolved && !exprType.IsInferred)
                            ? TypeRef.UnwrapDyn(exprType)
                            : recvParam.Type;
                        LowerValueForDestination(member.Expression, concreteRecvType, scope);
                    }
                    else if (recvParam.ReceiverKind is ReceiverKind.Reference or ReceiverKind.MutReference or ReceiverKind.Alias or ReceiverKind.MutAlias or ReceiverKind.ManagedReference or ReceiverKind.MutManagedReference)
                    {
                        bool isMut = recvParam.ReceiverKind is ReceiverKind.MutReference or ReceiverKind.MutAlias or ReceiverKind.MutManagedReference;
                        if (isMut && call.Arguments.Count > 0 && TryGetPlace(member.Expression, scope, out var tpPlace))
                        {
                            // Two-phase borrow: reserve mutably before evaluating arguments (allowing shared reads),
                            // then activate exclusively at call entry.
                            var resolvedTp = ResolveKnownReferent(tpPlace);
                            twoPhaseSpan = member.GetSpan() ?? call.GetSpan() ?? default;
                            twoPhaseSource = member.GetSource();
                            twoPhaseOrigin = member;
                            var owner = CreateTemporaryPlace(member, context.GetRequiredExpressionType(member.Expression), scope);
                            Emit(OwnershipStatementKind.StorageLive, owner, twoPhaseSpan, twoPhaseSource, origin: member);
                            Emit(OwnershipStatementKind.Assign, owner, twoPhaseSpan, twoPhaseSource, origin: member);
                            Emit(OwnershipStatementKind.Borrow, resolvedTp, twoPhaseSpan, twoPhaseSource, borrowKind: BorrowKind.Reserved, loanOwner: owner.Root, origin: member);
                            twoPhaseRecvPlace = resolvedTp;
                            twoPhaseOwner = owner;
                        }
                        else
                        {
                            EmitEphemeralBorrow(member.Expression, member, isMut, scope);
                        }
                    }
                    else
                    {
                        LowerPlaceEvaluation(member.Expression, scope);
                    }
                }
                else
                {
                    LowerPlaceEvaluation(member.Expression, scope);
                }
            }
        }
        else if (call.Callee is NamedExpression namedCallee)
        {
            if (TryGetStorageSymbol(namedCallee, scope, out _))
                LowerPlaceEvaluation(namedCallee, scope);
        }
        else
            LowerValue(call.Callee, scope);

        List<(Place Owner, TextSpan Span, SourceText? Source, SyntaxNode Origin)> callTempOwners = [];
        List<(Place Referent, BorrowKind Kind)> calleeRefs = [];
        if (call.Callee is not MemberAccessExpression && call.Callee is not NamedExpression &&
            TryCollectSafeBorrowReferents(call.Callee, scope, calleeRefs))
        {
            var tempOwner = CreateTemporaryPlace(call.Callee, context.GetRequiredExpressionType(call.Callee), scope);
            var span = call.Callee.GetSpan() ?? default;
            var source = call.Callee.GetSource();
            Emit(OwnershipStatementKind.StorageLive, tempOwner, span, source, origin: call.Callee);
            Emit(OwnershipStatementKind.Assign, tempOwner, span, source, origin: call.Callee);
            foreach (var (referent, kind) in calleeRefs)
                Emit(OwnershipStatementKind.Borrow, ResolveKnownReferent(referent), span, source, borrowKind: kind, loanOwner: tempOwner.Root, origin: call.Callee);
            callTempOwners.Add((tempOwner, span, source, call.Callee));
        }

        LowerCallArguments(call.Arguments, parameters, scope, callTempOwners);

        if (twoPhaseOwner is { } tpOwner && twoPhaseRecvPlace is { } tpActivate)
        {
            Emit(OwnershipStatementKind.Use, tpOwner, twoPhaseSpan, twoPhaseSource, useKind: OwnershipUseKind.Read, origin: twoPhaseOrigin);
            Emit(OwnershipStatementKind.StorageDead, tpOwner, twoPhaseSpan, twoPhaseSource, origin: twoPhaseOrigin);
            Emit(OwnershipStatementKind.Borrow, tpActivate, twoPhaseSpan, twoPhaseSource, borrowKind: BorrowKind.Mutable, origin: twoPhaseOrigin);
        }
    }

    /// <summary>
    /// Lowers a non-<c>&amp;</c> unary operator using its resolved operator method parameters when present,
    /// borrowing the operand for <c>this&amp;</c>/<c>this mut&amp;</c> receivers and checking move/copy on value parameters.
    /// </summary>
    private void LowerUnaryOperator(UnaryExpression unary, Scope scope)
    {
        var parameters = GetResolvedParameters(unary);
        if (parameters.Count == 1)
        {
            var p0 = parameters[0];
            if (p0.IsReceiver && !IsOwnedValueDestination(p0.Type))
            {
                var unwrapped = TypeRef.UnwrapDyn(p0.Type);
                if (unwrapped.SpecialType is ReferenceSemanticType refRecv)
                    EmitEphemeralBorrow(unary.Operand, unary, refRecv.IsMutable, scope);
                else
                    LowerPlaceEvaluation(unary.Operand, scope);
                return;
            }

            LowerValueForDestination(unary.Operand, p0.Type, scope);
            return;
        }

        LowerValue(unary.Operand, scope);
    }

    /// <summary>
    /// Lowers a binary operator expression, routing user-defined operator operands through
    /// <see cref="LowerValueForDestination"/> so move-only values cannot be copied through aliases or references.
    /// </summary>
    private void LowerBinaryOperator(BinaryExpression binary, Scope scope)
    {
        var parameters = GetResolvedParameters(binary);
        if (parameters.Count == 2)
        {
            LowerValueForDestination(binary.LeftExpression, parameters[0].Type, scope);
            LowerValueForDestination(binary.RightExpression, parameters[1].Type, scope);
            return;
        }

        LowerValue(binary.LeftExpression, scope);
        LowerValue(binary.RightExpression, scope);
    }

    /// <summary>Emits a write-first out borrow for <paramref name="operand"/>, accepting uninitialized or initialized places.</summary>
    private void EmitEphemeralOutBorrow(Expression operand, SyntaxNode origin, Scope scope)
    {
        if (TryGetPlace(operand, scope, out var borrowed))
        {
            Emit(OwnershipStatementKind.Borrow, borrowed, origin.GetSpan() ?? default, origin.GetSource(), borrowKind: BorrowKind.Out, origin: origin);
            return;
        }

        LowerValue(operand, scope);
    }

    /// <summary>Emits an unowned, statement-scoped borrow for <paramref name="operand"/>, materializing temporary storage if it is not a place.</summary>
    private void EmitEphemeralBorrow(Expression operand, SyntaxNode origin, bool isMutable, Scope scope)
    {
        if (TryGetPlace(operand, scope, out var borrowed))
        {
            Emit(OwnershipStatementKind.Borrow, borrowed, origin.GetSpan() ?? default, origin.GetSource(), borrowKind: isMutable ? BorrowKind.Mutable : BorrowKind.Shared, origin: origin);
            return;
        }

        var operandType = context.GetRequiredExpressionType(operand);
        var tempPlace = CreateTemporaryPlace(operand, operandType, scope);
        Emit(OwnershipStatementKind.StorageLive, tempPlace, origin.GetSpan() ?? default, origin.GetSource(), origin: origin);
        LowerValue(operand, scope);
        Emit(OwnershipStatementKind.Assign, tempPlace, origin.GetSpan() ?? default, origin.GetSource(), origin: origin);
        Emit(OwnershipStatementKind.Borrow, tempPlace, origin.GetSpan() ?? default, origin.GetSource(), borrowKind: isMutable ? BorrowKind.Mutable : BorrowKind.Shared, origin: origin);
        List<(Place Referent, BorrowKind Kind)> innerRefs = [];
        if (TryCollectSafeBorrowReferents(operand, scope, innerRefs))
        {
            foreach (var (innerRef, innerKind) in innerRefs)
                Emit(OwnershipStatementKind.Borrow, ResolveKnownReferent(innerRef), origin.GetSpan() ?? default, origin.GetSource(), borrowKind: innerKind, origin: origin);
        }
        Emit(OwnershipStatementKind.StorageDead, tempPlace, origin.GetSpan() ?? default, origin.GetSource(), origin: origin);
    }

    /// <summary>Returns the resolved parameter symbols for the function or method referenced by <paramref name="syntax"/>.</summary>
    private IReadOnlyList<ParameterSymbol> GetResolvedParameters(SyntaxNode syntax)
    {
        if (!context.ResolvedTree.TryGetReference(syntax, out var handle))
            return [];

        IReadOnlyList<SymbolHandle> handles = context.GetSymbol(handle) switch
        {
            FunctionSymbol fn => fn.Parameters,
            _ => []
        };

        var result = new List<ParameterSymbol>(handles.Count);
        foreach (var h in handles)
        {
            if (context.GetParameterSymbol(h) is { } p)
                result.Add(p);
        }
        return result;
    }

    /// <summary>
    /// Lowers call or constructor arguments, emitting ephemeral borrows for safe-borrow parameters and
    /// tracking temporary loan owners across composite value arguments until after the call.
    /// </summary>
    private void LowerCallArguments(
        SeparatedSyntaxList<Expression> arguments,
        IReadOnlyList<ParameterSymbol> parameters,
        Scope scope,
        List<(Place Owner, TextSpan Span, SourceText? Source, SyntaxNode Origin)>? existingTempOwners = null)
    {
        var tempOwners = existingTempOwners;
        List<(Place Place, TextSpan Span, SourceText? Source, SyntaxNode Origin)>? outInitTargets = null;
        for (int index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var parameter = index < parameters.Count ? parameters[index] : null;
            if (argument is OutLetExpression outLet)
            {
                if (!outLet.IsDiscard && TryResolveOutLetLocal(outLet, scope, out var outLocal))
                {
                    body.RegisterPlace(outLocal, outLocal.Type);
                    scopes.Peek().Add(outLocal);
                    var outPlace = new Place(outLocal);
                    var outSpan = outLet.GetSpan() ?? default;
                    var outSrc = outLet.GetSource();
                    Emit(OwnershipStatementKind.StorageLive, outPlace, outSpan, outSrc, origin: outLet);
                    Emit(OwnershipStatementKind.Borrow, outPlace, outSpan, outSrc, borrowKind: BorrowKind.Out, origin: outLet);
                    (outInitTargets ??= []).Add((outPlace, outSpan, outSrc, outLet));
                }
                continue;
            }
            if (parameter is not null && IsOutType(parameter.Type) && !IsStaticStorageExpression(argument))
            {
                Expression targetExpr = argument is UnaryExpression uOut && (uOut.IsOutAddressOf || uOut.IsOutManagedReference)
                    ? uOut.Operand
                    : argument;
                if (TryGetPlace(targetExpr, scope, out var outPlace))
                {
                    var outSpan = argument.GetSpan() ?? default;
                    var outSrc = argument.GetSource();
                    Emit(OwnershipStatementKind.Borrow, outPlace, outSpan, outSrc, borrowKind: BorrowKind.Out, origin: argument);
                    (outInitTargets ??= []).Add((outPlace, outSpan, outSrc, argument));
                    continue;
                }
            }
            if (parameter is not null && IsSafeBorrow(parameter.Type) && !IsStaticStorageExpression(argument))
            {
                bool mutable = TypeRef.UnwrapDyn(parameter.Type).SpecialType switch
                {
                    ReferenceSemanticType reference => reference.IsMutable,
                    AliasSemanticType alias => alias.IsMutable && !alias.IsUnsafe,
                    _ => false
                };
                if (!TryGetPlace(argument, scope, out var place))
                {
                    place = CreateTemporaryPlace(argument, context.GetRequiredExpressionType(argument), scope);
                    Emit(OwnershipStatementKind.StorageLive, place, argument.GetSpan() ?? default, argument.GetSource(), origin: argument);
                    LowerValue(argument, scope);
                    Emit(OwnershipStatementKind.Assign, place, argument.GetSpan() ?? default, argument.GetSource(), origin: argument);
                    Emit(OwnershipStatementKind.Borrow, place, argument.GetSpan() ?? default, argument.GetSource(), borrowKind: mutable ? BorrowKind.Mutable : BorrowKind.Shared, origin: argument);
                    Emit(OwnershipStatementKind.StorageDead, place, argument.GetSpan() ?? default, argument.GetSource(), origin: argument);
                }
                else
                {
                    Emit(OwnershipStatementKind.Borrow, place, argument.GetSpan() ?? default, argument.GetSource(), borrowKind: mutable ? BorrowKind.Mutable : BorrowKind.Shared, origin: argument);
                }
            }
            else
            {
                var argType = parameter?.Type ?? context.GetRequiredExpressionType(argument);
                LowerValueForDestination(argument, argType, scope);
                List<(Place Referent, BorrowKind Kind)>? argRefs = null;
                if (TryCollectSafeBorrowReferentsLazy(argument, scope, ref argRefs))
                {
                    var tempType = parameter is not null ? context.GetRequiredExpressionType(argument) : argType;
                    var tempOwner = CreateTemporaryPlace(argument, tempType, scope);
                    var span = argument.GetSpan() ?? default;
                    var source = argument.GetSource();
                    Emit(OwnershipStatementKind.StorageLive, tempOwner, span, source, origin: argument);
                    Emit(OwnershipStatementKind.Assign, tempOwner, span, source, origin: argument);
                    for (int ri = 0; ri < argRefs!.Count; ri++)
                    {
                        var (referent, kind) = argRefs[ri];
                        Emit(OwnershipStatementKind.Borrow, ResolveKnownReferent(referent), span, source, borrowKind: kind, loanOwner: tempOwner.Root, origin: argument);
                    }
                    (tempOwners ??= []).Add((tempOwner, span, source, argument));
                }
            }
        }

        if (tempOwners is not null)
        {
            for (int ti = 0; ti < tempOwners.Count; ti++)
            {
                var (owner, span, source, origin) = tempOwners[ti];
                Emit(OwnershipStatementKind.Use, owner, span, source, OwnershipUseKind.Read, origin: origin);
                Emit(OwnershipStatementKind.StorageDead, owner, span, source, origin: origin);
            }
        }

        if (outInitTargets is not null)
        {
            for (int oi = 0; oi < outInitTargets.Count; oi++)
            {
                var (outPlace, span, source, origin) = outInitTargets[oi];
                Emit(OwnershipStatementKind.Assign, outPlace, span, source, origin: origin);
            }
        }
    }

    /// <summary>Emits named <see cref="OwnershipStatementKind.Borrow"/> statements and updates referent tracking for composite values assigned to <paramref name="owner"/>.</summary>
    private void EmitOwnedReferentsAfterAssign(Expression sourceExpr, Symbol owner, Scope scope)
    {
        List<(Place Referent, BorrowKind Kind)>? collected = null;
        if (!TryCollectSafeBorrowReferentsLazy(sourceExpr, scope, ref collected))
            return;

        var resolvedList = new List<(Place Referent, BorrowKind Kind)>(collected!.Count);
        var span = sourceExpr.GetSpan() ?? default;
        var source = sourceExpr.GetSource();
        for (int i = 0; i < collected.Count; i++)
        {
            var (referent, kind) = collected[i];
            var resolved = ResolveKnownReferent(referent);
            Emit(OwnershipStatementKind.Borrow, resolved, span, source, borrowKind: kind, loanOwner: owner, origin: sourceExpr);
            resolvedList.Add((resolved, kind));
        }
        SetKnownReferents(owner, resolvedList, cloneList: false);
    }

    /// <summary>Emits unowned borrow origin statements for safe borrows embedded inside a returned or thrown expression.</summary>
    private void EmitBorrowOriginsForExpression(Expression sourceExpr, Scope scope, Expression originExpr)
    {
        List<(Place Referent, BorrowKind Kind)>? collected = null;
        if (!TryCollectSafeBorrowReferentsLazy(sourceExpr, scope, ref collected))
            return;

        var span = originExpr.GetSpan() ?? default;
        var source = originExpr.GetSource();
        for (int i = 0; i < collected!.Count; i++)
        {
            var (referent, kind) = collected[i];
            Emit(OwnershipStatementKind.Borrow, ResolveKnownReferent(referent), span, source, borrowKind: kind, origin: originExpr);
        }
    }

    /// <summary>
    /// Fast, lazy wrapper around <see cref="TryCollectSafeBorrowReferents"/> that avoids allocating
    /// referent lists and cycle-guard sets for common leaf expressions that carry no borrows.
    /// </summary>
    private bool TryCollectSafeBorrowReferentsLazy(
        Expression expr,
        Scope scope,
        ref List<(Place Referent, BorrowKind Kind)>? referents)
    {
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        if (expr is LiteralExpression or DefaultExpression or NameofExpression or BinaryExpression or IsExpression)
            return false;

        if (expr is NamedExpression)
        {
            if (borrowReferents.Count == 0 && !TryHasBorrowParameter(expr, scope))
                return false;
        }

        if (expr is LambdaExpression lambda)
        {
            if (!context.ResolvedTree.TryGetLambdaCaptures(lambda, out var captures))
                return false;
            for (int i = 0; i < captures.Count; i++)
            {
                var cap = captures[i];
                if (!cap.IsMove && IsStorageSymbol(cap.Symbol))
                    (referents ??= []).Add((new Place(cap.Symbol), cap.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared));
            }
            return referents is { Count: > 0 };
        }

        if (expr is MemberAccessExpression member &&
            context.ResolvedTree.TryGetBoundMethodClosure(member, out var boundInfo))
        {
            if (boundInfo.ReceiverKind is not (ReceiverKind.Value or ReceiverKind.Pointer or ReceiverKind.MutPointer))
            {
                Expression recvExpr = member.Expression;
                while (recvExpr is ParenthesizedExpression rp)
                    recvExpr = rp.Expression;
                if (recvExpr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addrRecv)
                    recvExpr = addrRecv.Operand;
                if (TryGetPlace(recvExpr, scope, out var recvPlace))
                {
                    bool isMutRecv = boundInfo.ReceiverKind is ReceiverKind.MutReference or ReceiverKind.MutAlias or ReceiverKind.MutManagedReference;
                    (referents ??= []).Add((recvPlace, isMutRecv ? BorrowKind.Mutable : BorrowKind.Shared));
                    return true;
                }
            }
            return false;
        }

        if (expr is NamedExpression or MemberAccessExpression or IndexExpression or GenericIndexExpression or PackIndexExpression)
        {
            if (TryGetPlace(expr, scope, out var place))
            {
                if (borrowReferents.TryGetValue(place.Root, out var tracked) && tracked.Count > 0)
                {
                    (referents ??= []).AddRange(tracked);
                    return true;
                }

                if (place.Root is ParameterSymbol paramRoot &&
                    IsSafeBorrow(paramRoot.Type) &&
                    IsSafeBorrow(context.GetRequiredExpressionType(expr)))
                {
                    var paramKind = TypeRef.UnwrapDyn(paramRoot.Type).SpecialType switch
                    {
                        ReferenceSemanticType rf => rf.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared,
                        AliasSemanticType { IsUnsafe: false } al => al.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared,
                        _ => BorrowKind.Shared
                    };
                    (referents ??= []).Add((place, paramKind));
                    return true;
                }
            }
            return false;
        }

        if (expr is CallExpression callExpr)
        {
            if (!TryGetCallCalleeSymbol(callExpr, out var calleeSym) ||
                calleeSym is not FunctionSymbol fn ||
                !ResolutionContext.HasBorrowLifetimes(fn.ReturnType, includeNone: true, excludeStatic: true))
            {
                return false;
            }
        }

        var list = referents ?? [];
        bool found = TryCollectSafeBorrowReferents(expr, scope, list, visited: null);
        if (found)
            referents = list;
        return found;
    }

    private bool TryHasBorrowParameter(Expression expr, Scope scope) =>
        TryGetPlace(expr, scope, out var place) &&
        place.Root is ParameterSymbol paramRoot &&
        IsSafeBorrow(paramRoot.Type);

    /// <summary>Collects safe-borrow referents and their mutability from lambdas, aggregates, calls, conditionals, and tracked aliases in <paramref name="expr"/>.</summary>
    private bool TryCollectSafeBorrowReferents(
        Expression expr,
        Scope scope,
        List<(Place Referent, BorrowKind Kind)> referents,
        HashSet<SyntaxNode>? visited = null)
    {
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        visited ??= [];
        if (!visited.Add(expr))
            return false;

        int initialCount = referents.Count;

        if (expr is LambdaExpression lambda)
        {
            if (context.ResolvedTree.TryGetLambdaCaptures(lambda, out var captures))
            {
                foreach (var cap in captures)
                {
                    if (!cap.IsMove && IsStorageSymbol(cap.Symbol))
                        referents.Add((new Place(cap.Symbol), cap.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared));
                }
            }
            return referents.Count > initialCount;
        }

        if (expr is TupleExpression tuple)
        {
            foreach (var arg in tuple.Arguments)
                TryCollectSafeBorrowElement(arg, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is ObjectInitializerExpression objInit)
        {
            CollectInitializerBorrowReferents(objInit.Initializer, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is ConstructorCallExpression ctor)
        {
            foreach (var arg in ctor.Arguments)
                TryCollectSafeBorrowElement(arg, scope, referents, visited);
            if (ctor.WithClause is { } withClause)
                CollectInitializerBorrowReferents(withClause.Initializer, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is IfExpression ifExpr)
        {
            TryCollectSafeBorrowReferents(ifExpr.ThenExpression, scope, referents, visited);
            if (ifExpr.ElseExpression is { } elseBranch)
                TryCollectSafeBorrowReferents(elseBranch.Expression, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is ConstExpression constExpr && constExpr.Body.FinalExpression is { } constFinal)
        {
            TryCollectSafeBorrowReferents(constFinal, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is BlockExpression blockExpr && blockExpr.FinalExpression is { } finalExpr)
        {
            TryCollectSafeBorrowReferents(finalExpr, scope, referents, visited);
            return referents.Count > initialCount;
        }

        if (expr is CallExpression callExpr)
            return TryCollectCallLinkedReferents(callExpr, scope, referents, visited);

        if (expr is MemberAccessExpression member &&
            context.ResolvedTree.TryGetBoundMethodClosure(member, out var boundInfo))
        {
            if (boundInfo.ReceiverKind is not (ReceiverKind.Value or ReceiverKind.Pointer or ReceiverKind.MutPointer))
            {
                Expression recvExpr = member.Expression;
                while (recvExpr is ParenthesizedExpression rp)
                    recvExpr = rp.Expression;
                if (recvExpr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addrRecv)
                    recvExpr = addrRecv.Operand;
                if (TryGetPlace(recvExpr, scope, out var recvPlace))
                {
                    bool isMutRecv = boundInfo.ReceiverKind is ReceiverKind.MutReference or ReceiverKind.MutAlias or ReceiverKind.MutManagedReference;
                    referents.Add((recvPlace, isMutRecv ? BorrowKind.Mutable : BorrowKind.Shared));
                    return true;
                }
            }
            return false;
        }

        if (TryGetPlace(expr, scope, out var place))
        {
            if (borrowReferents.TryGetValue(place.Root, out var tracked) && tracked.Count > 0)
            {
                referents.AddRange(tracked);
                return true;
            }

            if (place.Root is ParameterSymbol paramRoot &&
                IsSafeBorrow(paramRoot.Type) &&
                IsSafeBorrow(context.GetRequiredExpressionType(expr)))
            {
                var paramKind = TypeRef.UnwrapDyn(paramRoot.Type).SpecialType switch
                {
                    ReferenceSemanticType rf => rf.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared,
                    AliasSemanticType { IsUnsafe: false } al => al.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared,
                    _ => BorrowKind.Shared
                };
                referents.Add((place, paramKind));
                return true;
            }
        }

        return referents.Count > initialCount;
    }

    /// <summary>Collects argument and receiver referents whose lifetimes are linked to the return type of <paramref name="callExpr"/>.</summary>
    private bool TryCollectCallLinkedReferents(
        CallExpression callExpr,
        Scope scope,
        List<(Place Referent, BorrowKind Kind)> referents,
        HashSet<SyntaxNode> visited)
    {
        if (!TryGetCallCalleeSymbol(callExpr, out var calleeSym))
            return false;

        TypeRef rawReturnType = calleeSym switch
        {
            FunctionSymbol fn => fn.ReturnType,
            _ => TypeRef.Unresolved
        };

        if (!ResolutionContext.HasBorrowLifetimes(rawReturnType, includeNone: true, excludeStatic: true))
            return false;

        var retLifetimes = retLifetimeScratch;
        retLifetimes.Clear();
        ResolutionContext.CollectBorrowLifetimes(rawReturnType, retLifetimes, includeNone: true, excludeStatic: true);
        if (retLifetimes.Count == 0)
            return false;

        IReadOnlyList<SymbolHandle> declaredParamHandles = calleeSym switch
        {
            FunctionSymbol fn => fn.Parameters,
            _ => []
        };
        int paramCount = declaredParamHandles.Count;
        ParameterSymbol? firstParam = paramCount > 0 ? context.GetParameterSymbol(declaredParamHandles[0]) : null;

        bool isBoundMethodCall = calleeSym is FunctionSymbol mSym &&
            !mSym.Flags.HasFlag(FunctionFlags.Static) &&
            callExpr.Callee is MemberAccessExpression &&
            !context.ResolvedTree.IsUnboundTypeMethodCall(callExpr) &&
            firstParam is { IsReceiver: true };

        int initialCount = referents.Count;

        if (isBoundMethodCall && callExpr.Callee is MemberAccessExpression memberAccess)
        {
            if (IsParameterLinkedToReturn(firstParam!.Type, retLifetimes))
            {
                Expression recvExpr = memberAccess.Expression;
                while (recvExpr is ParenthesizedExpression or UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand })
                {
                    recvExpr = recvExpr is ParenthesizedExpression rp ? rp.Expression : ((UnaryExpression)recvExpr).Operand;
                }

                if (TryGetPlace(recvExpr, scope, out var recvPlace))
                {
                    bool mutRecv = firstParam.ReceiverKind is ReceiverKind.MutReference or ReceiverKind.MutAlias or ReceiverKind.MutManagedReference;
                    referents.Add((ResolveKnownReferent(recvPlace), mutRecv ? BorrowKind.Mutable : BorrowKind.Shared));
                }
                else
                {
                    TryCollectSafeBorrowElement(memberAccess.Expression, scope, referents, visited);
                }
            }
        }

        int paramOffset = isBoundMethodCall ? 1 : 0;
        for (int i = 0; i < callExpr.Arguments.Count && i + paramOffset < paramCount; i++)
        {
            if (context.GetParameterSymbol(declaredParamHandles[i + paramOffset]) is { } param &&
                IsParameterLinkedToReturn(param.Type, retLifetimes))
            {
                TryCollectSafeBorrowElement(callExpr.Arguments[i], scope, referents, visited);
            }
        }

        return referents.Count > initialCount;
    }

    /// <summary>Resolves the callee <see cref="Symbol"/> from a direct or scope-qualified call expression.</summary>
    private bool TryGetCallCalleeSymbol(CallExpression callExpr, out Symbol calleeSym)
    {
        calleeSym = null!;
        if (context.ResolvedTree.TryGetReference(callExpr.Callee, out var directH) && context.GetSymbol(directH) is { } directSym)
        {
            calleeSym = directSym;
            return true;
        }

        if (context.ResolvedTree.TryGetReference(callExpr, out var callH) && context.GetSymbol(callH) is { } callSym)
        {
            calleeSym = callSym;
            return true;
        }

        if (callExpr.Callee is ScopeResolutionExpression sr &&
            context.ResolvedTree.TryGetReference(sr.Member, out var srH) &&
            context.GetSymbol(srH) is { } srSym)
        {
            calleeSym = srSym;
            return true;
        }

        return false;
    }

    /// <summary>Determines whether any borrow lifetime in <paramref name="paramType"/> outlives or matches an elided/inferred lifetime in <paramref name="retLifetimes"/>.</summary>
    private bool IsParameterLinkedToReturn(TypeRef paramType, List<LifetimeRef> retLifetimes)
    {
        if (!ResolutionContext.HasBorrowLifetimes(paramType, includeNone: true, excludeStatic: false))
            return false;
        var paramLifetimes = paramLifetimeScratch;
        paramLifetimes.Clear();
        ResolutionContext.CollectBorrowLifetimes(paramType, paramLifetimes, includeNone: true, excludeStatic: false);
        for (int pi = 0; pi < paramLifetimes.Count; pi++)
        {
            var pLt = paramLifetimes[pi];
            for (int ri = 0; ri < retLifetimes.Count; ri++)
            {
                var rLt = retLifetimes[ri];
                if (context.LifetimeOutlives(pLt, rLt))
                    return true;
                if (pLt.Kind is LifetimeKind.None or LifetimeKind.Inferred && rLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                    return true;
            }
        }
        return false;
    }

    /// <summary>Collects safe-borrow referents from each entry in a <see cref="TypeInitializer"/>.</summary>
    private void CollectInitializerBorrowReferents(
        TypeInitializer initializer,
        Scope scope,
        List<(Place Referent, BorrowKind Kind)> referents,
        HashSet<SyntaxNode> visited)
    {
        foreach (var entry in initializer.Expressions)
        {
            if (entry is AssignmentExpression assign && assign.EqualsOperator.Kind == TokenKind.Equals)
                TryCollectSafeBorrowElement(assign.RhsExpression, scope, referents, visited);
            else
                TryCollectSafeBorrowElement(entry, scope, referents, visited);
        }
    }

    /// <summary>Extracts safe-borrow referents from an initializer or argument expression, handling explicit address-of expressions and temporary targets.</summary>
    private void TryCollectSafeBorrowElement(
        Expression arg,
        Scope scope,
        List<(Place Referent, BorrowKind Kind)> referents,
        HashSet<SyntaxNode> visited)
    {
        if (arg is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addr &&
            TypeRef.UnwrapDyn(context.GetRequiredExpressionType(addr)).SpecialType is ReferenceSemanticType rf)
        {
            if (TryGetPlace(addr.Operand, scope, out var targetPlace))
                referents.Add((targetPlace, rf.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared));
            else if (!TryCollectSafeBorrowReferents(addr.Operand, scope, referents, visited) &&
                     IsTemporaryExpression(addr.Operand))
                referents.Add((CreateTemporaryPlace(addr.Operand, context.GetRequiredExpressionType(addr.Operand), scope), rf.IsMutable ? BorrowKind.Mutable : BorrowKind.Shared));
            return;
        }

        TryCollectSafeBorrowReferents(arg, scope, referents, visited);
    }

    /// <summary>Determines whether <paramref name="method"/> is an instance method with a safe reference or alias receiver and outputs its mutability.</summary>
    private bool TryGetMethodReceiverMutability(FunctionSymbol method, out bool isMutable)
    {
        isMutable = false;
        if (method.Flags.HasFlag(FunctionFlags.Static) || method.Parameters.Count == 0)
            return false;

        if (context.GetParameterSymbol(method.Parameters[0]) is not { IsReceiver: true } p0)
        {
            return false;
        }

        isMutable = TypeRef.UnwrapDyn(p0.Type).SpecialType switch
        {
            ReferenceSemanticType rf => rf.IsMutable,
            AliasSemanticType { IsUnsafe: false } al => al.IsMutable,
            _ => false
        };
        return true;
    }

    /// <summary>Lowers field assignments and element expressions inside an object or <c>with</c> initializer.</summary>
    private void LowerInitializerEntries(TypeInitializer initializer, Scope scope)
    {
        foreach (var entry in initializer.Expressions)
        {
            if (entry is AssignmentExpression assign && assign.EqualsOperator.Kind == TokenKind.Equals)
            {
                TypeRef fieldType = context.GetExpressionType(assign.LhsExpression)
                    ?? (context.ResolvedTree.TryGetReference(assign.LhsExpression, out var fieldHandle) &&
                        context.GetFieldSymbol(fieldHandle) is { } fs
                        ? fs.Type
                        : context.GetExpressionType(assign.RhsExpression) ?? TypeRef.Error);
                LowerValueForDestination(assign.RhsExpression, fieldType, scope);
            }
            else
            {
                LowerValue(entry, scope);
            }
        }
    }

    private List<ParameterSymbol> MaterializeParameters(IReadOnlyList<SymbolHandle> handles, bool dropLeadingReceiver)
    {
        int count = handles.Count;
        if (count == 0)
            return [];
        int start = 0;
        if (dropLeadingReceiver && context.GetParameterSymbol(handles[0]) is { IsReceiver: true })
            start = 1;
        if (start >= count)
            return [];
        var list = new List<ParameterSymbol>(count - start);
        for (int i = start; i < count; i++)
        {
            if (context.GetParameterSymbol(handles[i]) is { } p)
                list.Add(p);
        }
        return list;
    }

    /// <summary>Returns the non-receiver parameter symbols of the allocation operator invoked by <paramref name="creationNode"/>.</summary>
    private List<ParameterSymbol> GetAllocationOperatorParameters(Expression creationNode)
    {
        if (!context.ResolvedTree.TryGetAllocationOperatorReference(creationNode, out var handle))
            return [];

        return context.GetSymbol(handle) is FunctionSymbol opMethod
            ? MaterializeParameters(opMethod.Parameters, dropLeadingReceiver: true)
            : [];
    }

    /// <summary>Returns the non-receiver parameter symbols of the constructor invoked by <paramref name="ctor"/>.</summary>
    private List<ParameterSymbol> GetConstructorParameters(ConstructorCallExpression ctor)
    {
        if (!context.ResolvedTree.TryGetReference(ctor, out var handle))
            return [];

        return context.GetSymbol(handle) is FunctionSymbol ctorMethod &&
               (ResolutionContext.IsConstructorMethod(context, ctorMethod) ||
                ResolutionContext.IsAsyncConstructorMethod(context, ctorMethod))
            ? MaterializeParameters(ctorMethod.Parameters, dropLeadingReceiver: true)
            : [];
    }

    /// <summary>Returns the effective parameter list (excluding bound receivers) for a function, method, or callable-operator invocation.</summary>
    private List<ParameterSymbol> GetCallParameters(CallExpression call)
    {
        if (context.ResolvedTree.TryGetReference(call.Callee, out var handle))
        {
            switch (context.GetSymbol(handle))
            {
                case FunctionSymbol method when method.IsMethod:
                    return MaterializeParameters(
                        method.Parameters,
                        dropLeadingReceiver: !method.Flags.HasFlag(FunctionFlags.Static) &&
                                             !context.ResolvedTree.IsUnboundTypeMethodCall(call));
                case FunctionSymbol function:
                    return MaterializeParameters(function.Parameters, dropLeadingReceiver: false);
            }
        }

        if (context.ResolvedTree.TryGetReference(call, out var opHandle) &&
            context.GetSymbol(opHandle) is FunctionSymbol callableMethod)
        {
            return MaterializeParameters(callableMethod.Parameters, dropLeadingReceiver: true);
        }

        return [];
    }

    /// <summary>Determines whether <paramref name="type"/> is a safe reference or safe alias type.</summary>
    private static bool IsSafeBorrow(TypeRef type) => TypeRef.UnwrapDyn(type).SpecialType is ReferenceSemanticType or AliasSemanticType { IsUnsafe: false };

    /// <summary>
    /// Evaluates a place strictly as a read, for example the receiver needed to reach a member.
    /// </summary>
    private void LowerPlaceEvaluation(Expression expression, Scope scope)
    {
        if (TryGetPlace(expression, scope, out var place))
        {
            Emit(OwnershipStatementKind.Use, place, expression.GetSpan() ?? default, expression.GetSource(), OwnershipUseKind.Read, origin: expression);
            return;
        }
        LowerValue(expression, scope);
    }

    /// <summary>
    /// Converts an lvalue-like expression into a storage root plus projections when it remains in
    /// the safe ownership domain.
    /// </summary>
    /// <remarks>
    /// Names, fields, indices, and safe dereferences are places. A raw-pointer dereference is
    /// intentionally not a place: using it opts into unsafe aliasing and escapes borrow tracking.
    /// </remarks>
    private bool TryGetPlace(Expression expression, Scope scope, out Place place)
    {
        switch (expression)
        {
            case ParenthesizedExpression parenthesized:
                return TryGetPlace(parenthesized.Expression, scope, out place);

            case AsExpression asExpr when
                TypeRef.UnwrapDyn(context.GetExpressionType(asExpr) ?? TypeRef.Unresolved).SpecialType is ReferenceSemanticType or PointerSemanticType or AliasSemanticType or ConformanceSemanticType:
                return TryGetPlace(asExpr.Expression, scope, out place);

            case NamedExpression named:
                if (TryGetStorageSymbol(named, scope, out var storage))
                {
                    place = new Place(storage);
                    if (storage is ParameterSymbol { IsAlias: true })
                        place = place.Dereference();
                    return true;
                }
                break;

            case MemberAccessExpression member when
                context.ResolvedTree.TryGetTupleElementAccess(member, out int tupleElemIndex) &&
                TryGetPlace(member.Expression, scope, out var tupleRecv):
                var tupleRecvType = context.GetExpressionType(member.Expression) ?? TypeRef.Unresolved;
                if (ownership.IsOwningIndirection(tupleRecvType, out _))
                {
                    place = tupleRecv.Dereference().ProjectTupleElement(tupleElemIndex);
                }
                else if (member.Dot.Kind == TokenKind.MinusGreaterThan)
                {
                    var unwrappedTupleRecv = TypeRef.UnwrapDyn(tupleRecvType);
                    bool isBuiltIn = unwrappedTupleRecv.SpecialType is ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType;
                    bool isPureTupleDeref = isBuiltIn || ImplementsPureDeref(unwrappedTupleRecv);
                    place = tupleRecv.Dereference(isCustomDeref: !isPureTupleDeref).ProjectTupleElement(tupleElemIndex);
                }
                else
                {
                    place = tupleRecv.ProjectTupleElement(tupleElemIndex);
                }
                return true;

            case MemberAccessExpression member when
                context.ResolvedTree.TryGetReference(member, out var fieldHandle) &&
                fieldHandle.Kind == SymbolKind.Field &&
                TryGetPlace(member.Expression, scope, out var receiver):
                var recvType = context.GetExpressionType(member.Expression) ?? TypeRef.Unresolved;
                var fieldSym = context.GetFieldSymbol(fieldHandle);
                bool fieldOnWrapper = recvType.Handle is { } rh && fieldSym?.Parent is { } fp && context.UnwrapAlias(rh) == context.UnwrapAlias(fp);
                if (!fieldOnWrapper && ownership.IsOwningIndirection(recvType, out _))
                {
                    place = receiver.Dereference().ProjectField(fieldHandle);
                    return true;
                }
                if (!fieldOnWrapper && member.Dot.Kind == TokenKind.MinusGreaterThan)
                {
                    var unwrappedRecv = TypeRef.UnwrapDyn(recvType);
                    bool isBuiltIn = unwrappedRecv.SpecialType is ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType;
                    bool isPureDeref = isBuiltIn || ImplementsPureDeref(unwrappedRecv);
                    place = receiver.Dereference(isCustomDeref: !isPureDeref).ProjectField(fieldHandle);
                    return true;
                }
                place = receiver.ProjectField(fieldHandle);
                return true;

            case IndexExpression index when TryGetPlace(index.Expression, scope, out var indexed):
            {
                int constIdx = -1;
                if (index.Arguments.Count == 1)
                {
                    var folded = Passes.ConstantFoldingPass.Evaluate(index.Arguments[0], context);
                    if (folded.Kind == ConstantValueKind.Int && folded.AsInt >= 0 && folded.AsInt <= int.MaxValue)
                        constIdx = (int)folded.AsInt;
                }
                place = indexed.ProjectIndex(constIdx);
                return true;
            }

            case GenericIndexExpression genIdx when TryGetPlace(genIdx.Expression, scope, out var genIndexed):
                place = genIndexed.ProjectIndex();
                return true;

            case PackIndexExpression packIdx when
                context.ResolvedTree.TryGetPackIndexAccess(packIdx, out var packInfo) &&
                packIdx.Expression is MemberAccessExpression packMae &&
                TryGetPlace(packMae.Expression, scope, out var packRecv):
                place = packInfo.ConcreteIndex is { } pIdx
                    ? packRecv.ProjectTupleElement(pIdx)
                    : packRecv.ProjectField(ResolutionContext.FindHandleInScope(packInfo.Field));
                return true;

            case UnaryExpression unary when unary.OperatorToken.Kind == TokenKind.Asterisk:
            {
                // A raw pointer dereference deliberately crosses the safe lifetime boundary.
                // Do not manufacture a tracked place from it; unsafe code owns that risk.
                var opType = TypeRef.UnwrapDyn(context.GetRequiredExpressionType(unary.Operand));
                if (opType.SpecialType is PointerSemanticType)
                    break;
                if (TryGetPlace(unary.Operand, scope, out var pointer))
                {
                    bool isBuiltIn = opType.SpecialType is ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType;
                    bool isPureDeref = isBuiltIn || ImplementsPureDeref(opType);
                    place = pointer.Dereference(isCustomDeref: !isPureDeref);
                    return true;
                }
                break;
            }

            default:
                break;
        }

        place = default;
        return false;
    }

    /// <summary>
    /// Resolves a name to automatic storage, including the special receiver alias <c>this</c>.
    /// </summary>
    /// <remarks>
    /// Local handles are callable-relative and cannot always be recovered through the global
    /// context. The lexical scope fallback preserves the local symbol object used as place identity.
    /// </remarks>
    private bool TryResolveOutLetLocal(OutLetExpression outLet, Scope scope, out LocalVariableSymbol local)
    {
        if (context.ResolvedTree.TryGetReference(outLet, out var outSymH))
        {
            if (context.GetSymbol(outSymH) is LocalVariableSymbol resolved)
            {
                local = resolved;
                return true;
            }

            if (outSymH.Kind == SymbolKind.Variable &&
                !outSymH.IsSink &&
                body.ContainingSymbol is { Kind: SymbolKind.Function } fnH &&
                context.GetFunctionSymbol(fnH) is { } fn &&
                (uint)outSymH.RowIndex < (uint)fn.LocalVariables.Count)
            {
                local = fn.LocalVariables[outSymH.RowIndex];
                return true;
            }
        }

        var part = new SymbolPart(outLet.Identifier, 0, context.GetSyntaxContext(outLet));
        foreach (var entry in scope[new SymbolName(part)])
        {
            if (entry.Symbol is LocalVariableSymbol scopedLocal)
            {
                local = scopedLocal;
                return true;
            }
        }

        local = null!;
        return false;
    }

    private bool TryGetStorageSymbol(NamedExpression named, Scope scope, out Symbol storage)
    {
        if (named.Identifier.MatchingKind == MatchingKeywordKind.This && receiverParameter is not null)
        {
            storage = receiverParameter;
            return true;
        }

        if (context.ResolvedTree.TryGetReference(named, out var handle) && context.GetSymbol(handle) is { } resolved && IsStorageSymbol(resolved))
        {
            storage = resolved;
            return true;
        }

        // Local handles are function-relative, so ResolveContext deliberately cannot look them up
        // globally.  Resolve again through the lexical scope to retain the actual symbol identity.
        var part = new SymbolPart(named.Identifier, named is GenericNameExpression generic ? generic.GenericArguments.Count : 0, context.GetSyntaxContext(named));
        storage = null!;
        foreach (var entry in scope[new SymbolName(part)])
        {
            if (IsStorageSymbol(entry.Symbol))
            {
                storage = entry.Symbol;
                return true;
            }
        }
        return false;
    }

    // Field/global initialization belongs to construction and module initialization analyses.
    // This body-local pass owns only automatic locals and parameters; fields are represented as
    // projections once their receiver is itself a tracked place.
    /// <summary>Determines whether <paramref name="symbol"/> represents automatic local or parameter storage tracked by body-local ownership.</summary>
    private static bool IsStorageSymbol(Symbol symbol) => symbol is LocalVariableSymbol or ParameterSymbol;

    /// <summary>
    /// Selects Copy, Move, or Read for a place evaluation using ownership classification.
    /// </summary>
    /// <remarks>
    /// A pointer/reference/alias receiver is read-only from the ownership pass's perspective:
    /// consuming receiver semantics require an explicit future lowering representation.
    /// </remarks>
    private OwnershipUseKind GetUseKind(Expression expression, Place place)
    {
        // `this` is a source alias to the implicit/explicit receiver storage.  It is never
        // silently consumed merely because expression resolution presents its underlying Self
        // type; a consuming receiver will be represented explicitly in a later lowering slice.
        if (ReferenceEquals(place.Root, receiverParameter) && receiverParameter is not null && TypeRef.UnwrapDyn(receiverParameter.Type).SpecialType is AliasSemanticType or ReferenceSemanticType or PointerSemanticType)
            return OwnershipUseKind.Read;

        TypeRef type = context.GetRequiredExpressionType(expression);
        return ownership.Classify(type) == OwnershipKind.Copy ? OwnershipUseKind.Copy : OwnershipUseKind.Move;
    }

    /// <summary>Pushes a new lexical scope frame onto the active storage stack.</summary>
    private void BeginScope() => scopes.Push([]);

    /// <summary>Closes the innermost lexical scope and emits reverse-declaration storage deaths.</summary>
    private void EndScope()
    {
        if (scopes.Count == 0)
            return;

        var frame = scopes.Pop();
        for (int i = frame.Count - 1; i >= 0; i--)
        {
            var local = frame[i];
            Emit(OwnershipStatementKind.StorageDead, new Place(local), GetSymbolSpan(local), GetSymbolSource(local));
        }
    }

    /// <summary>
    /// Emits cleanup boundaries for every currently open scope before a return terminator.
    /// </summary>
    /// <remarks>The scopes remain on the lowering stack because unreachable source still needs a CFG block.</remarks>
    private void ExitAllScopes()
    {
        foreach (var frame in scopes)
        {
            for (int i = frame.Count - 1; i >= 0; i--)
            {
                var local = frame[i];
                Emit(OwnershipStatementKind.StorageDead, new Place(local), GetSymbolSpan(local), GetSymbolSource(local));
            }
        }
    }

    /// <summary>Returns the declaration <see cref="TextSpan"/> for a local variable or parameter symbol.</summary>
    private static TextSpan GetSymbolSpan(Symbol symbol) => symbol switch
    {
        LocalVariableSymbol local => local.Syntax?.GetSpan() ?? default,
        ParameterSymbol parameter => parameter.Syntax?.GetSpan() ?? default,
        _ => default
    };

    /// <summary>Returns the declaring <see cref="SourceText"/> for a local variable or parameter symbol.</summary>
    private static SourceText? GetSymbolSource(Symbol symbol) => symbol switch
    {
        LocalVariableSymbol local => local.Syntax?.GetSource(),
        ParameterSymbol parameter => parameter.Syntax?.GetSource(),
        _ => null
    };

    /// <summary>
    /// Appends one source-attributed storage effect to the current ownership block.
    /// </summary>
    /// <remarks>
    /// <paramref name="origin"/> is retained for escape analysis; <paramref name="loanOwner"/>
    /// distinguishes a named loan from an ephemeral call borrow.
    /// </remarks>
    private void Emit(OwnershipStatementKind kind, Place place, TextSpan span, SourceText? source, OwnershipUseKind? useKind = null, BorrowKind? borrowKind = null, Symbol? loanOwner = null, bool conditional = false, SyntaxNode? origin = null, bool isReturnUse = false, bool requiresInitProof = false) =>
        current.Statements.Add(new OwnershipStatement(kind, place, span, source, useKind, borrowKind, loanOwner, conditional, origin, isReturnUse, requiresInitProof));

    /// <summary>Connects <paramref name="block"/> to <see cref="OwnershipBody.Exit"/> if it has not already been terminated.</summary>
    private void ConnectFallthroughToExit(OwnershipBlock block) => ConnectFallthrough(block, body.Exit);

    /// <summary>Connects an unfinished block without overwriting an explicit branch or return.</summary>
    private static void ConnectFallthrough(OwnershipBlock from, OwnershipBlock to)
    {
        if (from.Terminator.Kind != OwnershipTerminatorKind.Unreachable)
            return;
        from.Terminator = OwnershipTerminator.Fallthrough(to);
        from.AddSuccessor(to);
    }
}
