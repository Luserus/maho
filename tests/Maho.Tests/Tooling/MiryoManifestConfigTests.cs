using System;
using System.IO;
using Miryo.Build;
using Xunit;

namespace Maho.Tests.Tooling;

public sealed class MiryoManifestConfigTests
{
    [Fact]
    public void ParseMrpr_ReadsEmitEmbedSplitDebugMetadataAcceleratorsAndExtensions()
    {
        string text = """
            Name: "TestApp"
            OutputType: bin
            EntryFile: "src/Program.mh"
            ImplicitTopLevel: true

            Emit: native
            Embed: [ "meta", "il" ]
            Split: [ "debug" ]
            Debug: lines

            Metadata: {
                Preset: aot-jit
                Deterministic: true
                Visibility: exported
                Monomorphs: all
                OpenGenerics: exported
                Accelerators: {
                    NamespaceIndex: false
                    LinearizedBases: true
                    TypeLayouts: true
                    FieldLayouts: false
                    VTables: true
                    OwnershipSummaries: true
                }
                Intrinsics: true
                Attributes: runtime
                ParamNames: false
                MangledNames: none
                ConstValues: exported
                Compression: zstd
            }

            Extensions: {
                Macros: split
                "vendor.custom": embed
            }
            """;

        var cfg = MahoProjectFileParser.Parse(text);
        Assert.Equal(MiryoEmitMode.Native, cfg.Emit);
        Assert.NotNull(cfg.Embed);
        Assert.Equal(["meta", "il"], cfg.Embed!);
        Assert.NotNull(cfg.Split);
        Assert.Equal(["debug"], cfg.Split!);
        Assert.Equal(MiryoDebugLevel.Lines, cfg.Debug);
        Assert.NotNull(cfg.Metadata);
        Assert.Equal(MiryoMetadataPreset.AotJit, cfg.Metadata!.Preset);
        Assert.Equal(MiryoCompression.Zstd, cfg.Metadata.Compression);
        Assert.False(cfg.Metadata.ParamNames);
        Assert.Equal(MiryoFilterScope.None, cfg.Metadata.MangledNames);
        Assert.False(cfg.Metadata.Accelerators!.NamespaceIndex);
        Assert.True(cfg.Metadata.Accelerators.TypeLayouts);
        Assert.Equal(MiryoExtensionMode.Split, cfg.Extensions!["Macros"]);
        Assert.Equal(MiryoExtensionMode.Embed, cfg.Extensions["vendor.custom"]);

        var resolved = cfg.ToEmitConfiguration().Resolve();
        Assert.True(resolved.EmbedMeta);
        Assert.True(resolved.EmbedIl);
        Assert.True(resolved.SplitDebug);
        Assert.False(resolved.IncludeNamespaceIndex);
        Assert.True(resolved.IncludeTypeLayouts);
        Assert.True(resolved.IncludeVTables);
        Assert.False(resolved.IncludeFieldLayouts);
    }

    [Fact]
    public void WorkspaceAndProject_Precedence_SharedThenMrprThenProfile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"miryo_mrpr_{Guid.NewGuid():N}");
        string appDir = Path.Combine(tempDir, "App");
        Directory.CreateDirectory(appDir);
        try
        {
            File.WriteAllText(Path.Combine(appDir, "Program.mh"), "public func Main() -> void { }\n");
            File.WriteAllText(Path.Combine(appDir, "App.mrpr"), """
                Name: "App"
                EntryFile: "Program.mh"
                Emit: split
                Metadata: {
                    ParamNames: false
                    Accelerators: {
                        NamespaceIndex: false
                    }
                }
                """);

            string wsPath = Path.Combine(tempDir, "Test.mrws");
            File.WriteAllText(wsPath, """
                Name: "Test"
                Root: true
                Members: [ "App" ]
                Shared: {
                    Emit: native
                    Debug: none
                    Metadata: {
                        Deterministic: true
                        Visibility: exported
                        ParamNames: true
                        Accelerators: all
                    }
                    Extensions: {
                        Macros: split
                    }
                }
                Profiles: {
                    ReleaseJit: {
                        Emit: native
                        Embed: [ "il" ]
                        Debug: lines
                        Metadata: {
                            Compression: zstd
                        }
                    }
                }
                """);

            // Without profile: Shared -> App.mrpr
            var wsDefault = MiryoBuildSystem.LoadWorkspace(wsPath);
            var appDefault = Assert.Single(wsDefault.Projects);
            Assert.Equal(MiryoEmitMode.Split, appDefault.EmitOptions.Emit);
            Assert.False(appDefault.EmitOptions.IncludeParamNames);
            Assert.False(appDefault.EmitOptions.IncludeNamespaceIndex);
            Assert.True(appDefault.EmitOptions.IncludeTypeLayouts);
            Assert.Equal(MiryoExtensionMode.Split, appDefault.EmitOptions.Extensions["Macros"]);

            // With ReleaseJit profile: Shared -> App.mrpr -> Profile
            var wsProfile = MiryoBuildSystem.LoadWorkspace(wsPath, profileName: "ReleaseJit");
            var appProfile = Assert.Single(wsProfile.Projects);
            Assert.Equal(MiryoEmitMode.Native, appProfile.EmitOptions.Emit);
            Assert.True(appProfile.EmitOptions.EmbedIl);
            Assert.True(appProfile.EmitOptions.EmbedMeta); // EmbedIl implies EmbedMeta
            Assert.Equal(MiryoDebugLevel.Lines, appProfile.EmitOptions.Debug);
            Assert.Equal(MiryoCompression.Zstd, appProfile.EmitOptions.Compression);
            Assert.False(appProfile.EmitOptions.IncludeParamNames); // preserved from App.mrpr
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FindProjectFile_SupportsMrprOnly_RejectsLegacyMhpr()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"miryo_mrpr_{Guid.NewGuid():N}");
        string mrprDir = Path.Combine(tempDir, "NewProj");
        string mhprDir = Path.Combine(tempDir, "OldProj");
        Directory.CreateDirectory(mrprDir);
        Directory.CreateDirectory(mhprDir);
        try
        {
            string mrpr = Path.Combine(mrprDir, "New.mrpr");
            string mhpr = Path.Combine(mhprDir, "Old.mhpr");
            File.WriteAllText(mrpr, "Name: \"New\"\n");
            File.WriteAllText(mhpr, "Name: \"Old\"\n");

            Assert.Equal(mrpr, MiryoBuildSystem.FindProjectFile(mrprDir));
            Assert.Null(MiryoBuildSystem.FindProjectFile(mhprDir));
            Assert.True(MiryoBuildSystem.IsProjectFileExtension(".mrpr"));
            Assert.False(MiryoBuildSystem.IsProjectFileExtension(".mhpr"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

