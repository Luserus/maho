using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class RichPatternsAndNamedUnionsTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void PatternCombinators_OrAndNot_PrecedenceAndValidation()
    {
        var compOk = Compile("""
            public enum Opt { Some(v: int32), None; }

            public func Classify(o: Opt) -> int32
            {
                return match (o)
                {
                    Some(x) or Some(x) => x,
                    not Some(_) => 0,
                    _ => 9,
                };
            }

            public func RangeAndAnd(n: int32) -> int32
            {
                return match (n)
                {
                    x and 0..=10 => x,
                    11..20 or 21..=30 => 1,
                    _ => 2,
                };
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public enum Opt { Some(v: int32), None; }

            public func BadOr(o: Opt) -> int32
            {
                return match (o)
                {
                    Some(x) or None => 0,
                    not Some(y) => 1,
                    Some(x) and Some(x) => 2,
                    _ => 3,
                };
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0643");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0644");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0645");
    }

    [Fact]
    public void MatchGuards_NoParens_NonBoolRejected_AndDoesNotSatisfyExhaustiveness()
    {
        var comp = Compile("""
            public enum Opt { Some(v: int32), None; }

            public func TestGuard(o: Opt, flag: bool) -> int32
            {
                return match (o)
                {
                    Some(x) if flag => x,
                    None => 0,
                };
            }

            public func BadGuardType(o: Opt) -> int32
            {
                return match (o)
                {
                    Some(x) if x => x,
                    _ => 0,
                };
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0600" || d.Code == "MH0605");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2007");
    }

    [Fact]
    public void RangeAndSliceAndTuplePatterns_Validation()
    {
        var compOk = Compile("""
            public func SliceOk(s: int32[]&) -> int32
            {
                return match (s)
                {
                    [head, tail...] => head,
                    [first, ..., last] => first,
                    _ => 0,
                };
            }

            public func ArrOk(a: int32[2]) -> int32
            {
                return match (a)
                {
                    [x, y] => x,
                };
            }

            public func TupOk(t: (int32, bool, int32)) -> int32
            {
                return match (t)
                {
                    (a, ...) => a,
                };
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public func BadPatterns(s: int32[]&, a: int32[3], n: int32) -> int32
            {
                let _r = match (n)
                {
                    10..=1 => 0,
                    _ => 1,
                };
                let _s = match (s)
                {
                    [a..., b...] => 0,
                    _ => 1,
                };
                return match (a)
                {
                    [x, y] => x,
                    _ => 0,
                };
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0646");
        Assert.True(compBad.Diagnostics.Count(d => d.Code == "MH0647") >= 2,
            string.Join("\n", compBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void NamedStructuralUnions_Deduplication_DistinctLabels_AndUntaggedAccess()
    {
        var compOk = Compile("""
            public func TestUntagged(u: untagged (a: int32 | b: bool)) -> int32
            {
                return u.a;
            }

            public func CheckAlgebra() -> ()
            {
                let _a: (a: int32 | b: bool);
                let _b: (b: bool | a: int32);
                let _c: (a: int32 | a: int32);
                let _d: (a: int32 | b: int32);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public func BadConflict(_u: (a: int32 | a: bool)) -> () {}
            public func BadTaggedAccess(u: (a: int32 | b: bool)) -> int32
            {
                return u.a;
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0648");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0611");
    }
}

