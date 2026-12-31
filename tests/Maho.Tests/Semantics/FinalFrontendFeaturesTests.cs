using System.IO;
using System.Linq;
using EishoCodec;
using Maho.Lowering;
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
            public intrinsic attribute Export(symbol: Str&);
            public intrinsic attribute Import(library: Str&, symbol: Str&);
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
        Assert.Contains(afterDecl.Diagnostics, d => d.Code == "MH0167");

        var intrinsicTarget = MahoCompiler.CompileSource(
            "[module: Std.IntrinsicType(\"Nope\")]\n" + CompilerTestBed.FullPrelude + "\n" + AbiPrelude);
        Assert.Contains(intrinsicTarget.Diagnostics, d => d.Code == "MH0167");
    }

    [Fact]
    public void FieldTargetAttributes_AttachToBackingField_AndRejectInvalidPlacements()
    {
        var valid = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            public attribute Tag(label: Str&);
            public attribute PropTag(label: Str&);

            public struct Box
            {
                [PropTag("p")]
                [field: Tag("auto")]
                public AutoProp: int32 { get; set; }

                [field: Tag("ctx")]
                public CtxProp: int32
                {
                    get { return field; }
                    set { field = value; }
                }
            }
            """);
        Assert.DoesNotContain(valid.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var autoProp = valid.Context.PropertySymbols.Single(p => p.Name.Text == "AutoProp");
        Assert.Single(autoProp.Attributes);
        Assert.NotNull(autoProp.BackingField);
        var autoBacking = valid.Context.GetFieldSymbol(autoProp.BackingField!.Value)!;
        Assert.Single(autoBacking.Attributes);

        var ctxProp = valid.Context.PropertySymbols.Single(p => p.Name.Text == "CtxProp");
        Assert.Empty(ctxProp.Attributes);
        Assert.NotNull(ctxProp.BackingField);
        var ctxBacking = valid.Context.GetFieldSymbol(ctxProp.BackingField!.Value)!;
        Assert.Single(ctxBacking.Attributes);

        var lowered = Lowerer.Lower(valid, EishoEmitOptions.AotJit);
        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.Empty(reader.Validate());

        var eishoAutoProp = reader.PropertyDefs.ToArray().Single(p => reader.Strings.GetString(p.NameStr) == "AutoProp");
        Assert.False(eishoAutoProp.BackingField.IsNull);
        var autoBackingRow = reader.FieldDefs[(int)eishoAutoProp.BackingField.Row];
        Assert.True(autoBackingRow.Flags.HasFlag(VarFlags.HasCustomAttrs));
        Assert.Contains(reader.CustomAttributes.ToArray(), ca => ca.Target == eishoAutoProp.BackingField);

        var eishoCtxProp = reader.PropertyDefs.ToArray().Single(p => reader.Strings.GetString(p.NameStr) == "CtxProp");
        Assert.False(eishoCtxProp.BackingField.IsNull);
        var ctxBackingRow = reader.FieldDefs[(int)eishoCtxProp.BackingField.Row];
        Assert.True(ctxBackingRow.Flags.HasFlag(VarFlags.HasCustomAttrs));
        Assert.Contains(reader.CustomAttributes.ToArray(), ca => ca.Target == eishoCtxProp.BackingField);

        // Computed property with no backing field -> MH0168
        var computed = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;
            public attribute Tag(label: Str&);
            public struct S
            {
                [field: Tag("nope")]
                public Computed: int32 { get { return 1; } }
            }
            """);
        Assert.Contains(computed.Diagnostics, d => d.Code == "MH0168");

        // Non-property declarations & accessors -> MH0168
        var badTargets = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;
            public attribute Tag(label: Str&);

            [field: Tag("type")]
            public struct S
            {
                [field: Tag("plainField")]
                public x: int32;

                [field: Tag("method")]
                public func M(this&) -> int32 { return 0; }

                public P: int32
                {
                    [field: Tag("accessor")]
                    get;
                }
            }

            [field: Tag("global")]
            public static g: int32 = 0;

            [field: Tag("fn")]
            public func Top() -> () {}
            """);
        Assert.True(badTargets.Diagnostics.Count(d => d.Code == "MH0168") >= 5,
            string.Join("\n", badTargets.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CallingConvention_AndExport_ValidateRules()
    {
        var valid = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            namespace Native {
                [Export("Add")]
                [CallingConvention(CallingAbi.C)]
                func Add(a: int32, b: int32) -> int32 {
                    return a;
                }

                [Import("c", "ExternalFn")]
                [CallingConvention(CallingAbi.C)]
                public extern func ExternalFn(x: int32) -> int32;
            }
            """);
        Assert.DoesNotContain(valid.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var bad = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            [Export("VisibleExport")]
            public func VisibleExport() -> int32 { return 1; }

            [Export("DupName")]
            [CallingConvention(CallingAbi.C)]
            func DupName() -> int32 { return 1; }

            namespace Other {
                [Export("DupName")]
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

    [Fact]
    public void CallingConvention_ForeignAbi_RejectsManagedTypes_WhileMahoAbiAllows()
    {
        var comp = Compilation.FromSource(CompilerTestBed.FullPrelude + "\n" + AbiPrelude + """
            using Std;

            public class Obj { public id: int32; }
            public managed struct ManagedBox { public v: int32; }

            [Import("c", "BadCParam")]
            [CallingConvention(CallingAbi.C)]
            public extern func BadCParam(o: Obj) -> int32;

            [Import("c", "BadCReturn")]
            [CallingConvention(CallingAbi.C)]
            public extern func BadCReturn() -> ManagedBox;

            [Export("BadVecParam")]
            [CallingConvention(CallingAbi.VectorCall)]
            func BadVecParam(b: ManagedBox) -> int32 {
                return 0;
            }

            [Import("c", "OkPointer")]
            [CallingConvention(CallingAbi.C)]
            public extern func OkPointer(p: int32*) -> int32;

            [Import("maho", "OkMahoExtern")]
            [CallingConvention(CallingAbi.Maho)]
            public extern func OkMahoExtern(o: Obj) -> ManagedBox;

            [Export("OkMahoExport")]
            [CallingConvention(CallingAbi.Maho)]
            func OkMahoExport(o: Obj) -> Obj {
                return o;
            }
            """, options: CompilationOptions.Default with { AllowManaged = true });

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("BadCParam") && d.Message.Contains("Obj"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("BadCReturn") && d.Message.Contains("ManagedBox"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("BadVecParam") && d.Message.Contains("VectorCall"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("OkPointer"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("OkMahoExtern"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0628" && d.Message.Contains("OkMahoExport"));
    }

    [Fact]
    public void ParallelPasses_ProduceDeterministicDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(CompilerTestBed.FullPrelude);
        sb.AppendLine("using Std;");
        for (int i = 0; i < 32; i++)
        {
            sb.AppendLine($$"""
                public func Fn{{i}}(used: int32, unused{{i}}: int32) -> int32 {
                    let deadLocal{{i}}: int32 = {{i}};
                    return used;
                    let unreachable{{i}}: int32 = 1;
                }
                """);
        }
        string source = sb.ToString();

        string[]? baseline = null;
        for (int run = 0; run < 5; run++)
        {
            var comp = Compilation.FromSource(source);
            string[] snapshot = comp.Diagnostics
                .Select(d => $"{d.Code}|{d.Severity}|{d.Span.Start}|{d.Span.End}|{d.Message}")
                .ToArray();

            if (baseline is null)
            {
                baseline = snapshot;
                Assert.Contains(baseline, s => s.StartsWith("MH3004|"));
                Assert.Contains(baseline, s => s.StartsWith("MH3005|"));
                Assert.Contains(baseline, s => s.StartsWith("MH4001|"));
            }
            else
            {
                Assert.Equal(baseline, snapshot);
            }
        }
    }

    [Fact]
    public void OptionalModuleAndFileNames_NoSyntheticNames_AndGlobalHoverFormatting()
    {
        // 1. Default CompileSource has no fabricated filePath or moduleName
        var selfContained = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + """
            namespace Demo {
                public struct Point { public x: int32; }
                public func Origin() -> Point => new Point { x = 0 };
            }
            """);
        Assert.DoesNotContain(selfContained.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Null(selfContained.ModuleName);
        Assert.Null(selfContained.SyntaxTrees[0].FilePath);
        Assert.Null(selfContained.SourcePath);

        // Diagnostics on nameless source carry null SourcePath
        var withErr = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\npublic func Bad() -> NoSuchType;\n");
        Assert.Contains(withErr.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.SourcePath is null);

        // SemanticModel works cleanly without a file path
        var selfModel = selfContained.GetSemanticModel(selfContained.SyntaxTrees[0]);
        Assert.NotNull(selfModel);
        var hoverOrigin = selfModel.GetHover(selfContained.SyntaxTrees[0].SourceText.Lines.Length - 2, 20);
        Assert.NotNull(hoverOrigin);
        Assert.DoesNotContain("::", hoverOrigin.DisplayString);

        // 2. Unnamed referenced module omits Module:: in hover (renders Namespace.Symbol directly)
        var unnamedDep = Compilation.FromSource(
            CompilerTestBed.FullPrelude + """
            namespace Shared {
                public struct Token { public id: int32; }
            }
            """);
        Assert.Null(unnamedDep.ModuleName);
        var consumer = Compilation.FromSource(
            """
            using Shared;
            public func Take(t: Token) -> Token => t;
            """,
            referencedCompilations: [unnamedDep]);
        Assert.DoesNotContain(consumer.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        var consumerModel = consumer.GetSemanticModel(consumer.SyntaxTrees[0]);
        Assert.NotNull(consumerModel);
        var paramHover = consumerModel!.GetHover(2, 21);
        Assert.NotNull(paramHover);
        Assert.Contains("Shared.Token", paramHover.DisplayString);
        Assert.DoesNotContain("::", paramHover.DisplayString);

        // 3. AnalysisSession snippet uses null FilePath
        var session = new AnalysisSession();
        var snippet = session.AnalyzeSnippet("let x = 1 + 2;");
        Assert.NotNull(snippet.SyntaxTree);
        Assert.Null(snippet.SyntaxTree!.FilePath);

        // 4. Lowering/loading unnamed module keeps ModuleDef.NameStr == 0 and round-trips ModuleName == null
        var lowered = Lowerer.Lower(selfContained, EishoEmitOptions.AotJit);
        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.Equal(0u, reader.ModuleDefs[0].NameStr);

        var reloaded = Maho.Lowering.Metadata.MetadataLoader.BuildCompilation(reader);
        Assert.Null(reloaded.ModuleName);
    }
}
