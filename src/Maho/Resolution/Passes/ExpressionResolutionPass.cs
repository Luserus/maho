using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Inference;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Pass 5 of semantic resolution: Expression Type Binding, Operator Resolution, and Eager/Retroactive Literal Collapsing.
/// <para>
/// Responsibilities:
/// <list type="bullet">
///   <item><description>Binds every expression in function/method/accessor bodies and variable/field initializers to its semantic <see cref="TypeRef"/>.</description></item>
///   <item><description>Dispatches operators (<c>+</c>, <c>-</c>, <c>*</c>, <c>==</c>, indexers, callables, etc.) strictly through discovered operator traits (<c>[OperatorFunction]</c>).</description></item>
///   <item><description>Performs zero constant-folding: expressions resolve to AST operator invocation nodes rather than pre-calculated constants.</description></item>
///   <item><description>Implements eager, retroactive literal collapsing: unsuffixed literals start as unconstrained scalar types (<see cref="CompileTimeLiteralType"/>) and collapse into the first concrete lvalue type encountered, retroactively resolving all operations chained on them.</description></item>
///   <item><description>Enforces sequential eager collapsing: subsequent uses retain the collapsed type, emitting argument mismatch diagnostics if incompatible.</description></item>
///   <item><description>Resolves canonical booleans (<c>true</c>/<c>false</c>) directly to canonical <c>bool</c> without literal polymorphism.</description></item>
///   <item><description>Resolves <c>this</c> to the enclosing type handle within non-static methods, constructors, and property accessors.</description></item>
///   <item><description>Resolves two-phase object allocation and construction (<c>New</c>/<c>Put</c> allocation followed by <c>Ctor</c> construction).</description></item>
/// </list>
/// </para>
/// </summary>
internal sealed partial class ExpressionResolutionPass : ResolutionPass
{
    private ResolutionContext context = null!;

    // Cached primitive handles for zero-allocation checks
    private SymbolHandle? hInt8, hInt16, hInt32, hInt64, hInt128, hNInt;
    private SymbolHandle? hUInt8, hUInt16, hUInt32, hUInt64, hUInt128, hNUInt;
    private SymbolHandle? hFloat16, hFloat32, hFloat64, hFloat128;
    private SymbolHandle? hBool, hChar, hStr;

    private TypeRef voidType = TypeRef.EmptyTuple;
    private TypeRef boolType = TypeRef.Unresolved;
    private int constValueDepth;

    /// <summary>
    /// Incrementally resolves expressions, types, and operator bindings for a single callable body.
    /// </summary>
    internal void ResolveSingleBody(ResolutionContext ctx, SymbolHandle callableHandle, FunctionBlockBody body, Scope bodyScope, TypeRef expectedReturnType)
    {
        context = ctx;
        visitedBodies.Clear();
        visitedDeclarations.Clear();
        scopedNamespaceChains.Clear();
        namespaceChains.Clear();
        memberAccessReceivers.Clear();
        reportedUnresolvedNames.Clear();
        uncollapsedLocals.Clear();
        inference.Clear();
        expectedExpressionTypes.Clear();
        lambdaCapturedSymbols.Clear();
        ResetExtensionCache();
        ResetOperatorCaches();
        CacheIntrinsicHandles();
        ResolveFunctionBody(body, bodyScope, callableHandle, expectedReturnType);
    }

    /// <summary>Checks whether the specified type handle refers to a <c>const</c>-only type.</summary>
    private bool IsConstTypeOwner(SymbolHandle? typeHandle) =>
        typeHandle is { } h && context.GetTypeSymbol(h)?.Flags.HasFlag(TypeFlags.ConstOnly) == true;

    /// <summary>Tracks visited function bodies to avoid redundant evaluation across multiple traversal passes.</summary>
    private readonly HashSet<FunctionBody> visitedBodies = [];

    /// <summary>Tracks visited variable declarations to avoid redundant evaluation across multiple traversal passes.</summary>
    private readonly HashSet<VariableDeclaration> visitedDeclarations = [];

    /// <summary>Tracks intermediate module-rooted namespace chains (<c>ModA::Ns</c> or <c>ModA::Ns.Sub</c>) across member access steps.</summary>
    private readonly Dictionary<Expression, List<(ResolutionContext Module, NamespaceTrieNode Node)>> scopedNamespaceChains = [];

    /// <summary>Tracks intermediate unqualified/using-relative namespace chains (<c>Std</c>, <c>Std.IO</c>, or <c>IO</c> under <c>using Std;</c>) across member access steps.</summary>
    private readonly Dictionary<Expression, List<NamespaceTrieNode>> namespaceChains = [];

    /// <summary>Tracks expressions currently being resolved as the receiver of a <see cref="MemberAccessExpression"/>.</summary>
    private readonly HashSet<Expression> memberAccessReceivers = [];

    /// <summary>Tracks identifier expressions that already reported <c>MH2017</c> to avoid duplicate diagnostics on re-evaluation.</summary>
    private readonly HashSet<SyntaxNode> reportedUnresolvedNames = [];

    /// <summary>
    /// Tracks local variables declared with unconstrained literals (<c>var x = 10;</c>) mapped to their initializer AST node,
    /// enabling retroactive type propagation when an assignment or operator subsequently collapses the variable.
    /// </summary>
    private readonly Dictionary<LocalVariableSymbol, SyntaxNode> uncollapsedLocals = new();

    /// <summary>Expected target types for contextual type propagation into lambdas and expressions.</summary>
    private readonly Dictionary<Expression, TypeRef> expectedExpressionTypes = new();

    /// <summary>Tracks captured outer symbols for active lambda expressions.</summary>
    private readonly Stack<HashSet<Symbol>> lambdaCapturedSymbols = new();

    /// <summary>Lexical scopes of currently resolving lambda expressions.</summary>
    private readonly Stack<Scope> activeLambdaScopes = new();

    /// <summary>Tracks return expression types encountered in lambda block bodies.</summary>
    private readonly Stack<List<TypeRef>> lambdaReturnTypes = new();

    /// <summary>Tracks current property accessor kind being resolved (get/set), if any.</summary>
    private PropertyAccessorKind? currentAccessorKind;

    /// <summary>Tracks active LHS expressions of simple <c>=</c> assignments so property getter receiver checks skip write-only targets.</summary>
    private readonly HashSet<Expression> simpleAssignmentLhsTargets = [];

    /// <summary>Tracks expressions evaluated in a mutable place position (compound assignments, <c>++</c>/<c>--</c>, mutable <c>&amp;</c>) so <c>&lt;...&gt;</c> prefers <c>GenericGetMut</c>.</summary>
    private readonly HashSet<Expression> mutableGenericIndexTargets = [];

    /// <summary>Tracks uninitialized top-level locals already assigned once (top-level statements bypass Ownership passes).</summary>
    private readonly HashSet<SymbolHandle> assignedTopLevelLocals = [];

    /// <summary>Tracks loop-header-declared locals (initialized on loop entry without a syntactic initializer).</summary>
    private readonly HashSet<SymbolHandle> loopDeclaredLocals = [];

    private int currentCatchDepth = 0;
    private bool inFinallyBlock = false;

    /// <summary>
    /// Executes Pass 5: binds expression types, dispatches operators against library traits,
    /// and resolves retroactive literal collapsing across all statements.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        this.context = context;
        currentCatchDepth = 0;
        inFinallyBlock = false;
        assignedTopLevelLocals.Clear();
        loopDeclaredLocals.Clear();
        namespaceChains.Clear();
        memberAccessReceivers.Clear();
        ResetExtensionCache();
        ResetOperatorCaches();
        CacheIntrinsicHandles();

        // 1. Resolve constants first so top-level statements and array initializers see folded values
        int constCount = context.ConstantSymbols.Count;
        for (int i = 0; i < constCount; i++)
        {
            var constant = context.ConstantSymbols[i];
            context.CurrentTreeFilePath = constant.Syntax?.GetSource()?.FilePath ?? context.GetSymbolTreeFilePath(context.MakeHandle(EishoCodec.TableId.ConstDef, i));
            ResolveConstant(constant);
        }

        // 1.5. Resolve top-level statements / main scope locals
        ResolveTopLevelStatements();

