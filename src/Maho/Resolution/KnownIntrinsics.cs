using System;
using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Canonical registry of compiler-recognized intrinsic type, attribute, function, property, and operator names.</summary>
internal static class KnownIntrinsics
{
    public const string IntrinsicTypeAttribute = "IntrinsicType";
    public const string IntrinsicFunctionAttribute = "IntrinsicFunction";
    public const string IntrinsicPropertyAttribute = "IntrinsicProperty";
    public const string OperatorFunctionAttribute = "OperatorFunction";
    public const string IntrinsicMacroAttribute = "IntrinsicMacro";
    public const string IntrinsicConstTypeAttribute = "IntrinsicConstType";
    public const string IntrinsicConstFuncAttribute = "IntrinsicConstFunc";
    public const string IntrinsicConstPropertyAttribute = "IntrinsicConstProperty";
    public const string DeriveHelperAttribute = "DeriveHelper";
    public const string CallingConventionAttribute = "CallingConvention";
    public const string ExportAttribute = "Export";
    public const string ImportAttribute = "Import";
    public const string ReflectsReadOnlyAttribute = "ReflectsReadOnly";
    public const string ReflectsEmitAttribute = "ReflectsEmit";
    public const string MustUseAttribute = "MustUse";
    public const string MacroDerive = "Derive";

    public static readonly HashSet<string> KnownIntrinsicMacroKinds = new(StringComparer.Ordinal)
    {
        "Quote",
        "QuoteSpanned",
        "Concat",
        "File",
        "Line",
        "Column",
        MacroDerive
    };

    // Compile-time intrinsic types ([IntrinsicConstType("...")])
    public const string ConstTokenStream = "TokenStream";
    public const string ConstTokenTree = "TokenTree";
    public const string ConstMacroSpan = "MacroSpan";
    public const string ConstMacroIdent = "MacroIdent";
    public const string ConstMacroDelimiter = "MacroDelimiter";
    public const string ConstDiagnosticBuilder = "DiagnosticBuilder";
    public const string ConstTarget = "Target";

    // Signed Integers
    public const string Int8 = "Int8";
    public const string Int16 = "Int16";
    public const string Int32 = "Int32";
    public const string Int64 = "Int64";
    public const string Int128 = "Int128";
    public const string NInt = "NInt";

    // Unsigned Integers
    public const string UInt8 = "UInt8";
    public const string UInt16 = "UInt16";
    public const string UInt32 = "UInt32";
    public const string UInt64 = "UInt64";
    public const string UInt128 = "UInt128";
    public const string NUInt = "NUInt";

    // Floating-Point
    public const string Float16 = "Float16";
    public const string Float32 = "Float32";
    public const string Float64 = "Float64";
    public const string Float128 = "Float128";

    // Primitives
    public const string Bool = "Bool";
    public const string Char = "Char";
    public const string Str = "Str";
    public const string Never = "Never";
    public const string Throwable = "Throwable";

    // Value types, Objects, and Callables
    public const string Object = "Object";
    public const string Class = "Class";
    public const string Struct = "Struct";
    public const string Enum = "Enum";
    public const string Function = "Function";
    public const string Method = "Method";
    public const string Tuple = "Tuple";

    // Pointer and Reference
    public const string Pointer = "Pointer";
    public const string MutablePointer = "MutablePointer";
    public const string Reference = "Reference";
    public const string MutableReference = "MutableReference";
    public const string OutReference = "OutReference";
    public const string ManagedReference = "ManagedReference";
    public const string MutableManagedReference = "MutableManagedReference";
    public const string ManagedOutReference = "ManagedOutReference";
    public const string MaybeUninit = "MaybeUninit";
    public const string Metadata = "Metadata";
    public const string TypeInfo = "TypeInfo";

    // Layout and Runtime Boundary constraints
    public const string Layout = "Layout";
    public const string Sized = "Sized";
    public const string Managed = "Managed";

    // Ownership transfer constraints
    public const string Transfer = "Transfer";
    public const string Move = "Move";
    public const string Copy = "Copy";

    // Slices, Arrays, Optional, and Ranges
    public const string Slice = "Slice";
    public const string Array = "Array";
    public const string Optional = "Optional";
    public const string Range = "Range";
    public const string RangeInclusive = "RangeInclusive";
    public const string RangeFrom = "RangeFrom";
    public const string RangeFromChecked = "RangeFromChecked";
    public const string RangeFromCheckedInclusive = "RangeFromCheckedInclusive";
    public const string RangeTo = "RangeTo";
    public const string RangeToInclusive = "RangeToInclusive";
    public const string RangeFull = "RangeFull";
    public const string SteppingRange = "SteppingRange";
    public const string SteppingRangeInclusive = "SteppingRangeInclusive";
    public const string CheckedSteppingRange = "CheckedSteppingRange";
    public const string CheckedSteppingRangeInclusive = "CheckedSteppingRangeInclusive";

    // Operator Full Names
    public const string OpAddition = "Addition";
    public const string OpSubtraction = "Subtraction";
    public const string OpMultiplication = "Multiplication";
    public const string OpDivision = "Division";
    public const string OpRemainder = "Remainder";
    public const string OpBitwiseAnd = "BitwiseAnd";
    public const string OpBitwiseOr = "BitwiseOr";
    public const string OpBitwiseXor = "BitwiseXor";
    public const string OpLeftShift = "LeftShift";
    public const string OpRightShift = "RightShift";
    public const string OpRotateLeft = "RotateLeft";
    public const string OpRotateRight = "RotateRight";
    public const string OpEquality = "Equality";
    public const string OpInequality = "Inequality";
    public const string OpLessThan = "LessThan";
    public const string OpLessThanOrEqual = "LessThanOrEqual";
    public const string OpGreaterThan = "GreaterThan";
    public const string OpGreaterThanOrEqual = "GreaterThanOrEqual";
    public const string OpLogicalAnd = "LogicalAnd";
    public const string OpLogicalOr = "LogicalOr";

    public const string OpUnaryNegation = "UnaryNegation";
    public const string OpUnaryPositive = "UnaryPositive";
    public const string OpLogicalNot = "LogicalNot";
    public const string OpBitwiseNot = "BitwiseNot";

    public const string OpAddressOf = "AddressOf";
    public const string OpAddressOfMut = "AddressOfMut";
    public const string OpAddressOfOut = "AddressOfOut";
    public const string OpDereference = "Dereference";
    public const string OpIndirectMemberAccess = "IndirectMemberAccess";
    public const string OpIndirectMemberAccessMut = "IndirectMemberAccessMut";
    public const string OpIndexerGetter = "IndexerGetter";
    public const string OpIndexerSetter = "IndexerSetter";
    public const string OpGenericGet = "GenericGet";
    public const string OpGenericGetMut = "GenericGetMut";
    public const string OpGenericSet = "GenericSet";

    public const string OpAdditionAssignment = "AdditionAssignment";
    public const string OpSubtractionAssignment = "SubtractionAssignment";
    public const string OpMultiplicationAssignment = "MultiplicationAssignment";
    public const string OpDivisionAssignment = "DivisionAssignment";
    public const string OpRemainderAssignment = "RemainderAssignment";
    public const string OpBitwiseAndAssignment = "BitwiseAndAssignment";
    public const string OpBitwiseOrAssignment = "BitwiseOrAssignment";
    public const string OpBitwiseXorAssignment = "BitwiseXorAssignment";
    public const string OpLeftShiftAssignment = "LeftShiftAssignment";
    public const string OpRightShiftAssignment = "RightShiftAssignment";
    public const string OpRotateLeftAssignment = "RotateLeftAssignment";
    public const string OpRotateRightAssignment = "RotateRightAssignment";

    public const string OpConstructor = "Constructor";
    public const string OpAsyncConstructor = "AsyncConstructor";
    public const string OpDestructor = "Destructor";
    public const string PureDeref = "PureDeref";
    public const string MayDangle = "MayDangle";
    public const string AllowUninit = "AllowUninit";
    public const string WhenInitOnly = "WhenInitOnly";
    public const string Future = "Future";
    public const string AsyncIterator = "AsyncIterator";
    public const string Poll = "Poll";
    public const string PollNext = "PollNext";
    public const string OpFinalizer = "Finalizer";
    public const string OpImplicitCast = "ImplicitCast";
    public const string OpExplicitCast = "ExplicitCast";

