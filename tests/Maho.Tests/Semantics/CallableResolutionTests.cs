namespace Maho.Tests;

public sealed class CallableResolutionTests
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

        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Deref<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;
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

        """;

    [Fact]
    public void StandaloneLiteralCall_WhenNotCallable_ReportsMH0611()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public func Test() -> ()
            {
                123();
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0611");
    }

    [Fact]
    public void TargetTypedLiteralCall_ResolvesOverloadViaTargetType()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct CustomTarget : Callable<CustomTarget>
            {
                public literal int<val: int>
                {
                    let res: CustomTarget;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                let c: CustomTarget = 123();
                return c;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
    }

    [Fact]
    public void TargetTypedLiteralCall_WithByRefReceiver_Succeeds()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct CustomTarget : Callable<CustomTarget>
            {
                public literal int<val: int>
                {
                    let res: CustomTarget;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                let c: CustomTarget = 123();
                return c;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void TargetTypedLiteralCall_AmbiguousLiteralOverloads_ReportsMH2013()
    {
        var compilation = Compilation.FromSource(Prelude + """
            public struct CustomTarget : Callable<CustomTarget>
            {
                public literal int<val: int>
                {
                    let res: CustomTarget;
                    return res;
                }

                public literal int2<val: int>
                {
                    let res: CustomTarget;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                let c: CustomTarget = 123();
                return c;
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2013");
    }

    [Fact]
    public void CallableConstrainedGenericParameter_RejectsReferenceToFunction_UnlessExtensionImplementsCallable()
    {
        const string sharedDefs = CompilerTestBed.FullPrelude + """
            public func Double(x: int32) -> int32 { return x; }

            public func MapAndAdd<F>(fn: F, a: int32, b: int32) -> int32
                where F : Callable<int32, int32>
            {
                return fn(a);
            }

            public func MapAndAddRef<F>(fn: F&, a: int32, b: int32) -> int32
                where F : Callable<int32, int32>
            {
                return fn(a);
            }
            """;

        // 1. Explicit non-reference F with &dbl fails argument conversion (Reference<Function> != Function),
        //    and inferred F = Reference<Function> fails Callable constraint (MH0590).
        var rejected = Compilation.FromSource(sharedDefs + """
            public func BadCalls() -> ()
            {
                let dbl: func(int32) -> int32 = Double;
                let m1: int32 = MapAndAdd::<func(int32) -> int32>(&dbl, 3, 4);
                let m2: int32 = MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.True(rejected.HasErrors);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "MH2004");
        Assert.Contains(rejected.Diagnostics, d => d.Code == "MH0590");

        // 2. Passing dbl by value or taking F& fn (where F : Callable) succeeds cleanly.
        var validDirectAndRefParam = Compilation.FromSource(sharedDefs + """
            public func GoodCalls() -> int32
            {
                let dbl: func(int32) -> int32 = Double;
                let r1: int32 = MapAndAdd::<func(int32) -> int32>(dbl, 3, 4);
                let r2: int32 = MapAndAdd(dbl, 3, 4);
                return MapAndAddRef(&dbl, 3, 4);
            }
            """);

        Assert.False(validDirectAndRefParam.HasErrors, string.Join("\n", validDirectAndRefParam.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 3. Extension implementing Callable on concrete function-reference type allows MapAndAdd(&dbl).
        var concreteRefExtension = Compilation.FromSource(sharedDefs + """
            public extension (func(int32) -> int32)& : Callable<int32, int32>
            {
                func Callable.Invoke(this&, x: int32) -> int32
                {
                    return (**this)(x);
                }
            }

            public func CallViaConcreteRefExt() -> int32
            {
                let dbl: func(int32) -> int32 = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(concreteRefExtension.HasErrors, string.Join("\n", concreteRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 4. Variadic generic extension on Reference<Function<TRet, TArgs...>> : Callable<TRet, TArgs...> allows MapAndAdd(&dbl).
        var genericRefExtension = Compilation.FromSource(sharedDefs + """
            public extension<TRet, TArgs...> Reference<Function<TRet, TArgs...>> : Callable<TRet, TArgs...>
            {
                func Callable.Invoke(this&, args: TArgs...) -> TRet
                {
                    return (**this)(args);
                }
            }

            public func CallViaGenericRefExt() -> int32
            {
                let dbl: func(int32) -> int32 = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(genericRefExtension.HasErrors, string.Join("\n", genericRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 5. Generic constrained extension on F& (where F : Callable<int32, int32>) allows MapAndAdd(&dbl).
        var constrainedRefExtension = Compilation.FromSource(sharedDefs + """
            public extension<F> F& : Callable<int32, int32> where F : Callable<int32, int32>
            {
                func Callable.Invoke(this&, arg: int32) -> int32
                {
                    return 0;
                }
            }

            public func CallViaConstrainedRefExt() -> int32
            {
                let dbl: func(int32) -> int32 = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(constrainedRefExtension.HasErrors, string.Join("\n", constrainedRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 6. Non-callable generic constraints also do not treat T& as T unless T& itself implements the trait.
        var nonCallableConstraintRejected = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public unsealed trait Tag
            {
                func Id(this&) -> int32;
            }

            public struct Item : Tag
            {
                func Tag.Id(this&) -> int32 { return 1; }
            }

            public func ReadTag<T>(v: T) -> int32 where T : Tag
            {
                return v.Id();
            }

            public func Bad() -> int32
            {
                let item: Item = new Item();
                return ReadTag(&item);
            }
            """);

        Assert.True(nonCallableConstraintRejected.HasErrors);
        Assert.Contains(nonCallableConstraintRejected.Diagnostics, d => d.Code == "MH0590");
    }

    [Fact]
    public void OverloadResolution_FunctionsMethodsAndExtensions_SelectsMatchingOverload()
    {
        var compilation = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Log() -> int32 { return 0; }
            public func Log(x: int32) -> int32 { return x; }
            public func Log(s: Str&) -> int32 { return 1; }

            public struct Printer
            {
                public func Print() -> int32 { return 10; }
                public func Print(v: int32) -> int32 { return v; }
                public func Print(s: Str&) -> int32 { return 20; }
            }

            public struct BoxedVal { public val: int32; }

            public extension BoxedVal
            {
                public func Tag(this&) -> int32 { return 1i32; }
                public func Tag(this&, delta: int32) -> int32 { return delta; }
            }

            public func Main() -> int32
            {
                let a: int32 = Log();
                let b: int32 = Log(42i32);
                let c: int32 = Log("hi");
                let d: int32 = Printer.Print();
                let e: int32 = Printer.Print(7i32);
                let f: int32 = Printer.Print("ok");
                let bv: BoxedVal = new BoxedVal { val = 5i32 };
                let g: int32 = bv.Tag();
                return bv.Tag(3i32);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void LiteralFunction_DirectCall_RequiresValidGenericLiteralArgument()
    {
        string baseSrc = CompilerTestBed.FullPrelude + """
            public literal km<v: int> -> int32 { return 0i32; }
            """;

        var missingMemberArg = Compilation.FromSource(baseSrc + """
            public func Bad() -> int32 { return int32.i32(); }
            """);
        Assert.Contains(missingMemberArg.Diagnostics, d => d.Code == "MH2041");

        var missingFreeArg = Compilation.FromSource(baseSrc + """
            public func Bad() -> int32 { return km(); }
            """);
        Assert.Contains(missingFreeArg.Diagnostics, d => d.Code == "MH2041");

        var uninstantiatedRef = Compilation.FromSource(baseSrc + """
            public func Bad() -> () { let f = int32.i32; }
            """);
        Assert.Contains(uninstantiatedRef.Diagnostics, d => d.Code == "MH2041");

        var wrongLiteralKind = Compilation.FromSource(baseSrc + """
            public func Bad() -> int32 { return int32.i32::<"oops">(); }
            """);
        Assert.Contains(wrongLiteralKind.Diagnostics, d => d.Code == "MH2042");

        var wrongTypeAsLiteral = Compilation.FromSource(baseSrc + """
            public func Bad() -> int32 { return int32.i32::<int32>(); }
            """);
        Assert.Contains(wrongTypeAsLiteral.Diagnostics, d => d.Code == "MH2042");

        var validExplicit = Compilation.FromSource(baseSrc + """
            public func Good() -> int32
            {
                let a: int32 = int32.i32::<42>();
                let b: int32 = km::<10>();
                return a;
            }
            """);
        Assert.False(validExplicit.HasErrors, string.Join("\n", validExplicit.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
