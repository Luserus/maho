using System.Linq;
using Maho.Resolution;

namespace Maho.Tests;

public sealed class GenericInferenceAndOverloadTests
{
    private const string Prelude = $$"""
        {{ConstantFoldingTests.ConstantFoldingPrelude}}

        [IntrinsicType("UInt32")]
        public struct uint32 { [IntrinsicFunction("UInt32.<u32>")] public literal u32<v: int>; }

        [IntrinsicType("Float32")]
        public struct float32 { [IntrinsicFunction("Float32.<f32>")] public literal f32<v: float>; }

        [IntrinsicType("Float64")]
        public struct float64 { [IntrinsicFunction("Float64.<f64>")] public literal f64<v: float>; }

        namespace Std.Memory
        {
            [IntrinsicFunction("Memory.Transmute")]
            public const func Transmute<TSrc, TDst>(value: TSrc) -> TDst where TSrc : Sized where TDst : Sized;
        }
        """;

    [Fact]
    public void Hover_OnConstFieldRhs_TargetsIndividualComponentsInsteadOfWholeDeclaration()
    {
        string source = $$"""
            {{Prelude}}

            public const PosInfBits: uint64 = 0x7FF0000000000000u64;
            public const PosInf: float64 = Std.Memory.Transmute::<uint64, float64>(PosInfBits);
            """;

        var compilation = Compilation.FromSource(source, "const_hover.mh");
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var lines = source.Split('\n');
        int targetLineIdx = lines.Select((text, idx) => (text, idx)).First(p => p.text.Contains("public const PosInf:")).idx;
        int line = targetLineIdx + 1;
        string lineText = lines[targetLineIdx];

        int transmuteCol = lineText.IndexOf("Transmute", System.StringComparison.Ordinal) + 2;
        var transmuteHover = compilation.GetHover("const_hover.mh", line, transmuteCol);
        Assert.NotNull(transmuteHover);
        Assert.Contains("Transmute", transmuteHover!.DisplayString);
        Assert.DoesNotContain("PosInf:", transmuteHover.DisplayString);

        int bitsCol = lineText.IndexOf("PosInfBits", System.StringComparison.Ordinal) + 2;
        var bitsHover = compilation.GetHover("const_hover.mh", line, bitsCol);
        Assert.NotNull(bitsHover);
        Assert.Contains("PosInfBits", bitsHover!.DisplayString);
        Assert.DoesNotContain("PosInf:", bitsHover.DisplayString);

        int f64ArgCol = lineText.IndexOf("float64>(", System.StringComparison.Ordinal) + 2;
        var f64Hover = compilation.GetHover("const_hover.mh", line, f64ArgCol);
        Assert.NotNull(f64Hover);
        Assert.Contains("float64", f64Hover!.DisplayString);
        Assert.DoesNotContain("PosInf:", f64Hover.DisplayString);
    }