        // 2. Resolve global variable initializers
        int globalCount = context.GlobalVariableSymbols.Count;
        for (int i = 0; i < globalCount; i++)
        {
            var global = context.GlobalVariableSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(EishoCodec.TableId.GlobalDef, i));
            if (global.Syntax is { } varDecl && visitedDeclarations.Add(varDecl))
                ResolveVariableDeclaration(varDecl, global.EnclosingScope, default);
        }

        // 3. Resolve field initializers
        int fieldCount = context.FieldSymbols.Count;
        for (int i = 0; i < fieldCount; i++)
        {
            var field = context.FieldSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(EishoCodec.TableId.FieldDef, i));
            if (field.Syntax is { } varDecl && visitedDeclarations.Add(varDecl))
                ResolveVariableDeclaration(varDecl, field.EnclosingScope, default);
        }

        // 4. Collect and resolve function bodies
        // Keep const bodies, proc macros, local functions, and bodies containing Lambdas or EnumVariantPatterns sequential
        // (lambdas synthesize closure types/conformances; EnumVariantPattern creates local symbols).
        List<BodyWorkItem>? parallelItems = null;
        List<BodyWorkItem>? sequentialItems = null;

        int funcCount = context.FunctionSymbols.Count;
        for (int i = 0; i < funcCount; i++)
        {
            var function = context.FunctionSymbols[i];
            if (!function.IsFreeFunction)
                continue;
            if (context.IsPhase1Staging &&
                !function.Flags.HasFlag(FunctionFlags.Const) &&
                !function.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !function.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                function.IntrinsicConstSignature is null)
                continue;

            var fnHandle = context.MakeHandle(EishoCodec.TableId.FuncDef, i);
            if (function.Syntax is { } syntax && visitedBodies.Add(syntax.Body))
            {
                var filePath = context.GetSymbolTreeFilePath(fnHandle);
                var scope = context.GetSyntaxScope(syntax.Body, GetOwnedScope(fnHandle, function));
                bool isConst = function.Flags.HasFlag(FunctionFlags.Const);
                var item = new BodyWorkItem(fnHandle, syntax.Body, scope, function.ReturnType, filePath, isConst, BaseClause: null, AccessorKind: null);
                if (isConst || ContainsSequentialOnlySyntax(syntax.Body))
                {
                    sequentialItems ??= [];
                    sequentialItems.Add(item);
                }
                else
                {
                    parallelItems ??= [];
                    parallelItems.Add(item);
                }
            }
        }

        // 4b. Resolve procedural macro bodies sequentially
        int procMacroCount = context.ProcMacroSymbols.Count;
        for (int i = 0; i < procMacroCount; i++)
        {
            var procMacro = context.ProcMacroSymbols[i];
            var pmHandle = context.MakeHandle(SymbolKind.ProcMacro, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(pmHandle);
            if (procMacro.Syntax.Body is { } body && visitedBodies.Add(body))
            {
                var scope = context.GetSyntaxScope(body, GetOwnedScope(pmHandle, procMacro));
                constValueDepth++;
                try { ResolveFunctionBody(body, scope, pmHandle, procMacro.ReturnType); }
                finally { constValueDepth--; }
            }
        }

        // 5. Collect method bodies
        for (int i = 0; i < funcCount; i++)
        {
            var method = context.FunctionSymbols[i];
            if (!method.IsMethod && !method.IsLocal)
                continue;
            if (context.IsPhase1Staging &&
                !method.Flags.HasFlag(FunctionFlags.Const) &&
                !method.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !method.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                method.IntrinsicConstSignature is null &&
                !IsConstTypeOwner(method.Parent))
                continue;

            var mHandle = context.MakeHandle(EishoCodec.TableId.FuncDef, i);
            if (method.Syntax is { } syntax && visitedBodies.Add(syntax.Body))
            {
                var filePath = context.GetSymbolTreeFilePath(mHandle);
                var scope = context.GetSyntaxScope(syntax.Body, GetOwnedScope(mHandle, method));
                bool isConstMethod = method.Flags.HasFlag(FunctionFlags.Const) || IsConstTypeOwner(method.Parent);
                var baseClause = syntax.Signature.BaseClause;
                var item = new BodyWorkItem(mHandle, syntax.Body, scope, method.ReturnType, filePath, isConstMethod, baseClause, AccessorKind: null);
                if (method.IsLocal || isConstMethod || ContainsSequentialOnlySyntax(syntax.Body) || (baseClause is not null && ContainsSequentialOnlySyntax(baseClause)))
                {
                    sequentialItems ??= [];
                    sequentialItems.Add(item);
                }
                else
                {
                    parallelItems ??= [];
                    parallelItems.Add(item);
                }
            }
        }

        // 6. Collect property accessors
        int propCount = context.PropertySymbols.Count;
        for (int i = 0; i < propCount; i++)
        {
            var property = context.PropertySymbols[i];
            if (context.IsPhase1Staging &&
                !property.Flags.HasFlag(FunctionFlags.Const) &&
                !property.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !property.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                property.IntrinsicConstSignature is null &&
                !IsConstTypeOwner(property.Parent))
                continue;

            var propHandle = context.MakeHandle(EishoCodec.TableId.PropertyDef, i);
            if (property.Syntax is { } syntax)
            {
                var filePath = context.GetSymbolTreeFilePath(propHandle);
                bool isConstOwner = property.Flags.HasFlag(FunctionFlags.Const) || IsConstTypeOwner(property.Parent);
                foreach (var accessor in syntax.Body.Accessors)
                {
                    if (visitedBodies.Add(accessor.Body))
                    {
                        var scope = context.GetSyntaxScope(accessor.Body, property.EnclosingScope);
                        var expectedReturn = accessor.Kind is PropertyAccessorKind.Get ? property.Type : voidType;
                        var accFlags = accessor.Modifiers.Count > 0 ? property.Flags : (accessor.Kind == PropertyAccessorKind.Get ? property.GetterFlags : property.SetterFlags);
                        bool isConstAccessor = isConstOwner || accFlags.HasFlag(FunctionFlags.Const);
                        var item = new BodyWorkItem(propHandle, accessor.Body, scope, expectedReturn, filePath, isConstAccessor, BaseClause: null, AccessorKind: accessor.Kind);
                        if (isConstAccessor || ContainsSequentialOnlySyntax(accessor.Body))
                        {
                            sequentialItems ??= [];
                            sequentialItems.Add(item);
                        }
                        else
                        {
                            parallelItems ??= [];
                            parallelItems.Add(item);
                        }
                    }
                }
            }
        }

        if (parallelItems is { Count: >= ParallelBodyThreshold })
        {
            EnsureExtensionCache();
            int diagStart = context.Diagnostics.Count;
            var profiler = context.Profiler;
            context.IsParallelExpressionPass = true;
            context.ResolvedTree.IsParallel = true;
            try
            {
                System.Threading.Tasks.Parallel.For(
                    0,
                    parallelItems.Count,
                    () =>
                    {
                        var worker = new ExpressionResolutionPass();
                        worker.InitWorkerFrom(this);
                        long allocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0L;
                        return (Worker: worker, AllocStart: allocStart);
                    },
                    (i, _, state) =>
                    {
                        state.Worker.ExecuteBodyWorkItem(parallelItems[i]);
                        return state;
                    },
                    state =>
                    {
                        if (profiler is not null)
                            profiler.RecordWorkerAlloc(GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
                    });
            }
            finally
            {
                context.ResolvedTree.IsParallel = false;
                context.IsParallelExpressionPass = false;
            }
            context.Diagnostics.SortSince(diagStart);
        }
        else if (parallelItems is not null)
        {
            for (int i = 0; i < parallelItems.Count; i++)
                ExecuteBodyWorkItem(parallelItems[i]);
        }

        if (sequentialItems is not null)
        {
            int seqDiagStart = context.Diagnostics.Count;
            for (int i = 0; i < sequentialItems.Count; i++)
                ExecuteBodyWorkItem(sequentialItems[i]);
            if (parallelItems is { Count: >= ParallelBodyThreshold })
                context.Diagnostics.SortSince(seqDiagStart);
        }

        context.CurrentTreeFilePath = null;
    }

    private const int ParallelBodyThreshold = 16;

    private readonly record struct BodyWorkItem(
        SymbolHandle Handle,
        FunctionBody Body,
        Scope Scope,
        TypeRef ExpectedReturnType,
        string? FilePath,
        bool IsConst,
        BaseInitializerClause? BaseClause,
        PropertyAccessorKind? AccessorKind);

    private void InitWorkerFrom(ExpressionResolutionPass source)
    {
        context = source.context;
        hInt8 = source.hInt8;
        hInt16 = source.hInt16;
        hInt32 = source.hInt32;
        hInt64 = source.hInt64;
        hInt128 = source.hInt128;
        hNInt = source.hNInt;
        hUInt8 = source.hUInt8;
        hUInt16 = source.hUInt16;
        hUInt32 = source.hUInt32;
        hUInt64 = source.hUInt64;
        hUInt128 = source.hUInt128;
        hNUInt = source.hNUInt;
        hFloat16 = source.hFloat16;
        hFloat32 = source.hFloat32;
        hFloat64 = source.hFloat64;
        hFloat128 = source.hFloat128;
        hBool = source.hBool;
        hChar = source.hChar;
        hStr = source.hStr;
        voidType = source.voidType;
        boolType = source.boolType;
        cachedVisibleExtensions = source.cachedVisibleExtensions;
        cachedExtensionsByTarget = source.cachedExtensionsByTarget;
        cachedUnindexedExtensions = source.cachedUnindexedExtensions;
    }

    private void ExecuteBodyWorkItem(BodyWorkItem item)
    {
        context.CurrentTreeFilePath = item.FilePath;
        if (item.IsConst)
            constValueDepth++;
        if (item.AccessorKind is { } accKind)
            currentAccessorKind = accKind;
        try
        {
            if (item.BaseClause is { } baseClause)
            {
                foreach (var init in baseClause.Initializers)
                {
                    foreach (var arg in init.Arguments)
                        ResolveExpression(arg, item.Scope, item.Handle);
                }
            }
            ResolveFunctionBody(item.Body, item.Scope, item.Handle, item.ExpectedReturnType);
        }
        finally
        {
            if (item.AccessorKind is not null)
                currentAccessorKind = null;
            if (item.IsConst)
                constValueDepth--;
        }
    }

    private static bool ContainsSequentialOnlySyntax(SyntaxNode root)
    {
        var visitor = new SequentialOnlySyntaxVisitor();
        visitor.Visit(root);
        return visitor.Found;
    }

    private struct SequentialOnlySyntaxVisitor : ISyntaxChildVisitor
    {
        public bool Found;

        public void Visit(SyntaxNode node)
        {
            if (Found || node is Token)
                return;
            if (node is LambdaExpression or EnumVariantPattern or FunctionDeclaration)
            {
                Found = true;
                return;
            }
            SyntaxSpan.VisitChildren(node, ref this);
        }

        public void Visit(string propertyName, SyntaxNode child) => Visit(child);
    }

    /// <summary>
    /// Caches handles to discovered intrinsic primitives in local fields for fast zero-allocation checks.
    /// Includes name-based fallbacks for unit test environments that do not register full intrinsic metadata.
    /// </summary>
    private void CacheIntrinsicHandles()
    {
        var intrinsics = context.DiscoveredIntrinsics;
        if (intrinsics.TryGet(KnownIntrinsics.Int8, out var h1)) hInt8 = h1;
        if (intrinsics.TryGet(KnownIntrinsics.Int16, out var h2)) hInt16 = h2;
        if (intrinsics.TryGet(KnownIntrinsics.Int32, out var h3)) hInt32 = h3;
        if (intrinsics.TryGet(KnownIntrinsics.Int64, out var h4)) hInt64 = h4;
        if (intrinsics.TryGet(KnownIntrinsics.Int128, out var h5)) hInt128 = h5;
        if (intrinsics.TryGet(KnownIntrinsics.NInt, out var h6)) hNInt = h6;

        if (intrinsics.TryGet(KnownIntrinsics.UInt8, out var uh1)) hUInt8 = uh1;
        if (intrinsics.TryGet(KnownIntrinsics.UInt16, out var uh2)) hUInt16 = uh2;
        if (intrinsics.TryGet(KnownIntrinsics.UInt32, out var uh3)) hUInt32 = uh3;
        if (intrinsics.TryGet(KnownIntrinsics.UInt64, out var uh4)) hUInt64 = uh4;
        if (intrinsics.TryGet(KnownIntrinsics.UInt128, out var uh5)) hUInt128 = uh5;
        if (intrinsics.TryGet(KnownIntrinsics.NUInt, out var uh6)) hNUInt = uh6;

        if (intrinsics.TryGet(KnownIntrinsics.Float16, out var f1)) hFloat16 = f1;
        if (intrinsics.TryGet(KnownIntrinsics.Float32, out var f2)) hFloat32 = f2;
        if (intrinsics.TryGet(KnownIntrinsics.Float64, out var f3)) hFloat64 = f3;
        if (intrinsics.TryGet(KnownIntrinsics.Float128, out var f4)) hFloat128 = f4;

        if (intrinsics.TryGet(KnownIntrinsics.Bool, out var b))
        {
            hBool = b;
            boolType = TypeRef.Resolved(b);
        }

        if (intrinsics.TryGet(KnownIntrinsics.Char, out var c)) hChar = c;
        if (intrinsics.TryGet(KnownIntrinsics.Str, out var s)) hStr = s;
    }

    /// <summary>Checks whether a type reference corresponds to a signed integer primitive.</summary>
    private bool IsSignedInteger(TypeRef t) =>
        t.Handle is { } rawH && (context.UnwrapAlias(rawH)) is var h && (h == hInt8 || h == hInt16 || h == hInt32 || h == hInt64 || h == hInt128 || h == hNInt);

    /// <summary>Checks whether a type reference corresponds to an unsigned integer primitive.</summary>
    private bool IsUnsignedInteger(TypeRef t) =>
        t.Handle is { } rawH && (context.UnwrapAlias(rawH)) is var h && (h == hUInt8 || h == hUInt16 || h == hUInt32 || h == hUInt64 || h == hUInt128 || h == hNUInt);

    /// <summary>Checks whether a type reference corresponds to any integer primitive.</summary>
    private bool IsInteger(TypeRef t) => IsSignedInteger(t) || IsUnsignedInteger(t);

    /// <summary>Checks whether a type reference corresponds to a floating-point primitive.</summary>
    private bool IsFloatingPoint(TypeRef t) =>
        t.Handle is { } rawH && (context.UnwrapAlias(rawH)) is var h && (h == hFloat16 || h == hFloat32 || h == hFloat64 || h == hFloat128);

    /// <summary>Checks whether a type reference is numeric (integer or floating-point).</summary>
    private bool IsNumeric(TypeRef t) => IsInteger(t) || IsFloatingPoint(t);

    /// <summary>Checks whether a type reference corresponds to canonical boolean.</summary>
    private bool IsBool(TypeRef t) => t.Handle is { } rawH && context.UnwrapAlias(rawH) == hBool;

    /// <summary>Checks whether a type reference corresponds to empty tuple ().</summary>
    private bool IsVoidType(TypeRef t) => t.IsEmptyTuple;

    /// <summary>Retrieves the lexical child scope owned by a handle, or returns <paramref name="symbol"/>'s enclosing scope.</summary>
    private static Scope GetOwnedScope(SymbolHandle handle, Symbol symbol) =>
        symbol.EnclosingScope.GetChildScope(handle) ?? symbol.EnclosingScope;

    /// <summary>Resolves the handle of <paramref name="symbol"/> from its enclosing scope table (O(1) via <see cref="Scope.SymbolsByName"/>).</summary>
    private static SymbolHandle FindHandle(Symbol symbol) =>
        ResolutionContext.FindHandleInScope(symbol);

    private static Scope GetOwnedScope(Symbol symbol) =>
        GetOwnedScope(FindHandle(symbol), symbol);

    /// <summary>
    /// Resolves top-level statements across compilation units that opted into top-level execution.
    /// Traverses statements under the synthetic <c>&lt;ModuleInit&gt;</c> function and collapses remaining unconstrained locals.
    /// </summary>
    private void ResolveTopLevelStatements()
    {
        foreach (var tree in context.SyntaxTrees)
        {
            if (tree.Root is CompilationUnit unit && unit.EnablesTopLevelStatements)
            {
                context.CurrentTreeFilePath = tree.FilePath;
                var scope = context.GetSyntaxScope(unit, context.GlobalScope);
                SymbolHandle? moduleInit = null;
                Scope statementScope = scope;

                for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
                {
                    var function = context.FunctionSymbols[fi];
                    if (function.Syntax is null && ReferenceEquals(function.EnclosingScope, scope))
                    {
                        var fh = context.MakeHandle(EishoCodec.TableId.FuncDef, fi);
                        moduleInit = fh;
                        statementScope = GetOwnedScope(fh, function);
                        break;
                    }
                }

                ResolveTopLevelMembers(unit.Members, statementScope, moduleInit ?? default);
                CollapseRemainingLocals(statementScope, moduleInit ?? default);
            }
        }
        context.CurrentTreeFilePath = null;
    }

    /// <summary>
    /// Recursively resolves top-level statements and member declarations (blocks, namespaces, expressions).
    /// </summary>
    private void ResolveTopLevelMembers(IReadOnlyList<TopLevel> members, Scope scope, SymbolHandle moduleInit)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case TopLevelBlockDeclaration block:
                    ResolveTopLevelMembers(block.Members, context.GetSyntaxScope(block, scope), moduleInit);
                    break;
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody body:
                    ResolveTopLevelMembers(body.Members, context.GetSyntaxScope(body, scope), moduleInit);
                    break;
                case TopLevelVariableDeclaration varDecl:
                    ResolveVariableDeclaration(varDecl.Declaration, scope, moduleInit);
                    break;
                case TopLevelExpressionStatement exprStmt:
                    var topType = ResolveExpression(exprStmt.Expression, scope, moduleInit);
                    CheckDiscardedMustUse(exprStmt.Expression, topType);
                    break;
                case TopLevelReturnStatement retStmt:
                    if (retStmt.Statement.Expression is { } retExpr)
                        ResolveExpression(retExpr, scope, moduleInit);
                    break;
                case TopLevelThrowStatement throwStmt:
                    ResolveTopLevelThrowStatement(throwStmt, scope, moduleInit);
                    break;
            }
        }
    }

    /// <summary>
    /// Resolves all statements within a function, method, or accessor body.
    /// Traverses statements in lexical sequence, binding types, resolving operators, and performing eager literal collapsing.
    /// At the end of the body, triggers <see cref="CollapseRemainingLocals"/> to collapse any locals that remained unconstrained.
    /// </summary>
    /// <param name="body">The AST function body.</param>
    /// <param name="scope">The lexical scope for the body.</param>
    /// <param name="containingFunction">Symbol handle of the containing callable.</param>
    /// <param name="expectedReturnType">The expected return type of the callable.</param>
    private void ResolveFunctionBody(FunctionBody body, Scope scope, SymbolHandle containingFunction, TypeRef expectedReturnType)
    {
        inference.Clear();
        int pushedEqs = context.PushActiveTypeEqualities(containingFunction);
        if (context.GetFunctionSymbol(containingFunction)?.Parent is { } eqParentH)
            pushedEqs += context.PushActiveTypeEqualities(eqParentH);
        var pushedImplied = context.PushActiveImpliedBounds(containingFunction);
        try
        {
            if (body is FunctionBlockBody block)
            {
                foreach (var local in block.Locals)
                    ResolveLocal(local, scope, containingFunction, expectedReturnType);
            }
            else if (body is FunctionLambdaBody lambda)
            {
                ResolveLocal(lambda.Statement, scope, containingFunction, expectedReturnType);
            }

            FinalizeBodyInference(scope, containingFunction);
        }
        finally
        {
            ResolutionContext.PopActiveImpliedBounds(pushedImplied);
            ResolutionContext.PopActiveTypeEqualities(pushedEqs);
            inference.Clear();
        }
    }

    /// <summary>
    /// Dispatches and resolves an individual local statement (expression statement, return, local variable declaration, goto).
    /// </summary>
    private void ResolveLocal(Local local, Scope scope, SymbolHandle containingFunction, TypeRef expectedReturnType)
    {
        switch (local)
        {
            case LocalExpressionStatement exprStmt:
                var t = ResolveExpression(exprStmt.Expression, scope, containingFunction);

                // If expression statement evaluates to an uncollapsed literal:
                // - If it is the final expression of a typed function, collapse to expectedReturnType.
                // - Otherwise, because its result is discarded with no target lvalue, collapse to default intrinsic.
                if ((t.IsLiteral || ContainsUncollapsedLiteral(t)) &&
                    (constValueDepth == 0 || (exprStmt.IsFinalExpression && !expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError && !expectedReturnType.IsLiteral)))
                {
                    bool hasExplicitReturn = exprStmt.IsFinalExpression && !expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError && !expectedReturnType.IsOpaque;
                    var targetType = hasExplicitReturn
                        ? expectedReturnType
                        : CollapseLiteralToDefault(t);
                    t = CollapseExpression(exprStmt.Expression, targetType, scope, containingFunction, allowDefaultUnconstrained: !hasExplicitReturn);
                }

                // Final expression acts as implicit return: verify type compatibility against expected return type
                if (exprStmt.IsFinalExpression && !expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError && !t.IsUnresolved && !t.IsError)
                {
                    if (expectedReturnType.SpecialType is OpaqueSemanticType opFinal)
                    {
                        if (!opFinal.TargetTrait.IsAssignableFrom(t, context))
                        {
                            context.Diagnostics.ReportReturnTypeMismatch(
                                exprStmt.Expression.GetSpan() ?? default,
                                t.ToQualifiedString(context),
                                opFinal.TargetTrait.ToQualifiedString(context),
                                exprLabel: t.ToLabelString(context, scope),
                                returnLabel: opFinal.ToDisplayString(context),
                                source: exprStmt.GetSource());
                        }
                        else if (context.OpaqueReturnConcreteTypes.TryGetValue(opFinal.OwnerCallable, out var prevFinal) &&
                                 !prevFinal.Equals(t))
                        {
                            context.Diagnostics.ReportError(
                                "MH0342",
                                $"opaque return type '{opFinal.ToDisplayString(context)}' must return a single concrete type across all paths (got '{t.ToDisplayString(context)}', previously '{prevFinal.ToDisplayString(context)}'); use a trait reference ('{opFinal.TargetTrait.ToDisplayString(context)} mut&'), 'Box<{opFinal.TargetTrait.ToDisplayString(context)}>', or an enum for multiple concrete types",
                                exprStmt.Expression.GetSpan() ?? default,
                                exprStmt.GetSource());
                        }
                        else
                        {
                            context.OpaqueReturnConcreteTypes[opFinal.OwnerCallable] = t;
                        }
                    }
                    else if (!expectedReturnType.IsAssignableFrom(t, context))
                    {
                        context.Diagnostics.ReportReturnTypeMismatch(
                            exprStmt.Expression.GetSpan() ?? default,
                            t.ToQualifiedString(context),
                            expectedReturnType.ToQualifiedString(context),
                            exprLabel: t.ToLabelString(context, scope),
                            returnLabel: expectedReturnType.ToLabelString(context, scope),
                            source: exprStmt.GetSource());
                    }
                }
                if (!exprStmt.IsFinalExpression)
                    CheckDiscardedMustUse(exprStmt.Expression, t);
                break;

            case LocalReturnStatement returnStmt:
                ResolveReturnStatement(returnStmt, scope, containingFunction, expectedReturnType);
                break;

            case LocalThrowStatement throwStmt:
                ResolveThrowStatement(throwStmt, scope, containingFunction);
                break;

            case LocalVariableDeclarationStatement varStmt:
                ResolveVariableDeclaration(varStmt.Declaration, scope, containingFunction);
                break;

            case LocalConstantDeclaration constStmt:
                ResolveConstantDeclaration(constStmt.Declaration, scope, containingFunction);
                break;

            case LocalYieldStatement yieldStmt:
                ResolveYieldStatement(yieldStmt, scope, containingFunction);
                break;

            case LocalGotoStatement:
                break;

            case LocalConditionalDirectiveStatement condStmt:
                foreach (var br in condStmt.Branches)
                {
                    Scope branchScope = context.GetSyntaxScope(br, scope);
                    foreach (var inner in br.Statements)
                        ResolveLocal(inner, branchScope, containingFunction, expectedReturnType);
                }
                break;
        }
    }

    /// <summary>
    /// Resolves and type-checks a <see cref="LocalReturnStatement"/> against the containing function's return type.
    /// <para>
    /// If the returned expression is an uncollapsed literal, it is collapsed retroactively against <paramref name="expectedReturnType"/>.
    /// If concrete, assignability is checked, falling back to implicit conversion operators (<c>[OperatorFunction("ImplicitCast")]</c>).
    /// Emits diagnostic <c>MH2006</c> if a return type mismatch occurs.
    /// </para>
    /// </summary>
    private void ResolveReturnStatement(LocalReturnStatement returnStmt, Scope scope, SymbolHandle containingFunction, TypeRef expectedReturnType)
    {
        if (inFinallyBlock)
        {
            context.Diagnostics.ReportControlLeavesFinally(returnStmt.Statement.Keyword.Span, "return", returnStmt.GetSource());
        }

        TextSpan span;

        if (returnStmt.Statement.Expression is { } expr)
        {
            if (!expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError && !expectedReturnType.IsLiteral && !expectedReturnType.IsOpaque)
                expectedExpressionTypes[expr] = expectedReturnType;

            var returnedType = ResolveExpression(expr, scope, containingFunction);
            span = expr.GetSpan() ?? returnStmt.Statement.Keyword.Span;

            if (returnedType.IsError || returnedType.Kind == TypeRefKind.Error)
                return;

            if (expectedReturnType.SpecialType is OpaqueSemanticType opRet)
            {
                if (!opRet.TargetTrait.IsAssignableFrom(returnedType, context))
                {
                    context.Diagnostics.ReportReturnTypeMismatch(
                        span,
                        returnedType.ToQualifiedString(context),
                        opRet.TargetTrait.ToQualifiedString(context),
                        exprLabel: returnedType.ToLabelString(context, scope),
                        returnLabel: opRet.ToDisplayString(context),
                        source: returnStmt.GetSource());
                }
                else if (context.OpaqueReturnConcreteTypes.TryGetValue(opRet.OwnerCallable, out var prevConcrete) &&
                         !prevConcrete.Equals(returnedType))
                {
                    context.Diagnostics.ReportError(
                        "MH0342",
                        $"opaque return type '{opRet.ToDisplayString(context)}' must return a single concrete type across all paths (got '{returnedType.ToDisplayString(context)}', previously '{prevConcrete.ToDisplayString(context)}'); use a trait reference ('{opRet.TargetTrait.ToDisplayString(context)} mut&'), 'Box<{opRet.TargetTrait.ToDisplayString(context)}>', or an enum for multiple concrete types",
                        span,
                        returnStmt.GetSource());
                }
                else
                {
                    context.OpaqueReturnConcreteTypes[opRet.OwnerCallable] = returnedType;
                }
                return;
            }

            if (lambdaReturnTypes.Count > 0)
                lambdaReturnTypes.Peek().Add(returnedType);

            if (expectedReturnType.IsNever(context))
            {
                context.Diagnostics.ReportReturnTypeMismatch(
                    span,
                    returnedType.ToQualifiedString(context),
                    "!",
                    exprLabel: returnedType.ToLabelString(context, scope),
                    returnLabel: "!",
                    source: returnStmt.GetSource());
                return;
            }

            if (!expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError)
            {
                if (InferenceContext.ContainsTypeVar(returnedType))
                {
                    if (!TryUnifyInference(expectedReturnType, returnedType, span, returnStmt.GetSource(), scope))
                        return;
                    if (expr.GetSpan() is not null)
                        inference.TrackExpression(expr, -1);
                }
                else if (returnedType.IsLiteral || ContainsUncollapsedLiteral(returnedType))
                {
                    // Retroactively collapse the returned literal into the expected return type
                    var collapsed = CollapseExpression(expr, expectedReturnType, scope, containingFunction);
                    if (collapsed.IsError)
                    {
                        context.Diagnostics.ReportReturnTypeMismatch(
                            span,
                            returnedType.ToQualifiedString(context),
                            expectedReturnType.ToQualifiedString(context),
                            exprLabel: returnedType.ToLabelString(context, scope),
                            returnLabel: expectedReturnType.ToLabelString(context, scope),
                            source: returnStmt.GetSource());
                    }
                }
                else if (!IsAssignableOrImplicitCast(expectedReturnType, returnedType, expr))
                {
                    if (TypeRef.IsNonContiguousSplitBase(expectedReturnType, returnedType, context, out var splitBaseName))
                    {
                        context.Diagnostics.ReportNonContiguousBaseConversion(
                            span,
                            splitBaseName!,
                            returnStmt.GetSource());
                    }
                    else
                    {
                        context.Diagnostics.ReportReturnTypeMismatch(
                            span,
                            returnedType.ToQualifiedString(context),
                            expectedReturnType.ToQualifiedString(context),
                            exprLabel: returnedType.ToLabelString(context, scope),
                            returnLabel: expectedReturnType.ToLabelString(context, scope),
                            source: returnStmt.GetSource());
                    }
                }
                else
                {
                    var unwrappedReturnExpr = UnwrapParentheses(returnStmt.Statement.Expression);
                    TraitConformance? chosenConf = ValidateConformanceConversion(
                        returnedType,
                        expectedReturnType,
                        returnStmt.Statement.Expression,
                        scope,
                        containingFunction);

                    if (chosenConf is null &&
                        context.ResolvedTree.TryGetConformance(unwrappedReturnExpr, out var existingConf) &&
                        existingConf is not null)
                    {
                        chosenConf = existingConf;
                    }

                    if (chosenConf is not null)
                    {
                        context.ResolvedTree.AddConformance(returnStmt.Statement.Expression, chosenConf);
                    }
                }
            }
        }
        else
        {
            // Bare return statement (return;) must only appear in void-returning functions
            span = returnStmt.Statement.Keyword.Span;

            if (lambdaReturnTypes.Count > 0)
                lambdaReturnTypes.Peek().Add(voidType);

            if (expectedReturnType.IsNever(context))
            {
                context.Diagnostics.ReportReturnTypeMismatch(
                    span,
                    "()",
                    "!",
                    exprLabel: "()",
                    returnLabel: "!",
                    source: returnStmt.GetSource());
                return;
            }

            if (!expectedReturnType.IsInferred && !expectedReturnType.IsUnresolved && !expectedReturnType.IsError)
            {
                if (!IsVoidType(expectedReturnType))
                {
                    context.Diagnostics.ReportReturnTypeMismatch(
                        span,
                        "()",
                        expectedReturnType.ToQualifiedString(context),
                        exprLabel: "()",
                        returnLabel: expectedReturnType.ToLabelString(context, scope),
                        source: returnStmt.GetSource());
                }
            }
        }
    }

    /// <summary>
    /// Resolves a local <c>throw</c> statement, validating the thrown expression type against <see cref="KnownIntrinsics.Throwable"/>
    /// or ensuring a bare rethrow appears inside a <c>catch</c> block.
    /// </summary>
    /// <param name="throwStmt">The local throw statement syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void ResolveThrowStatement(LocalThrowStatement throwStmt, Scope scope, SymbolHandle containingFunction)
    {
        if (throwStmt.Statement.Expression is { } expr)
        {
            var thrownType = ResolveExpression(expr, scope, containingFunction);
            if (thrownType.IsError || thrownType.Kind == TypeRefKind.Error)
                return;

            ValidateThrownType(thrownType, expr.GetSpan() ?? throwStmt.Statement.Keyword.Span, scope, throwStmt.GetSource());
        }
        else
        {
            if (currentCatchDepth <= 0)
                context.Diagnostics.ReportBareThrowOutsideCatch(throwStmt.Statement.Keyword.Span, throwStmt.GetSource());
        }
    }

    /// <summary>
    /// Resolves a top-level <c>throw</c> statement, validating the thrown expression type or reporting bare throws outside <c>catch</c>.
    /// </summary>
    /// <param name="throwStmt">The top-level throw statement syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="moduleInit">Handle to the synthetic top-level <c>&lt;ModuleInit&gt;</c> function.</param>
    private void CheckDiscardedMustUse(Expression expr, TypeRef exprType)
    {
        if (exprType.IsError || exprType.IsUnresolved || exprType.IsInferred || exprType.IsEmptyTuple || exprType.IsNever(context))
            return;

        if (expr is ParenthesizedExpression paren)
        {
            CheckDiscardedMustUse(paren.Expression, exprType);
            return;
        }

        if (expr is not CallExpression call)
            return;

        if (!context.ResolvedTree.TryGetReference(call, out var calleeH) &&
            !context.ResolvedTree.TryGetReference(call.Callee, out calleeH))
        {
            return;
        }

        if (context.GetFunctionSymbol(calleeH) is { MustUseReason: { } reason } fn)
        {
            context.Diagnostics.ReportMustUseIgnored(
                call.GetSpan() ?? default,
                fn.Name.Text,
                reason,
                call.GetSource());
        }
    }

    private void ResolveTopLevelThrowStatement(TopLevelThrowStatement throwStmt, Scope scope, SymbolHandle moduleInit)
    {
        if (throwStmt.Statement.Expression is { } expr)
        {
            var thrownType = ResolveExpression(expr, scope, moduleInit);
            if (thrownType.IsError || thrownType.Kind == TypeRefKind.Error)
                return;

            ValidateThrownType(thrownType, expr.GetSpan() ?? throwStmt.Statement.Keyword.Span, scope, throwStmt.GetSource());
        }
        else
        {
            if (currentCatchDepth <= 0)
                context.Diagnostics.ReportBareThrowOutsideCatch(throwStmt.Statement.Keyword.Span, throwStmt.GetSource());
        }
    }

    /// <summary>
    /// Validates that a thrown value is not a reference, pointer, or alias indirection and is assignable to <see cref="KnownIntrinsics.Throwable"/>.
    /// </summary>
    /// <param name="thrownType">The resolved type of the thrown expression.</param>
    /// <param name="span">The source span used for error reporting.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="source">The source text containing the throw statement.</param>
    private void ValidateThrownType(TypeRef thrownType, TextSpan span, Scope scope, SourceText? source)
    {
        if (thrownType.Kind == TypeRefKind.Error)
            return;

        bool isRefOrPointer = TypeRef.UnwrapDyn(thrownType).SpecialType is ReferenceSemanticType or PointerSemanticType or AliasSemanticType;
        if (!isRefOrPointer && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Reference, out var refHandle) && thrownType.Handle == refHandle)
            isRefOrPointer = true;
        if (!isRefOrPointer && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutableReference, out var mutRefHandle) && thrownType.Handle == mutRefHandle)
            isRefOrPointer = true;
        if (!isRefOrPointer && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Pointer, out var ptrHandle) && thrownType.Handle == ptrHandle)
            isRefOrPointer = true;
        if (!isRefOrPointer && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutablePointer, out var mutPtrHandle) && thrownType.Handle == mutPtrHandle)
            isRefOrPointer = true;

        if (isRefOrPointer)
        {
            context.Diagnostics.ReportThrowMustBeValueOrMoved(span, thrownType.ToQualifiedString(context), source);
            return;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Throwable, out var throwableHandle))
        {
            var throwableType = TypeRef.Resolved(throwableHandle);
            if (!throwableType.IsAssignableFrom(thrownType, context))
            {
                context.Diagnostics.ReportTypeNotThrowable(
                    span,
                    thrownType.ToQualifiedString(context),
                    thrownType.ToLabelString(context, scope),
                    source);
            }
        }
        else
        {
            context.Diagnostics.ReportTypeNotThrowable(
                span,
                thrownType.ToQualifiedString(context),
                thrownType.ToLabelString(context, scope),
                source);
        }
    }

    /// <summary>
    /// Collapses an uncollapsed compile-time scalar literal type (<see cref="CompileTimeLiteralType"/>)
    /// into its default canonical intrinsic type:
    /// <list type="bullet">
    ///   <item><description><see cref="CompileTimeLiteralKind.Int"/> -> <c>int32</c></description></item>
    ///   <item><description><see cref="CompileTimeLiteralKind.Float"/> -> <c>float64</c></description></item>
    ///   <item><description><see cref="CompileTimeLiteralKind.Str"/> -> <c>&amp;Str</c></description></item>
    ///   <item><description><see cref="CompileTimeLiteralKind.Char"/> -> <c>char</c></description></item>
    /// </list>
    /// </summary>
    private TypeRef CollapseLiteralToDefault(TypeRef type)
    {
        if (type.IsLiteral && type.SpecialType is CompileTimeLiteralType lit)
        {
            return lit.LiteralKind switch
            {
                CompileTimeLiteralKind.Int => hInt32 is { } h ? TypeRef.Resolved(h) : TypeRef.Inferred,
                CompileTimeLiteralKind.Float => hFloat64 is { } h ? TypeRef.Resolved(h) : TypeRef.Inferred,
                CompileTimeLiteralKind.Str => hStr is { } h ? TypeRef.Reference(TypeRef.Resolved(h), lifetime: LifetimeRef.Static) : TypeRef.Inferred,
                CompileTimeLiteralKind.Char => hChar is { } h ? TypeRef.Resolved(h) : TypeRef.Inferred,
                _ => TypeRef.Inferred
            };
        }

        if (type.SpecialType is ArraySemanticType arr && ContainsUncollapsedLiteral(arr.ElementType))
        {
            var collapsedElem = CollapseLiteralToDefault(arr.ElementType);
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH);
            return TypeRef.Array(collapsedElem, [.. arr.Sizes], arrH != default ? arrH : null);
        }

        if (type.SpecialType is SliceSemanticType sl && ContainsUncollapsedLiteral(sl.ElementType))
        {
            var collapsedElem = CollapseLiteralToDefault(sl.ElementType);
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH);
            return TypeRef.Slice(collapsedElem, sl.Dimension, sliceH != default ? sliceH : null);
        }

        if (type.SpecialType is OptionalSemanticType opt && ContainsUncollapsedLiteral(opt.ElementType))
        {
            var collapsedElem = CollapseLiteralToDefault(opt.ElementType);
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH);
            return TypeRef.Optional(collapsedElem, optH != default ? optH : null);
        }

        if (type.SpecialType is TupleSemanticType tup && tup.Elements.Any(e => ContainsUncollapsedLiteral(e.Type)))
        {
            var collapsedElems = tup.Elements
                .Select(e => new TupleElement(CollapseLiteralToDefault(e.Type), e.Name))
                .ToList();
            return TypeRef.Tuple(collapsedElems);
        }

        return type;
    }

    /// <summary>
    /// Resolves variable declarations (both tuple destructuring and single variable declarators).
    /// <para>
    /// Program Flow:
    /// <list type="number">
    ///   <item><description>Tuple Destructuring (<c>var (a, b) = expr;</c>): Resolves RHS, validates arity against <see cref="TupleSemanticType"/>, and assigns element types to targets.</description></item>
    ///   <item><description>Inferred Declarator (<c>var x = expr;</c>): If RHS is an unconstrained literal, records in <see cref="uncollapsedLocals"/> for retroactive propagation; otherwise assigns concrete type.</description></item>
    ///   <item><description>Explicitly Typed Declarator (<c>Concrete x = expr;</c>): If RHS is an unconstrained literal, immediately collapses it to the target type via <see cref="CollapseExpression"/>; otherwise verifies assignability or implicit conversion operators (<c>MH2003</c>).</description></item>
    ///   <item><description>Uninitialized Inferred Variable (<c>var x;</c>): Reports <c>MH2008</c>.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    /// <summary>Returns whether <paramref name="expr"/> is an rvalue/temporary expression (not a direct lvalue storage place).</summary>
    private static bool IsRValueExpression(Expression expr)
    {
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;

        return expr switch
        {
            IdentifierNameExpression => false,
            MemberAccessExpression => false,
            IndexExpression => false,
            GenericIndexExpression => false,
            ScopeResolutionExpression => false,
            UnaryExpression u when u.OperatorToken.Kind is TokenKind.Asterisk or TokenKind.Ampersand => false,
            _ => true
        };
    }

    private void ResolveVariableDeclaration(VariableDeclaration declaration, Scope scope, SymbolHandle containingFunction)
    {
        var declarator = declaration.Declarator;
        if (declarator.Identifier is TupleName tupleName)
        {
            // Tuple destructuring declaration: var (a, b) = expr;
            if (declarator.Initializer?.Initializer is { } initExpr)
            {
                var initType = ResolveExpression(initExpr, scope, containingFunction);
                if (TryResolveDeconstructTuple(initType, out var tupleSemantic, out var deconstructMethod))
                {
                    if (deconstructMethod != default)
                        context.ResolvedTree.AddReference(declaration, deconstructMethod);

                    if (tupleName.Elements.Count != tupleSemantic!.Elements.Count)
                    {
                        context.Diagnostics.ReportTupleDestructureMismatch(
                            tupleName.GetSpan() ?? default,
                            $"expected {tupleName.Elements.Count} elements, but initializer provides {tupleSemantic.Elements.Count}",
                            declaration.GetSource());
                    }

                    for (int i = 0; i < tupleName.Elements.Count && i < tupleSemantic.Elements.Count; i++)
                    {
                        var elemName = context.GetScopedSymbolName(tupleName.Elements[i]).Last;
                        var elemSym = ResolveLocalOrFieldSymbol(scope, elemName);
                        if (elemSym is null)
                            continue;

                        var elemTargetType = GetVariableSymbolType(elemSym);
                        var elemRhsType = tupleSemantic.Elements[i].Type;
                        if (elemTargetType?.IsInferred == true)
                        {
                            var elemType = CollapseLiteralToDefault(elemRhsType);
                            if (elemType.IsResolved || elemType.IsSpecial)
                                SetVariableSymbolType(elemSym, elemType);
                        }
                        else if (elemTargetType is { } et && !et.IsInferred && !et.IsUnresolved && !et.IsError &&
                                 !elemRhsType.IsInferred && !elemRhsType.IsUnresolved && !elemRhsType.IsError)
                        {
                            var collapsedElem = elemRhsType.IsLiteral && initExpr is TupleExpression tupInit && i < tupInit.Arguments.Count
                                ? CollapseExpression(tupInit.Arguments[i], et, scope, containingFunction)
                                : elemRhsType;
                            if (!collapsedElem.IsError && !IsAssignableOrImplicitCast(et, collapsedElem, initExpr))
                            {
                                context.Diagnostics.ReportAssignmentTypeMismatch(
                                    tupleName.Elements[i].GetSpan() ?? initExpr.GetSpan() ?? default,
                                    elemRhsType.ToQualifiedString(context),
                                    et.ToQualifiedString(context),
                                    rhsLabel: elemRhsType.ToLabelString(context, scope),
                                    lhsLabel: et.ToLabelString(context, scope),
                                    source: declaration.GetSource());
                            }
                        }
                    }
                }
                else if (!initType.IsError && !initType.IsInferred && !initType.IsUnresolved)
                {
                    context.Diagnostics.ReportTupleDestructureMismatch(
                        declarator.Initializer.GetSpan() ?? default,
                        $"cannot destructure non-tuple expression of type '{initType.ToDisplayString(context)}'",
                        declaration.GetSource());
                }
            }
        }
        else
        {
            var name = context.GetScopedSymbolName(declarator.Identifier).Last;
            var sym = ResolveLocalOrFieldSymbol(scope, name);
            var symType = sym is not null ? GetVariableSymbolType(sym) : null;

            if (declarator.Initializer?.Initializer is { } initExpr)
            {
                if (symType is { IsInferred: false } targetType)
                    expectedExpressionTypes[initExpr] = targetType;

                var initType = ResolveExpression(initExpr, scope, containingFunction);
                if (sym is not null && symType?.IsInferred == true)
                {
                    // Inferred local variable:
                    // - If initialized from a TypeVar (e.g. `let y = x;`), link `y` to the same TypeVar via lazy entry.
                    // - If initialized from unconstrained literal (or literal collection), track in both InferenceContext
                    //   (when inside a body with active type variables) and uncollapsedLocals for retroactive propagation.
                    if (InferenceContext.ContainsTypeVar(initType))
                    {
                        if (sym is LocalVariableSymbol lazyAliasLocal)
                        {
                            var entry = inference.RegisterLazyLocal(lazyAliasLocal, declaration, scope, containingFunction);
                            TryUnifyInference(TypeRef.TypeVar(entry.VarId), initType, initExpr.GetSpan() ?? declarator.GetSpan() ?? default, declaration.GetSource(), scope, lazyAliasLocal);
                        }
                        else
                        {
                            SetVariableSymbolType(sym, initType);
                        }
                    }
                    else if (ContainsUncollapsedLiteral(initType))
                    {
                        if (sym is LocalVariableSymbol litLocal && constValueDepth == 0 && initType.IsLiteral && initType.AsLiteral is { } litObj)
                        {
                            var entry = inference.RegisterLazyLocal(litLocal, declaration, scope, containingFunction);
                            entry.IsUsed = false;
                            inference.TryUnify(TypeRef.TypeVar(entry.VarId), initType, context, IsLiteralCompatibleForUnify, out _);
                            inference.AddDeferredObligation(new DeferredObligation(
                                DeferredObligationKind.LiteralLocalCollapse,
                                initExpr,
                                TypeRef.TypeVar(entry.VarId),
                                initType,
                                scope,
                                containingFunction,
                                litLocal,
                                initExpr.GetSpan() ?? declarator.GetSpan() ?? default,
                                declaration.GetSource()));
                        }
                        else
                        {
                            SetVariableSymbolType(sym, initType);
                            if (sym is LocalVariableSymbol localSym)
                                uncollapsedLocals[localSym] = initExpr;
                        }
                    }
                    else if (initType.IsResolved || initType.IsSpecial)
                    {
                        SetVariableSymbolType(sym, initType);
                        if (sym is LocalVariableSymbol)
                        {
                            if (!initType.IsError && !initType.IsSized(context))
                            {
                                context.Diagnostics.ReportUnsizedTypeNotAllowed(
                                    declarator.Identifier.GetSpan() ?? declarator.GetSpan() ?? default,
                                    initType.ToDisplayString(context),
                                    "as a local variable",
                                    declaration.GetSource());
                            }
                            else
                            {
                                CheckManagedLocalVariableBoundary(initType, declarator.Identifier.GetSpan() ?? declarator.GetSpan() ?? default, name.Text, containingFunction, declaration.GetSource());
                            }
                        }
                    }
                }
                else if (sym is not null && symType is { } st && !st.IsInferred && !st.IsUnresolved && !st.IsError)
                {
                    if (sym is LocalVariableSymbol)
                    {
                        if (!st.IsSized(context))
                        {
                            context.Diagnostics.ReportUnsizedTypeNotAllowed(
                                declaration.Type?.GetSpan() ?? declarator.GetSpan() ?? default,
                                st.ToDisplayString(context),
                                "as a local variable",
                                declaration.GetSource());
                        }
                        else
                        {
                            CheckManagedLocalVariableBoundary(st, declaration.Type?.GetSpan() ?? declarator.GetSpan() ?? default, name.Text, containingFunction, declaration.GetSource());
                        }
                    }

                    if (initExpr is CollectionExpression colExpr)
                    {
                        TypeCheckCollectionExpression(colExpr, st, scope, containingFunction, declarator);
                        SetVariableSymbolType(sym, st);
                    }
                    else if (!initType.IsInferred && !initType.IsUnresolved && !initType.IsError)
                    {
                        if (InferenceContext.ContainsTypeVar(initType))
                        {
                            TryUnifyInference(st, initType, initExpr.GetSpan() ?? default, declaration.GetSource(), scope);
                        }
                        // Explicitly typed variable:
                        // If initialized from unconstrained literal (or literal collection), immediately collapse literal to target type
                        else if (ContainsUncollapsedLiteral(initType))
                    {
                        var collapsed = CollapseExpression(initExpr, st, scope, containingFunction);
                        if (collapsed.IsError || !IsAssignableOrImplicitCast(st, collapsed, initExpr))
                        {
                            context.Diagnostics.ReportAssignmentTypeMismatch(
                                initExpr.GetSpan() ?? default,
                                initType.ToQualifiedString(context),
                                st.ToQualifiedString(context),
                                rhsLabel: initType.ToLabelString(context, scope),
                                lhsLabel: st.ToLabelString(context, scope),
                                source: declaration.GetSource());
                        }
                        else
                        {
                            ValidateConformanceConversion(collapsed, st, initExpr, scope, containingFunction);
                        }
                    }
                    else
                    {
                        if (TypeRef.UnwrapDyn(st).SpecialType is AliasSemanticType { IsRValue: true } rvalAlias)
                        {
                            if (!IsRValueExpression(initExpr))
                            {
                                context.Diagnostics.ReportRValueReferenceRequiresRValue(
                                    initExpr.GetSpan() ?? default,
                                    rvalAlias.ToDisplayString(context),
                                    declaration.GetSource());
                            }
                        }
                        else if (TypeRef.UnwrapDyn(st).SpecialType is AliasSemanticType { IsMutable: true } &&
                            !EvaluatePlaceWritability(initExpr, initType, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false))
                        {
                            context.Diagnostics.ReportCannotMutateImmutable(
                                initExpr.GetSpan() ?? default,
                                "alias target",
                                "mutable alias requires a 'mut' target",
                                declaration.GetSource());
                        }

                        // Type check explicit variable initialization: check assignability or implicit conversion
                        if (!IsAssignableOrImplicitCast(st, initType, initExpr))
                        {
                            if (TypeRef.IsNonContiguousSplitBase(st, initType, context, out var splitBaseName))
                            {
                                context.Diagnostics.ReportNonContiguousBaseConversion(
                                    initExpr.GetSpan() ?? default,
                                    splitBaseName!,
                                    declaration.GetSource());
                            }
                            else
                            {
                                context.Diagnostics.ReportAssignmentTypeMismatch(
                                    initExpr.GetSpan() ?? default,
                                    initType.ToQualifiedString(context),
                                    st.ToQualifiedString(context),
                                    rhsLabel: initType.ToLabelString(context, scope),
                                    lhsLabel: st.ToLabelString(context, scope),
                                    source: declaration.GetSource());
                            }
                        }
                        else
                        {
                            ValidateConformanceConversion(initType, st, initExpr, scope, containingFunction);
                        }
                    }
                }
            }
            }
            else if (sym is LocalVariableSymbol && symType is { IsInferred: false, IsUnresolved: false, IsError: false } uninitType)
            {
                if (!uninitType.IsSized(context))
                {
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(
                        declaration.Type?.GetSpan() ?? declarator.GetSpan() ?? default,
                        uninitType.ToDisplayString(context),
                        "as a local variable",
                        declaration.GetSource());
                }
                else
                {
                    CheckManagedLocalVariableBoundary(uninitType, declaration.Type?.GetSpan() ?? declarator.GetSpan() ?? default, name.Text, containingFunction, declaration.GetSource());
                }
            }
            else if (sym is LocalVariableSymbol lazyLocal && symType?.IsInferred == true && constValueDepth == 0)
            {
                // Phase 1 lazy `let x;`: allocate a fresh type inference variable ?T_i instead of emitting MH2008 eagerly.
                inference.RegisterLazyLocal(lazyLocal, declaration, scope, containingFunction);
            }
            else if (sym is not null && symType?.IsInferred == true)
            {
                // Non-local inferred variable (or const-eval context) without initializer cannot determine type.
                context.Diagnostics.ReportCannotInferType(
                    declarator.Identifier.GetSpan() ?? default,
                    name.Text,
                    declaration.GetSource());
            }
        }
    }

    /// <summary>
    /// Looks up a variable symbol (local, field, or global) in the given lexical scope matching the specified name.
    /// </summary>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="name">The symbol name part including hygiene identifier.</param>
    /// <returns>The matching variable symbol, or <see langword="null"/> if none is declared.</returns>
    private Symbol? ResolveLocalOrFieldSymbol(Scope scope, SymbolPart name)
    {
        var syms = scope[new SymbolName(name)];
        foreach (var entry in syms)
        {
            if (entry.Symbol is LocalVariableSymbol or FieldSymbol or GlobalVariableSymbol)
                return entry.Symbol;
        }
        return null;
    }

    /// <summary>
    /// Sets the resolved type on a variable symbol (local, field, or global).
    /// </summary>
    /// <param name="sym">The variable symbol to update.</param>
    /// <param name="type">The resolved semantic type.</param>
    private static void SetVariableSymbolType(Symbol sym, TypeRef type)
    {
        switch (sym)
        {
            case LocalVariableSymbol local: local.Type = type; break;
            case FieldSymbol field: field.Type = type; break;
            case GlobalVariableSymbol global: global.Type = type; break;
        }
    }

    /// <summary>
    /// Retrieves the current semantic type assigned to a variable symbol (local, field, or global).
    /// </summary>
    /// <param name="sym">The variable symbol to inspect.</param>
    /// <returns>The assigned <see cref="TypeRef"/>, or <see langword="null"/> if the symbol is not a variable.</returns>
    private static TypeRef? GetVariableSymbolType(Symbol sym) => sym switch
    {
        LocalVariableSymbol local => local.Type,
        FieldSymbol field => field.Type,
        GlobalVariableSymbol global => global.Type,
        _ => null
    };

    /// <summary>
    /// Resolves a top-level or member constant's initializer expression, collapsing literals or checking assignability against its declared type.
    /// </summary>
    /// <param name="constant">The constant symbol to resolve.</param>
    private bool inTraitConstantDefault;

    private void ResolveConstant(ConstantSymbol constant)
    {
        if (constant.Syntax is not { } syntax || syntax.Value is null)
            return;

        var constScope = context.GetSyntaxScope(syntax, constant.EnclosingScope);
        bool prevInTraitConst = inTraitConstantDefault;
        inTraitConstantDefault = constant.Parent != default &&
            context.GetTypeSymbol(context.UnwrapAlias(constant.Parent)) is { TypeKind: TypeKind.Trait };
        TypeRef valType;
        try
        {
            if (syntax.Type is not null && constant.Type.IsResolved)
                expectedExpressionTypes[syntax.Value] = constant.Type;
            valType = ResolveExpression(syntax.Value, constScope, default);
        }
        finally
        {
            inTraitConstantDefault = prevInTraitConst;
        }

        if (syntax.Type is null)
        {
            constant.Type = valType;
        }
        else
        {
            if (valType.IsLiteral && constant.Type.IsResolved)
            {
                CollapseExpression(syntax.Value, constant.Type, constScope, default);
            }
            else if (constant.Type.IsResolved && !constant.Type.IsAssignableFrom(valType, context))
            {
                context.Diagnostics.ReportAssignmentTypeMismatch(
                    syntax.Value.GetSpan() ?? default,
                    valType.ToQualifiedString(context),
                    constant.Type.ToQualifiedString(context),
                    source: syntax.Value.GetSource());
            }
        }
        if (constant.Value.Kind == ConstantValueKind.None)
        {
            var foldedConst = Passes.ConstantFoldingPass.Evaluate(syntax.Value, context);
            if (foldedConst.Kind != ConstantValueKind.None)
                constant.Value = foldedConst;
        }
    }

    /// <summary>
    /// Resolves a local constant declaration's value expression and binds or type-checks the declared <see cref="ConstantSymbol"/>.
    /// </summary>
    /// <param name="declaration">The constant declaration syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void ResolveConstantDeclaration(ConstantDeclaration declaration, Scope scope, SymbolHandle containingFunction)
    {
        var name = ResolutionContext.GetSymbolName(declaration.Identifier).Last;
        var syms = scope[new SymbolName(name)];
        ConstantSymbol? constant = null;
        foreach (var entry in syms)
        {
            if (entry.Symbol is ConstantSymbol c)
            {
                constant = c;
                break;
            }
        }

        if (declaration.Value is null)
            return;

        if (constant is not null && declaration.Type is not null && constant.Type.IsResolved)
            expectedExpressionTypes[declaration.Value] = constant.Type;

        var valType = ResolveExpression(declaration.Value, scope, containingFunction);

        if (constant is not null)
        {
            if (declaration.Type is null)
            {
                constant.Type = valType;
            }
            else
            {
                if (valType.IsLiteral && constant.Type.IsResolved)
                {
                    CollapseExpression(declaration.Value, constant.Type, scope, containingFunction);
                }
                else if (constant.Type.IsResolved && !constant.Type.IsAssignableFrom(valType, context))
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        declaration.Value.GetSpan() ?? default,
                        valType.ToQualifiedString(context),
                        constant.Type.ToQualifiedString(context),
                        source: declaration.Value.GetSource());
                }
            }
            if (constant.Value.Kind == ConstantValueKind.None)
            {
                var foldedLocalConst = Passes.ConstantFoldingPass.Evaluate(declaration.Value, context);
                if (foldedLocalConst.Kind != ConstantValueKind.None)
                    constant.Value = foldedLocalConst;
            }
        }
    }

    /// <summary>
    /// Validates and records an trait conformance conversion from <paramref name="srcType"/> to <paramref name="destType"/> at <paramref name="syntaxNode"/>.
    /// </summary>
    /// <param name="srcType">The source expression type.</param>
    /// <param name="destType">The target type or trait.</param>
    /// <param name="syntaxNode">The syntax node where the conversion occurs.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="explicitModuleQualifier">Optional module qualifier token disambiguating the conformance.</param>
    /// <returns>The resolved <see cref="TraitConformance"/> if found and valid; otherwise <see langword="null"/>.</returns>
    internal TraitConformance? ValidateConformanceConversion(
        TypeRef srcType,
        TypeRef destType,
        SyntaxNode syntaxNode,
        Scope scope,
        SymbolHandle containingFunction,
        Token? explicitModuleQualifier = null) =>
        ValidateConformanceConversion(srcType, destType, syntaxNode, scope, containingFunction, explicitModuleQualifier, out _);

    /// <summary>
    /// Validates and records an trait conformance conversion from <paramref name="srcType"/> to <paramref name="destType"/>,
    /// emitting diagnostics if the conformance is inaccessible or ambiguous and returning the lookup status.
    /// </summary>
    /// <param name="srcType">The source expression type.</param>
    /// <param name="destType">The target type or trait.</param>
    /// <param name="syntaxNode">The syntax node where the conversion occurs.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="explicitModuleQualifier">Optional module qualifier token disambiguating the conformance.</param>
    /// <param name="lookupStatus">Receives the conformance lookup outcome.</param>
    /// <returns>The resolved <see cref="TraitConformance"/> if found and valid; otherwise <see langword="null"/>.</returns>
    internal TraitConformance? ValidateConformanceConversion(
        TypeRef srcType,
        TypeRef destType,
        SyntaxNode syntaxNode,
        Scope scope,
        SymbolHandle containingFunction,
        Token? explicitModuleQualifier,
        out ResolutionContext.ConformanceLookupStatus lookupStatus)
    {
        if (srcType.IsError || destType.IsError || srcType.IsUnresolved || destType.IsUnresolved ||
            srcType.IsInferred || destType.IsInferred)
        {
            lookupStatus = ResolutionContext.ConformanceLookupStatus.NotApplicable;
            return null;
        }

        var (peeledSrc, peeledDest) = PeelDynIndirectionPair(srcType, destType);
        if (srcType.SpecialType is not PointerSemanticType || destType.SpecialType is not PointerSemanticType)
        {
            if (DeclarationResolutionPass.IsManagedType(context, peeledSrc) &&
                peeledDest.Handle is { } pdH &&
                context.GetSymbol(context.UnwrapAlias(pdH)) is TypeSymbol { TypeKind: TypeKind.Trait } destTrait &&
                !destTrait.Flags.HasFlag(TypeFlags.Managed) &&
                !context.IsBuiltInLayoutTrait(context.UnwrapAlias(pdH)) &&
                !(context.DiscoveredIntrinsics.TryGetKind(context.UnwrapAlias(pdH), out var trKind) &&
                  trKind is IntrinsicTypeKind.Transfer or IntrinsicTypeKind.Copy or IntrinsicTypeKind.Move))
            {
                context.Diagnostics.ReportManagedTraitSegregationError(
                    syntaxNode.GetSpan() ?? default,
                    $"managed type '{peeledSrc.ToDisplayString(context)}' cannot be coerced to unmanaged trait '{peeledDest.ToDisplayString(context)}'",
                    $"cannot coerce managed type to unmanaged trait '{peeledDest.ToDisplayString(context)}'",
                    "use a 'managed trait' or an unsafe pointer ('*') if unmanaged pointer casting is intended",
                    syntaxNode.GetSource());
            }
            else if (DeclarationResolutionPass.IsManagedType(context, peeledSrc) &&
                     peeledDest.Handle is { } mpdH &&
                     (context.IsBuiltInLayoutTrait(context.UnwrapAlias(mpdH)) ||
                      (context.DiscoveredIntrinsics.TryGetKind(context.UnwrapAlias(mpdH), out var mtrKind) &&
                       mtrKind is IntrinsicTypeKind.Transfer or IntrinsicTypeKind.Copy or IntrinsicTypeKind.Move)))
            {
                context.Diagnostics.ReportManagedTraitSegregationError(
                    syntaxNode.GetSpan() ?? default,
                    $"managed type '{peeledSrc.ToDisplayString(context)}' cannot be coerced to unmanaged trait '{peeledDest.ToDisplayString(context)}'",
                    $"cannot coerce managed type to unmanaged trait '{peeledDest.ToDisplayString(context)}'",
                    "primitive and transfer traits can constrain generic parameters but cannot hold managed values at runtime",
                    syntaxNode.GetSource());
            }
        }
        CheckBoxingOrManagedBoundary(peeledSrc, peeledDest, syntaxNode, containingFunction);
        var lookup = context.ResolveTraitConformance(
            peeledSrc,
            peeledDest,
            explicitModuleQualifier,
            scope,
            containingFunction);
        lookupStatus = lookup.Status;

        switch (lookup.Status)
        {
            case ResolutionContext.ConformanceLookupStatus.Found:
                context.ResolvedTree.AddConformance(syntaxNode, lookup.Conformance!);
                return lookup.Conformance;

            case ResolutionContext.ConformanceLookupStatus.Inaccessible:
                context.Diagnostics.ReportInaccessibleTraitConformance(
                    syntaxNode.GetSpan() ?? default,
                    TypeRef.UnwrapConformance(srcType).ToDisplayString(context),
                    lookup.Conformance!.TraitType.ToDisplayString(context),
                    lookup.Conformance.Accessibility.ToString().ToLowerInvariant(),
                    syntaxNode.GetSource());
                return null;

            case ResolutionContext.ConformanceLookupStatus.Ambiguous:
                context.Diagnostics.ReportAmbiguousTraitConformance(
                    syntaxNode.GetSpan() ?? default,
                    TypeRef.UnwrapConformance(srcType).ToDisplayString(context),
                    TypeRef.UnwrapConformance(destType).ToDisplayString(context),
                    lookup.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList(),
                    syntaxNode.GetSource());
                return null;

            case ResolutionContext.ConformanceLookupStatus.AmbiguousModule:
                context.Diagnostics.ReportAmbiguousModuleMember(
                    syntaxNode.GetSpan() ?? default,
                    lookup.AmbiguousModuleName!,
                    TypeRef.UnwrapConformance(destType).ToDisplayString(context),
                    syntaxNode.GetSource());
                return null;

            default:
                return null;
        }
    }

    /// <summary>
    /// Peels matching indirection wrappers (aliases, references, and pointers) from a source/destination type pair when the destination wraps an trait or <c>dyn</c> type.
    /// </summary>
    /// <param name="srcType">The source type.</param>
    /// <param name="destType">The destination type.</param>
    /// <returns>The peeled source and destination types ready for conformance lookup.</returns>
    private (TypeRef Src, TypeRef Dest) PeelDynIndirectionPair(TypeRef srcType, TypeRef destType)
    {
        bool IsTraitOrDyn(TypeRef tr) =>
            tr.SpecialType is DynSemanticType ||
            (tr.Handle is { } h && IsTraitSymbol(context, context.UnwrapAlias(h)));

        var s = srcType;
        var d = destType;

        while (true)
        {
            while (d.SpecialType is AliasSemanticType da && IsTraitOrDyn(da.TargetType))
            {
                d = da.TargetType;
                if (s.SpecialType is AliasSemanticType sa)
                    s = sa.TargetType;
                else if (s.SpecialType is ReferenceSemanticType sr)
                    s = sr.ElementType;
            }

            if (d.SpecialType is ReferenceSemanticType dr && IsTraitOrDyn(dr.ElementType))
            {
                if (s.SpecialType is ReferenceSemanticType sr)
                {
                    s = sr.ElementType;
                    d = dr.ElementType;
                    continue;
                }
                if (s.SpecialType is AliasSemanticType sa)
                {
                    s = sa.TargetType;
                    d = dr.ElementType;
                    continue;
                }
            }

            if (d.SpecialType is PointerSemanticType dp && IsTraitOrDyn(dp.ElementType))
            {
                if (s.SpecialType is PointerSemanticType sp)
                {
                    s = sp.ElementType;
                    d = dp.ElementType;
                    continue;
                }
            }

            break;
        }

        return (s, d);
    }

    /// <summary>
    /// Computes the effective <see cref="Accessibility"/> of the enclosing function, method, or property as the minimum of its own and its owner's visibility.
    /// </summary>
    /// <param name="containingFunction">Handle to the enclosing callable or property.</param>
    /// <param name="visibility">Receives the computed effective accessibility.</param>
    /// <returns><see langword="true"/> if the containing symbol was recognized and visibility computed; otherwise <see langword="false"/>.</returns>
    private bool TryGetCallableEffectiveVisibility(SymbolHandle containingFunction, out Accessibility visibility)
    {
        visibility = Accessibility.Public;
        if (containingFunction == default || context.GetSymbol(containingFunction) is not { } fnSym)
            return false;

        if (fnSym is FunctionSymbol topFn && topFn.IsFreeFunction)
        {
            visibility = AccessibilityExtensions.FromFunctionFlags(topFn.Flags, isTopLevel: true);
            return true;
        }

        Accessibility memberAcc;
        SymbolHandle? parentH;
        if (fnSym is FunctionSymbol m)
        {
            memberAcc = AccessibilityExtensions.FromFunctionFlags(m.Flags, isTopLevel: false);
            parentH = m.Parent;
        }
        else if (fnSym is PropertySymbol p)
        {
            memberAcc = AccessibilityExtensions.FromFunctionFlags(p.Flags, isTopLevel: false);
            parentH = p.Parent;
        }
        else
        {
            return false;
        }

        Accessibility ownerAcc = Accessibility.Public;
        if (parentH is { } pH && context.GetSymbol(pH) is { } parentSym)
        {
            ownerAcc = parentSym switch
            {
                TypeSymbol ts => AccessibilityExtensions.FromTypeFlags(ts.Flags, isTopLevel: true),
                ExtensionSymbol ext => ext.Accessibility,
                _ => Accessibility.Public
            };
        }

        visibility = (Accessibility)System.Math.Min((int)ownerAcc, (int)memberAcc);
        return true;
    }

    /// <summary>Strips surrounding <see cref="ParenthesizedExpression"/> wrappers from an expression.</summary>
    private static Expression UnwrapParentheses(Expression expr)
    {
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;
        return expr;
    }

    /// <summary> Returns whether <paramref name="containingFunction"/> is declared inside a <c>class</c>, <c>managed</c> type, or managed extension. </summary>
    private bool IsInsideManagedOwnerCallable(SymbolHandle containingFunction)
    {
        if (containingFunction == default)
            return false;

        SymbolHandle? ownerH = context.GetSymbol(containingFunction) switch
        {
            FunctionSymbol m when m.Parent is not null => m.Parent,
            PropertySymbol p => p.Parent,
            _ => null
        };
        return DeclarationResolutionPass.IsOwnerHandleManaged(context, ownerH);
    }

    /// <summary> Tracks managed local usage and reports an error when <c>AllowManaged = false</c> outside managed owners. </summary>
    private void CheckManagedLocalVariableBoundary(TypeRef varType, TextSpan span, string varName, SymbolHandle containingFunction, SourceText? source)
    {
        if (varType.IsError || varType.IsUnresolved)
            return;

        if (!DeclarationResolutionPass.IsManagedType(context, varType))
            return;

        context.UsesManagedRuntime = true;
        if (containingFunction != default)
            context.MarkCallableUsesManaged(containingFunction);

        if (!context.Options.AllowManaged && !IsInsideManagedOwnerCallable(containingFunction))
        {
            context.Diagnostics.ReportManagedRuntimeDisabled(span, $"local variable '{varName}' of managed type '{varType.ToDisplayString(context)}'", source);
        }
    }

    /// <summary> Detects boxing conversions (<c>ValType</c> -> <c>Object</c> or <c>managed trait</c>) and enforces <c>AllowManaged</c>. </summary>
    private void CheckBoxingOrManagedBoundary(TypeRef srcType, TypeRef destType, SyntaxNode node, SymbolHandle containingFunction)
    {
        if (srcType.IsError || destType.IsError || srcType.IsUnresolved || destType.IsUnresolved)
            return;

        if (destType.Handle is not { } destH)
            return;

        var unwrappedDest = context.UnwrapAlias(destH);
        bool isDestObject = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objH) && unwrappedDest == objH;
        bool isDestManagedTrait = context.GetSymbol(unwrappedDest) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait && ts.Flags.HasFlag(TypeFlags.Managed),
            _ => false
        };

        if (!isDestObject && !isDestManagedTrait)
            return;

        if (DeclarationResolutionPass.ContainsManagedReference(context, srcType))
        {
            context.Diagnostics.ReportByRefTypeCannotBeStoredInField(
                node.GetSpan() ?? default,
                srcType.ToDisplayString(context),
                "in a boxed heap object",
                node.GetSource());
            return;
        }

        if (!DeclarationResolutionPass.IsTypeStaticForManaged(context, srcType))
        {
            context.Diagnostics.ReportLifetimeMismatch(
                node.GetSpan() ?? default,
                $"cannot box non-'static' value of type '{srcType.ToDisplayString(context)}' into '{destType.ToDisplayString(context)}'",
                help: "use a 'static lifetime or an owned value type (such as 'String', 'Box<T>', or 'List<T>')",
                source: node.GetSource());
            return;
        }

        bool isSrcClassOrTrait = srcType.Handle is { } srcH && context.GetSymbol(context.UnwrapAlias(srcH)) switch
        {
            TypeSymbol ts => ts.TypeKind is TypeKind.Class or TypeKind.Trait,
            _ => false
        };

        if (isSrcClassOrTrait)
            return;

        // Value type boxing into Object or managed trait allocates a heap box.
        context.UsesManagedRuntime = true;
        if (containingFunction != default)
            context.MarkCallableUsesManaged(containingFunction);

        if (!context.Options.AllowManaged && !IsInsideManagedOwnerCallable(containingFunction))
        {
            context.Diagnostics.ReportManagedRuntimeDisabled(
                node.GetSpan() ?? default,
                $"boxing value of type '{srcType.ToDisplayString(context)}' to '{destType.ToDisplayString(context)}'",
                node.GetSource());
        }
    }
}
