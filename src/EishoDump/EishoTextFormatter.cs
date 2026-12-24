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
    public static string FormatMetadata(EishoReader reader, EishoDumpOptions options, string label = ".eim")
    {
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

        return sb.ToString();
    }

    public static string FormatContainer(ContainerReader container, EishoDumpOptions options, string label = "container")
        => FormatContainer(container, options, label, out _);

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
            if (options.Verify && reader.Validate().Count > 0)
                hasVerificationErrors = true;
            sb.Append(FormatMetadata(reader, options, $"{label}:META"));
            if ((options.ShowIl || !options.HasExplicitSectionFilter) &&
                !options.Json &&
                container.TryGetSection(EishoFormat.SectionIl, out var ilBytes) &&
                ilBytes.Length > 0 &&
                reader.HasTable(TableId.FunctionBody))
            {
                if (AppendIlDisassembly(sb, reader, ilBytes, options.RawTokens, options.Verify) > 0 && options.Verify)
                    hasVerificationErrors = true;
            }
        }
        else if (container.TryGetSection(EishoFormat.SectionIl, out var standaloneIlBytes) &&
                 !options.Json &&
                 (options.ShowIl || !options.HasExplicitSectionFilter))
        {
            if (AppendRawIlDisassembly(sb, standaloneIlBytes, options.Verify) > 0 && options.Verify)
                hasVerificationErrors = true;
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
        string ResolveToken(MetaToken tok)
        {
            if (tok.IsNull) return "Null";
            if (tok.Table == TableId.TypeDef && tok.Row < r.TypeDefs.Length)
                return r.Strings.GetString(r.TypeDefs[(int)tok.Row].NameStr);
            if (tok.Table == TableId.FuncDef && tok.Row < r.FuncDefs.Length)
                return r.Strings.GetString(r.FuncDefs[(int)tok.Row].NameStr);
            if (tok.Table == TableId.FieldDef && tok.Row < r.FieldDefs.Length)
                return r.Strings.GetString(r.FieldDefs[(int)tok.Row].NameStr);
            if (tok.Table == TableId.VariantDef && tok.Row < r.VariantDefs.Length)
                return r.Strings.GetString(r.VariantDefs[(int)tok.Row].NameStr);
            if (tok.Table == TableId.FuncInst && tok.Row < r.FuncInsts.Length)
                return r.Strings.GetString(r.FuncInsts[(int)tok.Row].MangledNameStr);
            if (tok.Table == TableId.TypeInst && tok.Row < r.TypeInsts.Length)
                return r.Strings.GetString(r.TypeInsts[(int)tok.Row].MangledNameStr);
            return tok.ToNamedString();
        }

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
                var body = EilReader.Decode(slice);
                string fnName = r.Strings.GetString(fd.NameStr);
                sb.Append(EilTextFormatter.FormatBody(body, fnName, ResolveToken, off => r.UserStrings.GetString(off), rawTokens));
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

    private static int AppendRawIlDisassembly(StringBuilder sb, ReadOnlySpan<byte> ilBytes, bool verify)
    {
        sb.AppendLine("=== IL (#IL, standalone) ===");
        int errorCount = 0;
        int pos = 0;
        int bodyIndex = 0;
        while (pos < ilBytes.Length)
        {
            pos = EishoFormat.AlignUp(pos, 4);
            if (pos + EilBodyHeader.ByteSize > ilBytes.Length)
                break;

            // Skip 4-byte zero padding introduced when ConcreteIlEnd aligns up to 8 bytes.
            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(ilBytes.Slice(pos, 2));
            if (version == 0)
            {
                pos += 4;
                continue;
            }

            EilBody body;
            int bytesRead;
            try
            {
                body = EilReader.Decode(ilBytes[pos..], out bytesRead);
            }
            catch (InvalidDataException ex)
            {
                sb.AppendLine($"  [IL-DECODE ERROR @ 0x{pos:X}] {ex.Message}");
                errorCount++;
                break;
            }

            if (bytesRead <= 0)
            {
                sb.AppendLine($"  [IL-DECODE ERROR @ 0x{pos:X}] zero-length EIL body");
                errorCount++;
                break;
            }

            bool isOpen = body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric);
            string kind = isOpen ? "open-generic" : "concrete";
            sb.Append(EilTextFormatter.FormatBody(body, $"body[{bodyIndex}]@0x{pos:X} ({kind})", tokenResolver: null, userStringResolver: null, rawTokens: true));
            if (verify)
            {
                var errs = EilVerifier.Verify(body, isConcrete: !isOpen);
                foreach (var err in errs)
                {
                    sb.AppendLine($"  [IL-VERIFY ERROR] {err}");
                    errorCount++;
                }
            }
            sb.AppendLine();
            pos += bytesRead;
            bodyIndex++;
        }

        if (bodyIndex == 0 && errorCount == 0)
            sb.AppendLine("(empty)");

        if (verify)
        {
            sb.AppendLine("=== IL Verification ===");
            sb.AppendLine(errorCount == 0
                ? $"OK — {bodyIndex} body(s) decoded and verified."
                : $"FAILED — {errorCount} error(s) across {bodyIndex} body(s).");
            sb.AppendLine();
        }

        return errorCount;
    }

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
                rows.Add([MetaToken.Make(TableId.ModuleDef, (uint)i).ToString(), s.GetString(m.NameStr), s.GetString(m.ProjectNameStr), m.Flags.ToString(), m.EntryPointFunc.ToString(), m.ConcreteIlEnd.ToString()]);
            }
            AppendSectionTable(sb, r, TableId.ModuleDef, ["Token", "Name", "Project", "Flags", "EntryPoint", "ConcreteIlEnd"], rows);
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

        // Generic summary line for any other present tables matching the filter
        for (int id = 1; id < 0x33; id++)
        {
            var tid = (TableId)id;
            if (!r.HasTable(tid) || !Matches(tid))
                continue;
            if (tid is TableId.ModuleDef or TableId.ModuleRef or TableId.Namespace or TableId.TypeDef or TableId.FuncDef
                or TableId.FieldDef or TableId.ParamDef or TableId.VariantDef or TableId.CustomAttribute
                or TableId.TypeInst or TableId.FuncInst or TableId.FieldInst or TableId.IntrinsicBinding)
                continue;
            if (r.TryGetDirectoryEntry(tid, out var entry))
                sb.AppendLine($"=== Table: {tid} (0x{(byte)tid:X2}) [{entry.RowCount} rows, stride={entry.RowStride}, flags={entry.Flags}] ===");
        }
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
