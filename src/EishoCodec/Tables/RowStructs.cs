using System.Runtime.InteropServices;

namespace EishoCodec.Tables;

// ============================================================================
// Tier 1 — Core Source-of-Truth Tables (0x01..0x20)
// ============================================================================

[StructLayout(LayoutKind.Explicit, Size = 80)]
public struct ModuleDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public uint ModuleVersionStr;
    [FieldOffset(8)] public ModuleDefFlags Flags;
    [FieldOffset(12)] public MetaToken EntryPointFunc;
    [FieldOffset(16)] public uint FingerprintGuid;
    [FieldOffset(20)] public uint TargetTripleStr;
    [FieldOffset(24)] public uint AbiVersion;
    [FieldOffset(28)] public uint TopLevelTypeEnd;
    [FieldOffset(32)] public uint NestedTypeEnd;
    [FieldOffset(36)] public uint FreeFuncEnd;
    [FieldOffset(40)] public uint MemberFuncEnd;
    [FieldOffset(44)] public uint ExtensionFuncEnd;
    [FieldOffset(48)] public ulong ConcreteIlEnd;
    [FieldOffset(56)] public uint OriginScopeStr;
    [FieldOffset(60)] public uint Reserved;
    [FieldOffset(64)] public ulong GlobalIdLo;
    [FieldOffset(72)] public ulong GlobalIdHi;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct ModuleRefRow
{
    [FieldOffset(0)] public uint CanonicalNameStr;
    [FieldOffset(4)] public uint AliasStr;
    [FieldOffset(8)] public uint FingerprintGuid;
    [FieldOffset(12)] public ModuleRefFlags Flags;
    [FieldOffset(14)] public ushort Reserved;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct NamespaceRow
{
    [FieldOffset(0)] public uint ParentNs;
    [FieldOffset(4)] public uint NameStr;
    [FieldOffset(8)] public uint FirstType;
    [FieldOffset(12)] public uint FirstFunc;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct ExportedTypeRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Namespace;
    [FieldOffset(8)] public MetaToken Target;
    [FieldOffset(12)] public uint Flags;
}

/// <summary>Hot 32-byte nominal type row (2 rows per 64-byte cache line) with unified 64-bit <see cref="PackedFlags"/>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct TypeDefRow
{
    public const ulong CommonFlagsMask = 0x0000_FFFF_FFFF_FFFFUL;
    public const int KindSpecificShift = 48;
    public const int TypeKindShift = 56;

    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public ulong PackedFlags;
    [FieldOffset(16)] public uint FirstGenericParam;
    [FieldOffset(20)] public uint FirstField;
    [FieldOffset(24)] public uint FirstMethod;
    [FieldOffset(28)] public uint FirstVariant;

    public readonly TypeFlags Flags => (TypeFlags)(PackedFlags & CommonFlagsMask);
    public readonly byte KindFlags => (byte)((PackedFlags >> KindSpecificShift) & 0xFFUL);
    public readonly TypeKind TypeKind => (TypeKind)((PackedFlags >> TypeKindShift) & 0xFFUL);

    public static ulong Pack(TypeFlags flags, TypeKind kind, byte kindFlags = 0) =>
        ((ulong)flags & CommonFlagsMask) |
        ((ulong)kindFlags << KindSpecificShift) |
        ((ulong)kind << TypeKindShift);

    public void SetPacked(TypeFlags flags, TypeKind kind, byte kindFlags = 0) =>
        PackedFlags = Pack(flags, kind, kindFlags);
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct AttrDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public AttrFlags Flags;
    [FieldOffset(12)] public uint FirstParam;
    [FieldOffset(16)] public uint AllowedTargetsMask;
}

/// <summary>Hot 32-byte callable row (2 rows per 64-byte cache line) with unified 64-bit <see cref="PackedFlags"/>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct FuncDefRow
{
    public const ulong CommonFlagsMask = 0x0000_FFFF_FFFF_FFFFUL;
    public const int KindSpecificShift = 48;
    public const int CallingConvShift = 52;
    public const int SpecialKindShift = 56;

    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public ulong PackedFlags;
    [FieldOffset(16)] public uint SignatureBlob;
    [FieldOffset(20)] public uint FirstGenericParam;
    [FieldOffset(24)] public uint FirstParam;
    [FieldOffset(28)] public uint BodyRow;

    public readonly FuncFlags Flags => (FuncFlags)(PackedFlags & CommonFlagsMask);
    public readonly byte KindSpecific => (byte)((PackedFlags >> KindSpecificShift) & 0xFUL);
    public readonly CallingConventionKind CallingConvention => (CallingConventionKind)((PackedFlags >> CallingConvShift) & 0xFUL);
    public readonly SpecialFunctionKind SpecialKind => (SpecialFunctionKind)((PackedFlags >> SpecialKindShift) & 0xFFUL);

    public static ulong Pack(
        FuncFlags flags,
        SpecialFunctionKind specialKind = SpecialFunctionKind.None,
        CallingConventionKind callingConvention = CallingConventionKind.Default,
        byte kindSpecific = 0) =>
        ((ulong)flags & CommonFlagsMask) |
        (((ulong)kindSpecific & 0xFUL) << KindSpecificShift) |
        (((ulong)callingConvention & 0xFUL) << CallingConvShift) |
        ((ulong)specialKind << SpecialKindShift);

    public void SetPacked(
        FuncFlags flags,
        SpecialFunctionKind specialKind = SpecialFunctionKind.None,
        CallingConventionKind callingConvention = CallingConventionKind.Default,
        byte kindSpecific = 0) =>
        PackedFlags = Pack(flags, specialKind, callingConvention, kindSpecific);
}

[StructLayout(LayoutKind.Explicit, Size = 28)]
public struct PropertyDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public uint Flags;
    [FieldOffset(12)] public uint TypeBlob;
    [FieldOffset(16)] public MetaToken BackingField;
    [FieldOffset(20)] public MetaToken GetterFunc;
    [FieldOffset(24)] public MetaToken SetterFunc;
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct FieldDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public VarFlags Flags;
    [FieldOffset(8)] public uint TypeBlob;
    [FieldOffset(12)] public uint FirstGenericParam;
    [FieldOffset(16)] public uint ByteOffset;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct ParamDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public VarFlags Flags;
    [FieldOffset(8)] public uint TypeBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct GenericParamDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public GenericParameterKind ParamKind;
    [FieldOffset(5)] public GenericParamConstraintFlags ConstraintFlags;
    [FieldOffset(6)] public GenericParamExtraFlags ExtraFlags;
    [FieldOffset(8)] public uint ConstTypeBlob;
    [FieldOffset(12)] public uint DefaultTypeBlob;
    [FieldOffset(16)] public uint FirstConstraint;
}

