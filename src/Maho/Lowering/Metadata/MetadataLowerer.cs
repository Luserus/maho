using System;
using System.Collections.Generic;
using System.Linq;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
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

        var allAttrs = res.AttributeSymbols.Cast<Symbol>().Concat(res.NestedAttributeSymbols).ToList();
        for (int i = 0; i < allAttrs.Count; i++)
            ctx.SymbolTokens[ResolutionContext.GetHandle(allAttrs[i])] = MetaToken.Make(TableId.AttrDef, (uint)i);

        // Precompute trait/virtual dispatch info from conformances before emitting FuncDefs.
        var slotCounterByTrait = new Dictionary<MetaToken, ushort>();
        var slotCounterByOwner = new Dictionary<MetaToken, ushort>();
        foreach (var conf in res.Conformances)
        {
            var traitTok = GetOrCreateTypeToken(ctx, conf.TraitHandle);
            foreach (var (tm, cm) in conf.MethodMap)
            {
                if (!slotCounterByTrait.TryGetValue(traitTok, out ushort slot))
                    slot = 0;
                // Deterministic slot assignment per (trait, traitMember)
                if (!ctx.MemberDispatchMap.TryGetValue(tm, out var existingTm))
                {
                    ctx.MemberDispatchMap[tm] = (traitTok, slot);
                    slotCounterByTrait[traitTok] = (ushort)(slot + 1);
                    existingTm = (traitTok, slot);
                }
                ctx.MemberDispatchMap[cm] = existingTm;
            }
        }
        foreach (var m in memberMethods)
        {
            if (m.Flags.HasFlag(FunctionFlags.Virtual) && !m.Flags.HasFlag(FunctionFlags.Override))
            {
                var mh = ResolutionContext.GetHandle(m);
                if (!ctx.MemberDispatchMap.ContainsKey(mh) && m.Parent is { } ph)
                {
                    var ownerTok = ResolveOwnerToken(ctx, ph);
                    ushort s = slotCounterByOwner.TryGetValue(ownerTok, out ushort cur) ? cur : (ushort)0;
                    ctx.MemberDispatchMap[mh] = (ownerTok, s);
                    slotCounterByOwner[ownerTok] = (ushort)(s + 1);
                }
            }
        }

        // Group children by owner for strictly monotonic sentinel ranges.
        var orderedExtensions = res.ExtensionSymbols.OrderBy(e => e.ID.Value).ToList();
        for (int i = 0; i < orderedExtensions.Count; i++)
        {
            ctx.SymbolTokens[ResolutionContext.GetHandle(orderedExtensions[i])] = MetaToken.Make(TableId.ExtensionDef, (uint)i);
            var extGps = orderedExtensions[i].GenericParameters;
            for (int j = 0; j < extGps.Count; j++)
                ctx.GenericParamIndices[extGps[j]] = (uint)j;
        }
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
                if (gp.Variance == GenericParameterVariance.Covariant) eFlags |= GenericParamExtraFlags.Covariant;
                if (gp.Variance == GenericParameterVariance.Contravariant) eFlags |= GenericParamExtraFlags.Contravariant;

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
                int nextEnumDisc = 0;
                foreach (var v in vs)
                {
                    if (v is EnumVariantSymbol ev)
                    {
                        if (ev.ExplicitValue is LiteralExpression lit &&
                            int.TryParse(lit.ValueWithoutSuffix.Replace("_", ""), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int explicitDisc))
                        {
                            ev.DiscriminantValue = explicitDisc;
                            nextEnumDisc = explicitDisc + 1;
                        }
                        else if (ev.ExplicitValue is UnaryExpression { OperatorToken.Kind: TokenKind.Minus, Operand: LiteralExpression negLit } &&
                            int.TryParse(negLit.ValueWithoutSuffix.Replace("_", ""), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int negDisc))
                        {
                            ev.DiscriminantValue = -negDisc;
                            nextEnumDisc = -negDisc + 1;
                        }
                        else
                        {
                            ev.DiscriminantValue = nextEnumDisc++;
                        }

                        uint payload = 0;
                        ushort memberCount = 0;
                        if (ev.VariantKind == MahoVariantKind.Tuple)
                        {
                            payload = (uint)tupleVariantParamsPending.Count; // shifted after FuncDef ParamDefs below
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
            if (gpHandles.Count > 0) eishoFlags |= EishoCodec.TypeFlags.IsGenericDef;
            if (hasGenericFields) eishoFlags |= EishoCodec.TypeFlags.HasGenericFields;
            if (t.IsMacroGenerated) eishoFlags |= EishoCodec.TypeFlags.IsMacroGenerated;
            if (propsByOwner.ContainsKey(th)) eishoFlags |= EishoCodec.TypeFlags.HasProperties;

            List<TypeRef> baseTypes = t switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            if (baseTypes.Count > 0) eishoFlags |= EishoCodec.TypeFlags.HasBaseClause;

            List<SymbolHandle> linBases = t switch
            {
                TypeSymbol ts => ts.LinearizedBases,
                NestedTypeSymbol nts => nts.LinearizedBases,
                _ => []
            };
            if (opts.IncludeLinearizedBases && linBases.Count > 0) eishoFlags |= EishoCodec.TypeFlags.HasLinearizedBases;

            List<SymbolHandle> attrs = t switch
            {
                TypeSymbol ts => ts.Attributes,
                NestedTypeSymbol nts => nts.Attributes,
                _ => []
            };
            if (attrs.Count > 0) eishoFlags |= EishoCodec.TypeFlags.HasCustomAttrs;

            bool isManaged = eishoFlags.HasFlag(EishoCodec.TypeFlags.Managed) || tKind == MahoTypeKind.Class;
            if (!isManaged)
                eishoFlags |= EishoCodec.TypeFlags.HasImplicitAddrOf;

            string? typeIntrSig = res.DiscoveredIntrinsics.TryGetKind(th, out var intrKind)
                ? KnownIntrinsics.GetIntrinsicTypeName(intrKind)
                : null;
            if (typeIntrSig is not null)
            {
                uint opId = EilIntrinsicOps.ResolveId(typeIntrSig);
                ctx.IntrinsicTypesByOp[typeIntrSig] = typeTok;
                if (opId == EilIntrinsicOps.TypeTuple) ctx.TupleTypeDefToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeNever) ctx.NeverTypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeBool) ctx.BoolTypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeI32) ctx.I32TypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeI64) ctx.I64TypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeU64) ctx.U64TypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeF64) ctx.F64TypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeStr) ctx.StrTypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeChar) ctx.CharTypeToken = typeTok;
                else if (opId == EilIntrinsicOps.TypeUSize) ctx.USizeTypeToken = typeTok;

                if (opts.IncludeIntrinsics)
                {
                    b.IntrinsicBindings.Add(new IntrinsicBindingRow
                    {
                        Target = typeTok,
                        SignatureStr = b.Strings.Add(typeIntrSig),
                        ConstSignatureStr = 0,
                        LiteralSuffixStr = 0,
                        OpOrSysId = opId
                    });
                }
            }

            MetaToken ownerTok = t switch
            {
                TypeSymbol ts => MetaToken.Make(TableId.Namespace, GetNsRow(ts.ContainingNamespace)),
                NestedTypeSymbol nts when nts.Parent is { } ph => ResolveOwnerToken(ctx, ph),
                _ => MetaToken.Make(TableId.Namespace, 0)
            };

            b.TypeDefs.Add(new TypeDefRow
            {
                NameStr = b.Strings.Add(FormatMetadataTypeName(t.Name.Text)),
                Owner = ownerTok,
                PackedFlags = TypeDefRow.Pack(eishoFlags, MapTypeKind(tKind), 0),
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
        // Synthesize plain state-machine structs for concrete and open-generic generator callables (no new EIL opcodes).
        var genClassifier = new Maho.Resolution.Ownership.OwnershipTypeClassifier(res);
        var boolRef = res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Bool, out var boolH) ? TypeRef.Resolved(boolH) : TypeRef.Unresolved;
        var pendingGenFields = new List<(string Name, TypeRef Type, bool IsState, IReadOnlyList<SymbolHandle>? GenericParams)>();
        var pendingGenSpecs = new List<(Symbol Callable, MetaToken FuncTok, MetaToken SmTypeTok, uint StateFieldIdx, List<(uint Slot, uint FieldIdx, TypeRef Type, bool IsParam, uint InitFlagFieldIdx)> Hoisted, TypeRef ItemType, MetaToken NextFuncTok, SymbolHandle IterTraitHandle, SymbolHandle IterNextMethodHandle, TypeRef IterTraitType, IReadOnlyList<SymbolHandle> GenericParams, bool NeedsDrop)>();
        var pendingGenNextMethods = new List<(MetaToken SmTypeTok, int SpecIndex)>();
        var pendingGenConformances = new List<(MetaToken SmTypeTok, MetaToken NextFuncTok, SymbolHandle IterTraitHandle, SymbolHandle IterNextMethodHandle, TypeRef IterTraitType, IReadOnlyList<SymbolHandle> GenericParams, EishoCodec.Accessibility Accessibility)>();
        var pendingGenDropConformances = new List<(MetaToken SmTypeTok, MetaToken DropFuncTok, IReadOnlyList<SymbolHandle> GenericParams, EishoCodec.Accessibility Accessibility)>();
        foreach (var fn in allFuncs)
        {
            var syntax = fn switch
            {
                FunctionSymbol fs => fs.Syntax,
                MethodSymbol ms => ms.Syntax,
                _ => null
            };
            if (syntax is null || !IL.GeneratorLowerer.ContainsYield(syntax.Body))
                continue;
            var retType = fn switch
            {
                FunctionSymbol fs => fs.ReturnType,
                MethodSymbol ms => ms.ReturnType,
                _ => TypeRef.Unresolved
            };
            if (!IL.GeneratorLowerer.TryExtractYieldItemType(res, retType, out var itemType, out var iterTraitH, out var iterNextH, out var iterTraitType))
                continue;

            var fh = ResolutionContext.GetHandle(fn);
            var fnTok = ctx.SymbolTokens[fh];
            var i32Ref = res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Int32, out var i32H) ? TypeRef.Resolved(i32H) : TypeRef.Unresolved;

            var combinedGps = new List<SymbolHandle>();
            if (fn is MethodSymbol gms && gms.Parent is { } gParent && res.GetTypeSymbol(gParent) is { GenericParameters.Count: > 0 } parentTs)
                combinedGps.AddRange(parentTs.GenericParameters);
            var ownGps = fn switch
            {
                FunctionSymbol fs => fs.GenericParameters,
                MethodSymbol ms => ms.GenericParameters,
                _ => []
            };
            if (ownGps.Count > 0)
                combinedGps.AddRange(ownGps);

            uint smGpStart = (uint)b.GenericParamDefs.Count;
            if (combinedGps.Count > 0)
            {
                var savedGp = new Dictionary<SymbolHandle, (bool HadIdx, uint OldIdx, bool HadTok, MetaToken OldTok)>();
                foreach (var gh in combinedGps)
                {
                    savedGp[gh] = (
                        ctx.GenericParamIndices.TryGetValue(gh, out uint oldIdx),
                        oldIdx,
                        ctx.SymbolTokens.TryGetValue(gh, out var oldTok),
                        oldTok);
                }
                try
                {
                    smGpStart = EmitGenericParams(combinedGps, isMethod: false);
                }
                finally
                {
                    foreach (var (gh, (hadIdx, oldIdx, hadTok, oldTok)) in savedGp)
                    {
                        if (hadIdx) ctx.GenericParamIndices[gh] = oldIdx;
                        else ctx.GenericParamIndices.Remove(gh);
                        if (hadTok) ctx.SymbolTokens[gh] = oldTok;
                        else ctx.SymbolTokens.Remove(gh);
                    }
                }
            }

            uint firstField = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
            var smFlags = combinedGps.Count > 0 ? EishoCodec.TypeFlags.IsGenericDef : EishoCodec.TypeFlags.None;
            var smTypeTok = b.TypeDefs.Add(new TypeDefRow
            {
                NameStr = b.Strings.Add($"{fn.Name.Text}$StateMachine"),
                Owner = MetaToken.Make(TableId.Namespace, 0),
                PackedFlags = TypeDefRow.Pack(smFlags, EishoCodec.TypeKind.Struct),
                FirstGenericParam = smGpStart,
                FirstField = firstField,
                FirstMethod = methodCursor,
                FirstVariant = (uint)b.VariantDefs.Count
            });

            uint stateFieldIdx = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
            pendingGenFields.Add(("__state", i32Ref, true, combinedGps.Count > 0 ? combinedGps : null));

            var hoisted = new List<(uint Slot, uint FieldIdx, TypeRef Type, bool IsParam, uint InitFlagFieldIdx)>();
            bool genNeedsDrop = false;
            var fnParams = fn switch { FunctionSymbol fs => fs.Parameters, MethodSymbol ms => ms.Parameters, _ => [] };
            var fnLocals = fn switch { FunctionSymbol fs => fs.LocalVariables, MethodSymbol ms => ms.LocalVariables, _ => [] };
            bool FieldMayNeedDrop(TypeRef fType) =>
                fType.IsResolved &&
                (genClassifier.RequiresDrop(fType) || (combinedGps.Count > 0 && fType.Handle is { Kind: SymbolKind.GenericParameter }));
            for (int pi = 0; pi < fnParams.Count; pi++)
            {
                if (res.GetParameterSymbol(fnParams[pi]) is { } ps)
                {
                    uint fIdx = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
                    pendingGenFields.Add(($"__p{pi}_{ps.Name.Text}", ps.Type, false, combinedGps.Count > 0 ? combinedGps : null));
                    uint initIdx = EishoFormat.NoneIndex;
                    if (FieldMayNeedDrop(ps.Type) && boolRef.IsResolved)
                    {
                        initIdx = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
                        pendingGenFields.Add(($"__init_p{pi}_{ps.Name.Text}", boolRef, false, null));
                        genNeedsDrop = true;
                    }
                    hoisted.Add(((uint)pi, fIdx, ps.Type, true, initIdx));
                }
            }
            for (int li = 0; li < fnLocals.Count; li++)
            {
                var ls = fnLocals[li];
                uint fIdx = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
                pendingGenFields.Add(($"__l{li}_{ls.Name.Text}", ls.Type, false, combinedGps.Count > 0 ? combinedGps : null));
                uint initIdx = EishoFormat.NoneIndex;
                if (FieldMayNeedDrop(ls.Type) && boolRef.IsResolved)
                {
                    initIdx = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
                    pendingGenFields.Add(($"__init_l{li}_{ls.Name.Text}", boolRef, false, null));
                    genNeedsDrop = true;
                }
                hoisted.Add(((uint)(fnParams.Count + li), fIdx, ls.Type, false, initIdx));
            }

            int specIdx = pendingGenSpecs.Count;
            pendingGenSpecs.Add((fn, fnTok, smTypeTok, stateFieldIdx, hoisted, itemType, MetaToken.Null, iterTraitH, iterNextH, iterTraitType, combinedGps, genNeedsDrop));
            pendingGenNextMethods.Add((smTypeTok, specIdx));
        }

        uint typeGpEnd = (uint)b.GenericParamDefs.Count;
        b.TypeDefs.SetSentinel(new TypeDefRow
        {
            FirstGenericParam = typeGpEnd,
            FirstField = (uint)(fieldDefsPending.Count + pendingGenFields.Count),
            FirstMethod = methodCursor,
            FirstVariant = (uint)b.VariantDefs.Count
        });

        // Populate cross-module intrinsic type tokens via TypeRef when not defined in this module.
        MetaToken EnsureIntrinsicType(MetaToken current, IntrinsicTypeKind kind)
        {
            if (!current.IsNull) return current;
            return res.DiscoveredIntrinsics.TryGet(kind, out var ih) ? GetOrCreateTypeToken(ctx, ih) : MetaToken.Null;
        }
        ctx.TupleTypeDefToken = EnsureIntrinsicType(ctx.TupleTypeDefToken, IntrinsicTypeKind.Tuple);
        ctx.NeverTypeToken = EnsureIntrinsicType(ctx.NeverTypeToken, IntrinsicTypeKind.Never);
        ctx.BoolTypeToken = EnsureIntrinsicType(ctx.BoolTypeToken, IntrinsicTypeKind.Bool);
        ctx.I32TypeToken = EnsureIntrinsicType(ctx.I32TypeToken, IntrinsicTypeKind.Int32);
        ctx.I64TypeToken = EnsureIntrinsicType(ctx.I64TypeToken, IntrinsicTypeKind.Int64);
        ctx.U64TypeToken = EnsureIntrinsicType(ctx.U64TypeToken, IntrinsicTypeKind.UInt64);
        ctx.F64TypeToken = EnsureIntrinsicType(ctx.F64TypeToken, IntrinsicTypeKind.Float64);
        ctx.StrTypeToken = EnsureIntrinsicType(ctx.StrTypeToken, IntrinsicTypeKind.Str);
        ctx.CharTypeToken = EnsureIntrinsicType(ctx.CharTypeToken, IntrinsicTypeKind.Char);
        ctx.USizeTypeToken = EnsureIntrinsicType(ctx.USizeTypeToken, IntrinsicTypeKind.NUInt);

        // Adjust struct-enum variant PayloadRef to follow type fields (and synthetic generator fields) contiguously.
        uint typeFieldCount = (uint)(fieldDefsPending.Count + pendingGenFields.Count);
        for (int i = 0; i < b.VariantDefs.Count; i++)
        {
            var vd = b.VariantDefs[i];
            if (vd.VariantKind == EishoVariantKind.EnumStruct)
            {
                vd.PayloadRef += typeFieldCount;
                b.VariantDefs[i] = vd;
            }
        }

        // Emit FieldDefs (type fields first, then synthetic generator state-machine fields, then struct enum variant fields)
        foreach (var (f, _) in fieldDefsPending)
            EmitFieldDef(ctx, f, EmitGenericParams(f.GenericParameters, isMethod: false));
        foreach (var (gName, gType, _, gParams) in pendingGenFields)
        {
            uint fTypeBlob = 0;
            if (gType.IsResolved)
            {
                if (gParams is { Count: > 0 })
                {
                    var savedGp = new Dictionary<SymbolHandle, (bool Had, uint Old)>();
                    for (int gi = 0; gi < gParams.Count; gi++)
                    {
                        var gh = gParams[gi];
                        savedGp[gh] = (ctx.GenericParamIndices.TryGetValue(gh, out uint old), old);
                        ctx.GenericParamIndices[gh] = (uint)gi;
                    }
                    try
                    {
                        fTypeBlob = EncodeType(ctx, gType, isMethod: false);
                    }
                    finally
                    {
                        foreach (var (gh, (had, old)) in savedGp)
                        {
                            if (had) ctx.GenericParamIndices[gh] = old;
                            else ctx.GenericParamIndices.Remove(gh);
                        }
                    }
                }
                else
                {
                    fTypeBlob = EncodeType(ctx, gType, isMethod: false);
                }
            }
            b.FieldDefs.Add(new FieldDefRow
            {
                NameStr = b.Strings.Add(gName),
                Flags = VarFlags.None,
                TypeBlob = fTypeBlob,
                FirstGenericParam = (uint)b.GenericParamDefs.Count
            });
        }
        foreach (var vf in variantFieldsPending)
            EmitFieldDef(ctx, vf, EmitGenericParams(vf.GenericParameters, isMethod: false));
        b.FieldDefs.SetSentinel(new FieldDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        // Emit FuncDefs (free -> member -> extension -> local), then property accessor FuncDefs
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
                    if (ps.IsRValueAlias) pFlags |= VarFlags.IsRValueAlias;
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

            if (gpHandles.Count > 0) eishoFlags |= EishoCodec.FuncFlags.IsGenericDef;
            if (fn.IsMacroGenerated) eishoFlags |= EishoCodec.FuncFlags.IsMacroGenerated;
            if (explicitTrait is not null) eishoFlags |= EishoCodec.FuncFlags.HasDispatchInfo;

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
                PackedFlags = FuncDefRow.Pack(eishoFlags, specialKind, callingConv, 0),
                SignatureBlob = EncodeType(ctx, sigType, isMethod: true),
                FirstGenericParam = firstGp,
                FirstParam = firstParam,
                BodyRow = EishoFormat.NoneIndex
            });
            ctx.LoweredFunctions.Add((funcTok, fn));

            if (intrSig is not null || intrConstSig is not null || litSuffix is not null)
            {
                if (string.Equals(intrSig, "NUInt.Add(NUInt, NUInt)", System.StringComparison.Ordinal))
                    ctx.USizeAddFuncToken = funcTok;
                else if (string.Equals(intrSig, "NUInt.Subtract(NUInt, NUInt)", System.StringComparison.Ordinal))
                    ctx.USizeSubFuncToken = funcTok;

                uint opId = EilIntrinsicOps.ResolveId(intrSig ?? intrConstSig);
                if (opId != EilIntrinsicOps.None)
                    ctx.IntrinsicFuncsByOpId.TryAdd(opId, funcTok);
                if (opts.IncludeIntrinsics)
                {
                    b.IntrinsicBindings.Add(new IntrinsicBindingRow
                    {
                        Target = funcTok,
                        SignatureStr = b.Strings.Add(intrSig),
                        ConstSignatureStr = b.Strings.Add(intrConstSig),
                        LiteralSuffixStr = b.Strings.Add(litSuffix),
                        OpOrSysId = opId
                    });
                }
            }

            if (specialKind == EishoSpecialFunc.ModuleInit && fn is FunctionSymbol modInitSym && modInitSym.Syntax is null)
            {
                ctx.ModuleInitFuncToken = funcTok;
                ctx.ModuleInitSymbol = modInitSym;
            }

            if (opts.Attributes != EishoAttributeScope.None)
            {
                EmitCallableCustomAttributes(res, ctx, funcTok, fn);
            }

            if (eishoFlags.HasFlag(EishoCodec.FuncFlags.Extern))
            {
                var (importLib, importSymbol) = TryExtractImportInfo(fn);
                b.ExternImports.Add(new ExternImportRow
                {
                    FuncToken = funcTok,
                    LibraryNameStr = importLib is not null ? b.Strings.Add(importLib) : 0,
                    ExportNameStr = importSymbol is not null ? b.Strings.Add(importSymbol) : 0,
                    CallingConvention = callingConv,
                    Flags = 0
                });
            }

            if (explicitTrait is not null || ctx.MemberDispatchMap.ContainsKey(fh))
            {
                var (traitTok, slot) = ctx.MemberDispatchMap.TryGetValue(fh, out var info)
                    ? info
                    : (MetaToken.Null, EishoFormat.NoneSlot);
                if (!eishoFlags.HasFlag(EishoCodec.FuncFlags.HasDispatchInfo))
                {
                    var fRow = b.FuncDefs[(int)funcTok.Row];
                    fRow.SetPacked(fRow.Flags | EishoCodec.FuncFlags.HasDispatchInfo, fRow.SpecialKind, fRow.CallingConvention, fRow.KindSpecific);
                    b.FuncDefs[(int)funcTok.Row] = fRow;
                }
                b.MemberDispatchInfos.Add(new MemberDispatchInfoRow
                {
                    MemberToken = funcTok,
                    ExplicitTraitToken = traitTok,
                    VTableSlot = slot
                });
            }
        }

        // Emit property getter/setter FuncDef rows so PropertyDef links to real callable tokens.
        foreach (var prop in res.PropertySymbols)
        {
            var propHandle = ResolutionContext.GetHandle(prop);
            var ownerTok = prop.Parent is { } ph
                ? ResolveOwnerToken(ctx, ph)
                : (prop.ContainingNamespace is { } propNs ? MetaToken.Make(TableId.Namespace, GetNsRow(propNs)) : MetaToken.Null);
            var getterTok = MetaToken.Null;
            var setterTok = MetaToken.Null;
            if (prop.Syntax?.Body?.Accessors is { Count: > 0 } accessors)
            {
                string[] ownerPath = BuildOwnerPath(res, prop.Parent);
                foreach (var acc in accessors)
                {
                    bool isSetter = acc.Kind == PropertyAccessorKind.Set;
                    var rawFlags = (isSetter ? prop.SetterFlags : prop.GetterFlags)
                        | (prop.Flags & (FunctionFlags.ReflectsReadonly | FunctionFlags.ReflectsEmit));
                    var eAcc = AccessibilityExtensions.FromFunctionFlags(rawFlags, isTopLevel: prop.Parent is null);
                    var eFlags = MapFuncFlags(rawFlags, eAcc);
                    if (acc.Body is not FunctionEmptyBody || prop.BackingField is not null)
                        eFlags |= EishoCodec.FuncFlags.HasBody;

                    uint firstParam = (uint)b.ParamDefs.Count;
                    bool isStaticAccessor = rawFlags.HasFlag(FunctionFlags.Static) || prop.Flags.HasFlag(FunctionFlags.Static);
                    if (!isStaticAccessor && prop.Parent is { } recvOwner)
                    {
                        var recvType = TypeRef.Reference(ResolvePropertyReceiverTarget(res, recvOwner), isSetter);
                        b.ParamDefs.Add(new ParamDefRow
                        {
                            NameStr = opts.IncludeParamNames ? b.Strings.Add("this") : 0,
                            Flags = FlagHelpers.WithSubKind(VarFlags.None, (byte)(isSetter ? EishoReceiverKind.MutReference : EishoReceiverKind.Reference)),
                            TypeBlob = EncodeType(ctx, recvType, isMethod: true)
                        });
                    }
                    if (isSetter)
                    {
                        b.ParamDefs.Add(new ParamDefRow
                        {
                            NameStr = opts.IncludeParamNames ? b.Strings.Add("value") : 0,
                            Flags = VarFlags.None,
                            TypeBlob = EncodeType(ctx, prop.Type, isMethod: true)
                        });
                    }

                    var accSigEnc = new TypeSignatureEncoder();
                    var accParamWriters = new List<Action<TypeSignatureEncoder>>();
                    if (!isStaticAccessor && prop.Parent is { } recvOwnerSig)
                    {
                        var recvTypeSig = TypeRef.Reference(ResolvePropertyReceiverTarget(res, recvOwnerSig), isSetter);
                        accParamWriters.Add(e => WriteType(ctx, e, recvTypeSig, isMethod: true));
                    }
                    if (isSetter)
                        accParamWriters.Add(e => WriteType(ctx, e, prop.Type, isMethod: true));
                    accSigEnc.Function(
                        EishoCallingConv.Default,
                        accParamWriters,
                        ret =>
                        {
                            if (isSetter)
                                ret.Tuple([]);
                            else
                                WriteType(ctx, ret, prop.Type, isMethod: true);
                        });
                    uint accSigBlob = b.Blobs.Add(accSigEnc.ToBytes());

                    uint firstGp = EmitGenericParams(prop.GenericParameters, isMethod: true);
                    string mangled = isSetter
                        ? $"<set:{prop.Name.Text}>"
                        : $"<get:{prop.Name.Text}>";
                    var fTok = b.FuncDefs.Add(new FuncDefRow
                    {
                        NameStr = b.Strings.Add(mangled),
                        Owner = ownerTok,
                        PackedFlags = FuncDefRow.Pack(eFlags, EishoSpecialFunc.None, EishoCallingConv.Default, 0),
                        SignatureBlob = accSigBlob,
                        FirstGenericParam = firstGp,
                        FirstParam = firstParam,
                        BodyRow = EishoFormat.NoneIndex
                    });
                    if (isSetter) setterTok = fTok;
                    else getterTok = fTok;
                    ctx.PropertyAccessorBodies.Add((fTok, prop, acc, isSetter));
                }
            }
            ctx.PropertyAccessors[propHandle] = (getterTok, setterTok);
        }

        // Synthesize a ModuleInit FuncDef when a module has static field or global variable initializers but no explicit ModuleInit.
        if (ctx.ModuleInitFuncToken.IsNull)
        {
            bool hasStaticInit = false;
            foreach (var f in res.FieldSymbols)
            {
                if (f.Flags.HasFlag(VariableFlags.Static) &&
                    f.Syntax?.Declarator.Initializer is not null &&
                    !(f.Parent is { } fp && res.GetTypeSymbol(fp) is { GenericParameters.Count: > 0 }))
                {
                    hasStaticInit = true;
                    break;
                }
            }
            if (!hasStaticInit)
            {
                foreach (var g in res.GlobalVariableSymbols)
                {
                    if (g.Syntax?.Declarator.Initializer is not null)
                    {
                        hasStaticInit = true;
                        break;
                    }
                }
            }
            if (hasStaticInit)
            {
                var unitSigEnc = new TypeSignatureEncoder();
                unitSigEnc.Function(EishoCallingConv.Default, [], r => r.Tuple([]));
                ctx.ModuleInitFuncToken = b.FuncDefs.Add(new FuncDefRow
                {
                    NameStr = b.Strings.Add("<ModuleInit>"),
                    Owner = MetaToken.Null,
                    PackedFlags = FuncDefRow.Pack(EishoCodec.FuncFlags.Static | EishoCodec.FuncFlags.HasBody, EishoSpecialFunc.ModuleInit, EishoCallingConv.Default, 0),
                    SignatureBlob = b.Blobs.Add(unitSigEnc.ToBytes()),
                    FirstGenericParam = (uint)b.GenericParamDefs.Count,
                    FirstParam = (uint)b.ParamDefs.Count,
                    BodyRow = EishoFormat.NoneIndex
                });
            }
        }

        // Emit synthetic generator Next(this mut&) -> Optional<TItem> methods and finalize ctx.Generators.
        MetaToken someVarTok = MetaToken.Null;
        MetaToken noneVarTok = MetaToken.Null;
        long someDisc = 0;
        long noneDisc = 1;
        if (pendingGenNextMethods.Count > 0 &&
            res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optIntrH) &&
            res.GetTypeSymbol(optIntrH) is ISumTypeSymbol optEnumSym)
        {
            foreach (var vh in optEnumSym.EnumVariants)
            {
                if (res.GetEnumVariantSymbol(vh) is not { } ev)
                    continue;
                if (string.Equals(ev.Name.Text, "Some", StringComparison.Ordinal))
                {
                    someVarTok = IL.IlLowerer.ResolveVariantToken(ctx, vh);
                    someDisc = ev.DiscriminantValue;
                }
                else if (string.Equals(ev.Name.Text, "None", StringComparison.Ordinal))
                {
                    noneVarTok = IL.IlLowerer.ResolveVariantToken(ctx, vh);
                    noneDisc = ev.DiscriminantValue;
                }
            }
        }
        foreach (var (smTypeTok, specIdx) in pendingGenNextMethods)
        {
            var spec = pendingGenSpecs[specIdx];
            var smGps = spec.GenericParams;
            bool isSmGeneric = smGps.Count > 0;
            void WriteSmType(TypeSignatureEncoder e)
            {
                if (!isSmGeneric)
                {
                    e.Nominal(smTypeTok);
                    return;
                }
                var args = new Action<TypeSignatureEncoder>[smGps.Count];
                for (int gi = 0; gi < smGps.Count; gi++)
                {
                    uint gIndex = (uint)gi;
                    args[gi] = ae => ae.TypeVar(gIndex);
                }
                e.Generic(smTypeTok, args);
            }

            MetaToken nextFuncTok;
            MetaToken dropFuncTok = MetaToken.Null;
            var savedGp = isSmGeneric ? new Dictionary<SymbolHandle, (bool Had, uint Old)>() : null;
            if (savedGp is not null)
            {
                for (int gi = 0; gi < smGps.Count; gi++)
                {
                    var gh = smGps[gi];
                    savedGp[gh] = (ctx.GenericParamIndices.TryGetValue(gh, out uint old), old);
                    ctx.GenericParamIndices[gh] = (uint)gi;
                }
            }
            try
            {
                uint nextFirstParam = (uint)b.ParamDefs.Count;
                b.ParamDefs.Add(new ParamDefRow
                {
                    NameStr = b.Strings.Add("this"),
                    Flags = VarFlags.None,
                    TypeBlob = b.Blobs.Add(new TypeSignatureEncoder().Reference(isMutable: true, EishoCodec.LifetimeKind.None, 0, WriteSmType).ToBytes())
                });
                var optRetType = res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH)
                    ? TypeRef.Optional(spec.ItemType, optH)
                    : spec.ItemType;
                var nextSigEnc = new TypeSignatureEncoder();
                nextSigEnc.Function(
                    EishoCallingConv.Default,
                    [e => e.Reference(isMutable: true, EishoCodec.LifetimeKind.None, 0, WriteSmType)],
                    r => WriteType(ctx, r, optRetType, isMethod: false));
                nextFuncTok = b.FuncDefs.Add(new FuncDefRow
                {
                    NameStr = b.Strings.Add("Next"),
                    Owner = smTypeTok,
                    PackedFlags = FuncDefRow.Pack(EishoCodec.FuncFlags.HasBody, EishoSpecialFunc.None, EishoCallingConv.Default, 0),
                    SignatureBlob = b.Blobs.Add(nextSigEnc.ToBytes()),
                    FirstGenericParam = (uint)b.GenericParamDefs.Count,
                    FirstParam = nextFirstParam,
                    BodyRow = EishoFormat.NoneIndex
                });
                if (spec.NeedsDrop)
                {
                    uint dropFirstParam = (uint)b.ParamDefs.Count;
                    b.ParamDefs.Add(new ParamDefRow
                    {
                        NameStr = b.Strings.Add("this"),
                        Flags = VarFlags.None,
                        TypeBlob = b.Blobs.Add(new TypeSignatureEncoder().Reference(isMutable: true, EishoCodec.LifetimeKind.None, 0, WriteSmType).ToBytes())
                    });
                    var dropSigEnc = new TypeSignatureEncoder();
                    dropSigEnc.Function(
                        EishoCallingConv.Default,
                        [e => e.Reference(isMutable: true, EishoCodec.LifetimeKind.None, 0, WriteSmType)],
                        r => WriteType(ctx, r, TypeRef.EmptyTuple, isMethod: false));
                    dropFuncTok = b.FuncDefs.Add(new FuncDefRow
                    {
                        NameStr = b.Strings.Add("Drop"),
                        Owner = smTypeTok,
                        PackedFlags = FuncDefRow.Pack(EishoCodec.FuncFlags.HasBody, EishoSpecialFunc.None, EishoCallingConv.Default, 0),
                        SignatureBlob = b.Blobs.Add(dropSigEnc.ToBytes()),
                        FirstGenericParam = (uint)b.GenericParamDefs.Count,
                        FirstParam = dropFirstParam,
                        BodyRow = EishoFormat.NoneIndex
                    });
                }
            }
            finally
            {
                if (savedGp is not null)
                {
                    foreach (var (gh, (had, old)) in savedGp)
                    {
                        if (had) ctx.GenericParamIndices[gh] = old;
                        else ctx.GenericParamIndices.Remove(gh);
                    }
                }
            }

            var smRow = b.TypeDefs[(int)smTypeTok.Row];
            smRow.FirstMethod = nextFuncTok.Row;
            b.TypeDefs[(int)smTypeTok.Row] = smRow;

            var hoistedToks = new List<(uint Slot, MetaToken FieldToken, TypeRef Type, bool IsParam, MetaToken InitFlagFieldToken)>(spec.Hoisted.Count);
            foreach (var (slot, fIdx, fType, isParam, initIdx) in spec.Hoisted)
                hoistedToks.Add((slot, MetaToken.Make(TableId.FieldDef, fIdx), fType, isParam, initIdx == EishoFormat.NoneIndex ? MetaToken.Null : MetaToken.Make(TableId.FieldDef, initIdx)));

            // Patch the generator factory FuncDef return signature to its concrete (or generic) state-machine struct.
            int genRowIdx = (int)spec.FuncTok.Row;
            if (genRowIdx >= 0 && genRowIdx < b.FuncDefs.Count)
            {
                var genFnRow = b.FuncDefs[genRowIdx];
                var genParamHandles = spec.Callable switch
                {
                    FunctionSymbol fs => fs.Parameters,
                    MethodSymbol ms => ms.Parameters,
                    _ => []
                };
                var genParamEncs = new Action<TypeSignatureEncoder>[genParamHandles.Count];
                for (int pi = 0; pi < genParamHandles.Count; pi++)
                {
                    var pType = res.GetParameterSymbol(genParamHandles[pi])?.Type ?? TypeRef.Unresolved;
                    genParamEncs[pi] = e => WriteType(ctx, e, pType, isMethod: isSmGeneric);
                }
                var genSigEnc = new TypeSignatureEncoder();
                genSigEnc.Function(EishoCallingConv.Default, genParamEncs, r =>
                {
                    if (!isSmGeneric)
                    {
                        r.Nominal(smTypeTok);
                        return;
                    }
                    var args = new Action<TypeSignatureEncoder>[smGps.Count];
                    for (int gi = 0; gi < smGps.Count; gi++)
                    {
                        var gh = smGps[gi];
                        uint gIndex = ctx.GenericParamIndices.TryGetValue(gh, out uint mapped) ? mapped : (uint)gi;
                        args[gi] = ae => ae.MethodVar(gIndex);
                    }
                    r.Generic(smTypeTok, args);
                });
                genFnRow.SignatureBlob = b.Blobs.Add(genSigEnc.ToBytes());
                b.FuncDefs[genRowIdx] = genFnRow;
            }

            if (spec.IterTraitHandle != default && spec.IterNextMethodHandle != default && spec.IterTraitType.IsResolved)
            {
                var acc = spec.Callable switch
                {
                    FunctionSymbol fs => MapAccessibility(AccessibilityExtensions.FromFunctionFlags(fs.Flags, isTopLevel: true)),
                    MethodSymbol ms => MapAccessibility(AccessibilityExtensions.FromFunctionFlags(ms.Flags, isTopLevel: false)),
                    _ => EishoCodec.Accessibility.Public
                };
                pendingGenConformances.Add((smTypeTok, nextFuncTok, spec.IterTraitHandle, spec.IterNextMethodHandle, spec.IterTraitType, smGps, acc));
                if (!dropFuncTok.IsNull)
                    pendingGenDropConformances.Add((smTypeTok, dropFuncTok, smGps, acc));
            }

            ctx.Generators[spec.FuncTok] = new IL.GeneratorLoweringInfo(
                ResolutionContext.GetHandle(spec.Callable),
                smTypeTok,
                MetaToken.Make(TableId.FieldDef, spec.StateFieldIdx),
                nextFuncTok,
                hoistedToks,
                spec.ItemType,
                someVarTok,
                noneVarTok,
                someDisc,
                noneDisc,
                IsOpenGeneric: isSmGeneric,
                GenericParameters: isSmGeneric ? smGps : null,
                DropFuncToken: dropFuncTok);
        }

        if (pendingGenNextMethods.Count > 0)
        {
            b.TypeDefs.SetSentinel(new TypeDefRow
            {
                FirstGenericParam = typeGpEnd,
                FirstField = (uint)(fieldDefsPending.Count + pendingGenFields.Count),
                FirstMethod = (uint)b.FuncDefs.Count,
                FirstVariant = (uint)b.VariantDefs.Count
            });
        }

        b.FuncDefs.SetSentinel(new FuncDefRow
        {
            FirstGenericParam = (uint)b.GenericParamDefs.Count,
            FirstParam = (uint)b.ParamDefs.Count
        });

        // Emit tuple enum variant payload ParamDefs after FuncDef sentinel and patch PayloadRef.
        uint tupleParamBase = (uint)b.ParamDefs.Count;
        foreach (var ph in tupleVariantParamsPending)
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
            else
            {
                b.ParamDefs.Add(new ParamDefRow());
            }
        }
        for (int i = 0; i < b.VariantDefs.Count; i++)
        {
            var vd = b.VariantDefs[i];
            if (vd.VariantKind == EishoVariantKind.EnumTuple)
            {
                vd.PayloadRef += tupleParamBase;
                b.VariantDefs[i] = vd;
            }
        }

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
        var extMethodStart = new Dictionary<SymbolHandle, uint>();
        uint extMethodCursor = (uint)(freeFuncs.Count + memberMethods.Count);
        foreach (var ext in orderedExtensions)
        {
            var eh = ResolutionContext.GetHandle(ext);
            extMethodStart[eh] = extMethodCursor;
            if (methodsByExt.TryGetValue(eh, out var ems))
                extMethodCursor += (uint)ems.Count;
        }
        var extPropStart = new Dictionary<SymbolHandle, uint>();
        var propsByExt = new Dictionary<SymbolHandle, List<PropertySymbol>>();
        var nonExtProps = new List<PropertySymbol>();
        foreach (var p in res.PropertySymbols)
        {
            if (p.Parent is { Kind: SymbolKind.Extension } eh)
                GetOrCreate(propsByExt, eh).Add(p);
            else
                nonExtProps.Add(p);
        }
        var orderedProps = new List<PropertySymbol>(res.PropertySymbols.Count);
        orderedProps.AddRange(nonExtProps.OrderBy(p => p.Parent?.ID.Value ?? 0).ThenBy(p => p.ID.Value));
        foreach (var ext in orderedExtensions)
        {
            var eh = ResolutionContext.GetHandle(ext);
            extPropStart[eh] = (uint)orderedProps.Count;
            if (propsByExt.TryGetValue(eh, out var eps))
                orderedProps.AddRange(eps.OrderBy(p => p.ID.Value));
        }
        foreach (var prop in orderedProps)
        {
            var ph = ResolutionContext.GetHandle(prop);
            var (getterTok, setterTok) = ctx.PropertyAccessors.TryGetValue(ph, out var accs)
                ? accs
                : (MetaToken.Null, MetaToken.Null);
            var pAcc = AccessibilityExtensions.FromFunctionFlags(prop.Flags, isTopLevel: prop.Parent is null);
            var pTok = b.PropertyDefs.Add(new PropertyDefRow
            {
                NameStr = b.Strings.Add(prop.Name.Text),
                Owner = prop.Parent is { } ownerH
                    ? ResolveOwnerToken(ctx, ownerH)
                    : (prop.ContainingNamespace is { } propDefNs ? MetaToken.Make(TableId.Namespace, GetNsRow(propDefNs)) : MetaToken.Null),
                Flags = (uint)MapFuncFlags(prop.Flags, pAcc),
                TypeBlob = EncodeType(ctx, prop.Type, isMethod: false),
                BackingField = prop.BackingField is { } bf ? ResolveOwnerToken(ctx, bf) : MetaToken.Null,
                GetterFunc = getterTok,
                SetterFunc = setterTok
            });
            ctx.SymbolTokens[ph] = pTok;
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
            if (g.Attributes.Count > 0 || g.Syntax?.Attributes is { Count: > 0 }) vFlags |= VarFlags.HasCustomAttrs;

            var globalTok = MetaToken.Make(TableId.GlobalDef, (uint)b.GlobalDefs.Count);
            b.GlobalDefs.Add(new GlobalDefRow
            {
                NameStr = b.Strings.Add(g.Name.Text),
                NamespaceRow = GetNsRow(g.ContainingNamespace),
                Flags = vFlags,
                TypeBlob = EncodeType(ctx, g.Type, isMethod: false),
                FirstGenericParam = firstGp,
                InitOrConstRef = EishoFormat.NoneIndex
            });
            EmitCustomAttributes(res, ctx, globalTok, g.Syntax?.Attributes);
        }
        b.GlobalDefs.SetSentinel(new GlobalDefRow { FirstGenericParam = (uint)b.GenericParamDefs.Count });

        foreach (var ext in orderedExtensions)
        {
            var eh = ResolutionContext.GetHandle(ext);
            uint firstGp = EmitGenericParams(ext.GenericParameters, isMethod: false);
            uint firstMethod = extMethodStart.TryGetValue(eh, out uint fm) ? fm : extMethodCursor;
            uint firstProp = extPropStart.TryGetValue(eh, out uint fp) ? fp : (uint)orderedProps.Count;
            b.ExtensionDefs.Add(new ExtensionDefRow
            {
                Owner = MetaToken.Make(TableId.Namespace, 0),
                Flags = (uint)MapAccessibility(ext.Accessibility),
                TargetTypeBlob = EncodeType(ctx, ext.TargetTypeRef, isMethod: false),
                TargetTypeToken = ext.TargetTypeHandle is { } th ? GetOrCreateTypeToken(ctx, th) : MetaToken.Null,
                FirstGenericParam = firstGp,
                FirstMethod = firstMethod,
                FirstProperty = firstProp
            });
        }
        b.ExtensionDefs.SetSentinel(new ExtensionDefRow
        {
            FirstGenericParam = (uint)b.GenericParamDefs.Count,
            FirstMethod = extMethodCursor,
            FirstProperty = (uint)orderedProps.Count
        });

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
        // Emit synthesized Iterator<TItem> TraitConformance rows for generator state machines
        // (Flags = None so LlvmVTableEmitter builds vtables for `Iterator<T>` / `Box<Iterator<T>>`).
        uint nextGenSerial = (uint)(b.TraitConformances.Count + 1);
        foreach (var (smTypeTok, nextFuncTok, iterTraitH, iterNextH, iterTraitType, smGps, acc) in pendingGenConformances)
        {
            uint firstMap = (uint)b.ConformanceMemberMaps.Count;
            b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow
            {
                TraitMemberToken = ResolveCallableToken(ctx, iterNextH),
                ConcreteMemberToken = nextFuncTok
            });

            bool isSmGen = smGps.Count > 0;
            var targetEnc = new TypeSignatureEncoder();
            if (isSmGen)
            {
                var args = new Action<TypeSignatureEncoder>[smGps.Count];
                for (int gi = 0; gi < smGps.Count; gi++)
                {
                    uint gIndex = (uint)gi;
                    args[gi] = ae => ae.TypeVar(gIndex);
                }
                targetEnc.Generic(smTypeTok, args);
            }
            else
            {
                targetEnc.Nominal(smTypeTok);
            }

            uint traitBlob = 0;
            if (isSmGen)
            {
                var savedGp = new Dictionary<SymbolHandle, (bool Had, uint Old)>();
                for (int gi = 0; gi < smGps.Count; gi++)
                {
                    var gh = smGps[gi];
                    savedGp[gh] = (ctx.GenericParamIndices.TryGetValue(gh, out uint old), old);
                    ctx.GenericParamIndices[gh] = (uint)gi;
                }
                try
                {
                    traitBlob = EncodeType(ctx, iterTraitType, isMethod: false);
                }
                finally
                {
                    foreach (var (gh, (had, old)) in savedGp)
                    {
                        if (had) ctx.GenericParamIndices[gh] = old;
                        else ctx.GenericParamIndices.Remove(gh);
                    }
                }
            }
            else
            {
                traitBlob = EncodeType(ctx, iterTraitType, isMethod: false);
            }

            b.TraitConformances.Add(new TraitConformanceRow
            {
                SerialId = nextGenSerial++,
                TargetTypeBlob = b.Blobs.Add(targetEnc.ToBytes()),
                TraitTypeBlob = traitBlob,
                TraitToken = GetOrCreateTypeToken(ctx, iterTraitH),
                OwnerToken = smTypeTok,
                Accessibility = acc,
                Flags = TraitConformanceFlags.None,
                DerivedOrInherited = 0,
                FirstMemberMap = firstMap
            });
        }
        if (pendingGenDropConformances.Count > 0 &&
            res.DiscoveredOperators.TryGetOperators(OperatorKind.Destructor, out var dtorOps) &&
            dtorOps.Count > 0)
        {
            var dtorTraitH = dtorOps[0].TraitHandle;
            var dtorMethodH = dtorOps[0].MethodHandle;
            var dtorTraitTok = GetOrCreateTypeToken(ctx, dtorTraitH);
            var dtorMethodTok = ResolveCallableToken(ctx, dtorMethodH);
            foreach (var (smTypeTok, dropFuncTok, smGps, acc) in pendingGenDropConformances)
            {
                uint firstMap = (uint)b.ConformanceMemberMaps.Count;
                b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow
                {
                    TraitMemberToken = dtorMethodTok,
                    ConcreteMemberToken = dropFuncTok
                });
                var targetEnc = new TypeSignatureEncoder();
                if (smGps.Count > 0)
                {
                    var args = new Action<TypeSignatureEncoder>[smGps.Count];
                    for (int gi = 0; gi < smGps.Count; gi++)
                    {
                        uint gIndex = (uint)gi;
                        args[gi] = ae => ae.TypeVar(gIndex);
                    }
                    targetEnc.Generic(smTypeTok, args);
                }
                else
                {
                    targetEnc.Nominal(smTypeTok);
                }
                var traitEnc = new TypeSignatureEncoder().Nominal(dtorTraitTok);
                b.TraitConformances.Add(new TraitConformanceRow
                {
                    SerialId = nextGenSerial++,
                    TargetTypeBlob = b.Blobs.Add(targetEnc.ToBytes()),
                    TraitTypeBlob = b.Blobs.Add(traitEnc.ToBytes()),
                    TraitToken = dtorTraitTok,
                    OwnerToken = smTypeTok,
                    Accessibility = acc,
                    Flags = TraitConformanceFlags.None,
                    DerivedOrInherited = 0,
                    FirstMemberMap = firstMap
                });
            }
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
        string moduleVersionText = !string.IsNullOrWhiteSpace(res.Options.ModuleVersion)
            ? res.Options.ModuleVersion.Trim()
            : string.Empty;
        uint moduleVersionStr = moduleVersionText.Length > 0
            ? b.Strings.Add(moduleVersionText)
            : 0u;
        var (globalIdLo, globalIdHi) = EishoFormat.ComputeModuleGlobalId128(
            originScope: string.Empty,
            moduleName: res.ModuleName,
            moduleVersion: moduleVersionText,
            abiVersion: EishoFormat.MajorVersion);
        b.ModuleDefs.Add(new ModuleDefRow
        {
            NameStr = b.Strings.Add(res.ModuleName),
            ModuleVersionStr = moduleVersionStr,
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
            ConcreteIlEnd = 0,
            OriginScopeStr = 0,
            Reserved = 0,
            GlobalIdLo = globalIdLo,
            GlobalIdHi = globalIdHi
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
        if (f.Attributes.Count > 0 || f.Syntax?.Attributes is { Count: > 0 }) vFlags |= VarFlags.HasCustomAttrs;

        var fieldTok = MetaToken.Make(TableId.FieldDef, (uint)b.FieldDefs.Count);
        b.FieldDefs.Add(new FieldDefRow
        {
            NameStr = b.Strings.Add(f.Name.Text),
            Flags = vFlags,
            TypeBlob = EncodeType(ctx, f.Type, isMethod: false),
            FirstGenericParam = firstGp,
            ByteOffset = EishoFormat.NoneIndex
        });
        EmitCustomAttributes(ctx.Resolution, ctx, fieldTok, f.Syntax?.Attributes);
    }

    private static (string? Library, string? Symbol) TryExtractImportInfo(Symbol fn)
    {
        var attrLists = fn switch
        {
            FunctionSymbol fs => fs.Syntax?.Attributes,
            MethodSymbol ms => ms.Syntax?.Attributes,
            _ => null
        };
        if (attrLists is null)
            return (null, null);

        for (int i = 0; i < attrLists.Count; i++)
        {
            var attrs = attrLists[i].Attributes;
            for (int j = 0; j < attrs.Count; j++)
            {
                var app = attrs[j];
                string name = app.Name.ToString() ?? string.Empty;
                int dot = name.LastIndexOf('.');
                if (dot >= 0) name = name[(dot + 1)..];
                if (!string.Equals(name, "Import", StringComparison.Ordinal))
                    continue;
                string? lib = app.Arguments.Count > 0 ? ExtractAttrString(app.Arguments[0]) : null;
                string? sym = app.Arguments.Count > 1 ? ExtractAttrString(app.Arguments[1]) : null;
                return (lib, sym);
            }
        }
        return (null, null);
    }

    private static string? ExtractAttrString(Expression expr)
    {
        if (expr is not LiteralExpression lit)
            return null;
        string raw = lit.ValueWithoutSuffix;
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            return raw[1..^1];
        return raw;
    }

    private static void EmitCallableCustomAttributes(ResolutionContext res, LoweringContext ctx, MetaToken funcTok, Symbol fn)
    {
        var attrLists = fn switch
        {
            FunctionSymbol fs => fs.Syntax?.Attributes,
            MethodSymbol ms => ms.Syntax?.Attributes,
            _ => null
        };
        EmitCustomAttributes(res, ctx, funcTok, attrLists);
    }

    private static void EmitCustomAttributes(ResolutionContext res, LoweringContext ctx, MetaToken targetTok, IReadOnlyList<AttributeListSyntax>? attrLists)
    {
        if (attrLists is not { Count: > 0 })
            return;

        var b = ctx.Builder;
        for (int i = 0; i < attrLists.Count; i++)
        {
            var attrs = attrLists[i].Attributes;
            for (int j = 0; j < attrs.Count; j++)
            {
                var app = attrs[j];
                string attrName = ResolutionContext.GetSymbolName(app.Name).Last.Text;
                var attrTok = FindAttrTokenByName(res, ctx, attrName);
                if (attrTok.IsNull)
                {
                    attrTok = b.MemberRefs.Add(new MemberRefRow
                    {
                        Parent = MetaToken.Null,
                        NameStr = b.Strings.Add(attrName),
                        TargetKind = (ushort)TableId.AttrDef
                    });
                }

                uint valBlob = EncodeAttributeApplication(ctx, app);
                b.CustomAttributes.Add(new CustomAttributeRow
                {
                    Target = targetTok,
                    AttrToken = attrTok,
                    ValueBlob = valBlob
                });
            }
        }
    }

    private static uint EncodeAttributeApplication(LoweringContext ctx, AttributeApplication app)
    {
        var b = ctx.Builder;
        var res = ctx.Resolution;
        var posArgs = new List<AttrTypedValue>(app.Arguments.Count);
        foreach (var arg in app.Arguments)
        {
            if (arg is LiteralExpression lit)
            {
                posArgs.Add(lit.Literal.Kind switch
                {
                    TokenKind.String => AttrTypedValue.FromStr(b.UserStrings.Add(Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(lit.Literal.Value))),
                    TokenKind.Integer when int.TryParse(lit.ValueWithoutSuffix, out int iv) => AttrTypedValue.FromI32(iv),
                    TokenKind.Float when double.TryParse(lit.ValueWithoutSuffix, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dv) => AttrTypedValue.FromF64(dv),
                    _ when lit.Literal.Value == "true" => AttrTypedValue.FromBool(true),
                    _ when lit.Literal.Value == "false" => AttrTypedValue.FromBool(false),
                    _ => AttrTypedValue.FromStr(b.UserStrings.Add(lit.Literal.Value))
                });
            }
            else if (TryEncodeEnumVariantAttributeArg(res, ctx, arg, out var enumTv))
            {
                posArgs.Add(enumTv);
            }
            else if (res.TryGetConstantValue(arg, out var cv) && cv.Kind != MahoConstKind.None)
            {
                posArgs.Add(cv.Kind switch
                {
                    MahoConstKind.Bool => AttrTypedValue.FromBool(cv.AsBool),
                    MahoConstKind.Int => AttrTypedValue.FromI32(unchecked((int)cv.AsInt)),
                    MahoConstKind.Float => AttrTypedValue.FromF64(cv.AsFloat),
                    MahoConstKind.Str => AttrTypedValue.FromStr(b.UserStrings.Add(cv.AsStr)),
                    MahoConstKind.Char => AttrTypedValue.FromChar(unchecked((uint)cv.AsChar)),
                    _ => AttrTypedValue.Unit
                });
            }
            else
            {
                posArgs.Add(AttrTypedValue.Unit);
            }
        }
        return b.Blobs.Add(CustomAttributeCodec.Encode(new CustomAttributeValue(CustomAttributeCodec.CurrentVersion, posArgs, [])));
    }

    private static bool TryEncodeEnumVariantAttributeArg(ResolutionContext res, LoweringContext ctx, Expression arg, out AttrTypedValue value)
    {
        value = AttrTypedValue.Unit;
        EnumVariantSymbol? variant = null;
        if (res.ResolvedTree.TryGetReference(arg, out var argH) && res.GetSymbol(argH) is EnumVariantSymbol evDirect)
        {
            variant = evDirect;
        }
        else if (arg is MemberAccessExpression mae)
        {
            string variantName = mae.Identifier.Value;
            string typeName = mae.Expression switch
            {
                IdentifierNameExpression id => id.Identifier.Value,
                MemberAccessExpression parentMae => parentMae.Identifier.Value,
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(typeName))
            {
                foreach (var ev in res.EnumVariantSymbols)
                {
                    if (!string.Equals(ev.Name.Text, variantName, StringComparison.Ordinal))
                        continue;
                    var owner = res.GetSymbol(ev.ContainingType);
                    if (owner is not null && string.Equals(owner.Name.Text, typeName, StringComparison.Ordinal))
                    {
                        variant = ev;
                        break;
                    }
                }
            }
        }

        if (variant is null)
            return false;

        MetaToken enumTok = GetOrCreateTypeToken(ctx, variant.ContainingType);
        value = AttrTypedValue.FromEnum(enumTok, AttrTypedValue.FromU32(unchecked((uint)variant.DiscriminantValue)));
        return true;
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

    /// <summary>Encodes <paramref name="type"/> into the <c>#Blobs</c> heap and returns its blob offset.</summary>
    internal static uint EncodeType(LoweringContext ctx, TypeRef type, bool isMethod)
    {
        var enc = new TypeSignatureEncoder();
        WriteType(ctx, enc, type, isMethod);
        return ctx.Builder.Blobs.Add(enc.ToBytes());
    }

    /// <summary>Interns a constructed or compound <paramref name="type"/> into the <c>TypeSpec</c> table.</summary>
    internal static MetaToken GetOrCreateTypeSpec(LoweringContext ctx, TypeRef type, bool isMethod)
    {
        var enc = new TypeSignatureEncoder();
        WriteType(ctx, enc, type, isMethod);
        byte[] bytes = enc.ToBytes();
        uint hash = EishoFormat.ComputeHash32(bytes);
        if (ctx.TypeSpecCache.TryGetValue(hash, out var existing))
            return existing;
        uint blobOff = ctx.Builder.Blobs.Add(bytes);
        var tok = ctx.Builder.TypeSpecs.Add(new TypeSpecRow { SignatureBlob = blobOff, Hash32 = hash });
        ctx.TypeSpecCache[hash] = tok;
        return tok;
    }

    /// <summary>Interns a generic method instantiation into the <c>MethodSpec</c> table.</summary>
    internal static MetaToken GetOrCreateMethodSpec(LoweringContext ctx, MetaToken methodTok, IReadOnlyList<TypeRef> typeArgs, bool isMethod)
    {
        var enc = new TypeSignatureEncoder();
        foreach (var a in typeArgs)
            WriteType(ctx, enc, a, isMethod);
        uint instBlob = ctx.Builder.Blobs.Add(enc.ToBytes());
        var key = (methodTok.Raw, instBlob);
        if (ctx.MethodSpecCache.TryGetValue(key, out var existing))
            return existing;
        var tok = ctx.Builder.MethodSpecs.Add(new MethodSpecRow { MethodToken = methodTok, InstantiationBlob = instBlob });
        ctx.MethodSpecCache[key] = tok;
        return tok;
    }

    /// <summary>Interns a generic field instantiation into the <c>FieldSpec</c> table.</summary>
    internal static MetaToken GetOrCreateFieldSpec(LoweringContext ctx, MetaToken ownerTok, MetaToken fieldTok, IReadOnlyList<TypeRef> typeArgs, bool isMethod)
    {
        var enc = new TypeSignatureEncoder();
        foreach (var a in typeArgs)
            WriteType(ctx, enc, a, isMethod);
        uint instBlob = ctx.Builder.Blobs.Add(enc.ToBytes());
        var key = (ownerTok.Raw, fieldTok.Raw, instBlob);
        if (ctx.FieldSpecCache.TryGetValue(key, out var existing))
            return existing;
        var tok = ctx.Builder.FieldSpecs.Add(new FieldSpecRow { OwnerType = ownerTok, FieldOrGlobalToken = fieldTok, InstantiationBlob = instBlob });
        ctx.FieldSpecCache[key] = tok;
        return tok;
    }

    /// <summary>Resolves a callable symbol handle to a local <c>FuncDef</c> or external <c>MemberRef</c> token.</summary>
    internal static MetaToken ResolveCallableToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var local))
            return local;
        if (ctx.ExternalMemberRefs.TryGetValue(handle, out var existing))
            return existing;

        var sym = ctx.Resolution.GetSymbol(handle);
        if (sym is null)
            return MetaToken.Null;

        MetaToken parentTok = sym switch
        {
            MethodSymbol ms when ms.Parent is { } ph => ResolveOwnerToken(ctx, ph),
            FunctionSymbol fs when ctx.ModuleRefTokens.TryGetValue(fs.ProjectId, out var mr) => mr,
            _ => MetaToken.Null
        };
        TypeRef sigType = sym switch
        {
            FunctionSymbol fs => fs.Type,
            MethodSymbol ms => ms.Type,
            _ => TypeRef.Unresolved
        };
        uint sigBlob = sigType.IsResolved ? EncodeType(ctx, sigType, isMethod: true) : 0;
        var refTok = ctx.Builder.MemberRefs.Add(new MemberRefRow
        {
            Parent = parentTok,
            NameStr = ctx.Builder.Strings.Add(sym.Name.Text),
            SignatureBlob = sigBlob,
            TargetKind = (ushort)TableId.FuncDef,
            GenericArity = (ushort)sym.Name.Arity
        });
        ctx.ExternalMemberRefs[handle] = refTok;
        return refTok;
    }

    internal static TypeRef ResolvePropertyReceiverTarget(ResolutionContext res, SymbolHandle owner)
        => res.GetExtensionSymbol(owner)?.TargetTypeRef is { IsResolved: true } extTarget
            ? extTarget
            : TypeRef.Resolved(owner);

    internal static MetaToken ResolvePropertyAccessorToken(LoweringContext ctx, SymbolHandle propHandle, bool isSetter)
    {
        if (ctx.PropertyAccessors.TryGetValue(propHandle, out var accs))
            return isSetter ? accs.Setter : accs.Getter;

        var prop = ctx.Resolution.GetPropertySymbol(propHandle);
        if (prop is null)
            return MetaToken.Null;

        var ownerTok = prop.Parent is { } ph
            ? ResolveOwnerToken(ctx, ph)
            : (ctx.ModuleRefTokens.TryGetValue(prop.ProjectId, out var modRef) ? modRef : MetaToken.Null);
        bool isStaticAccessor = (isSetter ? prop.SetterFlags : prop.GetterFlags).HasFlag(FunctionFlags.Static) || prop.Flags.HasFlag(FunctionFlags.Static);
        var accSigEnc = new TypeSignatureEncoder();
        var accParamWriters = new List<Action<TypeSignatureEncoder>>();
        if (!isStaticAccessor && prop.Parent is { } recvOwnerSig)
        {
            var recvTypeSig = TypeRef.Reference(ResolvePropertyReceiverTarget(ctx.Resolution, recvOwnerSig), isSetter);
            accParamWriters.Add(e => WriteType(ctx, e, recvTypeSig, isMethod: true));
        }
        if (isSetter && prop.Type.IsResolved)
            accParamWriters.Add(e => WriteType(ctx, e, prop.Type, isMethod: true));
        uint sigBlob = 0;
        if (prop.Type.IsResolved || isSetter)
        {
            accSigEnc.Function(
                EishoCallingConv.Default,
                accParamWriters,
                ret =>
                {
                    if (isSetter)
                        ret.Tuple([]);
                    else
                        WriteType(ctx, ret, prop.Type, isMethod: true);
                });
            sigBlob = ctx.Builder.Blobs.Add(accSigEnc.ToBytes());
        }
        string mangled = isSetter
            ? $"<set:{prop.Name.Text}>"
            : $"<get:{prop.Name.Text}>";
        var refTok = ctx.Builder.MemberRefs.Add(new MemberRefRow
        {
            Parent = ownerTok,
            NameStr = ctx.Builder.Strings.Add(mangled),
            SignatureBlob = sigBlob,
            TargetKind = (ushort)TableId.FuncDef,
            GenericArity = (ushort)prop.GenericParameters.Count
        });
        var prev = ctx.PropertyAccessors.TryGetValue(propHandle, out var existing) ? existing : (Getter: MetaToken.Null, Setter: MetaToken.Null);
        ctx.PropertyAccessors[propHandle] = isSetter ? (prev.Getter, refTok) : (refTok, prev.Setter);
        return refTok;
    }

    private static string[] BuildOwnerPath(ResolutionContext res, SymbolHandle? owner)
    {
        var parts = new List<string>();
        SymbolHandle? cur = owner;
        while (cur is { } h)
        {
            var sym = res.GetSymbol(h);
            if (sym is null) break;
            parts.Add(sym.Name.Text);
            cur = sym switch
            {
                NestedTypeSymbol nts => nts.Parent,
                FieldSymbol fs => fs.Parent,
                MethodSymbol ms => ms.Parent,
                _ => null
            };
        }
        parts.Reverse();
        return [.. parts];
    }

    internal static void WriteType(LoweringContext ctx, TypeSignatureEncoder enc, TypeRef type, bool isMethod)
    {
        if (type.Kind == TypeRefKind.Never)
        {
            if (!ctx.NeverTypeToken.IsNull) enc.Nominal(ctx.NeverTypeToken);
            else enc.Tuple([]);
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
                    enc.Array(ResolveEncodedArrayLength(ctx, arr), e => WriteType(ctx, e, arr.ElementType, isMethod));
                    return;
                case OptionalSemanticType opt:
                    enc.Optional(e => WriteType(ctx, e, opt.ElementType, isMethod));
                    return;
                case TupleSemanticType tup:
                    if (tup.Elements.Count == 0)
                    {
                        if (!ctx.TupleTypeDefToken.IsNull) enc.Generic(ctx.TupleTypeDefToken, []);
                        else enc.Tuple([]);
                        return;
                    }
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
                    enc.StorageAlias(al.IsMutable, al.IsUnsafe, al.IsRValue, MapLifetimeKind(al.Lifetime.Kind), (uint)al.Lifetime.ElidedSlot, e => WriteType(ctx, e, al.TargetType, isMethod));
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
                case OpaqueSemanticType op:
                    if (ctx.SymbolTokens.TryGetValue(op.OwnerCallable, out var genFnTok) &&
                        ctx.Generators.TryGetValue(genFnTok, out var genInfo))
                    {
                        if (genInfo.IsOpenGeneric && genInfo.GenericParameters is { Count: > 0 } gParams)
                        {
                            var args = new Action<TypeSignatureEncoder>[gParams.Count];
                            for (int gi = 0; gi < gParams.Count; gi++)
                            {
                                var gh = gParams[gi];
                                uint idx = ctx.GenericParamIndices.TryGetValue(gh, out uint mapped) ? mapped : (uint)gi;
                                args[gi] = isMethod ? ae => ae.MethodVar(idx) : ae => ae.TypeVar(idx);
                            }
                            enc.Generic(genInfo.StateMachineTypeToken, args);
                        }
                        else
                        {
                            enc.Nominal(genInfo.StateMachineTypeToken);
                        }
                    }
                    else if (ctx.Resolution.OpaqueReturnConcreteTypes.TryGetValue(op.OwnerCallable, out var conc))
                    {
                        WriteType(ctx, enc, conc, isMethod);
                    }
                    else
                    {
                        WriteType(ctx, enc, op.TargetTrait, isMethod);
                    }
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

        if (!ctx.TupleTypeDefToken.IsNull) enc.Generic(ctx.TupleTypeDefToken, []);
        else enc.Tuple([]);
    }

    /// <summary>Resolves an owner symbol handle to its <c>TypeDef</c>, <c>TypeRef</c>, or <c>MemberRef</c> token.</summary>
    internal static MetaToken ResolveOwnerToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var tok))
            return tok;
        if (ctx.ExternalTypeRefs.TryGetValue(handle, out var tr))
            return tr;
        if (ctx.ExternalMemberRefs.TryGetValue(handle, out var mr))
            return mr;
        if (ctx.Resolution.GetTypeSymbol(handle) is not null)
            return GetOrCreateTypeToken(ctx, handle);
        if (handle.ProjectId != 0 && handle.ProjectId != ctx.Resolution.ProjectId)
            return GetOrCreateTypeToken(ctx, handle);
        return MetaToken.Null;
    }

    /// <summary>Resolves a type symbol handle to a local <c>TypeDef</c> or external <c>TypeRef</c> token.</summary>
    internal static MetaToken GetOrCreateTypeToken(LoweringContext ctx, SymbolHandle handle)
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
            NameStr = ctx.Builder.Strings.Add(FormatMetadataTypeName(sym.Name.Text)),
            GenericArity = (ushort)sym.Name.Arity
        });
        ctx.ExternalTypeRefs[handle] = refTok;
        return refTok;
    }

    private static string FormatMetadataTypeName(string rawName)
    {
        if (rawName.StartsWith("$ext_", StringComparison.Ordinal))
            return $"<ext:{rawName["$ext_".Length..]}>";
        if (rawName.StartsWith("__Closure_", StringComparison.Ordinal))
            return $"<closure:{rawName["__Closure_".Length..]}>";
        return rawName;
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
        ulong f = (ulong)MapAccessibility(acc);
        if (raw.HasFlag(MahoTypeFlags.Static)) f |= (ulong)EishoCodec.TypeFlags.Static;
        if (raw.HasFlag(MahoTypeFlags.Sealed)) f |= (ulong)EishoCodec.TypeFlags.Sealed;
        if (raw.HasFlag(MahoTypeFlags.Readonly)) f |= (ulong)EishoCodec.TypeFlags.Readonly;
        if (raw.HasFlag(MahoTypeFlags.Unsafe)) f |= (ulong)EishoCodec.TypeFlags.Unsafe;
        if (raw.HasFlag(MahoTypeFlags.Intrinsic)) f |= (ulong)EishoCodec.TypeFlags.Intrinsic;
        if (raw.HasFlag(MahoTypeFlags.Partial)) f |= (ulong)EishoCodec.TypeFlags.Partial;
        if (raw.HasFlag(MahoTypeFlags.Closed)) f |= (ulong)EishoCodec.TypeFlags.Closed;
        if (raw.HasFlag(MahoTypeFlags.NonInherit)) f |= (ulong)EishoCodec.TypeFlags.NonInherit;
        if (raw.HasFlag(MahoTypeFlags.Const)) f |= (ulong)EishoCodec.TypeFlags.Const;
        if (raw.HasFlag(MahoTypeFlags.ConstOnly)) f |= (ulong)EishoCodec.TypeFlags.ConstOnly;
        if (raw.HasFlag(MahoTypeFlags.Managed)) f |= (ulong)EishoCodec.TypeFlags.Managed;
        return (EishoCodec.TypeFlags)f;
    }

    private static EishoCodec.FuncFlags MapFuncFlags(FunctionFlags raw, MahoAccessibility acc)
    {
        ulong f = (ulong)MapAccessibility(acc);
        if (raw.HasFlag(FunctionFlags.Static)) f |= (ulong)EishoCodec.FuncFlags.Static;
        if (raw.HasFlag(FunctionFlags.Virtual)) f |= (ulong)EishoCodec.FuncFlags.Virtual;
        if (raw.HasFlag(FunctionFlags.Override)) f |= (ulong)EishoCodec.FuncFlags.Override;
        if (raw.HasFlag(FunctionFlags.Readonly)) f |= (ulong)EishoCodec.FuncFlags.Readonly;
        if (raw.HasFlag(FunctionFlags.Unsafe)) f |= (ulong)EishoCodec.FuncFlags.Unsafe;
        if (raw.HasFlag(FunctionFlags.UnsafeOnly)) f |= (ulong)EishoCodec.FuncFlags.UnsafeOnly;
        if (raw.HasFlag(FunctionFlags.Const)) f |= (ulong)EishoCodec.FuncFlags.Const;
        if (raw.HasFlag(FunctionFlags.ConstOnly)) f |= (ulong)EishoCodec.FuncFlags.ConstOnly;
        if (raw.HasFlag(FunctionFlags.Extern)) f |= (ulong)EishoCodec.FuncFlags.Extern;
        if (raw.HasFlag(FunctionFlags.Exported)) f |= (ulong)EishoCodec.FuncFlags.Exported;
        if (raw.HasFlag(FunctionFlags.TraitScoped)) f |= (ulong)EishoCodec.FuncFlags.TraitScoped;
        if (raw.HasFlag(FunctionFlags.Intrinsic)) f |= (ulong)EishoCodec.FuncFlags.Intrinsic;
        if (raw.HasFlag(FunctionFlags.Partial)) f |= (ulong)EishoCodec.FuncFlags.Partial;
        if (raw.HasFlag(FunctionFlags.Untagged)) f |= (ulong)EishoCodec.FuncFlags.Untagged;
        if (raw.HasFlag(FunctionFlags.Literal)) f |= (ulong)EishoCodec.FuncFlags.Literal;
        if (raw.HasFlag(FunctionFlags.ReflectsReadonly)) f |= (ulong)EishoCodec.FuncFlags.ReflectsReadonly;
        if (raw.HasFlag(FunctionFlags.ReflectsEmit)) f |= (ulong)EishoCodec.FuncFlags.ReflectsEmit;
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
        MahoSpecialFunc.ModuleInit => EishoSpecialFunc.ModuleInit,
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

    private static uint ResolveEncodedArrayLength(LoweringContext ctx, ArraySemanticType arr)
    {
        if (arr.Sizes.Count == 0)
            return 0;

        ulong total = 1;
        foreach (var sizeExpr in arr.Sizes)
        {
            ulong? dim = null;
            if (sizeExpr is LiteralExpression lit &&
                ulong.TryParse(lit.Literal.ValueWithoutSuffix, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ulong parsed))
            {
                dim = parsed;
            }
            else if (sizeExpr is NamedExpression named &&
                     ctx.Resolution.ResolvedTree.TryGetReference(named, out var h) &&
                     ctx.Resolution.GetSymbol(h) is ConstantSymbol cs &&
                     cs.Value.Kind == MahoConstKind.Int &&
                     cs.Value.AsInt >= 0)
            {
                dim = (ulong)cs.Value.AsInt;
            }
            else
            {
                var folded = Maho.Resolution.Passes.ConstantFoldingPass.Evaluate(sizeExpr, ctx.Resolution);
                if (folded.Kind == MahoConstKind.Int && folded.AsInt >= 0)
                    dim = (ulong)folded.AsInt;
            }

            if (dim is null)
                return 0; // Unresolved generic integer parameter (e.g. `int32[N]`).

            total *= dim.Value;
        }
        return total > uint.MaxValue ? uint.MaxValue : (uint)total;
    }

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
