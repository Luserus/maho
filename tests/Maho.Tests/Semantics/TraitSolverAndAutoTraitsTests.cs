using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class TraitSolverAndAutoTraitsTests
{
    private const string Prelude = CompilerTestBed.FullPrelude;

    [Fact]
    public void AutoTrait_StructuralPropagation_NegativeOptOut_AndCoinductiveRecursion()
    {
        var comp = Compilation.FromSource(Prelude + """
            public auto trait Send;

            public struct Good { public a: int32; public b: (int32, bool); }
            public struct RawHandle : !Send { public fd: int32; }
            public struct Wrapper { public h: RawHandle; }
            public struct SendBox<T> : unsafe Send { public inner: T; }
            public struct RecursiveNode { public val: int32; public next: RecursiveNode*; }
            public struct GenericWrap<T> { public item: T; }

            public func NeedSend<T>(x: T&) -> int32 where T : Send { return 1; }
            public func NeedNotSend<T>(x: T&) -> int32 where T : !Send { return 2; }

            public func Test(
                g: Good&,
                h: RawHandle&,
                w: Wrapper&,
                sb: SendBox<RawHandle>&,
                rn: RecursiveNode&,
                gg: GenericWrap<Good>&,
                gh: GenericWrap<RawHandle>&) -> int32
            {
                let auto = 42; // contextual keyword: stays valid identifier
                let _a = NeedSend::<Good>(g);
                let _b = NeedSend::<RecursiveNode>(rn);
                let _c = NeedSend::<GenericWrap<Good>>(gg);
                let _d = NeedSend::<SendBox<RawHandle>>(sb);
                let _e = NeedNotSend::<RawHandle>(h);
                let _f = NeedNotSend::<Wrapper>(w);
                let _g = NeedNotSend::<GenericWrap<RawHandle>>(gh);
                return auto;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void AutoTrait_RejectsNonSendField_AndConflictingPositiveAndNegativeImpl()
    {
        var failField = Compilation.FromSource(Prelude + """
            public auto trait Send;
            public struct RawHandle : !Send { public fd: int32; }
            public struct Wrapper { public h: RawHandle; }
            public func NeedSend<T>(x: T&) -> () where T : Send {}
            public func Test(w: Wrapper&) -> ()
            {
                NeedSend::<Wrapper>(w);
            }
            """);
        Assert.True(failField.HasErrors);

        var conflictExt = Compilation.FromSource(Prelude + """
            public auto trait Send;
            public struct RawHandle : !Send { public fd: int32; }
            public extension RawHandle : Send;
            """);
        Assert.Contains(conflictExt.Diagnostics, d => d.Code == "MH0632");

        var unsafeExtOptIn = Compilation.FromSource(Prelude + """
            public auto trait Send;
            public struct RawHandle { public fd: int32; }
            public unsafe extension<T> SendBox<T> : Send where T : Send;
            public struct SendBox<T> { public inner: T; }
            """);
        Assert.False(unsafeExtOptIn.HasErrors, string.Join("\n", unsafeExtOptIn.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void NegativeBounds_SealedVsUnsealed_PreserveNoGlobalOrphanRule()
    {
        var comp = Compilation.FromSource(Prelude + """
            public unsealed trait OpenTrait;
            public trait SealedTrait;
            public struct Plain { public x: int32; }
            public struct SealedImpl : SealedTrait { public x: int32; }

            public func NeedNotOpen<T>(x: T&) -> () where T : !OpenTrait {}
            public func NeedNotSealed<T>(x: T&) -> () where T : !SealedTrait {}

            public func Test(p: Plain&, si: SealedImpl&) -> ()
            {
                NeedNotOpen::<Plain>(p);      // MUST fail: unsealed trait could be impl'd downstream
                NeedNotSealed::<Plain>(p);    // MUST succeed: sealed trait has no impl in module
                NeedNotSealed::<SealedImpl>(si); // MUST fail: SealedImpl implements SealedTrait
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("!OpenTrait"));
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("Plain") && d.Message.Contains("!SealedTrait"));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0621" && d.Message.Contains("SealedImpl") && d.Message.Contains("!SealedTrait"));
    }

    [Fact]
    public void IntraModuleOverlap_AllowsDisjointPolarityBounds_RejectsDuplicateNonHandleTarget()
    {
        var disjoint = Compilation.FromSource(Prelude + """
            public trait Tag { func Label(this&) -> int32; }
            public extension<T> T : Tag where T : Sized
            {
                func Tag.Label(this&) -> int32 { return 1; }
            }
            public extension<T> T : Tag where T : !Sized
            {
                func Tag.Label(this&) -> int32 { return 2; }
            }
            """);
        Assert.False(disjoint.HasErrors, string.Join("\n", disjoint.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var dupTuple = Compilation.FromSource(Prelude + """
            public trait Tag { func Label(this&) -> int32; }
            public extension (int32, int32) : Tag
            {
                func Tag.Label(this&) -> int32 { return 1; }
            }
            public extension (int32, int32) : Tag
            {
                func Tag.Label(this&) -> int32 { return 2; }
            }
            """);
        Assert.True(dupTuple.HasErrors);
    }
}

