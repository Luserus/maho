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
                public X: int32;
                public Y: int32;

                public const func New(x: int32, y: int32) -> Vec2
                {
                    return Vec2 { X = x, Y = y };
                }
            }

            public const func SumTo(n: int32) -> int32
            {
                let mut acc: int32 = 0i32;
                let mut i: int32 = 1i32;
                while (i <= n)
                {
                    acc = acc + i;
                    i = i + 1i32;
                }
                return acc;
            }

            public const func Fact(n: int32) -> int32
            {
                if (n <= 1i32) { return 1i32; }
                return n * Fact(n - 1i32);
            }

            public const SUM_5 = const { SumTo(5i32) };
            public const FACT_5 = Fact(5i32);
            public const SHIFTED: Vec2 = const {
                let mut p: Vec2 = Vec2.New(3i32, 4i32);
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

            public const func Overflow32(a: int32, b: int32) -> int32
            {
                return a + b;
            }

            public const func ArbitraryBig(steps: int32) -> const int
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

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic const attribute IntrinsicConstFunc(sig: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro $libWrap(input: TokenStream) -> TokenStream
            {
                return $Quote { ($input * 2) };
            }
            """, "ProcMacroLib.mh", options: new CompilationOptions { ModuleName = "ProcMacroLib" });

        Assert.False(libCompilation.HasErrors, string.Join("\n", libCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var appCompilation = Compilation.FromSource("""
            extern alias ProcMacroLib;

            public procmacro $inner(input: TokenStream) -> TokenStream
            {
                return $Quote { ($input + 1) };
            }

            public procmacro $outer(input: TokenStream) -> TokenStream
            {
                let step: TokenStream = inner(input);
                return $Quote { ($step + 5) };
            }

            public func Run() -> int32
            {
                let a: int32 = $ProcMacroLib::libWrap(10);
                let b: int32 = $outer(4);
                return a + b;
            }
            """, "App.mh", options: new CompilationOptions { ReferencedAliases = ["global,ProcMacroLib"] }, referencedCompilations: [libCompilation]);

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

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro $cycleA(input: TokenStream) -> TokenStream
            {
                return $cycleB($input);
            }

            public procmacro $cycleB(input: TokenStream) -> TokenStream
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

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic const attribute IntrinsicConstFunc(sig: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);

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
                public constonly func Error(this&, msg: Str&) -> DiagnosticBuilder;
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
            public const attribute CompileMeta(tag: Str&);

            public struct RuntimeItem
            {
                public const CFG: CompileTimeOnlyCfg = CompileTimeOnlyCfg { };
                public Value: int32;
            }

            public const func PureConstHelper(cfg: CompileTimeOnlyCfg) -> () { }
            public const func DualRuntimeAndConst(x: int32) -> int32 { return x + 1i32; }

            public procmacro $checkAndEmit(input: TokenStream) -> TokenStream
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

                public constonly func CountTrees(s: TokenStream) -> Int32
                {
                    return s.Len;
                }

                public procmacro $wrapAdd(input: TokenStream) -> TokenStream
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

            public procmacro $identityTokens(input: TokenStream) -> TokenStream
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

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic const attribute IntrinsicConstFunc(sig: Str&);
            intrinsic const attribute IntrinsicConstProperty(sig: Str&);

            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream
            {
                [IntrinsicConstFunc("TokenStream.DoesNotExist()")]
                public constonly func UnknownHook() -> ();

                [IntrinsicConstFunc("TokenStream.Empty()")]
                public const func NotConstOnly() -> TokenStream;

                [IntrinsicConstFunc("TokenStream.ToString()")]
                public constonly func MissingReceiver() -> Str&;

                [IntrinsicConstFunc("TokenStream.Push(TokenTree)")]
                public constonly func WrongArity(this mut&) -> ();

                [IntrinsicConstProperty("TokenStream.DoesNotExist")]
                public constonly UnknownProp: Int32 { get; }

                [IntrinsicConstProperty("TokenStream.Len")]
                public const NotConstOnlyProp: Int32 { get; }

                [IntrinsicConstProperty("TokenStream.Len")]
                public static constonly StaticProp: Int32 { get; }
            }
            """);

        Assert.True(badContracts.HasErrors);
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("TokenStream.DoesNotExist()"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("NotConstOnly") && d.Message.Contains("constonly"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("MissingReceiver"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("WrongArity"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("TokenStream.DoesNotExist"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("NotConstOnlyProp") && d.Message.Contains("constonly"));
        Assert.Contains(badContracts.Diagnostics, d => d.Code == "MH0541" && d.Message.Contains("StaticProp"));
    }

    [Fact]
    public void UserStructOverloadedOperators_DispatchConstImplsInCtfe_WhileRuntimeIntrinsicsAndNonConstOpsAreRejected()
    {
        var okComp = Compilation.FromSource($$"""
            {{Prelude}}

            public interface Neg<T> { [OperatorFunction("UnaryNegation")] func Neg(this) -> T; }

            public struct Counter : Add<Counter>, Neg<Counter>
            {
                public Value: int32;

                const func Add.Add(this, rhs: Counter) -> Counter
                {
                    return Counter { Value = this.Value + rhs.Value };
                }

                const func Neg.Neg(this) -> Counter
                {
                    return Counter { Value = 0i32 - this.Value };
                }
            }

            public const C_RES: Counter = const {
                let mut a: Counter = Counter { Value = 10i32 };
                let b: Counter = Counter { Value = 5i32 };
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
                public X: Int32;

                func Addition.Add(this, rhs: NonConstVec) -> NonConstVec
                {
                    return NonConstVec { X = this.X + rhs.X };
                }
            }

            public func BadConstCall(m: Metadata<Int32>) -> ()
            {
                let s: NUInt = const { m.Size() };
                let v: NonConstVec = const { NonConstVec { X = 1 } + NonConstVec { X = 2 } };
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Size"));
        Assert.Contains(badComp.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Add"));
    }

    [Fact]
    public void RichConstCompilerHooks_DiagnosticBuilderChaining_Tokens_Target_And_LibAlloc_WorkCleanly()
    {
        string stdCorePath = TestWorkspaceHelper.GetFile("Std.Core.mh");
        string stdCore = System.IO.File.ReadAllText(stdCorePath);

        var okComp = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public const IS_WIN_OR_UNIX: Bool = const {
                Target.Os() == "linux" || Target.Os() == "windows" || Target.Os() == "macos"
            };
            public const PTR_BITS: NUInt = const { Target.PointerWidth() };

            public procmacro $makeSum(input: TokenStream) -> TokenStream
            {
                let cs: MacroSpan = MacroSpan.CallSite();
                let paren: MacroDelimiter = MacroDelimiter.Parenthesis();
                if (!paren.IsParenthesis || paren == MacroDelimiter.Brace())
                {
                    cs.Error("bad delimiter").Emit();
                    return TokenStream.Empty();
                }

                let mut inner: TokenStream = new TokenStream();
                inner.Push(input[0]);
                let combined: TokenStream = inner + $Quote { + 41 };
                let grouped: TokenTree = TokenTree.Group(paren, combined, cs);
                if (!grouped.IsGroup || !grouped.Delimiter.IsParenthesis || grouped.Stream.IsEmpty)
                {
                    cs.Error("bad group").Emit();
                    return TokenStream.Empty();
                }

                let id: MacroIdent = new MacroIdent("v" + 42.ToConstStr(), cs);
                if (id != new MacroIdent("v42", cs))
                {
                    cs.Error("bad ident").Emit();
                    return TokenStream.Empty();
                }

                if ("hi".ToConstStr() != "hi" || 3.5.ToConstStr() != "3.5" || 'z'.ToConstStr() != "z")
                {
                    cs.Error("bad literal ToConstStr").Emit();
                    return TokenStream.Empty();
                }

                let mut result: TokenStream = new TokenStream();
                result.Push(grouped);
                return result;
            }

            public func Main() -> Int32
            {
                unsafe
                {
                    let p: Int32 mut* = AllocUninit::<Int32>();
                    let s: Int32[] mut& = AllocSlice::<Int32>(4);
                    *p = 1;
                    s[0] = *p;
                }
                return $makeSum(1);
            }
            """, "HooksTest.mh");

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ptrConst = Assert.Single(okComp.Context!.ConstantSymbols, c => c.Name.Text == "PTR_BITS");
        Assert.Equal(ConstantValueKind.Int, ptrConst.Value.Kind);
        Assert.Equal(new BigInteger(System.IntPtr.Size * 8), ptrConst.Value.AsInt);

        var diagComp = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public procmacro $emitRich(input: TokenStream) -> TokenStream
            {
                let callSpan: MacroSpan = MacroSpan.CallSite();
                let argSpan: MacroSpan = input.Trees[0].Span;
                let joined: MacroSpan = callSpan.Join(argSpan);
                DiagnosticBuilder.BuildError("E901", "rich error: " + input.Trees[0].StringValue, callSpan)
                    .WithPrimaryLabel(argSpan, "primary here")
                    .WithSecondaryLabel(joined, "joined span")
                    .WithHelp("try changing value on " + Target.Arch())
                    .WithNote("line=" + argSpan.Line.ToConstStr() + ",col=" + argSpan.Column.ToConstStr())
                    .WithSuggestion("replace arg", argSpan, "0")
                    .Emit();
                return TokenStream.Empty();
            }

            public func Check() -> ()
            {
                $emitRich("bad");
            }
            """, "RichDiag.mh");

        var richDiag = Assert.Single(diagComp.Diagnostics, d => d.Code == "E901");
        Assert.Equal(DiagnosticSeverity.Error, richDiag.Severity);
        Assert.Contains("rich error: bad", richDiag.Message);
        Assert.NotNull(richDiag.Labels);
        Assert.Contains(richDiag.Labels!, l => l.Message == "primary here" && l.Style == DiagnosticLabelStyle.Primary);
        Assert.Contains(richDiag.Labels!, l => l.Message == "joined span" && l.Style == DiagnosticLabelStyle.Secondary);
        Assert.Contains(richDiag.HelpMessages, h => h.Message.Contains("try changing value on "));
        Assert.Contains(richDiag.Notes, n => n.Message.StartsWith("line="));
        Assert.Contains(richDiag.Suggestions, s => s.Description == "replace arg" && s.Edits.Any(e => e.NewText == "0"));
    }

    [Fact]
    public void BuiltIn_ConstLiteral_ToConstStr_SupportsLiteralsAndConstContextOnly()
    {
        string stdCore = System.IO.File.ReadAllText(TestWorkspaceHelper.GetFile("Std.Core.mh"));

        var valid = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public constonly func FormatInt<N : int>() -> const str
            {
                return N.ToConstStr();
            }

            public const INT_STR: Str& = (40 + 2).ToConstStr();
            public const NEG_STR: Str& = (-7).ToConstStr();
            public const GEN_STR: Str& = FormatInt::<99>();
            public const FLOAT_STR: Str& = 3.5.ToConstStr();
            public const CHAR_STR: Str& = 'z'.ToConstStr();
            public const STR_STR: Str& = "hi".ToConstStr();

            public func Check() -> Str&
            {
                return INT_STR;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Equal("42", Assert.Single(valid.Context!.ConstantSymbols, c => c.Name.Text == "INT_STR").Value.AsStr);
        Assert.Equal("-7", Assert.Single(valid.Context.ConstantSymbols, c => c.Name.Text == "NEG_STR").Value.AsStr);
        Assert.Equal("99", Assert.Single(valid.Context.ConstantSymbols, c => c.Name.Text == "GEN_STR").Value.AsStr);
        Assert.Equal("3.5", Assert.Single(valid.Context.ConstantSymbols, c => c.Name.Text == "FLOAT_STR").Value.AsStr);
        Assert.Equal("z", Assert.Single(valid.Context.ConstantSymbols, c => c.Name.Text == "CHAR_STR").Value.AsStr);
        Assert.Equal("hi", Assert.Single(valid.Context.ConstantSymbols, c => c.Name.Text == "STR_STR").Value.AsStr);

        // Dual-mode const function cannot call constonly built-in literal ToConstStr() directly
        var dualModeErr = Compilation.FromSource($$"""
            {{stdCore}}

            public const func DualBad<N : int>() -> const str
            {
                return N.ToConstStr();
            }
            """);
        Assert.Contains(dualModeErr.Diagnostics, d => d.Code == "MH1501");

        // Removed from Int32: typed runtime/const Int32 no longer exposes ToConstStr()
        var typedIntErr = Compilation.FromSource($$"""
            {{stdCore}}

            public const Str& BAD = (42i32).ToConstStr();
            """);
        Assert.True(typedIntErr.HasErrors);

        // Runtime calls to built-in constliteral ToConstStr() are rejected
        var runtimeCallErr = Compilation.FromSource($$"""
            {{stdCore}}

            public func RuntimeBad() -> Str&
            {
                return 42.ToConstStr();
            }
            """);
        Assert.True(runtimeCallErr.HasErrors);
    }
}
