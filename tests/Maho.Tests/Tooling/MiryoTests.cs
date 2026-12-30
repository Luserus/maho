using Miryo;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class MiryoTests
{
    [Fact]
    public void MiryoConfiguration_ParsesSectionsAndArrays()
    {
        string ini = """
            # Toolchain configuration
            [tools]
            mahoc = ["../maho/tools/v0.3/mahoc", "mahoc"]
            il2llvmir = ["./il2llvmir"]

            [templates]
            bin_template = "EntryFile : \"src/Program.mh\";\n"
            """;

        var config = MiryoConfiguration.Parse(ini, "/some/dir");
        var candidates = config.GetToolCandidates("mahoc");

        Assert.Equal(2, candidates.Count);
        Assert.Equal("../maho/tools/v0.3/mahoc", candidates[0]);
        Assert.Equal("mahoc", candidates[1]);

        string tmpl = config.GetTemplate("bin_template");
        Assert.Equal("EntryFile : \"src/Program.mh\";\n", tmpl);
    }

    [Fact]
    public void MiryoConfiguration_EvaluatesVariablesAndConcatenation()
    {
        string ini = """
            [templates]
            bin_template = "ProjectName : \"" + project_name + "\";\n"
            lib_template = "Lib : \"${project_name}\";\n"
            """;

        var config = MiryoConfiguration.Parse(ini, "/some/dir");

        string binTmpl = config.GetTemplate("bin_template", new Dictionary<string, string>
        {
            ["project_name"] = "CoolApp"
        });
        Assert.Equal("ProjectName : \"CoolApp\";\n", binTmpl);

        string libTmpl = config.GetTemplate("lib_template", new Dictionary<string, string>
        {
            ["project_name"] = "CoolLib"
        });
        Assert.Equal("Lib : \"CoolLib\";\n", libTmpl);
    }

    [Fact]
    public void MiryoCommandLine_HelpFlag_PrintsUsage()
    {
        using var sw = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["--help"], sw, sw);
        Assert.Equal(0, exitCode);
        string output = sw.ToString();
        Assert.Contains("Usage: miryo", output);
    }

    [Fact]
    public void MiryoCommandLine_VersionFlag_PrintsVersion()
    {
        using var sw = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["--version"], sw, sw);
        Assert.Equal(0, exitCode);
        Assert.Contains(MiryoCommandLine.VersionString, sw.ToString());
    }

    private const string StandardTemplatesConfig = """
        [templates]
        bin_template = "Name: \"{project_name}\"\nOutputType: bin\nEntryFile: \"{entry_file}\"\nImplicitTopLevel: true\n"
        lib_template = "Name: \"{project_name}\"\nOutputType: lib\nEntryFile: \"{entry_file}\"\nImplicitTopLevel: false\n"
        bin_source_path = "Program.mh"
        bin_source = "println(\"Hello from {project_name}!\");\n"
        lib_source_path = "Lib.mh"
        lib_source = "public struct {module_name};\n"
        workspace_template = "Name: \"{workspace_name}\"\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\n"
        workspace_root_template = "Name: \"{workspace_name}\"\nRoot: true\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\nBinDirectory: \"bin\"\n"
        gitignore = "bin/\nobj/\n"
        """;

    [Fact]
    public void MiryoCommandLine_NewCommand_ScaffoldsBinaryProject()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewBin_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "miryo.config"), StandardTemplatesConfig);
            using var sw = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["new", "bin", "SampleApp"], sw, sw);
            Assert.Equal(0, exitCode);

            string projDir = Path.Combine(tempDir, "SampleApp");
            Assert.True(Directory.Exists(projDir));
            Assert.True(File.Exists(Path.Combine(projDir, "SampleApp.mrpr")));
            Assert.True(File.Exists(Path.Combine(projDir, "Program.mh")));
            Assert.True(File.Exists(Path.Combine(projDir, ".gitignore")));

            string mhprContent = File.ReadAllText(Path.Combine(projDir, "SampleApp.mrpr"));
            Assert.Contains("EntryFile", mhprContent);
            Assert.Contains("ImplicitTopLevel", mhprContent);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_ScaffoldsLibraryProject()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewLib_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "miryo.config"), StandardTemplatesConfig);
            using var sw = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["new", "lib", "SampleLib"], sw, sw);
            Assert.Equal(0, exitCode);

            string projDir = Path.Combine(tempDir, "SampleLib");
            Assert.True(Directory.Exists(projDir));
            Assert.True(File.Exists(Path.Combine(projDir, "SampleLib.mrpr")));
            Assert.True(File.Exists(Path.Combine(projDir, "Lib.mh")));
            Assert.True(File.Exists(Path.Combine(projDir, ".gitignore")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_WhenConfigNotFound_ReturnsError()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewWarn_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["new", "bin", "WarnApp"], swOut, swErr);
            Assert.Equal(1, exitCode);

            string output = swErr.ToString();
            Assert.Contains("Configuration file 'miryo.config' not found. Run 'miryo sdk install' or 'miryo config refresh' to download it.", output);
            Assert.False(Directory.Exists(Path.Combine(tempDir, "WarnApp")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_CustomConfig_UsesConfiguredTemplatesWithoutWarning()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewCustom_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            string configFile = Path.Combine(tempDir, "custom.config");
            File.WriteAllText(configFile, """
                [templates]
                bin_template = "Project : \"" + project_name + "\";\nEntryFile : \"src/Main.mh\";\n"
                bin_source_path = "src/Main.mh"
                bin_source = "// App " + project_name + "\nprintln(\"Custom!\");\n"
                gitignore = "custom_target/\n"
                """);

            using var sw = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["new", "bin", "CustomApp", $"--config={configFile}"], sw, sw);
            Assert.Equal(0, exitCode);

            string output = sw.ToString();
            Assert.DoesNotContain("Configuration file not found", output);
            Assert.Contains("Created Maho application project 'CustomApp' successfully.", output);

            string projDir = Path.Combine(tempDir, "CustomApp");
            Assert.True(Directory.Exists(projDir));

            string mhprContent = File.ReadAllText(Path.Combine(projDir, "CustomApp.mrpr"));
            Assert.Equal("Project : \"CustomApp\";\nEntryFile : \"src/Main.mh\";\n", mhprContent);

            string sourceContent = File.ReadAllText(Path.Combine(projDir, "src", "Main.mh"));
            Assert.Equal("// App CustomApp\nprintln(\"Custom!\");\n", sourceContent);

            string gitignoreContent = File.ReadAllText(Path.Combine(projDir, ".gitignore"));
            Assert.Equal("custom_target/\n", gitignoreContent);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_ExplicitMissingConfig_ReturnsError()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewMissing_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            string missingConfig = Path.Combine(tempDir, "non_existent.config");

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["new", "bin", "FallbackApp", $"--config={missingConfig}"], swOut, swErr);
            Assert.Equal(1, exitCode);

            string output = swErr.ToString();
            Assert.Contains("Configuration file", output);
            Assert.Contains("not found. Run 'miryo sdk install' or 'miryo config refresh' to download miryo.config.", output);
            Assert.False(Directory.Exists(Path.Combine(tempDir, "FallbackApp")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_Build_FailsWithPipelineNotImplementedMH9000()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_BuildFail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            string projectFile = Path.Combine(tempDir, "App.mhpr");
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nImplicitTopLevel : true;\n");
            File.WriteAllText(programFile, "call();");

            // Use the test package's colocated mahoc/mahoc-server pair.
            string mahocDll = Path.Combine(AppContext.BaseDirectory, "mahoc.dll");
            string configFile = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(configFile, $"""
                [tools]
                mahoc = ["{mahocDll}"]
                """);

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["build", "--color=never", $"--config={configFile}", tempDir], swOut, swErr);

            // Per specification: lowering pipeline not implemented -> exit code 1
            Assert.Equal(1, exitCode);
            string output = swOut.ToString();
            Assert.Contains("build failed in", output);
            Assert.Contains("errors: 1, warnings: 0", output);
            Assert.DoesNotContain("compilation failed due to", output);
            Assert.DoesNotContain("compilation failed due to", swErr.ToString());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_BuildCheckFlag_SucceedsWithExitCodeZero()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_CheckOk_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            string projectFile = Path.Combine(tempDir, "App.mhpr");
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nImplicitTopLevel : true;\n");
            File.WriteAllText(programFile, "public struct Widget;");

            string mahocDll = Path.Combine(AppContext.BaseDirectory, "mahoc.dll");
            string configFile = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(configFile, $"""
                [tools]
                mahoc = ["{mahocDll}"]
                """);

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["build", "--check", "--color=never", $"--config={configFile}", tempDir], swOut, swErr);

            Assert.Equal(0, exitCode);
            string output = swOut.ToString();
            Assert.Contains("succeeded |", output);
            Assert.Contains("check succeeded in", output);
            Assert.Contains("errors: 0, warnings: 0", output);
            Assert.DoesNotContain("compilation failed due to", output);
            Assert.DoesNotContain("compilation failed due to", swErr.ToString());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_Build_WithSourceErrors_DisplaysDiagnosticsAndSummaryStats()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_ErrSummary_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            string projectFile = Path.Combine(tempDir, "App.mhpr");
            string programFile = Path.Combine(tempDir, "Program.mh");
            File.WriteAllText(projectFile, "EntryFile : \"Program.mh\";\nImplicitTopLevel : true;\n");
            File.WriteAllText(programFile, "public struct Widget;\npublic struct Widget;");

            string mahocDll = Path.Combine(AppContext.BaseDirectory, "mahoc.dll");
            string configFile = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(configFile, $"""
                [tools]
                mahoc = ["{mahocDll}"]
                """);

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["build", "--check", "--color=never", $"--config={configFile}", tempDir], swOut, swErr);

            Assert.Equal(1, exitCode);
            string output = swOut.ToString();
            string errOutput = swErr.ToString();

            // Pipeline stages
            Assert.Contains("Loaded project", output);
            Assert.Contains("Compiled project", output);
            Assert.Contains("failed    |", output);

            // End check status and stats
            Assert.Contains("check failed in", output);
            Assert.Contains("errors: 1, warnings: 0", output);

            // Stderr should contain diagnostics under compiler:, but NOT "compilation failed due to"
            Assert.Contains("compiler:", errOutput);
            Assert.Contains("Widget", errOutput);
            Assert.DoesNotContain("compilation failed due to", errOutput);
            Assert.DoesNotContain("compilation failed due to", output);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_CheckCommand_IsSupported()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["check", "--bogus"], swOut, swErr);

        Assert.Equal(1, exitCode);
        Assert.Contains("unknown option '--bogus' for 'miryo check'", swErr.ToString());
    }

    [Fact]
    public void MiryoCommandLine_Clean_RemovesBinAndObjDirectories()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_Clean_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "App.mhpr"), "EntryFile : \"Program.mh\";\n");
        File.WriteAllText(Path.Combine(tempDir, "Program.mh"), "");
        Directory.CreateDirectory(Path.Combine(tempDir, "bin"));
        Directory.CreateDirectory(Path.Combine(tempDir, "obj"));

        try
        {
            using var sw = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["clean", tempDir], sw, sw);
            Assert.Equal(0, exitCode);

            Assert.False(Directory.Exists(Path.Combine(tempDir, "bin")));
            Assert.False(Directory.Exists(Path.Combine(tempDir, "obj")));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_Clean_WithoutProjectOrWorkspace_FailsAndPreservesBinObj()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_CleanNoProj_" + Guid.NewGuid().ToString("N"));
        string binDir = Path.Combine(tempDir, "bin");
        string objDir = Path.Combine(tempDir, "obj");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(objDir);

        try
        {
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["clean", tempDir, "--color=never"], swOut, swErr);
            Assert.Equal(1, exitCode);
            Assert.Contains("no Maho project or workspace found", swErr.ToString());
            Assert.True(Directory.Exists(binDir));
            Assert.True(Directory.Exists(objDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_Clean_RefusesToDeleteProjectRoot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_CleanRoot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "App.mhpr"), "EntryFile : \"Program.mh\";\nBinDirectory : \".\";\n");
        File.WriteAllText(Path.Combine(tempDir, "Program.mh"), "");

        try
        {
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exitCode = MiryoCommandLine.Run(["clean", tempDir, "--color=never"], swOut, swErr);
            Assert.Equal(1, exitCode);
            Assert.Contains("refusing to delete project/workspace root", swErr.ToString());
            Assert.True(Directory.Exists(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_BareDirectoryInvocation_ReturnsErrorAndUsage()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["dir"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.Contains("unknown command 'dir'. Expected a command keyword.", errOutput);
        Assert.Contains("Commands:", errOutput);
        Assert.Contains("build [path]", errOutput);
        Assert.Contains("run [path]", errOutput);
        Assert.Contains("new <bin|lib|workspace>", errOutput);
        Assert.Contains("clean [path]", errOutput);
    }

    [Fact]
    public void MiryoCommandLine_UnknownOption_ReturnsErrorAndUsage()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["--foo"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.Contains("unknown option '--foo'.", errOutput);
        Assert.Contains("Commands:", errOutput);
        Assert.Contains("build [path]", errOutput);
    }

    [Fact]
    public void MiryoCommandLine_ColorDefault_OutputsColoredError()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["unknown-command"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        // Default coloring enabled: contains ANSI red "\u001b[31;1merror\u001b[0m:"
        Assert.Contains("\u001b[31;1merror\u001b[0m: unknown command 'unknown-command'.", errOutput);
    }

    [Fact]
    public void MiryoCommandLine_ColorNever_OmitsColorCodes()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["--color=never", "unknown-command"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.StartsWith("error: unknown command 'unknown-command'.", errOutput);
        Assert.DoesNotContain("\u001b[", errOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_RespectsColorNever()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["new", "--color=never"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.StartsWith("error: missing subcommand.", errOutput);
        Assert.DoesNotContain("\u001b[", errOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void MiryoCommandLine_CleanCommand_RespectsColorNever()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["clean", "/nonexistent_path_test_123", "--color=never"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.StartsWith("error: directory not found:", errOutput);
        Assert.DoesNotContain("\u001b[", errOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void MiryoCommandLine_ToolCommand_RespectsColorNever()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["sdk", "invalid-sub", "--color=never"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.StartsWith("error: unknown sdk command 'invalid-sub'.", errOutput);
        Assert.DoesNotContain("\u001b[", errOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void MiryoCommandLine_LsInvalidSubcommand_RespectsColorNever()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        int exitCode = MiryoCommandLine.Run(["ls", "invalid", "--color=never"], swOut, swErr);

        Assert.Equal(1, exitCode);
        string errOutput = swErr.ToString();
        Assert.StartsWith("error: unknown ls subcommand 'invalid'.", errOutput);
        Assert.DoesNotContain("\u001b[", errOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void MiryoCommandLine_NewCommand_RejectsLegacyBinLibFlags()
    {
        using var swOut = new StringWriter();
        using var swErr = new StringWriter();

        int exit1 = MiryoCommandLine.Run(["new", "--bin", "MyApp", "--color=never"], swOut, swErr);
        Assert.Equal(1, exit1);
        Assert.Contains("unknown option '--bin'", swErr.ToString());

        swErr.GetStringBuilder().Clear();
        int exit2 = MiryoCommandLine.Run(["new", "--lib", "MyLib", "--color=never"], swOut, swErr);
        Assert.Equal(1, exit2);
        Assert.Contains("unknown option '--lib'", swErr.ToString());
    }

    [Fact]
    public void MiryoCommandLine_NewWorkspace_NonRootOmitsGitignore_RootUsesCwdAndCreatesGitignore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_NewWs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "miryo.config"), StandardTemplatesConfig);
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();

            // Non-root workspace creates subdir without .gitignore
            int subExit = MiryoCommandLine.Run(["new", "workspace", "SubSuite", "--color=never"], swOut, swErr);
            Assert.Equal(0, subExit);
            string subDir = Path.Combine(tempDir, "SubSuite");
            Assert.True(File.Exists(Path.Combine(subDir, "SubSuite.mrws")));
            Assert.False(File.Exists(Path.Combine(subDir, ".gitignore")));

            // Root workspace initializes in CWD and creates .gitignore + Root: true
            int rootExit = MiryoCommandLine.Run(["new", "workspace", "Example", "--root", "--color=never"], swOut, swErr);
            Assert.Equal(0, rootExit);
            string rootWsFile = Path.Combine(tempDir, "Example.mrws");
            Assert.True(File.Exists(rootWsFile));
            Assert.True(File.Exists(Path.Combine(tempDir, ".gitignore")));
            string rootWsText = File.ReadAllText(rootWsFile);
            Assert.Contains("Root: true", rootWsText);

            // Creating a project inside a workspace skips redundant .gitignore unless --add-gitignore
            int binExit = MiryoCommandLine.Run(["new", "bin", "InnerApp", "--color=never"], swOut, swErr);
            Assert.Equal(0, binExit);
            string innerDir = Path.Combine(tempDir, "InnerApp");
            Assert.True(File.Exists(Path.Combine(innerDir, "InnerApp.mrpr")));
            Assert.False(File.Exists(Path.Combine(innerDir, ".gitignore")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_WorkspaceSetRoot_ValidatesEnclosingWorkspaceAndAddsGitignore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_SetRoot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "miryo.config"), StandardTemplatesConfig);

            // Standalone workspace can be promoted to root with --add-gitignore
            string standaloneDir = Path.Combine(tempDir, "Standalone");
            Directory.CreateDirectory(standaloneDir);
            string standaloneWs = Path.Combine(standaloneDir, "Standalone.mrws");
            File.WriteAllText(standaloneWs, """
                Name: "Standalone"
                Members: []
                """);

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int okExit = MiryoCommandLine.Run(["workspace", "setroot", standaloneDir, "--add-gitignore", "--color=never"], swOut, swErr);
            Assert.Equal(0, okExit);
            Assert.Contains("Root: true", File.ReadAllText(standaloneWs));
            Assert.True(File.Exists(Path.Combine(standaloneDir, ".gitignore")));

            // Nested workspace cannot be promoted to root
            string parentDir = Path.Combine(tempDir, "Parent");
            string childDir = Path.Combine(parentDir, "Child");
            Directory.CreateDirectory(childDir);
            File.WriteAllText(Path.Combine(parentDir, "Parent.mrws"), """
                Name: "Parent"
                Members: [ "Child" ]
                """);
            string childWs = Path.Combine(childDir, "Child.mrws");
            File.WriteAllText(childWs, """
                Name: "Child"
                Members: []
                """);

            swErr.GetStringBuilder().Clear();
            int failExit = MiryoCommandLine.Run(["workspace", "setroot", childDir, "--add-gitignore", "--color=never"], swOut, swErr);
            Assert.Equal(1, failExit);
            Assert.Contains("nested by enclosing workspace 'Parent'", swErr.ToString());
            Assert.False(File.Exists(Path.Combine(childDir, ".gitignore")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoConfiguration_SupportsMultilineStringsDefaultRepoUrlAndLayering()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_CfgLayer_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);

            // No hardcoded repository URL or defaults in CreateDefault(); config comes from disk or bootstrap URL.
            var defaultCfg = MiryoConfiguration.CreateDefault();
            Assert.Null(defaultCfg.ResolveRepositorySource());

            string cfgPath = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(cfgPath, """"
                [repositories]
                local = "./local-repo"
                default = "local"

                [tools]
                mahoc = ["mahoc"]

                [templates]
                bin_template = """
                Name: "{project_name}"
                OutputType: bin
                """
                """");

            // Load reads ./miryo.config cleanly with no hardcoded built-in defaults
            var loaded = MiryoConfiguration.Load();
            Assert.True(loaded.IsLoadedFromDisk);
            Assert.Equal(Path.Combine(tempDir, "local-repo"), loaded.ResolveRepositorySource());
            Assert.NotEmpty(loaded.GetToolCandidates("mahoc"));
            string tmpl = loaded.GetTemplate("bin_template", new Dictionary<string, string> { ["project_name"] = "Demo" });
            Assert.Equal("Name: \"Demo\"\nOutputType: bin\n", tmpl);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_ResolveProjectContextForFile_PopulatesWatchPathsWithProjectAndReferences()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_WatchCtx_" + Guid.NewGuid().ToString("N"));
        string libDir = Path.Combine(tempDir, "Lib");
        string appDir = Path.Combine(tempDir, "App");
        Directory.CreateDirectory(libDir);
        Directory.CreateDirectory(appDir);

        try
        {
            string libMhpr = Path.Combine(libDir, "Lib.mhpr");
            File.WriteAllText(libMhpr, "EntryFile : \"Lib.mh\";\nImplicitTopLevel : true;\n");
            File.WriteAllText(Path.Combine(libDir, "Lib.mh"), "public struct LibItem;");

            string appMhpr = Path.Combine(appDir, "App.mhpr");
            File.WriteAllText(appMhpr, "EntryFile : \"Program.mh\";\nImplicitTopLevel : true;\nProjectsReferenced : [ \"../Lib/Lib.mhpr\" ];\n");
            string programPath = Path.Combine(appDir, "Program.mh");
            File.WriteAllText(programPath, "public struct AppEntry;");

            var ctx = MiryoCommandLine.ResolveProjectContextForFile(programPath, "0.2");
            Assert.NotNull(ctx);
            Assert.NotNull(ctx.WatchPaths);

            Assert.Contains(Path.GetFullPath(appMhpr), ctx.WatchPaths);
            Assert.Contains(Path.GetFullPath(appDir), ctx.WatchPaths);
            Assert.Contains(Path.GetFullPath(libMhpr), ctx.WatchPaths);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoCommandLine_RelativePaths_DefaultsTrueAndRespectsExplicitToggle()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "Miryo_RelPaths_" + Guid.NewGuid().ToString("N"));
        string projDir = Path.Combine(tempDir, "App");
        Directory.CreateDirectory(projDir);
        string originalCwd = Directory.GetCurrentDirectory();

        try
        {
            Directory.SetCurrentDirectory(tempDir);

            string projFile = Path.Combine(projDir, "App.mhpr");
            File.WriteAllText(projFile, "Name: \"App\";\nEntryFile: \"Main.mh\";\nImplicitTopLevel: true;\n");
            File.WriteAllText(Path.Combine(projDir, "Main.mh"), "let broken = UnknownSymbol;\n");

            string mahocDll = Path.Combine(AppContext.BaseDirectory, "mahoc.dll");
            string configFile = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(configFile, $"""
                [tools]
                mahoc = ["{mahocDll}"]
                """);

            // Default behavior prints relative paths rather than exposing tempDir's full path prefix.
            using var swOutRel = new StringWriter();
            using var swErrRel = new StringWriter();
            int relExit = MiryoCommandLine.Run(["build", "--check", "--color=never", $"--config={configFile}", projDir], swOutRel, swErrRel);
            Assert.Equal(1, relExit);
            Assert.Contains("From: App", swOutRel.ToString());
            Assert.DoesNotContain(tempDir, swOutRel.ToString());
            Assert.DoesNotContain(tempDir, swErrRel.ToString());

            // --relative-paths=false and --full-paths both switch to full paths cleanly.
            using var swOutFull = new StringWriter();
            using var swErrFull = new StringWriter();
            int fullExit = MiryoCommandLine.Run(["build", "--check", "--relative-paths=false", "--color=never", $"--config={configFile}", projDir], swOutFull, swErrFull);
            Assert.Equal(1, fullExit);
            Assert.Contains($"From: {projDir}", swOutFull.ToString());
            Assert.Contains(tempDir, swErrFull.ToString());

            using var swOutAlias = new StringWriter();
            using var swErrAlias = new StringWriter();
            int aliasExit = MiryoCommandLine.Run(["build", "--check", "--full-paths", "--color=never", $"--config={configFile}", projDir], swOutAlias, swErrAlias);
            Assert.Equal(1, aliasExit);
            Assert.Contains($"From: {projDir}", swOutAlias.ToString());

            // Invalid boolean rejects cleanly.
            using var swOutBad = new StringWriter();
            using var swErrBad = new StringWriter();
            int badExit = MiryoCommandLine.Run(["build", "--relative-paths=maybe", projDir], swOutBad, swErrBad);
            Assert.Equal(1, badExit);
            Assert.Contains("--relative-paths", swErrBad.ToString());

            // Space-separated long options reject with '=' guidance.
            using var swOutSpace = new StringWriter();
            using var swErrSpace = new StringWriter();
            int spaceExit = MiryoCommandLine.Run(["build", "--config", "miryo.config", projDir], swOutSpace, swErrSpace);
            Assert.Equal(1, spaceExit);
            Assert.Contains("requires '=' syntax", swErrSpace.ToString());
            Assert.Contains("--config=<value>", swErrSpace.ToString());
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void NewProject_DefaultsFlat_WithSrcFlagCreatesSrc_AndWorkspaceCreatesSrc()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_new_layout_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string tmplConfig = Path.Combine(tempDir, "templates.config");
            File.WriteAllText(tmplConfig, StandardTemplatesConfig);

            // Workspace creates top-level src/.
            using (var o = new StringWriter())
            using (var e = new StringWriter())
            {
                int rc = MiryoCommandLine.Run(["new", "workspace", "MyWs", $"--path={tempDir}", $"--config={tmplConfig}"], o, e);
                Assert.Equal(0, rc);
                Assert.True(File.Exists(Path.Combine(tempDir, "MyWs", "MyWs.mrws")));
                Assert.True(Directory.Exists(Path.Combine(tempDir, "MyWs", "src")));
            }

            string wsSrc = Path.Combine(tempDir, "MyWs", "src");

            // Default bin project is flat (no inner src/).
            using (var o = new StringWriter())
            using (var e = new StringWriter())
            {
                int rc = MiryoCommandLine.Run(["new", "bin", "FlatApp", $"--path={wsSrc}", $"--config={tmplConfig}"], o, e);
                Assert.Equal(0, rc);
                Assert.True(File.Exists(Path.Combine(wsSrc, "FlatApp", "Program.mh")));
                Assert.False(Directory.Exists(Path.Combine(wsSrc, "FlatApp", "src")));
                Assert.Contains("EntryFile: \"Program.mh\"", File.ReadAllText(Path.Combine(wsSrc, "FlatApp", "FlatApp.mrpr")));
            }

            // --with-src creates src/Program.mh and sets EntryFile accordingly.
            using (var o = new StringWriter())
            using (var e = new StringWriter())
            {
                int rc = MiryoCommandLine.Run(["new", "bin", "SrcApp", "--with-src", $"--path={tempDir}", $"--config={tmplConfig}"], o, e);
                Assert.Equal(0, rc);
                Assert.True(File.Exists(Path.Combine(tempDir, "SrcApp", "src", "Program.mh")));
                Assert.Contains("EntryFile: \"src/Program.mh\"", File.ReadAllText(Path.Combine(tempDir, "SrcApp", "SrcApp.mrpr")));
            }

            // Default lib project is flat; --with-src puts Lib.mh under src/.
            using (var o = new StringWriter())
            using (var e = new StringWriter())
            {
                int rc = MiryoCommandLine.Run(["new", "lib", "FlatLib", $"--path={wsSrc}", $"--config={tmplConfig}"], o, e);
                Assert.Equal(0, rc);
                Assert.True(File.Exists(Path.Combine(wsSrc, "FlatLib", "Lib.mh")));
                Assert.False(Directory.Exists(Path.Combine(wsSrc, "FlatLib", "src")));
                Assert.Contains("EntryFile: \"Lib.mh\"", File.ReadAllText(Path.Combine(wsSrc, "FlatLib", "FlatLib.mrpr")));
            }

            using (var o = new StringWriter())
            using (var e = new StringWriter())
            {
                int rc = MiryoCommandLine.Run(["new", "lib", "SrcLib", "--with-src", $"--path={tempDir}", $"--config={tmplConfig}"], o, e);
                Assert.Equal(0, rc);
                Assert.True(File.Exists(Path.Combine(tempDir, "SrcLib", "src", "Lib.mh")));
                Assert.Contains("EntryFile: \"src/Lib.mh\"", File.ReadAllText(Path.Combine(tempDir, "SrcLib", "SrcLib.mrpr")));
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}
