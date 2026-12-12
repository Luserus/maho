using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class MacroTests
{
    [Fact]
    public void EscapedIdentifier_MacroDeclarationAndInvocation_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $@macro => 100;

            public struct Host
            {
                public func Test() -> int32
                {
                    return $@macro;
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
        Assert.Equal("100", lit.Literal.Value);
    }

    [Fact]
    public void MacroInNamespace_ResolvesAndExpands()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            namespace Sample
            {
                public macro $sq {
                    ($x: expr) => $x * $x;
                }

                public struct Calculator
                {
                    public func Calc() -> int32
                    {
                        return $sq(7);
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var ns = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<NamespaceDeclaration>());
        var nsBody = Assert.IsType<NamespaceBlockBody>(ns.Body);
        var calc = Assert.Single(nsBody.Members.OfType<TopLevelTypeDeclaration>());
        var typeBody = Assert.IsType<TypeBlockBody>(calc.Type.Body);
        var method = Assert.Single(typeBody.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var bin = Assert.IsType<BinaryExpression>(ret.Statement.Expression);
        Assert.Equal("sq", bin.ExpansionOrigin?.MacroName.ToString());
    }

    [Fact]
    public void MacroRecursionLimit_ZeroMeansUnbounded_Succeeds()
    {
        // 5-step recursive chain: $step5 -> $step4 -> $step3 -> $step2 -> $step1 -> 777
        string source = $$"""
            {{MacroPrelude}}

            public macro $step {
                (1) => 777;
                (2) => $step(1);
                (3) => $step(2);
                (4) => $step(3);
                (5) => $step(4);
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $step(5);
                }
            }
            """;

        // Limit = 2 should fail
        var limitedComp = Compilation.FromSource(source, options: new CompilationOptions { MacroRecursionLimit = 2 });
        Assert.True(limitedComp.HasErrors);
        Assert.Contains(limitedComp.Diagnostics, d => d.Code == "MH0600");

        // Limit = 0 (unbounded) should succeed
        var unboundedComp = Compilation.FromSource(source, options: new CompilationOptions { MacroRecursionLimit = 0 });
        Assert.False(unboundedComp.HasErrors);
        var host = Assert.Single(unboundedComp.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var lit = Assert.IsType<LiteralExpression>(ret.Statement.Expression);
        Assert.Equal("777", lit.Literal.Value);
    }

    [Fact]
    public void LocalMacroDeclaration_InFunctionBody_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public struct Host
            {
                public func Test() -> int32
                {
                    macro $local_add {
                        ($a: expr, $b: expr) => $a + $b;
                    }

                    return $local_add(10, 20);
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
        Assert.Equal("local_add", bin.ExpansionOrigin?.MacroName.ToString());
    }

    [Fact]
    public void BlockPattern_InExpressionContext_ExpandsToBlockExpressionAndEvaluatesLastValue()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $compute {
                ($a: expr, $b: expr) => {
                    let x = $a * 2;
                    let y = $b * 3;
                    x + y
                };
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $compute(10, 20);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        var block = Assert.IsType<BlockExpression>(ret.Statement.Expression);
        Assert.Equal(2, block.Locals.Count);
        Assert.NotNull(block.FinalExpression);
        var finalBin = Assert.IsType<BinaryExpression>(block.FinalExpression);
        Assert.Equal("compute", block.ExpansionOrigin?.MacroName.ToString());
    }

    [Fact]
    public void BlockPattern_InStatementContext_ExpandsWithoutBlockInSameScope()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $declare_variables {
                ($a: ident, $b: ident) => {
                    let $a: int32 = 10;
                    let $b: int32 = 20;
                };
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    $declare_variables(a, b);
                    return a + b;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);

        // a and b must be in funcBody.Locals directly (same scope), not nested in a block statement!
        Assert.Equal(3, funcBody.Locals.Count);
        var varA = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[0]);
        var varB = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[1]);
        var ret = Assert.IsType<LocalReturnStatement>(funcBody.Locals[2]);

        Assert.Equal("declare_variables", varA.ExpansionOrigin?.MacroName.ToString());
        Assert.Equal("declare_variables", varB.ExpansionOrigin?.MacroName.ToString());
    }

    [Fact]
    public void MacroExpansion_DiagnosticInExpandedCode_IncludesMacroTrace()
    {
        var compilation = Compilation.FromSource("""
            public macro $DefineType {
                ($name: ident) => {
                    public struct $name {
                        public UnknownType val;
                    }
                }
            }

            $DefineType(MyStruct);
            """);

        Assert.True(compilation.HasErrors);
        var diag = Assert.Single(compilation.Diagnostics, d => d.Code == "MH0500");
        Assert.NotNull(diag.MacroTrace);
        Assert.Equal("DefineType", diag.MacroTrace.MacroName);
        Assert.True(diag.MacroTrace.InvocationSpan.StartLocation.Line > 1);
        Assert.NotNull(diag.MacroTrace.DefinitionSpan);
        Assert.Equal(1, diag.MacroTrace.DefinitionSpan.Value.StartLocation.Line);
    }

    [Fact]
    public void Macro_TokenStreamParameter_ExpandsArbitraryTokens()
    {
        var compilation = Compilation.FromSource("""
            public macro $WrapStruct {
                ($name: ident, $body: tokens) => {
                    public struct $name {
                        $body
                    }
                }
            }

            public struct int32;

            $WrapStruct(Point, public X: int32; public Y: int32;);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        var pointStruct = Assert.Single(structs, s => s.Type.Name.ToString() == "Point");
        var body = Assert.IsType<TypeBlockBody>(pointStruct.Type.Body);
        Assert.Equal(2, body.Members.OfType<MemberFieldDeclaration>().Count());
    }

    [Fact]
    public void Macro_SingleTokenParameter_MatchesSingleToken()
    {
        var compilation = Compilation.FromSource("""
            public macro $ApplyModifier {
                ($mod: token, $name: ident) => {
                    $mod struct $name;
                }
            }

            $ApplyModifier(internal, MyInternal);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        var myStruct = Assert.Single(structs, s => s.Type.Name.ToString() == "MyInternal");
        Assert.Single(myStruct.Type.Modifiers);
        Assert.Equal(MatchingKeywordKind.Internal, myStruct.Type.Modifiers[0].MatchingKind);
    }

    [Fact]
    public void Macro_SingleTokenParameter_RejectsMultipleTokens()
    {
        var compilation = Compilation.FromSource("""
            public macro $TakesSingle {
                ($tok: token) => {
                    public struct Ok;
                }
            }

            $TakesSingle(a + b);
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0601"); // No matching arm found
    }

    [Fact]
    public void Macro_VariadicTokenStream_ExpandsPacks()
    {
        var compilation = Compilation.FromSource("""
            public macro $Chain {
                ($fields: tokens...) => {
                    public struct Entity {
                        $(public $fields;)...
                    }
                }
            }

            public struct int32;
            public struct string8;

            $Chain(id: int32, name: string8);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        var entity = Assert.Single(structs, s => s.Type.Name.ToString() == "Entity");
        var body = Assert.IsType<TypeBlockBody>(entity.Type.Body);
        Assert.Equal(2, body.Members.OfType<MemberFieldDeclaration>().Count());
    }

    [Fact]
    public void Macro_Concat_GluesIdentifiers()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicMacro("Concat")]
            public macro $Concat;

            public macro $MakeMethod {
                ($prefix: ident, $suffix: ident) => {
                    public func $Concat($prefix, $suffix)() -> () {}
                }
            }

            public struct Host
            {
                $MakeMethod(Try, Parse);
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        Assert.Equal("TryParse", method.Function.Signature.Identifier.ToString());
    }

    [Fact]
    public void Macro_Concat_ChainedAndWithNumbers()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicMacro("Concat")]
            public macro $Concat;

            public macro $MakeType {
                ($name: ident, $bits: token) => {
                    public struct $Concat($name, _, $bits);
                }
            }

            $MakeType(Int, 64);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        var myStruct = Assert.Single(structs, s => s.Type.Name.ToString() == "Int_64");
    }

    [Fact]
    public void Macro_Concat_InvalidPasting_ReportsDiagnostic()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicMacro("Concat")]
            public macro $Concat;

            public macro $BadPaste {
                ($a: token, $b: token) => {
                    public void $Concat($a, $b)() {}
                }
            }

            public struct Host
            {
                $BadPaste(12, @);
            }
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, d => d.Code == "MH0230");
    }

    [Fact]
    public void Macro_Concat_SuffixedLiteral_Succeeds()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicMacro("Concat")]
            public macro $Concat;

            public macro $MakeSuffixed {
                ($num: token, $suf: token) => {
                    let x = $Concat($num, $suf);
                }
            }

            public struct Host
            {
                public func Test() -> ()
                {
                    $MakeSuffixed(123, i32);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void Macro_Nameof_FoldsParameterToStringLiteral()
    {
        var compilation = Compilation.FromSource("""
            public macro $DefineIntrinsic {
                ($name: ident) => {
                    [IntrinsicType(nameof($name))]
                    public struct $name;
                }
            }

            $DefineIntrinsic(int32);
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        var myStruct = Assert.Single(structs, s => s.Type.Name.ToString() == "int32");
        var attrList = Assert.Single(myStruct.Type.Attributes);
        var attr = Assert.Single(attrList.Attributes);
        Assert.Equal("IntrinsicType", attr.Name.ToString());
        var arg = Assert.Single(attr.Arguments);
        var lit = Assert.IsType<LiteralExpression>(arg);
        Assert.Equal("\"int32\"", lit.Literal.Value);
    }

    [Fact]
    public void Expression_Nameof_ParsesAndResolvesCorrectly()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public struct Host
            {
                public func Test() -> ()
                {
                    let x: int32 = 42;
                    let name = nameof(x);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var varStmt = Assert.IsType<LocalVariableDeclarationStatement>(funcBody.Locals[1]);
        var init = varStmt.Declaration.Declarator.Initializer!.Initializer;
        var nameofExpr = Assert.IsType<NameofExpression>(init);
        var arg = Assert.IsType<IdentifierNameExpression>(nameofExpr.Argument);
        Assert.Equal("x", arg.Identifier.Value);
    }

    [Fact]
    public void Macro_AttributeOnType_ExpandsAndDecoratesType()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro attribute $DeriveHelper(args: TokenStream, target: TokenStream) -> TokenStream {
                return $Quote {
                    $target
                    public struct Helper;
                };
            }

            [$DeriveHelper]
            public struct Entity;
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        Assert.Equal(3, structs.Count(s => s.Type.Name.ToString() is "Entity" or "Helper" or "TokenStream"));
        Assert.Contains(structs, s => s.Type.Name.ToString() == "Entity");
        Assert.Contains(structs, s => s.Type.Name.ToString() == "Helper");
    }

    [Fact]
    public void Macro_AttributeWithArguments_PassesArgsAndTarget()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Concat")]
            public macro $Concat;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro attribute $AddSuffix(suf: TokenStream, target: TokenStream) -> TokenStream {
                return $Quote {
                    public struct $Concat(Tag_, $suf);
                    $target
                };
            }

            [$AddSuffix(Special)]
            public struct Original;
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var structs = compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>().ToList();
        Assert.Contains(structs, s => s.Type.Name.ToString() == "Tag_Special");
        Assert.Contains(structs, s => s.Type.Name.ToString() == "Original");
    }

    [Fact]
    public void Macro_AttributeOnMember_ExpandsInsideTypeBody()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic const attribute IntrinsicConstType(name: Str&);
            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicConstType("TokenStream")]
            public constonly struct TokenStream;
            [IntrinsicMacro("Quote")]
            public macro $Quote;

            public procmacro attribute $DuplicateField(args: TokenStream, target: TokenStream) -> TokenStream {
                return $Quote {
                    $target
                    public Backup: int32;
                };
            }

            public struct Container {
                [$DuplicateField]
                public Value: int32;
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var container = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), s => s.Type.Name.ToString() == "Container");
        var body = Assert.IsType<TypeBlockBody>(container.Type.Body);
        var fields = body.Members.OfType<MemberFieldDeclaration>().ToList();
        Assert.Equal(2, fields.Count);
    }

    [Fact]
    public void Macro_DefinitionWithAttributes_ParsesSuccessfully()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            [Obsolete]
            public macro $OldMacro {
                () => 42;
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $OldMacro();
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void UnifiedDollar_MacroParamAndNestedMacroInvocation_CoexistWithoutAmbiguity()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            public macro $sq {
                ($x: expr) => $x * $x;
            }

            public macro $sum_sq {
                ($a: expr, $b: expr) => $sq($a) + $sq($b);
            }

            public macro $dispatch {
                ($m: ident, $v: expr) => $$m($v);
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    return $sum_sq(3, 4) + $dispatch(sq, 5);
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var host = Assert.Single(compilation.SyntaxTrees[0].Root.Members.OfType<TopLevelTypeDeclaration>(), t => t.Type.Name.ToString() == "Host");
        var body = Assert.IsType<TypeBlockBody>(host.Type.Body);
        var method = Assert.Single(body.Members.OfType<MemberFunctionDeclaration>());
        var funcBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        var ret = Assert.Single(funcBody.Locals.OfType<LocalReturnStatement>());
        Assert.IsType<BinaryExpression>(ret.Statement.Expression);
    }

    [Fact]
    public void MacroHygiene_DefSiteHelper_ResolvesWithoutCallerImportAndResistsShadowing()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            namespace DefLib
            {
                internal func InternalHelper(v: int32) -> int32
                {
                    return v + 10;
                }

                public macro $use_helper {
                    ($x: expr) => InternalHelper($x);
                }
            }

            namespace CallerApp
            {
                public struct App
                {
                    public func Run() -> int32
                    {
                        let InternalHelper: int32 = 999;
                        return $use_helper(5) + InternalHelper;
                    }
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Fact]
    public void MacroHygiene_NonVarBinders_IsolatedFromCaller()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            [IntrinsicType("Bool")]
            public struct bool { }

            public macro $with_binders {
                ($x: expr) => {
                    const K: int32 = 1;
                    func localFn() -> int32 { return K; }
                    struct LocalBox { public val: int32; }
                    let r: int32 = localFn() + $x;
                    done:
                    if (false)
                        goto done;
                }
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    const K: int32 = 2;
                    func localFn() -> int32 { return K; }
                    struct LocalBox { public other: int32; }
                    done:
                    $with_binders(1);
                    let r: int32 = localFn();
                    if (false)
                        goto done;
                    return r;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));

        var constants = compilation.Context!.ConstantSymbols.Where(c => c.Name.Text == "K").ToList();
        Assert.Equal(2, constants.Count);
        Assert.Single(constants, c => c.IsMacroGenerated);
        Assert.Single(constants, c => !c.IsMacroGenerated);

        var localFns = compilation.Context.MethodSymbols.Where(f => f.Name.Text == "localFn").ToList();
        Assert.Equal(2, localFns.Count);
        Assert.Single(localFns, f => f.IsMacroGenerated);

        var localTypes = compilation.Context.NestedTypeSymbols.Where(t => t.Name.Text == "LocalBox").ToList();
        Assert.Equal(2, localTypes.Count);
        Assert.Single(localTypes, t => t.IsMacroGenerated);

        var labels = compilation.Context.LabelSymbols.Where(l => l.Name.Text == "done").ToList();
        Assert.Equal(2, labels.Count);
        Assert.Single(labels, l => l.IsMacroGenerated);
    }

    [Fact]
    public void MacroHygiene_LambdaAndPatternAndCatch_IsolatedFromCaller()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            [IntrinsicType("Bool")]
            public struct bool { }

            [IntrinsicType("Enum")]
            public struct Enum : ValType { }

            public enum Opt {
                Some(val: int32),
                None
            }

            public macro $with_closures_and_match {
                ($opt: expr) => {
                    let fn = (item: int32) -> int32 => item + 1;
                    let captured: int32 = match ($opt) {
                        Opt.Some(item) => fn(item),
                        _ => 0
                    };
                }
            }

            public struct Host
            {
                public func Test(input: Opt) -> int32
                {
                    let item: int32 = 100;
                    $with_closures_and_match(input);
                    return item;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var paramsOrLocals = compilation.Context!.ParameterSymbols.Where(p => p.Name.Text == "item").ToList();
        Assert.Contains(paramsOrLocals, p => p.IsMacroGenerated);
        var callerItem = Assert.Single(compilation.Context.LocalVariableSymbols, v => v.Name.Text == "item" && !v.IsMacroGenerated);
        Assert.True(callerItem.SyntaxContext.IsRoot);
    }

    [Fact]
    public void MacroHygiene_Concat_TemplateOnlyOpaqueVsParamExposed()
    {
        var compilation = Compilation.FromSource($$"""
            {{MacroPrelude}}

            intrinsic attribute IntrinsicMacro(name: Str&);
            [IntrinsicMacro("Concat")]
            public macro $Concat;

            public macro $private_concat {
                () => {
                    let $Concat(_priv_, tmp): int32 = 1;
                }
            }

            public macro $exposed_concat {
                ($suf: ident) => {
                    let $Concat(pub_, $suf): int32 = 2;
                }
            }

            public struct Host
            {
                public func Test() -> int32
                {
                    let _priv_tmp: int32 = 10;
                    $private_concat();
                    $exposed_concat(val);
                    return _priv_tmp + pub_val;
                }
            }
            """);

        Assert.False(compilation.HasErrors, string.Join("\n", compilation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        var privSyms = compilation.Context!.LocalVariableSymbols.Where(v => v.Name.Text == "_priv_tmp").ToList();
        Assert.Equal(2, privSyms.Count);
        Assert.Single(privSyms, v => !v.IsMacroGenerated);
        Assert.Single(privSyms, v => v.IsMacroGenerated);

        var pubSym = Assert.Single(compilation.Context.LocalVariableSymbols, v => v.Name.Text == "pub_val");
        Assert.False(pubSym.IsMacroGenerated);
    }
}

