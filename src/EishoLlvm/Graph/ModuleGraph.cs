using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Container;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Mono;

namespace Eil2LlvmIr.Graph;

/// <summary>Reference to a resolved <c>TypeDef</c> row inside a specific <see cref="LoadedModule"/>.</summary>
public readonly record struct ResolvedType(LoadedModule Module, int TypeRow)
{
    public MetaToken Token => MetaToken.Make(TableId.TypeDef, (uint)TypeRow);
    public TypeDefRow Row => Module.Meta.TypeDefs[TypeRow];
}

/// <summary>Reference to a resolved <c>FuncDef</c> row inside a specific <see cref="LoadedModule"/>.</summary>
public readonly record struct ResolvedFunc(LoadedModule Module, int FuncRow)
{
    public MetaToken Token => MetaToken.Make(TableId.FuncDef, (uint)FuncRow);
    public FuncDefRow Row => Module.Meta.FuncDefs[FuncRow];
    public string LlvmName => Module.GetFullFuncLlvmName(FuncRow);
}

/// <summary>Reference to a resolved <c>FieldDef</c> row (and its owning <c>TypeDef</c> row) inside a specific <see cref="LoadedModule"/>.</summary>
public readonly record struct ResolvedField(LoadedModule Module, int FieldRow, int OwnerTypeRow)
{
    public MetaToken Token => MetaToken.Make(TableId.FieldDef, (uint)FieldRow);
    public FieldDefRow Row => Module.Meta.FieldDefs[FieldRow];
}

/// <summary>Reference to a resolved <c>ConstDef</c> row inside a specific <see cref="LoadedModule"/>.</summary>
public readonly record struct ResolvedConst(LoadedModule Module, int ConstRow)
{
    public MetaToken Token => MetaToken.Make(TableId.ConstDef, (uint)ConstRow);
    public ConstDefRow Row => Module.Meta.ConstDefs[ConstRow];
}

/// <summary>
/// Loaded Eisho module graph (root <c>.eim</c>, plus transitively resolved <c>ModuleRef</c>s).
/// Supports cross-module <c>TypeRef</c> / <c>MemberRef</c> resolution and <c>IntrinsicBinding</c> propagation.
/// </summary>
public sealed class LoadedModule
{
    public required string Path { get; init; }
    public required string ModuleName { get; init; }
    public required EishoReader Meta { get; init; }
    public required byte[] IlBytes { get; init; }
    public ulong ConcreteIlEnd { get; init; }

    public Dictionary<MetaToken, uint> IntrinsicOpByTarget { get; } = new();
    public Dictionary<MetaToken, ExternImportRow> ExternImportByFunc { get; } = new();
    public Dictionary<uint, EilBody> DecodedBodiesByFuncRow { get; } = new();

