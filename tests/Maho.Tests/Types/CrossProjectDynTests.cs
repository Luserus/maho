namespace Maho.Tests;

public sealed class CrossProjectDynTests
{
    private const string LibPrelude = """
        namespace Lib;

        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8;
        [IntrinsicType("Int8")]
        public struct int8;
        [IntrinsicType("Int32")]
        public struct Int32;
        [IntrinsicType("NUInt")]
        public struct nuint;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        [IntrinsicType("Reference")]
        public struct Reference<T> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : Layout
        {
            addr: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
        }

        [IntrinsicType("ValueType")]
        public struct ValType;

        [IntrinsicType("Struct")]
        public struct Struct : ValType;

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

        public closed struct Base
        {
            public id: Int32;
        }

        public unsealed struct MiddleA : Base
        {
            public a: Int32;
        }

        public unsealed struct MiddleB : Base
        {
            public b: Int32;
        }
        """;

    [Fact]
    public void ExternalProject_ExtendingDiamondBases_LinearizesAndEnforcesContiguity()
    {
        var libCompilation = Compilation.FromSource(LibPrelude, "Lib.mh");
        Assert.False(libCompilation.HasErrors, string.Join("\n", libCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var appSource = """
            namespace App;
            using Lib;

            public struct Derived : MiddleA, MiddleB
            {
                public d: Int32;
            }

            public func TestContiguous(d: Derived&) -> MiddleA&
            {
                let refA: MiddleA& = d;
                return refA;
            }

            public func TestDynSplit(d: Derived&) -> dyn MiddleB&
            {
                let refB: dyn MiddleB& = d;
                return refB;
            }
            """;

        var appCompilation = Compilation.FromSource(
            appSource,
            "App.mh",
            referencedCompilations: [libCompilation]);

        Assert.False(appCompilation.HasErrors, string.Join("\n", appCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var derivedSym = appCompilation.Context.TypeSymbols.First(t => t.Name.Text == "Derived");
        var baseNames = derivedSym.LinearizedBases
            .Skip(1)
            .Select(bh => appCompilation.Context.GetTypeSymbol(bh)?.Name.Text)
            .Where(n => n is not null)
            .ToList();

        Assert.Equal("MiddleA", baseNames[0]);
        Assert.Equal("MiddleB", baseNames[1]);
        Assert.Equal("Base", baseNames[2]);

        Assert.Equal("MiddleA", baseNames[0]);
        Assert.Equal("MiddleB", baseNames[1]);
        Assert.Equal("Base", baseNames[2]);
    }

    [Fact]
    public void ExternalProject_ThinReferenceToSplitBase_EmitsMH0555()
    {
        var libCompilation = Compilation.FromSource(LibPrelude, "Lib.mh");
        Assert.False(libCompilation.HasErrors);

        var appSource = """
            namespace App;
            using Lib;

            public struct Derived : MiddleA, MiddleB
            {
                public d: Int32;
            }

            public func TestThinSplit(d: Derived&) -> ()
            {
                let refB: MiddleB& = d;
            }
            """;

        var appCompilation = Compilation.FromSource(
            appSource,
            "App.mh",
            referencedCompilations: [libCompilation]);

        Assert.True(appCompilation.HasErrors);
        Assert.Contains(appCompilation.Diagnostics, d => d.Code == "MH0555" && d.Message.Contains("MiddleB"));
    }
}
