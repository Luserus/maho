using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EishoCodec.Container;
using EishoCodec.Heaps;
using EishoCodec.Tables;

namespace EishoCodec;

/// <summary>
/// Lazy, zero-copy reader over an <c>.eim</c> metadata image backed by <see cref="ReadOnlyMemory{T}"/>.
/// </summary>
public sealed class EishoReader
{
    private readonly ReadOnlyMemory<byte> memory;
    private readonly TableDirectoryEntry[] directory;
    private readonly SectionDescriptor[] sections;

    public MetaFileHeader Header { get; }
    public IReadOnlyList<SectionDescriptor> Sections => sections;

    public StringHeapReader Strings => new(GetHeapBytes(EishoFormat.SectionStrings));
    public StringHeapReader UserStrings => new(GetHeapBytes(EishoFormat.SectionUserStrings));
    public BlobHeapReader Blobs => new(GetHeapBytes(EishoFormat.SectionBlobs));
    public GuidHeapReader Guids => new(GetHeapBytes(EishoFormat.SectionGuids));
    public ReadOnlySpan<byte> Data => GetHeapBytes(EishoFormat.SectionData);
    public ReadOnlySpan<byte> Il => GetHeapBytes(EishoFormat.SectionIl);
    public bool HasIl => !GetHeapBytes(EishoFormat.SectionIl).IsEmpty;

    public EishoReader(ReadOnlyMemory<byte> memory, bool verifyCrc = true)
    {
        this.memory = memory;
        var span = memory.Span;
        if (span.Length < 96)
            throw new InvalidDataException($"Metadata image too small ({span.Length} bytes, minimum 96).");

        Header = MemoryMarshal.Read<MetaFileHeader>(span[..96]);
        if (Header.Magic != EishoFormat.MetaMagic)
            throw new InvalidDataException($"Invalid metadata magic 0x{Header.Magic:X8} (expected 'EIMD' / 0x{EishoFormat.MetaMagic:X8}).");
        if (Header.MajorVersion != EishoFormat.MajorVersion)
            throw new InvalidDataException($"Unsupported metadata major version {Header.MajorVersion} (expected {EishoFormat.MajorVersion}).");
        if (Header.TotalSize > (ulong)span.Length)
            throw new InvalidDataException($"Metadata image truncated (header expects {Header.TotalSize} bytes, got {span.Length}).");

        int maskCount = Header.ValidTablesMask.PopCount();
        if (maskCount != (int)Header.TableCount)
            throw new InvalidDataException($"TableCount ({Header.TableCount}) does not match ValidTablesMask popcount ({maskCount}).");

        int dirBytes = checked((int)Header.TableCount * 16);
        int secBytes = checked((int)Header.SectionCount * 24);
        int headerEnd = checked(96 + dirBytes + secBytes);
        if (headerEnd > span.Length)
            throw new InvalidDataException("Metadata directory extends past end of buffer.");

        if (verifyCrc)
        {
            uint expected = EishoBuilder.ComputeMetaHeaderCrc(span[..headerEnd]);
            if (Header.HeaderCrc32 != expected)
                throw new InvalidDataException($"Metadata header CRC mismatch (expected 0x{expected:X8}, got 0x{Header.HeaderCrc32:X8}).");
        }

        directory = new TableDirectoryEntry[Header.TableCount];
        MemoryMarshal.Cast<byte, TableDirectoryEntry>(span.Slice(96, dirBytes)).CopyTo(directory);

        sections = new SectionDescriptor[Header.SectionCount];
        MemoryMarshal.Cast<byte, SectionDescriptor>(span.Slice(96 + dirBytes, secBytes)).CopyTo(sections);

        foreach (var entry in directory)
        {
            if (entry.FileOffset > (ulong)span.Length || entry.ByteLength > (ulong)span.Length - entry.FileOffset)
                throw new InvalidDataException($"Table entry at offset {entry.FileOffset} (len {entry.ByteLength}) is out of bounds.");
            ulong expectedRows = entry.RowCount + ((entry.Flags & TableDirFlags.HasSentinel) != 0 ? 1UL : 0UL);
            if (entry.RowStride > 0 && expectedRows * entry.RowStride > entry.ByteLength)
                throw new InvalidDataException("Table ByteLength is smaller than RowCount * RowStride.");
        }

        foreach (var sec in sections)
        {
            if (sec.FileOffset > (ulong)span.Length || sec.ByteLength > (ulong)span.Length - sec.FileOffset)
                throw new InvalidDataException($"Section '{EishoFormat.FormatFourCc(sec.FourCc)}' out of bounds.");
        }
    }

    public bool HasTable(TableId table) => Header.ValidTablesMask.IsSet(table);

    public bool TryGetDirectoryEntry(TableId table, out TableDirectoryEntry entry)
    {
        int idx = Header.ValidTablesMask.GetDirectoryIndex(table);
        if (idx < 0)
        {
            entry = default;
            return false;
        }
        entry = directory[idx];
        return true;
    }

    public uint GetRowCount(TableId table) => TryGetDirectoryEntry(table, out var e) ? e.RowCount : 0;