    // Fast lookup indices built on load for cross-module ref resolution.
    public Dictionary<(string Ns, string Name), List<int>> TypeRowsByNsName { get; } = new();
    public Dictionary<string, List<int>> TypeRowsByName { get; } = new(StringComparer.Ordinal);
    public Dictionary<(int OwnerTypeRow, string Name), List<int>> MethodRowsByOwnerName { get; } = new();
    public Dictionary<(int OwnerTypeRow, string Name), int> ConstRowsByOwnerName { get; } = new();
    public Dictionary<(string TargetTypeName, string ConstName), List<int>> ExtensionConstsByTargetName { get; } = new();
    public Dictionary<(string TargetTypeName, string MethodName), List<int>> ExtensionMethodsByTargetName { get; } = new();
    public Dictionary<string, List<int>> ExtensionMethodsByName { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<int>> FuncRowsByName { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, string> OverloadedLlvmSuffix { get; } = new();

    private string? cachedIdentitySegment;

    /// <summary>
    /// Returns the single unsplit leading <see cref="EilMangler"/> segment identifying this module:
    /// preserves <see cref="ModuleName"/> verbatim (preventing <c>Foo.Bar::Baz</c> vs <c>Foo::Bar.Baz</c> boundary clashes)
    /// and appends a deterministic identity hash over <c>(ModuleName, ModuleVersion, AbiVersion)</c> when version metadata
    /// is present (so distinct versions get distinct symbols without hashing module body contents).
    /// </summary>
    /// <summary>Returns the deterministic 128-bit module global ID (from <c>ModuleDefRow</c> if populated, or computed from the canonical identity tuple).</summary>
    public (ulong Lo, ulong Hi) GetGlobalId()
    {
        if (Meta.HasTable(TableId.ModuleDef) && Meta.ModuleDefs.Length > 0)
        {
            var md = Meta.ModuleDefs[0];
            if (md.GlobalIdLo != 0 || md.GlobalIdHi != 0)
                return (md.GlobalIdLo, md.GlobalIdHi);
            return EishoFormat.ComputeModuleGlobalId128(
                GetString(md.OriginScopeStr),
                ModuleName,
                GetString(md.ModuleVersionStr),
                md.AbiVersion);
        }
        return EishoFormat.ComputeModuleGlobalId128(string.Empty, ModuleName, string.Empty, 0);
    }

    public string GetIdentitySegment()
    {
        if (cachedIdentitySegment is not null)
            return cachedIdentitySegment;

        string moduleVersion = string.Empty;
        uint abiVersion = 0;
        string originScope = string.Empty;
        ulong globalIdLo = 0, globalIdHi = 0;
        if (Meta.HasTable(TableId.ModuleDef) && Meta.ModuleDefs.Length > 0)
        {
            var md = Meta.ModuleDefs[0];
            moduleVersion = GetString(md.ModuleVersionStr);
            abiVersion = md.AbiVersion;
            originScope = GetString(md.OriginScopeStr);
            globalIdLo = md.GlobalIdLo;
            globalIdHi = md.GlobalIdHi;
        }

        if (globalIdLo == 0 && globalIdHi == 0 &&
            string.IsNullOrEmpty(moduleVersion) && abiVersion == 0 && string.IsNullOrEmpty(originScope))
        {
            cachedIdentitySegment = ModuleName;
            return cachedIdentitySegment;
        }

        var (lo, hi) = (globalIdLo != 0 || globalIdHi != 0)
            ? (globalIdLo, globalIdHi)
            : EishoFormat.ComputeModuleGlobalId128(originScope, ModuleName, moduleVersion, abiVersion);
        cachedIdentitySegment = string.IsNullOrEmpty(ModuleName)
            ? $"_{lo:x16}{hi:x16}"
            : $"{ModuleName}_{lo:x16}{hi:x16}";
        return cachedIdentitySegment;
    }

    /// <summary>Reads a UTF-8 string from the module's <c>#Strings</c> heap.</summary>
    public string GetString(uint offset) => offset == 0 ? string.Empty : Meta.Strings.GetString(offset);
    /// <summary>Reads a string literal from the module's <c>#UserStrings</c> heap.</summary>
    public string GetUserString(uint offset) => Meta.UserStrings.GetString(offset);

    /// <summary>Reconstructs the dot-separated namespace path for a <c>Namespace</c> table token.</summary>
    public string GetNamespacePath(MetaToken nsTok)
    {
        if (nsTok.IsNull || nsTok.Table != TableId.Namespace || nsTok.Row >= Meta.Namespaces.Length)
            return string.Empty;
        var parts = new Stack<string>();
        uint cur = nsTok.Row;
        int guard = 0;
        while (cur < Meta.Namespaces.Length && guard++ < 32)
        {
            var ns = Meta.Namespaces[(int)cur];
            string seg = GetString(ns.NameStr);
            if (!string.IsNullOrEmpty(seg))
                parts.Push(seg);
            if (ns.ParentNs == EishoFormat.NoneIndex || ns.ParentNs == cur)
                break;
            cur = ns.ParentNs;
        }
        return string.Join('.', parts);
    }

    /// <summary>Returns the display name of a type token (<c>TypeDef</c>, <c>TypeInst</c>, or <c>TypeRef</c>).</summary>
    public string GetTypeName(MetaToken tok)
    {
        if (tok.IsNull) return "Null";
        if (tok.Table == TableId.TypeDef && tok.Row < Meta.TypeDefs.Length)
            return GetString(Meta.TypeDefs[(int)tok.Row].NameStr);
        if (tok.Table == TableId.TypeInst && tok.Row < Meta.TypeInsts.Length)
        {
            string m = GetString(Meta.TypeInsts[(int)tok.Row].MangledNameStr);
            if (!string.IsNullOrEmpty(m)) return m;
            return GetTypeName(Meta.TypeInsts[(int)tok.Row].GenericType);
        }
        if (tok.Table == TableId.TypeRef && tok.Row < Meta.TypeRefs.Length)
            return GetString(Meta.TypeRefs[(int)tok.Row].NameStr);
        return tok.ToNamedString();
    }

    /// <summary>Returns the display name of a callable token (<c>FuncDef</c>, <c>FuncInst</c>, or <c>MemberRef</c>).</summary>
    public string GetFuncName(MetaToken tok)
    {
        if (tok.IsNull) return "Null";
        if (tok.Table == TableId.FuncDef && tok.Row < Meta.FuncDefs.Length)
            return GetString(Meta.FuncDefs[(int)tok.Row].NameStr);
        if (tok.Table == TableId.FuncInst && tok.Row < Meta.FuncInsts.Length)
        {
            string m = GetString(Meta.FuncInsts[(int)tok.Row].MangledNameStr);
            if (!string.IsNullOrEmpty(m)) return m;
            return GetFuncName(Meta.FuncInsts[(int)tok.Row].GenericFunc);
        }
        if (tok.Table == TableId.MemberRef && tok.Row < Meta.MemberRefs.Length)
            return GetString(Meta.MemberRefs[(int)tok.Row].NameStr);
        return tok.ToNamedString();
    }

    /// <summary>Computes the collision-free <see cref="EilMangler"/> LLVM global symbol name for <paramref name="funcRow"/>, keeping <c>ModuleInit</c>, externs, and exports exact.</summary>
    public string GetFullFuncLlvmName(int funcRow)
    {
        var fd = Meta.FuncDefs[funcRow];
        if (fd.SpecialKind == SpecialFunctionKind.ModuleInit)
            return GetLlvmModuleInitName(ModuleName);
        if (fd.Flags.HasFlag(FuncFlags.Extern))
        {
            var tok = MetaToken.Make(TableId.FuncDef, (uint)funcRow);
            if (ExternImportByFunc.TryGetValue(tok, out var ext))
            {
                string exp = GetString(ext.ExportNameStr);
                if (!string.IsNullOrEmpty(exp)) return exp;
            }
            return GetString(fd.NameStr);
        }
        if (fd.Flags.HasFlag(FuncFlags.Exported))
        {
            var tok = MetaToken.Make(TableId.FuncDef, (uint)funcRow);
            if (TryGetExportSymbol(tok, out string? exportSym) && !string.IsNullOrEmpty(exportSym))
                return exportSym;
            return GetString(fd.NameStr);
        }

        var segments = new List<string> { GetIdentitySegment() };

        if (!fd.Owner.IsNull)
        {
            if (fd.Owner.Table == TableId.Namespace)
            {
                string ns = GetNamespacePath(fd.Owner);
                if (!string.IsNullOrEmpty(ns))
                {
                    foreach (string part in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                        segments.Add(part);
                }
            }
            else if (fd.Owner.Table == TableId.TypeDef && fd.Owner.Row < Meta.TypeDefs.Length)
            {
                var td = Meta.TypeDefs[(int)fd.Owner.Row];
                string ns = GetNamespacePath(td.Owner);
                if (!string.IsNullOrEmpty(ns))
                {
                    foreach (string part in ns.Split('.', StringSplitOptions.RemoveEmptyEntries))
                        segments.Add(part);
                }
                string ownerName = GetString(td.NameStr);
                if (!string.IsNullOrEmpty(ownerName))
                    segments.Add(ownerName);
            }
            else if (fd.Owner.Table == TableId.ExtensionDef && fd.Owner.Row < Meta.ExtensionDefs.Length)
            {
                var extRow = Meta.ExtensionDefs[(int)fd.Owner.Row];
                string owner = GetTypeName(extRow.TargetTypeToken);
                if (string.IsNullOrEmpty(owner) || owner.StartsWith("Type", StringComparison.Ordinal))
                    owner = ExtractExtensionTargetNameFromBlob(extRow.TargetTypeBlob);
                if (string.IsNullOrEmpty(owner))
                    owner = ExtractReceiverTypeNameFromFuncSig(fd.SignatureBlob);
                if (!string.IsNullOrEmpty(owner))
                    segments.Add(owner);
            }
        }

        string name = GetString(fd.NameStr);
        if (!string.IsNullOrEmpty(name))
            segments.Add(name);

        string mangled = EilMangler.Mangle(segments);
        string suffix = OverloadedLlvmSuffix.TryGetValue(funcRow, out string? s) ? s : string.Empty;
        return mangled + suffix;
    }

    private bool TryGetExportSymbol(MetaToken funcTok, out string? symbol)
    {
        symbol = null;
        if (!Meta.HasTable(TableId.CustomAttribute))
            return false;
        var attrs = Meta.CustomAttributes;
        for (int i = 0; i < attrs.Length; i++)
        {
            var row = attrs[i];
            if (row.Target != funcTok)
                continue;
            string attrName = row.AttrToken.Table switch
            {
                TableId.AttrDef when row.AttrToken.Row < Meta.AttrDefs.Length => GetString(Meta.AttrDefs[(int)row.AttrToken.Row].NameStr),
                TableId.MemberRef when row.AttrToken.Row < Meta.MemberRefs.Length => GetString(Meta.MemberRefs[(int)row.AttrToken.Row].NameStr),
                _ => GetTypeName(row.AttrToken)
            };
            if (!string.Equals(attrName, "Export", StringComparison.Ordinal))
                continue;
            var blob = Meta.Blobs.GetBlob(row.ValueBlob);
            if (blob.Length == 0)
                continue;
            var decoded = EishoCodec.Heaps.CustomAttributeCodec.Decode(blob);
            if (decoded.PositionalArgs.Count > 0 &&
                decoded.PositionalArgs[0].Tag == EishoCodec.Heaps.AttrValueTag.Str &&
                decoded.PositionalArgs[0].Value is uint usOff)
            {
                string s = GetUserString(usOff);
                if (!string.IsNullOrEmpty(s))
                {
                    symbol = s;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Returns the canonical LLVM symbol name for a module's <c>&lt;ModuleInit&gt;</c> function.</summary>
    public static string GetLlvmModuleInitName(string moduleName)
        => "__eisho_init_" + LlvmIrBuilder.SanitizeId(moduleName);

    /// <summary>Decodes and caches the EIL body for <paramref name="funcRow"/> if one is present.</summary>
    public bool TryGetBody(int funcRow, out EilBody? body)
    {
        if (DecodedBodiesByFuncRow.TryGetValue((uint)funcRow, out body))
            return true;

        var fd = Meta.FuncDefs[funcRow];
        if (fd.BodyRow == EishoFormat.NoneIndex || fd.BodyRow >= Meta.FunctionBodies.Length)
        {
            body = null;
            return false;
        }
        var fb = Meta.FunctionBodies[(int)fd.BodyRow];
        if (fb.IlLength == 0 || fb.IlOffset + fb.IlLength > (ulong)IlBytes.Length)
        {
            body = null;
            return false;
        }
        var slice = IlBytes.AsSpan((int)fb.IlOffset, (int)fb.IlLength);
        body = EilReader.Decode(slice);
        DecodedBodiesByFuncRow[(uint)funcRow] = body;
        return true;
    }

    /// <summary>Populates lookup dictionaries for types, methods, extensions, overloads, intrinsics, and extern imports.</summary>
    public void BuildIndices()
    {
        if (Meta.HasTable(TableId.TypeDef))
        {
            var types = Meta.TypeDefs;
            for (int i = 0; i < types.Length; i++)
            {
                string name = GetString(types[i].NameStr);
                if (string.IsNullOrEmpty(name)) continue;
                string ns = GetNamespacePath(types[i].Owner);
                var key = (ns, name);
                if (!TypeRowsByNsName.TryGetValue(key, out var list))
                    TypeRowsByNsName[key] = list = [];
                list.Add(i);

                if (!TypeRowsByName.TryGetValue(name, out var byName))
                    TypeRowsByName[name] = byName = [];
                byName.Add(i);
            }
        }

        if (Meta.HasTable(TableId.FuncDef))
        {
            var funcs = Meta.FuncDefs;
            for (int i = 0; i < funcs.Length; i++)
            {
                string name = GetString(funcs[i].NameStr);
                if (string.IsNullOrEmpty(name)) continue;

                if (funcs[i].Owner.Table == TableId.TypeDef)
                {
                    var key = ((int)funcs[i].Owner.Row, name);
                    if (!MethodRowsByOwnerName.TryGetValue(key, out var list))
                        MethodRowsByOwnerName[key] = list = [];
                    list.Add(i);
                }
                else if (funcs[i].Owner.Table == TableId.ExtensionDef && funcs[i].Owner.Row < Meta.ExtensionDefs.Length)
                {
                    if (!ExtensionMethodsByName.TryGetValue(name, out var extByName))
                        ExtensionMethodsByName[name] = extByName = [];
                    extByName.Add(i);

                    var ext = Meta.ExtensionDefs[(int)funcs[i].Owner.Row];
                    string targetName = GetTypeName(ext.TargetTypeToken);
                    if (string.IsNullOrEmpty(targetName) || targetName.StartsWith("Type", StringComparison.Ordinal))
                        targetName = ExtractExtensionTargetNameFromBlob(ext.TargetTypeBlob);
                    if (string.IsNullOrEmpty(targetName))
                        targetName = ExtractReceiverTypeNameFromFuncSig(funcs[i].SignatureBlob);
                    if (!string.IsNullOrEmpty(targetName))
                    {
                        var key = (targetName, name);
                        if (!ExtensionMethodsByTargetName.TryGetValue(key, out var extList))
                            ExtensionMethodsByTargetName[key] = extList = [];
                        extList.Add(i);
                    }
                }

                if (!FuncRowsByName.TryGetValue(name, out var byName))
                    FuncRowsByName[name] = byName = [];
                byName.Add(i);
            }
        }

        if (Meta.HasTable(TableId.ConstDef))
        {
            var consts = Meta.ConstDefs;
            for (int i = 0; i < consts.Length; i++)
            {
                string name = GetString(consts[i].NameStr);
                if (string.IsNullOrEmpty(name)) continue;
                if (consts[i].Owner.Table == TableId.TypeDef)
                {
                    ConstRowsByOwnerName[((int)consts[i].Owner.Row, name)] = i;
                }
                else if (consts[i].Owner.Table == TableId.ExtensionDef && consts[i].Owner.Row < Meta.ExtensionDefs.Length)
                {
                    var ext = Meta.ExtensionDefs[(int)consts[i].Owner.Row];
                    string targetName = GetTypeName(ext.TargetTypeToken);
                    if (string.IsNullOrEmpty(targetName) || targetName.StartsWith("Type", StringComparison.Ordinal))
                        targetName = ExtractExtensionTargetNameFromBlob(ext.TargetTypeBlob);
                    if (!string.IsNullOrEmpty(targetName))
                    {
                        var key = (targetName, name);
                        if (!ExtensionConstsByTargetName.TryGetValue(key, out var cList))
                            ExtensionConstsByTargetName[key] = cList = [];
                        cList.Add(i);
                    }
                }
            }
        }

        if (Meta.HasTable(TableId.FuncDef))
        {
            var funcs = Meta.FuncDefs;
            // Compute deterministic overload suffixes for any colliding base LLVM symbol name (including distinct ExtensionDefs targeting the same type).
            var grouped = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int i = 0; i < funcs.Length; i++)
            {
                if (funcs[i].SpecialKind == SpecialFunctionKind.ModuleInit ||
                    funcs[i].Flags.HasFlag(FuncFlags.Extern) ||
                    funcs[i].Flags.HasFlag(FuncFlags.Exported))
                    continue;
                string name = GetString(funcs[i].NameStr);
                if (string.IsNullOrEmpty(name)) continue;
                string baseName = GetFullFuncLlvmName(i);
                if (!grouped.TryGetValue(baseName, out var list))
                    grouped[baseName] = list = [];
                list.Add(i);
            }

            foreach (var (_, rows) in grouped)
            {
                if (rows.Count <= 1) continue;
                var seenSuffix = new HashSet<string>(StringComparer.Ordinal);
                foreach (int r in rows)
                {
                    uint sigBlob = funcs[r].SignatureBlob;
                    string sfx = BuildOverloadSuffix(sigBlob, r);
                    if (!seenSuffix.Add(sfx))
                        sfx = $"{sfx}_{r}";
                    OverloadedLlvmSuffix[r] = sfx;
                }
            }
        }
    }

    private string BuildOverloadSuffix(uint sigBlob, int fallbackRow)
    {
        if (sigBlob == 0)
            return $"Zr{fallbackRow}";
        try
        {
            // Lossless signature encoding (reserved tag 'Z' + byte length + raw hex) avoids hash collisions.
            var raw = Meta.Blobs.GetBlob(sigBlob);
            return $"Z{raw.Length:X2}{Convert.ToHexString(raw)}";
        }
        catch (InvalidDataException)
        {
            return $"Zr{fallbackRow}";
        }
    }

    public string ExtractExtensionTargetNameFromBlob(uint blobOffset)
    {
        if (blobOffset == 0) return string.Empty;
        try
        {
            var sig = Meta.Blobs.GetBlob(blobOffset);
            int pos = 0;
            return ExtractTypeNameOne(sig, ref pos);
        }
        catch (InvalidDataException) { return string.Empty; }
    }

    public string ExtractReceiverTypeNameFromFuncSig(uint sigBlob)
    {
        if (sigBlob == 0) return string.Empty;
        try
        {
            var sig = Meta.Blobs.GetBlob(sigBlob);
            int pos = 0;
            if (pos >= sig.Length || (EishoCodec.Heaps.TypeSigTag)sig[pos++] != EishoCodec.Heaps.TypeSigTag.Function)
                return string.Empty;
            pos++; // abi
            uint pc = EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos);
            if (pc == 0) return string.Empty;
            return ExtractTypeNameOne(sig, ref pos);
        }
        catch (InvalidDataException) { return string.Empty; }
    }

    public string ExtractReturnTypeNameFromFuncSig(uint sigBlob)
    {
        if (sigBlob == 0) return string.Empty;
        try
        {
            var sig = Meta.Blobs.GetBlob(sigBlob);
            int pos = 0;
            if (pos >= sig.Length || (EishoCodec.Heaps.TypeSigTag)sig[pos++] != EishoCodec.Heaps.TypeSigTag.Function)
                return string.Empty;
            pos++; // abi
            uint pc = EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos);
            for (uint i = 0; i < pc; i++)
                GenericEnv.SkipTypeSig(sig, ref pos);
            return ExtractTypeNameOne(sig, ref pos);
        }
        catch (InvalidDataException) { return string.Empty; }
    }

    private string ExtractTypeNameOne(ReadOnlySpan<byte> sig, ref int pos)
    {
        if ((uint)pos >= (uint)sig.Length) return string.Empty;
        int startPos = pos;
        var tag = (EishoCodec.Heaps.TypeSigTag)sig[pos++];
        switch (tag)
        {
            case EishoCodec.Heaps.TypeSigTag.Nominal:
                return GetTypeName(new MetaToken(EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos)));
            case EishoCodec.Heaps.TypeSigTag.Generic:
            {
                string name = GetTypeName(new MetaToken(EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos)));
                uint ac = EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos);
                for (uint i = 0; i < ac; i++)
                    GenericEnv.SkipTypeSig(sig, ref pos);
                return name;
            }
            case EishoCodec.Heaps.TypeSigTag.Pointer:
            case EishoCodec.Heaps.TypeSigTag.ManagedReference:
                pos++;
                return ExtractTypeNameOne(sig, ref pos);
            case EishoCodec.Heaps.TypeSigTag.Reference:
            case EishoCodec.Heaps.TypeSigTag.StorageAlias:
            {
                byte flags = sig[pos++];
                if ((flags & 2) != 0)
                    GenericEnv.SkipTypeSig(sig, ref pos);
                return ExtractTypeNameOne(sig, ref pos);
            }
            case EishoCodec.Heaps.TypeSigTag.LifetimeVar:
            {
                var lk = (LifetimeKind)sig[pos++];
                if (lk is LifetimeKind.Param or LifetimeKind.Elided)
                    _ = EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos);
                return string.Empty;
            }
            default:
                pos = startPos;
                GenericEnv.SkipTypeSig(sig, ref pos);
                return string.Empty;
        }
    }

