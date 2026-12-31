using System.Threading.Tasks;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class CommandLineTests
{
    [Fact]
    public void CommandLine_HelpFlag_PrintsUsageAndExitsZeroWithoutRequiringFiles()
    {
        using var sw = new StringWriter();
        var originalOut = Console.Out;

        try
        {
            Console.SetOut(sw);
            int exitCode = CommandLine.Run(["-h"]);
            Assert.Equal(0, exitCode);
            Assert.Contains("Usage: maho", sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void CommandLine_VersionFlag_PrintsVersionAndExitsZeroWithoutRequiringFiles()
    {
        using var sw = new StringWriter();
        var originalOut = Console.Out;

        try
        {
            Console.SetOut(sw);
            int exitCode = CommandLine.Run(["--version"]);
            Assert.Equal(0, exitCode);
            Assert.Contains(CommandLine.VersionString, sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void CommandLine_ShortVersionFlag_PrintsVersionAndExitsZero()
    {
        using var sw = new StringWriter();
        var originalOut = Console.Out;

        try
        {
            Console.SetOut(sw);
            int exitCode = CommandLine.Run(["-v"]);
            Assert.Equal(0, exitCode);
            Assert.Contains(CommandLine.VersionString, sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void CommandLine_NoArguments_PrintsUsageAndExitsZero()
    {
        using var sw = new StringWriter();
        var originalOut = Console.Out;

        try
        {
            Console.SetOut(sw);
            int exitCode = CommandLine.Run([]);
            Assert.Equal(0, exitCode);
            Assert.Contains("Usage: maho", sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void CommandLine_DiagnosticsWithShortOutputFlag_WritesToFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliShortOutput_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "let x = 1;");

            string diagFile = Path.Combine(tempDir, "diag.json");
            CommandLine.Run(["--diagnostics=json", "-o", diagFile, sourceFile]);

            Assert.True(File.Exists(diagFile));
            string json = File.ReadAllText(diagFile);
            Assert.Contains("\"files\"", json);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_CompilationFailure_ReportsDiagnosticAndFailureCountWithoutTiming()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliFailStatus_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;\npublic struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=never", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("compilation failed due to 1 error", output);
                Assert.DoesNotContain("succeeded", output);
                Assert.DoesNotContain("compilation failed in", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_Errors_WithColorAlways_ColorsFailedInSummary()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliErrColor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;\npublic struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=always", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("compilation \u001b[31;1mfailed\u001b[0m due to 1 error", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_MultipleErrors_ReportsPluralErrorsWithoutTiming()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliFailStatusMultiple_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;\npublic struct Widget;\npublic struct Item;\npublic struct Item;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=never", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("compilation failed due to 2 errors", output);
                Assert.DoesNotContain("succeeded", output);
                Assert.DoesNotContain("compilation failed in", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_DiagnosticPaths_DefaultsToCwd()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "Maho_CliDiagPaths_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(baseDir, "SubDir");
        Directory.CreateDirectory(projectDir);

        string originalCwd = Directory.GetCurrentDirectory();
        var originalError = Console.Error;

        try
        {
            Directory.SetCurrentDirectory(baseDir);

            string sourceFile = Path.Combine(projectDir, "Program.mh");
            File.WriteAllText(sourceFile, "some syntax error ;");

            string projectFile = Path.Combine(projectDir, "Test.mrpr");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nSources : [\"Program.mh\"];\n");

            using var sw = new StringWriter();
            Console.SetError(sw);

            int exitCode = CommandLine.Run([Path.Combine("SubDir", "Program.mh")]);
            string output = sw.ToString();

            // Default relative path should be relative to CWD, which includes SubDir/Program.mh
            string expectedRelPath = Path.Combine("SubDir", "Program.mh");
            Assert.Contains(expectedRelPath, output);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Console.SetError(originalError);
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void CommandLine_DiagnosticPaths_ProjectRelativeFlag_PrintsRelativeToProjectRoot()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "Maho_CliDiagPathsProj_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(baseDir, "SubDir");
        Directory.CreateDirectory(projectDir);

        string originalCwd = Directory.GetCurrentDirectory();
        var originalError = Console.Error;

        try
        {
            Directory.SetCurrentDirectory(baseDir);

            string sourceFile = Path.Combine(projectDir, "Program.mh");
            File.WriteAllText(sourceFile, "some syntax error ;");

            string projectFile = Path.Combine(projectDir, "Test.mrpr");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nSources : [\"Program.mh\"];\n");

            using var sw = new StringWriter();
            Console.SetError(sw);

            int exitCode = CommandLine.Run(["--diagnostic-paths=project", "SubDir"]);
            string output = sw.ToString();

            // Should be relative to project root (Program.mh), NOT SubDir/Program.mh
            Assert.Contains("--> Program.mh:", output);
            Assert.DoesNotContain("SubDir" + Path.DirectorySeparatorChar + "Program.mh", output);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Console.SetError(originalError);
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void CommandLine_DiagnosticPaths_FullFlag_PrintsFullPath()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "Maho_CliDiagPathsFull_" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(baseDir, "SubDir");
        Directory.CreateDirectory(projectDir);

        string originalCwd = Directory.GetCurrentDirectory();
        var originalError = Console.Error;

        try
        {
            Directory.SetCurrentDirectory(baseDir);

            string sourceFile = Path.Combine(projectDir, "Program.mh");
            File.WriteAllText(sourceFile, "some syntax error ;");

            string projectFile = Path.Combine(projectDir, "Test.mrpr");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nSources : [\"Program.mh\"];\n");

            using var sw = new StringWriter();
            Console.SetError(sw);

            int exitCode = CommandLine.Run(["--diagnostic-paths=full", Path.Combine("SubDir", "Program.mh")]);
            string output = sw.ToString();

            Assert.Contains(Path.GetFullPath(sourceFile), output);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Console.SetError(originalError);
            Directory.Delete(baseDir, true);
        }
    }

    [Fact]
    public void CommandLine_ImplicitTopLevel_DefaultAllowsTopLevelStatementsForSingleFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliImplicitDefault_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Script.mh");
            File.WriteAllText(sourceFile, "foo();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                CommandLine.Run([sourceFile]);
                string output = sw.ToString();
                Assert.DoesNotContain("MH0011", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_ImplicitTopLevel_FalseFlag_DisallowsTopLevelStatements()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliImplicitFalse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Script.mh");
            File.WriteAllText(sourceFile, "foo();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--implicit-toplevel=false", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("MH0160", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_DirectoryWithProjectFile_AutomaticallyCompilesProject()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliDirProject_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string projectFile = Path.Combine(tempDir, "App.mrpr");
            string programFile = Path.Combine(tempDir, "Program.mh");

            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nSources : [\"Program.mh\"];\nImplicitTopLevel : true;\n");
            File.WriteAllText(programFile, "call();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                CommandLine.Run([tempDir]);
                string output = sw.ToString();
                // Should compile the project without reporting missing project file
                Assert.DoesNotContain("No project file", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_DirectoryWithoutProjectFile_SucceedsWithNoProjectFlag()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliDirNoProjOk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(programFile, "call();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                CommandLine.Run([tempDir]);
                string output = sw.ToString();
                Assert.DoesNotContain("No project file", output);
                Assert.DoesNotContain("MH0011", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_NoProject_MultipleFiles_SingleTopLevelCandidateSucceeds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliNoProjMultiOk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string typesFile = Path.Combine(tempDir, "Types.mh");
            string entryFile = Path.Combine(tempDir, "Entry.mh");

            File.WriteAllText(typesFile, "public struct Point { public X: int; }");
            File.WriteAllText(entryFile, "call();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                CommandLine.Run([tempDir]);
                string output = sw.ToString();
                Assert.DoesNotContain("MH0011", output);
                Assert.DoesNotContain("MH0012", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_NoProject_MultipleFiles_MultipleTopLevelCandidatesReportsMH0012()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliNoProjMultiErr_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string file1 = Path.Combine(tempDir, "First.mh");
            string file2 = Path.Combine(tempDir, "Second.mh");

            File.WriteAllText(file1, "#pragma toplevel enable\ncall1();");
            File.WriteAllText(file2, "#pragma toplevel enable\ncall2();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run([tempDir]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("MH0161", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_NoProject_ImplicitTopLevelFalse_RequiresPragma()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliNoProjImplFalse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(programFile, "call();");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--implicit-toplevel=false", tempDir]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("MH0160", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_CompileFailure_PrintsErrorsCountStatus()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliErrorStatus_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;\npublic struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=never", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("error [MH0530]", output);
                Assert.Contains("compilation failed due to 1 error", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_MacroTraceback_RendersBoxConnectorBelowUnderline()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliMacroTrace_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, """
                public macro $DefineType {
                    ($name: ident) => {
                        public struct $name {
                            public UnknownType val;
                        }
                    }
                }

                $DefineType(MyStruct);
                """);

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=never", sourceFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("└── from this macro invocation", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_FileWithoutNoProject_AssumesProjectFile_AllowsAnyExtension()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliProjectCustomExt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(programFile, "call();");

            string projectFile = Path.Combine(tempDir, "CustomBuild.proj");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nSources : [\"Program.mh\"];\nImplicitTopLevel : true;\n");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                CommandLine.Run([projectFile]);
                string output = sw.ToString();
                Assert.DoesNotContain("No project file", output);
                Assert.DoesNotContain("MH0011", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_SingleFile_ReportsCompilationSuccess()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliSingleFile_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run([sourceFile]);
                Assert.Equal(0, exitCode);
                string output = sw.ToString();
                Assert.Empty(output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_CheckFlag_SucceedsWithExitCodeZero()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliCheckOk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--check", sourceFile]);
                Assert.Equal(0, exitCode);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_MultipleSourceFiles_CompilesTogether()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliMultiFiles_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string file1 = Path.Combine(tempDir, "A.mh");
            string file2 = Path.Combine(tempDir, "B.mh");
            File.WriteAllText(file1, "public struct Alpha;");
            File.WriteAllText(file2, "public struct Beta { A: Alpha; }");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--check", file1, file2]);
                Assert.Equal(0, exitCode);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_EmitIlFlag_WritesEilToOutputDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliEmitIl_" + Guid.NewGuid().ToString("N"));
        string outDir = Path.Combine(tempDir, "out");
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(sourceFile, "public struct Widget;");

            int exitCode = CommandLine.Run(["--emit-il", "-o", outDir, sourceFile]);
            Assert.Equal(0, exitCode);
            string eilPath = Directory.GetFiles(outDir, "*.eil").Single();
            string text = File.ReadAllText(eilPath);
            Assert.Contains("; Eisho IL (.eil)", text);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_ShortNoProjectFlag_CompilesScriptWithArbitraryExtension()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliNpAnyExt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string scriptFile = Path.Combine(tempDir, "Script.txt");
            File.WriteAllText(scriptFile, "public struct Widget;\npublic struct Widget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--color=never", scriptFile]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("error [MH0530]", output);
                Assert.Contains("compilation failed due to 1 error", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_DirectoryScanning_WithCustomPattern_DiscoversMatchingFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliDirPattern_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string matchingFile = Path.Combine(tempDir, "Widget.custom");
            File.WriteAllText(matchingFile, "public struct CustomWidget;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--check", "--pattern=*.custom", tempDir]);
                Assert.Equal(0, exitCode);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_DirectoryWithoutFiles_FailsWithHelpfulError()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliDirEmpty_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run([tempDir]);
                Assert.Equal(1, exitCode);
                string output = sw.ToString();
                Assert.Contains("No source files found in directory", output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_NoRecurse_DoesNotScanSubdirectories()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliNoRecurse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string subDir = Path.Combine(tempDir, "Sub");
        Directory.CreateDirectory(subDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "Root.mh"), "public struct RootWidget;");
            File.WriteAllText(Path.Combine(subDir, "Invalid.mh"), "syntax error here ;;;");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--check", "--no-recurse", tempDir]);
                Assert.Equal(0, exitCode);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_GlobalAlias_ResolvesAliasesAcrossFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_CliAlias_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string sourceA = Path.Combine(tempDir, "A.mh");
            string sourceB = Path.Combine(tempDir, "B.mh");

            File.WriteAllText(sourceA, "namespace Lib { public struct Foo; }");
            File.WriteAllText(sourceB, "namespace App; public struct Bar { internal f: MyFoo; }");

            using var sw = new StringWriter();
            var originalError = Console.Error;
            try
            {
                Console.SetError(sw);
                int exitCode = CommandLine.Run(["--check", "--color=never", "--alias=MyFoo=Lib.Foo", sourceA, sourceB]);
                Assert.Equal(0, exitCode);
                string output = sw.ToString();
                Assert.Empty(output);
            }
            finally
            {
                Console.SetError(originalError);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void CommandLine_HelpFlag_DocumentsWatchOption()
    {
        using var sw = new StringWriter();
        var originalOut = Console.Out;

        try
        {
            Console.SetOut(sw);
            int exitCode = CommandLine.Run(["-h"]);
            Assert.Equal(0, exitCode);
            Assert.Contains("--watch=<path>", sw.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public void CommandLine_SpaceSeparatedLongOption_ReturnsEqualsSyntaxError()
    {
        using var sw = new StringWriter();
        var originalError = Console.Error;

        try
        {
            Console.SetError(sw);
            int exitCode = CommandLine.Run(["--pattern", "*.mh", "Program.mh"]);
            Assert.Equal(1, exitCode);
            Assert.Contains("requires '=' syntax", sw.ToString());
            Assert.Contains("--pattern=<value>", sw.ToString());
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public void CommandLine_WatchFlagWithEmptyEqualsValue_ReturnsError()
    {
        using var sw = new StringWriter();
        var originalError = Console.Error;

        try
        {
            Console.SetError(sw);
            int exitCode = CommandLine.Run(["--watch=", "Program.mh"]);
            Assert.Equal(1, exitCode);
            Assert.Contains("--watch option requires a non-empty file or directory path", sw.ToString());
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task CommandLine_WatchPaths_SharedDaemonNotifiesSubscribersAndInvalidatesCache()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Maho_DaemonWatch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string testVersion = "0.2-watch-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            string customConfig = Path.Combine(tempDir, "custom.mrpr");
            string secondaryConfig = Path.Combine(tempDir, "secondary.cfg");
            string sourcePath = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(customConfig, "EntryFile : \"Program.mh\";\n");
            File.WriteAllText(secondaryConfig, "key=1\n");
            File.WriteAllText(sourcePath, "public struct Demo;");

            var request = new Maho.Server.CompilerServerRequest(
                Maho.Server.CompilerProtocol.Version,
                "WatchTest",
                "WatchTest",
                tempDir,
                [sourcePath],
                new Maho.Server.CompilerOptions(),
                CheckOnly: true,
                WatchPaths: [customConfig, tempDir]);

            var initialResponse = Maho.Server.CompilerServerClient.Compile(testVersion, request);
            Assert.False(initialResponse.HasErrors);

            var sub1Changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub2Changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub1SecondaryChanged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var sub1 = await Maho.Server.CompilerServerClient.SubscribeWatchAsync(
                testVersion,
                [customConfig],
                changed =>
                {
                    if (string.Equals(Path.GetFullPath(changed), Path.GetFullPath(customConfig), StringComparison.OrdinalIgnoreCase))
                        sub1Changed.TrySetResult(changed);
                    else if (string.Equals(Path.GetFullPath(changed), Path.GetFullPath(secondaryConfig), StringComparison.OrdinalIgnoreCase))
                        sub1SecondaryChanged.TrySetResult(changed);
                });

            await using var sub2 = await Maho.Server.CompilerServerClient.SubscribeWatchAsync(
                testVersion,
                [customConfig],
                changed =>
                {
                    if (string.Equals(Path.GetFullPath(changed), Path.GetFullPath(customConfig), StringComparison.OrdinalIgnoreCase))
                        sub2Changed.TrySetResult(changed);
                });

            await sub1.AddWatchPathsAsync([secondaryConfig]);
            await Task.Delay(150);

            File.WriteAllText(customConfig, "EntryFile : \"Program.mh\";\n// updated\n");

            string hit1 = await sub1Changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string hit2 = await sub2Changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Path.GetFullPath(customConfig), Path.GetFullPath(hit1));
            Assert.Equal(Path.GetFullPath(customConfig), Path.GetFullPath(hit2));

            File.WriteAllText(secondaryConfig, "key=2\n");
            string hitSecondary = await sub1SecondaryChanged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(Path.GetFullPath(secondaryConfig), Path.GetFullPath(hitSecondary));

            var cachedOrRebuiltResponse = Maho.Server.CompilerServerClient.Compile(testVersion, request);
            Assert.False(cachedOrRebuiltResponse.HasErrors);
        }
        finally
        {
            Maho.Server.CompilerServerClient.ShutdownServer(testVersion);
            Directory.Delete(tempDir, true);
        }
    }
}


