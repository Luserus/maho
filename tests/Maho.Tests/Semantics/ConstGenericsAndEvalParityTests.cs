using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class ConstGenericsAndEvalParityTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void DependentWhereValueConstraints_AcceptValid_RejectInvalid()
    {
        var compOk = Compile("""
            public struct Bounded<T, N: int> where N > 0
            {
                public data: T[N];
            }

            public func RequirePositive<N: int>() -> int32 where N > 0 { return 1; }

            public func Test() -> int32
            {
                let _b: Bounded<int32, 4>;
                return RequirePositive::<4>();
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public struct Bounded<T, N: int> where N > 0
            {
                public data: T[N];
            }

            public func RequirePositive<N: int>() -> int32 where N > 0 { return 1; }

            public func Bad() -> int32
            {
                let _b: Bounded<int32, 0>;
                return RequirePositive::<0>();
            }
            """);

        Assert.True(compBad.Diagnostics.Count(d => d.Code == "MH2052") >= 2,
            string.Join("\n", compBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ConstEval_RichMatchPatternsAndGuards_EvaluateAtCompileTime()
    {
        var comp = Compile("""
            public const func Classify(n: int32, special: bool) -> int32
            {
                return match (n)
                {
                    x if special => 100,
                    0..=10 and not 5 => 1,
                    11..20 or 21..=30 => 2,
                    _ => 3,
                };
            }

            public const A: int32 = Classify(42, true);
            public const B: int32 = Classify(7, false);
            public const C: int32 = Classify(5, false);
            public const D: int32 = Classify(25, false);
            public const E: int32 = Classify(15, false);
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        long ValOf(string name)
        {
            var sym = comp.Context.ConstantSymbols.First(c => c.Name.Text == name);
            Assert.True(comp.Context.TryGetConstantValue(sym.Syntax!.Value!, out var cv), $"Constant '{name}' was not folded");
            return (long)cv.AsInt;
        }

        Assert.Equal(100, ValOf("A"));
        Assert.Equal(1, ValOf("B"));
        Assert.Equal(3, ValOf("C"));
        Assert.Equal(2, ValOf("D"));
        Assert.Equal(2, ValOf("E"));
    }

    [Fact]
    public void ConstEval_DivisionByZero_AndRecursionLimit_ReportErrors()
    {
        var compDiv = Compile("""
            public const BAD_DIV: int32 = 10 / 0;
            """);
        Assert.True(compDiv.HasErrors, "Expected const division-by-zero error");

        var compRec = Compile("""
            public const func Boom(n: int32) -> int32
            {
                return Boom(n);
            }
            public const X: int32 = Boom(1);
            """);
        Assert.True(compRec.HasErrors, "Expected const recursion-limit error");
    }

    [Fact]
    public void ConstEval_NegativeArrayLength_IsRejected()
    {
        var comp = Compile("""
            public func Bad() -> ()
            {
                let _a: int32[-3];
            }
            """);
        Assert.True(comp.HasErrors, "Expected error for negative array length");
    }
}
