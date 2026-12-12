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
                    int32 bracketSum = $withParens[1i32 2i32 3i32];
                    int32 bVal1 = $withBlock({ 20 });
                    int32 bVal2 = $withBlock{ 22 };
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
                    int32 $name = $val;
                    $( int32 $restName = $restVal; )*
                };
            }

            public macro $matrixSum
            {
                ( $( [ $($item: expr),+ ] );+ ) => ( $( $( $item )+* )+* );
            }

            public func Test() -> int32
            {
                $kvAssign(let a = 1i32; b = 2i32, c = 3i32,);
                int32 m = $matrixSum([1i32, 2i32]; [3i32, 4i32]);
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
                public int32 Value;
            }

            public macro $declStruct
            {
                ($a: attr $v: vis $name: ident { $field: ident : $fty: type }) => {
                    $a
                    $v struct $name
                    {
                        public $fty $field;
                    }
                };
            }

            public macro $usePathAndMatch
            {
                ($fnPath: path, $p: pat, $b: block) => $fnPath(match ($b) { $p => 1i32, _ => 0i32 });
            }

            $declStruct([Marker] public GeneratedBox { Count : int32 });

            public func Id(int32 v) -> int32 { return v; }

            public func Test() -> int32
            {
                var g = GeneratedBox { Count = 5i32 };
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

            public const int32 Res = $double(1 + 2);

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
                int32 a = $pubAdd(1, 2);
                int32 b = $MacroLib::LibMacros.pubAdd(3, 4);
                int32 c = $LocalNs.localMul(2, 5);
                return a + b + c;
            }
            """, "App.mh", referencedCompilations: [libCompilation]);

        Assert.False(okApp.HasErrors, string.Join("\n", okApp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badAccess = Compilation.FromSource($$"""
            public func Main() -> int32
            {
                return $MacroLib::LibMacros.internalOnly(1i32);
            }
            """, "BadApp.mh", referencedCompilations: [libCompilation]);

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
                public int32 Field = $one;
            }

            public func Test(int32 x) -> int32
            {
                int32 y = if (x == $one) $one else $one;
                int32 m = match (x) {
                    _ => $one
                };
                var fn = (int32 p) -> int32 => p + $one;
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

            public interface Neg<T> { [OperatorFunction("UnaryNegation")] func Neg(this) -> T; }
            public extension int32 : Neg<int32>
            {
                func Neg.Neg(this) -> int32 { return 0 - this; }
            }

            public macro $abs {
                ($x: expr) => {
                    int32 __v = $x;
                    mut int32 __result = __v;
                    if (__v < 0) { __result = -__v; }
                    __result
                };
            }

            public func Test() -> int32
            {
                int32 absVal = $abs(-7i32);
                return absVal;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message} @{d.Span}")));
    }
}