    /// <summary>Returns the raw logical rows of <paramref name="table"/> (excluding any trailing sentinel row).</summary>
    public ReadOnlySpan<TRow> GetTable<TRow>(TableId table) where TRow : unmanaged
        => GetTableRaw<TRow>(table, includeSentinel: false);

    /// <summary>Returns rows of <paramref name="table"/> including the trailing sentinel row when present.</summary>
    public ReadOnlySpan<TRow> GetTableWithSentinel<TRow>(TableId table) where TRow : unmanaged
        => GetTableRaw<TRow>(table, includeSentinel: true);

    private ReadOnlySpan<TRow> GetTableRaw<TRow>(TableId table, bool includeSentinel) where TRow : unmanaged
    {
        if (!TryGetDirectoryEntry(table, out var entry))
            return ReadOnlySpan<TRow>.Empty;

        int expectedStride = Unsafe.SizeOf<TRow>();
        if (entry.RowStride != expectedStride)
            throw new InvalidDataException($"Table {table} row stride {entry.RowStride} does not match expected {expectedStride} bytes.");

        bool hasSentinel = (entry.Flags & TableDirFlags.HasSentinel) != 0;
        int rowCount = (int)entry.RowCount + (includeSentinel && hasSentinel ? 1 : 0);
        int byteLen = checked(rowCount * expectedStride);
        return MemoryMarshal.Cast<byte, TRow>(memory.Span.Slice((int)entry.FileOffset, byteLen));
    }

    private ReadOnlySpan<byte> GetHeapBytes(uint fourCc)
    {
        for (int i = 0; i < sections.Length; i++)
        {
            if (sections[i].FourCc == fourCc)
                return memory.Span.Slice((int)sections[i].FileOffset, (int)sections[i].ByteLength);
        }
        return ReadOnlySpan<byte>.Empty;
    }

