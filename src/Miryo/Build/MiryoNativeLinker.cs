using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Miryo.Toolchain;

namespace Miryo.Build;

public sealed record NativeBuildResult(
    bool Success,
    string? ArtifactPath,
    string? Diagnostics);

/// <summary>
/// Orchestrates the post-frontend native pipeline inside <c>miryo</c>:
/// <c>.eib</c> bundles → <c>eil2llvmir</c> (<c>.ll</c> + <c>eirt.ll</c>) → <c>clang</c>/<c>lld</c> native executable.
/// Deletes temporary <c>.eib</c>, <c>.ll</c>, and <c>eirt.ll</c> files unless the user explicitly requested them.
/// </summary>
public static class MiryoNativeLinker
{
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

    public static string GetArtifactPath(string outputDir, string projectName, string? artifactName = null)
    {
        string baseName = !string.IsNullOrWhiteSpace(artifactName)
            ? artifactName!
            : ToKebabCase(projectName);
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        return Path.Combine(outputDir, baseName + exeExt);
    }

    public static NativeBuildResult BuildNativeExecutable(
        string rootBundlePath,
        string bundleSearchDir,
        string outputDir,
        string projectName,
        string? artifactName,
        string projectDir,
        MiryoLinkConfiguration? linkConfig,
        MiryoConfiguration miryoConfig,
        string? keepLlDir,
        bool emitLlOnly,
        Action<string>? onStageStart = null,
        Action<bool, TimeSpan>? onStageComplete = null,
        string? stageSuffix = null)
    {
        string? eil2llvmir = MahoPaths.FindEil2LlvmIr(miryoConfig);
        if (eil2llvmir is null)
            return new NativeBuildResult(false, null, "error: could not locate 'eil2llvmir' tool (expected in bin/eisho/tools/).");

        string baseName = !string.IsNullOrWhiteSpace(artifactName)
            ? artifactName!
            : ToKebabCase(projectName);

        string workDir = keepLlDir is not null
            ? Path.GetFullPath(keepLlDir)
            : Path.GetFullPath(bundleSearchDir);
        Directory.CreateDirectory(workDir);

        string moduleLlPath = Path.Combine(workDir, baseName + ".ll");
        string rtLlPath = Path.Combine(workDir, "eirt.ll");
        string suffix = string.IsNullOrEmpty(stageSuffix) ? string.Empty : $" {stageSuffix}";

        try
        {
            var eilArgs = new List<string>
            {
                rootBundlePath,
                "-o", moduleLlPath,
                "--emit-rt", rtLlPath,
                "-L", bundleSearchDir,
                "--verify-ir"
            };

            onStageStart?.Invoke(emitLlOnly ? $"Emitting LLVM IR{suffix}..." : $"Lowering{suffix}...");
            var lowerTimer = Stopwatch.StartNew();
            var eilRes = RunProcess(eil2llvmir, eilArgs);
            lowerTimer.Stop();
            bool lowerOk = eilRes.ExitCode == 0;
            onStageComplete?.Invoke(lowerOk, lowerTimer.Elapsed);
            if (!lowerOk)
            {
                string msg = string.IsNullOrWhiteSpace(eilRes.StdErr) ? eilRes.StdOut : eilRes.StdErr;
                return new NativeBuildResult(false, null, msg.TrimEnd());
            }

            if (emitLlOnly)
                return new NativeBuildResult(true, moduleLlPath, string.IsNullOrWhiteSpace(eilRes.StdErr) ? null : eilRes.StdErr.TrimEnd());

            string? clang = MahoPaths.FindClangLinker();
            if (clang is null)
            {
                onStageStart?.Invoke($"Linking{suffix}...");
                onStageComplete?.Invoke(false, TimeSpan.Zero);
                return new NativeBuildResult(false, null, "error: could not locate 'clang' (checked PATH and /usr/bin/clang-22..19). Install LLVM/Clang to link native executables, or pass --emit-ll.");
            }

            Directory.CreateDirectory(outputDir);
            string artifactPath = GetArtifactPath(outputDir, projectName, artifactName);

            var clangArgs = new List<string>
            {
                "-Wno-override-module",
                "-Wno-unknown-warning-option",
                "-Wno-gcc-install-dir-libstdcxx",
                "-o", artifactPath,
                moduleLlPath,
                rtLlPath
            };

            AppendLinkArgs(clangArgs, projectDir, linkConfig);

            onStageStart?.Invoke($"Linking{suffix}...");
            var linkTimer = Stopwatch.StartNew();
            var linkRes = RunProcess(clang, clangArgs);
            linkTimer.Stop();
            bool linkOk = linkRes.ExitCode == 0;
            onStageComplete?.Invoke(linkOk, linkTimer.Elapsed);
            if (!linkOk)
            {
                string msg = string.IsNullOrWhiteSpace(linkRes.StdErr) ? linkRes.StdOut : linkRes.StdErr;
                return new NativeBuildResult(false, null, msg.TrimEnd());
            }

            return new NativeBuildResult(true, artifactPath, string.IsNullOrWhiteSpace(linkRes.StdErr) ? null : linkRes.StdErr.TrimEnd());
        }
        finally
        {
            if (keepLlDir is null)
            {
                TryDeleteFile(moduleLlPath);
                TryDeleteFile(rtLlPath);
            }
        }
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
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
