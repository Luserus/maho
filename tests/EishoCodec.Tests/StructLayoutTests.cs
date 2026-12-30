using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using EishoCodec;
using EishoCodec.Container;
using EishoCodec.Tables;
using Xunit;

namespace EishoCodec.Tests;

public sealed class StructLayoutTests
{
    [Fact]
    public void HeadersAndContainerStructsHaveExactSizes()
    {
        Assert.Equal(32, Unsafe.SizeOf<TableMask256>());
        Assert.Equal(96, Unsafe.SizeOf<MetaFileHeader>());
        Assert.Equal(16, Unsafe.SizeOf<TableDirectoryEntry>());
        Assert.Equal(24, Unsafe.SizeOf<SectionDescriptor>());
        Assert.Equal(16, Unsafe.SizeOf<NativeCodeMapEntry>());
        Assert.Equal(32, Unsafe.SizeOf<ContainerHeader>());
        Assert.Equal(4, Unsafe.SizeOf<MetaToken>());
        Assert.Equal(8, Unsafe.SizeOf<RuntimeHandle>());
    }

    [Fact]
    public void AllRowStructsMatchSpecificationSizes()
    {
        // Tier 1
        Assert.Equal(80, Unsafe.SizeOf<ModuleDefRow>());
        Assert.Equal(16, Unsafe.SizeOf<ModuleRefRow>());
        Assert.Equal(16, Unsafe.SizeOf<NamespaceRow>());
        Assert.Equal(16, Unsafe.SizeOf<ExportedTypeRow>());
        Assert.Equal(32, Unsafe.SizeOf<TypeDefRow>());
        Assert.Equal(20, Unsafe.SizeOf<AttrDefRow>());
        Assert.Equal(32, Unsafe.SizeOf<FuncDefRow>());
        Assert.Equal(28, Unsafe.SizeOf<PropertyDefRow>());
        Assert.Equal(20, Unsafe.SizeOf<FieldDefRow>());
        Assert.Equal(12, Unsafe.SizeOf<ParamDefRow>());
        Assert.Equal(20, Unsafe.SizeOf<GenericParamDefRow>());
        Assert.Equal(16, Unsafe.SizeOf<VariantDefRow>());
        Assert.Equal(20, Unsafe.SizeOf<AliasDefRow>());
        Assert.Equal(20, Unsafe.SizeOf<ConstDefRow>());
        Assert.Equal(24, Unsafe.SizeOf<GlobalDefRow>());
        Assert.Equal(28, Unsafe.SizeOf<ExtensionDefRow>());
        Assert.Equal(16, Unsafe.SizeOf<BaseClauseRow>());
        Assert.Equal(32, Unsafe.SizeOf<TraitConformanceRow>());
        Assert.Equal(8, Unsafe.SizeOf<ConformanceMemberMapRow>());
        Assert.Equal(16, Unsafe.SizeOf<GenericConstraintRow>());
        Assert.Equal(16, Unsafe.SizeOf<TypeRefRow>());
        Assert.Equal(16, Unsafe.SizeOf<MemberRefRow>());
        Assert.Equal(8, Unsafe.SizeOf<TypeSpecRow>());
        Assert.Equal(8, Unsafe.SizeOf<MethodSpecRow>());
        Assert.Equal(12, Unsafe.SizeOf<FieldSpecRow>());
        Assert.Equal(16, Unsafe.SizeOf<ExternImportRow>());
        Assert.Equal(12, Unsafe.SizeOf<CustomAttributeRow>());
        Assert.Equal(8, Unsafe.SizeOf<ConstValueRow>());
        Assert.Equal(12, Unsafe.SizeOf<ModuleDirectiveRow>());
        Assert.Equal(32, Unsafe.SizeOf<FunctionBodyRow>());
        Assert.Equal(8, Unsafe.SizeOf<LocalVarDefRow>());
        Assert.Equal(24, Unsafe.SizeOf<ExceptionClauseRow>());

        // Tier 2
        Assert.Equal(48, Unsafe.SizeOf<TypeInstRow>());
        Assert.Equal(40, Unsafe.SizeOf<FuncInstRow>());
        Assert.Equal(32, Unsafe.SizeOf<FieldInstRow>());
        Assert.Equal(32, Unsafe.SizeOf<GlobalInstRow>());

        // Tier 3
        Assert.Equal(12, Unsafe.SizeOf<NamespaceIndexRow>());
        Assert.Equal(8, Unsafe.SizeOf<LinearizedBaseRow>());
        Assert.Equal(28, Unsafe.SizeOf<TypeLayoutRow>());
        Assert.Equal(8, Unsafe.SizeOf<FieldLayoutRow>());
        Assert.Equal(12, Unsafe.SizeOf<VTableLayoutRow>());
        Assert.Equal(16, Unsafe.SizeOf<OwnershipSummaryRow>());

        // Tier 4
        Assert.Equal(20, Unsafe.SizeOf<IntrinsicBindingRow>());
        Assert.Equal(20, Unsafe.SizeOf<ConstExprTemplateRow>());
        Assert.Equal(12, Unsafe.SizeOf<MemberDispatchInfoRow>());
        Assert.Equal(16, Unsafe.SizeOf<DefaultInitRow>());

        // Debug
        Assert.Equal(16, Unsafe.SizeOf<SourceFileRow>());
        Assert.Equal(16, Unsafe.SizeOf<SourceSpanRow>());
        Assert.Equal(12, Unsafe.SizeOf<SequencePointRow>());
        Assert.Equal(16, Unsafe.SizeOf<LocalScopeRow>());
    }

    [Fact]
    public void KeyFieldOffsetsMatchSpecification()
    {
        Assert.Equal(60, (int)Marshal.OffsetOf<MetaFileHeader>(nameof(MetaFileHeader.HeaderCrc32)));
        Assert.Equal(48, (int)Marshal.OffsetOf<ModuleDefRow>(nameof(ModuleDefRow.ConcreteIlEnd)));
        Assert.Equal(56, (int)Marshal.OffsetOf<ModuleDefRow>(nameof(ModuleDefRow.OriginScopeStr)));
        Assert.Equal(64, (int)Marshal.OffsetOf<ModuleDefRow>(nameof(ModuleDefRow.GlobalIdLo)));
        Assert.Equal(72, (int)Marshal.OffsetOf<ModuleDefRow>(nameof(ModuleDefRow.GlobalIdHi)));
        Assert.Equal(8, (int)Marshal.OffsetOf<TypeDefRow>(nameof(TypeDefRow.PackedFlags)));
        Assert.Equal(28, (int)Marshal.OffsetOf<TypeDefRow>(nameof(TypeDefRow.FirstVariant)));
        Assert.Equal(8, (int)Marshal.OffsetOf<FuncDefRow>(nameof(FuncDefRow.PackedFlags)));
        Assert.Equal(28, (int)Marshal.OffsetOf<FuncDefRow>(nameof(FuncDefRow.BodyRow)));
        Assert.Equal(6, (int)Marshal.OffsetOf<VariantDefRow>(nameof(VariantDefRow.MemberCount)));
        Assert.Equal(12, (int)Marshal.OffsetOf<FieldDefRow>(nameof(FieldDefRow.FirstGenericParam)));
        Assert.Equal(20, (int)Marshal.OffsetOf<FieldInstRow>(nameof(FieldInstRow.PackElementIndex)));
    }
}

