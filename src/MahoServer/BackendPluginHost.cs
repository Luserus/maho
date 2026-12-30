using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Maho.Server;

/// <summary>Backend execution policy selected by the driver or build manager.</summary>
public enum CompilerBackendMode : byte
{
    Auto = 0,
    Plugin = 1,
    Cli = 2
}

/// <summary>Backend-agnostic output artifact kind requested from a codegen plugin.</summary>
public enum CompilerBackendOutputKind : byte
{
    Object = 0,
    Bitcode = 1,
    IrText = 2
}

/// <summary>Backend-agnostic compilation request forwarded to an external codegen plugin.</summary>
public sealed record CompilerBackendOptions
{
    public CompilerBackendMode Mode { get; init; } = CompilerBackendMode.Auto;
    public string? PluginPath { get; init; }
    public string? OutputPath { get; init; }
    public string? RtOutputPath { get; init; }
    public string? SearchPath { get; init; }
    public string? TargetTriple { get; init; }
    public CompilerBackendOutputKind OutputKind { get; init; } = CompilerBackendOutputKind.Object;
    public byte OptLevel { get; init; }
    public byte SysMode { get; init; }
    public byte EhMode { get; init; }
    public byte GcMode { get; init; }
    public bool VerifyIr { get; init; } = true;
    public bool Internalize { get; init; }
    public bool EmitReflection { get; init; }
    public bool NoReflection { get; init; }
    public bool IsLibraryBuild { get; init; }
    public bool EmitRuntime { get; init; }
    public IReadOnlyDictionary<string, string> Options { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>Diagnostic returned by a backend plugin across the C ABI.</summary>
public sealed record BackendPluginDiagnostic(string Code, byte Severity, string Message, string Context);

/// <summary>Outcome of invoking a backend plugin in memory.</summary>
public sealed record BackendPluginCompileResult(
    bool Success,
    int StatusCode,
    IReadOnlyList<BackendPluginDiagnostic> Diagnostics,
    long LoweringTicks,
    long BackendOptTicks,
    long CodegenTicks);

/// <summary>
/// Stable, backend-agnostic 3-function C-ABI host contract for in-memory code generation plugins:
/// <c>eisho_backend_get_info</c>, <c>eisho_backend_compile</c>, and <c>eisho_backend_free_result</c>.
/// </summary>
public sealed unsafe class BackendPluginHost
{
    public const uint AbiVersion = 1;

    public const byte FlagVerifyIr = 1 << 0;
    public const byte FlagInternalize = 1 << 1;
    public const byte FlagEmitReflection = 1 << 2;
    public const byte FlagNoReflection = 1 << 3;
    public const byte FlagIsLibraryBuild = 1 << 4;
    public const byte FlagEmitRuntime = 1 << 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoBackendInfo
    {
        public uint AbiVersion;
        public byte* NameUtf8;
        public uint NameLen;
        public byte* VersionUtf8;
        public uint VersionLen;
        public uint SupportedOutputsMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoUtf8Pair
    {
        public byte* KeyUtf8;
        public uint KeyLen;
        public byte* ValueUtf8;
        public uint ValueLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoDepBuffer
    {
        public byte* NameUtf8;
        public uint NameLen;
        public byte* BytesPtr;
        public nuint BytesLen;
        public byte* PathUtf8;
        public uint PathLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoDiagnostic
    {
        public byte* CodeUtf8;
        public uint CodeLen;
        public byte Severity;
        public byte* MessageUtf8;
        public uint MessageLen;
        public byte* ContextUtf8;
        public uint ContextLen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoCompileRequest
    {
        public uint AbiVersion;
        public byte* RootEimPtr;
        public nuint RootEimLen;
        public EishoDepBuffer* DepsPtr;
        public nuint DepsCount;
        public byte* SearchPathUtf8;
        public uint SearchPathLen;
        public byte* TargetTripleUtf8;
        public uint TargetTripleLen;
        public byte* OutputPathUtf8;
        public uint OutputPathLen;
        public byte* RtOutputPathUtf8;
        public uint RtOutputPathLen;
        public byte OutputKind;
        public byte OptLevel;
        public byte SysMode;
        public byte EhMode;
        public byte GcMode;
        public byte Flags;
        public EishoUtf8Pair* DefinesPtr;
        public nuint DefinesCount;
        public EishoUtf8Pair* OptionsPtr;
        public nuint OptionsCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EishoCompileResult
    {
        public int StatusCode;
        public EishoDiagnostic* DiagsPtr;
        public nuint DiagsCount;
        public ulong LoweringTicks;
        public ulong BackendOptTicks;
        public ulong CodegenTicks;
        public nint InternalHandle;
    }

    private sealed class LoadedPlugin
    {
        public required nint Handle;
        public required delegate* unmanaged[Cdecl]<EishoBackendInfo*, int> GetInfo;
        public required delegate* unmanaged[Cdecl]<EishoCompileRequest*, EishoCompileResult*, int> Compile;
        public required delegate* unmanaged[Cdecl]<EishoCompileResult*, void> FreeResult;
        public required uint ReportedAbiVersion;
        public required string Name;
        public required string Version;
        public required uint SupportedOutputsMask;
    }

    private static readonly Lock CacheLock = new();
    private static readonly Dictionary<string, LoadedPlugin> Cache = [with(StringComparer.Ordinal)];

    /// <summary>Loads (or retrieves cached) plugin at <paramref name="pluginPath"/> and verifies its ABI version.</summary>
    public static bool TryLoad(string pluginPath, out string? name, out string? version, out string? error)
    {
        if (TryGetOrLoad(pluginPath, out var plugin, out error) && plugin is not null)
        {
            name = plugin.Name;
            version = plugin.Version;
            return true;
        }
        name = null;
        version = null;
        return false;
    }

    /// <summary>Invokes the plugin's <c>eisho_backend_compile</c> export with in-memory module bytes and opaque options.</summary>
    public static BackendPluginCompileResult Compile(
        string pluginPath,
        byte[] rootEimBytes,
        IReadOnlyList<(string Name, byte[]? Bytes, string? Path)> deps,
        IReadOnlyList<string> defines,
        CompilerBackendOptions backendOptions)
    {
        if (!TryGetOrLoad(pluginPath, out var plugin, out string? loadErr) || plugin is null)
        {
            return new BackendPluginCompileResult(
                false, -1,
                [new BackendPluginDiagnostic("BK0001", 2, loadErr ?? "Failed to load backend plugin.", pluginPath)],
                0, 0, 0);
        }

        var pinnedBuffers = new List<byte[]>();
        var handles = new List<GCHandle>();

        byte* PinUtf8(string? s, out uint len)
        {
            if (string.IsNullOrEmpty(s))
            {
                len = 0;
                return null;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            pinnedBuffers.Add(bytes);
            var h = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            handles.Add(h);
            len = (uint)bytes.Length;
            return (byte*)h.AddrOfPinnedObject();
        }

        byte* PinBytes(byte[]? b, out nuint len)
        {
            if (b is null || b.Length == 0)
            {
                len = 0;
                return null;
            }
            var h = GCHandle.Alloc(b, GCHandleType.Pinned);
            handles.Add(h);
            len = (nuint)b.Length;
            return (byte*)h.AddrOfPinnedObject();
        }

        try
        {
            var depStructs = deps.Count > 0 ? new EishoDepBuffer[deps.Count] : [];
            for (int i = 0; i < deps.Count; i++)
            {
                depStructs[i] = new EishoDepBuffer
                {
                    NameUtf8 = PinUtf8(deps[i].Name, out uint nLen),
                    NameLen = nLen,
                    BytesPtr = PinBytes(deps[i].Bytes, out nuint bLen),
                    BytesLen = bLen,
                    PathUtf8 = PinUtf8(deps[i].Path, out uint pLen),
                    PathLen = pLen
                };
            }

            var defStructs = defines.Count > 0 ? new EishoUtf8Pair[defines.Count] : [];
            for (int i = 0; i < defines.Count; i++)
            {
                defStructs[i] = new EishoUtf8Pair
                {
                    KeyUtf8 = PinUtf8(defines[i], out uint kLen),
                    KeyLen = kLen,
                    ValueUtf8 = null,
                    ValueLen = 0
                };
            }

            var optStructs = backendOptions.Options.Count > 0 ? new EishoUtf8Pair[backendOptions.Options.Count] : [];
            int oi = 0;
            foreach (var (k, v) in backendOptions.Options)
            {
                optStructs[oi++] = new EishoUtf8Pair
                {
                    KeyUtf8 = PinUtf8(k, out uint kLen),
                    KeyLen = kLen,
                    ValueUtf8 = PinUtf8(v, out uint vLen),
                    ValueLen = vLen
                };
            }

            byte flags = 0;
            if (backendOptions.VerifyIr) flags |= FlagVerifyIr;
            if (backendOptions.Internalize) flags |= FlagInternalize;
            if (backendOptions.EmitReflection) flags |= FlagEmitReflection;
            if (backendOptions.NoReflection) flags |= FlagNoReflection;
            if (backendOptions.IsLibraryBuild) flags |= FlagIsLibraryBuild;
            if (backendOptions.EmitRuntime) flags |= FlagEmitRuntime;

            byte* rootPtr = PinBytes(rootEimBytes, out nuint rootLen);
            byte* searchPtr = PinUtf8(backendOptions.SearchPath, out uint searchLen);
            byte* triplePtr = PinUtf8(backendOptions.TargetTriple, out uint tripleLen);
            byte* outPtr = PinUtf8(backendOptions.OutputPath, out uint outLen);
            byte* rtOutPtr = PinUtf8(backendOptions.RtOutputPath, out uint rtOutLen);

            fixed (EishoDepBuffer* pDeps = depStructs)
            fixed (EishoUtf8Pair* pDefs = defStructs)
            fixed (EishoUtf8Pair* pOpts = optStructs)
            {
                var req = new EishoCompileRequest
                {
                    AbiVersion = AbiVersion,
                    RootEimPtr = rootPtr,
                    RootEimLen = rootLen,
                    DepsPtr = depStructs.Length > 0 ? pDeps : null,
                    DepsCount = (nuint)depStructs.Length,
                    SearchPathUtf8 = searchPtr,
                    SearchPathLen = searchLen,
                    TargetTripleUtf8 = triplePtr,
                    TargetTripleLen = tripleLen,
                    OutputPathUtf8 = outPtr,
                    OutputPathLen = outLen,
                    RtOutputPathUtf8 = rtOutPtr,
                    RtOutputPathLen = rtOutLen,
                    OutputKind = (byte)backendOptions.OutputKind,
                    OptLevel = backendOptions.OptLevel,
                    SysMode = backendOptions.SysMode,
                    EhMode = backendOptions.EhMode,
                    GcMode = backendOptions.GcMode,
                    Flags = flags,
                    DefinesPtr = defStructs.Length > 0 ? pDefs : null,
                    DefinesCount = (nuint)defStructs.Length,
                    OptionsPtr = optStructs.Length > 0 ? pOpts : null,
                    OptionsCount = (nuint)optStructs.Length
                };

                EishoCompileResult res = default;
                int callStatus = plugin.Compile(&req, &res);
                try
                {
                    var diags = new List<BackendPluginDiagnostic>((int)res.DiagsCount);
                    for (nuint i = 0; i < res.DiagsCount; i++)
                    {
                        var d = res.DiagsPtr[i];
                        diags.Add(new BackendPluginDiagnostic(
                            DecodeUtf8(d.CodeUtf8, d.CodeLen),
                            d.Severity,
                            DecodeUtf8(d.MessageUtf8, d.MessageLen),
                            DecodeUtf8(d.ContextUtf8, d.ContextLen)));
                    }

                    int status = callStatus != 0 ? callStatus : res.StatusCode;
                    return new BackendPluginCompileResult(
                        status == 0,
                        status,
                        diags,
                        (long)res.LoweringTicks,
                        (long)res.BackendOptTicks,
                        (long)res.CodegenTicks);
                }
                finally
                {
                    plugin.FreeResult(&res);
                }
            }
        }
        finally
        {
            for (int i = 0; i < handles.Count; i++)
                handles[i].Free();
        }
    }

    private static string DecodeUtf8(byte* ptr, uint len)
        => ptr == null || len == 0 ? string.Empty : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, (int)len));

    private static bool TryGetOrLoad(string pluginPath, out LoadedPlugin? plugin, out string? error)
    {
        if (string.IsNullOrWhiteSpace(pluginPath))
        {
            plugin = null;
            error = "Backend plugin path is empty.";
            return false;
        }

        string fullPath = Path.GetFullPath(pluginPath);
        lock (CacheLock)
        {
            if (Cache.TryGetValue(fullPath, out plugin))
            {
                error = null;
                return true;
            }

            if (!File.Exists(fullPath))
            {
                plugin = null;
                error = $"Backend plugin not found: '{fullPath}'.";
                return false;
            }

            if (!NativeLibrary.TryLoad(fullPath, out nint handle))
            {
                plugin = null;
                error = $"Failed to load backend plugin '{fullPath}'.";
                return false;
            }

            if (!NativeLibrary.TryGetExport(handle, "eisho_backend_get_info", out nint pGetInfo) ||
                !NativeLibrary.TryGetExport(handle, "eisho_backend_compile", out nint pCompile) ||
                !NativeLibrary.TryGetExport(handle, "eisho_backend_free_result", out nint pFree))
            {
                NativeLibrary.Free(handle);
                plugin = null;
                error = $"Backend plugin '{fullPath}' does not export the required 3 C-ABI symbols.";
                return false;
            }

            var getInfo = (delegate* unmanaged[Cdecl]<EishoBackendInfo*, int>)pGetInfo;
            EishoBackendInfo info = default;
            if (getInfo(&info) != 0 || info.AbiVersion != AbiVersion)
            {
                NativeLibrary.Free(handle);
                plugin = null;
                error = $"Backend plugin '{fullPath}' ABI version mismatch (expected {AbiVersion}, got {info.AbiVersion}).";
                return false;
            }

            plugin = new LoadedPlugin
            {
                Handle = handle,
                GetInfo = getInfo,
                Compile = (delegate* unmanaged[Cdecl]<EishoCompileRequest*, EishoCompileResult*, int>)pCompile,
                FreeResult = (delegate* unmanaged[Cdecl]<EishoCompileResult*, void>)pFree,
                ReportedAbiVersion = info.AbiVersion,
                Name = DecodeUtf8(info.NameUtf8, info.NameLen),
                Version = DecodeUtf8(info.VersionUtf8, info.VersionLen),
                SupportedOutputsMask = info.SupportedOutputsMask
            };
            Cache[fullPath] = plugin;
            error = null;
            return true;
        }
    }
}

