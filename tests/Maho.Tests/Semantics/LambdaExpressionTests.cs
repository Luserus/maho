using Maho.Syntax;

namespace Maho.Tests;

public sealed class LambdaExpressionTests
{
    private const string StdPrelude = """
        [IntrinsicType("Layout")] public interface Layout;
        [IntrinsicType("Sized")] public interface Sized : Layout;
        [IntrinsicType("Unsized")] public interface Unsized : Layout;

        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute IntrinsicFunction(signature: Str&);

        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("UInt8")] public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(v: int); }
        [IntrinsicType("Int8")] public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(v: int); }
        [IntrinsicType("Int64")] public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(v: int); }
        [IntrinsicType("NUInt")] public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu(v: int); }
        [IntrinsicType("Int32")] public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(v: int); }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        [IntrinsicType("Reference")]
        public struct Reference<T> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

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

        public interface Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, args: TParams) -> TReturn;
        }

        public interface CallableMut<TReturn, TParams...>
        {
            [OperatorFunction("CallableMut")]
            func Invoke(this mut&, args: TParams) -> TReturn;
        }

        public interface CallableOnce<TReturn, TParams...>
        {
            [OperatorFunction("CallableOnce")]
            func Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }
        """;

    [Fact]
    public void Parse_LambdaExpressions_VariousForms_ParseCorrectly()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public func Test() -> ()
            {
                let l1 = x => x;
                let l2 = (x, y) => x;
                let l3 = (a: int, b: int) -> int => a;
                let l4 = (a: int) => { return a; };
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);
        var funcDecl = Assert.IsType<TopLevelFunctionDeclaration>(Assert.Single(root.Members));
        var body = Assert.IsType<FunctionBlockBody>(funcDecl.Function.Body);
        Assert.Equal(4, body.Locals.Count);

        var s1 = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[0]);
        var lambda1 = Assert.IsType<LambdaExpression>(s1.Declaration.Declarator.Initializer!.Initializer);
        Assert.Single(lambda1.Parameters);

        var s2 = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[1]);
        var lambda2 = Assert.IsType<LambdaExpression>(s2.Declaration.Declarator.Initializer!.Initializer);
        Assert.Equal(2, lambda2.Parameters.Count);

        var s3 = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[2]);
        var lambda3 = Assert.IsType<LambdaExpression>(s3.Declaration.Declarator.Initializer!.Initializer);
        Assert.NotNull(lambda3.ReturnType);

        var s4 = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[3]);
        var lambda4 = Assert.IsType<LambdaExpression>(s4.Declaration.Declarator.Initializer!.Initializer);
        Assert.IsType<BlockExpression>(lambda4.Body);
    }

    [Fact]
    public void Lambda_NonCapturing_InfersFunctionType()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let f: func(int32) -> int32 = x => x;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Lambda_Capturing_SynthesizesClosureStruct()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test(captured: int32) -> int32
                {
                    let d = (x: int32) => captured;
                    return d(5);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Contains(compilation.Context!.TypeSymbols, t => t.Name.Text.StartsWith("__Closure_"));
    }

    [Fact]
    public void Lambda_BlockBody_WithExplicitReturn_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let f: func(int32) -> int32 = (x: int32) -> int32 => {
                        let y: int32 = x;
                        return y;
                    };
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Lambda_BlockBody_TrailingExpressionWithoutReturn_ReportsError()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let f: func(int32) -> int32 = (x: int32) -> int32 => {
                        let y: int32 = x;
                        y
                    };
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code is "MH2016" or "MH0120" or "MH0126");
    }
}