    public int GetFuncParamCount(int funcRow)
    {
        var fd = Meta.FuncDefs[funcRow];
        if (fd.SignatureBlob == 0)
            return 0;
        try
        {
            var sig = Meta.Blobs.GetBlob(fd.SignatureBlob);
            int pos = 0;
            if (pos >= sig.Length || (EishoCodec.Heaps.TypeSigTag)sig[pos++] != EishoCodec.Heaps.TypeSigTag.Function)
                return 0;
            pos++; // calling conv
            return (int)EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos);
        }
        catch (InvalidDataException)
        {
            return 0;
        }
    }

    public int GetFuncGenericParamCount(int funcRow)
    {
        if (funcRow < 0 || funcRow + 1 >= Meta.FuncDefs.Length)
            return 0;
        uint start = Meta.FuncDefs[funcRow].FirstGenericParam;
        uint end = Meta.FuncDefs[funcRow + 1].FirstGenericParam;
        return end > start ? (int)(end - start) : 0;
    }

    public MetaToken? FindModuleInitFunc()
    {
        var funcs = Meta.FuncDefs;
        for (int i = 0; i < funcs.Length; i++)
        {
            if (funcs[i].SpecialKind == SpecialFunctionKind.ModuleInit)
                return MetaToken.Make(TableId.FuncDef, (uint)i);
        }
        return null;
    }

    public MetaToken? FindEntryPointFunc()
    {
        if (Meta.ModuleDefs.Length == 0)
            return null;
        var ep = Meta.ModuleDefs[0].EntryPointFunc;
        return ep.IsNull ? null : ep;
    }

    public MetaToken? FindUserMainFunc()
    {
        var ep = FindEntryPointFunc();
        if (ep is { Table: TableId.FuncDef } tok && tok.Row < Meta.FuncDefs.Length)
        {
            if (Meta.FuncDefs[(int)tok.Row].SpecialKind != SpecialFunctionKind.ModuleInit)
                return tok;
        }
        return null;
    }
}

