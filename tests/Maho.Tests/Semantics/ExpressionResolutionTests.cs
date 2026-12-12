using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class ExpressionResolutionTests
{
    private const string Prelude = """
        [IntrinsicType("Layout")]
        public interface Layout;
        [IntrinsicType("Sized")]
        public interface Sized : Layout;
        [IntrinsicType("Unsized")]
        public interface Unsized : Layout;

        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute OperatorFunction(name: Str&);


        [IntrinsicType("Bool")]
        public struct bool;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(v: int); }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(v: int); }

        [IntrinsicType("Int16")]
        public struct int16 { [IntrinsicFunction("Int16.<i16>")] public literal i16(v: int); }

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
            [IntrinsicFunction("Int32.<i32>")] public literal i32(v: int);
        }

        public interface Add<TRhs, TReturn> { [OperatorFunction("Addition")] func Add(this, r: TRhs) -> TReturn; }
        public interface Sub<T> { [OperatorFunction("Subtraction")] func Sub(this, r: int32) -> int32; }
        public interface Mul<T> { [OperatorFunction("Multiplication")] func Mul(this, r: int32) -> int32; }
        public interface Div<T> { [OperatorFunction("Division")] func Div(this, r: int32) -> int32; }
        public interface Rem<T> { [OperatorFunction("Remainder")] func Rem(this, r: int32) -> int32; }
        public interface BitwiseAnd<T> { [OperatorFunction("BitwiseAnd")] func BitwiseAnd(this, r: int32) -> int32; }
        public interface BitwiseOr<T> { [OperatorFunction("BitwiseOr")] func BitwiseOr(this, r: int32) -> int32; }
        public interface BitwiseXor<T> { [OperatorFunction("BitwiseXor")] func BitwiseXor(this, r: int32) -> int32; }
        public interface BitwiseNot<T> { [OperatorFunction("BitwiseNot")] func BitwiseNot(this) -> int32; }
        public interface LeftShift<T> { [OperatorFunction("LeftShift")] func LeftShift(this, r: int32) -> int32; }
        public interface RightShift<T> { [OperatorFunction("RightShift")] func RightShift(this, r: int32) -> int32; }
        public interface Eq<T> { [OperatorFunction("Equality")] func Eq(this, r: int32) -> bool; }
        public interface Neq<T> { [OperatorFunction("Inequality")] func Neq(this, r: int32) -> bool; }
        public interface Lt<T> { [OperatorFunction("LessThan")] func Lt(this, r: int32) -> bool; }
        public interface Le<T> { [OperatorFunction("LessThanOrEqual")] func Le(this, r: int32) -> bool; }
        public interface Gt<T> { [OperatorFunction("GreaterThan")] func Gt(this, r: int32) -> bool; }
        public interface Ge<T> { [OperatorFunction("GreaterThanOrEqual")] func Ge(this, r: int32) -> bool; }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(v: int); }

        [IntrinsicType("UInt32")]
        public struct uint32 { [IntrinsicFunction("UInt32.<u32>")] public literal u32(v: int); }

        [IntrinsicType("Float32")]
        public struct float32 { [IntrinsicFunction("Float32.<f32>")] public literal f32(v: float); }

        [IntrinsicType("Float64")]
        public struct float64 { [IntrinsicFunction("Float64.<f64>")] public literal f64(v: float); }

        [IntrinsicType("Char")]
        public struct char { [IntrinsicFunction("Char.<c>")] public literal c(v: char); }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu(v: int); }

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

        [IntrinsicType("Reference")]
        public struct Reference<T> : ValType, Arrow<T&>, Deref<T&> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
            [IntrinsicFunction("Reference.Deref()")] func Deref.Deref(this&) -> T&;
            [IntrinsicFunction("Reference.Arrow()")] func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
        {
            raw: nuint;
            metadata: Metadata<T>;
            [IntrinsicFunction("MutableReference.Deref()")] func Deref.Deref(this&) -> T mut&;
            [IntrinsicFunction("MutableReference.Arrow()")] func Arrow.Arrow(this&) -> T mut&;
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
        public struct Pointer<T> : ValType where T : Layout
        {
            addr: nuint;
            metadata: Metadata<T>;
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
        public unsealed struct ValType : AddressOf<(derive ValType)&>, AddressOfMut<(derive ValType) mut&>
        {
            [IntrinsicFunction("ValueType.AddressOf()")]
            func AddressOf.AddressOf(this&) -> ValType&;

            [IntrinsicFunction("ValueType.AddressOfMut()")]
            func AddressOfMut.AddressOf(this mut&) -> ValType mut&;
        }

        [IntrinsicType("Struct")]
        public unsealed struct Struct : ValType;

        public interface Deconstruct<T...>
        {
            [OperatorFunction("Deconstruct")]
            func Deconstruct(this&) -> Tuple<T...>;
        }

        public interface DeconstructMut<T...>
        {
            [OperatorFunction("DeconstructMut")]
            func Deconstruct(this mut&) -> Tuple<T...>;
        }

        [IntrinsicType("Tuple")]
        public struct Tuple<T...> : ValType, Deconstruct<T...>, DeconstructMut<T...>
        {
            [IntrinsicFunction("Tuple.Deconstruct()")]
            func Deconstruct.Deconstruct(this&) -> Tuple<T...>;

            [IntrinsicFunction("Tuple.DeconstructMut()")]
            func DeconstructMut.Deconstruct(this mut&) -> Tuple<T...>;
        }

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

        var symA = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("a"))][0]);
        Assert.Equal(hInt32, symA.Type.Handle);

        var symB = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("b"))][0]);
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

        var symX = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("x"))][0]);
        Assert.Equal(hInt32, symX.Type.Handle);

        var symY = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("y"))][0]);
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
    public void OperatorOverload_ExplicitInterface_ResolvesCorrectly()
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
        var boundMethod = Assert.IsAssignableFrom<MethodSymbol>(context.GetSymbol(boundHandle));
        Assert.True(boundMethod.Flags.HasFlag(FunctionFlags.InterfaceScoped));
        Assert.Equal("Add", boundMethod.ExplicitInterfaceName?.Last.Text);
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
    public void AsCast_UnrelatedTypesAndMissingInterfaceConformance_ReportsMH2045()
    {
        var invalidComp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface IUnused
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

            public func BadBareInterface(p: Plain) -> IUnused
            {
                return p as IUnused;
            }

            public func BadRefInterface(p: Plain&) -> IUnused&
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
        var validComp = Compilation.FromSource(CompilerTestBed.FullPrelude + """
            public interface ExplicitCastToSlice : ExplicitCast<uint8[]&>;

            public extension Str : ExplicitCast<uint8[]&>
            {
                func ExplicitCast.Cast(this&) -> uint8[]&
                {
                    return &this->data;
                }
            }

            public extension MutableReference<nuint> : ExplicitCast<nuint mut*>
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
    public void Diagnostic_CannotInferType_WithoutInitializer_ReportsMH2008()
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

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2008");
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
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(name: Str&);
            intrinsic attribute IntrinsicFunction(signature: Str&);
            intrinsic attribute OperatorFunction(name: Str&);

            public interface AddressOf<TReturn>
            {
                [OperatorFunction("AddressOf")]
                func AddressOf(this&) -> TReturn;
            }

            [IntrinsicType("ValueType")] public unsealed struct ValType;
            [IntrinsicType("Struct")] public unsealed struct Struct : ValType;
            [IntrinsicType("UInt8")] public struct uint8;
            [IntrinsicType("NUInt")] public struct nuint;
            [IntrinsicType("Slice")] public struct Slice<T, D : int = 1>;
            [IntrinsicType("Metadata")] public struct Metadata<T> where T : Layout;
            [IntrinsicType("Str")] public struct Str { data: uint8[]; }
            [IntrinsicType("Reference")]
            public struct Reference<T> where T : Layout
            {
                raw: nuint;
                metadata: Metadata<T>;
            }
            [IntrinsicType("MutableReference")]
            public struct MutableReference<T> where T : Layout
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
                mut stored: int32;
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
}
