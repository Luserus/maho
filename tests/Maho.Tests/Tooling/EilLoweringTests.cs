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
    public void Monomorphizer_SpecializesOpenGenericAndGeneratesMangledFuncInst()
    {
        var tTok = MetaToken.Make(TableId.TypeDef, 5);
        var i32Tok = MetaToken.Make(TableId.TypeDef, 3);
        var fnTok = MetaToken.Make(TableId.FuncDef, 10);

        var open = new EilBodyBuilder(paramCount: 1, varCount: 2, EilBodyFlags.IsOpenGeneric);
        uint bb = open.DefineBlock();
        open.EmitVarLive(bb, 1);
        open.EmitAssignInit(bb, EilPlace.Var(1), EilOperand.CopyOrMoveVar(0));
        open.EmitDropAuto(bb, EilPlace.Var(0));
        open.EmitRet(bb, EilOperand.CopyOrMoveVar(1));
        var openBody = EilReader.Decode(open.ToBytes());

        var comp = MahoCompiler.CompileSource(CompilerTestBed.FullPrelude + "\npublic struct Placeholder;", "Mono.mh", options: new CompilationOptions { ModuleName = "Mono" });
        var ctx = new LoweringContext(comp.Context, EishoEmitOptions.AotJit);
        var instTok = Monomorphizer.SpecializeFunction(ctx, openBody, new MonomorphSpec
        {
            GenericFuncToken = fnTok,
            GenericFuncPath = ["App", "Id"],
            Args = [EilMangleArg.Type("Std", "int32")],
            ArgsAreTriviallyCopy = true,
            ArgsAreTriviallyDrop = true,
            TypeSubstitutions = new() { [tTok] = i32Tok }
        });

        Assert.Equal(TableId.FuncInst, instTok.Table);
        var fi = ctx.Builder.FuncInsts[(int)instTok.Row];
        var strReader = new StringHeapReader(ctx.Builder.Strings.ToBytes());
        Assert.Equal("_E3App2IdI3Std5int32E", strReader.GetString(fi.MangledNameStr));
        Assert.True(fi.Flags.HasFlag(FuncInstFlags.IsComdat | FuncInstFlags.HasBody));

        var (ilBytes, _) = ctx.Builder.Il.Build(includeOpenGeneric: false);
        var fb = ctx.Builder.FunctionBodies[(int)fi.BodyRow];
        var concreteDecoded = EilReader.Decode(ilBytes.AsSpan((int)fb.IlOffset, (int)fb.IlLength));
        Assert.Empty(EilVerifier.Verify(concreteDecoded, isConcrete: true));
        Assert.DoesNotContain(concreteDecoded.Blocks[0].Instructions, i => i.OpCode == EilOpCode.DropAuto);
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
}
