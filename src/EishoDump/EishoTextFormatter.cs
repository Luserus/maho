using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using EishoCodec;
using EishoCodec.Container;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;

namespace EishoDump;

/// <summary>Display and verification options for <c>eisho-dump</c>.</summary>
public sealed class EishoDumpOptions
{
    public bool ShowHeader { get; set; }
    public bool ShowSections { get; set; }
    public bool ShowStrings { get; set; }
    public bool ShowUserStrings { get; set; }
    public bool ShowBlobs { get; set; }
    public bool ShowIl { get; set; }
    public bool RawTokens { get; set; }
    public bool Verify { get; set; }
    public string? TableFilter { get; set; }
    public bool Json { get; set; }

    public bool HasExplicitSectionFilter =>
        ShowHeader || ShowSections || ShowStrings || ShowUserStrings || ShowBlobs || ShowIl || TableFilter is not null;
}

/// <summary>Renders Eisho metadata images and containers as aligned human-readable tables or JSON.</summary>
public static class EishoTextFormatter
{
    /// <summary>Formats a decoded Eisho metadata image as aligned text or JSON.</summary>
    public static string FormatMetadata(EishoReader reader, EishoDumpOptions options, string label = ".eim")
        => FormatMetadata(reader, options, label, out _);

    /// <summary>Formats a decoded Eisho metadata image and reports whether verification found errors.</summary>
    public static string FormatMetadata(EishoReader reader, EishoDumpOptions options, string label, out bool hasVerificationErrors)
    {
        hasVerificationErrors = false;
        if (options.Json)
            return FormatMetadataJson(reader, options, label);

        var sb = new StringBuilder();
        bool showAll = !options.HasExplicitSectionFilter;

        if (showAll || options.ShowHeader)
        {
            var h = reader.Header;
            sb.AppendLine($"=== Header ({label}) ===");
            sb.AppendLine($"Magic: {EishoFormat.FormatFourCc(h.Magic)} | Version: {h.MajorVersion}.{h.MinorVersion} | Size: {h.TotalSize} bytes | Tables: {h.TableCount} | Sections: {h.SectionCount}");
            sb.AppendLine($"Flags: {h.Flags}");
            sb.AppendLine($"ContentHash: {h.ContentHashLo:X16}{h.ContentHashHi:X16} | HeaderCRC32: 0x{h.HeaderCrc32:X8}");
            sb.AppendLine();
        }

        if (showAll || options.ShowSections)
        {
            sb.AppendLine("=== Sections ===");
            var rows = new List<string[]>();
            foreach (var s in reader.Sections)
                rows.Add([EishoFormat.FormatFourCc(s.FourCc), s.FileOffset.ToString(), s.ByteLength.ToString(), s.Flags.ToString()]);
            AppendAlignedTable(sb, ["FourCC", "Offset", "Length", "Flags"], rows);
            sb.AppendLine();
        }

        if (options.Verify || showAll)
        {
            var errors = reader.Validate();
            if (options.Verify && errors.Count > 0)
                hasVerificationErrors = true;
            if (options.Verify || errors.Count > 0)
            {
                sb.AppendLine("=== Verification ===");
                if (errors.Count == 0)
                    sb.AppendLine("OK — all sentinels, sorted keys, topology, and ContentHash valid.");
                else
                    foreach (var err in errors)
                        sb.AppendLine($"ERROR: {err}");
                sb.AppendLine();
            }
        }

        if (showAll || options.TableFilter is not null)
        {
            DumpAllOrFilteredTables(sb, reader, options.TableFilter);
        }

        if (options.ShowStrings)
        {
            sb.AppendLine("=== Heap: #Strings ===");
            var rows = new List<string[]>();
            foreach (var (off, val) in reader.Strings.EnumerateAll())
                rows.Add([off.ToString(), EscapeString(val)]);
            AppendAlignedTable(sb, ["Offset", "Value"], rows);
            sb.AppendLine();
        }

        if (options.ShowUserStrings)
        {
            sb.AppendLine("=== Heap: #UserStrings ===");
            var rows = new List<string[]>();
            foreach (var (off, val) in reader.UserStrings.EnumerateAll())
                rows.Add([off.ToString(), EscapeString(val)]);
            AppendAlignedTable(sb, ["Offset", "Value"], rows);
            sb.AppendLine();
        }

        if (options.ShowBlobs)
        {
            sb.AppendLine("=== Heap: #Blobs ===");
            var rows = new List<string[]>();
            foreach (var (off, len) in reader.Blobs.EnumerateEntries())
            {
                var blob = reader.Blobs.GetBlob(off);
                string preview = TypeSignatureFormatter.Validate(blob)
                    ? $"sig: {TypeSignatureFormatter.Format(blob, reader.ResolveTokenName)}"
                    : HexPreview(blob, 20);
                rows.Add([off.ToString(), len.ToString(), preview]);
            }
            AppendAlignedTable(sb, ["Offset", "Length", "Preview"], rows);
            sb.AppendLine();
        }

        if ((options.ShowIl || showAll) && reader.HasIl && reader.HasTable(TableId.FunctionBody))
        {
            if (AppendIlDisassembly(sb, reader, reader.Il, options.RawTokens, options.Verify) > 0 && options.Verify)
                hasVerificationErrors = true;
        }

        return sb.ToString();
    }

    /// <summary>Formats an Eisho container header, section table, and optional metadata/IL disassembly.</summary>
    public static string FormatContainer(ContainerReader container, EishoDumpOptions options, string label = "container")
        => FormatContainer(container, options, label, out _);

