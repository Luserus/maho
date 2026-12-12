using Maho.Resolution;
using Maho.Resolution.Layout;

namespace Maho.Tests;

public sealed class MultipleSharedBaseTests
{
    private const string Prelude = """
        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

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
        public struct Metadata<T> where T : Layout;

        public interface Deref<T> where T : Layout
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> T&;
        }

        public interface Arrow<T> where T : Layout
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> T&;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : ValType, Arrow<T>, Deref<T> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : ValType, Arrow<T>, Deref<T> where T : Layout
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

        public interface AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public interface AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        [IntrinsicType("ValueType")]
        public unsealed struct ValType : AddressOf<(derive ValType)&>, AddressOfMut<(derive ValType) mut&>
        {
            [IntrinsicFunction("ValueType.AddressOf()")]
            func AddressOf.AddressOf(this&) -> ValType&;

            [IntrinsicFunction("ValueType.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> ValType mut&;
        }

        [IntrinsicType("Struct")]
        public unsealed struct Struct : ValType;

        public interface Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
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

        var derivedHandle = ResolutionContext.GetHandle(derivedSym);
        var rootAHandle = ResolutionContext.GetHandle(compilation.Context.TypeSymbols.First(t => t.Name.Text == "RootA"));

        Assert.True(TypeContiguityAnalyzer.IsBaseContiguous(derivedHandle, rootAHandle, compilation.Context));
    }

    [Fact]
    public void TwoSharedRoots_RequiresInitializingBothInConstructor()
    {
        var source = Prelude + """
            public closed struct RootA
            {
                public a: Int32;
                public func Construct(val: Int32) { a = val; }
            }

            public closed struct RootB
            {
                public b: Int32;
                public func Construct(val: Int32) { b = val; }
            }

            public closed struct M1 : RootA, RootB;
            public closed struct M2 : RootA;

            public struct Derived : M1, M2
            {
                public func Construct(a: Int32, b: Int32) : RootA(a), RootB(b)
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}