    [Fact]
    public void Transmute_InfersGenericArguments_FromConcreteArgAndExpectedConstType()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const PosInfBits: uint64 = 0x7FF0000000000000u64;
            public const PosInf: float64 = Std.Memory.Transmute(PosInfBits);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var posInf = compilation.Context!.ConstantSymbols.Single(c => c.Name.Text == "PosInf");
        Assert.Equal(ConstantValueKind.Float, posInf.Value.Kind);
        Assert.True(double.IsPositiveInfinity(posInf.Value.AsFloat));
    }

    [Fact]
    public void GenericInference_LiteralBeforeConcreteArg_InfersConcreteType()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func Same<T>(a: T, b: T) -> T { return b; }

            public func Test(x: int64) -> int64
            {
                return Same(1, x);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void GenericOverloads_PreferMoreSpecificPatterns_AndDisambiguateConstraints()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Wrapper<T> { public val: T; }

            public trait TraitA { }
            public trait TraitB { }
            public struct ImplA : TraitA { }
            public struct ImplB : TraitB { }

            namespace NsA
            {
                public func Constrained<T>(x: T) -> int32 where T : TraitA { return 1i32; }
            }

            namespace NsB
            {
                public func Constrained<T>(x: T) -> int32 where T : TraitB { return 2i32; }
            }

            using NsA;
            using NsB;

            public func Pick<T>(x: T) -> int32 { return 1i32; }
            public func Pick<T>(x: Wrapper<T>) -> int32 { return 2i32; }
            public func Pick(x: int32) -> int32 { return 3i32; }

            public func Borrow<T>(x: T) -> int32 { return 1i32; }
            public func Borrow<T>(x: T&) -> int32 { return 2i32; }

            public func Pair<T, U>(a: T, b: U) -> int32 { return 1i32; }
            public func Pair<T>(a: T, b: int32) -> int32 { return 2i32; }

            public func Test(w: Wrapper<int64>, n: int32, r: int64&, a: ImplA, b: ImplB) -> int32
            {
                let p1: int32 = Pick(n);
                let p2: int32 = Pick(w);
                let b1: int32 = Borrow(r);
                let pr: int32 = Pair(a, n);
                let ca: int32 = Constrained(a);
                let cb: int32 = Constrained(b);
                return p1 + p2 + b1 + pr + ca + cb;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var ctx = compilation.Context!;
        var testFn = ctx.FunctionSymbols.Single(f => f.Name.Text == "Test");
        var body = (Maho.Syntax.FunctionBlockBody)testFn.Syntax!.Body;

        Symbol? ResolveCallTarget(int localIdx)
        {
            var decl = (Maho.Syntax.LocalVariableDeclarationStatement)body.Locals[localIdx];
            var call = (Maho.Syntax.CallExpression)decl.Declaration.Declarator.Initializer!.Initializer;
            if (ctx.ResolvedTree.TryGetReference(call, out var h) || ctx.ResolvedTree.TryGetReference(call.Callee, out h))
                return ctx.GetSymbol(h);
            return null;
        }

        // Pick(n) -> non-generic Pick(int32)
        var pickN = Assert.IsType<FunctionSymbol>(ResolveCallTarget(0));
        Assert.Empty(pickN.GenericParameters);

        // Pick(w) -> more specific Pick<T>(Wrapper<T>)
        var pickW = Assert.IsType<FunctionSymbol>(ResolveCallTarget(1));
        Assert.Single(pickW.GenericParameters);
        Assert.IsType<GenericSemanticType>(ctx.GetParameterSymbol(pickW.Parameters[0])!.Type.SpecialType);

        // Borrow(r) -> more specific Borrow<T>(T&)
        var borrowR = Assert.IsType<FunctionSymbol>(ResolveCallTarget(2));
        Assert.IsType<ReferenceSemanticType>(ctx.GetParameterSymbol(borrowR.Parameters[0])!.Type.SpecialType);

        // Pair(a, n) -> more specific Pair<T>(T, int32)
        var pairAN = Assert.IsType<FunctionSymbol>(ResolveCallTarget(3));
        Assert.Single(pairAN.GenericParameters);

        // Constrained(a) -> TraitA overload, Constrained(b) -> TraitB overload
        var cA = Assert.IsType<FunctionSymbol>(ResolveCallTarget(4));
        var cB = Assert.IsType<FunctionSymbol>(ResolveCallTarget(5));
        Assert.NotEqual(ResolutionContext.FindHandleInScope(cA), ResolutionContext.FindHandleInScope(cB));
    }

    [Fact]
    public void GenericOverloads_IncomparablePatterns_ReportAmbiguity()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func Cross<T>(a: T, b: int32) -> int32 { return 1i32; }
            public func Cross<T>(a: int32, b: T) -> int32 { return 2i32; }

            public func Test(x: int32, y: int32) -> int32
            {
                return Cross(x, y);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2043" && d.Message.Contains("Cross"));
    }
}

