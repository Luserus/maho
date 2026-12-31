using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class GatsAndTraitObjectsTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void MultiBoundTraitObjects_PlusSyntax_Upcasting_AndAutoTraits()
    {
        var comp = Compile("""
            public auto trait Send;
            public unsealed trait Display { func Show(this&) -> int32; }
            public unsealed trait SubDisplay : Display { func Extra(this&) -> int32; }

            public struct Good : Display, SubDisplay
            {
                public x: int32;
                func Display.Show(this&) -> int32 { return this->x; }
                func SubDisplay.Extra(this&) -> int32 { return this->x; }
            }

            public struct RawHandle : Display, !Send
            {
                public fd: int32;
                func Display.Show(this&) -> int32 { return this->fd; }
            }

            public func TakeDisplay(d: Display&) -> int32 { return d.Show(); }
            public func TakeDisplaySend(d: (Display + Send)&) -> int32 { return d.Show(); }
            public func TakeUnmanagedDisplay(d: (Display + !Managed)&) -> int32 { return d.Show(); }
            public func NeedSend<T>(x: T&) -> int32 where T : ?Sized, Send { return 1; }

            public func Test(ds: (Display + Send)&, sub: SubDisplay&, g: Good&) -> int32
            {
                let _a = TakeDisplay(ds);           // upcast drops + Send
                let _b = TakeDisplay(sub);          // upcast SubDisplay& -> Display&
                let _c = TakeDisplaySend(g);        // concrete Good satisfies Display + Send
                let _d = TakeUnmanagedDisplay(g);   // concrete Good satisfies Display + !Managed
                let _e = NeedSend::<(Display + Send)>(ds); // multi-bound object proves Send
                return _a;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MultiBoundTraitObjects_RejectsNonSend_ObjectUnsafe_Contradictions_AndNonTraits()
    {
        var comp = Compile("""
            public auto trait Send;
            public unsealed trait Display { func Show(this&) -> int32; }
            public unsealed trait HasSelf { func Dup(this&) -> self; }
            public unsealed trait HasStatic { func Make() -> int32; }
            public unsealed trait HasGenericMethod { func Map<T>(this&, x: T) -> int32; }
            public unsealed trait SizedTrait : Sized { func Val(this&) -> int32; }
            public struct Plain { public x: int32; }
            public struct RawHandle : Display, !Send
            {
                public fd: int32;
                func Display.Show(this&) -> int32 { return this->fd; }
            }

            public func TakeDisplaySend(d: (Display + Send)&) -> int32 { return d.Show(); }
            public func BadSelf(x: (HasSelf + Send)&) -> () {}
            public func BadStatic(x: (HasStatic + Send)&) -> () {}
            public func BadGeneric(x: (HasGenericMethod + Send)&) -> () {}
            public func BadSized(x: (SizedTrait + Send)&) -> () {}
            public func BadContradiction(x: (Display + !Display)&) -> () {}
            public func BadNonTraitPrim(x: (Plain + Send)&) -> () {}
            public func BadNonTraitBound(x: (Display + Plain)&) -> () {}

            public func CallBad(h: RawHandle&) -> ()
            {
                TakeDisplaySend(h);
            }
            """);

        Assert.True(comp.Diagnostics.Count(d => d.Code == "MH0636") >= 4,
            string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0632");
        Assert.True(comp.Diagnostics.Count(d => d.Code == "MH0631") >= 2,
            string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.True(comp.Diagnostics.Any(d => d.Code == "MH2004"),
            string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Projections_RecursiveAndCyclicAssociatedTypes_TerminateCleanly()
    {
        var comp = Compile("""
            public unsealed trait A
            {
                alias Item;
            }

            public struct Chain : A
            {
                alias A.Item = int32;
            }

            public struct Wrap : A
            {
                alias A.Item = Chain.Item;
            }

            public struct Cycle1 : A
            {
                alias A.Item = Cycle2.Item;
            }

            public struct Cycle2 : A
            {
                alias A.Item = Cycle1.Item;
            }

            public func UseWrap(x: Wrap.Item) -> int32 { return x; }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void WhereTypeEquality_IsSyntax_BodyAssumption_AndCallSiteValidation()
    {
        var compOk = Compile("""
            public unsealed trait Iter
            {
                alias Item;
                func Peek(this&) -> self.Item;
            }

            public struct IntIter : Iter
            {
                public v: int32;
                alias Iter.Item = int32;
                func Iter.Peek(this&) -> int32 { return this->v; }
            }

            public struct IntIter2 : Iter
            {
                public v: int32;
                alias Iter.Item = int32;
                func Iter.Peek(this&) -> int32 { return this->v; }
            }

            public struct BoolIter : Iter
            {
                public b: bool;
                alias Iter.Item = bool;
                func Iter.Peek(this&) -> bool { return this->b; }
            }

            public func SameItem<A, B>(a: A&, _b: B&) -> B.Item
                where A : Iter
                where B : Iter
                where A.Item is B.Item
            {
                return a.Peek();
            }

            public func OrderIndependent<A, B>(a: A&, _b: B&) -> B.Item
                where A.Item is B.Item
                where A : Iter
                where B : Iter
            {
                return a.Peek();
            }

            public func Test(a: IntIter&, b: IntIter2&) -> int32
            {
                let _x = SameItem::<IntIter, IntIter2>(a, b);
                return OrderIndependent::<IntIter, IntIter2>(a, b);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public unsealed trait Iter
            {
                alias Item;
                func Peek(this&) -> self.Item;
            }

            public struct IntIter : Iter
            {
                public v: int32;
                alias Iter.Item = int32;
                func Iter.Peek(this&) -> int32 { return this->v; }
            }

            public struct BoolIter : Iter
            {
                public b: bool;
                alias Iter.Item = bool;
                func Iter.Peek(this&) -> bool { return this->b; }
            }

            public func SameItem<A, B>(a: A&, _b: B&) -> B.Item
                where A : Iter
                where B : Iter
                where A.Item is B.Item
            {
                return a.Peek();
            }

            public func Bad(a: IntIter&, b: BoolIter&) -> bool
            {
                return SameItem::<IntIter, BoolIter>(a, b);
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0637");
    }

    [Fact]
    public void TraitObject_AssociatedTypeBindings_AndUpcasting()
    {
        var compOk = Compile("""
            public auto trait Send;
            public unsealed trait Iter
            {
                alias Item;
                func Peek(this&) -> self.Item;
            }

            public unsealed trait SubIter : Iter
            {
                func Tag(this&) -> int32;
            }

            public struct IntIter : Iter, SubIter
            {
                public v: int32;
                alias Iter.Item = int32;
                func Iter.Peek(this&) -> int32 { return this->v; }
                func SubIter.Tag(this&) -> int32 { return this->v; }
            }

            public func TakeIntIter(it: Iter<Item = int32>&) -> int32 { return it.Peek(); }
            public func TakeSendIntIter(it: (Iter<Item = int32> + Send)&) -> int32 { return it.Peek(); }

            public func Test(i: IntIter&, s: SubIter<Item = int32>&) -> int32
            {
                let _a = TakeIntIter(i);
                let _b = TakeIntIter(s);
                return TakeSendIntIter(i);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public unsealed trait Iter
            {
                alias Item;
                func Peek(this&) -> self.Item;
            }

            public unsealed trait SubIter : Iter
            {
                func Tag(this&) -> int32;
            }

            public struct BoolIter : Iter
            {
                public b: bool;
                alias Iter.Item = bool;
                func Iter.Peek(this&) -> bool { return this->b; }
            }

            public struct Plain { public x: int32; }

            public func TakeIntIter(it: Iter<Item = int32>&) -> int32 { return it.Peek(); }
            public func BadStructBinding(_p: Plain<Item = int32>&) -> () {}
            public func BadUnknownAssoc(_it: Iter<Nope = int32>&) -> () {}

            public func BadCalls(b: BoolIter&, sb: SubIter<Item = bool>&) -> ()
            {
                let _a = TakeIntIter(b);
                let _b = TakeIntIter(sb);
            }
            """);

        Assert.True(compBad.Diagnostics.Count(d => d.Code == "MH2004") >= 2,
            string.Join("\n", compBad.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0631");
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0618");
    }
}

