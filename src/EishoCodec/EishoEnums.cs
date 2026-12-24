using System;

namespace EishoCodec;

[Flags]
public enum MetaHeaderFlags : uint
{
    None = 0,
    HasMonomorphs = 1u << 0,
    HasAccelerators = 1u << 1,
    HasOpenGenericIl = 1u << 2,
    HasLayouts = 1u << 3,
    HasOwnership = 1u << 4,
    Deterministic = 1u << 5,
    IsPortable = 1u << 6
}

[Flags]
public enum TableDirFlags : ushort
{
    None = 0,
    HasSentinel = 1 << 0,
    SortedByKey = 1 << 1,
    Compressed = 1 << 2
}

[Flags]
public enum SectionFlags : uint
{
    None = 0,
    Required = 1u << 0,
    Strippable = 1u << 1,
    AllocReadOnly = 1u << 2,
    Compressed = 1u << 3,
    Portable = 1u << 4
}

[Flags]
public enum ExtensionFlags : uint
{
    None = 0,
    CompilerOnly = 1u << 0,
    Ignorable = 1u << 1,
    RequiresFrontend = 1u << 2
}

[Flags]
public enum BundleFlags : uint
{
    None = 0,
    IsExecutable = 1u << 0,
    IsPortable = 1u << 1,
    HasNativeCode = 1u << 2,
    Deterministic = 1u << 3
}

[Flags]
public enum NativeCodeMapFlags : uint
{
    None = 0,
    IsFunc = 1u << 0,
    IsGlobal = 1u << 1,
    IsVTable = 1u << 2,
    IsThunk = 1u << 3,
    IsEntry = 1u << 4
}

public enum Accessibility : byte
{
    Private = 0,
    Protected = 1,
    Internal = 2,
    Public = 3
}

[Flags]
public enum ModuleDefFlags : uint
{
    None = 0,
    AllowManaged = 1u << 0,
    IsExecutable = 1u << 1,
    HasEntryPoint = 1u << 2,
    IsStdLib = 1u << 3,
    IsPortable = 1u << 4,
    HasCustomAttrs = 1u << 5
}

[Flags]
public enum ModuleRefFlags : ushort
{
    None = 0,
    Export = 1 << 0,
    Optional = 1 << 1,
    ExternUsing = 1 << 2,
    Direct = 1 << 3
}

public enum TypeKind : byte
{
    Struct = 0,
    Class = 1,
    Trait = 2,
    Attribute = 3,
    Union = 4,
    Enum = 5
}

/// <summary>Common flags stored in <c>TypeDefRow.Flags</c> (bits 0..1 reserved for <see cref="Accessibility"/>).</summary>
[Flags]
public enum TypeFlags : uint
{
    None = 0,
    AccessibilityMask = 0x3u,
    Static = 1u << 2,
    Sealed = 1u << 3,
    Readonly = 1u << 4,
    Unsafe = 1u << 5,
    Intrinsic = 1u << 6,
    Partial = 1u << 7,
    Closed = 1u << 8,
    NonInherit = 1u << 9,
    Const = 1u << 10,
    ConstOnly = 1u << 11,
    Managed = 1u << 12,
    IsCopy = 1u << 13,
    IsMove = 1u << 14,
    IsTriviallyDrop = 1u << 15,
    IsUnsized = 1u << 16,
    IsBlittable = 1u << 17,
    IsReprC = 1u << 18,
    IsExported = 1u << 19
}

public enum DiscriminantPrim : byte
{
    Default = 0,
    I8 = 1,
    U8 = 2,
    I16 = 3,
    U16 = 4,
    I32 = 5,
    U32 = 6,
    I64 = 7,
    U64 = 8,
    I128 = 9,
    U128 = 10,
    ISize = 11,
    USize = 12,
    Bool = 13,
    Char = 14,
    CustomBlob = 15
}

[Flags]
public enum TypeMetaFlags : ushort
{
    None = 0,
    IsGenericDef = 1 << 0,
    HasGenericFields = 1 << 1,
    IsClosureEnv = 1 << 2,
    IsMacroGenerated = 1 << 3,
    HasBaseClause = 1 << 4,
    HasLinearizedBases = 1 << 5,
    HasProperties = 1 << 6,
    HasNestedTypes = 1 << 7,
    HasLayout = 1 << 8,
    HasVTable = 1 << 9,
    HasCustomAttrs = 1 << 10,
    HasIntrinsic = 1 << 11,
    HasGenericConstraints = 1 << 12
}

/// <summary>Common flags stored in <c>FuncDefRow.Flags</c> (bits 0..1 reserved for <see cref="Accessibility"/>).</summary>
[Flags]
public enum FuncFlags : uint
{
    None = 0,
    AccessibilityMask = 0x3u,
    Static = 1u << 2,
    Virtual = 1u << 3,
    Override = 1u << 4,
    Abstract = 1u << 5,
    Readonly = 1u << 6,
    Unsafe = 1u << 7,
    UnsafeOnly = 1u << 8,
    Const = 1u << 9,
    ConstOnly = 1u << 10,
    Extern = 1u << 11,
    Exported = 1u << 12,
    TraitScoped = 1u << 13,
    Intrinsic = 1u << 14,
    Partial = 1u << 15,
    Untagged = 1u << 16,
    Literal = 1u << 17,
    NoReturn = 1u << 18,
    VarArgs = 1u << 19,
    AlwaysInline = 1u << 20,
    NoInline = 1u << 21,
    Cold = 1u << 22,
    AsyncOrGen = 1u << 23
}

