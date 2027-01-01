using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Stable, backend-agnostic 3-function C-ABI exports for the NativeAOT shared plugin (<c>libeisho-llvm</c>).
/// Matches <c>Maho.Server.BackendPluginHost</c> byte-for-byte with zero managed objects crossing the boundary.
/// </summary>
public static unsafe class LlvmCBackendExports
{
    public const uint AbiVersion = 1;
    public const byte FlagVerifyIr = 1 << 0;
    public const byte FlagInternalize = 1 << 1;
    public const byte FlagEmitReflection = 1 << 2;
    public const byte FlagNoReflection = 1 << 3;
    public const byte FlagIsLibraryBuild = 1 << 4;
    public const byte FlagEmitRuntime = 1 << 5;

    private static readonly byte[] BackendNameUtf8 = Encoding.UTF8.GetBytes("eisho-llvm");
    private static readonly byte[] BackendVersionUtf8 = Encoding.UTF8.GetBytes("0.1.0");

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

    private sealed class ResultBuffers
    {
        public readonly List<nint> Allocs = [];

        public byte* AllocUtf8(string s, out uint len)
        {
            if (string.IsNullOrEmpty(s))
            {
                len = 0;
                return null;
            }
            int byteCount = Encoding.UTF8.GetByteCount(s);
            byte* p = (byte*)NativeMemory.Alloc((nuint)byteCount);
            Encoding.UTF8.GetBytes(s, new Span<byte>(p, byteCount));
            Allocs.Add((nint)p);
            len = (uint)byteCount;
            return p;
        }

        public void FreeAll()
        {
            for (int i = 0; i < Allocs.Count; i++)
                NativeMemory.Free((void*)Allocs[i]);
            Allocs.Clear();
        }
    }

    private static readonly nint StaticNamePtr;
    private static readonly nint StaticVersionPtr;

    static LlvmCBackendExports()
    {
        StaticNamePtr = (nint)NativeMemory.Alloc((nuint)BackendNameUtf8.Length);
        BackendNameUtf8.CopyTo(new Span<byte>((void*)StaticNamePtr, BackendNameUtf8.Length));
        StaticVersionPtr = (nint)NativeMemory.Alloc((nuint)BackendVersionUtf8.Length);
        BackendVersionUtf8.CopyTo(new Span<byte>((void*)StaticVersionPtr, BackendVersionUtf8.Length));
    }

