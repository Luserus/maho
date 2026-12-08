using System.Linq;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class ConstTests
{
    internal const string Prelude = ConstantFoldingTests.ConstantFoldingPrelude;

    [Fact]
    public void ConstExpression_ParsesFoldsAndCollapsesToRuntimeTypes()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const int32 K = const {
                const a = 2;
                a + 3 * 4
            };

            public func Main() -> int32
            {
                int32 v = const { 10 + 5 };
                Str& s = const { "hello" };
                return v + K;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var unit = Assert.IsType<CompilationUnit>(compilation.SyntaxTrees[0].Root);
        var mainFn = unit.Members.OfType<TopLevelFunctionDeclaration>().Single(f => f.Function.Signature.Identifier.ToString() == "Main");
        var body = Assert.IsType<FunctionBlockBody>(mainFn.Function.Body);
        var varDecl = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[0]);
        var constExpr = Assert.IsType<ConstExpression>(varDecl.Declaration.Declarator.Initializer!.Initializer);
        Assert.True(compilation.Context!.TryGetConstantValue(constExpr, out var folded));
        Assert.Equal(15L, folded.AsInt);
    }

    [Fact]
    public void ConstExpression_AsStatementWithoutTrailingSemicolon_ParsesCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func Main() -> int32
            {
                const { () }
                return 0;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstFunction_DualMode_ConstructsAndMutatesRuntimeStruct_AndRunsAtRuntimeAndConst()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Vec2
            {
                public int32 X;
                public int32 Y;

                public const func New(int32 x, int32 y) -> Vec2
                {
                    mut Vec2 v = Vec2 { X = 0i32, Y = 0i32 };
                    v.X = x;
                    v.Y = y;
                    return v;
                }
            }

            public const func AddInt32(int32 a, int32 b) -> int32 { return a + b; }

            public func Compute(int32 runtimeX) -> int32
            {
                Vec2 compiledVec = const { Vec2.New(1i32, 2i32) };
                Vec2 runtimeVec = Vec2.New(runtimeX, 4i32);
                int32 sum = AddInt32(runtimeVec.X, compiledVec.Y);
                return sum;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstFunction_And_UserNamedStructInt_HaveNoSignatureCollision()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct int
            {
                public int32 Raw;
            }

            public struct str
            {
                public int32 Len;
            }

            public const func WrapInt(int x, str s) -> int
            {
                return int { Raw = x.Raw + s.Len };
            }

            public const func GenericLit<N : int, S : str, C : char, P : const int32 = const { 1 + 2 }>() -> int32
            {
                return P;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ctx = compilation.Context!;
        var genFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "GenericLit");
        var gps = genFn.GenericParameters.Select(h => ctx.GetGenericParameterSymbol(h)!).ToList();
        Assert.Equal(GenericParameterKind.Integer, gps[0].ParameterKind);
        Assert.Equal(GenericParameterKind.Str, gps[1].ParameterKind);
        Assert.Equal(GenericParameterKind.Char, gps[2].ParameterKind);
        Assert.Equal(GenericParameterKind.Constant, gps[3].ParameterKind);
        Assert.NotNull(gps[3].Syntax?.ConstantType);
        Assert.IsType<ConstGenericArgument>(gps[3].Syntax?.DefaultType);
    }

    [Fact]
    public void ConstExpression_CapturesRuntimeLocalOrParam_ReportsMH1501()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const func InsideConstFunc(int32 p) -> int32
            {
                return const { p };
            }

            public func Bad(int32 p) -> int32
            {
                mut int32 local = 1i32;
                int32 a = const { p };
                int32 b = const { local };
                return a + b;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Equal(2, compilation.Diagnostics.Count(d => d.Code == "MH1501" && d.Message.Contains("parameter 'p'")));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("local variable 'local'"));
    }

    [Fact]
    public void ConstModifiers_SetFlagsOnTypeFunctionMethodAndAttribute()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const attribute CompileMeta(Str& Name);

            public constonly struct MetaInfo
            {
                public int32 Value;
                public constonly func Helper() -> int32 { return 7i32; }
            }

            public constonly enum MetaKind { A, B }
            public constonly interface IMeta;

            public const func TopConstFn() -> int32 { return 42i32; }

            [CompileMeta("user")]
            public struct RuntimeUser
            {
                public const MetaInfo INFO = MetaInfo { Value = 9i32 };

                public func Get() -> int32
                {
                    return const { TopConstFn() + MetaInfo.Helper() + RuntimeUser.INFO.Value };
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ctx = compilation.Context!;
        Assert.True(Assert.Single(ctx.AttributeSymbols, a => a.Name.Text == "CompileMeta").Flags.HasFlag(AttributeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "MetaInfo").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "MetaKind").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, t => t.Name.Text == "IMeta").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "TopConstFn").Flags.HasFlag(FunctionFlags.Const));
        Assert.True(Assert.Single(ctx.MethodSymbols, m => m.Name.Text == "Helper").Flags.HasFlag(FunctionFlags.Const));
        Assert.True(Assert.Single(ctx.MethodSymbols, m => m.Name.Text == "Helper").Flags.HasFlag(FunctionFlags.ConstOnly));
    }

    [Fact]
    public void ConstField_IsAutomaticallyStatic_AndRequiresInitializer()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo { public int32 Tag; }

            public struct Host
            {
                public const MetaInfo META = MetaInfo { Tag = 5i32 };
                public MetaInfo BadInstance;
            }
            """);

        Assert.True(compilation.HasErrors);
        var ctx = compilation.Context!;
        var metaConst = Assert.Single(ctx.ConstantSymbols, c => c.Name.Text == "META");
        Assert.True(metaConst.Flags.HasFlag(VariableFlags.Const));
        Assert.True(metaConst.Flags.HasFlag(VariableFlags.Static));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BadInstance"));
    }

    [Fact]
    public void ConstFunction_CallingRuntimeFuncOrPassingConstTypeAtRuntime_ReportsMH1501()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo
            {
                public int32 Value;
            }

            public func OnlyRuntime() -> int32 { return 2i32; }
            public const func CompileOnly(MetaInfo m) -> int32 { return m.Value; }

            public const func BadConstCallingRuntime() -> int32 { return OnlyRuntime(); }

            public func Main() -> int32
            {
                int32 a = const { OnlyRuntime() };
                int32 b = CompileOnly(MetaInfo { Value = 1i32 });
                return a + b;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code.StartsWith("MH01"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("OnlyRuntime"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("CompileOnly"));
    }

    [Fact]
    public void ConstType_InNonConstFieldOrParameterOrReturnOrFnPtr_ReportsMH1501()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo
            {
                public int32 Value;
            }

            public struct BadRuntime
            {
                public MetaInfo Field;
            }

            public const func TakeMeta(MetaInfo m) -> int32 { return m.Value; }
            public func BadParam(MetaInfo m) -> int32 { return 0; }
            public func BadReturn() -> MetaInfo { return MetaInfo { Value = 1i32 }; }

            public func BadFnRef() -> ()
            {
                var fp = TakeMeta;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Field"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BadParam"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BadReturn"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("TakeMeta"));
    }

    [Fact]
    public void ResourceMoveType_WithNonConstDrop_BlockedInConst_PureConstDropMoveOutAllowed()
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct Handle : Destructor
            {
                public int32 Fd;
                func Destructor.Drop(this mut&) -> () { }
            }

            public struct Wrapper
            {
                public Handle Inner;
            }

            public struct PureToken : Destructor
            {
                public int32 Id;
                const func Destructor.Drop(this mut&) -> () { }
            }

            public const PureToken BAD_REUSABLE = PureToken { Id = 1i32 };

            public func RunTest() -> ()
            {
                Wrapper w = const { Wrapper { Inner = Handle { Fd = 3i32 } } };
                PureToken owned = const { PureToken { Id = 7i32 } };
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("Handle"));
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BAD_REUSABLE"));
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("owned"));
    }

    [Fact]
    public void ConstModifier_WithExtern_ReportsConflictingModifiers()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public extern const func BadExternConst() -> ();
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("extern") && d.Message.Contains("const"));
    }

    [Fact]
    public void ConstLiteralTypes_AllowConstReturnInRuntimeAndConstStructFields_RejectParamsAndNonConstFields()
    {
        var okCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct int
            {
                public int32 Val;
            }

            public constonly struct Rational
            {
                public const int Numerator;
                public const int Denominator;
                public int32 Precision;
            }

            public struct RuntimeConsts
            {
                public const ANY_WIDTH = 999999999999999999999;
                public const int TYPED_RUNTIME_INT = int { Val = 5i32 };
            }

            public const func Answer() -> const int
            {
                return 42;
            }

            public func RuntimeCaller() -> int32
            {
                // const-literal returning const func is callable at runtime and coerces cleanly
                int32 val = Answer();
                return val;
            }
            """);

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func RuntimeBadReturn() -> const int
            {
                return 1;
            }

            public const func BadLiteralParam(const int x) -> int32
            {
                return 0i32;
            }

            public const func BadModifierParam(const int32 x) -> int32
            {
                return x;
            }

            public struct BadRuntimeStruct
            {
                public const int missingInit;
                public mut const int badMutField = 1;
            }
            """);

        Assert.True(badCompilation.HasErrors);
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("RuntimeBadReturn"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BadLiteralParam"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("BadModifierParam"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH0120" && d.Message.Contains("expected '='"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("const") && d.Message.Contains("mut"));
    }

    [Fact]
    public void ConstOnly_ModifierSemantics_EnforcesContextualKeywordAndIsolationFromDualModeAndRuntime()
    {
        var okCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct OnlyStruct
            {
                public const int Count;
                public constonly func ReadCount(this&) -> int32 { return 1i32; }
            }

            public constonly func PureHook(int32 x) -> int32
            {
                return x + 1i32;
            }

            public const func DualModeSafe(int32 constonly) -> int32
            {
                int32 val = const { PureHook(1i32) };
                return val + constonly;
            }

            public func RuntimeEntry(int32 r) -> int32
            {
                mut int32 constonly = DualModeSafe(r);
                constonly = constonly + const { PureHook(3i32) };
                return constonly;
            }
            """);

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var okCtx = okCompilation.Context!;
        var pureHook = Assert.Single(okCtx.FunctionSymbols, f => f.Name.Text == "PureHook");
        Assert.True(pureHook.Flags.HasFlag(FunctionFlags.Const));
        Assert.True(pureHook.Flags.HasFlag(FunctionFlags.ConstOnly));
        Assert.True(okCtx.IsCompileTimeOnlySymbol(pureHook));
        Assert.DoesNotContain(okCtx.GetRuntimeFunctions(), f => f.Name.Text == "PureHook");
        Assert.Contains(okCtx.GetRuntimeFunctions(), f => f.Name.Text == "DualModeSafe");

        var badCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const struct LegacyConstStruct;

            public constonly struct StrictStruct
            {
                public const func MissingConstOnly() -> int32 { return 1i32; }
            }

            public constonly func SecretCompileHook(int32 x) -> int32
            {
                return x;
            }

            public const func DualCallingConstOnly(int32 x) -> int32
            {
                return SecretCompileHook(x);
            }

            public func RuntimeCaller() -> int32
            {
                var fp = SecretCompileHook;
                return SecretCompileHook(5i32);
            }
            """);

        Assert.True(badCompilation.HasErrors);
        Assert.Contains(badCompilation.Diagnostics, d => d.Message.Contains("LegacyConstStruct") && d.Message.Contains("const"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("MissingConstOnly") && d.Message.Contains("constonly"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("dual-mode"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("runtime"));
        Assert.Contains(badCompilation.Diagnostics, d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("Function<>"));
    }
}
