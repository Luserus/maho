using System;
using System.Collections.Generic;

namespace Maho.Resolution;

internal static class KnownIntrinsics
{
    public const string IntrinsicTypeAttribute = "IntrinsicType";
    public const string IntrinsicFunctionAttribute = "IntrinsicFunction";
    public const string IntrinsicPropertyAttribute = "IntrinsicProperty";
    public const string OperatorFunctionAttribute = "OperatorFunction";
    public const string IntrinsicMacroAttribute = "IntrinsicMacro";
    public const string IntrinsicConstTypeAttribute = "IntrinsicConstType";
    public const string IntrinsicConstFuncAttribute = "IntrinsicConstFunc";
    public const string DeriveHelperAttribute = "DeriveHelper";

    // Compile-time intrinsic types ([IntrinsicConstType("...")])
    public const string ConstTokenStream = "TokenStream";
    public const string ConstTokenTree = "TokenTree";
    public const string ConstMacroSpan = "MacroSpan";
    public const string ConstMacroIdent = "MacroIdent";
    public const string ConstMacroDelimiter = "MacroDelimiter";
    public const string ConstDiagnosticBuilder = "DiagnosticBuilder";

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

    // Value types and Callables
    public const string ValueType = "ValueType";
    public const string Struct = "Struct";
    public const string Enum = "Enum";
    public const string Function = "Function";
    public const string Delegate = "Delegate";
    public const string Tuple = "Tuple";

    // Pointer and Reference
    public const string Pointer = "Pointer";
    public const string MutablePointer = "MutablePointer";
    public const string Reference = "Reference";
    public const string MutableReference = "MutableReference";
    public const string Metadata = "Metadata";

    // Layout constraints
    public const string Layout = "Layout";
    public const string Sized = "Sized";
    public const string Unsized = "Unsized";

    // Ownership transfer constraints
    public const string Transfer = "Transfer";
    public const string Move = "Move";
    public const string Copy = "Copy";

    // Slices and Arrays
    public const string Slice = "Slice";
    public const string Array = "Array";
    public const string Optional = "Optional";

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
    public const string OpPrefixIncrement = "PrefixIncrement";
    public const string OpPostfixIncrement = "PostfixIncrement";
    public const string OpPrefixDecrement = "PrefixDecrement";
    public const string OpPostfixDecrement = "PostfixDecrement";

    public const string OpAddressOf = "AddressOf";
    public const string OpAddressOfMut = "AddressOfMut";
    public const string OpDereference = "Dereference";
    public const string OpIndirectMemberAccess = "IndirectMemberAccess";
    public const string OpIndexerGetter = "IndexerGetter";
    public const string OpIndexerSetter = "IndexerSetter";

    public const string OpAssignment = "Assignment";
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
    public const string OpDestructor = "Destructor";
    public const string OpImplicitCast = "ImplicitCast";
    public const string OpExplicitCast = "ExplicitCast";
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