    // Convenience typed table accessors
    public ReadOnlySpan<ModuleDefRow> ModuleDefs => GetTable<ModuleDefRow>(TableId.ModuleDef);
    public ReadOnlySpan<ModuleRefRow> ModuleRefs => GetTable<ModuleRefRow>(TableId.ModuleRef);
    public ReadOnlySpan<NamespaceRow> Namespaces => GetTable<NamespaceRow>(TableId.Namespace);
    public ReadOnlySpan<ExportedTypeRow> ExportedTypes => GetTable<ExportedTypeRow>(TableId.ExportedType);
    public ReadOnlySpan<TypeDefRow> TypeDefs => GetTable<TypeDefRow>(TableId.TypeDef);
    public ReadOnlySpan<AttrDefRow> AttrDefs => GetTable<AttrDefRow>(TableId.AttrDef);
    public ReadOnlySpan<FuncDefRow> FuncDefs => GetTable<FuncDefRow>(TableId.FuncDef);
    public ReadOnlySpan<PropertyDefRow> PropertyDefs => GetTable<PropertyDefRow>(TableId.PropertyDef);
    public ReadOnlySpan<FieldDefRow> FieldDefs => GetTable<FieldDefRow>(TableId.FieldDef);
    public ReadOnlySpan<ParamDefRow> ParamDefs => GetTable<ParamDefRow>(TableId.ParamDef);
    public ReadOnlySpan<GenericParamDefRow> GenericParamDefs => GetTable<GenericParamDefRow>(TableId.GenericParamDef);
    public ReadOnlySpan<VariantDefRow> VariantDefs => GetTable<VariantDefRow>(TableId.VariantDef);
    public ReadOnlySpan<AliasDefRow> AliasDefs => GetTable<AliasDefRow>(TableId.AliasDef);
    public ReadOnlySpan<ConstDefRow> ConstDefs => GetTable<ConstDefRow>(TableId.ConstDef);
    public ReadOnlySpan<GlobalDefRow> GlobalDefs => GetTable<GlobalDefRow>(TableId.GlobalDef);
    public ReadOnlySpan<ExtensionDefRow> ExtensionDefs => GetTable<ExtensionDefRow>(TableId.ExtensionDef);
    public ReadOnlySpan<BaseClauseRow> BaseClauses => GetTable<BaseClauseRow>(TableId.BaseClause);
    public ReadOnlySpan<TraitConformanceRow> TraitConformances => GetTable<TraitConformanceRow>(TableId.TraitConformance);
    public ReadOnlySpan<ConformanceMemberMapRow> ConformanceMemberMaps => GetTable<ConformanceMemberMapRow>(TableId.ConformanceMemberMap);
    public ReadOnlySpan<GenericConstraintRow> GenericConstraints => GetTable<GenericConstraintRow>(TableId.GenericConstraint);
    public ReadOnlySpan<TypeRefRow> TypeRefs => GetTable<TypeRefRow>(TableId.TypeRef);
    public ReadOnlySpan<MemberRefRow> MemberRefs => GetTable<MemberRefRow>(TableId.MemberRef);
    public ReadOnlySpan<TypeSpecRow> TypeSpecs => GetTable<TypeSpecRow>(TableId.TypeSpec);
    public ReadOnlySpan<MethodSpecRow> MethodSpecs => GetTable<MethodSpecRow>(TableId.MethodSpec);
    public ReadOnlySpan<FieldSpecRow> FieldSpecs => GetTable<FieldSpecRow>(TableId.FieldSpec);
    public ReadOnlySpan<ConstSpecRow> ConstSpecs => GetTable<ConstSpecRow>(TableId.ConstSpec);
    public ReadOnlySpan<ExternImportRow> ExternImports => GetTable<ExternImportRow>(TableId.ExternImport);
    public ReadOnlySpan<CustomAttributeRow> CustomAttributes => GetTable<CustomAttributeRow>(TableId.CustomAttribute);
    public ReadOnlySpan<ConstValueRow> ConstValues => GetTable<ConstValueRow>(TableId.ConstValue);
    public ReadOnlySpan<ModuleDirectiveRow> ModuleDirectives => GetTable<ModuleDirectiveRow>(TableId.ModuleDirective);
    public ReadOnlySpan<FunctionBodyRow> FunctionBodies => GetTable<FunctionBodyRow>(TableId.FunctionBody);
    public ReadOnlySpan<LocalVarDefRow> LocalVarDefs => GetTable<LocalVarDefRow>(TableId.LocalVarDef);
    public ReadOnlySpan<ExceptionClauseRow> ExceptionClauses => GetTable<ExceptionClauseRow>(TableId.ExceptionClause);
    public ReadOnlySpan<TypeInstRow> TypeInsts => GetTable<TypeInstRow>(TableId.TypeInst);
    public ReadOnlySpan<FuncInstRow> FuncInsts => GetTable<FuncInstRow>(TableId.FuncInst);
    public ReadOnlySpan<FieldInstRow> FieldInsts => GetTable<FieldInstRow>(TableId.FieldInst);
    public ReadOnlySpan<GlobalInstRow> GlobalInsts => GetTable<GlobalInstRow>(TableId.GlobalInst);
    public ReadOnlySpan<NamespaceIndexRow> NamespaceIndices => GetTable<NamespaceIndexRow>(TableId.NamespaceIndex);
    public ReadOnlySpan<LinearizedBaseRow> LinearizedBases => GetTable<LinearizedBaseRow>(TableId.LinearizedBase);
    public ReadOnlySpan<TypeLayoutRow> TypeLayouts => GetTable<TypeLayoutRow>(TableId.TypeLayout);
    public ReadOnlySpan<FieldLayoutRow> FieldLayouts => GetTable<FieldLayoutRow>(TableId.FieldLayout);
    public ReadOnlySpan<VTableLayoutRow> VTableLayouts => GetTable<VTableLayoutRow>(TableId.VTableLayout);
    public ReadOnlySpan<OwnershipSummaryRow> OwnershipSummaries => GetTable<OwnershipSummaryRow>(TableId.OwnershipSummary);
    public ReadOnlySpan<IntrinsicBindingRow> IntrinsicBindings => GetTable<IntrinsicBindingRow>(TableId.IntrinsicBinding);
    public ReadOnlySpan<ConstExprTemplateRow> ConstExprTemplates => GetTable<ConstExprTemplateRow>(TableId.ConstExprTemplate);
    public ReadOnlySpan<MemberDispatchInfoRow> MemberDispatchInfos => GetTable<MemberDispatchInfoRow>(TableId.MemberDispatchInfo);
    public ReadOnlySpan<DefaultInitRow> DefaultInits => GetTable<DefaultInitRow>(TableId.DefaultInit);

    // ========================================================================
    // Sentinel-based O(1) child range helpers
    // ========================================================================

    public ReadOnlySpan<FieldDefRow> GetFieldsOfType(int typeRow)
    {
        var types = GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        return SliceRange(FieldDefs, types[typeRow].FirstField, types[typeRow + 1].FirstField);
    }

    public ReadOnlySpan<FuncDefRow> GetMethodsOfType(int typeRow)
    {
        var types = GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        return SliceRange(FuncDefs, types[typeRow].FirstMethod, types[typeRow + 1].FirstMethod);
    }

    public ReadOnlySpan<VariantDefRow> GetVariantsOfType(int typeRow)
    {
        var types = GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        return SliceRange(VariantDefs, types[typeRow].FirstVariant, types[typeRow + 1].FirstVariant);
    }

    public ReadOnlySpan<GenericParamDefRow> GetGenericParamsOfType(int typeRow)
    {
        var types = GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
        return SliceRange(GenericParamDefs, types[typeRow].FirstGenericParam, types[typeRow + 1].FirstGenericParam);
    }

    public ReadOnlySpan<ParamDefRow> GetParamsOfFunc(int funcRow)
    {
        var funcs = GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
        return SliceRange(ParamDefs, funcs[funcRow].FirstParam, funcs[funcRow + 1].FirstParam);
    }

    public ReadOnlySpan<GenericParamDefRow> GetGenericParamsOfFunc(int funcRow)
    {
        var funcs = GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
        return SliceRange(GenericParamDefs, funcs[funcRow].FirstGenericParam, funcs[funcRow + 1].FirstGenericParam);
    }

