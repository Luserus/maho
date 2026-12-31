using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class LifetimesVarianceHrtbAndRegionTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void InferredLifetimeVariance_CovariantSlot_InvariantMutSlot_AndUnusedPhantom()
    {
        var compOk = Compile("""
            public struct CovSlot<'a> { public val: int32&'a; }
            public struct InvMutSlot<'a> { public val: int32 mut&'a; }
            public struct PhantomLt<'a> { public x: int32; }

            public func AcceptCov<'a>(s: CovSlot<'a>) -> int32 { return *s.val; }

            public func Test<'a>(st: CovSlot<'static>, m: InvMutSlot<'a>, p: PhantomLt<'a>) -> int32
            {
                let _ = m;
                let _p = p;
                return AcceptCov::<'a>(st);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public struct InvMutSlot<'a> { public val: (int32&'a) mut&; }
            public struct PhantomLt<'a> { public x: int32; }

            public func AcceptInv<'a>(s: InvMutSlot<'a>) -> () { let _ = s; }
            public func AcceptPhantom<'a>(p: PhantomLt<'a>) -> () { let _ = p; }

            public func Bad<'a>(ms: InvMutSlot<'static>, ps: PhantomLt<'static>) -> ()
            {
                AcceptInv::<'a>(ms);
                AcceptPhantom::<'a>(ps);
            }
            """);

        Assert.True(compBad.Diagnostics.Count(d => d.Code == "MH2004") >= 2,
            string.Join("\n", compBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ImpliedBounds_ReferenceImpliesTypeOutlives_AndContravariantFnRejectsWidening()
    {
        var comp = Compile("""
            public func TakeGeneric<'a, T>(r: T&'a) -> T&'a where T : 'a { return r; }
            public func TakeFn<'a>(cb: func(int32&'a) -> ()) -> () { let _ = cb; }
            public func NeedsStatic(x: int32&'static) -> () { let _ = x; }
            public func AcceptsAny<'a>(x: int32&'a) -> () { let _ = x; }

            public func TestOk<'a>() -> ()
            {
                TakeFn::<'a>(AcceptsAny::<'a>);
            }

            public func TestBad<'a>() -> ()
            {
                TakeFn::<'a>(NeedsStatic);
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2004");
    }

    [Fact]
    public void HigherRankedLifetimes_ForallBinder_ParsesAndChecks()
    {
        var compOk = Compile("""
            public func Identity<'a>(x: int32&'a) -> int32&'a { return x; }
            public func Apply(cb: for<'a> func(int32&'a) -> int32&'a, v: int32&) -> int32
            {
                let _ = cb;
                return *v;
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compLeak = Compile("""
            public func Apply(cb: for<'a> func(int32&'a) -> int32&'a) -> () { let _ = cb; }

            public func Bad<'b>(f: func(int32&'b) -> int32&'b) -> ()
            {
                Apply(f);
            }
            """);

        var cbType = compLeak.Context.FunctionSymbols.First(f => f.Name.Text == "Apply").Parameters[0];
        var cbParam = compLeak.Context.GetParameterSymbol(cbType)!;
        var fType = compLeak.Context.FunctionSymbols.First(f => f.Name.Text == "Bad").Parameters[0];
        var fParam = compLeak.Context.GetParameterSymbol(fType)!;
        var innerFn = (cbParam.Type.SpecialType as ForallSemanticType)!.InnerType.SpecialType as FunctionSemanticType;
        var retLt = (innerFn!.ReturnType.SpecialType as ReferenceSemanticType)?.Lifetime.ToString() ?? innerFn.ReturnType.SpecialType?.GetType().Name;
        var pLt = (innerFn.ParameterTypes[0].SpecialType as ReferenceSemanticType)?.Lifetime.ToString() ?? innerFn.ParameterTypes[0].SpecialType?.GetType().Name;
        var fFn = fParam.Type.SpecialType as FunctionSemanticType;
        var fRetLt = (fFn!.ReturnType.SpecialType as ReferenceSemanticType)?.Lifetime.ToString() ?? fFn.ReturnType.SpecialType?.GetType().Name;
        bool assignable = cbParam.Type.IsAssignableFrom(fParam.Type, compLeak.Context);
        Assert.True(compLeak.HasErrors, $"retLt={retLt}, pLt={pLt}, fRetLt={fRetLt}, assignable={assignable}. Diags: " +
            string.Join("\n", compLeak.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void RegionSolver_LoopLocalBorrowEscapingOuterRef_IsRejected()
    {
        var comp = Compile("""
            public func BadLoop(flag: bool, outer: int32&) -> int32
            {
                let mut r: int32& = outer;
                while (flag)
                {
                    let inner: int32 = 2;
                    r = &inner;
                    let _ = r;
                }
                return *r;
            }
            """);

        Assert.True(comp.Diagnostics.Any(d => d.Code is "MH0638" or "MH1000" or "MH1004" or "MH1005" or "MH1006"),
            string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void RegionSolver_ConditionalReturn_DoesNotConflictOnFallthrough()
    {
        var comp = Compile("""
            public func CondRet(flag: bool, x: int32 mut&) -> int32&
            {
                let r: int32& = x;
                if (flag)
                {
                    return r;
                }
                *x = 20;
                return x;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}

