using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Miryo.Toolchain;

namespace Miryo.Build;

/// <summary>Outcome of linking LLVM IR modules into a native executable via <c>clang</c>.</summary>
public sealed record NativeBuildResult(
    bool Success,
    string? ArtifactPath,
    string? Diagnostics,
    bool WasCached = false);

/// <summary>Outcome of lowering a unified <c>.eim</c> module to LLVM IR via <c>eil2llvmir</c>.</summary>
public sealed record LowerResult(
    bool Success,
    string? ModuleLlPath,
    string? RtLlPath,
    string? Diagnostics,
    bool WasCached = false);

/// <summary>
/// Orchestrates the post-frontend native pipeline inside <c>miryo</c>:
/// unified <c>.eim</c> modules (metadata + IL) → <c>eil2llvmir</c> (<c>.ll</c> + <c>eirt.ll</c>) → <c>clang</c>/<c>lld</c> native executable.
/// Deletes temporary <c>.eim</c>, <c>.ll</c>, and <c>eirt.ll</c> files unless the user explicitly requested them.
/// </summary>
public static class MiryoNativeLinker
{
    /// <summary>Converts a PascalCase, snake_case, or dot-separated project name to kebab-case for output binaries.</summary>
    public static string ToKebabCase(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "output";

        var sb = new StringBuilder(name.Length + 4);
        bool prevDash = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '.' or '_' or ' ' or '-' or ':')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
                continue;
            }

            if (char.IsUpper(c))
            {
                bool prevLowerOrDigit = i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                bool nextLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                bool prevUpper = i > 0 && char.IsUpper(name[i - 1]);
                if (sb.Length > 0 && !prevDash && (prevLowerOrDigit || (prevUpper && nextLower)))
                    sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
                prevDash = false;
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
                prevDash = false;
            }
        }

        string result = sb.ToString().Trim('-');
        return result.Length == 0 ? "output" : result;
    }

    /// <summary>Returns the full output executable path for <paramref name="projectName"/> (honoring <paramref name="artifactName"/>).</summary>
    public static string GetArtifactPath(string outputDir, string projectName, string? artifactName = null)
    {
        string baseName = !string.IsNullOrWhiteSpace(artifactName)
            ? artifactName!
            : ToKebabCase(projectName);
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return Path.Combine(outputDir, baseName + exeExt);
    }

    /// <summary>Locates the emitted unified <c>.eim</c> module for <paramref name="projectName"/> inside <paramref name="bundleDir"/>.</summary>
    public static string? FindBundlePath(string bundleDir, string projectName)
    {
        string primary = Path.Combine(bundleDir, projectName + ".eim");
        if (File.Exists(primary))
            return primary;
        string alt = Path.Combine(bundleDir, projectName.Replace(".", "", StringComparison.Ordinal) + ".eim");
        return File.Exists(alt) ? alt : null;
    }

    /// <summary>Returns <see langword="true"/> when the cached native executable stamp matches all current inputs and tools.</summary>
    public static bool IsLinkCacheValid(
        string rootBundlePath,
        string bundleSearchDir,
        string outputDir,
        string projectName,
        string? artifactName,
        string projectDir,
        MiryoLinkConfiguration? linkConfig,
        MiryoConfiguration miryoConfig,
        string? cacheDir,
        string? cacheConfigTag,
        string? optimizationFlag = null,
        IReadOnlyList<string>? defines = null,
        string? toolchainVersion = null,
        bool trim = false)
    {
        if (string.IsNullOrWhiteSpace(cacheDir))
            return false;
        string? eil2llvmir = MahoPaths.FindEil2LlvmIr(miryoConfig);
        string? clang = MahoPaths.FindClangLinker();
        if (eil2llvmir is null || clang is null)
            return false;

        string baseName = !string.IsNullOrWhiteSpace(artifactName) ? artifactName! : ToKebabCase(projectName);
        string tag = string.IsNullOrWhiteSpace(cacheConfigTag) ? "default" : cacheConfigTag!;
        string optFlag = string.IsNullOrWhiteSpace(optimizationFlag) ? "-O0" : optimizationFlag!;
        string stampPath = Path.Combine(cacheDir, $"{baseName}-{SanitizeCacheTag(tag)}.stamp");
        string artifactPath = GetArtifactPath(outputDir, projectName, artifactName);
        string key = ComputeBackendCacheKey(rootBundlePath, bundleSearchDir, eil2llvmir, clang, tag, optFlag, projectName, baseName, projectDir, linkConfig, defines, toolchainVersion, trim);
        return IsCacheHit(stampPath, key, artifactPath);
    }

    /// <summary>Invokes <c>eil2llvmir</c> to lower a <c>.eim</c> module (and optional <c>eirt.ll</c> runtime) with lowering-cache support.</summary>
    public static LowerResult LowerBundle(
        string rootBundlePath,
        string bundleSearchDir,
        IReadOnlyList<string>? dependencyBundlePaths,
        string workDir,
        string projectName,
        string? artifactName,
        MiryoConfiguration miryoConfig,
        bool emitRt,
        bool keepLlFiles,
        string? cacheDir = null,
        string? cacheConfigTag = null,
        bool forceRun = false,
        IReadOnlyList<string>? defines = null,
        string? toolchainVersion = null,
        bool trim = false)
    {
        string? eil2llvmir = MahoPaths.FindEil2LlvmIr(miryoConfig);
        if (eil2llvmir is null)
            return new LowerResult(false, null, null, "error: could not locate 'eil2llvmir' tool (expected in bin/eisho/tools/).");

        string baseName = !string.IsNullOrWhiteSpace(artifactName) ? artifactName! : ToKebabCase(projectName);
        string tag = string.IsNullOrWhiteSpace(cacheConfigTag) ? "default" : cacheConfigTag!;
        string? stampPath = null;
        string? lowerKey = null;
        bool useCache = !keepLlFiles && !string.IsNullOrWhiteSpace(cacheDir);

        if (useCache)
        {
            stampPath = Path.Combine(cacheDir!, $"{baseName}-{SanitizeCacheTag(tag)}-lower.stamp");
            lowerKey = ComputeLowerCacheKey(rootBundlePath, dependencyBundlePaths, eil2llvmir, tag, emitRt, defines, toolchainVersion, trim);
            if (!forceRun && IsLowerCacheHit(stampPath, lowerKey))
                return new LowerResult(true, null, null, null, WasCached: true);
        }

        Directory.CreateDirectory(workDir);
        string moduleLlPath = Path.Combine(workDir, baseName + ".ll");
        string? rtLlPath = emitRt ? Path.Combine(workDir, "eirt.ll") : null;

        var eilArgs = new List<string>
        {
            rootBundlePath,
            "-o", moduleLlPath,
            "-L", bundleSearchDir,
            "--verify-ir"
        };
        if (trim)
            eilArgs.Add("--internalize");
        if (defines is { Count: > 0 })
        {
            foreach (string def in defines)
            {
                if (!string.IsNullOrWhiteSpace(def))
                    eilArgs.Add($"--define={def}");
            }
        }
        if (rtLlPath is not null)
            eilArgs.Add($"--emit-rt={rtLlPath}");

        var eilRes = RunProcess(eil2llvmir, eilArgs);
        if (eilRes.ExitCode != 0)
        {
            TryDeleteFile(moduleLlPath);
            if (rtLlPath is not null)
                TryDeleteFile(rtLlPath);
            string msg = string.IsNullOrWhiteSpace(eilRes.StdErr) ? eilRes.StdOut : eilRes.StdErr;
            return new LowerResult(false, null, null, msg.TrimEnd());
        }

        if (useCache && stampPath is not null && lowerKey is not null)
            WriteLowerCacheStamp(stampPath, lowerKey);

        string? diag = string.IsNullOrWhiteSpace(eilRes.StdErr) ? null : eilRes.StdErr.TrimEnd();
        return new LowerResult(true, moduleLlPath, rtLlPath, diag, WasCached: false);
    }

    /// <summary>Invokes <c>clang</c> to link lowered LLVM IR modules into a native executable with link-cache support.</summary>
    public static NativeBuildResult LinkExecutable(
        string? moduleLlPath,
        string? rtLlPath,
        string rootBundlePath,
        string bundleSearchDir,
        string outputDir,
        string projectName,
        string? artifactName,
        string projectDir,
        MiryoLinkConfiguration? linkConfig,
        MiryoConfiguration miryoConfig,
        bool keepLlFiles,
        string? cacheDir = null,
        string? cacheConfigTag = null,
        Action<bool, TimeSpan, bool>? onComplete = null,
        string? optimizationFlag = null,
        IReadOnlyList<string>? defines = null,
        string? toolchainVersion = null,
        bool trim = false)
    {
        string baseName = !string.IsNullOrWhiteSpace(artifactName) ? artifactName! : ToKebabCase(projectName);
        string artifactPath = GetArtifactPath(outputDir, projectName, artifactName);
        string? eil2llvmir = MahoPaths.FindEil2LlvmIr(miryoConfig);
        string? clang = MahoPaths.FindClangLinker();
        string tag = string.IsNullOrWhiteSpace(cacheConfigTag) ? "default" : cacheConfigTag!;
        string optFlag = string.IsNullOrWhiteSpace(optimizationFlag) ? "-O0" : optimizationFlag!;
        string? stampPath = null;
        string? cacheKey = null;
        bool useCache = !keepLlFiles && !string.IsNullOrWhiteSpace(cacheDir) && eil2llvmir is not null && clang is not null;

        try
        {
            if (useCache)
            {
                var cacheTimer = Stopwatch.StartNew();
                stampPath = Path.Combine(cacheDir!, $"{baseName}-{SanitizeCacheTag(tag)}.stamp");
                cacheKey = ComputeBackendCacheKey(rootBundlePath, bundleSearchDir, eil2llvmir!, clang!, tag, optFlag, projectName, baseName, projectDir, linkConfig, defines, toolchainVersion, trim);
                if (IsCacheHit(stampPath, cacheKey, artifactPath))
                {
                    cacheTimer.Stop();
                    onComplete?.Invoke(true, cacheTimer.Elapsed, true);
                    return new NativeBuildResult(true, artifactPath, null, WasCached: true);
                }
            }

            if (clang is null)
            {
                onComplete?.Invoke(false, TimeSpan.Zero, false);
                return new NativeBuildResult(false, null, "error: could not locate 'clang' (checked PATH and /usr/bin/clang-22..19). Install LLVM/Clang to link native executables, or pass --emit-ll.");
            }

            if (string.IsNullOrEmpty(moduleLlPath) || !File.Exists(moduleLlPath))
            {
                onComplete?.Invoke(false, TimeSpan.Zero, false);
                return new NativeBuildResult(false, null, $"error: lowered LLVM IR not found for '{projectName}'.");
            }

            Directory.CreateDirectory(outputDir);

            var clangArgs = new List<string>
            {
                optFlag,
                "-Wno-override-module",
                "-Wno-unknown-warning-option",
                "-Wno-gcc-install-dir-libstdcxx",
                "-o", artifactPath,
                moduleLlPath
            };
            if (trim)
            {
                clangArgs.Add("-ffunction-sections");
                clangArgs.Add("-fdata-sections");
                if (OperatingSystem.IsMacOS())
                {
                    clangArgs.Add("-Wl,-dead_strip");
                    clangArgs.Add("-Wl,-x");
                }
                else if (!OperatingSystem.IsWindows())
                {
                    clangArgs.Add("-Wl,--gc-sections");
                    clangArgs.Add("-Wl,--strip-all");
                }
            }
            if (!string.IsNullOrEmpty(rtLlPath) && File.Exists(rtLlPath))
                clangArgs.Add(rtLlPath);

            AppendLinkArgs(clangArgs, projectDir, linkConfig);

            var linkTimer = Stopwatch.StartNew();
            var linkRes = RunProcess(clang, clangArgs);
            linkTimer.Stop();
            bool linkOk = linkRes.ExitCode == 0;
            onComplete?.Invoke(linkOk, linkTimer.Elapsed, false);
            if (!linkOk)
            {
                string msg = string.IsNullOrWhiteSpace(linkRes.StdErr) ? linkRes.StdOut : linkRes.StdErr;
                return new NativeBuildResult(false, null, msg.TrimEnd());
            }

            if (useCache && stampPath is not null && cacheKey is not null)
                WriteCacheStamp(stampPath, cacheKey, artifactPath);

            return new NativeBuildResult(true, artifactPath, string.IsNullOrWhiteSpace(linkRes.StdErr) ? null : linkRes.StdErr.TrimEnd());
        }
        finally
        {
            if (!keepLlFiles)
            {
                if (!string.IsNullOrEmpty(moduleLlPath))
                    TryDeleteFile(moduleLlPath);
                if (!string.IsNullOrEmpty(rtLlPath))
                    TryDeleteFile(rtLlPath);
            }
        }
    }

    /// <summary>Links a pre-compiled native object file (<c>.o</c>) emitted by a backend plugin into an executable via <c>clang</c>.</summary>
    public static NativeBuildResult LinkObjectExecutable(
        string objectPath,
        string outputDir,
        string projectName,
        string? artifactName,
        string projectDir,
        MiryoLinkConfiguration? linkConfig,
        bool keepObjectFile,
        Action<bool, TimeSpan, bool>? onComplete = null,
        string? optimizationFlag = null,
        bool trim = false)
    {
        string artifactPath = GetArtifactPath(outputDir, projectName, artifactName);
        string? clang = MahoPaths.FindClangLinker();
        try
        {
            if (clang is null)
            {
                onComplete?.Invoke(false, TimeSpan.Zero, false);
                return new NativeBuildResult(false, null, "error: could not locate 'clang' (checked PATH and /usr/bin/clang-22..19).");
            }
            if (!File.Exists(objectPath))
            {
                onComplete?.Invoke(false, TimeSpan.Zero, false);
                return new NativeBuildResult(false, null, $"error: backend object file not found: '{objectPath}'.");
            }
            Directory.CreateDirectory(outputDir);
            var clangArgs = new List<string>
            {
                string.IsNullOrWhiteSpace(optimizationFlag) ? "-O0" : optimizationFlag!,
                "-Wno-override-module",
                "-Wno-unknown-warning-option",
                "-Wno-gcc-install-dir-libstdcxx",
                "-o", artifactPath,
                objectPath
            };
            if (trim)
            {
                clangArgs.Add("-ffunction-sections");
                clangArgs.Add("-fdata-sections");
                if (OperatingSystem.IsMacOS())
                {
                    clangArgs.Add("-Wl,-dead_strip");
                    clangArgs.Add("-Wl,-x");
                }
                else if (!OperatingSystem.IsWindows())
                {
                    clangArgs.Add("-Wl,--gc-sections");
                    clangArgs.Add("-Wl,--strip-all");
                }
            }
            AppendLinkArgs(clangArgs, projectDir, linkConfig);

            var linkTimer = Stopwatch.StartNew();
            var linkRes = RunProcess(clang, clangArgs);
            linkTimer.Stop();
            bool linkOk = linkRes.ExitCode == 0;
            onComplete?.Invoke(linkOk, linkTimer.Elapsed, false);
            if (!linkOk)
            {
                string msg = string.IsNullOrWhiteSpace(linkRes.StdErr) ? linkRes.StdOut : linkRes.StdErr;
                return new NativeBuildResult(false, null, msg.TrimEnd());
            }
            return new NativeBuildResult(true, artifactPath, string.IsNullOrWhiteSpace(linkRes.StdErr) ? null : linkRes.StdErr.TrimEnd());
        }
        finally
        {
            if (!keepObjectFile)
                TryDeleteFile(objectPath);
        }
    }

    private static string ComputeLowerCacheKey(
        string rootBundlePath,
        IReadOnlyList<string>? dependencyBundlePaths,
        string eil2llvmirPath,
        string configTag,
        bool emitRt,
        IReadOnlyList<string>? defines,
        string? toolchainVersion,
        bool trim)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void HashString(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            hasher.AppendData(BitConverter.GetBytes(bytes.Length));
            hasher.AppendData(bytes);
        }
        void HashFileMeta(string path)
        {
            HashString(path);
            var fi = new FileInfo(path);
            hasher.AppendData(BitConverter.GetBytes(fi.Exists ? fi.Length : -1L));
            hasher.AppendData(BitConverter.GetBytes(fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0L));
        }
        void HashFileContent(string path)
        {
            HashString(Path.GetFileName(path));
            if (!File.Exists(path))
            {
                hasher.AppendData(BitConverter.GetBytes(-1L));
                return;
            }
            byte[] buffer = new byte[64 * 1024];
            using var fs = File.OpenRead(path);
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                hasher.AppendData(buffer.AsSpan(0, read));
        }

        HashString("miryo-lower-cache-v4");
        HashString(configTag);
        if (!string.IsNullOrWhiteSpace(toolchainVersion))
            HashString("V:" + toolchainVersion);
        hasher.AppendData(BitConverter.GetBytes(emitRt));
        hasher.AppendData(BitConverter.GetBytes(trim));
        if (defines is { Count: > 0 })
        {
            var sortedDefs = new List<string>(defines);
            sortedDefs.Sort(StringComparer.Ordinal);
            foreach (string def in sortedDefs)
                HashString("D:" + def);
        }
        HashFileMeta(eil2llvmirPath);
        HashFileContent(rootBundlePath);

        if (dependencyBundlePaths is { Count: > 0 })
        {
            var sorted = new List<string>(dependencyBundlePaths);
            sorted.Sort(StringComparer.Ordinal);
            foreach (string dep in sorted)
                HashFileContent(dep);
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static bool IsLowerCacheHit(string stampPath, string expectedKey)
    {
        if (!File.Exists(stampPath))
            return false;
        try
        {
            return string.Equals(File.ReadAllText(stampPath).Trim(), expectedKey, StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void WriteLowerCacheStamp(string stampPath, string key)
    {
        try
        {
            string? dir = Path.GetDirectoryName(stampPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(stampPath, key);
        }
        catch (IOException) { }
    }

    public static void TryDeleteTempFile(string path) => TryDeleteFile(path);

    private static string SanitizeCacheTag(string tag)
    {
        var sb = new StringBuilder(tag.Length);
        foreach (char c in tag)
            sb.Append(c is '/' or '\\' or ':' or ' ' ? '-' : c);
        return sb.ToString();
    }

    private static string ComputeBackendCacheKey(
        string rootBundlePath,
        string bundleSearchDir,
        string eil2llvmirPath,
        string clangPath,
        string configTag,
        string optimizationFlag,
        string projectName,
        string baseName,
        string projectDir,
        MiryoLinkConfiguration? linkConfig,
        IReadOnlyList<string>? defines,
        string? toolchainVersion,
        bool trim)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void HashString(string s)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            hasher.AppendData(BitConverter.GetBytes(bytes.Length));
            hasher.AppendData(bytes);
        }
        void HashFileMeta(string path)
        {
            HashString(path);
            var fi = new FileInfo(path);
            hasher.AppendData(BitConverter.GetBytes(fi.Exists ? fi.Length : -1L));
            hasher.AppendData(BitConverter.GetBytes(fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0L));
        }

        HashString("miryo-backend-cache-v5");
        HashString(configTag);
        if (!string.IsNullOrWhiteSpace(toolchainVersion))
            HashString("V:" + toolchainVersion);
        HashString(optimizationFlag);
        hasher.AppendData(BitConverter.GetBytes(trim));
        if (defines is { Count: > 0 })
        {
            var sortedDefs = new List<string>(defines);
            sortedDefs.Sort(StringComparer.Ordinal);
            foreach (string def in sortedDefs)
                HashString("D:" + def);
        }
        HashString(projectName);
        HashString(baseName);
        HashString(Path.GetFullPath(rootBundlePath));
        HashString(Path.GetFullPath(projectDir));
        HashFileMeta(eil2llvmirPath);
        HashFileMeta(clangPath);

        if (linkConfig is not null)
        {
            HashString(linkConfig.Default?.ToString() ?? string.Empty);
            if (linkConfig.SearchPaths is not null)
                foreach (string sp in linkConfig.SearchPaths) HashString("L:" + sp);
            if (linkConfig.RPath is not null)
                foreach (string rp in linkConfig.RPath) HashString("R:" + rp);
            if (linkConfig.Libraries is not null)
                foreach (var (lib, mode) in linkConfig.Libraries) HashString($"l:{lib}:{mode}");
        }

        if (Directory.Exists(bundleSearchDir))
        {
            var eims = Directory.GetFiles(bundleSearchDir, "*.eim");
            Array.Sort(eims, StringComparer.Ordinal);
            byte[] buffer = new byte[64 * 1024];
            foreach (string eim in eims)
            {
                HashString(Path.GetFileName(eim));
                using var fs = File.OpenRead(eim);
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    hasher.AppendData(buffer.AsSpan(0, read));
            }
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static bool IsCacheHit(string stampPath, string expectedKey, string artifactPath)
    {
        if (!File.Exists(stampPath) || !File.Exists(artifactPath))
            return false;

        try
        {
            string[] lines = File.ReadAllLines(stampPath);
            if (lines.Length < 3)
                return false;
            if (!string.Equals(lines[0], expectedKey, StringComparison.Ordinal))
                return false;
            if (!long.TryParse(lines[1], out long storedLen) || !long.TryParse(lines[2], out long storedTicks))
                return false;

            var fi = new FileInfo(artifactPath);
            return fi.Length == storedLen && fi.LastWriteTimeUtc.Ticks == storedTicks;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void WriteCacheStamp(string stampPath, string key, string artifactPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(stampPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var fi = new FileInfo(artifactPath);
            if (!fi.Exists)
                return;
            File.WriteAllText(stampPath, $"{key}\n{fi.Length}\n{fi.LastWriteTimeUtc.Ticks}\n");
        }
        catch (IOException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
    }

    private static void AppendLinkArgs(List<string> args, string projectDir, MiryoLinkConfiguration? link)
    {
        if (link is null)
            return;

        if (link.SearchPaths is not null)
        {
            foreach (string raw in link.SearchPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string resolved = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(projectDir, raw));
                args.Add($"-L{resolved}");
            }
        }

        if (link.RPath is not null && !OperatingSystem.IsWindows())
        {
            foreach (string rp in link.RPath)
            {
                if (!string.IsNullOrWhiteSpace(rp))
                    args.Add($"-Wl,-rpath,{rp}");
            }
        }

        if (link.Libraries is not null)
        {
            var defaultMode = link.Default ?? MiryoLinkMode.Dynamic;
            foreach (var (libName, mode) in link.Libraries)
            {
                if (string.IsNullOrWhiteSpace(libName)) continue;
                if (OperatingSystem.IsLinux() && mode == MiryoLinkMode.Static && defaultMode != MiryoLinkMode.Static)
                {
                    args.Add("-Wl,-Bstatic");
                    args.Add($"-l{libName}");
                    args.Add("-Wl,-Bdynamic");
                }
                else
                {
                    args.Add($"-l{libName}");
                }
            }
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, List<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch '{fileName}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        System.Threading.Tasks.Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
        proc.WaitForExit();
        return (proc.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }
}
