using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Mono;
using Eil2LlvmIr.Target;
using Xunit;

namespace Eil2LlvmIr.Tests;

public sealed class Eil2LlvmIrTests
{
    [Fact]
    public void EilBodyTempSlots_FormatAsPercentAndSkipTopLevelVarLines()
    {
        var b = new EilBodyBuilder(paramCount: 1);
        uint bb = b.DefineBlock();
        ushort local = b.AddVar();
        uint t0 = b.AddTemp();
        uint t1 = b.AddTemp();

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var fnTok = MetaToken.Make(TableId.FuncDef, 0);
        b.EmitCall(bb, EilPlace.Var(t0), fnTok, [EilOperand.CopyVar(0)]);
        b.EmitAssign(bb, EilPlace.Var(t1), EilOperand.CopyVar(t0));
        b.EmitAssign(bb, EilPlace.Var(local), EilOperand.CopyVar(t1));
        b.EmitRet(bb, EilOperand.CopyVar(local));

        byte[] raw = b.ToBytes();
        var body = EilReader.Decode(raw);

        Assert.Equal(1, body.Header.ParamCount);
        Assert.Equal(4, body.Header.VarCount);
        Assert.Equal(2, body.Header.TempCount);
        Assert.Equal(2, body.Header.NamedVarCount);
        Assert.Empty(EilVerifier.Verify(body));

        string text = EilTextFormatter.FormatBody(body, "Foo", t => t == i32Tok ? "Int32" : "Bar");
        Assert.Contains("var $1", text);
        Assert.DoesNotContain("var $2", text);
        Assert.DoesNotContain("var $3", text);
        Assert.Contains("%0 = call Bar (copy $0)", text);
        Assert.Contains("assign %1, copy %0", text);
        Assert.Contains("assign $1, copy %1", text);
        Assert.Contains("ret copy $1", text);
    }

