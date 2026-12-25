using System.Linq;
using EishoCodec;
using EishoCodec.Container;
using EishoCodec.Heaps;
using EishoCodec.IL;
using Maho.Lowering;
using Maho.Lowering.IL;
using Xunit;

namespace Maho.Tests.Tooling;

public sealed class EilLoweringTests
{
    [Fact]
    public void Lowerer_EmitsUnifiedEilWithConcreteAndOpenGenericSplitAndVerifies()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace IlDemo {
                public func Identity<T>(x: T) -> T {
                    return x;
                }

                public func Constant() -> int32 {
                    return 7;
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "IlDemo.mh", options: new CompilationOptions { ModuleName = "IlDemo" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(result.IlBytes);

        var ilContainer = new ContainerReader(result.IlBytes!);
        Assert.Equal(EishoFormat.IlMagic, ilContainer.Header.Magic);
        Assert.True(ilContainer.TryGetSection(EishoFormat.SectionIl, out var ilStream));

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        ulong concreteEnd = reader.ModuleDefs[0].ConcreteIlEnd;

        int constIdx = Enumerable.Range(0, reader.FuncDefs.Length)
            .First(i => reader.Strings.GetString(reader.FuncDefs[i].NameStr) == "Constant");
        int idIdx = Enumerable.Range(0, reader.FuncDefs.Length)
            .First(i => reader.Strings.GetString(reader.FuncDefs[i].NameStr) == "Identity");

        var constFunc = reader.FuncDefs[constIdx];
        var idFunc = reader.FuncDefs[idIdx];
        Assert.True(constFunc.Flags.HasFlag(FuncFlags.HasBody));
        Assert.True(idFunc.Flags.HasFlag(FuncFlags.HasBody | FuncFlags.IsOpenGenericBody));

        var constBodyRow = reader.FunctionBodies[(int)constFunc.BodyRow];
        var idBodyRow = reader.FunctionBodies[(int)idFunc.BodyRow];
        Assert.True(constBodyRow.IlOffset < concreteEnd);
        Assert.True(idBodyRow.IlOffset >= concreteEnd);

        var constDecoded = EilReader.Decode(ilStream.Slice((int)constBodyRow.IlOffset, (int)constBodyRow.IlLength));
        var idDecoded = EilReader.Decode(ilStream.Slice((int)idBodyRow.IlOffset, (int)idBodyRow.IlLength));

        Assert.Empty(EilVerifier.Verify(constDecoded, isConcrete: true));
        Assert.Empty(EilVerifier.Verify(idDecoded, isConcrete: false));

        // Verify constant body emits const.int (not old const.i32) and ret (not ret.void)
        var retInst = constDecoded.Blocks[0].Instructions[^1];
        Assert.Equal(EilOpCode.Ret, retInst.OpCode);
        Assert.Equal(EilOperandKind.Const, retInst.Operands[0].Kind);
        Assert.Equal(EilConstKind.Int, retInst.Operands[0].Const.Kind);
        Assert.Equal(7, retInst.Operands[0].Const.IntValue);
    }

    [Fact]
    public void IntrinsicBinding_PopulatesCanonicalOpOrSysIdForScalarTypes()
    {
        var comp = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\npublic struct Dummy;", "Intr.mh", options: new CompilationOptions { ModuleName = "Intr" });
        var lowered = Lowerer.Lower(comp, EishoEmitOptions.Dev);
        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.IntrinsicBindings.Length > 0);
        Assert.Contains(Enumerable.Range(0, reader.IntrinsicBindings.Length), i => reader.IntrinsicBindings[i].OpOrSysId == EilIntrinsicOps.TypeI32);
    }

    [Fact]
    public void Lowerer_DoesNotEmitAfterEarlyReturnInIfBranches()
    {
        string source = CompilerTestBed.FullPrelude + """

            namespace EarlyRet {
                public func Abs(flag: bool, x: int32, y: int32) -> int32 {
                    if (flag) {
                        return x;
                    }
                    return y;
                }

                public func Choose(flag: bool, a: int32, b: int32) -> int32 {
                    if (flag) {
                        return a;
                    } else {
                        return b;
                    }
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "EarlyRet.mh", options: new CompilationOptions { ModuleName = "EarlyRet" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(result.IlBytes);

        var ilContainer = new ContainerReader(result.IlBytes!);
        Assert.True(ilContainer.TryGetSection(EishoFormat.SectionIl, out var ilStream));

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        foreach (string name in new[] { "Abs", "Choose" })
        {
            int idx = Enumerable.Range(0, reader.FuncDefs.Length)
                .First(i => reader.Strings.GetString(reader.FuncDefs[i].NameStr) == name);
            var fb = reader.FunctionBodies[(int)reader.FuncDefs[idx].BodyRow];
            var body = EilReader.Decode(ilStream.Slice((int)fb.IlOffset, (int)fb.IlLength), out int bytesRead);
            Assert.Equal((int)fb.IlLength, bytesRead);
            Assert.Empty(EilVerifier.Verify(body, isConcrete: true));
        }

        // Choose has both branches returning, so it should not allocate an empty join block.
        int chooseIdx = Enumerable.Range(0, reader.FuncDefs.Length)
            .First(i => reader.Strings.GetString(reader.FuncDefs[i].NameStr) == "Choose");
        var chooseFb = reader.FunctionBodies[(int)reader.FuncDefs[chooseIdx].BodyRow];
        var chooseBody = EilReader.Decode(ilStream.Slice((int)chooseFb.IlOffset, (int)chooseFb.IlLength));
        Assert.Equal(3, chooseBody.Blocks.Count);
    }

    [Fact]
    public void ExpressionBodiedComputedProperty_ParsesResolvesAndLowersCleanly()
    {
        string source = CompilerTestBed.FullPrelude + """

            public struct Boxed {
                public value: int32;
                public Doubled: int32 => this->value;
                public static Zero: int32 => 0;
            }

            public func Use(b: Boxed&) -> int32 {
                let z: int32 = Boxed.Zero;
                return b->Doubled;
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "ExprProp.mh", options: new CompilationOptions { ModuleName = "ExprProp" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(result.IlBytes);
        var ilContainer = new ContainerReader(result.IlBytes!);
        Assert.True(ilContainer.TryGetSection(EishoFormat.SectionIl, out var ilStream));

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.PropertyDefs.Length >= 2);
        for (int i = 0; i < reader.PropertyDefs.Length; i++)
            Assert.False(reader.PropertyDefs[i].GetterFunc.IsNull);

        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (fd.BodyRow == EishoFormat.NoneIndex) continue;
            var fb = reader.FunctionBodies[(int)fd.BodyRow];
            if (fb.IlLength == 0) continue;
            var body = EilReader.Decode(ilStream.Slice((int)fb.IlOffset, (int)fb.IlLength));
            Assert.Empty(EilVerifier.Verify(body, isConcrete: fb.IlOffset < reader.ModuleDefs[0].ConcreteIlEnd));
        }
    }

    [Fact]
    public void Lowerer_LowersModuleInitMatchLoopsObjectInitAndGotoCleanly()
    {
        string source = CompilerTestBed.FullPrelude + """

            #pragma toplevel enable

            public struct Point {
                public x: int32;
                public y: int32;
            }

            public func MakePoint(a: int32, b: int32, flag: bool) -> int32 {
                let p: Point = new Point { x = a, y = b };
                let r: int32 = match (flag) {
                    true => p.x,
                    false => p.y
                };
                if (flag) {
                    goto done;
                }
            done:
                return r;
            }

            let val: int32 = MakePoint(1, 2, true);
            """;

        var comp = MahoCompiler.CompileSource(source, "AllConstructs.mh", options: new CompilationOptions { ModuleName = "AllConstructs" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(result.IlBytes);
        var ilContainer = new ContainerReader(result.IlBytes!);
        Assert.True(ilContainer.TryGetSection(EishoFormat.SectionIl, out var ilStream));

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        // EntryPoint points to synthetic ModuleInit
        var entryTok = reader.ModuleDefs[0].EntryPointFunc;
        Assert.False(entryTok.IsNull);
        Assert.Equal(SpecialFunctionKind.ModuleInit, reader.FuncDefs[(int)entryTok.Row].SpecialKind);

        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (fd.BodyRow == EishoFormat.NoneIndex) continue;
            var fb = reader.FunctionBodies[(int)fd.BodyRow];
            if (fb.IlLength == 0) continue;
            var body = EilReader.Decode(ilStream.Slice((int)fb.IlOffset, (int)fb.IlLength));
            Assert.Empty(EilVerifier.Verify(body, isConcrete: fb.IlOffset < reader.ModuleDefs[0].ConcreteIlEnd));
        }
    }

    [Fact]
    public void Lowerer_EmitsVariantPayloadBindingAndDefaultGenericMethodSpec()
    {
        string source = CompilerTestBed.FullPrelude + """

            public enum Maybe<T> {
                Some(value: T),
                None
            }

            public struct DefaultAlloc {}

            public struct Boxed<T, A = DefaultAlloc> {
                public value: T;
                public func Make() -> int32 { return 7; }
            }

            public func UnwrapOrZero(m: Maybe<int32>) -> int32 {
                let res: int32 = match (m) {
                    Some(x) => x,
                    None => 0
                };
                let b: int32 = Boxed<int32>.Make();
                return res;
            }
            """;

        var comp = MahoCompiler.CompileSource(source, "Milestone5.mh", options: new CompilationOptions { ModuleName = "Milestone5" });
        Assert.DoesNotContain(comp.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(result.IlBytes);
        var ilContainer = new ContainerReader(result.IlBytes!);
        Assert.True(ilContainer.TryGetSection(EishoFormat.SectionIl, out var ilStream));

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool sawVariantProj = false;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (fd.BodyRow == EishoFormat.NoneIndex) continue;
            var fb = reader.FunctionBodies[(int)fd.BodyRow];
            if (fb.IlLength == 0) continue;
            var body = EilReader.Decode(ilStream.Slice((int)fb.IlOffset, (int)fb.IlLength));
            Assert.Empty(EilVerifier.Verify(body, isConcrete: fb.IlOffset < reader.ModuleDefs[0].ConcreteIlEnd));
            foreach (var blk in body.Blocks)
            {
                foreach (var inst in blk.Instructions)
                {
                    if (inst.OpCode is EilOpCode.AssignInit or EilOpCode.Assign &&
                        inst.Operands.Length > 0 &&
                        inst.Operands[0].Kind != EilOperandKind.Const &&
                        inst.Operands[0].Place.Projections is { Length: > 0 } ps &&
                        ps[0].Kind == EilPlaceProjKind.Variant)
                    {
                        sawVariantProj = true;
                    }
                }
            }
        }

        Assert.True(sawVariantProj, "Expected match arm Some(x) to emit an AssignInit reading the Variant payload projection.");
        Assert.True(reader.MethodSpecs.Length >= 1, "Expected MethodSpec for Boxed<int32>.Make() with defaulted generic type argument.");
    }
}
