using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using EishoCodec.Container;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;

namespace EishoCodec;

/// <summary>
/// High-level builder for constructing and serializing Eisho <c>.eim</c> (unified metadata + IL),
/// human-readable <c>.eil</c>, <c>.eiext</c>, and <c>.eipdb</c> artifacts.
/// </summary>
public sealed class EishoBuilder
{
    // Heaps
    public StringHeapBuilder Strings { get; } = new();
    public StringHeapBuilder UserStrings { get; } = new();
    public BlobHeapBuilder Blobs { get; } = new();
    public GuidHeapBuilder Guids { get; } = new();
    public DataHeapBuilder Data { get; } = new();
    public IlStreamBuilder Il { get; } = new();

    // Tier 1 — Core Source-of-Truth
    public MetadataTableBuilder<ModuleDefRow> ModuleDefs { get; } = new(TableId.ModuleDef);
    public MetadataTableBuilder<ModuleRefRow> ModuleRefs { get; } = new(TableId.ModuleRef);
    public MetadataTableBuilder<NamespaceRow> Namespaces { get; } = new(TableId.Namespace, usesSentinel: true);
    public MetadataTableBuilder<ExportedTypeRow> ExportedTypes { get; } = new(TableId.ExportedType);
    public MetadataTableBuilder<TypeDefRow> TypeDefs { get; } = new(TableId.TypeDef, usesSentinel: true);
    public MetadataTableBuilder<AttrDefRow> AttrDefs { get; } = new(TableId.AttrDef, usesSentinel: true);
    public MetadataTableBuilder<FuncDefRow> FuncDefs { get; } = new(TableId.FuncDef, usesSentinel: true);
    public MetadataTableBuilder<PropertyDefRow> PropertyDefs { get; } = new(TableId.PropertyDef);
    public MetadataTableBuilder<FieldDefRow> FieldDefs { get; } = new(TableId.FieldDef, usesSentinel: true);
    public MetadataTableBuilder<ParamDefRow> ParamDefs { get; } = new(TableId.ParamDef);
    public MetadataTableBuilder<GenericParamDefRow> GenericParamDefs { get; } = new(TableId.GenericParamDef);
    public MetadataTableBuilder<VariantDefRow> VariantDefs { get; } = new(TableId.VariantDef);
    public MetadataTableBuilder<AliasDefRow> AliasDefs { get; } = new(TableId.AliasDef, usesSentinel: true);
    public MetadataTableBuilder<ConstDefRow> ConstDefs { get; } = new(TableId.ConstDef);
    public MetadataTableBuilder<GlobalDefRow> GlobalDefs { get; } = new(TableId.GlobalDef, usesSentinel: true);
    public MetadataTableBuilder<ExtensionDefRow> ExtensionDefs { get; } = new(TableId.ExtensionDef, usesSentinel: true);
    public MetadataTableBuilder<BaseClauseRow> BaseClauses { get; } = new(TableId.BaseClause, sortedByKey: true);
    public MetadataTableBuilder<TraitConformanceRow> TraitConformances { get; } = new(TableId.TraitConformance, usesSentinel: true);
    public MetadataTableBuilder<ConformanceMemberMapRow> ConformanceMemberMaps { get; } = new(TableId.ConformanceMemberMap);
    public MetadataTableBuilder<GenericConstraintRow> GenericConstraints { get; } = new(TableId.GenericConstraint, sortedByKey: true);
    public MetadataTableBuilder<TypeRefRow> TypeRefs { get; } = new(TableId.TypeRef);
    public MetadataTableBuilder<MemberRefRow> MemberRefs { get; } = new(TableId.MemberRef);
    public MetadataTableBuilder<TypeSpecRow> TypeSpecs { get; } = new(TableId.TypeSpec);
    public MetadataTableBuilder<MethodSpecRow> MethodSpecs { get; } = new(TableId.MethodSpec);
    public MetadataTableBuilder<FieldSpecRow> FieldSpecs { get; } = new(TableId.FieldSpec);
    public MetadataTableBuilder<ConstSpecRow> ConstSpecs { get; } = new(TableId.ConstSpec);
    public MetadataTableBuilder<ExternImportRow> ExternImports { get; } = new(TableId.ExternImport);
    public MetadataTableBuilder<CustomAttributeRow> CustomAttributes { get; } = new(TableId.CustomAttribute, sortedByKey: true);
    public MetadataTableBuilder<ConstValueRow> ConstValues { get; } = new(TableId.ConstValue);
    public MetadataTableBuilder<ModuleDirectiveRow> ModuleDirectives { get; } = new(TableId.ModuleDirective);
    public MetadataTableBuilder<FunctionBodyRow> FunctionBodies { get; } = new(TableId.FunctionBody);
    public MetadataTableBuilder<LocalVarDefRow> LocalVarDefs { get; } = new(TableId.LocalVarDef);
    public MetadataTableBuilder<ExceptionClauseRow> ExceptionClauses { get; } = new(TableId.ExceptionClause);

