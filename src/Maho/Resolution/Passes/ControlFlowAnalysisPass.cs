using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Maho.Resolution.ControlFlow;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Passes;

/// <summary>
/// Pass 6 of semantic resolution: Control Flow Graph (CFG) Construction and Analysis.
/// <para>
/// Responsibilities:
/// <list type="bullet">
///   <item><description>Constructs a directed control-flow graph of basic blocks for every function, member method, and property accessor.</description></item>
///   <item><description>Performs reachability analysis from the entry block to identify dead code and divergent control paths.</description></item>
///   <item><description>Collapses remaining unconstrained scalar literals in global variables and fields to their canonical intrinsic defaults.</description></item>
/// </list>
/// </para>
/// </summary>
internal sealed class ControlFlowAnalysisPass : ResolutionPass
{
    private ResolutionContext context = null!;

    // Cached handles to discovered primitive intrinsics for zero-allocation type resolution
    private SymbolHandle? hInt8, hInt16, hInt32, hInt64, hInt128, hNInt;
    private SymbolHandle? hUInt8, hUInt16, hUInt32, hUInt64, hUInt128, hNUInt;
    private SymbolHandle? hFloat16, hFloat32, hFloat64, hFloat128;
    private SymbolHandle? hBool, hChar, hStr;
    private TypeRef voidType = TypeRef.EmptyTuple;
    private TypeRef boolType = TypeRef.Unresolved;

    /// <summary>
    /// Incrementally rebuilds the CFG, reachability analysis (<c>MH3004</c>), and return/divergence check for a single callable body.
    /// </summary>
    internal void AnalyzeSingleBody(ResolutionContext ctx, SymbolHandle callableHandle, string name, TypeRef returnType, FunctionDeclaration decl, FunctionBlockBody body)
    {
        context = ctx;
        CacheIntrinsicHandles();
        var cfg = BuildCFG(body, callableHandle);
        ctx.SetControlFlowGraph(callableHandle, cfg);
        AnalyzeReachability(cfg, ctx);
        VerifyReturnsAndDivergence(name, returnType, cfg, decl.Signature.Identifier.GetSpan() ?? default, decl.GetSource(), isGenerator: Maho.Lowering.IL.GeneratorLowerer.ContainsYield(body));
    }

    /// <summary>
    /// Executes Pass 6: builds CFGs, runs reachability analysis, and collapses unconstrained globals/fields.
    /// </summary>
    /// <param name="context">The active resolution context containing discovered symbols and ASTs.</param>
    private const int ParallelThreshold = 16;

    private readonly struct CfgWorkItem
    {
        public SymbolHandle Handle { get; init; }
        public FunctionBody Body { get; init; }
        public bool VerifyReturns { get; init; }
        public string Name { get; init; }
        public TypeRef ReturnType { get; init; }
        public TextSpan Span { get; init; }
        public SourceText? Source { get; init; }
    }