    // Managed operator counterparts (declared on 'managed trait' only)
    public const string OpManagedAddition = "ManagedAddition";
    public const string OpManagedSubtraction = "ManagedSubtraction";
    public const string OpManagedMultiplication = "ManagedMultiplication";
    public const string OpManagedDivision = "ManagedDivision";
    public const string OpManagedRemainder = "ManagedRemainder";
    public const string OpManagedBitwiseAnd = "ManagedBitwiseAnd";
    public const string OpManagedBitwiseOr = "ManagedBitwiseOr";
    public const string OpManagedBitwiseXor = "ManagedBitwiseXor";
    public const string OpManagedLeftShift = "ManagedLeftShift";
    public const string OpManagedRightShift = "ManagedRightShift";
    public const string OpManagedRotateLeft = "ManagedRotateLeft";
    public const string OpManagedRotateRight = "ManagedRotateRight";
    public const string OpManagedEquality = "ManagedEquality";
    public const string OpManagedInequality = "ManagedInequality";
    public const string OpManagedLessThan = "ManagedLessThan";
    public const string OpManagedLessThanOrEqual = "ManagedLessThanOrEqual";
    public const string OpManagedGreaterThan = "ManagedGreaterThan";
    public const string OpManagedGreaterThanOrEqual = "ManagedGreaterThanOrEqual";
    public const string OpManagedLogicalAnd = "ManagedLogicalAnd";
    public const string OpManagedLogicalOr = "ManagedLogicalOr";
    public const string OpManagedUnaryNegation = "ManagedUnaryNegation";
    public const string OpManagedUnaryPositive = "ManagedUnaryPositive";
    public const string OpManagedLogicalNot = "ManagedLogicalNot";
    public const string OpManagedBitwiseNot = "ManagedBitwiseNot";
    public const string OpManagedIndexerGetter = "ManagedIndexerGetter";
    public const string OpManagedIndexerSetter = "ManagedIndexerSetter";
    public const string OpManagedDereference = "ManagedDereference";
    public const string OpManagedIndirectMemberAccess = "ManagedIndirectMemberAccess";
    public const string OpManagedIndirectMemberAccessMut = "ManagedIndirectMemberAccessMut";
    public const string OpManagedImplicitCast = "ManagedImplicitCast";
    public const string OpManagedExplicitCast = "ManagedExplicitCast";
    public const string OpManagedIterator = "ManagedIterator";
    public const string OpManagedIterable = "ManagedIterable";
    public const string OpNew = "New";
    public const string OpCopy = "Copy";
    public const string OpMove = "Move";
    public const string OpCallable = "Callable";
    public const string OpCallableMut = "CallableMut";
    public const string OpCallableOnce = "CallableOnce";
    public const string OpUnwrap = "Unwrap";
    public const string OpTry = "Try";
    public const string OpCollectionAdd = "CollectionAdd";
    public const string OpCollectionWith = "CollectionWith";
    public const string OpDeconstruct = "Deconstruct";
    public const string OpDeconstructMut = "DeconstructMut";
    public const string OpIterable = "Iterable";
    public const string OpIterator = "Iterator";
    public const string OpOwningDeref = "OwningDeref";
    public const string OpStaticConstructor = "StaticConstructor";
    public const string StaticConstructor = "StaticConstructor";
    public const string OpManagedNew = "ManagedNew";
    public const string OpManagedConstructor = "ManagedConstructor";
    public const string OpManagedStaticConstructor = "ManagedStaticConstructor";

    // Standard Intrinsic Function Contract Literals
    public const string FnFunctionInvoke = "Function.Invoke(TParams...)";
    public const string FnReferenceDeref = "Reference.Deref()";
    public const string FnMutableReferenceDeref = "MutableReference.Deref()";
    public const string FnOutReferenceDeref = "OutReference.Deref()";
    public const string FnPointerDeref = "Pointer.Deref()";
    public const string FnMutablePointerDeref = "MutablePointer.Deref()";
    public const string FnManagedReferenceDeref = "ManagedReference.Deref()";
    public const string FnMutableManagedReferenceDeref = "MutableManagedReference.Deref()";
    public const string FnStructAddressOf = "Struct.AddressOf()";
    public const string FnStructAddressOfMut = "Struct.AddressOfMut()";
    public const string FnStructAddressOfOut = "Struct.AddressOfOut()";
    public const string FnStructNew = "Struct.New()";
    public const string FnStructDefaultInit = "Struct.DefaultInit()";
    public const string FnClassNew = "Class.New()";
    public const string FnClassDefaultInit = "Class.DefaultInit()";
    public const string FnReferenceArrow = "Reference.Arrow()";
    public const string FnMutableReferenceArrow = "MutableReference.Arrow()";
    public const string FnOutReferenceArrow = "OutReference.Arrow()";
    public const string FnOutReferenceCastMutPtr = "OutReference.Cast<T mut*>()";
    public const string FnPointerArrow = "Pointer.Arrow()";
    public const string FnMutablePointerArrow = "MutablePointer.Arrow()";
    public const string FnManagedReferenceArrow = "ManagedReference.Arrow()";
    public const string FnMutableManagedReferenceArrow = "MutableManagedReference.Arrow()";
    public const string FnBoolLogicalAnd = "Bool.LogicalAnd(Bool)";
    public const string FnBoolLogicalOr = "Bool.LogicalOr(Bool)";
    public const string FnBoolLogicalNot = "Bool.LogicalNot()";
    public const string FnBoolBitwiseAnd = "Bool.BitwiseAnd(Bool)";
    public const string FnBoolBitwiseOr = "Bool.BitwiseOr(Bool)";
    public const string FnBoolBitwiseXor = "Bool.BitwiseXor(Bool)";
    public const string FnBoolBitwiseNot = "Bool.BitwiseNot()";
    public const string FnStructAssign = "Struct.Assign()";
    public const string FnTupleDeconstruct = "Tuple.Deconstruct()";
    public const string FnTupleDeconstructMut = "Tuple.DeconstructMut()";
    public const string FnDropInPlace = "Memory.DropInPlace";
    public const string FnUninit = "Memory.Uninit";
    public const string FnZeroed = "Memory.Zeroed";
    public const string FnWriteUninit = "Ptr.WriteUninit";
    public const string FnMemoryCopy = "Memory.Copy";
    public const string FnMemoryMove = "Memory.Move";
    public const string FnMemorySet = "Memory.Set";
    public const string FnMemoryCompare = "Memory.Compare";
    public const string FnReinterpAs = "Memory.ReinterpAs";
    public const string FnTransmute = "Memory.Transmute";
    public const string FnAtomicLoad = "Atomic.Load";
    public const string FnAtomicStore = "Atomic.Store";
    public const string FnAtomicExchange = "Atomic.Exchange";
    public const string FnAtomicCompareExchange = "Atomic.CompareExchange";
    public const string FnAtomicFetchAdd = "Atomic.FetchAdd";
    public const string FnAtomicFetchSub = "Atomic.FetchSub";
    public const string FnAtomicFetchAnd = "Atomic.FetchAnd";
    public const string FnAtomicFetchOr = "Atomic.FetchOr";
    public const string FnAtomicFetchXor = "Atomic.FetchXor";
    public const string FnAtomicFence = "Atomic.Fence";
    public const string FnInt32Add = "Int32.Add(Int32)";
    public const string FnInt32Sub = "Int32.Subtract(Int32)";
    public const string FnInt32Mul = "Int32.Multiply(Int32)";
    public const string FnInt32Div = "Int32.Divide(Int32)";
    public const string FnInt32Rem = "Int32.Remainder(Int32)";
    public const string FnInt32Equals = "Int32.Equals(Int32)";
    public const string FnInt32NotEquals = "Int32.NotEquals(Int32)";
    public const string FnInt32LessThan = "Int32.LessThan(Int32)";
    public const string FnInt32LessThanOrEqual = "Int32.LessThanOrEqual(Int32)";
    public const string FnInt32GreaterThan = "Int32.GreaterThan(Int32)";
    public const string FnInt32GreaterThanOrEqual = "Int32.GreaterThanOrEqual(Int32)";
    public const string FnInt32BitwiseAnd = "Int32.BitwiseAnd(Int32)";
    public const string FnInt32BitwiseOr = "Int32.BitwiseOr(Int32)";
    public const string FnInt32BitwiseXor = "Int32.BitwiseXor(Int32)";
    public const string FnInt32LeftShift = "Int32.LeftShift(Int32)";
    public const string FnInt32RightShift = "Int32.RightShift(Int32)";
    public const string FnInt32UnaryNegation = "Int32.UnaryNegation()";
    public const string FnInt32UnaryPositive = "Int32.UnaryPositive()";
    public const string FnInt32BitwiseNot = "Int32.BitwiseNot()";

