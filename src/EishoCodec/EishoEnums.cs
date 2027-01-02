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

/// <summary>
/// Common type flags packed into bits <c>0..47</c> of <c>TypeDefRow.PackedFlags</c>
/// (bits <c>48..55</c> = <c>KindSpecific</c>, bits <c>56..63</c> = <see cref="TypeKind"/>).
/// Identical bit positions across all <see cref="TypeKind"/> values.
/// </summary>
[Flags]
public enum TypeFlags : ulong
{
    None = 0,
    AccessibilityMask = 0x3UL,
    Static = 1UL << 2,
    Sealed = 1UL << 3,
    Readonly = 1UL << 4,
    Unsafe = 1UL << 5,
    Intrinsic = 1UL << 6,
    Partial = 1UL << 7,
    Closed = 1UL << 8,
    NonInherit = 1UL << 9,
    Const = 1UL << 10,
    ConstOnly = 1UL << 11,
    Managed = 1UL << 12,
    IsCopy = 1UL << 13,
    IsMove = 1UL << 14,
    IsTriviallyCopy = 1UL << 15,
    IsTriviallyMove = 1UL << 16,
    IsTriviallyDrop = 1UL << 17,
    HasImplicitAddrOf = 1UL << 18,
    HasCustomNew = 1UL << 19,
    IsUnsized = 1UL << 20,
    IsExported = 1UL << 21,
    IsGenericDef = 1UL << 22,
    HasGenericFields = 1UL << 23,
    IsMacroGenerated = 1UL << 24,
    HasBaseClause = 1UL << 25,
    HasLinearizedBases = 1UL << 26,
    HasProperties = 1UL << 27,
    HasNestedTypes = 1UL << 28,
    HasLayout = 1UL << 29,
    HasVTable = 1UL << 30,
    HasCustomAttrs = 1UL << 31,
    HasGenericConstraints = 1UL << 32,
    // Compatibility aliases for layout flags stored in KindSpecific (kept readable during transition)
    IsBlittable = 1UL << 33,
    IsReprC = 1UL << 34,
    IsClosureEnv = 1UL << 35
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

/// <summary>Per-kind flags stored in <c>TypeDefRow.PackedFlags</c> bits <c>48..55</c> (interpreted strictly by <see cref="TypeKind"/>).</summary>
[Flags]
public enum StructKindFlags : byte
{
    None = 0,
    IsReprC = 1 << 0,
    IsBlittable = 1 << 1,
    IsClosureEnv = 1 << 2,
    IsPacked = 1 << 3
}

[Flags]
public enum ClassKindFlags : byte
{
    None = 0,
    IsAbstract = 1 << 0,
    HasFinalizer = 1 << 1,
    HasVirtualMethods = 1 << 2
}

[Flags]
public enum TraitKindFlags : byte
{
    None = 0,
    IsObjectSafe = 1 << 0,
    IsMarker = 1 << 1,
    IsUnsealed = 1 << 2,
    IsAuto = 1 << 3
}

[Flags]
public enum AttrKindFlags : byte
{
    None = 0,
    Repeatable = 1 << 0,
    Inherited = 1 << 1,
    ModuleLevel = 1 << 2,
    CompileTimeOnly = 1 << 3
}

/// <summary>
/// Common callable flags packed into bits <c>0..47</c> of <c>FuncDefRow.PackedFlags</c>
/// (bits <c>48..51</c> = <c>KindSpecific</c>, bits <c>52..55</c> = <see cref="CallingConventionKind"/>,
/// bits <c>56..63</c> = <see cref="SpecialFunctionKind"/>).
/// </summary>
[Flags]
public enum FuncFlags : ulong
{
    None = 0,
    AccessibilityMask = 0x3UL,
    Static = 1UL << 2,
    Virtual = 1UL << 3,
    Override = 1UL << 4,
    Abstract = 1UL << 5,
    Readonly = 1UL << 6,
    Unsafe = 1UL << 7,
    UnsafeOnly = 1UL << 8,
    Const = 1UL << 9,
    ConstOnly = 1UL << 10,
    Extern = 1UL << 11,
    Exported = 1UL << 12,
    TraitScoped = 1UL << 13,
    Intrinsic = 1UL << 14,
    Partial = 1UL << 15,
    Untagged = 1UL << 16,
    Literal = 1UL << 17,
    NoReturn = 1UL << 18,
    VarArgs = 1UL << 19,
    AlwaysInline = 1UL << 20,
    NoInline = 1UL << 21,
    Cold = 1UL << 22,
    AsyncOrGen = 1UL << 23,
    IsGenericDef = 1UL << 24,
    HasBody = 1UL << 25,
    IsOpenGenericBody = 1UL << 26,
    HasCustomAttrs = 1UL << 27,
    UsesManaged = 1UL << 28,
    HasOwnershipSummary = 1UL << 29,
    HasDispatchInfo = 1UL << 30,
    HasGenericConstraints = 1UL << 31,
    HasExceptionClauses = 1UL << 32,
    IsMacroGenerated = 1UL << 33,
    ReflectsReadOnly = 1UL << 34,
    ReflectsEmit = 1UL << 35,
    ExtAccessShift = 36,
    ExtAccessMask = 0x3UL << 36,
    HasExtAccess = 1UL << 38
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
    Thunk = 9,
    CopyGlue = 10,
    MoveGlue = 11,
    ModuleInit = 12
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
    IsRValueAlias = 1u << 21,
    IsAbstract = 1u << 22,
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
    IsMacroGenerated = 1u << 9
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
    MutManagedReference = 11,
    OutAlias = 12,
    OutReference = 13,
    OutManagedReference = 14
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
    IsVariadic = 1 << 0
}

[Flags]
public enum GenericParamExtraFlags : ushort
{
    None = 0,
    HasDefault = 1 << 1,
    HasConstantType = 1 << 2,
    Covariant = 1 << 3,
    Contravariant = 1 << 4
}

/// <summary>Polarity of a trait bound in a generic <c>where</c> clause or type/extension base clause.</summary>
public enum TraitBoundPolarity : byte
{
    Positive = 0,
    Relaxed = 1,
    Negative = 2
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
    Inferred = 4,
    Bound = 5,
    Placeholder = 6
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
    Aggregate = 7,
    Float128 = 8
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

    public static Accessibility GetExtAccessibility(FuncFlags flags)
        => flags.HasFlag(FuncFlags.HasExtAccess)
            ? (Accessibility)(((ulong)flags >> (int)FuncFlags.ExtAccessShift) & 0x3UL)
            : GetAccessibility((uint)flags);

    public static FuncFlags WithExtAccessibility(FuncFlags flags, Accessibility acc)
        => (FuncFlags)(((ulong)flags & ~(ulong)FuncFlags.ExtAccessMask) | (((ulong)acc & 0x3UL) << (int)FuncFlags.ExtAccessShift) | (ulong)FuncFlags.HasExtAccess);

    public static byte GetSubKind(VarFlags flags)
        => (byte)(((uint)flags >> (int)VarFlags.SubKindShift) & 0xFu);

    public static VarFlags WithSubKind(VarFlags flags, byte subKind)
        => (VarFlags)(((uint)flags & ~(uint)VarFlags.SubKindMask) | (((uint)subKind & 0xFu) << (int)VarFlags.SubKindShift));
}