    public override void Resolve(ResolutionContext context)
    {
        this.context = context;
        CacheIntrinsicHandles();

        // 1. Collect all callable/accessor CFG work items
        var items = new List<CfgWorkItem>(
            context.FunctionSymbols.Count + context.PropertySymbols.Count);

        for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
        {
            var function = context.FunctionSymbols[fi];
            if (function.Flags.HasFlag(FunctionFlags.Intrinsic))
                continue;

            if (function.Parent is { } parentHandle && context.GetTypeSymbol(parentHandle) is { TypeKind: TypeKind.Trait })
                continue;

            if (function.Syntax is { } fnDecl && fnDecl.Body is not FunctionEmptyBody && fnDecl.Body is { } body)
            {
                items.Add(new CfgWorkItem
                {
                    Handle = context.MakeHandle(EishoCodec.TableId.FuncDef, fi),
                    Body = body,
                    VerifyReturns = true,
                    Name = function.Name.Text,
                    ReturnType = function.ReturnType,
                    Span = fnDecl.Signature.Identifier.GetSpan() ?? default,
                    Source = fnDecl.GetSource()
                });
            }
        }

        for (int pi = 0; pi < context.PropertySymbols.Count; pi++)
        {
            var prop = context.PropertySymbols[pi];
            if (prop.Syntax is { } syntax)
            {
                var handle = context.MakeHandle(EishoCodec.TableId.PropertyDef, pi);
                foreach (var accessor in syntax.Body.Accessors)
                {
                    if (accessor.Body is not FunctionEmptyBody && accessor.Body is { } body)
                    {
                        items.Add(new CfgWorkItem
                        {
                            Handle = handle,
                            Body = body,
                            VerifyReturns = false,
                            Name = prop.Name.Text,
                            ReturnType = TypeRef.Unresolved
                        });
                    }
                }
            }
        }

        if (items.Count < ParallelThreshold)
        {
            for (int i = 0; i < items.Count; i++)
            {
                var cfg = ProcessWorkItem(items[i]);
                context.SetControlFlowGraph(items[i].Handle, cfg);
            }
        }
        else
        {
            int diagStart = context.Diagnostics.Count;
            var producedCfgs = new ControlFlowGraph[items.Count];
            var profiler = context.Profiler;

            Parallel.For(
                0,
                items.Count,
                () =>
                {
                    long allocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0L;
                    var worker = new ControlFlowAnalysisPass { context = context };
                    worker.CacheIntrinsicHandles();
                    return (Worker: worker, AllocStart: allocStart);
                },
                (i, _, state) =>
                {
                    producedCfgs[i] = state.Worker.ProcessWorkItem(items[i]);
                    return state;
                },
                state =>
                {
                    if (profiler is not null)
                        profiler.RecordWorkerAlloc(GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
                });

            for (int i = 0; i < items.Count; i++)
                context.SetControlFlowGraph(items[i].Handle, producedCfgs[i]);

            context.Diagnostics.SortSince(diagStart);
        }

        // 2. Collapse unconstrained global and field literal variables to their default intrinsic types
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Type.IsLiteral && !global.Flags.HasFlag(VariableFlags.Const))
                global.Type = CollapseToDefault(global.Type);
        }