/// <summary>Unified enum (unit/tuple/struct) and union variant row. Explicit <see cref="MemberCount"/> avoids cross-table sentinel subtraction.</summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct VariantDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public VariantKind VariantKind;
    [FieldOffset(5)] public VariantFlags Flags;
    [FieldOffset(6)] public ushort MemberCount;
    [FieldOffset(8)] public uint PayloadRef;
    [FieldOffset(12)] public uint DiscriminantOrIndex;
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct AliasDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public AliasFlags Flags;
    [FieldOffset(12)] public uint TargetTypeBlob;
    [FieldOffset(16)] public uint FirstGenericParam;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct ConstSpecRow
{
    [FieldOffset(0)] public MetaToken OwnerType;
    [FieldOffset(4)] public MetaToken ConstToken;
    [FieldOffset(8)] public uint InstantiationBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct ConstDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public MetaToken Owner;
    [FieldOffset(8)] public VarFlags Flags;
    [FieldOffset(12)] public uint TypeBlob;
    [FieldOffset(16)] public uint InlineOrConstRow;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct GlobalDefRow
{
    [FieldOffset(0)] public uint NameStr;
    [FieldOffset(4)] public uint NamespaceRow;
    [FieldOffset(8)] public VarFlags Flags;
    [FieldOffset(12)] public uint TypeBlob;
    [FieldOffset(16)] public uint FirstGenericParam;
    [FieldOffset(20)] public uint InitOrConstRef;
}

[StructLayout(LayoutKind.Explicit, Size = 28)]
public struct ExtensionDefRow
{
    [FieldOffset(0)] public MetaToken Owner;
    [FieldOffset(4)] public uint Flags;
    [FieldOffset(8)] public uint TargetTypeBlob;
    [FieldOffset(12)] public MetaToken TargetTypeToken;
    [FieldOffset(16)] public uint FirstGenericParam;
    [FieldOffset(20)] public uint FirstMethod;
    [FieldOffset(24)] public uint FirstProperty;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct BaseClauseRow
{
    [FieldOffset(0)] public MetaToken Owner;
    [FieldOffset(4)] public MetaToken BaseToken;
    [FieldOffset(8)] public uint TypeBlob;
    [FieldOffset(12)] public BaseClauseFlags Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct TraitConformanceRow
{
    [FieldOffset(0)] public uint SerialId;
    [FieldOffset(4)] public uint TargetTypeBlob;
    [FieldOffset(8)] public uint TraitTypeBlob;
    [FieldOffset(12)] public MetaToken TraitToken;
    [FieldOffset(16)] public MetaToken OwnerToken;
    [FieldOffset(20)] public Accessibility Accessibility;
    [FieldOffset(21)] public TraitConformanceFlags Flags;
    [FieldOffset(22)] public ushort Reserved;
    [FieldOffset(24)] public uint DerivedOrInherited;
    [FieldOffset(28)] public uint FirstMemberMap;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct ConformanceMemberMapRow
{
    [FieldOffset(0)] public MetaToken TraitMemberToken;
    [FieldOffset(4)] public MetaToken ConcreteMemberToken;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct GenericConstraintRow
{
    [FieldOffset(0)] public MetaToken Owner;
    [FieldOffset(4)] public GenericConstraintKind ConstraintKind;
    [FieldOffset(5)] public LifetimeKind LifetimeKind;
    [FieldOffset(6)] public TraitBoundPolarity Polarity;
    [FieldOffset(7)] public byte Reserved;
    [FieldOffset(8)] public uint TargetBlobOrLifetime;
    [FieldOffset(12)] public MetaToken SecondaryToken;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct TypeRefRow
{
    [FieldOffset(0)] public MetaToken ResolutionScope;
    [FieldOffset(4)] public uint NamespaceStr;
    [FieldOffset(8)] public uint NameStr;
    [FieldOffset(12)] public ushort GenericArity;
    [FieldOffset(14)] public ushort Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct MemberRefRow
{
    [FieldOffset(0)] public MetaToken Parent;
    [FieldOffset(4)] public uint NameStr;
    [FieldOffset(8)] public uint SignatureBlob;
    [FieldOffset(12)] public ushort TargetKind;
    [FieldOffset(14)] public ushort GenericArity;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct TypeSpecRow
{
    [FieldOffset(0)] public uint SignatureBlob;
    [FieldOffset(4)] public uint Hash32;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct MethodSpecRow
{
    [FieldOffset(0)] public MetaToken MethodToken;
    [FieldOffset(4)] public uint InstantiationBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct FieldSpecRow
{
    [FieldOffset(0)] public MetaToken OwnerType;
    [FieldOffset(4)] public MetaToken FieldOrGlobalToken;
    [FieldOffset(8)] public uint InstantiationBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct ExternImportRow
{
    [FieldOffset(0)] public MetaToken FuncToken;
    [FieldOffset(4)] public uint LibraryNameStr;
    [FieldOffset(8)] public uint ExportNameStr;
    [FieldOffset(12)] public CallingConventionKind CallingConvention;
    [FieldOffset(13)] public byte Reserved;
    [FieldOffset(14)] public ushort Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct CustomAttributeRow
{
    [FieldOffset(0)] public MetaToken Target;
    [FieldOffset(4)] public MetaToken AttrToken;
    [FieldOffset(8)] public uint ValueBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct ConstValueRow
{
    [FieldOffset(0)] public ConstantValueKind Kind;
    [FieldOffset(1)] public byte Flags;
    [FieldOffset(2)] public ushort Reserved;
    [FieldOffset(4)] public uint PayloadBlobOrDataOff;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct ModuleDirectiveRow
{
    [FieldOffset(0)] public uint DirectiveKind;
    [FieldOffset(4)] public uint KeyStr;
    [FieldOffset(8)] public uint ValueBlobOrStr;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct FunctionBodyRow
{
    [FieldOffset(0)] public uint IlOffset;
    [FieldOffset(4)] public uint IlLength;
    [FieldOffset(8)] public ushort MaxStackOrRegs;
    [FieldOffset(10)] public FunctionBodyFlags BodyFlags;
    [FieldOffset(12)] public uint FirstLocalVar;
    [FieldOffset(16)] public uint FirstExceptionClause;
    [FieldOffset(20)] public uint FirstLocalFunc;
    [FieldOffset(24)] public uint FirstLocalType;
    [FieldOffset(28)] public uint DeferredConstRow;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct LocalVarDefRow
{
    [FieldOffset(0)] public uint TypeBlob;
    [FieldOffset(4)] public VarFlags Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct ExceptionClauseRow
{
    [FieldOffset(0)] public ExceptionClauseKind Kind;
    [FieldOffset(4)] public uint TryOffset;
    [FieldOffset(8)] public uint TryLength;
    [FieldOffset(12)] public uint HandlerOffset;
    [FieldOffset(16)] public uint HandlerLength;
    [FieldOffset(20)] public MetaToken CatchTypeToken;
}

// ============================================================================
// Tier 2 — Monomorphization Outputs (0x21..0x24)
// ============================================================================

[StructLayout(LayoutKind.Explicit, Size = 48)]
public struct TypeInstRow
{
    [FieldOffset(0)] public MetaToken GenericType;
    [FieldOffset(4)] public uint GenericArgsBlob;
    [FieldOffset(8)] public uint MangledNameStr;
    [FieldOffset(12)] public TypeInstFlags Flags;
    [FieldOffset(16)] public ulong InstHash;
    [FieldOffset(24)] public uint LayoutRow;
    [FieldOffset(28)] public uint VTableRow;
    [FieldOffset(32)] public uint FirstFieldInst;
    [FieldOffset(36)] public uint FirstMethodInst;
    [FieldOffset(40)] public uint FirstConformance;
    [FieldOffset(44)] public uint FirstNestedInst;
}

[StructLayout(LayoutKind.Explicit, Size = 40)]
public struct FuncInstRow
{
    [FieldOffset(0)] public MetaToken GenericFunc;
    [FieldOffset(4)] public MetaToken OwnerInst;
    [FieldOffset(8)] public uint GenericArgsBlob;
    [FieldOffset(12)] public uint MangledNameStr;
    [FieldOffset(16)] public ulong InstHash;
    [FieldOffset(24)] public FuncInstFlags Flags;
    [FieldOffset(28)] public uint BodyRow;
    [FieldOffset(32)] public uint OwnershipRow;
    [FieldOffset(36)] public uint ConcreteSigBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct FieldInstRow
{
    [FieldOffset(0)] public MetaToken GenericField;
    [FieldOffset(4)] public MetaToken OwnerInst;
    [FieldOffset(8)] public uint GenericArgsBlob;
    [FieldOffset(12)] public uint ConcreteTypeBlob;
    [FieldOffset(16)] public uint ByteOffsetOrDataOff;
    [FieldOffset(20)] public uint PackElementIndex;
    [FieldOffset(24)] public FieldInstFlags Flags;
    [FieldOffset(28)] public uint InitFuncOrConstRow;
}

[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct GlobalInstRow
{
    [FieldOffset(0)] public MetaToken GenericGlobal;
    [FieldOffset(4)] public uint GenericArgsBlob;
    [FieldOffset(8)] public uint ConcreteTypeBlob;
    [FieldOffset(12)] public uint MangledNameStr;
    [FieldOffset(16)] public ulong InstHash;
    [FieldOffset(24)] public uint DataOrInitRef;
    [FieldOffset(28)] public GlobalInstFlags Flags;
}

// ============================================================================
// Tier 3 — Precomputed Accelerator Caches (0x25..0x2A)
// ============================================================================

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct NamespaceIndexRow
{
    [FieldOffset(0)] public uint NamespaceRow;
    [FieldOffset(4)] public uint NameStr;
    [FieldOffset(8)] public MetaToken Symbol;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct LinearizedBaseRow
{
    [FieldOffset(0)] public MetaToken TypeToken;
    [FieldOffset(4)] public MetaToken BaseToken;
}

[StructLayout(LayoutKind.Explicit, Size = 28)]
public struct TypeLayoutRow
{
    [FieldOffset(0)] public MetaToken TypeToken;
    [FieldOffset(4)] public uint Size;
    [FieldOffset(8)] public uint Alignment;
    [FieldOffset(12)] public uint Stride;
    [FieldOffset(16)] public TypeLayoutFlags Flags;
    [FieldOffset(20)] public MetaToken DropGlueFunc;
    [FieldOffset(24)] public uint GcBitmapBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct FieldLayoutRow
{
    [FieldOffset(0)] public MetaToken FieldToken;
    [FieldOffset(4)] public uint ByteOffset;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct VTableLayoutRow
{
    [FieldOffset(0)] public MetaToken OwnerType;
    [FieldOffset(4)] public MetaToken TraitToken;
    [FieldOffset(8)] public uint SlotBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct OwnershipSummaryRow
{
    [FieldOffset(0)] public MetaToken FuncToken;
    [FieldOffset(4)] public uint BorrowEffectMask;
    [FieldOffset(8)] public uint SummaryBlob;
    [FieldOffset(12)] public uint Flags;
}

// ============================================================================
// Tier 4 — Sparse Compiler & Member Side Tables (0x2B..0x2E)
// ============================================================================

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct IntrinsicBindingRow
{
    [FieldOffset(0)] public MetaToken Target;
    [FieldOffset(4)] public uint SignatureStr;
    [FieldOffset(8)] public uint ConstSignatureStr;
    [FieldOffset(12)] public uint LiteralSuffixStr;
    [FieldOffset(16)] public uint OpOrSysId;
}

[StructLayout(LayoutKind.Explicit, Size = 20)]
public struct ConstExprTemplateRow
{
    [FieldOffset(0)] public MetaToken OwnerToken;
    [FieldOffset(4)] public uint ResultTypeBlob;
    [FieldOffset(8)] public uint PayloadOffset;
    [FieldOffset(12)] public uint PayloadLength;
    [FieldOffset(16)] public uint Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct MemberDispatchInfoRow
{
    [FieldOffset(0)] public MetaToken MemberToken;
    [FieldOffset(4)] public MetaToken ExplicitTraitToken;
    [FieldOffset(8)] public ushort VTableSlot;
    [FieldOffset(10)] public ushort Flags;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct DefaultInitRow
{
    [FieldOffset(0)] public MetaToken Target;
    [FieldOffset(4)] public DefaultInitKind Kind;
    [FieldOffset(6)] public ushort Flags;
    [FieldOffset(8)] public uint PayloadOrConstRef;
    [FieldOffset(12)] public uint Length;
}

// ============================================================================
// Debug Section Tables (0x2F..0x32)
// ============================================================================

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct SourceFileRow
{
    [FieldOffset(0)] public uint PathStr;
    [FieldOffset(4)] public uint HashGuid;
    [FieldOffset(8)] public uint Flags;
    [FieldOffset(12)] public uint LineOffsetBlob;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct SourceSpanRow
{
    [FieldOffset(0)] public MetaToken Target;
    [FieldOffset(4)] public uint FileRow;
    [FieldOffset(8)] public uint StartLine;
    [FieldOffset(12)] public uint StartColPacked;
}

[StructLayout(LayoutKind.Explicit, Size = 12)]
public struct SequencePointRow
{
    [FieldOffset(0)] public uint IlOffset;
    [FieldOffset(4)] public uint FileAndLine;
    [FieldOffset(8)] public uint ColInfo;
}

[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct LocalScopeRow
{
    [FieldOffset(0)] public uint FuncBodyRow;
    [FieldOffset(4)] public uint StartIl;
    [FieldOffset(8)] public uint EndIl;
    [FieldOffset(12)] public uint NamesBlob;
}