    // Tier 2 — Monomorphization Outputs
    public MetadataTableBuilder<TypeInstRow> TypeInsts { get; } = new(TableId.TypeInst, usesSentinel: true);
    public MetadataTableBuilder<FuncInstRow> FuncInsts { get; } = new(TableId.FuncInst);
    public MetadataTableBuilder<FieldInstRow> FieldInsts { get; } = new(TableId.FieldInst);
    public MetadataTableBuilder<GlobalInstRow> GlobalInsts { get; } = new(TableId.GlobalInst);

    // Tier 3 — Precomputed Accelerators
    public MetadataTableBuilder<NamespaceIndexRow> NamespaceIndices { get; } = new(TableId.NamespaceIndex, sortedByKey: true);
    public MetadataTableBuilder<LinearizedBaseRow> LinearizedBases { get; } = new(TableId.LinearizedBase, sortedByKey: true);
    public MetadataTableBuilder<TypeLayoutRow> TypeLayouts { get; } = new(TableId.TypeLayout, sortedByKey: true);
    public MetadataTableBuilder<FieldLayoutRow> FieldLayouts { get; } = new(TableId.FieldLayout, sortedByKey: true);
    public MetadataTableBuilder<VTableLayoutRow> VTableLayouts { get; } = new(TableId.VTableLayout, sortedByKey: true);
    public MetadataTableBuilder<OwnershipSummaryRow> OwnershipSummaries { get; } = new(TableId.OwnershipSummary, sortedByKey: true);

    // Tier 4 — Sparse Side Tables
    public MetadataTableBuilder<IntrinsicBindingRow> IntrinsicBindings { get; } = new(TableId.IntrinsicBinding, sortedByKey: true);
    public MetadataTableBuilder<ConstExprTemplateRow> ConstExprTemplates { get; } = new(TableId.ConstExprTemplate, sortedByKey: true);
    public MetadataTableBuilder<MemberDispatchInfoRow> MemberDispatchInfos { get; } = new(TableId.MemberDispatchInfo, sortedByKey: true);
    public MetadataTableBuilder<DefaultInitRow> DefaultInits { get; } = new(TableId.DefaultInit, sortedByKey: true);

    // Debug Tables
    public MetadataTableBuilder<SourceFileRow> SourceFiles { get; } = new(TableId.SourceFile);
    public MetadataTableBuilder<SourceSpanRow> SourceSpans { get; } = new(TableId.SourceSpan, sortedByKey: true);
    public MetadataTableBuilder<SequencePointRow> SequencePoints { get; } = new(TableId.SequencePoint);
    public MetadataTableBuilder<LocalScopeRow> LocalScopes { get; } = new(TableId.LocalScope);

