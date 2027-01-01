using System;
using System.Runtime.InteropServices;

namespace Eil2LlvmIr.Target;

public enum TargetOs
{
    Linux,
    MacOs,
    Windows,
    Wasi,
    Unknown
}

public enum TargetArch
{
    X86_64,
    AArch64,
    Wasm32,
    Unknown
}

public enum SysMode
{
    Libc,
    Syscall,
    Win32,
    Wasi
}

public enum EhMode
{
    Abort,
    Itanium,
    Seh
}

public enum GcMode
{
    None,
    Stub,
    Boehm
}

public enum EntryMode
{
    Exe,
    Lib,
    Freestanding
}

/// <summary>Resolved target triple, LLVM DataLayout, ABI properties, and default runtime modes.</summary>
public sealed class TargetSpec
{
    public required string Triple { get; init; }
    public required string DataLayout { get; init; }
    public required TargetOs Os { get; init; }
    public required TargetArch Arch { get; init; }
    public required int PointerBits { get; init; }
    public required SysMode DefaultSysMode { get; init; }
    public required string DefaultCallingConv { get; init; }
    public required bool SupportsRawSyscall { get; init; }

    public int PointerBytes => PointerBits / 8;
    public string SizeIntType => PointerBits == 32 ? "i32" : "i64";
    public int MaxRegReturnBytes => Arch == TargetArch.X86_64 && Os == TargetOs.Windows ? 8 : 16;

