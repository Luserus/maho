using Maho.Resolution;

namespace Maho.Tests;

public sealed class OptionalAndPostfixOperatorTests
{
    private const string BasePrelude = """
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
        public struct int32;
        [IntrinsicType("Int64")]
        public struct int64;
        [IntrinsicType("NUInt")]
        public struct nuint;
        [IntrinsicType("Bool")]
        public struct bool;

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

        [IntrinsicType("Enum")]
        public struct Enum : ValType;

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


        public interface Unwrap<TReturn>
        {
            [OperatorFunction("Unwrap")]
            func Unwrap(this&) -> TReturn;
        }

        public interface Try<TReturn, TFail>
        {
            [OperatorFunction("Try")]
            func Try(this&) -> (TReturn | TFail);
        }

        public interface Implicit<TFrom, TTo>
        {
            [OperatorFunction("ImplicitCast")]
            func Implicit(from: TFrom) -> TTo;
        }

        [IntrinsicType("Optional")]
        public enum Optional<T> : Enum, Unwrap<T>, Try<T, Optional<T>>, Implicit<T, Optional<T>>
        {
            Some(value: T),
            None,

            [IntrinsicFunction("Optional.Unwrap")]
            func Unwrap.Unwrap(this&) -> T;

            [IntrinsicFunction("Optional.Try")]
            func Try.Try(this&) -> (T | Optional<T>);

            [IntrinsicFunction("Optional.Implicit")]
            func Implicit.Implicit(from: T) -> Optional<T>;
        }
        """;

    [Fact]
    public void Optional_IntrinsicDiscovery_RegistersSuccessfully()
    {
        var compilation = Compilation.FromSource(BasePrelude);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        Assert.True(compilation.Context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Optional));
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators(OperatorKind.Unwrap, out _));
        Assert.True(compilation.Context.DiscoveredOperators.TryGetOperators(OperatorKind.Try, out _));
    }

    [Fact]
    public void Postfix_Unwrap_Operator_ResolvesPayloadType()
    {
        var compilation = Compilation.FromSource(BasePrelude + """
            public func TestUnwrap(opt: Optional<int32>) -> int32
            {
                let val: int32 = opt!;
                return val;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void Postfix_Try_Operator_UnwrapsPayload_InFunctionReturningOptional()
    {
        var compilation = Compilation.FromSource(BasePrelude + """
            public func TestTry(opt: Optional<int32>) -> Optional<int32>
            {
                let val: int32 = opt?;
                return opt;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void Postfix_Try_Operator_IncompatibleFunctionReturn_ReportsDiagnostic()
    {
        var compilation = Compilation.FromSource(BasePrelude + """
            public func TestTryBad(opt: Optional<int32>) -> int32
            {
                let val: int32 = opt?;
                return val;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code is "MH2005" or "MH2006");
    }

    [Fact]
    public void ImplicitCast_T_To_OptionalT_ViaOperator()
    {
        var compilation = Compilation.FromSource(BasePrelude + """
            public func TestImplicit(x: int32) -> Optional<int32>
            {
                let opt: Optional<int32> = x;
                return opt;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void Postfix_Operator_OnNonSupportingType_ReportsMH2002()
    {
        var compilation = Compilation.FromSource(BasePrelude + """
            public func TestBad(x: int32) -> int32
            {
                let y = x!;
                return x;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2002");
    }
}
