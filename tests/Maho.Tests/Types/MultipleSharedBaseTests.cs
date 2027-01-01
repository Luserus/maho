using Maho.Resolution;
using Maho.Resolution.Layout;

namespace Maho.Tests;

public sealed class MultipleSharedBaseTests
{
    private const string Prelude = """
        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("UInt8")]
        public struct uint8;
        [IntrinsicType("Int8")]
        public struct int8;
        [IntrinsicType("Int32")]
        public struct Int32;
        [IntrinsicType("NUInt")]
        public struct nuint;

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this out&, params: TParams...) -> ();
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("OutReference")]
        public struct OutReference<T> : Arrow<T out&>, Deref<T out&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("OutReference.Deref()")]
            func Deref.Deref(this&) -> T out&;

            [IntrinsicFunction("OutReference.Arrow()")]
            func Arrow.Arrow(this&) -> T out&;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            addr: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Pointer.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Pointer.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
        }

        public trait AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public trait AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        [IntrinsicType("Struct")]
        public unsealed struct Struct : AddressOf<self&>, AddressOfMut<self mut&>
        {
            [IntrinsicFunction("Struct.AddressOf()")]
            func AddressOf.AddressOf(this&) -> self&;

            [IntrinsicFunction("Struct.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> self mut&;
        }

        public trait Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : Callable<TReturn, TParams...>
        {
            codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
        }
        """;

    [Fact]
    public void TwoSharedRoots_DeduplicatedInC3AndLayout()
    {
        var source = Prelude + """
            public closed struct RootA
            {
                public a: Int32;
            }

            public closed struct RootB
            {
                public b: Int32;
            }

            public closed struct M1 : RootA, RootB
            {
                public m1: Int32;
            }

            public closed struct M2 : RootA
            {
                public m2: Int32;
            }

            public closed struct M3 : RootB
            {
                public m3: Int32;
            }

            public struct Derived : M1, M2, M3
            {
                public d: Int32;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var derivedSym = compilation.Context.TypeSymbols.First(t => t.Name.Text == "Derived");
        var baseNames = derivedSym.LinearizedBases
            .Skip(1)
            .Select(bh => compilation.Context.GetTypeSymbol(bh)?.Name.Text)
            .Where(n => n is not null)
            .ToList();

        // RootA and RootB must each appear exactly once
        Assert.Single(baseNames, n => n == "RootA");
        Assert.Single(baseNames, n => n == "RootB");
        Assert.Single(baseNames, n => n == "M1");
        Assert.Single(baseNames, n => n == "M2");
        Assert.Single(baseNames, n => n == "M3");

        var derivedHandle = ResolutionContext.FindHandleInScope(derivedSym);
        var rootAHandle = ResolutionContext.FindHandleInScope(compilation.Context.TypeSymbols.First(t => t.Name.Text == "RootA"));

        Assert.True(TypeContiguityAnalyzer.IsBaseContiguous(derivedHandle, rootAHandle, compilation.Context));
    }

    [Fact]
    public void TwoSharedRoots_RequiresInitializingBothInConstructor()
    {
        var source = Prelude + """
            public closed struct RootA : Constructor<Int32>
            {
                public a: Int32;
                func Constructor.Init(this out&, val: Int32) -> () { this->a = val; }
            }

            public closed struct RootB : Constructor<Int32>
            {
                public b: Int32;
                func Constructor.Init(this out&, val: Int32) -> () { this->b = val; }
            }

            public closed struct M1 : RootA, RootB;
            public closed struct M2 : RootA;

            public struct Derived : M1, M2, Constructor<Int32, Int32>
            {
                func Constructor.Init(this out&, a: Int32, b: Int32) -> () : RootA(a), RootB(b)
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}

