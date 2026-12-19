using System;
using System.IO;
using System.Linq;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class SysIntrinsicTests
{
    private static string GetTestFile(params string[] relativeParts) =>
        TestWorkspaceHelper.GetFile(relativeParts);

    [Fact]
    public void StdCore_WithSyscallIntrinsics_ResolvesCleanly()
    {
        string stdCorePath = GetTestFile("Std.Core.mh");
        var compilation = MahoCompiler.AnalyzeFiles([stdCorePath], Path.GetDirectoryName(stdCorePath));

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.Exit");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.Write");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.VirtualAlloc");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.StatPath");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.ProcessSpawn");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.ThreadSpawn");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.SocketConnect");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.Poll");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Memory.Copy");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Atomic.CompareExchange");
    }

    [Fact]
    public void SysIntrinsic_CallRequiresUnsafeContext()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var bad = Compilation.FromSource($$"""
            {{stdCore}}

            public func BadCaller() -> ()
            {
                let handle: NUInt = 0u;
                SysStdHandle(StreamKind.Stdout, &handle as NUInt mut*);
            }
            """);

        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH2040");
    }

    [Fact]
    public void SysIntrinsic_WrongContractOrMissingUnsafeOnly_ReportsDiagnostics()
    {
        string prelude = CompilerTestBed.FullPrelude + """

            [IntrinsicType("UInt32")]
            public struct uint32
            {
                [IntrinsicFunction("UInt32.<u32>")]
                public literal u32(v: int);
            }
            """;

        var unknownSig = Compilation.FromSource($$"""
            {{prelude}}

            [IntrinsicFunction("Sys.DoesNotExist")]
            public unsafeonly func Nope() -> ();
            """);
        Assert.Contains(unknownSig.Diagnostics, d => d.Code == "MH0541");

        var missingUnsafeOnly = Compilation.FromSource($$"""
            {{prelude}}

            [IntrinsicFunction("Sys.PageSize")]
            public func BadPageSize() -> nuint;
            """);
        Assert.Contains(missingUnsafeOnly.Diagnostics, d => d.Code == "MH0020" && d.Message.Contains("unsafeonly"));

        var wrongParam = Compilation.FromSource($$"""
            {{prelude}}

            public enum FakeErr with uint32 { Ok = 0 }

            [IntrinsicFunction("Sys.Write")]
            public unsafeonly func BadWrite(handle: nuint, buf: uint8*, len: nuint, outWritten: nuint*) -> FakeErr;
            """);
        Assert.True(wrongParam.HasErrors);
        Assert.Contains(wrongParam.Diagnostics, d => d.Code == "MH0020");
    }

    [Fact]
    public void Console_HelloWorld_And_FileStreamAPIs_CompileCleanlyInSafeCode()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            public func Main() -> ()
            {
                Console.WriteLine("Hello, Maho!");
                Console.Write("Ping");
                Console.ErrorWriteLine("Err");
                Console.TryWrite("Safe");

                let wRes: Result<StreamWriter, IoError> = File.OpenWrite("out.txt");
                match (wRes)
                {
                    Ok(mut writer) =>
                    {
                        writer.WriteAll("abc" as UInt8[]&);
                        writer.Flush();
                        writer.Close();
                    },
                    Err(e) => ()
                };

                let rRes: Result<StreamReader, IoError> = File.OpenRead("out.txt");
                match (rRes)
                {
                    Ok(mut reader) =>
                    {
                        reader.Seek(0i64, SeekWhence.Start);
                        reader.Stat();
                        reader.Close();
                    },
                    Err(e) => ()
                };
            }
            """);

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Console_StdoutImmutable_While_OutIsMutableRebindable()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var validRebind = Compilation.FromSource($$"""
            {{stdCore}}

            public struct CustomWriter : Writer
            {
                public func Write(this mut&, data: UInt8[]&) -> Result<NUInt, IoError>
                {
                    return Result::<NUInt, IoError>.Ok(data->Length);
                }

                public func Flush(this mut&) -> Result<(), IoError>
                {
                    return Result::<(), IoError>.Ok(());
                }
            }

            public func Test(custom: CustomWriter mut&) -> ()
            {
                Console.Out = custom;
                Console.WriteLine("Redirected");
                Console.Out = Console.Stdout;
            }
            """);

        Assert.False(
            validRebind.HasErrors,
            string.Join("\n", validRebind.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidAssignStdout = Compilation.FromSource($$"""
            {{stdCore}}

            public func Bad(other: StreamWriter mut&) -> ()
            {
                Console.Stdout = other;
            }
            """);

        Assert.True(invalidAssignStdout.HasErrors);
        Assert.Contains(invalidAssignStdout.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void Pointer_AllocatorSeparation_And_UnsafeOnlySliceCasts()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var safeCastsAndBox = Compilation.FromSource($$"""
            {{stdCore}}

            public func SafeChecks(x: Int32 mut&, s: Str&) -> ()
            {
                let p: Int32 mut* = x as Int32 mut*;
                let vp: Struct mut* = p as Struct mut*;
                let bytes: UInt8[]& = s as UInt8[]&;
                let b: Box<Int32> = new Box<Int32>(42i32);
            }
            """);

        Assert.False(
            safeCastsAndBox.HasErrors,
            string.Join("\n", safeCastsAndBox.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var unsafeSliceCastOutsideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            public func BadSlicePtr(s: Str&) -> UInt8*
            {
                let bytes: UInt8[]& = s as UInt8[]&;
                return bytes as UInt8*;
            }
            """);

        Assert.True(unsafeSliceCastOutsideUnsafe.HasErrors);
        Assert.Contains(unsafeSliceCastOutsideUnsafe.Diagnostics, d => d.Code == "MH2040");

        var unsafeSliceCastInsideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            public func GoodSlicePtr(s: Str&) -> UInt8*
            {
                let bytes: UInt8[]& = s as UInt8[]&;
                unsafe
                {
                    return bytes as UInt8*;
                }
            }
            """);

        Assert.False(
            unsafeSliceCastInsideUnsafe.HasErrors,
            string.Join("\n", unsafeSliceCastInsideUnsafe.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // Verify Pointer/MutablePointer no longer contain allocation or WriteUninit/AsMutRef methods
        var mutPtrHandle = ResolutionContext.GetHandle(
            Assert.Single(safeCastsAndBox.Context.TypeSymbols, t => t.Name.Text == "MutablePointer"));
        var mutPtrMethods = safeCastsAndBox.Context.MethodSymbols
            .Where(m => m.Parent == mutPtrHandle)
            .Select(m => m.Name.Text)
            .ToList();
        Assert.DoesNotContain("AllocUninit", mutPtrMethods);
        Assert.DoesNotContain("AllocSlice", mutPtrMethods);
        Assert.DoesNotContain("WriteUninit", mutPtrMethods);
        Assert.DoesNotContain("AsMutRef", mutPtrMethods);
    }

    [Fact]
    public void Console_WriteLine_Overloads_And_SampleTestMh_ResolveCleanly()
    {
        string stdCorePath = GetTestFile("Std.Core.mh");
        string testMhPath = GetTestFile("Test.mh");

        var sampleCompilation = MahoCompiler.AnalyzeFiles([stdCorePath, testMhPath], Path.GetDirectoryName(stdCorePath));
        Assert.False(
            sampleCompilation.HasErrors,
            string.Join("\n", sampleCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        string stdCore = File.ReadAllText(stdCorePath);
        var overloadsAndLiterals = Compilation.FromSource($$"""
            {{stdCore}}

            public func Check() -> ()
            {
                Console.WriteLine();
                Console.WriteLine("with arg");
                Console.ErrorWriteLine();
                Console.ErrorWriteLine("err arg");
                let v: Int32 = Int32.i32::<7>();
            }
            """);

        Assert.False(
            overloadsAndLiterals.HasErrors,
            string.Join("\n", overloadsAndLiterals.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Extern_Modifier_WithLinkAndCallingConvention_And_BodyValidation()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var valid = Compilation.FromSource($$"""
            {{stdCore}}

            [Import("c")]
            [CallingConvention(CallingAbi.C)]
            public extern unsafeonly func c_strlen(s: UInt8*) -> NUInt;

            [Import("m")]
            [CallingConvention(CallingAbi.C)]
            public extern func c_sin(x: Float64) -> Float64;

            public struct NativeApi
            {
                [Import("LLVM")]
                [CallingConvention(CallingAbi.C)]
                public extern unsafeonly func LLVMContextCreate() -> Struct mut*;
            }

            public func UseExterns() -> Float64
            {
                unsafe
                {
                    let bytes: UInt8[]& = "hello" as UInt8[]&;
                    let n: NUInt = c_strlen(bytes as UInt8*);
                    let ctx: Struct mut* = NativeApi.LLVMContextCreate();
                }
                return c_sin(1.0f64);
            }
            """);

        Assert.False(
            valid.HasErrors,
            string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var cStrlen = Assert.Single(valid.Context.FunctionSymbols, f => f.Name.Text == "c_strlen");
        Assert.True(cStrlen.Flags.HasFlag(FunctionFlags.Extern));
        Assert.True(cStrlen.Flags.HasFlag(FunctionFlags.UnsafeOnly));

        var badExternWithBody = Compilation.FromSource($$"""
            {{stdCore}}

            [Import("c")]
            public extern func BadExtern() -> Int32
            {
                return 0;
            }
            """);

        Assert.True(badExternWithBody.HasErrors);
        Assert.Contains(badExternWithBody.Diagnostics, d => d.Code == "MH0579");
    }

    [Fact]
    public void Tier4To7_SysIntrinsics_MemoryAtomics_And_NumericOperators_CompileCleanly()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            func ThreadWorker(arg: Struct mut*) -> Struct mut*
            {
                return arg;
            }

            public func ExerciseNumericsAndSys() -> Bool
            {
                let a8: Int8 = -3i8 + 7i8;
                let a16: Int16 = 100i16 * 2i16;
                let a64: Int64 = (1000i64 - 25i64) << 1i64;
                let u8v: UInt8 = 0x2Au8 & 0x0Fu8;
                let u16v: UInt16 = 10u16 | 4u16;
                let u32v: UInt32 = 64u32 >> 2u32;
                let u64v: UInt64 = ~0u64 ^ 15u64;
                let f32v: Float32 = -1.5f32 + 3.0f32;
                let f64v: Float64 = (10.0f64 / 2.5f64) - 1.0f64;

                let mut atomicSlot: UInt32 = 1u32;
                let mut expected: UInt32 = 1u32;
                let mut buf: UInt8[16] = [0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8];
                let mut pollFd: SysPollFd = new SysPollFd { handle = 0, requested = 1u32, returned = 0u32 };

                unsafe
                {
                    MemorySet((&buf[0]) as Struct mut*, 0xABu8, 4);
                    let swapped: Bool = AtomicCompareExchange::<UInt32>(
                        (&atomicSlot) as UInt32 mut*,
                        (&expected) as UInt32 mut*,
                        2u32,
                        MemoryOrder.SeqCst,
                        MemoryOrder.Relaxed);

                    let mut thr: NUInt = 0;
                    let entry: Function<Struct mut*, Struct mut*> = ThreadWorker;
                    let tErr: SysError = SysThreadSpawn(entry, PtrFromAddressMut::<Struct>(0), (&thr) as NUInt mut*);
                    if (tErr == SysError.Ok)
                        SysThreadJoin(thr);

                    let mut sock: NUInt = 0;
                    let sErr: SysError = SysSocketCreate(SocketDomain.IPv4, SocketType.Stream, (&sock) as NUInt mut*);
                    let mut ready: NUInt = 0;
                    SysPoll((&pollFd) as SysPollFd mut*, 1, 0i64, (&ready) as NUInt mut*);

                    return swapped && (a64 > 0i64) && (f64v > 0.0f64);
                }
            }
            """);

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CoreCollections_FreeList_And_TextUtilities_CompileCleanly()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            public func ExerciseStdlib() -> Int32
            {
                let mut alloc: FreeListAllocator = new FreeListAllocator();
                let block: Struct mut* = alloc.Allocate(64, 8);
                let grown: Struct mut* = alloc.Reallocate(block, 64, 128, 8);
                alloc.Deallocate(grown as Struct*, 128, 8);

                let mut nums: List<Int32> = new List<Int32>();
                nums.Push(10);
                nums.Push(20);
                let first: Int32& = nums[0];

                let mut s: String = new String("Hello, ");
                s.PushStr("Maho");
                s.PushChar(33u32);
                let okUtf8: Bool = String.IsValidUtf8(s.AsBytes());

                let parsed: Int32 = Int32.Parse("  -42 ");
                let numStr: String = parsed.ToString();

                let mut table: Dict<String, Int32> = new Dict<String, Int32>();
                table.Insert(numStr, parsed);
                let mut lookup: String = String.FromStr("-42");
                let found: Bool = table.ContainsKey(&lookup);

                let mut idMap: Dict<Int32, Int64> = new Dict<Int32, Int64>();
                idMap.Insert(1, 999i64);
                let key1: Int32 = 1;
                let valRef: Optional<Int64&> = idMap.TryGet(&key1);

                if (okUtf8 && found)
                    return *first + parsed;
                return 0;
            }
            """);

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MoveAnalysis_NestedEarlyReturnInsideWhileElse_ConvergesCleanly()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            public func ScanDigits(text: Str&) -> Optional<Int32>
            {
                let bytes: UInt8[]& = text as UInt8[]&;
                let len: NUInt = bytes->Length;
                let mut i: NUInt = 0;
                let mut acc: Int64 = 0i64;
                let mut negative: Bool = false;
                while (i < len)
                {
                    let b: UInt8 = bytes[i];
                    if (b >= 48u8 && b <= 57u8)
                    {
                        acc = (acc * 10i64) + (((b - 48u8) as Int32) as Int64);
                        if (!negative && acc > 2147483647i64)
                            return Optional<Int32>.None;
                        i = i + 1;
                    }
                    else
                    {
                        return Optional<Int32>.None;
                    }
                }
                return Optional<Int32>.Some(acc as Int32);
            }
            """);

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void GlobalAllocator_FunctionPointers_And_SafeCheckedSlice_OomHandling_WorkCleanly()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            public func ExerciseGlobalAllocatorAndSafeSlices() -> NUInt
            {
                let mut pageAlloc: PageHeapAllocator = new PageHeapAllocator();
                GlobalAllocator.SetInstance::<PageHeapAllocator>(&pageAlloc);

                let mut customAlloc: FreeListAllocator = new FreeListAllocator();
                GlobalAllocator.SetInstance::<FreeListAllocator>(&customAlloc);

                let viaProp: Allocator& = GlobalAllocator.Instance;
                GlobalAllocator.Instance = viaProp;

                let mut emptyStr: String = new String();
                let mut emptyList: List<Int32> = new List<Int32>();
                let mut emptyDict: Dict<Int32, Int32> = new Dict<Int32, Int32>();

                try
                {
                    let checkedSlice: Int32[] mut& = AllocCheckedSlice::<Int32>(4);
                    return checkedSlice->Length + emptyStr.Len + emptyList.Len + emptyDict.Len;
                }
                catch (oom: OutOfMemoryException)
                {
                    return oom.requestedBytes;
                }
            }
            """);

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var legacyNewErr = Compilation.FromSource($$"""
            {{stdCore}}

            public func BadLegacyNew() -> ()
            {
                let x: List<Int32> = List<Int32>.New();
            }
            """);
        Assert.True(legacyNewErr.HasErrors);
    }

    [Fact]
    public void ContainerGenericAllocator_DefaultsCustomStatelessAndStatefulRef_WorkCleanly()
    {
        string stdCore = File.ReadAllText(GetTestFile("Std.Core.mh"));

        var valid = Compilation.FromSource($$"""
            {{stdCore}}

            public struct CustomPageAlloc : Constructor<>, Allocator
            {
                func Constructor.Init(this mut&) -> () { }

                public func Allocate(this&, size: NUInt, alignment: NUInt) -> Struct mut*
                {
                    let ga: GlobalAllocator = new GlobalAllocator();
                    return ga.Allocate(size, alignment);
                }

                public func Deallocate(this&, ptr: Struct*, size: NUInt, alignment: NUInt) -> ()
                {
                    let ga: GlobalAllocator = new GlobalAllocator();
                    ga.Deallocate(ptr, size, alignment);
                }
            }

            public func MakeZero() -> Int32 { return 0; }

            public func ExerciseAllocators() -> NUInt
            {
                // 1. Default GlobalAllocator (with expression-level default padding)
                let bDef: Box<Int32> = Box::<Int32>.Emplace(MakeZero);
                let bArr: Box<Int32[]> = Box::<Int32[]>.Alloc(2);
                let mut lDef: List<Int32> = List::<Int32>.WithCapacity(4);
                lDef.Push(*bDef);
                let mut dDef: Dict<Int32, Int32> = Dict::<Int32, Int32>.WithCapacity(4);
                dDef.Insert(1, 2);

                // 2. Custom stateless allocator (no Constructor arg required)
                let bStateless: Box<Int32, CustomPageAlloc> = new Box<Int32, CustomPageAlloc>(42);
                let mut lStateless: List<Int32, CustomPageAlloc> = List::<Int32, CustomPageAlloc>.WithCapacity(2);
                lStateless.Push(*bStateless);

                // 3. Shared stateful FreeListAllocator& across multiple containers simultaneously
                let arena: FreeListAllocator = new FreeListAllocator();
                let bArena: Box<Int32, FreeListAllocator&> = Box::<Int32, FreeListAllocator&>.NewIn(9, &arena);
                let mut lArena: List<Int32, FreeListAllocator&> = List::<Int32, FreeListAllocator&>.WithCapacityIn(4, &arena);
                lArena.Push(*bArena);
                let mut dArena: Dict<Int32, Int32, FreeListAllocator&> = Dict::<Int32, Int32, FreeListAllocator&>.WithCapacityIn(4, &arena);
                dArena.Insert(10, 20);

                // 4. String backed by List<UInt8>
                let mut text: String = new String("hi");
                text.PushStr("!");

                return bArr->Length + lDef.Len + dDef.Len + lStateless.Len + lArena.Len + dArena.Len + text.Len;
            }
            """);

        Assert.False(
            valid.HasErrors,
            string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));

        var invalidAllocType = Compilation.FromSource($$"""
            {{stdCore}}

            public func BadAllocArg() -> ()
            {
                let badBox: Box<Int32, Int32> = default;
            }
            """);

        Assert.Contains(invalidAllocType.Diagnostics, d => d.Code == "MH0590");
    }
}