    /// <summary>
    /// Attempts to resolve a built-in compile-time-only method on an unconstrained <c>const</c> literal type
    /// (such as <c>ToConstStr()</c> on <c>const int</c>, <c>const float</c>, <c>const char</c>, or <c>const str</c>).
    /// </summary>
    internal static bool TryGetBuiltInConstLiteralMethodReturn(
        CompileTimeLiteralKind receiverKind,
        ReadOnlySpan<byte> memberName,
        out CompileTimeLiteralKind returnKind)
    {
        if (memberName.SequenceEqual("ToConstStr"u8) &&
            receiverKind is CompileTimeLiteralKind.Int or CompileTimeLiteralKind.Float
                or CompileTimeLiteralKind.Char or CompileTimeLiteralKind.Str)
        {
            returnKind = CompileTimeLiteralKind.Str;
            return true;
        }

        returnKind = default;
        return false;
    }

    internal static bool TryGetBuiltInConstLiteralMethodReturn(
        CompileTimeLiteralKind receiverKind,
        ReadOnlySpan<char> memberName,
        out CompileTimeLiteralKind returnKind)
    {
        if (memberName.SequenceEqual("ToConstStr") &&
            receiverKind is CompileTimeLiteralKind.Int or CompileTimeLiteralKind.Float
                or CompileTimeLiteralKind.Char or CompileTimeLiteralKind.Str)
        {
            returnKind = CompileTimeLiteralKind.Str;
            return true;
        }

        returnKind = default;
        return false;
    }

    public static readonly HashSet<string> AllKnownTypes =
    [
        Int8, Int16, Int32, Int64, Int128, NInt,
        UInt8, UInt16, UInt32, UInt64, UInt128, NUInt,
        Float16, Float32, Float64, Float128,
        Bool, Char, Str, Never,
        Layout, Sized, Managed,
        Transfer, Move, Copy,
        Object, Class, Struct, Enum, Function, Method, Tuple,
        Pointer, MutablePointer, Reference, MutableReference, OutReference, ManagedReference, MutableManagedReference, ManagedOutReference, MaybeUninit, Metadata, TypeInfo,
        Slice, Array, Optional, Throwable, Future, AsyncIterator, PureDeref,
        Range, RangeInclusive, RangeFrom, RangeFromChecked, RangeFromCheckedInclusive, RangeTo, RangeToInclusive, RangeFull, SteppingRange, SteppingRangeInclusive, CheckedSteppingRange, CheckedSteppingRangeInclusive
    ];

    public static readonly HashSet<string> AllKnownConstTypes =
    [
        ConstTokenStream, ConstTokenTree, ConstMacroSpan,
        ConstMacroIdent, ConstMacroDelimiter, ConstDiagnosticBuilder, ConstTarget
    ];

    public static readonly HashSet<string> IntegerTypes =
    [
        Int8, Int16, Int32, Int64, Int128, NInt,
        UInt8, UInt16, UInt32, UInt64, UInt128, NUInt
    ];

    public static readonly HashSet<string> FloatTypes =
    [
        Float16, Float32, Float64, Float128
    ];

    /// <summary>Determines whether the given intrinsic type name is a known signed or unsigned integer primitive.</summary>
    public static bool IsIntegerType(string name) => IntegerTypes.Contains(name);
    /// <summary>Determines whether the given intrinsic type name is a known floating-point primitive.</summary>
    public static bool IsFloatType(string name) => FloatTypes.Contains(name);

    public static readonly HashSet<string> ZeroInstanceFieldPrimitives =
    [
        Int8, Int16, Int32, Int64, Int128, NInt,
        UInt8, UInt16, UInt32, UInt64, UInt128, NUInt,
        Float16, Float32, Float64, Float128,
        Bool, Char, Never,
        Struct, Enum, Tuple,
        Metadata, Throwable
    ];

    public static readonly HashSet<string> AllOperatorNames =
    [
        OpAddition, OpSubtraction, OpMultiplication, OpDivision, OpRemainder,
        OpBitwiseAnd, OpBitwiseOr, OpBitwiseXor, OpLeftShift, OpRightShift,
        OpRotateLeft, OpRotateRight, OpEquality, OpInequality,
        OpLessThan, OpLessThanOrEqual, OpGreaterThan, OpGreaterThanOrEqual,
        OpLogicalAnd, OpLogicalOr,
        OpUnaryNegation, OpUnaryPositive, OpLogicalNot, OpBitwiseNot,
        OpAddressOf, OpAddressOfMut, OpAddressOfOut, OpDereference, OpIndirectMemberAccess, OpIndirectMemberAccessMut,
        OpIndexerGetter, OpIndexerSetter,
        OpGenericGet, OpGenericGetMut, OpGenericSet,
        OpAdditionAssignment, OpSubtractionAssignment, OpMultiplicationAssignment,
        OpDivisionAssignment, OpRemainderAssignment,
        OpBitwiseAndAssignment, OpBitwiseOrAssignment, OpBitwiseXorAssignment,
        OpLeftShiftAssignment, OpRightShiftAssignment,
        OpRotateLeftAssignment, OpRotateRightAssignment,
        OpConstructor, OpDestructor, OpFinalizer, OpImplicitCast, OpExplicitCast,
        OpManagedAddition, OpManagedSubtraction, OpManagedMultiplication, OpManagedDivision, OpManagedRemainder,
        OpManagedBitwiseAnd, OpManagedBitwiseOr, OpManagedBitwiseXor, OpManagedLeftShift, OpManagedRightShift, OpManagedRotateLeft, OpManagedRotateRight,
        OpManagedEquality, OpManagedInequality, OpManagedLessThan, OpManagedLessThanOrEqual, OpManagedGreaterThan, OpManagedGreaterThanOrEqual,
        OpManagedLogicalAnd, OpManagedLogicalOr,
        OpManagedUnaryNegation, OpManagedUnaryPositive, OpManagedLogicalNot, OpManagedBitwiseNot,
        OpManagedIndexerGetter, OpManagedIndexerSetter,
        OpManagedDereference, OpManagedIndirectMemberAccess, OpManagedIndirectMemberAccessMut,
        OpManagedImplicitCast, OpManagedExplicitCast,
        OpManagedIterator, OpManagedIterable,
        OpManagedNew, OpManagedConstructor, OpManagedStaticConstructor,
        OpAsyncConstructor,
        OpNew, OpCopy, OpMove, OpCallable, OpCallableMut, OpCallableOnce,
        OpUnwrap, OpTry,
        OpCollectionAdd, OpCollectionWith,
        OpDeconstruct, OpDeconstructMut,
        OpIterable, OpIterator, OpOwningDeref,
        OpStaticConstructor
    ];

