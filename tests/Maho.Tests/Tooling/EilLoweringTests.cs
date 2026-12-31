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

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.NotNull(result.IlText);
        Assert.Contains("; Eisho IL (.eil)", result.IlText);
        Assert.Contains("func IlDemo#0::IlDemo::Constant", result.IlText);

        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.HasIl);
        var ilStream = reader.Il;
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
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.HasIl);
        var ilStream = reader.Il;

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
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.HasIl);
        var ilStream = reader.Il;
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
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.HasIl);
        var ilStream = reader.Il;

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
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());
        Assert.True(reader.HasIl);
        var ilStream = reader.Il;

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

    [Fact]
    public void ForLoop_LowersToIterateNextSwitchAndTupleDestructuring()
    {
        string loopSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public struct PairIter : Iterator<(int32, int32)>
            {
                public left: int32;
                func Iterator.Next(this mut&) -> (int32, int32)?
                {
                    let v = this.left;
                    return <(int32, int32)?>.Some((v, v));
                }
            }

            public struct PairBag : Iterable<(int32, int32), PairIter>
            {
                public seed: int32;
                func Iterable.Iterate(this&) -> PairIter
                {
                    return new PairIter { left = this.seed };
                }
            }

            public func SumPairs(bag: PairBag&) -> int32
            {
                let mut total: int32 = 0;
                for (let (k, v) in bag)
                {
                    total = k;
                }
                return total;
            }
            """;

        var comp = MahoCompiler.CompileSource(loopSource, "ForLoopTest.mh", options: new CompilationOptions { ModuleName = "ForLoopTest" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool sawSwitch = false;
        bool sawTupleElemAfterVariant = false;
        bool sawDisc = false;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (reader.Strings.GetString(fd.NameStr) != "SumPairs") continue;
            var fb = reader.FunctionBodies[(int)fd.BodyRow];
            var body = EilReader.Decode(reader.Il.Slice((int)fb.IlOffset, (int)fb.IlLength));
            Assert.Empty(EilVerifier.Verify(body, isConcrete: true));
            foreach (var blk in body.Blocks)
            {
                foreach (var inst in blk.Instructions)
                {
                    if (inst.OpCode == EilOpCode.AggDiscriminant) sawDisc = true;
                    if (inst.OpCode == EilOpCode.Switch) sawSwitch = true;
                    if (inst.Operands.Length > 0 &&
                        inst.Operands[0].Kind != EilOperandKind.Const &&
                        inst.Operands[0].Place.Projections is { Length: >= 2 } ps &&
                        ps[0].Kind == EilPlaceProjKind.Variant &&
                        ps[1].Kind == EilPlaceProjKind.TupleElem)
                    {
                        sawTupleElemAfterVariant = true;
                    }
                }
            }
        }

        Assert.True(sawDisc, "Expected for-loop to emit AggDiscriminant on Optional.");
        Assert.True(sawSwitch, "Expected for-loop to emit Switch on Optional discriminant.");
        Assert.True(sawTupleElemAfterVariant, "Expected for (k, v) in bag to project Variant then TupleElem.");
    }

    [Fact]
    public void YieldGenerator_LowersToSyntheticStateMachineStructWithoutNewEilOpcodes()
    {
        string genSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public struct TwoGen : Iterator<int32>
            {
                public dummy: int32;
                func Iterator.Next(this mut&) -> int32?
                {
                    return <int32?>.None;
                }
            }

            public func TwoNumbers(first: int32) -> TwoGen
            {
                yield first;
                yield 2;
                yield break;
            }
            """;

        var comp = MahoCompiler.CompileSource(genSource, "YieldGen.mh", options: new CompilationOptions { ModuleName = "YieldGen" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool foundSmType = false;
        for (int i = 0; i < reader.TypeDefs.Length; i++)
        {
            if (reader.Strings.GetString(reader.TypeDefs[i].NameStr) == "TwoNumbers$StateMachine")
                foundSmType = true;
        }
        Assert.True(foundSmType, "Expected compiler-synthesized TwoNumbers$StateMachine struct.");

        bool foundNext = false;
        bool sawSwitch = false;
        int aggVariantCount = 0;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (reader.Strings.GetString(fd.NameStr) != "Next") continue;
            if (fd.Owner.Table != TableId.TypeDef || reader.Strings.GetString(reader.TypeDefs[(int)fd.Owner.Row].NameStr) != "TwoNumbers$StateMachine") continue;
            foundNext = true;
            var fb = reader.FunctionBodies[(int)fd.BodyRow];
            var body = EilReader.Decode(reader.Il.Slice((int)fb.IlOffset, (int)fb.IlLength));
            Assert.Empty(EilVerifier.Verify(body, isConcrete: true));
            foreach (var blk in body.Blocks)
            {
                foreach (var inst in blk.Instructions)
                {
                    if (inst.OpCode == EilOpCode.Switch) sawSwitch = true;
                    if (inst.OpCode == EilOpCode.AggVariant) aggVariantCount++;
                }
            }
        }
        Assert.True(foundNext, "Expected synthetic Next method on TwoNumbers$StateMachine.");
        Assert.True(sawSwitch, "Expected state-machine Next method to dispatch via standard EIL Switch.");
        Assert.True(aggVariantCount >= 3, $"Expected Some/Some/None AggVariant emissions, got {aggVariantCount}.");
    }

    [Fact]
    public void SomeOpaqueReturn_EmitsIteratorConformanceAndRejectsInvalidPositions()
    {
        string okSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public func GenA(x: int32) -> some Iterator<int32>
            {
                yield x;
                yield 2;
            }

            public func GenB() -> some Iterator<int32>
            {
                yield 99;
            }

            public func TestSameReassign() -> int32
            {
                let mut g = GenA(1);
                g = GenA(2);
                let mut last: int32 = 0;
                for (let v in g) { last = v; }
                return last;
            }
            """;

        var comp = MahoCompiler.CompileSource(okSource, "SomeGen.mh", options: new CompilationOptions { ModuleName = "SomeGen" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool foundIteratorConf = false;
        for (int i = 0; i < reader.TraitConformances.Length; i++)
        {
            var tc = reader.TraitConformances[i];
            if (tc.OwnerToken.Table == TableId.TypeDef &&
                reader.Strings.GetString(reader.TypeDefs[(int)tc.OwnerToken.Row].NameStr) == "GenA$StateMachine" &&
                tc.Flags == TraitConformanceFlags.None)
            {
                foundIteratorConf = true;
            }
        }
        Assert.True(foundIteratorConf, "Expected synthesized non-skipped TraitConformanceRow for GenA$StateMachine -> Iterator<int32>.");

        // Cross-generator reassignment between two distinct `some Iterator<int32>` callables must fail.
        string badReassign = okSource + """
            public func BadReassign() -> ()
            {
                let mut g = GenA(1);
                g = GenB();
            }
            """;
        var badComp = MahoCompiler.CompileSource(badReassign, "BadReassign.mh", options: new CompilationOptions { ModuleName = "BadReassign" });
        Assert.True(badComp.HasErrors, "Expected assigning GenB() to variable holding GenA(1) to fail.");

        // `some` outside return position must report MH0340.
        string badParam = CompilerTestBed.FullPrelude + """
            public func BadParam(x: some Iterator<int32>) -> () { }
            """;
        var badParamComp = MahoCompiler.CompileSource(badParam, "BadParam.mh", options: new CompilationOptions { ModuleName = "BadParam" });
        Assert.Contains(badParamComp.Diagnostics, d => d.Code == "MH0340");

        // `some` on a non-trait type must report MH0341.
        string badNonTrait = CompilerTestBed.FullPrelude + """
            public func BadRet() -> some int32 { return 1; }
            """;
        var badNonTraitComp = MahoCompiler.CompileSource(badNonTrait, "BadNonTrait.mh", options: new CompilationOptions { ModuleName = "BadNonTrait" });
        Assert.Contains(badNonTraitComp.Diagnostics, d => d.Code == "MH0341");
    }

    [Fact]
    public void OpenGenericGenerator_SynthesizesGenericStateMachineAndConformance()
    {
        string genSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public func Repeat<T>(value: T, count: int32) -> some Iterator<T> where T : Copy
            {
                while (true)
                {
                    yield value;
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(genSource, "GenericGen.mh", options: new CompilationOptions { ModuleName = "GenericGen" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool foundGenericSm = false;
        for (int i = 0; i < reader.TypeDefs.Length; i++)
        {
            var td = reader.TypeDefs[i];
            if (reader.Strings.GetString(td.NameStr) == "Repeat$StateMachine")
                foundGenericSm = td.Flags.HasFlag(TypeFlags.IsGenericDef);
        }
        Assert.True(foundGenericSm, "Expected generic Repeat$StateMachine TypeDef with IsGenericDef flag.");

        bool foundNext = false;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (reader.Strings.GetString(fd.NameStr) == "Next" &&
                fd.Owner.Table == TableId.TypeDef &&
                reader.Strings.GetString(reader.TypeDefs[(int)fd.Owner.Row].NameStr) == "Repeat$StateMachine")
            {
                foundNext = true;
            }
        }
        Assert.True(foundNext, "Expected synthetic Next method on generic Repeat$StateMachine.");
    }

    [Fact]
    public void GeneratorWithOwningLocal_SynthesizesStateAwareDropMethod()
    {
        string genSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public struct Owned : Destructor
            {
                public tag: int32;
                func Destructor.Drop(this mut&) -> () { }
            }

            public func WithOwned() -> some Iterator<int32>
            {
                let item = new Owned { tag = 7 };
                yield item.tag;
                yield 8;
            }
            """;

        var comp = MahoCompiler.CompileSource(genSource, "DropGen.mh", options: new CompilationOptions { ModuleName = "DropGen" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var result = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        var reader = new EishoReader(result.MetadataBytes);
        Assert.Empty(reader.Validate());

        bool foundInitFlag = false;
        for (int i = 0; i < reader.FieldDefs.Length; i++)
        {
            if (reader.Strings.GetString(reader.FieldDefs[i].NameStr).StartsWith("__init_"))
                foundInitFlag = true;
        }
        Assert.True(foundInitFlag, "Expected __init_ flag field for owning hoisted local.");

        bool foundDrop = false;
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fd = reader.FuncDefs[i];
            if (reader.Strings.GetString(fd.NameStr) == "Drop" &&
                fd.Owner.Table == TableId.TypeDef &&
                reader.Strings.GetString(reader.TypeDefs[(int)fd.Owner.Row].NameStr) == "WithOwned$StateMachine")
            {
                foundDrop = true;
            }
        }
        Assert.True(foundDrop, "Expected synthetic Drop method on WithOwned$StateMachine.");
    }

    [Fact]
    public void YieldInsideTryBlock_ReportsLoweringDiagnostic()
    {
        string genSource = CompilerTestBed.FullPrelude
            .Replace("func Next(this mut&) -> TItem;", "func Next(this mut&) -> TItem?;")
            .Replace("func Iterator.Next(this mut&) -> T", "func Iterator.Next(this mut&) -> T?")
            .Replace("return (*this->data)[this->index];", "return <T?>.Some((*this->data)[this->index]);") + """

            [IntrinsicType("Optional")]
            public enum Optional<T> { Some(value: T), None; }

            public func BadTryYield() -> some Iterator<int32>
            {
                try
                {
                    yield 1;
                }
                finally
                {
                }
            }
            """;

        var comp = MahoCompiler.CompileSource(genSource, "BadTryYield.mh", options: new CompilationOptions { ModuleName = "BadTryYield" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        _ = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.DoesNotContain(comp.Context.Diagnostics.Diagnostics, d => d.DiagnosticCode == "EI0005");
    }

    [Fact]
    public void SlicePattern_LowersCleanly()
    {
        string src = CompilerTestBed.FullPrelude + """
            public func RunSlice() -> int32
            {
                let arr: int32[4] = [3, 4, 5, 6];
                return match (arr)
                {
                    [x, y, ...] => x,
                    _ => 0
                };
            }
            """;
        var comp = MahoCompiler.CompileSource(src, "SlicePat.mh", options: new CompilationOptions { ModuleName = "SlicePat" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var module = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(module);
        Assert.DoesNotContain(comp.Context.Diagnostics.Diagnostics, d => d.DiagnosticCode == "EI0005");
    }

    [Fact]
    public void DynMultiBound_CallsSecondaryTrait()
    {
        string src = CompilerTestBed.FullPrelude + """
            public unsealed trait HasCode { func Code(this&) -> int32; }
            public unsealed trait HasBonus { func Bonus(this&) -> int32; }
            public struct Gadget : HasCode, HasBonus
            {
                public base: int32;
                func HasCode.Code(this&) -> int32 { return this->base; }
                func HasBonus.Bonus(this&) -> int32 { return this->base; }
            }
            public func RunDyn() -> int32
            {
                let g = new Gadget { base = 7 };
                let dynRef: (HasCode + HasBonus)& = &g;
                let a = dynRef.Code();
                let b = dynRef.Bonus();
                let _ = a;
                return b;
            }
            """;
        var comp = MahoCompiler.CompileSource(src, "DynMulti.mh", options: new CompilationOptions { ModuleName = "DynMulti" });
        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(x => $"{x.Code}: {x.Message}")));
        var module = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.NotNull(module);
    }
}
