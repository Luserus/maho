using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class ExpressionResolutionTests
{
    [Fact]
    public void Diagnostic_UntaggedUnionMethodCall_ReportsMH0608()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            [IntrinsicType("Enum")]
            public struct Enum;

            public enum E
            {
                A,
                B;
                public func NormalMethod(this&) -> () { }
            }

            public struct Host
            {
                public func Test(e: untagged E) -> ()
                {
                    e.NormalMethod();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0608");
    }

    [Fact]
    public void Diagnostic_EnumVariantMethodInvocation_ReportsMH0609()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public enum Shape
            {
                Circle { public func Draw() -> () {} }
            }

            public struct Host
            {
                public func Test(s: Shape) -> ()
                {
                    s.Circle.Draw();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0609");
    }

    [Fact]
    public void Literals_LibraryDefinedSuffixFunction_BindsMethodReference()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Meters
            {
                public Value: int32;
                public literal m<v: int>
                {
                    let res: Meters;
                    res.Value = v;
                    return res;
                }
            }

            public struct Host
            {
                public func Test() -> Meters
                {
                    return 50m;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var context = compilation.Context!;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First();
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var lit = Assert.IsType<LiteralExpression>(ret.Statement.Expression);

        Assert.True(context.ResolvedTree.TryGetReference(lit, out var boundHandle));
        var boundSym = context.GetSymbol(boundHandle);
        var litMethod = Assert.IsAssignableFrom<FunctionSymbol>(boundSym);
        Assert.Equal("m", litMethod.Name.Text);
        Assert.True(litMethod.Flags.HasFlag(FunctionFlags.Literal));
    }

    [Fact]
    public void RetroactiveResolution_PropagatesToAllOperations_SucceedsWhenMethodsDefined()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Concrete : Add<Concrete, Concrete>
            {
                public literal int<v: int> { let res: Concrete; return res; }
                func Add.Add(this, r: Concrete) -> Concrete { return this; }
                public func Abs(this) -> Concrete { return this; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 10;
                    let y = x + 10.Abs();
                    let c: Concrete = y;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void LiteralMethodInvocation_WithByRefReceiver_ReportsMH2027()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Concrete
            {
                public literal int<v: int> { let res: Concrete; return res; }
                public func Abs(&this) -> Concrete { return this; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let c: Concrete = 10.Abs();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2027");
    }

    [Fact]
    public void RetroactiveResolution_ReportsMH2014_WhenTargetLacksMember()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Concrete : Add<Concrete, Concrete>
            {
                public literal int<v: int> { let res: Concrete; return res; }
                func Add.Add(this, r: Concrete) -> Concrete { return this; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 10;
                    let y = x + 10.Abs();
                    let c: Concrete = y;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2014" && d.Message.Contains("Abs"));
    }

    [Fact]
    public void SequentialCall_CollapsesOnFirstCall_ReportsMH2004OnSecondCall()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func FromInt32(x: int32) -> () {}
                public func FromInt64(x: int64) -> () {}

                public func Test() -> ()
                {
                    let x = 10;
                    FromInt32(x);
                    FromInt64(x);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2004");
    }

    [Fact]
    public void UnconstrainedLiteral_CollapsesToDefaultIntrinsic_ReportsMH2014_WhenIntrinsicLacksMember()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x = 10;
                    x.NonExistentMethod();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2014" && d.Message.Contains("NonExistentMethod") && d.Message.Contains("int32"));
    }

    [Fact]
    public void CanonicalBooleans_ParseAsLiteral_ResolveToCanonicalBool()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let t = true;
                    let f = false;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var test = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(test.Function.Body);
        var varT = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[0]);
        var varF = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[1]);
        Assert.IsType<LiteralExpression>(varT.Declaration.Declarator.Initializer!.Initializer);
        Assert.IsType<LiteralExpression>(varF.Declaration.Declarator.Initializer!.Initializer);
    }

    [Fact]
    public void LiteralAddition_NoConstantFolding_BindsToResolvedOperator()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let res = 10 + 20;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var test = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(test.Function.Body);
        var varStmt = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[0]);
        var bin = Assert.IsType<BinaryExpression>(varStmt.Declaration.Declarator.Initializer!.Initializer);
        Assert.True(compilation.Context.ResolvedTree.TryGetReference(bin, out var opHandle));
        var opSym = compilation.Context.GetSymbol(opHandle);
        var method = Assert.IsAssignableFrom<FunctionSymbol>(opSym);
        Assert.Equal("Add", method.Name.Text);
    }

    [Fact]
    public void Conditionals_StrictBranchMatching_SameBaseType_ReportsMH2011()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Animal { }
            public struct Dog : Animal { }
            public struct Cat : Animal { }

            public struct Host
            {
                public func Test(cond: bool, d: Dog, c: Cat) -> ()
                {
                    let res = if (cond) d else c;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2011");
    }

    [Fact]
    public void Conditionals_StrictBranchMatching_ExactMatch_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Test(cond: bool, a: int32, b: int32) -> int32
                {
                    return if (cond) a else b;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Allocation_New_WithAllocationArgs_ResolvesOperators()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Arena;

            public trait New<TArg, TTarget = self>
            {
                [OperatorFunction("New")]
                func New(arg: TArg) -> TTarget;
            }

            public unsealed noninherit trait Constructor<TParams...>
            {
                [OperatorFunction("Constructor")]
                func Init(this mut&, params: TParams...) -> ();
            }

            public struct Point : New<Arena, Point>, Constructor<int32, int32>
            {
                public X: int32;
                public Y: int32;

                func Constructor.Init(this mut&, x: int32, y: int32) -> ()
                {
                    this->X = x;
                    this->Y = y;
                }

                public func New(pool: Arena) -> Point
                {
                    let p: Point = default;
                    return p;
                }
            }

            public extension Point : New<int32, Point>
            {
                public func New(offset: int32) -> Point
                {
                    let p: Point = default;
                    return p;
                }
            }

            public struct Host
            {
                public func Test(pool: Arena) -> ()
                {
                    let p1 = new(pool) Point(10, 20);
                    let p2: Point = new(4) Point(30, 40);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CallableOperator_InvocationOnInstance_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Multiplier : Callable<int32, int32, int32>
            {
                public Factor: int32;

                func Callable.Invoke(this&, x: int32, y: int32) -> int32
                {
                    return x;
                }
            }

            public struct Host
            {
                public func Test(m: Multiplier) -> int32
                {
                    return m(10, 20);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void CallableOperator_TypeNotCallable_ReportsMH0611()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct NonCallable;

            public struct Host
            {
                public func Test(n: NonCallable) -> ()
                {
                    n(1, 2);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0611");
    }

    [Fact]
    public void LiteralOverload_Ambiguity_ReportsMH2013()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Overloaded
            {
                public literal lit1<v: int> { let res: Overloaded; return res; }
                public literal lit2<v: int> { let res: Overloaded; return res; }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let o: Overloaded = 42;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2013");
    }

    [Fact]
    public void CFG_ControlFlowConstraintPropagation_CollapsesLiteralVariable()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func ExpectInt64(val: int64) -> () { }

                public func Test() -> ()
                {
                    let x = 10;
                    ExpectInt64(x);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var context = compilation.Context!;
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Int64, out var hInt64));

        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First(m => m.Function.Signature.Identifier.ToString() == "Test");
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var scope = context.GetSyntaxScope(funcBody, context.Scopes[0]);

        var symX = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("x"))][0].Symbol);
        Assert.Equal(hInt64, symX.Type.Handle);
    }

    [Fact]
    public void IntrinsicFunction_OperatorAndLiteralOverloads_ResolveCorrectly()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            [IntrinsicType("UInt64")]
            public struct uint64 : Add<int32, uint64>
            {
                [IntrinsicFunction("UInt64.Add(UInt64, Int32)")]
                func Add.Add(this, r: int32) -> uint64;

                [IntrinsicFunction("UInt64.<u64>")]
                public literal u64<v: int>;
            }

            public struct Host
            {
                public func Test() -> uint64
                {
                    let lit = 100u64;
                    let a: uint64 = 10u64;
                    let b: int32 = 5i32;
                    return a + b;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var context = compilation.Context!;
        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First(m => m.Function.Signature.Identifier.ToString() == "Test");
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);

        var varLit = funcBody.Locals.OfType<LocalVariableDeclarationStatement>().First();
        var litExpr = Assert.IsType<LiteralExpression>(varLit.Declaration.Declarator.Initializer!.Initializer);
        Assert.True(context.ResolvedTree.TryGetReference(litExpr, out var litHandle));
        var litSym = Assert.IsAssignableFrom<FunctionSymbol>(context.GetSymbol(litHandle));
        Assert.Equal("UInt64.<u64>", litSym.IntrinsicSignature);

        var ret = funcBody.Locals.OfType<LocalReturnStatement>().First();
        var binExpr = Assert.IsType<BinaryExpression>(ret.Statement.Expression);
        Assert.True(context.ResolvedTree.TryGetReference(binExpr, out var opHandle));
        var opSym = Assert.IsAssignableFrom<FunctionSymbol>(context.GetSymbol(opHandle));
        Assert.Equal("UInt64.Add(UInt64, Int32)", opSym.IntrinsicSignature);
    }

    [Fact]
    public void Assignment_ConcreteToLiteralVariable_CollapsesLocalVariable()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Some() -> int32
                {
                    return 10;
                }

                public func Run() -> int32
                {
                    let mut x = 100;
                    x = Some();
                    return x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var context = compilation.Context!;
        Assert.True(context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Int32, out var hInt32));

        var host = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>()
            .First(t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = body.Members.OfType<MemberFunctionDeclaration>().First(m => m.Function.Signature.Identifier.ToString() == "Run");
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var scope = context.GetSyntaxScope(funcBody, context.Scopes[0]);

        var symX = Assert.IsType<LocalVariableSymbol>(scope[new SymbolName(new SymbolPart("x"))][0].Symbol);
        Assert.Equal(hInt32, symX.Type.Handle);
    }

    [Fact]
    public void Assignment_LiteralToLiteralVariable_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Run() -> int32
                {
                    let mut x = 100;
                    x = 200;
                    return x;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Assignment_IncompatibleToLiteralVariable_ReportsMH2003()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Host
            {
                public func Main() -> ()
                {
                    let mut x = 100;
                    x = true;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH2003");
    }

    [Fact]
    public void QuotedLiterals_ValidEscapesAndSingleScalarChars_SucceedWithoutErrors()
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}
            [IntrinsicType("Char")] public struct char { [IntrinsicFunction("Char.<c>")] public literal c<v: char>; }

            public struct Tag
            {
                public literal u8<v: char> { let t: Tag; return t; }
            }

            public struct Host
            {
                public func Run() -> ()
                {
                    let a = 'a';
                    let nl = '\n';
                    let hex = '\x41';
                    let bmp = '\u00E9';
                    let astral = '\u{1F600}';
                    let rocket = '🚀';
                    let suff = 'a'u8;
                    let suffEsc = '\u{1F600}'u8;
                    let str = "hello\n\t\r\0\a\b\f\v\'\"\\\x41\u0042\u{1F680}";
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("; ", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Theory]
    [InlineData("'ab'")]
    [InlineData("'ab'u8")]
    [InlineData("'a\\n'")]
    [InlineData("'a\\n'u8")]
    [InlineData("'\\x41\\x42'")]
    [InlineData("'👨‍👩‍👧'")]
    public void CharLiteral_MultiScalar_ReportsMH0107Uniformly(string literalExpr)
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}
            [IntrinsicType("Char")] public struct char { [IntrinsicFunction("Char.<c>")] public literal c<v: char>; }

            public struct Tag
            {
                public literal u8<v: char> { let t: Tag; return t; }
            }

            public struct Host
            {
                public func Run() -> ()
                {
                    let bad = {{literalExpr}};
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0107");
    }

    [Theory]
    [InlineData("'\\q'", "MH0105")]
    [InlineData("'\\q'u8", "MH0105")]
    [InlineData("\"bad\\q\"", "MH0105")]
    [InlineData("\"bad\\x1\"", "MH0105")]
    [InlineData("\"bad\\u12\"", "MH0105")]
    [InlineData("\"bad\\u{}\"", "MH0105")]
    [InlineData("\"surrogate\\u{D800}\"", "MH0106")]
    [InlineData("'\\uDFFF'", "MH0106")]
    [InlineData("\"overflow\\u{110000}\"", "MH0106")]
    public void QuotedLiteral_InvalidOrOutOfRangeEscape_ReportsExpectedDiagnostic(string literalExpr, string expectedCode)
    {
        var compilation = Compilation.FromSource($$"""
            {{CompilerTestBed.FullPrelude}}
            [IntrinsicType("Char")] public struct char { [IntrinsicFunction("Char.<c>")] public literal c<v: char>; }

            public struct Tag
            {
                public literal u8<v: char> { let t: Tag; return t; }
            }

            public struct Host
            {
                public func Run() -> ()
                {
                    let bad = {{literalExpr}};
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == expectedCode);
    }

    [Fact]
    public void UnsuffixedLiteral_RequiresLiteralMethodOnTarget_WhileVarStillDefaultsToInt32()
    {
        var preludeWithoutInt32Literal = Prelude.Replace(
            """[IntrinsicFunction("Int32.<i32>")] public literal i32<v: int>;""",
            "");

        var compilation = Compilation.FromSource($$"""
            {{preludeWithoutInt32Literal}}

            public func Test() -> ()
            {
                let inferred = 10;
                let explicitTarget: int32 = 10;
            }
            """);

        Assert.True(compilation.HasErrors);
        var err = Assert.Single(compilation.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("MH2003", err.Code);
    }

    [Fact]
    public void LiteralFunction_RuntimeParameterType_ReportsMH0596()
    {
        var compilation = Compilation.FromSource($$"""
            {{Prelude}}

            public struct Bad
            {
                public literal bad<v: int32>
                {
                    let res: Bad;
                    return res;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0120");
    }

    [Fact]
    public void LiteralFunction_SuffixedAndTargetKindMismatch_AreRejected()
    {
        var mismatchTarget = Compilation.FromSource($$"""
            {{Prelude}}

            public func Test() -> ()
            {
                let f: float64 = 10;
            }
            """);

        Assert.True(mismatchTarget.HasErrors);
        Assert.Contains(mismatchTarget.Diagnostics, d => d.Code == "MH2003");

        var mismatchSuffix = Compilation.FromSource($$"""
            {{Prelude}}

            public func Test() -> ()
            {
                let x: int32 = "hello"i32;
            }
            """);

        Assert.True(mismatchSuffix.HasErrors);
        Assert.Contains(mismatchSuffix.Diagnostics, d => d.Code == "MH2039");
    }

    [Fact]
    public void UnsizedType_LiteralFunction_RequiresExplicitSizedIndirectionReturn()
    {
        var validUnsizedComp = Compilation.FromSource($$"""
            {{Prelude}}

            public struct CustomText
            {
                bytes: uint8[];
                public literal ct<v: str> -> CustomText&'static
                {
                    return default;
                }
            }

            public func Use() -> CustomText&'static
            {
                let a: CustomText& = "hello";
                return "world"ct;
            }
            """);

        Assert.False(validUnsizedComp.HasErrors, string.Join("; ", validUnsizedComp.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var missingReturnComp = Compilation.FromSource($$"""
            {{Prelude}}

            public struct BadUnsized
            {
                bytes: uint8[];
                public literal bu<v: str> { }
            }
            """);

        Assert.True(missingReturnComp.HasErrors);
        Assert.Contains(missingReturnComp.Diagnostics, d => d.Code == "MH0596");

        var byValueUnsizedComp = Compilation.FromSource($$"""
            {{Prelude}}

            public struct BadUnsizedVal
            {
                bytes: uint8[];
                public literal bu<v: str> -> BadUnsizedVal
                {
                    let res: BadUnsizedVal = default;
                    return res;
                }
            }
            """);

        Assert.True(byValueUnsizedComp.HasErrors);
        Assert.Contains(byValueUnsizedComp.Diagnostics, d => d.Code == "MH0580");
    }
}
