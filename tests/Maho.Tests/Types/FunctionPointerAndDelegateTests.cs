using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class FunctionPointerAndDelegateTests
{
    private const string StdPrelude = """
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

        [IntrinsicType("Int64")]
        public struct int64;

        [IntrinsicType("NUInt")]
        public struct nuint;


        [IntrinsicType("Int32")]
        public struct int32;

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
            public codeAddress: nuint;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }

        [IntrinsicType("Delegate")]
        public struct Delegate<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>, CallableMut<TReturn, TParams...>, CallableOnce<TReturn, TParams...>
        {
            public codeAddress: nuint;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func Callable.Invoke(this&, args: TParams) -> TReturn;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func CallableMut.Invoke(this mut&, args: TParams) -> TReturn;
            [IntrinsicFunction("Delegate.Invoke(TParams...)")]
            func CallableOnce.Invoke(this, args: TParams) -> TReturn;
        }
        """;

    [Fact]
    public void Parse_FunctionTypeSyntax_ParsesCorrectly()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            let fnPtr: func(int, int) -> int;
            let fnUnit: func(string) -> ();
            """);

        Assert.Empty(diagnostics.Diagnostics);
        Assert.Equal(2, root.Members.Count);

        var topFn = Assert.IsType<TopLevelVariableDeclaration>(root.Members[0]);
        var fnType = Assert.IsType<FunctionTypeSyntax>(topFn.Declaration.Type);
        Assert.Equal(2, fnType.ParameterTypes.Count);
        Assert.NotNull(fnType.ReturnType);
        Assert.Equal("int", Assert.IsType<SimpleType>(fnType.ReturnType).Name.Value);

        var topUnit = Assert.IsType<TopLevelVariableDeclaration>(root.Members[1]);
        var fnUnit = Assert.IsType<FunctionTypeSyntax>(topUnit.Declaration.Type);
        Assert.Single(fnUnit.ParameterTypes);
        Assert.NotNull(fnUnit.ReturnType);
        var tupleRet = Assert.IsType<TupleType>(fnUnit.ReturnType);
        Assert.Empty(tupleRet.Elements);
    }

    [Fact]
    public void Resolve_FunctionVariablesAndMethods_IncludeExplicitReceiverInMethodType()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Read(this&) -> int32 { return this->val; }
                public func Inc(this mut&) -> int32 { this->val = 1; return this->val; }
                public func Create() -> Counter { let c: Counter; c.val = 0; return c; }
            }

            public struct Host
            {
                public fnVar: func(int32, int32) -> int32;
                public unboundRead: func(Counter&) -> int32 = Counter.Read;
                public unboundInc: func(Counter mut&) -> int32 = Counter.Inc;
            }
            """);

        Assert.Empty(compilation.Diagnostics);
        var context = compilation.Context!;

        var host = Assert.Single(context.TypeSymbols, t => t.Name.ToString() == "Host");
        var fields = context.FieldSymbols.Where(f => f.Parent == ResolutionContext.GetHandle(host)).ToList();
        Assert.Equal(3, fields.Count);

        var fnField = fields.First(f => f.Name.ToString() == "fnVar");
        Assert.Equal(TypeRefKind.Function, fnField.Type.Kind);
        var fnSem = Assert.IsType<FunctionSemanticType>(fnField.Type.SpecialType);
        Assert.Equal(2, fnSem.ParameterTypes.Count);

        var readField = fields.First(f => f.Name.ToString() == "unboundRead");
        var readSem = Assert.IsType<FunctionSemanticType>(readField.Type.SpecialType);
        Assert.Single(readSem.ParameterTypes);
        Assert.Equal(TypeRefKind.Reference, readSem.ParameterTypes[0].Kind);

        var counterSym = Assert.Single(context.TypeSymbols, t => t.Name.ToString() == "Counter");
        var counterMethods = context.MethodSymbols.Where(m => m.Parent == ResolutionContext.GetHandle(counterSym)).ToList();
        var readMethod = counterMethods.First(m => m.Name.ToString() == "Read");
        var createMethod = counterMethods.First(m => m.Name.ToString() == "Create");
        Assert.True(Assert.IsType<FunctionSemanticType>(readMethod.Type.SpecialType).IsDelegate);
        Assert.False(Assert.IsType<FunctionSemanticType>(createMethod.Type.SpecialType).IsDelegate);
    }

    [Fact]
    public void Resolve_FunctionType_WhenIntrinsicMissing_ReportsMH0021()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(name: Str&);
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Int8")] public struct int8;
            [IntrinsicType("Int64")] public struct int64;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("Reference")] public struct Reference<T> where T : Layout { raw: nuint; metadata: Metadata<T>; }
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Int32")] public struct int32;

            public let fn: func(int32) -> int32;
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0021" && d.Message.Contains("Function"));
    }

    [Fact]
    public void UnboundInstanceMethod_WithExplicitReceiverArg_Succeeds_AndOmitted_ReportsMH2019()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Inc(this mut&, delta: int32) -> int32 { this->val = delta; return this->val; }
            }

            public func Test() -> int32
            {
                let mut c: Counter;
                c.val = 0;
                return Counter.Inc(&c, 5);
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var missingRecv = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Read(this&) -> int32 { return this->val; }
            }

            public func Test() -> int32
            {
                return Counter.Read();
            }
            """);
        Assert.True(missingRecv.HasErrors);
        Assert.Contains(missingRecv.Diagnostics, d => d.Code == "MH2019");
    }

    [Fact]
    public void Invocation_FunctionPointer_ResolvesInvocation()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test(f: func(int32, int32) -> int32, a: int32, b: int32) -> int32
                {
                    return f(a, b);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Invocation_CallableInterfaces_ResolveWithMatchingMutability()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Host
            {
                public func CallShared(f: Callable<int32, int32>&, a: int32) -> int32
                {
                    return f(a);
                }

                public func CallMut(f: CallableMut<int32, int32> mut&, a: int32) -> int32
                {
                    return f(a);
                }
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var immutCallingMut = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Host
            {
                public func Bad(f: CallableMut<int32, int32>&, a: int32) -> int32
                {
                    return f(a);
                }
            }
            """);
        Assert.True(immutCallingMut.HasErrors);
        Assert.Contains(immutCallingMut.Diagnostics, d => d.Code == "MH0611");
    }

    [Fact]
    public void MemberAccess_OnFunctionType_ResolvesAgainstFunctionIntrinsic()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Test(f: func(int32, int32) -> int32) -> nuint
                {
                    return f.codeAddress;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Function_WithoutCallableImplementation_ReportsMH0020()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(name: Str&);

            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Int8")] public struct int8;
            [IntrinsicType("Int64")] public struct int64;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("Reference")] public struct Reference<T> where T : Layout { raw: nuint; metadata: Metadata<T>; }
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("ValueType")] public struct ValType;

            [IntrinsicType("Function")]
            public struct Function<TReturn, TParams...> : ValType
            {
                codeAddress: nuint;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0020" && d.Message.Contains("Callable"));
    }

    [Fact]
    public void StructMethod_WithSemicolonWithoutIntrinsicFunction_ReportsMH0124()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(name: Str&);

            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Int8")] public struct int8;
            [IntrinsicType("Int64")] public struct int64;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("Reference")] public struct Reference<T> where T : Layout { raw: nuint; metadata: Metadata<T>; }
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("ValueType")] public struct ValType;
            [IntrinsicType("Struct")] public struct Struct : ValType;

            public struct Sample
            {
                public func Method() -> ();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0124");
    }

    [Fact]
    public void Call_WithoutCallableInPrelude_ReportsMH0021()
    {
        var compilation = Compilation.FromSource("""
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(name: Str&);

            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("Int8")] public struct int8;
            [IntrinsicType("Int64")] public struct int64;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("Reference")] public struct Reference<T> where T : Layout { raw: nuint; metadata: Metadata<T>; }
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Int32")] public struct int32;
            [IntrinsicType("ValueType")] public struct ValType;
            [IntrinsicType("Struct")] public struct Struct : ValType;

            public struct Host
            {
                public func Test() -> ()
                {
                    DoSomething();
                }

                public func DoSomething() -> ()
                {
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0021" && d.Message.Contains("Callable"));
    }

    [Fact]
    public void FunctionType_RightAssociativeParsing_NestedReturnTypes()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            let fn: func() -> func() -> func() -> int32;
            """);

        Assert.Empty(diagnostics.Diagnostics);
        var topFn = Assert.IsType<TopLevelVariableDeclaration>(root.Members[0]);
        var level1 = Assert.IsType<FunctionTypeSyntax>(topFn.Declaration.Type);
        Assert.Empty(level1.ParameterTypes);

        var level2 = Assert.IsType<FunctionTypeSyntax>(level1.ReturnType);
        Assert.Empty(level2.ParameterTypes);

        var level3 = Assert.IsType<FunctionTypeSyntax>(level2.ReturnType);
        Assert.Empty(level3.ParameterTypes);

        var baseType = Assert.IsType<SimpleType>(level3.ReturnType);
        Assert.Equal("int32", baseType.Name.Value);
    }

    [Fact]
    public void Resolve_RightAssociativeFunctionType_ChainedInvocations()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Some() -> func() -> func() -> int32
                {
                    return () => () => 42;
                }

                public func Run() -> int32
                {
                    let x = Some;
                    let f1 = x();
                    let f2 = f1();
                    return f2();
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Resolve_RightAssociativeFunctionType_DirectChainedCall()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Some() -> func() -> func() -> int32
                {
                    return () => () => 42;
                }

                public func Run() -> int32
                {
                    return Some()()();
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void Resolve_RightAssociativeFunctionType_OvercallingReportsMH0611()
    {
        var compilation = Compilation.FromSource($$"""
            {{StdPrelude}}

            public struct Host
            {
                public func Some() -> func() -> func() -> int32
                {
                    return () => () => 42;
                }

                public func Run() -> ()
                {
                    Some()()()();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0611");
    }

    [Fact]
    public void BoundInstanceMethod_HasDelegateType_AllowsDirectCall_AndConvertsBidirectionallyOnlyOnExactSignature()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Add(this&, delta: int32) -> int32 { return delta; }
            }

            public func AcceptDelegate(d: Delegate<int32, Counter&, int32>, x: int32) -> int32
            {
                return d(x);
            }

            public func AcceptFn(f: func(Counter&, int32) -> int32, c: Counter&, x: int32) -> int32
            {
                return f(c, x);
            }

            public func Test() -> int32
            {
                let c: Counter = new Counter { val = 10 };
                let bound = c.Add;
                let direct: int32 = bound(5);

                let d1: Delegate<int32, Counter&, int32> = c.Add;
                let f1: Function<int32, Counter&, int32> = d1;
                let f2: func(Counter&, int32) -> int32 = d1;
                let d2: Delegate<int32, Counter&, int32> = Counter.Add;

                let r1: int32 = AcceptDelegate(d1, 1);
                let r2: int32 = AcceptDelegate(Counter.Add, 2);
                let r3: int32 = AcceptFn(d1, &c, 3);
                let r4: int32 = f1(&c, 4);
                let r5: int32 = f2(&c, 5);
                return d2(6);
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var localBoundSym = valid.Context!.LocalVariableSymbols.First(l => l.Name.Text == "bound");
        var fnSem = Assert.IsType<FunctionSemanticType>(localBoundSym.Type.SpecialType);
        Assert.True(fnSem.IsDelegate);
        Assert.Equal("Delegate<int32, Counter&, int32>", localBoundSym.Type.ToDisplayString(valid.Context));
        Assert.DoesNotContain("__Closure", localBoundSym.Type.ToQualifiedString(valid.Context));

        // Widening / dropping receiver from Delegate<int32, Counter&, int32> -> Function<int32, int32> must fail
        var dropReceiver = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Add(this&, delta: int32) -> int32 { return delta; }
            }

            public func Bad() -> ()
            {
                let c: Counter = new Counter { val = 1 };
                let f: Function<int32, int32> = c.Add;
            }
            """);
        Assert.True(dropReceiver.HasErrors);

        // Explicitly passing receiver when calling a Delegate must fail
        var extraReceiverOnDelegateCall = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public val: int32;
                public func Add(this&, delta: int32) -> int32 { return delta; }
            }

            public func Bad() -> int32
            {
                let c: Counter = new Counter { val = 1 };
                let d: Delegate<int32, Counter&, int32> = c.Add;
                return d(&c, 5);
            }
            """);
        Assert.True(extraReceiverOnDelegateCall.HasErrors);
    }

    [Fact]
    public void ExplicitTypeExpression_ResolvesStaticAndExtensionMembersOnPostfixTypes()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(value: T),
                None;
            }

            public extension<T> Box<T>?
            {
                public func EmptyBox() -> Box<T>?
                {
                    return <Box<T>?>.None;
                }
            }

            public struct Pair
            {
                public x: int32;
                public func ReadX(this&) -> int32 { return this->x; }
            }

            public func Test() -> int32
            {
                let none: Box<int32>? = <Box<int32>?>.EmptyBox();
                let some: int32? = <int32?>.Some(42);
                let noneInt: int32? = <int32?>.None;
                let p: Pair = new Pair { x = 7 };
                return <Pair>.ReadX(&p);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void FixedArrayCreation_MatchesArrayGenericType_AndConstructsViaArrayConstructors()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public extension<T, N : int> Array<T, N>
            {
                public func Construct(this mut&) -> () { }
            }

            public func MakeGeneric<N : int>() -> int32[N]
            {
                return new int32[N]();
            }

            public func Test() -> int32
            {
                let a: int32[3] = new int32[3];
                let b: int32[3] = new int32[3]();
                let c: Array<int32, 3> = new int32[3]();
                let d: int32[3] = new Array<int32, 3>();
                let e: int32[3] = new int32[3] { 1, 2, 3 };
                let mut last: int32 = 0;
                for (let item in b)
                {
                    last = item;
                }
                return last;
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var unsizedRejected = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Bad() -> int32[]
            {
                return new int32[];
            }
            """);
        Assert.True(unsizedRejected.HasErrors);
    }
}
