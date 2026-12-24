using System;
using System.Collections.Generic;
using System.Linq;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.Tables;
using Maho.Resolution;
using Maho.Syntax;
using EishoAccessibility = EishoCodec.Accessibility;
using EishoCallingConv = EishoCodec.CallingConventionKind;
using EishoConstKind = EishoCodec.ConstantValueKind;
using EishoGenericKind = EishoCodec.GenericParameterKind;
using EishoLifetimeKind = EishoCodec.LifetimeKind;
using EishoReceiverKind = EishoCodec.ReceiverKind;
using EishoSpecialFunc = EishoCodec.SpecialFunctionKind;
using EishoTypeKind = EishoCodec.TypeKind;
using EishoVariantKind = EishoCodec.VariantKind;
using MahoAccessibility = Maho.Resolution.Accessibility;
using MahoCallingConv = Maho.Resolution.CallingConventionKind;
using MahoConstKind = Maho.Resolution.ConstantValueKind;
using MahoGenericKind = Maho.Syntax.GenericParameterKind;
using MahoLifetimeKind = Maho.Resolution.LifetimeKind;
using MahoReceiverKind = Maho.Syntax.ReceiverKind;
using MahoSpecialFunc = Maho.Syntax.SpecialFunctionKind;
using MahoTypeFlags = Maho.Resolution.TypeFlags;
using MahoTypeKind = Maho.Resolution.TypeKind;
using MahoVariantKind = Maho.Syntax.EnumVariantKind;

namespace Maho.Lowering.Metadata;