    /// <summary>
    /// Maps a canonical operator name (e.g., <c>Addition</c>) to its <see cref="OperatorKind"/> value.
    /// </summary>
    /// <param name="name">The operator name span to look up.</param>
    /// <param name="kind">Receives the matching <see cref="OperatorKind"/>, or <see cref="OperatorKind.None"/> if unrecognized.</param>
    /// <returns><c>true</c> if <paramref name="name"/> is a known operator name; otherwise <c>false</c>.</returns>
    public static bool TryGetOperatorKind(ReadOnlySpan<char> name, out OperatorKind kind)
    {
        switch (name)
        {
            case OpAddition: kind = OperatorKind.Addition; return true;
            case OpSubtraction: kind = OperatorKind.Subtraction; return true;
            case OpMultiplication: kind = OperatorKind.Multiplication; return true;
            case OpDivision: kind = OperatorKind.Division; return true;
            case OpRemainder: kind = OperatorKind.Remainder; return true;
            case OpBitwiseAnd: kind = OperatorKind.BitwiseAnd; return true;
            case OpBitwiseOr: kind = OperatorKind.BitwiseOr; return true;
            case OpBitwiseXor: kind = OperatorKind.BitwiseXor; return true;
            case OpLeftShift: kind = OperatorKind.LeftShift; return true;
            case OpRightShift: kind = OperatorKind.RightShift; return true;
            case OpRotateLeft: kind = OperatorKind.RotateLeft; return true;
            case OpRotateRight: kind = OperatorKind.RotateRight; return true;
            case OpEquality: kind = OperatorKind.Equality; return true;
            case OpInequality: kind = OperatorKind.Inequality; return true;
            case OpLessThan: kind = OperatorKind.LessThan; return true;
            case OpLessThanOrEqual: kind = OperatorKind.LessThanOrEqual; return true;
            case OpGreaterThan: kind = OperatorKind.GreaterThan; return true;
            case OpGreaterThanOrEqual: kind = OperatorKind.GreaterThanOrEqual; return true;
            case OpLogicalAnd: kind = OperatorKind.LogicalAnd; return true;
            case OpLogicalOr: kind = OperatorKind.LogicalOr; return true;
            case OpUnaryNegation: kind = OperatorKind.UnaryNegation; return true;
            case OpUnaryPositive: kind = OperatorKind.UnaryPositive; return true;
            case OpLogicalNot: kind = OperatorKind.LogicalNot; return true;
            case OpBitwiseNot: kind = OperatorKind.BitwiseNot; return true;
            case OpAddressOf: kind = OperatorKind.AddressOf; return true;
            case OpAddressOfMut: kind = OperatorKind.AddressOfMut; return true;
            case OpAddressOfOut: kind = OperatorKind.AddressOfOut; return true;
            case OpDereference: kind = OperatorKind.Dereference; return true;
            case OpIndirectMemberAccess: kind = OperatorKind.IndirectMemberAccess; return true;
            case OpIndirectMemberAccessMut: kind = OperatorKind.IndirectMemberAccessMut; return true;
            case OpIndexerGetter: kind = OperatorKind.IndexerGetter; return true;
            case OpIndexerSetter: kind = OperatorKind.IndexerSetter; return true;
            case OpGenericGet: kind = OperatorKind.GenericGet; return true;
            case OpGenericGetMut: kind = OperatorKind.GenericGetMut; return true;
            case OpGenericSet: kind = OperatorKind.GenericSet; return true;
            case OpAdditionAssignment: kind = OperatorKind.AdditionAssignment; return true;
            case OpSubtractionAssignment: kind = OperatorKind.SubtractionAssignment; return true;
            case OpMultiplicationAssignment: kind = OperatorKind.MultiplicationAssignment; return true;
            case OpDivisionAssignment: kind = OperatorKind.DivisionAssignment; return true;
            case OpRemainderAssignment: kind = OperatorKind.RemainderAssignment; return true;
            case OpBitwiseAndAssignment: kind = OperatorKind.BitwiseAndAssignment; return true;
            case OpBitwiseOrAssignment: kind = OperatorKind.BitwiseOrAssignment; return true;
            case OpBitwiseXorAssignment: kind = OperatorKind.BitwiseXorAssignment; return true;
            case OpLeftShiftAssignment: kind = OperatorKind.LeftShiftAssignment; return true;
            case OpRightShiftAssignment: kind = OperatorKind.RightShiftAssignment; return true;
            case OpRotateLeftAssignment: kind = OperatorKind.RotateLeftAssignment; return true;
            case OpRotateRightAssignment: kind = OperatorKind.RotateRightAssignment; return true;
            case OpConstructor: kind = OperatorKind.Constructor; return true;
            case OpAsyncConstructor: kind = OperatorKind.AsyncConstructor; return true;
            case OpDestructor: kind = OperatorKind.Destructor; return true;
            case OpFinalizer: kind = OperatorKind.Finalizer; return true;
            case OpImplicitCast: kind = OperatorKind.ImplicitCast; return true;
            case OpExplicitCast: kind = OperatorKind.ExplicitCast; return true;
            case OpManagedAddition: kind = OperatorKind.ManagedAddition; return true;
            case OpManagedSubtraction: kind = OperatorKind.ManagedSubtraction; return true;
            case OpManagedMultiplication: kind = OperatorKind.ManagedMultiplication; return true;
            case OpManagedDivision: kind = OperatorKind.ManagedDivision; return true;
            case OpManagedRemainder: kind = OperatorKind.ManagedRemainder; return true;
            case OpManagedBitwiseAnd: kind = OperatorKind.ManagedBitwiseAnd; return true;
            case OpManagedBitwiseOr: kind = OperatorKind.ManagedBitwiseOr; return true;
            case OpManagedBitwiseXor: kind = OperatorKind.ManagedBitwiseXor; return true;
            case OpManagedLeftShift: kind = OperatorKind.ManagedLeftShift; return true;
            case OpManagedRightShift: kind = OperatorKind.ManagedRightShift; return true;
            case OpManagedRotateLeft: kind = OperatorKind.ManagedRotateLeft; return true;
            case OpManagedRotateRight: kind = OperatorKind.ManagedRotateRight; return true;
            case OpManagedEquality: kind = OperatorKind.ManagedEquality; return true;
            case OpManagedInequality: kind = OperatorKind.ManagedInequality; return true;
            case OpManagedLessThan: kind = OperatorKind.ManagedLessThan; return true;
            case OpManagedLessThanOrEqual: kind = OperatorKind.ManagedLessThanOrEqual; return true;
            case OpManagedGreaterThan: kind = OperatorKind.ManagedGreaterThan; return true;
            case OpManagedGreaterThanOrEqual: kind = OperatorKind.ManagedGreaterThanOrEqual; return true;
            case OpManagedLogicalAnd: kind = OperatorKind.ManagedLogicalAnd; return true;
            case OpManagedLogicalOr: kind = OperatorKind.ManagedLogicalOr; return true;
            case OpManagedUnaryNegation: kind = OperatorKind.ManagedUnaryNegation; return true;
            case OpManagedUnaryPositive: kind = OperatorKind.ManagedUnaryPositive; return true;
            case OpManagedLogicalNot: kind = OperatorKind.ManagedLogicalNot; return true;
            case OpManagedBitwiseNot: kind = OperatorKind.ManagedBitwiseNot; return true;
            case OpManagedIndexerGetter: kind = OperatorKind.ManagedIndexerGetter; return true;
            case OpManagedIndexerSetter: kind = OperatorKind.ManagedIndexerSetter; return true;
            case OpManagedDereference: kind = OperatorKind.ManagedDereference; return true;
            case OpManagedIndirectMemberAccess: kind = OperatorKind.ManagedIndirectMemberAccess; return true;
            case OpManagedIndirectMemberAccessMut: kind = OperatorKind.ManagedIndirectMemberAccessMut; return true;
            case OpManagedImplicitCast: kind = OperatorKind.ManagedImplicitCast; return true;
            case OpManagedExplicitCast: kind = OperatorKind.ManagedExplicitCast; return true;
            case OpManagedIterator: kind = OperatorKind.ManagedIterator; return true;
            case OpManagedIterable: kind = OperatorKind.ManagedIterable; return true;
            case OpNew: kind = OperatorKind.New; return true;
            case OpCopy: kind = OperatorKind.Copy; return true;
            case OpMove: kind = OperatorKind.Move; return true;
            case OpCallable: kind = OperatorKind.Callable; return true;
            case OpCallableMut: kind = OperatorKind.CallableMut; return true;
            case OpCallableOnce: kind = OperatorKind.CallableOnce; return true;
            case OpUnwrap: kind = OperatorKind.Unwrap; return true;
            case OpTry: kind = OperatorKind.Try; return true;
            case OpCollectionAdd: kind = OperatorKind.CollectionAdd; return true;
            case OpCollectionWith: kind = OperatorKind.CollectionWith; return true;
            case OpDeconstruct: kind = OperatorKind.Deconstruct; return true;
            case OpDeconstructMut: kind = OperatorKind.DeconstructMut; return true;
            case OpIterable: kind = OperatorKind.Iterable; return true;
            case OpIterator: kind = OperatorKind.Iterator; return true;
            case OpOwningDeref: kind = OperatorKind.OwningDeref; return true;
            case OpStaticConstructor: kind = OperatorKind.StaticConstructor; return true;
            case OpManagedNew: kind = OperatorKind.ManagedNew; return true;
            case OpManagedConstructor: kind = OperatorKind.ManagedConstructor; return true;
            case OpManagedStaticConstructor: kind = OperatorKind.ManagedStaticConstructor; return true;
            default:
                kind = OperatorKind.None;
                return false;
        }
    }

