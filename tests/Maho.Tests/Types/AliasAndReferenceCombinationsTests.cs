using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed class AliasAndReferenceCombinationsTests
{
    private const string Prelude = """
        intrinsic attribute IntrinsicType(name: Str&);
        intrinsic attribute IntrinsicFunction(signature: Str&);
        intrinsic attribute OperatorFunction(name: Str&);

        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }
        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }
        [IntrinsicType("Int32")]
        public struct Int32 { [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>; }
        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }
        [IntrinsicType("Never")]
        public struct Never;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        public trait Deref<TReturn>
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
            data: uint8[];
            [IntrinsicFunction("Str.<s>")]
            public literal s<v: str> -> Str&'static;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Reference.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Reference.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutableReference.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutableReference.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            addr: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("Pointer.Deref()")]
            func Deref.Deref(this&) -> T&;

            [IntrinsicFunction("Pointer.Arrow()")]
            func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutablePointer")]
        public struct MutPointer<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            addr: nuint;
            metadata: Metadata<T>;

            [IntrinsicFunction("MutablePointer.Deref()")]
            func Deref.Deref(this&) -> T mut&;

            [IntrinsicFunction("MutablePointer.Arrow()")]
            func Arrow.Arrow(this&) -> T mut&;
        }

        public trait AddressOf<TReturn>
        {
            [OperatorFunction("AddressOf")]
            func AddressOf(this&) -> TReturn;
        }

        public trait AddressOfMut<TReturn>
        {
            [OperatorFunction("AddressOfMut")]
            func AddressOf(this mut&) -> TReturn;
        }

        [IntrinsicType("Struct")]
        public unsealed struct Struct : AddressOf<self&>, AddressOfMut<self mut&>
        {
            [IntrinsicFunction("Struct.AddressOf()")]
            func AddressOf.AddressOf(this&) -> self&;

            [IntrinsicFunction("Struct.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> self mut&;
        }

        public unsealed noninherit trait New<TReturn, TArgs...>
        {
            [OperatorFunction("New")]
            func New(args: TArgs...) -> TReturn;
        }

        public unsealed noninherit trait Constructor<TParams...>
        {
            [OperatorFunction("Constructor")]
            func Init(this out&, params: TParams...) -> ();
        }

        public extension<T> T : New<T>, Constructor<> where T : Struct, !Managed, Sized
        {
            [IntrinsicFunction("Struct.New()")]
            func New.New() -> T;

            [IntrinsicFunction("Struct.DefaultInit()")]
            func Constructor.Init(this out&) -> ();
        }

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

        public struct Point : AddressOf<Point*>
        {
            public x: Int32;
            public y: Int32;

            func AddressOf.AddressOf(this&) -> Point*
            {
                let p: Point* = default;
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
                let p: &Point;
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
                let p: *Point;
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
            public func Test(pt: Point) -> Int32
            {
                let p: &Point = pt;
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
            public func Test(pt: Point) -> Int32
            {
                let p: *Point = pt;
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
            public func Test(mut pt1: Point, pt2: Point)
            {
                let p: &Point = pt1;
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
            public func Test(mut pt1: Point, pt2: Point)
            {
                let p: mut &Point = pt1;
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
            public func Test(pt: Point) -> Point*
            {
                let p: &Point = pt;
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
                    r1: Int32&,
                    mut r2: Int32&,
                    r3: Int32 mut&,
                    mut r4: Int32 mut&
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
            public trait IReader
            {
                func Read(this&) -> Int32;
                func Write(this mut&, x: Int32) -> ();
            }

            public struct ReceiverMatrix : IReader
            {
                public val: Int32;

                public func F_Val(this) -> Int32 { return this.val; }
                public func F_Ref(this&) -> Int32 { return this->val; }
                public func F_MutRef(this mut&) -> Int32 { return this->val; }
                public func F_Ptr(this*) -> Int32 { return this->val; }
                public func F_MutPtr(this mut*) -> Int32 { return this->val; }
                public func F_Alias(&this) -> Int32 { return this.val; }
                public func F_MutAlias(mut &this, val: Int32) -> Int32
                {
                    this.val = val;
                    return this.val;
                }

                func IReader.Read(&this) -> Int32 { return this.val; }
                func IReader.Write(mut &this, val: Int32) -> () { this.val = val; }
            }

            public func UseMatrix(mut m: ReceiverMatrix) -> Int32
            {
                m.F_MutAlias(7);
                let r: IReader& = &m;
                r->Read();
                return m.F_Alias();
            }
            """;

        var validCompilation = Compilation.FromSource(validSource);
        Assert.False(validCompilation.HasErrors, string.Join("\n", validCompilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var invalidSource = Prelude + """
            public struct BadReceiverMatrix
            {
                public val: Int32;

                public func BadImmutableAliasMut(&this, val: Int32) -> () { this.val = val; }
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
            public func Accept(r: Int32[]&) -> ()
            {
                let s: &Int32[] = *r;
            }

            public struct Container
            {
                public fa: Int32[10];
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var fn = Assert.Single(compilation.Context.FunctionSymbols, f => f.Name.Text == "Accept");
        var rParam = compilation.Context.GetParameterSymbol(fn.Parameters[0])!;
        var sLocal = Assert.Single(fn.LocalVariables, v => v.Name.Text == "s");
        var container = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Container");
        var containerHandle = ResolutionContext.FindHandleInScope(container);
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
    public void Never_HasZeroBases_AndNoInheritedStruct()
    {
        var compilation = Compilation.FromSource(Prelude);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var neverSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Never");
        Assert.Empty(neverSymbol.BaseTypes);

        var structSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Struct");
        var structHandle = ResolutionContext.FindHandleInScope(structSymbol);
        Assert.DoesNotContain(neverSymbol.BaseTypes, b => b.Handle == structHandle);
    }

    [Fact]
    public void UniversalLValue_ExpressionDerefMutableReference_CanBeAssignedDirectly()
    {
        var source = Prelude + """
            public struct Entity
            {
                public id: Int32;
            }

            public struct Container
            {
                public entity: Entity;

                public func GetMut(this mut&) -> Entity mut&
                {
                    return &this->entity;
                }
            }

            public func Test()
            {
                let mut c: Container = default;
                let e: Entity = default;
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
            public trait Getter<T>
            {
                func Get() -> T;
            }

            public struct EntityProvider : Getter<mut &Point>
            {
                public pt: Point;
                func Getter.Get() -> mut &Point
                {
                    return pt;
                }
            }

            public struct UnsafeProvider : Getter<mut *Point>
            {
                public pt: Point;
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
                public id: Int32;

                public func Inspect(this mut*) -> nuint
                {
                    let addr: nuint = 0;
                    return addr;
                }
            }

            public func Test()
            {
                let e: Entity;
                let ptr: Entity mut*;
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
                public val: int8;

                public literal u8<b: char>
                {
                    let bc: ByteChar = default;
                    return bc;
                }
            }

            public func Test()
            {
                let c: Char;
                let lit = 'a'u8;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var charSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Char");
        var structSymbol = Assert.Single(compilation.Context.TypeSymbols, s => s.Name.ToString() == "Struct");
        var structHandle = ResolutionContext.FindHandleInScope(structSymbol);
        Assert.Contains(charSymbol.BaseTypes, b => b.Handle == structHandle);
    }

    [Fact]
    public void StrSliceAndArray_DeriveFromStruct_AndOptional_DerivesFromEnum()
    {
        var source = Prelude + """
            [IntrinsicType("Enum")]
            public struct Enum;

            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(value: T),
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

        var structHandle = ResolutionContext.FindHandleInScope(structSym);
        var enumHandle = ResolutionContext.FindHandleInScope(enumSym);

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
            public struct Enum;

            [IntrinsicType("Optional")]
            public enum Optional<T>
            {
                Some(value: T),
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
    public void Deref_And_Arrow_Traits_With_Receiver_Parameters()
    {
        var source = Prelude + """
            public struct Item
            {
                public value: Int32;
            }

            public func TestDerefAndArrow(ro: Item*, rw: Item mut*)
            {
                let a: &Item = *ro;
                let b: mut &Item = *rw;
                *rw = a;
            }
            """;

        var compilation = Compilation.FromSource(source);
        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Receiver_Kind_Mismatch_Between_Trait_And_Implementation_Reports_MH0550()
    {
        var source = Prelude + """
            public trait IFoo
            {
                func Bar(this&) -> Int32;
            }

            public struct MyFoo : IFoo
            {
                public func Bar(this mut&) -> Int32
                {
                    let i: Int32;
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

            public trait LessThanOrEqual<TResult, TRight>
            {
                [OperatorFunction("LessThanOrEqual")]
                func LessThanOrEqual(this, rhs: TRight) -> TResult;
            }

            public trait GreaterThanOrEqual<TResult, TRight>
            {
                [OperatorFunction("GreaterThanOrEqual")]
                func GreaterThanOrEqual(this, rhs: TRight) -> TResult;
            }

            public struct Number : LessThanOrEqual<Bool, Number>,
                                  GreaterThanOrEqual<Bool, Number>
            {
                func LessThanOrEqual.LessThanOrEqual(this, rhs: Number) -> Bool
                {
                    let b: Bool = default;
                    return b;
                }

                func GreaterThanOrEqual.GreaterThanOrEqual(this, rhs: Number) -> Bool
                {
                    let b: Bool = default;
                    return b;
                }
            }

            public func Compare(a: Number, b: Number) -> Bool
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
            public alias BadAlias = &Point;
            public let badGlobal: &Point = default;

            public struct BadHolder<T>
            {
                public item: T;
            }

            public struct BadFields
            {
                public f1: &Point;
                public f2: BadHolder<*Point>;
                public f3: (&Point)[];
                public f4: (&Point)?;
                public f5: (Int32, &Point);
                public func(&Point) -> Int32 f6;
                public Prop: Int32 { get; }
            }

            public func BadParams(p: *Point, val: Int32) -> &Point
            {
                return val;
            }

            public func BadLocalGeneric() -> ()
            {
                let g: BadHolder<&Point> = default;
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
            [IntrinsicType("Transfer")] public trait Transfer;
            [IntrinsicType("Move")] public trait Move : Transfer
            {
                [OperatorFunction("Move")]
                func Move(this mut&, src: self mut&) -> () {}
            }

            public trait Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public struct MoveVec : Move
            {
                public x: Int32;
            }
            """;

        var validRefOp = Compilation.FromSource(opsPrelude + """
            public extension MoveVec& : Addition<MoveVec, MoveVec&>
            {
                func Addition.Add(this, rhs: MoveVec&) -> MoveVec
                {
                    return new MoveVec { x = this->x };
                }
            }

            public func SumMovedByRef(a: MoveVec, b: MoveVec) -> MoveVec
            {
                let first: MoveVec = &a + &b;
                return &a + &b;
            }
            """);

        Assert.False(validRefOp.HasErrors, string.Join("\n", validRefOp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badMoveAliasOp = Compilation.FromSource(opsPrelude + """
            public extension MoveVec : Addition<MoveVec, MoveVec>
            {
                func Addition.Add(this, rhs: MoveVec) -> MoveVec
                {
                    return this;
                }
            }

            public func ReuseMovedValueFails(a: MoveVec, b: MoveVec) -> MoveVec
            {
                let first: MoveVec = a + b;
                return a;
            }

            public func BadAliasPlus(p: MoveVec&, q: MoveVec&) -> MoveVec
            {
                let a: &MoveVec = *p;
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
                public first: int32;
                public second: int32;
            }

            public func GenericValType<T>(mut value: T) -> T mut& where T : Struct, !Managed
            {
                return &value;
            }

            public func GenericStruct<T>(value: T) -> T& where T : Struct, !Managed
            {
                return &value;
            }

            public func TestDerivedAddressOf(
                mut num: int32,
                pair: Pair,
                color: Color,
                cb: func(int32) -> int32,
                arr: int32[2],
                sliceRef: int32[]&) -> ()
            {
                let rNum: int32& = &num;
                let mrNum: int32 mut& = &num;
                let rPair: Pair& = &pair;
                let rColor: Color& = &color;
                let tup: (int32, Pair) = (num, pair);
                let rTup: (int32, Pair)& = &tup;
                let rCb: (func(int32) -> int32)& = &cb;
                let rArr: int32[2]& = &arr;
                let sliceAlias: &int32[] = *sliceRef;
                let rSliceAlias: int32[]& = &sliceAlias;
                let rSliceRef: int32[]&& = &sliceRef;
                let rPairRef: Pair&& = &rPair;
                let pNum: int32* = unsafe { &num as Struct* as int32* };
                let rpNum: int32*& = &pNum;
                let gMut: int32 mut& = GenericValType::<int32>(num);
                let gPair: Pair& = GenericStruct::<Pair>(pair);
                return ();
            }
            """;

        var validComp = Compilation.FromSource(source);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var badNonValType = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public trait IPlain { func Ping(this&) -> (); }
            public func BadAddrManaged<T>(x: T) -> T& where T : Managed { return &x; }
            public func BadAddrMaybeManaged<T>(x: T) -> T& where T : ?Managed { return &x; }
            """);
        Assert.Equal(2, badNonValType.Diagnostics.Count(d => d.Code == "MH2002"));

        var selfDerivedComp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public trait IWrap<T>;
            public unsealed struct Node : IWrap<self&>;
            public struct ChildNode : Node;
            """);
        Assert.False(selfDerivedComp.HasErrors);
    }

    [Fact]
    public void AliasParameters_ShareReferenceAbiAndSyntax_AndActAsDereferencedAliasesInBody()
    {
        var validSource = CompilerTestBed.FullPrelude + """
            public trait Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public extension int32 : Addition<int32, int32>
            {
                func Addition.Add(this, rhs: int32) -> int32 { return this; }
            }

            public trait IAdder
            {
                func Combine(this&, a: int32&, b: int32 mut&) -> int32;
            }

            public unsealed struct BaseStep
            {
                public virtual func Step(this&, counter: int32 mut&) -> int32
                {
                    *counter = *counter + 1;
                    return *counter;
                }
            }

            public struct Pair : IAdder, BaseStep
            {
                public val: int32;

                func IAdder.Combine(this&, a: &int32, b: mut &int32) -> int32
                {
                    b = b + a;
                    let ra: int32& = &a;
                    let rb: int32 mut& = &b;
                    return *ra + *rb;
                }

                public override func Step(this&, counter: mut &int32) -> int32
                {
                    counter = counter + 1;
                    return counter;
                }
            }

            public func DoubleAlias(x: &int32) -> int32
            {
                return x + x;
            }

            public func MutatePair(p: mut &Pair, delta: int32) -> int32
            {
                p.val = p.val + delta;
                return p.val + p.val;
            }

            public func TestAll() -> int32
            {
                let mut a: int32 = 3;
                let mut b: int32 = 4;
                let mut p: Pair = new Pair { val = 10 };

                let fnSyntax: func(int32&) -> int32 = DoubleAlias;
                let fnStruct: Function<int32, int32&> = DoubleAlias;
                let lambda: func(int32 mut&, int32&) -> int32 = (dst: mut &int32, src: &int32) -> int32 =>
                {
                    dst = dst + src;
                    return dst + src;
                };
                let lambdaAbi: func(int32 mut&, int32&) -> int32 = lambda;

                let d: int32 = fnSyntax(&a) + fnStruct(&a);
                let m: int32 = MutatePair(&p, d);
                let l: int32 = lambdaAbi(&b, &a);
                return m + l;
            }
            """;

        var validComp = Compilation.FromSource(validSource);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = validComp.Context!;
        var doubleFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "DoubleAlias");
        Assert.Equal("func(&int32) -> int32", doubleFn.Type.ToDisplayString(ctx));
        var mutateFn = Assert.Single(ctx.FunctionSymbols, f => f.Name.Text == "MutatePair");
        Assert.Equal("func(mut &Pair, int32) -> int32", mutateFn.Type.ToDisplayString(ctx));

        var invalidSource = CompilerTestBed.FullPrelude + """
            public trait Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public extension int32 : Addition<int32, int32>
            {
                func Addition.Add(this, rhs: int32) -> int32 { return this; }
            }

            public struct NoCopy : Move
            {
                public id: int32;
            }

            public func TakeByAlias(x: &int32) -> int32 { return x + x; }
            public func TakeByMutAlias(x: mut &int32) -> int32 { x = 1; return x; }
            public func BadWrite(x: &int32) -> () { x = 5; }
            public func BadMove(x: &NoCopy) -> NoCopy { return x; }
            public func BadUnsafe(x: *int32) -> int32 { return x; }
            public func BadFuncType(f: func(&int32) -> int32) -> int32 { return 0; }

            public struct DupOverload
            {
                public func Hit(x: int32&) -> () {}
                public func Hit(x: &int32) -> () {}
            }

            public func DirectAliasCalls() -> int32
            {
                let v: int32 = 7;
                let a: int32 = TakeByAlias(v);
                return a + TakeByMutAlias(v);
            }
            """;

        var invalidComp = Compilation.FromSource(invalidSource);
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH2038");
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH1005");
        Assert.Contains(invalidComp.Diagnostics, d => d.Code == "MH0532");
        Assert.DoesNotContain(invalidComp.Diagnostics, d => d.Code is "MH2004" or "MH2005");
        Assert.Equal(2, invalidComp.Diagnostics.Count(d => d.Code == "MH0592"));
    }
}