public sealed class ModuleGraph
{
    public required LoadedModule Root { get; init; }
    public List<LoadedModule> Dependencies { get; } = [];
    public Dictionary<string, LoadedModule> ByName { get; } = new(StringComparer.Ordinal);

    public IEnumerable<LoadedModule> AllModules
    {
        get
        {
            yield return Root;
            foreach (var d in Dependencies)
                yield return d;
        }
    }

    /// <summary>
    /// Loads a module graph directly from in-memory <c>.eim</c> buffers (with optional file-path fallback
    /// for unresolved dependencies in <paramref name="searchPaths"/>).
    /// </summary>
    public static ModuleGraph LoadFromMemory(
        byte[] rootBytes,
        string rootName,
        IReadOnlyList<(string Name, byte[]? Bytes, string? Path)>? depInputs = null,
        IReadOnlyList<string>? searchPaths = null)
    {
        var root = LoadSingleModuleFromBytes(rootBytes, rootName);
        var graph = new ModuleGraph { Root = root };
        graph.ByName[root.ModuleName] = root;

        var preloadedByName = new Dictionary<string, LoadedModule>(StringComparer.OrdinalIgnoreCase);
        if (depInputs is not null)
        {
            foreach (var (name, bytes, path) in depInputs)
            {
                LoadedModule? depMod = null;
                if (bytes is { Length: > 0 })
                    depMod = LoadSingleModuleFromBytes(bytes, string.IsNullOrEmpty(path) ? name : path);
                else if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    depMod = LoadSingleModule(System.IO.Path.GetFullPath(path));

                if (depMod is null)
                    continue;
                preloadedByName.TryAdd(depMod.ModuleName, depMod);
                preloadedByName.TryAdd(NormalizeModuleKey(depMod.ModuleName), depMod);
                if (!string.IsNullOrEmpty(name))
                {
                    preloadedByName.TryAdd(name, depMod);
                    preloadedByName.TryAdd(NormalizeModuleKey(name), depMod);
                }
            }
        }

        var dirs = new List<string>();
        if (searchPaths is not null)
        {
            foreach (string p in searchPaths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    string dp = System.IO.Path.GetFullPath(p);
                    if (!dirs.Contains(dp))
                        dirs.Add(dp);
                }
            }
        }

        Dictionary<string, string>? availableByModuleName = dirs.Count > 0 ? IndexSearchDirs(dirs) : null;

