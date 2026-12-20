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
    [InlineData("/bin/bash", ".bashrc", "export MIRYO_HOME=\"$HOME/miryo\"", "export MAHO_HOME=\"$HOME/.maho\"", "export PATH=\"$PATH:$MIRYO_HOME\"", "export PATH=\"$PATH:$MAHO_HOME/shims\"")]
    [InlineData("/bin/zsh", ".zshrc", "export MIRYO_HOME=\"$HOME/miryo\"", "export MAHO_HOME=\"$HOME/.maho\"", "export PATH=\"$PATH:$MIRYO_HOME\"", "export PATH=\"$PATH:$MAHO_HOME/shims\"")]
    [InlineData("/usr/bin/fish", ".config/fish/config.fish", "set -gx MIRYO_HOME \"$HOME/miryo\"", "set -gx MAHO_HOME \"$HOME/.maho\"", "fish_add_path -g -a \"$MIRYO_HOME\"", "fish_add_path -g -a \"$MAHO_HOME/shims\"")]
    public void EnvironmentUpdater_ManagesSeparateMarkedBlocksIdempotentlyAndRemovesCleanly(
        string shell,
        string relativeProfile,
        string miryoToken,
        string mahoToken,
        string miryoPathToken,
        string mahoPathToken)
    {
        string fakeHome = Path.Combine(Path.GetTempPath(), $"maho-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeHome);
        try
        {
            string bashProfile = Path.Combine(fakeHome, ".profile");
            if (shell.Contains("bash"))
                File.WriteAllText(bashProfile, "if [ -f \"$HOME/.bashrc\" ]; then . \"$HOME/.bashrc\"; fi\n");

            string miryoDir = Path.Combine(fakeHome, "miryo");
            string mahoDir = Path.Combine(fakeHome, ".maho");
            string miryoMsg = EnvironmentUpdater.ConfigureMiryoEnvironment(miryoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            EnvironmentUpdater.ConfigureMiryoEnvironment(miryoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            string mahoMsg = EnvironmentUpdater.ConfigureMahoSdkEnvironment(mahoDir, remove: false, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);

            Assert.Contains("source ", miryoMsg);
            Assert.Contains("source ", mahoMsg);

            if (shell.Contains("bash"))
                Assert.DoesNotContain("# >>> miryo initialize >>>", File.ReadAllText(bashProfile));

            string profilePath = Path.Combine(fakeHome, relativeProfile);
            string text = File.ReadAllText(profilePath);
            Assert.Contains(miryoToken, text);
            Assert.Contains(mahoToken, text);
            Assert.Contains(miryoPathToken, text);
            Assert.Contains(mahoPathToken, text);
            Assert.Single(text.Split("# >>> miryo initialize >>>", StringSplitOptions.None).Skip(1));
            Assert.Single(text.Split("# >>> maho sdk initialize >>>", StringSplitOptions.None).Skip(1));

            EnvironmentUpdater.ConfigureMiryoEnvironment("/opt/miryo", remove: true, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            EnvironmentUpdater.ConfigureMahoSdkEnvironment("/opt/maho-sdk", remove: true, homeDirOverride: fakeHome, shellOverride: shell, isWindowsOverride: false);
            string cleaned = File.ReadAllText(profilePath);
            Assert.DoesNotContain("# >>> miryo initialize >>>", cleaned);
            Assert.DoesNotContain("# >>> maho sdk initialize >>>", cleaned);
        }
        finally
        {
            Directory.Delete(fakeHome, true);
        }
    }

    [Fact]
    public void SdkInstall_Interactive_FetchesConfig_InstallsFlatSdk_PersistsRoot_AndUpdatesTwoPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"maho-sdk-int-{Guid.NewGuid():N}");
        string repoRoot = Path.Combine(tempDir, "repo");
        string repoTools = Path.Combine(repoRoot, "maho", "tools", "0.2");
        string repoCompiler = Path.Combine(repoRoot, "maho", "compiler", "0.2");
        string repoServer = Path.Combine(repoRoot, "maho", "server");
        string customSdkDir = Path.Combine(tempDir, "arbitrary-sdk");
        string fakeHome = Path.Combine(tempDir, "home");
        string cfgDir = Path.Combine(tempDir, "miryo-dir");
        string cfgPath = Path.Combine(cfgDir, "miryo.config");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

        Directory.CreateDirectory(repoTools);
        Directory.CreateDirectory(repoCompiler);
        Directory.CreateDirectory(repoServer);
        Directory.CreateDirectory(fakeHome);

        try
        {
            File.WriteAllText(Path.Combine(repoTools, "mahoc" + exeExt), "mahoc-bin");
            File.WriteAllText(Path.Combine(repoTools, "maho-server" + exeExt), "server-bin");
            new ToolManifest("0.2.0", "0.2", new Dictionary<string, string> { ["mahoc"] = "mahoc", ["maho-server"] = "maho-server" }).Save(Path.Combine(repoTools, "manifest.json"));
            File.WriteAllText(Path.Combine(repoCompiler, "Maho.dll"), "compiler-dll");
            new CompilerManifest("0.2.0", "Maho.dll").Save(Path.Combine(repoCompiler, "manifest.json"));
            File.WriteAllText(Path.Combine(repoServer, "server-manager" + exeExt), "sm-bin");
            new ToolchainRootManifest("0.2", ["0.2"], ["0.2"]).Save(Path.Combine(repoServer, "manifest.json"));

            // Serve an index.json pointing to the local repo layout for the 'sdk' bundle.
            string repoIndexJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "compiler", "kind": "compiler", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/compiler/0.2/Maho.dll", "layout": "maho/compiler/0.2" } } },
                    { "id": "mahoc", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "dependsOn": ["compiler"], "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/tools/0.2/mahoc{{exeExt}}", "layout": "maho/tools/0.2" } } },
                    { "id": "maho-server", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "dependsOn": ["compiler"], "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/tools/0.2/maho-server{{exeExt}}", "layout": "maho/tools/0.2" } } },
                    { "id": "server-manager", "kind": "server", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/server/server-manager{{exeExt}}", "layout": "maho/server" } } }
                  ],
                  "bundles": {
                    "sdk": ["compiler", "mahoc", "maho-server", "server-manager"]
                  }
                }
                """;
            File.WriteAllText(Path.Combine(repoRoot, "index.json"), repoIndexJson);

            string remoteConfig = $$"""
                [toolchain]
                default_version = "0.2"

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

            // Answers: (1) bundle [sdk], (2) SDK dir, (3) Miryo PATH=y, (4) Maho SDK PATH=y
            using var stdin = new StringReader($"\n{customSdkDir}\ny\ny\n");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var inv = new MiryoInvocation(
                "sdk",
                new Dictionary<string, string>(),
                ["install", "--config-url", "https://example.invalid/miryo.config", "--config", cfgPath, "--color", "never"],
                "0.2",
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
            Assert.Contains($"toolchain_root = \"{customSdkDir.Replace("\\", "\\\\")}\"", File.ReadAllText(cfgPath));

            // Flat SDK layout directly inside customSdkDir (no extra nested maho/ folder)
            Assert.True(File.Exists(Path.Combine(customSdkDir, "tools", "0.2", "mahoc" + exeExt)));
            Assert.True(File.Exists(Path.Combine(customSdkDir, "compiler", "0.2", "Maho.dll")));
            Assert.True(File.Exists(Path.Combine(customSdkDir, "server", "server-manager" + exeExt)));

            // LocalToolchainManager resolves the installed SDK strictly from saved miryo.config
            var reloaded = MiryoConfiguration.Load(cfgPath);
            Assert.Equal(Path.GetFullPath(customSdkDir), Path.GetFullPath(reloaded.ResolveConfiguredToolchainRoot()!));

            string outText = stdout.ToString();
            Assert.Contains("Component or bundle to install [sdk] (Enter for default):", outText);
            Assert.Contains("Maho SDK installation directory", outText);
            Assert.Contains("(Enter for default):", outText);
            Assert.Contains("MIRYO_HOME", outText);
            Assert.Contains("MAHO_HOME", outText);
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
            var inv = new MiryoInvocation("config", new Dictionary<string, string>(), ["refresh", "--config-url", "https://example.invalid/miryo.config", "--config", cfgPath, "--color", "never"], "0.2", "never");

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
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "compiler", "0.2"));
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "server"));
        Directory.CreateDirectory(Path.Combine(repoDir, "maho", "tools", "0.2"));

        try
        {
            // Simulate the exact colliding server-manager manifest that previously triggered ArgumentNullException ('source')
            File.WriteAllText(Path.Combine(repoDir, "maho", "compiler", "0.2", "Maho.dll"), "dll");
            File.WriteAllText(Path.Combine(repoDir, "maho", "tools", "0.2", "mahoc" + exeExt), "bin");
            File.WriteAllText(Path.Combine(repoDir, "maho", "server", "server-manager" + exeExt), "sm");
            File.WriteAllText(Path.Combine(repoDir, "maho", "server", "manifest.json"),
                "{\"id\":\"server-manager\",\"version\":\"0.2.0\",\"layoutVersion\":\"0.2\",\"executable\":\"server-manager\"}");

            string indexJson = $$"""
                {
                  "schemaVersion": 1,
                  "packages": [
                    { "id": "maho-compiler", "kind": "compiler", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/compiler/0.2", "layout": "maho/compiler/0.2" } } },
                    { "id": "mahoc", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/tools/0.2", "layout": "maho/tools/0.2" } } },
                    { "id": "server-manager", "kind": "server", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/server", "layout": "maho/server" } } },
                    { "id": "broken-tool", "kind": "tool", "version": "0.2.0", "layoutVersion": "0.2", "artifacts": { "{{MiryoConfiguration.GetHostRid()}}": { "path": "maho/does-not-exist", "layout": "maho/tools/0.2" } } }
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
}
