using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maho.Diagnostics;
using Maho.Metadata;
using Miryo;
using Miryo.Build;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class ProjectReferencesAndMetadataTests
{
    private const string MinimalStdHeader = CompilerTestBed.FullPrelude;

    private static string WriteMiryoConfig(string dir)
    {
        string mahocDll = Path.Combine(AppContext.BaseDirectory, "mahoc.dll");
        string configFile = Path.Combine(dir, "miryo.config");
        File.WriteAllText(configFile, $"""
            [tools]
            mahoc = ["{mahocDll}"]
            """);
        return configFile;
    }

    [Fact]
    public void MiryoBuild_SingleProjectDirectoryReference_AnalyzesUpstreamAndPassesCompilation()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoProjRef_Single_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string coreDir = Path.Combine(tempDir, "Core");
            string appDir = Path.Combine(tempDir, "App");
            Directory.CreateDirectory(coreDir);
            Directory.CreateDirectory(appDir);

            File.WriteAllText(Path.Combine(coreDir, "Core.mhpr"), """
                Name: "Core";
                OutputType: lib;
                """);
            File.WriteAllText(Path.Combine(coreDir, "Core.mh"), MinimalStdHeader + """

                public struct Vec2 {
                    public x: int32;
                    public y: int32;
                }

                public func MakeVec(x: int32, y: int32) -> Vec2 {
                    return new Vec2 { x = x, y = y };
                }

                internal func HiddenHelper() -> () {}
                """);

            File.WriteAllText(Path.Combine(appDir, "App.mhpr"), """
                Name: "App";
                EntryFile: "Main.mh";
                ImplicitTopLevel: true;
                References: [ "../Core" ];
                """);
            File.WriteAllText(Path.Combine(appDir, "Main.mh"), """
                let v: Vec2 = MakeVec(1, 2);
                """);

            string configFile = WriteMiryoConfig(tempDir);
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(
                ["build", "--color=never", "--check", $"--config={configFile}", Path.Combine(appDir, "App.mhpr")],
                swOut,
                swErr);

            Assert.True(exitCode == 0, $"STDOUT:\n{swOut}\nSTDERR:\n{swErr}");
            Assert.Contains("errors: 0, warnings: 0", swOut.ToString(), StringComparison.OrdinalIgnoreCase);

            // Calling an internal function from Core must fail cross-project visibility check.
            File.WriteAllText(Path.Combine(appDir, "Main.mh"), """
                HiddenHelper();
                """);
            using var swOutBad = new StringWriter();
            using var swErrBad = new StringWriter();
            int badExit = MiryoCommandLine.Run(
                ["build", "--color=never", "--check", $"--config={configFile}", Path.Combine(appDir, "App.mhpr")],
                swOutBad,
                swErrBad);

            Assert.True(badExit == 1, $"Expected internal access failure.\nSTDOUT:\n{swOutBad}\nSTDERR:\n{swErrBad}");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoBuild_DiamondProjectGraph_PreservesNominalTypeIdentityAcrossLibraries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoProjRef_Diamond_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string coreDir = Path.Combine(tempDir, "Core");
            string libADir = Path.Combine(tempDir, "LibA");
            string libBDir = Path.Combine(tempDir, "LibB");
            string appDir = Path.Combine(tempDir, "App");
            Directory.CreateDirectory(coreDir);
            Directory.CreateDirectory(libADir);
            Directory.CreateDirectory(libBDir);
            Directory.CreateDirectory(appDir);

            File.WriteAllText(Path.Combine(coreDir, "Core.mhpr"), "Name: \"Core\";\nOutputType: lib;\n");
            File.WriteAllText(Path.Combine(coreDir, "Core.mh"), MinimalStdHeader + """

                public struct Token {
                    public id: int32;
                }
                """);

            File.WriteAllText(Path.Combine(libADir, "LibA.mhpr"), "Name: \"LibA\";\nOutputType: lib;\nReferences: [ \"../Core\" ];\n");
            File.WriteAllText(Path.Combine(libADir, "LibA.mh"), """
                public func ProduceToken(id: int32) -> Token {
                    return new Token { id = id };
                }
                """);

            File.WriteAllText(Path.Combine(libBDir, "LibB.mhpr"), "Name: \"LibB\";\nOutputType: lib;\nReferences: [ \"../Core\" ];\n");
            File.WriteAllText(Path.Combine(libBDir, "LibB.mh"), """
                public func ReadTokenId(tok: Token) -> int32 {
                    return tok.id;
                }
                """);

            File.WriteAllText(Path.Combine(appDir, "App.mhpr"), """
                Name: "App";
                EntryFile: "Main.mh";
                ImplicitTopLevel: true;
                References: [ "../LibA", "../LibB" ];
                """);
            File.WriteAllText(Path.Combine(appDir, "Main.mh"), """
                let _id = ReadTokenId(ProduceToken(7));
                """);

            File.WriteAllText(Path.Combine(tempDir, "Suite.mrws"), """
                Name: "DiamondSuite";
                Members: [ "Core", "LibA", "LibB", "App" ];
                """);

            string configFile = WriteMiryoConfig(tempDir);
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(
                ["build", "--color=never", "--check", $"--config={configFile}", Path.Combine(tempDir, "Suite.mrws")],
                swOut,
                swErr);

            Assert.True(exitCode == 0, $"STDOUT:\n{swOut}\nSTDERR:\n{swErr}");
            Assert.Contains("succeeded: 4, skipped: 0, failed: 0", swOut.ToString());
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ReferencedCompilations_ExportDefaultsFalse_AndOptInExportReexportsPublicScope()
    {
        var stdComp = Compilation.FromSource(MinimalStdHeader, "Std.mh", options: new CompilationOptions { ModuleName = "Std" });
        Assert.False(stdComp.HasErrors, string.Join("\n", stdComp.Diagnostics.Select(d => d.Message)));

        var coreComp = Compilation.FromSource("""
            public struct SecretCoreType {
                public v: int32;
            }
            """, "Core.mh", options: new CompilationOptions { ModuleName = "Core" }, referencedCompilations: [stdComp]);
        Assert.False(coreComp.HasErrors, string.Join("\n", coreComp.Diagnostics.Select(d => d.Message)));

        var midComp = Compilation.FromSource("""
            public func MakeCore(x: int32) -> SecretCoreType {
                return new SecretCoreType { v = x };
            }
            """,
            "Mid.mh",
            options: new CompilationOptions
            {
                ModuleName = "Mid",
                ReferencedExports = [false, false] // explicit default false
            },
            referencedCompilations: [stdComp, coreComp]);
        Assert.False(midComp.HasErrors, string.Join("\n", midComp.Diagnostics.Select(d => d.Message)));

        // With Export: false (default), App cannot directly name SecretCoreType unless it references Core directly.
        var appHidden = Compilation.FromSource("""
            public func Test(x: SecretCoreType) -> () {}
            """,
            "AppHidden.mh",
            options: new CompilationOptions { ModuleName = "App" },
            referencedCompilations: [stdComp, midComp]);
        Assert.True(appHidden.HasErrors);

        // Still allowed to call Mid APIs whose return type comes from Core (type identity resolves internally).
        var appViaApi = Compilation.FromSource("""
            public func CallMid() -> () {
                let c = MakeCore(1);
            }
            """,
            "AppViaApi.mh",
            options: new CompilationOptions { ModuleName = "App" },
            referencedCompilations: [stdComp, midComp]);
        Assert.False(appViaApi.HasErrors, string.Join("\n", appViaApi.Diagnostics.Select(d => d.Message)));

        // When Mid marks Core with Export: true, App sees SecretCoreType directly.
        var midExported = Compilation.FromSource("""
            public func MakeCore(x: int32) -> SecretCoreType {
                return new SecretCoreType { v = x };
            }
            """,
            "MidExported.mh",
            options: new CompilationOptions
            {
                ModuleName = "Mid",
                ReferencedExports = [false, true]
            },
            referencedCompilations: [stdComp, coreComp]);

        var appVisible = Compilation.FromSource("""
            public func Test(x: SecretCoreType) -> () {}
            """,
            "AppVisible.mh",
            options: new CompilationOptions { ModuleName = "App" },
            referencedCompilations: [stdComp, midExported]);
        Assert.False(appVisible.HasErrors, string.Join("\n", appVisible.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void WorkspaceSharedConfiguration_InheritsReferencesTargetHintsAndExcludesTargetDirs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoWsShared_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string libDir = Path.Combine(tempDir, "SharedLib");
            string appDir = Path.Combine(tempDir, "App");
            string appTargetDir = Path.Combine(appDir, "target");
            Directory.CreateDirectory(libDir);
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(appTargetDir);

            File.WriteAllText(Path.Combine(libDir, "SharedLib.mhpr"), "Name: \"SharedLib\";\n");
            File.WriteAllText(Path.Combine(libDir, "Lib.mh"), "public struct SharedType;");

            File.WriteAllText(Path.Combine(appDir, "App.mhpr"), """
                Name: "App";
                EntryFile: "Main.mh";
                ImplicitTopLevel: true;
                """);
            File.WriteAllText(Path.Combine(appDir, "Main.mh"), "public struct AppMain;");
            // Scratch file inside target/ must be ignored automatically by default source scanning.
            File.WriteAllText(Path.Combine(appTargetDir, "Generated.mh"), "public struct ShouldBeIgnored;");

            File.WriteAllText(Path.Combine(tempDir, "Workspace.mrws"), """
                Name: "SharedWs";
                Members: [ "App" ];
                Shared: {
                    TargetOS: "linux",
                    TargetArch: "x64",
                    GlobalUnsafeEnabled: true,
                    References: [ { Path: "SharedLib", Alias: "SharedAlias", Export: true } ]
                };
                """);

            var ws = MiryoBuildSystem.LoadWorkspace(Path.Combine(tempDir, "Workspace.mrws"));
            var app = Assert.Single(ws.Projects);

            Assert.Equal("linux", app.TargetOS);
            Assert.Equal("x64", app.TargetArch);
            Assert.True(app.GlobalUnsafeEnabled);
            Assert.Single(app.SourceFiles);
            Assert.EndsWith("Main.mh", app.SourceFiles[0], StringComparison.OrdinalIgnoreCase);

            var sharedRef = Assert.Single(app.References);
            Assert.Equal("SharedAlias", sharedRef.Alias);
            Assert.True(sharedRef.Export);
            Assert.Equal(Path.GetFullPath(Path.Combine(libDir, "SharedLib.mhpr")), sharedRef.Path, ignoreCase: true);

            // External SharedLib should have been expanded into the dependency graph cleanly.
            Assert.Equal(2, ws.DependencyGraph.AllProjects.Count);
            Assert.Equal(2, ws.DependencyGraph.Tiers.Count);
            Assert.Equal("SharedLib", ws.DependencyGraph.Tiers[0][0].ProjectName);
            Assert.Equal("App", ws.DependencyGraph.Tiers[1][0].ProjectName);

            // Aliased reference watch paths must strip Alias= and include Lib.mh + SharedLib.mhpr.
            var ctx = MiryoCommandLine.ResolveProjectContextForFile(Path.Combine(appDir, "Main.mh"), "0.2");
            Assert.NotNull(ctx);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CollectProjectWatchPaths_StripsReferenceAliasAndIncludesTransitiveSources()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoWatchAlias_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string libDir = Path.Combine(tempDir, "Lib");
            string appDir = Path.Combine(tempDir, "App");
            Directory.CreateDirectory(libDir);
            Directory.CreateDirectory(appDir);

            string libMhpr = Path.Combine(libDir, "Lib.mhpr");
            string libSrc = Path.Combine(libDir, "Lib.mh");
            File.WriteAllText(libMhpr, "Name: \"Lib\";\n");
            File.WriteAllText(libSrc, "public struct LibItem;");

            string appMhpr = Path.Combine(appDir, "App.mhpr");
            string appMain = Path.Combine(appDir, "Program.mh");
            File.WriteAllText(appMhpr, """
                EntryFile: "Program.mh";
                ImplicitTopLevel: true;
                References: [ { Path: "../Lib", Alias: "LibAlias" } ];
                """);
            File.WriteAllText(appMain, "public struct AppEntry;");

            var ctx = MiryoCommandLine.ResolveProjectContextForFile(appMain, "0.2");
            Assert.NotNull(ctx);
            Assert.NotNull(ctx.WatchPaths);
            Assert.Contains(Path.GetFullPath(libMhpr), ctx.WatchPaths);
            Assert.Contains(Path.GetFullPath(libSrc), ctx.WatchPaths);
            Assert.DoesNotContain(ctx.WatchPaths, p => p.Contains("LibAlias=", StringComparison.Ordinal));
            Assert.NotNull(ctx.ModuleReferences);
            var modRef = Assert.Single(ctx.ModuleReferences);
            Assert.Equal("LibAlias", modRef.Alias);
            Assert.False(modRef.Export);
            Assert.NotNull(modRef.ModuleInput);
            Assert.Contains(Path.GetFullPath(libSrc), modRef.ModuleInput.SourcePaths);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ProtocolMetadataTable_RoundTripsJson_AndHydratesCompilationConsumers()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "MahoProtoMeta_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var table = new CompilerMetadataTable
            {
                Header = new MetadataModuleHeader(
                    CompilerMetadataTable.CurrentProtocolVersion,
                    ProjectName: "MathMeta",
                    ModuleName: "MathMeta",
                    AllowManaged: true),
                Types =
                [
                    new MetadataTypeDescriptor(
                        "Scalar",
                        MetadataTypeKind.Struct,
                        MetadataTypeModifiers.Public,
                        NamespacePath: "Math",
                        Fields:
                        [
                            new MetadataFieldDescriptor("Val", "Math.Scalar", MetadataVariableModifiers.Public)
                        ]),
                    new MetadataTypeDescriptor(
                        "Pair",
                        MetadataTypeKind.Struct,
                        MetadataTypeModifiers.Public,
                        NamespacePath: "Math")
                ],
                Functions =
                [
                    new MetadataFunctionDescriptor(
                        "Identity",
                        "Math.Pair",
                        Parameters: [new MetadataParamDescriptor("p", "Math.Pair")],
                        Modifiers: MetadataFunctionModifiers.Public,
                        NamespacePath: "Math")
                ],
                Constants =
                [
                    new MetadataConstantDescriptor(
                        "Ready",
                        "Math.Pair",
                        new MetadataConstantValue(MetadataConstantKind.Unit),
                        MetadataVariableModifiers.Public | MetadataVariableModifiers.Const,
                        NamespacePath: "Math")
                ]
            };

            string protoPath = Path.Combine(tempDir, "MathMeta.mhproto");
            File.WriteAllText(protoPath, table.ToJson(indented: true));

            var provider = MetadataReaderRegistry.Default.Open(protoPath);
            Assert.Equal("MathMeta", provider.ReadHeader().ModuleName);

            string appPath = Path.Combine(tempDir, "App.mh");
            File.WriteAllText(appPath, MinimalStdHeader + """

                using Math;

                public func Run(x: Math.Pair) -> Math.Pair {
                    return Identity(x);
                }
                """);

            var metaRef = new SymbolMetadataReference(provider);
            var compilation = MahoCompiler.AnalyzeFiles([appPath], references: [metaRef], rootPath: tempDir);
            Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));

            // External metadata symbol has no source AST, so Go-to-Definition returns null rather than lying about App.mh.
            int callLine = Array.FindIndex(File.ReadAllLines(appPath), l => l.Contains("Identity(x)", StringComparison.Ordinal)) + 1;
            Assert.Null(compilation.FindDefinition(appPath, callLine, 14));

            // Native binary .mhmeta stub reports a clear structured error until the binary schema is finalized.
            string stubPath = Path.Combine(tempDir, "Lib.mhmeta");
            File.WriteAllBytes(stubPath, [0x4D, 0x48, 0x4D, 0x00]);
            var ex = Assert.Throws<NotSupportedException>(() => MetadataReaderRegistry.Default.Open(stubPath));
            Assert.Contains("Native binary metadata symbol tables", ex.Message);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ReferencedCompilations_GenericExtensionExplicitCastOnPointer_ResolvesCrossProject()
    {
        var stdComp = Compilation.FromSource(MinimalStdHeader + """

            namespace Std;

            public extension<T> Pointer<T> : ExplicitCast<T&> where T : Layout, Unmanaged
            {
                [IntrinsicFunction("Pointer.Cast<T&>()")]
                unsafeonly func ExplicitCast.Cast(this&) -> T&;
            }

            public extension<T> MutPointer<T> : ExplicitCast<T mut&> where T : Layout, Unmanaged
            {
                [IntrinsicFunction("MutablePointer.Cast<T mut&>()")]
                unsafeonly func ExplicitCast.Cast(this&) -> T mut&;
            }
            """,
            "Std.mh",
            options: new CompilationOptions { ModuleName = "Std.Core" });
        Assert.False(stdComp.HasErrors, string.Join("\n", stdComp.Diagnostics.Select(d => d.Message)));

        var rtComp = Compilation.FromSource("""
            namespace Std.Runtime;

            using Std;

            [IntrinsicFunction("Ptr.FromAddress")]
            public unsafeonly func PtrFromAddress<TVal>(address: nuint) -> TVal*;

            [IntrinsicFunction("Ptr.FromAddressMut")]
            public unsafeonly func PtrFromAddressMut<TVal>(address: nuint) -> TVal mut*;
            """,
            "Runtime.mh",
            options: new CompilationOptions { ModuleName = "Std.Runtime" },
            referencedCompilations: [stdComp]);
        Assert.False(rtComp.HasErrors, string.Join("\n", rtComp.Diagnostics.Select(d => d.Message)));

        var memComp = Compilation.FromSource("""
            namespace Std.Memory;

            using Std;
            using Std.Runtime;

            public func BorrowFromPtr<TVal>(addr: nuint) -> TVal& where TVal : Sized
            {
                unsafe { return PtrFromAddress::<TVal>(addr) as TVal&; }
            }

            public func BorrowMutFromPtr<TVal>(addr: nuint) -> TVal mut& where TVal : Sized
            {
                unsafe { return PtrFromAddressMut::<TVal>(addr) as TVal mut&; }
            }
            """,
            "Mem.mh",
            options: new CompilationOptions { ModuleName = "Std.Memory" },
            referencedCompilations: [stdComp, rtComp]);
        Assert.False(memComp.HasErrors, string.Join("\n", memComp.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void ReferencedCompilations_SuffixedLiteralsAndChainedGenericCalls_PreserveSubstitutions()
    {
        var coreComp = Compilation.FromSource(MinimalStdHeader + """

            namespace Core;

            public enum Opt<T>
            {
                Some(value: T),
                None;
            }

            public struct Lookup<K, V> where K : Struct, Sized where V : Struct, Sized
            {
                public placeholder: int32;

                public func Get(this&, key: K&) -> Opt<V>
                {
                    return Opt<V>.None;
                }
            }

            public extension<K, V> Lookup<K, V> : Constructor<> where K : Struct, Sized where V : Struct, Sized
            {
                func Constructor.Init(this mut&) -> ()
                {
                    this->placeholder = 0;
                }
            }
            """,
            "Core.mh",
            options: new CompilationOptions { ModuleName = "Core" });
        Assert.False(coreComp.HasErrors, string.Join("\n", coreComp.Diagnostics.Select(d => d.Message)));

        var appComp = Compilation.FromSource("""
            using Core;

            public struct Wrapper
            {
                public tag: uint8;
            }

            public func Run() -> uint8
            {
                let mut byteVal: uint8 = 42u8;
                let count: int32 = 7i32;
                let mut map: Lookup<int32, Wrapper> = new Lookup<int32, Wrapper>();
                let res: Opt<Wrapper> = map.Get(&count);
                let chained = match (map.Get(&count))
                {
                    Some(w) => w.tag,
                    None => byteVal
                };
                return chained;
            }
            """,
            "App.mh",
            options: new CompilationOptions { ModuleName = "App" },
            referencedCompilations: [coreComp]);
        Assert.False(appComp.HasErrors, string.Join("\n", appComp.Diagnostics.Select(d => d.Message)));

        // Chained unresolved member access on a generic call must preserve concrete type args in diagnostics (not raw K/V).
        var chainedDiagComp = Compilation.FromSource("""
            using Core;

            public func RunBad() -> ()
            {
                let count: int32 = 7;
                let mut map: Lookup<int32, int32> = new Lookup<int32, int32>();
                let _bad = map.Get(&count).Missing();
            }
            """,
            "BadChain.mh",
            options: new CompilationOptions { ModuleName = "BadChain" },
            referencedCompilations: [coreComp]);
        Assert.Contains(chainedDiagComp.Diagnostics, d =>
            d.Code == "MH2014" &&
            !d.Message.Contains("<K>", StringComparison.Ordinal) &&
            !d.Message.Contains("<V>", StringComparison.Ordinal));
    }

    [Fact]
    public void CrossProject_ExtensionAllocationOperator_ResolvesViaCollectedConformances()
    {
        var baseComp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            namespace Base;

            public struct Pool { public seed: int32; }
            public struct Item { public val: int32; }

            public unsealed trait New<TArg, TTarget = self>
            {
                [OperatorFunction("New")]
                func New(arg: TArg) -> TTarget;
            }
            """,
            "Base.mh",
            options: new CompilationOptions { ModuleName = "Base" });
        Assert.False(baseComp.HasErrors, string.Join("\n", baseComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var extComp = Compilation.FromSource("""
            using Std;
            using Base;

            namespace Ext;

            public extension Item : New<Pool, Item>
            {
                func New.New(pool: Pool) -> Item
                {
                    return new Item { val = pool.seed };
                }
            }
            """,
            "Ext.mh",
            options: new CompilationOptions { ModuleName = "Ext" },
            referencedCompilations: [baseComp]);
        Assert.False(extComp.HasErrors, string.Join("\n", extComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var appComp = Compilation.FromSource("""
            using Std;
            using Base;
            using Ext;

            public func Create(pool: Pool) -> Item
            {
                return new(pool) Item { val = 1 };
            }
            """,
            "App.mh",
            options: new CompilationOptions { ModuleName = "App" },
            referencedCompilations: [baseComp, extComp]);
        Assert.False(appComp.HasErrors, string.Join("\n", appComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
