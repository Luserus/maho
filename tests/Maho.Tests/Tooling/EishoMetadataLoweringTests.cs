using System;
using System.IO;
using System.Linq;
using EishoCodec;
using EishoCodec.Container;
using Maho.Lowering;
using Maho.Metadata;
using Xunit;

namespace Maho.Tests.Tooling;

public sealed class EishoMetadataLoweringTests
{
    [Fact]
    public void LowererEmitsValidEimAndHydratesMetadataCompilation()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace Demo.Math {
                public struct Vec2 {
                    public x: int32;
                    public y: int32;
                }

                public struct Box<T> {
                    public value: T;
                }

                public enum Status {
                    Ok,
                    Failed
                }

                public const Answer: int32 = 42;

                public func Add(a: int32, b: int32) -> int32 {
                    return a;
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "Demo.mh", options: new CompilationOptions { ModuleName = "DemoMath" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.Dev);

        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.Equal(1, reader.ModuleDefs.Length);
        Assert.Equal("DemoMath", reader.Strings.GetString(reader.ModuleDefs[0].NameStr));

        // Verify namespaces, types, functions, and constants are present
        Assert.True(reader.Namespaces.Length >= 3);
        Assert.Contains(Enumerable.Range(0, reader.TypeDefs.Length), i => reader.Strings.GetString(reader.TypeDefs[i].NameStr) == "Vec2");
        Assert.Contains(Enumerable.Range(0, reader.TypeDefs.Length), i => reader.Strings.GetString(reader.TypeDefs[i].NameStr) == "Box");
        Assert.Contains(Enumerable.Range(0, reader.TypeDefs.Length), i => reader.Strings.GetString(reader.TypeDefs[i].NameStr) == "Status");
        Assert.Contains(Enumerable.Range(0, reader.FuncDefs.Length), i => reader.Strings.GetString(reader.FuncDefs[i].NameStr) == "Add");
        Assert.Contains(Enumerable.Range(0, reader.ConstDefs.Length), i => reader.Strings.GetString(reader.ConstDefs[i].NameStr) == "Answer");

        // Hydrate back through EishoSymbolMetadataProvider + MetadataContextBuilder
        var provider = new EishoSymbolMetadataProvider(lowered.MetadataBytes);
        var header = provider.ReadHeader();
        Assert.Equal("DemoMath", header.ModuleName);

        var hydrated = MetadataContextBuilder.BuildCompilation(provider);
        Assert.NotNull(hydrated.Context);
        Assert.True(hydrated.Context!.IsMetadataOnly);
        Assert.Contains(hydrated.Context.TypeSymbols, t => t.Name.Text == "Vec2");
        Assert.Contains(hydrated.Context.TypeSymbols, t => t.Name.Text == "Box");
        Assert.Contains(hydrated.Context.FunctionSymbols, f => f.Name.Text == "Add");
        Assert.Contains(hydrated.Context.ConstantSymbols, c => c.Name.Text == "Answer" && c.Value.AsInt == 42);
    }

    [Fact]
    public void LowererHandlesModuleAttributesInTypesOnlyModuleAndPortableBundle()
    {
        string source = """
            [module: MetaOnly.Tag("v1")]
            """ + "\n" + CompilerTestBed.FullPrelude + """

            namespace MetaOnly {
                public attribute Tag(label: Str&);
                public struct Marker;
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "MetaOnly.mh", options: new CompilationOptions { ModuleName = "MetaOnly" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.Portable);

        Assert.NotNull(result.BundleBytes);
        var container = new ContainerReader(result.BundleBytes!);
        Assert.Equal(EishoFormat.BundleMagic, container.Header.Magic);
        Assert.True(container.TryGetSection(EishoFormat.SectionMeta, out var metaBytes));

        var reader = new EishoReader(metaBytes.ToArray());
        Assert.Empty(reader.Validate());
        Assert.True(reader.ModuleDefs[0].Flags.HasFlag(ModuleDefFlags.HasCustomAttrs));
        var modAttrs = reader.GetModuleAttributes();
        Assert.Equal(1, modAttrs.Length);

        // Round-trip through MetadataReaderRegistry on disk as .eim and .eib
        string tempDir = Path.Combine(Path.GetTempPath(), $"eisho_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string eimPath = Path.Combine(tempDir, "MetaOnly.eim");
            string eibPath = Path.Combine(tempDir, "MetaOnly.eib");
            File.WriteAllBytes(eimPath, result.MetadataBytes);
            File.WriteAllBytes(eibPath, result.BundleBytes!);

            var p1 = MetadataReaderRegistry.Default.Open(eimPath);
            var p2 = MetadataReaderRegistry.Default.Open(eibPath);
            Assert.Equal("MetaOnly", p1.ReadHeader().ModuleName);
            Assert.Equal("MetaOnly", p2.ReadHeader().ModuleName);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LegacyMhmetaStubRemainsSeparateFromEishoReader()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"eisho_stub_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string legacyPath = Path.Combine(tempDir, "Old.mhmeta");
            File.WriteAllBytes(legacyPath, [1, 2, 3, 4]);
            Assert.Throws<NotSupportedException>(() => MetadataReaderRegistry.Default.Open(legacyPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
