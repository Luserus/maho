namespace Maho.Tests;

public sealed class IndirectMemberAccessTests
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
        public struct uint8;
        [IntrinsicType("Int8")]
        public struct int8;
        [IntrinsicType("Int32")]
        public struct Int32;
        [IntrinsicType("NUInt")]
        public struct nuint;

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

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

        public interface ArrowMut<TReturn>
        {
            [OperatorFunction("IndirectMemberAccessMut")]
            func ArrowMut(this mut&) -> TReturn;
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

        [IntrinsicType("Reference")]
        public struct Reference<T> : ValType, Arrow<T&>, Deref<T&> where T : Layout
        {
            nuint raw;
            Metadata<T> metadata;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
        {
            nuint raw;
            Metadata<T> metadata;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : ValType, Arrow<T&>, Deref<T&> where T : Layout
        {
            nuint addr;
            Metadata<T> metadata;

            [IntrinsicFunction("Pointer.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Pointer.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            uint8[] data;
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


        public struct Point
        {
            public Int32 x;
            public Int32 y;
        }
        """;

    [Fact]
    public void Reference_ArrowOperator_AccessesInnerMember_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point& p) -> Int32
            {
                return p->x;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Pointer_ArrowOperator_AccessesInnerMember_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point* p) -> Int32
            {
                return p->y;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void DynReference_ArrowOperator_AccessesInnerMember_Succeeds()
    {
        var source = Prelude + """
            public func Test(dyn Point& p) -> Int32
            {
                return p->x;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Reference_DotOperator_AutoDereferencesToInnerMember_AndRejectsImmutableWrite()
    {
        var valid = Compilation.FromSource(Prelude + """
            public func Test(Point& p) -> Int32
            {
                return p.x;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidWrite = Compilation.FromSource(Prelude + """
            public func Test(Point& p) -> ()
            {
                p.x = p.y;
            }
            """);

        Assert.Contains(invalidWrite.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void MutableReference_DotOperator_AllowsFieldMutationAndMutMethod()
    {
        var source = Prelude + """
            public struct Counter
            {
                public Int32 count;

                public func CopyX(this mut&, Int32& v) -> ()
                {
                    this->count = *v;
                }
            }

            public func Test(Counter mut& c, Int32& v) -> Int32
            {
                c.count = *v;
                c.CopyX(v);
                return c.count;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Pointer_DotOperator_RequiresUnsafeContext_MH2040_AndSucceedsInUnsafe()
    {
        string stdCore = System.IO.File.ReadAllText(TestWorkspaceHelper.GetFile("Std.Core.mh"));
        var outsideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public struct Point
            {
                public Int32 x;
                public Int32 y;
            }

            public func Bad(Point* p) -> Int32
            {
                return p.y;
            }
            """);

        Assert.Contains(outsideUnsafe.Diagnostics, d => d.Code == "MH2040");

        var insideUnsafe = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public struct Point
            {
                public Int32 x;
                public Int32 y;
            }

            public func Ok(Point* p) -> Int32
            {
                unsafe
                {
                    return p.y;
                }
            }

            public func OkMut(Point mut* p, Int32 v) -> ()
            {
                unsafe
                {
                    p.x = v;
                }
            }
            """);

        Assert.False(insideUnsafe.HasErrors, string.Join("\n", insideUnsafe.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SmartWrapper_WrapperMembersAndExtensionsWinOnDot_ArrowSkipsWrapper()
    {
        var source = Prelude + """
            public struct FlagA;
            public struct FlagB;

            public struct Target
            {
                public Int32 innerVal;

                public func Tag(this&) -> FlagA
                {
                    FlagA f;
                    return f;
                }

                public func Ext(this&) -> FlagA
                {
                    FlagA f;
                    return f;
                }
            }

            public struct Wrapper<T> : Arrow<T&>, ArrowMut<T mut&> where T : Layout
            {
                T mut& inner;

                func Arrow.Arrow(this&) -> T&
                {
                    return this->inner;
                }

                func ArrowMut.ArrowMut(this mut&) -> T mut&
                {
                    return this->inner;
                }

                public func Tag(this&) -> FlagB
                {
                    FlagB f;
                    return f;
                }
            }

            public extension<T> Wrapper<T> where T : Layout
            {
                public func Ext(this&) -> FlagB
                {
                    FlagB f;
                    return f;
                }
            }

            public func Test(Wrapper<Target> w) -> Int32
            {
                FlagB fromWrapper = w.Tag();
                FlagB fromWrapperExt = w.Ext();
                FlagA fromInnerViaArrow = w->Tag();
                return w.innerVal;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SmartWrapper_ArrowAndArrowMut_EnforcesMutabilityIncludingChainedAndNestedPaths()
    {
        string defs = Prelude + """
            public struct Counter
            {
                public Int32 count;

                public func Sync(this mut&, Int32& v) -> ()
                {
                    this->count = *v;
                }
            }

            public struct Outer
            {
                public Counter inner;
            }

            public struct Wrapper<T> : Arrow<T&>, ArrowMut<T mut&> where T : Layout
            {
                T mut& ptr;

                func Arrow.Arrow(this&) -> T&
                {
                    return this->ptr;
                }

                func ArrowMut.ArrowMut(this mut&) -> T mut&
                {
                    return this->ptr;
                }
            }
            """;

        var valid = Compilation.FromSource(defs + """
            public func ValidMut(
                mut Wrapper<Counter> mw,
                Wrapper<Counter> mut& mr,
                mut Wrapper<Outer> mo,
                Int32& v) -> Int32
            {
                mw.count = *v;
                mw.Sync(v);
                mr.count = *v;
                mr.Sync(v);
                mo.inner.count = *v;
                mo.inner.Sync(v);
                return mw.count;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badImmWrapperField = Compilation.FromSource(defs + """
            public func Bad(Wrapper<Counter> iw, Int32& v) -> () { iw.count = *v; }
            """);
        Assert.Contains(badImmWrapperField.Diagnostics, d => d.Code == "MH2038");

        var badImmWrapperMethod = Compilation.FromSource(defs + """
            public func Bad(Wrapper<Counter> iw, Int32& v) -> () { iw.Sync(v); }
            """);
        Assert.Contains(badImmWrapperMethod.Diagnostics, d => d.Code == "MH2038");

        var badChainedRef = Compilation.FromSource(defs + """
            public func Bad(Wrapper<Counter>& ir, Int32& v) -> () { ir.count = *v; }
            """);
        Assert.Contains(badChainedRef.Diagnostics, d => d.Code == "MH2038");

        var badNestedOuter = Compilation.FromSource(defs + """
            public func Bad(Wrapper<Outer> io, Int32& v) -> () { io.inner.count = *v; }
            """);
        Assert.Contains(badNestedOuter.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void Operators_RemainExclusiveToWrapper_MutableRefAssignmentRebindsReference()
    {
        var validRebind = Compilation.FromSource(Prelude + """
            public func Test(mut Point& r, Point& other) -> Int32
            {
                r = other;
                return r.x;
            }
            """);

        Assert.False(validRebind.HasErrors, string.Join("\n", validRebind.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidAssignValue = Compilation.FromSource(Prelude + """
            public func Test(mut Point& r, Point value) -> ()
            {
                r = value;
            }
            """);

        Assert.True(invalidAssignValue.HasErrors);
    }

    [Fact]
    public void ConstEvaluator_DotAutoDeref_ResolvesThroughArrowAtCompileTime()
    {
        string stdCore = System.IO.File.ReadAllText(TestWorkspaceHelper.GetFile("Std.Core.mh"));
        var compilation = Compilation.FromSource($$"""
            {{stdCore}}

            using Std;

            public struct Inner
            {
                public Int32 val;
            }

            public struct Holder : Arrow<Inner>
            {
                public Inner inner;

                const func Arrow.Arrow(this&) -> Inner
                {
                    return this->inner;
                }
            }

            public const func ReadVal() -> Int32
            {
                Holder h = Holder { inner = Inner { val = 42 } };
                return h.val;
            }

            public const Int32 VERIFY = ReadVal();
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var verify = Assert.Single(compilation.Context!.ConstantSymbols, c => c.Name.Text == "VERIFY");
        Assert.Equal(new System.Numerics.BigInteger(42), verify.Value.AsInt);
    }
}
