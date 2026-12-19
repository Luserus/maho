using Maho.Syntax;
using Miryo.Build;

namespace Maho.Tests;

public sealed class MahoCompilerTests
{
    private static Compilation AnalyzeProject(string projectPath)
    {
        var project = MiryoBuildSystem.LoadProject(projectPath);
        var options = new CompilationOptions
        {
            EntryFile = project.EntryFile,
            ImplicitTopLevel = project.ImplicitTopLevel,
            RootDirectory = project.ProjectDirectory,
            ReferencedProjects = [.. project.ProjectsReferenced],
            GlobalAliases = new Dictionary<string, string>((Dictionary<string, string>)project.GlobalAliases),
            ProjectFilePath = project.ProjectFilePath
        };
        return MahoCompiler.AnalyzeFiles(project.SourceFiles, project.ProjectDirectory, options);
    }

    [Fact]
    public void CompileSource_ReturnsStructuredPayloads()
    {
        Compilation result = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + """
            namespace Basic;

            public struct Result;

            public func Main() -> int32
            {
                return 0;
            }
            """, "basic.mh");

        Assert.False(result.HasErrors);
        Assert.Equal("basic.mh", result.SourcePath);
    }

    [Fact]
    public void CompileSource_InvalidInput_ReturnsStructuredDiagnostics()
    {
        Compilation result = MahoCompiler.CompileSource("""
            public func Main() -> int
            {
                §;
                let text: string = "unterminated
                return 0;
            }
            """, "invalid.mh");

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "MH0100");
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "MH0101");

    }

    [Fact]
    public void AnalyzeFiles_ReturnsPerFileBatchResults()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-batch-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string validPath = Path.Combine(tempDirectory, "Valid.mh");
            string invalidPath = Path.Combine(tempDirectory, "Invalid.mh");

            File.WriteAllText(validPath, CompilerTestBed.FullPrelude + """
                public struct Result;

                public func Main() -> int32
                {
                    return 0;
                }
                """);
            File.WriteAllText(invalidPath, """
                public func Broken() -> dyn
                {
                    $;
                }
                """);

            Compilation result = MahoCompiler.AnalyzeFiles(
                [validPath, invalidPath],
                "batch-tests");

            Assert.Equal("batch-tests", result.ProjectName);
            Assert.Equal(2, result.Files.Count);
            Assert.Contains(result.Files, file => file.FilePath == Path.GetFullPath(validPath) && !file.HasErrors);
            Assert.Contains(result.Files, file => file.FilePath == Path.GetFullPath(invalidPath) && file.HasErrors);
            Assert.True(result.HasErrors);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_AllowsOptedInTopLevelStatementsWhenEntryFileIsExplicit()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, """
                EntryFile : "Program.mh";
                GlobalUnsafeEnabled : false;
                ProjectsReferenced : [];
                GlobalAliases : {
                    "int32" : "Std.Int32",
                    "float32" : "Std.Float32"
                };
                """);
            File.WriteAllText(programPath, CompilerTestBed.FullPrelude + """
                #pragma toplevel enable
                func call() {}
                call();
                """);

            Compilation result = AnalyzeProject(projectPath);

            SyntaxTree program = Assert.Single(result.Files);
            Assert.False(program.HasErrors);
            Assert.Equal(Path.GetFullPath(programPath), result.EntryFile);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void ProjectFileParser_AllowsSemicolonFreeProperties_AndRejectsMissingColon()
    {
        var parsed = MahoProjectFileParser.Parse("""
            EntryFile : "Program.mh"
            GlobalUnsafeEnabled : false
            """);

        Assert.Equal("Program.mh", parsed.EntryFile);
        Assert.Equal(false, parsed.GlobalUnsafeEnabled);

        MahoProjectParseException exception = Assert.Throws<MahoProjectParseException>(() =>
            MahoProjectFileParser.Parse("""
                EntryFile "Program.mh"
                """));

        Assert.Contains("Expected ':'", exception.Message);
    }

    [Fact]
    public void AnalyzeProjectFile_ReportsAmbiguousImplicitTopLevelEntryPoint()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string firstPath = Path.Combine(tempDirectory, "First.mh");
            string secondPath = Path.Combine(tempDirectory, "Second.mh");

            File.WriteAllText(projectPath, string.Empty);
            File.WriteAllText(firstPath, "#pragma toplevel enable\nfirst();");
            File.WriteAllText(secondPath, "#pragma toplevel enable\nsecond();");

            Compilation result = AnalyzeProject(projectPath);

            Assert.True(result.HasErrors);
            Assert.All(result.Files, file => Assert.Contains(file.Diagnostics, diagnostic => diagnostic.Code == "MH0161"));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_RejectsMultipleTopLevelFilesEvenWhenEntryFileIsExplicit()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string firstPath = Path.Combine(tempDirectory, "First.mh");
            string secondPath = Path.Combine(tempDirectory, "Second.mh");

            File.WriteAllText(projectPath, "EntryFile : \"First.mh\";");
            File.WriteAllText(firstPath, "#pragma toplevel enable\nfirst();");
            File.WriteAllText(secondPath, "#pragma toplevel enable\nsecond();");

            Compilation result = AnalyzeProject(projectPath);

            Assert.True(result.HasErrors);
            Assert.Equal(Path.GetFullPath(firstPath), result.EntryFile);
            Assert.All(result.Files, file => Assert.Contains(file.Diagnostics, diagnostic => diagnostic.Code == "MH0161"));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_SelectsItsOnlyTopLevelEntryCandidate()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, string.Empty);
            File.WriteAllText(programPath, "#pragma toplevel enable\n" + CompilerTestBed.FullPrelude + "\nfunc run() {}\nrun();");

            Compilation result = AnalyzeProject(projectPath);

            Assert.False(result.HasErrors);
            Assert.Equal(Path.GetFullPath(programPath), result.EntryFile);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_ImplicitTopLevel_AllowsTopLevelWithoutPragmaWhenEntryFileIsExplicit()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-implicit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, """
                EntryFile : "Program.mh";
                ImplicitTopLevel : true;
                """);
            File.WriteAllText(programPath, CompilerTestBed.FullPrelude + "\nfunc call() {}\ncall();");

            Compilation result = AnalyzeProject(projectPath);

            SyntaxTree program = Assert.Single(result.Files);
            Assert.False(program.HasErrors);
            Assert.Equal(Path.GetFullPath(programPath), result.EntryFile);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_ImplicitTopLevel_RequiresEntryFileOrPragmaDirective()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-implicit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string firstPath = Path.Combine(tempDirectory, "Types.mh");
            string secondPath = Path.Combine(tempDirectory, "Entry.mh");

            File.WriteAllText(projectPath, "ImplicitTopLevel : true;");
            File.WriteAllText(firstPath, "public struct Point { public struct int; public X: int; }");
            File.WriteAllText(secondPath, "run();");

            Compilation result = AnalyzeProject(projectPath);

            Assert.True(result.HasErrors);
            Assert.Contains(result.Diagnostics, d => d.Code == "MH0160");
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_ImplicitTopLevel_RejectsMultipleFilesUsingTopLevelWhenNoEntryFile()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-implicit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string firstPath = Path.Combine(tempDirectory, "First.mh");
            string secondPath = Path.Combine(tempDirectory, "Second.mh");

            File.WriteAllText(projectPath, "ImplicitTopLevel : true;");
            File.WriteAllText(firstPath, "first();");
            File.WriteAllText(secondPath, "second();");

            Compilation result = AnalyzeProject(projectPath);

            Assert.True(result.HasErrors);
            Assert.All(result.Files, file => Assert.Contains(file.Diagnostics, diagnostic => diagnostic.Code == "MH0160"));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_ImplicitTopLevel_PragmaDisableOverridesImplicitTopLevel()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-implicit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, """
                EntryFile : "Program.mh";
                ImplicitTopLevel : true;
                """);
            File.WriteAllText(programPath, """
                #pragma toplevel disable
                call();
                """);

            Compilation result = AnalyzeProject(projectPath);

            SyntaxTree program = Assert.Single(result.Files);
            Assert.True(program.HasErrors);
            Assert.Contains(program.Diagnostics, diagnostic => diagnostic.Code == "MH0160");
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_GlobalAliases_ResolvesAliasesAcrossFiles()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-aliases-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string typesPath = Path.Combine(tempDirectory, "Types.mh");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, """
                GlobalAliases : {
                    "int32" : "Std.Int32",
                    "str" : "Std.Text.String"
                };
                """);

            File.WriteAllText(typesPath, """
                namespace Std {
                    public struct Int32;
                    namespace Text {
                        public struct String;
                    }
                }
                """);

            File.WriteAllText(programPath, """
                namespace App;

                public struct Consumer {
                    internal number: int32;
                    internal message: str;
                }
                """);

            Compilation result = AnalyzeProject(projectPath);

            Assert.False(result.HasErrors);
            Assert.Equal(2, result.Files.Count);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void AnalyzeProjectFile_GlobalAliases_UnresolvedAliasUsage_ReportsDiagnostic()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-project-unresolved-alias-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string projectPath = Path.Combine(tempDirectory, "Sample.mhpr");
            string programPath = Path.Combine(tempDirectory, "Program.mh");

            File.WriteAllText(projectPath, """
                GlobalAliases : {
                    "int32" : "Std.Int32"
                };
                """);

            File.WriteAllText(programPath, """
                public struct Consumer {
                    internal number: int32;
                }
                """);

            Compilation result = AnalyzeProject(projectPath);

            Assert.True(result.HasErrors);
            SyntaxTree program = Assert.Single(result.Files);
            Assert.Contains(program.Diagnostics, diagnostic => diagnostic.Code == "MH0500" && diagnostic.Message.Contains("int32"));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public void MahoCompiler_ReportsPhaseTimers_ForSyntaxAndSemanticPhases()
    {
        var output = MahoCompiler.CompileSource("public struct Sample;");
        Assert.NotNull(output.PhaseTimers);
        Assert.True(output.PhaseTimers.Syntax >= TimeSpan.Zero);
        Assert.True(output.PhaseTimers.SemanticAnalysis >= TimeSpan.Zero);
        Assert.Null(output.PhaseTimers.Stages);
        Assert.Equal(output.PhaseTimers.Syntax + output.PhaseTimers.SemanticAnalysis + output.PhaseTimers.Lowering, output.PhaseTimers.Total);
        Assert.Equal(output.PhaseTimers.Total, output.Elapsed);
    }

    [Fact]
    public void MahoCompiler_ProfileEnabled_CollectsIOAndStageTimings()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"maho-profile-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        try
        {
            string sourcePath = Path.Combine(tempDirectory, "Main.mh");
            File.WriteAllText(sourcePath, CompilerTestBed.FullPrelude + """
                public struct Sample {
                    x: Int32;
                }

                public func Main() -> Int32
                {
                    let s = new Sample { x = 42 };
                    return s.x;
                }
                """);

            var options = new CompilationOptions { Profile = true, RootDirectory = tempDirectory };
            Compilation output = MahoCompiler.AnalyzeFiles([sourcePath], tempDirectory, options, "profile-test");

            Assert.NotNull(output.PhaseTimers.FileIO);
            Assert.NotNull(output.PhaseTimers.Lexing);
            Assert.NotNull(output.PhaseTimers.Parsing);
            Assert.NotNull(output.PhaseTimers.Stages);

            var stages = output.PhaseTimers.Stages!;
            Assert.Contains(stages, s => s.Name == "FileRead" && s.Category == "io");
            Assert.Contains(stages, s => s.Name == "Lex" && s.Category == "syntax");
            Assert.Contains(stages, s => s.Name == "Parse" && s.Category == "syntax");
            Assert.Contains(stages, s => s.Name == "MacroExpansionPass" && s.Category == "semantic");
            Assert.Contains(stages, s => s.Name == "DeclarationResolutionPass" && s.Category == "semantic");
            Assert.Contains(stages, s => s.Name == "LifetimeAnalysisPass" && s.Category == "semantic");
            Assert.Contains(stages, s => s.Name == "SafetyAnalysisPass" && s.Category == "semantic");
            Assert.Contains(stages, s => s.Category == "decl" && s.Name.StartsWith("Decl.", StringComparison.Ordinal));
            Assert.Contains(stages, s => s.Category == "ownership" && s.Name.StartsWith("Ownership.", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }
}