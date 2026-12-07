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

        intrinsic attribute IntrinsicType(Str& name);

        intrinsic attribute OperatorFunction(Str& name);


        [IntrinsicType("Bool")]
        public struct bool;

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8(int v); }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8(int v); }

        [IntrinsicType("Int16")]
        public struct int16 { [IntrinsicFunction("Int16.<i16>")] public literal i16(int v); }

        [IntrinsicType("Int32")]
        public struct int32 : Add<int32, int32>, Sub<int32>, Mul<int32>, Div<int32>, Rem<int32>,
                              BitwiseAnd<int32>, BitwiseOr<int32>, BitwiseXor<int32>, BitwiseNot<int32>,
                              LeftShift<int32>, RightShift<int32>,
                              Eq<int32>, Neq<int32>, Lt<int32>, Le<int32>, Gt<int32>, Ge<int32>
        {
            [IntrinsicFunction("Int32.Add(Int32, Int32)")] func Add.Add(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.Subtract(Int32, Int32)")] func Sub.Sub(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.Multiply(Int32, Int32)")] func Mul.Mul(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.Divide(Int32, Int32)")] func Div.Div(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.Remainder(Int32, Int32)")] func Rem.Rem(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.BitwiseAnd(Int32, Int32)")] func BitwiseAnd.BitwiseAnd(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.BitwiseOr(Int32, Int32)")] func BitwiseOr.BitwiseOr(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.BitwiseXor(Int32, Int32)")] func BitwiseXor.BitwiseXor(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.BitwiseNot(Int32)")] func BitwiseNot.BitwiseNot(this) -> int32;
            [IntrinsicFunction("Int32.LeftShift(Int32, Int32)")] func LeftShift.LeftShift(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.RightShift(Int32, Int32)")] func RightShift.RightShift(this, int32 r) -> int32;
            [IntrinsicFunction("Int32.Equals(Int32, Int32)")] func Eq.Eq(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.NotEquals(Int32, Int32)")] func Neq.Neq(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.LessThan(Int32, Int32)")] func Lt.Lt(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.LessThanOrEqual(Int32, Int32)")] func Le.Le(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.GreaterThan(Int32, Int32)")] func Gt.Gt(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.GreaterThanOrEqual(Int32, Int32)")] func Ge.Ge(this, int32 r) -> bool;
            [IntrinsicFunction("Int32.<i32>")] public literal i32(int v);
        }

        public interface Add<TRhs, TReturn> { [OperatorFunction("Addition")] func Add(this, TRhs r) -> TReturn; }
        public interface Sub<T> { [OperatorFunction("Subtraction")] func Sub(this, int32 r) -> int32; }
        public interface Mul<T> { [OperatorFunction("Multiplication")] func Mul(this, int32 r) -> int32; }
        public interface Div<T> { [OperatorFunction("Division")] func Div(this, int32 r) -> int32; }
        public interface Rem<T> { [OperatorFunction("Remainder")] func Rem(this, int32 r) -> int32; }
        public interface BitwiseAnd<T> { [OperatorFunction("BitwiseAnd")] func BitwiseAnd(this, int32 r) -> int32; }
        public interface BitwiseOr<T> { [OperatorFunction("BitwiseOr")] func BitwiseOr(this, int32 r) -> int32; }
        public interface BitwiseXor<T> { [OperatorFunction("BitwiseXor")] func BitwiseXor(this, int32 r) -> int32; }
        public interface BitwiseNot<T> { [OperatorFunction("BitwiseNot")] func BitwiseNot(this) -> int32; }
        public interface LeftShift<T> { [OperatorFunction("LeftShift")] func LeftShift(this, int32 r) -> int32; }
        public interface RightShift<T> { [OperatorFunction("RightShift")] func RightShift(this, int32 r) -> int32; }
        public interface Eq<T> { [OperatorFunction("Equality")] func Eq(this, int32 r) -> bool; }
        public interface Neq<T> { [OperatorFunction("Inequality")] func Neq(this, int32 r) -> bool; }
        public interface Lt<T> { [OperatorFunction("LessThan")] func Lt(this, int32 r) -> bool; }
        public interface Le<T> { [OperatorFunction("LessThanOrEqual")] func Le(this, int32 r) -> bool; }
        public interface Gt<T> { [OperatorFunction("GreaterThan")] func Gt(this, int32 r) -> bool; }
        public interface Ge<T> { [OperatorFunction("GreaterThanOrEqual")] func Ge(this, int32 r) -> bool; }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64(int v); }

        [IntrinsicType("UInt32")]
        public struct uint32 { [IntrinsicFunction("UInt32.<u32>")] public literal u32(int v); }

        [IntrinsicType("Float32")]
        public struct float32 { [IntrinsicFunction("Float32.<f32>")] public literal f32(float v); }

        [IntrinsicType("Float64")]
        public struct float64 { [IntrinsicFunction("Float64.<f64>")] public literal f64(float v); }

        [IntrinsicType("Char")]
        public struct char { [IntrinsicFunction("Char.<char>")] public literal c(char v); }

        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nuint>")] public literal nuint(int v); }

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
            nuint raw;
            Metadata<T> metadata;
            [IntrinsicFunction("Reference.Deref()")] func Deref.Deref(this&) -> T&;
            [IntrinsicFunction("Reference.Arrow()")] func Arrow.Arrow(this&) -> T&;
        }

        [IntrinsicType("MutableReference")]
        public struct MutableReference<T> : ValType, Arrow<T mut&>, Deref<T mut&> where T : Layout
        {
            nuint raw;
            Metadata<T> metadata;
            [IntrinsicFunction("MutableReference.Deref()")] func Deref.Deref(this&) -> T mut&;
            [IntrinsicFunction("MutableReference.Arrow()")] func Arrow.Arrow(this&) -> T mut&;
        }

        [IntrinsicType("Str")]
        public struct Str
        {
            uint8[] data;
            [IntrinsicFunction("Str.<str>")]
            public literal str(str v) -> Str&;
        }
        intrinsic attribute IntrinsicFunction(Str& signature);

        [IntrinsicType("Pointer")]
        public struct Pointer<T> : ValType where T : Layout
        {
            nuint addr;
            Metadata<T> metadata;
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
    public void Inference_Variables_InferredFromLiterals()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    var a = 42;
                    var b = true;
                    var c = "hello";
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
                    var (x, y) = (10, true);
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
                    () v = Helper();
                    var inferredVoid = v;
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
                    var add = 10 + 20;
                    var sub = 30 - 5;
                    var mul = 4 * 2;
                    var div = 100 / 10;
                    var rem = 17 % 5;

                    var lt = 10 < 20;
                    var le = 10 <= 20;
                    var gt = 10 > 20;
                    var ge = 10 >= 20;
                    var eq = 10 == 10;
                    var ne = 10 != 10;

                    var and = true && false;
                    var or = true || false;
                    var not = !true;

                    var band = 10 & 2;
                    var bor = 10 | 2;
                    var bxor = 10 ^ 2;
                    var bnot = ~10;
                    var shl = 1 << 2;
                    var shr = 8 >> 1;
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
                public int32 X;
                public int32 Y;

                func Add.Add(this, Vector right) -> Vector
                {
                    Vector result = default;
                    return result;
                }
            }

            public struct Host
            {
                public func Test(Vector a, Vector b) -> Vector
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
                func Add.Add(this, int32 rhs) -> float32 { return this; }
            }

            public func AddScalar<T, R>(T lhs, int32 rhs) -> R where T : Add<int32, R>
            {
                return lhs + rhs;
            }

            public func Test(float32 f, int32 i) -> float32
            {
                float32 direct = f + i;
                float32 generic = AddScalar::<float32, float32>(direct, i);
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
                public int32 v;
            }

            public func BadStrToBox(Str& s) -> Box<Str>
            {
                return s as Box<Str>;
            }

            public func BadPrimitive(int32 n) -> bool
            {
                return n as bool;
            }

            public func BadBareInterface(Plain p) -> IUnused
            {
                return p as IUnused;
            }

            public func BadRefInterface(Plain& p) -> IUnused&
            {
                return p as IUnused&;
            }

            public func BadConstPtrToMutPtr(int32* p) -> int32 mut*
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

            public func TakeMutPtr(nuint mut* ptr) -> () {}
            public func TakeSlice(uint8[]& bytes) -> () {}

            public func ValidCasts() -> ()
            {
                mut nuint h = 0;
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
                    var x = 10 + true;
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
                    var x = -true;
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
                    int32 x = true;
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
                public func Foo(int32 x) -> () { }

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
                public func Foo(int32 x, int32 y) -> () { }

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
                    var x;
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
                    var (a, b) = 42;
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

            public untagged enum UntaggedData
            {
                A(int32),
                B(int32)
            }

            public struct Host
            {
                public func Test(UntaggedData d) -> ()
                {
                    match (d)
                    {
                        A(val) => {},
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
                    mut Tuple<> t1;
                    Tuple<> t2 = ();
                    mut () t3 = t2;
                    Tuple<> t4 = new Tuple<>();
                    var t5 = new Tuple<>();
                    t1 = t4;
                    t3 = t5;
                    var t6 = MakeEmpty();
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
                public int32 val;
            }

            public func MutateViaAlias(mut &int32 a) -> int32 mut&
            {
                return &mut a;
            }

            public func Run() -> ()
            {
                mut int32 x = 10;
                var mr = &mut x;
                *mr = 20;

                mut Boxed b = new Boxed { val = 5 };
                var mf = &mut b.val;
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

            public func BadImm(int32 imm, &int32 immAlias) -> ()
            {
                var r1 = &mut imm;
                var r2 = &mut immAlias;
            }
            """);

        Assert.True(badImmComp.HasErrors);
        Assert.Equal(2, badImmComp.Diagnostics.Count(d => d.Code == "MH2038"));

        var badNonLValueComp = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}

            public func BadRValue() -> ()
            {
                var r = &mut 5;
            }
            """);

        Assert.True(badNonLValueComp.HasErrors);
        Assert.Contains(badNonLValueComp.Diagnostics, d => d.Code == "MH2009");

        var noAddrMutComp = Compilation.FromSource("""
            [IntrinsicType("Layout")] public interface Layout;
            [IntrinsicType("Sized")] public interface Sized : Layout;
            [IntrinsicType("Unsized")] public interface Unsized : Layout;
            intrinsic attribute IntrinsicType(Str& name);
            intrinsic attribute IntrinsicFunction(Str& signature);
            intrinsic attribute OperatorFunction(Str& name);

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
            [IntrinsicType("Str")] public struct Str { uint8[] data; }
            [IntrinsicType("Reference")]
            public struct Reference<T> where T : Layout
            {
                nuint raw;
                Metadata<T> metadata;
            }
            [IntrinsicType("MutableReference")]
            public struct MutableReference<T> where T : Layout
            {
                nuint raw;
                Metadata<T> metadata;
            }

            public struct OnlyImm : AddressOf<OnlyImm&>
            {
                func AddressOf.AddressOf(this&) -> OnlyImm& { return default; }
            }

            public func Test(mut OnlyImm o) -> ()
            {
                var r = &mut o;
            }
            """);

        Assert.True(noAddrMutComp.HasErrors);
        Assert.Contains(noAddrMutComp.Diagnostics, d => d.Code == "MH2002");
    }

}