    /// <summary>
    /// Returns the canonical operator name string for the given <see cref="OperatorKind"/>, or an empty string if unmapped.
    /// </summary>
    /// <param name="kind">The operator kind to convert.</param>
    /// <returns>The canonical operator name, or <see cref="string.Empty"/> if <paramref name="kind"/> has no canonical name.</returns>
    public static string GetOperatorName(OperatorKind kind) => kind switch
    {
        OperatorKind.Addition => OpAddition,
        OperatorKind.Subtraction => OpSubtraction,
        OperatorKind.Multiplication => OpMultiplication,
        OperatorKind.Division => OpDivision,
        OperatorKind.Remainder => OpRemainder,
        OperatorKind.BitwiseAnd => OpBitwiseAnd,
        OperatorKind.BitwiseOr => OpBitwiseOr,
        OperatorKind.BitwiseXor => OpBitwiseXor,
        OperatorKind.LeftShift => OpLeftShift,
        OperatorKind.RightShift => OpRightShift,
        OperatorKind.RotateLeft => OpRotateLeft,
        OperatorKind.RotateRight => OpRotateRight,
        OperatorKind.Equality => OpEquality,
        OperatorKind.Inequality => OpInequality,
        OperatorKind.LessThan => OpLessThan,
        OperatorKind.LessThanOrEqual => OpLessThanOrEqual,
        OperatorKind.GreaterThan => OpGreaterThan,
        OperatorKind.GreaterThanOrEqual => OpGreaterThanOrEqual,
        OperatorKind.LogicalAnd => OpLogicalAnd,
        OperatorKind.LogicalOr => OpLogicalOr,
        OperatorKind.UnaryNegation => OpUnaryNegation,
        OperatorKind.UnaryPositive => OpUnaryPositive,
        OperatorKind.LogicalNot => OpLogicalNot,
        OperatorKind.BitwiseNot => OpBitwiseNot,
        OperatorKind.AddressOf => OpAddressOf,
        OperatorKind.AddressOfMut => OpAddressOfMut,
        OperatorKind.AddressOfOut => OpAddressOfOut,
        OperatorKind.Dereference => OpDereference,
        OperatorKind.IndirectMemberAccess => OpIndirectMemberAccess,
        OperatorKind.IndirectMemberAccessMut => OpIndirectMemberAccessMut,
        OperatorKind.IndexerGetter => OpIndexerGetter,
        OperatorKind.IndexerSetter => OpIndexerSetter,
        OperatorKind.GenericGet => OpGenericGet,
        OperatorKind.GenericGetMut => OpGenericGetMut,
        OperatorKind.GenericSet => OpGenericSet,
        OperatorKind.AdditionAssignment => OpAdditionAssignment,
        OperatorKind.SubtractionAssignment => OpSubtractionAssignment,
        OperatorKind.MultiplicationAssignment => OpMultiplicationAssignment,
        OperatorKind.DivisionAssignment => OpDivisionAssignment,
        OperatorKind.RemainderAssignment => OpRemainderAssignment,
        OperatorKind.BitwiseAndAssignment => OpBitwiseAndAssignment,
        OperatorKind.BitwiseOrAssignment => OpBitwiseOrAssignment,
        OperatorKind.BitwiseXorAssignment => OpBitwiseXorAssignment,
        OperatorKind.LeftShiftAssignment => OpLeftShiftAssignment,
        OperatorKind.RightShiftAssignment => OpRightShiftAssignment,
        OperatorKind.RotateLeftAssignment => OpRotateLeftAssignment,
        OperatorKind.RotateRightAssignment => OpRotateRightAssignment,
        OperatorKind.Constructor => OpConstructor,
        OperatorKind.AsyncConstructor => OpAsyncConstructor,
        OperatorKind.Destructor => OpDestructor,
        OperatorKind.Finalizer => OpFinalizer,
        OperatorKind.ImplicitCast => OpImplicitCast,
        OperatorKind.ExplicitCast => OpExplicitCast,
        OperatorKind.ManagedAddition => OpManagedAddition,
        OperatorKind.ManagedSubtraction => OpManagedSubtraction,
        OperatorKind.ManagedMultiplication => OpManagedMultiplication,
        OperatorKind.ManagedDivision => OpManagedDivision,
        OperatorKind.ManagedRemainder => OpManagedRemainder,
        OperatorKind.ManagedBitwiseAnd => OpManagedBitwiseAnd,
        OperatorKind.ManagedBitwiseOr => OpManagedBitwiseOr,
        OperatorKind.ManagedBitwiseXor => OpManagedBitwiseXor,
        OperatorKind.ManagedLeftShift => OpManagedLeftShift,
        OperatorKind.ManagedRightShift => OpManagedRightShift,
        OperatorKind.ManagedRotateLeft => OpManagedRotateLeft,
        OperatorKind.ManagedRotateRight => OpManagedRotateRight,
        OperatorKind.ManagedEquality => OpManagedEquality,
        OperatorKind.ManagedInequality => OpManagedInequality,
        OperatorKind.ManagedLessThan => OpManagedLessThan,
        OperatorKind.ManagedLessThanOrEqual => OpManagedLessThanOrEqual,
        OperatorKind.ManagedGreaterThan => OpManagedGreaterThan,
        OperatorKind.ManagedGreaterThanOrEqual => OpManagedGreaterThanOrEqual,
        OperatorKind.ManagedLogicalAnd => OpManagedLogicalAnd,
        OperatorKind.ManagedLogicalOr => OpManagedLogicalOr,
        OperatorKind.ManagedUnaryNegation => OpManagedUnaryNegation,
        OperatorKind.ManagedUnaryPositive => OpManagedUnaryPositive,
        OperatorKind.ManagedLogicalNot => OpManagedLogicalNot,
        OperatorKind.ManagedBitwiseNot => OpManagedBitwiseNot,
        OperatorKind.ManagedIndexerGetter => OpManagedIndexerGetter,
        OperatorKind.ManagedIndexerSetter => OpManagedIndexerSetter,
        OperatorKind.ManagedDereference => OpManagedDereference,
        OperatorKind.ManagedIndirectMemberAccess => OpManagedIndirectMemberAccess,
        OperatorKind.ManagedIndirectMemberAccessMut => OpManagedIndirectMemberAccessMut,
        OperatorKind.ManagedImplicitCast => OpManagedImplicitCast,
        OperatorKind.ManagedExplicitCast => OpManagedExplicitCast,
        OperatorKind.ManagedIterator => OpManagedIterator,
        OperatorKind.ManagedIterable => OpManagedIterable,
        OperatorKind.New => OpNew,
        OperatorKind.Copy => OpCopy,
        OperatorKind.Move => OpMove,
        OperatorKind.Callable => OpCallable,
        OperatorKind.CallableMut => OpCallableMut,
        OperatorKind.CallableOnce => OpCallableOnce,
        OperatorKind.Unwrap => OpUnwrap,
        OperatorKind.Try => OpTry,
        OperatorKind.CollectionAdd => OpCollectionAdd,
        OperatorKind.CollectionWith => OpCollectionWith,
        OperatorKind.Deconstruct => OpDeconstruct,
        OperatorKind.DeconstructMut => OpDeconstructMut,
        OperatorKind.Iterable => OpIterable,
        OperatorKind.Iterator => OpIterator,
        OperatorKind.OwningDeref => OpOwningDeref,
        OperatorKind.StaticConstructor => OpStaticConstructor,
        OperatorKind.ManagedNew => OpManagedNew,
        OperatorKind.ManagedConstructor => OpManagedConstructor,
        OperatorKind.ManagedStaticConstructor => OpManagedStaticConstructor,
        _ => string.Empty
    };

    /// <summary> Returns whether <paramref name="kind"/> is a managed-trait-only operator counterpart (including <c>Finalizer</c>). </summary>
    internal static bool IsManagedOperatorKind(OperatorKind kind) =>
        kind == OperatorKind.Finalizer ||
        (kind >= OperatorKind.ManagedAddition && kind <= OperatorKind.ManagedStaticConstructor);