    public ReadOnlySpan<GenericParamDefRow> GetGenericParamsOfField(int fieldRow)
    {
        var fields = GetTableWithSentinel<FieldDefRow>(TableId.FieldDef);
        return SliceRange(GenericParamDefs, fields[fieldRow].FirstGenericParam, fields[fieldRow + 1].FirstGenericParam);
    }

    public ReadOnlySpan<GenericConstraintRow> GetGenericConstraintsOfParam(int genericParamRow)
    {
        var gps = GetTableWithSentinel<GenericParamDefRow>(TableId.GenericParamDef);
        return SliceRange(GenericConstraints, gps[genericParamRow].FirstConstraint, gps[genericParamRow + 1].FirstConstraint);
    }

    public ReadOnlySpan<FieldInstRow> GetFieldInstsOfTypeInst(int typeInstRow)
    {
        var insts = GetTableWithSentinel<TypeInstRow>(TableId.TypeInst);
        return SliceRange(FieldInsts, insts[typeInstRow].FirstFieldInst, insts[typeInstRow + 1].FirstFieldInst);
    }

    public ReadOnlySpan<FuncInstRow> GetMethodInstsOfTypeInst(int typeInstRow)
    {
        var insts = GetTableWithSentinel<TypeInstRow>(TableId.TypeInst);
        return SliceRange(FuncInsts, insts[typeInstRow].FirstMethodInst, insts[typeInstRow + 1].FirstMethodInst);
    }

    // ========================================================================
    // Binary-search helpers on sorted side tables
    // ========================================================================

    /// <summary>Returns all <c>[module: Attribute(...)]</c> entries (<c>Target = ModuleDef#0</c>).</summary>
    public ReadOnlySpan<CustomAttributeRow> GetModuleAttributes()
        => GetCustomAttributes(MetaToken.Make(TableId.ModuleDef, 0));

    public ReadOnlySpan<CustomAttributeRow> GetCustomAttributes(MetaToken target)
        => FindRangeByToken(CustomAttributes, target, static r => r.Target);

    public bool TryFindTypeLayout(MetaToken typeToken, out TypeLayoutRow layout)
        => TryFindByToken(TypeLayouts, typeToken, static r => r.TypeToken, out layout);

    public bool TryFindIntrinsic(MetaToken target, out IntrinsicBindingRow binding)
        => TryFindByToken(IntrinsicBindings, target, static r => r.Target, out binding);

    public bool TryFindDispatchInfo(MetaToken memberToken, out MemberDispatchInfoRow info)
        => TryFindByToken(MemberDispatchInfos, memberToken, static r => r.MemberToken, out info);

    public bool TryFindOwnershipSummary(MetaToken funcToken, out OwnershipSummaryRow summary)
        => TryFindByToken(OwnershipSummaries, funcToken, static r => r.FuncToken, out summary);

    public bool TryFindDefaultInit(MetaToken target, out DefaultInitRow init)
        => TryFindByToken(DefaultInits, target, static r => r.Target, out init);

    /// <summary>
    /// Interns this module's local <see cref="NamespaceRow"/> table into a host global namespace table in a single linear pass.
    /// </summary>
    public uint[] InternNamespaces(Func<uint, ReadOnlySpan<byte>, uint> internOrGet)
    {
        var ns = Namespaces;
        if (ns.IsEmpty)
            return [];

        var strings = Strings;
        var map = new uint[ns.Length];
        map[0] = 0;
        for (int i = 1; i < ns.Length; i++)
        {
            if (ns[i].ParentNs >= (uint)i)
                throw new InvalidDataException($"Namespace row {i} has non-topological ParentNs {ns[i].ParentNs}.");
            uint parentGlobal = map[ns[i].ParentNs];
            var seg = strings.GetUtf8(ns[i].NameStr);
            map[i] = internOrGet(parentGlobal, seg);
        }
        return map;
    }