        foreach (var field in context.FieldSymbols)
        {
            bool isConstField = field.Flags.HasFlag(VariableFlags.Const) ||
                                (field.Parent is { } pH && context.GetTypeSymbol(pH)?.Flags.HasFlag(TypeFlags.ConstOnly) == true);
            if (field.Type.IsLiteral && !isConstField)
                field.Type = CollapseToDefault(field.Type);
        }
    }

    private ControlFlowGraph ProcessWorkItem(in CfgWorkItem item)
    {
        var cfg = BuildCFG(item.Body, item.Handle);
        AnalyzeReachability(cfg, context);
        if (item.VerifyReturns)
            VerifyReturnsAndDivergence(item.Name, item.ReturnType, cfg, item.Span, item.Source, isGenerator: Maho.Lowering.IL.GeneratorLowerer.ContainsYield(item.Body));
        return cfg;
    }

    /// <summary>
    /// Caches symbol handles for discovered core intrinsic types so downstream queries avoid dictionary lookups.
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

    /// <summary>
    /// Constructs a <see cref="ControlFlowGraph"/> from the AST statements of a function body.
    /// </summary>
    /// <param name="body">The AST body of the function or method.</param>
    /// <param name="containingSymbol">The symbol handle of the callable owner.</param>
    /// <returns>A fully structured directed control-flow graph.</returns>
    private ControlFlowGraph BuildCFG(FunctionBody body, SymbolHandle containingSymbol)
    {
        var entry = new BasicBlock(0);
        var exit = new BasicBlock(1);
        var cfg = new ControlFlowGraph(containingSymbol, entry, exit);
        cfg.Blocks.Add(entry);
        cfg.Blocks.Add(exit);

        var currentBlock = entry;

        // Traverse the AST statements and construct basic blocks at branch points
        if (body is FunctionBlockBody blockBody)
        {
            currentBlock = ProcessLocals(blockBody.Locals, currentBlock, exit, cfg);
        }
        else if (body is FunctionLambdaBody lambdaBody)
        {
            currentBlock.Instructions.Add(lambdaBody.Statement);
            currentBlock = ProcessLocals([lambdaBody.Statement], currentBlock, exit, cfg);
        }

        // If the final block did not terminate in an explicit branch/return, wire fallthrough to exit
        if (currentBlock.Terminator.Kind == BlockTerminatorKind.Unreachable && currentBlock.Successors.Count == 0)
        {
            currentBlock.Terminator = BlockTerminator.Fallthrough(exit);
            currentBlock.AddSuccessor(exit);
        }

        return cfg;
    }

    /// <summary>
    /// Processes a linear sequence of local statements and attaches them to basic blocks.
    /// When a control-flow statement (if, while, return, goto) is encountered, blocks are split and wired.
    /// </summary>
    /// <param name="locals">The local statements to process.</param>
    /// <param name="current">The currently active basic block.</param>
    /// <param name="exit">The CFG exit basic block.</param>
    /// <param name="newBlock">Factory delegate to allocate new basic blocks.</param>
    /// <returns>The basic block that is active after processing all statements.</returns>
    private static BasicBlock AddBlock(ControlFlowGraph cfg)
    {
        var b = new BasicBlock(cfg.Blocks.Count);
        cfg.Blocks.Add(b);
        return b;
    }

    private BasicBlock ProcessLocals(
        IReadOnlyList<Local> locals,
        BasicBlock current,
        BasicBlock exit,
        ControlFlowGraph cfg)
    {
        var block = current;
        foreach (var local in locals)
        {
            switch (local)
            {
                case LocalExpressionStatement exprStmt:
                    block.Instructions.Add(exprStmt.Expression);
                    if (ContainsTryOperator(exprStmt.Expression))
                        block.AddSuccessor(exit);

                    // Branching expressions (if, while) construct their own sub-graphs
                    if (exprStmt.Expression is IfExpression ifExpr)
                    {
                        block = ProcessIf(ifExpr, block, exit, cfg);
                    }
                    else if (exprStmt.Expression is WhileExpression whileExpr)
                    {
                        block = ProcessWhile(whileExpr, block, exit, cfg);
                    }
                    else if (exprStmt.Expression is ForExpression forExpr)
                    {
                        block = ProcessFor(forExpr, block, exit, cfg);
                    }
                    else if (exprStmt.Expression is TryExpression tryExpr)
                    {
                        block = ProcessTry(tryExpr, block, exit, cfg);
                    }
                    else if (exprStmt.Expression is BlockExpression or ConstExpression)
                    {
                        var blockExpr = exprStmt.Expression is ConstExpression constExpr
                            ? constExpr.Body
                            : (BlockExpression)exprStmt.Expression;
                        block = ProcessLocals(blockExpr.Locals, block, exit, cfg);
                        if (blockExpr.FinalExpression is not null)
                        {
                            block.Instructions.Add(blockExpr.FinalExpression);
                            var finalType = context.GetExpressionType(blockExpr.FinalExpression);
                            if (finalType is not null && finalType.Value.IsNever(context))
                            {
                                block.Terminator = BlockTerminator.Unreachable();
                                block = AddBlock(cfg);
                                break;
                            }

                            if (exprStmt.IsFinalExpression)
                            {
                                block.Terminator = BlockTerminator.Return(blockExpr.FinalExpression);
                                block.AddSuccessor(exit);
                                block = AddBlock(cfg);
                            }
                        }
                    }
                    else
                    {
                        var exprType = context.GetExpressionType(exprStmt.Expression);
                        if (exprType is not null && exprType.Value.IsNever(context))
                        {
                            block.Terminator = BlockTerminator.Unreachable();
                            block = AddBlock(cfg);
                            break;
                        }

                        if (exprStmt.IsFinalExpression)
                        {
                            // In expression-bodied functions or final block expressions, this is an implicit return
                            block.Terminator = BlockTerminator.Return(exprStmt.Expression);
                            block.AddSuccessor(exit);
                            block = AddBlock(cfg);
                        }
                    }
                    break;

                case LocalReturnStatement retStmt:
                    block.Instructions.Add(retStmt.Statement);
                    block.Terminator = BlockTerminator.Return(retStmt.Statement.Expression);
                    block.AddSuccessor(exit);
                    // Code following a return begins in a new block (potentially unreachable)
                    block = AddBlock(cfg);
                    break;

                case LocalThrowStatement throwStmt:
                    block.Instructions.Add(throwStmt.Statement);
                    block.Terminator = BlockTerminator.Unreachable();
                    block.AddSuccessor(exit);
                    block = AddBlock(cfg);
                    break;

                case LocalYieldStatement yieldStmt:
                    if (yieldStmt.Expression is not null)
                        block.Instructions.Add(yieldStmt.Expression);
                    if (yieldStmt.IsBreak)
                    {
                        block.Terminator = BlockTerminator.Return();
                        block.AddSuccessor(exit);
                        block = AddBlock(cfg);
                    }
                    break;

                case LocalVariableDeclarationStatement varStmt:
                    block.Instructions.Add(varStmt.Declaration);
                    if (varStmt.Declaration.Declarator.Initializer is { Initializer: { } initVal } && ContainsTryOperator(initVal))
                        block.AddSuccessor(exit);
                    break;

                case LocalGotoStatement gotoStmt:
                    block.Instructions.Add(gotoStmt);
                    block.Terminator = BlockTerminator.Unreachable();
                    block = AddBlock(cfg);
                    break;

                case LocalConditionalDirectiveStatement condStmt:
                {
                    var mergeBlock = AddBlock(cfg);
                    bool hasElse = false;
                    bool anyFallthrough = false;
                    foreach (var br in condStmt.Branches)
                    {
                        if (br.Condition is null)
                            hasElse = true;
                        var brBlock = AddBlock(cfg);
                        block.AddSuccessor(brBlock);
                        var endBr = ProcessLocals(br.Statements, brBlock, exit, cfg);
                        if (endBr.Terminator.Kind == BlockTerminatorKind.Unreachable && endBr.Successors.Count == 0)
                        {
                            endBr.Terminator = BlockTerminator.Fallthrough(mergeBlock);
                            endBr.AddSuccessor(mergeBlock);
                            anyFallthrough = true;
                        }
                    }
                    if (!hasElse)
                    {
                        block.AddSuccessor(mergeBlock);
                        anyFallthrough = true;
                    }
                    block.Terminator = anyFallthrough
                        ? BlockTerminator.Fallthrough(mergeBlock)
                        : BlockTerminator.Unreachable();
                    block = mergeBlock;
                    break;
                }
            }
        }

        return block;
    }

    /// <summary>
    /// Lowers an <see cref="IfExpression"/> into conditional basic block branches:
    /// wires the condition to then/else targets and converges both paths into a merge block.
    /// </summary>
    private BasicBlock ProcessIf(
        IfExpression ifExpr,
        BasicBlock current,
        BasicBlock exit,
        ControlFlowGraph cfg)
    {
        if (context.ResolvedTree.TryGetConstIfBranchDecision(ifExpr, out bool constIfTaken))
        {
            if (constIfTaken)
            {
                current.Instructions.Add(ifExpr.ThenExpression);
                if (ifExpr.ThenExpression is BlockExpression takenBlockExpr)
                    return ProcessLocals(takenBlockExpr.Locals, current, exit, cfg);
                return current;
            }
            if (ifExpr.ElseExpression is { Expression: var takenElse })
            {
                current.Instructions.Add(takenElse);
                if (takenElse is BlockExpression elseBlockExpr)
                    return ProcessLocals(elseBlockExpr.Locals, current, exit, cfg);
                return current;
            }
            return current;
        }

        var thenBlock = AddBlock(cfg);
        var elseBlock = AddBlock(cfg);
        var mergeBlock = AddBlock(cfg);

        // 1. Current block terminates with a two-way conditional branch
        current.Terminator = BlockTerminator.Conditional(ifExpr.Condition, thenBlock, elseBlock);
        current.AddSuccessor(thenBlock);
        current.AddSuccessor(elseBlock);

        // 2. Process 'then' branch statements
        thenBlock.Instructions.Add(ifExpr.ThenExpression);
        if (ifExpr.ThenExpression is BlockExpression thenBlockExpr)
        {
            var endThen = ProcessLocals(thenBlockExpr.Locals, thenBlock, exit, cfg);
            if (endThen.Terminator.Kind == BlockTerminatorKind.Unreachable && endThen.Successors.Count == 0)
            {
                endThen.Terminator = BlockTerminator.Fallthrough(mergeBlock);
                endThen.AddSuccessor(mergeBlock);
            }
        }
        else
        {
            thenBlock.Terminator = BlockTerminator.Fallthrough(mergeBlock);
            thenBlock.AddSuccessor(mergeBlock);
        }

        // 3. Process 'else' branch statements (or direct fallthrough if no else)
        if (ifExpr.ElseExpression is { Expression: var elseSubExpr })
        {
            elseBlock.Instructions.Add(elseSubExpr);
            if (elseSubExpr is BlockExpression elseBlockExpr)
            {
                var endElse = ProcessLocals(elseBlockExpr.Locals, elseBlock, exit, cfg);
                if (endElse.Terminator.Kind == BlockTerminatorKind.Unreachable && endElse.Successors.Count == 0)
                {
                    endElse.Terminator = BlockTerminator.Fallthrough(mergeBlock);
                    endElse.AddSuccessor(mergeBlock);
                }
            }
            else
            {
                elseBlock.Terminator = BlockTerminator.Fallthrough(mergeBlock);
                elseBlock.AddSuccessor(mergeBlock);
            }
        }
        else
        {
            elseBlock.Terminator = BlockTerminator.Fallthrough(mergeBlock);
            elseBlock.AddSuccessor(mergeBlock);
        }

        return mergeBlock;
    }

    /// <summary>
    /// Lowers a <see cref="WhileExpression"/> loop into header, body, and exit basic blocks with a backedge.
    /// </summary>
    private BasicBlock ProcessWhile(
        WhileExpression whileExpr,
        BasicBlock current,
        BasicBlock exit,
        ControlFlowGraph cfg)
    {
        var headerBlock = AddBlock(cfg);
        var bodyBlock = AddBlock(cfg);
        var exitBlock = AddBlock(cfg);

        // Jump into loop header
        current.Terminator = BlockTerminator.Branch(headerBlock);
        current.AddSuccessor(headerBlock);

        // Header tests condition: true branches to body, false breaks out to exit
        headerBlock.Instructions.Add(whileExpr.Condition);
        headerBlock.Terminator = BlockTerminator.Conditional(whileExpr.Condition, bodyBlock, exitBlock);
        headerBlock.AddSuccessor(bodyBlock);
        headerBlock.AddSuccessor(exitBlock);

        // Body executes statements then unconditionally loops back to header
        bodyBlock.Instructions.Add(whileExpr.Body);
        if (whileExpr.Body is BlockExpression blockBody)
        {
            var endBody = ProcessLocals(blockBody.Locals, bodyBlock, exit, cfg);
            if (endBody.Terminator.Kind == BlockTerminatorKind.Unreachable && endBody.Successors.Count == 0)
            {
                endBody.Terminator = BlockTerminator.Branch(headerBlock);
                endBody.AddSuccessor(headerBlock);
            }
        }
        else
        {
            bodyBlock.Terminator = BlockTerminator.Branch(headerBlock);
            bodyBlock.AddSuccessor(headerBlock);
        }

        return exitBlock;
    }

    /// <summary>
    /// Lowers a <see cref="ForExpression"/> loop into header, body, and exit basic blocks with a backedge.
    /// </summary>
    private BasicBlock ProcessFor(
        ForExpression forExpr,
        BasicBlock current,
        BasicBlock exit,
        ControlFlowGraph cfg)
    {
        var headerBlock = AddBlock(cfg);
        var bodyBlock = AddBlock(cfg);
        var exitBlock = AddBlock(cfg);

        // Jump into loop header
        current.Terminator = BlockTerminator.Branch(headerBlock);
        current.AddSuccessor(headerBlock);

        // Header tests collection/next
        headerBlock.Instructions.Add(forExpr.Collection);
        headerBlock.Terminator = BlockTerminator.Conditional(forExpr.Collection, bodyBlock, exitBlock);
        headerBlock.AddSuccessor(bodyBlock);
        headerBlock.AddSuccessor(exitBlock);

        // Body executes statements then unconditionally loops back to header
        bodyBlock.Instructions.Add(forExpr.Body);
        if (forExpr.Body is BlockExpression blockBody)
        {
            var endBody = ProcessLocals(blockBody.Locals, bodyBlock, exit, cfg);
            if (endBody.Terminator.Kind == BlockTerminatorKind.Unreachable && endBody.Successors.Count == 0)
            {
                endBody.Terminator = BlockTerminator.Branch(headerBlock);
                endBody.AddSuccessor(headerBlock);
            }
        }
        else
        {
            bodyBlock.Terminator = BlockTerminator.Branch(headerBlock);
            bodyBlock.AddSuccessor(headerBlock);
        }

        return exitBlock;
    }

    /// <summary>
    /// Lowers a <see cref="TryExpression"/> into basic blocks for the <c>try</c> body, each <c>catch</c> clause,
    /// and the optional <c>finally</c> clause before converging on a merge block.
    /// </summary>
    private BasicBlock ProcessTry(
        TryExpression tryExpr,
        BasicBlock current,
        BasicBlock exit,
        ControlFlowGraph cfg)
    {
        var tryEntry = AddBlock(cfg);
        var mergeBlock = AddBlock(cfg);
        var finallyEntry = tryExpr.FinallyClause is not null ? AddBlock(cfg) : mergeBlock;

        current.Terminator = BlockTerminator.Fallthrough(tryEntry);
        current.AddSuccessor(tryEntry);

        // 1. Process try block
        tryEntry.Instructions.Add(tryExpr.TryBlock);
        var endTry = ProcessLocals(tryExpr.TryBlock.Locals, tryEntry, exit, cfg);
        if (endTry.Terminator.Kind == BlockTerminatorKind.Unreachable && endTry.Successors.Count == 0)
        {
            endTry.Terminator = BlockTerminator.Fallthrough(finallyEntry);
            endTry.AddSuccessor(finallyEntry);
        }

        // 2. Process catch clauses
        foreach (var catchClause in tryExpr.CatchClauses)
        {
            var catchEntry = AddBlock(cfg);
            tryEntry.AddSuccessor(catchEntry);
            catchEntry.Instructions.Add(catchClause.Block);
            var endCatch = ProcessLocals(catchClause.Block.Locals, catchEntry, exit, cfg);
            if (endCatch.Terminator.Kind == BlockTerminatorKind.Unreachable && endCatch.Successors.Count == 0)
            {
                endCatch.Terminator = BlockTerminator.Fallthrough(finallyEntry);
                endCatch.AddSuccessor(finallyEntry);
            }
        }

        // 3. Process finally clause if present
        if (tryExpr.FinallyClause is { } finallyClause)
        {
            finallyEntry.Instructions.Add(finallyClause.Block);
            var endFinally = ProcessLocals(finallyClause.Block.Locals, finallyEntry, exit, cfg);
            if (endFinally.Terminator.Kind == BlockTerminatorKind.Unreachable && endFinally.Successors.Count == 0)
            {
                endFinally.Terminator = BlockTerminator.Fallthrough(mergeBlock);
                endFinally.AddSuccessor(mergeBlock);
            }
        }

        return mergeBlock;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="expr"/> contains a postfix <c>?</c> propagation operator.</summary>
    private static bool ContainsTryOperator(Expression expr)
    {
        switch (expr)
        {
            case UnaryExpression u:
                if (u.Position == UnaryPosition.Postfix && u.OperatorToken.Kind == TokenKind.QuestionMark)
                    return true;
                return ContainsTryOperator(u.Operand);

            case BinaryExpression b:
                return ContainsTryOperator(b.LeftExpression) || ContainsTryOperator(b.RightExpression);

            case FromEndExpression fe:
                return ContainsTryOperator(fe.Operand);

            case RangeExpression r:
                return (r.Start is not null && ContainsTryOperator(r.Start)) ||
                       (r.End is not null && ContainsTryOperator(r.End)) ||
                       (r.Step is not null && ContainsTryOperator(r.Step));

            case CallExpression c:
                if (ContainsTryOperator(c.Callee)) return true;
                foreach (var arg in c.Arguments)
                    if (ContainsTryOperator(arg)) return true;
                return false;

            case ParenthesizedExpression p:
                return ContainsTryOperator(p.Expression);

            case MemberAccessExpression m:
                return ContainsTryOperator(m.Expression);

            default:
                return false;
        }
    }

    /// <summary>
    /// Validates that non-unit functions do not fall through to the CFG exit without returning,
    /// and that diverging functions match or mismatch the Never (<c>!</c>) return type appropriately.
    /// </summary>
    private void VerifyReturnsAndDivergence(
        string name,
        TypeRef returnType,
        ControlFlowGraph cfg,
        TextSpan span,
        SourceText? source,
        bool isGenerator = false)
    {
        if (returnType.IsError || returnType.IsUnresolved || returnType.IsInferred)
            return;

        if (isGenerator)
            return;

        bool exitReachable = cfg.Exit.IsReachable;

        // 1. If Exit block is NOT reachable, all reachable paths in the function diverge
        if (!exitReachable)
        {
            if (!returnType.IsNever(context))
            {
                context.Diagnostics.ReportFunctionMustReturnNever(
                    span,
                    name,
                    returnType.ToDisplayString(context),
                    source);
            }
            return;
        }

        // 2. If the function's declared return type IS Never (!), but Exit IS reachable
        if (returnType.IsNever(context))
        {
            context.Diagnostics.ReportReturnTypeMismatch(
                span,
                "()",
                "!",
                exprLabel: "()",
                returnLabel: "!",
                source: source);
            return;
        }

        // 3. If declared return type is Unit, fallthrough is valid implicit return
        if (IsUnitType(returnType))
        {
            return;
        }

        // 4. Non-Unit, non-Never return type:
        // Report MH2017 if any reachable block falls through to Exit without returning a value
        bool hasMissingReturn = false;
        foreach (var block in cfg.Blocks)
        {
            if (block.IsReachable &&
                block.Terminator.Kind == BlockTerminatorKind.Fallthrough &&
                (block.Terminator.Target == cfg.Exit || block.Successors.Contains(cfg.Exit)))
            {
                hasMissingReturn = true;
                break;
            }
        }

        if (hasMissingReturn)
        {
            context.Diagnostics.ReportMissingReturn(span, name, source);
        }
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="t"/> is the unit (empty tuple) type.</summary>
    private bool IsUnitType(TypeRef t) => t.IsEmptyTuple;

    /// <summary>
    /// Performs reachability analysis via breadth-first search from the entry basic block.
    /// Evaluates static boolean constants (<c>true</c>/<c>false</c>) on branch conditions to mark unreachable blocks.
    /// Note: this analysis is purely for dead-code and return diagnostics; no optimizations or AST mutation occur.
    /// </summary>
    /// <param name="cfg">The control-flow graph to analyze.</param>
    private static void AnalyzeReachability(ControlFlowGraph cfg, ResolutionContext context)
    {
        int blockCount = cfg.Blocks.Count;
        var reachable = new bool[blockCount];
        var worklist = new BasicBlock[blockCount];
        int head = 0, tail = 0;

        reachable[cfg.Entry.Id] = true;
        worklist[tail++] = cfg.Entry;
        int reachableCount = 1;

        while (head < tail)
        {
            var block = worklist[head++];

            // Check if branch condition is statically known to evaluate to true or false
            if (block.Terminator.Kind == BlockTerminatorKind.ConditionalBranch &&
                block.Terminator.Condition is { } cond)
            {
                bool? constBool = TryEvaluateConstantBool(cond, context);
                if (constBool == true)
                {
                    if (block.Terminator.Target is { } t && !reachable[t.Id])
                    {
                        reachable[t.Id] = true;
                        reachableCount++;
                        worklist[tail++] = t;
                    }
                    continue;
                }
                if (constBool == false)
                {
                    if (block.Terminator.FalseTarget is { } f && !reachable[f.Id])
                    {
                        reachable[f.Id] = true;
                        reachableCount++;
                        worklist[tail++] = f;
                    }
                    continue;
                }
            }

            // Normal control flow: enqueue all successor blocks
            var succs = block.Successors;
            for (int si = 0; si < succs.Count; si++)
            {
                var succ = succs[si];
                if (!reachable[succ.Id])
                {
                    reachable[succ.Id] = true;
                    reachableCount++;
                    worklist[tail++] = succ;
                }
            }
        }

        // Tag each block's reachability flag
        for (int bi = 0; bi < blockCount; bi++)
        {
            var b = cfg.Blocks[bi];
            b.IsReachable = reachable[b.Id];
        }

        // Fast-path: if every block is already reachable, none can be structurally unreachable.
        if (reachableCount == blockCount)
            return;

        // Emit MH3004 once per structurally unreachable block containing statements
        // (constant-folded branches like `if (false)` are excluded to avoid false positives).
        var structuralReachable = new bool[blockCount];
        structuralReachable[cfg.Entry.Id] = true;
        head = 0;
        tail = 0;
        worklist[tail++] = cfg.Entry;
        while (head < tail)
        {
            var block = worklist[head++];
            var succs = block.Successors;
            for (int si = 0; si < succs.Count; si++)
            {
                var succ = succs[si];
                if (!structuralReachable[succ.Id])
                {
                    structuralReachable[succ.Id] = true;
                    worklist[tail++] = succ;
                }
            }
        }

        for (int bi = 0; bi < blockCount; bi++)
        {
            var block = cfg.Blocks[bi];
            if (block == cfg.Entry || block == cfg.Exit || structuralReachable[block.Id] || block.Instructions.Count == 0)
                continue;

            var first = block.Instructions[0];
            if (first.GetSpan() is { } span && span.Length > 0)
                context.Diagnostics.ReportUnreachableCode(span, first.GetSource());
        }
    }

    /// <summary>
    /// Evaluates whether an expression is a static literal boolean <c>true</c> or <c>false</c>.
    /// Uses <see cref="ConstantFoldingPass"/> pre-calculated facts when available, falling back to keyword tokens.
    /// </summary>
    private static bool? TryEvaluateConstantBool(Expression cond, ResolutionContext context)
    {
        var cv = ConstantFoldingPass.Evaluate(cond, context);
        if (cv.Kind == ConstantValueKind.Bool)
            return cv.AsBool;

        if (cond is NamedExpression named)
        {
            if (named.Identifier.MatchingKind is MatchingKeywordKind.True) return true;
            if (named.Identifier.MatchingKind is MatchingKeywordKind.False) return false;
        }

        if (cond is LiteralExpression lit)
        {
            if (lit.Literal.MatchingKind is MatchingKeywordKind.True) return true;
            if (lit.Literal.MatchingKind is MatchingKeywordKind.False) return false;
        }

        return null;
    }

    /// <summary>
    /// Collapses an unconstrained scalar literal type into its canonical default intrinsic type
    /// (Int -> int32, Float -> float64, Str -> &amp;Str, Char -> char).
    /// </summary>
    private TypeRef CollapseToDefault(TypeRef type)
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

        if (type.IsInferred)
        {
            return hInt32 is { } h ? TypeRef.Resolved(h) : type;
        }

        return type;
    }
}