    /// <summary> Maps an unmanaged <see cref="OperatorKind"/> to its managed trait counterpart, if any. </summary>
    internal static bool TryGetManagedOperatorCounterpart(OperatorKind kind, out OperatorKind managedKind)
    {
        managedKind = kind switch
        {
            OperatorKind.New => OperatorKind.ManagedNew,
            OperatorKind.Constructor => OperatorKind.ManagedConstructor,
            OperatorKind.Destructor => OperatorKind.Finalizer,
            OperatorKind.StaticConstructor => OperatorKind.ManagedStaticConstructor,
            OperatorKind.Addition => OperatorKind.ManagedAddition,
            OperatorKind.Subtraction => OperatorKind.ManagedSubtraction,
            OperatorKind.Multiplication => OperatorKind.ManagedMultiplication,
            OperatorKind.Division => OperatorKind.ManagedDivision,
            OperatorKind.Remainder => OperatorKind.ManagedRemainder,
            OperatorKind.BitwiseAnd => OperatorKind.ManagedBitwiseAnd,
            OperatorKind.BitwiseOr => OperatorKind.ManagedBitwiseOr,
            OperatorKind.BitwiseXor => OperatorKind.ManagedBitwiseXor,
            OperatorKind.LeftShift => OperatorKind.ManagedLeftShift,
            OperatorKind.RightShift => OperatorKind.ManagedRightShift,
            OperatorKind.RotateLeft => OperatorKind.ManagedRotateLeft,
            OperatorKind.RotateRight => OperatorKind.ManagedRotateRight,
            OperatorKind.Equality => OperatorKind.ManagedEquality,
            OperatorKind.Inequality => OperatorKind.ManagedInequality,
            OperatorKind.LessThan => OperatorKind.ManagedLessThan,
            OperatorKind.LessThanOrEqual => OperatorKind.ManagedLessThanOrEqual,
            OperatorKind.GreaterThan => OperatorKind.ManagedGreaterThan,
            OperatorKind.GreaterThanOrEqual => OperatorKind.ManagedGreaterThanOrEqual,
            OperatorKind.LogicalAnd => OperatorKind.ManagedLogicalAnd,
            OperatorKind.LogicalOr => OperatorKind.ManagedLogicalOr,
            OperatorKind.UnaryNegation => OperatorKind.ManagedUnaryNegation,
            OperatorKind.UnaryPositive => OperatorKind.ManagedUnaryPositive,
            OperatorKind.LogicalNot => OperatorKind.ManagedLogicalNot,
            OperatorKind.BitwiseNot => OperatorKind.ManagedBitwiseNot,
            OperatorKind.IndexerGetter => OperatorKind.ManagedIndexerGetter,
            OperatorKind.IndexerSetter => OperatorKind.ManagedIndexerSetter,
            OperatorKind.Dereference => OperatorKind.ManagedDereference,
            OperatorKind.IndirectMemberAccess => OperatorKind.ManagedIndirectMemberAccess,
            OperatorKind.IndirectMemberAccessMut => OperatorKind.ManagedIndirectMemberAccessMut,
            OperatorKind.ImplicitCast => OperatorKind.ManagedImplicitCast,
            OperatorKind.ExplicitCast => OperatorKind.ManagedExplicitCast,
            OperatorKind.Iterator => OperatorKind.ManagedIterator,
            OperatorKind.Iterable => OperatorKind.ManagedIterable,
            _ => OperatorKind.None
        };
        return managedKind != OperatorKind.None;
    }

    /// <summary> Maps a non-const intrinsic type name to its <see cref="IntrinsicTypeKind"/>. </summary>
    internal static bool TryGetIntrinsicTypeKind(ReadOnlySpan<char> name, out IntrinsicTypeKind kind)
    {
        switch (name)
        {
            case Int8: kind = IntrinsicTypeKind.Int8; return true;
            case Int16: kind = IntrinsicTypeKind.Int16; return true;
            case Int32: kind = IntrinsicTypeKind.Int32; return true;
            case Int64: kind = IntrinsicTypeKind.Int64; return true;
            case Int128: kind = IntrinsicTypeKind.Int128; return true;
            case NInt: kind = IntrinsicTypeKind.NInt; return true;
            case UInt8: kind = IntrinsicTypeKind.UInt8; return true;
            case UInt16: kind = IntrinsicTypeKind.UInt16; return true;
            case UInt32: kind = IntrinsicTypeKind.UInt32; return true;
            case UInt64: kind = IntrinsicTypeKind.UInt64; return true;
            case UInt128: kind = IntrinsicTypeKind.UInt128; return true;
            case NUInt: kind = IntrinsicTypeKind.NUInt; return true;
            case Float16: kind = IntrinsicTypeKind.Float16; return true;
            case Float32: kind = IntrinsicTypeKind.Float32; return true;
            case Float64: kind = IntrinsicTypeKind.Float64; return true;
            case Float128: kind = IntrinsicTypeKind.Float128; return true;
            case Bool: kind = IntrinsicTypeKind.Bool; return true;
            case Char: kind = IntrinsicTypeKind.Char; return true;
            case Str: kind = IntrinsicTypeKind.Str; return true;
            case Never: kind = IntrinsicTypeKind.Never; return true;
            case Throwable: kind = IntrinsicTypeKind.Throwable; return true;
            case Object: kind = IntrinsicTypeKind.Object; return true;
            case Class: kind = IntrinsicTypeKind.Class; return true;
            case Struct: kind = IntrinsicTypeKind.Struct; return true;
            case Enum: kind = IntrinsicTypeKind.Enum; return true;
            case Function: kind = IntrinsicTypeKind.Function; return true;
            case Method: kind = IntrinsicTypeKind.Method; return true;
            case Tuple: kind = IntrinsicTypeKind.Tuple; return true;
            case Pointer: kind = IntrinsicTypeKind.Pointer; return true;
            case MutablePointer: kind = IntrinsicTypeKind.MutablePointer; return true;
            case Reference: kind = IntrinsicTypeKind.Reference; return true;
            case MutableReference: kind = IntrinsicTypeKind.MutableReference; return true;
            case OutReference: kind = IntrinsicTypeKind.OutReference; return true;
            case ManagedReference: kind = IntrinsicTypeKind.ManagedReference; return true;
            case MutableManagedReference: kind = IntrinsicTypeKind.MutableManagedReference; return true;
            case ManagedOutReference: kind = IntrinsicTypeKind.ManagedOutReference; return true;
            case MaybeUninit: kind = IntrinsicTypeKind.MaybeUninit; return true;
            case Metadata: kind = IntrinsicTypeKind.Metadata; return true;
            case TypeInfo: kind = IntrinsicTypeKind.TypeInfo; return true;
            case Layout: kind = IntrinsicTypeKind.Layout; return true;
            case Sized: kind = IntrinsicTypeKind.Sized; return true;
            case Managed: kind = IntrinsicTypeKind.Managed; return true;
            case Transfer: kind = IntrinsicTypeKind.Transfer; return true;
            case Move: kind = IntrinsicTypeKind.Move; return true;
            case Copy: kind = IntrinsicTypeKind.Copy; return true;
            case Slice: kind = IntrinsicTypeKind.Slice; return true;
            case Array: kind = IntrinsicTypeKind.Array; return true;
            case Optional: kind = IntrinsicTypeKind.Optional; return true;
            case Future: kind = IntrinsicTypeKind.Future; return true;
            case AsyncIterator: kind = IntrinsicTypeKind.AsyncIterator; return true;
            case PureDeref: kind = IntrinsicTypeKind.PureDeref; return true;
            case Range: kind = IntrinsicTypeKind.Range; return true;
            case RangeInclusive: kind = IntrinsicTypeKind.RangeInclusive; return true;
            case RangeFrom: kind = IntrinsicTypeKind.RangeFrom; return true;
            case RangeFromChecked: kind = IntrinsicTypeKind.RangeFromChecked; return true;
            case RangeFromCheckedInclusive: kind = IntrinsicTypeKind.RangeFromCheckedInclusive; return true;
            case RangeTo: kind = IntrinsicTypeKind.RangeTo; return true;
            case RangeToInclusive: kind = IntrinsicTypeKind.RangeToInclusive; return true;
            case RangeFull: kind = IntrinsicTypeKind.RangeFull; return true;
            case SteppingRange: kind = IntrinsicTypeKind.SteppingRange; return true;
            case SteppingRangeInclusive: kind = IntrinsicTypeKind.SteppingRangeInclusive; return true;
            case CheckedSteppingRange: kind = IntrinsicTypeKind.CheckedSteppingRange; return true;
            case CheckedSteppingRangeInclusive: kind = IntrinsicTypeKind.CheckedSteppingRangeInclusive; return true;
            default: kind = IntrinsicTypeKind.None; return false;
        }
    }

