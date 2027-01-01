using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Eil2LlvmIr.Native;

/// <summary>Opaque handles wrapping native LLVM C API pointers (zero LLVM headers copied).</summary>
internal readonly record struct LlvmContextRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmModuleRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmBuilderRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmTypeRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmValueRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmBasicBlockRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmAttributeRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmTargetRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmTargetMachineRef(nint Handle) { public bool IsNull => Handle == 0; }
internal readonly record struct LlvmPassBuilderOptionsRef(nint Handle) { public bool IsNull => Handle == 0; }

internal enum LlvmLinkage : int
{
    External = 0,
    AvailableExternally = 1,
    LinkOnceAny = 2,
    LinkOnceOdr = 3,
    WeakAny = 5,
    WeakOdr = 6,
    Appending = 7,
    Internal = 8,
    Private = 9,
}

internal enum LlvmUnnamedAddr : int
{
    NoUnnamedAddr = 0,
    LocalUnnamedAddr = 1,
    GlobalUnnamedAddr = 2,
}

internal enum LlvmCallConv : uint
{
    C = 0,
    Fast = 8,
    X86StdCall = 64,
    X86FastCall = 65,
    X86_64SysV = 78,
    Win64 = 79,
    X86VectorCall = 80,
}

internal enum LlvmIntPredicate : int
{
    Eq = 32, Ne = 33,
    Ugt = 34, Uge = 35, Ult = 36, Ule = 37,
    Sgt = 38, Sge = 39, Slt = 40, Sle = 41,
}

internal enum LlvmRealPredicate : int
{
    Oeq = 1, Ogt = 2, Oge = 3, Olt = 4, Ole = 5, One = 6, Ord = 7,
    Uno = 8, Ueq = 9, Ugt = 10, Uge = 11, Ult = 12, Ule = 13, Une = 14,
}

internal enum LlvmAtomicOrdering : int
{
    NotAtomic = 0,
    Unordered = 1,
    Monotonic = 2,
    Acquire = 4,
    Release = 5,
    AcquireRelease = 6,
    SequentiallyConsistent = 7,
}

internal enum LlvmAtomicRmwBinOp : int
{
    Xchg = 0, Add = 1, Sub = 2, And = 3, Nand = 4,
    Or = 5, Xor = 6, Max = 7, Min = 8, UMax = 9, UMin = 10,
}

internal enum LlvmVerifierFailureAction : int
{
    AbortProcess = 0,
    PrintMessage = 1,
    ReturnStatus = 2,
}

internal enum LlvmCodeGenOptLevel : int
{
    None = 0, Less = 1, Default = 2, Aggressive = 3,
}

internal enum LlvmRelocMode : int
{
    Default = 0, Static = 1, Pic = 2,
}

internal enum LlvmCodeModel : int
{
    Default = 0,
}

internal enum LlvmCodeGenFileType : int
{
    AssemblyFile = 0,
    ObjectFile = 1,
}

internal enum LlvmTypeKind : int
{
    Void = 0,
    Half = 1,
    Float = 2,
    Double = 3,
    FP128 = 5,
    Integer = 8,
    Function = 9,
    Struct = 10,
    Array = 11,
    Pointer = 12,
}

/// <summary>
/// Dynamic C-ABI loader for a user-installed <c>libLLVM</c> shared library.
/// Binds only unmanaged function pointers at runtime via <see cref="NativeLibrary.Load(string)"/>
/// so the toolchain never links against or redistributes LLVM.
/// </summary>
internal sealed unsafe class LlvmCApi
{
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, LlvmCApi> Cache = new(StringComparer.Ordinal);

    private readonly nint libHandle;
    private bool targetsInitialized;
    private readonly object initLock = new();

    public string LibraryPath { get; }
    public uint MajorVersion { get; }
    public uint MinorVersion { get; }
    public uint PatchVersion { get; }

    // Core & versioning
    private readonly delegate* unmanaged[Cdecl]<uint*, uint*, uint*, void> getVersion;
    private readonly delegate* unmanaged[Cdecl]<byte*, void> disposeMessage;
    private readonly delegate* unmanaged[Cdecl]<nint> contextCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, void> contextDispose;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint, nint> moduleCreateWithNameInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, void> disposeModule;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, void> setDataLayout;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, void> setTarget;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte**, int> printModuleToFile;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int> writeBitcodeToFile;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, int> linkModules2;
    private readonly delegate* unmanaged[Cdecl]<nint, int, byte**, int> verifyModule;

    // Target & pass manager
    private readonly delegate* unmanaged[Cdecl]<byte*, nint*, byte**, int> getTargetFromTriple;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte*, int, int, int, nint> createTargetMachine;
    private readonly delegate* unmanaged[Cdecl]<nint, void> disposeTargetMachine;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, int, byte**, int> targetMachineEmitToFile;
    private readonly delegate* unmanaged[Cdecl]<nint> createPassBuilderOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, void> disposePassBuilderOptions;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint, nint, nint> runPasses;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*> getErrorMessage;
    private readonly delegate* unmanaged[Cdecl]<nint, void> consumeError;

    // Optional target init hooks (per arch present in libLLVM)
    private readonly delegate* unmanaged[Cdecl]<void> initX86Info;
    private readonly delegate* unmanaged[Cdecl]<void> initX86Target;
    private readonly delegate* unmanaged[Cdecl]<void> initX86MC;
    private readonly delegate* unmanaged[Cdecl]<void> initX86AsmPrinter;
    private readonly delegate* unmanaged[Cdecl]<void> initX86AsmParser;
    private readonly delegate* unmanaged[Cdecl]<void> initAArch64Info;
    private readonly delegate* unmanaged[Cdecl]<void> initAArch64Target;
    private readonly delegate* unmanaged[Cdecl]<void> initAArch64MC;
    private readonly delegate* unmanaged[Cdecl]<void> initAArch64AsmPrinter;
    private readonly delegate* unmanaged[Cdecl]<void> initAArch64AsmParser;

    // Types
    private readonly delegate* unmanaged[Cdecl]<nint, nint> voidTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int1TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int8TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int16TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int32TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int64TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> int128TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint> intTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> halfTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> floatTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> doubleTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> fp128TypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint> pointerTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint> structTypeInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint> structCreateNamed;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, uint, int, void> structSetBody;
    private readonly delegate* unmanaged[Cdecl]<nint, ulong, nint> arrayType2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint> functionType;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> typeOf;
    private readonly delegate* unmanaged[Cdecl]<nint, int> getTypeKind;
    private readonly delegate* unmanaged[Cdecl]<nint, uint> getIntTypeWidth;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> globalGetValueType;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getAllocatedType;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getReturnType;