public enum SpecialFunctionKind : byte
{
    None = 0,
    Literal = 1,
    Ctor = 2,
    StaticCtor = 3,
    Dtor = 4,
    Deconstruct = 5,
    Operator = 6,
    Lambda = 7,
    DropGlue = 8,
    Thunk = 9
}

public enum CallingConventionKind : byte
{
    Default = 0,
    C = 1,
    StdCall = 2,
    FastCall = 3,
    SysV64 = 4,
    Win64 = 5,
    VectorCall = 6
}

[Flags]
public enum FuncMetaFlags : ushort
{
    None = 0,
    IsGenericDef = 1 << 0,
    HasBody = 1 << 1,
    IsOpenGenericBody = 1 << 2,
    HasCustomAttrs = 1 << 3,
    HasIntrinsic = 1 << 4,
    HasOwnershipSummary = 1 << 5,
    HasDispatchInfo = 1 << 6,
    HasGenericConstraints = 1 << 7,
    HasExceptionClauses = 1 << 8,
    IsMacroGenerated = 1 << 9
}

/// <summary>Packed flags for <c>FieldDefRow</c>, <c>ParamDefRow</c>, <c>ConstDefRow</c>, and <c>GlobalDefRow</c>.</summary>
[Flags]
public enum VarFlags : uint
{
    None = 0,
    DirectAccessMask = 0x3u,
    ExtAccessShift = 2,
    ExtAccessMask = 0x3u << 2,
    Static = 1u << 4,
    Readonly = 1u << 5,
    Const = 1u << 6,
    Mut = 1u << 7,
    Untagged = 1u << 8,
    ThreadLocal = 1u << 9,
    IsVariadicPack = 1u << 10,
    IsGenericDef = 1u << 11,
    HasDefaultInit = 1u << 12,
    HasCustomAttrs = 1u << 13,
    HasIntrinsic = 1u << 14,
    HasGenericConstraints = 1u << 15,
    IsExported = 1u << 16,
    IsAlias = 1u << 17,
    IsVariadic = 1u << 18,
    IsInlineScalar = 1u << 19,
    HasInitFunc = 1u << 20,
    // Bits 24..27 store ReceiverKind (on ParamDef) or ConstantValueKind (on ConstDef)
    SubKindShift = 24,
    SubKindMask = 0xFu << 24
}

[Flags]
public enum AttrFlags : uint
{
    None = 0,
    AccessibilityMask = 0x3u,
    Intrinsic = 1u << 2,
    Const = 1u << 3,
    Repeatable = 1u << 4,
    Inherited = 1u << 5,
    ModuleLevel = 1u << 6,
    CompileTimeOnly = 1u << 7,
    HasCustomAttrs = 1u << 8,
    HasIntrinsic = 1u << 9,
    IsMacroGenerated = 1u << 10
}

public enum ReceiverKind : byte
{
    None = 0,
    Value = 1,
    Alias = 2,
    MutAlias = 3,
    UnsafeAlias = 4,
    MutUnsafeAlias = 5,
    Reference = 6,
    MutReference = 7,
    Pointer = 8,
    MutPointer = 9,
    ManagedReference = 10,
    MutManagedReference = 11
}

public enum GenericParameterKind : byte
{
    Type = 0,
    Integer = 1,
    Float = 2,
    Str = 3,
    Char = 4,
    Constant = 5,
    Lifetime = 6,
    Any = 7
}

[Flags]
public enum GenericParamConstraintFlags : byte
{
    None = 0,
    IsVariadic = 1 << 0,
    HasExplicitLayout = 1 << 1,
    HasExplicitSized = 1 << 2,
    HasExplicitUnsized = 1 << 3,
    HasExplicitObject = 1 << 4,
    HasExplicitClass = 1 << 5,
    HasExplicitManaged = 1 << 6,
    HasExplicitUnmanaged = 1 << 7
}

[Flags]
public enum GenericParamExtraFlags : ushort
{
    None = 0,
    HasExplicitStruct = 1 << 0,
    HasDefault = 1 << 1,
    HasConstantType = 1 << 2
}

public enum VariantKind : byte
{
    EnumUnit = 0,
    EnumTuple = 1,
    EnumStruct = 2,
    UnionMember = 3
}

[Flags]
public enum VariantFlags : byte
{
    None = 0,
    HasExplicitValue = 1 << 0,
    DiscriminantIsConstRow = 1 << 1,
    HasCustomAttrs = 1 << 2
}

