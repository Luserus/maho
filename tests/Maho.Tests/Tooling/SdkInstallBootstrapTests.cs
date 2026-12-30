using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Miryo;
using Miryo.Toolchain;

namespace Maho.Tests;

[Collection("ProcessState")]
public sealed class SdkInstallBootstrapTests
{
    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public void ResolveConfigUrl_FollowsCliThenEnvThenHardcodedDefault()
    {
        string? prev = Environment.GetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, null);
            Assert.Equal(MiryoBootstrap.DefaultConfigUrl, MiryoBootstrap.ResolveConfigUrl());

            Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, "https://example.invalid/env/miryo.config");
            Assert.Equal("https://example.invalid/env/miryo.config", MiryoBootstrap.ResolveConfigUrl());

            Assert.Equal("https://example.invalid/cli/miryo.config", MiryoBootstrap.ResolveConfigUrl("https://example.invalid/cli/miryo.config"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, prev);
        }
    }

    [Fact]
    public void PersistConfigString_PreservesCommentsAndUpdatesIdempotently()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"maho-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string cfgPath = Path.Combine(dir, "miryo.config");
            File.WriteAllText(cfgPath, """
                # user comment
                [toolchain]
                default_version = "0.2"

                [repositories]
                default_url = "https://github.com/Luserus/maho/releases"
                """);

            MiryoBootstrap.PersistConfigString(cfgPath, "toolchain", "toolchain_root", "/opt/maho-sdk-1");
            MiryoBootstrap.PersistConfigString(cfgPath, "toolchain", "toolchain_root", "/opt/maho-sdk-2");

            string text = File.ReadAllText(cfgPath);
            Assert.Contains("# user comment", text);
            Assert.Contains("default_version = \"0.2\"", text);
            Assert.Contains("toolchain_root = \"/opt/maho-sdk-2\"", text);
            Assert.DoesNotContain("/opt/maho-sdk-1", text);
            Assert.Contains("[repositories]", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("/bin/bash", ".bashrc", "export MIRYO_HOME=\"$HOME/.miryo\"", "export EISHO_HOME=\"$HOME/.eisho\"", "export PATH=\"$PATH:$MIRYO_HOME/shims\"", "export PATH=\"$PATH:$EISHO_HOME/shims\"")]
    [InlineData("/bin/zsh", ".zshrc", "export MIRYO_HOME=\"$HOME/.miryo\"", "export EISHO_HOME=\"$HOME/.eisho\"", "export PATH=\"$PATH:$MIRYO_HOME/shims\"", "export PATH=\"$PATH:$EISHO_HOME/shims\"")]
    [InlineData("/usr/bin/fish", ".config/fish/config.fish", "set -gx MIRYO_HOME \"$HOME/.miryo\"", "set -gx EISHO_HOME \"$HOME/.eisho\"", "fish_add_path -g -a \"$MIRYO_HOME/shims\"", "fish_add_path -g -a \"$EISHO_HOME/shims\"")]
    public void EnvironmentUpdater_ManagesSeparateMarkedBlocksIdempotentlyAndRemovesCleanly(
        string shell,
        string relativeProfile,
        string miryoToken,
        string eishoToken,
        string miryoPathToken,
        string eishoPathToken)
    {
        string fakeHome = Path.Combine(Path.GetTempPath(), $"maho-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeHome);
        try
        {
            string bashProfile = Path.Combine(fakeHome, ".profile");
            if (shell.Contains("bash"))
                File.WriteAllText(bashProfile, "if [ -f \"$HOME/.bashrc\" ]; then . \"$HOME/.bashrc\"; fi\n");

            string miryoDir = Path.Combine(fakeHome, ".miryo");
            string eishoDir = Path.Combine(fakeHome, ".eisho");
            string miryoMsg = EnvironmentUpdater.ConfigureMiryoEnvironment(miryoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            EnvironmentUpdater.ConfigureMiryoEnvironment(miryoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            string eishoMsg = EnvironmentUpdater.ConfigureEishoEnvironment(eishoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);

            Assert.Contains("source ", miryoMsg);
            Assert.Contains("source ", eishoMsg);

            if (shell.Contains("bash"))
                Assert.DoesNotContain("# >>> miryo initialize >>>", File.ReadAllText(bashProfile));

            string profilePath = Path.Combine(fakeHome, relativeProfile);
            string text = File.ReadAllText(profilePath);
            Assert.Contains(miryoToken, text);
            Assert.Contains(eishoToken, text);
            Assert.Contains(miryoPathToken, text);
            Assert.Contains(eishoPathToken, text);
            Assert.Single(text.Split("# >>> miryo initialize >>>", StringSplitOptions.None).Skip(1));
            Assert.Single(text.Split("# >>> eisho initialize >>>", StringSplitOptions.None).Skip(1));

            EnvironmentUpdater.ConfigureMiryoEnvironment("/opt/miryo", remove: true, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            EnvironmentUpdater.ConfigureEishoEnvironment("/opt/eisho", remove: true, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            string cleaned = File.ReadAllText(profilePath);
            Assert.DoesNotContain("# >>> miryo initialize >>>", cleaned);
            Assert.DoesNotContain("# >>> eisho initialize >>>", cleaned);
        }
        finally
        {
            Directory.Delete(fakeHome, true);
        }
    }

    [Fact]
    public void SdkInstall_Interactive_FetchesConfig_InstallsUnifiedMahoAndIndependentEisho_AndUpdatesPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-sdk-int-{Guid.NewGuid():N}");
        string repoRoot = Path.Combine(tempDir, "repo");
        string repoTools = Path.Combine(repoRoot, "maho", "tools", "v0.3");
        string repoCompiler = Path.Combine(repoRoot, "maho", "compiler", "v0.3");
        string repoServer = Path.Combine(repoRoot, "maho", "server");
        string repoEishoTools = Path.Combine(repoRoot, "eisho", "tools", "v0.1");
        string repoEishoCodec = Path.Combine(repoRoot, "eisho", "codec", "v0.1");
        string customHomeDir = Path.Combine(tempDir, "custom-miryo");
        string customEishoDir = Path.Combine(tempDir, "custom-eisho");
        string fakeHome = Path.Combine(tempDir, "home");
        string cfgDir = Path.Combine(tempDir, "miryo-dir", "miryo");
        string cfgPath = Path.Combine(cfgDir, "miryo.config");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

        Directory.CreateDirectory(repoTools);
        Directory.CreateDirectory(repoCompiler);
        Directory.CreateDirectory(repoServer);
        Directory.CreateDirectory(repoEishoTools);
        Directory.CreateDirectory(repoEishoCodec);
        Directory.CreateDirectory(fakeHome);

        try
        {
            File.WriteAllText(Path.Combine(repoTools, "mahoc" + exeExt), "mahoc-bin");
            File.WriteAllText(Path.Combine(repoTools, "maho-server" + exeExt), "server-bin");
            new ToolManifest("0.3.0", "0.3", new Dictionary<string, string> { ["mahoc"] = "mahoc", ["maho-server"] = "maho-server" }).Save(Path.Combine(repoTools, "manifest.json"));
            File.WriteAllText(Path.Combine(repoCompiler, "Maho.dll"), "compiler-dll");
            new CompilerManifest("0.3.0", "Maho.dll").Save(Path.Combine(repoCompiler, "manifest.json"));
            File.WriteAllText(Path.Combine(repoServer, "server-manager" + exeExt), "sm-bin");
            new ToolchainRootManifest("0.3", ["0.3"], ["0.3"]).Save(Path.Combine(repoServer, "manifest.json"));
            File.WriteAllText(Path.Combine(repoEishoTools, "eil2llvmir" + exeExt), "eil-bin");
            File.WriteAllText(Path.Combine(repoEishoTools, "eisho-dump" + exeExt), "dump-bin");
            File.WriteAllText(Path.Combine(repoEishoCodec, "EishoCodec.dll"), "codec-dll");
            new EishoRootManifest("0.1", ["0.1"]).Save(Path.Combine(repoRoot, "eisho", "manifest.json"));

            string rid = MiryoConfiguration.GetHostRid();
            string repoIndexJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "maho-frontend", "kind": "frontend", "version": "0.3.0", "layoutVersion": "0.3", "dependsOn": ["eisho-runtime"], "artifacts": { "{{rid}}": { "path": "maho", "layout": "maho" } } },
                    { "id": "eisho-runtime", "kind": "runtime", "version": "0.1.0", "layoutVersion": "0.1", "artifacts": { "{{rid}}": { "path": "eisho", "layout": "eisho" } } }
                  ],
                  "bundles": {
                    "frontend": ["maho-frontend"],
                    "eisho": ["eisho-runtime"],
                    "sdk": ["maho-frontend", "eisho-runtime"]
                  }
                }
                """;
            File.WriteAllText(Path.Combine(repoRoot, "index.json"), repoIndexJson);

            string remoteConfig = $$"""
                [toolchain]
                default_version = "0.3"

                [repositories]
                default_url = "{{repoRoot.Replace("\\", "\\\\")}}"
                """;

            using var httpClient = new HttpClient(new MockHttpHandler(req =>
            {
                Assert.Equal("https://example.invalid/miryo.config", req.RequestUri!.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(remoteConfig, Encoding.UTF8, "text/plain")
                };
            }));

            // Answers: (1) bundle [sdk], (2) Miryo/Maho dir, (3) create y, (4) Eisho dir, (5) create y, (6) Miryo/Maho PATH=y, (7) Eisho PATH=y
            using var stdin = new StringReader($"\n{customHomeDir}\n\n{customEishoDir}\n\ny\ny\n");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var inv = new MiryoInvocation(
                "sdk",
                new Dictionary<string, string>(),
                ["install", "--config-url=https://example.invalid/miryo.config", $"--config={cfgPath}", "--color=never"],
                "0.3",
                "never");

            int exit = MiryoCommandLine.ExecuteSdk(
                inv,
                new LocalToolchainManager(),
                stdout,
                stderr,
                stdin: stdin,
                httpOverride: httpClient,
                homeDirOverride: fakeHome);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(cfgPath));
            string expectedMahoRoot = Path.Combine(customHomeDir, "maho");
            Assert.Contains($"toolchain_root = \"{expectedMahoRoot.Replace("\\", "\\\\")}\"", File.ReadAllText(cfgPath));
            Assert.Contains($"eisho_root = \"{customEishoDir.Replace("\\", "\\\\")}\"", File.ReadAllText(cfgPath));

            Assert.True(File.Exists(Path.Combine(expectedMahoRoot, "tools", "v0.3", "mahoc" + exeExt)));
            Assert.True(File.Exists(Path.Combine(expectedMahoRoot, "compiler", "v0.3", "Maho.dll")));
            Assert.True(File.Exists(Path.Combine(expectedMahoRoot, "server", "server-manager" + exeExt)));
            Assert.False(Directory.Exists(Path.Combine(expectedMahoRoot, "shims")));
            Assert.True(Directory.Exists(Path.Combine(customHomeDir, "shims")));

            Assert.True(File.Exists(Path.Combine(customEishoDir, "tools", "v0.1", "eil2llvmir" + exeExt)));
            Assert.True(File.Exists(Path.Combine(customEishoDir, "codec", "v0.1", "EishoCodec.dll")));
            Assert.True(Directory.Exists(Path.Combine(customEishoDir, "shims")));

            string outText = stdout.ToString();
            Assert.Contains("Component or bundle to install [sdk] (Enter for default):", outText);
            Assert.Contains("Miryo/Maho home directory", outText);
            Assert.Contains("Eisho runtime directory", outText);
            Assert.Contains("MIRYO_HOME", outText);
            Assert.Contains("EISHO_HOME", outText);
            Assert.DoesNotContain(".maho", outText);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoBootstrap_RelocateMiryo_CopiesIntoMiryoSubdirAndKeepsConfigColocated()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-reloc-{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tempDir, "downloads");
        string dstUnix = Path.Combine(tempDir, "dot-miryo-unix");
        string dstUnixMiryo = Path.Combine(dstUnix, "miryo");
        string winSrcDir = Path.Combine(tempDir, "win-downloads");
        string dstWin = Path.Combine(tempDir, "win-miryo");
        string dstWinMiryo = Path.Combine(dstWin, "miryo");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(winSrcDir);

        try
        {
            string srcExe = Path.Combine(srcDir, "miryo-linux-x64");
            string srcUpdater = Path.Combine(srcDir, "miryo-update");
            string srcManifest = Path.Combine(srcDir, "manifest.json");
            string srcConfig = Path.Combine(srcDir, "miryo.config");
            string unrelatedFile = Path.Combine(srcDir, "keep-me.txt");
            File.WriteAllText(srcExe, "miryo-bin");
            File.WriteAllText(srcUpdater, "updater-bin");
            File.WriteAllText(srcManifest, "{\"version\":\"0.3.0\"}");
            File.WriteAllText(srcConfig, "[toolchain]\ndefault_version = \"0.3\"\n");
            File.WriteAllText(unrelatedFile, "do not delete");

            var unixRes = MiryoBootstrap.RelocateMiryo(srcDir, dstUnix, currentExePath: srcExe, isWindowsOverride: false);
            Assert.True(unixRes.Moved);
            Assert.Empty(unixRes.DeferredDeletePaths);
            Assert.True(File.Exists(Path.Combine(dstUnixMiryo, "miryo")));
            Assert.False(File.Exists(Path.Combine(dstUnixMiryo, "miryo-linux-x64")));
            Assert.True(File.Exists(Path.Combine(dstUnixMiryo, "miryo-update")));
            Assert.True(File.Exists(Path.Combine(dstUnixMiryo, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(dstUnixMiryo, "miryo.config")));
            Assert.False(File.Exists(Path.Combine(dstUnix, "miryo.config")));
            Assert.False(File.Exists(srcExe));
            Assert.False(File.Exists(srcUpdater));
            Assert.False(File.Exists(srcManifest));
            Assert.False(File.Exists(srcConfig));
            Assert.True(File.Exists(unrelatedFile));

            // Same-dir relocation with canonical name is a clean no-op.
            var sameRes = MiryoBootstrap.RelocateMiryo(dstUnixMiryo, dstUnix, currentExePath: Path.Combine(dstUnixMiryo, "miryo"), isWindowsOverride: false);
            Assert.False(sameRes.Moved);

            // Same-dir relocation with platform-suffixed name renames it in place to canonical 'miryo'.
            string inPlaceSuffixed = Path.Combine(dstUnixMiryo, "miryo-osx-arm64");
            File.WriteAllText(inPlaceSuffixed, "arm64-bin");
            var renameRes = MiryoBootstrap.RelocateMiryo(dstUnixMiryo, dstUnix, currentExePath: inPlaceSuffixed, isWindowsOverride: false);
            Assert.True(renameRes.Moved);
            Assert.Equal("arm64-bin", File.ReadAllText(Path.Combine(dstUnixMiryo, "miryo")));
            Assert.False(File.Exists(inPlaceSuffixed));

            // Windows-style relocation: normalizes miryo-win-x64.exe -> miryo.exe and defers deleting the running executable.
            string winExe = Path.Combine(winSrcDir, "miryo-win-x64.exe");
            string winConfig = Path.Combine(winSrcDir, "miryo.config");
            File.WriteAllText(winExe, "win-miryo");
            File.WriteAllText(winConfig, "[toolchain]\ndefault_version = \"0.3\"\n");

            var winRes = MiryoBootstrap.RelocateMiryo(winSrcDir, dstWin, currentExePath: winExe, isWindowsOverride: true);
            Assert.True(winRes.Moved);
            Assert.True(File.Exists(Path.Combine(dstWinMiryo, "miryo.exe")));
            Assert.False(File.Exists(Path.Combine(dstWinMiryo, "miryo-win-x64.exe")));
            Assert.True(File.Exists(Path.Combine(dstWinMiryo, "miryo.config")));
            Assert.False(File.Exists(Path.Combine(dstWin, "miryo.config")));
            Assert.False(File.Exists(winConfig));
            Assert.True(File.Exists(winExe));
            Assert.Single(winRes.DeferredDeletePaths);
            Assert.Equal(Path.GetFullPath(winExe), Path.GetFullPath(winRes.DeferredDeletePaths[0]));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoInit_Interactive_MovesMiryo_FetchesConfig_WritesManifestAndShims_AndUpdatesMiryoPath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-miryo-init-{Guid.NewGuid():N}");
        string repoRoot = Path.Combine(tempDir, "repo");
        string fakeHome = Path.Combine(tempDir, "home");
        string downloadDir = Path.Combine(tempDir, "downloads");
        string targetMiryoHome = Path.Combine(fakeHome, ".miryo");
        string targetMiryoBin = Path.Combine(targetMiryoHome, "miryo");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        string fakeExe = Path.Combine(downloadDir, "miryo-" + MiryoConfiguration.GetHostRid() + exeExt);

        Directory.CreateDirectory(Path.Combine(repoRoot, "miryo"));
        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(downloadDir);

        try
        {
            File.WriteAllText(fakeExe, "fake-miryo-bin");
            File.WriteAllText(Path.Combine(repoRoot, "miryo", "miryo-update" + exeExt), "updater-bin");
            string repoIndexJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "miryo-update", "kind": "tool", "version": "0.3.0", "layoutVersion": "0.3", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "miryo/miryo-update{{exeExt}}", "layout": "miryo" } } }
                  ],
                  "bundles": {}
                }
                """;
            File.WriteAllText(Path.Combine(repoRoot, "index.json"), repoIndexJson);

            string remoteConfig = $$"""
                [toolchain]
                default_version = "0.3"
                channel = "stable"

                [repositories]
                default_url = "{{repoRoot.Replace("\\", "\\\\")}}"
                """;

            using var httpClient = new HttpClient(new MockHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(remoteConfig, Encoding.UTF8, "text/plain")
                }));

            // Answers: (1) Move Miryo=y, (2) Miryo dir (Enter for default), (3) create Miryo dir [y/n]=Enter, (4) Miryo PATH=y
            string moveDirAnswer = OperatingSystem.IsWindows() ? targetMiryoHome : "";
            using var stdin = new StringReader($"y\n{moveDirAnswer}\n\ny\n");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var inv = new MiryoInvocation(
                "init",
                new Dictionary<string, string>(),
                ["--config-url=https://example.invalid/miryo.config", "--color=never"],
                "0.3",
                "never");

            int exit = MiryoCommandLine.ExecuteInit(
                inv,
                stdout,
                stderr,
                stdin: stdin,
                httpOverride: httpClient,
                homeDirOverride: fakeHome,
                currentExeOverride: fakeExe);

            Assert.Equal(0, exit);
            Assert.True(File.Exists(Path.Combine(targetMiryoBin, "miryo" + exeExt)));
            Assert.True(File.Exists(Path.Combine(targetMiryoBin, "miryo-update" + exeExt)));
            Assert.True(File.Exists(Path.Combine(targetMiryoBin, "manifest.json")));
            Assert.True(File.Exists(Path.Combine(targetMiryoBin, "miryo.config")));
            Assert.False(File.Exists(Path.Combine(targetMiryoHome, "miryo.config")));
            string shimsDir = Path.Combine(targetMiryoHome, "shims");
            string shimExt = OperatingSystem.IsWindows() ? ".cmd" : "";
            Assert.True(Directory.Exists(shimsDir));
            Assert.True(File.Exists(Path.Combine(shimsDir, "miryo" + shimExt)));
            Assert.True(File.Exists(Path.Combine(shimsDir, "miryo-update" + shimExt)));
            Assert.DoesNotContain(Directory.GetFileSystemEntries(shimsDir).Select(Path.GetFileName), n => n is "mahoc" or "mahoc.cmd" or "maho-server" or "maho-server.cmd" or "server-manager" or "server-manager.cmd");
            Assert.False(File.Exists(Path.Combine(downloadDir, "miryo.config")));

            string outText = stdout.ToString();
            int movePromptIdx = outText.IndexOf("Move Miryo from", StringComparison.Ordinal);
            int dirPromptIdx = outText.IndexOf("Miryo/Maho home directory", StringComparison.Ordinal);
            int envPromptIdx = outText.IndexOf("Add unified shims directory", StringComparison.Ordinal);
            Assert.True(movePromptIdx >= 0 && dirPromptIdx > movePromptIdx && envPromptIdx > dirPromptIdx);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void FirstRun_WithoutMiryoConfig_PromptsInitOnCommands_ButExemptsHelpAndVersion()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-firstrun-{Guid.NewGuid():N}");
        string fakeHome = Path.Combine(tempDir, "home");
        string downloadDir = Path.Combine(tempDir, "downloads");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        string fakeExe = Path.Combine(downloadDir, "miryo" + exeExt);
        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(downloadDir);
        File.WriteAllText(fakeExe, "bin");

        try
        {
            Assert.False(MiryoBootstrap.IsMiryoInitialized(downloadDir));

            // 1. --help does NOT prompt for init.
            using (var stdin = new StringReader(string.Empty))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = MiryoCommandLine.RunInternal(["--help"], stdout, stderr, stdin, httpOverride: null, fakeHome, fakeExe);
                Assert.Equal(0, exit);
                Assert.DoesNotContain("not initialized yet", stdout.ToString());
                Assert.Contains("init [options]", stdout.ToString());
            }

            // 2. --version does NOT prompt for init.
            using (var stdin = new StringReader(string.Empty))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = MiryoCommandLine.RunInternal(["--version"], stdout, stderr, stdin, httpOverride: null, fakeHome, fakeExe);
                Assert.Equal(0, exit);
                Assert.DoesNotContain("not initialized yet", stdout.ToString());
            }

            // 3. Normal command without miryo.config prompts to initialize; declining exits 0 cleanly.
            using (var stdin = new StringReader("n\n"))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                int exit = MiryoCommandLine.RunInternal(["sdk", "list", "--color=never"], stdout, stderr, stdin, httpOverride: null, fakeHome, fakeExe);
                Assert.Equal(0, exit);
                Assert.Contains("Miryo is not initialized yet", stdout.ToString());
                Assert.Contains("Initialization skipped", stdout.ToString());
                Assert.False(File.Exists(Path.Combine(downloadDir, "miryo.config")));
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExecuteCleanupMoved_DeletesFilesAfterPipeCloses()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string victim = Path.Combine(tempDir, "old-miryo.exe");
            File.WriteAllText(victim, "old");

            using var server = new System.IO.Pipes.AnonymousPipeServerStream(
                System.IO.Pipes.PipeDirection.Out,
                HandleInheritability.None);
            string handle = server.GetClientHandleAsString();
            var task = Task.Run(() => MiryoCommandLine.ExecuteCleanupMoved([$"--pipe-handle={handle}", $"--delete={victim}"]));
            server.Dispose();

            int exit = await task;
            Assert.Equal(0, exit);
            Assert.False(File.Exists(victim));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void PromptInstallDirectory_ValidatesNonExistentFileEmptyUnknownAndKnownLayouts()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-prompt-{Guid.NewGuid():N}");
        string existingFile = Path.Combine(tempDir, "not-a-dir");
        string unknownDir = Path.Combine(tempDir, ".maho-unknown");
        string knownSdkDir = Path.Combine(tempDir, ".maho-known");
        string knownMiryoDir = Path.Combine(tempDir, ".miryo-known");
        string emptyDir = Path.Combine(tempDir, "empty-dir");
        string newDir = Path.Combine(tempDir, "brand-new");

        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(unknownDir);
        Directory.CreateDirectory(Path.Combine(knownSdkDir, "tools"));
        Directory.CreateDirectory(Path.Combine(knownSdkDir, "compiler"));
        Directory.CreateDirectory(knownMiryoDir);
        Directory.CreateDirectory(emptyDir);
        File.WriteAllText(existingFile, "file");
        File.WriteAllText(Path.Combine(unknownDir, "notes.txt"), "random user file");
        File.WriteAllText(Path.Combine(knownMiryoDir, "miryo"), "bin");

        try
        {
            Assert.False(MiryoBootstrap.HasMahoSdkLayout(unknownDir));
            Assert.True(MiryoBootstrap.HasMahoSdkLayout(knownSdkDir));
            Assert.False(MiryoBootstrap.HasMiryoLayout(unknownDir));
            Assert.True(MiryoBootstrap.HasMiryoLayout(knownMiryoDir));

            // 1. Rejects file, warns on unknown layout (y retries), rejects creating newDir once, then accepts emptyDir directly.
            using (var reader = new StringReader($"{existingFile}\n{unknownDir}\ny\n{newDir}\nn\n{emptyDir}\n"))
            using (var writer = new StringWriter())
            {
                string? chosen = MiryoCommandLine.PromptInstallDirectory(
                    reader,
                    writer,
                    "Maho SDK installation directory",
                    emptyDir,
                    "Maho SDK",
                    MiryoBootstrap.HasMahoSdkLayout);

                Assert.Equal(Path.GetFullPath(emptyDir), chosen);
                string text = writer.ToString();
                Assert.Contains("is an existing file, not a directory", text);
                Assert.Contains("does not have a known Maho SDK layout", text);
                Assert.Contains("Enter a different path instead? [y/n] (default: y):", text);
                Assert.Contains("A new directory will be created at this path. Continue? [y/n] (default: y):", text);
                Assert.Contains($"Selected: {Path.GetFullPath(emptyDir)}", text);
            }

            // 2. Unknown layout: answering 'n' to choosing another path accepts overwriting.
            using (var reader = new StringReader($"{unknownDir}\nn\n"))
            using (var writer = new StringWriter())
            {
                string? chosen = MiryoCommandLine.PromptInstallDirectory(
                    reader,
                    writer,
                    "Miryo installation directory",
                    unknownDir,
                    "Miryo",
                    MiryoBootstrap.HasMiryoLayout);
                Assert.Equal(Path.GetFullPath(unknownDir), chosen);
            }

            // 3. Known layout: accepted automatically with no overwrite confirmation prompt (versioned side-by-side/update).
            using (var reader = new StringReader($"{knownSdkDir}\n"))
            using (var writer = new StringWriter())
            {
                string? chosen = MiryoCommandLine.PromptInstallDirectory(
                    reader,
                    writer,
                    "Maho SDK installation directory",
                    knownSdkDir,
                    "Maho SDK",
                    MiryoBootstrap.HasMahoSdkLayout);
                Assert.Equal(Path.GetFullPath(knownSdkDir), chosen);
                Assert.DoesNotContain("Overwrite/update", writer.ToString());
            }

            // 4. EOF exits cleanly without looping.
            using (var reader = new StringReader(string.Empty))
            using (var writer = new StringWriter())
            {
                string? chosen = MiryoCommandLine.PromptInstallDirectory(
                    reader,
                    writer,
                    "Maho SDK installation directory",
                    newDir,
                    "Maho SDK",
                    MiryoBootstrap.HasMahoSdkLayout);
                Assert.Null(chosen);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void ConfigRefresh_PreservesExistingToolchainRoot()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string cfgPath = Path.Combine(tempDir, "miryo.config");
            File.WriteAllText(cfgPath, "[toolchain]\ntoolchain_root = \"/my/custom/sdk\"\n");

            using var httpClient = new HttpClient(new MockHttpHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[toolchain]\ndefault_version = \"0.3\"\n[repositories]\ndefault_url = \"https://example.invalid/releases\"\n", Encoding.UTF8, "text/plain")
                }));

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var inv = new MiryoInvocation("config", new Dictionary<string, string>(), ["refresh", "--config-url=https://example.invalid/miryo.config", $"--config={cfgPath}", "--color=never"], "0.2", "never");

            int exit = MiryoCommandLine.ExecuteConfig(inv, stdout, stderr, httpClient);
            Assert.Equal(0, exit);

            string text = File.ReadAllText(cfgPath);
            Assert.Contains("default_version = \"0.3\"", text);
            Assert.Contains("toolchain_root = \"/my/custom/sdk\"", text);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void PathComparison_IsCaseSensitiveOrdinal()
    {
        Assert.False(StringComparer.Ordinal.Equals("/tmp/Foo.mh", "/tmp/foo.mh"));
        Assert.NotEqual(0, StringComparer.Ordinal.Compare("/tmp/Foo.mh", "/tmp/foo.mh"));
    }

    [Fact]
    public void SdkInstall_HandlesForeignServerManifest_AndDoesNotLeavePartialInstallOnFailure()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-rollback-{Guid.NewGuid():N}");
        string repoDir = Path.Combine(tempDir, "repo");
        string okDest = Path.Combine(tempDir, "ok-sdk");
        string failDest = Path.Combine(tempDir, "fail-sdk");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "compiler", "v0.2"));
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "server"));
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "tools", "v0.2"));

        try
        {
            // Simulate the exact colliding server-manager manifest that previously triggered ArgumentNullException ('source')
            File.WriteAllText(Path.Combine(repoDir, "maho", "compiler", "v0.2", "Maho.dll"), "dll");
            File.WriteAllText(Path.Combine(repoDir, "maho", "tools", "v0.2", "mahoc" + exeExt), "bin");
            File.WriteAllText(Path.Combine(repoDir, "maho", "server", "server-manager" + exeExt), "sm");
            File.WriteAllText(Path.Combine(repoDir, "maho", "server", "manifest.json"),
                "{\"id\":\"server-manager\",\"version\":\"0.2.0\",\"layoutVersion\":\"0.2\",\"executable\":\"server-manager\"}");

            string indexJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "maho-compiler", "kind": "compiler", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/compiler/v0.2", "layout": "maho/compiler/v0.2" } } },
                    { "id": "mahoc", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/tools/v0.2", "layout": "maho/tools/v0.2" } } },
                    { "id": "server-manager", "kind": "server", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/server", "layout": "maho/server" } } },
                    { "id": "broken-tool", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/does-not-exist", "layout": "maho/tools/v0.2" } } }
                  ],
                  "bundles": {
                    "ok": ["maho-compiler", "mahoc", "server-manager"],
                    "broken": ["maho-compiler", "broken-tool"]
                  }
                }
                """;
            File.WriteAllText(Path.Combine(repoDir, "index.json"), indexJson);

            var repo = new ToolchainRepository();

            // 1. Foreign server/manifest.json no longer crashes and records both tool & compiler versions
            var okRes = repo.Install(new ToolchainInstallRequest("ok", repoDir, okDest, FlatSdkLayout: true));
            Assert.True(okRes.Success, okRes.ErrorMessage);
            var rootManifest = ToolchainRootManifest.Load(Path.Combine(okDest, "server", "manifest.json"));
            Assert.Contains("0.2", rootManifest.InstalledTools);
            Assert.Contains("0.2", rootManifest.InstalledCompilers);

            // 2. Failure on second component leaves failDest completely uncreated (no half-installed SDK)
            var failRes = repo.Install(new ToolchainInstallRequest("broken", repoDir, failDest, FlatSdkLayout: true));
            Assert.False(failRes.Success);
            Assert.False(Directory.Exists(failDest));
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void SdkUninstall_Cleanup_RemovesKnownFilesAndEmptyDirs_PreservesUnrelatedFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-uninst-clean-{Guid.NewGuid():N}");
        string miryoHome = Path.Combine(tempDir, ".miryo");
        string miryoBinDir = Path.Combine(miryoHome, "miryo");
        string mahoDir = Path.Combine(miryoHome, "maho");
        string shimsDir = Path.Combine(miryoHome, "shims");
        string eishoDir = Path.Combine(tempDir, ".eisho");
        string sdkWithExtra = Path.Combine(tempDir, ".maho-extra");
        string winMiryoHome = Path.Combine(tempDir, "win-miryo");
        string winMiryoBin = Path.Combine(winMiryoHome, "miryo");
        string fakeHome = Path.Combine(tempDir, "home");

        Directory.CreateDirectory(Path.Combine(mahoDir, "tools", "v0.3"));
        Directory.CreateDirectory(Path.Combine(mahoDir, "compiler", "v0.3"));
        Directory.CreateDirectory(Path.Combine(mahoDir, "server"));
        Directory.CreateDirectory(shimsDir);
        Directory.CreateDirectory(miryoBinDir);
        Directory.CreateDirectory(Path.Combine(eishoDir, "tools", "v0.1"));
        Directory.CreateDirectory(Path.Combine(eishoDir, "codec", "v0.1"));
        Directory.CreateDirectory(Path.Combine(eishoDir, "shims"));
        Directory.CreateDirectory(Path.Combine(sdkWithExtra, "tools", "v0.3"));
        Directory.CreateDirectory(winMiryoBin);
        Directory.CreateDirectory(fakeHome);

        try
        {
            string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
            string fakeMiryoExe = Path.Combine(miryoBinDir, "miryo" + exeExt);
            string cfgPath = Path.Combine(miryoBinDir, "miryo.config");
            File.WriteAllText(Path.Combine(mahoDir, "tools", "v0.3", "mahoc"), "bin");
            File.WriteAllText(Path.Combine(mahoDir, "compiler", "v0.3", "Maho.dll"), "dll");
            File.WriteAllText(Path.Combine(mahoDir, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(shimsDir, "mahoc"), "shim");
            File.WriteAllText(Path.Combine(shimsDir, "miryo"), "shim");
            File.WriteAllText(Path.Combine(eishoDir, "tools", "v0.1", "eil2llvmir"), "bin");
            File.WriteAllText(Path.Combine(eishoDir, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(sdkWithExtra, "tools", "v0.3", "mahoc"), "bin");
            File.WriteAllText(Path.Combine(sdkWithExtra, "keep.txt"), "user file");
            File.WriteAllText(fakeMiryoExe, "miryo-bin");
            File.WriteAllText(cfgPath, $"[toolchain]\ntoolchain_root = \"{mahoDir.Replace("\\", "\\\\")}\"\neisho_root = \"{eishoDir.Replace("\\", "\\\\")}\"\n");

            // 1. SDK dir with unrelated file keeps the unrelated file and directory.
            var extraRes = MiryoBootstrap.CleanupSdkDirectory(sdkWithExtra);
            Assert.False(extraRes.RemovedDirectory);
            Assert.False(Directory.Exists(Path.Combine(sdkWithExtra, "tools")));
            Assert.True(File.Exists(Path.Combine(sdkWithExtra, "keep.txt")));

            // 2. Windows Miryo cleanup defers locked running executable while removing config.
            string winExe = Path.Combine(winMiryoBin, "miryo.exe");
            File.WriteAllText(winExe, "exe");
            File.WriteAllText(Path.Combine(winMiryoBin, "miryo.config"), "cfg");
            File.WriteAllText(Path.Combine(winMiryoBin, "keep.txt"), "keep");
            var winRes = MiryoBootstrap.CleanupMiryoDirectory(winMiryoBin, currentExePath: winExe, isWindowsOverride: true);
            Assert.False(winRes.RemovedDirectory);
            Assert.Single(winRes.DeferredDeletePaths);
            Assert.False(File.Exists(Path.Combine(winMiryoBin, "miryo.config")));
            Assert.True(File.Exists(Path.Combine(winMiryoBin, "keep.txt")));

            // 3. '--cleanup-all' is no longer accepted on 'miryo sdk uninstall'.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var badInv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["uninstall", "--cleanup-all", $"--config={cfgPath}", "--color=never"], "0.3", "never");
                Assert.Equal(1, MiryoCommandLine.ExecuteSdk(badInv, new LocalToolchainManager(), stdout, stderr, homeDirOverride: fakeHome, currentExeOverride: fakeMiryoExe));
                Assert.Contains("unknown option '--cleanup-all'", stderr.ToString());
            }

            // 4. '--cleanup' removes maho/ and maho shims while leaving miryo/, miryo shim, and eisho/ intact.
            EnvironmentUpdater.ConfigureMiryoEnvironment(miryoHome, remove: false, homeDirOverride: fakeHome, shellOverride: "/bin/bash", isWindowsOverride: false);
            EnvironmentUpdater.ConfigureEishoEnvironment(eishoDir, remove: false, homeDirOverride: fakeHome, shellOverride: "/bin/bash", isWindowsOverride: false);
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var mahoOnlyInv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["uninstall", "--cleanup", $"--config={cfgPath}", "--color=never"], "0.3", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteSdk(mahoOnlyInv, new LocalToolchainManager(), stdout, stderr, homeDirOverride: fakeHome, currentExeOverride: fakeMiryoExe));
                Assert.False(Directory.Exists(mahoDir));
                Assert.False(File.Exists(Path.Combine(shimsDir, "mahoc")));
                Assert.True(File.Exists(Path.Combine(shimsDir, "miryo")));
                Assert.True(File.Exists(fakeMiryoExe));
                Assert.True(Directory.Exists(eishoDir));
                Assert.Contains("Removed Maho frontend directory", stdout.ToString());
            }

            // 5. Top-level 'miryo uninstall' always removes nested maho/ without asking; prompts for:
            //    (1) MIRYO_HOME env, (2) Eisho (with warning), (3) EISHO_HOME env (only if Eisho selected), (4) destructive confirm.
            Directory.CreateDirectory(Path.Combine(mahoDir, "tools", "v0.3"));
            using (var stdin = new StringReader("y\ny\ny\nn\n"))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var cancelInv = new MiryoInvocation("uninstall", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.3", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUninstall(cancelInv, new LocalToolchainManager(), stdout, stderr, stdin: stdin, homeDirOverride: fakeHome, currentExeOverride: fakeMiryoExe));
                Assert.True(Directory.Exists(mahoDir));
                Assert.True(Directory.Exists(eishoDir));
                Assert.True(Directory.Exists(miryoHome));
                string cancelOut = stdout.ToString();
                Assert.DoesNotContain("Purge installed Maho frontend directory", cancelOut);
                Assert.Contains("Existing applications and toolchains that depend on Eisho will stop working", cancelOut);
                Assert.Contains("Uninstall cancelled.", cancelOut);
            }

            // Keeping Eisho (answer 'n') still removes nested maho/ and miryo/ without asking about EISHO_HOME.
            using (var stdin = new StringReader("y\nn\n\n"))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var keepEishoInv = new MiryoInvocation("uninstall", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.3", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUninstall(keepEishoInv, new LocalToolchainManager(), stdout, stderr, stdin: stdin, homeDirOverride: fakeHome, currentExeOverride: fakeMiryoExe));
                Assert.False(Directory.Exists(mahoDir));
                Assert.True(Directory.Exists(eishoDir));
                if (!OperatingSystem.IsWindows())
                    Assert.False(Directory.Exists(miryoHome));
                string keepOut = stdout.ToString();
                Assert.DoesNotContain("Purge installed Maho frontend directory", keepOut);
                Assert.DoesNotContain("Clean up EISHO_HOME", keepOut);
                Assert.Contains("Existing applications and toolchains that depend on Eisho will stop working", keepOut);
            }

            // Recreate and verify full removal including Eisho (answers: MIRYO_HOME=y, Eisho=y, EISHO_HOME=y, confirm=Enter).
            Directory.CreateDirectory(Path.Combine(mahoDir, "tools", "v0.3"));
            Directory.CreateDirectory(miryoBinDir);
            File.WriteAllText(fakeMiryoExe, "miryo-bin");
            File.WriteAllText(cfgPath, $"[toolchain]\ntoolchain_root = \"{mahoDir.Replace("\\", "\\\\")}\"\neisho_root = \"{eishoDir.Replace("\\", "\\\\")}\"\n");
            using (var stdin = new StringReader("y\ny\ny\n\n"))
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation(
                    "uninstall",
                    new Dictionary<string, string>(),
                    [$"--config={cfgPath}", "--color=never"],
                    "0.3",
                    "never");

                int exit = MiryoCommandLine.ExecuteUninstall(
                    inv,
                    new LocalToolchainManager(),
                    stdout,
                    stderr,
                    stdin: stdin,
                    homeDirOverride: fakeHome,
                    currentExeOverride: fakeMiryoExe);

                Assert.Equal(0, exit);
                Assert.False(Directory.Exists(mahoDir));
                Assert.False(Directory.Exists(eishoDir));
                if (!OperatingSystem.IsWindows())
                    Assert.False(Directory.Exists(miryoHome));

                string outText = stdout.ToString();
                int miryoEnvIdx = outText.IndexOf("Clean up MIRYO_HOME", StringComparison.Ordinal);
                int eishoWarnIdx = outText.IndexOf("Existing applications and toolchains that depend on Eisho will stop working", StringComparison.Ordinal);
                int eishoPurgeIdx = outText.IndexOf("Remove independent Eisho runtime directory", StringComparison.Ordinal);
                int eishoEnvIdx = outText.IndexOf("Clean up EISHO_HOME", StringComparison.Ordinal);
                int confirmIdx = outText.IndexOf("This command is destructive and will remove Miryo, Maho, and Eisho", StringComparison.Ordinal);
                Assert.True(miryoEnvIdx >= 0 && eishoWarnIdx > miryoEnvIdx && eishoPurgeIdx > eishoWarnIdx && eishoEnvIdx > eishoPurgeIdx && confirmIdx > eishoEnvIdx);
            }

            // 6. On Unix, relative symlink shims (including ones that dangle once maho/tools is deleted) must all be removed.
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(Path.Combine(mahoDir, "tools", "v0.3"));
                Directory.CreateDirectory(Path.Combine(mahoDir, "server"));
                Directory.CreateDirectory(miryoBinDir);
                Directory.CreateDirectory(shimsDir);
                File.WriteAllText(Path.Combine(mahoDir, "tools", "v0.3", "mahoc"), "bin");
                File.WriteAllText(Path.Combine(mahoDir, "tools", "v0.3", "maho-server"), "bin");
                File.WriteAllText(Path.Combine(mahoDir, "server", "server-manager"), "bin");
                File.WriteAllText(fakeMiryoExe, "miryo-bin");
                File.WriteAllText(Path.Combine(miryoBinDir, "miryo-update"), "upd");
                File.WriteAllText(Path.Combine(miryoBinDir, "manifest.json"), "{}");
                File.WriteAllText(cfgPath, $"[toolchain]\ntoolchain_root = \"{mahoDir.Replace("\\", "\\\\")}\"\n");

                File.CreateSymbolicLink(Path.Combine(shimsDir, "mahoc"), "../maho/tools/v0.3/mahoc");
                File.CreateSymbolicLink(Path.Combine(shimsDir, "maho-server"), "../maho/tools/v0.3/maho-server");
                File.CreateSymbolicLink(Path.Combine(shimsDir, "server-manager"), "../maho/server/server-manager");
                File.CreateSymbolicLink(Path.Combine(shimsDir, "miryo"), "../miryo/miryo");
                File.CreateSymbolicLink(Path.Combine(shimsDir, "miryo-update"), "../miryo/miryo-update");

                using var stdin = new StringReader("y\n\n");
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var inv = new MiryoInvocation("uninstall", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.3", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUninstall(inv, new LocalToolchainManager(), stdout, stderr, stdin: stdin, homeDirOverride: fakeHome, currentExeOverride: fakeMiryoExe));
                Assert.False(Directory.Exists(shimsDir));
                Assert.False(Directory.Exists(mahoDir));
                Assert.False(Directory.Exists(miryoBinDir));
                Assert.False(Directory.Exists(miryoHome));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    private sealed class RecordingRepository : IToolchainRepository
    {
        public List<string?> RequestedVersions { get; } = [];
        public List<(string Component, string? Version)> Requests { get; } = [];

        public IReadOnlyList<RepositoryPackageSummary> ListAvailable(string sourceUrlOrPath, string? requestedVersion = null) => [];

        public IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion = null) => [];

        public ToolchainInstallResult Install(ToolchainInstallRequest request, TextWriter? log = null)
        {
            RequestedVersions.Add(request.RequestedVersion);
            Requests.Add((request.ComponentOrBundle, request.RequestedVersion));
            string ver = request.RequestedVersion ?? "0.0";
            return new ToolchainInstallResult(true, ver, ver, [request.ComponentOrBundle]);
        }
    }

    [Fact]
    public void SdkVersionAll_UpdatesAndUninstallsEveryInstalledVersion_AndRejectsInvalidCombinations()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-ver-all-{Guid.NewGuid():N}");
        string sdkDir = Path.Combine(tempDir, "sdk");
        string cfgPath = Path.Combine(tempDir, "miryo.config");
        Directory.CreateDirectory(Path.Combine(sdkDir, "tools", "v0.1"));
        Directory.CreateDirectory(Path.Combine(sdkDir, "tools", "v0.2"));
        Directory.CreateDirectory(Path.Combine(sdkDir, "compiler", "v0.1"));
        Directory.CreateDirectory(Path.Combine(sdkDir, "compiler", "v0.3"));
        File.WriteAllText(cfgPath, $"[toolchain]\ntoolchain_root = \"{sdkDir.Replace("\\", "\\\\")}\"\n[repositories]\ndefault_url = \"https://example.invalid/releases\"\n");

        try
        {
            // 1. Rejects combining --version and --version-all
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["update", "--version=0.2", "--version-all", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(1, MiryoCommandLine.ExecuteSdk(inv, new LocalToolchainManager(), stdout, stderr));
                Assert.Contains("cannot combine", stderr.ToString());
            }

            // 2. Rejects --version-all on unsupported subcommands
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["list", "--version-all", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(1, MiryoCommandLine.ExecuteSdk(inv, new LocalToolchainManager(), stdout, stderr));
                Assert.Contains("only supported with", stderr.ToString());
            }

            // 3. update --version-all iterates every distinct version across tools/ and compiler/ (plus ensures miryo-update).
            var recorder = new RecordingRepository();
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["update", "sdk", "--version-all", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteSdk(inv, new LocalToolchainManager(), stdout, stderr, repository: recorder));
                Assert.Equal(["0.1", "0.2", "0.3"], recorder.Requests.Where(r => r.Component == "sdk").Select(r => r.Version));
            }

            // 4. uninstall all --version-all deletes every version across tools/ and compiler/
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["uninstall", "all", "--version-all", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteSdk(inv, new LocalToolchainManager(), stdout, stderr));
                Assert.False(Directory.Exists(Path.Combine(sdkDir, "tools", "v0.1")));
                Assert.False(Directory.Exists(Path.Combine(sdkDir, "tools", "v0.2")));
                Assert.False(Directory.Exists(Path.Combine(sdkDir, "compiler", "v0.1")));
                Assert.False(Directory.Exists(Path.Combine(sdkDir, "compiler", "v0.3")));
                Assert.Contains("Uninstalled SDK v0.1", stdout.ToString());
                Assert.Contains("Uninstalled SDK v0.2", stdout.ToString());
                Assert.Contains("Uninstalled SDK v0.3", stdout.ToString());
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("0.3.0", "0.2.0", true)]
    [InlineData("v0.2.1", "0.2.0", true)]
    [InlineData("0.2.0", "0.2.0-alpha", true)]
    [InlineData("0.2.0-beta", "0.2.0-alpha", true)]
    [InlineData("0.2.0-alpha", "0.2.0-alpha", false)]
    [InlineData("0.2.0-alpha", "0.2.0", false)]
    [InlineData("0.1.9", "0.2.0", false)]
    [InlineData("0.2.0+build1", "0.2.0", false)]
    [InlineData("0.2.0-alpha.10", "0.2.0-alpha.2", true)]
    [InlineData("0.2.0-alpha.2", "0.2.0-alpha.10", false)]
    [InlineData("0.2.0-beta.1", "0.2.0-alpha.9", true)]
    [InlineData("0.2.0", "0.2.0-beta.5", true)]
    public void IsNewerVersion_HandlesSemVerAndPrerelease(string candidate, string current, bool expected)
    {
        Assert.Equal(expected, MiryoBootstrap.IsNewerVersion(candidate, current));
    }

    [Fact]
    public void EnsureMiryoUpdaterInstalled_And_UpdateHints_WorkAcrossConfigRefreshAndMiryoUpdate()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-updater-{Guid.NewGuid():N}");
        string repoRoot = Path.Combine(tempDir, "repo");
        string miryoHome = Path.Combine(tempDir, ".miryo");
        string miryoDir = Path.Combine(miryoHome, "miryo");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        Directory.CreateDirectory(Path.Combine(repoRoot, "miryo"));
        Directory.CreateDirectory(miryoDir);

        try
        {
            // 1. miryo-update installs into ~/.miryo/miryo/.
            File.WriteAllText(Path.Combine(repoRoot, "miryo", "miryo-update" + exeExt), "updater-bin");
            string idxJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "miryo-update", "kind": "tool", "version": "0.3.0", "layoutVersion": "0.3", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "miryo/miryo-update{{exeExt}}", "layout": "miryo" } } }
                  ],
                  "bundles": {}
                }
                """;
            File.WriteAllText(Path.Combine(repoRoot, "index.json"), idxJson);

            string localCfg = $"[toolchain]\ndefault_version = \"0.3\"\n[repositories]\ndefault_url = \"{repoRoot.Replace("\\", "\\\\")}\"\n";
            string cfgPath = Path.Combine(miryoDir, "miryo.config");
            File.WriteAllText(cfgPath, localCfg);
            var parsedLocalCfg = MiryoConfiguration.Load(cfgPath);

            Assert.True(MiryoBootstrap.EnsureMiryoUpdaterInstalled(miryoHome, parsedLocalCfg, new ToolchainRepository()));
            Assert.True(File.Exists(Path.Combine(miryoDir, "miryo-update" + exeExt)));

            // 2. Mock GitHub releases/latest returning v99.0.0 -> config refresh emits update hint.
            string ghConfig = "[toolchain]\ndefault_version = \"99.0\"\n[repositories]\ndefault_url = \"https://github.com/Luserus/maho/releases\"\n";
            using var newerHttp = new HttpClient(new MockHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("api.github.com/repos/Luserus/maho/releases/latest", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"tag_name\":\"v99.0.0\"}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ghConfig, Encoding.UTF8, "text/plain") };
            }));

            var recorder = new RecordingRepository();
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("config", new Dictionary<string, string>(), ["refresh", "--config-url=https://example.invalid/miryo.config", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteConfig(inv, stdout, stderr, newerHttp, recorder, miryoDir));
                Assert.Contains("hint: A newer version (v99.0.0) is available", stdout.ToString());
                Assert.Contains("miryo update", stdout.ToString());
            }

            // 3. 'miryo update' without --from checks configured GitHub repo: up to date skips Install.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("update", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "99.0", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUpdate(inv, new LocalToolchainManager(), stdout, stderr, recorder, newerHttp, miryoDir, currentVersionOverride: "99.0.0"));
                Assert.Contains("miryo is up to date (version 99.0.0)", stdout.ToString());
                Assert.Empty(recorder.RequestedVersions);
            }

            // 4. 'miryo update' without --from triggers Install when latest release is newer.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("update", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUpdate(inv, new LocalToolchainManager(), stdout, stderr, recorder, newerHttp, miryoDir, currentVersionOverride: "0.2.0"));
                Assert.Single(recorder.RequestedVersions);
                Assert.Contains("miryo updated", stdout.ToString());
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData("v0.2.0", false, ReleaseChannel.Stable, true)]
    [InlineData("v0.2.0-beta.1", true, ReleaseChannel.Stable, false)]
    [InlineData("v0.2.0-alpha.1", true, ReleaseChannel.Stable, false)]
    [InlineData("v0.2.0", false, ReleaseChannel.Beta, true)]
    [InlineData("v0.2.0-beta.1", true, ReleaseChannel.Beta, true)]
    [InlineData("v0.2.0-alpha.1", true, ReleaseChannel.Beta, false)]
    [InlineData("v0.2.0", false, ReleaseChannel.Alpha, true)]
    [InlineData("v0.2.0-beta.1", true, ReleaseChannel.Alpha, true)]
    [InlineData("v0.2.0-alpha.1", true, ReleaseChannel.Alpha, true)]
    [InlineData("v0.2.0-rc.1", true, ReleaseChannel.Alpha, false)]
    public void MatchesChannel_EnforcesCumulativeSemVerRules(string tag, bool isPrerelease, ReleaseChannel channel, bool expected)
    {
        Assert.Equal(expected, MiryoBootstrap.MatchesChannel(tag, isPrerelease, channel));
    }

    [Fact]
    public void PreReleaseChannels_ResolveGitHubReleases_FetchConfig_AndPersistViaConfigCommand()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-channels-{Guid.NewGuid():N}");
        string miryoDir = Path.Combine(tempDir, ".miryo");
        string cfgPath = Path.Combine(miryoDir, "miryo.config");
        string fakeHome = Path.Combine(tempDir, "home");
        string fakeExe = Path.Combine(miryoDir, "miryo" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Directory.CreateDirectory(miryoDir);
        Directory.CreateDirectory(fakeHome);
        File.WriteAllText(fakeExe, "bin");

        string releasesJson = """
            [
              {
                "tag_name": "v0.4.0-alpha.1",
                "draft": true,
                "prerelease": true,
                "assets": [{ "name": "miryo.config", "browser_download_url": "https://example.invalid/draft/miryo.config" }]
              },
              {
                "tag_name": "v0.3.0-alpha.2",
                "draft": false,
                "prerelease": true,
                "assets": [{ "name": "miryo.config", "browser_download_url": "https://example.invalid/alpha2/miryo.config" }]
              },
              {
                "tag_name": "v0.3.0-alpha.10",
                "draft": false,
                "prerelease": true,
                "assets": [{ "name": "miryo.config", "browser_download_url": "https://example.invalid/alpha10/miryo.config" }]
              },
              {
                "tag_name": "v0.2.1-beta.1",
                "draft": false,
                "prerelease": true,
                "assets": [{ "name": "miryo.config", "browser_download_url": "https://example.invalid/beta1/miryo.config" }]
              },
              {
                "tag_name": "v0.2.0",
                "draft": false,
                "prerelease": false,
                "assets": [{ "name": "miryo.config", "browser_download_url": "https://example.invalid/stable/miryo.config" }]
              }
            ]
            """;

        string alphaCfg = "[toolchain]\ndefault_version = \"0.3\"\nchannel = \"stable\"\n[repositories]\ndefault_url = \"https://github.com/Luserus/maho/releases\"\n";

        using var http = new HttpClient(new MockHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/releases?per_page=30", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releasesJson, Encoding.UTF8, "application/json") };
            if (url.Contains("/releases/latest/download/miryo.config", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("/alpha10/miryo.config", StringComparison.Ordinal) || url.Contains("/beta1/miryo.config", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(alphaCfg, Encoding.UTF8, "text/plain") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        try
        {
            // 1. Draft skipped; numeric prerelease ordering picks alpha.10 > alpha.2; beta picks beta.1 > stable 0.2.0.
            var bestAlpha = MiryoBootstrap.ResolveLatestGitHubRelease("Luserus", "maho", ReleaseChannel.Alpha, http);
            var bestBeta = MiryoBootstrap.ResolveLatestGitHubRelease("Luserus", "maho", ReleaseChannel.Beta, http);
            Assert.Equal("v0.3.0-alpha.10", bestAlpha?.TagName);
            Assert.Equal("v0.2.1-beta.1", bestBeta?.TagName);

            // 2. Stable 404 stays strictly stable and hints --channel=beta / --channel=alpha.
            string? prevEnv = Environment.GetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, null);
                var ex = Assert.Throws<InvalidOperationException>(() => MiryoBootstrap.FetchConfig(null, http, ReleaseChannel.Stable));
                Assert.Contains("--channel=beta", ex.Message);
                Assert.Contains("--channel=alpha", ex.Message);

                // 3. Alpha channel fetches miryo.config from v0.3.0-alpha.10 asset URL.
                var (_, _, srcUrl) = MiryoBootstrap.FetchConfig(null, http, ReleaseChannel.Alpha);
                Assert.Equal("https://example.invalid/alpha10/miryo.config", srcUrl);
            }
            finally
            {
                Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, prevEnv);
            }

            // 4. Help text: 'miryo -h' lists only 'config <subcommand>'; 'miryo config -h' lists 'refresh' and 'channel'.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                Assert.Equal(0, MiryoCommandLine.RunInternal(["-h"], stdout, stderr, new StringReader(""), http, fakeHome, fakeExe));
                string mainHelp = stdout.ToString();
                Assert.Contains("config <subcommand>", mainHelp);
                Assert.DoesNotContain("config refresh", mainHelp);
            }
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("config", new Dictionary<string, string>(), ["-h"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteConfig(inv, stdout, stderr, http, miryoDirOverride: miryoDir));
                string cfgHelp = stdout.ToString();
                Assert.Contains("refresh", cfgHelp);
                Assert.Contains("channel [stable|beta|alpha]", cfgHelp);
            }

            // 5. 'miryo init --channel alpha -y --no-modify-path' persists channel = "alpha" and prints alpha hint when newer.
            var recorder = new RecordingRepository();
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("init", new Dictionary<string, string>(), ["--channel=alpha", $"--config={cfgPath}", "--no-modify-path", "-y", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteInit(inv, stdout, stderr, recorder, new StringReader(""), http, fakeHome, fakeExe));
                Assert.Contains("channel = \"alpha\"", File.ReadAllText(cfgPath));
            }

            // 6. 'miryo config channel' reads/updates persisted channel and rejects invalid names.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var getInv = new MiryoInvocation("config", new Dictionary<string, string>(), ["channel", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteConfig(getInv, stdout, stderr, http, recorder, miryoDir));
                Assert.Equal("alpha", stdout.ToString().Trim());
            }
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var setInv = new MiryoInvocation("config", new Dictionary<string, string>(), ["channel", "beta", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteConfig(setInv, stdout, stderr, http, recorder, miryoDir));
                Assert.Contains("channel = \"beta\"", File.ReadAllText(cfgPath));
            }
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var badInv = new MiryoInvocation("config", new Dictionary<string, string>(), ["channel", "nightly", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(1, MiryoCommandLine.ExecuteConfig(badInv, stdout, stderr, http, recorder, miryoDir));
                Assert.Contains("Expected 'stable', 'beta', or 'alpha'", stderr.ToString());
            }

            // 7. 'miryo update' honors persisted beta channel (checks v0.2.1-beta.1).
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var updInv = new MiryoInvocation("update", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUpdate(updInv, new LocalToolchainManager(), stdout, stderr, recorder, http, miryoDir, currentVersionOverride: "0.2.1-beta.1"));
                Assert.Contains("miryo is up to date", stdout.ToString());
            }
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var updInv = new MiryoInvocation("update", new Dictionary<string, string>(), [$"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(0, MiryoCommandLine.ExecuteUpdate(updInv, new LocalToolchainManager(), stdout, stderr, recorder, http, miryoDir, currentVersionOverride: "0.2.0"));
                Assert.Contains("miryo updated", stdout.ToString());
            }

            // 8. 'miryo sdk doctor' prints Release channel.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var docInv = new MiryoInvocation("sdk", new Dictionary<string, string>(), ["doctor", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                MiryoCommandLine.ExecuteSdk(docInv, new LocalToolchainManager(), stdout, stderr, recorder, httpOverride: http, homeDirOverride: fakeHome, currentExeOverride: fakeExe);
                Assert.Contains("Release channel:    beta", stdout.ToString());
            }

            // 9. 'miryo update --channel bogus' fails cleanly.
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var badUpd = new MiryoInvocation("update", new Dictionary<string, string>(), ["--channel=bogus", $"--config={cfgPath}", "--color=never"], "0.2", "never");
                Assert.Equal(1, MiryoCommandLine.ExecuteUpdate(badUpd, new LocalToolchainManager(), stdout, stderr, recorder, http, miryoDir));
                Assert.Contains("invalid channel 'bogus'", stderr.ToString());
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void MiryoInit_DoesNotMoveOnFailedFetch_AndSkipsMovePromptWhenAlreadyInCanonicalDir()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-init-guard-{Guid.NewGuid():N}");
        string fakeHome = Path.Combine(tempDir, "home");
        string downloadDir = Path.Combine(tempDir, "downloads");
        string canonicalMiryoDir = OperatingSystem.IsWindows()
            ? MiryoBootstrap.GetDefaultMiryoDirectory()
            : Path.Combine(fakeHome, ".miryo");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        string dlExe = Path.Combine(downloadDir, "miryo" + exeExt);

        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(downloadDir);
        File.WriteAllText(dlExe, "bin");

        string? prevEnv = Environment.GetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, null);

            // 1. Failed fetch (404) does NOT prompt/move the executable out of downloads.
            using var failHttp = new HttpClient(new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var inv = new MiryoInvocation("init", new Dictionary<string, string>(), ["--color=never"], "0.2", "never");
                int exit = MiryoCommandLine.ExecuteInit(inv, stdout, stderr, stdin: new StringReader("y\n\n\n"), httpOverride: failHttp, homeDirOverride: fakeHome, currentExeOverride: dlExe);
                Assert.Equal(1, exit);
                Assert.True(File.Exists(dlExe));
                Assert.DoesNotContain("Moved Miryo to", stdout.ToString());
            }

            // 2. Extracted release archive dir (miryo + miryo-update + manifest.json, NO miryo.config) is NOT yet installed.
            File.WriteAllText(Path.Combine(downloadDir, "miryo-update" + exeExt), "upd");
            File.WriteAllText(Path.Combine(downloadDir, "manifest.json"), "{}");
            Assert.False(MiryoBootstrap.IsAlreadyInValidMiryoLocation(downloadDir, fakeHome));
            Assert.True(MiryoBootstrap.IsAlreadyInValidMiryoLocation(canonicalMiryoDir, fakeHome));

            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(canonicalMiryoDir);
                string installedExe = Path.Combine(canonicalMiryoDir, "miryo");
                File.WriteAllText(installedExe, "bin");

                using var okHttp = new HttpClient(new MockHttpHandler(_ =>
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("[toolchain]\ndefault_version = \"0.2\"\n", Encoding.UTF8, "text/plain")
                    }));
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var inv = new MiryoInvocation("init", new Dictionary<string, string>(), ["--no-modify-path", "--color=never"], "0.2", "never");
                int exit = MiryoCommandLine.ExecuteInit(inv, stdout, stderr, new RecordingRepository(), new StringReader(""), okHttp, fakeHome, installedExe);
                Assert.Equal(0, exit);
                Assert.DoesNotContain("Move Miryo from", stdout.ToString());
                Assert.True(File.Exists(Path.Combine(canonicalMiryoDir, "miryo.config")));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(MiryoBootstrap.ConfigUrlEnvVar, prevEnv);
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void SendWithRetry_RetriesTransientErrorsWithProgressCount_AndSkips404()
    {
        int transientCalls = 0;
        using var transientHttp = new HttpClient(new MockHttpHandler(_ =>
        {
            transientCalls++;
            if (transientCalls == 1)
                throw new HttpRequestException("Connection refused");
            if (transientCalls == 2)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[toolchain]\ndefault_version = \"0.2\"\n", Encoding.UTF8, "text/plain")
            };
        }));

        using (var log = new StringWriter())
        {
            var (raw, _, _) = MiryoBootstrap.FetchConfig(
                "https://example.invalid/miryo.config",
                transientHttp,
                maxRetries: 3,
                progressOutput: log,
                retryDelayMs: 0);
            Assert.Equal(3, transientCalls);
            Assert.Contains("default_version", raw);
            string logText = log.ToString();
            Assert.Contains("Couldn't connect to 'https://example.invalid/miryo.config' (Connection refused). Retrying [1/3]...", logText);
            Assert.Contains("Couldn't connect to 'https://example.invalid/miryo.config' (HTTP 503 Service Unavailable). Retrying [2/3]...", logText);
        }

        int notFoundCalls = 0;
        using var notFoundHttp = new HttpClient(new MockHttpHandler(_ =>
        {
            notFoundCalls++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using (var log = new StringWriter())
        {
            Assert.Throws<InvalidOperationException>(() =>
                MiryoBootstrap.FetchConfig(
                    "https://example.invalid/missing.config",
                    notFoundHttp,
                    maxRetries: 3,
                    progressOutput: log,
                    retryDelayMs: 0));
            Assert.Equal(1, notFoundCalls);
            Assert.Equal(string.Empty, log.ToString());
        }

        var cfg = MiryoConfiguration.Parse("[network]\nmax_retries = 5\n", Path.GetTempPath(), null, isLoadedFromDisk: true);
        Assert.Equal(5, MiryoBootstrap.ResolveMaxRetries(cfg));
    }
}
