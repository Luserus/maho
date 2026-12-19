using System.IO;
using System.Linq;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class FinalFrontendFeaturesTests
{
    private const string AbiPrelude = """
        namespace Std {
            [IntrinsicType("UInt32")]
            public struct UInt32;

            public enum CallingAbi with UInt32 {
                Maho = 0,
                C = 1,
                StdCall = 2,
                FastCall = 3,
                SysV64 = 4,
                Win64 = 5,
                VectorCall = 6
            }
            public intrinsic attribute CallingConvention(abi: CallingAbi);
            public intrinsic attribute Export();
            public attribute Import(library: Str&);
            public attribute Meta(tag: Str&);
        }
        """;

    [Fact]
    public void GlobalUsing_AndGlobalAlias_WorkAcrossFilesRegardlessOfOrder()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-global-{System.Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string a = Path.Combine(dir, "A_Consumer.mh");
            string b = Path.Combine(dir, "B_Provider.mh");
            File.WriteAllText(a, """
                public func Make() -> MyInt {
                    let item = new Thing { value = 7 };
                    return item.value;
                }
                """);
            File.WriteAllText(b, CompilerTestBed.FullPrelude + """
                global using MyNs;
                global alias MyInt = int32;

                namespace MyNs {
                    public struct Thing {
                        public value: int32;
                    }
                }
                """);

            var comp = MahoCompiler.AnalyzeFiles([a, b], dir, new CompilationOptions { RootDirectory = dir });
            Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void GlobalUsing_InsideNamespace_ReportsMH0162()
    {
        var comp = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + """
            namespace Foo {
                global using Std;
            }
            """);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0162");
    }

    [Fact]
    public void DuplicateGlobalAlias_AcrossFiles_ReportsError()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-dup-alias-{System.Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string a = Path.Combine(dir, "A.mh");
            string b = Path.Combine(dir, "B.mh");
            File.WriteAllText(a, CompilerTestBed.FullPrelude + "\nglobal alias Num = int32;\n");
            File.WriteAllText(b, "global alias Num = int64;\n");

            var comp = MahoCompiler.AnalyzeFiles([a, b], dir, new CompilationOptions { RootDirectory = dir });
            Assert.Contains(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("Num"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ModuleAttributes_ValidAndInvalidPlacements()
    {
        var valid = MahoCompiler.CompileSource(
            "[module: Std.Meta(\"v1\")]\n" + CompilerTestBed.FullPrelude + "\n" + AbiPrelude + "\npublic struct S;");
        Assert.DoesNotContain(valid.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var afterDecl = MahoCompiler.CompileSource(
            CompilerTestBed.FullPrelude + "\n" + AbiPrelude + "\npublic struct S;\n[module: Std.Meta(\"late\")]\n");
        Assert.Contains(afterDecl.Diagnostics, d => d.Code == "MH0163");

        var intrinsicTarget = MahoCompiler.CompileSource(
            "[module: Std.IntrinsicType(\"Nope\")]\n" + CompilerTestBed.FullPrelude + "\n" + AbiPrelude);
        Assert.Contains(intrinsicTarget.Diagnostics, d => d.Code == "MH0163");
    }

    [Fact]
    public void CallingConvention_AndExport_ValidateRules()
    {
        var valid = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            namespace Native {
                [Export]
                [CallingConvention(CallingAbi.C)]
                func Add(a: int32, b: int32) -> int32 {
                    return a;
                }

                [Import("c")]
                [CallingConvention(CallingAbi.C)]
                public extern func ExternalFn(x: int32) -> int32;
            }
            """);
        Assert.DoesNotContain(valid.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var bad = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            [Export]
            public func VisibleExport() -> int32 { return 1; }

            [Export]
            [CallingConvention(CallingAbi.C)]
            func DupName() -> int32 { return 1; }

            namespace Other {
                [Export]
                [CallingConvention(CallingAbi.C)]
                func DupName() -> int32 { return 2; }
            }

            public struct S {
                [CallingConvention(CallingAbi.C)]
                public extern func BadInst(this&) -> int32;
            }

            [CallingConvention(CallingAbi.C)]
            public extern func BadGen<T>(x: T) -> int32;

            [CallingConvention("C")]
            public extern func BadArg() -> int32;
            """);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0629" && d.Message.Contains("visibility"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0629" && d.Message.Contains("duplicate exported"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("receiver"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("generic"));
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("CallingAbi"));
    }

    [Fact]
    public void WarningAndInfoDiagnostics_ReportUnreachableUnusedAndRedundantInit()
    {
        var comp = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            public func Check(used: int32, unusedParam: int32, _ignoredParam: int32) -> int32 {
                let unusedLocal: int32 = 10;
                let _ignoredLocal: int32 = 20;
                let mut overwritten: int32 = 1;
                overwritten = used;
                return overwritten;
                let dead: int32 = 99;
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH3004" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH3005" && d.Severity == DiagnosticSeverity.Warning && d.Message.Contains("unusedLocal"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH3005" && d.Message.Contains("_ignoredLocal"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH4001" && d.Severity == DiagnosticSeverity.Hint && d.Message.Contains("unusedParam"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH4001" && d.Message.Contains("_ignoredParam"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH4002" && d.Severity == DiagnosticSeverity.Hint && d.Message.Contains("overwritten"));
    }
}
