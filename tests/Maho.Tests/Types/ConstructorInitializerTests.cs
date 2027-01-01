namespace Maho.Tests;

public sealed class ConstructorInitializerTests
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

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("OutReference")]
        public struct OutReference<T> : Arrow<T out&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("OutReference.Arrow()")]
            func Arrow.Arrow(this&) -> T out&;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed
        {
            addr: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Struct")]
        public struct Struct;

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this out&, params: TParams...) -> ();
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
    public void BaseInitializer_OnOrdinaryFunction_EmitsMH0552()
    {
        var source = Prelude + """
            public struct Base;

            public func OrdinaryFunction() -> () : Base()
            {
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0552");
    }

    [Fact]
    public void BaseInitializer_OnOrdinaryMethod_EmitsMH0552()
    {
        var source = Prelude + """
            public struct Base;

            public struct Derived : Base
            {
                public func NormalMethod() -> () : Base()
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0552");
    }

    [Fact]
    public void BaseInitializer_OnConstructor_Succeeds()
    {
        var source = Prelude + """
            public closed struct Base : Constructor<Int32>
            {
                public x: Int32;
                func Constructor.Init(this out&, val: Int32) -> ()
                {
                    this->x = val;
                }
            }

            public struct Derived : Base, Constructor<Int32>
            {
                func Constructor.Init(this out&, v: Int32) -> () : Base(v)
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void BaseInitializer_NonBaseType_EmitsMH0553()
    {
        var source = Prelude + """
            public struct Other;

            public struct Derived : Constructor<>
            {
                func Constructor.Init(this out&) -> () : Other()
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0553");
    }

    [Fact]
    public void BaseInitializer_DuplicateBase_EmitsMH0554()
    {
        var source = Prelude + """
            public closed struct Base;

            public struct Derived : Base, Constructor<>
            {
                func Constructor.Init(this out&) -> () : Base(), Base()
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0554");
    }

    [Fact]
    public void SharedBase_WithoutDefaultConstructor_RequiresExplicitInit_MH0551()
    {
        var source = Prelude + """
            public closed struct Root : Constructor<Int32>
            {
                public id: Int32;
                func Constructor.Init(this out&, i: Int32) -> ()
                {
                    this->id = i;
                }
            }

            public closed struct MiddleA : Root;
            public closed struct MiddleB : Root;

            public struct Derived : MiddleA, MiddleB, Constructor<>
            {
                func Constructor.Init(this out&) -> ()
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0551" && d.Message.Contains("Root"));
    }

    [Fact]
    public void Diamond_MostDerivedExplicitlyInitializesRoot_Succeeds()
    {
        var source = Prelude + """
            public closed struct Root : Constructor<Int32>
            {
                public id: Int32;
                func Constructor.Init(this out&, i: Int32) -> ()
                {
                    this->id = i;
                }
            }

            public closed struct MiddleA : Root;
            public closed struct MiddleB : Root;

            public struct Derived : MiddleA, MiddleB, Constructor<Int32>
            {
                func Constructor.Init(this out&, i: Int32) -> () : Root(i)
                {
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