/// <summary>
/// Lowers a resolved Maho <see cref="ResolutionContext"/> directly into Eisho binary metadata tables and heaps.
/// </summary>
internal sealed class MetadataLowerer
{
    public void Lower(LoweringContext ctx)
    {
        var res = ctx.Resolution;
        var b = ctx.Builder;
        var opts = ctx.Options;

        // 1. Referenced modules (ModuleRef)
        foreach (var dep in res.ReferencedProjects)
        {
            var refTok = b.ModuleRefs.Add(new ModuleRefRow
            {
                CanonicalNameStr = b.Strings.Add(dep.ModuleName),
                AliasStr = 0,
                FingerprintGuid = 0,
                Flags = ModuleRefFlags.Direct
            });
            ctx.ModuleRefTokens[dep.ProjectId] = refTok;
        }

        // 2. Topological Namespace trie (row 0 = global root)
        var nsOrder = CollectNamespacesTopological(res);
        for (int i = 0; i < nsOrder.Count; i++)
        {
            var node = nsOrder[i];
            uint parentRow = i == 0 || node.Parent is null ? 0u : ctx.NamespaceRows[node.Parent];
            uint nameStr = i == 0 ? 0u : b.Strings.Add(node.Name.Text);
            ctx.NamespaceRows[node] = (uint)i;
            b.Namespaces.Add(new NamespaceRow
            {
                ParentNs = parentRow,
                NameStr = nameStr,
                FirstType = 0,
                FirstFunc = 0
            });
        }

        uint GetNsRow(NamespaceTrieNode? node)
            => node is not null && ctx.NamespaceRows.TryGetValue(node, out uint row) ? row : 0u;

        bool IncludeSymbol(MahoAccessibility acc) => opts.Visibility switch
        {
            EishoVisibilityScope.All => true,
            EishoVisibilityScope.Public => acc == MahoAccessibility.Public,
            _ => acc is MahoAccessibility.Public or MahoAccessibility.Internal
        };

        // 3. Partition declarations into canonical spec order
        var topTypes = res.TypeSymbols
            .OrderBy(t => GetNsRow(t.ContainingNamespace))
            .ThenBy(t => t.ID.Value)
            .ToList();

        var nestedMemberTypes = res.NestedTypeSymbols
            .Where(t => t is MemberTypeSymbol)
            .Cast<MemberTypeSymbol>()
            .OrderBy(t => t.Parent?.ID.Value ?? 0)
            .ThenBy(t => t.ID.Value)
            .ToList();

        var localTypes = res.NestedTypeSymbols
            .Where(t => t is LocalTypeSymbol)
            .Cast<LocalTypeSymbol>()
            .OrderBy(t => t.Parent?.ID.Value ?? 0)
            .ThenBy(t => t.ID.Value)
            .ToList();

        var allTypes = new List<Symbol>(topTypes.Count + nestedMemberTypes.Count + localTypes.Count);
        allTypes.AddRange(topTypes);
        allTypes.AddRange(nestedMemberTypes);
        allTypes.AddRange(localTypes);

        var freeFuncs = res.FunctionSymbols
            .OrderBy(f => GetNsRow(f.ContainingNamespace))
            .ThenBy(f => f.ID.Value)
            .ToList();

        var memberMethods = res.MethodSymbols
            .Where(m => m is MemberMethodSymbol)
            .OrderBy(m => m.Parent?.ID.Value ?? 0)
            .ThenBy(m => m.ID.Value)
            .ToList();

        var extMethods = res.MethodSymbols
            .Where(m => m is not MemberMethodSymbol and not LocalFunctionSymbol)
            .OrderBy(m => m.Parent?.ID.Value ?? 0)
            .ThenBy(m => m.ID.Value)
            .ToList();

        var localFuncs = res.MethodSymbols
            .Where(m => m is LocalFunctionSymbol)
            .OrderBy(m => m.Parent?.ID.Value ?? 0)
            .ThenBy(m => m.ID.Value)
            .ToList();

        var allFuncs = new List<Symbol>(freeFuncs.Count + memberMethods.Count + extMethods.Count + localFuncs.Count);
        allFuncs.AddRange(freeFuncs);
        allFuncs.AddRange(memberMethods);
        allFuncs.AddRange(extMethods);
        allFuncs.AddRange(localFuncs);

        // Pre-assign MetaTokens so cross-references (Owner, BaseClause, TypeSig, Attr, Conformance) always resolve.
        for (int i = 0; i < allTypes.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(allTypes[i])] = MetaToken.Make(TableId.TypeDef, (uint)i);
        for (int i = 0; i < allFuncs.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(allFuncs[i])] = MetaToken.Make(TableId.FuncDef, (uint)i);
        for (int i = 0; i < res.ExtensionSymbols.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(res.ExtensionSymbols[i])] = MetaToken.Make(TableId.ExtensionDef, (uint)i);

        var allAttrs = res.AttributeSymbols.Cast<Symbol>().Concat(res.NestedAttributeSymbols).ToList();
        for (int i = 0; i < allAttrs.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(allAttrs[i])] = MetaToken.Make(TableId.AttrDef, (uint)i);

        // Group children by owner for strictly monotonic sentinel ranges.
        var fieldsByType = GroupByParent(res.FieldSymbols, f => f.Parent);
        var fieldsByVariant = new Dictionary<SymbolHandle, List<FieldSymbol>>();
        foreach (var f in res.FieldSymbols)
        {
            if (f.Parent is { Kind: SymbolKind.EnumVariant } vh)
                GetOrCreate(fieldsByVariant, vh).Add(f);
        }

        var methodsByType = new Dictionary<SymbolHandle, List<MethodSymbol>>();
        var methodsByExt = new Dictionary<SymbolHandle, List<MethodSymbol>>();
        foreach (var m in memberMethods)
        {
            if (m.Parent is { } ph)
                GetOrCreate(methodsByType, ph).Add(m);
        }
        foreach (var m in extMethods)
        {
            if (m.Parent is { } ph)
                GetOrCreate(methodsByExt, ph).Add(m);
        }

        var variantsByType = new Dictionary<SymbolHandle, List<Symbol>>();
        foreach (var ev in res.EnumVariantSymbols)
            GetOrCreate(variantsByType, ev.ContainingType).Add(ev);
        foreach (var uv in res.UnionVariantSymbols)
            GetOrCreate(variantsByType, uv.ContainingType).Add(uv);

        var propsByOwner = GroupByParent(res.PropertySymbols, p => p.Parent);
        for (int i = 0; i < res.PropertySymbols.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(res.PropertySymbols[i])] = MetaToken.Make(TableId.PropertyDef, (uint)i);
        for (int i = 0; i < res.AliasSymbols.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(res.AliasSymbols[i])] = MetaToken.Make(TableId.AliasDef, (uint)i);
        for (int i = 0; i < res.ConstantSymbols.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(res.ConstantSymbols[i])] = MetaToken.Make(TableId.ConstDef, (uint)i);
        for (int i = 0; i < res.GlobalVariableSymbols.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(res.GlobalVariableSymbols[i])] = MetaToken.Make(TableId.GlobalDef, (uint)i);

        // Track Namespace FirstType / FirstFunc boundaries
        var firstTypePerNs = new Dictionary<uint, uint>();
        for (int i = 0; i < topTypes.Count; i++)
        {
            uint nr = GetNsRow(topTypes[i].ContainingNamespace);
            firstTypePerNs.TryAdd(nr, (uint)i);
        }
        var firstFuncPerNs = new Dictionary<uint, uint>();
        for (int i = 0; i < freeFuncs.Count; i++)
        {
            uint nr = GetNsRow(freeFuncs[i].ContainingNamespace);
            firstFuncPerNs.TryAdd(nr, (uint)i);
        }

        uint runningType = (uint)topTypes.Count;
        for (int i = nsOrder.Count - 1; i >= 0; i--)
        {
            if (firstTypePerNs.TryGetValue((uint)i, out uint ft))
                runningType = ft;
            var nr = b.Namespaces[i];
            nr.FirstType = runningType;
            b.Namespaces[i] = nr;
        }
        uint runningFunc = (uint)freeFuncs.Count;
        for (int i = nsOrder.Count - 1; i >= 0; i--)
        {
            if (firstFuncPerNs.TryGetValue((uint)i, out uint ff))
                runningFunc = ff;
            var nr = b.Namespaces[i];
            nr.FirstFunc = runningFunc;
            b.Namespaces[i] = nr;
        }
        b.Namespaces.SetSentinel(new NamespaceRow
        {
            FirstType = (uint)topTypes.Count,
            FirstFunc = (uint)freeFuncs.Count
        });

        // 4. Emit GenericParamDef & FieldDef in strict monotonic order
        uint EmitGenericParams(IReadOnlyList<SymbolHandle> gpHandles, bool isMethod)
        {
            uint start = (uint)b.GenericParamDefs.Count;
            for (int i = 0; i < gpHandles.Count; i++)
            {
                var gh = gpHandles[i];
                ctx.GenericParamIndices[gh] = (uint)i;
                var gp = res.GetGenericParameterSymbol(gh);
                if (gp is null)
                {
                    b.GenericParamDefs.Add(new GenericParamDefRow());
                    continue;
                }
                var cFlags = GenericParamConstraintFlags.None;
                if (gp.IsVariadic) cFlags |= GenericParamConstraintFlags.IsVariadic;
                if (gp.HasExplicitLayout) cFlags |= GenericParamConstraintFlags.HasExplicitLayout;
                if (gp.HasExplicitSized) cFlags |= GenericParamConstraintFlags.HasExplicitSized;
                if (gp.HasExplicitUnsized) cFlags |= GenericParamConstraintFlags.HasExplicitUnsized;
                if (gp.HasExplicitObject) cFlags |= GenericParamConstraintFlags.HasExplicitObject;
                if (gp.HasExplicitClass) cFlags |= GenericParamConstraintFlags.HasExplicitClass;
                if (gp.HasExplicitManaged) cFlags |= GenericParamConstraintFlags.HasExplicitManaged;
                if (gp.HasExplicitUnmanaged) cFlags |= GenericParamConstraintFlags.HasExplicitUnmanaged;

                var eFlags = GenericParamExtraFlags.None;
                if (gp.HasExplicitStruct) eFlags |= GenericParamExtraFlags.HasExplicitStruct;
                if (gp.DefaultType is not null) eFlags |= GenericParamExtraFlags.HasDefault;
                if (gp.ConstantType.IsResolved) eFlags |= GenericParamExtraFlags.HasConstantType;

                var gpTok = b.GenericParamDefs.Add(new GenericParamDefRow
                {
                    NameStr = b.Strings.Add(gp.Name.Text),
                    ParamKind = MapGenericKind(gp.ParameterKind),
                    ConstraintFlags = cFlags,
                    ExtraFlags = eFlags,
                    ConstTypeBlob = gp.ConstantType.IsResolved ? EncodeType(ctx, gp.ConstantType, isMethod) : 0,
                    DefaultTypeBlob = gp.DefaultType is { } dt ? EncodeType(ctx, dt, isMethod) : 0,
                    FirstConstraint = (uint)b.GenericConstraints.Count
                });
                ctx.SymbolTokens[gh] = gpTok;

                foreach (var constraint in gp.Constraints)
                {
                    if (!constraint.IsResolved && !constraint.IsSpecial)
                        continue;
                    b.GenericConstraints.Add(new GenericConstraintRow
                    {
                        Owner = gpTok,
                        ConstraintKind = GenericConstraintKind.TypeBound,
                        TargetBlobOrLifetime = EncodeType(ctx, constraint, isMethod),
                        SecondaryToken = constraint.Handle is { } ch ? GetOrCreateTypeToken(ctx, ch) : MetaToken.Null
                    });
                }

                foreach (var lt in gp.OutlivesLifetimes)
                {
                    b.GenericConstraints.Add(new GenericConstraintRow
                    {
                        Owner = gpTok,
                        ConstraintKind = GenericConstraintKind.LifetimeOutlives,
                        LifetimeKind = MapLifetimeKind(lt.Kind),
                        TargetBlobOrLifetime = (uint)lt.ElidedSlot
                    });
                }
            }
            return start;
        }

        // Track type ranges and emit TypeDefs (generic params + fields + variants emitted in order)
        uint fieldCursor = 0;
        uint methodCursor = (uint)freeFuncs.Count;
        var methodStartByType = new Dictionary<SymbolHandle, uint>();
        foreach (var t in allTypes)
        {
            var th = ResolutionContext.GetHandle(t);
            methodStartByType[th] = methodCursor;
            if (methodsByType.TryGetValue(th, out var ms))
                methodCursor += (uint)ms.Count;
        }

        var fieldDefsPending = new List<(FieldSymbol Field, uint GpStart)>();
        var variantFieldsPending = new List<FieldSymbol>();
        var tupleVariantParamsPending = new List<SymbolHandle>();

        foreach (var t in allTypes)
        {
            var th = ResolutionContext.GetHandle(t);
            var typeTok = ctx.SymbolTokens[th];
            IReadOnlyList<SymbolHandle> gpHandles = t switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                _ => []
            };
            uint firstGp = EmitGenericParams(gpHandles, isMethod: false);

            uint firstField = (uint)fieldDefsPending.Count;
            bool hasGenericFields = false;
            if (fieldsByType.TryGetValue(th, out var fs))
            {
                foreach (var f in fs)
                {
                    if (f.GenericParameters.Count > 0)
                        hasGenericFields = true;
                    fieldDefsPending.Add((f, 0));
                    ctx.SymbolTokens[ResolutionContext.GetHandle(f)] = MetaToken.Make(TableId.FieldDef, (uint)(fieldDefsPending.Count - 1));
                }
            }
            fieldCursor = (uint)fieldDefsPending.Count;

            uint firstMethod = methodStartByType[th];
            uint firstVariant = (uint)b.VariantDefs.Count;
            if (variantsByType.TryGetValue(th, out var vs))
            {
                foreach (var v in vs)
                {
                    if (v is EnumVariantSymbol ev)
                    {
                        uint payload = 0;
                        ushort memberCount = 0;
                        if (ev.VariantKind == MahoVariantKind.Tuple)
                        {
                            payload = (uint)(res.ParameterSymbols.Count + tupleVariantParamsPending.Count);
                            memberCount = (ushort)ev.Parameters.Count;
                            tupleVariantParamsPending.AddRange(ev.Parameters);
                        }
                        else if (ev.VariantKind == MahoVariantKind.Struct)
                        {
                            payload = (uint)variantFieldsPending.Count; // adjusted below after type fields
                            memberCount = (ushort)ev.Fields.Count;
                            foreach (var fh in ev.Fields)
                            {
                                if (res.GetFieldSymbol(fh) is { } vf)
                                    variantFieldsPending.Add(vf);
                            }
                        }

                        var evTok = b.VariantDefs.Add(new VariantDefRow
                        {
                            NameStr = b.Strings.Add(ev.Name.Text),
                            VariantKind = ev.VariantKind switch
                            {
                                MahoVariantKind.Tuple => EishoVariantKind.EnumTuple,
                                MahoVariantKind.Struct => EishoVariantKind.EnumStruct,
                                _ => EishoVariantKind.EnumUnit
                            },
                            Flags = ev.ExplicitValue is not null ? VariantFlags.HasExplicitValue : VariantFlags.None,
                            MemberCount = memberCount,
                            PayloadRef = payload,
                            DiscriminantOrIndex = unchecked((uint)ev.DiscriminantValue)
                        });
                        ctx.SymbolTokens[ResolutionContext.GetHandle(ev)] = evTok;
                    }
                    else if (v is UnionVariantSymbol uv)
                    {
                        var uvTok = b.VariantDefs.Add(new VariantDefRow
                        {
                            NameStr = b.Strings.Add(uv.Name.Text),
                            VariantKind = EishoVariantKind.UnionMember,
                            Flags = uv.Attributes.Count > 0 ? VariantFlags.HasCustomAttrs : VariantFlags.None,
                            MemberCount = 0,
                            PayloadRef = EncodeType(ctx, uv.Type, isMethod: false),
                            DiscriminantOrIndex = (uint)uv.VariantIndex
                        });
                        ctx.SymbolTokens[ResolutionContext.GetHandle(uv)] = uvTok;
                    }
                }
            }

            MahoTypeKind tKind = t switch
            {
                TypeSymbol ts => ts.TypeKind,
                NestedTypeSymbol nts => nts.TypeKind,
                _ => MahoTypeKind.Struct
            };
            MahoTypeFlags rawFlags = t switch
            {
                TypeSymbol ts => ts.Flags,
                NestedTypeSymbol nts => nts.Flags,
                _ => MahoTypeFlags.None
            };
            bool isTopLevel = t is TypeSymbol;
            var acc = AccessibilityExtensions.FromTypeFlags(rawFlags, isTopLevel);
            var eishoFlags = MapTypeFlags(rawFlags, acc);
            if (IncludeSymbol(acc))
                eishoFlags |= EishoCodec.TypeFlags.IsExported;

            var metaFlags = TypeMetaFlags.None;
            if (gpHandles.Count > 0) metaFlags |= TypeMetaFlags.IsGenericDef;
            if (hasGenericFields) metaFlags |= TypeMetaFlags.HasGenericFields;
            if (t.IsMacroGenerated) metaFlags |= TypeMetaFlags.IsMacroGenerated;
            if (propsByOwner.ContainsKey(th)) metaFlags |= TypeMetaFlags.HasProperties;

            List<TypeRef> baseTypes = t switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            if (baseTypes.Count > 0) metaFlags |= TypeMetaFlags.HasBaseClause;

            List<SymbolHandle> linBases = t switch
            {
                TypeSymbol ts => ts.LinearizedBases,
                NestedTypeSymbol nts => nts.LinearizedBases,
                _ => []
            };
            if (opts.IncludeLinearizedBases && linBases.Count > 0) metaFlags |= TypeMetaFlags.HasLinearizedBases;

            List<SymbolHandle> attrs = t switch
            {
                TypeSymbol ts => ts.Attributes,
                NestedTypeSymbol nts => nts.Attributes,
                _ => []
            };
            if (attrs.Count > 0) metaFlags |= TypeMetaFlags.HasCustomAttrs;

            MetaToken ownerTok = t switch
            {
                TypeSymbol ts => MetaToken.Make(TableId.Namespace, GetNsRow(ts.ContainingNamespace)),
                NestedTypeSymbol nts when nts.Parent is { } ph => ResolveOwnerToken(ctx, ph),
                _ => MetaToken.Make(TableId.Namespace, 0)
            };

            b.TypeDefs.Add(new TypeDefRow
            {
                NameStr = b.Strings.Add(t.Name.Text),
                Owner = ownerTok,
                Flags = eishoFlags,
                TypeKind = MapTypeKind(tKind),
                KindFlags = 0,
                MetaFlags = metaFlags,
                FirstGenericParam = firstGp,
                FirstField = firstField,
                FirstMethod = firstMethod,
                FirstVariant = firstVariant
            });

            foreach (var bt in baseTypes)
            {
                b.BaseClauses.Add(new BaseClauseRow
                {
                    Owner = typeTok,
                    BaseToken = bt.Handle is { } bh ? GetOrCreateTypeToken(ctx, bh) : MetaToken.Null,
                    TypeBlob = EncodeType(ctx, bt, isMethod: false),
                    Flags = BaseClauseFlags.None
                });
            }

            if (opts.IncludeLinearizedBases)
            {
                foreach (var lb in linBases)
                {
                    b.LinearizedBases.Add(new LinearizedBaseRow
                    {
                        TypeToken = typeTok,
                        BaseToken = GetOrCreateTypeToken(ctx, lb)
                    });
                }
            }
        }
        uint typeGpEnd = (uint)b.GenericParamDefs.Count;
        b.TypeDefs.SetSentinel(new TypeDefRow
        {
            FirstGenericParam = typeGpEnd,
            FirstField = (uint)fieldDefsPending.Count,
            FirstMethod = methodCursor,
            FirstVariant = (uint)b.VariantDefs.Count
        });