    // Standard Intrinsic Function Contract Literals
    public const string FnFunctionInvoke = "Function.Invoke(TParams...)";
    public const string FnReferenceDeref = "Reference.Deref()";
    public const string FnMutableReferenceDeref = "MutableReference.Deref()";
    public const string FnPointerDeref = "Pointer.Deref()";
    public const string FnMutablePointerDeref = "MutablePointer.Deref()";
    public const string FnValueTypeAssign = "ValueType.Assign()";
    public const string FnValueTypeAddressOf = "ValueType.AddressOf()";
    public const string FnValueTypeAddressOfMut = "ValueType.AddressOfMut()";
    public const string FnReferenceArrow = "Reference.Arrow()";
    public const string FnMutableReferenceArrow = "MutableReference.Arrow()";
    public const string FnPointerArrow = "Pointer.Arrow()";
    public const string FnMutablePointerArrow = "MutablePointer.Arrow()";
    public const string FnStructAssign = "Struct.Assign()";
    public const string FnTupleDeconstruct = "Tuple.Deconstruct()";
    public const string FnTupleDeconstructMut = "Tuple.DeconstructMut()";
    public const string FnDropInPlace = "Memory.DropInPlace";
    public const string FnWriteUninit = "Ptr.WriteUninit";
    public const string FnInt32Add = "Int32.Add(Int32, Int32)";
    public const string FnInt32Sub = "Int32.Subtract(Int32, Int32)";
    public const string FnInt32Mul = "Int32.Multiply(Int32, Int32)";
    public const string FnInt32Div = "Int32.Divide(Int32, Int32)";
    public const string FnInt32Rem = "Int32.Remainder(Int32, Int32)";
    public const string FnInt32Equals = "Int32.Equals(Int32, Int32)";
    public const string FnInt32NotEquals = "Int32.NotEquals(Int32, Int32)";
    public const string FnInt32LessThan = "Int32.LessThan(Int32, Int32)";
    public const string FnInt32LessThanOrEqual = "Int32.LessThanOrEqual(Int32, Int32)";
    public const string FnInt32GreaterThan = "Int32.GreaterThan(Int32, Int32)";
    public const string FnInt32GreaterThanOrEqual = "Int32.GreaterThanOrEqual(Int32, Int32)";
    public const string FnInt32BitwiseAnd = "Int32.BitwiseAnd(Int32, Int32)";
    public const string FnInt32BitwiseOr = "Int32.BitwiseOr(Int32, Int32)";
    public const string FnInt32BitwiseXor = "Int32.BitwiseXor(Int32, Int32)";
    public const string FnInt32LeftShift = "Int32.LeftShift(Int32, Int32)";
    public const string FnInt32RightShift = "Int32.RightShift(Int32, Int32)";
    public const string FnInt32UnaryNegation = "Int32.UnaryNegation(Int32)";
    public const string FnInt32UnaryPositive = "Int32.UnaryPositive(Int32)";
    public const string FnInt32BitwiseNot = "Int32.BitwiseNot(Int32)";

    // Cross-platform OS syscall intrinsics (Std.Runtime.Sys)
    public const string FnSysExit = "Sys.Exit";
    public const string FnSysAbort = "Sys.Abort";
    public const string FnSysStdHandle = "Sys.StdHandle";
    public const string FnSysWrite = "Sys.Write";
    public const string FnSysRead = "Sys.Read";
    public const string FnSysPageSize = "Sys.PageSize";
    public const string FnSysVirtualAlloc = "Sys.VirtualAlloc";
    public const string FnSysVirtualFree = "Sys.VirtualFree";
    public const string FnSysVirtualProtect = "Sys.VirtualProtect";
    public const string FnSysOpen = "Sys.Open";
    public const string FnSysClose = "Sys.Close";
    public const string FnSysSeek = "Sys.Seek";
    public const string FnSysFlush = "Sys.Flush";
    public const string FnSysStatHandle = "Sys.StatHandle";
    public const string FnSysMonotonicNanos = "Sys.MonotonicNanos";
    public const string FnSysRealtimeEpochNanos = "Sys.RealtimeEpochNanos";
    public const string FnSysRandomBytes = "Sys.RandomBytes";
    public const string FnSysArgCount = "Sys.ArgCount";
    public const string FnSysGetArg = "Sys.GetArg";

    internal enum SysTypeShape : byte
    {
        Never,
        Int32,
        Int64,
        UInt32,
        NUInt,
        UInt32Enum,
        ValTypePtr,
        ValTypeMutPtr,
        UInt8Ptr,
        NUIntMutPtr,
        UInt32MutPtr,
        UInt64MutPtr,
        ValTypeMutPtrMutPtr,
        UInt8PtrMutPtr,
        SysFileInfoMutPtr
    }

    internal sealed record SysIntrinsicContract(string Signature, SysTypeShape[] Parameters, SysTypeShape ReturnType);

