using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.Tables;
using Maho.Diagnostics;
using Maho.Resolution;

namespace Maho.Lowering.Metadata;

/// <summary>
/// Hydrates a read-only Maho <see cref="ResolutionContext"/> (<c>IsMetadataOnly = true</c>)
/// directly from a zero-copy Eisho <see cref="EishoReader"/> (<c>.eim</c>).
/// </summary>
internal static class MetadataLoader
{
    /// <summary>Loads an <c>.eim</c> module file into a metadata-backed <see cref="Compilation"/>.</summary>
    public static Compilation BuildCompilation(
        EishoReader reader,
        IReadOnlyList<Compilation>? referencedCompilations = null,
        CompilationOptions? baseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var mod = reader.ModuleDefs.Length > 0 ? reader.ModuleDefs[0] : default;
        string moduleName = mod.NameStr != 0 ? reader.Strings.GetString(mod.NameStr) : "Unknown";
        string? moduleVersion = mod.ModuleVersionStr != 0 ? reader.Strings.GetString(mod.ModuleVersionStr) : null;

        var options = (baseOptions ?? CompilationOptions.Default) with
        {
            ModuleName = CompilationOptions.NormalizeModuleIdentifier(moduleName),
            ModuleVersion = moduleVersion,
            AllowManaged = mod.Flags.HasFlag(ModuleDefFlags.AllowManaged)
        };

        var refContexts = new List<ResolutionContext>();
        if (referencedCompilations is not null)
        {
            foreach (var c in referencedCompilations)
            {
                if (c.Context is not null)
                    refContexts.Add(c.Context);
            }
        }

        var context = BuildContext(reader, options, refContexts);
        return new Compilation(
            moduleName,
            [],
            options,
            referencedCompilations ?? [],
            context,
            []);
    }

