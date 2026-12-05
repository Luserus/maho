namespace Maho.Tests;

public sealed class CallableResolutionTests
{
    private const string Prelude = """
        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        intrinsic attribute IntrinsicType(Str& name);
        intrinsic attribute IntrinsicFunction(Str& signature);
        intrinsic attribute OperatorFunction(Str& name);

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(int v); }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(int v); }
        [IntrinsicType("Int32")]
        public struct int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(int v); }
        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(int v); }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nuint>")] public literal nuint(int v); }
        [IntrinsicType("Bool")]
        public struct bool;

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        [IntrinsicType("Reference")]
        public struct Reference<T> where T : Layout
        {
            nuint raw;
            Metadata<T> metadata;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            uint8[] data;
            [IntrinsicFunction("Str.<str>")]
            public literal str(str v) -> Str&;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : Layout
        {
            nuint addr;
            Metadata<T> metadata;
        }

        [IntrinsicType("ValueType")]
        public struct ValType;

        [IntrinsicType("Struct")]
        public struct Struct : ValType;

        public interface Callable<TReturn, TParams...>
        {
            [OperatorFunction("Callable")]
            func Invoke(this&, TParams args) -> TReturn;
        }

        [IntrinsicType("Function")]
        public struct Function<TReturn, TParams...> : ValType, Callable<TReturn, TParams...>
        {
            nuint codeAddress;
            [IntrinsicFunction("Function.Invoke(TParams...)")]
            func Callable.Invoke(this&, TParams args) -> TReturn;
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
                public literal int(int val)
                {
                    CustomTarget res;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                CustomTarget c = 123();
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
                public literal int(int val)
                {
                    CustomTarget res;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                CustomTarget c = 123();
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
                public literal int(int val)
                {
                    CustomTarget res;
                    return res;
                }

                public literal int2(int val)
                {
                    CustomTarget res;
                    return res;
                }

                func Callable.Invoke(this&) -> CustomTarget
                {
                    return *this;
                }
            }

            public func Test() -> CustomTarget
            {
                CustomTarget c = 123();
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
            public func Double(int32 x) -> int32 { return x; }

            public func MapAndAdd<F>(F fn, int32 a, int32 b) -> int32
                where F : Callable<int32, int32>
            {
                return fn(a);
            }

            public func MapAndAddRef<F>(F& fn, int32 a, int32 b) -> int32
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
                func(int32) -> int32 dbl = Double;
                int32 m1 = MapAndAdd::<func(int32) -> int32>(&dbl, 3, 4);
                int32 m2 = MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.True(rejected.HasErrors);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "MH2004");
        Assert.Contains(rejected.Diagnostics, d => d.Code == "MH0590");

        // 2. Passing dbl by value or taking F& fn (where F : Callable) succeeds cleanly.
        var validDirectAndRefParam = Compilation.FromSource(sharedDefs + """
            public func GoodCalls() -> int32
            {
                func(int32) -> int32 dbl = Double;
                int32 r1 = MapAndAdd::<func(int32) -> int32>(dbl, 3, 4);
                int32 r2 = MapAndAdd(dbl, 3, 4);
                return MapAndAddRef(&dbl, 3, 4);
            }
            """);

        Assert.False(validDirectAndRefParam.HasErrors, string.Join("\n", validDirectAndRefParam.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 3. Extension implementing Callable on concrete function-reference type allows MapAndAdd(&dbl).
        var concreteRefExtension = Compilation.FromSource(sharedDefs + """
            public extension (func(int32) -> int32)& : Callable<int32, int32>
            {
                func Callable.Invoke(this&, int32 x) -> int32
                {
                    return (**this)(x);
                }
            }

            public func CallViaConcreteRefExt() -> int32
            {
                func(int32) -> int32 dbl = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(concreteRefExtension.HasErrors, string.Join("\n", concreteRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 4. Variadic generic extension on Reference<Function<TRet, TArgs...>> : Callable<TRet, TArgs...> allows MapAndAdd(&dbl).
        var genericRefExtension = Compilation.FromSource(sharedDefs + """
            public extension<TRet, TArgs...> Reference<Function<TRet, TArgs...>> : Callable<TRet, TArgs...>
            {
                func Callable.Invoke(this&, TArgs... args) -> TRet
                {
                    return (**this)(args);
                }
            }

            public func CallViaGenericRefExt() -> int32
            {
                func(int32) -> int32 dbl = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(genericRefExtension.HasErrors, string.Join("\n", genericRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 5. Generic constrained extension on F& (where F : Callable<int32, int32>) allows MapAndAdd(&dbl).
        var constrainedRefExtension = Compilation.FromSource(sharedDefs + """
            public extension<F> F& : Callable<int32, int32> where F : Callable<int32, int32>
            {
                func Callable.Invoke(this&, int32 arg) -> int32
                {
                    return 0;
                }
            }

            public func CallViaConstrainedRefExt() -> int32
            {
                func(int32) -> int32 dbl = Double;
                return MapAndAdd(&dbl, 3, 4);
            }
            """);

        Assert.False(constrainedRefExtension.HasErrors, string.Join("\n", constrainedRefExtension.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        // 6. Non-callable generic constraints also do not treat T& as T unless T& itself implements the interface.
        var nonCallableConstraintRejected = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public unsealed interface Tag
            {
                func Id(this&) -> int32;
            }

            public struct Item : Tag
            {
                func Tag.Id(this&) -> int32 { return 1; }
            }

            public func ReadTag<T>(T v) -> int32 where T : Tag
            {
                return v.Id();
            }

            public func Bad() -> int32
            {
                Item item = new Item();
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
            public func Log(int32 x) -> int32 { return x; }
            public func Log(Str& s) -> int32 { return 1; }

            public struct Printer
            {
                public func Print() -> int32 { return 10; }
                public func Print(int32 v) -> int32 { return v; }
                public func Print(Str& s) -> int32 { return 20; }
            }

            public struct BoxedVal { public int32 val; }

            public extension BoxedVal
            {
                public func Tag(this&) -> int32 { return 1i32; }
                public func Tag(this&, int32 delta) -> int32 { return delta; }
            }

            public func Main() -> int32
            {
                int32 a = Log();
                int32 b = Log(42i32);
                int32 c = Log("hi");
                int32 d = Printer.Print();
                int32 e = Printer.Print(7i32);
                int32 f = Printer.Print("ok");
                BoxedVal bv = new BoxedVal { val = 5i32 };
                int32 g = bv.Tag();
                return bv.Tag(3i32);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void LiteralFunction_DirectCall_RequiresValidGenericLiteralArgument()
    {
        string baseSrc = CompilerTestBed.FullPrelude + """
            public literal km(int v) -> int32 { return 0i32; }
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
            public func Bad() -> () { var f = int32.i32; }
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
                int32 a = int32.i32::<42>();
                int32 b = km::<10>();
                return a;
            }
            """);
        Assert.False(validExplicit.HasErrors, string.Join("\n", validExplicit.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }
}