    private static readonly Dictionary<string, SysIntrinsicContract> sysIntrinsicContracts = new()
    {
        [FnSysExit] = new(FnSysExit, [SysTypeShape.Int32], SysTypeShape.Never),
        [FnSysAbort] = new(FnSysAbort, [], SysTypeShape.Never),
        [FnSysStdHandle] = new(FnSysStdHandle, [SysTypeShape.UInt32Enum, SysTypeShape.NUIntMutPtr], SysTypeShape.UInt32Enum),
        [FnSysWrite] = new(FnSysWrite, [SysTypeShape.NUInt, SysTypeShape.ValTypePtr, SysTypeShape.NUInt, SysTypeShape.NUIntMutPtr], SysTypeShape.UInt32Enum),
        [FnSysRead] = new(FnSysRead, [SysTypeShape.NUInt, SysTypeShape.ValTypeMutPtr, SysTypeShape.NUInt, SysTypeShape.NUIntMutPtr], SysTypeShape.UInt32Enum),
        [FnSysPageSize] = new(FnSysPageSize, [], SysTypeShape.NUInt),
        [FnSysVirtualAlloc] = new(FnSysVirtualAlloc, [SysTypeShape.ValTypeMutPtr, SysTypeShape.NUInt, SysTypeShape.UInt32Enum, SysTypeShape.ValTypeMutPtrMutPtr], SysTypeShape.UInt32Enum),
        [FnSysVirtualFree] = new(FnSysVirtualFree, [SysTypeShape.ValTypeMutPtr, SysTypeShape.NUInt], SysTypeShape.UInt32Enum),
        [FnSysVirtualProtect] = new(FnSysVirtualProtect, [SysTypeShape.ValTypeMutPtr, SysTypeShape.NUInt, SysTypeShape.UInt32Enum], SysTypeShape.UInt32Enum),
        [FnSysOpen] = new(FnSysOpen, [SysTypeShape.UInt8Ptr, SysTypeShape.NUInt, SysTypeShape.UInt32Enum, SysTypeShape.UInt32Enum, SysTypeShape.UInt32, SysTypeShape.NUIntMutPtr], SysTypeShape.UInt32Enum),
        [FnSysClose] = new(FnSysClose, [SysTypeShape.NUInt], SysTypeShape.UInt32Enum),
        [FnSysSeek] = new(FnSysSeek, [SysTypeShape.NUInt, SysTypeShape.Int64, SysTypeShape.UInt32Enum, SysTypeShape.UInt64MutPtr], SysTypeShape.UInt32Enum),
        [FnSysFlush] = new(FnSysFlush, [SysTypeShape.NUInt], SysTypeShape.UInt32Enum),
        [FnSysStatHandle] = new(FnSysStatHandle, [SysTypeShape.NUInt, SysTypeShape.SysFileInfoMutPtr], SysTypeShape.UInt32Enum),
        [FnSysMonotonicNanos] = new(FnSysMonotonicNanos, [SysTypeShape.UInt64MutPtr], SysTypeShape.UInt32Enum),
        [FnSysRealtimeEpochNanos] = new(FnSysRealtimeEpochNanos, [SysTypeShape.UInt64MutPtr, SysTypeShape.UInt32MutPtr], SysTypeShape.UInt32Enum),
        [FnSysRandomBytes] = new(FnSysRandomBytes, [SysTypeShape.ValTypeMutPtr, SysTypeShape.NUInt], SysTypeShape.UInt32Enum),
        [FnSysArgCount] = new(FnSysArgCount, [], SysTypeShape.NUInt),
        [FnSysGetArg] = new(FnSysGetArg, [SysTypeShape.NUInt, SysTypeShape.UInt8PtrMutPtr, SysTypeShape.NUIntMutPtr], SysTypeShape.UInt32Enum),
    };

    /// <summary>Determines whether an intrinsic signature denotes an OS syscall intrinsic under <c>Sys.</c>.</summary>
    internal static bool IsSysIntrinsicSignature(string signature) =>
        signature.StartsWith("Sys.", System.StringComparison.Ordinal);