        // Adjust struct-enum variant PayloadRef to follow type fields contiguously.
        uint typeFieldCount = (uint)fieldDefsPending.Count;
        for (int i = 0; i < b.VariantDefs.Count; i++)
        {
            var vd = b.VariantDefs[i];
            if (vd.VariantKind == EishoVariantKind.EnumStruct)
            {
                vd.PayloadRef += typeFieldCount;
                b.VariantDefs[i] = vd;
            }
        }

        // Emit FieldDefs (type fields first, then struct enum variant fields)
        foreach (var (f, _) in fieldDefsPending)
            EmitFieldDef(ctx, f, EmitGenericParams(f.GenericParameters, isMethod: false));
        foreach (var vf in variantFieldsPending)
            EmitFieldDef(ctx, vf, EmitGenericParams(vf.GenericParameters, isMethod: false));
        b.FieldDefs.SetSentinel(new FieldDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        // Remove unused tupleVariantParamsPending variable placeholder; also emit tuple enum variant params after AttrDefs.
        _ = tupleVariantParamsPending;
        foreach (var fn in allFuncs)
        {
            var fh = ResolutionContext.GetHandle(fn);
            var funcTok = ctx.SymbolTokens[fh];
            IReadOnlyList<SymbolHandle> gpHandles = fn switch
            {
                FunctionSymbol fs => fs.GenericParameters,
                MethodSymbol ms => ms.GenericParameters,
                _ => []
            };
            uint firstGp = EmitGenericParams(gpHandles, isMethod: true);

            IReadOnlyList<SymbolHandle> paramHandles = fn switch
            {
                FunctionSymbol fs => fs.Parameters,
                MethodSymbol ms => ms.Parameters,
                _ => []
            };
            uint firstParam = (uint)b.ParamDefs.Count;
            foreach (var ph in paramHandles)
            {
                if (res.GetParameterSymbol(ph) is { } ps)
                {
                    var pFlags = MapVarFlags(ps.Flags, AccessibilityExtensions.FromVariableFlags(ps.Flags, isTopLevel: false));
                    if (ps.IsAlias) pFlags |= VarFlags.IsAlias;
                    pFlags = FlagHelpers.WithSubKind(pFlags, (byte)MapReceiverKind(ps.ReceiverKind));
                    var pTok = b.ParamDefs.Add(new ParamDefRow
                    {
                        NameStr = opts.IncludeParamNames ? b.Strings.Add(ps.Name.Text) : 0,
                        Flags = pFlags,
                        TypeBlob = EncodeType(ctx, ps.Type, isMethod: true)
                    });
                    ctx.SymbolTokens[ph] = pTok;
                }
            }

            FunctionFlags rawFlags = fn switch
            {
                FunctionSymbol fs => fs.Flags,
                MethodSymbol ms => ms.Flags,
                _ => FunctionFlags.None
            };
            bool isTopLevel = fn is FunctionSymbol;
            var acc = AccessibilityExtensions.FromFunctionFlags(rawFlags, isTopLevel);
            var eishoFlags = MapFuncFlags(rawFlags, acc);
            var specialKind = fn switch
            {
                FunctionSymbol fs => MapSpecialFunc(fs.SpecialKind),
                MethodSymbol ms => MapSpecialFunc(ms.SpecialKind),
                _ => EishoSpecialFunc.None
            };
            var callingConv = fn switch
            {
                FunctionSymbol fs => MapCallingConv(fs.CallingConvention),
                MethodSymbol ms => MapCallingConv(ms.CallingConvention),
                _ => EishoCallingConv.Default
            };

            string? intrSig = fn is FunctionSymbol f1 ? f1.IntrinsicSignature : ((MethodSymbol)fn).IntrinsicSignature;
            string? intrConstSig = fn is FunctionSymbol f2 ? f2.IntrinsicConstSignature : ((MethodSymbol)fn).IntrinsicConstSignature;
            string? litSuffix = fn is FunctionSymbol f3 ? f3.LiteralSuffix : ((MethodSymbol)fn).LiteralSuffix;
            SymbolName? explicitTrait = fn is MethodSymbol m1 ? m1.ExplicitTraitName : null;

            var metaFlags = FuncMetaFlags.None;
            if (gpHandles.Count > 0) metaFlags |= FuncMetaFlags.IsGenericDef;
            if (fn.IsMacroGenerated) metaFlags |= FuncMetaFlags.IsMacroGenerated;
            if (intrSig is not null || intrConstSig is not null || litSuffix is not null) metaFlags |= FuncMetaFlags.HasIntrinsic;
            if (explicitTrait is not null) metaFlags |= FuncMetaFlags.HasDispatchInfo;

            TypeRef sigType = fn switch
            {
                FunctionSymbol fs => fs.Type,
                MethodSymbol ms => ms.Type,
                _ => TypeRef.Unresolved
            };
            MetaToken ownerTok = fn switch
            {
                FunctionSymbol fs => MetaToken.Make(TableId.Namespace, GetNsRow(fs.ContainingNamespace)),
                MethodSymbol ms when ms.Parent is { } ph => ResolveOwnerToken(ctx, ph),
                _ => MetaToken.Make(TableId.Namespace, 0)
            };

            b.FuncDefs.Add(new FuncDefRow
            {
                NameStr = b.Strings.Add(fn.Name.Text),
                Owner = ownerTok,
                Flags = eishoFlags,
                SpecialKind = specialKind,
                CallingConvention = callingConv,
                MetaFlags = metaFlags,
                SignatureBlob = EncodeType(ctx, sigType, isMethod: true),
                FirstGenericParam = firstGp,
                FirstParam = firstParam,
                BodyRow = EishoFormat.NoneIndex
            });

            if (opts.IncludeIntrinsics && (intrSig is not null || intrConstSig is not null || litSuffix is not null))
            {
                b.IntrinsicBindings.Add(new IntrinsicBindingRow
                {
                    Target = funcTok,
                    SignatureStr = b.Strings.Add(intrSig),
                    ConstSignatureStr = b.Strings.Add(intrConstSig),
                    LiteralSuffixStr = b.Strings.Add(litSuffix),
                    OpOrSysId = 0
                });
            }

            if (explicitTrait is not null)
            {
                b.MemberDispatchInfos.Add(new MemberDispatchInfoRow
                {
                    MemberToken = funcTok,
                    ExplicitTraitToken = MetaToken.Null,
                    VTableSlot = EishoFormat.NoneSlot
                });
            }
        }
        b.FuncDefs.SetSentinel(new FuncDefRow
        {
            FirstGenericParam = (uint)b.GenericParamDefs.Count,
            FirstParam = (uint)b.ParamDefs.Count
        });

        // 6. Emit AttrDefs + Attribute ParamDefs
        foreach (var attr in allAttrs)
        {
            uint firstParam = (uint)b.ParamDefs.Count;
            IReadOnlyList<SymbolHandle> pHandles = attr switch
            {
                AttributeSymbol a1 => a1.Parameters,
                NestedAttributeSymbol a2 => a2.Parameters,
                _ => []
            };
            foreach (var ph in pHandles)
            {
                if (res.GetParameterSymbol(ph) is { } ps)
                {
                    b.ParamDefs.Add(new ParamDefRow
                    {
                        NameStr = opts.IncludeParamNames ? b.Strings.Add(ps.Name.Text) : 0,
                        Flags = MapVarFlags(ps.Flags, AccessibilityExtensions.FromVariableFlags(ps.Flags, isTopLevel: false)),
                        TypeBlob = EncodeType(ctx, ps.Type, isMethod: false)
                    });
                }
            }

            AttributeFlags rawAFlags = attr is AttributeSymbol aa1 ? aa1.Flags : ((NestedAttributeSymbol)attr).Flags;
            var aAcc = rawAFlags.HasFlag(AttributeFlags.Public) ? MahoAccessibility.Public : MahoAccessibility.Internal;
            var aFlags = (AttrFlags)MapAccessibility(aAcc);
            if (rawAFlags.HasFlag(AttributeFlags.Intrinsic)) aFlags |= AttrFlags.Intrinsic;
            if (rawAFlags.HasFlag(AttributeFlags.Const)) aFlags |= AttrFlags.Const;

            MetaToken ownerTok = attr switch
            {
                AttributeSymbol a1 => MetaToken.Make(TableId.Namespace, GetNsRow(a1.ContainingNamespace)),
                NestedAttributeSymbol a2 when a2.Parent is { } ph => ResolveOwnerToken(ctx, ph),
                _ => MetaToken.Make(TableId.Namespace, 0)
            };

            b.AttrDefs.Add(new AttrDefRow
            {
                NameStr = b.Strings.Add(attr.Name.Text),
                Owner = ownerTok,
                Flags = aFlags,
                FirstParam = firstParam,
                AllowedTargetsMask = 0
            });
        }
        b.AttrDefs.SetSentinel(new AttrDefRow { FirstParam = (uint)b.ParamDefs.Count });

        // 7. Emit Properties, Aliases, Constants, Globals, Extensions
        foreach (var prop in res.PropertySymbols)
        {
            var pAcc = AccessibilityExtensions.FromFunctionFlags(prop.Flags, isTopLevel: false);
            b.PropertyDefs.Add(new PropertyDefRow
            {
                NameStr = b.Strings.Add(prop.Name.Text),
                Owner = prop.Parent is { } ph ? ResolveOwnerToken(ctx, ph) : MetaToken.Null,
                Flags = MapFuncFlags(prop.Flags, pAcc),
                TypeBlob = EncodeType(ctx, prop.Type, isMethod: false),
                BackingField = prop.BackingField is { } bf ? ResolveOwnerToken(ctx, bf) : MetaToken.Null,
                GetterFunc = MetaToken.Null,
                SetterFunc = MetaToken.Null
            });
        }

        foreach (var alias in res.AliasSymbols)
        {
            uint firstGp = EmitGenericParams(alias.GenericParameters, isMethod: false);
            var aFlags = (AliasFlags)MapAccessibility(AccessibilityExtensions.FromTypeFlags((MahoTypeFlags)alias.Flags, alias.ContainingSymbol is null));
            if (alias.IsGlobalAlias) aFlags |= AliasFlags.IsGlobalAlias;
            if (alias.IsSourceGlobalAlias) aFlags |= AliasFlags.IsSourceGlobalAlias;
            if (alias.IsAbstractAssociatedType) aFlags |= AliasFlags.IsAbstractAssociatedType;
            if (alias.HasCompatibleConstraints) aFlags |= AliasFlags.HasCompatibleConstraints;

            MetaToken ownerTok = alias.ContainingSymbol is { } cs
                ? ResolveOwnerToken(ctx, cs)
                : MetaToken.Make(TableId.Namespace, GetNsRow(alias.ContainingNamespace));

            b.AliasDefs.Add(new AliasDefRow
            {
                NameStr = b.Strings.Add(alias.Name.Text),
                Owner = ownerTok,
                Flags = aFlags,
                TargetTypeBlob = alias.Target.IsResolved ? EncodeType(ctx, alias.Target, isMethod: false) : 0,
                FirstGenericParam = firstGp
            });
        }
        b.AliasDefs.SetSentinel(new AliasDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        Span<byte> f8 = stackalloc byte[8];
        foreach (var c in res.ConstantSymbols)
        {
            var acc = AccessibilityExtensions.FromVariableFlags(c.Flags, c.Parent == default);
            var vFlags = MapVarFlags(c.Flags, acc) | VarFlags.Const;
            var eKind = MapConstKind(c.Value.Kind);
            vFlags = FlagHelpers.WithSubKind(vFlags, (byte)eKind);

            uint inlineOrConst = EishoFormat.NoneIndex;
            if (opts.ConstValues != EishoFilterScope.None && c.Value.Kind != MahoConstKind.None)
            {
                if (c.Value.Kind == MahoConstKind.Bool)
                {
                    vFlags |= VarFlags.IsInlineScalar;
                    inlineOrConst = c.Value.AsBool ? 1u : 0u;
                }
                else if (c.Value.Kind == MahoConstKind.Char)
                {
                    vFlags |= VarFlags.IsInlineScalar;
                    inlineOrConst = c.Value.AsChar;
                }
                else if (c.Value.Kind == MahoConstKind.Int && c.Value.AsInt >= int.MinValue && c.Value.AsInt <= int.MaxValue)
                {
                    vFlags |= VarFlags.IsInlineScalar;
                    inlineOrConst = unchecked((uint)(int)c.Value.AsInt);
                }
                else if (c.Value.Kind == MahoConstKind.Str)
                {
                    uint usOff = b.UserStrings.Add(c.Value.AsStr);
                    var tok = b.ConstValues.Add(new ConstValueRow { Kind = eKind, PayloadBlobOrDataOff = usOff });
                    inlineOrConst = tok.Row;
                }
                else if (c.Value.Kind == MahoConstKind.Int)
                {
                    uint blobOff = b.Blobs.Add(c.Value.AsInt.ToByteArray(isUnsigned: false, isBigEndian: false));
                    var tok = b.ConstValues.Add(new ConstValueRow { Kind = eKind, PayloadBlobOrDataOff = blobOff });
                    inlineOrConst = tok.Row;
                }
                else if (c.Value.Kind == MahoConstKind.Float)
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(f8, c.Value.AsFloat);
                    uint blobOff = b.Blobs.Add(f8);
                    var tok = b.ConstValues.Add(new ConstValueRow { Kind = eKind, PayloadBlobOrDataOff = blobOff });
                    inlineOrConst = tok.Row;
                }
            }

            MetaToken ownerTok = c.Parent != default
                ? ResolveOwnerToken(ctx, c.Parent)
                : MetaToken.Make(TableId.Namespace, GetNsRow(c.ContainingNamespace));

            b.ConstDefs.Add(new ConstDefRow
            {
                NameStr = b.Strings.Add(c.Name.Text),
                Owner = ownerTok,
                Flags = vFlags,
                TypeBlob = EncodeType(ctx, c.Type, isMethod: false),
                InlineOrConstRow = inlineOrConst
            });
        }

        foreach (var g in res.GlobalVariableSymbols)
        {
            uint firstGp = EmitGenericParams(g.GenericParameters, isMethod: false);
            var acc = AccessibilityExtensions.FromVariableFlags(g.Flags, isTopLevel: true);
            var vFlags = MapVarFlags(g.Flags, acc);
            if (g.GenericParameters.Count > 0) vFlags |= VarFlags.IsGenericDef;

            b.GlobalDefs.Add(new GlobalDefRow
            {
                NameStr = b.Strings.Add(g.Name.Text),
                NamespaceRow = GetNsRow(g.ContainingNamespace),
                Flags = vFlags,
                TypeBlob = EncodeType(ctx, g.Type, isMethod: false),
                FirstGenericParam = firstGp,
                InitOrConstRef = EishoFormat.NoneIndex
            });
        }
        b.GlobalDefs.SetSentinel(new GlobalDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        foreach (var ext in res.ExtensionSymbols)
        {
            uint firstGp = EmitGenericParams(ext.GenericParameters, isMethod: false);
            b.ExtensionDefs.Add(new ExtensionDefRow
            {
                Owner = MetaToken.Make(TableId.Namespace, 0),
                Flags = (uint)MapAccessibility(ext.Accessibility),
                TargetTypeBlob = EncodeType(ctx, ext.TargetTypeRef, isMethod: false),
                TargetTypeToken = ext.TargetTypeHandle is { } th ? GetOrCreateTypeToken(ctx, th) : MetaToken.Null,
                FirstGenericParam = firstGp,
                FirstMethod = 0,
                FirstProperty = 0
            });
        }
        b.ExtensionDefs.SetSentinel(new ExtensionDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        // 8. Emit TraitConformances & ConformanceMemberMaps
        foreach (var conf in res.Conformances)
        {
            if (conf.ModuleProjectId != res.ProjectId)
                continue;
            uint firstMap = (uint)b.ConformanceMemberMaps.Count;
            foreach (var (tm, cm) in conf.MethodMap)
            {
                b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow
                {
                    TraitMemberToken = ResolveOwnerToken(ctx, tm),
                    ConcreteMemberToken = ResolveOwnerToken(ctx, cm)
                });
            }
            foreach (var (ta, ca) in conf.AssociatedTypeMap)
            {
                b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow
                {
                    TraitMemberToken = ResolveOwnerToken(ctx, ta),
                    ConcreteMemberToken = ResolveOwnerToken(ctx, ca)
                });
            }
            var cf = TraitConformanceFlags.None;
            if (conf.IsExtension) cf |= TraitConformanceFlags.IsExtension;
            if (conf.IsCompilerSynthesized) cf |= TraitConformanceFlags.IsCompilerSynthesized;
            if (conf.DerivedTraitTemplate is not null) cf |= TraitConformanceFlags.HasDerivedTemplate;
            if (conf.InheritedFromTypeHandle is not null) cf |= TraitConformanceFlags.IsInherited;

            b.TraitConformances.Add(new TraitConformanceRow
            {
                SerialId = (uint)conf.SerialId,
                TargetTypeBlob = EncodeType(ctx, conf.TargetType, isMethod: false),
                TraitTypeBlob = EncodeType(ctx, conf.TraitType, isMethod: false),
                TraitToken = GetOrCreateTypeToken(ctx, conf.TraitHandle),
                OwnerToken = ResolveOwnerToken(ctx, conf.OwnerHandle),
                Accessibility = MapAccessibility(conf.Accessibility),
                Flags = cf,
                DerivedOrInherited = conf.InheritedFromTypeHandle is { } ih ? GetOrCreateTypeToken(ctx, ih).Raw : 0,
                FirstMemberMap = firstMap
            });
        }
        b.TraitConformances.SetSentinel(new TraitConformanceRow { FirstMemberMap = (uint)b.ConformanceMemberMaps.Count });

        // 9. Module-level [module: Attribute(...)] entries
        if (opts.Attributes != EishoAttributeScope.None)
        {
            var modTok = MetaToken.Make(TableId.ModuleDef, 0);
            foreach (var (app, _) in res.ModuleAttributes)
            {
                string attrName = ResolutionContext.GetSymbolName(app.Name).Last.Text;
                uint attrNameStr = b.Strings.Add(attrName);
                var attrTok = FindAttrTokenByName(res, ctx, attrName);
                if (attrTok.IsNull)
                {
                    attrTok = b.MemberRefs.Add(new MemberRefRow
                    {
                        Parent = MetaToken.Null,
                        NameStr = attrNameStr,
                        TargetKind = (ushort)TableId.AttrDef
                    });
                }

                uint valBlob = EncodeAttributeApplication(ctx, app);
                b.CustomAttributes.Add(new CustomAttributeRow
                {
                    Target = modTok,
                    AttrToken = attrTok,
                    ValueBlob = valBlob
                });
            }
        }

        // 10. Optional NamespaceIndex accelerator
        if (opts.IncludeNamespaceIndex)
        {
            foreach (var t in topTypes)
                b.NamespaceIndices.Add(new NamespaceIndexRow { NamespaceRow = GetNsRow(t.ContainingNamespace), NameStr = b.Strings.Add(t.Name.Text), Symbol = ctx.SymbolTokens[ResolutionContext.GetHandle(t)] });
            foreach (var f in freeFuncs)
                b.NamespaceIndices.Add(new NamespaceIndexRow { NamespaceRow = GetNsRow(f.ContainingNamespace), NameStr = b.Strings.Add(f.Name.Text), Symbol = ctx.SymbolTokens[ResolutionContext.GetHandle(f)] });
            foreach (var g in res.GlobalVariableSymbols)
                b.NamespaceIndices.Add(new NamespaceIndexRow { NamespaceRow = GetNsRow(g.ContainingNamespace), NameStr = b.Strings.Add(g.Name.Text), Symbol = ctx.SymbolTokens[ResolutionContext.GetHandle(g)] });
            foreach (var c in res.ConstantSymbols)
            {
                if (c.Parent == default)
                    b.NamespaceIndices.Add(new NamespaceIndexRow { NamespaceRow = GetNsRow(c.ContainingNamespace), NameStr = b.Strings.Add(c.Name.Text), Symbol = ctx.SymbolTokens[ResolutionContext.GetHandle(c)] });
            }
        }

        // 11. Emit ModuleDef row (single row)
        var modFlags = ModuleDefFlags.None;
        if (res.Options.AllowManaged) modFlags |= ModuleDefFlags.AllowManaged;
        if (res.EntryPoint is not null) modFlags |= ModuleDefFlags.HasEntryPoint | ModuleDefFlags.IsExecutable;
        if (res.ModuleAttributes.Count > 0 && opts.Attributes != EishoAttributeScope.None) modFlags |= ModuleDefFlags.HasCustomAttrs;

        MetaToken entryTok = res.EntryPoint is { } ep && ctx.SymbolTokens.TryGetValue(ep, out var et) ? et : MetaToken.Null;
        b.ModuleDefs.Add(new ModuleDefRow
        {
            NameStr = b.Strings.Add(res.ModuleName),
            ProjectNameStr = b.Strings.Add(res.ModuleName),
            Flags = modFlags,
            EntryPointFunc = entryTok,
            FingerprintGuid = 0,
            TargetTripleStr = 0,
            AbiVersion = EishoFormat.MajorVersion,
            TopLevelTypeEnd = (uint)topTypes.Count,
            NestedTypeEnd = (uint)(topTypes.Count + nestedMemberTypes.Count),
            FreeFuncEnd = (uint)freeFuncs.Count,
            MemberFuncEnd = (uint)(freeFuncs.Count + memberMethods.Count),
            ExtensionFuncEnd = (uint)(freeFuncs.Count + memberMethods.Count + extMethods.Count),
            ConcreteIlEnd = 0
        });
    }