    // Constants
    private readonly delegate* unmanaged[Cdecl]<nint, ulong, int, nint> constInt;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, ulong*, nint> constIntOfArbitraryPrecision;
    private readonly delegate* unmanaged[Cdecl]<nint, double, nint> constReal;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> constNull;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getPoison;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getUndef;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, uint, int, nint> constStringInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint> constStructInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, uint, nint> constNamedStruct;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, ulong, nint> constArray2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> constPtrToInt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> constIntToPtr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint*, uint, nint> constInBoundsGEP2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> constBitCast;

    // Globals, functions, attributes
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> addGlobal;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint> getNamedGlobal;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, void> setInitializer;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, void> replaceAllUsesWith;
    private readonly delegate* unmanaged[Cdecl]<nint, void> deleteGlobal;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setGlobalConstant;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setLinkage;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, void> setAlignment;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setUnnamedAddr;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint, nint> addFunction;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nint> getNamedFunction;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint> getParam;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, void> setFunctionCallConv;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, uint> getEnumAttributeKindForName;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, ulong, nint> createEnumAttribute;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint, nint> createTypeAttribute;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, uint, byte*, uint, nint> createStringAttribute;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint, void> addAttributeAtIndex;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, nint, void> addCallSiteAttribute;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, int, int, int, int, nint> getInlineAsm;

    // Basic blocks & builder
    private readonly delegate* unmanaged[Cdecl]<nint, nint> createBuilderInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, void> disposeBuilder;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> appendBasicBlockInContext;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, void> positionBuilderAtEnd;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, void> positionBuilderBefore;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getInsertBlock;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getFirstInstruction;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> getBasicBlockTerminator;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> buildRetVoid;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> buildRet;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint> buildBr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint> buildCondBr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, uint, nint> buildSwitch;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, void> addCase;
    private readonly delegate* unmanaged[Cdecl]<nint, nint> buildUnreachable;

    // Memory & aggregates
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> buildAlloca;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildLoad2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint> buildStore;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint> buildInBoundsGEP2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint> buildGEP2;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, uint, byte*, nint> buildExtractValue;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, uint, byte*, nint> buildInsertValue;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint> buildCall2;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setTailCall;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint> buildFence;
    private readonly delegate* unmanaged[Cdecl]<nint, int, nint, nint, int, int, nint> buildAtomicRmw;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int, int, int, nint> buildAtomicCmpXchg;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setOrdering;
    private readonly delegate* unmanaged[Cdecl]<nint, int, void> setVolatile;

    // ALU / Casts / Compare / Control
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildAdd;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildSub;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildMul;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildUDiv;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildSDiv;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildURem;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildSRem;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFAdd;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFSub;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFMul;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFDiv;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFRem;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> buildFNeg;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildShl;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildLShr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildAShr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildAnd;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildOr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildXor;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> buildNeg;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> buildNot;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildTrunc;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildZExt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildSExt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFPToUI;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFPToSI;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildUIToFP;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildSIToFP;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFPTrunc;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildFPExt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildPtrToInt;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildIntToPtr;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint> buildBitCast;
    private readonly delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte*, nint> buildICmp;
    private readonly delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte*, nint> buildFCmp;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, byte*, nint> buildPhi;
    private readonly delegate* unmanaged[Cdecl]<nint, nint*, nint*, uint, void> addIncoming;
    private readonly delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte*, nint> buildSelect;

    private LlvmCApi(string libraryPath, nint handle)
    {
        LibraryPath = libraryPath;
        libHandle = handle;

        nint Req(string name) => NativeLibrary.GetExport(libHandle, name);
        nint Opt(string name) => NativeLibrary.TryGetExport(libHandle, name, out nint p) ? p : 0;

        getVersion = (delegate* unmanaged[Cdecl]<uint*, uint*, uint*, void>)Req("LLVMGetVersion");
        uint maj = 0, min = 0, pat = 0;
        getVersion(&maj, &min, &pat);
        MajorVersion = maj;
        MinorVersion = min;
        PatchVersion = pat;

        disposeMessage = (delegate* unmanaged[Cdecl]<byte*, void>)Req("LLVMDisposeMessage");
        contextCreate = (delegate* unmanaged[Cdecl]<nint>)Req("LLVMContextCreate");
        contextDispose = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMContextDispose");
        moduleCreateWithNameInContext = (delegate* unmanaged[Cdecl]<byte*, nint, nint>)Req("LLVMModuleCreateWithNameInContext");
        disposeModule = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMDisposeModule");
        setDataLayout = (delegate* unmanaged[Cdecl]<nint, byte*, void>)Req("LLVMSetDataLayout");
        setTarget = (delegate* unmanaged[Cdecl]<nint, byte*, void>)Req("LLVMSetTarget");
        printModuleToFile = (delegate* unmanaged[Cdecl]<nint, byte*, byte**, int>)Req("LLVMPrintModuleToFile");
        writeBitcodeToFile = (delegate* unmanaged[Cdecl]<nint, byte*, int>)Req("LLVMWriteBitcodeToFile");
        linkModules2 = (delegate* unmanaged[Cdecl]<nint, nint, int>)Req("LLVMLinkModules2");
        verifyModule = (delegate* unmanaged[Cdecl]<nint, int, byte**, int>)Req("LLVMVerifyModule");

        getTargetFromTriple = (delegate* unmanaged[Cdecl]<byte*, nint*, byte**, int>)Req("LLVMGetTargetFromTriple");
        createTargetMachine = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, byte*, int, int, int, nint>)Req("LLVMCreateTargetMachine");
        disposeTargetMachine = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMDisposeTargetMachine");
        targetMachineEmitToFile = (delegate* unmanaged[Cdecl]<nint, nint, byte*, int, byte**, int>)Req("LLVMTargetMachineEmitToFile");
        createPassBuilderOptions = (delegate* unmanaged[Cdecl]<nint>)Req("LLVMCreatePassBuilderOptions");
        disposePassBuilderOptions = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMDisposePassBuilderOptions");
        runPasses = (delegate* unmanaged[Cdecl]<nint, byte*, nint, nint, nint>)Req("LLVMRunPasses");
        getErrorMessage = (delegate* unmanaged[Cdecl]<nint, byte*>)Req("LLVMGetErrorMessage");
        consumeError = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMConsumeError");