        var queue = new Queue<LoadedModule>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!cur.Meta.HasTable(TableId.ModuleRef))
                continue;
            var refs = cur.Meta.ModuleRefs;
            for (int i = 0; i < refs.Length; i++)
            {
                string depName = cur.GetString(refs[i].CanonicalNameStr);
                if (string.IsNullOrEmpty(depName))
                    throw new InvalidDataException($"Module '{cur.Path}' references an unnamed module dependency (ModuleRef[{i}].CanonicalNameStr == 0). Referenced modules must have a module name.");
                if (graph.ByName.ContainsKey(depName))
                    continue;

                LoadedModule? depMod = null;
                if (!preloadedByName.TryGetValue(depName, out depMod) &&
                    !preloadedByName.TryGetValue(NormalizeModuleKey(depName), out depMod))
                {
                    if (availableByModuleName is not null &&
                        (availableByModuleName.TryGetValue(depName, out string? depPath) ||
                         availableByModuleName.TryGetValue(NormalizeModuleKey(depName), out depPath)))
                    {
                        depMod = LoadSingleModule(depPath);
                    }
                }
                if (depMod is null)
                    continue;
                if (!graph.ByName.ContainsKey(depMod.ModuleName))
                    graph.Dependencies.Add(depMod);
                graph.ByName[depMod.ModuleName] = depMod;
                graph.ByName.TryAdd(depName, depMod);
                queue.Enqueue(depMod);
            }
        }

        return graph;
    }

    public static ModuleGraph Load(string inputPath, IReadOnlyList<string> searchPaths)
    {
        string full = System.IO.Path.GetFullPath(inputPath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"Input file not found: {full}", full);

        var root = LoadSingleModule(full);
        var graph = new ModuleGraph { Root = root };
        graph.ByName[root.ModuleName] = root;

        var dirs = new List<string>();
        string? inputDir = System.IO.Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(inputDir))
            dirs.Add(inputDir);
        foreach (string p in searchPaths)
        {
            if (!string.IsNullOrWhiteSpace(p))
            {
                string dp = System.IO.Path.GetFullPath(p);
                if (!dirs.Contains(dp))
                    dirs.Add(dp);
            }
        }

        // Index available .eim modules by logical ModuleDef.NameStr (handles Std.Core.eim -> StdCore).
        var availableByModuleName = IndexSearchDirs(dirs);

        var queue = new Queue<LoadedModule>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!cur.Meta.HasTable(TableId.ModuleRef))
                continue;
            var refs = cur.Meta.ModuleRefs;
            for (int i = 0; i < refs.Length; i++)
            {
                string depName = cur.GetString(refs[i].CanonicalNameStr);
                if (string.IsNullOrEmpty(depName))
                    throw new InvalidDataException($"Module '{cur.Path}' references an unnamed module dependency (ModuleRef[{i}].CanonicalNameStr == 0). Referenced modules must have a module name.");
                if (graph.ByName.ContainsKey(depName))
                    continue;
                if (!availableByModuleName.TryGetValue(depName, out string? depPath) &&
                    !availableByModuleName.TryGetValue(NormalizeModuleKey(depName), out depPath))
                    continue;
                var depMod = LoadSingleModule(depPath);
                graph.ByName[depMod.ModuleName] = depMod;
                graph.ByName.TryAdd(depName, depMod);
                graph.Dependencies.Add(depMod);
                queue.Enqueue(depMod);
            }
        }

        return graph;
    }

    /// <summary>
    /// Resolves a constant token (<c>ConstDef</c>, <c>ConstSpec</c>, or cross-module <c>MemberRef</c>)
    /// to its defining module and <c>ConstDef</c> row, specializing trait associated constants via
    /// <see cref="GenericEnv"/> and <c>TraitConformance</c> maps when applicable.
    /// </summary>
    public bool TryResolveConst(LoadedModule fromModule, MetaToken token, out ResolvedConst resolved, GenericEnv? specEnv = null)
    {
        resolved = default;
        if (token.IsNull)
            return false;

        if (token.Table == TableId.ConstSpec && token.Row < fromModule.Meta.ConstSpecs.Length)
        {
            var cs = fromModule.Meta.ConstSpecs[(int)token.Row];
            bool hasTraitConst = TryResolveConst(fromModule, cs.ConstToken, out var traitConst, specEnv: null);
            string traitConstName = hasTraitConst ? traitConst.Module.GetString(traitConst.Row.NameStr) : string.Empty;

            if (cs.InstantiationBlob != 0)
            {
                var sig = fromModule.Meta.Blobs.GetBlob(cs.InstantiationBlob);
                int pos = 0;
                if (GenericEnv.TryDecodeOne(fromModule, this, sig, ref pos, specEnv, out var recvArg) &&
                    recvArg.TryGetBaseNominal(out var concreteType) &&
                    concreteType.Row.TypeKind != TypeKind.Trait)
                {
                    string concreteName = concreteType.Module.GetTypeName(concreteType.Token);
                    if (hasTraitConst && TryFindConcreteConstViaConformance(concreteType, traitConst, traitConstName, out resolved))
                        return true;

                    if (!string.IsNullOrEmpty(traitConstName))
                    {
                        if (concreteType.Module.ConstRowsByOwnerName.TryGetValue((concreteType.TypeRow, traitConstName), out int directRow))
                        {
                            resolved = new ResolvedConst(concreteType.Module, directRow);
                            return true;
                        }
                        foreach (var m in AllModules)
                        {
                            if (m.ExtensionConstsByTargetName.TryGetValue((concreteName, traitConstName), out var extRows) && extRows.Count > 0)
                            {
                                resolved = new ResolvedConst(m, extRows[0]);
                                return true;
                            }
                        }
                    }
                }
            }

            if (hasTraitConst && !traitConst.Row.Flags.HasFlag(VarFlags.IsAbstract))
            {
                resolved = traitConst;
                return true;
            }
            return hasTraitConst && !traitConst.Row.Flags.HasFlag(VarFlags.IsAbstract);
        }

        if (token.Table == TableId.ConstDef && token.Row < fromModule.Meta.ConstDefs.Length)
        {
            resolved = new ResolvedConst(fromModule, (int)token.Row);
            return true;
        }

        if (token.Table == TableId.MemberRef && token.Row < fromModule.Meta.MemberRefs.Length)
        {
            var mr = fromModule.Meta.MemberRefs[(int)token.Row];
            string constName = fromModule.GetString(mr.NameStr);
            if (TryResolveType(fromModule, mr.Parent, out var ownerType))
            {
                if (ownerType.Module.ConstRowsByOwnerName.TryGetValue((ownerType.TypeRow, constName), out int cRow))
                {
                    resolved = new ResolvedConst(ownerType.Module, cRow);
                    return true;
                }
                string ownerName = ownerType.Module.GetTypeName(ownerType.Token);
                foreach (var m in AllModules)
                {
                    if (m.ExtensionConstsByTargetName.TryGetValue((ownerName, constName), out var extRows) && extRows.Count > 0)
                    {
                        resolved = new ResolvedConst(m, extRows[0]);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool TryFindConcreteConstViaConformance(
        ResolvedType concreteType,
        ResolvedConst traitConst,
        string traitConstName,
        out ResolvedConst resolved)
    {
        resolved = default;
        string concreteName = concreteType.Module.GetTypeName(concreteType.Token);
        string traitOwnerName = traitConst.Row.Owner.Table == TableId.TypeDef
            ? traitConst.Module.GetTypeName(traitConst.Row.Owner)
            : string.Empty;

        foreach (var mod in AllModules)
        {
            if (!mod.Meta.HasTable(TableId.TraitConformance) || !mod.Meta.HasTable(TableId.ConformanceMemberMap))
                continue;
            var confs = mod.Meta.GetTableWithSentinel<TraitConformanceRow>(TableId.TraitConformance);
            int count = mod.Meta.TraitConformances.Length;
            bool hasSent = confs.Length > count;
            var maps = mod.Meta.ConformanceMemberMaps;

            for (int ci = 0; ci < count; ci++)
            {
                var conf = confs[ci];
                if (conf.TargetTypeBlob == 0)
                    continue;
                string targetName = mod.ExtractExtensionTargetNameFromBlob(conf.TargetTypeBlob);
                if (!string.Equals(targetName, concreteName, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrEmpty(traitOwnerName))
                {
                    string confTraitName = mod.GetTypeName(conf.TraitToken);
                    if (!string.Equals(confTraitName, traitOwnerName, StringComparison.Ordinal))
                        continue;
                }

                uint start = conf.FirstMemberMap;
                uint end = hasSent ? confs[ci + 1].FirstMemberMap : (uint)maps.Length;
                for (uint mi = start; mi < end && mi < (uint)maps.Length; mi++)
                {
                    var mm = maps[(int)mi];
                    if (mm.TraitMemberToken.Table is not (TableId.ConstDef or TableId.MemberRef))
                        continue;
                    if (!TryResolveConst(mod, mm.TraitMemberToken, out var mappedTraitConst))
                        continue;
                    string mappedName = mappedTraitConst.Module.GetString(mappedTraitConst.Row.NameStr);
                    if (!string.Equals(mappedName, traitConstName, StringComparison.Ordinal))
                        continue;
                    if (TryResolveConst(mod, mm.ConcreteMemberToken, out resolved))
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Resolves a field token (<c>FieldDef</c>, <c>FieldSpec</c>, or cross-module <c>MemberRef</c>)
    /// to its defining module, <c>FieldDef</c> row, and owning <c>TypeDef</c> row.
    /// </summary>
    public bool TryResolveField(LoadedModule fromModule, MetaToken token, out ResolvedField resolved)
    {
        resolved = default;
        if (token.IsNull)
            return false;

        if (token.Table == TableId.FieldSpec && token.Row < fromModule.Meta.FieldSpecs.Length)
            return TryResolveField(fromModule, fromModule.Meta.FieldSpecs[(int)token.Row].FieldOrGlobalToken, out resolved);

        if (token.Table == TableId.FieldDef && token.Row < fromModule.Meta.FieldDefs.Length)
        {
            int ownerRow = FindOwningTypeRow(fromModule, (int)token.Row);
            resolved = new ResolvedField(fromModule, (int)token.Row, ownerRow);
            return true;
        }

        if (token.Table == TableId.MemberRef && token.Row < fromModule.Meta.MemberRefs.Length)
        {
            var mr = fromModule.Meta.MemberRefs[(int)token.Row];
            string fieldName = fromModule.GetString(mr.NameStr);
            if (!TryResolveType(fromModule, mr.Parent, out var ownerType))
                return false;

            var defMod = ownerType.Module;
            if (!defMod.Meta.HasTable(TableId.TypeDef) || ownerType.TypeRow >= defMod.Meta.TypeDefs.Length)
                return false;

            var types = defMod.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
            bool hasSent = types.Length > defMod.Meta.TypeDefs.Length;
            uint start = types[ownerType.TypeRow].FirstField;
            uint end = hasSent ? types[ownerType.TypeRow + 1].FirstField : (uint)defMod.Meta.FieldDefs.Length;
            for (uint r = start; r < end && r < (uint)defMod.Meta.FieldDefs.Length; r++)
            {
                if (defMod.GetString(defMod.Meta.FieldDefs[(int)r].NameStr) == fieldName)
                {
                    resolved = new ResolvedField(defMod, (int)r, ownerType.TypeRow);
                    return true;
                }
            }
        }

        return false;
    }

    private static int FindOwningTypeRow(LoadedModule mod, int fieldRow)
    {
        if (!mod.Meta.HasTable(TableId.TypeDef))
            return -1;
        var types = mod.Meta.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        bool hasSent = types.Length > mod.Meta.TypeDefs.Length;
        uint targetRow = (uint)fieldRow;
        for (int t = 0; t < mod.Meta.TypeDefs.Length; t++)
        {
            uint start = types[t].FirstField;
            uint end = hasSent ? types[t + 1].FirstField : (uint)mod.Meta.FieldDefs.Length;
            if (targetRow >= start && targetRow < end)
                return t;
        }
        return -1;
    }

    public bool TryResolveType(LoadedModule fromModule, MetaToken token, out ResolvedType resolved)
    {
        resolved = default;
        if (token.IsNull)
            return false;

        if (token.Table == TableId.TypeDef && token.Row < fromModule.Meta.TypeDefs.Length)
        {
            resolved = new ResolvedType(fromModule, (int)token.Row);
            return true;
        }

        if (token.Table == TableId.TypeInst && token.Row < fromModule.Meta.TypeInsts.Length)
            return TryResolveType(fromModule, fromModule.Meta.TypeInsts[(int)token.Row].GenericType, out resolved);

        if (token.Table == TableId.TypeSpec && token.Row < fromModule.Meta.TypeSpecs.Length)
        {
            var ts = fromModule.Meta.TypeSpecs[(int)token.Row];
            if (ts.SignatureBlob != 0)
            {
                try
                {
                    var sig = fromModule.Meta.Blobs.GetBlob(ts.SignatureBlob);
                    int pos = 0;
                    if (pos < sig.Length)
                    {
                        var tag = (EishoCodec.Heaps.TypeSigTag)sig[pos++];
                        if (tag is EishoCodec.Heaps.TypeSigTag.Generic or EishoCodec.Heaps.TypeSigTag.Nominal)
                        {
                            var baseTok = new MetaToken(EishoCodec.Heaps.VarInt.ReadUInt32(sig, ref pos));
                            return TryResolveType(fromModule, baseTok, out resolved);
                        }
                    }
                }
                catch (InvalidDataException) { }
            }
        }

        if (token.Table == TableId.TypeRef && token.Row < fromModule.Meta.TypeRefs.Length)
        {
            var tr = fromModule.Meta.TypeRefs[(int)token.Row];
            string ns = fromModule.GetString(tr.NamespaceStr);
            string name = fromModule.GetString(tr.NameStr);

            if (tr.ResolutionScope.Table == TableId.ModuleRef && tr.ResolutionScope.Row < fromModule.Meta.ModuleRefs.Length)
            {
                string modName = fromModule.GetString(fromModule.Meta.ModuleRefs[(int)tr.ResolutionScope.Row].CanonicalNameStr);
                if (ByName.TryGetValue(modName, out var targetMod) && TryFindTypeInModule(targetMod, ns, name, out int row))
                {
                    resolved = new ResolvedType(targetMod, row);
                    return true;
                }
            }
            else if (tr.ResolutionScope.Table == TableId.TypeRef)
            {
                if (TryResolveType(fromModule, tr.ResolutionScope, out var parentType) &&
                    TryFindTypeInModule(parentType.Module, string.Empty, name, out int row))
                {
                    resolved = new ResolvedType(parentType.Module, row);
                    return true;
                }
            }

            // Fallback: search all loaded modules by (ns, name) then by name.
            foreach (var m in AllModules)
            {
                if (TryFindTypeInModule(m, ns, name, out int row))
                {
                    resolved = new ResolvedType(m, row);
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryResolveFunc(LoadedModule fromModule, MetaToken token, out ResolvedFunc resolved, int? callArgCount = null)
    {
        resolved = default;
        if (token.IsNull)
            return false;

        if (token.Table == TableId.FuncDef && token.Row < fromModule.Meta.FuncDefs.Length)
        {
            resolved = new ResolvedFunc(fromModule, (int)token.Row);
            return true;
        }

        if (token.Table == TableId.MethodSpec && token.Row < fromModule.Meta.MethodSpecs.Length)
            return TryResolveFunc(fromModule, fromModule.Meta.MethodSpecs[(int)token.Row].MethodToken, out resolved, callArgCount);

        if (token.Table == TableId.FuncInst && token.Row < fromModule.Meta.FuncInsts.Length)
            return TryResolveFunc(fromModule, fromModule.Meta.FuncInsts[(int)token.Row].GenericFunc, out resolved, callArgCount);

        if (token.Table == TableId.MemberRef && token.Row < fromModule.Meta.MemberRefs.Length)
        {
            var mr = fromModule.Meta.MemberRefs[(int)token.Row];
            string name = fromModule.GetString(mr.NameStr);

            if (mr.Parent.Table == TableId.ModuleRef && mr.Parent.Row < fromModule.Meta.ModuleRefs.Length)
            {
                string modName = fromModule.GetString(fromModule.Meta.ModuleRefs[(int)mr.Parent.Row].CanonicalNameStr);
                if (ByName.TryGetValue(modName, out var targetMod) &&
                    targetMod.FuncRowsByName.TryGetValue(name, out var rows) && rows.Count > 0)
                {
                    int picked = PickBestOverload(fromModule, mr, targetMod, rows, callArgCount);
                    resolved = new ResolvedFunc(targetMod, picked);
                    return true;
                }
            }
            else if (mr.Parent.Table is TableId.TypeRef or TableId.TypeDef or TableId.TypeInst or TableId.TypeSpec)
            {
                if (TryResolveType(fromModule, mr.Parent, out var ownerType))
                {
                    if (ownerType.Module.MethodRowsByOwnerName.TryGetValue((ownerType.TypeRow, name), out var mRows) && mRows.Count > 0)
                    {
                        int picked = PickBestOverload(fromModule, mr, ownerType.Module, mRows, callArgCount);
                        resolved = new ResolvedFunc(ownerType.Module, picked);
                        return true;
                    }
                    string ownerName = ownerType.Module.GetTypeName(ownerType.Token);
                    foreach (var m in AllModules)
                    {
                        if (m.ExtensionMethodsByTargetName.TryGetValue((ownerName, name), out var extRows) && extRows.Count > 0)
                        {
                            int picked = PickBestOverload(fromModule, mr, m, extRows, callArgCount);
                            resolved = new ResolvedFunc(m, picked);
                            return true;
                        }
                    }
                    if (ownerType.Module.FuncRowsByName.TryGetValue(name, out var fRows) && fRows.Count > 0)
                    {
                        int picked = PickBestOverload(fromModule, mr, ownerType.Module, fRows, callArgCount);
                        resolved = new ResolvedFunc(ownerType.Module, picked);
                        return true;
                    }
                }
                // Handle synthetic cross-module extension TypeRefs (e.g. "$ext_1722" for Int32.ToString, "$ext_3422" for List.PushSliceCopy).
                if (mr.Parent.Table == TableId.TypeRef && mr.Parent.Row < fromModule.Meta.TypeRefs.Length)
                {
                    var tr = fromModule.Meta.TypeRefs[(int)mr.Parent.Row];
                    string parentName = fromModule.GetString(tr.NameStr);
                    if (parentName.StartsWith("$ext_", StringComparison.Ordinal) ||
                        parentName.StartsWith("<ext:", StringComparison.Ordinal))
                    {
                        string[] candidateTargets =
                        [
                            fromModule.ExtractReceiverTypeNameFromFuncSig(mr.SignatureBlob),
                            fromModule.ExtractReturnTypeNameFromFuncSig(mr.SignatureBlob)
                        ];
                        foreach (string targetTypeName in candidateTargets)
                        {
                            if (string.IsNullOrEmpty(targetTypeName))
                                continue;
                            if (tr.ResolutionScope.Table == TableId.ModuleRef && tr.ResolutionScope.Row < fromModule.Meta.ModuleRefs.Length)
                            {
                                string modName = fromModule.GetString(fromModule.Meta.ModuleRefs[(int)tr.ResolutionScope.Row].CanonicalNameStr);
                                if (ByName.TryGetValue(modName, out var scopeMod) &&
                                    scopeMod.ExtensionMethodsByTargetName.TryGetValue((targetTypeName, name), out var scopedExt) && scopedExt.Count > 0)
                                {
                                    int picked = PickBestOverload(fromModule, mr, scopeMod, scopedExt, callArgCount);
                                    resolved = new ResolvedFunc(scopeMod, picked);
                                    return true;
                                }
                            }
                            foreach (var m in AllModules)
                            {
                                if (m.ExtensionMethodsByTargetName.TryGetValue((targetTypeName, name), out var extRows) && extRows.Count > 0)
                                {
                                    int picked = PickBestOverload(fromModule, mr, m, extRows, callArgCount);
                                    resolved = new ResolvedFunc(m, picked);
                                    return true;
                                }
                            }
                        }
                        // Static extension methods (e.g. Char.DecodeUtf8At) may not mention their target type
                        // as parameter 0 or return type; resolve directly from the declaring extension module.
                        if (tr.ResolutionScope.Table == TableId.ModuleRef && tr.ResolutionScope.Row < fromModule.Meta.ModuleRefs.Length)
                        {
                            string modName = fromModule.GetString(fromModule.Meta.ModuleRefs[(int)tr.ResolutionScope.Row].CanonicalNameStr);
                            if (ByName.TryGetValue(modName, out var scopeMod) &&
                                scopeMod.ExtensionMethodsByName.TryGetValue(name, out var scopedByName) && scopedByName.Count > 0)
                            {
                                int picked = PickBestOverload(fromModule, mr, scopeMod, scopedByName, callArgCount);
                                resolved = new ResolvedFunc(scopeMod, picked);
                                return true;
                            }
                        }
                    }
                }
                return false;
            }

            // Only allow unscoped fallback for exact extension receiver match or global free functions.
            if (mr.Parent.IsNull)
            {
                string recvName = fromModule.ExtractReceiverTypeNameFromFuncSig(mr.SignatureBlob);
                if (!string.IsNullOrEmpty(recvName))
                {
                    foreach (var m in AllModules)
                    {
                        if (m.ExtensionMethodsByTargetName.TryGetValue((recvName, name), out var extRows) && extRows.Count > 0)
                        {
                            int picked = PickBestOverload(fromModule, mr, m, extRows, callArgCount);
                            resolved = new ResolvedFunc(m, picked);
                            return true;
                        }
                    }
                }
                foreach (var m in AllModules)
                {
                    if (m.FuncRowsByName.TryGetValue(name, out var rows) && rows.Count > 0)
                    {
                        int picked = PickBestOverload(fromModule, mr, m, rows, callArgCount);
                        resolved = new ResolvedFunc(m, picked);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private int PickBestOverload(
        LoadedModule fromModule,
        MemberRefRow mr,
        LoadedModule targetModule,
        List<int> candidates,
        int? callArgCount)
    {
        if (candidates.Count == 1)
            return candidates[0];

        bool hasRefSig = mr.SignatureBlob != 0;
        ReadOnlySpan<byte> refSig = default;
        if (hasRefSig)
        {
            try
            {
                refSig = fromModule.Meta.Blobs.GetBlob(mr.SignatureBlob);
            }
            catch (InvalidDataException)
            {
                hasRefSig = false;
            }
        }

        // 1. Exact MemberRef signature blob match (fast path for intra-module / identical encoding).
        if (hasRefSig)
        {
            foreach (int r in candidates)
            {
                uint cBlob = targetModule.Meta.FuncDefs[r].SignatureBlob;
                if (cBlob == 0) continue;
                try
                {
                    var candSig = targetModule.Meta.Blobs.GetBlob(cBlob);
                    if (refSig.SequenceEqual(candSig) &&
                        (mr.GenericArity == 0 || targetModule.GetFuncGenericParamCount(r) == mr.GenericArity))
                        return r;
                }
                catch (InvalidDataException) { }
            }

            // 2. Cross-module canonical signature match (resolving module-local TypeRef/TypeDef tokens
            //    to canonical target identities and normalizing elided lifetime numbers).
            string refCanonical = FormatCanonicalSignature(fromModule, refSig, normalizeLifetimes: false);
            string refNormalized = NormalizeSignatureForCrossModuleMatch(refCanonical);
            int exactNormMatch = -1;
            int paramsOnlyMatch = -1;
            int paramsAndSliceRetMatch = -1;
            string refParamsPart = ExtractSignatureParams(refNormalized);
            string refReturnPart = ExtractSignatureReturn(refNormalized);
            bool refReturnsSlice = refReturnPart.Contains("[]", StringComparison.Ordinal) || refReturnPart.Contains("Slice", StringComparison.Ordinal) || refReturnPart.Contains("Str", StringComparison.Ordinal);

            foreach (int r in candidates)
            {
                int candGenCount = targetModule.GetFuncGenericParamCount(r);
                if (mr.GenericArity > 0 && candGenCount != mr.GenericArity)
                    continue;
                if (mr.GenericArity == 0 && candGenCount > 0)
                    continue;

                uint cBlob = targetModule.Meta.FuncDefs[r].SignatureBlob;
                if (cBlob == 0) continue;
                try
                {
                    var candSig = targetModule.Meta.Blobs.GetBlob(cBlob);
                    string candCanonical = FormatCanonicalSignature(targetModule, candSig, normalizeLifetimes: false);
                    if (candCanonical == refCanonical)
                        return r;

                    string candNormalized = NormalizeSignatureForCrossModuleMatch(candCanonical);
                    if (exactNormMatch < 0 && candNormalized == refNormalized)
                        exactNormMatch = r;
                    else if (ExtractSignatureParams(candNormalized) == refParamsPart)
                    {
                        string candRet = ExtractSignatureReturn(candNormalized);
                        bool candReturnsSlice = candRet.Contains("[]", StringComparison.Ordinal) || candRet.Contains("Slice", StringComparison.Ordinal) || candRet.Contains("Str", StringComparison.Ordinal);
                        if (paramsAndSliceRetMatch < 0 && candReturnsSlice == refReturnsSlice)
                            paramsAndSliceRetMatch = r;
                        if (paramsOnlyMatch < 0)
                            paramsOnlyMatch = r;
                    }
                }
                catch (InvalidDataException) { }
            }

            if (exactNormMatch >= 0)
                return exactNormMatch;
            if (paramsAndSliceRetMatch >= 0)
                return paramsAndSliceRetMatch;
            if (paramsOnlyMatch >= 0)
                return paramsOnlyMatch;
        }

        // 3. Match generic arity + exact parameter count + slice-vs-scalar return shape from call site.
        if (callArgCount.HasValue)
        {
            int arity = callArgCount.Value;
            string refRet = hasRefSig ? ExtractSignatureReturn(NormalizeSignatureForCrossModuleMatch(FormatCanonicalSignature(fromModule, refSig, normalizeLifetimes: false))) : string.Empty;
            bool hasRefRet = hasRefSig && refRet.Length > 0;
            bool refRetSlice = refRet.Contains("[]", StringComparison.Ordinal) || refRet.Contains("Slice", StringComparison.Ordinal) || refRet.Contains("Str", StringComparison.Ordinal);

            if (hasRefRet)
            {
                foreach (int r in candidates)
                {
                    int candGenCount = targetModule.GetFuncGenericParamCount(r);
                    bool genOk = mr.GenericArity > 0 ? candGenCount == mr.GenericArity : candGenCount == 0;
                    if (genOk && targetModule.GetFuncParamCount(r) == arity)
                    {
                        uint cBlob = targetModule.Meta.FuncDefs[r].SignatureBlob;
                        if (cBlob == 0) continue;
                        string candRet = ExtractSignatureReturn(NormalizeSignatureForCrossModuleMatch(FormatCanonicalSignature(targetModule, targetModule.Meta.Blobs.GetBlob(cBlob), normalizeLifetimes: false)));
                        bool candRetSlice = candRet.Contains("[]", StringComparison.Ordinal) || candRet.Contains("Slice", StringComparison.Ordinal) || candRet.Contains("Str", StringComparison.Ordinal);
                        if (candRetSlice == refRetSlice)
                            return r;
                    }
                }
            }

            foreach (int r in candidates)
            {
                int candGenCount = targetModule.GetFuncGenericParamCount(r);
                bool genOk = mr.GenericArity > 0 ? candGenCount == mr.GenericArity : candGenCount == 0;
                if (genOk && targetModule.GetFuncParamCount(r) == arity)
                    return r;
            }
            foreach (int r in candidates)
            {
                if (targetModule.GetFuncParamCount(r) == arity)
                    return r;
            }
        }

        // 4. Match generic arity alone before falling back to first candidate.
        foreach (int r in candidates)
        {
            int candGenCount = targetModule.GetFuncGenericParamCount(r);
            bool genOk = mr.GenericArity > 0 ? candGenCount == mr.GenericArity : candGenCount == 0;
            if (genOk)
                return r;
        }

        return candidates[0];
    }

    private string FormatCanonicalSignature(LoadedModule module, ReadOnlySpan<byte> sig, bool normalizeLifetimes)
    {
        string formatted = EishoCodec.Heaps.TypeSignatureFormatter.Format(sig, tok => CanonicalizeToken(module, tok));
        return normalizeLifetimes ? NormalizeSignatureForCrossModuleMatch(formatted) : formatted;
    }

    private string CanonicalizeToken(LoadedModule module, MetaToken tok)
    {
        if (TryResolveType(module, tok, out var rt))
            return $"{rt.Module.GetIdentitySegment()}:T{rt.TypeRow}";
        string name = module.GetTypeName(tok);
        return string.IsNullOrEmpty(name) ? tok.ToNamedString() : name;
    }

    private static string NormalizeSignatureForCrossModuleMatch(string sig)
    {
        // Strip elided lifetime indices (`'_0`, `'_1` -> `'_`) and empty generic brackets (`<>`)
        // so TypeInst-encoded zero-arg generics (e.g. `Tuple<>`) match across module boundaries.
        var sb = new System.Text.StringBuilder(sig.Length);
        for (int i = 0; i < sig.Length; i++)
        {
            if (sig[i] == '\'' && i + 1 < sig.Length && sig[i + 1] == '_')
            {
                sb.Append("'_");
                i++;
                while (i + 1 < sig.Length && char.IsAsciiDigit(sig[i + 1]))
                    i++;
                continue;
            }
            if (sig[i] == '<' && i + 1 < sig.Length && sig[i + 1] == '>')
            {
                i++;
                continue;
            }
            sb.Append(sig[i]);
        }
        return sb.ToString();
    }

    private static string ExtractSignatureParams(string sig)
    {
        int arrow = sig.LastIndexOf(" -> ", StringComparison.Ordinal);
        return arrow >= 0 ? sig[..arrow] : sig;
    }

    private static string ExtractSignatureReturn(string sig)
    {
        int arrow = sig.LastIndexOf(" -> ", StringComparison.Ordinal);
        return arrow >= 0 ? sig[(arrow + 4)..] : string.Empty;
    }

    public bool TryResolveIntrinsicOp(LoadedModule fromModule, MetaToken token, out uint opId)
    {
        if (fromModule.IntrinsicOpByTarget.TryGetValue(token, out opId) && opId != EilIntrinsicOps.None)
            return true;

        if (token.Table is TableId.TypeRef or TableId.TypeDef or TableId.TypeInst &&
            TryResolveType(fromModule, token, out var rt))
        {
            if (rt.Module.IntrinsicOpByTarget.TryGetValue(rt.Token, out opId) && opId != EilIntrinsicOps.None)
                return true;
        }

        if (token.Table is TableId.MemberRef or TableId.FuncDef or TableId.MethodSpec or TableId.FuncInst &&
            TryResolveFunc(fromModule, token, out var rf))
        {
            if (rf.Module.IntrinsicOpByTarget.TryGetValue(rf.Token, out opId) && opId != EilIntrinsicOps.None)
                return true;
        }

        opId = EilIntrinsicOps.None;
        return false;
    }

    private static bool TryFindTypeInModule(LoadedModule m, string ns, string name, out int typeRow)
    {
        if (!string.IsNullOrEmpty(ns) && m.TypeRowsByNsName.TryGetValue((ns, name), out var exact) && exact.Count > 0)
        {
            typeRow = exact[0];
            return true;
        }
        if (m.TypeRowsByName.TryGetValue(name, out var byName) && byName.Count > 0)
        {
            typeRow = byName[0];
            return true;
        }
        typeRow = -1;
        return false;
    }

    private static Dictionary<string, string> IndexSearchDirs(List<string> dirs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.eim"))
            {
                string stem = System.IO.Path.GetFileNameWithoutExtension(file);
                map.TryAdd(stem, file);
                map.TryAdd(NormalizeModuleKey(stem), file);

                string? modName = TryPeekModuleName(file);
                if (!string.IsNullOrEmpty(modName))
                {
                    map.TryAdd(modName, file);
                    map.TryAdd(NormalizeModuleKey(modName), file);
                }
            }
        }
        return map;
    }

    private static string NormalizeModuleKey(string name) => name.Replace(".", string.Empty, StringComparison.Ordinal);

    private static string? TryPeekModuleName(string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 4) return null;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
            if (magic != EishoFormat.MetaMagic) return null;
            var meta = new EishoReader(bytes, verifyCrc: false);
            if (meta.ModuleDefs.Length > 0)
                return meta.Strings.GetString(meta.ModuleDefs[0].NameStr);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }
        return null;
    }

    private static LoadedModule LoadSingleModule(string path)
        => LoadSingleModuleFromBytes(File.ReadAllBytes(path), path);

    private static LoadedModule LoadSingleModuleFromBytes(byte[] bytes, string sourceName)
    {
        if (bytes.Length < 4)
            throw new InvalidDataException($"File too small to be a valid Eisho module: {sourceName}");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        if (magic != EishoFormat.MetaMagic)
            throw new InvalidDataException($"Unsupported input magic in '{sourceName}' (expected unified .eim module).");

        var meta = new EishoReader(bytes);
        byte[] ilBytes = meta.HasIl ? meta.Il.ToArray() : [];

        string modName = meta.ModuleDefs.Length > 0
            ? (meta.ModuleDefs[0].NameStr != 0 ? meta.Strings.GetString(meta.ModuleDefs[0].NameStr) : string.Empty)
            : System.IO.Path.GetFileNameWithoutExtension(sourceName);

        var loaded = new LoadedModule
        {
            Path = sourceName,
            ModuleName = modName,
            Meta = meta,
            IlBytes = ilBytes,
            ConcreteIlEnd = meta.ModuleDefs.Length > 0 ? meta.ModuleDefs[0].ConcreteIlEnd : (ulong)ilBytes.Length
        };

        if (meta.HasTable(TableId.IntrinsicBinding))
        {
            var bindings = meta.IntrinsicBindings;
            for (int i = 0; i < bindings.Length; i++)
                loaded.IntrinsicOpByTarget[bindings[i].Target] = bindings[i].OpOrSysId;
        }

        if (meta.HasTable(TableId.ExternImport))
        {
            var imports = meta.ExternImports;
            for (int i = 0; i < imports.Length; i++)
                loaded.ExternImportByFunc[imports[i].FuncToken] = imports[i];
        }

        loaded.BuildIndices();
        return loaded;
    }
}