    [UnmanagedCallersOnly(EntryPoint = "eisho_backend_get_info")]
    public static int GetInfo(EishoBackendInfo* outInfo)
    {
        if (outInfo == null) return -1;
        outInfo->AbiVersion = AbiVersion;
        outInfo->NameUtf8 = (byte*)StaticNamePtr;
        outInfo->NameLen = (uint)BackendNameUtf8.Length;
        outInfo->VersionUtf8 = (byte*)StaticVersionPtr;
        outInfo->VersionLen = (uint)BackendVersionUtf8.Length;
        outInfo->SupportedOutputsMask = (1u << 0) | (1u << 1) | (1u << 2);
        return 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "eisho_backend_free_result")]
    public static void FreeResult(EishoCompileResult* result)
    {
        if (result == null) return;
        if (result->InternalHandle != 0)
        {
            var gch = GCHandle.FromIntPtr(result->InternalHandle);
            if (gch.Target is ResultBuffers bufs)
                bufs.FreeAll();
            gch.Free();
            result->InternalHandle = 0;
        }
        result->DiagsPtr = null;
        result->DiagsCount = 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "eisho_backend_compile")]
    public static int Compile(EishoCompileRequest* req, EishoCompileResult* outResult)
    {
        if (req == null || outResult == null)
            return -1;

        *outResult = default;
        var diags = new List<Eisho2Diag>();
        var bufs = new ResultBuffers();

        int Finalize(int code, long loweringTicks = 0, long optTicks = 0, long codegenTicks = 0)
        {
            outResult->StatusCode = code;
            outResult->LoweringTicks = (ulong)Math.Max(0, loweringTicks);
            outResult->BackendOptTicks = (ulong)Math.Max(0, optTicks);
            outResult->CodegenTicks = (ulong)Math.Max(0, codegenTicks);
            if (diags.Count > 0)
            {
                var arr = (EishoDiagnostic*)NativeMemory.Alloc((nuint)(diags.Count * sizeof(EishoDiagnostic)));
                bufs.Allocs.Add((nint)arr);
                for (int i = 0; i < diags.Count; i++)
                {
                    arr[i] = new EishoDiagnostic
                    {
                        CodeUtf8 = bufs.AllocUtf8(diags[i].Code, out uint cLen),
                        CodeLen = cLen,
                        Severity = diags[i].Severity,
                        MessageUtf8 = bufs.AllocUtf8(diags[i].Message, out uint mLen),
                        MessageLen = mLen,
                        ContextUtf8 = bufs.AllocUtf8(diags[i].Context, out uint xLen),
                        ContextLen = xLen
                    };
                }
                outResult->DiagsPtr = arr;
                outResult->DiagsCount = (nuint)diags.Count;
            }
            outResult->InternalHandle = GCHandle.ToIntPtr(GCHandle.Alloc(bufs));
            return code;
        }

        try
        {
            if (req->AbiVersion != AbiVersion)
            {
                diags.Add(new("EI1010", 2, $"ABI version mismatch (expected {AbiVersion}, got {req->AbiVersion}).", "eisho-llvm"));
                return Finalize(2);
            }

            // Read opaque key/value backend options (only the plugin knows about LLVM keys).
            var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (nuint i = 0; i < req->OptionsCount; i++)
            {
                string key = DecodeUtf8(req->OptionsPtr[i].KeyUtf8, req->OptionsPtr[i].KeyLen);
                string val = DecodeUtf8(req->OptionsPtr[i].ValueUtf8, req->OptionsPtr[i].ValueLen);
                if (key.Length > 0)
                    opts[key] = val;
            }

            opts.TryGetValue("lib_path", out string? libPath);
            uint majorVer = 0;
            if (opts.TryGetValue("major_version", out string? majorStr) && !string.IsNullOrWhiteSpace(majorStr))
                _ = uint.TryParse(majorStr, out majorVer);
            string cpu = opts.TryGetValue("cpu", out string? cpuVal) ? cpuVal : string.Empty;
            string features = opts.TryGetValue("features", out string? featVal) ? featVal : string.Empty;

            if (!LlvmCApi.TryLoad(libPath ?? string.Empty, majorVer, out var api, out string? loadErr) || api is null)
            {
                diags.Add(new("EI1010", 2, loadErr ?? "Failed to load LLVM runtime library.", "eisho-llvm"));
                return Finalize(3);
            }

            string triple = DecodeUtf8(req->TargetTripleUtf8, req->TargetTripleLen);
            if (!TargetSpec.TryParse(string.IsNullOrWhiteSpace(triple) ? null : triple, out var target, out string? tErr) || target is null)
            {
                diags.Add(new(DiagnosticCodes.InvalidTargetOrOption, 2, tErr ?? "Invalid target triple.", "eisho-llvm"));
                return Finalize(2);
            }

            string outPath = DecodeUtf8(req->OutputPathUtf8, req->OutputPathLen);
            string rtOutPath = DecodeUtf8(req->RtOutputPathUtf8, req->RtOutputPathLen);
            bool emitRtOnly = opts.TryGetValue("emit_rt_only", out string? rtOnlyVal) &&
                              string.Equals(rtOnlyVal, "true", StringComparison.OrdinalIgnoreCase);

            if (req->RootEimPtr == null || req->RootEimLen == 0)
            {
                diags.Add(new(DiagnosticCodes.InvalidTargetOrOption, 2, "Root .eim buffer is empty.", "eisho-llvm"));
                return Finalize(2);
            }

            byte[] rootBytes = new byte[(int)req->RootEimLen];
            new ReadOnlySpan<byte>(req->RootEimPtr, (int)req->RootEimLen).CopyTo(rootBytes);

            var deps = new List<(string Name, byte[]? Bytes, string? Path)>((int)req->DepsCount);
            for (nuint i = 0; i < req->DepsCount; i++)
            {
                var d = req->DepsPtr[i];
                string dName = DecodeUtf8(d.NameUtf8, d.NameLen);
                string dPath = DecodeUtf8(d.PathUtf8, d.PathLen);
                byte[]? dBytes = null;
                if (d.BytesPtr != null && d.BytesLen > 0)
                {
                    dBytes = new byte[(int)d.BytesLen];
                    new ReadOnlySpan<byte>(d.BytesPtr, (int)d.BytesLen).CopyTo(dBytes);
                }
                deps.Add((dName, dBytes, string.IsNullOrEmpty(dPath) ? null : dPath));
            }

            string searchPath = DecodeUtf8(req->SearchPathUtf8, req->SearchPathLen);
            var searchPaths = string.IsNullOrWhiteSpace(searchPath) ? Array.Empty<string>() : [searchPath];

            long lowerStart = Stopwatch.GetTimestamp();
            var graph = ModuleGraph.LoadFromMemory(rootBytes, "root.eim", deps, searchPaths);
            var sysMode = (SysMode)req->SysMode;
            var ehMode = (EhMode)req->EhMode;
            var entryMode = (req->Flags & FlagIsLibraryBuild) != 0 ? EntryMode.Lib : EntryMode.Exe;

            var ctx = api.CreateContext();
            try
            {
                var rtMod = LlvmNativeRuntimeEmitter.Build(api, ctx, graph, target, sysMode, ehMode, entryMode);
                LlvmModuleRef targetMod = rtMod;
                bool ownsRt = true;
                bool ownsMain = false;
                LlvmModuleRef mainMod = default;
                try
                {
                    if ((req->Flags & FlagVerifyIr) != 0 && !api.VerifyModule(rtMod, out string? rtVerifyErr))
                    {
                        diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, rtVerifyErr ?? "Runtime module verification failed.", "eirt"));
                        return Finalize(1, Stopwatch.GetElapsedTime(lowerStart).Ticks);
                    }

                    if (!emitRtOnly)
                    {
                        var defines = new List<string>((int)req->DefinesCount);
                        for (nuint i = 0; i < req->DefinesCount; i++)
                        {
                            string def = DecodeUtf8(req->DefinesPtr[i].KeyUtf8, req->DefinesPtr[i].KeyLen);
                            if (!string.IsNullOrWhiteSpace(def)) defines.Add(def);
                        }
                        var activeDefines = target.BuildDefaultDefines(sysMode, defines);
                        var emitDiags = new List<Eil2LlvmIrDiagnostic>();
                        mainMod = LlvmNativeModuleEmitter.Build(
                            api, ctx, graph.Root, target, sysMode, ehMode, (GcMode)req->GcMode, emitDiags, graph, activeDefines,
                            isLibraryBuild: (req->Flags & FlagIsLibraryBuild) != 0,
                            internalize: (req->Flags & FlagInternalize) != 0,
                            emitReflection: (req->Flags & FlagEmitReflection) != 0,
                            noReflection: (req->Flags & FlagNoReflection) != 0);
                        ownsMain = true;
                        bool hasEmitErr = false;
                        foreach (var ed in emitDiags)
                        {
                            byte sev = ed.Severity switch
                            {
                                DiagnosticSeverity.Error => 2,
                                DiagnosticSeverity.Warning => 1,
                                _ => 0
                            };
                            if (sev >= 2) hasEmitErr = true;
                            diags.Add(new(ed.Code, sev, ed.Message, ed.Context ?? graph.Root.ModuleName));
                        }
                        if (hasEmitErr)
                            return Finalize(1, Stopwatch.GetElapsedTime(lowerStart).Ticks);

                        // If separate runtime output is not requested, link eirt in-memory via LLVMLinkModules2 (zero text).
                        if (string.IsNullOrWhiteSpace(rtOutPath))
                        {
                            ownsRt = false; // LLVMLinkModules2 takes ownership of rtMod.
                            if (!api.LinkModules2(mainMod, rtMod))
                            {
                                diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, "LLVMLinkModules2 failed while merging runtime module.", graph.Root.ModuleName));
                                return Finalize(1, Stopwatch.GetElapsedTime(lowerStart).Ticks);
                            }
                        }
                        targetMod = mainMod;
                        if ((req->Flags & FlagVerifyIr) != 0 && !api.VerifyModule(targetMod, out string? vErr))
                        {
                            diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, vErr ?? "Module verification failed.", graph.Root.ModuleName));
                            return Finalize(1, Stopwatch.GetElapsedTime(lowerStart).Ticks);
                        }
                    }

                    long lowerTicks = Stopwatch.GetElapsedTime(lowerStart).Ticks;
                    long optStart = Stopwatch.GetTimestamp();
                    var (cgOpt, passPipeline) = MapOptLevel(req->OptLevel);
                    if (!api.TryCreateTargetMachine(target.Triple, cpu, features, cgOpt, LlvmRelocMode.Pic, out var tm, out string? tmErr))
                    {
                        diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, tmErr ?? "Failed to create LLVM TargetMachine.", target.Triple));
                        return Finalize(1, lowerTicks);
                    }
                    try
                    {
                        if (!api.RunPasses(targetMod, passPipeline, tm, out string? pErr))
                        {
                            diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, pErr ?? "LLVM optimization pass pipeline failed.", passPipeline));
                            return Finalize(1, lowerTicks);
                        }
                        if (ownsMain && !string.IsNullOrWhiteSpace(rtOutPath) && !api.RunPasses(rtMod, passPipeline, tm, out string? rpErr))
                        {
                            diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, rpErr ?? "LLVM optimization pass pipeline failed for runtime module.", passPipeline));
                            return Finalize(1, lowerTicks);
                        }
                        long optTicks = Stopwatch.GetElapsedTime(optStart).Ticks;

                        long cgStart = Stopwatch.GetTimestamp();
                        string dest = emitRtOnly && !string.IsNullOrWhiteSpace(rtOutPath) ? rtOutPath : outPath;
                        if (string.IsNullOrWhiteSpace(dest))
                        {
                            diags.Add(new(DiagnosticCodes.InvalidTargetOrOption, 2, "Missing output path.", "eisho-llvm"));
                            return Finalize(2, lowerTicks, optTicks);
                        }

                        bool EmitModuleTo(LlvmModuleRef m, string path)
                        {
                            string? dir = Path.GetDirectoryName(path);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            return req->OutputKind switch
                            {
                                0 => api.EmitToFile(tm, m, path, LlvmCodeGenFileType.ObjectFile, out string? eErr) || AddErr(diags, eErr, path),
                                1 => api.WriteBitcodeToFile(m, path) || AddErr(diags, "Failed to write LLVM bitcode.", path),
                                2 => api.PrintModuleToFile(m, path, out string? prErr) || AddErr(diags, prErr, path),
                                _ => AddErr(diags, $"Unsupported output kind {req->OutputKind}.", path)
                            };
                        }

                        bool emitOk = EmitModuleTo(targetMod, dest);
                        if (emitOk && ownsMain && !string.IsNullOrWhiteSpace(rtOutPath))
                            emitOk = EmitModuleTo(rtMod, rtOutPath);

                        long cgTicks = Stopwatch.GetElapsedTime(cgStart).Ticks;
                        return Finalize(emitOk ? 0 : 1, lowerTicks, optTicks, cgTicks);
                    }
                    finally
                    {
                        api.DisposeTargetMachine(tm);
                    }
                }
                finally
                {
                    if (ownsMain) api.DisposeModule(mainMod);
                    if (ownsRt) api.DisposeModule(rtMod);
                }
            }
            finally
            {
                api.DisposeContext(ctx);
            }
        }
        catch (Exception ex)
        {
            diags.Add(new("EI1099", 2, ex.Message, "eisho-llvm"));
            return Finalize(1);
        }
    }

    private readonly record struct Eisho2Diag(string Code, byte Severity, string Message, string Context);

    private static bool AddErr(List<Eisho2Diag> diags, string? msg, string ctx)
    {
        diags.Add(new(DiagnosticCodes.IrVerificationFailed, 2, msg ?? "Backend emit failed.", ctx));
        return false;
    }

    private static (LlvmCodeGenOptLevel Opt, string Pipeline) MapOptLevel(byte optLevel) => optLevel switch
    {
        1 => (LlvmCodeGenOptLevel.Less, "default<O1>"),
        2 => (LlvmCodeGenOptLevel.Default, "default<O2>"),
        3 => (LlvmCodeGenOptLevel.Aggressive, "default<O3>"),
        4 => (LlvmCodeGenOptLevel.Default, "default<Os>"),
        5 => (LlvmCodeGenOptLevel.Default, "default<Oz>"),
        _ => (LlvmCodeGenOptLevel.None, "default<O0>")
    };

    private static string DecodeUtf8(byte* ptr, uint len)
        => ptr == null || len == 0 ? string.Empty : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(ptr, (int)len));
}