        initX86Info = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeX86TargetInfo");
        initX86Target = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeX86Target");
        initX86MC = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeX86TargetMC");
        initX86AsmPrinter = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeX86AsmPrinter");
        initX86AsmParser = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeX86AsmParser");
        initAArch64Info = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeAArch64TargetInfo");
        initAArch64Target = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeAArch64Target");
        initAArch64MC = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeAArch64TargetMC");
        initAArch64AsmPrinter = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeAArch64AsmPrinter");
        initAArch64AsmParser = (delegate* unmanaged[Cdecl]<void>)Opt("LLVMInitializeAArch64AsmParser");

        voidTypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMVoidTypeInContext");
        int1TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt1TypeInContext");
        int8TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt8TypeInContext");
        int16TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt16TypeInContext");
        int32TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt32TypeInContext");
        int64TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt64TypeInContext");
        int128TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMInt128TypeInContext");
        intTypeInContext = (delegate* unmanaged[Cdecl]<nint, uint, nint>)Req("LLVMIntTypeInContext");
        halfTypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMHalfTypeInContext");
        floatTypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMFloatTypeInContext");
        doubleTypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMDoubleTypeInContext");
        fp128TypeInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMFP128TypeInContext");
        pointerTypeInContext = (delegate* unmanaged[Cdecl]<nint, uint, nint>)Req("LLVMPointerTypeInContext");
        structTypeInContext = (delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint>)Req("LLVMStructTypeInContext");
        structCreateNamed = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)Req("LLVMStructCreateNamed");
        structSetBody = (delegate* unmanaged[Cdecl]<nint, nint*, uint, int, void>)Req("LLVMStructSetBody");
        arrayType2 = (delegate* unmanaged[Cdecl]<nint, ulong, nint>)Req("LLVMArrayType2");
        functionType = (delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint>)Req("LLVMFunctionType");
        typeOf = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMTypeOf");
        getTypeKind = (delegate* unmanaged[Cdecl]<nint, int>)Req("LLVMGetTypeKind");
        getIntTypeWidth = (delegate* unmanaged[Cdecl]<nint, uint>)Req("LLVMGetIntTypeWidth");
        globalGetValueType = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGlobalGetValueType");
        getAllocatedType = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetAllocatedType");
        getReturnType = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetReturnType");

        constInt = (delegate* unmanaged[Cdecl]<nint, ulong, int, nint>)Req("LLVMConstInt");
        constIntOfArbitraryPrecision = (delegate* unmanaged[Cdecl]<nint, uint, ulong*, nint>)Req("LLVMConstIntOfArbitraryPrecision");
        constReal = (delegate* unmanaged[Cdecl]<nint, double, nint>)Req("LLVMConstReal");
        constNull = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMConstNull");
        getPoison = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetPoison");
        getUndef = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetUndef");
        constStringInContext = (delegate* unmanaged[Cdecl]<nint, byte*, uint, int, nint>)Req("LLVMConstStringInContext");
        constStructInContext = (delegate* unmanaged[Cdecl]<nint, nint*, uint, int, nint>)Req("LLVMConstStructInContext");
        constNamedStruct = (delegate* unmanaged[Cdecl]<nint, nint*, uint, nint>)Req("LLVMConstNamedStruct");
        constArray2 = (delegate* unmanaged[Cdecl]<nint, nint*, ulong, nint>)Req("LLVMConstArray2");
        constPtrToInt = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Req("LLVMConstPtrToInt");
        constIntToPtr = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Req("LLVMConstIntToPtr");
        constInBoundsGEP2 = (delegate* unmanaged[Cdecl]<nint, nint, nint*, uint, nint>)Req("LLVMConstInBoundsGEP2");
        constBitCast = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Req("LLVMConstBitCast");

        addGlobal = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMAddGlobal");
        getNamedGlobal = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)Req("LLVMGetNamedGlobal");
        setInitializer = (delegate* unmanaged[Cdecl]<nint, nint, void>)Req("LLVMSetInitializer");
        replaceAllUsesWith = (delegate* unmanaged[Cdecl]<nint, nint, void>)Req("LLVMReplaceAllUsesWith");
        deleteGlobal = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMDeleteGlobal");
        setGlobalConstant = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetGlobalConstant");
        setLinkage = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetLinkage");
        setAlignment = (delegate* unmanaged[Cdecl]<nint, uint, void>)Req("LLVMSetAlignment");
        setUnnamedAddr = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetUnnamedAddr");
        addFunction = (delegate* unmanaged[Cdecl]<nint, byte*, nint, nint>)Req("LLVMAddFunction");
        getNamedFunction = (delegate* unmanaged[Cdecl]<nint, byte*, nint>)Req("LLVMGetNamedFunction");
        getParam = (delegate* unmanaged[Cdecl]<nint, uint, nint>)Req("LLVMGetParam");
        setFunctionCallConv = (delegate* unmanaged[Cdecl]<nint, uint, void>)Req("LLVMSetFunctionCallConv");
        getEnumAttributeKindForName = (delegate* unmanaged[Cdecl]<byte*, nuint, uint>)Req("LLVMGetEnumAttributeKindForName");
        createEnumAttribute = (delegate* unmanaged[Cdecl]<nint, uint, ulong, nint>)Req("LLVMCreateEnumAttribute");
        createTypeAttribute = (delegate* unmanaged[Cdecl]<nint, uint, nint, nint>)Req("LLVMCreateTypeAttribute");
        createStringAttribute = (delegate* unmanaged[Cdecl]<nint, byte*, uint, byte*, uint, nint>)Req("LLVMCreateStringAttribute");
        addAttributeAtIndex = (delegate* unmanaged[Cdecl]<nint, uint, nint, void>)Req("LLVMAddAttributeAtIndex");
        addCallSiteAttribute = (delegate* unmanaged[Cdecl]<nint, uint, nint, void>)Req("LLVMAddCallSiteAttribute");
        getInlineAsm = (delegate* unmanaged[Cdecl]<nint, byte*, nuint, byte*, nuint, int, int, int, int, nint>)Req("LLVMGetInlineAsm");

        createBuilderInContext = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMCreateBuilderInContext");
        disposeBuilder = (delegate* unmanaged[Cdecl]<nint, void>)Req("LLVMDisposeBuilder");
        appendBasicBlockInContext = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMAppendBasicBlockInContext");
        positionBuilderAtEnd = (delegate* unmanaged[Cdecl]<nint, nint, void>)Req("LLVMPositionBuilderAtEnd");
        positionBuilderBefore = (delegate* unmanaged[Cdecl]<nint, nint, void>)Req("LLVMPositionBuilderBefore");
        getInsertBlock = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetInsertBlock");
        getFirstInstruction = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetFirstInstruction");
        getBasicBlockTerminator = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMGetBasicBlockTerminator");
        buildRetVoid = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMBuildRetVoid");
        buildRet = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Req("LLVMBuildRet");
        buildBr = (delegate* unmanaged[Cdecl]<nint, nint, nint>)Req("LLVMBuildBr");
        buildCondBr = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint>)Req("LLVMBuildCondBr");
        buildSwitch = (delegate* unmanaged[Cdecl]<nint, nint, nint, uint, nint>)Req("LLVMBuildSwitch");
        addCase = (delegate* unmanaged[Cdecl]<nint, nint, nint, void>)Req("LLVMAddCase");
        buildUnreachable = (delegate* unmanaged[Cdecl]<nint, nint>)Req("LLVMBuildUnreachable");

        buildAlloca = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMBuildAlloca");
        buildLoad2 = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildLoad2");
        buildStore = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint>)Req("LLVMBuildStore");
        buildInBoundsGEP2 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint>)Req("LLVMBuildInBoundsGEP2");
        buildGEP2 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint>)Req("LLVMBuildGEP2");
        buildExtractValue = (delegate* unmanaged[Cdecl]<nint, nint, uint, byte*, nint>)Req("LLVMBuildExtractValue");
        buildInsertValue = (delegate* unmanaged[Cdecl]<nint, nint, nint, uint, byte*, nint>)Req("LLVMBuildInsertValue");
        buildCall2 = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint*, uint, byte*, nint>)Req("LLVMBuildCall2");
        setTailCall = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetTailCall");
        buildFence = (delegate* unmanaged[Cdecl]<nint, int, int, byte*, nint>)Req("LLVMBuildFence");
        buildAtomicRmw = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, int, int, nint>)Req("LLVMBuildAtomicRMW");
        buildAtomicCmpXchg = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, int, int, int, nint>)Req("LLVMBuildAtomicCmpXchg");
        setOrdering = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetOrdering");
        setVolatile = (delegate* unmanaged[Cdecl]<nint, int, void>)Req("LLVMSetVolatile");

        buildAdd = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildAdd");
        buildSub = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildSub");
        buildMul = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildMul");
        buildUDiv = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildUDiv");
        buildSDiv = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildSDiv");
        buildURem = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildURem");
        buildSRem = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildSRem");
        buildFAdd = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFAdd");
        buildFSub = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFSub");
        buildFMul = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFMul");
        buildFDiv = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFDiv");
        buildFRem = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFRem");
        buildFNeg = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMBuildFNeg");
        buildShl = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildShl");
        buildLShr = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildLShr");
        buildAShr = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildAShr");
        buildAnd = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildAnd");
        buildOr = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildOr");
        buildXor = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildXor");
        buildNeg = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMBuildNeg");
        buildNot = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMBuildNot");
        buildTrunc = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildTrunc");
        buildZExt = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildZExt");
        buildSExt = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildSExt");
        buildFPToUI = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFPToUI");
        buildFPToSI = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFPToSI");
        buildUIToFP = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildUIToFP");
        buildSIToFP = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildSIToFP");
        buildFPTrunc = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFPTrunc");
        buildFPExt = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildFPExt");
        buildPtrToInt = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildPtrToInt");
        buildIntToPtr = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildIntToPtr");
        buildBitCast = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, nint>)Req("LLVMBuildBitCast");
        buildICmp = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte*, nint>)Req("LLVMBuildICmp");
        buildFCmp = (delegate* unmanaged[Cdecl]<nint, int, nint, nint, byte*, nint>)Req("LLVMBuildFCmp");
        buildPhi = (delegate* unmanaged[Cdecl]<nint, nint, byte*, nint>)Req("LLVMBuildPhi");
        addIncoming = (delegate* unmanaged[Cdecl]<nint, nint*, nint*, uint, void>)Req("LLVMAddIncoming");
        buildSelect = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, byte*, nint>)Req("LLVMBuildSelect");
    }

    /// <summary>Loads (or retrieves cached) <c>libLLVM</c> from <paramref name="libPath"/> and validates <paramref name="expectedMajor"/>.</summary>
    public static bool TryLoad(string libPath, uint expectedMajor, out LlvmCApi? api, out string? error)
    {
        if (string.IsNullOrWhiteSpace(libPath))
        {
            api = null;
            error = "Missing required backend option 'lib_path'.";
            return false;
        }

        lock (CacheLock)
        {
            if (!Cache.TryGetValue(libPath, out var loaded))
            {
                if (!NativeLibrary.TryLoad(libPath, out nint handle))
                {
                    api = null;
                    error = $"Failed to load backend runtime library '{libPath}'.";
                    return false;
                }
                try
                {
                    loaded = new LlvmCApi(libPath, handle);
                }
                catch (Exception ex)
                {
                    NativeLibrary.Free(handle);
                    api = null;
                    error = $"Backend runtime library '{libPath}' is missing required C-ABI symbols: {ex.Message}";
                    return false;
                }
                Cache[libPath] = loaded;
            }

            if (expectedMajor != 0 && loaded.MajorVersion != expectedMajor)
            {
                api = null;
                error = $"LLVM major version mismatch for '{libPath}': expected {expectedMajor}, found {loaded.MajorVersion}.{loaded.MinorVersion}.{loaded.PatchVersion}.";
                return false;
            }

            api = loaded;
            error = null;
            return true;
        }
    }

    public void EnsureTargetsInitialized()
    {
        lock (initLock)
        {
            if (targetsInitialized) return;
            if (initX86Info != null) initX86Info();
            if (initX86Target != null) initX86Target();
            if (initX86MC != null) initX86MC();
            if (initX86AsmPrinter != null) initX86AsmPrinter();
            if (initX86AsmParser != null) initX86AsmParser();
            if (initAArch64Info != null) initAArch64Info();
            if (initAArch64Target != null) initAArch64Target();
            if (initAArch64MC != null) initAArch64MC();
            if (initAArch64AsmPrinter != null) initAArch64AsmPrinter();
            if (initAArch64AsmParser != null) initAArch64AsmParser();
            targetsInitialized = true;
        }
    }

    private static byte[] ToCString(string s)
    {
        int n = Encoding.UTF8.GetByteCount(s);
        byte[] buf = new byte[n + 1];
        Encoding.UTF8.GetBytes(s, buf);
        return buf;
    }

    private static string FromCString(byte* p)
        => p == null ? string.Empty : Marshal.PtrToStringUTF8((nint)p) ?? string.Empty;

    public LlvmContextRef CreateContext() => new(contextCreate());
    public void DisposeContext(LlvmContextRef ctx) { if (!ctx.IsNull) contextDispose(ctx.Handle); }

    public LlvmModuleRef CreateModule(string name, LlvmContextRef ctx)
    {
        fixed (byte* p = ToCString(name))
            return new(moduleCreateWithNameInContext(p, ctx.Handle));
    }
    public void DisposeModule(LlvmModuleRef mod) { if (!mod.IsNull) disposeModule(mod.Handle); }

    public void SetDataLayout(LlvmModuleRef mod, string dl)
    {
        fixed (byte* p = ToCString(dl)) setDataLayout(mod.Handle, p);
    }
    public void SetTarget(LlvmModuleRef mod, string triple)
    {
        fixed (byte* p = ToCString(triple)) setTarget(mod.Handle, p);
    }

    public bool LinkModules2(LlvmModuleRef dest, LlvmModuleRef src) => linkModules2(dest.Handle, src.Handle) == 0;

    public bool VerifyModule(LlvmModuleRef mod, out string? error)
    {
        byte* msg = null;
        int failed = verifyModule(mod.Handle, (int)LlvmVerifierFailureAction.ReturnStatus, &msg);
        if (msg != null)
        {
            error = FromCString(msg);
            disposeMessage(msg);
        }
        else
        {
            error = null;
        }
        return failed == 0;
    }

    public bool PrintModuleToFile(LlvmModuleRef mod, string path, out string? error)
    {
        byte* msg = null;
        fixed (byte* p = ToCString(path))
        {
            int failed = printModuleToFile(mod.Handle, p, &msg);
            if (msg != null)
            {
                error = FromCString(msg);
                disposeMessage(msg);
            }
            else
            {
                error = null;
            }
            return failed == 0;
        }
    }

    public bool WriteBitcodeToFile(LlvmModuleRef mod, string path)
    {
        fixed (byte* p = ToCString(path))
            return writeBitcodeToFile(mod.Handle, p) == 0;
    }

    public bool TryCreateTargetMachine(
        string triple,
        string cpu,
        string features,
        LlvmCodeGenOptLevel optLevel,
        LlvmRelocMode reloc,
        out LlvmTargetMachineRef tm,
        out string? error)
    {
        EnsureTargetsInitialized();
        nint target = 0;
        byte* msg = null;
        fixed (byte* tBytes = ToCString(triple))
        {
            if (getTargetFromTriple(tBytes, &target, &msg) != 0 || target == 0)
            {
                error = msg != null ? FromCString(msg) : $"Failed to resolve target '{triple}'.";
                if (msg != null) disposeMessage(msg);
                tm = default;
                return false;
            }
            fixed (byte* cBytes = ToCString(cpu))
            fixed (byte* fBytes = ToCString(features))
            {
                nint h = createTargetMachine(target, tBytes, cBytes, fBytes, (int)optLevel, (int)reloc, (int)LlvmCodeModel.Default);
                if (h == 0)
                {
                    error = $"Failed to create LLVM TargetMachine for '{triple}'.";
                    tm = default;
                    return false;
                }
                tm = new(h);
                error = null;
                return true;
            }
        }
    }

    public void DisposeTargetMachine(LlvmTargetMachineRef tm) { if (!tm.IsNull) disposeTargetMachine(tm.Handle); }

    public bool RunPasses(LlvmModuleRef mod, string passes, LlvmTargetMachineRef tm, out string? error)
    {
        nint opts = createPassBuilderOptions();
        try
        {
            fixed (byte* p = ToCString(passes))
            {
                nint err = runPasses(mod.Handle, p, tm.Handle, opts);
                if (err != 0)
                {
                    byte* msg = getErrorMessage(err);
                    error = FromCString(msg);
                    disposeMessage(msg);
                    consumeError(err);
                    return false;
                }
                error = null;
                return true;
            }
        }
        finally
        {
            if (opts != 0) disposePassBuilderOptions(opts);
        }
    }

    public bool EmitToFile(LlvmTargetMachineRef tm, LlvmModuleRef mod, string path, LlvmCodeGenFileType fileType, out string? error)
    {
        byte* msg = null;
        fixed (byte* p = ToCString(path))
        {
            int failed = targetMachineEmitToFile(tm.Handle, mod.Handle, p, (int)fileType, &msg);
            if (msg != null)
            {
                error = FromCString(msg);
                disposeMessage(msg);
            }
            else
            {
                error = null;
            }
            return failed == 0;
        }
    }

    // Types
    public LlvmTypeRef VoidType(LlvmContextRef ctx) => new(voidTypeInContext(ctx.Handle));
    public LlvmTypeRef Int1Type(LlvmContextRef ctx) => new(int1TypeInContext(ctx.Handle));
    public LlvmTypeRef Int8Type(LlvmContextRef ctx) => new(int8TypeInContext(ctx.Handle));
    public LlvmTypeRef Int16Type(LlvmContextRef ctx) => new(int16TypeInContext(ctx.Handle));
    public LlvmTypeRef Int32Type(LlvmContextRef ctx) => new(int32TypeInContext(ctx.Handle));
    public LlvmTypeRef Int64Type(LlvmContextRef ctx) => new(int64TypeInContext(ctx.Handle));
    public LlvmTypeRef Int128Type(LlvmContextRef ctx) => new(int128TypeInContext(ctx.Handle));
    public LlvmTypeRef IntType(LlvmContextRef ctx, uint bits) => new(intTypeInContext(ctx.Handle, bits));
    public LlvmTypeRef HalfType(LlvmContextRef ctx) => new(halfTypeInContext(ctx.Handle));
    public LlvmTypeRef FloatType(LlvmContextRef ctx) => new(floatTypeInContext(ctx.Handle));
    public LlvmTypeRef DoubleType(LlvmContextRef ctx) => new(doubleTypeInContext(ctx.Handle));
    public LlvmTypeRef FP128Type(LlvmContextRef ctx) => new(fp128TypeInContext(ctx.Handle));
    public LlvmTypeRef PtrType(LlvmContextRef ctx, uint addrSpace = 0) => new(pointerTypeInContext(ctx.Handle, addrSpace));

    public LlvmTypeRef StructType(LlvmContextRef ctx, ReadOnlySpan<LlvmTypeRef> fields, bool packed = false)
    {
        nint* arr = stackalloc nint[fields.Length];
        for (int i = 0; i < fields.Length; i++) arr[i] = fields[i].Handle;
        return new(structTypeInContext(ctx.Handle, arr, (uint)fields.Length, packed ? 1 : 0));
    }

    public LlvmTypeRef CreateNamedStruct(LlvmContextRef ctx, string name)
    {
        fixed (byte* p = ToCString(name))
            return new(structCreateNamed(ctx.Handle, p));
    }

    public void StructSetBody(LlvmTypeRef structTy, ReadOnlySpan<LlvmTypeRef> fields, bool packed = false)
    {
        nint* arr = stackalloc nint[fields.Length];
        for (int i = 0; i < fields.Length; i++) arr[i] = fields[i].Handle;
        structSetBody(structTy.Handle, arr, (uint)fields.Length, packed ? 1 : 0);
    }

    public LlvmTypeRef ArrayType(LlvmTypeRef elem, ulong count) => new(arrayType2(elem.Handle, count));

    public LlvmTypeRef FunctionType(LlvmTypeRef ret, ReadOnlySpan<LlvmTypeRef> paramTypes, bool isVarArg = false)
    {
        nint* arr = stackalloc nint[paramTypes.Length];
        for (int i = 0; i < paramTypes.Length; i++) arr[i] = paramTypes[i].Handle;
        return new(functionType(ret.Handle, arr, (uint)paramTypes.Length, isVarArg ? 1 : 0));
    }

    public LlvmTypeRef TypeOf(LlvmValueRef val) => new(typeOf(val.Handle));
    public LlvmTypeKind GetTypeKind(LlvmTypeRef ty) => (LlvmTypeKind)getTypeKind(ty.Handle);
    public uint GetIntTypeWidth(LlvmTypeRef ty) => getIntTypeWidth(ty.Handle);
    public LlvmTypeRef GlobalGetValueType(LlvmValueRef global) => new(globalGetValueType(global.Handle));
    public LlvmTypeRef GetAllocatedType(LlvmValueRef alloca) => new(getAllocatedType(alloca.Handle));
    public LlvmTypeRef GetReturnType(LlvmTypeRef fnTy) => new(getReturnType(fnTy.Handle));

    // Constants
    public LlvmValueRef ConstInt(LlvmTypeRef ty, ulong val, bool signExtend = false) => new(constInt(ty.Handle, val, signExtend ? 1 : 0));
    public LlvmValueRef ConstInt128(LlvmTypeRef ty, ulong lo, ulong hi)
    {
        ulong* words = stackalloc ulong[2];
        words[0] = lo;
        words[1] = hi;
        return new(constIntOfArbitraryPrecision(ty.Handle, 2, words));
    }
    public LlvmValueRef ConstReal(LlvmTypeRef ty, double val) => new(constReal(ty.Handle, val));
    public LlvmValueRef ConstNull(LlvmTypeRef ty) => new(constNull(ty.Handle));
    public LlvmValueRef GetPoison(LlvmTypeRef ty) => new(getPoison(ty.Handle));
    public LlvmValueRef GetUndef(LlvmTypeRef ty) => new(getUndef(ty.Handle));
    public LlvmValueRef ConstString(LlvmContextRef ctx, ReadOnlySpan<byte> bytes, bool appendNull = true)
    {
        fixed (byte* p = bytes)
            return new(constStringInContext(ctx.Handle, p, (uint)bytes.Length, appendNull ? 0 : 1));
    }
    public LlvmValueRef ConstStruct(LlvmContextRef ctx, ReadOnlySpan<LlvmValueRef> vals, bool packed = false)
    {
        nint* arr = stackalloc nint[vals.Length];
        for (int i = 0; i < vals.Length; i++) arr[i] = vals[i].Handle;
        return new(constStructInContext(ctx.Handle, arr, (uint)vals.Length, packed ? 1 : 0));
    }
    public LlvmValueRef ConstNamedStruct(LlvmTypeRef ty, ReadOnlySpan<LlvmValueRef> vals)
    {
        nint* arr = stackalloc nint[vals.Length];
        for (int i = 0; i < vals.Length; i++) arr[i] = vals[i].Handle;
        return new(constNamedStruct(ty.Handle, arr, (uint)vals.Length));
    }
    public LlvmValueRef ConstArray(LlvmTypeRef elemTy, ReadOnlySpan<LlvmValueRef> vals)
    {
        if (vals.Length == 0)
            return new(constArray2(elemTy.Handle, null, 0));
        nint* arr = stackalloc nint[vals.Length];
        for (int i = 0; i < vals.Length; i++) arr[i] = vals[i].Handle;
        return new(constArray2(elemTy.Handle, arr, (ulong)vals.Length));
    }
    public LlvmValueRef ConstPtrToInt(LlvmValueRef val, LlvmTypeRef ty) => new(constPtrToInt(val.Handle, ty.Handle));
    public LlvmValueRef ConstIntToPtr(LlvmValueRef val, LlvmTypeRef ty) => new(constIntToPtr(val.Handle, ty.Handle));
    public LlvmValueRef ConstInBoundsGEP2(LlvmTypeRef elemTy, LlvmValueRef basePtr, ReadOnlySpan<LlvmValueRef> indices)
    {
        nint* arr = stackalloc nint[indices.Length];
        for (int i = 0; i < indices.Length; i++) arr[i] = indices[i].Handle;
        return new(constInBoundsGEP2(elemTy.Handle, basePtr.Handle, arr, (uint)indices.Length));
    }
    public LlvmValueRef ConstBitCast(LlvmValueRef val, LlvmTypeRef ty) => new(constBitCast(val.Handle, ty.Handle));

    // Globals / Functions / Attrs
    public LlvmValueRef AddGlobal(LlvmModuleRef mod, LlvmTypeRef ty, string name)
    {
        fixed (byte* p = ToCString(name)) return new(addGlobal(mod.Handle, ty.Handle, p));
    }
    public LlvmValueRef GetNamedGlobal(LlvmModuleRef mod, string name)
    {
        fixed (byte* p = ToCString(name)) return new(getNamedGlobal(mod.Handle, p));
    }
    public void SetInitializer(LlvmValueRef global, LlvmValueRef init) => setInitializer(global.Handle, init.Handle);
    public void ReplaceAllUsesWith(LlvmValueRef oldVal, LlvmValueRef newVal) => replaceAllUsesWith(oldVal.Handle, newVal.Handle);
    public void DeleteGlobal(LlvmValueRef global) => deleteGlobal(global.Handle);
    public void SetGlobalConstant(LlvmValueRef global, bool isConst) => setGlobalConstant(global.Handle, isConst ? 1 : 0);
    public void SetLinkage(LlvmValueRef globalOrFn, LlvmLinkage linkage) => setLinkage(globalOrFn.Handle, (int)linkage);
    public void SetAlignment(LlvmValueRef val, uint align) { if (align > 0) setAlignment(val.Handle, align); }
    public void SetUnnamedAddr(LlvmValueRef global, LlvmUnnamedAddr mode) => setUnnamedAddr(global.Handle, (int)mode);

    public LlvmValueRef AddFunction(LlvmModuleRef mod, string name, LlvmTypeRef fnTy)
    {
        fixed (byte* p = ToCString(name)) return new(addFunction(mod.Handle, p, fnTy.Handle));
    }
    public LlvmValueRef GetNamedFunction(LlvmModuleRef mod, string name)
    {
        fixed (byte* p = ToCString(name)) return new(getNamedFunction(mod.Handle, p));
    }
    public LlvmValueRef GetParam(LlvmValueRef fn, uint index) => new(getParam(fn.Handle, index));
    public void SetFunctionCallConv(LlvmValueRef fn, LlvmCallConv cc) => setFunctionCallConv(fn.Handle, (uint)cc);

    public uint GetEnumAttrKind(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        fixed (byte* p = bytes) return getEnumAttributeKindForName(p, (nuint)bytes.Length);
    }
    public LlvmAttributeRef CreateEnumAttr(LlvmContextRef ctx, string name, ulong val = 0)
    {
        uint kind = GetEnumAttrKind(name);
        return kind == 0 ? default : new(createEnumAttribute(ctx.Handle, kind, val));
    }
    public LlvmAttributeRef CreateStringAttr(LlvmContextRef ctx, string key, string value)
    {
        byte[] k = Encoding.UTF8.GetBytes(key);
        byte[] v = Encoding.UTF8.GetBytes(value);
        fixed (byte* kp = k)
        fixed (byte* vp = v)
            return new(createStringAttribute(ctx.Handle, kp, (uint)k.Length, vp, (uint)v.Length));
    }
    public void AddAttrAtIndex(LlvmValueRef fn, uint index, LlvmAttributeRef attr)
    {
        if (!attr.IsNull) addAttributeAtIndex(fn.Handle, index, attr.Handle);
    }
    public void AddCallSiteAttr(LlvmValueRef call, uint index, LlvmAttributeRef attr)
    {
        if (!attr.IsNull) addCallSiteAttribute(call.Handle, index, attr.Handle);
    }
    public LlvmValueRef GetInlineAsm(LlvmTypeRef fnTy, string asm, string constraints, bool hasSideEffects = true, bool isAlignStack = false)
    {
        byte[] a = Encoding.UTF8.GetBytes(asm);
        byte[] c = Encoding.UTF8.GetBytes(constraints);
        fixed (byte* ap = a)
        fixed (byte* cp = c)
            return new(getInlineAsm(fnTy.Handle, ap, (nuint)a.Length, cp, (nuint)c.Length, hasSideEffects ? 1 : 0, isAlignStack ? 1 : 0, 0, 0));
    }

    // Builder
    public LlvmBuilderRef CreateBuilder(LlvmContextRef ctx) => new(createBuilderInContext(ctx.Handle));
    public void DisposeBuilder(LlvmBuilderRef b) { if (!b.IsNull) disposeBuilder(b.Handle); }
    public LlvmBasicBlockRef AppendBasicBlock(LlvmContextRef ctx, LlvmValueRef fn, string name)
    {
        fixed (byte* p = ToCString(name)) return new(appendBasicBlockInContext(ctx.Handle, fn.Handle, p));
    }
    public void PositionAtEnd(LlvmBuilderRef b, LlvmBasicBlockRef bb) => positionBuilderAtEnd(b.Handle, bb.Handle);
    public void PositionBefore(LlvmBuilderRef b, LlvmValueRef inst) => positionBuilderBefore(b.Handle, inst.Handle);
    public LlvmBasicBlockRef GetInsertBlock(LlvmBuilderRef b) => new(getInsertBlock(b.Handle));
    public LlvmValueRef GetFirstInstruction(LlvmBasicBlockRef bb) => new(getFirstInstruction(bb.Handle));
    public bool BlockHasTerminator(LlvmBasicBlockRef bb) => !bb.IsNull && getBasicBlockTerminator(bb.Handle) != 0;

    public LlvmValueRef BuildRetVoid(LlvmBuilderRef b) => new(buildRetVoid(b.Handle));
    public LlvmValueRef BuildRet(LlvmBuilderRef b, LlvmValueRef v) => new(buildRet(b.Handle, v.Handle));
    public LlvmValueRef BuildBr(LlvmBuilderRef b, LlvmBasicBlockRef dst) => new(buildBr(b.Handle, dst.Handle));
    public LlvmValueRef BuildCondBr(LlvmBuilderRef b, LlvmValueRef cond, LlvmBasicBlockRef t, LlvmBasicBlockRef f) => new(buildCondBr(b.Handle, cond.Handle, t.Handle, f.Handle));
    public LlvmValueRef BuildSwitch(LlvmBuilderRef b, LlvmValueRef v, LlvmBasicBlockRef def, uint numCases) => new(buildSwitch(b.Handle, v.Handle, def.Handle, numCases));
    public void AddCase(LlvmValueRef sw, LlvmValueRef onVal, LlvmBasicBlockRef dst) => addCase(sw.Handle, onVal.Handle, dst.Handle);
    public LlvmValueRef BuildUnreachable(LlvmBuilderRef b) => new(buildUnreachable(b.Handle));

    public LlvmValueRef BuildAlloca(LlvmBuilderRef b, LlvmTypeRef ty, string name = "")
    {
        fixed (byte* p = ToCString(name)) return new(buildAlloca(b.Handle, ty.Handle, p));
    }
    public LlvmValueRef BuildLoad(LlvmBuilderRef b, LlvmTypeRef ty, LlvmValueRef ptr, string name = "")
    {
        fixed (byte* p = ToCString(name)) return new(buildLoad2(b.Handle, ty.Handle, ptr.Handle, p));
    }
    public LlvmValueRef BuildStore(LlvmBuilderRef b, LlvmValueRef val, LlvmValueRef ptr) => new(buildStore(b.Handle, val.Handle, ptr.Handle));
    public LlvmValueRef BuildInBoundsGEP(LlvmBuilderRef b, LlvmTypeRef elemTy, LlvmValueRef ptr, ReadOnlySpan<LlvmValueRef> indices, string name = "")
    {
        nint* arr = stackalloc nint[indices.Length];
        for (int i = 0; i < indices.Length; i++) arr[i] = indices[i].Handle;
        fixed (byte* p = ToCString(name)) return new(buildInBoundsGEP2(b.Handle, elemTy.Handle, ptr.Handle, arr, (uint)indices.Length, p));
    }
    public LlvmValueRef BuildExtractValue(LlvmBuilderRef b, LlvmValueRef agg, uint idx, string name = "")
    {
        fixed (byte* p = ToCString(name)) return new(buildExtractValue(b.Handle, agg.Handle, idx, p));
    }
    public LlvmValueRef BuildInsertValue(LlvmBuilderRef b, LlvmValueRef agg, LlvmValueRef elem, uint idx, string name = "")
    {
        fixed (byte* p = ToCString(name)) return new(buildInsertValue(b.Handle, agg.Handle, elem.Handle, idx, p));
    }
    public LlvmValueRef BuildCall(LlvmBuilderRef b, LlvmTypeRef fnTy, LlvmValueRef fn, ReadOnlySpan<LlvmValueRef> args, string name = "")
    {
        nint* arr = stackalloc nint[args.Length];
        for (int i = 0; i < args.Length; i++) arr[i] = args[i].Handle;
        fixed (byte* p = ToCString(name)) return new(buildCall2(b.Handle, fnTy.Handle, fn.Handle, arr, (uint)args.Length, p));
    }
    public void SetTailCall(LlvmValueRef call, bool isTail) => setTailCall(call.Handle, isTail ? 1 : 0);
    public LlvmValueRef BuildFence(LlvmBuilderRef b, LlvmAtomicOrdering ord, bool singleThread = false, string name = "")
    {
        fixed (byte* p = ToCString(name)) return new(buildFence(b.Handle, (int)ord, singleThread ? 1 : 0, p));
    }
    public LlvmValueRef BuildAtomicRmw(LlvmBuilderRef b, LlvmAtomicRmwBinOp op, LlvmValueRef ptr, LlvmValueRef val, LlvmAtomicOrdering ord)
        => new(buildAtomicRmw(b.Handle, (int)op, ptr.Handle, val.Handle, (int)ord, 0));
    public LlvmValueRef BuildCmpXchg(LlvmBuilderRef b, LlvmValueRef ptr, LlvmValueRef cmp, LlvmValueRef val, LlvmAtomicOrdering succ, LlvmAtomicOrdering fail)
        => new(buildAtomicCmpXchg(b.Handle, ptr.Handle, cmp.Handle, val.Handle, (int)succ, (int)fail, 0));
    public void SetOrdering(LlvmValueRef inst, LlvmAtomicOrdering ord) => setOrdering(inst.Handle, (int)ord);
    public void SetVolatile(LlvmValueRef inst, bool isVolatile) => setVolatile(inst.Handle, isVolatile ? 1 : 0);

    public LlvmValueRef BuildAdd(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildAdd(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildSub(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSub(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildMul(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildMul(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildUDiv(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildUDiv(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildSDiv(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSDiv(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildURem(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildURem(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildSRem(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSRem(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFAdd(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFAdd(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFSub(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFSub(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFMul(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFMul(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFDiv(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFDiv(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFRem(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFRem(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFNeg(LlvmBuilderRef b, LlvmValueRef v, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFNeg(b.Handle, v.Handle, p)); }
    public LlvmValueRef BuildShl(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildShl(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildLShr(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildLShr(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildAShr(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildAShr(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildAnd(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildAnd(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildOr(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildOr(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildXor(LlvmBuilderRef b, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildXor(b.Handle, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildNeg(LlvmBuilderRef b, LlvmValueRef v, string name = "") { fixed (byte* p = ToCString(name)) return new(buildNeg(b.Handle, v.Handle, p)); }
    public LlvmValueRef BuildNot(LlvmBuilderRef b, LlvmValueRef v, string name = "") { fixed (byte* p = ToCString(name)) return new(buildNot(b.Handle, v.Handle, p)); }
    public LlvmValueRef BuildTrunc(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildTrunc(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildZExt(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildZExt(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildSExt(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSExt(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildFPToUI(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFPToUI(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildFPToSI(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFPToSI(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildUIToFP(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildUIToFP(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildSIToFP(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSIToFP(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildFPTrunc(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFPTrunc(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildFPExt(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFPExt(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildPtrToInt(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildPtrToInt(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildIntToPtr(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildIntToPtr(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildBitCast(LlvmBuilderRef b, LlvmValueRef v, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildBitCast(b.Handle, v.Handle, ty.Handle, p)); }
    public LlvmValueRef BuildICmp(LlvmBuilderRef b, LlvmIntPredicate pred, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildICmp(b.Handle, (int)pred, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildFCmp(LlvmBuilderRef b, LlvmRealPredicate pred, LlvmValueRef l, LlvmValueRef r, string name = "") { fixed (byte* p = ToCString(name)) return new(buildFCmp(b.Handle, (int)pred, l.Handle, r.Handle, p)); }
    public LlvmValueRef BuildPhi(LlvmBuilderRef b, LlvmTypeRef ty, string name = "") { fixed (byte* p = ToCString(name)) return new(buildPhi(b.Handle, ty.Handle, p)); }
    public void AddIncoming(LlvmValueRef phi, ReadOnlySpan<LlvmValueRef> vals, ReadOnlySpan<LlvmBasicBlockRef> blocks)
    {
        nint* vs = stackalloc nint[vals.Length];
        nint* bs = stackalloc nint[blocks.Length];
        for (int i = 0; i < vals.Length; i++) { vs[i] = vals[i].Handle; bs[i] = blocks[i].Handle; }
        addIncoming(phi.Handle, vs, bs, (uint)vals.Length);
    }
    public LlvmValueRef BuildSelect(LlvmBuilderRef b, LlvmValueRef c, LlvmValueRef t, LlvmValueRef f, string name = "") { fixed (byte* p = ToCString(name)) return new(buildSelect(b.Handle, c.Handle, t.Handle, f.Handle, p)); }
}
