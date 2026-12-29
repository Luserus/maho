using System;
using System.Collections.Generic;
using System.IO;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr;

/// <summary>CLI entry point for <c>eil2llvmir</c> (lowers unified <c>.eim</c> modules to LLVM IR and <c>eirt.ll</c>).</summary>
public static class Program
{
    /// <summary>Parses CLI arguments and runs the <c>eil2llvmir</c> lowering pipeline.</summary>
    public static int Main(string[] args)
    {
        string? inputPath = null;
        string? outputPath = null;
        string? emitRtPath = null;
        string? targetTriple = null;
        string? sysModeArg = null;
        string? ehArg = null;
        string? gcArg = null;
        string? entryModeArg = null;
        bool verifyIr = false;
        bool dumpMono = false;
        bool internalize = false;
        bool verbose = false;
        bool moduleTimingsFlag = false;
        bool emitReflection = false;
        bool noReflection = false;
        var searchPaths = new List<string>();
        var extraDefines = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                case "-o":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for -o."); return 2; }
                    outputPath = args[++i];
                    break;
                case "-L":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for -L."); return 2; }
                    searchPaths.Add(args[++i]);
                    break;
                case "--output" or "--emit-rt" or "--search-path" or "--target" or "--sys-mode" or "--eh" or "--gc" or "--entry-mode" or "--verbosity" or "--define":
                    Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 2;
                case string opt when opt.StartsWith("--define=", StringComparison.Ordinal):
                    string defSym = opt["--define=".Length..];
                    if (string.IsNullOrEmpty(defSym)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --define=."); return 2; }
                    extraDefines.Add(defSym);
                    break;
                case string opt when opt.StartsWith("--output=", StringComparison.Ordinal):
                    outputPath = opt["--output=".Length..];
                    if (string.IsNullOrEmpty(outputPath)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --output=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--emit-rt=", StringComparison.Ordinal):
                    emitRtPath = opt["--emit-rt=".Length..];
                    if (string.IsNullOrEmpty(emitRtPath)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --emit-rt=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--search-path=", StringComparison.Ordinal):
                    string sp = opt["--search-path=".Length..];
                    if (string.IsNullOrEmpty(sp)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --search-path=."); return 2; }
                    searchPaths.Add(sp);
                    break;
                case string opt when opt.StartsWith("--target=", StringComparison.Ordinal):
                    targetTriple = opt["--target=".Length..];
                    if (string.IsNullOrEmpty(targetTriple)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --target=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--sys-mode=", StringComparison.Ordinal):
                    sysModeArg = opt["--sys-mode=".Length..];
                    if (string.IsNullOrEmpty(sysModeArg)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --sys-mode=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--eh=", StringComparison.Ordinal):
                    ehArg = opt["--eh=".Length..];
                    if (string.IsNullOrEmpty(ehArg)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --eh=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--gc=", StringComparison.Ordinal):
                    gcArg = opt["--gc=".Length..];
                    if (string.IsNullOrEmpty(gcArg)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --gc=."); return 2; }
                    break;
                case string opt when opt.StartsWith("--entry-mode=", StringComparison.Ordinal):
                    entryModeArg = opt["--entry-mode=".Length..];
                    if (string.IsNullOrEmpty(entryModeArg)) { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Missing value for --entry-mode=."); return 2; }
                    break;
                case "--verify-ir":
                    verifyIr = true;
                    break;
                case "--dump-mono":
                    dumpMono = true;
                    break;
                case "--internalize":
                    internalize = true;
                    break;
                case "--emit-reflection":
                    emitReflection = true;
                    break;
                case "--no-reflection":
                    noReflection = true;
                    break;
                case string vEq when vEq.StartsWith("--verbosity=", StringComparison.OrdinalIgnoreCase):
                    string vVal = vEq["--verbosity=".Length..];
                    if (vVal.Equals("verbose", StringComparison.OrdinalIgnoreCase)) verbose = true;
                    else if (vVal.Equals("none", StringComparison.OrdinalIgnoreCase) || vVal.Equals("quiet", StringComparison.OrdinalIgnoreCase)) verbose = false;
                    else { Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Invalid value '{vVal}' for --verbosity (expected 'none' or 'verbose')."); return 2; }
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--quiet" or "-q":
                    verbose = false;
                    break;
                case "--module-timings":
                    moduleTimingsFlag = true;
                    break;
                default:
                    if (arg != "-" && arg.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Unknown option '{arg}'.");
                        return 2;
                    }
                    if (inputPath is null)
                        inputPath = arg;
                    else
                    {
                        Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Unexpected extra argument '{arg}'.");
                        return 2;
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            PrintUsage();
            return 2;
        }

        if (!TargetSpec.TryParse(targetTriple, out var target, out string? targetErr) || target is null)
        {
            Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: {targetErr}");
            return 2;
        }

        SysMode sysMode = target.DefaultSysMode;
        if (!string.IsNullOrEmpty(sysModeArg))
        {
            switch (sysModeArg.ToLowerInvariant())
            {
                case "libc": sysMode = SysMode.Libc; break;
                case "syscall":
                    if (!target.SupportsRawSyscall)
                    {
                        Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: --sys-mode=syscall is not supported for target '{target.Triple}'.");
                        return 2;
                    }
                    sysMode = SysMode.Syscall;
                    break;
                case "win32": sysMode = SysMode.Win32; break;
                case "wasi": sysMode = SysMode.Wasi; break;
                default:
                    Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Invalid --sys-mode '{sysModeArg}'.");
                    return 2;
            }
        }

        EhMode ehMode = EhMode.Abort;
        if (!string.IsNullOrEmpty(ehArg))
        {
            switch (ehArg.ToLowerInvariant())
            {
                case "abort": ehMode = EhMode.Abort; break;
                case "itanium": ehMode = EhMode.Itanium; break;
                case "seh": ehMode = EhMode.Seh; break;
                default:
                    Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Invalid --eh '{ehArg}'.");
                    return 2;
            }
        }

        GcMode gcMode = GcMode.None;
        if (!string.IsNullOrEmpty(gcArg))
        {
            switch (gcArg.ToLowerInvariant())
            {
                case "none": gcMode = GcMode.None; break;
                case "stub": gcMode = GcMode.Stub; break;
                case "boehm": gcMode = GcMode.Boehm; break;
                default:
                    Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Invalid --gc '{gcArg}'.");
                    return 2;
            }
        }

        EntryMode entryMode = EntryMode.Exe;
        if (!string.IsNullOrEmpty(entryModeArg))
        {
            switch (entryModeArg.ToLowerInvariant())
            {
                case "exe": entryMode = EntryMode.Exe; break;
                case "lib": entryMode = EntryMode.Lib; break;
                case "freestanding": entryMode = EntryMode.Freestanding; break;
                default:
                    Console.Error.WriteLine($"error {DiagnosticCodes.InvalidTargetOrOption}: Invalid --entry-mode '{entryModeArg}'.");
                    return 2;
            }
        }

        try
        {
            var graph = ModuleGraph.Load(inputPath, searchPaths);
            var diagnostics = new List<Eil2LlvmIrDiagnostic>();

            var moduleEmitter = new LlvmModuleEmitter();
            var moduleTimings = moduleTimingsFlag ? new Dictionary<string, TimeSpan>(StringComparer.Ordinal) : null;
            var activeDefines = target.BuildDefaultDefines(sysMode, extraDefines);
            string moduleIr = moduleEmitter.Emit(graph.Root, target, sysMode, ehMode, gcMode, diagnostics, graph, moduleTimings, activeDefines, isLibraryBuild: entryMode == EntryMode.Lib, internalize: internalize, emitReflection: emitReflection, noReflection: noReflection);

            if (verifyIr)
                diagnostics.AddRange(LlvmIrVerifier.Verify(moduleIr, graph.Root.ModuleName));

            string? rtIr = null;
            if (!string.IsNullOrEmpty(emitRtPath))
            {
                var rtEmitter = new LlvmRuntimeEmitter();
                rtIr = LlvmRuntimeEmitter.Emit(graph, target, sysMode, ehMode, entryMode);
                if (verifyIr)
                    diagnostics.AddRange(LlvmIrVerifier.Verify(rtIr, "eirt.ll"));
            }

            bool hasErrors = false;
            foreach (var d in diagnostics)
            {
                Console.Error.WriteLine(d.ToString());
                if (d.Severity == DiagnosticSeverity.Error)
                    hasErrors = true;
            }

            if (hasErrors)
                return 1;

            if (dumpMono || verbose)
            {
                Console.Error.WriteLine($"info: module='{graph.Root.ModuleName}', deps={graph.Dependencies.Count}, target='{target.Triple}', sys-mode={sysMode}");
                foreach (var dep in graph.Dependencies)
                    Console.Error.WriteLine($"info:   dep '{dep.ModuleName}' ({dep.Path})");
            }

            if (moduleTimings is not null)
            {
                foreach (var (modName, elapsed) in moduleTimings)
                    Console.Error.WriteLine($"info-timing: {modName}|{elapsed.Ticks}");
            }

            string resolvedOut = ResolveOutputPath(outputPath, inputPath, graph.Root.ModuleName, ".ll");
            WriteText(resolvedOut, moduleIr);

            if (rtIr is not null && !string.IsNullOrEmpty(emitRtPath))
                WriteText(emitRtPath, rtIr);

            return 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException or IOException)
        {
            Console.Error.WriteLine($"error {DiagnosticCodes.InputError}: {ex.Message}");
            return 1;
        }
    }

    private static string ResolveOutputPath(string? outputOption, string inputPath, string moduleName, string extension)
    {
        if (outputOption == "-")
            return "-";

        string defaultFileName = NameUtils.ToKebabCase(moduleName) + extension;
        if (string.IsNullOrWhiteSpace(outputOption))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(inputPath));
            return Path.Combine(dir ?? Directory.GetCurrentDirectory(), defaultFileName);
        }

        bool looksLikeDir = outputOption.EndsWith(Path.DirectorySeparatorChar)
                         || outputOption.EndsWith(Path.AltDirectorySeparatorChar)
                         || Directory.Exists(outputOption);
        string full = Path.GetFullPath(outputOption);
        if (looksLikeDir)
            return Path.Combine(full, defaultFileName);
        return full;
    }

    private static void WriteText(string path, string content)
    {
        if (path == "-")
        {
            Console.Write(content);
            return;
        }
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            "Usage: eil2llvmir <input.eim> [options]\n" +
            "Lowers unified Eisho modules (.eim: metadata + binary IL) into deterministic textual LLVM IR (.ll).\n" +
            "Never invokes clang/llc/lld directly; miryo runs the LLVM toolchain as a separate step.\n\n" +
            "Options:\n" +
            "  -o <path|->, --output=<path|->\n" +
            "                                Output .ll file (default: <input>.ll)\n" +
            "  -L <dir>, --search-path=<dir> Search path for transitive ModuleRef dependencies\n" +
            "  --target=<triple>             Target LLVM triple (default: host)\n" +
            "  --verbosity=<none|verbose>    Control informational output (default: none)\n" +
            "  --verbose / --quiet, -q       Shorthand for --verbosity=verbose / none\n" +
            "  --sys-mode=<libc|syscall|win32|wasi>\n" +
            "                                OS primitive lowering mode (default: libc on Linux/macOS)\n" +
            "  --eh=<abort|itanium|seh>      Exception handling strategy (default: abort)\n" +
            "  --gc=<none|stub|boehm>        GC lowering strategy (default: none)\n" +
            "  --entry-mode=<exe|lib|freestanding>\n" +
            "                                Entry wrapper mode for eirt.ll (default: exe)\n" +
            "  --emit-rt=<path>              Emit companion pure LLVM IR core runtime (eirt.ll / libeirt)\n" +
            "  --verify-ir                   Run structural LLVM IR verification checks\n" +
            "  --define=<SYM>                Define a symbol for deferred #if/target.defined checks\n" +
            "  --internalize                 Emit non-entry functions with internal linkage for dead-code stripping\n" +
            "  --emit-reflection             Force-emit reflection metadata side-tables even when unreferenced\n" +
            "  --no-reflection               Strip reflection metadata side-tables (keeps minimal TypeInfo/vtables)\n" +
            "  --dump-mono                   Print monomorphization / graph summary\n" +
            "  -h, --help                    Show this help");
    }
}