    /// <summary>Resolves a <see cref="MetaToken"/> to a human-readable display name (when available).</summary>
    public string ResolveTokenName(MetaToken token)
    {
        if (token.IsNull)
            return "Null";
        var strs = Strings;
        uint row = token.Row;
        return token.Table switch
        {
            TableId.ModuleDef when row < ModuleDefs.Length => strs.GetString(ModuleDefs[(int)row].NameStr),
            TableId.ModuleRef when row < ModuleRefs.Length => strs.GetString(ModuleRefs[(int)row].CanonicalNameStr),
            TableId.Namespace => FormatNamespacePath(row),
            TableId.TypeDef when row < TypeDefs.Length => strs.GetString(TypeDefs[(int)row].NameStr),
            TableId.AttrDef when row < AttrDefs.Length => strs.GetString(AttrDefs[(int)row].NameStr),
            TableId.FuncDef when row < FuncDefs.Length => strs.GetString(FuncDefs[(int)row].NameStr),
            TableId.PropertyDef when row < PropertyDefs.Length => strs.GetString(PropertyDefs[(int)row].NameStr),
            TableId.FieldDef when row < FieldDefs.Length => strs.GetString(FieldDefs[(int)row].NameStr),
            TableId.ParamDef when row < ParamDefs.Length => strs.GetString(ParamDefs[(int)row].NameStr),
            TableId.GenericParamDef when row < GenericParamDefs.Length => strs.GetString(GenericParamDefs[(int)row].NameStr),
            TableId.VariantDef when row < VariantDefs.Length => strs.GetString(VariantDefs[(int)row].NameStr),
            TableId.AliasDef when row < AliasDefs.Length => strs.GetString(AliasDefs[(int)row].NameStr),
            TableId.ConstDef when row < ConstDefs.Length => strs.GetString(ConstDefs[(int)row].NameStr),
            TableId.GlobalDef when row < GlobalDefs.Length => strs.GetString(GlobalDefs[(int)row].NameStr),
            TableId.TypeRef when row < TypeRefs.Length => strs.GetString(TypeRefs[(int)row].NameStr),
            TableId.MemberRef when row < MemberRefs.Length => strs.GetString(MemberRefs[(int)row].NameStr),
            TableId.TypeInst when row < TypeInsts.Length && TypeInsts[(int)row].MangledNameStr != 0 => strs.GetString(TypeInsts[(int)row].MangledNameStr),
            TableId.FuncInst when row < FuncInsts.Length && FuncInsts[(int)row].MangledNameStr != 0 => strs.GetString(FuncInsts[(int)row].MangledNameStr),
            _ => token.ToNamedString()
        };
    }

    /// <summary>
    /// Resolves a <see cref="MetaToken"/> (including <c>TypeRef</c>, <c>MemberRef</c>, <c>TypeSpec</c>,
    /// <c>MethodSpec</c>, <c>FieldSpec</c>, and owner-qualified defs) into a human-readable
    /// <c>module#id::Namespace::Type::Member</c> symbol name for <c>.eil</c> output.
    /// </summary>
    public string ResolveDisplayToken(MetaToken token) => ResolveDisplayToken(token, depth: 0);

    private string FormatModulePrefix(MetaToken modToken)
    {
        var strs = Strings;
        if (modToken.Table == TableId.ModuleDef && modToken.Row < ModuleDefs.Length)
        {
            var md = ModuleDefs[(int)modToken.Row];
            string name = strs.GetString(md.NameStr);
            if (md.FingerprintGuid != 0 && md.FingerprintGuid < (uint)Guids.Count)
            {
                var bytes = Guids.GetBytes(md.FingerprintGuid);
                return $"{name}#{Convert.ToHexString(bytes[..4]).ToLowerInvariant()}";
            }
            return $"{name}#{modToken.Row}";
        }
        if (modToken.Table == TableId.ModuleRef && modToken.Row < ModuleRefs.Length)
        {
            var mr = ModuleRefs[(int)modToken.Row];
            string name = strs.GetString(mr.CanonicalNameStr);
            if (mr.FingerprintGuid != 0 && mr.FingerprintGuid < (uint)Guids.Count)
            {
                var bytes = Guids.GetBytes(mr.FingerprintGuid);
                return $"{name}#{Convert.ToHexString(bytes[..4]).ToLowerInvariant()}";
            }
            return $"{name}#{modToken.Row + 1}";
        }
        return modToken.ToNamedString();
    }

    private string CurrentModulePrefix()
        => ModuleDefs.Length > 0 ? FormatModulePrefix(MetaToken.Make(TableId.ModuleDef, 0)) : string.Empty;

    private string? FindNamespacePathForType(uint typeRow)
    {
        if (!HasTable(TableId.Namespace))
            return null;
        var ns = GetTableWithSentinel<NamespaceRow>(TableId.Namespace);
        for (int i = 0; i + 1 < ns.Length; i++)
        {
            if (typeRow >= ns[i].FirstType && typeRow < ns[i + 1].FirstType)
                return i == 0 ? null : FormatNamespacePath((uint)i).Replace(".", "::", StringComparison.Ordinal);
        }
        return null;
    }

    private string? FindNamespacePathForFunc(uint funcRow)
    {
        if (!HasTable(TableId.Namespace))
            return null;
        var ns = GetTableWithSentinel<NamespaceRow>(TableId.Namespace);
        for (int i = 0; i + 1 < ns.Length; i++)
        {
            if (funcRow >= ns[i].FirstFunc && funcRow < ns[i + 1].FirstFunc)
                return i == 0 ? null : FormatNamespacePath((uint)i).Replace(".", "::", StringComparison.Ordinal);
        }
        return null;
    }

    private static string JoinQualified(string? prefix, string name)
        => string.IsNullOrEmpty(prefix) ? name : (string.IsNullOrEmpty(name) ? prefix : $"{prefix}::{name}");