    // Also finalize sentinel rows for TypeDef before leaving
    private static void EmitFieldDef(LoweringContext ctx, FieldSymbol f, uint firstGp)
    {
        var b = ctx.Builder;
        var vFlags = MapVarFlags(f.Flags, f.DirectAccessibility);
        vFlags = FlagHelpers.WithExtAccessibility(vFlags, MapAccessibility(f.ExtensionAccessibility));
        if (f.IsVariadicPack) vFlags |= VarFlags.IsVariadicPack;
        if (f.GenericParameters.Count > 0) vFlags |= VarFlags.IsGenericDef;
        if (f.Attributes.Count > 0) vFlags |= VarFlags.HasCustomAttrs;

        b.FieldDefs.Add(new FieldDefRow
        {
            NameStr = b.Strings.Add(f.Name.Text),
            Flags = vFlags,
            TypeBlob = EncodeType(ctx, f.Type, isMethod: false),
            FirstGenericParam = firstGp,
            ByteOffset = EishoFormat.NoneIndex
        });
    }

    private static uint EncodeAttributeApplication(LoweringContext ctx, AttributeApplication app)
    {
        var b = ctx.Builder;
        var posArgs = new List<AttrTypedValue>(app.Arguments.Count);
        foreach (var arg in app.Arguments)
        {
            if (arg is LiteralExpression lit)
            {
                posArgs.Add(lit.Literal.Kind switch
                {
                    TokenKind.String => AttrTypedValue.FromStr(b.UserStrings.Add(lit.Literal.Value.Trim('"'))),
                    TokenKind.Integer when int.TryParse(lit.ValueWithoutSuffix, out int iv) => AttrTypedValue.FromI32(iv),
                    TokenKind.Float when double.TryParse(lit.ValueWithoutSuffix, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dv) => AttrTypedValue.FromF64(dv),
                    _ when lit.Literal.Value == "true" => AttrTypedValue.FromBool(true),
                    _ when lit.Literal.Value == "false" => AttrTypedValue.FromBool(false),
                    _ => AttrTypedValue.FromStr(b.UserStrings.Add(lit.Literal.Value))
                });
            }
            else
            {
                posArgs.Add(AttrTypedValue.Unit);
            }
        }
        return b.Blobs.Add(CustomAttributeCodec.Encode(new CustomAttributeValue(CustomAttributeCodec.CurrentVersion, posArgs, [])));
    }

