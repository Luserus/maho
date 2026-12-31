namespace Maho.Tests;

public sealed class ForLoopAndIteratorTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute IntrinsicProperty(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }
        [IntrinsicType("Int32")]
        public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>; }
        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64<v: int>; }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }
        [IntrinsicType("Bool")]
        public struct bool;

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

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        public struct SliceIterator<T, D : int = 1> : Iterator<T>
        {
            public data: T[]&;
            public index: nuint;

            func Iterator.Next(this mut&) -> T
            {
                return (*this->data)[this->index];
            }
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1> : Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicProperty("Slice.Length")]
            public Length: nuint { get; }

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this, index = 0 };
            }
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
            [IntrinsicFunction("Str.<s>")]
            public literal s<v: str> -> Str&'static;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed
        {
            addr: nuint;
            metadata: Metadata<T>;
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

        public unsealed noninherit trait New<TReturn, TArgs...>
        {
            [OperatorFunction("New")]
            func New(args: TArgs...) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this mut&, params: TParams...) -> ();
        }

        public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
        {
            [IntrinsicFunction("Struct.New()")]
            func New.New() -> T;

            [IntrinsicFunction("Struct.DefaultInit()")]
            func Constructor.Init(this mut&) -> ();
        }

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1> : Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicFunction("Array.AsSlice()")]
            public func AsSlice(this&) -> T[]&;

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this->AsSlice(), index = 0 };
            }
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


        public trait Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> (T...);
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : Deconstruct<T...>
        {
            [IntrinsicFunction("Tuple.Deconstruct()")]
            func Deconstruct.Deconstruct(this&) -> (T...);
        }

        public trait Iterable<TItem, TIterator>
        {
            [OperatorFunction("Iterable")]
            func Iterate(this&) -> TIterator;
        }

        public trait Iterator<TItem>
        {
            [OperatorFunction("Iterator")]
            func Next(this mut&) -> TItem;
        }
        """;

    [Fact]
    public void ForLoop_DeclaringVariable_FixedArray_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let arr = [1, 2, 3];
                for ( let x in arr)
                {
                    let val: int32 = x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void ForLoop_ReusingExistingVariable_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let arr = [1, 2, 3];
                let mut x: int32 = 0;
                for (x in arr)
                {
                    let val: int32 = x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void ForLoop_CustomIterable_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct MyIter : Iterator<int32>
            {
                public current: int32;

                func Iterator.Next(this mut&) -> int32
                {
                    return this->current;
                }
            }

            public struct MyCollection : Iterable<int32, MyIter>
            {
                func Iterable.Iterate(this&) -> MyIter
                {
                    let iter: MyIter = default;
                    return iter;
                }
            }

            public func Test(col: MyCollection) -> ()
            {
                for ( let item in col)
                {
                    let val: int32 = item;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void ForLoop_TupleDestructuringInHeader_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let pairs = [(1, 10), (2, 20)];
                for ( let (k, v) in pairs)
                {
                    let key: int32 = k;
                    let val: int32 = v;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void ForLoop_NonIterableType_ReportsMH0571()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct NotIterable
            {
                public val: int32;
            }

            public func Test(col: NotIterable) -> ()
            {
                for ( let x in col)
                {
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0571");
    }

    [Fact]
    public void Generator_YieldInIteratorFunction_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct SimpleGen : Iterator<int32>
            {
                func Iterator.Next(this mut&) -> int32
                {
                    return 0;
                }
            }

            public func Generate() -> SimpleGen
            {
                yield 1;
                yield 2;
                yield break;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void Generator_YieldInNonIteratorFunction_ReportsMH0572()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                yield 1;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0572");
    }

    [Fact]
    public void Generator_YieldTypeMismatch_ReportsMH0573()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct SimpleGen : Iterator<int32>
            {
                func Iterator.Next(this mut&) -> int32
                {
                    return 0;
                }
            }

            public func Generate(s: Str&) -> SimpleGen
            {
                yield s;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0573");
    }
}
