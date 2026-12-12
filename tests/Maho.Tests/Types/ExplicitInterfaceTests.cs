using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public class ExplicitInterfaceTests
{
    private const string StandardPrelude = """
        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(v: int); }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu(v: int); }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(v: int); }

        [IntrinsicType("Int32")]
        public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(v: int); }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(v: int); }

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
        intrinsic attribute IntrinsicFunction(signature: Str&);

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

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
        {
            codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
        }
        """;

    [Fact]
    public void CustomVoidType_RecognizedAsVoidReturn_ForOperatorFunctions()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")]
            public interface Layout;
            [IntrinsicType("Sized")]
            public interface Sized : Layout;
            [IntrinsicType("Unsized")]
            public interface Unsized : Layout;

            intrinsic attribute IntrinsicType(name: Str&);

            intrinsic attribute OperatorFunction(name: Str&);

            [IntrinsicType("ValueType")]
            public struct ValType;

            [IntrinsicType("Struct")]
            public struct Struct : ValType;

            [IntrinsicType("NUInt")]
            public struct nuint;

            [IntrinsicType("UInt8")]
            public struct uint8;

            [IntrinsicType("Int8")]
            public struct int8;

            [IntrinsicType("Int64")]
            public struct int64;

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

            // Custom void type name: Unit

            public interface Ctor<T>
            {
                [OperatorFunction("Constructor")]
                func Construct(this&) -> ();
            }

            public interface Dtor<T>
            {
                [OperatorFunction("Destructor")]
                func Destruct(this mut&) -> ();
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        Assert.True(context.DiscoveredOperators.TryGetOperators(OperatorKind.Constructor, out var ctorOps));
        Assert.Single(ctorOps);
        Assert.True(context.DiscoveredOperators.TryGetOperators(OperatorKind.Destructor, out var dtorOps));
        Assert.Single(dtorOps);
    }

    [Fact]
    public void CustomReferenceType_RecognizedAsReferenceReturn_ForDereference()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")]
            public interface Layout;
            [IntrinsicType("Sized")]
            public interface Sized : Layout;
            [IntrinsicType("Unsized")]
            public interface Unsized : Layout;

            intrinsic attribute IntrinsicType(name: Str&);

            intrinsic attribute OperatorFunction(name: Str&);

            [IntrinsicType("ValueType")]
            public struct ValType;

            [IntrinsicType("Struct")]
            public struct Struct : ValType;


            [IntrinsicType("NUInt")]
            public struct nuint;

            [IntrinsicType("UInt8")]
            public struct uint8;

            [IntrinsicType("Int8")]
            public struct int8;

            [IntrinsicType("Int64")]
            public struct int64;

            [IntrinsicType("Slice")]
            public struct Slice<T, D : int = 1>;

            [IntrinsicType("Metadata")]
            public struct Metadata<T> where T : Layout;

            // Custom reference type name: MyRef<T>
            [IntrinsicType("Reference")]
            public struct MyRef<T> where T : Layout
            {
                raw: nuint;
                metadata: Metadata<T>;
            }

            [IntrinsicType("Str")]
            public struct Str
            {
                data: uint8[];
            }

            public interface Deref<TTarget>
            {
                [OperatorFunction("Dereference")]
                func Deref(this&) -> MyRef<TTarget>;
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        Assert.True(context.DiscoveredOperators.TryGetOperators(OperatorKind.Dereference, out var derefOps));
        Assert.Single(derefOps);
    }

    [Fact]
    public void TypeAsExpression_ParsesCorrectly()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Add<T>
            {
                [OperatorFunction("Addition")]
                func Add(this, right: int32) -> int32;
            }

            public struct Int32 : Add<Int32>
            {
                func Add.Add(this, right: int32) -> int32 { return right; }
            }

            public struct Host
            {
                public func Test(a: Int32) -> ()
                {
                    <Int32 as Add<Int32>>.Add(a, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);
        Assert.Equal("Add", memberAccess.Identifier.Value);
        var typeAs = Assert.IsType<TypeAsExpression>(memberAccess.Expression);
        var targetSimple = Assert.IsType<SimpleType>(typeAs.TargetType);
        Assert.Equal("Int32", targetSimple.Name.Value);
    }

    [Fact]
    public void ExplicitInterfaceMethod_InvisibleDirectlyOnType()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Add
            {
                [OperatorFunction("Addition")]
                func Add(this, right: int32) -> int32;
            }

            public struct Int32 : Add
            {
                func Add.Add(this, right: int32) -> int32 { return right; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    // Int32.Add should NOT resolve because Add.Add is interface-scoped!
                    Int32.Add(1, 2);
                }
            }
            """);

        var context = compilation.Context;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);

        // Member access to Int32.Add must not be bound to the interface-scoped method
        Assert.False(context.ResolvedTree.TryGetReference(memberAccess, out _));
    }

    [Fact]
    public void ExplicitInterfaceMethod_ResolvesViaTypeAs()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Add
            {
                [OperatorFunction("Addition")]
                func Add(this, right: int32) -> int32;
            }

            public struct Int32 : Add
            {
                func Add.Add(this, right: int32) -> int32 { return right; }
            }

            public struct Host
            {
                public func Test(a: Int32) -> ()
                {
                    <Int32 as Add>.Add(a, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);

        Assert.True(context.ResolvedTree.TryGetReference(memberAccess, out var boundHandle));
        var boundMethod = Assert.IsAssignableFrom<MethodSymbol>(context.GetSymbol(boundHandle));
        Assert.True(boundMethod.Flags.HasFlag(FunctionFlags.InterfaceScoped));
        Assert.Equal("Add", boundMethod.ExplicitInterfaceName?.Last.Text);
    }

    [Fact]
    public void ExplicitInterfaceMethod_TakesPriorityOverOrdinaryMethod_InTypeAs()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Add
            {
                [OperatorFunction("Addition")]
                func Add(this, right: int32) -> int32;
            }

            public struct Int32 : Add
            {
                // Explicit interface implementation (priority 1)
                func Add.Add(this, right: int32) -> int32 { return right; }

                // Ordinary method with same name (priority 2)
                public func Add(this, right: int32) -> int32 { return right; }
            }

            public struct Host
            {
                public func Test(a: Int32) -> ()
                {
                    <Int32 as Add>.Add(a, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);

        Assert.True(context.ResolvedTree.TryGetReference(memberAccess, out var boundHandle));
        var boundMethod = Assert.IsAssignableFrom<MethodSymbol>(context.GetSymbol(boundHandle));
        // Priority 1 must select the explicit interface implementation!
        Assert.True(boundMethod.Flags.HasFlag(FunctionFlags.InterfaceScoped));
    }

    [Fact]
    public void OrdinaryMethod_FallbackWhenNoExplicitMethod_InTypeAs()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Add
            {
                [OperatorFunction("Addition")]
                func Add(this, right: int32) -> int32;
            }

            public struct Int32 : Add
            {
                // Ordinary method only (no explicit Add.Add)
                public func Add(this, right: int32) -> int32 { return right; }
            }

            public struct Host
            {
                public func Test(a: Int32) -> ()
                {
                    <Int32 as Add>.Add(a, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);

        Assert.True(context.ResolvedTree.TryGetReference(memberAccess, out var boundHandle));
        var boundMethod = Assert.IsAssignableFrom<MethodSymbol>(context.GetSymbol(boundHandle));
        // Priority 2 falls back to ordinary method!
        Assert.False(boundMethod.Flags.HasFlag(FunctionFlags.InterfaceScoped));
    }

    [Fact]
    public void OperatorRegistry_RegistersDiverseOperators_WithCorrectKinds()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Rot<T>
            {
                [OperatorFunction("RotateLeft")]
                func RotL(this, count: int32) -> int32;

                [OperatorFunction("RotateRight")]
                func RotR(this, count: int32) -> int32;
            }

            public interface Mut<T>
            {
                [OperatorFunction("PrefixIncrement")]
                func Inc(this mut&) -> int32;

                [OperatorFunction("AdditionAssignment")]
                func AddAssign(this mut&, rhs: int32) -> ();
            }

            public interface Idx<T, TIdx>
            {
                [OperatorFunction("IndexerGetter")]
                func Get(this&, index: int32) -> int32;

                [OperatorFunction("IndexerSetter")]
                func Set(this mut&, val: int32, index: int32) -> ();
            }

            public interface Cast<TFrom, TTo>
            {
                [OperatorFunction("ImplicitCast")]
                func ToInt64(val: int32) -> int64;
            }
            """);

        Assert.False(compilation.HasErrors);
        var ops = compilation.Context.DiscoveredOperators;

        Assert.True(ops.TryGetOperators(OperatorKind.RotateLeft, out var rotLOps));
        Assert.Single(rotLOps);
        Assert.Equal("RotateLeft", rotLOps[0].FullName);

        Assert.True(ops.TryGetOperators(OperatorKind.RotateRight, out var rotROps));
        Assert.Single(rotROps);

        Assert.True(ops.TryGetOperators(OperatorKind.PrefixIncrement, out var incOps));
        Assert.Single(incOps);

        Assert.True(ops.TryGetOperators(OperatorKind.AdditionAssignment, out var addAssignOps));
        Assert.Single(addAssignOps);

        Assert.True(ops.TryGetOperators(OperatorKind.IndexerGetter, out var getOps));
        Assert.Single(getOps);

        Assert.True(ops.TryGetOperators(OperatorKind.IndexerSetter, out var setOps));
        Assert.Single(setOps);

        Assert.True(ops.TryGetOperators(OperatorKind.ImplicitCast, out var castOps));
        Assert.Single(castOps);
    }

    [Fact]
    public void QualifiedInterface_InTypeAs_ResolvesCorrectly()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            namespace Ops
            {
                public interface Add
                {
                    [OperatorFunction("Addition")]
                    func Add(this, b: int32) -> int32;
                }
            }

            public struct Int32 : Ops.Add
            {
                func Ops.Add.Add(this, b: int32) -> int32 { return b; }
            }

            public struct Host
            {
                public func Test(a: Int32) -> ()
                {
                    <Int32 as Ops.Add>.Add(a, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var testMethod = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(testMethod.Function.Body);
        var exprStmt = Assert.Single(funcBody.Locals.OfType<LocalExpressionStatement>());
        var call = Assert.IsType<CallExpression>(exprStmt.Expression);
        var memberAccess = Assert.IsType<MemberAccessExpression>(call.Callee);

        Assert.True(context.ResolvedTree.TryGetReference(memberAccess, out var boundHandle));
        var boundMethod = Assert.IsAssignableFrom<MethodSymbol>(context.GetSymbol(boundHandle));
        Assert.True(boundMethod.Flags.HasFlag(FunctionFlags.InterfaceScoped));
        Assert.Equal("Add", boundMethod.Name.Text);
        Assert.Equal("Add", boundMethod.ExplicitInterfaceName?.Last.Text);
    }

    [Fact]
    public void CoexistingOrdinaryAndExplicitInterfaceMethod_IsolatesDirectAndInterfaceCalls()
    {
        var compilation = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface IRender
            {
                func Draw(this&) -> int32;
                func Tag(this&) -> int32 { return 7; }
            }

            public struct Widget : IRender
            {
                public id: int32;
                public func Draw(this&) -> int32 { return 1; }
                func IRender.Draw(this&) -> int32 { return 100; }
            }

            public func Run() -> int32
            {
                let w: Widget = new Widget { id = 1 };
                let direct: int32 = w.Draw();
                let explicitCall: int32 = (w as IRender).Draw();
                let defaultTag: int32 = (w as IRender).Tag();
                return direct;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var hiddenDirectCalls = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface IRender
            {
                func Draw(this&) -> int32;
                func Tag(this&) -> int32 { return 7; }
            }

            public struct Widget : IRender
            {
                public id: int32;
                func IRender.Draw(&this) -> int32 { return 100; }
            }

            public func Bad() -> ()
            {
                let w: Widget = new Widget { id = 1 };
                w.Draw();
                w.Tag();
            }
            """);

        Assert.Equal(2, hiddenDirectCalls.Diagnostics.Count(d => d.Code == "MH2014"));
    }

    [Fact]
    public void ExplicitInterfaceMember_WithoutImplementingInterface_ReportsMH0557()
    {
        var unimplementedCases = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Printable
            {
                func Print(this&) -> int32;
                Tag: int32 { get; }
            }

            public noninherit interface CopyMarker
            {
                func Clone(this&) -> CopyMarker;
            }

            public struct BaseCopy : CopyMarker
            {
                func CopyMarker.Clone(this&) -> CopyMarker { return new BaseCopy { }; }
            }

            namespace RightNs
            {
                public interface Tagged
                {
                    func GetId(this&) -> int32;
                }
            }

            namespace WrongNs
            {
                public interface Tagged
                {
                    func GetId(this&) -> int32;
                }
            }

            // 1. Struct does not implement Printable at all
            public struct UnrelatedStruct
            {
                func Printable.Print(this&) -> int32 { return 1; }
                Printable.Tag: int32 { get { return 2; } }
            }

            // 2. Extension does not implement Printable and target struct does not implement Printable
            public extension UnrelatedStruct
            {
                func Printable.Print(this&) -> int32 { return 3; }
            }

            // 3. Derived struct does not inherit noninherit CopyMarker from BaseCopy
            public struct DerivedWithoutCopy : BaseCopy
            {
                func CopyMarker.Clone(this&) -> CopyMarker { return new BaseCopy { }; }
            }

            // 4. Wrong namespace qualifier on explicit interface implementation
            public struct MismatchedNs : RightNs.Tagged
            {
                func RightNs.Tagged.GetId(this&) -> int32 { return 10; }
                func WrongNs.Tagged.GetId(this&) -> int32 { return 20; }
            }
            """);

        Assert.True(unimplementedCases.HasErrors);
        Assert.Equal(5, unimplementedCases.Diagnostics.Count(d => d.Code == "MH0557"));

        var validCases = Compilation.FromSource($$"""
            {{StandardPrelude}}

            public interface Printable
            {
                func Print(this&) -> int32;
                Tag: int32 { get; }
            }

            public unsealed struct BasePrintable : Printable
            {
                func Printable.Print(this&) -> int32 { return 1; }
                Printable.Tag: int32 { get { return 10; } }
            }

            public struct DerivedPrintable : BasePrintable
            {
                func Printable.Print(this&) -> int32 { return 2; }
                Printable.Tag: int32 { get { return 20; } }
            }

            public struct ExtTarget;

            public extension ExtTarget : Printable
            {
                func Printable.Print(this&) -> int32 { return 3; }
                Printable.Tag: int32 { get { return 30; } }
            }
            """);

        Assert.False(validCases.HasErrors, string.Join("\n", validCases.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
