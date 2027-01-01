using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;
using Maho.Lowering.Metadata;
using Maho.Resolution;
using Maho.Resolution.Ownership;
using Maho.Syntax;

namespace Maho.Lowering.IL;

/// <summary>
/// Lowers Maho functions, methods, property accessors, lambdas, and <c>ModuleInit</c> into EIL bytecode
/// conforming to the unified non-SSA mutable-place CFG specification.
/// </summary>
internal sealed partial class IlLowerer
{
    public static void Lower(LoweringContext ctx)
    {
        var b = ctx.Builder;
        var res = ctx.Resolution;
        bool includeOpenGenerics = ctx.Options.OpenGenerics != EishoFilterScope.None;
        var classifier = new OwnershipTypeClassifier(res);

        // Map callable simple names to FuncDef tokens as a last-resort lookup only when ResolvedTree lacks a binding.
        var callableByName = new Dictionary<string, MetaToken>(StringComparer.Ordinal);
        foreach (var (tok, sym) in ctx.LoweredFunctions)
        {
            if (sym.Name.Text is { Length: > 0 } name)
                callableByName.TryAdd(name, tok);
        }

        // Track open generic bodies so we can patch their offsets past ConcreteIlEnd.
        var pendingOpenOffsets = new List<(uint BodyRowIndex, uint RelativeOffset)>();

        // 1. Lower regular functions, methods, and synthetic ModuleInit.
        foreach (var (funcTok, symbol) in ctx.LoweredFunctions)
        {
            if (symbol is FunctionSymbol modInitSym &&
                modInitSym.SpecialKind == SpecialFunctionKind.ModuleInit &&
                modInitSym.Syntax is null)
            {
                LowerModuleInit(ctx, classifier, funcTok, modInitSym, callableByName, pendingOpenOffsets);
                continue;
            }

            FunctionDeclaration? syntax = symbol switch
            {
                FunctionSymbol fs => fs.Syntax,
                _ => null
            };
            if (syntax is null || syntax.Body is FunctionEmptyBody)
                continue;

            bool isOpenGeneric = symbol is FunctionSymbol fnSym &&
                                 (fnSym.GenericParameters.Count > 0 || IsOwnerGeneric(res, fnSym.Parent));

            if (isOpenGeneric && !includeOpenGenerics)
                continue;

            bool callModuleInit = res.EntryPoint is { } ep &&
                                  ctx.SymbolTokens.TryGetValue(ep, out var epTok) &&
                                  epTok == funcTok &&
                                  !ctx.ModuleInitFuncToken.IsNull &&
                                  funcTok != ctx.ModuleInitFuncToken;

            if (ctx.Generators.TryGetValue(funcTok, out var genInfo))
            {
                GeneratorLowerer.EmitFactoryBody(ctx, funcTok, symbol, genInfo, pendingOpenOffsets);
                var dropPlan = GeneratorLowerer.EmitNextMethodBody(ctx, classifier, symbol, syntax.Body, genInfo, callableByName, pendingOpenOffsets);
                if (!genInfo.DropFuncToken.IsNull)
                    GeneratorLowerer.EmitDropMethodBody(ctx, classifier, symbol, genInfo, callableByName, pendingOpenOffsets, dropPlan);
                continue;
            }

            if (ctx.AsyncStateMachines.TryGetValue(funcTok, out var asyncInfo))
            {
                AsyncLowerer.EmitFactoryBody(ctx, funcTok, symbol, asyncInfo, pendingOpenOffsets);
                var asyncDropPlan = AsyncLowerer.EmitPollMethodBody(ctx, classifier, symbol, syntax.Body, asyncInfo, callableByName, pendingOpenOffsets);
                if (!asyncInfo.DropFuncToken.IsNull)
                    AsyncLowerer.EmitDropMethodBody(ctx, classifier, asyncInfo, callableByName, pendingOpenOffsets, asyncDropPlan);
                continue;
            }

            LowerCallable(ctx, classifier, funcTok, symbol, syntax.Body, isOpenGeneric, callModuleInit, callableByName, pendingOpenOffsets);
        }

        // 2. Lower property getter/setter accessors linked from PropertyDef rows.
        foreach (var (funcTok, prop, accessor, isSetter) in ctx.PropertyAccessorBodies)
        {
            if (accessor.Body is FunctionEmptyBody && prop.BackingField is null)
                continue;

            bool isOpenGeneric = prop.GenericParameters.Count > 0 || IsOwnerGeneric(res, prop.Parent);
            if (isOpenGeneric && !includeOpenGenerics)
                continue;

            LowerPropertyAccessor(ctx, classifier, funcTok, prop, accessor, isSetter, isOpenGeneric, callableByName, pendingOpenOffsets);
        }

        // 2b. Lower synthetic static-field-only ModuleInit if MetadataLowerer created one without a FunctionSymbol.
        if (!ctx.ModuleInitFuncToken.IsNull && ctx.ModuleInitSymbol is null)
            LowerModuleInit(ctx, classifier, ctx.ModuleInitFuncToken, null, callableByName, pendingOpenOffsets);

        // 2c. Lower synthetic static functions for captureless lambdas.
        foreach (var (lamTok, lam, lamScope, lamRetType, lamParamTypes) in ctx.LoweredLambdas)
            LowerCapturelessLambda(ctx, classifier, lamTok, lam, lamScope, lamRetType, lamParamTypes, callableByName, pendingOpenOffsets);

        // 3. Align ConcreteIlEnd and shift open-generic body offsets past ConcreteIlEnd.
        ulong concreteIlEnd = (ulong)EishoFormat.AlignUp((int)b.Il.ConcreteLength, EishoFormat.SectionAlignment);
        foreach (var (bodyRowIndex, relOffset) in pendingOpenOffsets)
        {
            var fb = b.FunctionBodies[(int)bodyRowIndex];
            fb.IlOffset = checked((uint)concreteIlEnd + relOffset);
            b.FunctionBodies[(int)bodyRowIndex] = fb;
        }

        if (b.ModuleDefs.Count > 0)
        {
            var mod = b.ModuleDefs[0];
            mod.ConcreteIlEnd = concreteIlEnd;
            b.ModuleDefs[0] = mod;
        }

        if (b.TypeInsts.Count > 0)
        {
            b.TypeInsts.SetSentinel(new TypeInstRow
            {
                FirstFieldInst = (uint)b.FieldInsts.Count,
                FirstMethodInst = (uint)b.FuncInsts.Count,
                FirstConformance = (uint)b.TraitConformances.Count,
                FirstNestedInst = (uint)b.TypeInsts.Count
            });
        }
    }

