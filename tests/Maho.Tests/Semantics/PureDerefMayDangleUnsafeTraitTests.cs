using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class PureDerefMayDangleUnsafeTraitTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void UnsafeTrait_EnforcesUnsafeOnMarkerAndMethodImplementations()
    {
        var compBad = Compile("""
            public unsealed unsafe trait SecretMarker;

            public unsealed unsafe trait SecretOps
            {
                func DoSecret(this&) -> int32;
            }

            public struct BadMarker : SecretMarker { public x: int32; }

            public struct BadOps : SecretOps
            {
                public x: int32;
                func SecretOps.DoSecret(this&) -> int32 { return this->x; }
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0649" && d.Message.Contains("SecretMarker"));
        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0649" && d.Message.Contains("SecretOps"));

        var compOk = Compile("""
            public unsealed unsafe trait SecretMarker;

            public unsealed unsafe trait SecretOps
            {
                func DoSecret(this&) -> int32;
            }

            public unsafe struct GoodMarker : SecretMarker { public x: int32; }

            public struct GoodOps : SecretOps
            {
                public x: int32;
                unsafe func SecretOps.DoSecret(this&) -> int32 { return this->x; }
            }

            public struct GoodExtMarker { public x: int32; }
            public unsafe extension GoodExtMarker : SecretMarker;

            public struct GoodBaseListMarker : unsafe SecretMarker { public x: int32; }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void PureDeref_AllowsDisjointFieldBorrows_NonPureDerefConflicts()
    {
        const string purePrelude = """
            public unsealed trait ArrowMut<TReturn>
            {
                [OperatorFunction("IndirectMemberAccessMut")]
                func ArrowMut(this mut&) -> TReturn;
            }
            [IntrinsicType("PureDeref")]
            public unsealed unsafe trait PureDeref;

            public struct Pair { public a: int32; public b: int32; }

            public struct PureBox : Arrow<Pair&>, ArrowMut<Pair mut&>, Deref<Pair&>, unsafe PureDeref
            {
                public inner: Pair;
                func Arrow.Arrow(this&) -> Pair& { return &this->inner; }
                func ArrowMut.ArrowMut(this mut&) -> Pair mut& { return &mut this->inner; }
                func Deref.Deref(this&) -> Pair& { return &this->inner; }
            }

            public struct ImpureBox : Arrow<Pair&>, ArrowMut<Pair mut&>, Deref<Pair&>
            {
                public inner: Pair;
                func Arrow.Arrow(this&) -> Pair& { return &this->inner; }
                func ArrowMut.ArrowMut(this mut&) -> Pair mut& { return &mut this->inner; }
                func Deref.Deref(this&) -> Pair& { return &this->inner; }
            }

            public func UseTwo(x: int32 mut&, y: int32 mut&) -> () { let _x = x; let _y = y; }
            """;

        var compOk = Compile(purePrelude + """
            public func TestPure() -> ()
            {
                let mut b: PureBox = new PureBox { inner = new Pair { a = 1, b = 2 } };
                let r1 = &mut b->a;
                let r2 = &mut b->b;
                UseTwo(r1, r2);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile(purePrelude + """
            public func TestImpure() -> ()
            {
                let mut b: ImpureBox = new ImpureBox { inner = new Pair { a = 1, b = 2 } };
                let r1 = &mut b->a;
                let r2 = &mut b->b;
                UseTwo(r1, r2);
            }
            """);

        Assert.True(compBad.HasErrors, "Expected borrow conflict on non-PureDeref ImpureBox disjoint field borrows");
    }

    [Fact]
    public void MayDangle_RequiresUnsafeOnDestructor()
    {
        const string dropPrelude = """
            public attribute MayDangle;
            """;

        var compBad = Compile(dropPrelude + """
            public struct Wrapper : Destructor
            {
                public ptr: int32&;
                [MayDangle]
                func Destructor.Drop(this mut&) -> () { }
            }

            public func Trigger() -> ()
            {
                let x: int32 = 42;
                let w: Wrapper = new Wrapper { ptr = &x };
                let _ = w;
            }
            """);

        Assert.Contains(compBad.Diagnostics, d => d.Code == "MH0641");

        var compOk = Compile(dropPrelude + """
            public struct SafeWrapper : Destructor
            {
                public ptr: int32&;
                [MayDangle]
                unsafe func Destructor.Drop(this mut&) -> () { }
            }

            public func TriggerOk() -> ()
            {
                let x: int32 = 42;
                let w: SafeWrapper = new SafeWrapper { ptr = &x };
                let _ = w;
            }
            """);

        Assert.DoesNotContain(compOk.Diagnostics, d => d.Code == "MH0641");
    }
}
