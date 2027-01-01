using EishoCodec;
using EishoCodec.IL;
using Maho.Lowering;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests.Semantics;

public sealed class UnifiedOperatorResolutionTests
{
    private static bool TryFindFuncBody(EishoReader reader, string funcName, out EilBody body)
    {
        for (int i = 0; i < reader.FuncDefs.Length; i++)
        {
            var fn = reader.FuncDefs[i];
            if (reader.Strings.GetString(fn.NameStr) == funcName && fn.BodyRow != EishoFormat.NoneIndex)
            {
                var fb = reader.FunctionBodies[(int)fn.BodyRow];
                body = EilReader.Decode(reader.Il.Slice((int)fb.IlOffset, (int)fb.IlLength));
                return true;
            }
        }
        body = default!;
        return false;
    }

    private static List<EilInstruction> ReadAllInsts(EilBody body)
    {
        var list = new List<EilInstruction>();
        foreach (var block in body.Blocks)
            list.AddRange(block.Instructions);
        return list;
    }

    [Fact]
    public void CustomAddressOfAndDeref_ResolveAndExecuteCustomMethodsInEil()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public struct CustomRef
            {
                public tag: Int32;
            }

            public struct Wrapped : AddressOf<CustomRef>, Deref<Int32>
            {
                public value: Int32;

                func AddressOf.AddressOf(this&) -> CustomRef
                {
                    return new CustomRef { tag = 42 };
                }

                func Deref.Deref(this&) -> Int32
                {
                    return (*this).value;
                }
            }

            public func UseCustom(w: Wrapped) -> Int32
            {
                let cr: CustomRef = &w;
                let dv: Int32 = *w;
                return cr.tag + dv;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.True(TryFindFuncBody(reader, "UseCustom", out var body));
        var insts = ReadAllInsts(body);

        var calledNames = insts
            .Where(i => i.OpCode == EilOpCode.Call)
            .Select(i =>
            {
                var tok = i.Token;
                return tok.Table == TableId.FuncDef && tok.Row < reader.FuncDefs.Length
                    ? reader.Strings.GetString(reader.FuncDefs[(int)tok.Row].NameStr)
                    : string.Empty;
            })
            .ToList();

        Assert.Contains(calledNames, n => n.Contains("AddressOf", StringComparison.Ordinal));
        Assert.Contains(calledNames, n => n.Contains("Deref", StringComparison.Ordinal));
    }

    [Fact]
    public void BoolLogicalAndOr_ShortCircuit_WhileBitwiseAndUserLogicalAreEager()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public struct Flag : LogicalAnd<Flag, Flag>, LogicalOr<Flag, Flag>, LogicalNot<Flag>
            {
                public on: Bool;

                func LogicalAnd.LogicalAnd(this, rhs: Flag) -> Flag
                {
                    return new Flag { on = this.on && rhs.on };
                }

                func LogicalOr.LogicalOr(this, rhs: Flag) -> Flag
                {
                    return new Flag { on = this.on || rhs.on };
                }

                func LogicalNot.LogicalNot(this) -> Flag
                {
                    return new Flag { on = !this.on };
                }
            }

            public func BoolShortCircuit(a: Bool, b: Bool) -> Bool
            {
                return a && b;
            }

            public func BoolBitwiseEager(a: Bool, b: Bool) -> Bool
            {
                return a & b;
            }

            public func UserLogicalEager(a: Flag, b: Flag) -> Flag
            {
                return a && b;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var reader = new EishoReader(lowered.MetadataBytes);

        Assert.True(TryFindFuncBody(reader, "BoolShortCircuit", out var boolAndBody));
        Assert.Contains(ReadAllInsts(boolAndBody), static i => i.OpCode == EilOpCode.BrIf);

        Assert.True(TryFindFuncBody(reader, "BoolBitwiseEager", out var boolBitBody));
        Assert.DoesNotContain(ReadAllInsts(boolBitBody), static i => i.OpCode == EilOpCode.BrIf);
        Assert.Contains(ReadAllInsts(boolBitBody), static i => i.OpCode == EilOpCode.Call);

        Assert.True(TryFindFuncBody(reader, "UserLogicalEager", out var userAndBody));
        Assert.DoesNotContain(ReadAllInsts(userAndBody), static i => i.OpCode == EilOpCode.BrIf);
        Assert.Contains(ReadAllInsts(userAndBody), static i => i.OpCode == EilOpCode.Call);
    }