    /// <summary>Sorts all key-sorted side tables according to the specification invariants.</summary>
    public void SortKeyedTables()
    {
        BaseClauses.Sort(static (a, b) => a.Owner.CompareTo(b.Owner));
        GenericConstraints.Sort(static (a, b) => a.Owner.CompareTo(b.Owner));
        CustomAttributes.Sort(static (a, b) => a.Target.CompareTo(b.Target));
        NamespaceIndices.Sort(static (a, b) =>
        {
            int cmp = a.NamespaceRow.CompareTo(b.NamespaceRow);
            return cmp != 0 ? cmp : a.NameStr.CompareTo(b.NameStr);
        });
        LinearizedBases.Sort(static (a, b) => a.TypeToken.CompareTo(b.TypeToken));
        TypeLayouts.Sort(static (a, b) => a.TypeToken.CompareTo(b.TypeToken));
        FieldLayouts.Sort(static (a, b) => a.FieldToken.CompareTo(b.FieldToken));
        VTableLayouts.Sort(static (a, b) =>
        {
            int cmp = a.OwnerType.CompareTo(b.OwnerType);
            return cmp != 0 ? cmp : a.TraitToken.CompareTo(b.TraitToken);
        });
        OwnershipSummaries.Sort(static (a, b) => a.FuncToken.CompareTo(b.FuncToken));
        IntrinsicBindings.Sort(static (a, b) => a.Target.CompareTo(b.Target));
        ConstExprTemplates.Sort(static (a, b) => a.OwnerToken.CompareTo(b.OwnerToken));
        MemberDispatchInfos.Sort(static (a, b) => a.MemberToken.CompareTo(b.MemberToken));
        DefaultInits.Sort(static (a, b) => a.Target.CompareTo(b.Target));
        SourceSpans.Sort(static (a, b) => a.Target.CompareTo(b.Target));
    }

    /// <summary>Serializes a standalone <c>.eim</c> metadata image honoring <paramref name="options"/>.</summary>
    public byte[] BuildMetadata(EishoEmitOptions? options = null, bool autoSortKeyedTables = true)
    {
        options ??= EishoEmitOptions.Portable;
        if (autoSortKeyedTables)
            SortKeyedTables();

        var entries = new List<(TableId Id, uint RowCount, ushort Stride, TableDirFlags Flags, byte[] Bytes)>();
        void TryAdd<T>(MetadataTableBuilder<T> table, bool include = true) where T : unmanaged
        {
            if (!include || table.Count == 0)
                return;
            entries.Add((table.TableId, (uint)table.Count, (ushort)table.RowStride, table.BuildFlags(), table.ToBytes()));
        }

        // Tier 1
        TryAdd(ModuleDefs);
        TryAdd(ModuleRefs);
        TryAdd(Namespaces);
        TryAdd(ExportedTypes);
        TryAdd(TypeDefs);
        TryAdd(AttrDefs);
        TryAdd(FuncDefs);
        TryAdd(PropertyDefs);
        TryAdd(FieldDefs);
        TryAdd(ParamDefs);
        TryAdd(GenericParamDefs);
        TryAdd(VariantDefs);
        TryAdd(AliasDefs);
        TryAdd(ConstDefs);
        TryAdd(GlobalDefs);
        TryAdd(ExtensionDefs);
        TryAdd(BaseClauses);
        TryAdd(TraitConformances);
        TryAdd(ConformanceMemberMaps);
        TryAdd(GenericConstraints);
        TryAdd(TypeRefs);
        TryAdd(MemberRefs);
        TryAdd(TypeSpecs);
        TryAdd(MethodSpecs);
        TryAdd(FieldSpecs);
        TryAdd(ConstSpecs);
        TryAdd(ExternImports);
        TryAdd(CustomAttributes, options.Attributes != EishoAttributeScope.None);
        TryAdd(ConstValues, options.ConstValues != EishoFilterScope.None);
        TryAdd(ModuleDirectives);
        TryAdd(FunctionBodies);
        TryAdd(LocalVarDefs);
        TryAdd(ExceptionClauses);

        // Tier 2
        bool includeMono = options.Monomorphs != EishoFilterScope.None;
        TryAdd(TypeInsts, includeMono);
        TryAdd(FuncInsts, includeMono);
        TryAdd(FieldInsts, includeMono);
        TryAdd(GlobalInsts, includeMono);

        // Tier 3
        TryAdd(NamespaceIndices, options.IncludeNamespaceIndex);
        TryAdd(LinearizedBases, options.IncludeLinearizedBases);
        TryAdd(TypeLayouts, options.IncludeTypeLayouts);
        TryAdd(FieldLayouts, options.IncludeFieldLayouts);
        TryAdd(VTableLayouts, options.IncludeVTables);
        TryAdd(OwnershipSummaries, options.IncludeOwnershipSummaries);

        // Tier 4
        TryAdd(IntrinsicBindings, options.IncludeIntrinsics);
        TryAdd(ConstExprTemplates, options.OpenGenerics != EishoFilterScope.None);
        TryAdd(MemberDispatchInfos);
        TryAdd(DefaultInits);

        // Ensure canonical ascending TableId order for PopCount directory lookup.
        entries.Sort(static (a, b) => a.Id.CompareTo(b.Id));

        TableMask256 mask = default;
        foreach (var e in entries)
            mask.Set(e.Id);

        byte[] strBytes = Strings.ToBytes();
        byte[] usBytes = UserStrings.ToBytes();
        byte[] blobBytes = Blobs.ToBytes();
        byte[] guidBytes = Guids.ToBytes();
        byte[] dataBytes = Data.ToBytes();
        var (ilBytes, _) = Il.Build(options.OpenGenerics != EishoFilterScope.None);
        bool hasIlSection = ilBytes.Length > 0;

        int headerSize = 96;
        int dirSize = entries.Count * 16;
        int secCount = hasIlSection ? 6 : 5; // STR, US, BLOB, GUID, DATA [, IL]
        int secDirSize = secCount * 24;
        int cursor = EishoFormat.AlignUp(headerSize + dirSize + secDirSize, EishoFormat.SectionAlignment);

        var dirEntries = new TableDirectoryEntry[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment);
            dirEntries[i] = new TableDirectoryEntry
            {
                FileOffset = (uint)cursor,
                RowCount = entries[i].RowCount,
                RowStride = entries[i].Stride,
                Flags = entries[i].Flags,
                ByteLength = (uint)entries[i].Bytes.Length
            };
            cursor += entries[i].Bytes.Length;
        }