    /// <summary> Returns the canonical display name for <paramref name="kind"/>. </summary>
    internal static string GetIntrinsicTypeName(IntrinsicTypeKind kind) => kind switch
    {
        IntrinsicTypeKind.Int8 => Int8,
        IntrinsicTypeKind.Int16 => Int16,
        IntrinsicTypeKind.Int32 => Int32,
        IntrinsicTypeKind.Int64 => Int64,
        IntrinsicTypeKind.Int128 => Int128,
        IntrinsicTypeKind.NInt => NInt,
        IntrinsicTypeKind.UInt8 => UInt8,
        IntrinsicTypeKind.UInt16 => UInt16,
        IntrinsicTypeKind.UInt32 => UInt32,
        IntrinsicTypeKind.UInt64 => UInt64,
        IntrinsicTypeKind.UInt128 => UInt128,
        IntrinsicTypeKind.NUInt => NUInt,
        IntrinsicTypeKind.Float16 => Float16,
        IntrinsicTypeKind.Float32 => Float32,
        IntrinsicTypeKind.Float64 => Float64,
        IntrinsicTypeKind.Float128 => Float128,
        IntrinsicTypeKind.Bool => Bool,
        IntrinsicTypeKind.Char => Char,
        IntrinsicTypeKind.Str => Str,
        IntrinsicTypeKind.Never => Never,
        IntrinsicTypeKind.Throwable => Throwable,
        IntrinsicTypeKind.Object => Object,
        IntrinsicTypeKind.Class => Class,
        IntrinsicTypeKind.Struct => Struct,
        IntrinsicTypeKind.Enum => Enum,
        IntrinsicTypeKind.Function => Function,
        IntrinsicTypeKind.Method => Method,
        IntrinsicTypeKind.Tuple => Tuple,
        IntrinsicTypeKind.Pointer => Pointer,
        IntrinsicTypeKind.MutablePointer => MutablePointer,
        IntrinsicTypeKind.Reference => Reference,
        IntrinsicTypeKind.MutableReference => MutableReference,
        IntrinsicTypeKind.OutReference => OutReference,
        IntrinsicTypeKind.ManagedReference => ManagedReference,
        IntrinsicTypeKind.MutableManagedReference => MutableManagedReference,
        IntrinsicTypeKind.ManagedOutReference => ManagedOutReference,
        IntrinsicTypeKind.MaybeUninit => MaybeUninit,
        IntrinsicTypeKind.Metadata => Metadata,
        IntrinsicTypeKind.TypeInfo => TypeInfo,
        IntrinsicTypeKind.Layout => Layout,
        IntrinsicTypeKind.Sized => Sized,
        IntrinsicTypeKind.Managed => Managed,
        IntrinsicTypeKind.Transfer => Transfer,
        IntrinsicTypeKind.Move => Move,
        IntrinsicTypeKind.Copy => Copy,
        IntrinsicTypeKind.Slice => Slice,
        IntrinsicTypeKind.Array => Array,
        IntrinsicTypeKind.Optional => Optional,
        IntrinsicTypeKind.Future => Future,
        IntrinsicTypeKind.AsyncIterator => AsyncIterator,
        IntrinsicTypeKind.PureDeref => PureDeref,
        IntrinsicTypeKind.Range => Range,
        IntrinsicTypeKind.RangeInclusive => RangeInclusive,
        IntrinsicTypeKind.RangeFrom => RangeFrom,
        IntrinsicTypeKind.RangeFromChecked => RangeFromChecked,
        IntrinsicTypeKind.RangeFromCheckedInclusive => RangeFromCheckedInclusive,
        IntrinsicTypeKind.RangeTo => RangeTo,
        IntrinsicTypeKind.RangeToInclusive => RangeToInclusive,
        IntrinsicTypeKind.RangeFull => RangeFull,
        IntrinsicTypeKind.SteppingRange => SteppingRange,
        IntrinsicTypeKind.SteppingRangeInclusive => SteppingRangeInclusive,
        IntrinsicTypeKind.CheckedSteppingRange => CheckedSteppingRange,
        IntrinsicTypeKind.CheckedSteppingRangeInclusive => CheckedSteppingRangeInclusive,
        _ => string.Empty
    };

    /// <summary> Determines whether <paramref name="kind"/> is a signed or unsigned integer intrinsic type. </summary>
    internal static bool IsIntegerKind(IntrinsicTypeKind kind) =>
        kind is >= IntrinsicTypeKind.Int8 and <= IntrinsicTypeKind.NUInt;

    /// <summary> Determines whether <paramref name="kind"/> is a floating-point intrinsic type. </summary>
    internal static bool IsFloatKind(IntrinsicTypeKind kind) =>
        kind is >= IntrinsicTypeKind.Float16 and <= IntrinsicTypeKind.Float128;

    /// <summary> Determines whether <paramref name="kind"/> is a zero-instance-field primitive intrinsic type. </summary>
    internal static bool IsZeroInstanceFieldPrimitiveKind(IntrinsicTypeKind kind) =>
        IsIntegerKind(kind) ||
        IsFloatKind(kind) ||
        kind is IntrinsicTypeKind.Bool or IntrinsicTypeKind.Char or IntrinsicTypeKind.Never
            or IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum
            or IntrinsicTypeKind.Tuple or IntrinsicTypeKind.Metadata or IntrinsicTypeKind.Throwable;

    /// <summary> Maps a compile-time const intrinsic type name to its <see cref="IntrinsicConstTypeKind"/>. </summary>
    internal static bool TryGetIntrinsicConstTypeKind(ReadOnlySpan<char> name, out IntrinsicConstTypeKind kind)
    {
        switch (name)
        {
            case ConstTokenStream: kind = IntrinsicConstTypeKind.TokenStream; return true;
            case ConstTokenTree: kind = IntrinsicConstTypeKind.TokenTree; return true;
            case ConstMacroSpan: kind = IntrinsicConstTypeKind.MacroSpan; return true;
            case ConstMacroIdent: kind = IntrinsicConstTypeKind.MacroIdent; return true;
            case ConstMacroDelimiter: kind = IntrinsicConstTypeKind.MacroDelimiter; return true;
            case ConstDiagnosticBuilder: kind = IntrinsicConstTypeKind.DiagnosticBuilder; return true;
            case ConstTarget: kind = IntrinsicConstTypeKind.Target; return true;
            default: kind = IntrinsicConstTypeKind.None; return false;
        }
    }

    /// <summary> Maps an intrinsic property signature (from <c>[IntrinsicProperty("...")]</c>) to its <see cref="IntrinsicPropertyKind"/>. </summary>
    internal static bool TryGetIntrinsicPropertyKind(ReadOnlySpan<char> signature, out IntrinsicPropertyKind kind)
    {
        switch (signature)
        {
            case "Str.Length": kind = IntrinsicPropertyKind.StrLength; return true;
            case "Slice.Length": kind = IntrinsicPropertyKind.SliceLength; return true;
            case "Array.Length": kind = IntrinsicPropertyKind.ArrayLength; return true;
            default: kind = IntrinsicPropertyKind.None; return false;
        }
    }

    /// <summary> Maps a well-known intrinsic function signature to its <see cref="IntrinsicFunctionKind"/>. </summary>
    internal static bool TryGetIntrinsicFunctionKind(ReadOnlySpan<char> signature, out IntrinsicFunctionKind kind)
    {
        switch (signature)
        {
            case FnReferenceDeref: kind = IntrinsicFunctionKind.ReferenceDeref; return true;
            case FnMutableReferenceDeref: kind = IntrinsicFunctionKind.MutableReferenceDeref; return true;
            case FnOutReferenceDeref: kind = IntrinsicFunctionKind.OutReferenceDeref; return true;
            case FnPointerDeref: kind = IntrinsicFunctionKind.PointerDeref; return true;
            case FnMutablePointerDeref: kind = IntrinsicFunctionKind.MutablePointerDeref; return true;
            case FnManagedReferenceDeref: kind = IntrinsicFunctionKind.ManagedReferenceDeref; return true;
            case FnMutableManagedReferenceDeref: kind = IntrinsicFunctionKind.MutableManagedReferenceDeref; return true;
            case FnStructAddressOf: kind = IntrinsicFunctionKind.StructAddressOf; return true;
            case FnStructAddressOfMut: kind = IntrinsicFunctionKind.StructAddressOfMut; return true;
            case FnStructAddressOfOut: kind = IntrinsicFunctionKind.StructAddressOfOut; return true;
            case FnStructNew: kind = IntrinsicFunctionKind.StructNew; return true;
            case FnStructDefaultInit: kind = IntrinsicFunctionKind.StructDefaultInit; return true;
            case FnClassNew: kind = IntrinsicFunctionKind.ClassNew; return true;
            case FnClassDefaultInit: kind = IntrinsicFunctionKind.ClassDefaultInit; return true;
            case FnReferenceArrow: kind = IntrinsicFunctionKind.ReferenceArrow; return true;
            case FnMutableReferenceArrow: kind = IntrinsicFunctionKind.MutableReferenceArrow; return true;
            case FnOutReferenceArrow: kind = IntrinsicFunctionKind.OutReferenceArrow; return true;
            case FnOutReferenceCastMutPtr: kind = IntrinsicFunctionKind.OutReferenceCastMutPtr; return true;
            case FnPointerArrow: kind = IntrinsicFunctionKind.PointerArrow; return true;
            case FnMutablePointerArrow: kind = IntrinsicFunctionKind.MutablePointerArrow; return true;
            case FnManagedReferenceArrow: kind = IntrinsicFunctionKind.ManagedReferenceArrow; return true;
            case FnMutableManagedReferenceArrow: kind = IntrinsicFunctionKind.MutableManagedReferenceArrow; return true;
            case FnBoolLogicalAnd: kind = IntrinsicFunctionKind.BoolLogicalAnd; return true;
            case FnBoolLogicalOr: kind = IntrinsicFunctionKind.BoolLogicalOr; return true;
            case FnBoolLogicalNot: kind = IntrinsicFunctionKind.BoolLogicalNot; return true;
            case FnBoolBitwiseAnd: kind = IntrinsicFunctionKind.BoolBitwiseAnd; return true;
            case FnBoolBitwiseOr: kind = IntrinsicFunctionKind.BoolBitwiseOr; return true;
            case FnBoolBitwiseXor: kind = IntrinsicFunctionKind.BoolBitwiseXor; return true;
            case FnBoolBitwiseNot: kind = IntrinsicFunctionKind.BoolBitwiseNot; return true;
            case FnZeroed: kind = IntrinsicFunctionKind.MemoryZeroed; return true;
            case FnReinterpAs: kind = IntrinsicFunctionKind.ReinterpAs; return true;
            case FnTransmute: kind = IntrinsicFunctionKind.Transmute; return true;
            default: kind = IntrinsicFunctionKind.None; return false;
        }
    }