    [Fact]
    public void EilIntrinsicOps_MapsRenamedContractsAndRejectsLegacyAliases()
    {
        Assert.Equal(EilIntrinsicOps.LogicalAnd, EilIntrinsicOps.ResolveId("Bool.LogicalAnd(Bool)"));
        Assert.Equal(EilIntrinsicOps.LogicalOr, EilIntrinsicOps.ResolveId("Bool.LogicalOr(Bool)"));
        Assert.Equal(EilIntrinsicOps.LogicalNot, EilIntrinsicOps.ResolveId("Bool.LogicalNot()"));
        Assert.Equal(EilIntrinsicOps.BitAnd, EilIntrinsicOps.ResolveId("Bool.BitwiseAnd(Bool)"));
        Assert.Equal(EilIntrinsicOps.BitOr, EilIntrinsicOps.ResolveId("Bool.BitwiseOr(Bool)"));
        Assert.Equal(EilIntrinsicOps.BitXor, EilIntrinsicOps.ResolveId("Bool.BitwiseXor(Bool)"));
        Assert.Equal(EilIntrinsicOps.BitNot, EilIntrinsicOps.ResolveId("Bool.BitwiseNot()"));
        Assert.Equal(EilIntrinsicOps.AddressOf, EilIntrinsicOps.ResolveId("Struct.AddressOf()"));
        Assert.Equal(EilIntrinsicOps.AddressOfMut, EilIntrinsicOps.ResolveId("Struct.AddressOfMut()"));
        Assert.Equal(EilIntrinsicOps.Deref, EilIntrinsicOps.ResolveId("ManagedReference.Deref()"));
        Assert.Equal(EilIntrinsicOps.Arrow, EilIntrinsicOps.ResolveId("MutableManagedReference.Arrow()"));
        Assert.Equal(EilIntrinsicOps.DefaultInit, EilIntrinsicOps.ResolveId("Struct.DefaultInit()"));
        Assert.Equal(EilIntrinsicOps.MemoryZeroed, EilIntrinsicOps.ResolveId("Memory.Zeroed"));
        Assert.Equal(EilIntrinsicOps.IEq, EilIntrinsicOps.ResolveId("Char.Equality(Char)"));
        Assert.Equal(EilIntrinsicOps.None, EilIntrinsicOps.ResolveId("Bool.And"));
        Assert.Equal(EilIntrinsicOps.None, EilIntrinsicOps.ResolveId("Bool.Or"));
        Assert.Equal(EilIntrinsicOps.None, EilIntrinsicOps.ResolveId("Bool.Not"));
    }

    [Fact]
    public void SpecificityRanking_StrictSubsetBlanketWins_AndIncomparableBlanketsReportAmbiguity()
    {
        var subsumed = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public trait Tag { func Label(this&) -> Int32; }

            public extension<T> T : Tag where T : ?Sized, ?Managed, Struct
            {
                func Tag.Label(this&) -> Int32 { return 1; }
            }

            public extension<T> T : Tag where T : ?Sized, !Managed
            {
                func Tag.Label(this&) -> Int32 { return 2; }
            }

            public struct Plain { public x: Int32; }

            public func Run(p: Plain) -> Int32
            {
                return (p as Tag).Label();
            }
            """);

        Assert.False(subsumed.HasErrors, string.Join("\n", subsumed.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var ambiguous = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public trait A;
            public trait B;
            public trait Marker { func Ping(this&) -> Int32; }

            public extension<T> T : Marker where T : ?Sized, ?Managed, Struct, A
            {
                func Marker.Ping(this&) -> Int32 { return 1; }
            }

            public extension<T> T : Marker where T : ?Sized, ?Managed, Struct, B
            {
                func Marker.Ping(this&) -> Int32 { return 2; }
            }

            public struct Both : A, B { public x: Int32; }

            public func Run(b: Both) -> Int32
            {
                return (b as Marker).Ping();
            }
            """);