    private string ResolveDisplayToken(MetaToken token, int depth)
    {
        if (token.IsNull)
            return "Null";
        if (depth > 32)
            return token.ToNamedString();

        var strs = Strings;
        uint row = token.Row;
        switch (token.Table)
        {
            case TableId.ModuleDef when row < ModuleDefs.Length:
            case TableId.ModuleRef when row < ModuleRefs.Length:
                return FormatModulePrefix(token);
            case TableId.Namespace:
                return FormatNamespacePath(row).Replace(".", "::", StringComparison.Ordinal);
            case TableId.TypeDef when row < TypeDefs.Length:
            {
                var td = TypeDefs[(int)row];
                string name = strs.GetString(td.NameStr);
                if (td.Owner.Table is TableId.TypeDef or TableId.TypeRef or TableId.TypeSpec or TableId.TypeInst)
                    return JoinQualified(ResolveDisplayToken(td.Owner, depth + 1), name);
                string mod = CurrentModulePrefix();
                string? ns = FindNamespacePathForType(row);
                return JoinQualified(JoinQualified(mod, ns ?? string.Empty), name);
            }
            case TableId.TypeRef when row < TypeRefs.Length:
            {
                var tr = TypeRefs[(int)row];
                string name = strs.GetString(tr.NameStr);
                string ns = tr.NamespaceStr != 0 ? strs.GetString(tr.NamespaceStr).Replace(".", "::", StringComparison.Ordinal) : string.Empty;
                string scope = tr.ResolutionScope.Table is TableId.ModuleRef or TableId.ModuleDef
                    ? FormatModulePrefix(tr.ResolutionScope)
                    : string.Empty;
                return JoinQualified(JoinQualified(scope, ns), name);
            }
            case TableId.MemberRef when row < MemberRefs.Length:
            {
                var mr = MemberRefs[(int)row];
                string name = strs.GetString(mr.NameStr);
                if (mr.Parent.IsNull)
                    return name;
                return JoinQualified(ResolveDisplayToken(mr.Parent, depth + 1), name);
            }
            case TableId.FuncDef when row < FuncDefs.Length:
            {
                var fd = FuncDefs[(int)row];
                string name = strs.GetString(fd.NameStr);
                if (fd.Owner.Table is TableId.TypeDef or TableId.TypeRef or TableId.TypeSpec or TableId.TypeInst)
                    return JoinQualified(ResolveDisplayToken(fd.Owner, depth + 1), name);
                string mod = CurrentModulePrefix();
                string? ns = FindNamespacePathForFunc(row);
                return JoinQualified(JoinQualified(mod, ns ?? string.Empty), name);
            }
            case TableId.FieldDef when row < FieldDefs.Length:
                return strs.GetString(FieldDefs[(int)row].NameStr);
            case TableId.VariantDef when row < VariantDefs.Length:
            {
                string name = strs.GetString(VariantDefs[(int)row].NameStr);
                if (HasTable(TableId.TypeDef))
                {
                    var types = GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
                    for (int t = 0; t + 1 < types.Length; t++)
                    {
                        if (row >= types[t].FirstVariant && row < types[t + 1].FirstVariant)
                            return JoinQualified(ResolveDisplayToken(MetaToken.Make(TableId.TypeDef, (uint)t), depth + 1), name);
                    }
                }
                return name;
            }
            case TableId.ConstDef when row < ConstDefs.Length:
            {
                var cd = ConstDefs[(int)row];
                string name = strs.GetString(cd.NameStr);
                if (cd.Owner.Table is TableId.TypeDef or TableId.TypeRef or TableId.TypeSpec or TableId.TypeInst)
                    return JoinQualified(ResolveDisplayToken(cd.Owner, depth + 1), name);
                return JoinQualified(CurrentModulePrefix(), name);
            }
            case TableId.GlobalDef when row < GlobalDefs.Length:
                return JoinQualified(CurrentModulePrefix(), strs.GetString(GlobalDefs[(int)row].NameStr));
            case TableId.AttrDef when row < AttrDefs.Length:
                return strs.GetString(AttrDefs[(int)row].NameStr);
            case TableId.PropertyDef when row < PropertyDefs.Length:
                return strs.GetString(PropertyDefs[(int)row].NameStr);
            case TableId.ParamDef when row < ParamDefs.Length:
                return strs.GetString(ParamDefs[(int)row].NameStr);
            case TableId.GenericParamDef when row < GenericParamDefs.Length:
                return strs.GetString(GenericParamDefs[(int)row].NameStr);
            case TableId.AliasDef when row < AliasDefs.Length:
                return strs.GetString(AliasDefs[(int)row].NameStr);
            case TableId.TypeSpec when row < TypeSpecs.Length:
            {
                var blob = Blobs.GetBlob(TypeSpecs[(int)row].SignatureBlob);
                try
                {
                    return TypeSignatureFormatter.Format(blob, t => ResolveDisplayToken(t, depth + 1));
                }
                catch (InvalidDataException)
                {
                    return token.ToNamedString();
                }
            }
            case TableId.MethodSpec when row < MethodSpecs.Length:
            {
                var ms = MethodSpecs[(int)row];
                string methodName = ResolveDisplayToken(ms.MethodToken, depth + 1);
                if (ms.InstantiationBlob == 0)
                    return methodName;
                var blob = Blobs.GetBlob(ms.InstantiationBlob);
                try
                {
                    string args = TypeSignatureFormatter.FormatTypeArgList(blob, t => ResolveDisplayToken(t, depth + 1));
                    return string.IsNullOrEmpty(args) ? methodName : $"{methodName}<{args}>";
                }
                catch (InvalidDataException)
                {
                    return methodName;
                }
            }
            case TableId.ConstSpec when row < ConstSpecs.Length:
            {
                var cs = ConstSpecs[(int)row];
                string constName = ResolveDisplayToken(cs.ConstToken, depth + 1);
                if (cs.InstantiationBlob != 0)
                {
                    var blob = Blobs.GetBlob(cs.InstantiationBlob);
                    try
                    {
                        string args = TypeSignatureFormatter.FormatTypeArgList(blob, t => ResolveDisplayToken(t, depth + 1));
                        if (!string.IsNullOrEmpty(args))
                            constName = $"{constName}<{args}>";
                    }
                    catch (InvalidDataException) { }
                }
                return constName;
            }
            case TableId.FieldSpec when row < FieldSpecs.Length:
            {
                var fs = FieldSpecs[(int)row];
                string ownerName = fs.OwnerType.IsNull ? string.Empty : ResolveDisplayToken(fs.OwnerType, depth + 1);
                string fieldName = ResolveDisplayToken(fs.FieldOrGlobalToken, depth + 1);
                if (fs.InstantiationBlob != 0)
                {
                    var blob = Blobs.GetBlob(fs.InstantiationBlob);
                    try
                    {
                        string args = TypeSignatureFormatter.FormatTypeArgList(blob, t => ResolveDisplayToken(t, depth + 1));
                        if (!string.IsNullOrEmpty(args))
                            fieldName = $"{fieldName}<{args}>";
                    }
                    catch (InvalidDataException) { }
                }
                return JoinQualified(ownerName, fieldName);
            }
            case TableId.TypeInst when row < TypeInsts.Length && TypeInsts[(int)row].MangledNameStr != 0:
                return strs.GetString(TypeInsts[(int)row].MangledNameStr);
            case TableId.FuncInst when row < FuncInsts.Length && FuncInsts[(int)row].MangledNameStr != 0:
                return strs.GetString(FuncInsts[(int)row].MangledNameStr);
            default:
                return token.ToNamedString();
        }
    }