[Flags]
public enum AliasFlags : uint
{
    None = 0,
    AccessibilityMask = 0x3u,
    IsGlobalAlias = 1u << 2,
    IsSourceGlobalAlias = 1u << 3,
    IsAbstractAssociatedType = 1u << 4,
    HasCompatibleConstraints = 1u << 5,
    HasDispatchInfo = 1u << 6,
    HasCustomAttrs = 1u << 7
}

[Flags]
public enum BaseClauseFlags : uint
{
    None = 0,
    AccessibilityMask = 0x3u,
    IsDerived = 1u << 2,
    IsVirtual = 1u << 3
}

[Flags]
public enum TraitConformanceFlags : byte
{
    None = 0,
    IsExtension = 1 << 0,
    IsCompilerSynthesized = 1 << 1,
    HasDerivedTemplate = 1 << 2,
    IsInherited = 1 << 3
}

public enum GenericConstraintKind : byte
{
    TypeBound = 0,
    LifetimeOutlives = 1,
    SelfOutlives = 2,
    AssocTypeBound = 3,
    ConstPredicate = 4
}

public enum LifetimeKind : byte
{
    None = 0,
    Static = 1,
    Param = 2,
    Elided = 3,
    Inferred = 4
}

public enum ConstantValueKind : byte
{
    None = 0,
    Unit = 1,
    Bool = 2,
    Int = 3,
    Float = 4,
    Char = 5,
    Str = 6,
    Aggregate = 7
}

[Flags]
public enum FunctionBodyFlags : ushort
{
    None = 0,
    IsOpenGeneric = 1 << 0,
    IsConstEval = 1 << 1,
    HasExceptionClauses = 1 << 2,
    IsAsyncOrGen = 1 << 3,
    IsOptimized = 1 << 4
}

public enum ExceptionClauseKind : uint
{
    Catch = 0,
    Finally = 1,
    Fault = 2,
    DropUnwind = 3
}

[Flags]
public enum TypeInstFlags : uint
{
    None = 0,
    IsExported = 1u << 0,
    IsFullySpecialized = 1u << 1,
    IsSharedCanon = 1u << 2,
    IsComdat = 1u << 3,
    HasGcPointers = 1u << 4,
    IsCopy = 1u << 5,
    IsMove = 1u << 6,
    IsTriviallyDrop = 1u << 7,
    IsUnsized = 1u << 8,
    IsReflectionVisible = 1u << 9
}

[Flags]
public enum FuncInstFlags : uint
{
    None = 0,
    IsExported = 1u << 0,
    IsComdat = 1u << 1,
    IsSharedCanon = 1u << 2,
    IsExternalDef = 1u << 3,
    IsInlinedOnly = 1u << 4,
    HasBody = 1u << 5,
    HasOwnershipSummary = 1u << 6,
    IsDropGlue = 1u << 7,
    IsCtor = 1u << 8,
    IsTrampoline = 1u << 9
}

[Flags]
public enum FieldInstFlags : uint
{
    None = 0,
    IsStatic = 1u << 0,
    IsConst = 1u << 1,
    IsPackElement = 1u << 2,
    IsExported = 1u << 3,
    IsComdat = 1u << 4,
    HasInitFunc = 1u << 5,
    IsReadOnly = 1u << 6
}

[Flags]
public enum GlobalInstFlags : uint
{
    None = 0,
    IsExported = 1u << 0,
    IsComdat = 1u << 1,
    IsThreadLocal = 1u << 2,
    IsReadOnly = 1u << 3,
    HasInitFunc = 1u << 4
}

[Flags]
public enum TypeLayoutFlags : uint
{
    None = 0,
    IsCopy = 1u << 0,
    IsMove = 1u << 1,
    IsTriviallyDrop = 1u << 2,
    IsManaged = 1u << 3,
    IsUnsized = 1u << 4,
    HasGcPointers = 1u << 5,
    IsBlittable = 1u << 6
}

public enum DefaultInitKind : ushort
{
    Const = 0,
    ExprIl = 1,
    PackRecipe = 2
}

/// <summary>Helpers for extracting and packing <see cref="Accessibility"/> and sub-kind values.</summary>
public static class FlagHelpers
{
    public static Accessibility GetAccessibility(uint flags) => (Accessibility)(flags & 0x3u);
    public static uint WithAccessibility(uint flags, Accessibility acc) => (flags & ~0x3u) | ((uint)acc & 0x3u);

    public static Accessibility GetExtAccessibility(VarFlags flags)
        => (Accessibility)(((uint)flags >> (int)VarFlags.ExtAccessShift) & 0x3u);

    public static VarFlags WithExtAccessibility(VarFlags flags, Accessibility acc)
        => (VarFlags)(((uint)flags & ~(uint)VarFlags.ExtAccessMask) | (((uint)acc & 0x3u) << (int)VarFlags.ExtAccessShift));

    public static byte GetSubKind(VarFlags flags)
        => (byte)(((uint)flags >> (int)VarFlags.SubKindShift) & 0xFu);

    public static VarFlags WithSubKind(VarFlags flags, byte subKind)
        => (VarFlags)(((uint)flags & ~(uint)VarFlags.SubKindMask) | (((uint)subKind & 0xFu) << (int)VarFlags.SubKindShift));
}