        Assert.Contains(ambiguous.Diagnostics, static d => d.Code == "MH0567");
    }

    [Fact]
    public void ModuleQualifiedAddressOf_WorksOnGenericTypeParameter()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            extern alias StdCore;
            using Std;

            public func GenericAddr<T>(x: T) -> T& where T : !Managed
            {
                return (x as StdCore::Std.AddressOf<T&>).AddressOf();
            }
            """,
            options: new CompilationOptions { ReferencedAliases = ["global,StdCore"] });

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MissingOperators_ReportExplicitErrors_NeverFallBack()
    {
        var noBoolNot = Compilation.FromSource("""
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);
            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;
            [IntrinsicType("Struct")] public struct Struct;
            [IntrinsicType("Bool")] public struct Bool;
            [IntrinsicType("Str")] public struct Str;

            public func Bad(b: Bool) -> Bool
            {
                return !b;
            }
            """);
        Assert.Contains(noBoolNot.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Code == "MH2002");

        var noNew = Compilation.FromSource("""
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);
            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;
            [IntrinsicType("Struct")] public struct Struct;
            [IntrinsicType("Int32")] public struct Int32;
            [IntrinsicType("Str")] public struct Str;

            public struct Foo { public x: Int32; }

            public func Bad() -> Foo
            {
                return new Foo();
            }
            """);
        Assert.Contains(noNew.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Code == "MH0021");

        var enumEq = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public enum Color { Red, Blue; }

            public func Bad(a: Color, b: Color) -> Bool
            {
                return a == b;
            }
            """);
        Assert.Contains(enumEq.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Code == "MH2001");

        var backedEnumEq = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public enum Kind with UInt8 { Struct = 0, Enum = 5; }

            public func Bad(a: Kind, b: Kind) -> Bool
            {
                return a == b;
            }
            """);
        Assert.Contains(backedEnumEq.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Code == "MH2001");

        var crossProjEnumEq = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public struct Holder
            {
                public func Kind(this&) -> Kind => Kind.Struct;
            }
            public enum Kind with UInt8 { Struct = 0, Enum = 5; }
            """);
        var crossCaller = Compilation.FromSource("""
            using Std;
            public func Bad(h: Holder) -> Bool
            {
                return h.Kind() == Kind.Struct;
            }
            """,
            "caller.mh",
            referencedCompilations: [CompilerTestBed.CachedStdCoreComp, crossProjEnumEq]);
        Assert.Contains(crossCaller.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Code == "MH2001");
    }

    [Fact]
    public void StructDefaultInit_And_MemoryZeroed_LowerToEilWithoutFallback()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public struct Inner : Constructor<>
            {
                public v: Int32;
                func Constructor.Init(this out&) -> ()
                {
                    (*this).v = 77;
                }
            }

            public struct Outer
            {
                public a: Int32 = 12;
                public inner: Inner;
            }

            public func MakeDefault() -> Outer
            {
                return new Outer();
            }

            public unsafe func MakeZeroed() -> Outer
            {
                return Zeroed::<Outer>();
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var reader = new EishoReader(lowered.MetadataBytes);
        Assert.True(TryFindFuncBody(reader, "MakeDefault", out var defBody));
        var defInsts = ReadAllInsts(defBody);
        Assert.Contains(defInsts, static i => i.OpCode == EilOpCode.Call);

        Assert.True(TryFindFuncBody(reader, "MakeZeroed", out var zeroBody));
        var zeroInsts = ReadAllInsts(zeroBody);
        Assert.Contains(zeroInsts, static i => i.OpCode == EilOpCode.AssignInit && i.Operands[0].Kind == EilOperandKind.Const && i.Operands[0].Const.Kind == EilConstKind.Init);
    }

    [Fact]
    public void ManagedReference_DerefAndArrow_ResolveViaManagedTraits()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public class Node
            {
                public value: Int32;
            }

            public func Read(r: ref Node) -> Int32
            {
                let viaArrow: Int32 = r->value;
                let viaDeref: Int32 = (*r).value;
                return viaArrow + viaDeref;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void GenericTypeParam_NewExpression_DoesNotCallBlanketNewAsConstructor()
    {
        var comp = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public struct DefaultAlloc
            {
                public tag: Int32;
            }

            public struct Holder<A> where A : Struct
            {
                public alloc: A;

                public func Make() -> Holder<A>
                {
                    let a: A = new A();
                    return new Holder<A> { alloc = a };
                }
            }

            public func Entry() -> Int32
            {
                let h: Holder<DefaultAlloc> = Holder<DefaultAlloc>.Make();
                return h.alloc.tag;
            }
            """);
        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var lowered = Lowerer.Lower(comp, EishoEmitOptions.AotJit, emitIlText: true);
        Assert.DoesNotContain(lowered.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain("::New (", lowered.IlText!);
    }
}
