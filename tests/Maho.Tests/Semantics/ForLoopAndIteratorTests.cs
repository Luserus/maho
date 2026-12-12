namespace Maho.Tests;

public sealed class ForLoopAndIteratorTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute IntrinsicProperty(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(v: int); }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(v: int); }
        [IntrinsicType("Int32")]
        public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(v: int); }
        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(v: int); }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu(v: int); }
        [IntrinsicType("Bool")]
        public struct bool;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        public interface Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        public interface Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : ValType, Arrow<T&>, Deref<T&> where T : Layout
        {
            public raw: nuint;
            public metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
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
            public literal s(v: str) -> Str&'static;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : ValType where T : Layout
        {
            addr: nuint;
            metadata: Metadata<T>;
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

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1> : ValType, Iterable<T, SliceIterator<T, D>>
        {
            [IntrinsicFunction("Array.AsSlice()")]
            public func AsSlice(this&) -> T[]&;

            func Iterable.Iterate(this&) -> SliceIterator<T, D>
            {
                return new SliceIterator<T, D> { data = this->AsSlice(), index = 0 };
            }
        }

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


        public interface Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> (T...);
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : ValType, Deconstruct<T...>
        {
            [IntrinsicFunction("Tuple.Deconstruct()")]
            func Deconstruct.Deconstruct(this&) -> (T...);
        }

        public interface Iterable<TItem, TIterator>
        {
            [OperatorFunction("Iterable")]
            func Iterate(this&) -> TIterator;
        }

        public interface Iterator<TItem>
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
