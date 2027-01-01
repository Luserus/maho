using System.Linq;
using Xunit;

namespace Maho.Tests;

public sealed class UninitAndOutSemanticsTests
{
    private const string OutExtras = """
        intrinsic attribute AllowUninit;
        intrinsic attribute WhenInitOnly;

        public unsealed trait ImplicitCast<TTarget>
        {
            [OperatorFunction("ImplicitCast")]
            func ImplicitCast(this&) -> TTarget;
        }

        public unsealed trait Addition<TResult, TRight>
        {
            [OperatorFunction("Addition")]
            func Add(this, rhs: TRight) -> TResult;
        }

        public extension int32 : Addition<int32, int32>
        {
            [IntrinsicFunction("Int32.Add(Int32)")]
            func Addition.Add(this, rhs: int32) -> int32;
        }

        public unsealed trait AddressOfOut<TReturn>
        {
            [OperatorFunction("AddressOfOut")]
            func AddressOfOut(this out&) -> TReturn;
        }

        public extension<T> T : AddressOfOut<T out&> where T : ?Sized, !Managed
        {
            [AllowUninit]
            [IntrinsicFunction("Struct.AddressOfOut()")]
            func AddressOfOut.AddressOfOut(this out&) -> T out&;
        }

        [IntrinsicFunction("Memory.Uninit")]
        public unsafeonly func Uninit<TVal>() -> TVal;

        [IntrinsicType("MaybeUninit")]
        public struct MaybeUninit<T> : ImplicitCast<T>, ExplicitCast<T mut*> where T : Struct, Sized
        {
            internal value: T;
            public func Make() -> MaybeUninit<T> { unsafe { return new MaybeUninit<T> { value = Uninit::<T>() }; } }
            [WhenInitOnly] func ImplicitCast.ImplicitCast(this&) -> T { return this.value; }
            public unsafeonly func AssumeInit(this) -> T { return this.value; }
            unsafeonly func ExplicitCast.Cast(this&) -> T mut* { return (&out this.value) as T mut*; }
        }
        """;

    private static Compilation CompileWithOut(string source) =>
        CompilerTestBed.CompileWithPrelude(OutExtras + "\n" + source);

    [Fact]
    public void ConstructorOut_RejectsPreInitRead_AndIncompleteExit()
    {
        var comp = CompileWithOut("""
            public struct Pair : Constructor<int32>
            {
                public a: int32;
                public b: int32;

                func Constructor.Init(this out&, v: int32) -> ()
                {
                    let bad: int32 = this.a;
                    this.a = v;
                    let _keep: int32 = bad;
                }
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH1000");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0650");
    }

    [Fact]
    public void ConstructorOut_AllowsPostInitRead_AndArrowWrites()
    {
        var comp = CompileWithOut("""
            public struct Pair : Constructor<int32, int32>
            {
                public a: int32;
                public b: int32;

                func Constructor.Init(this out&, x: int32, y: int32) -> ()
                {
                    this->a = x;
                    this->b = y;
                    let _sum: int32 = this.Sum();
                }

                public func Sum(this&) -> int32 => this.a + this.b;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void NewOperator_RejectsReturningUninitializedLocal()
    {
        var comp = CompileWithOut("""
            public struct Custom : New<Custom>
            {
                public x: int32;
                func New.New() -> Custom
                {
                    let u: Custom;
                    return u;
                }
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH1000");
    }

    [Fact]
    public void ClassConstructorOut_RequiresExplicitFieldInitialization()
    {
        var bad = CompileWithOut("""
            public class Widget : ManagedConstructor<int32>
            {
                public a: int32;
                public b: int32;
                func ManagedConstructor.Init(out this, x: int32) -> ()
                {
                    this.a = x;
                }
            }
            """);

        Assert.Contains(bad.Diagnostics, d => d.Code == "MH0650");

        var good = CompileWithOut("""
            public class Widget : ManagedConstructor<int32, int32>
            {
                public a: int32;
                public b: int32;
                func ManagedConstructor.Init(out this, x: int32, y: int32) -> ()
                {
                    this.a = x;
                    this.b = y;
                }
            }
            """);

        Assert.False(good.HasErrors, string.Join("\n", good.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void OutParameter_AndInlineOutLet_InitializeCallerPlaces()
    {
        var comp = CompileWithOut("""
            public func Fill(dst: int32 out&) -> ()
            {
                *dst = 42;
            }

            public func FillAlias(dst: out &int32) -> ()
            {
                dst = 99;
            }

            public func Test() -> int32
            {
                let a: int32;
                Fill(&out a);
                Fill(&out let b);
                let mut c: int32 = 1;
                Fill(&out c);
                return a + b + c;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("\n", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void RawPointer_UninitValueStillRejected_OutRefToMutPtrAllowedInUnsafe()
    {
        var badPtrValue = CompileWithOut("""
            public func ReadPtr(p: int32*) -> int32
            {
                unsafe { return *p; }
            }

            public func Bad() -> int32
            {
                let p: int32*;
                return ReadPtr(p);
            }
            """);
        Assert.Contains(badPtrValue.Diagnostics, d => d.Code == "MH1000");

        var goodBridge = CompileWithOut("""
            public func Good() -> int32 mut*
            {
                let x: int32;
                unsafe
                {
                    return (&out x) as int32 mut*;
                }
            }
            """);
        Assert.False(goodBridge.HasErrors, string.Join("\n", goodBridge.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void WhenInitOnly_RejectsUnprovenMaybeUninitReturn()
    {
        var comp = CompileWithOut("""
            public func MakeUninit() -> MaybeUninit<int32> => MaybeUninit::<int32>.Make();

            public func Bad() -> int32
            {
                return MakeUninit();
            }
            """);

        Assert.Contains(comp.Diagnostics, d => d.Code == "MH0651");
    }
}
