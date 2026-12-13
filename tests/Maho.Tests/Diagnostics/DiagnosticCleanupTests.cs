using Maho.Diagnostics;

namespace Maho.Tests;

public sealed class DiagnosticCleanupTests
{
    private const string StdPrelude = """
        namespace Std
        {
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;

            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);

            [IntrinsicType("UInt8")] public struct UInt8;
            [IntrinsicType("Int8")] public struct Int8;
            [IntrinsicType("Int16")] public struct Int16;
            [IntrinsicType("Int32")] public struct Int32;
            [IntrinsicType("Int64")] public struct Int64;
            [IntrinsicType("NUInt")] public struct NUInt;
            [IntrinsicType("Bool")] public struct Bool;

            [IntrinsicType("Slice")]
            public struct Slice<T, D : int = 1>;

            [IntrinsicType("Metadata")]
            public struct Metadata<T> where T : Layout;

            [IntrinsicType("Reference")]
            public struct Reference<T> where T : Layout { raw: NUInt; metadata: Metadata<T>; }

            [IntrinsicType("Str")]
            public struct Str { data: UInt8[]; }

            [IntrinsicType("Pointer")]
            public struct Pointer<T> where T : Layout { addr: NUInt; metadata: Metadata<T>; }

            [IntrinsicType("ValueType")] public struct ValType;
            [IntrinsicType("Struct")] public struct Struct : ValType;
            [IntrinsicType("Enum")] public struct Enum : ValType;
            [IntrinsicType("Tuple")] public struct Tuple<T...> : ValType;

            public interface Callable<TReturn, TParams...>
            {
                [OperatorFunction("Callable")]
                func Invoke(this&, args: TParams) -> TReturn;
            }

            [IntrinsicType("Function")]
            public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
            {
                codeAddress: NUInt;
                [IntrinsicFunction("Function.Invoke(TParams...)")]
                func Callable.Invoke(this&, args: TParams) -> TReturn;
            }
        }
        """;

    [Fact]
    public void TypeMismatch_MainMessageHasFullyQualifiedType_LabelHasImportedOrDeclaredType()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;

            public func Test() -> ()
            {
                let x: Int32;
                let y: Int64 = x;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2003");
        Assert.Contains("cannot assign expression of type 'Std.Int32' to variable of type 'Std.Int64'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("Int32", primary.Message);
    }

    [Fact]
    public void TypeMismatch_AliasedType_LabelShowsAliasName_MainMessageShowsQualifiedType()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;
            alias MyInt = Std.Int32;
            alias MyLong = Std.Int64;

            public func Test() -> ()
            {
                let x: MyInt;
                let y: MyLong = x;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2003");
        Assert.Contains("cannot assign expression of type 'Std.Int32' to variable of type 'Std.Int64'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("MyInt", primary.Message);
    }

    [Fact]
    public void MemberNotFound_OnFunctionPointer_ShowsFunctionPointerInLabel_FullyQualifiedInMain()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;

            public func Test(fp: func(Int32) -> Int64) -> ()
            {
                fp.NonExistent;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2014");
        Assert.Contains("type 'Std.Function<Int64, Int32>' does not contain a definition for 'NonExistent'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("'NonExistent' not found on 'func(Int32) -> Int64'", primary.Message);
    }

    [Fact]
    public void MemberNotFound_OnDirectFunction_ShowsFunctionSyntaxInLabel_FullyQualifiedInMain()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;

            public func TargetFn(a: Int32) -> Int64
            {
                let res: Int64;
                return res;
            }

            public func Test() -> ()
            {
                TargetFn.NonExistent;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2014");
        Assert.Contains("type 'Std.Function<Int64, Int32>' does not contain a definition for 'NonExistent'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("'NonExistent' not found on 'func(Int32) -> Int64'", primary.Message);
    }

    [Fact]
    public void MemberNotFound_OnGenericStructSyntax_ShowsGenericStructInLabel_FullyQualifiedInMain()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;

            public func Test(f: Function<Int64, Int32>) -> ()
            {
                f.NonExistent;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2014");
        Assert.Contains("type 'Std.Function<Int64, Int32>' does not contain a definition for 'NonExistent'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("'NonExistent' not found on 'Function<Int64, Int32>'", primary.Message);
    }

    [Fact]
    public void CustomNamespace_IntrinsicFunction_QualifiesToCustomNamespace()
    {
        var compilation = Compilation.FromSource("""
            namespace TestLib
            {
                [IntrinsicType("Layout")] public interface Layout;
                [IntrinsicType("Sized")] public interface Sized : Layout;
                [IntrinsicType("Unsized")] public interface Unsized : Layout;

                intrinsic attribute IntrinsicType(name: Str&);
                intrinsic attribute IntrinsicFunction(signature: Str&);
                intrinsic attribute OperatorFunction(name: Str&);

                [IntrinsicType("UInt8")] public struct MyUInt8;
                [IntrinsicType("Int8")] public struct MyInt8;
                [IntrinsicType("NUInt")] public struct MyNUInt;
                [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
                [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
                [IntrinsicType("Reference")] public struct Reference<T> where T : Layout { raw: MyNUInt; metadata: Metadata<T>; }
                [IntrinsicType("Str")] public struct Str { data: MyUInt8[]; }
                [IntrinsicType("Pointer")] public struct Pointer<T> where T : Layout { addr: MyNUInt; metadata: Metadata<T>; }
                [IntrinsicType("ValueType")] public struct ValType;

                [IntrinsicType("Int32")] public struct MyInt32;
                public struct MyUnit;

                public interface Callable<TReturn, TParams...>
                {
                    [OperatorFunction("Callable")]
                    func Invoke(this&, args: TParams) -> TReturn;
                }

                [IntrinsicType("Function")]
                public struct MyFunction<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
                {
                    codeAddress: MyNUInt;
                    [IntrinsicFunction("MyFunction.Invoke(TParams...)")]
                    func Callable.Invoke(this&, args: TParams) -> TReturn;
                }
            }

            using TestLib;

            public struct Host
            {
                public func Test(fn: func(MyInt32) -> MyUnit) -> MyUnit
                {
                    fn.NonExistent;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2014");
        Assert.Contains("type 'TestLib.MyFunction<MyUnit, MyInt32>' does not contain a definition for 'NonExistent'", diag.Message);
        var primary = diag.Labels.First(l => l.Style == DiagnosticLabelStyle.Primary);
        Assert.Equal("'NonExistent' not found on 'func(MyInt32) -> MyUnit'", primary.Message);
    }

    [Fact]
    public void BinaryOperatorMismatch_SuggestsOperatorFunctionHelp()
    {
        var compilation = Compilation.FromSource(StdPrelude + """
            using Std;

            public struct CustomPoint;

            public func Test() -> ()
            {
                let a: CustomPoint;
                let b: CustomPoint;
                let c = a + b;
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH2001");
        Assert.NotEmpty(diag.HelpMessages);
        Assert.Contains("implement an operator interface marked with [OperatorFunction(\"Addition\")]", diag.HelpMessages[0].Message);
    }
}
