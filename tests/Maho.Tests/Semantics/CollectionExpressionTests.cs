using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class CollectionExpressionTests
{
    private const string Prelude = """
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

        [IntrinsicType("Reference")]
        public struct Reference<T> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
            [IntrinsicFunction("Str.<s>")]
            public literal s(v: str) -> Str&'static;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : Layout
        {
            addr: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("ValueType")]
        public struct ValType;

        [IntrinsicType("Struct")]
        public struct Struct : ValType;

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1> : ValType;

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
    public void CollectionExpression_Unconstrained_InfersFixedArray()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let arr = [1, 2, 3];
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        var local = Assert.Single(fn.LocalVariables);
        Assert.Equal(TypeRefKind.Array, local.Type.Kind);
        Assert.NotNull(local.Type.SpecialType);
        var arrSem = Assert.IsType<ArraySemanticType>(local.Type.SpecialType);
        var lit = Assert.IsType<LiteralExpression>(arrSem.Size);
        Assert.Equal("3", lit.Literal.Value);
    }

    [Fact]
    public void CollectionExpression_MissingArrayIntrinsic_ReportsDiagnostic()
    {
        const string PreludeWithoutArray = """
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
            public struct int32;
            [IntrinsicType("NUInt")]
            public struct nuint;
            [IntrinsicType("Bool")]
            public struct bool;

            [IntrinsicType("Metadata")]
            public struct Metadata<T> where T : Layout;

            [IntrinsicType("Reference")]
            public struct Reference<T> where T : Layout
            {
                raw: nuint;
                metadata: Metadata<T>;
            }

            [IntrinsicType("Slice")]
            public struct Slice<T, D : int = 1>;

            [IntrinsicType("Str")]
            public struct Str
            {
                data: uint8[];
            }

            [IntrinsicType("Pointer")]
            public struct Pointer<T> where T : Layout
            {
                addr: nuint;
                metadata: Metadata<T>;
            }

            [IntrinsicType("ValueType")]
            public struct ValType;

            [IntrinsicType("Struct")]
            public struct Struct : ValType;
            """;

        var compilation = Compilation.FromSource(PreludeWithoutArray + """
            public func Test() -> ()
            {
                let arr = [1, 2, 3];
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0021");
    }

    [Fact]
    public void CollectionExpression_CallableFixedArray_InvokesCallable()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct CustomFixedArray : Callable<int32>
            {
                func Callable.Invoke(this&) -> int32
                {
                    return 42;
                }
            }

            public func Test() -> int32
            {
                let c: CustomFixedArray;
                let res: int32 = c();
                return res;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void CollectionExpression_MultiTerm_UntypedInfersFixedArrayOfTuples()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let map = [1 : 2, 3 : 4];
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        var local = Assert.Single(fn.LocalVariables);
        Assert.Equal(TypeRefKind.Array, local.Type.Kind);
        var arrSem = Assert.IsType<ArraySemanticType>(local.Type.SpecialType);
        Assert.Equal(TypeRefKind.Tuple, arrSem.ElementType.Kind);
        var tupleSem = Assert.IsType<TupleSemanticType>(arrSem.ElementType.SpecialType);
        Assert.Equal(2, tupleSem.Elements.Count);
    }

    [Fact]
    public void CollectionExpression_FourTerms_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let quads = [1 : 2 : 3 : 4, 5 : 6 : 7 : 8];
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        var local = Assert.Single(fn.LocalVariables);
        var arrSem = Assert.IsType<ArraySemanticType>(local.Type.SpecialType);
        var tupleSem = Assert.IsType<TupleSemanticType>(arrSem.ElementType.SpecialType);
        Assert.Equal(4, tupleSem.Elements.Count);
    }

    [Fact]
    public void CollectionExpression_InconsistentTermCount_ReportsMH0568()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let bad = [1 : 2, 3];
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0568");
    }

    [Fact]
    public void CollectionExpression_TargetTypedContract_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public interface Collection<TKey, TValue>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, key: TKey, value: TValue) -> ();
            }

            public struct MyMap : Collection<int32, int64>
            {
                public func Add(this mut&, key: int32, value: int64) -> () {}
            }

            public func Test() -> ()
            {
                let m: MyMap = [1 : 100, 2 : 200];
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CollectionExpression_MissingCollectionContract_ReportsMH0570()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public interface Collection<T>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, item: T) -> ();
            }

            public struct NotACollection;

            public func Test() -> ()
            {
                let c: NotACollection = [1, 2, 3];
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0570");
    }

    [Fact]
    public void CollectionExpression_WithTrailer_WithoutCollectionWith_ReportsMH0569()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public interface Collection<T>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, item: T) -> ();
            }

            public struct MyList : Collection<int32>
            {
                public func Add(this mut&, item: int32) -> () {}
            }

            public func Test() -> ()
            {
                let list: MyList = [1, 2] with(10);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0569");
    }

    [Fact]
    public void CollectionExpression_WithTrailer_WithCollectionWith_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public interface Collection<T>
            {
                [OperatorFunction("CollectionAdd")]
                func Add(this mut&, item: T) -> ();
            }

            public interface CollectionWith<TCount>
            {
                [OperatorFunction("CollectionWith")]
                func With(this mut&, capacity: TCount) -> ();
            }

            public struct MyList : Collection<int32>, CollectionWith<int32>
            {
                public func Add(this mut&, item: int32) -> () {}
                public func With(this mut&, capacity: int32) -> () {}
            }

            public func Test() -> ()
            {
                let list: MyList = [1, 2] with(10);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MultidimensionalSlice_RankAndIndexer_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test(grid: int32[,]&, cube: int32[,,]&) -> int32
            {
                let localGrid: &int32[,] = *grid;
                let x: int32 = localGrid[1, 2];
                return x;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        var localGridVar = Assert.Single(fn.LocalVariables, v => v.Name.Text == "localGrid");
        var gridAlias = Assert.IsType<AliasSemanticType>(localGridVar.Type.SpecialType);
        Assert.Equal(TypeRefKind.Slice, gridAlias.TargetType.Kind);
        var gridSlice = Assert.IsType<SliceSemanticType>(gridAlias.TargetType.SpecialType);
        Assert.Equal(2, gridSlice.Dimension);

        var cubeParam = compilation.Context.GetParameterSymbol(fn.Parameters[1])!;
        var cubeRef = Assert.IsType<ReferenceSemanticType>(cubeParam.Type.SpecialType);
        Assert.Equal(TypeRefKind.Slice, cubeRef.ElementType.Kind);
        var cubeSlice = Assert.IsType<SliceSemanticType>(cubeRef.ElementType.SpecialType);
        Assert.Equal(3, cubeSlice.Dimension);
    }
}