    public static TargetSpec HostDefault()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return Parse("x86_64-pc-windows-msvc");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return Parse(RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "aarch64-apple-darwin"
                : "x86_64-apple-darwin");
        return Parse(RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "aarch64-unknown-linux-gnu"
            : "x86_64-unknown-linux-gnu");
    }

    public static bool TryParse(string? rawTriple, out TargetSpec? spec, out string? error)
    {
        if (string.IsNullOrWhiteSpace(rawTriple))
        {
            spec = HostDefault();
            error = null;
            return true;
        }

        string norm = rawTriple.Trim().ToLowerInvariant();
        if (norm is "x86_64-unknown-linux-gnu" or "x86_64-linux-gnu" or "x86_64-linux-musl" or "linux-x64")
        {
            spec = new TargetSpec
            {
                Triple = norm.StartsWith("x86_64-", StringComparison.Ordinal) ? norm : "x86_64-unknown-linux-gnu",
                DataLayout = "e-m:e-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128",
                Os = TargetOs.Linux,
                Arch = TargetArch.X86_64,
                PointerBits = 64,
                DefaultSysMode = SysMode.Libc,
                DefaultCallingConv = "ccc",
                SupportsRawSyscall = true
            };
            error = null;
            return true;
        }

        if (norm is "aarch64-unknown-linux-gnu" or "aarch64-linux-gnu" or "aarch64-linux-musl" or "linux-arm64")
        {
            spec = new TargetSpec
            {
                Triple = norm.StartsWith("aarch64-", StringComparison.Ordinal) ? norm : "aarch64-unknown-linux-gnu",
                DataLayout = "e-m:e-i8:8:32-i16:16:32-i64:64-i128:128-n32:64-S128",
                Os = TargetOs.Linux,
                Arch = TargetArch.AArch64,
                PointerBits = 64,
                DefaultSysMode = SysMode.Libc,
                DefaultCallingConv = "ccc",
                SupportsRawSyscall = true
            };
            error = null;
            return true;
        }

        if (norm is "x86_64-apple-darwin" or "osx-x64")
        {
            spec = new TargetSpec
            {
                Triple = "x86_64-apple-darwin",
                DataLayout = "e-m:o-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128",
                Os = TargetOs.MacOs,
                Arch = TargetArch.X86_64,
                PointerBits = 64,
                DefaultSysMode = SysMode.Libc,
                DefaultCallingConv = "ccc",
                SupportsRawSyscall = false
            };
            error = null;
            return true;
        }

        if (norm is "aarch64-apple-darwin" or "arm64-apple-darwin" or "osx-arm64")
        {
            spec = new TargetSpec
            {
                Triple = "aarch64-apple-darwin",
                DataLayout = "e-m:o-i64:64-i128:128-n32:64-S128",
                Os = TargetOs.MacOs,
                Arch = TargetArch.AArch64,
                PointerBits = 64,
                DefaultSysMode = SysMode.Libc,
                DefaultCallingConv = "ccc",
                SupportsRawSyscall = false
            };
            error = null;
            return true;
        }

        if (norm is "x86_64-pc-windows-msvc" or "win-x64")
        {
            spec = new TargetSpec
            {
                Triple = "x86_64-pc-windows-msvc",
                DataLayout = "e-m:w-p270:32:32-p271:32:32-p272:64:64-i64:64-i128:128-f80:128-n8:16:32:64-S128",
                Os = TargetOs.Windows,
                Arch = TargetArch.X86_64,
                PointerBits = 64,
                DefaultSysMode = SysMode.Win32,
                DefaultCallingConv = "win64cc",
                SupportsRawSyscall = false
            };
            error = null;
            return true;
        }

        if (norm is "wasm32-wasi" or "wasm32-wasip1")
        {
            spec = new TargetSpec
            {
                Triple = norm,
                DataLayout = "e-m:e-p:32:32-p10:8:8-p20:8:8-i64:64-n32:64-S128-ni:1:10:20",
                Os = TargetOs.Wasi,
                Arch = TargetArch.Wasm32,
                PointerBits = 32,
                DefaultSysMode = SysMode.Wasi,
                DefaultCallingConv = "ccc",
                SupportsRawSyscall = false
            };
            error = null;
            return true;
        }

        spec = null;
        error = $"Unsupported target triple '{rawTriple}'. Supported: x86_64-unknown-linux-gnu, aarch64-unknown-linux-gnu, x86_64-apple-darwin, aarch64-apple-darwin, x86_64-pc-windows-msvc, wasm32-wasi.";
        return false;
    }

    public static TargetSpec Parse(string? rawTriple)
        => TryParse(rawTriple, out var spec, out var err) && spec is not null
            ? spec
            : throw new ArgumentException(err ?? "Invalid target triple.", nameof(rawTriple));

    /// <summary>Builds the default set of deferred <c>#if</c>/<c>target.defined</c> symbols for this target and runtime mode.</summary>
    public System.Collections.Generic.HashSet<string> BuildDefaultDefines(SysMode sysMode, System.Collections.Generic.IEnumerable<string>? extraDefines = null)
    {
        var defs = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        switch (Os)
        {
            case TargetOs.Linux: defs.Add("LINUX"); break;
            case TargetOs.MacOs: defs.Add("MACOS"); break;
            case TargetOs.Windows: defs.Add("WINDOWS"); break;
            case TargetOs.Wasi: defs.Add("WASI"); break;
        }
        switch (Arch)
        {
            case TargetArch.X86_64: defs.Add("X86_64"); break;
            case TargetArch.AArch64: defs.Add("AARCH64"); break;
            case TargetArch.Wasm32: defs.Add("WASM32"); break;
        }
        switch (sysMode)
        {
            case SysMode.Libc: defs.Add("LIBC"); break;
            case SysMode.Syscall: defs.Add("SYSCALL"); break;
            case SysMode.Win32: defs.Add("WIN32"); break;
            case SysMode.Wasi: defs.Add("WASI_SYS"); break;
        }
        if (extraDefines is not null)
        {
            foreach (string d in extraDefines)
            {
                if (!string.IsNullOrWhiteSpace(d))
                    defs.Add(d.Trim());
            }
        }
        return defs;
    }

    /// <summary>Returns whether a <c>Std.System.Platform.&lt;OS&gt;</c> (or legacy <c>Std.Runtime.Platform.&lt;OS&gt;</c>) struct name is a non-target OS.</summary>
    public bool IsNonTargetPlatformStruct(string? nsPath, string? typeName)
    {
        if ((!string.Equals(nsPath, "Std.System.Platform", StringComparison.Ordinal) &&
             !string.Equals(nsPath, "Std.Runtime.Platform", StringComparison.Ordinal)) ||
            string.IsNullOrEmpty(typeName))
            return false;
        return typeName switch
        {
            "Linux" => Os != TargetOs.Linux,
            "MacOs" => Os != TargetOs.MacOs,
            "Windows" => Os != TargetOs.Windows,
            "Wasi" => Os != TargetOs.Wasi,
            _ => false
        };
    }
}