    public string FormatNamespacePath(uint nsRow)
    {
        var ns = Namespaces;
        if (ns.IsEmpty || nsRow >= (uint)ns.Length)
            return $"Namespace#{nsRow}";
        if (nsRow == 0)
            return "<global>";

        var strs = Strings;
        var parts = new List<string>();
        uint cur = nsRow;
        int guard = 0;
        while (cur != 0 && cur < (uint)ns.Length && guard++ < 64)
        {
            parts.Add(strs.GetString(ns[(int)cur].NameStr));
            cur = ns[(int)cur].ParentNs;
        }
        parts.Reverse();
        return string.Join('.', parts);
    }

    /// <summary>Validates sentinel monotonicity, sorted-key invariants, and namespace topology. Returns human-readable error strings.</summary>
    public List<string> Validate()
    {
        var errors = new List<string>();

        // Namespace parent-before-child ordering
        var ns = Namespaces;
        for (int i = 1; i < ns.Length; i++)
        {
            if (ns[i].ParentNs >= (uint)i)
                errors.Add($"Namespace[{i}] ParentNs={ns[i].ParentNs} violates parent-before-child invariant.");
        }

        // Sentinel monotonicity checks
        CheckMonotonic(errors, "Namespace.FirstType", GetTableWithSentinel<NamespaceRow>(TableId.Namespace), static r => r.FirstType, (uint)TypeDefs.Length);
        CheckMonotonic(errors, "Namespace.FirstFunc", GetTableWithSentinel<NamespaceRow>(TableId.Namespace), static r => r.FirstFunc, (uint)FuncDefs.Length);
        CheckMonotonic(errors, "TypeDef.FirstGenericParam", GetTableWithSentinel<TypeDefRow>(TableId.TypeDef), static r => r.FirstGenericParam, (uint)GenericParamDefs.Length);
        CheckMonotonic(errors, "TypeDef.FirstField", GetTableWithSentinel<TypeDefRow>(TableId.TypeDef), static r => r.FirstField, (uint)FieldDefs.Length);
        CheckMonotonic(errors, "TypeDef.FirstMethod", GetTableWithSentinel<TypeDefRow>(TableId.TypeDef), static r => r.FirstMethod, (uint)FuncDefs.Length);
        CheckMonotonic(errors, "TypeDef.FirstVariant", GetTableWithSentinel<TypeDefRow>(TableId.TypeDef), static r => r.FirstVariant, (uint)VariantDefs.Length);
        CheckMonotonic(errors, "FuncDef.FirstGenericParam", GetTableWithSentinel<FuncDefRow>(TableId.FuncDef), static r => r.FirstGenericParam, (uint)GenericParamDefs.Length);
        CheckMonotonic(errors, "FuncDef.FirstParam", GetTableWithSentinel<FuncDefRow>(TableId.FuncDef), static r => r.FirstParam, (uint)ParamDefs.Length);
        CheckMonotonic(errors, "FieldDef.FirstGenericParam", GetTableWithSentinel<FieldDefRow>(TableId.FieldDef), static r => r.FirstGenericParam, (uint)GenericParamDefs.Length);
        CheckMonotonic(errors, "TypeInst.FirstFieldInst", GetTableWithSentinel<TypeInstRow>(TableId.TypeInst), static r => r.FirstFieldInst, (uint)FieldInsts.Length);
        CheckMonotonic(errors, "TypeInst.FirstMethodInst", GetTableWithSentinel<TypeInstRow>(TableId.TypeInst), static r => r.FirstMethodInst, (uint)FuncInsts.Length);

        // Sorted side-table checks
        CheckSorted(errors, "BaseClause", BaseClauses, static r => r.Owner);
        CheckSorted(errors, "GenericConstraint", GenericConstraints, static r => r.Owner);
        CheckSorted(errors, "CustomAttribute", CustomAttributes, static r => r.Target);
        CheckSorted(errors, "LinearizedBase", LinearizedBases, static r => r.TypeToken);
        CheckSorted(errors, "TypeLayout", TypeLayouts, static r => r.TypeToken);
        CheckSorted(errors, "FieldLayout", FieldLayouts, static r => r.FieldToken);
        CheckSorted(errors, "OwnershipSummary", OwnershipSummaries, static r => r.FuncToken);
        CheckSorted(errors, "IntrinsicBinding", IntrinsicBindings, static r => r.Target);
        CheckSorted(errors, "ConstExprTemplate", ConstExprTemplates, static r => r.OwnerToken);
        CheckSorted(errors, "MemberDispatchInfo", MemberDispatchInfos, static r => r.MemberToken);
        CheckSorted(errors, "DefaultInit", DefaultInits, static r => r.Target);

        // Validate ContentHash over payload area
        int payloadStart = EishoFormat.AlignUp(96 + directory.Length * 16 + sections.Length * 24, EishoFormat.SectionAlignment);
        Span<byte> computed = stackalloc byte[16];
        EishoFormat.ComputeContentHash128(memory.Span[payloadStart..], computed);
        ulong lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(computed[..8]);
        ulong hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(computed[8..16]);
        if (lo != Header.ContentHashLo || hi != Header.ContentHashHi)
            errors.Add("ContentHash mismatch against payload bytes.");

        return errors;
    }

