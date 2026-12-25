using System;
using System.Collections.Generic;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.Tables;
using EishoDump;
using Xunit;

namespace EishoCodec.Tests;

public sealed class RoundTripAndValidationTests
{
    private static EishoBuilder BuildSampleModule()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("Std.Collections");
        uint projName = b.Strings.Add("Std.Collections");
        uint fp = b.Guids.Add(Guid.Parse("11111111-2222-3333-4444-555555555555"));

        var (cOff, cLen) = b.Il.AppendConcrete([0x10, 0x20, 0x30, 0x40]);
        var (gOff, gLen) = b.Il.AppendOpenGeneric([0xA0, 0xB0]);
        var (_, concreteIlEnd) = b.Il.Build(includeOpenGeneric: true);

        b.ModuleDefs.Add(new ModuleDefRow
        {
            NameStr = modName,
            ModuleVersionStr = projName,
            Flags = ModuleDefFlags.AllowManaged | ModuleDefFlags.IsPortable | ModuleDefFlags.HasCustomAttrs,
            FingerprintGuid = fp,
            TopLevelTypeEnd = 2,
            NestedTypeEnd = 2,
            FreeFuncEnd = 0,
            MemberFuncEnd = 1,
            ExtensionFuncEnd = 1,
            ConcreteIlEnd = concreteIlEnd
        });

        // Namespaces: 0=<global>, 1=Std, 2=Std.Collections
        b.Namespaces.Add(new NamespaceRow { ParentNs = 0, NameStr = 0, FirstType = 0, FirstFunc = 0 });
        b.Namespaces.Add(new NamespaceRow { ParentNs = 0, NameStr = b.Strings.Add("Std"), FirstType = 0, FirstFunc = 0 });
        var nsCollections = b.Namespaces.Add(new NamespaceRow { ParentNs = 1, NameStr = b.Strings.Add("Collections"), FirstType = 0, FirstFunc = 0 });
        b.Namespaces.SetSentinel(new NamespaceRow { ParentNs = 0, NameStr = 0, FirstType = 2, FirstFunc = 0 });

        // GenericParamDefs: T (for List), U (for List.Cache<U>)
        b.GenericParamDefs.Add(new GenericParamDefRow
        {
            NameStr = b.Strings.Add("T"),
            ParamKind = GenericParameterKind.Type,
            ConstraintFlags = GenericParamConstraintFlags.HasExplicitSized
        });
        b.GenericParamDefs.Add(new GenericParamDefRow
        {
            NameStr = b.Strings.Add("U"),
            ParamKind = GenericParameterKind.Type
        });