    /// <summary>Formats an Eisho container and reports whether verification found errors.</summary>
    public static string FormatContainer(ContainerReader container, EishoDumpOptions options, string label, out bool hasVerificationErrors)
    {
        hasVerificationErrors = false;
        var sb = new StringBuilder();
        var h = container.Header;
        if (!options.Json)
        {
            sb.AppendLine($"=== Container ({label}) ===");
            sb.AppendLine($"Magic: {EishoFormat.FormatFourCc(h.Magic)} | Version: {h.MajorVersion}.{h.MinorVersion} | Size: {h.TotalSize} bytes | Sections: {h.SectionCount}");
            sb.AppendLine($"Flags: {h.Flags} | HeaderCRC32: 0x{h.HeaderCrc32:X8}");
            sb.AppendLine();

            var rows = new List<string[]>();
            for (int i = 0; i < container.Sections.Count; i++)
            {
                var s = container.Sections[i];
                string extra = string.Empty;
                if (s.FourCc == EishoFormat.SectionExt)
                {
                    var ext = ExtensionSectionHeader.Decode(container.GetSectionBytes(i));
                    extra = $"vendor=\"{ext.VendorTag}\" v{ext.SchemaMajor}.{ext.SchemaMinor} ({ext.Flags})";
                }
                else if (s.FourCc == EishoFormat.SectionNativeMap)
                {
                    var map = ContainerReader.ReadNativeCodeMap(container.GetSectionBytes(i));
                    extra = $"{map.Length} entries";
                }
                rows.Add([EishoFormat.FormatFourCc(s.FourCc), s.FileOffset.ToString(), s.ByteLength.ToString(), s.Flags.ToString(), extra]);
            }
            AppendAlignedTable(sb, ["FourCC", "Offset", "Length", "Flags", "Details"], rows);
            sb.AppendLine();
        }

        if (container.TryGetSection(EishoFormat.SectionNativeMap, out var nmapBytes) && !options.Json)
        {
            sb.AppendLine("=== NativeCodeMap (NMAP) ===");
            var entries = ContainerReader.ReadNativeCodeMap(nmapBytes);
            var rows = new List<string[]>();
            foreach (var e in entries)
                rows.Add([e.SymbolToken.ToString(), $"0x{e.Rva:X16}", e.Flags.ToString()]);
            AppendAlignedTable(sb, ["Token", "RVA", "Flags"], rows);
            sb.AppendLine();
        }

        if (container.TryGetSection(EishoFormat.SectionMeta, out var metaBytes))
        {
            var reader = new EishoReader(metaBytes.ToArray());
            sb.Append(FormatMetadata(reader, options, $"{label}:META", out bool metaErrors));
            if (metaErrors)
                hasVerificationErrors = true;
            if ((options.ShowIl || !options.HasExplicitSectionFilter) &&
                !options.Json &&
                !reader.HasIl &&
                container.TryGetSection(EishoFormat.SectionIl, out var ilBytes) &&
                ilBytes.Length > 0 &&
                reader.HasTable(TableId.FunctionBody))
            {
                if (AppendIlDisassembly(sb, reader, ilBytes, options.RawTokens, options.Verify) > 0 && options.Verify)
                    hasVerificationErrors = true;
            }
        }
        else if (options.Json)
        {
            sb.Append($"{{\"container\":\"{JsonEscape(label)}\",\"magic\":\"{EishoFormat.FormatFourCc(h.Magic)}\",\"sections\":{h.SectionCount}}}");
        }

        return sb.ToString();
    }

