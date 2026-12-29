using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Tests;

public sealed partial class DeclarationResolutionTests
{
    [Fact]
    public void Resolve_ResolvesDeclarationTypesAndNestedMembers()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Value;
            public struct Container : Value
            {
                public field: Value;
                public Property: Value { get; }
                public func Method(parameter: Value) -> Value
                {
                    let local: Value = parameter;
                    return local;
                }
            }
            public func Function(parameter: Value) -> Value { return parameter; }
            public let global: Value;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));
        TypeSymbol value = Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "Value");
        var valueHandle = ResolutionContext.FindHandleInScope(value);
        ProductTypeSymbol container = Assert.IsType<ProductTypeSymbol>(Assert.Single(context.TypeSymbols, symbol => symbol.Name.ToString() == "Container"));

        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(container.BaseTypes));
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.FieldSymbols, f => !f.Name.Text.StartsWith('<')).Type);
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.PropertySymbols).Type);
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.FunctionSymbols, static m => !m.IsFreeFunction).ReturnType);
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.FunctionSymbols, static f => f.IsFreeFunction).ReturnType);
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.GlobalVariableSymbols).Type);
        Assert.All(context.ParameterSymbols.Where(p => !p.IsReceiver), parameter => Assert.Equal(TypeRef.Resolved(valueHandle), parameter.Type));
        Assert.Equal(TypeRef.Resolved(valueHandle), Assert.Single(context.LocalVariableSymbols).Type);
        Assert.Single(container.Fields);
        Assert.Single(container.Properties);
        Assert.Single(container.Methods);

        TopLevelTypeDeclaration containerSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[1]);
        TypeBlockBody body = Assert.IsType<TypeBlockBody>(containerSyntax.Type.Body);
        MemberFieldDeclaration field = Assert.IsType<MemberFieldDeclaration>(body.Members[0]);
        MemberPropertyDeclaration property = Assert.IsType<MemberPropertyDeclaration>(body.Members[1]);
        MemberFunctionDeclaration method = Assert.IsType<MemberFunctionDeclaration>(body.Members[2]);
        FunctionBlockBody methodBody = Assert.IsType<FunctionBlockBody>(method.Function.Body);
        LocalVariableDeclarationStatement local = Assert.IsType<LocalVariableDeclarationStatement>(methodBody.Locals[0]);
        TopLevelFunctionDeclaration function = Assert.IsType<TopLevelFunctionDeclaration>(root.Members[2]);
        TopLevelVariableDeclaration global = Assert.IsType<TopLevelVariableDeclaration>(root.Members[3]);

        AssertReference(context, Assert.Single(containerSyntax.Type.Base!.BaseTypes).Type, valueHandle);
        AssertReference(context, field.Declaration.Type!, valueHandle);
        AssertReference(context, property.Type, valueHandle);
        AssertReference(context, method.Function.Signature.ReturnType, valueHandle);
        AssertReference(context, Assert.Single(method.Function.Signature.Parameters).Declarator.Type, valueHandle);
        AssertReference(context, local.Declaration.Type!, valueHandle);
        AssertReference(context, function.Function.Signature.ReturnType, valueHandle);
        AssertReference(context, Assert.Single(function.Function.Signature.Parameters).Declarator.Type, valueHandle);
        AssertReference(context, global.Declaration.Type!, valueHandle);
    }

    [Fact]
    public void Resolve_ResolvesAliasesAndAliasTypeReferences()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            namespace Namespace
            {
                public struct Constraint;
                public struct Int32 : Constraint;
                public struct Plain;
                public struct Type<T, U>;
                public struct Generic<T> where T : Constraint;
            }

            alias Direct = Namespace.Plain;
            alias Specialized = Namespace.Generic<Namespace.Int32>;
            alias Projected<T> where T : Namespace.Constraint = Namespace.Generic<T>;
            alias Invalid<T> = Namespace.Generic<T>;
            alias Mixed<T> = Namespace.Type<T, Namespace.Int32>;

            public let direct: Direct;
            public let specialized: Specialized;
            public let projected: Projected<Namespace.Int32>;
            public let mixed: Mixed<Namespace.Int32>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));
        AliasSymbol direct = Assert.Single(context.AliasSymbols, static symbol => symbol.Name.ToString() == "Direct");
        AliasSymbol specialized = Assert.Single(context.AliasSymbols, static symbol => symbol.Name.ToString() == "Specialized");
        AliasSymbol projected = Assert.Single(context.AliasSymbols, static symbol => symbol.Name.ToString() == "Projected");
        AliasSymbol invalid = Assert.Single(context.AliasSymbols, static symbol => symbol.Name.ToString() == "Invalid");
        AliasSymbol mixed = Assert.Single(context.AliasSymbols, static symbol => symbol.Name.ToString() == "Mixed");
        TypeSymbol plain = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Plain");
        TypeSymbol type = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Type");
        TypeSymbol generic = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Generic");
        TypeSymbol constraint = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Constraint");

        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(plain)), direct.Target);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(generic)), specialized.Target);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(generic)), projected.Target);
        Assert.True(projected.HasCompatibleConstraints);
        Assert.Single(projected.GenericParameters);
        GenericParameterSymbol projectedParameter = context.GenericParameterSymbols[projected.GenericParameters[0].RowIndex];
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(constraint)), Assert.Single(projectedParameter.Constraints));
        Assert.False(invalid.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Error, invalid.Target);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(type)), mixed.Target);
        Assert.Single(mixed.GenericParameters);

        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(direct)), Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "direct").Type);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(specialized)), Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "specialized").Type);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(projected)), Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "projected").Type);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(mixed)), Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "mixed").Type);

        TopLevelAliasDeclaration directSyntax = Assert.IsType<TopLevelAliasDeclaration>(root.Members[1]);
        TopLevelAliasDeclaration specializedSyntax = Assert.IsType<TopLevelAliasDeclaration>(root.Members[2]);
        TopLevelAliasDeclaration projectedSyntax = Assert.IsType<TopLevelAliasDeclaration>(root.Members[3]);
        AssertReference(context, directSyntax.Alias.Target!, ResolutionContext.FindHandleInScope(plain));
        GenericType specializedTarget = Assert.IsType<GenericType>(Assert.IsType<QualifiedType>(specializedSyntax.Alias.Target).Right);
        AssertReference(context, specializedTarget, ResolutionContext.FindHandleInScope(generic));
        AssertReference(context, Assert.Single(specializedTarget.GenericArguments), ResolutionContext.FindHandleInScope(Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Int32")));
        GenericType projectedTarget = Assert.IsType<GenericType>(Assert.IsType<QualifiedType>(projectedSyntax.Alias.Target).Right);
        AssertReference(context, Assert.IsType<NamedExpressionGenericArgument>(Assert.Single(projectedTarget.GenericArguments)).Expression, ResolutionContext.FindHandleInScope(projectedParameter));

        TopLevelAliasDeclaration mixedSyntax = Assert.IsType<TopLevelAliasDeclaration>(root.Members[5]);
        GenericType mixedTarget = Assert.IsType<GenericType>(Assert.IsType<QualifiedType>(mixedSyntax.Alias.Target).Right);
        AssertReference(context, mixedTarget, ResolutionContext.FindHandleInScope(type));
        AssertReference(context, Assert.IsType<NamedExpressionGenericArgument>(mixedTarget.GenericArguments[0]).Expression, ResolutionContext.FindHandleInScope(context.GenericParameterSymbols[mixed.GenericParameters[0].RowIndex]));
        AssertReference(context, mixedTarget.GenericArguments[1], ResolutionContext.FindHandleInScope(Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Int32")));
    }

    [Fact]
    public void Resolve_RecordsExpressionAndLabelReferences()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Value;
            public func Identity(value: Value) -> Value { return value; }
            public func Loop(parameter: Value) -> Value
            {
            again:
                let local: Value = Identity(parameter);
                goto again;
                return local;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));
        FunctionSymbol function = Assert.Single(context.FunctionSymbols, static symbol => symbol.Name.ToString() == "Loop");
        FunctionSymbol identity = Assert.Single(context.FunctionSymbols, static symbol => symbol.Name.ToString() == "Identity");
        ParameterSymbol parameter = Assert.Single(context.ParameterSymbols, static symbol => symbol.Name.ToString() == "parameter");
        LocalVariableSymbol local = Assert.Single(context.LocalVariableSymbols);
        LabelSymbol label = Assert.Single(context.LabelSymbols);
        TopLevelFunctionDeclaration declaration = Assert.IsType<TopLevelFunctionDeclaration>(root.Members[2]);
        FunctionBlockBody body = Assert.IsType<FunctionBlockBody>(declaration.Function.Body);
        LocalVariableDeclarationStatement localDeclaration = Assert.IsType<LocalVariableDeclarationStatement>(body.Locals[1]);
        LocalGotoStatement branch = Assert.IsType<LocalGotoStatement>(body.Locals[2]);
        LocalReturnStatement result = Assert.IsType<LocalReturnStatement>(body.Locals[3]);

        CallExpression call = Assert.IsType<CallExpression>(localDeclaration.Declaration.Declarator.Initializer?.Initializer);
        AssertReference(context, Assert.IsType<IdentifierNameExpression>(call.Callee), ResolutionContext.FindHandleInScope(identity));
        AssertReference(context, Assert.IsType<IdentifierNameExpression>(Assert.Single(call.Arguments)), ResolutionContext.FindHandleInScope(parameter));
        AssertReference(context, branch, ResolutionContext.FindHandleInScope(label));
        AssertReference(context, Assert.IsType<IdentifierNameExpression>(result.Statement.Expression), ResolutionContext.FindHandleInScope(local));
        Assert.Equal(ResolutionContext.FindHandleInScope(function), label.ContainingFunction);
    }

    [Fact]
    public void Resolve_RecordsCompileTimeAndVariadicGenericParameterMetadata()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            namespace Std { public trait Layout; public struct Int32 : Layout; }
            public struct Example<T, N: int, F: float, P: const Std.Int32, Rest...> where T : Std.Layout;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));
        Assert.False(context.Diagnostics.HasErrors, string.Join("\n", context.Diagnostics.Diagnostics.Select(static d => $"{d.DiagnosticCode}: {d.ToString()}")));
        TypeSymbol example = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Example");
        Assert.Equal(5, example.GenericParameters.Count);

        GenericParameterSymbol type = context.GenericParameterSymbols[example.GenericParameters[0].RowIndex];
        GenericParameterSymbol integer = context.GenericParameterSymbols[example.GenericParameters[1].RowIndex];
        GenericParameterSymbol floating = context.GenericParameterSymbols[example.GenericParameters[2].RowIndex];
        GenericParameterSymbol constant = context.GenericParameterSymbols[example.GenericParameters[3].RowIndex];
        GenericParameterSymbol variadic = context.GenericParameterSymbols[example.GenericParameters[4].RowIndex];
        TypeSymbol layout = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Layout");
        TypeSymbol int32 = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Int32");

        Assert.Equal(GenericParameterKind.Type, type.ParameterKind);
        Assert.Equal(GenericParameterKind.Integer, integer.ParameterKind);
        Assert.Equal(GenericParameterKind.Float, floating.ParameterKind);
        Assert.Equal(GenericParameterKind.Constant, constant.ParameterKind);
        Assert.Equal(ResolutionContext.FindHandleInScope(int32), constant.ConstantType.Handle);
        Assert.True(variadic.IsVariadic);
        Assert.Equal(ResolutionContext.FindHandleInScope(layout), Assert.Single(type.Constraints).Handle);

        TopLevelTypeDeclaration syntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[1]);
        TypeConstraintClause constraint = Assert.Single(syntax.Type.Constraints);
        GenericName name = Assert.IsType<GenericName>(syntax.Type.Name);
        AssertReference(context, name.GenericParameters[0], ResolutionContext.FindHandleInScope(type));
        AssertReference(context, name.GenericParameters[1], ResolutionContext.FindHandleInScope(integer));
        AssertReference(context, name.GenericParameters[2], ResolutionContext.FindHandleInScope(floating));
        AssertReference(context, name.GenericParameters[3], ResolutionContext.FindHandleInScope(constant));
        AssertReference(context, name.GenericParameters[4], ResolutionContext.FindHandleInScope(variadic));
        AssertReference(context, constraint.GenericParameter!, ResolutionContext.FindHandleInScope(type));
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(Assert.Single(constraint.Constraints)).Type, ResolutionContext.FindHandleInScope(layout));
    }

    [Fact]
    public void Resolve_WhereClauseOnConstantOrLiteralParameter_ReportsMH0598()
    {
        var compilation = Compilation.FromSource("""
            namespace Std { public struct Int32; }
            public struct Example<N: int, P: const Std.Int32> where N : Std.Int32;
            """);

        Assert.True(compilation.HasErrors);
        Assert.Contains(compilation.Diagnostics, static d => d.Code == "MH0598");
    }

    [Fact]
    public void Resolve_ResolvesComplexGenericVariableDeclarationWithLiteralArgument()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Int32;
            public struct MyType<T, N: int>;
            public let count: Int32;
            public let value: MyType<Int32, 100>;
            public let namedValue: MyType<Int32, count>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));
        TypeSymbol int32 = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "Int32");
        TypeSymbol myType = Assert.Single(context.TypeSymbols, static symbol => symbol.Name.ToString() == "MyType");
        GlobalVariableSymbol value = Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "value");
        GlobalVariableSymbol count = Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "count");
        GlobalVariableSymbol namedValue = Assert.Single(context.GlobalVariableSymbols, static symbol => symbol.Name.ToString() == "namedValue");
        TopLevelVariableDeclaration declaration = Assert.IsType<TopLevelVariableDeclaration>(root.Members[3]);
        TopLevelVariableDeclaration namedDeclaration = Assert.IsType<TopLevelVariableDeclaration>(root.Members[4]);
        GenericType type = Assert.IsType<GenericType>(declaration.Declaration.Type);
        GenericType namedType = Assert.IsType<GenericType>(namedDeclaration.Declaration.Type);

        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(myType)), value.Type);
        AssertReference(context, type, ResolutionContext.FindHandleInScope(myType));
        AssertReference(context, Assert.IsType<NamedExpressionGenericArgument>(type.GenericArguments[0]).Expression, ResolutionContext.FindHandleInScope(int32));
        LiteralGenericArgument literal = Assert.IsType<LiteralGenericArgument>(type.GenericArguments[1]);
        Assert.Equal("100", literal.Literal.Value);
        Assert.False(context.ResolvedTree.TryGetReference(literal, out _));
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(myType)), namedValue.Type);
        AssertReference(context, namedType, ResolutionContext.FindHandleInScope(myType));
        AssertReference(context, Assert.IsType<NamedExpressionGenericArgument>(namedType.GenericArguments[0]).Expression, ResolutionContext.FindHandleInScope(int32));
        AssertReference(context, Assert.IsType<NamedExpressionGenericArgument>(namedType.GenericArguments[1]).Expression, ResolutionContext.FindHandleInScope(count));
    }

    [Fact]
    public void Resolve_DiscoversEveryVariableDeclaratorInEachScope()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Value
            {
                public firstField: Value;
                public secondField: Value;
                public func Method() -> Value
                {
                    let firstLocal: Value;
                    let secondLocal: Value;
                    return firstLocal;
                }
            }
            public let firstGlobal: Value;
            public let secondGlobal: Value;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        Assert.Equal(["firstGlobal", "secondGlobal"], context.GlobalVariableSymbols.Select(static symbol => symbol.Name.ToString()).Order());
        Assert.Equal(["firstField", "secondField"], context.FieldSymbols.Select(static symbol => symbol.Name.ToString()).Order());
        var method = Assert.Single(context.FunctionSymbols, static m => !m.IsFreeFunction);
        Assert.Equal(2, method.LocalVariables.Count);
        Assert.Equal("firstLocal", method[0].Name.ToString());
        Assert.Equal("secondLocal", method[1].Name.ToString());
        Assert.Same(method.LocalVariables[0], method[0]);
        Assert.Same(method.LocalVariables[1], method[1]);
    }

    [Fact]
    public void Resolve_AssignsInferredTypeRef_ForVarVariables()
    {
        var (_, _, _, root) = CompilerTestBed.Parse("""
            public let global = 10;
            public struct Container
            {
                public func Method() -> ()
                {
                    let local = 20;
                }
            }
            """);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        GlobalVariableSymbol global = Assert.Single(context.GlobalVariableSymbols);
        Assert.Equal(TypeRefKind.Inferred, global.Type.Kind);
        Assert.True(global.Type.IsInferred);
        Assert.Null(global.Type.Handle);

        LocalVariableSymbol local = Assert.Single(context.LocalVariableSymbols);
        Assert.Equal(TypeRefKind.Inferred, local.Type.Kind);
        Assert.True(local.Type.IsInferred);
        Assert.Null(local.Type.Handle);
    }

    [Fact]
    public void Resolve_AssignsErrorTypeRef_ForUnresolvedTypes()
    {
        var (_, _, _, root) = CompilerTestBed.Parse("""
            public let global: UnknownType;
            public struct Container : UnknownBase
            {
                public field: UnknownType;
                public Property: UnknownType { get; }
                public func Method(param: UnknownType) -> UnknownType
                {
                    let local: UnknownType = param;
                    return local;
                }
            }
            public struct Generic<T> where T : UnknownConstraint;
            alias BrokenAlias = UnknownTarget;
            """);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        Assert.Equal(TypeRef.Error, Assert.Single(context.GlobalVariableSymbols).Type);
        Assert.Equal(TypeRef.Error, Assert.Single(context.FieldSymbols, f => !f.Name.Text.StartsWith('<')).Type);
        Assert.Equal(TypeRef.Error, Assert.Single(context.PropertySymbols).Type);
        Assert.Equal(TypeRef.Error, Assert.Single(context.FunctionSymbols, static m => !m.IsFreeFunction).ReturnType);
        Assert.Equal(TypeRef.Error, Assert.Single(context.ParameterSymbols, static p => !p.IsReceiver).Type);
        Assert.Equal(TypeRef.Error, Assert.Single(context.LocalVariableSymbols).Type);

        TypeSymbol container = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "Container");
        Assert.Equal(TypeRef.Error, Assert.Single(container.BaseTypes));

        GenericParameterSymbol genericParam = Assert.Single(context.GenericParameterSymbols);
        Assert.Equal(TypeRef.Error, Assert.Single(genericParam.Constraints));

        AliasSymbol brokenAlias = Assert.Single(context.AliasSymbols);
        Assert.Equal(TypeRef.Error, brokenAlias.Target);
    }

    [Fact]
    public void Resolve_PreservesUnresolvedTypeRef_BeforeDeclarationPass()
    {
        var (_, _, _, root) = CompilerTestBed.Parse("""
            public struct Value;
            public Value global;
            """);

        var syntaxTree = SyntaxTree.CreateSingleRoot(root);
        var resolvedTree = new ResolvedTree();
        var globalNamespace = new NamespaceTrieNode();
        var scopes = new List<Scope> { new(null) };
        var context = new ResolutionContext([syntaxTree], resolvedTree, globalNamespace, scopes);

        new SymbolDiscoveryPass().Resolve(context);

        GlobalVariableSymbol global = Assert.Single(context.GlobalVariableSymbols);
        Assert.Equal(TypeRefKind.Unresolved, global.Type.Kind);
        Assert.True(global.Type.IsUnresolved);
        Assert.Null(global.Type.Handle);
    }

    [Fact]
    public void TypeRef_EqualityAndOperators()
    {
        var handle1 = new SymbolHandle(SymbolKind.Type, 1);
        var handle2 = new SymbolHandle(SymbolKind.Type, 2);

        TypeRef res1 = TypeRef.Resolved(handle1);
        TypeRef res1Duplicate = TypeRef.Resolved(handle1);
        TypeRef res2 = TypeRef.Resolved(handle2);

        Assert.True(res1.IsResolved);
        Assert.False(res1.IsUnresolved);
        Assert.False(res1.IsInferred);
        Assert.False(res1.IsError);

        Assert.Equal(res1, res1Duplicate);
        Assert.NotEqual(res1, res2);
        Assert.True(res1 == handle1);
        Assert.True(handle1 == res1);
        Assert.False(res1 == handle2);
        Assert.False(res1 != handle1);

        TypeRef inf = TypeRef.Inferred;
        Assert.True(inf.IsInferred);
        Assert.Equal("var", inf.ToString());

        TypeRef err = TypeRef.Error;
        Assert.True(err.IsError);
        Assert.Equal("<error>", err.ToString());

        TypeRef unres = TypeRef.Unresolved;
        Assert.True(unres.IsUnresolved);
        Assert.Equal("<unresolved>", unres.ToString());

        // Implicit conversion from SymbolHandle
        TypeRef fromHandle = handle1;
        Assert.Equal(res1, fromHandle);
    }

    [Fact]
    public void Resolve_ResolvesAliasesAndTypeRefs_InBaseTypes()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Base;
            public struct Secondary;
            public struct GenericBase<T>;
            public struct Int32;

            alias BaseAlias = Base;
            alias SecondaryAlias = Secondary;
            alias ConcreteAlias = GenericBase<Int32>;

            public struct Derived : BaseAlias;
            public struct MultiDerived : BaseAlias, SecondaryAlias;
            public struct GenericDerived : ConcreteAlias;
            alias ChainedAlias = BaseAlias;
            public struct ChainedDerived : ChainedAlias;
            public struct Outer
            {
                public struct Nested : BaseAlias;
            }
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        AliasSymbol baseAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "BaseAlias");
        AliasSymbol secondaryAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SecondaryAlias");
        AliasSymbol concreteAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ConcreteAlias");
        AliasSymbol chainedAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ChainedAlias");

        var baseAliasHandle = ResolutionContext.FindHandleInScope(baseAlias);
        var secondaryAliasHandle = ResolutionContext.FindHandleInScope(secondaryAlias);
        var concreteAliasHandle = ResolutionContext.FindHandleInScope(concreteAlias);
        var chainedAliasHandle = ResolutionContext.FindHandleInScope(chainedAlias);

        TypeSymbol derived = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "Derived");
        TypeSymbol multiDerived = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "MultiDerived");
        TypeSymbol genericDerived = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "GenericDerived");
        TypeSymbol chainedDerived = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "ChainedDerived");
        TypeSymbol nested = Assert.Single(context.TypeSymbols, static s => s.IsNested && s.Name.ToString() == "Nested");

        // Verify TypeRef resolution for base types
        Assert.Equal(TypeRef.Resolved(baseAliasHandle), Assert.Single(derived.BaseTypes));
        Assert.True(derived.BaseTypes[0].IsResolved);
        Assert.Equal(TypeRefKind.Resolved, derived.BaseTypes[0].Kind);

        Assert.Equal(2, multiDerived.BaseTypes.Count);
        Assert.Equal(TypeRef.Resolved(baseAliasHandle), multiDerived.BaseTypes[0]);
        Assert.Equal(TypeRef.Resolved(secondaryAliasHandle), multiDerived.BaseTypes[1]);

        Assert.Equal(TypeRef.Resolved(concreteAliasHandle), Assert.Single(genericDerived.BaseTypes));
        Assert.Equal(TypeRef.Resolved(chainedAliasHandle), Assert.Single(chainedDerived.BaseTypes));
        Assert.Equal(TypeRef.Resolved(baseAliasHandle), Assert.Single(nested.BaseTypes));

        // Verify syntax references in ResolvedTree
        TopLevelTypeDeclaration derivedSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[7]);
        AssertReference(context, Assert.Single(derivedSyntax.Type.Base!.BaseTypes).Type, baseAliasHandle);

        TopLevelTypeDeclaration multiDerivedSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[8]);
        AssertReference(context, multiDerivedSyntax.Type.Base!.BaseTypes[0].Type, baseAliasHandle);
        AssertReference(context, multiDerivedSyntax.Type.Base!.BaseTypes[1].Type, secondaryAliasHandle);

        TopLevelTypeDeclaration genericDerivedSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[9]);
        AssertReference(context, Assert.Single(genericDerivedSyntax.Type.Base!.BaseTypes).Type, concreteAliasHandle);

        TopLevelTypeDeclaration chainedDerivedSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[11]);
        AssertReference(context, Assert.Single(chainedDerivedSyntax.Type.Base!.BaseTypes).Type, chainedAliasHandle);

        TopLevelTypeDeclaration outerSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[12]);
        TypeBlockBody outerBody = Assert.IsType<TypeBlockBody>(outerSyntax.Type.Body);
        MemberTypeDeclaration nestedSyntax = Assert.IsType<MemberTypeDeclaration>(outerBody.Members[0]);
        AssertReference(context, Assert.Single(nestedSyntax.Type.Base!.BaseTypes).Type, baseAliasHandle);
    }

    [Fact]
    public void Resolve_ResolvesAliasesAndTypeRefs_InGenericConstraints()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Constraint;
            public struct SecondaryConstraint;
            alias ConstraintAlias = Constraint;
            alias SecondaryAlias = SecondaryConstraint;

            public struct GenericType<T> where T : ConstraintAlias;
            public struct MultiConstraintType<T> where T : ConstraintAlias, SecondaryAlias;

            public struct Container
            {
                public func Method<T>() -> () where T : ConstraintAlias { }
            }

            public func Function<T>() -> () where T : ConstraintAlias { }

            alias Projected<T> where T : ConstraintAlias = GenericType<T>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        AliasSymbol constraintAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ConstraintAlias");
        AliasSymbol secondaryAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SecondaryAlias");
        AliasSymbol projected = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "Projected");

        var constraintAliasHandle = ResolutionContext.FindHandleInScope(constraintAlias);
        var secondaryAliasHandle = ResolutionContext.FindHandleInScope(secondaryAlias);

        // Type generic parameter constraint
        TypeSymbol genericType = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "GenericType");
        GenericParameterSymbol typeParam = context.GenericParameterSymbols[genericType.GenericParameters[0].RowIndex];
        Assert.Equal(TypeRef.Resolved(constraintAliasHandle), Assert.Single(typeParam.Constraints));
        Assert.True(typeParam.Constraints[0].IsResolved);

        // Multi constraint generic parameter
        TypeSymbol multiConstraintType = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "MultiConstraintType");
        GenericParameterSymbol multiParam = context.GenericParameterSymbols[multiConstraintType.GenericParameters[0].RowIndex];
        Assert.Equal(2, multiParam.Constraints.Count);
        Assert.Equal(TypeRef.Resolved(constraintAliasHandle), multiParam.Constraints[0]);
        Assert.Equal(TypeRef.Resolved(secondaryAliasHandle), multiParam.Constraints[1]);

        // Method generic parameter constraint
        FunctionSymbol method = Assert.Single(context.FunctionSymbols, static s => s.Name.ToString() == "Method");
        GenericParameterSymbol methodParam = context.GenericParameterSymbols[method.GenericParameters[0].RowIndex];
        Assert.Equal(TypeRef.Resolved(constraintAliasHandle), Assert.Single(methodParam.Constraints));

        // Function generic parameter constraint
        FunctionSymbol function = Assert.Single(context.FunctionSymbols, static s => s.Name.ToString() == "Function");
        GenericParameterSymbol funcParam = context.GenericParameterSymbols[function.GenericParameters[0].RowIndex];
        Assert.Equal(TypeRef.Resolved(constraintAliasHandle), Assert.Single(funcParam.Constraints));

        // Alias generic parameter constraint
        GenericParameterSymbol projectedParam = context.GenericParameterSymbols[projected.GenericParameters[0].RowIndex];
        Assert.Equal(TypeRef.Resolved(constraintAliasHandle), Assert.Single(projectedParam.Constraints));
        Assert.True(projected.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(genericType)), projected.Target);

        // Verify syntax references in ResolvedTree
        TopLevelTypeDeclaration genericTypeSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[4]);
        TypeConstraintClause typeConstraintClause = Assert.Single(genericTypeSyntax.Type.Constraints);
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(Assert.Single(typeConstraintClause.Constraints)).Type, constraintAliasHandle);

        TopLevelTypeDeclaration multiSyntax = Assert.IsType<TopLevelTypeDeclaration>(root.Members[5]);
        TypeConstraintClause multiClause = Assert.Single(multiSyntax.Type.Constraints);
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(multiClause.Constraints[0]).Type, constraintAliasHandle);
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(multiClause.Constraints[1]).Type, secondaryAliasHandle);

        TopLevelFunctionDeclaration funcSyntax = Assert.IsType<TopLevelFunctionDeclaration>(root.Members[7]);
        TypeConstraintClause funcClause = Assert.Single(funcSyntax.Function.Signature.Constraints);
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(Assert.Single(funcClause.Constraints)).Type, constraintAliasHandle);

        TopLevelAliasDeclaration projectedSyntax = Assert.IsType<TopLevelAliasDeclaration>(root.Members[8]);
        TypeConstraintClause projectedClause = Assert.Single(projectedSyntax.Alias.Constraints);
        AssertReference(context, Assert.IsType<TypeTypeConstraint>(Assert.Single(projectedClause.Constraints)).Type, constraintAliasHandle);
    }

    [Fact]
    public void Resolve_ValidatesAliasConstraintCompatibility_WithBaseTypeAliasing()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Base;
            public struct Unrelated;
            alias BaseAlias = Base;

            public struct DerivedDirect : Base;
            public struct DerivedViaAlias : BaseAlias;

            public struct Generic<T> where T : Base;

            alias ValidDirect = Generic<DerivedDirect>;
            alias ValidViaAlias = Generic<DerivedViaAlias>;
            alias ValidAliasArg = Generic<BaseAlias>;
            alias Invalid = Generic<Unrelated>;

            public struct GrandBase;
            alias GrandAlias = GrandBase;
            public struct Middle : GrandAlias;
            alias MiddleAlias = Middle;
            public struct Leaf : MiddleAlias;

            public struct GrandChecker<T> where T : GrandBase;
            alias ValidLeaf = GrandChecker<Leaf>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        TypeSymbol generic = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "Generic");
        TypeSymbol grandChecker = Assert.Single(context.TypeSymbols, static s => s.Name.ToString() == "GrandChecker");

        AliasSymbol validDirect = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ValidDirect");
        AliasSymbol validViaAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ValidViaAlias");
        AliasSymbol validAliasArg = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ValidAliasArg");
        AliasSymbol invalid = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "Invalid");
        AliasSymbol validLeaf = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "ValidLeaf");

        Assert.True(validDirect.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(generic)), validDirect.Target);

        Assert.True(validViaAlias.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(generic)), validViaAlias.Target);

        Assert.True(validAliasArg.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(generic)), validAliasArg.Target);

        Assert.False(invalid.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Error, invalid.Target);

        Assert.True(validLeaf.HasCompatibleConstraints);
        Assert.Equal(TypeRef.Resolved(ResolutionContext.FindHandleInScope(grandChecker)), validLeaf.Target);
    }

    [Fact]
    public void Resolve_ValidatesAliasConstraintCompatibility_WithConstraintAliasing()
    {
        var (_, diagnostics, _, root) = CompilerTestBed.Parse("""
            public struct Base;
            alias BaseAlias = Base;
            public struct DerivedDirect : Base;
            public struct DerivedViaAlias : BaseAlias;

            public struct GenericRequiringAlias<T> where T : BaseAlias;

            alias SpecAlias = GenericRequiringAlias<BaseAlias>;
            alias SpecViaAlias = GenericRequiringAlias<DerivedViaAlias>;
            alias SpecDirect = GenericRequiringAlias<Base>;
            alias SpecDerivedDirect = GenericRequiringAlias<DerivedDirect>;
            """);

        Assert.Empty(diagnostics.Diagnostics);

        ResolutionContext context = new Resolver().Resolve(SyntaxTree.CreateSingleRoot(root));

        AliasSymbol specAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SpecAlias");
        AliasSymbol specViaAlias = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SpecViaAlias");
        AliasSymbol specDirect = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SpecDirect");
        AliasSymbol specDerivedDirect = Assert.Single(context.AliasSymbols, static s => s.Name.ToString() == "SpecDerivedDirect");

        Assert.True(specAlias.HasCompatibleConstraints);
        Assert.True(specViaAlias.HasCompatibleConstraints);
        Assert.True(specDirect.HasCompatibleConstraints);
        Assert.True(specDerivedDirect.HasCompatibleConstraints);
    }

}