    /// <summary>Attempts to retrieve the syscall type-shape contract for the specified <c>Sys.*</c> intrinsic signature.</summary>
    internal static bool TryGetSysContract(string signature, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SysIntrinsicContract? contract) =>
        sysIntrinsicContracts.TryGetValue(signature, out contract);

    public static readonly HashSet<string> AllKnownTypes =
    [
        Int8, Int16, Int32, Int64, Int128, NInt,
        UInt8, UInt16, UInt32, UInt64, UInt128, NUInt,
        Float16, Float32, Float64, Float128,
        Bool, Char, Str, Never,
        Layout, Sized, Unsized,
        Transfer, Move, Copy,
        ValueType, Struct, Enum, Function, Delegate, Tuple,
        Pointer, MutablePointer, Reference, MutableReference, Metadata,
        Slice, Array, Optional, Throwable
    ];

    public static readonly HashSet<string> AllKnownConstTypes =
    [
        ConstTokenStream, ConstTokenTree, ConstMacroSpan,
        ConstMacroIdent, ConstMacroDelimiter, ConstDiagnosticBuilder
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
        ValueType, Struct, Enum, Tuple,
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
        OpPrefixIncrement, OpPostfixIncrement, OpPrefixDecrement, OpPostfixDecrement,
        OpAddressOf, OpAddressOfMut, OpDereference, OpIndirectMemberAccess,
        OpIndexerGetter, OpIndexerSetter,
        OpAssignment,
        OpAdditionAssignment, OpSubtractionAssignment, OpMultiplicationAssignment,
        OpDivisionAssignment, OpRemainderAssignment,
        OpBitwiseAndAssignment, OpBitwiseOrAssignment, OpBitwiseXorAssignment,
        OpLeftShiftAssignment, OpRightShiftAssignment,
        OpRotateLeftAssignment, OpRotateRightAssignment,
        OpConstructor, OpDestructor, OpImplicitCast, OpExplicitCast,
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
            case OpPrefixIncrement: kind = OperatorKind.PrefixIncrement; return true;
            case OpPostfixIncrement: kind = OperatorKind.PostfixIncrement; return true;
            case OpPrefixDecrement: kind = OperatorKind.PrefixDecrement; return true;
            case OpPostfixDecrement: kind = OperatorKind.PostfixDecrement; return true;
            case OpAddressOf: kind = OperatorKind.AddressOf; return true;
            case OpAddressOfMut: kind = OperatorKind.AddressOfMut; return true;
            case OpDereference: kind = OperatorKind.Dereference; return true;
            case OpIndirectMemberAccess: kind = OperatorKind.IndirectMemberAccess; return true;
            case OpIndexerGetter: kind = OperatorKind.IndexerGetter; return true;
            case OpIndexerSetter: kind = OperatorKind.IndexerSetter; return true;
            case OpAssignment: kind = OperatorKind.Assignment; return true;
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
            case OpDestructor: kind = OperatorKind.Destructor; return true;
            case OpImplicitCast: kind = OperatorKind.ImplicitCast; return true;
            case OpExplicitCast: kind = OperatorKind.ExplicitCast; return true;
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
        OperatorKind.PrefixIncrement => OpPrefixIncrement,
        OperatorKind.PostfixIncrement => OpPostfixIncrement,
        OperatorKind.PrefixDecrement => OpPrefixDecrement,
        OperatorKind.PostfixDecrement => OpPostfixDecrement,
        OperatorKind.AddressOf => OpAddressOf,
        OperatorKind.AddressOfMut => OpAddressOfMut,
        OperatorKind.Dereference => OpDereference,
        OperatorKind.IndirectMemberAccess => OpIndirectMemberAccess,
        OperatorKind.IndexerGetter => OpIndexerGetter,
        OperatorKind.IndexerSetter => OpIndexerSetter,
        OperatorKind.Assignment => OpAssignment,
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
        OperatorKind.Destructor => OpDestructor,
        OperatorKind.ImplicitCast => OpImplicitCast,
        OperatorKind.ExplicitCast => OpExplicitCast,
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
        _ => string.Empty
    };
}

