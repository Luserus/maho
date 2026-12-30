using System.Text.Json.Nodes;
using Miryo;
using Miryo.Toolchain;
using CompilerManifest = Miryo.Toolchain.CompilerManifest;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class ToolchainLayoutTests
{
    [Fact]
    public void Compilation_ToJson_ReturnsValidJsonStructure()
    {
        var compilation = MahoCompiler.CompileSource("var x = 42;", "test.mh");
        string json = compilation.ToJson();

        Assert.False(string.IsNullOrWhiteSpace(json));
        var node = JsonNode.Parse(json);
        Assert.NotNull(node);
        Assert.NotNull(node["files"]);
        Assert.NotNull(node["hasErrors"]);
        Assert.NotNull(node["elapsedTicks"]);
    }

    [Fact]
    public void SyntaxTree_ToJson_ReturnsValidJson()
    {
        var compilation = MahoCompiler.CompileSource("var y = 100;", "sample.mh");
        Assert.NotEmpty(compilation.SyntaxTrees);

        var tree = compilation.SyntaxTrees[0];
        string json = tree.ToJson();

        Assert.False(string.IsNullOrWhiteSpace(json));
        var node = JsonNode.Parse(json);
        Assert.NotNull(node);
        Assert.Equal("sample.mh", node["filePath"]?.ToString());
    }

    [Fact]
    public void VersionFlags_MatchToolchainDirectoryVersion()
    {
        // -v flag reports full version with patch
        Assert.Matches(@"^\d+\.\d+\.\d+", CommandLine.VersionString);
        Assert.Matches(@"^\d+\.\d+\.\d+", MiryoCommandLine.VersionString);

        // Toolchain directory version matches major.minor
        Assert.Equal("0.3", CommandLine.ToolchainVersion);
        Assert.Equal("0.3", MiryoCommandLine.ToolchainVersion);
    }

    [Fact]
    public void MahoPaths_NormalizeVersion_ProducesVersionMatchingFlag()
    {
        Assert.Equal("1.0", MahoPaths.NormalizeVersion("1.0.0"));
        Assert.Equal("1.0", MahoPaths.NormalizeVersion("1.0"));
        Assert.Equal("1.2", MahoPaths.NormalizeVersion("v1.2.3"));
        Assert.Equal("2.1", MahoPaths.NormalizeVersion("2.1"));
        Assert.Equal("3.0", MahoPaths.NormalizeVersion("3"));
        Assert.Equal("0.2", MahoPaths.NormalizeVersion("0.2.0"));
        Assert.Equal("0.2", MahoPaths.NormalizeVersion("0.2"));
    }

    [Fact]
    public void MahoPaths_ResolvesExpectedLayoutHierarchy()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), "maho_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(Path.Combine(tempHome, "bin"), MahoPaths.GetBinDir(tempHome));
            Assert.Equal(Path.Combine(tempHome, "tools"), MahoPaths.GetToolsDir(tempHome));
            Assert.Equal(Path.Combine(tempHome, "tools", "v0.3"), MahoPaths.GetToolDir("0.3", tempHome));
            Assert.Equal(Path.Combine(tempHome, "tools", "v0.3"), MahoPaths.GetToolDir("0.3.0", tempHome));
            Assert.Equal(Path.Combine(tempHome, "shims"), MahoPaths.GetShimsDir(tempHome));
            Assert.Equal(Path.Combine(tempHome, "shims"), MahoPaths.GetShimsDir(Path.Combine(tempHome, "maho")));
            Assert.Equal(Path.Combine(tempHome, "compiler", "v0.3"), MahoPaths.GetCompilerDir("0.3", tempHome));
            Assert.Equal(Path.Combine(tempHome, "compiler", "v0.3"), MahoPaths.GetCompilerDir("0.3.0", tempHome));
            Assert.Equal(Path.Combine(tempHome, "compiler", "v0.3"), MahoPaths.GetCompilerSdkDir("0.3", tempHome));
            Assert.Equal(Path.Combine(tempHome, "compiler", "v0.3"), MahoPaths.GetCompilerSdkDir("0.3.0", tempHome));
            Assert.Equal(Path.Combine(tempHome, "runtime"), MahoPaths.GetRuntimeDir(tempHome));
            Assert.Equal(Path.Combine(tempHome, "server"), MahoPaths.GetServerDir(tempHome));
            Assert.Equal(Path.Combine(tempHome, "server", "manifest.json"), MahoPaths.GetServerManifestPath(tempHome));
            Assert.Equal(Path.Combine(tempHome, "server", "manifest.json"), MahoPaths.GetRootManifestPath(tempHome));
        }
        finally
        {
            if (Directory.Exists(tempHome))
                Directory.Delete(tempHome, true);
        }
    }

    [Fact]
    public void MahoPaths_FindServerManager_FindsExecutableInServerDirectory()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), "maho_sm_" + Guid.NewGuid().ToString("N"));
        string serverDir = Path.Combine(tempHome, "server");
        Directory.CreateDirectory(serverDir);
        try
        {
            string exeName = OperatingSystem.IsWindows() ? "server-manager.exe" : "server-manager";
            string exePath = Path.Combine(serverDir, exeName);
            File.WriteAllText(exePath, "#!/bin/sh\n");

            string? found = MahoPaths.FindServerManager(tempHome);
            Assert.NotNull(found);
            Assert.Equal(exePath, found);
        }
        finally
        {
            Directory.Delete(tempHome, true);
        }
    }

    [Fact]
    public void Manifests_SaveAndLoad_RoundtripsAccurately()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "maho_manifest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string rootPath = Path.Combine(tempDir, "manifest.json");
            var root = new ToolchainRootManifest("0.2", ["0.2", "0.3"], ["0.2"]);
            root.Save(rootPath);

            var loaded = ToolchainRootManifest.Load(rootPath);
            Assert.Equal("0.2", loaded.ActiveCompilerVersion);
            Assert.Equal(2, loaded.InstalledTools.Count);
            Assert.Single(loaded.InstalledSdkCompilers);

            string toolManifestPath = Path.Combine(tempDir, "tools", "0.2", "manifest.json");
            var tool = new ToolManifest("0.2.0", "0.2", new Dictionary<string, string>
            {
                ["mahoc"] = "mahoc",
                ["maho-server"] = "maho-server"
            });
            tool.Save(toolManifestPath);

            var loadedTool = ToolManifest.Load(toolManifestPath);
            Assert.Equal("0.2.0", loadedTool.Version);
            Assert.Equal("0.2", loadedTool.TargetCompilerVersion);
            Assert.Equal("mahoc", loadedTool.Tools["mahoc"]);

            string compPath = Path.Combine(tempDir, "compiler", "0.2", "manifest.json");
            var comp = new CompilerManifest("0.2.0", "Maho.dll");
            comp.Save(compPath);

            var loadedComp = CompilerManifest.Load(compPath);
            Assert.Equal("0.2.0", loadedComp.Version);
            Assert.Equal("Maho.dll", loadedComp.Assembly);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoInvocation_ParsesBracketedPropertiesAndFlags()
    {
        string[] args = ["compile", "[--v=0.2]", "--check", "--color=never"];
        var inv = MiryoInvocation.Parse(args, defaultVersion: "0.2");

        Assert.Equal("compile", inv.Command);
        Assert.Equal("0.2", inv.TargetVersion);
        Assert.Equal("0.2", inv.Properties["v"]);
        Assert.Equal(["--check", "--color=never"], inv.Arguments);
        Assert.Null(inv.OptionError);
    }

    [Fact]
    public void MiryoInvocation_DefaultVersion_UsesActiveWhenNoPropertyProvided()
    {
        string[] args = ["build", "-o", "bin/"];
        var inv = MiryoInvocation.Parse(args, defaultVersion: "0.2");

        Assert.Equal("build", inv.Command);
        Assert.Equal("0.2", inv.TargetVersion);
        Assert.Equal(["-o", "bin/"], inv.Arguments);
    }

    [Fact]
    public void MiryoInvocation_MultipleBracketProperties()
    {
        string[] args = ["[--v=0.2", "--profile=verbose", "--target=release]", "compile", "main.mh"];
        var inv = MiryoInvocation.Parse(args);

        Assert.Equal("compile", inv.Command);
        Assert.Equal("0.2", inv.TargetVersion);
        Assert.Equal(MiryoProfileMode.Verbose, inv.ProfileMode);
        Assert.Equal("release", inv.Properties["target"]);
        Assert.Equal(["main.mh"], inv.Arguments);
        Assert.Null(inv.OptionError);
    }

    [Fact]
    public void MiryoInvocation_BareProfilePropertyDefaultsToConcise()
    {
        string[] args = ["[--profile]", "build"];
        var inv = MiryoInvocation.Parse(args);

        Assert.Equal("build", inv.Command);
        Assert.Equal(MiryoProfileMode.Concise, inv.ProfileMode);
        Assert.Null(inv.OptionError);
    }

    [Fact]
    public void MiryoInvocation_RejectsColonAndCommaInBracketProperties()
    {
        var colonInv = MiryoInvocation.Parse(["[v: 0.2]", "build"]);
        Assert.NotNull(colonInv.OptionError);

        var commaInv = MiryoInvocation.Parse(["[--v=0.2,", "--profile=concise]", "build"]);
        Assert.NotNull(commaInv.OptionError);
    }

    [Fact]
    public void LocalToolchainManager_CreatesShims()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), "maho_shims_" + Guid.NewGuid().ToString("N"));
        string mahoDir = Path.Combine(tempHome, "maho");
        string toolsDir = Path.Combine(mahoDir, "tools", "v0.3");
        string serverDir = Path.Combine(mahoDir, "server");
        string miryoDir = Path.Combine(tempHome, "miryo");
        Directory.CreateDirectory(toolsDir);
        Directory.CreateDirectory(serverDir);
        Directory.CreateDirectory(miryoDir);
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        File.WriteAllText(Path.Combine(toolsDir, "mahoc" + exeExt), "bin");
        File.WriteAllText(Path.Combine(toolsDir, "maho-server" + exeExt), "bin");
        File.WriteAllText(Path.Combine(serverDir, "server-manager" + exeExt), "bin");
        File.WriteAllText(Path.Combine(miryoDir, "miryo" + exeExt), "bin");
        File.WriteAllText(Path.Combine(miryoDir, "miryo-update" + exeExt), "bin");
        try
        {
            var mgr = new LocalToolchainManager(mahoDir);
            mgr.UpdateShims("0.3");

            string shimsDir = Path.Combine(tempHome, "shims");
            Assert.True(Directory.Exists(shimsDir));
            Assert.False(Directory.Exists(Path.Combine(mahoDir, "shims")));

            string ext = OperatingSystem.IsWindows() ? ".cmd" : "";
            Assert.True(File.Exists(Path.Combine(shimsDir, "mahoc" + ext)));
            Assert.True(File.Exists(Path.Combine(shimsDir, "maho-server" + ext)));
            Assert.True(File.Exists(Path.Combine(shimsDir, "server-manager" + ext)));
            Assert.True(File.Exists(Path.Combine(shimsDir, "miryo" + ext)));
            Assert.True(File.Exists(Path.Combine(shimsDir, "miryo-update" + ext)));
            Assert.False(File.Exists(Path.Combine(shimsDir, "maho-ls" + ext)));
        }
        finally
        {
            Directory.Delete(tempHome, true);
        }
    }

    [Fact]
    public void MiryoConfiguration_LoadsFromColocatedBinDirectory()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_cfg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(cfgPath, @"
[tools]
mahoc = [""../tools/v0.2/mahoc""]
mahoc_server = [""../tools/v0.2/maho-server""]

[templates]
bin_template = ""EntryFile : \""src/Program.mh\"";\n""
");

            var config = MiryoConfiguration.Load(cfgPath);
            Assert.True(config.IsLoadedFromDisk);
            Assert.Null(config.LoadWarning);
            Assert.Equal("EntryFile : \"src/Program.mh\";\n", config.GetTemplate("bin_template"));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoConfiguration_ResolvesCustomToolchainRootEnvVar()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_env_" + Guid.NewGuid().ToString("N"));
        string fakeToolDir = Path.Combine(tempDir, "tools", "v0.2");
        Directory.CreateDirectory(fakeToolDir);
        string exeName = OperatingSystem.IsWindows() ? "mahoc.exe" : "mahoc";
        string fakeMahoc = Path.Combine(fakeToolDir, exeName);
        File.WriteAllText(fakeMahoc, "#!/bin/sh\n");

        string envVarName = "MIRYO_TEST_TC_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVarName, tempDir);
        try
        {
            var cfg = MiryoConfiguration.Parse($"""
                [toolchain]
                toolchain_root_env = "{envVarName}"
                """, tempDir);

            var mgr = new LocalToolchainManager(config: cfg, allowColocatedFallback: false);
            Assert.Equal(tempDir, mgr.ToolchainRoot);
            Assert.Equal(fakeMahoc, mgr.FindTool("mahoc", "0.2"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVarName, null);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ToolchainRepository_InstallsIndividualAndAllComponentsFromLocalLayout()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_repo_" + Guid.NewGuid().ToString("N"));
        string repoRoot = Path.Combine(tempDir, "repo");
        string destIndividual = Path.Combine(tempDir, "dest-single");
        string destAll = Path.Combine(tempDir, "dest-all");

        try
        {
            // Create synthetic bin/-style repo layout
            string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
            string repoTools = Path.Combine(repoRoot, "maho", "tools", "v0.3");
            string repoCompiler = Path.Combine(repoRoot, "maho", "compiler", "v0.3");
            string repoServer = Path.Combine(repoRoot, "maho", "server");
            string repoMiryo = Path.Combine(repoRoot, "miryo");
            string repoEishoTools = Path.Combine(repoRoot, "eisho", "tools", "v0.1");
            string repoEishoCodec = Path.Combine(repoRoot, "eisho", "codec", "v0.1");
            string destEisho = Path.Combine(tempDir, "dest-eisho");
            Directory.CreateDirectory(repoTools);
            Directory.CreateDirectory(repoCompiler);
            Directory.CreateDirectory(repoServer);
            Directory.CreateDirectory(repoMiryo);
            Directory.CreateDirectory(repoEishoTools);
            Directory.CreateDirectory(repoEishoCodec);

            File.WriteAllText(Path.Combine(repoTools, "mahoc" + exeExt), "mahoc-bin");
            File.WriteAllText(Path.Combine(repoTools, "maho-server" + exeExt), "server-bin");
            new ToolManifest("0.3.0", "0.3", new Dictionary<string, string> { ["mahoc"] = "mahoc", ["maho-server"] = "maho-server" })
                .Save(Path.Combine(repoTools, "manifest.json"));

            File.WriteAllText(Path.Combine(repoCompiler, "Maho.dll"), "compiler-dll");
            new CompilerManifest("0.3.0", "Maho.dll").Save(Path.Combine(repoCompiler, "manifest.json"));

            File.WriteAllText(Path.Combine(repoServer, "server-manager" + exeExt), "sm-bin");
            new ToolchainRootManifest("0.3", ["0.3"], ["0.3"]).Save(Path.Combine(repoServer, "manifest.json"));

            File.WriteAllText(Path.Combine(repoMiryo, "miryo" + exeExt), "miryo-bin");
            new BinManifest("0.3.0", "miryo", "miryo-update", "stable").Save(Path.Combine(repoMiryo, "manifest.json"));

            File.WriteAllText(Path.Combine(repoEishoTools, "eil2llvmir" + exeExt), "eil-bin");
            File.WriteAllText(Path.Combine(repoEishoTools, "eisho-dump" + exeExt), "dump-bin");
            File.WriteAllText(Path.Combine(repoEishoCodec, "EishoCodec.dll"), "codec-dll");
            new EishoRootManifest("0.1", ["0.1"]).Save(Path.Combine(repoRoot, "eisho", "manifest.json"));

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();

            // 1. Install single component via CLI
            int singleExit = MiryoCommandLine.Run(
                ["sdk", "install", "mahoc", $"--from={repoRoot}", $"--to={destIndividual}", $"--eisho-root={destEisho}", "--no-deps", "--color=never"],
                swOut,
                swErr);
            Assert.Equal(0, singleExit);
            Assert.True(File.Exists(Path.Combine(destIndividual, "maho", "tools", "v0.3", "mahoc" + exeExt)));
            Assert.False(File.Exists(Path.Combine(destIndividual, "maho", "compiler", "v0.3", "Maho.dll")));

            // 2. Install entire 'all' package via CLI (Maho/Miryo in destAll, Eisho in destEisho)
            int allExit = MiryoCommandLine.Run(
                ["sdk", "install", "all", $"--from={repoRoot}", $"--to={destAll}", $"--eisho-root={destEisho}", "--color=never"],
                swOut,
                swErr);
            Assert.Equal(0, allExit);
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "tools", "v0.3", "mahoc" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "tools", "v0.3", "maho-server" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "compiler", "v0.3", "Maho.dll")));
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "server", "server-manager" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destAll, "miryo", "miryo" + exeExt)));
            Assert.False(Directory.Exists(Path.Combine(destAll, "maho", "eisho")));
            Assert.True(File.Exists(Path.Combine(destEisho, "tools", "v0.1", "eil2llvmir" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destEisho, "codec", "v0.1", "EishoCodec.dll")));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ToolchainRepository_FailsClearlyWithoutIndexJsonOrMatchingRid()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_no_srcbuild_" + Guid.NewGuid().ToString("N"));
        string emptyRepo = Path.Combine(tempDir, "empty-repo");
        string ridRepo = Path.Combine(tempDir, "rid-repo");
        string destDir = Path.Combine(tempDir, "installed");
        Directory.CreateDirectory(emptyRepo);
        Directory.CreateDirectory(ridRepo);

        try
        {
            var repo = new ToolchainRepository();

            // 1. Directory without index.json or recognized prebuilt layout fails cleanly (never invokes dotnet).
            var missingIdx = repo.Install(new ToolchainInstallRequest("mahoc", emptyRepo, destDir));
            Assert.False(missingIdx.Success);
            Assert.Contains("index.json", missingIdx.ErrorMessage);

            // 2. index.json without matching host RID fails clearly.
            File.WriteAllText(Path.Combine(ridRepo, "index.json"), """
                {
                  "schemaVersion": 1,
                  "packages": [
                    {
                      "id": "maho-frontend",
                      "kind": "frontend",
                      "version": "0.3.0",
                      "layoutVersion": "0.3",
                      "artifacts": {
                        "bogus-os-arch": { "path": "maho-frontend.tar.gz", "layout": "maho" }
                      }
                    }
                  ]
                }
                """);
            var missingRid = repo.Install(new ToolchainInstallRequest("maho-frontend", ridRepo, destDir));
            Assert.False(missingRid.Success);
            Assert.Contains("no prebuilt artifact for platform", missingRid.ErrorMessage);

            // 3. --build-from-source CLI flag is completely retired.
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int flagExit = MiryoCommandLine.Run(["sdk", "install", "--build-from-source", "--color=never"], swOut, swErr);
            Assert.Equal(1, flagExit);
            Assert.Contains("unknown option '--build-from-source'", swErr.ToString());
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ToolchainRepository_ResolvesSplitComponentsAndDependenciesAcrossMultipleSources()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "miryo_multirepo_" + Guid.NewGuid().ToString("N"));
        string repoA = Path.Combine(tempDir, "repo-compiler");
        string repoB = Path.Combine(tempDir, "repo-cli");
        string repoC = Path.Combine(tempDir, "repo-miryo");
        string destCli = Path.Combine(tempDir, "dest-cli");
        string destAll = Path.Combine(tempDir, "dest-all");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

        try
        {
            // Repo A: compiler + server
            Directory.CreateDirectory(Path.Combine(repoA, "maho", "compiler", "v0.2"));
            Directory.CreateDirectory(Path.Combine(repoA, "maho", "server"));
            File.WriteAllText(Path.Combine(repoA, "maho", "compiler", "v0.2", "Maho.dll"), "compiler-a");
            new CompilerManifest("0.2.0", "Maho.dll").Save(Path.Combine(repoA, "maho", "compiler", "v0.2", "manifest.json"));
            File.WriteAllText(Path.Combine(repoA, "maho", "server", "server-manager" + exeExt), "sm-a");
            new ToolchainRootManifest("0.2", ["0.2"], ["0.2"]).Save(Path.Combine(repoA, "maho", "server", "manifest.json"));

            // Repo B: mahoc only (depends on compiler & server from Repo A!)
            Directory.CreateDirectory(Path.Combine(repoB, "maho", "tools", "v0.2"));
            File.WriteAllText(Path.Combine(repoB, "maho", "tools", "v0.2", "mahoc" + exeExt), "mahoc-b");
            new ToolManifest("0.2.0", "0.2", new Dictionary<string, string> { ["mahoc"] = "mahoc" })
                .Save(Path.Combine(repoB, "maho", "tools", "v0.2", "manifest.json"));

            // Repo C: miryo only
            Directory.CreateDirectory(Path.Combine(repoC, "miryo"));
            File.WriteAllText(Path.Combine(repoC, "miryo", "miryo" + exeExt), "miryo-c");
            new BinManifest("1.0.0", "miryo", "miryo-update", "stable").Save(Path.Combine(repoC, "miryo", "manifest.json"));

            // Config with multi-repo array + per-component override
            string cfgPath = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(cfgPath, $"""
                [repositories]
                default_url = ["{repoA}", "{repoB}"]

                [repositories.components]
                miryo = "{repoC}"
                """);

            using var swOut = new StringWriter();
            using var swErr = new StringWriter();

            // 1. CLI --from repeated: install mahoc from repoB while pulling compiler & server dependencies from repoA
            int cliExit = MiryoCommandLine.Run(
                ["sdk", "install", "mahoc", $"--from={repoB}", $"--from={repoA}", $"--to={destCli}", "--color=never"],
                swOut,
                swErr);
            Assert.Equal(0, cliExit);
            Assert.True(File.Exists(Path.Combine(destCli, "maho", "tools", "v0.2", "mahoc" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destCli, "maho", "compiler", "v0.2", "Maho.dll")));
            Assert.True(File.Exists(Path.Combine(destCli, "maho", "server", "server-manager" + exeExt)));

            // 2. Config-driven multi-repo install all (pulls across repoA + repoB + repoC)
            int allExit = MiryoCommandLine.Run(
                ["sdk", "install", "all", $"--config={cfgPath}", $"--to={destAll}", "--color=never"],
                swOut,
                swErr);
            Assert.Equal(0, allExit);
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "compiler", "v0.2", "Maho.dll")));
            Assert.True(File.Exists(Path.Combine(destAll, "maho", "tools", "v0.2", "mahoc" + exeExt)));
            Assert.True(File.Exists(Path.Combine(destAll, "miryo", "miryo" + exeExt)));

            // 3. List available across all configured sources
            swOut.GetStringBuilder().Clear();
            int listExit = MiryoCommandLine.Run(
                ["sdk", "list", "--available", $"--config={cfgPath}", "--color=never"],
                swOut,
                swErr);
            Assert.Equal(0, listExit);
            string listOut = swOut.ToString();
            Assert.Contains("Available packages from 3 source(s) (channel: stable):", listOut);
            Assert.Contains("compiler v0.2.0", listOut);
            Assert.Contains("mahoc v0.2.0", listOut);
            Assert.Contains("miryo v1.0.0", listOut);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }
}