    /// <summary>Reconstructs a metadata-only <see cref="ResolutionContext"/> from a decoded <see cref="EishoReader"/>.</summary>
    public static ResolutionContext BuildContext(
        EishoReader reader,
        CompilationOptions options,
        IReadOnlyList<ResolutionContext>? referencedProjects = null)
    {
        var context = new ResolutionContext(
            [],
            referencedProjects: referencedProjects,
            diagnostics: new DiagnosticsManager(),
            options: options)
        {
            IsMetadataOnly = true
        };

        var strings = reader.Strings;
        var nsNodes = new NamespaceTrieNode[Math.Max(1, reader.Namespaces.Length)];
        nsNodes[0] = context.GlobalNamespace;
        for (int i = 1; i < reader.Namespaces.Length; i++)
        {
            var nsRow = reader.Namespaces[i];
            var parent = nsNodes[nsRow.ParentNs];
            var seg = new SymbolPart(strings.GetString(nsRow.NameStr));
            if (!parent.Next.TryGetValue(seg, out var child))
            {
                child = new NamespaceTrieNode { Name = seg, Parent = parent };
                parent.Next[seg] = child;
            }
            nsNodes[i] = child;
        }

        NamespaceTrieNode GetNs(MetaToken owner)
            => owner.Table == TableId.Namespace && owner.Row < (uint)nsNodes.Length
                ? nsNodes[owner.Row]
                : context.GlobalNamespace;

        var tokenToHandle = new Dictionary<MetaToken, SymbolHandle>();
        var tokenToScope = new Dictionary<MetaToken, Scope>();

        // 1. Pre-create TypeDef symbols (top-level first, then nested)
        var typeRows = reader.TypeDefs;
        for (int i = 0; i < typeRows.Length; i++)
        {
            var tr = typeRows[i];
            var tok = MetaToken.Make(TableId.TypeDef, (uint)i);
            var gps = reader.GetGenericParamsOfType(i);
            string name = strings.GetString(tr.NameStr);
            var part = new SymbolPart(name, gps.Length);
            var tKind = tr.TypeKind;

            Symbol sym;
            SymbolHandle handle;
            Scope ownerScope;
            if (tr.Owner.Table == TableId.Namespace)
            {
                var ts = context.CreateTypeSymbol(context.GlobalScope, part, tKind, GetNs(tr.Owner), syntax: null, out handle);
                ts.Flags = MapTypeFlags(tr.Flags);
                sym = ts;
                ownerScope = context.CreateScope(context.GlobalScope);
                ownerScope.OwnerSymbol = handle;
                context.GlobalScope.ChildScopes[handle] = ownerScope;
            }
            else
            {
                var parentHandle = tokenToHandle.TryGetValue(tr.Owner, out var ph) ? ph : (SymbolHandle?)null;
                var parentScope = tokenToScope.TryGetValue(tr.Owner, out var ps) ? ps : context.GlobalScope;
                var ms = context.CreateMemberTypeSymbol(parentScope, part, tKind, parentHandle, syntax: null, out handle);
                ms.Flags = MapTypeFlags(tr.Flags);
                sym = ms;
                ownerScope = context.CreateScope(parentScope);
                ownerScope.OwnerSymbol = handle;
                parentScope.ChildScopes[handle] = ownerScope;
            }

            tokenToHandle[tok] = handle;
            tokenToScope[tok] = ownerScope;

            if (gps.Length > 0)
            {
                var gpHandles = new List<SymbolHandle>(gps.Length);
                for (int g = 0; g < gps.Length; g++)
                {
                    var gpRow = gps[g];
                    var gpSym = context.CreateGenericParameterSymbol(
                        ownerScope,
                        new SymbolPart(strings.GetString(gpRow.NameStr)),
                        sym,
                        gpRow.ParamKind,
                        gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.IsVariadic),
                        out var gpHandle);
                    gpSym.HasExplicitLayout = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitLayout);
                    gpSym.HasExplicitSized = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitSized);
                    gpSym.HasExplicitUnsized = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitUnsized);
                    gpSym.HasExplicitObject = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitObject);
                    gpSym.HasExplicitClass = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitClass);
                    gpSym.HasExplicitManaged = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitManaged);
                    gpSym.HasExplicitUnmanaged = gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.HasExplicitUnmanaged);
                    gpSym.HasExplicitStruct = gpRow.ExtraFlags.HasFlag(GenericParamExtraFlags.HasExplicitStruct);
                    gpSym.Variance = gpRow.ExtraFlags.HasFlag(GenericParamExtraFlags.Covariant)
                        ? Maho.Syntax.GenericParameterVariance.Covariant
                        : gpRow.ExtraFlags.HasFlag(GenericParamExtraFlags.Contravariant)
                            ? Maho.Syntax.GenericParameterVariance.Contravariant
                            : Maho.Syntax.GenericParameterVariance.Invariant;
                    gpHandles.Add(gpHandle);
                }
                if (sym is TypeSymbol ts2) ts2.GenericParameters = gpHandles;
            }
        }

        // 2. Hydrate FieldDefs
        for (int i = 0; i < typeRows.Length; i++)
        {
            var typeTok = MetaToken.Make(TableId.TypeDef, (uint)i);
            var typeHandle = tokenToHandle[typeTok];
            var typeScope = tokenToScope[typeTok];
            var typeSym = context.GetSymbol(typeHandle);
            var fields = reader.GetFieldsOfType(i);
            var fieldHandles = new List<SymbolHandle>(fields.Length);

            for (int f = 0; f < fields.Length; f++)
            {
                var fr = fields[f];
                var fSym = context.CreateFieldSymbol(typeScope, new SymbolPart(strings.GetString(fr.NameStr)), typeHandle, syntax: null, out var fieldHandle);
                fSym.Flags = MapVarFlags(fr.Flags);
                fSym.DirectAccessibility = FlagHelpers.GetAccessibility((uint)fr.Flags);
                fSym.ExtensionAccessibility = FlagHelpers.GetExtAccessibility(fr.Flags);
                fSym.IsVariadicPack = fr.Flags.HasFlag(VarFlags.IsVariadicPack);
                fSym.Type = DecodeTypeBlob(reader, context, tokenToHandle, fr.TypeBlob, typeScope);
                fieldHandles.Add(fieldHandle);
            }

            if (typeSym is ProductTypeSymbol pts)
                pts.Fields.AddRange(fieldHandles);
        }

        // 3. Hydrate FuncDefs (free & member)
        var funcRows = reader.FuncDefs;
        for (int i = 0; i < funcRows.Length; i++)
        {
            var fr = funcRows[i];
            var funcTok = MetaToken.Make(TableId.FuncDef, (uint)i);
            var gps = reader.GetGenericParamsOfFunc(i);
            var ps = reader.GetParamsOfFunc(i);
            var part = new SymbolPart(strings.GetString(fr.NameStr), gps.Length);

            Symbol fnSym;
            SymbolHandle fnHandle;
            Scope fnScope;
            if (fr.Owner.Table == TableId.Namespace)
            {
                var fs = context.CreateFunctionSymbol(context.GlobalScope, part, GetNs(fr.Owner), syntax: null, out fnHandle);
                fs.Flags = MapFuncFlags(fr.Flags);
                fnSym = fs;
                fnScope = context.CreateScope(context.GlobalScope);
                fnScope.OwnerSymbol = fnHandle;
                context.GlobalScope.ChildScopes[fnHandle] = fnScope;
            }
            else if (fr.Owner.Table == TableId.TypeDef && tokenToHandle.TryGetValue(fr.Owner, out var ownerH))
            {
                var ownerScope = tokenToScope[fr.Owner];
                var ms = context.CreateMemberMethodSymbol(ownerScope, part, ownerH, syntax: null, out fnHandle);
                ms.Flags = MapFuncFlags(fr.Flags);
                fnSym = ms;
                fnScope = context.CreateScope(ownerScope);
                fnScope.OwnerSymbol = fnHandle;
                ownerScope.ChildScopes[fnHandle] = fnScope;

                if (context.GetSymbol(ownerH) is ProductTypeSymbol pts) pts.Methods.Add(fnHandle);
                else if (context.GetSymbol(ownerH) is SumTypeSymbol sts) sts.Methods.Add(fnHandle);
            }
            else
            {
                continue;
            }

            tokenToHandle[funcTok] = fnHandle;
            tokenToScope[funcTok] = fnScope;

            if (reader.TryFindIntrinsic(funcTok, out var intr))
            {
                string? sig = intr.SignatureStr != 0 ? strings.GetString(intr.SignatureStr) : null;
                string? cSig = intr.ConstSignatureStr != 0 ? strings.GetString(intr.ConstSignatureStr) : null;
                string? lit = intr.LiteralSuffixStr != 0 ? strings.GetString(intr.LiteralSuffixStr) : null;
                if (fnSym is FunctionSymbol fs1) { fs1.IntrinsicSignature = sig; fs1.IntrinsicConstSignature = cSig; fs1.LiteralSuffix = lit; }
            }

            if (gps.Length > 0)
            {
                var gpHandles = new List<SymbolHandle>(gps.Length);
                for (int g = 0; g < gps.Length; g++)
                {
                    var gpRow = gps[g];
                    context.CreateGenericParameterSymbol(
                        fnScope,
                        new SymbolPart(strings.GetString(gpRow.NameStr)),
                        fnSym,
                        gpRow.ParamKind,
                        gpRow.ConstraintFlags.HasFlag(GenericParamConstraintFlags.IsVariadic),
                        out var gpHandle);
                    gpHandles.Add(gpHandle);
                }
                if (fnSym is FunctionSymbol fs2) fs2.GenericParameters = gpHandles;
            }

            var paramHandles = new List<SymbolHandle>(ps.Length);
            for (int p = 0; p < ps.Length; p++)
            {
                var pr = ps[p];
                var pSym = context.CreateParameterSymbol(fnScope, new SymbolPart(strings.GetString(pr.NameStr)), fnHandle, syntax: null, out var pHandle);
                pSym.Flags = MapVarFlags(pr.Flags);
                pSym.IsAlias = pr.Flags.HasFlag(VarFlags.IsAlias);
                pSym.IsRValueAlias = pr.Flags.HasFlag(VarFlags.IsRValueAlias);
                pSym.Type = DecodeTypeBlob(reader, context, tokenToHandle, pr.TypeBlob, fnScope);
                paramHandles.Add(pHandle);
            }
            if (fnSym is FunctionSymbol fs3)
            {
                fs3.Parameters.AddRange(paramHandles);
                fs3.Type = DecodeTypeBlob(reader, context, tokenToHandle, fr.SignatureBlob, fnScope);
                if (fs3.Type.SpecialType is FunctionSemanticType ft) fs3.ReturnType = ft.ReturnType;
            }
        }

        // 4. Hydrate Constants
        for (int i = 0; i < reader.ConstDefs.Length; i++)
        {
            var cr = reader.ConstDefs[i];
            var cSym = context.CreateConstantSymbol(context.GlobalScope, new SymbolPart(strings.GetString(cr.NameStr)), GetNs(cr.Owner), syntax: null, out _);
            if (cr.Owner.Table == TableId.TypeDef && tokenToHandle.TryGetValue(cr.Owner, out var cOwnerH))
                cSym.Parent = cOwnerH;
            cSym.Flags = MapVarFlags(cr.Flags) | VariableFlags.Const;
            cSym.IsAbstract = cr.Flags.HasFlag(VarFlags.IsAbstract);
            cSym.Type = DecodeTypeBlob(reader, context, tokenToHandle, cr.TypeBlob, null);
            cSym.Value = DecodeConstValue(reader, cr);
        }

        return context;
    }

    private static ConstantValue DecodeConstValue(EishoReader reader, ConstDefRow cr)
    {
        var kind = (ConstantValueKind)FlagHelpers.GetSubKind(cr.Flags);
        if (cr.InlineOrConstRow == EishoFormat.NoneIndex)
            return ConstantValue.None;

        if (cr.Flags.HasFlag(VarFlags.IsInlineScalar))
        {
            return kind switch
            {
                ConstantValueKind.Bool => ConstantValue.FromBool(cr.InlineOrConstRow != 0),
                ConstantValueKind.Char => ConstantValue.FromChar(cr.InlineOrConstRow),
                ConstantValueKind.Int => ConstantValue.FromInt(unchecked((int)cr.InlineOrConstRow)),
                _ => ConstantValue.None
            };
        }

        if (cr.InlineOrConstRow < (uint)reader.ConstValues.Length)
        {
            var cv = reader.ConstValues[(int)cr.InlineOrConstRow];
            return cv.Kind switch
            {
                ConstantValueKind.Str => ConstantValue.FromStr(reader.UserStrings.GetString(cv.PayloadBlobOrDataOff)),
                ConstantValueKind.Int => ConstantValue.FromInt(new BigInteger(reader.Blobs.GetBlob(cv.PayloadBlobOrDataOff), isUnsigned: false, isBigEndian: false)),
                ConstantValueKind.Float => ConstantValue.FromFloat(BinaryPrimitives.ReadDoubleLittleEndian(reader.Blobs.GetBlob(cv.PayloadBlobOrDataOff))),
                ConstantValueKind.Float128 => ConstantValue.FromFloat128Bits(BinaryPrimitives.ReadUInt128LittleEndian(reader.Blobs.GetBlob(cv.PayloadBlobOrDataOff))),
                _ => ConstantValue.None
            };
        }

        return ConstantValue.None;
    }

    private static TypeRef DecodeTypeBlob(EishoReader reader, ResolutionContext context, Dictionary<MetaToken, SymbolHandle> tokenToHandle, uint blobOff, Scope? scope)
    {
        if (blobOff == 0)
            return TypeRef.Unresolved;
        var sig = reader.Blobs.GetBlob(blobOff);
        if (sig.IsEmpty)
            return TypeRef.Unresolved;
        int pos = 0;
        return DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope);
    }

    private static TypeRef DecodeTypeOne(EishoReader reader, ResolutionContext context, Dictionary<MetaToken, SymbolHandle> tokenToHandle, ReadOnlySpan<byte> sig, ref int pos, Scope? scope)
    {
        if ((uint)pos >= (uint)sig.Length)
            return TypeRef.Error;
        var tag = (TypeSigTag)sig[pos++];
        switch (tag)
        {
            case TypeSigTag.Nominal:
                {
                    var tok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                    return tokenToHandle.TryGetValue(tok, out var h) ? TypeRef.Resolved(h) : ResolveExternalType(reader, context, tok);
                }
            case TypeSigTag.Pointer:
                {
                    bool isMut = (sig[pos++] & 1) != 0;
                    return TypeRef.Pointer(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope), isMut);
                }
            case TypeSigTag.Reference:
                {
                    byte flags = sig[pos++];
                    if ((flags & 2) != 0)
                        DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope);
                    return TypeRef.Reference(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope), (flags & 1) != 0);
                }
            case TypeSigTag.StorageAlias:
                {
                    byte flags = sig[pos++];
                    bool isMut = (flags & 1) != 0;
                    bool hasLt = (flags & 2) != 0;
                    bool isUnsafe = (flags & 4) != 0;
                    bool isRValue = (flags & 8) != 0;
                    var lt = LifetimeRef.None;
                    if (hasLt)
                    {
                        if ((uint)pos < (uint)sig.Length && (TypeSigTag)sig[pos] == TypeSigTag.LifetimeVar)
                        {
                            pos++;
                            var lk = (EishoCodec.LifetimeKind)sig[pos++];
                            uint slot = 0;
                            if (lk is EishoCodec.LifetimeKind.Param or EishoCodec.LifetimeKind.Elided)
                                slot = VarInt.ReadUInt32(sig, ref pos);
                            lt = lk switch
                            {
                                EishoCodec.LifetimeKind.Static => LifetimeRef.Static,
                                EishoCodec.LifetimeKind.Elided => LifetimeRef.Elided((int)slot),
                                EishoCodec.LifetimeKind.Inferred => LifetimeRef.Inferred,
                                _ => LifetimeRef.None
                            };
                        }
                        else
                        {
                            DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope);
                        }
                    }
                    return TypeRef.Alias(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope), isMutable: isMut, isUnsafe: isUnsafe, lifetime: lt, isRValue: isRValue);
                }
            case TypeSigTag.ManagedReference:
                {
                    bool isMut = (sig[pos++] & 1) != 0;
                    return TypeRef.ManagedReference(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope), isMut);
                }
            case TypeSigTag.Slice:
                return TypeRef.Slice(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope));
            case TypeSigTag.Array:
                {
                    byte _ = sig[pos++];
                    uint len = VarInt.ReadUInt32(sig, ref pos);
                    return TypeRef.Array(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope), (int)len);
                }
            case TypeSigTag.Optional:
                return TypeRef.Optional(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope));
            case TypeSigTag.Tuple:
                {
                    uint count = VarInt.ReadUInt32(sig, ref pos);
                    var elems = new List<TupleElement>((int)count);
                    for (uint i = 0; i < count; i++)
                        elems.Add(new TupleElement(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope)));
                    return TypeRef.Tuple(elems);
                }
            case TypeSigTag.Function:
                {
                    _ = sig[pos++]; // abi
                    uint pCount = VarInt.ReadUInt32(sig, ref pos);
                    var pTypes = new List<TypeRef>((int)pCount);
                    for (uint i = 0; i < pCount; i++)
                        pTypes.Add(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope));
                    var ret = DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope);
                    return TypeRef.Function(ret, pTypes);
                }
            case TypeSigTag.Generic:
                {
                    var baseTok = new MetaToken(VarInt.ReadUInt32(sig, ref pos));
                    uint aCount = VarInt.ReadUInt32(sig, ref pos);
                    var args = new List<TypeRef>((int)aCount);
                    for (uint i = 0; i < aCount; i++)
                        args.Add(DecodeTypeOne(reader, context, tokenToHandle, sig, ref pos, scope));
                    var baseRef = tokenToHandle.TryGetValue(baseTok, out var bh) ? TypeRef.Resolved(bh) : ResolveExternalType(reader, context, baseTok);
                    if (baseRef.Handle is { } resolvedBase)
                        return TypeRef.Generic(resolvedBase, reader.ResolveTokenName(baseTok), args);
                    return TypeRef.Error;
                }
            case TypeSigTag.TypeVar:
            case TypeSigTag.MethodVar:
                {
                    uint idx = VarInt.ReadUInt32(sig, ref pos);
                    if (scope is not null)
                    {
                        int seen = 0;
                        foreach (var (h, s) in scope.Symbols)
                        {
                            if (s is GenericParameterSymbol)
                            {
                                if (seen == (int)idx)
                                    return TypeRef.Resolved(h);
                                seen++;
                            }
                        }
                    }
                    return TypeRef.Unresolved;
                }
            default:
                return TypeRef.Unresolved;
        }
    }

    private static TypeRef ResolveExternalType(EishoReader reader, ResolutionContext context, MetaToken tok)
    {
        if (tok.Table != TableId.TypeRef || tok.Row >= (uint)reader.TypeRefs.Length)
            return TypeRef.Unresolved;
        var tr = reader.TypeRefs[(int)tok.Row];
        string name = reader.Strings.GetString(tr.NameStr);
        string nsPath = reader.Strings.GetString(tr.NamespaceStr);
        foreach (var dep in context.ReferencedProjects)
        {
            var curr = dep.GlobalNamespace;
            if (!string.IsNullOrEmpty(nsPath))
            {
                foreach (var seg in nsPath.Split('.'))
                {
                    if (!curr.Next.TryGetValue(new SymbolPart(seg), out var next))
                    {
                        curr = null;
                        break;
                    }
                    curr = next;
                }
            }
            if (curr is not null && curr.SymbolsByName.TryGetValue(new SymbolPart(name, tr.GenericArity), out var matches))
            {
                foreach (var m in matches)
                {
                    if (ResolutionContext.IsTypeSymbol(m.Symbol))
                        return TypeRef.Resolved(m.Handle);
                }
            }
        }
        return TypeRef.Unresolved;
    }

    private static Maho.Resolution.TypeFlags MapTypeFlags(EishoCodec.TypeFlags f)
    {
        var r = FlagHelpers.GetAccessibility((uint)f) switch
        {
            Accessibility.Public => Maho.Resolution.TypeFlags.Public,
            Accessibility.Internal => Maho.Resolution.TypeFlags.Internal,
            Accessibility.Protected => Maho.Resolution.TypeFlags.Protected,
            _ => Maho.Resolution.TypeFlags.Private
        };
        if (f.HasFlag(EishoCodec.TypeFlags.Static)) r |= Maho.Resolution.TypeFlags.Static;
        if (f.HasFlag(EishoCodec.TypeFlags.Sealed)) r |= Maho.Resolution.TypeFlags.Sealed;
        if (f.HasFlag(EishoCodec.TypeFlags.Readonly)) r |= Maho.Resolution.TypeFlags.Readonly;
        if (f.HasFlag(EishoCodec.TypeFlags.Unsafe)) r |= Maho.Resolution.TypeFlags.Unsafe;
        if (f.HasFlag(EishoCodec.TypeFlags.Intrinsic)) r |= Maho.Resolution.TypeFlags.Intrinsic;
        if (f.HasFlag(EishoCodec.TypeFlags.Partial)) r |= Maho.Resolution.TypeFlags.Partial;
        if (f.HasFlag(EishoCodec.TypeFlags.Closed)) r |= Maho.Resolution.TypeFlags.Closed;
        if (f.HasFlag(EishoCodec.TypeFlags.NonInherit)) r |= Maho.Resolution.TypeFlags.NonInherit;
        if (f.HasFlag(EishoCodec.TypeFlags.Const)) r |= Maho.Resolution.TypeFlags.Const;
        if (f.HasFlag(EishoCodec.TypeFlags.ConstOnly)) r |= Maho.Resolution.TypeFlags.ConstOnly;
        if (f.HasFlag(EishoCodec.TypeFlags.Managed)) r |= Maho.Resolution.TypeFlags.Managed;
        return r;
    }

    private static FunctionFlags MapFuncFlags(FuncFlags f)
    {
        var r = FlagHelpers.GetAccessibility((uint)f) switch
        {
            Accessibility.Public => FunctionFlags.Public,
            Accessibility.Internal => FunctionFlags.Internal,
            Accessibility.Protected => FunctionFlags.Protected,
            _ => FunctionFlags.Private
        };
        if (f.HasFlag(FuncFlags.Static)) r |= FunctionFlags.Static;
        if (f.HasFlag(FuncFlags.Virtual)) r |= FunctionFlags.Virtual;
        if (f.HasFlag(FuncFlags.Override)) r |= FunctionFlags.Override;
        if (f.HasFlag(FuncFlags.Readonly)) r |= FunctionFlags.Readonly;
        if (f.HasFlag(FuncFlags.Unsafe)) r |= FunctionFlags.Unsafe;
        if (f.HasFlag(FuncFlags.UnsafeOnly)) r |= FunctionFlags.UnsafeOnly;
        if (f.HasFlag(FuncFlags.Const)) r |= FunctionFlags.Const;
        if (f.HasFlag(FuncFlags.ConstOnly)) r |= FunctionFlags.ConstOnly;
        if (f.HasFlag(FuncFlags.Extern)) r |= FunctionFlags.Extern;
        if (f.HasFlag(FuncFlags.Exported)) r |= FunctionFlags.Exported;
        if (f.HasFlag(FuncFlags.TraitScoped)) r |= FunctionFlags.TraitScoped;
        if (f.HasFlag(FuncFlags.Intrinsic)) r |= FunctionFlags.Intrinsic;
        if (f.HasFlag(FuncFlags.Partial)) r |= FunctionFlags.Partial;
        if (f.HasFlag(FuncFlags.Untagged)) r |= FunctionFlags.Untagged;
        if (f.HasFlag(FuncFlags.Literal)) r |= FunctionFlags.Literal;
        if (f.HasFlag(FuncFlags.ReflectsReadOnly)) r |= FunctionFlags.ReflectsReadOnly;
        if (f.HasFlag(FuncFlags.ReflectsEmit)) r |= FunctionFlags.ReflectsEmit;
        return r;
    }

    private static VariableFlags MapVarFlags(VarFlags f)
    {
        var r = FlagHelpers.GetAccessibility((uint)f) switch
        {
            Accessibility.Public => VariableFlags.Public,
            Accessibility.Internal => VariableFlags.Internal,
            Accessibility.Protected => VariableFlags.Protected,
            _ => VariableFlags.Private
        };
        if (f.HasFlag(VarFlags.Static)) r |= VariableFlags.Static;
        if (f.HasFlag(VarFlags.Readonly)) r |= VariableFlags.Readonly;
        if (f.HasFlag(VarFlags.Const)) r |= VariableFlags.Const;
        if (f.HasFlag(VarFlags.Mut)) r |= VariableFlags.Mut;
        if (f.HasFlag(VarFlags.Untagged)) r |= VariableFlags.Untagged;
        return r;
    }
}