    [Fact]
    public void HelloEisho_LibcAndSyscallModes_EmitValidLlvmIrAndRunIfClangPresent()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_hello_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "HelloApp.eim");
            File.WriteAllBytes(bundlePath, BuildHelloBundle("Hello, Eisho!\n"));

            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");

            foreach (var sysMode in new[] { SysMode.Libc, SysMode.Syscall })
            {
                var diags = new List<Eil2LlvmIrDiagnostic>();
                string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, sysMode, EhMode.Abort, GcMode.None, diags);
                string rtIr = LlvmRuntimeEmitter.Emit(graph, target, sysMode, EhMode.Abort, EntryMode.Exe);

                Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
                Assert.Empty(LlvmIrVerifier.Verify(modIr, "HelloApp"));
                Assert.Empty(LlvmIrVerifier.Verify(rtIr, "eirt.ll"));
                Assert.Contains("Hello, Eisho!\\0A\\00", modIr);
                Assert.Contains("define i32 @main(i32 %argc, ptr %argv)", rtIr);
                Assert.Contains("call void @__eisho_init_HelloApp()", rtIr);

                if (sysMode == SysMode.Libc)
                {
                    Assert.Contains("call i64 @write(", modIr);
                    Assert.Contains("call void @_exit(", rtIr);
                }
                else
                {
                    Assert.Contains("asm sideeffect \"syscall\"", modIr);
                    Assert.Contains("asm sideeffect \"syscall\"", rtIr);
                }

                // End-to-end compile & execute when clang-22 is available on Linux x86_64.
                if (sysMode == SysMode.Libc && OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
                {
                    string modLl = Path.Combine(tempDir, "hello.ll");
                    string rtLl = Path.Combine(tempDir, "eirt.ll");
                    string exePath = Path.Combine(tempDir, "hello-app");
                    File.WriteAllText(modLl, modIr);
                    File.WriteAllText(rtLl, rtIr);

                    var cc = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exePath}\" \"{modLl}\" \"{rtLl}\"");
                    Assert.True(cc.ExitCode == 0, $"clang-22 failed:\n{cc.StdErr}");

                    var run = RunProcess(exePath, string.Empty);
                    Assert.Equal(0, run.ExitCode);
                    Assert.Equal("Hello, Eisho!\n", run.StdOut);
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UnifiedEI1xxxCodes_AreUsedForAllBackendDiagnostics()
    {
        Assert.Equal("EI1001", DiagnosticCodes.InputError);
        Assert.Equal("EI1002", DiagnosticCodes.MissingModuleRef);
        Assert.Equal("EI1003", DiagnosticCodes.InvalidTargetOrOption);
        Assert.Equal("EI1004", DiagnosticCodes.UnresolvedToken);
        Assert.Equal("EI1005", DiagnosticCodes.UnsupportedOpcode);
        Assert.Equal("EI1006", DiagnosticCodes.UnsupportedSyscall);
        Assert.Equal("EI1007", DiagnosticCodes.GcDisabled);
        Assert.Equal("EI1008", DiagnosticCodes.MonoDepthExceeded);
        Assert.Equal("EI1009", DiagnosticCodes.IrVerificationFailed);
        Assert.Equal("EI1010", DiagnosticCodes.DynamicFeatureDeferred);
        Assert.Equal("EI1011", DiagnosticCodes.EhUnsupported);
    }

    [Fact]
    public void DynMakeAndCallDyn_DispatchesThroughVTable_AndExecutesWithClang()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_dyn_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "DynApp.eim");
            File.WriteAllBytes(bundlePath, BuildDynDispatchBundle());

            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            string rtIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Exe);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "DynApp"));
            Assert.Contains("%__eisho_TypeInfo = type { i64, i64, i64, ptr }", modIr);
            Assert.Contains("@__eisho_vt_" + EilMangler.Mangle(["DynApp", "Counter"], [EilMangleArg.Type("DynApp", "Scorable")]), modIr);
            Assert.Contains("@__eisho_trait_map", modIr);
            Assert.Contains("define internal ptr @__eisho_rt_find_trait(", modIr);
            Assert.Contains("extractvalue { ptr, ptr }", modIr);

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
            {
                string modLl = Path.Combine(tempDir, "dyn.ll");
                string rtLl = Path.Combine(tempDir, "eirt.ll");
                string exePath = Path.Combine(tempDir, "dyn-app");
                File.WriteAllText(modLl, modIr);
                File.WriteAllText(rtLl, rtIr);

                var cc = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exePath}\" \"{modLl}\" \"{rtLl}\"");
                Assert.True(cc.ExitCode == 0, $"clang-22 failed:\n{cc.StdErr}");

                var run = RunProcess(exePath, string.Empty);
                Assert.Equal(42, run.ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ClassCallVirt_DispatchesThroughObjectHeaderVTable_AndExecutesWithClang()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_virt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "VirtApp.eim");
            File.WriteAllBytes(bundlePath, BuildClassVirtBundle());

            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            string rtIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Exe);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "VirtApp"));
            Assert.Contains("@__eisho_vt_" + EilMangler.Mangle(["VirtApp", "Widget"]), modIr);

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
            {
                string modLl = Path.Combine(tempDir, "virt.ll");
                string rtLl = Path.Combine(tempDir, "eirt.ll");
                string exePath = Path.Combine(tempDir, "virt-app");
                File.WriteAllText(modLl, modIr);
                File.WriteAllText(rtLl, rtIr);

                var cc = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exePath}\" \"{modLl}\" \"{rtLl}\"");
                Assert.True(cc.ExitCode == 0, $"clang-22 failed:\n{cc.StdErr}");

                var run = RunProcess(exePath, string.Empty);
                Assert.Equal(77, run.ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CastIsTypeAndCheckedDowncast_ReturnOptionalWithoutTrapping_AndExecuteWithClang()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_rtti_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "RttiApp.eim");
            File.WriteAllBytes(bundlePath, BuildRttiCastBundle());

            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            string rtIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Exe);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "RttiApp"));
            Assert.Contains("@__eisho_base_map", modIr);
            Assert.Contains("define internal i64 @__eisho_rt_base_offset(", modIr);
            Assert.Contains("insertvalue { i1, ptr }", modIr);
            Assert.DoesNotContain("call void @__eisho_rt_abort()", modIr);

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
            {
                string modLl = Path.Combine(tempDir, "rtti.ll");
                string rtLl = Path.Combine(tempDir, "eirt.ll");
                string exePath = Path.Combine(tempDir, "rtti-app");
                File.WriteAllText(modLl, modIr);
                File.WriteAllText(rtLl, rtIr);

                var cc = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exePath}\" \"{modLl}\" \"{rtLl}\"");
                Assert.True(cc.ExitCode == 0, $"clang-22 failed:\n{cc.StdErr}");

                var run = RunProcess(exePath, string.Empty);
                // Bitmask: bit0=isType(Counter)=1, bit1=isType(Other)=0, bit2=downcastOk.isSome=1, bit3=downcastFail.isSome=0 => 0b0101 = 5
                Assert.Equal(5, run.ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FreestandingAndLibRuntimeModes_EmitExpectedEntryPoints()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_rt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "HelloApp.eim");
            File.WriteAllBytes(bundlePath, BuildHelloBundle("hi"));
            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");

            string freeIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Syscall, EhMode.Abort, EntryMode.Freestanding);
            Assert.Contains("define void @_start() naked noreturn", freeIr);
            Assert.DoesNotContain("define i32 @main(", freeIr);

            string libIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Lib);
            Assert.DoesNotContain("define i32 @main(", libIr);
            Assert.DoesNotContain("define void @_start()", libIr);
            Assert.Contains("define void @__eisho_rt_abort()", libIr);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void NameUtils_ToKebabCase_HandlesPascalAndDottedNames()
    {
        Assert.Equal("test-app", NameUtils.ToKebabCase("TestApp"));
        Assert.Equal("std-core", NameUtils.ToKebabCase("Std.Core"));
        Assert.Equal("std-io", NameUtils.ToKebabCase("StdIO"));
        Assert.Equal("eisho-dump", NameUtils.ToKebabCase("EishoDump"));
    }

    [Fact]
    public void MonomorphizerEngine_SpecializesCopyOrMove_DropAuto_AndConstParam()
    {
        var open = new EilBodyBuilder(paramCount: 1, flags: EilBodyFlags.IsOpenGeneric);
        uint bb = open.DefineBlock();
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        uint t0 = open.AddTemp();
        open.EmitAssignInit(bb, EilPlace.Var(t0), EilOperand.Constant(EilConst.Param(i32Tok, 0)));
        open.EmitDropAuto(bb, EilPlace.Var(0));
        open.EmitRet(bb, EilOperand.CopyOrMove(EilPlace.Var(t0)));

        var decoded = EilReader.Decode(open.ToBytes());
        var engine = new MonomorphizerEngine();
        var diags = new List<Eil2LlvmIrDiagnostic>();
        var res = engine.Specialize(decoded, new MonomorphRequest
        {
            GenericFuncToken = MetaToken.Make(TableId.FuncDef, 0),
            GenericFuncPath = ["Std", "Id"],
            Args = [EilMangleArg.Type("Int32")],
            ArgsAreTriviallyCopy = true,
            ArgsAreTriviallyDrop = true,
            ConstParamValues = { [0] = EilConst.Int(i32Tok, 42) }
        }, diags);

        Assert.NotNull(res);
        Assert.Empty(diags);
        Assert.Equal("_E3Std2IdI5Int32E", res!.MangledName);
        Assert.Empty(EilVerifier.Verify(res.ConcreteBody, isConcrete: true));
        Assert.False(res.ConcreteBody.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric));
        var insts = res.ConcreteBody.Blocks[0].Instructions;
        Assert.Equal(2, insts.Count); // DropAuto eliminated!
        Assert.Equal(EilConstKind.Int, insts[0].Operands[0].Const.Kind);
        Assert.Equal(42, insts[0].Operands[0].Const.IntValue);
        Assert.Equal(EilOperandKind.Copy, insts[1].Operands[0].Kind);
    }

    [Fact]
    public void CrossModuleResolution_MatchesDottedFileNameToLogicalModuleName()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_xm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Build Std.Core.eim whose internal ModuleDef.NameStr is "StdCore" (no dot).
            var core = new EishoBuilder();
            uint coreModName = core.Strings.Add("StdCore");
            uint i32Name = core.Strings.Add("Int32");
            var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
            core.TypeDefs.Add(new TypeDefRow { NameStr = i32Name, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
            core.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
            uint helperSig = core.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());
            core.FuncDefs.Add(new FuncDefRow { NameStr = core.Strings.Add("Helper"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static), SignatureBlob = helperSig, BodyRow = EishoFormat.NoneIndex });
            core.TypeDefs.SetSentinel(default);
            core.FuncDefs.SetSentinel(default);
            core.ModuleDefs.Add(new ModuleDefRow { NameStr = coreModName, ConcreteIlEnd = core.Il.ConcreteLength });
            File.WriteAllBytes(Path.Combine(tempDir, "Std.Core.eim"), core.BuildMetadata());

            // Build App.eim referencing "StdCore" via ModuleRef and calling Helper via MemberRef.
            var app = new EishoBuilder();
            var modRefTok = MetaToken.Make(TableId.ModuleRef, 0);
            app.ModuleRefs.Add(new ModuleRefRow { CanonicalNameStr = app.Strings.Add("StdCore"), Flags = ModuleRefFlags.Direct });
            var mrTok = MetaToken.Make(TableId.MemberRef, 0);
            app.MemberRefs.Add(new MemberRefRow { Parent = modRefTok, NameStr = app.Strings.Add("Helper"), TargetKind = (ushort)TableId.FuncDef });
            var appI32 = MetaToken.Make(TableId.TypeDef, 0);
            app.TypeDefs.Add(new TypeDefRow { NameStr = app.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
            var body = new EilBodyBuilder();
            uint bb = body.DefineBlock();
            uint r = body.AddTemp();
            body.EmitCall(bb, EilPlace.Var(r), mrTok, []);
            body.EmitRet(bb, EilOperand.CopyVar(r));
            var (off, len) = app.Il.AppendConcrete(body.ToBytes());
            app.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            app.FuncDefs.Add(new FuncDefRow { NameStr = app.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), BodyRow = 0 });
            app.TypeDefs.SetSentinel(default);
            app.FuncDefs.SetSentinel(default);
            app.ModuleDefs.Add(new ModuleDefRow { NameStr = app.Strings.Add("App"), EntryPointFunc = MetaToken.Make(TableId.FuncDef, 0), ConcreteIlEnd = app.Il.ConcreteLength });
            string appPath = Path.Combine(tempDir, "App.eim");
            File.WriteAllBytes(appPath, app.BuildMetadata());

            var graph = ModuleGraph.Load(appPath, []);
            Assert.Single(graph.Dependencies);
            Assert.Equal("StdCore", graph.Dependencies[0].ModuleName);

            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"), SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            Assert.DoesNotContain(diags, d => d.Code == DiagnosticCodes.UnresolvedToken);
            Assert.Contains($"declare i32 @{EilMangler.Mangle(["StdCore", "Helper"])}()", ir);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AggDiscriminant_LowersToTagLoad()
    {
        var b = new EishoBuilder();
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        var body = new EilBodyBuilder(paramCount: 1);
        uint bb = body.DefineBlock();
        uint tag = body.AddTemp();
        body.EmitAggDiscriminant(bb, EilPlace.Var(tag), EilPlace.Var(0));
        body.EmitRet(bb, EilOperand.CopyVar(tag));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("GetTag"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), BodyRow = 0 });
        b.TypeDefs.SetSentinel(default);
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = b.Strings.Add("TagApp"), ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_tag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string p = Path.Combine(tempDir, "TagApp.eim");
            File.WriteAllBytes(p, b.BuildMetadata());
            var graph = ModuleGraph.Load(p, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"), SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            Assert.Empty(diags);
            Assert.Contains("load i32, ptr %var_0", ir);
            Assert.Empty(LlvmIrVerifier.Verify(ir, "TagApp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OverloadMangling_ProducesDistinctLlvmNamesByArityAndSignature()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_ovl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var lib = new EishoBuilder();
            var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
            lib.TypeDefs.Add(new TypeDefRow { NameStr = lib.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
            lib.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
            uint sig0 = lib.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Tuple([])).ToBytes());
            uint sig1 = lib.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Nominal(i32Tok)], e => e.Tuple([])).ToBytes());
            uint logName = lib.Strings.Add("Log");
            lib.FuncDefs.Add(new FuncDefRow { NameStr = logName, PackedFlags = FuncDefRow.Pack(FuncFlags.Static), SignatureBlob = sig0, BodyRow = EishoFormat.NoneIndex });
            lib.FuncDefs.Add(new FuncDefRow { NameStr = logName, PackedFlags = FuncDefRow.Pack(FuncFlags.Static), SignatureBlob = sig1, BodyRow = EishoFormat.NoneIndex });
            lib.TypeDefs.SetSentinel(default);
            lib.FuncDefs.SetSentinel(default);
            lib.ModuleDefs.Add(new ModuleDefRow { NameStr = lib.Strings.Add("LogLib"), ConcreteIlEnd = lib.Il.ConcreteLength });
            File.WriteAllBytes(Path.Combine(tempDir, "LogLib.eim"), lib.BuildMetadata());

            var app = new EishoBuilder();
            var mr0 = MetaToken.Make(TableId.MemberRef, 0);
            var mr1 = MetaToken.Make(TableId.MemberRef, 1);
            var modRef = MetaToken.Make(TableId.ModuleRef, 0);
            app.ModuleRefs.Add(new ModuleRefRow { CanonicalNameStr = app.Strings.Add("LogLib"), Flags = ModuleRefFlags.Direct });
            app.MemberRefs.Add(new MemberRefRow { Parent = modRef, NameStr = app.Strings.Add("Log"), TargetKind = (ushort)TableId.FuncDef });
            app.MemberRefs.Add(new MemberRefRow { Parent = modRef, NameStr = app.Strings.Add("Log"), TargetKind = (ushort)TableId.FuncDef });
            var appI32 = MetaToken.Make(TableId.TypeDef, 0);
            app.TypeDefs.Add(new TypeDefRow { NameStr = app.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
            app.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = appI32, OpOrSysId = EilIntrinsicOps.TypeI32 });
            var body = new EilBodyBuilder();
            uint bb = body.DefineBlock();
            uint r0 = body.AddTemp();
            uint r1 = body.AddTemp();
            body.EmitCall(bb, EilPlace.Var(r0), mr0, []);
            body.EmitCall(bb, EilPlace.Var(r1), mr1, [EilOperand.Constant(EilConst.Int(appI32, 42))]);
            body.EmitRet(bb, EilOperand.Constant(EilConst.Int(appI32, 0)));
            var (off, len) = app.Il.AppendConcrete(body.ToBytes());
            app.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            app.FuncDefs.Add(new FuncDefRow { NameStr = app.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), BodyRow = 0 });
            app.TypeDefs.SetSentinel(default);
            app.FuncDefs.SetSentinel(default);
            app.ModuleDefs.Add(new ModuleDefRow { NameStr = app.Strings.Add("OvlApp"), EntryPointFunc = MetaToken.Make(TableId.FuncDef, 0), ConcreteIlEnd = app.Il.ConcreteLength });
            string appPath = Path.Combine(tempDir, "OvlApp.eim");
            File.WriteAllBytes(appPath, app.BuildMetadata());

            var graph = ModuleGraph.Load(appPath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"), SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            Assert.Empty(diags);
            string ovlPrefix = $"declare void @{EilMangler.Mangle(["LogLib", "Log"])}Z";
            Assert.Contains(ovlPrefix, ir);
            Assert.Equal(2, ir.Split(ovlPrefix).Length - 1);
            Assert.Empty(LlvmIrVerifier.Verify(ir, "OvlApp"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Milestone3StaticOpcodes_EmitValidLlvmIr_AndAssembleWithLlvmAs()
    {
        var b = new EishoBuilder();
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        uint sig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

        var body = new EilBodyBuilder();
        uint bb = body.DefineBlock();
        uint buf = body.AddTemp();
        uint elem = body.AddTemp();
        uint tok = body.AddTemp();
        uint fn = body.AddTemp();
        body.EmitAllocStack(bb, EilPlace.Var(buf), i32Tok, EilOperand.Constant(EilConst.Int(i32Tok, 4)));
        body.EmitMemFill(bb, EilOperand.CopyVar(buf), EilOperand.Constant(EilConst.Int(i32Tok, 0)), EilOperand.Constant(EilConst.Int(i32Tok, 16)));
        body.EmitMemFence(bb, EilMemoryOrder.SeqCst);
        body.EmitPtrOffset(bb, EilPlace.Var(elem), EilOperand.CopyVar(buf), EilOperand.Constant(EilConst.Int(i32Tok, 1)), i32Tok);
        body.EmitTypeQuery(bb, EilOpCode.TypeToken, EilPlace.Var(tok), i32Tok);
        body.EmitAggFnPtr(bb, EilPlace.Var(fn), MetaToken.Make(TableId.FuncDef, 0));
        body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, 0)));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("StaticOps"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = sig, BodyRow = 0 });
        b.TypeDefs.SetSentinel(default);
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = b.Strings.Add("M3App"), ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_m3_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string p = Path.Combine(tempDir, "M3App.eim");
            File.WriteAllBytes(p, b.BuildMetadata());
            var graph = ModuleGraph.Load(p, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"), SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            Assert.Empty(diags);
            Assert.Contains("call void @llvm.memset.p0.i64", ir);
            Assert.Contains("fence seq_cst", ir);
            Assert.Contains("getelementptr inbounds i32, ptr", ir);
            Assert.Empty(LlvmIrVerifier.Verify(ir, "M3App"));

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/llvm-as-22"))
            {
                string ll = Path.Combine(tempDir, "m3-app.ll");
                string bc = Path.Combine(tempDir, "m3-app.bc");
                File.WriteAllText(ll, ir);
                var asmRes = RunProcess("/usr/bin/llvm-as-22", $"-o \"{bc}\" \"{ll}\"");
                Assert.True(asmRes.ExitCode == 0, $"llvm-as-22 failed:\n{asmRes.StdErr}\n{ir}");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] BuildHelloBundle(string message)
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("HelloApp");
        uint emptyName = b.Strings.Add(string.Empty);
        uint i32Name = b.Strings.Add("Int32");
        uint strName = b.Strings.Add("Str");
        uint ptrName = b.Strings.Add("Ptr");
        uint writeName = b.Strings.Add("SysWrite");
        uint mainName = b.Strings.Add("Main");
        uint initName = b.Strings.Add("<ModuleInit>");

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var strTok = MetaToken.Make(TableId.TypeDef, 1);
        var ptrTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = i32Name, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = strName, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = ptrName, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = strTok, OpOrSysId = EilIntrinsicOps.TypeStr });

        // Signature blobs.
        uint voidSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Tuple([])).ToBytes());
        uint writeSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Nominal(i32Tok), e => e.Pointer(false, inner => inner.Nominal(ptrTok)), e => e.Nominal(i32Tok)],
            e => e.Nominal(i32Tok)).ToBytes());
        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

        // Func 0: SysWrite (intrinsic, no body)
        var sysWriteTok = MetaToken.Make(TableId.FuncDef, 0);
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = writeName,
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Intrinsic),
            SignatureBlob = writeSig,
            BodyRow = EishoFormat.NoneIndex
        });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = sysWriteTok, OpOrSysId = EilIntrinsicOps.SysWrite });

        // Func 1: <ModuleInit>
        uint msgOff = b.UserStrings.Add(message);
        var initBody = new EilBodyBuilder();
        uint ibb = initBody.DefineBlock();
        uint sTmp = initBody.AddTemp();
        uint pTmp = initBody.AddTemp();
        uint lTmp = initBody.AddTemp();
        uint rTmp = initBody.AddTemp();
        initBody.EmitAssignInit(ibb, EilPlace.Var(sTmp), EilOperand.Constant(EilConst.Str(strTok, msgOff)));
        initBody.EmitAggSlicePtr(ibb, EilPlace.Var(pTmp), EilOperand.CopyVar(sTmp));
        initBody.EmitAggSliceLen(ibb, EilPlace.Var(lTmp), EilOperand.CopyVar(sTmp));
        initBody.EmitCall(ibb, EilPlace.Var(rTmp), sysWriteTok, [
            EilOperand.Constant(EilConst.Int(i32Tok, 1)),
            EilOperand.CopyVar(pTmp),
            EilOperand.CopyVar(lTmp)
        ]);
        initBody.EmitRet(ibb, EilOperand.Constant(EilConst.Int(i32Tok, 0)));
        var (initOff, initLen) = b.Il.AppendConcrete(initBody.ToBytes());
        uint initBodyRow = (uint)b.FunctionBodies.Count;
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = initOff, IlLength = initLen, MaxStackOrRegs = initBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = initName,
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody, SpecialFunctionKind.ModuleInit),
            SignatureBlob = voidSig,
            BodyRow = initBodyRow
        });

        // Func 2: Main() -> Int32
        var mainBody = new EilBodyBuilder();
        uint mbb = mainBody.DefineBlock();
        mainBody.EmitRet(mbb, EilOperand.Constant(EilConst.Int(i32Tok, 0)));
        var (mainOff, mainLen) = b.Il.AppendConcrete(mainBody.ToBytes());
        uint mainBodyRow = (uint)b.FunctionBodies.Count;
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = mainOff, IlLength = mainLen, MaxStackOrRegs = mainBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        var mainTok = MetaToken.Make(TableId.FuncDef, 2);
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = mainName,
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
            SignatureBlob = mainSig,
            BodyRow = mainBodyRow
        });

        b.TypeDefs.SetSentinel(default);
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow
        {
            NameStr = modName,
            ModuleVersionStr = emptyName,
            EntryPointFunc = mainTok,
            ConcreteIlEnd = b.Il.ConcreteLength
        });

        return b.BuildMetadata();
    }

    private static byte[] BuildDynDispatchBundle()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("DynApp");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var traitTok = MetaToken.Make(TableId.TypeDef, 1);
        var counterTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Scorable"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Trait), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Counter"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 1 });

        uint scoreSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Nominal(counterTok)], e => e.Nominal(i32Tok)).ToBytes());
        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());
        uint counterBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(counterTok).ToBytes());
        uint traitBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(traitTok).ToBytes());

        // Func 0: Scorable.Score (abstract trait slot 0)
        var traitScoreTok = MetaToken.Make(TableId.FuncDef, 0);
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Score"), Owner = traitTok, PackedFlags = FuncDefRow.Pack(FuncFlags.None), SignatureBlob = scoreSig, BodyRow = EishoFormat.NoneIndex });
        b.MemberDispatchInfos.Add(new MemberDispatchInfoRow { MemberToken = traitScoreTok, ExplicitTraitToken = traitTok, VTableSlot = 0 });

        // Func 1: Counter.Score -> returns 42
        var implScoreTok = MetaToken.Make(TableId.FuncDef, 1);
        var scoreBody = new EilBodyBuilder(paramCount: 1);
        uint sbb = scoreBody.DefineBlock();
        scoreBody.EmitRet(sbb, EilOperand.Constant(EilConst.Int(i32Tok, 42)));
        var (sOff, sLen) = b.Il.AppendConcrete(scoreBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = sOff, IlLength = sLen, MaxStackOrRegs = scoreBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Score"), Owner = counterTok, PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = scoreSig, BodyRow = 0 });
        b.MemberDispatchInfos.Add(new MemberDispatchInfoRow { MemberToken = implScoreTok, ExplicitTraitToken = traitTok, VTableSlot = 0 });

        b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow { TraitMemberToken = traitScoreTok, ConcreteMemberToken = implScoreTok });
        b.TraitConformances.Add(new TraitConformanceRow { TargetTypeBlob = counterBlob, TraitTypeBlob = traitBlob, TraitToken = traitTok, OwnerToken = counterTok, FirstMemberMap = 0 });
        b.TraitConformances.SetSentinel(new TraitConformanceRow { FirstMemberMap = 1 });

        // Func 2: Main() -> dyn.make + call.dyn
        var mainTok = MetaToken.Make(TableId.FuncDef, 2);
        var mainBody = new EilBodyBuilder();
        uint mbb = mainBody.DefineBlock();
        uint obj = mainBody.AddTemp();
        uint fat = mainBody.AddTemp();
        uint res = mainBody.AddTemp();
        mainBody.EmitAllocStack(mbb, EilPlace.Var(obj), counterTok, EilOperand.Constant(EilConst.Int(i32Tok, 1)));
        mainBody.EmitDynMake(mbb, EilPlace.Var(fat), EilOperand.CopyVar(obj), counterTok, traitTok);
        mainBody.EmitCallDyn(mbb, EilPlace.Var(res), EilOperand.CopyVar(fat), traitTok, 0, []);
        mainBody.EmitRet(mbb, EilOperand.CopyVar(res));
        var (mOff, mLen) = b.Il.AppendConcrete(mainBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = mOff, IlLength = mLen, MaxStackOrRegs = mainBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = mainSig, BodyRow = 1 });

        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 2 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });
        return b.BuildMetadata();
    }

    private static byte[] BuildClassVirtBundle()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("VirtApp");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var widgetTok = MetaToken.Make(TableId.TypeDef, 1);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Widget"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Class), FirstMethod = 0 });

        uint getSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Nominal(widgetTok)], e => e.Nominal(i32Tok)).ToBytes());
        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

        // Func 0: Widget.Get() -> 77 (slot 0)
        var getTok = MetaToken.Make(TableId.FuncDef, 0);
        var getBody = new EilBodyBuilder(paramCount: 1);
        uint gbb = getBody.DefineBlock();
        getBody.EmitRet(gbb, EilOperand.Constant(EilConst.Int(i32Tok, 77)));
        var (gOff, gLen) = b.Il.AppendConcrete(getBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = gOff, IlLength = gLen, MaxStackOrRegs = getBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Get"), Owner = widgetTok, PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = getSig, BodyRow = 0 });
        b.MemberDispatchInfos.Add(new MemberDispatchInfoRow { MemberToken = getTok, ExplicitTraitToken = MetaToken.Null, VTableSlot = 0 });

        // Func 1: Main() -> allocates class header, stores vtable ptr at +0, calls call.virt slot 0
        var mainTok = MetaToken.Make(TableId.FuncDef, 1);
        var mainBody = new EilBodyBuilder();
        uint mbb = mainBody.DefineBlock();
        uint obj = mainBody.AddTemp();
        uint fat = mainBody.AddTemp();
        uint vt = mainBody.AddTemp();
        uint res = mainBody.AddTemp();
        // Use DynMake + DynVTable to obtain the emitted vtable symbol address cleanly in EIL.
        var traitTok = MetaToken.Make(TableId.TypeDef, 2);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("IGet"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Trait), FirstMethod = 1 });
        b.ConformanceMemberMaps.Add(new ConformanceMemberMapRow { TraitMemberToken = getTok, ConcreteMemberToken = getTok });
        uint wBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(widgetTok).ToBytes());
        uint tBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(traitTok).ToBytes());
        b.TraitConformances.Add(new TraitConformanceRow { TargetTypeBlob = wBlob, TraitTypeBlob = tBlob, TraitToken = traitTok, OwnerToken = widgetTok, FirstMemberMap = 0 });
        b.TraitConformances.SetSentinel(new TraitConformanceRow { FirstMemberMap = 1 });

        mainBody.EmitAllocStack(mbb, EilPlace.Var(obj), widgetTok, EilOperand.Constant(EilConst.Int(i32Tok, 1)));
        mainBody.EmitDynMake(mbb, EilPlace.Var(fat), EilOperand.CopyVar(obj), widgetTok, traitTok);
        mainBody.EmitDynVTable(mbb, EilPlace.Var(vt), EilOperand.CopyVar(fat));
        mainBody.EmitAssign(mbb, EilPlace.Var(obj, EilPlaceProj.DerefPtr()), EilOperand.CopyVar(vt));
        mainBody.EmitCallVirt(mbb, EilPlace.Var(res), widgetTok, 0, [EilOperand.CopyVar(obj)]);
        mainBody.EmitRet(mbb, EilOperand.CopyVar(res));
        var (mOff, mLen) = b.Il.AppendConcrete(mainBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = mOff, IlLength = mLen, MaxStackOrRegs = mainBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = mainSig, BodyRow = 1 });

        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 2 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });
        return b.BuildMetadata();
    }

    private static byte[] BuildRttiCastBundle()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("RttiApp");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var traitTok = MetaToken.Make(TableId.TypeDef, 1);
        var counterTok = MetaToken.Make(TableId.TypeDef, 2);
        var otherTok = MetaToken.Make(TableId.TypeDef, 3);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Scorable"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Trait), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Counter"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Other"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });

        b.LinearizedBases.Add(new LinearizedBaseRow { TypeToken = counterTok, BaseToken = counterTok });
        uint cBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(counterTok).ToBytes());
        uint trBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(traitTok).ToBytes());
        b.TraitConformances.Add(new TraitConformanceRow { TargetTypeBlob = cBlob, TraitTypeBlob = trBlob, TraitToken = traitTok, OwnerToken = counterTok, FirstMemberMap = 0 });
        b.TraitConformances.SetSentinel(new TraitConformanceRow { FirstMemberMap = 0 });

        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());
        var mainTok = MetaToken.Make(TableId.FuncDef, 0);

        var body = new EilBodyBuilder();
        uint b0 = body.DefineBlock();
        uint b1 = body.DefineBlock();
        uint b2 = body.DefineBlock();
        uint b3 = body.DefineBlock();
        uint b4 = body.DefineBlock();
        uint b5 = body.DefineBlock();
        uint b6 = body.DefineBlock();
        uint b7 = body.DefineBlock();
        uint b8 = body.DefineBlock();
        uint b9 = body.DefineBlock();

        ushort acc = body.AddVar();
        uint obj = body.AddTemp();
        uint fat = body.AddTemp();
        uint isOk = body.AddTemp();
        uint isBad = body.AddTemp();
        uint dcOk = body.AddTemp();
        uint dcOkSome = body.AddTemp();
        uint dcBad = body.AddTemp();
        uint dcBadSome = body.AddTemp();

        body.EmitAllocStack(b0, EilPlace.Var(obj), counterTok, EilOperand.Constant(EilConst.Int(i32Tok, 1)));
        body.EmitDynMake(b0, EilPlace.Var(fat), EilOperand.CopyVar(obj), counterTok, traitTok);
        body.EmitAssignInit(b0, EilPlace.Var(acc), EilOperand.Constant(EilConst.Int(i32Tok, 0)));
        body.EmitCast(b0, EilOpCode.CastIsType, EilPlace.Var(isOk), EilOperand.CopyVar(fat), counterTok);
        body.EmitBrIf(b0, EilOperand.CopyVar(isOk), b1, b2);

        body.EmitAssign(b1, EilPlace.Var(acc), EilOperand.Constant(EilConst.Int(i32Tok, 1)));
        body.EmitBr(b1, b2);

        body.EmitCast(b2, EilOpCode.CastIsType, EilPlace.Var(isBad), EilOperand.CopyVar(fat), otherTok);
        body.EmitBrIf(b2, EilOperand.CopyVar(isBad), b3, b4);

        body.EmitAssign(b3, EilPlace.Var(acc), EilOperand.Constant(EilConst.Int(i32Tok, 99)));
        body.EmitBr(b3, b4);

        body.EmitCast(b4, EilOpCode.CastDowncast, EilPlace.Var(dcOk), EilOperand.CopyVar(fat), counterTok, extraFlag: 1);
        body.EmitOptIsSome(b4, EilPlace.Var(dcOkSome), EilOperand.CopyVar(dcOk));
        body.EmitBrIf(b4, EilOperand.CopyVar(dcOkSome), b5, b6);

        body.EmitAssign(b5, EilPlace.Var(acc), EilOperand.Constant(EilConst.Int(i32Tok, 5)));
        body.EmitBr(b5, b6);

        body.EmitCast(b6, EilOpCode.CastDowncast, EilPlace.Var(dcBad), EilOperand.CopyVar(fat), otherTok, extraFlag: 1);
        body.EmitOptIsSome(b6, EilPlace.Var(dcBadSome), EilOperand.CopyVar(dcBad));
        body.EmitBrIf(b6, EilOperand.CopyVar(dcBadSome), b7, b8);

        body.EmitAssign(b7, EilPlace.Var(acc), EilOperand.Constant(EilConst.Int(i32Tok, 88)));
        body.EmitBr(b7, b8);

        body.EmitBr(b8, b9);
        body.EmitRet(b9, EilOperand.CopyVar(acc));

        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = mainSig, BodyRow = 0 });

        b.TypeDefs.SetSentinel(default);
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });
        return b.BuildMetadata();
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    [Fact]
    public void TargetDefined_PrunesDeadBranch_AndStubsNonTargetPlatformStruct()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("PlatformCondTest");
        uint nsStr = b.Strings.Add("Std.Runtime.Platform");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        uint fnRetI32Sig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());
        var nsTok = MetaToken.Make(TableId.Namespace, 0);
        b.Namespaces.Add(new NamespaceRow { NameStr = nsStr });
        b.Namespaces.SetSentinel(default);

        // TypeDef 1: Std.Runtime.Platform.Windows (non-target on Linux)
        var winTypeTok = MetaToken.Make(TableId.TypeDef, 1);
        b.TypeDefs.Add(new TypeDefRow
        {
            NameStr = b.Strings.Add("Windows"),
            Owner = nsTok,
            PackedFlags = TypeDefRow.Pack(TypeFlags.None, EishoCodec.TypeKind.Struct),
            FirstMethod = 0
        });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 2 });

        // FuncDef 0: Windows.CreateFileW (extern inside non-target OS struct)
        var createFileTok = MetaToken.Make(TableId.FuncDef, 0);
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("CreateFileW"),
            Owner = winTypeTok,
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Extern),
            SignatureBlob = fnRetI32Sig,
            BodyRow = EishoFormat.NoneIndex
        });

        // FuncDef 1: Windows.Helper (body inside non-target OS struct -> must emit abort stub on Linux)
        var winHelperBody = new EilBodyBuilder(0);
        uint wbb = winHelperBody.DefineBlock();
        winHelperBody.EmitRet(wbb, EilOperand.Constant(EilConst.Int(i32Tok, 7)));
        var (wOff, wLen) = b.Il.AppendConcrete(winHelperBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = wOff, IlLength = wLen, MaxStackOrRegs = winHelperBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("Helper"),
            Owner = winTypeTok,
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
            SignatureBlob = fnRetI32Sig,
            BodyRow = 0
        });

        // FuncDef 2: Main — branches on target.defined "WINDOWS" (dead on Linux)
        var mainTok = MetaToken.Make(TableId.FuncDef, 2);
        var mainBody = new EilBodyBuilder(0);
        uint b0 = mainBody.DefineBlock();
        uint b1 = mainBody.DefineBlock();
        uint b2 = mainBody.DefineBlock();
        uint cond = mainBody.AddTemp();
        uint deadRet = mainBody.AddTemp();
        uint winUs = b.UserStrings.Add("WINDOWS");
        mainBody.EmitTargetDefined(b0, EilPlace.Var(cond), winUs);
        mainBody.EmitBrIf(b0, EilOperand.CopyVar(cond), b1, b2);
        mainBody.EmitCall(b1, EilPlace.Var(deadRet), createFileTok, []);
        mainBody.EmitRet(b1, EilOperand.CopyVar(deadRet));
        mainBody.EmitRet(b2, EilOperand.Constant(EilConst.Int(i32Tok, 42)));

        var (mOff, mLen) = b.Il.AppendConcrete(mainBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = mOff, IlLength = mLen, MaxStackOrRegs = mainBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("Main"),
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
            SignatureBlob = fnRetI32Sig,
            BodyRow = 1
        });

        // Custom EIL check (TargetDefined round-trips cleanly)
        var decodedMain = EilReader.Decode(mainBody.ToBytes());
        Assert.Contains($"target.defined ustr#{winUs}", EilTextFormatter.FormatBody(decodedMain, "Main"));

        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_cond_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "PlatformCondTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);

            // On Linux: WINDOWS is undefined -> CreateFileW is pruned, Windows.Helper emits abort stub.
            var linuxDiags = new List<Eil2LlvmIrDiagnostic>();
            string linuxIr = new LlvmModuleEmitter().Emit(
                graph.Root,
                TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, linuxDiags, graph);
            Assert.DoesNotContain(linuxDiags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain("CreateFileW", linuxIr);
            Assert.Contains("call void @__eisho_rt_abort()", linuxIr);
            Assert.Contains("ret i32 42", linuxIr);

            // On Windows: WINDOWS is defined -> CreateFileW IS called and Windows.Helper returns 7.
            var winDiags = new List<Eil2LlvmIrDiagnostic>();
            string winIr = new LlvmModuleEmitter().Emit(
                graph.Root,
                TargetSpec.Parse("x86_64-pc-windows-msvc"),
                SysMode.Win32, EhMode.Abort, GcMode.None, winDiags, graph);
            Assert.DoesNotContain(winDiags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("CreateFileW", winIr);
            Assert.Contains("ret i32 7", winIr);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TransmuteAndReinterpAs_EmitDirectBitcast_ForFloat64AndFloat128()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("BitcastTest");
        var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
        var f64Tok = MetaToken.Make(TableId.TypeDef, 1);
        var u128Tok = MetaToken.Make(TableId.TypeDef, 2);
        var f128Tok = MetaToken.Make(TableId.TypeDef, 3);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Float64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt128"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Float128"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = f64Tok, OpOrSysId = EilIntrinsicOps.TypeF64 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u128Tok, OpOrSysId = EilIntrinsicOps.TypeU128 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = f128Tok, OpOrSysId = EilIntrinsicOps.TypeF128 });

        uint sigU64ToF64 = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Nominal(u64Tok)], e => e.Nominal(f64Tok)).ToBytes());
        uint sigU128ToF128 = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Nominal(u128Tok)], e => e.Nominal(f128Tok)).ToBytes());

        var transmuteTok = MetaToken.Make(TableId.FuncDef, 0);
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Transmute"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Intrinsic), SignatureBlob = sigU64ToF64, BodyRow = EishoFormat.NoneIndex });
        var reinterpTok = MetaToken.Make(TableId.FuncDef, 1);
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("ReinterpAs"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Intrinsic), SignatureBlob = sigU128ToF128, BodyRow = EishoFormat.NoneIndex });

        var f64Body = new EilBodyBuilder(1);
        uint bb0 = f64Body.DefineBlock();
        uint r0 = f64Body.AddTemp();
        f64Body.EmitCall(bb0, EilPlace.Var(r0), transmuteTok, [EilOperand.CopyVar(0)]);
        f64Body.EmitRet(bb0, EilOperand.CopyVar(r0));
        var (off0, len0) = b.Il.AppendConcrete(f64Body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off0, IlLength = len0, MaxStackOrRegs = f64Body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("BitsToF64"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = sigU64ToF64, BodyRow = 0 });

        var f128Body = new EilBodyBuilder(1);
        uint bb1 = f128Body.DefineBlock();
        uint r1 = f128Body.AddTemp();
        f128Body.EmitCall(bb1, EilPlace.Var(r1), reinterpTok, [EilOperand.CopyVar(0)]);
        f128Body.EmitRet(bb1, EilOperand.CopyVar(r1));
        var (off1, len1) = b.Il.AppendConcrete(f128Body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off1, IlLength = len1, MaxStackOrRegs = f128Body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("BitsToF128"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = sigU128ToF128, BodyRow = 1 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_bitcast_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "BitcastTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root,
                TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("bitcast i64 ", ir);
            Assert.Contains(" to double", ir);
            Assert.Contains("bitcast i128 ", ir);
            Assert.Contains(" to fp128", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void InlineCustomAttribute_EmitsLlvmInlineHints_WithoutCompilerIntrinsic()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("InlineAttrTest");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

        var inlineAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("Inline"), TargetKind = (ushort)TableId.AttrDef });
        var inlineModeRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("InlineMode"), TargetKind = (ushort)TableId.TypeDef });
        uint sig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

        (string Name, uint Mode)[] cases =
        [
            ("FnDefault", 0u),
            ("FnAggressive", 1u),
            ("FnAlways", 2u),
            ("FnNever", 3u)
        ];

        for (int i = 0; i < cases.Length; i++)
        {
            var body = new EilBodyBuilder(0);
            uint bb = body.DefineBlock();
            body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, i)));
            var (off, len) = b.Il.AppendConcrete(body.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

            var fnTok = MetaToken.Make(TableId.FuncDef, (uint)i);
            b.FuncDefs.Add(new FuncDefRow
            {
                NameStr = b.Strings.Add(cases[i].Name),
                PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
                SignatureBlob = sig,
                BodyRow = (uint)i
            });

            var payload = CustomAttributeCodec.Encode(new CustomAttributeValue(
                CustomAttributeCodec.CurrentVersion,
                [AttrTypedValue.FromEnum(inlineModeRef, AttrTypedValue.FromU32(cases[i].Mode))],
                []));
            b.CustomAttributes.Add(new CustomAttributeRow
            {
                Target = fnTok,
                AttrToken = inlineAttrRef,
                ValueBlob = b.Blobs.Add(payload)
            });
        }
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_inline_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "InlineAttrTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root,
                TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Matches(@"define i32 @.*FnDefault\(\) nounwind \{", ir);
            Assert.Matches(@"define i32 @.*FnAggressive\(\) inlinehint nounwind \{", ir);
            Assert.Matches(@"define i32 @.*FnAlways\(\) alwaysinline nounwind \{", ir);
            Assert.Matches(@"define i32 @.*FnNever\(\) noinline nounwind \{", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void GenericEnv_PreservesPointerAndRefWrappers_ForReinterpAsSizeOfManglingAndDrop()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("GenericWrapperTest");
        var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
        var i32Tok = MetaToken.Make(TableId.TypeDef, 1);
        var structTok = MetaToken.Make(TableId.TypeDef, 2);
        var droppableTok = MetaToken.Make(TableId.TypeDef, 3);

        // TypeDefs
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Struct"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 }); // ZST marker
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Droppable"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 1, FirstMethod = 0 });

        b.FieldDefs.Add(new FieldDefRow
        {
            NameStr = b.Strings.Add("x"),
            TypeBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes())
        });
        b.FieldDefs.SetSentinel(default);

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

        // Open-generic ReinterpAs<TSrc, TDst>(TSrc) -> TDst
        uint reinterpSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.MethodVar(0)],
            e => e.MethodVar(1)).ToBytes());
        var reinterpDefTok = MetaToken.Make(TableId.FuncDef, 0);
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("ReinterpAs"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Intrinsic), SignatureBlob = reinterpSig, BodyRow = EishoFormat.NoneIndex });

        // Open-generic DropInPlace<T>(T mut*) -> void
        uint dropInPlaceSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Pointer(true, p => p.MethodVar(0))],
            e => e.Tuple([])).ToBytes());
        var dropInPlaceDefTok = MetaToken.Make(TableId.FuncDef, 1);
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("DropInPlace"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.Intrinsic), SignatureBlob = dropInPlaceSig, BodyRow = EishoFormat.NoneIndex });

        // Droppable.Drop(self: Droppable mut*)
        uint dropMethodSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Pointer(true, p => p.Nominal(droppableTok))],
            e => e.Tuple([])).ToBytes());
        var dropBody = new EilBodyBuilder(1);
        dropBody.EmitRet(dropBody.DefineBlock(), EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (dOff, dLen) = b.Il.AppendConcrete(dropBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = dOff, IlLength = dLen, MaxStackOrRegs = dropBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { Owner = droppableTok, NameStr = b.Strings.Add("Drop"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = dropMethodSig, BodyRow = 0 });

        // MethodSpecs:
        // 0: ReinterpAs<UInt64, Struct*>
        var specStructPtr = MetaToken.Make(TableId.MethodSpec, 0);
        var enc0 = new TypeSignatureEncoder();
        enc0.Nominal(u64Tok).Pointer(false, p => p.Nominal(structTok));
        b.MethodSpecs.Add(new MethodSpecRow { MethodToken = reinterpDefTok, InstantiationBlob = b.Blobs.Add(enc0.ToBytes()) });

        // 1: ReinterpAs<UInt64, Int32*>
        var specI32Ptr = MetaToken.Make(TableId.MethodSpec, 1);
        var enc1 = new TypeSignatureEncoder();
        enc1.Nominal(u64Tok).Pointer(false, p => p.Nominal(i32Tok));
        b.MethodSpecs.Add(new MethodSpecRow { MethodToken = reinterpDefTok, InstantiationBlob = b.Blobs.Add(enc1.ToBytes()) });

        // 2: DropInPlace<Droppable*>
        var specDropPtr = MetaToken.Make(TableId.MethodSpec, 2);
        var enc2 = new TypeSignatureEncoder();
        enc2.Pointer(false, p => p.Nominal(droppableTok));
        b.MethodSpecs.Add(new MethodSpecRow { MethodToken = dropInPlaceDefTok, InstantiationBlob = b.Blobs.Add(enc2.ToBytes()) });

        // 3: DropInPlace<Droppable>
        var specDropVal = MetaToken.Make(TableId.MethodSpec, 3);
        var enc3 = new TypeSignatureEncoder();
        enc3.Nominal(droppableTok);
        b.MethodSpecs.Add(new MethodSpecRow { MethodToken = dropInPlaceDefTok, InstantiationBlob = b.Blobs.Add(enc3.ToBytes()) });

        // Funcs exercising ReinterpAs into untyped temp slots (no LocalVarDef!) and DropInPlace<Droppable*> vs <Droppable>.
        uint u64ToPtrSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Nominal(u64Tok)],
            e => e.Pointer(false, p => p.Nominal(structTok))).ToBytes());
        var fn1 = new EilBodyBuilder(1);
        uint bb1 = fn1.DefineBlock();
        uint t1 = fn1.AddTemp();
        fn1.EmitCall(bb1, EilPlace.Var(t1), specStructPtr, [EilOperand.CopyVar(0)]);
        fn1.EmitRet(bb1, EilOperand.CopyVar(t1));
        var (o1, l1) = b.Il.AppendConcrete(fn1.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o1, IlLength = l1, MaxStackOrRegs = fn1.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("AddrToStructPtr"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = u64ToPtrSig, BodyRow = 1 });

        var fn2 = new EilBodyBuilder(1);
        uint bb2 = fn2.DefineBlock();
        uint t2 = fn2.AddTemp();
        fn2.EmitCall(bb2, EilPlace.Var(t2), specI32Ptr, [EilOperand.CopyVar(0)]);
        fn2.EmitRet(bb2, EilOperand.CopyVar(t2));
        var (o2, l2) = b.Il.AppendConcrete(fn2.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o2, IlLength = l2, MaxStackOrRegs = fn2.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("AddrToI32Ptr"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = u64ToPtrSig, BodyRow = 2 });

        uint ptrVoidSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Pointer(true, p => p.Nominal(structTok))],
            e => e.Tuple([])).ToBytes());
        var fn3 = new EilBodyBuilder(1);
        uint bb3 = fn3.DefineBlock();
        uint t3 = fn3.AddTemp();
        fn3.EmitCall(bb3, EilPlace.Var(t3), specDropPtr, [EilOperand.CopyVar(0)]);
        fn3.EmitRet(bb3, EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (o3, l3) = b.Il.AppendConcrete(fn3.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o3, IlLength = l3, MaxStackOrRegs = fn3.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("DropRawPtrNoOp"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = ptrVoidSig, BodyRow = 3 });

        var fn4 = new EilBodyBuilder(1);
        uint bb4 = fn4.DefineBlock();
        uint t4 = fn4.AddTemp();
        fn4.EmitCall(bb4, EilPlace.Var(t4), specDropVal, [EilOperand.CopyVar(0)]);
        fn4.EmitRet(bb4, EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (o4, l4) = b.Il.AppendConcrete(fn4.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o4, IlLength = l4, MaxStackOrRegs = fn4.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("DropValueCallsDrop"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = ptrVoidSig, BodyRow = 4 });

        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_generic_wrap_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "GenericWrapperTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            int p1 = ir.IndexOf("AddrToStructPtr", StringComparison.Ordinal);
            int p2 = ir.IndexOf("AddrToI32Ptr", StringComparison.Ordinal);
            int p3 = ir.IndexOf("DropRawPtrNoOp", StringComparison.Ordinal);
            int p4 = ir.IndexOf("DropValueCallsDrop", StringComparison.Ordinal);
            Assert.True(p1 >= 0 && p2 > p1 && p3 > p2 && p4 > p3);
            Assert.Matches(@"inttoptr i64 %\S+ to ptr", ir[p1..p2]);
            Assert.Matches(@"inttoptr i64 %\S+ to ptr", ir[p2..p3]);

            // DropRawPtrNoOp must NOT call Droppable.Drop; DropValueCallsDrop MUST call it.
            string fn3Ir = ir[p3..p4];
            string fn4Ir = ir[p4..];
            Assert.DoesNotContain("call void @", fn3Ir);
            Assert.Contains("call void @", fn4Ir);
            Assert.Contains("Droppable", fn4Ir);

            // Check GenericEnv SizeOf/AlignOf and mangling distinctness directly.
            Assert.True(graph.TryResolveType(graph.Root, i32Tok, out var i32Rt));
            Assert.True(graph.TryResolveType(graph.Root, structTok, out var structRt));
            Assert.True(graph.TryResolveType(graph.Root, droppableTok, out var dropRt));

            var envI32 = new GenericEnv([ResolvedTypeArg.Nominal(i32Rt)]);
            var envI32Ptr = new GenericEnv([ResolvedTypeArg.Pointer(ResolvedTypeArg.Nominal(i32Rt), isMutable: false)]);
            var envI32MutPtr = new GenericEnv([ResolvedTypeArg.Pointer(ResolvedTypeArg.Nominal(i32Rt), isMutable: true)]);
            var envStruct = new GenericEnv([ResolvedTypeArg.Nominal(structRt)]);
            var envStructPtr = new GenericEnv([ResolvedTypeArg.Pointer(ResolvedTypeArg.Nominal(structRt), isMutable: false)]);
            var envDropPtr = new GenericEnv([ResolvedTypeArg.Pointer(ResolvedTypeArg.Nominal(dropRt), isMutable: false)]);

            Assert.Equal(5, new HashSet<string>([envI32.LlvmSuffix, envI32Ptr.LlvmSuffix, envI32MutPtr.LlvmSuffix, envStruct.LlvmSuffix, envStructPtr.LlvmSuffix]).Count);

            Assert.True(envStruct.TryGetMetadataSizeAlign(target, graph, out int sSize, out _));
            Assert.Equal(0, sSize);
            Assert.True(envStructPtr.TryGetMetadataSizeAlign(target, graph, out int spSize, out int spAlign));
            Assert.Equal(8, spSize);
            Assert.Equal(8, spAlign);
            Assert.True(envI32Ptr.TryGetMetadataSizeAlign(target, graph, out int ipSize, out int ipAlign));
            Assert.Equal(8, ipSize);
            Assert.Equal(8, ipAlign);

            // Pointer to Droppable must NOT resolve Droppable.Drop as a trait method.
            var dropMethodRf = new ResolvedFunc(graph.Root, 2);
            Assert.False(envDropPtr.TryResolveTraitMethod(dropMethodRf, graph, out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DropBlob_GenericContainerWithPointerArg_ResolvesDistinctDropEnv()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("GenericDropWrapTest");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var structTok = MetaToken.Make(TableId.TypeDef, 1);
        var wrapTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Struct"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Wrapper"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 1, FirstMethod = 1 });

        b.FieldDefs.Add(new FieldDefRow
        {
            NameStr = b.Strings.Add("value"),
            TypeBlob = b.Blobs.Add(new TypeSignatureEncoder().TypeVar(0).ToBytes())
        });
        b.FieldDefs.SetSentinel(default);
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

        // Wrapper<T>.Drop(self: Wrapper<T> mut*) marked open generic
        uint dropSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Pointer(true, p => p.Generic(wrapTok, [a => a.TypeVar(0)]))],
            e => e.Tuple([])).ToBytes());
        var dropBody = new EilBodyBuilder(1, 1, EilBodyFlags.IsOpenGeneric);
        dropBody.EmitRet(dropBody.DefineBlock(), EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (dOff, dLen) = b.Il.AppendConcrete(dropBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = dOff, IlLength = dLen, MaxStackOrRegs = dropBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { Owner = wrapTok, NameStr = b.Strings.Add("Drop"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody | FuncFlags.IsOpenGenericBody), SignatureBlob = dropSig, BodyRow = 0 });

        uint wrapI32PtrBlob = b.Blobs.Add(new TypeSignatureEncoder().Generic(wrapTok, [a => a.Pointer(false, p => p.Nominal(i32Tok))]).ToBytes());
        uint wrapI32Blob = b.Blobs.Add(new TypeSignatureEncoder().Generic(wrapTok, [a => a.Nominal(i32Tok)]).ToBytes());
        b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = wrapI32PtrBlob });
        b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = wrapI32Blob });

        uint voidSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Tuple([])).ToBytes());

        var fnPtrBody = new EilBodyBuilder(0, 1);
        uint bbPtr = fnPtrBody.DefineBlock();
        fnPtrBody.EmitDrop(bbPtr, EilPlace.Var(0));
        fnPtrBody.EmitRet(bbPtr, EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (o1, l1) = b.Il.AppendConcrete(fnPtrBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o1, IlLength = l1, MaxStackOrRegs = fnPtrBody.TotalVarCount, FirstLocalVar = 0, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("DropWrapperPtr"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = voidSig, BodyRow = 1 });

        var fnValBody = new EilBodyBuilder(0, 1);
        uint bbVal = fnValBody.DefineBlock();
        fnValBody.EmitDrop(bbVal, EilPlace.Var(0));
        fnValBody.EmitRet(bbVal, EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (o2, l2) = b.Il.AppendConcrete(fnValBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = o2, IlLength = l2, MaxStackOrRegs = fnValBody.TotalVarCount, FirstLocalVar = 1, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("DropWrapperVal"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = voidSig, BodyRow = 2 });

        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_generic_drop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "GenericDropWrapTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            int p1 = ir.IndexOf("DropWrapperPtr", StringComparison.Ordinal);
            int p2 = ir.IndexOf("DropWrapperVal", StringComparison.Ordinal);
            Assert.True(p1 >= 0 && p2 > p1);
            var mPtr = System.Text.RegularExpressions.Regex.Match(ir[p1..p2], @"call void (@[^\s(]+)\(");
            var mVal = System.Text.RegularExpressions.Regex.Match(ir[p2..], @"call void (@[^\s(]+)\(");
            Assert.True(mPtr.Success, "DropWrapperPtr should call specialized Wrapper<Int32*>.Drop");
            Assert.True(mVal.Success, "DropWrapperVal should call specialized Wrapper<Int32>.Drop");
            Assert.NotEqual(mPtr.Groups[1].Value, mVal.Groups[1].Value);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LlvmIrVerifier_IgnoresBracesAndSemicolonsInsideStringLiterals()
    {
        const string ir = """
            @.str.0 = private unnamed_addr constant [24 x i8] c"func f() { return 1; }\0A\00", align 1
            @.str.1 = private unnamed_addr constant [10 x i8] c"unclosed{\00", align 1
            define i32 @main() {
            entry:
              ret i32 0
            }
            """;
        var diags = LlvmIrVerifier.Verify(ir, "StringLiteralTest");
        Assert.Empty(diags);
    }

    [Fact]
    public void SliceFieldIndexing_LoadsSliceHeaderAndUsesElementType()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("SliceFieldIndexTest");
        var u8Tok = MetaToken.Make(TableId.TypeDef, 0);
        var u64Tok = MetaToken.Make(TableId.TypeDef, 1);
        var readerTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt8"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Reader"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 2, FirstMethod = 1 });

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u8Tok, OpOrSysId = EilIntrinsicOps.TypeU8 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });

        var bytesFieldTok = MetaToken.Make(TableId.FieldDef, 0);
        var posFieldTok = MetaToken.Make(TableId.FieldDef, 1);
        uint bytesSliceBlob = b.Blobs.Add(new TypeSignatureEncoder().Reference(false, LifetimeKind.None, 0, e => e.Slice(s => s.Nominal(u8Tok))).ToBytes());
        uint u64Blob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(u64Tok).ToBytes());
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("bytes"), TypeBlob = bytesSliceBlob });
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("pos"), TypeBlob = u64Blob });
        b.FieldDefs.SetSentinel(default);

        // func ReadByte(self: Reader&) -> UInt8 => self->bytes[self->pos]
        uint fnSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Reference(false, LifetimeKind.None, 0, inner => inner.Nominal(readerTok))],
            e => e.Nominal(u8Tok)).ToBytes());
        var body = new EilBodyBuilder(1);
        uint bb = body.DefineBlock();
        var posPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), EilPlaceProj.Field(posFieldTok));
        var bytePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), EilPlaceProj.Field(bytesFieldTok), EilPlaceProj.ArrayIndex(EilOperand.Copy(posPlace)));
        body.EmitRet(bb, EilOperand.Copy(bytePlace));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { Owner = readerTok, NameStr = b.Strings.Add("ReadByte"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = fnSig, BodyRow = 0 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_slice_field_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "SliceFieldIndexTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("load { ptr, i64 }, ptr", ir);
            Assert.Contains("extractvalue { ptr, i64 }", ir);
            Assert.Contains("getelementptr inbounds i8, ptr", ir);
            Assert.Contains("load i8, ptr", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TaggedEnumReturn_PreservesPayloadWhenWideningResultType()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("EnumWidenRetTest");
        var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
        var resTok = MetaToken.Make(TableId.TypeDef, 1);
        var bigPayloadTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Result"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Enum), FirstMethod = 0, FirstVariant = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("BigPayload"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0, FirstVariant = 2 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 2, FirstMethod = 1, FirstVariant = 2 });

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });
        uint u64Blob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(u64Tok).ToBytes());
        uint bigBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(bigPayloadTok).ToBytes());
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("a"), TypeBlob = u64Blob });
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("b"), TypeBlob = u64Blob });
        b.FieldDefs.SetSentinel(default);

        var okVariantTok = MetaToken.Make(TableId.VariantDef, 0);
        uint okParamIdx = (uint)b.ParamDefs.Count;
        b.ParamDefs.Add(new ParamDefRow { NameStr = b.Strings.Add("value"), TypeBlob = u64Blob });
        uint errParamIdx = (uint)b.ParamDefs.Count;
        b.ParamDefs.Add(new ParamDefRow { NameStr = b.Strings.Add("error"), TypeBlob = bigBlob });
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("Ok"), VariantKind = VariantKind.EnumTuple, MemberCount = 1, DiscriminantOrIndex = 0, PayloadRef = okParamIdx });
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("Err"), VariantKind = VariantKind.EnumTuple, MemberCount = 1, DiscriminantOrIndex = 1, PayloadRef = errParamIdx });

        uint fnSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Nominal(u64Tok)],
            e => e.Nominal(resTok)).ToBytes());
        var body = new EilBodyBuilder(1);
        uint bb = body.DefineBlock();
        uint t0 = body.AddTemp();
        body.EmitAggVariant(bb, EilPlace.Var(t0), okVariantTok, [EilOperand.CopyVar(0)]);
        body.EmitRet(bb, EilOperand.CopyVar(t0));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("WrapOk"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = fnSig, BodyRow = 0 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_enum_widen_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "EnumWidenRetTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("store i64", ir);
            Assert.Contains("load { i32, [2 x i64] }", ir);
            Assert.Contains("ret { i32, [2 x i64] }", ir);
            Assert.DoesNotContain("ret { i32, [2 x i64] } zeroinitializer", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void LinkageCustomAttribute_EmitsLlvmLinkageModifiers()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("LinkageAttrTest");
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 0 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

        var linkageAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("Linkage"), TargetKind = (ushort)TableId.AttrDef });
        var linkageKindRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("LinkageKind"), TargetKind = (ushort)TableId.TypeDef });
        uint sig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

        (string Name, uint Kind)[] cases =
        [
            ("FnDefault", 0u),
            ("FnInternal", 1u),
            ("FnWeak", 2u),
            ("FnLinkOnceOdr", 3u)
        ];

        for (int i = 0; i < cases.Length; i++)
        {
            var body = new EilBodyBuilder(0);
            uint bb = body.DefineBlock();
            body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, i)));
            var (off, len) = b.Il.AppendConcrete(body.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

            var fnTok = MetaToken.Make(TableId.FuncDef, (uint)i);
            b.FuncDefs.Add(new FuncDefRow
            {
                NameStr = b.Strings.Add(cases[i].Name),
                PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
                SignatureBlob = sig,
                BodyRow = (uint)i
            });

            var payload = CustomAttributeCodec.Encode(new CustomAttributeValue(
                CustomAttributeCodec.CurrentVersion,
                [AttrTypedValue.FromEnum(linkageKindRef, AttrTypedValue.FromU32(cases[i].Kind))],
                []));
            b.CustomAttributes.Add(new CustomAttributeRow
            {
                Target = fnTok,
                AttrToken = linkageAttrRef,
                ValueBlob = b.Blobs.Add(payload)
            });
        }
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_linkage_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "LinkageAttrTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root,
                TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Matches(@"define i32 @.*FnDefault\(\) nounwind \{", ir);
            Assert.Matches(@"define internal i32 @.*FnInternal\(\) nounwind \{", ir);
            Assert.Matches(@"define weak i32 @.*FnWeak\(\) nounwind \{", ir);
            Assert.Matches(@"define linkonce_odr i32 @.*FnLinkOnceOdr\(\) nounwind \{", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EishoAllocHook_PromotesWeakDefaultInExe_PreservesWeakInLib_AndHandlesOverrides()
    {
        static void AddAllocHook(
            EishoBuilder b,
            MetaToken i32Tok,
            uint sig,
            MetaToken linkageAttrRef,
            MetaToken linkageKindRef,
            MetaToken exportAttrRef,
            string mahoName,
            int returnVal,
            uint linkageKind,
            int funcIdx)
        {
            var body = new EilBodyBuilder(0);
            uint bb = body.DefineBlock();
            body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, returnVal)));
            var (off, len) = b.Il.AppendConcrete(body.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

            var fnTok = MetaToken.Make(TableId.FuncDef, (uint)funcIdx);
            b.FuncDefs.Add(new FuncDefRow
            {
                NameStr = b.Strings.Add(mahoName),
                PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody | FuncFlags.Exported),
                SignatureBlob = sig,
                BodyRow = (uint)funcIdx
            });

            uint symUs = b.UserStrings.Add("__eisho_alloc");
            var exportPayload = CustomAttributeCodec.Encode(new CustomAttributeValue(
                CustomAttributeCodec.CurrentVersion,
                [AttrTypedValue.FromStr(symUs)],
                []));
            b.CustomAttributes.Add(new CustomAttributeRow
            {
                Target = fnTok,
                AttrToken = exportAttrRef,
                ValueBlob = b.Blobs.Add(exportPayload)
            });

            if (linkageKind != 0)
            {
                var linkPayload = CustomAttributeCodec.Encode(new CustomAttributeValue(
                    CustomAttributeCodec.CurrentVersion,
                    [AttrTypedValue.FromEnum(linkageKindRef, AttrTypedValue.FromU32(linkageKind))],
                    []));
                b.CustomAttributes.Add(new CustomAttributeRow
                {
                    Target = fnTok,
                    AttrToken = linkageAttrRef,
                    ValueBlob = b.Blobs.Add(linkPayload)
                });
            }
        }

        static (string Ir, List<Eil2LlvmIrDiagnostic> Diags) EmitScenario(string name, (string MahoName, int Ret, uint Linkage)[] hooks, bool isLib)
        {
            var b = new EishoBuilder();
            uint modName = b.Strings.Add(name);
            var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
            b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
            b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 0 });
            b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

            var linkageAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("Linkage"), TargetKind = (ushort)TableId.AttrDef });
            var linkageKindRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("LinkageKind"), TargetKind = (ushort)TableId.TypeDef });
            var exportAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("Export"), TargetKind = (ushort)TableId.AttrDef });
            uint sig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());

            for (int i = 0; i < hooks.Length; i++)
                AddAllocHook(b, i32Tok, sig, linkageAttrRef, linkageKindRef, exportAttrRef, hooks[i].MahoName, hooks[i].Ret, hooks[i].Linkage, i);

            b.FuncDefs.SetSentinel(default);
            b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

            string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_hook_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string bundlePath = Path.Combine(tempDir, $"{name}.eim");
                File.WriteAllBytes(bundlePath, b.BuildMetadata());
                var graph = ModuleGraph.Load(bundlePath, []);
                var diags = new List<Eil2LlvmIrDiagnostic>();
                string ir = new LlvmModuleEmitter().Emit(
                    graph.Root,
                    TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                    SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph,
                    isLibraryBuild: isLib);
                return (ir, diags);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        // 1. Weak default in executable build is promoted to internal for inlining.
        var (exeIr, exeDiags) = EmitScenario("WeakExe", [("DefaultAlloc", 11, 2u)], isLib: false);
        Assert.DoesNotContain(exeDiags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("define internal i32 @__eisho_alloc()", exeIr);
        Assert.Contains("ret i32 11", exeIr);

        // 2. Weak default in library build stays weak for downstream linker override.
        var (libIr, libDiags) = EmitScenario("WeakLib", [("DefaultAlloc", 11, 2u)], isLib: true);
        Assert.DoesNotContain(libDiags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("define weak i32 @__eisho_alloc()", libIr);

        // 3. Single strong override suppresses weak default and is promoted to internal in exe build.
        var (ovrIr, ovrDiags) = EmitScenario("StrongOverride", [("DefaultAlloc", 11, 2u), ("CustomAlloc", 99, 0u)], isLib: false);
        Assert.DoesNotContain(ovrDiags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("define internal i32 @__eisho_alloc()", ovrIr);
        Assert.Contains("ret i32 99", ovrIr);
        Assert.DoesNotContain("ret i32 11", ovrIr);

        // 4. Multiple strong overrides report EI1009.
        var (_, dupDiags) = EmitScenario("DupStrong", [("CustomA", 1, 0u), ("CustomB", 2, 0u)], isLib: false);
        Assert.Contains(dupDiags, d => d.Code == DiagnosticCodes.IrVerificationFailed && d.Message.Contains("__eisho_alloc"));
    }

    [Fact]
    public void RegisterGlobalAllocator_SynthesizesTrampolinesWithLlvmAllocAttrs_AndDetectsConflicts()
    {
        static (string Ir, List<Eil2LlvmIrDiagnostic> Diags) BuildScenario(
            string name,
            int globalCount,
            bool addStrongHook,
            bool isLib)
        {
            var b = new EishoBuilder();
            uint modName = b.Strings.Add(name);
            var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
            var structTok = MetaToken.Make(TableId.TypeDef, 1);
            var myAllocTok = MetaToken.Make(TableId.TypeDef, 2);

            b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
            b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Struct"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
            b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("MyAlloc"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
            b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 1, FirstMethod = 0 });

            b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });

            // Non-ZST field so trampolines pass `ptr @<mod>.<global>` as `this`.
            uint u64Blob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(u64Tok).ToBytes());
            b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("calls"), TypeBlob = u64Blob });
            b.FieldDefs.SetSentinel(default);

            uint ptrBlob = b.Blobs.Add(new TypeSignatureEncoder().Pointer(true, p => p.Nominal(structTok)).ToBytes());
            uint allocSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
                CallingConventionKind.Default,
                [e => e.Pointer(false, p => p.Nominal(myAllocTok)), e => e.Nominal(u64Tok), e => e.Nominal(u64Tok)],
                e => e.Pointer(true, p => p.Nominal(structTok))).ToBytes());
            uint deallocSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
                CallingConventionKind.Default,
                [e => e.Pointer(false, p => p.Nominal(myAllocTok)), e => e.Pointer(false, p => p.Nominal(structTok)), e => e.Nominal(u64Tok), e => e.Nominal(u64Tok)],
                e => e.Tuple([])).ToBytes());

            // MyAlloc.Allocate (returns null)
            var aBody = new EilBodyBuilder(3);
            aBody.EmitRet(aBody.DefineBlock(), EilOperand.Constant(EilConst.Int(u64Tok, 0)));
            var (aOff, aLen) = b.Il.AppendConcrete(aBody.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = aOff, IlLength = aLen, MaxStackOrRegs = aBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            b.FuncDefs.Add(new FuncDefRow { Owner = myAllocTok, NameStr = b.Strings.Add("Allocate"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = allocSig, BodyRow = 0 });

            // MyAlloc.Deallocate (no-op)
            var dBody = new EilBodyBuilder(4);
            dBody.EmitRet(dBody.DefineBlock(), EilOperand.Constant(EilConst.Int(structTok, 0)));
            var (dOff, dLen) = b.Il.AppendConcrete(dBody.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = dOff, IlLength = dLen, MaxStackOrRegs = dBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            b.FuncDefs.Add(new FuncDefRow { Owner = myAllocTok, NameStr = b.Strings.Add("Deallocate"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = deallocSig, BodyRow = 1 });

            var regAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("RegisterGlobalAllocator"), TargetKind = (ushort)TableId.AttrDef });
            var myAllocBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(myAllocTok).ToBytes());
            var emptyPayload = b.Blobs.Add(CustomAttributeCodec.Encode(new CustomAttributeValue(CustomAttributeCodec.CurrentVersion, [], [])));

            for (int g = 0; g < globalCount; g++)
            {
                var gTok = MetaToken.Make(TableId.GlobalDef, (uint)g);
                b.GlobalDefs.Add(new GlobalDefRow
                {
                    NameStr = b.Strings.Add($"Alloc{g}"),
                    Flags = VarFlags.Static | VarFlags.HasCustomAttrs,
                    TypeBlob = myAllocBlob,
                    FirstGenericParam = EishoFormat.NoneIndex,
                    InitOrConstRef = EishoFormat.NoneIndex
                });
                b.CustomAttributes.Add(new CustomAttributeRow { Target = gTok, AttrToken = regAttrRef, ValueBlob = emptyPayload });
            }
            b.GlobalDefs.SetSentinel(default);

            if (addStrongHook)
            {
                var exportAttrRef = b.MemberRefs.Add(new MemberRefRow { Parent = MetaToken.Null, NameStr = b.Strings.Add("Export"), TargetKind = (ushort)TableId.AttrDef });
                uint hookSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
                    CallingConventionKind.Default,
                    [e => e.Nominal(u64Tok), e => e.Nominal(u64Tok)],
                    e => e.Pointer(true, p => p.Nominal(structTok))).ToBytes());
                var hBody = new EilBodyBuilder(2);
                hBody.EmitRet(hBody.DefineBlock(), EilOperand.Constant(EilConst.Int(u64Tok, 0)));
                var (hOff, hLen) = b.Il.AppendConcrete(hBody.ToBytes());
                b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = hOff, IlLength = hLen, MaxStackOrRegs = hBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
                var fnTok = MetaToken.Make(TableId.FuncDef, 2);
                b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("StrongAlloc"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody | FuncFlags.Exported), SignatureBlob = hookSig, BodyRow = 2 });
                uint symUs = b.UserStrings.Add("__eisho_alloc");
                var expPayload = b.Blobs.Add(CustomAttributeCodec.Encode(new CustomAttributeValue(CustomAttributeCodec.CurrentVersion, [AttrTypedValue.FromStr(symUs)], [])));
                b.CustomAttributes.Add(new CustomAttributeRow { Target = fnTok, AttrToken = exportAttrRef, ValueBlob = expPayload });
            }

            b.FuncDefs.SetSentinel(default);
            b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

            string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_regalloc_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string bundlePath = Path.Combine(tempDir, $"{name}.eim");
                File.WriteAllBytes(bundlePath, b.BuildMetadata());
                var graph = ModuleGraph.Load(bundlePath, []);
                var diags = new List<Eil2LlvmIrDiagnostic>();
                string ir = new LlvmModuleEmitter().Emit(
                    graph.Root,
                    TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                    SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph,
                    isLibraryBuild: isLib);
                return (ir, diags);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        // 1. Single [RegisterGlobalAllocator] synthesizes all 4 trampolines with LLVM allocator attributes.
        var (exeIr, exeDiags) = BuildScenario("RegAllocExe", 1, addStrongHook: false, isLib: false);
        Assert.DoesNotContain(exeDiags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("define internal noalias ptr @__eisho_alloc(i64 %size, i64 %align) alwaysinline allockind(\"alloc,uninitialized,aligned\") allocsize(0) nounwind", exeIr);
        Assert.Contains("define internal noalias ptr @__eisho_alloc_zeroed(i64 %size, i64 %align) alwaysinline allockind(\"alloc,zeroed,aligned\") allocsize(0) nounwind", exeIr);
        Assert.Contains("define internal void @__eisho_dealloc(ptr %p, i64 %size, i64 %align) alwaysinline allockind(\"free\") nounwind", exeIr);
        Assert.Contains("define internal ptr @__eisho_realloc(ptr %p, i64 %oldSize, i64 %newSize, i64 %align) alwaysinline allockind(\"realloc,aligned\") allocsize(2) nounwind", exeIr);
        Assert.Contains("Allocate(ptr @RegAllocExe.Alloc0, i64 %size, i64 %align)", exeIr);
        Assert.Contains("@RegAllocExe.Alloc0", exeIr);
        Assert.Contains("declare void @llvm.memset.p0.i64(ptr, i8, i64, i1)", exeIr);
        Assert.Contains("declare void @llvm.memcpy.p0.p0.i64(ptr, ptr, i64, i1)", exeIr);

        // 2. In library builds, synthesized trampolines have strong external linkage.
        var (libIr, libDiags) = BuildScenario("RegAllocLib", 1, addStrongHook: false, isLib: true);
        Assert.DoesNotContain(libDiags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("define noalias ptr @__eisho_alloc(i64 %size, i64 %align) alwaysinline allockind(\"alloc,uninitialized,aligned\") allocsize(0) nounwind", libIr);

        // 3. Duplicate [RegisterGlobalAllocator] reports EI1009.
        var (_, dupDiags) = BuildScenario("RegAllocDup", 2, addStrongHook: false, isLib: false);
        Assert.Contains(dupDiags, d => d.Code == DiagnosticCodes.IrVerificationFailed && d.Message.Contains("RegisterGlobalAllocator"));

        // 4. Combining [RegisterGlobalAllocator] with strong __eisho_alloc reports EI1009.
        var (_, conflictDiags) = BuildScenario("RegAllocConflict", 1, addStrongHook: true, isLib: false);
        Assert.Contains(conflictDiags, d => d.Code == DiagnosticCodes.IrVerificationFailed && d.Message.Contains("Cannot combine"));
    }

    [Fact]
    public void RecursiveStructFieldDropGlue_DropsFieldsWithoutOwnDestructor_InReverseOrder_AndSkipsRefs()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("FieldDropTest");
        var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
        var innerTok = MetaToken.Make(TableId.TypeDef, 1);
        var wrapperTok = MetaToken.Make(TableId.TypeDef, 2);
        var customOuterTok = MetaToken.Make(TableId.TypeDef, 3);
        var refHolderTok = MetaToken.Make(TableId.TypeDef, 4);
        var structTok = MetaToken.Make(TableId.TypeDef, 5);

        uint u64Blob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(u64Tok).ToBytes());
        uint innerBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(innerTok).ToBytes());
        uint innerRefBlob = b.Blobs.Add(new TypeSignatureEncoder().Reference(false, LifetimeKind.None, 0, e => e.Nominal(innerTok)).ToBytes());
        uint wrapperBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(wrapperTok).ToBytes());
        uint customOuterBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(customOuterTok).ToBytes());
        uint refHolderBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(refHolderTok).ToBytes());

        // TypeDefs + field ranges
        // UInt64: [0..0)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
        // Inner: { val: UInt64 } [0..1)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Inner"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 0, FirstMethod = 0 });
        // Wrapper (no Drop): { tag: UInt64, inner: Inner } [1..3)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Wrapper"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 1, FirstMethod = 0 });
        // CustomOuter (has Drop): { a: Inner, b: Inner } [3..5)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("CustomOuter"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 3, FirstMethod = 0 });
        // RefHolder (no Drop): { r: Inner& } [5..6)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("RefHolder"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 5, FirstMethod = 0 });
        // Struct ZST: [6..6)
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Struct"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstField = 6, FirstMethod = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 6, FirstMethod = 0 });

        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("val"), TypeBlob = u64Blob });      // 0: Inner.val
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("tag"), TypeBlob = u64Blob });      // 1: Wrapper.tag (off 0)
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("inner"), TypeBlob = innerBlob });  // 2: Wrapper.inner (off 8)
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("a"), TypeBlob = innerBlob });      // 3: CustomOuter.a (off 0)
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("b"), TypeBlob = innerBlob });      // 4: CustomOuter.b (off 8)
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("r"), TypeBlob = innerRefBlob });   // 5: RefHolder.r (ref -> no drop)
        b.FieldDefs.SetSentinel(default);

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, OpOrSysId = EilIntrinsicOps.TypeU64 });

        // Func 0: Inner.Drop(ptr)
        uint innerDropSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Pointer(true, p => p.Nominal(innerTok))], e => e.Tuple([])).ToBytes());
        var idBody = new EilBodyBuilder(1);
        idBody.EmitRet(idBody.DefineBlock(), EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (idOff, idLen) = b.Il.AppendConcrete(idBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = idOff, IlLength = idLen, MaxStackOrRegs = idBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { Owner = innerTok, NameStr = b.Strings.Add("Drop"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = innerDropSig, BodyRow = 0 });

        // Func 1: CustomOuter.Drop(ptr)
        uint outerDropSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [e => e.Pointer(true, p => p.Nominal(customOuterTok))], e => e.Tuple([])).ToBytes());
        var odBody = new EilBodyBuilder(1);
        odBody.EmitRet(odBody.DefineBlock(), EilOperand.Constant(EilConst.Int(structTok, 0)));
        var (odOff, odLen) = b.Il.AppendConcrete(odBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = odOff, IlLength = odLen, MaxStackOrRegs = odBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { Owner = customOuterTok, NameStr = b.Strings.Add("Drop"), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = outerDropSig, BodyRow = 1 });

        // LocalVarDefs: 0=Wrapper, 1=CustomOuter, 2=RefHolder
        uint fnSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Tuple([])).ToBytes());
        void AddDropFn(string fnName, uint localTypeBlob, uint bodyIdx)
        {
            uint firstLocal = (uint)b.LocalVarDefs.Count;
            b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = localTypeBlob, Flags = VarFlags.None });
            var fb = new EilBodyBuilder(0, 1);
            uint bb = fb.DefineBlock();
            fb.EmitDrop(bb, EilPlace.Var(0));
            fb.EmitRet(bb, EilOperand.Constant(EilConst.Int(structTok, 0)));
            var (off, len) = b.Il.AppendConcrete(fb.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = fb.TotalVarCount, FirstLocalVar = firstLocal, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add(fnName), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = fnSig, BodyRow = bodyIdx });
        }

        AddDropFn("DropWrapper", wrapperBlob, 2);
        AddDropFn("DropCustomOuter", customOuterBlob, 3);
        AddDropFn("DropRefHolder", refHolderBlob, 4);
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_fielddrop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "FieldDropTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);

            // 1. Wrapper (no own Drop) drops Wrapper.inner at offset +8.
            int wrapStart = ir.IndexOf("DropWrapper()", StringComparison.Ordinal);
            Assert.True(wrapStart >= 0, ir);
            int wrapEnd = ir.IndexOf("\n}", wrapStart, StringComparison.Ordinal);
            string wrapBody = ir[wrapStart..wrapEnd];
            Assert.True(wrapBody.Contains("getelementptr inbounds i8, ptr %var_0, i64 8", StringComparison.Ordinal), wrapBody);
            Assert.Contains("Inner4Drop(ptr %t0)", wrapBody);

            // 2. CustomOuter calls CustomOuter.Drop first, then drops b (off 8), then a (off 0).
            int outerStart = ir.IndexOf("DropCustomOuter()", StringComparison.Ordinal);
            int outerEnd = ir.IndexOf("\n}", outerStart, StringComparison.Ordinal);
            string outerBody = ir[outerStart..outerEnd];
            int idxSelf = outerBody.IndexOf("CustomOuter4Drop(ptr %var_0)", StringComparison.Ordinal);
            int idxB = outerBody.IndexOf("i64 8", StringComparison.Ordinal);
            int idxA = outerBody.IndexOf("Inner4Drop(ptr %var_0)", StringComparison.Ordinal);
            Assert.True(idxSelf > 0 && idxB > idxSelf && idxA > idxB, $"Expected Drop -> b (off 8) -> a (off 0), got:\n{outerBody}");

            // 3. RefHolder (holds Inner&) emits NO Drop call.
            int refStart = ir.IndexOf("DropRefHolder()", StringComparison.Ordinal);
            int refEnd = ir.IndexOf("\n}", refStart, StringComparison.Ordinal);
            string refBody = ir[refStart..refEnd];
            Assert.DoesNotContain("Drop(", refBody);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SafeThinRefAttrs_EmitsNonnullAlignDeref_SkipsRawPointersAndZstDeref_AndRespectsEhMode()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("RefAttrTest");
        b.Namespaces.Add(new NamespaceRow { NameStr = modName, ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var u64Tok = MetaToken.Make(TableId.TypeDef, 1);
        var zstTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Marker"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.SetSentinel(default);

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, SignatureStr = b.Strings.Add("Int32"), OpOrSysId = EilIntrinsicOps.TypeI32 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, SignatureStr = b.Strings.Add("UInt64"), OpOrSysId = EilIntrinsicOps.TypeU64 });

        uint sig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [
                p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok)),
                p => p.StorageAlias(true, false, false, LifetimeKind.Static, 0, x => x.Nominal(u64Tok)),
                p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(zstTok)),
                p => p.Pointer(false, x => x.Nominal(i32Tok)),
                p => p.StorageAlias(true, true, false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok)),
                p => p.Reference(false, LifetimeKind.Static, 0, x => x.TypeVar(0)),
            ],
            r => r.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok))).ToBytes());

        var body = new EilBodyBuilder(paramCount: 6);
        uint b0 = body.DefineBlock();
        body.EmitRet(b0, EilOperand.CopyVar(0));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow
        {
            IlOffset = off,
            IlLength = len,
            MaxStackOrRegs = body.TotalVarCount,
            FirstLocalVar = EishoFormat.NoneIndex,
            FirstExceptionClause = EishoFormat.NoneIndex,
            FirstLocalFunc = EishoFormat.NoneIndex,
            FirstLocalType = EishoFormat.NoneIndex,
            DeferredConstRow = EishoFormat.NoneIndex
        });
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("Inspect"),
            Owner = MetaToken.Make(TableId.Namespace, 0),
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
            SignatureBlob = sig,
            BodyRow = 0
        });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_refattrs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "RefAttrTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");

            var abortDiags = new List<Eil2LlvmIrDiagnostic>();
            string abortIr = new LlvmModuleEmitter().Emit(
                graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, abortDiags, graph);
            Assert.DoesNotContain(abortDiags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(abortIr, "RefAttrTest"));

            const string expectedParams =
                "(ptr noundef nonnull align 4 dereferenceable(4) %arg_0, " +
                "ptr noundef nonnull align 8 dereferenceable(8) %arg_1, " +
                "ptr noundef nonnull %arg_2, " +
                "ptr %arg_3, " +
                "ptr %arg_4, " +
                "ptr noundef nonnull %arg_5)";
            string sym = EilMangler.Mangle(["RefAttrTest", "RefAttrTest", "Inspect"]);
            Assert.True(
                abortIr.Contains($"define noundef nonnull align 4 dereferenceable(4) ptr @{sym}{expectedParams} nounwind {{", StringComparison.Ordinal),
                abortIr);

            var itaniumDiags = new List<Eil2LlvmIrDiagnostic>();
            string itaniumIr = new LlvmModuleEmitter().Emit(
                graph.Root, target, SysMode.Libc, EhMode.Itanium, GcMode.None, itaniumDiags, graph);
            Assert.DoesNotContain(itaniumDiags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.True(
                itaniumIr.Contains($"define noundef nonnull align 4 dereferenceable(4) ptr @{sym}{expectedParams} {{", StringComparison.Ordinal),
                itaniumIr);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BorrowSharedDerefRootSlice_KeepsSliceHeaderAddress_InsteadOfLoadingDataPtr()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("SliceBorrowTest");
        b.Namespaces.Add(new NamespaceRow { NameStr = modName, ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var strTok = MetaToken.Make(TableId.TypeDef, 0);
        var u64Tok = MetaToken.Make(TableId.TypeDef, 1);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Str"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.SetSentinel(default);
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = strTok, SignatureStr = b.Strings.Add("Str"), OpOrSysId = EilIntrinsicOps.TypeStr });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, SignatureStr = b.Strings.Add("UInt64"), OpOrSysId = EilIntrinsicOps.TypeU64 });

        uint fnSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(strTok))],
            r => r.Pointer(false, x => x.Nominal(u64Tok))).ToBytes());

        var body = new EilBodyBuilder(paramCount: 1);
        uint t0 = body.AddTemp();
        uint bb = body.DefineBlock();
        var derefRoot = EilPlace.Var(0, EilPlaceProj.DerefRef());
        body.EmitBorrow(bb, isMut: false, EilPlace.Var(t0), derefRoot, EilBorrowKind.EphemeralCall);
        body.EmitRet(bb, EilOperand.CopyVar(t0));
        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow
        {
            IlOffset = off,
            IlLength = len,
            MaxStackOrRegs = body.TotalVarCount,
            FirstLocalVar = EishoFormat.NoneIndex,
            FirstExceptionClause = EishoFormat.NoneIndex,
            FirstLocalFunc = EishoFormat.NoneIndex,
            FirstLocalType = EishoFormat.NoneIndex,
            DeferredConstRow = EishoFormat.NoneIndex
        });
        b.FuncDefs.Add(new FuncDefRow
        {
            NameStr = b.Strings.Add("BorrowSelf"),
            Owner = MetaToken.Make(TableId.Namespace, 0),
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody),
            SignatureBlob = fnSig,
            BodyRow = 0
        });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_sliceborrow_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string bundlePath = Path.Combine(tempDir, "SliceBorrowTest.eim");
            File.WriteAllBytes(bundlePath, b.BuildMetadata());
            var graph = ModuleGraph.Load(bundlePath, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(ir, "SliceBorrowTest"));
            Assert.DoesNotContain("load ptr, ptr %var_0", ir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public unsafe void BackendPluginCAbi_LoadsHostLlvm_ValidatesVersion_AndEmitsDirectRuntimeObject()
    {
        const string llvmPath = "/usr/lib/llvm-22/lib/libLLVM-22.so";
        if (!File.Exists(llvmPath))
            return;

        // Obtain unmanaged function pointers matching the real C-ABI calling convention.
        delegate* unmanaged<Eil2LlvmIr.Native.LlvmCBackendExports.EishoBackendInfo*, int> getInfo = &Eil2LlvmIr.Native.LlvmCBackendExports.GetInfo;
        delegate* unmanaged<Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileRequest*, Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileResult*, int> compile = &Eil2LlvmIr.Native.LlvmCBackendExports.Compile;
        delegate* unmanaged<Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileResult*, void> freeResult = &Eil2LlvmIr.Native.LlvmCBackendExports.FreeResult;

        // 1. Validate eisho_backend_get_info.
        Eil2LlvmIr.Native.LlvmCBackendExports.EishoBackendInfo info = default;
        Assert.Equal(0, getInfo(&info));
        Assert.Equal(Eil2LlvmIr.Native.LlvmCBackendExports.AbiVersion, info.AbiVersion);
        Assert.Equal("eisho-llvm", System.Text.Encoding.UTF8.GetString(info.NameUtf8, (int)info.NameLen));

        // 2. Build minimal in-memory .eim module.
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("PluginRtTest");
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });
        byte[] eimBytes = b.BuildMetadata();

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_plugin_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            static (byte[] Key, byte[] Val) Kv(string k, string v)
                => (System.Text.Encoding.UTF8.GetBytes(k), System.Text.Encoding.UTF8.GetBytes(v));

            // 3. Mismatched LLVM major version must be rejected cleanly.
            {
                var badOpts = new[] { Kv("lib_path", llvmPath), Kv("major_version", "99"), Kv("emit_rt_only", "true") };
                fixed (byte* pEim = eimBytes)
                fixed (byte* k0 = badOpts[0].Key, v0 = badOpts[0].Val, k1 = badOpts[1].Key, v1 = badOpts[1].Val, k2 = badOpts[2].Key, v2 = badOpts[2].Val)
                {
                    var optArr = stackalloc Eil2LlvmIr.Native.LlvmCBackendExports.EishoUtf8Pair[3];
                    optArr[0] = new() { KeyUtf8 = k0, KeyLen = (uint)badOpts[0].Key.Length, ValueUtf8 = v0, ValueLen = (uint)badOpts[0].Val.Length };
                    optArr[1] = new() { KeyUtf8 = k1, KeyLen = (uint)badOpts[1].Key.Length, ValueUtf8 = v1, ValueLen = (uint)badOpts[1].Val.Length };
                    optArr[2] = new() { KeyUtf8 = k2, KeyLen = (uint)badOpts[2].Key.Length, ValueUtf8 = v2, ValueLen = (uint)badOpts[2].Val.Length };

                    var req = new Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileRequest
                    {
                        AbiVersion = Eil2LlvmIr.Native.LlvmCBackendExports.AbiVersion,
                        RootEimPtr = pEim,
                        RootEimLen = (nuint)eimBytes.Length,
                        OptionsPtr = optArr,
                        OptionsCount = 3,
                        Flags = Eil2LlvmIr.Native.LlvmCBackendExports.FlagVerifyIr
                    };
                    Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileResult res = default;
                    int rc = compile(&req, &res);
                    try
                    {
                        Assert.NotEqual(0, rc);
                        Assert.True(res.DiagsCount >= 1);
                    }
                    finally
                    {
                        freeResult(&res);
                    }
                }
            }

            // 4. Direct llvm-c emission of runtime module -> native ELF .o (zero .ll text parsing).
            string objPath = Path.Combine(tempDir, "eirt.o");
            byte[] objBytes = System.Text.Encoding.UTF8.GetBytes(objPath);
            byte[] tripleBytes = System.Text.Encoding.UTF8.GetBytes("x86_64-unknown-linux-gnu");
            var goodOpts = new[] { Kv("lib_path", llvmPath), Kv("major_version", "22"), Kv("emit_rt_only", "true") };
            fixed (byte* pEim = eimBytes, pOut = objBytes, pTriple = tripleBytes)
            fixed (byte* k0 = goodOpts[0].Key, v0 = goodOpts[0].Val, k1 = goodOpts[1].Key, v1 = goodOpts[1].Val, k2 = goodOpts[2].Key, v2 = goodOpts[2].Val)
            {
                var optArr = stackalloc Eil2LlvmIr.Native.LlvmCBackendExports.EishoUtf8Pair[3];
                optArr[0] = new() { KeyUtf8 = k0, KeyLen = (uint)goodOpts[0].Key.Length, ValueUtf8 = v0, ValueLen = (uint)goodOpts[0].Val.Length };
                optArr[1] = new() { KeyUtf8 = k1, KeyLen = (uint)goodOpts[1].Key.Length, ValueUtf8 = v1, ValueLen = (uint)goodOpts[1].Val.Length };
                optArr[2] = new() { KeyUtf8 = k2, KeyLen = (uint)goodOpts[2].Key.Length, ValueUtf8 = v2, ValueLen = (uint)goodOpts[2].Val.Length };

                var req = new Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileRequest
                {
                    AbiVersion = Eil2LlvmIr.Native.LlvmCBackendExports.AbiVersion,
                    RootEimPtr = pEim,
                    RootEimLen = (nuint)eimBytes.Length,
                    TargetTripleUtf8 = pTriple,
                    TargetTripleLen = (uint)tripleBytes.Length,
                    OutputPathUtf8 = pOut,
                    OutputPathLen = (uint)objBytes.Length,
                    OutputKind = 0, // Object
                    OptLevel = 2,   // -O2
                    Flags = Eil2LlvmIr.Native.LlvmCBackendExports.FlagVerifyIr,
                    OptionsPtr = optArr,
                    OptionsCount = 3
                };
                Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileResult res = default;
                int rc = compile(&req, &res);
                try
                {
                    Assert.Equal(0, rc);
                    Assert.True(File.Exists(objPath));
                    byte[] elf = File.ReadAllBytes(objPath);
                    Assert.True(elf.Length > 64);
                    Assert.Equal((byte)0x7F, elf[0]);
                    Assert.Equal((byte)'E', elf[1]);
                    Assert.Equal((byte)'L', elf[2]);
                    Assert.Equal((byte)'F', elf[3]);
                }
                finally
                {
                    freeResult(&res);
                }
            }

            // 5. Full root module + in-memory LLVMLinkModules2(mainMod, rtMod) -> single ELF .o.
            string fullObjPath = Path.Combine(tempDir, "full.o");
            byte[] fullObjBytes = System.Text.Encoding.UTF8.GetBytes(fullObjPath);
            var fullOpts = new[] { Kv("lib_path", llvmPath), Kv("major_version", "22") };
            fixed (byte* pEim = eimBytes, pOut = fullObjBytes, pTriple = tripleBytes)
            fixed (byte* k0 = fullOpts[0].Key, v0 = fullOpts[0].Val, k1 = fullOpts[1].Key, v1 = fullOpts[1].Val)
            {
                var optArr = stackalloc Eil2LlvmIr.Native.LlvmCBackendExports.EishoUtf8Pair[2];
                optArr[0] = new() { KeyUtf8 = k0, KeyLen = (uint)fullOpts[0].Key.Length, ValueUtf8 = v0, ValueLen = (uint)fullOpts[0].Val.Length };
                optArr[1] = new() { KeyUtf8 = k1, KeyLen = (uint)fullOpts[1].Key.Length, ValueUtf8 = v1, ValueLen = (uint)fullOpts[1].Val.Length };

                var req = new Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileRequest
                {
                    AbiVersion = Eil2LlvmIr.Native.LlvmCBackendExports.AbiVersion,
                    RootEimPtr = pEim,
                    RootEimLen = (nuint)eimBytes.Length,
                    TargetTripleUtf8 = pTriple,
                    TargetTripleLen = (uint)tripleBytes.Length,
                    OutputPathUtf8 = pOut,
                    OutputPathLen = (uint)fullObjBytes.Length,
                    OutputKind = 0, // Object
                    OptLevel = 2,   // -O2
                    Flags = Eil2LlvmIr.Native.LlvmCBackendExports.FlagVerifyIr,
                    OptionsPtr = optArr,
                    OptionsCount = 2
                };
                Eil2LlvmIr.Native.LlvmCBackendExports.EishoCompileResult res = default;
                int rc = compile(&req, &res);
                try
                {
                    Assert.True(rc == 0, $"Full plugin compile failed with rc={rc}, diags={res.DiagsCount}");
                    Assert.True(File.Exists(fullObjPath));
                    byte[] elf = File.ReadAllBytes(fullObjPath);
                    Assert.True(elf.Length > 64);
                    Assert.Equal((byte)0x7F, elf[0]);
                    Assert.Equal((byte)'E', elf[1]);
                    Assert.Equal((byte)'L', elf[2]);
                    Assert.Equal((byte)'F', elf[3]);
                }
                finally
                {
                    freeResult(&res);
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UnnamedRootModule_LoadsAndEmits_WhileUnnamedModuleRefThrows()
    {
        // Unnamed root module (ModuleDef.NameStr == 0)
        var rootBuilder = new EishoBuilder();
        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        rootBuilder.TypeDefs.Add(new TypeDefRow { NameStr = rootBuilder.Strings.Add("Int32"), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        rootBuilder.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });
        rootBuilder.TypeDefs.SetSentinel(default);
        uint sig = rootBuilder.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], e => e.Nominal(i32Tok)).ToBytes());
        var body = new EilBodyBuilder(0);
        uint bb = body.DefineBlock();
        body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, 42)));
        var (off, len) = rootBuilder.Il.AppendConcrete(body.ToBytes());
        rootBuilder.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        var mainTok = MetaToken.Make(TableId.FuncDef, 0);
        rootBuilder.FuncDefs.Add(new FuncDefRow { NameStr = rootBuilder.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = sig, BodyRow = 0 });
        rootBuilder.FuncDefs.SetSentinel(default);
        var (gidLo, gidHi) = EishoFormat.ComputeModuleGlobalId128(string.Empty, string.Empty, string.Empty, EishoFormat.MajorVersion);
        rootBuilder.ModuleDefs.Add(new ModuleDefRow { NameStr = 0, AbiVersion = EishoFormat.MajorVersion, EntryPointFunc = mainTok, ConcreteIlEnd = rootBuilder.Il.ConcreteLength, GlobalIdLo = gidLo, GlobalIdHi = gidHi });

        var graph = ModuleGraph.LoadFromMemory(rootBuilder.BuildMetadata(), string.Empty);
        Assert.Equal(string.Empty, graph.Root.ModuleName);
        Assert.Equal($"_{gidLo:x16}{gidHi:x16}", graph.Root.GetIdentitySegment());

        var diags = new List<Eil2LlvmIrDiagnostic>();
        string ir = new LlvmModuleEmitter().Emit(
            graph.Root,
            TargetSpec.Parse("x86_64-unknown-linux-gnu"),
            SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
        Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("ret i32 42", ir);

        // Module with an unnamed ModuleRef dependency must fail loudly
        var badBuilder = new EishoBuilder();
        badBuilder.ModuleRefs.Add(new ModuleRefRow { CanonicalNameStr = 0, Flags = ModuleRefFlags.Direct });
        badBuilder.ModuleDefs.Add(new ModuleDefRow { NameStr = badBuilder.Strings.Add("Consumer"), ConcreteIlEnd = badBuilder.Il.ConcreteLength });
        Assert.Throws<InvalidDataException>(() => ModuleGraph.LoadFromMemory(badBuilder.BuildMetadata(), "Consumer"));
    }
}