    private static int AppendIlDisassembly(StringBuilder sb, EishoReader r, ReadOnlySpan<byte> ilBytes, bool rawTokens, bool verify)
    {
        int errorCount = 0;
        sb.AppendLine("=== IL (#IL) ===");
        ulong concreteEnd = r.ModuleDefs.Length > 0 ? r.ModuleDefs[0].ConcreteIlEnd : (ulong)ilBytes.Length;
        if (r.HasTable(TableId.FuncDef))
        {
            for (int i = 0; i < r.FuncDefs.Length; i++)
            {
                var fd = r.FuncDefs[i];
                if (fd.BodyRow == EishoFormat.NoneIndex || fd.BodyRow >= r.FunctionBodies.Length)
                    continue;
                var fb = r.FunctionBodies[(int)fd.BodyRow];
                if (fb.IlLength == 0 || fb.IlOffset + fb.IlLength > (ulong)ilBytes.Length)
                    continue;
                var slice = ilBytes.Slice((int)fb.IlOffset, (int)fb.IlLength);
                string fnName = rawTokens
                    ? r.Strings.GetString(fd.NameStr)
                    : r.ResolveDisplayToken(MetaToken.Make(TableId.FuncDef, (uint)i));
                EilBody body;
                try
                {
                    body = EilReader.Decode(slice);
                }
                catch (InvalidDataException ex)
                {
                    sb.AppendLine($"  [IL-DECODE ERROR] {fnName}: {ex.Message}");
                    errorCount++;
                    continue;
                }

                string?[]? varNames = null;
                string?[]? varTypes = null;
                string? returnType = null;
                if (!rawTokens)
                {
                    var pSpan = r.HasTable(TableId.ParamDef) ? r.GetParamsOfFunc(i) : ReadOnlySpan<ParamDefRow>.Empty;
                    var lvSpan = r.HasTable(TableId.LocalVarDef) ? r.LocalVarDefs : ReadOnlySpan<LocalVarDefRow>.Empty;
                    if (!pSpan.IsEmpty)
                    {
                        varNames = new string?[body.Header.NamedVarCount];
                        int pCount = Math.Min(pSpan.Length, Math.Min((int)body.Header.ParamCount, varNames.Length));
                        for (int p = 0; p < pCount; p++)
                        {
                            if (pSpan[p].NameStr != 0)
                                varNames[p] = r.Strings.GetString(pSpan[p].NameStr);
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
                                try { varTypes[p] = TypeSignatureFormatter.Format(r.Blobs.GetBlob(pSpan[p].TypeBlob), r.ResolveDisplayToken); }
                                catch (InvalidDataException) { }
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
                                    try { varTypes[body.Header.ParamCount + l] = TypeSignatureFormatter.Format(r.Blobs.GetBlob(lvSpan[lvIdx].TypeBlob), r.ResolveDisplayToken); }
                                    catch (InvalidDataException) { }
                                }
                            }
                        }
                    }
                    if (fd.SignatureBlob != 0)
                        returnType = TypeSignatureFormatter.FormatFunctionReturnType(r.Blobs.GetBlob(fd.SignatureBlob), r.ResolveDisplayToken);
                }

                sb.Append(EilTextFormatter.FormatBody(body, fnName, r.ResolveDisplayToken, off => r.UserStrings.GetString(off), rawTokens, varNames, varTypes, returnType));
                if (verify)
                {
                    bool isConcrete = fb.IlOffset < concreteEnd;
                    var errs = EilVerifier.Verify(body, isConcrete);
                    foreach (var err in errs)
                    {
                        sb.AppendLine($"  [IL-VERIFY ERROR] {err}");
                        errorCount++;
                    }
                }
                sb.AppendLine();
            }
        }
        return errorCount;
    }

    /// <summary>Formats Eisho sections embedded inside a native ELF64, PE32+, or Mach-O 64 binary.</summary>
    public static string FormatNativeBinary(ReadOnlySpan<byte> image, EishoDumpOptions options, string label = "native")
    {
        var kind = NativeBinarySectionReader.DetectFormat(image);
        var secs = NativeBinarySectionReader.ReadSections(image);
        var sb = new StringBuilder();

        if (!options.Json)
        {
            sb.AppendLine($"=== Native Binary ({label}: {kind}) ===");
            var rows = new List<string[]>();
            foreach (var s in secs)
                rows.Add([s.Name, $"0x{s.FileOffset:X}", s.Size.ToString(), s.IsAllocated ? "ALLOC" : "non-alloc"]);
            AppendAlignedTable(sb, ["Section", "Offset", "Size", "Alloc"], rows);
            sb.AppendLine();
        }

        if (NativeBinarySectionReader.TryGetSection(image, EishoFormat.NativeMetaSection, out var metaBytes) ||
            NativeBinarySectionReader.TryGetSection(image, $"{EishoFormat.MachOSegment},{EishoFormat.MachOMetaSection}", out metaBytes))
        {
            var reader = new EishoReader(metaBytes.ToArray());
            sb.Append(FormatMetadata(reader, options, $"{label}:{EishoFormat.NativeMetaSection}"));
        }
        else if (options.Json)
        {
            sb.Append($"{{\"native\":\"{JsonEscape(label)}\",\"format\":\"{kind}\",\"sections\":{secs.Count}}}");
        }

        return sb.ToString();
    }

    private static void DumpAllOrFilteredTables(StringBuilder sb, EishoReader r, string? filter)
    {
        bool Matches(TableId id) => filter is null || string.Equals(id.ToString(), filter, StringComparison.OrdinalIgnoreCase) || $"0x{(byte)id:X2}".Equals(filter, StringComparison.OrdinalIgnoreCase);
        var s = r.Strings;
        string Sig(uint off) => off == 0 ? "-" : SafeSig(r.Blobs, off, r.ResolveTokenName);

        if (r.HasTable(TableId.ModuleDef) && Matches(TableId.ModuleDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ModuleDefs.Length; i++)
            {
                var m = r.ModuleDefs[i];
                rows.Add([MetaToken.Make(TableId.ModuleDef, (uint)i).ToString(), s.GetString(m.NameStr), s.GetString(m.ModuleVersionStr), m.Flags.ToString(), m.EntryPointFunc.ToString(), m.ConcreteIlEnd.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.ModuleDef, ["Token", "Name", "Version", "Flags", "EntryPoint", "ConcreteIlEnd"], rows);
        }

        if (r.HasTable(TableId.ModuleRef) && Matches(TableId.ModuleRef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ModuleRefs.Length; i++)
            {
                var m = r.ModuleRefs[i];
                rows.Add([MetaToken.Make(TableId.ModuleRef, (uint)i).ToString(), s.GetString(m.CanonicalNameStr), s.GetString(m.AliasStr), m.Flags.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.ModuleRef, ["Token", "Name", "Alias", "Flags"], rows);
        }

        if (r.HasTable(TableId.Namespace) && Matches(TableId.Namespace))
        {
            var rows = new List<string[]>();
            var ns = r.GetTableWithSentinel<NamespaceRow>(TableId.Namespace);
            for (int i = 0; i < r.Namespaces.Length; i++)
            {
                rows.Add([
                    MetaToken.Make(TableId.Namespace, (uint)i).ToString(),
                    r.FormatNamespacePath((uint)i),
                    ns[i].ParentNs.ToString(),
                    $"[{ns[i].FirstType}..{ns[i + 1].FirstType})",
                    $"[{ns[i].FirstFunc}..{ns[i + 1].FirstFunc})"
                ]);
            }
            AppendSectionTable(sb, r, TableId.Namespace, ["Token", "Path", "ParentNs", "Types", "Funcs"], rows);
        }

        if (r.HasTable(TableId.TypeDef) && Matches(TableId.TypeDef))
        {
            var rows = new List<string[]>();
            var types = r.GetTableWithSentinel<TypeDefRow>(TableId.TypeDef);
            for (int i = 0; i < r.TypeDefs.Length; i++)
            {
                var t = types[i];
                var n = types[i + 1];
                rows.Add([
                    MetaToken.Make(TableId.TypeDef, (uint)i).ToString(),
                    s.GetString(t.NameStr),
                    t.Owner.ToNamedString(),
                    t.TypeKind.ToString(),
                    $"{FlagHelpers.GetAccessibility((uint)t.Flags)}, {t.Flags & ~TypeFlags.AccessibilityMask}",
                    t.KindFlags == 0 ? "-" : $"0x{t.KindFlags:X2}",
                    $"[{t.FirstGenericParam}..{n.FirstGenericParam})",
                    $"[{t.FirstField}..{n.FirstField})",
                    $"[{t.FirstMethod}..{n.FirstMethod})",
                    $"[{t.FirstVariant}..{n.FirstVariant})"
                ]);
            }
            AppendSectionTable(sb, r, TableId.TypeDef, ["Token", "Name", "Owner", "Kind", "Flags", "KindFlags", "GParams", "Fields", "Methods", "Variants"], rows);
        }

        if (r.HasTable(TableId.FuncDef) && Matches(TableId.FuncDef))
        {
            var rows = new List<string[]>();
            var funcs = r.GetTableWithSentinel<FuncDefRow>(TableId.FuncDef);
            for (int i = 0; i < r.FuncDefs.Length; i++)
            {
                var f = funcs[i];
                var n = funcs[i + 1];
                rows.Add([
                    MetaToken.Make(TableId.FuncDef, (uint)i).ToString(),
                    s.GetString(f.NameStr),
                    f.Owner.ToNamedString(),
                    f.SpecialKind.ToString(),
                    f.CallingConvention.ToString(),
                    $"{FlagHelpers.GetAccessibility((uint)f.Flags)}, {f.Flags & ~FuncFlags.AccessibilityMask}",
                    Sig(f.SignatureBlob),
                    $"[{f.FirstParam}..{n.FirstParam})",
                    f.BodyRow == EishoFormat.NoneIndex ? "-" : f.BodyRow.ToString()
                ]);
            }
            AppendSectionTable(sb, r, TableId.FuncDef, ["Token", "Name", "Owner", "Special", "Abi", "Flags", "Signature", "Params", "Body"], rows);
        }

        if (r.HasTable(TableId.FieldDef) && Matches(TableId.FieldDef))
        {
            var rows = new List<string[]>();
            var fields = r.GetTableWithSentinel<FieldDefRow>(TableId.FieldDef);
            for (int i = 0; i < r.FieldDefs.Length; i++)
            {
                var f = fields[i];
                var n = fields[i + 1];
                rows.Add([
                    MetaToken.Make(TableId.FieldDef, (uint)i).ToString(),
                    s.GetString(f.NameStr),
                    Sig(f.TypeBlob),
                    f.Flags.ToString(),
                    $"[{f.FirstGenericParam}..{n.FirstGenericParam})",
                    f.ByteOffset == EishoFormat.NoneIndex ? "-" : f.ByteOffset.ToString()
                ]);
            }
            AppendSectionTable(sb, r, TableId.FieldDef, ["Token", "Name", "Type", "Flags", "GParams", "Offset"], rows);
        }

        if (r.HasTable(TableId.ParamDef) && Matches(TableId.ParamDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ParamDefs.Length; i++)
            {
                var p = r.ParamDefs[i];
                rows.Add([MetaToken.Make(TableId.ParamDef, (uint)i).ToString(), s.GetString(p.NameStr), Sig(p.TypeBlob), p.Flags.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.ParamDef, ["Token", "Name", "Type", "Flags"], rows);
        }

        if (r.HasTable(TableId.VariantDef) && Matches(TableId.VariantDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.VariantDefs.Length; i++)
            {
                var v = r.VariantDefs[i];
                string payload = v.VariantKind == VariantKind.UnionMember ? Sig(v.PayloadRef) : $"{v.PayloadRef} (n={v.MemberCount})";
                rows.Add([MetaToken.Make(TableId.VariantDef, (uint)i).ToString(), s.GetString(v.NameStr), v.VariantKind.ToString(), payload, v.DiscriminantOrIndex.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.VariantDef, ["Token", "Name", "Kind", "Payload", "Disc/Idx"], rows);
        }

        if (r.HasTable(TableId.CustomAttribute) && Matches(TableId.CustomAttribute))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.CustomAttributes.Length; i++)
            {
                var ca = r.CustomAttributes[i];
                string args = ca.ValueBlob == 0 ? "()" : SafeAttr(r, ca.ValueBlob);
                rows.Add([ca.Target.ToNamedString(), r.ResolveTokenName(ca.AttrToken), args]);
            }
            AppendSectionTable(sb, r, TableId.CustomAttribute, ["Target", "Attribute", "Value"], rows);
        }

        if (r.HasTable(TableId.TypeInst) && Matches(TableId.TypeInst))
        {
            var rows = new List<string[]>();
            var insts = r.GetTableWithSentinel<TypeInstRow>(TableId.TypeInst);
            for (int i = 0; i < r.TypeInsts.Length; i++)
            {
                var ti = insts[i];
                var n = insts[i + 1];
                rows.Add([
                    MetaToken.Make(TableId.TypeInst, (uint)i).ToString(),
                    r.ResolveTokenName(ti.GenericType),
                    s.GetString(ti.MangledNameStr),
                    $"0x{ti.InstHash:X16}",
                    $"[{ti.FirstFieldInst}..{n.FirstFieldInst})",
                    $"[{ti.FirstMethodInst}..{n.FirstMethodInst})"
                ]);
            }
            AppendSectionTable(sb, r, TableId.TypeInst, ["Token", "GenericType", "Mangled", "InstHash", "FieldInsts", "MethodInsts"], rows);
        }

        if (r.HasTable(TableId.FuncInst) && Matches(TableId.FuncInst))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.FuncInsts.Length; i++)
            {
                var fi = r.FuncInsts[i];
                rows.Add([MetaToken.Make(TableId.FuncInst, (uint)i).ToString(), r.ResolveTokenName(fi.GenericFunc), fi.OwnerInst.ToNamedString(), s.GetString(fi.MangledNameStr), $"0x{fi.InstHash:X16}"]);
            }
            AppendSectionTable(sb, r, TableId.FuncInst, ["Token", "GenericFunc", "OwnerInst", "Mangled", "InstHash"], rows);
        }

        if (r.HasTable(TableId.FieldInst) && Matches(TableId.FieldInst))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.FieldInsts.Length; i++)
            {
                var fi = r.FieldInsts[i];
                string pack = fi.PackElementIndex == EishoFormat.NoneIndex ? "-" : fi.PackElementIndex.ToString();
                rows.Add([MetaToken.Make(TableId.FieldInst, (uint)i).ToString(), r.ResolveTokenName(fi.GenericField), fi.OwnerInst.ToNamedString(), Sig(fi.ConcreteTypeBlob), fi.ByteOffsetOrDataOff.ToString(), pack]);
            }
            AppendSectionTable(sb, r, TableId.FieldInst, ["Token", "GenericField", "OwnerInst", "Type", "Offset", "PackIdx"], rows);
        }

        if (r.HasTable(TableId.IntrinsicBinding) && Matches(TableId.IntrinsicBinding))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.IntrinsicBindings.Length; i++)
            {
                var ib = r.IntrinsicBindings[i];
                rows.Add([ib.Target.ToNamedString(), s.GetString(ib.SignatureStr), s.GetString(ib.ConstSignatureStr), s.GetString(ib.LiteralSuffixStr), ib.OpOrSysId.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.IntrinsicBinding, ["Target", "Signature", "ConstSig", "LitSuffix", "OpOrSysId"], rows);
        }

        string OptIdx(uint v) => v == EishoFormat.NoneIndex ? "-" : v.ToString();
        string BlobPrev(uint off) => off == 0 ? "-" : HexPreview(r.Blobs.GetBlob(off), 16);
        string RangeStr(uint start, uint end, bool hasSentinel) => hasSentinel ? $"[{start}..{end})" : $"{start}";

        if (r.HasTable(TableId.ExportedType) && Matches(TableId.ExportedType))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ExportedTypes.Length; i++)
            {
                var et = r.ExportedTypes[i];
                rows.Add([MetaToken.Make(TableId.ExportedType, (uint)i).ToString(), s.GetString(et.NameStr), et.Namespace.ToNamedString(), et.Target.ToNamedString(), $"0x{et.Flags:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.ExportedType, ["Token", "Name", "Namespace", "Target", "Flags"], rows);
        }

        if (r.HasTable(TableId.AttrDef) && Matches(TableId.AttrDef))
        {
            var rows = new List<string[]>();
            var attrs = r.GetTableWithSentinel<AttrDefRow>(TableId.AttrDef);
            bool sent = attrs.Length > r.AttrDefs.Length;
            for (int i = 0; i < r.AttrDefs.Length; i++)
            {
                var a = attrs[i];
                rows.Add([
                    MetaToken.Make(TableId.AttrDef, (uint)i).ToString(),
                    s.GetString(a.NameStr),
                    a.Owner.ToNamedString(),
                    a.Flags.ToString(),
                    RangeStr(a.FirstParam, sent ? attrs[i + 1].FirstParam : a.FirstParam, sent),
                    $"0x{a.AllowedTargetsMask:X8}"
                ]);
            }
            AppendSectionTable(sb, r, TableId.AttrDef, ["Token", "Name", "Owner", "Flags", "Params", "TargetsMask"], rows);
        }

        if (r.HasTable(TableId.PropertyDef) && Matches(TableId.PropertyDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.PropertyDefs.Length; i++)
            {
                var p = r.PropertyDefs[i];
                rows.Add([
                    MetaToken.Make(TableId.PropertyDef, (uint)i).ToString(),
                    s.GetString(p.NameStr),
                    p.Owner.ToNamedString(),
                    Sig(p.TypeBlob),
                    $"0x{p.Flags:X8}",
                    p.BackingField.ToNamedString(),
                    p.GetterFunc.ToNamedString(),
                    p.SetterFunc.ToNamedString()
                ]);
            }
            AppendSectionTable(sb, r, TableId.PropertyDef, ["Token", "Name", "Owner", "Type", "Flags", "Backing", "Getter", "Setter"], rows);
        }

        if (r.HasTable(TableId.GenericParamDef) && Matches(TableId.GenericParamDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.GenericParamDefs.Length; i++)
            {
                var gp = r.GenericParamDefs[i];
                rows.Add([
                    MetaToken.Make(TableId.GenericParamDef, (uint)i).ToString(),
                    s.GetString(gp.NameStr),
                    gp.ParamKind.ToString(),
                    gp.ConstraintFlags.ToString(),
                    gp.ExtraFlags.ToString(),
                    Sig(gp.ConstTypeBlob),
                    Sig(gp.DefaultTypeBlob),
                    OptIdx(gp.FirstConstraint)
                ]);
            }
            AppendSectionTable(sb, r, TableId.GenericParamDef, ["Token", "Name", "Kind", "Constraints", "Extra", "ConstType", "DefaultType", "FirstConstr"], rows);
        }

        if (r.HasTable(TableId.AliasDef) && Matches(TableId.AliasDef))
        {
            var rows = new List<string[]>();
            var aliases = r.GetTableWithSentinel<AliasDefRow>(TableId.AliasDef);
            bool sent = aliases.Length > r.AliasDefs.Length;
            for (int i = 0; i < r.AliasDefs.Length; i++)
            {
                var a = aliases[i];
                rows.Add([
                    MetaToken.Make(TableId.AliasDef, (uint)i).ToString(),
                    s.GetString(a.NameStr),
                    a.Owner.ToNamedString(),
                    a.Flags.ToString(),
                    Sig(a.TargetTypeBlob),
                    RangeStr(a.FirstGenericParam, sent ? aliases[i + 1].FirstGenericParam : a.FirstGenericParam, sent)
                ]);
            }
            AppendSectionTable(sb, r, TableId.AliasDef, ["Token", "Name", "Owner", "Flags", "TargetType", "GParams"], rows);
        }

        if (r.HasTable(TableId.ConstDef) && Matches(TableId.ConstDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ConstDefs.Length; i++)
            {
                var c = r.ConstDefs[i];
                rows.Add([MetaToken.Make(TableId.ConstDef, (uint)i).ToString(), s.GetString(c.NameStr), c.Owner.ToNamedString(), c.Flags.ToString(), Sig(c.TypeBlob), OptIdx(c.InlineOrConstRow)]);
            }
            AppendSectionTable(sb, r, TableId.ConstDef, ["Token", "Name", "Owner", "Flags", "Type", "ConstRow"], rows);
        }

        if (r.HasTable(TableId.GlobalDef) && Matches(TableId.GlobalDef))
        {
            var rows = new List<string[]>();
            var globals = r.GetTableWithSentinel<GlobalDefRow>(TableId.GlobalDef);
            bool sent = globals.Length > r.GlobalDefs.Length;
            for (int i = 0; i < r.GlobalDefs.Length; i++)
            {
                var g = globals[i];
                rows.Add([
                    MetaToken.Make(TableId.GlobalDef, (uint)i).ToString(),
                    s.GetString(g.NameStr),
                    g.NamespaceRow.ToString(),
                    g.Flags.ToString(),
                    Sig(g.TypeBlob),
                    RangeStr(g.FirstGenericParam, sent ? globals[i + 1].FirstGenericParam : g.FirstGenericParam, sent),
                    OptIdx(g.InitOrConstRef)
                ]);
            }
            AppendSectionTable(sb, r, TableId.GlobalDef, ["Token", "Name", "NsRow", "Flags", "Type", "GParams", "InitRef"], rows);
        }

        if (r.HasTable(TableId.ExtensionDef) && Matches(TableId.ExtensionDef))
        {
            var rows = new List<string[]>();
            var exts = r.GetTableWithSentinel<ExtensionDefRow>(TableId.ExtensionDef);
            bool sent = exts.Length > r.ExtensionDefs.Length;
            for (int i = 0; i < r.ExtensionDefs.Length; i++)
            {
                var ex = exts[i];
                rows.Add([
                    MetaToken.Make(TableId.ExtensionDef, (uint)i).ToString(),
                    ex.Owner.ToNamedString(),
                    $"0x{ex.Flags:X8}",
                    ex.TargetTypeToken.ToNamedString(),
                    Sig(ex.TargetTypeBlob),
                    RangeStr(ex.FirstGenericParam, sent ? exts[i + 1].FirstGenericParam : ex.FirstGenericParam, sent),
                    RangeStr(ex.FirstMethod, sent ? exts[i + 1].FirstMethod : ex.FirstMethod, sent),
                    RangeStr(ex.FirstProperty, sent ? exts[i + 1].FirstProperty : ex.FirstProperty, sent)
                ]);
            }
            AppendSectionTable(sb, r, TableId.ExtensionDef, ["Token", "Owner", "Flags", "TargetTok", "TargetType", "GParams", "Methods", "Props"], rows);
        }

        if (r.HasTable(TableId.BaseClause) && Matches(TableId.BaseClause))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.BaseClauses.Length; i++)
            {
                var b = r.BaseClauses[i];
                rows.Add([b.Owner.ToNamedString(), b.BaseToken.ToNamedString(), Sig(b.TypeBlob), b.Flags.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.BaseClause, ["Owner", "Base", "Type", "Flags"], rows);
        }

        if (r.HasTable(TableId.TraitConformance) && Matches(TableId.TraitConformance))
        {
            var rows = new List<string[]>();
            var tcs = r.GetTableWithSentinel<TraitConformanceRow>(TableId.TraitConformance);
            bool sent = tcs.Length > r.TraitConformances.Length;
            for (int i = 0; i < r.TraitConformances.Length; i++)
            {
                var tc = tcs[i];
                rows.Add([
                    MetaToken.Make(TableId.TraitConformance, (uint)i).ToString(),
                    tc.SerialId.ToString(),
                    Sig(tc.TargetTypeBlob),
                    tc.TraitToken.ToNamedString(),
                    Sig(tc.TraitTypeBlob),
                    tc.OwnerToken.ToNamedString(),
                    tc.Accessibility.ToString(),
                    tc.Flags.ToString(),
                    OptIdx(tc.DerivedOrInherited),
                    RangeStr(tc.FirstMemberMap, sent ? tcs[i + 1].FirstMemberMap : tc.FirstMemberMap, sent)
                ]);
            }
            AppendSectionTable(sb, r, TableId.TraitConformance, ["Token", "Serial", "Target", "TraitTok", "TraitType", "Owner", "Access", "Flags", "Derived", "MemberMaps"], rows);
        }

        if (r.HasTable(TableId.ConformanceMemberMap) && Matches(TableId.ConformanceMemberMap))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ConformanceMemberMaps.Length; i++)
            {
                var m = r.ConformanceMemberMaps[i];
                rows.Add([i.ToString(), m.TraitMemberToken.ToNamedString(), r.ResolveTokenName(m.TraitMemberToken), m.ConcreteMemberToken.ToNamedString(), r.ResolveTokenName(m.ConcreteMemberToken)]);
            }
            AppendSectionTable(sb, r, TableId.ConformanceMemberMap, ["Row", "TraitMember", "TraitName", "ConcreteMember", "ConcreteName"], rows);
        }

        if (r.HasTable(TableId.GenericConstraint) && Matches(TableId.GenericConstraint))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.GenericConstraints.Length; i++)
            {
                var gc = r.GenericConstraints[i];
                rows.Add([gc.Owner.ToNamedString(), gc.ConstraintKind.ToString(), gc.Polarity.ToString(), gc.LifetimeKind.ToString(), gc.TargetBlobOrLifetime.ToString(), gc.SecondaryToken.ToNamedString()]);
            }
            AppendSectionTable(sb, r, TableId.GenericConstraint, ["Owner", "Kind", "Polarity", "Lifetime", "TargetOrLt", "Secondary"], rows);
        }

        if (r.HasTable(TableId.TypeRef) && Matches(TableId.TypeRef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.TypeRefs.Length; i++)
            {
                var tr = r.TypeRefs[i];
                rows.Add([MetaToken.Make(TableId.TypeRef, (uint)i).ToString(), tr.ResolutionScope.ToNamedString(), s.GetString(tr.NamespaceStr), s.GetString(tr.NameStr), tr.GenericArity.ToString(), $"0x{tr.Flags:X4}"]);
            }
            AppendSectionTable(sb, r, TableId.TypeRef, ["Token", "Scope", "Namespace", "Name", "Arity", "Flags"], rows);
        }

        if (r.HasTable(TableId.MemberRef) && Matches(TableId.MemberRef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.MemberRefs.Length; i++)
            {
                var mr = r.MemberRefs[i];
                rows.Add([MetaToken.Make(TableId.MemberRef, (uint)i).ToString(), mr.Parent.ToNamedString(), s.GetString(mr.NameStr), Sig(mr.SignatureBlob), ((TableId)mr.TargetKind).ToString(), mr.GenericArity.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.MemberRef, ["Token", "Parent", "Name", "Signature", "TargetKind", "Arity"], rows);
        }

        if (r.HasTable(TableId.TypeSpec) && Matches(TableId.TypeSpec))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.TypeSpecs.Length; i++)
            {
                var ts = r.TypeSpecs[i];
                rows.Add([MetaToken.Make(TableId.TypeSpec, (uint)i).ToString(), Sig(ts.SignatureBlob), $"0x{ts.Hash32:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.TypeSpec, ["Token", "Signature", "Hash32"], rows);
        }

        if (r.HasTable(TableId.MethodSpec) && Matches(TableId.MethodSpec))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.MethodSpecs.Length; i++)
            {
                var ms = r.MethodSpecs[i];
                rows.Add([MetaToken.Make(TableId.MethodSpec, (uint)i).ToString(), ms.MethodToken.ToNamedString(), r.ResolveTokenName(ms.MethodToken), BlobPrev(ms.InstantiationBlob)]);
            }
            AppendSectionTable(sb, r, TableId.MethodSpec, ["Token", "Method", "Name", "InstBlob"], rows);
        }

        if (r.HasTable(TableId.FieldSpec) && Matches(TableId.FieldSpec))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.FieldSpecs.Length; i++)
            {
                var fs = r.FieldSpecs[i];
                rows.Add([MetaToken.Make(TableId.FieldSpec, (uint)i).ToString(), fs.OwnerType.ToNamedString(), fs.FieldOrGlobalToken.ToNamedString(), BlobPrev(fs.InstantiationBlob)]);
            }
            AppendSectionTable(sb, r, TableId.FieldSpec, ["Token", "OwnerType", "FieldOrGlobal", "InstBlob"], rows);
        }

        if (r.HasTable(TableId.ExternImport) && Matches(TableId.ExternImport))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ExternImports.Length; i++)
            {
                var ei = r.ExternImports[i];
                rows.Add([ei.FuncToken.ToNamedString(), s.GetString(ei.LibraryNameStr), s.GetString(ei.ExportNameStr), ei.CallingConvention.ToString(), $"0x{ei.Flags:X4}"]);
            }
            AppendSectionTable(sb, r, TableId.ExternImport, ["Func", "Library", "Export", "Abi", "Flags"], rows);
        }

        if (r.HasTable(TableId.ConstValue) && Matches(TableId.ConstValue))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ConstValues.Length; i++)
            {
                var cv = r.ConstValues[i];
                rows.Add([MetaToken.Make(TableId.ConstValue, (uint)i).ToString(), cv.Kind.ToString(), $"0x{cv.Flags:X2}", $"0x{cv.PayloadBlobOrDataOff:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.ConstValue, ["Token", "Kind", "Flags", "PayloadOrOff"], rows);
        }

        if (r.HasTable(TableId.ModuleDirective) && Matches(TableId.ModuleDirective))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ModuleDirectives.Length; i++)
            {
                var md = r.ModuleDirectives[i];
                rows.Add([i.ToString(), md.DirectiveKind.ToString(), s.GetString(md.KeyStr), $"0x{md.ValueBlobOrStr:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.ModuleDirective, ["Row", "Kind", "Key", "ValueRef"], rows);
        }

        if (r.HasTable(TableId.FunctionBody) && Matches(TableId.FunctionBody))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.FunctionBodies.Length; i++)
            {
                var fb = r.FunctionBodies[i];
                rows.Add([
                    i.ToString(),
                    $"0x{fb.IlOffset:X}",
                    fb.IlLength.ToString(),
                    fb.MaxStackOrRegs.ToString(),
                    fb.BodyFlags.ToString(),
                    OptIdx(fb.FirstLocalVar),
                    OptIdx(fb.FirstExceptionClause),
                    OptIdx(fb.FirstLocalFunc),
                    OptIdx(fb.FirstLocalType),
                    OptIdx(fb.DeferredConstRow)
                ]);
            }
            AppendSectionTable(sb, r, TableId.FunctionBody, ["Row", "IlOff", "IlLen", "MaxVars", "Flags", "Locals", "EhClauses", "LocalFuncs", "LocalTypes", "DeferredConst"], rows);
        }

        if (r.HasTable(TableId.LocalVarDef) && Matches(TableId.LocalVarDef))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.LocalVarDefs.Length; i++)
            {
                var lv = r.LocalVarDefs[i];
                rows.Add([i.ToString(), Sig(lv.TypeBlob), lv.Flags.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.LocalVarDef, ["Row", "Type", "Flags"], rows);
        }

        if (r.HasTable(TableId.ExceptionClause) && Matches(TableId.ExceptionClause))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ExceptionClauses.Length; i++)
            {
                var ec = r.ExceptionClauses[i];
                rows.Add([i.ToString(), ec.Kind.ToString(), $"0x{ec.TryOffset:X}+{ec.TryLength}", $"0x{ec.HandlerOffset:X}+{ec.HandlerLength}", ec.CatchTypeToken.ToNamedString()]);
            }
            AppendSectionTable(sb, r, TableId.ExceptionClause, ["Row", "Kind", "Try", "Handler", "CatchType"], rows);
        }

        if (r.HasTable(TableId.GlobalInst) && Matches(TableId.GlobalInst))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.GlobalInsts.Length; i++)
            {
                var gi = r.GlobalInsts[i];
                rows.Add([MetaToken.Make(TableId.GlobalInst, (uint)i).ToString(), gi.GenericGlobal.ToNamedString(), Sig(gi.ConcreteTypeBlob), s.GetString(gi.MangledNameStr), $"0x{gi.InstHash:X16}", gi.Flags.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.GlobalInst, ["Token", "GenericGlobal", "ConcreteType", "Mangled", "InstHash", "Flags"], rows);
        }

        if (r.HasTable(TableId.NamespaceIndex) && Matches(TableId.NamespaceIndex))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.NamespaceIndices.Length; i++)
            {
                var ni = r.NamespaceIndices[i];
                rows.Add([ni.NamespaceRow.ToString(), s.GetString(ni.NameStr), ni.Symbol.ToNamedString(), r.ResolveTokenName(ni.Symbol)]);
            }
            AppendSectionTable(sb, r, TableId.NamespaceIndex, ["NsRow", "Name", "Symbol", "Resolved"], rows);
        }

        if (r.HasTable(TableId.LinearizedBase) && Matches(TableId.LinearizedBase))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.LinearizedBases.Length; i++)
            {
                var lb = r.LinearizedBases[i];
                rows.Add([lb.TypeToken.ToNamedString(), r.ResolveTokenName(lb.TypeToken), lb.BaseToken.ToNamedString(), r.ResolveTokenName(lb.BaseToken)]);
            }
            AppendSectionTable(sb, r, TableId.LinearizedBase, ["Type", "TypeName", "Base", "BaseName"], rows);
        }

        if (r.HasTable(TableId.TypeLayout) && Matches(TableId.TypeLayout))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.TypeLayouts.Length; i++)
            {
                var tl = r.TypeLayouts[i];
                rows.Add([tl.TypeToken.ToNamedString(), r.ResolveTokenName(tl.TypeToken), tl.Size.ToString(), tl.Alignment.ToString(), tl.Stride.ToString(), tl.Flags.ToString(), tl.DropGlueFunc.ToNamedString(), BlobPrev(tl.GcBitmapBlob)]);
            }
            AppendSectionTable(sb, r, TableId.TypeLayout, ["Type", "Name", "Size", "Align", "Stride", "Flags", "DropGlue", "GcBitmap"], rows);
        }

        if (r.HasTable(TableId.FieldLayout) && Matches(TableId.FieldLayout))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.FieldLayouts.Length; i++)
            {
                var fl = r.FieldLayouts[i];
                rows.Add([fl.FieldToken.ToNamedString(), r.ResolveTokenName(fl.FieldToken), fl.ByteOffset.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.FieldLayout, ["Field", "Name", "ByteOffset"], rows);
        }

        if (r.HasTable(TableId.VTableLayout) && Matches(TableId.VTableLayout))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.VTableLayouts.Length; i++)
            {
                var vl = r.VTableLayouts[i];
                string slots = vl.SlotBlob == 0 ? "-" : FormatVTableSlots(r, vl.SlotBlob);
                rows.Add([vl.OwnerType.ToNamedString(), r.ResolveTokenName(vl.OwnerType), vl.TraitToken.ToNamedString(), r.ResolveTokenName(vl.TraitToken), slots]);
            }
            AppendSectionTable(sb, r, TableId.VTableLayout, ["OwnerType", "OwnerName", "Trait", "TraitName", "Slots"], rows);
        }

        if (r.HasTable(TableId.OwnershipSummary) && Matches(TableId.OwnershipSummary))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.OwnershipSummaries.Length; i++)
            {
                var os = r.OwnershipSummaries[i];
                rows.Add([os.FuncToken.ToNamedString(), r.ResolveTokenName(os.FuncToken), $"0x{os.BorrowEffectMask:X8}", BlobPrev(os.SummaryBlob), $"0x{os.Flags:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.OwnershipSummary, ["Func", "Name", "BorrowMask", "Summary", "Flags"], rows);
        }

        if (r.HasTable(TableId.ConstExprTemplate) && Matches(TableId.ConstExprTemplate))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.ConstExprTemplates.Length; i++)
            {
                var ct = r.ConstExprTemplates[i];
                rows.Add([ct.OwnerToken.ToNamedString(), Sig(ct.ResultTypeBlob), $"0x{ct.PayloadOffset:X}", ct.PayloadLength.ToString(), $"0x{ct.Flags:X8}"]);
            }
            AppendSectionTable(sb, r, TableId.ConstExprTemplate, ["Owner", "ResultType", "Offset", "Length", "Flags"], rows);
        }

        if (r.HasTable(TableId.MemberDispatchInfo) && Matches(TableId.MemberDispatchInfo))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.MemberDispatchInfos.Length; i++)
            {
                var md = r.MemberDispatchInfos[i];
                rows.Add([md.MemberToken.ToNamedString(), r.ResolveTokenName(md.MemberToken), md.ExplicitTraitToken.ToNamedString(), md.VTableSlot.ToString(), $"0x{md.Flags:X4}"]);
            }
            AppendSectionTable(sb, r, TableId.MemberDispatchInfo, ["Member", "Name", "ExplicitTrait", "VTableSlot", "Flags"], rows);
        }

        if (r.HasTable(TableId.DefaultInit) && Matches(TableId.DefaultInit))
        {
            var rows = new List<string[]>();
            for (int i = 0; i < r.DefaultInits.Length; i++)
            {
                var di = r.DefaultInits[i];
                rows.Add([di.Target.ToNamedString(), di.Kind.ToString(), $"0x{di.Flags:X4}", $"0x{di.PayloadOrConstRef:X8}", di.Length.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.DefaultInit, ["Target", "Kind", "Flags", "PayloadOrRef", "Length"], rows);
        }

        // Generic fallback for debug/future tables (0x2F+) not handled above
        for (int id = 0x2F; id < 0x33; id++)
        {
            var tid = (TableId)id;
            if (!r.HasTable(tid) || !Matches(tid))
                continue;
            if (r.TryGetDirectoryEntry(tid, out var entry))
                sb.AppendLine($"=== Table: {tid} (0x{(byte)tid:X2}) [{entry.RowCount} rows, stride={entry.RowStride}, flags={entry.Flags}] ===");
        }
    }

    private static string FormatVTableSlots(EishoReader r, uint blobOff)
    {
        var bytes = r.Blobs.GetBlob(blobOff);
        if (bytes.Length == 0 || (bytes.Length % 4) != 0)
            return HexPreview(bytes, 24);
        int count = bytes.Length / 4;
        var parts = new string[count];
        for (int i = 0; i < count; i++)
        {
            uint raw = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4));
            var tok = new MetaToken(raw);
            parts[i] = $"[{i}]={tok.ToNamedString()}({r.ResolveTokenName(tok)})";
        }
        return string.Join(", ", parts);
    }

    private static string FormatMetadataJson(EishoReader r, EishoDumpOptions options, string label)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        sb.Append($"\"label\":\"{JsonEscape(label)}\",");
        sb.Append($"\"magic\":\"{EishoFormat.FormatFourCc(r.Header.Magic)}\",");
        sb.Append($"\"version\":\"{r.Header.MajorVersion}.{r.Header.MinorVersion}\",");
        sb.Append($"\"tableCount\":{r.Header.TableCount},");
        sb.Append($"\"totalSize\":{r.Header.TotalSize},");
        sb.Append("\"tables\":[");
        bool first = true;
        for (int id = 1; id < 0xFE; id++)
        {
            var tid = (TableId)id;
            if (!r.TryGetDirectoryEntry(tid, out var e))
                continue;
            if (options.TableFilter is not null && !string.Equals(tid.ToString(), options.TableFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!first) sb.Append(',');
            first = false;
            sb.Append($"{{\"id\":{id},\"name\":\"{tid}\",\"rows\":{e.RowCount},\"stride\":{e.RowStride},\"bytes\":{e.ByteLength}}}");
        }
        sb.Append(']');
        if (options.Verify)
        {
            var errs = r.Validate();
            sb.Append(",\"validationErrors\":[");
            for (int i = 0; i < errs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($"\"{JsonEscape(errs[i])}\"");
            }
            sb.Append(']');
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static void AppendSectionTable(StringBuilder sb, EishoReader r, TableId id, string[] headers, List<string[]> rows)
    {
        r.TryGetDirectoryEntry(id, out var entry);
        string sentinel = (entry.Flags & TableDirFlags.HasSentinel) != 0 ? " + sentinel" : "";
        sb.AppendLine($"=== Table: {id} (0x{(byte)id:X2}) [{entry.RowCount} rows{sentinel}] ===");
        AppendAlignedTable(sb, headers, rows);
        sb.AppendLine();
    }

    private static void AppendAlignedTable(StringBuilder sb, string[] headers, List<string[]> rows)
    {
        int[] widths = new int[headers.Length];
        for (int c = 0; c < headers.Length; c++)
            widths[c] = headers[c].Length;
        foreach (var row in rows)
        {
            for (int c = 0; c < headers.Length && c < row.Length; c++)
                widths[c] = Math.Max(widths[c], row[c].Length);
        }

        for (int c = 0; c < headers.Length; c++)
        {
            if (c > 0) sb.Append("  ");
            sb.Append(c == headers.Length - 1 ? headers[c] : headers[c].PadRight(widths[c]));
        }
        sb.AppendLine();

        foreach (var row in rows)
        {
            for (int c = 0; c < headers.Length; c++)
            {
                if (c > 0) sb.Append("  ");
                string cell = c < row.Length ? row[c] : string.Empty;
                sb.Append(c == headers.Length - 1 ? cell : cell.PadRight(widths[c]));
            }
            sb.AppendLine();
        }
    }

    private static string SafeSig(BlobHeapReader blobs, uint off, Func<MetaToken, string> resolver)
    {
        try { return TypeSignatureFormatter.Format(blobs.GetBlob(off), resolver); }
        catch (InvalidDataException ex) { return $"<invalid sig: {ex.Message}>"; }
    }

    private static string SafeAttr(EishoReader r, uint off)
    {
        try
        {
            var decoded = CustomAttributeCodec.Decode(r.Blobs.GetBlob(off));
            return CustomAttributeCodec.Format(
                decoded,
                off => r.Strings.GetString(off),
                off => r.UserStrings.GetString(off),
                sigOff => SafeSig(r.Blobs, sigOff, r.ResolveTokenName),
                r.ResolveTokenName);
        }
        catch (InvalidDataException ex) { return $"<invalid attr: {ex.Message}>"; }
    }

    private static string HexPreview(ReadOnlySpan<byte> bytes, int max)
    {
        int take = Math.Min(bytes.Length, max);
        var sb = new StringBuilder(take * 3);
        for (int i = 0; i < take; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append($"{bytes[i]:X2}");
        }
        if (bytes.Length > max) sb.Append(" ...");
        return sb.ToString();
    }

    private static string EscapeString(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\0", "\\0") + "\"";

    private static string JsonEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
}