    /// <summary>
    /// Returns bit width, float flag, and signedness for scalar integer/float types allowed in safe <c>const Transmute</c>.
    /// </summary>
    internal static bool TryGetTransmuteScalarInfo(
        TypeRef type,
        ResolutionContext context,
        out int bits,
        out bool isFloat,
        out bool isSigned)
    {
        bits = 0;
        isFloat = false;
        isSigned = false;
        if (type.Handle is not { } handle || handle == default)
            return false;
        if (!context.DiscoveredIntrinsics.TryGetKind(handle, out var kind))
            return false;

        switch (kind)
        {
            case IntrinsicTypeKind.Int8: bits = 8; isSigned = true; return true;
            case IntrinsicTypeKind.UInt8: bits = 8; return true;
            case IntrinsicTypeKind.Int16: bits = 16; isSigned = true; return true;
            case IntrinsicTypeKind.UInt16: bits = 16; return true;
            case IntrinsicTypeKind.Float16: bits = 16; isFloat = true; return true;
            case IntrinsicTypeKind.Int32: bits = 32; isSigned = true; return true;
            case IntrinsicTypeKind.UInt32: bits = 32; return true;
            case IntrinsicTypeKind.Float32: bits = 32; isFloat = true; return true;
            case IntrinsicTypeKind.Int64: bits = 64; isSigned = true; return true;
            case IntrinsicTypeKind.UInt64: bits = 64; return true;
            case IntrinsicTypeKind.Float64: bits = 64; isFloat = true; return true;
            case IntrinsicTypeKind.Int128: bits = 128; isSigned = true; return true;
            case IntrinsicTypeKind.UInt128: bits = 128; return true;
            case IntrinsicTypeKind.Float128: bits = 128; isFloat = true; return true;
            default: return false;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="src"/> and <paramref name="dst"/> form an equal-width integer/float scalar pair allowed in safe <c>const Transmute</c>.
    /// </summary>
    internal static bool IsValidTransmutePair(
        TypeRef src,
        TypeRef dst,
        ResolutionContext context,
        out int bits,
        out bool srcIsFloat,
        out bool srcIsSigned,
        out bool dstIsFloat,
        out bool dstIsSigned)
    {
        dstIsFloat = false;
        dstIsSigned = false;
        if (!TryGetTransmuteScalarInfo(src, context, out bits, out srcIsFloat, out srcIsSigned))
            return false;
        if (!TryGetTransmuteScalarInfo(dst, context, out int dstBits, out dstIsFloat, out dstIsSigned))
            return false;
        return bits == dstBits;
    }

    /// <summary>
    /// Extracts explicit <c>&lt;TSrc, TDst&gt;</c> type arguments from a <c>Transmute</c> call expression when present, falling back to argument and call expression types.
    /// </summary>
    internal static (TypeRef Src, TypeRef Dst) ResolveTransmuteCallTypes(CallExpression call, ResolutionContext context)
    {
        SeparatedSyntaxList<TypeSyntax>? genArgs = call.Callee switch
        {
            GenericNameExpression gne => gne.GenericArguments,
            MemberAccessExpression mae => mae.GenericArguments,
            _ => null
        };

        TypeRef src = genArgs is { Count: >= 1 } ga1 && context.ResolvedTree.TryGetResolvedType(ga1[0], out var s1)
            ? s1
            : (call.Arguments.Count >= 1 ? context.GetExpressionType(call.Arguments[0]) ?? TypeRef.Unresolved : TypeRef.Unresolved);
        TypeRef dst = genArgs is { Count: >= 2 } ga2 && context.ResolvedTree.TryGetResolvedType(ga2[1], out var d1)
            ? d1
            : (context.GetExpressionType(call) ?? TypeRef.Unresolved);
        return (src, dst);
    }

    /// <summary> Maps an <c>[IntrinsicMacro("...")]</c> kind string to its <see cref="IntrinsicMacroKind"/>. </summary>
    internal static bool TryGetIntrinsicMacroKind(ReadOnlySpan<char> kindName, out IntrinsicMacroKind kind)
    {
        switch (kindName)
        {
            case "Quote": kind = IntrinsicMacroKind.Quote; return true;
            case "QuoteSpanned": kind = IntrinsicMacroKind.QuoteSpanned; return true;
            case "Concat": kind = IntrinsicMacroKind.Concat; return true;
            case "File": kind = IntrinsicMacroKind.File; return true;
            case "Line": kind = IntrinsicMacroKind.Line; return true;
            case "Column": kind = IntrinsicMacroKind.Column; return true;
            case MacroDerive: kind = IntrinsicMacroKind.Derive; return true;
            default: kind = IntrinsicMacroKind.None; return false;
        }
    }
}

/// <summary>Canonical enum identifying compiler-known non-const intrinsic types.</summary>
internal enum IntrinsicTypeKind : byte
{
    None = 0,
    Int8,
    Int16,
    Int32,
    Int64,
    Int128,
    NInt,
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    UInt128,
    NUInt,
    Float16,
    Float32,
    Float64,
    Float128,
    Bool,
    Char,
    Str,
    Never,
    Throwable,
    Object,
    Class,
    Struct,
    Enum,
    Function,
    Method,
    Tuple,
    Pointer,
    MutablePointer,
    Reference,
    MutableReference,
    OutReference,
    ManagedReference,
    MutableManagedReference,
    ManagedOutReference,
    MaybeUninit,
    Metadata,
    TypeInfo,
    Layout,
    Sized,
    Managed,
    Transfer,
    Move,
    Copy,
    Slice,
    Array,
    Optional,
    Future,
    AsyncIterator,
    PureDeref,
    Range,
    RangeInclusive,
    RangeFrom,
    RangeFromChecked,
    RangeFromCheckedInclusive,
    RangeTo,
    RangeToInclusive,
    RangeFull,
    SteppingRange,
    SteppingRangeInclusive,
    CheckedSteppingRange,
    CheckedSteppingRangeInclusive
}

/// <summary>Canonical enum identifying compiler-known <c>const</c>-only intrinsic types.</summary>
internal enum IntrinsicConstTypeKind : byte
{
    None = 0,
    TokenStream,
    TokenTree,
    MacroSpan,
    MacroIdent,
    MacroDelimiter,
    DiagnosticBuilder,
    Target
}

/// <summary>Canonical enum identifying compiler-known intrinsic properties.</summary>
internal enum IntrinsicPropertyKind : byte
{
    None = 0,
    StrLength,
    SliceLength,
    ArrayLength
}

/// <summary>Canonical enum identifying compiler-known intrinsic functions.</summary>
internal enum IntrinsicFunctionKind : byte
{
    None = 0,
    ReferenceDeref,
    MutableReferenceDeref,
    OutReferenceDeref,
    PointerDeref,
    MutablePointerDeref,
    ManagedReferenceDeref,
    MutableManagedReferenceDeref,
    StructAddressOf,
    StructAddressOfMut,
    StructAddressOfOut,
    StructNew,
    StructDefaultInit,
    ClassNew,
    ClassDefaultInit,
    ReferenceArrow,
    MutableReferenceArrow,
    OutReferenceArrow,
    OutReferenceCastMutPtr,
    PointerArrow,
    MutablePointerArrow,
    ManagedReferenceArrow,
    MutableManagedReferenceArrow,
    BoolLogicalAnd,
    BoolLogicalOr,
    BoolLogicalNot,
    BoolBitwiseAnd,
    BoolBitwiseOr,
    BoolBitwiseXor,
    BoolBitwiseNot,
    MemoryZeroed,
    ReinterpAs,
    Transmute
}

/// <summary>Canonical enum identifying compiler-known intrinsic macros.</summary>
internal enum IntrinsicMacroKind : byte
{
    None = 0,
    Quote,
    QuoteSpanned,
    Concat,
    File,
    Line,
    Column,
    Derive
}

