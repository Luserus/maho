using System;
using System.Collections.Generic;
using System.IO;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Graph;
using Eil2LlvmIr.Target;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Xunit;

namespace Eil2LlvmIr.Tests;

public sealed class ReflectionEmitterTests
{
    private static string BuildSampleModule(FuncFlags extraFnFlags = FuncFlags.None, bool withGlobal = false)
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("ReflSample");
        uint nsName = b.Strings.Add("Sample");
        b.Namespaces.Add(new NamespaceRow { ParentNs = EishoFormat.NoneIndex, NameStr = nsName });
        b.Namespaces.SetSentinel(default);

        var i32Tok = MetaToken.Make(TableId.TypeDef, 0);
        uint i32Blob = b.Blobs.Add(new TypeSignatureEncoder().Nominal(i32Tok).ToBytes());
        b.TypeDefs.Add(new TypeDefRow
        {
            NameStr = b.Strings.Add("Int32"),
            Owner = MetaToken.Make(TableId.Namespace, 0),
            PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct),
            FirstField = 0,
            FirstMethod = 0
        });
        b.IntrinsicBindings.Add(new IntrinsicBindingRow { Target = i32Tok, OpOrSysId = EilIntrinsicOps.TypeI32 });

        b.TypeDefs.Add(new TypeDefRow
        {
            NameStr = b.Strings.Add("Point"),
            Owner = MetaToken.Make(TableId.Namespace, 0),
            PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct),
            FirstField = 0,
            FirstMethod = 0
        });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstField = 2, FirstMethod = 0 });

        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("x"), Flags = VarFlags.None, TypeBlob = i32Blob, ByteOffset = 0 });
        b.FieldDefs.Add(new FieldDefRow { NameStr = b.Strings.Add("y"), Flags = VarFlags.None, TypeBlob = i32Blob, ByteOffset = 4 });
        b.FieldDefs.SetSentinel(default);

        if (withGlobal)
        {
            b.GlobalDefs.Add(new GlobalDefRow
            {
                NameStr = b.Strings.Add("Counter"),
                NamespaceRow = 0,
                Flags = VarFlags.Mut,
                TypeBlob = i32Blob
            });
            b.GlobalDefs.SetSentinel(default);
        }

        b.ParamDefs.Add(new ParamDefRow { NameStr = b.Strings.Add("v"), Flags = VarFlags.None, TypeBlob = i32Blob });
        uint fnSig = b.Blobs.Add(new TypeSignatureEncoder().Function(
            CallingConventionKind.Default,
            [e => e.Nominal(i32Tok)],
            e => e.Nominal(i32Tok)).ToBytes());

        var body = new EilBodyBuilder(1);
        uint bb = body.DefineBlock();
        body.EmitRet(bb, EilOperand.CopyVar(0));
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
            NameStr = b.Strings.Add("Echo"),
            Owner = MetaToken.Make(TableId.Namespace, 0),
            PackedFlags = FuncDefRow.Pack(FuncFlags.Static | FuncFlags.HasBody | extraFnFlags),
            SignatureBlob = fnSig,
            FirstParam = 0,
            BodyRow = 0
        });
        b.FuncDefs.SetSentinel(new FuncDefRow { FirstParam = 1 });
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName, ModuleVersionStr = b.Strings.Add("1.0.0"), AbiVersion = 1, ConcreteIlEnd = b.Il.ConcreteLength });

        string tempDir = Path.Combine(Path.GetTempPath(), "eil2llvmir_refl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string bundlePath = Path.Combine(tempDir, "ReflSample.eim");
        File.WriteAllBytes(bundlePath, b.BuildMetadata());
        return bundlePath;
    }

    [Fact]
    public void ReflectionTables_OmittedByDefault_WhenUnreferenced()
    {
        string path = BuildSampleModule(withGlobal: true);
        try
        {
            var graph = ModuleGraph.Load(path, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.DoesNotContain("@__eisho_reflect_type_map", ir);
            Assert.DoesNotContain("@__eisho_reflect_modules", ir);
            Assert.DoesNotContain("@__eisho_rt_find_type_reflect", ir);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReflectionTables_EmitReflection_ProducesVerifiedSideTables()
    {
        string path = BuildSampleModule(withGlobal: true);
        try
        {
            var graph = ModuleGraph.Load(path, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph, emitReflection: true);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains("%__eisho_FieldInfo", ir);
            Assert.Contains("%__eisho_ParamInfo", ir);
            Assert.Contains("%__eisho_FunctionInfo", ir);
            Assert.Contains("%__eisho_GlobalInfo", ir);
            Assert.Contains("%__eisho_TypeReflect", ir);
            Assert.Contains("%__eisho_ModuleInfo", ir);
            Assert.Contains("@__eisho_reflect_type_map", ir);
            Assert.Contains("@__eisho_reflect_modules", ir);
            Assert.Contains("define internal ptr @__eisho_rt_find_type_reflect(i64 %type_id)", ir);
            Assert.Contains("c\"Point\\00\"", ir);
            Assert.Contains("c\"Counter\\00\"", ir);
            Assert.Contains("c\"Echo\\00\"", ir);

            var verifyDiags = LlvmIrVerifier.Verify(ir, "ReflSample");
            Assert.DoesNotContain(verifyDiags, d => d.Severity == DiagnosticSeverity.Error);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ReflectionWarnings_NoReflectionAndEmitFlags_EmitEI1012AndEI1013()
    {
        string path = BuildSampleModule(extraFnFlags: FuncFlags.ReflectsReadonly | FuncFlags.ReflectsEmit);
        try
        {
            var graph = ModuleGraph.Load(path, []);
            var diags = new List<Eil2LlvmIrDiagnostic>();
            string ir = new LlvmModuleEmitter().Emit(
                graph.Root, TargetSpec.Parse("x86_64-unknown-linux-gnu"),
                SysMode.Libc, EhMode.Abort, GcMode.None, diags, graph, noReflection: true);

            Assert.DoesNotContain(diags, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Contains(diags, d => d.Code == DiagnosticCodes.ReflectionMetadataStripped && d.Severity == DiagnosticSeverity.Warning);
            Assert.Contains(diags, d => d.Code == DiagnosticCodes.ReflectionEmitUnavailable && d.Severity == DiagnosticSeverity.Warning);
            Assert.DoesNotContain("@__eisho_reflect_type_map", ir);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch { }
        }
    }
}