    private static MetaToken FindAttrTokenByName(ResolutionContext res, LoweringContext ctx, string name)
    {
        foreach (var a in res.AttributeSymbols)
        {
            if (string.Equals(a.Name.Text, name, StringComparison.Ordinal) &&
                ctx.SymbolTokens.TryGetValue(ResolutionContext.GetHandle(a), out var tok))
                return tok;
        }
        return MetaToken.Null;
    }

    private static uint EncodeType(LoweringContext ctx, TypeRef type, bool isMethod)
    {
        var enc = new TypeSignatureEncoder();
        WriteType(ctx, enc, type, isMethod);
        return ctx.Builder.Blobs.Add(enc.ToBytes());
    }

    private static void WriteType(LoweringContext ctx, TypeSignatureEncoder enc, TypeRef type, bool isMethod)
    {
        if (type.Kind == TypeRefKind.Never)
        {
            enc.Primitive(TypeSigTag.Never);
            return;
        }

        if (type.SpecialType is not null)
        {
            switch (type.SpecialType)
            {
                case PointerSemanticType ptr:
                    enc.Pointer(ptr.IsMutable, e => WriteType(ctx, e, ptr.ElementType, isMethod));
                    return;
                case ReferenceSemanticType rf:
                    enc.Reference(rf.IsMutable, MapLifetimeKind(rf.Lifetime.Kind), (uint)rf.Lifetime.ElidedSlot, e => WriteType(ctx, e, rf.ElementType, isMethod));
                    return;
                case ManagedReferenceSemanticType mr:
                    enc.ManagedReference(mr.IsMutable, e => WriteType(ctx, e, mr.ElementType, isMethod));
                    return;
                case SliceSemanticType sl:
                    enc.Slice(e => WriteType(ctx, e, sl.ElementType, isMethod));
                    return;
                case ArraySemanticType arr:
                    enc.Array((uint)arr.Dimension, e => WriteType(ctx, e, arr.ElementType, isMethod));
                    return;
                case OptionalSemanticType opt:
                    enc.Optional(e => WriteType(ctx, e, opt.ElementType, isMethod));
                    return;
                case TupleSemanticType tup:
                    if (tup.Elements.Count == 0) { enc.Primitive(TypeSigTag.Unit); return; }
                    enc.Tuple(tup.Elements.Select<TupleElement, Action<TypeSignatureEncoder>>(el => e => WriteType(ctx, e, el.Type, isMethod)).ToList());
                    return;
                case UnionSemanticType u:
                    enc.Union(u.Variants.Select<TypeRef, Action<TypeSignatureEncoder>>(v => e => WriteType(ctx, e, v, isMethod)).ToList());
                    return;
                case UntaggedSemanticType ut:
                    enc.Untagged(e => WriteType(ctx, e, ut.InnerType, isMethod));
                    return;
                case DynSemanticType dyn:
                    var traits = new List<Action<TypeSignatureEncoder>> { e => WriteType(ctx, e, dyn.TargetType, isMethod) };
                    foreach (var ct in dyn.ComposedTypes)
                        traits.Add(e => WriteType(ctx, e, ct, isMethod));
                    enc.Dyn(dyn.IsExplicitDyn, traits);
                    return;
                case FunctionSemanticType fn:
                    enc.Function(
                        EishoCallingConv.Default,
                        fn.ParameterTypes.Select<TypeRef, Action<TypeSignatureEncoder>>(p => e => WriteType(ctx, e, p, isMethod)).ToList(),
                        r => WriteType(ctx, r, fn.ReturnType, isMethod));
                    return;
                case GenericSemanticType gen:
                    enc.Generic(
                        GetOrCreateTypeToken(ctx, gen.TargetHandle),
                        gen.TypeArguments.Select<TypeRef, Action<TypeSignatureEncoder>>(a => e => WriteType(ctx, e, a, isMethod)).ToList());
                    return;
                case AliasSemanticType al:
                    enc.Reference(al.IsMutable, MapLifetimeKind(al.Lifetime.Kind), (uint)al.Lifetime.ElidedSlot, e => WriteType(ctx, e, al.TargetType, isMethod));
                    return;
                case LifetimeSemanticType lt:
                    enc.LifetimeVar(MapLifetimeKind(lt.Lifetime.Kind), (uint)lt.Lifetime.ElidedSlot);
                    return;
                case SelfSemanticType:
                    enc.Self();
                    return;
                case DerivedSelfSemanticType:
                    enc.DerivedSelf(1);
                    return;
                case ProjectionSemanticType proj:
                    enc.Projection(
                        e => WriteType(ctx, e, proj.ReceiverType, isMethod),
                        e => e.Nominal(GetOrCreateTypeToken(ctx, proj.TraitHandle)),
                        ResolveOwnerToken(ctx, proj.AssociatedTypeHandle));
                    return;
                case CompileTimeLiteralType lit:
                    enc.Literal((byte)lit.LiteralKind, System.Text.Encoding.UTF8.GetBytes(lit.RawText));
                    return;
                case PackIndexSemanticType pi:
                    enc.PackIndex(e => WriteType(ctx, e, pi.PackType, isMethod), (uint)(pi.ConstantIndex ?? 0));
                    return;
            }
        }

        if (type.Handle is { } h)
        {
            if (h.Kind == SymbolKind.GenericParameter)
            {
                uint idx = ctx.GenericParamIndices.TryGetValue(h, out uint gi) ? gi : 0u;
                if (isMethod) enc.MethodVar(idx);
                else enc.TypeVar(idx);
                return;
            }

            enc.Nominal(GetOrCreateTypeToken(ctx, h));
            return;
        }

        enc.Primitive(TypeSigTag.Unit);
    }

