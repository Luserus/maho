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
            Assert.Matches(@"define i32 @.*FnDefault\(\) \{", ir);
            Assert.Matches(@"define i32 @.*FnAggressive\(\) inlinehint \{", ir);
            Assert.Matches(@"define i32 @.*FnAlways\(\) alwaysinline \{", ir);
            Assert.Matches(@"define i32 @.*FnNever\(\) noinline \{", ir);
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
}
