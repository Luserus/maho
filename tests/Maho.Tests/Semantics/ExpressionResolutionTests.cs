using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class ExpressionResolutionTests
{
    private const string Prelude = """
        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute OperatorFunction(name: Str&);


        public trait LogicalAnd<T> { [OperatorFunction("LogicalAnd")] func LogicalAnd(this, r: bool) -> bool; }
        public trait LogicalOr<T> { [OperatorFunction("LogicalOr")] func LogicalOr(this, r: bool) -> bool; }
        public trait LogicalNot<T> { [OperatorFunction("LogicalNot")] func LogicalNot(this) -> bool; }

        [IntrinsicType("Bool")]
        public struct bool : LogicalAnd<bool>, LogicalOr<bool>, LogicalNot<bool>
        {
            [IntrinsicFunction("Bool.LogicalAnd(Bool)")] func LogicalAnd.LogicalAnd(this, r: bool) -> bool;
            [IntrinsicFunction("Bool.LogicalOr(Bool)")] func LogicalOr.LogicalOr(this, r: bool) -> bool;
            [IntrinsicFunction("Bool.LogicalNot()")] func LogicalNot.LogicalNot(this) -> bool;
        }

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }

        [IntrinsicType("Int16")]
        public struct int16 { [IntrinsicFunction("Int16.<i16>")] public literal i16<v: int>; }

        [IntrinsicType("Int32")]
        public struct int32 : Add<int32, int32>, Sub<int32>, Mul<int32>, Div<int32>, Rem<int32>,
                              BitwiseAnd<int32>, BitwiseOr<int32>, BitwiseXor<int32>, BitwiseNot<int32>,
                              LeftShift<int32>, RightShift<int32>,
                              Eq<int32>, Neq<int32>, Lt<int32>, Le<int32>, Gt<int32>, Ge<int32>
        {
            [IntrinsicFunction("Int32.Add(Int32, Int32)")] func Add.Add(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Subtract(Int32, Int32)")] func Sub.Sub(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Multiply(Int32, Int32)")] func Mul.Mul(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Divide(Int32, Int32)")] func Div.Div(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Remainder(Int32, Int32)")] func Rem.Rem(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.BitwiseAnd(Int32, Int32)")] func BitwiseAnd.BitwiseAnd(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.BitwiseOr(Int32, Int32)")] func BitwiseOr.BitwiseOr(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.BitwiseXor(Int32, Int32)")] func BitwiseXor.BitwiseXor(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.BitwiseNot(Int32)")] func BitwiseNot.BitwiseNot(this) -> int32;
            [IntrinsicFunction("Int32.LeftShift(Int32, Int32)")] func LeftShift.LeftShift(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.RightShift(Int32, Int32)")] func RightShift.RightShift(this, r: int32) -> int32;
            [IntrinsicFunction("Int32.Equals(Int32, Int32)")] func Eq.Eq(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.NotEquals(Int32, Int32)")] func Neq.Neq(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.LessThan(Int32, Int32)")] func Lt.Lt(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.LessThanOrEqual(Int32, Int32)")] func Le.Le(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.GreaterThan(Int32, Int32)")] func Gt.Gt(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.GreaterThanOrEqual(Int32, Int32)")] func Ge.Ge(this, r: int32) -> bool;
            [IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>;
        }

        public trait Add<TRhs, TReturn> { [OperatorFunction("Addition")] func Add(this, r: TRhs) -> TReturn; }
        public trait Sub<T> { [OperatorFunction("Subtraction")] func Sub(this, r: int32) -> int32; }
        public trait Mul<T> { [OperatorFunction("Multiplication")] func Mul(this, r: int32) -> int32; }
        public trait Div<T> { [OperatorFunction("Division")] func Div(this, r: int32) -> int32; }
        public trait Rem<T> { [OperatorFunction("Remainder")] func Rem(this, r: int32) -> int32; }
        public trait BitwiseAnd<T> { [OperatorFunction("BitwiseAnd")] func BitwiseAnd(this, r: int32) -> int32; }
        public trait BitwiseOr<T> { [OperatorFunction("BitwiseOr")] func BitwiseOr(this, r: int32) -> int32; }
        public trait BitwiseXor<T> { [OperatorFunction("BitwiseXor")] func BitwiseXor(this, r: int32) -> int32; }
        public trait BitwiseNot<T> { [OperatorFunction("BitwiseNot")] func BitwiseNot(this) -> int32; }
        public trait LeftShift<T> { [OperatorFunction("LeftShift")] func LeftShift(this, r: int32) -> int32; }
        public trait RightShift<T> { [OperatorFunction("RightShift")] func RightShift(this, r: int32) -> int32; }
        public trait Eq<T> { [OperatorFunction("Equality")] func Eq(this, r: int32) -> bool; }
        public trait Neq<T> { [OperatorFunction("Inequality")] func Neq(this, r: int32) -> bool; }
        public trait Lt<T> { [OperatorFunction("LessThan")] func Lt(this, r: int32) -> bool; }
        public trait Le<T> { [OperatorFunction("LessThanOrEqual")] func Le(this, r: int32) -> bool; }
        public trait Gt<T> { [OperatorFunction("GreaterThan")] func Gt(this, r: int32) -> bool; }
        public trait Ge<T> { [OperatorFunction("GreaterThanOrEqual")] func Ge(this, r: int32) -> bool; }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64<v: int>; }

        [IntrinsicType("UInt32")]
        public struct uint32 { [IntrinsicFunction("UInt32.<u32>")] public literal u32<v: int>; }

        [IntrinsicType("Float32")]
        public struct float32 { [IntrinsicFunction("Float32.<f32>")] public literal f32<v: float>; }

        [IntrinsicType("Float64")]
        public struct float64 { [IntrinsicFunction("Float64.<f64>")] public literal f64<v: float>; }

        [IntrinsicType("Char")]
        public struct char { [IntrinsicFunction("Char.<c>")] public literal c<v: char>; }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        public trait Deref<TReturn>
        {
            [OperatorFunction("Dereference")]
            func Deref(this&) -> TReturn;
        }

        public trait Arrow<TReturn>
        {
            [OperatorFunction("IndirectMemberAccess")]
            func Arrow(this&) -> TReturn;
        }

        [IntrinsicType("Reference")]
        public struct Reference<T> : Arrow<T&>, Deref<T&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
            [IntrinsicFunction("Reference.Deref()")] func Deref.Deref(this&) -> T&;
            [IntrinsicFunction("Reference.Arrow()")] func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutReference<T> : Arrow<T mut&>, Deref<T mut&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
            [IntrinsicFunction("MutableReference.Deref()")] func Deref.Deref(this&) -> T mut&;
            [IntrinsicFunction("MutableReference.Arrow()")] func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("OutReference")]
        public struct OutReference<T> : Arrow<T out&>, Deref<T out&> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
            [IntrinsicFunction("OutReference.Deref()")] func Deref.Deref(this&) -> T out&;
            [IntrinsicFunction("OutReference.Arrow()")] func Arrow.Arrow(this&) -> T out&;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            data: uint8[];
            [IntrinsicFunction("Str.<s>")]
            public literal s<v: str> -> Str&'static;
        }
        intrinsic attribute IntrinsicFunction(signature: Str&);

        [IntrinsicType("Pointer")]
        public struct Pointer<T> where T : ?Sized, ?Managed
        {
            addr: nuint;
            metadata: Metadata<T>;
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

        public trait Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> Tuple<T...>;
        }

        public trait DeconstructMut<T...>
        {
            [OperatorFunction("DeconstructMut")]
            func Deconstruct(this mut&) -> Tuple<T...>;
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : Deconstruct<T...>, DeconstructMut<T...>
        {
            [IntrinsicFunction("Tuple.Deconstruct()")]
            func Deconstruct.Deconstruct(this&) -> Tuple<T...>;

            [IntrinsicFunction("Tuple.DeconstructMut()")]
            func DeconstructMut.Deconstruct(this mut&) -> Tuple<T...>;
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

        """;

    [Fact]
    public void Inference_Variables_InferredFromLiterals()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let a = 42;
                    let b = true;
                    let c = "hello";
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context!;
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Int32, out var hInt32));
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Bool, out var hBool));

        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var scope = context.GetSyntaxScope(funcBody, context.Scopes[0]);

        var symA = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("a"))][0].Symbol);
        Assert.Equal(hInt32, symA.Type.Handle);

        var symB = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("b"))][0].Symbol);
        Assert.Equal(hBool, symB.Type.Handle);
    }

    [Fact]
    public void Inference_TupleDestructuring_InfersEachElement()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let (x, y) = (10, true);
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context!;
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Int32, out var hInt32));
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Bool, out var hBool));

        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var scope = context.GetSyntaxScope(funcBody, context.Scopes[0]);

        var symX = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("x"))][0].Symbol);
        Assert.Equal(hInt32, symX.Type.Handle);

        var symY = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("y"))][0].Symbol);
        Assert.Equal(hBool, symY.Type.Handle);
    }

    [Fact]
    public void Void_UnitType_UsableInVariablesAndExpressions()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Helper() -> ()
                {
                    return;
                }

                public func Test() -> ()
                {
                    let v: () = Helper();
                    let inferredVoid = v;
                    return inferredVoid;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void PrimitiveOperators_Arithmetic_Bitwise_Comparison_Logic()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let add = 10 + 20;
                    let sub = 30 - 5;
                    let mul = 4 * 2;
                    let div = 100 / 10;
                    let rem = 17 % 5;

                    let lt = 10 < 20;
                    let le = 10 <= 20;
                    let gt = 10 > 20;
                    let ge = 10 >= 20;
                    let eq = 10 == 10;
                    let ne = 10 != 10;

                    let and = true && false;
                    let or = true || false;
                    let not = !true;

                    let band = 10 & 2;
                    let bor = 10 | 2;
                    let bxor = 10 ^ 2;
                    let bnot = ~10;
                    let shl = 1 << 2;
                    let shr = 8 >> 1;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
    }

    [Fact]
    public void OperatorOverload_ExplicitTrait_ResolvesCorrectly()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Vector : Add<Vector, Vector>
            {
                public X: int32;
                public Y: int32;

                func Add.Add(this, right: Vector) -> Vector
                {
                    let result: Vector = default;
                    return result;
                }
            }

            public struct Host
            {
                public func Test(a: Vector, b: Vector) -> Vector
                {
                    return a + b;
                }
            }
            """);

        Assert.False(compilation.HasErrors);
        var context = compilation.Context!;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var retStmt = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var bin = Assert.IsType<BinaryExpression>(retStmt.Statement.Expression);

        Assert.True(context.ResolvedTree.TryGetReference(bin, out var boundHandle));
        var boundMethod = Assert.IsAssignableFrom<FunctionSymbol>(context.GetSymbol(boundHandle));
        Assert.True(boundMethod.Flags.HasFlag(FunctionFlags.TraitScoped));
        Assert.Equal("Add", boundMethod.ExplicitTraitName?.Last.Text);
    }

    [Fact]
    public void OperatorOverload_HeterogeneousOperandsAndConstraint_ResolvesWithThisReceiver()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public extension float32 : Add<int32, float32>
            {
                func Add.Add(this, rhs: int32) -> float32 { return this; }
            }

            public func AddScalar<T, R>(lhs: T, rhs: int32) -> R where T : Add<int32, R>
            {
                return lhs + rhs;
            }

            public func Test(f: float32, i: int32) -> float32
            {
                let direct: float32 = f + i;
                let generic: float32 = AddScalar::<float32, float32>(direct, i);
                return generic;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void AsCast_UnrelatedTypesAndMissingTraitConformance_ReportsMH2045()
    {
        var invalidComp = CompilerTestBed.CompileWithPrelude("""
            public trait IUnused
            {
                func Ping(this&) -> int32;
            }

            public struct Plain
            {
                public v: int32;
            }

            public func BadStrToBox(s: Str&) -> Box<Str>
            {
                return s as Box<Str>;
            }

            public func BadPrimitive(n: int32) -> bool
            {
                return n as bool;
            }

            public func BadBareTrait(p: Plain) -> IUnused
            {
                return p as IUnused;
            }

            public func BadRefTrait(p: Plain&) -> IUnused&
            {
                return p as IUnused&;
            }

            public func BadConstPtrToMutPtr(p: int32*) -> int32 mut*
            {
                return p as int32 mut*;
            }
            """);

        Assert.True(invalidComp.HasErrors);
        Assert.Equal(5, invalidComp.Diagnostics.Count(d => d.Code == "MH2045"));
    }

    [Fact]
    public void AsCast_ValidExplicitCast_MutBorrowToMutPtr_And_StringLiteral_Succeed()
    {
        var validComp = CompilerTestBed.CompileWithPrelude("""
            public trait ExplicitCastToSlice : ExplicitCast<uint8[]&>;

            public extension Str : ExplicitCast<uint8[]&>
            {
                func ExplicitCast.Cast(this&) -> uint8[]&
                {
                    return &this->data;
                }
            }

            public extension MutReference<nuint> : ExplicitCast<nuint mut*>
            {
                func ExplicitCast.Cast(this&) -> nuint mut*
                {
                    return default;
                }
            }

            public func TakeMutPtr(ptr: nuint mut*) -> () {}
            public func TakeSlice(bytes: uint8[]&) -> () {}

            public func ValidCasts() -> ()
            {
                let mut h: nuint = 0;
                TakeMutPtr((&h) as nuint mut*);
                TakeSlice("abc" as uint8[]&);
            }
            """);

        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Diagnostic_BinaryTypeMismatch_ReportsMH2001()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 10 + true;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2001");
    }

    [Fact]
    public void Diagnostic_UnaryTypeMismatch_ReportsMH2002()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = -true;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2002");
    }

    [Fact]
    public void Diagnostic_AssignmentTypeMismatch_ReportsMH2003()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x: int32 = true;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2003");
    }

    [Fact]
    public void Diagnostic_ArgumentTypeMismatch_ReportsMH2004()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Foo(x: int32) -> () { }

                public func Test() -> ()
                {
                    Foo(true);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2004");
    }

    [Fact]
    public void Diagnostic_ArgumentCountMismatch_ReportsMH2005()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Foo(x: int32, y: int32) -> () { }

                public func Test() -> ()
                {
                    Foo(1);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2005");
    }

    [Fact]
    public void Diagnostic_ReturnTypeMismatch_ReportsMH2006()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> int32
                {
                    return true;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2006");
    }

    [Fact]
    public void Diagnostic_ConditionTypeMismatch_ReportsMH2007()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    if (42)
                    {
                    }
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2007");
    }

    [Fact]
    public void UnusedLazyLet_ResolvesToUnitWithWarning_AndNoMH2008()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.DoesNotContain(compilation.Diagnostics, d => d.Code == "MH2008");
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH3005");
        var local = Assert.Single(compilation.Context!.LocalVariableSymbols, l => l.Name.Text == "x");
        Assert.True(local.Type.IsEmptyTuple);
    }

    [Fact]
    public void Phase1_LazyLetAndUnifiedLiteralInference_AllEdgeCases()
    {
        var validComp = Compilation.FromSource($$"""
            {{Prelude}}

            public func TakeI64(v: int64) -> int64 { return v; }
            public func TakeInt(v: int32) -> int32 { return v; }

            public func OrderIndependent() -> int64
            {
                let x;
                x = 10;
                return TakeI64(x);
            }

            public func DivergingBranch(cond: bool) -> int32
            {
                let x;
                if (cond) { x = 5; } else { return 0; }
                return TakeInt(x);
            }

            public func LiteralAliasing() -> int64
            {
                let x = 10;
                let y = x;
                return TakeI64(y);
            }
            """);
        Assert.False(validComp.HasErrors, string.Join("\n", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var uninitRead = Compilation.FromSource($$"""
            {{Prelude}}
            public func TakeI64(v: int64) -> int64 { return v; }
            public func UseBeforeAssign() -> int64
            {
                let x;
                let r = TakeI64(x);
                x = 42;
                return r;
            }
            """);
        Assert.Contains(uninitRead.Diagnostics, d => d.Code == "MH1000");
        Assert.DoesNotContain(uninitRead.Diagnostics, d => d.Code == "MH2008");

        var occursCheck = Compilation.FromSource($$"""
            {{Prelude}}
            public func Cyclic() -> ()
            {
                let x;
                x = [x];
            }
            """);
        Assert.Contains(occursCheck.Diagnostics, d => d.Code == "MH0633");

        var literalKindConflict = Compilation.FromSource($$"""
            {{Prelude}}
            public func MixedBranches(cond: bool) -> ()
            {
                let x;
                if (cond) { x = 1; } else { x = 2.0; }
            }
            """);
        Assert.True(literalKindConflict.HasErrors);
        Assert.Contains(literalKindConflict.Diagnostics, d => d.Code == "MH2003");

        var orderConflict = Compilation.FromSource($$"""
            {{Prelude}}
            public func TakeI64(v: int64) -> () {}
            public func TakeI32(v: int32) -> () {}
            public func Conflict() -> ()
            {
                let x = 10;
                let y = x;
                TakeI64(y);
                TakeI32(x);
            }
            """);
        Assert.True(orderConflict.HasErrors);
    }

    [Fact]
    public void Diagnostic_CannotAssignToNonLValue_ReportsMH2009()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    10 = 20;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2009");
    }

    [Fact]
    public void Diagnostic_TupleDestructureMismatch_ReportsMH2010()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let (a, b) = 42;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2010");
    }

    [Fact]
    public void Diagnostic_UntaggedSumTypeMatch_ReportsMH0606()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public untagged union UntaggedData { v0: int32, v1: bool }

            public struct Host
            {
                public func Test(d: untagged UntaggedData) -> ()
                {
                    match (d)
                    {
                        val: int32 => {},
                        _ => {}
                    }
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0606");
    }

    [Fact]
    public void EmptyTuple_AndGenericTupleZeroArgs_AreEquivalentAndCreatable()
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct Host
            {
                public func MakeEmpty() -> Tuple<>
                {
                    return ();
                }

                public func MakeViaNew() -> ()
                {
                    return new Tuple<>();
                }

                public func Run() -> ()
                {
                    let mut t1: Tuple<>;
                    let t2: Tuple<> = ();
                    let mut t3: () = t2;
                    let t4: Tuple<> = new Tuple<>();
                    let t5 = new Tuple<>();
                    t1 = t4;
                    t3 = t5;
                    let t6 = MakeEmpty();
                    t1 = t6;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = compilation.Context!;
        foreach (var name in new[] { "t1", "t2", "t3", "t4", "t5", "t6" })
        {
            var local = Assert.Single(ctx.LocalVariableSymbols, v => v.Name.Text == name);
            Assert.True(local.Type.IsEmptyTuple);
            Assert.Equal("Tuple<>", local.Type.ToQualifiedString(ctx, includeModule: true));
        }
    }

    [Fact]
    public void AddressOfMutOperator_ExplicitAmpersandMut_InfersMutableRef_AndEnforcesWritability()
    {
        var validComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct Boxed
            {
                public val: int32;
            }

            public func MutateViaAlias(a: mut &int32) -> int32 mut&
            {
                return &mut a;
            }

            public func Run() -> ()
            {
                let mut x: int32 = 10;
                let mr = &mut x;
                *mr = 20;

                let mut b: Boxed = new Boxed { val = 5 };
                let mf = &mut b.val;
                *mf = 42;
            }
            """);

        Assert.False(validComp.HasErrors, string.Join("; ", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = validComp.Context!;
        var mrSym = Assert.Single(ctx.LocalVariableSymbols, v => v.Name.Text == "mr");
        var mrRef = Assert.IsType<ReferenceSemanticType>(mrSym.Type.SpecialType);
        Assert.True(mrRef.IsMutable);
        var mfSym = Assert.Single(ctx.LocalVariableSymbols, v => v.Name.Text == "mf");
        var mfRef = Assert.IsType<ReferenceSemanticType>(mfSym.Type.SpecialType);
        Assert.True(mfRef.IsMutable);

        var badImmComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func BadImm(imm: int32, immAlias: &int32) -> ()
            {
                let r1 = &mut imm;
                let r2 = &mut immAlias;
            }
            """);

        Assert.True(badImmComp.HasErrors);
        Assert.Equal(2, badImmComp.Diagnostics.Count(d => d.Code == "MH2038"));

        var badNonLValueComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func BadRValue() -> ()
            {
                let r = &mut 5;
            }
            """);

        Assert.True(badNonLValueComp.HasErrors);
        Assert.Contains(badNonLValueComp.Diagnostics, d => d.Code == "MH2009");

        var noAddrMutComp = Compilation.FromSource("""
            [IntrinsicType("Layout")] public trait Layout;
            [IntrinsicType("Sized")] public trait Sized : Layout;
            [IntrinsicType("Managed")] public trait Managed : Layout;
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);

            public trait AddressOf<TReturn>
            {
                [OperatorFunction("AddressOf")]
                func AddressOf(this&) -> TReturn;
            }

            [IntrinsicType("Struct")]
            public unsealed struct Struct;
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : ?Sized, ?Managed;
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("Reference")]
            public struct Reference<T> where T : ?Sized, !Managed
            {
                raw: nuint;
                metadata: Metadata<T>;
            }
            [IntrinsicType("MutableReference")]
            public struct MutReference<T> where T : ?Sized, !Managed
            {
                raw: nuint;
                metadata: Metadata<T>;
            }

            public struct OnlyImm : AddressOf<OnlyImm&>
            {
                func AddressOf.AddressOf(this&) -> OnlyImm& { return default; }
            }

            public func Test(mut o: OnlyImm) -> ()
            {
                let r = &mut o;
            }
            """);

        Assert.True(noAddrMutComp.HasErrors);
        Assert.Contains(noAddrMutComp.Diagnostics, d => d.Code == "MH2002");
    }

    [Fact]
    public void Tuples_StructuralEqualityAndMemberAccess_ExposeItemForUnnamedAndHideForNamed()
    {
        var validComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func Run() -> int32
            {
                let named: (a: int32, b: bool) = (10, true);
                let renamed: (x: int32, y: bool) = named;
                let mut unnamed: (int32, bool) = renamed;
                let genericTuple: Tuple<int32, bool> = unnamed;
                unnamed.item1 = 20;

                let inferredUnnamed = (30, false);
                let customNamed: (item2: int32, item1: bool) = (1, false);
                let s1: int32 = named.a;
                let s2: int32 = renamed.x;
                let s3: int32 = genericTuple.item1;
                let s4: int32 = inferredUnnamed.item1;
                let s5: int32 = customNamed.item2;
                return s5;
            }
            """);

        Assert.False(validComp.HasErrors, string.Join("; ", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var hiddenItemComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func Bad() -> int32
            {
                let named: (a: int32, b: bool) = (10, true);
                return named.item1;
            }
            """);

        Assert.True(hiddenItemComp.HasErrors);
        Assert.Contains(hiddenItemComp.Diagnostics, d => d.Code == "MH2014");
    }

    [Fact]
    public void GenericIndexer_Tuple_And_PackUnpacking_And_BoundsCheck()
    {
        var validComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct PackBox<TElements...>
            {
                public val...: TElements...;
            }

            public func Run() -> int32
            {
                let tup: (int32, bool) = (10, true);
                let r0: int32& = tup<0>;
                let r1: bool& = tup<1>;

                let mut mt: (int32, bool) = (1, false);
                mt<0> = 42;
                mt<1> = true;

                let b: PackBox<int32, bool> = default;
                let x0: int32 = b.val1;
                let x1: bool = b.val2;
                let v0: int32 = *r0;
                return v0;
            }
            """);

        Assert.False(validComp.HasErrors, string.Join("; ", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var oobComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func Bad() -> int32
            {
                let tup: (int32, bool) = (10, true);
                return tup<5>;
            }
            """);

        Assert.True(oobComp.HasErrors);
        Assert.Contains(oobComp.Diagnostics, d => d.Code == "MH0600");
    }

    [Fact]
    public void GenericIndexer_CustomMap_GenericGetAndGenericSet_MultiAnyKeys()
    {
        var validComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct KeyedMap : GenericGet<int32, 10, "hello">, GenericSet<int32, 10, "hello">
            {
                stored: int32;
                func GenericGet.Get(this&) -> int32 { return this.stored; }
                func GenericSet.Set(this mut&, value: int32) { this.stored = value; }
            }

            public func Run() -> int32
            {
                let mut ob: KeyedMap = default;
                ob<10, "hello"> = 99;
                return ob<10, "hello">;
            }
            """);

        Assert.False(validComp.HasErrors, string.Join("; ", validComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void AnyGenericParameter_And_VariadicFieldConflict_Validation()
    {
        var badAnyComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func Bad<K : any>(x: K) -> K
            {
                return x;
            }
            """);

        Assert.True(badAnyComp.HasErrors);
        Assert.Contains(badAnyComp.Diagnostics, d => d.Code == "MH0599");

        var badConflictComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public struct BadBox<T...>
            {
                public val...: T...;
                public val10: int32;
            }
            """);

        Assert.True(badConflictComp.HasErrors);
        Assert.Contains(badConflictComp.Diagnostics, d => d.Code == "MH0601");
    }

    private const string RangeIndexPrelude = """
        namespace Std;

        public unsealed trait ImplicitCast<TTarget>
        {
            [OperatorFunction("ImplicitCast")]
            func ImplicitCast(this&) -> TTarget;
        }

        public unsealed trait Subtraction<TRhs, TReturn>
        {
            [OperatorFunction("Subtraction")]
            func Subtract(this, other: TRhs) -> TReturn;
        }

        public extension nuint : Subtraction<nuint, nuint>
        {
            [IntrinsicFunction("NUInt.Subtract(NUInt, NUInt)")]
            func Subtraction.Subtract(this, other: nuint) -> nuint;
        }

        public unsealed trait ResolveIndex<T>
        {
            func Resolve(this&, length: T) -> T;
        }

        public struct Index<T, FromEnd: const bool = false> : Constructor<T>
            where T : Struct, Sized
        {
            public value: T;
            func Constructor.Init(this out&, value: T) -> ()
            {
                this.value = value;
            }
            public func IsFromEnd(this&) -> bool => FromEnd;
        }

        public extension Index<nuint, false> : ResolveIndex<nuint>
        {
            func ResolveIndex.Resolve(this&, length: nuint) -> nuint => this.value;
        }

        public extension Index<nuint, true> : ResolveIndex<nuint>
        {
            func ResolveIndex.Resolve(this&, length: nuint) -> nuint => length - this.value;
        }

        public unsealed trait RangeBounds<T>
        {
            func ResolveRange(this&, length: T) -> (T, T);
        }

        [IntrinsicType("Range")]
        public struct Range<TStart, TEnd = TStart>
        {
            public start: TStart;
            public end: TEnd;
            public func StepBy<TStep>(this, step: TStep) -> SteppingRange<TStart, TEnd, TStep>
            {
                return new SteppingRange<TStart, TEnd, TStep> { start = this.start, end = this.end, step = step };
            }
        }

        [IntrinsicType("RangeInclusive")]
        public struct RangeInclusive<TStart, TEnd = TStart>
        {
            public start: TStart;
            public end: TEnd;
            public func StepBy<TStep>(this, step: TStep) -> SteppingRangeInclusive<TStart, TEnd, TStep>
            {
                return new SteppingRangeInclusive<TStart, TEnd, TStep> { start = this.start, end = this.end, step = step };
            }
        }

        [IntrinsicType("RangeFrom")]
        public struct RangeFrom<TStart>
        {
            public start: TStart;
        }

        [IntrinsicType("RangeTo")]
        public struct RangeTo<TEnd>
        {
            public end: TEnd;
        }

        [IntrinsicType("RangeToInclusive")]
        public struct RangeToInclusive<TEnd>
        {
            public end: TEnd;
        }

        [IntrinsicType("RangeFull")]
        public struct RangeFull;

        [IntrinsicType("SteppingRange")]
        public struct SteppingRange<TStart, TEnd, TStep>
        {
            public start: TStart;
            public end: TEnd;
            public step: TStep;
        }

        [IntrinsicType("SteppingRangeInclusive")]
        public struct SteppingRangeInclusive<TStart, TEnd, TStep>
        {
            public start: TStart;
            public end: TEnd;
            public step: TStep;
        }

        public extension<S, E> Range<S, E> : RangeBounds<nuint>
            where S : ResolveIndex<nuint>
            where E : ResolveIndex<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (this.start.Resolve(length), this.end.Resolve(length));
            }
        }

        public extension<S, E> RangeInclusive<S, E> : RangeBounds<nuint>
            where S : ResolveIndex<nuint>
            where E : ResolveIndex<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (this.start.Resolve(length), this.end.Resolve(length));
            }
        }

        public extension<S> RangeFrom<S> : RangeBounds<nuint>
            where S : ResolveIndex<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (this.start.Resolve(length), length);
            }
        }

        public extension<E> RangeTo<E> : RangeBounds<nuint>
            where E : ResolveIndex<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (0, this.end.Resolve(length));
            }
        }

        public extension<E> RangeToInclusive<E> : RangeBounds<nuint>
            where E : ResolveIndex<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (0, this.end.Resolve(length));
            }
        }

        public extension RangeFull : RangeBounds<nuint>
        {
            func RangeBounds.ResolveRange(this&, length: nuint) -> (nuint, nuint)
            {
                return (0, length);
            }
        }

        public extension nuint : ResolveIndex<nuint>, ImplicitCast<Index<nuint, false>>
        {
            func ResolveIndex.Resolve(this&, length: nuint) -> nuint => *this;
            func ImplicitCast.ImplicitCast(this&) -> Index<nuint, false> => new Index<nuint, false>(*this);
        }
        """;

    [Fact]
    public void RangeAndIndex_AllSliceAndFromEndCombinations_AndTupleDestructuring_Succeed()
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            {{RangeIndexPrelude}}

            public func SliceAll(arr: int32[]&, a: nuint, b: nuint) -> ()
            {
                let e1: int32 = arr[0];
                let e2: int32 = arr[^1];
                let idx: Index<nuint, false> = a;
                let e3: int32 = arr[idx];

                let s1: int32[]& = arr[a..b];
                let s2: int32[]& = arr[a..^b];
                let s3: int32[]& = arr[^a..b];
                let s4: int32[]& = arr[^a..^b];
                let s5: int32[]& = arr[a..=b];
                let s6: int32[]& = arr[a..];
                let s7: int32[]& = arr[..b];
                let s8: int32[]& = arr[..=b];
                let s9: int32[]& = arr[..];

                let st1: SteppingRange<int32, int32, int32> = 0..10..2;
                let st2: SteppingRangeInclusive<int32, int32, int32> = 0..=10..2;
                let st3: SteppingRange<int32, int32, int32> = ..10..2;
                let st4: SteppingRangeInclusive<int32, int32, int32> = ..=10..2;

                let r = a..b;
                let (from, to) = ResolveBounds(r, 10);
                let _unused: nuint = from;
                let _unused2: nuint = to;
            }

            public func ResolveBounds<R>(range: R, length: nuint) -> (nuint, nuint)
                where R : RangeBounds<nuint>
            {
                let (from, to) = range.ResolveRange(length);
                return (from, to);
            }
            """);

        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Theory]
    [InlineData("arr[(0..10).StepBy(2)]")]
    [InlineData("arr[0..10..2]")]
    [InlineData("arr[0..=10..2]")]
    public void RangeAndIndex_SteppingRangeSlicing_IsRejectedAtCompileTime(string expr)
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            {{RangeIndexPrelude}}

            public func Bad(arr: int32[]&) -> ()
            {
                let s = {{expr}};
            }
            """);

        Assert.True(comp.HasErrors, $"Expected compile-time error for {expr}");
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2001");
    }

    [Fact]
    public void CompoundAssignment_AllTenOperators_ResolveOnPrimitives_AndRejectMismatchedTypes()
    {
        var valid = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public func CheckAll() -> ()
            {
                let mut x: Int32 = 10;
                x += 5;
                x -= 2;
                x *= 3;
                x /= 2;
                x %= 7;
                x &= 15;
                x |= 4;
                x ^= 1;
                x <<= 2;
                x >>= 1;

                let mut b: Bool = true;
                b &= false;
                b |= true;
                b ^= true;

                let mut f: Float32 = 1.0;
                f += 2.0;
                f -= 1.0;
                f *= 3.0;
                f /= 2.0;
                f %= 2.0;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var bad = CompilerTestBed.CompileWithStdCore("""
            using Std;

            public func CheckBad() -> ()
            {
                let mut sum: Int32 = 0;
                let n: NUInt = 10;
                sum += n;
            }
            """);

        Assert.True(bad.HasErrors);
        Assert.Contains(bad.Diagnostics, d => d.Code == "MH2001");
    }

    [Fact]
    public void CompoundAssignment_ReportsTypeMismatchWhenUnderlyingOperatorMissing()
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func Bad() -> ()
            {
                let mut sum: int32 = 0;
                let n: nuint = 10;
                sum += n;
            }
            """);

        Assert.True(comp.HasErrors);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2001");
    }

    [Fact]
    public void CompoundAssignment_RequiresExplicitAdditionAssignment_NotAddition()
    {
        var missing = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public unsealed trait Addition<TResult, TRight>
            {
                [OperatorFunction("Addition")]
                func Add(this, rhs: TRight) -> TResult;
            }

            public struct Vec2 : Addition<Vec2, int32>
            {
                public x: int32;
                func Addition.Add(this, rhs: int32) -> Vec2 => new Vec2 { x = rhs };
            }

            public func Bad() -> ()
            {
                let mut v = new Vec2 { x = 1 };
                v += 2;
            }
            """);

        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, d => d.Code == "MH2001");

        var valid = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public unsealed trait AdditionAssignment<TRight>
            {
                [OperatorFunction("AdditionAssignment")]
                func AddAssign(this mut&, rhs: TRight) -> ();
            }

            public struct Vec2 : AdditionAssignment<int32>
            {
                public x: int32;
                func AdditionAssignment.AddAssign(this mut&, rhs: int32) -> ()
                {
                    this->x = rhs;
                }
            }

            public func Good() -> ()
            {
                let mut v = new Vec2 { x = 1 };
                let x: int32 = 2;
                v += 2;
                v += x;
            }
            """);

        Assert.False(valid.HasErrors, string.Join("\n", valid.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void RangeAndIndex_UnconstrainedLiterals_CollapseToInt32_AndRequireUserResolveIndexForIndexer()
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            {{RangeIndexPrelude}}

            public struct CustomBuf
            {
                public data: int32[];
            }

            public extension<I> CustomBuf : IndexerGetter<I, int32> where I : ResolveIndex<nuint>
            {
                func IndexerGetter.Get(this&, index: I) -> int32 => 0;
            }

            public func Check(buf: CustomBuf&) -> ()
            {
                let r: Range<int32, int32> = 1..10;
                let rInc: RangeInclusive<int32, int32> = 1..=10;
                let fe: Index<int32, true> = ^1;
                let badIdx: int32 = buf[0];
                let badFromEnd: int32 = buf[^1];
            }
            """);

        Assert.True(comp.HasErrors);
        Assert.Contains(comp.Diagnostics, d => d.Code == "MH2001");
    }

    [Fact]
    public void RangeAndIndex_NestedRangeCustomContainer_IsRejectedByRangeBoundsConstraint()
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            {{RangeIndexPrelude}}

            public struct CustomBuf
            {
                public data: int32[];
            }

            public extension CustomBuf
            {
                public func SliceWith<R>(this&, range: R) -> ()
                    where R : RangeBounds<nuint>
                {
                    let (start, end) = range.ResolveRange(10);
                }
            }

            public func Bad(buf: CustomBuf&) -> ()
            {
                buf.SliceWith((0..5)..2);
            }
            """);

        Assert.True(comp.HasErrors, "Expected compile-time error for (0..5)..2 passed to RangeBounds<nuint>");
        Assert.DoesNotContain(comp.Diagnostics, d => d.Code == "MH0565");
        Assert.Contains(comp.Diagnostics, d => d.Message.Contains("RangeBounds") || d.Code == "MH2003" || d.Code == "MH2004" || d.Code == "MH0562");
    }

    [Fact]
    public void TupleLiteralInference_PropagatesExpectedTypesAndCollapsesElements()
    {
        var comp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            [IntrinsicType("Float32")]
            public struct float32
            {
                [IntrinsicFunction("Float32.<f32>")]
                public literal f32<v: float>;
            }

            public func TakeTuple(pair: (nuint, int64)) -> (nuint, int64)
            {
                return (0, pair<1>);
            }

            public func Test() -> (nuint, int64)
            {
                let a: (nuint, int64) = (1, 2);
                let b: ((nuint, float32), nuint) = ((3, 4.5), 5);
                let _c = TakeTuple((6, 7));
                return (0, 8);
            }
            """);

        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var ctx = comp.Context!;
        var testFn = comp.SyntaxTrees[0].Root.Members.OfType<TopLevelFunctionDeclaration>()
            .First(f => f.Function.Signature.Identifier.ToString() == "Test");
        var body = Assert.IsType<FunctionBlockBody>(testFn.Function.Body);

        var declA = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[0]);
        var tupA = Assert.IsType<TupleExpression>(declA.Declaration.Declarator.Initializer!.Initializer);
        Assert.Equal("nuint", ctx.GetRequiredExpressionType(tupA.Arguments[0]).ToQualifiedString(ctx));
        Assert.Equal("int64", ctx.GetRequiredExpressionType(tupA.Arguments[1]).ToQualifiedString(ctx));

        var declB = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[1]);
        var tupB = Assert.IsType<TupleExpression>(declB.Declaration.Declarator.Initializer!.Initializer);
        var innerB = Assert.IsType<TupleExpression>(tupB.Arguments[0]);
        Assert.Equal("nuint", ctx.GetRequiredExpressionType(innerB.Arguments[0]).ToQualifiedString(ctx));
        Assert.Equal("float32", ctx.GetRequiredExpressionType(innerB.Arguments[1]).ToQualifiedString(ctx));
        Assert.Equal("nuint", ctx.GetRequiredExpressionType(tupB.Arguments[1]).ToQualifiedString(ctx));

        var callC = Assert.IsType<CallExpression>(Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[2]).Declaration.Declarator.Initializer!.Initializer);
        var tupC = Assert.IsType<TupleExpression>(Assert.Single(callC.Arguments));
        Assert.Equal("nuint", ctx.GetRequiredExpressionType(tupC.Arguments[0]).ToQualifiedString(ctx));
        Assert.Equal("int64", ctx.GetRequiredExpressionType(tupC.Arguments[1]).ToQualifiedString(ctx));

        var ret = Assert.IsType<LocalReturnStatement>(body.Locals[3]);
        var tupRet = Assert.IsType<TupleExpression>(ret.Statement.Expression);
        Assert.Equal("nuint", ctx.GetRequiredExpressionType(tupRet.Arguments[0]).ToQualifiedString(ctx));
        Assert.Equal("int64", ctx.GetRequiredExpressionType(tupRet.Arguments[1]).ToQualifiedString(ctx));
    }

    [Fact]
    public void ConstructorCall_UnmatchedArgumentsOrArity_ReportsMH2049()
    {
        var comp = CompilerTestBed.CompileWithPrelude("""
            public struct Boxed : Constructor<>, Constructor<int32>
            {
                public v: int32;
                func Constructor.Init(this out&) -> () { this.v = 0; }
                func Constructor.Init(this out&, v: int32) -> () { this.v = v; }
            }

            public struct NoCtor
            {
                public v: int32;
            }

            public func Test() -> ()
            {
                let ok0 = new Boxed();
                let ok1 = new Boxed(42);
                let bad3 = new Boxed(10, 10, 10);
                let badType = new Boxed(true);
                let badNoCtor = new NoCtor(10);
                let _ = ok0;
                let _ = ok1;
                let _ = bad3;
                let _ = badType;
                let _ = badNoCtor;
            }
            """);

        var mh2049 = comp.Diagnostics.Where(d => d.Code == "MH2049").ToList();
        Assert.Equal(3, mh2049.Count);
        Assert.All(mh2049, d => Assert.DoesNotContain("literal", d.Message, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mh2049, d => d.Message.Contains("int32, int32, int32", StringComparison.Ordinal));
    }

    [Fact]
    public void FunctionCall_MismatchedLiteralArgument_CollapsesToDefaultInDiagnostic()
    {
        var comp = CompilerTestBed.CompileWithPrelude("""
            public func TakeBool(flag: bool) -> () { let _ = flag; }

            public func Test() -> ()
            {
                TakeBool(10);
            }
            """);

        var mh2004 = Assert.Single(comp.Diagnostics, d => d.Code == "MH2004");
        Assert.DoesNotContain("literal", mh2004.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("int32", mh2004.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IfElse_EmbeddedStatements_ParsesAndTypeChecks()
    {
        var comp = CompilerTestBed.CompileWithPrelude("""
            public func Ping() -> () { }
            public func Pong() -> () { }

            public func Test(flag: bool, other: bool) -> int32
            {
                if (flag)
                    Ping();
                else
                    Pong();

                if (flag)
                    Ping();
                else if (other)
                    Pong();
                else
                    Ping();

                if (flag)
                    Ping();
                else
                    return 1;

                return 0;
            }
            """);

        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MatchArm_ThrowAndNullIdentifier_WorkWithoutNullKeyword()
    {
        var comp = CompilerTestBed.CompileWithPrelude("""
            public struct Boom : Throwable { }

            public enum MaybeInt
            {
                Some(v: int32),
                None;
            }

            public func Unwrap(m: MaybeInt) -> int32
            {
                let null: int32 = 42;
                let _ = null;
                return match (m)
                {
                    Some(v) => v,
                    None => throw new Boom()
                };
            }
            """);

        Assert.False(comp.HasErrors, string.Join("; ", comp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MatchArm_EnumVariantBareNameAllowed_MismatchedPayloadRejected()
    {
        var ok = CompilerTestBed.CompileWithPrelude("""
            public enum Shape
            {
                Empty,
                One(a: int32),
                Pair(a: int32, b: int32),
                Rect { w: int32; h: int32; };
            }

            public func Classify(s: Shape) -> int32 => match (s)
            {
                Empty => 0,
                One => 1,
                Pair => 2,
                Rect => 3
            };

            public func ClassifyExplicit(s: Shape) -> int32 => match (s)
            {
                Empty => 0,
                One(_) => 1,
                Pair(_, _) => 2,
                Rect { w, } => w
            };
            """);
        Assert.False(ok.HasErrors, string.Join("; ", ok.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var bad = CompilerTestBed.CompileWithPrelude("""
            public enum Shape
            {
                Empty,
                One(a: int32),
                Pair(a: int32, b: int32),
                Rect { w: int32; h: int32; };
            }

            public func BadArity(s: Shape) -> int32 => match (s)
            {
                Empty(_) => 0,
                One(_, _) => 1,
                Pair(_) => 2,
                Rect { bogus, } => 3
            };
            """);
        Assert.True(bad.HasErrors);
        Assert.Equal(4, bad.Diagnostics.Count(d => d.Code == "MH0607"));
    }

    [Fact]
    public void MatchArm_EnumVariantWrongPatternKind_ReportsMH0607()
    {
        var bad = CompilerTestBed.CompileWithPrelude("""
            public enum Shape
            {
                One(a: int32),
                Rect { w: int32; h: int32; };
            }

            public func BadKind(s: Shape) -> int32 => match (s)
            {
                One { a, } => a,
                Rect(_) => 1
            };
            """);
        Assert.True(bad.HasErrors);
        Assert.Equal(2, bad.Diagnostics.Count(d => d.Code == "MH0607"));
    }
}