    private static MetaToken ResolveOwnerToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var tok))
            return tok;
        if (ctx.ExternalTypeRefs.TryGetValue(handle, out var tr))
            return tr;
        if (ctx.ExternalMemberRefs.TryGetValue(handle, out var mr))
            return mr;
        if (handle.ProjectId != 0 && handle.ProjectId != ctx.Resolution.ProjectId)
            return GetOrCreateTypeToken(ctx, handle);
        return MetaToken.Null;
    }

    private static MetaToken GetOrCreateTypeToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var local))
            return local;
        if (ctx.ExternalTypeRefs.TryGetValue(handle, out var existing))
            return existing;

        var sym = ctx.Resolution.GetSymbol(handle);
        if (sym is null)
            return MetaToken.Null;

        MetaToken scopeTok = ctx.ModuleRefTokens.TryGetValue(sym.ProjectId, out var mr) ? mr : MetaToken.Null;
        string nsPath = sym switch
        {
            TypeSymbol ts => FormatNsPath(ts.ContainingNamespace),
            _ => string.Empty
        };

        var refTok = ctx.Builder.TypeRefs.Add(new TypeRefRow
        {
            ResolutionScope = scopeTok,
            NamespaceStr = ctx.Builder.Strings.Add(nsPath),
            NameStr = ctx.Builder.Strings.Add(sym.Name.Text),
            GenericArity = (ushort)sym.Name.Arity
        });
        ctx.ExternalTypeRefs[handle] = refTok;
        return refTok;
    }

    private static string FormatNsPath(NamespaceTrieNode? node)
    {
        if (node is null || node.Parent is null)
            return string.Empty;
        var parts = new List<string>();
        var cur = node;
        while (cur is not null && cur.Parent is not null)
        {
            parts.Add(cur.Name.Text);
            cur = cur.Parent;
        }
        parts.Reverse();
        return string.Join('.', parts);
    }

    private static List<NamespaceTrieNode> CollectNamespacesTopological(ResolutionContext res)
    {
        var list = new List<NamespaceTrieNode>();
        var queue = new Queue<NamespaceTrieNode>();
        queue.Enqueue(res.GlobalNamespace);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            list.Add(node);
            foreach (var child in node.Next.Values.OrderBy(c => c.Name.Text, StringComparer.Ordinal))
                queue.Enqueue(child);
        }
        return list;
    }

    private static Dictionary<SymbolHandle, List<T>> GroupByParent<T>(IEnumerable<T> items, Func<T, SymbolHandle?> parentSelector)
        where T : Symbol
    {
        var map = new Dictionary<SymbolHandle, List<T>>();
        foreach (var item in items)
        {
            if (parentSelector(item) is { } ph)
                GetOrCreate(map, ph).Add(item);
        }
        return map;
    }

    private static List<T> GetOrCreate<T>(Dictionary<SymbolHandle, List<T>> map, SymbolHandle key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        return list;
    }

    private static EishoAccessibility MapAccessibility(MahoAccessibility acc) => acc switch
    {
        MahoAccessibility.Protected => EishoAccessibility.Protected,
        MahoAccessibility.Internal => EishoAccessibility.Internal,
        MahoAccessibility.Public => EishoAccessibility.Public,
        _ => EishoAccessibility.Private
    };

    private static EishoTypeKind MapTypeKind(MahoTypeKind kind) => kind switch
    {
        MahoTypeKind.Class => EishoTypeKind.Class,
        MahoTypeKind.Trait => EishoTypeKind.Trait,
        MahoTypeKind.Attribute => EishoTypeKind.Attribute,
        MahoTypeKind.Union => EishoTypeKind.Union,
        MahoTypeKind.Enum => EishoTypeKind.Enum,
        _ => EishoTypeKind.Struct
    };

    private static EishoCodec.TypeFlags MapTypeFlags(MahoTypeFlags raw, MahoAccessibility acc)
    {
        uint f = (uint)MapAccessibility(acc);
        if (raw.HasFlag(MahoTypeFlags.Static)) f |= (uint)EishoCodec.TypeFlags.Static;
        if (raw.HasFlag(MahoTypeFlags.Sealed)) f |= (uint)EishoCodec.TypeFlags.Sealed;
        if (raw.HasFlag(MahoTypeFlags.Readonly)) f |= (uint)EishoCodec.TypeFlags.Readonly;
        if (raw.HasFlag(MahoTypeFlags.Unsafe)) f |= (uint)EishoCodec.TypeFlags.Unsafe;
        if (raw.HasFlag(MahoTypeFlags.Intrinsic)) f |= (uint)EishoCodec.TypeFlags.Intrinsic;
        if (raw.HasFlag(MahoTypeFlags.Partial)) f |= (uint)EishoCodec.TypeFlags.Partial;
        if (raw.HasFlag(MahoTypeFlags.Closed)) f |= (uint)EishoCodec.TypeFlags.Closed;
        if (raw.HasFlag(MahoTypeFlags.NonInherit)) f |= (uint)EishoCodec.TypeFlags.NonInherit;
        if (raw.HasFlag(MahoTypeFlags.Const)) f |= (uint)EishoCodec.TypeFlags.Const;
        if (raw.HasFlag(MahoTypeFlags.ConstOnly)) f |= (uint)EishoCodec.TypeFlags.ConstOnly;
        if (raw.HasFlag(MahoTypeFlags.Managed)) f |= (uint)EishoCodec.TypeFlags.Managed;
        return (EishoCodec.TypeFlags)f;
    }

    private static EishoCodec.FuncFlags MapFuncFlags(FunctionFlags raw, MahoAccessibility acc)
    {
        uint f = (uint)MapAccessibility(acc);
        if (raw.HasFlag(FunctionFlags.Static)) f |= (uint)EishoCodec.FuncFlags.Static;
        if (raw.HasFlag(FunctionFlags.Virtual)) f |= (uint)EishoCodec.FuncFlags.Virtual;
        if (raw.HasFlag(FunctionFlags.Override)) f |= (uint)EishoCodec.FuncFlags.Override;
        if (raw.HasFlag(FunctionFlags.Readonly)) f |= (uint)EishoCodec.FuncFlags.Readonly;
        if (raw.HasFlag(FunctionFlags.Unsafe)) f |= (uint)EishoCodec.FuncFlags.Unsafe;
        if (raw.HasFlag(FunctionFlags.UnsafeOnly)) f |= (uint)EishoCodec.FuncFlags.UnsafeOnly;
        if (raw.HasFlag(FunctionFlags.Const)) f |= (uint)EishoCodec.FuncFlags.Const;
        if (raw.HasFlag(FunctionFlags.ConstOnly)) f |= (uint)EishoCodec.FuncFlags.ConstOnly;
        if (raw.HasFlag(FunctionFlags.Extern)) f |= (uint)EishoCodec.FuncFlags.Extern;
        if (raw.HasFlag(FunctionFlags.Exported)) f |= (uint)EishoCodec.FuncFlags.Exported;
        if (raw.HasFlag(FunctionFlags.TraitScoped)) f |= (uint)EishoCodec.FuncFlags.TraitScoped;
        if (raw.HasFlag(FunctionFlags.Intrinsic)) f |= (uint)EishoCodec.FuncFlags.Intrinsic;
        if (raw.HasFlag(FunctionFlags.Partial)) f |= (uint)EishoCodec.FuncFlags.Partial;
        if (raw.HasFlag(FunctionFlags.Untagged)) f |= (uint)EishoCodec.FuncFlags.Untagged;
        if (raw.HasFlag(FunctionFlags.Literal)) f |= (uint)EishoCodec.FuncFlags.Literal;
        return (EishoCodec.FuncFlags)f;
    }

    private static EishoCodec.VarFlags MapVarFlags(VariableFlags raw, MahoAccessibility acc)
    {
        uint f = (uint)MapAccessibility(acc);
        if (raw.HasFlag(VariableFlags.Static)) f |= (uint)EishoCodec.VarFlags.Static;
        if (raw.HasFlag(VariableFlags.Readonly)) f |= (uint)EishoCodec.VarFlags.Readonly;
        if (raw.HasFlag(VariableFlags.Const)) f |= (uint)EishoCodec.VarFlags.Const;
        if (raw.HasFlag(VariableFlags.Mut)) f |= (uint)EishoCodec.VarFlags.Mut;
        if (raw.HasFlag(VariableFlags.Untagged)) f |= (uint)EishoCodec.VarFlags.Untagged;
        return (EishoCodec.VarFlags)f;
    }

    private static EishoSpecialFunc MapSpecialFunc(MahoSpecialFunc kind) => kind switch
    {
        MahoSpecialFunc.Literal => EishoSpecialFunc.Literal,
        _ => EishoSpecialFunc.None
    };

    private static EishoCallingConv MapCallingConv(MahoCallingConv cc) => cc switch
    {
        MahoCallingConv.C => EishoCallingConv.C,
        MahoCallingConv.StdCall => EishoCallingConv.StdCall,
        MahoCallingConv.FastCall => EishoCallingConv.FastCall,
        MahoCallingConv.SysV64 => EishoCallingConv.SysV64,
        MahoCallingConv.Win64 => EishoCallingConv.Win64,
        MahoCallingConv.VectorCall => EishoCallingConv.VectorCall,
        _ => EishoCallingConv.Default
    };

    private static EishoGenericKind MapGenericKind(MahoGenericKind kind) => kind switch
    {
        MahoGenericKind.Integer => EishoGenericKind.Integer,
        MahoGenericKind.Float => EishoGenericKind.Float,
        MahoGenericKind.Str => EishoGenericKind.Str,
        MahoGenericKind.Char => EishoGenericKind.Char,
        MahoGenericKind.Constant => EishoGenericKind.Constant,
        MahoGenericKind.Lifetime => EishoGenericKind.Lifetime,
        MahoGenericKind.Any => EishoGenericKind.Any,
        _ => EishoGenericKind.Type
    };

    private static EishoLifetimeKind MapLifetimeKind(MahoLifetimeKind kind) => kind switch
    {
        MahoLifetimeKind.Static => EishoLifetimeKind.Static,
        MahoLifetimeKind.Param => EishoLifetimeKind.Param,
        MahoLifetimeKind.Elided => EishoLifetimeKind.Elided,
        MahoLifetimeKind.Inferred => EishoLifetimeKind.Inferred,
        _ => EishoLifetimeKind.None
    };

    private static EishoReceiverKind MapReceiverKind(MahoReceiverKind kind) => kind switch
    {
        MahoReceiverKind.Value => EishoReceiverKind.Value,
        MahoReceiverKind.Alias => EishoReceiverKind.Alias,
        MahoReceiverKind.MutAlias => EishoReceiverKind.MutAlias,
        MahoReceiverKind.UnsafeAlias => EishoReceiverKind.UnsafeAlias,
        MahoReceiverKind.MutUnsafeAlias => EishoReceiverKind.MutUnsafeAlias,
        MahoReceiverKind.Reference => EishoReceiverKind.Reference,
        MahoReceiverKind.MutReference => EishoReceiverKind.MutReference,
        MahoReceiverKind.Pointer => EishoReceiverKind.Pointer,
        MahoReceiverKind.MutPointer => EishoReceiverKind.MutPointer,
        MahoReceiverKind.ManagedReference => EishoReceiverKind.ManagedReference,
        MahoReceiverKind.MutManagedReference => EishoReceiverKind.MutManagedReference,
        _ => EishoReceiverKind.None
    };

    private static EishoConstKind MapConstKind(MahoConstKind kind) => kind switch
    {
        MahoConstKind.Unit => EishoConstKind.Unit,
        MahoConstKind.Bool => EishoConstKind.Bool,
        MahoConstKind.Int => EishoConstKind.Int,
        MahoConstKind.Float => EishoConstKind.Float,
        MahoConstKind.Char => EishoConstKind.Char,
        MahoConstKind.Str => EishoConstKind.Str,
        MahoConstKind.Aggregate => EishoConstKind.Aggregate,
        _ => EishoConstKind.None
    };
}
