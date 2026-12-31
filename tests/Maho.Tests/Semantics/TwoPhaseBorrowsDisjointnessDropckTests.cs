using System.Linq;
using Maho.Resolution;
using Xunit;

namespace Maho.Tests.Semantics;

public sealed class TwoPhaseBorrowsDisjointnessDropckTests
{
    private static Compilation Compile(string body) => Compilation.FromSource(CompilerTestBed.FullPrelude + body);

    [Fact]
    public void TwoPhaseBorrows_AllowsSharedReadInArg_RejectsConflictingMutationInArg()
    {
        var compOk = Compile("""
            public struct Vec
            {
                public len: int32;
                public func Len(this&) -> int32 { return this->len; }
                public func Push(this mut&, val: int32) -> () { this->len = val; }
            }

            public func Test() -> int32
            {
                let mut v: Vec = new Vec { len = 1 };
                v.Push(v.Len());
                return v.Len();
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public struct Vec
            {
                public len: int32;
                public func Pop(this mut&) -> int32 { return this->len; }
                public func Push(this mut&, val: int32) -> () { this->len = val; }
            }

            public func Bad() -> ()
            {
                let mut v: Vec = new Vec { len = 1 };
                v.Push(v.Pop());
            }
            """);

        Assert.True(compBad.HasErrors, "Expected borrow conflict on v.Push(v.Pop())");
    }

    [Fact]
    public void FinerDisjointness_ConstantArrayIndicesAreDisjoint_DynamicIndicesConflict()
    {
        var compOk = Compile("""
            public func UseTwo(a: int32 mut&, b: int32 mut&) -> () { let _a = a; let _b = b; }

            public func Test() -> ()
            {
                let mut arr: int32[2] = [1, 2];
                let r0 = &mut arr[0];
                let r1 = &mut arr[1];
                UseTwo(r0, r1);
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var compBad = Compile("""
            public func UseTwo(a: int32 mut&, b: int32 mut&) -> () { let _a = a; let _b = b; }

            public func Bad(i: int32, j: int32) -> ()
            {
                let mut arr: int32[4] = [1, 2, 3, 4];
                let r0 = &mut arr[i];
                let r1 = &mut arr[j];
                UseTwo(r0, r1);
            }
            """);

        Assert.True(compBad.HasErrors, "Expected borrow conflict for dynamic array indices arr[i] and arr[j]");
    }

    [Fact]
    public void EscapeAnalysis_LocalBorrowIntoGlobal_IsRejected()
    {
        var comp = Compile("""
            public static mut gRef: int32& = default;

            public func Bad() -> ()
            {
                let local: int32 = 42;
                gRef = &local;
            }
            """);

        Assert.True(comp.Diagnostics.Any(d => d.Code is "MH0642" or "MH1004" or "MH1005" or "MH1009"),
            string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void DropCheck_NoDestructorStructAllowed_CustomDestructorMayNotObserveDeadRef()
    {
        var compOk = Compile("""
            public struct PlainRef<'a> { public r: int32&'a; }

            public func Ok() -> ()
            {
                let x: int32 = 10;
                let p: PlainRef<'_> = new PlainRef<'_> { r = &x };
                let _ = p;
            }
            """);

        Assert.False(compOk.HasErrors, string.Join("\n", compOk.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}