        uint strOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
        cursor += strBytes.Length;
        uint usOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
        cursor += usBytes.Length;
        uint blobOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
        cursor += blobBytes.Length;
        uint guidOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
        cursor += guidBytes.Length;
        uint dataOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
        cursor += dataBytes.Length;
        uint ilOff = 0;
        if (hasIlSection)
        {
            ilOff = (uint)(cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment));
            cursor += ilBytes.Length;
        }

        int totalSize = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment);
        var output = new byte[totalSize];

        var hdrFlags = MetaHeaderFlags.None;
        if (options.Deterministic) hdrFlags |= MetaHeaderFlags.Deterministic;
        if (includeMono && (TypeInsts.Count > 0 || FuncInsts.Count > 0 || FieldInsts.Count > 0 || GlobalInsts.Count > 0))
            hdrFlags |= MetaHeaderFlags.HasMonomorphs;
        if (mask.IsSet(TableId.NamespaceIndex) || mask.IsSet(TableId.LinearizedBase) || mask.IsSet(TableId.VTableLayout))
            hdrFlags |= MetaHeaderFlags.HasAccelerators;
        if (mask.IsSet(TableId.TypeLayout) || mask.IsSet(TableId.FieldLayout))
            hdrFlags |= MetaHeaderFlags.HasLayouts;
        if (mask.IsSet(TableId.OwnershipSummary))
            hdrFlags |= MetaHeaderFlags.HasOwnership;
        if (options.OpenGenerics != EishoFilterScope.None && Il.OpenGenericLength > 0)
            hdrFlags |= MetaHeaderFlags.HasOpenGenericIl;
        if (ModuleDefs.Count > 0 && ModuleDefs[0].Flags.HasFlag(ModuleDefFlags.IsPortable))
            hdrFlags |= MetaHeaderFlags.IsPortable;

        // Write tables and heaps first so ContentHash covers payload bytes deterministically.
        for (int i = 0; i < entries.Count; i++)
            entries[i].Bytes.CopyTo(output, (int)dirEntries[i].FileOffset);

        strBytes.CopyTo(output, (int)strOff);
        usBytes.CopyTo(output, (int)usOff);
        blobBytes.CopyTo(output, (int)blobOff);
        guidBytes.CopyTo(output, (int)guidOff);
        dataBytes.CopyTo(output, (int)dataOff);
        if (hasIlSection)
            ilBytes.CopyTo(output, (int)ilOff);

        Span<byte> hash16 = stackalloc byte[16];
        int payloadStart = EishoFormat.AlignUp(headerSize + dirSize + secDirSize, EishoFormat.SectionAlignment);
        EishoFormat.ComputeContentHash128(output.AsSpan(payloadStart), hash16);

        var header = new MetaFileHeader
        {
            Magic = EishoFormat.MetaMagic,
            MajorVersion = EishoFormat.MajorVersion,
            MinorVersion = EishoFormat.MinorVersion,
            Flags = hdrFlags,
            TableCount = (uint)entries.Count,
            ValidTablesMask = mask,
            TotalSize = (ulong)totalSize,
            SectionCount = (uint)secCount,
            HeaderCrc32 = 0,
            ContentHashLo = BinaryPrimitives.ReadUInt64LittleEndian(hash16[..8]),
            ContentHashHi = BinaryPrimitives.ReadUInt64LittleEndian(hash16[8..16]),
            StringHeapOffset = strOff,
            UserStringHeapOffset = usOff,
            BlobHeapOffset = blobOff,
            Reserved = 0
        };

        MemoryMarshal.Write(output.AsSpan(0, headerSize), in header);
        dirEntries.AsSpan().CopyTo(MemoryMarshal.Cast<byte, TableDirectoryEntry>(output.AsSpan(headerSize, dirSize)));

        var secDescs = MemoryMarshal.Cast<byte, SectionDescriptor>(output.AsSpan(headerSize + dirSize, secDirSize));
        secDescs[0] = new SectionDescriptor { FourCc = EishoFormat.SectionStrings, Flags = SectionFlags.Required | SectionFlags.AllocReadOnly, FileOffset = strOff, ByteLength = (ulong)strBytes.Length };
        secDescs[1] = new SectionDescriptor { FourCc = EishoFormat.SectionUserStrings, Flags = SectionFlags.Required | SectionFlags.AllocReadOnly, FileOffset = usOff, ByteLength = (ulong)usBytes.Length };
        secDescs[2] = new SectionDescriptor { FourCc = EishoFormat.SectionBlobs, Flags = SectionFlags.Required | SectionFlags.AllocReadOnly, FileOffset = blobOff, ByteLength = (ulong)blobBytes.Length };
        secDescs[3] = new SectionDescriptor { FourCc = EishoFormat.SectionGuids, Flags = SectionFlags.Required | SectionFlags.AllocReadOnly, FileOffset = guidOff, ByteLength = (ulong)guidBytes.Length };
        secDescs[4] = new SectionDescriptor { FourCc = EishoFormat.SectionData, Flags = SectionFlags.AllocReadOnly, FileOffset = dataOff, ByteLength = (ulong)dataBytes.Length };
        if (hasIlSection)
            secDescs[5] = new SectionDescriptor { FourCc = EishoFormat.SectionIl, Flags = SectionFlags.Required | SectionFlags.AllocReadOnly | SectionFlags.Portable, FileOffset = ilOff, ByteLength = (ulong)ilBytes.Length };

        uint crc = ComputeMetaHeaderCrc(output.AsSpan(0, headerSize + dirSize + secDirSize));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(60, 4), crc);
        return output;
    }

    /// <summary>Formats the module's EIL function bodies into human-readable <c>.eil</c> text.</summary>
    public string BuildIlText(bool includeOpenGeneric = true, bool rawTokens = false)
    {
        byte[] eim = BuildMetadata(new EishoEmitOptions
        {
            OpenGenerics = includeOpenGeneric ? EishoFilterScope.All : EishoFilterScope.None,
            Monomorphs = EishoFilterScope.All,
            Attributes = EishoAttributeScope.All,
            ConstValues = EishoFilterScope.All,
            IncludeIntrinsics = true,
            IncludeParamNames = true
        });
        var scopes = new List<LocalScopeRow>(LocalScopes.Count);
        for (int i = 0; i < LocalScopes.Count; i++)
            scopes.Add(LocalScopes[i]);
        return FormatIlText(new EishoReader(eim, verifyCrc: false), rawTokens, scopes);
    }

    /// <summary>Formats the <c>#IL</c> section of an <see cref="EishoReader"/> (<c>.eim</c>) into human-readable <c>.eil</c> text.</summary>
    public static string FormatIlText(EishoReader reader, bool rawTokens = false, IReadOnlyList<LocalScopeRow>? localScopes = null)
    {
        var sb = new StringBuilder();
        string modName = reader.ModuleDefs.Length > 0 ? reader.Strings.GetString(reader.ModuleDefs[0].NameStr) : "Module";
        sb.AppendLine($"; Eisho IL (.eil) — module {modName}");
        sb.AppendLine();

        var ilBytes = reader.Il;
        if (ilBytes.IsEmpty)
            return sb.ToString();

        Dictionary<uint, LocalScopeRow>? scopesByBody = null;
        if (localScopes is { Count: > 0 })
        {
            scopesByBody = new Dictionary<uint, LocalScopeRow>(localScopes.Count);
            for (int i = 0; i < localScopes.Count; i++)
                scopesByBody[localScopes[i].FuncBodyRow] = localScopes[i];
        }

        if (reader.HasTable(TableId.FuncDef) && reader.HasTable(TableId.FunctionBody))
        {
            var funcs = reader.FuncDefs;
            var bodies = reader.FunctionBodies;
            for (int i = 0; i < funcs.Length; i++)
            {
                var fd = funcs[i];
                if (fd.BodyRow == EishoFormat.NoneIndex || fd.BodyRow >= bodies.Length)
                    continue;
                var fb = bodies[(int)fd.BodyRow];
                if (fb.IlLength == 0 || fb.IlOffset + fb.IlLength > (ulong)ilBytes.Length)
                    continue;
                var body = EilReader.Decode(ilBytes.Slice((int)fb.IlOffset, (int)fb.IlLength));
                string fnName = rawTokens
                    ? reader.Strings.GetString(fd.NameStr)
                    : reader.ResolveDisplayToken(MetaToken.Make(TableId.FuncDef, (uint)i));

                string?[]? varNames = null;
                string?[]? varTypes = null;
                string? returnType = null;
                if (!rawTokens)
                {
                    var pSpan = reader.HasTable(TableId.ParamDef) ? reader.GetParamsOfFunc(i) : ReadOnlySpan<ParamDefRow>.Empty;
                    uint[] localOffsets = scopesByBody is not null && scopesByBody.TryGetValue(fd.BodyRow, out var scope) && scope.NamesBlob != 0
                        ? EilLocalNamesCodec.Decode(reader.Blobs.GetBlob(scope.NamesBlob))
                        : [];
                    var lvSpan = reader.HasTable(TableId.LocalVarDef) ? reader.LocalVarDefs : ReadOnlySpan<LocalVarDefRow>.Empty;
                    if (!pSpan.IsEmpty || localOffsets.Length > 0)
                    {
                        varNames = new string?[body.Header.NamedVarCount];
                        int pCount = Math.Min(pSpan.Length, Math.Min((int)body.Header.ParamCount, varNames.Length));
                        for (int p = 0; p < pCount; p++)
                        {
                            if (pSpan[p].NameStr != 0)
                                varNames[p] = reader.Strings.GetString(pSpan[p].NameStr);
                        }
                        for (int l = 0; l < localOffsets.Length; l++)
                        {
                            int slot = body.Header.ParamCount + l;
                            if (slot < varNames.Length && localOffsets[l] != 0)
                                varNames[slot] = reader.Strings.GetString(localOffsets[l]);
                        }
                    }

                    if (!pSpan.IsEmpty || (!lvSpan.IsEmpty && fb.FirstLocalVar != EishoFormat.NoneIndex))
                    {
                        varTypes = new string?[body.Header.NamedVarCount];
                        int pCount = Math.Min(pSpan.Length, Math.Min((int)body.Header.ParamCount, varTypes.Length));
                        for (int p = 0; p < pCount; p++)
                        {
                            if (pSpan[p].TypeBlob != 0)
                            {
                                try { varTypes[p] = TypeSignatureFormatter.Format(reader.Blobs.GetBlob(pSpan[p].TypeBlob), reader.ResolveDisplayToken); }
                                catch (System.IO.InvalidDataException) { }
                            }
                        }
                        if (!lvSpan.IsEmpty && fb.FirstLocalVar != EishoFormat.NoneIndex)
                        {
                            int localCount = body.Header.NamedVarCount - body.Header.ParamCount;
                            for (int l = 0; l < localCount; l++)
                            {
                                int lvIdx = (int)fb.FirstLocalVar + l;
                                if (lvIdx < 0 || lvIdx >= lvSpan.Length) break;
                                if (lvSpan[lvIdx].TypeBlob != 0)
                                {
                                    try { varTypes[body.Header.ParamCount + l] = TypeSignatureFormatter.Format(reader.Blobs.GetBlob(lvSpan[lvIdx].TypeBlob), reader.ResolveDisplayToken); }
                                    catch (System.IO.InvalidDataException) { }
                                }
                            }
                        }
                    }

                    if (fd.SignatureBlob != 0)
                        returnType = TypeSignatureFormatter.FormatFunctionReturnType(reader.Blobs.GetBlob(fd.SignatureBlob), reader.ResolveDisplayToken);
                }

                sb.Append(EilTextFormatter.FormatBody(body, fnName, reader.ResolveDisplayToken, off => reader.UserStrings.GetString(off), rawTokens, varNames, varTypes, returnType));
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    /// <summary>Serializes a standalone <c>.eipdb</c> debug container with debug tables and string heap.</summary>
    public byte[] BuildDebug(EishoDebugLevel level = EishoDebugLevel.Full)
    {
        if (level == EishoDebugLevel.None)
            return [];

        var builder = new EishoBuilder();
        for (int i = 0; i < SourceFiles.Count; i++) builder.SourceFiles.Add(SourceFiles[i]);
        for (int i = 0; i < SourceSpans.Count; i++) builder.SourceSpans.Add(SourceSpans[i]);
        for (int i = 0; i < SequencePoints.Count; i++) builder.SequencePoints.Add(SequencePoints[i]);
        if (level == EishoDebugLevel.Full)
        {
            for (int i = 0; i < LocalScopes.Count; i++) builder.LocalScopes.Add(LocalScopes[i]);
        }

        // Reuse string/blob/guid heaps so debug paths and local names resolve cleanly.
        var strData = Strings.ToBytes();
        var blobData = Blobs.ToBytes();
        var guidData = Guids.ToBytes();
        builder.SourceSpans.Sort(static (a, b) => a.Target.CompareTo(b.Target));

        var cb = new ContainerBuilder(EishoFormat.DebugMagic, BundleFlags.Deterministic);
        if (builder.SourceFiles.Count > 0) cb.AddSection(EishoFormat.FourCc("SRCF"u8), SectionFlags.Strippable, builder.SourceFiles.ToBytes());
        if (builder.SourceSpans.Count > 0) cb.AddSection(EishoFormat.FourCc("SPNS"u8), SectionFlags.Strippable, builder.SourceSpans.ToBytes());
        if (builder.SequencePoints.Count > 0) cb.AddSection(EishoFormat.FourCc("SQPT"u8), SectionFlags.Strippable, builder.SequencePoints.ToBytes());
        if (builder.LocalScopes.Count > 0) cb.AddSection(EishoFormat.FourCc("LSCP"u8), SectionFlags.Strippable, builder.LocalScopes.ToBytes());
        cb.AddSection(EishoFormat.SectionStrings, SectionFlags.Strippable, strData);
        cb.AddSection(EishoFormat.SectionBlobs, SectionFlags.Strippable, blobData);
        cb.AddSection(EishoFormat.SectionGuids, SectionFlags.Strippable, guidData);
        return cb.Build();
    }

    internal static uint ComputeMetaHeaderCrc(ReadOnlySpan<byte> headerAndDirs)
    {
        uint state = 0xFFFF_FFFFu;
        state = EishoFormat.UpdateCrc32(state, headerAndDirs[..60]);
        Span<byte> zero = stackalloc byte[4];
        state = EishoFormat.UpdateCrc32(state, zero);
        if (headerAndDirs.Length > 64)
            state = EishoFormat.UpdateCrc32(state, headerAndDirs[64..]);
        return state ^ 0xFFFF_FFFFu;
    }
}