        var i32Tok = MetaToken.Make(TableId.TypeRef, 1);
        var unitTok = MetaToken.Make(TableId.TypeRef, 2);
        uint i32Sig = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes());
        uint tVarSig = b.Blobs.Add(new TypeSignatureEncoder().TypeVar(0).ToBytes());
        uint uVarSig = b.Blobs.Add(new TypeSignatureEncoder().TypeVar(0).ToBytes());

        // TypeDef[0] = List<T> (Struct with generic field Cache<U>)
        var listTok = b.TypeDefs.Add(new TypeDefRow
        {
            NameStr = b.Strings.Add("List"),
            Owner = nsCollections,
            PackedFlags = TypeDefRow.Pack(
                (TypeFlags)Accessibility.Public | TypeFlags.IsExported | TypeFlags.IsGenericDef | TypeFlags.HasGenericFields | TypeFlags.HasLayout,
                TypeKind.Struct),
            FirstGenericParam = 0,
            FirstField = 0,
            FirstMethod = 0,
            FirstVariant = 0
        });

        // VariantDef for Result enum: Ok(T) tuple, Err unit
        b.ParamDefs.Add(new ParamDefRow { NameStr = b.Strings.Add("value"), TypeBlob = tVarSig });
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("Ok"), VariantKind = VariantKind.EnumTuple, MemberCount = 1, PayloadRef = 0, DiscriminantOrIndex = 0 });
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("Err"), VariantKind = VariantKind.EnumUnit, MemberCount = 0, PayloadRef = 0, DiscriminantOrIndex = 1 });

        // TypeDef[1] = Result (Enum)
        b.TypeDefs.Add(new TypeDefRow
        {
            NameStr = b.Strings.Add("Result"),
            Owner = nsCollections,
            PackedFlags = TypeDefRow.Pack(
                (TypeFlags)Accessibility.Public | TypeFlags.IsGenericDef,
                TypeKind.Enum,
                (byte)DiscriminantPrim.U8),
            FirstGenericParam = 1,
            FirstField = 1,
            FirstMethod = 1,
            FirstVariant = 0
        });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstGenericParam = 1, FirstField = 1, FirstMethod = 1, FirstVariant = 2 });

        // FieldDef[0] = List.Cache<U> (generic field!)
        var cacheFieldTok = b.FieldDefs.Add(new FieldDefRow
        {
            NameStr = b.Strings.Add("Cache"),
            Flags = (VarFlags)Accessibility.Public | VarFlags.IsGenericDef,
            TypeBlob = uVarSig,
            FirstGenericParam = 1,
            ByteOffset = EishoFormat.NoneIndex
        });
        b.FieldDefs.SetSentinel(new FieldDefRow { FirstGenericParam = 2 });

        // FunctionBody[0] (concrete) & FunctionBody[1] (open generic)
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = cOff, IlLength = cLen, MaxStackOrRegs = 4, BodyFlags = FunctionBodyFlags.IsOptimized, DeferredConstRow = EishoFormat.NoneIndex });
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = (uint)concreteIlEnd + gOff, IlLength = gLen, MaxStackOrRegs = 8, BodyFlags = FunctionBodyFlags.IsOpenGeneric, DeferredConstRow = EishoFormat.NoneIndex });

        // FuncDef[0] = List.Push
        var pushTok = b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("Push"),
            Owner = listTok,
            PackedFlags = FuncDefRow.Pack(
                (FuncFlags)Accessibility.Public | FuncFlags.Intrinsic | FuncFlags.HasBody | FuncFlags.IsOpenGenericBody,
                SpecialFunctionKind.None,
                CallingConventionKind.Default),
            SignatureBlob = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [a => a.TypeVar(0)], r => r.Nominal(unitTok)).ToBytes()),
            FirstGenericParam = 0,
            FirstParam = 0,
            BodyRow = 1
        });
        b.FuncDefs.SetSentinel(new FuncDefRow { FirstGenericParam = 0, FirstParam = 1 });

        // AttrDef[0] = ModuleTagAttribute
        var attrTok = b.AttrDefs.Add(new AttrDefRow
        {
            NameStr = b.Strings.Add("ModuleTag"),
            Owner = nsCollections,
            Flags = (AttrFlags)Accessibility.Public | AttrFlags.ModuleLevel,
            FirstParam = 1
        });
        b.AttrDefs.SetSentinel(new AttrDefRow { FirstParam = 1 });

        // [module: ModuleTag("v1")] -> Target = ModuleDef#0
        uint usTag = b.UserStrings.Add("v1");
        uint caBlob = b.Blobs.Add(CustomAttributeCodec.Encode(new CustomAttributeValue(1, [AttrTypedValue.FromStr(usTag)], [])));
        b.CustomAttributes.Add(new CustomAttributeRow
        {
            Target = MetaToken.Make(TableId.ModuleDef, 0),
            AttrToken = attrTok,
            ValueBlob = caBlob
        });

        // Also attach an attribute to List to verify sorting keeps ModuleDef#0 first
        b.CustomAttributes.Add(new CustomAttributeRow
        {
            Target = listTok,
            AttrToken = attrTok,
            ValueBlob = caBlob
        });

        // Monomorphized TypeInst[0] = List<i32> with expanded variadic FieldInst rows
        uint argsBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes());
        var listI32Tok = b.TypeInsts.Add(new TypeInstRow
        {
            GenericType = listTok,
            GenericArgsBlob = argsBlob,
            MangledNameStr = b.Strings.Add("List_i32"),
            Flags = TypeInstFlags.IsExported | TypeInstFlags.IsComdat,
            InstHash = 0x1234_5678_9ABC_DEF0UL,
            LayoutRow = 0,
            VTableRow = EishoFormat.NoneIndex,
            FirstFieldInst = 0,
            FirstMethodInst = 0
        });
        b.TypeInsts.SetSentinel(new TypeInstRow { FirstFieldInst = 2, FirstMethodInst = 1 });

        b.FieldInsts.Add(new FieldInstRow
        {
            GenericField = cacheFieldTok,
            OwnerInst = listI32Tok,
            GenericArgsBlob = argsBlob,
            ConcreteTypeBlob = i32Sig,
            ByteOffsetOrDataOff = 0,
            PackElementIndex = 0,
            Flags = FieldInstFlags.IsPackElement | FieldInstFlags.IsExported,
            InitFuncOrConstRow = EishoFormat.NoneIndex
        });
        b.FieldInsts.Add(new FieldInstRow
        {
            GenericField = cacheFieldTok,
            OwnerInst = listI32Tok,
            GenericArgsBlob = argsBlob,
            ConcreteTypeBlob = i32Sig,
            ByteOffsetOrDataOff = 4,
            PackElementIndex = 1,
            Flags = FieldInstFlags.IsPackElement | FieldInstFlags.IsExported,
            InitFuncOrConstRow = EishoFormat.NoneIndex
        });

        b.FuncInsts.Add(new FuncInstRow
        {
            GenericFunc = pushTok,
            OwnerInst = listI32Tok,
            GenericArgsBlob = argsBlob,
            MangledNameStr = b.Strings.Add("List_i32__Push"),
            InstHash = 0x0FED_CBA9_8765_4321UL,
            Flags = FuncInstFlags.IsExported | FuncInstFlags.IsComdat | FuncInstFlags.HasBody,
            BodyRow = 0,
            OwnershipRow = EishoFormat.NoneIndex,
            ConcreteSigBlob = i32Sig
        });

        // Accelerator + sparse side tables
        b.TypeLayouts.Add(new TypeLayoutRow { TypeToken = listTok, Size = 16, Alignment = 8, Stride = 16, Flags = TypeLayoutFlags.IsMove });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = pushTok, SignatureStr = b.Strings.Add("List.Push(T)"), OpOrSysId = 7 });

        return b;
    }

    [Fact]
    public void FullMetadataRoundTripPassesValidationAndQueries()
    {
        var builder = BuildSampleModule();
        byte[] eim = builder.BuildMetadata(EishoEmitOptions.Dev);

        var reader = new EishoReader(eim);
        Assert.Empty(reader.Validate());
        Assert.Equal("Std.Collections", reader.Strings.GetString(reader.ModuleDefs[0].NameStr));
        Assert.Equal("Std.Collections", reader.FormatNamespacePath(2));

        // Open generic TypeDef + generic FieldDef
        var listFields = reader.GetFieldsOfType(0);
        Assert.Equal(1, listFields.Length);
        Assert.Equal("Cache", reader.Strings.GetString(listFields[0].NameStr));
        Assert.Equal(1, reader.GetGenericParamsOfField(0).Length);

        // Unified VariantDef (tuple + unit)
        var resultVariants = reader.GetVariantsOfType(1);
        Assert.Equal(2, resultVariants.Length);
        Assert.Equal(VariantKind.EnumTuple, resultVariants[0].VariantKind);
        Assert.Equal(1, resultVariants[0].MemberCount);
        Assert.Equal(VariantKind.EnumUnit, resultVariants[1].VariantKind);

        // Module attributes stored under Target = ModuleDef#0
        var modAttrs = reader.GetModuleAttributes();
        Assert.Equal(1, modAttrs.Length);
        var decodedAttr = CustomAttributeCodec.Decode(reader.Blobs.GetBlob(modAttrs[0].ValueBlob));
        Assert.Equal("v1", reader.UserStrings.GetString((uint)decodedAttr.PositionalArgs[0].Value!));

        // Monomorphized TypeInst & expanded FieldInst pack elements
        var instFields = reader.GetFieldInstsOfTypeInst(0);
        Assert.Equal(2, instFields.Length);
        Assert.Equal(0u, instFields[0].PackElementIndex);
        Assert.Equal(1u, instFields[1].PackElementIndex);
        Assert.Equal(1, reader.GetMethodInstsOfTypeInst(0).Length);

        // Sparse side-table binary search
        Assert.True(reader.TryFindTypeLayout(MetaToken.Make(TableId.TypeDef, 0), out var layout));
        Assert.Equal(16u, layout.Size);
        Assert.True(reader.TryFindIntrinsic(MetaToken.Make(TableId.FuncDef, 0), out var intr));
        Assert.Equal("List.Push(T)", reader.Strings.GetString(intr.SignatureStr));

        // Linear namespace interning merges identically across loads
        var interned = new Dictionary<(uint Parent, string Name), uint>();
        uint nextId = 1;
        uint[] map1 = reader.InternNamespaces((p, seg) =>
        {
            var key = (p, System.Text.Encoding.UTF8.GetString(seg));
            if (!interned.TryGetValue(key, out uint id)) interned[key] = id = nextId++;
            return id;
        });
        uint[] map2 = reader.InternNamespaces((p, seg) =>
        {
            var key = (p, System.Text.Encoding.UTF8.GetString(seg));
            if (!interned.TryGetValue(key, out uint id)) interned[key] = id = nextId++;
            return id;
        });
        Assert.Equal(map1, map2);
    }

    [Fact]
    public void EmitOptionsStripAcceleratorsAndMonomorphs()
    {
        var builder = BuildSampleModule();
        var strippedOpts = new EishoEmitOptions
        {
            IncludeTypeLayouts = false,
            IncludeIntrinsics = false,
            Monomorphs = EishoFilterScope.None,
            Attributes = EishoAttributeScope.None
        };
        var reader = new EishoReader(builder.BuildMetadata(strippedOpts));

        Assert.Empty(reader.Validate());
        Assert.False(reader.HasTable(TableId.TypeLayout));
        Assert.False(reader.HasTable(TableId.IntrinsicBinding));
        Assert.False(reader.HasTable(TableId.TypeInst));
        Assert.False(reader.HasTable(TableId.CustomAttribute));
        Assert.True(reader.HasTable(TableId.TypeDef));
    }

    [Fact]
    public void ReaderRejectsCorruptCrcAndTruncatedBuffer()
    {
        byte[] eim = BuildSampleModule().BuildMetadata(EishoEmitOptions.Dev);

        byte[] truncated = eim[..40];
        Assert.Throws<InvalidDataException>(() => new EishoReader(truncated));

        byte[] badCrc = (byte[])eim.Clone();
        badCrc[60] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => new EishoReader(badCrc));
    }

    [Fact]
    public void EishoDumpFormatsReadableTextAndJson()
    {
        byte[] eim = BuildSampleModule().BuildMetadata(EishoEmitOptions.Dev);
        var reader = new EishoReader(eim);

        string text = EishoTextFormatter.FormatMetadata(reader, new EishoDumpOptions { Verify = true }, "Std.Collections.eim");
        Assert.Contains("=== Header (Std.Collections.eim) ===", text);
        Assert.Contains("List", text);
        Assert.Contains("Result", text);
        Assert.Contains("ModuleDef#0", text);
        Assert.Contains("OK —", text);

        string json = EishoTextFormatter.FormatMetadata(reader, new EishoDumpOptions { Json = true, Verify = true }, "Std.Collections.eim");
        Assert.Contains("\"magic\":\"EIMD\"", json);
        Assert.Contains("\"validationErrors\":[]", json);
    }
}

