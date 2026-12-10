using Maho.Syntax;

namespace Maho.Tests;

public sealed class ExplicitThisAndArrowTests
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
        public struct Int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(int v); }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu(int v); }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : Layout;

        public interface Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public interface Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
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

            public func Address(this&) -> nuint
            {
                return this->raw;
            }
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

            public func Address(this&) -> nuint
            {
                return this->addr;
            }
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

            public func Sum(this) -> Int32
            {
                return this.x;
            }

            public func SumUnqualified(this&) -> Int32
            {
                return x;
            }

            public func GetX(this&) -> Int32
            {
                return this->x;
            }

            public func SetX(this mut&, Int32 val) -> Int32
            {
                this->x = val;
                return val;
            }

            public func SetXWithShadowing(this mut&, Int32 x) -> Int32
            {
                this->x = x;
                return x;
            }

            public func GetXFromRef(this&) -> Int32
            {
                return this->x;
            }

            public func GetYFromPtr(this*) -> Int32
            {
                return this->y;
            }

            // No receiver means this is implicitly static; `static` is optional syntax.
            public func Create(Int32 xVal, Int32 yVal) -> Point
            {
                Point pt;
                pt.x = xVal;
                pt.y = yVal;
                return pt;
            }
        }
        """;

    [Fact]
    public void Receiver_Value_DirectDotAccess_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point p) -> Int32
            {
                return p.Sum();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_UnqualifiedMemberAccess_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point p) -> Int32
            {
                return p.SumUnqualified();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_Alias_DirectDotAccess_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point p) -> Int32
            {
                return p.GetX();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_MutAlias_DirectDotAccessAndMutation_Succeeds()
    {
        var source = Prelude + """
            public func Test(mut Point p) -> Int32
            {
                return p.SetX(42);
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Parameter_Shadows_Member_And_This_Disambiguates_Succeeds()
    {
        var source = Prelude + """
            public func Test(mut Point p) -> Int32
            {
                return p.SetXWithShadowing(100);
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_SafePointer_RequiresArrow_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point p) -> Int32
            {
                return p.GetXFromRef();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_RawPointer_RequiresArrow_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point p) -> Int32
            {
                return p.GetYFromPtr();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiverless_Function_IsImplicitlyStatic_AndCalledViaType_Succeeds()
    {
        var source = Prelude + """
            public func Test() -> Point
            {
                return Point.Create(10, 20);
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Arrow_Returning_Reference_SingleLevel_SingleArrowAccess_Succeeds()
    {
        var source = Prelude + """
            public struct MyBox<T> : Arrow<T&> where T : ValType
            {
                T value;

                func Arrow.Arrow(this&) -> T&
                {
                    return &this->value;
                }
            }

            public func Test(MyBox<Point> b) -> Int32
            {
                return b->x;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Arrow_Returning_NestedPointer_DoubleArrowAccess_Succeeds()
    {
        var source = Prelude + """
            public struct PtrWrapper<T> : Arrow<T*> where T : Layout
            {
                T* target;

                func Arrow.Arrow(this&) -> T*
                {
                    return this->target;
                }
            }

            public func TestDoubleArrow(PtrWrapper<Point> w) -> Int32
            {
                return w->->x;
            }

            public func TestAccessWrapperDirectPointerMember(PtrWrapper<Point> w) -> nuint
            {
                return w->Address();
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Arrow_Returning_NestedPointer_SingleArrowAccessToInnerMember_FailsWithMH2014()
    {
        var source = Prelude + """
            public struct PtrWrapper<T> : Arrow<T*> where T : Layout
            {
                T* target;

                func Arrow.Arrow(this&) -> T*
                {
                    return this->target;
                }
            }

            public func TestSingleArrow(PtrWrapper<Point> w) -> Int32
            {
                return w->x;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors, "Expected errors but none were reported!");
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2014");
    }

    [Fact]
    public void Receiver_AtNonZeroIndex_ReportsError()
    {
        var source = Prelude + """
            public struct TestStruct
            {
                public func Bad(Int32 a, &this) -> Int32
                {
                    return a;
                }
            }
            """;
        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors, "Expected errors but none were reported!");
    }

    [Fact]
    public void Calling_InstanceMethod_Statically_OnType_Fails()
    {
        var source = Prelude + """
            public func Test() -> Int32
            {
                return Point.GetX();
            }
            """;
        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors, "Expected errors but none were reported!");
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2019");
    }

    [Fact]
    public void Calling_StaticMethod_OnInstance_Fails()
    {
        var source = Prelude + """
            public func Test(Point p) -> Point
            {
                return p.Create(1, 2);
            }
            """;
        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors, "Expected errors but none were reported!");
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2020");
    }

    [Fact]
    public void ImmutabilityByDefault_EnforcesMutForVariablesFieldsThisAndMutCalls()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct BoxedVal
            {
                public int32 val;

                public func ReadArrow(this&) -> int32 { return this->val; }
                public func ReadDirect(this&) -> int32 { return val; }

                public func WriteArrow(this mut&, int32 next) -> () { this->val = next; }
                public func WriteDirect(this mut&, int32 next) -> () { val = next; }
                public func CallMutThroughMutThis(this mut&, int32 next) -> () { WriteArrow(next); }
            }

            public func MutParam(mut BoxedVal b) -> int32
            {
                b.val = 10;
                b.WriteDirect(20);
                return b.ReadDirect();
            }

            public func MutLocal() -> int32
            {
                mut int32 count = 0;
                count = 5;
                mut BoxedVal local = new BoxedVal { val = 1 };
                local.val = count;
                local.WriteArrow(99);
                return local.ReadArrow();
            }
            """);
        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badVarReassign = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public func Bad() -> ()
            {
                int32 x = 1;
                x = 2;
            }
            """);
        Assert.Contains(badVarReassign.Diagnostics, d => d.Code == "MH2038" && d.Message.Contains("cannot assign to immutable") && d.Message.Contains("after initialization"));

        var badFieldWrite = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Pair { public int32 a; }
            public func Bad(Pair param) -> ()
            {
                param.a = 1;
                Pair p = new Pair { a = 2 };
                p.a = 3;
            }
            """);
        Assert.True(badFieldWrite.Diagnostics.Count(d => d.Code == "MH2038" && d.Message.Contains("cannot assign to immutable")) >= 2);

        var badThisRefMutations = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Holder
            {
                public int32 val;
                public func MutHelper(this mut&) -> () { this->val = 1; }
                public func BadArrow(this&) -> () { this->val = 1; }
                public func BadDirect(this&) -> () { val = 1; }
                public func BadThisDot(this&) -> () { this.val = 1; }
                public func BadMutCall(this&) -> () { MutHelper(); }
            }
            """);
        var diagCodes = badThisRefMutations.Diagnostics.Select(d => d.Code).ToList();
        Assert.True(badThisRefMutations.Diagnostics.Count(d => d.Code == "MH2038") >= 4, string.Join(", ", diagCodes));

        var badMutCallAndBorrow = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct Counter
            {
                public int32 v;
                public func Inc(this mut&) -> () { this->v = 1; }
            }
            public func Bad() -> ()
            {
                Counter c = new Counter { v = 0 };
                c.Inc();
                int32 x = 1;
                int32 mut& r = &x;
            }
            """);
        Assert.Contains(badMutCallAndBorrow.Diagnostics, d => d.Code == "MH2038");
        Assert.Contains(badMutCallAndBorrow.Diagnostics, d => d.Code == "MH2003");
    }

    [Fact]
    public void StaticMethods_CannotAccessUnqualifiedInstanceMembersWithoutReceiver()
    {
        var valid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct FnHandle
            {
                public nuint address;

                public func GetAddress(this&) -> nuint
                {
                    return address;
                }

                public func GetAddressViaThis(this&) -> nuint
                {
                    return this->address;
                }
            }

            public extension FnHandle
            {
                public func ExtRead(this&) -> nuint
                {
                    return this->address;
                }
            }
            """);
        Assert.False(valid.HasErrors, string.Join("; ", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public struct FnHandle
            {
                public nuint address;
                public int32 Tag { get { return 1; } }

                public func Helper(this&) -> nuint { return this->address; }

                public func GetAddressStatic() -> nuint
                {
                    return address;
                }

                public func CallInstanceFromStatic() -> nuint
                {
                    return Helper();
                }

                public func ReadPropFromStatic() -> int32
                {
                    return Tag;
                }
            }

            public extension FnHandle
            {
                public func ExtStatic() -> nuint
                {
                    return address;
                }
            }
            """);

        Assert.True(invalid.Diagnostics.Count(d => d.Code == "MH2019") == 3,
            string.Join("; ", invalid.Diagnostics.Select(d => $"{d.Code} L{d.Span.StartLocation.Line}: {d.Message}")));
        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH2017");
    }

    [Fact]
    public void Property_DefaultReceivers_GetterIsAlias_SetterIsMutAlias()
    {
        var valid = Compilation.FromSource(Prelude + """
            public struct Counter
            {
                public Int32 count;

                public Int32 Value
                {
                    get { return this.count; }
                    set { this.count = value; }
                }
            }

            public func Main() -> Int32
            {
                mut Counter initC;
                initC.count = 7;
                Counter c = initC;
                Int32 a = c.Value;
                mut Counter m;
                m.count = a;
                m.Value = 9;
                return m.Value;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var valueProp = valid.Context.PropertySymbols.Single(p => p.Name.Text == "Value");
        var getterRecv = valid.Context.GetParameterSymbol(valueProp.GetterReceiver!.Value)!;
        var setterRecv = valid.Context.GetParameterSymbol(valueProp.SetterReceiver!.Value)!;
        Assert.Equal(ReceiverKind.Reference, getterRecv.ReceiverKind);
        Assert.Equal(ReceiverKind.MutReference, setterRecv.ReceiverKind);

        var invalidAssign = Compilation.FromSource(Prelude + """
            public struct Counter
            {
                public Int32 count;

                public Int32 Value
                {
                    get { return this.count; }
                    set { this.count = value; }
                }
            }

            public func Main() -> ()
            {
                mut Counter initC;
                initC.count = 7;
                Counter c = initC;
                c.Value = 5;
            }
            """);

        Assert.Contains(invalidAssign.Diagnostics, d => d.Code == "MH2038");

        var mutInDefaultGetter = Compilation.FromSource(Prelude + """
            public struct Counter
            {
                public Int32 count;

                public Int32 BadGet
                {
                    get
                    {
                        this.count = 1;
                        return this.count;
                    }
                }
            }
            """);

        Assert.Contains(mutInDefaultGetter.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void Property_ExplicitReceivers_OverrideDefaultSemantics()
    {
        var valid = Compilation.FromSource(Prelude + """
            public struct Box
            {
                public Int32 val;

                public Int32 ViaRef
                {
                    get(this&) { return this->val; }
                }

                public Int32 StepAndGet
                {
                    get(this mut&)
                    {
                        this->val += 1;
                        return this->val;
                    }
                }

                public Box DuplicateByValue
                {
                    get(this) { return this; }
                }

                public Int32 SinkOnImmutable
                {
                    set(&this)
                    {
                        Int32 ignored = value;
                    }
                }
            }

            public func Main() -> Int32
            {
                mut Box initB;
                initB.val = 10;
                Box b = initB;
                Int32 x = b.ViaRef;
                b.SinkOnImmutable = 99;
                Box moved = b.DuplicateByValue;
                mut Box m;
                m.val = x;
                Int32 y = m.StepAndGet;
                return moved.val;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var mutGetterOnImmutable = Compilation.FromSource(Prelude + """
            public struct Box
            {
                public Int32 val;

                public Int32 StepAndGet
                {
                    get(this mut&)
                    {
                        this->val += 1;
                        return this->val;
                    }
                }
            }

            public func Main() -> Int32
            {
                mut Box initB;
                initB.val = 1;
                Box b = initB;
                return b.StepAndGet;
            }
            """);

        Assert.Contains(mutGetterOnImmutable.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void Property_StaticModifier_HasNoReceiver_AndRejectsExplicitThis()
    {
        var valid = Compilation.FromSource(Prelude + """
            public struct Config
            {
                public static Int32 Version
                {
                    get { return 3; }
                }
            }

            public func Main() -> Int32
            {
                return Config.Version;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalid = Compilation.FromSource(Prelude + """
            public struct Config
            {
                public static Int32 Bad
                {
                    get(this&) { return 1; }
                }
            }
            """);

        Assert.Contains(invalid.Diagnostics, d => d.Code == "MH0131");
    }

    [Fact]
    public void Property_InterfaceImplementation_MatchesReceiverAbi()
    {
        var matching = Compilation.FromSource(Prelude + """
            public interface IValued
            {
                Int32 Val { get; set; }
            }

            public struct Impl : IValued
            {
                public Int32 x;

                public Int32 Val
                {
                    get(this&) { return this->x; }
                    set(this mut&) { this->x = value; }
                }
            }
            """);

        Assert.False(matching.HasErrors, string.Join("\n", matching.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var mismatched = Compilation.FromSource(Prelude + """
            public interface IValued
            {
                Int32 Val { get; }
            }

            public struct BadImpl : IValued
            {
                public Int32 x;

                public Int32 Val
                {
                    get(this) { return this.x; }
                }
            }
            """);

        Assert.True(mismatched.HasErrors);
    }
}
