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

            public const K: int32 = const {
                const a = 2;
                a + 3 * 4
            };

            public func Main() -> int32
            {
                let v: int32 = const { 10 + 5 };
                let s: Str& = const { "hello" };
                return v + K;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var unit = Assert.IsType<CompilationUnit>(compilation.SyntaxTrees[0].Root);
        var mainFn = unit.Members.OfType<TopLevelFunctionDeclaration>().Single(static f => f.Function.Signature.Identifier.ToString() == "Main");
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

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstFunction_DualMode_ConstructsAndMutatesRuntimeStruct_AndRunsAtRuntimeAndConst()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Vec2
            {
                public X: int32;
                public Y: int32;

                public const func New(x: int32, y: int32) -> Vec2
                {
                    let mut v: Vec2 = new Vec2 { X = 0i32, Y = 0i32 };
                    v.X = x;
                    v.Y = y;
                    return v;
                }
            }

            public const func AddInt32(a: int32, b: int32) -> int32 { return a + b; }

            public func Compute(runtimeX: int32) -> int32
            {
                let compiledVec: Vec2 = const { Vec2.New(1i32, 2i32) };
                let runtimeVec: Vec2 = Vec2.New(runtimeX, 4i32);
                let sum: int32 = AddInt32(runtimeVec.X, compiledVec.Y);
                return sum;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstFunction_And_UserNamedStructInt_HaveNoSignatureCollision()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct int
            {
                public Raw: int32;
            }

            public struct str
            {
                public Len: int32;
            }

            public const func WrapInt(x: int, s: str) -> int
            {
                return new int { Raw = x.Raw + s.Len };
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

            public const func InsideConstFunc(p: int32) -> int32
            {
                return const { p };
            }

            public func Bad(p: int32) -> int32
            {
                let mut local: int32 = 1i32;
                let a: int32 = const { p };
                let b: int32 = const { local };
                return a + b;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Equal(2, compilation.Diagnostics.Count(static d => d.Code == "MH1501" && d.Message.Contains("parameter 'p'")));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("local variable 'local'"));
    }

    [Fact]
    public void ConstModifiers_SetFlagsOnTypeFunctionMethodAndAttribute()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const attribute CompileMeta(Name: Str&);

            public constonly struct MetaInfo
            {
                public Value: int32;
                public constonly func Helper() -> int32 { return 7i32; }
            }

            public constonly enum MetaKind { A, B }
            public constonly trait IMeta;

            public const func TopConstFn() -> int32 { return 42i32; }

            [CompileMeta("user")]
            public struct RuntimeUser
            {
                public const INFO: MetaInfo = new MetaInfo { Value = 9i32 };

                public func Get() -> int32
                {
                    return const { TopConstFn() + MetaInfo.Helper() + RuntimeUser.INFO.Value };
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var ctx = compilation.Context!;
        Assert.True(Assert.Single(ctx.AttributeSymbols, static a => a.Name.Text == "CompileMeta").Flags.HasFlag(AttributeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, static t => t.Name.Text == "MetaInfo").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, static t => t.Name.Text == "MetaKind").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.TypeSymbols, static t => t.Name.Text == "IMeta").Flags.HasFlag(TypeFlags.Const));
        Assert.True(Assert.Single(ctx.FunctionSymbols, static f => f.Name.Text == "TopConstFn").Flags.HasFlag(FunctionFlags.Const));
        Assert.True(Assert.Single(ctx.FunctionSymbols, static m => m.Name.Text == "Helper").Flags.HasFlag(FunctionFlags.Const));
        Assert.True(Assert.Single(ctx.FunctionSymbols, static m => m.Name.Text == "Helper").Flags.HasFlag(FunctionFlags.ConstOnly));
    }

    [Fact]
    public void ConstField_IsAutomaticallyStatic_AndRequiresInitializer()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo { public Tag: int32; }

            public struct Host
            {
                public const META: MetaInfo = new MetaInfo { Tag = 5i32 };
                public BadInstance: MetaInfo;
            }
            """);

        Assert.True(compilation.HasErrors);
        var ctx = compilation.Context!;
        var metaConst = Assert.Single(ctx.ConstantSymbols, static c => c.Name.Text == "META");
        Assert.True(metaConst.Flags.HasFlag(VariableFlags.Const));
        Assert.True(metaConst.Flags.HasFlag(VariableFlags.Static));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BadInstance"));
    }

    [Fact]
    public void ConstFunction_CallingRuntimeFuncOrPassingConstTypeAtRuntime_ReportsMH1501()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo
            {
                public Value: int32;
            }

            public func OnlyRuntime() -> int32 { return 2i32; }
            public const func CompileOnly(m: MetaInfo) -> int32 { return m.Value; }

            public const func BadConstCallingRuntime() -> int32 { return OnlyRuntime(); }

            public func Main() -> int32
            {
                let a: int32 = const { OnlyRuntime() };
                let b: int32 = CompileOnly(new MetaInfo { Value = 1i32 });
                return a + b;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.DoesNotContain(compilation.Diagnostics, static d => d.Code.StartsWith("MH01"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("OnlyRuntime"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("CompileOnly"));
    }

    [Fact]
    public void ConstType_InNonConstFieldOrParameterOrReturnOrFnPtr_ReportsMH1501()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct MetaInfo
            {
                public Value: int32;
            }

            public struct BadRuntime
            {
                public Field: MetaInfo;
            }

            public const func TakeMeta(m: MetaInfo) -> int32 { return m.Value; }
            public func BadParam(m: MetaInfo) -> int32 { return 0; }
            public func BadReturn() -> MetaInfo { return new MetaInfo { Value = 1i32 }; }

            public func BadFnRef() -> ()
            {
                let fp = TakeMeta;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("Field"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BadParam"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BadReturn"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("TakeMeta"));
    }

    [Fact]
    public void ResourceMoveType_WithNonConstDrop_BlockedInConst_PureConstDropMoveOutAllowed()
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct Handle : Destructor
            {
                public Fd: int32;
                func Destructor.Drop(this mut&) -> () { }
            }

            public struct Wrapper
            {
                public Inner: Handle;
            }

            public struct PureToken : Destructor
            {
                public Id: int32;
                const func Destructor.Drop(this mut&) -> () { }
            }

            public const BAD_REUSABLE: PureToken = new PureToken { Id = 1i32 };

            public func RunTest() -> ()
            {
                let w: Wrapper = const { new Wrapper { Inner = new Handle { Fd = 3i32 } } };
                let owned: PureToken = const { new PureToken { Id = 7i32 } };
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("Handle"));
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BAD_REUSABLE"));
        Assert.DoesNotContain(compilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("owned"));
    }

    [Fact]
    public void ConstModifier_WithExtern_ReportsConflictingModifiers()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public extern const func BadExternConst() -> ();
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("extern") && d.Message.Contains("const"));
    }

    [Fact]
    public void ConstLiteralTypes_AllowConstReturnInRuntimeAndConstStructFields_RejectParamsAndNonConstFields()
    {
        var okCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct int
            {
                public Val: int32;
            }

            public constonly struct Rational
            {
                public Numerator: const int;
                public Denominator: const int;
                public Precision: int32;
            }

            public struct RuntimeConsts
            {
                public const ANY_WIDTH = 999999999999999999999;
                public const TYPED_RUNTIME_INT: int = new int { Val = 5i32 };
            }

            public const func Answer() -> const int
            {
                return 42;
            }

            public func RuntimeCaller() -> int32
            {
                // const-literal returning const func is callable at runtime and coerces cleanly
                let val: int32 = Answer();
                return val;
            }
            """);

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var badCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public func RuntimeBadReturn() -> const int
            {
                return 1;
            }

            public const func BadLiteralParam(x: const int) -> int32
            {
                return 0i32;
            }

            public const func BadModifierParam(const x: int32) -> int32
            {
                return x;
            }

            public struct BadRuntimeStruct
            {
                public const missingInit: int;
                public const mut badMutField: int = 1;
            }
            """);

        Assert.True(badCompilation.HasErrors);
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("RuntimeBadReturn"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BadLiteralParam"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("BadModifierParam"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH0120" && d.Message.Contains("expected '='"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("const") && d.Message.Contains("mut"));
    }

    [Fact]
    public void ConstOnly_ModifierSemantics_EnforcesContextualKeywordAndIsolationFromDualModeAndRuntime()
    {
        var okCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public constonly struct OnlyStruct
            {
                public Count: const int;
                public constonly func ReadCount(this&) -> int32 { return 1i32; }
            }

            public constonly func PureHook(x: int32) -> int32
            {
                return x + 1i32;
            }

            public const func DualModeSafe(constonly: int32) -> int32
            {
                let val: int32 = const { PureHook(1i32) };
                return val + constonly;
            }

            public func RuntimeEntry(r: int32) -> int32
            {
                mut int32 constonly = DualModeSafe(r);
                constonly = constonly + const { PureHook(3i32) };
                return constonly;
            }
            """);

        Assert.False(okCompilation.HasErrors, string.Join("\n", okCompilation.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var okCtx = okCompilation.Context!;
        var pureHook = Assert.Single(okCtx.FunctionSymbols, static f => f.Name.Text == "PureHook");
        Assert.True(pureHook.Flags.HasFlag(FunctionFlags.Const));
        Assert.True(pureHook.Flags.HasFlag(FunctionFlags.ConstOnly));
        Assert.True(okCtx.IsCompileTimeOnlySymbol(pureHook));
        Assert.DoesNotContain(okCtx.GetRuntimeFunctions(), static f => f.Name.Text == "PureHook");
        Assert.Contains(okCtx.GetRuntimeFunctions(), static f => f.Name.Text == "DualModeSafe");

        var badCompilation = Compilation.FromSource($$"""
            {{Prelude}}

            public const struct LegacyConstStruct;

            public constonly struct StrictStruct
            {
                public const func MissingConstOnly() -> int32 { return 1i32; }
            }

            public constonly func SecretCompileHook(x: int32) -> int32
            {
                return x;
            }

            public const func DualCallingConstOnly(x: int32) -> int32
            {
                return SecretCompileHook(x);
            }

            public func RuntimeCaller() -> int32
            {
                let fp = SecretCompileHook;
                return SecretCompileHook(5i32);
            }
            """);

        Assert.True(badCompilation.HasErrors);
        Assert.Contains(badCompilation.Diagnostics, static d => d.Message.Contains("LegacyConstStruct") && d.Message.Contains("const"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("MissingConstOnly") && d.Message.Contains("constonly"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("dual-mode"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("runtime"));
        Assert.Contains(badCompilation.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("SecretCompileHook") && d.Message.Contains("Function<>"));
    }

    [Fact]
    public void ConstIf_PrunesUntakenBranchSemanticErrors_AndRespectsCFG()
    {
        var okComp = Compilation.FromSource($$"""
            {{Prelude}}

            public struct SecretBox
            {
                private func Hidden() -> int32 { return 99i32; }
            }

            public const func IsEnabled() -> bool { return true; }

            public func Compute(runtimeFlag: bool) -> int32
            {
                let v: int32 = const if (1i32 == 1i32) { 10i32 } else { "not_an_int" };
                let box: SecretBox = new SecretBox {};
                const if (false)
                {
                    let bad: int32 = box.Hidden();
                    NonExistentSymbol();
                    return bad;
                }
                const if (IsEnabled())
                {
                    return v + 32i32;
                }
            }
            """);

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));

        var badComp = Compilation.FromSource($$"""
            {{Prelude}}

            public func BadRuntime(flag: bool) -> int32
            {
                const if (flag) { return 1i32; }
                else { return 2i32; }
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, static d => d.Code == "MH1501" && d.Message.Contains("const if"));
    }

    [Fact]
    public void ConstFor_RecordsEvaluatedSequence_AndRejectsRuntimeCollection()
    {
        var okComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public const ARR: int32[3] = [1i32, 2i32, 3i32];
            public const LAST: int32 = const {
                let mut last: int32 = 0i32;
                const for ( let x in ARR)
                {
                    last = x;
                }
                last
            };
            """);

        Assert.False(okComp.HasErrors, string.Join("\n", okComp.Diagnostics.Select(static d => $"{d.Code}: {d.Message}")));
        var sumSym = Assert.Single(okComp.Context!.ConstantSymbols, static c => c.Name.Text == "LAST");
        Assert.Equal(ConstantValueKind.Int, sumSym.Value.Kind);
        Assert.Equal(3, (int)sumSym.Value.AsInt);
        var constBlock = (ConstExpression)sumSym.Syntax!.Value!;
        var forNode = constBlock.Body.Locals.OfType<LocalExpressionStatement>()
            .Select(static s => s.Expression)
            .OfType<ForExpression>()
            .Single();
        Assert.True(okComp.Context.ResolvedTree.TryGetConstForElements(forNode, out var recordedElems));
        Assert.Equal(3, recordedElems.Count);

        var badComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func BadLoop(runtimeArr: int32[3]) -> ()
            {
                const for ( let x in runtimeArr)
                {
                }
            }
            """);

        Assert.True(badComp.HasErrors);
        Assert.Contains(badComp.Diagnostics, static d => d.Code == "MH1501");
    }
}
