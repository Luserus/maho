using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class MacroTests
{
    private const string MacroPrelude = """
        [IntrinsicType("Layout")]
        public trait Layout;
        [IntrinsicType("Sized")]
        public trait Sized : Layout;
        [IntrinsicType("Managed")]
        public trait Managed : Layout;

        intrinsic attribute IntrinsicType(name: Str&);

        intrinsic attribute IntrinsicFunction(signature: Str&);

        intrinsic attribute OperatorFunction(name: Str&);


        [IntrinsicType("NUInt")]
        public struct nuint { [IntrinsicFunction("NUInt.<nu>")] public literal nu<v: int>; }

        [IntrinsicType("UInt8")]
        public struct uint8 { [IntrinsicFunction("UInt8.<u8>")] public literal u8<v: int>; }

        [IntrinsicType("Int8")]
        public struct int8 { [IntrinsicFunction("Int8.<i8>")] public literal i8<v: int>; }

        [IntrinsicType("Int32")]
        public struct int32 : Add<int32>, Mul<int32>
        {
            [IntrinsicFunction("Int32.Add(Int32, Int32)")]
            func Add.Add(this, right: int32) -> int32;
            [IntrinsicFunction("Int32.Multiply(Int32, Int32)")]
            func Mul.Mul(this, right: int32) -> int32;
            [IntrinsicFunction("Int32.<i32>")]
            public literal i32<v: int>;
        }

        [IntrinsicType("Slice")]
        public struct Slice<T, D : int = 1>;

        [IntrinsicType("Metadata")]
        public struct Metadata<T> where T : ?Sized, ?Managed;

        [IntrinsicType("Reference")]
        public struct Reference<T> where T : ?Sized, !Managed
        {
            raw: nuint;
            metadata: Metadata<T>;
        }

        [IntrinsicType("Int64")]
        public struct int64 { [IntrinsicFunction("Int64.<i64>")] public literal i64<v: int>; }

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


        public trait Add<T>
        {
            [OperatorFunction("Addition")]
            func Add(this, right: int32) -> int32;
        }

        public trait Mul<T>
        {
            [OperatorFunction("Multiplication")]
            func Mul(this, right: int32) -> int32;
        }
        """;

    [Fact]
    public void ExpressionMacro_SimpleExpansion_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $add {
                ($a: expr, $b: expr) => $a + $b;
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $add(1, 2);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var bin = Assert.IsType<BinaryExpression>(ret.Statement.Expression);
        Assert.NotNull(bin.ExpansionOrigin);
        Assert.Equal("add", bin.ExpansionOrigin.MacroName.ToString());
    }

    [Fact]
    public void ExpressionMacro_RecursiveExpansion_ReachesBaseCase()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $nest {
                (0) => 42;
                (1) => $nest(0);
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $nest(1);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var lit = Assert.IsType<LiteralExpression>(ret.Statement.Expression);
        Assert.Equal("42", lit.Literal.Value);
    }

    [Fact]
    public void StatementMacro_MultiStatementAndHygiene_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $swap {
                ($a: ident, $b: ident) => {
                    let temp = $a;
                    $a = $b;
                    $b = temp;
                }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let mut x: int32 = 1;
                    let mut y: int32 = 2;
                    $swap(x, y);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);

        // Original 2 variable declarations + 3 expanded statements from $swap
        Assert.Equal(5, funcBody.Locals.Count);

        // Third statement is 'var temp = x;' with uncollidable SyntaxContextId (no name mangling)
        var varDecl = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[2]);
        var declarator = varDecl.Declaration.Declarator;
        Assert.Equal("temp", declarator.Identifier.ToString());
        Assert.True(compilation.Context.GetSyntaxContext(declarator.Identifier).IsMacroGenerated);

        var tempSymbol = Assert.Single(compilation.Context.LocalVariableSymbols, s => s.Name.ToString() == "temp");
        Assert.True(tempSymbol.IsMacroGenerated);
        Assert.True(tempSymbol.SyntaxContext.IsMacroGenerated);
    }

    [Fact]
    public void MacroHygiene_UncollidableWithUserSymbols_NoClash()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $swap {
                ($a: ident, $b: ident) => {
                    let temp = $a;
                    $a = $b;
                    $b = temp;
                }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let mut x: int32 = 1;
                    let mut y: int32 = 2;
                    let temp: int32 = 999;
                    $swap(x, y);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var tempSymbols = compilation.Context.LocalVariableSymbols.Where(s => s.Name.ToString() == "temp").ToList();
        Assert.Equal(2, tempSymbols.Count);

        var userTemp = Assert.Single(tempSymbols, s => !s.IsMacroGenerated);
        var macroTemp = Assert.Single(tempSymbols, s => s.IsMacroGenerated);

        Assert.True(userTemp.SyntaxContext.IsRoot);
        Assert.True(macroTemp.SyntaxContext.IsMacroGenerated);
        Assert.NotEqual(userTemp.SyntaxContext, macroTemp.SyntaxContext);
    }

    [Fact]
    public void MacroHygiene_PreventsVariableCapture()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $swap {
                ($a: ident, $b: ident) => {
                    let temp = $a;
                    $a = $b;
                    $b = temp;
                }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let mut temp: int32 = 1;
                    let mut other: int32 = 2;
                    $swap(temp, other);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var tempSymbols = compilation.Context.LocalVariableSymbols.Where(s => s.Name.ToString() == "temp").ToList();
        Assert.Equal(2, tempSymbols.Count);

        var callerTemp = Assert.Single(tempSymbols, s => !s.IsMacroGenerated);
        var macroTemp = Assert.Single(tempSymbols, s => s.IsMacroGenerated);

        Assert.True(callerTemp.SyntaxContext.IsRoot);
        Assert.True(macroTemp.SyntaxContext.IsMacroGenerated);
    }

    [Fact]
    public void MacroHygiene_MultipleExpansionsHaveDistinctHygieneIds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $swap {
                ($a: ident, $b: ident) => {
                    let temp = $a;
                    $a = $b;
                    $b = temp;
                }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    let mut x: int32 = 1;
                    let mut y: int32 = 2;
                    let mut a: int32 = 3;
                    let mut b: int32 = 4;
                    $swap(x, y);
                    $swap(a, b);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var macroTemps = compilation.Context.LocalVariableSymbols.Where(s => s.Name.ToString() == "temp").ToList();
        Assert.Equal(2, macroTemps.Count);
        Assert.All(macroTemps, s => Assert.True(s.IsMacroGenerated));
        Assert.NotEqual(macroTemps[0].SyntaxContext, macroTemps[1].SyntaxContext);
    }

    [Fact]
    public void MemberMacro_MixinExpandsFieldsIntoStruct()
    {
        var compilation = Compilation.FromSource("""
            public macro $Point2D {
                x: int32;
                y: int32;
            }

            public struct Point
            {
                public struct int32;

                $Point2D;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structDecl = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>());
        var body = Assert.IsType<TypeBlockBody>(structDecl.Type.Body);

        // Should contain two fields expanded from $Point2D;
        var fields = body.Members.OfType<MemberFieldDeclaration>().ToList();
        Assert.Equal(2, fields.Count);

        var names = fields.Select(f => f.Declaration.Declarator.Identifier.ToString()).ToList();
        Assert.Contains("x", names);
        Assert.Contains("y", names);

        // Symbol discovery should have found both fields in the compilation context
        var fieldSymbols = compilation.Context?.FieldSymbols.Select(f => f.Name.ToString()).ToList();
        Assert.NotNull(fieldSymbols);
        Assert.Contains("x", fieldSymbols);
        Assert.Contains("y", fieldSymbols);
    }

    [Fact]
    public void VariadicMacro_PackSpreadInCollection_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $wrap {
                ($items: expr...) => [$items...];
            }

            public struct Host
            {
                public struct List;

                public func Test() -> ()
                {
                    let arr: List = $wrap(10, 20, 30);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);

        var varStmt = Assert.Single(funcBody.Locals.OfType<LocalVariableDeclarationStatement>());
        var collExpr = Assert.IsType<CollectionExpression>(varStmt.Declaration.Declarator.Initializer!.Initializer);
        Assert.Equal(3, collExpr.Expressions.Count);
    }

    [Fact]
    public void VariadicMacro_StatementRepetitionUnrolling_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $call_all {
                ($fn: ident, $items: expr...) => {
                    $($fn($item);)...
                }
            }

            public func print(v: int32) -> () { }

            public struct Host
            {
                public func Test() -> ()
                {
                    $call_all(print, 1, 2, 3);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);

        Assert.Equal(3, funcBody.Locals.Count);
        Assert.All(funcBody.Locals, l =>
        {
            var exprStmt = Assert.IsType<LocalExpressionStatement>(l);
            var call = Assert.IsType<CallExpression>(exprStmt.Expression);
            var id = Assert.IsType<IdentifierNameExpression>(call.Callee);
            Assert.Equal("print", id.Identifier.Value);
        });
    }

    [Fact]
    public void Diagnostic_MacroRecursionLimitExceeded_EmitsMH0600()
    {
        var options = new CompilationOptions { MacroRecursionLimit = 4 };
        var compilation = Compilation.FromSource("""
            public macro $loop {
                () => $loop();
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $loop();
                }
            }
            """, options: options);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0600");
        Assert.Contains("recursion limit of 4 exceeded while expanding macro '$loop'", diag.Message);
    }

    [Fact]
    public void Diagnostic_NoMatchingMacroArm_EmitsMH0601()
    {
        var compilation = Compilation.FromSource("""
            public macro $exact {
                (1) => 10;
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $exact(99);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0601");
        Assert.Contains("no matching arm found for macro '$exact'", diag.Message);
    }

    [Fact]
    public void Diagnostic_UnresolvedMacro_EmitsMH0602()
    {
        var compilation = Compilation.FromSource("""
            public struct Host
            {
                public func Test() -> int32
                {
                    return $unknown_macro(123);
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0602");
        Assert.Contains("could not resolve macro '$unknown_macro'", diag.Message);
        Assert.Equal("$unknown_macro".Length, diag.Span.Length);
        Assert.Equal("$unknown_macro".Length, Assert.Single(diag.Labels).Span.Length);
    }

    [Fact]
    public void Diagnostic_UnresolvedMacro_ReportedOnceEvenWhenOtherMacrosExpandIteratively()
    {
        var compilation = Compilation.FromSource("""
            public macro $valid {
                () => { 42 }
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    let a: int32 = $valid();
                    $Invalid;
                    return a;
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        // $Invalid should only be reported ONCE even though $valid causes a second expansion iteration
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0602");
        Assert.Contains("could not resolve macro '$Invalid'", diag.Message);
        Assert.Equal("$Invalid".Length, diag.Span.Length);
    }

    [Fact]
    public void Diagnostic_InvalidMacroContext_EmitsMH0603()
    {
        var compilation = Compilation.FromSource("""
            public macro $block_macro {
                () => {
                    int32 a = 1;
                }
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $block_macro();
                }
            }
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0603");
        Assert.Contains("macro '$block_macro' produces statements and cannot be used in an expression context", diag.Message);
    }

    [Fact]
    public void ParameterlessMacro_InvokedWithoutParentheses_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $here => 42;

            public struct Host
            {
                public func Test() -> int32
                {
                    return $here;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var lit = Assert.IsType<LiteralExpression>(ret.Statement.Expression);
        Assert.Equal("42", lit.Literal.Value);
    }

}
