using System;
using System.IO;
using System.Linq;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class SysIntrinsicTests
{
    private static string FindRepoFile(params string[] relativeParts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine([dir.FullName, .. relativeParts]);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate repo file.", Path.Combine(relativeParts));
    }

    [Fact]
    public void StdCore_WithSyscallIntrinsics_ResolvesCleanly()
    {
        string stdCorePath = FindRepoFile("Samples", "Std.Core.mh");
        var compilation = MahoCompiler.AnalyzeFiles([stdCorePath], Path.GetDirectoryName(stdCorePath));

        Assert.False(
            compilation.HasErrors,
            string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.Exit");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.Write");
        Assert.Contains(compilation.Context.FunctionSymbols, f => f.IntrinsicSignature == "Sys.VirtualAlloc");
    }

    [Fact]
    public void SysIntrinsic_CallRequiresUnsafeContext()
    {
        string stdCore = File.ReadAllText(FindRepoFile("Samples", "Std.Core.mh"));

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
        string stdCore = File.ReadAllText(FindRepoFile("Samples", "Std.Core.mh"));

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
        string stdCore = File.ReadAllText(FindRepoFile("Samples", "Std.Core.mh"));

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
        string stdCore = File.ReadAllText(FindRepoFile("Samples", "Std.Core.mh"));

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
        string stdCorePath = FindRepoFile("Samples", "Std.Core.mh");
        string testMhPath = FindRepoFile("Samples", "Test.mh");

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
}
