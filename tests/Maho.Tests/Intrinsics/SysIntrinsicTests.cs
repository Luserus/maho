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
                NUInt handle = 0u;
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
                public literal u32(int v);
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
            public unsafeonly func BadWrite(nuint handle, uint8* buf, nuint len, nuint* outWritten) -> FakeErr;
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

                Result<StreamWriter, IoError> wRes = File.OpenWrite("out.txt");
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

                Result<StreamReader, IoError> rRes = File.OpenRead("out.txt");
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
                public func Write(this mut&, UInt8[]& data) -> Result<NUInt, IoError>
                {
                    return Result::<NUInt, IoError>.Ok(data->Length);
                }

                public func Flush(this mut&) -> Result<(), IoError>
                {
                    return Result::<(), IoError>.Ok(());
                }
            }

            public func Test(CustomWriter mut& custom) -> ()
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

            public func Bad(StreamWriter mut& other) -> ()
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

            public func SafeChecks(Int32 mut& x, Str& s) -> ()
            {
                Int32 mut* p = x as Int32 mut*;
                ValType mut* vp = p as ValType mut*;
                UInt8[]& bytes = s as UInt8[]&;
                Box<Int32> b = new Box<Int32>(42i32);
            }
            """);

        Assert.False(
            safeCastsAndBox.HasErrors,
            string.Join("\n", safeCastsAndBox.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var unsafeSliceCastOutsideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            public func BadSlicePtr(Str& s) -> UInt8*
            {
                UInt8[]& bytes = s as UInt8[]&;
                return bytes as UInt8*;
            }
            """);

        Assert.True(unsafeSliceCastOutsideUnsafe.HasErrors);
        Assert.Contains(unsafeSliceCastOutsideUnsafe.Diagnostics, d => d.Code == "MH2040");

        var unsafeSliceCastInsideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            public func GoodSlicePtr(Str& s) -> UInt8*
            {
                UInt8[]& bytes = s as UInt8[]&;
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
                Int32 v = Int32.i32::<7>();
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

            [Link("c")]
            [CallingConvention("C")]
            public extern unsafeonly func c_strlen(UInt8* s) -> NUInt;

            [Link("m")]
            [CallingConvention("C")]
            public extern func c_sin(Float64 x) -> Float64;

            public struct NativeApi
            {
                [Link("LLVM")]
                [CallingConvention("C")]
                public extern unsafeonly func LLVMContextCreate() -> ValType mut*;
            }

            public func UseExterns() -> Float64
            {
                unsafe
                {
                    UInt8[]& bytes = "hello" as UInt8[]&;
                    NUInt n = c_strlen(bytes as UInt8*);
                    ValType mut* ctx = NativeApi.LLVMContextCreate();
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

            [Link("c")]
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

            func ThreadWorker(ValType mut* arg) -> ValType mut*
            {
                return arg;
            }

            public func ExerciseNumericsAndSys() -> Bool
            {
                Int8 a8 = -3i8 + 7i8;
                Int16 a16 = 100i16 * 2i16;
                Int64 a64 = (1000i64 - 25i64) << 1i64;
                UInt8 u8v = 0x2Au8 & 0x0Fu8;
                UInt16 u16v = 10u16 | 4u16;
                UInt32 u32v = 64u32 >> 2u32;
                UInt64 u64v = ~0u64 ^ 15u64;
                Float32 f32v = -1.5f32 + 3.0f32;
                Float64 f64v = (10.0f64 / 2.5f64) - 1.0f64;

                mut UInt32 atomicSlot = 1u32;
                mut UInt32 expected = 1u32;
                mut UInt8[16] buf = [0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8, 0u8];
                mut SysPollFd pollFd = new SysPollFd { handle = 0, requested = 1u32, returned = 0u32 };

                unsafe
                {
                    MemorySet((&buf[0]) as ValType mut*, 0xABu8, 4);
                    Bool swapped = AtomicCompareExchange::<UInt32>(
                        (&atomicSlot) as UInt32 mut*,
                        (&expected) as UInt32 mut*,
                        2u32,
                        MemoryOrder.SeqCst,
                        MemoryOrder.Relaxed);

                    mut NUInt thr = 0;
                    Function<ValType mut*, ValType mut*> entry = ThreadWorker;
                    SysError tErr = SysThreadSpawn(entry, PtrFromAddressMut::<ValType>(0), (&thr) as NUInt mut*);
                    if (tErr == SysError.Ok)
                        SysThreadJoin(thr);

                    mut NUInt sock = 0;
                    SysError sErr = SysSocketCreate(SocketDomain.IPv4, SocketType.Stream, (&sock) as NUInt mut*);
                    mut NUInt ready = 0;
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
                mut FreeListAllocator alloc = new FreeListAllocator();
                ValType mut* block = alloc.Allocate(64, 8);
                ValType mut* grown = alloc.Reallocate(block, 64, 128, 8);
                alloc.Deallocate(grown as ValType*, 128, 8);

                mut List<Int32> nums = new List<Int32>();
                nums.Push(10);
                nums.Push(20);
                Int32& first = nums[0];

                mut String s = new String("Hello, ");
                s.PushStr("Maho");
                s.PushChar(33u32);
                Bool okUtf8 = String.IsValidUtf8(s.AsBytes());

                Int32 parsed = Int32.Parse("  -42 ");
                String numStr = parsed.ToString();

                mut Dict<String, Int32> table = new Dict<String, Int32>();
                table.Insert(numStr, parsed);
                mut String lookup = String.FromStr("-42");
                Bool found = table.ContainsKey(&lookup);

                mut Dict<Int32, Int64> idMap = new Dict<Int32, Int64>();
                idMap.Insert(1, 999i64);
                Int32 key1 = 1;
                Optional<Int64&> valRef = idMap.TryGet(&key1);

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

            public func ScanDigits(Str& text) -> Optional<Int32>
            {
                UInt8[]& bytes = text as UInt8[]&;
                NUInt len = bytes->Length;
                mut NUInt i = 0;
                mut Int64 acc = 0i64;
                mut Bool negative = false;
                while (i < len)
                {
                    UInt8 b = bytes[i];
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
                mut PageHeapAllocator pageAlloc = new PageHeapAllocator();
                GlobalAllocator.SetInstance::<PageHeapAllocator>(&pageAlloc);

                mut FreeListAllocator customAlloc = new FreeListAllocator();
                GlobalAllocator.SetInstance::<FreeListAllocator>(&customAlloc);

                Allocator mut& viaProp = GlobalAllocator.Instance;
                GlobalAllocator.Instance = viaProp;

                mut String emptyStr = new String();
                mut List<Int32> emptyList = new List<Int32>();
                mut Dict<Int32, Int32> emptyDict = new Dict<Int32, Int32>();

                try
                {
                    Int32[] mut& checkedSlice = AllocCheckedSlice::<Int32>(4);
                    return checkedSlice->Length + emptyStr.Len + emptyList.Len + emptyDict.Len;
                }
                catch (OutOfMemoryException oom)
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
                List<Int32> x = List<Int32>.New();
            }
            """);
        Assert.True(legacyNewErr.HasErrors);
    }
}