    private static void CheckMonotonic<T>(List<string> errors, string name, ReadOnlySpan<T> rowsWithSentinel, Func<T, uint> selector, uint maxCount)
        where T : unmanaged
    {
        if (rowsWithSentinel.Length < 2)
            return;
        uint prev = 0;
        for (int i = 0; i < rowsWithSentinel.Length; i++)
        {
            uint cur = selector(rowsWithSentinel[i]);
            if (cur < prev)
                errors.Add($"{name}[{i}]={cur} decreased below previous value {prev}.");
            if (cur > maxCount)
                errors.Add($"{name}[{i}]={cur} exceeds target table count {maxCount}.");
            prev = cur;
        }
    }

    private static void CheckSorted<T>(List<string> errors, string name, ReadOnlySpan<T> rows, Func<T, MetaToken> keySelector)
        where T : unmanaged
    {
        for (int i = 1; i < rows.Length; i++)
        {
            if (keySelector(rows[i]).Raw < keySelector(rows[i - 1]).Raw)
                errors.Add($"{name}[{i}] key {keySelector(rows[i])} is out of sort order after {keySelector(rows[i - 1])}.");
        }
    }

    private static ReadOnlySpan<T> SliceRange<T>(ReadOnlySpan<T> table, uint start, uint end) where T : unmanaged
    {
        if (end < start || end > (uint)table.Length)
            throw new InvalidDataException($"Invalid sentinel range [{start}..{end}) for table length {table.Length}.");
        return table.Slice((int)start, (int)(end - start));
    }

    private static bool TryFindByToken<T>(ReadOnlySpan<T> rows, MetaToken key, Func<T, MetaToken> keySelector, out T match)
        where T : unmanaged
    {
        int lo = 0, hi = rows.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            uint midKey = keySelector(rows[mid]).Raw;
            if (midKey == key.Raw)
            {
                match = rows[mid];
                return true;
            }
            if (midKey < key.Raw) lo = mid + 1;
            else hi = mid - 1;
        }
        match = default;
        return false;
    }

    private static ReadOnlySpan<T> FindRangeByToken<T>(ReadOnlySpan<T> rows, MetaToken key, Func<T, MetaToken> keySelector)
        where T : unmanaged
    {
        int lo = 0, hi = rows.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (keySelector(rows[mid]).Raw < key.Raw) lo = mid + 1;
            else hi = mid;
        }
        int start = lo;
        hi = rows.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (keySelector(rows[mid]).Raw <= key.Raw) lo = mid + 1;
            else hi = mid;
        }
        return rows.Slice(start, lo - start);
    }
}

