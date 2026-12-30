using System.Linq;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class MacroTests
{
    [Fact]
    public void Delimiters_BracketsBracesAndParens_ExpandAllForms()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $withParens
            {
                [$($x: expr)+] => ($($x)+*);
            }

            public macro $withBlock
            {
                ($b: block) => $b;
                { $e: expr } => $e;
            }

            public macro $ten => 10;

            public struct Host
            {
                public func Test() -> int32
                {
                    let bracketSum: int32 = $withParens[1i32 2i32 3i32];
                    let bVal1: int32 = $withBlock({ 20 });
                    let bVal2: int32 = $withBlock{ 22 };
                    return bracketSum + bVal1 + bVal2 + $ten;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void PatternDsl_ArbitraryTokens_And_NestedRepetitions_ExpandCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $kvAssign
            {
                ( let $name: ident = $val: expr ; $($restName: ident = $restVal: expr),+ $(,)? ) => {
                    let $name: int32 = $val;
                    $( let $restName: int32 = $restVal; )*
                };
            }

            public macro $matrixSum
            {
                ( $( [ $($item: expr),+ ] );+ ) => ( $( $( $item )+* )+* );
            }

            public func Test() -> int32
            {
                $kvAssign(let a = 1i32; b = 2i32, c = 3i32,);
                let m: int32 = $matrixSum([1i32, 2i32]; [3i32, 4i32]);
                return a + b + c + m;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void FollowSetFragmentParsing_RejectsNonMatchingFragmentKindsWithMH0601()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $onlyIdent
            {
                ($id: ident) => $id;
            }

            public func Bad() -> int32
            {
                return $onlyIdent(1i32 + 2i32);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0601");
    }

    [Fact]
    public void FragmentKinds_PathVisAttrPatBlockStmt_ParseAndSubstituteCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public attribute Marker;

            public struct Box
            {
                public Value: int32;
            }

            public macro $declStruct
            {
                ($a: attr $v: vis $name: ident { $field: ident : $fty: type }) => {
                    $a
                    $v struct $name
                    {
                        public $field: $fty;
                    }
                };
            }

            public macro $usePathAndMatch
            {
                ($fnPath: path, $p: pat, $b: block) => $fnPath(match ($b) { $p => 1i32, _ => 0i32 });
            }

            $declStruct([Marker] public GeneratedBox { Count : int32 });

            public func Id(v: int32) -> int32 { return v; }

            public func Test() -> int32
            {
                let g = new GeneratedBox { Count = 5i32 };
                return g.Count + $usePathAndMatch(Id, 7i32, { 7i32 });
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Context!.TypeSymbols, t => t.Name.Text == "GeneratedBox");
    }

    [Fact]
    public void PrecedencePreservingSubstitution_WrapsOperatorExpressionsCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $double
            {
                ($x: expr) => $x * 2i32;
            }

            public const Res: int32 = $double(1 + 2);

            public func Test() -> int32
            {
                return $double(1i32 + 2i32);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var constSym = Assert.Single(compilation.Context!.ConstantSymbols, c => c.Name.Text == "Res");
        Assert.Equal(6L, constSym.Value.AsInt);
    }

    [Fact]
    public void NamespaceAndVisibilityScoping_EnforcesAccessAndResolvesQualifiedAndUsingMacros()
    {
        var libCompilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            namespace LibMacros
            {
                public macro $pubAdd
                {
                    ($a: expr, $b: expr) => $a + $b;
                }
                internal macro $internalOnly
                {
                    ($a: expr) => $a;
                }
            }
            """, "MacroLib.mh", options: new CompilationOptions { ModuleName = "MacroLib" });
        Assert.False(libCompilation.HasErrors, string.Join("\n", libCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var okApp = Compilation.FromSource($$"""
            extern alias LibAlias;
            using LibMacros;

            namespace LocalNs
            {
                internal macro $localMul
                {
                    ($x: expr, $y: expr) => $x * $y;
                }
            }

            public func Main() -> int32
            {
                let a: int32 = $pubAdd(1, 2);
                let b: int32 = $LibAlias::LibMacros.pubAdd(3, 4);
                let c: int32 = $LocalNs.localMul(2, 5);
                return a + b + c;
            }
            """, "App.mh", options: new CompilationOptions { ReferencedAliases = ["global,LibAlias"] }, referencedCompilations: [libCompilation]);

        Assert.False(okApp.HasErrors, string.Join("\n", okApp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badAccess = Compilation.FromSource($$"""
            extern alias LibAlias;

            public func Main() -> int32
            {
                return $LibAlias::LibMacros.internalOnly(1i32);
            }
            """, "BadApp.mh", options: new CompilationOptions { ReferencedAliases = ["LibAlias"] }, referencedCompilations: [libCompilation]);

        Assert.True(badAccess.HasErrors);
        Assert.Contains(badAccess.Diagnostics, d => d.Code == "MH0605");
    }

    [Fact]
    public void CompleteAstTraversal_ExpandsMacrosInsideControlFlowLambdasAndInitializers()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingTests.ConstantFoldingPrelude}}

            public macro $one => 1i32;

            public struct Host
            {
                public Field: int32 = $one;
            }

            public func Test(x: int32) -> int32
            {
                let y: int32 = if (x == $one) $one else $one;
                let m: int32 = match (x) {
                    _ => $one
                };
                let fn = (p: int32) -> int32 => p + $one;
                return y + m + fn($one);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void BlockExpressionMacro_AbsNegativeLiteral_ExpandsCleanly()
    {
        var compilation = Compilation.FromSource($$"""
            {{ConstantFoldingTests.ConstantFoldingPrelude}}

            public trait Neg<T> { [OperatorFunction("UnaryNegation")] func Neg(this) -> T; }
            public extension int32 : Neg<int32>
            {
                func Neg.Neg(this) -> int32 { return 0 - this; }
            }

            public macro $abs {
                ($x: expr) => {
                    let __v: int32 = $x;
                    let mut __result: int32 = __v;
                    if (__v < 0) { __result = -__v; }
                    __result
                };
            }

            public func Test() -> int32
            {
                let absVal: int32 = $abs(-7i32);
                return absVal;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message} @{d.Span}")));
    }
}
