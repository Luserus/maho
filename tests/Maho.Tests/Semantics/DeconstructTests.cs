namespace Maho.Tests;

public sealed class DeconstructTests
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

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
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

        [IntrinsicType("Struct")]
        public struct Struct;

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
        """;

    [Fact]
    public void TupleDeconstruction_Declaration_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let (a, b) = (10, 20);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        Assert.Equal(2, fn.LocalVariables.Count);
        Assert.Contains(fn.LocalVariables, v => v.Name.Text == "a" && v.Type.Handle.HasValue && compilation.Context.GetSymbol(v.Type.Handle.Value)?.Name.Text == "int32");
        Assert.Contains(fn.LocalVariables, v => v.Name.Text == "b" && v.Type.Handle.HasValue && compilation.Context.GetSymbol(v.Type.Handle.Value)?.Name.Text == "int32");
    }

    [Fact]
    public void CustomType_ImplementingDeconstruct_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct Point : Deconstruct<int32, int32>
            {
                public x: int32;
                public y: int32;

                func Deconstruct.Deconstruct(this&) -> (int32, int32)
                {
                    return (this->x, this->y);
                }
            }

            public func Test(pt: Point) -> ()
            {
                let (px, py) = pt;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        var fn = Assert.Single(compilation.Context!.FunctionSymbols, f => f.Name.Text == "Test");
        Assert.Equal(2, fn.LocalVariables.Count);
        Assert.Contains(fn.LocalVariables, v => v.Name.Text == "px" && v.Type.Handle.HasValue && compilation.Context.GetSymbol(v.Type.Handle.Value)?.Name.Text == "int32");
        Assert.Contains(fn.LocalVariables, v => v.Name.Text == "py" && v.Type.Handle.HasValue && compilation.Context.GetSymbol(v.Type.Handle.Value)?.Name.Text == "int32");
    }

    [Fact]
    public void CustomType_AssignmentDeconstruction_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct Point : Deconstruct<int32, int32>
            {
                public x: int32;
                public y: int32;

                func Deconstruct.Deconstruct(this&) -> (int32, int32)
                {
                    return (this->x, this->y);
                }
            }

            public func Test(pt: Point) -> ()
            {
                let mut px: int32 = 0;
                let mut py: int32 = 0;
                (px, py) = pt;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void TupleDeconstruction_ElementCountMismatch_ReportsMH0530()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                let (a, b, c) = (10, 20);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2010");
    }

    [Fact]
    public void CustomType_DeconstructionMismatch_ReportsMH0530()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct Point : Deconstruct<int32, int32>
            {
                public x: int32;
                public y: int32;

                func Deconstruct.Deconstruct(this&) -> (int32, int32)
                {
                    return (this->x, this->y);
                }
            }

            public func Test(pt: Point) -> ()
            {
                let (a, b, c) = pt;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2010");
    }

    [Fact]
    public void Deconstruction_NonDeconstructableType_ReportsMH0530()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct NonDeconstructable
            {
                public x: int32;
            }

            public func Test(item: NonDeconstructable) -> ()
            {
                let (a, b) = item;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2010");
    }
}
