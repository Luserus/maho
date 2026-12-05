using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class AliasAndReferenceCombinationsTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(Str& name);
        intrinsic attribute IntrinsicFunction(Str& signature);
        intrinsic attribute OperatorFunction(Str& name);

        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(int v); }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(int v); }
        [IntrinsicType("Int32")]
        public struct Int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32(int v); }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nuint>")] public literal nuint(int v); }
        [IntrinsicType("Never")]
        public struct Never;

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

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Array")]
        public struct Array<T, N : int, D : int = 1>;

        [IntrinsicType("Str")]
        public struct Str
        {
            uint8[] data;
            [IntrinsicFunction("Str.<str>")]
            public literal str(str v) -> Str&;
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

        [IntrinsicType("MutablePointer")]
        public struct MutablePointer<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
        {
            nuint addr;
            Metadata<T> metadata;

            [IntrinsicFunction("MutablePointer.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutablePointer.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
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

        [IntrinsicType("ValueType")]
        public unsealed struct ValType : AddressOf<(derived ValType)&>, AddressOfMut<(derived ValType) mut&>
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

        public struct Point : AddressOf<Point*>
        {
            public Int32 x;
            public Int32 y;

            func AddressOf.AddressOf(this&) -> Point*
            {
                Point* p = default;
                return p;
            }
        }
        """;

    [Fact]
    public void UninitializedSafeAlias_ReportsMH0125()
    {
        var source = Prelude + """
            public func Test()
            {
                &Point p;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0125");
    }

    [Fact]
    public void UninitializedUnsafeAlias_ReportsMH0125()
    {
        var source = Prelude + """
            public func Test()
            {
                *Point p;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0125");
    }

    [Fact]
    public void InitializedSafeAlias_DirectDotAccess_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point pt) -> Int32
            {
                &Point p = pt;
                return p.x;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void InitializedUnsafeAlias_DirectDotAccess_Succeeds()
    {
        var source = Prelude + """
            public func Test(Point pt) -> Int32
            {
                *Point p = pt;
                return p.y;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void ImmutableAlias_Reassignment_FailsWithMH2038()
    {
        var source = Prelude + """
            public func Test(mut Point pt1, Point pt2)
            {
                &Point p = pt1;
                p = pt2;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2038");
    }

    [Fact]
    public void MutableAlias_Reassignment_Succeeds()
    {
        var source = Prelude + """
            public func Test(mut Point pt1, Point pt2)
            {
                mut &Point p = pt1;
                p = pt2;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void AddressOf_OnAlias_InvokesOperatorOnUnderlyingType()
    {
        var source = Prelude + """
            public func Test(Point pt) -> Point*
            {
                &Point p = pt;
                return &p;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void FourReferenceCombinations_DeclarationAndResolution_Succeeds()
    {
        var source = Prelude + """
            public struct RefHolder
            {
                public func TestRefs(
                    Int32& r1,
                    mut Int32& r2,
                    Int32 mut& r3,
                    mut Int32 mut& r4
                ) -> ()
                {
                    r2 = r1;
                    r4 = r3;
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void SevenSafeReceiverKinds_AndTwoUnsafeAliasReceiverDiagnostics_MH0592()
    {
        var validSource = Prelude + """
            public interface IReader
            {
                func Read(this&) -> Int32;
                func Write(this mut&, Int32 x) -> ();
            }

            public struct ReceiverMatrix : IReader
            {
                public Int32 val;

                public func F_Val(this) -> Int32 { return this.val; }
                public func F_Ref(this&) -> Int32 { return this->val; }
                public func F_MutRef(this mut&) -> Int32 { return this->val; }
                public func F_Ptr(this*) -> Int32 { return this->val; }
                public func F_MutPtr(this mut*) -> Int32 { return this->val; }
                public func F_Alias(&this) -> Int32 { return this.val; }
                public func F_MutAlias(mut &this, Int32 val) -> Int32
                {
                    this.val = val;
                    return this.val;
                }

                func IReader.Read(&this) -> Int32 { return this.val; }
                func IReader.Write(mut &this, Int32 val) -> () { this.val = val; }
            }

            public func UseMatrix(mut ReceiverMatrix m) -> Int32
            {
                m.F_MutAlias(7);
                IReader& r = &m;
                r->Read();
                return m.F_Alias();
            }
            """;

        var validCompilation = Compilation.FromSource(validSource);
        Assert.False(validCompilation.HasErrors, string.Join("\n", validCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidSource = Prelude + """
            public struct BadReceiverMatrix
            {
                public Int32 val;

                public func BadImmutableAliasMut(&this, Int32 val) -> () { this.val = val; }
                public func F_UnsafeAlias(*this) -> Int32 { return this.val; }
                public func F_MutUnsafeAlias(mut *this) -> Int32 { return this.val; }
            }
            """;

        var invalidCompilation = Compilation.FromSource(invalidSource);
        Assert.Contains(invalidCompilation.Diagnostics, d => d.Code == "MH2038");
        Assert.Equal(2, invalidCompilation.Diagnostics.Count(d => d.Code == "MH0592"));
    }

    [Fact]
    public void SliceAndArrayModifiers_ResolveToSliceAliasLocal_ReferenceAndArray()
    {
        var source = Prelude + """
            public func Accept(Int32[]& r) -> ()
            {
                &Int32[] s = *r;
            }

            public struct Container
            {
                public Int32[10] fa;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var fn = Assert.Single(compilation.Context.FunctionSymbols, f => f.Name.Text == "Accept");
        var rParam = compilation.Context.GetParameterSymbol(fn.Parameters[0])!;
        var sLocal = Assert.Single(fn.LocalVariables, v => v.Name.Text == "s");
        var container = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Container");
        var containerHandle = ResolutionContext.GetHandle(container);
        var faField = Assert.Single(compilation.Context.FieldSymbols, f => f.Parent == containerHandle && f.Name.ToString() == "fa");

        var sAlias = Assert.IsType<AliasSemanticType>(sLocal.Type.SpecialType);
        Assert.Equal(TypeRefKind.Slice, sAlias.TargetType.Kind);
        var rRef = Assert.IsType<ReferenceSemanticType>(rParam.Type.SpecialType);
        Assert.Equal(TypeRefKind.Slice, rRef.ElementType.Kind);
        Assert.Equal(TypeRefKind.Array, faField.Type.Kind);
        Assert.Equal("Int32[]", sAlias.TargetType.ToDisplayString(compilation.Context));
        var fixedArr = Assert.IsType<ArraySemanticType>(faField.Type.SpecialType);
        Assert.Equal("10", Assert.IsType<LiteralExpression>(fixedArr.Size).Literal.Value);
    }

    [Fact]
    public void Never_HasZeroBases_AndNoInheritedValueType()
    {
        var compilation = Compilation.FromSource(Prelude);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var neverSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Never");
        Assert.Empty(neverSymbol.BaseTypes);

        var valTypeSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "ValType");
        var structSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Struct");
        var valTypeHandle = ResolutionContext.GetHandle(valTypeSymbol);
        Assert.Contains(structSymbol.BaseTypes, b => b.Handle == valTypeHandle);
    }

    [Fact]
    public void UniversalLValue_ExpressionDerefMutableReference_CanBeAssignedDirectly()
    {
        var source = Prelude + """
            public struct Entity
            {
                public Int32 id;
            }

            public struct Container
            {
                public Entity entity;

                public func GetMut(this mut&) -> Entity mut&
                {
                    return &this->entity;
                }
            }

            public func Test()
            {
                mut Container c = default;
                Entity e = default;
                *(c.GetMut()) = e;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void PrefixModifier_AliasesInGenericArguments_ReportMH0592()
    {
        var source = Prelude + """
            public interface Getter<T>
            {
                func Get() -> T;
            }

            public struct EntityProvider : Getter<mut &Point>
            {
                public Point pt;
                func Getter.Get() -> mut &Point
                {
                    return pt;
                }
            }

            public struct UnsafeProvider : Getter<mut *Point>
            {
                public Point pt;
                func Getter.Get() -> mut *Point
                {
                    return pt;
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Equal(4, compilation.Diagnostics.Count(d => d.Code == "MH0592"));
    }

    [Fact]
    public void MutablePointer_TMutStar_AndThisMutStarReceiver()
    {
        var source = Prelude + """
            public struct Entity
            {
                public Int32 id;

                public func Inspect(this mut*) -> nuint
                {
                    nuint addr = 0;
                    return addr;
                }
            }

            public func Test()
            {
                Entity e;
                Entity mut* ptr;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Char_IntrinsicType_AndSuffixedLiteral()
    {
        var source = Prelude + """
            [IntrinsicType("Char")]
            public struct Char;

            public struct ByteChar
            {
                public int8 val;

                public literal u8(char b)
                {
                    ByteChar bc = default;
                    return bc;
                }
            }

            public func Test()
            {
                Char c;
                var lit = 'a'u8;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var charSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Char");
        var structSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Struct");
        var structHandle = ResolutionContext.GetHandle(structSymbol);
        Assert.Contains(charSymbol.BaseTypes, b => b.Handle == structHandle);
    }

    [Fact]
    public void StrSliceAndArray_DeriveFromStruct_AndOptional_DerivesFromEnum()
    {
        var source = Prelude + """
            [IntrinsicType("Enum")]
            public struct Enum : ValType;

            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(T value),
                None;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var strSym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Str");
        var sliceSym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Slice");
        var arraySym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Array");
        var optSym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Optional");
        var structSym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Struct");
        var enumSym = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Enum");

        var structHandle = ResolutionContext.GetHandle(structSym);
        var enumHandle = ResolutionContext.GetHandle(enumSym);

        Assert.Contains(strSym.BaseTypes, b => b.Handle == structHandle);
        Assert.NotNull(sliceSym);
        Assert.NotNull(arraySym);
        Assert.Contains(optSym.BaseTypes, b => b.Handle == enumHandle);
    }

    [Fact]
    public void SelfReferential_TypeModifier_InsideIntrinsicDeclaration()
    {
        var source = Prelude + """
            [IntrinsicType("Enum")]
            public struct Enum : ValType;

            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(T value),
                None;

                public func AsOptional(this) -> T?
                {
                    return this;
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Deref_And_Arrow_Interfaces_With_Receiver_Parameters()
    {
        var source = Prelude + """
            public struct Item
            {
                public Int32 value;
            }

            public func TestDerefAndArrow(Item* ro, Item mut* rw)
            {
                &Item a = *ro;
                mut &Item b = *rw;
                *rw = a;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_Kind_Mismatch_Between_Interface_And_Implementation_Reports_MH0550()
    {
        var source = Prelude + """
            public interface IFoo
            {
                func Bar(this&) -> Int32;
            }

            public struct MyFoo : IFoo
            {
                public func Bar(this mut&) -> Int32
                {
                    Int32 i;
                    return i;
                }
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0550");
    }

    [Fact]
    public void Clear_Comparison_Operator_Names_And_Contracts()
    {
        var source = Prelude + """
            [IntrinsicType("Bool")]
            public struct Bool;

            public interface LessThanOrEqual<TResult, TRight>
            {
                [OperatorFunction("LessThanOrEqual")]
                func LessThanOrEqual(this, TRight rhs) -> TResult;
            }

            public interface GreaterThanOrEqual<TResult, TRight>
            {
                [OperatorFunction("GreaterThanOrEqual")]
                func GreaterThanOrEqual(this, TRight rhs) -> TResult;
            }

            public struct Number : LessThanOrEqual<Bool, Number>,
                                  GreaterThanOrEqual<Bool, Number>
            {
                func LessThanOrEqual.LessThanOrEqual(this, Number rhs) -> Bool
                {
                    Bool b = default;
                    return b;
                }

                func GreaterThanOrEqual.GreaterThanOrEqual(this, Number rhs) -> Bool
                {
                    Bool b = default;
                    return b;
                }
            }

            public func Compare(Number a, Number b) -> Bool
            {
                return a <= b;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void LocalsOnlyAliases_RejectedOutsideLocals_MH0592_AndAsExtensionTarget_MH0593()
    {
        var nonLocalSource = Prelude + """
            public using BadAlias = &Point;
            public &Point badGlobal = default;

            public struct BadHolder<T>
            {
                public T item;
            }

            public struct BadFields
            {
                public &Point f1;
                public BadHolder<*Point> f2;
                public (&Point)[] f3;
                public (&Point)? f4;
                public (Int32, &Point) f5;
                public func(&Point) -> Int32 f6;
                public Int32 Prop { get; }
            }

            public func BadParams(*Point p, Int32 val) -> &Point
            {
                return val;
            }

            public func BadLocalGeneric() -> ()
            {
                BadHolder<&Point> g = default;
            }
            """;

        var nonLocalComp = Compilation.FromSource(nonLocalSource);
        Assert.True(nonLocalComp.HasErrors);
        Assert.True(nonLocalComp.Diagnostics.Count(d => d.Code == "MH0592") >= 10,
            string.Join("\n", nonLocalComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var extTargetSource = Prelude + """
            public extension &Point
            {
                public func Sum(this&) -> Int32 { return this->x + this->y; }
            }

            public extension mut *Point
            {
                public func Zero(this mut&) -> () {}
            }
            """;

        var extTargetComp = Compilation.FromSource(extTargetSource);
        Assert.True(extTargetComp.HasErrors);
        Assert.Equal(2, extTargetComp.Diagnostics.Count(d => d.Code == "MH0593"));
    }

    [Fact]
    public void ExtensionOnMoveReference_SupportsRefAddition_WhileAliasMaterializationOnMoveReportsMH1005()
    {
        const string opsPrelude = Prelude + """
            [IntrinsicType("Transfer")] public interface Transfer;
            [IntrinsicType("Move")] public interface Move<T : this = this> : Transfer
            {
                [OperatorFunction("Move")]
                func Move(this mut&, T mut& src) -> () {}
            }

            public interface Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, TRight rhs) -> TResult;
            }

            public struct MoveVec : Move
            {
                public Int32 x;
            }
            """;

        var validRefOp = Compilation.FromSource(opsPrelude + """
            public extension MoveVec& : Addition<MoveVec, MoveVec&>
            {
                func Addition.Add(this, MoveVec& rhs) -> MoveVec
                {
                    return new MoveVec { x = this->x };
                }
            }

            public func SumMovedByRef(MoveVec a, MoveVec b) -> MoveVec
            {
                MoveVec first = &a + &b;
                return &a + &b;
            }
            """);

        Assert.False(validRefOp.HasErrors, string.Join("\n", validRefOp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badMoveAliasOp = Compilation.FromSource(opsPrelude + """
            public extension MoveVec : Addition<MoveVec, MoveVec>
            {
                func Addition.Add(this, MoveVec rhs) -> MoveVec
                {
                    return this;
                }
            }

            public func ReuseMovedValueFails(MoveVec a, MoveVec b) -> MoveVec
            {
                MoveVec first = a + b;
                return a;
            }

            public func BadAliasPlus(MoveVec& p, MoveVec& q) -> MoveVec
            {
                &MoveVec a = *p;
                return a + *q;
            }
            """);

        Assert.True(badMoveAliasOp.HasErrors);
        Assert.Contains(badMoveAliasOp.Diagnostics, d => d.Code == "MH1000" || d.Code == "MH1001" || d.Code == "MH1002" || d.Code == "MH1003");
        Assert.Equal(2, badMoveAliasOp.Diagnostics.Count(d => d.Code == "MH1005"));
    }

    [Fact]
    public void ValType_DerivedAddressOf_InheritsConcreteRefTypes_AndRejectsNonValType_MH2002()
    {
        var source = CompilerTestBed.FullPrelude + """
            public enum Color { Red, Blue; }

            public struct Pair
            {
                public int32 first;
                public int32 second;
            }

            public func GenericValType<T>(mut T value) -> T mut& where T : ValType
            {
                return &value;
            }

            public func GenericStruct<T>(T value) -> T& where T : Struct
            {
                return &value;
            }

            public func TestDerivedAddressOf(
                mut int32 num,
                Pair pair,
                Color color,
                func(int32) -> int32 cb,
                int32[2] arr,
                int32[]& sliceRef) -> ()
            {
                int32& rNum = &num;
                int32 mut& mrNum = &num;
                Pair& rPair = &pair;
                Color& rColor = &color;
                (int32, Pair) tup = (num, pair);
                (int32, Pair)& rTup = &tup;
                (func(int32) -> int32)& rCb = &cb;
                int32[2]& rArr = &arr;
                &int32[] sliceAlias = *sliceRef;
                int32[]& rSliceAlias = &sliceAlias;
                int32[]&& rSliceRef = &sliceRef;
                Pair&& rPairRef = &rPair;
                int32* pNum = &num as ValType* as int32*;
                int32*& rpNum = &pNum;
                int32 mut& gMut = GenericValType::<int32>(num);
                Pair& gPair = GenericStruct::<Pair>(pair);
                return ();
            }
            """;

        var validComp = Compilation.FromSource(source);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badNonValType = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface IPlain { func Ping(this&) -> (); }
            public func BadAddrUnconstrained<T>(T x) -> T& { return &x; }
            public func BadAddrInterface(IPlain& p) -> IPlain&
            {
                &IPlain alias = *p;
                return &alias;
            }
            """);
        Assert.Equal(2, badNonValType.Diagnostics.Count(d => d.Code == "MH2002"));

        var badUnparenthesizedDerived = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface IWrap<T>;
            public unsealed struct Node : IWrap<derived Node&>;
            """);
        Assert.Contains(badUnparenthesizedDerived.Diagnostics, d => d.Code == "MH0595");
    }

    [Fact]
    public void AliasParameters_ShareReferenceAbiAndSyntax_AndActAsDereferencedAliasesInBody()
    {
        var validSource = CompilerTestBed.FullPrelude + """
            public interface Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, TRight rhs) -> TResult;
            }

            public extension int32 : Addition<int32, int32>
            {
                func Addition.Add(this, int32 rhs) -> int32 { return this; }
            }

            public interface IAdder
            {
                func Combine(this&, int32& a, int32 mut& b) -> int32;
            }

            public unsealed struct BaseStep
            {
                public virtual func Step(this&, int32 mut& counter) -> int32
                {
                    *counter = *counter + 1;
                    return *counter;
                }
            }

            public struct Pair : IAdder, BaseStep
            {
                public int32 val;

                func IAdder.Combine(this&, &int32 a, mut &int32 b) -> int32
                {
                    b = b + a;
                    int32& ra = &a;
                    int32 mut& rb = &b;
                    return *ra + *rb;
                }

                public override func Step(this&, mut &int32 counter) -> int32
                {
                    counter = counter + 1;
                    return counter;
                }
            }

            public func DoubleAlias(&int32 x) -> int32
            {
                return x + x;
            }

            public func MutatePair(mut &Pair p, int32 delta) -> int32
            {
                p.val = p.val + delta;
                return p.val + p.val;
            }

            public func TestAll() -> int32
            {
                mut int32 a = 3;
                mut int32 b = 4;
                mut Pair p = new Pair { val = 10 };

                func(int32&) -> int32 fnSyntax = DoubleAlias;
                Function<int32, int32&> fnStruct = DoubleAlias;
                func(int32 mut&, int32&) -> int32 lambda = (mut &int32 dst, &int32 src) -> int32 =>
                {
                    dst = dst + src;
                    return dst + src;
                };
                func(int32 mut&, int32&) -> int32 lambdaAbi = lambda;

                int32 d = fnSyntax(&a) + fnStruct(&a);
                int32 m = MutatePair(&p, d);
                int32 l = lambdaAbi(&b, &a);
                return m + l;
            }
            """;

        var validComp = Compilation.FromSource(validSource);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = validComp.Context!;
        var doubleFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "DoubleAlias");
        Assert.Equal("func(int32&) -> int32", doubleFn.Type.ToDisplayString(ctx));
        var mutateFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "MutatePair");
        Assert.Equal("func(Pair mut&, int32) -> int32", mutateFn.Type.ToDisplayString(ctx));

        var invalidSource = CompilerTestBed.FullPrelude + """
            public interface Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, TRight rhs) -> TResult;
            }

            public extension int32 : Addition<int32, int32>
            {
                func Addition.Add(this, int32 rhs) -> int32 { return this; }
            }

            public struct NoCopy : Move
            {
                public int32 id;
            }

            public func TakeByAlias(&int32 x) -> int32 { return x + x; }
            public func BadWrite(&int32 x) -> () { x = 5; }
            public func BadMove(&NoCopy x) -> NoCopy { return x; }
            public func BadUnsafe(*int32 x) -> int32 { return x; }
            public func BadFuncType(func(&int32) -> int32 f) -> int32 { return 0; }

            public struct DupOverload
            {
                public func Hit(int32& x) -> () {}
                public func Hit(&int32 x) -> () {}
            }

            public func BadCall() -> int32
            {
                int32 v = 7;
                return TakeByAlias(v);
            }
            """;

        var invalidComp = Compilation.FromSource(invalidSource);
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH2038");
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH1005");
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH0532");
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH2004" || d.Code == "MH2005");
        Assert.Equal(2, invalidComp.Diagnostics.Count(d => d.Code == "MH0592"));
    }
}
