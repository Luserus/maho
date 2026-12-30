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
            string eibPath = Path.Combine(tempDir, "ExtMod.eim");
            File.WriteAllBytes(eibPath, b.BuildMetadata());
            var graph = ModuleGraph.Load(eibPath, []);
            var target = TargetSpec.Parse("x86_64-unknown-linux-gnu");
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string modIr = new LlvmModuleEmitter().Emit(graph.Root, target, SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(LlvmIrVerifier.Verify(modIr, "ExtMod"));
            Assert.Contains($"define i32 @{EilMangler.Mangle(["ExtMod", "UInt64", "ToString"])}(ptr noundef nonnull align 8 dereferenceable(8) %arg_0) nounwind", modIr);
            Assert.Contains($"define i32 @{EilMangler.Mangle(["ExtMod", "Int32", "ToString"])}(ptr noundef nonnull align 4 dereferenceable(4) %arg_0) nounwind", modIr);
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
            string eibPath = Path.Combine(tempDir, "RefMod.eim");
            File.WriteAllBytes(eibPath, b.BuildMetadata());
            var graph = ModuleGraph.Load(eibPath, []);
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
            string eibPath = Path.Combine(tempDir, "OptMod.eim");
            File.WriteAllBytes(eibPath, b.BuildMetadata());
            var graph = ModuleGraph.Load(eibPath, []);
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

    [Fact]
    public void SameNamedTypesInDifferentNamespaces_ProduceDistinctGenericAndVTableSymbols()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("NsMod");
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("Alpha"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("Beta"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Foo"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Foo"), Owner = MetaToken.Make(TableId.Namespace, 1), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_nsmangle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string eimPath = Path.Combine(tempDir, "NsMod.eim");
            File.WriteAllBytes(eimPath, b.BuildMetadata());
            var graph = ModuleGraph.Load(eimPath, []);

            var alphaFoo = new ResolvedType(graph.Root, 0);
            var betaFoo = new ResolvedType(graph.Root, 1);

            var envA = new Eil2LlvmIr.Mono.GenericEnv([alphaFoo]);
            var envB = new Eil2LlvmIr.Mono.GenericEnv([betaFoo]);

            Assert.NotEqual(envA.LlvmSuffix, envB.LlvmSuffix);
            Assert.Contains("Alpha", envA.LlvmSuffix);
            Assert.Contains("Beta", envB.LlvmSuffix);
            Assert.DoesNotContain("__g", envA.LlvmSuffix);
            Assert.StartsWith("I", envA.LlvmSuffix);
            Assert.EndsWith("E", envA.LlvmSuffix);

            Assert.NotEqual(
                LlvmVTableEmitter.ComputeTypeId(graph.Root, 0),
                LlvmVTableEmitter.ComputeTypeId(graph.Root, 1));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ModuleIdentitySegment_PreservesBoundaryAndDisambiguatesByIdentityMetadataOnly()
    {
        byte[] BuildMod(string modName, string moduleVersion, uint abiVersion, string nsName, int retVal)
        {
            var b = new EishoBuilder();
            uint nsIdx = 0;
            uint parent = EishoFormat.NoneIndex;
            foreach (string part in nsName.Split('.'))
            {
                b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add(part), ParentNs = parent });
                parent = nsIdx++;
            }
            b.Namespaces.SetSentinel(default);
            var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
            b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Int32"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
            b.TypeDefs.SetSentinel(default);
            var body = new EilBodyBuilder(paramCount: 0);
            uint bb = body.DefineBlock();
            body.EmitRet(bb, EilOperand.Constant(EilConst.Int(i32Tok, retVal)));
            var (off, len) = b.Il.AppendConcrete(body.ToBytes());
            b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off, IlLength = len, MaxStackOrRegs = body.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });
            b.FuncDefs.Add(new FuncDefRow { NameStr = b.Strings.Add("Ping"), Owner = MetaToken.Make(TableId.Namespace, parent), PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody), BodyRow = 0 });
            b.FuncDefs.SetSentinel(default);
            b.ModuleDefs.Add(new ModuleDefRow
            {
                NameStr = b.Strings.Add(modName),
                ModuleVersionStr = b.Strings.Add(moduleVersion),
                AbiVersion = abiVersion,
                ConcreteIlEnd = b.Il.ConcreteLength
            });
            return b.BuildMetadata();
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_modid_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string p1 = Path.Combine(tempDir, "m1.eim");
            string p2 = Path.Combine(tempDir, "m2.eim");
            string p3 = Path.Combine(tempDir, "m3.eim");
            string p4 = Path.Combine(tempDir, "m4.eim");
            string p5 = Path.Combine(tempDir, "m5.eim");
            string p6 = Path.Combine(tempDir, "m6.eim");

            // 1. Module/namespace boundary: Foo.Bar::Baz vs Foo::Bar.Baz
            File.WriteAllBytes(p1, BuildMod("Foo.Bar", "1.0.0", 1, "Baz", 1));
            File.WriteAllBytes(p2, BuildMod("Foo", "1.0.0", 1, "Bar.Baz", 1));
            // 2. Same module name, different module version / ABI version / body
            File.WriteAllBytes(p3, BuildMod("Utils", "1.0.0", 1, "Net", 10));
            File.WriteAllBytes(p4, BuildMod("Utils", "2.0.0", 1, "Net", 10));
            File.WriteAllBytes(p5, BuildMod("Utils", "1.0.0", 2, "Net", 10));
            File.WriteAllBytes(p6, BuildMod("Utils", "1.0.0", 1, "Net", 99)); // body-only change

            var g1 = ModuleGraph.Load(p1, []);
            var g2 = ModuleGraph.Load(p2, []);
            var g3 = ModuleGraph.Load(p3, []);
            var g4 = ModuleGraph.Load(p4, []);
            var g5 = ModuleGraph.Load(p5, []);
            var g6 = ModuleGraph.Load(p6, []);

            // Boundary separation
            Assert.NotEqual(g1.Root.GetFullFuncLlvmName(0), g2.Root.GetFullFuncLlvmName(0));
            // Identity metadata separation (module version and ABI version)
            Assert.NotEqual(g3.Root.GetFullFuncLlvmName(0), g4.Root.GetFullFuncLlvmName(0));
            Assert.NotEqual(g3.Root.GetFullFuncLlvmName(0), g5.Root.GetFullFuncLlvmName(0));
            // Stable ABI: editing only the body does NOT change the mangled symbol
            Assert.Equal(g3.Root.GetFullFuncLlvmName(0), g6.Root.GetFullFuncLlvmName(0));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryResolveTraitMethod_DisambiguatesMixedRangeAndConstBoolExtensions()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("RangeMod");
        b.Namespaces.Add(new NamespaceRow { NameStr = b.Strings.Add("Std"), ParentNs = EishoFormat.NoneIndex });
        b.Namespaces.SetSentinel(default);

        var nuintTok = MetaToken.Make(TableId.TypeDef, 0);
        var indexTok = MetaToken.Make(TableId.TypeDef, 1);
        var traitTok = MetaToken.Make(TableId.TypeDef, 2);

        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("NUInt"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("Index"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct) });
        b.TypeDefs.Add(new TypeDefRow { NameStr = b.Strings.Add("ResolveIndex"), Owner = MetaToken.Make(TableId.Namespace, 0), PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Trait) });
        b.TypeDefs.SetSentinel(default);
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = nuintTok, SignatureStr = b.Strings.Add("NUInt"), OpOrSysId = EilIntrinsicOps.TypeUSize });

        uint extNuintBlob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(nuintTok).ToBytes());
        uint extIdxFalseBlob = b.Blobs.Add(new TypeSignatureEncoder()
            .Generic(indexTok, [e => e.Nominal(nuintTok), e => e.Literal(4, "false"u8)])
            .ToBytes());
        uint extIdxTrueBlob = b.Blobs.Add(new TypeSignatureEncoder()
            .Generic(indexTok, [e => e.Nominal(nuintTok), e => e.Literal(4, "true"u8)])
            .ToBytes());

        var extNuintTok = MetaToken.Make(TableId.ExtensionDef, 0);
        var extIdxFalseTok = MetaToken.Make(TableId.ExtensionDef, 1);
        var extIdxTrueTok = MetaToken.Make(TableId.ExtensionDef, 2);

        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Make(TableId.Namespace, 0), TargetTypeBlob = extNuintBlob, TargetTypeToken = nuintTok, FirstMethod = 1, FirstProperty = 0 });
        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Make(TableId.Namespace, 0), TargetTypeBlob = extIdxFalseBlob, TargetTypeToken = indexTok, FirstMethod = 2, FirstProperty = 0 });
        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Make(TableId.Namespace, 0), TargetTypeBlob = extIdxTrueBlob, TargetTypeToken = indexTok, FirstMethod = 3, FirstProperty = 0 });
        b.ExtensionDefs.SetSentinel(new ExtensionDefRow { FirstMethod = 4, FirstProperty = 0 });

        uint resolveName = b.Strings.Add("Resolve");
        var emptyBody = new EilBodyBuilder(paramCount: 0);
        uint bb = emptyBody.DefineBlock();
        emptyBody.EmitRet(bb, EilOperand.Constant(EilConst.Int(nuintTok, 0)));
        var (off0, len0) = b.Il.AppendConcrete(emptyBody.ToBytes());
        b.FunctionBodies.Add(new FunctionBodyRow { IlOffset = off0, IlLength = len0, MaxStackOrRegs = emptyBody.TotalVarCount, FirstLocalVar = EishoFormat.NoneIndex, FirstExceptionClause = EishoFormat.NoneIndex, FirstLocalFunc = EishoFormat.NoneIndex, FirstLocalType = EishoFormat.NoneIndex, DeferredConstRow = EishoFormat.NoneIndex });

        // Row 0: trait method ResolveIndex.Resolve
        b.FuncDefs.Add(new FuncDefRow { NameStr = resolveName, Owner = traitTok, PackedFlags = FuncDefRow.Pack(FuncFlags.None), BodyRow = EishoFormat.NoneIndex });
        // Row 1: NUInt.Resolve
        b.FuncDefs.Add(new FuncDefRow { NameStr = resolveName, Owner = extNuintTok, PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), BodyRow = 0 });
        // Row 2: Index<NUInt, false>.Resolve
        b.FuncDefs.Add(new FuncDefRow { NameStr = resolveName, Owner = extIdxFalseTok, PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), BodyRow = 0 });
        // Row 3: Index<NUInt, true>.Resolve
        b.FuncDefs.Add(new FuncDefRow { NameStr = resolveName, Owner = extIdxTrueTok, PackedFlags = FuncDefRow.Pack(FuncFlags.HasBody), BodyRow = 0 });
        b.FuncDefs.SetSentinel(default);
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_range_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string eimPath = Path.Combine(tempDir, "RangeMod.eim");
            File.WriteAllBytes(eimPath, b.BuildMetadata());
            var graph = ModuleGraph.Load(eimPath, []);

            var nuintArg = Eil2LlvmIr.Mono.ResolvedTypeArg.Nominal(new ResolvedType(graph.Root, 0));
            var idxFalseArg = Eil2LlvmIr.Mono.ResolvedTypeArg.Generic(
                new ResolvedType(graph.Root, 1),
                [nuintArg, Eil2LlvmIr.Mono.ResolvedTypeArg.Literal(4, "false")]);
            var idxTrueArg = Eil2LlvmIr.Mono.ResolvedTypeArg.Generic(
                new ResolvedType(graph.Root, 1),
                [nuintArg, Eil2LlvmIr.Mono.ResolvedTypeArg.Literal(4, "true")]);

            // Distinct mangling for false vs true literal generic args.
            Assert.NotEqual(
                new Eil2LlvmIr.Mono.GenericEnv([idxFalseArg]).LlvmSuffix,
                new Eil2LlvmIr.Mono.GenericEnv([idxTrueArg]).LlvmSuffix);

            var env = new Eil2LlvmIr.Mono.GenericEnv([nuintArg, idxTrueArg]);
            var traitMethod = new ResolvedFunc(graph.Root, 0);

            Assert.True(env.TryResolveTraitMethod(traitMethod, graph, nuintArg, out var startImpl, out _));
            Assert.Equal(1, startImpl.FuncRow);

            Assert.True(env.TryResolveTraitMethod(traitMethod, graph, idxFalseArg, out var falseImpl, out _));
            Assert.Equal(2, falseImpl.FuncRow);

            Assert.True(env.TryResolveTraitMethod(traitMethod, graph, idxTrueArg, out var endImpl, out _));
            Assert.Equal(3, endImpl.FuncRow);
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
