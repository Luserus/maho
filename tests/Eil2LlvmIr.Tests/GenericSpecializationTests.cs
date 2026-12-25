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
using Eil2LlvmIr.Target;
using Xunit;

namespace Eil2LlvmIr.Tests;

public sealed class GenericSpecializationTests
{
    [Fact]
    public void ExtensionMethodsWithDifferentTargets_EmitDistinctLlvmSymbols()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("ExtMod");
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("ExtMod"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var u64Tok = MetaToken.Make(TableId.TypeDef, 0);
        var i32Tok = MetaToken.Make(TableId.TypeDef, 1);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("UInt64"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.SetSentinel(default);

        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = u64Tok, SignatureStr = b.Strings.Add("UInt64"), OpOrSysId = EilIntrinsicOps.TypeU64 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, SignatureStr = b.Strings.Add("Int32"), OpOrSysId = EilIntrinsicOps.TypeI32 });

        uint u64Sig = b.Blobs.Add(new TypeSignatureEncoder().Nominal(u64Tok).ToBytes());
        uint i32Sig = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes());
        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Make(TableId.Namespace, 0), TargetTypeBlob = u64Sig, TargetTypeToken = u64Tok, FirstGenericParam = 0, FirstMethod = 0, FirstProperty = 0 });
        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Make(TableId.Namespace, 0), TargetTypeBlob = i32Sig, TargetTypeToken = i32Tok, FirstGenericParam = 0, FirstMethod = 1, FirstProperty = 0 });
        b.ExtensionDefs.SetSentinel(new ExtensionDefRow { FirstGenericParam = 0, FirstMethod = 2, FirstProperty = 0 });

        uint fnSigU64 = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(u64Tok))], r => r.Nominal(i32Tok)).ToBytes());
        uint fnSigI32 = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok))], r => r.Nominal(i32Tok)).ToBytes());

        var bodyU64 = new EilBodyBuilder(paramCount: 1);
        uint b0u = bodyU64.DefineBlock();
        bodyU64.EmitRet(b0u, EilOperand.Constant(EilConst.Int(i32Tok, 64)));
        var (offU, lenU) = b.Il.AppendConcrete(bodyU64.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = offU, IlLength = lenU, MaxStackOrRegs = bodyU64.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        var bodyI32 = new EilBodyBuilder(paramCount: 1);
        uint b0i = bodyI32.DefineBlock();
        bodyI32.EmitRet(b0i, EilOperand.Constant(EilConst.Int(i32Tok, 32)));
        var (offI, lenI) = b.Il.AppendConcrete(bodyI32.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = offI, IlLength = lenI, MaxStackOrRegs = bodyI32.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("ToString"), Owner = MetaToken.Make(TableId.ExtensionDef, 0), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = fnSigU64, BodyRow = 0 });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("ToString"), Owner = MetaToken.Make(TableId.ExtensionDef, 1), PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), SignatureBlob = fnSigI32, BodyRow = 1 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_extmangle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string eibPath = Path.Combine(tempDir, "ExtMod.eib");
            File.WriteAllBytes(eibPath, b.BuildBundle());
            var graph = ModuleGraph.Load(eibPath, null, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "ExtMod"));
            Assert.Contains("define i32 @ExtMod.UInt64.ToString(ptr %arg_0)", modIr);
            Assert.Contains("define i32 @ExtMod.Int32.ToString(ptr %arg_0)", modIr);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ThinRefParamBorrowAndPointeeDeref_LoadExactWidth_AndExecuteWithClang()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("RefMod");
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("RefMod"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.SetSentinel(default);
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, SignatureStr = b.Strings.Add("Int32"), OpOrSysId = EilIntrinsicOps.TypeI32 });

        uint readSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [p => p.Reference(false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok))], r => r.Nominal(i32Tok)).ToBytes());
        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], r => r.Nominal(i32Tok)).ToBytes());

        var readTok = MetaToken.Make(TableId.FuncDef, 0);
        var fwdTok = MetaToken.Make(TableId.FuncDef, 1);
        var mainTok = MetaToken.Make(TableId.FuncDef, 2);

        // ReadVal(x: Int32&) -> Int32 { return *x; }
        var readBody = new EilBodyBuilder(paramCount: 1);
        uint rb0 = readBody.DefineBlock();
        readBody.EmitRet(rb0, EilOperand.Copy(EilPlace.Var(0, EilPlaceProj.DerefRef())));
        var (rOff, rLen) = b.Il.AppendConcrete(readBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = rOff, IlLength = rLen, MaxStackOrRegs = readBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        // Forward(x: Int32&) -> Int32 { return ReadVal(&x); }
        var fwdBody = new EilBodyBuilder(paramCount: 1);
        uint fb0 = fwdBody.DefineBlock();
        uint fPtr = fwdBody.AddTemp();
        uint fRes = fwdBody.AddTemp();
        fwdBody.EmitBorrow(fb0, isMut: false, EilPlace.Var(fPtr), EilPlace.Var(0), EilBorrowKind.EphemeralCall);
        fwdBody.EmitCall(fb0, EilPlace.Var(fRes), readTok, [EilOperand.MoveVar(fPtr)]);
        fwdBody.EmitRet(fb0, EilOperand.MoveVar(fRes));
        var (fOff, fLen) = b.Il.AppendConcrete(fwdBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = fOff, IlLength = fLen, MaxStackOrRegs = fwdBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        // Main() -> Int32 { let v: Int32 = 42; return Forward(&v); }
        var mainBody = new EilBodyBuilder();
        uint mb0 = mainBody.DefineBlock();
        ushort vSlot = mainBody.AddVar();
        uint mPtr = mainBody.AddTemp();
        uint mRes = mainBody.AddTemp();
        mainBody.EmitAssignInit(mb0, EilPlace.Var(vSlot), EilOperand.Constant(EilConst.Int(i32Tok, 42)));
        mainBody.EmitBorrow(mb0, isMut: false, EilPlace.Var(mPtr), EilPlace.Var(vSlot), EilBorrowKind.EphemeralCall);
        mainBody.EmitCall(mb0, EilPlace.Var(mRes), fwdTok, [EilOperand.MoveVar(mPtr)]);
        mainBody.EmitRet(mb0, EilOperand.MoveVar(mRes));
        var (mOff, mLen) = b.Il.AppendConcrete(mainBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = mOff, IlLength = mLen, MaxStackOrRegs = mainBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("ReadVal"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = readSig, BodyRow = 0 });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Forward"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = readSig, BodyRow = 1 });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = mainSig, BodyRow = 2 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_thinref_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string eibPath = Path.Combine(tempDir, "RefMod.eib");
            File.WriteAllBytes(eibPath, b.BuildBundle());
            var graph = ModuleGraph.Load(eibPath, null, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            string rtIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Exe);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "RefMod"));
            Assert.Contains("load i32, ptr %t", modIr);

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
            {
                string modLl = Path.Combine(tempDir, "mod.ll");
                string rtLl = Path.Combine(tempDir, "eirt.ll");
                string exe = Path.Combine(tempDir, "refmod");
                File.WriteAllText(modLl, modIr);
                File.WriteAllText(rtLl, rtIr);
                var link = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exe}\" \"{modLl}\" \"{rtLl}\"");
                Assert.True(link.ExitCode == 0, $"clang-22 failed:\n{link.StdErr}");
                var run = RunProcess(exe, string.Empty);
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
    public void OptionalEnumVariantPayload_ExtractsPointerAtOffset4_AndExecutesWithClang()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("OptMod");
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("OptMod"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        var someTok = MetaToken.Make(TableId.VariantDef, 0);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Optional"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Enum), FirstVariant = 0 });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstVariant = 2 });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, SignatureStr = b.Strings.Add("Int32"), OpOrSysId = EilIntrinsicOps.TypeI32 });

        uint i32RefBlob = b.Blobs.Add(new TypeSignatureEncoder().Reference(false, LifetimeKind.Static, 0, x => x.Nominal(i32Tok)).ToBytes());
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("Some"), DiscriminantOrIndex = 0, VariantKind = VariantKind.EnumTuple, PayloadRef = i32RefBlob });
        b.VariantDefs.Add(new VariantDefRow { NameStr = b.Strings.Add("None"), DiscriminantOrIndex = 1, VariantKind = VariantKind.EnumUnit });

        uint mainSig = b.Blobs.Add(new TypeSignatureEncoder().Function(CallingConventionKind.Default, [], r => r.Nominal(i32Tok)).ToBytes());
        var mainTok = MetaToken.Make(TableId.FuncDef, 0);

        var body = new EilBodyBuilder();
        uint b0 = body.DefineBlock();
        uint bSome = body.DefineBlock();
        uint bNone = body.DefineBlock();
        ushort vSlot = body.AddVar();
        ushort pSlot = body.AddVar();
        uint vPtr = body.AddTemp();
        uint optVal = body.AddTemp();
        uint disc = body.AddTemp();

        uint lvdBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes());
        b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = lvdBlob });
        b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = i32RefBlob });

        body.EmitAssignInit(b0, EilPlace.Var(vSlot), EilOperand.Constant(EilConst.Int(i32Tok, 55)));
        body.EmitBorrow(b0, isMut: false, EilPlace.Var(vPtr), EilPlace.Var(vSlot), EilBorrowKind.AliasOrRef);
        body.EmitAggVariant(b0, EilPlace.Var(optVal), someTok, [EilOperand.CopyVar(vPtr)]);
        body.EmitAggDiscriminant(b0, EilPlace.Var(disc), EilPlace.Var(optVal));
        body.EmitSwitch(b0, EilOperand.MoveVar(disc), bNone, [(0, bSome)]);

        body.EmitAssignInit(bSome, EilPlace.Var(pSlot), EilOperand.Copy(EilPlace.Var(optVal, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = someTok })));
        body.EmitRet(bSome, EilOperand.Copy(EilPlace.Var(pSlot, EilPlaceProj.DerefRef())));

        body.EmitRet(bNone, EilOperand.Constant(EilConst.Int(i32Tok, 0)));

        var (off, len) = b.Il.AppendConcrete(body.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = 0, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
        b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Main"), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), SignatureBlob = mainSig, BodyRow = 0 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, EntryPointFunc = mainTok, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_optvar_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string eibPath = Path.Combine(tempDir, "OptMod.eib");
            File.WriteAllBytes(eibPath, b.BuildBundle());
            var graph = ModuleGraph.Load(eibPath, null, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);
            string rtIr = LlvmRuntimeEmitter.Emit(graph, target, SysMode.Libc, EhMode.Abort, EntryMode.Exe);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "OptMod"));
            Assert.Contains("getelementptr inbounds i8, ptr", modIr);

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/clang-22"))
            {
                string modLl = Path.Combine(tempDir, "mod.ll");
                string rtLl = Path.Combine(tempDir, "eirt.ll");
                string exe = Path.Combine(tempDir, "optmod");
                File.WriteAllText(modLl, modIr);
                File.WriteAllText(rtLl, rtIr);
                var link = RunProcess("/usr/bin/clang-22", $"-Wno-override-module -o \"{exe}\" \"{modLl}\" \"{rtLl}\"");
                Assert.True(link.ExitCode == 0, $"clang-22 failed:\n{link.StdErr}");
                var run = RunProcess(exe, string.Empty);
                Assert.Equal(55, run.ExitCode);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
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
}
