using System.Linq;
using System.Numerics;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class ConstEvaluatorTests
{
    private const string Prelude = ConstTests.Prelude;

    [Fact]
    public void ConstFunc_And_ConstExpression_EvaluateRecursionLoopsAndStructMutationAtCompileTime()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Vec2
            {
                public int32 X;
                public int32 Y;

                public const func New(int32 x, int32 y) -> Vec2
                {
                    return Vec2 { X = x, Y = y };
                }
            }

            public const func SumTo(int32 n) -> int32
            {
                mut int32 acc = 0i32;
                mut int32 i = 1i32;
                while (i <= n)
                {
                    acc = acc + i;
                    i = i + 1i32;
                }
                return acc;
            }

            public const func Fact(int32 n) -> int32
            {
                if (n <= 1i32) { return 1i32; }
                return n * Fact(n - 1i32);
            }

            public const SUM_5 = const { SumTo(5i32) };
            public const FACT_5 = Fact(5i32);
            public const Vec2 SHIFTED = const {
                mut Vec2 p = Vec2.New(3i32, 4i32);
                p.X = p.X + 10i32;
                p
            };

            public func Main() -> int32
            {
                return const { SHIFTED.X + SHIFTED.Y + SUM_5 + FACT_5 };
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ctx = compilation.Context!;

        var sum5 = Assert.Single(ctx.ConstantSymbols, c => c.Name.Text == "SUM_5");
        Assert.Equal(ConstantValueKind.Int, sum5.Value.Kind);
        Assert.Equal(new BigInteger(15), sum5.Value.AsInt);

        var fact5 = Assert.Single(ctx.ConstantSymbols, c => c.Name.Text == "FACT_5");
        Assert.Equal(ConstantValueKind.Int, fact5.Value.Kind);
        Assert.Equal(new BigInteger(120), fact5.Value.AsInt);

        var shifted = Assert.Single(ctx.ConstantSymbols, c => c.Name.Text == "SHIFTED");
        Assert.Equal(ConstantValueKind.Aggregate, shifted.Value.Kind);
        Assert.Equal(new BigInteger(13), shifted.Value.AsAggregate.Fields!["X"].AsInt);
        Assert.Equal(new BigInteger(4), shifted.Value.AsAggregate.Fields!["Y"].AsInt);
    }

    [Fact]
    public void FixedWidthOverflow_InConstContext_ReportsError_WhileConstIntRemainsArbitraryPrecision()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const func Overflow32(int32 a, int32 b) -> int32
            {
                return a + b;
            }

            public const func ArbitraryBig(int32 steps) -> const int
            {
                return 1000000000000000000000000000000 + 2000000000000000000000000000000;
            }

            public const BIG = ArbitraryBig(1i32);

            public func BadConst() -> int32
            {
                return const { Overflow32(2000000000i32, 2000000000i32) };
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("overflow"));

        var ctx = compilation.Context!;
        var big = Assert.Single(ctx.ConstantSymbols, c => c.Name.Text == "BIG");
        Assert.Equal(BigInteger.Parse("3000000000000000000000000000000"), big.Value.AsInt);
    }

    [Fact]
    public void Phase1Staging_AcyclicProcMacroDag_And_CrossLibraryProcMacro_WorkEndToEnd()
    {
        var libCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            intrinsic const attribute IntrinsicConstType(Str& name);
            intrinsic const attribute IntrinsicConstFunc(Str& sig);
            intrinsic attribute IntrinsicMacro(Str& name);

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro $libWrap(TokenStream input) -> TokenStream
            {
                return $Quote { ($input * 2) };
            }
            """, "ProcMacroLib.mh", options: new CompilationOptions { ModuleName = "ProcMacroLib" });

        Assert.False(libCompilation.HasErrors, string.Join("\n", libCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var appCompilation = Compilation.FromSource("""
            public procmacro $inner(TokenStream input) -> TokenStream
            {
                return $Quote { ($input + 1) };
            }

            public procmacro $outer(TokenStream input) -> TokenStream
            {
                TokenStream step = inner(input);
                return $Quote { ($step + 5) };
            }

            public func Run() -> int32
            {
                int32 a = $ProcMacroLib::libWrap(10);
                int32 b = $outer(4);
                return a + b;
            }
            """, "App.mh", referencedCompilations: [libCompilation]);

        Assert.False(appCompilation.HasErrors, string.Join("\n", appCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var runFn = Assert.Single(appCompilation.SyntaxTrees[0].Root.Members.OfType<TopLevelFunctionDeclaration>(), f => f.Function.Signature.Identifier.ToString() == "Run").Function;
        var runBody = Assert.IsType<FunctionBlockBody>(runFn.Body);
        var varA = Assert.IsType<LocalVariableDeclarationStatement>(runBody.Locals[0]);
        var varB = Assert.IsType<LocalVariableDeclarationStatement>(runBody.Locals[1]);
        var originA = Assert.IsType<ScopeQualifiedName>(varA.Declaration.Declarator.Initializer!.Initializer.ExpansionOrigin?.MacroName);
        Assert.Equal("libWrap", originA.MemberName.ToString());
        Assert.Equal("outer", varB.Declaration.Declarator.Initializer!.Initializer.ExpansionOrigin?.MacroName.ToString());
    }

    [Fact]
    public void Phase1Staging_CyclicProcMacroDependencies_ReportsCycleErrorMH0604()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            intrinsic const attribute IntrinsicConstType(Str& name);
            intrinsic attribute IntrinsicMacro(Str& name);
            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro $cycleA(TokenStream input) -> TokenStream
            {
                return $cycleB($input);
            }

            public procmacro $cycleB(TokenStream input) -> TokenStream
            {
                return $cycleA($input);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0604");
    }

    [Fact]
    public void CompileTimeErasure_And_DiagnosticBuilderHostIntrinsics_WorkCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            intrinsic const attribute IntrinsicConstType(Str& name);
            intrinsic const attribute IntrinsicConstFunc(Str& sig);
            intrinsic attribute IntrinsicMacro(Str& name);

            [IntrinsicConstType("DiagnosticBuilder")]
            public constonly struct DiagnosticBuilder
            {
                [IntrinsicConstFunc("DiagnosticBuilder.Emit()")]
                public constonly func Emit(this&) -> ();
            }

            [IntrinsicConstType("MacroSpan")]
            public constonly struct MacroSpan
            {
                [IntrinsicConstFunc("MacroSpan.CallSite()")]
                public constonly func CallSite() -> MacroSpan;

                [IntrinsicConstFunc("MacroSpan.Error(Str&)")]
                public constonly func Error(this&, Str& msg) -> DiagnosticBuilder;
            }

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream
            {
                [IntrinsicConstFunc("TokenStream.Empty()")]
                public constonly func Empty() -> TokenStream;
            }

            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public constonly struct CompileTimeOnlyCfg;
            public const attribute CompileMeta(Str& tag);

            public struct RuntimeItem
            {
                public const CompileTimeOnlyCfg CFG = CompileTimeOnlyCfg { };
                public int32 Value;
            }

            public const func PureConstHelper(CompileTimeOnlyCfg cfg) -> () { }
            public const func DualRuntimeAndConst(int32 x) -> int32 { return x + 1i32; }

            public procmacro $checkAndEmit(TokenStream input) -> TokenStream
            {
                MacroSpan.CallSite().Error("custom proc error").Emit();
                return $input;
            }

            public func Main() -> int32
            {
                return $checkAndEmit(7i32);
            }
            """);

        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0606" && d.Message.Contains("custom proc error"));

        var ctx = compilation.Context!;
        Assert.True(ctx.IsCompileTimeOnlySymbol(ctx.TypeSymbols.First(t => t.Name.Text == "CompileTimeOnlyCfg")));
        Assert.True(ctx.IsCompileTimeOnlySymbol(ctx.AttributeSymbols.First(a => a.Name.Text == "CompileMeta")));
        Assert.True(ctx.IsCompileTimeOnlySymbol(ctx.FunctionSymbols.First(f => f.Name.Text == "PureConstHelper")));
        Assert.False(ctx.IsCompileTimeOnlySymbol(ctx.FunctionSymbols.First(f => f.Name.Text == "DualRuntimeAndConst")));
        Assert.False(ctx.IsCompileTimeOnlySymbol(ctx.TypeSymbols.First(t => t.Name.Text == "RuntimeItem")));
        Assert.DoesNotContain(ctx.GetRuntimeTypes(), t => t.Name.Text == "CompileTimeOnlyCfg");
        Assert.DoesNotContain(ctx.GetRuntimeFunctions(), f => f.Name.Text == "PureConstHelper");
        Assert.Contains(ctx.GetRuntimeFunctions(), f => f.Name.Text == "DualRuntimeAndConst");
    }

    [Fact]
    public void StdCore_MacroIntrinsics_WorkInDownstreamProject_And_InvalidContractsReportMH0541()
    {
        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        var stdComp = MahoCompiler.AnalyzeFiles([stdCorePath], System.IO.Path.GetDirectoryName(stdCorePath));
        Assert.False(stdComp.HasErrors, string.Join("\n", stdComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        string stdCore = System.IO.File.ReadAllText(stdCorePath);
        var combinedApp = Compilation.FromSource($$"""
            {{stdCore}}

            namespace ConsumerApp
            {
                using Std;

                public constonly func CountTrees(TokenStream s) -> Int32
                {
                    return s.Len();
                }

                public procmacro $wrapAdd(TokenStream input) -> TokenStream
                {
                    if (CountTrees(input) == 0)
                    {
                        MacroSpan.CallSite().Error("empty input").Emit();
                        return TokenStream.Empty();
                    }
                    return $Quote { ($input + 1) };
                }

                public func AppMain() -> Int32
                {
                    return $wrapAdd(41);
                }
            }
            """);

        Assert.False(combinedApp.HasErrors, string.Join("\n", combinedApp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var crossProjApp = Compilation.FromSource("""
            using Std;

            public procmacro $identityTokens(TokenStream input) -> TokenStream
            {
                if (false)
                {
                    return TokenStream.Empty();
                }
                return $Quote { $input };
            }

            public func CrossMain() -> ()
            {
                $identityTokens(());
            }
            """, "DownstreamMacroApp.mh", referencedCompilations: [stdComp]);

        Assert.False(crossProjApp.HasErrors, string.Join("\n", crossProjApp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badContracts = Compilation.FromSource($$"""
            {{Prelude}}

            intrinsic const attribute IntrinsicConstType(Str& name);
            intrinsic const attribute IntrinsicConstFunc(Str& sig);

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream
            {
                [IntrinsicConstFunc("TokenStream.DoesNotExist()")]
                public constonly func UnknownHook() -> ();

                [IntrinsicConstFunc("TokenStream.Empty()")]
                public const func NotConstOnly() -> TokenStream;

                [IntrinsicConstFunc("TokenStream.Len()")]
                public constonly func MissingReceiver() -> int32;

                [IntrinsicConstFunc("TokenStream.Push(TokenTree)")]
                public constonly func WrongArity(this mut&) -> ();
            }
            """);

        Assert.True(badContracts.HasErrors);
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("TokenStream.DoesNotExist()"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("NotConstOnly") && d.Message.Contains("constonly"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("MissingReceiver"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("WrongArity"));
    }

    [Fact]
    public void UserStructOverloadedOperators_DispatchConstImplsInCtfe_WhileRuntimeIntrinsicsAndNonConstOpsAreRejected()
    {
        var okComp = Compilation.FromSource($$"""
            {{Prelude}}

            public interface Neg<T> { [OperatorFunction("UnaryNegation")] func Neg(this) -> T; }

            public struct Counter : Add<Counter>, Neg<Counter>
            {
                public int32 Value;

                const func Add.Add(this, Counter rhs) -> Counter
                {
                    return Counter { Value = this.Value + rhs.Value };
                }

                const func Neg.Neg(this) -> Counter
                {
                    return Counter { Value = 0i32 - this.Value };
                }
            }

            public const Counter C_RES = const {
                mut Counter a = Counter { Value = 10i32 };
                Counter b = Counter { Value = 5i32 };
                a += b;
                -a
            };
            """);

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(d => $"{d.Code}: {d.Message} @{d.Span} [{string.Join(", ", d.Labels?.Select(l => l.Message) ?? [])}]")));
        var cRes = Assert.Single(okComp.Context!.ConstantSymbols, c => c.Name.Text == "C_RES");
        Assert.Equal(ConstantValueKind.Aggregate, cRes.Value.Kind);
        Assert.Equal(new BigInteger(-15), cRes.Value.AsAggregate.Fields!["Value"].AsInt);

        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        string stdCore = System.IO.File.ReadAllText(stdCorePath);
        var badComp = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public struct NonConstVec : Addition<NonConstVec, NonConstVec>
            {
                public Int32 X;

                func Addition.Add(this, NonConstVec rhs) -> NonConstVec
                {
                    return NonConstVec { X = this.X + rhs.X };
                }
            }

            public func BadConstCall(Metadata<Int32> m) -> ()
            {
                NUInt s = const { m.Size() };
                NonConstVec v = const { NonConstVec { X = 1 } + NonConstVec { X = 2 } };
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Size"));
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Add"));
    }
}