    private static void LowerCallable(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        MetaToken funcTok,
        Symbol symbol,
        FunctionBody fnBody,
        bool isOpenGeneric,
        bool callModuleInitAtEntry,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var res = ctx.Resolution;
        var b = ctx.Builder;

        var parameters = symbol switch
        {
            FunctionSymbol fs => fs.Parameters,
            _ => []
        };
        var locals = symbol switch
        {
            FunctionSymbol fs => fs.LocalVariables,
            _ => []
        };
        var gpHandles = symbol switch
        {
            FunctionSymbol fs => fs.GenericParameters,
            _ => []
        };

        bool isUnsafe = symbol switch
        {
            FunctionSymbol fs => fs.Flags.HasFlag(FunctionFlags.Unsafe) || fs.Flags.HasFlag(FunctionFlags.UnsafeOnly),
            _ => false
        };

        var bodyFlags = isOpenGeneric ? EilBodyFlags.IsOpenGeneric : EilBodyFlags.None;
        if (isUnsafe) bodyFlags |= EilBodyFlags.HasUnsafeOps;

        var body = new EilBodyBuilder((ushort)parameters.Count, (ushort)(parameters.Count + locals.Count), bodyFlags);
        var varSlots = new Dictionary<string, uint>(StringComparer.Ordinal);
        var varByHandle = new Dictionary<SymbolHandle, uint>();
        var varSlotsBySyntax = new Dictionary<VariableDeclaration, uint>();
        var tupleVarSlotsBySyntax = new Dictionary<VariableDeclaration, List<uint>>();
        var varTypes = new Dictionary<uint, TypeRef>();
        var ownerHandle = symbol switch
        {
            FunctionSymbol fs => fs.Parent,
            _ => null
        };
        var constGenericIndices = new Dictionary<string, (uint Index, MetaToken TypeTok)>(StringComparer.Ordinal);
        PopulateConstGenericIndices(ctx, ownerHandle, gpHandles, constGenericIndices);

        // Parameters occupy $0 .. $ParamCount-1 (already live & initialized on entry to @0).
        for (int i = 0; i < parameters.Count; i++)
        {
            if (res.GetParameterSymbol(parameters[i]) is { } p)
            {
                varSlots[p.Name.Text] = (uint)i;
                varByHandle[parameters[i]] = (uint)i;
                varTypes[(uint)i] = p.Type;
            }
        }

        uint firstLocalVar = locals.Count > 0 ? (uint)b.LocalVarDefs.Count : EishoFormat.NoneIndex;
        var localNames = locals.Count > 0 ? new List<string?>(locals.Count) : null;
        for (int i = 0; i < locals.Count; i++)
        {
            uint slot = (uint)(parameters.Count + i);
            var localSym = locals[i];
            varSlots[localSym.Name.Text] = slot;
            varByHandle[res.MakeHandle(SymbolKind.Variable, i)] = slot;
            localNames!.Add(localSym.Name.Text);
            if (localSym.Syntax is { } lDecl)
            {
                varSlotsBySyntax[lDecl] = slot;
                if (!tupleVarSlotsBySyntax.TryGetValue(lDecl, out var slotList))
                    tupleVarSlotsBySyntax[lDecl] = slotList = [];
                slotList.Add(slot);
            }
            varTypes[slot] = localSym.Type;

            uint typeBlob = localSym.Type.IsResolved
                ? MetadataLowerer.EncodeType(ctx, localSym.Type, isOpenGeneric)
                : 0;
            var lFlags = VarFlags.None;
            if (localSym.Flags.HasFlag(VariableFlags.Mut)) lFlags |= VarFlags.Mut;
            if (localSym.Flags.HasFlag(VariableFlags.Readonly)) lFlags |= VarFlags.Readonly;
            b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = typeBlob, Flags = lFlags });
        }

        uint entryBb = body.DefineBlock();
        uint curBb = entryBb;
        var fnRetType = symbol switch
        {
            FunctionSymbol fs => fs.ReturnType,
            _ => TypeRef.Unresolved
        };
        var state = new LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, constGenericIndices, isOpenGeneric)
        {
            LocalDefines = BuildLocalDefines(ctx, fnBody),
            LocalVarSlotsBySyntax = varSlotsBySyntax,
            TupleVarSlotsBySyntax = tupleVarSlotsBySyntax,
            CurrentReturnType = fnRetType
        };

        if (callModuleInitAtEntry)
        {
            uint initRes = state.AllocTemp(curBb);
            body.EmitCall(curBb, EilPlace.Var(initRes), ctx.ModuleInitFuncToken, []);
        }

        if (fnBody is FunctionBlockBody blockBody)
            PredeclareLabels(state, blockBody.Locals);

        state.PushScope();
        bool terminated = LowerFunctionBody(state, ref curBb, fnBody);
        if (!terminated && !body.IsBlockTerminated(curBb))
        {
            state.EmitScopeExit(curBb, popCount: 1);
            EmitUnitReturn(state, curBb);
        }
        else
        {
            state.PopScopeOnly();
        }

        FinalizeBody(ctx, funcTok, body, firstLocalVar, isOpenGeneric, state.PendingClauses, pendingOpenOffsets, localNames);
    }

    private static void LowerCapturelessLambda(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        MetaToken funcTok,
        LambdaExpression lam,
        Scope lamScope,
        TypeRef returnType,
        IReadOnlyList<TypeRef> paramTypes,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var res = ctx.Resolution;
        ushort paramCount = (ushort)Math.Min(lam.Parameters.Count, paramTypes.Count);
        var body = new EilBodyBuilder(paramCount, paramCount, EilBodyFlags.None);
        var varSlots = new Dictionary<string, uint>(StringComparer.Ordinal);
        var varByHandle = new Dictionary<SymbolHandle, uint>();
        var varTypes = new Dictionary<uint, TypeRef>();

        for (int i = 0; i < paramCount; i++)
        {
            var lp = lam.Parameters[i];
            string pName = lp.Identifier is SimpleName lsn ? lsn.Name.Value : $"_p{i}";
            varSlots[pName] = (uint)i;
            varTypes[(uint)i] = paramTypes[i];
            foreach (var entry in lamScope.GetLocalSymbols(new SymbolPart(pName)))
            {
                if (entry.Handle.Kind == SymbolKind.Parameter)
                {
                    varByHandle[entry.Handle] = (uint)i;
                    break;
                }
            }
        }

        uint curBb = body.DefineBlock();
        var state = new LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, new(), isOpenGeneric: false)
        {
            CurrentReturnType = returnType
        };

        state.PushScope();
        var val = LowerExpr(state, ref curBb, lam.Body);
        if (!body.IsBlockTerminated(curBb))
        {
            state.EmitScopeExit(curBb, popCount: 1, excludeVar: GetMovedVar(val));
            if (returnType.IsEmptyTuple)
                EmitUnitReturn(state, curBb);
            else
                body.EmitRet(curBb, val);
        }
        else
        {
            state.PopScopeOnly();
        }

        FinalizeBody(ctx, funcTok, body, EishoFormat.NoneIndex, isOpenGeneric: false, state.PendingClauses, pendingOpenOffsets, localNames: null);
    }

    private static void LowerPropertyAccessor(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        MetaToken funcTok,
        PropertySymbol prop,
        PropertyAccessorDeclaration accessor,
        bool isSetter,
        bool isOpenGeneric,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var b = ctx.Builder;
        bool isStatic = prop.Flags.HasFlag(FunctionFlags.Static) ||
                        (isSetter ? prop.SetterFlags : prop.GetterFlags).HasFlag(FunctionFlags.Static);
        ushort paramCount = (ushort)((isStatic ? 0 : 1) + (isSetter ? 1 : 0));
        var locals = isSetter ? prop.SetterLocalVariables : prop.GetterLocalVariables;

        var body = new EilBodyBuilder(paramCount, (ushort)(paramCount + locals.Count), isOpenGeneric ? EilBodyFlags.IsOpenGeneric : EilBodyFlags.None);
        var varSlots = new Dictionary<string, uint>(StringComparer.Ordinal);
        var varByHandle = new Dictionary<SymbolHandle, uint>();
        var varSlotsBySyntax = new Dictionary<VariableDeclaration, uint>();
        var tupleVarSlotsBySyntax = new Dictionary<VariableDeclaration, List<uint>>();
        var varTypes = new Dictionary<uint, TypeRef>();

        uint pIdx = 0;
        if (!isStatic)
        {
            varSlots["this"] = pIdx;
            if (prop.Parent is { } ph)
                varTypes[pIdx] = TypeRef.Reference(MetadataLowerer.ResolvePropertyReceiverTarget(ctx.Resolution, ph), isSetter);
            pIdx++;
        }
        if (isSetter)
        {
            varSlots["value"] = pIdx;
            varTypes[pIdx] = prop.Type;
        }

        uint firstLocalVar = locals.Count > 0 ? (uint)b.LocalVarDefs.Count : EishoFormat.NoneIndex;
        var propLocalNames = locals.Count > 0 ? new List<string?>(locals.Count) : null;
        for (int i = 0; i < locals.Count; i++)
        {
            uint slot = (uint)(paramCount + i);
            if (ctx.Resolution.GetSymbol(locals[i]) is LocalVariableSymbol ls)
            {
                varSlots[ls.Name.Text] = slot;
                varByHandle[locals[i]] = slot;
                varTypes[slot] = ls.Type;
                propLocalNames!.Add(ls.Name.Text);
                b.LocalVarDefs.Add(new LocalVarDefRow
                {
                    TypeBlob = ls.Type.IsResolved ? MetadataLowerer.EncodeType(ctx, ls.Type, isOpenGeneric) : 0,
                    Flags = VarFlags.None
                });
            }
            else
            {
                propLocalNames!.Add(null);
                b.LocalVarDefs.Add(new LocalVarDefRow());
            }
        }

        var constGenericIndices = new Dictionary<string, (uint Index, MetaToken TypeTok)>(StringComparer.Ordinal);
        PopulateConstGenericIndices(ctx, prop.Parent, prop.GenericParameters, constGenericIndices);
        uint curBb = body.DefineBlock();
        var state = new LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, constGenericIndices, isOpenGeneric)
        {
            LocalDefines = BuildLocalDefines(ctx, accessor.Body)
        };
        if (accessor.Body is FunctionBlockBody blk)
            PredeclareLabels(state, blk.Locals);

        if (accessor.Body is FunctionEmptyBody && prop.BackingField is { } bfH)
        {
            var fTok = ResolveFieldToken(ctx, bfH);
            EilPlace backingPlace = isStatic
                ? EilPlace.Global(fTok)
                : EilPlace.Var(0, EilPlaceProj.DerefRef(), EilPlaceProj.Field(fTok));
            if (isSetter)
            {
                uint valSlot = isStatic ? 0u : 1u;
                EmitAssignWithLifecycle(state, curBb, backingPlace, state.ReadPlace(EilPlace.Var(valSlot), prop.Type), prop.Type);
                EmitUnitReturn(state, curBb);
            }
            else
            {
                state.Body.EmitRet(curBb, state.ReadPlace(backingPlace, prop.Type));
            }
            FinalizeBody(ctx, funcTok, body, firstLocalVar, isOpenGeneric, state.PendingClauses, pendingOpenOffsets, propLocalNames);
            return;
        }

        state.PushScope();
        bool terminated = LowerFunctionBody(state, ref curBb, accessor.Body);
        if (!terminated && !body.IsBlockTerminated(curBb))
        {
            state.EmitScopeExit(curBb, popCount: 1);
            EmitUnitReturn(state, curBb);
        }
        else
        {
            state.PopScopeOnly();
        }

        FinalizeBody(ctx, funcTok, body, firstLocalVar, isOpenGeneric, state.PendingClauses, pendingOpenOffsets, propLocalNames);
    }

    private static void LowerModuleInit(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        MetaToken funcTok,
        FunctionSymbol? modInitSym,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var res = ctx.Resolution;
        var b = ctx.Builder;
        IReadOnlyList<LocalVariableSymbol> locals = modInitSym?.LocalVariables ?? [];

        var body = new EilBodyBuilder(0, (ushort)locals.Count, EilBodyFlags.None);
        var varSlots = new Dictionary<string, uint>(StringComparer.Ordinal);
        var varByHandle = new Dictionary<SymbolHandle, uint>();
        var varSlotsBySyntax = new Dictionary<VariableDeclaration, uint>();
        var tupleVarSlotsBySyntax = new Dictionary<VariableDeclaration, List<uint>>();
        var varTypes = new Dictionary<uint, TypeRef>();

        uint firstLocalVar = locals.Count > 0 ? (uint)b.LocalVarDefs.Count : EishoFormat.NoneIndex;
        var modLocalNames = locals.Count > 0 ? new List<string?>(locals.Count) : null;
        for (int i = 0; i < locals.Count; i++)
        {
            uint slot = (uint)i;
            var ls = locals[i];
            varSlots[ls.Name.Text] = slot;
            varByHandle[res.MakeHandle(SymbolKind.Variable, i)] = slot;
            varTypes[slot] = ls.Type;
            if (ls.Syntax is { } lDecl)
            {
                varSlotsBySyntax[lDecl] = slot;
                if (!tupleVarSlotsBySyntax.TryGetValue(lDecl, out var slotList))
                    tupleVarSlotsBySyntax[lDecl] = slotList = [];
                slotList.Add(slot);
            }
            modLocalNames!.Add(ls.Name.Text);
            b.LocalVarDefs.Add(new LocalVarDefRow
            {
                TypeBlob = ls.Type.IsResolved ? MetadataLowerer.EncodeType(ctx, ls.Type, isMethod: false) : 0,
                Flags = ls.Flags.HasFlag(VariableFlags.Mut) ? VarFlags.Mut : VarFlags.None
            });
        }

        uint curBb = body.DefineBlock();
        var state = new LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, new(), isOpenGeneric: false)
        {
            LocalVarSlotsBySyntax = varSlotsBySyntax,
            TupleVarSlotsBySyntax = tupleVarSlotsBySyntax
        };
        state.PushScope();

        // Initialize non-generic static fields with initializers (e.g., Console.stdinBacking / outBacking) in declaration order.
        for (int fi = 0; fi < res.FieldSymbols.Count; fi++)
        {
            var f = res.FieldSymbols[fi];
            if (!f.Flags.HasFlag(VariableFlags.Static) || f.Syntax?.Declarator.Initializer is not { } fInit)
                continue;
            if (f.Parent is { } fp && res.GetTypeSymbol(fp) is { GenericParameters.Count: > 0 })
                continue;
            var fHandle = res.MakeHandle(TableId.FieldDef, fi);
            if (!ctx.SymbolTokens.TryGetValue(fHandle, out var fTok))
                continue;

            var val = LowerExpr(state, ref curBb, fInit.Initializer);
            if (body.IsBlockTerminated(curBb))
                break;

            // Wrap concrete reference into dyn Trait fat pointer when a static field has trait-ref type (e.g., Writer mut& = Console.Stdout).
            if (TryUnwrapTraitTarget(res, f.Type, out var traitHandle) &&
                TryResolveConcreteTypeOfExpr(res, fInit.Initializer, out var concreteHandle))
            {
                var traitTok = MetadataLowerer.GetOrCreateTypeToken(ctx, traitHandle);
                var concreteTok = MetadataLowerer.GetOrCreateTypeToken(ctx, concreteHandle);
                if (!traitTok.IsNull && !concreteTok.IsNull)
                {
                    uint dynTmp = state.AllocTemp(curBb, f.Type);
                    body.EmitDynMake(curBb, EilPlace.Var(dynTmp), val, concreteTok, traitTok);
                    val = EilOperand.MoveVar(dynTmp);
                }
            }
            body.EmitAssignInit(curBb, EilPlace.Global(fTok), val);
        }

        // Initialize any non-const global variables with dynamic initializers next.
        for (int gi = 0; gi < res.GlobalVariableSymbols.Count; gi++)
        {
            var g = res.GlobalVariableSymbols[gi];
            if (g.Syntax?.Declarator.Initializer is { } init &&
                ctx.SymbolTokens.TryGetValue(res.MakeHandle(TableId.GlobalDef, gi), out var gTok))
            {
                var val = LowerExpr(state, ref curBb, init.Initializer);
                if (body.IsBlockTerminated(curBb))
                    break;

                // Wrap concrete reference into dyn Trait fat pointer when a global has trait-ref type (e.g., Writer mut& = Stdout).
                if (TryUnwrapTraitTarget(res, g.Type, out var traitHandle) &&
                    TryResolveConcreteTypeOfExpr(res, init.Initializer, out var concreteHandle))
                {
                    var traitTok = MetadataLowerer.GetOrCreateTypeToken(ctx, traitHandle);
                    var concreteTok = MetadataLowerer.GetOrCreateTypeToken(ctx, concreteHandle);
                    if (!traitTok.IsNull && !concreteTok.IsNull)
                    {
                        uint dynTmp = state.AllocTemp(curBb, g.Type);
                        body.EmitDynMake(curBb, EilPlace.Var(dynTmp), val, concreteTok, traitTok);
                        val = EilOperand.MoveVar(dynTmp);
                    }
                }
                body.EmitAssignInit(curBb, EilPlace.Global(gTok), val);
            }
        }

        // Execute top-level statements from the #pragma toplevel enable compilation unit.
        foreach (var tree in res.SyntaxTrees)
        {
            if (tree.Root is not CompilationUnit unit || !unit.EnablesTopLevelStatements)
                continue;
            foreach (var member in unit.Members)
            {
                if (body.IsBlockTerminated(curBb))
                    break;
                LowerTopLevelMember(state, ref curBb, member);
            }
        }

        if (!body.IsBlockTerminated(curBb))
        {
            state.EmitScopeExit(curBb, popCount: 1);
            EmitUnitReturn(state, curBb);
        }
        else
        {
            state.PopScopeOnly();
        }

        FinalizeBody(ctx, funcTok, body, firstLocalVar, isOpenGeneric: false, state.PendingClauses, pendingOpenOffsets, modLocalNames);
    }

    internal static bool TryUnwrapTraitTarget(ResolutionContext res, TypeRef type, out SymbolHandle traitHandle)
    {
        traitHandle = default;
        var cur = type;
        while (cur.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType)
        {
            cur = cur.SpecialType switch
            {
                AliasSemanticType a => a.TargetType,
                ReferenceSemanticType r => r.ElementType,
                DynSemanticType d => d.TargetType,
                _ => cur
            };
        }
        if (cur.Handle is { } h && res.GetTypeSymbol(h) is { TypeKind: TypeKind.Trait })
        {
            traitHandle = h;
            return true;
        }
        return false;
    }

    internal static bool TryResolveConcreteTypeOfExpr(ResolutionContext res, Expression expr, out SymbolHandle concreteHandle)
    {
        concreteHandle = default;
        TypeRef? ty = null;
        if (expr is UnaryExpression u && u.OperatorToken.Kind == Maho.Syntax.TokenKind.Ampersand)
            expr = u.Operand;
        if (res.ResolvedTree.TryGetReference(expr, out var rh))
        {
            ty = res.GetSymbol(rh) switch
            {
                FieldSymbol fs => fs.Type,
                GlobalVariableSymbol gs => gs.Type,
                LocalVariableSymbol ls => ls.Type,
                ParameterSymbol ps => ps.Type,
                _ => null
            };
        }
        ty ??= res.GetExpressionType(expr);
        if (ty is not { IsResolved: true } t)
            return false;
        var cur = t;
        if (cur.SpecialType is ReferenceSemanticType r) cur = r.ElementType;
        if (cur.Handle is { } h && res.GetTypeSymbol(h) is { TypeKind: not TypeKind.Trait })
        {
            concreteHandle = h;
            return true;
        }
        return false;
    }

    private static void FinalizeBody(
        LoweringContext ctx,
        MetaToken funcTok,
        EilBodyBuilder body,
        uint firstLocalVar,
        bool isOpenGeneric,
        List<PendingExceptionClause> pendingClauses,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets,
        IReadOnlyList<string?>? localNames = null)
    {
        var b = ctx.Builder;
        if (pendingClauses.Count == 0)
            body.SimplifyTrampolineBlocks();
        byte[] bytecode = body.ToBytes();
        var (relOffset, length) = isOpenGeneric
            ? b.Il.AppendOpenGeneric(bytecode)
            : b.Il.AppendConcrete(bytecode);

        uint firstExc = EishoFormat.NoneIndex;
        if (pendingClauses.Count > 0)
        {
            firstExc = (uint)b.ExceptionClauses.Count;
            uint[] blockOffsets = body.ComputeBlockOffsets();
            foreach (var c in pendingClauses)
            {
                uint tryStart = blockOffsets[c.TryStartBb];
                uint tryEnd = c.TryEndBb < blockOffsets.Length ? blockOffsets[c.TryEndBb] : length;
                uint hStart = blockOffsets[c.HandlerBb];
                uint hEnd = c.HandlerEndBb < blockOffsets.Length ? blockOffsets[c.HandlerEndBb] : length;
                b.ExceptionClauses.Add(new ExceptionClauseRow
                {
                    Kind = c.Kind,
                    TryOffset = tryStart,
                    TryLength = tryEnd > tryStart ? tryEnd - tryStart : 0,
                    HandlerOffset = hStart,
                    HandlerLength = hEnd > hStart ? hEnd - hStart : 0,
                    CatchTypeToken = c.CatchTypeToken
                });
            }
        }

        var fbFlags = FunctionBodyFlags.None;
        if (isOpenGeneric) fbFlags |= FunctionBodyFlags.IsOpenGeneric;
        if (firstExc != EishoFormat.NoneIndex) fbFlags |= FunctionBodyFlags.HasExceptionClauses;

        uint bodyRowIndex = (uint)b.FunctionBodies.Count;
        b.FunctionBodies.Add(new FunctionBodyRow
        {
            IlOffset = relOffset,
            IlLength = length,
            MaxStackOrRegs = body.TotalVarCount,
            BodyFlags = fbFlags,
            FirstLocalVar = firstLocalVar,
            FirstExceptionClause = firstExc,
            FirstLocalFunc = EishoFormat.NoneIndex,
            FirstLocalType = EishoFormat.NoneIndex,
            DeferredConstRow = EishoFormat.NoneIndex
        });

        if (isOpenGeneric)
            pendingOpenOffsets.Add((bodyRowIndex, relOffset));

        if (localNames is { Count: > 0 })
        {
            var offsets = new uint[localNames.Count];
            bool anyNamed = false;
            for (int i = 0; i < localNames.Count; i++)
            {
                string? name = localNames[i];
                if (IsUnsynthesizedLocalName(name))
                {
                    offsets[i] = b.Strings.Add(name!);
                    anyNamed = true;
                }
            }
            if (anyNamed)
            {
                b.LocalScopes.Add(new LocalScopeRow
                {
                    FuncBodyRow = bodyRowIndex,
                    StartIl = 0,
                    EndIl = length,
                    NamesBlob = b.Blobs.Add(EilLocalNamesCodec.Encode(offsets))
                });
            }
        }

        int funcRowIdx = (int)funcTok.Row;
        if (funcRowIdx >= 0 && funcRowIdx < b.FuncDefs.Count)
        {
            var row = b.FuncDefs[funcRowIdx];
            var updatedFlags = row.Flags | EishoCodec.FuncFlags.HasBody;
            if (isOpenGeneric) updatedFlags |= EishoCodec.FuncFlags.IsOpenGenericBody;
            if (body.Flags.HasFlag(EilBodyFlags.HasGcOps)) updatedFlags |= EishoCodec.FuncFlags.UsesManaged;
            row.SetPacked(updatedFlags, row.SpecialKind, row.CallingConvention, row.KindSpecific);
            row.BodyRow = bodyRowIndex;
            b.FuncDefs[funcRowIdx] = row;
        }
    }

    /// <summary>Deferred exception-clause range recorded in basic-block coordinates before byte-offset patching.</summary>
    internal readonly record struct PendingExceptionClause(
        ExceptionClauseKind Kind,
        uint TryStartBb,
        uint TryEndBb,
        uint HandlerBb,
        uint HandlerEndBb,
        MetaToken CatchTypeToken);

    private static Dictionary<string, bool>? BuildLocalDefines(LoweringContext ctx, SyntaxNode node)
    {
        var source = node.GetSource();
        if (source is null)
            return null;
        foreach (var tree in ctx.Resolution.SyntaxTrees)
        {
            if (tree.Root is not CompilationUnit unit || unit.Defines.Count == 0)
                continue;
            if (!ReferenceEquals(tree.Root.GetSource(), source))
                continue;
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var def in unit.Defines)
                map[def.Name.Value] = !def.IsUndef;
            return map;
        }
        return null;
    }

    /// <summary>Per-function mutable lowering state tracking variable slots, temps, scopes, labels, and unwind drops.</summary>
    internal sealed class LowerState(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        EilBodyBuilder body,
        Dictionary<string, uint> varSlots,
        Dictionary<SymbolHandle, uint> varByHandle,
        Dictionary<uint, TypeRef> varTypes,
        Dictionary<string, MetaToken> callables,
        Dictionary<string, (uint Index, MetaToken TypeTok)> constParams,
        bool isOpenGeneric)
    {
        public LoweringContext Ctx { get; } = ctx;
        public OwnershipTypeClassifier Classifier { get; } = classifier;
        public EilBodyBuilder Body { get; } = body;
        public Dictionary<string, uint> VarSlots { get; } = varSlots;
        public Dictionary<SymbolHandle, uint> VarByHandle { get; } = varByHandle;
        public Dictionary<uint, TypeRef> VarTypes { get; } = varTypes;
        public Dictionary<string, MetaToken> Callables { get; } = callables;
        public Dictionary<string, (uint Index, MetaToken TypeTok)> ConstParams { get; } = constParams;
        public bool IsOpenGeneric { get; } = isOpenGeneric;
        public Dictionary<string, uint> Labels { get; } = new(StringComparer.Ordinal);
        public Stack<(uint ContinueBb, uint BreakBb, int ScopeDepth)> Loops { get; } = new();
        public List<PendingExceptionClause> PendingClauses { get; } = [];
        public DropUnwindBuilder DropUnwind { get; } = new();
        public Dictionary<uint, uint> DropFlagByVar { get; } = [];
        public List<ScopeFrame> Scopes { get; } = [];
        public int LambdaCounter { get; set; }
        public Dictionary<string, bool>? LocalDefines { get; init; }
        public Dictionary<VariableDeclaration, uint>? LocalVarSlotsBySyntax { get; init; }
        public Dictionary<VariableDeclaration, List<uint>>? TupleVarSlotsBySyntax { get; init; }
        public Dictionary<uint, GeneratorLoweringInfo> GeneratorVarSlots { get; } = [];
        public Dictionary<uint, IReadOnlyList<TypeRef>?> GeneratorVarTypeArgs { get; } = [];
        public GeneratorLoweringState? Generator { get; set; }
        public AsyncLoweringState? Async { get; set; }
        public int TryDepth { get; set; }
        public TypeRef CurrentReturnType { get; init; } = TypeRef.Unresolved;

        /// <summary>Allocates a declared/persistent local variable slot (<c>$N</c>) and emits <c>var.live</c>.</summary>
        public uint AllocLocal(uint bb, TypeRef? type = null)
        {
            uint v = Body.AddVar();
            Body.EmitVarLive(bb, v);
            if (type is { IsResolved: true } t)
                VarTypes[v] = t;
            return v;
        }

        /// <summary>Allocates an inline compiler temporary slot (<c>%N</c>) omitted from top-level <c>var</c> declarations.</summary>
        public uint AllocTemp(uint bb, TypeRef? type = null)
        {
            uint v = Body.AddTemp();
            if (type is { IsResolved: true } t)
                VarTypes[v] = t;
            return v;
        }

        /// <summary>Returns the existing variable slot for a symbol/name or allocates a new local slot.</summary>
        public uint EnsureVar(uint bb, string name, SymbolHandle? handle = null, TypeRef? type = null)
        {
            if (handle is { } h && VarByHandle.TryGetValue(h, out uint byH))
                return byH;
            if (VarSlots.TryGetValue(name, out uint existing))
                return existing;
            uint v = AllocLocal(bb, type);
            VarSlots[name] = v;
            if (handle is { } nh)
                VarByHandle[nh] = v;
            return v;
        }

        /// <summary>Wraps <paramref name="place"/> as <c>copy</c>, <c>move</c>, or <c>copy_or_move</c> based on ownership classification.</summary>
        public EilOperand ReadPlace(EilPlace place, TypeRef? type = null)
        {
            if (IsOpenGeneric)
                return EilOperand.CopyOrMove(place);

            TypeRef effective = type ?? (place.RootKind == EilPlaceRootKind.Var && VarTypes.TryGetValue(place.VarIndex, out var vt) ? vt : TypeRef.Unresolved);
            if (effective.IsResolved && Classifier.Classify(effective) == OwnershipKind.Move)
                return EilOperand.Move(place);
            return EilOperand.Copy(place);
        }

        /// <summary>Clears the drop flag of a local variable when its value is moved out.</summary>
        public void MarkMoved(uint bb, EilOperand op)
        {
            if (op.Kind is EilOperandKind.Move or EilOperandKind.CopyOrMove &&
                op.Place.RootKind == EilPlaceRootKind.Var &&
                (op.Place.Projections is null || op.Place.Projections.Length == 0) &&
                DropFlagByVar.TryGetValue(op.Place.VarIndex, out uint df))
            {
                Body.EmitDropFlagSet(bb, df, isLive: false);
            }
        }

        /// <summary>Pushes a new lexical scope frame for tracking borrows and drops.</summary>
        public void PushScope() => Scopes.Add(new ScopeFrame());
        /// <summary>Pops the top lexical scope frame without emitting drops (caller already emitted them).</summary>
        public void PopScopeOnly() { if (Scopes.Count > 0) Scopes.RemoveAt(Scopes.Count - 1); }
    }

    private static MetaToken GetUnitTypeToken(LoweringContext ctx)
    {
        if (!ctx.UnitTypeSpecToken.IsNull)
            return ctx.UnitTypeSpecToken;
        if (ctx.TupleTypeDefToken.IsNull)
            return MetaToken.Null;
        var tok = MetadataLowerer.GetOrCreateTypeSpec(ctx, TypeRef.EmptyTuple, isMethod: false);
        ctx.UnitTypeSpecToken = tok;
        return tok;
    }

    private static void PopulateConstGenericIndices(
        LoweringContext ctx,
        SymbolHandle? ownerHandle,
        IReadOnlyList<SymbolHandle> ownGps,
        Dictionary<string, (uint Index, MetaToken TypeTok)> target)
    {
        var res = ctx.Resolution;

        void AddGps(IReadOnlyList<SymbolHandle> gps)
        {
            for (int i = 0; i < gps.Count; i++)
            {
                if (res.GetGenericParameterSymbol(gps[i]) is { } gp &&
                    gp.ParameterKind is GenericParameterKind.Constant or GenericParameterKind.Integer or GenericParameterKind.Float)
                {
                    var tTok = gp.ConstantType.Handle is { } ch
                        ? MetadataLowerer.GetOrCreateTypeToken(ctx, ch)
                        : ctx.I32TypeToken;
                    if (tTok.IsNull)
                        tTok = ctx.I32TypeToken;
                    target[gp.Name.Text] = ((uint)i, tTok);
                }
            }
        }

        if (ownerHandle is { } ph)
        {
            if (res.GetTypeSymbol(ph) is { GenericParameters.Count: > 0 } ownerType)
                AddGps(ownerType.GenericParameters);
            else if (res.GetExtensionSymbol(ph) is { GenericParameters.Count: > 0 } ownerExt)
                AddGps(ownerExt.GenericParameters);
        }

        AddGps(ownGps);
    }

    private static bool IsOwnerGeneric(ResolutionContext res, SymbolHandle? owner)
        => owner is { } h && (
            res.GetTypeSymbol(h) is { GenericParameters.Count: > 0 } ||
            res.GetExtensionSymbol(h) is { GenericParameters.Count: > 0 });

    internal static EilOperand LowerBlockExprForGenerator(LowerState s, ref uint bb, BlockExpression block) =>
        LowerBlockExpr(s, ref bb, block);

    internal static void LowerLocalsForGenerator(LowerState s, ref uint bb, IReadOnlyList<Local> locals)
    {
        foreach (var local in locals)
        {
            if (local is LocalStatement stmt && (LowerStatement(s, ref bb, stmt) || s.Body.IsBlockTerminated(bb)))
                return;
        }
    }

    internal static bool LowerStatementForGenerator(LowerState s, ref uint bb, LocalStatement stmt)
        => LowerStatement(s, ref bb, stmt);

    private static bool IsUnsynthesizedLocalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        if (name[0] is '<' or '$')
            return false;
        if (name.StartsWith("__init_", StringComparison.Ordinal) ||
            name.StartsWith("__drop", StringComparison.Ordinal) ||
            name.StartsWith("__tmp", StringComparison.Ordinal) ||
            name.StartsWith("__gen", StringComparison.Ordinal))
            return false;
        return name.IndexOf('$') < 0;
    }

    internal static void FinalizeBodyForGenerator(
        LoweringContext ctx,
        MetaToken funcTok,
        EilBodyBuilder body,
        uint firstLocalVar,
        bool isOpenGeneric,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets,
        IReadOnlyList<string?>? localNames = null)
        => FinalizeBody(ctx, funcTok, body, firstLocalVar, isOpenGeneric, [], pendingOpenOffsets, localNames);

    internal static MetaToken GetUnitTypeTokenForAsync(LoweringContext ctx) => GetUnitTypeToken(ctx);

    private static void EmitUnitReturn(LowerState s, uint bb)
    {
        var unitTok = GetUnitTypeToken(s.Ctx);
        if (!unitTok.IsNull)
        {
            uint u = s.AllocTemp(bb);
            s.Body.EmitAggTuple(bb, EilPlace.Var(u), unitTok, []);
            s.Body.EmitRet(bb, EilOperand.MoveVar(u));
        }
        else
        {
            s.Body.EmitRet(bb, EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, 0)));
        }
    }
}
